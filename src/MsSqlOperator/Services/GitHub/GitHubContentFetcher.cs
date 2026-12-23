using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using MsSqlOperator.Entities.Common;

namespace MsSqlOperator.Services.GitHub;

public interface IGitHubContentFetcher
{
    /// <summary>
    /// Resolves a tag to the full commit SHA it points at, following annotated tag objects.
    /// Used to pin mutable refs (tags, followLatestRelease) at reconcile time.
    /// </summary>
    Task<string> ResolveTagToCommitShaAsync(string repository, string tag, string? token, CancellationToken ct = default);

    Task<string?> GetLatestReleaseTagAsync(string repository, string? releaseFilter, string? token, CancellationToken ct = default);

    /// <summary>
    /// Fetches the selected files pinned at <paramref name="commitSha"/> (full 40-hex SHA required).
    /// The explicit paths are looked up directory by directory; only <c>include</c> lists the whole tree.
    /// Every blob is downloaded through the Blobs API (no 1 MB Contents limit) and verified against
    /// the git SHA announced by the Trees API; any mismatch throws <see cref="GitHubIntegrityException"/>.
    /// </summary>
    Task<List<(string path, string content)>> FetchFilesAsync(GitHubSourceSpec source, string commitSha, string? token, CancellationToken ct = default);
}

/// <summary>
/// A tree and a blob at a git SHA are immutable, so both are cached across passes (singleton; the
/// typed HTTP client itself is transient). Every resync used to re-download the whole tree and every
/// blob — the unauthenticated limit is 60 requests an hour. Bounded in bytes: the entries used least
/// recently leave first, which only costs a re-download.
///
/// The cache is shared by every CR of the process, so the tree — the only lookup that proves access
/// to the repository — is keyed by the credential too: a CR without access to a private repository
/// never gets the tree another CR's token fetched. Blobs stay content-addressed: they are only ever
/// looked up from a tree the caller was served.
/// </summary>
public sealed class GitHubContentCache : IDisposable
{
    internal const long MaxContentBytes = 32 << 20;
    internal const long MaxAnswerBytes = 1 << 20;

    private readonly MemoryCache _content = new(new MemoryCacheOptions { SizeLimit = MaxContentBytes, TrackStatistics = true });

    // Apart from the content, which must not push them out: an ETag spares the rate limit.
    private readonly MemoryCache _answers = new(new MemoryCacheOptions { SizeLimit = MaxAnswerBytes });

    internal long ContentBytes => _content.GetCurrentStatistics()?.CurrentEstimatedSize ?? 0;

    internal string? Blob(string sha) => _content.Get<string>($"blob:{sha.ToLowerInvariant()}");

    internal void KeepBlob(string sha, string content)
        => _content.Set($"blob:{sha.ToLowerInvariant()}", content, Sized(200 + 2L * content.Length));

    internal IReadOnlyDictionary<string, GitHubTreeEntry>? Tree(string key)
        => _content.Get<IReadOnlyDictionary<string, GitHubTreeEntry>>($"tree:{key}");

    internal void KeepTree(string key, IReadOnlyDictionary<string, GitHubTreeEntry> tree)
        => _content.Set($"tree:{key}", tree, Sized(200 + tree.Keys.Sum(path => 250 + 2L * path.Length)));

    /// <summary>What was read in the last answer of a mutable endpoint (refs, releases), and its ETag.</summary>
    internal (string ETag, List<string> Values)? Answer(string key) => _answers.Get<(string, List<string>)?>(key);

    internal void KeepAnswer(string key, string etag, List<string> values)
        => _answers.Set<(string, List<string>)?>(key, (etag, values), Sized(500 + values.Sum(value => 50 + 2L * value.Length)));

    private static MemoryCacheEntryOptions Sized(long bytes) => new() { Size = bytes };

    public void Dispose()
    {
        _content.Dispose();
        _answers.Dispose();
    }
}

/// <summary>A file, or a directory, of a tree.</summary>
internal readonly record struct GitHubTreeEntry(string Sha, bool IsFile, long Size);

public partial class GitHubContentFetcher(HttpClient httpClient, GitHubContentCache? cache = null, TimeProvider? timeProvider = null) : IGitHubContentFetcher
{
    // The clock is injected (TimeProvider.System by default) — time-dependent logic is testable.
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    private const string GitHubApiBase = "https://api.github.com";
    private const string JsonMedia = "application/vnd.github+json";
    private const string RawMedia = "application/vnd.github.raw+json";

