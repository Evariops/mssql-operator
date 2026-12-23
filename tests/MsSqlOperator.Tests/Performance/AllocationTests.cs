using System.Text.Json;
using k8s.Models;
using MsSqlOperator.Core.State;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Operator.Client;
using MsSqlOperator.Operator.Runtime;
using MsSqlOperator.Services.Kubernetes;

namespace MsSqlOperator.Tests.Performance;

/// <summary>What the paths that run all the time may allocate: about a quarter more than what was
/// measured when the test was written (next to nothing where the budget is 200 bytes). A test that fails
/// here asks whether the new cost is wanted.</summary>
public class AllocationTests
{
    /// <summary>Bytes allocated by one run, once everything it uses is loaded and compiled.</summary>
    private static long BytesOf(Action run)
    {
        for (var i = 0; i < 50; i++)
            run();
        const int runs = 100;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < runs; i++)
            run();
        return (GC.GetAllocatedBytesForCurrentThread() - before) / runs;
    }

    private static AgSnapshot Snapshot(int databases)
        => new("sales", DateTimeOffset.UnixEpoch, "sales-0", 1,
            [.. Enumerable.Range(0, 3).Select(r => new ReplicaState($"sales-{r}", r == 0 ? "PRIMARY" : "SECONDARY", true, "HEALTHY", "SYNCHRONOUS_COMMIT"))],
            [.. Enumerable.Range(0, databases * 3).Select(i => new DatabaseState($"Db{i / 3}", $"sales-{i % 3}", "SYNCHRONIZED", false))]);

    [Fact]
    public void TwoEqualReadsOfAnAg_AreComparedForNothing()
    {
        var (before, after) = (Snapshot(100), Snapshot(100));

        Assert.InRange(BytesOf(() => AgTransitions.Diff(before, after)), 0, 200);
    }

    [Fact]
    public void AKey_GoesThroughTheQueue()
    {
        using var queue = new WorkQueue();

        Assert.InRange(BytesOf(() =>
        {
            queue.Add("db/ag");
            var key = queue.GetAsync(CancellationToken.None);
            queue.Done(key.Result, resetBackoff: true);
        }), 0, 200);
    }

    [Fact]
    public void AResource_IsReadFromAWatchEvent()
    {
        var ag = Ag();
        using var document = JsonDocument.Parse(Utf8Json.Serialize(ag));

        Assert.InRange(BytesOf(() => k8s.KubernetesJson.Deserialize<SqlAvailabilityGroup>(document.RootElement)), 1, 3_500);
    }

    [Fact]
    public void AStatefulSet_IsBuilt()
    {
        var ag = Ag();
        var builder = new StatefulSetBuilder(new AntiAffinityBuilder(), new TopologySpreadBuilder());

        Assert.InRange(BytesOf(() => builder.BuildForAg(ag, null)), 1, 29_000);
    }

    private static SqlAvailabilityGroup Ag() => new()
    {
        ApiVersion = "mssql-operator.evariops.com/v1alpha1",
        Kind = "SqlAvailabilityGroup",
        Metadata = new V1ObjectMeta { Name = "sales", NamespaceProperty = "db", Uid = "uid", Generation = 1, ResourceVersion = "42" },
        Spec = new SqlAvailabilityGroupSpec
        {
            AcceptEula = true,
            Edition = "Enterprise",
            Replicas = new AgReplicaTopologySpec { Count = 3, SynchronousCount = 2 },
            SaPasswordSecretRef = new SecretReference { Name = "sa", Key = "password" },
            InstanceTemplate = new AgInstanceTemplateSpec { Version = "2022" },
            Listener = new AgListenerSpec { Port = 1433 },
        },
        Status = new SqlAvailabilityGroupStatus { Phase = "Running", PrimaryReplica = "sales-0" },
    };
}
