using k8s.Models;
using MsSqlOperator.Operator.Client;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MsSqlOperator.Services.Breakout;

public interface IBlacklistManager
{
    Task<IReadOnlyDictionary<string, DateTime>> GetBlacklistedNodesAsync(CancellationToken ct);
    Task AddNodeAsync(string nodeName, CancellationToken ct);
    Task RemoveNodeAsync(string nodeName, CancellationToken ct);
    Task<bool> IsBlacklistedAsync(string nodeName, CancellationToken ct);
}

public class BlacklistManager(
    ILogger<BlacklistManager> logger,
    IKubernetesClient kubernetesClient,
    IOptions<BreakoutOptions> options,
    TimeProvider? timeProvider = null) : IBlacklistManager
{
    // The clock is injected (TimeProvider.System by default) — time-dependent logic is testable.
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    private const string DataKey = "blacklisted-nodes";

    public async Task<IReadOnlyDictionary<string, DateTime>> GetBlacklistedNodesAsync(CancellationToken ct)
        => ParseBlacklist(await ReadConfigMapAsync(ct));

    public async Task AddNodeAsync(string nodeName, CancellationToken ct)
    {
        var changed = await MutateAsync(nodes =>
        {
            if (nodes.ContainsKey(nodeName)) return false;
            nodes[nodeName] = _clock.GetUtcNow().UtcDateTime;
            return true;
        }, ct);
        if (changed)
            logger.LogWarning("Node {Node} added to blacklist", nodeName);
    }

    public async Task RemoveNodeAsync(string nodeName, CancellationToken ct)
    {
        var changed = await MutateAsync(nodes => nodes.Remove(nodeName), ct);
        if (changed)
            logger.LogInformation("Node {Node} removed from blacklist", nodeName);
    }

    /// <summary>
    /// Read-modify-write of the blacklist ConfigMap with 409 retry: on a concurrent
    /// write the object is re-read and the mutation re-applied. The first node creates the ConfigMap,
    /// with its entry; a read never does. Returns whether the mutation actually changed the data
    /// (false = no-op, nothing written).
    /// </summary>
    private async Task<bool> MutateAsync(Func<Dictionary<string, DateTime>, bool> mutate, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var cm = await ReadConfigMapAsync(ct);
            var nodes = ParseBlacklist(cm);
            if (!mutate(nodes))
                return false;

            try
            {
                if (cm is null)
                    await kubernetesClient.CreateAsync(NewConfigMap(nodes), ct);
                else
                {
                    (cm.Data ??= new Dictionary<string, string>())[DataKey] = Format(nodes);
                    await kubernetesClient.UpdateAsync(cm, ct);
                }
                return true;
            }
            catch (k8s.Autorest.HttpOperationException e)
                when (e.Response.StatusCode == System.Net.HttpStatusCode.Conflict && attempt < 5)
            {
                logger.LogDebug("Blacklist ConfigMap conflict (attempt {Attempt}); re-reading", attempt + 1);
            }
        }
    }

    public async Task<bool> IsBlacklistedAsync(string nodeName, CancellationToken ct)
    {
        var nodes = await GetBlacklistedNodesAsync(ct);
        return nodes.ContainsKey(nodeName);
    }

    private Task<V1ConfigMap?> ReadConfigMapAsync(CancellationToken ct)
        => kubernetesClient.GetAsync<V1ConfigMap>(options.Value.BlacklistConfigMapName, options.Value.BlacklistConfigMapNamespace, ct);

    private V1ConfigMap NewConfigMap(Dictionary<string, DateTime> nodes) => new()
    {
        Metadata = new V1ObjectMeta
        {
            Name = options.Value.BlacklistConfigMapName,
            NamespaceProperty = options.Value.BlacklistConfigMapNamespace
        },
        Data = new Dictionary<string, string> { [DataKey] = Format(nodes) }
    };

    private static string Format(Dictionary<string, DateTime> nodes)
        => string.Join("\n", nodes.Select(kv => $"{kv.Key}: \"{kv.Value:O}\""));

    private static Dictionary<string, DateTime> ParseBlacklist(V1ConfigMap? cm)
    {
        var result = new Dictionary<string, DateTime>();
        if (cm?.Data == null || !cm.Data.TryGetValue(DataKey, out var raw) || string.IsNullOrWhiteSpace(raw))
            return result;

        foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colonIdx = line.IndexOf(':');
            if (colonIdx <= 0) continue;

            var node = line[..colonIdx].Trim();
            var dateStr = line[(colonIdx + 1)..].Trim().Trim('"');

            if (DateTime.TryParse(dateStr, null, System.Globalization.DateTimeStyles.RoundtripKind, out var dt))
                result[node] = dt;
        }

        return result;
    }
}
