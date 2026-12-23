using System.Net;
using System.Net.Http;
using System.Text.Json;
using k8s.Autorest;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Operator.Runtime;

namespace MsSqlOperator.Tests.Operator;

public class ResourceWatcherTests
{
    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement;

    [Fact]
    public async Task RunAsync_Relists_Then_RunsWatchSession()
    {
        var relisted = new List<int>();
        var events = new List<(string Type, string Name)>();
        var listCalls = 0;
        var watchCalls = 0;
        using var cts = new CancellationTokenSource();

        Task<ResourceList> List(CancellationToken ct)
        {
            listCalls++;
            return Task.FromResult(ResourceList.Parse("""
            {"metadata":{"resourceVersion":"100"},"items":[
                {"metadata":{"name":"a","namespace":"ns"}},
                {"metadata":{"name":"b","namespace":"ns"}}]}
            """));
        }

        // The watch session emits one event, then a second invocation ends the loop.
        Task<string?> WatchSession(string? rv, Action onActivity, Action<string, JsonElement> emit, CancellationToken ct)
        {
            watchCalls++;
            if (watchCalls == 1)
            {
                onActivity();
                emit("MODIFIED", Json("""{"metadata":{"name":"a","namespace":"ns","resourceVersion":"101"}}"""));
                return Task.FromResult<string?>("102");
            }
            cts.Cancel();
            throw new OperationCanceledException(ct);
        }

        var watcher = new ResourceWatcher(
            "Test", NullLogger.Instance, List, WatchSession,
            items => relisted.Add(items.Count),
            (type, obj) => events.Add((type, obj.GetProperty("metadata").GetProperty("name").GetString()!)));

        await watcher.RunAsync(cts.Token);

        Assert.True(listCalls > 0);
        Assert.Equal(2, Assert.Single(relisted));
        Assert.Equal(("MODIFIED", "a"), Assert.Single(events));
    }

    [Fact]
    public async Task RunAsync_StopsQuietly_WhenResourceTypeNotServed()
    {
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromSeconds(5)); // safety net so the test never hangs

        // The relist throws 404 (optional CRD not installed). With stopIfResourceAbsent the watcher
        // disables itself instead of retrying every 5s forever.
        Task<ResourceList> List(CancellationToken ct) =>
            throw new HttpOperationException
            {
                Response = new HttpResponseMessageWrapper(new HttpResponseMessage(HttpStatusCode.NotFound), "404 page not found"),
            };

        var watcher = new ResourceWatcher(
            "Optional", NullLogger.Instance, List,
            (_, _, _, _) => Task.FromResult<string?>(null), _ => { }, (_, _) => { },
            stopIfResourceAbsent: true);

        await watcher.RunAsync(cts.Token);

