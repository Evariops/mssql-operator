using System.Globalization;
using k8s.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using MsSqlOperator.Configuration;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Operator.Abstractions;
using MsSqlOperator.Services.ConnectionFactory;
using MsSqlOperator.Services.Health;
using MsSqlOperator.Services.Kubernetes;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.Controllers;

// The upkeep of a running AG, once a minute: what the replicas must hold, checked in one visit each,
// and what is reported about them. Nothing here is needed to keep the writes going.
public partial class SqlAvailabilityGroupController
{
    private async Task RunUpkeepAsync(SqlAvailabilityGroup entity, AgHealthReport health, IReadOnlyList<V1Pod>? pods, string saPassword,
        string headlessService, string ns, CancellationToken ct)
    {
        // A replica stuck on a lost node, not relocated, is a human's call.
        await GuardedAsync(entity, "LostNodeReport", () => ReportReplicasOnLostNodesAsync(entity, health, pods, ct), ct);
        // An endpoint key that stays unusable is a human's call too, raised by NeedsAttention; a Service
        // Master Key that changed since its last backup gets a new version.
        await GuardedAsync(entity, "ReplicaUpkeep", () => VisitReplicasAsync(entity, saPassword, health.ReachableReplicas,
            ReplicaChecks.EndpointKey | ReplicaChecks.ServiceMasterKey | ReplicaChecks.Memory | ReplicaChecks.HandoffMarker, pods, headlessService, ns, ct), ct);
        await GuardedAsync(entity, "DatabaseSummary", async () =>
        {
            var databases = await DatabasesOfAsync(entity, ns, ct);
            entity.Status!.DatabaseSummary = SummaryOf(databases);
            await PruneSettledDivergencesAsync(entity, databases, ct);
        }, ct);
        await TrackDurabilityAsync(entity, ct);
        if (pods is not null)
            await ReportColocationAsync(entity, pods, ct);
    }

    private async Task ReconcileVolumesAsync(SqlAvailabilityGroup entity, AgHealthReport health, string saPassword, bool alignWithPeers, CancellationToken ct)
    {
        var volumeFull = await volumeAutoGrower.ReconcileAsync(entity, health.ReachableReplicas, saPassword, alignWithPeers, health.VolumesByPod, ct);
        if (volumeFull is not null)
        {
            await eventPublisher.PublishAsync(entity, VolumeFullCondition, volumeFull, "Warning", ct);
            ConditionOps.Set(entity.Status!.Conditions ??= [], VolumeFullCondition, "True", "AutoGrowBlocked", volumeFull);
        }
        else if (entity.Status!.Conditions?.FirstOrDefault(c => c.Type == VolumeFullCondition) is { Status: "True" })
            ConditionOps.Set(entity.Status.Conditions, VolumeFullCondition, "False", "Room",
                "The data and log volumes have room, or can still grow.");
    }

    /// <summary>What a visit checks on a replica.</summary>
    [Flags]
    private enum ReplicaChecks
    {
        EndpointKey = 1,
        ServiceMasterKey = 2,
        Memory = 4,
        HandoffMarker = 8,
    }

    /// <summary>What a visit found on one replica.</summary>
    private sealed class ReplicaVisit(string pod)
    {
        public string Pod { get; } = pod;
        public EndpointKeyUnusableException? KeyUnusable { get; set; }
        public bool KeyBackedUp { get; set; }
        public string? BackupError { get; set; }
        public bool MemoryAligned { get; set; }
        public bool MemoryChanged { get; set; }
        public IReadOnlyList<string>? ReconfigurePending { get; set; }

        /// <summary>The marker the replica is known to hold, with the pod it was seen on.</summary>
        public string? HandoffMark { get; set; }
    }

    /// <summary>What every visit of a pass compares the replicas with. Without <c>MasterKeyPassword</c>
    /// (its Secret is missing) the endpoint key is not checked. <c>BackupPassword</c> is read by the first
    /// replica that has a key to back up; nearly every visit finds none.</summary>
    private sealed record ReplicaExpectations(ReplicaChecks Checks, string EndpointName, string? MasterKeyPassword, Lazy<Task<string?>> BackupPassword,
        int SqlMaxMb, int SqlMinMb, string? Handoff);

