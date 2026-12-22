using System.Text.RegularExpressions;

namespace MsSqlOperator.Tests.Governance;

/// <summary>
/// The API server skips the validating webhooks when an update leaves the spec as it was
/// (<c>matchConditions</c> in the chart). That is only right while the validators judge the spec alone:
/// one that started to check an annotation or a label would silently not run when only those change.
/// </summary>
public partial class WebhookMatchConditionTests
{
    [Fact]
    public void Validators_JudgeTheSpec_AndNoOtherMetadata()
    {
        var sources = Directory.GetFiles(Path.Combine(RepoRoot(), "src", "MsSqlOperator", "Validators"), "*.cs");
        Assert.NotEmpty(sources);

        var others = sources
            .SelectMany(f => Metadata().Matches(File.ReadAllText(f)).Select(m => (File: Path.GetFileName(f), Use: m.Value)))
            // The identity of the object, which no update changes.
            .Where(u => !Identity().IsMatch(u.Use))
            // The approval of a downgrade, only read to compare the versions of the old and new specs.
            .Where(u => u.Use != "IsDowngradeApproved(entity.Metadata?.Annotations")
            .ToList();

        Assert.True(others.Count == 0,
            $"validators read metadata the webhook does not call them for: {string.Join(", ", others)}. " +
            "Review matchConditions in charts/mssql-operator/templates/webhook.yaml.");
    }

    [Fact]
    public void TheCondition_LetsNoWrittenSpecThrough_WhoeverWritesIt()
    {
        var webhook = File.ReadAllText(Path.Combine(RepoRoot(), "charts", "mssql-operator", "templates", "webhook.yaml"));

        var condition = Regex.Replace(Assert.Single(Condition().Matches(webhook)).Groups[1].Value, @"\s+", " ").Trim();

        Assert.Equal("request.operation == \"CREATE\" || has(object.spec) != has(oldObject.spec) " +
                     "|| (has(object.spec) && object.spec != oldObject.spec)", condition);
    }

    [GeneratedRegex(@"(?:\w+\()?\w+\.Metadata\??\.\w+")]
    private static partial Regex Metadata();

    [GeneratedRegex(@"\.Metadata\??\.(?:Name|NamespaceProperty|Uid)$")]
    private static partial Regex Identity();

    [GeneratedRegex(@"expression: >-\n((?: {10}.*\n)+)")]
    private static partial Regex Condition();

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MsSqlOperator.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
