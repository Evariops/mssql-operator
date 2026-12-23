using k8s.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Controllers;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Operator.Abstractions;
using MsSqlOperator.Services.ConnectionFactory;
using MsSqlOperator.Services.Filters;
using MsSqlOperator.Services.Kubernetes;
using MsSqlOperator.Services.Metrics;
using MsSqlOperator.Services.SqlServer;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Controllers;

/// <summary>
/// A pass reads the login and its database users as they are, and writes only what differs from the spec.
/// The servers of these tests keep what is written to them: the state read by a pass is what the calls
/// before it left, plus what a test changes "by hand".
/// </summary>
public class SqlUserControllerTests
{
    private const string Login = "app";

    private readonly CallJournal _journal = new();
    private readonly FakeTimeProvider _clock = new();
    private readonly FakeKubernetesClient _k8s;
    private readonly FakeSqlConnectionFactory _connections;
    private readonly FakeSqlUserManager _users;
    private readonly FakeSqlServerManager _servers;
    private readonly FakeTargetResolver _resolver = new();
    private readonly FakeEventPublisher _events = new();
    private readonly FakeOwnershipRegistry _ownership;
    private readonly TargetLimiter _limiter = new();
    private readonly SqlUserController _controller;

    /// <summary>The logins of each server, and the users of the databases (one set of databases: an AG
    /// replicates them, and no test has two instances with databases).</summary>
    private readonly Dictionary<string, ServerLogin> _logins = [];
    private readonly Dictionary<string, DatabaseUser> _databases = [];

    private sealed class ServerLogin
    {
        public byte[] Sid { get; set; } = [1];
        public string Password { get; set; } = "Secret#1";
        public bool Enabled { get; set; } = true;
        public HashSet<string> Roles { get; } = [];
        public HashSet<string> Permissions { get; } = [];
    }

    private sealed class DatabaseUser
    {
        public HashSet<string> Roles { get; } = [];
        public HashSet<string> Schema { get; } = [];
    }

    public SqlUserControllerTests()
    {
        _k8s = new FakeKubernetesClient();
        _connections = new FakeSqlConnectionFactory { Journal = _journal };
        _users = new FakeSqlUserManager { Journal = _journal };
        _servers = new FakeSqlServerManager { Journal = _journal };
        _ownership = new FakeOwnershipRegistry { Journal = _journal };
        _users.LoginOn = (host, login) =>
        {
            Settle();
            return login == Login && _logins.TryGetValue(host, out var l)
                ? new LoginState(l.Sid, l.Enabled, l.Password == PasswordInSecret, [.. l.Roles], [.. l.Permissions])
                : null;
        };
        _users.DatabaseUserExists = (db, _) =>
        {
            Settle();
            return _databases.ContainsKey(db);
        };
        _users.DatabaseRoleMemberships = (db, _) => [.. _databases[db].Roles];
        _users.SchemaPermissions = (db, _) => [.. _databases[db].Schema];
        PasswordInSecret = "Secret#1";
        _controller = new SqlUserController(NullLogger<SqlUserController>.Instance, _k8s, _connections, _users, _servers,
            new DatabaseFilter(), _resolver, _events, new OperatorMetrics(), _clock, targetLimiter: _limiter, ownership: _ownership,
            progress: new TargetProgress(_clock));
    }

    private string PasswordInSecret
    {
        get;
        set
        {
            field = value;
            _k8s.SetGet("app-pwd", "db", new V1Secret { Data = new Dictionary<string, byte[]> { ["password"] = System.Text.Encoding.UTF8.GetBytes(value) } });
        }
    } = "";

    private int _settled;

