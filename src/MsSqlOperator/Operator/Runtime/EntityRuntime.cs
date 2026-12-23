using System.Collections.Concurrent;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MsSqlOperator.Operator.Abstractions;
using MsSqlOperator.Operator.Client;

namespace MsSqlOperator.Operator.Runtime;

/// <summary>
/// Reconciliation runtime for a single custom-resource type: watches the resource cluster-wide
/// (list → watch → relist on 410), feeds a <see cref="WorkQueue"/>, and runs worker
/// loops that read the object, manage the finalizer, and dispatch to the controller.
/// <para>
/// A pass reads the object from the API server, or takes the one the watch delivered when nothing is at
/// stake (<see cref="FromWatch"/>). What the watch delivered is also the cache of the kind
/// (<see cref="IResourceCache"/>): those instances are shared and never changed, so a controller, which
/// changes the object it is given, always receives one of its own.
/// </para>
/// </summary>
public sealed class EntityRuntime<TEntity>(
    IKubernetes raw,
    IServiceProvider services,
    ILogger<EntityRuntime<TEntity>> logger,
    int workerCount = 2,
    TimeSpan defaultResync = default,
    TimeSpan reconcileTimeout = default,
    TimeSpan maxBackoff = default,
    TimeProvider? time = null)
    : IEntityRuntime, IEntityCache<TEntity>, IDisposable
    where TEntity : class, IKubernetesObject<V1ObjectMeta>, new()
{
    private readonly GroupVersionKind _gvk = GroupVersionKind.Of<TEntity>();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly WorkQueue _queue = new(time, maxBackoff > TimeSpan.Zero ? maxBackoff : null);

    /// <summary>What the watch last delivered of an object, without its managedFields. A deleted object is
    /// kept until its <c>DeletedAsync</c> has run on it.</summary>
    private sealed record Seen(TEntity Entity, bool Deleted);

    private readonly ConcurrentDictionary<string, Seen> _lastSeen = new();
    private readonly ConcurrentDictionary<string, string> _keyByUid = new(StringComparer.Ordinal);

    /// <summary>The last read of an object from the API server by a pass that ended well: when, and the
    /// intent (spec generation, labels, annotations, finalizers) it carried.</summary>
    private sealed record FreshRead(DateTimeOffset At, V1ObjectMeta Intent);

    private readonly ConcurrentDictionary<string, FreshRead> _freshReads = new();

    /// <summary>How long passes may follow each other without a read of the API server.</summary>
    internal static readonly TimeSpan MaxFreshReadAge = TimeSpan.FromSeconds(60);

    private volatile ResourceWatcher? _watcher;
    private readonly IReconcileMetrics? _metrics = services.GetService<IReconcileMetrics>();

    public string EntityKind => _gvk.Kind;

    /// <summary>
    /// Upper bound on a single reconcile pass. Nothing bounded it: one SQL call without
    /// a timeout — a full backup with CommandTimeout=0, a connection to a dead node retried for 2.6
    /// minutes — held one of the (2) workers of a kind indefinitely. Two such passes starved every
    /// other resource of that kind, including the health checks that detect a dead primary, exactly
    /// during an incident.
    /// </summary>
    private readonly TimeSpan _reconcileTimeout = reconcileTimeout > TimeSpan.Zero
        ? reconcileTimeout
        : TimeSpan.FromMinutes(10);

    /// <summary>Server-side watch rotation: the API server closes the stream after
    /// this many seconds, so a half-dead connection can never become a silent zombie.</summary>
    private const int WatchTimeoutSeconds = 300;

    public async Task RunAsync(CancellationToken ct)
    {
        // The queue is read when metrics are collected, not when a worker finishes an item —
        // with every worker stuck, a value pushed from the worker loop stayed frozen.
        _metrics?.RegisterQueue(_gvk.Kind, () => _queue.Depth, () => _queue.OldestAgeSeconds);
        _metrics?.RegisterInFlight(_gvk.Kind, () => _queue.InFlightOldestAgeSeconds);
        // A queue with work waiting and nothing dequeued for longer than any healthy pass
        // could take fails /healthz, and the kubelet restarts the pod.
        services.GetService<RuntimeLiveness>()?.Register(_gvk.Kind, () => _queue.OldestAgeSeconds,
            TimeSpan.FromTicks(Math.Max((defaultResync > TimeSpan.Zero ? defaultResync : TimeSpan.FromMinutes(5)).Ticks * 3, _reconcileTimeout.Ticks * 2)));

        var stream = new ResourceStream(raw, _gvk.Kind, $"apis/{_gvk.Group}/{_gvk.Version}/{_gvk.PluralName}", logger,
            watchTimeoutSeconds: WatchTimeoutSeconds);
        var watcher = new ResourceWatcher(_gvk.Kind, logger, stream.ListAsync, stream.WatchAsync, SeedFromRelist, EnqueueFromEvent,
            _time, WatchTimeoutSeconds, metrics: _metrics);
        _watcher = watcher;
        var workers = Enumerable.Range(0, workerCount).Select(i => WorkerLoop(i, ct)).ToArray();
        await Task.WhenAll(workers.Append(watcher.RunAsync(ct))).ConfigureAwait(false);
    }

    // ── Cache ───────────────────────────────────────────────────────────

    /// <summary>Whether what the watch delivered can answer for the API server; false on a replica that is
    /// not the leader, which runs no watch.</summary>
    private bool IsCurrent => _watcher is { IsCurrent: true };

    IReadOnlyList<TEntity>? IEntityCache<TEntity>.List(string? @namespace)
        => IsCurrent
            ? _lastSeen.Values
                .Where(s => !s.Deleted && (string.IsNullOrEmpty(@namespace) || s.Entity.Metadata.NamespaceProperty == @namespace))
                .Select(s => s.Entity)
                .ToList()
            : null;

    bool IEntityCache<TEntity>.TryGet(string @namespace, string name, out TEntity? entity)
    {
        entity = null;
        if (!IsCurrent)
            return false;
        if (_lastSeen.TryGetValue($"{@namespace}/{name}", out var seen) && !seen.Deleted)
            entity = seen.Entity;
        return true;
    }

    // ── Watch (list → watch → relist), via the shared ResourceWatcher ────

    /// <summary>An object of the watch, as it is kept: without its managedFields, a third of its size that
    /// nothing reads.</summary>
    private static TEntity Read(System.Text.Json.JsonElement element)
    {
        var item = KubernetesJson.Deserialize<TEntity>(element);
        item.Metadata.ManagedFields = null;
        return item;
    }

    /// <summary>
    /// Seeds the queue from a full relist and detects deletions missed while the watch was down
    /// (known keys absent from the list are enqueued — the worker sees the 404 and
    /// fires DeletedAsync + purges bookkeeping). One malformed CR is skipped, not fatal.
    /// </summary>
    private void SeedFromRelist(IReadOnlyList<System.Text.Json.JsonElement> items)
    {
        var listedKeys = new HashSet<string>();
        var changedKeys = new List<(string Key, bool Urgent)>();
        foreach (var element in items)
        {
            TEntity item;
            try
            {
                item = Read(element);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Skipping malformed {Kind} item in list response", _gvk.Kind);
                continue;
            }

            var key = Key(item);
            listedKeys.Add(key);
            // A relist (startup, 410, a silent watch) re-enqueued every CR — one SQL pass each,
            // a thundering herd on every reconnection. Only what is new, or changed in its intent
            // (generation, labels, annotations, finalizers, deletion), is enqueued; the others follow
            // their resync.
            var changed = !_lastSeen.TryGetValue(key, out var previous) || previous.Deleted || !IsStatusOnlyChange(previous.Entity, item);
            Remember(key, item);
            if (changed)
                changedKeys.Add((key, IsInIncident(item)));
        }

        // A new leader has the whole fleet to reconcile at once: what is in an incident goes first.
        foreach (var (key, urgent) in changedKeys.OrderByDescending(c => c.Urgent))
            _queue.Add(key, urgent);

        foreach (var deletedKey in ComputeDeletedKeys(_lastSeen.Keys, listedKeys))
        {
            if (_lastSeen.TryGetValue(deletedKey, out var last))
                _lastSeen[deletedKey] = last with { Deleted = true };
            _queue.Add(deletedKey);
        }
    }

    /// <summary>Keys we believed existed that a fresh list no longer contains.</summary>
    internal static List<string> ComputeDeletedKeys(IEnumerable<string> knownKeys, IReadOnlySet<string> listedKeys)
        => knownKeys.Where(k => !listedKeys.Contains(k)).ToList();

    // Deserialization failures here are tolerated by the watch session (logged + skipped per-event).
    private void EnqueueFromEvent(string eventType, System.Text.Json.JsonElement objectElement)
    {
        var item = Read(objectElement);
        var key = Key(item);
        _lastSeen.TryGetValue(key, out var previous);

        // A pass read a newer version of the object before its event arrived: it acted on it already.
        if (previous is { Deleted: false } && previous.Entity.Metadata.ResourceVersion != item.Metadata.ResourceVersion
            && ResourceVersions.IsAtLeast(previous.Entity.Metadata.ResourceVersion, item.Metadata.ResourceVersion))
            return;

        Remember(key, item, deleted: eventType == "DELETED");

        // A MODIFIED event that changes nothing but the status carries no new intent: it is almost
        // always our own status write. Re-enqueueing it turned any status that differs between two
        // passes into a tight reconcile loop; the periodic requeue still re-observes.
        if (eventType == "MODIFIED" && previous is { Deleted: false } && IsStatusOnlyChange(previous.Entity, item))
            return;

        _queue.Add(key);
    }

    /// <summary>
    /// True when <paramref name="after"/> differs from <paramref name="before"/> only outside spec and
    /// metadata intent: same object, same generation (spec), labels, annotations (pause, approvals),
    /// finalizers and deletion timestamp. Without a generation (no status subresource) nothing can be concluded.
    /// </summary>
    internal static bool IsStatusOnlyChange(TEntity before, TEntity after) => SameIntent(before.Metadata, after.Metadata);

    private static bool SameIntent(V1ObjectMeta a, V1ObjectMeta b)
        => a.Generation is not null
           && a.Generation == b.Generation
           && a.Uid == b.Uid
           && a.DeletionTimestamp == b.DeletionTimestamp
           && SameMap(a.Labels, b.Labels)
           && SameMap(a.Annotations, b.Annotations)
           && (a.Finalizers ?? []).SequenceEqual(b.Finalizers ?? []);

    /// <summary>The intent of an object about to be changed by a controller.</summary>
    private static V1ObjectMeta IntentOf(V1ObjectMeta m) => new()
    {
        Uid = m.Uid,
        Generation = m.Generation,
        DeletionTimestamp = m.DeletionTimestamp,
        Labels = m.Labels is null ? null : new Dictionary<string, string>(m.Labels),
        Annotations = m.Annotations is null ? null : new Dictionary<string, string>(m.Annotations),
        Finalizers = m.Finalizers?.ToList(),
    };

    private static bool IsInIncident(TEntity entity) => entity is IIncidentAware { InIncident: true };

    private static bool SameMap(IDictionary<string, string>? x, IDictionary<string, string>? y)
    {
        if ((x?.Count ?? 0) != (y?.Count ?? 0))
            return false;
        if (x is null || y is null)
            return true;
        foreach (var (k, v) in x)
            if (!y.TryGetValue(k, out var other) || other != v)
                return false;
        return true;
    }

    /// <summary>
    /// Enqueues a parent key (<c>{ns}/{name}</c>) for reconciliation from outside the CR watch —
    /// used by the owned-resource watch to route a child event to its parent runtime. The
    /// <c>WorkQueue</c> dedups, so a storm of child events on one parent collapses to one reconcile.
    /// </summary>
    public void Enqueue(string key) => _queue.Add(key);

    public string? KeyOfUid(string uid)
        => _keyByUid.TryGetValue(uid, out var key) && _lastSeen.TryGetValue(key, out var seen)
           && string.Equals(seen.Entity.Metadata.Uid, uid, StringComparison.Ordinal)
            ? key
            : null;

    /// <summary>
    /// Every Secret, PVC or pod event looked its owner up by UID across every CR of the kind: a scan
    /// of the whole fleet per event. The UID index is kept with the last-seen state.
    /// </summary>
    private void Remember(string key, TEntity item, bool deleted = false)
    {
        if (_lastSeen.TryGetValue(key, out var previous) && previous.Entity.Metadata.Uid is { } previousUid
            && !string.Equals(previousUid, item.Metadata.Uid, StringComparison.Ordinal))
            _keyByUid.TryRemove(previousUid, out _);
        _lastSeen[key] = new Seen(item, deleted);
        if (item.Metadata.Uid is { } uid)
            _keyByUid[uid] = key;
    }

    // ── Workers ─────────────────────────────────────────────────────────

    private async Task WorkerLoop(int index, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            string key;
            try
            {
                key = await _queue.GetAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            // The retry of an urgent pass is urgent too, see WorkQueue.AddWithBackoff.
            var urgent = _queue.IsUrgent(key);
            var success = false;
            // One scope per pass, so every log line of a reconcile (controller, managers)
            // carries the resource and a correlation id. A message template, not a dictionary: the
            // simple console formatter printed a dictionary scope as its type name on every line;
            // the JSON formatter still gets kind, key and reconcileId as separate properties.
            using var logScope = logger.BeginScope("{kind} {key} reconcile={reconcileId}",
                _gvk.Kind, key, Guid.NewGuid().ToString("N")[..12]);
            try
            {
                // Bound the pass. A worker held hostage by one resource is a worker the
                // whole kind no longer has.
                using var pass = CancellationTokenSource.CreateLinkedTokenSource(ct);
                pass.CancelAfter(_reconcileTimeout);
                try
                {
                    success = await ReconcileKey(key, urgent, pass.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && pass.IsCancellationRequested)
                {
                    logger.LogError("Reconcile of {Kind} {Key} exceeded the {Timeout}s budget and was cancelled (worker {Worker})",
                        _gvk.Kind, key, _reconcileTimeout.TotalSeconds, index);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Shutdown — exit quietly, no error log, no failure metric, no backoff.
                _queue.Done(key, resetBackoff: false);
                return;
            }
            catch (Exception e)
            {
                logger.LogError(e, "Reconcile of {Kind} {Key} failed (worker {Worker})", _gvk.Kind, key, index);
            }

            _queue.Done(key, resetBackoff: success);
            if (!success)
            {
                // What went wrong may be the object this pass started from.
                _freshReads.TryRemove(key, out _);
                _queue.AddWithBackoff(key);
            }
        }
    }

    /// <summary>Returns false when the reconcile failed (exception in the caller, or a
    /// controller returning <c>IsSuccess=false</c> — honored).</summary>
    private async Task<bool> ReconcileKey(string key, bool urgent, CancellationToken ct)
    {
        var started = _time.GetTimestamp();
        var (ns, name) = Split(key);

        await using var scope = services.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<IKubernetesClient>();
        var controller = scope.ServiceProvider.GetRequiredService<IEntityController<TEntity>>();
        var finalizer = scope.ServiceProvider.GetService<IEntityFinalizer<TEntity>>();

        var entity = (urgent ? null : FromWatch(key, client, finalizer))
                     ?? await ReadFreshAsync(key, client, name, ns, ct).ConfigureAwait(false);
        if (entity is null)
        {
            // Object is gone. Fire the post-delete hook once with the last-known state,
            // then drop all per-key bookkeeping. The last-known state is
            // dropped only once the hook succeeded — a failure retries it instead of forgetting it.
            if (_lastSeen.TryGetValue(key, out var last))
            {
                await controller.DeletedAsync(Utf8Json.Clone(last.Entity), ct).ConfigureAwait(false);
                // Unless the same name was created again meanwhile.
                _lastSeen.TryRemove(new KeyValuePair<string, Seen>(key, last));
                if (last.Entity.Metadata.Uid is { } lastUid)
                    _keyByUid.TryRemove(lastUid, out _);
            }
            _freshReads.TryRemove(key, out _);
            _queue.Forget(key);
            client.ForgetStatusHashes(ns, name);
            _metrics?.ForgetResource(_gvk.Kind, ns ?? "", name);
            services.GetService<Services.Actuation.PlanStore>()?.Forget(Services.Actuation.PlanStore.Key(_gvk.Kind, ns, name));
            return true;
        }

        var finalizerId = finalizer?.Identifier;
        var legacyIds = finalizer?.LegacyIdentifiers ?? [];
        var finalizers = entity.Metadata.Finalizers ??= [];

        if (entity.Metadata.DeletionTimestamp is null)
        {
            // Ensure our finalizer is present (and migrate away any legacy identifier) before doing
            // real work.
            //
            // This runs BEFORE the pause check. Attaching the finalizer is not a
            // spec→reality convergence — it is what makes an ordered deletion possible at all. When the
            // pause check came first, a CR created with reconcile-paused=true never got a finalizer, so
            // deleting it skipped the very guard rails the finalizer exists for (an availability group
            // could be deleted with its databases still in it, StatefulSet and key secrets GC'd
            // underneath them).
            if (NeedsFinalizer(entity, finalizer) && finalizerId is not null)
            {
                await PatchFinalizersAsync(client, entity, fins =>
                {
                    fins.RemoveAll(legacyIds.Contains);
                    if (!fins.Contains(finalizerId)) fins.Add(finalizerId);
                }, ct).ConfigureAwait(false);
                _queue.Add(key); // re-reconcile with the finalizer set
                return true;
            }

            // Operational pause. While reconcile-paused=true is set, skip the spec→reality
            // convergence so an operator can do manual surgery (split-brain recovery, SMK restore,
            // replica re-provision) without the operator re-applying labels/routing/REQUIRED_SYNC
            // underneath. Deletion is deliberately NOT paused — the else branch below still runs
            // finalizers, so a paused resource can always be deleted.
            if (IsPaused(entity))
            {
                logger.LogInformation("Reconcile of {Kind} {Key} skipped: {Annotation}=true (operational pause)",
                    _gvk.Kind, key, OperatorLabels.PausedAnnotation);
                // A paused resource used to keep advertising its last phase — an AG could
                // show Running/Ready=True while no health check, failover or rolling update was running
                // at all. Say it out loud, in the status and in an event.
                await MarkPausedAsync(client, entity, key, ct).ConfigureAwait(false);
                _queue.AddAfter(key, PausedRequeueInterval);
                return true;
            }

            await ClearPausedAsync(client, entity, key, ct).ConfigureAwait(false);

            var reconciling = _time.GetTimestamp();
            var ok = false;
            try
            {
                var result = await controller.ReconcileAsync(entity, ct).ConfigureAwait(false);
                // A controller returning IsSuccess=false is a real failure — log it
                // and let the worker apply backoff (the previous runtime silently ignored it).
                ok = result.IsSuccess;
                if (!ok)
                {
                    logger.LogWarning("Reconcile of {Kind} {Key} reported failure: {Error}",
                        _gvk.Kind, key, result.ErrorMessage ?? "(no message)");
                    return false;
                }

                _metrics?.RecordLastSuccess(_gvk.Kind, entity.Metadata.NamespaceProperty, entity.Metadata.Name);
                if (result.RequeueAfter is { } requeue)
                    // An interval between passes counts from the start of this one; an urgent delay is
                    // the time to something, counted from now.
                    _queue.AddAfter(key, result.Urgent ? requeue : RemainingInterval(requeue, _time.GetElapsedTime(started)), result.Urgent);
                else if (defaultResync > TimeSpan.Zero)
                    // Terminal success still resyncs (jittered) so drift on owned
                    // resources is repaired without any CR change.
                    _queue.AddAfter(key, Resync(defaultResync));
            }
            finally
            {
                _metrics?.RecordReconciliation(_gvk.Kind, _time.GetElapsedTime(reconciling).TotalSeconds, ok);
            }
        }
        else
        {
            // Deletion requested.
            if (finalizer is not null && finalizerId is not null
                && (finalizers.Contains(finalizerId) || finalizers.Any(legacyIds.Contains)))
            {
                var result = await finalizer.FinalizeAsync(entity, ct).ConfigureAwait(false);
                if (!result.IsSuccess)
                    throw new InvalidOperationException(
                        $"Finalizer for {_gvk.Kind} {key} not complete: {result.ErrorMessage}");

                await PatchFinalizersAsync(client, entity,
                    fins => fins.RemoveAll(f => f == finalizerId || legacyIds.Contains(f)),
                    ct).ConfigureAwait(false);
            }
        }

        return true;
    }

    /// <summary>
    /// The object the watch delivered, when a pass may start from it: nothing new was asked since the last
    /// read of the API server, that read is less than <see cref="MaxFreshReadAge"/> old and its pass did not
    /// fail, no incident, deletion or finalizer is pending, and nothing this process read or wrote since is
    /// newer. Null: read the API server. A pass that acts on a new spec or annotation (approval, pause)
    /// thus always reads it there, and every write of the pass still fails on a resourceVersion that moved.
    /// </summary>
    private TEntity? FromWatch(string key, IKubernetesClient client, IEntityFinalizer<TEntity>? finalizer)
        => IsCurrent
           && _freshReads.TryGetValue(key, out var read) && _time.GetUtcNow() - read.At <= MaxFreshReadAge
           && _lastSeen.TryGetValue(key, out var seen) && !seen.Deleted && seen.Entity is var entity
           && entity.Metadata.DeletionTimestamp is null
           && !NeedsFinalizer(entity, finalizer)
           && !IsInIncident(entity)
           && SameIntent(read.Intent, entity.Metadata)
           && client.IsUpToDate(entity)
            ? Utf8Json.Clone(entity)
            : null;

    private async Task<TEntity?> ReadFreshAsync(string key, IKubernetesClient client, string name, string? ns, CancellationToken ct)
    {
        var at = _time.GetUtcNow();
        var entity = await client.GetAsync<TEntity>(name, ns, ct).ConfigureAwait(false);
        if (entity is null)
            return null;

        entity.Metadata.ManagedFields = null;
        _freshReads[key] = new FreshRead(at, IntentOf(entity.Metadata));
        // Ahead of the watch, or unknown to it: keep a copy, for the owner lookups and DeletedAsync.
        if (!_lastSeen.TryGetValue(key, out var seen)
            || !ResourceVersions.IsAtLeast(seen.Entity.Metadata.ResourceVersion, entity.Metadata.ResourceVersion))
            Remember(key, Utf8Json.Clone(entity));
        return entity;
    }

    private static bool NeedsFinalizer(TEntity entity, IEntityFinalizer<TEntity>? finalizer)
        => finalizer is not null
           && (entity.Metadata.Finalizers?.Contains(finalizer.Identifier) != true
               || entity.Metadata.Finalizers.Any(finalizer.LegacyIdentifiers.Contains));

    /// <summary>What is left of <paramref name="interval"/> after a pass that took
    /// <paramref name="elapsed"/>. Counted from the end of the pass, the health checks of an AG were
    /// 10 s plus a pass apart. Never less than a quarter of it: a pass longer than its interval must not
    /// follow itself without a pause.</summary>
    internal static TimeSpan RemainingInterval(TimeSpan interval, TimeSpan elapsed)
        => interval - elapsed is var left && left > interval / 4 ? left : interval / 4;

    // ── Finalizer patching ──────────────────────────────────────────────

    /// <summary>
    /// Mutates only our finalizer entries via a JSON Patch guarded by a resourceVersion test
    /// finalizers added by third parties are never clobbered or resurrected. On a
    /// 409/412 (concurrent write) the object is re-fetched and the patch retried.
    /// </summary>
    private async Task PatchFinalizersAsync(IKubernetesClient client, TEntity entity, Action<List<string>> mutate, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var fins = entity.Metadata.Finalizers?.ToList() ?? [];
            var before = fins.Count == 0 ? "" : string.Join("\n", fins);
            mutate(fins);
            if (string.Join("\n", fins) == before)
                return; // nothing to change

            object[] ops =
            [
                new { op = "test", path = "/metadata/resourceVersion", value = entity.Metadata.ResourceVersion },
                new { op = "add", path = "/metadata/finalizers", value = fins },
            ];
            var patch = new V1Patch(KubernetesJson.Serialize(ops), V1Patch.PatchType.JsonPatch);

            try
            {
                await raw.CustomObjects.PatchNamespacedCustomObjectAsync(
                    patch, _gvk.Group, _gvk.Version, entity.Metadata.NamespaceProperty,
                    _gvk.PluralName, entity.Metadata.Name, cancellationToken: ct).ConfigureAwait(false);
                return;
            }
            catch (HttpOperationException e) when (
                e.Response.StatusCode is System.Net.HttpStatusCode.Conflict
                    or System.Net.HttpStatusCode.UnprocessableEntity
                && attempt < 3)
            {
                var fresh = await client.GetAsync<TEntity>(entity.Metadata.Name, entity.Metadata.NamespaceProperty, ct)
                    .ConfigureAwait(false);
                if (fresh is null)
                    return; // object vanished — nothing to patch
                entity = fresh;
            }
        }
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    /// <summary>Re-check cadence while a CR is paused, so it resumes promptly once un-paused.</summary>
    private static readonly TimeSpan PausedRequeueInterval = TimeSpan.FromSeconds(30);

    private static bool IsPaused(TEntity entity) =>
        entity.Metadata.Annotations?.TryGetValue(OperatorLabels.PausedAnnotation, out var v) == true
        && string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Surfaces the operational pause in the resource's own status: a
    /// <c>ReconcilePaused</c> condition and Ready=False, plus one Warning event. Without it, a paused
    /// availability group kept reporting Running/Ready=True while health checks, failover and rolling
    /// updates were all switched off — the monitoring said everything was fine.
    /// </summary>
    private async Task MarkPausedAsync(IKubernetesClient client, TEntity entity, string key, CancellationToken ct)
    {
        const string message =
            "Reconciliation is paused by the mssql-operator.evariops.com/reconcile-paused annotation: " +
            "health checks, failover and rolling updates are NOT running for this resource.";

        try
        {
            if (Conditions(entity, create: true) is not { } conditions)
                return;

            var before = conditions.FirstOrDefault(c => c.Type == "ReconcilePaused")?.Status;
            ConditionOps.Set(conditions, "ReconcilePaused", "True", "OperationalPause", message);
            ConditionOps.Set(conditions, "Ready", "False", "ReconcilePaused", message);

            if (before != "True")
            {
                await ApplyPauseConditionsAsync(client, entity, conditions, ct, "Ready").ConfigureAwait(false);
                logger.LogWarning("{Kind} {Key} is paused: {Message}", _gvk.Kind, key, message);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not mark {Kind} {Key} as paused in its status", _gvk.Kind, key);
        }
    }

    /// <summary>
    /// The annotation was removed at 02:11 and the status kept saying, for four hours and
    /// across several automatic failovers, that health checks and failover were NOT running — next to
    /// Ready=True. Nothing ever set the condition back. Ready is the controller's to recompute.
    /// </summary>
    private async Task ClearPausedAsync(IKubernetesClient client, TEntity entity, string key, CancellationToken ct)
    {
        try
        {
            if (!await ClearPausedStatusAsync(client, entity, ct).ConfigureAwait(false))
                return;
            logger.LogInformation("{Kind} {Key} is no longer paused", _gvk.Kind, key);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Could not clear the pause of {Kind} {Key} in its status", _gvk.Kind, key);
        }
    }

    /// <summary>Clears a pause left in the status and writes it; true when it changed something.</summary>
    internal static async Task<bool> ClearPausedStatusAsync(IKubernetesClient client, TEntity entity, CancellationToken ct)
    {
        if (!ClearStalePause(entity))
            return false;
        await ApplyPauseConditionsAsync(client, entity, Conditions(entity, create: false)!, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>The field manager of the runtime's own conditions.</summary>
    internal const string FieldManager = "mssql-operator-runtime";

    /// <summary>
    /// Applies the runtime's conditions only — ReconcilePaused, and Ready while
    /// paused — under its own field manager, and reports the new resourceVersion on the entity. A PUT
    /// of the whole status raced the controller's write of the same pass (409 on every lifted pause)
    /// and could overwrite what it had just set.
    /// </summary>
    private static async Task ApplyPauseConditionsAsync(IKubernetesClient client, TEntity entity,
        List<Entities.Common.ConditionStatus> conditions, CancellationToken ct, params string[] alsoOwned)
    {
        var owned = conditions.Where(c => c.Type == "ReconcilePaused" || alsoOwned.Contains(c.Type)).ToList();
        await client.ApplyStatusAsync(entity, FieldManager,
            new Dictionary<string, object?> { ["conditions"] = owned }, ct).ConfigureAwait(false);
    }

    /// <summary>Sets a ReconcilePaused=True condition left behind by a lifted pause back to False;
    /// true when it changed something.</summary>
    internal static bool ClearStalePause(TEntity entity)
    {
        if (Conditions(entity, create: false) is not { } conditions
            || conditions.FirstOrDefault(c => c.Type == "ReconcilePaused") is not { Status: "True" })
            return false;

        ConditionOps.Set(conditions, "ReconcilePaused", "False", "Resumed",
            "The mssql-operator.evariops.com/reconcile-paused annotation was removed: reconciliation runs again.");
        return true;
    }

    /// <summary>The conditions of the CR. A CR paused before its first successful reconcile has no status
    /// object yet — it used to silently show no ReconcilePaused condition at all, which is exactly
    /// the "monitoring says everything is fine" failure this condition exists to prevent. Created on demand.</summary>
    private static List<Entities.Common.ConditionStatus>? Conditions(TEntity entity, bool create)
        => (entity as IConditionedEntity)?.GetConditions(create);

    /// <summary>±20% jitter to avoid synchronized resync waves after a restart.</summary>
    private static TimeSpan Resync(TimeSpan interval)
        => Runtime.Jitter.Around(interval, 0.2);

    public void Dispose() => _queue.Dispose();

    private static string Key(TEntity e) => $"{e.Metadata.NamespaceProperty}/{e.Metadata.Name}";

    private static (string? Namespace, string Name) Split(string key)
    {
        var slash = key.IndexOf('/');
        return slash < 0 ? (null, key) : (key[..slash], key[(slash + 1)..]);
    }
}
