using Microsoft.Data.SqlClient;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.IntegrationTests;

[Collection(SqlServerCollection.Name)]
public class SqlStoredProcedureManagerTests(SqlServerFixture fixture)
{
    private readonly SqlStoredProcedureManager _manager = new();

    private static ProcedureDefinition Procedure(string name, string body = "SELECT 1", string settings = "")
        => ProcedureScript.Parse($"{settings}CREATE OR ALTER PROCEDURE [dbo].[{name}] AS {body}").Single();

    private static string NewName(string prefix) => $"{prefix}_{Guid.NewGuid():N}"[..30];

    private static async Task<object?> ScalarAsync(SqlConnection connection, string sql)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync();
    }

    private async Task<bool> ExistsAsync(SqlConnection connection, string database, string name)
        => (await _manager.GetProceduresAsync(connection, [database])).Contains((database, "dbo", name));

    /// <summary>Databases to drop at the end; the second one has another collation than the server.</summary>
    private static async Task<List<string>> CreateDatabasesAsync(SqlConnection connection)
    {
        var suffix = $"{Guid.NewGuid():N}"[..8];
        List<string> databases = [$"it's]a_{suffix}", $"b_{suffix}", $"c_{suffix}"];
        foreach (var db in databases)
            await ScalarAsync(connection, $"CREATE DATABASE {SqlQuoting.QuoteIdentifier(db)}{(db.StartsWith('b') ? " COLLATE Turkish_CI_AS" : "")}");
        return databases;
    }

    private static async Task DropDatabasesAsync(SqlConnection connection, List<string> databases)
    {
        await ScalarAsync(connection, "USE master");
        foreach (var db in databases)
            await ScalarAsync(connection, $"ALTER DATABASE {SqlQuoting.QuoteIdentifier(db)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {SqlQuoting.QuoteIdentifier(db)}");
    }

    [Fact]
    public async Task DeployAndDropProcedure()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        var name = NewName("usp_Test");

        Assert.Empty(await _manager.DeployAsync(connection, "master", [Procedure(name)]));
        Assert.True(await ExistsAsync(connection, "master", name));

        await _manager.DropProcedureAsync(connection, "master", "dbo", name);
        Assert.False(await ExistsAsync(connection, "master", name));
    }

    [Fact]
    public async Task Deploy_SeveralProcedures_EachKeepsItsOwnSettings()
    {
        // The session settings are sent once and then only when they change.
        await using var connection = await fixture.CreateConnectionAsync();
        var databases = await CreateDatabasesAsync(connection);
        try
        {
            string first = NewName("usp_1"), second = NewName("usp_2"), third = NewName("usp_3");
            await _manager.DeployAsync(connection, databases[0],
            [
                Procedure(first, "SELECT 1 FROM sys.objects WHERE \"name\" = N'x'"),
                Procedure(second, "SELECT \"text\"", "SET QUOTED_IDENTIFIER OFF\nGO\nSET ANSI_NULLS OFF\nGO\n"),
                Procedure(third, "SELECT 1 FROM sys.objects WHERE \"name\" = N'x'"),
            ]);

            await ScalarAsync(connection, $"USE {SqlQuoting.QuoteIdentifier(databases[0])}");
            async Task<(object?, object?)> SettingsAsync(string name) => (
                await ScalarAsync(connection, $"SELECT CAST(uses_ansi_nulls AS int) FROM sys.sql_modules WHERE object_id = OBJECT_ID(N'dbo.{name}')"),
                await ScalarAsync(connection, $"SELECT CAST(uses_quoted_identifier AS int) FROM sys.sql_modules WHERE object_id = OBJECT_ID(N'dbo.{name}')"));
            Assert.Equal((1, 1), await SettingsAsync(first));
            Assert.Equal((0, 0), await SettingsAsync(second));
            Assert.Equal((1, 1), await SettingsAsync(third));
        }
        finally
        {
            await DropDatabasesAsync(connection, databases);
        }
    }

    [Fact]
    public async Task Deploy_ProcedureHeldByAnotherSession_IsDeferredWithinSeconds_AndTheOthersAreDeployed()
    {
        // acceptance: a session holding a lock on the procedure makes the deployment give up in
        // about 3 s (LOCK_TIMEOUT) instead of queueing every caller of the procedure behind it.
        string held = NewName("usp_Lk"), before = NewName("usp_Bf"), after = NewName("usp_Af");
        await using var holder = await fixture.CreateConnectionAsync();
        await _manager.DeployAsync(holder, "master", [Procedure(held)]);
        await using var tx = (SqlTransaction)await holder.BeginTransactionAsync();
        await using (var hold = holder.CreateCommand())
        {
            hold.Transaction = tx;
            hold.CommandText = $"ALTER PROCEDURE [dbo].[{held}] AS SELECT 2";
            await hold.ExecuteNonQueryAsync();
        }

        await using var deployer = await fixture.CreateConnectionAsync();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var deferred = await _manager.DeployAsync(deployer, "master", [Procedure(before), Procedure(held, "SELECT 3"), Procedure(after)]);
        watch.Stop();

        Assert.Equal(held, Assert.Single(deferred).Name);
        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10));
        Assert.NotNull(await ScalarAsync(deployer, $"SELECT OBJECT_ID(N'dbo.{before}')"));
        Assert.NotNull(await ScalarAsync(deployer, $"SELECT OBJECT_ID(N'dbo.{after}')"));

        // The marker of a held procedure gives up as well; the others get theirs.
        var unmarked = await Assert.ThrowsAsync<InvalidOperationException>(() => _manager.MarkDeployedAsync(deployer, "master",
            [Procedure(before), Procedure(held), Procedure(after)], "ns/lock"));
        Assert.Contains(held, unmarked.Message);
        Assert.DoesNotContain(after, unmarked.Message);
        await tx.RollbackAsync();
        var marked = (await _manager.GetDeploymentStatesAsync(deployer, ["master"], "ns/lock"))["master"];
        Assert.Equal(new[] { before, after }.Order(), marked.Where(m => m.Marker!.Contains("|ns/lock|")).Select(m => m.Name).Order());
        foreach (var name in new[] { before, held, after })
            await _manager.DropProcedureAsync(deployer, "master", "dbo", name);
    }

    [Fact]
    public async Task FindSyntaxError_NamesTheProcedure_ExecutesNothing_AndLeavesTheSessionUsable()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        string valid = NewName("usp_Ok"), quoted = NewName("usp_Qt"), invalid = NewName("usp_Ko");
        var good = Procedure(valid);
        // A string for QUOTED_IDENTIFIER OFF; an identifier, too long, otherwise.
        var text = $"SELECT \"{new string('x', 200)}\"";

        Assert.Null(await _manager.FindSyntaxErrorAsync(connection, "master",
            [good, Procedure(quoted, text, "SET QUOTED_IDENTIFIER OFF\nGO\n"), good]));
        Assert.NotNull(await _manager.FindSyntaxErrorAsync(connection, "master", [Procedure(quoted, text)]));
        var error = await _manager.FindSyntaxErrorAsync(connection, "master", [good, Procedure(invalid, "SELECT FROM WHERE")]);

        Assert.Equal(invalid, error?.Procedure.Name);
        Assert.Contains("FROM", error?.Error);
        // PARSEONLY is off again: a deployment on this session does something.
        await _manager.DeployAsync(connection, "master", [good]);
        Assert.True(await ExistsAsync(connection, "master", valid));
        Assert.False(await ExistsAsync(connection, "master", invalid));
        await _manager.DropProcedureAsync(connection, "master", "dbo", valid);
    }

    [Fact]
    public async Task FindSyntaxError_WithoutAConnection_IsNotASyntaxError()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        await connection.CloseAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => _manager.FindSyntaxErrorAsync(connection, "master", [Procedure("usp_x")]));
    }

    [Fact]
    public async Task DeploymentStates_OfSeveralDatabases_InOneCall()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        var databases = await CreateDatabasesAsync(connection);
        try
        {
            var mine = Procedure("usp_i");
            var theirs = Procedure("usp_theirs");
            foreach (var db in databases[..2])
            {
                await _manager.DeployAsync(connection, db, [mine, theirs, Procedure("usp_unmarked")]);
                await ScalarAsync(connection, "USE master");
                await _manager.MarkDeployedAsync(connection, db, [mine], "ns/mine");
                await _manager.MarkDeployedAsync(connection, db, [theirs], "ns/mine-too");
                await _manager.MarkDeployedAsync(connection, db, [mine], "ns/mine"); // an update this time
            }

            var states = await _manager.GetDeploymentStatesAsync(connection, databases, "ns/mine");

            Assert.Equal(databases.Order(), states.Keys.Order());
            Assert.Empty(states[databases[2]]);
            foreach (var found in databases[..2].Select(db => states[db]))
            {
                Assert.Equal(2, found.Count); // the procedure without a marker is not read
                var own = found.Single(s => s.Name == "usp_i");
                Assert.True(ProcedureMarker.Parse(own.Marker)!.IsCurrent("ns/mine", mine.Hash, own.DefinitionHash));
                var other = found.Single(s => s.Name == "usp_theirs");
                Assert.Equal("ns/mine-too", ProcedureMarker.Parse(other.Marker)!.Owner);
                Assert.Null(other.DefinitionHash);
            }

            // Edited by hand: the marker no longer matches the definition.
            await ScalarAsync(connection, $"EXEC {SqlQuoting.QuoteIdentifier(databases[1])}.sys.sp_executesql N'ALTER PROCEDURE dbo.usp_i AS SELECT 42'");
            var edited = (await _manager.GetDeploymentStatesAsync(connection, [databases[1]], "ns/mine"))[databases[1]].Single(s => s.Name == "usp_i");
            Assert.False(ProcedureMarker.Parse(edited.Marker)!.IsCurrent("ns/mine", mine.Hash, edited.DefinitionHash));

            // Databases of different collations in one listing.
            var procedures = await _manager.GetProceduresAsync(connection, databases);
            Assert.Equal(6, procedures.Count);
            Assert.Contains((databases[1], "dbo", "usp_i"), procedures);
        }
        finally
        {
            await DropDatabasesAsync(connection, databases);
        }
    }
}
