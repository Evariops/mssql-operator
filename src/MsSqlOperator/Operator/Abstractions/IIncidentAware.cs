namespace MsSqlOperator.Operator.Abstractions;

/// <summary>
/// Implemented by a custom resource whose status tells that something is being lost or repaired. The
/// runtime then reads it from the API server at the start of each pass, never from the watch, and serves
/// it ahead of the others when the leadership is taken. Implement it explicitly, so that it is neither
/// serialized nor part of the CRD.
/// </summary>
public interface IIncidentAware
{
    /// <summary>False only when the status says that everything is in order.</summary>
    bool InIncident { get; }
}
