using MsSqlOperator.Entities.Common;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Validators;

namespace MsSqlOperator.Tests.Validators;

/// <summary>Acceptance tests for the validator hardening: immutable fields, the sp_configure allowlist, TDE settings.</summary>
public class ValidatorHardeningTests
{
    // ── Immutability at admission ──────────────────────

    private static SqlInstance Instance(string mode = "SingleNode", string? storageClass = "fast", string size = "10Gi") => new()
    {
        Spec = new SqlInstanceSpec
        {
            Mode = mode,
            Version = "2022",
            Edition = "Developer",
            Memory = new MemorySpec { Total = "4Gi" },
            Storage = new StorageSpec { Data = new StorageVolumeSpec { Size = size, StorageClassName = storageClass } }
        }
    };

    [Fact]
    public void SqlInstance_ModeChange_Rejected()
    {
        var v = new SqlInstanceValidator();
        var result = v.Update(Instance("SingleNode"), Instance("AvailabilityGroupMember"), false);
        Assert.False(result.Valid);
        Assert.Contains("spec.mode is immutable", result.Message);
    }

    [Fact]
    public void SqlInstance_StorageClassChange_Rejected()
    {
        var v = new SqlInstanceValidator();
        var result = v.Update(Instance(storageClass: "fast"), Instance(storageClass: "slow"), false);
        Assert.False(result.Valid);
        Assert.Contains("storageClassName is immutable", result.Message);
    }

    [Fact]
    public void SqlInstance_StorageShrink_Rejected()
    {
        var v = new SqlInstanceValidator();
        var result = v.Update(Instance(size: "20Gi"), Instance(size: "10Gi"), false);
        Assert.False(result.Valid);
        Assert.Contains("cannot shrink", result.Message);
    }

    [Fact]
    public void SqlInstance_StorageGrowth_Allowed()
    {
        // Growth is orchestrated, not rejected.
        var v = new SqlInstanceValidator();
        var result = v.Update(Instance(size: "10Gi"), Instance(size: "20Gi"), false);
        Assert.True(result.Valid);
    }

    // ── A final newline is not part of a name ──────────

    [Fact]
    public void NamesEndingWithANewline_AreRefused()
    {
        // In .NET, "$" also matches before a final newline.
        var kubernetes = new MsSqlOperator.Tests.Fakes.FakeKubernetesClient();
        var database = new SqlDatabaseValidator(kubernetes, Microsoft.Extensions.Logging.Abstractions.NullLogger<SqlDatabaseValidator>.Instance);
        SqlDatabase Db(string name, string? collation = null, string? growth = null) => new()
        {
            Spec = new SqlDatabaseSpec
            {
                InstanceRef = new() { Name = "sql" },
                DatabaseName = name,
                Collation = collation,
                Files = growth is null ? null : new() { Data = new() { Growth = growth } },
            },
        };
        Assert.True(database.ValidateSpec(Db("app", "French_CI_AS", "10%")).Valid);
        Assert.False(database.ValidateSpec(Db("app\n")).Valid);
        Assert.False(database.ValidateSpec(Db("app", "French_CI_AS\n")).Valid);
        Assert.False(database.ValidateSpec(Db("app", growth: "10%\n")).Valid);

        var agDatabase = new SqlAvailabilityGroupDatabaseValidator(kubernetes, Microsoft.Extensions.Logging.Abstractions.NullLogger<SqlAvailabilityGroupDatabaseValidator>.Instance);
        Assert.False(agDatabase.ValidateSpec(new SqlAvailabilityGroupDatabase
        {
            Spec = new SqlAvailabilityGroupDatabaseSpec { AvailabilityGroupRef = new() { Name = "ag" }, DatabaseName = "app\n" },
        }).Valid);

        Assert.NotNull(PodAnnotationsValidator.Validate(new() { ["example.com/key\n"] = "x" }, "podAnnotations"));
        Assert.NotNull(PodAnnotationsValidator.Validate(new() { ["example.com\n/key"] = "x" }, "podAnnotations"));
        Assert.Null(PodAnnotationsValidator.Validate(new() { ["example.com/key"] = "x" }, "podAnnotations"));

        Assert.NotNull(TopologySpreadValidator.Validate(null, null, "pool\n", isSinglePod: false, []));
        Assert.Null(TopologySpreadValidator.Validate(null, null, "pool", isSinglePod: false, []));
        Assert.False(new SqlTdeCertificateValidator().Create(Tde(c => c.Certificate.LogicalName = "tde-cert\n"), false).Valid);
        Assert.True(new SqlAgentJobValidator().Create(Job("233000"), false).Valid);
        Assert.False(new SqlAgentJobValidator().Create(Job("233000\n"), false).Valid);
    }

