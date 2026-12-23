using System.Collections.Concurrent;
using k8s;
using k8s.Models;
using MsSqlOperator.Operator.Client;

namespace MsSqlOperator.Tests.Fakes;

/// <summary>
/// Hand-written fake for <see cref="IKubernetesClient"/> (replaces Moq). Configure return values
/// with the <c>Set*</c> helpers; assert interactions on the public <c>*Calls</c> lists.
/// </summary>
public sealed class FakeKubernetesClient : FakeBase, IKubernetesClient
{
    // Configured GetAsync responses, keyed by (type, name, namespace). A present key with a null
    // value means "configured to return null"; an absent key also returns null.
    private readonly ConcurrentDictionary<(string Type, string? Name, string? Ns), object?> _gets = new();
    private readonly Dictionary<(string Type, string? Selector), object> _lists = new();     // -> IList<T>
    private readonly Dictionary<(string Type, string? Selector), object> _listFuncs = new(); // -> Func<IList<T>>
    private readonly Dictionary<string, object> _createReturns = new(); // type -> override return
    private readonly Dictionary<string, object> _applyReturns = new();

    /// <summary>When true, Create/Update write the entity into an in-memory store keyed by
    /// (type, name, namespace) and Get reads it back — emulating a real API server round-trip.</summary>
    public bool StoreWrites { get; set; }
    private readonly ConcurrentDictionary<(string Type, string? Name, string? Ns), object> _store = new();

    public readonly List<(string Type, string Name, string? Ns)> GetCalls = [];
    public readonly List<(string Type, string? Ns, string? LabelSelector)> ListCalls = [];
    public readonly List<object> CreateCalls = [];
    public readonly List<object> UpdateCalls = [];
    public readonly List<object> UpdateStatusCalls = [];
    public readonly List<object> DeleteCalls = [];
    public readonly List<object> ApplyCalls = [];
    public readonly List<(string Name, string Ns)> ForceDeletePodCalls = [];
    public readonly List<(string Name, string Ns)> DeleteStatefulSetOrphanCalls = [];
    public readonly List<(string Name, string Ns, IReadOnlyDictionary<string, string> Labels)> PatchPodLabelsCalls = [];
    public readonly List<(string? Ns, string Name)> ForgetStatusHashesCalls = [];

    // ── Configuration ───────────────────────────────────────────────────
    public void SetGet<T>(string name, string? ns, T? value) => _gets[(typeof(T).Name, name, ns)] = value;

    private readonly ConcurrentDictionary<(string Type, string? Name, string? Ns), Exception> _getFailures = [];

    /// <summary>When true, every GetAsync waits until cancelled (an API server that never answers).</summary>
    public bool GetHangs { get; set; }

    /// <summary>GetAsync of this object throws <paramref name="failure"/> (API error, timeout).</summary>
    public void SetGetFailure<T>(string name, string? ns, Exception failure) => _getFailures[(typeof(T).Name, name, ns)] = failure;

    /// <summary>Pre-load an object into the in-memory store (keyed by its metadata) so a later Get
    /// returns it. Use with <see cref="StoreWrites"/> to emulate an existing object.</summary>
    public void Seed<T>(T entity) where T : IKubernetesObject<V1ObjectMeta>
        => _store[Key(entity)] = entity!;
    public void SetList<T>(IList<T> items, string? labelSelector = null) => _lists[(typeof(T).Name, labelSelector)] = items;
    /// <summary>Configure a list result computed per call (e.g. to return different items across calls).</summary>
    public void SetListFunc<T>(Func<IList<T>> func, string? labelSelector = null) => _listFuncs[(typeof(T).Name, labelSelector)] = func;
    public void SetCreateReturn<T>(T value) => _createReturns[typeof(T).Name] = value!;
    public void SetApplyReturn<T>(T value) => _applyReturns[typeof(T).Name] = value!;

    // ── Interface ───────────────────────────────────────────────────────
    public async Task<T?> GetAsync<T>(string name, string? @namespace = null, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var key = (typeof(T).Name, name, @namespace);
        await Reply([typeof(T).Name, name, @namespace], () => GetCalls.Add(key), ct);
        if (_getFailures.TryGetValue(key, out var failure))
            throw failure;
        if (GetHangs)
            await Task.Delay(Timeout.Infinite, ct);
        return StoreWrites && _store.TryGetValue(key, out var stored) ? (T)stored : (T?)_gets.GetValueOrDefault(key);
    }

