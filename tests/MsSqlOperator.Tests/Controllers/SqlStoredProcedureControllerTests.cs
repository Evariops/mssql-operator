using k8s.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Controllers;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Services.Filters;
using MsSqlOperator.Services.GitHub;
using MsSqlOperator.Services.Metrics;
using MsSqlOperator.Services.SqlServer;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Controllers;

public class SqlStoredProcedureControllerTests
{
    private const string Definition = "CREATE PROCEDURE dbo.usp_orders AS SELECT 1";

    private readonly FakeKubernetesClient _k8s = new();
    private readonly FakeSqlStoredProcedureManager _procs = new();
    private readonly FakeSqlServerManager _servers = new() { DatabaseNames = ["AppDb"] };
    private readonly FakeTargetResolver _targets = new();
    private readonly FakeEventPublisher _events = new();
    private readonly SqlStoredProcedureController _controller;

    public SqlStoredProcedureControllerTests()
    {
        _targets.Resolved = [new(TargetKinds.Instance, "my-sql", "default", "my-sql.default.svc.cluster.local", 1433, "P@ss!", null)];
        _controller = new SqlStoredProcedureController(NullLogger<SqlStoredProcedureController>.Instance, _k8s,
            new FakeSqlConnectionFactory(), _procs, _servers, new DatabaseFilter(), new NoGitHub(), _targets,
            new FakeProcDeployerLoginManager(), _events, new OperatorMetrics());
    }

    private static SqlStoredProcedure Procedures(string strategy) => new()
    {
        Metadata = new V1ObjectMeta { Name = "procs", NamespaceProperty = "default", Generation = 1 },
        Spec = new SqlStoredProcedureSpec
        {
            Target = new TargetSelector { Instances = ["my-sql"] },
            Databases = ["AppDb"],
            Inline = [new InlineProcedureSpec { Name = "usp_orders", Schema = "dbo", Definition = Definition }],
            DeploymentOptions = new DeploymentOptionsSpec { Strategy = strategy, Transactional = false, ValidateSyntax = false },
        },
    };

    [Theory]
    [InlineData("CreateOrAlter")]
    [InlineData("DropAndCreate")]
    public async Task ReconcileAsync_ProcedureUnchangedOnBothSides_NoDdl(string strategy)
    {
        // DropAndCreate dropped and recreated every procedure on every resync, losing the
        // permissions granted on them each time. The marker now decides, whatever the strategy.
        var hash = ProcedureScript.Parse(Definition).Single().Hash;
        _procs.States["AppDb"] = [new ProcedureDeploymentState("dbo", "usp_orders", ProcedureMarker.Prefix("default/procs", hash) + "ABCDEF", "abcdef")];

        await _controller.ReconcileAsync(Procedures(strategy), CancellationToken.None);
        await _controller.ReconcileAsync(Procedures(strategy), CancellationToken.None);

        Assert.Empty(_procs.DropCalls);
        Assert.Empty(_procs.DeployCalls);
    }

    [Fact]
    public async Task ReconcileAsync_DropAndCreate_OnlyTheChangedProcedureIsDroppedAndRecreated()
    {
        _procs.States["AppDb"] = [new ProcedureDeploymentState("dbo", "usp_orders", ProcedureMarker.Prefix("default/procs", "sha256:old") + "ABCDEF", "abcdef")];

        await _controller.ReconcileAsync(Procedures("DropAndCreate"), CancellationToken.None);

        Assert.Equal([("AppDb", "dbo", "usp_orders")], _procs.DropCalls);
    }

    [Fact]
    public async Task ReconcileAsync_ProcedureHeldByAnotherSession_IsDeferredNotMarked()
    {
        // An ALTER waiting on an application lock queued every caller of the procedure
        // behind it; under LOCK_TIMEOUT it gives up in 3 s and waits for the next pass.
        _procs.Locked.Add("usp_orders");

        var result = await _controller.ReconcileAsync(Procedures("CreateOrAlter"), CancellationToken.None);

        Assert.Empty(_procs.DeployCalls);
        Assert.Empty(_procs.MarkCalls);
        Assert.Contains("ProceduresDeferred", _events.Reasons);
        Assert.True(result.RequeueAfter < TimeSpan.FromSeconds(30));
    }

    private static SqlStoredProcedure Procedures(string[] databases, params string[] names)
    {
        var entity = Procedures("CreateOrAlter");
        entity.Spec.Databases = [.. databases];
        entity.Spec.Inline = [.. names.Select(n => new InlineProcedureSpec { Name = n, Schema = "dbo", Definition = $"CREATE PROCEDURE dbo.{n} AS SELECT 1" })];
        return entity;
    }

