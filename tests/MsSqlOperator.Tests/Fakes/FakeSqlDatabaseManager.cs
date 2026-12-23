using Microsoft.Data.SqlClient;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.Tests.Fakes;

/// <summary>In-memory <see cref="ISqlDatabaseManager"/>: one database per (server, name), the server
/// being the connection's DataSource. Every write is recorded in <see cref="Calls"/>.</summary>
public sealed class FakeSqlDatabaseManager : FakeBase, ISqlDatabaseManager
{
    public sealed class Db
    {
        public string Collation { get; set; } = "SQL_Latin1_General_CP1_CI_AS";
        public string RecoveryModel { get; set; } = "FULL";
        public int CompatibilityLevel { get; set; } = 160;
        public string? Owner { get; set; } = "sa";
        public string State { get; set; } = "ONLINE";
        public string? OwnerTag { get; set; }
        public bool InAvailabilityGroup { get; set; }
        public bool HasUserObjects { get; set; }
        public long DataSize { get; set; } = 8L << 20;
        public long LogSize { get; set; } = 8L << 20;
        public long DataGrowth { get; set; } = 64L << 20;
        public long LogGrowth { get; set; } = 64L << 20;
    }

    public readonly Dictionary<(string Server, string Name), Db> Databases = [];
    public readonly List<string> Calls = [];
    public readonly HashSet<string> Logins = new(StringComparer.OrdinalIgnoreCase) { "sa" };

    public Db Add(string server, string name, Action<Db>? configure = null)
    {
        var db = new Db();
        configure?.Invoke(db);
        Databases[(server, name)] = db;
        return db;
    }

    public Db? Find(string server, string name) => Databases.GetValueOrDefault((server, name));

    private static string Server(SqlConnection c) => c.DataSource;

    private Db Get(SqlConnection c, string name)
        => Find(Server(c), name) ?? throw new InvalidOperationException($"no database {name} on {Server(c)}");

    public Task<DatabaseInfo?> GetDatabaseAsync(SqlConnection connection, string database, CancellationToken ct = default)
        => Reply([connection, database], () => Find(Server(connection), database) is { } d
            ? new DatabaseInfo(database, d.Collation, d.RecoveryModel, d.CompatibilityLevel, d.Owner, d.State, d.InAvailabilityGroup)
            : null, ct);

    public Task<bool> CollationExistsAsync(SqlConnection connection, string collation, CancellationToken ct = default)
        => Reply([connection, collation], () => collation != "No_Such_Collation", ct);

    public Task CreateDatabaseAsync(SqlConnection connection, string database, string? collation, CancellationToken ct = default)
        => Reply([connection, database, collation], () =>
        {
            Calls.Add($"create {Server(connection)} {database} {collation}");
            Add(Server(connection), database, d => d.Collation = collation ?? d.Collation);
        }, ct);

    public Task<string?> GetOwnerTagAsync(SqlConnection connection, string database, CancellationToken ct = default)
        => Reply([connection, database], () => Get(connection, database).OwnerTag, ct);

    public Task SetOwnerTagAsync(SqlConnection connection, string database, string owner, CancellationToken ct = default)
        => Reply([connection, database, owner], () =>
        {
            Calls.Add($"tag {Server(connection)} {database} {owner}");
            Get(connection, database).OwnerTag = owner;
        }, ct);

    public Task<bool> HasUserObjectsAsync(SqlConnection connection, string database, CancellationToken ct = default)
        => Reply([connection, database], () => Get(connection, database).HasUserObjects, ct);

    public Task SetRecoveryModelAsync(SqlConnection connection, string database, string recoveryModel, CancellationToken ct = default)
        => Reply([connection, database, recoveryModel], () =>
        {
            Calls.Add($"recovery {Server(connection)} {database} {recoveryModel}");
            Get(connection, database).RecoveryModel = recoveryModel;
        }, ct);

    public Task SetCompatibilityLevelAsync(SqlConnection connection, string database, int level, CancellationToken ct = default)
        => Reply([connection, database, level], () =>
        {
            Calls.Add($"compat {Server(connection)} {database} {level}");
            Get(connection, database).CompatibilityLevel = level;
        }, ct);

    public Task<bool> LoginExistsAsync(SqlConnection connection, string login, CancellationToken ct = default)
        => Reply([connection, login], () => Logins.Contains(login), ct);

    public Task SetOwnerAsync(SqlConnection connection, string database, string login, CancellationToken ct = default)
        => Reply([connection, database, login], () =>
        {
            Calls.Add($"owner {Server(connection)} {database} {login}");
            Get(connection, database).Owner = login;
        }, ct);

    public Task<List<DatabaseFileInfo>> GetFilesAsync(SqlConnection connection, string database, CancellationToken ct = default)
        => Reply<List<DatabaseFileInfo>>([connection, database], () =>
        {
            var d = Get(connection, database);
            return new List<DatabaseFileInfo>
            {
                new(database, 0, d.DataSize, d.DataGrowth, false, -1, AvailableBytes),
                new(database + "_log", 1, d.LogSize, d.LogGrowth, false, -1, AvailableBytes),
            };
        }, ct);

    public Task ModifyFileAsync(SqlConnection connection, string database, string logicalName, long? sizeBytes, long? growth,
        bool growthIsPercent, long? maxSizeBytes, CancellationToken ct = default)
        => Reply([connection, database, logicalName, sizeBytes, growth, growthIsPercent, maxSizeBytes], () =>
        {
            Calls.Add($"file {Server(connection)} {database} {logicalName} size={sizeBytes} growth={growth}{(growthIsPercent ? "%" : "")} max={maxSizeBytes}");
            if (FailNextGrowth && sizeBytes is not null)
            {
                FailNextGrowth = false;
                throw SqlExceptions.WithNumbers(5149);
            }
            var d = Get(connection, database);
            var isLog = logicalName.EndsWith("_log", StringComparison.Ordinal);
            if (sizeBytes is { } size)
                if (isLog) d.LogSize = size; else d.DataSize = size;
            if (growth is { } g && !growthIsPercent)
                if (isLog) d.LogGrowth = g; else d.DataGrowth = g;
        }, ct);

    public long AvailableBytes { get; set; } = 50L << 30;
    public bool FailNextGrowth { get; set; }

    public Task ReleaseFailedGrowthAsync(SqlConnection connection, string database, string logicalName, long sizeBytes, CancellationToken ct = default)
        => Reply([connection, database, logicalName, sizeBytes], () => Calls.Add($"release {Server(connection)} {database} {logicalName} {sizeBytes}"), ct);

    public Task<string> DropOrphanCopyAsync(SqlConnection connection, string database, string folder, string fileName, CancellationToken ct = default)
        => Reply<string>([connection, database, folder, fileName], () =>
        {
            Calls.Add($"orphan {Server(connection)} {database} {folder}/{fileName}");
            Databases.Remove((Server(connection), database));
            return $"{folder}/{fileName}";
        }, ct);

    public Task DropDatabaseAsync(SqlConnection connection, string database, CancellationToken ct = default)
        => Reply([connection, database], () =>
        {
            Calls.Add($"drop {Server(connection)} {database}");
            Databases.Remove((Server(connection), database));
        }, ct);
}
