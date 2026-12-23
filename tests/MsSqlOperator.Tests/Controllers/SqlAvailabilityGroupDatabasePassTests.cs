using k8s.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Controllers;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Operator.Abstractions;
using MsSqlOperator.Services.Health;
using MsSqlOperator.Services.SqlServer;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Controllers;

/// <summary>What a pass over a database of an AG costs, given what the health check of the AG just read.</summary>
public class SqlAvailabilityGroupDatabasePassTests
{
    private const string LogBackupKey = "agd-log-backup/db/ag/Orders";

    private readonly CallJournal _journal = new();
    private readonly FakeTimeProvider _clock = new();
    private readonly FakeKubernetesClient _k8s;
    private readonly FakeSqlConnectionFactory _connections;
    private readonly FakeSqlAgManager _agManager;
    private readonly FakeEventPublisher _events = new();
    private readonly FakeVolumeAutoGrower _volumes = new();
    private readonly FakeResourceCache _cache = new();
    private readonly AgStateStore _store;
    private readonly LongOperations _operations = new(shortWait: TimeSpan.FromMilliseconds(20));
    private readonly SqlAvailabilityGroupDatabaseController _sut;
    private readonly SqlAvailabilityGroup _ag;
    private readonly SqlAvailabilityGroupDatabase _entity;

    public SqlAvailabilityGroupDatabasePassTests()
    {
        _k8s = new() { Journal = _journal };
        _connections = new() { Journal = _journal };
        _agManager = new() { Journal = _journal, LocalReplicaRole = "SECONDARY", LogUsage = new LogUsageInfo(5, "NOTHING") };
        _store = new AgStateStore(_clock);
        _sut = new SqlAvailabilityGroupDatabaseController(NullLogger<SqlAvailabilityGroupDatabaseController>.Instance, _k8s, _connections,
            _agManager, _events, _clock, volumeAutoGrower: _volumes, stateStore: _store, longOperations: _operations, resourceCache: _cache);
        _ag = new SqlAvailabilityGroup
        {
            Metadata = new V1ObjectMeta { Name = "ag", NamespaceProperty = "db" },
            Spec = new SqlAvailabilityGroupSpec { SaPasswordSecretRef = new SecretReference { Name = "sa", Key = "password" } },
            Status = new SqlAvailabilityGroupStatus { Phase = "Running", PrimaryReplica = "ag-0" },
        };
        _entity = new SqlAvailabilityGroupDatabase
        {
            Metadata = new V1ObjectMeta { Name = "orders", NamespaceProperty = "db", Uid = "uid-orders", Generation = 1 },
            Spec = new SqlAvailabilityGroupDatabaseSpec { AvailabilityGroupRef = new ResourceReference { Name = "ag" }, DatabaseName = "Orders" },
            Status = new SqlAvailabilityGroupDatabaseStatus { Phase = "Synchronized" },
        };
        _k8s.SetGet("ag", "db", _ag);
        _k8s.SetGet("sa", "db", new V1Secret { Data = new Dictionary<string, byte[]> { ["password"] = "pw"u8.ToArray() } });
        _cache.Set(_ag);
        Observe(States());
    }

    private static List<AgDatabaseStateInfo> States(string secondary = "SYNCHRONIZED", string third = "SYNCHRONIZING", bool suspended = false) =>
    [
        new("Orders", "ag-0", "PRIMARY", "SYNCHRONIZED", true, 0, 0),
        new("Orders", "ag-1", "SECONDARY", secondary, true, 0, 0, IsSuspended: suspended),
        new("Orders", "ag-2", "SECONDARY", third, false, 0, 0),
    ];

    /// <summary>What the engine answers, and what the health check of the AG just read.</summary>
    private void Observe(List<AgDatabaseStateInfo> states, string? primary = "ag-0")
    {
        _agManager.DatabaseStates = states;
        var report = new AgHealthReport(true, primary, [], states, [], ["ag-0", "ag-1", "ag-2"], [],
            LogUsage: _agManager.LogUsage is { } usage ? new Dictionary<string, LogUsageInfo>(StringComparer.OrdinalIgnoreCase) { ["orders"] = usage } : null);
        _store.Update("db", "ag", AgStateStore.FromHealth("ag", report, _clock.GetUtcNow()), report);
    }

    private Task<ReconciliationResult<SqlAvailabilityGroupDatabase>> PassAsync()
    {
        _journal.Clear();
        return _sut.ReconcileAsync(_entity, TestContext.Current.CancellationToken);
    }

    private ConditionStatus? Condition(string type) => _entity.Status!.Conditions?.SingleOrDefault(c => c.Type == type);

    private int Connections => _journal.Names.Count(n => n.StartsWith("SqlConnectionFactory.", StringComparison.Ordinal));

