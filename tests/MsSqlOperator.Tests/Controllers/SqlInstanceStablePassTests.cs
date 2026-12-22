using k8s.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Controllers;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Operator;
using MsSqlOperator.Services.ConnectionFactory;
using MsSqlOperator.Services.Kubernetes;
using MsSqlOperator.Services.SqlServer;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Controllers;

/// <summary>What an instance that serves and has not changed costs, once a minute, for ever; and what
/// it must still notice.</summary>
public class SqlInstanceStablePassTests
{
    private const string PodHost = "test-sql-0.test-sql.default.svc.cluster.local";

    private readonly FakeKubernetesClient _k8s = new();
    private readonly FakeStatefulSetBuilder _sts = new();
    private readonly FakeEventPublisher _events = new();
    private readonly FakeSqlConnectionFactory _connections = new();
    private readonly FakeSqlServerManager _server = new();
    private readonly FakeServiceMasterKeyManager _smk = new();
    private readonly FakeSqlInstanceProbe _probe = new();
    private readonly FakeResourceCache _cache = new();
    private readonly FakeTimeProvider _clock = new();
    private readonly SqlInstanceController _controller;

    private readonly SqlInstance _instance = new()
    {
        ApiVersion = "mssql-operator.evariops.com/v1alpha1",
        Kind = "SqlInstance",
        Metadata = new V1ObjectMeta { Name = "test-sql", NamespaceProperty = "default", Uid = "uid-1", Generation = 1 },
        Spec = new SqlInstanceSpec
        {
            Mode = "SingleNode",
            Version = "2022",
            AcceptEula = true,
            Edition = "Developer",
            SaPasswordSecretRef = new SecretReference { Name = "sa-secret", Key = "password" },
            SmkBackupPasswordSecretRef = new SecretReference { Name = "smk-secret", Key = "password" },
        },
    };

    public SqlInstanceStablePassTests()
    {
        _controller = new SqlInstanceController(
            NullLogger<SqlInstanceController>.Instance, _k8s, _sts, new FakeServiceBuilder(), _events,
            new FakeCiliumNetworkPolicyBuilder(), new FakeMssqlConfBuilder(), new FakeMachineKeyManager(), _connections, _server, _smk,
            new FakeFullTextManager(), new FakeSaPasswordConverger(), new FakeRolloutBudget(), new MsSqlOperator.Operator.Registration.OperatorOptions(),
            new MsSqlOperator.Services.Metrics.OperatorMetrics(), _clock,
            resourceCache: _cache, settledChecks: new SettledChecks(_clock), sqlInstanceProbe: _probe);

        var password = new V1Secret { Data = new Dictionary<string, byte[]> { ["password"] = "P@ssw0rd!"u8.ToArray() } };
        _k8s.SetGet("sa-secret", "default", password);
        _k8s.SetGet("smk-secret", "default", password);
        _sts.Result = StatefulSet();
        _k8s.SetGet("test-sql", "default", StatefulSet());
        _k8s.SetGet("test-sql-0", "default", Pod("pod-1"));
        _cache.Set<SqlConfiguration>();
        _cache.SetStamped("ConfigMap", "default", "test-sql-mssql-conf", _instance);
        _cache.SetStamped("PersistentVolumeClaim", "default", "data-test-sql-0", _instance);
    }

    private static V1StatefulSet StatefulSet() => new()
    {
        Metadata = new V1ObjectMeta { Name = "test-sql", NamespaceProperty = "default" },
        Spec = new V1StatefulSetSpec { VolumeClaimTemplates = [new V1PersistentVolumeClaim { Metadata = new V1ObjectMeta { Name = "data" } }] },
    };

    private static V1Pod Pod(string uid) => new()
    {
        Metadata = new V1ObjectMeta { Name = "test-sql-0", NamespaceProperty = "default", Uid = uid },
        Status = new V1PodStatus { Conditions = [new V1PodCondition { Type = "Ready", Status = "True" }] },
    };

    private async Task<SqlInstanceStatus> PassAsync()
        => (await _controller.ReconcileAsync(_instance, CancellationToken.None)).Entity!.Status!;

