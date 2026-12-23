using k8s.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MsSqlOperator.Services.Breakout;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Services;

public class FailoverBreakoutServiceTests
{
    private const string InstanceSelector = "mssql-operator.evariops.com/instance";
    private const string AgSelector = "mssql-operator.evariops.com/ag";

    private readonly FakeKubernetesClient _k8sClient = new();
    private readonly FakeFencingDriver _fencingDriver = new();
    private readonly FakeBlacklistManager _blacklistManager = new();
    private readonly FakeEventPublisher _eventPublisher = new();
    private readonly BreakoutMetrics _metrics = new();
    private readonly BreakoutOptions _options;
    private readonly FakeTimeProvider _timeProvider = new();
    private readonly FailoverBreakoutService _service;

    public FailoverBreakoutServiceTests()
    {
        _options = new BreakoutOptions
        {
            Enabled = true,
            ControlLoopPeriodSeconds = 5,
            TerminatingThresholdSeconds = 30,
            NodeReadyGracePeriodSeconds = 60,
            PodSelector = InstanceSelector,
            FencingDriver = "volumeattachment",
            MaxConcurrentFencing = 3,
            BlacklistConfigMapName = "mssql-failover-blacklist",
            BlacklistConfigMapNamespace = "default",
            // Relocate as soon as the node is lost (the delay has its own tests), on a trusted driver.
            RelocationDelaySeconds = 0,
            TrustedFencingCsiDrivers = ["csi.driver"],
        };
        _k8sClient.SetGet("pv-data-0", null, new V1PersistentVolume
        {
            Metadata = new V1ObjectMeta { Name = "pv-data-0" },
            Spec = new V1PersistentVolumeSpec { Csi = new V1CSIPersistentVolumeSource { Driver = "csi.driver", VolumeHandle = "h" } },
        });

        _timeProvider.SetUtcNow(new DateTimeOffset(2026, 5, 10, 15, 0, 0, TimeSpan.Zero));

        _service = new FailoverBreakoutService(
            NullLogger<FailoverBreakoutService>.Instance,
            _k8sClient,
            _fencingDriver,
            _blacklistManager,
            _eventPublisher,
            _metrics,
            Options.Create(_options),
            _timeProvider);
    }

    /// <summary>One pass over this only pod; true when it fenced a node not counted yet.</summary>
    private async Task<bool> ProcessPodAsync(V1Pod pod)
    {
        ArrangeTerminating(pod);
        var fenced = _blacklistManager.AddNodeCalls.Count;
        await ProcessTerminatingPodsAsync();
        return _blacklistManager.AddNodeCalls.Count > fenced;
    }

    /// <summary>The pods are in the API as they were seen in Terminating.</summary>
    private void ArrangeTerminating(params List<V1Pod> pods)
    {
        _k8sClient.SetList(pods, InstanceSelector);
        _k8sClient.SetList(new List<V1Pod>(), AgSelector);
        foreach (var pod in pods)
            _k8sClient.SetGet(pod.Metadata.Name, "default", pod);
    }

    private async Task ProcessTerminatingPodsAsync()
        => await _service.ProcessTerminatingPodsAsync(await _service.StartPassAsync(CancellationToken.None), CancellationToken.None);

    private async Task ProcessUnfencingAsync()
        => await _service.ProcessUnfencingAsync(await _service.StartPassAsync(CancellationToken.None), CancellationToken.None);

    private V1Pod CreateTerminatingPod(string name = "mssql-0", string node = "node-1", int terminatingSeconds = 60) => new()
    {
        Metadata = new V1ObjectMeta
        {
            Name = name,
            NamespaceProperty = "default",
            Uid = "pod-uid-1",
            DeletionTimestamp = _timeProvider.GetUtcNow().AddSeconds(-terminatingSeconds).UtcDateTime,
            OwnerReferences =
            [
                new V1OwnerReference { Kind = "StatefulSet", Name = "mssql", Uid = "sts-uid-1" }
            ]
        },
        Spec = new V1PodSpec
        {
            NodeName = node,
            Volumes =
            [
                new V1Volume { Name = "data", PersistentVolumeClaim = new V1PersistentVolumeClaimVolumeSource { ClaimName = "data-mssql-0" } }
            ]
        }
    };

