using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MsSqlOperator.Services.ConnectionFactory;

public class SqlConnectionOptions
{
    /// <summary>Optional | Mandatory | Strict. Defaults to Mandatory (encrypted, but server cert trusted — see TrustServerCertificate).</summary>
    public string Encrypt { get; set; } = "Mandatory";

    /// <summary>
    /// When true, the server certificate is not validated against a CA. Suitable for the default
    /// in-cluster self-signed pod certificates. Set to false for full chain validation, in which
    /// case provide HostNameInCertificate and/or ServerCertificate.
    /// </summary>
    public bool TrustServerCertificate { get; set; } = true;

    /// <summary>Expected name in the server certificate (SAN/CN) when it differs from DataSource — required for validation across pod FQDNs.</summary>
    public string? HostNameInCertificate { get; set; }

    /// <summary>Path to a PEM/DER certificate file to validate the server certificate against (Encrypt=Strict / TDS 8.0).</summary>
    public string? ServerCertificate { get; set; }

    public int ConnectTimeout { get; set; } = 30;

    /// <summary>Driver-level reconnect attempts on an idle/broken connection (ConnectRetryCount).</summary>
    public int ConnectRetryCount { get; set; } = 3;

    /// <summary>Seconds between driver-level reconnect attempts (ConnectRetryInterval).</summary>
    public int ConnectRetryInterval { get; set; } = 5;

    /// <summary>Application-level retries when opening a connection fails with a transient error
    /// (e.g. database unavailable mid-failover). Distinct from the driver's idle-connection resiliency.</summary>
    public int OpenRetryCount { get; set; } = 4;

    /// <summary>Base delay (ms) for the exponential backoff between open retries.</summary>
    public int OpenRetryBaseDelayMs { get; set; } = 500;
}

public interface ISqlConnectionFactory
{
    /// <summary>
    /// Opens a connection. <paramref name="user"/> defaults to <c>sa</c>; the deploy path passes the
    /// least-privilege stored-procedure deployer login.
    /// </summary>
    Task<Microsoft.Data.SqlClient.SqlConnection> CreateConnectionAsync(string host, int port, string password, string database = "master",
        CancellationToken ct = default, string user = "sa", [CallerFilePath] string caller = "");

    /// <summary>
    /// Opens a connection with the timeouts, retries and session settings of
    /// <paramref name="profile"/>. Every connection carries <c>Application Name =
    /// mssql-operator/&lt;family&gt;</c>, so that DBAs see the operator in sys.dm_exec_sessions and in
    /// blocking chains; the component (the calling file) is in <c>context_info</c> of the same view.
    /// One name per component made one pool, one login and one failure state per component and server.
    /// </summary>
    Task<Microsoft.Data.SqlClient.SqlConnection> OpenAsync(string host, int port, string password, SqlProfile profile,
        string database = "master", CancellationToken ct = default, string user = "sa", [CallerFilePath] string caller = "");

    /// <summary>
    /// Short-timeout, no-retry connection for health probes. The default profile
    /// (30s timeout x retries) made a single unreachable replica cost minutes per health pass
    /// — during the very outage where speed matters most.
    /// </summary>
    /// <remarks><paramref name="hostNameInCertificate"/>: the name to validate the server certificate
    /// against when <paramref name="host"/> is not it (a pod IP). SqlConnection:HostNameInCertificate,
    /// when configured, still wins.</remarks>
    Task<Microsoft.Data.SqlClient.SqlConnection> CreateProbeConnectionAsync(string host, int port, string password, string database = "master",
        CancellationToken ct = default, string? hostNameInCertificate = null, [CallerFilePath] string caller = "");

    string BuildConnectionString(string host, int port, string password, string database = "master", string? applicationIntent = null,
        string user = "sa", string? component = null);

    /// <summary>
    /// Empties the pools of <paramref name="host"/>, called when an endpoint answers again: their
    /// connections are dead, and SqlClient would go on serving the last connection error of each pool
    /// for up to a minute without touching the network.
    /// </summary>
    void ClearPools(string host) { }
}

