using Microsoft.Data.SqlClient;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.Tests.Fakes;

/// <summary>Hand-written fake for <see cref="ISqlServerManager"/>: serves a configurable database
/// list and configuration; other members leave a trace in the journal and return a default.</summary>
public sealed class FakeSqlServerManager : FakeBase, ISqlServerManager
{
    public List<string> DatabaseNames { get; set; } = [];
    public bool Healthy { get; set; } = true;

    /// <summary>sys.configurations as both value and value_in_use (no option pending a restart).</summary>
    public Dictionary<string, int> Configured { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<(string Name, int Value)> SpConfigureCalls = [];

    public Task<List<string>> GetDatabaseNamesAsync(SqlConnection connection, CancellationToken ct = default)
        => Reply([connection], () => DatabaseNames, ct);
    public Task<bool> IsHealthyAsync(SqlConnection connection, CancellationToken ct = default)
        => Reply([connection], () => Healthy, ct);

    public Task<Dictionary<string, int>> GetCurrentConfigAsync(SqlConnection c, CancellationToken ct = default)
        => Reply([c], () => new Dictionary<string, int>(Configured, StringComparer.OrdinalIgnoreCase), ct);
    public Task<Dictionary<string, int>> GetConfiguredValuesAsync(SqlConnection c, CancellationToken ct = default)
        => Reply([c], () => new Dictionary<string, int>(Configured, StringComparer.OrdinalIgnoreCase), ct);

    /// <summary>When set, ApplyConfigurationAsync refuses: these values are armed by someone else.</summary>
    public List<string>? PendingByOthers { get; set; }

    public Task ApplyConfigurationAsync(SqlConnection c, IReadOnlyDictionary<string, int> values, CancellationToken ct = default)
        => Reply([c, values], () =>
        {
            if (PendingByOthers is { Count: > 0 } pending)
                throw new ReconfigureBlockedException(pending);
            foreach (var (name, value) in values)
                SpConfigureCalls.Add((name, value));
        }, ct);

    public Task<(string RecoveryModel, int? GrowthMb, string LogicalName)?> GetModelDatabaseSettingsAsync(SqlConnection c, CancellationToken ct = default)
        => Reply<(string RecoveryModel, int? GrowthMb, string LogicalName)?>([c], () => ("SIMPLE", 64, "modeldev"), ct);
    public Task SetModelRecoveryModelAsync(SqlConnection c, string recoveryModel, CancellationToken ct = default)
        => Reply([c, recoveryModel], null, ct);
    public Task SetModelFileGrowthAsync(SqlConnection c, string logicalName, int growthMb, CancellationToken ct = default)
        => Reply([c, logicalName, growthMb], null, ct);
    public List<int> ActiveTraceFlags { get; set; } = [];
    public readonly List<int> DisableTraceFlagCalls = [];
    public Task<List<int>> GetActiveTraceFlagsAsync(SqlConnection c, CancellationToken ct = default)
        => Reply([c], () => new List<int>(ActiveTraceFlags), ct);
    public Task EnableTraceFlagAsync(SqlConnection c, int flag, CancellationToken ct = default)
        => Reply([c, flag], null, ct);
    public Task DisableTraceFlagAsync(SqlConnection c, int flag, CancellationToken ct = default)
        => Reply([c, flag], () => DisableTraceFlagCalls.Add(flag), ct);
    public Task<int> GetTempDbFileCountAsync(SqlConnection c, CancellationToken ct = default)
        => Reply([c], () => 0, ct);
    public Task AddTempDbFileAsync(SqlConnection c, int initialSizeMb, int autoGrowthMb, string tempDbPath = "/var/opt/mssql/data", CancellationToken ct = default)
        => Reply([c, initialSizeMb, autoGrowthMb, tempDbPath], null, ct);
    public Task<List<(string Name, string FileName)>> GetTempDbFileLocationsAsync(SqlConnection c, CancellationToken ct = default)
        => Reply([c], () => new List<(string, string)>(), ct);
    public Task RelocateTempDbFileAsync(SqlConnection c, string logicalName, string newFilePath, CancellationToken ct = default)
        => Reply([c, logicalName, newFilePath], null, ct);
}