    /// <summary>Applies to the servers the writes received since the last read.</summary>
    private void Settle()
    {
        var calls = _journal.Calls;
        foreach (var call in calls.Skip(_settled).Where(c => ReferenceEquals(c.Fake, _users)))
        {
            var host = (string)call.Args[0]!;
            string Arg(int i) => (string)call.Args[i]!;
            switch (call.Method)
            {
                case nameof(ISqlUserManager.CreateLoginAsync):
                    _logins[host] = new ServerLogin { Password = Arg(2), Sid = (byte[]?)call.Args[6] ?? [(byte)(10 + _logins.Count)] };
                    break;
                case nameof(ISqlUserManager.AlterLoginPasswordAsync): _logins[host].Password = Arg(2); break;
                case nameof(ISqlUserManager.DisableLoginAsync): _logins[host].Enabled = false; break;
                case nameof(ISqlUserManager.EnableLoginAsync): _logins[host].Enabled = true; break;
                case nameof(ISqlUserManager.DropLoginAsync): _logins.Remove(host); break;
                case nameof(ISqlUserManager.AddServerRoleMemberAsync): _logins[host].Roles.Add(Arg(2)); break;
                case nameof(ISqlUserManager.DropServerRoleMemberAsync): _logins[host].Roles.Remove(Arg(2)); break;
                case nameof(ISqlUserManager.GrantServerPermissionAsync): _logins[host].Permissions.Add(Arg(2)); break;
                case nameof(ISqlUserManager.RevokeServerPermissionAsync): _logins[host].Permissions.Remove(Arg(2)); break;
                case nameof(ISqlUserManager.CreateDatabaseUserAsync): _databases[Arg(1)] = new DatabaseUser(); break;
                case nameof(ISqlUserManager.DropDatabaseUserAsync): _databases.Remove(Arg(1)); break;
                case nameof(ISqlUserManager.AddRoleMemberAsync): _databases[Arg(1)].Roles.Add(Arg(3)); break;
                case nameof(ISqlUserManager.DropRoleMemberAsync): _databases[Arg(1)].Roles.Remove(Arg(3)); break;
                case nameof(ISqlUserManager.GrantSchemaPermissionAsync): _databases[Arg(1)].Schema.Add($"{Arg(3)}|{Arg(4)}"); break;
                case nameof(ISqlUserManager.RevokeSchemaPermissionAsync): _databases[Arg(1)].Schema.Remove($"{Arg(3)}|{Arg(4)}"); break;
            }
        }
        _settled = calls.Count;
    }

    private static string Replica(int ordinal) => $"sales-{ordinal}.sales-headless.db.svc.cluster.local";
    private static string Host(string instance) => $"{instance}.db.svc";

    private static ResolvedTarget Instance(string name) => new(TargetKinds.Instance, name, "db", $"{name}.db.svc", 1433, "sa-pwd", null);
    private static readonly ResolvedTarget Ag = new(TargetKinds.AvailabilityGroup, "sales", "db", "", 1433, "sa-pwd", 3);

    private static SqlUser User(Action<SqlUserSpec>? configure = null)
    {
        var spec = new SqlUserSpec
        {
            Target = new TargetSelector { Instances = ["sql"] },
            Login = new LoginSpec { Name = Login, PasswordSecretRef = new SecretReference { Name = "app-pwd", Key = "password" } },
        };
        configure?.Invoke(spec);
        return new SqlUser { Metadata = new V1ObjectMeta { Name = "app-user", NamespaceProperty = "db", Uid = "uid-1", Generation = 1 }, Spec = spec };
    }

    /// <summary>One pass; returns the calls it made to the servers.</summary>
    private async Task<(ReconciliationResult<SqlUser> Result, IReadOnlyList<FakeCall> Calls)> PassAsync(SqlUser user)
    {
        Settle();
        _journal.Clear();
        _settled = 0;
        _events.Calls.Clear();
        _resolver.Primary = ("sales-1", new SqlConnection($"Server={Replica(1)}"));
        var result = await _controller.ReconcileAsync(user, CancellationToken.None);
        var calls = _journal.Calls;
        Settle();
        return (result, calls);
    }

    private static readonly string[] Reads =
    [
        "OpenAsync", "CreateConnectionAsync", "CreateProbeConnectionAsync", nameof(ISqlOwnershipRegistry.GetPrincipalAsync),
        nameof(ISqlUserManager.ReadLoginStateAsync), nameof(ISqlUserManager.ReadDatabaseUserStatesAsync),
        nameof(ISqlUserManager.IsLoginEnabledAsync), nameof(ISqlUserManager.GetLoginSidAsync), nameof(ISqlUserManager.LoginExistsAsync),
        nameof(ISqlUserManager.GetRollbacksInProgressAsync), nameof(ISqlServerManager.GetDatabaseNamesAsync),
    ];

