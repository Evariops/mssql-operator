using System.Globalization;
using Microsoft.Data.SqlClient;

namespace MsSqlOperator.Services.SqlServer;

public class SqlUserManager : ISqlUserManager
{
    public async Task<bool> LoginExistsAsync(SqlConnection connection, string loginName, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.server_principals WHERE name = @name) THEN 1 ELSE 0 END";
        cmd.AddSysname("@name", loginName);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
    }

    public async Task<LoginState?> ReadLoginStateAsync(SqlConnection connection, string loginName, string password, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT p.sid, p.is_disabled, PWDCOMPARE(@password, l.password_hash)
            FROM sys.server_principals p
            LEFT JOIN sys.sql_logins l ON l.principal_id = p.principal_id
            WHERE p.name = @name;

            SELECT r.name
            FROM sys.server_principals p
            JOIN sys.server_role_members m ON m.member_principal_id = p.principal_id
            JOIN sys.server_principals r ON r.principal_id = m.role_principal_id
            WHERE p.name = @name;

            SELECT g.permission_name
            FROM sys.server_principals p
            JOIN sys.server_permissions g ON g.grantee_principal_id = p.principal_id
            WHERE p.name = @name AND g.class = 100 AND g.state IN ('G', 'W');
            """;
        cmd.AddText("@password", password, 128);
        cmd.AddSysname("@name", loginName);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;
        var sid = reader.IsDBNull(0) ? null : (byte[])reader.GetValue(0);
        var enabled = !Convert.ToBoolean(reader.GetValue(1), CultureInfo.InvariantCulture);
        var matches = !reader.IsDBNull(2) && Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture) == 1;
        await reader.NextResultAsync(ct);
        var roles = await ReadNamesAsync(reader, ct);
        await reader.NextResultAsync(ct);
        return new LoginState(sid, enabled, matches, roles, await ReadNamesAsync(reader, ct));
    }

    public async Task CreateLoginAsync(SqlConnection connection, string loginName, string password, string? defaultDatabase = null, bool checkPolicy = true, bool checkExpiration = false, byte[]? sid = null, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        // T-SQL DDL does not accept a query parameter for the PASSWORD literal
        // (CREATE LOGIN ... WITH PASSWORD = @p fails: "Incorrect syntax near '@p'").
        // The password must be an escaped string literal; QuoteStringLiteral doubles
        // embedded single quotes so this stays injection-safe.
        var sidClause = sid != null ? $", SID = 0x{Convert.ToHexString(sid)}" : "";
        var dbClause = defaultDatabase != null ? $", DEFAULT_DATABASE = {SqlQuoting.QuoteIdentifier(defaultDatabase)}" : "";
        cmd.CommandText = $"""
            CREATE LOGIN {SqlQuoting.QuoteIdentifier(loginName)} WITH PASSWORD = {SqlQuoting.QuoteNStringLiteral(password)},
            CHECK_POLICY = {(checkPolicy ? "ON" : "OFF")},
            CHECK_EXPIRATION = {(checkExpiration ? "ON" : "OFF")}
            {dbClause}{sidClause}
            """;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task AlterLoginPasswordAsync(SqlConnection connection, string loginName, string password, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        // See CreateLoginAsync: the password must be an escaped literal, not a parameter.
        cmd.CommandText = $"ALTER LOGIN {SqlQuoting.QuoteIdentifier(loginName)} WITH PASSWORD = {SqlQuoting.QuoteNStringLiteral(password)}";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<byte[]?> GetLoginSidAsync(SqlConnection connection, string loginName, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT sid FROM sys.server_principals WHERE name = @name";
        cmd.AddSysname("@name", loginName);
        var result = await cmd.ExecuteScalarAsync(ct);
        return result as byte[];
    }

    public async Task DisableLoginAsync(SqlConnection connection, string loginName, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"ALTER LOGIN {SqlQuoting.QuoteIdentifier(loginName)} DISABLE";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task EnableLoginAsync(SqlConnection connection, string loginName, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"ALTER LOGIN {SqlQuoting.QuoteIdentifier(loginName)} ENABLE";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> KillSessionsAsync(SqlConnection connection, string loginName, CancellationToken ct = default)
    {
        // One batch for every session: the access of a revoked login closes at once, however many
        // sessions it has. KILL takes no parameter, hence the text built on the server.
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            DECLARE @sessions int, @kill nvarchar(max);
            SELECT @sessions = COUNT(*),
                   -- A session that ended meanwhile must not stop the next KILL.
                   @kill = STRING_AGG(CAST(CONCAT(N'BEGIN TRY KILL ', session_id, N'; END TRY BEGIN CATCH END CATCH;') AS nvarchar(max)), N' ')
            FROM sys.dm_exec_sessions
            WHERE login_name = @name AND session_id <> @@SPID;
            IF @sessions > 0 EXEC sys.sp_executesql @kill;
            SELECT @sessions;
            """;
        cmd.AddSysname("@name", loginName);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    public async Task<bool> DatabaseUserExistsAsync(SqlConnection connection, string database, string userName, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT CASE WHEN EXISTS (SELECT 1 FROM {SqlQuoting.QuoteIdentifier(database)}.sys.database_principals WHERE name = @name)
                        THEN 1 ELSE 0 END
            """;
        cmd.AddSysname("@name", userName);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
    }

    /// <summary>Databases read by one request: enough to make the round trips negligible, few enough
    /// for the request to stay far from its timeout.</summary>
    private const int DatabasesPerRead = 50;

    /// <summary>What <see cref="ReadDatabaseUserStatesAsync"/> runs inside each database. The columns are
    /// in the collation of the database, the permission names in another one: one collation for all.</summary>
    private const string ReadDatabaseUser = """
        SELECT @db AS db, 0 AS kind, CAST(NULL AS nvarchar(128)) AS name, CAST(NULL AS nvarchar(4000)) AS value
        FROM sys.database_principals u WHERE u.name = @user
        UNION ALL
        SELECT @db, 1, r.name COLLATE Latin1_General_BIN2, NULL
        FROM sys.database_principals u
        JOIN sys.database_role_members m ON m.member_principal_id = u.principal_id
        JOIN sys.database_principals r ON r.principal_id = m.role_principal_id
        WHERE u.name = @user
        UNION ALL
        SELECT @db, 2, s.name COLLATE Latin1_General_BIN2, g.permission_name COLLATE Latin1_General_BIN2
        FROM sys.database_principals u
        JOIN sys.database_permissions g ON g.grantee_principal_id = u.principal_id AND g.class = 3 AND g.state IN ('G', 'W')
        JOIN sys.schemas s ON s.schema_id = g.major_id
        WHERE u.name = @user
        UNION ALL
        SELECT @db, 3, ep.name COLLATE Latin1_General_BIN2, CAST(ep.value AS nvarchar(4000)) COLLATE Latin1_General_BIN2
        FROM sys.database_principals u
        JOIN sys.extended_properties ep ON ep.class = 4 AND ep.major_id = u.principal_id AND ep.name LIKE N'mssqlop.%'
        WHERE u.name = @user
        """;

    public async Task<DatabaseUserStates> ReadDatabaseUserStatesAsync(SqlConnection connection, IReadOnlyCollection<string> databases,
        string userName, CancellationToken ct = default)
    {
        var users = new Dictionary<string, DatabaseUserState>(StringComparer.Ordinal);
        var unreadable = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var chunk in databases.Distinct(StringComparer.Ordinal).Chunk(DatabasesPerRead))
        {
            await using var cmd = connection.CreateCommand();
            // The procedure is named by a variable, so that it is found when it runs: a database that
            // went offline then fails its own read, and not the whole batch when it is compiled.
            cmd.CommandText = string.Concat(chunk.Select((_, i) => $"""
                BEGIN TRY EXEC @run{i} @read, N'@db int, @user sysname', {i}, @user; END TRY
                BEGIN CATCH SELECT {i}, -1, NULL, ERROR_MESSAGE(); END CATCH;

                """));
            cmd.AddMaxText("@read", ReadDatabaseUser);
            cmd.AddSysname("@user", userName);
            for (var i = 0; i < chunk.Length; i++)
                cmd.AddText($"@run{i}", $"{SqlQuoting.QuoteIdentifier(chunk[i])}.sys.sp_executesql", 300);

            var rows = new List<(int Kind, string? Name, string? Value)>[chunk.Length];
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            do
            {
                while (await reader.ReadAsync(ct))
                    (rows[reader.GetInt32(0)] ??= []).Add((reader.GetInt32(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
            }
            while (await reader.NextResultAsync(ct));

            for (var i = 0; i < chunk.Length; i++)
            {
                if (rows[i] is not { } found)
                    continue;
                if (found.Find(r => r.Kind == -1) is { Kind: -1 } error)
                    unreadable[chunk[i]] = error.Value ?? "unknown error";
                else
                    users[chunk[i]] = StateOf(found);
            }
        }
        return new DatabaseUserStates(users, unreadable);
    }

    private static DatabaseUserState StateOf(List<(int Kind, string? Name, string? Value)> rows)
    {
        var properties = rows.Where(r => r.Kind == 3).ToList();
        var chunks = new SortedDictionary<int, string>();
        foreach (var (_, name, value) in properties)
        {
            if (name == "mssqlop.grants")
                chunks[1] = value ?? "";
            else if (name!.StartsWith("mssqlop.grants.", StringComparison.Ordinal)
                     && int.TryParse(name["mssqlop.grants.".Length..], CultureInfo.InvariantCulture, out var index))
                chunks[index] = value ?? "";
        }
        return new DatabaseUserState(
            [.. rows.Where(r => r.Kind == 1).Select(r => r.Name!)],
            [.. rows.Where(r => r.Kind == 2).Select(r => GrantLedger.Join(r.Name!, r.Value!))],
            properties.Find(r => r.Name == "mssqlop.owner").Value,
            chunks.Count == 0 ? null : string.Concat(chunks.Values));
    }

    /// <summary>An extended property value holds at most 7 500 bytes: 3 500 characters per chunk.</summary>
    private const int GrantsChunk = 3500;

    public async Task WriteUserGrantsAsync(SqlConnection connection, string database, string userName, string ownerUid, string? grants,
        CancellationToken ct = default)
    {
        var db = SqlQuoting.QuoteIdentifier(database);
        var chunks = grants is null ? [] : grants.Chunk(GrantsChunk).Select(c => new string(c)).ToList();
        var adds = new System.Text.StringBuilder();
        if (grants is not null)
            adds.Append(CultureInfo.InvariantCulture,
                $"EXEC {db}.sys.sp_addextendedproperty @name = N'mssqlop.owner', @value = @owner, @level0type = N'USER', @level0name = @user;\n");
        for (var i = 0; i < chunks.Count; i++)
            adds.Append(CultureInfo.InvariantCulture,
                $"EXEC {db}.sys.sp_addextendedproperty @name = @n{i}, @value = @c{i}, @level0type = N'USER', @level0name = @user;\n");
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SET XACT_ABORT ON;
            BEGIN TRY
            BEGIN TRAN;
            DECLARE @name sysname;
            DECLARE props CURSOR LOCAL FAST_FORWARD FOR
                SELECT ep.name FROM {db}.sys.extended_properties ep
                JOIN {db}.sys.database_principals p ON ep.class = 4 AND ep.major_id = p.principal_id
                WHERE p.name = @user AND ep.name LIKE N'mssqlop.%';
            OPEN props;
            FETCH NEXT FROM props INTO @name;
            WHILE @@FETCH_STATUS = 0
            BEGIN
                EXEC {db}.sys.sp_dropextendedproperty @name = @name, @level0type = N'USER', @level0name = @user;
                FETCH NEXT FROM props INTO @name;
            END
            CLOSE props;
            DEALLOCATE props;
            {adds}
            COMMIT;
            END TRY
            BEGIN CATCH
                -- sp_addextendedproperty reports its errors with RAISERROR, which XACT_ABORT ignores.
                IF @@TRANCOUNT > 0 ROLLBACK;
                THROW;
            END CATCH
            """;
        cmd.AddSysname("@user", userName);
        cmd.AddText("@owner", ownerUid, 128);
        for (var i = 0; i < chunks.Count; i++)
        {
            cmd.AddSysname($"@n{i}", i == 0 ? "mssqlop.grants" : $"mssqlop.grants.{i + 1}");
            cmd.AddText($"@c{i}", chunks[i], GrantsChunk);
        }
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task CreateDatabaseUserAsync(SqlConnection connection, string database, string userName, string loginName, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"USE {SqlQuoting.QuoteIdentifier(database)}; CREATE USER {SqlQuoting.QuoteIdentifier(userName)} FOR LOGIN {SqlQuoting.QuoteIdentifier(loginName)}";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task AddRoleMemberAsync(SqlConnection connection, string database, string userName, string roleName, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"USE {SqlQuoting.QuoteIdentifier(database)}; ALTER ROLE {SqlQuoting.QuoteIdentifier(roleName)} ADD MEMBER {SqlQuoting.QuoteIdentifier(userName)}";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task GrantSchemaPermissionAsync(SqlConnection connection, string database, string userName, string schema, string permission, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"USE {SqlQuoting.QuoteIdentifier(database)}; GRANT {SqlQuoting.ValidateSchemaPermission(permission)} ON SCHEMA::{SqlQuoting.QuoteIdentifier(schema)} TO {SqlQuoting.QuoteIdentifier(userName)}";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task GrantServerPermissionAsync(SqlConnection connection, string loginName, string permission, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"GRANT {SqlQuoting.ValidateServerPermission(permission)} TO {SqlQuoting.QuoteIdentifier(loginName)}";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task AddServerRoleMemberAsync(SqlConnection connection, string loginName, string roleName, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"ALTER SERVER ROLE {SqlQuoting.QuoteIdentifier(roleName)} ADD MEMBER {SqlQuoting.QuoteIdentifier(loginName)}";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DropServerRoleMemberAsync(SqlConnection connection, string loginName, string roleName, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"ALTER SERVER ROLE {SqlQuoting.QuoteIdentifier(roleName)} DROP MEMBER {SqlQuoting.QuoteIdentifier(loginName)}";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task RevokeServerPermissionAsync(SqlConnection connection, string loginName, string permission, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"REVOKE {SqlQuoting.ValidateServerPermission(permission)} FROM {SqlQuoting.QuoteIdentifier(loginName)}";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DropRoleMemberAsync(SqlConnection connection, string database, string userName, string roleName, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"USE {SqlQuoting.QuoteIdentifier(database)}; ALTER ROLE {SqlQuoting.QuoteIdentifier(roleName)} DROP MEMBER {SqlQuoting.QuoteIdentifier(userName)}";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task RevokeSchemaPermissionAsync(SqlConnection connection, string database, string userName, string schema, string permission, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"USE {SqlQuoting.QuoteIdentifier(database)}; REVOKE {SqlQuoting.ValidateSchemaPermission(permission)} ON SCHEMA::{SqlQuoting.QuoteIdentifier(schema)} FROM {SqlQuoting.QuoteIdentifier(userName)}";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> PasswordMatchesAsync(SqlConnection connection, string loginName, string password, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT PWDCOMPARE(@password, password_hash) FROM sys.sql_logins WHERE name = @name";
        cmd.AddText("@password", password, 128);
        cmd.AddSysname("@name", loginName);
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is not null && result != DBNull.Value && Convert.ToInt32(result) == 1;
    }

    public async Task RenameLoginAsync(SqlConnection connection, string oldName, string newName, CancellationToken ct = default)
    {
        // login.name mutation is orchestrated — ALTER LOGIN
        // WITH NAME is a native rename preserving the SID, so database users stay mapped.
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"ALTER LOGIN {SqlQuoting.QuoteIdentifier(oldName)} WITH NAME = {SqlQuoting.QuoteIdentifier(newName)}";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DropLoginAsync(SqlConnection connection, string loginName, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"DROP LOGIN {SqlQuoting.QuoteIdentifier(loginName)}";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DropDatabaseUserAsync(SqlConnection connection, string database, string userName, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"USE {SqlQuoting.QuoteIdentifier(database)}; DROP USER {SqlQuoting.QuoteIdentifier(userName)}";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool?> IsLoginEnabledAsync(SqlConnection connection, string loginName, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT is_disabled FROM sys.server_principals WHERE name = @name";
        cmd.AddSysname("@name", loginName);
        var result = await cmd.ExecuteScalarAsync(ct);
        if (result is null || result == DBNull.Value) return null;
        return Convert.ToInt32(result) == 0;
    }

    public async Task<List<string>> GetServerRoleMembershipsAsync(SqlConnection connection, string loginName, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT r.name
            FROM sys.server_role_members m
            JOIN sys.server_principals r ON m.role_principal_id = r.principal_id
            JOIN sys.server_principals u ON m.member_principal_id = u.principal_id
            WHERE u.name = @name
            ORDER BY r.name
            """;
        cmd.AddSysname("@name", loginName);
        return await ReadStringListAsync(cmd, ct);
    }

    public async Task<List<string>> GetDatabaseRoleMembershipsAsync(SqlConnection connection, string database, string userName, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            USE {SqlQuoting.QuoteIdentifier(database)};
            SELECT r.name
            FROM sys.database_role_members m
            JOIN sys.database_principals r ON m.role_principal_id = r.principal_id
            JOIN sys.database_principals u ON m.member_principal_id = u.principal_id
            WHERE u.name = @name
            ORDER BY r.name
            """;
        cmd.AddSysname("@name", userName);
        return await ReadStringListAsync(cmd, ct);
    }

    public async Task<Dictionary<string, List<string>>> GetDatabaseUserRolesAsync(SqlConnection connection,
        IReadOnlyCollection<string> databases, string userName, CancellationToken ct = default)
    {
        var states = await ReadDatabaseUserStatesAsync(connection, databases, userName, ct);
        if (states.Unreadable.Count > 0)
            throw new InvalidOperationException($"Could not read {string.Join("; ", states.Unreadable.Select(u => $"{u.Key} ({u.Value})"))}");
        return states.Users.ToDictionary(u => u.Key, u => u.Value.Roles.Order(StringComparer.Ordinal).ToList(), StringComparer.OrdinalIgnoreCase);
    }

    private static async Task<List<string>> ReadStringListAsync(SqlCommand cmd, CancellationToken ct)
    {
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await ReadNamesAsync(reader, ct);
    }

    /// <summary>The first column of the current result set.</summary>
    private static async Task<List<string>> ReadNamesAsync(SqlDataReader reader, CancellationToken ct)
    {
        var result = new List<string>();
        while (await reader.ReadAsync(ct))
        {
            if (!reader.IsDBNull(0)) result.Add(reader.GetString(0));
        }
        return result;
    }

    public async Task TransferSchemaOwnershipAsync(SqlConnection connection, string database, string userName, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            USE {SqlQuoting.QuoteIdentifier(database)};
            DECLARE @transfer nvarchar(max) = (
                SELECT STRING_AGG(CAST(CONCAT(N'ALTER AUTHORIZATION ON SCHEMA::', QUOTENAME(s.name), N' TO [dbo];') AS nvarchar(max)), N' ')
                FROM sys.schemas s
                JOIN sys.database_principals p ON s.principal_id = p.principal_id
                WHERE p.name = @name);
            IF @transfer IS NOT NULL EXEC sys.sp_executesql @transfer;
            """;
        cmd.AddSysname("@name", userName);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> GetRollbacksInProgressAsync(SqlConnection connection, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE command = N'KILLED/ROLLBACK'";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }
}
