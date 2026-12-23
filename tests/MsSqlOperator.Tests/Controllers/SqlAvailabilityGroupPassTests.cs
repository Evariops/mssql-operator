using k8s.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Controllers;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Operator.Abstractions;
using MsSqlOperator.Services.ConnectionFactory;
using MsSqlOperator.Services.Health;
using MsSqlOperator.Services.Kubernetes;
using MsSqlOperator.Services.SqlServer;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Controllers;

/// <summary>
/// What a pass over a running AG does, in which order, and what it costs: every fake writes in one
/// journal, and the clock is the test's.
/// </summary>
public class SqlAvailabilityGroupPassTests
{
    private static int _uids;

    private readonly CallJournal _journal = new();
    private readonly FakeTimeProvider _clock = new();
    private readonly FakeKubernetesClient _k8s;
    private readonly FakeSqlConnectionFactory _connections;
    private readonly FakeSqlAgManager _ag;
    private readonly FakeAgPodManager _pods;
    private readonly FakeAgHealthChecker _health;
    private readonly FakeAgFailoverOrchestrator _failover;
    private readonly FakeAgRollingUpdateOrchestrator _rollout;
    private readonly FakeVolumeAutoGrower _volumes;
    private readonly FakeEventPublisher _events = new();
    private readonly FakeSqlServerManager _server;
    private readonly FakeServiceMasterKeyManager _smk;
    private readonly FakeSaPasswordConverger _sa;
    private readonly EndpointHealth _endpoints;
    private readonly SqlAvailabilityGroupController _sut;
    private readonly SqlAvailabilityGroup _entity;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public SqlAvailabilityGroupPassTests()
    {
        _k8s = new() { Journal = _journal };
        _connections = new() { Journal = _journal };
        _ag = new() { Journal = _journal, RequiredSyncSecondaries = 1 };
        _pods = new() { Journal = _journal };
        _health = new() { Journal = _journal };
        _failover = new() { Journal = _journal };
        _rollout = new() { Journal = _journal };
        _volumes = new() { Journal = _journal };
        _server = new() { Journal = _journal };
        _smk = new() { Journal = _journal };
        _sa = new() { Journal = _journal };
        _endpoints = new EndpointHealth();
        _sut = new SqlAvailabilityGroupController(
            NullLogger<SqlAvailabilityGroupController>.Instance, _k8s,
            new FakeStatefulSetBuilder { Result = StatefulSet() }, new FakeServiceBuilder(),
            _events, new FakeCiliumNetworkPolicyBuilder(), new FakeMssqlConfBuilder(), new FakeMachineKeyManager(), _connections,
            _ag, _pods, _health, _failover, _rollout, _server, _smk, _sa, new FakeRolloutBudget(), _volumes,
            new MsSqlOperator.Operator.Registration.OperatorOptions(),
            new MsSqlOperator.Services.Metrics.OperatorMetrics(), _clock, endpointHealth: _endpoints, settledChecks: new SettledChecks(_clock));

        _entity = new SqlAvailabilityGroup
        {
            Metadata = new V1ObjectMeta { Name = "ag", NamespaceProperty = "db", Uid = $"uid-pass-{Interlocked.Increment(ref _uids)}", Generation = 1 },
            Spec = new SqlAvailabilityGroupSpec
            {
                AcceptEula = true,
                Edition = "Enterprise",
                Replicas = new AgReplicaTopologySpec { Count = 3, SynchronousCount = 2 },
                BackupPreference = "SecondaryOnly",
                SaPasswordSecretRef = new SecretReference { Name = "sa", Key = "password" },
                InstanceTemplate = new AgInstanceTemplateSpec { Version = "2022" },
                Listener = new AgListenerSpec { Port = 1433 },
            },
            Status = new SqlAvailabilityGroupStatus { Phase = "Running", PrimaryReplica = "ag-0" },
        };
        _k8s.SetGet("sa", "db", new V1Secret { Data = new Dictionary<string, byte[]> { ["password"] = "P@ss!"u8.ToArray() } });
        _k8s.SetGet("ag", "db", Owned(StatefulSet()));
        _pods.AgPods = [.. Enumerable.Range(0, 3).Select(i => Pod($"ag-{i}"))];
        _health.Report = Healthy();
    }

