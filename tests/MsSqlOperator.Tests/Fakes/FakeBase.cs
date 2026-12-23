using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;

namespace MsSqlOperator.Tests.Fakes;

/// <summary>
/// Base of the hand-written fakes. Every method that would reach a server answers through
/// <see cref="Reply{T}"/>, which records the call in <see cref="Journal"/> before it answers: a round
/// trip added to or removed from a path shows in a test. As with a real server, a failure is in the
/// returned task and never thrown by the call itself, and a fake may be called from several tasks at
/// once: its answers are computed one at a time, so that the public lists stay plain lists.
/// </summary>
public abstract class FakeBase
{
    private readonly Lock _answering = new();
    private readonly ConcurrentDictionary<string, CallGate> _gates = new();

    /// <summary>Where the calls are recorded; share one between fakes to compare their order.</summary>
    public CallJournal Journal { get; set; } = new();

    /// <summary>How many times this fake received <paramref name="method"/>.</summary>
    public int Count(string method) => Received(method).Count();

    /// <summary>The recorded arguments of each call of <paramref name="method"/> on this fake.</summary>
    public IEnumerable<object?[]> ArgsFor(string method) => Received(method).Select(c => c.Args);

    /// <summary>Holds the next calls of <paramref name="method"/> until the returned gate opens.</summary>
    public CallGate Hold(string method) => _gates[method] = new CallGate();

    private IEnumerable<FakeCall> Received(string method)
        => Journal.Calls.Where(c => ReferenceEquals(c.Fake, this) && c.Method == method);

    protected void Rec(string method, object?[] args, int roundTrips = 1)
        => Journal.Add(new FakeCall(this, method,
            // The host now: a disposed connection no longer knows it.
            [.. args.Select(a => a is SqlConnection connection ? connection.DataSource : a)], roundTrips));

    /// <summary>Records the call, waits at its gate if there is one, then answers.</summary>
    protected async Task<T> Reply<T>(object?[] args, Func<T> answer, CancellationToken ct,
        int roundTrips = 1, [CallerMemberName] string method = "")
    {
        await ReceiveAsync(args, roundTrips, method, ct);
        lock (_answering)
            return answer();
    }

    /// <inheritdoc cref="Reply{T}"/>
    protected async Task Reply(object?[] args, Action? effect, CancellationToken ct,
        int roundTrips = 1, [CallerMemberName] string method = "")
    {
        await ReceiveAsync(args, roundTrips, method, ct);
        lock (_answering)
            effect?.Invoke();
    }

    /// <summary>The first half of <see cref="Reply{T}"/>, for an answer that is itself a task.</summary>
    protected Task ReceiveAsync(object?[] args, int roundTrips, string method, CancellationToken ct)
    {
        Rec(method, args, roundTrips);
        return _gates.TryGetValue(method, out var gate) ? gate.EnterAsync(ct) : Task.CompletedTask;
    }
}
