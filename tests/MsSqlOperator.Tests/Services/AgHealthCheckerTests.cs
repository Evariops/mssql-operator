using k8s.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Services.Health;
using MsSqlOperator.Services.SqlServer;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Services;

/// <summary>
/// Tests for the AG health checker's replica aggregation — the input to the whole failover machine
/// (untested until then). Focus is the honest reporting of the number
/// of PRIMARY replicas: exactly one ⇒ healthy path; two ⇒ split-brain (no consumer may act on an
/// arbitrary pick); zero ⇒ critical, with a secondary-sourced fallback view.
/// </summary>
public class AgHealthCheckerTests
{
    private readonly FakeSqlConnectionFactory _connFactory = new();
    private readonly FakeSqlAgManager _agManager = new();

    public AgHealthCheckerTests()
    {
        // Each replica FQDN gets a connection carrying its host in DataSource, so the ag-manager
        // resolvers below can answer per-replica (that is how split-brain is modelled at all).
        _connFactory.ConnectionForHost = host => new SqlConnection($"Server={host},1433");
        _agManager.AgExistsResolver = (_, _) => true; // every replica knows the AG
    }

    private AgHealthChecker Checker() => new(_connFactory, _agManager, NullLogger<AgHealthChecker>.Instance);

    private static SqlAvailabilityGroup Ag(int count = 2) => new()
    {
        Metadata = new V1ObjectMeta { Name = "ha", NamespaceProperty = "default" },
        Spec = new SqlAvailabilityGroupSpec { Replicas = new AgReplicaTopologySpec { Count = count } }
    };

    private static bool IsReplica(SqlConnection c, int ordinal) =>
        c.DataSource.StartsWith($"ha-{ordinal}.", StringComparison.Ordinal);

    private static AgReplicaStateInfo Replica(string name, string role, string sync = "HEALTHY", string conn = "CONNECTED") =>
        new(Name: name, Role: role, SynchronizationHealth: sync, ConnectionState: conn,
            OperationalState: "ONLINE", IsFailoverReady: sync == "HEALTHY",
            AllowConnections: "ALL", AvailabilityMode: "SYNCHRONOUS_COMMIT");

    [Fact]
    public async Task FrozenReplica_IgnoringCancellation_DoesNotHoldThePass()
    {
        // A SIGSTOPped primary kept its TCP session open; the SqlClient call ignored
        // its cancellation and the pass hung 7.5 minutes — no detection, no failover.
        _connFactory.ProbeHangs = host => host.StartsWith("ha-0.", StringComparison.Ordinal);
        _agManager.RoleResolver = _ => "SECONDARY";
        _agManager.ReplicaStatesResolver = _ => [Replica("ha-1", "SECONDARY", conn: "DISCONNECTED")];
        var ag = Ag();
        ag.Spec.Failover = new AgFailoverSpec { HealthCheckTimeoutSeconds = 1 };

        var report = await Checker().CheckHealthAsync(ag, "pw").WaitAsync(TimeSpan.FromSeconds(15));

        Assert.DoesNotContain("ha-0", report.ReachableReplicas);
        Assert.Contains("ha-1", report.ReachableReplicas);
        Assert.Null(report.PrimaryReplica);
    }

    [Fact]
    public async Task ReplicaThatHonoursTheDeadline_IsUnreachable_ThePassDoesNotFail()
    {
        // With a pass shorter than a connection plus a command, the cancellation of one probe went
        // through and failed the whole health check: no detection, no failover.
        _connFactory.ConnectionForHost = host => host.StartsWith("ha-0.", StringComparison.Ordinal)
            ? throw new OperationCanceledException("the deadline of the pass")
            : new SqlConnection($"Server={host},1433");
        _agManager.RoleResolver = _ => "SECONDARY";

        var report = await Checker().CheckHealthAsync(Ag(), "pw", TestContext.Current.CancellationToken);

        Assert.Equal(["ha-1"], report.ReachableReplicas);
    }

