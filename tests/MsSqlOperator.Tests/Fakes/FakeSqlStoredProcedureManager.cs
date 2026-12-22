using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.Tests.Fakes;

/// <summary>Hand-written fake for <see cref="ISqlStoredProcedureManager"/>: records deploy/drop calls
/// and serves configurable existence/syntax results.</summary>
public sealed class FakeSqlStoredProcedureManager : FakeBase, ISqlStoredProcedureManager
{
    public readonly List<(string Db, string Schema, string Name)> DropCalls = [];
    public readonly List<(string Db, string Sql)> DeployCalls = [];
    public bool ProcedureExists { get; set; } = true;
    public bool ValidSyntax { get; set; } = true;

    public Task<bool> ProcedureExistsAsync(SqlConnection c, string database, string schema, string procedureName, CancellationToken ct = default)
        => Reply([c, database, schema, procedureName], () => ProcedureExists, ct);

    /// <summary>The procedures the batched listing returns; empty unless configured.</summary>
    public HashSet<(string Database, string Schema, string Name)> Procedures { get; set; } = [];
    public Task<HashSet<(string Database, string Schema, string Name)>> GetProceduresAsync(SqlConnection c,
        IReadOnlyCollection<string> databases, CancellationToken ct = default)
        => Reply([c, databases], () => Procedures.Where(p => databases.Contains(p.Database)).ToHashSet(), ct);

    public Task DeployProcedureAsync(SqlConnection c, string database, string sql, CancellationToken ct = default)
        => Reply([c, database, sql], () => DeployCalls.Add((database, sql)), ct);

    public Task DropProcedureAsync(SqlConnection c, string database, string schema, string procedureName, CancellationToken ct = default)
        => Reply([c, database, schema, procedureName], () => DropCalls.Add((database, schema, procedureName)), ct);

    public Task<bool> ValidateSyntaxAsync(SqlConnection c, string database, string sql, CancellationToken ct = default)
        => Reply([c, database, sql], () => ValidSyntax, ct);

    public Task DeployInTransactionAsync(SqlConnection c, string database, List<string> sqlStatements, CancellationToken ct = default)
        => Reply([c, database, sqlStatements], () => DeployCalls.AddRange(sqlStatements.Select(sql => (database, sql))), ct);

    public Task DeployProcedureAsync(SqlConnection c, string database, ProcedureDefinition procedure, CancellationToken ct = default)
        => Reply([c, database, procedure.Name], () =>
        {
            if (Locked.Contains(procedure.Name))
                throw SqlExceptions.WithNumbers(1222); // LOCK_TIMEOUT expired
            DeployCalls.Add((database, procedure.Batch));
        }, ct);

    public Task<bool> ValidateSyntaxAsync(SqlConnection c, string database, ProcedureDefinition procedure, CancellationToken ct = default)
        => Reply([c, database, procedure.Name], () => ValidSyntax, ct);

    /// <summary>Procedures another session holds: deferred by DeployInTransactionAsync.</summary>
    public HashSet<string> Locked { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task<IReadOnlyList<ProcedureDefinition>> DeployInTransactionAsync(SqlConnection c, string database,
        IReadOnlyList<ProcedureDefinition> procedures, CancellationToken ct = default)
        => Reply<IReadOnlyList<ProcedureDefinition>>([c, database, procedures], () =>
        {
            var deferred = new List<ProcedureDefinition>();
            foreach (var procedure in procedures)
            {
                if (Locked.Contains(procedure.Name))
                {
                    deferred.Add(procedure);
                    continue;
                }
                DeployCalls.Add((database, procedure.Batch));
            }
            return deferred;
        }, ct);

    /// <summary>Procedures present per database, as GetDeploymentStatesAsync reports them.</summary>
    public Dictionary<string, List<ProcedureDeploymentState>> States { get; } = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<(string Db, string Schema, string Name, string Owner, string SpecHash)> MarkCalls = [];

    public Task<List<ProcedureDeploymentState>> GetDeploymentStatesAsync(SqlConnection c, string database, CancellationToken ct = default)
        => Reply([c, database], () => States.TryGetValue(database, out var states) ? states.ToList() : [], ct);

    public Task MarkDeployedAsync(SqlConnection c, string database, string schema, string procedureName, string owner, string specHash, CancellationToken ct = default)
        => Reply([c, database, schema, procedureName, owner, specHash], () => MarkCalls.Add((database, schema, procedureName, owner, specHash)), ct);

    public string ComputeHash(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    public (string schema, string name)? ParseProcedureName(string sql) => null;
}