    /// <summary>Everything that changes a server, as <c>Method(arguments without the connection)</c>.</summary>
    private static List<string> Writes(IEnumerable<FakeCall> calls)
        => [.. calls.Where(c => !Reads.Contains(c.Method)).Select(c => $"{c.Method}({string.Join(", ", c.Args.Skip(1))})")];

    private static ConditionStatus? Condition(SqlUser user, string type) => user.Status!.Conditions?.FirstOrDefault(c => c.Type == type);

    private static List<DatabasePermissionSpec> OnEveryTenant() =>
    [
        new()
        {
            DatabaseFilter = new DatabaseFilterSpec { Pattern = "tenant_.*" },
            Roles = ["db_datareader", "db_datawriter"],
            SchemaPermissions = [new SchemaPermissionSpec { Schema = "dbo", Permissions = ["execute", "SELECT"] }],
        },
    ];

    // ── Reading before writing ────────────────────────────────────────

    [Fact]
    public async Task StablePass_ReadsEachServerOnce_AndWritesNothing()
    {
        _resolver.Resolved = [Ag];
        _servers.DatabaseNames = [.. Enumerable.Range(0, 60).Select(i => $"tenant_{i:00}"), "other"];
        var user = User(s =>
        {
            s.ServerRoles = ["monitoring"];
            s.ServerPermissions = ["VIEW SERVER STATE"];
            s.DatabasePermissions = OnEveryTenant();
        });

        await PassAsync(user);
        Assert.Equal("Ready", user.Status!.Phase);
        Assert.Equal(60, _databases.Count);

        var (_, calls) = await PassAsync(user);

        Assert.Empty(Writes(calls));
        // The ownership and the login of three replicas, the names of the databases, then the users of 60
        // databases in two requests: nothing grows with the roles and the permissions.
        Assert.Equal(["GetPrincipalAsync", "GetPrincipalAsync", "GetPrincipalAsync", "ReadLoginStateAsync", "ReadLoginStateAsync",
            "ReadLoginStateAsync", "GetDatabaseNamesAsync", "ReadDatabaseUserStatesAsync"], calls.Where(c => c.Method != "OpenAsync").Select(c => c.Method));
        Assert.Equal(9, calls.Where(c => c.Method != "OpenAsync").Sum(c => c.RoundTrips));
        Assert.Empty(_events.Calls);
    }

    [Fact]
    public async Task WhatWasRemovedByHand_IsGrantedAgain_AndNothingElse()
    {
        _resolver.Resolved = [Instance("sql")];
        _servers.DatabaseNames = ["tenant_1", "tenant_2", "tenant_3"];
        var user = User(s =>
        {
            s.ServerRoles = ["monitoring", "deployment"];
            s.ServerPermissions = ["VIEW SERVER STATE", "VIEW ANY DATABASE"];
            s.DatabasePermissions = OnEveryTenant();
        });
        await PassAsync(user);

        _logins[Host("sql")].Roles.Remove("monitoring");
        _logins[Host("sql")].Permissions.Remove("VIEW ANY DATABASE");
        _logins[Host("sql")].Password = "changed by hand";
        _databases["tenant_1"].Roles.Remove("db_datawriter");
        _databases["tenant_2"].Schema.Remove("dbo|EXECUTE");
        _databases.Remove("tenant_3");
        var (_, calls) = await PassAsync(user);

        Assert.Equal(
            [
                "AlterLoginPasswordAsync(app, Secret#1)",
                "AddServerRoleMemberAsync(app, monitoring)",
                "GrantServerPermissionAsync(app, VIEW ANY DATABASE)",
                "AddRoleMemberAsync(tenant_1, app, db_datawriter)",
                "GrantSchemaPermissionAsync(tenant_2, app, dbo, EXECUTE)",
                "CreateDatabaseUserAsync(tenant_3, app, app)",
                "AddRoleMemberAsync(tenant_3, app, db_datareader)",
                "AddRoleMemberAsync(tenant_3, app, db_datawriter)",
                "GrantSchemaPermissionAsync(tenant_3, app, dbo, EXECUTE)",
                "GrantSchemaPermissionAsync(tenant_3, app, dbo, SELECT)",
                // The record went with the user: it is written again on the new one.
                """WriteUserGrantsAsync(tenant_3, app, uid-1, {"user":true,"roles":["db_datareader","db_datawriter"],"schema":["dbo|EXECUTE","dbo|SELECT"]})""",
            ], Writes(calls));
        Assert.Equal(("TargetProvisioned", "Login app provisioned on SqlInstance/sql"),
            Assert.Single(_events.Calls.Select(c => (c.Reason, c.Message))));
    }

