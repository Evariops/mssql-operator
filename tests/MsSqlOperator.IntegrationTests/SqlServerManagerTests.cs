using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.IntegrationTests;

[Collection(SqlServerCollection.Name)]
public class SqlServerManagerTests(SqlServerFixture fixture)
{
    [Fact]
    public async Task GetCurrentConfig_ReturnsConfigDictionary()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlServerManager();

        var config = await manager.GetCurrentConfigAsync(connection);

        Assert.NotEmpty(config);
        Assert.Contains("max degree of parallelism", config);
    }

    [Fact]
    public async Task ApplySpConfigure_ChangesConfig()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlServerManager();

        await manager.ApplyConfigurationAsync(connection, new Dictionary<string, int> { ["max degree of parallelism"] = 2 });

        var config = await manager.GetCurrentConfigAsync(connection);
        Assert.Equal(2, config["max degree of parallelism"]);
    }

    [Fact]
    public async Task ApplyConfiguration_ValueArmedByADba_CommitsNothing()
    {
        // RECONFIGURE commits every pending value; the operator's must not commit a DBA's.
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlServerManager();
        var before = (await manager.GetCurrentConfigAsync(connection))["max degree of parallelism"];
        var threshold = (await manager.GetCurrentConfigAsync(connection))["cost threshold for parallelism"];
        await using (var arm = connection.CreateCommand())
        {
            arm.CommandText = "EXEC sp_configure 'show advanced options', 1; RECONFIGURE; EXEC sp_configure 'cost threshold for parallelism', @value;";
            arm.Parameters.AddWithValue("@value", threshold + 7);
            await arm.ExecuteNonQueryAsync();
        }

        try
        {
            var blocked = await Assert.ThrowsAsync<ReconfigureBlockedException>(() => manager.ApplyConfigurationAsync(connection,
                new Dictionary<string, int> { ["max degree of parallelism"] = before + 1 }));

            Assert.Contains("cost threshold for parallelism", blocked.Pending);
            var inUse = await manager.GetCurrentConfigAsync(connection);
            Assert.Equal(before, inUse["max degree of parallelism"]);
            Assert.Equal(threshold, inUse["cost threshold for parallelism"]); // still armed, not committed
        }
        finally
        {
            await using var revert = connection.CreateCommand();
            revert.CommandText = "EXEC sp_configure 'cost threshold for parallelism', @value; RECONFIGURE;";
            revert.Parameters.AddWithValue("@value", threshold);
            await revert.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task GetDatabaseNames_ReturnsUserDatabasesOnly()
    {
        // GetDatabaseNamesAsync returns user databases (database_id > 4); system databases
        // are intentionally excluded. (The previous test asserted the opposite, which never
        // matched the method's contract.)
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlServerManager();
        var dbName = $"udb_{Guid.NewGuid():N}"[..20];

        await using (var create = connection.CreateCommand())
        {
            create.CommandText = $"CREATE DATABASE [{dbName}]";
            await create.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        var databases = await manager.GetDatabaseNamesAsync(connection);

        Assert.Contains(dbName, databases);
        Assert.DoesNotContain("master", databases);
        Assert.DoesNotContain("tempdb", databases);

        await using (var drop = connection.CreateCommand())
        {
            drop.CommandText = $"DROP DATABASE [{dbName}]";
            await drop.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task TraceFlags_EnableAndDisable()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlServerManager();

        await manager.EnableTraceFlagAsync(connection, 3226);
        var flags = await manager.GetActiveTraceFlagsAsync(connection);
        Assert.Contains(3226, flags);

        await manager.DisableTraceFlagAsync(connection, 3226);
        flags = await manager.GetActiveTraceFlagsAsync(connection);
        Assert.DoesNotContain(3226, flags);
    }

    [Fact]
    public async Task GetConfig_ReadsTheNamedOptions_WithWhatIsConfiguredAndInUse()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlServerManager();

        var config = await manager.GetConfigAsync(connection, ["fill factor (%)", "Clr Enabled"], TestContext.Current.CancellationToken);

        Assert.Equal(["clr enabled", "fill factor (%)"], config.Keys.Order(StringComparer.Ordinal));
        Assert.False(config["fill factor (%)"].Dynamic);
        Assert.True(config["clr enabled"].Dynamic);

        await manager.ApplyConfigurationAsync(connection, new Dictionary<string, int> { ["fill factor (%)"] = 90 }, TestContext.Current.CancellationToken);
        try
        {
            var armed = (await manager.GetConfigAsync(connection, ct: TestContext.Current.CancellationToken))["fill factor (%)"];
            Assert.Equal(new ConfigValue(90, 0, false), armed);
            Assert.False(SpConfigure.Differs("fill factor (%)", armed, 90));
        }
        finally
        {
            await manager.ApplyConfigurationAsync(connection, new Dictionary<string, int> { ["fill factor (%)"] = 0 }, CancellationToken.None);
        }
    }

    [Fact]
    public async Task TempDbFiles_AreAddedInOneStatement_AndReadBack()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlServerManager();
        var ct = TestContext.Current.CancellationToken;
        var before = await manager.GetTempDbFilesAsync(connection, ct);
        Assert.Contains(before, f => f.IsData);
        Assert.Contains(before, f => !f.IsData);

        await manager.AddTempDbFilesAsync(connection, ["it_extra1", "it_extra2"], 8, 64, "/var/opt/mssql/data", ct);
        try
        {
            var added = (await manager.GetTempDbFilesAsync(connection, ct)).Except(before).ToList();
            Assert.Equal([new TempDbFile("it_extra1", "/var/opt/mssql/data/it_extra1.ndf", true),
                new TempDbFile("it_extra2", "/var/opt/mssql/data/it_extra2.ndf", true)], added);
        }
        finally
        {
            await using var remove = connection.CreateCommand();
            remove.CommandText = "ALTER DATABASE tempdb REMOVE FILE it_extra1; ALTER DATABASE tempdb REMOVE FILE it_extra2;";
            await remove.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}
