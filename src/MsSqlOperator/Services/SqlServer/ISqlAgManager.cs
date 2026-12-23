namespace MsSqlOperator.Services.SqlServer;

// ── Support types ─────────────────────────────────────────

public record AgTopologyConfig(
    string AgName,
    string HeadlessServiceName,
    string Namespace,
    int EndpointPort,
    string Edition,
    List<AgReplicaConfig> Replicas,
    string? BackupPreference = null  // spec value (Primary|Secondary|SecondaryOnly|None), Enterprise only
);

public record AgReplicaConfig(
    string Name,
    string EndpointUrl,
    string AvailabilityMode,        // SYNCHRONOUS_COMMIT | ASYNCHRONOUS_COMMIT
    string FailoverMode,            // MANUAL (always for CLUSTER_TYPE = NONE)
    string SeedingMode,             // AUTOMATIC | MANUAL
    string AllowConnections,        // NO | READ_ONLY | ALL
    int? BackupPriority,            // 0-100, Enterprise only
    int? SessionTimeout             // seconds
);

public record AgReplicaStateInfo(
    string Name,
    string Role,
    string SynchronizationHealth,
    string ConnectionState,
    string OperationalState,
    bool IsFailoverReady,
    string AllowConnections = "UNKNOWN",   // secondary_role_allow_connections_desc: NO | READ_ONLY | ALL
    string AvailabilityMode = "UNKNOWN"    // availability_mode_desc: SYNCHRONOUS_COMMIT | ASYNCHRONOUS_COMMIT
);

/// <summary>The latest automatic seeding towards a replica: when it started (server time, UTC in the
/// containers), its state (COMPLETED, FAILED, …) and the failure reason.</summary>
public record ReplicaSeedingInfo(DateTime StartTime, string CurrentState, string FailureState);

/// <summary>Files of one type (0 data, 1 log) of a database: their size, and the free space left on
/// their volume.</summary>
public record DatabaseFileSpace(int Type, long SizeBytes, long AvailableBytes);

/// <summary>Percent of the transaction log in use and the reason it cannot be truncated.</summary>
/// <summary>The log usage of a database.</summary>
/// <param name="PercentUsed">Of the current log file(s): what the operator's own log backup threshold reads.</param>
/// <param name="ReuseWait">log_reuse_wait_desc.</param>
/// <param name="PercentOfCapacity">Of what the log can reach — its max size, or its current size plus the free
/// space of its volume when it grows — or null when unknown. A log at 90 % of a 64 MB file that can grow to
/// 4 GB is not about to fill: with the operator's log backups off by default, every database without its own
/// raised TransactionLogFull at each growth of its file.</param>
public record LogUsageInfo(int PercentUsed, string ReuseWait, int? PercentOfCapacity = null)
{
    /// <summary>How close the log is to failing writes with 9002.</summary>
    public int PercentToFull => PercentOfCapacity ?? PercentUsed;
}

/// <summary>One backup of a database's chain, as this server's msdb recorded it.</summary>
/// <param name="Type">D (full), I (differential) or L (log).</param>
/// <param name="FinishedAt">When the backup finished (server time).</param>
/// <param name="FirstLsn">First LSN in the backup.</param>
/// <param name="LastLsn">Next LSN after the backup: the first LSN of the next log backup of the chain.</param>
/// <param name="File">Where the backup was written.</param>
public record BackupChainEntry(string Type, DateTime FinishedAt, string FirstLsn, string LastLsn, string File);

/// <summary>A database whose log cannot be truncated because a secondary has not received it.</summary>
public record HeldLogInfo(string Database, int PercentUsed);

/// <summary>
/// BACKUP could not write its file (error 3202). On Linux a full volume reports as "31(A device
/// attached to the system is not functioning.)", not as a space error.
/// </summary>
public sealed class BackupWriteFailedException(string message, Exception inner) : IOException(message, inner)
{
    public const int SqlError = 3202;
}

/// <summary>
/// The copy of a database was not dropped because it may hold data of its own — online and
/// writable outside any availability group (a replica taken out by hand, restored WITH RECOVERY),
/// or the primary copy itself. Refused by the batch that would have dropped it.
/// </summary>
public sealed class SecondaryCopyNotDroppedException(string database, Exception inner)
    : InvalidOperationException(
        $"The copy of database {database} on this replica was not dropped: it is online and writable outside any availability " +
        "group, or it is the primary copy, and may hold data the primary does not have.", inner)
{
    public const int SqlError = 51010;
    public string Database { get; } = database;
}

