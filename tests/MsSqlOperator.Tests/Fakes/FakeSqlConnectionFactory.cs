using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;
using MsSqlOperator.Services.ConnectionFactory;

namespace MsSqlOperator.Tests.Fakes;

/// <summary>Hand-written fake for <see cref="ISqlConnectionFactory"/>: returns a throwaway
/// <see cref="SqlConnection"/> per call (overridable) and records the connection parameters.</summary>
public sealed class FakeSqlConnectionFactory : FakeBase, ISqlConnectionFactory
{
    /// <summary>Every connection asked for, whichever the method. <c>Caller</c> is the component the
    /// session is named after, and with the profile it decides which pool serves the connection.</summary>
    public readonly List<(string Host, int Port, string Password, string Database, string User, SqlProfile Profile, string Caller)> Calls = [];

    /// <summary>Produce the connection per call, keyed by host. The default carries the host in
    /// <c>DataSource</c> so per-connection fakes (roles, demotion) can tell replicas apart — the
    /// failover protocol demotes one replica and promotes another in the same pass, so they MUST be
    /// distinguishable. Throw inside it to simulate an unreachable host.</summary>
    public Func<string, SqlConnection> ConnectionForHost { get; set; } = h => new SqlConnection($"Server={h}");

    public Task<SqlConnection> CreateConnectionAsync(string host, int port, string password,
        string database = "master", CancellationToken ct = default, string user = "sa", string caller = "")
        => ConnectAsync(host, port, password, database, user, SqlProfile.Default, caller, null, ct);

    /// <summary>The profile of each <see cref="OpenAsync"/> call.</summary>
    public readonly List<(string Host, SqlProfile Profile)> ProfileCalls = [];

    public Task<SqlConnection> OpenAsync(string host, int port, string password, SqlProfile profile,
        string database = "master", CancellationToken ct = default, string user = "sa", string caller = "")
        => ConnectAsync(host, port, password, database, profile == SqlProfile.Probe ? "sa" : user, profile, caller,
            () =>
            {
                ProfileCalls.Add((host, profile));
                if (profile == SqlProfile.Probe)
                    ProbeCalls.Add((host, null));
            }, ct);

    public readonly List<(string Host, string? HostNameInCertificate)> ProbeCalls = [];

    /// <summary>Hosts whose probe never completes and ignores its cancellation — a frozen server
    /// holding its TCP session open.</summary>
    public Func<string, bool> ProbeHangs { get; set; } = _ => false;

    public Task<SqlConnection> CreateProbeConnectionAsync(string host, int port, string password,
        string database = "master", CancellationToken ct = default, string? hostNameInCertificate = null, string caller = "")
        => ConnectAsync(host, port, password, database, "sa", SqlProfile.Probe, caller,
            () => ProbeCalls.Add((host, hostNameInCertificate)), ct);

    private async Task<SqlConnection> ConnectAsync(string host, int port, string password, string database, string user,
        SqlProfile profile, string caller, Action? record, CancellationToken ct,
        [CallerMemberName] string method = "")
    {
        var component = SqlConnectionFactory.ComponentOf(caller);
        var connection = await Reply([host, profile, database, user, component], () =>
        {
            Calls.Add((host, port, password, database, user, profile, component));
            record?.Invoke();
            return profile == SqlProfile.Probe && ProbeHangs(host) ? null : ConnectionForHost(host);
        }, ct, RoundTrips(profile), method);
        return connection ?? await new TaskCompletionSource<SqlConnection>().Task;
    }

    /// <summary>What a connection costs in the real factory: the open, then the <c>SELECT 1</c> of a
    /// probe or the batch of session settings of the profile, each in its own round trip.</summary>
    private static int RoundTrips(SqlProfile profile)
        => 1 + (profile == SqlProfile.Probe ? 1 : 0)
             + (SqlProfileSettings.For(profile, new SqlConnectionOptions()).SessionBatch is null ? 0 : 1);

    public string BuildConnectionString(string host, int port, string password,
        string database = "master", string? applicationIntent = null, string user = "sa", string? component = null)
        => $"Server={host},{port};Database={database};User Id={user};";
}
