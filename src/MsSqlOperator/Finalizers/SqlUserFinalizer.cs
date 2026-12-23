using k8s.Models;
using MsSqlOperator.Operator.Abstractions;
using MsSqlOperator.Operator.Client;
using Microsoft.Extensions.Logging;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Services.ConnectionFactory;
using MsSqlOperator.Services.SqlServer;
using MsSqlOperator.Services.Kubernetes;

namespace MsSqlOperator.Finalizers;

public class SqlUserFinalizer(
    ILogger<SqlUserFinalizer> logger,
    IKubernetesClient kubernetesClient,
    ISqlConnectionFactory connectionFactory,
    ISqlUserManager sqlUserManager,
    ISqlServerManager sqlServerManager,
    ITargetResolver targetResolver,
    IEventPublisher eventPublisher,
    MsSqlOperator.Services.Actuation.ActuationGateway? gateway = null,
    ISqlOwnershipRegistry? ownership = null,
    TargetLimiter? targetLimiter = null) : IEntityFinalizer<SqlUser>
{
    /// <summary>The way to a disruptive or destructive action.</summary>
    private MsSqlOperator.Services.Actuation.ActuationGateway Gateway => gateway ?? MsSqlOperator.Services.Actuation.ActuationGateway.Default;

    public string Identifier => "mssql-operator.evariops.com/sqluser-finalizer";

    /// <summary>Type-name-derived identifier emitted by pre-F4 operator versions.</summary>
    public IReadOnlyList<string> LegacyIdentifiers => ["sqluserfinalizer.finalizers.mssql-operator.evariops.com"];

    private const int MaxAttempts = 3;

    public async Task<ReconciliationResult<SqlUser>> FinalizeAsync(SqlUser entity, CancellationToken ct)
    {
        logger.LogInformation("Finalizing SqlUser {Name}", entity.Metadata.Name);

        var login = entity.Spec.Login;
        if (login == null) return ReconciliationResult<SqlUser>.Success(entity);

        var forceFinalize = entity.Metadata.Annotations?.TryGetValue("mssql-operator.evariops.com/force-finalize", out var forceVal) == true
                            && forceVal == "true";

        // Never DROP a login the operator did not create. status.appliedLoginName is only
        // stamped once this CR provisioned the login; without it, the login in SQL Server merely shares
        // the name — a DBA's 'reporting' login, say — and dropping it (plus its database users, with a
        // forced schema transfer to dbo) is an immediate production outage. This is the exact failure of
        // a CR that never converged (bad secretRef) and was deleted to be re-created.
        // The ownership recorded in SQL counts too — a status lost or a CR recreated no longer
        // leaves the login of this resource behind.
        // Once the cleanup has begun this is settled: the records it released would answer no.
        var begun = entity.Status?.FinalizeAttempts is not null;
        var resolvedTargets = await targetResolver.ResolveAsync(entity.Spec.Target, entity.Metadata.NamespaceProperty, ct);
        if (!begun && !string.Equals(entity.Status?.AppliedLoginName, login.Name, StringComparison.OrdinalIgnoreCase)
            && !await OwnedInSqlAsync(entity, resolvedTargets, login.Name, ct))
        {
            logger.LogWarning(
                "SqlUser {Name}: login '{Login}' was never provisioned by this resource (status.appliedLoginName is not set); " +
                "leaving it untouched", entity.Metadata.Name, login.Name);
            await eventPublisher.PublishAsync(entity, "CleanupSkippedNotOwned",
                $"SQL cleanup skipped: login '{login.Name}' was not provisioned by this SqlUser, so it is not the operator's to drop.",
                ct: ct);
            return ReconciliationResult<SqlUser>.Success(entity);
        }

        entity.Status ??= new SqlUserStatus();
        // The list also names the servers where an expiry killed the sessions of the login, which is
        // still there: it tells where the login was dropped only once the cleanup has begun.
        if (!begun)
            entity.Status.RevokedServers = null;
        var done = entity.Status.RevokedServers ??= [];
        var pending = new List<(ResolvedTarget Target, List<(string Server, string Error)> Servers)>();
        var busy = new List<string>();

        foreach (var target in resolvedTargets)
        {
            await using var slot = await targetLimiter.TryForTargetAsync(target.Kind, target.Namespace, target.Name, ct);
            if (slot is null)
            {
                busy.Add($"{target.Kind}/{target.Name}");
                continue;
            }
            // Each server on its own, the login disabled first. A server handled on an earlier
            // pass is not visited again; the finalizer completes once every server is handled.
            var outcome = await LoginRevocation.RevokeAsync(target, login.Name, drop: true, terminateSessions: true,
                connectionFactory, kubernetesClient, sqlUserManager, sqlServerManager, logger, ct, Gateway, entity,
                MsSqlOperator.Services.Actuation.ActuationIntent.ResourceDeletion,
                ownership: ownership, ownerUid: entity.Metadata.Uid, skip: done.ToList());
            done.AddRange(outcome.Done.Except(done));
            if (outcome.Pending.Count > 0)
                pending.Add((target, outcome.Pending));
            else
                foreach (var server in outcome.Done)
                    logger.LogInformation("Login {Login} dropped on {Server}", login.Name, server);
        }

        if (busy.Count > 0 && (pending.Count == 0 || forceFinalize))
        {
            // Other resources hold the target: it is only a matter of time, not an attempt that failed.
            entity.Status.FinalizeAttempts ??= [];
            await PersistProgressAsync(entity, ct);
            return ReconciliationResult<SqlUser>.Failure(entity, $"Finalization waits for {string.Join(", ", busy)}, busy with other resources");
        }
        if (pending.Count == 0)
            return ReconciliationResult<SqlUser>.Success(entity);
        if (forceFinalize)
        {
            await eventPublisher.PublishAsync(entity, "SqlArtifactsOrphaned",
                $"force-finalize: cleanup skipped on {string.Join(", ", pending.SelectMany(p => p.Servers).Select(s => s.Server))}; " +
                $"login '{login.Name}' may remain there.", "Warning", ct);
            return ReconciliationResult<SqlUser>.Success(entity);
        }

        // The attempt counter is persisted (the runtime re-fetches the object on every pass).
        // Past MaxAttempts the finalizer is kept and a human is asked — no silent success.
        var maxAttempts = 0;
        foreach (var (target, _) in pending)
        {
            var attempts = PreviousAttempts(entity, target.Name) + 1;
            (entity.Status.FinalizeAttempts ??= [])[target.Name] = attempts;
            maxAttempts = Math.Max(maxAttempts, attempts);
        }
        var servers = string.Join(", ", pending.SelectMany(p => p.Servers).Select(s => $"{s.Server} ({s.Error})"));
        if (maxAttempts >= MaxAttempts)
        {
            var message = $"Login '{login.Name}' could not be dropped on {servers} after {MaxAttempts} attempts: it stays active " +
                          "there. The finalizer is kept and retried; set the annotation mssql-operator.evariops.com/force-finalize=true " +
                          "to give up the cleanup explicitly.";
            await eventPublisher.PublishAsync(entity, "RevocationIncomplete", message, "Warning", ct);
            NeedsAttention.Require(entity.Status.Conditions ??= [], "RevocationIncomplete", message);
        }
        await PersistProgressAsync(entity, ct);
        return ReconciliationResult<SqlUser>.Failure(entity, $"Finalization pending on {servers}, attempt {maxAttempts}");
    }

    private async Task PersistProgressAsync(SqlUser entity, CancellationToken ct)
    {
        try
        {
            var updated = await kubernetesClient.UpdateStatusAsync(entity, ct);
            entity.Metadata.ResourceVersion = updated.Metadata.ResourceVersion;
        }
        catch (Exception persistEx) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(persistEx, "Could not persist the finalization progress of {Name}", entity.Metadata.Name);
        }
    }

    private static int PreviousAttempts(SqlUser entity, string target)
    {
        if (entity.Status?.FinalizeAttempts?.TryGetValue(target, out var recorded) == true)
            return recorded;
        return entity.Metadata.Annotations?.TryGetValue($"mssql-operator.evariops.com/finalize-attempts-{target}", out var legacy) == true
               && int.TryParse(legacy, out var parsed)
            ? parsed
            : 0;
    }

    /// <summary>Whether a server of a target records this resource as the owner of the login.</summary>
    private async Task<bool> OwnedInSqlAsync(SqlUser entity, List<ResolvedTarget> targets, string login, CancellationToken ct)
    {
        if (ownership is null || entity.Metadata.Uid is not { Length: > 0 } uid)
            return false;
        foreach (var target in targets)
        {
            var owned = false;
            await TargetConnections.ForEveryServerAsync(target, connectionFactory, kubernetesClient, async (connection, _) =>
            {
                if (!owned && await ownership.GetPrincipalAsync(connection, login, ct) is { } record && record.Owner.Uid == uid)
                    owned = true;
            }, ct);
            if (owned)
                return true;
        }
        return false;
    }
}
