using MsSqlOperator.Services.GitHub;

namespace MsSqlOperator.Tests.Services;

public class GitHubContentFetcherTests
{
    private static bool GlobMatch(string path, string pattern) => GitHubContentFetcher.BuildGlobRegex(pattern).IsMatch(path);

    [Fact]
    public void GlobMatch_SimpleWildcard_MatchesSqlFiles()
    {
        Assert.True(GlobMatch("usp_GetCustomers.sql", "*.sql"));
        Assert.False(GlobMatch("usp_GetCustomers.cs", "*.sql"));
    }

    [Fact]
    public void GlobMatch_DoubleStarWildcard_MatchesNestedPaths()
    {
        Assert.True(GlobMatch("src/db/procedures/usp_Test.sql", "**/*.sql"));
        Assert.False(GlobMatch("src/db/procedures/usp_Test.cs", "**/*.sql"));
    }

    [Fact]
    public void GlobMatch_ExactMatch_Works()
    {
        Assert.True(GlobMatch("init.sql", "init.sql"));
        Assert.False(GlobMatch("other.sql", "init.sql"));
    }
}
