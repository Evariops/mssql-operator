using Microsoft.Data.SqlClient;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.Tests.Fakes;

/// <summary>Hand-written fake for the large <see cref="ISqlAgManager"/> interface. Records the
/// failover operations and serves a configurable local-replica role; most other members only leave a
/// trace in the journal and return a sensible default.</summary>
public sealed class FakeSqlAgManager : FakeBase, ISqlAgManager
{
    public readonly List<string> FailoverCalls = [];
    public readonly List<string> ForceFailoverCalls = [];
    public readonly List<string> DemoteCalls = [];
    public readonly List<(string Ag, string Database)> RemoveDatabaseFromAgCalls = [];
    public readonly List<string> ResumeDataMovementCalls = [];
    public readonly List<string> SuspendDataMovementCalls = [];
    public readonly List<(string Ag, int Count)> SetRequiredSyncCalls = [];
    public readonly List<string> PrepareDatabaseCalls = [];
    public string? LocalReplicaRole { get; set; } = "PRIMARY";
    public List<AgDatabaseStateInfo> DatabaseStates { get; set; } = [];
    public string? ProductVersion { get; set; } = "16.0.4125.3";
    public string? RecoveryModel { get; set; } = "FULL";
    public (long DatabaseSizeMb, long FreeSpaceMb)? BackupSpace { get; set; }
    public bool LogChainEstablished { get; set; } = true;

    /// <summary>Per-connection role after a demotion: the orchestrator re-reads the
    /// role to confirm SET (ROLE = SECONDARY) landed.</summary>
    public Func<SqlConnection, string?>? RoleAfterDemoteResolver { get; set; }
    private readonly HashSet<string> _demoted = [];
    private readonly HashSet<string> _promoted = [];

    // ── Opt-in per-connection resolvers (backward compatible: null ⇒ the global defaults above) ──
    // The AgHealthChecker probes every replica by FQDN and calls these on each per-replica
    // connection. Resolving by connection lets a test model split-brain (two replicas reporting
    // PRIMARY), missing membership, etc. Connections carry their host in DataSource when the
    // FakeSqlConnectionFactory is set up with ConnectionForHost = h => new SqlConnection($"Server={h}").
    public Func<SqlConnection, string, bool>? AgExistsResolver { get; set; }
    public Func<SqlConnection, string?>? RoleResolver { get; set; }

    /// <summary>Role checks of a promoted replica that still read SECONDARY.</summary>
    public int PromotionHiddenForChecks { get; set; }
    public Func<SqlConnection, List<AgReplicaStateInfo>>? ReplicaStatesResolver { get; set; }
    public Func<SqlConnection, List<AgDatabaseStateInfo>>? DatabaseStatesResolver { get; set; }

    /// <summary>Host of every connection a promotion command (FailoverAsync or
    /// ForceFailoverWithDataLossAsync) ran on, in order.</summary>
    public readonly List<string> PromotionHosts = [];

    /// <summary>Makes the promotion command fail on the connections it returns true for.</summary>
    public Func<SqlConnection, bool>? PromotionFails { get; set; }

    public Task FailoverAsync(SqlConnection connection, string agName, CancellationToken ct = default)
        => Reply([connection, agName], () =>
        {
            FailoverCalls.Add(agName);
            Promote(connection);
        }, ct);

    public Task ForceFailoverWithDataLossAsync(SqlConnection connection, string agName, CancellationToken ct = default)
        => Reply([connection, agName], () =>
        {
            ForceFailoverCalls.Add(agName);
            Promote(connection);
        }, ct);

    private void Promote(SqlConnection connection)
    {
        PromotionHosts.Add(connection.DataSource ?? string.Empty);
        if (PromotionFails?.Invoke(connection) == true)
            throw new InvalidOperationException("fake: promotion failed");
        MarkPromoted(connection);
    }

    /// <summary>A replica that received a failover command reports PRIMARY afterwards — the
    /// orchestrator re-reads the role to confirm the promotion landed.</summary>
    private void MarkPromoted(SqlConnection connection)
    {
        var host = connection.DataSource ?? string.Empty;
        if (host.Length == 0) return;
        _promoted.Add(host);
        _demoted.Remove(host);
    }

