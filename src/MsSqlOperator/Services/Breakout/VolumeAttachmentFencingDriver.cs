using k8s.Models;
using MsSqlOperator.Operator.Client;
using Microsoft.Extensions.Logging;

namespace MsSqlOperator.Services.Breakout;

/// <summary>Raised when a fencing action could not be confirmed: the caller must
/// treat the replica as NOT fenced — never proceed to a data-loss failover on uncertainty.</summary>
public class FencingNotConfirmedException(string message) : InvalidOperationException(message);

public class VolumeAttachmentFencingDriver(
    ILogger<VolumeAttachmentFencingDriver> logger,
    IKubernetesClient kubernetesClient,
    TimeProvider timeProvider) : IFencingDriver
{
    private static readonly TimeSpan ConfirmTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    public async Task DetachVolumesAsync(V1Pod pod, IReadOnlyList<V1VolumeAttachment> volumeAttachments, CancellationToken ct)
    {
        var podName = pod.Metadata.Name;

        foreach (var va in volumeAttachments)
        {
            var vaName = va.Metadata.Name;
            logger.LogWarning("Deleting VolumeAttachment {VaName} for pod {PodName} on node {Node}",
                vaName, podName, va.Spec.NodeName);

            await kubernetesClient.DeleteAsync(va, ct);
        }

        // The delete only marks the object; ControllerUnpublishVolume has not run until the
        // external-attacher releases its finalizer and the object disappears. The breakout loop
        // verifies it (a cheap LIST) and defers the pod deletion while an attachment is still
        // visible: waiting here, 30 s per attachment, ran its pass past its own 30-second deadline.
    }

    public async Task ForceDeletePodAsync(V1Pod pod, CancellationToken ct)
    {
        var podName = pod.Metadata.Name;
        var ns = pod.Metadata.NamespaceProperty;

        logger.LogWarning("Force-deleting pod {PodName} in namespace {Namespace} with gracePeriod=0", podName, ns);
        await kubernetesClient.ForceDeletePodAsync(podName, ns, ct, pod.Metadata.Uid);

        // Fencing is only acquired when the pod is actually gone from etcd.
        if (!await WaitGoneAsync(pod, ct))
            throw new FencingNotConfirmedException(
                $"Pod {ns}/{podName} still present {ConfirmTimeout.TotalSeconds}s after force deletion; fencing not confirmed.");

        logger.LogInformation("Pod {PodName} force-deleted (confirmed gone)", podName);
    }

    /// <summary>Waits for this very pod to leave etcd. Its StatefulSet recreates one under the same
    /// name at once: only the UID tells the two apart.</summary>
    private async Task<bool> WaitGoneAsync(V1Pod pod, CancellationToken ct)
    {
        var deadline = timeProvider.GetUtcNow() + ConfirmTimeout;
        while (timeProvider.GetUtcNow() < deadline)
        {
            if (await IsGoneAsync(pod, ct))
                return true;
            await Task.Delay(PollInterval, timeProvider, ct);
        }
        return await IsGoneAsync(pod, ct);
    }

    private async Task<bool> IsGoneAsync(V1Pod pod, CancellationToken ct)
        => await kubernetesClient.GetAsync<V1Pod>(pod.Metadata.Name, pod.Metadata.NamespaceProperty, ct) is not { } current
           || (pod.Metadata.Uid is { } uid && current.Metadata.Uid is { } currentUid && currentUid != uid);
}
