using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.IntegrationTests;

[Collection(SqlServerCollection.Name)]
public class SqlUserManagerTests(SqlServerFixture fixture)
{
    [Fact]
    public async Task LoginLifecycle_CreateCheckDrop()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlUserManager();

        var loginName = $"test_login_{Guid.NewGuid():N}"[..30];

        // Create
        await manager.CreateLoginAsync(connection, loginName, "T3stP@ss!", checkPolicy: false);
        var exists = await manager.LoginExistsAsync(connection, loginName);
        Assert.True(exists);

        // Get SID
        var sid = await manager.GetLoginSidAsync(connection, loginName);
        Assert.NotNull(sid);

        // Drop
        await manager.DropLoginAsync(connection, loginName);
        exists = await manager.LoginExistsAsync(connection, loginName);
        Assert.False(exists);
    }

    [Fact]
    public async Task DatabaseUserLifecycle_CreateRoleDrop()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        var userManager = new SqlUserManager();
        var serverManager = new SqlServerManager();

        var loginName = $"test_dbuser_{Guid.NewGuid():N}"[..30];
        var dbName = "master"; // Use master to avoid creating a test DB

        // Create login first
        await userManager.CreateLoginAsync(connection, loginName, "T3stP@ss!", checkPolicy: false);

        // Create database user
        await userManager.CreateDatabaseUserAsync(connection, dbName, loginName, loginName);
        var userExists = await userManager.DatabaseUserExistsAsync(connection, dbName, loginName);
        Assert.True(userExists);

        // Add to role
        await userManager.AddRoleMemberAsync(connection, dbName, loginName, "db_datareader");

        // Drop user and login
        await userManager.DropDatabaseUserAsync(connection, dbName, loginName);
        userExists = await userManager.DatabaseUserExistsAsync(connection, dbName, loginName);
        Assert.False(userExists);

        await userManager.DropLoginAsync(connection, loginName);
    }

    [Fact]
    public async Task GrantServerPermission_DoesNotThrow()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlUserManager();

        var loginName = $"test_perm_{Guid.NewGuid():N}"[..30];
        await manager.CreateLoginAsync(connection, loginName, "T3stP@ss!", checkPolicy: false);

        var act = async () => await manager.GrantServerPermissionAsync(connection, loginName, "VIEW SERVER STATE");
        await act();

        await manager.DropLoginAsync(connection, loginName);
    }

    [Fact]
    public async Task AlterLoginPassword_Succeeds()
    {
        // Regression: CREATE/ALTER LOGIN ... WITH PASSWORD took the password as a query
        // parameter, which T-SQL rejects ("Incorrect syntax near '@password'"). Both must
        // succeed with an escaped literal.
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlUserManager();
        var loginName = $"test_alter_{Guid.NewGuid():N}"[..28];

        await manager.CreateLoginAsync(connection, loginName, "T3stP@ss!", checkPolicy: false);
        var act = async () => await manager.AlterLoginPasswordAsync(connection, loginName, "N3wP@ssw0rd!");
        await act();

        await manager.DropLoginAsync(connection, loginName);
    }

    [Fact]
    public async Task CreateLogin_WithApostropheInPassword_IsEscaped()
    {
        // The password literal must be escaped: an embedded apostrophe must not break the
        // statement or allow injection.
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlUserManager();
        var loginName = $"test_quote_{Guid.NewGuid():N}"[..28];

        var act = async () => await manager.CreateLoginAsync(connection, loginName, "p@ss'w0rd!\"x", checkPolicy: false);
        await act();
        Assert.True((await manager.LoginExistsAsync(connection, loginName)));

        await manager.DropLoginAsync(connection, loginName);
    }

    [Fact]
    public async Task LoginState_IsReadInOneRequest()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlUserManager();
        var login = $"test_state_{Guid.NewGuid():N}"[..28];
        Assert.Null(await manager.ReadLoginStateAsync(connection, login, "T3stP@ss!"));

        await manager.CreateLoginAsync(connection, login, "T3stP@ss!", checkPolicy: false);
        try
        {
            await manager.AddServerRoleMemberAsync(connection, login, "dbcreator");
            await manager.GrantServerPermissionAsync(connection, login, "VIEW SERVER STATE");
            await ExecAsync(connection, $"DENY VIEW ANY DEFINITION TO [{login}]"); // denied is not granted

            var state = (await manager.ReadLoginStateAsync(connection, login, "T3stP@ss!"))!;
            Assert.True(state.Enabled);
            Assert.True(state.PasswordMatches);
            Assert.Equal(await manager.GetLoginSidAsync(connection, login), state.Sid);
            Assert.Equal(["dbcreator"], state.Roles);
            Assert.Equal(["CONNECT SQL", "VIEW SERVER STATE"], state.Permissions.Order());

            await manager.DisableLoginAsync(connection, login);
            state = (await manager.ReadLoginStateAsync(connection, login, "another"))!;
            Assert.False(state.Enabled);
            Assert.False(state.PasswordMatches);
        }
        finally
        {
            await manager.DropLoginAsync(connection, login);
        }
    }

    [Fact]
    public async Task DatabaseUserStates_WhateverTheCollation_AndWithoutTheDatabasesThatCannotBeRead()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlUserManager();
        var prefix = $"st_{Guid.NewGuid():N}"[..12];
        var login = $"{prefix}_login";
        // With a name to quote, and collations that do not mix with each other.
        var databases = Enumerable.Range(0, 4).Select(i => $"{prefix}_{i}").Append($"{prefix} ]odd'").ToList();
        string[] collations = ["Latin1_General_BIN2", "Turkish_CI_AS", "Japanese_CS_AS", "Latin1_General_CI_AS", "SQL_Latin1_General_CP1_CI_AS"];
        await manager.CreateLoginAsync(connection, login, "T3stP@ss!", checkPolicy: false);
        try
        {
            foreach (var (db, collation) in databases.Zip(collations))
            {
                await ExecAsync(connection, $"CREATE DATABASE {SqlQuoting.QuoteIdentifier(db)} COLLATE {collation}");
                if (db == databases[1])
                    continue; // no user there
                await manager.CreateDatabaseUserAsync(connection, db, login, login);
                await manager.AddRoleMemberAsync(connection, db, login, "db_datareader");
                await manager.AddRoleMemberAsync(connection, db, login, "db_datawriter");
                await manager.GrantSchemaPermissionAsync(connection, db, login, "dbo", "EXECUTE");
                await ExecAsync(connection, $"USE {SqlQuoting.QuoteIdentifier(db)}; DENY SELECT ON SCHEMA::dbo TO [{login}]; USE master");
                await manager.WriteUserGrantsAsync(connection, db, login, "uid-1", "{\"user\":true}");
            }
            await ExecAsync(connection, $"ALTER DATABASE {SqlQuoting.QuoteIdentifier(databases[3])} SET OFFLINE WITH ROLLBACK IMMEDIATE");

            // As the operator opens its sessions.
            await ExecAsync(connection, "SET XACT_ABORT ON");
            var asked = databases.Append($"{prefix}_gone").Append("master").ToList();
            var states = await manager.ReadDatabaseUserStatesAsync(connection, asked, login);

            Assert.Equal([databases[0], databases[2], databases[4]], states.Users.Keys);
            foreach (var state in states.Users.Values)
            {
                Assert.Equal(["db_datareader", "db_datawriter"], state.Roles.Order());
                Assert.Equal(["dbo|EXECUTE"], state.SchemaPermissions);
                Assert.Equal(("uid-1", "{\"user\":true}"), (state.OwnerUid, state.Grants));
            }
            // The one that is offline and the one that does not exist fail alone.
            Assert.Equal([databases[3], $"{prefix}_gone"], states.Unreadable.Keys);
            Assert.Null(states.In(databases[1]));
            Assert.Throws<InvalidOperationException>(() => states.In(databases[3]));
        }
        finally
        {
            foreach (var db in databases)
                await ExecAsync(connection, $"DROP DATABASE IF EXISTS {SqlQuoting.QuoteIdentifier(db)}");
            await manager.DropLoginAsync(connection, login);
        }
    }

    [Fact]
    public async Task DatabaseUserStates_OfMoreDatabasesThanOneRequestReads()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlUserManager();
        var asked = Enumerable.Range(0, 120).Select(i => $"absent_{i}").Prepend("master").Append("msdb").ToList();

        var states = await manager.ReadDatabaseUserStatesAsync(connection, asked, "dbo");

        Assert.Equal(["master", "msdb"], states.Users.Keys);
        Assert.Equal(120, states.Unreadable.Count);
    }

    [Fact]
    public async Task KillSessions_EndsEverySessionOfTheLogin_AndOnlyThose()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlUserManager();
        var login = $"test_kill_{Guid.NewGuid():N}"[..28];
        await manager.CreateLoginAsync(connection, login, "T3stP@ss!", checkPolicy: false);
        var text = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            UserID = login,
            Password = "T3stP@ss!",
            Pooling = false,
            TrustServerCertificate = true,
            ConnectRetryCount = 0, // the client would open a killed session again on its own
        }.ConnectionString;
        await using var other = await fixture.CreateConnectionAsync();
        var sessions = new List<Microsoft.Data.SqlClient.SqlConnection>();
        try
        {
            Assert.Equal(0, await manager.KillSessionsAsync(connection, login));
            for (var i = 0; i < 5; i++)
            {
                sessions.Add(new Microsoft.Data.SqlClient.SqlConnection(text));
                await sessions[i].OpenAsync();
            }

            Assert.Equal(5, await manager.KillSessionsAsync(connection, login));

            foreach (var session in sessions)
                await Assert.ThrowsAnyAsync<Exception>(() => ExecAsync(session, "SELECT 1"));
            await ExecAsync(other, "SELECT 1");
        }
        finally
        {
            foreach (var session in sessions)
                await session.DisposeAsync();
            await manager.KillSessionsAsync(connection, login);
            await manager.DropLoginAsync(connection, login);
        }
    }

    [Fact]
    public async Task TransferSchemaOwnership_HandsEverySchemaToDbo()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlUserManager();
        var db = $"own_{Guid.NewGuid():N}"[..20];
        await ExecAsync(connection, $"CREATE DATABASE [{db}]");
        try
        {
            await ExecAsync(connection, $"USE [{db}]; CREATE USER [u1] WITHOUT LOGIN");
            await ExecAsync(connection, "CREATE SCHEMA [one] AUTHORIZATION [u1]");
            await ExecAsync(connection, "CREATE SCHEMA [tw]]o] AUTHORIZATION [u1]");
            await ExecAsync(connection, "USE master");
            await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => manager.DropDatabaseUserAsync(connection, db, "u1"));

            await manager.TransferSchemaOwnershipAsync(connection, db, "u1");

            await manager.DropDatabaseUserAsync(connection, db, "u1");
            Assert.False(await manager.DatabaseUserExistsAsync(connection, db, "u1"));
        }
        finally
        {
            await ExecAsync(connection, $"USE master; ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]");
        }
    }

    private static async Task ExecAsync(Microsoft.Data.SqlClient.SqlConnection connection, string sql)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }
}
