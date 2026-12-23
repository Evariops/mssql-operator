using Microsoft.Extensions.Logging;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Operator.Client;
using MsSqlOperator.Services.ConnectionFactory;
using MsSqlOperator.Services.Kubernetes;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.Operator.ViewApi;

/// <summary>
/// <c>tdedatabasestates</c>: live per-database TDE encryption state, computed from
/// <c>sys.dm_database_encryption_keys</c> for every database selected by each SqlTdeCertificate.
/// Replaces the removed <c>SqlTdeCertificate.status...databaseSelection.databases[]</c>.
/// </summary>
public sealed class TdeDatabaseStatesProvider(
    ILogger<TdeDatabaseStatesProvider> logger,
    IKubernetesClient kubernetesClient,
    ITargetResolver targetResolver,
    ISqlConnectionFactory connectionFactory,
    ISqlTdeManager tdeManager) : IViewResourceProvider
{
    public ApiResource Resource { get; } = new()
    {
        Name = "tdedatabasestates",
        SingularName = "tdedatabasestate",
        Kind = "TdeDatabaseState",
        ShortNames = ["tdedb"],
    };

    public IReadOnlyList<TableColumnDefinition> Columns { get; } =
    [
        new() { Name = "Name", Type = "string" },
        new() { Name = "Certificate", Type = "string" },
        new() { Name = "Target", Type = "string" },
        new() { Name = "Database", Type = "string" },
        new() { Name = "Encrypted", Type = "boolean" },
        new() { Name = "State", Type = "string" },
    ];

    public async Task<ViewListing> ListAsync(string? @namespace, CancellationToken ct)
    {
        var certs = (await kubernetesClient.ListAsync<SqlTdeCertificate>(@namespace, null, ct)).ToList();
        return await ViewTargets.ReadAsync(certs, c => c.Spec.Target, targetResolver, connectionFactory, logger, target =>
        {
            // Both reads cover the whole server: once, whatever the number of certificates.
            List<string>? allDatabases = null;
            Dictionary<string, string>? states = null;
            return async (conn, cert) =>
            {
                allDatabases ??= await tdeManager.GetUserDatabaseNamesAsync(conn, ct);
                states ??= await tdeManager.GetDatabaseEncryptionStatesAsync(conn, ct);
                return DatabaseSelector.Select(cert.Spec.Databases.Selector, allDatabases).Select(db =>
                {
                    var state = states.GetValueOrDefault(db);
                    return new Dictionary<string, object?>
                    {
                        ["apiVersion"] = "view.mssql-operator.evariops.com/v1alpha1",
                        ["kind"] = "TdeDatabaseState",
                        ["metadata"] = new Dictionary<string, object?>
                        {
                            ["name"] = ViewItems.Sanitize($"{cert.Metadata.Name}.{target.Name}.{db}"),
                            ["namespace"] = cert.Metadata.NamespaceProperty,
                        },
                        ["certificate"] = cert.Metadata.Name,
                        ["target"] = target.Name,
                        ["database"] = db,
                        ["encryptionState"] = state ?? "Unknown",
                        ["encrypted"] = state is "Encrypted",
                    };
                }).ToList();
            };
        }, ct);
    }

    public TableRow ToRow(Dictionary<string, object?> item) => new()
    {
        Cells = [ViewItems.Name(item), item.GetValueOrDefault("certificate"), item.GetValueOrDefault("target"),
                 item.GetValueOrDefault("database"), item.GetValueOrDefault("encrypted"), item.GetValueOrDefault("encryptionState")]
    };
}
