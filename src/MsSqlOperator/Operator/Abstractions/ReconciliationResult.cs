namespace MsSqlOperator.Operator.Abstractions;

/// <summary>
/// Outcome of a reconcile/finalize pass, replacing KubeOps' <c>ReconciliationResult</c>.
/// <see cref="RequeueAfter"/> asks the runtime to re-enqueue the entity after the delay.
/// </summary>
public sealed class ReconciliationResult<TEntity>
{
    public TEntity Entity { get; init; } = default!;

    /// <summary>
    /// Counted from the start of the pass: an interval between passes stays that interval whatever a pass
    /// takes. A pass longer than three quarters of it is followed by a quarter of it, never by nothing.
    /// With <see cref="Urgent"/>, counted from the end of the pass: the time to something, computed there.
    /// </summary>
    public TimeSpan? RequeueAfter { get; init; }

    /// <summary>The requeue goes ahead of the ordinary keys of its kind: an AG without a primary or
    /// in the middle of a failover is not served behind every other AG of the fleet. That pass, and its
    /// retries when it fails, start from a read of the API server.</summary>
    public bool Urgent { get; init; }

    public bool IsSuccess { get; init; } = true;

    public string? ErrorMessage { get; init; }

    public Exception? Error { get; init; }

    public static ReconciliationResult<TEntity> Success(TEntity entity, TimeSpan? requeueAfter = null)
        => new() { Entity = entity, RequeueAfter = requeueAfter, IsSuccess = true };

    public static ReconciliationResult<TEntity> Failure(TEntity entity, string message, Exception? error = null, TimeSpan? requeueAfter = null)
        => new() { Entity = entity, IsSuccess = false, ErrorMessage = message, Error = error, RequeueAfter = requeueAfter };
}