    [Fact]
    public async Task RoleOfAnotherCase_IsNotTheWantedOne()
    {
        // On a server where the case matters, "Monitoring" and "monitoring" are two roles.
        _resolver.Resolved = [Instance("sql")];
        _logins[Host("sql")] = new ServerLogin { Roles = { "Monitoring" } };

        var (_, calls) = await PassAsync(User(s => s.ServerRoles = ["monitoring"]));

        Assert.Contains("AddServerRoleMemberAsync(app, monitoring)", Writes(calls));
    }

    [Fact]
    public async Task WhatLeavesTheSpec_IsRevokedWhereItIsHeld_AndTheGrantsOfADbaStay()
    {
        _resolver.Resolved = [Instance("sql")];
        _servers.DatabaseNames = ["tenant_1", "tenant_2"];
        var user = User(s =>
        {
            s.ServerRoles = ["monitoring", "deployment"];
            s.DatabasePermissions = OnEveryTenant();
        });
        await PassAsync(user);
        _logins[Host("sql")].Roles.Add("role_of_a_dba");
        _logins[Host("sql")].Roles.Remove("deployment"); // already taken back by hand
        _databases["tenant_1"].Roles.Add("role_of_a_dba");
        _databases["tenant_2"].Roles.Remove("db_datawriter");

        user.Spec.ServerRoles = [];
        user.Spec.DatabasePermissions![0].Roles = ["db_datareader"];
        user.Metadata.Generation = 2;
        var (_, calls) = await PassAsync(user);

        Assert.Equal(["DropServerRoleMemberAsync(app, monitoring)", "DropRoleMemberAsync(tenant_1, app, db_datawriter)"],
            Writes(calls).Where(w => !w.StartsWith("RecordServerGrants", StringComparison.Ordinal) && !w.StartsWith("WriteUserGrants", StringComparison.Ordinal)));
        Assert.Equal(["role_of_a_dba"], _logins[Host("sql")].Roles);
    }

    [Fact]
    public async Task Scope_IsExactlyTheSelectedDatabases_InTheReadsAndInTheWrites()
    {
        _resolver.Resolved = [Instance("sql")];
        _servers.DatabaseNames = ["legacy_tenant_1", "tenant_1", "tenant_2", "tenant_secret"];
        var user = User(s =>
        {
            s.DatabasePermissions = OnEveryTenant();
            s.DatabasePermissions[0].DatabaseFilter!.Exclude = ["tenant_secret"];
        });
        await PassAsync(user);
        Assert.Equal(["tenant_1", "tenant_2"], _users.CreateDatabaseUserCalls.Select(c => c.Db));

        // One leaves the scope: only that one is left, and its user, created by the operator, goes.
        user.Spec.DatabasePermissions![0].DatabaseFilter!.Exclude!.Add("tenant_2");
        user.Metadata.Generation = 2;
        var (_, calls) = await PassAsync(user);

        var read = Assert.Single(calls, c => c.Method == nameof(ISqlUserManager.ReadDatabaseUserStatesAsync));
        Assert.Equal(["tenant_1", "tenant_2"], (IEnumerable<string>)read.Args[1]!);
        Assert.Equal([("tenant_2", Login)], _users.DropDatabaseUserCalls);
        Assert.Equal(["tenant_1"], _databases.Keys);
    }

    [Fact]
    public async Task DatabaseThatCannotBeRead_DoesNotStopTheOthers_AndKeepsItsEntries()
    {
        _resolver.Resolved = [Instance("sql")];
        _servers.DatabaseNames = ["tenant_1", "tenant_2", "tenant_3"];
        var user = User(s => s.DatabasePermissions = OnEveryTenant());
        await PassAsync(user);

        // The role leaves the spec while a database does not answer.
        _users.UnreadableDatabases["tenant_1"] = "lock request time out";
        user.Spec.DatabasePermissions![0].Roles = ["db_datareader"];
        user.Metadata.Generation = 2;
        await PassAsync(user);

        Assert.Equal("Degraded", user.Status!.Phase);
        Assert.Contains("tenant_1 (lock request time out)", _events.Calls.Single(c => c.Reason == "ProvisionFailed").Message, StringComparison.Ordinal);
        Assert.Equal([("tenant_2", Login, "db_datawriter"), ("tenant_3", Login, "db_datawriter")], _users.DropRoleMemberCalls);

        _users.UnreadableDatabases.Clear();
        await PassAsync(user);

        Assert.Equal("Ready", user.Status!.Phase);
        Assert.Equal(["db_datareader"], _databases["tenant_1"].Roles);
    }

