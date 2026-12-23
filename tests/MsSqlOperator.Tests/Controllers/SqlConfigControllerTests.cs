using System.Text;
using k8s.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Controllers;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Operator.Abstractions;
using MsSqlOperator.Services.ConnectionFactory;
using MsSqlOperator.Services.Kubernetes;
using MsSqlOperator.Services.Metrics;
using MsSqlOperator.Services.SqlServer;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Controllers;

/// <summary>What a SqlConfiguration puts back, and on which server.</summary>
public class SqlConfigControllerTests
{
    private const string MaxMemory = "max server memory (MB)";
    private const string MaxDop = "max degree of parallelism";

    private readonly FakeKubernetesClient _k8s = new();
    private readonly FakeSqlConnectionFactory _connFactory = new();
    private readonly FakeSqlServerManager _sqlServer = new();
    private readonly FakeDatabaseMailManager _mail = new();
    private readonly FakeEventPublisher _events = new();
    private readonly FakeTimeProvider _clock = new();
    private readonly TargetLimiter _limiter = new();
    private readonly SqlConfigController _controller;

    public SqlConfigControllerTests()
    {
        _controller = new SqlConfigController(NullLogger<SqlConfigController>.Instance, _k8s, _connFactory, _sqlServer,
            _mail, new OperatorMetrics(), _events, _clock, targetLimiter: _limiter, progress: new TargetProgress(_clock));
        _k8s.SetGet("sa", "default", new V1Secret { Data = new Dictionary<string, byte[]> { ["password"] = Encoding.UTF8.GetBytes("pw") } });
    }

    private static readonly SecretReference Sa = new() { Name = "sa", Key = "password" };

    private static SqlConfiguration Config(SpConfigureSpec spConfigure, params OriginalSettingStatus[] originals) => new()
    {
        Metadata = new V1ObjectMeta { Name = "cfg", NamespaceProperty = "default", Generation = 1 },
        Spec = new SqlConfigurationSpec { SpConfigure = spConfigure },
        Status = new SqlConfigurationStatus { OriginalSettings = originals.Length == 0 ? null : [.. originals] },
    };

