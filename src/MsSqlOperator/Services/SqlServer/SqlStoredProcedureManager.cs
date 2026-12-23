using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using MsSqlOperator.Services.ConnectionFactory;

namespace MsSqlOperator.Services.SqlServer;

public class SqlStoredProcedureManager : ISqlStoredProcedureManager
{
    public async Task<IReadOnlyList<ProcedureDefinition>> DeployAsync(SqlConnection connection, string database,
        IReadOnlyList<ProcedureDefinition> procedures, CancellationToken ct = default, Func<ProcedureDefinition, Task>? beforeEach = null)
    {
        var deferred = new List<ProcedureDefinition>();
        string? settings = null;
        foreach (var procedure in procedures)
        {
            // CREATE/ALTER PROCEDURE must be the first statement of its batch, so the database and the
            // session settings go in a batch of their own. They hold for the whole session: once per
            // database, and again only for a procedure written for other settings.
            if (procedure.SettingsBatch != settings)
            {
                await ExecuteAsync(connection, settings is null
                    ? $"USE {SqlQuoting.QuoteIdentifier(database)}; {SqlProfileSettings.DdlSession} {procedure.SettingsBatch}"
                    : procedure.SettingsBatch, ct);
                settings = procedure.SettingsBatch;
            }

            try
            {
                if (beforeEach is not null)
                    await beforeEach(procedure);
                // One statement, so one transaction: created whole or not at all.
                await ExecuteAsync(connection, procedure.Batch, ct);
            }
            catch (SqlException ex) when (!ct.IsCancellationRequested
                                          && SqlErrors.Classify(ex) is SqlErrorKind.LockTimeout or SqlErrorKind.Deadlock)
            {
                deferred.Add(procedure);
            }
        }
        return deferred;
    }

    public async Task<(ProcedureDefinition Procedure, string Error)?> FindSyntaxErrorAsync(SqlConnection connection, string database,
        IReadOnlyList<ProcedureDefinition> procedures, CancellationToken ct = default)
    {
        // QUOTED_IDENTIFIER changes how "…" parses, so it is stated before PARSEONLY. PARSEONLY takes
        // effect when its batch is parsed — nothing else in that batch would run — so it is alone too.
        foreach (var group in procedures.GroupBy(p => p.SettingsBatch))
        {
            await ExecuteAsync(connection, $"USE {SqlQuoting.QuoteIdentifier(database)}; {group.Key}", ct);
            await ExecuteAsync(connection, "SET PARSEONLY ON", ct);
            try
            {
                foreach (var procedure in group)
                {
                    try
                    {
                        await ExecuteAsync(connection, procedure.Batch, ct);
                    }
                    // A lost connection and a timeout are SqlExceptions too: they say nothing of the syntax.
                    catch (SqlException ex) when (!ct.IsCancellationRequested && connection.State == ConnectionState.Open
                                                  && !SqlErrors.IsTransient(SqlErrors.Classify(ex)))
                    {
                        return (procedure, ex.Message);
                    }
                }
            }
            finally
            {
                // Whatever happened, and even when the pass is cancelled: the deployment uses this
                // session next, and with PARSEONLY it would silently do nothing.
                if (connection.State == ConnectionState.Open)
                    await ExecuteAsync(connection, "SET PARSEONLY OFF", CancellationToken.None);
            }
        }
        return null;
    }

    public async Task<HashSet<(string Database, string Schema, string Name)>> GetProceduresAsync(SqlConnection connection,
        IReadOnlyCollection<string> databases, CancellationToken ct = default)
    {
        var result = new HashSet<(string, string, string)>(ProcedureKeyComparer.Instance);
        if (databases.Count == 0)
            return result;

        // One round-trip for every database, instead of one query per database and procedure.
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = string.Join("\nUNION ALL\n", databases.Select(db =>
        {
            var qdb = SqlQuoting.QuoteIdentifier(db);
            // One collation for all: UNION ALL refuses to mix those of databases that differ.
            return $"SELECT {SqlQuoting.QuoteNStringLiteral(db)}, s.name COLLATE DATABASE_DEFAULT, p.name COLLATE DATABASE_DEFAULT FROM {qdb}.sys.procedures p " +
                   $"JOIN {qdb}.sys.schemas s ON s.schema_id = p.schema_id";
        }));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return result;
    }

    /// <summary>Database, schema and procedure names compare case-insensitively, as SQL Server's
    /// default collation does.</summary>
    private sealed class ProcedureKeyComparer : IEqualityComparer<(string, string, string)>
    {
        public static readonly ProcedureKeyComparer Instance = new();

        public bool Equals((string, string, string) x, (string, string, string) y)
            => StringComparer.OrdinalIgnoreCase.Equals(x.Item1, y.Item1)
               && StringComparer.OrdinalIgnoreCase.Equals(x.Item2, y.Item2)
               && StringComparer.OrdinalIgnoreCase.Equals(x.Item3, y.Item3);