    private V1Node CreateNotReadyNode(string name = "node-1") => new()
    {
        Metadata = new V1ObjectMeta { Name = name, Uid = "node-uid-1" },
        Status = new V1NodeStatus
        {
            Conditions =
            [
                new V1NodeCondition { Type = "Ready", Status = "False", LastTransitionTime = _timeProvider.GetUtcNow().AddMinutes(-2).UtcDateTime }
            ]
        }
    };

    private V1Node CreateReadyNode(string name = "node-1", int readyForSeconds = 120) => new()
    {
        Metadata = new V1ObjectMeta { Name = name, Uid = "node-uid-1" },
        Status = new V1NodeStatus
        {
            Conditions =
            [
                new V1NodeCondition { Type = "Ready", Status = "True", LastTransitionTime = _timeProvider.GetUtcNow().AddSeconds(-readyForSeconds).UtcDateTime }
            ]
        }
    };

    [Fact]
    public async Task ProcessPod_TerminatingOnNotReadyNode_FencesAndDeletes()
    {
        var pod = CreateTerminatingPod();
        _k8sClient.SetGet("node-1", null, CreateNotReadyNode());
        _k8sClient.SetList(new List<V1VolumeAttachment>());
        _k8sClient.SetGet("data-mssql-0", "default", new V1PersistentVolumeClaim { Spec = new V1PersistentVolumeClaimSpec { VolumeName = "pv-data-0" } });

        var result = await ProcessPodAsync(pod);

        Assert.True(result);
        Assert.Single(_blacklistManager.AddNodeCalls, n => n == "node-1");
        Assert.Single(_fencingDriver.ForceDeleteCalls, p => p == pod);
    }

    [Fact]
    public async Task ProcessPod_BelowTerminatingThreshold_Skips()
    {
        var pod = CreateTerminatingPod(terminatingSeconds: 10); // Below 30s threshold

        var result = await ProcessPodAsync(pod);

        Assert.False(result);
        Assert.Empty(_fencingDriver.ForceDeleteCalls);
    }

    [Fact]
    public async Task ProcessPod_NodeIsReady_Skips()
    {
        var pod = CreateTerminatingPod();
        _k8sClient.SetGet("node-1", null, CreateReadyNode());

        var result = await ProcessPodAsync(pod);

        Assert.False(result);
        Assert.Empty(_fencingDriver.ForceDeleteCalls);
    }

    [Fact]
    public async Task ProcessPod_NotOwnedByStatefulSet_Skips()
    {
        var pod = CreateTerminatingPod();
        pod.Metadata.OwnerReferences = [new V1OwnerReference { Kind = "Deployment", Name = "app" }];

        var result = await ProcessPodAsync(pod);

        Assert.False(result);
        Assert.Empty(_fencingDriver.ForceDeleteCalls);
    }

    [Fact]
    public async Task ProcessPod_NoNodeAssignment_Skips()
    {
        var pod = CreateTerminatingPod();
        pod.Spec.NodeName = null;

        var result = await ProcessPodAsync(pod);

        Assert.False(result);
    }

    [Fact]
    public async Task ProcessPod_AlreadyBlacklisted_DeletesButDoesNotCountAsNewFence()
    {
        var pod = CreateTerminatingPod();
        _k8sClient.SetGet("node-1", null, CreateNotReadyNode());
        _blacklistManager.BlacklistedNodes = new Dictionary<string, DateTime> { ["node-1"] = _timeProvider.GetUtcNow().UtcDateTime };
        _k8sClient.SetList(new List<V1VolumeAttachment>());
        _k8sClient.SetGet("data-mssql-0", "default", new V1PersistentVolumeClaim { Spec = new V1PersistentVolumeClaimSpec { VolumeName = "pv-data-0" } });

        var result = await ProcessPodAsync(pod);

        Assert.False(result); // Not counted as new fence
        Assert.Empty(_blacklistManager.AddNodeCalls);
        Assert.Single(_fencingDriver.ForceDeleteCalls, p => p == pod);
    }

