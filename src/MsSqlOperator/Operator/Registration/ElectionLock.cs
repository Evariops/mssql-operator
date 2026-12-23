using System.Net;
using k8s.Autorest;
using k8s.LeaderElection;
using Microsoft.Extensions.Logging;

namespace MsSqlOperator.Operator.Registration;

/// <summary>
/// The Lease of an election, for the <c>LeaderElector</c> of the client library, which has two defects.
/// <para>
/// It only expects the errors the API server answers. A refused or cut connection escaped from it: one
/// was enough to stop the leader within a second, whatever the renew deadline, and every standby with it.
/// Here every failure is an ordinary "not this time": the leader has until its renew deadline, a standby
/// tries for ever.
/// </para>
/// <para>
/// It counts the renew deadline from the end of a renewal, while the other candidates count the lease from
/// the moment the renewal was stored. An answer that takes seconds ate the margin of
/// <see cref="LeaseTiming"/>. Here the leadership ends <c>renewDeadline + retryPeriod</c> after the start
/// of the last renewal that succeeded, whatever the elector is waiting for.
/// </para>
/// </summary>
/// <param name="inner">The Lease.</param>
/// <param name="renewDeadline">The one of the elector.</param>
/// <param name="retryPeriod">The one of the elector.</param>
/// <param name="term">Cancelled when the leadership ends: the elector and what runs under the Lease follow it.</param>
/// <param name="logger">Logger for the attempts that fail.</param>
/// <param name="time">Clock of the term (injectable for tests).</param>
internal sealed class ElectionLock(ILock inner, TimeSpan renewDeadline, TimeSpan retryPeriod,
    CancellationTokenSource term, ILogger logger, TimeProvider? time = null) : ILock
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>A call that hangs must leave room for others before the renew deadline.</summary>
    private readonly TimeSpan _callTimeout = renewDeadline / 4;

    private readonly Lock _gate = new();
    private long _lastRenewal;
    private bool _leading;
    private volatile bool _failing;

    public string Identity => inner.Identity;

    public string Describe() => inner.Describe();

    /// <summary>The election is won: from now on, the leadership lasts as long as the renewals.</summary>
    public void Lead()
    {
        lock (_gate)
        {
            _leading = true;
            Extend();
        }
    }

    public async Task<LeaderElectionRecord> GetAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await CallAsync(inner.GetAsync, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not HttpOperationException && !cancellationToken.IsCancellationRequested)
        {
            Failed(e);
            // The one exception the elector takes for a failed attempt; a 404 would make it create the Lease.
            throw new HttpOperationException($"The Lease {inner.Describe()} could not be read: {e.Message}", e)
            {
                Response = new HttpResponseMessageWrapper(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), e.Message),
            };
        }
    }

    public Task<bool> CreateAsync(LeaderElectionRecord record, CancellationToken cancellationToken = default)
        => WriteAsync(ct => inner.CreateAsync(record, ct), cancellationToken);

    public Task<bool> UpdateAsync(LeaderElectionRecord record, CancellationToken cancellationToken = default)
        => WriteAsync(ct => inner.UpdateAsync(record, ct), cancellationToken);

    private async Task<bool> WriteAsync(Func<CancellationToken, Task<bool>> write, CancellationToken ct)
    {
        var start = _time.GetTimestamp();
        try
        {
            if (!await CallAsync(write, ct).ConfigureAwait(false))
                return false;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            Failed(e);
            return false;
        }

        if (_failing)
            logger.LogInformation("The Lease {Lease} can be written again", inner.Describe());
        _failing = false;
        lock (_gate)
        {
            _lastRenewal = Math.Max(_lastRenewal, start);
            if (_leading)
                Extend();
        }
        return true;
    }

    private async Task<T> CallAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(_callTimeout);
        return await call(bounded.Token).ConfigureAwait(false);
    }

    private void Extend()
    {
        var left = renewDeadline + retryPeriod - _time.GetElapsedTime(_lastRenewal);
        // No effect once cancelled: a leadership that ended does not come back.
        term.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
    }

    private void Failed(Exception e)
    {
        // Once per outage: the elector tries every few seconds.
        if (!_failing)
            logger.LogWarning(e, "The Lease {Lease} cannot be read or written; trying again", inner.Describe());
        _failing = true;
    }
}