    [Fact]
    public async Task ADatabaseWithNothingToDo_ReadsNeitherTheApiServerNorTheEngine()
    {
        // The first pass reads the engine: it alone knows the markers and the seedings.
        await PassAsync();
        Assert.Equal(1, Connections);

        var result = await PassAsync();

        Assert.Equal(["KubernetesClient.UpdateStatusAsync"], _journal.Names.Distinct());
        Assert.Equal("Synchronizing", _entity.Status!.Phase);
        Assert.Equal(TimeSpan.FromSeconds(15), result.RequeueAfter);
        Assert.Equal(["ag-0", "ag-1", "ag-2"], _entity.Status.ReplicaStates!.Select(r => r.Replica));
        Assert.Single(_k8s.StatusWrites);

        // It follows what the health check sees.
        Observe(States(third: "SYNCHRONIZED"));
        await PassAsync();
        Assert.Equal(0, Connections);
        Assert.Equal("Synchronized", _entity.Status.Phase);
        Assert.Equal("True", Condition("Ready")!.Status);
    }

    [Fact]
    public async Task WithoutAWatch_TheAgIsRead_TheEngineIsNot()
    {
        _cache.Clear();
        await PassAsync();

        await PassAsync();

        Assert.Equal(["KubernetesClient.GetAsync", "KubernetesClient.UpdateStatusAsync"], _journal.Names);
    }

    public static TheoryData<string> WhatAPassHasToLookAt =>
    [
        "stale report", "stalled", "suspended", "suspended by the spec", "re-seed requested", "approval given", "open divergence",
        "failover in progress", "log near its limit", "log near its backup", "log unknown", "new generation", "resume attempts", "blocked re-seed",
        "recent re-seed", "last read failed", "not in the AG",
    ];

    [Theory]
    [MemberData(nameof(WhatAPassHasToLookAt))]
    public async Task ADatabaseWithSomethingToDo_IsReadOnItsPrimary(string what)
    {
        await PassAsync();
        var status = _entity.Status!;
        var now = _clock.GetUtcNow().UtcDateTime;
        switch (what)
        {
            case "stale report": _clock.Advance(AgStateStore.FreshFor + TimeSpan.FromSeconds(1)); break;
            case "stalled": Observe(States(secondary: "NOT SYNCHRONIZING")); break;
            case "suspended": Observe(States(suspended: true)); break;
            case "suspended by the spec": _entity.Spec.DataMovement = new AgDatabaseDataMovementSpec { Suspended = true }; break;
            case "re-seed requested": _entity.Metadata.Annotations = new Dictionary<string, string> { [SqlAvailabilityGroupDatabaseController.ReseedReplicaAnnotation] = "ag-1" }; break;
            case "approval given": _entity.Metadata.Annotations = new Dictionary<string, string> { [SqlAvailabilityGroupDatabaseController.ApproveDataLossResumeAnnotation] = "true" }; break;
            case "open divergence": _ag.Status!.OpenDivergences = [new AgDivergenceStatus { Id = "d1", From = "ag-1", To = "ag-0", At = now }]; break;
            case "failover in progress": _ag.Status!.Fencing = new AgFencingStatus { Pod = "ag-1", Target = "ag-0" }; break;
            case "log near its limit": _agManager.LogUsage = new LogUsageInfo(85, "ACTIVE_TRANSACTION"); Observe(States()); break;
            case "log near its backup": _entity.Spec.LogBackup = new AgDatabaseLogBackupSpec { Mode = "Local", ThresholdPercent = 10 }; break;
            case "log unknown": _agManager.LogUsage = null; Observe(States()); break;
            case "new generation": _entity.Metadata.Generation = 2; break;
            case "resume attempts": status.ConsecutiveResumeAttempts = 1; break;
            case "blocked re-seed": ConditionOps.Set(status.Conditions!, "ReseedBlocked", "True", "ReseedBlocked", "no room"); break;
            case "recent re-seed": status.ReseededAt = new Dictionary<string, DateTime> { ["ag-1"] = now }; break;
            case "last read failed": ConditionOps.Set(status.Conditions!, "SyncStateUnknown", "Unknown", "PrimaryUnreachable", "retrying"); break;
            case "not in the AG": Observe([]); break;
        }

        await PassAsync();

        Assert.NotEqual(0, Connections);
    }

