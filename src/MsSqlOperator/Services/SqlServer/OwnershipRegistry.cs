using System.Data;
using Microsoft.Data.SqlClient;

namespace MsSqlOperator.Services.SqlServer;

/// <summary>The custom resource that owns something on a server.</summary>
public sealed record ResourceOwner(string Kind, string Namespace, string Name, string Uid)
{
    public override string ToString() => $"{Kind} {Namespace}/{Name}";
}

/// <summary>A login the operator owns on a server, and the server grants it made for it.</summary>
/// <param name="Principal">The login.</param>
/// <param name="Owner">The custom resource that owns it.</param>
/// <param name="ServerGrants">JSON of the server roles and permissions granted by the operator; null
/// before any.</param>
public sealed record OwnedPrincipal(string Principal, ResourceOwner Owner, string? ServerGrants);

/// <summary>The original value of a server setting the operator changed.</summary>
public sealed record OwnedSetting(string Setting, long OriginalValue, ResourceOwner Owner);

/// <summary>What a resource changed on a server.</summary>
public sealed record OwnedChanges(List<OwnedSetting> Settings, List<int> TraceFlags);

/// <summary>
/// What the operator owns on a server, recorded in that server's <c>msdb.mssqlop</c> —
/// msdb is not replicated, so each replica carries its own. The CR status held these records alone:
/// a CR recreated by GitOps, or a status lost, forgot what had been granted and could never revoke
/// it. They are rebuilt from here.
/// </summary>
public interface ISqlOwnershipRegistry
{
    /// <summary>
    /// Claims <paramref name="principal"/> for <paramref name="owner"/> unless another resource owns
    /// it; returns the record as it stands after the claim — owned by someone else when that is the
    /// case (the caller then refuses, the login untouched).
    /// </summary>
    Task<OwnedPrincipal> ClaimPrincipalAsync(SqlConnection connection, string principal, ResourceOwner owner, CancellationToken ct = default);

    /// <summary>The record of <paramref name="principal"/>, or null when the operator owns no such login here.</summary>
    Task<OwnedPrincipal?> GetPrincipalAsync(SqlConnection connection, string principal, CancellationToken ct = default);

    /// <summary>Hands <paramref name="principal"/> over from the owner of UID <paramref name="formerUid"/>
    /// (gone) to <paramref name="owner"/>; false when the record changed meanwhile.</summary>
    Task<bool> TakeOverPrincipalAsync(SqlConnection connection, string principal, string formerUid, ResourceOwner owner, CancellationToken ct = default);

    /// <summary>Records the server grants the operator made for <paramref name="principal"/> (owner checked).</summary>
    Task RecordServerGrantsAsync(SqlConnection connection, string principal, string ownerUid, string serverGrants, CancellationToken ct = default);

    /// <summary>Forgets <paramref name="principal"/> once its login is dropped (owner checked).</summary>
    Task ReleasePrincipalAsync(SqlConnection connection, string principal, string ownerUid, CancellationToken ct = default);

    /// <summary>Records the value a setting had before the operator first changed it; an earlier record wins.</summary>
    Task RecordOriginalSettingAsync(SqlConnection connection, string setting, long originalValue, ResourceOwner owner, CancellationToken ct = default);

    /// <summary>The settings and the trace flags recorded for <paramref name="owner"/> — by its UID, or by
    /// its kind, namespace and name: a configuration recreated by GitOps keeps its name, not its UID.</summary>
    Task<OwnedChanges> GetOwnedChangesAsync(SqlConnection connection, ResourceOwner owner, CancellationToken ct = default);

    /// <summary>Forgets everything <see cref="GetOwnedChangesAsync"/> returns, once it is all put back.</summary>
    Task ForgetOwnedChangesAsync(SqlConnection connection, ResourceOwner owner, CancellationToken ct = default);

    /// <summary>Forgets a setting once its original value is back.</summary>
    Task ForgetSettingAsync(SqlConnection connection, string setting, ResourceOwner owner, CancellationToken ct = default);

    /// <summary>Records a trace flag the operator turned on; an earlier record wins.</summary>
    Task RecordTraceFlagAsync(SqlConnection connection, int traceFlag, ResourceOwner owner, CancellationToken ct = default);

    /// <summary>Forgets a trace flag once it is turned off.</summary>
    Task ForgetTraceFlagAsync(SqlConnection connection, int traceFlag, ResourceOwner owner, CancellationToken ct = default);
}

public sealed class SqlOwnershipRegistry : ISqlOwnershipRegistry
{
    // Expires: a server re-provisioned on blank volumes lost its msdb and kept its name.
    private readonly SchemaReadiness _schema = new();

