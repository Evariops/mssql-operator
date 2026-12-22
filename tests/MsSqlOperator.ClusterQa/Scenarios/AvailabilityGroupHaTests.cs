using MsSqlOperator.ClusterQa.Infrastructure;

namespace MsSqlOperator.ClusterQa.Scenarios;

/// <summary>
/// Live HA scenarios against the AG brought up by <see cref="AgQaEnvironment"/>. Ordered so the
/// failover scenario runs after the topology/replication invariants are confirmed.
/// </summary>
[Collection(AgQaCollection.Name)]
public sealed class AvailabilityGroupHaTests(AgQaEnvironment env)
{
    [ClusterFact]
    public async Task Ag_Is_Running_With_Exactly_One_Writer()
    {
        var primary = await env.PrimaryAsync();
        Assert.False(string.IsNullOrEmpty(primary));

        // The R/W listener must route to the confirmed primary — this is the no-interruption anchor.
        var listenerTarget = await env.ListenerTargetAsync();
        Assert.True(listenerTarget == primary, "the R/W listener Endpoints must point at the confirmed primary");

        // Exactly one pod may carry the writer label, or the listener would fan out writes (split brain).
        var writers = await env.Kubectl.RunAsync(default,
            "-n", env.Namespace, "get", "pods",
            "-l", "mssql-operator.evariops.com/listener-ready=writer", "-o", "name");
        Assert.Single(writers.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [ClusterFact]
    public async Task Database_Is_Synchronized_On_Every_Replica()
    {
        var primary = await env.PrimaryAsync();

        // A fresh row on the primary must appear on the readable secondaries (real replication, not a cache).
        var sentinel = Guid.NewGuid().ToString("N");
        await env.ScalarAsync(primary, $"INSERT dbo.Customers(Name, Email) VALUES (N'qa-{sentinel}', N'{sentinel}@qa');");

        foreach (var secondary in AgQaEnvironment.OtherReplicas(primary))
        {
            var replicated = await WaitUntilAsync(
                async () => await env.ScalarAsync(secondary, $"SELECT COUNT(*) FROM dbo.Customers WHERE Email = N'{sentinel}@qa';") == "1",
                TimeSpan.FromSeconds(30));
            Assert.True(replicated, $"a row committed on the primary must replicate to the synchronous secondary {secondary}");
        }
    }

    [ClusterFact]
    public async Task Planned_Failover_Repoints_Listener_With_No_Data_Loss_And_Bounded_Gap()
    {
        await env.WaitForHealthyAsync(TimeSpan.FromMinutes(10));
        await using var load = await env.StartLoadAsync();
        var oldPrimary = await env.PrimaryAsync();
        var newExpected = AgQaEnvironment.OtherReplicas(oldPrimary).First();
        var since = await env.Probe.ServerTimeAsync(oldPrimary);

        await env.FailoverToAsync(OrdinalOf(newExpected));

        // 1. The operator must confirm the role flip and repoint the listener.
        var flipped = await WaitUntilAsync(async () => await env.PrimaryAsync() == newExpected, TimeSpan.FromSeconds(120));
        Assert.True(flipped);
        Assert.True((await env.ListenerTargetAsync()) == newExpected, "the R/W listener must follow the new primary");

        // Let the probe accumulate writes on the new primary before we read the handoff back.
        await Task.Delay(TimeSpan.FromSeconds(5));

        // 2. No committed write may be lost (synchronous commit ⇒ zero data loss). Every Seq the probe
        //    logged as committed (OK) must be present in the table that the new primary now serves.
        await env.Probe.AssertNoCommittedWriteLostAsync(newExpected, $"planned failover {oldPrimary} -> {newExpected}");

        // 3. The write interruption must be bounded.
        var gapSeconds = await env.Probe.LongestGapSecondsAsync(newExpected, since);
        Assert.True(gapSeconds <= QaConfig.MaxPlannedFailoverGapSeconds,
            $"planned failover {oldPrimary} -> {newExpected}: writes stopped for {gapSeconds:F1} s, more than " +
            $"the {QaConfig.MaxPlannedFailoverGapSeconds} s allowed");
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private static int OrdinalOf(string podName) => int.Parse(podName[(podName.LastIndexOf('-') + 1)..]);

    private static async Task<bool> WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return true;
            await Task.Delay(TimeSpan.FromSeconds(3));
        }
        return false;
    }
}