    [Fact]
    public async Task ADivergenceTheWatchDoesNotShowYet_IsReadBeforeAnyResume()
    {
        // The watch still shows the AG as it was before its data-loss failover: a RESUME would discard the
        // commits of its previous primary.
        await PassAsync();
        var fresh = new SqlAvailabilityGroup
        {
            Metadata = _ag.Metadata,
            Spec = _ag.Spec,
            Status = new SqlAvailabilityGroupStatus
            {
                Phase = "Degraded",
                PrimaryReplica = "ag-0",
                OpenDivergences = [new AgDivergenceStatus { Id = "d1", From = "ag-1", To = "ag-0", At = _clock.GetUtcNow().UtcDateTime }],
            },
        };
        _k8s.SetGet("ag", "db", fresh);
        Observe(States(secondary: "NOT SYNCHRONIZING", suspended: true));

        await PassAsync();

        Assert.Empty(_agManager.ResumeDataMovementCalls);
        Assert.Equal("True", Condition("ManualRejoinRequired")!.Status);
    }

    [Fact]
    public async Task WithoutAPrimary_NothingIsTried_TheStatusSaysSoInTheEnd()
    {
        await PassAsync();
        Observe(States(), primary: null);

        var result = await PassAsync();

        Assert.Equal(0, Connections);
        Assert.Equal(TimeSpan.FromSeconds(5), result.RequeueAfter);
        Assert.Equal("Unknown", Condition("SyncStateUnknown")!.Status);

        _clock.Advance(TimeSpan.FromMinutes(6));
        Observe(States(), primary: null);
        await PassAsync();
        Assert.Equal("True", Condition("SyncStateUnknown")!.Status);

        // The primary is back: its first pass reads it.
        Observe(States());
        await PassAsync();
        Assert.Equal(1, Connections);
        Assert.Equal("False", Condition("SyncStateUnknown")!.Status);
    }

    [Fact]
    public async Task ANewDatabase_DoesNotWaitForThePrimaryThatIsGone()
    {
        _entity.Status!.Phase = "Pending";
        Observe([], primary: null);

        await PassAsync();

        Assert.Equal(0, Connections);
        Assert.Equal("WaitingForAg", _entity.Status.Phase);
    }

    // ── The log backup out of the pass ──

    private void FillTheLog()
    {
        _entity.Spec.LogBackup = new AgDatabaseLogBackupSpec { Mode = "Local", ThresholdPercent = 50, RetentionHours = 24 };
        _agManager.LogUsage = new LogUsageInfo(85, "LOG_BACKUP");
        Observe(States());
    }

    private async Task BackupDoneAsync()
    {
        for (var i = 0; i < 500 && _operations.StateOf(LogBackupKey) is { Running: true }; i++)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.False(_operations.StateOf(LogBackupKey)!.Running);
    }

    [Fact]
    public async Task ALogBackupThatLasts_DoesNotHoldThePass_TheNextOneReportsIt()
    {
        FillTheLog();
        var gate = _agManager.Hold("BackupLogAsync");

        var result = await PassAsync();
        await gate.WaitForAsync(1);

        Assert.Equal(TimeSpan.FromSeconds(5), result.RequeueAfter);
        Assert.DoesNotContain("LogBackedUp", _events.Reasons);
        // Its backup runs: a log this full is not a human's call yet.
        Assert.Null(Condition("TransactionLogFull"));

        // The pass that follows it starts no second one.
        await PassAsync();
        Assert.Equal(1, gate.Waiting);

        gate.Open();
        await BackupDoneAsync();
        await PassAsync();
        Assert.Contains("LogBackedUp", _events.Reasons);
        Assert.NotNull(_entity.Status!.OperatorLogBackupAt);
        Assert.Single(_agManager.DeleteOldBackupsCalls);
        Assert.Null(_operations.StateOf(LogBackupKey));
    }

    [Fact]
    public async Task ALogBackupThatFails_GrowsTheBackupVolume_InThePassThatReadsIt()
    {
        FillTheLog();
        _agManager.BackupLogFails = true;
        _agManager.BackupLogException = new BackupWriteFailedException("no space left on device", new InvalidOperationException());
        var gate = _agManager.Hold("BackupLogAsync");
        await PassAsync();
        gate.Open();
        await BackupDoneAsync();

        await PassAsync();

        Assert.Contains("LogBackupFailed", _events.Reasons);
        Assert.Equal("True", Condition("TransactionLogFull")!.Status);
        Assert.Equal(1, _volumes.Count("GrowBackupVolumeAsync"));
        Assert.Null(_operations.StateOf(LogBackupKey));
    }

    [Fact]
    public async Task ALogBackup_DoesNotWaitBehindTheInitializationBackups()
    {
        var hours = new TaskCompletionSource<bool>();
        for (var i = 0; i < 4; i++)
            Assert.True(_operations.TryStart($"init-{i}", _ => hours.Task));
        FillTheLog();

        await PassAsync();
        for (var i = 0; i < 500 && _agManager.Count("BackupLogAsync") == 0; i++)
            await Task.Delay(10, TestContext.Current.CancellationToken);

        Assert.Equal(1, _agManager.Count("BackupLogAsync"));
        hours.SetResult(true);
    }
}
