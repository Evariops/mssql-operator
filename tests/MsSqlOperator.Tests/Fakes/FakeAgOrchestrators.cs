using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Services.Health;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.Tests.Fakes;

/// <summary>Hand-written fake for <see cref="IAgHealthChecker"/>: returns a configurable report.</summary>
public sealed class FakeAgHealthChecker : FakeBase, IAgHealthChecker
{
    public AgHealthReport Report { get; set; } = new(false, null, [], [], [], [], []);

    /// <summary>Reports served first, one per check, before <see cref="Report"/>.</summary>
    public Queue<AgHealthReport> Next { get; } = new();

    public int Checks { get; private set; }

    public Task<AgHealthReport> CheckHealthAsync(SqlAvailabilityGroup ag, string saPassword, CancellationToken ct = default)
        => Reply<AgHealthReport>([ag, saPassword], () =>
        {
            Checks++;
            return Next.TryDequeue(out var next) ? next : Report;
        }, ct);
}

/// <summary>Hand-written fake for <see cref="IAgFailoverOrchestrator"/>.</summary>
public sealed class FakeAgFailoverOrchestrator : FakeBase, IAgFailoverOrchestrator
{
    public FailoverOutcome Outcome { get; set; } = FailoverOutcome.NoAction;

    /// <summary>What the failover does to the status (a promotion records LastFailover).</summary>
    public Action<SqlAvailabilityGroup>? OnReconcile { get; set; }

    public bool Reattaching { get; set; }

    public bool IsReattaching(string ns, string name) => Reattaching;

    public Task<FailoverOutcome> ReconcileFailoverAsync(SqlAvailabilityGroup ag, string saPassword, AgHealthReport health, CancellationToken ct)
        => Reply<FailoverOutcome>([ag, saPassword, health], () =>
        {
            OnReconcile?.Invoke(ag);
            return Outcome;
        }, ct);
}

/// <summary>Hand-written fake for <see cref="IAgRollingUpdateOrchestrator"/>.</summary>
public sealed class FakeAgRollingUpdateOrchestrator : FakeBase, IAgRollingUpdateOrchestrator
{
    public RollingUpdateOutcome Outcome { get; set; } = RollingUpdateOutcome.Idle;

    /// <summary>What the rollout does to the status (a failover it asks for).</summary>
    public Action<SqlAvailabilityGroup>? OnReconcile { get; set; }

    public Task<RollingUpdateOutcome> ReconcileAsync(SqlAvailabilityGroup ag, AgHealthReport health, string saPassword, CancellationToken ct,
        k8s.Models.V1StatefulSet? statefulSet = null, IReadOnlyList<k8s.Models.V1Pod>? pods = null)
        => Reply([ag, health, saPassword, statefulSet, pods], () =>
        {
            OnReconcile?.Invoke(ag);
            return Outcome;
        }, ct);
}

/// <summary>Hand-written fake for <see cref="MsSqlOperator.Services.Kubernetes.IVolumeAutoGrower"/>.</summary>
public sealed class FakeVolumeAutoGrower : FakeBase, MsSqlOperator.Services.Kubernetes.IVolumeAutoGrower
{
    /// <summary>Why a volume cannot grow; null when every volume has room.</summary>
    public string? Blocked { get; set; }

    public Task<string?> ReconcileAsync(SqlAvailabilityGroup ag, IEnumerable<string> replicas, string saPassword, CancellationToken ct)
        => ReconcileAsync(ag, replicas, saPassword, true, null, ct);

    public Task<string?> ReconcileAsync(SqlAvailabilityGroup ag, IEnumerable<string> replicas, string saPassword, bool alignWithPeers,
        IReadOnlyDictionary<string, List<FileVolumeInfo>>? usage, CancellationToken ct)
        => Reply([ag, replicas, saPassword, alignWithPeers, usage], () => Blocked, ct);

    /// <summary>Replicas whose backup volume was asked to grow.</summary>
    public readonly List<string> BackupGrowthCalls = [];

    public Task<string> GrowBackupVolumeAsync(SqlAvailabilityGroup ag, string replica, CancellationToken ct)
        => Reply<string>([ag, replica], () =>
        {
            BackupGrowthCalls.Add(replica);
            return $"its volume was grown (backup-{replica} from 10Gi to 15Gi)";
        }, ct);
}
