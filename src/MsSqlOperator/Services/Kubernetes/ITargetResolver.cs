using Microsoft.Data.SqlClient;
using MsSqlOperator.Entities.Common;

namespace MsSqlOperator.Services.Kubernetes;

public interface ITargetResolver
{
    /// <summary>The targets of a selector, read from the API server. What must not leave a server out —
    /// a revocation, a key to deploy on every replica — uses this one.</summary>
    Task<List<ResolvedTarget>> ResolveAsync(TargetSelector selector, string crNamespace, CancellationToken ct = default);

    /// <summary>The same from the watches of this process when they can be trusted, for a pass that is
    /// repeated anyway: an instance created a moment ago, or a replica just added, may be left to the
    /// next one. The Secrets are always read.</summary>
    Task<List<ResolvedTarget>> ResolveWatchedAsync(TargetSelector selector, string crNamespace, CancellationToken ct = default)
        => ResolveAsync(selector, crNamespace, ct);

    Task<(string ReplicaName, SqlConnection Connection)?> FindPrimaryReplicaAsync(string agName, string agNamespace, string saPassword, int replicaCount, CancellationToken ct = default);
}
