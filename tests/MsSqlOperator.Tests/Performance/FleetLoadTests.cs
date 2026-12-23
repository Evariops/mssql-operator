using System.Collections.Concurrent;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Operator.Registration;
using MsSqlOperator.Operator.Runtime;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Performance;

/// <summary>
/// A fleet of availability groups on the real queue, with the workers the operator runs by default, in
/// virtual time: does each health check keep its cadence, and does an incident wait behind the fleet?
/// </summary>
public class FleetLoadTests
{
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan HealthyPass = TimeSpan.FromMilliseconds(100);
    /// <summary>A pass over an AG whose primary is silent: the connection timeout of its probe.</summary>
    private static readonly TimeSpan SilentPass = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(10, 1)]
    [InlineData(100, 10)]
    [InlineData(500, 10)]
    public async Task TheHealthChecks_KeepTheirCadence_AndAnIncidentIsServedAtOnce(int fleet, int withoutPrimary)
    {
        var clock = new FakeTimeProvider();
        using var queue = new WorkQueue(clock, OperatorOptions.MaxBackoffFor(nameof(SqlAvailabilityGroup)));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var due = new ConcurrentDictionary<string, DateTimeOffset>();
        var late = new ConcurrentBag<(bool Incident, TimeSpan By)>();
        var passing = 0;

        async Task WorkAsync()
        {
            while (true)
            {
                var key = await queue.GetAsync(stop.Token);
                var started = clock.GetUtcNow();
                var incident = int.Parse(key) < withoutPrimary;
                late.Add((incident, started - due[key]));
                var pass = Task.Delay(incident ? SilentPass : HealthyPass, clock, stop.Token);
                Interlocked.Increment(ref passing);
                await pass;

                // As EntityRuntime: an interval counts from the start of the pass, an urgent delay from its end.
                var now = clock.GetUtcNow();
                var delay = incident
                    ? TimeSpan.FromSeconds(1)
                    : EntityRuntime<SqlAvailabilityGroup>.RemainingInterval(Interval, now - started);
                due[key] = now + delay;
                queue.AddAfter(key, delay, urgent: incident);
                queue.Done(key, resetBackoff: true);
                Interlocked.Decrement(ref passing);
            }
        }

        // The fleet is spread over the interval, as it is after its first minute.
        for (var i = 0; i < fleet; i++)
        {
            var delay = Interval * i / fleet + Step;
            due[$"{i}"] = clock.GetUtcNow() + delay;
            queue.AddAfter($"{i}", delay, urgent: i < withoutPrimary);
        }
        var workerCount = new OperatorOptions().WorkerCountFor(nameof(SqlAvailabilityGroup));
        var workers = Enumerable.Range(0, workerCount).Select(_ => WorkAsync()).ToList();

        // Every worker waits, for a pass to end or for a key: the clock can move on.
        bool Settled() => Volatile.Read(ref passing) is var busy && (busy == workerCount || (queue.Depth == 0 && queue.ScheduledCount + busy == fleet));
        for (var elapsed = TimeSpan.Zero; elapsed < TimeSpan.FromMinutes(1); elapsed += Step)
        {
            clock.Advance(Step);
            Assert.True(SpinWait.SpinUntil(Settled, TimeSpan.FromSeconds(10)), $"{queue.Depth} keys ready, {passing} passes after {elapsed}");
        }
        await stop.CancelAsync();
        await Task.WhenAll(workers.Select(w => w.ContinueWith(_ => { }, TaskScheduler.Default)));

        Assert.InRange(late.Count(p => !p.Incident), (fleet - withoutPrimary) * 5, int.MaxValue);
        // Two steps of the clock are the resolution of this test.
        Assert.InRange(late.Where(p => !p.Incident).Max(p => p.By), TimeSpan.Zero, TimeSpan.FromSeconds(1));
        Assert.InRange(late.Where(p => p.Incident).Max(p => p.By), TimeSpan.Zero, TimeSpan.FromMilliseconds(200));
    }
}
