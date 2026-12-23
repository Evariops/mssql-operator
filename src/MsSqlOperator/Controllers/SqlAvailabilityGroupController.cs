using MsSqlOperator.Services.Actuation;
using k8s;
using k8s.Models;
using MsSqlOperator.Operator;
using MsSqlOperator.Operator.Abstractions;
using MsSqlOperator.Operator.Client;
using MsSqlOperator.Operator.Runtime;
using Microsoft.Extensions.Logging;
using MsSqlOperator.Configuration;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Services.ConnectionFactory;
using MsSqlOperator.Services.Health;
using MsSqlOperator.Services.Kubernetes;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.Controllers;

[EntityRbac(typeof(SqlAvailabilityGroup), Verbs = RbacVerb.All)]
[EntityRbac(typeof(V1PodDisruptionBudget), Verbs = RbacVerb.Get | RbacVerb.List | RbacVerb.Create | RbacVerb.Update | RbacVerb.Patch | RbacVerb.Delete)]
[EntityRbac(typeof(V1StorageClass), Verbs = RbacVerb.Get | RbacVerb.List)]
public partial class SqlAvailabilityGroupController(
    ILogger<SqlAvailabilityGroupController> logger,
    IKubernetesClient kubernetesClient,
    IStatefulSetBuilder statefulSetBuilder,
    IServiceBuilder serviceBuilder,
    IEventPublisher eventPublisher,
    ICiliumNetworkPolicyBuilder networkPolicyBuilder,
    IMssqlConfBuilder mssqlConfBuilder,
    IMachineKeyManager machineKeyManager,
    ISqlConnectionFactory connectionFactory,
    ISqlAgManager agManager,
    IAgPodManager agPodManager,
    IAgHealthChecker agHealthChecker,
    IAgFailoverOrchestrator failoverOrchestrator,
    IAgRollingUpdateOrchestrator rollingUpdateOrchestrator,
    ISqlServerManager sqlServerManager,
    IServiceMasterKeyManager smkManager,
    ISaPasswordConverger saPasswordConverger,
    IRolloutBudget rolloutBudget,
    IVolumeAutoGrower volumeAutoGrower,
    Operator.Registration.OperatorOptions options,
    Services.Metrics.OperatorMetrics metrics,
    TimeProvider timeProvider,
    MsSqlOperator.Services.Actuation.ActuationGateway? gateway = null,
    Services.Control.ControlRegistry? controlRegistry = null,
    Services.Control.ElectionShell? electionShell = null,
    Services.Health.IAgStateStore? stateStore = null,
    IEnumerable<Operator.Runtime.IEntityRuntime>? runtimes = null,
    Services.Health.AgSupervisor? supervisor = null,
    Services.ConnectionFactory.EndpointHealth? endpointHealth = null,
    Services.Control.KeyFingerprints? keyFingerprints = null,
    Services.ConnectionFactory.TargetLimiter? targetLimiter = null,
    Services.Maintenance.MaintenanceObserver? maintenanceObserver = null,
    Services.Maintenance.EvictionVerdictPublisher? evictionVerdicts = null,
    Operator.Runtime.IResourceCache? resourceCache = null,
    SettledChecks? settledChecks = null) : IEntityController<SqlAvailabilityGroup>
{
    /// <summary>The way to a disruptive or destructive action.</summary>
    private MsSqlOperator.Services.Actuation.ActuationGateway Gateway => gateway ?? MsSqlOperator.Services.Actuation.ActuationGateway.Default;

    private const string CertNamePrefix = "HadrCert_";
    private const string LoginPrefix = "hadr_";

    public async Task<ReconciliationResult<SqlAvailabilityGroup>> ReconcileAsync(SqlAvailabilityGroup entity, CancellationToken ct)
    {
        logger.LogDebug("Reconciling SqlAvailabilityGroup {Name} (phase={Phase})", entity.Metadata.Name, entity.Status?.Phase ?? "null");

        var ns = entity.Metadata.NamespaceProperty;
        var name = entity.Metadata.Name;
        var edition = entity.Spec.Edition;
        var isStandard = edition.Equals("Standard", StringComparison.OrdinalIgnoreCase);

        // Refuse to touch children that belong to a resource of another kind.
        try
        {
            return await ReconcileGuardedAsync(entity, ct);
        }
        catch (ForeignChildException ex)
        {
            logger.LogError(ex, "SqlAvailabilityGroup {Name}: refusing to reconcile — {Message}", name, ex.Message);
            await eventPublisher.PublishAsync(entity, "ForeignChildResource", ex.Message, "Warning", ct);
            entity = await MarkNotReady(entity, "ForeignChildResource", ex.Message, ct);
            return ReconciliationResult<SqlAvailabilityGroup>.Success(entity, TimeSpan.FromMinutes(5));
        }
    }

    private async Task<ReconciliationResult<SqlAvailabilityGroup>> ReconcileGuardedAsync(SqlAvailabilityGroup entity, CancellationToken ct)
    {
        var ns = entity.Metadata.NamespaceProperty;
        var name = entity.Metadata.Name;
        var edition = entity.Spec.Edition;
        var isStandard = edition.Equals("Standard", StringComparison.OrdinalIgnoreCase);

        var saPassword = await ResolveSaPasswordAsync(entity, ns, ct);
        if (saPassword == null)
        {
            logger.LogWarning("SA password secret not found for AG {Name}", name);
            // Failure is a condition, not a phase. The old UpdatePhase("Failed", …)
            // trapped the AG — the phase switch below has no "Failed" arm, so once persisted the AG
            // never reconciled again, even after the secret reappeared. MarkNotReady keeps the real
            // operational phase and surfaces the cause via Ready=False; the next reconcile self-heals.
            entity = await MarkNotReady(entity, "SaPasswordNotFound", "SA password secret not found", ct);
            return ReconciliationResult<SqlAvailabilityGroup>.Success(entity, TimeSpan.FromSeconds(30));
        }

        // The replicas a node maintenance is about to stop, from the watches (no API call). The
        // phase handlers write it with the rest of the status; unchanged, nothing is written.
        if (maintenanceObserver is not null)
        {
            entity.Status ??= new SqlAvailabilityGroupStatus();
            entity.Status.Maintenance = await maintenanceObserver.ObserveAsync(entity, entity.Status.Maintenance,
                entity.Status.Conditions ??= [], ct);
        }

        var phase = entity.Status?.Phase ?? "Pending";

        // "Failed" is no longer a phase the operator writes, but AGs persisted by
        // an earlier version still carry it — and the switch below has no arm for it, so they would
        // never reconcile again. Migrate them once, to the phase that reflects reality.
        if (phase == "Failed")
        {
            var sts = await kubernetesClient.GetAsync<V1StatefulSet>(name, ns, ct);
            phase = sts is null ? "Pending" : "Degraded";
            entity.Status!.Phase = phase;
            await eventPublisher.PublishAsync(entity, "LegacyFailedPhaseMigrated",
                $"AG was stuck in the legacy terminal phase Failed; resuming reconciliation in phase {phase}", "Warning", ct);
            logger.LogWarning("AG {Name}: migrated legacy Failed phase to {Phase}", name, phase);
        }

        // Before it runs, an AG holds none of its evictions.
        if (evictionVerdicts is not null && phase is Phases.Pending or Phases.Initializing)
            await evictionVerdicts.PublishAsync(entity, health: null, operationInProgress: null, ct);

        entity = phase switch
        {
            "Pending" => await ReconcilePendingAsync(entity, saPassword, isStandard, ct),
            "Initializing" => await ReconcileInitializingAsync(entity, saPassword, isStandard, ct),
            "Running" or "Degraded" => await ReconcileRunningAsync(entity, saPassword, isStandard, ct),
            "FailingOver" => await ReconcileRunningAsync(entity, saPassword, isStandard, ct),
            _ => entity
        };

        // If still initializing/waiting for pods, requeue in 15s
        var currentPhase = entity.Status?.Phase;
        // "WaitingForPods" is a reason, never a phase — the old check was dead.
        if (currentPhase is Phases.Initializing or Phases.Pending)
            return ReconciliationResult<SqlAvailabilityGroup>.Success(entity, TimeSpan.FromSeconds(15));

        // Steady-state phases must be re-reconciled periodically: a primary that dies
        // without touching the CR would otherwise never be re-detected (no event watch fires).
        if (currentPhase is Phases.Running or Phases.Degraded or Phases.FailingOver)
        {
            var status = entity.Status!;
            // An AG losing or changing its primary is served ahead of the steady ones of the fleet.
            ReconciliationResult<SqlAvailabilityGroup> Urgently(TimeSpan after) => new() { Entity = entity, RequeueAfter = after, Urgent = true };
            // A fencing in progress is followed every second, outside the pass: waiting for it inside
            // the pass held one of the two workers of the kind for up to 45 s.
            if (status.Fencing is not null)
                return Urgently(FencingFollowInterval);
            // Right after a failover, the previous primary may come back as PRIMARY any second.
            if (WatchedResurrection(entity) is not null)
                return Urgently(ResurrectionWatchInterval);
            // A failover asked by a maintenance or by the rolling update in this pass runs on the next one, at once.
            if (status.Maintenance?.FailoverTarget is not null || status.RollingUpdate?.FailoverTarget is not null)
                return Urgently(TimeSpan.FromSeconds(1));
            // Without a primary, the next pass comes when it can decide something.
            if (status.PrimaryUnreachableCount > 0 || status.PrimaryUnreachableFromOperatorSince is not null)
                return Urgently(AgFailoverOrchestrator.NextPassWithoutPrimary(entity.Spec.Failover ?? new AgFailoverSpec(), status,
                    timeProvider.GetUtcNow().UtcDateTime));
            // A replica that refused the secondary role is asked again shortly.
            if (failoverOrchestrator.IsReattaching(ns, name))
                return Urgently(TimeSpan.FromSeconds(2));
            var urgent = currentPhase == Phases.FailingOver || status.FailoverIntent is not null;
            var interval = entity.Spec.Failover?.HealthCheckIntervalSeconds ?? 10;
            // A verdict lives 30 s; while an eviction waits, it follows the AG every 5 s.
            if (status.Maintenance?.Pods.Any(p => p.RequestedAt is not null) == true)
                interval = Math.Min(interval, EvictionVerdictPassSeconds);
            // A primary being lost is followed at least every 10 s, whatever the configured interval.
            if (urgent)
                interval = Math.Min(interval, 10);
            return new ReconciliationResult<SqlAvailabilityGroup>
            {
                Entity = entity,
                RequeueAfter = TimeSpan.FromSeconds(Math.Max(5, interval)),
                Urgent = urgent,
            };
        }

        // Unknown phases (should not occur — "Failed" is no longer a persisted phase):
        // slow requeue as a safety net.
        return ReconciliationResult<SqlAvailabilityGroup>.Success(entity, TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// Represents a failure as a Ready=False condition WITHOUT persisting a
    /// terminal "Failed" phase. The phase switch in <see cref="ReconcileAsync"/> only routes
    /// Pending/Initializing/Running/Degraded/FailingOver; a persisted "Failed" therefore stopped
    /// the AG reconciling forever (health, failover, rolling update all frozen) even once the cause
    /// was fixed. Here the AG keeps its real operational phase — an already-running AG whose
    /// machine-key secret vanished is Degraded (still routed to ReconcileRunningAsync, so it
    /// self-heals when the secret returns); a not-yet-started one stays Pending.
    /// </summary>
    private async Task<SqlAvailabilityGroup> MarkNotReady(SqlAvailabilityGroup entity, string reason, string message, CancellationToken ct)
    {
        entity.Status ??= new SqlAvailabilityGroupStatus();
        var current = entity.Status.Phase;
        entity.Status.Phase = current is "Running" or "Degraded" or "FailingOver"
            ? "Degraded"
            : string.IsNullOrEmpty(current) ? "Pending" : current;
        entity.Status.ObservedGeneration = entity.Metadata.Generation ?? 0;
        entity.Status.Conditions ??= [];
        ConditionOps.Set(entity.Status.Conditions, "Ready", "False", reason, message);
        return await kubernetesClient.UpdateStatusAsync(entity, ct);
    }

    // ── Phase: Pending → Initializing ─────────────────────

    private async Task<SqlAvailabilityGroup> ReconcilePendingAsync(SqlAvailabilityGroup entity, string saPassword, bool isStandard, CancellationToken ct)
    {
        var ns = entity.Metadata.NamespaceProperty;
        var name = entity.Metadata.Name;
        var replicaCount = entity.Spec.Replicas.Count;

        try
        {
            await ApplyAgInfrastructureAsync(entity, isStandard, ct);
        }
        catch (MachineKeySecretMissingException ex)
        {
            // Explicit reference broken → visible condition + retry, zero key generated.
            // Condition, not a "Failed" phase — stays Pending and self-heals when the secret appears.
            await eventPublisher.PublishAsync(entity, "MachineKeySecretMissing", ex.Message, "Warning", ct);
            return await MarkNotReady(entity, "MachineKeySecretMissing", ex.Message, ct);
        }

        await eventPublisher.PublishAsync(entity, "AgInfraCreated", $"K8s resources created for AG {name} ({entity.Spec.Edition})", ct: ct);
        return await UpdatePhase(entity, Phases.Initializing, "InfrastructureReady", $"StatefulSet, services created. Waiting for {replicaCount} pods.", ct);
    }

    /// <summary>
    /// Builds and applies every owned AG resource (ConfigMap, machine key, StatefulSet, PDB,
    /// services, network policy). Idempotent. Also invoked from the Running phase so
    /// drift is repaired and image/config changes actually reach the StatefulSet — this is what
    /// makes the AG rolling-update orchestrator operative (it reads sts.Status.UpdateRevision,
    /// which never changed before because Running never re-applied the STS).
    /// </summary>
    private async Task ApplyAgInfrastructureAsync(SqlAvailabilityGroup entity, bool isStandard, CancellationToken ct, V1StatefulSet? existing = null)
    {
        var ns = entity.Metadata.NamespaceProperty;
        var name = entity.Metadata.Name;

        var tmpl = entity.Spec.InstanceTemplate ?? new AgInstanceTemplateSpec();

        // The image must come from an allowed registry, and the security contexts stay within
        // the policy (defence in depth behind admission).
        if ((ImagePolicy.Refusal(tmpl.Image, options.AllowedImageRegistries, "instanceTemplate")
             ?? SecurityContextPolicy.Check(tmpl.PodSecurityContext, tmpl.SecurityContext, "instanceTemplate")) is { } refused)
            throw new InvalidOperationException(refused);

        // 1. The configuration that provides mssql.conf: configurationRef, or the single
        //    SqlConfiguration selecting this AG by labels.
        var (sqlConfig, ambiguity) = await SqlConfigurationResolver.ResolveAsync(
            kubernetesClient, ns, tmpl.ConfigurationRef, entity.Metadata.Labels, ct, resourceCache);
        entity.Status ??= new SqlAvailabilityGroupStatus();
        ConditionOps.Set(entity.Status.Conditions ??= [], "StartupConfigurationResolved", ambiguity is null ? "True" : "False",
            ambiguity is null ? "Resolved" : "Ambiguous",
            ambiguity ?? (sqlConfig is null ? "No SqlConfiguration applies" : $"mssql.conf from SqlConfiguration {sqlConfig.Metadata.Name}"));
        if (ambiguity is not null)
            await eventPublisher.PublishAsync(entity, "StartupConfigurationAmbiguous", ambiguity, "Warning", ct);

        var confContent = mssqlConfBuilder.Build(sqlConfig?.Spec, tmpl.Memory, tmpl.Storage, tmpl.RuntimeClassName, tmpl.Tls);
        var configHash = mssqlConfBuilder.ComputeHash(confContent);

        // 1b. Ensure machine key secret (shared across all AG replicas).
        // MachineKeySecretMissingException propagates to the caller.
        var owner = BuildOwnerRef(entity);
        var machineKey = await machineKeyManager.EnsureMachineKeySecretAsync(
            name, ns, owner,
            entity.Spec.MachineKeySecretRef?.Name, entity.Spec.MachineKeySecretRef?.Key, ct);
        var machineKeySecretName = machineKey.SecretName;
        await TrackMachineKeyAsync(entity, machineKey, ct);

        // Pods mounting a missing TLS Secret would stay in ContainerCreating.
        if (await TlsSecret.MissingAsync(kubernetesClient, tmpl.Tls, ns, ct) is { } tlsMissing)
            throw new InvalidOperationException(tlsMissing);

        // 2. Create StatefulSet. The CRD requires spec.acceptEula to be true; an AG created before that
        // rule may lack it. Its StatefulSet is left as it is: the replicas run on, health checks and
        // failovers go on, and NeedsAttention asks for the field.
        var conditions = entity.Status!.Conditions ??= [];
        if (!entity.Spec.AcceptEula)
        {
            if (conditions.FirstOrDefault(c => c.Type == EulaNotAcceptedCondition) is not { Status: "True" })
                await eventPublisher.PublishAsync(entity, EulaNotAcceptedCondition, SqlInstanceController.EulaNotAcceptedMessage, "Warning", ct);
            ConditionOps.Set(conditions, EulaNotAcceptedCondition, "True", EulaNotAcceptedCondition, SqlInstanceController.EulaNotAcceptedMessage);
        }
        else
        {
            conditions.RemoveAll(c => c.Type == EulaNotAcceptedCondition);
            var sts = statefulSetBuilder.BuildForAg(entity, configHash, machineKeySecretName);
            // Override to OnDelete for AG-aware rolling updates
            sts.Spec.UpdateStrategy = new V1StatefulSetUpdateStrategy { Type = "OnDelete" };
            ChildOwnershipGuard.StampOwner(sts, entity);
            await OwnedChildren.GuardExistingDataVolumesAsync(kubernetesClient, eventPublisher, logger, entity, sts, entity.Spec.Replicas.Count, ct,
                cache: resourceCache);
            // Read once for the guards below. A StatefulSet of that name may belong to a SqlInstance:
            // nothing is written into it.
            existing ??= await kubernetesClient.GetAsync<V1StatefulSet>(name, ns, ct);
            ChildOwnershipGuard.EnsureOwnedBy(existing, entity, $"StatefulSet {ns}/{name}");
            await GuardReplicaCountAsync(entity, existing, ct);

            // mssql.conf only after the StatefulSet was accepted. Written first, a ConfigMap
            // pointing masterdatafile/errorlogfile at a volume the refused StatefulSet never mounted
            // was read at the next restart (crash, or a blank master on a writable root).
            if (await ApplyStatefulSetAsync(sts, existing, entity, ct))
                await OwnedChildren.ApplyMssqlConfAsync(kubernetesClient, entity, OperatorLabels.Ag, confContent, ct, resourceCache);
        }

        // 2b. PodDisruptionBudget: never let a drain evict more than one AG replica at a time.
        // a replica that is not ready never holds a drain (AlwaysAllow), and the budget is the one the
        // eviction verdicts ask for (wider while the webhook lets a ready replica go).
        var pdbBudget = evictionVerdicts?.PdbBudget(entity) ?? Services.Maintenance.EvictionVerdictPublisher.PdbMaxUnavailable;
        await OwnedChildren.ApplyPodDisruptionBudgetAsync(kubernetesClient, logger, entity, BuildAgLabels(name), pdbBudget, ct,
            unhealthyPodEvictionPolicy: "AlwaysAllow");
        evictionVerdicts?.PdbApplied(entity, pdbBudget);

        // 2c. Warn if the storage class would delete AG data on PVC removal
        await CheckStorageReclaimPolicyAsync(entity, ct);

        // 3. Create Headless Service
        var labels = BuildAgLabels(name);
        var headless = serviceBuilder.BuildHeadless($"{name}-headless", ns, labels, 1433, owner);
        await ApplyServiceAsync(headless, ct);

        // 3. Create R/W Listener Service (selector requires the confirmed writer, closing the
        // split-brain window where two pods transiently carry ag-role=primary).
        if (entity.Spec.Listener != null)
        {
            // By pod name at level 2 in Enforce, by labels below.
            var rwLabels = Services.Control.ListenerRouting.Selector(entity, labels, electionShell?.Mode(entity));
            var listenerSvc = serviceBuilder.Build(
                $"{name}-listener", ns, rwLabels,
                entity.Spec.Listener.Service ?? new ServiceSpec { Port = entity.Spec.Listener.Port },
                owner);
            await ApplyServiceAsync(listenerSvc, ct);
        }

        // 4. Create RO Listener Service (Enterprise only). Selector requires a readable,
        // read-intent-ready secondary so traffic never lands on a non-readable/seeding replica
        // or the primary when none is and the listener falls back to it: the labelling
        // pass sets read-only-target accordingly.
        if (!isStandard && entity.Spec.ReadOnlyListener != null)
        {
            var roLabels = new Dictionary<string, string>(labels)
            {
                [AgPodManager.ReadOnlyTargetLabel] = "true",
            };
            var roSvc = serviceBuilder.Build(
                $"{name}-ro", ns, roLabels,
                entity.Spec.ReadOnlyListener.Service ?? new ServiceSpec { Port = entity.Spec.ReadOnlyListener.Port },
                owner);
            await ApplyServiceAsync(roSvc, ct);
        }

        // 5. CiliumNetworkPolicy
        if (entity.Spec.NetworkPolicy?.Enabled == true)
        {
            var endpointPort = entity.Spec.Endpoint?.Port ?? 5022;
            var netpol = networkPolicyBuilder.BuildForAg(name, ns, labels, 1433, endpointPort, owner,
                entity.Spec.NetworkPolicy, Environment.GetEnvironmentVariable("POD_NAMESPACE") ?? ns, options.OperatorPodLabels());
            try
            {
                // Server-side apply — no GET+PUT that wrote back what others had set.
                await kubernetesClient.EnsureAppliedAsync(netpol, ct);

                // The condition was set to False on a failure and never raised back.
                entity.Status ??= new SqlAvailabilityGroupStatus();
                ConditionOps.Set(entity.Status.Conditions ??= [], "NetworkPolicyApplied", "True",
                    "Applied", $"CiliumNetworkPolicy {netpol.Metadata.Name} applied");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Fail-visible — never let the user believe the AG is isolated.
                logger.LogWarning(ex, "Failed to apply CiliumNetworkPolicy for AG {Name}", name);
                entity.Status ??= new SqlAvailabilityGroupStatus();
                ConditionOps.Set(entity.Status.Conditions ??= [], "NetworkPolicyApplied", "False",
                    "ApplyFailed", "The CiliumNetworkPolicy could not be applied (see events)");
                await eventPublisher.PublishAsync(entity, "NetworkPolicyApplyFailed", ex.Message, "Warning", ct);
            }
        }

    }


    // ── Phase: Initializing → Running ─────────────────────

    private async Task<SqlAvailabilityGroup> ReconcileInitializingAsync(SqlAvailabilityGroup entity, string saPassword, bool isStandard, CancellationToken ct)
    {
        var ns = entity.Metadata.NamespaceProperty;
        var name = entity.Metadata.Name;
        var replicaCount = entity.Spec.Replicas.Count;
        var headlessService = $"{name}-headless";
        var endpointSpec = entity.Spec.Endpoint ?? new AgEndpointSpec();

        // 1. Wait for all pods to be ready
        for (var i = 0; i < replicaCount; i++)
        {
            var podName = $"{name}-{i}";
            if (!await agPodManager.IsPodReadyAsync(podName, ns, ct))
            {
                // Surface an unsatisfiable DoNotSchedule topology spread (e.g. more
                // replicas than zones) instead of a silent WaitingForPods loop.
                var pod = await kubernetesClient.GetAsync<V1Pod>(podName, ns, ct);
                if (SchedulingDiagnostics.UnschedulableReason(pod) is { } unschedulable)
                {
                    await eventPublisher.PublishAsync(entity, "SchedulingBlocked",
                        $"Pod {podName} cannot be scheduled: {unschedulable}", "Warning", ct);
                    return await UpdatePhase(entity, Phases.Initializing, "SchedulingBlocked",
                        $"Pod {podName} unschedulable: {unschedulable}", ct);
                }
                logger.LogInformation("Pod {Pod} not ready yet, will retry in 15s", podName);
                return await UpdatePhase(entity, Phases.Initializing, "WaitingForPods",
                    $"Pod {podName} not ready, waiting...", ct);
            }
        }

        // A pod is Ready on its own probes, which run inside it: the operator may still not reach it
        // (a network policy in a default-deny cluster). The pass then failed further down and the
        // status kept saying WaitingForPods. The condition names the pod, the event the error.
        for (var i = 0; i < replicaCount; i++)
        {
            var podName = $"{name}-{i}";
            try
            {
                await using var probe = await connectionFactory.CreateProbeConnectionAsync(
                    SqlEndpoints.PodFqdn(name, i, headlessService, ns), SqlEndpoints.ContainerPort, saPassword, "master", ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                await eventPublisher.PublishAsync(entity, "ReplicaUnreachable",
                    $"Pod {podName} is Ready but the operator cannot connect to it: {ex.Message}", "Warning", ct);
                return await UpdatePhase(entity, Phases.Initializing, "ReplicaUnreachable",
                    $"Pod {podName} is Ready but the operator cannot connect to it (see events); check the network policies between the operator and the SQL pods", ct);
            }
        }

        // Resolve secrets. When a master-key password Secret is explicitly referenced,
        // failing to read it must NOT silently fall back to the SA password — the DMK would be
        // created with the wrong password and the mismatch only surfaces much later.
        string masterKeyPassword;
        if (entity.Spec.MasterKeyPasswordSecretRef is { } mkRef)
        {
            masterKeyPassword = await ResolveSecretAsync(mkRef, ns, ct)
                ?? throw new InvalidOperationException(
                    $"masterKeyPasswordSecretRef '{mkRef.Name}' (key '{mkRef.Key}') not found in namespace '{ns}'; refusing to fall back to the SA password.");
        }
        else
        {
            masterKeyPassword = saPassword; // documented default when no reference is configured
        }

        // 1b. Backup SMK on each replica
        var replicas = Enumerable.Range(0, replicaCount).Select(i => $"{name}-{i}").ToList();
        await VisitReplicasAsync(entity, saPassword, replicas, ReplicaChecks.ServiceMasterKey, pods: null, headlessService, ns, ct);

        // 2. PerReplica certificate model: each replica creates its own cert, then cross-import public keys
        var certPublicKeys = new Dictionary<string, byte[]>(); // podName -> public cert bytes
        var hadrSpec = entity.Spec.HadrCertificate;

        for (var i = 0; i < replicaCount; i++)
        {
            var podName = $"{name}-{i}";
            var podFqdn = $"{podName}.{headlessService}.{ns}.svc.cluster.local";
            var certName = $"{CertNamePrefix}{podName}";

            await using var conn = await connectionFactory.CreateConnectionAsync(podFqdn, 1433, saPassword, "master", ct);

            // Master Key
            if (!await agManager.MasterKeyExistsAsync(conn, ct))
                await agManager.CreateMasterKeyAsync(conn, masterKeyPassword, ct);

            // Create per-replica certificate
            if (!await agManager.CertificateExistsAsync(conn, certName, ct))
            {
                var subject = hadrSpec?.Generate?.Subject ?? $"HADR Certificate for {podName}";
                await agManager.CreateHadrCertificateAsync(conn, certName, subject, hadrSpec?.Generate?.ExpiryDate, ct);
                logger.LogInformation("Created per-replica certificate {Cert} on {Pod}", certName, podName);
            }

            // Export public key bytes
            var publicCert = await agManager.ExportHadrPublicCertificateAsync(conn, certName, ct);
            certPublicKeys[podName] = publicCert;

            // Create endpoint using this replica's certificate
            if (!await agManager.EndpointExistsAsync(conn, endpointSpec.Name, ct))
            {
                await agManager.CreateEndpointAsync(conn, endpointSpec.Name, endpointSpec.Port, certName, endpointSpec.EncryptionAlgorithm, ct);
                logger.LogInformation("Created HADR endpoint on {Pod}", podName);
            }
        }

        // 3. Cross-import public certificates and create logins for endpoint connect
        for (var i = 0; i < replicaCount; i++)
        {
            var localPod = $"{name}-{i}";
            var localFqdn = $"{localPod}.{headlessService}.{ns}.svc.cluster.local";

            await using var conn = await connectionFactory.CreateConnectionAsync(localFqdn, 1433, saPassword, "master", ct);

            for (var j = 0; j < replicaCount; j++)
            {
                if (i == j) continue; // Skip self

                var remotePod = $"{name}-{j}";
                var remoteCertName = $"{CertNamePrefix}{remotePod}";
                var loginName = $"{LoginPrefix}{remotePod}_login";

                // Import remote replica's public certificate
                if (!await agManager.CertificateExistsAsync(conn, remoteCertName, ct))
                {
                    await agManager.ImportTrustedReplicaCertificateAsync(conn, remoteCertName, certPublicKeys[remotePod], ct);
                    logger.LogInformation("Imported public cert {Cert} on {Local} (from {Remote})",
                        remoteCertName, localPod, remotePod);
                }

                // Create login from certificate and grant endpoint connect. The GRANT is
                // idempotent and runs on every pass — gated on the login's absence, a GRANT that
                // failed after the CREATE LOGIN was never retried and the replica never connected.
                if (!await agManager.LoginExistsAsync(conn, loginName, ct))
                {
                    await agManager.CreateEndpointLoginFromCertificateAsync(conn, loginName, remoteCertName, ct);
                    logger.LogInformation("Created login {Login} on {Pod}", loginName, localPod);
                }
                await agManager.GrantEndpointConnectAsync(conn, endpointSpec.Name, loginName, ct);
            }
        }

        // 3b. An AG that already exists on these volumes (the resource re-created by a GitOps tool,
        // restored from a backup, its status lost) is adopted, not initialized. The steps below take
        // ordinal 0 for the primary; after any failover it is not, and the settings they apply there
        // failed on a secondary on every pass: the AG stayed Initializing — no health check, no
        // failover, no writer label — until the primary came back to ordinal 0.
        if (await ExistingAgPrimaryAsync(entity, saPassword, headlessService, ct) is { } existing)
            return await AdoptExistingAgAsync(entity, existing.Primary, existing.Members, ct);

        // 4. Create Availability Group on primary
        var primaryFqdn = $"{name}-0.{headlessService}.{ns}.svc.cluster.local";
        await using (var primaryConn = await connectionFactory.CreateConnectionAsync(primaryFqdn, 1433, saPassword, "master", ct))
        {
            if (!await agManager.AvailabilityGroupExistsAsync(primaryConn, name, ct))
            {
                var topology = BuildTopology(entity, headlessService, ns, endpointSpec.Port, isStandard);
                await agManager.CreateAvailabilityGroupAsync(primaryConn, topology, ct);
                logger.LogInformation("Created Availability Group {Ag} with CLUSTER_TYPE=NONE", name);
                await eventPublisher.PublishAsync(entity, "AgCreated", $"Availability Group {name} created ({entity.Spec.Edition})", ct: ct);
            }
        }

        // 5. Join secondaries
        for (var i = 1; i < replicaCount; i++)
        {
            var secondaryFqdn = $"{name}-{i}.{headlessService}.{ns}.svc.cluster.local";
            await using var secondaryConn = await connectionFactory.CreateConnectionAsync(secondaryFqdn, 1433, saPassword, "master", ct);

            if (await agManager.GetLocalReplicaRoleAsync(secondaryConn, name, ct) == null)
            {
                await agManager.JoinAvailabilityGroupAsync(secondaryConn, name, ct);
                logger.LogInformation("Secondary {Pod} joined AG {Ag}", $"{name}-{i}", name);
                await eventPublisher.PublishAsync(entity, "ReplicaJoined", $"Replica {name}-{i} joined AG", ct: ct);
            }

            // Idempotent, always applied — gated on the JOIN, a failed GRANT left automatic
            // seeding broken on this replica for good.
            await agManager.GrantCreateAnyDatabaseAsync(secondaryConn, name, ct);
        }

        // 6. Configure AG settings
        await using (var primaryConn = await connectionFactory.CreateConnectionAsync(primaryFqdn, 1433, saPassword, "master", ct))
        {
            // A basic availability group refuses the setting ("not supported by this edition"); it
            // stays at 0, the only value the engine knows there.
            if (!isStandard)
                await agManager.SetRequiredSyncSecondariesAsync(primaryConn, name,
                    entity.Spec.Replicas.RequiredSynchronizedSecondariesToCommit, ct);

            if (!isStandard)
            {
                if (entity.Spec.BackupPreference != null)
                    await agManager.SetBackupPreferenceAsync(primaryConn, name, entity.Spec.BackupPreference, ct);

                if (entity.Spec.ReadOnlyRouting?.Enabled == true)
                {
                    var secondaryNames = Enumerable.Range(1, replicaCount - 1).Select(i => $"{name}-{i}").ToList();
                    await agManager.ConfigureReadOnlyRoutingAsync(primaryConn, name, $"{name}-0", secondaryNames,
                        headlessService, ns, ct);
                }
            }
        }

        // 7. Label pods with roles
        await agPodManager.SetPodRoleLabelAsync($"{name}-0", ns, name, "primary", ct);
        for (var i = 1; i < replicaCount; i++)
            await agPodManager.SetPodRoleLabelAsync($"{name}-{i}", ns, name, "secondary", ct);

        await eventPublisher.PublishAsync(entity, "AgInitialized", $"AG {name} fully initialized with {replicaCount} replicas (PerReplica cert model)", ct: ct);

        // Apply memory alignment on all replicas if memory spec is defined
        await VisitReplicasAsync(entity, saPassword, replicas, ReplicaChecks.Memory, pods: null, headlessService, ns, ct);

        // Update status
        entity.Status ??= new SqlAvailabilityGroupStatus();
        entity.Status.Edition = entity.Spec.Edition;
        entity.Status.ClusterType = "None";
        entity.Status.PrimaryReplica = $"{name}-0";
        entity.Status.PrimaryEndpoint = entity.Spec.Listener != null
            ? $"{name}-listener.{ns}.svc.cluster.local:{entity.Spec.Listener.Port}"
            : null;
        entity.Status.ReadOnlyEndpoint = !isStandard && entity.Spec.ReadOnlyListener != null
            ? $"{name}-ro.{ns}.svc.cluster.local:{entity.Spec.ReadOnlyListener.Port}"
            : null;

        // Build certificate status list
        entity.Status.Certificates = [];
        for (var i = 0; i < replicaCount; i++)
        {
            var podName = $"{name}-{i}";
            var trustedBy = Enumerable.Range(0, replicaCount).Where(j => j != i).Select(j => $"{name}-{j}").ToList();
            entity.Status.Certificates.Add(new AgCertificateStatus
            {
                ReplicaName = podName,
                Name = $"{CertNamePrefix}{podName}",
                TrustedByReplicas = trustedBy
            });
        }

        // The default profile is fixed while the AG is new. Fixed in the Running passes only,
        // every AG looked like one created before the profiles, and took Legacy whatever its topology.
        await TrackDurabilityAsync(entity, ct);

        return await UpdatePhase(entity, Phases.Running, "AgHealthy", $"AG running with {replicaCount} replicas", ct);
    }

    /// <summary>
    /// The AG as it already exists on the replicas, when ordinal 0 is not its primary: the replicas
    /// that know it, and the one answering PRIMARY (null when none or several do). Null when the AG
    /// exists nowhere, or when ordinal 0 is its primary — the initialization then completes as it
    /// is (an initialization interrupted after the creation of the AG).
    /// </summary>
    private async Task<(string? Primary, List<string> Members)?> ExistingAgPrimaryAsync(SqlAvailabilityGroup entity, string saPassword,
        string headlessService, CancellationToken ct)
    {
        var name = entity.Metadata.Name;
        var ns = entity.Metadata.NamespaceProperty;
        var members = new List<string>();
        var primaries = new List<string>();
        for (var i = 0; i < entity.Spec.Replicas.Count; i++)
        {
            var pod = $"{name}-{i}";
            await using var conn = await connectionFactory.CreateProbeConnectionAsync(
                $"{pod}.{headlessService}.{ns}.svc.cluster.local", SqlEndpoints.ContainerPort, saPassword, "master", ct);
            if (!await agManager.AvailabilityGroupExistsAsync(conn, name, ct))
                continue;
            members.Add(pod);
            if (string.Equals(await agManager.GetLocalReplicaRoleAsync(conn, name, ct), "PRIMARY", StringComparison.OrdinalIgnoreCase))
                primaries.Add(pod);
        }
        if (members.Count == 0 || (primaries.Count == 1 && primaries[0] == $"{name}-0"))
            return null;
        return (primaries.Count == 1 ? primaries[0] : null, members);
    }

    /// <summary>Takes over an AG that already exists: nothing is created nor set here, the Running
    /// passes converge it (labels, REQUIRED_SYNC, routing, backup preference, missing replicas) from
    /// the primary they observe, and the failover rules apply when none answers.</summary>
    private async Task<SqlAvailabilityGroup> AdoptExistingAgAsync(SqlAvailabilityGroup entity, string? primary, List<string> members,
        CancellationToken ct)
    {
        var name = entity.Metadata.Name;
        var ns = entity.Metadata.NamespaceProperty;
        entity.Status ??= new SqlAvailabilityGroupStatus();
        entity.Status.Edition = entity.Spec.Edition;
        entity.Status.ClusterType = "None";
        entity.Status.PrimaryReplica = primary;
        entity.Status.PrimaryEndpoint = entity.Spec.Listener != null
            ? $"{name}-listener.{ns}.svc.cluster.local:{entity.Spec.Listener.Port}"
            : null;
        entity.Status.ReadOnlyEndpoint = !entity.Spec.Edition.Equals("Standard", StringComparison.OrdinalIgnoreCase) && entity.Spec.ReadOnlyListener != null
            ? $"{name}-ro.{ns}.svc.cluster.local:{entity.Spec.ReadOnlyListener.Port}"
            : null;
        // Not a new AG: its durability profile comes from its control record, or is Legacy.
        entity.Status.Phase = Phases.Running;
        await TrackDurabilityAsync(entity, ct);
        await eventPublisher.PublishAsync(entity, "AgAdopted",
            $"Availability group {name} already exists on {string.Join(", ", members)} " +
            $"({(primary is null ? "no single replica answers as primary" : $"primary {primary}")}): it is adopted as it is, nothing is created.",
            "Warning", ct);
        return await UpdatePhase(entity, Phases.Running, "AgAdopted",
            $"Existing availability group adopted ({(primary is null ? "no primary yet" : $"primary {primary}")})", ct);
    }

    // ── Phase: Running / Degraded ─────────────────────────

    /// <summary>
    /// When the owned infrastructure of each AG is converged next, and for which generation it was last.
    /// The fast loop (health, failover, labels) runs every few seconds; re-applying the ConfigMap,
    /// StatefulSet, Services, PDB and network policy and re-reading PVCs and StorageClasses on every
    /// one of those passes made the cadence collapse past a few dozen AGs. In memory: after a
    /// restart, the first pass converges everything once.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Convergence> InfrastructureConverged = new();

    /// <param name="Generation">The generation of the spec that was converged, or tried.</param>
    /// <param name="NextAt">When it is due again.</param>
    /// <param name="Failures">The failures in a row.</param>
    /// <param name="Error">What the last try failed on; reported until a later one succeeds.</param>
    /// <param name="Foreign">The last try found a child of another resource: the next pass checks that first.</param>
    private sealed record Convergence(long Generation, DateTimeOffset NextAt, int Failures = 0, (string Reason, string Message)? Error = null,
        bool Foreign = false);

    private static readonly TimeSpan InfrastructureInterval = TimeSpan.FromSeconds(60);

    /// <summary>What a convergence may take from the pass. An admission webhook that no longer answers
    /// costs 10 s per write; what was applied before the limit is not applied again the next time.</summary>
    private static readonly TimeSpan InfrastructureBudget = TimeSpan.FromSeconds(20);

    /// <summary>The same while the AG has no primary: the next health check decides the failover.</summary>
    private static readonly TimeSpan InfrastructureBudgetInAnIncident = TimeSpan.FromSeconds(3);

    /// <summary>How long an AG without a primary puts its upkeep off; past that, it waits for a human.</summary>
    private static readonly TimeSpan IncidentLastsAtMost = TimeSpan.FromMinutes(2);

    private static string MemoryKey(SqlAvailabilityGroup entity) => entity.Metadata.Uid ?? $"{entity.Metadata.NamespaceProperty}/{entity.Metadata.Name}";

    private bool IsLosingItsPrimary(SqlAvailabilityGroupStatus status)
        => status.Fencing is not null || status.FailoverIntent is not null
           || ((status.PrimaryUnreachableSince ?? status.PrimaryUnreachableFromOperatorSince) is { } since
               && timeProvider.GetUtcNow().UtcDateTime - since < IncidentLastsAtMost);

    /// <summary>
    /// The StatefulSet of the AG, read before anything touches its pods: the pods of a StatefulSet of
    /// another resource carry this AG's names, and labelling or fencing them would hit someone else's
    /// instance (<see cref="ForeignChildException"/> then ends the reconcile). An API error does not
    /// stop the health check: <c>Missing</c> is true only when the API server says it does not exist.
    /// </summary>
    private async Task<(V1StatefulSet? StatefulSet, bool Missing)> ReadOwnStatefulSetAsync(SqlAvailabilityGroup entity, CancellationToken ct)
    {
        var name = entity.Metadata.Name;
        var ns = entity.Metadata.NamespaceProperty;
        try
        {
            var statefulSet = await kubernetesClient.GetAsync<V1StatefulSet>(name, ns, ct);
            ChildOwnershipGuard.EnsureOwnedBy(statefulSet, entity, $"StatefulSet {ns}/{name}");
            return (statefulSet, statefulSet is null);
        }
        catch (Exception ex) when (ex is not ForeignChildException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "AG {Name}: its StatefulSet could not be read; the health check goes on", name);
            return (null, false);
        }
    }

    private async Task<SqlAvailabilityGroup> ReconcileRunningAsync(SqlAvailabilityGroup entity, string saPassword, bool isStandard, CancellationToken ct)
    {
        var name = entity.Metadata.Name;
        var ns = entity.Metadata.NamespaceProperty;
        var headlessService = $"{name}-headless";
        entity.Status ??= new SqlAvailabilityGroupStatus();

        var (statefulSet, statefulSetMissing) = await ReadOwnStatefulSetAsync(entity, ct);
        // The other children that belong to someone else stop the reconcile too, until they no longer do.
        if (InfrastructureConverged.TryGetValue(MemoryKey(entity), out var last) && last.Foreign)
            await ConvergeInfrastructureAsync(entity, isStandard, statefulSet, losingItsPrimary: false, ct);

        // A profile the spec does not set lives in the control record. Read before any floor
        // is applied: after a restart, the floors and the rolling update fell back to Legacy until the
        // slow pass below read it.
        if (entity.Spec.Replicas.Durability is null && !Services.Control.DurabilityProfile.IsKnown(entity))
            await TrackDurabilityAsync(entity, ct);

        // Converge the sa login of every replica before the health check, which logs in with
        // the Secret's password.
        // None of the steps before the health check may stop it: an error there (a Secret that
        // cannot be written during a rotation, an API refusal) used to fail the whole pass, and with
        // it the health check and the failover, then back the AG off for up to two minutes.
        var replicaPods = Enumerable.Range(0, entity.Spec.Replicas.Count).Select(i => $"{name}-{i}").ToList();
        try
        {
            var sa = await saPasswordConverger.ConvergeAsync(entity, replicaPods, saPassword, ct);
            ConditionOps.Set(entity.Status.Conditions ??= [], "SaPasswordConverged",
                sa == SaConvergence.Converged ? "True" : "False",
                sa.ToString(),
                sa switch
                {
                    SaConvergence.Converged => "Every replica accepts the sa password of the referenced Secret",
                    SaConvergence.Pending => "The sa password is being converged on the replicas",
                    _ => "A replica refuses the sa password of the referenced Secret and the last applied one (see events)",
                });
        }
        catch (Exception ex) when (ex is not ForeignChildException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "AG {Name}: the sa password could not be converged; the health check goes on", name);
            ConditionOps.Set(entity.Status.Conditions ??= [], "SaPasswordConverged", "False", "ConvergenceError",
                "The sa password could not be converged this pass (see the operator logs)");
        }

        // Health check (timed for the ag_health_check_duration_seconds histogram). The previous primary,
        // watched for a comeback after a failover, is looked at in the meantime; when it had to be taken
        // offline, the health is read again: nothing is decided on the role it had.
        var containment = ContainResurrectedPrimaryAsync(entity, saPassword, ct);
        var healthSw = System.Diagnostics.Stopwatch.StartNew();
        var health = await agHealthChecker.CheckHealthAsync(entity, saPassword, ct);
        metrics.RecordAgHealthCheckDuration(ns, name, healthSw.Elapsed.TotalSeconds);
        if (await containment)
            health = await agHealthChecker.CheckHealthAsync(entity, saPassword, ct);
        // A single replica answering PRIMARY is not taken for the primary when it is the one the last
        // failover moved away from (see ScreenResurrectedPrimaryAsync).
        string? untrustedPrimary;
        (health, untrustedPrimary) = await ScreenResurrectedPrimaryAsync(entity, health, saPassword, ct);
        // The freshness of the health check, and the operations in progress, as metrics.
        metrics.AgHealthChecked(ns, name, entity.Spec.Replicas.Count);
        // The read goes to the state store.
        var transitions = stateStore?.Update(ns, name, Services.Health.AgStateStore.FromHealth(name, health, timeProvider.GetUtcNow()), health) ?? [];
        // Every reconcile (a CR change, a pod event routed here) signals the AG's actor.
        supervisor?.Signal(entity, "reconcile");
        // The endpoints this read reached, and those it could not.
        if (endpointHealth is not null)
            for (var i = 0; i < entity.Spec.Replicas.Count; i++)
            {
                var replica = $"{name}-{i}";
                var host = $"{replica}.{headlessService}.{ns}.svc.cluster.local";
                if (!health.ReachableReplicas.Contains(replica))
                    endpointHealth.MarkDown(host, "unreachable at the last health read");
                // Back: the connections pooled before it left, and the failures the pools remember, go.
                else if (endpointHealth.MarkUp(host))
                    connectionFactory.ClearPools(host);
            }
        metrics.SetOperationsInProgress(ns, name, OperationsInProgress(entity.Status));

        // Failover orchestration: handle manual failover annotations and, when no primary is
        // reachable, automatically promote a secondary.
        var failover = untrustedPrimary is null
            ? await failoverOrchestrator.ReconcileFailoverAsync(entity, saPassword, health, ct)
            : FailoverOutcome.AwaitingManualIntervention;
        // What changed wakes the AGDs at once — after the failover, which does not wait for it.
        await GuardedAsync(entity, "DatabaseWakeup", () => PublishTransitionsAsync(entity, transitions, ct), ct);
        // At safety level 2 (Shadow or Enforce), the quorum watchdogs and the election core.
        if (electionShell is not null)
        {
            await electionShell.RunAsync(entity, health, saPassword, $"{name}-headless", failover.ToString(), timeProvider.GetUtcNow(), ct);
            // In Enforce the listener follows the primary by name — rewritten only when it changes.
            if (entity.Spec.Listener is not null && electionShell.Mode(entity) == Core.Safety.SafetyMode.Enforce
                && health.PrimaryReplica is { } routedPrimary
                && await Services.Control.ListenerRouting.RouteAsync(kubernetesClient, entity, routedPrimary, ct))
                await eventPublisher.PublishAsync(entity, "ListenerRouted", $"The listener now routes to {routedPrimary} by its pod name.", ct: ct);
        }
        UpdateNeedsAttention(entity, failover);
        // The verdicts on the evictions of the replicas, from this fresh health pass;
        // the PDB follows at once, without waiting for the next infrastructure pass.
        if (evictionVerdicts is not null)
        {
            await evictionVerdicts.PublishAsync(entity, health, DisruptiveOperation(entity.Status, failover), ct);
            if (evictionVerdicts.TakePdbChange(entity, out var pdbBudget))
            {
                await OwnedChildren.ApplyPodDisruptionBudgetAsync(kubernetesClient, logger, entity, BuildAgLabels(name), pdbBudget, ct,
                    unhealthyPodEvictionPolicy: "AlwaysAllow");
                await eventPublisher.PublishAsync(entity, "PodDisruptionBudgetChanged", pdbBudget > Services.Maintenance.EvictionVerdictPublisher.PdbMaxUnavailable
                    ? $"maxUnavailable {pdbBudget}: the eviction webhook lets a replica go that the PodDisruptionBudget would retain."
                    : "maxUnavailable back to 1: no eviction is waiting any more.", ct: ct);
            }
        }
        if (failover is FailoverOutcome.PlannedFailover or FailoverOutcome.ForcedFailover)
        {
            // Topology just changed; the orchestrator updated Status.PrimaryReplica/LastFailover.
            // Persist and re-observe on the next (short) cycle once the new primary settles.
            // The next pass comes within a second (see WatchedResurrection).
            return await UpdatePhase(entity, Phases.FailingOver, "FailoverExecuted",
                $"Failover to {entity.Status?.PrimaryReplica} executed; awaiting confirmation", ct, DetectedPrimaryCount(health));
        }

        if (failover is FailoverOutcome.FencingInProgress)
        {
            // The fencing state is persisted; the next pass advances it.
            return await UpdatePhase(entity, Phases.FailingOver, "FencingInProgress",
                $"Fencing the previous primary {entity.Status!.Fencing?.Pod} before promoting {entity.Status.Fencing?.Target}", ct,
                DetectedPrimaryCount(health));
        }

        // AG-aware rolling update: runs only when no failover happened this cycle. It
        // advances by at most one pod, gated on AG health, and persists progress in status.
        // Subsequent steps (labels, routing, REQUIRED_SYNC) still run so the AG stays consistent.
        // An error there (an API refusal, an action withheld) used to skip the labels, REQUIRED_SYNC,
        // the volume growth and the status of the pass.
        // One list of the pods serves the rollout, their labels and the report of their nodes.
        IReadOnlyList<V1Pod>? pods = null;
        await GuardedAsync(entity, "RollingUpdate", async () =>
        {
            pods = await agPodManager.GetAgPodsAsync(name, ns, name, ct);
            await rollingUpdateOrchestrator.ReconcileAsync(entity, health, saPassword, ct, statefulSet, pods);
        }, ct);

        var routing = health.ReplicaStates.ToDictionary(r => r.Name, r => ComputeReadRouting(r, IsPrimary(r)), StringComparer.OrdinalIgnoreCase);

        // Update pod labels: role, sync, and the read-routing labels (readable / read-intent-ready /
        // listener-ready) that drive the listener selectors.
        //
        // When no primary answers, the health report falls back to the view of a
        // SECONDARY, whose DMVs only know their own role — every other replica reads UNKNOWN. Running
        // the loop on that view demoted the real primary's labels (UNKNOWN → "secondary",
        // listener-ready=none) and drained the R/W listener on a single 3s probe miss, bypassing
        // PrimaryUnreachableThreshold entirely. The deliberate drain already exists: the failover
        // orchestrator calls MarkAllResolving when the threshold is genuinely reached.
        if (health.PrimaryReplica != null)
        {
            var primaryServesReads = await ReconcileReadOnlyFallbackAsync(entity, health, isStandard, ct);
            Task LabelAsync(AgReplicaStateInfo replica)
            {
                var isPrimary = IsPrimary(replica);
                var (readable, readIntentReady, listenerReady) = routing[replica.Name];
                return agPodManager.SetReplicaLabelsAsync(replica.Name, ns, name, isPrimary ? "primary" : "secondary",
                    replica.SynchronizationHealth, replica.IsFailoverReady, readable, readIntentReady, listenerReady, ct,
                    readOnlyTarget: isPrimary ? primaryServesReads : readIntentReady,
                    pod: pods?.FirstOrDefault(p => p.Metadata.Name.Equals(replica.Name, StringComparison.OrdinalIgnoreCase)));
            }
            await GuardedAsync(entity, "RoutingLabels", async () =>
            {
                // The writer label is withdrawn everywhere else before the primary gets it. A replica
                // whose role the report cannot determine must not be relabelled from a guess.
                await Task.WhenAll(health.ReplicaStates
                    .Where(r => !IsPrimary(r) && !r.Role.Equals("UNKNOWN", StringComparison.OrdinalIgnoreCase)).Select(LabelAsync));
                await Task.WhenAll(health.ReplicaStates.Where(IsPrimary).Select(LabelAsync));
            }, ct);
        }
        else
        {
            logger.LogWarning("AG {Name}: no primary in this health pass — keeping the current pod labels " +
                              "(the failover orchestrator drains the writer path once the unreachable threshold is reached)", name);
        }

        // Update status replicas. Convergence state only — replication lag and
        // freshness are live telemetry, served by agreplicastates (view API) and metrics.
        //
        // status.primaryReplica is the LAST KNOWN primary — the failover orchestrator
        // demotes or fences exactly that replica before promoting. A pass that reached no primary
        // used to clear it: by the time the unreachable threshold was met, the orchestrator no
        // longer knew who the primary was and promoted the target without fencing anyone, while the
        // isolated primary kept the role (two primaries; a partition that clients can still cross
        // makes them both take writes). Only a pass that finds a primary changes it.
        if (health.PrimaryReplica is { } observedPrimary)
            entity.Status.PrimaryReplica = observedPrimary;
        entity.Status.ClusterType = "None";
        entity.Status.Replicas = health.ReplicaStates.Select(r =>
        {
            var isPrimary = IsPrimary(r);
            var (readable, _, listenerReady) = routing[r.Name];
            return new AgReplicaStatus
            {
                Name = r.Name,
                Role = r.Role,
                AvailabilityMode = r.AvailabilityMode is "SYNCHRONOUS_COMMIT" ? "SynchronousCommit"
                    : r.AvailabilityMode is "ASYNCHRONOUS_COMMIT" ? "AsynchronousCommit"
                    : (isPrimary ? "SynchronousCommit" : "Unknown"),
                SynchronizationState = r.SynchronizationHealth,
                ConnectionState = r.ConnectionState,
                IsFailoverReady = r.IsFailoverReady,
                Readable = readable,
                ListenerReady = listenerReady
            };
        }).ToList();

        // Aggregate replication lag per replica from the per-database DMV figures.
        // Lag is telemetry — it feeds the Prometheus gauges below, never the status.
        var lagByReplica = health.DatabaseStates
            .GroupBy(d => d.ReplicaName)
            .ToDictionary(
                g => g.Key,
                g => (LogSend: g.Sum(d => d.LogSendQueueSize), Redo: g.Sum(d => d.RedoQueueSize)));

        // Publish AG/replica gauges. Queue sizes are reported in bytes (KB×1024).
        metrics.SetAgReplicaGauges(ns, name,
            total: health.ReplicaStates.Count,
            synchronized: health.ReplicaStates.Count(r => r.SynchronizationHealth.Equals("HEALTHY", StringComparison.OrdinalIgnoreCase)),
            disconnected: health.ReplicaStates.Count(r => r.ConnectionState.Equals("DISCONNECTED", StringComparison.OrdinalIgnoreCase)),
            resolving: health.ResolvingReplicas.Count(r => !r.Equals(health.PrimaryReplica, StringComparison.OrdinalIgnoreCase)));
        foreach (var (replica, lag) in lagByReplica)
            metrics.SetReplicaLag(ns, name, replica, lag.LogSend * 1024, lag.Redo * 1024);

        // The settings only the primary can change, compared with what it just said of them.
        if (health.PrimaryReplica != null)
        {
            await ConvergePrimarySettingsAsync(entity, health, saPassword, isStandard, headlessService, ns, ct);

            // Converge replicas that lost AG membership (e.g. recreated on a blank PV) by
            // re-joining them where their crypto survived.
            if (health.ReplicasMissingMembership.Count > 0)
                await GuardedAsync(entity, "MissingReplicas", () => ConvergeMissingReplicasAsync(entity, saPassword, health, headlessService, ns, ct), ct);
        }

        // Everything above keeps the writes going; the rest is upkeep. An AG that is losing its primary
        // only keeps its children applied (a headless Service deleted by mistake is what the replicas
        // resolve each other with), within a short budget: the next health check decides the failover.
        var losingItsPrimary = IsLosingItsPrimary(entity.Status);
        var infrastructureDue = InfrastructureIsDue(entity, statefulSetMissing);
        var slowPass = infrastructureDue && !losingItsPrimary;

        // Data and log volumes grow before they fill; one that cannot is a human's call.
        await GuardedAsync(entity, "VolumeGrowth", () => ReconcileVolumesAsync(entity, health, saPassword, alignWithPeers: slowPass, ct), ct);
        if (infrastructureDue)
            await ConvergeInfrastructureAsync(entity, isStandard, statefulSet, losingItsPrimary, ct);
        var infrastructureError = InfrastructureConverged.GetValueOrDefault(MemoryKey(entity))?.Error;
        if (slowPass)
            await RunUpkeepAsync(entity, health, pods, saPassword, headlessService, ns, ct);
        UpdateNeedsAttention(entity, failover);

        // The health report predates the demotion of a resurrected primary in this pass;
        // its split-brain is resolved — no SplitBrainDetected event, no SplitBrainSafe=False.
        var splitBrainResolved = failover is FailoverOutcome.ResurrectedPrimaryDemoted;
        var warnings = splitBrainResolved ? health.Warnings.Where(w => !w.Contains("SPLIT-BRAIN")).ToList() : health.Warnings;

        // Emit warnings
        foreach (var warning in warnings)
        {
            if (warning.Contains("SPLIT-BRAIN"))
                await eventPublisher.PublishAsync(entity, "SplitBrainDetected", warning, "Warning", ct);
            else if (warning.Contains("DISCONNECTED"))
                await eventPublisher.PublishAsync(entity, "ReplicaDisconnected", warning, "Warning", ct);
        }

        // Data movement resume is now handled by SqlAvailabilityGroupDatabaseController

        // Determine phase. An infrastructure failure is reported first: it is the actionable cause.
        var healthy = health.IsHealthy && infrastructureError is null;
        var newPhase = healthy ? "Running" : "Degraded";
        var reason = infrastructureError?.Reason ?? (health.IsHealthy ? "AgHealthy" : "AgDegraded");
        var message = healthy
            ? $"AG running with {health.ReplicaStates.Count} replicas"
            : infrastructureError is { } infra
                ? $"{infra.Message}{(health.IsHealthy ? "" : $"; AG degraded: {string.Join("; ", warnings.Take(3))}")}"
                : $"AG degraded: {string.Join("; ", warnings.Take(3))}";

        entity.Status.ObservedGeneration = entity.Metadata.Generation ?? 0;
        entity.Status.Edition = entity.Spec.Edition;

        if (untrustedPrimary is not null)
        {
            ConditionOps.Set(entity.Status.Conditions ??= [], Services.SqlServer.AgTopology.SplitBrainSafeCondition, "False", "UntrustedPrimary",
                $"{untrustedPrimary} answers as PRIMARY but the last failover moved the AG away from it, and could not be taken offline. {message}");
            return await UpdatePhase(entity, "Degraded", "UntrustedPrimary", message, ct);
        }
        return await UpdatePhase(entity, newPhase, reason, message, ct, splitBrainResolved ? 1 : DetectedPrimaryCount(health));
    }

    /// <summary>The durability profile the floors apply.</summary>
    private static string DurabilityOf(SqlAvailabilityGroup ag)
        => QuorumConverging.ContainsKey(ag.Metadata.Uid ?? ag.Metadata.Name)
            ? Services.Control.DurabilityProfile.Legacy // Not there yet
            : Services.Control.DurabilityProfile.InForce(ag);

    /// <summary>
    /// The profile is fixed in the control record (at level 1, Shadow or Enforce), and a
    /// Legacy profile is said: DurabilityAtRisk.
    /// </summary>
    private async Task TrackDurabilityAsync(SqlAvailabilityGroup entity, CancellationToken ct)
    {
        SqlControlRecord? record = null;
        if (controlRegistry is not null && Core.Safety.SafetyLevel.Mode(1,
                Core.Safety.SafetyLevel.Effective(entity.Metadata.Annotations?.TryGetValue(Core.Safety.SafetyLevel.Annotation, out var l) == true ? l : null,
                    options.SafetyLevelMax), options.SafetyLevelMax) is not null)
        {
            try
            {
                record = await controlRegistry.EnsureAsync(entity, SqlControlRecord.ForAg(entity.Metadata.Name), null, ct);
                var profile = Services.Control.DurabilityProfile.Effective(entity, record);
                // Quorum is fixed once the availability modes have converged.
                if (QuorumConverging.ContainsKey(entity.Metadata.Uid ?? entity.Metadata.Name))
                    profile = Services.Control.DurabilityProfile.Legacy;
                if (record.Spec.Durability?.Profile != profile)
                    await controlRegistry.UpdateAsync(record, spec => spec.Durability = new ControlDurability
                    {
                        Profile = profile,
                        RequiredSyncFloor = Services.Control.DurabilityProfile.Floor(entity, profile),
                        FixedAt = spec.Durability?.FixedAt ?? timeProvider.GetUtcNow().UtcDateTime,
                    }, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "AG {Ag}: could not fix the durability profile in the control record", entity.Metadata.Name);
            }
        }

        var effective = Services.Control.DurabilityProfile.Effective(entity, record);
        Services.Control.DurabilityProfile.Remember(entity, effective);
        var conditions = entity.Status!.Conditions ??= [];
        if (QuorumConverging.ContainsKey(entity.Metadata.Uid ?? entity.Metadata.Name))
            ConditionOps.Set(conditions, Services.Control.DurabilityProfile.AtRiskCondition, "True", "ConvergingToQuorum",
                "Durability Quorum requested: the synchronous replicas of the topology are being made synchronous-commit, one at a " +
                "time. Until they all are and are healthy, the AG keeps the Legacy floor (writes are not blocked).");
        else if (effective == Services.Control.DurabilityProfile.Legacy)
            ConditionOps.Set(conditions, Services.Control.DurabilityProfile.AtRiskCondition, "True", "LegacyDurability",
                "Durability Legacy: REQUIRED_SYNCHRONIZED_SECONDARIES_TO_COMMIT may go down to 0, and an unplanned failover can lose up to " +
                "SESSION_TIMEOUT + T_step + J of acknowledged writes. " +
                (entity.Spec.Edition.Equals("Standard", StringComparison.OrdinalIgnoreCase)
                    ? "Standard offers no other profile: a basic availability group does not support the setting."
                    : "Set spec.replicas.durability: Quorum to lose none: writes then block while no synchronous secondary is " +
                      "synchronized, so with a single one (synchronousCount: 2) whenever it is down."));
        else if (conditions.FirstOrDefault(c => c.Type == Services.Control.DurabilityProfile.AtRiskCondition) is { Status: "True" })
            ConditionOps.Set(conditions, Services.Control.DurabilityProfile.AtRiskCondition, "False", "QuorumDurability",
                "Durability Quorum: no acknowledged commit is lost by an automatic failover.");
    }

    /// <summary>
    /// The transitions of the state read that concern the databases — a new primary, a
    /// database suspended, resumed or changing synchronization — enqueue the AGDs of the AG now,
    /// instead of at their next 15 to 30 s pass. The others are only logged (Shadow).
    /// </summary>
    private async Task PublishTransitionsAsync(SqlAvailabilityGroup entity, IReadOnlyList<Core.State.Transition> transitions, CancellationToken ct)
    {
        if (transitions.Count == 0)
            return;
        logger.LogDebug("AG {Ag} transitions: {Transitions}", entity.Metadata.Name,
            string.Join("; ", transitions.Select(t => $"{t.Kind} {t.Subject} {t.From}→{t.To}")));
        await Services.Health.AgdWakeup.WakeAsync(kubernetesClient, runtimes, entity.Metadata.NamespaceProperty, entity.Metadata.Name,
            transitions, ct, resourceCache);
    }

    /// <summary>The operations in progress on the AG, with when they started.</summary>
    internal static Dictionary<string, DateTimeOffset> OperationsInProgress(SqlAvailabilityGroupStatus? status)
    {
        var operations = new Dictionary<string, DateTimeOffset>();
        if (status?.FailoverIntent?.Timestamp is { } failover)
            operations["failover"] = DateTime.SpecifyKind(failover, DateTimeKind.Utc);
        if (status?.Fencing is { } fencing)
            operations["fencing"] = DateTime.SpecifyKind(fencing.StartedAt ?? DateTime.UtcNow, DateTimeKind.Utc);
        if (status?.RollingUpdate is { Phase: not (RollingUpdatePhases.Idle or RollingUpdatePhases.Failed) } rollout)
            operations["rollingUpdate"] = DateTime.SpecifyKind(rollout.StartedAt ?? DateTime.UtcNow, DateTimeKind.Utc);
        return operations;
    }

    /// <summary>A verdict lives 30 s; the pass that refreshes it comes every 5 s while an
    /// eviction waits.</summary>
    private const int EvictionVerdictPassSeconds = 5;

    /// <summary>The disruptive operation an eviction of a secondary waits for, if any.</summary>
    internal static string? DisruptiveOperation(SqlAvailabilityGroupStatus? status, FailoverOutcome failover)
    {
        if (failover is FailoverOutcome.PlannedFailover or FailoverOutcome.ForcedFailover or FailoverOutcome.FencingInProgress)
            return "a failover";
        var operations = OperationsInProgress(status);
        return operations.ContainsKey("failover") || operations.ContainsKey("fencing") ? "a failover"
            : operations.ContainsKey("rollingUpdate") ? "a rolling update"
            : null;
    }

    /// <summary>Replicas answering as PRIMARY in this health pass.</summary>
    private static int DetectedPrimaryCount(Services.Health.AgHealthReport health)
        => health.DetectedPrimaries?.Count ?? (health.PrimaryReplica is null ? 0 : 1);

    /// <summary>Whether the owned infrastructure is converged in this pass: the spec changed, the interval
    /// elapsed, or a child is known to be gone.</summary>
    private bool InfrastructureIsDue(SqlAvailabilityGroup entity, bool statefulSetMissing)
    {
        // A key Secret deleted since the last slow pass is rebuilt now, not up to a minute later.
        if (entity.Metadata.Uid is { } uid && MsSqlOperator.Operator.Runtime.InfrastructureDue.Consume(uid))
            return true;
        if (!InfrastructureConverged.TryGetValue(MemoryKey(entity), out var last) || last.Generation != (entity.Metadata.Generation ?? 0))
            return true;
        // A StatefulSet deleted by mistake, or left between its two halves by a recreation cut short.
        return (statefulSetMissing && last.Failures == 0 && entity.Spec.AcceptEula) || timeProvider.GetUtcNow() >= last.NextAt;
    }

    /// <summary>
    /// Converges the owned infrastructure, best-effort and within a budget. A failure is remembered
    /// (<see cref="Convergence.Error"/>) and tried again later and later, up to the normal interval: an
    /// admission webhook that no longer answers used to take its timeouts from every pass. A child owned
    /// by another resource still stops the whole reconcile: its pods share this AG's names, and
    /// labelling or fencing them would hit someone else's instance.
    /// </summary>
    private async Task ConvergeInfrastructureAsync(SqlAvailabilityGroup entity, bool isStandard, V1StatefulSet? statefulSet,
        bool losingItsPrimary, CancellationToken ct)
    {
        var key = MemoryKey(entity);
        var generation = entity.Metadata.Generation ?? 0;
        var last = InfrastructureConverged.GetValueOrDefault(key);
        var failures = last?.Generation == generation ? last.Failures : 0;
        var conditions = entity.Status!.Conditions ??= [];

        void Remember(TimeSpan next, (string Reason, string Message)? error, bool counts = true, bool foreign = false)
            => InfrastructureConverged[key] = new(generation, timeProvider.GetUtcNow() + next, error is null || !counts ? 0 : failures + 1, error, foreign);

        var budget = losingItsPrimary ? InfrastructureBudgetInAnIncident : InfrastructureBudget;
        using var elapsed = new CancellationTokenSource(budget, timeProvider);
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct, elapsed.Token);
        try
        {
            await ApplyAgInfrastructureAsync(entity, isStandard, limited.Token, statefulSet);
            Remember(InfrastructureInterval, error: null);
            ConditionOps.Set(conditions, "InfrastructureReady", "True", "Applied",
                "ConfigMap, StatefulSet, Services, PodDisruptionBudget and network policy are converged");
        }
        catch (ForeignChildException ex)
        {
            Remember(TimeSpan.Zero, ("ForeignChildResource", ex.Message), counts: false, foreign: true);
            throw;
        }
        catch (MachineKeySecretMissingException ex)
        {
            // A condition, not a "Failed" phase; the AG self-heals when the secret returns. Found
            // before anything is written: it costs one read to look again on the next pass.
            Remember(TimeSpan.Zero, ("MachineKeySecretMissing", ex.Message), counts: false);
            await eventPublisher.PublishAsync(entity, "MachineKeySecretMissing", ex.Message, "Warning", ct);
            ConditionOps.Set(conditions, "InfrastructureReady", "False", "MachineKeySecretMissing", ex.Message);
        }
        catch (StatefulSetNameNotReleasedException ex)
        {
            // The orphan-deleted StatefulSet is still terminating; the next pass re-applies it.
            Remember(TimeSpan.Zero, ("StatefulSetRecreating", ex.Message), counts: false);
            ConditionOps.Set(conditions, "InfrastructureReady", "False", "StatefulSetRecreating", ex.Message);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && losingItsPrimary && elapsed.IsCancellationRequested)
        {
            // The short budget of an AG without a primary says nothing of the children themselves.
            logger.LogInformation(ex, "AG {Name}: its children were not converged within {Budget}, the AG has no primary", entity.Metadata.Name, budget);
            InfrastructureConverged[key] = new(generation, timeProvider.GetUtcNow() + FirstRetry, failures, last?.Error);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var why = elapsed.IsCancellationRequested ? $"not done after {budget.TotalSeconds:0} s" : ex.Message;
            logger.LogWarning(ex, "AG {Name}: owned infrastructure could not be converged ({Why}); health checks and failover continue", entity.Metadata.Name, why);
            const string message = "The owned resources could not be converged (see the InfrastructureApplyFailed event); health checks and failover continue";
            Remember(RetryAfter(failures), ("InfrastructureNotConverged", message));
            await eventPublisher.PublishAsync(entity, "InfrastructureApplyFailed", $"Owned resources could not be converged: {why}", "Warning", ct);
            ConditionOps.Set(conditions, "InfrastructureReady", "False", "ApplyFailed", message);
        }
    }

    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(10);

    /// <summary>10, 20, 40, then 60 s: a corrected spec (a new generation) is applied at once.</summary>
    private static TimeSpan RetryAfter(int failures)
        => TimeSpan.FromSeconds(Math.Min(InfrastructureInterval.TotalSeconds, FirstRetry.TotalSeconds * (1 << Math.Min(failures, 3))));

    /// <summary>A connection opened by the first step that needs it, shared by the others; when it
    /// cannot be opened, they all fail on that one attempt.</summary>
    private sealed class SharedConnection(Func<Task<Microsoft.Data.SqlClient.SqlConnection>> open) : IAsyncDisposable
    {
        private Task<Microsoft.Data.SqlClient.SqlConnection>? _opening;

        public Task<Microsoft.Data.SqlClient.SqlConnection> GetAsync() => _opening ??= open();

        public async ValueTask DisposeAsync()
        {
            if (_opening is { IsCompletedSuccessfully: true } opened)
                await (await opened).DisposeAsync();
        }
    }

    /// <summary>
    /// The settings of the AG only its primary can change. The health report says what they are: in an
    /// AG where nothing has to change, no connection is opened and nothing is read a second time. A
    /// step that has something to change reads it again on the primary first. Each step stands alone:
    /// a refused routing list used to leave REQUIRED_SYNC, and the writes it holds, as they were.
    /// </summary>
    private async Task ConvergePrimarySettingsAsync(SqlAvailabilityGroup entity, Services.Health.AgHealthReport health, string saPassword,
        bool isStandard, string headlessService, string ns, CancellationToken ct)
    {
        await using var primary = new SharedConnection(() => connectionFactory.OpenAsync(
            $"{health.PrimaryReplica}.{headlessService}.{ns}.svc.cluster.local", SqlEndpoints.ContainerPort, saPassword, SqlProfile.Hadr, "master", ct));
        async Task StepAsync(string step, Func<Task> run)
        {
            try
            {
                await run();
            }
            catch (ActionWithheldException ex)
            {
                logger.LogInformation("AG {Name}: {Step} withheld: {Reason}", entity.Metadata.Name, step, ex.Message);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "AG {Name}: step {Step} failed on the primary; the others go on", entity.Metadata.Name, step);
            }
        }

        await StepAsync("MaintenanceModes", async () => health = await ReconcileMaintenanceModesAsync(entity, primary, health, ct));
        await StepAsync("AvailabilityModes", () => ConvergeAvailabilityModesAsync(entity, primary, health, isStandard, ct));
        if (!isStandard)
        {
            // No REQUIRED_SYNCHRONIZED_SECONDARIES_TO_COMMIT on a basic availability group.
            await StepAsync("RequiredSync", () => AdjustRequiredSyncAsync(entity, primary, health, ct));
            if (entity.Spec.ReadOnlyRouting?.Enabled == true)
                await StepAsync("ReadOnlyRouting", () => ReconcileReadOnlyRoutingAsync(entity, primary, health, headlessService, ns, ct));
            // The backup preference used to be applied once, at initialization.
            if (entity.Spec.BackupPreference is { } preference)
                await StepAsync("BackupPreference", () => ReconcileBackupPreferenceAsync(entity, primary, health, preference, ct));
        }
        await StepAsync("Membership", () => ReconcileMembershipAsync(entity, primary, saPassword, health, headlessService, ns, isStandard, ct));
        await StepAsync("DeadReplicas", () => ReconcileDeadReplicasAsync(entity, primary, health, ct));
    }

    /// <summary>Applies the spec's backup preference when SQL Server reports another one.</summary>
    private async Task ReconcileBackupPreferenceAsync(SqlAvailabilityGroup entity, SharedConnection primary,
        Services.Health.AgHealthReport health, string preference, CancellationToken ct)
    {
        var desired = SqlAgManager.ToSqlBackupPreference(preference);
        if (string.Equals(health.BackupPreference, desired, StringComparison.OrdinalIgnoreCase))
            return;
        var primaryConn = await primary.GetAsync();
        var current = await agManager.GetBackupPreferenceAsync(primaryConn, entity.Metadata.Name, ct);
        if (string.Equals(current, desired, StringComparison.OrdinalIgnoreCase))
            return;
        await agManager.SetBackupPreferenceAsync(primaryConn, entity.Metadata.Name, preference, ct);
        await eventPublisher.PublishAsync(entity, "BackupPreferenceApplied",
            $"AUTOMATED_BACKUP_PREFERENCE set to {desired} (was {current ?? "unknown"})", ct: ct);
    }

    public Task<ReconciliationResult<SqlAvailabilityGroup>> DeletedAsync(SqlAvailabilityGroup entity, CancellationToken ct)
    {
        logger.LogInformation("SqlAvailabilityGroup {Name} deleted", entity.Metadata.Name);
        metrics.ForgetAg(entity.Metadata.NamespaceProperty, entity.Metadata.Name);
        // The target's DDL slots go with it.
        targetLimiter?.ForgetTarget(TargetKinds.AvailabilityGroup, entity.Metadata.NamespaceProperty, entity.Metadata.Name);
        InfrastructureConverged.TryRemove(MemoryKey(entity), out _);
        // The per-AG memories of this process go with it: keyed by UID, they stayed for the life of
        // the process, and the state store kept serving the last snapshot of a deleted AG.
        ResurrectionSettled.TryRemove(MemoryKey(entity), out _);
        HandoffMarked.TryRemove(MemoryKey(entity), out _);
        settledChecks?.Forget(MemoryKey(entity));
        electionShell?.Forget(entity);
        agHealthChecker.Forget(entity.Metadata.NamespaceProperty, entity.Metadata.Name);
        failoverOrchestrator.Forget(entity.Metadata.NamespaceProperty, entity.Metadata.Name);
        QuorumConverging.TryRemove(entity.Metadata.Uid ?? entity.Metadata.Name, out _);
        Services.Control.DurabilityProfile.Forget(entity);
        stateStore?.Forget(entity.Metadata.NamespaceProperty, entity.Metadata.Name);
        return Task.FromResult(ReconciliationResult<SqlAvailabilityGroup>.Success(entity));
    }

    // ── Read-routing & quorum helpers ─────────────────────

    private static bool IsPrimary(AgReplicaStateInfo replica) => replica.Role.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase);

    private const string ReadOnlyOnPrimaryCondition = "ReadOnlyOnPrimary";

    /// <summary>
    /// During a partition of the HADR traffic, every secondary was rightly taken
    /// off the read-only listener (their reads were frozen) while the primary was healthy: no read
    /// was served for as long as the partition lasted. When no secondary is read-intent-ready, the
    /// primary serves the reads (readOnlyListener.fallbackToPrimary, true by default) — never a
    /// disconnected secondary. Each switch is an event, and ReadOnlyOnPrimary says which path is on.
    /// </summary>
    private async Task<bool> ReconcileReadOnlyFallbackAsync(SqlAvailabilityGroup entity, Services.Health.AgHealthReport health,
        bool isStandard, CancellationToken ct)
    {
        var secondariesReady = health.ReplicaStates
            .Where(r => !r.Role.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase))
            .Count(r => ComputeReadRouting(r, isPrimary: false).ReadIntentReady);
        var onPrimary = !isStandard && entity.Spec.ReadOnlyListener is { FallbackToPrimary: true } && secondariesReady == 0;

        var conditions = entity.Status!.Conditions ??= [];
        var was = conditions.FirstOrDefault(c => c.Type == ReadOnlyOnPrimaryCondition) is { Status: "True" };
        if (onPrimary && !was)
        {
            const string message = "No secondary can serve reads (disconnected, not synchronized or not readable): the primary serves the read-only listener.";
            ConditionOps.Set(conditions, ReadOnlyOnPrimaryCondition, "True", "NoReadableSecondary", message);
            await eventPublisher.PublishAsync(entity, "ReadOnlyFallbackToPrimary", message, "Warning", ct);
        }
        else if (!onPrimary && was)
        {
            var message = secondariesReady > 0
                ? $"{secondariesReady} secondary replica(s) serve reads again: the read-only listener is back on them."
                : "The read-only listener no longer falls back to the primary.";
            ConditionOps.Set(conditions, ReadOnlyOnPrimaryCondition, "False", "SecondariesReadable", message);
            await eventPublisher.PublishAsync(entity, "ReadOnlyBackOnSecondaries", message, ct: ct);
        }
        return onPrimary;
    }

    /// <summary>
    /// Derive the read-routing labels for a replica: a secondary is <c>readable</c> when it is
    /// connected and its <c>ALLOW_CONNECTIONS</c> is not <c>NO</c>; it is <c>read-intent-ready</c>
    /// only when also synchronized. The primary is the writer; everything else is <c>none</c>.
    /// </summary>
    private static (bool Readable, bool ReadIntentReady, string ListenerReady) ComputeReadRouting(
        Services.SqlServer.AgReplicaStateInfo r, bool isPrimary)
        => Services.SqlServer.AgReadRouting.Compute(r, isPrimary);

    /// <summary>
    /// Re-apply read-only routing every cycle so it tracks the live primary and only lists
    /// secondaries that are connected and readable. The Initializing-time
    /// configuration is static and breaks after the first failover; this keeps it correct.
    /// </summary>
    private async Task ReconcileReadOnlyRoutingAsync(
        SqlAvailabilityGroup entity, SharedConnection primaryConnection,
        Services.Health.AgHealthReport health, string headlessService, string ns, CancellationToken ct)
    {
        var name = entity.Metadata.Name;
        var primary = health.PrimaryReplica!;

        var readableSecondaries = health.ReplicaStates
            .Where(r => !r.Name.Equals(primary, StringComparison.OrdinalIgnoreCase))
            .Where(r => r.ConnectionState.Equals("CONNECTED", StringComparison.OrdinalIgnoreCase)
                        && !r.AllowConnections.Equals("NO", StringComparison.OrdinalIgnoreCase)
                        && !r.AllowConnections.Equals("UNKNOWN", StringComparison.OrdinalIgnoreCase))
            .Select(r => r.Name)
            .OrderBy(n => n)
            .ToList();

        // The list ends with the primary itself, which then serves read-intent connections
        // when no secondary of the list can.
        var endWithPrimary = entity.Spec.ReadOnlyListener is { FallbackToPrimary: true };
        if (readableSecondaries.Count == 0 && !endWithPrimary)
            return;

        // Only re-apply when the routing topology actually changed. The signature captures a
        // failover (primary changes), a replica add/remove or a readability flip (set changes) — the
        // exact transitions that require reconfiguration — avoiding redundant ALTERs every cycle.
        // Routing URLs address POD FQDNs, so the port is always the container port —
        // the listener Service port has no meaning there and produced dead routing URLs.
        var signature = $"{primary}|{string.Join(",", readableSecondaries)}|{SqlEndpoints.ContainerPort}{(endWithPrimary ? "|primary" : "")}";
        if (entity.Status?.ReadOnlyRoutingSignature == signature)
            return;

        await agManager.ConfigureReadOnlyRoutingAsync(await primaryConnection.GetAsync(), name, primary, readableSecondaries,
            headlessService, ns, ct, endWithPrimary);
        entity.Status!.ReadOnlyRoutingSignature = signature;
    }

    /// <summary>
    /// Keep <c>REQUIRED_SYNCHRONIZED_SECONDARIES_TO_COMMIT</c> at the lesser of the configured value
    /// and the number of currently connected synchronous secondaries. Without this, losing
    /// the only synchronous secondary freezes all commits on the primary. The value is restored as
    /// soon as the secondary reconnects. Only issues an ALTER when the value actually changes.
    /// </summary>
    private async Task AdjustRequiredSyncAsync(
        SqlAvailabilityGroup entity, SharedConnection primary,
        Services.Health.AgHealthReport health, CancellationToken ct)
    {
        var name = entity.Metadata.Name;
        var configured = entity.Spec.Replicas.RequiredSynchronizedSecondariesToCommit;

        var connectedSyncSecondaries = health.ReplicaStates.Count(r =>
            !r.Role.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase)
            && r.AvailabilityMode.Equals("SYNCHRONOUS_COMMIT", StringComparison.OrdinalIgnoreCase)
            && r.ConnectionState.Equals("CONNECTED", StringComparison.OrdinalIgnoreCase)
            && r.SynchronizationHealth.Equals("HEALTHY", StringComparison.OrdinalIgnoreCase));

        // Honour the durability floor. Lowering this setting keeps writes flowing when a
        // synchronous secondary drops — at the price of durability: at 0, a commit is acknowledged by
        // the primary alone, and a failover from that point loses it. The README promised a floor to
        // opt out of that trade; it did not exist, and the lowering went all the way to 0 silently.
        // In Quorum the floor is at least 1 — writes block rather than become non-durable.
        var floor = Math.Max(0, Math.Min(Services.Control.DurabilityProfile.Floor(entity, DurabilityOf(entity)), Math.Max(configured, 1)));
        // Without a database the engine calls no replica HEALTHY, and there is no commit to keep
        // flowing: lowering the setting then only weakened the seeding of the first database.
        var desired = health.DatabaseStates.Count == 0
            ? configured
            : Math.Max(floor, Math.Min(configured, connectedSyncSecondaries));

        // Said before the early return — with the setting already at the floor (Quorum,
        // k = 1), a HADR partition blocked every write for 105 s and no event said why.
        if (floor > 0 && connectedSyncSecondaries < floor && health.DatabaseStates.Count > 0)
            await eventPublisher.PublishAsync(entity, "DurabilityFloorHoldingWrites",
                $"Only {connectedSyncSecondaries} synchronous secondary(ies) are connected but the durability floor is " +
                $"{floor}: REQUIRED_SYNCHRONIZED_SECONDARIES_TO_COMMIT stays at {desired}, so commits BLOCK until a " +
                "secondary resynchronizes. This is the configured trade-off (durability Quorum, or spec.replicas.requiredSyncFloor).",
                "Warning", ct);

        if (health.RequiredSynchronizedSecondaries == desired)
            return;
        var primaryConn = await primary.GetAsync();
        var current = await agManager.GetRequiredSyncSecondariesAsync(primaryConn, name, ct);
        if (current == desired)
            return;

        if (desired < (current ?? int.MaxValue))
            await RequiredSyncRecord.BeforeLoweringAsync(kubernetesClient, entity, desired, ct);
        await agManager.SetRequiredSyncSecondariesAsync(primaryConn, name, desired, ct);
        if (desired < configured)
        {
            var floorNote = floor > 0
                ? $" (not below the configured durability floor of {floor})"
                : "";
            await eventPublisher.PublishAsync(entity, "RequiredSyncLowered",
                $"Lowered REQUIRED_SYNCHRONIZED_SECONDARIES_TO_COMMIT from {configured} to {desired}{floorNote} " +
                "to keep writes available while a synchronous secondary is unavailable", "Warning", ct);
        }
        else
        {
            await eventPublisher.PublishAsync(entity, "RequiredSyncRestored",
                $"Restored REQUIRED_SYNCHRONIZED_SECONDARIES_TO_COMMIT to {desired}", ct: ct);
        }
    }

    // ── Helpers ───────────────────────────────────────────

    /// <summary>The machine key mounted must be the one the data was created with. Its
    /// fingerprint is recorded on first sight; another key later sets MachineKeyChanged, which
    /// raises NeedsAttention.</summary>
    private async Task TrackMachineKeyAsync(SqlAvailabilityGroup entity, MachineKeyInfo machineKey, CancellationToken ct)
    {
        entity.Status ??= new SqlAvailabilityGroupStatus();
        // The control record keeps the reference when the status lost it (a recreated CR).
        var reference = entity.Status.MachineKeySha256
                        ?? (keyFingerprints is null ? null : await keyFingerprints.RecordedAsync(entity, SqlControlRecord.ForAg(entity.Metadata.Name), ct));
        var (recorded, changed) = MachineKeyManager.CompareFingerprint(reference, machineKey);
        entity.Status.MachineKeySha256 = recorded;
        if (keyFingerprints is not null)
            await keyFingerprints.RecordAsync(entity, SqlControlRecord.ForAg(entity.Metadata.Name), recorded, DateTime.UtcNow, ct);
        var conditions = entity.Status.Conditions ??= [];
        if (changed is not null)
        {
            await eventPublisher.PublishAsync(entity, MachineKeyChangedCondition, changed, "Warning", ct);
            ConditionOps.Set(conditions, MachineKeyChangedCondition, "True", MachineKeyChangedCondition, changed);
        }
        else if (conditions.FirstOrDefault(c => c.Type == MachineKeyChangedCondition) is { Status: "True" })
            ConditionOps.Set(conditions, MachineKeyChangedCondition, "False", "Original", "The machine key is the one the data was created with.");
    }

    private const string MachineKeyChangedCondition = "MachineKeyChanged";

    private const string EndpointKeyUsableCondition = "EndpointKeyUsable";

    private const string ReplicasColocatedCondition = "ReplicasColocated";

    /// <summary>
    /// The three replicas of the test AG ran on the one node of their architecture,
    /// and rebooting it took the whole AG down — an AG that does not survive the loss of a node,
    /// with nothing to say so. The default spread (topologySpreadConstraints, ScheduleAnyway) is
    /// only a preference: when replicas end up sharing a node, ReplicasColocated says which. A
    /// signal, not a decision to take: NeedsAttention is left alone.
    /// </summary>
    private async Task ReportColocationAsync(SqlAvailabilityGroup entity, IReadOnlyList<V1Pod> pods, CancellationToken ct)
    {
        var shared = pods
            .Where(p => p.Spec?.NodeName is { Length: > 0 })
            .GroupBy(p => p.Spec.NodeName)
            .Where(g => g.Count() > 1)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{string.Join(", ", g.Select(p => p.Metadata.Name).Order(StringComparer.Ordinal))} on {g.Key}")
            .ToList();
        var conditions = entity.Status!.Conditions ??= [];
        var was = conditions.FirstOrDefault(c => c.Type == ReplicasColocatedCondition) is { Status: "True" };
        if (shared.Count > 0)
        {
            var message = $"Replicas share a node ({string.Join("; ", shared)}): losing that node takes them down together. " +
                          "Add nodes, or require the spread (antiAffinity.requiredSelfAntiAffinity).";
            if (!was)
                await eventPublisher.PublishAsync(entity, ReplicasColocatedCondition, message, "Warning", ct);
            ConditionOps.Set(conditions, ReplicasColocatedCondition, "True", "SharedNode", message);
        }
        else if (was)
            ConditionOps.Set(conditions, ReplicasColocatedCondition, "False", "Spread", "Every replica runs on a node of its own.");
    }

    /// <summary>Log usage from which a database held back by a long-disconnected replica gets that
    /// replica taken out of the AG.</summary>
    internal const int HeldLogRemovalPercent = 85;

    /// <summary>
    /// The replicas of the spec the primary does not list come back as soon as they answer. Only a
    /// replica the operator took out itself, or one that holds no copy of the AG's databases (a new or
    /// blank replica), is added back. Any other may hold data of its own (taken out by hand, restored
    /// WITH RECOVERY): it is reported, and left alone.
    /// </summary>
    private async Task ReconcileMembershipAsync(SqlAvailabilityGroup entity, SharedConnection primary, string saPassword,
        Services.Health.AgHealthReport health, string headlessService, string ns, bool isStandard, CancellationToken ct)
    {
        var name = entity.Metadata.Name;
        var seen = health.ReplicaStates.Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!seen.Contains(health.PrimaryReplica!))
            return;
        var drift = new List<string>();
        var absent = Enumerable.Range(0, entity.Spec.Replicas.Count).Select(i => $"{name}-{i}")
            .Where(r => !seen.Contains(r) && health.ReachableReplicas.Contains(r)).ToList();
        if (absent.Count > 0)
        {
            // The primary's own list is read again: a health report is not proof enough to touch the AG.
            var primaryConn = await primary.GetAsync();
            var listed = (await agManager.GetReplicaStatesAsync(primaryConn, name, ct)).Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!listed.Contains(health.PrimaryReplica!))
                return;
            var topology = BuildTopology(entity, headlessService, ns, (entity.Spec.Endpoint ?? new AgEndpointSpec()).Port, isStandard);
            foreach (var replica in topology.Replicas.Where(r => absent.Contains(r.Name) && !listed.Contains(r.Name)))
            {
                var fqdn = $"{replica.Name}.{headlessService}.{ns}.svc.cluster.local";
                var removedByOperator = entity.Status!.RemovedReplicas?.ContainsKey(replica.Name) == true;
                List<string>? copies = removedByOperator ? [] : await LocalCopiesAsync(entity, primaryConn, saPassword, fqdn, ct);
                if (copies is null)
                    continue;
                if (copies.Count > 0)
                    drift.Add($"{replica.Name} (holds {string.Join(", ", copies)})");
                else if (await ReaddReplicaAsync(entity, primaryConn, saPassword, replica, fqdn, ct) is { } refused)
                    drift.Add($"{replica.Name} ({refused})");
            }
        }
        await ReportMembershipDriftAsync(entity, drift, ct);
    }

    /// <summary>
    /// A secondary on blank volumes held the whole log of the primary back
    /// (log_reuse_wait AVAILABILITY_REPLICA). No backup can truncate such a log: it grows to the end
    /// of its volume, then every write fails with 9002 — for as long as the replica stays away, which
    /// may be forever (a lost node). A replica the primary has seen DISCONNECTED for
    /// failover.removeDisconnectedReplicaAfterMinutes, while it holds back the log of an AG database
    /// at least 85% full, is taken out of the AG, which releases the log. It is added back, and
    /// re-seeded, as soon as it answers again (see <see cref="ReconcileMembershipAsync"/>). Its old copy
    /// holds nothing the primary lacks: it was disconnected all along.
    /// </summary>
    private async Task ReconcileDeadReplicasAsync(SqlAvailabilityGroup entity, SharedConnection primaryConnection,
        Services.Health.AgHealthReport health, CancellationToken ct)
    {
        var name = entity.Metadata.Name;
        var status = entity.Status!;
        var primary = health.PrimaryReplica!;
        var now = timeProvider.GetUtcNow().UtcDateTime;

        // How long each replica has been disconnected, from the primary's view.
        var disconnected = health.ReplicaStates
            .Where(r => !r.Name.Equals(primary, StringComparison.OrdinalIgnoreCase)
                        && r.ConnectionState.Equals("DISCONNECTED", StringComparison.OrdinalIgnoreCase))
            .Select(r => r.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var since = status.ReplicaDisconnectedSince ?? [];
        foreach (var back in since.Keys.Where(r => !disconnected.Contains(r)).ToList())
            since.Remove(back);
        foreach (var replica in disconnected)
            since.TryAdd(replica, now);
        status.ReplicaDisconnectedSince = since.Count > 0 ? since : null;

        var after = entity.Spec.Failover?.RemoveDisconnectedReplicaAfterMinutes ?? 30;
        var seeding = entity.Spec.ReplicaDefaults?.SeedingMode ?? "Automatic";
        if (after <= 0 || !seeding.Equals("Automatic", StringComparison.OrdinalIgnoreCase)
            || status.RollingUpdate?.Phase is not (null or RollingUpdatePhases.Idle or RollingUpdatePhases.Failed))
            return;
        var dead = since.Where(kv => now - kv.Value >= TimeSpan.FromMinutes(after)).OrderBy(kv => kv.Value).Select(kv => kv.Key).FirstOrDefault();
        if (dead is null)
            return;
        var primaryConn = await primaryConnection.GetAsync();
        var held = (await agManager.GetLogsHeldByReplicasAsync(primaryConn, ct)).Where(h => h.PercentUsed >= HeldLogRemovalPercent).ToList();
        if (held.Count == 0)
            return;

        // Recorded before the removal: written with the rest of the status at the end of the pass, the
        // record was lost with a refused write (409), and the replica, once back, was taken for one that
        // holds data of its own — reported as drift instead of being added back.
        var removed = new Dictionary<string, DateTime>(status.RemovedReplicas ?? []) { [dead] = now };
        await kubernetesClient.PatchStatusAsync(entity, new Dictionary<string, object?> { ["removedReplicas"] = removed }, ct);
        status.RemovedReplicas = removed;
        try
        {
            await Gateway.RemoveReplicaAsync(entity, agManager, primaryConn, name, dead, ct);
        }
        catch
        {
            // Not removed: a record left behind would later let its copies be dropped as if the
            // operator had taken it out.
            removed.Remove(dead);
            status.RemovedReplicas = removed.Count > 0 ? removed : null;
            try
            {
                await kubernetesClient.PatchStatusAsync(entity,
                    new Dictionary<string, object?> { ["removedReplicas"] = new Dictionary<string, object?> { [dead] = null } }, CancellationToken.None);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "AG {Ag}: the record of the removal of {Replica}, which did not happen, could not be withdrawn", name, dead);
            }
            throw;
        }
        var downSince = since[dead];
        since.Remove(dead);
        status.ReplicaDisconnectedSince = since.Count > 0 ? since : null;
        var logs = string.Join(", ", held.Select(h => $"{h.Database} ({h.PercentUsed}% full)"));
        await eventPublisher.PublishAsync(entity, "ReplicaRemoved",
            $"Replica {dead} has been disconnected since {downSince:O} and held back the log of {logs}: it was taken out of the AG " +
            "so that the log can be truncated. It is added back and re-seeded as soon as it answers again.", "Warning", ct);
        logger.LogWarning("AG {Ag}: replica {Replica}, disconnected since {Since}, removed: it held back {Logs}", name, dead, downSince, logs);
    }

    /// <summary>The AG's databases this replica holds a copy of; null when it cannot be told this pass.</summary>
    private async Task<List<string>?> LocalCopiesAsync(SqlAvailabilityGroup entity, Microsoft.Data.SqlClient.SqlConnection primaryConn,
        string saPassword, string fqdn, CancellationToken ct)
    {
        try
        {
            var agDatabases = await agManager.GetAgDatabaseNamesAsync(primaryConn, entity.Metadata.Name, ct);
            await using var conn = await connectionFactory.OpenAsync(fqdn, SqlEndpoints.ContainerPort, saPassword, SqlProfile.Hadr, "master", ct);
            var local = await agManager.GetUserDatabaseNamesAsync(conn, ct);
            return agDatabases.Where(d => local.Contains(d, StringComparer.OrdinalIgnoreCase)).ToList();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "AG {Ag}: could not list the databases of {Replica}; checked again on the next pass", entity.Metadata.Name, fqdn);
            return null;
        }
    }

    /// <summary>Replicas of the spec the primary does not list, and that are not added back.</summary>
    private async Task ReportMembershipDriftAsync(SqlAvailabilityGroup entity, List<string> drift, CancellationToken ct)
    {
        var conditions = entity.Status!.Conditions ??= [];
        if (drift.Count > 0)
        {
            var message = $"Replica(s) {string.Join("; ", drift)} of the spec are not in the AG and were not added back: they may " +
                          "hold data the primary does not have. Back up or drop their copies, then the operator adds them back.";
            await eventPublisher.PublishAsync(entity, "ReplicaNotInAg", message, "Warning", ct);
            ConditionOps.Set(conditions, ReplicaMembershipDriftCondition, "True", "ReplicaNotInAg", message);
        }
        else if (conditions.FirstOrDefault(c => c.Type == ReplicaMembershipDriftCondition) is { Status: "True" })
            ConditionOps.Set(conditions, ReplicaMembershipDriftCondition, "False", "InAg",
                "Every replica of the spec is in the AG, or is being added back.");
    }

    private const string ReplicaMembershipDriftCondition = "ReplicaMembershipDrift";

    internal const string ReplicaOnLostNodeCondition = "ReplicaOnLostNode";

    /// <summary>The AG lacks spec.acceptEula (created before the CRD required it): its StatefulSet is
    /// left as it is until the field is set.</summary>
    internal const string EulaNotAcceptedCondition = "EulaNotAccepted";

    /// <summary>
    /// A replica the health pass cannot reach, whose pod has been stuck for longer than the
    /// relocation would take (<see cref="SqlInstanceController.StuckPodAfter"/>) on a NotReady node: the
    /// breakout did not relocate it (storage not approved). The AG keeps running without it
    /// its redundancy is a human's call.
    /// </summary>
    private async Task ReportReplicasOnLostNodesAsync(SqlAvailabilityGroup entity, Services.Health.AgHealthReport health,
        IReadOnlyList<V1Pod>? pods, CancellationToken ct)
    {
        var ns = entity.Metadata.NamespaceProperty;
        var stuck = new List<string>();
        for (var i = 0; i < entity.Spec.Replicas.Count; i++)
        {
            var podName = $"{entity.Metadata.Name}-{i}";
            if (health.ReachableReplicas.Contains(podName))
                continue;
            var pod = pods?.FirstOrDefault(p => p.Metadata.Name == podName) ?? await kubernetesClient.GetAsync<V1Pod>(podName, ns, ct);
            var node = pod?.Spec?.NodeName is { Length: > 0 } nodeName ? await kubernetesClient.GetAsync<V1Node>(nodeName, null, ct) : null;
            if (SqlInstanceController.StuckPod(pod, node, timeProvider.GetUtcNow().UtcDateTime) is { } why
                && why.StartsWith(SqlInstanceController.InstanceOnLostNodeReason, StringComparison.Ordinal))
                stuck.Add($"{podName} on {node!.Metadata.Name}");
        }
        var conditions = entity.Status!.Conditions ??= [];
        if (stuck.Count > 0)
            ConditionOps.Set(conditions, ReplicaOnLostNodeCondition, "True", ReplicaOnLostNodeCondition,
                $"{string.Join(", ", stuck)}: stuck on a NotReady node and not relocated (storage not in " +
                "breakout.trustedFencingCsiDrivers). The AG runs without it. Runbook: docs/failure-modes.md#a-node-is-lost.");
        else if (conditions.FirstOrDefault(c => c.Type == ReplicaOnLostNodeCondition) is { Status: "True" })
            ConditionOps.Set(conditions, ReplicaOnLostNodeCondition, "False", "NoReplicaOnLostNode", "No replica is stuck on a lost node.");
    }

    /// <summary>Adds a replica back; returns why it was refused when one of its copies could not be
    /// dropped, null otherwise — a transient failure is retried on the next pass.</summary>
    private async Task<string?> ReaddReplicaAsync(SqlAvailabilityGroup entity, Microsoft.Data.SqlClient.SqlConnection primaryConn, string saPassword,
        AgReplicaConfig replica, string fqdn, CancellationToken ct)
    {
        var name = entity.Metadata.Name;
        try
        {
            await using var conn = await connectionFactory.OpenAsync(fqdn, SqlEndpoints.ContainerPort, saPassword, SqlProfile.Hadr, "master", ct);
            // Its AG metadata and database copies predate its removal: the primary no longer holds the
            // log they would need, so they are dropped and the databases are seeded again.
            await Gateway.DropLocalAvailabilityGroupAsync(entity, agManager, conn, name, replica.Name, ct);
            var databases = await agManager.GetAgDatabaseNamesAsync(primaryConn, name, ct);
            foreach (var database in databases)
                await Gateway.DropSecondaryCopyAsync(entity, agManager, conn, database, replica.Name, ct);
            await agManager.AddReplicaAsync(primaryConn, name, replica, ct);
            // A replica without its endpoint (blank volumes) is re-provisioned by the membership convergence.
            if (await agManager.EndpointExistsAsync(conn, (entity.Spec.Endpoint ?? new AgEndpointSpec()).Name, ct))
            {
                await agManager.JoinAvailabilityGroupAsync(conn, name, ct);
                await agManager.GrantCreateAnyDatabaseAsync(conn, name, ct);
            }
            if (entity.Status!.RemovedReplicas is { } removed && removed.Remove(replica.Name) && removed.Count == 0)
                entity.Status.RemovedReplicas = null;
            await eventPublisher.PublishAsync(entity, "ReplicaReadded",
                $"Replica {replica.Name} answers again and was added back to the AG; its databases ({string.Join(", ", databases)}) are seeded from the primary.",
                "Warning", ct);
            logger.LogWarning("AG {Ag}: replica {Replica} added back", name, replica.Name);
            return null;
        }
        catch (SecondaryCopyNotDroppedException ex)
        {
            await eventPublisher.PublishAsync(entity, "SecondaryCopyNotDropped", $"Replica {replica.Name}: {ex.Message}", "Warning", ct);
            return $"its copy of {ex.Database} is online and writable";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "AG {Ag}: could not add replica {Replica} back", name, replica.Name);
            await eventPublisher.PublishAsync(entity, "ReplicaReaddFailed",
                $"Replica {replica.Name} answers but could not be added back to the AG: {ex.Message}. Retried on the next pass.", "Warning", ct);
            return null;
        }
    }

    /// <summary>A replica's data or log volume is filling up and cannot grow.</summary>
    private const string VolumeFullCondition = "VolumeFull";

    /// <summary>How long after a failover the previous primary is watched for a comeback.</summary>
    private static readonly TimeSpan ResurrectionWatchWindow = TimeSpan.FromSeconds(90);

    /// <summary>Pass interval while the previous primary is watched.</summary>
    private static readonly TimeSpan ResurrectionWatchInterval = TimeSpan.FromSeconds(1);

    /// <summary>Pass interval while the previous primary is fenced.</summary>
    private static readonly TimeSpan FencingFollowInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// An instance younger than this may still bring the AG online as PRIMARY: no role, or RESOLVING,
    /// is not its answer yet (AG online 1 s after "ready for client connections").
    /// </summary>
    private static readonly TimeSpan ResurrectionSettleTime = TimeSpan.FromSeconds(30);

    /// <summary>Per AG, the failover whose previous primary needs no more watching: contained, or
    /// settled in another role. Later passes do not poll it again.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> ResurrectionSettled = new();

    /// <summary>The failover whose previous primary is still watched, if any.</summary>
    private (string From, string To, DateTime At, string Key)? WatchedResurrection(SqlAvailabilityGroup entity)
    {
        // Counted from the promotion: the intention (Timestamp) predates a fencing that can last a
        // minute, which left a third of the window when the fenced pod came back.
        if (entity.Status?.LastFailover is not { From: { } from, To: { } to, Timestamp: { } at } last
            || from.Equals(to, StringComparison.OrdinalIgnoreCase)
            || timeProvider.GetUtcNow().UtcDateTime - (last.PromotedAt ?? at) > ResurrectionWatchWindow)
            return null;
        var key = MemoryKey(entity);
        return ResurrectionSettled.TryGetValue(key, out var settled) && settled == at ? null : (from, to, at, key);
    }

    /// <summary>
    /// The pod of a fenced primary is recreated and its SQL Server
    /// starts the AG as PRIMARY from its own metadata. The health pass only noticed it 10 to 25 s
    /// later; meanwhile a secondary took it for its primary — harmless after a lossless failover, it
    /// copied divergent log after a data-loss one. For a while after a failover, the AG is passed
    /// every second, and each pass first probes the previous primary (by pod IP: the DNS may still
    /// name the old pod) and takes it OFFLINE the moment it answers as PRIMARY; the secondary
    /// role follows on later passes. Waiting for it inside one pass held the pass that
    /// restores writes on the new primary (20 s of "lacks a quorum"). One answering SECONDARY
    /// ends the watch, and so does RESOLVING from an instance that has been up long enough to have
    /// settled its role (demoted in place); a freshly started one is watched until its AG comes online.
    /// </summary>
    /// <returns>True when it was taken offline in this pass.</returns>
    private async Task<bool> ContainResurrectedPrimaryAsync(SqlAvailabilityGroup entity, string saPassword, CancellationToken ct)
    {
        if (WatchedResurrection(entity) is not { } watched)
            return false;
        var (from, to, at, key) = watched;

        var name = entity.Metadata.Name;
        var ns = entity.Metadata.NamespaceProperty;
        try
        {
            var pod = await kubernetesClient.GetAsync<V1Pod>(from, ns, ct);
            if (pod is not { Metadata.DeletionTimestamp: null, Status.PodIP: { Length: > 0 } podIp })
                return false;
            await using var conn = await connectionFactory.CreateProbeConnectionAsync(podIp, SqlEndpoints.ContainerPort,
                saPassword, "master", ct, $"{from}.{name}-headless.{ns}.svc.cluster.local");
            var role = await agManager.GetLocalReplicaRoleAsync(conn, name, ct);
            if (string.Equals(role, "PRIMARY", StringComparison.OrdinalIgnoreCase))
            {
                await agManager.DemoteToSecondaryAsync(conn, name, ct);
                ResurrectionSettled[key] = at;
                logger.LogWarning("AG {Ag}: resurrected previous primary {From} taken OFFLINE on its first answer", name, from);
                await GuardedAsync(entity, "RoutingLabels", () => agPodManager.SetRoutingAsync(from, ns, name, "resolving",
                    readable: false, readIntentReady: false, listenerReady: "none", ct), ct);
                await eventPublisher.PublishAsync(entity, "ResurrectedPrimaryContained",
                    $"The previous primary {from} came back as PRIMARY after the failover to {to} and was taken OFFLINE " +
                    "(RESOLVING: it accepts no write and no secondary follows it); it takes the secondary role on a later pass.",
                    "Warning", ct);
                return true;
            }
            if (string.Equals(role, "SECONDARY", StringComparison.OrdinalIgnoreCase)
                || await agManager.GetInstanceUptimeAsync(conn, ct) >= ResurrectionSettleTime)
                ResurrectionSettled[key] = at;
            // Otherwise it has just started and its AG is not online yet: it may still come up as PRIMARY.
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "AG {Ag}: previous primary {From} not answering yet", name, from);
        }
        return false;
    }

    /// <summary>Runs a step that must not stop the pass: a failure is logged and said in an event,
    /// and the labels, REQUIRED_SYNC and the status of the pass still follow.</summary>
    private async Task GuardedAsync(SqlAvailabilityGroup entity, string step, Func<Task> run, CancellationToken ct)
    {
        try
        {
            await run();
        }
        catch (ForeignChildException)
        {
            throw;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "AG {Name}: step {Step} failed; the rest of the pass goes on", entity.Metadata.Name, step);
            await eventPublisher.PublishAsync(entity, $"{step}Failed", $"{step} failed: {ex.Message}", "Warning", ct);
        }
    }

    /// <summary>
    /// A single replica answering PRIMARY used to be taken for the primary whatever it was: labelled
    /// writer, recorded in status.primaryReplica, and given the primary's settings — its
    /// REQUIRED_SYNC lowered to 0 when it saw no secondary. When it is the replica the last failover
    /// moved away from, back as PRIMARY (its pod recreated from its own AG metadata) while one probe of
    /// the real primary failed, the listener sent writes to it, and the split-brain that followed
    /// could no longer be resolved from the record. Unless the survivor answers as a non-primary (a
    /// human failed back), the replica is taken OFFLINE and the health is read again; if it cannot be,
    /// it is not trusted: no label, no settings, no failover decision, and a human is asked.
    /// </summary>
    private async Task<(Services.Health.AgHealthReport Health, string? Untrusted)> ScreenResurrectedPrimaryAsync(
        SqlAvailabilityGroup entity, Services.Health.AgHealthReport health, string saPassword, CancellationToken ct)
    {
        if (health.PrimaryReplica is not { } observed || health.DetectedPrimaries is { Count: > 1 }
            || entity.Status?.LastFailover is not { From: { } from, To: { } to }
            || !observed.Equals(from, StringComparison.OrdinalIgnoreCase) || from.Equals(to, StringComparison.OrdinalIgnoreCase)
            || entity.Status.PrimaryReplica is not { } recorded || !recorded.Equals(to, StringComparison.OrdinalIgnoreCase)
            || health.ReachableReplicas.Contains(to, StringComparer.OrdinalIgnoreCase))
            return (health, null);

        var name = entity.Metadata.Name;
        var ns = entity.Metadata.NamespaceProperty;
        try
        {
            await using var conn = await connectionFactory.CreateProbeConnectionAsync(
                $"{from}.{name}-headless.{ns}.svc.cluster.local", SqlEndpoints.ContainerPort, saPassword, "master", ct);
            if (string.Equals(await agManager.GetLocalReplicaRoleAsync(conn, name, ct), "PRIMARY", StringComparison.OrdinalIgnoreCase))
                await agManager.DemoteToSecondaryAsync(conn, name, ct);
            await agPodManager.SetRoutingAsync(from, ns, name, "resolving", readable: false, readIntentReady: false, listenerReady: "none", ct);
            await eventPublisher.PublishAsync(entity, "ResurrectedPrimaryContained",
                $"{from} answers as PRIMARY while {to}, the primary since the failover away from {from}, does not answer: {from} was " +
                "taken OFFLINE instead of being adopted (it accepts no write); the failover rules decide from here.", "Warning", ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "AG {Ag}: could not take the resurrected previous primary {From} offline", name, from);
        }

        var again = await agHealthChecker.CheckHealthAsync(entity, saPassword, ct);
        if (again.PrimaryReplica is not { } still || !still.Equals(from, StringComparison.OrdinalIgnoreCase))
            return (again, null);

        var message = $"{from} answers as PRIMARY, but the last failover moved the AG from it to {to}, which does not answer, and {from} " +
                      $"could not be taken offline. It is not used as the primary: decide which replica holds the data to keep. If it is " +
                      $"{to}, take {from} offline; if {to} is lost for good, fail over with {AgFailoverOrchestrator.ForceFailoverToAnnotation}.";
        await eventPublisher.PublishAsync(entity, "UntrustedPrimary", message, "Warning", ct);
        NeedsAttention.Require(entity.Status!.Conditions ??= [], "UntrustedPrimary", message);
        return (again with { PrimaryReplica = null, IsHealthy = false, ReplicaStates = [], DatabaseStates = [] }, from);
    }

    /// <summary>
    /// NeedsAttention is set by the failover orchestrator when the AG has no writer and no
    /// automatic way out; a rollout stopped in Failed waits for a human too. Any other outcome means
    /// the operator is back in charge.
    /// </summary>
    private void UpdateNeedsAttention(SqlAvailabilityGroup entity, FailoverOutcome failover)
    {
        var conditions = entity.Status!.Conditions ??= [];
        if (failover != FailoverOutcome.AwaitingManualIntervention)
        {
            if (conditions.FirstOrDefault(c => c.Type == EulaNotAcceptedCondition) is { Status: "True" } eula)
                NeedsAttention.Require(conditions, EulaNotAcceptedCondition, eula.Message ?? SqlInstanceController.EulaNotAcceptedMessage);
            else if (entity.Status.RollingUpdate is { Phase: RollingUpdatePhases.Failed })
                NeedsAttention.Require(conditions, "RollingUpdateFailed",
                    "The rolling update stopped on a failure (see its events): fix the cause, then annotate " +
                    $"{AgRollingUpdateOrchestrator.RetryAnnotation}=true to resume it.");
            else if (conditions.FirstOrDefault(c => c.Type == VolumeFullCondition) is { Status: "True" } full)
                NeedsAttention.Require(conditions, VolumeFullCondition, full.Message ?? "A data or log volume is full and cannot grow.");
            else if (conditions.FirstOrDefault(c => c.Type == MachineKeyChangedCondition) is { Status: "True" } machineKey)
                NeedsAttention.Require(conditions, MachineKeyChangedCondition, machineKey.Message ?? "The machine key changed.");
            else if (conditions.FirstOrDefault(c => c.Type == EndpointKeyUsableCondition) is { Status: "False" } key)
                NeedsAttention.Require(conditions, "EndpointKeyUnusable", key.Message ?? "The HADR endpoint certificate is unusable.");
            else if (conditions.FirstOrDefault(c => c.Type == ReplicaMembershipDriftCondition) is { Status: "True" } drift)
                NeedsAttention.Require(conditions, ReplicaMembershipDriftCondition, drift.Message ?? "A replica of the spec is not in the AG.");
            else if (conditions.FirstOrDefault(c => c.Type == ReplicaOnLostNodeCondition) is { Status: "True" } lost)
                NeedsAttention.Require(conditions, ReplicaOnLostNodeCondition, lost.Message ?? "A replica is stuck on a lost node.");
            else
                NeedsAttention.Clear(conditions);
        }
        metrics.SetNeedsAttention("SqlAvailabilityGroup", entity.Metadata.NamespaceProperty, entity.Metadata.Name,
            NeedsAttention.IsRequired(conditions));
    }

    /// <summary>
    /// The replica came back blank — no master key, no
    /// certificate, no endpoint, no AG — and the operator only said so ("requires recreating the AG
    /// crypto"): the AG stayed one replica short for good. In the PerReplica model the private key
    /// never left the replica, so it is gone; the replica gets a new certificate, every other replica
    /// trusts it in place of the lost one, it trusts them, and it joins — automatic seeding does the
    /// rest. A peer that cannot be reached keeps the old trust: the next pass completes it.
    /// </summary>
    private async Task ReprovisionBlankReplicaAsync(SqlAvailabilityGroup entity, string saPassword, string replica,
        Services.Health.AgHealthReport health, string headlessService, string ns, CancellationToken ct)
    {
        var name = entity.Metadata.Name;
        var endpointSpec = entity.Spec.Endpoint ?? new AgEndpointSpec();
        var masterKeyPassword = entity.Spec.MasterKeyPasswordSecretRef is { } mkRef
            ? await ResolveSecretAsync(mkRef, ns, ct)
            : saPassword;
        if (masterKeyPassword is null)
            return;

        string Fqdn(string pod) => $"{pod}.{headlessService}.{ns}.svc.cluster.local";
        var certName = $"{CertNamePrefix}{replica}";
        var loginName = $"{LoginPrefix}{replica}_login";

        await using var blank = await connectionFactory.OpenAsync(Fqdn(replica), SqlEndpoints.ContainerPort, saPassword, SqlProfile.Hadr, "master", ct);
        if (!await agManager.MasterKeyExistsAsync(blank, ct))
            await agManager.CreateMasterKeyAsync(blank, masterKeyPassword, ct);
        if (!await agManager.CertificateExistsAsync(blank, certName, ct))
        {
            var hadrSpec = entity.Spec.HadrCertificate;
            await agManager.CreateHadrCertificateAsync(blank, certName, hadrSpec?.Generate?.Subject ?? $"HADR Certificate for {replica}",
                hadrSpec?.Generate?.ExpiryDate, ct);
        }
        var certificate = await agManager.ExportHadrPublicCertificateAsync(blank, certName, ct);
        if (!await agManager.EndpointExistsAsync(blank, endpointSpec.Name, ct))
            await agManager.CreateEndpointAsync(blank, endpointSpec.Name, endpointSpec.Port, certName, endpointSpec.EncryptionAlgorithm, ct);

        var peers = Enumerable.Range(0, entity.Spec.Replicas.Count).Select(i => $"{name}-{i}")
            .Where(p => !p.Equals(replica, StringComparison.OrdinalIgnoreCase)
                        && health.ReachableReplicas.Contains(p, StringComparer.OrdinalIgnoreCase))
            .ToList();
        foreach (var peer in peers)
        {
            await using var peerConn = await connectionFactory.OpenAsync(Fqdn(peer), SqlEndpoints.ContainerPort, saPassword, SqlProfile.Hadr, "master", ct);
            if (!(await agManager.ExportHadrPublicCertificateAsync(peerConn, certName, ct)).AsSpan().SequenceEqual(certificate))
            {
                await agManager.RemoveTrustedReplicaAsync(peerConn, loginName, certName, ct);
                await agManager.ImportTrustedReplicaCertificateAsync(peerConn, certName, certificate, ct);
                await agManager.CreateEndpointLoginFromCertificateAsync(peerConn, loginName, certName, ct);
            }
            await agManager.GrantEndpointConnectAsync(peerConn, endpointSpec.Name, loginName, ct);

            var peerCertName = $"{CertNamePrefix}{peer}";
            var peerLogin = $"{LoginPrefix}{peer}_login";
            if (!await agManager.CertificateExistsAsync(blank, peerCertName, ct))
                await agManager.ImportTrustedReplicaCertificateAsync(blank, peerCertName,
                    await agManager.ExportHadrPublicCertificateAsync(peerConn, peerCertName, ct), ct);
            if (!await agManager.LoginExistsAsync(blank, peerLogin, ct))
                await agManager.CreateEndpointLoginFromCertificateAsync(blank, peerLogin, peerCertName, ct);
            await agManager.GrantEndpointConnectAsync(blank, endpointSpec.Name, peerLogin, ct);
        }

        await agManager.JoinAvailabilityGroupAsync(blank, name, ct);
        await agManager.GrantCreateAnyDatabaseAsync(blank, name, ct);
        await eventPublisher.PublishAsync(entity, "ReplicaReprovisioned",
            $"Replica {replica} came back blank (AG membership, endpoint and certificate gone — its volumes were lost): it got a new " +
            $"certificate, {string.Join(", ", peers)} now trust it, and it re-joined AG {name}; automatic seeding copies the databases.",
            "Warning", ct);
        logger.LogWarning("Re-provisioned blank replica {Replica} of AG {Ag}", replica, name);
    }

    /// <summary>
    /// Re-join replicas that no longer know the AG. Safe when their endpoint/cert survived a restart
    /// (the common case): a single idempotent JOIN brings them back. When the crypto is also gone
    /// (truly blank PV), JOIN fails its endpoint auth — we surface an actionable event rather than
    /// silently leaving the AG under-replicated.
    /// </summary>
    private async Task ConvergeMissingReplicasAsync(
        SqlAvailabilityGroup entity, string saPassword, Services.Health.AgHealthReport health,
        string headlessService, string ns, CancellationToken ct)
    {
        var name = entity.Metadata.Name;
        var endpointName = (entity.Spec.Endpoint ?? new AgEndpointSpec()).Name;

        foreach (var replica in health.ReplicasMissingMembership)
        {
            var fqdn = $"{replica}.{headlessService}.{ns}.svc.cluster.local";
            try
            {
                await using var conn = await connectionFactory.OpenAsync(fqdn, SqlEndpoints.ContainerPort, saPassword, SqlProfile.Hadr, "master", ct);

                // Endpoint present → crypto survived → a JOIN is enough to restore membership.
                if (await agManager.EndpointExistsAsync(conn, endpointName, ct))
                {
                    await agManager.JoinAvailabilityGroupAsync(conn, name, ct);
                    await agManager.GrantCreateAnyDatabaseAsync(conn, name, ct);
                    await eventPublisher.PublishAsync(entity, "ReplicaRejoined",
                        $"Replica {replica} lost AG membership and was automatically re-joined", "Warning", ct);
                    logger.LogWarning("Re-joined replica {Replica} to AG {Ag}", replica, name);
                }
                else
                {
                    await ReprovisionBlankReplicaAsync(entity, saPassword, replica, health, headlessService, ns, ct);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Convergence re-join of replica {Replica} failed", replica);
            }
        }
    }

    /// <summary>The databases of the AG, from the watch when it is trustworthy: read, not changed.</summary>
    private async Task<List<SqlAvailabilityGroupDatabase>> DatabasesOfAsync(SqlAvailabilityGroup entity, string ns, CancellationToken ct)
        => [.. (await resourceCache.ListOrReadAsync<SqlAvailabilityGroupDatabase>(kubernetesClient, ns, ct))
            .Where(d => d.Spec.AvailabilityGroupRef.Name == entity.Metadata.Name)];

    /// <summary>The O(1) roll-up; the phase of each database is served live by the aggregated
    /// APIService and by each SqlAvailabilityGroupDatabase.</summary>
    private static AgDatabaseSummaryStatus SummaryOf(List<SqlAvailabilityGroupDatabase> databases)
    {
        var summary = new AgDatabaseSummaryStatus { Total = databases.Count };
        foreach (var database in databases)
            switch (database.Status?.Phase)
            {
                case Phases.Synchronized: summary.Synchronized++; break;
                case Phases.Synchronizing or Phases.Seeding or Phases.Adding: summary.Synchronizing++; break;
                // "NotSynchronizing" is a real phase of SqlAvailabilityGroupDatabase but was
                // in no bucket — a database that had stopped replicating simply vanished from the roll-up.
                case Phases.Suspended or Phases.NotSynchronizing: summary.Suspended++; break;
                case Phases.Failed: summary.Failed++; break;
            }
        return summary;
    }

    /// <summary>
    /// A divergence leaves openDivergences once every database of the AG has settled it
    /// (approved, or its divergent copy re-seeded). Without any SqlAvailabilityGroupDatabase, it
    /// stays: a database declared later must still be asked.
    /// </summary>
    private async Task PruneSettledDivergencesAsync(SqlAvailabilityGroup entity, List<SqlAvailabilityGroupDatabase> databases, CancellationToken ct)
    {
        if (entity.Status?.OpenDivergences is not { Count: > 0 } open || databases.Count == 0)
            return;
        foreach (var divergence in open.Where(d => databases.All(db => db.Status?.ResolvedDivergences?.Contains(d.Id) == true)).ToList())
        {
            open.Remove(divergence);
            await eventPublisher.PublishAsync(entity, "DivergenceSettled",
                $"Divergence {divergence.Id} ({divergence.From} → {divergence.To}) is settled on every database of the AG.", ct: ct);
        }
    }

    /// <summary>Whether the topology wants replica <paramref name="ordinal"/> in synchronous commit:
    /// always on Standard, else by its override, else among the first synchronousCount.</summary>
    internal static bool DesignatedSynchronous(SqlAvailabilityGroup entity, int ordinal, bool isStandard)
        => isStandard || AgTopology.DesignatedSynchronous(entity, ordinal);

    /// <summary>The AGs on their way to Quorum, kept at the Legacy floor until then.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> QuorumConverging = new();

    /// <summary>A synchronous secondary leaving for a node maintenance is made asynchronous
    /// first, and synchronous again once back (see <see cref="Services.Maintenance.EvictionVerdictPublisher"/>).
    /// Returns the report with the replicas made asynchronous: REQUIRED_SYNC follows in this pass, the
    /// writes would otherwise wait for the next one.</summary>
    private async Task<Services.Health.AgHealthReport> ReconcileMaintenanceModesAsync(SqlAvailabilityGroup entity, SharedConnection primary,
        Services.Health.AgHealthReport health, CancellationToken ct)
    {
        if (evictionVerdicts is null)
            return health;
        var name = entity.Metadata.Name;
        try
        {
            foreach (var replica in evictionVerdicts.ToReinforce(entity, health))
            {
                await Gateway.ReinforceAvailabilityModeAsync(entity, agManager, await primary.GetAsync(), name, replica, ct);
                await eventPublisher.PublishAsync(entity, "AvailabilityModeReinforced",
                    $"{replica} is synchronous-commit while the synchronous secondary is away for a node maintenance.", ct: ct);
            }
            foreach (var (replica, lower) in evictionVerdicts.ToUnreinforce(entity, health))
            {
                if (lower)
                {
                    await Gateway.EndReinforcementAsync(entity, agManager, await primary.GetAsync(), name, replica, ct);
                    await eventPublisher.PublishAsync(entity, "AvailabilityModeReinforcementEnded",
                        $"{replica} is asynchronous-commit again: the node maintenance is over.", ct: ct);
                }
                Services.Maintenance.EvictionVerdictPublisher.EndReinforcement(entity, replica);
            }
            foreach (var replica in evictionVerdicts.ToLower(entity, health))
            {
                await Gateway.LowerAvailabilityModeAsync(entity, agManager, await primary.GetAsync(), name, replica, ct);
                health = health with
                {
                    ReplicaStates = [.. health.ReplicaStates.Select(r => r.Name.Equals(replica, StringComparison.OrdinalIgnoreCase)
                        ? r with { AvailabilityMode = "ASYNCHRONOUS_COMMIT" } : r)],
                };
                await eventPublisher.PublishAsync(entity, "AvailabilityModeLowered",
                    $"{replica} is asynchronous-commit until it is back from the node maintenance: its stop does not hold the writes.", ct: ct);
            }
            foreach (var (replica, raise) in evictionVerdicts.ToRestore(entity, health))
            {
                if (raise)
                {
                    await Gateway.RestoreAvailabilityModeAsync(entity, agManager, await primary.GetAsync(), name, replica, ct);
                    await eventPublisher.PublishAsync(entity, "AvailabilityModeRestored",
                        $"{replica} is back from the node maintenance: synchronous-commit again.", ct: ct);
                }
                Services.Maintenance.EvictionVerdictPublisher.Release(entity, replica);
            }
        }
        catch (MsSqlOperator.Services.Actuation.ActionWithheldException ex)
        {
            logger.LogInformation("AG {Name}: availability mode change for a node maintenance withheld: {Reason}", name, ex.Message);
        }
        return health;
    }

    /// <summary>
    /// An AG declared Quorum whose availability modes are not there yet gets them, one replica
    /// at a time (Disruptive, through the gateway); it stays at the Legacy floor meanwhile.
    /// </summary>
    private async Task ConvergeAvailabilityModesAsync(SqlAvailabilityGroup entity, SharedConnection primary,
        Services.Health.AgHealthReport health, bool isStandard, CancellationToken ct)
    {
        var key = entity.Metadata.Uid ?? entity.Metadata.Name;
        if (isStandard || entity.Spec.Replicas.Durability != Services.Control.DurabilityProfile.Quorum)
        {
            QuorumConverging.TryRemove(key, out _);
            return;
        }
        var designated = Enumerable.Range(0, entity.Spec.Replicas.Count).Where(i => DesignatedSynchronous(entity, i, isStandard))
            .Select(i => $"{entity.Metadata.Name}-{i}").ToList();
        var (next, converged) = Services.Control.DurabilityConvergence.Plan(designated, health.ReplicaStates);
        if (converged)
        {
            if (QuorumConverging.TryRemove(key, out _))
                await eventPublisher.PublishAsync(entity, "DurabilityQuorumReached",
                    "Every synchronous replica of the topology is synchronous and healthy: the AG now runs under the Quorum floor.", ct: ct);
            return;
        }
        // Under a HADR partition the synchronous secondaries were unhealthy, which
        // counted as "not converged": an AG already at Quorum went back to the Legacy floor, RSSTC
        // 1 → 0, and the writes Quorum exists to hold back were acknowledged by the primary alone.
        // Only modes still to raise start a convergence; a loss of health is what the floor is for.
        if (!QuorumConverging.ContainsKey(key) && Services.Control.DurabilityConvergence.ModesReached(designated, health.ReplicaStates))
            return;
        QuorumConverging[key] = 0;
        if (next is null)
            return; // a replica raised earlier is still synchronizing
        await Gateway.RaiseAvailabilityModeAsync(entity, agManager, await primary.GetAsync(), entity.Metadata.Name, next, ct);
        await eventPublisher.PublishAsync(entity, "AvailabilityModeRaised",
            $"{next} is now a synchronous-commit replica, on the way to durability Quorum; the next one waits until it is synchronized.", ct: ct);
    }

    private AgTopologyConfig BuildTopology(SqlAvailabilityGroup entity, string headlessService, string ns, int endpointPort, bool isStandard)
    {
        var name = entity.Metadata.Name;
        var replicaCount = entity.Spec.Replicas.Count;
        var defaults = entity.Spec.ReplicaDefaults ?? new AgReplicaDefaultsSpec();

        // Standard: all must be SYNCHRONOUS_COMMIT, ALLOW_CONNECTIONS = NO
        var replicas = new List<AgReplicaConfig>();
        for (var i = 0; i < replicaCount; i++)
        {
            var podName = $"{name}-{i}";
            var endpointUrl = $"tcp://{podName}.{headlessService}.{ns}.svc.cluster.local:{endpointPort}";

            // Check for per-replica override
            var ov = entity.Spec.Replicas.Overrides?.FirstOrDefault(o => o.Ordinal == i);

            var availabilityMode = DesignatedSynchronous(entity, i, isStandard) ? "SYNCHRONOUS_COMMIT" : "ASYNCHRONOUS_COMMIT";

            string allowConnections;
            if (isStandard)
            {
                allowConnections = "NO"; // Standard: no readable secondaries
            }
            else
            {
                var readable = ov?.ReadableSecondary ?? defaults.ReadableSecondary;
                allowConnections = readable switch
                {
                    "No" => "NO",
                    "ReadOnly" => "READ_ONLY",
                    "All" => "ALL",
                    _ => "ALL"
                };
            }

            var seedingMode = defaults.SeedingMode.Equals("Automatic", StringComparison.OrdinalIgnoreCase)
                ? "AUTOMATIC" : "MANUAL";

            int? backupPriority = isStandard ? null : (ov?.BackupPriority ?? defaults.BackupPriority);
            int? sessionTimeout = ov?.SessionTimeout ?? defaults.SessionTimeout;

            replicas.Add(new AgReplicaConfig(
                Name: podName,
                EndpointUrl: endpointUrl,
                AvailabilityMode: availabilityMode,
                FailoverMode: "MANUAL",
                SeedingMode: seedingMode,
                AllowConnections: allowConnections,
                BackupPriority: backupPriority,
                SessionTimeout: sessionTimeout
            ));
        }

        return new AgTopologyConfig(name, headlessService, ns, endpointPort, entity.Spec.Edition, replicas, entity.Spec.BackupPreference);
    }

    /// <summary>Records the phase and the Ready condition. SplitBrainSafe is computed from
    /// <c>detectedPrimaries</c> — how many replicas the health pass found answering as PRIMARY — never
    /// from the text of a message; null when the pass checked no health, the condition is then left
    /// as it was.</summary>
    private async Task<SqlAvailabilityGroup> UpdatePhase(SqlAvailabilityGroup entity, string phase, string reason, string message, CancellationToken ct,
        int? detectedPrimaries = null)
    {
        entity.Status ??= new SqlAvailabilityGroupStatus();
        entity.Status.Phase = phase;
        entity.Status.ObservedGeneration = entity.Metadata.Generation ?? 0;

        // The build every replica is meant to run. status.primaryProductVersion says what the primary
        // actually answers with — while a rolling CU upgrade is in flight, the two differ.
        var tmpl = entity.Spec.InstanceTemplate ?? new AgInstanceTemplateSpec();
        if (SqlServerImages.TryResolve(tmpl.ImageSelection(entity.Spec.Edition), out var resolution))
        {
            entity.Status.Image = resolution.Image;
            entity.Status.CumulativeUpdate = resolution.CumulativeUpdate;
            entity.Status.BaseOs = resolution.BaseOs;
        }

        // Upsert through ConditionOps on the existing list — replacing the whole
        // array dropped conditions set elsewhere and reset their transition timestamps.
        entity.Status.Conditions ??= [];
        ConditionOps.Set(entity.Status.Conditions, "Ready", phase == "Running" ? "True" : "False", reason, message);
        // The message carries only the first warnings; a split-brain reported fourth was missed.
        if (detectedPrimaries is { } primaries)
        {
            var splitBrainSafe = primaries <= 1;
            ConditionOps.Set(entity.Status.Conditions, "SplitBrainSafe", splitBrainSafe ? "True" : "False",
                splitBrainSafe ? "NoSplitBrain" : "SplitBrainDetected",
                splitBrainSafe ? "No split-brain detected" : $"{primaries} replicas answer as PRIMARY. {message}");
        }
        return await kubernetesClient.UpdateStatusAsync(entity, ct);
    }

    private static Dictionary<string, string> BuildAgLabels(string agName) => new()
    {
        { "mssql-operator.evariops.com/ag", agName }
    };

    private static V1OwnerReference BuildOwnerRef(SqlAvailabilityGroup entity) => new()
    {
        ApiVersion = entity.ApiVersion,
        Kind = entity.Kind,
        Name = entity.Metadata.Name,
        Uid = entity.Metadata.Uid,
        Controller = true,
        BlockOwnerDeletion = true
    };

    private async Task CheckStorageReclaimPolicyAsync(SqlAvailabilityGroup entity, CancellationToken ct)
    {
        var storage = (entity.Spec.InstanceTemplate ?? new AgInstanceTemplateSpec()).Storage;
        if (storage == null) return;

        var classNames = new[] { storage.Data, storage.SysDb, storage.Log, storage.Backup, storage.CertBackups }
            .Select(v => v?.StorageClassName)
            .Where(n => n != null)
            .Distinct()
            .ToList();

        // An hour: the class of a volume is another team's object, and the event repeats no more often.
        const string check = "reclaim-policy";
        foreach (var storageClassName in classNames)
        {
            var subject = $"{MemoryKey(entity)}/{storageClassName}";
            if (settledChecks?.IsSettled(check, subject, validity: TimeSpan.FromHours(1)) == true)
                continue;
            try
            {
                var sc = await kubernetesClient.GetAsync<V1StorageClass>(storageClassName!, null, ct);
                if (sc != null && !string.Equals(sc.ReclaimPolicy, "Retain", StringComparison.OrdinalIgnoreCase))
                {
                    await eventPublisher.PublishAsync(entity, "StorageReclaimPolicyUnsafe",
                        $"StorageClass '{storageClassName}' has reclaimPolicy '{sc.ReclaimPolicy}': deleting a PVC will destroy AG data. Use reclaimPolicy=Retain for AG storage.",
                        "Warning", ct);
                }
                settledChecks?.Settle(check, subject);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Could not check reclaimPolicy of StorageClass {Sc}", storageClassName);
            }
        }
    }

    /// <summary>Applies the StatefulSet; false when the change is held back (engine upgrade awaiting
    /// approval keeps the running image; a rollout over the fleet budget waits). The AG
    /// StatefulSet is OnDelete, but the rolling-update orchestrator replaces its pods as soon as the
    /// template changes: a template change IS the start of a rollout.</summary>
    private async Task<bool> ApplyStatefulSetAsync(V1StatefulSet sts, V1StatefulSet? existing, SqlAvailabilityGroup owner, CancellationToken ct)
    {
        // A template change restarts the pods, which would load the wrong machine key.
        if (existing is not null && Services.Control.KeyFingerprints.BlocksRestarts(owner.Status?.Conditions))
        {
            await eventPublisher.PublishAsync(owner, "RestartsBlocked",
                "The StatefulSet is not updated while the machine key is not the original one (MachineKeyChanged): a restarted " +
                "replica would load the wrong key and could no longer decrypt its Service Master Key.", "Warning", ct);
            return false;
        }

        var tmpl = owner.Spec.InstanceTemplate ?? new AgInstanceTemplateSpec();
        if (!await RolloutGate.ApplyAsync(sts, existing, tmpl.ImageSelection(owner.Spec.Edition), owner.Metadata.Annotations,
                onDelete: false, owner.Status!.Conditions ??= [], owner, rolloutBudget, eventPublisher, options, ct))
            return false;

        // Storage growth is orchestrated as for a SqlInstance — every replica's PVC patched in
        // place, then the StatefulSet recreated around its pods (volumeClaimTemplates are immutable).
        // Before, any size change failed the StatefulSet apply on every pass.
        if (existing != null && await StatefulSetRecreation.ExpandVolumeClaimsAsync(kubernetesClient, logger, existing, sts, ct))
        {
            await StatefulSetRecreation.OrphanDeleteAsync(kubernetesClient, sts.Metadata.Name, sts.Metadata.NamespaceProperty,
                "the storage expansion", ct, timeProvider);
            await kubernetesClient.ApplyAsync(sts, ct);
        }
        // The selector is immutable. A StatefulSet built with the former selector (version
        // and edition included) is recreated once around its pods, which it adopts — the replicas
        // keep running, no failover.
        else if (existing != null && StatefulSetRecreation.SelectorChanged(existing, sts))
        {
            await StatefulSetRecreation.OrphanDeleteAsync(kubernetesClient, sts.Metadata.Name, sts.Metadata.NamespaceProperty,
                "the selector migration", ct, timeProvider);
            await eventPublisher.PublishAsync(owner, "StatefulSetRecreated",
                "The StatefulSet was recreated around its pods to carry the identity-only selector; the replicas kept running.", ct: ct);
            await kubernetesClient.ApplyAsync(sts, ct);
        }
        // Parallel pod management is immutable too — recreated once around the pods, one
        // AG at a time: after an upgrade every AG migrates, and each is without its StatefulSet
        // between the delete and the apply.
        else if (existing != null && StatefulSetRecreation.PodManagementPolicyChanged(existing, sts))
        {
            await StatefulSetRecreation.MigrationSlot.WaitAsync(ct);
            try
            {
                await StatefulSetRecreation.OrphanDeleteAsync(kubernetesClient, sts.Metadata.Name, sts.Metadata.NamespaceProperty,
                    "the pod management policy", ct, timeProvider);
                await kubernetesClient.ApplyAsync(sts, ct);
            }
            finally
            {
                StatefulSetRecreation.MigrationSlot.Release();
            }
            await eventPublisher.PublishAsync(owner, "StatefulSetRecreated",
                "The StatefulSet was recreated around its pods to manage them in parallel; the replicas kept running.", ct: ct);
        }
        else
            // Server-side apply — no 422 loop on immutable volumeClaimTemplates, no
            // clobbering of fields owned by other actors (webhooks, sidecar injectors).
            await kubernetesClient.EnsureAppliedAsync(sts, ct);
        return true;
    }

    /// <summary>
    /// Defence in depth for the immutability of <c>spec.replicas.count</c>. The webhook
    /// rejects the change, and a CEL rule on the CRD rejects it even when the webhook is disabled —
    /// but the reconciler is the last line: applying a new count to the StatefulSet spawns a pod on a
    /// blank PV that never joins the AG (no ADD REPLICA / JOIN is ever issued), or silently drops one
    /// — possibly the current primary, which owns the highest ordinal after a failover.
    /// </summary>
    private async Task GuardReplicaCountAsync(SqlAvailabilityGroup entity, V1StatefulSet? existing, CancellationToken ct)
    {
        var provisioned = existing?.Spec?.Replicas;
        if (provisioned is null || provisioned == entity.Spec.Replicas.Count)
            return;

        var message =
            $"spec.replicas.count ({entity.Spec.Replicas.Count}) differs from the {provisioned} replicas already " +
            "provisioned for this availability group. AG scale-out/in is not orchestrated (no ADD/REMOVE REPLICA), " +
            "so the change is refused: a new pod would come up on a blank volume outside the AG, and a removed one " +
            "would stay a phantom member. Restore the original count, or recreate the AG.";
        await eventPublisher.PublishAsync(entity, "ReplicaCountChangeRefused", message, "Warning", ct);
        // An infrastructure refusal, not a foreign child — the health check and failover of the
        // replicas that exist go on.
        throw new InvalidOperationException(message);
    }

    private async Task ApplyServiceAsync(V1Service svc, CancellationToken ct)
    {
        // SSA preserves clusterIP and third-party fields automatically.
        await kubernetesClient.EnsureAppliedAsync(svc, ct);
    }

    private async Task<string?> ResolveSaPasswordAsync(SqlAvailabilityGroup entity, string ns, CancellationToken ct) =>
        await ResolveSecretAsync(entity.Spec.SaPasswordSecretRef, ns, ct);

    // Null means "absent"; transport and auth errors propagate so the runtime backs off
    // instead of acting on a wrong value (SecretValues, like every other reader).
    private Task<string?> ResolveSecretAsync(SecretReference? secretRef, string ns, CancellationToken ct)
        => SecretValues.TryGetAsync(kubernetesClient, secretRef, ns, ct);
}