    /// <summary>Database files and their volume totals, per connection host; none by default.</summary>
    public Func<SqlConnection, List<FileVolumeInfo>>? FileVolumesResolver { get; set; }
    public Task<List<FileVolumeInfo>> GetFileVolumesAsync(SqlConnection connection, CancellationToken ct = default)
        => Reply([connection], () => FileVolumesResolver?.Invoke(connection) ?? [], ct);

    /// <summary>Uptime every instance reports; long by default — an instance that has settled its role.</summary>
    public TimeSpan InstanceUptime { get; set; } = TimeSpan.FromHours(1);
    public Task<TimeSpan> GetInstanceUptimeAsync(SqlConnection connection, CancellationToken ct = default)
        => Reply([connection], () => InstanceUptime, ct);

    /// <summary>What a secondary says of its connection to the primary.</summary>
    public bool? ConnectedToPrimary { get; set; } = true;

    /// <summary>Per call, when set: whether the replica behind the connection sees its primary.</summary>
    public Func<SqlConnection, bool?>? ConnectedToPrimaryResolver { get; set; }

    public Task<bool?> IsConnectedToPrimaryAsync(SqlConnection connection, string agName, CancellationToken ct = default)
        => Reply([connection, agName], () => ConnectedToPrimaryResolver is { } resolve ? resolve(connection) : ConnectedToPrimary, ct);

    public Task<string?> GetLocalReplicaRoleAsync(SqlConnection connection, string agName, CancellationToken ct = default)
        => Reply([connection, agName], () => RoleOf(connection), ct);

    private string? RoleOf(SqlConnection connection)
    {
        // Once demoted, a replica reports SECONDARY — that is exactly what the orchestrator re-reads
        // to confirm SET (ROLE = SECONDARY) actually landed.
        var host = connection.DataSource ?? string.Empty;
        if (host.Length > 0 && _promoted.Contains(host))
        {
            // The ALTER returns before the role flip is observable.
            if (PromotionHiddenForChecks > 0)
            {
                PromotionHiddenForChecks--;
                return "SECONDARY";
            }
            return "PRIMARY";
        }
        if (host.Length > 0 && _demoted.Contains(host))
            return "SECONDARY";
        return RoleResolver is not null ? RoleResolver(connection) : LocalReplicaRole;
    }

    /// <summary>One batch, as the real one: a secondary whose states cannot be read keeps its version
    /// and its role.</summary>
    public Task<ReplicaHealthRead> ReadReplicaHealthAsync(SqlConnection connection, string agName, CancellationToken ct = default)
        => Reply([connection, agName], () =>
        {
            if (AgExistsResolver?.Invoke(connection, agName) != true)
                return new ReplicaHealthRead(ProductVersion, false);
            var read = new ReplicaHealthRead(ProductVersion, true, RoleOf(connection), Volumes: FileVolumesResolver?.Invoke(connection));
            try
            {
                read = read with
                {
                    ReplicaStates = ReplicaStatesResolver?.Invoke(connection) ?? [],
                    DatabaseStates = DatabaseStatesResolver?.Invoke(connection) ?? DatabaseStates,
                };
            }
            catch when (!read.IsPrimary)
            {
                return read;
            }
            return read.IsPrimary
                ? read with { RequiredSynchronizedSecondaries = RequiredSyncSecondaries, BackupPreference = BackupPreference }
                : read;
        }, ct);

    /// <summary>Makes the demotion (OFFLINE) fail on the connections it returns true for: a primary
    /// that answers but refuses to give up the role.</summary>
    public Func<SqlConnection, bool>? DemoteFails { get; set; }

    /// <summary>Host of every connection SET (ROLE = SECONDARY) ran on, in order.</summary>
    public readonly List<string> SetSecondaryHosts = [];

    public string? EndpointKeyRecovery { get; set; }
    public readonly List<string> EndpointKeyChecks = [];