    /// <summary>The most a response may hold, and the scripts of one source together: they are all in
    /// memory at once, in a process that also supervises the databases.</summary>
    public const int MaxBytes = 32 << 20;

    /// <summary>Downloads at once: enough for a first pass on hundreds of files to take seconds, few
    /// enough for GitHub not to throttle them.</summary>
    internal const int MaxParallelDownloads = 8;

    private const int ReleasesPerPage = 100;
    private const int MaxReleasePages = 10;

    private readonly GitHubContentCache _cache = cache ?? new GitHubContentCache();

    [GeneratedRegex("^[0-9a-f]{40}$", RegexOptions.IgnoreCase)]
    private static partial Regex FullShaRegex();

    public static bool IsFullCommitSha(string? value) => value != null && FullShaRegex().IsMatch(value);

    public async Task<List<(string path, string content)>> FetchFilesAsync(GitHubSourceSpec source, string commitSha, string? token, CancellationToken ct = default)
    {
        if (!IsFullCommitSha(commitSha))
            throw new GitHubFetchException($"GitHub source requires a full 40-hex commit SHA; got '{commitSha}'. Pin ref.sha or use a tag/followLatestRelease so the operator can resolve one.");

        var selected = new List<(string Path, GitHubTreeEntry File)>();
        if (source.Paths is { Count: > 0 })
        {
            var directories = new Dictionary<string, IReadOnlyDictionary<string, GitHubTreeEntry>>(StringComparer.Ordinal);
            foreach (var pathSpec in source.Paths)
                selected.Add((pathSpec.Path, await FindFileAsync(source.Repository, commitSha, pathSpec.Path, directories, token, ct)));
        }

        if (source.Include != null)
        {
            var includes = source.Include.ConvertAll(BuildGlobRegex);
            var excludes = source.Exclude?.ConvertAll(BuildGlobRegex) ?? [];
            foreach (var (path, file) in await ListTreeAsync(source.Repository, commitSha, recursive: true, token, ct))
                if (includes.Exists(glob => glob.IsMatch(path)) && !excludes.Exists(glob => glob.IsMatch(path)))
                    selected.Add((path, file));
        }

        var bytes = selected.Sum(s => s.File.Size);
        if (bytes > MaxBytes)
            throw new GitHubFetchException($"The {selected.Count} files selected in {source.Repository}@{commitSha} hold {bytes >> 20} MB; at most {MaxBytes >> 20} MB are read. Select fewer files.");

        var files = new (string path, string content)[selected.Count];
        await Parallel.ForAsync(0, files.Length, new ParallelOptions { MaxDegreeOfParallelism = MaxParallelDownloads, CancellationToken = ct },
            async (i, stop) => files[i] = (selected[i].Path, await FetchBlobAsync(source.Repository, selected[i].Path, selected[i].File.Sha, token, stop)));
        return [.. files];
    }

    public async Task<string> ResolveTagToCommitShaAsync(string repository, string tag, string? token, CancellationToken ct = default)
    {
        var (type, sha) = await ReadObjectAsync($"{GitHubApiBase}/repos/{repository}/git/ref/tags/{Uri.EscapeDataString(tag)}", token, ct);

        // Annotated tags point to a tag object; dereference it to the commit.
        if (type == "tag")
            (_, sha) = await ReadObjectAsync($"{GitHubApiBase}/repos/{repository}/git/tags/{sha}", token, ct);

        if (!IsFullCommitSha(sha))
            throw new GitHubFetchException($"Tag '{tag}' in {repository} resolved to non-SHA '{sha}'.");
        return sha;
    }

    public async Task<string?> GetLatestReleaseTagAsync(string repository, string? releaseFilter, string? token, CancellationToken ct = default)
    {
        var filter = releaseFilter is null ? null : BuildReleaseRegex(releaseFilter);
        for (var page = 1; page <= MaxReleasePages; page++)
        {
            // A draft keeps its place, without its tag: the page is the last one when it is not full.
            var tags = await ReadAsync($"{GitHubApiBase}/repos/{repository}/releases?per_page={ReleasesPerPage}&page={page}", token,
                releases => releases.EnumerateArray()
                    .Select(r => r.GetProperty("draft").GetBoolean() ? "" : r.GetProperty("tag_name").GetString() ?? "")
                    .ToList(), ct);
            if (tags.Find(tag => tag.Length > 0 && filter?.IsMatch(tag) != false) is { } latest)
                return latest;
            if (tags.Count < ReleasesPerPage)
                return null;
        }

        return null;
    }

