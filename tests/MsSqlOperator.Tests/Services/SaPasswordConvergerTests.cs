using k8s;
using k8s.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Services.Kubernetes;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Services;

public class SaPasswordConvergerTests
{
    private readonly FakeKubernetesClient _k8s = new();
    private readonly FakeSqlConnectionFactory _connFactory = new();
    private readonly FakeSqlUserManager _users = new();
    private readonly FakeTimeProvider _clock = new();
    private readonly SaPasswordConverger _converger;

    public SaPasswordConvergerTests()
    {
        _converger = new SaPasswordConverger(NullLogger<SaPasswordConverger>.Instance, _k8s, _connFactory,
            _users, new FakeEventPublisher(), _clock);
    }

    private void Pod(string name, string ip)
        => _k8s.SetGet(name, "default", new V1Pod { Metadata = new V1ObjectMeta { Name = name }, Status = new V1PodStatus { PodIP = ip } });

    [Theory]
    [InlineData(false, "sql-0", "sql.default.svc.cluster.local")]
    [InlineData(true, "sql-0", "sql-0.sql-headless.default.svc.cluster.local")]
    public async Task LoginThroughThePodIp_ValidatesTheCertificateAgainstItsName(bool availabilityGroup, string pod, string expected)
    {
        // The pod IP matches no SAN of the certificate: with Encrypt=Strict, every login
        // failed the handshake and the convergence stayed Pending forever.
        IKubernetesObject<V1ObjectMeta> owner = availabilityGroup
            ? new SqlAvailabilityGroup { Metadata = new V1ObjectMeta { Name = "sql", NamespaceProperty = "default", Uid = "u" } }
            : new SqlInstance { Metadata = new V1ObjectMeta { Name = "sql", NamespaceProperty = "default", Uid = "u" } };
        Pod(pod, "10.0.0.5");

        var outcome = await _converger.ConvergeAsync(owner, [pod], "pw", CancellationToken.None);

        Assert.Equal(SaConvergence.Converged, outcome);
        Assert.Equal([("10.0.0.5", (string?)expected)], _connFactory.ProbeCalls);
    }

    [Fact]
    public async Task Converged_IsRemembered_NoSecretReadOnEveryPass()
    {
        // One GET of the applied Secret per pass of every AG, every 10 s, for a value that does not change.
        var owner = new SqlAvailabilityGroup { Metadata = new V1ObjectMeta { Name = "sql", NamespaceProperty = "default", Uid = "u" } };
        _k8s.SetGet(SaPasswordConverger.AppliedSecretName("sql"), "default",
            new V1Secret { Data = new Dictionary<string, byte[]> { ["password"] = "pw"u8.ToArray() } });

        Assert.Equal(SaConvergence.Converged, await _converger.ConvergeAsync(owner, ["sql-0"], "pw", CancellationToken.None));
        Assert.Equal(SaConvergence.Converged, await _converger.ConvergeAsync(owner, ["sql-0"], "pw", CancellationToken.None));

        Assert.Single(_k8s.GetCalls, c => c.Type == nameof(V1Secret));
    }

    [Fact]
    public async Task RotatedSecret_IsComparedAgain()
    {
        var owner = new SqlAvailabilityGroup { Metadata = new V1ObjectMeta { Name = "sql", NamespaceProperty = "default", Uid = "u" } };
        _k8s.SetGet(SaPasswordConverger.AppliedSecretName("sql"), "default",
            new V1Secret { Data = new Dictionary<string, byte[]> { ["password"] = "pw"u8.ToArray() } });
        await _converger.ConvergeAsync(owner, ["sql-0"], "pw", CancellationToken.None);

        await _converger.ConvergeAsync(owner, ["sql-0"], "rotated", CancellationToken.None);

        Assert.Equal(2, _k8s.GetCalls.Count(c => c.Type == nameof(V1Secret) && c.Name == SaPasswordConverger.AppliedSecretName("sql")));
    }

    private static readonly SqlAvailabilityGroup Ag = new() { Metadata = new V1ObjectMeta { Name = "sql", NamespaceProperty = "default", Uid = "u" } };
    private static readonly string[] Replicas = ["sql-0", "sql-1", "sql-2"];

    /// <summary>Three replicas on the former password; <paramref name="dead"/> does not answer.</summary>
    private void ArrangeRotation(string? dead = null)
    {
        _k8s.SetGet(SaPasswordConverger.AppliedSecretName("sql"), "default",
            new V1Secret
            {
                Metadata = new V1ObjectMeta { Name = SaPasswordConverger.AppliedSecretName("sql"), NamespaceProperty = "default" },
                Data = new Dictionary<string, byte[]> { ["password"] = "former"u8.ToArray() },
            });
        for (var i = 0; i < 3; i++)
            Pod(Replicas[i], $"10.0.0.{i}");
        var refused = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
        _connFactory.ConnectionForHost = host => host == dead ? throw new TimeoutException()
            : refused.TryAdd(host, true) ? throw SqlExceptions.WithNumbers(18456) // the first try, with the new password
            : new Microsoft.Data.SqlClient.SqlConnection($"Server={host}");
    }

    [Fact]
    public async Task Rotation_ConvergesThePodsTogether_ThenRecordsThePasswordOnce()
    {
        ArrangeRotation();
        var gate = _connFactory.Hold(nameof(FakeSqlConnectionFactory.CreateProbeConnectionAsync));

        var pass = _converger.ConvergeAsync(Ag, Replicas, "rotated", CancellationToken.None);
        await gate.WaitForAsync(3); // a dead pod costs one timeout, not one after the other
        gate.Open();

        Assert.Equal(SaConvergence.Converged, await pass);
        Assert.Equal(3, _users.AlterLoginPasswordCalls.Count);
        var recorded = Assert.Single(_k8s.Updated<V1Secret>());
        Assert.Equal("rotated"u8.ToArray(), recorded.Data["password"]);
        Assert.Contains(recorded.Data, d => d.Key.StartsWith("password.", StringComparison.Ordinal) && d.Value.SequenceEqual("former"u8.ToArray()));
        Assert.Single(_k8s.GetCalls, c => c.Type == nameof(V1Secret));
    }

    [Fact]
    public async Task Rotation_APodLeftBehind_ThePasswordIsNotRecorded()
    {
        // The recorded password is the only one that opens the pod left behind.
        ArrangeRotation(dead: "10.0.0.1");

        Assert.Equal(SaConvergence.Pending, await _converger.ConvergeAsync(Ag, Replicas, "rotated", CancellationToken.None));

        Assert.Equal(2, _users.AlterLoginPasswordCalls.Count);
        Assert.Empty(_k8s.Updated<V1Secret>());
        Assert.Equal(0, _converger.Remembered);
    }

    [Fact]
    public async Task OwnersThatAreGone_AreForgotten()
    {
        for (var i = 0; i < 5; i++)
            await _converger.ConvergeAsync(new SqlInstance { Metadata = new V1ObjectMeta { Name = $"sql-{i}", NamespaceProperty = "default", Uid = $"u{i}" } },
                [], "pw", CancellationToken.None);
        Assert.Equal(5, _converger.Remembered);

        _clock.Advance(TimeSpan.FromMinutes(5));
        await _converger.ConvergeAsync(Ag, [], "pw", CancellationToken.None);

        Assert.Equal(1, _converger.Remembered);
    }
}