    [Fact]
    public async Task ProcessPod_WithVolumeAttachments_DetachesThenDeletes()
    {
        var pod = CreateTerminatingPod();
        var va = new V1VolumeAttachment
        {
            Metadata = new V1ObjectMeta { Name = "va-1" },
            Spec = new V1VolumeAttachmentSpec
            {
                NodeName = "node-1",
                Attacher = "csi.driver",
                Source = new V1VolumeAttachmentSource { PersistentVolumeName = "pv-data-0" }
            }
        };

        _k8sClient.SetGet("node-1", null, CreateNotReadyNode());
        _k8sClient.SetGet("data-mssql-0", "default", new V1PersistentVolumeClaim { Spec = new V1PersistentVolumeClaimSpec { VolumeName = "pv-data-0" } });

        // First list returns the attachment, subsequent lists return none (detached).
        var callCount = 0;
        _k8sClient.SetListFunc<V1VolumeAttachment>(() =>
        {
            callCount++;
            return callCount == 1 ? [va] : [];
        });

        var result = await ProcessPodAsync(pod);

        Assert.True(result);
        Assert.Single(_fencingDriver.DetachCalls, c => c.Pod == pod && c.Attachments.Count == 1);
        Assert.Single(_fencingDriver.ForceDeleteCalls, p => p == pod);
    }

    [Fact]
    public async Task ProcessTerminatingPods_ExceedsMaxConcurrent_StopsFencing()
    {
        _options.MaxConcurrentFencing = 1;

        // Already 1 node fenced
        _blacklistManager.BlacklistedNodes = new Dictionary<string, DateTime> { ["node-0"] = DateTime.UtcNow };

        ArrangeTerminating(CreateTerminatingPod());

        await ProcessTerminatingPodsAsync();

        Assert.Empty(_fencingDriver.ForceDeleteCalls);
    }

    [Fact]
    public async Task ProcessUnfencing_NodeReadyBeyondGrace_Unfences()
    {
        var nodeName = "node-3";
        _blacklistManager.BlacklistedNodes = new Dictionary<string, DateTime> { [nodeName] = _timeProvider.GetUtcNow().AddMinutes(-5).UtcDateTime };
        _k8sClient.SetGet(nodeName, null, CreateReadyNode(nodeName, readyForSeconds: 120));

        await ProcessUnfencingAsync();

        Assert.Single(_blacklistManager.RemoveNodeCalls, n => n == nodeName);
    }

    [Fact]
    public async Task ProcessUnfencing_NodeReadyBelowGrace_DoesNotUnfence()
    {
        var nodeName = "node-3";
        _blacklistManager.BlacklistedNodes = new Dictionary<string, DateTime> { [nodeName] = _timeProvider.GetUtcNow().AddMinutes(-1).UtcDateTime };
        _k8sClient.SetGet(nodeName, null, CreateReadyNode(nodeName, readyForSeconds: 30)); // Only 30s, need 60s

        await ProcessUnfencingAsync();

        Assert.Empty(_blacklistManager.RemoveNodeCalls);
    }

    [Fact]
    public async Task ProcessUnfencing_NodeStillNotReady_DoesNotUnfence()
    {
        var nodeName = "node-3";
        _blacklistManager.BlacklistedNodes = new Dictionary<string, DateTime> { [nodeName] = _timeProvider.GetUtcNow().AddMinutes(-5).UtcDateTime };
        _k8sClient.SetGet(nodeName, null, CreateNotReadyNode(nodeName));

        await ProcessUnfencingAsync();

        Assert.Empty(_blacklistManager.RemoveNodeCalls);
    }

    [Fact]
    public async Task ProcessUnfencing_NodeDeleted_RemovesFromBlacklist()
    {
        var nodeName = "node-3";
        _blacklistManager.BlacklistedNodes = new Dictionary<string, DateTime> { [nodeName] = _timeProvider.GetUtcNow().AddMinutes(-5).UtcDateTime };
        _k8sClient.SetGet<V1Node>(nodeName, null, null);

        await ProcessUnfencingAsync();

        Assert.Single(_blacklistManager.RemoveNodeCalls, n => n == nodeName);
    }

