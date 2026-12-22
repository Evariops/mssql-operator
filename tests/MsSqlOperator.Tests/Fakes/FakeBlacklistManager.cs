using MsSqlOperator.Services.Breakout;

namespace MsSqlOperator.Tests.Fakes;

/// <summary>Hand-written fake for <see cref="IBlacklistManager"/>: records add/remove and serves a
/// configurable blacklist.</summary>
public sealed class FakeBlacklistManager : FakeBase, IBlacklistManager
{
    public readonly List<string> AddNodeCalls = [];
    public readonly List<string> RemoveNodeCalls = [];
    public int GetBlacklistedNodesCallCount { get; private set; }

    public Dictionary<string, DateTime> BlacklistedNodes { get; set; } = [];
    public Func<string, bool> IsBlacklisted { get; set; } = _ => false;

    public Task<IReadOnlyDictionary<string, DateTime>> GetBlacklistedNodesAsync(CancellationToken ct)
        => Reply<IReadOnlyDictionary<string, DateTime>>([], () =>
        {
            GetBlacklistedNodesCallCount++;
            return BlacklistedNodes;
        }, ct);

    public Task AddNodeAsync(string nodeName, CancellationToken ct)
        => Reply([nodeName], () => AddNodeCalls.Add(nodeName), ct);

    public Task RemoveNodeAsync(string nodeName, CancellationToken ct)
        => Reply([nodeName], () => RemoveNodeCalls.Add(nodeName), ct);

    public Task<bool> IsBlacklistedAsync(string nodeName, CancellationToken ct)
        => Reply([nodeName], () => IsBlacklisted(nodeName), ct);
}
