using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using k8s;
using k8s.Autorest;
using k8s.Models;
using MsSqlOperator.Operator.Abstractions;
using MsSqlOperator.Operator.Runtime;

namespace MsSqlOperator.Operator.Client;

/// <summary>
/// <see cref="IKubernetesClient"/> implementation over the official <see cref="IKubernetes"/> client.
/// CRUD goes through <see cref="GenericClient"/> (resolved by GVK), the status subresource through
/// the custom-objects API.
/// </summary>
/// <param name="client">The API server.</param>
/// <param name="cache">The children as the watches see them, for <see cref="EnsureAppliedAsync{T}"/>; without
/// it, every apply is sent.</param>
/// <param name="time">Clock of the periodic full apply (injectable for tests).</param>
public sealed class KubernetesClientAdapter(IKubernetes client, IResourceCache? cache = null, TimeProvider? time = null) : IKubernetesClient
{
    private readonly ConcurrentDictionary<Type, GenericClient> _generic = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>
    /// What this process learned of a custom resource from its own calls.
    /// </summary>
    private sealed class Known
    {
        private readonly Lock _gate = new();
        private string? _uid;
        private UInt128? _status;
        private string? _version;
        private int _writing;
        private int _unknownOutcomes;
        private int _unknownOutcomesRead;

        // Hash of the last status we wrote. Writing status triggers a Modified watch event,
        // which re-queues a reconcile, which recomputes the (identical) status and writes again — a tight
        // feedback loop that also amplified status growth. Skipping the PUT when the status is byte-for-byte
        // unchanged breaks the loop. We are the only writer of the status subresource, so the hash mirrors
        // the server; after an operator restart there is none and the first write per object simply goes through.
        // It goes with the UID so a delete/recreate of the same name never inherits the previous object's hash.
        public UInt128? StatusOf(string? uid)
        {
            lock (_gate) return _uid == uid ? _status : null;
        }

        public void SetStatus(string? uid, UInt128? status)
        {
            lock (_gate) (_uid, _status) = (uid, status);
        }

        /// <summary>A read starts; its token goes to <see cref="Read"/>.</summary>
        public int Reading()
        {
            lock (_gate) return _unknownOutcomes;
        }

        /// <summary>The read answered: it settles the writes whose outcome was unknown when it started.</summary>
        public void Read(int token, string? version)
        {
            lock (_gate)
            {
                _unknownOutcomesRead = Math.Max(_unknownOutcomesRead, token);
                Saw(version);
            }
        }

        public void Writing()
        {
            lock (_gate) _writing++;
        }

        /// <summary>The write ended; null when it does not say at which version it left the object.</summary>
        public void Wrote(string? version)
        {
            lock (_gate)
            {
                _writing--;
                if (version is null)
                    _unknownOutcomes++;
                else
                    Saw(version);
            }
        }

        private void Saw(string? version)
        {
            if (version is not null && !ResourceVersions.IsAtLeast(_version, version))
                _version = version;
        }

        public bool IsUpToDate(string? version)
        {
            lock (_gate)
                return _version is not null && _writing == 0 && _unknownOutcomes == _unknownOutcomesRead
                       && ResourceVersions.IsAtLeast(version, _version);
        }
    }

    private readonly ConcurrentDictionary<(Type Type, string? Namespace, string Name), Known> _known = new();

    /// <summary>Kept for the resources of the operator only: the others are neither served from a watch
    /// nor given a status here.</summary>
    private Known? KnownOf<T>(string? @namespace, string name)
        => typeof(CustomKubernetesEntity).IsAssignableFrom(typeof(T))
            ? _known.GetOrAdd((typeof(T), @namespace, name), _ => new Known())
            : null;

    public bool IsUpToDate<T>(T seen) where T : class, IKubernetesObject<V1ObjectMeta>
        => _known.TryGetValue((typeof(T), seen.Metadata.NamespaceProperty, seen.Metadata.Name), out var known)
           && known.IsUpToDate(seen.Metadata.ResourceVersion);

