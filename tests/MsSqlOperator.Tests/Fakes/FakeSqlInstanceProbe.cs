using Microsoft.Data.SqlClient;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.Tests.Fakes;

/// <summary>Hand-written fake for <see cref="ISqlInstanceProbe"/>: an engine that serves.</summary>
public sealed class FakeSqlInstanceProbe : FakeBase, ISqlInstanceProbe
{
    public string? ProductVersion { get; set; } = "16.0.4175.1";
    public SqlInstanceFacts Facts { get; set; } = new(2147483647, 16, new DateTime(2026, 10, 1, 8, 0, 0));
    public Exception? FactsThrow { get; set; }

    public Task<string?> GetProductVersionAsync(SqlConnection connection, CancellationToken ct)
        => Reply([connection], () => ProductVersion, ct);

    public Task<SqlInstanceFacts> ReadFactsAsync(SqlConnection connection, CancellationToken ct)
        => Reply([connection], () => FactsThrow is null ? Facts : throw FactsThrow, ct);
}
