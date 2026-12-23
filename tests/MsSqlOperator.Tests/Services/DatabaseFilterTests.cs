using MsSqlOperator.Entities.Common;
using MsSqlOperator.Services.Filters;

namespace MsSqlOperator.Tests.Services;

public class DatabaseFilterTests
{
    private readonly IDatabaseFilter _filter = new DatabaseFilter();

    [Fact]
    public void Apply_WithExplicitDatabases_ReturnsOnlyThoseDatabases()
    {
        var allDbs = new List<string> { "AppDb", "LogDb", "MetricsDb" };
        var result = _filter.Apply(allDbs, ["AppDb", "LogDb"], null);

        Assert.Equivalent(new[] { "AppDb", "LogDb" }, result, strict: true);
    }

    [Fact]
    public void Apply_WithNullDatabases_ReturnsAll()
    {
        var allDbs = new List<string> { "AppDb", "LogDb" };
        var result = _filter.Apply(allDbs, null, null);

        Assert.Equivalent(allDbs, result, strict: true);
    }

    [Fact]
    public void Apply_WithRegexPattern_FiltersMatching()
    {
        var allDbs = new List<string> { "App_Prod", "App_Staging", "Logs_Prod", "System" };
        var filter = new DatabaseFilterSpec { Pattern = "^App_.*" };

        var result = _filter.Apply(allDbs, null, filter);

        Assert.Equivalent(new[] { "App_Prod", "App_Staging" }, result, strict: true);
    }

    [Fact]
    public void Apply_WithExcludeList_ExcludesMatching()
    {
        var allDbs = new List<string> { "AppDb", "LogDb", "TempDb_Custom" };
        var filter = new DatabaseFilterSpec { Exclude = ["TempDb_Custom"] };

        var result = _filter.Apply(allDbs, null, filter);

        Assert.Equivalent(new[] { "AppDb", "LogDb" }, result, strict: true);
    }

    [Fact]
    public void Apply_WithIncludeAndExclude_AppliesBoth()
    {
        var allDbs = new List<string> { "App_Prod", "App_Test", "Log_Prod", "System" };
        var filter = new DatabaseFilterSpec
        {
            Pattern = "^App_.*",
            Exclude = ["App_Test"]
        };

        var result = _filter.Apply(allDbs, null, filter);

        Assert.Equivalent(new[] { "App_Prod" }, result, strict: true);
    }

    [Fact]
    public void Apply_WithEmptyDatabaseList_ReturnsEmpty()
    {
        var result = _filter.Apply([], ["AppDb"], null);

        Assert.Empty(result);
    }

    [Fact]
    public void Apply_NamesCompareWithoutCase()
    {
        List<string> databases = ["AppDb", "LogDb", "Other"];

        Assert.Equal(["AppDb"], _filter.Apply(databases, ["appdb", "APPDB", "missing"], null));
        Assert.Equal(["LogDb", "Other"], _filter.Apply(databases, null, new DatabaseFilterSpec { Exclude = ["appdb"] }));
    }

    [Fact]
    public void Apply_PatternIsBuiltOnce_AndTheCacheIsBounded()
    {
        var filter = new DatabaseFilter();
        List<string> databases = ["app_1", "legacy_app_1"];

        for (var i = 0; i < 3; i++)
            Assert.Equal(["app_1"], filter.Apply(databases, null, new DatabaseFilterSpec { Pattern = "app_.*" }));
        Assert.Equal(1, filter.CachedPatterns);

        for (var i = 0; i < 1000; i++)
            Assert.Empty(filter.Apply(databases, null, new DatabaseFilterSpec { Pattern = $"db_{i}" }));
        Assert.InRange(filter.CachedPatterns, 1, 256);
    }
}