    [Fact]
    public void IsNodeReady_WithReadyCondition_ReturnsTrue()
    {
        Assert.True(FailoverBreakoutService.IsNodeReady(CreateReadyNode()));
    }

    [Fact]
    public void IsNodeReady_WithNotReadyCondition_ReturnsFalse()
    {
        Assert.False(FailoverBreakoutService.IsNodeReady(CreateNotReadyNode()));
    }

    [Fact]
    public void IsOwnedByStatefulSet_WithStatefulSetOwner_ReturnsTrue()
    {
        Assert.True(FailoverBreakoutService.IsOwnedByStatefulSet(CreateTerminatingPod()));
    }

    [Fact]
    public void IsOwnedByStatefulSet_WithDeploymentOwner_ReturnsFalse()
    {
        var pod = CreateTerminatingPod();
        pod.Metadata.OwnerReferences = [new V1OwnerReference { Kind = "Deployment" }];
        Assert.False(FailoverBreakoutService.IsOwnedByStatefulSet(pod));
    }

    [Fact]
    public void IsOwnedByStatefulSet_NoOwnerReferences_ReturnsFalse()
    {
        var pod = CreateTerminatingPod();
        pod.Metadata.OwnerReferences = null;
        Assert.False(FailoverBreakoutService.IsOwnedByStatefulSet(pod));
    }

    private static V1VolumeAttachment Attachment(string name, string node = "node-1", string volume = "pv-data-0") => new()
    {
        Metadata = new V1ObjectMeta { Name = name, Uid = $"uid-{name}" },
        Spec = new V1VolumeAttachmentSpec
        {
            NodeName = node,
            Attacher = "csi.driver",
            Source = new V1VolumeAttachmentSource { PersistentVolumeName = volume }
        }
    };

    [Fact]
    public async Task Detach_OnlyTheAttachmentsOfThePodVolumesToItsNode()
    {
        ArrangeFenceablePod();
        _k8sClient.SetList(new List<V1VolumeAttachment>
        {
            Attachment("va-match"), Attachment("va-other-node", node: "node-2"), Attachment("va-other-pv", volume: "pv-other"),
        });

        await ProcessPodAsync(CreateTerminatingPod());

        Assert.Equal("va-match", Assert.Single(Assert.Single(_fencingDriver.DetachCalls).Attachments).Metadata.Name);
    }

    // ── What a pass reads, and what it must read again ───────────────

    /// <summary>A lost node with <paramref name="count"/> pods, each on its own attached volume.</summary>
    private List<V1VolumeAttachment> ArrangeLostNode(int count)
    {
        ArrangeFenceablePod();
        var pods = new List<V1Pod>();
        var attachments = new List<V1VolumeAttachment>();
        for (var i = 0; i < count; i++)
        {
            var pod = CreateTerminatingPod($"mssql-{i}");
            pod.Metadata.Uid = $"pod-uid-{i}";
            pod.Metadata.Labels = new Dictionary<string, string> { [InstanceSelector] = $"mssql-{i}" };
            pod.Spec.Volumes = [new V1Volume { Name = "data", PersistentVolumeClaim = new V1PersistentVolumeClaimVolumeSource { ClaimName = $"claim-{i}" } }];
            pods.Add(pod);
            attachments.Add(Attachment($"va-{i}", volume: $"pv-{i}"));
            _k8sClient.SetGet($"claim-{i}", "default", new V1PersistentVolumeClaim { Spec = new V1PersistentVolumeClaimSpec { VolumeName = $"pv-{i}" } });
            _k8sClient.SetGet($"pv-{i}", null, new V1PersistentVolume
            {
                Spec = new V1PersistentVolumeSpec { Csi = new V1CSIPersistentVolumeSource { Driver = "csi.driver", VolumeHandle = "h" } },
            });
        }
        ArrangeTerminating(pods);
        return attachments;
    }