    private static SqlAgentJob Job(string startTime) => new()
    {
        Spec = new SqlAgentJobSpec
        {
            Target = new TargetSelector { Instances = ["sql"] },
            Job = new JobDefinitionSpec
            {
                Name = "nightly",
                Owner = "job_owner",
                Steps = [new JobStepSpec { Name = "run", Command = "SELECT 1", Order = 1 }],
                Schedules = [new JobScheduleSpec { Name = "night", FrequencyType = "Daily", FrequencyInterval = 1, SubdayType = "Once", StartTime = startTime }],
            },
        },
    };

    [Theory]
    [InlineData("owner/repo", null, true)]
    [InlineData("owner/repo\n", null, false)]
    [InlineData("owner/repo", "0123456789abcdef0123456789abcdef01234567", true)]
    [InlineData("owner/repo", "0123456789abcdef0123456789abcdef01234567\n", false)]
    public void GitHubSource_IsExact(string repository, string? sha, bool valid)
    {
        var result = new SqlStoredProcedureValidator().Create(new SqlStoredProcedure
        {
            Spec = new SqlStoredProcedureSpec
            {
                Target = new TargetSelector { Instances = ["sql"] },
                Databases = ["app"],
                GitHub = new GitHubSourceSpec { Repository = repository, Ref = sha is null ? null : new GitHubRefSpec { Sha = sha } },
            },
        }, false);

        Assert.True(valid == result.Valid, result.Message);
    }

    // ── sp_configure allowlist ─────────────────────────

    private static SqlConfiguration Config(string advName, bool allowDangerous = false) => new()
    {
        Spec = new SqlConfigurationSpec
        {
            SpConfigure = new SpConfigureSpec
            {
                Advanced = [new AdvancedConfigParam { Name = advName, Value = 1, AllowDangerous = allowDangerous }]
            }
        }
    };

    [Fact]
    public void SpConfigure_SafeOption_Allowed()
        => Assert.True(new SqlConfigurationValidator().Create(Config("optimize for ad hoc workloads"), false).Valid);

    [Fact]
    public void SpConfigure_DangerousOption_RejectedWithoutOptIn()
    {
        var result = new SqlConfigurationValidator().Create(Config("xp_cmdshell"), false);
        Assert.False(result.Valid);
        Assert.Contains("allowDangerous", result.Message);
    }

    [Fact]
    public void SpConfigure_DangerousOption_AllowedWithOptIn()
        => Assert.True(new SqlConfigurationValidator().Create(Config("xp_cmdshell", allowDangerous: true), false).Valid);

    [Fact]
    public void SpConfigure_UnknownOption_Rejected()
    {
        var result = new SqlConfigurationValidator().Create(Config("some random knob"), false);
        Assert.False(result.Valid);
        Assert.Contains("not in the allowlist", result.Message);
    }

    // ── TDE strict facets ──────────────────────────────

    private static SqlTdeCertificate Tde(Action<SqlTdeCertificateSpec>? cfg = null)
    {
        var spec = new SqlTdeCertificateSpec
        {
            Target = new TargetSelector { Instances = ["i"] },
            Certificate = new CertificateSpec
            {
                LogicalName = "tde-cert",
                Source = new CertificateSourceSpec
                {
                    Type = "OperatorManaged",
                    OperatorManaged = new OperatorManagedCertificateSourceSpec { ExpiryDate = "2030-01-01", KeyLength = 2048 }
                }
            }
        };
        cfg?.Invoke(spec);
        return new SqlTdeCertificate { Spec = spec };
    }

