using MsSqlOperator.Entities.Common;

namespace MsSqlOperator.Operator.Abstractions;

/// <summary>The status of a resource that reports conditions: every kind of the operator.</summary>
public interface IHasConditions
{
    List<ConditionStatus>? Conditions { get; set; }
}

/// <summary>The conditions of a resource, for the runtime, which is generic over the kinds.</summary>
public interface IConditionedEntity
{
    /// <summary>The conditions, null when there are none; <paramref name="create"/> adds the list, and the
    /// status before it when the resource has none yet.</summary>
    List<ConditionStatus>? GetConditions(bool create);
}
