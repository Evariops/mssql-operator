namespace MsSqlOperator.ClusterQa.Infrastructure;

/// <summary>
/// Environment-driven configuration for the cluster-QA run. All knobs are env vars so the same
/// suite can target a kind cluster, a staging cluster, or production read-only — without code
/// changes. <see cref="Enabled"/> is the master gate (see <see cref="ClusterFactAttribute"/>).
/// </summary>
public static class QaConfig
{
    /// <summary>Master gate: scenarios run only when QA_CLUSTER is truthy. Default off, so an
    /// accidental `dotnet test` on a dev box skips every scenario instead of failing.</summary>
    public static bool Enabled =>
        (Environment.GetEnvironmentVariable("QA_CLUSTER") ?? "").Trim() is "1" or "true" or "yes";

    /// <summary>kubeconfig context to target. Empty => current context.</summary>
    public static string KubeContext => Environment.GetEnvironmentVariable("QA_KUBE_CONTEXT") ?? "";

    /// <summary>Namespace the QA workloads (AG, DB, probe) are created in. Wiped on teardown.</summary>
    public static string Namespace => Env("QA_NAMESPACE", "mssql-ha-qa");

    /// <summary>Spread the AG replicas one-per-node (requiredSelfAntiAffinity). Needs as many
    /// schedulable amd64 nodes as replicas; makes a node-fault test meaningful on a multi-node cluster.</summary>
    public static bool AntiAffinity => Truthy("QA_ANTIAFFINITY");

    /// <summary>StorageClass of the AG volumes (data, log, backup). Empty => the cluster default; a
    /// cluster without a default StorageClass needs it, or every PVC stays Pending.</summary>
    public static string StorageClass => Env("QA_STORAGE_CLASS", "");

    /// <summary>Keep the namespace after the run (for post-mortem). QA_KEEP=1.</summary>
    public static bool Keep => (Environment.GetEnvironmentVariable("QA_KEEP") ?? "").Trim() is "1" or "true";

    /// <summary>Size of the table the seed fills besides the business tables: a database of a few
    /// megabytes has nothing to redo or to recover, and its failovers say nothing of a real one.</summary>
    public static int SeedMegabytes => Int("QA_SEED_MB", 512);

    /// <summary>Data the load rewrites per second during the failovers. It writes about twice as much log,
    /// which the log volume keeps for the whole run.</summary>
    public static int LoadMegabytesPerSecond => Int("QA_LOAD_MB_S", 2);

    // Upper bounds, in seconds, on the write interruption of each scenario: about twice what a healthy
    // operator does. On a slow or shared cluster, raise them rather than skip the scenarios.

    /// <summary>Planned failover: 1.6 to 3.8 s in docs/failure-modes.md.</summary>
    public static int MaxPlannedFailoverGapSeconds => Int("QA_MAX_FAILOVER_GAP_S", 8);

    /// <summary>Primary pod killed: 12.7 to 16.6 s, it comes back before the detection window ends.</summary>
    public static int MaxPodKilledGapSeconds => Int("QA_MAX_POD_KILLED_GAP_S", 35);

    /// <summary>Primary process frozen: 52 to 60 s on a local bench.</summary>
    public static int MaxFrozenGapSeconds => Int("QA_MAX_FROZEN_GAP_S", 120);

    /// <summary>Primary cut off from everything: the same sequence as a frozen process.</summary>
    public static int MaxIsolatedGapSeconds => Int("QA_MAX_ISOLATED_GAP_S", 120);

    private static string Env(string name, string fallback)
    {
        var v = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(v) ? fallback : v;
    }

    private static int Int(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : fallback;

    private static bool Truthy(string name) =>
        (Environment.GetEnvironmentVariable(name) ?? "").Trim() is "1" or "true" or "yes";
}
