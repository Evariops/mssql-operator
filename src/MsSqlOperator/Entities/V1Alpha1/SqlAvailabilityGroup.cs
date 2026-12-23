using k8s.Models;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Operator.Abstractions;

namespace MsSqlOperator.Entities.V1Alpha1;

[KubernetesEntity(Group = "mssql-operator.evariops.com", ApiVersion = "v1alpha1", Kind = "SqlAvailabilityGroup", PluralName = "sqlavailabilitygroups")]
[PrinterColumn("Phase", ".status.phase")]
[PrinterColumn("Primary", ".status.primaryReplica", priority: 1)]
[PrinterColumn("CU", ".status.cumulativeUpdate", priority: 1)]
[PrinterColumn("Build", ".status.primaryProductVersion", priority: 1)]
[PrinterColumn("Age", ".metadata.creationTimestamp", "date")]
public class SqlAvailabilityGroup : CustomKubernetesEntity<SqlAvailabilityGroupSpec, SqlAvailabilityGroupStatus>, IIncidentAware
{
    /// <summary>Anything but a running AG with a primary that answers, no failover, fencing, maintenance or
    /// rolling update: the passes of such an AG decide on what the API server holds now.</summary>
    bool IIncidentAware.InIncident => Status is not
    {
        Phase: Phases.Running,
        PrimaryReplica.Length: > 0,
        PrimaryUnreachableCount: 0,
        PrimaryUnreachableSince: null,
        PrimaryUnreachableFromOperatorSince: null,
        Fencing: null,
        FailoverIntent: null,
        PendingFailover: null,
        Maintenance: null,
        RollingUpdate: null or { Phase: RollingUpdatePhases.Idle },
    };
}
