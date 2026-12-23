using System.Collections.Concurrent;

namespace MsSqlOperator.Services.Kubernetes;

/// <summary>
/// What this process has already found done, so that a pass repeated every minute does not ask for it
/// again: the cleanup of what an earlier version left, the backup of a key that has not changed since.
/// In memory: after a restart, everything is checked once more. What someone can undo behind the
/// operator's back is asked with a validity, which bounds how long that stays unseen.
/// </summary>
public sealed class SettledChecks(TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<(string Check, string Subject), (string State, DateTimeOffset At)> _settled = new();

    /// <summary>True when <paramref name="check"/> was settled for this subject in this very
    /// <paramref name="state"/>, less than <paramref name="validity"/> ago (null: at any time).</summary>
    public bool IsSettled(string check, string subject, string state = "", TimeSpan? validity = null)
        => _settled.TryGetValue((check, subject), out var last) && last.State == state
           && (validity is not { } limit || _clock.GetUtcNow() - last.At < limit);

    public void Settle(string check, string subject, string state = "")
        => _settled[(check, subject)] = (state, _clock.GetUtcNow());

    /// <summary>Forgets a resource that is gone: its UID is the subject of its checks, or starts it when
    /// a check is made for each of its parts (<c>uid/part</c>).</summary>
    public void Forget(string subject)
    {
        foreach (var key in _settled.Keys.Where(k => k.Subject == subject || k.Subject.StartsWith(subject + "/", StringComparison.Ordinal)))
            _settled.TryRemove(key, out _);
    }
}
