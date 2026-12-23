namespace MsSqlOperator.Operator.ViewApi;

/// <summary>
/// A read-only virtual resource in the aggregated <c>view.mssql-operator.evariops.com</c> group. Each request
/// computes the answer live from SQL Server (never etcd) — the spec-16 replacement for the per-item
/// detail that used to live in CRD status.
/// </summary>
public interface IViewResourceProvider
{
    /// <summary>Discovery descriptor (plural name, kind, short names, verbs).</summary>
    ApiResource Resource { get; }

    /// <summary>Columns for server-side <c>kubectl get</c> table printing.</summary>
    IReadOnlyList<TableColumnDefinition> Columns { get; }

    /// <summary>False when the items come from memory: the listing takes no place among the SQL fan-outs.</summary>
    bool ReadsSql => true;

    /// <summary>
    /// Every item of a namespace (null: of all). A server that cannot be read is skipped and named in
    /// <see cref="ViewListing.Unread"/>, never a failure of the whole list. <paramref name="ct"/> is the
    /// deadline of the read, not the client's token: at its end, what was read is returned.
    /// </summary>
    Task<ViewListing> ListAsync(string? @namespace, CancellationToken ct);

    /// <summary>Maps one item to a table row, in the same order as <see cref="Columns"/>.</summary>
    TableRow ToRow(Dictionary<string, object?> item);
}