/// <summary>
/// The private key of the HADR endpoint certificate stays unusable. The operator never
/// regenerates the Service Master Key: what it protects would be lost for good. The reason tells a
/// human where to look first: the machine key, then the database master key password.
/// </summary>
public sealed class EndpointKeyUnusableException(string reason, string message, Exception? inner = null)
    : InvalidOperationException(message, inner)
{
    /// <summary>OPEN MASTER KEY refused the password (15313): the key is not encrypted by it.</summary>
    public const string MasterKeyPasswordRejected = "MasterKeyPasswordRejected";

    /// <summary>The Service Master Key could not be decrypted (15466): the machine key changed.</summary>
    public const string ServiceMasterKeyUndecryptable = "ServiceMasterKeyUndecryptable";

    /// <summary>Any other cause, or a key still unusable after the database master key was re-bound.</summary>
    public const string Unclassified = "EndpointKeyUnusable";

    public string Reason { get; } = reason;

    /// <summary>Error numbers to be confirmed by a lab run.</summary>
    public static string Classify(IEnumerable<int> errorNumbers)
    {
        var numbers = errorNumbers.ToList();
        if (numbers.Contains(15313))
            return MasterKeyPasswordRejected;
        if (numbers.Contains(15466))
            return ServiceMasterKeyUndecryptable;
        return Unclassified;
    }
}

/// <summary>A database file and the size and free space of its volume (sys.dm_os_volume_stats).</summary>
public record FileVolumeInfo(string PhysicalName, long TotalBytes, long AvailableBytes);

public record AgDatabaseStateInfo(
    string DatabaseName,
    string ReplicaName,
    string Role,
    string SynchronizationState,
    bool IsFailoverReady,
    long LogSendQueueSize,
    long RedoQueueSize,
    // Suspension is not a synchronization_state_desc value (a suspended database reports
    // NOT SYNCHRONIZING there): it comes from drs.is_suspended / suspend_reason_desc.
    bool IsSuspended = false,
    string? SuspendReason = null,
    // drs.last_hardened_lsn, as seen by the replica that answered.
    decimal? LastHardenedLsn = null,
    // drs.redo_rate, KB/s of log redone on this replica (0 when idle).
    long RedoRate = 0
);

/// <summary>What one replica says of itself, and a primary of the whole AG, in one read.</summary>
/// <param name="ProductVersion">The engine build.</param>
/// <param name="HasAvailabilityGroup">False when the replica does not know the AG (recreated on a blank volume).</param>
/// <param name="Role">Its own role.</param>
/// <param name="RequiredSynchronizedSecondaries">REQUIRED_SYNCHRONIZED_SECONDARIES_TO_COMMIT.</param>
/// <param name="BackupPreference">AUTOMATED_BACKUP_PREFERENCE.</param>
/// <param name="ReplicaStates">All the replicas from a primary, its own row from a secondary; null when they could not be read.</param>
/// <param name="DatabaseStates">The same for the databases.</param>
/// <param name="Volumes">The space of each volume that holds database files; null when unknown.</param>
/// <param name="LogUsage">From a primary, the log usage of each database of the AG; null when unknown.</param>
public sealed record ReplicaHealthRead(
    string? ProductVersion,
    bool HasAvailabilityGroup,
    string? Role = null,
    int? RequiredSynchronizedSecondaries = null,
    string? BackupPreference = null,
    List<AgReplicaStateInfo>? ReplicaStates = null,
    List<AgDatabaseStateInfo>? DatabaseStates = null,
    List<FileVolumeInfo>? Volumes = null,
    IReadOnlyDictionary<string, LogUsageInfo>? LogUsage = null)
{
    public bool IsPrimary => string.Equals(Role, "PRIMARY", StringComparison.OrdinalIgnoreCase);
}

// ── Interface ─────────────────────────────────────────────

