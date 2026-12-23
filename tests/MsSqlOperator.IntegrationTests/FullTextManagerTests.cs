using Microsoft.Extensions.Logging;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.IntegrationTests;

[Collection(SqlServerCollection.Name)]
public class FullTextManagerTests(SqlServerFixture fixture)
{
    [Fact]
    public async Task InstanceWithoutThePackage_IsNotInstalled_WithoutAnError()
    {
        // The default image. An error would give the same answer: it is logged, and none is expected.
        await using var connection = await fixture.CreateConnectionAsync();
        var log = new Errors();

        var status = await new FullTextManager(log).GetStatusAsync(connection, TestContext.Current.CancellationToken);

        Assert.Same(FullTextStatusInfo.NotInstalled, status);
        Assert.Empty(log.Seen);
    }

    private sealed class Errors : ILogger<FullTextManager>
    {
        public List<Exception> Seen { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception is not null)
                Seen.Add(exception);
        }
    }
}
