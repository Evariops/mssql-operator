using System.Net;
using System.Text.Json.Nodes;
using k8s;
using k8s.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Operator.Abstractions;
using MsSqlOperator.Operator.Client;
using MsSqlOperator.Operator.Runtime;
using MsSqlOperator.Services.Metrics;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Operator;

/// <summary>What a pass reads from the API server, and what the watch answers instead.</summary>
public sealed class EntityRuntimeTests : IAsyncDisposable
{
    private const string Ags = "apis/mssql-operator.evariops.com/v1alpha1/sqlavailabilitygroups";
    private const string Ag = "apis/mssql-operator.evariops.com/v1alpha1/namespaces/db/sqlavailabilitygroups/ag";

    private sealed class Controller(IKubernetesClient client) : IEntityController<SqlAvailabilityGroup>
    {
        public readonly List<SqlAvailabilityGroup> Passes = [];
        public readonly List<SqlAvailabilityGroup> Deletions = [];
        public Func<SqlAvailabilityGroup, ReconciliationResult<SqlAvailabilityGroup>> Result = e => new() { Entity = e, RequeueAfter = TimeSpan.FromHours(1) };
        public bool WritesStatus;

        public int Count { get { lock (Passes) return Passes.Count; } }

        public async Task<ReconciliationResult<SqlAvailabilityGroup>> ReconcileAsync(SqlAvailabilityGroup entity, CancellationToken ct)
        {
            if (WritesStatus)
            {
                entity.Status.ObservedGeneration++;
                entity = await client.UpdateStatusAsync(entity, ct);
            }
            lock (Passes) Passes.Add(entity);
            return Result(entity);
        }

        public Task<ReconciliationResult<SqlAvailabilityGroup>> DeletedAsync(SqlAvailabilityGroup entity, CancellationToken ct)
        {
            lock (Passes) Deletions.Add(entity);
            return Task.FromResult(new ReconciliationResult<SqlAvailabilityGroup> { Entity = entity });
        }
    }

    private readonly FakeApiServer _api = new();
    private readonly FakeTimeProvider _time = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Controller _controller;
    private readonly EntityRuntime<SqlAvailabilityGroup> _runtime;
    private readonly ResourceCache _cache;
    private Task _running = Task.CompletedTask;

    public EntityRuntimeTests()
    {
        var raw = _api.Client;
        var client = new KubernetesClientAdapter(raw);
        _controller = new Controller(client);
        var services = new ServiceCollection()
            .AddSingleton<IKubernetesClient>(client)
            .AddSingleton<IEntityController<SqlAvailabilityGroup>>(_controller)
            .BuildServiceProvider();
        _runtime = new EntityRuntime<SqlAvailabilityGroup>(raw, services, NullLogger<EntityRuntime<SqlAvailabilityGroup>>.Instance,
            workerCount: 1, maxBackoff: TimeSpan.FromSeconds(10), time: _time);
        _cache = new ResourceCache([_runtime], new OwnedResourceWatcher([_runtime], raw, new OperatorMetrics(), NullLogger<OwnedResourceWatcher>.Instance, _time));
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _running;
        _runtime.Dispose();
        _stop.Dispose();
    }

    private static string Healthy(string name = "ag", string ns = "db") => FakeApiServer.Json(new SqlAvailabilityGroup
    {
        ApiVersion = "mssql-operator.evariops.com/v1alpha1",
        Kind = "SqlAvailabilityGroup",
        Metadata = new V1ObjectMeta
        {
            Name = name,
            NamespaceProperty = ns,
            Generation = 1,
            ManagedFields = [new V1ManagedFieldsEntry { Manager = "kubectl" }],
        },
        Status = new SqlAvailabilityGroupStatus { Phase = Phases.Running, PrimaryReplica = "ag-0" },
    });

