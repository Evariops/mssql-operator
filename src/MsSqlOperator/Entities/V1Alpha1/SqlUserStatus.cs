using MsSqlOperator.Entities.Common;
using MsSqlOperator.Operator.Abstractions;

namespace MsSqlOperator.Entities.V1Alpha1;

/// <summary>
/// Slim, etcd-light status: convergence signal + O(1) roll-up scalars only. Per-target /
/// per-replica login and per-database user/role detail is no longer stored here — it is served live by
/// the aggregated APIService (<c>sqlusertargets</c>), emitted as Events, and counted via metrics.
/// </summary>
public class SqlUserStatus : IHasConditions
{
    /// <summary>The login name last applied in SQL: when the spec name differs,
    /// the controller renames the login (SID preserved) instead of orphaning the old one.</summary>
    public string? AppliedLoginName { get; set; }

    public string Phase { get; set; } = Phases.Pending;
    public long ObservedGeneration { get; set; }

    public string? EffectiveExpiresAt { get; set; }
    public bool Expired { get; set; }
    public DateTime? RevokedAt { get; set; }

    /// <summary>Targets (instances/AGs) matched by the selector.</summary>
    public int TotalTargets { get; set; }

    /// <summary>Targets fully provisioned this pass.</summary>
    public int ReadyTargets { get; set; }

    /// <summary>Targets that failed provisioning this pass.</summary>
    public int FailedTargets { get; set; }

    /// <summary>Grants this resource made, per target (<c>{kind}/{target}|{grant}|{value}</c>): the
    /// ones the spec no longer asks for are revoked. The databases that received the same grants share
    /// one <c>dgrants</c> entry. A grant made outside the operator is never listed, so it is never
    /// revoked.</summary>
    public List<string>? AppliedGrants { get; set; }

    /// <summary>Failed cleanup attempts per target while the resource is being deleted (kept
    /// in the status, not in annotations written over the user's manifest).</summary>
    public Dictionary<string, int>? FinalizeAttempts { get; set; }

    /// <summary>Servers (<c>{kind}/{target}[/{replica}]</c>) on which the login was dropped while the
    /// resource is being deleted: each one is handled on its own, and the finalizer completes
    /// once all of them are.</summary>
    public List<string>? RevokedServers { get; set; }

    public List<ConditionStatus>? Conditions { get; set; }
}
