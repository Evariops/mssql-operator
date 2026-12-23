using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;
using k8s;
using k8s.Autorest;
using Microsoft.Extensions.Logging;
using MsSqlOperator.Operator.Client;

namespace MsSqlOperator.Operator.Runtime;

/// <summary>
/// The list and the watch of one collection of the API server, for a <see cref="ResourceWatcher"/>. The
/// generated client turned each object into a class, that into a string, and the string into the JSON the
/// watchers read: here the bytes of the response are parsed once.
/// </summary>
/// <param name="client">The API server.</param>
/// <param name="kind">Human label for logs.</param>
/// <param name="path">The collection, e.g. <c>apis/apps/v1/statefulsets</c> (all namespaces).</param>
/// <param name="logger">Logger for what is skipped.</param>
/// <param name="labelSelector">Only the objects with these labels.</param>
/// <param name="fieldSelector">Only the objects with these fields.</param>
/// <param name="metadataOnly">Asks for the metadata of the objects and nothing else: the data of a
/// Secret does not leave the API server.</param>
/// <param name="watchTimeoutSeconds">When the API server closes a watch, so that a half-dead connection
/// never becomes a silent one.</param>
public sealed class ResourceStream(
    IKubernetes client,
    string kind,
    string path,
    ILogger logger,
    string? labelSelector = null,
    string? fieldSelector = null,
    bool metadataOnly = false,
    int watchTimeoutSeconds = 300)
{
    /// <summary>Objects per page of a list. One response for the whole fleet loads the API server, etcd
    /// and this process in proportion to it.</summary>
    public const int PageSize = 500;

    /// <summary>The API server gives up on a list after a minute.</summary>
    private static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(60);

    private const string MetadataJson = "application/json;as=PartialObjectMetadata;g=meta.k8s.io;v=v1,application/json";
    private const string MetadataListJson = "application/json;as=PartialObjectMetadataList;g=meta.k8s.io;v=v1,application/json";

    /// <summary>Lists everything, page by page. An expired continue token (410) fails the list, which the
    /// watcher starts over. The caller disposes the list.</summary>
    public async Task<ResourceList> ListAsync(CancellationToken ct)
    {
        var list = new ResourceList();
        try
        {
            string? next = null;
            do
            {
                next = list.Add(await ApiRequest.ReadAsync(client, HttpMethod.Get,
                    Query(("limit", PageSize.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("continue", next)),
                    content: null, metadataOnly ? MetadataListJson : ApiRequest.Json, $"List of {kind}", PageTimeout, ct).ConfigureAwait(false));
            }
            while (next is not null);
            return list;
        }
        catch
        {
            list.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Runs one watch session. Returns the resourceVersion to resume from once the stream is closed, by
    /// the server or by a lost connection, or null when only a full list can tell what changed (410).
    /// A session that heard nothing resumes from where it started: a restarted API server used to cost a
    /// full list of every watched kind at the same moment.
    /// </summary>
    public async Task<string?> WatchAsync(string? resourceVersion, Action onActivity, Action<string, JsonElement> emit, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await ApiRequest.SendAsync(client, HttpMethod.Get,
                Query(("watch", "true"), ("allowWatchBookmarks", "true"), ("resourceVersion", resourceVersion),
                    ("timeoutSeconds", watchTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture))),
                content: null, metadataOnly ? MetadataJson : ApiRequest.Json, $"Watch of {kind}", ct).ConfigureAwait(false);
        }
        catch (HttpOperationException e) when (e.Response.StatusCode == HttpStatusCode.Gone)
        {
            return null;
        }

        using (response)
        {
            var lines = PipeReader.Create(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false));
            try
            {
                while (true)
                {
                    var read = await lines.ReadAsync(ct).ConfigureAwait(false);
                    var buffer = read.Buffer;
                    while (buffer.PositionOf((byte)'\n') is { } end)
                    {
                        if (!Handle(buffer.Slice(0, end), ref resourceVersion, onActivity, emit))
                            return null;
                        buffer = buffer.Slice(buffer.GetPosition(1, end));
                    }
                    lines.AdvanceTo(buffer.Start, buffer.End);
                    if (read.IsCompleted)
                        return resourceVersion;
                }
            }
            catch (Exception e) when (e is IOException or HttpRequestException)
            {
                logger.LogDebug(e, "{Kind} watch connection lost; resuming from {ResourceVersion}", kind, resourceVersion);
                return resourceVersion;
            }
            finally
            {
                await lines.CompleteAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>One event of the stream; false when the server asks for a new list.</summary>
    private bool Handle(ReadOnlySequence<byte> line, ref string? resourceVersion, Action onActivity, Action<string, JsonElement> emit)
    {
        if (line.IsEmpty)
            return true;

        // The callbacks consume the element before returning: its buffer goes back to the pool.
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException e)
        {
            logger.LogError(e, "Skipping unreadable {Kind} watch event", kind);
            return true;
        }

        using (document)
        {
            var type = document.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type is null || !document.RootElement.TryGetProperty("object", out var item))
                return true;
            if (type == "ERROR")
            {
                // A Status, 410 most of the time: the resourceVersion is too old.
                logger.LogWarning("{Kind} watch error event; relisting: {Error}", kind,
                    item.TryGetProperty("message", out var message) ? message.GetString() : null);
                return false;
            }

            onActivity();
            // A bookmark only moves the resume point.
            if (type != "BOOKMARK")
            {
                try
                {
                    emit(type, item);
                }
                catch (Exception e)
                {
                    // A malformed object must not destroy the watch.
                    logger.LogError(e, "Skipping malformed {Kind} watch event ({Type})", kind, type);
                }
            }
            if (item.TryGetProperty("metadata", out var meta) && meta.TryGetProperty("resourceVersion", out var rv)
                && rv.GetString() is { Length: > 0 } seen)
                resourceVersion = seen;
            return true;
        }
    }

    private string Query(params ReadOnlySpan<(string Name, string? Value)> parameters)
    {
        var query = new StringBuilder(path);
        var separator = '?';
        foreach (var (name, value) in (ReadOnlySpan<(string, string?)>)[("labelSelector", labelSelector), ("fieldSelector", fieldSelector), .. parameters])
        {
            if (string.IsNullOrEmpty(value))
                continue;
            query.Append(separator).Append(name).Append('=').Append(Uri.EscapeDataString(value));
            separator = '&';
        }
        return query.ToString();
    }
}