    /// <summary>One AG, reconciled once: the first pass read the API server.</summary>
    private async Task StartAsync()
    {
        _api.Put(Ag, Healthy());
        _running = _runtime.RunAsync(_stop.Token);
        await Eventually.True(() => _controller.Count == 1 && _api.WatchCount(Ags) == 1);
        Assert.Equal(1, Gets);
    }

    private int Gets => _api.Count("GET", Ag);

    private async Task PassAsync()
    {
        var before = _controller.Count;
        _runtime.Enqueue("db/ag");
        await Eventually.True(() => _controller.Count == before + 1);
    }

    /// <summary>Waits until the watch delivered the stored version.</summary>
    private Task WatchedAsync() => Eventually.True(() =>
        _cache.TryGet<SqlAvailabilityGroup>("db", "ag", out var seen) && seen?.Metadata.ResourceVersion == _api.VersionOf(Ag));

    // ── Reads saved ──

    [Fact]
    public async Task SteadyPasses_StartFromTheWatch()
    {
        await StartAsync();

        for (var i = 0; i < 5; i++)
            await PassAsync();

        Assert.Equal(1, Gets);
        Assert.All(_controller.Passes, p => Assert.Equal("ag-0", p.Status.PrimaryReplica));
    }

    [Fact]
    public async Task APassAfterItsOwnStatusWrite_WaitsForTheWatchToShowIt()
    {
        _controller.WritesStatus = true;
        await StartAsync();
        await WatchedAsync();
        await PassAsync();
        Assert.Equal(1, Gets);

        // The watch lags behind: what it shows lacks the last status.
        _api.MuteWatches = true;
        await PassAsync();
        await PassAsync();

        Assert.True(Gets >= 2);
        Assert.Equal(_controller.Count, _controller.Passes[^1].Status.ObservedGeneration);
    }

    // ── Reads kept ──

    [Fact]
    public async Task APassReadsTheApiServer_OnceAMinute()
    {
        await StartAsync();

        _time.Advance(EntityRuntime<SqlAvailabilityGroup>.MaxFreshReadAge);
        await PassAsync();
        Assert.Equal(1, Gets);
        _time.Advance(TimeSpan.FromSeconds(1));
        await PassAsync();

        Assert.Equal(2, Gets);
    }

    [Fact]
    public async Task AnAnnotationSetByAHuman_IsReadFromTheApiServer()
    {
        await StartAsync();

        _api.Edit(Ag, ag => ag["metadata"]!["annotations"] = new JsonObject { ["mssql-operator.evariops.com/approve"] = "yes" });
        await Eventually.True(() => _controller.Count == 2);

        Assert.Equal(2, Gets);
        Assert.Equal("yes", _controller.Passes[1].Metadata.Annotations["mssql-operator.evariops.com/approve"]);
    }

    [Fact]
    public async Task APause_StopsTheNextPass()
    {
        await StartAsync();

        _api.Edit(Ag, ag => ag["metadata"]!["annotations"] = new JsonObject { [MsSqlOperator.Operator.OperatorLabels.PausedAnnotation] = "true" });
        await Eventually.True(() => _api.Requests.Any(r => r.Path == Ag + "/status")); // the ReconcilePaused condition
        await WatchedAsync();
        var gets = Gets;
        _time.Advance(EntityRuntime<SqlAvailabilityGroup>.MaxFreshReadAge + TimeSpan.FromSeconds(1));
        _runtime.Enqueue("db/ag");
        await Eventually.True(() => Gets > gets);

        // Lifted, the pause ends with the pass its removal asks for; none ran before.
        Assert.Equal(1, _controller.Count);
        _api.Edit(Ag, ag => ag["metadata"]!.AsObject().Remove("annotations"));
        await Eventually.True(() => _controller.Count == 2);
        Assert.Null(_controller.Passes[1].Metadata.Annotations);
    }

    [Fact]
    public async Task AnAgInAnIncident_IsReadFromTheApiServerByEveryPass()
    {
        await StartAsync();
        _api.Edit(Ag, ag => ag["status"]!["primaryUnreachableCount"] = 1);
        await WatchedAsync();

        await PassAsync();
        await PassAsync();

        Assert.Equal(3, Gets);
    }