    [Fact]
    public async Task CancelledPass_DoesNotReportAnything()
    {
        using var cts = new CancellationTokenSource();
        var gate = _connFactory.Hold(nameof(FakeSqlConnectionFactory.OpenAsync));
        var check = Checker().CheckHealthAsync(Ag(), "pw", cts.Token);
        await gate.WaitForAsync(2);

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
    }

    // ── A secondary that stays silent ─────────────────────────

    /// <summary>ha-0 is the primary; ha-2 never answers until told otherwise.</summary>
    private (AgHealthChecker Checker, SqlAvailabilityGroup Ag, FakeTimeProvider Clock) OneSilentReplica(string silent = "ha-2")
    {
        var clock = new FakeTimeProvider { SkipDelays = true };
        _connFactory.ProbeHangs = host => host.StartsWith(silent + ".", StringComparison.Ordinal);
        _agManager.RoleResolver = c => IsReplica(c, 0) ? "PRIMARY" : "SECONDARY";
        _agManager.ReplicaStatesResolver = _ => [Replica("ha-0", "PRIMARY"), Replica("ha-1", "SECONDARY")];
        var ag = Ag(3);
        ag.Spec.Failover = new AgFailoverSpec { HealthCheckTimeoutSeconds = 5 };
        ag.Status = new SqlAvailabilityGroupStatus { PrimaryReplica = "ha-0" };
        return (new AgHealthChecker(_connFactory, _agManager, NullLogger<AgHealthChecker>.Instance, clock), ag, clock);
    }

    /// <summary>Two passes that waited for <paramref name="silent"/> in vain.</summary>
    private async Task SilentTwiceAsync(AgHealthChecker checker, SqlAvailabilityGroup ag, string silent = "ha-2")
    {
        var connection = _connFactory.ConnectionForHost;
        _connFactory.ProbeHangs = _ => false;
        _connFactory.ConnectionForHost = host => host.StartsWith(silent + ".", StringComparison.Ordinal)
            ? throw new InvalidOperationException("unreachable") : connection(host);
        for (var pass = 0; pass < 2; pass++)
            Assert.DoesNotContain(silent, (await checker.CheckHealthAsync(ag, "pw")).ReachableReplicas);
        _connFactory.ConnectionForHost = connection;
        _connFactory.ProbeHangs = host => host.StartsWith(silent + ".", StringComparison.Ordinal);
    }

