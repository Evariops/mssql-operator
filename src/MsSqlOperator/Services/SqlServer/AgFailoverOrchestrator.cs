using MsSqlOperator.Services.Actuation;
using System.Globalization;
using Microsoft.Extensions.Logging;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Operator.Abstractions;
using MsSqlOperator.Operator.Client;
using MsSqlOperator.Services.Breakout;
using MsSqlOperator.Services.ConnectionFactory;
using MsSqlOperator.Services.Health;
using MsSqlOperator.Services.Kubernetes;
using MsSqlOperator.Services.Metrics;

namespace MsSqlOperator.Services.SqlServer;

/// <summary>
/// Drives Availability Group failover for <c>CLUSTER_TYPE = NONE</c> + <c>FAILOVER_MODE = MANUAL</c>
/// groups, where SQL Server performs no automatic promotion and the operator must do it.
///
/// The safety invariant: <b>never promote a target before the old
/// primary is provably unable to write.</b> In a clusterless AG the only promotion command is
/// <c>FORCE_FAILOVER_ALLOW_DATA_LOSS</c>, and it does NOT demote the source — so a source that is
/// still alive stays PRIMARY and keeps accepting writes on established connections and direct pod
/// FQDNs. Every failover path therefore isolates the old primary first:
/// <list type="number">
/// <item>the old primary is reachable → <c>SET (ROLE = SECONDARY)</c>, verified by re-reading its
/// role (the documented Microsoft procedure for clusterless AGs);</item>
/// <item>it is unreachable → confirmed fencing (kubelet-acknowledged deletion on a Ready node, or
/// all VolumeAttachments detached), which is real proof, unlike the previous "the Pod object left
/// etcd" check;</item>
/// <item>neither can be proven → the failover is ABORTED (no promotion, writes stay drained) and a
/// runbook event is emitted. Refusing to act is always safer than two primaries.</item>
/// </list>
/// </summary>
public interface IAgFailoverOrchestrator
{
    Task<FailoverOutcome> ReconcileFailoverAsync(SqlAvailabilityGroup ag, string saPassword, AgHealthReport health, CancellationToken ct);

    /// <summary>True while a RESOLVING replica of the AG has just refused the secondary role: the next
    /// pass, which asks it again, comes soon — for a minute at most, then at the normal pace.</summary>
    bool IsReattaching(string ns, string name) => false;

    /// <summary>Drops what is remembered of a deleted AG.</summary>
    void Forget(string ns, string name) { }
}

public enum FailoverOutcome
{
    NoAction,
    PlannedFailover,
    ForcedFailover,
    AwaitingManualIntervention,
    Failed,

    /// <summary>The previous primary is being fenced; the promotion follows on a later pass.</summary>
    FencingInProgress,

    /// <summary>A resurrected old primary was demoted in this pass — the split-brain the
    /// health report still shows is resolved.</summary>
    ResurrectedPrimaryDemoted,
}