    /// <summary>The next pass alone: what the first one did only once is behind it.</summary>
    private async Task<SqlInstanceStatus> StablePassAsync()
    {
        await PassAsync();
        _k8s.GetCalls.Clear();
        _k8s.ListCalls.Clear();
        _connections.Calls.Clear();
        _k8s.EnsureAppliedCalls.Clear();
        _k8s.ApplyCalls.Clear();
        _smk.BackupCalls.Clear();
        return await PassAsync();
    }

    [Fact]
    public async Task StablePass_ReadsEachObjectOnce_AndOpensOneConnection()
    {
        var status = await StablePassAsync();

        Assert.Equal("Running", status.Phase);
        // The machine key manager is a fake here: the real one reads its Secret too.
        Assert.Equal(["sa-secret", "test-sql", "test-sql-0"], _k8s.GetCalls.Select(c => c.Name));
        Assert.Empty(_k8s.ListCalls);
        // Every child goes through the apply the client skips when nothing changed.
        Assert.Equal(_k8s.ApplyCalls, _k8s.EnsureAppliedCalls);
        Assert.Equal(["V1ConfigMap", "V1Service", "V1StatefulSet"], _k8s.EnsureAppliedCalls.Select(c => c.GetType().Name).Order());
        var connection = Assert.Single(_connections.Calls);
        Assert.Equal(("test-sql.default.svc.cluster.local", SqlProfile.Probe), (connection.Host, connection.Profile));
    }

    [Fact]
    public async Task WithoutCacheNorMemory_EveryPassChecksAgain()
    {
        var controller = new SqlInstanceController(
            NullLogger<SqlInstanceController>.Instance, _k8s, _sts, new FakeServiceBuilder(), _events,
            new FakeCiliumNetworkPolicyBuilder(), new FakeMssqlConfBuilder(), new FakeMachineKeyManager(), _connections, _server, _smk,
            new FakeFullTextManager(), new FakeSaPasswordConverger(), new FakeRolloutBudget(), new MsSqlOperator.Operator.Registration.OperatorOptions(),
            new MsSqlOperator.Services.Metrics.OperatorMetrics(), _clock, sqlInstanceProbe: _probe);
        await controller.ReconcileAsync(_instance, CancellationToken.None);
        _k8s.GetCalls.Clear();

        await controller.ReconcileAsync(_instance, CancellationToken.None);

        Assert.Contains(_k8s.GetCalls, c => c.Name == "data-test-sql-0");
        Assert.Contains(_k8s.GetCalls, c => c.Name == "test-sql-mssql-conf");
        Assert.Contains(_k8s.GetCalls, c => c.Name == "test-sql-pdb");
        Assert.Contains(_k8s.GetCalls, c => c.Name == "test-sql-smk-backup");
        Assert.Contains(_k8s.ListCalls, c => c.Type == nameof(SqlConfiguration));
    }

    [Fact]
    public async Task MissingStatefulSet_IsApplied_WhateverWasAppliedBefore()
    {
        _k8s.SetGet<V1StatefulSet>("test-sql", "default", null);

        await PassAsync();

        Assert.Single(_k8s.Applied<V1StatefulSet>());
        Assert.Empty(_k8s.EnsureAppliedCalls.OfType<V1StatefulSet>());
    }

    [Fact]
    public async Task LegacySaPasswordHash_IsRemovedFromTheLiveStatefulSet()
    {
        var live = StatefulSet();
        live.Metadata.Annotations = new Dictionary<string, string> { ["mssql-operator.evariops.com/sa-password-hash"] = "abc" };
        _k8s.SetGet("test-sql", "default", live);

        await PassAsync();

        Assert.Single(_k8s.PatchCalls, c => c.Entity is V1StatefulSet);
    }

    // ── Memory ───────────────────────────────────────────────────

    private void AskForMemory(string? minMemory = null)
        => _instance.Spec.Memory = new MemorySpec { Total = "4Gi", MinMemory = minMemory };

    private int MaxMb => MemoryCalculator.CalculateSqlMaxMemoryMb(_instance.Spec.Memory!, null);

