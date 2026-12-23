using MsSqlOperator.Services.Actuation;
using System.Diagnostics;
using k8s;
using k8s.LeaderElection;
using k8s.LeaderElection.ResourceLock;
using k8s.Models;
using MsSqlOperator.Operator.Client;
using MsSqlOperator.Operator.Registration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MsSqlOperator.Services.Kubernetes;

namespace MsSqlOperator.Services.Breakout;

public class FailoverBreakoutService(
    ILogger<FailoverBreakoutService> logger,
    IKubernetesClient kubernetesClient,
    IFencingDriver fencingDriver,
    IBlacklistManager blacklistManager,
    IEventPublisher eventPublisher,
    BreakoutMetrics metrics,
    IOptions<BreakoutOptions> options,
    TimeProvider timeProvider,
    IKubernetes? rawClient = null,
    MsSqlOperator.Services.Actuation.ActuationGateway? gateway = null) : BackgroundService
{
    /// <summary>The way to a disruptive or destructive action.</summary>
    private MsSqlOperator.Services.Actuation.ActuationGateway Gateway => gateway ?? MsSqlOperator.Services.Actuation.ActuationGateway.Default;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var opts = options.Value;
        logger.LogInformation("Failover Breakout Controller started (period={Period}s, threshold={Threshold}s, driver={Driver})",
            opts.ControlLoopPeriodSeconds, opts.TerminatingThresholdSeconds, opts.FencingDriver);

        // The blacklist's single-writer safety depends on leader
        // election. A configuration that disables it must fail fast, not run silently unsafe.
        if (!opts.LeaderElection)
            throw new InvalidOperationException(
                "breakout.enabled=true requires leader election. Either re-enable breakout leader election or disable the breakout component.");

        // fencingDriver=none means ZERO protection — never let it be silent.
        if (IsDryRun)
            logger.LogWarning(
                "Breakout is running with fencingDriver=none: no VolumeAttachment is ever detached and no pod is ever force-deleted. " +
                "This is observation mode only — do NOT rely on it for split-brain protection in production.");

        // Without a raw client wired (test seam) run directly. With it, only the replica
        // holding the Lease ever fences, so a scaled/rolled breakout deployment can't double-fence
        // or race on the blacklist ConfigMap.
        if (rawClient is null)
        {
            await RunControlLoopAsync(stoppingToken);
            logger.LogInformation("Failover Breakout Controller stopped");
            return;
        }

        var leaseLock = new LeaseLock(rawClient, opts.BlacklistConfigMapNamespace, opts.LeaseName,
            $"{Environment.MachineName}-{Guid.NewGuid():N}");
        var config = new LeaderElectionConfig(leaseLock)
        {
            LeaseDuration = TimeSpan.FromSeconds(opts.LeaseDurationSeconds),
            RenewDeadline = TimeSpan.FromSeconds(opts.LeaseRenewDeadlineSeconds),
            RetryPeriod = TimeSpan.FromSeconds(opts.LeaseRetryPeriodSeconds),
        };

        while (!stoppingToken.IsCancellationRequested)
        {
            using var leaderScope = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            using var elector = new LeaderElector(config);

            var loop = Task.CompletedTask;
            elector.OnStartedLeading += () =>
            {
                logger.LogInformation("Breakout acquired leadership; starting control loop");
                loop = RunControlLoopAsync(leaderScope.Token);
            };
            elector.OnStoppedLeading += () =>
            {
                logger.LogWarning("Breakout lost leadership; stopping control loop");
                leaderScope.Cancel();
            };

            try
            {
                await elector.RunUntilLeadershipLostAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // shutting down
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(e, "Breakout leader election error; retrying");
            }
            finally
            {
                leaderScope.Cancel();
                try
                {
                    // The loop must have stopped before another replica can take the Lease.
                    await loop.WaitAsync(TimeSpan.FromSeconds(opts.LostLeadershipStopSeconds), CancellationToken.None);
                }
                catch (OperationCanceledException) { /* loop cancelled */ }
                catch (TimeoutException)
                {
                    logger.LogCritical("The breakout control loop did not stop within {Seconds}s of losing the Lease; exiting hard",
                        opts.LostLeadershipStopSeconds);
                    Environment.Exit(1);
                }

                // On a graceful stop, the loop has stopped: hand the Lease over now.
                if (stoppingToken.IsCancellationRequested)
                    await LeaseRelease.ReleaseAsync(leaseLock, logger, LeaseRelease.DefaultTimeout);
            }

            if (!stoppingToken.IsCancellationRequested)
                await Task.Delay(config.RetryPeriod, timeProvider, stoppingToken);
        }

        logger.LogInformation("Failover Breakout Controller stopped");
    }

    /// <summary>The pods in Terminating, from a watch; null without a raw client (tests list).</summary>
    private TerminatingPodTracker? _tracker;

    private async Task RunControlLoopAsync(CancellationToken ct)
    {
        var opts = options.Value;
        var period = TimeSpan.FromSeconds(opts.ControlLoopPeriodSeconds);
        var watches = Task.CompletedTask;
        if (rawClient is not null)
        {
            _tracker = new TerminatingPodTracker(2);
            watches = Task.WhenAll(WatchPods(opts.PodSelector, ct), WatchPods(opts.PodSelectorAg, ct));
        }

        while (!ct.IsCancellationRequested)
        {
            // Woken by a change of the pods in Terminating; the period is a safety net, and
            // what lets relocationDelay elapse.
            try
            {
                if (_tracker is not null)
                    await _tracker.WaitAsync(period, ct);
                else
                    await Task.Delay(period, timeProvider, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }

            try
            {
                await RunPassAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Error in failover breakout control loop");
            }
        }
        try { await watches; }
        catch (OperationCanceledException) { /* stopped with the loop */ }
    }

    /// <summary>The watch of the SQL pods of one selector, feeding the tracker.</summary>
    private Task WatchPods(string selector, CancellationToken ct)
    {
        var raw = rawClient!;
        var kind = $"Pod ({selector})";
        var watcher = new MsSqlOperator.Operator.Runtime.ResourceWatcher(kind, logger,
            c => MsSqlOperator.Operator.Runtime.ListPager.CollectAsync(async (next, t) => await raw.CoreV1.ListPodForAllNamespacesAsync(
                labelSelector: selector, continueParameter: next, limit: MsSqlOperator.Operator.Runtime.ListPager.PageSize, cancellationToken: t)
                .ConfigureAwait(false), c),
            (rv, onAct, emit, c) => MsSqlOperator.Operator.Runtime.K8sWatchSession.RunAsync(
                raw.CoreV1.WatchListPodForAllNamespacesAsync(labelSelector: selector, allowWatchBookmarks: true, timeoutSeconds: 300,
                    resourceVersion: rv, cancellationToken: c), kind, logger, onAct, emit, c),
            items => _tracker!.Relist(selector, items),
            (type, obj) => _tracker!.Update(selector, type, obj),
            timeProvider);
        return watcher.RunAsync(ct);
    }

    private bool IsDryRun => string.Equals(options.Value.FencingDriver, "none", StringComparison.OrdinalIgnoreCase);

    private int _loopCount;

    /// <summary>
    /// One pass of the loop, bounded by <see cref="BreakoutOptions.PassDeadlineSeconds"/>. Returns
    /// false when the deadline cut it short; a fencing interrupted half-way is taken up again by the
    /// next pass (the pod is still Terminating on its NotReady node).
    /// </summary>
    internal async Task<bool> RunPassAsync(CancellationToken ct)
    {
        var deadline = TimeSpan.FromSeconds(options.Value.PassDeadlineSeconds);
        using var expiry = new CancellationTokenSource(deadline, timeProvider);
        using var pass = CancellationTokenSource.CreateLinkedTokenSource(ct, expiry.Token);
        try
        {
            await RunLoopAsync(pass.Token);
            return true;
        }
        catch (OperationCanceledException) when (expiry.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            logger.LogError("A breakout pass exceeded its {Deadline}s deadline and was cut short; the next pass starts over",
                deadline.TotalSeconds);
            return false;
        }
    }

    internal async Task RunLoopAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        // Periodic reminder (~every 10 min at the default 10 s period) that the
        // dry-run driver provides no protection.
        if (IsDryRun && _loopCount++ % 60 == 0)
            logger.LogWarning("fencingDriver=none — breakout is in observation mode, no fencing protection is active");

        var reads = await StartPassAsync(ct);
        await ProcessTerminatingPodsAsync(reads, ct);
        await ProcessUnfencingAsync(reads, ct);
        metrics.SetFencedNodes(reads.Blacklist.Count);

        sw.Stop();
        metrics.RecordLoopDuration(sw.Elapsed.TotalSeconds);
    }

    /// <summary>
    /// What one pass reads once, however many pods the lost node had: the pods of a node share its
    /// Node, its Lease and the blacklist, and reading them per pod made the pass outgrow its deadline
    /// with the size of the node. It never outlives the pass: the next one reads everything again. It
    /// does not hold the proof that a volume is detached, which is always a later read
    /// (<see cref="DeleteDetachedPodsAsync"/>).
    /// </summary>
    internal sealed class PassReads(IKubernetesClient client, IReadOnlyDictionary<string, DateTime> blacklist)
    {
        private readonly Dictionary<string, V1Node?> _nodes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, V1Lease?> _leases = new(StringComparer.Ordinal);
        private List<V1VolumeAttachment>? _attachments;

        /// <summary>The nodes already counted, and when; follows the changes made by this pass.</summary>
        public Dictionary<string, DateTime> Blacklist { get; } = new(blacklist);

        public async Task<V1Node?> NodeAsync(string name, CancellationToken ct)
        {
            if (!_nodes.TryGetValue(name, out var node))
                _nodes[name] = node = await client.GetAsync<V1Node>(name, null, ct);
            return node;
        }

        public async Task<V1Lease?> LeaseAsync(string nodeName, CancellationToken ct)
        {
            if (!_leases.TryGetValue(nodeName, out var lease))
                _leases[nodeName] = lease = await client.GetAsync<V1Lease>(nodeName, "kube-node-lease", ct);
            return lease;
        }

        /// <summary>The VolumeAttachments to ask a detach for.</summary>
        public async Task<List<V1VolumeAttachment>> AttachmentsAsync(CancellationToken ct)
            => _attachments ??= [.. await client.ListAsync<V1VolumeAttachment>((string?)null, (string?)null, ct) ?? []];
    }

    internal async Task<PassReads> StartPassAsync(CancellationToken ct)
        => new(kubernetesClient, await blacklistManager.GetBlacklistedNodesAsync(ct));

    /// <summary>The pods whose detached volumes are verified by one LIST. A bound, not the whole pass:
    /// a pass cut short by its deadline must have deleted the first pods, or the next one would start
    /// over from the same point.</summary>
    private const int VerificationBatch = 20;

    /// <summary>A pod to relocate, its volumes' detach requested.</summary>
    private sealed record Relocation(V1Pod Pod, List<string> VolumeNames, bool NewFence);

    internal async Task ProcessTerminatingPodsAsync(PassReads reads, CancellationToken ct)
    {
        var opts = options.Value;
        List<V1Pod> terminatingPods;
        if (_tracker is { Seeded: true } tracker)
            terminatingPods = [.. tracker.Snapshot()]; // From the watch
        else
        {
            var pods = await kubernetesClient.ListAsync<V1Pod>((string?)null, opts.PodSelector, ct) ?? [];
            var agPods = await kubernetesClient.ListAsync<V1Pod>((string?)null, opts.PodSelectorAg, ct) ?? [];
            terminatingPods = pods.Concat(agPods)
                .Where(p => p.Metadata.DeletionTimestamp.HasValue)
                .DistinctBy(p => p.Metadata.Uid)
                .ToList();
        }

        // The detaches asked for a pod that has left are over, however they ended.
        var present = terminatingPods.Select(PodKey).ToHashSet(StringComparer.Ordinal);
        foreach (var (attachment, pod) in _detachRequested)
            if (!present.Contains(pod))
                _detachRequested.Remove(attachment);

        // Enforce max concurrent fencing — but only count *recent* fencings, so nodes stuck
        // NotReady forever (dead hardware) don't permanently saturate the limit.
        var windowStart = timeProvider.GetUtcNow().UtcDateTime - TimeSpan.FromSeconds(opts.FencingRateWindowSeconds);

        foreach (var batch in terminatingPods.Chunk(VerificationBatch))
        {
            var relocations = new List<Relocation>();
            foreach (var pod in batch)
            {
                // The limit is on nodes: the other pods of a node already fenced fence nothing more.
                if (!reads.Blacklist.ContainsKey(pod.Spec?.NodeName ?? "")
                    && reads.Blacklist.Values.Count(at => at >= windowStart) >= opts.MaxConcurrentFencing)
                {
                    logger.LogWarning("Max concurrent fencing limit ({Max}) reached, skipping pod {PodName}", opts.MaxConcurrentFencing, pod.Metadata.Name);
                    continue;
                }

                try
                {
                    if (await StartRelocationAsync(pod, reads, ct) is { } relocation)
                        relocations.Add(relocation);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogError(ex, "Error processing terminating pod {PodName}", pod.Metadata.Name);
                }
            }

            await DeleteDetachedPodsAsync(relocations, ct);
        }
    }

    /// <summary>True when the SqlInstance / SqlAvailabilityGroup owning this pod is paused
    /// Also when the owner cannot be read — fencing a pod a human may be
    /// operating on by hand cannot be undone; waiting one more pass can.</summary>
    private async Task<bool> IsOwnerPausedAsync(V1Pod pod, CancellationToken ct)
    {
        var labels = pod.Metadata.Labels;
        if (labels is null) return false;

        try
        {
            if (labels.TryGetValue(Operator.OperatorLabels.Ag, out var agName))
            {
                var ag = await kubernetesClient.GetAsync<Entities.V1Alpha1.SqlAvailabilityGroup>(
                    agName, pod.Metadata.NamespaceProperty, ct);
                return IsPaused(ag?.Metadata?.Annotations);
            }

            if (labels.TryGetValue(Operator.OperatorLabels.Instance, out var instanceName))
            {
                var instance = await kubernetesClient.GetAsync<Entities.V1Alpha1.SqlInstance>(
                    instanceName, pod.Metadata.NamespaceProperty, ct);
                return IsPaused(instance?.Metadata?.Annotations);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read the owner of pod {PodName} to check the pause annotation; not fencing it this pass",
                pod.Metadata.Name);
            return true;
        }

        return false;
    }

    private static bool IsPaused(IDictionary<string, string>? annotations)
        => annotations?.TryGetValue(Operator.OperatorLabels.PausedAnnotation, out var v) == true
           && string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The checks of a pod stuck in Terminating, then the detach of its volumes. Null when the pod is
    /// not to be relocated (or not yet). Its deletion is decided afterwards, on a later read.
    /// </summary>
    private async Task<Relocation?> StartRelocationAsync(V1Pod pod, PassReads reads, CancellationToken ct)
    {
        var opts = options.Value;
        var podName = pod.Metadata.Name;
        var nodeName = pod.Spec.NodeName;

        if (string.IsNullOrEmpty(nodeName))
        {
            logger.LogDebug("Pod {PodName} has no node assignment, skipping", podName);
            return null;
        }

        // Safety: check pod owner is StatefulSet
        if (!IsOwnedByStatefulSet(pod))
        {
            logger.LogDebug("Pod {PodName} is not owned by a StatefulSet, skipping", podName);
            return null;
        }

        // Safety: check node is NotReady
        if (await reads.NodeAsync(nodeName, ct) is not { } node || IsNodeReady(node))
        {
            logger.LogDebug("Node {Node} for pod {PodName} is Ready, skipping", nodeName, podName);
            return null;
        }

        // Relocation, never fencing of the node — no taint. The node's Lease must have stayed
        // unchanged for relocationDelay, by the operator's clock (no comparison with the node's).
        // Its watch starts as soon as the pod is seen Terminating on a NotReady node: started only
        // past the terminating threshold below, the two delays added up (210 s, then 600 s).
        var lease = await reads.LeaseAsync(nodeName, ct);
        var renew = lease?.Spec?.RenewTime?.ToUniversalTime().ToString("O") ?? "none";
        var now = timeProvider.GetUtcNow();
        var frozenSince = _leaseFrozenSince.AddOrUpdate(nodeName, (renew, now),
            (_, previous) => previous.Renew == renew ? previous : (renew, now)).Since;

        // Safety: check terminating duration.
        //
        // The threshold must clear the pod's OWN grace period. The default terminating
        // threshold is 30s while SQL Server pods get terminationGracePeriodSeconds=180 — so a pod
        // shutting down perfectly normally (a rolling update, a drain) looked "stuck" after 30s. If the
        // node's kubelet also flapped NotReady in that window, the breakout tore the volumes away from
        // an instance in the middle of its final checkpoint.
        var terminatingDuration = now - pod.Metadata.DeletionTimestamp!.Value.ToUniversalTime();
        var gracePeriod = pod.Spec?.TerminationGracePeriodSeconds ?? 0;
        var effectiveThreshold = Math.Max(opts.TerminatingThresholdSeconds, gracePeriod + opts.TerminatingThresholdSeconds);
        if (terminatingDuration.TotalSeconds < effectiveThreshold)
        {
            logger.LogDebug("Pod {PodName} has been Terminating for {Duration}s, below the effective threshold {Threshold}s " +
                            "(grace period {Grace}s + {Configured}s)",
                podName, (int)terminatingDuration.TotalSeconds, effectiveThreshold, gracePeriod, opts.TerminatingThresholdSeconds);
            return null;
        }

        if (now - frozenSince < TimeSpan.FromSeconds(opts.RelocationDelaySeconds))
        {
            logger.LogDebug("Node {Node} of pod {PodName}: Lease unchanged for {Seconds}s, below relocationDelay {Delay}s",
                nodeName, podName, (int)(now - frozenSince).TotalSeconds, opts.RelocationDelaySeconds);
            return null;
        }

        // The reconcile-paused escape hatch exists so a human can perform manual
        // surgery (split-brain recovery, SMK restore) without the operator acting underneath. The
        // breakout controller is a separate loop and ignored it entirely — it would still taint the
        // node, tear the volumes away and force-delete the pod in the middle of that surgery.
        // Read once the pod is otherwise due, and before anything is done to it.
        if (await IsOwnerPausedAsync(pod, ct))
        {
            logger.LogInformation(
                "Pod {PodName} belongs to a resource with {Annotation}=true; the breakout will not fence it",
                podName, Operator.OperatorLabels.PausedAnnotation);
            return null;
        }

        // Only storage whose detachment withdraws the node's access is relocated.
        var volumes = await CsiVolumesOfAsync(pod, ct);
        var untrusted = volumes.Select(v => v.Driver).Distinct(StringComparer.Ordinal)
            .Where(d => !opts.TrustedFencingCsiDrivers.Contains(d, StringComparer.Ordinal)).ToList();
        if (volumes.Count == 0 || untrusted.Count > 0)
        {
            await PublishEventAsync(pod, "RelocationRefused",
                $"Pod {podName} is stuck on NotReady node {nodeName} but its storage ({(volumes.Count == 0 ? "not CSI" : string.Join(", ", untrusted))}) " +
                "is not in breakout.trustedFencingCsiDrivers: detaching it may not withdraw the node's access. A human decides " +
                "(runbook docs/failure-modes.md#a-node-is-lost).", "Warning", ct);
            return null;
        }

        var newFence = !reads.Blacklist.ContainsKey(nodeName);
        if (newFence)
        {
            logger.LogWarning("Relocating pod {PodName} from lost node {Node} (Lease unchanged for {Seconds}s)",
                podName, nodeName, (int)(now - frozenSince).TotalSeconds);
            await blacklistManager.AddNodeAsync(nodeName, ct);
            reads.Blacklist[nodeName] = now.UtcDateTime;
            metrics.RecordFence(nodeName);
        }
        else
            logger.LogDebug("Node {Node} already counted, relocating pod {PodName}", nodeName, podName);

        var relocation = new Relocation(pod, [.. volumes.Select(v => v.VolumeName)], newFence);
        return await RequestDetachAsync(relocation, reads, ct) ? relocation : null;
    }

    /// <summary>Per node, the last renewTime seen on its Lease and since when (operator clock).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Renew, DateTimeOffset Since)> _leaseFrozenSince = new();

    /// <summary>The volume and the CSI driver behind every claim of the pod; empty when one of them is
    /// not bound or not CSI.</summary>
    private async Task<List<(string VolumeName, string Driver)>> CsiVolumesOfAsync(V1Pod pod, CancellationToken ct)
    {
        var volumes = await Task.WhenAll((pod.Spec?.Volumes ?? [])
            .Select(v => v.PersistentVolumeClaim?.ClaimName).OfType<string>()
            .Select(async claim =>
            {
                var pvc = await kubernetesClient.GetAsync<V1PersistentVolumeClaim>(claim, pod.Metadata.NamespaceProperty, ct);
                if (pvc?.Spec?.VolumeName is not { } volume)
                    return ((string, string)?)null;
                var pv = await kubernetesClient.GetAsync<V1PersistentVolume>(volume, null, ct);
                return pv?.Spec?.Csi?.Driver is { } driver ? (volume, driver) : null;
            }));
        return volumes.Any(v => v is null) ? [] : [.. volumes.Select(v => v!.Value)];
    }

    /// <summary>The detaches already asked for, with the pod they were asked for. A CSI driver that
    /// never confirms (the normal case on genuinely dead hardware) must not be asked again by every
    /// pass.</summary>
    private readonly Dictionary<string, string> _detachRequested = new(StringComparer.Ordinal);

    private static string DetachKey(V1VolumeAttachment va) => va.Metadata.Uid ?? va.Metadata.Name;

    private static string PodKey(V1Pod pod) => pod.Metadata.Uid ?? $"{pod.Metadata.NamespaceProperty}/{pod.Metadata.Name}";

    /// <summary>The attachments of the pod's volumes to its own node.</summary>
    private static List<V1VolumeAttachment> AttachmentsOf(Relocation relocation, List<V1VolumeAttachment> attachments)
        => attachments.Where(va => va.Spec.NodeName == relocation.Pod.Spec.NodeName
                                   && va.Spec.Source?.PersistentVolumeName is { } volume
                                   && relocation.VolumeNames.Contains(volume)).ToList();

    /// <summary>Asks for the detach of the volumes still attached to the lost node, once each. False
    /// when the pod is no longer the one seen in Terminating: nothing may be done to its successor.</summary>
    private async Task<bool> RequestDetachAsync(Relocation relocation, PassReads reads, CancellationToken ct)
    {
        var pod = relocation.Pod;
        var toDetach = AttachmentsOf(relocation, await reads.AttachmentsAsync(ct))
            .Where(va => !_detachRequested.ContainsKey(DetachKey(va)))
            .ToList();
        if (toDetach.Count == 0)
            return true;

        // The name of a VolumeAttachment only depends on its volume, its driver and its node. Had the
        // node come back and the pod been recreated on it, these would be the attachments its
        // successor writes through: the pod is read again just before the detach.
        var current = await kubernetesClient.GetAsync<V1Pod>(pod.Metadata.Name, pod.Metadata.NamespaceProperty, ct);
        if (current is null || current.Metadata.Uid != pod.Metadata.Uid || current.Metadata.DeletionTimestamp is null)
        {
            logger.LogInformation("Pod {PodName} is gone or was recreated since it was seen in Terminating; its volumes are left alone",
                pod.Metadata.Name);
            return false;
        }

        // Recorded before the request: a detach that is never confirmed (a dead node) let the
        // driver's wait run the pass past its deadline before it was recorded, and every pass
        // asked again, waited again, and never reached the pods behind it.
        foreach (var va in toDetach)
            _detachRequested[DetachKey(va)] = PodKey(pod);
        await Gateway.DetachVolumesAsync(pod, fencingDriver, toDetach, ct);
        foreach (var _ in toDetach)
            metrics.RecordVolumeDetach(pod.Metadata.Name);

        await PublishEventAsync(pod, "VolumeDetached",
            $"Detached {toDetach.Count} volume(s) for pod {pod.Metadata.Name} from node {pod.Spec.NodeName}", ct: ct);
        return true;
    }

    /// <summary>
    /// Force-deletes the pods whose volumes have left the lost node. The proof is one LIST sent after
    /// every detach of these pods, never what the pass read before; a pod with an attachment still
    /// present waits for a later pass (no waiting here).
    /// </summary>
    private async Task DeleteDetachedPodsAsync(List<Relocation> relocations, CancellationToken ct)
    {
        if (relocations.Count == 0)
            return;
        List<V1VolumeAttachment> attachments = [.. await kubernetesClient.ListAsync<V1VolumeAttachment>((string?)null, (string?)null, ct) ?? []];

        foreach (var relocation in relocations)
        {
            var pod = relocation.Pod;
            var podName = pod.Metadata.Name;
            var nodeName = pod.Spec.NodeName;
            try
            {
                var remaining = AttachmentsOf(relocation, attachments);
                if (remaining.Count > 0)
                {
                    // Do NOT delete the pod until VAs are truly gone
                    logger.LogWarning(
                        "Post-detach verification: {Count} VolumeAttachment(s) still present for pod {PodName}; deferring the pod deletion " +
                        "(the CSI external-attacher has not run ControllerUnpublishVolume yet)",
                        remaining.Count, podName);
                    continue;
                }

                await Gateway.ForceDeletePodAsync(pod, fencingDriver, ct);
                metrics.RecordForceDelete(podName);

                await PublishEventAsync(pod, "ForcedDeletion",
                    $"Pod {podName} force-deleted after volume detachment", "Warning", ct);

                logger.LogWarning("Pod {PodName} force-deleted from fenced node {Node}", podName, nodeName);

                // Once per pod: a dry run leaves it there, for the next passes to find again.
                if (relocation.NewFence || !IsDryRun)
                    await PublishEventAsync(pod,
                        IsDryRun ? "PodRelocationSimulated" : "PodRelocated",
                        IsDryRun
                            ? $"[DRY-RUN] Pod {podName} would be relocated from lost node {nodeName} (fencingDriver=none)"
                            : $"Pod {podName} relocated from lost node {nodeName}: its VolumeAttachments were removed, then the pod",
                        "Warning", ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Error processing terminating pod {PodName}", podName);
            }
        }
    }

    internal const string FencedTaintKey = "mssql-operator.evariops.com/fenced";

    // The breakout never taints a node any more — a NoExecute taint acted on every workload of
    // the node, other teams' volumes included. The taints of earlier versions are removed by the
    // unfencing below once their node is Ready again.

    private async Task UntaintNodeAsync(V1Node node, CancellationToken ct)
    {
        var taints = node.Spec?.Taints;
        if (taints == null) return;
        if (!taints.Any(t => t.Key == FencedTaintKey)) return;
        await kubernetesClient.PatchAsync(node, [JsonPatch.Replace("/spec/taints", taints.Where(t => t.Key != FencedTaintKey).ToList())], ct);
        logger.LogInformation("Removed {Taint} taint from node {Node}", FencedTaintKey, node.Metadata.Name);
    }

    internal async Task ProcessUnfencingAsync(PassReads reads, CancellationToken ct)
    {
        var opts = options.Value;

        foreach (var nodeName in reads.Blacklist.Keys.ToList())
        {
            try
            {
                var node = await reads.NodeAsync(nodeName, ct);
                if (node == null)
                {
                    logger.LogInformation("Blacklisted node {Node} no longer exists, removing from blacklist", nodeName);
                    await blacklistManager.RemoveNodeAsync(nodeName, ct);
                    reads.Blacklist.Remove(nodeName);
                    metrics.RecordUnfence(nodeName);
                    continue;
                }

                if (!IsNodeReady(node))
                    continue;

                // Check stability: node must be Ready for > grace period
                var readySince = GetReadyTransitionTime(node);
                if (readySince == null)
                    continue;

                var readyDuration = timeProvider.GetUtcNow() - readySince.Value;
                if (readyDuration.TotalSeconds < opts.NodeReadyGracePeriodSeconds)
                {
                    logger.LogDebug("Node {Node} is Ready but only for {Duration}s, need {Grace}s for unfencing",
                        nodeName, (int)readyDuration.TotalSeconds, opts.NodeReadyGracePeriodSeconds);
                    continue;
                }

                logger.LogInformation("Unfencing node {Node} (Ready for {Duration}s)", nodeName, (int)readyDuration.TotalSeconds);
                await UntaintNodeAsync(node, ct);
                await blacklistManager.RemoveNodeAsync(nodeName, ct);
                reads.Blacklist.Remove(nodeName);
                metrics.RecordUnfence(nodeName);

                await PublishNodeEventAsync(node, "NodeUnfenced",
                    $"Node {nodeName} unfenced after recovery", ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Error during unfencing check for node {Node}", nodeName);
            }
        }

        // The Lease watch of a node ends with its loss, and only then: forgetting it while the node is
        // NotReady would start the relocation delay over.
        foreach (var nodeName in _leaseFrozenSince.Keys)
        {
            try
            {
                if (await reads.NodeAsync(nodeName, ct) is not { } node || IsNodeReady(node))
                    _leaseFrozenSince.TryRemove(nodeName, out _);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Could not read node {Node} to end its Lease watch", nodeName);
            }
        }
    }

    internal static bool IsNodeReady(V1Node node)
    {
        var readyCondition = node.Status?.Conditions?
            .FirstOrDefault(c => c.Type == "Ready");
        return readyCondition?.Status == "True";
    }

    internal static bool IsOwnedByStatefulSet(V1Pod pod)
    {
        return pod.Metadata.OwnerReferences?
            .Any(o => o.Kind == "StatefulSet") == true;
    }

    private static DateTimeOffset? GetReadyTransitionTime(V1Node node)
    {
        var readyCondition = node.Status?.Conditions?
            .FirstOrDefault(c => c.Type == "Ready" && c.Status == "True");
        return readyCondition?.LastTransitionTime;
    }

    private async Task PublishEventAsync(V1Pod pod, string reason, string message, string type = "Normal", CancellationToken ct = default)
    {
        try
        {
            await eventPublisher.PublishAsync(pod, reason, message, type, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Failed to publish event {Reason} for pod {PodName}", reason, pod.Metadata.Name);
        }
    }

    private async Task PublishNodeEventAsync(V1Node node, string reason, string message, CancellationToken ct)
    {
        try
        {
            await eventPublisher.PublishAsync(node, reason, message, ct: ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Failed to publish event {Reason} for node {NodeName}", reason, node.Metadata.Name);
        }
    }
}