public class AgFailoverOrchestrator(
    ILogger<AgFailoverOrchestrator> logger,
    IKubernetesClient kubernetesClient,
    ISqlConnectionFactory connectionFactory,
    ISqlAgManager agManager,
    IAgPodManager agPodManager,
    IReplicaFencer replicaFencer,
    IEventPublisher eventPublisher,
    OperatorMetrics metrics,
    TimeProvider timeProvider,
    MsSqlOperator.Services.Actuation.ActuationGateway? gateway = null,
    MsSqlOperator.Services.Control.ControlMirror? controlMirror = null,
    MsSqlOperator.Operator.Registration.OperatorOptions? options = null) : IAgFailoverOrchestrator
{
    /// <summary>Off, Shadow (the verdict is published, the failover goes on) or Enforce.</summary>
    private MsSqlOperator.Core.Safety.SwitchMode HandoffCheck => options?.PlannedFailoverLsnCheck ?? MsSqlOperator.Core.Safety.SwitchMode.Shadow;

    /// <summary>The way to a disruptive or destructive action.</summary>
    private MsSqlOperator.Services.Actuation.ActuationGateway Gateway => gateway ?? MsSqlOperator.Services.Actuation.ActuationGateway.Default;

    public const string FailoverToAnnotation = "mssql-operator.evariops.com/failover-to";
    public const string ForceFailoverToAnnotation = "mssql-operator.evariops.com/force-failover-to";
    public const string AllowDataLossAnnotation = "mssql-operator.evariops.com/allow-data-loss";

    /// <summary>Planned failovers are idempotent and re-verifiable, so their annotation is kept
    /// until the failover lands — but not forever: a target that keeps failing must not be retried
    /// indefinitely.</summary>
    private const int MaxPlannedFailoverAttempts = 3;

    /// <summary>Never act on "no primary" faster than this, whatever the pass count.</summary>
    private static readonly TimeSpan MinUnreachableWindow = TimeSpan.FromSeconds(20);

    /// <summary>The role flip after FORCE_FAILOVER is observable only once the engine finished the
    /// transition. Bounded by attempts (not a wall clock) so the loop is deterministic.</summary>
    private const int RoleConfirmAttempts = 60;
    private static readonly TimeSpan RoleConfirmInterval = TimeSpan.FromMilliseconds(500);
    /// <summary>The first 2 s of the promotion are checked every 200 ms.</summary>
    private const int RoleConfirmFastAttempts = 10;
    private static readonly TimeSpan RoleConfirmFastInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// The kubelet stopped the fenced pod at the end of its grace period and the
    /// StatefulSet recreated it at once, but the next pass only saw it 10 s later — by then the new
    /// pod's SQL Server had started the AG as PRIMARY, before the promotion, and a secondary followed
    /// it. The fencing is followed within the pass, both the deletion of the pod and the detachment of
    /// its volumes, long enough to cover the default grace period (10 s) and the time the kubelet takes
    /// to report the end. Between two passes, 1 s of requeue and the 3 s probe of the dead primary go
    /// by without looking. Longer waits would hold a worker of the kind each: past 15 s, an AG whose
    /// fencing is in progress is requeued every second, ahead of the others (urgent lane).
    /// </summary>
    private const int FencingPollAttempts = 30;
    private static readonly TimeSpan FencingPollInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>The demotion of a primary this pass already failed to reach gets one short try: a
    /// demotion is better than a fencing, but its connection timed out moments ago.</summary>
    private static readonly TimeSpan LastDemotionTry = TimeSpan.FromSeconds(1);

    /// <summary>How much of the time the primary was silent to the operator, but still connected for
    /// its secondaries, counts in the window: their SESSION_TIMEOUT, 10 s.</summary>
    private static readonly TimeSpan MaxSilenceCredit = TimeSpan.FromSeconds(10);

    public async Task<FailoverOutcome> ReconcileFailoverAsync(SqlAvailabilityGroup ag, string saPassword, AgHealthReport health, CancellationToken ct)
    {
        var name = ag.Metadata.Name;
        var failoverSpec = ag.Spec.Failover ?? new AgFailoverSpec();
        ag.Status ??= new SqlAvailabilityGroupStatus();

        var annotations = ag.Metadata.Annotations ?? new Dictionary<string, string>();
        annotations.TryGetValue(FailoverToAnnotation, out var plannedTarget);
        annotations.TryGetValue(ForceFailoverToAnnotation, out var forcedTarget);
        var annotationAllowsDataLoss = annotations.TryGetValue(AllowDataLossAnnotation, out var dl)
                                       && bool.TryParse(dl, out var b) && b;
        // The rolling update requests its planned failover through the status.
        if (string.IsNullOrWhiteSpace(plannedTarget))
            plannedTarget = ag.Status.RollingUpdate?.FailoverTarget;
        // So does a node maintenance, before the primary leaves.
        var plannedReason = "PlannedFailover";
        if (string.IsNullOrWhiteSpace(plannedTarget) && ag.Status.Maintenance?.FailoverTarget is { Length: > 0 } maintenanceTarget)
            (plannedTarget, plannedReason) = (maintenanceTarget, "NodeMaintenance");

        // Remember the engine build of the confirmed primary: a failover must never promote a
        // replica running an older major version.
        if (health.PrimaryReplica != null
            && health.ReplicaVersions.TryGetValue(health.PrimaryReplica, out var primaryVersion))
            ag.Status.PrimaryProductVersion = primaryVersion;

        RecordPrimaryView(ag, health);

        // A failover persisted as an intention but never recorded (operator stopped right after
        // the effect, role confirmed too late, failure): settled before anything else is decided.
        if (ag.Status.FailoverIntent is { } intent && ag.Status.Fencing is null)
            await SettleFailoverIntentAsync(ag, health, intent, ct);

        // A fencing started on an earlier pass is driven to its end before anything else.
        if (ag.Status.Fencing is { } fencing)
            return await ContinueFencedFailoverAsync(ag, saPassword, health, fencing, ct);

        // During a detected split-brain no consumer may act on an arbitrary "primary" —
        // the only safe automatic action is draining the writer path (no listener endpoint ⇒ no
        // divergent writes ⇒ data stays consistent on the rightful primary). Auto-resolution is
        // deliberately NOT attempted: a clusterless AG has no arbiter and picking the wrong
        // survivor would lose data.
        if (health.DetectedPrimaries is { Count: > 1 })
        {
            // The resurrection of a fenced/failed-over old primary is the ONE
            // split-brain with a recorded, safe resolution. Fencing proves isolation at promotion
            // time only — the StatefulSet recreates the pod, which boots PRIMARY again from its own
            // AG metadata (nothing demoted it: it was unreachable). Draining BOTH primaries here
            // turned every successful automatic failover into a write outage the moment the old pod
            // came back. When the two detected primaries are exactly the From/To of the last
            // recorded failover, demote From — the operator's own record names the survivor. Any
            // other shape keeps the conservative drain: no arbiter, no guessing.
            if (await TryDemoteResurrectedPrimaryAsync(ag, health, saPassword, ct))
                return FailoverOutcome.ResurrectedPrimaryDemoted;

            var splitBrain =
                $"Multiple primaries detected ({string.Join(", ", health.DetectedPrimaries)}); writes are drained until resolved. {SplitBrainRecoveryGuidance(name, ag.Status.LastFailover, health.DetectedPrimaries)}";
            await eventPublisher.PublishAsync(ag, "SplitBrainDetected", splitBrain, "Warning", ct);
            NeedsAttention.Require(ag.Status.Conditions ??= [], "SplitBrain", splitBrain);
            await MarkAllResolvingAsync(ag, health, ct);
            return FailoverOutcome.AwaitingManualIntervention;
        }

        // A replica left RESOLVING (taken OFFLINE, the secondary role refused right
        // after) while another one is the primary neither writes nor replicates, and nothing else
        // ever moves it again.
        if (health.PrimaryReplica is { } primaryNow && health.ResolvingReplicas.Count > 0)
            await ReattachResolvingReplicasAsync(ag, saPassword, health, primaryNow, ct);

        // 1. Explicit forced (data-loss) failover requested by a human.
        if (!string.IsNullOrWhiteSpace(forcedTarget))
        {
            // Consume the annotation BEFORE executing — replaying a data-loss failover
            // because the post-execution clear failed is the failure mode to kill.
            if (!await ClearFailoverAnnotationsAsync(ag, ct))
            {
                await eventPublisher.PublishAsync(ag, "FailoverDeferred",
                    "Could not clear failover annotations; deferring the forced failover to the next cycle", "Warning", ct);
                return FailoverOutcome.NoAction;
            }

            var forcedReplica = ResolveTargetReplica(forcedTarget!, name, health);
            if (forcedReplica == null)
            {
                await eventPublisher.PublishAsync(ag, "FailoverRejected",
                    $"Forced failover target is not a known replica ordinal or name: {forcedTarget}", "Warning", ct);
                return FailoverOutcome.AwaitingManualIntervention;
            }
            return await ExecuteFailoverAsync(ag, saPassword, health, forcedReplica, allowDataLoss: true, "ForcedFailover", ct);
        }

        // 2. Explicit planned failover requested.
        if (!string.IsNullOrWhiteSpace(plannedTarget))
            return await ReconcilePlannedFailoverAsync(ag, saPassword, health, plannedTarget!, annotationAllowsDataLoss, ct, plannedReason);

        // 3. No primary reachable → automatic failover, if the operator is allowed to manage it.
        if (health.PrimaryReplica == null && failoverSpec.OperatorManaged)
            return await ReconcileUnreachablePrimaryAsync(ag, saPassword, health, failoverSpec, ct);

        if (health.PrimaryReplica != null)
        {
            ag.Status.PrimaryUnreachableCount = 0;
            ag.Status.PrimaryUnreachableSince = null;
            ag.Status.PrimaryUnreachableFromOperatorSince = null;
        }

        return FailoverOutcome.NoAction;
    }

    /// <summary>How long the operator keeps taking a primary it cannot reach for alive, on the word
    /// of its secondaries, before it asks a human.</summary>
    internal static readonly TimeSpan UnreachableFromOperatorAttentionAfter = TimeSpan.FromMinutes(5);

    /// <summary>The window without a primary before an automatic failover: at least 20 s, and the
    /// threshold of passes at the health interval.</summary>
    internal static TimeSpan UnreachableWindow(AgFailoverSpec failoverSpec)
        => TimeSpan.FromSeconds(Math.Max(MinUnreachableWindow.TotalSeconds,
            Math.Max(1, failoverSpec.PrimaryUnreachableThreshold) * Math.Max(1, failoverSpec.HealthCheckIntervalSeconds)));

    /// <summary>How long the probe of a dead primary takes: its connection timeout.</summary>
    private const int DeadPrimaryProbeSeconds = 3;

    /// <summary>
    /// The delay before the next pass of an AG without a reachable primary: the passes still needed
    /// are spread over the rest of the window, so that the last one ends right after it. At a fixed
    /// interval counted from the end of a pass, the pass before last fell a few seconds short of the
    /// window and the failover waited for one more. The window and the number of passes do not change.
    /// </summary>
    internal static TimeSpan NextPassWithoutPrimary(AgFailoverSpec failoverSpec, SqlAvailabilityGroupStatus status, DateTime now)
    {
        var interval = Math.Clamp(failoverSpec.HealthCheckIntervalSeconds, 1, 10);
        // The secondaries still see the primary: they lose it within 10 s when it is really gone.
        if (status.PrimaryUnreachableFromOperatorSince is { } fromOperator)
            return TimeSpan.FromSeconds(now - fromOperator < TimeSpan.FromSeconds(30) ? Math.Min(2, interval) : interval);
        if (status.PrimaryUnreachableSince is not { } since)
            return TimeSpan.FromSeconds(interval);
        var left = since + UnreachableWindow(failoverSpec) - now;
        var passes = Math.Max(1, failoverSpec.PrimaryUnreachableThreshold) - status.PrimaryUnreachableCount;
        if (left <= TimeSpan.Zero && passes <= 0)
            return TimeSpan.FromSeconds(interval); // decided already: a failover that failed, or waits for a human
        return TimeSpan.FromSeconds(Math.Clamp(left.TotalSeconds / Math.Max(1, passes) - DeadPrimaryProbeSeconds, 1, interval));
    }

    /// <summary>
    /// Why the previous primary does not serve its clients although its secondaries see it connected,
    /// or null. The kubelet probes it from inside its pod: a readiness that has failed for the whole
    /// window means it refuses the logins there too, not only the operator's. A primary that only the
    /// operator cannot reach stays Ready, and is left alone.
    /// </summary>
    private async Task<string?> PrimaryNotServingAsync(SqlAvailabilityGroup ag, string primary, TimeSpan window, DateTime now,
        CancellationToken ct)
    {
        try
        {
            var pod = await kubernetesClient.GetAsync<k8s.Models.V1Pod>(primary, ag.Metadata.NamespaceProperty, ct);
            if (pod is null || pod.Metadata.DeletionTimestamp is not null)
                return null;
            var ready = pod.Status?.Conditions?.FirstOrDefault(c => c.Type == "Ready");
            if (ready is not { Status: "False", LastTransitionTime: { } since } || now - since.ToUniversalTime() < window)
                return null;
            return $"its pod has not been ready since {since.ToUniversalTime():O}: its own readiness probe cannot log in either";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "AG {Ag}: could not read the pod of the primary {Primary}", ag.Metadata.Name, primary);
            return null;
        }
    }

    // ── Planned failover (annotation) ─────────────────────

    private async Task<FailoverOutcome> ReconcilePlannedFailoverAsync(
        SqlAvailabilityGroup ag, string saPassword, AgHealthReport health,
        string plannedTarget, bool annotationAllowsDataLoss, CancellationToken ct, string reason = "PlannedFailover")
    {
        var name = ag.Metadata.Name;

        var plannedReplica = ResolveTargetReplica(plannedTarget, name, health);
        if (plannedReplica == null)
        {
            await ClearFailoverAnnotationsAsync(ag, ct);
            await eventPublisher.PublishAsync(ag, "FailoverRejected",
                $"Planned failover target is not a known replica ordinal or name: {plannedTarget}", "Warning", ct);
            return FailoverOutcome.AwaitingManualIntervention;
        }

        // Already there — the annotation is satisfied (this also makes a replayed planned failover
        // a no-op instead of a FORCE_FAILOVER against the current primary).
        if (plannedReplica.Equals(health.PrimaryReplica, StringComparison.OrdinalIgnoreCase))
        {
            await ClearFailoverAnnotationsAsync(ag, ct);
            ag.Status!.PendingFailover = null;
            await eventPublisher.PublishAsync(ag, "FailoverNoop",
                $"Planned failover to {plannedReplica} skipped: it is already the primary", ct: ct);
            return FailoverOutcome.NoAction;
        }

        var target = health.ReplicaStates.FirstOrDefault(r =>
            r.Name.Equals(plannedReplica, StringComparison.OrdinalIgnoreCase));
        if (!annotationAllowsDataLoss && !IsLosslessTarget(target, health, out var notReadyReason))
        {
            await ClearFailoverAnnotationsAsync(ag, ct);
            await eventPublisher.PublishAsync(ag, "FailoverRejected",
                $"Planned failover to {plannedReplica} rejected: {notReadyReason}. " +
                $"Set {AllowDataLossAnnotation}=true and use {ForceFailoverToAnnotation} to force.", "Warning", ct);
            return FailoverOutcome.AwaitingManualIntervention;
        }

        if (RejectOnVersionRegression(ag, plannedReplica, health) is { } versionReject)
        {
            await ClearFailoverAnnotationsAsync(ag, ct);
            await eventPublisher.PublishAsync(ag, "FailoverRejected", versionReject, "Warning", ct);
            return FailoverOutcome.AwaitingManualIntervention;
        }

        // The annotation is NOT consumed up front on the planned path — a transient
        // connection error to the target used to make the failover request vanish silently. The
        // intent is tracked in the status and retried, then abandoned loudly.
        var pending = ag.Status!.PendingFailover;
        if (pending is null || !string.Equals(pending.Target, plannedReplica, StringComparison.OrdinalIgnoreCase))
            pending = ag.Status.PendingFailover = new AgPendingFailoverStatus
            {
                Target = plannedReplica,
                RequestedAt = timeProvider.GetUtcNow().UtcDateTime,
                Attempts = 0,
            };

        var outcome = await ExecuteFailoverAsync(ag, saPassword, health, plannedReplica,
            allowDataLoss: annotationAllowsDataLoss, reason, ct);

        if (outcome is FailoverOutcome.PlannedFailover or FailoverOutcome.ForcedFailover)
        {
            await ClearFailoverAnnotationsAsync(ag, ct);
            ag.Status.PendingFailover = null;
            return outcome;
        }

        // Withheld by the gateway (Plan or Observe mode, an approval awaited) is not a
        // failed attempt: the request stands, its plan is shown, and it runs once allowed.
        if (outcome == FailoverOutcome.NoAction)
            return outcome;

        pending.Attempts++;

        if (pending.Attempts >= MaxPlannedFailoverAttempts)
        {
            await ClearFailoverAnnotationsAsync(ag, ct);
            ag.Status.PendingFailover = null;
            await eventPublisher.PublishAsync(ag, "FailoverAbandoned",
                $"Planned failover to {plannedReplica} failed {pending.Attempts} times; giving up. " +
                "Resolve the cause and re-annotate to retry.", "Warning", ct);
            return FailoverOutcome.AwaitingManualIntervention;
        }

        await eventPublisher.PublishAsync(ag, "FailoverRetryScheduled",
            $"Planned failover to {plannedReplica} did not complete (attempt {pending.Attempts}/{MaxPlannedFailoverAttempts}); will retry", "Warning", ct);
        return outcome;
    }

    // ── Automatic failover (no primary reachable) ─────────

    private async Task<FailoverOutcome> ReconcileUnreachablePrimaryAsync(
        SqlAvailabilityGroup ag, string saPassword, AgHealthReport health, AgFailoverSpec failoverSpec, CancellationToken ct)
    {
        var name = ag.Metadata.Name;
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var status = ag.Status!;

        // When the rolling update itself just deleted the primary pod
        // (failoverBeforePrimaryUpdate=false), its unavailability is deliberate and bounded by the
        // rollout's own per-pod timeout. Arming the automatic failover here raced the restart: a SQL
        // crash recovery outlives the unreachable window, the fencer then "proved" the death of a pod
        // that was merely booting, promoted a secondary — and the restarted pod came back PRIMARY, a
        // manufactured split-brain. The counters are not advanced either, so the full window applies
        // once the rollout finishes or fails.
        if (status.RollingUpdate is { Phase: "UpdatingPrimary", CurrentPod: not null })
        {
            await eventPublisher.PublishAsync(ag, "AutoFailoverSuspendedDuringPrimaryUpdate",
                $"No primary reachable, but the rolling update is restarting the primary in place " +
                $"({status.RollingUpdate.CurrentPod}); automatic failover stays disarmed until the rollout completes or fails.",
                ct: ct);
            return FailoverOutcome.NoAction;
        }

        // A replica that answered and refused the operator's login is alive — typically an
        // sa password rotation in progress. When it is the previous primary, it must never count as
        // a dead primary. Another replica refusing the login used to disarm the failover of the
        // whole AG; it only counts as unreachable now, which the lossless rule accounts for.
        var lastKnownPrimary = status.PrimaryReplica;
        if (lastKnownPrimary is not null && health.AuthFailures.Contains(lastKnownPrimary, StringComparer.OrdinalIgnoreCase))
        {
            await eventPublisher.PublishAsync(ag, "OperatorLoginRefused",
                $"The previous primary {lastKnownPrimary} refused the operator's sa login: it is alive, so no " +
                "automatic failover is armed. Converge the sa password (rotation in progress?).", "Warning", ct);
            return FailoverOutcome.NoAction;
        }

        var threshold = Math.Max(1, failoverSpec.PrimaryUnreachableThreshold);
        var window = UnreachableWindow(failoverSpec);

        // The secondaries' own sessions say whether the primary is alive. A secondary
        // still CONNECTED is receiving its log: the primary is up and only the operator cannot reach
        // it (partition on the operator's side, saturation). Failing over then killed a working
        // primary and emptied the listener for nothing.
        var stillConnected = health.ReplicaStates
            .Where(r => !r.Role.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase)
                        && health.ReachableReplicas.Contains(r.Name, StringComparer.OrdinalIgnoreCase)
                        && r.ConnectionState.Equals("CONNECTED", StringComparison.OrdinalIgnoreCase))
            .Select(r => r.Name)
            .ToList();
        if (stillConnected.Count > 0)
        {
            // …unless the primary serves nobody: its HADR endpoint may still feed the secondaries
            // while it accepts no session, and the AG stayed without writes for as long as that
            // lasted, with nothing but an event.
            var notServing = lastKnownPrimary is null ? null : await PrimaryNotServingAsync(ag, lastKnownPrimary, window, now, ct);
            if (notServing is null)
            {
                status.PrimaryUnreachableCount = 0;
                status.PrimaryUnreachableSince = null;
                var since = status.PrimaryUnreachableFromOperatorSince ??= now;
                await eventPublisher.PublishAsync(ag, "PrimaryUnreachableFromOperator",
                    $"The operator cannot reach the primary, but {string.Join(", ", stillConnected)} is still connected to it: " +
                    "the primary is alive, no failover is attempted.", "Warning", ct);
                if (now - since < UnreachableFromOperatorAttentionAfter)
                    return FailoverOutcome.NoAction;
                NeedsAttention.Require(status.Conditions ??= [], "PrimaryUnreachableFromOperator",
                    $"The operator has not reached the primary {lastKnownPrimary ?? "(unknown)"} since {since:O}, while " +
                    $"{string.Join(", ", stillConnected)} still sees it connected: it is taken for alive and nothing fails over. " +
                    "Check the network between the operator and the SQL pods, and that the primary serves its clients.");
                return FailoverOutcome.AwaitingManualIntervention;
            }
            await eventPublisher.PublishAsync(ag, "PrimaryNotServing",
                $"The operator cannot reach the primary {lastKnownPrimary} and {notServing}, although " +
                $"{string.Join(", ", stillConnected)} still sees it connected: it is treated as lost.", "Warning", ct);
        }
        // The secondaries report the primary connected until their SESSION_TIMEOUT: the time it already
        // spent silent counts, up to 10 s, and never leaves less than the 20 s minimum to wait — a
        // connection cut by a reset, and not by silence, shows a primary alive a moment ago.
        if (status.PrimaryUnreachableFromOperatorSince is { } fromOperator && status.PrimaryUnreachableSince is null)
        {
            var credit = new[] { now - fromOperator, MaxSilenceCredit, window - MinUnreachableWindow }.Min();
            status.PrimaryUnreachableSince = now - (credit > TimeSpan.Zero ? credit : TimeSpan.Zero);
        }
        status.PrimaryUnreachableFromOperatorSince = null;

        // A pass counter alone is not a delay. Every increment writes the
        // status, which fires a watch event, which re-enqueues the AG immediately — three "passes"
        // could elapse in ~20s, so a brief operator↔primary network blip was enough to force a
        // promotion. The threshold is now a wall-clock window as well: BOTH the pass count and the
        // elapsed time since the first missed pass must be satisfied.
        status.PrimaryUnreachableSince ??= now;
        if (status.PrimaryUnreachableCount < threshold)
            status.PrimaryUnreachableCount++;

        var elapsed = now - status.PrimaryUnreachableSince.Value;

        if (status.PrimaryUnreachableCount < threshold || elapsed < window)
        {
            await eventPublisher.PublishAsync(ag, "PrimaryUnreachable",
                $"No primary reachable ({status.PrimaryUnreachableCount}/{threshold} passes, " +
                $"{(int)elapsed.TotalSeconds}s/{(int)window.TotalSeconds}s); deferring failover action", "Warning", ct);
            return FailoverOutcome.NoAction;
        }

        return await AutoFailoverAsync(ag, saPassword, health, failoverSpec, ct);
    }

    private async Task<FailoverOutcome> AutoFailoverAsync(
        SqlAvailabilityGroup ag, string saPassword, AgHealthReport health, AgFailoverSpec failoverSpec, CancellationToken ct)
    {
        var name = ag.Metadata.Name;

        // Close the write window immediately: with no confirmed primary, no pod may keep the
        // writer label. The R/W listener selector requires listener-ready=writer,
        // so this drains it until a new primary is confirmed.
        await MarkAllResolvingAsync(ag, health, ct);

        var decision = SelectTargetWithoutPrimary(ag, health, failoverSpec);

        // Without a known previous primary (status lost, or naming the target itself), the
        // replica that may still be writing is unknown. An automatic promotion is then allowed only
        // when every other replica answers and none of them is primary: nobody else can be writing.
        if (decision is not null && UnknownPreviousPrimary(ag, health, decision.Name) is { } unprovable)
        {
            var refused =
                $"AG {name}: no primary is visible and the previous one is unknown (status.primaryReplica is " +
                $"{(string.IsNullOrEmpty(ag.Status?.PrimaryReplica) ? "empty" : $"{ag.Status.PrimaryReplica}, the target itself")}), " +
                $"while {string.Join(", ", unprovable)} cannot be ruled out as a writer. No automatic promotion of {decision.Name}. " +
                $"Check those replicas, then set {ForceFailoverToAnnotation}=<replica> and {AllowDataLossAnnotation}=true to force.";
            await eventPublisher.PublishAsync(ag, "FailoverRefusedUnknownPrimary", refused, "Warning", ct);
            NeedsAttention.Require(ag.Status!.Conditions ??= [], "FailoverRefusedUnknownPrimary", refused);
            return FailoverOutcome.AwaitingManualIntervention;
        }

        if (decision is { Lossless: true })
        {
            await eventPublisher.PublishAsync(ag, "AutoFailoverStarted",
                $"No primary detected; promoting {decision.Name} (no data loss: {decision.Reason})", "Warning", ct);
            return await ExecuteFailoverAsync(ag, saPassword, health, decision.Name, allowDataLoss: false, "AutoFailover", ct, lagKb: 0);
        }

        // No provably lossless target. Only a data-loss failover can recover — and only if explicitly allowed.
        if (decision != null && failoverSpec.AllowAutomaticDataLossFailover)
        {
            // Mixed-version windows are the most dangerous moment to force-promote —
            // an un-upgraded replica cannot redo the log of an upgraded primary, and promoting it
            // strands every write made since the upgrade. While a rollout is in flight (or stopped
            // in Failed), the automatic data-loss path is disarmed and a human must decide.
            var rollout = ag.Status?.RollingUpdate?.Phase;
            if (rollout is not (null or "Idle"))
            {
                var blocked =
                    $"AG {name} has no provably lossless failover target and a rolling update is in progress (phase={rollout}): " +
                    "the automatic data-loss failover is disarmed because replicas may run different SQL Server builds. " +
                    $"Inspect the replicas, then set {ForceFailoverToAnnotation}=<replica> and {AllowDataLossAnnotation}=true to force.";
                await eventPublisher.PublishAsync(ag, "AutoForceFailoverBlocked", blocked, "Warning", ct);
                NeedsAttention.Require(ag.Status!.Conditions ??= [], "DataLossFailoverBlocked", blocked);
                return FailoverOutcome.AwaitingManualIntervention;
            }

            // An automatic promotion that accepts data loss must accept a BOUNDED amount
            // of it. Without the primary, the log it never sent is unknowable: a configured bound
            // cannot be honoured, so it blocks.
            if (failoverSpec.MaxDataLossKb is { } maxKb)
            {
                var blocked =
                    $"Automatic data-loss failover to {decision.Name} blocked: without the primary, the amount of unreplicated log " +
                    $"cannot be measured, so maxDataLossKb={maxKb} cannot be guaranteed ({decision.Reason}). " +
                    $"Set {ForceFailoverToAnnotation}=<replica> and {AllowDataLossAnnotation}=true to force it anyway.";
                await eventPublisher.PublishAsync(ag, "AutoForceFailoverBlocked", blocked, "Warning", ct);
                NeedsAttention.Require(ag.Status!.Conditions ??= [], "DataLossFailoverBlocked", blocked);
                return FailoverOutcome.AwaitingManualIntervention;
            }

            await eventPublisher.PublishAsync(ag, "AutoForceFailoverStarted",
                $"No provably lossless target; forcing failover to {decision.Name} with possible data loss " +
                $"({decision.Reason}; allowAutomaticDataLossFailover=true)", "Warning", ct);
            return await ExecuteFailoverAsync(ag, saPassword, health, decision.Name,
                allowDataLoss: true, "AutoForceFailover", ct);
        }

        // The primary was cut from the operator and its secondaries, not from its clients —
        // still committing alone. The event told the human to force, which discards those commits.
        var lastPrimary = ag.Status?.PrimaryReplica ?? "the previous primary";
        // Cut from every replica, the operator itself is the first suspect — unless the
        // replica pods are not even running (during a node reboot it blamed its own
        // connectivity while every pod was down with the node).
        var blind = health.ReachableReplicas.Count == 0
            ? await AnyReplicaPodReadyAsync(ag, ct)
                ? "The operator reaches none of the replicas although their pods are ready: its own connectivity (network policy, DNS) is the first suspect, not the AG. "
                : "None of the replica pods is ready (node down, restart in progress): the AG comes back when they start, as long as their volumes survive. "
            : "";
        var intervention =
            $"AG {name} has no primary and no provably lossless failover target{(decision is null ? "" : $" ({decision.Reason})")}. " +
            $"{blind}Unreachable is not down: {lastPrimary} may still be serving its clients. Check it first — forcing discards every commit " +
            $"it made since its secondaries lost it. To force: set {ForceFailoverToAnnotation}=<replica> and {AllowDataLossAnnotation}=true.";
        await eventPublisher.PublishAsync(ag, "FailoverNeedsIntervention", intervention, "Warning", ct);
        NeedsAttention.Require(ag.Status!.Conditions ??= [], "NoLosslessFailoverTarget", intervention);
        return FailoverOutcome.AwaitingManualIntervention;
    }

    private async Task<bool> AnyReplicaPodReadyAsync(SqlAvailabilityGroup ag, CancellationToken ct)
    {
        try
        {
            var pods = await agPodManager.GetAgPodsAsync(ag.Metadata.Name, ag.Metadata.NamespaceProperty, ag.Metadata.Name, ct);
            return pods.Any(p => p.Metadata.DeletionTimestamp is null
                                 && p.Status?.Conditions?.Any(c => c.Type == "Ready" && c.Status == "True") == true);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Could not list the pods of AG {Ag}", ag.Metadata.Name);
            return true; // unknown: keep the connectivity hint
        }
    }

    private AgLastFailoverStatus NewFailoverRecord(AgHealthReport health, string targetReplica, string? oldPrimary,
        bool allowDataLoss, string reason, long? lagKb) => new()
        {
            Timestamp = timeProvider.GetUtcNow().UtcDateTime,
            From = oldPrimary,
            To = targetReplica,
            Reason = reason,
            DataLoss = allowDataLoss,
            // Record how much log the promoted replica had NOT received, so the
            // blast radius of a forced failover is auditable after the fact instead of unknown.
            UnsentLogKb = allowDataLoss ? lagKb : 0,
            // A bystander followed the resurrected previous primary for seconds and
            // synchronized its divergent log; only the fork point tells it apart from a replica
            // that is merely behind. Read before the promotion, when nothing has been written past it.
            ForkLsns = allowDataLoss
            ? health.DatabaseStates
                .Where(d => d.ReplicaName.Equals(targetReplica, StringComparison.OrdinalIgnoreCase) && d.LastHardenedLsn is not null)
                .GroupBy(d => d.DatabaseName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Max(d => d.LastHardenedLsn!.Value).ToString(CultureInfo.InvariantCulture),
                    StringComparer.OrdinalIgnoreCase)
            : null,
        };

    /// <summary>Persists the failover about to be carried out, before its first effect. On
    /// failure (409, 5xx, timeout) the intention is forgotten and the exception stops the failover.</summary>
    private async Task PersistFailoverIntentAsync(SqlAvailabilityGroup ag, AgHealthReport health, string targetReplica,
        string? oldPrimary, bool allowDataLoss, string reason, long? lagKb, CancellationToken ct)
    {
        using var step = MsSqlOperator.Services.Metrics.OperatorTracing.Step("persist-intent");
        var intent = NewFailoverRecord(health, targetReplica, oldPrimary, allowDataLoss, reason, lagKb);
        var patch = new Dictionary<string, object?> { ["failoverIntent"] = intent };
        var previousDivergences = ag.Status!.OpenDivergences;
        if (allowDataLoss)
        {
            // The divergence is recorded in the same write as the intention, before the
            // promotion — never after, when an interrupted pass would have lost it.
            var open = AgDivergences.Open(ag).ToList();
            if (open.Count >= AgDivergences.MaxOpen)
                throw new TooManyOpenDivergencesException(
                    $"{open.Count} divergences of earlier data-loss failovers are still open: settle them (approve or re-seed " +
                    "the divergent replicas) before another failover that accepts data loss.");
            open.Add(AgDivergences.Of(intent));
            ag.Status.OpenDivergences = open;
            patch["openDivergences"] = open;
        }
        ag.Status.FailoverIntent = intent;
        try
        {
            await kubernetesClient.PatchStatusAsync(ag, patch, ct);
        }
        catch
        {
            ag.Status.FailoverIntent = null;
            ag.Status.OpenDivergences = previousDivergences;
            throw;
        }
        // The same intent in the control registry — Shadow by default, Enforce at level 1.
        if (controlMirror?.BeginAsync(ag, intent, ct) is { } mirrored && controlMirror.Enforces(ag))
            await mirrored;
    }

    /// <summary>
    /// A failover intention found at the start of a pass was never recorded. When its target
    /// is the primary, the failover took effect: it is recorded from the intention. Otherwise it did
    /// not, or not yet: the intention is dropped and the decision taken again.
    /// </summary>
    private async Task SettleFailoverIntentAsync(SqlAvailabilityGroup ag, AgHealthReport health, AgLastFailoverStatus intent, CancellationToken ct)
    {
        await MsSqlOperator.Operator.Failpoint.HitAsync(MsSqlOperator.Operator.Failpoint.Names.BeforeIntentClose, ct);
        var status = ag.Status!;
        status.FailoverIntent = null;
        if (intent.To is { } to && to.Equals(health.PrimaryReplica, StringComparison.OrdinalIgnoreCase))
        {
            if (controlMirror is not null)
                await controlMirror.CompleteAsync(ag, intent, ct);
            status.LastFailover = intent;
            status.PrimaryReplica = to;
            status.PrimaryUnreachableCount = 0;
            status.PrimaryUnreachableSince = null;
            await eventPublisher.PublishAsync(ag, "FailoverRecorded",
                $"The failover to {to} intended at {intent.Timestamp:O} took effect but was not recorded (the operator was " +
                "interrupted): it is recorded now from its intention.", "Warning", ct);
            return;
        }
        // A data-loss promotion that provably did not happen (its previous primary still is)
        // forked nothing: its divergence is dropped with it. Any other outcome keeps it.
        if (intent.DataLoss && intent.From is { } from && from.Equals(health.PrimaryReplica, StringComparison.OrdinalIgnoreCase))
            status.OpenDivergences?.RemoveAll(d => d.Id == AgDivergences.IdOf(intent.Timestamp, intent.To));
        if (controlMirror is not null)
            await controlMirror.AbortAsync(ag, intent, ct);
        // Stopped between the demotion and the promotion (pass cancelled, leader lost, promotion
        // never confirmed), the failover left its previous primary offline and nothing primary. The AG
        // then waited for the whole unreachable window before deciding again — a window meant for a
        // primary that may only be slow, when the operator took this one offline itself.
        var resumeNow = health.PrimaryReplica is null && health.DetectedPrimaries is not { Count: > 0 }
                        && intent.From is { } offline && health.ResolvingReplicas.Contains(offline, StringComparer.OrdinalIgnoreCase);
        if (resumeNow)
        {
            var failoverSpec = ag.Spec.Failover ?? new AgFailoverSpec();
            status.PrimaryUnreachableCount = Math.Max(1, failoverSpec.PrimaryUnreachableThreshold);
            status.PrimaryUnreachableSince = timeProvider.GetUtcNow().UtcDateTime - UnreachableWindow(failoverSpec);
        }
        await eventPublisher.PublishAsync(ag, "FailoverIntentDropped",
            $"The failover to {intent.To} intended at {intent.Timestamp:O} did not take effect " +
            $"({health.PrimaryReplica ?? "no primary"} is primary); the decision is taken again" +
            (resumeNow ? $" now: {intent.From}, taken offline for it, writes nothing." : "."), "Warning", ct);
    }

    /// <summary>
    /// When the previous primary is unknown (no status, or the status names the target), the
    /// replicas other than the target that do not answer, or answer as PRIMARY — any of them may be
    /// the writer. Null when the previous primary is known, or when every other replica is ruled out.
    /// </summary>
    private static List<string>? UnknownPreviousPrimary(SqlAvailabilityGroup ag, AgHealthReport health, string target)
    {
        var last = ag.Status?.PrimaryReplica;
        if (!string.IsNullOrEmpty(last) && !last.Equals(target, StringComparison.OrdinalIgnoreCase))
            return null;
        var unprovable = Enumerable.Range(0, ag.Spec.Replicas.Count)
            .Select(i => $"{ag.Metadata.Name}-{i}")
            .Where(r => !r.Equals(target, StringComparison.OrdinalIgnoreCase))
            .Where(r => !health.ReachableReplicas.Contains(r, StringComparer.OrdinalIgnoreCase)
                        || health.ReplicaStates.Any(s => s.Name.Equals(r, StringComparison.OrdinalIgnoreCase)
                                                         && s.Role.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        return unprovable.Count > 0 ? unprovable : null;
    }

    // ── Target selection without a primary ────────

    private sealed record PromotionDecision(string Name, bool Lossless, string Reason);

    /// <summary>
    /// Chooses the replica to promote when the primary is gone.
    ///
    /// The previous selection required SYNCHRONIZED, failover-ready databases from each secondary's
    /// own view — but a secondary that lost its primary reports NOT SYNCHRONIZING, so no candidate
    /// ever qualified on a real primary loss (and one always did when the primary was merely
    /// invisible to the operator). The documented procedure for CLUSTER_TYPE = NONE is used instead:
    /// promote the survivor holding the most log, compared by <c>last_hardened_lsn</c> per database.
    /// The promotion is provably lossless by a quorum argument that does not depend on when the
    /// primary was last seen: every commit it acknowledged was hardened on at least k secondaries in
    /// synchronous commit (k = REQUIRED_SYNCHRONIZED_SECONDARIES_TO_COMMIT, recorded before the
    /// operator ever lowers it), out of the N secondaries that may have been synchronous since. When
    /// V of those N answer and V + k &gt; N, every acknowledged commit is on at least one survivor, and
    /// the candidate holding the highest hardened LSN of every database holds them all.
    /// The list of the replicas synchronized at the last observation used to be the proof: taken
    /// before the loss, it missed a secondary that caught up afterwards and was lost with the primary.
    /// </summary>
    private PromotionDecision? SelectTargetWithoutPrimary(SqlAvailabilityGroup ag, AgHealthReport health, AgFailoverSpec failoverSpec)
    {
        var candidates = health.ReplicaStates
            .Where(r => !r.Role.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase)
                        && health.ReachableReplicas.Contains(r.Name, StringComparer.OrdinalIgnoreCase)
                        && !IsVersionRegression(ag, r.Name, health))
            .ToList();
        if (candidates.Count == 0)
            return null;

        var names = candidates.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool IsCandidate(string replica) => names.Contains(replica);
        var maxLsn = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var lsnByReplica = new Dictionary<string, Dictionary<string, decimal?>>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in health.DatabaseStates.Where(d => IsCandidate(d.ReplicaName)))
        {
            maxLsn[row.DatabaseName] = Math.Max(maxLsn.GetValueOrDefault(row.DatabaseName), row.LastHardenedLsn ?? 0);
            if (!lsnByReplica.TryGetValue(row.ReplicaName, out var own))
                lsnByReplica[row.ReplicaName] = own = new(StringComparer.OrdinalIgnoreCase);
            own.TryAdd(row.DatabaseName, row.LastHardenedLsn);
        }
        var atMax = lsnByReplica.ToDictionary(r => r.Key, r => r.Value.Count(db => db.Value >= maxLsn[db.Key]), StringComparer.OrdinalIgnoreCase);
        int DatabasesAtMax(string replica) => atMax.GetValueOrDefault(replica);

        var previousPrimary = ag.Status?.PrimaryReplica;
        // The previous primary taken offline by the operator (RESOLVING) holds every commit it ever
        // acknowledged: preferred on a tie, it brings the AG back without moving anything.
        bool IsPreviousPrimaryOffline(AgReplicaStateInfo c) => previousPrimary is not null
            && c.Name.Equals(previousPrimary, StringComparison.OrdinalIgnoreCase)
            && c.Role.Equals("RESOLVING", StringComparison.OrdinalIgnoreCase);
        var synchronizedAtLoss = ag.Status?.LastSynchronizedReplicas ?? [];
        var requiredSync = ag.Status?.LastRequiredSynchronizedSecondaries ?? 0;
        var preferred = failoverSpec.PreferredTargets?.Select(p => $"{ag.Metadata.Name}-{p.Ordinal}").ToList() ?? [];

        var best = candidates
            .OrderByDescending(c => DatabasesAtMax(c.Name))
            .ThenByDescending(IsPreviousPrimaryOffline)
            .ThenBy(c => preferred.FindIndex(p => p.Equals(c.Name, StringComparison.OrdinalIgnoreCase)) is var i && i >= 0 ? i : int.MaxValue)
            .ThenByDescending(c => c.AvailabilityMode.Equals("SYNCHRONOUS_COMMIT", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(c => synchronizedAtLoss.Contains(c.Name, StringComparer.OrdinalIgnoreCase))
            .ThenBy(c => c.Name, StringComparer.Ordinal)
            .First();

        if (DatabasesAtMax(best.Name) != maxLsn.Count)
            return new PromotionDecision(best.Name, false, "no single survivor holds the most recent log of every database");
        if (IsPreviousPrimaryOffline(best))
            return new PromotionDecision(best.Name, true,
                "it is the previous primary, taken offline, and holds every commit it acknowledged");
        if (requiredSync < 1)
            return new PromotionDecision(best.Name, false,
                "REQUIRED_SYNCHRONIZED_SECONDARIES_TO_COMMIT was 0: the primary could commit without any secondary");

        var atRisk = SecondariesThatMayHoldCommits(ag, health, previousPrimary);
        var reachable = atRisk.Where(IsCandidate).ToList();
        if (reachable.Count + requiredSync <= atRisk.Count)
            return new PromotionDecision(best.Name, false,
                $"replica(s) that may hold commits no survivor has are unreachable: " +
                $"{string.Join(", ", atRisk.Where(r => !IsCandidate(r)).Order(StringComparer.Ordinal))} ({reachable.Count} of " +
                $"{atRisk.Count} synchronous-commit secondaries answer, REQUIRED_SYNCHRONIZED_SECONDARIES_TO_COMMIT={requiredSync})");

        return new PromotionDecision(best.Name, true,
            $"it holds the highest hardened LSN of every database, and {reachable.Count} of the {atRisk.Count} synchronous-commit " +
            $"secondaries answer with REQUIRED_SYNCHRONIZED_SECONDARIES_TO_COMMIT={requiredSync}: every acknowledged commit is on a survivor");
    }

    /// <summary>
    /// The secondaries that may have hardened a commit of <paramref name="previousPrimary"/>: those the
    /// topology makes synchronous, those last seen synchronous, synchronized or reinforced for a
    /// maintenance, and those reporting synchronous commit now. Counting one too many only makes the
    /// rule more cautious; missing one would make it unsound.
    /// </summary>
    internal static HashSet<string> SecondariesThatMayHoldCommits(SqlAvailabilityGroup ag, AgHealthReport health, string? previousPrimary)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < ag.Spec.Replicas.Count; i++)
            if (AgTopology.DesignatedSynchronous(ag, i))
                set.Add($"{ag.Metadata.Name}-{i}");
        foreach (var replica in ag.Status?.Replicas ?? [])
            if (replica.AvailabilityMode == "SynchronousCommit")
                set.Add(replica.Name);
        foreach (var replica in ag.Status?.LastSynchronizedReplicas ?? [])
            set.Add(replica);
        foreach (var replica in ag.Status?.Maintenance?.Reinforced ?? [])
            set.Add(replica);
        foreach (var replica in health.ReplicaStates)
            if (replica.AvailabilityMode.Equals("SYNCHRONOUS_COMMIT", StringComparison.OrdinalIgnoreCase))
                set.Add(replica.Name);
        if (previousPrimary is not null)
            set.Remove(previousPrimary);
        return set;
    }

    /// <summary>
    /// Keeps, from primary-sourced reports only, which replicas were synchronized and the commit
    /// durability in force. Written only on change, so the status stays stable.
    /// </summary>
    private static void RecordPrimaryView(SqlAvailabilityGroup ag, AgHealthReport health)
    {
        if (health.PrimaryReplica is null || health.DetectedPrimaries is { Count: > 1 })
            return;

        var synchronized = health.ReplicaStates
            .Where(r => !r.Role.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase)
                        && r.AvailabilityMode.Equals("SYNCHRONOUS_COMMIT", StringComparison.OrdinalIgnoreCase)
                        && r.ConnectionState.Equals("CONNECTED", StringComparison.OrdinalIgnoreCase))
            .Where(r =>
            {
                var dbs = health.DatabaseStates
                    .Where(d => d.ReplicaName.Equals(r.Name, StringComparison.OrdinalIgnoreCase) && !IsSeeding(d))
                    .ToList();
                return dbs.Count == 0 ? r.IsFailoverReady : dbs.All(IsSynchronized);
            })
            .Select(r => r.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        var status = ag.Status!;
        if (!(status.LastSynchronizedReplicas ?? []).SequenceEqual(synchronized, StringComparer.Ordinal))
            status.LastSynchronizedReplicas = synchronized;
        if (health.RequiredSynchronizedSecondaries is { } required)
            status.LastRequiredSynchronizedSecondaries = required;
    }

    /// <summary>A database whose copy on this replica has never been synchronized: it is being
    /// seeded (or was just added). Losing it costs nothing that the primary does not already own.</summary>
    private static bool IsSeeding(AgDatabaseStateInfo d) =>
        Normalize(d.SynchronizationState) is "INITIALIZING" or "RESTORING" or "REVERTING";

    private static bool IsSynchronized(AgDatabaseStateInfo d) =>
        Normalize(d.SynchronizationState) is "SYNCHRONIZED";

    /// <summary>DMV values use spaces ("NOT SYNCHRONIZING"); older code compared underscores.</summary>
    private static string Normalize(string s) => s.Replace('_', ' ').Trim().ToUpperInvariant();

    internal static bool IsLosslessTarget(AgReplicaStateInfo? target, AgHealthReport health, out string reason)
    {
        if (target is null)
        {
            reason = "the replica is not present in the current health report";
            return false;
        }

        var dbs = health.DatabaseStates
            .Where(d => d.ReplicaName.Equals(target.Name, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var stale = dbs.Where(d => !IsSeeding(d) && !(d.IsFailoverReady && IsSynchronized(d))).ToList();
        if (stale.Count > 0)
        {
            reason = $"databases not synchronized on this replica: {string.Join(", ", stale.Select(d => d.DatabaseName))}";
            return false;
        }

        if (dbs.Count == 0 && !target.IsFailoverReady)
        {
            reason = "replica is not failover-ready (not synchronized)";
            return false;
        }

        if (target.SynchronizationHealth.Equals("NOT_HEALTHY", StringComparison.OrdinalIgnoreCase))
        {
            reason = "replica synchronization health is NOT_HEALTHY";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    // ── Version guard ───────────────

    private bool IsVersionRegression(SqlAvailabilityGroup ag, string replica, AgHealthReport health)
    {
        var lastPrimary = ag.Status?.PrimaryProductVersion;
        if (string.IsNullOrEmpty(lastPrimary))
            return false;
        if (!health.ReplicaVersions.TryGetValue(replica, out var candidate) || string.IsNullOrEmpty(candidate))
            return false;
        return MajorVersion(candidate) < MajorVersion(lastPrimary);
    }

    private string? RejectOnVersionRegression(SqlAvailabilityGroup ag, string replica, AgHealthReport health)
    {
        if (!IsVersionRegression(ag, replica, health))
            return null;
        health.ReplicaVersions.TryGetValue(replica, out var candidate);
        return $"failover to {replica} rejected: it runs SQL Server {candidate} while the databases were last " +
               $"primary on {ag.Status?.PrimaryProductVersion}. Promoting an older build cannot redo the newer " +
               "log and would strand every write made since the upgrade. Finish the rolling update first.";
    }

    private static int MajorVersion(string productVersion)
    {
        var dot = productVersion.IndexOf('.');
        var head = dot > 0 ? productVersion[..dot] : productVersion;
        return int.TryParse(head, out var major) ? major : 0;
    }

    // ── Execution ─────────────────────────────────────────

    /// <summary>
    /// Starts a failover to <paramref name="targetReplica"/>: isolates the previous primary, then
    /// promotes. A reachable previous primary is demoted after the documented pre-checks and
    /// the promotion follows in the same pass; an unreachable one is fenced over several passes
    /// and the promotion happens in <see cref="ContinueFencedFailoverAsync"/>.
    /// </summary>
    private async Task<FailoverOutcome> ExecuteFailoverAsync(
        SqlAvailabilityGroup ag, string saPassword, AgHealthReport health, string targetReplica,
        bool allowDataLoss, string reason, CancellationToken ct, long? lagKb = null)
    {
        // One trace per failover, the steps as spans.
        using var operation = MsSqlOperator.Services.Metrics.OperatorTracing.Start(logger, "failover", $"{ag.Metadata.NamespaceProperty}/{ag.Metadata.Name}",
            ("target", targetReplica), ("reason", reason), ("allowDataLoss", allowDataLoss));
        var name = ag.Metadata.Name;
        var ns = ag.Metadata.NamespaceProperty;

        var oldPrimary = health.PrimaryReplica ?? ag.Status?.PrimaryReplica;
        if (oldPrimary != null && oldPrimary.Equals(targetReplica, StringComparison.OrdinalIgnoreCase))
            oldPrimary = null;

        try
        {
            // Open the target connection FIRST: a promotion we cannot even reach must not leave the
            // old primary de-routed or fenced.
            await using var targetConn = await connectionFactory.OpenAsync(
                Fqdn(ag, targetReplica), SqlEndpoints.ContainerPort, saPassword, SqlProfile.Hadr, "master", ct);
            await Gateway.PrepareStampAsync(ag, targetConn, ct);

            // The promotion is decided before the first effect. In Plan mode the previous
            // primary was de-routed and demoted, then the promotion withheld — and the rollback,
            // itself a promotion, withheld too: no primary for 12 minutes. Same in Apply mode for a
            // forced failover not approved yet. A failover that would not promote does nothing.
            if (!await Gateway.WouldRunAsync(ag, Actuators.PromotionRequest(ag, name, targetReplica, allowDataLoss),
                    ct, PromotionIntent(reason)))
                return FailoverOutcome.NoAction;

            // The intention is persisted before the first effect (de-routing, demotion, fencing,
            // promotion). If it cannot be, nothing is done: the next pass decides again.
            await PersistFailoverIntentAsync(ag, health, targetReplica, oldPrimary, allowDataLoss, reason, lagKb, ct);
            await MsSqlOperator.Operator.Failpoint.HitAsync(MsSqlOperator.Operator.Failpoint.Names.AfterIntent, ct);

            if (oldPrimary == null)
                return await PromoteAsync(ag, saPassword, health, targetReplica, null, allowDataLoss, reason, lagKb, null, targetConn, ct);

            // De-route the last known primary even when it is absent from the reachable set: a
            // partitioned-but-alive primary kept its writer label and kept accepting writes
            // through the listener. Label patches are k8s API calls — they work
            // regardless of the pod's SQL reachability.
            // The writes stop here, with the writer label of the old primary — once the pre-checks of
            // a planned failover passed: de-routed before them, a check that failed cost a write outage
            // for a failover that never happened.
            long? writesStopped = null;
            async Task DerouteAsync()
            {
                if (writesStopped is not null)
                    return;
                writesStopped = timeProvider.GetTimestamp();
                await agPodManager.SetRoutingAsync(oldPrimary, ns, name, "resolving", readable: false, readIntentReady: false, listenerReady: "none", ct);
            }

            // A primary this pass did not reach has no pre-check to pass: it is de-routed first. Alive
            // but cut from the operator, it kept its writer label while the demotion was attempted.
            var reached = health.ReachableReplicas.Contains(oldPrimary, StringComparer.OrdinalIgnoreCase);
            if (!reached)
                await DerouteAsync();

            // 1. Reachable → demote it: the documented clusterless procedure, which leaves the replica
            //    ready to rejoin as a secondary.
            Demotion demotion;
            try
            {
                demotion = await TryDemoteAsync(ag, oldPrimary, targetReplica, targetConn, saPassword, allowDataLoss, reached, DerouteAsync, ct);
            }
            catch (FailoverPreconditionException ex)
            {
                return await AbortFailoverAsync(ag, saPassword, oldPrimary, targetReplica, ex.Message, ct);
            }
            catch (PlannedFailoverAbortedException)
            {
                return FailoverOutcome.Failed;
            }
            await DerouteAsync();

            if (demotion.NotWriting)
            {
                // Only a replica demoted in THIS pass may be re-promoted when the promotion fails: one
                // that already answered as non-primary was never the writer, and FORCE_FAILOVER on it
                // would promote a copy that may be behind.
                await using (demotion.Demoted)
                    return await PromoteAsync(ag, saPassword, health, targetReplica, oldPrimary, allowDataLoss, reason, lagKb, demotion.Demoted, targetConn, ct,
                        writesStopped);
            }

            // 2. Unreachable (or the demotion did not take) → fencing must PROVE it cannot write.
            var strategy = ag.Spec.Failover?.SplitBrainProtection?.FencingStrategy ?? "NetworkIsolation";
            if (!strategy.Equals("NetworkIsolation", StringComparison.OrdinalIgnoreCase))
            {
                await eventPublisher.PublishAsync(ag, "FencingSkipped",
                    $"Fencing strategy '{strategy}' requires external/manual action for {oldPrimary}; the operator will not promote until it is confirmed down",
                    "Warning", ct);
                return await AbortFailoverAsync(ag, saPassword, oldPrimary, targetReplica,
                    $"fencingStrategy={strategy} delegates fencing to an external actor", ct);
            }

            // The fencing deletes the pod of the previous primary, and the gateway
            // judged that deletion by the pod, which carries no automation mode: in Plan mode the pod
            // was deleted over and over while the promotion was withheld. The promotion, decided
            // above before anything else, covers it.

            // The pod is recorded up front: a record persisted without it (FenceAsync failing before
            // filling it in) sent every later pass to ContinueFencedFailoverAsync with an empty name.
            var fencing = ag.Status!.Fencing = new AgFencingStatus
            {
                Pod = oldPrimary,
                Target = targetReplica,
                AllowDataLoss = allowDataLoss,
                Reason = reason,
                // A pod of that name created after this moment is a replacement, not the instance
                // that was primary (the fencer then goes to the storage).
                PrimaryLostAt = ag.Status.PrimaryUnreachableSince ?? ag.Status.FailoverIntent?.Timestamp,
            };
            // The fencing record is persisted before the fencing starts.
            await kubernetesClient.PatchStatusAsync(ag, new Dictionary<string, object?> { ["fencing"] = fencing }, ct);
            return await AdvanceFencingAsync(ag, saPassword, health, fencing, oldPrimary, ct);
        }
        catch (TooManyOpenDivergencesException ex)
        {
            // Not a transient failure: retried on every pass, it left an AG without a primary and,
            // the outcome being Failed, cleared NeedsAttention each time.
            await eventPublisher.PublishAsync(ag, "FailoverRefused", ex.Message, "Warning", ct);
            NeedsAttention.Require(ag.Status!.Conditions ??= [], "TooManyOpenDivergences", ex.Message);
            return FailoverOutcome.AwaitingManualIntervention;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // A fencing that never reached a stage did nothing that a later pass must finish: the
            // failover failed, and the decision is taken again from scratch.
            if (ag.Status?.Fencing is { Stage: "" })
                ag.Status.Fencing = null;
            logger.LogError(ex, "Failover of AG {Ag} to {Target} failed", name, targetReplica);
            await eventPublisher.PublishAsync(ag, "FailoverFailed",
                $"Failover of AG {name} to {targetReplica} failed: {ex.Message}", "Warning", ct);
            return FailoverOutcome.Failed;
        }
    }

    /// <summary>
    /// Drives a fencing started on an earlier pass. The failover it serves is dropped when
    /// another replica became primary meanwhile, or when the previous primary came back as a new
    /// instance — it is then simply the primary again, there is nothing left to fail over.
    /// </summary>
    private async Task<FailoverOutcome> ContinueFencedFailoverAsync(
        SqlAvailabilityGroup ag, string saPassword, AgHealthReport health, AgFencingStatus fencing, CancellationToken ct)
    {
        var ns = ag.Metadata.NamespaceProperty;
        var status = ag.Status!;

        // A record that does not name the pod it fences cannot be driven anywhere.
        if (string.IsNullOrEmpty(fencing.Pod))
        {
            status.Fencing = null;
            await eventPublisher.PublishAsync(ag, "FailoverCancelled",
                $"Failover to {fencing.Target ?? "(none)"} cancelled: the fencing record names no pod; the decision is taken again", "Warning", ct);
            return FailoverOutcome.AwaitingManualIntervention;
        }

        try
        {
            if (health.PrimaryReplica is { } current)
            {
                var pod = await kubernetesClient.GetAsync<k8s.Models.V1Pod>(fencing.Pod, ns, ct);
                var sameInstance = fencing.PodUid is not null && pod?.Metadata.Uid == fencing.PodUid;
                if (!current.Equals(fencing.Pod, StringComparison.OrdinalIgnoreCase) || !sameInstance)
                {
                    status.Fencing = null;
                    await eventPublisher.PublishAsync(ag, "FailoverCancelled",
                        $"Failover to {fencing.Target} cancelled: {current} is the primary again, fencing of {fencing.Pod} stopped", "Warning", ct);
                    return FailoverOutcome.NoAction;
                }
                // Same instance still answering as PRIMARY while its graceful deletion runs: keep going.
            }

            if (fencing.Target is not { } target
                || !health.ReachableReplicas.Contains(target, StringComparer.OrdinalIgnoreCase)
                || IsVersionRegression(ag, target, health))
            {
                status.Fencing = null;
                // Give the previous primary a full window to come back before deciding again.
                status.PrimaryUnreachableCount = 0;
                status.PrimaryUnreachableSince = null;
                await eventPublisher.PublishAsync(ag, "FailoverCancelled",
                    $"Failover cancelled: the promotion target {fencing.Target ?? "(none)"} is no longer eligible; the decision is taken again", "Warning", ct);
                return FailoverOutcome.AwaitingManualIntervention;
            }

            return await AdvanceFencingAsync(ag, saPassword, health, fencing, fencing.Pod, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // A transient error no longer fails the whole AG pass. While the record is there, the next
            // pass resumes the fencing; once cleared, it was the promotion that failed.
            logger.LogError(ex, "AG {Ag}: failover to {Target} after fencing {Pod} failed", ag.Metadata.Name, fencing.Target, fencing.Pod);
            await eventPublisher.PublishAsync(ag, "FailoverFailed",
                $"Failover of AG {ag.Metadata.Name} to {fencing.Target} failed: {ex.Message}", "Warning", ct);
            return status.Fencing is null ? FailoverOutcome.Failed : FailoverOutcome.FencingInProgress;
        }
    }

    private async Task<FailoverOutcome> AdvanceFencingAsync(
        SqlAvailabilityGroup ag, string saPassword, AgHealthReport health, AgFencingStatus fencing, string oldPrimary, CancellationToken ct)
    {
        var ns = ag.Metadata.NamespaceProperty;
        var status = ag.Status!;
        // splitBrainProtection.fencingTimeoutSeconds bounds the storage detach wait.
        var storageTimeout = TimeSpan.FromSeconds(Math.Max(10, ag.Spec.Failover?.SplitBrainProtection?.FencingTimeoutSeconds ?? 30));

        var result = await replicaFencer.FenceAsync(oldPrimary, ns, fencing, storageTimeout, ct);
        var waited = false;
        for (var attempt = 0; attempt < FencingPollAttempts && result.InProgress; attempt++)
        {
            waited = true;
            await Task.Delay(FencingPollInterval, timeProvider, ct);
            result = await replicaFencer.FenceAsync(oldPrimary, ns, fencing, storageTimeout, ct);
        }
        if (result.InProgress)
        {
            await eventPublisher.PublishAsync(ag, "FencingInProgress",
                $"Fencing previous primary {oldPrimary} before promoting {fencing.Target}: {result.Detail}", "Warning", ct);
            return FailoverOutcome.FencingInProgress;
        }

        status.Fencing = null;
        var target = fencing.Target!;
        if (!result.Confirmed)
        {
            await eventPublisher.PublishAsync(ag, "FencingFailed",
                $"Could not fence previous primary {oldPrimary}: {result.Detail}", "Warning", ct);
            return await AbortFailoverAsync(ag, saPassword, oldPrimary, target, result.Detail, ct);
        }

        // The health report dates from before the wait: a survivor someone promoted meanwhile is not
        // promoted over.
        if (waited && await PrimaryAmongAsync(ag, saPassword,
                health.ReachableReplicas.Where(r => !r.Equals(oldPrimary, StringComparison.OrdinalIgnoreCase)), ct) is { } other)
        {
            await eventPublisher.PublishAsync(ag, "FailoverCancelled",
                $"Failover to {target} cancelled: {other} became the primary while {oldPrimary} was being fenced", "Warning", ct);
            return FailoverOutcome.NoAction;
        }

        await eventPublisher.PublishAsync(ag, "ReplicaFenced",
            $"Previous primary {oldPrimary} fenced before failover ({result.Method}: {result.Detail})", "Warning", ct);
        logger.LogWarning("AG {Ag}: previous primary {OldPrimary} isolated ({Method}: {Detail})",
            ag.Metadata.Name, oldPrimary, result.Method, result.Detail);
        return await PromoteAsync(ag, saPassword, health, target, oldPrimary, fencing.AllowDataLoss,
            fencing.Reason ?? "Failover", fencing.AllowDataLoss ? null : 0, null, null, ct);
    }

    /// <summary>The first of these replicas that answers as PRIMARY, or null.</summary>
    private async Task<string?> PrimaryAmongAsync(SqlAvailabilityGroup ag, string saPassword, IEnumerable<string> replicas, CancellationToken ct)
    {
        var primaries = await Task.WhenAll(replicas.Select(async replica =>
        {
            try
            {
                await using var conn = await connectionFactory.OpenAsync(
                    Fqdn(ag, replica), SqlEndpoints.ContainerPort, saPassword, SqlProfile.Probe, "master", ct);
                return string.Equals(await agManager.GetLocalReplicaRoleAsync(conn, ag.Metadata.Name, ct), "PRIMARY", StringComparison.OrdinalIgnoreCase)
                    ? replica
                    : null;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogDebug(ex, "AG {Ag}: {Replica} does not answer after the fencing", ag.Metadata.Name, replica);
                return null;
            }
        }));
        return primaries.FirstOrDefault(p => p is not null);
    }

    /// <summary>
    /// A failover that will not happen: says so, and — gives the previous primary its writer
    /// label back when it still answers as PRIMARY. It was de-routed before the isolation attempt;
    /// leaving it so turned an aborted failover into a write outage.
    /// </summary>
    private async Task<FailoverOutcome> AbortFailoverAsync(
        SqlAvailabilityGroup ag, string saPassword, string oldPrimary, string target, string detail, CancellationToken ct)
    {
        var name = ag.Metadata.Name;
        var ns = ag.Metadata.NamespaceProperty;
        await eventPublisher.PublishAsync(ag, "FailoverAborted",
            $"Failover of AG {name} to {target} ABORTED: the previous primary {oldPrimary} could not be " +
            $"demoted nor fenced ({detail}). Promoting now would create two primaries and diverge writes. " +
            "Stop the old primary (or fence its node) and retry.", "Warning", ct);
        logger.LogError("Failover of AG {Ag} to {Target} aborted: {OldPrimary} not isolated — {Detail}", name, target, oldPrimary, detail);

        try
        {
            await using var conn = await connectionFactory.CreateProbeConnectionAsync(
                Fqdn(ag, oldPrimary), SqlEndpoints.ContainerPort, saPassword, "master", ct);
            if (string.Equals(await agManager.GetLocalReplicaRoleAsync(conn, name, ct), "PRIMARY", StringComparison.OrdinalIgnoreCase))
            {
                await agPodManager.SetRoutingAsync(oldPrimary, ns, name, "primary", readable: false, readIntentReady: false, listenerReady: "writer", ct);
                await eventPublisher.PublishAsync(ag, "WriterRestored",
                    $"{oldPrimary} still holds the primary role: its writer label is restored", "Warning", ct);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "AG {Ag}: previous primary {OldPrimary} not reachable after the aborted failover", name, oldPrimary);
        }

        return FailoverOutcome.Failed;
    }

    /// <summary>A forced failover is approved by a human's annotation, or declared by
    /// allowAutomaticDataLossFailover; a lossless one is the operator's own call.</summary>
    private static ActuationIntent PromotionIntent(string reason) => reason switch
    {
        "AutoForceFailover" => ActuationIntent.SpecDeclared,
        "ForcedFailover" or "PlannedFailover" => ActuationIntent.HumanAnnotation,
        _ => ActuationIntent.Operator,
    };

    /// <summary>
    /// Promotes <paramref name="targetReplica"/> and records the failover. When the previous primary
    /// was demoted in this pass (<paramref name="demotedOldPrimary"/>), a failed promotion re-promotes
    /// it: it holds every committed transaction, and leaving the AG without a primary until the
    /// automatic path kicked in was the worst outcome. <paramref name="targetConnection"/> is the
    /// connection the caller already holds to the target, when it has one: a second one only added
    /// latency and a failure point on the RTO path.
    /// </summary>
    private async Task<FailoverOutcome> PromoteAsync(
        SqlAvailabilityGroup ag, string saPassword, AgHealthReport health, string targetReplica, string? oldPrimary,
        bool allowDataLoss, string reason, long? lagKb, Microsoft.Data.SqlClient.SqlConnection? demotedOldPrimary,
        Microsoft.Data.SqlClient.SqlConnection? targetConnection, CancellationToken ct, long? writesStopped = null)
    {
        using var step = MsSqlOperator.Services.Metrics.OperatorTracing.Step("promote");
        var name = ag.Metadata.Name;
        var ns = ag.Metadata.NamespaceProperty;

        await using var ownConnection = targetConnection is null
            ? await connectionFactory.OpenAsync(Fqdn(ag, targetReplica), SqlEndpoints.ContainerPort, saPassword, SqlProfile.Hadr, "master", ct)
            : null;
        var conn = targetConnection ?? ownConnection!;

        // Read while the promotion runs, for the resume that follows it.
        var keptSuspended = allowDataLoss ? null : KeptSuspendedAsync(ag, ct);
        try
        {
            // In a clusterless AG this is the ONLY promotion command — lossless or not depends on
            // the state of the target, which the caller has already gated.
            await Gateway.PromoteAsync(ag, agManager, conn, name, targetReplica, allowDataLoss, PromotionIntent(reason), ct);
            await MsSqlOperator.Operator.Failpoint.HitAsync(MsSqlOperator.Operator.Failpoint.Names.AfterPromotion, ct);
        }
        catch (Exception ex) when (demotedOldPrimary != null && oldPrimary != null && !ct.IsCancellationRequested)
        {
            await RollBackDemotionAsync(ag, oldPrimary, demotedOldPrimary, $"the promotion of {targetReplica} failed ({ex.Message})", ct);
            return FailoverOutcome.Failed;
        }

        metrics.AgFailover(ns, name);

        // The ALTER returns before the role flip is observable. Confirm role_desc =
        // PRIMARY on the target before promoting labels and status — otherwise a failed
        // post-command transition leaves a lying writer label.
        // The writes are paused meanwhile; the first checks come every 200 ms, the
        // later ones every 500 ms, for about the same 30-second budget.
        var promoted = false;
        for (var attempt = 0; attempt < RoleConfirmFastAttempts + RoleConfirmAttempts; attempt++)
        {
            var role = await agManager.GetLocalReplicaRoleAsync(conn, name, ct);
            if (string.Equals(role, "PRIMARY", StringComparison.OrdinalIgnoreCase))
            {
                promoted = true;
                break;
            }
            await Task.Delay(attempt < RoleConfirmFastAttempts ? RoleConfirmFastInterval : RoleConfirmInterval, timeProvider, ct);
        }
        if (!promoted)
        {
            await eventPublisher.PublishAsync(ag, "FailoverUnconfirmed",
                $"Failover command issued but {targetReplica} did not report PRIMARY; labels/status left untouched", "Warning", ct);
            return FailoverOutcome.Failed;
        }

        // Promote labels immediately so the listener follows the new primary without waiting
        // for the next health cycle.
        await agPodManager.SetRoutingAsync(targetReplica, ns, name, "primary", readable: false, readIntentReady: false, listenerReady: "writer", ct);
        var promotedAt = timeProvider.GetTimestamp();
        // A planned failover's write pause, as the operator sees it: from the old primary
        // de-routed to the new one routed (the Service endpoints then follow).
        if (writesStopped is { } stopped && !allowDataLoss)
            metrics.RecordFailoverWritePause(ns ?? "", name, reason, timeProvider.GetElapsedTime(stopped).TotalSeconds);

        ag.Status ??= new SqlAvailabilityGroupStatus();
        // The record is the intention persisted before the effects, when there is one.
        ag.Status.LastFailover = ag.Status.FailoverIntent is { } intent && targetReplica.Equals(intent.To, StringComparison.OrdinalIgnoreCase)
            ? intent
            : NewFailoverRecord(health, targetReplica, oldPrimary, allowDataLoss, reason, lagKb);
        ag.Status.LastFailover.PromotedAt = timeProvider.GetUtcNow().UtcDateTime;
        var mirrored = controlMirror?.CompleteAsync(ag, ag.Status.LastFailover, ct);
        ag.Status.FailoverIntent = null;
        ag.Status.PrimaryReplica = targetReplica;
        ag.Status.PrimaryUnreachableCount = 0;
        ag.Status.PrimaryUnreachableSince = null;
        if (health.ReplicaVersions.TryGetValue(targetReplica, out var newVersion))
            ag.Status.PrimaryProductVersion = newVersion;

        await eventPublisher.PublishAsync(ag, allowDataLoss ? "ForcedFailoverCompleted" : "FailoverCompleted",
            $"AG {name} {(allowDataLoss ? "force-" : "")}failed over to {targetReplica}" +
            (allowDataLoss && lagKb is { } kb ? $" (unsent log at promotion: {kb} KB)" : ""), ct: ct);
        logger.LogWarning("AG {Ag} {Kind}failover to {Target} completed", name, allowDataLoss ? "force-" : "", targetReplica);

        // Until k secondaries synchronize with the new primary, its commits wait: the previous primary
        // and the other secondaries rejoin at the same time, each on its own connection.
        var rejoined = demotedOldPrimary != null && oldPrimary != null
            ? RejoinDemotedPrimaryAsync(ag, demotedOldPrimary, oldPrimary, targetReplica, ct)
            : Task.FromResult(false);
        await ReattachOtherSecondariesAsync(ag, saPassword, health, targetReplica, oldPrimary, ct);

        // A lossless promotion leaves nothing divergent behind: the secondaries resume now. Left to
        // the SqlAvailabilityGroupDatabases, the RESUME waited for their next pass (their gate still
        // saw the AG failing over when the transitions woke them), and under Quorum no commit went
        // through until then.
        if (keptSuspended is not null)
            await ResumeAfterPromotionAsync(ag, saPassword, conn, targetReplica, health, keptSuspended,
                oldPrimary, demotedOldPrimary is null ? null : rejoined, reason, promotedAt, ct);
        await rejoined;

        // The divergence goes into the data, on the new primary, replicated with each database. It is
        // already in the status and the registry: the secondaries do not wait for it.
        if (allowDataLoss)
            await RecordDivergenceMarkersAsync(conn, name, ag.Status.LastFailover, ct);
        if (mirrored is not null)
            await SettleMirrorAsync(ag, mirrored, ct);

        return allowDataLoss ? FailoverOutcome.ForcedFailover : FailoverOutcome.PlannedFailover;
    }

    /// <summary>Waits for a write of the control registry: to its end when it is enforced, 2 s when it
    /// only observes.</summary>
    private async Task SettleMirrorAsync(SqlAvailabilityGroup ag, Task mirrored, CancellationToken ct)
    {
        if (controlMirror!.Enforces(ag))
        {
            await mirrored;
            return;
        }
        try
        {
            await mirrored.WaitAsync(TimeSpan.FromSeconds(2), timeProvider, ct);
        }
        catch (TimeoutException)
        {
            logger.LogDebug("AG {Ag}: the control registry (Shadow) is still being written", ag.Metadata.Name);
        }
    }

    /// <summary>
    /// The previous primary was taken OFFLINE (RESOLVING): now that the target is primary, it takes
    /// the secondary role and rejoins as a secondary. A failure leaves it RESOLVING — not writing — and
    /// is said. Returns whether it took the role.
    /// </summary>
    private async Task<bool> RejoinDemotedPrimaryAsync(SqlAvailabilityGroup ag, Microsoft.Data.SqlClient.SqlConnection demotedOldPrimary,
        string oldPrimary, string targetReplica, CancellationToken ct)
    {
        try
        {
            await SetSecondaryRoleWithRetryAsync(demotedOldPrimary, ag.Metadata.Name, ct);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "AG {Ag}: {OldPrimary} could not take the secondary role after the failover", ag.Metadata.Name, oldPrimary);
            await eventPublisher.PublishAsync(ag, "OldPrimaryStillResolving",
                $"{oldPrimary} was taken offline for the failover to {targetReplica} but could not take the secondary role: {ex.Message}. " +
                "Give it the secondary role by hand (SET (ROLE = SECONDARY) on that replica).", "Warning", ct);
            return false;
        }
    }

    /// <summary>How long the resume after a promotion waits for the secondaries to synchronize with the
    /// new primary. Tried once, right after the promotion, it found none connected yet (a few seconds
    /// on a lab cluster), and the database controller resumed them 12 s later — with Quorum, 12 s more
    /// without writes.</summary>
    internal static readonly TimeSpan ResumeAfterPromotionWindow = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan ResumeAfterPromotionPoll = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Gets the data moving again from the new primary to each secondary, but for the databases a
    /// SqlAvailabilityGroupDatabase keeps suspended. After FORCE_FAILOVER a surviving secondary does not
    /// follow the new primary by itself, and RESUME alone does nothing: it has to take the secondary role
    /// again, then SUSPEND and RESUME to open the session — upon which the engine suspends the database
    /// itself, some 50 ms later (SUSPEND_FROM_PARTNER), and only a second RESUME starts it. Under Quorum
    /// the new primary refuses every connection to the database until then (error 988): 22 s, when
    /// the second RESUME was left to the next pass of the database. Followed until each secondary moves
    /// data, for <see cref="ResumeAfterPromotionWindow"/> at most. Best effort: what is not resumed here
    /// is by the database controller. <paramref name="rejoined"/> tells whether the previous primary took
    /// the secondary role, once known; it is null when that one was fenced: its pod is only being
    /// recreated, there is nothing to wait for.
    /// </summary>
    private async Task ResumeAfterPromotionAsync(SqlAvailabilityGroup ag, string saPassword,
        Microsoft.Data.SqlClient.SqlConnection primary, string targetReplica, AgHealthReport health, Task<HashSet<string>> keptSuspended,
        string? oldPrimary, Task<bool>? rejoined, string reason, long promotedAt, CancellationToken ct)
    {
        var name = ag.Metadata.Name;
        var started = timeProvider.GetTimestamp();
        var requiredSync = health.RequiredSynchronizedSecondaries ?? ag.Status?.LastRequiredSynchronizedSecondaries ?? 0;
        var expected = health.ReachableReplicas
            .Where(r => !r.Equals(targetReplica, StringComparison.OrdinalIgnoreCase) && !r.Equals(oldPrimary, StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (rejoined is not null)
            expected.Add(oldPrimary!);
        var resume = new PromotionResume(ag, saPassword);
        try
        {
            var kept = await keptSuspended;
            var commitsPossible = requiredSync < 1;
            for (var settledReads = 0; ;)
            {
                var states = (await agManager.GetDatabaseStatesAsync(primary, name, ct))
                    .Where(d => !kept.Contains(d.DatabaseName))
                    .ToList();
                if (!commitsPossible && HasQuorum(states, targetReplica, requiredSync))
                {
                    commitsPossible = true;
                    metrics.RecordFailoverCommitDelay(ag.Metadata.NamespaceProperty ?? "", name, reason, timeProvider.GetElapsedTime(promotedAt).TotalSeconds);
                }

                if (rejoined is { IsCompletedSuccessfully: true } && !await rejoined)
                    expected.Remove(oldPrimary!); // still RESOLVING: said, and retried on the next pass
                var stalled = states
                    .Where(d => expected.Contains(d.ReplicaName)
                                && (d.IsSuspended || Normalize(d.SynchronizationState) is not ("SYNCHRONIZED" or "SYNCHRONIZING"))
                                && !resume.GivenUp.ContainsKey($"{d.DatabaseName}@{d.ReplicaName}"))
                    .GroupBy(d => d.ReplicaName, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                // The new primary may not list a secondary yet. An AG without a database has nothing to
                // wait for.
                var listed = states.Select(d => d.ReplicaName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var waiting = stalled.Count > 0 || (listed.Contains(targetReplica) && !expected.IsSubsetOf(listed));
                await Task.WhenAll(stalled.Select(replica => ResumeReplicaAsync(resume, replica.Key,
                    replica.Select(d => d.DatabaseName).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), ct)));

                // A read taken right after the promotion may still show the state of before it.
                settledReads = waiting ? 0 : settledReads + 1;
                if (settledReads >= 2 || timeProvider.GetElapsedTime(started) + ResumeAfterPromotionPoll > ResumeAfterPromotionWindow)
                    break;
                await Task.Delay(ResumeAfterPromotionPoll, timeProvider, ct);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogInformation(ex, "AG {Ag}: the databases are resumed on their next pass", name);
        }
        if (!resume.Resumed.IsEmpty)
            await eventPublisher.PublishAsync(ag, "DataMovementResumedAfterFailover",
                $"Data movement resumed right after the failover to {targetReplica}: {string.Join(", ", resume.Resumed.Keys.Order(StringComparer.Ordinal))}", ct: ct);
        else
            logger.LogInformation("AG {Ag}: no secondary to resume right after the failover to {Target}", name, targetReplica);
    }

    /// <summary>The databases of the AG whose SqlAvailabilityGroupDatabase keeps the data movement suspended.</summary>
    private async Task<HashSet<string>> KeptSuspendedAsync(SqlAvailabilityGroup ag, CancellationToken ct)
        => (await kubernetesClient.ListAsync<SqlAvailabilityGroupDatabase>(ag.Metadata.NamespaceProperty, null, ct))
            .Where(d => d.Spec.AvailabilityGroupRef.Name == ag.Metadata.Name && d.Spec.DataMovement?.Suspended == true)
            .Select(d => d.Spec.DatabaseName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>What the resume after a promotion did so far, by <c>database@replica</c>.</summary>
    private sealed class PromotionResume(SqlAvailabilityGroup ag, string saPassword)
    {
        public SqlAvailabilityGroup Ag { get; } = ag;
        public string SaPassword { get; } = saPassword;
        /// <summary>Those that went through SECONDARY, SUSPEND, RESUME: only RESUME is sent again.</summary>
        public System.Collections.Concurrent.ConcurrentDictionary<string, bool> Cycled { get; } = new(StringComparer.OrdinalIgnoreCase);
        public System.Collections.Concurrent.ConcurrentDictionary<string, bool> Resumed { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Those that refused, left to the database controller.</summary>
        public System.Collections.Concurrent.ConcurrentDictionary<string, bool> GivenUp { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Whether every database has <paramref name="requiredSync"/> synchronized secondaries on the
    /// new primary: its commits go through.</summary>
    private static bool HasQuorum(List<AgDatabaseStateInfo> states, string primary, int requiredSync)
    {
        var databases = states.GroupBy(d => d.DatabaseName, StringComparer.OrdinalIgnoreCase).ToList();
        return databases.Count > 0 && databases.All(db =>
            db.Count(d => !d.ReplicaName.Equals(primary, StringComparison.OrdinalIgnoreCase) && !d.IsSuspended && IsSynchronized(d)) >= requiredSync);
    }

    private async Task ResumeReplicaAsync(PromotionResume resume, string replica, IReadOnlyList<string> databases, CancellationToken ct)
    {
        var name = resume.Ag.Metadata.Name;
        try
        {
            await using var conn = await connectionFactory.CreateProbeConnectionAsync(
                Fqdn(resume.Ag, replica), SqlEndpoints.ContainerPort, resume.SaPassword, "master", ct);
            if (!string.Equals(await agManager.GetLocalReplicaRoleAsync(conn, name, ct), "SECONDARY", StringComparison.OrdinalIgnoreCase)
                || await agManager.IsConnectedToPrimaryAsync(conn, name, ct) == false)
                return; // not reconnected to the new primary yet
            foreach (var database in databases)
            {
                var key = $"{database}@{replica}";
                try
                {
                    if (resume.Cycled.TryAdd(key, true))
                    {
                        try
                        {
                            await agManager.SetSecondaryRoleAsync(conn, name, ct);
                        }
                        catch (Microsoft.Data.SqlClient.SqlException ex)
                        {
                            logger.LogDebug(ex, "AG {Ag}: {Replica} already follows the new primary", name, replica);
                        }
                        await agManager.SuspendDataMovementAsync(conn, database, ct);
                    }
                    await agManager.ResumeDataMovementAsync(conn, database, ct);
                    resume.Resumed.TryAdd(key, true);
                }
                catch (Microsoft.Data.SqlClient.SqlException ex) when (!ct.IsCancellationRequested)
                {
                    // Still seeding, or not joined yet (35242): the database controller follows it.
                    logger.LogDebug(ex, "AG {Ag}: {Database} on {Replica} not resumed after the failover", name, database, replica);
                    resume.GivenUp.TryAdd(key, true);
                }
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogInformation(ex, "AG {Ag}: {Replica} not resumed after the failover; its databases resume on their next pass",
                name, replica);
        }
    }

    /// <summary>Attempts of SET (ROLE = SECONDARY) right after OFFLINE: the transition
    /// to RESOLVING completes asynchronously, and the statement issued immediately after it failed
    /// with 41104 where the same statement a few seconds later succeeded. The delays before each new
    /// attempt grow: the writes may be waiting for this replica.</summary>
    private static readonly TimeSpan[] SecondaryRoleRetryDelays =
        [TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)];

    private async Task SetSecondaryRoleWithRetryAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, CancellationToken ct)
    {
        foreach (var delay in SecondaryRoleRetryDelays)
        {
            try
            {
                await agManager.SetSecondaryRoleAsync(connection, agName, ct);
                return;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                await Task.Delay(delay, timeProvider, ct);
            }
        }
        await agManager.SetSecondaryRoleAsync(connection, agName, ct);
    }

    /// <summary>Passes a RESOLVING replica refused the secondary role before its endpoint is restarted.</summary>
    private const int RefusalsBeforeEndpointRestart = 4;

    /// <summary>The refusals of each RESOLVING replica since its endpoint was last restarted, and when
    /// it first refused.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Ns, string Ag, string Replica), (int Count, DateTimeOffset Since)>
        _roleRefusals = new();

    private static readonly TimeSpan ReattachingSoonFor = TimeSpan.FromMinutes(1);

    public bool IsReattaching(string ns, string name)
        => _roleRefusals.Any(r => r.Key.Ns == ns && r.Key.Ag == name && timeProvider.GetUtcNow() - r.Value.Since < ReattachingSoonFor);

    public void Forget(string ns, string name)
    {
        foreach (var key in _roleRefusals.Keys.Where(k => k.Ns == ns && k.Ag == name))
            _roleRefusals.TryRemove(key, out _);
    }

    /// <summary>One attempt per replica and pass — the controller comes back in 2 s while one is left.
    /// The attempts used to follow each other in the pass, up to 16 s per replica and before anything
    /// else, a worker held all along.</summary>
    private async Task ReattachResolvingReplicasAsync(SqlAvailabilityGroup ag, string saPassword, AgHealthReport health,
        string primary, CancellationToken ct)
        => await Task.WhenAll(health.ResolvingReplicas
            .Where(r => !r.Equals(primary, StringComparison.OrdinalIgnoreCase))
            .Select(replica => ReattachResolvingReplicaAsync(ag, saPassword, replica, primary, ct)));

    private async Task ReattachResolvingReplicaAsync(SqlAvailabilityGroup ag, string saPassword, string replica, string primary, CancellationToken ct)
    {
        var name = ag.Metadata.Name;
        var key = (ag.Metadata.NamespaceProperty, name, replica);
        try
        {
            await using var conn = await connectionFactory.CreateProbeConnectionAsync(
                Fqdn(ag, replica), SqlEndpoints.ContainerPort, saPassword, "master", ct);
            try
            {
                await agManager.SetSecondaryRoleAsync(conn, name, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                var refusals = _roleRefusals.AddOrUpdate(key, _ => (1, timeProvider.GetUtcNow()), (_, known) => (known.Count + 1, known.Since));
                if (refusals.Count < RefusalsBeforeEndpointRestart)
                {
                    logger.LogInformation(ex, "AG {Ag}: RESOLVING replica {Replica} refused the secondary role for now", name, replica);
                    return;
                }
                // The secondary role needs a connection to the primary. A pod recreated
                // with a new address had its first one time out, and the engine waited two minutes
                // before dialing again — refusing the role all along. Restarting the endpoint of a
                // replica that serves nothing makes it dial at once.
                logger.LogWarning(ex, "AG {Ag}: RESOLVING replica {Replica} refused the secondary role; restarting its endpoint", name, replica);
                _roleRefusals[key] = (0, refusals.Since);
                await agManager.RestartEndpointAsync(conn, (ag.Spec.Endpoint ?? new AgEndpointSpec()).Name, ct);
                await agManager.SetSecondaryRoleAsync(conn, name, ct);
            }
            _roleRefusals.TryRemove(key, out _);
            await eventPublisher.PublishAsync(ag, "ResolvingReplicaReattached",
                $"{replica} was RESOLVING while {primary} is the primary; it took the secondary role", "Warning", ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "AG {Ag}: RESOLVING replica {Replica} could not take the secondary role", name, replica);
        }
    }

    /// <summary>
    /// After FORCE_FAILOVER on the target, a secondary that was neither the old primary
    /// nor the target stays SUSPEND_FROM_PARTNER on the new primary: no RESUME, on either side, gets
    /// data moving again until it takes the secondary role towards the new primary (verified on
    /// a test cluster: SET (ROLE = SECONDARY), then SUSPEND and RESUME). The role is set here; the AG database
    /// controller resumes the databases. Best-effort: a failure is logged, never fails the failover.
    /// </summary>
    private async Task ReattachOtherSecondariesAsync(SqlAvailabilityGroup ag, string saPassword, AgHealthReport health,
        string targetReplica, string? oldPrimary, CancellationToken ct)
    {
        var name = ag.Metadata.Name;
        var others = health.ReachableReplicas.Where(r => !r.Equals(targetReplica, StringComparison.OrdinalIgnoreCase)
                                                         && !r.Equals(oldPrimary, StringComparison.OrdinalIgnoreCase));
        await Task.WhenAll(others.Select(async replica =>
        {
            try
            {
                await using var conn = await connectionFactory.CreateProbeConnectionAsync(
                    Fqdn(ag, replica), SqlEndpoints.ContainerPort, saPassword, "master", ct);
                await agManager.SetSecondaryRoleAsync(conn, name, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "AG {Ag}: {Replica} could not re-take the secondary role after the failover to {Target}",
                    name, replica, targetReplica);
            }
        }));
    }

    /// <summary>After a promotion with data loss, each database of the AG carries the
    /// divergence on the new primary — best effort: the status and the registry hold it too.</summary>
    private async Task RecordDivergenceMarkersAsync(Microsoft.Data.SqlClient.SqlConnection primary, string agName,
        AgLastFailoverStatus failover, CancellationToken ct)
    {
        var divergence = AgDivergences.Of(failover);
        try
        {
            foreach (var db in await agManager.GetAgDatabaseNamesAsync(primary, agName, ct))
            {
                var markers = await DivergenceMarkers.ReadAsync(agManager, primary, db, ct);
                await DivergenceMarkers.WriteAsync(agManager, primary, db,
                    DivergenceMarkers.With(markers, DivergenceMarkers.Of(divergence, db, 0)).ToList(), ct);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "AG {Ag}: could not write the divergence marker {Id} into the databases", agName, divergence.Id);
        }
    }

    /// <summary>Re-promotes a primary demoted in this pass when the failover cannot complete.</summary>
    private async Task RollBackDemotionAsync(SqlAvailabilityGroup ag, string oldPrimary,
        Microsoft.Data.SqlClient.SqlConnection demotedOldPrimary, string why, CancellationToken ct)
    {
        var name = ag.Metadata.Name;
        var ns = ag.Metadata.NamespaceProperty;
        try
        {
            await Gateway.PromoteAsync(ag, agManager, demotedOldPrimary, name, oldPrimary, allowDataLoss: false, ActuationIntent.Operator, ct);
            await agPodManager.SetRoutingAsync(oldPrimary, ns, name, "primary", readable: false, readIntentReady: false, listenerReady: "writer", ct);
            await eventPublisher.PublishAsync(ag, "FailoverRolledBack",
                $"Failover of AG {name} rolled back: {why}. {oldPrimary}, demoted for the failover, was promoted again.", "Warning", ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "AG {Ag}: rollback of the demotion of {OldPrimary} failed", name, oldPrimary);
            await eventPublisher.PublishAsync(ag, "FailoverRollbackFailed",
                $"Failover of AG {name} failed ({why}) and {oldPrimary} could not be promoted back ({ex.Message}): the AG has no primary. " +
                $"Set {ForceFailoverToAnnotation}=<replica> to recover.", "Warning", ct);
        }
    }

    private static string Fqdn(SqlAvailabilityGroup ag, string replica)
        => $"{replica}.{ag.Metadata.Name}-headless.{ag.Metadata.NamespaceProperty}.svc.cluster.local";

    /// <summary>A documented precondition of the planned failover does not hold.</summary>
    private sealed class FailoverPreconditionException(string message) : Exception(message);

    /// <summary>Too many divergences of earlier data-loss failovers are still open for another one.</summary>
    private sealed class TooManyOpenDivergencesException(string message) : InvalidOperationException(message);

    /// <summary>The target's log was not verified complete after the demotion; the demotion is
    /// already rolled back.</summary>
    private sealed class PlannedFailoverAbortedException(string message) : Exception(message);

    /// <summary>
    /// Resolves the resurrected-old-primary split-brain automatically. Applies only
    /// when the detected primaries are EXACTLY the {From, To} pair of the last failover the operator
    /// itself executed AND the operator still believes To is the primary — the one configuration
    /// where the stale side is a matter of record, not of guesswork. From is de-routed, then demoted
    /// with the verified <c>SET (ROLE = SECONDARY)</c>. Returns false (→ conservative drain) when the
    /// shape does not match or the demotion cannot be confirmed. A human doing deliberate manual
    /// surgery is expected to set reconcile-paused, which stops this path with the rest of the
    /// reconcile.
    /// </summary>
    private async Task<bool> TryDemoteResurrectedPrimaryAsync(
        SqlAvailabilityGroup ag, AgHealthReport health, string saPassword, CancellationToken ct)
    {
        var name = ag.Metadata.Name;
        var ns = ag.Metadata.NamespaceProperty;
        var detected = health.DetectedPrimaries!;
        var last = ag.Status?.LastFailover;

        if (last?.From is not { } from || last.To is not { } to)
            return false;
        if (detected.Count != 2
            || !detected.Contains(from, StringComparer.OrdinalIgnoreCase)
            || !detected.Contains(to, StringComparer.OrdinalIgnoreCase)
            || from.Equals(to, StringComparison.OrdinalIgnoreCase))
            return false;
        // Someone failed back (or the record is stale): the record no longer designates the survivor.
        // A pass in split-brain clears the recorded primary — requiring it to equal `to`
        // made the first failed attempt the last one, and the AG stayed drained for good.
        if (ag.Status!.PrimaryReplica is { } recorded && !recorded.Equals(to, StringComparison.OrdinalIgnoreCase))
            return false;

        // De-route the resurrected side first, so no client reaches it while it is being demoted.
        await agPodManager.SetRoutingAsync(from, ns, name, "resolving", readable: false, readIntentReady: false, listenerReady: "none", ct);

        try
        {
            var fqdn = $"{from}.{name}-headless.{ns}.svc.cluster.local";
            await using var conn = await connectionFactory.CreateProbeConnectionAsync(
                fqdn, SqlEndpoints.ContainerPort, saPassword, "master", ct);

            var role = await agManager.GetLocalReplicaRoleAsync(conn, name, ct);
            if (!string.Equals(role, "PRIMARY", StringComparison.OrdinalIgnoreCase))
                return true; // already resolved between the probe and now

            // OFFLINE first (SET ROLE on an online primary fails with 41104), then the secondary
            // role — `to` is the primary already.
            await agManager.DemoteToSecondaryAsync(conn, name, ct);
            // OFFLINE is what stops the writes. The secondary role was still refused 8 s
            // after it, and the fallback drained the writer path of `to` too — 11 s of writes lost
            // on the survivor for a replica that could no longer accept any. The RESOLVING catch-all
            // gives it the secondary role on a later pass.
            var secondaryRolePending = false;
            try
            {
                await SetSecondaryRoleWithRetryAsync(conn, name, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "AG {Ag}: resurrected old primary {From} is OFFLINE but refused the secondary role for now", name, from);
                secondaryRolePending = true;
            }
            role = await agManager.GetLocalReplicaRoleAsync(conn, name, ct);
            if (string.Equals(role, "PRIMARY", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogError("AG {Ag}: resurrected old primary {From} still reports PRIMARY after demotion; falling back to the split-brain drain", name, from);
                return false;
            }

            var outcome = secondaryRolePending
                ? $"was taken OFFLINE ({role}: it accepts no write); it takes the secondary role on a later pass"
                : "was demoted to SECONDARY";
            // For the seconds it was back as PRIMARY, a secondary took the resurrected
            // replica for its primary and synchronized from it; once that one was demoted, it was left
            // tied to a dead primary — SUSPEND_FROM_PARTNER, RESUME ineffective — until SET (ROLE =
            // SECONDARY) pointed it back at the real one.
            await ReattachOtherSecondariesAsync(ag, saPassword, health, to, from, ct);
            await eventPublisher.PublishAsync(ag, "ResurrectedPrimaryDemoted",
                $"The previous primary {from} came back as PRIMARY after the failover to {to} and {outcome}. " +
                $"Any write it accepted while resurrected is divergent and lost. If its databases do not resynchronize, " +
                $"remove it from availability group {name} and let the operator re-seed it.", "Warning", ct);
            logger.LogWarning("AG {Ag}: demoted resurrected old primary {From}; {To} remains the primary", name, from, to);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "AG {Ag}: could not demote resurrected old primary {From}; falling back to the split-brain drain", name, from);
            return false;
        }
    }

    /// <summary>What <see cref="TryDemoteAsync"/> established about the previous primary.
    /// <see cref="NotWriting"/>: it answered without the primary role, so no fencing is needed.
    /// <see cref="Demoted"/>: the connection to it, set only when THIS pass demoted it — the one case
    /// a failed promotion may roll back.</summary>
    private readonly record struct Demotion(bool NotWriting, Microsoft.Data.SqlClient.SqlConnection? Demoted);

    /// <summary>
    /// Demotes a reachable previous primary: taken OFFLINE, it goes RESOLVING and
    /// accepts no more writes. When it cannot be reached, <see cref="Demotion.NotWriting"/> is false —
    /// fencing then takes over. A primary that answers but refuses the demotion is alive
    /// and still the writer; it used to be treated as unreachable and fenced — its pod deleted in the
    /// middle of a planned failover. The failover is aborted instead, and it keeps the writer role.
    ///
    /// For a failover without data loss, the documented clusterless procedure is followed
    /// before demoting: REQUIRED_SYNCHRONIZED_SECONDARIES_TO_COMMIT is raised to at least 1 (it may
    /// have been lowered to 0, and the target must then harden every commit up to the demotion), the
    /// target must be SYNCHRONIZED on every database as seen by the primary, and both replicas must
    /// share the same configuration sequence number. A failed precondition aborts the failover.
    ///
    /// When the health read of this pass did not reach it (<paramref name="reached"/>), one second is
    /// enough to know whether it came back.
    /// </summary>
    private async Task<Demotion> TryDemoteAsync(SqlAvailabilityGroup ag, string oldPrimary,
        string target, Microsoft.Data.SqlClient.SqlConnection targetConn, string saPassword, bool allowDataLoss,
        bool reached, Func<Task> deroute, CancellationToken ct)
    {
        var name = ag.Metadata.Name;
        Microsoft.Data.SqlClient.SqlConnection? conn = null;
        var reachable = false;
        try
        {
            using (var limit = new CancellationTokenSource(reached ? Timeout.InfiniteTimeSpan : LastDemotionTry, timeProvider))
            using (var open = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token))
                conn = await connectionFactory.CreateProbeConnectionAsync(
                    Fqdn(ag, oldPrimary), SqlEndpoints.ContainerPort, saPassword, "master", open.Token);

            var role = await agManager.GetLocalReplicaRoleAsync(conn, name, ct);
            reachable = true;
            if (!string.Equals(role, "PRIMARY", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogInformation("AG {Ag}: {OldPrimary} does not hold the primary role (role={Role})", name, oldPrimary, role ?? "none");
                return new Demotion(NotWriting: true, Demoted: null);
            }

            IReadOnlyCollection<string>? handoffDatabases = null;
            if (!allowDataLoss)
                handoffDatabases = await CheckPlannedFailoverPreconditionsAsync(ag, conn, target, targetConn, ct);
            await deroute();

            // OFFLINE is synchronous: when it returns, the replica is RESOLVING. Re-read the role once
            // — trust nothing, verify.
            await agManager.DemoteToSecondaryAsync(conn, name, ct);

            role = await agManager.GetLocalReplicaRoleAsync(conn, name, ct);
            if (!string.Equals(role, "PRIMARY", StringComparison.OrdinalIgnoreCase))
            {
                await eventPublisher.PublishAsync(ag, "PrimaryDemoted",
                    $"Previous primary {oldPrimary} taken offline (role {role ?? "none"}) before promoting the new primary", "Warning", ct);
                if (handoffDatabases is not null)
                    await VerifyHandoffAsync(ag, oldPrimary, conn, target, targetConn, handoffDatabases, ct);
                var demoted = conn;
                conn = null;
                return new Demotion(NotWriting: true, Demoted: demoted);
            }

            throw new FailoverPreconditionException($"{oldPrimary} still reports PRIMARY after being taken offline");
        }
        catch (Exception ex) when (ex is FailoverPreconditionException or PlannedFailoverAbortedException)
        {
            throw;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && reachable)
        {
            logger.LogWarning(ex, "AG {Ag}: previous primary {OldPrimary} answers but refused the demotion; aborting the failover", name, oldPrimary);
            throw new FailoverPreconditionException($"{oldPrimary} answers but refused the demotion: {ex.Message}");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "AG {Ag}: previous primary {OldPrimary} is not reachable for demotion; fencing instead", name, oldPrimary);
            return default;
        }
        finally
        {
            if (conn != null)
                await conn.DisposeAsync();
        }
    }

    /// <summary>Returns the databases whose log the target must hold once the primary is offline: every
    /// database of the AG but those still seeding to the target.</summary>
    private async Task<IReadOnlyCollection<string>> CheckPlannedFailoverPreconditionsAsync(SqlAvailabilityGroup ag,
        Microsoft.Data.SqlClient.SqlConnection primaryConn, string target, Microsoft.Data.SqlClient.SqlConnection targetConn, CancellationToken ct)
    {
        var agName = ag.Metadata.Name;
        // A basic availability group refuses the setting. The target's log is checked after the
        // demotion instead (VerifyHandoffAsync), which is what proves the failover lossless there.
        if (MsSqlOperator.Services.Control.DurabilityProfile.SupportsRequiredSync(ag.Spec)
            && await agManager.GetRequiredSyncSecondariesAsync(primaryConn, agName, ct) is null or 0)
            await agManager.SetRequiredSyncSecondariesAsync(primaryConn, agName, 1, ct);

        var states = await agManager.GetDatabaseStatesAsync(primaryConn, agName, ct);
        var notSynchronized = states
            .Where(d => d.ReplicaName.Equals(target, StringComparison.OrdinalIgnoreCase) && !IsSeeding(d) && !IsSynchronized(d))
            .Select(d => d.DatabaseName)
            .ToList();
        if (notSynchronized.Count > 0)
            throw new FailoverPreconditionException(
                $"{target} is not SYNCHRONIZED on {string.Join(", ", notSynchronized)}");

        var reads = await Task.WhenAll(agManager.GetAgSequenceNumberAsync(primaryConn, agName, ct), agManager.GetAgSequenceNumberAsync(targetConn, agName, ct));
        var (primarySequence, targetSequence) = (reads[0], reads[1]);
        if (primarySequence != targetSequence)
            throw new FailoverPreconditionException(
                $"{target} has not caught up with the availability group configuration (sequence {targetSequence?.ToString() ?? "unknown"} " +
                $"vs {primarySequence?.ToString() ?? "unknown"} on the primary)");

        var seeding = states.Where(d => d.ReplicaName.Equals(target, StringComparison.OrdinalIgnoreCase) && IsSeeding(d))
            .Select(d => d.DatabaseName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return states.Select(d => d.DatabaseName).Where(db => !seeding.Contains(db))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private const int HandoffAttempts = 12;
    private static readonly TimeSpan HandoffPollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Between the demotion and the promotion, every database must be hardened on the target
    /// at least as far as on the previous primary, now offline. The checks made before the demotion
    /// leave a window: the target may drop out of SYNCHRONIZED just before it, and the primary then
    /// commits without it — always on Standard (no REQUIRED_SYNCHRONIZED_SECONDARIES_TO_COMMIT), and
    /// on Enterprise when another synchronous secondary still hardens the commits. In Enforce, the
    /// target gets 3 s to catch up (the log already sent may still be hardening), then the failover
    /// is rolled back and the previous primary takes the role again. In Shadow, the first reading is
    /// published and the failover goes on.
    /// </summary>
    private async Task VerifyHandoffAsync(SqlAvailabilityGroup ag, string oldPrimary, Microsoft.Data.SqlClient.SqlConnection demotedConn,
        string target, Microsoft.Data.SqlClient.SqlConnection targetConn, IReadOnlyCollection<string> databases, CancellationToken ct)
    {
        var mode = HandoffCheck;
        if (mode == MsSqlOperator.Core.Safety.SwitchMode.Off || databases.Count == 0)
            return;

        var name = ag.Metadata.Name;
        for (var attempt = 1; ; attempt++)
        {
            PlannedFailoverHandoff.Result result;
            try
            {
                // The writes are paused: both servers are read at the same time.
                var positions = await Task.WhenAll(agManager.GetLocalLogPositionsAsync(demotedConn, name, ct),
                    agManager.GetLocalLogPositionsAsync(targetConn, name, ct));
                result = PlannedFailoverHandoff.Compare(databases, positions[0], oldPrimary, positions[1], target);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                result = new PlannedFailoverHandoff.Result(false, $"log positions unreadable ({ex.Message})");
            }

            if (result.Verified)
            {
                logger.LogInformation("AG {Ag}: {Target} holds the log of {OldPrimary} on every database", name, target, oldPrimary);
                return;
            }

            if (mode == MsSqlOperator.Core.Safety.SwitchMode.Shadow)
            {
                await eventPublisher.PublishAsync(ag, "PlannedFailoverLsnCheck",
                    $"Shadow: the planned failover to {target} would have been aborted, its log not being verified as complete " +
                    $"({result.Gap}). It goes on as before (Operator:PlannedFailoverLsnCheck=Shadow).", "Warning", ct);
                return;
            }

            if (attempt >= HandoffAttempts)
            {
                var why = $"{target} does not hold the whole log of {oldPrimary} ({result.Gap})";
                await eventPublisher.PublishAsync(ag, "PlannedFailoverAborted",
                    $"Planned failover of AG {name} to {target} aborted after the demotion of {oldPrimary}: {why}. " +
                    "Promoting it could lose acknowledged commits; the previous primary takes the role again.", "Warning", ct);
                await RollBackDemotionAsync(ag, oldPrimary, demotedConn, why, ct);
                throw new PlannedFailoverAbortedException(why);
            }

            await Task.Delay(HandoffPollInterval, timeProvider, ct);
        }
    }

    // ── Helpers ───────────────────────────────────────────

    /// <summary>
    /// Builds a safe, precise recovery runbook for a detected split-brain. When the operator
    /// recorded the last failover and both its endpoints are among the detected primaries, the
    /// replica it failed AWAY from is the stale primary that came back — name it and the survivor so
    /// recovery is a known procedure rather than guesswork. Emits no SQL: operator-facing guidance.
    /// </summary>
    private static string SplitBrainRecoveryGuidance(string agName, AgLastFailoverStatus? lastFailover, IEnumerable<string> detectedPrimaries)
    {
        var detected = detectedPrimaries.ToList();
        if (lastFailover?.From is { } from && lastFailover.To is { } to
            && detected.Contains(from, StringComparer.OrdinalIgnoreCase)
            && detected.Contains(to, StringComparer.OrdinalIgnoreCase))
        {
            return $"Likely survivor: {to} (last promoted, holds the committed data). Recovery: on {to}, " +
                   $"REMOVE REPLICA {from} from availability group {agName}; then on {from} drop the stale " +
                   $"availability group and its databases so the operator re-seeds it as a secondary.";
        }
        return $"No safe survivor could be inferred for availability group {agName} (no recorded failover); " +
               "choose the replica with the latest committed data as the survivor and evict the other.";
    }

    /// <summary>
    /// Resolves a failover-to / force-failover-to annotation value to a concrete replica
    /// (replica_server_name). The documented user contract is an ordinal (<c>failover-to: "1"</c>),
    /// but the internal rolling-update orchestrator writes a replica name — accept both. The
    /// resolved name must belong to a replica in the current health report; otherwise returns null
    /// so the caller rejects cleanly instead of building an unresolvable FQDN.
    /// </summary>
    private static string? ResolveTargetReplica(string value, string agName, AgHealthReport health)
    {
        value = value.Trim();

        var byName = health.ReplicaStates.FirstOrDefault(r => r.Name.Equals(value, StringComparison.OrdinalIgnoreCase));
        if (byName != null) return byName.Name;

        if (int.TryParse(value, out var ordinal) && ordinal >= 0)
        {
            var podName = $"{agName}-{ordinal}";
            var byOrdinal = health.ReplicaStates.FirstOrDefault(r => r.Name.Equals(podName, StringComparison.OrdinalIgnoreCase));
            if (byOrdinal != null) return byOrdinal.Name;
        }

        return null;
    }

    /// <summary>
    /// Drain the <em>write</em> path while there is no confirmed primary: every reachable pod loses
    /// <c>listener-ready=writer</c>, so the R/W listener (selector requires it) has no backing pod.
    /// Crucially this does NOT take healthy secondaries out of the read path — they stay
    /// <c>ag-role=secondary</c> with their readability labels, so read traffic keeps flowing during
    /// the failover. Only pods still reporting <c>PRIMARY</c> (the stale/divergent old primary, or a
    /// split-brain) are forced to <c>resolving</c> and fully de-routed.
    /// </summary>
    private async Task MarkAllResolvingAsync(SqlAvailabilityGroup ag, AgHealthReport health, CancellationToken ct)
    {
        var ns = ag.Metadata.NamespaceProperty;
        var name = ag.Metadata.Name;
        await Task.WhenAll(health.ReachableReplicas.Select(async replica =>
        {
            try
            {
                var state = health.ReplicaStates.FirstOrDefault(r => r.Name.Equals(replica, StringComparison.OrdinalIgnoreCase));
                if (state is null || state.Role.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase))
                {
                    // Ambiguous or stale primary → fence both paths.
                    await agPodManager.SetRoutingAsync(replica, ns, name, "resolving", readable: false, readIntentReady: false, listenerReady: "none", ct);
                }
                else
                {
                    // Confirmed secondary → keep serving reads; only strip any writer designation.
                    var (readable, readIntentReady, listenerReady) = AgReadRouting.Compute(state, isPrimary: false);
                    await agPodManager.SetRoutingAsync(replica, ns, name, "secondary", readable, readIntentReady, listenerReady, ct);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Could not drain write path on {Replica}", replica);
            }
        }));
    }

    /// <summary>Removes the failover annotations and persists. Returns false when the write
    /// failed — on the forced path the caller must NOT execute the failover (the previous
    /// swallow allowed a data-loss failover to replay on every cycle).</summary>
    private async Task<bool> ClearFailoverAnnotationsAsync(SqlAvailabilityGroup ag, CancellationToken ct)
    {
        // The rolling update's request is consumed with the user's (persisted with the status), and
        // so is a maintenance's (its FailoverFrom stays: one attempt per primary).
        if (ag.Status?.RollingUpdate is { FailoverTarget: not null } rollout)
            rollout.FailoverTarget = null;
        if (ag.Status?.Maintenance is { FailoverTarget: not null } maintenance)
            maintenance.FailoverTarget = null;
        if (ag.Metadata.Annotations == null) return true;
        var consumed = new[] { FailoverToAnnotation, ForceFailoverToAnnotation, AllowDataLossAnnotation }
            .Where(ag.Metadata.Annotations.ContainsKey)
            .ToDictionary(k => k, _ => (string?)null);
        if (consumed.Count == 0) return true;
        try
        {
            // A patch of the annotations only — the PUT wrote the spec back as read.
            await kubernetesClient.PatchMetadataAsync(ag, consumed, ct);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not clear failover annotations on AG {Ag}", ag.Metadata.Name);
            return false;
        }
    }
}
