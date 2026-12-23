using System.Text.Json;
using k8s.Autorest;
using Microsoft.Extensions.Logging;

namespace MsSqlOperator.Operator.Runtime;

/// <summary>
/// The robust watch mechanism, in one place for every watch of the operator: list → watch → list again,
/// with server-side rotation (<c>timeoutSeconds</c>), resume from the last resourceVersion seen (events and
/// bookmarks), a new list on 410 Gone, and failure escalation. It also says how far what it delivered can
/// be trusted (<see cref="IsCurrent"/>), for the caches fed by it.
/// </summary>
/// <param name="kind">Human label for logs (the watched Kind).</param>
/// <param name="logger">Logger for watch lifecycle and tolerance diagnostics.</param>
/// <param name="list">Performs a full list (<see cref="ResourceStream.ListAsync"/>); the watcher disposes it.</param>
/// <param name="watchSession">
/// Runs one watch session from a resourceVersion (<see cref="ResourceStream.WatchAsync"/>): it passes each
/// event to the supplied emit callback (after marking activity) and returns the resourceVersion to resume
/// from, or null to force a full list.
/// </param>
/// <param name="onRelist">Receives every item of a full list (for seeding / deletion detection). The
/// elements are only readable during the call.</param>
/// <param name="onEvent">Receives each ADDED/MODIFIED/DELETED watch event (type, object element), readable
/// during the call.</param>
/// <param name="time">Clock for <see cref="LastActivity"/> (injectable for tests).</param>
/// <param name="watchTimeoutSeconds">Server-side rotation timeout; also the readiness zombie base.</param>
/// <param name="stopIfResourceAbsent">
/// When true, a 404 (resource type not served — e.g. an optional CRD that isn't installed) stops
/// this watcher gracefully instead of retrying forever. Used by the owned-resource watch for
/// optional child types like CiliumNetworkPolicy.
/// </param>
/// <param name="metrics">Receives the lag, the losses and the last event of the watch.</param>
/// <param name="stopIfForbidden">When true, a 403 stops the watcher too: an optional watch
/// whose permission an older chart does not grant (the nodes) is disabled, not retried for ever.</param>
public sealed class ResourceWatcher(
    string kind,
    ILogger logger,
    Func<CancellationToken, Task<ResourceList>> list,
    Func<string?, Action, Action<string, JsonElement>, CancellationToken, Task<string?>> watchSession,
    Action<IReadOnlyList<JsonElement>> onRelist,
    Action<string, JsonElement> onEvent,
    TimeProvider? time = null,
    int watchTimeoutSeconds = 300,
    bool stopIfResourceAbsent = false,
    Abstractions.IReconcileMetrics? metrics = null,
    bool stopIfForbidden = false)
{
    /// <summary>Failures in a row after which the resume point itself is given up. Before, it is still
    /// good: a server that no longer accepts it says so (410).</summary>
    private const int FailuresBeforeRelist = 3;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private int _consecutiveFailures;
    private long _lastActivityTicks;
    private volatile bool _synced;
    private bool _heardInSession;

    /// <summary>The server-side watch rotation timeout (seconds); the readiness zombie check
    /// flags a stream with no activity for &gt; 2× this value.</summary>
    public int WatchTimeoutSeconds { get; } = watchTimeoutSeconds;

    /// <summary>True once the watcher has stopped because its resource type is not served (404).
    /// Such a watcher is excluded from the readiness zombie check.</summary>
    public bool Stopped { get; private set; }

    /// <summary>
    /// Wall-clock time of the last watch activity (relist, event, or bookmark). Drives the
    /// owned-watch zombie readiness check: no activity for &gt; 2× the server-side
    /// timeout means the stream is a silent zombie.
    /// </summary>
    public DateTimeOffset LastActivity
    {
        get => new(Volatile.Read(ref _lastActivityTicks), TimeSpan.Zero);
        private set => Volatile.Write(ref _lastActivityTicks, value.UtcTicks);
    }

    /// <summary>
    /// True while what this watcher delivered is what the API server holds, give or take the latency of
    /// the stream: a full list was read, the stream has not failed since without being heard again, and it
    /// said something — a bookmark at least, about one a minute — within its rotation time.
    /// </summary>
    public bool IsCurrent => _synced && !Stopped && _time.GetUtcNow() - LastActivity <= TimeSpan.FromSeconds(WatchTimeoutSeconds);

    private TimeSpan SilenceDeadline => TimeSpan.FromSeconds(WatchTimeoutSeconds * 2);

    public async Task RunAsync(CancellationToken ct)
    {
        LastActivity = _time.GetUtcNow();
        try
        {
            await RunLoopAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _synced = false;
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        string? resourceVersion = null;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Full relist only when we have no resumable resourceVersion (startup, 410 Gone). A
                // rotation or a lost connection resumes from the last seen RV.
                if (resourceVersion is null)
                {
                    _synced = false;
                    resourceVersion = await RelistAsync(ct).ConfigureAwait(false);
                    _synced = true;
                }
                await MsSqlOperator.Operator.Failpoint.HitAsync(MsSqlOperator.Operator.Failpoint.Names.WatchCut, ct).ConfigureAwait(false);
                _heardInSession = false;
                resourceVersion = await WatchFromAsync(resourceVersion, ct).ConfigureAwait(false);
                _consecutiveFailures = 0;
                if (_heardInSession && resourceVersion is not null)
                    continue;

                // Closed without a word, or a new list asked: every watch of the process is likely in the
                // same case at the same moment, and a server that closes at once must not be hammered.
                if (_time.GetUtcNow() - LastActivity > SilenceDeadline)
                    resourceVersion = null;
                await Task.Delay(Jitter.Around(TimeSpan.FromSeconds(1), 0.9), _time, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (HttpOperationException e) when (stopIfResourceAbsent && e.Response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                // The resource type is not served (e.g. an optional CRD that is not installed):
                // disable this watcher quietly rather than logging an error every 5s forever.
                logger.LogInformation("{Kind}: resource type not served (404); watch disabled", kind);
                Stopped = true;
                return;
            }
            catch (HttpOperationException e) when (stopIfForbidden && e.Response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                logger.LogWarning("{Kind}: list/watch forbidden (403), the ClusterRole lacks the permission; watch disabled", kind);
                Stopped = true;
                return;
            }
            catch (Exception e)
            {
                var gone = e is HttpOperationException { Response.StatusCode: System.Net.HttpStatusCode.Gone };
                metrics?.SourceLost(kind, gone ? "gone" : "error");
                // Blind until the stream says something again.
                _synced = false;
                var failures = ++_consecutiveFailures;
                if (gone || failures >= FailuresBeforeRelist)
                    resourceVersion = null;
                var delay = Jitter.Around(TimeSpan.FromSeconds(5), 0.4);
                // Escalate after repeated failures — a perpetual Warning hides outages.
                if (failures >= 5)
                    logger.LogError(e, "{Kind} watch failed {Failures} consecutive times; retrying in {Delay:F1}s", kind, failures, delay.TotalSeconds);
                else
                    logger.LogWarning(e, "{Kind} watch failed; retrying in {Delay:F1}s", kind, delay.TotalSeconds);
                await Task.Delay(delay, _time, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>How late an event is — now minus the latest managedFields time of the
    /// object, the moment its last write landed; null when the object carries none.</summary>
    private double? LagSeconds(JsonElement element)
    {
        if (!element.TryGetProperty("metadata", out var meta) || !meta.TryGetProperty("managedFields", out var fields)
            || fields.ValueKind != JsonValueKind.Array)
            return null;
        DateTimeOffset? latest = null;
        foreach (var field in fields.EnumerateArray())
            if (field.TryGetProperty("time", out var t) && t.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(t.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
                && (latest is null || at > latest))
                latest = at;
        return latest is { } l ? Math.Max(0, (_time.GetUtcNow() - l).TotalSeconds) : null;
    }

    /// <summary>Lists everything, hands the items to <c>onRelist</c>, and returns the list
    /// resourceVersion to start the watch from.</summary>
    private async Task<string?> RelistAsync(CancellationToken ct)
    {
        using var listed = await list(ct).ConfigureAwait(false);
        onRelist(listed.Items);
        LastActivity = _time.GetUtcNow();
        return listed.ResourceVersion;
    }

    /// <summary>
    /// Runs one watch session via the supplied delegate (<see cref="ResourceStream.WatchAsync"/>).
    /// Returns the resourceVersion to resume from on a clean close, or null to force a relist.
    ///
    /// The session is now under a client-side inactivity deadline, and that is
    /// what makes a zombie stream SELF-HEAL. The previous design relied on the readiness probe: a
    /// stale watch made the replica NotReady, and the comment said Kubernetes would restart it — but a
    /// failing readiness probe never restarts anything. It only removes the pod from Services. So a
    /// half-dead stream (proxy in the middle, HTTP/1.1 downgrade, silently dropped connection) left
    /// the operator alive, NotReady, and blind: new custom resources were never seen, and with a
    /// single replica the webhook and the aggregated API went down with it. A watch that has heard
    /// nothing — not even a bookmark — for more than twice the server-side rotation is cancelled and
    /// restarted from a fresh relist.
    /// </summary>
    private async Task<string?> WatchFromAsync(string? resourceVersion, CancellationToken ct)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var watchdog = Task.Run(async () =>
        {
            while (!session.Token.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(15), _time, session.Token).ConfigureAwait(false);
                if (_time.GetUtcNow() - LastActivity <= SilenceDeadline)
                    continue;

                logger.LogError(
                    "{Kind} watch has been silent for more than {Deadline}s (no event, no bookmark): treating it as a zombie " +
                    "stream and restarting it from a fresh relist", kind, SilenceDeadline.TotalSeconds);
                metrics?.SourceLost(kind, "silent");
                await session.CancelAsync().ConfigureAwait(false);
                return;
            }
        }, session.Token);

        try
        {
            return await watchSession(resourceVersion, () =>
                {
                    LastActivity = _time.GetUtcNow();
                    _heardInSession = true;
                    _synced = true;
                    metrics?.SourceEvent(kind, null);
                }, (type, element) =>
                {
                    metrics?.SourceEvent(kind, LagSeconds(element));
                    onEvent(type, element);
                }, session.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The watchdog fired: force a relist on the next loop turn.
            _synced = false;
            return null;
        }
        finally
        {
            if (!session.IsCancellationRequested)
                await session.CancelAsync().ConfigureAwait(false);
            try { await watchdog.ConfigureAwait(false); } catch (OperationCanceledException) { /* expected */ }
        }
    }
}