public interface ISqlAgManager
{
    // ── Infrastructure cryptographique ────────────────────
    Task<bool> MasterKeyExistsAsync(Microsoft.Data.SqlClient.SqlConnection connection, CancellationToken ct = default);
    Task CreateMasterKeyAsync(Microsoft.Data.SqlClient.SqlConnection connection, string password, CancellationToken ct = default);
    /// <summary>Creates the replica's HADR certificate; <paramref name="expiryDate"/> (a date literal
    /// accepted by <see cref="SqlQuoting.ValidateDateLiteral"/>) overrides SQL Server's one-year default.</summary>
    Task CreateHadrCertificateAsync(Microsoft.Data.SqlClient.SqlConnection connection, string certName, string subject, string? expiryDate = null, CancellationToken ct = default);
    Task<byte[]> ExportHadrPublicCertificateAsync(Microsoft.Data.SqlClient.SqlConnection connection, string certName, CancellationToken ct = default);
    Task ImportTrustedReplicaCertificateAsync(Microsoft.Data.SqlClient.SqlConnection connection, string certName, byte[] publicCertBytes, CancellationToken ct = default);
    Task<bool> CertificateExistsAsync(Microsoft.Data.SqlClient.SqlConnection connection, string certName, CancellationToken ct = default);
    Task<string?> GetCertificateThumbprintAsync(Microsoft.Data.SqlClient.SqlConnection connection, string certName, CancellationToken ct = default);

    // ── Logins ────────────────────────────────────────────
    Task<bool> LoginExistsAsync(Microsoft.Data.SqlClient.SqlConnection connection, string loginName, CancellationToken ct = default);
    Task CreateEndpointLoginFromCertificateAsync(Microsoft.Data.SqlClient.SqlConnection connection, string loginName, string certName, CancellationToken ct = default);

    // ── Endpoint HADR ─────────────────────────────────────
    Task<bool> EndpointExistsAsync(Microsoft.Data.SqlClient.SqlConnection connection, string endpointName, CancellationToken ct = default);
    Task CreateEndpointAsync(Microsoft.Data.SqlClient.SqlConnection connection, string endpointName, int port, string certName, string algorithm, CancellationToken ct = default);
    Task GrantEndpointConnectAsync(Microsoft.Data.SqlClient.SqlConnection connection, string endpointName, string login, CancellationToken ct = default);

    /// <summary>Drops the endpoint login and the trusted certificate of another replica, when they
    /// exist — that replica lost its private key and comes back with a new certificate.</summary>
    Task RemoveTrustedReplicaAsync(Microsoft.Data.SqlClient.SqlConnection connection, string loginName, string certName, CancellationToken ct = default);