    public Task DemoteToSecondaryAsync(SqlConnection connection, string agName, CancellationToken ct = default)
        => Reply([connection, agName], () =>
        {
            DemoteCalls.Add(agName);
            if (DemoteFails?.Invoke(connection) == true)
                throw new InvalidOperationException("fake: the availability group resource did not come online");
            var host = connection.DataSource ?? string.Empty;
            if (host.Length > 0) _demoted.Add(host);
        }, ct);

    /// <summary>Number of SET (ROLE = SECONDARY) calls that fail before one succeeds (41104 right
    /// after OFFLINE).</summary>
    public int SetSecondaryFailures { get; set; }

    /// <summary>Host of every connection an endpoint restart ran on.</summary>
    public readonly List<string> EndpointRestartHosts = [];

    public Task RestartEndpointAsync(SqlConnection connection, string endpointName, CancellationToken ct = default)
        => Reply([connection, endpointName], () => EndpointRestartHosts.Add(connection.DataSource ?? string.Empty), ct);

    public Task SetSecondaryRoleAsync(SqlConnection connection, string agName, CancellationToken ct = default)
        => Reply([connection, agName], () =>
        {
            var host = connection.DataSource ?? string.Empty;
            SetSecondaryHosts.Add(host);
            if (SetSecondaryFailures > 0)
            {
                SetSecondaryFailures--;
                throw new InvalidOperationException("fake: 41104 the availability group resource did not come online");
            }
            if (host.Length > 0)
            {
                _promoted.Remove(host);
                _demoted.Add(host);
            }
        }, ct);

    /// <summary>Thrown by the endpoint key recovery (a key that stays unusable).</summary>
    public Exception? EndpointKeyFailure { get; set; }

    public Task<string?> EnsureEndpointKeyUsableAsync(SqlConnection connection, string endpointName, string masterKeyPassword, CancellationToken ct = default)
        => Reply<string?>([connection, endpointName, masterKeyPassword], () =>
        {
            EndpointKeyChecks.Add(connection.DataSource ?? string.Empty);
            if (EndpointKeyFailure is not null)
                throw EndpointKeyFailure;
            return EndpointKeyRecovery;
        }, ct);

    public Task<string?> GetProductVersionAsync(SqlConnection connection, CancellationToken ct = default)
        => Reply([connection], () => ProductVersion, ct);

    public Task<string?> GetRecoveryModelAsync(SqlConnection c, string database, CancellationToken ct = default)
        => Reply([c, database], () => RecoveryModel, ct);

    public Task<(long DatabaseSizeMb, long FreeSpaceMb)?> GetBackupSpaceEstimateAsync(SqlConnection c, string database, string backupPath, CancellationToken ct = default)
        => Reply([c, database, backupPath], () => BackupSpace, ct);