    [Fact]
    public async Task MemoryWithoutAFloor_IsAligned_ThoughTheEngineRunsTheFloorAt16()
    {
        AskForMemory();
        _probe.Facts = _probe.Facts with { MaxServerMemoryMb = MaxMb, MinServerMemoryMb = 16 };

        var status = await StablePassAsync();

        Assert.DoesNotContain("MemoryConfigured", _events.Reasons);
        Assert.Empty(_server.SpConfigureCalls);
        Assert.Single(_connections.Calls); // the probe: nothing to write
        Assert.True(status.Memory!.Aligned);
        Assert.Equal(16, _probe.Facts.MinServerMemoryMb);
        Assert.Equal(2, _k8s.UpdateStatusCalls.Count); // one per pass
    }

    [Fact]
    public async Task MemoryToAlign_IsWrittenOnAShortConnectionToThePod()
    {
        AskForMemory(minMemory: "1Gi");

        var status = await PassAsync();

        Assert.Equal([("max server memory (MB)", MaxMb), ("min server memory (MB)", 1024)], _server.SpConfigureCalls);
        Assert.Contains((PodHost, SqlProfile.Ddl), _connections.ProfileCalls);
        Assert.DoesNotContain(_connections.Calls, c => c.Profile == SqlProfile.Default);
        Assert.Contains("MemoryConfigured", _events.Reasons);
        Assert.Contains(status.Conditions!, c => c is { Type: "MemoryAligned", Status: "True" });
    }

    [Fact]
    public async Task StateThatCannotBeRead_DoesNotMakeAServingInstanceUnready()
    {
        AskForMemory();
        _probe.FactsThrow = new TimeoutException();
        _server.Configured["max server memory (MB)"] = MaxMb;
        _server.Configured["min server memory (MB)"] = 16;

        var status = await PassAsync();

        Assert.Equal(("Running", "16.0.4175.1"), (status.Phase, status.ProductVersion));
        Assert.Equal(1, _server.Count(nameof(ISqlServerManager.GetCurrentConfigAsync))); // read where it is written
        Assert.Empty(_server.SpConfigureCalls);
        Assert.True(status.Memory!.Aligned);
    }

    // ── Service Master Key ───────────────────────────────────────

    [Fact]
    public async Task KeyBackup_IsLookedAtAgain_WhenTheKeyOrThePodChanges_AndEveryHour()
    {
        _smk.SmkModifyDate = _probe.Facts.SmkModifiedAt;
        int Checks() => _k8s.GetCalls.Count(c => c.Name == "test-sql-smk-backup");

        await PassAsync();
        Assert.Equal((1, 1), (Checks(), _smk.BackupCalls.Count));
        await PassAsync();
        Assert.Equal(1, Checks());

        _k8s.SetGet("test-sql-0", "default", Pod("pod-2"));
        await PassAsync();
        Assert.Equal(2, Checks());

        var regenerated = _probe.Facts.SmkModifiedAt!.Value.AddDays(3);
        _probe.Facts = _probe.Facts with { SmkModifiedAt = regenerated };
        _smk.SmkModifyDate = regenerated;
        await PassAsync();
        Assert.Equal(3, Checks());

        await PassAsync();
        Assert.Equal(3, Checks());
        _clock.Advance(TimeSpan.FromMinutes(61)); // the Secret may have been deleted by hand
        await PassAsync();
        Assert.Equal(4, Checks());
        Assert.All(_connections.Calls.Where(c => c.Host == PodHost), c => Assert.Equal(SqlProfile.LongRunning, c.Profile));
    }

    [Fact]
    public async Task FailedKeyBackup_IsRetriedByTheNextPass()
    {
        _smk.BackupThrows = new InvalidOperationException("no space");
        var status = await PassAsync();
        Assert.Contains(status.Conditions!, c => c is { Type: "SmkBackupSucceeded", Status: "False" });

        _smk.BackupThrows = null;
        status = await PassAsync();

        Assert.Equal(2, _smk.BackupCalls.Count);
        Assert.Contains(status.Conditions!, c => c is { Type: "SmkBackupSucceeded", Status: "True" });
    }
}
