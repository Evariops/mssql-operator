using System.Text.RegularExpressions;

namespace MsSqlOperator.ClusterQa.Infrastructure;

/// <summary>
/// What the in-cluster writer (<c>assets/probe.yaml</c>) saw of a failover: its log says which writes were
/// acknowledged and which failed, and the rows of <c>dbo.HaProbe</c> say when each of them committed.
/// </summary>
public sealed class WriteProbe(AgQaEnvironment env)
{
    /// <summary>The clock of a replica, the one the rows are stamped with.</summary>
    public Task<string> ServerTimeAsync(string pod)
        => env.ScalarAsync(pod, "SELECT CONVERT(varchar(27), SYSUTCDATETIME(), 126);");

    /// <summary>Waits for a write to fail. False: the writes went on.</summary>
    public async Task<bool> WaitForInterruptionAsync(TimeSpan timeout)
    {
        var before = Attempts(await env.ProbeLogsAsync(1)).Select(a => a.Seq).DefaultIfEmpty().Max();
        return await PollAsync(timeout, attempts => attempts.Any(a => a.Seq > before && !a.Ok));
    }

    /// <summary>Waits until the last ten writes were all acknowledged.</summary>
    public Task<bool> WaitForWritesAsync(TimeSpan timeout)
        => PollAsync(timeout, attempts => attempts.Count >= 10 && attempts.TakeLast(10).All(a => a.Ok));

    /// <summary>
    /// No write acknowledged to the client may be missing from the table <paramref name="pod"/> serves.
    /// Compared as sets: a count over the range was thrown off by writes the probe saw fail but that
    /// committed, and by Seqs repeated across probe pods.
    /// </summary>
    public async Task AssertNoCommittedWriteLostAsync(string pod, string scenario)
    {
        var okSeqs = Attempts(await env.ProbeLogsAsync()).Where(a => a.Ok).Select(a => a.Seq).ToList();
        Assert.NotEmpty(okSeqs);
        var rows = await env.ScalarAsync(pod,
            $"SELECT Seq FROM dbo.HaProbe WHERE Seq BETWEEN {okSeqs.Min()} AND {okSeqs.Max()};");
        var present = rows.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(int.Parse)
            .ToHashSet();
        var missing = okSeqs.Distinct().Where(s => !present.Contains(s)).Order().ToList();

        // A failure here must be diagnosable after the namespace is gone: which writes, and whether
        // the logs mixed several probe pods (their Seqs overlap).
        var probePods = (await env.Kubectl.RunAsync(default, "-n", env.Namespace, "get", "pods", "-l", "app=ha-probe", "-o", "name"))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
        Assert.True(missing.Count == 0,
            $"{scenario}: no acknowledged write may be lost: {missing.Count} missing " +
            $"({string.Join(",", missing.Take(20))}); {okSeqs.Count} acknowledged ({okSeqs.Distinct().Count()} distinct); " +
            $"{probePods} probe pod(s)");
    }

    /// <summary>The longest interval between two committed writes since <paramref name="since"/>
    /// (<see cref="ServerTimeAsync"/>), as the clients saw it: the writer may be the same before and
    /// after, when the primary comes back before a failover.</summary>
    public async Task<double> LongestGapSecondsAsync(string pod, string since)
    {
        var ms = await env.ScalarAsync(pod, $"""
            SELECT ISNULL(MAX(DATEDIFF(MILLISECOND, prevTs, Ts)), 0)
            FROM (SELECT Ts, LAG(Ts) OVER (ORDER BY Ts) prevTs FROM dbo.HaProbe WHERE Ts >= '{since}') x;
            """);
        return int.Parse(ms) / 1000.0;
    }

    private async Task<bool> PollAsync(TimeSpan timeout, Func<IReadOnlyList<(int Seq, bool Ok)>, bool> condition)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition(Attempts(await env.ProbeLogsAsync(200)))) return true;
            await Task.Delay(TimeSpan.FromSeconds(1));
        }
        return false;
    }

    private static IReadOnlyList<(int Seq, bool Ok)> Attempts(string logs) =>
        Regex.Matches(logs, @"^(OK|FAIL) (\d+)", RegexOptions.Multiline)
            .Select(m => (int.Parse(m.Groups[2].Value), m.Groups[1].Value == "OK"))
            .ToList();
}
