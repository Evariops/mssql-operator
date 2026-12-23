using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Operator.Client;
using MsSqlOperator.Operator.Runtime;

namespace MsSqlOperator.Tests.Operator;

/// <summary>The list and the watch, against the bytes of an API server.</summary>
public sealed class ResourceStreamTests
{
    private const string ConfigMaps = "api/v1/configmaps";

    private readonly FakeApiServer _api = new();

    private ResourceStream Stream(bool metadataOnly = false)
        => new(_api.Client, "ConfigMap", ConfigMaps, NullLogger.Instance, labelSelector: "a=b c", metadataOnly: metadataOnly);

    private void Add(string name, string data = "x")
        => _api.Put($"api/v1/namespaces/ns/configmaps/{name}",
            $$$"""{"metadata":{"name":"{{{name}}}","namespace":"ns"},"data":{"k":"{{{data}}}"}}""");

    /// <summary>Runs a session until <paramref name="until"/> events were heard, then ends it.</summary>
    private async Task<(string? Resume, List<(string Type, string Name)> Events, int Activity)> WatchAsync(string? from, int until, Action? during, Action end)
    {
        var events = new List<(string, string)>();
        var activity = 0;
        var opened = _api.WatchCount(ConfigMaps);
        var session = Stream().WatchAsync(from, () => Interlocked.Increment(ref activity), (type, item) =>
        {
            lock (events) events.Add((type, item.GetProperty("metadata").GetProperty("name").GetString()!));
        }, TestContext.Current.CancellationToken);
        await Eventually.True(() => _api.WatchCount(ConfigMaps) > opened);
        during?.Invoke();
        await Eventually.True(() => Volatile.Read(ref activity) >= until);
        end();
        return (await session, events, activity);
    }

    [Fact]
    public async Task List_ReadsEveryPage_AndKeepsTheVersionOfTheSnapshot()
    {
        for (var i = 0; i < ResourceStream.PageSize * 2 + 1; i++)
            Add($"cm-{i:D5}");

        using var list = await Stream().ListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(ResourceStream.PageSize * 2 + 1, list.Items.Select(i => i.GetProperty("metadata").GetProperty("name").GetString()).Distinct().Count());
        Assert.Equal(_api.VersionOf($"api/v1/namespaces/ns/configmaps/cm-{ResourceStream.PageSize * 2:D5}"), list.ResourceVersion);
        Assert.Equal(3, _api.Count("GET", ConfigMaps));
        Assert.All(_api.Requests, r => Assert.Contains("labelSelector=a%3Db%20c", r.Query));
    }

    [Fact]
    public async Task MetadataOnly_NeverReceivesTheData()
    {
        Add("cm");

        using var list = await Stream(metadataOnly: true).ListAsync(TestContext.Current.CancellationToken);

        var item = Assert.Single(list.Items);
        Assert.Equal("cm", item.GetProperty("metadata").GetProperty("name").GetString());
        Assert.False(item.TryGetProperty("data", out _));
        Assert.Contains("as=PartialObjectMetadataList", Assert.Single(_api.Requests).Accept);
    }

    [Fact]
    public async Task Watch_DeliversTheEvents_AndResumesFromTheLast()
    {
        var (resume, events, _) = await WatchAsync("100", 3, () =>
        {
            Add("a");
            Add("a", new string('y', 100_000)); // longer than a buffer
            _api.Delete("api/v1/namespaces/ns/configmaps/a");
        }, () => _api.CloseWatches(ConfigMaps));

        Assert.Equal([("ADDED", "a"), ("MODIFIED", "a"), ("DELETED", "a")], events);
        Assert.Equal("103", resume);
    }

    [Fact]
    public async Task Watch_BookmarkOnlyMovesTheResumePoint()
    {
        var (resume, events, activity) = await WatchAsync("100", 1,
            () => _api.Say(ConfigMaps, new JsonObject { ["type"] = "BOOKMARK", ["object"] = new JsonObject { ["metadata"] = new JsonObject { ["resourceVersion"] = "250" } } }),
            () => _api.CloseWatches(ConfigMaps));

        Assert.Empty(events);
        Assert.Equal((1, "250"), (activity, resume));
    }

    [Fact]
    public async Task Watch_CutConnection_ResumesFromTheLastEvent()
    {
        var (resume, _, _) = await WatchAsync("100", 1, () => Add("a"), _api.CutWatches);

        Assert.Equal("101", resume);
    }

    [Fact]
    public async Task Watch_ClosedWithoutAnEvent_ResumesFromWhereItStarted()
    {
        // It used to ask for a full list: every kind at once, on each restart of the API server.
        var (resume, _, _) = await WatchAsync("100", 0, null, () => _api.CloseWatches(ConfigMaps));

        Assert.Equal("100", resume);
    }

    [Fact]
    public async Task Watch_ErrorEvent_AsksForAList()
    {
        var (resume, events, _) = await WatchAsync("100", 0,
            () => _api.Say(ConfigMaps, JsonNode.Parse("""{"type":"ERROR","object":{"kind":"Status","code":410,"message":"too old resource version"}}""")!.AsObject()),
            () => { });

        Assert.Null(resume);
        Assert.Empty(events);
    }

    [Fact]
    public async Task Watch_CompactedVersion_AsksForAList()
    {
        _api.CompactedAt = 200;

        Assert.Null(await Stream().WatchAsync("100", () => { }, (_, _) => { }, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Watch_AnObjectTheConsumerRefuses_DoesNotEndIt()
    {
        var heard = new List<string>();
        var session = Stream().WatchAsync("100", () => { }, (_, item) =>
        {
            var name = item.GetProperty("metadata").GetProperty("name").GetString()!;
            lock (heard) heard.Add(name);
            if (name == "bad")
                throw new JsonException("malformed");
        }, TestContext.Current.CancellationToken);
        await Eventually.True(() => _api.WatchCount(ConfigMaps) == 1);
        Add("bad");
        Add("good");
        await Eventually.True(() => { lock (heard) return heard.Count == 2; });
        _api.CloseWatches(ConfigMaps);

        Assert.Equal("102", await session);
    }

    [Fact]
    public async Task ARequestThatHangs_EndsAsALostConnection_NotACancellation()
    {
        // Its answer never ends: a pipe nobody writes to.
        _api.Intercept = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new System.IO.Pipelines.Pipe().Reader.AsStream()) };

        await Assert.ThrowsAsync<HttpRequestException>(() => ApiRequest.ReadAsync(_api.Client, HttpMethod.Get, ConfigMaps, null,
            ApiRequest.Json, "Read", TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken));
        Assert.Equal(HttpVersion.Version20, Assert.Single(_api.Requests).Version);
    }
}
