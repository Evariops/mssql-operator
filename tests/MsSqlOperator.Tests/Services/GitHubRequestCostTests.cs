using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Services.GitHub;

namespace MsSqlOperator.Tests.Services;

/// <summary>What a source costs: the requests sent, the downloads at once and the memory held.</summary>
public class GitHubRequestCostTests
{
    private static readonly string Commit1 = new('1', 40), Commit2 = new('2', 40), Procs1 = new('a', 40), Procs2 = new('b', 40), Docs = new('d', 40);

    private static string ShaOf(string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        return Convert.ToHexStringLower(SHA1.HashData([.. Encoding.ASCII.GetBytes($"blob {bytes.Length}\0"), .. bytes]));
    }

    /// <summary>A repository: its trees by SHA (suffix <c>?recursive=1</c> for a whole one) and its blobs.
    /// Every answer carries an ETag, as GitHub's do.</summary>
    private sealed class Repository : HttpMessageHandler
    {
        public Dictionary<string, object[]> Trees { get; } = [];
        public Dictionary<string, string> Blobs { get; } = [];
        public Dictionary<string, object> Others { get; } = [];
        public HashSet<string> Truncated { get; } = [];
        public ConcurrentQueue<string> Requests { get; } = [];
        public ConcurrentQueue<string> Conditional { get; } = [];
        public TaskCompletionSource? Gate { get; set; }
        private int _inFlight;
        public int MaxInFlight;

        public string AddFile(string content)
        {
            Blobs[ShaOf(content)] = content;
            return ShaOf(content);
        }

        public IEnumerable<string> Blobbed => Requests.Where(r => r.StartsWith("git/blobs/", StringComparison.Ordinal));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var asked = request.RequestUri!.PathAndQuery["/repos/o/r/".Length..];
            Requests.Enqueue(asked);
            if (request.Headers.Contains("If-None-Match"))
            {
                Conditional.Enqueue(asked);
                return new(HttpStatusCode.NotModified);
            }

