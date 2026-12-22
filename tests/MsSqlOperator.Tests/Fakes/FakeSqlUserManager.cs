using Microsoft.Data.SqlClient;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.Tests.Fakes;

/// <summary>Hand-written fake for <see cref="ISqlUserManager"/>: records the mutating calls (with
/// their arguments) for interaction assertions, and serves configurable results for the queries.</summary>
public sealed class FakeSqlUserManager : FakeBase, ISqlUserManager
{
    // Recorded mutating calls.
    public readonly List<(string Login, string Pwd, string? DefaultDb, bool CheckPolicy, bool CheckExpiration, byte[]? Sid)> CreateLoginCalls = [];
    public readonly List<(string Login, string Pwd)> AlterLoginPasswordCalls = [];
    public readonly List<(string Db, string User, string Login)> CreateDatabaseUserCalls = [];
    public readonly List<(string Db, string User, string Role)> AddRoleMemberCalls = [];
    public readonly List<(string Db, string User, string Schema, string Permission)> GrantSchemaPermissionCalls = [];
    public readonly List<(string Login, string Permission)> GrantServerPermissionCalls = [];
    public readonly List<(string Login, string Role)> AddServerRoleMemberCalls = [];
    public readonly List<string> DropLoginCalls = [];
    public readonly List<(string Db, string User)> DropDatabaseUserCalls = [];
    public readonly List<(string Db, string User)> TransferSchemaOwnershipCalls = [];
    public readonly List<string> DisableLoginCalls = [];
    public readonly List<string> EnableLoginCalls = [];
    public readonly List<string> KillSessionsCalls = [];
    public readonly List<(string Old, string New)> RenameLoginCalls = [];
    public readonly List<(string Login, string Role)> DropServerRoleMemberCalls = [];
    public readonly List<(string Login, string Permission)> RevokeServerPermissionCalls = [];
    public readonly List<(string Db, string User, string Role)> DropRoleMemberCalls = [];
    public readonly List<(string Db, string User, string Schema, string Permission)> RevokeSchemaPermissionCalls = [];

    // Configurable query results.
    public Func<string, bool> LoginExists { get; set; } = _ => false;
    public Func<string, string, bool> DatabaseUserExists { get; set; } = (_, _) => false;
    public Func<string, string, List<string>> DatabaseRoleMemberships { get; set; } = (_, _) => [];
    public Func<string, List<string>> ServerRoleMemberships { get; set; } = _ => [];
    public byte[]? LoginSid { get; set; }
    /// <summary>PWDCOMPARE result: by default the stored password always matches (no ALTER).</summary>
    public Func<string, string, bool> PasswordMatches { get; set; } = (_, _) => true;
    public bool? LoginEnabled { get; set; }
    public int KillSessionsResult { get; set; }

    public Task<bool> LoginExistsAsync(SqlConnection connection, string loginName, CancellationToken ct = default)
        => Reply([connection, loginName], () => LoginExists(loginName), ct);

    public Task CreateLoginAsync(SqlConnection connection, string loginName, string password, string? defaultDatabase = null,
        bool checkPolicy = true, bool checkExpiration = false, byte[]? sid = null, CancellationToken ct = default)
        => Reply([connection, loginName, password, defaultDatabase, checkPolicy, checkExpiration, sid],
            () => CreateLoginCalls.Add((loginName, password, defaultDatabase, checkPolicy, checkExpiration, sid)), ct);

    public Task AlterLoginPasswordAsync(SqlConnection connection, string loginName, string password, CancellationToken ct = default)
        => Reply([connection, loginName, password], () => AlterLoginPasswordCalls.Add((loginName, password)), ct);

    public Task<byte[]?> GetLoginSidAsync(SqlConnection connection, string loginName, CancellationToken ct = default)
        => Reply([connection, loginName], () => LoginSid, ct);

    public Task DisableLoginAsync(SqlConnection connection, string loginName, CancellationToken ct = default)
        => Reply([connection, loginName], () => DisableLoginCalls.Add(loginName), ct);

    public Task EnableLoginAsync(SqlConnection connection, string loginName, CancellationToken ct = default)
        => Reply([connection, loginName], () => EnableLoginCalls.Add(loginName), ct);

    public Task<int> KillSessionsAsync(SqlConnection connection, string loginName, CancellationToken ct = default)
        => Reply<int>([connection, loginName], () =>
        {
            KillSessionsCalls.Add(loginName);
            return KillSessionsResult;
        }, ct);

    public Task<bool?> IsLoginEnabledAsync(SqlConnection connection, string loginName, CancellationToken ct = default)
        => Reply([connection, loginName], () => LoginEnabled, ct);

    public Task<List<string>> GetServerRoleMembershipsAsync(SqlConnection connection, string loginName, CancellationToken ct = default)
        => Reply([connection, loginName], () => ServerRoleMemberships(loginName), ct);

    public Task<List<string>> GetDatabaseRoleMembershipsAsync(SqlConnection connection, string database, string userName, CancellationToken ct = default)
        => Reply([connection, database, userName], () => DatabaseRoleMemberships(database, userName), ct);

