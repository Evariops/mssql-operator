using System.Net;
using System.Text;
using System.Text.Json;
using k8s;
using k8s.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Operator.Client;
using MsSqlOperator.Services.Actuation;
using MsSqlOperator.Services.Breakout;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Services;

/// <summary>A StatefulSet recreates a pod under the same name: a deletion decided for the old one must
/// not reach the new one.</summary>
public class PodDeletionPreconditionTests
{
    private static V1Pod Pod(string? uid) => new()
    {
        Metadata = new V1ObjectMeta { Name = "mssql-0", NamespaceProperty = "db", Uid = uid },
        Spec = new V1PodSpec { NodeName = "node-1" },
    };

    // ── What the API server receives ─────────────────────────────

    private sealed class Api(HttpStatusCode answer) : DelegatingHandler
    {
        public readonly List<(string Uri, JsonElement Body)> Deletes = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Delete, request.Method);
            Deletes.Add((request.RequestUri!.ToString(), JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement));
            return new HttpResponseMessage(answer)
            {
                RequestMessage = request,
                Content = new StringContent("{\"kind\":\"Pod\",\"apiVersion\":\"v1\"}", Encoding.UTF8, "application/json"),
            };
        }
    }

    private static KubernetesClientAdapter Client(Api api)
        => new(new k8s.Kubernetes(new KubernetesClientConfiguration { Host = "http://localhost" }, api));

    [Fact]
    public async Task ForcedDeletion_SendsTheUid_WithTheGracePeriodInTheSameBody()
    {
        var api = new Api(HttpStatusCode.OK);

        await Client(api).ForceDeletePodAsync("mssql-0", "db", CancellationToken.None, "uid-1");

        var (uri, body) = Assert.Single(api.Deletes);
        Assert.EndsWith("/api/v1/namespaces/db/pods/mssql-0", uri);
        Assert.Equal("uid-1", body.GetProperty("preconditions").GetProperty("uid").GetString());
        Assert.Equal(0, body.GetProperty("gracePeriodSeconds").GetInt32());
        Assert.Equal("Background", body.GetProperty("propagationPolicy").GetString());
    }

    [Fact]
    public async Task GracefulDeletion_KeepsItsGracePeriod()
    {
        var api = new Api(HttpStatusCode.OK);

        await Client(api).DeletePodAsync("mssql-0", "db", 30, CancellationToken.None, "uid-1");

        var body = Assert.Single(api.Deletes).Body;
        Assert.Equal(30, body.GetProperty("gracePeriodSeconds").GetInt32());
        Assert.Equal("uid-1", body.GetProperty("preconditions").GetProperty("uid").GetString());
    }

    [Fact]
    public async Task OrdinaryDeletion_SendsTheUid_AndLeavesTheGracePeriodToThePod()
    {
        // The rolling update deletes this way.
        var api = new Api(HttpStatusCode.Conflict);

        await Client(api).DeleteAsync(Pod("uid-1"), CancellationToken.None);

        var body = Assert.Single(api.Deletes).Body;
        Assert.Equal("uid-1", body.GetProperty("preconditions").GetProperty("uid").GetString());
        Assert.False(body.TryGetProperty("gracePeriodSeconds", out _));
    }

    [Fact]
    public async Task ARefusedPrecondition_MeansThePodIsAlreadyGone()
    {
        await Client(new Api(HttpStatusCode.Conflict)).ForceDeletePodAsync("mssql-0", "db", CancellationToken.None, "uid-1");

        // Without a precondition, a conflict is an error like any other.
        await Assert.ThrowsAsync<k8s.Autorest.HttpOperationException>(
            () => Client(new Api(HttpStatusCode.Conflict)).ForceDeletePodAsync("mssql-0", "db", CancellationToken.None));
    }

    // ── Who sends it ─────────────────────────────────────────────

    private readonly FakeKubernetesClient _k8s = new();

    [Fact]
    public async Task EveryPodDeletionOfTheGateway_NamesTheUidItWasDecidedOn()
    {
        var ct = TestContext.Current.CancellationToken;

        await ActuationGateway.Default.ForceDeletePodAsync(Pod("uid-1"), _k8s, ct);
        await ActuationGateway.Default.DeletePodAsync(Pod("uid-2"), _k8s, 30, ct);
        await ActuationGateway.Default.ForceDeletePodAsync(Pod("uid-3"), Driver(new FakeTimeProvider()), ct);

        Assert.Equal(["uid-1", "uid-2", "uid-3"], _k8s.DeletePodUids);
    }

    private VolumeAttachmentFencingDriver Driver(TimeProvider clock)
        => new(NullLogger<VolumeAttachmentFencingDriver>.Instance, _k8s, clock);

    [Fact]
    public async Task ASuccessorUnderTheSameName_ProvesThePodIsGone()
    {
        _k8s.SetGet("mssql-0", "db", Pod("uid-2"));

        await Driver(TimeProvider.System).ForceDeletePodAsync(Pod("uid-1"), TestContext.Current.CancellationToken);

        Assert.Equal("uid-1", Assert.Single(_k8s.DeletePodUids));
        Assert.Single(_k8s.GetCalls);
    }
}