    /// <summary>The file at <paramref name="path"/>, found from the root of the commit one directory
    /// after the other: the whole tree of a large repository is neither downloaded nor needed.</summary>
    /// <param name="repository">owner/repo.</param>
    /// <param name="commitSha">The pinned commit.</param>
    /// <param name="path">The path of the file.</param>
    /// <param name="listed">The directories already listed for this source, by SHA.</param>
    /// <param name="token">The credential, if any.</param>
    /// <param name="ct">Cancels the requests.</param>
    private async Task<GitHubTreeEntry> FindFileAsync(string repository, string commitSha, string path,
        Dictionary<string, IReadOnlyDictionary<string, GitHubTreeEntry>> listed, string? token, CancellationToken ct)
    {
        var current = new GitHubTreeEntry(commitSha, IsFile: false, Size: 0);
        foreach (var name in path.Split('/'))
        {
            if (!current.IsFile)
            {
                if (!listed.TryGetValue(current.Sha, out var directory))
                    listed[current.Sha] = directory = await ListTreeAsync(repository, current.Sha, recursive: false, token, ct);
                if (directory.TryGetValue(name, out current))
                    continue;
            }
            throw NotFound();
        }
        return current.IsFile ? current : throw NotFound();

        GitHubFetchException NotFound() => new($"File '{path}' not found in {repository}@{commitSha}.", HttpStatusCode.NotFound);
    }

