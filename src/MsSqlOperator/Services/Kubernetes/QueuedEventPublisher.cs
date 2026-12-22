using k8s;
using k8s.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MsSqlOperator.Services.Kubernetes;

/// <summary>
/// Events are the lowest class of writes — under pressure they go first, so that the
/// writes that steer the cluster (control, then status) keep the API server's attention. A reconcile
/// no longer waits for its events: they are queued (bounded) and written by one worker at a bounded
/// rate (token bucket). When the queue is full a Normal event is dropped; a Warning evicts the oldest
/// Normal one, and is dropped only when nothing but Warnings is queued. Every loss is counted
/// (<c>mssqloperator_writes_dropped_total{class="Event"}</c>).
///
/// Repeats never enter the queue. A lasting condition publishes the same Warning on every pass, and
/// an incident on a fleet repeats them faster than they can be written: queued, they filled it within
/// minutes, and the event of the failover itself was the one that found no room.
/// </summary>
public sealed class QueuedEventPublisher(EventPublisher inner, Metrics.OperatorMetrics? metrics = null,
    ILogger<QueuedEventPublisher>? logger = null, int capacity = 1000, double eventsPerSecond = 20, int burst = 50)
    : BackgroundService, IEventPublisher
{
    private readonly Lock _gate = new();
    private readonly Queue<Item> _warnings = new();
    private readonly Queue<Item> _normals = new();
    private readonly Dictionary<EventPublisher.EventKey, Item> _pending = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly TokenBucket _bucket = new(eventsPerSecond, burst, TimeProvider.System);

    private sealed record Item(EventPublisher.EventKey Key, V1ObjectReference Subject)
    {
        public required string Message { get; set; }
    }

    public int Pending { get { lock (_gate) return _pending.Count; } }

    public Task PublishAsync(IKubernetesObject<V1ObjectMeta> resource, string reason, string message, string type = "Normal", CancellationToken ct = default)
    {
        var subject = EventPublisher.Reference(resource);
        var key = EventPublisher.EventKey.Of(subject, reason, type);
        if (inner.IsRecent(key, message))
            return Task.CompletedTask;

        lock (_gate)
        {
            // One place per event. Its message is the latest: written one after the other, the second
            // would replace the first anyway, or be dropped as too soon.
            if (_pending.TryGetValue(key, out var queued))
            {
                queued.Message = message;
                return Task.CompletedTask;
            }

            var item = new Item(key, subject) { Message = message };
            var warning = type == "Warning";
            if (_pending.Count >= capacity)
            {
                if (warning && _normals.TryDequeue(out var oldest))
                {
                    _pending.Remove(oldest.Key);
                    Dropped(oldest);
                }
                else
                {
                    Dropped(item);
                    return Task.CompletedTask;
                }
            }
            _pending.Add(key, item);
            (warning ? _warnings : _normals).Enqueue(item);
        }
        _signal.Release();
        return Task.CompletedTask;
    }

    private void Dropped(Item item)
    {
        metrics?.WriteDropped("Event", item.Key.Type);
        logger?.LogDebug("Event {Reason} on {Kind} {Name} dropped: the event queue is full", item.Key.Reason, item.Subject.Kind,
            item.Subject.Name);
    }

    /// <summary>Writes the next event, Warnings first; false when nothing is queued.</summary>
    private async Task<bool> WriteNextAsync(CancellationToken ct)
    {
        Item? item;
        lock (_gate)
        {
            if (!_warnings.TryDequeue(out item) && !_normals.TryDequeue(out item))
                return false;
            _pending.Remove(item.Key);
        }
        await inner.WriteAsync(item.Subject, item.Key.Reason, item.Message, item.Key.Type, ct);
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await _signal.WaitAsync(stoppingToken);
            if (Pending == 0)
                continue; // the event of this signal was evicted
            // The token first: an event taken before it would be lost if the process stops meanwhile.
            await _bucket.TakeAsync(stoppingToken);
            await WriteNextAsync(stoppingToken);
        }
    }

    /// <summary>Writes what is queued, for a clean shutdown and for tests.</summary>
    public async Task DrainAsync(CancellationToken ct)
    {
        while (await WriteNextAsync(ct)) { }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        try { await DrainAsync(cancellationToken); }
        catch (OperationCanceledException) { /* shutdown deadline */ }
    }

    public override void Dispose()
    {
        _signal.Dispose();
        base.Dispose();
    }
}

/// <summary>A token bucket — <c>rate</c> tokens a second, up to <c>burst</c>.</summary>
public sealed class TokenBucket(double rate, int burst, TimeProvider clock)
{
    private readonly Lock _gate = new();
    private double _tokens = burst;
    private DateTimeOffset _last = clock.GetUtcNow();

    public bool TryTake()
    {
        lock (_gate)
        {
            Refill();
            if (_tokens < 1) return false;
            _tokens--;
            return true;
        }
    }

    public async Task TakeAsync(CancellationToken ct)
    {
        while (!TryTake())
            await Task.Delay(TimeSpan.FromSeconds(1 / rate), clock, ct);
    }

    private void Refill()
    {
        var now = clock.GetUtcNow();
        _tokens = Math.Min(burst, _tokens + (now - _last).TotalSeconds * rate);
        _last = now;
    }
}