    // ── Initialization ───────────────────────────────────────────────────
    public Task<bool> MasterKeyExistsAsync(SqlConnection c, CancellationToken ct = default)
        => Reply([c], () => false, ct);
    public Task CreateMasterKeyAsync(SqlConnection c, string password, CancellationToken ct = default)
        => Reply([c, password], null, ct);
    public Task CreateHadrCertificateAsync(SqlConnection c, string certName, string subject, string? expiryDate = null, CancellationToken ct = default)
        => Reply([c, certName, subject, expiryDate], null, ct);
    /// <summary>Public certificate bytes per (connection, certificate); empty when absent.</summary>
    public Func<SqlConnection, string, byte[]> CertificateResolver { get; set; } = (_, _) => [];
    public Task<byte[]> ExportHadrPublicCertificateAsync(SqlConnection c, string certName, CancellationToken ct = default)
        => Reply([c, certName], () => CertificateResolver(c, certName), ct);
    /// <summary>(host, certificate) of every trusted-certificate import / removal and every JOIN.</summary>
    public readonly List<(string Host, string Cert)> ImportTrustedCalls = [];
    public readonly List<(string Host, string Cert)> RemoveTrustedCalls = [];
    public readonly List<string> JoinHosts = [];
    public Task ImportTrustedReplicaCertificateAsync(SqlConnection c, string certName, byte[] publicCertBytes, CancellationToken ct = default)
        => Reply([c, certName, publicCertBytes], () => ImportTrustedCalls.Add((c.DataSource ?? string.Empty, certName)), ct);
    public Task RemoveTrustedReplicaAsync(SqlConnection c, string loginName, string certName, CancellationToken ct = default)
        => Reply([c, loginName, certName], () => RemoveTrustedCalls.Add((c.DataSource ?? string.Empty, certName)), ct);
    public Task<bool> CertificateExistsAsync(SqlConnection c, string certName, CancellationToken ct = default)
        => Reply([c, certName], () => false, ct);
    public Task<string?> GetCertificateThumbprintAsync(SqlConnection c, string certName, CancellationToken ct = default)
        => Reply<string?>([c, certName], () => null, ct);
    public Task<bool> LoginExistsAsync(SqlConnection c, string loginName, CancellationToken ct = default)
        => Reply([c, loginName], () => false, ct);
    public Task CreateEndpointLoginFromCertificateAsync(SqlConnection c, string loginName, string certName, CancellationToken ct = default)
        => Reply([c, loginName, certName], null, ct);
    public bool EndpointExists { get; set; }
    public Task<bool> EndpointExistsAsync(SqlConnection c, string endpointName, CancellationToken ct = default)
        => Reply([c, endpointName], () => EndpointExists, ct);
    public Task CreateEndpointAsync(SqlConnection c, string endpointName, int port, string certName, string algorithm, CancellationToken ct = default)
        => Reply([c, endpointName, port, certName, algorithm], null, ct);
    public Task GrantEndpointConnectAsync(SqlConnection c, string endpointName, string login, CancellationToken ct = default)
        => Reply([c, endpointName, login], null, ct);
    public Task<bool> AvailabilityGroupExistsAsync(SqlConnection c, string agName, CancellationToken ct = default)
        => Reply([c, agName], () => AgExistsResolver is not null ? AgExistsResolver(c, agName) : false, ct);
    public Task CreateAvailabilityGroupAsync(SqlConnection c, AgTopologyConfig topology, CancellationToken ct = default)
        => Reply([c, topology], null, ct);
    /// <summary>Replicas removed from / added to the AG on the primary, local AGs dropped (by host).</summary>
    public readonly List<string> RemovedReplicas = [];
    public readonly List<string> AddedReplicas = [];
    public readonly List<string> DroppedLocalAgHosts = [];
    public List<string> AgDatabaseNames { get; set; } = [];
    public List<HeldLogInfo> HeldLogs { get; set; } = [];

    public Task RemoveReplicaAsync(SqlConnection c, string agName, string replica, CancellationToken ct = default)
        => Reply([c, agName, replica], () => RemovedReplicas.Add(replica), ct);

    public Task AddReplicaAsync(SqlConnection c, string agName, AgReplicaConfig replica, CancellationToken ct = default)
        => Reply([c, agName, replica], () => AddedReplicas.Add(replica.Name), ct);

    public Task DropLocalAvailabilityGroupAsync(SqlConnection c, string agName, CancellationToken ct = default)
        => Reply([c, agName], () => DroppedLocalAgHosts.Add(c.DataSource ?? string.Empty), ct);

    public Task<List<string>> GetAgDatabaseNamesAsync(SqlConnection c, string agName, CancellationToken ct = default)
        => Reply([c, agName], () => AgDatabaseNames, ct);
    public Task<List<HeldLogInfo>> GetLogsHeldByReplicasAsync(SqlConnection c, CancellationToken ct = default)
        => Reply([c], () => HeldLogs, ct);

