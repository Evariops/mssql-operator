using k8s;
using k8s.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Operator;
using MsSqlOperator.Services.Kubernetes;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Services;

/// <summary>Whose data a StatefulSet starts on is checked before it is applied, on every claim.</summary>
public class OwnedChildrenTests
{
    private readonly FakeKubernetesClient _k8s = new();
    private readonly FakeEventPublisher _events = new();
    private readonly FakeResourceCache _cache = new();
    private readonly SqlAvailabilityGroup _ag = new()
    {
        Kind = "SqlAvailabilityGroup",
        Metadata = new V1ObjectMeta { Name = "ag", NamespaceProperty = "default", Uid = "uid-ag" },
    };

    private static readonly V1StatefulSet Sts = new()
    {
        Metadata = new V1ObjectMeta { Name = "ag", NamespaceProperty = "default" },
        Spec = new V1StatefulSetSpec
        {
            VolumeClaimTemplates = [.. new[] { "data", "log" }.Select(t => new V1PersistentVolumeClaim { Metadata = new V1ObjectMeta { Name = t } })],
        },
    };

    private static readonly string[] Claims = ["data-ag-0", "data-ag-1", "data-ag-2", "log-ag-0", "log-ag-1", "log-ag-2"];

    private void SetClaim(string name, string? ownerKind = null, string? ownerUid = null)
    {
        var labels = new Dictionary<string, string>();
        if (ownerKind is not null) labels[OperatorLabels.OwnerKind] = ownerKind;
        if (ownerUid is not null) labels[OperatorLabels.OwnerUid] = ownerUid;
        _k8s.SetGet(name, "default", new V1PersistentVolumeClaim
        {
            Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = "default", Labels = labels },
        });
    }

    private Task GuardAsync(StatefulSetSnapshot? snapshot = null)
        => OwnedChildren.GuardExistingDataVolumesAsync(_k8s, _events, NullLogger.Instance, _ag, Sts, 3, CancellationToken.None, snapshot, _cache);

    [Fact]
    public async Task ClaimsKnownToBeOurs_AreNotRead_TheOthersAreReadByName()
    {
        foreach (var claim in Claims.Except(["log-ag-1"]))
            _cache.SetStamped("PersistentVolumeClaim", "default", claim, _ag);

        await GuardAsync();

        Assert.Equal(["log-ag-1"], _k8s.GetCalls.Select(c => c.Name));
    }

    [Fact]
    public async Task AClaimOfAnotherKindOfResource_IsRefused_ThoughTheWatchDoesNotShowIt()
    {
        SetClaim("data-ag-1", ownerKind: "SqlInstance", ownerUid: "uid-sql");

        await Assert.ThrowsAsync<ForeignChildException>(() => GuardAsync());
        Assert.Empty(_k8s.PatchCalls);
    }

    [Fact]
    public async Task ACacheEntryOfAnotherOwner_IsNotAProof()
    {
        var former = new SqlAvailabilityGroup { Kind = "SqlAvailabilityGroup", Metadata = new V1ObjectMeta { Name = "ag", Uid = "uid-former" } };
        foreach (var claim in Claims)
            _cache.SetStamped("PersistentVolumeClaim", "default", claim, former);
        SetClaim("data-ag-0", ownerKind: "SqlAvailabilityGroup", ownerUid: "uid-former");

        await GuardAsync();

        Assert.Equal(Claims, _k8s.GetCalls.Select(c => c.Name).Order());
        Assert.Contains("AdoptedExistingData", _events.Reasons);
        Assert.Single(_k8s.PatchCalls); // stamped with its new owner
    }

    [Fact]
    public async Task ClaimsAreReadAtOnce()
    {
        _cache.ChildrenKnown = false;
        var gate = _k8s.Hold(nameof(FakeKubernetesClient.GetAsync));

        var guard = GuardAsync();
        await gate.WaitForAsync(6);
        gate.Open();

        await guard;
    }

    [Fact]
    public async Task OnePass_ReadsEachObjectOnce_HoweverManyStepsNeedIt()
    {
        _cache.ChildrenKnown = false;
        foreach (var claim in Claims)
            SetClaim(claim, "SqlAvailabilityGroup", "uid-ag");
        var snapshot = new StatefulSetSnapshot(_k8s, "default", "ag");

        await GuardAsync(snapshot);
        var data = await snapshot.ClaimsAsync(snapshot.ClaimNames("data", 3), CancellationToken.None);
        Assert.Null(await snapshot.StatefulSetAsync(CancellationToken.None));
        await snapshot.StatefulSetAsync(CancellationToken.None);

        Assert.Equal(["data-ag-0", "data-ag-1", "data-ag-2"], data.Select(c => c.Metadata.Name));
        Assert.Equal(7, _k8s.GetCalls.Count);
    }

    [Fact]
    public async Task MssqlConfOfAnotherKindOfResource_IsNeverWritten()
    {
        _k8s.SetGet("ag-mssql-conf", "default", new V1ConfigMap
        {
            Metadata = new V1ObjectMeta
            {
                Name = "ag-mssql-conf",
                NamespaceProperty = "default",
                OwnerReferences = [new V1OwnerReference { Kind = "SqlInstance", Name = "ag", Uid = "uid-sql", Controller = true }],
            },
        });

        await Assert.ThrowsAsync<ForeignChildException>(() => OwnedChildren.ApplyMssqlConfAsync(_k8s, _ag, OperatorLabels.Ag, "", CancellationToken.None, _cache));

        Assert.Empty(_k8s.ApplyCalls);
    }

    [Fact]
    public async Task LegacyPdb_IsLookedForOncePerProcess_OnlyIfTheReadSucceeded()
    {
        var settled = new SettledChecks();
        Task DeleteAsync() => OwnedChildren.DeletePodDisruptionBudgetAsync(_k8s, NullLogger.Instance, _ag, CancellationToken.None, settled);
        _k8s.SetGetFailure<V1PodDisruptionBudget>("ag-pdb", "default", new HttpRequestException("timeout"));

        await DeleteAsync();
        await DeleteAsync();
        Assert.Equal(2, _k8s.GetCalls.Count);

        await OwnedChildren.DeletePodDisruptionBudgetAsync(new FakeKubernetesClient(), NullLogger.Instance, _ag, CancellationToken.None, settled);
        await DeleteAsync();
        Assert.Equal(2, _k8s.GetCalls.Count);
    }

    [Fact]
    public async Task OrphanDelete_NameNeverReleased_GivesUpAfterTenSeconds()
    {
        var clock = new FakeTimeProvider { SkipDelays = true };
        var start = clock.GetUtcNow();
        var gate = _k8s.Hold(nameof(FakeKubernetesClient.GetAsync));

        var delete = StatefulSetRecreation.OrphanDeleteAsync(_k8s, "ag", "default", "the test", CancellationToken.None, clock);
        await gate.WaitForAsync(1);
        _k8s.SetGet("ag", "default", Sts); // still terminating
        gate.Open();

        await Assert.ThrowsAsync<StatefulSetNameNotReleasedException>(() => delete);
        Assert.Equal(TimeSpan.FromSeconds(10), clock.GetUtcNow() - start);
    }
}