    [Fact]
    public async Task AnUrgentPass_AndItsRetries_ReadTheApiServer()
    {
        await StartAsync();
        var results = new Queue<ReconciliationResult<SqlAvailabilityGroup>>();
        _controller.Result = e => results.TryDequeue(out var r) ? r : new() { Entity = e, RequeueAfter = TimeSpan.FromHours(1) };
        var steady = new SqlAvailabilityGroup();
        results.Enqueue(new() { Entity = steady, RequeueAfter = TimeSpan.FromSeconds(1), Urgent = true });
        results.Enqueue(new() { Entity = steady, IsSuccess = false });
        await PassAsync();
        Assert.Equal(1, Gets);

        _time.Advance(TimeSpan.FromSeconds(1)); // the urgent one, which fails
        await Eventually.True(() => _controller.Count == 3);
        await AdvanceUntilAsync(() => _controller.Count == 4); // its retry

        Assert.Equal(3, Gets);
    }

    [Fact]
    public async Task APassAfterAFailedOne_ReadsTheApiServer()
    {
        await StartAsync();
        _controller.Result = _ => throw new InvalidOperationException("boom");
        await PassAsync();
        _controller.Result = e => new() { Entity = e, RequeueAfter = TimeSpan.FromHours(1) };
        Assert.Equal(1, Gets);

        await AdvanceUntilAsync(() => _controller.Count == 3);

        Assert.Equal(2, Gets);
    }

    [Fact]
    public async Task ASilentWatch_IsNotTrusted()
    {
        await StartAsync();
        _time.Advance(TimeSpan.FromSeconds(301));

        await PassAsync();
        await PassAsync();

        Assert.Equal(3, Gets);
    }

    public static TheoryData<string, SqlAvailabilityGroupStatus?, bool> Statuses() => new()
    {
        { "healthy", Status(), false },
        { "rolling update over", Status(s => s.RollingUpdate = new AgRollingUpdateStatus { Phase = RollingUpdatePhases.Idle }), false },
        { "none yet", null, true },
        { "degraded", Status(s => s.Phase = Phases.Degraded), true },
        { "no primary", Status(s => s.PrimaryReplica = null), true },
        { "primary silent", Status(s => s.PrimaryUnreachableCount = 1), true },
        { "primary silent since", Status(s => s.PrimaryUnreachableSince = DateTime.UnixEpoch), true },
        { "fencing", Status(s => s.Fencing = new AgFencingStatus()), true },
        { "failover asked", Status(s => s.FailoverIntent = new AgLastFailoverStatus()), true },
        { "failover waiting", Status(s => s.PendingFailover = new AgPendingFailoverStatus()), true },
        { "maintenance", Status(s => s.Maintenance = new MaintenanceStatus()), true },
        { "rolling update", Status(s => s.RollingUpdate = new AgRollingUpdateStatus { Phase = RollingUpdatePhases.UpdatingSecondary }), true },
    };

    private static SqlAvailabilityGroupStatus Status(Action<SqlAvailabilityGroupStatus>? change = null)
    {
        var status = new SqlAvailabilityGroupStatus { Phase = Phases.Running, PrimaryReplica = "ag-0" };
        change?.Invoke(status);
        return status;
    }

    [Theory]
    [MemberData(nameof(Statuses), DisableDiscoveryEnumeration = true)]
    public void AnAgIsInAnIncident_UnlessItsStatusSaysAllIsWell(string status, SqlAvailabilityGroupStatus? value, bool incident)
        => Assert.True(((IIncidentAware)new SqlAvailabilityGroup { Status = value! }).InIncident == incident, status);

    // ── The object given to the controller is its own ──

