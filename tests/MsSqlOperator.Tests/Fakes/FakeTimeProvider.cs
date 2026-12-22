namespace MsSqlOperator.Tests.Fakes;

/// <summary>
/// The clock of a test: it stands still until <c>Advance</c> or <c>SetUtcNow</c> moves it, and the
/// timers created on it (<c>Task.Delay(delay, clock, ct)</c>, a <c>CancellationTokenSource</c> with a
/// deadline, <c>CreateTimer</c>) fire when it passes their due time, never with real time.
/// </summary>
public sealed class FakeTimeProvider() : Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow)
{
    /// <summary>
    /// A <c>Task.Delay</c> on this clock ends at once and moves the clock by its length: a polling loop
    /// runs to its own limit without a real wait. A deadline is not a delay: a timed
    /// <c>CancellationTokenSource</c> or a <c>Task.WaitAsync</c> still expires only when the clock, moved
    /// by the delays, gets there.
    /// </summary>
    public bool SkipDelays { get; set; }

    /// <summary>Sets the clock. Forward, the timers it passes fire; backward it is a correction of the
    /// wall clock, which no timer sees.</summary>
    public new void SetUtcNow(DateTimeOffset value)
    {
        if (value < GetUtcNow())
            AdjustTime(value);
        else
            base.SetUtcNow(value);
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        if (SkipDelays && dueTime > TimeSpan.Zero && IsDelay(state))
            Advance(dueTime);
        return timer;
    }

    /// <summary>The state of a delay's timer is the task it completes, which has no result; that of
    /// <c>WaitAsync</c> is a <c>Task&lt;T&gt;</c>, and a token source passes itself.</summary>
    private static bool IsDelay(object? state) => state is Task && state.GetType().GetProperty(nameof(Task<int>.Result)) is null;
}
