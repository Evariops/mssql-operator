using Microsoft.Extensions.Logging;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Operator.Client;
using MsSqlOperator.Services.ConnectionFactory;
using MsSqlOperator.Services.Filters;
using MsSqlOperator.Services.Kubernetes;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.Operator.ViewApi;

/// <summary>
/// <c>sqlusertargets</c>: live login / database-user / role state, computed from
/// <c>sys.server_principals</c>, <c>sys.database_principals</c> and the role-membership catalogs for
/// every target each SqlUser selects. Replaces the removed per-target detail that used to live in
/// <c>SqlUser.status</c>. Two row shapes: one <c>Login</c> row per (user, target) carrying the server
/// login state + server roles, then one <c>DatabaseUser</c> row per selected database.
/// </summary>
public sealed class SqlUserTargetsProvider(
    ILogger<SqlUserTargetsProvider> logger,
    IKubernetesClient kubernetesClient,
    ITargetResolver targetResolver,
    ISqlConnectionFactory connectionFactory,
    ISqlServerManager sqlServerManager,
    IDatabaseFilter databaseFilter,
    ISqlUserManager userManager) : IViewResourceProvider
{
    public ApiResource Resource { get; } = new()
    {
        Name = "sqlusertargets",
        SingularName = "sqlusertarget",
        Kind = "SqlUserTarget",
        ShortNames = ["sut"],
    };

    public IReadOnlyList<TableColumnDefinition> Columns { get; } =
    [
        new() { Name = "Name", Type = "string" },
        new() { Name = "User", Type = "string" },
        new() { Name = "Target", Type = "string" },
        new() { Name = "Scope", Type = "string" },
        new() { Name = "Database", Type = "string" },
        new() { Name = "Exists", Type = "boolean" },
        new() { Name = "Enabled", Type = "boolean" },
        new() { Name = "Roles", Type = "string" },
    ];

    public async Task<ViewListing> ListAsync(string? @namespace, CancellationToken ct)
    {
        var users = (await kubernetesClient.ListAsync<SqlUser>(@namespace, null, ct))
            .Where(u => !string.IsNullOrWhiteSpace(u.Spec.Login?.Name)).ToList();
        return await ViewTargets.ReadAsync(users, u => u.Spec.Target, targetResolver, connectionFactory, logger, target =>
        {
            List<string>? databases = null; // of the server, whoever the user is
            return async (conn, user) =>
            {
                var ns = user.Metadata.NamespaceProperty;
                var login = user.Spec.Login!.Name;
                var items = new List<Dictionary<string, object?>>();

                var loginEnabled = await userManager.IsLoginEnabledAsync(conn, login, ct);
                var loginExists = loginEnabled is not null;
                var serverRoles = loginExists ? await userManager.GetServerRoleMembershipsAsync(conn, login, ct) : [];
                items.Add(Item(user.Metadata.Name, ns, login, target.Name,
                    scope: "Login", database: null, exists: loginExists, enabled: loginEnabled,
                    roles: serverRoles, key: $"{user.Metadata.Name}.{target.Name}.login"));

                // Per-database user detail, honoring per-target overrides like the controller does.
                var dbPermissions = MatchOverride(user.Spec.Overrides, target)?.DatabasePermissions ?? user.Spec.DatabasePermissions;
                if (dbPermissions is not { Count: > 0 })
                    return items;

                databases ??= await sqlServerManager.GetDatabaseNamesAsync(conn, ct);
                var selected = dbPermissions.SelectMany(p => databaseFilter.Apply(databases, p.Databases, p.DatabaseFilter))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                // One round-trip for every database of the target.
                var dbUsers = await userManager.GetDatabaseUserRolesAsync(conn, selected, login, ct);
                foreach (var db in selected)
                {
                    var dbUserExists = dbUsers.TryGetValue(db, out var found);
                    items.Add(Item(user.Metadata.Name, ns, login, target.Name,
                        scope: "DatabaseUser", database: db, exists: dbUserExists, enabled: null,
                        roles: found ?? [], key: $"{user.Metadata.Name}.{target.Name}.{db}"));
                }
                return items;
            };
        }, ct);
    }

    private static TargetOverride? MatchOverride(List<TargetOverride>? overrides, ResolvedTarget target)
    {
        if (overrides is null) return null;
        return target.IsAvailabilityGroup
            ? overrides.FirstOrDefault(o => o.AvailabilityGroup == target.Name)
            : overrides.FirstOrDefault(o => o.Instance == target.Name);
    }

    private static Dictionary<string, object?> Item(string user, string ns, string login, string target,
        string scope, string? database, bool exists, bool? enabled, List<string> roles, string key) => new()
        {
            ["apiVersion"] = "view.mssql-operator.evariops.com/v1alpha1",
            ["kind"] = "SqlUserTarget",
            ["metadata"] = new Dictionary<string, object?> { ["name"] = ViewItems.Sanitize(key), ["namespace"] = ns },
            ["user"] = user,
            ["login"] = login,
            ["target"] = target,
            ["scope"] = scope,
            ["database"] = database,
            ["exists"] = exists,
            ["enabled"] = enabled,
            ["roles"] = roles,
        };

    public TableRow ToRow(Dictionary<string, object?> item) => new()
    {
        Cells =
        [
            ViewItems.Name(item), item.GetValueOrDefault("login"), item.GetValueOrDefault("target"),
            item.GetValueOrDefault("scope"), item.GetValueOrDefault("database"),
            item.GetValueOrDefault("exists"), item.GetValueOrDefault("enabled"),
            item.GetValueOrDefault("roles") is List<string> r ? string.Join(",", r) : "",
        ]
    };
}
