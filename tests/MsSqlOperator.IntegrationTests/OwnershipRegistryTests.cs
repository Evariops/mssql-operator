using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.IntegrationTests;

/// <summary> on a real SQL Server: what the operator owns, in msdb.mssqlop.</summary>
[Collection(SqlServerCollection.Name)]
public class OwnershipRegistryTests(SqlServerFixture fixture)
{
    private static ResourceOwner Owner(string name) => new("SqlUser", "db", name, Guid.NewGuid().ToString());

    [Fact]
    public async Task Principal_TheFirstClaimWins_AnotherOwnerSeesIt()
    {
        var registry = new SqlOwnershipRegistry();
        await using var connection = await fixture.CreateConnectionAsync();
        var login = $"app_{Guid.NewGuid():N}"[..20];
        var first = Owner("first");
        var second = Owner("second");

        var claimed = await registry.ClaimPrincipalAsync(connection, login, first);
        var refused = await registry.ClaimPrincipalAsync(connection, login, second);

        Assert.Equal(first, claimed.Owner);
        Assert.Equal(first, refused.Owner); // The second one is told, not handed the login
    }

    [Fact]
    public async Task Principal_TakeOver_OnlyFromTheExpectedFormerOwner_ThenGrantsAndRelease()
    {
        var registry = new SqlOwnershipRegistry();
        await using var connection = await fixture.CreateConnectionAsync();
        var login = $"app_{Guid.NewGuid():N}"[..20];
        var gone = Owner("gone");
        var next = Owner("next");
        await registry.ClaimPrincipalAsync(connection, login, gone);

        Assert.False(await registry.TakeOverPrincipalAsync(connection, login, "not-the-owner", next));
        Assert.True(await registry.TakeOverPrincipalAsync(connection, login, gone.Uid, next));

        await registry.RecordServerGrantsAsync(connection, login, next.Uid, """{"roles":["dbcreator"]}""");
        Assert.Equal("""{"roles":["dbcreator"]}""", (await registry.GetPrincipalAsync(connection, login))!.ServerGrants);

        await registry.ReleasePrincipalAsync(connection, login, gone.Uid); // not the owner any more: no effect
        Assert.NotNull(await registry.GetPrincipalAsync(connection, login));
        await registry.ReleasePrincipalAsync(connection, login, next.Uid);
        Assert.Null(await registry.GetPrincipalAsync(connection, login));
    }

    [Fact]
    public async Task Setting_TheFirstOriginalValueWins_TraceFlagsAreOwned()
    {
        var registry = new SqlOwnershipRegistry();
        await using var connection = await fixture.CreateConnectionAsync();
        var owner = Owner("config") with { Kind = "SqlConfiguration" };
        var setting = $"test setting {Guid.NewGuid():N}"[..30];
        var flag = 900_000 + Random.Shared.Next(0, 99_999);

        await registry.RecordOriginalSettingAsync(connection, setting, 0, owner);
        await registry.RecordOriginalSettingAsync(connection, setting, 4, owner); // already changed: not the original
        await registry.RecordTraceFlagAsync(connection, flag, owner);

        Assert.Equal(0, Assert.Single((await registry.GetOwnedChangesAsync(connection, owner)).Settings).OriginalValue);
        // A configuration recreated by GitOps (same name, new UID) finds the records.
        var recreated = owner with { Uid = Guid.NewGuid().ToString() };
        Assert.Equal([flag], (await registry.GetOwnedChangesAsync(connection, recreated)).TraceFlags);

        await registry.ForgetSettingAsync(connection, setting, recreated);
        await registry.ForgetTraceFlagAsync(connection, flag, recreated);
        var left = await registry.GetOwnedChangesAsync(connection, owner);
        Assert.Empty(left.Settings);
        Assert.Empty(left.TraceFlags);
    }

    [Fact]
    public async Task ForgetOwnedChanges_ForgetsThoseOfTheOwnerOnly()
    {
        var registry = new SqlOwnershipRegistry();
        await using var connection = await fixture.CreateConnectionAsync();
        var mine = Owner("mine") with { Kind = "SqlConfiguration" };
        var other = Owner("other") with { Kind = "SqlConfiguration" };
        var id = Guid.NewGuid().ToString("N")[..12];
        var flag = 900_000 + Random.Shared.Next(0, 99_998);
        await registry.RecordOriginalSettingAsync(connection, $"{id} a", 1, mine);
        await registry.RecordOriginalSettingAsync(connection, $"{id} b", 2, mine);
        await registry.RecordOriginalSettingAsync(connection, $"{id} c", 3, other);
        await registry.RecordTraceFlagAsync(connection, flag, mine);
        await registry.RecordTraceFlagAsync(connection, flag + 1, other);

        await registry.ForgetOwnedChangesAsync(connection, mine with { Uid = "recreated" });

        var forgotten = await registry.GetOwnedChangesAsync(connection, mine);
        Assert.Empty(forgotten.Settings);
        Assert.Empty(forgotten.TraceFlags);
        var kept = await registry.GetOwnedChangesAsync(connection, other);
        Assert.Equal([$"{id} c"], kept.Settings.Select(s => s.Setting));
        Assert.Equal([flag + 1], kept.TraceFlags);
    }