    [Fact]
    public async Task InvalidDatabaseEntry_IsRefusedBeforeAnyDatabaseIsTouched()
    {
        _resolver.Resolved = [Instance("sql")];
        _servers.DatabaseNames = ["tenant_1"];
        var user = User(s => s.DatabasePermissions = [.. OnEveryTenant(), new DatabasePermissionSpec { Roles = ["db_owner"] }]);

        await PassAsync(user);

        Assert.Equal("Degraded", user.Status!.Phase);
        Assert.Empty(_databases);
    }

    // ── Several servers ───────────────────────────────────────────────

    [Fact]
    public async Task EveryServerIsClaimed_BeforeAnythingIsWritten_AndTheFirstLoginGivesItsSidToTheOthers()
    {
        _resolver.Resolved = [Ag];
        var user = User(s => s.ServerRoles = ["monitoring"]);

        var (_, calls) = await PassAsync(user);

        var names = calls.Select(c => c.Method).ToList();
        Assert.Equal(3, names.Count(n => n == nameof(ISqlOwnershipRegistry.ClaimPrincipalAsync)));
        Assert.True(names.LastIndexOf(nameof(ISqlOwnershipRegistry.ClaimPrincipalAsync)) < names.IndexOf(nameof(ISqlUserManager.CreateLoginAsync)));
        // The SID is read back from the first server before the login is created on the two others.
        Assert.Equal([null, _logins[Replica(0)].Sid, _logins[Replica(0)].Sid], _users.CreateLoginCalls.Select(c => c.Sid));
        Assert.True(names.IndexOf(nameof(ISqlUserManager.GetLoginSidAsync)) < names.LastIndexOf(nameof(ISqlUserManager.CreateLoginAsync)));
    }

    [Fact]
    public async Task KnownSid_TheServersAreWrittenAtTheSameTime()
    {
        _resolver.Resolved = [Ag];
        for (var i = 0; i < 3; i++)
            _logins[Replica(i)] = new ServerLogin();
        var gate = _users.Hold(nameof(ISqlUserManager.AddServerRoleMemberAsync));

        var pass = PassAsync(User(s => s.ServerRoles = ["monitoring"]));
        await gate.WaitForAsync(3);
        gate.Open();
        await pass;

        Assert.All(_logins.Values, l => Assert.Equal(["monitoring"], l.Roles));
    }

    [Fact]
    public async Task RebuiltReplica_GetsTheSidOfTheOthers()
    {
        _resolver.Resolved = [Ag];
        var user = User();
        await PassAsync(user);
        _logins.Remove(Replica(0));

        await PassAsync(user);

        Assert.Equal(_logins[Replica(1)].Sid, _logins[Replica(0)].Sid);
        Assert.Equal(4, _users.CreateLoginCalls.Count);
    }

    [Fact]
    public async Task LoginOwnedElsewhereOnOneReplica_NothingIsWrittenOnAny()
    {
        _resolver.Resolved = [Ag];
        var other = new ResourceOwner("SqlUser", "db", "other", "uid-9");
        _ownership.Principals[(Replica(2), Login)] = new OwnedPrincipal(Login, other, null);
        _k8s.SetGet("other", "db", new SqlUser { Metadata = new V1ObjectMeta { Name = "other", NamespaceProperty = "db", Uid = "uid-9" } });
        var user = User(s => s.ServerRoles = ["monitoring"]);

        var (_, calls) = await PassAsync(user);

        Assert.All(Writes(calls), w => Assert.StartsWith("ClaimPrincipalAsync", w, StringComparison.Ordinal));
        Assert.Equal("True", Condition(user, "LoginOwnedByAnotherResource")!.Status);
        Assert.Null(user.Status!.AppliedGrants); // nothing was granted: nothing to revoke one day
    }

