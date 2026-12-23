using System.Collections.Concurrent;
using MsSqlOperator.Core.State;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.Services.Health;

/// <summary>
/// The latest state read of each AG, in memory — fed by every health read (the AG
/// controller now, the supervisor at level 3). The other controllers find the primary here instead of
/// connecting to every replica in turn; an entry older than <see cref="AgStateStore.FreshFor"/> is not trusted, and
/// they fall back to scanning. Updating returns the transitions since the previous read.
/// </summary>
public interface IAgStateStore
{
    /// <param name="ns">The namespace of the AG.</param>
    /// <param name="ag">Its name.</param>
    /// <param name="snapshot">What the read saw; null when it failed.</param>
    /// <param name="report">The health report the snapshot comes from, when it does.</param>
    IReadOnlyList<Transition> Update(string ns, string ag, AgSnapshot? snapshot, AgHealthReport? report = null);
    AgSnapshot? Get(string ns, string ag);
    /// <summary>The primary of the last read, when it is fresh enough to be a hint.</summary>
    string? FreshPrimary(string ns, string ag);
    /// <summary>The health report of the last read, when it is fresh enough; null otherwise, and when
    /// something else than a health check read the AG since. It shows that nothing has to be done; what
    /// it shows otherwise is read again before acting.</summary>
    AgHealthReport? FreshReport(string ns, string ag);
    /// <summary>True when the last read is fresh and found no single primary: connecting to the last known
    /// one would only wait for its timeouts.</summary>
    bool HasNoPrimary(string ns, string ag);
    void Forget(string ns, string ag);
}

public sealed class AgStateStore(TimeProvider? clock = null) : IAgStateStore
{
    public static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(30);

    private sealed record Entry(AgSnapshot? Snapshot, AgHealthReport? Report);

    private readonly ConcurrentDictionary<(string, string), Entry> _reads = new();
    private TimeProvider Clock => clock ?? TimeProvider.System;

    public IReadOnlyList<Transition> Update(string ns, string ag, AgSnapshot? snapshot, AgHealthReport? report = null)
    {
        var previous = Get(ns, ag);
        _reads[(ns, ag)] = new(snapshot, report);
        return AgTransitions.Diff(previous, snapshot);
    }

    public AgSnapshot? Get(string ns, string ag) => _reads.GetValueOrDefault((ns, ag))?.Snapshot;

    public string? FreshPrimary(string ns, string ag) => Fresh(ns, ag)?.Snapshot!.Primary;

    public AgHealthReport? FreshReport(string ns, string ag) => Fresh(ns, ag)?.Report;

    public bool HasNoPrimary(string ns, string ag) => Fresh(ns, ag) is { Snapshot.Primary: null };

    private Entry? Fresh(string ns, string ag)
        => _reads.GetValueOrDefault((ns, ag)) is { Snapshot: { } snapshot } entry && Clock.GetUtcNow() - snapshot.TakenAt <= FreshFor ? entry : null;

    public void Forget(string ns, string ag) => _reads.TryRemove((ns, ag), out _);

    /// <summary>The snapshot of a health report.</summary>
    public static AgSnapshot FromHealth(string ag, AgHealthReport health, DateTimeOffset at)
        // Two primaries are no hint: the callers must not run DDL against an arbitrary one.
        => new(ag, at, health.DetectedPrimaries is { Count: > 1 } ? null : health.PrimaryReplica, health.RequiredSynchronizedSecondaries ?? 0,
            health.ReplicaStates.Select(r => new ReplicaState(r.Name, r.Role, r.ConnectionState == "CONNECTED", r.SynchronizationHealth, r.AvailabilityMode)).ToList(),
            health.DatabaseStates.Select(d => new DatabaseState(d.DatabaseName, d.ReplicaName, d.SynchronizationState, d.IsSuspended)).ToList());
}
