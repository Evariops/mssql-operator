using Microsoft.Data.SqlClient;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.Tests.Fakes;

/// <summary>Hand-written fake for <see cref="ISqlServerManager"/>: serves a configurable database
/// list and configuration; other members leave a trace in the journal and return a default.</summary>
public sealed class FakeSqlServerManager : FakeBase, ISqlServerManager
{
    public List<string> DatabaseNames { get; set; } = [];

    /// <summary>sys.configurations of every server, as both value and value_in_use.</summary>
    public Dictionary<string, int> Configured { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The options that only take effect after a restart: applied, they keep the value in use.</summary>
    public HashSet<string> StaticOptions { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What was applied since, per server.</summary>
    public Dictionary<(string Server, string Option), int> Applied { get; } = [];

    private Dictionary<string, ConfigValue> ConfigOf(SqlConnection? connection) => Configured.ToDictionary(o => o.Key, o =>
    {
        var value = Applied.GetValueOrDefault((connection?.DataSource ?? "", o.Key), o.Value);
        return new ConfigValue(value, StaticOptions.Contains(o.Key) ? o.Value : value, !StaticOptions.Contains(o.Key));
    }, StringComparer.OrdinalIgnoreCase);
    public readonly List<(string Name, int Value)> SpConfigureCalls = [];

    public Task<List<string>> GetDatabaseNamesAsync(SqlConnection connection, CancellationToken ct = default)
        => Reply([connection], () => DatabaseNames, ct);

    public Task<Dictionary<string, int>> GetCurrentConfigAsync(SqlConnection c, CancellationToken ct = default)
        => Reply([c], () => ConfigOf(c).ToDictionary(o => o.Key, o => o.Value.InUse, StringComparer.OrdinalIgnoreCase), ct);
    public Task<Dictionary<string, ConfigValue>> GetConfigAsync(SqlConnection c, IReadOnlyCollection<string>? names = null, CancellationToken ct = default)
        => Reply([c, names], () => ConfigOf(c).Where(o => names is null || names.Contains(o.Key, StringComparer.OrdinalIgnoreCase))
            .ToDictionary(StringComparer.OrdinalIgnoreCase), ct);

    /// <summary>When set, ApplyConfigurationAsync refuses: these values are armed by someone else.</summary>
    public List<string>? PendingByOthers { get; set; }

    public Task ApplyConfigurationAsync(SqlConnection c, IReadOnlyDictionary<string, int> values, CancellationToken ct = default)
        => Reply([c, values], () =>
        {
            if (PendingByOthers is { Count: > 0 } pending)
                throw new ReconfigureBlockedException(pending);
            foreach (var (name, value) in values ?? new Dictionary<string, int>())
            {
                SpConfigureCalls.Add((name, value));
                Applied[(c?.DataSource ?? "", name)] = value;
            }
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
    public List<TempDbFile> TempDbFiles { get; } = [];
    public Task<List<TempDbFile>> GetTempDbFilesAsync(SqlConnection c, CancellationToken ct = default)
        => Reply([c], () => new List<TempDbFile>(TempDbFiles), ct);
    public Task AddTempDbFilesAsync(SqlConnection c, IReadOnlyCollection<string> names, int initialSizeMb, int autoGrowthMb, string tempDbPath, CancellationToken ct = default)
        => Reply([c, names, initialSizeMb, autoGrowthMb, tempDbPath], () => TempDbFiles.AddRange((names ?? []).Select(n => new TempDbFile(n, $"{tempDbPath}/{n}.ndf", true))), ct);
    public Task RelocateTempDbFileAsync(SqlConnection c, string logicalName, string newFilePath, CancellationToken ct = default)
        => Reply([c, logicalName, newFilePath], null, ct);
}