    public Task JoinAvailabilityGroupAsync(SqlConnection c, string agName, CancellationToken ct = default)
        => Reply([c, agName], () => JoinHosts.Add(c.DataSource ?? string.Empty), ct);
    public Task GrantCreateAnyDatabaseAsync(SqlConnection c, string agName, CancellationToken ct = default)
        => Reply([c, agName], null, ct);
    public bool DatabaseExistsOnPrimary { get; set; }
    public Task<bool> DatabaseExistsOnPrimaryAsync(SqlConnection c, string database, CancellationToken ct = default)
        => Reply([c, database], () => DatabaseExistsOnPrimary, ct);
    public Task<string?> GetDatabaseAgNameAsync(SqlConnection c, string database, CancellationToken ct = default)
        => Reply<string?>([c, database], () => null, ct);
    /// <summary>Set, the initialization backup runs until it completes.</summary>
    public TaskCompletionSource? BackupGate { get; set; }
    public async Task<bool> PrepareDatabaseForAgAsync(SqlConnection c, string database, string backupPath, CancellationToken ct = default)
    {
        await Reply([c, database, backupPath], () => PrepareDatabaseCalls.Add(database), ct);
        if (BackupGate is { } gate)
            await gate.Task;
        // As the engine: the backup starts the log chain.
        var taken = !LogChainEstablished;
        LogChainEstablished = true;
        return taken;
    }
    public Task<bool> HasLogChainAsync(SqlConnection c, string database, CancellationToken ct = default)
        => Reply([c, database], () => LogChainEstablished, ct);
    public double? RunningBackupProgress { get; set; }
    public readonly List<string> SetSynchronousCommitCalls = [];
    public Task SetSynchronousCommitAsync(SqlConnection c, string agName, string replica, CancellationToken ct = default)
        => Reply([c, agName, replica], () => SetSynchronousCommitCalls.Add(replica), ct);
    public readonly List<string> SetAsynchronousCommitCalls = [];
    public Task SetAsynchronousCommitAsync(SqlConnection c, string agName, string replica, CancellationToken ct = default)
        => Reply([c, agName, replica], () => SetAsynchronousCommitCalls.Add(replica), ct);
    public Task<double?> GetBackupProgressAsync(SqlConnection c, string database, CancellationToken ct = default)
        => Reply([c, database], () => RunningBackupProgress, ct);
    public List<BackupChainEntry> BackupChain { get; set; } = [];
    public Task<List<BackupChainEntry>> GetBackupChainAsync(SqlConnection c, string database, int limit, CancellationToken ct = default)
        => Reply([c, database, limit], () => BackupChain.Take(limit).ToList(), ct);
    public readonly List<string> AddDatabaseCalls = [];
    public Task AddDatabaseToAgAsync(SqlConnection c, string agName, string database, CancellationToken ct = default)
        => Reply([c, agName, database], () =>
        {
            // As the engine: without a log chain the database is not added (error 1475).
            if (!LogChainEstablished)
                throw SqlExceptions.WithNumbers(1475);
            AddDatabaseCalls.Add(database);
        }, ct);
    public Task RemoveDatabaseFromAgAsync(SqlConnection c, string agName, string database, CancellationToken ct = default)
        => Reply([c, agName, database], () => RemoveDatabaseFromAgCalls.Add((agName, database)), ct);
    /// <summary>(host, database) of every secondary copy dropped, and (host, replica) of every seeding
    /// requested on a primary.</summary>
    public readonly List<(string Host, string Database)> DropSecondaryCopyCalls = [];
    public readonly List<(string Host, string Replica, bool CancelRunning)> SeedingRequests = [];
    /// <summary>Databases whose seeding towards a replica still runs; none by default.</summary>
    public Func<string, List<string>> RunningSeedingsResolver { get; set; } = _ => [];
    public Task<List<string>> GetRunningSeedingsAsync(SqlConnection c, string agName, string replica, CancellationToken ct = default)
        => Reply([c, agName, replica], () => RunningSeedingsResolver(replica), ct);
    /// <summary>Latest seeding per replica; none by default.</summary>
    public Func<string, ReplicaSeedingInfo?> ReplicaSeedingResolver { get; set; } = _ => null;
    public Task<ReplicaSeedingInfo?> GetReplicaSeedingAsync(SqlConnection c, string agName, string database, string replica, CancellationToken ct = default)
        => Reply([c, agName, database, replica], () => ReplicaSeedingResolver(replica), ct);

    /// <summary>File space per connection (empty by default: the space check is skipped).</summary>
    public Func<SqlConnection, List<DatabaseFileSpace>> FileSpaceResolver { get; set; } = _ => [];

    /// <summary>Makes the drop refuse the copy (online and writable outside the AG) on the
    /// connections it returns true for.</summary>
    public Func<SqlConnection, bool>? DropSecondaryCopyRefused { get; set; }

