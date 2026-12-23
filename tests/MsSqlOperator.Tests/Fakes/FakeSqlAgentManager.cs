using Microsoft.Data.SqlClient;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.Tests.Fakes;

/// <summary>Hand-written fake for <see cref="ISqlAgentManager"/>: every job carries the operator's
/// marker unless told otherwise, and deletions are recorded per server (connection DataSource).</summary>
public sealed class FakeSqlAgentManager : FakeBase, ISqlAgentManager
{
    public readonly List<(string Host, string Job)> DeleteJobCalls = [];

    /// <summary>The job of every server, or null when it does not exist; <see cref="JobOf"/> tells the
    /// servers apart.</summary>
    public AgentJobState? Job { get; set; } = new("nightly [mssqlop:0123456789abcdef]", Enabled: true, StepCount: 1);
    public Func<SqlConnection, AgentJobState?>? JobOf { get; set; }

    /// <summary>Makes DeleteJobAsync fail on the connections it returns true for.</summary>
    public Func<SqlConnection, bool>? DeleteFails { get; set; }

    public Task<Guid?> GetJobIdAsync(SqlConnection connection, string jobName, CancellationToken ct = default)
        => Reply([connection, jobName], () => JobId, ct);
    public Task<AgentJobState?> GetJobAsync(SqlConnection connection, string jobName, CancellationToken ct = default)
        => Reply([connection, jobName], () => JobOf is null ? Job : JobOf(connection), ct);

    public Task DeleteJobAsync(SqlConnection connection, string jobName, CancellationToken ct = default)
        => Reply([connection, jobName], () =>
        {
            if (DeleteFails?.Invoke(connection) == true)
                throw new InvalidOperationException("fake: sp_delete_job failed");
            DeleteJobCalls.Add((connection.DataSource, jobName));
        }, ct);

    public Task<(DateTime? lastRun, string? lastStatus, DateTime? nextRun)?> GetJobStatusAsync(SqlConnection connection, string jobName, CancellationToken ct = default)
        => Reply<(DateTime? lastRun, string? lastStatus, DateTime? nextRun)?>([connection, jobName], () => null, ct);

    /// <summary>Id the job exists under in msdb, or null when it does not exist.</summary>
    public Guid? JobId { get; set; }

    public readonly List<JobDefinition> Replacements = [];
    public Task ReplaceJobDefinitionAsync(SqlConnection connection, JobDefinition definition, CancellationToken ct = default)
        => Reply([connection, definition], () => Replacements.Add(definition), ct);
}
