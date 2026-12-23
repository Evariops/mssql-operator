using k8s.LeaderElection;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Operator.Registration;

namespace MsSqlOperator.Tests.Operator;

/// <summary>A graceful stop hands the Lease over instead of letting it expire.</summary>
public class LeaseReleaseTests
{
    private sealed class FakeLock(string identity, LeaderElectionRecord? current) : ILock
    {
        public LeaderElectionRecord? Current = current;
        public List<LeaderElectionRecord> Updates { get; } = [];
        public bool FailGet { get; set; }
        public Func<Task>? OnGet { get; set; }
        public Func<Task>? OnUpdate { get; set; }
        public int Gets;
        public string Identity => identity;

        public async Task<LeaderElectionRecord> GetAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Gets);
            if (OnGet is not null)
                await OnGet();
            return FailGet ? throw new HttpRequestException("api server unreachable") : Current!;
        }

        public Task<bool> CreateAsync(LeaderElectionRecord record, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("a release never creates the Lease");

        public async Task<bool> UpdateAsync(LeaderElectionRecord record, CancellationToken cancellationToken = default)
        {
            if (OnUpdate is not null)
                await OnUpdate();
            lock (Updates) Updates.Add(record);
            Current = record;
            return true;
        }

        public int Renewals { get { lock (Updates) return Updates.Count; } }

        public string Describe() => "ns/lease";
    }

    private static LeaderElectionRecord HeldBy(string holder) => new()
    {
        HolderIdentity = holder,
        LeaseDurationSeconds = 30,
        AcquireTime = DateTime.UtcNow.AddMinutes(-5),
        RenewTime = DateTime.UtcNow,
        LeaderTransitions = 7,
    };

    [Fact]
    public async Task Release_HeldByThisReplica_EmptiesTheHolder_AndShortensTheLease()
    {
        var lease = new FakeLock("me", HeldBy("me"));

        Assert.True(await LeaseRelease.ReleaseAsync(lease, NullLogger.Instance, LeaseRelease.DefaultTimeout));

        var record = Assert.Single(lease.Updates);
        // Empty, not null: the KubernetesClient elector reads a null holder as a missing Lease and
        // tries to create it, which never succeeds — the election would stall.
        Assert.Equal("", record.HolderIdentity);
        Assert.Equal(1, record.LeaseDurationSeconds);
        Assert.Equal(7, record.LeaderTransitions);
        Assert.NotNull(record.AcquireTime);
        Assert.NotNull(record.RenewTime);
    }

    [Fact]
    public async Task Release_HeldByAnotherReplica_LeavesTheLeaseAlone()
    {
        var lease = new FakeLock("me", HeldBy("other"));

        Assert.False(await LeaseRelease.ReleaseAsync(lease, NullLogger.Instance, LeaseRelease.DefaultTimeout));
        Assert.Empty(lease.Updates);
    }

    [Fact]
    public async Task Release_ApiServerUnreachable_ReturnsFalse_WithoutThrowing()
    {
        var lease = new FakeLock("me", HeldBy("me")) { FailGet = true };

        Assert.False(await LeaseRelease.ReleaseAsync(lease, NullLogger.Instance, LeaseRelease.DefaultTimeout));
        Assert.Empty(lease.Updates);
    }

    [Fact]
    public async Task Release_EmptyHolder_IsTakenOnTheNextRetry_ByTheKubernetesClientElector()
    {
        // The standby replica's elector (KubernetesClient) only waits for an unexpired Lease with a
        // non-empty holder. Check that the released record is acquired at once, with the real elector.
        var leader = new FakeLock("me", HeldBy("me"));
        await LeaseRelease.ReleaseAsync(leader, NullLogger.Instance, LeaseRelease.DefaultTimeout);
        var lease = new FakeLock("standby", leader.Current);
        var elector = new LeaderElector(new LeaderElectionConfig(lease)
        {
            LeaseDuration = TimeSpan.FromSeconds(30),
            RenewDeadline = TimeSpan.FromSeconds(20),
            RetryPeriod = TimeSpan.FromMilliseconds(100),
        });
        var acquired = new TaskCompletionSource();
        elector.OnStartedLeading += () => acquired.TrySetResult();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var run = elector.RunUntilLeadershipLostAsync(cts.Token);
        await acquired.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }

        Assert.Equal("standby", lease.Updates[0].HolderIdentity);
    }

    // ── An API server that cannot be reached for a moment, with the real elector ──

    /// <summary>A candidate, as the hosted service runs it, on a lease short enough for a test.</summary>
    private sealed class Candidate : IDisposable
    {
        public static readonly TimeSpan RenewDeadline = TimeSpan.FromMilliseconds(800);
        private static readonly TimeSpan RetryPeriod = TimeSpan.FromMilliseconds(20);

        public readonly CancellationTokenSource Term = new();
        public readonly TaskCompletionSource Leading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly Task Run;

        public Candidate(FakeLock lease)
        {
            var electionLock = new ElectionLock(lease, RenewDeadline, RetryPeriod, Term, NullLogger.Instance);
            var elector = new LeaderElector(new LeaderElectionConfig(electionLock)
            {
                LeaseDuration = TimeSpan.FromSeconds(2),
                RenewDeadline = RenewDeadline,
                RetryPeriod = RetryPeriod,
            });
            elector.OnStartedLeading += () =>
            {
                electionLock.Lead();
                Leading.TrySetResult();
            };
            elector.OnStoppedLeading += () =>
            {
                Term.Cancel();
                Stopped.TrySetResult();
            };
            Run = elector.RunUntilLeadershipLostAsync(Term.Token);
        }

        public void Dispose() => Term.Dispose();
    }

    private static async Task EndAsync(Candidate candidate)
    {
        candidate.Term.Cancel();
        try { await candidate.Run; } catch (OperationCanceledException) { }
        candidate.Dispose();
    }

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task Standby_ApiServerUnreachable_TriesUntilItAnswers()
    {
        // One refused connection used to end the election, and the process with it.
        var lease = new FakeLock("standby", HeldBy("")) { FailGet = true };
        var standby = new Candidate(lease);

        await Eventually.True(() => lease.Gets >= 5);
        Assert.False(standby.Run.IsCompleted);
        lease.FailGet = false;

        await standby.Leading.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
        await EndAsync(standby);
    }

    [Fact]
    public async Task Leader_RefusedConnection_KeepsTheLeadership_WhenAnotherAttemptRenewsInTime()
    {
        var lease = new FakeLock("me", HeldBy(""));
        var leader = new Candidate(lease);
        await leader.Leading.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);

        lease.FailGet = true;
        var attempts = lease.Gets;
        await Eventually.True(() => lease.Gets >= attempts + 2);
        lease.FailGet = false;

        // Past the deadline of the last renewal before the failure.
        var renewals = lease.Renewals;
        await Task.Delay(Candidate.RenewDeadline * 1.5, TestContext.Current.CancellationToken);
        Assert.False(leader.Stopped.Task.IsCompleted);
        Assert.True(lease.Renewals > renewals);
        await EndAsync(leader);
    }

    [Fact]
    public async Task Leader_ApiServerUnreachable_StopsAtItsRenewDeadline_AndNeverTakesTheLeaseBack()
    {
        var lease = new FakeLock("me", HeldBy(""));
        var leader = new Candidate(lease);
        await leader.Leading.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);

        lease.FailGet = true;
        var lost = System.Diagnostics.Stopwatch.StartNew();
        await leader.Stopped.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
        Assert.True(lost.Elapsed > Candidate.RenewDeadline / 2, $"stopped after {lost.Elapsed}");
        try { await leader.Run; } catch (OperationCanceledException) { }

        // The elector leaves its last renewal loop behind when it gives up.
        lease.FailGet = false;
        await Task.Delay(50, TestContext.Current.CancellationToken);
        var renewals = lease.Renewals;
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(renewals, lease.Renewals);
        leader.Dispose();
    }

    [Fact]
    public async Task Leader_StopsBeforeAnotherCanStart_HoweverSlowTheAnswerToItsRenewalWas()
    {
        // Another replica may take the Lease 30 s after the renewal was stored, not after its answer.
        var options = new OperatorOptions();
        var time = new MsSqlOperator.Tests.Fakes.FakeTimeProvider();
        using var term = new CancellationTokenSource(Timeout.InfiniteTimeSpan, time);
        var answerDelay = TimeSpan.FromSeconds(4);
        var lease = new FakeLock("me", HeldBy("me"))
        {
            OnUpdate = () => { time.Advance(answerDelay); return Task.CompletedTask; },
        };
        var electionLock = new ElectionLock(lease, options.RenewDeadline, options.RetryPeriod, term, NullLogger.Instance, time);
        Assert.True(await electionLock.UpdateAsync(HeldBy("me"), TestContext.Current.CancellationToken));
        electionLock.Lead();
        time.Advance(TimeSpan.FromSeconds(10));

        Assert.True(await electionLock.UpdateAsync(HeldBy("me"), TestContext.Current.CancellationToken));
        var end = options.RenewDeadline + options.RetryPeriod - answerDelay;
        time.Advance(end - TimeSpan.FromMilliseconds(1));
        Assert.False(term.IsCancellationRequested);
        time.Advance(TimeSpan.FromMilliseconds(1));

        Assert.True(term.IsCancellationRequested);
        Assert.True(answerDelay + end + OperatorOptions.LostLeadershipExitDeadline < options.LeaseDuration);
    }

    [Fact]
    public async Task AMissingLease_IsStillReportedAsMissing()
    {
        // The elector creates the Lease on a 404: that answer goes through as it is.
        var notFound = new k8s.Autorest.HttpOperationException
        {
            Response = new k8s.Autorest.HttpResponseMessageWrapper(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound), ""),
        };
        using var term = new CancellationTokenSource();
        var electionLock = new ElectionLock(new FakeLock("me", null) { OnGet = () => throw notFound }, TimeSpan.FromSeconds(20),
            TimeSpan.FromSeconds(2), term, NullLogger.Instance);

        Assert.Same(notFound, await Assert.ThrowsAsync<k8s.Autorest.HttpOperationException>(
            () => electionLock.GetAsync(TestContext.Current.CancellationToken)));
    }
}
