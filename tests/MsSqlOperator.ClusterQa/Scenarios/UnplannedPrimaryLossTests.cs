using MsSqlOperator.ClusterQa.Infrastructure;

namespace MsSqlOperator.ClusterQa.Scenarios;

/// <summary>
/// The primary is lost without notice, under a write load: its pod is killed, its process frozen, or its
/// network cut. The writes must come back within the bound of the scenario (<see cref="QaConfig"/>), and
/// no write acknowledged to a client may be missing afterwards. Whether the operator failed over or the
/// primary came back first is not the point: the clients only see the interruption.
/// </summary>
[Collection(AgQaCollection.Name)]
public sealed class UnplannedPrimaryLossTests(AgQaEnvironment env)
{
    private const string IsolationPolicy = "qa-isolate-primary";

    /// <summary>The two processes of SQL Server: the watchdog and the engine it started.</summary>
    private const string SqlServerPids = "$(pgrep -x sqlservr)";

    [ClusterFact]
    public Task Primary_Pod_Killed()
        => LoseThePrimaryAsync("primary pod killed", QaConfig.MaxPodKilledGapSeconds,
            primary => env.Kubectl.DeletePodAsync(primary, now: true));

    [ClusterFact]
    public Task Primary_Process_Frozen()
        => LoseThePrimaryAsync("primary process frozen", QaConfig.MaxFrozenGapSeconds,
            primary => SignalSqlServerAsync(primary, "STOP"),
            // The failover replaces the frozen pod. This is for the run where it did not.
            async primary =>
            {
                try { await SignalSqlServerAsync(primary, "CONT"); }
                catch (KubectlException) { /* the pod is being replaced */ }
            });

    [ClusterFact]
    public Task Primary_Isolated()
        => LoseThePrimaryAsync("primary isolated", QaConfig.MaxIsolatedGapSeconds,
            // By pod name, so the replacement of the pod is isolated too, like the pods of a cut-off node.
            primary => env.Kubectl.ApplyAsync($$"""
                apiVersion: networking.k8s.io/v1
                kind: NetworkPolicy
                metadata: { name: {{IsolationPolicy}}, namespace: {{env.Namespace}} }
                spec:
                  podSelector: { matchLabels: { statefulset.kubernetes.io/pod-name: {{primary}} } }
                  policyTypes: [Ingress, Egress]
                """),
            _ => env.Kubectl.RunAsync(default, "-n", env.Namespace, "delete", "networkpolicy", IsolationPolicy, "--ignore-not-found"),
            // Without this, the scenario would report a perfect failover where nothing was cut.
            skipIfUninterrupted: "the writes went on: the CNI of the cluster does not enforce NetworkPolicy");

    private async Task LoseThePrimaryAsync(
        string scenario, int maxGapSeconds, Func<string, Task> lose, Func<string, Task>? restore = null, string? skipIfUninterrupted = null)
    {
        await env.WaitForHealthyAsync(TimeSpan.FromMinutes(10));
        await using var load = await env.StartLoadAsync();
        var primary = await env.PrimaryAsync();
        var since = await env.Probe.ServerTimeAsync(primary);

        try
        {
            await lose(primary);
            var interrupted = await env.Probe.WaitForInterruptionAsync(TimeSpan.FromMinutes(1));
            if (!interrupted && skipIfUninterrupted is not null)
                Assert.Skip(skipIfUninterrupted);
            Assert.True(interrupted, $"{scenario}: the writes went on, the primary {primary} was not lost");
            Assert.True(await env.Probe.WaitForWritesAsync(TimeSpan.FromMinutes(10)), $"{scenario}: the writes did not come back within 10 minutes");
        }
        finally
        {
            if (restore is not null)
                await restore(primary);
        }

        // Checked once the lost replica is back: its return must not cost a write either.
        await env.WaitForHealthyAsync(TimeSpan.FromMinutes(15));
        var writer = await env.PrimaryAsync();
        await env.Probe.AssertNoCommittedWriteLostAsync(writer, $"{scenario} ({primary}, now {writer})");
        var gapSeconds = await env.Probe.LongestGapSecondsAsync(writer, since);
        Assert.True(gapSeconds <= maxGapSeconds,
            $"{scenario} ({primary}, now {writer}): writes stopped for {gapSeconds:F1} s, more than the {maxGapSeconds} s allowed");
    }

    private Task SignalSqlServerAsync(string pod, string signal)
        => env.Kubectl.RunAsync(default, "-n", env.Namespace, "exec", pod, "-c", "mssql", "--",
            "/bin/bash", "-c", $"kill -{signal} {SqlServerPids}");
}