    private static V1StatefulSet StatefulSet() => new()
    {
        Metadata = new V1ObjectMeta { Name = "ag", NamespaceProperty = "db" },
        Spec = new V1StatefulSetSpec { Replicas = 3, PodManagementPolicy = "Parallel" },
    };

    private V1StatefulSet Owned(V1StatefulSet sts)
    {
        ChildOwnershipGuard.StampOwner(sts, _entity);
        return sts;
    }

    private static V1Pod Pod(string name) => new()
    {
        Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = "db", Uid = $"uid-{name}" },
        Spec = new V1PodSpec { NodeName = $"node-of-{name}" },
    };

    private static AgHealthReport Healthy() => new(
        IsHealthy: true, PrimaryReplica: "ag-0",
        ReplicaStates:
        [
            new("ag-0", "PRIMARY", "HEALTHY", "CONNECTED", "ONLINE", true, "ALL", "SYNCHRONOUS_COMMIT"),
            new("ag-1", "SECONDARY", "HEALTHY", "CONNECTED", "ONLINE", true, "ALL", "SYNCHRONOUS_COMMIT"),
            new("ag-2", "SECONDARY", "HEALTHY", "CONNECTED", "ONLINE", false, "ALL", "ASYNCHRONOUS_COMMIT"),
        ],
        DatabaseStates: [new("Orders", "ag-0", "PRIMARY", "SYNCHRONIZED", true, 0, 0)],
        Warnings: [], ReachableReplicas: ["ag-0", "ag-1", "ag-2"], ReplicasMissingMembership: [],
        RequiredSynchronizedSecondaries: 1, BackupPreference: "SECONDARY_ONLY");

    private static AgHealthReport WithoutPrimary() => new(false, null, [], [], [], ["ag-1", "ag-2"], []);

    private Task<ReconciliationResult<SqlAvailabilityGroup>> PassAsync()
    {
        _journal.Clear();
        return _sut.ReconcileAsync(_entity, Ct);
    }

    private IEnumerable<string> Reasons => _events.Reasons;

    private ConditionStatus? Condition(string type) => _entity.Status!.Conditions?.SingleOrDefault(c => c.Type == type);

    /// <summary>The first pass converges everything; the ones a minute after it do not.</summary>
    private async Task SettleAsync()
    {
        await PassAsync();
        await PassAsync();
    }

    [Fact]
    public async Task APassThatChangesNothing_OpensNoConnection_AndReadsNothingTwice()
    {
        await SettleAsync();

        await PassAsync();

        // The Secret and the StatefulSet, one list of the pods, and the health check.
        Assert.DoesNotContain(_journal.Names, n => n.StartsWith("SqlConnectionFactory.", StringComparison.Ordinal)
                                                   || n.StartsWith("SqlAgManager.", StringComparison.Ordinal));
        Assert.Equal(2, _k8s.Count("GetAsync"));
        Assert.Equal(1, _pods.Count("GetAgPodsAsync"));
        Assert.Equal(1, _health.Count("CheckHealthAsync"));
        Assert.Equal(0, _k8s.Count("EnsureAppliedAsync"));
        Assert.Equal(0, _k8s.Count("ListAsync"));
    }

    [Fact]
    public async Task TheFailoverIsDecided_BeforeTheChildrenAreApplied()
    {
        await PassAsync();

        var names = _journal.Names.ToList();
        var failover = names.IndexOf("AgFailoverOrchestrator.ReconcileFailoverAsync");
        Assert.True(names.IndexOf("SaPasswordConverger.ConvergeAsync") < names.IndexOf("AgHealthChecker.CheckHealthAsync"));
        Assert.True(names.IndexOf("AgHealthChecker.CheckHealthAsync") < failover);
        Assert.True(failover < names.IndexOf("AgPodManager.SetReplicaLabelsAsync"));
        Assert.True(names.LastIndexOf("AgPodManager.SetReplicaLabelsAsync") < names.IndexOf("KubernetesClient.EnsureAppliedAsync"));
    }

    [Fact]
    public async Task AFailedConvergence_IsReported_AndTriedAgainLaterAndLater()
    {
        // A webhook that no longer answers took its timeouts from every pass.
        var calls = 0;
        _k8s.SetApplyFailure<V1StatefulSet>(() => { calls++; return new TimeoutException("webhook"); });

        async Task<int> AttemptsAfterAsync(int seconds)
        {
            _clock.Advance(TimeSpan.FromSeconds(seconds));
            var before = calls;
            await PassAsync();
            Assert.Equal(1, _failover.Count("ReconcileFailoverAsync"));
            Assert.Equal("Degraded", _entity.Status!.Phase);
            Assert.Equal("InfrastructureNotConverged", Condition("Ready")!.Reason);
            Assert.Equal("False", Condition("InfrastructureReady")!.Status);
            return calls - before;
        }

        Assert.Equal(1, await AttemptsAfterAsync(0));
        Assert.Equal(0, await AttemptsAfterAsync(5));
        Assert.Equal(1, await AttemptsAfterAsync(5));
        Assert.Equal(0, await AttemptsAfterAsync(10));
        Assert.Equal(1, await AttemptsAfterAsync(10));
        Assert.Equal(1, await AttemptsAfterAsync(40));
        Assert.Equal(1, await AttemptsAfterAsync(60));

        // A corrected spec does not wait.
        _entity.Metadata.Generation = 2;
        Assert.Equal(1, await AttemptsAfterAsync(0));
        _k8s.SetApplyFailure<V1StatefulSet>(null);
        _clock.Advance(TimeSpan.FromSeconds(10));
        await PassAsync();
        Assert.Equal("Running", _entity.Status!.Phase);
        Assert.Equal("True", Condition("InfrastructureReady")!.Status);
    }

    [Fact]
    public async Task AnApplyThatNeverAnswers_HoldsThePassForItsBudget()
    {
        var gate = _k8s.Hold("EnsureAppliedAsync");
        var pass = PassAsync();
        await gate.WaitForAsync(1);
        Assert.Equal(1, _failover.Count("ReconcileFailoverAsync"));

        _clock.Advance(TimeSpan.FromSeconds(19));
        Assert.False(pass.IsCompleted);
        _clock.Advance(TimeSpan.FromSeconds(2));
        await pass.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Contains("InfrastructureApplyFailed", Reasons);
        Assert.Equal("Degraded", _entity.Status!.Phase);
        gate.Open();
    }

    [Fact]
    public async Task WithoutAPrimary_TheChildrenGetThreeSeconds_AndTheUpkeepWaits()
    {
        _health.Report = WithoutPrimary();
        _failover.OnReconcile = ag =>
        {
            ag.Status!.PrimaryUnreachableCount = 1;
            ag.Status.PrimaryUnreachableSince ??= _clock.GetUtcNow().UtcDateTime;
        };
        var gate = _k8s.Hold("EnsureAppliedAsync");
        var pass = PassAsync();
        await gate.WaitForAsync(1);
        _clock.Advance(TimeSpan.FromSeconds(4));
        await pass.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        gate.Open();

        // Nothing is said of the children: the budget was short.
        Assert.DoesNotContain("InfrastructureApplyFailed", Reasons);
        Assert.Null(Condition("InfrastructureReady"));
        Assert.Empty(_connections.Calls);
        Assert.DoesNotContain(_k8s.ListCalls, c => c.Type == nameof(SqlAvailabilityGroupDatabase));

        // A headless Service deleted meanwhile is still repaired.
        _clock.Advance(TimeSpan.FromSeconds(10));
        await PassAsync();
        Assert.NotEqual(0, _k8s.Count("EnsureAppliedAsync"));
        Assert.Empty(_connections.Calls);
    }

    [Fact]
    public async Task ADeletedStatefulSet_IsAppliedAgainOnTheNextPass()
    {
        await SettleAsync();
        _k8s.SetGet<V1StatefulSet>("ag", "db", null);

        await PassAsync();

        Assert.Contains(_journal.Calls, c => c.Name == "KubernetesClient.EnsureAppliedAsync" && c.Args[1] is V1StatefulSet);
    }

    [Fact]
    public async Task AStatefulSetThatCannotBeRead_DoesNotStopTheHealthCheck_NorTheFailover()
    {
        await SettleAsync();
        _k8s.SetGetFailure<V1StatefulSet>("ag", "db", new HttpRequestException("api server"));

        await PassAsync();

        Assert.Equal(1, _failover.Count("ReconcileFailoverAsync"));
        // Unreadable is not absent: nothing is applied blindly.
        Assert.Equal(0, _k8s.Count("EnsureAppliedAsync"));
    }

    [Fact]
    public async Task AStatefulSetOfAnotherResource_StopsThePass_BeforeAnythingIsProbedOrLabelled()
    {
        var foreign = StatefulSet();
        ChildOwnershipGuard.StampOwner(foreign, new SqlInstance
        {
            Metadata = new V1ObjectMeta { Name = "ag", NamespaceProperty = "db", Uid = "uid-instance" },
        });
        _k8s.SetGet("ag", "db", foreign);

        await PassAsync();

        Assert.Equal("ForeignChildResource", Condition("Ready")!.Reason);
        Assert.Equal(0, _health.Count("CheckHealthAsync"));
        Assert.Equal(0, _pods.Count("SetReplicaLabelsAsync"));
        Assert.Equal(0, _k8s.Count("EnsureAppliedAsync"));
    }

    [Fact]
    public async Task AnotherChildOfAnotherResource_StopsTheNextPasses_BeforeTheHealthCheck()
    {
        var conf = new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "ag-mssql-conf", NamespaceProperty = "db" } };
        ChildOwnershipGuard.StampOwner(conf, new SqlInstance
        {
            Metadata = new V1ObjectMeta { Name = "ag", NamespaceProperty = "db", Uid = "uid-instance" },
        });
        _k8s.SetGet("ag-mssql-conf", "db", conf);
        await PassAsync();
        Assert.Equal("ForeignChildResource", Condition("Ready")!.Reason);

        await PassAsync();
        Assert.Equal(0, _health.Count("CheckHealthAsync"));
        Assert.Equal("ForeignChildResource", Condition("Ready")!.Reason);

        // Once it is gone, the AG runs again.
        _k8s.SetGet<V1ConfigMap>("ag-mssql-conf", "db", null);
        await PassAsync();
        Assert.Equal("Running", _entity.Status!.Phase);
    }

    [Fact]
    public async Task TheUpkeep_VisitsEachReplicaOnce_AllAtTheSameTime()
    {
        _entity.Spec.InstanceTemplate!.Memory = new MemorySpec { Total = "8Gi", SystemReserve = "1Gi" };
        var gate = _connections.Hold("OpenAsync");
        var pass = PassAsync();
        await gate.WaitForAsync(3);
        gate.Open();
        await pass;

        Assert.Equal(3, _connections.Calls.Count);
        Assert.All(_connections.Calls, c => Assert.Equal(SqlProfile.Hadr, c.Profile));
        Assert.Equal(3, _ag.Count("EnsureEndpointKeyUsableAsync"));
        Assert.Equal(3, _k8s.CreateCalls.OfType<V1Secret>().Count(s => s.Metadata.Name.EndsWith("-smk-backup", StringComparison.Ordinal)));
        Assert.Equal(3, _server.Count("GetCurrentConfigAsync"));
        Assert.True(_entity.Status!.Memory!.Aligned);
    }

    [Fact]
    public async Task ABackupSeenUpToDate_IsNotReadAgainForAnHour_UnlessThePodOrTheKeyChanged()
    {
        async Task<int> BackupsReadAfterAsync(TimeSpan elapsed)
        {
            _clock.Advance(elapsed);
            await PassAsync();
            Assert.Equal("True", Condition("SmkBackupSucceeded")!.Status);
            return _k8s.GetCalls.TakeLast(_k8s.Count("GetAsync")).Count(c => c.Type == nameof(V1Secret) && c.Name.EndsWith("-smk-backup", StringComparison.Ordinal));
        }

        _smk.SmkModifyDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(3, await BackupsReadAfterAsync(TimeSpan.Zero));
        Assert.Equal(0, await BackupsReadAfterAsync(TimeSpan.FromMinutes(1)));

        _pods.AgPods[1].Metadata.Uid = "uid-recreated";
        Assert.Equal(1, await BackupsReadAfterAsync(TimeSpan.FromMinutes(1)));

        _smk.SmkModifyDate = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(3, await BackupsReadAfterAsync(TimeSpan.FromMinutes(1)));
        Assert.Equal(3, await BackupsReadAfterAsync(TimeSpan.FromMinutes(61)));
    }

    [Fact]
    public async Task AReplicaThatCannotBeVisited_DoesNotHideTheOthers()
    {
        _entity.Spec.InstanceTemplate!.Memory = new MemorySpec { Total = "8Gi", SystemReserve = "1Gi" };
        _connections.ConnectionForHost = host => host.StartsWith("ag-1.", StringComparison.Ordinal)
            ? throw new InvalidOperationException("login timeout") : new Microsoft.Data.SqlClient.SqlConnection($"Server={host}");

        await PassAsync();

        Assert.Equal(2, _server.Count("GetCurrentConfigAsync"));
        Assert.False(_entity.Status!.Memory!.Aligned);
        Assert.Contains("ag-1: login timeout", Condition("SmkBackupSucceeded")!.Message);
        Assert.Equal("Running", _entity.Status.Phase);
    }

    [Fact]
    public async Task ASettingThatChanged_IsReadAgainOnThePrimary_ThenSet()
    {
        await SettleAsync();
        _health.Report = Healthy() with { RequiredSynchronizedSecondaries = 0, BackupPreference = "PRIMARY" };
        _ag.RequiredSyncSecondaries = 0;

        await PassAsync();

        var sql = _journal.Names.Where(n => n.StartsWith("SqlAgManager.", StringComparison.Ordinal) || n.StartsWith("SqlConnectionFactory.", StringComparison.Ordinal));
        Assert.Equal(
        [
            "SqlConnectionFactory.OpenAsync",
            "SqlAgManager.GetRequiredSyncSecondariesAsync", "SqlAgManager.SetRequiredSyncSecondariesAsync",
            "SqlAgManager.GetBackupPreferenceAsync", "SqlAgManager.SetBackupPreferenceAsync",
        ], sql);
    }

    [Fact]
    public async Task ASettingAlreadyInPlaceWhenItIsReadAgain_IsLeftAlone()
    {
        await SettleAsync();
        _health.Report = Healthy() with { RequiredSynchronizedSecondaries = 0 };
        _ag.RequiredSyncSecondaries = 1;

        await PassAsync();

        Assert.Empty(_ag.SetRequiredSyncCalls);
    }

    [Fact]
    public async Task ARefusedRoutingList_DoesNotLeaveTheWritesHeld()
    {
        // The settings shared one try: the first refusal left REQUIRED_SYNC as it was.
        await SettleAsync();
        _entity.Spec.ReadOnlyRouting = new AgReadOnlyRoutingSpec { Enabled = true };
        _ag.ReadOnlyRoutingFails = true;
        var report = Healthy();
        _health.Report = report with
        {
            ReplicaStates = [report.ReplicaStates[0], report.ReplicaStates[1] with { ConnectionState = "DISCONNECTED", SynchronizationHealth = "NOT_HEALTHY" }, report.ReplicaStates[2]],
        };

        await PassAsync();

        Assert.Contains(_ag.SetRequiredSyncCalls, c => c.Count == 0);
    }

    [Fact]
    public async Task TheWriterLabel_IsWithdrawnElsewhere_BeforeThePrimaryGetsIt()
    {
        await SettleAsync();
        var gate = _pods.Hold("SetReplicaLabelsAsync");
        var pass = PassAsync();
        await gate.WaitForAsync(2);
        Assert.Equal(2, gate.Waiting);
        gate.Open();
        await pass;

        Assert.Equal("ag-0", _pods.ArgsFor("SetReplicaLabelsAsync").Last()[0]);
    }

    [Fact]
    public async Task APodLabelTheApiServerRefuses_DoesNotStopTheRestOfThePass()
    {
        await SettleAsync();
        _pods.LabelFailure = new HttpRequestException("api server");
        _health.Report = Healthy() with { RequiredSynchronizedSecondaries = 0 };
        _ag.RequiredSyncSecondaries = 0;

        var result = await PassAsync();

        Assert.Contains(_ag.SetRequiredSyncCalls, c => c.Count == 1);
        Assert.Contains("RoutingLabelsFailed", Reasons);
        Assert.Equal("Running", result.Entity!.Status!.Phase);
    }

    [Fact]
    public async Task TheComebackOfThePreviousPrimary_IsLookedForDuringTheHealthCheck_AndReadAgainOnceContained()
    {
        await SettleAsync();
        _entity.Status!.PrimaryReplica = "ag-1";
        _entity.Status.LastFailover = new AgLastFailoverStatus { From = "ag-0", To = "ag-1", Timestamp = _clock.GetUtcNow().UtcDateTime.AddSeconds(-10) };
        _k8s.SetGet("ag-0", "db", new V1Pod
        {
            Metadata = new V1ObjectMeta { Name = "ag-0", NamespaceProperty = "db", Uid = "uid-again" },
            Status = new V1PodStatus { PodIP = "10.0.0.5" },
        });
        _ag.RoleResolver = c => c.DataSource == "10.0.0.5" ? "PRIMARY" : "SECONDARY";
        var gate = _health.Hold("CheckHealthAsync");

        var pass = PassAsync();
        await gate.WaitForAsync(1);
        // The health check is still running.
        for (var i = 0; i < 100 && _ag.DemoteCalls.Count == 0; i++)
            await Task.Delay(20, Ct);
        Assert.Single(_ag.DemoteCalls);
        gate.Open();
        await pass;

        Assert.Equal(2, _health.Count("CheckHealthAsync"));
        Assert.True(_journal.Names.ToList().LastIndexOf("AgHealthChecker.CheckHealthAsync")
                    < _journal.Names.ToList().IndexOf("AgFailoverOrchestrator.ReconcileFailoverAsync"));
    }

    [Fact]
    public async Task AnEndpointThatAnswersAgain_LosesItsDeadPooledConnections()
    {
        await SettleAsync();
        _health.Report = Healthy() with { ReachableReplicas = ["ag-0", "ag-1"] };
        await PassAsync();
        Assert.Empty(_connections.PoolsCleared);

        _health.Report = Healthy();
        await PassAsync();
        await PassAsync();

        Assert.Equal(["ag-2.ag-headless.db.svc.cluster.local"], _connections.PoolsCleared);
    }

    [Fact]
    public async Task AFailoverAskedByTheRollout_RunsWithinASecond()
    {
        await SettleAsync();
        _rollout.OnReconcile = ag => ag.Status!.RollingUpdate = new AgRollingUpdateStatus { Phase = "FailingOver", FailoverTarget = "ag-1" };

        var result = await PassAsync();

        Assert.Equal(TimeSpan.FromSeconds(1), result.RequeueAfter);
        Assert.True(result.Urgent);
    }

    [Fact]
    public async Task AResolvingReplicaThatRefusedItsRole_IsAskedAgainSoon()
    {
        await SettleAsync();
        _failover.Reattaching = true;

        var result = await PassAsync();

        Assert.Equal(TimeSpan.FromSeconds(2), result.RequeueAfter);
        Assert.True(result.Urgent);
    }

    [Fact]
    public async Task WithoutAPrimary_TheNextPassComesWhenItCanDecide()
    {
        await SettleAsync();
        _entity.Spec.Failover = new AgFailoverSpec { HealthCheckIntervalSeconds = 10, PrimaryUnreachableThreshold = 3 };
        _health.Report = WithoutPrimary();
        _failover.OnReconcile = ag =>
        {
            ag.Status!.PrimaryUnreachableSince ??= _clock.GetUtcNow().UtcDateTime;
            ag.Status.PrimaryUnreachableCount++;
        };

        var result = await PassAsync();

        Assert.Equal(AgFailoverOrchestrator.NextPassWithoutPrimary(_entity.Spec.Failover, _entity.Status!, _clock.GetUtcNow().UtcDateTime), result.RequeueAfter);
        Assert.True(result.Urgent);
    }

    [Fact]
    public async Task ThePodsOfThePass_ServeTheRolloutTheLabelsAndTheReports()
    {
        await PassAsync();

        Assert.Equal(1, _pods.Count("GetAgPodsAsync"));
        var rollout = Assert.Single(_rollout.ArgsFor("ReconcileAsync"));
        Assert.Same(_pods.AgPods, rollout[4]);
        Assert.IsType<V1StatefulSet>(rollout[3]);
        Assert.DoesNotContain(_k8s.GetCalls, c => c.Type == nameof(V1Pod));
    }

    [Fact]
    public async Task ADeletedAg_IsForgottenEverywhere()
    {
        await SettleAsync();

        await _sut.DeletedAsync(_entity, Ct);
        await PassAsync();

        Assert.NotEqual(0, _k8s.Count("EnsureAppliedAsync"));
    }
}