    [Fact]
    public async Task ServerReprovisionedOnBlankVolumes_TheSchemaComesBackAtTheFirstCommand()
    {
        // Same server name, another msdb: the registry believes the schema is still there.
        var registry = new SqlOwnershipRegistry();
        await using var connection = await fixture.CreateConnectionAsync();
        await ExecAsync(connection, "SET XACT_ABORT ON"); // as the operator opens its sessions
        var owner = Owner("back");
        await registry.GetPrincipalAsync(connection, "any");

        await DropSchemaAsync(connection);
        Assert.Equal(owner, (await registry.ClaimPrincipalAsync(connection, "back", owner)).Owner);
        Assert.Equal(0, await ScalarAsync(connection, "SELECT @@TRANCOUNT"));

        await DropSchemaAsync(connection);
        Assert.Null(await registry.GetPrincipalAsync(connection, "back"));

        await DropSchemaAsync(connection);
        await registry.RecordOriginalSettingAsync(connection, "back", 1, owner);
        Assert.Single((await registry.GetOwnedChangesAsync(connection, owner)).Settings);

        await DropSchemaAsync(connection);
        await registry.ForgetOwnedChangesAsync(connection, owner);
    }

    [Fact]
    public async Task Stamper_LooksAtTheSchemaOnlyWhenItIsMissing_AndStillStampsBeforeTheCommand()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        await ExecAsync(connection, "SET XACT_ABORT ON");
        await MssqlopSchema.EnsureAsync(connection, CancellationToken.None);
        var stamper = new SqlEpochStamper();
        const string stamped = "SELECT CAST(ISNULL((SELECT epoch FROM msdb.mssqlop.epoch WHERE scope = N'blank'), 0) AS int)";
        const string locked = "SELECT CASE APPLOCK_MODE('public', N'mssqlop:blank', 'Session') WHEN 'Exclusive' THEN 1 ELSE 0 END";

        // A table of the registry is missing: not the business of a topology command.
        await ExecAsync(connection, "DROP TABLE msdb.mssqlop.owned_setting");
        await stamper.RunAsync(connection, "blank", 3, "leader", enforce: true, async _ =>
        {
            Assert.Equal(3, await ScalarAsync(connection, stamped));
            Assert.Equal(1, await ScalarAsync(connection, locked));
        }, CancellationToken.None);
        Assert.Equal(0, await ScalarAsync(connection, "SELECT ISNULL(OBJECT_ID(N'msdb.mssqlop.owned_setting'), 0)"));
        Assert.Equal(0, await ScalarAsync(connection, locked));

        await DropSchemaAsync(connection);
        await stamper.RunAsync(connection, "blank", 4, "leader", enforce: true, async _ =>
        {
            Assert.Equal(4, await ScalarAsync(connection, stamped));
            Assert.Equal(1, await ScalarAsync(connection, locked));
        }, CancellationToken.None);
        Assert.NotEqual(0, await ScalarAsync(connection, "SELECT ISNULL(OBJECT_ID(N'msdb.mssqlop.owned_setting'), 0)"));
        Assert.Equal(0, await ScalarAsync(connection, locked));
    }

    private static Task DropSchemaAsync(Microsoft.Data.SqlClient.SqlConnection connection) => ExecAsync(connection, """
        DECLARE @drop nvarchar(max) = (
            SELECT STRING_AGG(CONCAT(N'DROP TABLE mssqlop.', QUOTENAME(t.name), N';'), N' ')
            FROM msdb.sys.tables t JOIN msdb.sys.schemas s ON s.schema_id = t.schema_id WHERE s.name = N'mssqlop') + N' DROP SCHEMA mssqlop;';
        EXEC msdb.sys.sp_executesql @drop;
        """);

    private static async Task<int> ScalarAsync(Microsoft.Data.SqlClient.SqlConnection connection, string sql)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task DatabaseUser_GrantsRecord_RoundTrips_SplitWhenLong_AndIsRemoved()
    {
        // The record lives on the database user, replicated with the database.
        await using var connection = await fixture.CreateConnectionAsync();
        var users = new SqlUserManager();
        var db = $"own_{Guid.NewGuid():N}"[..20];
        var user = $"u_{Guid.NewGuid():N}"[..16];
        var grants = "{\"roles\":[\"" + new string('r', 8000) + "\"]}";
        await ExecAsync(connection, $"CREATE DATABASE [{db}]");
        try
        {
            await ExecAsync(connection, $"USE [{db}]; CREATE USER [{user}] WITHOUT LOGIN;");
            connection.ChangeDatabase("master");

            await users.WriteUserGrantsAsync(connection, db, user, "uid-1", grants);
            var recorded = (await users.ReadDatabaseUserStatesAsync(connection, [db], user)).In(db)!;
            Assert.Equal(("uid-1", grants), (recorded.OwnerUid, recorded.Grants));

            await users.WriteUserGrantsAsync(connection, db, user, "uid-1", null);
            var cleared = (await users.ReadDatabaseUserStatesAsync(connection, [db], user)).In(db)!;
            Assert.Equal((null, null), (cleared.OwnerUid, cleared.Grants));
        }
        finally
        {
            connection.ChangeDatabase("master");
            await ExecAsync(connection, $"ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]");
        }
    }

    private static async Task ExecAsync(Microsoft.Data.SqlClient.SqlConnection connection, string sql)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }
}