    [Fact]
    public async Task LostNode_WithManyPods_ReadsWhatTheyShareOnce()
    {
        var attachments = ArrangeLostNode(10);
        // What the driver detached is gone from the next LIST.
        _k8sClient.SetListFunc<V1VolumeAttachment>(() => attachments
            .Where(va => !_fencingDriver.DetachCalls.Any(c => c.Attachments.Contains(va))).ToList());

        await _service.RunLoopAsync(CancellationToken.None);

        Assert.Equal(10, _fencingDriver.ForceDeleteCalls.Count);
        Assert.Single(_k8sClient.GetCalls, c => c.Type == nameof(V1Node));
        Assert.Single(_k8sClient.GetCalls, c => c.Type == nameof(V1Lease));
        Assert.Equal(1, _blacklistManager.GetBlacklistedNodesCallCount);
        // One to know what to detach, one after the detaches: whatever the number of pods.
        Assert.Equal(2, _k8sClient.ListCalls.Count(c => c.Type == nameof(V1VolumeAttachment)));
    }

    [Fact]
    public async Task PodIsDeleted_OnAReadSentAfterItsDetach()
    {
        var attachments = ArrangeLostNode(2);
        var detachesSeen = new List<int>();
        _k8sClient.SetListFunc<V1VolumeAttachment>(() =>
        {
            detachesSeen.Add(_fencingDriver.DetachCalls.Count);
            // The attachment of the second pod is never released.
            return _fencingDriver.DetachCalls.Count == 0 ? attachments : [attachments[1]];
        });

        await ProcessTerminatingPodsAsync();

        Assert.Equal([0, 2], detachesSeen);
        Assert.Equal("mssql-0", Assert.Single(_fencingDriver.ForceDeleteCalls).Metadata.Name);
    }

    [Fact]
    public async Task PodRecreatedSinceItWasSeen_KeepsItsVolumes()
    {
        // Same name, same node, same volume: the attachment has the same name too.
        ArrangeFenceablePod();
        _k8sClient.SetList(new List<V1VolumeAttachment> { Attachment("va-1") });
        ArrangeTerminating(CreateTerminatingPod());
        var successor = CreateTerminatingPod();
        successor.Metadata.Uid = "pod-uid-2";
        successor.Metadata.DeletionTimestamp = null;
        _k8sClient.SetGet("mssql-0", "default", successor);

        await ProcessTerminatingPodsAsync();

        Assert.Empty(_fencingDriver.DetachCalls);
        Assert.Empty(_fencingDriver.ForceDeleteCalls);
    }

    [Fact]
    public async Task DetachNeverConfirmed_IsAskedOnce_ThenForgottenWithItsPod()
    {
        ArrangeFenceablePod();
        _k8sClient.SetList(new List<V1VolumeAttachment> { Attachment("va-1") });

        await ProcessPodAsync(CreateTerminatingPod());
        await ProcessPodAsync(CreateTerminatingPod());

        Assert.Single(_fencingDriver.DetachCalls);
        Assert.Empty(_fencingDriver.ForceDeleteCalls);

        ArrangeTerminating(); // the pod has left
        await ProcessTerminatingPodsAsync();
        await ProcessPodAsync(CreateTerminatingPod());

        Assert.Equal(2, _fencingDriver.DetachCalls.Count);
    }

    [Fact]
    public async Task PausedOwner_IsReadBeforeAnythingIsDone_AndOnlyOnceThePodIsDue()
    {
        ArrangeFenceablePod();
        _k8sClient.SetList(new List<V1VolumeAttachment> { Attachment("va-1") });
        _k8sClient.SetGet("mssql", "default", new MsSqlOperator.Entities.V1Alpha1.SqlInstance
        {
            Metadata = new V1ObjectMeta
            {
                Name = "mssql",
                NamespaceProperty = "default",
                Annotations = new Dictionary<string, string> { [MsSqlOperator.Operator.OperatorLabels.PausedAnnotation] = "true" },
            },
        });
        V1Pod Pod(int terminatingSeconds)
        {
            var pod = CreateTerminatingPod(terminatingSeconds: terminatingSeconds);
            pod.Metadata.Labels = new Dictionary<string, string> { [InstanceSelector] = "mssql" };
            return pod;
        }

        await ProcessPodAsync(Pod(terminatingSeconds: 10));
        Assert.DoesNotContain(_k8sClient.GetCalls, c => c.Type == "SqlInstance");

        Assert.False(await ProcessPodAsync(Pod(terminatingSeconds: 60)));

        Assert.Single(_k8sClient.GetCalls, c => c.Type == "SqlInstance");
        Assert.Empty(_fencingDriver.DetachCalls);
        Assert.Empty(_fencingDriver.ForceDeleteCalls);
        Assert.Empty(_eventPublisher.Reasons);
    }

