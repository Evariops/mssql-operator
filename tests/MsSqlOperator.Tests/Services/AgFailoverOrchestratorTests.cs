using k8s.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Services.Health;
using MsSqlOperator.Services.Metrics;
using MsSqlOperator.Services.SqlServer;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Services;

public class AgFailoverOrchestratorTests
{
    private readonly FakeKubernetesClient _k8s = new();
    private readonly FakeSqlConnectionFactory _connFactory = new();
    private readonly FakeSqlAgManager _agManager = new();
    private readonly FakeAgPodManager _agPodManager = new();
    private readonly FakeReplicaFencer _fencer = new();
    private readonly FakeEventPublisher _eventPublisher = new();
    private readonly OperatorMetrics _metrics = new();
    private readonly FakeTimeProvider _time = new() { SkipDelays = true };
    private readonly AgFailoverOrchestrator _sut;

    public AgFailoverOrchestratorTests()
    {
        _time.SetUtcNow(new DateTimeOffset(2026, 7, 12, 12, 0, 0, TimeSpan.Zero));
        // Default: the old primary is reachable and demotable (the graceful path). Tests that model
        // a dead primary make its connection throw and configure the fencer explicitly.
        _sut = new AgFailoverOrchestrator(
            NullLogger<AgFailoverOrchestrator>.Instance, _k8s, _connFactory,
            _agManager, _agPodManager, _fencer, _eventPublisher, _metrics, _time);
    }

    private static SqlAvailabilityGroup CreateAg(
        bool allowDataLoss = false, Dictionary<string, string>? annotations = null) => new()
        {
            Metadata = new V1ObjectMeta
            {
                Name = "ag",
                NamespaceProperty = "default",
                Uid = "uid-1",
                Annotations = annotations
            },
            Spec = new SqlAvailabilityGroupSpec
            {
                Replicas = new AgReplicaTopologySpec { Count = 3 },
                // Threshold 1: unit tests exercise the failover decision itself; the debounce has its own test.
                Failover = new AgFailoverSpec { OperatorManaged = true, AllowAutomaticDataLossFailover = allowDataLoss, PrimaryUnreachableThreshold = 1 }
            },
            Status = new SqlAvailabilityGroupStatus { PrimaryReplica = "ag-0" }
        };

    private static AgReplicaStateInfo Replica(string name, string role, bool ready, string conn = "CONNECTED", string sync = "HEALTHY")
        => new(name, role, sync, conn, "ONLINE", ready, "ALL", "SYNCHRONOUS_COMMIT");

    private static AgHealthReport Health(string? primary, params AgReplicaStateInfo[] replicas)
        => new(primary != null, primary, replicas.ToList(), [], [], replicas.Select(r => r.Name).ToList(), []);

    /// <summary>A secondary that lost its primary, as it reports itself: disconnected from it,
    /// its databases NOT SYNCHRONIZING.</summary>
    private static AgReplicaStateInfo Lost(string name, bool ready = false)
        => Replica(name, "SECONDARY", ready, conn: "DISCONNECTED", sync: "NOT_HEALTHY");

    private static AgDatabaseStateInfo LocalDb(string replica, decimal lsn, string db = "app")
        => new(db, replica, "SECONDARY", "NOT SYNCHRONIZING", false, 0, 0, LastHardenedLsn: lsn);

    /// <summary>What the operator recorded while the primary was alive.</summary>
    private static void SynchronizedAtLoss(SqlAvailabilityGroup ag, int requiredSync, params string[] replicas)
    {
        ag.Status!.LastSynchronizedReplicas = [.. replicas];
        ag.Status.LastRequiredSynchronizedSecondaries = requiredSync;
    }

    /// <summary>The unreachable-primary window requires wall-clock time to pass, not
    /// just passes to be counted. Move the fake clock past it.</summary>
    private void ElapseUnreachableWindow() => _time.Advance(TimeSpan.FromSeconds(30));

    /// <summary>Makes the old primary unreachable over SQL, as a dead/partitioned node would be.</summary>
    private void OldPrimaryUnreachable(string pod = "ag-0")
    {
        var previous = _connFactory.ConnectionForHost;
        _connFactory.ConnectionForHost = host => host.StartsWith($"{pod}.", StringComparison.Ordinal)
            ? throw new InvalidOperationException("unreachable")
            : previous(host);
    }

