namespace MsSqlOperator.Services.ConnectionFactory;

/// <summary>
/// How a connection behaves, chosen by what it is for. A health probe must fail in seconds; a
/// DDL statement must not queue behind an application lock — and hold every caller of the object
/// behind it — for the 30 s default; an HADR command must not wait on a lock for ever either.
/// </summary>
public enum SqlProfile
{
    /// <summary>SqlConnection:ConnectTimeout, OpenRetryCount retries on transient errors that fit in
    /// 45 s (or in one connection timeout, when it is longer), 30 s commands, no session settings.</summary>
    Default,

    /// <summary>Health and state reads: 3 s to connect, no retry, 5 s commands.</summary>
    Probe,

    /// <summary>DDL (procedures, logins, users, jobs): 5 s to connect, 2 retries on transient errors,
    /// 30 s commands; LOCK_TIMEOUT 3000, DEADLOCK_PRIORITY LOW, XACT_ABORT ON.</summary>
    Ddl,

    /// <summary>HADR commands: 3 s to connect, 1 retry, 30 s commands; LOCK_TIMEOUT 5000, XACT_ABORT ON.</summary>
    Hadr,

    /// <summary>Backups, seeding, encryption scans: 5 s to connect, 1 retry, LOCK_TIMEOUT 5000; the
    /// long command sets its own timeout, the others keep 30 s.</summary>
    LongRunning,

    /// <summary>DDL on every server of a target at once — 3 s to connect and no retry, so a
    /// dead replica costs seconds (it is retried with the next pass); then the DDL commands and session
    /// settings of <see cref="Ddl"/>.</summary>
    DdlFanout,
}

/// <summary>The settings of a <see cref="SqlProfile"/>.</summary>
/// <param name="Family">The end of the application name. A pool is per connection string: the
/// connections of a family share one, whatever component opens them.</param>
/// <param name="ConnectTimeoutSeconds">The timeout of one attempt.</param>
/// <param name="OpenRetries">The attempts after the first, on a transient error.</param>
/// <param name="OpenBudgetSeconds">No attempt starts that could end after this many seconds.</param>
/// <param name="CommandTimeoutSeconds">The default timeout of the commands.</param>
/// <param name="SessionBatch">Sent as the connection opens, and repeated at the head of DDL batches: a
/// pooled connection does not always come back with the session settings reset.</param>
public sealed record SqlProfileSettings(string Family, int ConnectTimeoutSeconds, int OpenRetries, int OpenBudgetSeconds,
    int CommandTimeoutSeconds, string? SessionBatch)
{
    /// <summary>True for the reads that find out whether a server answers: they never answer from a cache.</summary>
    public bool IsProbe { get; init; }

    public TimeSpan OpenBudget => TimeSpan.FromSeconds(OpenBudgetSeconds);

    /// <summary>The session settings of a DDL statement: wait 3 s at most for a lock, lose a
    /// deadlock rather than win it against the application, roll everything back on any error.</summary>
    public const string DdlSession = "SET LOCK_TIMEOUT 3000; SET DEADLOCK_PRIORITY LOW; SET XACT_ABORT ON;";

    private static readonly SqlProfileSettings Probe = new("health", 3, 0, 3, 5, null) { IsProbe = true };
    private static readonly SqlProfileSettings Ddl = new("ddl", 5, 2, 12, 30, DdlSession);
    private static readonly SqlProfileSettings Hadr = new("hadr", 3, 1, 8, 30, "SET LOCK_TIMEOUT 5000; SET XACT_ABORT ON;");
    private static readonly SqlProfileSettings LongRunning = new("long-running", 5, 1, 12, 30, "SET LOCK_TIMEOUT 5000;");
    private static readonly SqlProfileSettings DdlFanout = new("ddl-fanout", 3, 0, 3, 30, DdlSession);

    /// <summary>A probe whose connection then runs commands: 3 s to connect, no retry, 30 s commands.</summary>
    internal static readonly SqlProfileSettings ProbeThenAct = Probe with { Family = "probe", CommandTimeoutSeconds = 30 };

    public static SqlProfileSettings For(SqlProfile profile, SqlConnectionOptions options) => profile switch
    {
        SqlProfile.Probe => Probe,
        SqlProfile.Ddl => Ddl,
        SqlProfile.Hadr => Hadr,
        SqlProfile.LongRunning => LongRunning,
        SqlProfile.DdlFanout => DdlFanout,
        _ => new("default", options.ConnectTimeout, options.OpenRetryCount, Math.Max(45, options.ConnectTimeout), 30, null),
    };
}