    [Fact]
    public async Task LeaseWatch_SurvivesAPassWithoutThePod_ButNotAReadyNode()
    {
        ArrangeFenceablePod();
        _options.RelocationDelaySeconds = 600;
        async Task PassWithoutPodAsync()
        {
            ArrangeTerminating();
            await _service.RunLoopAsync(CancellationToken.None);
        }

        Assert.False(await ProcessPodAsync(CreateTerminatingPod()));
        await PassWithoutPodAsync(); // still NotReady: the watch goes on
        _timeProvider.Advance(TimeSpan.FromSeconds(601));
        Assert.True(await ProcessPodAsync(CreateTerminatingPod()));

        _k8sClient.SetGet("node-1", null, CreateReadyNode());
        await PassWithoutPodAsync(); // back: the watch ends
        _k8sClient.SetGet("node-1", null, CreateNotReadyNode());
        Assert.False(await ProcessPodAsync(CreateTerminatingPod()));
    }

    [Fact]
    public async Task RunLoop_ExecutesBothProcessingAndUnfencing()
    {
        _k8sClient.SetList(new List<V1Pod>(), InstanceSelector);
        _k8sClient.SetList(new List<V1Pod>(), AgSelector);

        await _service.RunLoopAsync(CancellationToken.None);

        Assert.Single(_k8sClient.ListCalls, c => c.Type == "V1Pod" && c.LabelSelector == InstanceSelector);
        Assert.Equal(1, _blacklistManager.GetBlacklistedNodesCallCount);
    }

    // ── Fail closed, bounded pass ─────────────────────────────────

    [Fact]
    public async Task ProcessTerminatingPods_OwnerUnreadable_NotFenced()
    {
        // The pause annotation exists so a human can operate by hand; an owner that cannot be read
        // may be paused, and a fencing cannot be undone.
        ArrangeFenceablePod();
        var pod = CreateTerminatingPod();
        pod.Metadata.Labels = new Dictionary<string, string> { [InstanceSelector] = "mssql" };
        _k8sClient.SetList(new List<V1Pod> { pod }, InstanceSelector);
        _k8sClient.SetGetFailure<MsSqlOperator.Entities.V1Alpha1.SqlInstance>("mssql", "default", new HttpRequestException("timeout"));

        await ProcessTerminatingPodsAsync();

        Assert.Empty(_fencingDriver.ForceDeleteCalls);
        Assert.Empty(_fencingDriver.DetachCalls);
    }

