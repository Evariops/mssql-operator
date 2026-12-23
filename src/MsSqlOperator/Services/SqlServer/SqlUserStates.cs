namespace MsSqlOperator.Services.SqlServer;

/// <summary>A login as its server knows it now.</summary>
/// <param name="Sid">The SID the database users are mapped to.</param>
/// <param name="Enabled">False for a disabled login.</param>
/// <param name="PasswordMatches">The password given to the read is the current one.</param>
/// <param name="Roles">Direct server role memberships, spelled as in the catalog.</param>
/// <param name="Permissions">Server permissions granted to the login itself. A DENY is not one of them:
/// a GRANT of the operator replaces it.</param>
public sealed record LoginState(byte[]? Sid, bool Enabled, bool PasswordMatches,
    IReadOnlyCollection<string> Roles, IReadOnlyCollection<string> Permissions);

/// <summary>A database user as its database knows it now.</summary>
/// <param name="Roles">Direct database role memberships, spelled as in the catalog.</param>
/// <param name="SchemaPermissions">Permissions granted on schemas, <c>schema|PERMISSION</c>; a DENY is not one of them.</param>
/// <param name="OwnerUid">The SqlUser recorded on the user (<c>mssqlop.owner</c>).</param>
/// <param name="Grants">The grants recorded on the user (<c>mssqlop.grants</c>).</param>
public sealed record DatabaseUserState(IReadOnlyCollection<string> Roles, IReadOnlyCollection<string> SchemaPermissions,
    string? OwnerUid, string? Grants);

/// <summary>The same user in several databases.</summary>
/// <param name="Users">By database, spelled as asked; a database without the user is absent.</param>
/// <param name="Unreadable">The databases that could not be read, with why. Nothing is known about the
/// user there: it is neither present nor absent.</param>
public sealed record DatabaseUserStates(IReadOnlyDictionary<string, DatabaseUserState> Users, IReadOnlyDictionary<string, string> Unreadable)
{
    /// <summary>The user in <paramref name="database"/>, null without one. Throws when it could not be read.</summary>
    public DatabaseUserState? In(string database)
        => Unreadable.TryGetValue(database, out var error)
            ? throw new InvalidOperationException($"Database {database} could not be read: {error}")
            : Users.GetValueOrDefault(database);
}
