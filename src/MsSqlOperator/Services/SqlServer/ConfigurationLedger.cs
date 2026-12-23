using Microsoft.Data.SqlClient;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Services.ConnectionFactory;
using MsSqlOperator.Services.Kubernetes;

namespace MsSqlOperator.Services.SqlServer;

/// <summary>
/// What a SqlConfiguration changed on each instance: the trace flags it turned on
/// and the sp_configure values it found before changing them. Persisted in the status; the former
/// per-instance annotations on the CR are imported once.
/// </summary>
public sealed class ConfigurationLedger
{
    public const string LegacyTraceFlagsAnnotationPrefix = "mssql-operator.evariops.com/managed-traceflags-";

    private readonly Dictionary<string, SortedSet<int>> _traceFlags = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, int>> _originals = new(StringComparer.Ordinal);

    /// <summary>True when legacy annotations were imported and must be removed from the CR.</summary>
    public bool ImportedLegacyAnnotations { get; private set; }

    public static ConfigurationLedger Load(SqlConfiguration config)
    {
        var ledger = new ConfigurationLedger();
        foreach (var entry in config.Status?.ManagedTraceFlags ?? [])
            ledger._traceFlags[entry.Instance] = new SortedSet<int>(entry.Flags);
        foreach (var entry in config.Status?.OriginalSettings ?? [])
            ledger.OriginalsOf(entry.Instance)[entry.Option] = entry.Value;

        foreach (var (key, value) in config.Metadata.Annotations ?? new Dictionary<string, string>())
        {
            if (!key.StartsWith(LegacyTraceFlagsAnnotationPrefix, StringComparison.Ordinal))
                continue;
            ledger.ImportedLegacyAnnotations = true;
            var instance = key[LegacyTraceFlagsAnnotationPrefix.Length..];
            var flags = ledger.TraceFlags(instance);
            foreach (var raw in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (int.TryParse(raw, out var flag) && flag > 0)
                    flags.Add(flag);
        }

        return ledger;
    }

    public IEnumerable<string> Instances => _traceFlags.Keys.Union(_originals.Keys, StringComparer.Ordinal);

    public bool IsEmpty => _traceFlags.Values.All(f => f.Count == 0) && _originals.Values.All(o => o.Count == 0);

    public SortedSet<int> TraceFlags(string instance)
    {
        if (!_traceFlags.TryGetValue(instance, out var flags))
            _traceFlags[instance] = flags = [];
        return flags;
    }

    /// <summary>Keeps the first value seen: the one in force before the operator touched the option.</summary>
    public void RecordOriginal(string instance, string option, int value) => OriginalsOf(instance).TryAdd(option, value);

    public IReadOnlyList<(string Option, int Value)> Originals(string instance)
        => _originals.TryGetValue(instance, out var originals) ? originals.Select(o => (o.Key, o.Value)).ToList() : [];

    public void ForgetOriginal(string instance, string option)
    {
        if (_originals.TryGetValue(instance, out var originals) && originals.Remove(option) && originals.Count == 0)
            _originals.Remove(instance);
    }

    public void Forget(string instance)
    {
        _traceFlags.Remove(instance);
        _originals.Remove(instance);
    }

    private Dictionary<string, int> OriginalsOf(string instance)
    {
        if (!_originals.TryGetValue(instance, out var originals))
            _originals[instance] = originals = new(StringComparer.OrdinalIgnoreCase);
        return originals;
    }

    /// <summary>
    /// Moves what was recorded under a replica's bare pod name — the legacy annotations, written
    /// before replicas got their own <see cref="ConfigTarget.Key"/> — to the replica's key. A name
    /// that is also a SqlInstance of the namespace stays with the instance.
    /// </summary>
    public void AdoptReplicaKeys(IReadOnlyCollection<ConfigTarget> targets)
    {
        var keys = targets.Select(t => t.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var legacy in Instances.Where(i => !keys.Contains(i)).ToList())
        {
            if (targets.FirstOrDefault(t => t.Instance == legacy) is not { } replica)
                continue;
            if (_traceFlags.Remove(legacy, out var flags))
                TraceFlags(replica.Key).UnionWith(flags);
            foreach (var (option, value) in Originals(legacy))
            {
                RecordOriginal(replica.Key, option, value);
                ForgetOriginal(legacy, option);
            }
        }
    }

    /// <summary>Writes the ledger into the status, sorted so it stays byte-stable.</summary>
    public void Save(SqlConfigurationStatus status)
    {
        var flags = _traceFlags.Where(kv => kv.Value.Count > 0)
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new ManagedTraceFlagsStatus { Instance = kv.Key, Flags = [.. kv.Value] })
            .ToList();
        var originals = _originals.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .SelectMany(kv => kv.Value.OrderBy(o => o.Key, StringComparer.OrdinalIgnoreCase)
                .Select(o => new OriginalSettingStatus { Instance = kv.Key, Option = o.Key, Value = o.Value }))
            .ToList();
        status.ManagedTraceFlags = flags.Count == 0 ? null : flags;
        status.OriginalSettings = originals.Count == 0 ? null : originals;
    }

