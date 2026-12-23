using k8s;
using k8s.Models;

namespace MsSqlOperator.Operator.Runtime;

/// <summary>What the watches keep of a child resource: enough to know whether it changed.</summary>
/// <param name="Uid">The UID; a deletion followed by a creation changes it.</param>
/// <param name="ResourceVersion">The version the watch last delivered.</param>
/// <param name="Generation">The generation, null for the kinds that have none (Service, ConfigMap).</param>
/// <param name="Labels">The labels.</param>
/// <param name="Annotations">The annotations.</param>
/// <param name="Deleting">True once a deletion timestamp is set.</param>
public sealed record ChildMetadata(
    string? Uid,
    string? ResourceVersion,
    long? Generation,
    IReadOnlyDictionary<string, string> Labels,
    IReadOnlyDictionary<string, string> Annotations,
    bool Deleting);

/// <summary>
/// Read access to the objects the watches of this process already hold, so that a pass does not ask
/// the API server for what it was just told.
/// <para>
/// A cache answers late: it may miss a write made a moment ago. It must never feed a decision that a
/// late answer makes unsafe — fencing, failover, volume detachment, the approval annotations, the
/// split-brain verdict: those read the API server. Every method says "unknown" (null or false) when
/// the watch cannot be trusted: kind not watched by this process, a replica that is not the leader, a
/// first list not finished, a silent stream. The caller then reads the API server.
/// </para>
/// </summary>
public interface IResourceCache
{
    /// <summary>
    /// The resources of a watched custom kind, in <paramref name="namespace"/> or everywhere; null
    /// when unknown. The instances are shared between callers: read them, never change them.
    /// </summary>
    IReadOnlyList<T>? List<T>(string? @namespace = null) where T : class, IKubernetesObject<V1ObjectMeta>;

    /// <summary>
    /// True when the watch knows the answer: <paramref name="entity"/> is then the resource, or null
    /// when it does not exist. The instance is shared: read it, never change it.
    /// </summary>
    bool TryGet<T>(string @namespace, string name, out T? entity) where T : class, IKubernetesObject<V1ObjectMeta>;

    /// <summary>
    /// The same for a watched child (<paramref name="kind"/>: StatefulSet, Service, ConfigMap,
    /// PodDisruptionBudget, CiliumNetworkPolicy, Secret, PersistentVolumeClaim), metadata only.
    /// A child that does not carry the operator's labels is not watched: it reads as absent.
    /// </summary>
    bool TryGetChild(string kind, string @namespace, string name, out ChildMetadata? child);
}

public static class ResourceCacheExtensions
{
    /// <summary>The cached resources when the watch is trustworthy, else a list from the API server.</summary>
    public static async Task<IReadOnlyList<T>> ListOrReadAsync<T>(this IResourceCache? cache,
        Client.IKubernetesClient client, string? @namespace, CancellationToken ct)
        where T : class, IKubernetesObject<V1ObjectMeta>
        => cache?.List<T>(@namespace) ?? [.. await client.ListAsync<T>(@namespace, ct: ct)];

    /// <summary>The cached resource when the watch is trustworthy, else a read of the API server.</summary>
    public static async Task<T?> GetOrReadAsync<T>(this IResourceCache? cache,
        Client.IKubernetesClient client, string @namespace, string name, CancellationToken ct)
        where T : class, IKubernetesObject<V1ObjectMeta>
        => cache is not null && cache.TryGet<T>(@namespace, name, out var entity)
            ? entity
            : await client.GetAsync<T>(name, @namespace, ct);
}
