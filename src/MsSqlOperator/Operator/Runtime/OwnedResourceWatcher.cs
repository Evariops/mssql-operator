using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text.Json;
using k8s;
using k8s.Models;
using Microsoft.Extensions.Logging;
using MsSqlOperator.Operator;
using MsSqlOperator.Operator.Client;
using MsSqlOperator.Services.Kubernetes;
using MsSqlOperator.Services.Metrics;

namespace MsSqlOperator.Operator.Runtime;

/// <summary>
/// A shared multiplexer that watches the operator-managed child resources (StatefulSet,
/// Service, ConfigMap, PodDisruptionBudget, CiliumNetworkPolicy) cluster-wide and, on a change,
/// re-enqueues the owning CR for reconciliation — so drift (e.g. <c>kubectl delete statefulset</c>)
/// is repaired in seconds instead of waiting for the periodic resync. One watch per child type
/// (not per parent runtime) avoids duplicate watches on types owned by both SqlInstance and
/// SqlAvailabilityGroup. Of every child but the pods only the metadata is asked for and kept:
/// nothing else is read, and no Secret data reaches this process. That metadata is also the cache of
/// the children (<see cref="IResourceCache.TryGetChild"/>).
/// </summary>
public sealed partial class OwnedResourceWatcher(
    IEnumerable<IEntityRuntime> runtimes,
    IKubernetes raw,
    OperatorMetrics metrics,
    ILogger<OwnedResourceWatcher> logger,
    TimeProvider? time = null,
    MsSqlOperator.Services.Maintenance.MaintenanceSignals? signals = null)
{
    private readonly IReadOnlyDictionary<string, IEntityRuntime> _runtimesByKind =
        runtimes.ToDictionary(r => r.EntityKind, StringComparer.Ordinal);
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    private readonly record struct ChildKey(string? Namespace, string Name);

    /// <summary>What is kept of a child.</summary>
    /// <param name="Signature">What a change must move to count, see <see cref="SignatureOf"/>: a status
    /// update (e.g. StatefulSet.status.readyReplicas) is not re-enqueued (decision 3). Null: every change
    /// is real.</param>
    /// <param name="Metadata">For <see cref="TryGetChild"/>; null for a pod.</param>
    /// <param name="Parent">A DELETE observed only as an absence from a relist carries no ownerReference
    /// anymore, so the mapping has to be remembered — and dropped once the child is gone, or it grows with
    /// every child ever deleted.</param>
    private sealed record Child(long? Signature, ChildMetadata? Metadata, (string ParentKind, string ParentKey)? Parent);

    /// <summary>The children of one kind. Written by the watcher of the kind, read by the passes.</summary>
    private sealed class ChildSet
    {
        public readonly ConcurrentDictionary<ChildKey, Child> Items = new();

        /// <summary>The first relist has been consumed.</summary>
        public bool Seeded;
    }

    private readonly ConcurrentDictionary<string, ChildSet> _children = new(StringComparer.Ordinal);

    private ChildSet ChildrenOf(string childKind) => _children.GetOrAdd(childKind, _ => new ChildSet());

    private static readonly GroupVersionKind CiliumGvk = GroupVersionKind.Of<GenericCiliumNetworkPolicy>();

    // Published once RunAsync starts (leader only); null on a non-leader replica where the watch
    // never runs. The readiness check reads it to flag a zombie watch.
    private volatile IReadOnlyList<(string Kind, ResourceWatcher Watcher)>? _watchers;

    public async Task RunAsync(CancellationToken ct)
    {
        if (_runtimesByKind.Count == 0)
            return;

        var watchers = BuildChildKinds()
            .Select(c => (c.Kind, Watcher: new ResourceWatcher(
                $"{c.Kind} (owned)", logger,
                c.Stream.ListAsync,
                c.Stream.WatchAsync,
                items => Seed(c.Kind, items),
                (type, obj) => Route(c.Kind, type, obj),
                _time, WatchTimeoutSeconds,
                stopIfResourceAbsent: true)))
            .ToList();
        // The nodes, for the signals of a coming stop (cordon, disruption taints, shutdown).
        // Only the facts that can announce a stop are kept, and a node change reconciles the owners of
        // the SQL pods it runs — nothing else.
        if (signals is not null)
        {
            var nodes = new ResourceStream(raw, NodeKind, "api/v1/nodes", logger, watchTimeoutSeconds: WatchTimeoutSeconds);
            watchers.Add((NodeKind, new ResourceWatcher($"{NodeKind} (maintenance)", logger,
                nodes.ListAsync, nodes.WatchAsync, SeedNodes, RouteNode, _time, WatchTimeoutSeconds, stopIfForbidden: true)));
        }
        _watchers = watchers;

        // Feed the zombie gauge: seconds since each child watch last saw activity.
        // A watcher disabled because its type is not served (e.g. Cilium absent) is not reported.
        metrics.SetOwnedWatchAgeProvider(() => watchers.Where(w => !w.Watcher.Stopped).Select(w =>
            new Measurement<double>(
                Math.Max(0, (_time.GetUtcNow() - w.Watcher.LastActivity).TotalSeconds),
                new KeyValuePair<string, object?>("child_kind", w.Kind))));

        logger.LogInformation("Owned-resource watch starting for {Count} child kinds: {Kinds}",
            watchers.Count, string.Join(", ", watchers.Select(w => w.Kind)));

        await Task.WhenAll(watchers.Select(w => RunWatcherAsync(w.Kind, w.Watcher, ct))).ConfigureAwait(false);
    }

    private async Task RunWatcherAsync(string kind, ResourceWatcher watcher, CancellationToken ct)
    {
        await watcher.RunAsync(ct).ConfigureAwait(false);
        // A node watch refused by an older ClusterRole (403) never seeded the nodes: the signals were
        // never synced, and in Enforce every eviction of an AG waited for its whole deadline. Without
        // the nodes, the pod signals (evictions, deletions) still count.
        if (kind == NodeKind && watcher.Stopped && signals is not null)
        {
            logger.LogWarning("Node watch disabled: the maintenance signals go on without the node-scoped ones (cordon, taints, shutdown)");
            signals.MarkNodesSeeded();
        }
    }

    /// <summary>
    /// True unless a child watch has gone silent for longer than 2× its rotation timeout — a
    /// zombie stream. Returns true when the watch is not running (e.g. on a
    /// non-leader replica), since there is nothing to flag there.
    /// </summary>
    public bool IsHealthy()
    {
        var watchers = _watchers;
        if (watchers is null)
            return true;
        var now = _time.GetUtcNow();
        // A watcher disabled because its type is not served (404) is excluded — its absence is
        // not a zombie stream.
        return watchers.All(w => w.Watcher.Stopped
            || (now - w.Watcher.LastActivity).TotalSeconds <= 2.0 * w.Watcher.WatchTimeoutSeconds);
    }

    /// <summary>See <see cref="IResourceCache.TryGetChild"/>.</summary>
    public bool TryGetChild(string kind, string @namespace, string name, out ChildMetadata? child)
    {
        child = null;
        var watched = kind switch
        {
            "Secret" => LabelledSecret,
            "PersistentVolumeClaim" => LabelledPvc,
            _ => kind,
        };
        if (_watchers?.FirstOrDefault(w => w.Kind == watched).Watcher is not { IsCurrent: true })
            return false;
        if (ChildrenOf(watched).Items.TryGetValue(new ChildKey(@namespace, name), out var found))
            child = found.Metadata;
        return true;
    }

    private const int WatchTimeoutSeconds = 300;

    private IReadOnlyList<(string Kind, ResourceStream Stream)> BuildChildKinds()
    {
        (string, ResourceStream) Child(string kind, string path, string labelSelector, bool metadataOnly = true)
            => (kind, new ResourceStream(raw, kind, path, logger, labelSelector,
                metadataOnly: metadataOnly, watchTimeoutSeconds: WatchTimeoutSeconds));

        return
        [
            Child("StatefulSet", "apis/apps/v1/statefulsets", OperatorLabels.ManagedBySelector),
            Child("Service", "api/v1/services", OperatorLabels.ManagedBySelector),
            Child("ConfigMap", "api/v1/configmaps", OperatorLabels.ManagedBySelector),
            Child("PodDisruptionBudget", "apis/policy/v1/poddisruptionbudgets", OperatorLabels.ManagedBySelector),
            // Optional — if Cilium is not installed the 404 disables just this watcher (stopIfResourceAbsent).
            Child("CiliumNetworkPolicy", $"apis/{CiliumGvk.Group}/{CiliumGvk.Version}/{CiliumGvk.PluralName}", OperatorLabels.ManagedBySelector),
            // The SQL pods — a recreation, a deletion, a change of readiness reconciles the
            // owner at once instead of at its next periodic pass. Selected by their identity label, not by
            // managed-by: a pod whose template predates that label must not go unwatched.
            Child(PodOfInstance, "api/v1/pods", OperatorLabels.Instance, metadataOnly: false),
            Child(PodOfAg, "api/v1/pods", OperatorLabels.Ag, metadataOnly: false),
            // The children that carry no ownerReference by design — key-material Secrets
            // (they outlive their CR) and the PVCs of the StatefulSet controller — named by their
            // owner-kind/owner-uid labels. The deletion of a key Secret is seen at once.
            Child(LabelledSecret, "api/v1/secrets", OperatorLabels.OwnerKind),
            Child(LabelledPvc, "api/v1/persistentvolumeclaims", OperatorLabels.OwnerKind),
        ];
    }

    internal const string NodeKind = "Node";

    /// <summary>A relist of the nodes. The first only fills the signals; a later one (after
    /// a dropped stream) reconciles the owners of the pods of every node whose signals moved.</summary>
    internal void SeedNodes(IReadOnlyList<JsonElement> items)
    {
        if (signals is null)
            return;
        var first = !signals.IsNodesSeeded;
        foreach (var node in items)
        {
            if (signals.ObserveNode(node) && !first && signals.NodeName(node) is { } name)
                EnqueueOwnersOn(name);
        }
        signals.MarkNodesSeeded();
    }

    internal void RouteNode(string eventType, JsonElement node)
    {
        if (signals is null || signals.NodeName(node) is not { } name)
            return;
        var changed = eventType == "DELETED" ? signals.ForgetNode(node) : signals.ObserveNode(node);
        if (changed)
            EnqueueOwnersOn(name);
    }

    private void EnqueueOwnersOn(string node)
    {
        foreach (var (kind, key) in signals!.OwnersOn(node))
        {
            EnqueueParent(kind, key, NodeKind);
            logger.LogDebug("Node {Node} signals changed → reconcile {ParentKind} {ParentKey}", node, kind, key);
        }
    }

    internal const string LabelledSecret = "Secret (labelled)";
    internal const string LabelledPvc = "PersistentVolumeClaim (labelled)";

    private const string PodOfInstance = "Pod (instance)";
    private const string PodOfAg = "Pod (ag)";

    /// <summary>
    /// Seeds the known children from a relist.
    ///
    /// The first relist (startup) only seeds: the parent runtimes reconcile every CR on their own
    /// startup relist anyway, so enqueuing here would just cause a storm.
    ///
    /// Every LATER relist — the one that follows a 410 Gone or a dropped stream — must
    /// DIFF. Events missed during the outage are exactly the ones that matter: a child deleted while
    /// the watch was down (someone removed the StatefulSet, a GC pass took the Service) never
    /// reappeared in any event, and the parent was never told; the drift then survived until a human
    /// noticed. Keys that vanished, and generations that moved, now enqueue their parent.
    /// </summary>
    internal void Seed(string childKind, IReadOnlyList<JsonElement> items)
    {
        var children = ChildrenOf(childKind);
        var firstSeed = !children.Seeded;
        children.Seeded = true;
        var seen = new HashSet<ChildKey>();

        foreach (var item in items)
        {
            if (!TryChildKey(item, out var key))
                continue;

            seen.Add(key);
            children.Items.TryGetValue(key, out var previous);
            // Remember the parent of EVERY child seen in EVERY relist, not just the
            // first one. A child discovered on a later relist (created while the watch was down) used
            // to take the Enqueue branch only — nothing wrote its mapping — so if it then disappeared
            // during a SUBSEQUENT outage, the deletion had no parent to route to and the drift went
            // unrepaired, which is precisely the hole this watch set out to close.
            var child = children.Items[key] = Read(childKind, item, previous);

            // Created or modified while we were not watching.
            if (!firstSeed && (previous is null || previous.Signature != child.Signature))
                Enqueue(childKind, item);
        }

        if (signals is not null && childKind is PodOfInstance or PodOfAg)
        {
            var pods = items.Select(i => (Item: i, Parent: MapToParent(childKind, i)))
                .Where(p => p.Parent is not null)
                .Select(p => (p.Parent!.Value.ParentKey, p.Item))
                .ToList();
            signals.ReplacePods(childKind == PodOfInstance ? "SqlInstance" : "SqlAvailabilityGroup", pods);
            signals.MarkPodsSeeded(childKind);
        }

        if (firstSeed)
            return;

        // Children that disappeared while the watch was down: the parent must repair the drift.
        foreach (var key in children.Items.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            if (children.Items.TryRemove(key, out var gone) && gone.Parent is { } parent)
            {
                EnqueueParent(parent.ParentKind, parent.ParentKey, childKind);
                logger.LogWarning(
                    "Owned {ChildKind} {Namespace}/{Name} disappeared while the watch was down; reconciling its parent {ParentKind} {ParentKey}",
                    childKind, key.Namespace, key.Name, parent.ParentKind, parent.ParentKey);
            }
        }
    }

    private Child Read(string childKind, JsonElement item, Child? previous)
        => new(SignatureOf(item, IsPod(childKind)), IsPod(childKind) ? null : MetadataOf(item), ParentOf(childKind, item) ?? previous?.Parent);

    /// <summary>The annotation kubectl keeps the whole applied object in, data of a Secret included.</summary>
    private const string LastApplied = "kubectl.kubernetes.io/last-applied-configuration";

    private static ChildMetadata MetadataOf(JsonElement item)
    {
        var meta = item.GetProperty("metadata");
        return new ChildMetadata(
            Text(meta, "uid"),
            Text(meta, "resourceVersion"),
            GenerationOf(meta),
            Map(meta, "labels"),
            Map(meta, "annotations"),
            Deleting: Text(meta, "deletionTimestamp") is not null);

        static IReadOnlyDictionary<string, string> Map(JsonElement meta, string name)
            => meta.TryGetProperty(name, out var map) && map.ValueKind == JsonValueKind.Object
                ? map.EnumerateObject().Where(p => p.Name != LastApplied).ToDictionary(p => p.Name, p => p.Value.GetString() ?? "")
                : System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty;
    }

    private static string? Text(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? GenerationOf(JsonElement meta)
        => meta.TryGetProperty("generation", out var g) && g.ValueKind == JsonValueKind.Number ? g.GetInt64() : null;

    private void EnqueueParent(string parentKind, string parentKey, string childKind)
    {
        if (!_runtimesByKind.TryGetValue(parentKind, out var runtime))
            return;
        runtime.Enqueue(parentKey);
        metrics.RecordOwnedWatchEnqueue(childKind, parentKind);
    }

    internal void Route(string childKind, string eventType, JsonElement obj)
    {
        if (!TryChildKey(obj, out var childKey))
            return;
        var children = ChildrenOf(childKind).Items;

        if (signals is not null && childKind is PodOfInstance or PodOfAg)
        {
            if (eventType == "DELETED")
                signals.ForgetPod(obj);
            else if (MapToParent(childKind, obj) is { } owner)
                signals.ObservePod(owner.ParentKind, owner.ParentKey, obj);
        }

        if (eventType == "DELETED")
        {
            // The owner of a deleted key Secret rebuilds it on this very reconcile.
            if (childKind == LabelledSecret && obj.TryGetProperty("metadata", out var deletedMeta)
                && deletedMeta.TryGetProperty("labels", out var deletedLabels)
                && deletedLabels.TryGetProperty(OperatorLabels.OwnerUid, out var ownerUid) && ownerUid.GetString() is { Length: > 0 } uid)
                InfrastructureDue.Mark(uid);
            children.TryRemove(childKey, out _);
            Enqueue(childKind, obj);
            return;
        }

        // ADDED/MODIFIED: enqueue only on a real spec/metadata change (decision 3). A child created
        // after the seed (key unknown) enqueues once; an unchanged generation is status-only churn.
        children.TryGetValue(childKey, out var previous);
        var child = children[childKey] = Read(childKind, obj, previous);
        if (child.Signature is not null && previous?.Signature == child.Signature)
            return;

        Enqueue(childKind, obj);
    }

    private void Enqueue(string childKind, JsonElement obj)
    {
        var mapping = ParentOf(childKind, obj);
        if (mapping is null && childKind is LabelledSecret or LabelledPvc)
        {
            // The owner is gone, or not yet seen by its runtime (a key Secret outlives its CR by
            // design): nothing to reconcile.
            LogNoOwner(childKind);
            return;
        }
        if (mapping is null)
        {
            // A managed-by-labelled child with no usable controller ownerReference is a labelling
            // leak: it would be watched but never routed. Surface it loudly.
            logger.LogError("Owned {ChildKind} event has no controller ownerReference; cannot route to a parent", childKind);
            return;
        }

        var (parentKind, parentKey) = mapping.Value;

        if (!_runtimesByKind.TryGetValue(parentKind, out var runtime))
            return; // owned by a kind this operator does not run; ignore

        runtime.Enqueue(parentKey);
        metrics.RecordOwnedWatchEnqueue(childKind, parentKind);
        LogChange(childKind, parentKind, parentKey);
    }

    [LoggerMessage(LogLevel.Debug, "Owned {ChildKind} change → reconcile {ParentKind} {ParentKey}")]
    private partial void LogChange(string childKind, string parentKind, string parentKey);

    [LoggerMessage(LogLevel.Debug, "{ChildKind} change with no known owner; ignored")]
    private partial void LogNoOwner(string childKind);

    /// <summary>The parent of a child labelled with its owner's kind and UID (key Secrets,
    /// PVCs) is the resource of that UID the owner kind's runtime knows; the others are mapped from
    /// their labels or ownerReference (<see cref="MapToParent(string, JsonElement)"/>).</summary>
    private (string ParentKind, string ParentKey)? ParentOf(string childKind, JsonElement obj)
    {
        if (childKind is not (LabelledSecret or LabelledPvc))
            return MapToParent(childKind, obj);
        if (!obj.TryGetProperty("metadata", out var meta) || !meta.TryGetProperty("labels", out var labels)
            || !labels.TryGetProperty(OperatorLabels.OwnerKind, out var k) || k.GetString() is not { Length: > 0 } kind
            || !labels.TryGetProperty(OperatorLabels.OwnerUid, out var u) || u.GetString() is not { Length: > 0 } uid)
            return null;
        return _runtimesByKind.TryGetValue(kind, out var runtime) && runtime.KeyOfUid(uid) is { } key ? (kind, key) : null;
    }

    /// <summary>A SQL pod belongs to the StatefulSet, not to the CR: its parent is read
    /// from its identity label. Otherwise <see cref="MapToParent(JsonElement)"/>.</summary>
    internal static (string ParentKind, string ParentKey)? MapToParent(string childKind, JsonElement obj)
    {
        if (childKind is PodOfInstance or PodOfAg)
        {
            if (!obj.TryGetProperty("metadata", out var meta) || !meta.TryGetProperty("labels", out var labels))
                return null;
            var ns = meta.TryGetProperty("namespace", out var n) ? n.GetString() : null;
            var (label, kind) = childKind == PodOfInstance ? (OperatorLabels.Instance, "SqlInstance") : (OperatorLabels.Ag, "SqlAvailabilityGroup");
            return labels.TryGetProperty(label, out var owner) && owner.GetString() is { Length: > 0 } name
                ? (kind, ns is null ? name : $"{ns}/{name}")
                : null;
        }
        return MapToParent(obj);
    }

    internal static (string ParentKind, string ParentKey)? MapToParent(JsonElement obj)
    {
        if (!obj.TryGetProperty("metadata", out var meta))
            return null;

        var ns = meta.TryGetProperty("namespace", out var n) ? n.GetString() : null;
        if (!meta.TryGetProperty("ownerReferences", out var owners) || owners.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var owner in owners.EnumerateArray())
        {
            var isController = owner.TryGetProperty("controller", out var c) && c.ValueKind == JsonValueKind.True;
            if (!isController)
                continue;

            var kind = owner.TryGetProperty("kind", out var k) ? k.GetString() : null;
            var name = owner.TryGetProperty("name", out var nm) ? nm.GetString() : null;
            if (string.IsNullOrEmpty(kind) || string.IsNullOrEmpty(name))
                return null;

            return (kind, ns is null ? name : $"{ns}/{name}");
        }

        return null;
    }

    private static bool TryChildKey(JsonElement obj, out ChildKey key)
    {
        key = default;
        if (!obj.TryGetProperty("metadata", out var meta) || Text(meta, "name") is not { Length: > 0 } name)
            return false;
        key = new ChildKey(Text(meta, "namespace"), name);
        return true;
    }

    private static bool IsPod(string childKind) => childKind is PodOfInstance or PodOfAg;

    /// <summary>What a change must move to count: the generation of an object that has one, else the
    /// resourceVersion; for a pod, a hash of its uid, generation, phase, readiness, deletion and node — and, of
    /// what announces its stop: the DisruptionTarget condition and the disruption-requested-at
    /// annotation. A pod has a generation too since Kubernetes 1.33 (pod generation, 1 for a pod whose
    /// spec never changed): reading it alone hid every readiness change, deletion and signal of a SQL
    /// pod from its owner until the next periodic pass (found on a test cluster, Kubernetes 1.37).
    /// <para>The hashes are only compared within this process: they need not be stable, nor resist
    /// anyone.</para></summary>
    internal static long? SignatureOf(JsonElement obj, bool pod = false)
    {
        if (!obj.TryGetProperty("metadata", out var m))
            return null;
        if (!pod)
            return GenerationOf(m) ?? (Text(m, "resourceVersion") is { } version ? Hash64(version) : null);

        string? phase = null, ready = null, disruption = null, disruptionReason = null;
        if (obj.TryGetProperty("status", out var status))
        {
            phase = Text(status, "phase");
            if (status.TryGetProperty("conditions", out var conditions) && conditions.ValueKind == JsonValueKind.Array)
                foreach (var condition in conditions.EnumerateArray())
                {
                    if (!condition.TryGetProperty("type", out var type))
                        continue;
                    if (type.ValueEquals("Ready"u8))
                        ready = Text(condition, "status");
                    else if (type.ValueEquals("DisruptionTarget"u8))
                        (disruption, disruptionReason) = (Text(condition, "status"), Text(condition, "reason"));
                }
        }
        var node = obj.TryGetProperty("spec", out var spec) ? Text(spec, "nodeName") : null;
        var requested = m.TryGetProperty("annotations", out var a) && a.ValueKind == JsonValueKind.Object
            ? Text(a, MsSqlOperator.Services.Maintenance.MaintenanceSignals.RequestedAtAnnotation)
            : null;
        return Hash64(Text(m, "uid"), GenerationOf(m)?.ToString(System.Globalization.CultureInfo.InvariantCulture), phase, ready,
            Text(m, "deletionTimestamp"), node, disruption, disruptionReason, requested);
    }

    /// <summary>FNV-1a: 64 bits, unlike <see cref="HashCode"/>, so that no change goes unseen.</summary>
    private static long Hash64(params ReadOnlySpan<string?> values)
    {
        var hash = 14695981039346656037UL;
        foreach (var value in values)
        {
            foreach (var c in value ?? "")
                hash = unchecked((hash ^ c) * 1099511628211UL);
            hash = unchecked((hash ^ '|') * 1099511628211UL);
        }
        return unchecked((long)hash);
    }
}
