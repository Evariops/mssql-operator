using k8s.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Operator;
using MsSqlOperator.Services.SqlServer;
using MsSqlOperator.Services.Kubernetes;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Services;

public class TargetResolverTests
{
    private readonly FakeKubernetesClient _k8s = new();
    private readonly FakeSqlConnectionFactory _connections = new();
    private readonly FakeResourceCache _cache = new();
    private readonly TargetResolver _resolver;

    public TargetResolverTests()
        => _resolver = new TargetResolver(NullLogger<TargetResolver>.Instance, _k8s, _connections, resourceCache: _cache);

    private static readonly Dictionary<string, string> Sales = new() { ["app"] = "sales" };

    private static SqlInstance Instance(string name, string secret = "sa", Dictionary<string, string>? labels = null, string ns = "db") => new()
    {
        Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = ns, Labels = labels },
        Spec = new SqlInstanceSpec { SaPasswordSecretRef = new SecretReference { Name = secret, Key = "password" } },
    };

    private static SqlAvailabilityGroup Ag(string name, int replicas = 3, bool splitBrain = false) => new()
    {
        Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = "db", Labels = Sales },
        Spec = new SqlAvailabilityGroupSpec
        {
            Replicas = new AgReplicaTopologySpec { Count = replicas },
            SaPasswordSecretRef = new SecretReference { Name = "sa", Key = "password" },
            MasterKeyPasswordSecretRef = new SecretReference { Name = "sa", Key = "masterKey" },
        },
        Status = new SqlAvailabilityGroupStatus
        {
            Conditions = splitBrain ? [new ConditionStatus { Type = AgTopology.SplitBrainSafeCondition, Status = "False" }] : [],
        },
    };

    private void SetSecret(string name, string password) => _k8s.SetGet(name, "db", new V1Secret
    {
        Data = new Dictionary<string, byte[]>
        {
            ["password"] = System.Text.Encoding.UTF8.GetBytes(password),
            ["masterKey"] = System.Text.Encoding.UTF8.GetBytes(password + "-mk"),
        },
    });

    private int SecretReads => _k8s.ArgsFor(nameof(FakeKubernetesClient.GetAsync)).Count(a => Equals(a[0], nameof(V1Secret)));

    [Fact]
    public async Task ASecretSharedByTheFleet_IsReadOncePerCall_AndNotKeptAfterIt()
    {
        SetSecret("sa", "first");
        string[] names = [.. Enumerable.Range(0, 20).Select(i => $"sql-{i}")];
        foreach (var name in names)
            _k8s.SetGet(name, "db", Instance(name));
        _k8s.SetGet("ag", "db", Ag("ag"));
        var selector = new TargetSelector { Instances = [.. names], AvailabilityGroups = ["ag"] };

        var targets = await _resolver.ResolveAsync(selector, "db", CancellationToken.None);

        Assert.Equal([.. names, "ag"], targets.Select(t => t.Name));
        Assert.Equal("first-mk", targets[^1].MasterKeyPassword);
        Assert.Equal(1, SecretReads);

        SetSecret("sa", "rotated");
        targets = await _resolver.ResolveAsync(selector, "db", CancellationToken.None);
        Assert.All(targets, t => Assert.Equal("rotated", t.SaPassword));
    }

    [Fact]
    public async Task ATargetBothMatchedAndNamed_IsResolvedOnce()
    {
        SetSecret("sa", "pw");
        _k8s.SetList([Instance("a", labels: Sales)], "app=sales");
        _k8s.SetList([Ag("ag")], "app=sales");
        _k8s.SetGet("b", "db", Instance("b"));

        var targets = await _resolver.ResolveAsync(
            new TargetSelector { MatchLabels = Sales, Instances = ["a", "b", "b"], AvailabilityGroups = ["ag"] }, "db", CancellationToken.None);

        Assert.Equal(["a", "ag", "b"], targets.Select(t => t.Name));
    }

    [Fact]
    public async Task ASecretThatCannotBeRead_LeavesOutANamedTarget_ButFailsALabelMatch()
    {
        SetSecret("sa", "pw");
        _k8s.SetGetFailure<V1Secret>("broken", "db", new HttpRequestException("timeout"));
        _k8s.SetGet("a", "db", Instance("a", "broken"));
        _k8s.SetGet("b", "db", Instance("b"));

        var targets = await _resolver.ResolveAsync(new TargetSelector { Instances = ["a", "b"] }, "db", CancellationToken.None);
        Assert.Equal(["b"], targets.Select(t => t.Name));

        _k8s.SetList([Instance("a", "broken", Sales)], "app=sales");
        await Assert.ThrowsAsync<HttpRequestException>(
            () => _resolver.ResolveAsync(new TargetSelector { MatchLabels = Sales }, "db", CancellationToken.None));
    }

    [Fact]
    public async Task Watched_ReadsNothingButTheSecret()
    {
        SetSecret("sa", "pw");
        _cache.Set(Instance("a", labels: Sales), Instance("b"), Instance("elsewhere", labels: Sales, ns: "other"));
        _cache.Set(Ag("ag"));

        var targets = await _resolver.ResolveWatchedAsync(new TargetSelector { MatchLabels = Sales, Instances = ["b"] }, "db", CancellationToken.None);

        Assert.Equal(["a", "ag", "b"], targets.Select(t => t.Name));
        Assert.Empty(_k8s.ListCalls);
        Assert.Equal(["sa"], _k8s.GetCalls.Select(c => c.Name));
    }

    [Fact]
    public async Task Watched_ATargetTheWatchDoesNotKnow_IsReadBeforeItIsMissing()
    {
        SetSecret("sa", "pw");
        _cache.Set<SqlInstance>();
        _k8s.SetGet("new", "db", Instance("new"));

        var targets = await _resolver.ResolveWatchedAsync(new TargetSelector { Instances = ["new"] }, "db", CancellationToken.None);

        Assert.Equal(["new"], targets.Select(t => t.Name));
    }

    [Fact]
    public async Task Resolve_NeverAnswersFromTheWatch()
    {
        // A revocation or a key to deploy must not leave out a replica the watch has not shown yet.
        SetSecret("sa", "pw");
        _cache.Set(Ag("ag", replicas: 2));
        _k8s.SetGet("ag", "db", Ag("ag", replicas: 3));

        var targets = await _resolver.ResolveAsync(new TargetSelector { AvailabilityGroups = ["ag"] }, "db", CancellationToken.None);

        Assert.Equal(3, Assert.Single(targets).ReplicaCount);
    }

    [Fact]
    public async Task NoTrustedPrimary_IsReadFresh_AfterTheResolution()
    {
        SetSecret("sa", "pw");
        _cache.Set(Ag("ag"));
        var target = Assert.Single(await _resolver.ResolveWatchedAsync(new TargetSelector { AvailabilityGroups = ["ag"] }, "db", CancellationToken.None));
        _k8s.SetGet("ag", "db", Ag("ag", splitBrain: true));

        var primary = await _resolver.FindPrimaryReplicaAsync(target.Name, target.Namespace, target.SaPassword, target.ReplicaCount!.Value, CancellationToken.None);

        Assert.Null(primary);
        Assert.Empty(_connections.Calls);
    }

    [Fact]
    public async Task PrimaryScan_ProbesEveryReplica_EvenThoseTheCallerDoesNotKnow()
    {
        _k8s.SetGet("ag", "db", Ag("ag", replicas: 3));
        _connections.ConnectionForHost = _ => throw new TimeoutException();

        Assert.Null(await _resolver.FindPrimaryReplicaAsync("ag", "db", "pw", replicaCount: 2, CancellationToken.None));

        Assert.Equal(["ag-0", "ag-1", "ag-2"], _connections.ProbeCalls.Select(c => c.Host.Split('.')[0]).Order());
    }
}
