using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MsSqlOperator.Services.Kubernetes;

/// <summary>
/// What each resource already did on its targets, in memory. A pass that left a target behind (down,
/// busy) comes back after some seconds: it then works on that target, and not again on the ones that
/// converged less than <see cref="Fresh"/> ago. A pass that follows a complete one works on all of
/// them, so a drift is repaired as soon as before. Lost with the process: the next pass then works on
/// every target.
/// </summary>
public sealed class TargetProgress(TimeProvider? clock = null)
{
    /// <summary>The period of the resync: a healthy target is never looked at less often because
    /// another one is down.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);

    private sealed class Passes
    {
        public bool Incomplete { get; set; }
        public Dictionary<string, (string Fingerprint, DateTimeOffset At)> Done { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Failed { get; } = new(StringComparer.Ordinal);
    }

    private readonly ConcurrentDictionary<string, Passes> _byResource = new(StringComparer.Ordinal);
    private TimeProvider Clock => clock ?? TimeProvider.System;

    /// <summary>Whether this pass may leave <paramref name="target"/> alone: the previous pass was
    /// incomplete, and the target converged lately on the same <paramref name="fingerprint"/>.</summary>
    public bool IsDone(string? uid, string target, string fingerprint)
    {
        if (uid is null || !_byResource.TryGetValue(uid, out var passes))
            return false;
        lock (passes)
            return passes.Incomplete && passes.Done.TryGetValue(target, out var done)
                && done.Fingerprint == fingerprint && Clock.GetUtcNow() - done.At < Fresh;
    }

    /// <summary><paramref name="target"/> converged, with nothing to say about it: one that carries a
    /// condition of the resource is worked on at every pass, so that the condition stays true.</summary>
    public void Converged(string? uid, string target, string fingerprint)
    {
        if (uid is null)
            return;
        var passes = _byResource.GetOrAdd(uid, static _ => new Passes());
        lock (passes)
        {
            passes.Done[target] = (fingerprint, Clock.GetUtcNow());
            passes.Failed.Remove(target);
        }
    }

    /// <summary><paramref name="target"/> failed: the next pass goes to it last, so that a pass that runs
    /// out of time on dead targets does not always leave the same healthy ones behind.</summary>
    public void Failed(string? uid, string target)
    {
        if (uid is null)
            return;
        var passes = _byResource.GetOrAdd(uid, static _ => new Passes());
        lock (passes)
            passes.Failed.Add(target);
    }

    public bool FailedLately(string? uid, string target)
    {
        if (uid is null || !_byResource.TryGetValue(uid, out var passes))
            return false;
        lock (passes)
            return passes.Failed.Contains(target);
    }

    /// <summary>The end of a pass; <paramref name="complete"/> when no target was left behind.</summary>
    public void EndPass(string? uid, bool complete)
    {
        if (uid is null)
            return;
        if (complete)
        {
            _byResource.TryRemove(uid, out _);
            return;
        }
        var passes = _byResource.GetOrAdd(uid, static _ => new Passes());
        lock (passes)
            passes.Incomplete = true;
    }

    /// <summary>Drops what is known of a deleted resource.</summary>
    public void Forget(string? uid)
    {
        if (uid is not null)
            _byResource.TryRemove(uid, out _);
    }

    /// <summary>A digest of everything the work on a target depends on. Passwords are part of it: only
    /// their digest stays in memory.</summary>
    public static string Fingerprint(params string?[] parts)
    {
        var text = new StringBuilder();
        foreach (var part in parts)
            text.Append(CultureInfo.InvariantCulture, $"{part?.Length ?? -1}:{part};");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}