    private static SqlInstance Instance(string name, bool selected, MemorySpec? memory = null) => new()
    {
        Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = "default" },
        Spec = new SqlInstanceSpec
        {
            SaPasswordSecretRef = Sa,
            Memory = memory,
            ConfigurationRef = selected ? new ResourceReference { Name = "cfg" } : null,
        },
    };

    [Fact]
    public async Task RecreatedConfiguration_EmptyStatus_PutsBackWhatItsSqlRecordsSay()
    {
        // GitOps recreated the configuration (new UID, empty status). What it changed is
        // recorded in the msdb of the server: the flag it turned on goes off, the value it changed
        // returns.
        var ownership = new FakeOwnershipRegistry();
        var former = new MsSqlOperator.Services.SqlServer.ResourceOwner("SqlConfiguration", "default", "cfg", "uid-old");
        var server = _connFactory.ConnectionForHost(MsSqlOperator.Services.Kubernetes.SqlEndpoints.InstancePodFqdn("sql", "default")).DataSource;
        ownership.TraceFlags[(server, 1222)] = former;
        ownership.Settings[(server, MaxDop)] = new MsSqlOperator.Services.SqlServer.OwnedSetting(MaxDop, 0, former);
        _k8s.SetList<SqlInstance>([Instance("sql", selected: true)]);
        _sqlServer.ActiveTraceFlags = [1222];
        _sqlServer.Configured[MaxDop] = 8;
        var controller = new SqlConfigController(NullLogger<SqlConfigController>.Instance, _k8s, _connFactory, _sqlServer,
            null!, new OperatorMetrics(), new FakeEventPublisher(), ownership: ownership);
        var config = Config(new SpConfigureSpec());
        config.Metadata.Uid = "uid-new";

        await controller.ReconcileAsync(config, CancellationToken.None);

        Assert.Equal([1222], _sqlServer.DisableTraceFlagCalls);
        Assert.Contains((MaxDop, 0), _sqlServer.SpConfigureCalls);
        Assert.Empty(ownership.TraceFlags);
        Assert.Empty(ownership.Settings);
    }

    [Fact]
    public async Task DeletedConfiguration_TurnsItsFlagOff_AndForgetsItsSqlRecords()
    {
        // The finalizer turned trace flag 3226 off on the three replicas, but the
        // msdb record still named the deleted configuration as its owner.
        var ownership = new FakeOwnershipRegistry();
        var owner = new MsSqlOperator.Services.SqlServer.ResourceOwner("SqlConfiguration", "default", "cfg", "uid-1");
        var server = _connFactory.ConnectionForHost(MsSqlOperator.Services.Kubernetes.SqlEndpoints.InstancePodFqdn("sql", "default")).DataSource;
        ownership.TraceFlags[(server, 1222)] = owner;
        _k8s.SetList<SqlInstance>([Instance("sql", selected: true)]);
        _sqlServer.ActiveTraceFlags = [1222];
        var config = Config(new SpConfigureSpec());
        config.Metadata.Uid = "uid-1";
        config.Status!.ManagedTraceFlags = [new ManagedTraceFlagsStatus { Instance = "sql", Flags = [1222] }];
        var finalizer = new MsSqlOperator.Finalizers.SqlConfigurationFinalizer(
            NullLogger<MsSqlOperator.Finalizers.SqlConfigurationFinalizer>.Instance, _k8s, _connFactory, _sqlServer,
            new FakeEventPublisher(), ownership);

        await finalizer.FinalizeAsync(config, CancellationToken.None);

        Assert.Equal([1222], _sqlServer.DisableTraceFlagCalls);
        Assert.Empty(ownership.TraceFlags);
    }

    [Fact]
    public async Task OriginalsOnlyInTheStatus_AreMigratedToSql()
    {
        // A ledger written by an earlier version lived in the status only.
        var ownership = new FakeOwnershipRegistry();
        _k8s.SetList<SqlInstance>([Instance("sql", selected: true)]);
        _sqlServer.Configured[MaxDop] = 4;
        var controller = new SqlConfigController(NullLogger<SqlConfigController>.Instance, _k8s, _connFactory, _sqlServer,
            null!, new OperatorMetrics(), new FakeEventPublisher(), ownership: ownership);
        var config = Config(new SpConfigureSpec { MaxDegreeOfParallelism = 4 },
            new OriginalSettingStatus { Instance = "sql", Option = MaxDop, Value = 0 });
        config.Metadata.Uid = "uid-1";

        await controller.ReconcileAsync(config, CancellationToken.None);

        Assert.Equal(0, Assert.Single(ownership.Settings).Value.OriginalValue);
    }

    [Fact]
    public async Task OptionNowSetBySpecMemory_IsNotPutBack()
    {
        // The configuration had set max server memory (its original is in the ledger); the instance
        // then got spec.memory. Restoring the original overwrote the instance's own alignment.
        _k8s.SetList<SqlInstance>([Instance("sql", selected: true, new MemorySpec { Total = "16Gi" })]);
        _sqlServer.Configured[MaxMemory] = 14336;
        _sqlServer.Configured[MaxDop] = 0;
        var config = Config(new SpConfigureSpec { MaxServerMemoryMb = 8192, MaxDegreeOfParallelism = 4 },
            new OriginalSettingStatus { Instance = "sql", Option = MaxMemory, Value = 2147483647 });

        await _controller.ReconcileAsync(config, CancellationToken.None);

        Assert.DoesNotContain(_sqlServer.SpConfigureCalls, c => c.Name == MaxMemory);
        Assert.Contains((MaxDop, 4), _sqlServer.SpConfigureCalls);
        Assert.DoesNotContain(config.Status!.OriginalSettings ?? [], o => o.Option == MaxMemory);
    }

    [Fact]
    public async Task ValueArmedByADba_NothingIsCommitted_AndItIsSaid()
    {
        // With something of its own to commit, the operator's RECONFIGURE also committed the
        // value a DBA had armed to commit at a quiet time.
        _k8s.SetList<SqlInstance>([Instance("sql", selected: true)]);
        _sqlServer.Configured[MaxDop] = 0;
        _sqlServer.PendingByOthers = ["cost threshold for parallelism"];
        var config = Config(new SpConfigureSpec { MaxDegreeOfParallelism = 4 });

        var result = await _controller.ReconcileAsync(config, CancellationToken.None);

        Assert.Empty(_sqlServer.SpConfigureCalls);
        var blocked = result.Entity!.Status!.Conditions!.Single(c => c.Type == "ReconfigureBlocked");
        Assert.Equal("True", blocked.Status);
        Assert.Contains("sql: cost threshold for parallelism", blocked.Message);
        Assert.Equal("False", result.Entity.Status.Conditions!.Single(c => c.Type == "Applied").Status);

        _sqlServer.PendingByOthers = null;
        result = await _controller.ReconcileAsync(result.Entity, CancellationToken.None);

        Assert.Contains((MaxDop, 4), _sqlServer.SpConfigureCalls);
        Assert.Equal("False", result.Entity!.Status!.Conditions!.Single(c => c.Type == "ReconfigureBlocked").Status);
    }

    [Fact]
    public async Task ReplicaNamedLikeASqlInstance_KeepsItsOwnLedgerEntry()
    {
        // AG "sales" has a pod "sales-0"; a SqlInstance "sales-0" can live next to it. Keyed by pod
        // name, indexing the targets threw on the duplicate, and the two servers shared their entry.
        _k8s.SetList<SqlInstance>([Instance("sales-0", selected: false)]);
        _k8s.SetList<SqlAvailabilityGroup>([new SqlAvailabilityGroup
        {
            Metadata = new V1ObjectMeta { Name = "sales", NamespaceProperty = "default" },
            Spec = new SqlAvailabilityGroupSpec
            {
                Replicas = new AgReplicaTopologySpec { Count = 3 },
                SaPasswordSecretRef = Sa,
                InstanceTemplate = new AgInstanceTemplateSpec { ConfigurationRef = new ResourceReference { Name = "cfg" } },
            },
        }]);
        _sqlServer.Configured[MaxDop] = 0;
        // The SqlInstance was selected before: its original MAXDOP is owed back to it.
        var config = Config(new SpConfigureSpec { MaxDegreeOfParallelism = 4 },
            new OriginalSettingStatus { Instance = "sales-0", Option = MaxDop, Value = 8 });

        var result = await _controller.ReconcileAsync(config, CancellationToken.None);

        Assert.True(result.IsSuccess);
        // The replicas record their own originals; the SqlInstance got its value back and left the ledger.
        Assert.Equal(["sales/sales-0", "sales/sales-1", "sales/sales-2"],
            config.Status!.OriginalSettings!.Select(o => o.Instance).ToList());
        Assert.Contains(_connFactory.Calls, c => c.Host == "sales-0-0.sales-0.default.svc.cluster.local");
        Assert.Contains((MaxDop, 8), _sqlServer.SpConfigureCalls);
    }

    [Fact]
    public void LegacyEntryUnderAReplicaPodName_MovesToTheReplicaKey()
    {
        var config = new SqlConfiguration
        {
            Metadata = new V1ObjectMeta
            {
                Annotations = new Dictionary<string, string>
                {
                    [ConfigurationLedger.LegacyTraceFlagsAnnotationPrefix + "sales-0"] = "1222",
                    [ConfigurationLedger.LegacyTraceFlagsAnnotationPrefix + "solo"] = "3226",
                }
            },
        };
        var targets = new List<ConfigTarget>
        {
            new("sales", "sales-0", "h0", Sa, false, false),
            new("solo", "solo", "h1", Sa, false, false),
        };

        var ledger = ConfigurationLedger.Load(config);
        ledger.AdoptReplicaKeys(targets);

        Assert.Equal(["sales/sales-0", "solo"], ledger.Instances.Order().ToList());
        Assert.Equal([1222], ledger.TraceFlags("sales/sales-0"));
    }

    // ── What a pass costs ───────────────────────────────────────

    private static SqlAvailabilityGroup Ag(string name, Action<SqlAvailabilityGroupSpec>? configure = null)
    {
        var spec = new SqlAvailabilityGroupSpec
        {
            Replicas = new AgReplicaTopologySpec { Count = 3 },
            SaPasswordSecretRef = Sa,
            InstanceTemplate = new AgInstanceTemplateSpec { ConfigurationRef = new ResourceReference { Name = "cfg" } },
        };
        configure?.Invoke(spec);
        return new SqlAvailabilityGroup { Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = "default" }, Spec = spec };
    }

    private static string InstanceHost(string name) => $"{name}-0.{name}.default.svc.cluster.local";

    private static string? ConditionOf(SqlConfiguration config, string type) => config.Status!.Conditions?.SingleOrDefault(c => c.Type == type)?.Status;

    private async Task<ReconciliationResult<SqlConfiguration>> PassAsync(SqlConfiguration config)
    {
        config.Metadata.Uid = "uid-1";
        return await _controller.ReconcileAsync(config, CancellationToken.None);
    }

    [Fact]
    public async Task PassThatChangesNothing_ReadsTheOptionsOnce_AndWritesNothing()
    {
        _k8s.SetList<SqlInstance>([Instance("sql", selected: true)]);
        _sqlServer.Configured[MaxDop] = 0;
        _sqlServer.Configured[SpConfigure.DatabaseMail] = 0;
        var config = Config(new SpConfigureSpec { MaxDegreeOfParallelism = 4 });
        config.Spec.DatabaseMail = new DatabaseMailSpec { Enabled = true };
        await PassAsync(config);
        // One RECONFIGURE for everything the server needs.
        Assert.Equal([(MaxDop, 4), (SpConfigure.DatabaseMail, 1)], _sqlServer.SpConfigureCalls);
        Assert.Equal(1, _sqlServer.Count("ApplyConfigurationAsync"));
        Assert.Equal("ConfigurationApplied", Assert.Single(_events.Reasons));
        _sqlServer.Journal.Clear();
        _connFactory.Journal.Clear();
        _events.Calls.Clear();

        await PassAsync(config);

        Assert.Equal(1, _connFactory.Count("OpenAsync"));
        Assert.Equal(["SqlServerManager.GetConfigAsync"], _sqlServer.Journal.Names);
        Assert.Empty(_events.Calls);
    }

    [Fact]
    public async Task ValueArmedByADba_DoesNotStopTheRest_WhenDatabaseMailIsAlreadyOn()
    {
        _k8s.SetList<SqlInstance>([Instance("sql", selected: true)]);
        _sqlServer.Configured[SpConfigure.DatabaseMail] = 1;
        _sqlServer.PendingByOthers = [MaxDop];
        var config = Config(new SpConfigureSpec());
        config.Spec.DatabaseMail = new DatabaseMailSpec { Enabled = true };

        await PassAsync(config);

        Assert.Equal("Applied", config.Status!.Phase);
        Assert.Equal(1, _mail.Count("ConfigureAsync"));
    }

    [Fact]
    public async Task OptionThatNeedsARestart_IsSetOnce_AndSaidUntilTheRestart()
    {
        const string fillFactor = "fill factor (%)";
        _k8s.SetList<SqlInstance>([Instance("sql", selected: true)]);
        _sqlServer.StaticOptions.Add(fillFactor);
        _sqlServer.Configured[fillFactor] = 0;
        var config = Config(new SpConfigureSpec { Advanced = [new AdvancedConfigParam { Name = fillFactor, Value = 90 }] });

        await PassAsync(config);
        await PassAsync(config);

        Assert.Equal([(fillFactor, 90)], _sqlServer.SpConfigureCalls);
        Assert.Single(_events.Reasons, "RestartRequired");
        Assert.Equal("Option(s) waiting for a restart: fill factor (%) on sql", config.Status!.Conditions!.Single(c => c.Type == "PendingRestart").Message);

        _sqlServer.Configured[fillFactor] = 90; // restarted
        await PassAsync(config);

        Assert.Equal("False", ConditionOf(config, "PendingRestart"));
        Assert.Single(_sqlServer.SpConfigureCalls);
    }

    [Fact]
    public async Task ReplicasAreOpenedAtOnce_WithTheShortProfile()
    {
        _k8s.SetList<SqlAvailabilityGroup>([Ag("sales")]);
        _sqlServer.Configured[MaxDop] = 0;
        var opening = _connFactory.Hold("OpenAsync");

        var pass = PassAsync(Config(new SpConfigureSpec { MaxDegreeOfParallelism = 4 }));
        await opening.WaitForAsync(3);
        opening.Open();
        await pass;

        Assert.All(_connFactory.ProfileCalls, c => Assert.Equal(SqlProfile.DdlFanout, c.Profile));
        Assert.Equal(3, _sqlServer.SpConfigureCalls.Count);
    }

    [Fact]
    public async Task DeadTarget_IsRetriedAlone_AndVisitedLast()
    {
        // "a" comes first by name; it no longer delays the healthy ones once it failed.
        _k8s.SetList<SqlInstance>([Instance("a", selected: true), Instance("b", selected: true)]);
        _sqlServer.Configured[MaxDop] = 0;
        _connFactory.ConnectionForHost = h => h == InstanceHost("a") ? throw new InvalidOperationException("down") : new($"Server={h}");
        var config = Config(new SpConfigureSpec { MaxDegreeOfParallelism = 4 });

        await PassAsync(config);
        Assert.Equal("PartiallyApplied", config.Status!.Phase);
        Assert.Equal([InstanceHost("a"), InstanceHost("b")], _connFactory.ProfileCalls.Select(c => c.Host));
        _connFactory.ProfileCalls.Clear();

        await PassAsync(config); // 30 s later
        Assert.Equal([InstanceHost("a")], _connFactory.ProfileCalls.Select(c => c.Host));
        Assert.Equal(1, config.Status.AppliedInstances);
        _connFactory.ProfileCalls.Clear();

        _clock.Advance(TargetProgress.Fresh); // the healthy one is due again: a drift there is repaired
        await PassAsync(config);
        Assert.Equal([InstanceHost("b"), InstanceHost("a")], _connFactory.ProfileCalls.Select(c => c.Host));
        _connFactory.ProfileCalls.Clear();

        config.Metadata.Generation = 2;
        await PassAsync(config);
        Assert.Equal([InstanceHost("b"), InstanceHost("a")], _connFactory.ProfileCalls.Select(c => c.Host));
    }

    [Fact]
    public async Task BusyTarget_IsLeftForALaterPass_AndTheStatusStands()
    {
        _k8s.SetList<SqlInstance>([Instance("sql", selected: true)]);
        _sqlServer.Configured[MaxDop] = 0;
        var config = Config(new SpConfigureSpec { MaxDegreeOfParallelism = 4 });
        await PassAsync(config);
        await using var one = await _limiter.ForTargetAsync(TargetKinds.Instance, "default", "sql", CancellationToken.None);
        await using var two = await _limiter.ForTargetAsync(TargetKinds.Instance, "default", "sql", CancellationToken.None);
        _connFactory.Calls.Clear();

        var result = await PassAsync(config);

        Assert.Empty(_connFactory.Calls);
        Assert.InRange(result.RequeueAfter!.Value, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(7));
        Assert.Equal("Applied", config.Status!.Phase);
        Assert.Equal("True", ConditionOf(config, "Applied"));
        Assert.Equal(1, config.Status.AppliedInstances);
    }

    [Fact]
    public async Task TempDb_TakesFreeNames_InOneStatement()
    {
        // The image creates tempdev, tempdev2, tempdev3 and tempdev4: the first file added was named
        // tempdev4, and the configuration never converged.
        _k8s.SetList<SqlInstance>([Instance("sql", selected: true)]);
        _sqlServer.TempDbFiles.AddRange([new("tempdev", "/var/opt/mssql/data/tempdb.mdf", true), new("templog", "/var/opt/mssql/data/templog.ldf", false),
            new("tempdev2", "/var/opt/mssql/data/tempdb2.ndf", true), new("tempdev4", "/var/opt/mssql/data/tempdb4.ndf", true)]);
        var config = Config(new SpConfigureSpec());
        config.Spec.TempDb = new TempDbSpec { DataFiles = 6, InitialSizeMb = 64, AutoGrowthMb = 32 };

        await PassAsync(config);
        await PassAsync(config);

        var added = Assert.Single(_sqlServer.ArgsFor("AddTempDbFilesAsync"));
        Assert.Equal(["tempdev3", "tempdev5", "tempdev6"], (IEnumerable<string>)added[1]!);
        Assert.Equal([64, 32, "/var/opt/mssql/data"], added[2..]);
    }

    [Fact]
    public async Task SmtpSecret_IsReadOncePerPass_AndAMissingOneIsNotAnEmptyPassword()
    {
        _k8s.SetList<SqlAvailabilityGroup>([Ag("sales")]);
        _sqlServer.Configured[SpConfigure.DatabaseMail] = 1;
        _k8s.SetGet("smtp", "default", new V1Secret { Data = new Dictionary<string, byte[]> { ["password"] = "s3cret"u8.ToArray() } });
        MailAccountSpec Account(string name, string? secret) => new()
        {
            Name = name,
            Smtp = new SmtpSpec { Username = "relay", CredentialsSecretRef = secret is null ? null : new SecretReference { Name = secret, Key = "password" } },
        };
        var config = Config(new SpConfigureSpec());
        config.Spec.DatabaseMail = new DatabaseMailSpec { Enabled = true, Accounts = [Account("one", "smtp"), Account("two", "smtp"), Account("lost", "gone"), Account("open", null)] };

        await PassAsync(config);

        Assert.Single(_k8s.GetCalls, c => c.Name == "smtp");
        Assert.Single(_k8s.GetCalls, c => c.Name == "sa");
        Assert.Equal(3, _mail.Count("ConfigureAsync"));
        var passwords = (IReadOnlyDictionary<string, string?>)_mail.ArgsFor("ConfigureAsync").First()[3]!;
        Assert.Equal(new Dictionary<string, string?> { ["one"] = "s3cret", ["two"] = "s3cret", ["open"] = null }, passwords.ToDictionary());
    }

    [Fact]
    public async Task ConflictingConfiguration_IsRefused_OnlyWhenItSharesATarget()
    {
        _k8s.SetList<SqlInstance>([Instance("sql", selected: true)]);
        _sqlServer.Configured[MaxDop] = 0;
        var other = new SqlConfiguration
        {
            Metadata = new V1ObjectMeta { Name = "other", NamespaceProperty = "default" },
            Spec = new SqlConfigurationSpec { SpConfigure = new SpConfigureSpec { MaxDegreeOfParallelism = 8 } },
        };
        _k8s.SetList<SqlConfiguration>([other]);
        var config = Config(new SpConfigureSpec { MaxDegreeOfParallelism = 4 });

        await PassAsync(config);
        Assert.Equal("Applied", config.Status!.Phase);

        var shared = Instance("sql", selected: true);
        shared.Metadata.Labels = new Dictionary<string, string> { ["tier"] = "gold" };
        _k8s.SetList<SqlInstance>([shared]);
        other.Spec.TargetMatchLabels = new() { ["tier"] = "gold" };
        await PassAsync(config);
        Assert.Equal(Phases.Conflict, config.Status.Phase);

        // The two agree: nothing to refuse.
        other.Spec.SpConfigure.MaxDegreeOfParallelism = 4;
        await PassAsync(config);
        Assert.Equal("Applied", config.Status.Phase);
    }

    // ── Finalizer ───────────────────────────────────────────────

    [Fact]
    public async Task DeletedConfiguration_RestoresTheServersThatAnswer_AndComesBackForTheOthers()
    {
        _k8s.SetList<SqlAvailabilityGroup>([Ag("sales")]);
        _sqlServer.Configured[MaxDop] = 4;
        var down = true;
        _connFactory.ConnectionForHost = h => down && h.StartsWith("sales-0.", StringComparison.Ordinal) ? throw new InvalidOperationException("down") : new($"Server={h}");
        var config = Config(new SpConfigureSpec(), [.. Enumerable.Range(0, 3).Select(i => new OriginalSettingStatus { Instance = $"sales/sales-{i}", Option = MaxDop, Value = 0 })]);
        var finalizer = new MsSqlOperator.Finalizers.SqlConfigurationFinalizer(
            NullLogger<MsSqlOperator.Finalizers.SqlConfigurationFinalizer>.Instance, _k8s, _connFactory, _sqlServer, _events, targetLimiter: _limiter);

        var result = await finalizer.FinalizeAsync(config, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Contains("sales/sales-0: down", result.ErrorMessage);
        Assert.Equal(2, _sqlServer.SpConfigureCalls.Count);
        Assert.All(_connFactory.ProfileCalls, c => Assert.Equal(SqlProfile.DdlFanout, c.Profile));
        Assert.Single(_k8s.GetCalls, c => c.Name == "sa");
        Assert.Equal(["sales/sales-0"], config.Status!.OriginalSettings!.Select(o => o.Instance));

        down = false;
        _connFactory.ProfileCalls.Clear();
        result = await finalizer.FinalizeAsync(config, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.StartsWith("sales-0.", Assert.Single(_connFactory.ProfileCalls).Host);
        Assert.Equal(3, _sqlServer.SpConfigureCalls.Count);
    }

    [Fact]
    public async Task DeletedConfiguration_BusyTarget_WaitsWithoutTouchingIt()
    {
        _k8s.SetList<SqlInstance>([Instance("sql", selected: true)]);
        _sqlServer.Configured[MaxDop] = 4;
        await using var one = await _limiter.ForTargetAsync(TargetKinds.Instance, "default", "sql", CancellationToken.None);
        await using var two = await _limiter.ForTargetAsync(TargetKinds.Instance, "default", "sql", CancellationToken.None);
        var config = Config(new SpConfigureSpec(), new OriginalSettingStatus { Instance = "sql", Option = MaxDop, Value = 0 });
        config.Metadata.Annotations = new Dictionary<string, string> { ["mssql-operator.evariops.com/force-finalize"] = "true" };
        var finalizer = new MsSqlOperator.Finalizers.SqlConfigurationFinalizer(
            NullLogger<MsSqlOperator.Finalizers.SqlConfigurationFinalizer>.Instance, _k8s, _connFactory, _sqlServer, _events, targetLimiter: _limiter);

        var result = await finalizer.FinalizeAsync(config, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Empty(_connFactory.Calls);
        Assert.Single(config.Status!.OriginalSettings!);
    }
}