    private static ProcedureDeploymentState Current(string name, string owner = "default/procs")
        => new("dbo", name, ProcedureMarker.Prefix(owner, ProcedureScript.Parse($"CREATE PROCEDURE dbo.{name} AS SELECT 1").Single().Hash) + "AB", "ab");

    [Fact]
    public async Task ReconcileAsync_SeveralProceduresAndDatabases_CostOneCallPerDatabase()
    {
        _servers.DatabaseNames = ["Db1", "Db2", "Db3"];
        _procs.States["Db2"] = [Current("usp_a"), Current("usp_b"), Current("usp_c")];

        var result = await _controller.ReconcileAsync(Procedures(["Db1", "Db2", "Db3"], "usp_a", "usp_b", "usp_c"), CancellationToken.None);

        Assert.Equal(1, _procs.Count("GetDeploymentStatesAsync"));
        Assert.Equal(2, _procs.Count("DeployAsync")); // Db2 is up to date
        Assert.Equal(2, _procs.Count("MarkDeployedAsync"));
        Assert.Equal(6, _procs.MarkCalls.Count);
        Assert.Equal(9, result.Entity!.Status!.DeployedProcedures);
    }

    [Fact]
    public async Task ReconcileAsync_OneProcedureHeldByAnotherSession_TheOthersAreDeployedAndMarked()
    {
        _procs.Locked.Add("usp_b");

        await _controller.ReconcileAsync(Procedures(["AppDb"], "usp_a", "usp_b", "usp_c"), CancellationToken.None);

        Assert.Equal(["usp_a", "usp_c"], _procs.MarkCalls.Select(m => m.Name));
    }

    [Fact]
    public async Task ReconcileAsync_ProcedureOfAnotherResource_IsNeverOverwritten()
    {
        // Compared without case, as SQL Server names are.
        _procs.States["AppDb"] = [Current("USP_ORDERS", owner: "default/another")];

        await _controller.ReconcileAsync(Procedures("CreateOrAlter"), CancellationToken.None);

        Assert.Empty(_procs.DeployCalls);
        Assert.Contains(_events.Calls, c => c.Reason == "DeployFailed" && c.Message.Contains("managed by SqlStoredProcedure 'default/another'"));
    }

    [Fact]
    public async Task ReconcileAsync_InvalidProcedure_DeploysNothing_AndSaysWhatSqlServerSaid()
    {
        var entity = Procedures(["AppDb"], "usp_a", "usp_b");
        entity.Spec.DeploymentOptions!.ValidateSyntax = true;
        _procs.SyntaxErrors["usp_b"] = "Incorrect syntax near 'FORM'.";

        await _controller.ReconcileAsync(entity, CancellationToken.None);

        Assert.Empty(_procs.DeployCalls);
        Assert.Contains(_events.Calls, c => c.Reason == "DeployFailed" && c.Message.Contains("usp_b") && c.Message.Contains("Incorrect syntax near 'FORM'."));
    }

    [Fact]
    public async Task ReconcileAsync_DeployedEvent_IsOnePerPassThatWroteSomething()
    {
        _targets.Resolved.Add(new(TargetKinds.Instance, "sql-2", "default", "sql-2.default.svc.cluster.local", 1433, "P@ss!", null));

        await _controller.ReconcileAsync(Procedures("CreateOrAlter"), CancellationToken.None);

        var deployed = Assert.Single(_events.Calls, c => c.Reason == "ProceduresDeployed");
        Assert.Contains("my-sql", deployed.Message);
        Assert.Contains("sql-2", deployed.Message);

        // Nothing left to write: no event every five minutes.
        _procs.States["AppDb"] = [Current("usp_orders")];
        await _controller.ReconcileAsync(Procedures("CreateOrAlter"), CancellationToken.None);
        Assert.Single(_events.Calls, c => c.Reason == "ProceduresDeployed");
    }

    private sealed class NoGitHub : IGitHubContentFetcher
    {
        public Task<string> ResolveTagToCommitShaAsync(string repository, string tag, string? token, CancellationToken ct = default)
            => throw new InvalidOperationException("no GitHub source here");
        public Task<string?> GetLatestReleaseTagAsync(string repository, string? releaseFilter, string? token, CancellationToken ct = default)
            => throw new InvalidOperationException("no GitHub source here");
        public Task<List<(string path, string content)>> FetchFilesAsync(GitHubSourceSpec source, string commitSha, string? token, CancellationToken ct = default)
            => throw new InvalidOperationException("no GitHub source here");
    }
}
