using k8s.Models;
using MsSqlOperator.Operator.Client;

namespace MsSqlOperator.Services.Kubernetes;

/// <summary>
/// The StatefulSet of a resource and the claims of its pods, each read at most once during one pass,
/// however many steps of the pass need them. It belongs to that pass: the next one starts from a new
/// snapshot and reads the API server again. A step that patches one of these objects changes this
/// instance too, so the steps after it see the result; after replacing the StatefulSet, do not ask for
/// it here again.
/// </summary>
public sealed class StatefulSetSnapshot(IKubernetesClient client, string @namespace, string name)
{
    private readonly Dictionary<string, V1PersistentVolumeClaim?> _claims = new(StringComparer.Ordinal);
    private V1StatefulSet? _statefulSet;
    private bool _statefulSetRead;

    /// <summary>The live StatefulSet, null when there is none.</summary>
    public async Task<V1StatefulSet?> StatefulSetAsync(CancellationToken ct)
    {
        if (!_statefulSetRead)
        {
            _statefulSet = await client.GetAsync<V1StatefulSet>(name, @namespace, ct);
            _statefulSetRead = true;
        }
        return _statefulSet;
    }

    /// <summary>The names of the claims a volumeClaimTemplate produces: <c>{template}-{sts}-{ordinal}</c>.</summary>
    public IEnumerable<string> ClaimNames(string template, int replicas)
        => Enumerable.Range(0, replicas).Select(ordinal => $"{template}-{name}-{ordinal}");

    /// <summary>The claims of these names that exist, in the same order; those not read yet are read at once.</summary>
    public async Task<IReadOnlyList<V1PersistentVolumeClaim>> ClaimsAsync(IEnumerable<string> claimNames, CancellationToken ct)
    {
        var names = claimNames.ToList();
        var missing = names.Where(n => !_claims.ContainsKey(n)).ToList();
        var read = await Task.WhenAll(missing.Select(n => client.GetAsync<V1PersistentVolumeClaim>(n, @namespace, ct)));
        foreach (var (claimName, claim) in missing.Zip(read))
            _claims[claimName] = claim;
        return [.. names.Select(n => _claims[n]).OfType<V1PersistentVolumeClaim>()];
    }
}
