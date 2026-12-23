using k8s.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Controllers;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Services.ConnectionFactory;
using MsSqlOperator.Services.Kubernetes;
using MsSqlOperator.Services.Metrics;
using MsSqlOperator.Services.SqlServer;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Controllers;

public class SqlAgentJobControllerTests
{
    private readonly FakeKubernetesClient _k8s = new();
    private readonly FakeSqlConnectionFactory _connections = new();
    private readonly FakeSqlAgentManager _agent = new();
    private readonly FakeTargetResolver _targets = new();
    private readonly FakeEventPublisher _events = new();
    private readonly TargetLimiter _limiter = new();
    private readonly SqlAgentJobController _controller;

    public SqlAgentJobControllerTests()
    {
        _controller = new SqlAgentJobController(NullLogger<SqlAgentJobController>.Instance, _k8s, _agent, new FakeSqlUserManager(),
            _connections, _targets, _events, new OperatorMetrics(), targetLimiter: _limiter, progress: new TargetProgress());
        _targets.Resolved =
        [
            new(TargetKinds.AvailabilityGroup, "ag", "default", "", 1433, "pw", 3),
            new(TargetKinds.Instance, "sql", "default", "sql.default.svc.cluster.local", 1433, "pw", null),
        ];
    }

    private static SqlAgentJob Job(string? description = null) => new()
    {
        Metadata = new V1ObjectMeta { Name = "nightly", NamespaceProperty = "default", Generation = 1 },
        Spec = new SqlAgentJobSpec
        {
            Job = new JobDefinitionSpec
            {
                Name = "nightly",
                Owner = "app",
                Description = description!,
                Steps = [new JobStepSpec { Name = "run", Order = 1, Command = "SELECT 1" }],
            },
        },
    };

    /// <summary>What msdb holds on each server once the operator wrote the job.</summary>
    private void Converged(SqlAgentJob entity) => _agent.JobOf = connection =>
    {
        var definition = SqlAgentJobController.BuildDefinition(entity.Spec.Job!, connection.DataSource.StartsWith("ag-", StringComparison.Ordinal) ? "ag" : null);
        return new AgentJobState(definition.Description, definition.Enabled, definition.Steps.Count);
    };

    [Fact]
    public async Task NothingToChange_CostsOneReadPerServer_AndNoEvent()
    {
        var entity = Job();
        Converged(entity);

        var result = await _controller.ReconcileAsync(entity, CancellationToken.None);

        Assert.Equal("Ready", result.Entity!.Status!.Phase);
        Assert.Equal(Enumerable.Repeat("SqlAgentManager.GetJobAsync", 4), _agent.Journal.Names); // 3 replicas and the instance
        Assert.Empty(_events.Calls);
    }

    [Fact]
    public async Task NewJob_IsWrittenOnEveryServer_AndToldOnce()
    {
        _agent.Job = null;

        var result = await _controller.ReconcileAsync(Job(), CancellationToken.None);

        Assert.Equal(2, result.Entity!.Status!.ConfiguredTargets);
        Assert.Equal(4, _agent.Replacements.Count);
        Assert.Equal(3, _agent.Replacements.Count(d => d.Steps[0].Name == "mssqlop-primary-guard"));
        var told = Assert.Single(_events.Calls);
        Assert.Equal("JobConfigured", told.Reason);
        Assert.Contains("SqlAvailabilityGroup/ag, SqlInstance/sql", told.Message);
    }

    [Fact]
    public async Task JobDisabledByHand_IsRepaired_WhereItWas()
    {
        var entity = Job();
        Converged(entity);
        var converged = _agent.JobOf!;
        _agent.JobOf = c => c.DataSource.StartsWith("ag-1.", StringComparison.Ordinal) ? converged(c)! with { Enabled = false } : converged(c);

        await _controller.ReconcileAsync(entity, CancellationToken.None);

        Assert.Single(_agent.Replacements);
        Assert.Contains("SqlAvailabilityGroup/ag", Assert.Single(_events.Calls).Message);
    }

    [Fact]
    public async Task JobOfADba_IsNeverOverwritten()
    {
        _agent.Job = new AgentJobState("the DBA's own", Enabled: true, StepCount: 1);

        var result = await _controller.ReconcileAsync(Job(), CancellationToken.None);

        Assert.Empty(_agent.Replacements);
        Assert.Equal("Failed", result.Entity!.Status!.Phase);
        Assert.All(_events.Calls, c => Assert.Equal("JobConfigurationFailed", c.Reason));
    }

    [Theory]
    [InlineData(20)]
    [InlineData(480)]
    [InlineData(2000)]
    public void Description_KeepsTheMarker_WithinWhatMsdbStores(int length)
    {
        var description = SqlAgentJobController.BuildDefinition(Job(new string('d', length)).Spec.Job!, null).Description;

        Assert.InRange(description.Length, 1, 512);
        Assert.StartsWith(new string('d', Math.Min(length, 480)), description);
        Assert.Matches(@" \[mssqlop:[0-9a-f]{16}\]$", description);
    }

    [Fact]
    public async Task TargetThatFailed_IsRetriedAlone()
    {
        var entity = Job();
        entity.Metadata.Uid = "uid-1";
        Converged(entity);
        _connections.ConnectionForHost = h => h.StartsWith("ag-1.", StringComparison.Ordinal) ? throw new InvalidOperationException("down") : new($"Server={h}");
        await _controller.ReconcileAsync(entity, CancellationToken.None);
        Assert.Equal("PartiallyConfigured", entity.Status!.Phase);
        _connections.ProfileCalls.Clear();

        await _controller.ReconcileAsync(entity, CancellationToken.None);

        Assert.All(_connections.ProfileCalls, c => Assert.StartsWith("ag-", c.Host));
        Assert.Equal(1, entity.Status.ConfiguredTargets); // the instance still counts

        _connections.ConnectionForHost = h => new($"Server={h}");
        await _controller.ReconcileAsync(entity, CancellationToken.None);
        Assert.Equal("Ready", entity.Status.Phase);
        _connections.ProfileCalls.Clear();

        // The pass after a complete one goes to every server: a drift is repaired as before.
        await _controller.ReconcileAsync(entity, CancellationToken.None);
        Assert.Equal(4, _connections.ProfileCalls.Count);
    }

    [Fact]
    public async Task BusyTarget_IsLeftForALaterPass_AndTheStatusStands()
    {
        var entity = Job();
        Converged(entity);
        await _controller.ReconcileAsync(entity, CancellationToken.None);
        entity.Metadata.Generation = 2;
        await using var one = await _limiter.ForTargetAsync(TargetKinds.Instance, "default", "sql", CancellationToken.None);
        await using var two = await _limiter.ForTargetAsync(TargetKinds.Instance, "default", "sql", CancellationToken.None);

        var result = await _controller.ReconcileAsync(entity, CancellationToken.None);

        Assert.Equal("Ready", entity.Status!.Phase);
        Assert.Equal(1, entity.Status.ObservedGeneration);
        Assert.InRange(result.RequeueAfter!.Value, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(7));
    }
}