    [Fact]
    public async Task RunPass_ApiCallThatHangs_IsCutShortByTheDeadline()
    {
        ArrangeFenceablePod();
        _options.PassDeadlineSeconds = 1;
        _fencingDriver.Hang = true;

        var pass = _service.RunPassAsync(CancellationToken.None);
        Assert.Single(_fencingDriver.ForceDeleteCalls);
        Assert.False(pass.IsCompleted);
        _timeProvider.Advance(TimeSpan.FromSeconds(1));

        Assert.False(await pass.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    // ── Relocation, not fencing ────────────────────────────────

    [Fact]
    public async Task ProcessPod_LeaseStillMovingOrDelayNotElapsed_NoRelocation()
    {
        ArrangeFenceablePod();
        _options.RelocationDelaySeconds = 600;
        var pod = CreateTerminatingPod();

        Assert.False(await ProcessPodAsync(pod));
        _timeProvider.Advance(TimeSpan.FromSeconds(300));
        Assert.False(await ProcessPodAsync(pod));
        Assert.Empty(_fencingDriver.ForceDeleteCalls);

        _timeProvider.Advance(TimeSpan.FromSeconds(301)); // the Lease never moved: 601 s
        Assert.True(await ProcessPodAsync(pod));
        Assert.Single(_fencingDriver.ForceDeleteCalls);
    }

    [Fact]
    public async Task ProcessPod_UntrustedStorage_NoRelocation_AHumanDecides()
    {
        ArrangeFenceablePod();
        _options.TrustedFencingCsiDrivers = ["other.driver"];

        Assert.False(await ProcessPodAsync(CreateTerminatingPod()));

        Assert.Empty(_fencingDriver.ForceDeleteCalls);
        Assert.Empty(_fencingDriver.DetachCalls);
        Assert.Contains("RelocationRefused", _eventPublisher.Reasons);
    }

    [Fact]
    public async Task ProcessPod_Relocates_WithoutEverTaintingTheNode()
    {
        ArrangeFenceablePod();

        await ProcessPodAsync(CreateTerminatingPod());

        Assert.Single(_fencingDriver.ForceDeleteCalls);
        Assert.DoesNotContain(_k8sClient.PatchCalls, c => c.Entity is V1Node);
        Assert.Empty(_k8sClient.UpdateCalls.OfType<V1Node>());
    }

    // ── Fencing rate window ──────────────────────────────────────

    private void ArrangeFenceablePod()
    {
        _k8sClient.SetList(new List<V1Pod> { CreateTerminatingPod() }, InstanceSelector);
        _k8sClient.SetList(new List<V1Pod>(), AgSelector);
        _k8sClient.SetGet("node-1", null, CreateNotReadyNode());
        _k8sClient.SetList(new List<V1VolumeAttachment>());
        _k8sClient.SetGet("data-mssql-0", "default", new V1PersistentVolumeClaim { Spec = new V1PersistentVolumeClaimSpec { VolumeName = "pv-data-0" } });
    }

    [Fact]
    public async Task ProcessTerminating_StaleBlacklistEntriesOutsideWindow_DoNotBlockNewFencing()
    {
        _options.MaxConcurrentFencing = 1;
        _options.FencingRateWindowSeconds = 300;
        ArrangeFenceablePod();
        // Node fenced 10 min ago → outside the 5-min window → must not count toward the limit.
        _blacklistManager.BlacklistedNodes = new Dictionary<string, DateTime> { ["dead-node"] = _timeProvider.GetUtcNow().AddMinutes(-10).UtcDateTime };

        await ProcessTerminatingPodsAsync();

        Assert.Single(_blacklistManager.AddNodeCalls, n => n == "node-1");
    }

    [Fact]
    public async Task ProcessTerminating_RecentFencingAtLimit_BlocksNewFencing()
    {
        _options.MaxConcurrentFencing = 1;
        _options.FencingRateWindowSeconds = 300;
        ArrangeFenceablePod();
        // Node fenced 1 min ago → inside the window → limit of 1 already reached.
        _blacklistManager.BlacklistedNodes = new Dictionary<string, DateTime> { ["recent-node"] = _timeProvider.GetUtcNow().AddSeconds(-60).UtcDateTime };

        await ProcessTerminatingPodsAsync();

        Assert.Empty(_blacklistManager.AddNodeCalls);
    }

    [Fact]
    public async Task ProcessTerminating_RecentFencingAtLimit_TheOtherPodsOfAFencedNodeAreStillRelocated()
    {
        _options.MaxConcurrentFencing = 1;
        _options.FencingRateWindowSeconds = 300;
        ArrangeFenceablePod();
        // The node of this pod is the one that was fenced: relocating the pod fences nothing more. Three
        // nodes lost together used to leave the rest of their pods there for the whole window.
        _blacklistManager.BlacklistedNodes = new Dictionary<string, DateTime> { ["node-1"] = _timeProvider.GetUtcNow().AddSeconds(-60).UtcDateTime };

        await ProcessTerminatingPodsAsync();

        Assert.Single(_fencingDriver.ForceDeleteCalls);
        Assert.Contains("PodRelocated", _eventPublisher.Reasons);
    }
}