        Assert.True(watcher.Stopped);
        Assert.False(cts.IsCancellationRequested);
    }

    [Fact]
    public async Task RunAsync_UpdatesLastActivity_OnRelist()
    {
        var time = new MsSqlOperator.Tests.Fakes.FakeTimeProvider();
        time.SetUtcNow(DateTimeOffset.UnixEpoch);
        using var cts = new CancellationTokenSource();

        Task<string?> WatchSession(string? rv, Action onActivity, Action<string, JsonElement> emit, CancellationToken ct)
        {
            cts.Cancel();
            throw new OperationCanceledException(ct);
        }

        var watcher = new ResourceWatcher(
            "Test", NullLogger.Instance,
            _ => Task.FromResult(ResourceList.Parse("""{"metadata":{"resourceVersion":"1"},"items":[]}""")),
            WatchSession, _ => { }, (_, _) => { }, time);

        await watcher.RunAsync(cts.Token);

        Assert.Equal(DateTimeOffset.UnixEpoch, watcher.LastActivity);
    }

    // ── What the watch delivered can be trusted, or not ──

    /// <summary>A watcher whose lists and sessions the test answers one by one.</summary>
    private sealed class Script
    {
        public readonly MsSqlOperator.Tests.Fakes.FakeTimeProvider Time = new();
        public readonly System.Threading.Channels.Channel<Func<ResourceList>> Lists = System.Threading.Channels.Channel.CreateUnbounded<Func<ResourceList>>();
        public readonly System.Threading.Channels.Channel<Func<Action, string?>> Sessions = System.Threading.Channels.Channel.CreateUnbounded<Func<Action, string?>>();
        public readonly List<string?> WatchedFrom = [];
        public int ListCalls;
        public readonly ResourceWatcher Watcher;

        public Script() => Watcher = new ResourceWatcher("Test", NullLogger.Instance,
            async ct =>
            {
                Interlocked.Increment(ref ListCalls);
                return (await Lists.Reader.ReadAsync(ct))();
            },
            async (rv, onActivity, _, ct) =>
            {
                lock (WatchedFrom) WatchedFrom.Add(rv);
                return (await Sessions.Reader.ReadAsync(ct))(onActivity);
            },
            _ => { }, (_, _) => { }, Time);

        public int Opened { get { lock (WatchedFrom) return WatchedFrom.Count; } }

        public void List(string version) => Lists.Writer.TryWrite(() => ResourceList.Parse($$$"""{"metadata":{"resourceVersion":"{{{version}}}"},"items":[]}"""));

        /// <summary>Advances until the retry delay in progress is over.</summary>
        public Task Until(Func<bool> condition) => Eventually.True(() =>
        {
            if (condition())
                return true;
            Time.Advance(TimeSpan.FromSeconds(1));
            return false;
        });
    }

    [Fact]
    public async Task IsCurrent_FromTheEndOfTheFirstList_UntilTheWatcherStops()
    {
        var script = new Script();
        using var cts = new CancellationTokenSource();
        Assert.False(script.Watcher.IsCurrent);

        var run = script.Watcher.RunAsync(cts.Token);
        await Eventually.True(() => script.ListCalls == 1);
        Assert.False(script.Watcher.IsCurrent);

        script.List("1");
        await Eventually.True(() => script.Watcher.IsCurrent);

        cts.Cancel();
        await run;
        Assert.False(script.Watcher.IsCurrent);
    }

    [Fact]
    public async Task IsCurrent_NotOnceTheWatchIsSilentForLongerThanItsRotation()
    {
        var script = new Script();
        using var cts = new CancellationTokenSource();
        script.List("1");
        var run = script.Watcher.RunAsync(cts.Token);
        await Eventually.True(() => script.Opened == 1);

        script.Time.Advance(TimeSpan.FromSeconds(300));
        Assert.True(script.Watcher.IsCurrent);
        script.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(script.Watcher.IsCurrent);

        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task IsCurrent_NotAfterAFailure_UntilTheStreamIsHeardAgain()
    {
        var script = new Script();
        using var cts = new CancellationTokenSource();
        script.List("1");
        var run = script.Watcher.RunAsync(cts.Token);
        await Eventually.True(() => script.Opened == 1);

        script.Sessions.Writer.TryWrite(_ => throw new HttpRequestException("connection refused"));
        await script.Until(() => script.Opened == 2);
        Assert.False(script.Watcher.IsCurrent);

        // Resumed where it was, without a new list: nothing was lost.
        Assert.Equal((1, "1"), (script.ListCalls, script.WatchedFrom[1]));
        script.Sessions.Writer.TryWrite(heard => { heard(); return "2"; });
        await Eventually.True(() => script.Opened == 3);
        Assert.True(script.Watcher.IsCurrent);

        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task RepeatedFailures_GiveUpTheResumePoint()
    {
        var script = new Script();
        using var cts = new CancellationTokenSource();
        script.List("1");
        var run = script.Watcher.RunAsync(cts.Token);
        for (var i = 0; i < 3; i++)
            script.Sessions.Writer.TryWrite(_ => throw new HttpRequestException("connection refused"));

        await script.Until(() => script.ListCalls == 2);

        Assert.Equal(["1", "1", "1"], script.WatchedFrom);
        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task ASessionClosedWithoutAWord_ResumesAfterAPause_WithoutAList()
    {
        var script = new Script();
        using var cts = new CancellationTokenSource();
        script.List("1");
        var run = script.Watcher.RunAsync(cts.Token);
        await Eventually.True(() => script.Opened == 1);
        script.Sessions.Writer.TryWrite(_ => "1");

        // Not at once: a server that closes every watch must not be asked in a loop.
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(1, script.Opened);
        await script.Until(() => script.Opened == 2);

        Assert.Equal((1, "1"), (script.ListCalls, script.WatchedFrom[1]));
        cts.Cancel();
        await run;
    }
}