    [Fact]
    public async Task RenamedLogin_IsRenamedOnEveryServer_AndItsOldRecordReleased()
    {
        _resolver.Resolved = [Ag];
        var user = User(s => s.Login!.Name = "app2");
        user.Status = new SqlUserStatus { AppliedLoginName = Login };
        for (var i = 0; i < 3; i++)
            _ownership.Principals[(Replica(i), Login)] = new OwnedPrincipal(Login, new ResourceOwner("SqlUser", "db", "app-user", "uid-1"), null);
        var renamed = new HashSet<string>();
        _users.LoginOn = (host, login) =>
        {
            if (_journal.Calls.Any(c => c.Method == nameof(ISqlUserManager.RenameLoginAsync) && (string)c.Args[0]! == host))
                renamed.Add(host);
            return login == (renamed.Contains(host) ? "app2" : Login) ? new LoginState([7], true, true, [], []) : null;
        };

        await PassAsync(user);

        Assert.Equal(Enumerable.Repeat((Login, "app2"), 3), _users.RenameLoginCalls);
        Assert.Empty(_users.CreateLoginCalls);
        Assert.Equal(["app2", "app2", "app2"], _ownership.Principals.Keys.Select(k => k.Principal));
        Assert.Equal("app2", user.Status!.AppliedLoginName);
    }

    // ── Conditions of the whole pass ──────────────────────────────────

    [Fact]
    public async Task SidMismatch_IsLiftedOnceTheReplicasAgree()
    {
        _resolver.Resolved = [Ag];
        for (var i = 0; i < 3; i++)
            _logins[Replica(i)] = new ServerLogin { Sid = [(byte)(i == 2 ? 9 : 1)] };
        var user = User();

        await PassAsync(user);
        Assert.Equal("True", Condition(user, "LoginSidMismatch")!.Status);
        Assert.Contains("sales-2", Condition(user, "LoginSidMismatch")!.Message, StringComparison.Ordinal);

        _logins[Replica(2)].Sid = [1];
        await PassAsync(user);
        Assert.Equal("False", Condition(user, "LoginSidMismatch")!.Status);
    }

    [Fact]
    public async Task PrivilegedRolesDeniedOnOneTarget_AreNotHiddenByTheNextOne()
    {
        _resolver.Resolved = [Instance("closed"), Instance("open")];
        _k8s.SetGet("closed", "db", new SqlInstance { Metadata = new V1ObjectMeta { Name = "closed", NamespaceProperty = "db" } });
        _k8s.SetGet("open", "db", new SqlInstance
        {
            Metadata = new V1ObjectMeta
            {
                Name = "open",
                NamespaceProperty = "db",
                Annotations = new Dictionary<string, string> { [SqlIdentifierRules.AllowPrivilegedRolesAnnotation] = "true" },
            },
        });
        var user = User(s => s.ServerRoles = ["sysadmin"]);

        await PassAsync(user);

        Assert.Equal("True", Condition(user, "PrivilegedRolesDenied")!.Status);
        Assert.Contains("SqlInstance/closed", Condition(user, "PrivilegedRolesDenied")!.Message, StringComparison.Ordinal);
        Assert.Empty(_logins[Host("closed")].Roles);
        Assert.Equal(["sysadmin"], _logins[Host("open")].Roles);
    }

    [Fact]
    public async Task FirstPass_PublishesOneEventForEveryTarget()
    {
        _resolver.Resolved = [Instance("a"), Instance("b")];
        await PassAsync(User());
        Assert.Equal(["Login app provisioned on SqlInstance/a, SqlInstance/b"], _events.Calls.Select(c => c.Message));
    }

    // ── A target left behind ──────────────────────────────────────────

    private SqlUser OnAHealthyAndADeadTarget()
    {
        _resolver.Resolved = [Instance("alive"), Instance("dead")];
        _connections.ConnectionForHost = h => h.StartsWith("dead", StringComparison.Ordinal)
            ? throw new InvalidOperationException("unreachable") : new SqlConnection($"Server={h}");
        return User();
    }

