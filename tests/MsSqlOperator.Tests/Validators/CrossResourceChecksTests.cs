using k8s.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Operator.Webhooks;
using MsSqlOperator.Tests.Fakes;
using MsSqlOperator.Validators;

namespace MsSqlOperator.Tests.Validators;

/// <summary>The API calls of an admission: asked together, within the time of the webhook, and without a
/// change to what is refused.</summary>
public class CrossResourceChecksTests
{
    private const string Ns = "sql";
    private readonly FakeKubernetesClient _k8s = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<ValidationResult> CreateDatabaseAsync(CancellationToken ct) => new SqlDatabaseValidator(_k8s, NullLogger<SqlDatabaseValidator>.Instance)
        .CreateAsync(new SqlDatabase
        {
            Metadata = new V1ObjectMeta { Name = "db", NamespaceProperty = Ns, Uid = "uid" },
            Spec = new SqlDatabaseSpec { InstanceRef = new() { Name = "reporting" }, DatabaseName = "Reporting" },
        }, false, ct);

    private Task<ValidationResult> CreateAgDatabaseAsync(CancellationToken ct)
        => new SqlAvailabilityGroupDatabaseValidator(_k8s, NullLogger<SqlAvailabilityGroupDatabaseValidator>.Instance)
            .CreateAsync(new SqlAvailabilityGroupDatabase
            {
                Metadata = new V1ObjectMeta { Name = "db", NamespaceProperty = Ns, Uid = "uid" },
                Spec = new SqlAvailabilityGroupDatabaseSpec { AvailabilityGroupRef = new ResourceReference { Name = "orders" }, DatabaseName = "Orders" },
            }, false, ct);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TargetAndSiblings_AreReadTogether(bool onAg)
    {
        _k8s.SetGet("reporting", Ns, new SqlInstance());
        _k8s.SetGet("orders", Ns, new SqlAvailabilityGroup { Spec = new SqlAvailabilityGroupSpec { Edition = "Enterprise" } });
        var get = _k8s.Hold(nameof(_k8s.GetAsync));
        var list = _k8s.Hold(nameof(_k8s.ListAsync));

        var admission = onAg ? CreateAgDatabaseAsync(Ct) : CreateDatabaseAsync(Ct);
        await get.WaitForAsync(1);
        await list.WaitForAsync(1);
        get.Open();
        list.Open();

        Assert.True((await admission).Valid);
        Assert.Equal(2, _k8s.Journal.RoundTrips);
    }

    [Fact]
    public async Task ApiThatNeverAnswers_LetsTheObjectThroughWithinTheTimeOfTheWebhook()
    {
        // Past the 10 s of the webhook, failurePolicy: Fail refused what these checks let through.
        _k8s.GetHangs = true;
        _k8s.Hold(nameof(_k8s.ListAsync));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var results = await Task.WhenAll(CreateDatabaseAsync(Ct), CreateAgDatabaseAsync(Ct));

        Assert.All(results, r => Assert.True(r.Valid));
        Assert.All(results, r => Assert.Contains("could not run", Assert.Single(r.Warnings!)));
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, AdmissionBudget.Total + TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task AgThatDoesNotExist_RefusesTheDatabase_EvenWhenTheListFails()
    {
        _k8s.SetListFunc<SqlAvailabilityGroupDatabase>(() => throw new HttpRequestException("refused"));

        var result = await CreateAgDatabaseAsync(Ct);

        Assert.False(result.Valid);
        Assert.Contains("not found", result.Message);
    }

    [Fact]
    public async Task RequestAbandoned_IsNotAnAnswer()
    {
        _k8s.GetHangs = true;
        using var request = new CancellationTokenSource();

        var admission = CreateAgDatabaseAsync(request.Token);
        await request.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => admission);
    }

    [Fact]
    public async Task NamesOfAnAg_AreCheckedTogether_AndTheFirstConflictIsSaid()
    {
        _k8s.SetGet("sales", Ns, new SqlInstance());
        _k8s.SetGet("sales-ro", Ns, new SqlInstance());
        var gate = _k8s.Hold(nameof(_k8s.GetAsync));

        var check = CrossKindNameGuard.ConflictAsync(_k8s, "SqlAvailabilityGroup", "sales", Ns, Ct);
        await gate.WaitForAsync(4);
        gate.Open();

        Assert.Contains("SqlInstance with the same name", await check);
    }

    [Theory]
    [InlineData("SqlInstance", "x-headless", "SqlAvailabilityGroup", "x", "'-headless' Service")]
    [InlineData("SqlAvailabilityGroup", "x", "SqlInstance", "x-listener", "'listener' endpoint")]
    [InlineData("SqlInstance", "x", "SqlAvailabilityGroup", "x", "same name")]
    [InlineData("SqlInstance", "-ro", "SqlAvailabilityGroup", "", null)]
    public async Task NameConflicts(string kind, string name, string existingKind, string existing, string? said)
    {
        if (existingKind == "SqlInstance")
            _k8s.SetGet(existing, Ns, new SqlInstance());
        else
            _k8s.SetGet(existing, Ns, new SqlAvailabilityGroup());

        var conflict = await CrossKindNameGuard.ConflictAsync(_k8s, kind, name, Ns, Ct);

        if (said is null)
            Assert.Null(conflict);
        else
            Assert.Contains(said, conflict);
    }
}