    /// <summary>Path → entry: the SQL files of the whole commit when <paramref name="recursive"/>, the
    /// files and directories right under the tree otherwise.</summary>
    private async Task<IReadOnlyDictionary<string, GitHubTreeEntry>> ListTreeAsync(string repository, string sha, bool recursive, string? token, CancellationToken ct)
    {
        var cacheKey = $"{repository.ToLowerInvariant()}@{sha.ToLowerInvariant()}{(recursive ? "/**" : "")}@{CredentialKey(token)}";
        if (_cache.Tree(cacheKey) is { } cached)
            return cached;

        using var response = await SendAsync($"{GitHubApiBase}/repos/{repository}/git/trees/{sha}{(recursive ? "?recursive=1" : "")}", token, JsonMedia, etag: null, ct);
        using var doc = await ParseAsync(response, ct);

        if (doc.RootElement.TryGetProperty("truncated", out var truncated) && truncated.GetBoolean())
            throw new GitHubFetchException($"Tree of {repository}@{sha} is truncated by the GitHub API; the repository is too large to enumerate safely. Use explicit paths.");

        var tree = new Dictionary<string, GitHubTreeEntry>(StringComparer.Ordinal);
        foreach (var entry in doc.RootElement.GetProperty("tree").EnumerateArray())
        {
            var path = entry.GetProperty("path").GetString()!;
            var isFile = entry.GetProperty("type").ValueEquals("blob");
            // A repository holds many more files than SQL scripts: those are not kept.
            if (recursive ? isFile && path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) : isFile || entry.GetProperty("type").ValueEquals("tree"))
                tree.Add(path, new GitHubTreeEntry(entry.GetProperty("sha").GetString()!, isFile,
                    entry.TryGetProperty("size", out var size) ? size.GetInt64() : 0));
        }

        _cache.KeepTree(cacheKey, tree);
        return tree;
    }

    /// <summary>Names the credential in a cache key without keeping the token itself.</summary>
    private static string CredentialKey(string? token)
        => token is null ? "anonymous" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)))[..16];

    /// <summary>
    /// Downloads a blob and verifies it against the git SHA from the tree:
    /// sha1("blob {length}\0" + content) must equal the announced object id. This binds the
    /// downloaded bytes to the pinned commit (git's own integrity scheme — SHA-1 here is the
    /// git object id format, not an operator crypto choice).
    /// </summary>
    private async Task<string> FetchBlobAsync(string repository, string path, string blobSha, string? token, CancellationToken ct)
    {
        // Content-addressed: the git SHA identifies the bytes whatever the repository or path.
        if (_cache.Blob(blobSha) is { } cached)
            return cached;

        using var response = await SendAsync($"{GitHubApiBase}/repos/{repository}/git/blobs/{blobSha}", token, RawMedia, etag: null, ct);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        hash.AppendData(Encoding.ASCII.GetBytes($"blob {bytes.Length}\0"));
        hash.AppendData(bytes);
        var actualSha = Convert.ToHexStringLower(hash.GetHashAndReset());
        if (!string.Equals(actualSha, blobSha, StringComparison.OrdinalIgnoreCase))
            throw new GitHubIntegrityException($"Blob '{path}' in {repository}: content hash {actualSha} does not match announced git SHA {blobSha}. Refusing to deploy tampered or corrupted content.");

        var content = Encoding.UTF8.GetString(bytes);
        _cache.KeepBlob(blobSha, content);
        return content;
    }

    /// <summary>The type and SHA of the object a ref or a tag object points at.</summary>
    private async Task<(string Type, string Sha)> ReadObjectAsync(string url, string? token, CancellationToken ct)
    {
        var values = await ReadAsync(url, token, root =>
        {
            var target = root.GetProperty("object");
            return [target.GetProperty("type").GetString() ?? "", target.GetProperty("sha").GetString() ?? ""];
        }, ct);
        return (values[0], values[1]);
    }

    /// <summary>
    /// What <paramref name="read"/> takes from the answer of a mutable endpoint. The GET is conditional
    /// when a previous answer carried an ETag — a 304 costs no rate limit on an authenticated request
    /// and no download, and the periodic sync of the procedures polls the same refs and releases every
    /// time. No inbound webhook: it would open an endpoint.
    /// </summary>
    private async Task<List<string>> ReadAsync(string url, string? token, Func<JsonElement, List<string>> read, CancellationToken ct)
    {
        var key = $"{url}@{CredentialKey(token)}";
        var previous = _cache.Answer(key);
        using var response = await SendAsync(url, token, JsonMedia, previous?.ETag, ct);
        if (response.StatusCode == HttpStatusCode.NotModified && previous is { } known)
            return known.Values;

        using var doc = await ParseAsync(response, ct);
        var values = read(doc.RootElement);
        if (response.Headers.ETag?.ToString() is { Length: > 0 } etag)
            _cache.KeepAnswer(key, etag, values);
        return values;
    }

    private static async Task<JsonDocument> ParseAsync(HttpResponseMessage response, CancellationToken ct)
        => await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);

    /// <summary>A GET; the answer is a success, or a 304 when <paramref name="etag"/> is given.</summary>
    private async Task<HttpResponseMessage> SendAsync(string url, string? token, string media, string? etag, CancellationToken ct)
    {
        using var request = CreateRequest(HttpMethod.Get, url, token, media);
        if (etag is not null)
            request.Headers.TryAddWithoutValidation("If-None-Match", etag);

        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request, ct);
        }
        catch (HttpRequestException e)
        {
            throw new GitHubFetchException($"GitHub request failed: GET {url}: {e.Message}", null, e);
        }

        if (response.IsSuccessStatusCode || (response.StatusCode == HttpStatusCode.NotModified && etag is not null))
            return response;

        using (response)
        {
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests && IsRateLimited(response, out var resetAt))
                throw new GitHubRateLimitException($"GitHub rate limit exhausted on GET {url} (resets at {resetAt:O}).", resetAt);
            throw new GitHubFetchException($"GitHub returned {(int)response.StatusCode} {response.StatusCode} on GET {url}.", response.StatusCode);
        }
    }

    private bool IsRateLimited(HttpResponseMessage response, out DateTimeOffset? resetAt)
    {
        resetAt = null;
        if (response.Headers.RetryAfter?.Delta is { } delta)
        {
            resetAt = _clock.GetUtcNow() + delta;
            return true;
        }
        if (response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining)
            && remaining.FirstOrDefault() == "0")
        {
            if (response.Headers.TryGetValues("X-RateLimit-Reset", out var reset)
                && long.TryParse(reset.FirstOrDefault(), out var epoch))
                resetAt = DateTimeOffset.FromUnixTimeSeconds(epoch);
            return true;
        }
        return false;
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string? token, string media)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("MsSqlOperator", "1.0"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(media));
        if (token != null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return request;
    }

    // Globs and release filters come from CR authors. Translated to regexes, a pattern such as
    // "**a**a**a**b" backtracks polynomially on a long path; the non-backtracking engine is linear.
    // Building one costs far more than a match: once per pattern, not per path.
    private static Regex BuildReleaseRegex(string filter)
        => new("^" + Regex.Escape(filter).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    internal static Regex BuildGlobRegex(string pattern)
    {
        var regexPattern = "^" + Regex.Escape(pattern)
            .Replace("\\*\\*", "§§")
            .Replace("\\*", "[^/]*")
            .Replace("§§", ".*") + "$";
        return new Regex(regexPattern, RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    }
}
