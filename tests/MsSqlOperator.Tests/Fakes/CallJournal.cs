using System.Collections.Concurrent;
using k8s;
using k8s.Models;

namespace MsSqlOperator.Tests.Fakes;

/// <summary>One call received by a fake.</summary>
/// <param name="Fake">The fake that received it.</param>
/// <param name="Method">The interface method.</param>
/// <param name="Args">What identifies the call; a connection is recorded as its host.</param>
/// <param name="RoundTrips">How many requests the real implementation sends to a server for it: 1
/// unless the fake knows better (0 for a write the real client skips, 2 for a read then a write).</param>
public sealed record FakeCall(object Fake, string Method, object?[] Args, int RoundTrips)
{
    /// <summary><c>SqlUserManager.LoginExistsAsync</c>: enough to compare an order.</summary>
    public string Name
    {
        get
        {
            var type = Fake.GetType().Name;
            return $"{(type.StartsWith("Fake", StringComparison.Ordinal) ? type[4..] : type)}.{Method}";
        }
    }

    public override string ToString()
        => $"{Name}({string.Join(", ", Args.Select(a => a is IKubernetesObject<V1ObjectMeta> o ? $"{o.Metadata?.NamespaceProperty}/{o.Metadata?.Name}" : a ?? "null"))})";
}

/// <summary>
/// The calls received by one or more fakes, in the order they started. Every fake has its own; give
/// the same one to several of them (<c>new FakeKubernetesClient { Journal = journal }</c>) to check an
/// order between them, or the round trips of a whole pass.
/// </summary>
public sealed class CallJournal
{
    private readonly ConcurrentQueue<FakeCall> _calls = new();

    public IReadOnlyList<FakeCall> Calls => [.. _calls];

    /// <summary>The <see cref="FakeCall.Name"/> of every call, in order.</summary>
    public IReadOnlyList<string> Names => [.. _calls.Select(c => c.Name)];

    /// <summary>Requests the recorded calls would have sent to a server.</summary>
    public int RoundTrips => _calls.Sum(c => c.RoundTrips);

    /// <summary>Forget the calls so far: what follows is the cost of the next pass alone.</summary>
    public void Clear() => _calls.Clear();

    internal void Add(FakeCall call) => _calls.Enqueue(call);
}

/// <summary>
/// Holds the calls that reach it until the test opens it. It proves that calls are in progress at the
/// same time: a serial loop never brings the second one to the gate.
/// </summary>
public sealed class CallGate
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _arrivals = new(0);
    private int _waiting;

    /// <summary>Calls held right now.</summary>
    public int Waiting => Volatile.Read(ref _waiting);

    /// <summary>Completes once <paramref name="calls"/> more calls have reached the gate; fails after a
    /// few seconds, so that a serial implementation gives a red test and not a hung one.</summary>
    public async Task WaitForAsync(int calls)
    {
        for (var i = 0; i < calls; i++)
            if (!await _arrivals.WaitAsync(Patience))
                throw new TimeoutException($"only {i} of the {calls} expected calls reached the gate");
    }

    /// <summary>Lets every held call go on, and the next ones pass.</summary>
    public void Open() => _open.TrySetResult();

    internal async Task EnterAsync(CancellationToken ct)
    {
        if (_open.Task.IsCompleted)
            return;
        Interlocked.Increment(ref _waiting);
        _arrivals.Release();
        try
        {
            await _open.Task.WaitAsync(ct);
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }
    }
}