            if (asked.StartsWith("git/blobs/", StringComparison.Ordinal))
            {
                var now = Interlocked.Increment(ref _inFlight);
                lock (Blobs)
                    MaxInFlight = Math.Max(MaxInFlight, now);
                if (Gate is not null)
                    await Gate.Task.WaitAsync(cancellationToken);
                Interlocked.Decrement(ref _inFlight);
                return Answer(new ByteArrayContent(Encoding.UTF8.GetBytes(Blobs[asked["git/blobs/".Length..]])));
            }
            if (asked.StartsWith("git/trees/", StringComparison.Ordinal) && Trees.TryGetValue(asked["git/trees/".Length..], out var tree))
                return Answer(new StringContent(JsonSerializer.Serialize(new { truncated = Truncated.Contains(asked["git/trees/".Length..]), tree })));
            return Others.TryGetValue(asked, out var other)
                ? Answer(new StringContent(JsonSerializer.Serialize(other)))
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Answer(HttpContent content)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v1\"");
            return response;
        }
    }

    private static object File(string path, string sha, long size = 1) => new { path, type = "blob", sha, size };
    private static object Directory(string path, string sha) => new { path, type = "tree", sha };

    private static GitHubSourceSpec Paths(params string[] paths)
        => new() { Repository = "o/r", Paths = [.. paths.Select(p => new GitHubPathSpec { Path = p })] };

    private static GitHubSourceSpec Everything => new() { Repository = "o/r", Include = ["**"] };

    [Fact]
    public async Task ExplicitPaths_ListOnlyTheirDirectories_AndANewCommitOnlyWhatChanged()
    {
        var repository = new Repository();
        string a = repository.AddFile("a"), b = repository.AddFile("b"), b2 = repository.AddFile("b2");
        // The whole tree is too large for GitHub to list.
        repository.Trees[$"{Commit1}?recursive=1"] = [];
        repository.Truncated.Add($"{Commit1}?recursive=1");
        repository.Trees[Commit1] = [Directory("db", Procs1), Directory("docs", Docs), File("root.txt", a)];
        repository.Trees[Procs1] = [File("a.sql", a), File("b.sql", b)];
        repository.Trees[Commit2] = [Directory("db", Procs2), Directory("docs", Docs), File("root.txt", a)];
        repository.Trees[Procs2] = [File("a.sql", a), File("b.sql", b2)];
        var fetcher = new GitHubContentFetcher(new HttpClient(repository));

        var first = await fetcher.FetchFilesAsync(Paths("db/a.sql", "db/b.sql", "root.txt"), Commit1, "t");

        Assert.Equal([("db/a.sql", "a"), ("db/b.sql", "b"), ("root.txt", "a")], first);
        Assert.Equal([$"git/trees/{Commit1}", $"git/trees/{Procs1}"], repository.Requests.Except(repository.Blobbed));

        // Nothing changed: no request at all.
        repository.Requests.Clear();
        await fetcher.FetchFilesAsync(Paths("db/a.sql", "db/b.sql", "root.txt"), Commit1, "t");
        Assert.Empty(repository.Requests);

        await fetcher.FetchFilesAsync(Paths("db/a.sql", "db/b.sql", "root.txt"), Commit2, "t");
        Assert.Equal([$"git/trees/{Commit2}", $"git/trees/{Procs2}", $"git/blobs/{b2}"], repository.Requests);
        Assert.Empty(repository.Conditional); // what a SHA names never changes
    }

    [Theory]
    [InlineData("db")]
    [InlineData("db/")]
    [InlineData("db/none.sql")]
    [InlineData("root.txt/a.sql")]
    [InlineData("none/a.sql")]
    public async Task ExplicitPath_ThatNamesNoFile_IsNotFound(string path)
    {
        var repository = new Repository();
        var a = repository.AddFile("a");
        repository.Trees[Commit1] = [Directory("db", Procs1), File("root.txt", a)];
        repository.Trees[Procs1] = [File("a.sql", a)];

        var error = await Assert.ThrowsAsync<GitHubFetchException>(
            () => new GitHubContentFetcher(new HttpClient(repository)).FetchFilesAsync(Paths(path), Commit1, null));

        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
        Assert.Contains($"File '{path}' not found", error.Message);
    }

    [Fact]
    public async Task ExplicitPath_ListedWithAToken_IsNotServedWithoutIt()
    {
        var repository = new Repository();
        repository.Trees[Commit1] = [Directory("db", Procs1)];
        repository.Trees[Procs1] = [File("a.sql", repository.AddFile("a"))];
        using var cache = new GitHubContentCache();
        await new GitHubContentFetcher(new HttpClient(repository), cache).FetchFilesAsync(Paths("db/a.sql"), Commit1, "tenant-a");

        // Without access, GitHub answers 404 for every tree.
        repository.Trees.Clear();
        await Assert.ThrowsAsync<GitHubFetchException>(
            () => new GitHubContentFetcher(new HttpClient(repository), cache).FetchFilesAsync(Paths("db/a.sql"), Commit1, "tenant-b"));
    }

    [Fact]
    public async Task Files_AreDownloadedTogether_WithinTheLimit_AndKeepTheirOrder()
    {
        var repository = new Repository { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var names = Enumerable.Range(0, 40).Select(i => $"p{i:00}").ToList();
        repository.Trees[$"{Commit1}?recursive=1"] = [.. names.Select(n => File($"{n}.sql", repository.AddFile(n))), File("readme.md", ShaOf("x"))];

        var fetch = new GitHubContentFetcher(new HttpClient(repository)).FetchFilesAsync(Everything, Commit1, null);
        while (repository.Blobbed.Count() < GitHubContentFetcher.MaxParallelDownloads)
            await Task.Yield();
        repository.Gate.SetResult();
        var files = await fetch;

        Assert.Equal(names.Select(n => ($"{n}.sql", n)), files);
        Assert.Equal(GitHubContentFetcher.MaxParallelDownloads, repository.MaxInFlight);
    }

    [Fact]
    public async Task SelectionTooLarge_IsRefusedBeforeAnyDownload()
    {
        var repository = new Repository();
        repository.Trees[$"{Commit1}?recursive=1"] =
            [File("a.sql", repository.AddFile("a"), 20 << 20), File("b.sql", repository.AddFile("b"), 20 << 20)];

        var error = await Assert.ThrowsAsync<GitHubFetchException>(
            () => new GitHubContentFetcher(new HttpClient(repository)).FetchFilesAsync(Everything, Commit1, null));

        Assert.Contains("40 MB; at most 32 MB", error.Message);
        Assert.Empty(repository.Blobbed);
    }

    [Fact]
    public async Task AnswerLargerThanTheClientAccepts_IsATypedError()
    {
        var repository = new Repository();
        repository.Trees[$"{Commit1}?recursive=1"] = [File("a.sql", repository.AddFile(new string('a', 5000)))];
        using var client = new HttpClient(repository) { MaxResponseContentBufferSize = 4096 };

        var error = await Assert.ThrowsAsync<GitHubFetchException>(
            () => new GitHubContentFetcher(client).FetchFilesAsync(Everything, Commit1, null));

        Assert.Contains("4096", error.Message);
    }

    [Fact]
    public async Task Cache_IsBoundedInBytes_AndContentsDoNotPushTheETagsOut()
    {
        var repository = new Repository();
        repository.Others["releases?per_page=100&page=1"] = new[] { new { tag_name = "v1", draft = false } };
        using var cache = new GitHubContentCache();
        var fetcher = new GitHubContentFetcher(new HttpClient(repository), cache);
        Assert.Equal("v1", await fetcher.GetLatestReleaseTagAsync("o/r", null, "t"));

        for (var i = 0; i < 80; i++)
            cache.KeepBlob($"{i:x40}", new string('x', 500_000)); // 1 MB each in memory

        Assert.InRange(cache.ContentBytes, 1, GitHubContentCache.MaxContentBytes);
        Assert.Equal("v1", await fetcher.GetLatestReleaseTagAsync("o/r", null, "t"));
        Assert.Single(repository.Conditional);
    }

    [Fact]
    public async Task LatestRelease_IsSearchedBeyondTheFirstPage()
    {
        var repository = new Repository();
        repository.Others["releases?per_page=100&page=1"] = Enumerable.Range(0, 100).Select(i => new { tag_name = $"app-{i}", draft = false });
        repository.Others["releases?per_page=100&page=2"] = new[] { new { tag_name = "db-3", draft = true }, new { tag_name = "db-2", draft = false } };
        var fetcher = new GitHubContentFetcher(new HttpClient(repository));

        Assert.Equal("db-2", await fetcher.GetLatestReleaseTagAsync("o/r", "db-*", null));
        Assert.Null(await fetcher.GetLatestReleaseTagAsync("o/r", "none-*", null));
        repository.Requests.Clear();
        Assert.Equal("app-0", await fetcher.GetLatestReleaseTagAsync("o/r", null, null));
        Assert.Single(repository.Requests); // the first page is enough
    }
}