    [Fact]
    public async Task WhatAControllerChanges_NeverReachesTheCache()
    {
        await StartAsync();
        _controller.Result = e =>
        {
            e.Status.PrimaryReplica = "changed";
            return new() { Entity = e, RequeueAfter = TimeSpan.FromHours(1) };
        };

        await PassAsync();
        await PassAsync();

        Assert.True(_cache.TryGet<SqlAvailabilityGroup>("db", "ag", out var seen));
        Assert.Equal("ag-0", seen!.Status.PrimaryReplica);
        Assert.Null(seen.Metadata.ManagedFields);
        Assert.Equal(1, Gets);
        Assert.DoesNotContain(seen, _controller.Passes);
    }

    // ── The cache ──

    [Fact]
    public async Task Cache_FollowsTheWatch()
    {
        Assert.Null(_cache.List<SqlAvailabilityGroup>());
        Assert.False(_cache.TryGet<SqlAvailabilityGroup>("db", "ag", out _));
        // No runtime of this process watches this kind.
        Assert.Null(_cache.List<SqlInstance>());

        await StartAsync();
        _api.Put(Ag.Replace("namespaces/db", "namespaces/other"), Healthy(ns: "other"));
        await Eventually.True(() => _cache.List<SqlAvailabilityGroup>()?.Count == 2);
        Assert.Equal("db", Assert.Single(_cache.List<SqlAvailabilityGroup>("db")!).Metadata.NamespaceProperty);
        Assert.True(_cache.TryGet<SqlAvailabilityGroup>("db", "missing", out var missing));
        Assert.Null(missing);

        _api.Delete(Ag);
        await Eventually.True(() => _cache.TryGet<SqlAvailabilityGroup>("db", "ag", out var gone) && gone is null);
        Assert.Single(_cache.List<SqlAvailabilityGroup>()!);

        await _stop.CancelAsync(); // the leadership is lost
        await _running;
        Assert.Null(_cache.List<SqlAvailabilityGroup>());
        Assert.False(_cache.TryGet<SqlAvailabilityGroup>("db", "ag", out _));
    }

    [Fact]
    public async Task Cache_ObjectDeletedWhileTheWatchWasDown_IsGoneAfterTheRelist_AndDeletedAsyncStillGetsIt()
    {
        await StartAsync();
        _api.MuteWatches = true;
        _api.Delete(Ag);
        _api.CompactedAt = 1000;
        _api.CloseWatches(Ags); // the resume is refused: 410, then a list

        await AdvanceUntilAsync(() => _cache.TryGet<SqlAvailabilityGroup>("db", "ag", out var gone) && gone is null);
        await Eventually.True(() => _controller.Deletions.Count == 1);

        Assert.Equal("ag-0", _controller.Deletions[0].Status.PrimaryReplica);
    }

    // ── Cadence ──

    [Theory]
    [InlineData(10, 3, 7)]
    [InlineData(10, 0, 10)]
    [InlineData(10, 9, 2.5)] // never a tight loop, however long the pass
    [InlineData(10, 60, 2.5)]
    public void AnInterval_CountsFromTheStartOfThePass(double interval, double elapsed, double wait)
        => Assert.Equal(TimeSpan.FromSeconds(wait),
            EntityRuntime<SqlAvailabilityGroup>.RemainingInterval(TimeSpan.FromSeconds(interval), TimeSpan.FromSeconds(elapsed)));

    [Fact]
    public async Task AtTheFirstList_AnAgInAnIncidentIsServedFirst()
    {
        for (var i = 0; i < 5; i++)
            _api.Put($"{Ag}{i}", Healthy($"ag{i}"));
        _api.Put(Ag + "9", Healthy("ag9").Replace("\"Running\"", "\"FailingOver\""));

        _running = _runtime.RunAsync(_stop.Token);
        await Eventually.True(() => _controller.Count == 6);

        Assert.Equal("ag9", _controller.Passes[0].Metadata.Name);
    }

    private Task AdvanceUntilAsync(Func<bool> condition) => Eventually.True(() =>
    {
        if (condition())
            return true;
        _time.Advance(TimeSpan.FromSeconds(1));
        return false;
    });
}
