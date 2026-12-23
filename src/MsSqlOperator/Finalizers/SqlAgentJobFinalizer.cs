using MsSqlOperator.Services.Actuation;
using MsSqlOperator.Operator.Abstractions;
using MsSqlOperator.Operator.Client;
using Microsoft.Extensions.Logging;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Services.ConnectionFactory;
using MsSqlOperator.Services.SqlServer;
using MsSqlOperator.Services.Kubernetes;

namespace MsSqlOperator.Finalizers;

public class SqlAgentJobFinalizer(
    ILogger<SqlAgentJobFinalizer> logger,
    IKubernetesClient kubernetesClient,
    ISqlConnectionFactory connectionFactory,
    ISqlAgentManager sqlAgentManager,
    ITargetResolver targetResolver,
    IEventPublisher eventPublisher,
    MsSqlOperator.Services.Actuation.ActuationGateway? gateway = null,
    TargetLimiter? targetLimiter = null) : IEntityFinalizer<SqlAgentJob>
{
    /// <summary>The way to a disruptive or destructive action.</summary>
    private MsSqlOperator.Services.Actuation.ActuationGateway Gateway => gateway ?? MsSqlOperator.Services.Actuation.ActuationGateway.Default;

    public string Identifier => "mssql-operator.evariops.com/sqlagentjob-finalizer";

    /// <summary>Type-name-derived identifier emitted by pre-F4 operator versions.</summary>
    public IReadOnlyList<string> LegacyIdentifiers => ["sqlagentjobfinalizer.finalizers.mssql-operator.evariops.com"];

    public async Task<ReconciliationResult<SqlAgentJob>> FinalizeAsync(SqlAgentJob entity, CancellationToken ct)
    {
        logger.LogInformation("Finalizing SqlAgentJob {Name}", entity.Metadata.Name);

        var job = entity.Spec.Job;
        if (job == null) return ReconciliationResult<SqlAgentJob>.Success(entity);

        var ns = entity.Metadata.NamespaceProperty;
        var resolvedTargets = await targetResolver.ResolveAsync(entity.Spec.Target, ns, ct);

        var busy = new List<string>();

        foreach (var target in resolvedTargets)
        {
            try
            {
                await using var slot = await targetLimiter.TryForTargetAsync(target.Kind, target.Namespace, target.Name, ct);
                if (slot is null)
                {
                    busy.Add($"{target.Kind}/{target.Name}");
                    continue;
                }
                if (target.IsAvailabilityGroup)
                {
                    // The job lives in the msdb of every replica (it is not replicated). A
                    // replica that cannot be reached (node lost, pod pending) does not hold the
                    // deletion back: its copy is reported, as the unreachable primary was before.
                    // Opened together: a silent one costs its own retries, not those of the others too.
                    // The retries stay — nothing comes back later for a replica missed here.
                    var replicas = await Task.WhenAll((await TargetConnections.EveryServerAsync(target, kubernetesClient, ct))
                        .Select(server => OpenReplicaAsync(server.Host, server.Port, server.ReplicaName, target, ct)));
                    try
                    {
                        foreach (var (replica, conn, error) in replicas)
                        {
                            if (conn is not null)
                            {
                                await DeleteIfOperatorManagedAsync(entity, conn, job.Name, target, ct);
                                continue;
                            }

                            logger.LogWarning("Replica {Replica} unreachable while deleting SQL Agent job {JobName}: {Error}", replica, job.Name, error);
                            await eventPublisher.PublishAsync(entity, "SqlArtifactsOrphaned",
                                $"Replica {replica} of {target.Kind}/{target.Name} is not reachable; SQL Agent job '{job.Name}' may remain in its msdb", "Warning", ct);
                        }
                    }
                    finally
                    {
                        foreach (var (_, conn, _) in replicas)
                            if (conn is not null)
                                await conn.DisposeAsync();
                    }
                }
                else
                {
                    await using var conn = await connectionFactory.OpenAsync(target.Host, target.Port, target.SaPassword, SqlProfile.Ddl, "master", ct);
                    if (!await DeleteIfOperatorManagedAsync(entity, conn, job.Name, target, ct))
                        continue;
                }

                logger.LogInformation("Deleted SQL Agent job {JobName} on {Kind}/{Target}", job.Name, target.Kind, target.Name);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Error deleting SQL Agent job {JobName} on {Kind}/{Target}", job.Name, target.Kind, target.Name);
                var forceFinalize = entity.Metadata.Annotations?.TryGetValue("mssql-operator.evariops.com/force-finalize", out var forceVal) == true
                                    && forceVal == "true";
                if (!forceFinalize)
                    return ReconciliationResult<SqlAgentJob>.Failure(entity, $"Finalization failed on {target.Kind}/{target.Name}: {ex.Message}");
            }
        }

        return busy.Count == 0
            ? ReconciliationResult<SqlAgentJob>.Success(entity)
            : ReconciliationResult<SqlAgentJob>.Failure(entity, $"Finalization waits for {string.Join(", ", busy)}, busy with other resources");
    }

    private async Task<(string? Replica, Microsoft.Data.SqlClient.SqlConnection? Connection, string? Error)> OpenReplicaAsync(
        string host, int port, string? replica, Entities.Common.ResolvedTarget target, CancellationToken ct)
    {
        try
        {
            return (replica, await connectionFactory.OpenAsync(host, port, target.SaPassword, SqlProfile.Ddl, "master", ct), null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return (replica, null, ex.Message);
        }
    }

    /// <summary>
    /// Drops the msdb job only when the operator created it: the marker
    /// <c>[mssqlop:…]</c> in the description is the proof of ownership. A job of the same name that a
    /// DBA created — the case of a CR that never converged and was deleted to be re-made — must
    /// survive the deletion of the CR, not be silently destroyed with it.
    /// </summary>
    private async Task<bool> DeleteIfOperatorManagedAsync(
        SqlAgentJob entity, Microsoft.Data.SqlClient.SqlConnection conn, string jobName,
        Entities.Common.ResolvedTarget target, CancellationToken ct)
    {
        if (await sqlAgentManager.GetJobAsync(conn, jobName, ct) is not { } existing)
            return true; // nothing there: deleting is a no-op (and DeleteJobAsync is idempotent)

        if (!Controllers.SqlAgentJobController.IsOperatorManaged(existing.Description))
        {
            logger.LogWarning(
                "SQL Agent job {JobName} on {Kind}/{Target} was not created by the operator (no [mssqlop:…] marker); leaving it in msdb",
                jobName, target.Kind, target.Name);
            await eventPublisher.PublishAsync(entity, "CleanupSkippedNotOwned",
                $"SQL Agent job '{jobName}' on {target.Kind}/{target.Name} was not created by the operator; it is left untouched.",
                ct: ct);
            return false;
        }

        await Gateway.DeleteJobAsync(entity, sqlAgentManager, conn, jobName, conn.DataSource, ActuationIntent.ResourceDeletion, ct);
        return true;
    }
}
