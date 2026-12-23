using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MsSqlOperator.Services.Metrics;

namespace MsSqlOperator.Tests.Operator;

/// <summary>
/// The page Prometheus reads, scraped over HTTP. An exporter built for another SDK answered 200 with an
/// empty body as soon as one <c>double</c> was recorded: no alert of the chart could fire, and nothing
/// said so.
/// </summary>
public sealed partial class MetricsExportTests : IAsyncLifetime
{
    // The meters of the tests running in parallel have the same name: every series asserted here
    // carries a namespace of its own.
    private readonly string _ns = $"metrics-{Guid.NewGuid():N}";
    private readonly OperatorMetrics _metrics = new();
    private readonly HttpClient _http = new();
    private WebApplication _app = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddOpenTelemetry().WithMetrics(m => m.AddOperatorMetrics(breakout: false));
        // Each scrape of a test reads the current values, not the response of the previous one.
        builder.Services.Configure<OpenTelemetry.Exporter.PrometheusAspNetCoreOptions>(o => o.ScrapeResponseCacheDurationMilliseconds = 0);
        _app = builder.Build();
        _app.MapPrometheusScrapingEndpoint();
        await _app.StartAsync();
        _http.BaseAddress = new Uri(_app.Urls.Single());
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
        _metrics.Dispose();
    }

    private async Task<string> ScrapeAsync(string? accept = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/metrics");
        if (accept is not null)
            request.Headers.TryAddWithoutValidation("Accept", accept);
        using var response = await _http.SendAsync(request, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    private async Task<List<string>> SeriesAsync(string name)
        => [.. (await ScrapeAsync()).Split('\n').Where(l => l.StartsWith(name, StringComparison.Ordinal) && l.Contains($"\"{_ns}\""))];

    /// <summary>One value of every instrument the alerts and the dashboard read.</summary>
    private void RecordEverything()
    {
        _metrics.RecordReconciliation("SqlInstance", 0.1, success: false);
        _metrics.RegisterQueue("SqlInstance", () => 1, () => 2.5);
        _metrics.RegisterInFlight("SqlInstance", () => 1.5);
        _metrics.RecordLastSuccess("SqlInstance", _ns, "sql");
        _metrics.SetLeader(true);
        _metrics.SourceEvent("Pod", 0.2);
        _metrics.SourceLost("Pod", "error");
        _metrics.AgHealthChecked(_ns, "ag", 3);
        _metrics.SetOperationsInProgress(_ns, "ag", new Dictionary<string, DateTimeOffset> { ["failover"] = DateTimeOffset.UtcNow });
        _metrics.AgHeartbeat(_ns, "ag", 0.1, ok: false);
        _metrics.SetSyncedSecondaries(_ns, "ag", 2);
        _metrics.WatchdogRan(_ns, "ag", "ag-0", DateTimeOffset.UtcNow);
        _metrics.WatchdogRan(_ns, "ag", "ag-2", DateTimeOffset.UtcNow);
        _metrics.SetReplicaLag(_ns, "ag", "ag-2", 1, 1);
        _metrics.ActuationDecision("Destructive", "RequiresApproval");
        _metrics.WriteDropped("Event", "Normal");
        _metrics.RecordAgHealthCheckDuration(_ns, "ag", 0.12);
        _metrics.RecordFailoverWritePause(_ns, "ag", "PlannedFailover", 1.5);
        _metrics.SetAgReplicaGauges(_ns, "ag", 3, 2, 1, 1);
        _metrics.SetRollingUpdateInProgress(_ns, "ag", true);
        _metrics.SetNeedsAttention("SqlAvailabilityGroup", _ns, "ag", required: true);
        _metrics.SetMaintenanceInProgress("SqlAvailabilityGroup", _ns, "ag", inProgress: true);
    }

    // What Prometheus 2 and 3 ask for.
    [Theory]
    [InlineData("application/openmetrics-text;version=1.0.0;q=0.5,text/plain;version=0.0.4;q=0.3,*/*;q=0.2")]
    [InlineData("application/openmetrics-text;version=1.0.0;escaping=allow-utf-8;q=0.6,application/openmetrics-text;version=0.0.1;q=0.5,text/plain;version=1.0.0;escaping=allow-utf-8;q=0.4,text/plain;version=0.0.4;q=0.3,*/*;q=0.2")]
    public async Task EverySeriesOfTheAlertsAndOfTheDashboard_IsExported(string accept)
    {
        RecordEverything();

        var exported = (await ScrapeAsync(accept)).Split('\n').Where(l => l.Length > 0 && l[0] != '#')
            .Select(l => l[..l.AsSpan().IndexOfAny('{', ' ')]).ToHashSet(StringComparer.Ordinal);

        var root = FindRepoRoot();
        var read = new[] { "charts/mssql-operator/templates/prometheusrule.yaml", "docs/observability/grafana-dashboard.json" }
            .SelectMany(f => SeriesNames().Matches(File.ReadAllText(Path.Combine(root, f))).Select(m => m.Value))
            .Distinct().Order(StringComparer.Ordinal).ToList();
        Assert.True(read.Count > 8, "no series name found in the alerts and the dashboard");
        Assert.Empty(read.Except(exported));
        Assert.Contains("dotnet_gc_collections_total", exported);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MsSqlOperator.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    [GeneratedRegex(@"\bmssqloperator_[a-z0-9_]+")]
    private static partial Regex SeriesNames();

    [Fact]
    public async Task ADeletedAvailabilityGroup_LeavesNoSeries()
    {
        RecordEverything();
        Assert.Single(await SeriesAsync("mssqloperator_ag_last_health_check_timestamp_seconds"));

        _metrics.ForgetResource("SqlAvailabilityGroup", _ns, "ag");
        _metrics.ForgetResource("SqlInstance", _ns, "sql");

        // The counters and the histograms are cumulative by nature, and no alert reads their age.
        var left = (await ScrapeAsync()).Split('\n').Where(l => l.Contains($"\"{_ns}\"")
            && !l.StartsWith("mssqloperator_ag_heartbeat", StringComparison.Ordinal)
            && !l.StartsWith("mssqloperator_ag_health_check_duration", StringComparison.Ordinal)
            && !l.StartsWith("mssqloperator_ag_failover_write_pause", StringComparison.Ordinal));
        Assert.Empty(left);
    }

    [Fact]
    public async Task AScaleDown_TakesTheSeriesOfTheRemovedReplicas()
    {
        RecordEverything();

        _metrics.AgHealthChecked(_ns, "ag", replicas: 2);

        Assert.Contains("replica=\"ag-0\"", Assert.Single(await SeriesAsync("mssqloperator_watchdog_last_run_timestamp_seconds")));
        Assert.Empty(await SeriesAsync("mssqloperator_ag_redo_queue_bytes"));

        _metrics.WatchdogOff(_ns, "ag");
        Assert.Empty(await SeriesAsync("mssqloperator_watchdog_last_run_timestamp_seconds"));
    }

    [Fact]
    public async Task OnlyTheResourcesThatNeedAttention_HaveASeries()
    {
        _metrics.SetNeedsAttention("SqlInstance", _ns, "quiet", required: false);
        _metrics.SetNeedsAttention("SqlInstance", _ns, "stuck", required: true);
        _metrics.SetMaintenanceInProgress("SqlInstance", _ns, "quiet", inProgress: false);

        var series = Assert.Single(await SeriesAsync("mssqloperator_needs_attention"));
        Assert.Contains("name=\"stuck\"", series);
        Assert.Matches(@"\} 1( |$)", series);
        Assert.Empty(await SeriesAsync("mssqloperator_maintenance_in_progress"));

        _metrics.SetNeedsAttention("SqlInstance", _ns, "stuck", required: false);
        Assert.Empty(await SeriesAsync("mssqloperator_needs_attention"));
    }

    [Fact]
    public async Task AFleetPastTheDefaultLimitOfTheSdk_KeepsEverySeries()
    {
        for (var i = 0; i < 2_500; i++)
            _metrics.RecordLastSuccess("SqlUser", _ns, $"user-{i}");

        Assert.Equal(2_500, (await SeriesAsync("mssqloperator_reconcile_last_success_timestamp_seconds")).Count);
    }

    [Fact]
    public async Task ShortDurations_FallInDifferentBuckets()
    {
        // With the default buckets of the SDK, made for milliseconds, both were in the first one (5 s).
        _metrics.RecordAgHealthCheckDuration(_ns, "ag", 0.08);
        _metrics.RecordAgHealthCheckDuration(_ns, "ag", 3);
        _metrics.RecordFailoverWritePause(_ns, "ag", "PlannedFailover", 7);

        var buckets = await SeriesAsync("mssqloperator_ag_health_check_duration_seconds_bucket");
        Assert.Contains(buckets, b => b.Contains("le=\"0.1\"") && Regex.IsMatch(b, @"\} 1( |$)"));
        Assert.Contains(buckets, b => b.Contains("le=\"2.5\"") && Regex.IsMatch(b, @"\} 1( |$)"));
        Assert.Contains(buckets, b => b.Contains("le=\"5\"") && Regex.IsMatch(b, @"\} 2( |$)"));
        Assert.Contains(await SeriesAsync("mssqloperator_ag_failover_write_pause_seconds_bucket"), b => b.Contains("le=\"7.5\""));
    }
}