    /// <summary>Per AG and pod: the handoff marker last seen or written there, and on which pod instance.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Dictionary<string, string>> HandoffMarked = new();

    /// <summary>
    /// One connection per replica for everything it must hold — it took four, one after the other, on
    /// each replica in turn. The replicas are visited together; a check that fails does not stop the
    /// others. A replica out of <paramref name="replicas"/> did not answer the health check: it is not
    /// tried again here.
    /// </summary>
    private async Task VisitReplicasAsync(SqlAvailabilityGroup entity, string saPassword, IReadOnlyCollection<string> replicas, ReplicaChecks checks,
        IReadOnlyList<V1Pod>? pods, string headlessService, string ns, CancellationToken ct)
    {
        var memory = (entity.Spec.InstanceTemplate ?? new AgInstanceTemplateSpec()).Memory;
        if (memory is null)
            checks &= ~ReplicaChecks.Memory;
        if (evictionVerdicts is null)
            checks &= ~ReplicaChecks.HandoffMarker;
        var expected = new ReplicaExpectations(checks,
            (entity.Spec.Endpoint ?? new AgEndpointSpec()).Name,
            !checks.HasFlag(ReplicaChecks.EndpointKey) ? null
                : entity.Spec.MasterKeyPasswordSecretRef is { } mkRef ? await ResolveSecretAsync(mkRef, ns, ct) : saPassword,
            new(() => KeyMaterialSecrets.GetOrCreateSmkBackupPasswordAsync(kubernetesClient, entity, entity.Spec.SmkBackupPasswordSecretRef, ns, logger, ct)),
            // Same runtimeClassName-aware calculation as the env var — diverging values
            // under Kata made the Aligned status oscillate.
            memory is null ? 0 : MemoryCalculator.CalculateSqlMaxMemoryMb(memory, entity.Spec.InstanceTemplate?.RuntimeClassName),
            memory is null ? 0 : MemoryCalculator.CalculateSqlMinMemoryMb(memory),
            evictionVerdicts?.HandoffSeconds(entity)?.ToString(CultureInfo.InvariantCulture));

        var marks = HandoffMarked.GetValueOrDefault(MemoryKey(entity));
        var visits = await Task.WhenAll(replicas.Select(replica =>
        {
            var pod = pods?.FirstOrDefault(p => p.Metadata.Name == replica);
            return VisitReplicaAsync(entity, saPassword, replica, pod, marks?.GetValueOrDefault(replica), expected, headlessService, ns, ct);
        }));

        var conditions = (entity.Status ??= new SqlAvailabilityGroupStatus()).Conditions ??= [];
        if (expected.MasterKeyPassword is not null)
            ReportEndpointKeys(conditions, visits);
        if (checks.HasFlag(ReplicaChecks.ServiceMasterKey))
            ReportServiceMasterKeyBackups(conditions, visits);
        if (checks.HasFlag(ReplicaChecks.Memory))
            entity.Status.Memory = await ReportMemoryAsync(entity, memory!, expected, visits, ct);
        if (checks.HasFlag(ReplicaChecks.HandoffMarker))
            HandoffMarked[MemoryKey(entity)] = visits.Where(v => v.HandoffMark is not null).ToDictionary(v => v.Pod, v => v.HandoffMark!);
    }

