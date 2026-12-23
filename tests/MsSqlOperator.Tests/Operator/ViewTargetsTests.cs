using k8s.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Operator.ViewApi;
using MsSqlOperator.Services.Filters;
using MsSqlOperator.Services.SqlServer;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Operator;

/// <summary>What a listing of the view API costs the servers, and what it says of those it cannot read.</summary>
public class ViewTargetsTests
{
    private const string Ns = "ns";
    private readonly FakeKubernetesClient _k8s = new();
    private readonly FakeTargetResolver _resolver = new();
    private readonly FakeSqlConnectionFactory _connections = new();
    private readonly FakeSqlTdeManager _tde = new() { UserDatabases = ["app"] };
    private readonly FakeSqlUserManager _users = new() { LoginEnabled = true };
    private readonly FakeSqlServerManager _server = new() { DatabaseNames = ["app", "app2"] };

    private TdeDatabaseStatesProvider Tde()
        => new(NullLogger<TdeDatabaseStatesProvider>.Instance, _k8s, _resolver, _connections, _tde);

    private SqlUserTargetsProvider Users()
        => new(NullLogger<SqlUserTargetsProvider>.Instance, _k8s, _resolver, _connections, _server, new DatabaseFilter(), _users);

    private static ResolvedTarget Instance(string name) => new(TargetKinds.Instance, name, Ns, name, 1433, "pw", null);

    private void GivenCertificates(int count) => _k8s.SetList<SqlTdeCertificate>([.. Enumerable.Range(0, count).Select(i => new SqlTdeCertificate
    {
        Metadata = new V1ObjectMeta { Name = $"cert{i}", NamespaceProperty = Ns },
        Spec = new SqlTdeCertificateSpec
        {
            Databases = new TdeDatabaseScopeSpec { Selector = new DatabaseSelectorSpec { AllUserDatabases = true } },
        },
    })]);

    private void GivenUsers(int count) => _k8s.SetList<SqlUser>([.. Enumerable.Range(0, count).Select(i => new SqlUser
    {
        Metadata = new V1ObjectMeta { Name = $"user{i:00}", NamespaceProperty = Ns },
        Spec = new SqlUserSpec
        {
            Target = new TargetSelector { AvailabilityGroups = ["ag"] },
            Login = new LoginSpec { Name = $"login{i:00}" },
            DatabasePermissions = [new DatabasePermissionSpec { Databases = ["app"], Roles = ["db_datareader"] }],
        },
    })]);

    private static IEnumerable<string?> Names(ViewListing listing) => listing.Items.Select(ViewItems.Name);

    [Fact]
    public async Task FiftyUsersOfOneAg_LookForItsPrimaryOnce()
    {
        GivenUsers(50);
        _resolver.Resolved = [new(TargetKinds.AvailabilityGroup, "ag", Ns, "", 1433, "pw", 3)];
        _resolver.Primary = ("ag-0", new SqlConnection("Server=ag-0"));

        var listing = await Users().ListAsync(Ns, CancellationToken.None);

        Assert.Equal(1, _resolver.Count(nameof(_resolver.ResolveAsync)));
        Assert.Equal(1, _resolver.Count(nameof(_resolver.FindPrimaryReplicaAsync)));
        Assert.Equal(1, _server.Count(nameof(_server.GetDatabaseNamesAsync)));
        // The order of the resources, whatever the order of the reads: the pages of a listing follow it.
        Assert.Equal(Enumerable.Range(0, 50).SelectMany(i => new[] { $"user{i:00}.ag.login", $"user{i:00}.ag.app" }), Names(listing));
        Assert.Empty(listing.Unread);
    }

    [Fact]
    public async Task UnreachableServer_IsTriedOnce_AndNamed()
    {
        GivenCertificates(10);
        _resolver.Resolved = [Instance("down"), Instance("up")];
        _connections.ConnectionForHost = host => host == "down" ? throw new TimeoutException("no answer") : new SqlConnection($"Server={host}");

        var listing = await Tde().ListAsync(Ns, CancellationToken.None);

        Assert.Equal(["down", "up"], _connections.ProbeCalls.Select(c => c.Host).Order());
        Assert.Equal(["SqlInstance ns/down"], listing.Unread);
        Assert.Equal(Enumerable.Range(0, 10).Select(i => $"cert{i}.up.app"), Names(listing));
        Assert.Equal(1, _tde.Count(nameof(_tde.GetUserDatabaseNamesAsync)));
        Assert.Equal(1, _tde.Count(nameof(_tde.GetDatabaseEncryptionStatesAsync)));
    }

