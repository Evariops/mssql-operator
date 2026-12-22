using Microsoft.Extensions.Options;
using MsSqlOperator.Services.ConnectionFactory;

namespace MsSqlOperator.IntegrationTests;

[Collection(SqlServerCollection.Name)]
public class SqlConnectionFactoryTests(SqlServerFixture fixture)
{
    private static SqlConnectionFactory CreateFactory() =>
        new(Options.Create(new SqlConnectionOptions()));

    [Fact]
    public async Task CreateConnectionAsync_ReturnsOpenConnection()
    {
        var factory = CreateFactory();

        await using var connection = await factory.CreateConnectionAsync(fixture.Host, fixture.Port, fixture.Password);

        Assert.Equal(System.Data.ConnectionState.Open, connection.State);
    }

    [Fact]
    public void BuildConnectionString_ContainsHostAndPort()
    {
        var factory = CreateFactory();

        var connStr = factory.BuildConnectionString(fixture.Host, fixture.Port, fixture.Password, "master");

        Assert.Contains(fixture.Host, connStr);
        Assert.Contains(fixture.Port.ToString(), connStr);
    }

    [Fact]
    public async Task TheComponent_IsVisibleToTheDba()
    {
        await using var connection = await CreateFactory().OpenAsync(fixture.Host, fixture.Port, fixture.Password, SqlProfile.Ddl,
            ct: TestContext.Current.CancellationToken);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT program_name + ' ' + REPLACE(CAST(context_info AS varchar(128)), CHAR(0), '') FROM sys.dm_exec_sessions WHERE session_id = @@SPID";

        Assert.Equal($"mssql-operator/ddl {nameof(SqlConnectionFactoryTests)}", await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(SqlProfile.Hadr)]
    [InlineData(SqlProfile.Probe)]
    public async Task AFrozenServer_ReleasesItsCallerInSeconds_AndIsSeenAsSoonAsItAnswers(SqlProfile profile)
    {
        var ct = TestContext.Current.CancellationToken;
        var factory = CreateFactory();
        Task<Microsoft.Data.SqlClient.SqlConnection> Open() => factory.OpenAsync(fixture.Host, fixture.Port, fixture.Password, profile, ct: ct);
        // A pooled connection: to a frozen server it opens without a round-trip, and its first command
        // used to wait 35 s, deaf to its cancellation.
        await using (await Open()) { }

        var frozen = System.Diagnostics.Stopwatch.StartNew();
        await fixture.PauseAsync(ct);
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(Open);
            Assert.InRange(frozen.Elapsed.TotalSeconds, 0, 14);
        }
        finally
        {
            await fixture.UnpauseAsync(ct);
        }

        await using var back = await Open();
        Assert.Equal(System.Data.ConnectionState.Open, back.State);
    }
}
