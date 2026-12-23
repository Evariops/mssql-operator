using System.Text.RegularExpressions;

namespace MsSqlOperator.ClusterQa.Infrastructure;

/// <summary>
/// Brings up the full HA fixture on the target cluster once per scenario collection: namespace,
/// secrets, a 3-replica synchronous Always On AG (co-located via amd64 nodeSelector, no anti-
/// affinity), a real seeded database joined to the AG, the in-cluster continuous-writer probe, and a
/// write load the failover scenarios switch on. Three replicas, as in the measurements the thresholds
/// come from: with two, the writes wait for the lost replica to come back even after the failover.
/// Scenarios then exercise failovers against it. Torn down on dispose unless <c>QA_KEEP=1</c>.
///
/// Assets (manifests + seed SQL) live in <c>assets/</c> and are the single source of truth shared
/// with the manual runbook; the namespace token is substituted so the suite can run in any
/// namespace.
/// </summary>
public sealed class AgQaEnvironment : IAsyncLifetime
{
    private const string AssetNamespaceToken = "mssql-ha";
    public const string SaPassword = "Str0ng#HA#Sa#2026";
    public const string AgName = "ha";
    public const string Database = "ShopDB";
    public const int Replicas = 3;

    /// <summary>How long the load runs before a failure: enough log for the redo and the recovery to
    /// have something to do.</summary>
    private static readonly TimeSpan LoadWarmUp = TimeSpan.FromSeconds(30);

    public Kubectl Kubectl { get; }
    public string Namespace { get; }
    public WriteProbe Probe { get; }

    private readonly string _assetsDir = Path.Combine(AppContext.BaseDirectory, "assets");

    public AgQaEnvironment()
    {
        Namespace = QaConfig.Namespace;
        Kubectl = new Kubectl(QaConfig.KubeContext, Namespace);
        Probe = new WriteProbe(this);
    }

    public async ValueTask InitializeAsync()
    {
        if (!QaConfig.Enabled) return; // collection fixtures run even when all facts skip; do nothing.

        await Kubectl.ApplyAsync(Asset("ag.yaml"));
        await WaitForAgPhaseAsync("Running", TimeSpan.FromMinutes(10));

        // Seed real data on the current primary, then join the DB to the AG and wait for sync.
        var primary = await PrimaryAsync();
        await Kubectl.ExecSqlScriptAsync(primary, SaPassword, Asset("seed.sql"));
        await Kubectl.ApplyAsync(Asset("agdb.yaml"));
        await WaitForSagdbAsync("Synchronized", TimeSpan.FromMinutes(10));

        await Kubectl.ApplyAsync(Asset("load.yaml"));
        await Kubectl.ApplyAsync(Asset("probe.yaml"));
        await Kubectl.RunAsync(default, "-n", Namespace, "rollout", "status", "deploy/ha-probe", "--timeout=120s");
    }

    public async ValueTask DisposeAsync()
    {
        if (!QaConfig.Enabled || QaConfig.Keep) return;
        await Kubectl.DeleteNamespaceAsync(Namespace);
    }

    /// <summary>The replica the operator currently reports as PRIMARY (status.primaryReplica).</summary>
    public Task<string> PrimaryAsync(CancellationToken ct = default)
        => Kubectl.GetJsonPathAsync("sqlavailabilitygroup", AgName, "{.status.primaryReplica}", ct);

    /// <summary>The pod the R/W listener Endpoints currently route to (the confirmed writer).</summary>
    public Task<string> ListenerTargetAsync(CancellationToken ct = default)
        => Kubectl.GetJsonPathAsync("endpoints", $"{AgName}-listener", "{.subsets[0].addresses[0].targetRef.name}", ct);

    /// <summary>Runs a scalar query against a pod and returns the trimmed single value.</summary>
    public async Task<string> ScalarAsync(string pod, string query, string? database = null, CancellationToken ct = default)
        => (await Kubectl.ExecSqlAsync(pod, SaPassword, $"SET NOCOUNT ON; {query}", database ?? Database, ct)).Trim();

    public Task<string> ProbeLogsAsync(int tail = 4000, CancellationToken ct = default)
        => Kubectl.LogsAsync("app=ha-probe", tail, bySelector: true, ct);

    /// <summary>The replicas other than <paramref name="pod"/>.</summary>
    public static IEnumerable<string> OtherReplicas(string pod)
        => Enumerable.Range(0, Replicas).Select(i => $"{AgName}-{i}").Where(name => name != pod);

