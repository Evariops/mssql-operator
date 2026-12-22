using Microsoft.Data.SqlClient;

namespace MsSqlOperator.Services.SqlServer;

/// <summary>What a pass compares with the spec of an instance and with its key backup.</summary>
/// <param name="MaxServerMemoryMb">'max server memory (MB)', the value in use.</param>
/// <param name="MinServerMemoryMb">'min server memory (MB)', the value in use: 16 when it is configured lower.</param>
/// <param name="SmkModifiedAt">When the Service Master Key last changed; null when it cannot be read.</param>
public sealed record SqlInstanceFacts(int MaxServerMemoryMb, int MinServerMemoryMb, DateTime? SmkModifiedAt);

/// <summary>The state reads of a SqlInstance pass, all on the connection of its probe.</summary>
public interface ISqlInstanceProbe
{
    /// <summary>The build that answers. On its own: whether the instance serves must not depend on
    /// anything else being readable.</summary>
    Task<string?> GetProductVersionAsync(SqlConnection connection, CancellationToken ct);

    Task<SqlInstanceFacts> ReadFactsAsync(SqlConnection connection, CancellationToken ct);
}

public sealed class SqlInstanceProbe : ISqlInstanceProbe
{
    public Task<string?> GetProductVersionAsync(SqlConnection connection, CancellationToken ct)
        => SqlProbes.GetProductVersionAsync(connection, ct);

    public async Task<SqlInstanceFacts> ReadFactsAsync(SqlConnection connection, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT
                (SELECT CAST(value_in_use AS int) FROM sys.configurations WHERE name = N'max server memory (MB)'),
                (SELECT CAST(value_in_use AS int) FROM sys.configurations WHERE name = N'min server memory (MB)'),
                (SELECT modify_date FROM master.sys.symmetric_keys WHERE name = N'##MS_ServiceMasterKey##')
            """;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new SqlInstanceFacts(reader.GetInt32(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetDateTime(2));
    }
}
