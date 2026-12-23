using System.Runtime.CompilerServices;
using k8s.Models;
using Microsoft.Data.SqlClient;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Services.ConnectionFactory;

namespace MsSqlOperator.Tests.Fakes;

/// <summary>What the tests take for granted when they count calls, compare an order or drive a clock.</summary>
public class FakesTests
{
    // ── Journal ─────────────────────────────────────────────────

    public static TheoryData<Type> ServerFakes()
        => [.. typeof(FakeBase).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(FakeBase)))];

    [Theory]
    [MemberData(nameof(ServerFakes))]
    public void EveryCallToAServer_LeavesATrace(Type fake)
    {
        var instance = (FakeBase)Activator.CreateInstance(fake)!;
        var untraced = new List<string>();
        foreach (var declared in fake.GetInterfaces().SelectMany(i => i.GetMethods()).Where(m => m.ReturnType.IsAssignableTo(typeof(Task))))
        {
            var method = declared.IsGenericMethodDefinition ? declared.MakeGenericMethod(typeof(V1Pod)) : declared;
            instance.Journal.Clear();
            // The answer may fail on these empty arguments; the call must be recorded all the same.
            _ = method.Invoke(instance, [.. method.GetParameters().Select(p => Blank(p.ParameterType))]);
            if (instance.Journal.Calls.Count == 0)
                untraced.Add(method.Name);
        }

        Assert.Empty(untraced);
    }

    private static object? Blank(Type type)
        => type == typeof(string) ? "x"
            : type == typeof(SqlConnection) ? new SqlConnection("Server=host-0")
            : type == typeof(IReadOnlyDictionary<string, string?>) ? new Dictionary<string, string?>()
            : type.IsInterface || type.IsSubclassOf(typeof(Delegate)) ? null
            : type.IsArray ? Array.CreateInstance(type.GetElementType()!, 0)
            : RuntimeHelpers.GetUninitializedObject(type);

    [Fact]
    public async Task SharedJournal_KeepsTheOrderBetweenFakes_AndEachFakeCountsItsOwn()
    {
        var journal = new CallJournal();
        var k8s = new FakeKubernetesClient { Journal = journal };
        var sql = new FakeSqlUserManager { Journal = journal };
        await using var connection = new SqlConnection("Server=ag-0");

        await sql.LoginExistsAsync(connection, "app");
        await k8s.GetAsync<V1Pod>("ag-0", "db");
        await sql.DropLoginAsync(connection, "app");

        Assert.Equal(["SqlUserManager.LoginExistsAsync", "KubernetesClient.GetAsync", "SqlUserManager.DropLoginAsync"], journal.Names);
        Assert.Equal("SqlUserManager.LoginExistsAsync(ag-0, app)", journal.Calls[0].ToString());
        Assert.Equal(1, k8s.Count("GetAsync"));
        Assert.Equal(0, sql.Count("GetAsync"));
        Assert.Equal(["ag-0", "app"], Assert.Single(sql.ArgsFor("DropLoginAsync")));
        Assert.Equal(3, journal.RoundTrips);
    }

    [Fact]
    public async Task Failure_IsInTheTask_NotThrownByTheCall()
    {
        var factory = new FakeSqlConnectionFactory { ConnectionForHost = _ => throw new InvalidOperationException("down") };

        var open = factory.OpenAsync("ag-0", 1433, "pw", SqlProfile.Probe);

        await Assert.ThrowsAsync<InvalidOperationException>(() => open);
        Assert.Equal(1, factory.Count("OpenAsync"));
    }

    [Fact]
    public async Task Gate_HoldsConcurrentCallsUntilOpened()
    {
        var sql = new FakeSqlUserManager();
        await using var connection = new SqlConnection("Server=ag-0");
        var gate = sql.Hold("DropLoginAsync");

        var all = Task.WhenAll(Enumerable.Range(0, 3).Select(i => Task.Run(() => sql.DropLoginAsync(connection, $"l{i}"))));
        await gate.WaitForAsync(3);
        Assert.Equal(3, gate.Waiting);
        Assert.False(all.IsCompleted);
        Assert.Empty(sql.DropLoginCalls);

        gate.Open();
        await all;
        Assert.Equal(["l0", "l1", "l2"], sql.DropLoginCalls.Order());
    }

    [Fact]
    public async Task ManyConcurrentCalls_NoneIsLost()
    {
        var sql = new FakeSqlUserManager();
        await using var connection = new SqlConnection("Server=ag-0");

        await Task.WhenAll(Enumerable.Range(0, 1000).Select(i => Task.Run(() => sql.DropLoginAsync(connection, $"l{i}"))));

        Assert.Equal(1000, sql.DropLoginCalls.Count);
        Assert.Equal(1000, sql.Count("DropLoginAsync"));
    }

    // ── Round trips ─────────────────────────────────────────────

    [Theory]
    [InlineData(SqlProfile.Default)]
    [InlineData(SqlProfile.Probe)]
    [InlineData(SqlProfile.Ddl)]
    public async Task Connection_CostsWhatTheRealFactorySends(SqlProfile profile)
    {
        ISqlConnectionFactory factory = new FakeSqlConnectionFactory();

        await factory.OpenAsync("ag-0", 1433, "pw", profile);

        var fake = (FakeSqlConnectionFactory)factory;
        // The open, then one batch: the session settings and the check that the server answers.
        Assert.Equal(2, fake.Journal.RoundTrips);
        var call = Assert.Single(fake.Calls);
        Assert.Equal((profile, nameof(FakesTests)), (call.Profile, call.Caller));
    }

    [Fact]
    public async Task UnchangedStatus_IsNotWritten()
    {
        var k8s = new FakeKubernetesClient();
        var ag = new SqlAvailabilityGroup
        {
            Metadata = new V1ObjectMeta { Name = "sales", NamespaceProperty = "db", Uid = "u" },
            Status = new SqlAvailabilityGroupStatus { Phase = "Ready" },
        };

        await k8s.UpdateStatusAsync(ag);
        await k8s.UpdateStatusAsync(ag);
        Assert.Single(k8s.StatusWrites);
        Assert.Equal(1, k8s.Journal.RoundTrips);

        ag.Status.Phase = "Degraded";
        await k8s.UpdateStatusAsync(ag);
        Assert.Equal(2, k8s.StatusWrites.Count);

        // Written behind its back: the next full write goes through, equal or not.
        await k8s.PatchStatusAsync(ag, new Dictionary<string, object?>());
        await k8s.UpdateStatusAsync(ag);
        Assert.Equal(3, k8s.StatusWrites.Count);
        Assert.Equal(4, k8s.UpdateStatusCalls.Count);
    }

    [Fact]
    public async Task PodLabels_CostAReadThenAPatchWhenTheyChange()
    {
        var pods = new FakeAgPodManager();

        await pods.SetPodRoleLabelAsync("ag-0", "db", "ag", "primary");
        Assert.Equal(2, pods.Journal.RoundTrips);
        await pods.SetPodRoleLabelAsync("ag-0", "db", "ag", "primary");
        Assert.Equal(3, pods.Journal.RoundTrips);
        await pods.SetPodRoleLabelAsync("ag-0", "db", "ag", "secondary");
        Assert.Equal(5, pods.Journal.RoundTrips);
    }

    // ── Lists ───────────────────────────────────────────────────

    [Fact]
    public async Task List_UnderAnotherSelectorThanTheConfiguredOne_Fails()
    {
        var k8s = new FakeKubernetesClient();
        k8s.SetList<V1Pod>([new V1Pod()], "app=a");

        await Assert.ThrowsAsync<InvalidOperationException>(() => k8s.ListAsync<V1Pod>("db"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => k8s.ListAsync<V1Pod>("db", "app=b"));
        Assert.Single(await k8s.ListAsync<V1Pod>("db", "app=a"));
        Assert.Empty(await k8s.ListAsync<V1Service>("db", "app=a")); // nothing configured for this type
    }

    [Fact]
    public async Task List_OfANamespace_LeavesTheOthersOut()
    {
        var k8s = new FakeKubernetesClient();
        k8s.SetList<V1Pod>([Pod("a", "db"), Pod("b", "other")]);

        Assert.Equal("a", Assert.Single(await k8s.ListAsync<V1Pod>("db")).Metadata.Name);
        Assert.Equal(2, (await k8s.ListAsync<V1Pod>()).Count);
    }

    private static V1Pod Pod(string name, string ns) => new() { Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = ns } };

    // ── Clock ───────────────────────────────────────────────────

    [Fact]
    public async Task Clock_DrivesDelaysDeadlinesAndTimestamps()
    {
        var clock = new FakeTimeProvider();
        var ct = TestContext.Current.CancellationToken;
        var start = clock.GetTimestamp();
        var delay = Task.Delay(TimeSpan.FromSeconds(10), clock, ct);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20), clock);

        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.False(delay.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        await delay;
        Assert.False(deadline.IsCancellationRequested);
        clock.SetUtcNow(clock.GetUtcNow() + TimeSpan.FromSeconds(10));
        Assert.True(deadline.IsCancellationRequested);
        Assert.Equal(TimeSpan.FromSeconds(20), clock.GetElapsedTime(start));
    }

    [Fact]
    public async Task Clock_SkippingDelays_RunsAPollingLoopToItsDeadline()
    {
        var clock = new FakeTimeProvider { SkipDelays = true };
        var start = clock.GetTimestamp();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5), clock);
        var never = new TaskCompletionSource().Task.WaitAsync(TimeSpan.FromMinutes(5), clock, TestContext.Current.CancellationToken);
        Assert.False(deadline.IsCancellationRequested); // a deadline is not a delay
        Assert.False(never.IsCompleted);

        var polls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            while (true)
            {
                polls++;
                await Task.Delay(TimeSpan.FromMinutes(1), clock, deadline.Token);
            }
        });

        Assert.InRange(polls, 5, 6);
        Assert.Equal(TimeSpan.FromMinutes(5), clock.GetElapsedTime(start));
        await Assert.ThrowsAsync<TimeoutException>(() => never);
    }
}
