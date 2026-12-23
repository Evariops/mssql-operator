using Microsoft.Extensions.Logging;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Operator.Abstractions;
using MsSqlOperator.Operator.Client;
using MsSqlOperator.Services.ConnectionFactory;
using MsSqlOperator.Services.Kubernetes;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.Finalizers;

/// <summary>
/// Deleting a SqlConfiguration left its sp_configure values and trace flags active — and
/// the record of which flags it owned went away with the CR, so nothing could ever turn them off.
/// The finalizer restores, on every instance it changed, the values it found and turns off the
/// flags it turned on. And forgets the msdb records of what it owned — left
/// behind, they still named the deleted configuration as the owner of a flag it no longer held.
/// </summary>
public class SqlConfigurationFinalizer(
    ILogger<SqlConfigurationFinalizer> logger,
    IKubernetesClient kubernetesClient,
    ISqlConnectionFactory connectionFactory,
    ISqlServerManager sqlServerManager,
    IEventPublisher eventPublisher,
    ISqlOwnershipRegistry? ownership = null,
    TargetLimiter? targetLimiter = null) : IEntityFinalizer<SqlConfiguration>
{
    public string Identifier => "mssql-operator.evariops.com/sqlconfiguration-finalizer";

    public async Task<ReconciliationResult<SqlConfiguration>> FinalizeAsync(SqlConfiguration entity, CancellationToken ct)
    {
        var ledger = ConfigurationLedger.Load(entity);
        if (ledger.IsEmpty)
            return ReconciliationResult<SqlConfiguration>.Success(entity);

        var ns = entity.Metadata.NamespaceProperty;
        var instances = await kubernetesClient.ListAsync<SqlInstance>(ns, null, ct);
        var ags = await kubernetesClient.ListAsync<SqlAvailabilityGroup>(ns, null, ct);
        var everyTarget = ConfigTarget.Build(instances, ags, ns);
        ledger.AdoptReplicaKeys(everyTarget);
        var index = everyTarget.ToDictionary(t => t.Key, StringComparer.Ordinal);

        // An instance that is gone took its settings with it.
        var changed = ledger.Instances.Where(index.ContainsKey).Select(i => index[i]).ToList();
        var failed = new List<(string Instance, string Error)>();
        var restored = new List<string>();
        var busy = new List<string>();
        foreach (var group in changed.GroupBy(t => (Kind: t.OwnerKind, Name: t.Owner)))
        {
            await using var slot = await targetLimiter.TryForTargetAsync(group.Key.Kind, ns, group.Key.Name, ct);
            if (slot is null)
            {
                busy.Add(group.Key.Name);
                continue;
            }
            if (await SecretValues.TryGetAsync(kubernetesClient, group.First().SaPasswordRef, ns, ct) is not { } saPassword)
            {
                failed.AddRange(group.Select(t => (t.Key, $"SA password of {group.Key.Name} not found")));
                continue;
            }
            var failures = await ConfigTarget.ForEachAsync(group, connectionFactory, saPassword, async (target, connection) =>
            {
                await ledger.RevertAsync(sqlServerManager, connection, target, ct);
                if (ownership is not null && entity.Metadata.Uid is { Length: > 0 } uid)
                {
                    var owner = new ResourceOwner("SqlConfiguration", ns, entity.Metadata.Name, uid);
                    await ownership.ForgetOwnedChangesAsync(connection, owner, ct);
                }
                restored.Add(target.Key);
                logger.LogInformation("SqlConfiguration {Name}: restored the settings it changed on {Instance}", entity.Metadata.Name, target.Instance);
            }, ct);
            failed.AddRange(failures.Select(f => (f.Server.Key, f.Error.Message)));
        }

        foreach (var (instance, error) in failed)
            logger.LogWarning("SqlConfiguration {Name}: could not restore the settings it changed on {Instance}: {Error}", entity.Metadata.Name, instance, error);
        if (failed.Count > 0 && entity.Metadata.Annotations?.TryGetValue("mssql-operator.evariops.com/force-finalize", out var force) == true && force == "true")
        {
            await eventPublisher.PublishAsync(entity, "SqlArtifactsOrphaned",
                $"Settings were not restored (force-finalize) on {string.Join("; ", failed.Select(f => $"{f.Instance}: {f.Error}"))}", "Warning", ct);
            failed.Clear();
        }
        if (failed.Count == 0 && busy.Count == 0)
            return ReconciliationResult<SqlConfiguration>.Success(entity);

        await ForgetAsync(entity, restored, everyTarget, ct);
        return ReconciliationResult<SqlConfiguration>.Failure(entity, failed.Count > 0
            ? $"Could not restore the settings changed on {string.Join("; ", failed.Select(f => $"{f.Instance}: {f.Error}"))}. Set the force-finalize annotation to give up."
            : $"Waiting to restore the settings changed on {string.Join(", ", busy)}, busy with other resources");
    }

    /// <summary>The next pass does not go again to the servers that are done. Best effort: without it, it
    /// finds nothing left to restore there.</summary>
    private async Task ForgetAsync(SqlConfiguration entity, List<string> restored, List<ConfigTarget> everyTarget, CancellationToken ct)
    {
        if (restored.Count == 0)
            return;
        var left = ConfigurationLedger.Load(entity);
        left.AdoptReplicaKeys(everyTarget);
        foreach (var instance in restored)
            left.Forget(instance);
        left.Save(entity.Status ??= new SqlConfigurationStatus());
        try
        {
            await kubernetesClient.UpdateStatusAsync(entity, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Could not record the servers SqlConfiguration {Name} is done with", entity.Metadata.Name);
        }
    }
}
