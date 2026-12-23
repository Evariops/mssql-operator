namespace MsSqlOperator.Services.SqlServer;

/// <summary>An option of <c>sys.configurations</c>.</summary>
/// <param name="Value">What is configured: in use, or still waiting for a RECONFIGURE or a restart.</param>
/// <param name="InUse">What the server runs with.</param>
/// <param name="Dynamic">False: a new value only takes effect after a restart.</param>
public readonly record struct ConfigValue(int Value, int InUse, bool Dynamic);

/// <summary>A file of tempdb, with the path it has at the next start of the server.</summary>
public sealed record TempDbFile(string Name, string Path, bool IsData);

public interface ISqlServerManager
{
    Task<Dictionary<string, int>> GetCurrentConfigAsync(Microsoft.Data.SqlClient.SqlConnection connection, CancellationToken ct = default);
    /// <summary>The options <paramref name="names"/> of <c>sys.configurations</c>, or all of them.</summary>
    Task<Dictionary<string, ConfigValue>> GetConfigAsync(Microsoft.Data.SqlClient.SqlConnection connection, IReadOnlyCollection<string>? names = null, CancellationToken ct = default);
    /// <summary>Recovery model and data-file growth (MB, null for a percentage) of the model database.</summary>
    Task<(string RecoveryModel, int? GrowthMb, string LogicalName)?> GetModelDatabaseSettingsAsync(Microsoft.Data.SqlClient.SqlConnection connection, CancellationToken ct = default);
    Task SetModelRecoveryModelAsync(Microsoft.Data.SqlClient.SqlConnection connection, string recoveryModel, CancellationToken ct = default);
    Task SetModelFileGrowthAsync(Microsoft.Data.SqlClient.SqlConnection connection, string logicalName, int growthMb, CancellationToken ct = default);
    /// <summary>Sets these sp_configure values and commits them (<see cref="SpConfigure"/>);
    /// throws <see cref="ReconfigureBlockedException"/>, changing nothing, while another value is
    /// armed and not committed.</summary>
    Task ApplyConfigurationAsync(Microsoft.Data.SqlClient.SqlConnection connection, IReadOnlyDictionary<string, int> values, CancellationToken ct = default);
    Task<List<int>> GetActiveTraceFlagsAsync(Microsoft.Data.SqlClient.SqlConnection connection, CancellationToken ct = default);
    Task EnableTraceFlagAsync(Microsoft.Data.SqlClient.SqlConnection connection, int flag, CancellationToken ct = default);
    Task DisableTraceFlagAsync(Microsoft.Data.SqlClient.SqlConnection connection, int flag, CancellationToken ct = default);
    Task<List<TempDbFile>> GetTempDbFilesAsync(Microsoft.Data.SqlClient.SqlConnection connection, CancellationToken ct = default);
    /// <summary>Adds these data files to tempdb, in one statement.</summary>
    Task AddTempDbFilesAsync(Microsoft.Data.SqlClient.SqlConnection connection, IReadOnlyCollection<string> names, int initialSizeMb, int autoGrowthMb, string tempDbPath, CancellationToken ct = default);
    Task RelocateTempDbFileAsync(Microsoft.Data.SqlClient.SqlConnection connection, string logicalName, string newFilePath, CancellationToken ct = default);
    Task<List<string>> GetDatabaseNamesAsync(Microsoft.Data.SqlClient.SqlConnection connection, CancellationToken ct = default);
}
