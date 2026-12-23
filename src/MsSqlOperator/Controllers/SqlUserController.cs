using System.Globalization;
using Microsoft.Data.SqlClient;
using MsSqlOperator.Services.Actuation;
using k8s.Models;
using MsSqlOperator.Operator.Abstractions;
using MsSqlOperator.Operator.Client;
using Microsoft.Extensions.Logging;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Services.Filters;
using MsSqlOperator.Services.ConnectionFactory;
using MsSqlOperator.Services.SqlServer;
using MsSqlOperator.Services.Kubernetes;
using MsSqlOperator.Services.Metrics;

namespace MsSqlOperator.Controllers;

[EntityRbac(typeof(SqlUser), Verbs = RbacVerb.All)]
public class SqlUserController(
    ILogger<SqlUserController> logger,
    IKubernetesClient kubernetesClient,
    ISqlConnectionFactory connectionFactory,
    ISqlUserManager sqlUserManager,
    ISqlServerManager sqlServerManager,
    IDatabaseFilter databaseFilter,
    ITargetResolver targetResolver,
    IEventPublisher eventPublisher,
    OperatorMetrics metrics,
    TimeProvider? timeProvider = null,
    MsSqlOperator.Services.Actuation.ActuationGateway? gateway = null,
    TargetLimiter? targetLimiter = null,
    ISqlOwnershipRegistry? ownership = null,
    TargetProgress? progress = null) : IEntityController<SqlUser>
{
    /// <summary>The way to a disruptive or destructive action.</summary>
    private MsSqlOperator.Services.Actuation.ActuationGateway Gateway => gateway ?? MsSqlOperator.Services.Actuation.ActuationGateway.Default;

    // The clock is injected (TimeProvider.System by default) — time-dependent logic is testable.
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<ReconciliationResult<SqlUser>> ReconcileAsync(SqlUser entity, CancellationToken ct)
    {
        logger.LogDebug("Reconciling SqlUser {Name}", entity.Metadata.Name);

        var ns = entity.Metadata.NamespaceProperty;
        var name = entity.Metadata.Name;
        var login = entity.Spec.Login;
        if (login == null)
        {
            logger.LogWarning("SqlUser {Name} has no login", entity.Metadata.Name);
            return ReconciliationResult<SqlUser>.Success(entity);
        }

        entity.Status ??= new SqlUserStatus();
        var before = (entity.Status.Phase, entity.Status.ObservedGeneration, entity.Status.ReadyTargets, entity.Status.FailedTargets);
        entity.Status.ObservedGeneration = entity.Metadata.Generation ?? 0;

        // Defence in depth — the webhook rejects reserved logins, but it can be disabled
        // or set to failurePolicy=Ignore, and this path rewrites the password of whatever login it is
        // given. Rewriting 'sa' locks the operator out of the instance permanently.
        if (SqlIdentifierRules.CheckNotReserved(login.Name, "login.name") is { } reserved)
        {
            logger.LogError("SqlUser {Name} targets the reserved login {Login}; refusing", entity.Metadata.Name, login.Name);
            await eventPublisher.PublishAsync(entity, "ReservedLoginRefused", reserved, "Warning", ct);
            entity.Status.Phase = Phases.Failed;
            SetCondition(entity, "Ready", "False", "ReservedLogin", reserved);
            entity = await kubernetesClient.UpdateStatusAsync(entity, ct);
            return ReconciliationResult<SqlUser>.Success(entity, TimeSpan.FromMinutes(10));
        }

        // ── Compute effective expiration ──────────────────────
        var expiresIn = ComputeExpiration(entity);

        // ── Check if expired ──────────────────────────────────
        if (entity.Status.Expired)
        {
            // Revoked everywhere by an earlier pass, for this same spec: the state is still read on every
            // server, and only a login that is back is acted upon.
            var settled = entity.Status.RevokedAt != null && before.ObservedGeneration == entity.Status.ObservedGeneration
                && entity.Status.Conditions?.Any(c => c is { Type: "RevocationPending", Status: "False" }) == true;
            var hasPending = await HandleRevocationAsync(entity, ns, name, login, settled, ct);
            entity = await kubernetesClient.UpdateStatusAsync(entity, ct);

            // Keep requeuing while any target could not be revoked yet (RevocationPending condition
            // is the cross-reconcile source of truth — there is no per-target status array anymore).
            if (hasPending)
                return ReconciliationResult<SqlUser>.Success(entity, TimeSpan.FromSeconds(30));

            return ReconciliationResult<SqlUser>.Success(entity);
        }

        // ── Check for reactivation ────────────────────────────
        // ComputeExpiration already cleared Expired when the deadline was pushed to the future;
        // a lingering RevokedAt means we still have a disabled/dropped login to re-enable.
        List<ResolvedTarget>? resolvedTargets = null;
        if (entity.Status.RevokedAt != null)
        {
            resolvedTargets = await targetResolver.ResolveAsync(entity.Spec.Target, ns, ct);
            await HandleReactivationAsync(entity, resolvedTargets, login, ct);
        }

        // ── Resolve login password ────────────────────────────
        var loginPassword = await ResolveLoginPasswordAsync(login, ns, ct);
        if (loginPassword == null)
        {
            logger.LogWarning("Login password secret not found for SqlUser {Name}", entity.Metadata.Name);
            entity.Status.Phase = Phases.Pending;
            SetCondition(entity, "Ready", "False", "PasswordSecretMissing", "Login password secret not found");
            metrics.SetTargets("SqlUser", ns, name, 0, 0, 0);
            entity = await kubernetesClient.UpdateStatusAsync(entity, ct);
            return ReconciliationResult<SqlUser>.Success(entity, TimeSpan.FromSeconds(60));
        }

        // ── Resolve targets via selector ──────────────────────
        resolvedTargets ??= await targetResolver.ResolveWatchedAsync(entity.Spec.Target, ns, ct);

        var pass = new Pass();
        var failures = new List<string>();
        var deferred = new List<string>();
        var changed = new List<string>();
        foreach (var target in resolvedTargets)
        {
            var targetKey = $"{target.Kind}/{target.Name}";
            var overrides = FindOverride(entity, target);
            var fingerprint = TargetProgress.Fingerprint(entity.Status.ObservedGeneration.ToString(CultureInfo.InvariantCulture), loginPassword,
                target.Host, target.Port.ToString(CultureInfo.InvariantCulture), target.ReplicaCount?.ToString(CultureInfo.InvariantCulture), target.SaPassword);
            // This pass came back for a target that failed: not a reason to go again through the others.
            if (progress?.IsDone(entity.Metadata.Uid, targetKey, fingerprint) == true)
                continue;
            try
            {
                // A slot of the target's DDL sessions, shared with the other kinds.
                await using var slot = await targetLimiter.TryForTargetAsync(target.Kind, target.Namespace, target.Name, ct);
                if (slot is null)
                {
                    deferred.Add(targetKey);
                    metrics.TargetDeferred("SqlUser");
                    continue;
                }
                var remarks = pass.Remarks;
                if (await ProvisionTargetAsync(entity, target, overrides, login, loginPassword, pass, ct))
                    changed.Add(targetKey);
                if (pass.Remarks == remarks)
                    progress?.Converged(entity.Metadata.Uid, targetKey, fingerprint);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Cannot provision SqlUser {Name} on target {Kind}/{Target}", entity.Metadata.Name, target.Kind, target.Name);
                // The target only — the exception text (durations, counters) changes on every
                // pass and would rewrite the status each time; it goes to the event and the logs.
                failures.Add(targetKey);
                await eventPublisher.PublishAsync(entity, "ProvisionFailed",
                    $"Cannot provision login on {target.Kind}/{target.Name}: {ex.Message}", "Warning", ct);
            }
        }
        progress?.EndPass(entity.Metadata.Uid, complete: failures.Count == 0 && deferred.Count == 0);
        var provisioned = resolvedTargets.Count - failures.Count - deferred.Count;

        // ── Update status ─────────────────────────────────────
        // The condition must reflect the real provisioning outcome: a caught failure is
        // not success. Reporting Ready=True on a failed CREATE LOGIN masks the problem.
        entity.Status.TotalTargets = resolvedTargets.Count;
        entity.Status.ReadyTargets = provisioned;
        entity.Status.FailedTargets = failures.Count;
        ReportTargetRemarks(entity, pass, complete: failures.Count == 0 && deferred.Count == 0);

        if (resolvedTargets.Count == 0)
        {
            entity.Status.Phase = Phases.Pending;
            SetCondition(entity, "Ready", "False", "NoTargetsFound", "No targets matched the selector");
        }
        else if (failures.Count > 0)
        {
            entity.Status.Phase = provisioned > 0 ? "PartiallyProvisioned" : "Degraded";
            SetCondition(entity, "Ready", "False", "PartialError",
                $"Provisioned {provisioned}/{resolvedTargets.Count} target(s); {failures.Count} failed: {string.Join(", ", failures)} (see events)");
        }
        else if (deferred.Count > 0)
        {
            // Neither done nor failed: what the last complete pass said stands until the next one.
            (entity.Status.ObservedGeneration, entity.Status.ReadyTargets, entity.Status.FailedTargets) =
                (before.ObservedGeneration, before.ReadyTargets, before.FailedTargets);
            if (before.ObservedGeneration == 0)
                SetCondition(entity, "Ready", "False", "TargetBusy", $"Waiting for {string.Join(", ", deferred)}, busy with other resources");
        }
        else
        {
            entity.Status.Phase = Phases.Ready;
            entity.Status.AppliedLoginName = login.Name; // Persisted rename anchor
            SetCondition(entity, "Ready", "True", "UserConfigured", $"All {provisioned} target(s) provisioned");
        }

        // Once per pass, and only when there is something to say: published for every target at every
        // resync, it cost two writes to the API server each time and hid the other events.
        if (changed.Count == 0 && before.Phase != Phases.Ready && entity.Status.Phase == Phases.Ready)
            changed.AddRange(resolvedTargets.Select(t => $"{t.Kind}/{t.Name}"));
        if (changed.Count > 0)
            await eventPublisher.PublishAsync(entity, "TargetProvisioned",
                $"Login {login.Name} provisioned on {string.Join(", ", changed)}", ct: ct);

        metrics.SetTargets("SqlUser", ns, name, entity.Status.ReadyTargets, resolvedTargets.Count, entity.Status.FailedTargets);

        entity = await kubernetesClient.UpdateStatusAsync(entity, ct);

        // Come back soon for what was left behind; do not pin a long success requeue over a failure.
        TimeSpan? requeue = failures.Count > 0 ? TimeSpan.FromSeconds(30)
            : deferred.Count > 0 ? TargetLimiterExtensions.BusyRetryDelay
            : null;
        // An expiry is handled on time. It does not replace the resync: a drift, or a password rotated in
        // its Secret, would wait for a deadline that may be months away.
        if (expiresIn is { } left)
        {
            requeue ??= TimeSpan.FromSeconds(System.Security.Cryptography.RandomNumberGenerator.GetInt32(240, 360));
            requeue = left < requeue ? left : requeue;
        }
        return requeue is { } delay ? ReconciliationResult<SqlUser>.Success(entity, delay) : ReconciliationResult<SqlUser>.Success(entity);
    }

    /// <summary>What the targets of a pass have to say in the conditions of the resource.</summary>
    private sealed class Pass
    {
        /// <summary>The privileged grants refused, per target.</summary>
        public List<string> Denied { get; } = [];

        /// <summary>The AGs whose replicas know the login under different SIDs.</summary>
        public List<string> SidMismatches { get; } = [];

        public int Remarks => Denied.Count + SidMismatches.Count;
    }

    /// <summary>The conditions that sum up every target of the pass. A target found clean does not hide
    /// another one, and a condition is only cleared when all of them were gone through.</summary>
    private static void ReportTargetRemarks(SqlUser entity, Pass pass, bool complete)
    {
        if (pass.Denied.Count > 0)
            SetCondition(entity, "PrivilegedRolesDenied", "True", "TargetOptInMissing", string.Join("; ", pass.Denied));
        else if (complete)
            SetCondition(entity, "PrivilegedRolesDenied", "False", "NoPrivilegedRolesOrOptedIn", null);

        if (pass.SidMismatches.Count > 0)
            SetCondition(entity, "LoginSidMismatch", "True", "SidMismatch", string.Join(" ", pass.SidMismatches));
        else if (complete && entity.Status!.Conditions?.Any(c => c is { Type: "LoginSidMismatch", Status: "True" }) == true)
            SetCondition(entity, "LoginSidMismatch", "False", "SidsAligned", null);
    }

    public Task<ReconciliationResult<SqlUser>> DeletedAsync(SqlUser entity, CancellationToken ct)
    {
        logger.LogInformation("SqlUser {Name} deleted", entity.Metadata.Name);
        metrics.ForgetResource("SqlUser", entity.Metadata.NamespaceProperty, entity.Metadata.Name);
        progress?.Forget(entity.Metadata.Uid);
        return Task.FromResult(ReconciliationResult<SqlUser>.Success(entity));
    }

    // ── Expiration ────────────────────────────────────────────

    private TimeSpan? ComputeExpiration(SqlUser entity)
    {
        var expiration = entity.Spec.Expiration;
        if (expiration == null) return null;

        DateTime? effectiveExpiresAt = null;

        if (!string.IsNullOrEmpty(expiration.ExpiresAt) && DateTime.TryParse(expiration.ExpiresAt, null, DateTimeStyles.RoundtripKind, out var parsed))
        {
            effectiveExpiresAt = parsed.ToUniversalTime();
        }
        else if (!string.IsNullOrEmpty(expiration.Ttl))
        {
            var (valid, duration, _) = TtlParser.Parse(expiration.Ttl);
            if (valid && entity.Metadata.CreationTimestamp.HasValue)
                effectiveExpiresAt = entity.Metadata.CreationTimestamp.Value.ToUniversalTime() + duration;
        }

        if (effectiveExpiresAt == null) return null;

        entity.Status.EffectiveExpiresAt = effectiveExpiresAt.Value.ToString("O");

        if (_clock.GetUtcNow().UtcDateTime >= effectiveExpiresAt.Value)
        {
            entity.Status.Expired = true;
            return null;
        }

        // Reactivation: if the expiration was pushed into the future, clear expired state.
        // RevokedAt is intentionally left set so the reconcile loop knows it must re-enable the
        // login on every target before treating the user as fully active again.
        if (entity.Status.Expired)
        {
            entity.Status.Expired = false;
        }

        return effectiveExpiresAt.Value - _clock.GetUtcNow().UtcDateTime;
    }

    // ── Revocation ────────────────────────────────────────────

    /// <summary>
    /// True when this CR actually provisioned the login in SQL Server. The operator only
    /// ever destroys what it created: a pre-existing login that merely shares the name belongs to a DBA,
    /// and dropping it takes an application down.
    /// </summary>
    internal static bool OperatorProvisioned(SqlUser entity, LoginSpec login)
        => string.Equals(entity.Status?.AppliedLoginName, login.Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Idempotently applies the configured expiration action (Disable/Delete) to every resolved
    /// target on each reconcile. There is no per-target status array anymore, so revocation
    /// progress is recomputed from scratch each pass: success/failure is tracked in local counters,
    /// <c>RevokedAt</c> is stamped only once every target has been handled, and the
    /// <c>RevocationPending</c> condition is the cross-reconcile source of truth that drives requeue.
    /// Disabling/dropping a login that is already disabled/absent is treated as success (idempotent);
    /// <paramref name="settled"/> when an earlier pass finished, see <see cref="LoginRevocation"/>.
    /// Returns <c>true</c> while at least one target still needs work.
    /// </summary>
    private async Task<bool> HandleRevocationAsync(SqlUser entity, string ns, string name, LoginSpec login, bool settled, CancellationToken ct)
    {
        var action = entity.Spec.Expiration?.Action ?? "Disable";
        var terminateSessions = entity.Spec.Expiration?.TerminateSessions ?? true;
        var isDelete = action.Equals("Delete", StringComparison.OrdinalIgnoreCase);

        // Only destroy a login the operator actually provisioned. Status.AppliedLoginName
        // is stamped when the login is created/renamed by this CR; when it is absent, the login in SQL
        // Server was created by someone else and merely shares the name — dropping it (and its database
        // users, with a forced schema transfer to dbo) destroys a principal the operator never owned.
        if (isDelete && !OperatorProvisioned(entity, login))
        {
            await eventPublisher.PublishAsync(entity, "RevocationSkippedNotOwned",
                $"Expiration action Delete was skipped for login '{login.Name}': this SqlUser never provisioned it " +
                "(status.appliedLoginName is not set), so it belongs to someone else. Disable/drop it manually if intended.",
                "Warning", ct);
            SetCondition(entity, "RevocationPending", "False", "NotOwned", "Login was not provisioned by this resource");
            entity.Status.RevokedAt ??= _clock.GetUtcNow().UtcDateTime;
            return false;
        }

        var resolvedTargets = await targetResolver.ResolveAsync(entity.Spec.Target, ns, ct);

        var revoked = 0;
        var failures = new List<string>();
        var firstTransition = entity.Status.RevokedAt == null;

        foreach (var target in resolvedTargets)
        {
            // Every server on its own — a stopped replica no longer delays the revocation on
            // the others, and stays pending until it answers again. A busy target does not hold it
            // back either: without a slot in time, the access of the expired login is closed anyway.
            await using var slot = await targetLimiter.TryForTargetAsync(target.Kind, target.Namespace, target.Name, ct);
            var outcome = await LoginRevocation.RevokeAsync(target, login.Name, isDelete, terminateSessions,
                connectionFactory, kubernetesClient, sqlUserManager, sqlServerManager, logger, ct, Gateway, entity, ActuationIntent.SpecDeclared,
                sessionsKilledOn: entity.Status.RevokedServers, ownership: ownership, ownerUid: entity.Metadata.Uid, settled: settled);
            // Remembered, so that the sessions are killed once per revocation and per server.
            if (outcome.Killed.Count > 0)
                entity.Status.RevokedServers = [.. (entity.Status.RevokedServers ?? []).Union(outcome.Killed)];
            foreach (var (server, sessions) in outcome.RollingBack)
                await eventPublisher.PublishAsync(entity, "RevocationRollbackInProgress",
                    $"{sessions} killed session(s) of '{login.Name}' are still rolling back on {server}: the rollback of a long " +
                    "transaction can take as long as the transaction did.", "Warning", ct);
            if (outcome.Pending.Count == 0)
            {
                revoked++;
                continue;
            }
            failures.Add($"{target.Kind}/{target.Name}");
            await eventPublisher.PublishAsync(entity, "TargetUnreachable",
                $"Revocation pending on {string.Join(", ", outcome.Pending.Select(p => $"{p.Server} ({p.Error})"))}" +
                (outcome.Done.Count > 0 ? $"; already revoked on {string.Join(", ", outcome.Done)}" : ""), "Warning", ct);
        }

        var hasPending = failures.Count > 0;

        // Stamp the single RevokedAt only once every target has been handled.
        if (!hasPending)
            entity.Status.RevokedAt ??= _clock.GetUtcNow().UtcDateTime;

        entity.Status.Phase = Phases.Revoked;
        entity.Status.TotalTargets = resolvedTargets.Count;
        entity.Status.ReadyTargets = revoked;
        entity.Status.FailedTargets = failures.Count;
        metrics.SetTargets("SqlUser", ns, name, revoked, resolvedTargets.Count, failures.Count);

        // Emit the transition event only the first time we enter revocation.
        if (firstTransition && !hasPending)
        {
            var eventName = isDelete ? "UserDeleted" : "LoginRevoked";
            await eventPublisher.PublishAsync(entity, eventName,
                $"Login {login.Name} {action.ToLowerInvariant()}d on expired SqlUser", "Warning", ct);
        }

        SetCondition(entity, "Expired", "True", isDelete ? "UserDeleted" : "LoginRevoked",
            $"Expired at {entity.Status.EffectiveExpiresAt}");
        SetCondition(entity, "RevocationPending", hasPending ? "True" : "False",
            hasPending ? "PendingTargets" : "AllRevoked",
            hasPending ? $"{failures.Count}/{resolvedTargets.Count} target(s) not yet revoked: {string.Join(", ", failures)} (see events)" : null);

        return hasPending;
    }

    // ── Reactivation ──────────────────────────────────────────

    /// <summary>
    /// Re-enables the login on every resolved target, from the live server state: only a disabled login
    /// is enabled. <c>RevokedAt</c> is cleared once every server answered — one that was down would
    /// otherwise keep the login disabled for good, since the provisioning path never enables a login.
    /// </summary>
    private async Task HandleReactivationAsync(SqlUser entity, List<ResolvedTarget> resolvedTargets, LoginSpec login, CancellationToken ct)
    {
        logger.LogInformation("Reactivating SqlUser {Name}", entity.Metadata.Name);
        var complete = true;

        foreach (var target in resolvedTargets)
        {
            await using var slot = await targetLimiter.TryForTargetAsync(target.Kind, target.Namespace, target.Name, ct);
            if (slot is null)
            {
                complete = false;
                continue;
            }
            // Every server opened at once; one down does not keep the others disabled.
            var failed = await TargetConnections.ForEveryServerAsync(target, connectionFactory, kubernetesClient, async (connection, _) =>
            {
                // A login dropped by the Delete action is recreated by the normal provisioning path below.
                if (await sqlUserManager.IsLoginEnabledAsync(connection, login.Name, ct) is false)
                    await sqlUserManager.EnableLoginAsync(connection, login.Name, ct);
            }, ct);
            foreach (var (server, error) in failed)
                logger.LogWarning("Reactivation of SqlUser {Name} failed on {Server}: {Error}", entity.Metadata.Name, server, error);
            complete &= failed.Count == 0;
        }
        if (!complete)
            return; // the next pass goes on with it

        entity.Status!.RevokedAt = null;
        entity.Status.RevokedServers = null; // A later revocation kills the sessions again

        SetCondition(entity, "Expired", "False", "Reactivated", "User reactivated with new expiration");
        SetCondition(entity, "RevocationPending", "False", "Reactivated", null);
        await eventPublisher.PublishAsync(entity, "LoginReactivated", $"Login {login.Name} reactivated", ct: ct);
    }

    // ── Provisioning ──────────────────────────────────────────

    /// <summary>Reads the login and its database users as they are on the target, and writes only what
    /// differs from the spec. Returns whether something was written.</summary>
    private async Task<bool> ProvisionTargetAsync(SqlUser entity, ResolvedTarget target,
        TargetOverride? overrides, LoginSpec login, string loginPassword, Pass pass, CancellationToken ct)
    {
        var targetKey = $"{target.Kind}/{target.Name}";

        // Privileged server roles are only granted when the *target*
        // opts in via annotation. The reconcile is the authority — the webhook only warns (it can be
        // disabled, and the annotation can change after admission). The same gate covers the
        // server permissions that amount to the same power (CONTROL SERVER, IMPERSONATE ANY LOGIN…)
        // and every fixed server role, not just sysadmin/securityadmin/serveradmin.
        var requestedRoles = (overrides?.ServerRoles ?? entity.Spec.ServerRoles ?? [])
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var requestedPermissions = (overrides?.ServerPermissions ?? entity.Spec.ServerPermissions ?? [])
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var privileged = requestedRoles.Where(SqlIdentifierRules.PrivilegedServerRoles.Contains)
            .Concat(requestedPermissions.Where(SqlIdentifierRules.PrivilegedServerPermissions.Contains))
            .ToList();
        var denied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (privileged.Count > 0 && !await TargetAllowsPrivilegedRolesAsync(target, ct))
        {
            denied.UnionWith(privileged);
            pass.Denied.Add($"Privileged grant(s) {string.Join(", ", privileged)} not granted on {targetKey}: " +
                $"annotation {SqlIdentifierRules.AllowPrivilegedRolesAnnotation}=\"true\" missing on the target");
            await eventPublisher.PublishAsync(entity, "PrivilegedRolesDenied",
                $"Refused to grant {string.Join(", ", privileged)} on {targetKey} without target opt-in annotation", "Warning", ct);
        }

        var wanted = new ServerGrants(
            requestedRoles.Where(r => !denied.Contains(r)).ToList(),
            requestedPermissions.Where(p => !denied.Contains(p)).ToList());

        // What this resource granted on this target in earlier passes. Anything recorded there
        // that the spec no longer asks for is revoked below; the ledger only ever holds grants the
        // operator itself made, so a DBA's own grants are never touched.
        var ledger = GrantLedger.For(entity.Status!.AppliedGrants, targetKey);

        // Connections are opened eagerly for every replica, so a SQL error in the middle
        // of the loop leaked all the ones the `await using` had not reached yet. A finally disposes
        // them all, on every path.
        // The reachable replicas are provisioned now; an unreachable one fails the target
        // at the end (retried), instead of holding the whole pass on its timeouts.
        var (connections, unreachable) = await TargetConnections.OpenEveryServerPartialAsync(target, connectionFactory, kubernetesClient, ct);
        if (connections.Count == 0 && unreachable.Count > 0)
            throw new InvalidOperationException($"No server of {targetKey} is reachable: {string.Join("; ", unreachable.Select(u => $"{u.Server}: {u.Error}"))}");
        try
        {
            // One owner per login, checked on every server before anything is touched — a
            // login shared by two SqlUsers had its password swing between their two Secrets.
            // The grants recorded on each server come back with the claim: a recreated CR
            // (GitOps, empty status) still revokes what is no longer wanted.
            var records = await ClaimLoginAsync(entity, connections, login.Name, targetKey, ct);

            var changed = await RenameLoginAsync(entity, connections, login.Name, ct);
            var states = await Task.WhenAll(connections.Select(c => sqlUserManager.ReadLoginStateAsync(c.Connection, login.Name, loginPassword, ct)));

            // One SID on every replica, decided BEFORE any login is created. It used to be read
            // from ordinal 0 after creating the login there: a rebuilt replica 0 minted a fresh SID that
            // the other replicas (and every database user) did not have, and users were orphaned after
            // the next failover.
            var sid = target.IsAvailabilityGroup
                ? await ResolveAgLoginSidAsync(entity, target, connections, states, login.Name, pass, ct)
                : null;

            // Server-level grants made earlier and no longer wanted (removed from the spec, or no longer
            // allowed because the target's opt-in was withdrawn) are revoked on every replica.
            // The desired ones are recorded before granting, so a pass failing half-way still knows
            // what it may have granted.
            var stale = new ServerGrants(ledger.Stale(GrantLedger.ServerRole, wanted.Roles), ledger.Stale(GrantLedger.ServerPermission, wanted.Permissions));
            ledger.AddRange(GrantLedger.ServerRole, wanted.Roles);
            ledger.AddRange(GrantLedger.ServerPermission, wanted.Permissions);

            Task<bool> ProvisionServerAsync(int i) => ProvisionLoginAsync(entity, connections[i].Connection, connections[i].ReplicaName ?? targetKey,
                login, loginPassword, sid, states[i], records[i], wanted, stale, ct);

            var first = 0;
            if (sid is null && connections.Count > 1)
            {
                // The first login created on an AG fixes the SID for the remaining replicas.
                changed |= await ProvisionServerAsync(0);
                sid = await sqlUserManager.GetLoginSidAsync(connections[0].Connection, login.Name, ct);
                first = 1;
            }
            // Each server has its own login: they are written at once. All of them end before the
            // connections are closed, whichever fails.
            changed |= (await Task.WhenAll(Enumerable.Range(first, connections.Count - first).Select(ProvisionServerAsync))).Contains(true);

            ledger.Replace(GrantLedger.ServerRole, wanted.Roles);
            ledger.Replace(GrantLedger.ServerPermission, wanted.Permissions);

            var dbPermissions = overrides?.DatabasePermissions ?? entity.Spec.DatabasePermissions ?? [];
            // Also once with an empty ledger, so that the records left in the databases are read.
            var databaseRecordsUnread = ownership is not null && OwnerOf(entity) is not null && !ledger.DatabaseRecordsRead;
            if (connections.Count > 0 && (dbPermissions.Count > 0 || ledger.Databases.Count > 0 || databaseRecordsUnread))
            {
                if (target.IsAvailabilityGroup)
                {
                    // Through the actual PRIMARY: ordinal 0 is wrong after any failover, and AG
                    // replication propagates database-level changes anyway.
                    await using var primary = await TargetConnections.OpenPrimaryAsync(target, connectionFactory, targetResolver, ct)
                        ?? throw new InvalidOperationException($"No primary replica reachable on {targetKey}; database permissions not applied.");
                    changed |= await ApplyDatabaseGrantsAsync(entity, primary, login.Name, dbPermissions, ledger, ct);
                }
                else
                {
                    changed |= await ApplyDatabaseGrantsAsync(entity, connections[0].Connection, login.Name, dbPermissions, ledger, ct);
                }
            }

            // Partial success — the others are provisioned, the unreachable ones retried.
            if (unreachable.Count > 0)
                throw new InvalidOperationException($"Provisioned on the reachable servers of {targetKey}; unreachable: " +
                    string.Join("; ", unreachable.Select(u => $"{u.Server} ({u.Error})")));
            return changed;
        }
        finally
        {
            foreach (var (connection, _) in connections)
                await connection.DisposeAsync();

            entity.Status!.AppliedGrants = ledger.Merge(entity.Status.AppliedGrants);
        }
    }

    /// <summary>spec.login.name changed → native rename (SID preserved), never an orphaned old login +
    /// fresh new one.</summary>
    private async Task<bool> RenameLoginAsync(SqlUser entity, List<(SqlConnection Connection, string? ReplicaName)> connections,
        string loginName, CancellationToken ct)
    {
        if (entity.Status?.AppliedLoginName is not { } appliedName || appliedName.Equals(loginName, StringComparison.OrdinalIgnoreCase))
            return false;
        var renamed = await Task.WhenAll(connections.Select(async c =>
        {
            if (await sqlUserManager.LoginExistsAsync(c.Connection, loginName, ct)
                || !await sqlUserManager.LoginExistsAsync(c.Connection, appliedName, ct))
                return false;
            await sqlUserManager.RenameLoginAsync(c.Connection, appliedName, loginName, ct);
            logger.LogInformation("Renamed login {Old} to {New} on {Target}", appliedName, loginName, c.ReplicaName ?? c.Connection.DataSource);
            // The new name was claimed above; the old one is no longer a login here.
            if (ownership is not null && OwnerOf(entity) is { } renamedBy)
                await ownership.ReleasePrincipalAsync(c.Connection, appliedName, renamedBy.Uid, ct);
            return true;
        }));
        return renamed.Contains(true);
    }

    /// <summary>The login of one server: created, or brought back to the spec where <paramref name="state"/>
    /// differs from it. A grant lost by hand is made again; a stale one is revoked where it is still held.</summary>
    private async Task<bool> ProvisionLoginAsync(SqlUser entity, SqlConnection connection, string server, LoginSpec login, string password,
        byte[]? sid, LoginState? state, OwnedPrincipal? record, ServerGrants wanted, ServerGrants stale, CancellationToken ct)
    {
        var changed = false;
        if (state is null)
        {
            await sqlUserManager.CreateLoginAsync(connection, login.Name, password, login.DefaultDatabase, login.CheckPolicy, login.CheckExpiration, sid, ct);
            logger.LogInformation("Created login {Login} on {Target}", login.Name, server);
            state = new LoginState(sid, Enabled: true, PasswordMatches: true, [], []);
            changed = true;
        }
        else if (!state.PasswordMatches)
        {
            // Secret rotation. Only when the password really differs — an ALTER on every
            // pass reset the password age and made CHECK_EXPIRATION meaningless.
            await sqlUserManager.AlterLoginPasswordAsync(connection, login.Name, password, ct);
            changed = true;
        }

        // To grant, the names are compared as they are spelled: on a server where the case matters, a role
        // that only looks like the wanted one is not it. To revoke, whatever the case.
        foreach (var role in wanted.Roles.Except(state.Roles, StringComparer.Ordinal))
        {
            await sqlUserManager.AddServerRoleMemberAsync(connection, login.Name, role, ct);
            changed = true;
        }
        foreach (var perm in wanted.Permissions.Except(state.Permissions, StringComparer.OrdinalIgnoreCase))
        {
            await sqlUserManager.GrantServerPermissionAsync(connection, login.Name, perm, ct);
            changed = true;
        }

        var recorded = ServerGrants.FromJson(record?.ServerGrants);
        foreach (var role in StillHeld(stale.Roles.Concat(recorded.Roles), wanted.Roles, state.Roles))
        {
            await sqlUserManager.DropServerRoleMemberAsync(connection, login.Name, role, ct);
            changed = true;
        }
        foreach (var perm in StillHeld(stale.Permissions.Concat(recorded.Permissions), wanted.Permissions, state.Permissions))
        {
            await sqlUserManager.RevokeServerPermissionAsync(connection, login.Name, perm, ct);
            changed = true;
        }

        var grants = wanted.ToJson();
        if (ownership is not null && OwnerOf(entity) is { } owner && grants != record?.ServerGrants)
            await ownership.RecordServerGrantsAsync(connection, login.Name, owner.Uid, grants, ct);
        return changed;
    }

    /// <summary>What was <paramref name="granted"/>, is no longer <paramref name="wanted"/> and is still
    /// <paramref name="held"/>, spelled as the server spells it.</summary>
    private static List<string> StillHeld(IEnumerable<string> granted, IEnumerable<string> wanted, IEnumerable<string> held)
    {
        var stale = granted.Except(wanted, StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return stale.Count == 0 ? [] : held.Where(stale.Contains).ToList();
    }

    /// <summary>
    /// Grants the database-level permissions of the spec on the writable endpoint, and revokes the
    /// ones this resource granted earlier and the spec no longer asks for — including the
    /// whole database user of a database that left the scope, when the operator created it. The state of
    /// all these databases is read first, in one request for about fifty of them.
    /// </summary>
    private async Task<bool> ApplyDatabaseGrantsAsync(SqlUser entity, SqlConnection dbConn, string login,
        List<DatabasePermissionSpec> dbPermissions, GrantLedger ledger, CancellationToken ct)
    {
        var allDatabases = await sqlServerManager.GetDatabaseNamesAsync(dbConn, ct);
        var wanted = WantedDatabaseGrants(allDatabases, dbPermissions);
        var owner = ownership is not null ? OwnerOf(entity) : null;

        // An empty ledger (a recreated CR, a lost status) is rebuilt, once, from the records
        // left on the database users: what they say was granted is then revoked like any stale grant.
        var rebuild = owner is not null && !ledger.DatabaseRecordsRead;
        var known = ledger.Databases.ToHashSet(StringComparer.Ordinal);
        var databases = rebuild ? allDatabases : allDatabases.Where(db => wanted.ContainsKey(db) || known.Contains(db)).ToList();
        var states = await sqlUserManager.ReadDatabaseUserStatesAsync(dbConn, databases, login, ct);

        var changed = false;
        foreach (var db in databases.Where(db => !states.Unreadable.ContainsKey(db)))
        {
            var user = states.In(db);
            var granted = ledger.InDatabase(db);
            // Also outside a rebuild: the ledger forgets a database while it is not writable.
            if (owner is not null && user?.Grants is { } record && (rebuild || user.OwnerUid == owner.Uid))
                granted = granted.Union(DatabaseGrants.FromJson(record));

            if (!wanted.TryGetValue(db, out var grants))
            {
                changed |= await RevokeInDatabaseAsync(dbConn, db, login, user, granted, DatabaseGrants.None, ct);
                if (user is not null && granted.User)
                {
                    await DropDatabaseUserAsync(entity, dbConn, db, login, ct);
                    changed = true;
                }
                // A user the operator did not create stays there, without the record of the operator.
                else if (owner is not null && user?.Grants is not null)
                {
                    await sqlUserManager.WriteUserGrantsAsync(dbConn, db, login, owner.Uid, null, ct);
                }
                ledger.ForgetDatabase(db);
                continue;
            }

            if (user is null)
            {
                await sqlUserManager.CreateDatabaseUserAsync(dbConn, db, login, login, ct);
                granted = granted with { User = true };
                changed = true;
            }
            grants = grants with { User = granted.User };
            // Recorded before granting: a pass that fails half-way still knows what it may have granted.
            ledger.SetDatabase(db, granted.Union(grants));

            foreach (var role in grants.Roles.Except(user?.Roles ?? [], StringComparer.Ordinal))
            {
                await sqlUserManager.AddRoleMemberAsync(dbConn, db, login, role, ct);
                changed = true;
            }
            foreach (var permission in grants.Schema.Except(user?.SchemaPermissions ?? [], StringComparer.Ordinal))
            {
                var (schema, name) = GrantLedger.Split2(permission);
                await sqlUserManager.GrantSchemaPermissionAsync(dbConn, db, login, schema, name, ct);
                changed = true;
            }
            changed |= await RevokeInDatabaseAsync(dbConn, db, login, user, granted, grants, ct);
            ledger.SetDatabase(db, grants);

            // The record on the database user, written only when it changes.
            var json = grants.ToJson();
            if (owner is not null && (user?.Grants != json || user.OwnerUid != owner.Uid))
                await sqlUserManager.WriteUserGrantsAsync(dbConn, db, login, owner.Uid, json, ct);
        }

        // Nothing is known of a database that did not answer: its entries stay, and the target is retried.
        if (states.Unreadable.Count > 0)
            throw new InvalidOperationException("Database permissions not applied in " +
                string.Join(", ", states.Unreadable.Select(u => $"{u.Key} ({u.Value})")));

        foreach (var gone in ledger.Databases.Except(allDatabases, StringComparer.Ordinal).ToList())
            ledger.ForgetDatabase(gone);
        if (rebuild)
            ledger.MarkDatabaseRecordsRead();
        return changed;
    }

    /// <summary>What the spec grants in each database it selects. Every entry is checked before anything is
    /// written: an invalid one used to stop the pass after the first databases.</summary>
    private Dictionary<string, DatabaseGrants> WantedDatabaseGrants(List<string> allDatabases, List<DatabasePermissionSpec> dbPermissions)
    {
        var wanted = new Dictionary<string, DatabaseGrants>(StringComparer.Ordinal);
        foreach (var dbPerm in dbPermissions)
        {
            // An entry without databases nor databaseFilter used to mean "every user database".
            if (dbPerm.Databases is not { Count: > 0 } && dbPerm.DatabaseFilter is null)
                throw new InvalidOperationException(
                    "A databasePermissions entry names neither databases nor a databaseFilter; refusing to apply it to every database.");

            var grants = DatabaseGrants.Of(false, dbPerm.Roles ?? [], (dbPerm.SchemaPermissions ?? [])
                .SelectMany(sp => sp.Permissions.Select(perm => GrantLedger.Join(sp.Schema, perm.ToUpperInvariant()))));
            foreach (var db in databaseFilter.Apply(allDatabases, dbPerm.Databases, dbPerm.DatabaseFilter))
                wanted[db] = wanted.TryGetValue(db, out var others) ? others.Union(grants) : grants;
        }
        return wanted;
    }

    /// <summary>Revokes in one database what was <paramref name="granted"/> and is no longer
    /// <paramref name="wanted"/>.</summary>
    private async Task<bool> RevokeInDatabaseAsync(SqlConnection dbConn, string db, string login, DatabaseUserState? user,
        DatabaseGrants granted, DatabaseGrants wanted, CancellationToken ct)
    {
        if (user is null)
            return false;
        var roles = StillHeld(granted.Roles, wanted.Roles, user.Roles);
        foreach (var role in roles)
            await sqlUserManager.DropRoleMemberAsync(dbConn, db, login, role, ct);
        var permissions = StillHeld(granted.Schema, wanted.Schema, user.SchemaPermissions);
        foreach (var stale in permissions)
        {
            var (schema, permission) = GrantLedger.Split2(stale);
            await sqlUserManager.RevokeSchemaPermissionAsync(dbConn, db, login, schema, permission, ct);
        }
        return roles.Count + permissions.Count > 0;
    }

    /// <summary>The database left the spec — a human declared the drop.</summary>
    private async Task DropDatabaseUserAsync(SqlUser entity, SqlConnection dbConn, string db, string login, CancellationToken ct)
    {
        try
        {
            await Gateway.DropDatabaseUserAsync(entity, sqlUserManager, dbConn, db, login, dbConn.DataSource, ActuationIntent.SpecDeclared, ct);
        }
        catch (SqlException)
        {
            // The user owns a schema: hand it to dbo, then drop.
            await sqlUserManager.TransferSchemaOwnershipAsync(dbConn, db, login, ct);
            await Gateway.DropDatabaseUserAsync(entity, sqlUserManager, dbConn, db, login, dbConn.DataSource, ActuationIntent.SpecDeclared, ct);
        }
    }

    /// <summary>
    /// The SID the login must carry on every replica of an AG: the one it already has where
    /// it exists, the primary's when replicas disagree (database users are mapped to the primary's
    /// SID and replicated). A disagreement is reported: it orphans database users after a failover
    /// and is only fixed by recreating the login on the diverging replica.
    /// </summary>
    private async Task<byte[]?> ResolveAgLoginSidAsync(SqlUser entity, ResolvedTarget target,
        List<(SqlConnection Connection, string? ReplicaName)> connections, LoginState?[] states, string loginName, Pass pass, CancellationToken ct)
    {
        var sids = new List<(string? Replica, byte[] Sid)>();
        for (var i = 0; i < connections.Count; i++)
            if (states[i]?.Sid is { } existing)
                sids.Add((connections[i].ReplicaName, existing));

        var distinct = sids.Select(s => Convert.ToHexString(s.Sid)).Distinct().ToList();
        if (distinct.Count <= 1)
            return sids.Count == 0 ? null : sids[0].Sid;

        var primary = await targetResolver.FindPrimaryReplicaAsync(
            target.Name, target.Namespace, target.SaPassword, target.ReplicaCount ?? 3, ct);
        byte[]? primarySid = null;
        if (primary is { } p)
        {
            await using var primaryConn = p.Connection;
            primarySid = await sqlUserManager.GetLoginSidAsync(primaryConn, loginName, ct);
        }

        var diverging = sids.Where(s => primarySid is null || !s.Sid.AsSpan().SequenceEqual(primarySid)).Select(s => s.Replica);
        var message =
            $"Login '{loginName}' has different SIDs across the replicas of {target.Kind}/{target.Name} " +
            $"(diverging: {string.Join(", ", diverging)}). Database users are orphaned on those replicas after a failover: " +
            "drop the login there and let the operator recreate it with the primary's SID.";
        pass.SidMismatches.Add(message);
        await eventPublisher.PublishAsync(entity, "LoginSidMismatch", message, "Warning", ct);
        return primarySid ?? sids[0].Sid;
    }

    // ── Helpers ───────────────────────────────────────────────

    private async Task<string?> ResolveLoginPasswordAsync(LoginSpec login, string ns, CancellationToken ct)
    {
        if (login.PasswordSecretRef == null) return null;
        return await ResolveSecretValueAsync(login.PasswordSecretRef, ns, ct);
    }

    private Task<string?> ResolveSecretValueAsync(SecretReference secretRef, string ns, CancellationToken ct)
        // Null only on 404; transport errors propagate (runtime backoff).
        => SecretValues.TryGetAsync(kubernetesClient, secretRef, ns, ct);

    private static TargetOverride? FindOverride(SqlUser entity, ResolvedTarget target)
    {
        if (entity.Spec.Overrides == null) return null;
        return target.Kind switch
        {
            TargetKinds.Instance => entity.Spec.Overrides.FirstOrDefault(o => o.Instance == target.Name),
            TargetKinds.AvailabilityGroup => entity.Spec.Overrides.FirstOrDefault(o => o.AvailabilityGroup == target.Name),
            _ => null
        };
    }

    /// <summary>Reads the opt-in annotation on the resolved target CR (fresh GET — the
    /// annotation may change at any time, the reconcile must see the current value).</summary>
    private async Task<bool> TargetAllowsPrivilegedRolesAsync(ResolvedTarget target, CancellationToken ct)
    {
        var annotations = await TargetConnections.GetAnnotationsAsync(target, kubernetesClient, ct);
        return SqlIdentifierRules.AllowsPrivilegedRoles(annotations);
    }

    private static void SetCondition(SqlUser entity, string type, string status, string reason, string? message)
        => ConditionOps.Set(entity.Status!.Conditions ??= [], type, status, reason, message);

    // ── Ownership recorded in SQL ─────────────────────

    internal const string LoginOwnedByAnotherResourceCondition = "LoginOwnedByAnotherResource";

    /// <summary>The owner identity of this resource; null without a UID (it cannot own anything).</summary>
    private static ResourceOwner? OwnerOf(SqlUser entity)
        => entity.Metadata.Uid is { Length: > 0 } uid
            ? new ResourceOwner("SqlUser", entity.Metadata.NamespaceProperty, entity.Metadata.Name, uid)
            : null;

    /// <summary>
    /// The ownership record of the login on every server, claimed where it is missing. Owned by another
    /// SqlUser that still exists: refused (condition, event), nothing touched on any server. Owned by one
    /// that is gone (a CR recreated by GitOps has a new UID): taken over, and said so. The records are read
    /// all at once; the missing ones are claimed in the order of the servers, so that two SqlUsers that
    /// want the same login meet on the first one.
    /// </summary>
    private async Task<OwnedPrincipal?[]> ClaimLoginAsync(SqlUser entity, List<(SqlConnection Connection, string? ReplicaName)> connections,
        string login, string targetKey, CancellationToken ct)
    {
        if (ownership is null || OwnerOf(entity) is not { } owner)
            return new OwnedPrincipal?[connections.Count];
        var records = await Task.WhenAll(connections.Select(c => ownership.GetPrincipalAsync(c.Connection, login, ct)));
        for (var i = 0; i < records.Length; i++)
        {
            if (records[i]?.Owner.Uid == owner.Uid)
                continue;
            var (connection, replicaName) = connections[i];
            var server = replicaName ?? targetKey;
            var record = await ownership.ClaimPrincipalAsync(connection, login, owner, ct);
            if (record.Owner.Uid != owner.Uid)
            {
                if (await StillExistsAsync(record.Owner, ct))
                {
                    var message = $"Login '{login}' on {server} is owned by {record.Owner}: two SqlUsers cannot share a login. " +
                                  "Nothing was changed on it.";
                    SetCondition(entity, LoginOwnedByAnotherResourceCondition, "True", "OwnedByAnotherResource", message);
                    await eventPublisher.PublishAsync(entity, "LoginOwnedByAnotherResource", message, "Warning", ct);
                    throw new InvalidOperationException(message);
                }
                if (!await ownership.TakeOverPrincipalAsync(connection, login, record.Owner.Uid, owner, ct))
                    throw new InvalidOperationException($"The ownership of login '{login}' on {server} changed meanwhile; retrying.");
                await eventPublisher.PublishAsync(entity, "LoginOwnershipTakenOver",
                    $"Login '{login}' on {server} belonged to {record.Owner} (uid {record.Owner.Uid}), which no longer exists: it is " +
                    "now owned by this SqlUser, with the grants recorded for it.", ct: ct);
            }
            records[i] = record;
        }
        if (entity.Status!.Conditions?.Any(c => c is { Type: LoginOwnedByAnotherResourceCondition, Status: "True" }) == true)
            SetCondition(entity, LoginOwnedByAnotherResourceCondition, "False", "LoginOwned", null);
        return records;
    }

    /// <summary>Whether the owner of a record still exists — same name and same UID.</summary>
    private async Task<bool> StillExistsAsync(ResourceOwner owner, CancellationToken ct)
    {
        if (owner.Kind != "SqlUser")
            return true; // not ours to judge: kept
        var current = await kubernetesClient.GetAsync<SqlUser>(owner.Name, owner.Namespace, ct);
        return current?.Metadata.Uid == owner.Uid;
    }
}
