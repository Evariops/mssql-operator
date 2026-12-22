using MsSqlOperator.Operator.ViewApi;

namespace MsSqlOperator.Tests.Operator;

/// <summary>The view-API anti-DoS gate (TTL cache, shared reads, bounded fan-out).</summary>
public class ViewQueryGateTests
{
    private static ViewListing Row(string name) =>
        new([new() { ["metadata"] = new Dictionary<string, object?> { ["name"] = name } }]);

    [Fact]
    public async Task SecondCallWithinTtl_ServesCacheWithoutRefetch()
    {
        var gate = new ViewQueryGate();
        var fetches = 0;
        Task<ViewListing> Fetch(CancellationToken _) { fetches++; return Task.FromResult(Row("a")); }

        var first = await gate.GetOrFetchAsync("res", "ns", Fetch, CancellationToken.None);
        var second = await gate.GetOrFetchAsync("res", "ns", Fetch, CancellationToken.None);

        Assert.NotNull(first);
        Assert.Same(first.Listing, second!.Listing); // same cached list
        Assert.False(second.Stale);
        Assert.Equal(1, fetches);
    }

    [Fact]
    public async Task AfterTtl_Refetches()
    {
        var time = new FakeTime();
        var gate = new ViewQueryGate(time);
        var fetches = 0;
        Task<ViewListing> Fetch(CancellationToken _) { fetches++; return Task.FromResult(Row("a")); }

        await gate.GetOrFetchAsync("res", "ns", Fetch, CancellationToken.None);
        time.Advance(ViewQueryGate.CacheTtl + TimeSpan.FromSeconds(1));
        await gate.GetOrFetchAsync("res", "ns", Fetch, CancellationToken.None);

        Assert.Equal(2, fetches);
    }

    [Fact]
    public async Task DistinctNamespaces_AreCachedSeparately()
    {
        var gate = new ViewQueryGate();
        var fetches = 0;
        Task<ViewListing> Fetch(CancellationToken _) { fetches++; return Task.FromResult(Row("a")); }

        await gate.GetOrFetchAsync("res", "ns-a", Fetch, CancellationToken.None);
        await gate.GetOrFetchAsync("res", "ns-b", Fetch, CancellationToken.None);

        Assert.Equal(2, fetches);
    }

    [Fact]
    public async Task Saturated_ServesTheStaleCache_AndSaysSo()
    {
        // Data past the TTL used to be served as if current.
        var time = new FakeTime();
        var gate = new ViewQueryGate(time, acquireTimeout: TimeSpan.FromMilliseconds(50));
        await gate.GetOrFetchAsync("res", "ns", _ => Task.FromResult(Row("a")), CancellationToken.None);
        time.Advance(ViewQueryGate.CacheTtl + TimeSpan.FromSeconds(20));

        var (blocker, held) = await SaturateAsync(gate);
        var served = await gate.GetOrFetchAsync("res", "ns", _ => Task.FromResult(Row("b")), CancellationToken.None);
        blocker.SetResult(Row("x"));
        await Task.WhenAll(held);

        Assert.True(served!.Stale);
        Assert.True(served.Age >= ViewQueryGate.CacheTtl);
        Assert.Equal("a", ViewItems.Name(served.Listing.Items[0]));
    }

    [Fact]
    public async Task Saturated_WithoutACache_IsRefused_ExceptForWhatIsReadFromMemory()
    {
        var gate = new ViewQueryGate(acquireTimeout: TimeSpan.FromMilliseconds(50));
        var (blocker, held) = await SaturateAsync(gate);

        Assert.Null(await gate.GetOrFetchAsync("res", "ns", _ => Task.FromResult(Row("b")), CancellationToken.None));
        Assert.NotNull(await gate.GetOrFetchAsync("operatorplans", "ns", _ => Task.FromResult(Row("p")), CancellationToken.None, readsSql: false));

        blocker.SetResult(Row("x"));
        await Task.WhenAll(held);
    }

    [Fact]
    public async Task SimultaneousRequests_ShareOneRead()
    {
        // Four cold requests for the same listing took the four places and made the same fan-out four times.
        var gate = new ViewQueryGate(acquireTimeout: TimeSpan.FromMilliseconds(50));
        var fetches = 0;
        var read = new TaskCompletionSource<ViewListing>();
        Task<ViewListing> Fetch(CancellationToken _) { Interlocked.Increment(ref fetches); return read.Task; }

        var requests = Enumerable.Range(0, 3 * ViewQueryGate.MaxConcurrentSqlFanouts)
            .Select(_ => gate.GetOrFetchAsync("res", "ns", Fetch, CancellationToken.None)).ToList();
        var other = await gate.GetOrFetchAsync("other", "ns", _ => Task.FromResult(Row("o")), CancellationToken.None);
        read.SetResult(Row("a"));
        var served = await Task.WhenAll(requests);

        Assert.NotNull(other); // the other resources keep their places
        Assert.Equal(1, fetches);
        Assert.All(served, s => Assert.Same(served[0]!.Listing, s!.Listing));
    }