    /// <summary>Sends a write of <paramref name="entity"/>, <paramref name="versionOf"/> reading the
    /// version it left the object at. Failed, timed out or cancelled, it may still have been applied.</summary>
    private async Task<TResult> WriteAsync<T, TResult>(T entity, Func<Task<TResult>> send, Func<TResult, string?> versionOf)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var known = KnownOf<T>(entity.Metadata?.NamespaceProperty, entity.Metadata?.Name ?? "");
        if (known is null)
            return await send();
        string? version = null;
        known.Writing();
        try
        {
            var result = await send();
            version = versionOf(result);
            return result;
        }
        finally
        {
            known.Wrote(version);
        }
    }

    private Task<T> WriteAsync<T>(T entity, Func<Task<T>> send) where T : class, IKubernetesObject<V1ObjectMeta>
        => WriteAsync(entity, send, written => written.Metadata.ResourceVersion);

    private GenericClient Generic<T>()
        => _generic.GetOrAdd(typeof(T), t =>
        {
            var gvk = GroupVersionKind.Of(t);
            return gvk.IsCoreGroup
                ? new GenericClient(client, gvk.Version, gvk.PluralName, disposeClient: false)
                : new GenericClient(client, gvk.Group, gvk.Version, gvk.PluralName, disposeClient: false);
        });

    public async Task<T?> GetAsync<T>(string name, string? @namespace = null, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var gc = Generic<T>();
        var known = KnownOf<T>(@namespace, name);
        var token = known?.Reading() ?? 0;
        try
        {
            var read = string.IsNullOrEmpty(@namespace)
                ? await gc.ReadAsync<T>(name, ct)
                : await gc.ReadNamespacedAsync<T>(@namespace, name, ct);
            known?.Read(token, read.Metadata.ResourceVersion);
            return read;
        }
        catch (HttpOperationException e) when (e.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<IList<T>> ListAsync<T>(string? @namespace = null, string? labelSelector = null, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var gc = Generic<T>();
        Task<EntityList<T>> Page(int? limit, string? next) => string.IsNullOrEmpty(@namespace)
            ? gc.ListAsync<EntityList<T>>(labelSelector, null, limit, next, ct)
            : gc.ListNamespacedAsync<EntityList<T>>(@namespace, labelSelector, null, limit, next, ct);

        // Every page comes from the snapshot of the first.
        var page = await Page(ResourceStream.PageSize, null);
        var items = page.Items ?? [];
        while (page.Metadata?.ContinueProperty is { Length: > 0 } next)
        {
            try
            {
                page = await Page(ResourceStream.PageSize, next);
            }
            catch (HttpOperationException e) when (e.Response.StatusCode == HttpStatusCode.Gone)
            {
                // The snapshot was compacted between two pages: the caller gets a whole one, not a part.
                return (await Page(null, null)).Items ?? [];
            }
            foreach (var item in page.Items ?? [])
                items.Add(item);
        }
        return items;
    }

    public async Task<T> CreateAsync<T>(T entity, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        SetGvk(entity);
        var gc = Generic<T>();
        var ns = entity.Metadata?.NamespaceProperty;
        return await WriteAsync(entity, () => string.IsNullOrEmpty(ns)
            ? gc.CreateAsync(entity, ct)
            : gc.CreateNamespacedAsync(entity, ns, ct));
    }

    public async Task<T> UpdateAsync<T>(T entity, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        if (JsonPatch.NoPut(typeof(T)) is { } why)
            throw new InvalidOperationException($"PUT of a {typeof(T).Name} refused: {why}");
        SetGvk(entity);
        var gc = Generic<T>();
        var ns = entity.Metadata.NamespaceProperty;
        var name = entity.Metadata.Name;
        return await WriteAsync(entity, () => string.IsNullOrEmpty(ns)
            ? gc.ReplaceAsync(entity, name, ct)
            : gc.ReplaceNamespacedAsync(entity, ns, name, ct));
    }

    public async Task<T> UpdateStatusAsync<T>(T entity, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        // A refused status write (409) and a slow API server, on demand.
        await MsSqlOperator.Operator.Failpoint.HitAsync(MsSqlOperator.Operator.Failpoint.Names.ApiLatency, ct);
        if (MsSqlOperator.Operator.Failpoint.IsArmed(MsSqlOperator.Operator.Failpoint.Names.Status409))
            await MsSqlOperator.Operator.Failpoint.HitAsync(MsSqlOperator.Operator.Failpoint.Names.Status409, ct);
        SetGvk(entity);
        var ns = entity.Metadata.NamespaceProperty;
        var name = entity.Metadata.Name;

        // Skip the write when the status is unchanged (see Known.StatusOf) to avoid the
        // self-reconcile loop. Relies on controllers producing a stable status — conditions must
        // keep their lastTransitionTime when the state does not change (see ConditionOps).
        var known = _known.GetOrAdd((typeof(T), ns, name), _ => new Known());
        var hash = StatusHash(entity);
        if (hash is not null && known.StatusOf(entity.Metadata.Uid) == hash)
            return entity;

        try
        {
            using var written = await PutStatusAsync(entity, ct);
            known.SetStatus(entity.Metadata.Uid, hash);
            // The object of the answer is the one sent, at a new version: the resourceVersion of the
            // request says nobody changed it in between.
            entity.Metadata.ResourceVersion = VersionOf(written);
            return entity;
        }
        catch (HttpOperationException e) when (e.Response.StatusCode == HttpStatusCode.Conflict)
        {
            // The resource changed under the pass (an annotation, a sync of the spec) but its status is
            // still the one this process last wrote: nobody else wrote it, and the status of the pass
            // is written over the new version. The whole pass used to be lost — what it observed and
            // recorded with it.
            if (!await StatusUnchangedSinceOurWriteAsync(entity, known, ct))
                throw;
            using var written = await PutStatusAsync(entity, ct);
            known.SetStatus(entity.Metadata.Uid, hash);
            return KubernetesJson.Deserialize<T>(written.RootElement);
        }
    }

    private Task<JsonDocument> PutStatusAsync<T>(T entity, CancellationToken ct) where T : class, IKubernetesObject<V1ObjectMeta>
        => WriteAsync(entity, () => ApiRequest.ReadAsync(client, HttpMethod.Put, $"{PathOf(entity)}/status",
            Body(Utf8Json.Serialize(entity), ApiRequest.Json), ApiRequest.Json,
            $"Status update of {entity.Kind} {entity.Metadata.NamespaceProperty}/{entity.Metadata.Name}", ApiRequest.ObjectTimeout, ct), VersionOf);

    private static string? VersionOf(JsonDocument answer)
        => answer.RootElement.GetProperty("metadata").GetProperty("resourceVersion").GetString();

    private static ByteArrayContent Body(byte[] json, string mediaType)
        => new(json) { Headers = { ContentType = new MediaTypeHeaderValue(mediaType) } };

    private static string PathOf<T>(T entity) where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var gvk = GroupVersionKind.Of<T>();
        var ns = entity.Metadata.NamespaceProperty;
        var api = gvk.IsCoreGroup ? $"api/{gvk.Version}" : $"apis/{gvk.Group}/{gvk.Version}";
        var scope = string.IsNullOrEmpty(ns) ? "" : $"namespaces/{Uri.EscapeDataString(ns)}/";
        return $"{api}/{scope}{gvk.PluralName}/{Uri.EscapeDataString(entity.Metadata.Name)}";
    }

    /// <summary>True when the stored status is the one this process last wrote; the entity then takes
    /// the stored resourceVersion. False when unknown (nothing written since the start) or changed.</summary>
    private async Task<bool> StatusUnchangedSinceOurWriteAsync<T>(T entity, Known known, CancellationToken ct)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        if (known.StatusOf(entity.Metadata.Uid) is not { } written)
            return false;
        var stored = await GetAsync<T>(entity.Metadata.Name, entity.Metadata.NamespaceProperty, ct);
        if (stored is null || stored.Metadata.Uid != entity.Metadata.Uid || StatusHash(stored) != written)
            return false;
        entity.Metadata.ResourceVersion = stored.Metadata.ResourceVersion;
        return true;
    }

    public async Task<T> PatchStatusAsync<T>(T entity, IReadOnlyDictionary<string, object?> statusPatch, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        SetGvk(entity);
        var gvk = GroupVersionKind.Of<T>();
        var ns = entity.Metadata.NamespaceProperty;
        var name = entity.Metadata.Name;

        var metadata = new Dictionary<string, object?>();
        if (!string.IsNullOrEmpty(entity.Metadata.ResourceVersion))
            metadata["resourceVersion"] = entity.Metadata.ResourceVersion;
        var body = new Dictionary<string, object?> { ["metadata"] = metadata, ["status"] = statusPatch };
        var result = await WriteAsync(entity, async () => Typed<T>(await client.CustomObjects.PatchNamespacedCustomObjectStatusAsync(
            new V1Patch(KubernetesJson.Serialize(body), V1Patch.PatchType.MergePatch),
            gvk.Group, gvk.Version, ns, gvk.PluralName, name, cancellationToken: ct)));

        entity.Metadata.ResourceVersion = result.Metadata.ResourceVersion;
        // The stored status changed behind the hash cache: the next full write must not be skipped.
        KnownOf<T>(ns, name)?.SetStatus(entity.Metadata.Uid, null);
        return result;
    }

    public async Task<T> PatchMetadataAsync<T>(T entity, IReadOnlyDictionary<string, string?> annotations, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        if (annotations.Count == 0)
            return entity;
        var result = await SendPatchAsync(entity, MetadataPatch(entity, annotations), ct);
        entity.Metadata.Annotations = result.Metadata.Annotations;
        return result;
    }

    public Task<T> PatchAsync<T>(T entity, IReadOnlyList<Dictionary<string, object?>> operations, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var ops = new List<Dictionary<string, object?>>();
        if (!string.IsNullOrEmpty(entity.Metadata.ResourceVersion))
            ops.Add(JsonPatch.Test("/metadata/resourceVersion", entity.Metadata.ResourceVersion));
        ops.AddRange(operations);
        return SendPatchAsync(entity, ops, ct);
    }

    private async Task<T> SendPatchAsync<T>(T entity, List<Dictionary<string, object?>> operations, CancellationToken ct)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        SetGvk(entity);
        var gc = Generic<T>();
        var patch = new V1Patch(KubernetesJson.Serialize(operations), V1Patch.PatchType.JsonPatch);
        var ns = entity.Metadata.NamespaceProperty;
        var result = await WriteAsync(entity, () => string.IsNullOrEmpty(ns)
            ? gc.PatchAsync<T>(patch, entity.Metadata.Name, ct)
            : gc.PatchNamespacedAsync<T>(patch, ns, entity.Metadata.Name, ct));
        entity.Metadata.ResourceVersion = result.Metadata.ResourceVersion;
        return result;
    }

    public async Task<T> ApplyStatusAsync<T>(T entity, string fieldManager, IReadOnlyDictionary<string, object?> status, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        SetGvk(entity);
        var gvk = GroupVersionKind.Of<T>();
        var ns = entity.Metadata.NamespaceProperty;
        var name = entity.Metadata.Name;
        var body = new Dictionary<string, object?>
        {
            ["apiVersion"] = entity.ApiVersion,
            ["kind"] = entity.Kind,
            ["metadata"] = new Dictionary<string, object?> { ["name"] = name, ["namespace"] = ns },
            ["status"] = status,
        };
        var result = await WriteAsync(entity, async () => Typed<T>(await client.CustomObjects.PatchNamespacedCustomObjectStatusAsync(
            new V1Patch(KubernetesJson.Serialize(body), V1Patch.PatchType.ApplyPatch),
            gvk.Group, gvk.Version, ns, gvk.PluralName, name, fieldManager: fieldManager, force: true, cancellationToken: ct)));
        entity.Metadata.ResourceVersion = result.Metadata.ResourceVersion;
        // The stored status changed behind the hash cache of the other writers.
        KnownOf<T>(ns, name)?.SetStatus(entity.Metadata.Uid, null);
        return result;
    }

    /// <summary>The custom-objects API returns the object as a loosely typed JSON document.</summary>
    private static T Typed<T>(object answer) => KubernetesJson.Deserialize<T>((JsonElement)answer);

    /// <summary>The JSON Patch operations: the resourceVersion test, then one operation per key
    /// (RFC 6901 escaping: ~ as ~0, / as ~1 — annotation keys carry a /).</summary>
    internal static List<Dictionary<string, object?>> MetadataPatch<T>(T entity, IReadOnlyDictionary<string, string?> annotations)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var ops = new List<Dictionary<string, object?>>();
        if (!string.IsNullOrEmpty(entity.Metadata.ResourceVersion))
            ops.Add(JsonPatch.Test("/metadata/resourceVersion", entity.Metadata.ResourceVersion));
        var current = entity.Metadata.Annotations;
        if (current is null && annotations.Any(a => a.Value is not null))
        {
            ops.Add(new()
            {
                ["op"] = "add",
                ["path"] = "/metadata/annotations",
                ["value"] = annotations.Where(a => a.Value is not null).ToDictionary(a => a.Key, a => a.Value)
            });
            return ops;
        }
        foreach (var (key, value) in annotations)
        {
            var path = "/metadata/annotations/" + JsonPatch.Escape(key);
            if (value is null)
            {
                if (current?.ContainsKey(key) == true)
                    ops.Add(new() { ["op"] = "remove", ["path"] = path });
            }
            else
                ops.Add(new() { ["op"] = "add", ["path"] = path, ["value"] = value });
        }
        return ops;
    }

    /// <summary>Drops what is known of a deleted object, so a future
    /// object reusing the name starts clean. Called by the runtime on deletion.</summary>
    public void ForgetStatusHashes(string? ns, string name)
    {
        foreach (var key in _known.Keys.Where(k => k.Name == name && k.Namespace == ns))
            _known.TryRemove(key, out _);
    }

    // Cache the Status property lookup per closed type (it ran on every status write).
    private static readonly ConcurrentDictionary<Type, System.Reflection.PropertyInfo?> _statusProps = new();

    private static UInt128? StatusHash<T>(T entity)
    {
        var statusProp = _statusProps.GetOrAdd(typeof(T), t => t.GetProperty("Status"));
        var status = statusProp?.GetValue(entity);
        return status is null ? null : Hash(Utf8Json.Serialize(status));
    }

    /// <summary>Half of a SHA-256: enough to tell two documents apart for ever.</summary>
    private static UInt128 Hash(byte[] json)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(json, hash);
        return BinaryPrimitives.ReadUInt128LittleEndian(hash);
    }

    public async Task DeleteAsync<T>(T entity, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        // This pod, not the one its StatefulSet may have put in its place meanwhile.
        if (entity is V1Pod { Metadata.Uid: { Length: > 0 } uid })
        {
            await DeletePodCoreAsync(entity.Metadata.Name, entity.Metadata.NamespaceProperty, null, uid, ct);
            return;
        }

        var gc = Generic<T>();
        var ns = entity.Metadata.NamespaceProperty;
        var name = entity.Metadata.Name;
        try
        {
            // With a finalizer the object stays, at a version the answer does not always give.
            await WriteAsync(entity, () => string.IsNullOrEmpty(ns)
                ? gc.DeleteAsync<T>(name, ct)
                : gc.DeleteNamespacedAsync<T>(ns, name, ct), _ => null);
        }
        catch (HttpOperationException e) when (e.Response.StatusCode == HttpStatusCode.NotFound)
        {
            // already gone — idempotent delete
        }
    }

    public async Task<T> ApplyAsync<T>(T entity, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        using var applied = await WriteAsync(entity, () => SendApplyAsync(entity, Desired(entity), dryRun: false, ct), VersionOf);
        return KubernetesJson.Deserialize<T>(applied.RootElement);
    }

    public async Task<T> DryRunApplyAsync<T>(T entity, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        using var merged = await SendApplyAsync(entity, Desired(entity), dryRun: true, ct);
        return KubernetesJson.Deserialize<T>(merged.RootElement);
    }

    /// <summary>The last apply of <see cref="EnsureAppliedAsync{T}"/>: what was asked, and the object and
    /// version it left.</summary>
    private sealed record Applied(UInt128 Desired, string? Uid, string Version, DateTimeOffset Until);

    private readonly ConcurrentDictionary<(string ApiVersion, string Kind, string? Namespace, string Name), Applied> _applied = new();

    /// <summary>How long an unchanged child goes without a full apply, within 20 %, drawn for each apply:
    /// the children of a fleet do not all come back together.</summary>
    private static readonly TimeSpan FullApplyInterval = TimeSpan.FromMinutes(12.5);

    public async Task EnsureAppliedAsync<T>(T entity, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var body = Desired(entity);
        var desired = Hash(body);
        var key = (entity.ApiVersion, entity.Kind, entity.Metadata.NamespaceProperty, entity.Metadata.Name);
        // Equality, not "at least": any version but ours means that someone wrote the object since, or that
        // the watch does not show our own write yet.
        if (_applied.TryGetValue(key, out var last)
            && last.Desired == desired
            && _time.GetUtcNow() < last.Until
            && cache is not null
            && cache.TryGetChild(entity.Kind, entity.Metadata.NamespaceProperty, entity.Metadata.Name, out var live)
            && live is { Deleting: false }
            && live.Uid == last.Uid
            && live.ResourceVersion == last.Version)
            return;

        _applied.TryRemove(key, out _);
        using var applied = await WriteAsync(entity, () => SendApplyAsync(entity, body, dryRun: false, ct), VersionOf);
        if (cache is null || VersionOf(applied) is not { } version)
            return;
        var now = _time.GetUtcNow();
        // A child applied no more (deleted, renamed) leaves here.
        foreach (var (overdue, _) in _applied.Where(a => a.Value.Until < now - FullApplyInterval))
            _applied.TryRemove(overdue, out _);
        _applied[key] = new Applied(desired, applied.RootElement.GetProperty("metadata").GetProperty("uid").GetString(), version,
            now + Jitter.Around(FullApplyInterval, 0.2));
    }

    /// <summary>The applied configuration: server-side apply rejects resourceVersion and managedFields.</summary>
    private static byte[] Desired<T>(T entity) where T : class, IKubernetesObject<V1ObjectMeta>
    {
        SetGvk(entity);
        entity.Metadata.ResourceVersion = null;
        entity.Metadata.ManagedFields = null;
        return Utf8Json.Serialize(entity);
    }

    private Task<JsonDocument> SendApplyAsync<T>(T entity, byte[] desired, bool dryRun, CancellationToken ct)
        where T : class, IKubernetesObject<V1ObjectMeta>
        => ApiRequest.ReadAsync(client, HttpMethod.Patch,
            $"{PathOf(entity)}?fieldManager=mssql-operator&force=true{(dryRun ? "&dryRun=All" : "")}",
            Body(desired, "application/apply-patch+yaml"), ApiRequest.Json,
            $"Server-side apply of {entity.Kind} {entity.Metadata.NamespaceProperty}/{entity.Metadata.Name}", ApiRequest.ObjectTimeout, ct);

    public async Task PatchPodLabelsAsync(string name, string @namespace, IReadOnlyDictionary<string, string> labels, CancellationToken ct = default)
    {
        var patch = new V1Patch(
            KubernetesJson.Serialize(new { metadata = new { labels } }),
            V1Patch.PatchType.MergePatch);
        await client.CoreV1.PatchNamespacedPodAsync(patch, name, @namespace, cancellationToken: ct);
    }

    public async Task PatchPodAnnotationsAsync(string name, string @namespace, IReadOnlyDictionary<string, string?> annotations, CancellationToken ct = default)
    {
        var patch = new V1Patch(
            KubernetesJson.Serialize(new { metadata = new { annotations } }),
            V1Patch.PatchType.MergePatch);
        await client.CoreV1.PatchNamespacedPodAsync(patch, name, @namespace, cancellationToken: ct);
    }

    public async Task DeleteStatefulSetOrphanAsync(string name, string @namespace, CancellationToken ct = default)
    {
        try
        {
            await client.AppsV1.DeleteNamespacedStatefulSetAsync(
                name, @namespace, propagationPolicy: "Orphan", cancellationToken: ct);
        }
        catch (HttpOperationException e) when (e.Response.StatusCode == HttpStatusCode.NotFound)
        {
            // already gone — idempotent delete
        }
    }

    public Task DeletePodAsync(string name, string @namespace, int gracePeriodSeconds, CancellationToken ct = default, string? uid = null)
        => DeletePodCoreAsync(name, @namespace, gracePeriodSeconds, uid, ct);

    public Task ForceDeletePodAsync(string name, string @namespace, CancellationToken ct = default, string? uid = null)
        => DeletePodCoreAsync(name, @namespace, 0, uid, ct);

    private async Task DeletePodCoreAsync(string name, string @namespace, int? gracePeriodSeconds, string? uid, CancellationToken ct)
    {
        // Every option goes in the body: with a body, the API server ignores the query parameters.
        var options = new V1DeleteOptions
        {
            GracePeriodSeconds = gracePeriodSeconds,
            PropagationPolicy = "Background",
            Preconditions = uid is null ? null : new V1Preconditions { Uid = uid },
        };
        try
        {
            await client.CoreV1.DeleteNamespacedPodAsync(name, @namespace, options, cancellationToken: ct);
        }
        catch (HttpOperationException e) when (e.Response.StatusCode == HttpStatusCode.NotFound)
        {
            // already gone — idempotent delete
        }
        catch (HttpOperationException e) when (uid is not null && e.Response.StatusCode == HttpStatusCode.Conflict)
        {
            // The name belongs to another pod: the one asked for is gone, and its successor stays.
        }
    }

    private static void SetGvk<T>(T entity) where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var gvk = GroupVersionKind.Of<T>();
        entity.ApiVersion = gvk.ApiVersion;
        entity.Kind = gvk.Kind;
    }
}
