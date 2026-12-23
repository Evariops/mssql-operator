using k8s.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Services.Kubernetes;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Services;

public class AgPodManagerTests
{
    private readonly FakeKubernetesClient _k8s = new();
    private readonly AgPodManager _sut;

    public AgPodManagerTests() => _sut = new AgPodManager(_k8s, NullLogger<AgPodManager>.Instance);

    [Fact]
    public async Task Routing_IsOnePatch_WithTheRoleAndTheListener()
    {
        // Set one after the other, the read-write listener had no endpoint between the two.
        await _sut.SetRoutingAsync("ag-1", "db", "ag", "primary", readable: false, readIntentReady: false, "writer", TestContext.Current.CancellationToken);

        var labels = Assert.Single(_k8s.PatchPodLabelsCalls).Labels;
        Assert.Equal("primary", labels["mssql-operator.evariops.com/ag-role"]);
        Assert.Equal("writer", labels["mssql-operator.evariops.com/listener-ready"]);
        Assert.Equal("false", labels[AgPodManager.ReadOnlyTargetLabel]);
        Assert.Equal(1, _k8s.Journal.RoundTrips);
    }

    [Fact]
    public async Task Routing_WritesTheSameLabelsAsTheTwoSeparateMethods()
    {
        _k8s.SetGet("ag-1", "db", new V1Pod { Metadata = new V1ObjectMeta { Name = "ag-1", NamespaceProperty = "db" } });
        await _sut.SetPodRoleLabelAsync("ag-1", "db", "ag", "secondary", TestContext.Current.CancellationToken);
        await _sut.SetReadabilityLabelsAsync("ag-1", "db", true, true, "reader", TestContext.Current.CancellationToken);
        var separate = _k8s.PatchPodLabelsCalls.SelectMany(c => c.Labels).OrderBy(l => l.Key).ToList();
        _k8s.PatchPodLabelsCalls.Clear();

        await _sut.SetRoutingAsync("ag-1", "db", "ag", "secondary", true, true, "reader", TestContext.Current.CancellationToken);

        Assert.Equal(separate, Assert.Single(_k8s.PatchPodLabelsCalls).Labels.OrderBy(l => l.Key));
    }
}
