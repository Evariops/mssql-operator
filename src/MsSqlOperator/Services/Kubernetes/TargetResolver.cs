using k8s;
using k8s.Models;
using MsSqlOperator.Operator.Client;
using MsSqlOperator.Operator.Runtime;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Services.ConnectionFactory;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.Services.Kubernetes;

public class TargetResolver(
    ILogger<TargetResolver> logger,
    IKubernetesClient kubernetesClient,
    ISqlConnectionFactory connectionFactory,
    MsSqlOperator.Services.Health.IAgStateStore? stateStore = null,
    IResourceCache? resourceCache = null) : ITargetResolver
{
    /// <summary>Reads made at once: a selector may name a whole fleet.</summary>
    private const int ReadBatch = 16;

    public Task<List<ResolvedTarget>> ResolveAsync(TargetSelector selector, string crNamespace, CancellationToken ct = default)
        => ResolveAsync(selector, crNamespace, cache: null, ct);

    public Task<List<ResolvedTarget>> ResolveWatchedAsync(TargetSelector selector, string crNamespace, CancellationToken ct = default)
        => ResolveAsync(selector, crNamespace, resourceCache, ct);

    /// <summary>
    /// The targets, matched by labels first and then named, each once. Resolution never leaves the
    /// namespace of the custom resource. The Secrets are read once each for the whole call — a fleet
    /// shares its sa Secret — and not kept after it.
    /// </summary>
    private async Task<List<ResolvedTarget>> ResolveAsync(TargetSelector selector, string ns, IResourceCache? cache, CancellationToken ct)
    {
        var secrets = new Dictionary<string, Task<V1Secret?>>(StringComparer.Ordinal);
        Task<string?> PasswordAsync(SecretReference secretRef)
        {
            if (!secrets.TryGetValue(secretRef.Name, out var read))
                secrets[secretRef.Name] = read = kubernetesClient.GetAsync<V1Secret>(secretRef.Name, ns, ct);
            return SecretValues.TryGetAsync(read, secretRef);
        }

        var instances = MatchedAsync<SqlInstance>(selector, ns, cache, ct);
        var ags = MatchedAsync<SqlAvailabilityGroup>(selector, ns, cache, ct);
        await Task.WhenAll(instances, ags);

        // A Secret that cannot be read fails the whole resolution here; for a target named one by one,
        // below, it only leaves that target out.
        var resolved = await InBatchesAsync(await instances, i => ResolveInstanceAsync(i, ns, PasswordAsync));
        resolved.AddRange(await InBatchesAsync(await ags, a => ResolveAgAsync(a, ns, PasswordAsync)));

        var namedInstances = Named(selector.Instances, await instances);
        resolved.AddRange(await InBatchesAsync(await InBatchesAsync(namedInstances, n => NamedAsync<SqlInstance>(n, ns, cache, ct)),
            i => OrSkippedAsync(i, () => ResolveInstanceAsync(i!, ns, PasswordAsync), ct)));
        var namedAgs = Named(selector.AvailabilityGroups, await ags);
        resolved.AddRange(await InBatchesAsync(await InBatchesAsync(namedAgs, n => NamedAsync<SqlAvailabilityGroup>(n, ns, cache, ct)),
            a => OrSkippedAsync(a, () => ResolveAgAsync(a!, ns, PasswordAsync), ct)));

        return [.. resolved.OfType<ResolvedTarget>()];
    }

    private async Task<IReadOnlyList<T>> MatchedAsync<T>(TargetSelector selector, string ns, IResourceCache? cache, CancellationToken ct)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        if (selector.MatchLabels is not { Count: > 0 } wanted)
            return [];
        if (cache?.List<T>(ns) is { } known)
            return [.. known.Where(r => wanted.All(w => r.Metadata.Labels is { } labels && labels.TryGetValue(w.Key, out var value) && value == w.Value))];
        return [.. await kubernetesClient.ListAsync<T>(ns, string.Join(",", wanted.Select(kv => $"{kv.Key}={kv.Value}")), ct)];
    }

    private static IEnumerable<string> Named<T>(IEnumerable<string>? names, IReadOnlyList<T> matched) where T : IKubernetesObject<V1ObjectMeta>
        => (names ?? []).Distinct(StringComparer.Ordinal).Except(matched.Select(m => m.Metadata.Name), StringComparer.Ordinal);

    /// <summary>A target named by the resource, null when there is none. The watch may not have seen it
    /// yet: its absence is only believed from the API server.</summary>
    private async Task<T?> NamedAsync<T>(string name, string ns, IResourceCache? cache, CancellationToken ct)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        if (cache is not null && cache.TryGet<T>(ns, name, out var known) && known is not null)
            return known;
        try
        {
            return await kubernetesClient.GetAsync<T>(name, ns, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not resolve {Kind} {Name} in {Namespace}", typeof(T).Name, name, ns);
            return null;
        }
    }

    private async Task<ResolvedTarget?> OrSkippedAsync(IKubernetesObject<V1ObjectMeta>? resource, Func<Task<ResolvedTarget?>> resolve, CancellationToken ct)
    {
        if (resource is null)
            return null;
        try
        {
            return await resolve();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not resolve {Kind} {Name} in {Namespace}", resource.GetType().Name, resource.Metadata.Name,
                resource.Metadata.NamespaceProperty);
            return null;
        }
    }

    /// <summary>The results in the order of the items, <see cref="ReadBatch"/> reads at a time.</summary>
    private static async Task<List<TResult>> InBatchesAsync<T, TResult>(IEnumerable<T> items, Func<T, Task<TResult>> read)
    {
        var results = new List<TResult>();
        foreach (var batch in items.Chunk(ReadBatch))
            results.AddRange(await Task.WhenAll(batch.Select(read)));
        return results;
    }

    /// <summary>
    /// Opens a connection to the AG's primary replica.
    ///
    /// It used to return the FIRST replica that claimed PRIMARY. During a split-brain
    /// (two replicas claiming the role), that is a coin toss — and every consumer of this method runs
    /// DDL: database users, permissions, stored procedures, agent jobs, TDE certificates. Applying
    /// them to a stale primary meant the real one never received them, while the CRs happily reported
    /// Ready. All replicas are probed, and an ambiguous answer is refused rather than guessed.
    /// </summary>
    public async Task<(string ReplicaName, SqlConnection Connection)?> FindPrimaryReplicaAsync(
        string agName, string agNamespace, string saPassword, int replicaCount, CancellationToken ct = default)
    {
        // While the AG controller does not trust the replica answering PRIMARY (a split-brain, or the
        // previous primary back as PRIMARY while the survivor does not answer), the scan below found
        // it alone and ran DDL there — on the wrong timeline.
        var ag = await kubernetesClient.GetAsync<SqlAvailabilityGroup>(agName, agNamespace, ct);
        if (ag?.Status?.Conditions?.FirstOrDefault(c => c.Type == AgTopology.SplitBrainSafeCondition) is { Status: "False" })
        {
            logger.LogWarning("AG {Ag}: no trusted primary (SplitBrainSafe=False) — no DDL is run against it", agName);
            return null;
        }
        // The caller's count may come from a watch that has not seen a scale-up: a replica left out of
        // the scan could be a second primary.
        replicaCount = Math.Max(replicaCount, ag?.Spec.Replicas.Count ?? 0);

        // The primary of the last health read, when fresh, is tried first — one connection
        // instead of one per replica — and confirmed on the server itself.
        if (stateStore?.FreshPrimary(agNamespace, agName) is { } hinted)
        {
            // The probe profile (3 s, no retry): a hint is at most one health read old, and the
            // primary it names may have died since — the regular profile then held the worker of
            // every kind that targets the AG for about 2.6 minutes before the scan.
            SqlConnection? hintedConnection = null;
            try
            {
                hintedConnection = await connectionFactory.CreateProbeConnectionAsync($"{hinted}.{agName}-headless.{agNamespace}.svc.cluster.local",
                    SqlEndpoints.ContainerPort, saPassword, "master", ct);
                if (await MsSqlOperator.Services.SqlServer.SqlProbes.IsLocalPrimaryAsync(hintedConnection, ct))
                    return (hinted, hintedConnection);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Hinted primary {Replica} of AG {Ag} could not confirm its role; scanning", hinted, agName);
            }
            if (hintedConnection is not null)
                await hintedConnection.DisposeAsync();
        }

        // Discovery uses the probe profile, every replica at once, under one deadline. The
        // regular profile retried 30 s × 5 per unreachable replica, one replica after the other: during
        // a node outage it held the workers of every kind that targets an AG (users, jobs, TDE,
        // procedures, the view API) for minutes.
        List<(string ReplicaName, string Host)> primaries;
        using (var discovery = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            discovery.CancelAfter(PrimaryDiscoveryTimeout);
            var claims = await Task.WhenAll(Enumerable.Range(0, replicaCount)
                .Select(i => ClaimsPrimaryAsync(agName, agNamespace, i, saPassword, discovery.Token, ct)));
            primaries = claims.OfType<(string, string)>().ToList();
        }

        if (primaries.Count > 1)
        {
            logger.LogError(
                "AG {Ag}: {Count} replicas report PRIMARY ({Replicas}) — refusing to run DDL against an arbitrary one. " +
                "Resolve the split-brain first (see the SplitBrainDetected event on the availability group).",
                agName, primaries.Count, string.Join(", ", primaries.Select(p => p.ReplicaName)));
            return null;
        }

        if (primaries.Count == 0)
            return null;

        // The callers run DDL: a regular connection (transient-error retries, normal timeouts), on
        // which the role is checked again — a failover may have happened since the probe.
        var (replicaName, host) = primaries[0];
        var connection = await connectionFactory.CreateConnectionAsync(host, SqlEndpoints.ContainerPort, saPassword, "master", ct);
        try
        {
            if (await MsSqlOperator.Services.SqlServer.SqlProbes.IsLocalPrimaryAsync(connection, ct))
                return (replicaName, connection);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Replica {Replica} could not confirm its primary role", replicaName);
        }

        await connection.DisposeAsync();
        return null;
    }

    private static readonly TimeSpan PrimaryDiscoveryTimeout = TimeSpan.FromSeconds(15);

    /// <summary>The replica when it answers as the local PRIMARY, else null (unreachable included).</summary>
    private async Task<(string ReplicaName, string Host)?> ClaimsPrimaryAsync(
        string agName, string agNamespace, int ordinal, string saPassword, CancellationToken discovery, CancellationToken ct)
    {
        var replicaName = $"{agName}-{ordinal}";
        var host = SqlQuoting.BuildAgPodFqdn(agName, ordinal, agNamespace);
        try
        {
            await using var conn = await connectionFactory.CreateProbeConnectionAsync(host, SqlEndpoints.ContainerPort, saPassword, "master", discovery);
            return await MsSqlOperator.Services.SqlServer.SqlProbes.IsLocalPrimaryAsync(conn, discovery) ? (replicaName, host) : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Replica {Replica} not reachable or not primary", replicaName);
            return null;
        }
    }

    private static async Task<ResolvedTarget?> ResolveInstanceAsync(SqlInstance instance, string ns, Func<SecretReference, Task<string?>> passwordAsync)
    {
        if (instance.Spec.SaPasswordSecretRef == null) return null;
        var pwd = await passwordAsync(instance.Spec.SaPasswordSecretRef);
        if (pwd == null) return null;

        var host = $"{instance.Metadata.Name}.{ns}.svc.cluster.local";
        return new ResolvedTarget(TargetKinds.Instance, instance.Metadata.Name, ns, host, instance.Spec.Service?.Port ?? 1433, pwd, null);
    }

    private static async Task<ResolvedTarget?> ResolveAgAsync(SqlAvailabilityGroup ag, string ns, Func<SecretReference, Task<string?>> passwordAsync)
    {
        if (ag.Spec.SaPasswordSecretRef == null) return null;
        // An availability group creates its Database Master Key with the dedicated
        // masterKeyPasswordSecretRef (mandatory at admission). Consumers — the TDE controller in
        // particular — must open it with THAT password, not with the SA one.
        // Null only on 404; transport errors propagate (runtime backoff).
        var passwords = await Task.WhenAll(
            passwordAsync(ag.Spec.SaPasswordSecretRef),
            ag.Spec.MasterKeyPasswordSecretRef is { } mkRef ? passwordAsync(mkRef) : Task.FromResult<string?>(null));
        if (passwords[0] is not { } pwd) return null;

        // "{ag}.{ns}.svc" named no Service at all. An AG is reached through its primary
        // (FindPrimaryReplicaAsync); Host is the R/W listener when the AG has one, and empty otherwise.
        var host = ag.Spec.Listener is { } listener ? $"{ag.Metadata.Name}-listener.{ns}.svc.cluster.local" : string.Empty;
        var port = ag.Spec.Listener?.Port ?? SqlEndpoints.ContainerPort;
        return new ResolvedTarget(TargetKinds.AvailabilityGroup, ag.Metadata.Name, ns, host, port, pwd,
            ag.Spec.Replicas.Count, passwords[1]);
    }
}
