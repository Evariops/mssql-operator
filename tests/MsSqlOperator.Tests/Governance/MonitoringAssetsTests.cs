using System.Diagnostics.Metrics;
using System.Text.RegularExpressions;
using MsSqlOperator.Services.Metrics;

namespace MsSqlOperator.Tests.Governance;

/// <summary>
/// The alerts of the chart and the Grafana dashboard only query metrics the operator has: a renamed
/// instrument would leave an alert that never fires, without any error.
/// </summary>
public partial class MonitoringAssetsTests
{
    [Theory]
    [InlineData("charts/mssql-operator/templates/prometheusrule.yaml")]
    [InlineData("docs/observability/grafana-dashboard.json")]
    public void EveryMetricQueried_IsExported(string file)
    {
        var exported = ExportedNames();
        var queried = MetricName().Matches(File.ReadAllText(Path.Combine(RepoRoot(), file)))
            .Select(m => m.Value)
            .ToHashSet();

        Assert.NotEmpty(queried);
        Assert.Empty(queried.Except(exported));
    }

    /// <summary>The names in the Prometheus format: dots become underscores, the unit is appended, a
    /// counter ends with <c>_total</c> and a histogram has three series.</summary>
    private static HashSet<string> ExportedNames()
    {
        var names = new HashSet<string>();
        using var metrics = new OperatorMetrics();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, _) =>
        {
            if (instrument.Meter.Name != OperatorMetrics.MeterName)
                return;
            var name = instrument.Name.Replace('.', '_');
            var unit = instrument.Unit switch { "s" => "_seconds", "By" => "_bytes", _ => "" };
            if (!name.EndsWith(unit, StringComparison.Ordinal))
                name += unit;
            if (instrument is Histogram<double>)
                names.UnionWith([$"{name}_bucket", $"{name}_sum", $"{name}_count"]);
            else
                names.Add(instrument is Counter<long> && !name.EndsWith("_total", StringComparison.Ordinal) ? $"{name}_total" : name);
        };
        listener.Start();
        return names;
    }

    [GeneratedRegex(@"\bmssqloperator_\w+")]
    private static partial Regex MetricName();

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MsSqlOperator.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