    [Fact]
    public async Task SilentSecondary_IsNoLongerWaitedFor_AndIsBackAsSoonAsItAnswers()
    {
        // A dead secondary made every pass last the 3 s of its connection, on one of the workers of the kind.
        var (checker, ag, clock) = OneSilentReplica();
        await SilentTwiceAsync(checker, ag);

        var before = clock.GetUtcNow();
        var report = await checker.CheckHealthAsync(ag, "pw").WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(AgHealthChecker.SilentReplicaMargin, clock.GetUtcNow() - before);
        Assert.Equal("ha-0", report.PrimaryReplica);
        Assert.Equal(["ha-0", "ha-1"], report.ReachableReplicas);
        Assert.Contains("Replica ha-2 is unreachable", report.Warnings);

        // Still probed on the side, one probe at a time.
        var opened = _connFactory.Calls.Count(c => c.Host.StartsWith("ha-2.", StringComparison.Ordinal));
        await checker.CheckHealthAsync(ag, "pw").WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(opened, _connFactory.Calls.Count(c => c.Host.StartsWith("ha-2.", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task SilentSecondary_ThatAnswers_IsInTheReportOfTheSamePass()
    {
        var (checker, ag, _) = OneSilentReplica();
        await SilentTwiceAsync(checker, ag);
        _connFactory.ProbeHangs = _ => false;

        var report = await checker.CheckHealthAsync(ag, "pw");

        Assert.Equal(["ha-0", "ha-1", "ha-2"], report.ReachableReplicas);
    }

    [Theory]
    [InlineData("lastKnownPrimary")]
    [InlineData("fencing")]
    [InlineData("previousPrimary")]
    [InlineData("noPrimary")]
    public async Task ReplicaWhoseAnswerDecides_IsAlwaysWaitedFor(string why)
    {
        var (checker, ag, clock) = OneSilentReplica();
        switch (why)
        {
            case "lastKnownPrimary": ag.Status!.PrimaryReplica = "ha-2"; break;
            case "fencing": ag.Status!.Fencing = new AgFencingStatus { Pod = "ha-2" }; break;
            // It comes back as PRIMARY from its own metadata.
            case "previousPrimary":
                ag.Status!.LastFailover = new AgLastFailoverStatus { From = "ha-2", To = "ha-0", Timestamp = clock.GetUtcNow().UtcDateTime.AddMinutes(-9) };
                break;
            // No failover may be decided while a replica might still answer.
            case "noPrimary": _agManager.RoleResolver = _ => "SECONDARY"; break;
        }
        await SilentTwiceAsync(checker, ag);

        var check = checker.CheckHealthAsync(ag, "pw");

        Assert.NotSame(check, await Task.WhenAny(check, Task.Delay(300, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task PreviousPrimary_SilentForLong_IsASecondaryLikeAnother()
    {
        var (checker, ag, clock) = OneSilentReplica();
        ag.Status!.LastFailover = new AgLastFailoverStatus { From = "ha-2", To = "ha-0", Timestamp = clock.GetUtcNow().UtcDateTime.AddMinutes(-11) };
        await SilentTwiceAsync(checker, ag);

        var report = await checker.CheckHealthAsync(ag, "pw").WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal("ha-0", report.PrimaryReplica);
    }

    [Fact]
    public async Task ExactlyOnePrimary_AllConnected_IsHealthy()
    {
        _agManager.RoleResolver = c => IsReplica(c, 0) ? "PRIMARY" : "SECONDARY";
        _agManager.ReplicaStatesResolver = _ =>
            [Replica("ha-0", "PRIMARY"), Replica("ha-1", "SECONDARY")];

        var report = await Checker().CheckHealthAsync(Ag(), "pw");

        Assert.True(report.IsHealthy);
        Assert.Equal("ha-0", report.PrimaryReplica);
        Assert.Single(report.DetectedPrimaries!);
        Assert.DoesNotContain(report.Warnings, w => w.Contains("SPLIT-BRAIN"));
    }

    [Fact]
    public async Task NoDatabaseInTheAgYet_EngineSaysNotHealthy_IsStillHealthy()
    {
        // A new AG has no database: the engine rolls replica health up from none and calls every
        // replica NOT_HEALTHY. Counting it kept the AG Degraded, and the first database was never added.
        _agManager.RoleResolver = c => IsReplica(c, 0) ? "PRIMARY" : "SECONDARY";
        _agManager.ReplicaStatesResolver = _ =>
            [Replica("ha-0", "PRIMARY", sync: "NOT_HEALTHY"), Replica("ha-1", "SECONDARY", sync: "NOT_HEALTHY")];

        var report = await Checker().CheckHealthAsync(Ag(), "pw");

        Assert.True(report.IsHealthy);
    }

    [Fact]
    public async Task ReplicaNotHealthy_WithDatabases_IsDegraded()
    {
        _agManager.RoleResolver = c => IsReplica(c, 0) ? "PRIMARY" : "SECONDARY";
        _agManager.ReplicaStatesResolver = _ =>
            [Replica("ha-0", "PRIMARY"), Replica("ha-1", "SECONDARY", sync: "NOT_HEALTHY")];
        _agManager.DatabaseStatesResolver = _ => [new("app", "ha-1", "SECONDARY", "SYNCHRONIZING", false, 0, 0)];

        var report = await Checker().CheckHealthAsync(Ag(), "pw");

        Assert.False(report.IsHealthy);
        Assert.Contains(report.Warnings, w => w.Contains("ha-1 synchronization health is NOT_HEALTHY"));
    }

    [Fact]
    public async Task TwoPrimaries_IsSplitBrain_NoElectedPrimary()
    {
        // Both replicas report PRIMARY — the operator must NOT pick one.
        _agManager.RoleResolver = _ => "PRIMARY";
        _agManager.ReplicaStatesResolver = _ =>
            [Replica("ha-0", "PRIMARY"), Replica("ha-1", "PRIMARY")];

        var report = await Checker().CheckHealthAsync(Ag(), "pw");

        Assert.False(report.IsHealthy);
        Assert.Null(report.PrimaryReplica); // no arbitrary election
        Assert.Equal(2, report.DetectedPrimaries!.Count);
        Assert.Contains(report.Warnings, w => w.Contains("SPLIT-BRAIN", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task NoPrimary_ReachableSecondary_ProvidesFallbackView()
    {
        _agManager.RoleResolver = _ => "SECONDARY";
        _agManager.ReplicaStatesResolver = _ =>
            [Replica("ha-0", "SECONDARY"), Replica("ha-1", "SECONDARY")];

        var report = await Checker().CheckHealthAsync(Ag(), "pw");

        Assert.False(report.IsHealthy);
        Assert.Null(report.PrimaryReplica);
        Assert.Empty(report.DetectedPrimaries!);
        // The failover decision still needs data: a secondary-sourced replica view is surfaced.
        Assert.NotEmpty(report.ReplicaStates);
        Assert.Contains(report.Warnings, w => w.Contains("No primary", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task NoPrimary_MergesTheLocalRowOfEveryReachableSecondary()
    {
        // Each secondary's DMV is authoritative about ITSELF only — the other
        // replicas come back UNKNOWN through the metadata join. Taking the first fallback wholesale
        // gave the failover decision a report full of UNKNOWN rows; merging the local rows gives it
        // one authoritative row per reachable secondary.
        _agManager.RoleResolver = _ => "SECONDARY";
        _agManager.ReplicaStatesResolver = c =>
        {
            var self = c.DataSource.StartsWith("ha-0.", StringComparison.Ordinal) ? "ha-0" : "ha-1";
            var other = self == "ha-0" ? "ha-1" : "ha-0";
            return
            [
                Replica(self, "SECONDARY", conn: "DISCONNECTED"), // its session to the DEAD primary
                Replica(other, "UNKNOWN", sync: "UNKNOWN", conn: "UNKNOWN"),
            ];
        };

        var report = await Checker().CheckHealthAsync(Ag(), "pw");

        Assert.Null(report.PrimaryReplica);
        Assert.Equal(2, report.ReplicaStates.Count);
        Assert.All(report.ReplicaStates, r => Assert.Equal("SECONDARY", r.Role));
        Assert.Contains(report.ReplicaStates, r => r.Name == "ha-0");
        Assert.Contains(report.ReplicaStates, r => r.Name == "ha-1");
    }

    [Fact]
    public async Task PrimaryUnreachable_SecondaryReachable_ReportedReachabilityIsAccurate()
    {
        // ha-0 (would-be primary) is unreachable; ha-1 answers as secondary.
        _connFactory.ConnectionForHost = host => host.StartsWith("ha-0.", StringComparison.Ordinal)
            ? throw new InvalidOperationException("connection refused")
            : new SqlConnection($"Server={host},1433");
        _agManager.RoleResolver = _ => "SECONDARY";
        _agManager.ReplicaStatesResolver = _ => [Replica("ha-1", "SECONDARY")];

        var report = await Checker().CheckHealthAsync(Ag(), "pw");

        Assert.False(report.IsHealthy);
        Assert.Contains("ha-1", report.ReachableReplicas);
        Assert.DoesNotContain("ha-0", report.ReachableReplicas);
    }

    [Fact]
    public async Task ReplicaWithoutAgMembership_IsFlaggedMissing()
    {
        // ha-1's PV was wiped: it no longer knows the AG.
        _agManager.AgExistsResolver = (c, _) => !IsReplica(c, 1);
        _agManager.RoleResolver = c => IsReplica(c, 0) ? "PRIMARY" : "SECONDARY";
        _agManager.ReplicaStatesResolver = _ => [Replica("ha-0", "PRIMARY")];

        var report = await Checker().CheckHealthAsync(Ag(), "pw");

        Assert.Contains("ha-1", report.ReplicasMissingMembership);
        Assert.False(report.IsHealthy); // missing membership breaks health
    }
}
