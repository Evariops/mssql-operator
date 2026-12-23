using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.IntegrationTests;

[Collection(SqlServerCollection.Name)]
public class SqlInstanceProbeTests(SqlServerFixture fixture)
{
    [Fact]
    public async Task Facts_AreWhatTheirOwnersReadOneByOne()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        var configured = await new SqlServerManager().GetConfigAsync(connection, SpConfigure.MemoryOptions, CancellationToken.None);

        var facts = await new SqlInstanceProbe().ReadFactsAsync(connection, CancellationToken.None);

        Assert.Equal(configured["max server memory (MB)"].InUse, facts.MaxServerMemoryMb);
        Assert.Equal(configured["min server memory (MB)"].InUse, facts.MinServerMemoryMb);
        Assert.NotNull(facts.SmkModifiedAt);
    }
}
