using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Services.ConnectionFactory;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.Services.Health;

public interface IAgHealthChecker
{
    /// <summary>Check health of all replicas and return status info.</summary>
    Task<AgHealthReport> CheckHealthAsync(SqlAvailabilityGroup ag, string saPassword, CancellationToken ct = default);

    /// <summary>Drops what is remembered of the replicas of a deleted AG.</summary>
    void Forget(string ns, string name) { }
}

public record AgHealthReport(
    bool IsHealthy,
    string? PrimaryReplica,
    List<AgReplicaStateInfo> ReplicaStates,
    List<AgDatabaseStateInfo> DatabaseStates,
    List<string> Warnings,
    List<string> ReachableReplicas,
    List<string> ReplicasMissingMembership,
    List<string>? DetectedPrimaries = null,
    Dictionary<string, string>? ReplicaVersionsByPod = null,
    List<string>? AuthenticationFailedReplicas = null,
    int? RequiredSynchronizedSecondaries = null,
    List<string>? ResolvingReplicaPods = null,
    string? BackupPreference = null,
    IReadOnlyDictionary<string, List<FileVolumeInfo>>? VolumesByPod = null,
    IReadOnlyDictionary<string, LogUsageInfo>? LogUsage = null
)
{
    /// <summary>Replicas whose own role is RESOLVING: an old primary taken OFFLINE
    /// that did not take the secondary role stays there — not writing, not replicating.</summary>
    public List<string> ResolvingReplicas => ResolvingReplicaPods ?? [];

    /// <summary>Engine build per reachable replica: failover target selection must
    /// never promote an older major version than the last known primary.</summary>
    public Dictionary<string, string> ReplicaVersions => ReplicaVersionsByPod ?? [];

    /// <summary>Replicas that answered but refused the operator's login (error 18456) — typically
    /// during an sa password rotation. They are alive: never a reason to fail over.</summary>
    public List<string> AuthFailures => AuthenticationFailedReplicas ?? [];
}