    /// <summary>
    /// Undoes what the configuration did on one instance: turns off the trace flags it turned on and
    /// restores the sp_configure values it found, then forgets the instance. An option the instance
    /// now sets itself (<see cref="ConfigTarget.IsManagedByTheInstance"/>) is not put back.
    /// </summary>
    public async Task RevertAsync(ISqlServerManager sqlServerManager, SqlConnection connection, ConfigTarget target, CancellationToken ct)
    {
        var instance = target.Key;
        if (TraceFlags(instance).Count > 0)
        {
            var active = await sqlServerManager.GetActiveTraceFlagsAsync(connection, ct);
            foreach (var flag in TraceFlags(instance).Intersect(active).ToList())
                await sqlServerManager.DisableTraceFlagAsync(connection, flag, ct);
        }

        var originals = Originals(instance).Where(o => !target.IsManagedByTheInstance(o.Option)).ToList();
        if (originals.Count > 0)
        {
            var configured = await sqlServerManager.GetConfigAsync(connection, originals.Select(o => o.Option).ToList(), ct);
            var restore = originals
                .Where(o => !configured.TryGetValue(o.Option, out var current) || current.Value != o.Value)
                .ToDictionary(o => o.Option, o => o.Value, StringComparer.OrdinalIgnoreCase);
            await sqlServerManager.ApplyConfigurationAsync(connection, restore, ct);
        }

        Forget(instance);
    }
}

/// <summary>One SQL Server process a configuration applies to: a SqlInstance, or one replica of an
/// availability group (<c>Instance</c> is then the pod name). <c>AllowsPrivileged</c>: the owner
/// carries the privileged opt-in annotation — a dangerous option is applied only there,
/// whatever allowDangerous the configuration declares.</summary>
public sealed record ConfigTarget(string Owner, string Instance, string Host, SecretReference? SaPasswordRef,
    bool HasMemorySpec, bool HasTempDbVolume, bool AllowsPrivileged = false)
{
    /// <summary>
    /// The ledger key of this server: the instance name, or <c>{ag}/{pod}</c> for a replica. The pod
    /// name alone can be the name of a SqlInstance of the namespace (an AG <c>sales</c> next to a
    /// SqlInstance <c>sales-0</c>): the two servers shared one ledger entry, and indexing the targets
    /// threw. A "/" never appears in a Kubernetes name.
    /// </summary>
    public string Key => Owner == Instance ? Instance : $"{Owner}/{Instance}";

    /// <summary>The kind of the owner, for the per-target limiter.</summary>
    public string OwnerKind => Owner == Instance ? TargetKinds.Instance : TargetKinds.AvailabilityGroup;

    /// <summary>The instance sets this option itself (spec.memory): a configuration neither applies
    /// it nor puts back the value it found before.</summary>
    public bool IsManagedByTheInstance(string option) => HasMemorySpec && IsMemoryOption(option);

    public static bool IsMemoryOption(string name)
        => name.Equals("max server memory (MB)", StringComparison.OrdinalIgnoreCase)
           || name.Equals("min server memory (MB)", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <paramref name="action"/> on each of these servers of one owner, one after the other: they share a
    /// ledger. Their connections are opened at once — a dead replica costs three seconds, not the retries
    /// of the regular profile before the next one is tried. A server that cannot be reached, or where the
    /// action fails, is returned with its error; the others are done.
    /// </summary>
    public static async Task<List<(ConfigTarget Server, Exception Error)>> ForEachAsync(IEnumerable<ConfigTarget> servers,
        ISqlConnectionFactory connectionFactory, string saPassword, Func<ConfigTarget, SqlConnection, Task> action, CancellationToken ct)
    {
        var failed = new List<(ConfigTarget, Exception)>();
        var opening = servers.Select(server => (Server: server, Connection: connectionFactory.OpenAsync(server.Host, SqlEndpoints.ContainerPort,
            saPassword, server.OwnerKind == TargetKinds.AvailabilityGroup ? SqlProfile.DdlFanout : SqlProfile.Ddl, "master", ct))).ToList();
        try
        {
            foreach (var (server, connection) in opening)
            {
                try
                {
                    await action(server, await connection);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    failed.Add((server, ex));
                }
            }
        }
        finally
        {
            foreach (var (_, connection) in opening)
            {
                await ((Task)connection).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (connection.IsCompletedSuccessfully)
                    await (await connection).DisposeAsync();
            }
        }
        return failed;
    }

    public static List<ConfigTarget> Build(IEnumerable<SqlInstance> instances, IEnumerable<SqlAvailabilityGroup> ags, string ns)
    {
        var targets = new List<ConfigTarget>();
        foreach (var instance in instances)
        {
            // Pod FQDN => container port 1433, always.
            targets.Add(new ConfigTarget(instance.Metadata.Name, instance.Metadata.Name,
                SqlEndpoints.InstancePodFqdn(instance.Metadata.Name, ns), instance.Spec.SaPasswordSecretRef,
                instance.Spec.Memory != null, instance.Spec.Storage?.TempDb != null,
                SqlIdentifierRules.AllowsPrivilegedRoles(instance.Metadata.Annotations)));
        }

        foreach (var ag in ags)
        {
            var tmpl = ag.Spec.InstanceTemplate ?? new AgInstanceTemplateSpec();
            for (var i = 0; i < ag.Spec.Replicas.Count; i++)
                targets.Add(new ConfigTarget(ag.Metadata.Name, $"{ag.Metadata.Name}-{i}",
                    SqlEndpoints.PodFqdn(ag.Metadata.Name, i, $"{ag.Metadata.Name}-headless", ns), ag.Spec.SaPasswordSecretRef,
                    tmpl.Memory != null, tmpl.Storage?.TempDb != null,
                    SqlIdentifierRules.AllowsPrivilegedRoles(ag.Metadata.Annotations)));
        }

        return targets;
    }
}
