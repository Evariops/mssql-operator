using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using k8s;

namespace MsSqlOperator.Tests.Operator;

/// <summary>
/// An API server in memory, below the real client library: what goes over the network is what a test
/// reads and counts. It stores objects, lists them by pages, streams their changes to the watches, and
/// moves the resourceVersion only when an object changes, as the real one does for an apply.
/// </summary>
internal sealed class FakeApiServer : DelegatingHandler
{
    public sealed record Request(string Method, string Path, string Query, string Accept, Version Version);

    private sealed record Watch(string Collection, bool MetadataOnly, PipeWriter Stream);

    private readonly Lock _gate = new();
    private readonly SortedDictionary<string, JsonObject> _objects = new(StringComparer.Ordinal);
    private readonly List<(long Version, string Type, string Path, JsonObject Object)> _log = [];
    private readonly List<Watch> _watches = [];
    private readonly List<Request> _requests = [];
    private long _version = 100;

    /// <summary>Changes older than this are compacted: a watch from there gets a 410.</summary>
    public long CompactedAt { get; set; }

    /// <summary>Answers in place of the server when it returns something, or throws.</summary>
    public Func<Request, HttpResponseMessage?>? Intercept { get; set; }

    /// <summary>The watches stay open and hear nothing of what changes.</summary>
    public bool MuteWatches { get; set; }

    public IKubernetes Client => new Kubernetes(new KubernetesClientConfiguration { Host = "http://api.test" }, this);

    public IReadOnlyList<Request> Requests
    {
        get { lock (_gate) return [.. _requests]; }
    }

    public int Count(string method, string path)
        => Requests.Count(r => r.Method == method && r.Path == path && !r.Query.Contains("watch=true", StringComparison.Ordinal));

    public int WatchCount(string collection)
        => Requests.Count(r => r.Path == collection && r.Query.Contains("watch=true", StringComparison.Ordinal));

    public static string Json(object entity) => KubernetesJson.Serialize(entity);

    /// <summary>Creates or replaces an object, as anyone else than the operator would.</summary>
    public string Put(string path, string json)
    {
        lock (_gate) return Store(path, JsonNode.Parse(json)!.AsObject());
    }

    /// <summary>Changes an object in place.</summary>
    public string Edit(string path, Action<JsonObject> change)
    {
        lock (_gate)
        {
            var edited = _objects[path].DeepClone().AsObject();
            change(edited);
            return Store(path, edited);
        }
    }

    public void Delete(string path)
    {
        lock (_gate)
        {
            _objects.Remove(path, out var gone);
            var last = gone!.DeepClone().AsObject();
            last["metadata"]!["resourceVersion"] = (++_version).ToString();
            Publish("DELETED", path, last);
        }
    }

    public string VersionOf(string path)
    {
        lock (_gate) return _objects[path]["metadata"]!["resourceVersion"]!.GetValue<string>();
    }

    /// <summary>Cuts every open watch, as a restart of the server does.</summary>
    public void CutWatches()
    {
        lock (_gate)
        {
            foreach (var watch in _watches)
                watch.Stream.Complete(new IOException("connection reset"));
            _watches.Clear();
        }
    }

    private string Store(string path, JsonObject value)
    {
        var meta = value["metadata"]!.AsObject();
        _objects.TryGetValue(path, out var before);
        meta["uid"] ??= before?["metadata"]!["uid"]?.DeepClone() ?? $"uid-{_version}";
        if (before is not null)
        {
            meta["resourceVersion"] = before["metadata"]!["resourceVersion"]!.DeepClone();
            if (JsonNode.DeepEquals(before, value))
                return meta["resourceVersion"]!.GetValue<string>();
        }
        var version = (++_version).ToString();
        meta["resourceVersion"] = version;
        _objects[path] = value;
        Publish(before is null ? "ADDED" : "MODIFIED", path, value);
        return version;
    }

    private void Publish(string type, string path, JsonObject value)
    {
        _log.Add((_version, type, path, value.DeepClone().AsObject()));
        if (MuteWatches)
            return;
        foreach (var watch in _watches.Where(w => Within(path, w.Collection)))
            Send(watch, type, value);
    }