    [Fact]
    public void Tde_InvalidExpiryDate_Rejected()
    {
        var result = new SqlTdeCertificateValidator().Create(
            Tde(s => s.Certificate.Source.OperatorManaged!.ExpiryDate = "banana"), false);
        Assert.False(result.Valid);
        Assert.Contains("ISO 8601", result.Message);
    }

    [Fact]
    public void Tde_InvalidKeyLength_Rejected()
    {
        var result = new SqlTdeCertificateValidator().Create(
            Tde(s => s.Certificate.Source.OperatorManaged!.KeyLength = 1024), false);
        Assert.False(result.Valid);
        Assert.Contains("keyLength", result.Message);
    }

    [Fact]
    public void Tde_NonDns1123LogicalName_Rejected()
    {
        var result = new SqlTdeCertificateValidator().Create(Tde(s => s.Certificate.LogicalName = "Tde_Cert"), false);
        Assert.False(result.Valid);
        Assert.Contains("DNS-1123", result.Message);
    }

    [Fact]
    public void Tde_LogicalNameChange_Rejected()
    {
        var v = new SqlTdeCertificateValidator();
        var result = v.Update(Tde(), Tde(s => s.Certificate.LogicalName = "other-cert"), false);
        Assert.False(result.Valid);
        Assert.Contains("logicalName is immutable", result.Message);
    }

    // ── Memory quantity parsing ───────────────────────

    [Theory]
    [InlineData("16G", 15258)]    // 16e9 / 1024^2
    [InlineData("16Gi", 16384)]
    [InlineData("1024Mi", 1024)]
    public void MemoryCalculator_ParsesKubernetesQuantities(string quantity, int expectedMb)
        => Assert.Equal(expectedMb, MemoryCalculator.ParseToMb(quantity));

    [Fact]
    public void MemoryCalculator_RejectsGarbage()
        => Assert.Throws<ArgumentException>(() => MemoryCalculator.ParseToMb("not-a-size"));

    // ── Stored procedure source rules ──────────────────

    [Fact]
    public void StoredProc_InlineAndGithub_Rejected()
    {
        var entity = new SqlStoredProcedure
        {
            Spec = new SqlStoredProcedureSpec
            {
                Target = new TargetSelector { Instances = ["i"] },
                Inline = [new InlineProcedureSpec { Name = "p", Schema = "dbo", Definition = "CREATE PROC p AS SELECT 1" }],
                GitHub = new GitHubSourceSpec { Repository = "o/r" }
            }
        };
        var result = new SqlStoredProcedureValidator().Create(entity, false);
        Assert.False(result.Valid);
        Assert.Contains("mutually exclusive", result.Message);
    }

    [Fact]
    public void StoredProc_ShortSha_Rejected()
    {
        var entity = new SqlStoredProcedure
        {
            Spec = new SqlStoredProcedureSpec
            {
                Target = new TargetSelector { Instances = ["i"] },
                GitHub = new GitHubSourceSpec { Repository = "o/r", Ref = new GitHubRefSpec { Sha = "abc123" } }
            }
        };
        var result = new SqlStoredProcedureValidator().Create(entity, false);
        Assert.False(result.Valid);
        Assert.Contains("40-hex", result.Message);
    }

    [Fact]
    public void StoredProc_DropAndCreate_WarnsThatPermissionsAreLost()
    {
        // A procedure dropped and created again loses the permissions granted on it.
        var entity = new SqlStoredProcedure
        {
            Spec = new SqlStoredProcedureSpec
            {
                Target = new TargetSelector { Instances = ["i"] },
                Inline = [new InlineProcedureSpec { Name = "p", Schema = "dbo", Definition = "CREATE PROC dbo.p AS SELECT 1" }],
                DeploymentOptions = new DeploymentOptionsSpec { Strategy = "DropAndCreate" },
            }
        };
        var result = new SqlStoredProcedureValidator().Create(entity, false);
        Assert.True(result.Valid);
        Assert.Contains(result.Warnings!, w => w.Contains("permissions", StringComparison.Ordinal));
    }
}