    /// <summary>Rewrites the ballast table through the listener until the result is disposed.</summary>
    public async Task<IAsyncDisposable> StartLoadAsync()
    {
        await ScaleLoadAsync(1);
        await Kubectl.RunAsync(default, "-n", Namespace, "rollout", "status", "deploy/ha-load", "--timeout=120s");
        await Task.Delay(LoadWarmUp);
        return new Load(this);
    }

    private Task ScaleLoadAsync(int replicas)
        => Kubectl.RunAsync(default, "-n", Namespace, "scale", "deploy/ha-load", $"--replicas={replicas}");

    private sealed class Load(AgQaEnvironment env) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await env.ScaleLoadAsync(0);
    }

    /// <summary>Waits until every replica is Ready and healthy, for three looks in a row: right after a
    /// failure, the status still says what the operator saw before it.</summary>
    public async Task WaitForHealthyAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var expectedHealth = string.Join(' ', Enumerable.Repeat("HEALTHY", Replicas));
        var expectedReady = string.Join(' ', Enumerable.Repeat("True", Replicas));
        var deadline = DateTime.UtcNow + timeout;
        string health = "", ready = "";
        for (var looks = 0; DateTime.UtcNow < deadline; await Task.Delay(TimeSpan.FromSeconds(5), ct))
        {
            health = await Kubectl.GetJsonPathAsync("sqlavailabilitygroup", AgName, "{.status.replicas[*].synchronizationState}", ct);
            ready = (await Kubectl.RunAsync(ct, "-n", Namespace, "get", "pods", "-l", $"mssql-operator.evariops.com/ag={AgName}",
                "-o", "jsonpath={.items[*].status.conditions[?(@.type=='Ready')].status}")).Trim();
            looks = health == expectedHealth && ready == expectedReady ? looks + 1 : 0;
            if (looks == 3) return;
        }
        throw new TimeoutException($"AG {AgName} not healthy within {timeout}: replicas {health}; pods Ready {ready}");
    }

    public Task FailoverToAsync(int ordinal, CancellationToken ct = default)
        => Kubectl.AnnotateAsync("sqlavailabilitygroup", AgName,
            $"mssql-operator.evariops.com/failover-to={ordinal}", ct);

    public async Task WaitForAgPhaseAsync(string phase, TimeSpan timeout, CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await Kubectl.GetJsonPathAsync("sqlavailabilitygroup", AgName, "{.status.phase}", ct) == phase) return;
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
        throw new TimeoutException($"AG {AgName} did not reach phase {phase} within {timeout}");
    }

    private async Task WaitForSagdbAsync(string phase, TimeSpan timeout, CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await Kubectl.GetJsonPathAsync("sqlavailabilitygroupdatabase", "shopdb-membership", "{.status.phase}", ct) == phase) return;
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
        throw new TimeoutException($"Database membership did not reach {phase} within {timeout}");
    }

    public string Asset(string file)
    {
        var raw = File.ReadAllText(Path.Combine(_assetsDir, file));
        // Substitute the namespace token everywhere (manifest metadata + the probe's listener FQDN).
        raw = Regex.Replace(raw, $@"\b{Regex.Escape(AssetNamespaceToken)}\b", Namespace);
        // On a multi-node cluster, spread the replicas one-per-node so a node fault is a real test;
        // on the single-amd64-node case (e.g. a test cluster) the token expands to nothing (co-location).
        var antiAffinity = QaConfig.AntiAffinity
            ? "  antiAffinity:\n    requiredSelfAntiAffinity:\n      topologyKey: kubernetes.io/hostname"
            : "";
        raw = raw.Replace("# __ANTIAFFINITY__", antiAffinity)
            .Replace("__SEED_MB__", QaConfig.SeedMegabytes.ToString())
            .Replace("__LOAD_MB_S__", QaConfig.LoadMegabytesPerSecond.ToString());
        // Without a default StorageClass on the cluster, every volume names one.
        if (QaConfig.StorageClass is { Length: > 0 } storageClass)
            raw = Regex.Replace(raw, @"(\b(?:data|log|backup):\s*\{\s*size:\s*[^,}\s]+)\s*\}", $"$1, storageClassName: {storageClass} }}");
        return raw;
    }
}

[CollectionDefinition(Name)]
public sealed class AgQaCollection : ICollectionFixture<AgQaEnvironment>
{
    public const string Name = "AvailabilityGroup HA (live cluster)";
}