    /// <summary>Runs one statement on the schema. When the schema is not there after all (error 208: msdb
    /// was created again under the same server name), it is created and the statement runs once more. None
    /// of them opens a transaction: one left open by the error would hold its locks with the session.</summary>
    private async Task<T> RunAsync<T>(SqlConnection connection, string sql, Action<SqlCommand> bind,
        Func<SqlCommand, Task<T>> execute, CancellationToken ct)
    {
        await _schema.EnsureAsync(connection, ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        bind(cmd);
        try
        {
            return await execute(cmd);
        }
        catch (SqlException ex) when (SchemaReadiness.IsMissingSchema(ex) && !ct.IsCancellationRequested)
        {
            _schema.Invalidate(connection);
            await _schema.EnsureAsync(connection, ct);
            return await execute(cmd);
        }
    }

    private Task<int> WriteAsync(SqlConnection connection, string sql, Action<SqlCommand> bind, CancellationToken ct)
        => RunAsync(connection, sql, bind, cmd => cmd.ExecuteNonQueryAsync(ct), ct);

    private static void AddOwner(SqlCommand cmd, ResourceOwner owner)
    {
        cmd.AddText("@kind", owner.Kind, 64);
        cmd.AddText("@ns", owner.Namespace, 253);
        cmd.AddText("@name", owner.Name, 253);
        AddUid(cmd, "@uid", owner.Uid);
    }

    private static void AddUid(SqlCommand cmd, string parameter, string uid) => cmd.AddText(parameter, uid, 64);

    private const string PrincipalColumns = "principal, owner_kind, owner_namespace, owner_name, owner_uid, server_grants";

    /// <summary>A record of the owner: same UID, or same kind, namespace and name (a recreation).</summary>
    private const string OwnedBy = "(owner_uid = @uid OR (owner_kind = @kind AND owner_namespace = @ns AND owner_name = @name))";

    private static async Task<OwnedPrincipal?> ReadPrincipalAsync(SqlCommand cmd, CancellationToken ct)
    {
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return !await reader.ReadAsync(ct) ? null : new OwnedPrincipal(
            reader.GetString(0),
            new ResourceOwner(reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)),
            reader.IsDBNull(5) ? null : reader.GetString(5));
    }

    public async Task<OwnedPrincipal> ClaimPrincipalAsync(SqlConnection connection, string principal, ResourceOwner owner, CancellationToken ct = default)
        => await RunAsync(connection, $"""
            INSERT INTO msdb.mssqlop.owned_principal (principal, owner_kind, owner_namespace, owner_name, owner_uid, recorded_at)
            SELECT @principal, @kind, @ns, @name, @uid, SYSUTCDATETIME()
            WHERE NOT EXISTS (SELECT 1 FROM msdb.mssqlop.owned_principal WITH (UPDLOCK, HOLDLOCK) WHERE principal = @principal);
            SELECT {PrincipalColumns} FROM msdb.mssqlop.owned_principal WHERE principal = @principal;
            """,
            cmd =>
            {
                cmd.AddSysname("@principal", principal);
                AddOwner(cmd, owner);
            },
            cmd => ReadPrincipalAsync(cmd, ct), ct)
           ?? throw new InvalidOperationException($"The ownership record of login {principal} could not be read back.");

    public Task<OwnedPrincipal?> GetPrincipalAsync(SqlConnection connection, string principal, CancellationToken ct = default)
        => RunAsync(connection, $"SELECT {PrincipalColumns} FROM msdb.mssqlop.owned_principal WHERE principal = @principal",
            cmd => cmd.AddSysname("@principal", principal), cmd => ReadPrincipalAsync(cmd, ct), ct);

    public async Task<bool> TakeOverPrincipalAsync(SqlConnection connection, string principal, string formerUid, ResourceOwner owner,
        CancellationToken ct = default)
        => await WriteAsync(connection, """
            UPDATE msdb.mssqlop.owned_principal
            SET owner_kind = @kind, owner_namespace = @ns, owner_name = @name, owner_uid = @uid, recorded_at = SYSUTCDATETIME()
            WHERE principal = @principal AND owner_uid = @former
            """,
            cmd =>
            {
                cmd.AddSysname("@principal", principal);
                AddUid(cmd, "@former", formerUid);
                AddOwner(cmd, owner);
            }, ct) == 1;