    /// <summary>Makes the drop fail with this exception (none by default).</summary>
    public Exception? DropSecondaryCopyFailure { get; set; }

    public Task DropSecondaryCopyAsync(SqlConnection c, string database, CancellationToken ct = default)
        => Reply([c, database], () =>
        {
            DropSecondaryCopyCalls.Add((c.DataSource ?? string.Empty, database));
            if (DropSecondaryCopyFailure is { } failure)
                throw failure;
            if (DropSecondaryCopyRefused?.Invoke(c) == true)
                throw new SecondaryCopyNotDroppedException(database, new InvalidOperationException("fake: 51010"));
        }, ct);

    /// <summary>User databases per connection (none by default: a blank replica).</summary>
    public Func<SqlConnection, List<string>> UserDatabasesResolver { get; set; } = _ => [];

    public Task<List<string>> GetUserDatabaseNamesAsync(SqlConnection c, CancellationToken ct = default)
        => Reply([c], () => UserDatabasesResolver(c), ct);

    public Task RequestSeedingAsync(SqlConnection c, string agName, string replica, CancellationToken ct = default, bool cancelRunning = false)
        => Reply([c, agName, replica, cancelRunning], () => SeedingRequests.Add((c.DataSource ?? string.Empty, replica, cancelRunning)), ct);

    public Task<List<DatabaseFileSpace>> GetDatabaseFileSpaceAsync(SqlConnection c, string database, CancellationToken ct = default)
        => Reply([c, database], () => FileSpaceResolver(c), ct);

    /// <summary>(host, database) of every log backup, (host, folder, cutoff) of every cleanup.</summary>
    public readonly List<(string Host, string Database)> BackupLogCalls = [];
    public readonly List<(string Host, string Folder, DateTime Cutoff)> DeleteOldBackupsCalls = [];
    public bool BackupLogFails { get; set; }
    /// <summary>What a failing log backup throws; an unspecified failure by default.</summary>
    public Exception? BackupLogException { get; set; }
    public LogUsageInfo? LogUsageAfterBackup { get; set; }

    public Task<string> BackupLogAsync(SqlConnection c, string database, string folder, DateTime utcNow, CancellationToken ct = default,
        TimeSpan? timeout = null)
        => Reply<string>([c, database, folder, utcNow, timeout], () =>
        {
            if (BackupLogFails)
                throw BackupLogException ?? new InvalidOperationException("fake: the backup volume is full");
            BackupLogCalls.Add((c.DataSource ?? string.Empty, database));
            // Once backed up, the log has room again — unless the secondaries still hold it.
            if (LogUsage is { } usage)
                LogUsage = LogUsageAfterBackup ?? usage with { PercentUsed = 3, ReuseWait = "NOTHING" };
            return $"{folder}/{database}.trn";
        }, ct);

    public Task DeleteOldBackupsAsync(SqlConnection c, string folder, string extension, DateTime cutoff, CancellationToken ct = default)
        => Reply([c, folder, extension, cutoff], () => DeleteOldBackupsCalls.Add((c.DataSource ?? string.Empty, folder, cutoff)), ct);

    /// <summary>Log usage returned for any database; null by default.</summary>
    public LogUsageInfo? LogUsage { get; set; }
    public Task<LogUsageInfo?> GetLogUsageAsync(SqlConnection c, string database, CancellationToken ct = default)
        => Reply([c, database], () => LogUsage, ct);

    public Task SuspendDataMovementAsync(SqlConnection c, string database, CancellationToken ct = default)
        => Reply([c, database], () => SuspendDataMovementCalls.Add(database), ct);
    /// <summary>Makes HADR RESUME throw (a copy no longer joined to the AG).</summary>
    public bool ResumeFails { get; set; }