    public Task<Dictionary<string, List<string>>> GetDatabaseUserRolesAsync(SqlConnection connection,
        IReadOnlyCollection<string> databases, string userName, CancellationToken ct = default)
        => Reply([connection, databases, userName], () => databases
            .Where(db => DatabaseUserExists(db, userName))
            .ToDictionary(db => db, db => DatabaseRoleMemberships(db, userName), StringComparer.OrdinalIgnoreCase), ct);

    /// <summary>The records on the database users, by (database, user).</summary>
    public readonly Dictionary<(string Db, string User), (string OwnerUid, string Grants)> UserGrants = [];

    public Task<(string? OwnerUid, string? Grants)> ReadUserGrantsAsync(SqlConnection connection, string database, string userName, CancellationToken ct = default)
        => Reply([connection, database, userName],
            () => UserGrants.TryGetValue((database, userName), out var r) ? ((string?)r.OwnerUid, (string?)r.Grants) : (null, null), ct);

    public Task WriteUserGrantsAsync(SqlConnection connection, string database, string userName, string ownerUid, string? grants, CancellationToken ct = default)
        => Reply([connection, database, userName, ownerUid, grants], () =>
        {
            if (grants is null) UserGrants.Remove((database, userName));
            else UserGrants[(database, userName)] = (ownerUid, grants);
        }, ct);

    public Task<bool> DatabaseUserExistsAsync(SqlConnection connection, string database, string userName, CancellationToken ct = default)
        => Reply([connection, database, userName], () => DatabaseUserExists(database, userName), ct);

    public Task CreateDatabaseUserAsync(SqlConnection connection, string database, string userName, string loginName, CancellationToken ct = default)
        => Reply([connection, database, userName, loginName], () => CreateDatabaseUserCalls.Add((database, userName, loginName)), ct);

    public Task AddRoleMemberAsync(SqlConnection connection, string database, string userName, string roleName, CancellationToken ct = default)
        => Reply([connection, database, userName, roleName], () => AddRoleMemberCalls.Add((database, userName, roleName)), ct);

    public Task GrantSchemaPermissionAsync(SqlConnection connection, string database, string userName, string schema, string permission, CancellationToken ct = default)
        => Reply([connection, database, userName, schema, permission], () => GrantSchemaPermissionCalls.Add((database, userName, schema, permission)), ct);

    public Task GrantServerPermissionAsync(SqlConnection connection, string loginName, string permission, CancellationToken ct = default)
        => Reply([connection, loginName, permission], () => GrantServerPermissionCalls.Add((loginName, permission)), ct);

    public Task AddServerRoleMemberAsync(SqlConnection connection, string loginName, string roleName, CancellationToken ct = default)
        => Reply([connection, loginName, roleName], () => AddServerRoleMemberCalls.Add((loginName, roleName)), ct);

    public Task RenameLoginAsync(SqlConnection connection, string oldName, string newName, CancellationToken ct = default)
        => Reply([connection, oldName, newName], () => RenameLoginCalls.Add((oldName, newName)), ct);

    public Task DropLoginAsync(SqlConnection connection, string loginName, CancellationToken ct = default)
        => Reply([connection, loginName], () => DropLoginCalls.Add(loginName), ct);

    public Task DropDatabaseUserAsync(SqlConnection connection, string database, string userName, CancellationToken ct = default)
        => Reply([connection, database, userName], () => DropDatabaseUserCalls.Add((database, userName)), ct);

    public Task TransferSchemaOwnershipAsync(SqlConnection connection, string database, string userName, CancellationToken ct = default)
        => Reply([connection, database, userName], () => TransferSchemaOwnershipCalls.Add((database, userName)), ct);

    public Task DropServerRoleMemberAsync(SqlConnection connection, string loginName, string roleName, CancellationToken ct = default)
        => Reply([connection, loginName, roleName], () => DropServerRoleMemberCalls.Add((loginName, roleName)), ct);

    public Task RevokeServerPermissionAsync(SqlConnection connection, string loginName, string permission, CancellationToken ct = default)
        => Reply([connection, loginName, permission], () => RevokeServerPermissionCalls.Add((loginName, permission)), ct);

    public Task DropRoleMemberAsync(SqlConnection connection, string database, string userName, string roleName, CancellationToken ct = default)
        => Reply([connection, database, userName, roleName], () => DropRoleMemberCalls.Add((database, userName, roleName)), ct);

    public Task RevokeSchemaPermissionAsync(SqlConnection connection, string database, string userName, string schema, string permission, CancellationToken ct = default)
        => Reply([connection, database, userName, schema, permission], () => RevokeSchemaPermissionCalls.Add((database, userName, schema, permission)), ct);

    public Task<bool> PasswordMatchesAsync(SqlConnection connection, string loginName, string password, CancellationToken ct = default)
        => Reply([connection, loginName, password], () => PasswordMatches(loginName, password), ct);

    /// <summary>Sessions still rolling back after a KILL.</summary>
    public int RollbacksInProgress { get; set; }

    public Task<int> GetRollbacksInProgressAsync(SqlConnection connection, CancellationToken ct = default)
        => Reply([connection], () => RollbacksInProgress, ct);
}