    public Task RecordServerGrantsAsync(SqlConnection connection, string principal, string ownerUid, string serverGrants,
        CancellationToken ct = default)
        => WriteAsync(connection, """
            UPDATE msdb.mssqlop.owned_principal SET server_grants = @grants, recorded_at = SYSUTCDATETIME()
            WHERE principal = @principal AND owner_uid = @uid
            """,
            cmd =>
            {
                cmd.AddSysname("@principal", principal);
                AddUid(cmd, "@uid", ownerUid);
                cmd.AddText("@grants", serverGrants, 4000);
            }, ct);

    public Task ReleasePrincipalAsync(SqlConnection connection, string principal, string ownerUid, CancellationToken ct = default)
        => WriteAsync(connection, "DELETE FROM msdb.mssqlop.owned_principal WHERE principal = @principal AND owner_uid = @uid",
            cmd =>
            {
                cmd.AddSysname("@principal", principal);
                AddUid(cmd, "@uid", ownerUid);
            }, ct);

    public Task RecordOriginalSettingAsync(SqlConnection connection, string setting, long originalValue, ResourceOwner owner,
        CancellationToken ct = default)
        => WriteAsync(connection, """
            IF NOT EXISTS (SELECT 1 FROM msdb.mssqlop.owned_setting WHERE setting = @setting)
                INSERT INTO msdb.mssqlop.owned_setting (setting, original_value, owner_kind, owner_namespace, owner_name, owner_uid, recorded_at)
                VALUES (@setting, @value, @kind, @ns, @name, @uid, SYSUTCDATETIME());
            """,
            cmd =>
            {
                cmd.AddSysname("@setting", setting);
                cmd.Parameters.Add("@value", SqlDbType.BigInt).Value = originalValue;
                AddOwner(cmd, owner);
            }, ct);

    public Task<OwnedChanges> GetOwnedChangesAsync(SqlConnection connection, ResourceOwner owner, CancellationToken ct = default)
        => RunAsync(connection, $"""
            SELECT setting, original_value, owner_kind, owner_namespace, owner_name, owner_uid
            FROM msdb.mssqlop.owned_setting WHERE {OwnedBy};
            SELECT traceflag FROM msdb.mssqlop.owned_traceflag WHERE {OwnedBy} ORDER BY traceflag;
            """,
            cmd => AddOwner(cmd, owner),
            async cmd =>
            {
                var owned = new OwnedChanges([], []);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    owned.Settings.Add(new OwnedSetting(reader.GetString(0), reader.GetInt64(1),
                        new ResourceOwner(reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5))));
                await reader.NextResultAsync(ct);
                while (await reader.ReadAsync(ct))
                    owned.TraceFlags.Add(reader.GetInt32(0));
                return owned;
            }, ct);

    public Task ForgetOwnedChangesAsync(SqlConnection connection, ResourceOwner owner, CancellationToken ct = default)
        => WriteAsync(connection, $"""
            DELETE FROM msdb.mssqlop.owned_setting WHERE {OwnedBy};
            DELETE FROM msdb.mssqlop.owned_traceflag WHERE {OwnedBy};
            """, cmd => AddOwner(cmd, owner), ct);

    public Task ForgetSettingAsync(SqlConnection connection, string setting, ResourceOwner owner, CancellationToken ct = default)
        => WriteAsync(connection, $"DELETE FROM msdb.mssqlop.owned_setting WHERE setting = @setting AND {OwnedBy}",
            cmd =>
            {
                cmd.AddSysname("@setting", setting);
                AddOwner(cmd, owner);
            }, ct);

    public Task RecordTraceFlagAsync(SqlConnection connection, int traceFlag, ResourceOwner owner, CancellationToken ct = default)
        => WriteAsync(connection, """
            IF NOT EXISTS (SELECT 1 FROM msdb.mssqlop.owned_traceflag WHERE traceflag = @flag)
                INSERT INTO msdb.mssqlop.owned_traceflag (traceflag, owner_kind, owner_namespace, owner_name, owner_uid, recorded_at)
                VALUES (@flag, @kind, @ns, @name, @uid, SYSUTCDATETIME());
            """,
            cmd =>
            {
                cmd.Parameters.Add("@flag", SqlDbType.Int).Value = traceFlag;
                AddOwner(cmd, owner);
            }, ct);

    public Task ForgetTraceFlagAsync(SqlConnection connection, int traceFlag, ResourceOwner owner, CancellationToken ct = default)
        => WriteAsync(connection, $"DELETE FROM msdb.mssqlop.owned_traceflag WHERE traceflag = @flag AND {OwnedBy}",
            cmd =>
            {
                cmd.Parameters.Add("@flag", SqlDbType.Int).Value = traceFlag;
                AddOwner(cmd, owner);
            }, ct);
}
