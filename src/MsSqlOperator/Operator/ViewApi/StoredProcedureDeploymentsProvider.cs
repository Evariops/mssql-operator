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
/// <c>storedproceduredeployments</c>: live per-procedure deployment state, computed from
/// <c>sys.procedures</c> for every database matched by each SqlStoredProcedure. Replaces the removed
/// <c>SqlStoredProcedure.status...deployedProcedures[]</c> tree. Only inline procedures (whose names
/// are known without a GitHub fetch) are reported.
/// </summary>
public sealed class StoredProcedureDeploymentsProvider(
    ILogger<StoredProcedureDeploymentsProvider> logger,
    IKubernetesClient kubernetesClient,
    ITargetResolver targetResolver,
    ISqlConnectionFactory connectionFactory,
    ISqlServerManager sqlServerManager,
    IDatabaseFilter databaseFilter,
    ISqlStoredProcedureManager storedProcManager) : IViewResourceProvider
{
    public ApiResource Resource { get; } = new()
    {
        Name = "storedproceduredeployments",
        SingularName = "storedproceduredeployment",
        Kind = "StoredProcedureDeployment",
        ShortNames = ["spdeploy"],
    };

    public IReadOnlyList<TableColumnDefinition> Columns { get; } =
    [
        new() { Name = "Name", Type = "string" },
        new() { Name = "Resource", Type = "string" },
        new() { Name = "Target", Type = "string" },
        new() { Name = "Database", Type = "string" },
        new() { Name = "Procedure", Type = "string" },
        new() { Name = "Deployed", Type = "boolean" },
    ];

    public async Task<ViewListing> ListAsync(string? @namespace, CancellationToken ct)
    {
        var resources = (await kubernetesClient.ListAsync<SqlStoredProcedure>(@namespace, null, ct))
            .Where(sp => InlineProcedures(sp).Any()).ToList();
        return await ViewTargets.ReadAsync(resources, sp => sp.Spec.Target, targetResolver, connectionFactory, logger, target =>
        {
            List<string>? allDatabases = null; // of the server, whatever the resource
            return async (conn, sp) =>
            {
                allDatabases ??= await sqlServerManager.GetDatabaseNamesAsync(conn, ct);
                var databases = databaseFilter.Apply(allDatabases, sp.Spec.Databases, sp.Spec.DatabaseFilter);
                var existing = await storedProcManager.GetProceduresAsync(conn, databases, ct);
                var procs = InlineProcedures(sp).ToList();
                var items = new List<Dictionary<string, object?>>();
                foreach (var db in databases)
                    foreach (var (schema, procName) in procs)
                        items.Add(new Dictionary<string, object?>
                        {
                            ["apiVersion"] = "view.mssql-operator.evariops.com/v1alpha1",
                            ["kind"] = "StoredProcedureDeployment",
                            ["metadata"] = new Dictionary<string, object?>
                            {
                                ["name"] = ViewItems.Sanitize($"{sp.Metadata.Name}.{target.Name}.{db}.{schema}.{procName}"),
                                ["namespace"] = sp.Metadata.NamespaceProperty,
                            },
                            ["resource"] = sp.Metadata.Name,
                            ["target"] = target.Name,
                            ["database"] = db,
                            ["procedure"] = $"{schema}.{procName}",
                            ["deployed"] = existing.Contains((db, schema, procName)),
                        });
                return items;
            };
        }, ct);
    }

    private static IEnumerable<(string Schema, string Name)> InlineProcedures(SqlStoredProcedure sp)
        => (sp.Spec.Inline ?? [])
            .Select(p => (Schema: string.IsNullOrWhiteSpace(p.Schema) ? "dbo" : p.Schema, p.Name))
            .Where(p => !string.IsNullOrWhiteSpace(p.Name));

    public TableRow ToRow(Dictionary<string, object?> item) => new()
    {
        Cells = [ViewItems.Name(item), item.GetValueOrDefault("resource"), item.GetValueOrDefault("target"),
                 item.GetValueOrDefault("database"), item.GetValueOrDefault("procedure"), item.GetValueOrDefault("deployed")]
    };
}
