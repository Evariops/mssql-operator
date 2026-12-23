using k8s;
using k8s.Models;
using MsSqlOperator.Operator;
using MsSqlOperator.Operator.Runtime;

namespace MsSqlOperator.Tests.Fakes;

/// <summary>Hand-written fake for <see cref="IResourceCache"/>: knows the kinds it was given, and
/// answers "unknown" for the others, as a watch that is not trustworthy.</summary>
public sealed class FakeResourceCache : IResourceCache
{
    private readonly Dictionary<Type, List<object>> _resources = [];
    private readonly Dictionary<(string Kind, string Ns, string Name), ChildMetadata> _children = [];

    /// <summary>False: no child is known either way.</summary>
    public bool ChildrenKnown { get; set; } = true;

    /// <summary>The whole list of a custom kind: a resource that is not in it does not exist.</summary>
    public void Set<T>(params T[] resources) where T : class, IKubernetesObject<V1ObjectMeta>
        => _resources[typeof(T)] = [.. resources];

    /// <summary>Nothing is known any more.</summary>
    public void Clear() => _resources.Clear();

    /// <summary>A watched child carrying the stamp of its owner.</summary>
    public void SetStamped(string kind, string ns, string name, IKubernetesObject<V1ObjectMeta> owner)
        => _children[(kind, ns, name)] = new ChildMetadata($"uid-{name}", "1", null, new Dictionary<string, string>
        {
            [OperatorLabels.OwnerKind] = owner.Kind,
            [OperatorLabels.OwnerUid] = owner.Metadata.Uid,
        }, new Dictionary<string, string>(), Deleting: false);

    public IReadOnlyList<T>? List<T>(string? @namespace = null) where T : class, IKubernetesObject<V1ObjectMeta>
        => _resources.TryGetValue(typeof(T), out var known)
            ? [.. known.Cast<T>().Where(r => @namespace is null || r.Metadata.NamespaceProperty == @namespace)]
            : null;

    public bool TryGet<T>(string @namespace, string name, out T? entity) where T : class, IKubernetesObject<V1ObjectMeta>
    {
        entity = List<T>(@namespace)?.FirstOrDefault(r => r.Metadata.Name == name);
        return _resources.ContainsKey(typeof(T));
    }

    public bool TryGetChild(string kind, string @namespace, string name, out ChildMetadata? child)
    {
        child = _children.GetValueOrDefault((kind, @namespace, name));
        return ChildrenKnown;
    }
}
