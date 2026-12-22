using Microsoft.Data.SqlClient;

namespace MsSqlOperator.Services.SqlServer;

public partial class SqlAgManager
{
    /// <summary>
    /// Everything a health pass wants to know from a replica, in one round trip — it took six or
    /// seven, each of which could hang on its own. What decides the failover comes first: the version,
    /// the AG and the role, then the replicas and the databases; the space of the volumes and logs last.
    /// A primary describes the whole group; the views of a secondary are only right about itself, and
    /// only its own rows are read. The states are ordered, so that two reads of an unchanged AG compare
    /// row by row.
    /// </summary>
    private const string HealthQuery = $"""
        SET NOCOUNT ON;
        DECLARE @group uniqueidentifier, @required int, @preference nvarchar(60), @role nvarchar(60);
        SELECT @group = group_id, @required = required_synchronized_secondaries_to_commit, @preference = automated_backup_preference_desc
        FROM sys.availability_groups WHERE name = @name;
        SELECT @role = role_desc FROM sys.dm_hadr_availability_replica_states WHERE group_id = @group AND is_local = 1;
        SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion')), CAST(CASE WHEN @group IS NULL THEN 0 ELSE 1 END AS bit),
               @role, @required, @preference;

        {ReplicaStatesQuery}
            AND (@role = 'PRIMARY' OR ars.is_local = 1)
        ORDER BY ar.replica_server_name;

        {DatabaseStatesQuery}
            AND (@role = 'PRIMARY' OR drs.is_local = 1)
        ORDER BY d.name, ar.replica_server_name;

        -- The directory of each volume under /var/opt/mssql, asked of a few of its files: every file of a
        -- volume reports the totals of that volume, and there can be a thousand of them.
        SELECT f.directory, MAX(vs.total_bytes), MIN(vs.available_bytes)
        FROM (SELECT p.directory, mf.database_id, mf.file_id,
                     ROW_NUMBER() OVER (PARTITION BY p.directory ORDER BY CASE d.state WHEN 0 THEN 0 ELSE 1 END, mf.database_id, mf.file_id) AS n
              FROM sys.master_files mf
              JOIN sys.databases d ON d.database_id = mf.database_id
              CROSS APPLY (SELECT LEFT(mf.physical_name, CHARINDEX('/', mf.physical_name + '/', LEN('/var/opt/mssql/') + 1)) AS directory) p) f
        CROSS APPLY sys.dm_os_volume_stats(f.database_id, f.file_id) vs
        WHERE f.n <= 3
        GROUP BY f.directory;

        IF @role = 'PRIMARY'
        {LogUsageQuery}
        WHERE d.replica_id IN (SELECT replica_id FROM sys.availability_replicas WHERE group_id = @group);
        """;

    public async Task<ReplicaHealthRead> ReadReplicaHealthAsync(SqlConnection connection, string agName, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = HealthQuery;
        cmd.Parameters.Add("@name", System.Data.SqlDbType.NVarChar, 128).Value = agName;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        var read = new ReplicaHealthRead(
            ProductVersion: reader.IsDBNull(0) ? null : reader.GetString(0),
            HasAvailabilityGroup: reader.GetBoolean(1),
            Role: reader.IsDBNull(2) ? null : reader.GetString(2),
            RequiredSynchronizedSecondaries: reader.IsDBNull(3) ? null : reader.GetInt32(3),
            BackupPreference: reader.IsDBNull(4) ? null : reader.GetString(4));

        try
        {
            await reader.NextResultAsync(ct);
            var replicas = await ReadReplicaStatesAsync(reader, ct);
            await reader.NextResultAsync(ct);
            read = read with { ReplicaStates = replicas, DatabaseStates = await ReadDatabaseStatesAsync(reader, ct) };
        }
        catch (Exception) when (!ct.IsCancellationRequested && read.HasAvailabilityGroup && !read.IsPrimary)
        {
            // The states of a secondary are a fallback, for when no primary answers: without them it
            // is still reachable, with a known role. Those of a primary are the health itself.
            return read;
        }

        try
        {
            await reader.NextResultAsync(ct);
            var volumes = new List<FileVolumeInfo>();
            while (await reader.ReadAsync(ct))
                volumes.Add(new FileVolumeInfo(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
            read = read with { Volumes = volumes };

            if (read.IsPrimary && await reader.NextResultAsync(ct))
            {
                var logs = new Dictionary<string, LogUsageInfo>(StringComparer.OrdinalIgnoreCase);
                while (await reader.ReadAsync(ct))
                    logs[reader.GetString(0)] = ReadLogUsage(reader);
                read = read with { LogUsage = logs };
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // The space on the volumes says nothing about the health of the replica.
        }
        return read;
    }
}
