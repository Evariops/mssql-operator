namespace MsSqlOperator.Services.SqlServer;

/// <summary>A procedure as found in a database: its deployment marker (<see cref="ProcedureMarker"/>)
/// and the hash of its current definition, computed by SQL Server — null when another owner deployed it.</summary>
public sealed record ProcedureDeploymentState(string Schema, string Name, string? Marker, string? DefinitionHash);

public interface ISqlStoredProcedureManager
{
    /// <summary>
    /// Deploys the procedures in order, under the DDL session settings (LOCK_TIMEOUT 3000,
    /// DEADLOCK_PRIORITY LOW, XACT_ABORT ON). Each one is its own transaction: one transaction for every
    /// procedure held the schema locks of all of them until the last was compiled, and an ALTER waiting
    /// on an application lock queued every caller of the procedure behind it. Returns the procedures
    /// deferred because another session held them (lock timeout, deadlock): the next pass retries them.
    /// Any other error stops the deployment.
    /// </summary>
    /// <param name="connection">The session; it stays in <paramref name="database"/>.</param>
    /// <param name="database">The database to deploy to.</param>
    /// <param name="procedures">The procedures to deploy.</param>
    /// <param name="ct">Cancels the deployment.</param>
    /// <param name="beforeEach">Run on the same session right before each procedure; a lock it does not
    /// get defers the procedure as well.</param>
    Task<IReadOnlyList<ProcedureDefinition>> DeployAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database,
        IReadOnlyList<ProcedureDefinition> procedures, CancellationToken ct = default, Func<ProcedureDefinition, Task>? beforeEach = null);

    [MsSqlOperator.Services.Actuation.Destructive(MsSqlOperator.Services.Actuation.ActionType.DropProcedure)]
    Task DropProcedureAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, string schema, string procedureName, CancellationToken ct = default);

    /// <summary>The first procedure SQL Server cannot parse and what it says of it, or null. Nothing is
    /// executed. A lost connection or a timeout is not a syntax error: it is thrown.</summary>
    Task<(ProcedureDefinition Procedure, string Error)?> FindSyntaxErrorAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database,
        IReadOnlyList<ProcedureDefinition> procedures, CancellationToken ct = default);

    /// <summary>The procedures of every database in <paramref name="databases"/>, in one round-trip.
    /// Names compare case-insensitively.</summary>
    Task<HashSet<(string Database, string Schema, string Name)>> GetProceduresAsync(Microsoft.Data.SqlClient.SqlConnection connection,
        IReadOnlyCollection<string> databases, CancellationToken ct = default);

    /// <summary>The procedures that carry a deployment marker, whoever the owner is, for each of
    /// <paramref name="databases"/>. The SHA-256 of the current definition is given for those of <paramref name="owner"/> only.</summary>
    Task<Dictionary<string, List<ProcedureDeploymentState>>> GetDeploymentStatesAsync(Microsoft.Data.SqlClient.SqlConnection connection,
        IReadOnlyCollection<string> databases, string owner, CancellationToken ct = default);

    /// <summary>Stamps deployed procedures with their marker: owner, content hash, and the hash of the
    /// definition SQL Server stored — so a later pass can tell "unchanged" from "edited by hand". A
    /// failure on one does not stop the others, and is thrown at the end.</summary>
    Task MarkDeployedAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, IReadOnlyList<ProcedureDefinition> procedures,
        string owner, CancellationToken ct = default);

    string ComputeHash(string content);
}
