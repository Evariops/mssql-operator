using System.Text.Json;

namespace MsSqlOperator.Services.SqlServer;

/// <summary>
/// The grants a SqlUser made on one target, persisted in <c>status.appliedGrants</c> as
/// <c>{kind}/{target}|{grant kind}|{value}</c>. Without it, removing a role, a permission or a
/// database from the spec revoked nothing: privileges only ever accumulated and SQL Server drifted
/// away from the declaration. Only what the operator itself granted is recorded, so a grant made by
/// a DBA is never revoked.
/// </summary>
/// <remarks>
/// The grants in the databases take one entry per distinct set of grants, with the databases that carry
/// it: an entry per grant and per database brought the status of a user of hundreds of databases near
/// the size limit of an object. The entries written by the versions before this format are still read.
/// </remarks>
internal sealed class GrantLedger
{
    public const string ServerRole = "srole";
    public const string ServerPermission = "sperm";

    /// <summary>A set of database grants and the databases that carry it, in JSON.</summary>
    private const string DatabaseGrantSet = "dgrants";

    /// <summary>Marker: the records of the database users were read once into the ledger. Its value is the
    /// format of the database grants: an operator of an earlier version does not find the value it knows,
    /// and rebuilds its own ledger from those records.</summary>
    private const string DatabaseRecords = "dbrecords";
    private const string CurrentFormat = "2";
    private const string PerGrantFormat = "1";

    // The per-grant format: the user, a role, a schema permission of one database.
    private const string DatabaseUser = "duser";
    private const string DatabaseRole = "drole";
    private const string SchemaPermission = "schema";

    private const char Separator = '|';

    private readonly string _target;
    private readonly Dictionary<string, HashSet<string>> _byKind = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DatabaseGrants> _databases = new(StringComparer.Ordinal);

    private GrantLedger(string target) => _target = target;

    /// <summary>The ledger of <paramref name="target"/> as recorded in the status entries.</summary>
    public static GrantLedger For(IEnumerable<string>? entries, string target)
    {
        var ledger = new GrantLedger(target);
        var prefix = target + Separator;
        var sets = new List<string>();
        foreach (var entry in entries ?? [])
        {
            if (!entry.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            var rest = entry[prefix.Length..];
            var cut = rest.IndexOf(Separator);
            if (cut <= 0 || cut >= rest.Length - 1)
                continue;
            var (kind, value) = (rest[..cut], rest[(cut + 1)..]);
            if (kind == DatabaseGrantSet)
                sets.Add(value);
            else
                ledger.Set(kind).Add(value);
        }

        ledger.ReadPerGrantEntries();
        // Entries of both formats: an earlier version ran after this one and kept the sets it does not
        // know. Its own entries are the latest.
        if (!ledger.Values(DatabaseRecords).Contains(PerGrantFormat))
            foreach (var set in sets)
                ledger.ReadGrantSet(set);
        if (ledger.DatabaseRecordsRead)
            ledger.MarkDatabaseRecordsRead(); // in the current format from now on
        return ledger;
    }

    private void ReadPerGrantEntries()
    {
        var roles = Values(DatabaseRole).Select(Split2).ToLookup(r => r.Database, r => r.Name, StringComparer.Ordinal);
        var schema = Values(SchemaPermission).Select(Split3).ToLookup(s => s.Database, s => Join(s.Schema, s.Permission), StringComparer.Ordinal);
        var users = Values(DatabaseUser);
        foreach (var db in users.Concat(roles.Select(r => r.Key)).Concat(schema.Select(s => s.Key)).Distinct(StringComparer.Ordinal))
            _databases[db] = DatabaseGrants.Of(users.Contains(db), roles[db], schema[db]);
        foreach (var kind in (string[])[DatabaseUser, DatabaseRole, SchemaPermission])
            _byKind.Remove(kind);
    }

    private void ReadGrantSet(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var grants = DatabaseGrants.From(doc.RootElement);
            foreach (var db in DatabaseGrants.Strings(doc.RootElement, "databases"))
                _databases[db] = grants;
        }
        catch (JsonException)
        {
            // Not written by the operator: the records of the database users tell the same.
        }
    }

    /// <summary>The records left on the database users were read into this ledger.</summary>
    public bool DatabaseRecordsRead => Values(DatabaseRecords).Count > 0;

    public void MarkDatabaseRecordsRead() => Replace(DatabaseRecords, [CurrentFormat]);

    public void AddRange(string kind, IEnumerable<string> values) => Set(kind).UnionWith(values);

    /// <summary>The values recorded for <paramref name="kind"/>.</summary>
    public IReadOnlyCollection<string> Values(string kind) => _byKind.TryGetValue(kind, out var set) ? set : [];

    /// <summary>Recorded values of <paramref name="kind"/> that are no longer desired.</summary>
    public List<string> Stale(string kind, IEnumerable<string> desired)
    {
        if (!_byKind.TryGetValue(kind, out var set))
            return [];
        var wanted = new HashSet<string>(desired, StringComparer.OrdinalIgnoreCase);
        return set.Where(v => !wanted.Contains(v)).ToList();
    }