    private static void Send(Watch watch, string type, JsonObject value)
        => Write(watch.Stream, new JsonObject { ["type"] = type, ["object"] = watch.MetadataOnly ? Metadata(value) : value.DeepClone() });

    private static void Write(PipeWriter stream, JsonObject line)
        => stream.WriteAsync(Encoding.UTF8.GetBytes(line.ToJsonString() + "\n")).AsTask().GetAwaiter().GetResult();

    private static JsonObject Metadata(JsonObject value)
        => new() { ["kind"] = "PartialObjectMetadata", ["apiVersion"] = "meta.k8s.io/v1", ["metadata"] = value["metadata"]!.DeepClone() };

    /// <summary>Whether an object (a path with its namespace) is of a collection, of one namespace or all.</summary>
    private static bool Within(string path, string collection)
    {
        var parent = path[..path.LastIndexOf('/')];
        if (parent == collection)
            return true;
        var ns = parent.IndexOf("/namespaces/", StringComparison.Ordinal);
        return ns >= 0 && parent[..ns] + parent[parent.IndexOf('/', ns + "/namespaces/".Length)..] == collection;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var uri = request.RequestUri!;
        var asked = new Request(request.Method.Method, uri.AbsolutePath.TrimStart('/'), uri.Query, request.Headers.Accept.ToString(), request.Version);
        lock (_gate) _requests.Add(asked);
        var response = Intercept?.Invoke(asked) ?? Answer(asked, HttpUtility.ParseQueryString(uri.Query), body,
            request.Content?.Headers.ContentType?.MediaType);
        response.RequestMessage = request;
        return response;
    }

    public static HttpResponseMessage Status(HttpStatusCode code)
        => Reply(new JsonObject { ["kind"] = "Status", ["code"] = (int)code, ["message"] = code.ToString() }, code);

    private static HttpResponseMessage Reply(JsonNode body, HttpStatusCode code = HttpStatusCode.OK)
        => new(code) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    private HttpResponseMessage Answer(Request request, System.Collections.Specialized.NameValueCollection query, string? body, string? mediaType)
    {
        lock (_gate)
        {
            var metadataOnly = request.Accept.Contains("PartialObjectMetadata", StringComparison.Ordinal);
            if (query["watch"] == "true")
                return OpenWatch(request.Path, long.Parse(query["resourceVersion"] ?? "0"), metadataOnly);

            var path = request.Path.EndsWith("/status", StringComparison.Ordinal) ? request.Path[..^"/status".Length] : request.Path;
            if (request.Method == "GET")
                return _objects.TryGetValue(path, out var one) ? Reply(one)
                    : IsObject(path) ? Status(HttpStatusCode.NotFound)
                    : List(path, query, metadataOnly);

            var sent = JsonNode.Parse(body!);
            if (request.Method == "POST")
            {
                var created = $"{path}/{sent!["metadata"]!["name"]}";
                if (_objects.ContainsKey(created))
                    return Status(HttpStatusCode.Conflict);
                Store(created, sent.AsObject());
                return Reply(_objects[created], HttpStatusCode.Created);
            }
            _objects.TryGetValue(path, out var before);
            if (request.Method == "PATCH" && mediaType == "application/apply-patch+yaml" && path == request.Path)
            {
                Store(path, sent!.AsObject());
                return Reply(_objects[path]);
            }
            if (before is null)
                return Status(HttpStatusCode.NotFound);
            if (request.Method == "PATCH")
                sent = Patched(before, sent!);
            if (sent is null || sent["metadata"]!["resourceVersion"] is { } expected && expected.GetValue<string>() != VersionOf(path))
                return Status(HttpStatusCode.Conflict);
            if (path != request.Path)
            {
                // The status subresource: nothing else of what was sent is stored.
                var status = sent["status"]?.DeepClone();
                sent = before.DeepClone();
                sent["status"] = status;
            }
            Store(path, sent.AsObject());
            return Reply(_objects[path]);
        }
    }