public class SqlConnectionFactory(IOptions<SqlConnectionOptions> options, ILogger<SqlConnectionFactory>? logger = null,
    EndpointHealth? endpointHealth = null, TimeProvider? time = null) : ISqlConnectionFactory
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private int _postureWarned;

    private readonly record struct ConnectionKey(string Host, int Port, string User, string Password, string Database,
        string Family, string? HostNameInCertificate);

    // Building and parsing a connection string costs more than the rest of a pooled open. Bounded: the
    // passwords rotated and the hosts deleted since are dropped with the rest when it is full.
    private readonly ConcurrentDictionary<ConnectionKey, string> _connectionStrings = new();
    private const int MaxConnectionStrings = 4096;

    /// <summary>The <c>Application Name</c> of the operator's sessions.</summary>
    public const string ApplicationName = "mssql-operator";

    /// <summary>The component part of the application name: the calling file's name.</summary>
    internal static string ComponentOf(string caller)
        => string.IsNullOrEmpty(caller) ? "operator" : Path.GetFileNameWithoutExtension(caller.Replace('\\', '/'));

    public string BuildConnectionString(string host, int port, string password, string database = "master", string? applicationIntent = null,
        string user = "sa", string? component = null)
    {
        var opts = options.Value;
        var encrypt = opts.Encrypt?.ToLowerInvariant() switch
        {
            "optional" or "false" => SqlConnectionEncryptOption.Optional,
            "strict" => SqlConnectionEncryptOption.Strict,
            _ => SqlConnectionEncryptOption.Mandatory
        };

        // Surface the insecure-by-default posture once. Mandatory/Optional + Trust means the
        // connection is encrypted but the SQL server is not authenticated → MITM-able from inside the
        // cluster. Strict authenticates the server, so it is not flagged.
        if (opts.TrustServerCertificate && encrypt != SqlConnectionEncryptOption.Strict
            && Interlocked.Exchange(ref _postureWarned, 1) == 0)
        {
            logger?.LogWarning(
                "SQL Server certificate validation is disabled (TrustServerCertificate=true): operator-to-SQL " +
                "traffic is encrypted but the server is not authenticated, so an on-path attacker inside the " +
                "cluster could MITM the connection and capture credentials. Set SqlConnection:Encrypt=Strict " +
                "with a trusted SqlConnection:ServerCertificate to authenticate. See docs/guide/operating.md#production-hardening.");
        }

        var builder = new SqlConnectionStringBuilder
        {
            DataSource = $"{host},{port}",
            InitialCatalog = database,
            UserID = user,
            Password = password,
            TrustServerCertificate = opts.TrustServerCertificate,
            ConnectTimeout = opts.ConnectTimeout,
            Encrypt = encrypt,
            // Driver-level resiliency: transparently recover an idle connection dropped by a
            // brief transport blip (e.g. a secondary's pod restart) without surfacing an error.
            ConnectRetryCount = opts.ConnectRetryCount,
            ConnectRetryInterval = opts.ConnectRetryInterval,
            ApplicationName = component is null ? ApplicationName : $"{ApplicationName}/{component}",
        };

        // ApplicationIntent=ReadOnly lets the read path follow read-only routing to a readable
        // secondary; write paths must omit it so they always land on the primary.
        if (string.Equals(applicationIntent, "ReadOnly", StringComparison.OrdinalIgnoreCase))
            builder.ApplicationIntent = ApplicationIntent.ReadOnly;

        // Full chain/hostname validation knobs — only applied when configured so the default
        // (self-signed, trusted) path is unaffected.
        if (!string.IsNullOrWhiteSpace(opts.HostNameInCertificate))
            builder.HostNameInCertificate = opts.HostNameInCertificate;
        if (!string.IsNullOrWhiteSpace(opts.ServerCertificate))
            builder.ServerCertificate = opts.ServerCertificate;

        return builder.ConnectionString;
    }

    /// <summary>The connection string of <paramref name="settings"/>.</summary>
    internal string ConnectionStringFor(string host, int port, string password, SqlProfileSettings settings, string database = "master",
        string user = "sa", string? hostNameInCertificate = null)
    {
        var key = new ConnectionKey(host, port, user, password, database, settings.Family, hostNameInCertificate);
        if (_connectionStrings.TryGetValue(key, out var known))
            return known;

        var builder = new SqlConnectionStringBuilder(
            BuildConnectionString(host, port, password, database, user: user, component: settings.Family))
        {
            ConnectTimeout = settings.ConnectTimeoutSeconds,
            CommandTimeout = settings.CommandTimeoutSeconds,
        };
        if (settings.IsProbe)
        {
            builder.ConnectRetryCount = 0;
            // After a failed open SqlClient answers the next ones from its cache — 5 s, then 10, 20,
            // 40, 60 — without trying the network: a replica that came back stayed unreachable for up to
            // a minute, and the check of a returning primary, one per second, tried once in ten. A probe
            // always tries. The other profiles keep the default: it spares them their long timeouts.
            builder.PoolBlockingPeriod = PoolBlockingPeriod.NeverBlock;
        }
        if (hostNameInCertificate is not null && string.IsNullOrWhiteSpace(options.Value.HostNameInCertificate))
            builder.HostNameInCertificate = hostNameInCertificate;

        if (_connectionStrings.Count >= MaxConnectionStrings)
            _connectionStrings.Clear();
        return _connectionStrings[key] = builder.ConnectionString;
    }

    public void ClearPools(string host)
    {
        foreach (var (key, connectionString) in _connectionStrings)
        {
            if (!string.Equals(key.Host, host, StringComparison.OrdinalIgnoreCase))
                continue;
            using var connection = new SqlConnection(connectionString);
            SqlConnection.ClearPool(connection);
        }
    }

    public Task<Microsoft.Data.SqlClient.SqlConnection> CreateProbeConnectionAsync(string host, int port, string password, string database = "master",
        CancellationToken ct = default, string? hostNameInCertificate = null, [CallerFilePath] string caller = "")
        // Its callers also resume, re-seed and drop over it: the commands keep the 30 s default.
        // OpenAsync(SqlProfile.Probe) is the read that must fail in 5 s.
        => OpenAsync(host, port, password, SqlProfileSettings.ProbeThenAct, database, ct, "sa", hostNameInCertificate, caller);

    public Task<Microsoft.Data.SqlClient.SqlConnection> CreateConnectionAsync(string host, int port, string password, string database = "master",
        CancellationToken ct = default, string user = "sa", [CallerFilePath] string caller = "")
        => OpenAsync(host, port, password, SqlProfile.Default, database, ct, user, caller);

    public Task<Microsoft.Data.SqlClient.SqlConnection> OpenAsync(string host, int port, string password, SqlProfile profile,
        string database = "master", CancellationToken ct = default, string user = "sa", [CallerFilePath] string caller = "")
    {
        // An endpoint the last state read could not reach fails at once (Enforce).
        if (profile != SqlProfile.Probe)
            endpointHealth?.Check(host);
        return OpenAsync(host, port, password, SqlProfileSettings.For(profile, options.Value), database, ct, user, null, caller);
    }

    private async Task<Microsoft.Data.SqlClient.SqlConnection> OpenAsync(string host, int port, string password, SqlProfileSettings settings,
        string database, CancellationToken ct, string user, string? hostNameInCertificate, string caller)
    {
        var connectionString = ConnectionStringFor(host, port, password, settings, database, user, hostNameInCertificate);
        var firstBatch = FirstBatch(settings, ComponentOf(caller));
        var started = _time.GetTimestamp();

        for (var attempt = 1; ; attempt++)
        {
            var connection = new Microsoft.Data.SqlClient.SqlConnection(connectionString);
            try
            {
                await OpenCheckedAsync(connection, firstBatch, host, ct);
                return connection;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && TransientSqlErrors.IsTransient(ex)
                                       && RetryDelay(settings, attempt, _time.GetElapsedTime(started)) is { } delay)
            {
                // The pooled connections to this endpoint may all be dead (failover/restart):
                // discard them so the next attempt opens a fresh socket instead of a stale one.
                SqlConnection.ClearPool(connection);
                logger?.LogWarning(ex,
                    "Transient error opening connection to {Host}:{Port} (attempt {Attempt}/{Max}); retrying in {Delay}ms",
                    host, port, attempt, settings.OpenRetries + 1, (int)delay.TotalMilliseconds);
                await Task.Delay(delay, _time, ct);
            }
        }
    }

    /// <summary>
    /// The delay before the next attempt, or null when there is none left: the retries are for the
    /// blips, which fail fast. Counted alone they multiplied the connection timeout — 160 seconds on a
    /// replica that answers nothing, a worker held all along — so an attempt also has to fit whole in the
    /// time budget of the profile.
    /// </summary>
    internal TimeSpan? RetryDelay(SqlProfileSettings settings, int attempt, TimeSpan elapsed)
    {
        if (attempt > settings.OpenRetries)
            return null;
        // Jitter, so that the workers that failed together do not come back together.
        var delay = TimeSpan.FromMilliseconds(options.Value.OpenRetryBaseDelayMs * Math.Pow(2, attempt - 1)
                                              * (1 + System.Security.Cryptography.RandomNumberGenerator.GetInt32(500) / 1000.0));
        return elapsed + delay + TimeSpan.FromSeconds(settings.ConnectTimeoutSeconds) <= settings.OpenBudget ? delay : null;
    }

    /// <summary>
    /// The first batch of every connection: the component, for the DBAs (sys.dm_exec_sessions,
    /// context_info), and the session settings of the profile. It is also the check that the server answers.
    /// </summary>
    internal static string FirstBatch(SqlProfileSettings settings, string component)
    {
        var name = Encoding.ASCII.GetBytes(component.Length > 128 ? component[..128] : component);
        return "SET CONTEXT_INFO 0x" + Convert.ToHexString(name) + "; " + settings.SessionBatch;
    }

    /// <summary>
    /// Opens the connection and sends its first batch under a hard deadline; the connection is
    /// disposed when this fails.
    ///
    /// A pooled connection to a frozen server (SIGSTOP: the kernel still holds the TCP
    /// session) opens without any round-trip, and its first command then ignores its cancellation —
    /// SqlClient waits for an attention acknowledgement that never comes. The AG pass hung 7.5
    /// minutes on its frozen primary: no detection, no failover; without the deadline, two databases of
    /// that AG held both workers of their kind for 38 seconds. A connection that does not answer is left
    /// to its stuck command and its pool cleared, so that the next open logs in afresh — bounded by
    /// ConnectTimeout, which a frozen server cannot meet. (Unpooled probes were tried: SqlClient
    /// serializes asynchronous unpooled opens on one slot per CPU, and the open stuck on the frozen
    /// primary timed out a healthy secondary's.)
    /// </summary>
    private async Task OpenCheckedAsync(Microsoft.Data.SqlClient.SqlConnection connection, string firstBatch, string host, CancellationToken ct)
    {
        try
        {
            await connection.OpenAsync(ct);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }

        var check = SendFirstBatchAsync(connection, firstBatch);
        try
        {
            await check.WaitAsync(FirstAnswerDeadline, _time, ct);
        }
        catch (Exception ex)
        {
            if (check.IsCompleted)
            {
                await connection.DisposeAsync();
                throw;
            }
            _ = check.ContinueWith(t => { _ = t.Exception; connection.Dispose(); }, CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default);
            if (ex is not TimeoutException)
                throw;
            SqlConnection.ClearPool(connection);
            throw new TimeoutException($"{host} accepted the connection but did not answer within {FirstAnswerDeadline.TotalSeconds}s");
        }
    }

    /// <summary>How long a new connection has to answer its first batch.</summary>
    internal static readonly TimeSpan FirstAnswerDeadline = TimeSpan.FromSeconds(5);

    private static async Task SendFirstBatchAsync(Microsoft.Data.SqlClient.SqlConnection connection, string batch)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = batch;
        cmd.CommandTimeout = 3;
        await cmd.ExecuteNonQueryAsync();
    }
}
