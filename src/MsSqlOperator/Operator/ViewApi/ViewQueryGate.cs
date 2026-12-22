using System.Collections.Concurrent;

namespace MsSqlOperator.Operator.ViewApi;

/// <summary>
/// Anti-DoS layer for the aggregated view API. Every GET used to fan out into live
/// SQL queries, so a kubectl watch loop (or `kubectl get -w`) hammered the managed instances.
/// (1) A short TTL cache per (resource, namespace) absorbs repeat reads — kubectl freshness
/// does not need sub-10s. (2) Simultaneous requests for the same listing share one read. (3) A global
/// semaphore bounds concurrent SQL fan-outs; callers that cannot acquire it quickly get
/// 429 + Retry-After instead of queuing unbounded work.
/// Authorization is not its concern: the caller has authorized the request before.
/// </summary>
public sealed class ViewQueryGate(TimeProvider? time = null, TimeSpan? acquireTimeout = null, TimeSpan? fetchDeadline = null)
{
    public static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(10);

    /// <summary>How long a listing past its TTL may still be served when the fan-out is saturated; it is
    /// forgotten after that.</summary>
    internal static readonly TimeSpan StaleLimit = TimeSpan.FromMinutes(1);

    internal const int MaxConcurrentSqlFanouts = 4;

    /// <summary>A read that ignores its deadline (a command on a frozen server) gives its place back.</summary>
    private static readonly TimeSpan HardStop = TimeSpan.FromSeconds(5);

    private readonly TimeSpan _acquireTimeout = acquireTimeout ?? TimeSpan.FromSeconds(5);
    private readonly TimeSpan _fetchDeadline = fetchDeadline ?? TimeSpan.FromSeconds(20);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _sql = new(MaxConcurrentSqlFanouts, MaxConcurrentSqlFanouts);
    private readonly ConcurrentDictionary<string, (DateTimeOffset FetchedAt, ViewListing Listing)> _cache = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<ViewFetch?>>> _inFlight = new();

    internal int CachedListings => _cache.Count;

    /// <summary>Returns the cached listing, or fetches it under the concurrency gate. Null means the
    /// gate is saturated — the caller must answer 429. <paramref name="fetch"/> gets a deadline of its
    /// own, not the token of a request: a client that gives up (<paramref name="ct"/>) neither cancels the
    /// read the others wait for nor leaves half a listing in the cache. A listing read from memory
    /// (<paramref name="readsSql"/> false) takes no place in the fan-out.</summary>
    public async Task<ViewFetch?> GetOrFetchAsync(
        string resource, string? ns,
        Func<CancellationToken, Task<ViewListing>> fetch,
        CancellationToken ct, bool readsSql = true)
    {
        var key = $"{resource}|{ns}";
        if (Fresh(key) is { } cached)
            return cached;
        var flight = _inFlight.GetOrAdd(key, k => new Lazy<Task<ViewFetch?>>(() => Task.Run(() => FetchAsync(k, fetch, readsSql))));
        return await flight.Value.WaitAsync(ct);
    }

    private ViewFetch? Fresh(string key)
        => _cache.TryGetValue(key, out var cached) && _time.GetUtcNow() - cached.FetchedAt is var age && age < CacheTtl
            ? new ViewFetch(cached.Listing, age, Stale: false)
            : null;

    private async Task<ViewFetch?> FetchAsync(string key, Func<CancellationToken, Task<ViewListing>> fetch, bool readsSql)
    {
        try
        {
            if (readsSql && !await _sql.WaitAsync(_acquireTimeout))
                // Saturated: serve stale data if we have any (better than an error for kubectl),
                // otherwise tell the client to back off. Said so — it used to look current.
                return _cache.TryGetValue(key, out var stale)
                    ? new ViewFetch(stale.Listing, _time.GetUtcNow() - stale.FetchedAt, Stale: true)
                    : null;
            try
            {
                // Double-check: the previous flight may have ended just before this one started.
                return Fresh(key) ?? await ReadAsync(key, fetch);
            }
            finally
            {
                if (readsSql)
                    _sql.Release();
            }
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
        }
    }

    private async Task<ViewFetch> ReadAsync(string key, Func<CancellationToken, Task<ViewListing>> fetch)
    {
        using var deadline = new CancellationTokenSource(_fetchDeadline);
        ViewListing listing;
        try
        {
            listing = await fetch(deadline.Token).WaitAsync(_fetchDeadline + HardStop);
        }
        catch (Exception) when (deadline.IsCancellationRequested)
        {
            throw new ViewUnavailableException($"The view was not read within {_fetchDeadline.TotalSeconds:0} s: retry shortly.");
        }

        // Half a listing is served to those who waited for it, never kept for the others.
        if (!listing.Cut)
        {
            var now = _time.GetUtcNow();
            _cache[key] = (now, listing);
            // The key holds the namespace of the URL, which may not even exist.
            foreach (var (other, (fetchedAt, _)) in _cache)
                if (now - fetchedAt > StaleLimit)
                    _cache.TryRemove(other, out _);
        }
        return new ViewFetch(listing, TimeSpan.Zero, Stale: false);
    }
}

/// <summary>What the view API serves: the listing, how old it is, and whether it comes from a
/// cache past its TTL because the SQL fan-out is saturated.</summary>
public sealed record ViewFetch(ViewListing Listing, TimeSpan Age, bool Stale);