    public Task ResumeDataMovementAsync(SqlConnection c, string database, CancellationToken ct = default)
        => Reply([c, database], () =>
        {
            if (ResumeFails)
                throw new InvalidOperationException("fake: the database is not joined to an availability group");
            ResumeDataMovementCalls.Add(database);
        }, ct);
    public Task SetRequiredSyncSecondariesAsync(SqlConnection c, string agName, int count, CancellationToken ct = default)
        => Reply([c, agName, count], () => SetRequiredSyncCalls.Add((agName, count)), ct);
    public int? RequiredSyncSecondaries { get; set; }
    public Task<int?> GetRequiredSyncSecondariesAsync(SqlConnection c, string agName, CancellationToken ct = default)
        => Reply([c, agName], () => RequiredSyncSecondaries, ct);
    public Task<List<AgReplicaStateInfo>> GetReplicaStatesAsync(SqlConnection c, string agName, CancellationToken ct = default)
        => Reply([c, agName], () => ReplicaStatesResolver is not null ? ReplicaStatesResolver(c) : new List<AgReplicaStateInfo>(), ct);
    public Task<List<AgDatabaseStateInfo>> GetDatabaseStatesAsync(SqlConnection c, string agName, CancellationToken ct = default)
        => Reply([c, agName], () => DatabaseStatesResolver is not null ? DatabaseStatesResolver(c) : DatabaseStates, ct);
    public Task<List<AgDatabaseStateInfo>> GetLocalLogPositionsAsync(SqlConnection c, string agName, CancellationToken ct = default)
        => Reply([c, agName], () => DatabaseStatesResolver is not null ? DatabaseStatesResolver(c) : DatabaseStates, ct);
    public Task<bool> IsPrimaryAsync(SqlConnection c, string agName, CancellationToken ct = default)
        => Reply([c, agName], () => false, ct);
    /// <summary>Every read-only routing list configured on a primary, in order.</summary>
    public readonly List<List<string>> ReadOnlyRoutingLists = [];
    public bool ReadOnlyRoutingFails { get; set; }

    public Task ConfigureReadOnlyRoutingAsync(SqlConnection c, string agName, string primaryName, List<string> secondaryNames, string headlessService, string ns, CancellationToken ct = default,
        bool endWithPrimary = false)
        => Reply([c, agName, primaryName, secondaryNames, headlessService, ns, endWithPrimary],
            () =>
            {
                if (ReadOnlyRoutingFails)
                    throw new InvalidOperationException("the routing list was refused");
                ReadOnlyRoutingLists.Add(endWithPrimary ? [.. secondaryNames, primaryName] : [.. secondaryNames]);
            }, ct);
    public Task SetBackupPreferenceAsync(SqlConnection c, string agName, string preference, CancellationToken ct = default)
        => Reply([c, agName, preference], () =>
        {
            BackupPreference = SqlAgManager.ToSqlBackupPreference(preference);
            SetBackupPreferenceCalls.Add(preference);
        }, ct);

    public readonly List<string> SetBackupPreferenceCalls = [];
    public string? BackupPreference { get; set; } = "SECONDARY";
    public Task<string?> GetBackupPreferenceAsync(SqlConnection c, string agName, CancellationToken ct = default)
        => Reply([c, agName], () => BackupPreference, ct);

    /// <summary>Configuration sequence number per connection (a planned failover requires equal numbers); equal by default.</summary>
    public Func<SqlConnection, long?> SequenceNumberResolver { get; set; } = _ => 1;
    public Task<long?> GetAgSequenceNumberAsync(SqlConnection c, string agName, CancellationToken ct = default)
        => Reply([c, agName], () => SequenceNumberResolver(c), ct);

    /// <summary>Database-level extended properties, keyed by (host, database, name).</summary>
    public Dictionary<(string Database, string Name), string> DatabaseProperties { get; } = [];

    public Task<string?> ReadDatabasePropertyAsync(SqlConnection connection, string database, string name, CancellationToken ct = default)
        => Reply([connection, database, name], () => DatabaseProperties.TryGetValue((database, name), out var v) ? v : null, ct);

    public Task WriteDatabasePropertyAsync(SqlConnection connection, string database, string name, string? value, CancellationToken ct = default)
        => Reply([connection, database, name, value], () =>
        {
            if (value is null) DatabaseProperties.Remove((database, name));
            else DatabaseProperties[(database, name)] = value;
        }, ct);
}