        public int GetHashCode((string, string, string) obj)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Item1),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Item2), StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Item3));
    }

    /// <summary>Databases, or procedures, served by one command: enough to save the round trips, few
    /// enough to stay under the command timeout and the 2,100 parameters of a request.</summary>
    private const int ItemsPerCommand = 50;

    public async Task<Dictionary<string, List<ProcedureDeploymentState>>> GetDeploymentStatesAsync(SqlConnection connection,
        IReadOnlyCollection<string> databases, string owner, CancellationToken ct = default)
    {
        var states = new Dictionary<string, List<ProcedureDeploymentState>>();
        foreach (var chunk in databases.Chunk(ItemsPerCommand))
        {
            // OBJECT_DEFINITION resolves in the current database: run in each one through its own
            // sp_executesql instead of switching the session.
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = string.Join('\n', chunk.Select(db =>
                $"EXEC {SqlQuoting.QuoteIdentifier(db)}.sys.sp_executesql @stmt, N'@prop sysname, @prefix nvarchar(3000)', @prop = @prop, @prefix = @prefix;"));
            // Hashing a definition reads it whole: only those this owner deployed, whatever else the
            // database holds.
            cmd.AddMaxText("@stmt", """
                SELECT s.name, p.name, m.marker,
                       CASE WHEN LEFT(m.marker, LEN(@prefix)) = @prefix
                            THEN CONVERT(varchar(64), HASHBYTES('SHA2_256', OBJECT_DEFINITION(p.object_id)), 2) END
                FROM sys.extended_properties ep
                JOIN sys.procedures p ON p.object_id = ep.major_id
                JOIN sys.schemas s ON s.schema_id = p.schema_id
                CROSS APPLY (SELECT CAST(ep.value AS nvarchar(4000)) AS marker) m
                WHERE ep.class = 1 AND ep.minor_id = 0 AND ep.name = @prop
                """);
            cmd.AddSysname("@prop", ProcedureMarker.PropertyName);
            cmd.AddText("@prefix", ProcedureMarker.OwnerPrefix(owner), 3000);

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            foreach (var db in chunk)
            {
                // One result per database, in the order they were asked for.
                var found = states[db] = [];
                while (await reader.ReadAsync(ct))
                    found.Add(new ProcedureDeploymentState(
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2),
                        reader.IsDBNull(3) ? null : reader.GetString(3)));
                await reader.NextResultAsync(ct);
            }
        }

        return states;
    }

    public async Task MarkDeployedAsync(SqlConnection connection, string database, IReadOnlyList<ProcedureDefinition> procedures,
        string owner, CancellationToken ct = default)
    {
        var failures = new List<string>();
        foreach (var chunk in procedures.Chunk(ItemsPerCommand))
        {
            await using var cmd = connection.CreateCommand();
            // A procedure held by another session gives up alone: the others are marked, and are not
            // deployed again by the next pass.
            cmd.CommandText = "SET NOCOUNT ON; SET LOCK_TIMEOUT 3000;\n" + string.Join('\n', chunk.Select((_, i) => $"""
                BEGIN TRY
                    EXEC {SqlQuoting.QuoteIdentifier(database)}.sys.sp_executesql @stmt,
                        N'@schema sysname, @name sysname, @prop sysname, @prefix nvarchar(3000)',
                        @schema = @schema{i}, @name = @name{i}, @prop = @prop, @prefix = @prefix{i};
                END TRY
                BEGIN CATCH
                    IF XACT_STATE() <> 0 ROLLBACK;
                    SELECT @schema{i} + N'.' + @name{i} + N': ' + ERROR_MESSAGE();
                END CATCH
                """));
            cmd.AddMaxText("@stmt", """
                DECLARE @id int = OBJECT_ID(QUOTENAME(@schema) + N'.' + QUOTENAME(@name));
                DECLARE @value nvarchar(4000) = @prefix
                    + ISNULL(CONVERT(varchar(64), HASHBYTES('SHA2_256', OBJECT_DEFINITION(@id)), 2), '');
                IF EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 1 AND major_id = @id AND minor_id = 0 AND name = @prop)
                    EXEC sys.sp_updateextendedproperty @name = @prop, @value = @value,
                        @level0type = N'SCHEMA', @level0name = @schema, @level1type = N'PROCEDURE', @level1name = @name;
                ELSE
                    EXEC sys.sp_addextendedproperty @name = @prop, @value = @value,
                        @level0type = N'SCHEMA', @level0name = @schema, @level1type = N'PROCEDURE', @level1name = @name;
                """);
            cmd.AddSysname("@prop", ProcedureMarker.PropertyName);
            for (var i = 0; i < chunk.Length; i++)
            {
                cmd.AddSysname($"@schema{i}", chunk[i].Schema);
                cmd.AddSysname($"@name{i}", chunk[i].Name);
                cmd.AddText($"@prefix{i}", ProcedureMarker.Prefix(owner, chunk[i].Hash), 3000);
            }

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            do
            {
                while (await reader.ReadAsync(ct))
                    failures.Add(reader.GetString(0));
            } while (await reader.NextResultAsync(ct));
        }

        if (failures.Count > 0)
            throw new InvalidOperationException($"Procedures deployed to database {database} but not marked: {string.Join("; ", failures)}");
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DropProcedureAsync(SqlConnection connection, string database, string schema, string procedureName, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"USE {SqlQuoting.QuoteIdentifier(database)}; DROP PROCEDURE IF EXISTS {SqlQuoting.QuoteIdentifier(schema)}.{SqlQuoting.QuoteIdentifier(procedureName)}";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public string ComputeHash(string content)
    {
        var normalized = content.Trim().ReplaceLineEndings("\n");
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return $"sha256:{Convert.ToHexString(bytes).ToLowerInvariant()}";
    }
}