    private async Task<ReplicaVisit> VisitReplicaAsync(SqlAvailabilityGroup entity, string saPassword, string replica, V1Pod? pod, string? knownMark,
        ReplicaExpectations expected, string headlessService, string ns, CancellationToken ct)
    {
        var visit = new ReplicaVisit(replica);
        SqlConnection connection;
        try
        {
            connection = await connectionFactory.OpenAsync($"{replica}.{headlessService}.{ns}.svc.cluster.local", SqlEndpoints.ContainerPort,
                saPassword, SqlProfile.Hadr, "master", ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // It answered the health check of this pass, or its pod is Ready: the next visit looks again.
            logger.LogWarning(ex, "AG {Ag}: {Replica} could not be visited", entity.Metadata.Name, replica);
            visit.BackupError = ex.Message;
            return visit;
        }

        await using (connection)
        {
            if (expected.MasterKeyPassword is { } masterKeyPassword)
                await CheckEndpointKeyAsync(entity, connection, visit, expected.EndpointName, masterKeyPassword, ct);
            if (expected.Checks.HasFlag(ReplicaChecks.ServiceMasterKey))
                await BackUpServiceMasterKeyAsync(entity, connection, visit, pod, expected.BackupPassword, ns, ct);
            if (expected.Checks.HasFlag(ReplicaChecks.Memory))
                await AlignMemoryAsync(connection, visit, expected, ct);
            if (expected.Checks.HasFlag(ReplicaChecks.HandoffMarker))
                await ConvergeHandoffMarkerAsync(entity, connection, visit, pod, knownMark, expected.Handoff, ct);
        }
        return visit;
    }

    /// <summary>
    /// A replica whose pod was recreated with another machine key (every pod before the
    /// machine key was mounted where the engine reads it) cannot decrypt its Service Master Key; its
    /// HADR endpoint certificate is then unusable, every handshake fails with 15581, and it never
    /// rejoins. The master key is opened with its password and bound to the service master key again.
    /// When that is not enough, nothing is regenerated; EndpointKeyUsable=False says which
    /// replicas are stuck and why, and NeedsAttention carries it to a human.
    /// </summary>
    private async Task CheckEndpointKeyAsync(SqlAvailabilityGroup entity, SqlConnection connection, ReplicaVisit visit, string endpointName,
        string masterKeyPassword, CancellationToken ct)
    {
        try
        {
            if (await agManager.EnsureEndpointKeyUsableAsync(connection, endpointName, masterKeyPassword, ct) is { } done)
                await eventPublisher.PublishAsync(entity, "EndpointKeyRecovered",
                    $"The HADR endpoint certificate of {visit.Pod} was unusable (its Service Master Key could not be decrypted " +
                    $"after the pod was recreated): {done}, and the endpoint was restarted.", "Warning", ct);
        }
        catch (EndpointKeyUnusableException ex)
        {
            visit.KeyUnusable = ex;
            await eventPublisher.PublishAsync(entity, "EndpointKeyUnusable",
                $"The HADR endpoint certificate of {visit.Pod} is unusable ({ex.Reason}): {ex.Message}", "Warning", ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "AG {Ag}: could not make the endpoint key of {Replica} usable", entity.Metadata.Name, visit.Pod);
            await eventPublisher.PublishAsync(entity, "EndpointKeyUnusable",
                $"The HADR endpoint certificate of {visit.Pod} could not be checked: {ex.Message}", "Warning", ct);
        }
    }

    private static void ReportEndpointKeys(List<ConditionStatus> conditions, ReplicaVisit[] visits)
    {
        var unusable = visits.Where(v => v.KeyUnusable is not null).ToList();
        if (unusable.Count > 0)
        {
            var replicas = string.Join(", ", unusable.Select(u => $"{u.Pod} ({u.KeyUnusable!.Reason})"));
            ConditionOps.Set(conditions, EndpointKeyUsableCondition, "False", unusable[0].KeyUnusable!.Reason,
                $"The HADR endpoint certificate is unusable on {replicas}. The operator never regenerates the Service " +
                "Master Key, which would lose what it protects. Check first that the machine key Secret is the one the " +
                "data was created with (its sha256 annotation), then the database master key password " +
                "(masterKeyPasswordSecretRef).");
        }
        else if (conditions.FirstOrDefault(c => c.Type == EndpointKeyUsableCondition) is { Status: "False" })
            ConditionOps.Set(conditions, EndpointKeyUsableCondition, "True", "Usable",
                "The HADR endpoint certificate is usable on every reachable replica.");
    }

    /// <summary>
    /// Backs up the Service Master Key of a replica into its <c>{pod}-smk-backup</c> Secret — in the
    /// upkeep too, not only at initialization: a key that changed since (a machine key lost, a manual
    /// regeneration) gets a new version, next to the earlier ones. A failure is a condition, no longer
    /// only a log line. The Secret, which holds every version of the key, is read again when the pod or
    /// the key changed, and once an hour.
    /// </summary>
    private async Task BackUpServiceMasterKeyAsync(SqlAvailabilityGroup entity, SqlConnection connection, ReplicaVisit visit, V1Pod? pod,
        Lazy<Task<string?>> backupPassword, string ns, CancellationToken ct)
    {
        var secretName = $"{visit.Pod}-smk-backup";
        try
        {
            var subject = $"{MemoryKey(entity)}/{visit.Pod}";
            var podUid = pod?.Metadata.Uid;
            var modifiedAt = podUid is null || settledChecks is null ? null : await smkManager.GetSmkModifyDateAsync(connection, ct);
            if (SmkBackups.IsSettled(settledChecks, subject, podUid, modifiedAt))
            {
                visit.KeyBackedUp = true;
                return;
            }
            if (await backupPassword.Value is not { } password)
                return;
            var result = await SmkBackups.EnsureAsync(connection, secretName, ns, entity, password, smkManager, kubernetesClient,
                timeProvider, logger, async () => pod is not null
                    ? pod.Spec?.Volumes?.Any(v => v.Name == StatefulSetBuilder.KeyVolumeName) == true
                    : await SmkBackups.PodMountsKeyVolumeAsync(kubernetesClient, visit.Pod, ns, ct), ct);
            // The date read before the backup: a key changed in between is not settled.
            SmkBackups.Settle(settledChecks, subject, podUid, modifiedAt);
            visit.KeyBackedUp = true;
            if (result.Replaced)
                await eventPublisher.PublishAsync(entity, "SmkBackupStale",
                    $"The service master key of {visit.Pod} changed after its latest backup: added version {result.Key} to secret " +
                    $"{secretName}, the earlier ones are kept.", "Warning", ct);
        }
        catch (Exception ex) when (ex is not ForeignChildException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Failed to backup the SMK of {Pod} — will retry", visit.Pod);
            visit.BackupError = ex.Message;
        }
    }

    private static void ReportServiceMasterKeyBackups(List<ConditionStatus> conditions, ReplicaVisit[] visits)
    {
        var failed = visits.Where(v => v.BackupError is not null).ToList();
        if (failed.Count > 0)
            ConditionOps.Set(conditions, "SmkBackupSucceeded", "False", "BackupFailed",
                $"The service master key could not be backed up on {string.Join("; ", failed.Select(v => $"{v.Pod}: {v.BackupError}"))}");
        else if (visits.Any(v => v.KeyBackedUp))
            ConditionOps.Set(conditions, "SmkBackupSucceeded", "True", "BackedUp",
                "The service master key of each replica reached is backed up to its {pod}-smk-backup secret");
    }

    private async Task AlignMemoryAsync(SqlConnection connection, ReplicaVisit visit, ReplicaExpectations expected, CancellationToken ct)
    {
        try
        {
            var current = await sqlServerManager.GetConfigAsync(connection, SpConfigure.MemoryOptions, ct);
            var values = new Dictionary<string, int>();
            if (SpConfigure.Differs("max server memory (MB)", current.GetValueOrDefault("max server memory (MB)"), expected.SqlMaxMb))
                values["max server memory (MB)"] = expected.SqlMaxMb;
            if (expected.SqlMinMb > 0 && SpConfigure.Differs("min server memory (MB)", current.GetValueOrDefault("min server memory (MB)"), expected.SqlMinMb))
                values["min server memory (MB)"] = expected.SqlMinMb;
            if (values.Count > 0)
            {
                await sqlServerManager.ApplyConfigurationAsync(connection, values, ct);
                visit.MemoryChanged = true;
                logger.LogInformation("Applied memory alignment on {Pod}: max={MaxMb} MB, min={MinMb} MB", visit.Pod, expected.SqlMaxMb, expected.SqlMinMb);
            }
            visit.MemoryAligned = true;
        }
        catch (ReconfigureBlockedException ex)
        {
            // Committing our values would commit the DBA's too.
            visit.ReconfigurePending = ex.Pending;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Failed to apply memory alignment on replica {Pod}", visit.Pod);
        }
    }

    private async Task<MemoryStatus> ReportMemoryAsync(SqlAvailabilityGroup entity, MemorySpec memory, ReplicaExpectations expected,
        ReplicaVisit[] visits, CancellationToken ct)
    {
        var replicaCount = entity.Spec.Replicas.Count;
        var totalMb = MemoryCalculator.ParseToMb(memory.Total);
        var reserveMb = MemoryCalculator.ParseToMb(memory.SystemReserve);
        // A replica that did not answer is not known to be aligned.
        var allAligned = visits.Count(v => v.MemoryAligned) >= replicaCount;

        var conditions = entity.Status!.Conditions ??= [];
        var blocked = visits.Where(v => v.ReconfigurePending is not null).Select(v => $"{v.Pod}: {string.Join(", ", v.ReconfigurePending!)}").ToList();
        if (blocked.Count > 0)
        {
            var message = $"sp_configure values armed by someone else wait for a RECONFIGURE on {string.Join("; ", blocked)}: the " +
                          "operator commits nothing there until they are committed or reverted.";
            ConditionOps.Set(conditions, ReconfigureGuard.Condition, "True", ReconfigureGuard.Condition, message);
            await eventPublisher.PublishAsync(entity, ReconfigureGuard.Condition, message, "Warning", ct);
        }
        else if (allAligned)
            ReconfigureGuard.Clear(conditions);

        // An event when something was actually changed, not on every pass.
        if (allAligned && visits.Any(v => v.MemoryChanged))
            await eventPublisher.PublishAsync(entity, "MemoryConfigured",
                $"Memory aligned on all {replicaCount} replicas: max server memory = {expected.SqlMaxMb} MB (pod limit: {totalMb} MB, reserve: {reserveMb} MB)", ct: ct);

        return new MemoryStatus
        {
            PodLimitMb = totalMb,
            SqlMaxMemoryMb = expected.SqlMaxMb,
            SqlMinMemoryMb = expected.SqlMinMb,
            SystemReserveMb = reserveMb,
            Aligned = allAligned,
        };
    }

    /// <summary>
    /// The marker that arms the preStop wait of a stopping primary, in master of each
    /// reachable replica: the seconds of <see cref="Services.Maintenance.EvictionVerdictPublisher.HandoffSeconds"/>,
    /// or none when no failover will come. Read once per pod instance and value — only the operator
    /// writes it, and master stays on its volume — and written only when it differs.
    /// </summary>
    private async Task ConvergeHandoffMarkerAsync(SqlAvailabilityGroup entity, SqlConnection connection, ReplicaVisit visit, V1Pod? pod,
        string? knownMark, string? desired, CancellationToken ct)
    {
        var mark = pod?.Metadata.Uid is { } uid ? $"{uid}|{desired}" : null;
        if (mark is not null && mark == knownMark)
        {
            visit.HandoffMark = mark;
            return;
        }
        try
        {
            if (await agManager.ReadDatabasePropertyAsync(connection, "master", StatefulSetBuilder.HandoffMarker, ct) != desired)
            {
                await agManager.WriteDatabasePropertyAsync(connection, "master", StatefulSetBuilder.HandoffMarker, desired, ct);
                logger.LogInformation("AG {Name}: primary handoff wait on {Pod} set to {Seconds}", entity.Metadata.Name, visit.Pod, desired ?? "none");
            }
            visit.HandoffMark = mark;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "AG {Name}: could not set the primary handoff marker on {Pod}", entity.Metadata.Name, visit.Pod);
        }
    }
}
