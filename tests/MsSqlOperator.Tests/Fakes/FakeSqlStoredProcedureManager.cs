using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.Tests.Fakes;

/// <summary>Hand-written fake for <see cref="ISqlStoredProcedureManager"/>: records deploy/drop calls
/// and serves configurable states and syntax results.</summary>
public sealed class FakeSqlStoredProcedureManager : FakeBase, ISqlStoredProcedureManager
{
    public readonly List<(string Db, string Schema, string Name)> DropCalls = [];
    public readonly List<(string Db, string Sql)> DeployCalls = [];

    /// <summary>The procedures the batched listing returns; empty unless configured.</summary>
    public HashSet<(string Database, string Schema, string Name)> Procedures { get; set; } = [];
    public Task<HashSet<(string Database, string Schema, string Name)>> GetProceduresAsync(SqlConnection c,
        IReadOnlyCollection<string> databases, CancellationToken ct = default)
        => Reply([c, databases], () => Procedures.Where(p => databases.Contains(p.Database)).ToHashSet(), ct);

    public Task DropProcedureAsync(SqlConnection c, string database, string schema, string procedureName, CancellationToken ct = default)
        => Reply([c, database, schema, procedureName], () => DropCalls.Add((database, schema, procedureName)), ct);

    /// <summary>What SQL Server says of the procedures it cannot parse, by name.</summary>
    public Dictionary<string, string> SyntaxErrors { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task<(ProcedureDefinition Procedure, string Error)?> FindSyntaxErrorAsync(SqlConnection c, string database,
        IReadOnlyList<ProcedureDefinition> procedures, CancellationToken ct = default)
        => Reply<(ProcedureDefinition Procedure, string Error)?>([c, database, procedures],
            () => procedures.FirstOrDefault(p => SyntaxErrors.ContainsKey(p.Name)) is { } invalid ? (invalid, SyntaxErrors[invalid.Name]) : null, ct);

    /// <summary>Procedures another session holds: deferred by <see cref="DeployAsync"/>.</summary>
    public HashSet<string> Locked { get; } = new(StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<ProcedureDefinition>> DeployAsync(SqlConnection c, string database,
        IReadOnlyList<ProcedureDefinition> procedures, CancellationToken ct = default, Func<ProcedureDefinition, Task>? beforeEach = null)
    {
        await Reply([c, database, procedures], null, ct);
        var deferred = new List<ProcedureDefinition>();
        foreach (var procedure in procedures)
        {
            if (Locked.Contains(procedure.Name))
            {
                deferred.Add(procedure);
                continue;
            }
            if (beforeEach is not null)
                await beforeEach(procedure);
            DeployCalls.Add((database, procedure.Batch));
        }
        return deferred;
    }

    /// <summary>Procedures present per database; those without a marker are not reported, and the hash
    /// of a definition is only for its owner.</summary>
    public Dictionary<string, List<ProcedureDeploymentState>> States { get; } = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<(string Db, string Schema, string Name, string Owner, string SpecHash)> MarkCalls = [];

    public Task<Dictionary<string, List<ProcedureDeploymentState>>> GetDeploymentStatesAsync(SqlConnection c,
        IReadOnlyCollection<string> databases, string owner, CancellationToken ct = default)
        => Reply([c, databases, owner], () => databases.ToDictionary(db => db, db => (States.GetValueOrDefault(db) ?? [])
            .Where(state => state.Marker is not null)
            .Select(state => ProcedureMarker.Parse(state.Marker)?.Owner == owner ? state : state with { DefinitionHash = null })
            .ToList()), ct);

    public Task MarkDeployedAsync(SqlConnection c, string database, IReadOnlyList<ProcedureDefinition> procedures, string owner, CancellationToken ct = default)
        => Reply([c, database, procedures, owner], () => MarkCalls.AddRange(procedures.Select(p => (database, p.Schema, p.Name, owner, p.Hash))), ct);

    public string ComputeHash(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
}
