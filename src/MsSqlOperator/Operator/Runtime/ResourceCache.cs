using k8s;
using k8s.Models;

namespace MsSqlOperator.Operator.Runtime;

/// <summary>The custom resources of one kind, as its watch delivered them.</summary>
internal interface IEntityCache<TEntity> where TEntity : class, IKubernetesObject<V1ObjectMeta>
{
    /// <summary>See <see cref="IResourceCache.List{T}"/>.</summary>
    IReadOnlyList<TEntity>? List(string? @namespace);

    /// <summary>See <see cref="IResourceCache.TryGet{T}"/>.</summary>
    bool TryGet(string @namespace, string name, out TEntity? entity);
}

/// <summary><see cref="IResourceCache"/> over the watches the leader runs anyway: the custom resources of
/// the <see cref="EntityRuntime{TEntity}"/> of their kind, the children of the
/// <see cref="OwnedResourceWatcher"/>.</summary>
public sealed class ResourceCache(IEnumerable<IEntityRuntime> runtimes, OwnedResourceWatcher children) : IResourceCache
{
    private readonly IReadOnlyList<IEntityRuntime> _runtimes = runtimes.ToList();

    public IReadOnlyList<T>? List<T>(string? @namespace = null) where T : class, IKubernetesObject<V1ObjectMeta>
        => Of<T>()?.List(@namespace);

    public bool TryGet<T>(string @namespace, string name, out T? entity) where T : class, IKubernetesObject<V1ObjectMeta>
    {
        entity = null;
        return Of<T>()?.TryGet(@namespace, name, out entity) == true;
    }

    public bool TryGetChild(string kind, string @namespace, string name, out ChildMetadata? child)
        => children.TryGetChild(kind, @namespace, name, out child);

    private IEntityCache<T>? Of<T>() where T : class, IKubernetesObject<V1ObjectMeta>
        => _runtimes.OfType<IEntityCache<T>>().FirstOrDefault();
}