    [Fact]
    public async Task AClientThatGivesUp_DoesNotCancelTheRead_NorLeaveAPartialListing()
    {
        // The read used the token of the request: after a Ctrl-C every step failed, and the empty list
        // was served to everybody for 10 s.
        var gate = new ViewQueryGate();
        var fetches = 0;
        var read = new TaskCompletionSource<ViewListing>();
        var token = CancellationToken.None;
        Task<ViewListing> Fetch(CancellationToken ct) { fetches++; token = ct; return read.Task; }
        using var client = new CancellationTokenSource();

        var abandoned = gate.GetOrFetchAsync("res", "ns", Fetch, client.Token);
        var patient = gate.GetOrFetchAsync("res", "ns", Fetch, CancellationToken.None);
        await client.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        read.SetResult(Row("a"));

        Assert.Equal("a", ViewItems.Name(Assert.Single((await patient)!.Listing.Items)));
        Assert.False(token.IsCancellationRequested);
        Assert.NotNull(await gate.GetOrFetchAsync("res", "ns", Fetch, CancellationToken.None));
        Assert.Equal(1, fetches);
    }

    [Fact]
    public async Task ReadCutByItsDeadline_IsServedButNotKept()
    {
        var gate = new ViewQueryGate();
        var fetches = 0;
        Task<ViewListing> Fetch(CancellationToken _)
            => Task.FromResult(++fetches == 1 ? new ViewListing([], ["SqlInstance ns/slow"], Cut: true) : Row("a"));

        Assert.True((await gate.GetOrFetchAsync("res", "ns", Fetch, CancellationToken.None))!.Listing.Cut);
        Assert.Single((await gate.GetOrFetchAsync("res", "ns", Fetch, CancellationToken.None))!.Listing.Items);
    }

    [Fact]
    public async Task Failure_IsNotKept_AndGivesThePlaceBack()
    {
        var gate = new ViewQueryGate(fetchDeadline: TimeSpan.FromMilliseconds(50));

        for (var i = 0; i < 2 * ViewQueryGate.MaxConcurrentSqlFanouts; i++)
            await Assert.ThrowsAsync<InvalidOperationException>(() => gate.GetOrFetchAsync("res", "ns",
                _ => throw new InvalidOperationException("the API server refuses the list"), CancellationToken.None));
        await Assert.ThrowsAsync<ViewUnavailableException>(() => gate.GetOrFetchAsync("res", "ns",
            async ct => { await Task.Delay(Timeout.Infinite, ct); return Row("never"); }, CancellationToken.None));

        Assert.NotNull(await gate.GetOrFetchAsync("res", "ns", _ => Task.FromResult(Row("a")), CancellationToken.None));
    }

    [Fact]
    public async Task OldListings_AreForgotten()
    {
        // The key holds the namespace of the URL: one list per namespace ever asked stayed in memory.
        var time = new FakeTime();
        var gate = new ViewQueryGate(time);
        for (var i = 0; i < 20; i++)
            await gate.GetOrFetchAsync("res", $"ns-{i}", _ => Task.FromResult(Row("a")), CancellationToken.None);
        time.Advance(ViewQueryGate.StaleLimit + TimeSpan.FromSeconds(1));

        await gate.GetOrFetchAsync("res", "last", _ => Task.FromResult(Row("a")), CancellationToken.None);

        Assert.Equal(1, gate.CachedListings);
    }

    /// <summary>Takes every place of the fan-out until the returned source completes.</summary>
    private static async Task<(TaskCompletionSource<ViewListing> Blocker, List<Task<ViewFetch?>> Held)> SaturateAsync(ViewQueryGate gate)
    {
        var blocker = new TaskCompletionSource<ViewListing>();
        var started = Enumerable.Range(0, ViewQueryGate.MaxConcurrentSqlFanouts).Select(_ => new TaskCompletionSource()).ToList();
        var held = started.Select((s, i) => gate.GetOrFetchAsync("held", $"ns-{i}",
            _ => { s.SetResult(); return blocker.Task; }, CancellationToken.None)).ToList();
        await Task.WhenAll(started.Select(s => s.Task));
        return (blocker, held);
    }

    private sealed class FakeTime : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public void Advance(TimeSpan by) => _now += by;
        public override DateTimeOffset GetUtcNow() => _now;
    }
}
