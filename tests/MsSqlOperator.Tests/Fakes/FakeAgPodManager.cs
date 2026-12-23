using System.Collections.Concurrent;
using k8s.Models;
using MsSqlOperator.Services.Kubernetes;

namespace MsSqlOperator.Tests.Fakes;

/// <summary>Hand-written fake for <see cref="IAgPodManager"/>: records label/fence operations and
/// serves a configurable pod list and readiness/fence outcomes. As the real one, setting labels reads
/// the pod, then patches it when a label changes: 2 round trips the first time, 1 when nothing changed.</summary>
public sealed class FakeAgPodManager : FakeBase, IAgPodManager
{
    public List<V1Pod> AgPods { get; set; } = [];
    /// <summary>When set, the labels of a replica cannot be written.</summary>
    public Exception? LabelFailure { get; set; }

    public Func<string, bool> PodReady { get; set; } = _ => true;

    public readonly List<(string Pod, string Role)> RoleLabelCalls = [];
    public readonly List<(string Pod, string SyncState, bool FailoverReady)> SyncLabelCalls = [];
    public readonly List<(string Pod, bool Readable, bool ReadIntentReady, string ListenerReady)> ReadabilityCalls = [];
    /// <summary>Whether the read-only listener selects each pod, last value per pod.</summary>
    public readonly Dictionary<string, bool> ReadOnlyTargets = [];

    public Task SetPodRoleLabelAsync(string podName, string ns, string agName, string role, CancellationToken ct = default)
        => Reply([podName, role], () => RoleLabelCalls.Add((podName, role)), ct,
            GetThenPatch(RoleChanges(podName, role)));

    public Task SetPodSyncLabelsAsync(string podName, string ns, string syncState, bool failoverReady, CancellationToken ct = default)
        => Reply([podName, syncState, failoverReady], () => SyncLabelCalls.Add((podName, syncState, failoverReady)), ct,
            GetThenPatch(SyncChanges(podName, syncState, failoverReady)));

    public Task SetReadabilityLabelsAsync(string podName, string ns, bool readable, bool readIntentReady, string listenerReady, CancellationToken ct = default,
        bool? readOnlyTarget = null)
        => Reply([podName, readable, readIntentReady, listenerReady, readOnlyTarget], () =>
        {
            ReadabilityCalls.Add((podName, readable, readIntentReady, listenerReady));
            ReadOnlyTargets[podName] = readOnlyTarget ?? readIntentReady;
        }, ct, GetThenPatch(ReadabilityChanges(podName, readable, readIntentReady, listenerReady, readOnlyTarget)));

    public Task SetReplicaLabelsAsync(string podName, string ns, string agName, string role, string syncState, bool failoverReady,
        bool readable, bool readIntentReady, string listenerReady, CancellationToken ct = default, bool? readOnlyTarget = null, V1Pod? pod = null)
        => Reply([podName, role, syncState, failoverReady, readable, readIntentReady, listenerReady, readOnlyTarget], () =>
        {
            if (LabelFailure is not null)
                throw LabelFailure;
            RoleLabelCalls.Add((podName, role));
            SyncLabelCalls.Add((podName, syncState, failoverReady));
            ReadabilityCalls.Add((podName, readable, readIntentReady, listenerReady));
            ReadOnlyTargets[podName] = readOnlyTarget ?? readIntentReady;
        }, ct, GetThenPatch(RoleChanges(podName, role)
                            | SyncChanges(podName, syncState, failoverReady)
                            | ReadabilityChanges(podName, readable, readIntentReady, listenerReady, readOnlyTarget)));

    /// <summary>One patch, sent without reading the pod.</summary>
    public Task SetRoutingAsync(string podName, string ns, string agName, string role, bool readable, bool readIntentReady,
        string listenerReady, CancellationToken ct = default)
        => Reply([podName, role, readable, readIntentReady, listenerReady], () =>
        {
            RoleLabelCalls.Add((podName, role));
            ReadabilityCalls.Add((podName, readable, readIntentReady, listenerReady));
            ReadOnlyTargets[podName] = readIntentReady;
        }, ct);

    public Task<bool> IsPodReadyAsync(string podName, string ns, CancellationToken ct = default)
        => Reply([podName], () => PodReady(podName), ct);

    public Task<List<V1Pod>> GetAgPodsAsync(string stsName, string ns, string agName, CancellationToken ct = default)
        => Reply([stsName], () => AgPods, ct);

    private static int GetThenPatch(bool changes) => changes ? 2 : 1;

    /// <summary>The last value set for each group of labels of a pod.</summary>
    private readonly ConcurrentDictionary<(string Pod, string Group), object> _labels = [];

    private bool RoleChanges(string pod, string role) => Changes(pod, "role", role);

    private bool SyncChanges(string pod, string syncState, bool failoverReady) => Changes(pod, "sync", (syncState, failoverReady));

    private bool ReadabilityChanges(string pod, bool readable, bool readIntentReady, string listenerReady, bool? readOnlyTarget)
        => Changes(pod, "readability", (readable, readIntentReady, listenerReady, readOnlyTarget ?? readIntentReady));

    private bool Changes(string pod, string group, object value)
    {
        var changes = !_labels.TryGetValue((pod, group), out var last) || !last.Equals(value);
        _labels[(pod, group)] = value;
        return changes;
    }
}
