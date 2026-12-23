using MsSqlOperator.Services.Breakout;
using OpenTelemetry.Metrics;

namespace MsSqlOperator.Services.Metrics;

/// <summary>What <c>/metrics</c> exports. Program and the test that scrapes the endpoint share it: an
/// exporter that does not match the SDK answers 200 with an empty body and logs nothing.</summary>
public static class MetricsExport
{
    /// <summary>
    /// The series a per-resource gauge may export. Past the 2,000 of the SDK, the others are merged in
    /// one <c>otel_metric_overflow</c> series without a word, and a resource that was exported once
    /// keeps its place until the process ends, deleted or not. The slots are allocated up front
    /// (about 1 MB for each of these gauges).
    /// </summary>
    internal const int MaxResourceSeries = 10_000;

    public static MeterProviderBuilder AddOperatorMetrics(this MeterProviderBuilder metrics, bool breakout)
    {
        metrics
            .AddMeter(OperatorMetrics.MeterName)
            // Built into .NET: garbage collection, thread pool, lock contention; and the HTTP client,
            // which is the client of the API server.
            .AddMeter("System.Runtime", "System.Net.Http")
            .AddView(instrument => instrument.Meter.Name == OperatorMetrics.MeterName
                                   && OperatorMetrics.PerResource.Contains(instrument.Name)
                ? new MetricStreamConfiguration { CardinalityLimit = MaxResourceSeries }
                : null)
            .AddPrometheusExporter();
        if (breakout)
            metrics.AddMeter(BreakoutMetrics.MeterName);
        return metrics;
    }
}
