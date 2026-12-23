using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MsSqlOperator.Services.Breakout;
using MsSqlOperator.Tests.Fakes;
using MsSqlOperator.Tests.Operator;

namespace MsSqlOperator.Tests.Services;

/// <summary>The leadership of the breakout, over the real client library.</summary>
public class FailoverBreakoutElectionTests
{
    private sealed class Journal : ILogger<FailoverBreakoutService>
    {
        public readonly ConcurrentQueue<string> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Enqueue(formatter(state, exception));
    }

    [Fact]
    public async Task ARefusedConnection_DoesNotEndTheLeadership()
    {
        const string lease = "apis/coordination.k8s.io/v1/namespaces/ops/leases/breakout";
        var api = new FakeApiServer();
        var journal = new Journal();
        var renewals = 0;
        api.Intercept = r =>
        {
            if (r.Method != "PUT" || r.Path != lease)
                return null;
            // The second renewal, an API server that restarts in the middle of an incident.
            return Interlocked.Increment(ref renewals) == 2 ? throw new HttpRequestException("Connection refused") : null;
        };
        var options = new BreakoutOptions
        {
            BlacklistConfigMapNamespace = "ops",
            LeaseName = "breakout",
            LeaseDurationSeconds = 10,
            LeaseRenewDeadlineSeconds = 5,
            LeaseRetryPeriodSeconds = 1,
        };
        using var service = new FailoverBreakoutService(journal, new FakeKubernetesClient(), new FakeFencingDriver(), new FakeBlacklistManager(),
            new FakeEventPublisher(), new BreakoutMetrics(), Options.Create(options), TimeProvider.System, api.Client);

        await service.StartAsync(TestContext.Current.CancellationToken);
        await Eventually.True(() => Volatile.Read(ref renewals) >= 3);

        Assert.Single(journal.Lines, l => l.Contains("acquired leadership"));
        Assert.DoesNotContain(journal.Lines, l => l.Contains("lost leadership"));
        await service.StopAsync(CancellationToken.None);
    }
}
