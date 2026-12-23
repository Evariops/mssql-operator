using Microsoft.Data.SqlClient;

namespace MsSqlOperator.Services.SqlServer;

public class SqlServerManager : ISqlServerManager
{
    public async Task<Dictionary<string, int>> GetCurrentConfigAsync(SqlConnection connection, CancellationToken ct = default)
    {
        var config = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name, CAST(value_in_use AS INT) FROM sys.configurations";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            config[reader.GetString(0)] = reader.GetInt32(1);
        }
        return config;
    }

    public async Task<Dictionary<string, ConfigValue>> GetConfigAsync(SqlConnection connection, IReadOnlyCollection<string>? names = null, CancellationToken ct = default)
    {
        var config = new Dictionary<string, ConfigValue>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name, CAST(value AS int), CAST(value_in_use AS int), is_dynamic FROM sys.configurations";
        if (names is not null)
        {
            cmd.CommandText += " WHERE name IN (SELECT value FROM STRING_SPLIT(@names, N'|'))";
            cmd.AddMaxText("@names", string.Join('|', names));
        }
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            config[reader.GetString(0)] = new ConfigValue(reader.GetInt32(1), reader.GetInt32(2), reader.GetBoolean(3));
        return config;
    }

    public Task ApplyConfigurationAsync(SqlConnection connection, IReadOnlyDictionary<string, int> values, CancellationToken ct = default)
        => SpConfigure.ApplyAsync(connection, values, ct);

    public async Task<(string RecoveryModel, int? GrowthMb, string LogicalName)?> GetModelDatabaseSettingsAsync(SqlConnection connection, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT d.recovery_model_desc, mf.growth, mf.is_percent_growth, mf.name
            FROM sys.databases d
            JOIN sys.master_files mf ON mf.database_id = d.database_id AND mf.type = 0
            WHERE d.name = 'model'
            ORDER BY mf.file_id
            """;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;
        // growth is in 8 KB pages unless it is a percentage.
        int? growthMb = reader.GetBoolean(2) ? null : reader.GetInt32(1) * 8 / 1024;
        return (reader.GetString(0), growthMb, reader.GetString(3));
    }

    public async Task SetModelRecoveryModelAsync(SqlConnection connection, string recoveryModel, CancellationToken ct = default)
    {
        var model = recoveryModel.ToUpperInvariant() switch
        {
            "SIMPLE" => "SIMPLE",
            "FULL" => "FULL",
            "BULKLOGGED" or "BULK_LOGGED" => "BULK_LOGGED",
            _ => throw new ArgumentException($"Unknown recovery model \"{recoveryModel}\" (expected Simple, Full or BulkLogged)."),
        };
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"ALTER DATABASE [model] SET RECOVERY {model}";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task SetModelFileGrowthAsync(SqlConnection connection, string logicalName, int growthMb, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"ALTER DATABASE [model] MODIFY FILE (NAME = {SqlQuoting.QuoteNStringLiteral(logicalName)}, FILEGROWTH = {growthMb}MB)";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<List<int>> GetActiveTraceFlagsAsync(SqlConnection connection, CancellationToken ct = default)
    {
        var flags = new List<int>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DBCC TRACESTATUS(-1)";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        // With no active flags, DBCC TRACESTATUS(-1) returns an empty result set with no
        // column metadata, so the ordinals must be resolved inside the loop (which never runs
        // in that case) rather than up front. The columns are smallint (Int16), so GetInt32
        // throws — read type-agnostically and convert.
        while (await reader.ReadAsync(ct))
        {
            if (Convert.ToInt32(reader.GetValue(reader.GetOrdinal("Status"))) == 1)
            {
                flags.Add(Convert.ToInt32(reader.GetValue(reader.GetOrdinal("TraceFlag"))));
            }
        }
        return flags;
    }

    public async Task EnableTraceFlagAsync(SqlConnection connection, int flag, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"DBCC TRACEON({flag}, -1)";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DisableTraceFlagAsync(SqlConnection connection, int flag, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"DBCC TRACEOFF({flag}, -1)";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<List<TempDbFile>> GetTempDbFilesAsync(SqlConnection connection, CancellationToken ct = default)
    {
        var files = new List<TempDbFile>();
        await using var cmd = connection.CreateCommand();
        // Not tempdb.sys.database_files: a file that was moved must show where it goes, not where it still is.
        cmd.CommandText = "SELECT name, physical_name, type FROM sys.master_files WHERE database_id = DB_ID(N'tempdb') ORDER BY file_id";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            files.Add(new TempDbFile(reader.GetString(0), reader.GetString(1), reader.GetByte(2) == 0));
        return files;
    }

    public async Task AddTempDbFilesAsync(SqlConnection connection, IReadOnlyCollection<string> names, int initialSizeMb, int autoGrowthMb,
        string tempDbPath, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "ALTER DATABASE tempdb ADD FILE " + string.Join(", ", names.Select(name => $"""
            (
                NAME = {SqlQuoting.QuoteIdentifier(name)},
                FILENAME = {SqlQuoting.QuoteStringLiteral($"{tempDbPath}/{name}.ndf")},
                SIZE = {initialSizeMb}MB,
                FILEGROWTH = {autoGrowthMb}MB
            )
            """));
        // Each file is allocated in turn.
        cmd.CommandTimeout *= names.Count;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task RelocateTempDbFileAsync(SqlConnection connection, string logicalName, string newFilePath, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            ALTER DATABASE tempdb MODIFY FILE (
                NAME = {SqlQuoting.QuoteIdentifier(logicalName)},
                FILENAME = {SqlQuoting.QuoteStringLiteral(newFilePath)}
            )
            """;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<List<string>> GetDatabaseNamesAsync(SqlConnection connection, CancellationToken ct = default)
    {
        var databases = new List<string>();
        await using var cmd = connection.CreateCommand();
        // Only writable databases — DDL against read-only AG secondaries fails
        // forever and used to wedge deletions/permission grants.
        cmd.CommandText = "SELECT name FROM sys.databases WHERE database_id > 4 AND DATABASEPROPERTYEX(name, 'Updateability') = 'READ_WRITE' ORDER BY name";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            databases.Add(reader.GetString(0));
        }
        return databases;
    }
}
