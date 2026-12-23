using System.Net;
using System.Text.Json.Nodes;
using k8s.Autorest;
using k8s.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Operator;
using MsSqlOperator.Operator.Client;
using MsSqlOperator.Operator.Runtime;
using MsSqlOperator.Services.Metrics;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Operator;

/// <summary>What the adapter sends to the API server, counted there.</summary>
public sealed class KubernetesClientAdapterTests : IAsyncDisposable
{
    private const string Ag = "apis/mssql-operator.evariops.com/v1alpha1/namespaces/db/sqlavailabilitygroups/ag";
    private const string Service = "api/v1/namespaces/db/services/ag-listener";

    private readonly FakeApiServer _api = new();
    private readonly FakeTimeProvider _time = new();
    private readonly CancellationTokenSource _stop = new();
    private Task _watching = Task.CompletedTask;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _watching;
        _stop.Dispose();
    }

    // ── EnsureAppliedAsync ──

    /// <summary>The adapter of a leader, whose watches of the children are open.</summary>
    private async Task<(KubernetesClientAdapter Client, ResourceCache Cache)> LeadAsync()
    {
        var children = new OwnedResourceWatcher([new FakeEntityRuntime("SqlAvailabilityGroup")], _api.Client, new OperatorMetrics(),
            NullLogger<OwnedResourceWatcher>.Instance, _time);
        var cache = new ResourceCache([], children);
        _watching = children.RunAsync(_stop.Token);
        await Eventually.True(() => cache.TryGetChild("Service", "db", "x", out _));
        return (new KubernetesClientAdapter(_api.Client, cache, _time), cache);
    }

    private static V1Service Listener(int port = 1433) => new()
    {
        Metadata = new V1ObjectMeta
        {
            Name = "ag-listener",
            NamespaceProperty = "db",
            Labels = new Dictionary<string, string> { [OperatorLabels.ManagedBy] = OperatorLabels.ManagedByValue },
        },
        Spec = new V1ServiceSpec { Selector = new Dictionary<string, string> { ["role"] = "primary" }, Ports = [new V1ServicePort { Port = port }] },
    };

    private Task WatchedAsync(ResourceCache cache) => Eventually.True(() =>
        cache.TryGetChild("Service", "db", "ag-listener", out var seen) && seen?.ResourceVersion == _api.VersionOf(Service));

    private int Applies => _api.Count("PATCH", Service);

    private async Task<(KubernetesClientAdapter Client, ResourceCache Cache)> AppliedOnceAsync()
    {
        var (client, cache) = await LeadAsync();
        await client.EnsureAppliedAsync(Listener(), Ct);
        await WatchedAsync(cache);
        await client.EnsureAppliedAsync(Listener(), Ct);
        Assert.Equal(1, Applies);
        return (client, cache);
    }

    [Fact]
    public async Task EnsureApplied_ANewDesiredState_IsApplied()
    {
        var (client, cache) = await AppliedOnceAsync();

        await client.EnsureAppliedAsync(Listener(port: 1434), Ct);
        await WatchedAsync(cache);
        await client.EnsureAppliedAsync(Listener(port: 1434), Ct);

        Assert.Equal(2, Applies);
    }

    [Fact]
    public async Task EnsureApplied_ASelectorChangedByHand_IsRepairedAtTheNextPass()
    {
        // A Service has no generation: only its resourceVersion tells.
        var (client, cache) = await AppliedOnceAsync();
        _api.Edit(Service, s => s["spec"]!["selector"]!["role"] = "secondary");
        await WatchedAsync(cache);

        await client.EnsureAppliedAsync(Listener(), Ct);

        Assert.Equal(2, Applies);
        Assert.Equal("primary", (await client.GetAsync<V1Service>("ag-listener", "db", Ct))!.Spec.Selector["role"]);
    }

    [Fact]
    public async Task EnsureApplied_AnAnnotationChangedByHand_IsRepairedAtTheNextPass()
    {
        var (client, cache) = await AppliedOnceAsync();
        _api.Edit(Service, s => s["metadata"]!["annotations"] = new JsonObject { ["a"] = "b" });
        await WatchedAsync(cache);

        await client.EnsureAppliedAsync(Listener(), Ct);

        Assert.Equal(2, Applies);
    }

    [Fact]
    public async Task EnsureApplied_ADeletedChild_IsCreatedAgain()
    {
        var (client, cache) = await AppliedOnceAsync();
        _api.Delete(Service);
        await Eventually.True(() => cache.TryGetChild("Service", "db", "ag-listener", out var seen) && seen is null);

        await client.EnsureAppliedAsync(Listener(), Ct);

        Assert.Equal(2, Applies);
    }

    [Fact]
    public async Task EnsureApplied_ASilentWatch_ProvesNothing()
    {
        var (client, _) = await AppliedOnceAsync();
        _time.Advance(TimeSpan.FromSeconds(301));

        await client.EnsureAppliedAsync(Listener(), Ct);

        Assert.Equal(2, Applies);
    }

    [Fact]
    public async Task EnsureApplied_AppliesInFull_Every10To15Minutes()
    {
        var (client, cache) = await AppliedOnceAsync();

        async Task AfterAsync(int minutes)
        {
            for (var i = 0; i < minutes; i++)
            {
                _time.Advance(TimeSpan.FromMinutes(1));
                // The bookmark of the API server, about one a minute.
                _api.Say("api/v1/services", new JsonObject { ["type"] = "BOOKMARK", ["object"] = new JsonObject { ["metadata"] = new JsonObject { ["resourceVersion"] = "9999" } } });
                await Task.Delay(20, Ct);
            }
            await Eventually.True(() => cache.TryGetChild("Service", "db", "ag-listener", out _));
            await client.EnsureAppliedAsync(Listener(), Ct);
        }

        await AfterAsync(9);
        Assert.Equal(1, Applies);
        await AfterAsync(6);
        Assert.Equal(2, Applies);
    }

    [Fact]
    public async Task EnsureApplied_WithoutACache_AppliesEveryTime()
    {
        var client = new KubernetesClientAdapter(_api.Client);

        await client.EnsureAppliedAsync(Listener(), Ct);
        await client.EnsureAppliedAsync(Listener(), Ct);

        Assert.Equal(2, Applies);
    }

    [Fact]
    public async Task EnsureApplied_AfterAFailedApply_AppliesAgain()
    {
        var (client, _) = await AppliedOnceAsync();
        _api.Intercept = r => r.Method == "PATCH" ? FakeApiServer.Status(HttpStatusCode.InternalServerError) : null;
        await Assert.ThrowsAsync<HttpOperationException>(() => client.EnsureAppliedAsync(Listener(port: 1434), Ct));
        _api.Intercept = null;

        // Back to the former desired state: the failed apply may have been stored.
        await client.EnsureAppliedAsync(Listener(), Ct);

        Assert.Equal(3, Applies);
    }

    [Fact]
    public async Task AnApply_GoesOverHttp2_AsTheOtherCalls()
    {
        await new KubernetesClientAdapter(_api.Client).ApplyAsync(Listener(), Ct);

        Assert.Equal(HttpVersion.Version20, Assert.Single(_api.Requests).Version);
    }

    // ── The children, as the watches keep them ──

    [Fact]
    public async Task Children_AreKnownByTheirMetadataOnly()
    {
        const string secret = "api/v1/namespaces/db/secrets/ag-key";
        var (_, cache) = await LeadAsync();
        _api.Put(secret, """
            {"metadata":{"name":"ag-key","namespace":"db","labels":{"mssql-operator.evariops.com/owner-kind":"SqlAvailabilityGroup"},
             "annotations":{"note":"1","kubectl.kubernetes.io/last-applied-configuration":"{\"data\":\"c2VjcmV0\"}"}},"data":{"key":"c2VjcmV0"}}
            """);
        _api.Put("api/v1/namespaces/db/persistentvolumeclaims/data-ag-0", """{"metadata":{"name":"data-ag-0","namespace":"db","deletionTimestamp":"2026-12-01T00:00:00Z"}}""");

        ChildMetadata? key = null, claim = null;
        await Eventually.True(() => cache.TryGetChild("Secret", "db", "ag-key", out key) && key is not null
                                    && cache.TryGetChild("PersistentVolumeClaim", "db", "data-ag-0", out claim) && claim is not null);

        Assert.Equal((_api.VersionOf(secret), "SqlAvailabilityGroup", false),
            (key!.ResourceVersion, key.Labels[OperatorLabels.OwnerKind], key.Deleting));
        Assert.Equal(["note"], key.Annotations.Keys);
        Assert.True(claim!.Deleting);
        Assert.All(_api.Requests.Where(r => !r.Path.EndsWith("/pods", StringComparison.Ordinal)), r => Assert.Contains("PartialObjectMetadata", r.Accept));
        // Pods are watched for their owner; their metadata is not enough to answer about them.
        Assert.False(cache.TryGetChild("Pod", "db", "ag-0", out _));
    }

    // ── Status writes ──

    private async Task<SqlAvailabilityGroup> StoredAgAsync(KubernetesClientAdapter client)
    {
        _api.Put(Ag, FakeApiServer.Json(new SqlAvailabilityGroup
        {
            ApiVersion = "mssql-operator.evariops.com/v1alpha1",
            Kind = "SqlAvailabilityGroup",
            Metadata = new V1ObjectMeta { Name = "ag", NamespaceProperty = "db", Generation = 1 },
        }));
        return (await client.GetAsync<SqlAvailabilityGroup>("ag", "db", Ct))!;
    }

    [Fact]
    public async Task UpdateStatus_ReturnsTheEntityAtItsNewVersion_AndSkipsAnUnchangedStatus()
    {
        var client = new KubernetesClientAdapter(_api.Client);
        var ag = await StoredAgAsync(client);
        ag.Status.Phase = Phases.Running;

        ag = await client.UpdateStatusAsync(ag, Ct);
        Assert.Equal(_api.VersionOf(Ag), ag.Metadata.ResourceVersion);
        ag = await client.UpdateStatusAsync(ag, Ct);
        Assert.Equal(1, _api.Count("PUT", Ag + "/status"));

        // A second write goes through from the entity the first one returned.
        ag.Status.Phase = Phases.Degraded;
        await client.UpdateStatusAsync(ag, Ct);
        Assert.Equal(Phases.Degraded, (await client.GetAsync<SqlAvailabilityGroup>("ag", "db", Ct))!.Status.Phase);
    }

    [Fact]
    public async Task UpdateStatus_OverAnAnnotationSetMeanwhile_ReturnsTheObjectWithIt()
    {
        var client = new KubernetesClientAdapter(_api.Client);
        var ag = await StoredAgAsync(client);
        ag.Status.Phase = Phases.Running;
        ag = await client.UpdateStatusAsync(ag, Ct);
        _api.Edit(Ag, a => a["metadata"]!["annotations"] = new JsonObject { ["approve"] = "yes" });

        ag.Status.Phase = Phases.Degraded;
        ag = await client.UpdateStatusAsync(ag, Ct);

        Assert.Equal(("yes", Phases.Degraded, _api.VersionOf(Ag)), (ag.Metadata.Annotations["approve"], ag.Status.Phase, ag.Metadata.ResourceVersion));
    }

    // ── Is an object of the watch as recent as what this process knows? ──

    private static SqlAvailabilityGroup Seen(string version) => new()
    {
        Metadata = new V1ObjectMeta { Name = "ag", NamespaceProperty = "db", ResourceVersion = version },
    };

    [Fact]
    public async Task IsUpToDate_FromTheVersionOfTheLastReadOrWrite()
    {
        var client = new KubernetesClientAdapter(_api.Client);
        Assert.False(client.IsUpToDate(Seen("99999"))); // nothing known yet

        var ag = await StoredAgAsync(client);
        var read = ag.Metadata.ResourceVersion;
        Assert.True(client.IsUpToDate(Seen(read)));

        ag.Status.Phase = Phases.Running;
        await client.UpdateStatusAsync(ag, Ct);
        Assert.False(client.IsUpToDate(Seen(read)));
        Assert.True(client.IsUpToDate(Seen(_api.VersionOf(Ag))));
        Assert.True(client.IsUpToDate(Seen("99999")));

        client.ForgetStatusHashes("db", "ag");
        Assert.False(client.IsUpToDate(Seen("99999")));
    }

    [Fact]
    public async Task IsUpToDate_NotAfterAWriteOfUnknownOutcome_UntilTheNextRead()
    {
        var client = new KubernetesClientAdapter(_api.Client);
        var ag = await StoredAgAsync(client);
        _api.Intercept = r => r.Method == "PUT" ? throw new HttpRequestException("connection reset") : null;
        ag.Status.Phase = Phases.Running;

        await Assert.ThrowsAsync<HttpRequestException>(() => client.UpdateStatusAsync(ag, Ct));
        Assert.False(client.IsUpToDate(Seen("99999")));

        await client.GetAsync<SqlAvailabilityGroup>("ag", "db", Ct);
        Assert.True(client.IsUpToDate(Seen(_api.VersionOf(Ag))));
    }

    // ── Lists ──

    [Fact]
    public async Task List_IsReadByPages()
    {
        for (var i = 0; i < 501; i++)
            _api.Put($"api/v1/namespaces/db/configmaps/c{i}", $$$"""{"metadata":{"name":"c{{{i}}}","namespace":"db"}}""");

        var items = await new KubernetesClientAdapter(_api.Client).ListAsync<V1ConfigMap>("db", ct: Ct);

        Assert.Equal(501, items.Select(i => i.Metadata.Name).Distinct().Count());
        Assert.Equal(2, _api.Requests.Count);
    }

    [Fact]
    public async Task List_WhoseSnapshotExpired_IsReadAgainInFull()
    {
        for (var i = 0; i < 501; i++)
            _api.Put($"api/v1/namespaces/db/configmaps/c{i}", $$$"""{"metadata":{"name":"c{{{i}}}","namespace":"db"}}""");
        _api.Intercept = r => r.Query.Contains("continue=", StringComparison.Ordinal) ? FakeApiServer.Status(HttpStatusCode.Gone) : null;

        var items = await new KubernetesClientAdapter(_api.Client).ListAsync<V1ConfigMap>("db", ct: Ct);

        Assert.Equal(501, items.Select(i => i.Metadata.Name).Distinct().Count());
    }
}