    /// <summary>Once grants and revocations succeeded: the recorded values are exactly the desired ones.</summary>
    public void Replace(string kind, IEnumerable<string> values)
    {
        var set = Set(kind);
        set.Clear();
        set.UnionWith(values);
    }

    /// <summary>The databases where this resource granted something.</summary>
    public IReadOnlyCollection<string> Databases => _databases.Keys;

    /// <summary>What was granted in <paramref name="database"/>.</summary>
    public DatabaseGrants InDatabase(string database) => _databases.GetValueOrDefault(database) ?? DatabaseGrants.None;

    public void SetDatabase(string database, DatabaseGrants grants) => _databases[database] = grants;

    public void ForgetDatabase(string database) => _databases.Remove(database);

    /// <summary>The status list: entries of other targets untouched, this target's replaced; sorted
    /// so the status stays byte-stable across passes.</summary>
    public List<string>? Merge(IEnumerable<string>? entries)
    {
        var prefix = _target + Separator;
        var merged = (entries ?? []).Where(e => !e.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        foreach (var (kind, set) in _byKind)
            merged.AddRange(set.Select(v => $"{prefix}{kind}{Separator}{v}"));
        foreach (var same in _databases.GroupBy(d => d.Value.ToJson(), d => d, StringComparer.Ordinal))
        {
            var grants = same.First().Value;
            merged.Add(prefix + DatabaseGrantSet + Separator + JsonSerializer.Serialize(new
            {
                user = grants.User,
                roles = grants.Roles,
                schema = grants.Schema,
                databases = same.Select(d => d.Key).Order(StringComparer.Ordinal),
            }));
        }
        merged.Sort(StringComparer.Ordinal);
        return merged.Count == 0 ? null : merged;
    }

    public static string Join(params string[] parts) => string.Join(Separator, parts);

    /// <summary>Splits <c>{database}|{name}</c> from the right: role names are validated identifiers
    /// (no separator), a database name read from the server might contain one.</summary>
    public static (string Database, string Name) Split2(string value)
    {
        var cut = value.LastIndexOf(Separator);
        return (value[..cut], value[(cut + 1)..]);
    }

    /// <summary>Splits <c>{database}|{schema}|{permission}</c> from the right.</summary>
    public static (string Database, string Schema, string Permission) Split3(string value)
    {
        var (head, permission) = Split2(value);
        var (database, schema) = Split2(head);
        return (database, schema, permission);
    }

    private HashSet<string> Set(string kind)
    {
        if (!_byKind.TryGetValue(kind, out var set))
            _byKind[kind] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return set;
    }
}

/// <summary>What the operator granted to a login in one database, as recorded on the
/// database user (replicated with the database).</summary>
/// <param name="User">The operator created the database user.</param>
/// <param name="Roles">Database roles, sorted.</param>
/// <param name="Schema">Schema permissions, <c>schema|PERMISSION</c>, sorted.</param>
internal sealed record DatabaseGrants(bool User, IReadOnlyList<string> Roles, IReadOnlyList<string> Schema)
{
    public static readonly DatabaseGrants None = new(false, [], []);

    /// <summary>Sorted and without duplicates: the same grants always give the same record.</summary>
    public static DatabaseGrants Of(bool user, IEnumerable<string> roles, IEnumerable<string> schema) => new(user,
        [.. roles.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
        [.. schema.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]);

    public DatabaseGrants Union(DatabaseGrants other)
        => Of(User || other.User, Roles.Concat(other.Roles), Schema.Concat(other.Schema));

    public string ToJson() => JsonSerializer.Serialize(new { user = User, roles = Roles, schema = Schema });

    public static DatabaseGrants FromJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return From(doc.RootElement);
        }
        catch (JsonException)
        {
            return None;
        }
    }

    internal static DatabaseGrants From(JsonElement root)
        => Of(root.ValueKind == JsonValueKind.Object && root.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.True,
            Strings(root, "roles"), Strings(root, "schema"));

    internal static List<string> Strings(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null).OfType<string>().ToList()
            : [];
}

/// <summary>The server roles and permissions the operator granted to a login, as recorded
/// in the server's msdb.</summary>
internal sealed record ServerGrants(IReadOnlyList<string> Roles, IReadOnlyList<string> Permissions)
{
    public static readonly ServerGrants None = new([], []);

    public string ToJson() => JsonSerializer.Serialize(new Dictionary<string, IReadOnlyList<string>>
    {
        ["roles"] = Roles,
        ["permissions"] = Permissions,
    });

    public static ServerGrants FromJson(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return None;
        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(json);
            return new ServerGrants(parsed?.GetValueOrDefault("roles") ?? [], parsed?.GetValueOrDefault("permissions") ?? []);
        }
        catch (JsonException)
        {
            return None;
        }
    }
}