    [Fact]
    public async Task NoAnnotations_WithHealthyPrimary_DoesNothing()
    {
        var ag = CreateAg();
        var health = Health("ag-0", Replica("ag-0", "PRIMARY", true), Replica("ag-1", "SECONDARY", true));

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.NoAction, outcome);
        Assert.Empty(_agManager.FailoverCalls);
    }

    [Fact]
    public async Task NoPrimary_SecondaryStillConnectedToIt_PrimaryIsAlive_NoFailover()
    {
        // A secondary still CONNECTED is receiving the primary's log — the primary is up
        // and only the operator cannot reach it. Failing over killed a working primary.
        var ag = CreateAg(allowDataLoss: true);
        var health = Health(null, Replica("ag-1", "SECONDARY", ready: true));

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.NoAction, outcome);
        Assert.Empty(_agManager.FailoverCalls);
        Assert.Empty(_agManager.ForceFailoverCalls);
        Assert.Empty(_fencer.FenceCalls);
        Assert.Null(ag.Status!.PrimaryUnreachableSince);
        Assert.Contains("PrimaryUnreachableFromOperator", _eventPublisher.Reasons);
    }

    [Fact]
    public async Task NoPrimary_ReplicaRefusingTheLogin_DoesNotArmFailover()
    {
        // During an sa rotation the replicas refuse the operator's login — they are alive.
        var ag = CreateAg(allowDataLoss: true);
        var health = Health(null, Lost("ag-1")) with { AuthenticationFailedReplicas = ["ag-0"] };

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.NoAction, outcome);
        Assert.Equal(0, ag.Status!.PrimaryUnreachableCount);
        Assert.Contains("OperatorLoginRefused", _eventPublisher.Reasons);
    }

    [Fact]
    public async Task NoPrimary_SurvivorWithHighestLsn_EverySynchronizedReplicaAlive_LosslessFailover()
    {
        // The survivors only see themselves as NOT SYNCHRONIZING once the primary is gone; the
        // decision uses what was recorded from the primary and the hardened LSN of each survivor.
        var ag = CreateAg();
        SynchronizedAtLoss(ag, 1, "ag-1", "ag-2");
        var health = new AgHealthReport(false, null, [Lost("ag-1"), Lost("ag-2")],
            [LocalDb("ag-1", 90), LocalDb("ag-2", 120)], [], ["ag-1", "ag-2"], []);
        _agManager.RoleResolver = c => c.DataSource.StartsWith("ag-0", StringComparison.Ordinal) ? "PRIMARY" : "SECONDARY";

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.PlannedFailover, outcome);
        Assert.Single(_agManager.FailoverCalls);
        Assert.Empty(_agManager.ForceFailoverCalls);
        Assert.Equal("ag-2", ag.Status!.PrimaryReplica);
        Assert.False(ag.Status.LastFailover!.DataLoss);
        // The reachable old primary is DEMOTED — never left as a second primary.
        Assert.Single(_agManager.DemoteCalls, a => a == "ag");
    }

    private (SqlAvailabilityGroup Ag, AgHealthReport Health) LosslessFailoverScenario()
    {
        var ag = CreateAg();
        SynchronizedAtLoss(ag, 1, "ag-1", "ag-2");
        var health = new AgHealthReport(false, null, [Lost("ag-1"), Lost("ag-2")],
            [LocalDb("ag-1", 90), LocalDb("ag-2", 120)], [], ["ag-1", "ag-2"], []);
        _agManager.RoleResolver = c => c.DataSource.StartsWith("ag-0", StringComparison.Ordinal) ? "PRIMARY" : "SECONDARY";
        return (ag, health);
    }

    [Fact]
    public async Task Failover_IntentionPersistedBeforeAnyEffect_ThenRecorded()
    {
        // The failover intention is written before the first effect, and becomes the record.
        var (ag, health) = LosslessFailoverScenario();

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        var patch = Assert.Single(_k8s.PatchStatusCalls);
        var intent = Assert.IsType<AgLastFailoverStatus>(patch.Patch["failoverIntent"]);
        Assert.Equal("ag-2", intent.To);
        Assert.Single(_agManager.FailoverCalls);
        Assert.Same(intent, ag.Status!.LastFailover);
        Assert.Null(ag.Status.FailoverIntent);
    }

    [Fact]
    public async Task Failover_IntentionNotPersisted_NothingIsDone()
    {
        // A 409 (or 5xx, timeout) on the intention stops the failover before any effect.
        var (ag, health) = LosslessFailoverScenario();
        _k8s.PatchStatusFailure = new InvalidOperationException("409 Conflict");

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.Failed, outcome);
        Assert.Empty(_agManager.FailoverCalls);
        Assert.Empty(_agManager.DemoteCalls);
        Assert.Null(ag.Status!.FailoverIntent);
        Assert.Equal("ag-0", ag.Status.PrimaryReplica);
    }

    [Fact]
    public async Task ForcedFailover_DivergenceIsWrittenWithTheIntention()
    {
        // The divergence is persisted in the same patch as the intention, before the promotion.
        var ag = CreateAg(allowDataLoss: true);
        var health = Health(null, Lost("ag-1"));
        health = health with { DatabaseStates = [LocalDb("ag-1", 77)] };

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        var patch = Assert.Single(_k8s.PatchStatusCalls, p => p.Patch.ContainsKey("failoverIntent"));
        var divergences = Assert.IsType<List<AgDivergenceStatus>>(patch.Patch["openDivergences"]);
        var divergence = Assert.Single(divergences);
        Assert.Equal("ag-1", divergence.To);
        Assert.Equal("77", divergence.ForkLsns!["app"]);
    }

    [Fact]
    public async Task IntentionThatTookEffect_IsRecordedOnTheNextPass()
    {
        // The operator stopped right after the promotion; the next pass finds ag-2 primary.
        var ag = CreateAg();
        var at = new DateTime(2026, 7, 12, 11, 59, 0, DateTimeKind.Utc);
        ag.Status!.FailoverIntent = new AgLastFailoverStatus { Timestamp = at, From = "ag-0", To = "ag-2", Reason = "AutoFailover" };
        var health = Health("ag-2", Replica("ag-2", "PRIMARY", true), Replica("ag-1", "SECONDARY", true));

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Null(ag.Status.FailoverIntent);
        Assert.Equal("ag-2", ag.Status.LastFailover!.To);
        Assert.Equal(at, ag.Status.LastFailover.Timestamp);
        Assert.Equal("ag-2", ag.Status.PrimaryReplica);
        Assert.Contains("FailoverRecorded", _eventPublisher.Reasons);
        Assert.Empty(_agManager.FailoverCalls);
    }

    [Fact]
    public async Task IntentionWithoutEffect_IsDroppedOnTheNextPass()
    {
        var ag = CreateAg();
        ag.Status!.FailoverIntent = new AgLastFailoverStatus { Timestamp = DateTime.UtcNow, From = "ag-0", To = "ag-2" };
        var health = Health("ag-0", Replica("ag-0", "PRIMARY", true), Replica("ag-1", "SECONDARY", true));

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Null(ag.Status.FailoverIntent);
        Assert.Null(ag.Status.LastFailover);
        Assert.Contains("FailoverIntentDropped", _eventPublisher.Reasons);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("ag-2")]
    public async Task NoPrimary_PreviousPrimaryUnknown_AnotherReplicaSilent_NoAutomaticPromotion(string? lastPrimary)
    {
        // The status was lost (or names the target): ag-0 does not answer and may be the
        // writer. Promoting ag-2 would make a second primary.
        var ag = CreateAg();
        ag.Status!.PrimaryReplica = lastPrimary;
        SynchronizedAtLoss(ag, 1, "ag-1", "ag-2");
        var health = new AgHealthReport(false, null, [Lost("ag-1"), Lost("ag-2")],
            [LocalDb("ag-1", 90), LocalDb("ag-2", 120)], [], ["ag-1", "ag-2"], []);

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.AwaitingManualIntervention, outcome);
        Assert.Empty(_agManager.FailoverCalls);
        Assert.Empty(_agManager.ForceFailoverCalls);
        Assert.Contains("FailoverRefusedUnknownPrimary", _eventPublisher.Reasons);
        Assert.Equal("FailoverRefusedUnknownPrimary", ag.Status.Conditions!.Single(c => c.Type == "NeedsAttention").Reason);
    }

    [Fact]
    public async Task NoPrimary_PreviousPrimaryUnknown_EveryOtherReplicaAnswersAsSecondary_Promotes()
    {
        // Nobody else can be writing when every other replica answers and is not primary.
        var ag = CreateAg();
        ag.Status!.PrimaryReplica = null;
        SynchronizedAtLoss(ag, 1, "ag-0", "ag-1", "ag-2");
        var health = new AgHealthReport(false, null, [Lost("ag-0"), Lost("ag-1"), Lost("ag-2")],
            [LocalDb("ag-0", 100), LocalDb("ag-1", 90), LocalDb("ag-2", 120)], [], ["ag-0", "ag-1", "ag-2"], []);

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.DoesNotContain("FailoverRefusedUnknownPrimary", _eventPublisher.Reasons);
    }

    [Fact]
    public async Task NoPrimary_CommitsWithoutSecondary_WarnsThatThePrimaryMayStillServe()
    {
        // Cut from the operator and from its secondaries but not from its clients, the
        // primary kept committing alone (REQUIRED_SYNCHRONIZED_SECONDARIES_TO_COMMIT lowered to 0);
        // the event only told the human how to force.
        var ag = CreateAg(allowDataLoss: false);
        ag.Status!.PrimaryReplica = "ag-0";
        SynchronizedAtLoss(ag, 0);
        var health = new AgHealthReport(false, null, [Lost("ag-1")], [LocalDb("ag-1", 120)], [], ["ag-1"], []);

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.AwaitingManualIntervention, outcome);
        Assert.Contains(_eventPublisher.Calls, c => c.Reason == "FailoverNeedsIntervention"
                                                    && c.Message.Contains("ag-0 may still be serving its clients"));
    }

    private static V1Pod ReadyPod(string name) => new()
    {
        Metadata = new V1ObjectMeta { Name = name },
        Status = new V1PodStatus { Conditions = [new V1PodCondition { Type = "Ready", Status = "True" }] },
    };

    [Theory]
    [InlineData(true, "reaches none of the replicas although their pods are ready")] // A blind operator
    [InlineData(false, "None of the replica pods is ready")]                           // The node was down
    public async Task NoReplicaReachable_NeverFences_AndNamesTheLikelyCause(bool podsReady, string hint)
    {
        var ag = CreateAg(allowDataLoss: false);
        ag.Status!.PrimaryReplica = "ag-0";
        SynchronizedAtLoss(ag, 1, "ag-1", "ag-2");
        var health = new AgHealthReport(false, null, [], [], [], [], []);
        if (podsReady)
            _agPodManager.AgPods = [ReadyPod("ag-0"), ReadyPod("ag-1"), ReadyPod("ag-2")];

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.AwaitingManualIntervention, outcome);
        Assert.Empty(_fencer.FenceCalls);
        Assert.Contains(_eventPublisher.Calls, c => c.Reason == "FailoverNeedsIntervention" && c.Message.Contains(hint));
        // The decision the on-call has to take is in the status, not only in an event.
        var attention = ag.Status.Conditions!.Single(c => c.Type == "NeedsAttention");
        Assert.Equal("True", attention.Status);
        Assert.Equal("NoLosslessFailoverTarget", attention.Reason);
    }

    [Fact]
    public async Task NoPrimary_SynchronizedReplicaUnreachable_IsNotProvablyLossless()
    {
        // ag-2 was synchronized and might hold commits ag-1 never received.
        var ag = CreateAg(allowDataLoss: false);
        SynchronizedAtLoss(ag, 1, "ag-1", "ag-2");
        var health = new AgHealthReport(false, null, [Lost("ag-1")], [LocalDb("ag-1", 120)], [], ["ag-1"], []);

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.AwaitingManualIntervention, outcome);
        Assert.Empty(_agManager.FailoverCalls);
        Assert.Contains(_eventPublisher.Calls, c => c.Reason == "FailoverNeedsIntervention" && c.Message.Contains("ag-2"));
    }

    [Fact]
    public async Task NoPrimary_RequiredSyncWasZero_IsNotProvablyLossless()
    {
        // At REQUIRED_SYNCHRONIZED_SECONDARIES_TO_COMMIT = 0 the primary could commit alone.
        var ag = CreateAg(allowDataLoss: false);
        SynchronizedAtLoss(ag, 0, "ag-1");
        var health = new AgHealthReport(false, null, [Lost("ag-1")], [LocalDb("ag-1", 120)], [], ["ag-1"], []);

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.AwaitingManualIntervention, outcome);
        Assert.Empty(_agManager.FailoverCalls);
    }

    [Fact]
    public async Task NoPrimary_StaleSynchronizedRecord_ADesignatedSynchronousReplicaUnreachable_IsNotLossless()
    {
        // The record said only ag-1 was synchronized; ag-2, synchronous by the topology, may have
        // hardened commits since. With k = 1, one answering secondary out of two proves nothing.
        var ag = CreateAg(allowDataLoss: false);
        ag.Spec.Replicas.SynchronousCount = 3;
        SynchronizedAtLoss(ag, 1, "ag-1");
        var health = new AgHealthReport(false, null, [Lost("ag-1")], [LocalDb("ag-1", 120)], [], ["ag-1"], []);

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.AwaitingManualIntervention, outcome);
        Assert.Empty(_agManager.FailoverCalls);
        Assert.Contains(_eventPublisher.Calls, c => c.Reason == "FailoverNeedsIntervention" && c.Message.Contains("ag-2"));
    }

    [Fact]
    public async Task NoPrimary_EnoughSecondariesAnswerForK_IsLossless_EvenWithOneUnreachable()
    {
        // V + k > N: with k = 2 every commit was on two of the two synchronous secondaries; the one
        // that answers holds them all.
        var ag = CreateAg(allowDataLoss: false);
        ag.Spec.Replicas.SynchronousCount = 3;
        SynchronizedAtLoss(ag, 2, "ag-1", "ag-2");
        var health = new AgHealthReport(false, null, [Lost("ag-1")], [LocalDb("ag-1", 120)], [], ["ag-1"], []);
        _agManager.RoleResolver = c => c.DataSource.StartsWith("ag-0", StringComparison.Ordinal) ? "PRIMARY" : "SECONDARY";

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.PlannedFailover, outcome);
        Assert.Equal("ag-1", ag.Status!.PrimaryReplica);
    }

    [Fact]
    public async Task NoPrimary_ASecondaryRefusingTheLogin_DoesNotHoldTheFailoverBack()
    {
        // Only a refusal by the primary itself says it is alive.
        var ag = CreateAg(allowDataLoss: true);
        var health = Health(null, Lost("ag-1")) with { AuthenticationFailedReplicas = ["ag-2"] };
        OldPrimaryUnreachable();

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(1, ag.Status!.PrimaryUnreachableCount);
        Assert.DoesNotContain("OperatorLoginRefused", _eventPublisher.Reasons);
    }

    [Fact]
    public async Task NoPrimary_StillConnectedSecondary_PastTheBound_NeedsAttention()
    {
        // The half-dead primary — no session for the operator, its HADR endpoint still feeding a
        // secondary — had no bound and no exit.
        var ag = CreateAg(allowDataLoss: true);
        var health = Health(null, Replica("ag-1", "SECONDARY", ready: true));

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        _time.Advance(AgFailoverOrchestrator.UnreachableFromOperatorAttentionAfter);
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.AwaitingManualIntervention, outcome);
        Assert.Empty(_agManager.FailoverCalls);
        Assert.Contains(ag.Status!.Conditions!, c => c is { Type: "NeedsAttention", Status: "True", Reason: "PrimaryUnreachableFromOperator" });
    }

    [Fact]
    public async Task NoPrimary_StillConnectedSecondary_ButThePrimaryPodNotReadyForTheWindow_IsTreatedAsLost()
    {
        var ag = CreateAg(allowDataLoss: true);
        var health = Health(null, Replica("ag-1", "SECONDARY", ready: true));
        _k8s.SetGet("ag-0", "default", new V1Pod
        {
            Metadata = new V1ObjectMeta { Name = "ag-0", NamespaceProperty = "default" },
            Status = new V1PodStatus
            {
                Conditions = [new V1PodCondition { Type = "Ready", Status = "False", LastTransitionTime = _time.GetUtcNow().UtcDateTime.AddMinutes(-2) }],
            },
        });

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Contains("PrimaryNotServing", _eventPublisher.Reasons);
        Assert.Equal(1, ag.Status!.PrimaryUnreachableCount);
        Assert.Null(ag.Status.PrimaryUnreachableFromOperatorSince);
    }

    [Fact]
    public async Task PrimaryReport_RecordsSynchronizedReplicasAndRequiredSync()
    {
        var ag = CreateAg();
        var health = new AgHealthReport(true, "ag-0",
            [Replica("ag-0", "PRIMARY", true), Replica("ag-1", "SECONDARY", true), Replica("ag-2", "SECONDARY", false, conn: "DISCONNECTED")],
            [
                new("app", "ag-1", "SECONDARY", "SYNCHRONIZED", true, 0, 0),
                new("app", "ag-2", "SECONDARY", "NOT SYNCHRONIZING", false, 0, 0),
            ],
            [], ["ag-0", "ag-1", "ag-2"], [], RequiredSynchronizedSecondaries: 1);

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(["ag-1"], ag.Status!.LastSynchronizedReplicas);
        Assert.Equal(1, ag.Status.LastRequiredSynchronizedSecondaries);
    }

    [Fact]
    public async Task UnreachableOldPrimary_FencingSpansPasses_ThenPromotes()
    {
        // The graceful deletion takes the pod's grace period; waiting for it inside one pass
        // exceeded the pass budget and the promotion never happened.
        var ag = CreateAg(allowDataLoss: true);
        var health = Health(null, Lost("ag-1"));
        OldPrimaryUnreachable();
        _agManager.LocalReplicaRole = "SECONDARY";
        _fencer.Result = MsSqlOperator.Services.Breakout.FenceResult.Pending("graceful deletion requested");

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var before = _time.GetUtcNow();
        var first = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.FencingInProgress, first);
        Assert.Equal("ag-1", ag.Status!.Fencing!.Target);
        Assert.Empty(_agManager.ForceFailoverCalls);
        // Longer than the 10 s grace period, far from the 2-minute budget of a pass.
        Assert.InRange(_time.GetUtcNow() - before, TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(20));

        _fencer.Result = FakeReplicaFencer.Confirmed;
        var second = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.ForcedFailover, second);
        Assert.Null(ag.Status.Fencing);
        Assert.Equal("ag-1", ag.Status.PrimaryReplica);
    }

    [Theory]
    [InlineData("Plan")]
    [InlineData("Observe")]
    public async Task UnreachableOldPrimary_AgNotInApplyMode_NothingIsFenced(string mode)
    {
        // In Plan mode the promotion was withheld, but the fencing deleted the pod of
        // the frozen primary thirteen times in 45 s — the gateway judged the deletion by the pod.
        var ag = CreateAg(allowDataLoss: true);
        ag.Spec.Automation = new MsSqlOperator.Entities.Common.AutomationSpec { Mode = mode };
        var health = Health(null, Lost("ag-1"));
        OldPrimaryUnreachable();

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.NoAction, outcome);
        Assert.Empty(_fencer.FenceCalls);
        Assert.Empty(_agManager.ForceFailoverCalls);
        Assert.Null(ag.Status!.Fencing);
    }

    [Theory]
    [InlineData(MsSqlOperator.Services.Breakout.ReplicaFencer.GracefulDeletionStage)]
    // The detachment was only read again on the next pass, 1 s of requeue and a whole health read later.
    [InlineData(MsSqlOperator.Services.Breakout.ReplicaFencer.StorageDetachStage)]
    public async Task UnreachableOldPrimary_FencingFollowedWithinThePass_PromotesAsSoonAsItIsIsolated(string stage)
    {
        // The pod left at the end of its grace period, but the next pass saw it 10 s
        // later — after its recreated instance had come back as PRIMARY, before the promotion.
        var ag = CreateAg(allowDataLoss: true);
        var health = Health(null, Lost("ag-1"));
        OldPrimaryUnreachable();
        _agManager.LocalReplicaRole = "SECONDARY";
        _fencer.PendingStage = stage;
        _fencer.Sequence.Enqueue(MsSqlOperator.Services.Breakout.FenceResult.Pending("graceful deletion requested"));
        _fencer.Sequence.Enqueue(MsSqlOperator.Services.Breakout.FenceResult.Pending("waiting for the kubelet"));
        _fencer.Result = FakeReplicaFencer.Confirmed;

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.ForcedFailover, outcome);
        Assert.Equal(3, _fencer.FenceCalls.Count);
        Assert.Equal("ag-1", ag.Status!.PrimaryReplica);
    }

    [Fact]
    public async Task ASurvivorPromotedDuringTheFencing_IsNotPromotedOver()
    {
        // The health report dates from before the wait for the fencing.
        var ag = CreateAg(allowDataLoss: true);
        var health = Health(null, Lost("ag-1"), Lost("ag-2"));
        OldPrimaryUnreachable();
        _agManager.RoleResolver = c => c.DataSource.StartsWith("ag-2", StringComparison.Ordinal) ? "PRIMARY" : "SECONDARY";
        _fencer.Sequence.Enqueue(MsSqlOperator.Services.Breakout.FenceResult.Pending("waiting for the kubelet"));
        _fencer.Result = FakeReplicaFencer.Confirmed;

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.NoAction, outcome);
        Assert.Empty(_agManager.ForceFailoverCalls);
        Assert.Contains(_eventPublisher.Calls, c => c.Reason == "FailoverCancelled" && c.Message.Contains("ag-2 became the primary"));
    }

    [Fact]
    public async Task UnreachableOldPrimary_IsDeroutedBeforeItsDemotionIsTried_ForOneSecondAtMost()
    {
        // It kept its writer label for the 3 s of a connection that had just timed out in the same pass.
        var ag = CreateAg(allowDataLoss: true);
        var health = Health(null, Lost("ag-1"));
        _fencer.Result = FakeReplicaFencer.Confirmed;
        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var probe = _connFactory.Hold(nameof(FakeSqlConnectionFactory.CreateProbeConnectionAsync));

        var failover = _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        await probe.WaitForAsync(1);

        Assert.Contains(_agPodManager.RoleLabelCalls, c => c == ("ag-0", "resolving"));
        Assert.Contains(_agPodManager.ReadabilityCalls, c => c.Pod == "ag-0" && c.ListenerReady == "none");
        Assert.Empty(_fencer.FenceCalls);
        _time.Advance(TimeSpan.FromSeconds(1));
        while (_fencer.FenceCalls.Count == 0 && !failover.IsCompleted)
            await Task.Yield();
        probe.Open();
        Assert.Equal(FailoverOutcome.ForcedFailover, await failover);
    }

    [Theory]
    [InlineData(4, 4)]    // the secondaries lost it 4 s after the operator
    [InlineData(300, 10)] // cut from the operator for minutes, then from its secondaries: 10 s at most
    public async Task TimeTheSecondariesStillSawThePrimary_CountsInTheWindow_TenSecondsAtMost(int silentFor, int credit)
    {
        var ag = CreateAg();
        ag.Status!.PrimaryUnreachableFromOperatorSince = _time.GetUtcNow().UtcDateTime.AddSeconds(-silentFor);
        ag.Spec.Failover!.PrimaryUnreachableThreshold = 3;

        await _sut.ReconcileFailoverAsync(ag, "pw", Health(null, Lost("ag-1")), CancellationToken.None);

        Assert.Equal(_time.GetUtcNow().UtcDateTime.AddSeconds(-credit), ag.Status.PrimaryUnreachableSince);
        Assert.Null(ag.Status.PrimaryUnreachableFromOperatorSince);
    }

    [Fact]
    public async Task TheCredit_NeverLeavesLessThanTwentySecondsToWait()
    {
        // A window of 24 s: only 4 s of the silence count.
        var ag = CreateAg();
        ag.Status!.PrimaryUnreachableFromOperatorSince = _time.GetUtcNow().UtcDateTime.AddSeconds(-10);
        ag.Spec.Failover!.PrimaryUnreachableThreshold = 3;
        ag.Spec.Failover.HealthCheckIntervalSeconds = 8;

        await _sut.ReconcileFailoverAsync(ag, "pw", Health(null, Lost("ag-1")), CancellationToken.None);

        Assert.Equal(_time.GetUtcNow().UtcDateTime.AddSeconds(-4), ag.Status.PrimaryUnreachableSince);
    }

    [Theory]
    [InlineData(1, 0, 10)]   // first miss, 30 s left and two passes to go: the interval
    [InlineData(1, 10, 7)]   // 10 s credited: spread over the 20 s left, 3 s of probe each
    [InlineData(2, 26, 1)]   // the last pass ends with the window, not one interval later
    [InlineData(2, 15, 10)]
    [InlineData(2, 31, 1)]   // window over, a pass missing
    [InlineData(3, 29, 1)]   // passes done, window not over
    [InlineData(3, 31, 10)]  // decided: a failover that waits for a human is not looked at every second
    public void NextPassWithoutPrimary_EndsWithTheWindow(int count, int elapsed, int expected)
    {
        var now = new DateTime(2026, 7, 12, 12, 0, 0, DateTimeKind.Utc);
        var status = new SqlAvailabilityGroupStatus { PrimaryUnreachableCount = count, PrimaryUnreachableSince = now.AddSeconds(-elapsed) };

        Assert.Equal(TimeSpan.FromSeconds(expected), AgFailoverOrchestrator.NextPassWithoutPrimary(new AgFailoverSpec(), status, now));
    }

    [Theory]
    [InlineData(5, 2)]
    [InlineData(45, 10)] // the secondaries still see it: a problem of the operator, nothing to hurry for
    public void NextPass_WhileTheSecondariesStillSeeThePrimary(int since, int expected)
    {
        var now = new DateTime(2026, 7, 12, 12, 0, 0, DateTimeKind.Utc);
        var status = new SqlAvailabilityGroupStatus { PrimaryUnreachableFromOperatorSince = now.AddSeconds(-since) };

        Assert.Equal(TimeSpan.FromSeconds(expected), AgFailoverOrchestrator.NextPassWithoutPrimary(new AgFailoverSpec(), status, now));
    }

    [Fact]
    public async Task FencingFailingBeforeItsFirstStage_LeavesNoRecord_AndTheNextPassRetries()
    {
        // A fencing record persisted before FenceAsync filled it in named no pod: every later pass
        // went to ContinueFencedFailoverAsync with an empty name and threw — failover wedged.
        var ag = CreateAg(allowDataLoss: true);
        var health = Health(null, Lost("ag-1"));
        OldPrimaryUnreachable();
        _fencer.Throws = new HttpRequestException("API server unavailable");

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var failed = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.Failed, failed);
        Assert.Null(ag.Status!.Fencing);

        _fencer.Throws = null;
        _fencer.Result = FakeReplicaFencer.Confirmed;
        ElapseUnreachableWindow();
        var retried = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.ForcedFailover, retried);
        Assert.Equal(["ag-0", "ag-0"], _fencer.FenceCalls);
    }

    [Fact]
    public async Task FencingRecordWithoutPod_IsDropped()
    {
        var ag = CreateAg(allowDataLoss: true);
        ag.Status!.Fencing = new AgFencingStatus { Target = "ag-1", AllowDataLoss = true };

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", Health(null, Lost("ag-1")), CancellationToken.None);

        Assert.Equal(FailoverOutcome.AwaitingManualIntervention, outcome);
        Assert.Null(ag.Status.Fencing);
        Assert.Empty(_fencer.FenceCalls);
    }

    [Fact]
    public async Task FencingInProgress_TransientError_KeepsTheRecordForTheNextPass()
    {
        var ag = CreateAg(allowDataLoss: true);
        ag.Status!.Fencing = new AgFencingStatus
        {
            Pod = "ag-0",
            PodUid = "pod-uid",
            Stage = MsSqlOperator.Services.Breakout.ReplicaFencer.GracefulDeletionStage,
            Target = "ag-1",
            AllowDataLoss = true,
        };
        _fencer.Throws = new HttpRequestException("API server unavailable");

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", Health(null, Lost("ag-1")), CancellationToken.None);

        Assert.Equal(FailoverOutcome.FencingInProgress, outcome);
        Assert.NotNull(ag.Status.Fencing);
        Assert.Contains("FailoverFailed", _eventPublisher.Reasons);
    }

    [Fact]
    public async Task FailedPromotion_OldPrimaryAlreadyNotPrimary_IsNotForcedBackIntoTheRole()
    {
        // The previous primary answered as SECONDARY: it was never demoted by this pass, and may be
        // behind. Rolling back onto it ran FORCE_FAILOVER_ALLOW_DATA_LOSS on a lagging copy.
        var annotations = new Dictionary<string, string> { [AgFailoverOrchestrator.ForceFailoverToAnnotation] = "ag-1" };
        var ag = CreateAg(annotations: annotations);
        var health = Health(null, Replica("ag-0", "SECONDARY", ready: true), Replica("ag-1", "SECONDARY", ready: true));
        _agManager.RoleResolver = _ => "SECONDARY";
        _agManager.PromotionFails = c => c.DataSource.StartsWith("ag-1.", StringComparison.Ordinal);

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.Failed, outcome);
        Assert.DoesNotContain(_agManager.PromotionHosts, h => h.StartsWith("ag-0.", StringComparison.Ordinal));
        Assert.DoesNotContain("FailoverRolledBack", _eventPublisher.Reasons);
        Assert.DoesNotContain(_agPodManager.ReadabilityCalls, c => c.Pod == "ag-0" && c.ListenerReady == "writer");
    }

    [Fact]
    public async Task FailedPromotion_OldPrimaryDemotedInThisPass_IsPromotedBack()
    {
        var annotations = new Dictionary<string, string> { [AgFailoverOrchestrator.FailoverToAnnotation] = "ag-1" };
        var ag = CreateAg(annotations: annotations);
        var health = Health("ag-0", Replica("ag-0", "PRIMARY", true), Replica("ag-1", "SECONDARY", ready: true));
        _agManager.RoleResolver = c => c.DataSource.StartsWith("ag-0", StringComparison.Ordinal) ? "PRIMARY" : "SECONDARY";
        _agManager.PromotionFails = c => c.DataSource.StartsWith("ag-1.", StringComparison.Ordinal);

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.Failed, outcome);
        Assert.Single(_agManager.DemoteCalls);
        Assert.Contains(_agManager.PromotionHosts, h => h.StartsWith("ag-0.", StringComparison.Ordinal));
        Assert.Contains("FailoverRolledBack", _eventPublisher.Reasons);
    }

    [Fact]
    public async Task Promotion_ReusesTheConnectionAlreadyOpenToTheTarget()
    {
        var annotations = new Dictionary<string, string> { [AgFailoverOrchestrator.FailoverToAnnotation] = "ag-1" };
        var ag = CreateAg(annotations: annotations);
        var health = Health("ag-0", Replica("ag-0", "PRIMARY", true), Replica("ag-1", "SECONDARY", ready: true));
        _agManager.RoleResolver = c => c.DataSource.StartsWith("ag-0", StringComparison.Ordinal) ? "PRIMARY" : "SECONDARY";

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.PlannedFailover, outcome);
        Assert.Single(_connFactory.Calls, c => c.Host == "ag-1.ag-headless.default.svc.cluster.local");
    }

    [Fact]
    public async Task PlannedFailover_TargetNotSynchronizedOnThePrimary_AbortsAndRestoresTheWriter()
    {
        // The documented precondition is checked on the primary right before demoting it.
        var annotations = new Dictionary<string, string> { [AgFailoverOrchestrator.FailoverToAnnotation] = "ag-1" };
        var ag = CreateAg(annotations: annotations);
        var health = Health("ag-0", Replica("ag-0", "PRIMARY", true), Replica("ag-1", "SECONDARY", ready: true));
        _agManager.RoleResolver = c => c.DataSource.StartsWith("ag-0", StringComparison.Ordinal) ? "PRIMARY" : "SECONDARY";
        _agManager.DatabaseStatesResolver = _ => [new("app", "ag-1", "SECONDARY", "SYNCHRONIZING", false, 10, 0)];

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.Failed, outcome);
        Assert.Empty(_agManager.DemoteCalls);
        Assert.Empty(_agManager.FailoverCalls);
        Assert.Contains("WriterRestored", _eventPublisher.Reasons);
        Assert.Contains(_agPodManager.ReadabilityCalls, c => c.Pod == "ag-0" && c.ListenerReady == "writer");
    }

    [Fact]
    public async Task NoPrimary_NoSyncReady_DataLossDisallowed_AwaitsManualIntervention()
    {
        var ag = CreateAg(allowDataLoss: false);
        var health = Health(null, Lost("ag-1"));

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.AwaitingManualIntervention, outcome);
        Assert.Empty(_agManager.FailoverCalls);
        Assert.Empty(_agManager.ForceFailoverCalls);
    }

    [Fact]
    public async Task NoPrimary_NoSyncReady_DataLossAllowed_ForcesFailoverAfterFencingTheDeadPrimary()
    {
        var ag = CreateAg(allowDataLoss: true);
        var health = Health(null, Lost("ag-1"));
        OldPrimaryUnreachable();                       // dead node: demotion impossible
        _fencer.Result = FakeReplicaFencer.Confirmed;  // volumes detached → provably cannot write

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.ForcedFailover, outcome);
        Assert.Single(_agManager.ForceFailoverCalls, a => a == "ag");
        Assert.Contains("ag-0", _fencer.FenceCalls);
        Assert.True(ag.Status!.LastFailover!.DataLoss);
    }

    [Fact]
    public async Task DataLossPromotion_RecordsTheForkPoint()
    {
        // Without the fork point, a bystander that synchronized the previous primary's
        // divergent log could not be told apart from one merely behind.
        var ag = CreateAg(allowDataLoss: true);
        var health = new AgHealthReport(false, null, [Lost("ag-1")], [LocalDb("ag-1", 4850000002562600001m, "ShopDB")], [], ["ag-1"], []);
        OldPrimaryUnreachable();
        _fencer.Result = FakeReplicaFencer.Confirmed;

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.True(ag.Status!.LastFailover!.DataLoss);
        Assert.Equal("4850000002562600001", ag.Status.LastFailover.ForkLsns!["ShopDB"]);
    }

    [Fact]
    public async Task UnreachableOldPrimary_FencingNotConfirmed_AbortsWithoutPromotion()
    {
        // The previous code promoted anyway on the "lossless" path (no fencing at
        // all) and treated "the Pod object left etcd" as proof on the forced path. Neither proves the
        // engine stopped: promoting here is a guaranteed double primary.
        var ag = CreateAg(allowDataLoss: true);
        var health = Health(null, Lost("ag-1", ready: true));
        OldPrimaryUnreachable();
        _fencer.Result = FenceResultNotConfirmed();

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.Failed, outcome);
        Assert.Empty(_agManager.FailoverCalls);
        Assert.Empty(_agManager.ForceFailoverCalls);
        Assert.Contains(_eventPublisher.Calls, c => c.Reason == "FailoverAborted" && c.Type == "Warning");
    }

    private static MsSqlOperator.Services.Breakout.FenceResult FenceResultNotConfirmed() =>
        MsSqlOperator.Services.Breakout.FenceResult.No("CSI driver does not use VolumeAttachments");

    [Fact]
    public async Task APromotionSeenOnItsThirdCheck_IsConfirmedWithinASecond()
    {
        // Checked every 200 ms at first; at 2 s each, the writes waited 4 s more.
        var ag = CreateAg(annotations: new Dictionary<string, string> { [AgFailoverOrchestrator.FailoverToAnnotation] = "ag-1" });
        var health = Health("ag-0", Replica("ag-0", "PRIMARY", true), Replica("ag-1", "SECONDARY", ready: true));
        _agManager.RoleResolver = c => c.DataSource.StartsWith("ag-0", StringComparison.Ordinal) ? "PRIMARY" : "SECONDARY";
        _agManager.PromotionHiddenForChecks = 2;
        var before = _time.GetUtcNow();

        Assert.Equal(FailoverOutcome.PlannedFailover, await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None));

        // Two checks 200 ms apart, then the two reads that find no secondary to resume.
        Assert.Equal(TimeSpan.FromMilliseconds(2 * 200 + 500), _time.GetUtcNow() - before);
        Assert.Equal(0, _agManager.PromotionHiddenForChecks);
    }

    [Fact]
    public async Task APlannedFailover_RecordsItsWritePause()
    {
        // From the old primary de-routed to the new one routed.
        var reasons = new List<string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter == _metrics.Meter && instrument.Name == "mssqloperator.ag.failover.write_pause")
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
        {
            Assert.True(value >= 0);
            foreach (var tag in tags)
                if (tag.Key == "reason")
                    reasons.Add((string)tag.Value!);
        });
        listener.Start();
        var ag = CreateAg(annotations: new Dictionary<string, string> { [AgFailoverOrchestrator.FailoverToAnnotation] = "ag-1" });
        var health = Health("ag-0", Replica("ag-0", "PRIMARY", true), Replica("ag-1", "SECONDARY", ready: true));
        _agManager.RoleResolver = c => c.DataSource.StartsWith("ag-0", StringComparison.Ordinal) ? "PRIMARY" : "SECONDARY";

        Assert.Equal(FailoverOutcome.PlannedFailover, await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None));

        Assert.Equal(["PlannedFailover"], reasons);
    }

    [Fact]
    public async Task RollingUpdateRequest_InTheStatus_IsExecutedAndConsumed()
    {
        // The rolling update no longer writes the failover-to annotation of the user's CR.
        var ag = CreateAg();
        ag.Status = new SqlAvailabilityGroupStatus { RollingUpdate = new AgRollingUpdateStatus { FailoverTarget = "ag-1" } };
        var health = Health("ag-0", Replica("ag-0", "PRIMARY", true), Replica("ag-1", "SECONDARY", ready: true));
        _agManager.RoleResolver = c => c.DataSource.StartsWith("ag-0", StringComparison.Ordinal) ? "PRIMARY" : "SECONDARY";

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.PlannedFailover, outcome);
        Assert.Single(_agManager.FailoverCalls);
        Assert.Null(ag.Status.RollingUpdate.FailoverTarget);
    }

    [Fact]
    public async Task MaintenanceRequest_InTheStatus_IsExecutedAsNodeMaintenance_AndConsumed()
    {
        // The primary is moved before its node stops; FailoverFrom stays (one attempt).
        var ag = CreateAg();
        ag.Status = new SqlAvailabilityGroupStatus
        {
            Maintenance = new MsSqlOperator.Entities.Common.MaintenanceStatus { FailoverTarget = "ag-1", FailoverFrom = "ag-0" },
        };
        var health = Health("ag-0", Replica("ag-0", "PRIMARY", true), Replica("ag-1", "SECONDARY", ready: true));
        _agManager.RoleResolver = c => c.DataSource.StartsWith("ag-0", StringComparison.Ordinal) ? "PRIMARY" : "SECONDARY";

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.PlannedFailover, outcome);
        Assert.Single(_agManager.FailoverCalls);
        Assert.Equal("NodeMaintenance", ag.Status.LastFailover?.Reason);
        Assert.Null(ag.Status.Maintenance.FailoverTarget);
        Assert.Equal("ag-0", ag.Status.Maintenance.FailoverFrom);
    }

    [Theory]
    [InlineData("Plan")]
    [InlineData("Observe")]
    public async Task PlannedFailover_AgNotInApplyMode_ThePrimaryIsLeftAlone(string mode)
    {
        // In Plan mode, failover-to de-routed and demoted the primary, then the
        // promotion — and the rollback — were withheld: no primary for 12 minutes on a test cluster.
        var annotations = new Dictionary<string, string> { [AgFailoverOrchestrator.FailoverToAnnotation] = "ag-1" };
        var ag = CreateAg(annotations: annotations);
        ag.Spec.Automation = new MsSqlOperator.Entities.Common.AutomationSpec { Mode = mode };
        var health = Health("ag-0", Replica("ag-0", "PRIMARY", true), Replica("ag-1", "SECONDARY", ready: true));
        _agManager.RoleResolver = c => c.DataSource.StartsWith("ag-0", StringComparison.Ordinal) ? "PRIMARY" : "SECONDARY";

        for (var pass = 0; pass < 4; pass++)
            Assert.Equal(FailoverOutcome.NoAction, await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None));

        Assert.Empty(_agManager.DemoteCalls);
        Assert.Empty(_agManager.FailoverCalls);
        Assert.DoesNotContain(_agPodManager.RoleLabelCalls, c => c.Pod == "ag-0");
        Assert.DoesNotContain(_agPodManager.ReadabilityCalls, c => c.Pod == "ag-0");
        Assert.DoesNotContain("PrimaryDemoted", _eventPublisher.Reasons);
        // Withheld is not a failed attempt: the request stands until the mode allows it.
        Assert.DoesNotContain("FailoverAbandoned", _eventPublisher.Reasons);
        Assert.Equal(0, ag.Status!.PendingFailover!.Attempts);
        Assert.Equal("ag-1", ag.Metadata.Annotations![AgFailoverOrchestrator.FailoverToAnnotation]);
    }

    [Fact]
    public async Task PlannedFailover_DemotesOldPrimary_BeforeIssuingTheFailover()
    {
        // This is the rolling-update path too (failoverBeforePrimaryUpdate defaults to
        // true), so it used to double-primary the AG on every image change.
        var annotations = new Dictionary<string, string> { [AgFailoverOrchestrator.FailoverToAnnotation] = "1" };
        var ag = CreateAg(annotations: annotations);
        var health = Health("ag-0", Replica("ag-0", "PRIMARY", true), Replica("ag-1", "SECONDARY", ready: true));
        _agManager.RoleResolver = c => c.DataSource.StartsWith("ag-0", StringComparison.Ordinal) ? "PRIMARY" : "SECONDARY";

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.PlannedFailover, outcome);
        Assert.Single(_agManager.DemoteCalls);
        Assert.Single(_agManager.FailoverCalls);
        Assert.Contains(_eventPublisher.Calls, c => c.Reason == "PrimaryDemoted");
        // The failover command runs against the resolved replica's headless FQDN, not "1.…".
        Assert.Contains(_connFactory.Calls,
            c => c.Host == "ag-1.ag-headless.default.svc.cluster.local" && c.Port == 1433 && c.Password == "pw");
        Assert.Equal("ag-1", ag.Status!.PrimaryReplica);
    }

    // ── The target must hold the whole log once the primary is offline ──

    private AgFailoverOrchestrator WithHandoffCheck(MsSqlOperator.Core.Safety.SwitchMode mode) => new(
        NullLogger<AgFailoverOrchestrator>.Instance, _k8s, _connFactory,
        _agManager, _agPodManager, _fencer, _eventPublisher, _metrics, _time,
        options: new MsSqlOperator.Operator.Registration.OperatorOptions { PlannedFailoverLsnCheck = mode });

    /// <summary>Each replica answers for its own copy; the primary also sees the target SYNCHRONIZED.</summary>
    private void Lsns(decimal onPrimary, decimal onTarget) => _agManager.DatabaseStatesResolver = c =>
        c.DataSource.StartsWith("ag-0", StringComparison.Ordinal)
            ?
            [
                new("app", "ag-0", "PRIMARY", "SYNCHRONIZED", true, 0, 0, LastHardenedLsn: onPrimary),
                new("app", "ag-1", "SECONDARY", "SYNCHRONIZED", true, 0, 0, LastHardenedLsn: onTarget),
            ]
            : [new("app", "ag-1", "SECONDARY", "SYNCHRONIZED", true, 0, 0, LastHardenedLsn: onTarget)];

    private (SqlAvailabilityGroup Ag, AgHealthReport Health) PlannedToAg1()
    {
        var ag = CreateAg(annotations: new Dictionary<string, string> { [AgFailoverOrchestrator.FailoverToAnnotation] = "1" });
        var health = Health("ag-0", Replica("ag-0", "PRIMARY", true), Replica("ag-1", "SECONDARY", ready: true));
        _agManager.RoleResolver = c => c.DataSource.StartsWith("ag-0", StringComparison.Ordinal) ? "PRIMARY" : "SECONDARY";
        return (ag, health);
    }

    [Fact]
    public async Task PlannedFailover_SecondarySuspended_IsResumedOnceItReconnects()
    {
        // On turing, the secondary had not reconnected to the new primary when the resume was tried,
        // right after the promotion; the database controller resumed it 12 s later.
        var (ag, health) = PlannedToAg1();
        health = health with { ReachableReplicas = ["ag-0", "ag-1", "ag-2"] };
        _agManager.DatabaseStatesResolver = _ => _agManager.ResumeDataMovementCalls.Count == 0 ? [Ag2(suspended: true)] : [Ag2(suspended: false)];
        var asked = 0;
        _agManager.ConnectedToPrimaryResolver = c => !c.DataSource.StartsWith("ag-2", StringComparison.Ordinal) || ++asked > 1;

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.PlannedFailover, outcome);
        Assert.Single(_agManager.ResumeDataMovementCalls, d => d == "app");
        Assert.Contains("DataMovementResumedAfterFailover", _eventPublisher.Reasons);
    }

    private static AgDatabaseStateInfo Ag2(bool suspended) => suspended
        ? new("app", "ag-2", "SECONDARY", "NOT SYNCHRONIZING", false, 0, 0, IsSuspended: true)
        : new("app", "ag-2", "SECONDARY", "SYNCHRONIZED", true, 0, 0);

    [Fact]
    public async Task AfterALosslessPromotion_ASurvivorTheEngineSuspendsAgain_IsResumedAgain()
    {
        // The first RESUME opens the session with the new primary, and the engine suspends the database
        // itself right after: until the next pass of the database, 22 s, no commit went through.
        var (ag, health) = PlannedToAg1();
        health = health with { ReachableReplicas = ["ag-0", "ag-1", "ag-2"], RequiredSynchronizedSecondaries = 1 };
        _agManager.DatabaseStatesResolver = _ => [Ag2(suspended: _agManager.ResumeDataMovementCalls.Count < 2)];
        var delays = new List<double>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter == _metrics.Meter && instrument.Name == "mssqloperator.ag.failover.commit_delay") l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, value, _, _) => delays.Add(value));
        listener.Start();

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(["app", "app"], _agManager.ResumeDataMovementCalls);
        // The whole cycle once: the role, SUSPEND, RESUME; then RESUME alone.
        Assert.Single(_agManager.SuspendDataMovementCalls);
        Assert.Equal(1.0, Assert.Single(delays), precision: 3);
    }

    [Fact]
    public async Task AfterAPromotionWithDataLoss_NothingIsResumed()
    {
        // RESUME on a divergent secondary destroys the commits only it holds.
        var ag = CreateAg(annotations: new Dictionary<string, string> { [AgFailoverOrchestrator.ForceFailoverToAnnotation] = "ag-1" });
        var health = Health("ag-0", Replica("ag-0", "PRIMARY", true), Replica("ag-1", "SECONDARY", true), Replica("ag-2", "SECONDARY", true));
        _agManager.RoleResolver = c => c.DataSource.StartsWith("ag-0", StringComparison.Ordinal) ? "PRIMARY" : "SECONDARY";
        _agManager.DatabaseStates = [Ag2(suspended: true)];

        Assert.Equal(FailoverOutcome.ForcedFailover, await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None));

        Assert.Empty(_agManager.ResumeDataMovementCalls);
    }

    [Fact]
    public async Task AfterAPromotion_TheOldPrimaryAndTheOtherSecondariesRejoinTogether()
    {
        // One after the other, a refusal of the first (41104 right after OFFLINE) held back the others,
        // and with them the first commit of the new primary.
        var (ag, health) = PlannedToAg1();
        health = health with { ReachableReplicas = ["ag-0", "ag-1", "ag-2"] };
        var role = _agManager.Hold(nameof(FakeSqlAgManager.SetSecondaryRoleAsync));

        var failover = _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        await role.WaitForAsync(2);
        role.Open();

        Assert.Equal(FailoverOutcome.PlannedFailover, await failover);
        Assert.Contains(_agManager.SetSecondaryHosts, h => h.StartsWith("ag-0.", StringComparison.Ordinal));
        Assert.Contains(_agManager.SetSecondaryHosts, h => h.StartsWith("ag-2.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PlannedFailover_WritesArePaused_ForTwoLabelPatches()
    {
        // The labels moved in two patches each, read before being written: the listener had no target
        // until the second one.
        var (ag, health) = PlannedToAg1();

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal([["ag-0", "resolving", false, false, "none"], ["ag-1", "primary", false, false, "writer"]],
            _agPodManager.ArgsFor(nameof(FakeAgPodManager.SetRoutingAsync)));
        Assert.Equal(2, _agPodManager.Journal.RoundTrips);
    }

    [Fact]
    public async Task PlannedFailover_TargetHoldsTheWholeLog_IsPromoted_WithoutAWarning()
    {
        var (ag, health) = PlannedToAg1();
        Lsns(onPrimary: 4200, onTarget: 4200);

        var outcome = await WithHandoffCheck(MsSqlOperator.Core.Safety.SwitchMode.Enforce).ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.PlannedFailover, outcome);
        Assert.DoesNotContain("PlannedFailoverAborted", _eventPublisher.Reasons);
        Assert.DoesNotContain("PlannedFailoverLsnCheck", _eventPublisher.Reasons);
    }

    [Fact]
    public async Task PlannedFailover_TargetBehindAfterTheDemotion_Enforce_IsRolledBack()
    {
        // The target dropped out of SYNCHRONIZED just before the demotion and the primary went on
        // committing without it: promoting it would lose those commits.
        var (ag, health) = PlannedToAg1();
        Lsns(onPrimary: 4200, onTarget: 4100);

        var outcome = await WithHandoffCheck(MsSqlOperator.Core.Safety.SwitchMode.Enforce).ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.Failed, outcome);
        Assert.Contains("PlannedFailoverAborted", _eventPublisher.Reasons);
        Assert.Contains("FailoverRolledBack", _eventPublisher.Reasons);
        // The only promotion is the previous primary's, taken back.
        Assert.Single(_agManager.FailoverCalls);
        Assert.Contains(_agPodManager.ReadabilityCalls, c => c.Pod == "ag-0" && c.ListenerReady == "writer");
        Assert.NotEqual("ag-1", ag.Status!.PrimaryReplica);
    }

    [Fact]
    public async Task PlannedFailover_TargetBehindAfterTheDemotion_Shadow_GoesOn_AndSaysIt()
    {
        var (ag, health) = PlannedToAg1();
        Lsns(onPrimary: 4200, onTarget: 4100);

        var outcome = await WithHandoffCheck(MsSqlOperator.Core.Safety.SwitchMode.Shadow).ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.PlannedFailover, outcome);
        Assert.Contains(_eventPublisher.Calls, c => c.Reason == "PlannedFailoverLsnCheck" && c.Message.Contains("4100"));
        Assert.Equal("ag-1", ag.Status!.PrimaryReplica);
    }

    [Fact]
    public async Task PlannedFailover_Standard_NeverRaisesRequiredSync()
    {
        // A basic availability group refuses the setting; the LSN check is what proves the failover.
        var (ag, health) = PlannedToAg1();
        ag.Spec.Edition = "Standard";
        ag.Spec.Replicas.Count = 2;
        _agManager.RequiredSyncSecondaries = 0;
        Lsns(onPrimary: 4200, onTarget: 4200);

        var outcome = await WithHandoffCheck(MsSqlOperator.Core.Safety.SwitchMode.Enforce).ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.PlannedFailover, outcome);
        Assert.Empty(_agManager.SetRequiredSyncCalls);
    }

    [Fact]
    public async Task PlannedFailover_Enterprise_StillRaisesRequiredSyncToOne()
    {
        var (ag, health) = PlannedToAg1();
        _agManager.RequiredSyncSecondaries = 0;

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Contains(_agManager.SetRequiredSyncCalls, c => c.Count == 1);
    }

    [Fact]
    public async Task ForceFailoverAnnotation_PerformsForcedFailover_AndClearsAnnotations()
    {
        var annotations = new Dictionary<string, string> { [AgFailoverOrchestrator.ForceFailoverToAnnotation] = "ag-2" };
        var ag = CreateAg(annotations: annotations);
        var health = Health("ag-0", Replica("ag-0", "PRIMARY", true), Replica("ag-2", "SECONDARY", false));
        _agManager.RoleResolver = c => c.DataSource.StartsWith("ag-0", StringComparison.Ordinal) ? "PRIMARY" : "SECONDARY";

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.ForcedFailover, outcome);
        Assert.Single(_agManager.ForceFailoverCalls, a => a == "ag");
        Assert.DoesNotContain(AgFailoverOrchestrator.ForceFailoverToAnnotation, ag.Metadata.Annotations);
        // The annotations are consumed by a patch; the spec is never written back.
        Assert.Single(_k8s.PatchMetadataCalls);
        Assert.Empty(_k8s.Updated<SqlAvailabilityGroup>());
    }

    [Fact]
    public async Task PlannedFailoverAnnotation_UnknownTarget_IsRejected()
    {
        var annotations = new Dictionary<string, string> { [AgFailoverOrchestrator.FailoverToAnnotation] = "9" };
        var ag = CreateAg(annotations: annotations);
        var health = Health("ag-0", Replica("ag-0", "PRIMARY", true), Replica("ag-1", "SECONDARY", ready: true));

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.AwaitingManualIntervention, outcome);
        Assert.Empty(_agManager.FailoverCalls);
    }

    [Fact]
    public async Task PlannedFailover_TargetAlreadyPrimary_IsANoop()
    {
        // The planned annotation is no longer consumed before execution, so a replay
        // must not fire FORCE_FAILOVER against the current primary.
        var annotations = new Dictionary<string, string> { [AgFailoverOrchestrator.FailoverToAnnotation] = "ag-0" };
        var ag = CreateAg(annotations: annotations);
        var health = Health("ag-0", Replica("ag-0", "PRIMARY", true), Replica("ag-1", "SECONDARY", true));

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.NoAction, outcome);
        Assert.Empty(_agManager.FailoverCalls);
        Assert.Contains(_eventPublisher.Calls, c => c.Reason == "FailoverNoop");
        Assert.DoesNotContain(AgFailoverOrchestrator.FailoverToAnnotation, ag.Metadata.Annotations);
    }

    [Fact]
    public async Task PlannedFailover_TransientFailure_KeepsTheRequestAndRetries()
    {
        // A transient error used to make the failover request vanish (the annotation was
        // consumed up front) — the user's intent silently disappeared.
        var annotations = new Dictionary<string, string> { [AgFailoverOrchestrator.FailoverToAnnotation] = "ag-1" };
        var ag = CreateAg(annotations: annotations);
        var health = Health("ag-0", Replica("ag-0", "PRIMARY", true), Replica("ag-1", "SECONDARY", ready: true));
        _connFactory.ConnectionForHost = host => host.StartsWith("ag-1.", StringComparison.Ordinal)
            ? throw new InvalidOperationException("target briefly unreachable")
            : new Microsoft.Data.SqlClient.SqlConnection($"Server={host}");

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.Failed, outcome);
        Assert.Contains(AgFailoverOrchestrator.FailoverToAnnotation, ag.Metadata.Annotations);
        Assert.Equal(1, ag.Status!.PendingFailover!.Attempts);
    }

    [Fact]
    public async Task NoPrimary_ConfirmedSecondary_StaysSecondary_NotForcedToResolving()
    {
        var ag = CreateAg(allowDataLoss: false);
        var health = Health(null, Lost("ag-1"));

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.AwaitingManualIntervention, outcome);
        Assert.Contains(_agPodManager.RoleLabelCalls, c => c.Pod == "ag-1" && c.Role == "secondary");
        Assert.DoesNotContain(_agPodManager.RoleLabelCalls, c => c.Pod == "ag-1" && c.Role == "resolving");
    }

    [Fact]
    public async Task NoPrimary_ReplicaStillReportingPrimary_IsForcedToResolving()
    {
        var ag = CreateAg(allowDataLoss: false);
        var health = Health(null, Replica("ag-0", "PRIMARY", ready: false), Lost("ag-1"));

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Contains(_agPodManager.RoleLabelCalls, c => c.Pod == "ag-0" && c.Role == "resolving");
        Assert.Contains(_agPodManager.ReadabilityCalls, c => c.Pod == "ag-0" && !c.Readable && !c.ReadIntentReady && c.ListenerReady == "none");
    }

    [Fact]
    public async Task PlannedAnnotation_TargetNotReady_WithoutDataLoss_IsRejected()
    {
        var annotations = new Dictionary<string, string> { [AgFailoverOrchestrator.FailoverToAnnotation] = "ag-1" };
        var ag = CreateAg(annotations: annotations);
        var health = Health("ag-0", Replica("ag-0", "PRIMARY", true), Replica("ag-1", "SECONDARY", ready: false));

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.AwaitingManualIntervention, outcome);
        Assert.Empty(_agManager.FailoverCalls);
        Assert.DoesNotContain(AgFailoverOrchestrator.FailoverToAnnotation, ag.Metadata.Annotations);
    }

    [Fact]
    public async Task NoPrimary_BelowThreshold_DefersAction()
    {
        var ag = CreateAg(allowDataLoss: true);
        ag.Spec.Failover!.PrimaryUnreachableThreshold = 3;
        var health = Health(null, Lost("ag-1", ready: true));

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.NoAction, outcome);
        Assert.Equal(1, ag.Status!.PrimaryUnreachableCount);
        Assert.Empty(_agManager.FailoverCalls);
        Assert.Empty(_agPodManager.ReadabilityCalls);
    }

    [Fact]
    public async Task NoPrimary_ThresholdReachedButWindowNotElapsed_DefersAction()
    {
        // Three passes can elapse in seconds (each status write re-enqueues the AG), so
        // a pass counter alone let a brief operator↔primary blip force a promotion. The wall-clock
        // window must ALSO have elapsed.
        var ag = CreateAg(allowDataLoss: true);
        ag.Spec.Failover!.PrimaryUnreachableThreshold = 3;
        SynchronizedAtLoss(ag, 1, "ag-1");
        var health = Health(null, Lost("ag-1", ready: true));

        for (var i = 0; i < 3; i++)
        {
            var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
            Assert.Equal(FailoverOutcome.NoAction, outcome);
            _time.Advance(TimeSpan.FromSeconds(1)); // three back-to-back passes in 3 seconds
        }

        Assert.Equal(3, ag.Status!.PrimaryUnreachableCount);
        Assert.Empty(_agManager.FailoverCalls);
        Assert.Empty(_agManager.ForceFailoverCalls);

        // Once the window really has elapsed, the failover proceeds.
        _time.Advance(TimeSpan.FromSeconds(30));
        _agManager.RoleResolver = c => c.DataSource.StartsWith("ag-0", StringComparison.Ordinal) ? "PRIMARY" : "SECONDARY";
        var final = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        Assert.Equal(FailoverOutcome.PlannedFailover, final);
    }

    [Fact]
    public async Task HealthyPass_ResetsUnreachableCounterAndWindow()
    {
        var ag = CreateAg();
        ag.Status!.PrimaryUnreachableCount = 2;
        ag.Status.PrimaryUnreachableSince = _time.GetUtcNow().UtcDateTime;
        var health = Health("ag-0", Replica("ag-0", "PRIMARY", true));

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(0, ag.Status.PrimaryUnreachableCount);
        Assert.Null(ag.Status.PrimaryUnreachableSince);
    }

    [Fact]
    public async Task SplitBrain_RefusesAnyFailover_AndDrainsWriterPath()
    {
        var ag = CreateAg(allowDataLoss: true);
        var health = new AgHealthReport(false, null,
            [Replica("ag-0", "PRIMARY", true), Replica("ag-1", "PRIMARY", true)], [], [],
            ["ag-0", "ag-1"], [], DetectedPrimaries: ["ag-0", "ag-1"]);

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.AwaitingManualIntervention, outcome);
        Assert.Empty(_agManager.FailoverCalls);
        Assert.Empty(_agManager.ForceFailoverCalls);
    }

    [Fact]
    public async Task AutoForcedFailover_LagAboveMaxDataLoss_IsBlocked()
    {
        // An automatic promotion that accepts data loss must accept a BOUNDED amount.
        var ag = CreateAg(allowDataLoss: true);
        ag.Spec.Failover!.MaxDataLossKb = 1024;
        var replicas = new[] { Lost("ag-1") };
        var dbs = new List<AgDatabaseStateInfo>
        {
            new("app", "ag-1", "SECONDARY", "NOT SYNCHRONIZING", false, LogSendQueueSize: 50_000, RedoQueueSize: 0),
        };
        var health = new AgHealthReport(false, null, replicas.ToList(), dbs, [], ["ag-1"], []);

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.AwaitingManualIntervention, outcome);
        Assert.Empty(_agManager.ForceFailoverCalls);
        Assert.Contains(_eventPublisher.Calls, c => c.Reason == "AutoForceFailoverBlocked");
    }

    [Fact]
    public async Task AutoForcedFailover_DisarmedDuringRollingUpdate()
    {
        // Mixed-version windows are the worst moment to force-promote — an un-upgraded
        // replica cannot redo the log of an upgraded primary.
        var ag = CreateAg(allowDataLoss: true);
        ag.Status!.RollingUpdate = new AgRollingUpdateStatus { Phase = "UpdatingSecondary" };
        var health = Health(null, Lost("ag-1"));

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.AwaitingManualIntervention, outcome);
        Assert.Empty(_agManager.ForceFailoverCalls);
        Assert.Contains(_eventPublisher.Calls, c => c.Reason == "AutoForceFailoverBlocked");
    }

    [Fact]
    public async Task Failover_ToOlderMajorVersion_IsRejected()
    {
        // Promoting SQL Server 2019 while the databases were last primary on 2022 would
        // strand every write made since the upgrade — the older engine cannot redo the newer log.
        var annotations = new Dictionary<string, string> { [AgFailoverOrchestrator.FailoverToAnnotation] = "ag-1" };
        var ag = CreateAg(annotations: annotations);
        ag.Status!.PrimaryProductVersion = "16.0.4125.3"; // 2022
        var health = new AgHealthReport(true, "ag-0",
            [Replica("ag-0", "PRIMARY", true), Replica("ag-1", "SECONDARY", true)], [], [],
            ["ag-0", "ag-1"], [], null,
            new Dictionary<string, string> { ["ag-0"] = "16.0.4125.3", ["ag-1"] = "15.0.4223.1" }); // ag-1 is 2019

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.AwaitingManualIntervention, outcome);
        Assert.Empty(_agManager.FailoverCalls);
        Assert.Contains(_eventPublisher.Calls, c => c.Reason == "FailoverRejected" && c.Message.Contains("15.0"));
    }

    [Fact]
    public async Task NoPrimary_NoSurvivorAheadOnEveryDatabase_IsNotProvablyLossless()
    {
        // ag-1 is ahead on "app", ag-2 on "crm": whichever is promoted loses what the other holds.
        var ag = CreateAg(allowDataLoss: false);
        SynchronizedAtLoss(ag, 1, "ag-1", "ag-2");
        var health = new AgHealthReport(false, null, [Lost("ag-1"), Lost("ag-2")],
            [LocalDb("ag-1", 120, "app"), LocalDb("ag-1", 50, "crm"), LocalDb("ag-2", 100, "app"), LocalDb("ag-2", 80, "crm")],
            [], ["ag-1", "ag-2"], []);

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.AwaitingManualIntervention, outcome);
        Assert.Empty(_agManager.FailoverCalls);
    }

    [Fact]
    public async Task DeadPrimary_SurvivorDisconnectedFromIt_ForcedFailoverStillFires()
    {
        // With a DEAD primary the report is secondary-sourced, and the
        // survivor's own connected_state describes its session to the dead primary — DISCONNECTED by
        // definition of the scenario, with a degraded sync health. The old CONNECTED gate then
        // disqualified every candidate and automatic failover never fired in the one case it exists
        // for. Liveness is proven by the probe (ReachableReplicas), not by that DMV column.
        var ag = CreateAg(allowDataLoss: true);
        var health = Health(null, Replica("ag-1", "SECONDARY", ready: false, conn: "DISCONNECTED", sync: "NOT_HEALTHY"));
        OldPrimaryUnreachable();
        _fencer.Result = FakeReplicaFencer.Confirmed;

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.ForcedFailover, outcome);
        Assert.Single(_agManager.ForceFailoverCalls, a => a == "ag");
        Assert.Equal("ag-1", ag.Status!.PrimaryReplica);
        Assert.Single(_fencer.FenceCalls, p => p == "ag-0"); // the dead primary was still proven fenced
    }

    [Fact]
    public async Task ResurrectedOldPrimary_AfterRecordedFailover_IsDemotedNotDrained()
    {
        // Fencing proves isolation at promotion time only — the StatefulSet recreates
        // the pod, which boots PRIMARY again from its own AG metadata. When the two detected
        // primaries are exactly the From/To of the operator's own last failover, the stale side is a
        // matter of record: demote it instead of draining BOTH primaries into a write outage.
        var ag = CreateAg();
        ag.Status = new SqlAvailabilityGroupStatus
        {
            PrimaryReplica = "ag-1",
            LastFailover = new AgLastFailoverStatus { From = "ag-0", To = "ag-1", Reason = "AutoForceFailover", DataLoss = true },
        };
        var replicas = new[] { Replica("ag-0", "PRIMARY", true), Replica("ag-1", "PRIMARY", true) };
        var health = new AgHealthReport(false, null, replicas.ToList(), [], [],
            ["ag-0", "ag-1"], [], DetectedPrimaries: ["ag-0", "ag-1"]);
        _agManager.RoleResolver = _ => "PRIMARY"; // ag-0 still claims the role until demoted

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.ResurrectedPrimaryDemoted, outcome);
        Assert.Single(_agManager.DemoteCalls, a => a == "ag");
        Assert.Contains("ResurrectedPrimaryDemoted", _eventPublisher.Reasons);
        Assert.DoesNotContain("SplitBrainDetected", _eventPublisher.Reasons);
        // Only the resurrected side is de-routed; the legitimate primary keeps serving writes.
        Assert.Contains(_agPodManager.RoleLabelCalls, c => c is { Pod: "ag-0", Role: "resolving" });
        Assert.DoesNotContain(_agPodManager.RoleLabelCalls, c => c.Pod == "ag-1");
    }

    [Fact]
    public async Task ResurrectedOldPrimary_RecordedPrimaryClearedBySplitBrain_IsStillDemoted()
    {
        // A split-brain pass clears status.primaryReplica. Requiring it to equal
        // lastFailover.to made the first failed attempt the last one — the AG stayed drained for good.
        var ag = CreateAg();
        ag.Status = new SqlAvailabilityGroupStatus
        {
            PrimaryReplica = null,
            LastFailover = new AgLastFailoverStatus { From = "ag-0", To = "ag-1", Reason = "PlannedFailover" },
        };
        var replicas = new[] { Replica("ag-0", "PRIMARY", true), Replica("ag-1", "PRIMARY", true) };
        var health = new AgHealthReport(false, null, replicas.ToList(), [], [],
            ["ag-0", "ag-1"], [], DetectedPrimaries: ["ag-0", "ag-1"]);
        _agManager.RoleResolver = _ => "PRIMARY";

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.ResurrectedPrimaryDemoted, outcome);
        Assert.Contains("ResurrectedPrimaryDemoted", _eventPublisher.Reasons);
        // OFFLINE, then the secondary role: SET (ROLE = SECONDARY) alone fails with 41104 on an online primary.
        Assert.Single(_agManager.DemoteCalls);
        Assert.Single(_agManager.SetSecondaryHosts, h => h.StartsWith("ag-0.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PlannedFailover_ReachablePrimaryRefusesDemotion_IsAbortedNeverFenced()
    {
        // The demotion of a healthy, reachable primary failed (41104) and was taken for
        // unreachability: its pod was deleted in the middle of a planned failover.
        var annotations = new Dictionary<string, string> { [AgFailoverOrchestrator.FailoverToAnnotation] = "ag-1" };
        var ag = CreateAg(annotations: annotations);
        var health = Health("ag-0", Replica("ag-0", "PRIMARY", true), Replica("ag-1", "SECONDARY", ready: true));
        _agManager.RoleResolver = c => c.DataSource.StartsWith("ag-0", StringComparison.Ordinal) ? "PRIMARY" : "SECONDARY";
        _agManager.DemoteFails = c => c.DataSource.StartsWith("ag-0.", StringComparison.Ordinal);

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.Failed, outcome);
        Assert.Empty(_fencer.FenceCalls);
        Assert.Null(ag.Status!.Fencing);
        Assert.Empty(_agManager.PromotionHosts);
        Assert.Contains(_agPodManager.ReadabilityCalls, c => c.Pod == "ag-0" && c.ListenerReady == "writer");
    }

    [Fact]
    public async Task PlannedFailover_OldPrimaryTakesTheSecondaryRole_AfterThePromotion()
    {
        var annotations = new Dictionary<string, string> { [AgFailoverOrchestrator.FailoverToAnnotation] = "ag-1" };
        var ag = CreateAg(annotations: annotations);
        var health = Health("ag-0", Replica("ag-0", "PRIMARY", true), Replica("ag-1", "SECONDARY", ready: true));
        _agManager.RoleResolver = c => c.DataSource.StartsWith("ag-0", StringComparison.Ordinal) ? "PRIMARY" : "SECONDARY";

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.PlannedFailover, outcome);
        Assert.Single(_agManager.PromotionHosts, h => h.StartsWith("ag-1.", StringComparison.Ordinal));
        Assert.Single(_agManager.SetSecondaryHosts, h => h.StartsWith("ag-0.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PlannedFailover_BystanderSecondary_ReTakesTheSecondaryRole()
    {
        // A secondary that was neither the old primary nor the target stayed
        // SUSPEND_FROM_PARTNER on the new primary until it took the secondary role again.
        var annotations = new Dictionary<string, string> { [AgFailoverOrchestrator.FailoverToAnnotation] = "ag-1" };
        var ag = CreateAg(annotations: annotations);
        var health = Health("ag-0", Replica("ag-0", "PRIMARY", true), Replica("ag-1", "SECONDARY", ready: true),
            Replica("ag-2", "SECONDARY", ready: true));
        _agManager.RoleResolver = c => c.DataSource.StartsWith("ag-0", StringComparison.Ordinal) ? "PRIMARY" : "SECONDARY";

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.PlannedFailover, outcome);
        Assert.Contains(_agManager.SetSecondaryHosts, h => h.StartsWith("ag-2.", StringComparison.Ordinal));
        Assert.Contains(_agManager.SetSecondaryHosts, h => h.StartsWith("ag-0.", StringComparison.Ordinal));
        Assert.DoesNotContain(_agManager.SetSecondaryHosts, h => h.StartsWith("ag-1.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ResurrectedOldPrimary_SecondaryRoleRefusedRightAfterOffline_IsRetried()
    {
        // SET (ROLE = SECONDARY) issued right after OFFLINE failed with 41104; the same
        // statement seconds later succeeds. The replica stayed RESOLVING for good.
        var ag = CreateAg();
        ag.Status = new SqlAvailabilityGroupStatus
        {
            PrimaryReplica = "ag-1",
            LastFailover = new AgLastFailoverStatus { From = "ag-0", To = "ag-1", Reason = "AutoFailover" },
        };
        var replicas = new[] { Replica("ag-0", "PRIMARY", true), Replica("ag-1", "PRIMARY", true) };
        var health = new AgHealthReport(false, null, replicas.ToList(), [], [],
            ["ag-0", "ag-1"], [], DetectedPrimaries: ["ag-0", "ag-1"]);
        _agManager.RoleResolver = _ => "PRIMARY";
        _agManager.SetSecondaryFailures = 1;

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.ResurrectedPrimaryDemoted, outcome);
        Assert.Equal(2, _agManager.SetSecondaryHosts.Count(h => h.StartsWith("ag-0.", StringComparison.Ordinal)));
        Assert.Contains("ResurrectedPrimaryDemoted", _eventPublisher.Reasons);
    }

    [Fact]
    public async Task ResurrectedOldPrimary_OfflineButSecondaryRoleStillRefused_KeepsTheSurvivorWriting()
    {
        // The secondary role was still refused 8 s after OFFLINE, and the fallback
        // drained the writer path of the survivor too, for a replica that accepted no more writes.
        var ag = CreateAg();
        ag.Status = new SqlAvailabilityGroupStatus
        {
            PrimaryReplica = "ag-1",
            LastFailover = new AgLastFailoverStatus { From = "ag-0", To = "ag-1", Reason = "AutoFailover" },
        };
        var replicas = new[] { Replica("ag-0", "PRIMARY", true), Replica("ag-1", "PRIMARY", true) };
        var health = new AgHealthReport(false, null, replicas.ToList(), [], [],
            ["ag-0", "ag-1"], [], DetectedPrimaries: ["ag-0", "ag-1"]);
        _agManager.RoleResolver = _ => "PRIMARY";
        _agManager.SetSecondaryFailures = 5;

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.ResurrectedPrimaryDemoted, outcome);
        Assert.DoesNotContain("SplitBrainDetected", _eventPublisher.Reasons);
        Assert.DoesNotContain(_agPodManager.RoleLabelCalls, c => c.Pod == "ag-1");
        Assert.Contains("ResurrectedPrimaryDemoted", _eventPublisher.Reasons);
    }

    [Fact]
    public async Task ResurrectedOldPrimaryDemoted_PointsTheOtherSecondariesBackAtTheSurvivor()
    {
        // While ag-0 was back as PRIMARY, ag-2 synchronized from it; once ag-0 was
        // demoted, ag-2 stayed tied to it (SUSPEND_FROM_PARTNER) until SET (ROLE = SECONDARY).
        var ag = CreateAg();
        ag.Status = new SqlAvailabilityGroupStatus
        {
            PrimaryReplica = "ag-1",
            LastFailover = new AgLastFailoverStatus { From = "ag-0", To = "ag-1", Reason = "AutoFailover" },
        };
        var replicas = new[] { Replica("ag-0", "PRIMARY", true), Replica("ag-1", "PRIMARY", true), Replica("ag-2", "SECONDARY", true) };
        var health = new AgHealthReport(false, null, replicas.ToList(), [], [],
            ["ag-0", "ag-1", "ag-2"], [], DetectedPrimaries: ["ag-0", "ag-1"]);
        _agManager.RoleResolver = _ => "PRIMARY";

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.ResurrectedPrimaryDemoted, outcome);
        Assert.Contains(_agManager.SetSecondaryHosts, h => h.StartsWith("ag-2.", StringComparison.Ordinal));
        Assert.DoesNotContain(_agManager.SetSecondaryHosts, h => h.StartsWith("ag-1.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReplicaLeftResolving_RoleRefusedUntilItDials_RestartsItsEndpoint()
    {
        // Recreated with a new address, the replica's first connection to the primary
        // timed out and the engine waited two minutes to dial again, refusing the role all along.
        var ag = CreateAg();
        ag.Status = new SqlAvailabilityGroupStatus { PrimaryReplica = "ag-1" };
        var health = Health("ag-1", Replica("ag-1", "PRIMARY", true), Replica("ag-0", "SECONDARY", true));
        health = health with { ResolvingReplicaPods = ["ag-0"] };
        _agManager.SetSecondaryFailures = 4;

        // One attempt per pass, none waited for: the pass goes on to the rest of the AG.
        for (var pass = 1; pass <= 3; pass++)
        {
            await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
            Assert.Equal(pass, _agManager.SetSecondaryHosts.Count);
            Assert.Empty(_agManager.EndpointRestartHosts);
        }
        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Single(_agManager.EndpointRestartHosts, h => h.StartsWith("ag-0.", StringComparison.Ordinal));
        Assert.Contains("ResolvingReplicaReattached", _eventPublisher.Reasons);
    }

    [Fact]
    public async Task ReplicaLeftResolving_WhileAnotherIsPrimary_TakesTheSecondaryRole()
    {
        var ag = CreateAg();
        ag.Status = new SqlAvailabilityGroupStatus { PrimaryReplica = "ag-1" };
        var health = Health("ag-1", Replica("ag-1", "PRIMARY", true), Replica("ag-0", "SECONDARY", true));
        health = health with { ResolvingReplicaPods = ["ag-0"] };

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Single(_agManager.SetSecondaryHosts, h => h.StartsWith("ag-0.", StringComparison.Ordinal));
        Assert.Contains("ResolvingReplicaReattached", _eventPublisher.Reasons);
    }

    [Fact]
    public async Task SplitBrain_WithoutMatchingFailoverRecord_StaysDrainedAndManual()
    {
        // No recorded failover designates a survivor → the conservative drain must remain.
        var ag = CreateAg();
        var replicas = new[] { Replica("ag-0", "PRIMARY", true), Replica("ag-1", "PRIMARY", true) };
        var health = new AgHealthReport(false, null, replicas.ToList(), [], [],
            ["ag-0", "ag-1"], [], DetectedPrimaries: ["ag-0", "ag-1"]);

        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.AwaitingManualIntervention, outcome);
        Assert.Empty(_agManager.DemoteCalls);
        Assert.Contains("SplitBrainDetected", _eventPublisher.Reasons);
    }

    [Fact]
    public async Task PrimaryRestartInPlaceDuringRollingUpdate_SuspendsAutoFailover()
    {
        // With failoverBeforePrimaryUpdate=false the rolling update deletes the primary
        // pod on purpose. A crash recovery outlives the unreachable window, so the auto-failover used
        // to fence the pod that was merely booting and manufacture the resurrection split-brain.
        var ag = CreateAg();
        ag.Status!.RollingUpdate = new AgRollingUpdateStatus { Phase = "UpdatingPrimary", CurrentPod = "ag-0" };
        var health = Health(null, Lost("ag-1", ready: true));

        await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);
        ElapseUnreachableWindow();
        var outcome = await _sut.ReconcileFailoverAsync(ag, "pw", health, CancellationToken.None);

        Assert.Equal(FailoverOutcome.NoAction, outcome);
        Assert.Empty(_agManager.FailoverCalls);
        Assert.Empty(_agManager.ForceFailoverCalls);
        Assert.Empty(_fencer.FenceCalls);
        Assert.Contains("AutoFailoverSuspendedDuringPrimaryUpdate", _eventPublisher.Reasons);
    }
}