    [Fact]
    public async Task RetryOfADeadTarget_LeavesTheHealthyOnesAlone_UntilTheirResync()
    {
        var user = OnAHealthyAndADeadTarget();
        await PassAsync(user);

        for (var i = 0; i < 9; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(30));
            var (result, calls) = await PassAsync(user);
            Assert.Equal(["dead.db.svc"], calls.Select(c => c.Args[0]));
            Assert.Equal(TimeSpan.FromSeconds(30), result.RequeueAfter);
            Assert.Equal((2, 1, 1), (user.Status!.TotalTargets, user.Status.ReadyTargets, user.Status.FailedTargets));
        }

        // Five minutes after its last look, the healthy one is looked at again: a drift waits no longer than before.
        _clock.Advance(TimeSpan.FromSeconds(30));
        _logins[Host("alive")].Password = "changed by hand";
        await PassAsync(user);
        Assert.Equal("Secret#1", _logins[Host("alive")].Password);
    }

    [Theory]
    [InlineData("generation")]
    [InlineData("password")]
    [InlineData("target")]
    public async Task RetryOfADeadTarget_GoesThroughAllOfThem_WhenSomethingChanged(string change)
    {
        var user = OnAHealthyAndADeadTarget();
        await PassAsync(user);

        if (change == "generation")
            user.Metadata.Generation = 2;
        else if (change == "password")
            PasswordInSecret = "Secret#2";
        else
            _resolver.Resolved[0] = _resolver.Resolved[0] with { SaPassword = "another" };
        var (_, calls) = await PassAsync(user);

        Assert.Contains(calls, c => c.Method == nameof(ISqlUserManager.ReadLoginStateAsync));
    }

    [Fact]
    public async Task PassAfterACompleteOne_GoesThroughEveryTarget()
    {
        _resolver.Resolved = [Instance("a"), Instance("b")];
        var user = User();
        await PassAsync(user);
        var (_, calls) = await PassAsync(user);
        Assert.Equal(2, calls.Count(c => c.Method == nameof(ISqlUserManager.ReadLoginStateAsync)));
    }

    [Fact]
    public async Task BusyTarget_IsLeftForLater_WithoutAFailure_AndKeepsWhatIsKnown()
    {
        _resolver.Resolved = [Instance("sql")];
        var user = User();
        await PassAsync(user);

        await using var one = await _limiter.ForTargetAsync(TargetKinds.Instance, "db", "sql", CancellationToken.None);
        await using var two = await _limiter.ForTargetAsync(TargetKinds.Instance, "db", "sql", CancellationToken.None);
        user.Metadata.Generation = 2;
        var (result, calls) = await PassAsync(user).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Empty(calls);
        Assert.InRange(result.RequeueAfter!.Value, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(7));
        Assert.Empty(_events.Calls);
        Assert.Equal(("Ready", 1L, 1, 0), (user.Status!.Phase, user.Status.ObservedGeneration, user.Status.ReadyTargets, user.Status.FailedTargets));

        await one.DisposeAsync();
        await PassAsync(user);
        Assert.Equal(2, user.Status!.ObservedGeneration);
    }

    // ── Expiry ────────────────────────────────────────────────────────

    [Fact]
    public async Task LoginThatExpires_IsStillResynced_AndHandledOnTime()
    {
        _resolver.Resolved = [Instance("sql")];
        var user = User(s => s.Expiration = new ExpirationSpec { ExpiresAt = _clock.GetUtcNow().AddDays(30).ToString("O") });
        var (far, _) = await PassAsync(user);
        Assert.InRange(far.RequeueAfter!.Value, TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(6));

        _clock.Advance(TimeSpan.FromDays(30) - TimeSpan.FromSeconds(20));
        var (near, _) = await PassAsync(user);
        Assert.Equal(TimeSpan.FromSeconds(20), near.RequeueAfter);
    }

    private async Task<SqlUser> ExpiredEverywhereAsync(string action = "Disable")
    {
        _resolver.Resolved = [Ag];
        _servers.DatabaseNames = ["tenant_1"];
        var user = User(s =>
        {
            s.DatabasePermissions = OnEveryTenant();
            s.Expiration = new ExpirationSpec { ExpiresAt = _clock.GetUtcNow().AddMinutes(1).ToString("O"), Action = action };
        });
        await PassAsync(user);
        _clock.Advance(TimeSpan.FromMinutes(2));
        await PassAsync(user);
        Assert.NotNull(user.Status!.RevokedAt);
        return user;
    }

    [Theory]
    [InlineData("Disable")]
    [InlineData("Delete")]
    public async Task ExpiredLogin_OnceRevoked_CostsOneReadPerServer(string action)
    {
        var user = await ExpiredEverywhereAsync(action);

        var (_, calls) = await PassAsync(user);

        Assert.Equal(Enumerable.Repeat(nameof(ISqlUserManager.IsLoginEnabledAsync), 3),
            calls.Where(c => c.Method != "CreateProbeConnectionAsync").Select(c => c.Method));
    }

    [Fact]
    public async Task ExpiredLogin_EnabledAgainByHand_IsDisabledAndItsSessionsKilled_ThereOnly()
    {
        var user = await ExpiredEverywhereAsync();
        _logins[Replica(1)].Enabled = true;

        var (_, calls) = await PassAsync(user);

        Assert.Equal([Replica(1)], calls.Where(c => c.Method == nameof(ISqlUserManager.DisableLoginAsync)).Select(c => c.Args[0]));
        Assert.Equal([Replica(1)], calls.Where(c => c.Method == nameof(ISqlUserManager.KillSessionsAsync)).Select(c => c.Args[0]));
        Assert.All(_logins.Values, l => Assert.False(l.Enabled));
    }

    [Fact]
    public async Task ExpiredLogin_ActionChangedToDelete_IsNotSettled()
    {
        var user = await ExpiredEverywhereAsync();
        user.Spec.Expiration!.Action = "Delete";
        user.Metadata.Generation = 2;

        await PassAsync(user);

        Assert.Empty(_logins);
        Assert.Empty(_databases);
    }

    [Fact]
    public async Task ExpiredLogin_OnABusyTarget_IsRevokedAnyway()
    {
        _resolver.Resolved = [Instance("sql")];
        var user = User(s => s.Expiration = new ExpirationSpec { ExpiresAt = _clock.GetUtcNow().AddMinutes(1).ToString("O") });
        await PassAsync(user);
        _clock.Advance(TimeSpan.FromMinutes(2));
        await using var one = await _limiter.ForTargetAsync(TargetKinds.Instance, "db", "sql", CancellationToken.None);
        await using var two = await _limiter.ForTargetAsync(TargetKinds.Instance, "db", "sql", CancellationToken.None);

        await PassAsync(user).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.False(_logins[Host("sql")].Enabled);
    }

    [Fact]
    public async Task Reactivation_ResolvesTheTargetsOnce_AndIsNotOverWhileAReplicaIsDown()
    {
        var user = await ExpiredEverywhereAsync();
        user.Spec.Expiration!.ExpiresAt = _clock.GetUtcNow().AddDays(1).ToString("O");
        user.Metadata.Generation = 2;
        _connections.ConnectionForHost = h => h.StartsWith("sales-2.", StringComparison.Ordinal)
            ? throw new InvalidOperationException("unreachable") : new SqlConnection($"Server={h}");
        var resolutions = _resolver.Count(nameof(ITargetResolver.ResolveAsync));

        await PassAsync(user);
        Assert.Equal(1, _resolver.Count(nameof(ITargetResolver.ResolveAsync)) - resolutions);
        Assert.NotNull(user.Status!.RevokedAt);
        Assert.Equal([true, true, false], Enumerable.Range(0, 3).Select(i => _logins[Replica(i)].Enabled));

        // The replica is back: its login used to stay disabled for good.
        _connections.ConnectionForHost = h => new SqlConnection($"Server={h}");
        await PassAsync(user);
        Assert.Null(user.Status!.RevokedAt);
        Assert.True(_logins[Replica(2)].Enabled);
        Assert.Equal(1, _events.Reasons.Count(r => r == "LoginReactivated"));
    }

    [Fact]
    public async Task Status_OfAUserOfHundredsOfDatabases_StaysSmall()
    {
        _resolver.Resolved = [Instance("sql")];
        _servers.DatabaseNames = [.. Enumerable.Range(0, 300).Select(i => $"tenant_{i:000}")];
        var user = User(s => s.DatabasePermissions = OnEveryTenant());

        await PassAsync(user);

        Assert.Equal(300, _databases.Count);
        Assert.Equal(2, user.Status!.AppliedGrants!.Count);
        Assert.InRange(user.Status.AppliedGrants.Sum(g => g.Length), 0, 5000);
    }
}