    [Fact]
    public async Task Servers_AreReadTogether_FourAtMost()
    {
        GivenCertificates(1);
        _resolver.Resolved = [.. Enumerable.Range(0, 6).Select(i => Instance($"sql{i}"))];
        var gate = _connections.Hold(nameof(_connections.CreateProbeConnectionAsync));

        var listing = Tde().ListAsync(Ns, CancellationToken.None);
        await gate.WaitForAsync(ViewTargets.MaxParallel);
        Assert.Equal(ViewTargets.MaxParallel, gate.Waiting);
        gate.Open();

        Assert.Equal(Enumerable.Range(0, 6).Select(i => $"cert0.sql{i}.app"), Names(await listing));
    }

    [Fact]
    public async Task OneResourceThatFails_CostsItsOwnRows()
    {
        GivenUsers(3);
        _resolver.Resolved = [Instance("sql")];
        _users.ServerRoleMemberships = login => login == "login01" ? throw new InvalidOperationException("denied") : [];

        var listing = await Users().ListAsync(Ns, CancellationToken.None);

        Assert.Equal(["user00.sql.login", "user00.sql.app", "user02.sql.login", "user02.sql.app"], Names(listing));
        Assert.Equal(["SqlInstance ns/sql"], listing.Unread);
    }

    [Fact]
    public async Task Deadline_KeepsWhatWasRead_AndNamesTheRest()
    {
        GivenCertificates(1);
        _resolver.Resolved = [Instance("fast"), new(TargetKinds.AvailabilityGroup, "frozen", Ns, "", 1433, "pw", 3)];
        var frozen = _resolver.Hold(nameof(_resolver.FindPrimaryReplicaAsync));
        using var deadline = new CancellationTokenSource();

        var reading = Tde().ListAsync(Ns, deadline.Token);
        await frozen.WaitForAsync(1);
        while (_tde.Count(nameof(_tde.GetDatabaseEncryptionStatesAsync)) == 0)
            await Task.Yield();
        await deadline.CancelAsync();
        var listing = await reading;

        Assert.True(listing.Cut);
        Assert.Equal(["cert0.fast.app"], Names(listing));
        Assert.Equal(["SqlAvailabilityGroup ns/frozen"], listing.Unread);
    }

    [Fact]
    public async Task AgWithoutAPrimary_IsNamed_AndTheOthersAreListed()
    {
        GivenAgs("a", "b");
        _k8s.SetGet("sa-b", Ns, new V1Secret { Data = new Dictionary<string, byte[]> { ["password"] = [1] } });
        _resolver.Primary = ("b-0", new SqlConnection("Server=b-0"));
        var ag = new FakeSqlAgManager { ReplicaStatesResolver = _ => [new AgReplicaStateInfo("b-0", "PRIMARY", "HEALTHY", "CONNECTED", "ONLINE", true)] };

        var listing = await new AgReplicaStatesProvider(NullLogger<AgReplicaStatesProvider>.Instance, _k8s, _resolver, ag)
            .ListAsync(Ns, CancellationToken.None);

        Assert.Equal(["b.b-0"], Names(listing));
        Assert.Equal(["SqlAvailabilityGroup ns/a"], listing.Unread); // its password Secret does not exist
    }

    private void GivenAgs(params string[] names) => _k8s.SetList<SqlAvailabilityGroup>([.. names.Select(name => new SqlAvailabilityGroup
    {
        Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = Ns },
        Spec = new SqlAvailabilityGroupSpec
        {
            Replicas = new AgReplicaTopologySpec { Count = 3 },
            SaPasswordSecretRef = new SecretReference { Name = $"sa-{name}", Key = "password" },
        },
    })]);
}
