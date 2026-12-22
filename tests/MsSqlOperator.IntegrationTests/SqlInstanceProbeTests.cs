using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.IntegrationTests;

[Collection(SqlServerCollection.Name)]
public class SqlInstanceProbeTests(SqlServerFixture fixture)
{
    [Fact]
    public async Task Facts_AreWhatTheirOwnersReadOneByOne()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        var configured = await new SqlServerManager().GetCurrentConfigAsync(connection);

        var facts = await new SqlInstanceProbe().ReadFactsAsync(connection, CancellationToken.None);

        Assert.Equal(configured["max server memory (MB)"], facts.MaxServerMemoryMb);
        Assert.Equal(configured["min server memory (MB)"], facts.MinServerMemoryMb);
        Assert.NotNull(facts.SmkModifiedAt);
    }
}
