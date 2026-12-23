using k8s.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Operator;
using MsSqlOperator.Operator.Client;

namespace MsSqlOperator.Services.Control;

/// <summary>
/// A control record lives as long as its resource or its volumes do — it survives the
/// deletion and the recreation of the resource, but not the end of the data it protects. Every
/// 30 minutes the records whose resource and PVCs are both gone are deleted. The leader does it, the one
/// replica whose watches know the resources: a record whose resource they show is kept without a read, and
/// any other is checked on the API server before it is deleted.
/// </summary>
public sealed class ControlRecordSweeper(ControlRegistry registry, IKubernetesClient client, ILogger<ControlRecordSweeper> logger,
    Operator.Runtime.IResourceCache? resourceCache = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            // Not the leader, or watches that just started: the next sweep comes in 30 minutes.
            if (resourceCache is not null && (resourceCache.List<SqlAvailabilityGroup>() is null || resourceCache.List<SqlInstance>() is null))
                continue;
            try
            {
                await registry.SweepAsync(StillNeededAsync, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Control record sweep failed; next one in 30 minutes");
            }
        }
    }

    internal async Task<bool> StillNeededAsync(SqlControlRecord record, CancellationToken ct)
    {
        var ns = record.Metadata.NamespaceProperty;
        var owner = record.Spec.Owner;
        if (IsWatched<SqlAvailabilityGroup>(ns, owner) || IsWatched<SqlInstance>(ns, owner))
            return true;
        var exists = owner.Kind switch
        {
            "SqlAvailabilityGroup" => await client.GetAsync<SqlAvailabilityGroup>(owner.Name, ns, ct) is not null,
            "SqlInstance" => await client.GetAsync<SqlInstance>(owner.Name, ns, ct) is not null,
            _ => true,
        };
        if (exists)
            return true;
        var pvcs = await client.ListAsync<V1PersistentVolumeClaim>(ns, null, ct);
        // The claims of a StatefulSet are named <template>-<owner>-<ordinal>.
        return pvcs.Any(p => p.Metadata.Name.Contains($"-{owner.Name}-", StringComparison.Ordinal));
    }

    private bool IsWatched<T>(string ns, ControlOwner owner) where T : class, k8s.IKubernetesObject<V1ObjectMeta>
        => owner.Kind == typeof(T).Name && resourceCache is not null && resourceCache.TryGet<T>(ns, owner.Name, out var resource) && resource is not null;
}