public class AgHealthChecker(
    ISqlConnectionFactory connectionFactory,
    ISqlAgManager agManager,
    ILogger<AgHealthChecker> logger,
    TimeProvider? timeProvider = null) : IAgHealthChecker
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    /// <summary>Upper bound for one full health pass across all replicas:
    /// <c>failover.healthCheckTimeoutSeconds</c>, never below 5 seconds.</summary>
    internal static TimeSpan PassTimeout(SqlAvailabilityGroup ag)
        => TimeSpan.FromSeconds(Math.Max(5, (ag.Spec.Failover ?? new AgFailoverSpec()).HealthCheckTimeoutSeconds));

    private sealed record ReplicaProbe(
        string PodName,
        bool Reachable,
        string? Warning,
        ReplicaHealthRead? Read = null,
        bool AuthFailed = false)
    {
        public bool MissingMembership => Read is { HasAvailabilityGroup: false };
        public string? Role => Read?.Role;
        public bool IsPrimary => string.Equals(Role, "PRIMARY", StringComparison.OrdinalIgnoreCase);

        /// <summary>The replica is alive, whether it let the operator in or not.</summary>
        public bool Answered => Reachable || AuthFailed;

        public static ReplicaProbe Unreachable(string podName) => new(podName, false, $"Replica {podName} is unreachable");
    }

    /// <summary>SQL Server error 18456: login failed.</summary>
    private const int LoginFailedError = 18456;

    public async Task<AgHealthReport> CheckHealthAsync(SqlAvailabilityGroup ag, string saPassword, CancellationToken ct = default)
    {
        await MsSqlOperator.Operator.Failpoint.HitAsync(MsSqlOperator.Operator.Failpoint.Names.StateReadSlow, ct);
        await MsSqlOperator.Operator.Failpoint.HitAsync(MsSqlOperator.Operator.Failpoint.Names.StateReadFail, ct);
        var name = ag.Metadata.Name;
        var warnings = new List<string>();

        var probes = await ProbeAllAsync(ag, saPassword, ct);

        var reachableReplicas = probes.Where(p => p.Reachable).Select(p => p.PodName).ToList();
        var authFailures = probes.Where(p => p.AuthFailed).Select(p => p.PodName).ToList();
        var missingMembership = probes.Where(p => p.MissingMembership).Select(p => p.PodName).ToList();
        warnings.AddRange(probes.Where(p => p.Warning != null).Select(p => p.Warning!));

        // Split-brain is reported honestly — when more than one replica claims
        // PRIMARY, no consumer (labels, failover, status) may act on an arbitrary pick.
        var detectedPrimaries = probes.Where(p => p.IsPrimary).Select(p => p.PodName).ToList();

        var resolving = probes
            .Where(p => string.Equals(p.Role, "RESOLVING", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.PodName)
            .ToList();

        string? primaryReplica = null;
        ReplicaHealthRead? primary = null;
        var allReplicaStates = new List<AgReplicaStateInfo>();
        var allDatabaseStates = new List<AgDatabaseStateInfo>();

        if (detectedPrimaries.Count > 1)
        {
            warnings.Add($"SPLIT-BRAIN DETECTED: Multiple primaries ({string.Join(" and ", detectedPrimaries)})");
        }
        else if (detectedPrimaries.Count == 1)
        {
            primaryReplica = detectedPrimaries[0];
            primary = probes.First(p => p.PodName == primaryReplica).Read;
            allReplicaStates = primary?.ReplicaStates ?? [];
            allDatabaseStates = primary?.DatabaseStates ?? [];
        }

        if (primaryReplica == null)
        {
            if (detectedPrimaries.Count == 0)
                warnings.Add("No primary replica found — AG is in critical state");

            // Surface a secondary-sourced view so the failover decision has data to work with.
            //
            // A secondary's DMVs only carry AUTHORITATIVE rows about
            // ITSELF — the other replicas come back UNKNOWN through the metadata LEFT JOIN, and its
            // own connected_state describes its session to the (dead) primary. The previous "take
            // the first fallback wholesale" therefore produced a report in which no replica ever
            // looked promotable. Merge instead the LOCAL row of every reachable secondary: each one
            // is the authority on its own role, sync state and per-database queues.
            foreach (var probe in probes.Where(p => p is { Reachable: true, Read.ReplicaStates.Count: > 0, IsPrimary: false }))
            {
                var local = probe.Read!.ReplicaStates!.FirstOrDefault(r =>
                    r.Name.Equals(probe.PodName, StringComparison.OrdinalIgnoreCase));
                if (local is null)
                    continue;
                allReplicaStates.Add(local);
                allDatabaseStates.AddRange((probe.Read.DatabaseStates ?? [])
                    .Where(d => d.ReplicaName.Equals(probe.PodName, StringComparison.OrdinalIgnoreCase)));
            }

            if (allReplicaStates.Count > 0)
                logger.LogWarning("AG {Ag}: no usable primary; merged the local HADR state of {Count} reachable secondary(ies)",
                    name, allReplicaStates.Count);
        }

        // Analyze health
        var disconnectedReplicas = allReplicaStates
            .Where(r => r.ConnectionState.Equals("DISCONNECTED", StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var dc in disconnectedReplicas)
        {
            warnings.Add($"Replica {dc.Name} is DISCONNECTED");
        }

        // The DMV reports 'NOT SYNCHRONIZING' with a SPACE — the old comparison against
        // 'NOT_SYNCHRONIZING' never matched, so a database that had stopped replicating did not make
        // the AG unhealthy and produced no warning. Normalizing underscores covers both spellings.
        var suspendedDbs = allDatabaseStates
            .Where(d => NormalizeState(d.SynchronizationState) is "SUSPENDED" or "NOT SYNCHRONIZING")
            .ToList();

        foreach (var db in suspendedDbs)
        {
            warnings.Add($"Database {db.DatabaseName} on {db.ReplicaName} is {db.SynchronizationState}");
        }

        // A replica the engine itself calls NOT_HEALTHY is a real desync (PARTIALLY_HEALTHY is the
        // normal state while a database seeds, so it only warns). The health of a replica rolls up
        // its databases: in an AG that has none yet, the engine calls every replica NOT_HEALTHY.
        // Counting that made a new AG Degraded, and the SqlAvailabilityGroupDatabase — which waits
        // for Running — never added the first database.
        var unhealthyReplicas = allDatabaseStates.Count == 0
            ? []
            : allReplicaStates
                .Where(r => r.SynchronizationHealth.Equals("NOT_HEALTHY", StringComparison.OrdinalIgnoreCase))
                .ToList();
        foreach (var r in unhealthyReplicas)
            warnings.Add($"Replica {r.Name} synchronization health is NOT_HEALTHY");

        var isHealthy = primaryReplica != null
                        && detectedPrimaries.Count == 1
                        && disconnectedReplicas.Count == 0
                        && suspendedDbs.Count == 0
                        && unhealthyReplicas.Count == 0
                        && missingMembership.Count == 0;

        var versions = probes
            .Where(p => p.Read?.ProductVersion is { Length: > 0 })
            .ToDictionary(p => p.PodName, p => p.Read!.ProductVersion!, StringComparer.OrdinalIgnoreCase);
        var volumes = probes
            .Where(p => p.Read?.Volumes is not null)
            .ToDictionary(p => p.PodName, p => p.Read!.Volumes!, StringComparer.OrdinalIgnoreCase);

        return new AgHealthReport(isHealthy, primaryReplica, allReplicaStates, allDatabaseStates,
            warnings, reachableReplicas, missingMembership, detectedPrimaries, versions, authFailures,
            primary?.RequiredSynchronizedSecondaries, resolving, primary?.BackupPreference, volumes, primary?.LogUsage);
    }

    /// <summary>DMV synchronization_state_desc values use spaces ("NOT SYNCHRONIZING"); some code
    /// paths and tests use underscores. Compare on a single normalized form.</summary>
    internal static string NormalizeState(string state) =>
        state.Replace('_', ' ').Trim().ToUpperInvariant();

    /// <summary>Grace given to a probe past the pass deadline to honour its cancellation.</summary>
    private static readonly TimeSpan ProbeCancellationGrace = TimeSpan.FromSeconds(2);

    /// <summary>A replica that has been silent for this many passes in a row is no longer waited for.</summary>
    private const int SilentAfterPasses = 2;

    /// <summary>What a silent replica gets once the others have answered: a live one needs a tenth of it.</summary>
    internal static readonly TimeSpan SilentReplicaMargin = TimeSpan.FromMilliseconds(250);

    /// <summary>How long the primary a failover moved away from is waited for: it may come back as PRIMARY.</summary>
    private static readonly TimeSpan PreviousPrimaryWatch = TimeSpan.FromMinutes(10);

    private sealed class Silence
    {
        public int Passes;
        /// <summary>The last probe the passes did not wait for.</summary>
        public Task<ReplicaProbe>? Probe;
    }

    /// <summary>The replicas that did not answer the last pass, by namespace and pod.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Pod), Silence> _silences = new();

    public void Forget(string ns, string name)
    {
        foreach (var key in _silences.Keys)
            if (key.Ns == ns && key.Pod.StartsWith(name + "-", StringComparison.Ordinal)
                             && int.TryParse(key.Pod.AsSpan(name.Length + 1), out _))
                _silences.TryRemove(key, out _);
    }

    /// <summary>
    /// Probes every replica in parallel, each under the deadline of the pass.
    ///
    /// Waiting for all of them made a pass last the 3 s of a connection timeout for as long as one
    /// secondary was down, and hold a worker for that time: past a few AGs with a dead replica, the
    /// checks of the whole fleet ran late. A secondary that stayed silent twice is still probed at each
    /// pass, but on the side: the pass only gives it <see cref="SilentReplicaMargin"/> more than the
    /// others. Once it answers, the next pass waits for it again. This holds only while a primary
    /// answers; without one, every answer counts and all are waited for.
    /// </summary>
    private async Task<ReplicaProbe[]> ProbeAllAsync(SqlAvailabilityGroup ag, string saPassword, CancellationToken ct)
    {
        var name = ag.Metadata.Name;
        var ns = ag.Metadata.NamespaceProperty;
        var pods = Enumerable.Range(0, ag.Spec.Replicas.Count).Select(i => $"{name}-{i}").ToArray();
        var probes = new Task<ReplicaProbe>[pods.Length];
        var awaited = new List<Task<ReplicaProbe>>(pods.Length);
        for (var i = 0; i < pods.Length; i++)
        {
            var silence = _silences.GetValueOrDefault((ns, pods[i]));
            if (silence is null || silence.Passes < SilentAfterPasses || MayHoldTheRole(ag, pods[i])
                || silence.Probe is { IsCompletedSuccessfully: true, Result.Answered: true })
            {
                probes[i] = ProbeReplicaAsync(ag, pods[i], saPassword, ct);
                awaited.Add(probes[i]);
                continue;
            }
            // One at a time: a frozen server would collect a connection per pass.
            if (silence.Probe is not { IsCompleted: false })
                silence.Probe = ProbeReplicaAsync(ag, pods[i], saPassword, ct);
            probes[i] = silence.Probe;
        }

        var answers = await Task.WhenAll(awaited);
        if (awaited.Count < probes.Length)
        {
            var all = Task.WhenAll(probes);
            if (answers.Any(p => p.IsPrimary))
                await Task.WhenAny(all, Task.Delay(SilentReplicaMargin, _clock, ct));
            else
                await all;
            ct.ThrowIfCancellationRequested();
        }

        var results = new ReplicaProbe[pods.Length];
        for (var i = 0; i < pods.Length; i++)
        {
            results[i] = probes[i].IsCompletedSuccessfully ? probes[i].Result : ReplicaProbe.Unreachable(pods[i]);
            if (results[i].Answered)
                _silences.TryRemove((ns, pods[i]), out _);
            else
                _silences.GetOrAdd((ns, pods[i]), _ => new Silence()).Passes++;
        }
        return results;
    }

    /// <summary>The replicas whose answer decides something, always waited for: the last known primary,
    /// those of a failover or a fencing in progress, and for a while the primary the last failover moved
    /// away from.</summary>
    private bool MayHoldTheRole(SqlAvailabilityGroup ag, string pod)
    {
        if (ag.Status is not { } status)
            return true;
        bool Is(string? replica) => pod.Equals(replica, StringComparison.OrdinalIgnoreCase);
        return Is(status.PrimaryReplica) || Is(status.Fencing?.Pod) || Is(status.Fencing?.Target)
               || Is(status.FailoverIntent?.From) || Is(status.FailoverIntent?.To)
               || (status.LastFailover is { } last && Is(last.From)
                   && ((last.PromotedAt ?? last.Timestamp) is not { } at || _clock.GetUtcNow().UtcDateTime - at < PreviousPrimaryWatch));
    }

    /// <summary>
    /// Reads one replica, for as long as a pass may last. A replica that holds its TCP sessions open
    /// without ever answering (a frozen process) made a SqlClient call ignore its cancellation, and held
    /// the whole pass — 7.5 minutes without detection. Past the deadline the read is abandoned and the
    /// replica counted unreachable; the abandoned call ends when its socket does. Only the cancellation
    /// of the caller goes through: a deadline reached is an answer about one replica, not a failed pass.
    /// </summary>
    private async Task<ReplicaProbe> ProbeReplicaAsync(SqlAvailabilityGroup ag, string podName, string saPassword, CancellationToken ct)
    {
        var deadline = PassTimeout(ag);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(deadline);
        var read = ReadReplicaAsync(ag, podName, saPassword, bounded.Token);
        try
        {
            var health = await read.WaitAsync(deadline + ProbeCancellationGrace, CancellationToken.None);
            if (!health.HasAvailabilityGroup)
                return new ReplicaProbe(podName, true, $"Replica {podName}: AG '{ag.Metadata.Name}' not found", health);
            if (health.ReplicaStates is null)
                logger.LogDebug("Could not read the fallback HADR state of secondary {Pod}", podName);
            return new ReplicaProbe(podName, true, null, health);
        }
        catch (SqlException ex) when (ex.Number == LoginFailedError)
        {
            // The replica answered and refused the login — alive, not unreachable.
            return new ReplicaProbe(podName, false, $"Replica {podName}: login failed (sa password out of sync?)", AuthFailed: true);
        }
        catch (TimeoutException) when (!read.IsCompleted)
        {
            _ = read.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            logger.LogWarning("Replica {Pod} did not answer within {Deadline}s, nor honoured the cancellation: counted unreachable",
                podName, (deadline + ProbeCancellationGrace).TotalSeconds);
            return ReplicaProbe.Unreachable(podName);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // The warning feeds the Ready condition — no exception text (timeouts carry measured
            // durations, so the status changed on every pass during exactly the incidents).
            logger.LogDebug(ex, "Replica {Pod} unreachable", podName);
            return ReplicaProbe.Unreachable(podName);
        }
    }

    private async Task<ReplicaHealthRead> ReadReplicaAsync(SqlAvailabilityGroup ag, string podName, string saPassword, CancellationToken ct)
    {
        var name = ag.Metadata.Name;
        // The probe profile also bounds each command to 5 seconds: a primary that accepts the
        // connection and then hangs on a view held the pass until its own deadline, three times longer.
        await using var conn = await connectionFactory.OpenAsync($"{podName}.{name}-headless.{ag.Metadata.NamespaceProperty}.svc.cluster.local",
            Kubernetes.SqlEndpoints.ContainerPort, saPassword, SqlProfile.Probe, "master", ct);
        return await agManager.ReadReplicaHealthAsync(conn, name, ct);
    }
}
