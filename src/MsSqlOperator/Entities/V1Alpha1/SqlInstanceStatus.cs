using MsSqlOperator.Entities.Common;
using MsSqlOperator.Operator.Abstractions;

namespace MsSqlOperator.Entities.V1Alpha1;

public class SqlInstanceStatus : IHasConditions
{
    public string Phase { get; set; } = Phases.Pending;
    public long ObservedGeneration { get; set; }
    public string? Version { get; set; }
    public string? Edition { get; set; }

    /// <summary>The image the operator resolved from version/cumulativeUpdate/image/imageTag — the
    /// build the instance is meant to run.</summary>
    public string? Image { get; set; }

    /// <summary>The patch level that image deploys, e.g. <c>CU25</c>. Null for an image whose tag the
    /// operator cannot read (a custom reference or a digest).</summary>
    public string? CumulativeUpdate { get; set; }

    /// <summary>The OS base that image is built on, e.g. <c>ubuntu-22.04</c>.</summary>
    public string? BaseOs { get; set; }

    /// <summary>SERVERPROPERTY('ProductVersion') of the engine actually answering, e.g.
    /// <c>16.0.4195.2</c>. What <c>image</c> says is desired; this is what is running — they differ
    /// while a pod is still on the old image, and that gap is the only honest signal that a CU
    /// upgrade has not landed yet.</summary>
    public string? ProductVersion { get; set; }

    public string? Endpoint { get; set; }
    public MemoryStatus? Memory { get; set; }

    /// <summary>Full-Text Search state: what the operator was previously blind to.</summary>
    public FullTextStatus? FullText { get; set; }
    public List<PodStatus>? PodStatuses { get; set; }

    /// <summary>sha256 of the machine key the data was created with. A mounted key with another
    /// fingerprint sets MachineKeyChanged: the Service Master Key on the volumes needs the original.</summary>
    public string? MachineKeySha256 { get; set; }

    /// <summary>The pod a node maintenance is about to stop, and the signals seen.</summary>
    public MaintenanceStatus? Maintenance { get; set; }

    public List<ConditionStatus>? Conditions { get; set; }
}

public class PodStatus
{
    public string Name { get; set; } = string.Empty;
    public bool Ready { get; set; }
    public string? Role { get; set; }
}

/// <summary>
/// Full-Text Search state of an instance. The operator had no idea whether full-text
/// was even installed, let alone whether a population was running — so the failure it
/// caused (pods taking many minutes to become genuinely usable after a restart, because the engine
/// resumes interrupted population crawls at startup) was invisible to every signal the operator
/// published.
/// </summary>
public class FullTextStatus
{
    /// <summary>Whether the Full-Text Search package is installed on this instance.</summary>
    public bool Installed { get; set; }

    /// <summary>sp_fulltext_service 'upgrade_option': Import | Rebuild | Reset. Rebuild/Reset
    /// repopulate every catalogue on the first boot after an engine upgrade.</summary>
    public string? UpgradeOption { get; set; }

    /// <summary>Population crawls currently queued or running.</summary>
    public int ActivePopulations { get; set; }
}
