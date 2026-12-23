using k8s.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Operator.Registration;
using MsSqlOperator.Services.Control;
using MsSqlOperator.Services.Kubernetes;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Services;

public class KeyFingerprintsTests
{
    private const string Record = "instance-sql";
    private static readonly string Original = new('1', 64);

    private readonly FakeKubernetesClient _k8s = new() { StoreWrites = true };
    private readonly FakeTimeProvider _clock = new();
    private readonly KeyFingerprints _fingerprints;
    private readonly SqlInstance _owner = new()
    {
        ApiVersion = "mssql-operator.evariops.com/v1alpha1",
        Kind = "SqlInstance",
        Metadata = new V1ObjectMeta { Name = "sql", NamespaceProperty = "default", Uid = "uid-1" },
    };

    public KeyFingerprintsTests()
        => _fingerprints = new KeyFingerprints(new ControlRegistry(_k8s, new OperatorEpoch(_k8s, "ops")), new OperatorOptions(),
            NullLogger<KeyFingerprints>.Instance, new SettledChecks(_clock));

    private int RecordReads => _k8s.GetCalls.Count(c => c.Name == Record);

    private Task RecordAsync(string sha256) => _fingerprints.RecordAsync(_owner, Record, sha256, _clock.GetUtcNow().UtcDateTime, CancellationToken.None);

    [Fact]
    public async Task RecordedFingerprint_IsNotReadBackByEveryPass_ButADeletedRecordComesBack()
    {
        await RecordAsync(Original);
        var reads = RecordReads;
        await RecordAsync(Original);
        Assert.Equal(reads, RecordReads);

        _k8s.SetGet<SqlControlRecord>(Record, "default", null);
        _clock.Advance(TimeSpan.FromMinutes(11));
        await RecordAsync(Original);

        Assert.Equal(Original, await _fingerprints.RecordedAsync(_owner, Record, CancellationToken.None));
    }

    [Fact]
    public async Task AnotherFingerprint_IsCheckedAgainstTheRecord_AndNeverReplacesIt()
    {
        await RecordAsync(Original);
        var reads = RecordReads;

        await RecordAsync(new string('2', 64));

        Assert.True(RecordReads > reads);
        Assert.Equal(Original, await _fingerprints.RecordedAsync(_owner, Record, CancellationToken.None));
    }
}