    /// <summary>A merge patch or a JSON patch; null when a test of the latter fails.</summary>
    private static JsonNode? Patched(JsonObject before, JsonNode patch)
    {
        var result = before.DeepClone();
        if (patch is JsonObject merge)
        {
            Merge(result.AsObject(), merge);
            return result;
        }
        foreach (var op in patch.AsArray())
        {
            var segments = op!["path"]!.GetValue<string>().Split('/').Skip(1).Select(s => s.Replace("~1", "/").Replace("~0", "~")).ToList();
            var target = segments.SkipLast(1).Aggregate(result, (node, s) => node is JsonArray a ? a[int.Parse(s)]! : node[s]!);
            var value = op["value"]?.DeepClone();
            switch (op["op"]!.GetValue<string>())
            {
                case "test" when !JsonNode.DeepEquals(target[segments[^1]], value):
                    return null;
                case "test":
                    break;
                case "remove" when target is JsonArray a:
                    a.RemoveAt(int.Parse(segments[^1]));
                    break;
                case "remove":
                    target.AsObject().Remove(segments[^1]);
                    break;
                case "add" when target is JsonArray a:
                    a.Add(value);
                    break;
                default:
                    target[segments[^1]] = value;
                    break;
            }
        }
        return result;
    }

    private static void Merge(JsonObject target, JsonObject patch)
    {
        foreach (var (key, value) in patch)
        {
            if (value is JsonObject o && target[key] is JsonObject t)
                Merge(t, o);
            else if (value is null)
                target.Remove(key);
            else
                target[key] = value.DeepClone();
        }
    }

    /// <summary>api/v1[/namespaces/ns]/plural is a collection, one more segment an object.</summary>
    private static bool IsObject(string path)
    {
        var segments = path.Split('/');
        var i = segments[0] == "api" ? 2 : 3;
        if (segments[i] == "namespaces" && segments.Length > i + 2)
            i += 2;
        return segments.Length > i + 1;
    }

    private HttpResponseMessage List(string collection, System.Collections.Specialized.NameValueCollection query, bool metadataOnly)
    {
        var all = _objects.Where(o => Within(o.Key, collection)).Select(o => o.Value).ToList();
        var from = int.Parse(query["continue"] ?? "0");
        var limit = int.Parse(query["limit"] ?? "0") is > 0 and var l ? l : int.MaxValue;
        var page = all.Skip(from).Take(limit).Select(o => metadataOnly ? Metadata(o) : o.DeepClone()).ToArray();
        var meta = new JsonObject { ["resourceVersion"] = _version.ToString() };
        if (from + page.Length < all.Count)
            meta["continue"] = (from + page.Length).ToString();
        return Reply(new JsonObject { ["metadata"] = meta, ["items"] = new JsonArray(page) });
    }

    private HttpResponseMessage OpenWatch(string collection, long since, bool metadataOnly)
    {
        if (since < CompactedAt)
            return Status(HttpStatusCode.Gone);
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
        var watch = new Watch(collection, metadataOnly, pipe.Writer);
        // The headers go first: the caller waits for them, not for an event.
        foreach (var missed in _log.Where(e => e.Version > since && Within(e.Path, collection)))
            Send(watch, missed.Type, missed.Object);
        _watches.Add(watch);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(pipe.Reader.AsStream()) };
    }

    /// <summary>Sends a line to every watch of a collection, whatever it holds.</summary>
    public void Say(string collection, JsonObject line)
    {
        lock (_gate)
            foreach (var watch in _watches.Where(w => w.Collection == collection))
                Write(watch.Stream, line.DeepClone().AsObject());
    }

    /// <summary>Ends the watches of a collection without error, as their rotation does.</summary>
    public void CloseWatches(string collection)
    {
        lock (_gate)
        {
            foreach (var watch in _watches.Where(w => w.Collection == collection))
                watch.Stream.Complete();
            _watches.RemoveAll(w => w.Collection == collection);
        }
    }
}
