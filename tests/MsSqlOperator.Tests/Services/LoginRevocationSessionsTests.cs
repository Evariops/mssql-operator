using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Services.SqlServer;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Services;

/// <summary>The sessions of a revoked login are killed once per revocation and per server.</summary>
public class LoginRevocationSessionsTests
{
    private readonly FakeSqlUserManager _users = new() { LoginExists = _ => true, LoginEnabled = true };
    private static readonly ResolvedTarget Target = new(TargetKinds.Instance, "sql", "db", "sql.db", 1433, "pw", null);

    private Task<RevocationOutcome> RevokeAsync(IReadOnlyCollection<string>? killedOn, bool settled = false)
        => LoginRevocation.RevokeAsync(Target, "app", drop: false, terminateSessions: true, new FakeSqlConnectionFactory(),
            new FakeKubernetesClient(), _users, new FakeSqlServerManager(), NullLogger.Instance, CancellationToken.None,
            sessionsKilledOn: killedOn, settled: settled);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstPass_KillsAndSaysWhere_TheNextOnesActOnlyOnALoginThatIsBack(bool settled)
    {
        var first = await RevokeAsync(null);
        Assert.Equal(["SqlInstance/sql"], first.Killed);
        Assert.Single(_users.KillSessionsCalls);
        Assert.Single(_users.DisableLoginCalls);

        _users.LoginEnabled = false;
        var second = await RevokeAsync(first.Killed, settled);
        Assert.Equal(["SqlInstance/sql"], second.Done);
        Assert.Empty(second.Killed);
        Assert.Single(_users.KillSessionsCalls);
        Assert.Single(_users.DisableLoginCalls);
        Assert.Equal(2, _users.Count(nameof(ISqlUserManager.IsLoginEnabledAsync))); // its state is read at every pass

        // Enabled again by hand: disabled again, with the sessions opened meanwhile.
        _users.LoginEnabled = true;
        var third = await RevokeAsync(first.Killed, settled);
        Assert.Equal(["SqlInstance/sql"], third.Killed);
        Assert.Equal(2, _users.KillSessionsCalls.Count);
        Assert.Equal(2, _users.DisableLoginCalls.Count);
    }

    [Fact]
    public async Task LoginDisabledBeforeItsExpiry_StillLosesItsSessions()
    {
        _users.LoginEnabled = false;
        Assert.Equal(["SqlInstance/sql"], (await RevokeAsync(null)).Killed);
        Assert.Empty(_users.DisableLoginCalls);
    }

    [Fact]
    public async Task Replicas_AreRevokedAtTheSameTime_AndADeadOneOnlyHoldsBackItself()
    {
        var ag = new ResolvedTarget(TargetKinds.AvailabilityGroup, "sales", "db", "", 1433, "pw", 3);
        var connections = new FakeSqlConnectionFactory
        {
            ConnectionForHost = h => h.StartsWith("sales-1.", StringComparison.Ordinal)
                ? throw new TimeoutException("connect timeout") : new Microsoft.Data.SqlClient.SqlConnection($"Server={h}"),
        };
        var gate = _users.Hold(nameof(ISqlUserManager.DisableLoginAsync));

        var revocation = LoginRevocation.RevokeAsync(ag, "app", drop: false, terminateSessions: true, connections,
            new FakeKubernetesClient(), _users, new FakeSqlServerManager(), NullLogger.Instance, CancellationToken.None);
        await gate.WaitForAsync(2);
        gate.Open();
        var outcome = await revocation;

        Assert.Equal(["SqlAvailabilityGroup/sales/sales-0", "SqlAvailabilityGroup/sales/sales-2"], outcome.Done);
        Assert.Equal([("SqlAvailabilityGroup/sales/sales-1", "connect timeout")], outcome.Pending);
    }

    [Fact]
    public async Task Drop_LooksForTheUserInEveryDatabaseAtOnce()
    {
        var servers = new FakeSqlServerManager { DatabaseNames = ["a", "b", "c"] };
        _users.DatabaseUserExists = (db, _) => db != "b";

        await LoginRevocation.RevokeAsync(Target, "app", drop: true, terminateSessions: true, new FakeSqlConnectionFactory(),
            new FakeKubernetesClient(), _users, servers, NullLogger.Instance, CancellationToken.None);

        Assert.Equal([("a", "app"), ("c", "app")], _users.DropDatabaseUserCalls);
        Assert.Equal(["app"], _users.DropLoginCalls);
        Assert.Equal(1, _users.Count(nameof(ISqlUserManager.ReadDatabaseUserStatesAsync)));
        Assert.Equal(0, _users.Count(nameof(ISqlUserManager.DatabaseUserExistsAsync)));
    }

    [Fact]
    public async Task Drop_DatabaseThatCannotBeRead_TheLoginGoesAnyway_AndTheServerStaysPending()
    {
        var servers = new FakeSqlServerManager { DatabaseNames = ["a", "b"] };
        _users.DatabaseUserExists = (_, _) => true;
        _users.UnreadableDatabases["b"] = "in single user mode";

        var outcome = await LoginRevocation.RevokeAsync(Target, "app", drop: true, terminateSessions: true, new FakeSqlConnectionFactory(),
            new FakeKubernetesClient(), _users, servers, NullLogger.Instance, CancellationToken.None);

        Assert.Equal(["app"], _users.DropLoginCalls);
        Assert.Contains("b (in single user mode)", Assert.Single(outcome.Pending).Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KilledSessionsStillRollingBack_AreReported()
    {
        _users.RollbacksInProgress = 3;
        var outcome = await RevokeAsync(null);
        Assert.Equal([("SqlInstance/sql", 3)], outcome.RollingBack);
    }
}