    /// <summary>The items configured for this type and this selector, less those of another namespace. An
    /// API server would filter by labels; this fake cannot tell what the test meant, so a list configured
    /// for this type under another selector only is an error and not an empty answer.</summary>
    public Task<IList<T>> ListAsync<T>(string? @namespace = null, string? labelSelector = null, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
        => Reply<IList<T>>([typeof(T).Name, @namespace, labelSelector], () =>
        {
            var type = typeof(T).Name;
            ListCalls.Add((type, @namespace, labelSelector));
            var items = _listFuncs.TryGetValue((type, labelSelector), out var f) ? ((Func<IList<T>>)f)()
                : _lists.TryGetValue((type, labelSelector), out var v) ? (IList<T>)v
                : null;
            if (items is null)
            {
                var others = _lists.Keys.Concat(_listFuncs.Keys).Where(k => k.Type == type).Select(k => $"'{k.Selector}'").ToList();
                return others.Count == 0 ? []
                    : throw new InvalidOperationException(
                        $"fake: {type} listed with the selector '{labelSelector}', but the test configured {string.Join(", ", others)}");
            }
            return @namespace is null ? items
                : [.. items.Where(i => i.Metadata?.NamespaceProperty is not { } ns || ns == @namespace)];
        }, ct);

    /// <summary>What the next creations fail with (null: they succeed).</summary>
    public Func<object, Exception?>? CreateFailure { get; set; }

    public Task<T> CreateAsync<T>(T entity, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
        => Reply([typeof(T).Name, entity], () =>
        {
            if (CreateFailure?.Invoke(entity) is { } failure)
                throw failure;
            CreateCalls.Add(entity);
            Store(entity);
            return _createReturns.TryGetValue(typeof(T).Name, out var v) ? (T)v : entity;
        }, ct);

    public Task<T> UpdateAsync<T>(T entity, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var refusal = MsSqlOperator.Operator.Client.JsonPatch.NoPut(typeof(T));
        return Reply([typeof(T).Name, entity], () =>
        {
            if (refusal is not null)
                throw new InvalidOperationException($"PUT of a {typeof(T).Name} refused: {refusal}");
            UpdateCalls.Add(entity);
            Store(entity);
            return entity;
        }, ct, roundTrips: refusal is null ? 1 : 0);
    }

    public readonly List<(object Entity, IReadOnlyList<Dictionary<string, object?>> Operations)> PatchCalls = [];

    public Task<T> PatchAsync<T>(T entity, IReadOnlyList<Dictionary<string, object?>> operations, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
        => Reply([typeof(T).Name, entity], () =>
        {
            PatchCalls.Add((entity, operations));
            return entity;
        }, ct);

    public readonly List<(object Entity, IReadOnlyDictionary<string, string?> Annotations)> PatchMetadataCalls = [];

    /// <summary>When set, PatchMetadataAsync throws it (a 409/422 on the resourceVersion test).</summary>
    public Exception? PatchMetadataFailure { get; set; }

    public Task<T> PatchMetadataAsync<T>(T entity, IReadOnlyDictionary<string, string?> annotations, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
        => Reply([typeof(T).Name, entity], () =>
        {
            if (PatchMetadataFailure is not null)
                throw PatchMetadataFailure;
            PatchMetadataCalls.Add((entity, annotations));
            var current = entity.Metadata.Annotations ??= new Dictionary<string, string>();
            foreach (var (key, value) in annotations)
                if (value is null) current.Remove(key);
                else current[key] = value;
            Store(entity);
            return entity;
        }, ct, roundTrips: annotations.Count == 0 ? 0 : 1);

    public readonly List<(object Entity, string FieldManager, IReadOnlyDictionary<string, object?> Status)> ApplyStatusCalls = [];

    public Task<T> ApplyStatusAsync<T>(T entity, string fieldManager, IReadOnlyDictionary<string, object?> status, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
        => Reply([typeof(T).Name, entity, fieldManager], () =>
        {
            ApplyStatusCalls.Add((entity, fieldManager, status));
            _writtenStatuses.TryRemove(StatusKey(entity), out _);
            if (NextStatusResourceVersion is { } resourceVersion)
                entity.Metadata.ResourceVersion = resourceVersion;
            return entity;
        }, ct);

    /// <summary>When set, UpdateStatusAsync returns a copy carrying this resourceVersion, as the API
    /// server does — the caller must report it to avoid a 409 on its next write.</summary>
    public string? NextStatusResourceVersion { get; set; }

    /// <summary>The status writes that reach the API server. As the real client, a status equal to the
    /// last one written costs nothing: it is in <see cref="UpdateStatusCalls"/>, not here.</summary>
    public readonly List<object> StatusWrites = [];
    private readonly ConcurrentDictionary<(string Type, string? Ns, string? Name, string? Uid), string> _writtenStatuses = new();

    private static (string Type, string? Ns, string? Name, string? Uid) StatusKey<T>(T entity) where T : IKubernetesObject<V1ObjectMeta>
        => (typeof(T).Name, entity.Metadata?.NamespaceProperty, entity.Metadata?.Name, entity.Metadata?.Uid);

    public Task<T> UpdateStatusAsync<T>(T entity, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var status = typeof(T).GetProperty("Status")?.GetValue(entity) is { } value ? KubernetesJson.Serialize(value) : null;
        var unchanged = status is not null && _writtenStatuses.TryGetValue(StatusKey(entity), out var written) && written == status;
        return Reply([typeof(T).Name, entity], () =>
        {
            UpdateStatusCalls.Add(entity);
            if (unchanged)
                return entity;
            StatusWrites.Add(entity);
            if (status is not null)
                _writtenStatuses[StatusKey(entity)] = status;
            if (NextStatusResourceVersion is not { } resourceVersion)
                return entity;
            var copy = KubernetesJson.Deserialize<T>(KubernetesJson.Serialize(entity));
            copy.Metadata.ResourceVersion = resourceVersion;
            return copy;
        }, ct, roundTrips: unchanged ? 0 : 1);
    }

    /// <summary>Every status patch, with its keys, in order.</summary>
    public readonly List<(object Entity, IReadOnlyDictionary<string, object?> Patch)> PatchStatusCalls = [];

    /// <summary>Makes every status patch fail (a 409, a 5xx, a timeout): the intention is not persisted.</summary>
    public Exception? PatchStatusFailure { get; set; }

    public Task<T> PatchStatusAsync<T>(T entity, IReadOnlyDictionary<string, object?> statusPatch, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
        => Reply([typeof(T).Name, entity], () =>
        {
            if (PatchStatusFailure is not null)
                throw PatchStatusFailure;
            PatchStatusCalls.Add((entity, statusPatch));
            _writtenStatuses.TryRemove(StatusKey(entity), out _);
            return entity;
        }, ct);

    public Task DeleteAsync<T>(T entity, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
        => Reply([typeof(T).Name, entity], () => DeleteCalls.Add(entity), ct);

    public readonly List<(string Name, string Ns, int GracePeriodSeconds)> DeletePodCalls = [];

    /// <summary>The UID precondition of each pod deletion, graceful or forced (null: none).</summary>
    public readonly List<string?> DeletePodUids = [];

    public Task DeletePodAsync(string name, string @namespace, int gracePeriodSeconds, CancellationToken ct = default, string? uid = null)
        => Reply([name, @namespace, gracePeriodSeconds, uid], () =>
        {
            DeletePodCalls.Add((name, @namespace, gracePeriodSeconds));
            DeletePodUids.Add(uid);
        }, ct);

    public Task ForceDeletePodAsync(string name, string @namespace, CancellationToken ct = default, string? uid = null)
        => Reply([name, @namespace, uid], () =>
        {
            ForceDeletePodCalls.Add((name, @namespace));
            DeletePodUids.Add(uid);
        }, ct);

    public Task DeleteStatefulSetOrphanAsync(string name, string @namespace, CancellationToken ct = default)
        => Reply([name, @namespace], () =>
        {
            DeleteStatefulSetOrphanCalls.Add((name, @namespace));
            // The API server releases the name once the orphan delete completes.
            _store.TryRemove((nameof(V1StatefulSet), name, @namespace), out _);
            _gets.TryRemove((nameof(V1StatefulSet), name, @namespace), out _);
        }, ct);

    public void ForgetStatusHashes(string? @namespace, string name)
    {
        ForgetStatusHashesCalls.Add((@namespace, name));
        foreach (var key in _writtenStatuses.Keys.Where(k => k.Ns == @namespace && k.Name == name))
            _writtenStatuses.TryRemove(key, out _);
    }

    public Task PatchPodLabelsAsync(string name, string @namespace, IReadOnlyDictionary<string, string> labels, CancellationToken ct = default)
        => Reply([name, @namespace], () => PatchPodLabelsCalls.Add((name, @namespace, labels)), ct);

    public readonly List<(string Name, string Ns, IReadOnlyDictionary<string, string?> Annotations)> PatchPodAnnotationsCalls = [];

    /// <summary>When set, PatchPodAnnotationsAsync throws it (RBAC refusal, API error).</summary>
    public Exception? PatchPodAnnotationsFailure { get; set; }

    public Task PatchPodAnnotationsAsync(string name, string @namespace, IReadOnlyDictionary<string, string?> annotations, CancellationToken ct = default)
        => Reply([name, @namespace], () =>
        {
            if (PatchPodAnnotationsFailure is not null)
                throw PatchPodAnnotationsFailure;
            PatchPodAnnotationsCalls.Add((name, @namespace, annotations));
        }, ct);

    private readonly Dictionary<string, Func<Exception>> _applyFailures = [];

    /// <summary>Every apply of this kind fails with what <paramref name="failure"/> returns; null ends it.</summary>
    public void SetApplyFailure<T>(Func<Exception>? failure)
    {
        if (failure is null)
            _applyFailures.Remove(typeof(T).Name);
        else
            _applyFailures[typeof(T).Name] = failure;
    }

    public Task<T> ApplyAsync<T>(T entity, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
        => Reply([typeof(T).Name, entity], () =>
        {
            if (_applyFailures.TryGetValue(typeof(T).Name, out var failure))
                throw failure();
            ApplyCalls.Add(entity);
            return _applyReturns.TryGetValue(typeof(T).Name, out var v) ? (T)v : entity;
        }, ct);

    /// <summary>The applies the real client is free to skip when nothing changed. They are in
    /// <see cref="ApplyCalls"/> too: this fake skips none.</summary>
    public readonly List<object> EnsureAppliedCalls = [];

    public Task EnsureAppliedAsync<T>(T entity, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
        => Reply([typeof(T).Name, entity], () =>
        {
            if (_applyFailures.TryGetValue(typeof(T).Name, out var failure))
                throw failure();
            EnsureAppliedCalls.Add(entity);
            ApplyCalls.Add(entity);
        }, ct);

    public readonly List<object> DryRunApplyCalls = [];

    /// <summary>What a dry-run apply returns; null ⇒ the entity itself.</summary>
    public Func<object, object>? DryRunApplyResult { get; set; }

    public Task<T> DryRunApplyAsync<T>(T entity, CancellationToken ct = default)
        where T : class, IKubernetesObject<V1ObjectMeta>
        => Reply([typeof(T).Name, entity], () =>
        {
            DryRunApplyCalls.Add(entity);
            return DryRunApplyResult is { } result ? (T)result(entity) : entity;
        }, ct);

    private static (string, string?, string?) Key<T>(T entity) where T : IKubernetesObject<V1ObjectMeta>
        => (typeof(T).Name, entity.Metadata?.Name, entity.Metadata?.NamespaceProperty);

    private void Store<T>(T entity) where T : class, IKubernetesObject<V1ObjectMeta>
    {
        if (StoreWrites) _store[Key(entity)] = entity;
    }

    // ── Assertion helpers (typed views over the recorded calls) ─────────
    public IEnumerable<T> Created<T>() => CreateCalls.OfType<T>();
    public IEnumerable<T> Updated<T>() => UpdateCalls.OfType<T>();
    public IEnumerable<T> StatusUpdated<T>() => UpdateStatusCalls.OfType<T>();
    public IEnumerable<T> Deleted<T>() => DeleteCalls.OfType<T>();
    public IEnumerable<T> Applied<T>() => ApplyCalls.OfType<T>();
}
