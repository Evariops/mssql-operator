using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using k8s;
using k8s.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Operator.Registration;
using MsSqlOperator.Operator.ViewApi;
using MsSqlOperator.Operator.Webhooks;
using MsSqlOperator.Services.Actuation;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Operator;

/// <summary>
/// The view API as the kube-aggregator meets it: over TLS, with the HTTPS configuration of the operator,
/// a client certificate, the identity headers, and an API server that answers the reviews.
/// </summary>
public sealed class ViewApiHostTests : IAsyncLifetime
{
    private const string Path = "/apis/view.mssql-operator.evariops.com/v1alpha1";

    private readonly string _directory = Directory.CreateTempSubdirectory("view-api").FullName;
    private readonly FakeTimeProvider _time = new();
    private readonly ApiServer _api = new();
    private readonly Provider _provider = new();
    private readonly X509Certificate2 _ca = Authority("requestheader-ca");
    private readonly List<IDisposable> _disposables = [];
    private ServingCertificate _serving = null!;
    private string _fingerprint = ""; // of the only server certificate the clients accept
    private WebApplication _app = null!;

    public async ValueTask InitializeAsync()
    {
        _api.RequestHeaderCa = _ca.ExportCertificatePem();
        WriteServingCertificate("first");
        _serving = new ServingCertificate(_directory, _time);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.ConfigureHttpsDefaults(https =>
            {
                ServingCertificate.ConfigureHttps(https, _serving);
                https.ClientCertificateMode = ClientCertificateMode.AllowCertificate; // the chart sets it
            });
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps());
        });
        var client = new Kubernetes(new KubernetesClientConfiguration { Host = "http://api.invalid" }, _api);
        _disposables.Add(client);
        var frontProxy = new FrontProxyAuthenticator(client, NullLogger<FrontProxyAuthenticator>.Instance, _time);
        builder.Services.AddSingleton(new AggregatorAuthorizer(client, frontProxy, NullLogger<AggregatorAuthorizer>.Instance, _time));
        builder.Services.AddSingleton(new ViewQueryGate(_time));
        builder.Services.AddSingleton<IViewResourceProvider>(_provider);
        builder.Services.AddSingleton<PlanStore>();
        builder.Services.AddSingleton(_serving);
        _app = builder.Build();
        _app.MapViewApi();
        await _app.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var disposable in _disposables)
            disposable.Dispose();
        await _app.DisposeAsync();
        _serving.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task ClientWithoutACertificate_IsRefused_AndNothingIsAskedToTheApiServer()
    {
        using var response = await SendAsync(Client(null), "/things");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_api.Requests);
    }

    [Fact]
    public async Task UntrustedClient_CannotMakeTheOperatorConnectAnywhere()
    {
        // The address of the issuer is written in the certificate, by whoever made it.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var connected = 0;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                using var _ = await listener.AcceptTcpClientAsync();
                Interlocked.Increment(ref connected);
            }
        }, TestContext.Current.CancellationToken);
        using var issuer = Authority("somebody");
        using var stranger = Leaf(issuer, "front-proxy-client", issuerUrl: $"http://{listener.LocalEndpoint}/issuer.crt");

        using var response = await SendAsync(Client(stranger), "/things");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, connected);
        Assert.False(FrontProxyAuthenticator.ChainsToCa(stranger, [_ca]));
        Assert.Equal(0, connected);
    }

    [Fact]
    public async Task AllowedAccess_IsReviewedAgainAfterTenSeconds_NotForEachRequest()
    {
        var aggregator = FrontProxy();
        for (var i = 0; i < 5; i++)
            await OkAsync(aggregator, "/namespaces/ns/things");
        Assert.Single(_api.Reviews);

        _api.Allows = _ => false; // the right is withdrawn
        _time.Advance(AggregatorAuthorizer.AllowedTtl);
        using var refused = await SendAsync(aggregator, "/namespaces/ns/things");

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }

    [Fact]
    public async Task EveryPartOfAnAccess_HasItsOwnReview()
    {
        var aggregator = FrontProxy();
        await OkAsync(aggregator, "/namespaces/ns/things");

        await OkAsync(aggregator, "/namespaces/other/things");
        await OkAsync(aggregator, "/things");
        await OkAsync(aggregator, "/namespaces/ns/things/a");
        await OkAsync(aggregator, "/namespaces/ns/things/b");
        await OkAsync(aggregator, "/namespaces/ns/things", "bob");
        await OkAsync(aggregator, "/namespaces/ns/things", "alice", ("X-Remote-Group", "dba"));
        await OkAsync(aggregator, "/namespaces/ns/things", "alice", ("X-Remote-Group", "ops"));
        await OkAsync(aggregator, "/namespaces/ns/things", "alice", ("X-Remote-Extra-Scopes", "read"));
        await OkAsync(aggregator, "/namespaces/ns/things", "alice", ("X-Remote-Extra-Scopes", "write"));
        Assert.Equal(10, _api.Reviews.Count);

        await OkAsync(aggregator, "/namespaces/ns/things", "alice", ("X-Remote-Group", "ops"));
        Assert.Equal(10, _api.Reviews.Count);
        Assert.Equal(1 + 1 + 1, _provider.Reads); // ns, other, all: one read for all the users
    }

    [Fact]
    public async Task Refusal_IsNeverRemembered_NorServedFromTheListingOfAnother()
    {
        _api.Allows = spec => spec.User == "alice";
        var aggregator = FrontProxy();
        await OkAsync(aggregator, "/namespaces/ns/things");

        using var refused = await SendAsync(aggregator, "/namespaces/ns/things", "bob");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        _api.Allows = _ => true;
        await OkAsync(aggregator, "/namespaces/ns/things", "bob");
    }

    [Fact]
    public async Task Review_CarriesTheWholeIdentityOfTheUser()
    {
        // An authorization webhook may decide on the extra attributes: they were dropped.
        await OkAsync(FrontProxy(), "/namespaces/ns/things/a", "alice", ("X-Remote-Group", "dba"),
            ("X-Remote-Extra-Scopes.example.com%2Fteam", "sql"));

        var spec = Assert.Single(_api.Reviews).Spec;
        Assert.Equal("alice", spec.User);
        Assert.Equal(["dba"], spec.Groups);
        Assert.Equal(["sql"], spec.Extra["scopes.example.com/team"]);
        Assert.Equal(("get", "ns", "things", "a"),
            (spec.ResourceAttributes.Verb, spec.ResourceAttributes.NamespaceProperty, spec.ResourceAttributes.Resource, spec.ResourceAttributes.Name));
    }

    [Fact]
    public async Task RotatedFrontProxyCa_EndsTheTrustOfAnOpenConnection()
    {
        var aggregator = FrontProxy();
        await OkAsync(aggregator, "/things");

        using var next = Authority("requestheader-ca-2");
        _api.RequestHeaderCa = next.ExportCertificatePem();
        _time.Advance(TimeSpan.FromMinutes(11)); // the ConfigMap is read again
        using var response = await SendAsync(aggregator, "/things");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task IncompleteListing_IsSaid()
    {
        _provider.Listing = new([Provider.Thing("a")], [.. Enumerable.Range(0, 7).Select(i => $"SqlInstance ns/sql{i}")]);
        var aggregator = FrontProxy();

        using var list = await SendAsync(aggregator, "/namespaces/ns/things");
        using var get = await SendAsync(aggregator, "/namespaces/ns/things/a");

        var warning = Assert.Single(list.Headers.GetValues("Warning"));
        Assert.Contains("SqlInstance ns/sql0", warning);
        Assert.Contains("and 2 more", warning);
        // RBAC may limit a get to one name: it does not learn the others.
        Assert.DoesNotContain("ns/sql", Assert.Single(get.Headers.GetValues("Warning")));
    }

    [Fact]
    public async Task Listing_IsPagedAndPrinted()
    {
        var aggregator = FrontProxy();

        using var page = JsonDocument.Parse(await OkAsync(aggregator, "/namespaces/ns/things?limit=2"));
        Assert.Equal("ThingList", page.RootElement.GetProperty("kind").GetString());
        Assert.Equal(2, page.RootElement.GetProperty("items").GetArrayLength());
        var next = page.RootElement.GetProperty("metadata").GetProperty("continue").GetString();
        using var rest = JsonDocument.Parse(await OkAsync(aggregator, $"/namespaces/ns/things?limit=2&continue={next}"));
        Assert.Equal("c", rest.RootElement.GetProperty("items")[0].GetProperty("metadata").GetProperty("name").GetString());

        using var table = JsonDocument.Parse(await OkAsync(aggregator, "/namespaces/ns/things", "alice",
            ("Accept", "application/json;as=Table;v=v1;g=meta.k8s.io")));
        Assert.Equal("Table", table.RootElement.GetProperty("kind").GetString());
        Assert.Equal(["a", "b", "c"], table.RootElement.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("cells")[0].GetString()));
    }

    [Fact]
    public async Task Discovery_NamesTheResources()
    {
        using var response = await SendAsync(FrontProxy(), "");
        Assert.Equal("application/json", response.Content.Headers.ContentType!.ToString());
        using var resources = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        Assert.Equal("things", resources.RootElement.GetProperty("resources")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task RenewedServingCertificate_IsPresentedToTheNextConnection()
    {
        await OkAsync(FrontProxy(), "/things");
        await OkAsync(FrontProxy(), "/things"); // another connection: its client certificate is asked too

        WriteServingCertificate("second"); // the clients accept only this one from here
        _serving.Recheck();

        await OkAsync(FrontProxy(), "/things");
    }

    [Fact]
    public async Task Follower_ReadsThePlansOfTheLeader_WithTheServingCertificateOfTheMoment()
    {
        var options = new OperatorOptions { Namespace = "operator", Identity = "op-a" };
        var k8s = new FakeKubernetesClient();
        k8s.SetGet(options.LeaseName, "operator", new V1Lease { Spec = new V1LeaseSpec { HolderIdentity = "op-b" } });
        k8s.SetGet("op-b", "operator", new V1Pod { Status = new V1PodStatus { PodIP = "127.0.0.1" } });
        _app.Services.GetRequiredService<PlanStore>().Record(PlanStore.Key("SqlUser", "ns", "app"),
            new PlannedAction("id", "Drop", "Disruptive", "app", "drop app", "Withheld", "Plan mode", false, DateTimeOffset.UnixEpoch));
        var follower = new OperatorPlansProvider(new PlanStore(),
            new LeaderPlans(k8s, options, () => _serving.Current, new Uri(_app.Urls.Single()).Port));

        Assert.Single((await follower.ListAsync("ns", TestContext.Current.CancellationToken)).Items);

        WriteServingCertificate("second");
        _serving.Recheck();
        Assert.Single((await follower.ListAsync("ns", TestContext.Current.CancellationToken)).Items);
    }

    // ── helpers ──────────────────────────────────────────────

    private static async Task<string> OkAsync(HttpClient http, string path, string user = "alice", params (string Name, string Value)[] headers)
    {
        using var response = await SendAsync(http, path, user, headers);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    private HttpClient FrontProxy() => Client(Leaf(_ca, "front-proxy-client"));

    private HttpClient Client(X509Certificate2? certificate)
    {
        var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, remote, _, _) =>
                    remote?.GetCertHashString(HashAlgorithmName.SHA256) == _fingerprint,
            },
        };
        if (certificate is not null) // offline: the client would look for its own issuer too
            handler.SslOptions.ClientCertificateContext = SslStreamCertificateContext.Create(certificate, additionalCertificates: null, offline: true);
        var http = new HttpClient(handler) { BaseAddress = new Uri(_app.Urls.Single()) };
        _disposables.Add(http);
        return http;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient http, string path, string user = "alice",
        params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Path + path);
        request.Headers.Add("X-Remote-User", user);
        foreach (var (name, value) in headers)
            request.Headers.TryAddWithoutValidation(name, value);
        return await http.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private void WriteServingCertificate(string subject)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cert = new CertificateRequest($"CN={subject}", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        _fingerprint = cert.GetCertHashString(HashAlgorithmName.SHA256);
        File.WriteAllText(System.IO.Path.Combine(_directory, "tls.crt"), cert.ExportCertificatePem());
        File.WriteAllText(System.IO.Path.Combine(_directory, "tls.key"), key.ExportPkcs8PrivateKeyPem());
    }

    private static X509Certificate2 Authority(string subject)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={subject}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10));
    }

    private static X509Certificate2 Leaf(X509Certificate2 ca, string subject, string? issuerUrl = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={subject}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], false));
        if (issuerUrl is not null)
            request.CertificateExtensions.Add(new X509AuthorityInformationAccessExtension(ocspUris: null, caIssuersUris: [issuerUrl]));
        using var leaf = request.Create(ca, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(9), RandomNumberGenerator.GetBytes(8));
        using var withKey = leaf.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
    }

    /// <summary>The two calls of the view API to the API server.</summary>
    private sealed class ApiServer : DelegatingHandler
    {
        public readonly ConcurrentQueue<string> Requests = new();
        public readonly ConcurrentQueue<V1SubjectAccessReview> Reviews = new();
        public string RequestHeaderCa { get; set; } = "";
        public Func<V1SubjectAccessReviewSpec, bool> Allows { get; set; } = _ => true;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Enqueue(request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Get)
                return Json(request, new V1ConfigMap { Data = new Dictionary<string, string> { ["requestheader-client-ca-file"] = RequestHeaderCa } });
            var review = KubernetesJson.Deserialize<V1SubjectAccessReview>(await request.Content!.ReadAsStringAsync(ct));
            Reviews.Enqueue(review);
            review.Status = new V1SubjectAccessReviewStatus { Allowed = Allows(review.Spec) };
            return Json(request, review);
        }

        private static HttpResponseMessage Json(HttpRequestMessage request, object value)
            => new(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent(KubernetesJson.Serialize(value), Encoding.UTF8, "application/json") };
    }

    private sealed class Provider : IViewResourceProvider
    {
        public int Reads;
        public ViewListing Listing { get; set; } = new([Thing("a"), Thing("b"), Thing("c")]);

        public ApiResource Resource { get; } = new() { Name = "things", SingularName = "thing", Kind = "Thing" };
        public IReadOnlyList<TableColumnDefinition> Columns { get; } = [new() { Name = "Name" }];

        public Task<ViewListing> ListAsync(string? @namespace, CancellationToken ct)
        {
            Interlocked.Increment(ref Reads);
            return Task.FromResult(Listing);
        }

        public TableRow ToRow(Dictionary<string, object?> item) => new() { Cells = [ViewItems.Name(item)] };

        public static Dictionary<string, object?> Thing(string name)
            => new() { ["kind"] = "Thing", ["metadata"] = new Dictionary<string, object?> { ["name"] = name, ["namespace"] = "ns" } };
    }
}