    // ── Availability Group lifecycle ──────────────────────
    Task<bool> AvailabilityGroupExistsAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, CancellationToken ct = default);
    Task CreateAvailabilityGroupAsync(Microsoft.Data.SqlClient.SqlConnection connection, AgTopologyConfig topology, CancellationToken ct = default);
    Task JoinAvailabilityGroupAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, CancellationToken ct = default);

    /// <summary>ALTER AVAILABILITY GROUP … REMOVE REPLICA, on the primary.</summary>
    [MsSqlOperator.Services.Actuation.Destructive(MsSqlOperator.Services.Actuation.ActionType.RemoveReplica)]
    Task RemoveReplicaAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, string replica, CancellationToken ct = default);
    /// <summary>ALTER AVAILABILITY GROUP … ADD REPLICA with the clause CREATE uses, on the primary.</summary>
    Task AddReplicaAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, AgReplicaConfig replica, CancellationToken ct = default);
    /// <summary>DROP AVAILABILITY GROUP on a replica the primary no longer lists: only its own
    /// metadata goes, its databases stay RESTORING. No-op when it has none.</summary>
    [MsSqlOperator.Services.Actuation.Destructive(MsSqlOperator.Services.Actuation.ActionType.DropLocalAvailabilityGroup)]
    Task DropLocalAvailabilityGroupAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, CancellationToken ct = default);
    /// <summary>The databases of the AG, as the primary knows them.</summary>
    Task<List<string>> GetAgDatabaseNamesAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, CancellationToken ct = default);
    /// <summary>AG databases whose log a secondary holds back (log_reuse_wait AVAILABILITY_REPLICA),
    /// with their log usage.</summary>
    Task<List<HeldLogInfo>> GetLogsHeldByReplicasAsync(Microsoft.Data.SqlClient.SqlConnection connection, CancellationToken ct = default);
    Task GrantCreateAnyDatabaseAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, CancellationToken ct = default);

    // ── Database management ───────────────────────────────
    Task<bool> DatabaseExistsOnPrimaryAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, CancellationToken ct = default);
    Task<string?> GetDatabaseAgNameAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, CancellationToken ct = default);
    /// <summary>Establishes the log chain (FULL recovery, then a full or differential backup and a log
    /// backup when the chain is missing). Returns true when backups were taken.</summary>
    Task<bool> PrepareDatabaseForAgAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, string backupPath, CancellationToken ct = default);
    /// <summary>The database is in FULL recovery with a log chain — joining the AG takes no
    /// backup.</summary>
    Task<bool> HasLogChainAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, CancellationToken ct = default);
    /// <summary>On the primary, makes <paramref name="replica"/> a synchronous-commit replica.
    /// Its commits are then waited for: the latency of the AG can grow.</summary>
    [MsSqlOperator.Services.Actuation.Destructive(MsSqlOperator.Services.Actuation.ActionType.RaiseAvailabilityMode)]
    Task SetSynchronousCommitAsync(Microsoft.Data.SqlClient.SqlConnection primaryConnection, string agName, string replica, CancellationToken ct = default);
    /// <summary>On the primary, <paramref name="replica"/> made asynchronous-commit. Its
    /// commits are no longer waited for: its stop does not hold the writes of the AG.</summary>
    [MsSqlOperator.Services.Actuation.Destructive(MsSqlOperator.Services.Actuation.ActionType.LowerAvailabilityMode)]
    Task SetAsynchronousCommitAsync(Microsoft.Data.SqlClient.SqlConnection primaryConnection, string agName, string replica, CancellationToken ct = default);
    /// <summary>The progress (percent) of a backup of <paramref name="database"/> the server is
    /// running now, or null when none runs.</summary>
    Task<double?> GetBackupProgressAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, CancellationToken ct = default);
    /// <summary>The latest backups of <paramref name="database"/> recorded by this server's
    /// msdb (full, differential, log; copy-only ones are no part of the chain), newest first.</summary>
    Task<List<BackupChainEntry>> GetBackupChainAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, int limit, CancellationToken ct = default);
    Task<string?> GetRecoveryModelAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, CancellationToken ct = default);
    Task<(long DatabaseSizeMb, long FreeSpaceMb)?> GetBackupSpaceEstimateAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, string backupPath, CancellationToken ct = default);
    Task AddDatabaseToAgAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, string database, CancellationToken ct = default);
    [MsSqlOperator.Services.Actuation.Destructive(MsSqlOperator.Services.Actuation.ActionType.RemoveDatabaseFromAg)]
    Task RemoveDatabaseFromAgAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, string database, CancellationToken ct = default);
    Task SuspendDataMovementAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, CancellationToken ct = default);
    Task ResumeDataMovementAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, CancellationToken ct = default);

    // ── Replica management ────────────────────────────────
    Task SetRequiredSyncSecondariesAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, int count, CancellationToken ct = default);
    Task<int?> GetRequiredSyncSecondariesAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, CancellationToken ct = default);
    /// <summary>sys.availability_groups.sequence_number seen by this replica: equal on the primary
    /// and the target is a documented precondition of a planned clusterless failover.</summary>
    Task<long?> GetAgSequenceNumberAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, CancellationToken ct = default);

    // ── Failover ──────────────────────────────────────────
    [MsSqlOperator.Services.Actuation.Destructive(MsSqlOperator.Services.Actuation.ActionType.Failover)]
    Task FailoverAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, CancellationToken ct = default);
    [MsSqlOperator.Services.Actuation.Destructive(MsSqlOperator.Services.Actuation.ActionType.ForceFailoverDataLoss)]
    Task ForceFailoverWithDataLossAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, CancellationToken ct = default);
    /// <summary>ALTER AVAILABILITY GROUP … OFFLINE — takes a reachable primary out of the writer role
    /// (RESOLVING) before the target is promoted.</summary>
    Task DemoteToSecondaryAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, CancellationToken ct = default);

    /// <summary>ALTER AVAILABILITY GROUP … SET (ROLE = SECONDARY) on a replica that is no longer
    /// online as primary (RESOLVING): the last step of a clusterless failover, once the target is
    /// promoted.</summary>
    Task SetSecondaryRoleAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, CancellationToken ct = default);

    /// <summary>Makes the private key of the HADR endpoint certificate usable again when the Service
    /// Master Key could not be decrypted (a new machine key): re-binds the database master key to the
    /// service master key with its password, then restarts the endpoint. Returns what was done, or
    /// null when the key was usable. Never regenerates the service master key: throws
    /// <see cref="EndpointKeyUnusableException"/> instead.</summary>
    Task<string?> EnsureEndpointKeyUsableAsync(Microsoft.Data.SqlClient.SqlConnection connection, string endpointName,
        string masterKeyPassword, CancellationToken ct = default);

    /// <summary>ALTER ENDPOINT … STATE = STOPPED then STARTED: drops every HADR connection of this
    /// replica and dials its partners again.</summary>
    Task RestartEndpointAsync(Microsoft.Data.SqlClient.SqlConnection connection, string endpointName, CancellationToken ct = default);

    // ── Monitoring ────────────────────────────────────────
    Task<string?> GetLocalReplicaRoleAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, CancellationToken ct = default);

    /// <summary>On a secondary, whether its own replica row says it is connected to the
    /// primary; null when the server does not answer for the AG.</summary>
    Task<bool?> IsConnectedToPrimaryAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, CancellationToken ct = default);
    /// <summary>Every database file of the instance with the totals of the volume it lives on.</summary>
    Task<List<FileVolumeInfo>> GetFileVolumesAsync(Microsoft.Data.SqlClient.SqlConnection connection, CancellationToken ct = default);
    /// <summary>How long this SQL Server instance has been running, measured by the server itself.</summary>
    Task<TimeSpan> GetInstanceUptimeAsync(Microsoft.Data.SqlClient.SqlConnection connection, CancellationToken ct = default);
    /// <summary>SERVERPROPERTY('ProductVersion') of this replica.</summary>
    Task<string?> GetProductVersionAsync(Microsoft.Data.SqlClient.SqlConnection connection, CancellationToken ct = default);
    Task<List<AgReplicaStateInfo>> GetReplicaStatesAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, CancellationToken ct = default);

    /// <summary>The last hardened LSN of each database of the AG on this replica itself.</summary>
    Task<List<AgDatabaseStateInfo>> GetLocalLogPositionsAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, CancellationToken ct = default)
        => GetDatabaseStatesAsync(connection, agName, ct);

    /// <summary>The state of one replica for a health pass, in one round trip. This default asks the
    /// questions one by one.</summary>
    async Task<ReplicaHealthRead> ReadReplicaHealthAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, CancellationToken ct = default)
    {
        var read = new ReplicaHealthRead(await GetProductVersionAsync(connection, ct), await AvailabilityGroupExistsAsync(connection, agName, ct));
        if (!read.HasAvailabilityGroup)
            return read;
        read = read with { Role = await GetLocalReplicaRoleAsync(connection, agName, ct) };
        try
        {
            read = read with
            {
                ReplicaStates = await GetReplicaStatesAsync(connection, agName, ct),
                DatabaseStates = await GetDatabaseStatesAsync(connection, agName, ct),
            };
        }
        catch (Exception) when (!ct.IsCancellationRequested && !read.IsPrimary)
        {
            return read;
        }
        return read.IsPrimary
            ? read with { RequiredSynchronizedSecondaries = await GetRequiredSyncSecondariesAsync(connection, agName, ct) }
            : read;
    }

    Task<List<AgDatabaseStateInfo>> GetDatabaseStatesAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, CancellationToken ct = default);

    /// <summary>The states of one database of the AG on every replica. Each SqlAvailabilityGroupDatabase
    /// read the states of every database of its AG and kept its own: with D databases, D² rows a sweep.</summary>
    async Task<List<AgDatabaseStateInfo>> GetDatabaseStatesAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName,
        string database, CancellationToken ct = default)
        => (await GetDatabaseStatesAsync(connection, agName, ct))
            .Where(d => d.DatabaseName.Equals(database, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>Takes this secondary's copy of a database out of the AG (SET HADR OFF) and drops it, so
    /// that automatic seeding can copy it again. No-op when the copy is gone. Only a
    /// copy still joined to the AG locally, or not online and writable (RESTORING), is dropped:
    /// anything else throws <see cref="SecondaryCopyNotDroppedException"/>.</summary>
    /// <summary>A database-level extended property (null when absent).</summary>
    Task<string?> ReadDatabasePropertyAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, string name, CancellationToken ct = default);

    /// <summary>Sets a database-level extended property; null removes it.</summary>
    Task WriteDatabasePropertyAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, string name, string? value, CancellationToken ct = default);

    [MsSqlOperator.Services.Actuation.Destructive(MsSqlOperator.Services.Actuation.ActionType.DropSecondaryCopy)]
    Task DropSecondaryCopyAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, CancellationToken ct = default);

    /// <summary>Names of the user databases of this instance (database_id > 4).</summary>
    Task<List<string>> GetUserDatabaseNamesAsync(Microsoft.Data.SqlClient.SqlConnection connection, CancellationToken ct = default);

    /// <summary>On the primary: asks for the replica to be seeded again (MODIFY REPLICA … SEEDING_MODE
    /// = AUTOMATIC) — what restarts the seeding of a database the replica no longer holds. With
    /// <paramref name="cancelRunning"/>, MANUAL first: it cancels the seedings the engine still runs
    /// towards that replica, which hold back a new one.</summary>
    Task RequestSeedingAsync(Microsoft.Data.SqlClient.SqlConnection primaryConnection, string agName, string replica, CancellationToken ct = default,
        bool cancelRunning = false);

    /// <summary>On the primary: the databases whose latest automatic seeding towards the replica is
    /// still running (SEEDING or CATCHUP).</summary>
    Task<List<string>> GetRunningSeedingsAsync(Microsoft.Data.SqlClient.SqlConnection primaryConnection, string agName, string replica,
        CancellationToken ct = default);

    /// <summary>On the primary: the latest automatic seeding of a database towards one replica, or
    /// null when there was none.</summary>
    Task<ReplicaSeedingInfo?> GetReplicaSeedingAsync(Microsoft.Data.SqlClient.SqlConnection primaryConnection, string agName, string database,
        string replica, CancellationToken ct = default);

    /// <summary>Size of a database's files on this replica, per file type (0 data, 1 log), and the free
    /// space of the volume holding them.</summary>
    Task<List<DatabaseFileSpace>> GetDatabaseFileSpaceAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, CancellationToken ct = default);

    /// <summary>BACKUP LOG of a database into a new file of <paramref name="folder"/> (created when
    /// missing); returns the file.</summary>
    Task<string> BackupLogAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, string folder, DateTime utcNow, CancellationToken ct = default);

    /// <summary>Deletes the SQL Server backup files of <paramref name="folder"/> with this extension that
    /// are older than <paramref name="cutoff"/> (xp_delete_file: only valid backup files, only that
    /// folder).</summary>
    Task DeleteOldBackupsAsync(Microsoft.Data.SqlClient.SqlConnection connection, string folder, string extension, DateTime cutoff, CancellationToken ct = default);

    /// <summary>Transaction log usage of a database on this replica and what holds its truncation
    /// (log_reuse_wait_desc). Null when the database is not there.</summary>
    Task<LogUsageInfo?> GetLogUsageAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, CancellationToken ct = default);
    Task<bool> IsPrimaryAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, CancellationToken ct = default);

    // ── Enterprise-only features ──────────────────────────
    /// <remarks><paramref name="endWithPrimary"/>: the primary ends its own routing list and serves
    /// read-intent connections when none of the secondaries can.</remarks>
    Task ConfigureReadOnlyRoutingAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, string primaryName, List<string> secondaryNames, string headlessService, string ns, CancellationToken ct = default,
        bool endWithPrimary = false);
    Task SetBackupPreferenceAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, string preference, CancellationToken ct = default);
    /// <summary>automated_backup_preference_desc as SQL Server reports it (PRIMARY, SECONDARY_ONLY…).</summary>
    Task<string?> GetBackupPreferenceAsync(Microsoft.Data.SqlClient.SqlConnection connection, string agName, CancellationToken ct = default);
}
