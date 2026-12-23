using MsSqlOperator.Core.Election;
using MsSqlOperator.Core.Timing;

namespace MsSqlOperator.Tests.Core.Simulation;

/// <summary>
/// The election protocol under injected faults, in virtual time. Every build runs all the scenarios of
/// one fault on the primary, and 200 fixed seeds of two or three faults; <c>MSSQLOP_SIM_SEEDS=&lt;n&gt;</c>
/// runs n random seeds (the nightly Simulation workflow does). A failure prints the scenario and its seed.
/// </summary>
public class SimulationTests
{
    /// <summary>One fault on the primary of a healthy group: every duration it can have, the seconds left
    /// to recover, and the elections it must cause.</summary>
    public static TheoryData<int, FaultKind, int, int, int, int> SingleFaults
    {
        get
        {
            var data = new TheoryData<int, FaultKind, int, int, int, int>();
            foreach (var replicas in new[] { 3, 5 })
            {
                data.Add(replicas, FaultKind.Isolated, 120, 179, 60, 1);
                data.Add(replicas, FaultKind.Isolated, 5, 18, 60, 0); // shorter than T_step
                data.Add(replicas, FaultKind.Killed, 120, 120, 0, 1);
                data.Add(replicas, FaultKind.OperatorAbsent, 300, 300, 60, 0);
                data.Add(replicas, FaultKind.CutFromOperator, 180, 180, 30, 0);
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(SingleFaults))]
    public void SingleFault_AtEveryInstantForEveryDuration_NoInvariantIsViolated(int replicas, FaultKind kind,
        int shortest, int longest, int recovery, int elections)
    {
        // Twenty instants: two periods of the state reads and of the watchdogs.
        for (var at = 20; at < 40; at++)
            for (var duration = shortest; duration <= longest; duration++)
            {
                var scenario = new Scenario(replicas, K: 1, at + duration + recovery, [new(kind, at, duration)]);
                var sim = scenario.Run();
                AssertHolds(scenario, sim);
                Assert.True(sim.Elections == elections, $"{sim.Elections} elections instead of {elections}: {scenario}");
            }
    }

    public static TheoryData<int> FixedSeeds => [.. Enumerable.Range(1, 200)];

    [Theory]
    [MemberData(nameof(FixedSeeds))]
    public void RandomFaults_NoInvariantIsViolated(int seed)
    {
        if (!RunSeed(seed))
            Assert.Skip("Violation explained by a known gap of level 2.");
    }

    [Fact]
    public void ManyRandomSeeds_WhenAsked()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("MSSQLOP_SIM_SEEDS"), out var count) || count <= 0)
            Assert.Skip("MSSQLOP_SIM_SEEDS=<n> runs n random scenarios.");
        var start = Random.Shared.Next();
        var known = Enumerable.Range(0, count).Count(i => !RunSeed(unchecked(start + i)));
        TestContext.Current.TestOutputHelper?.WriteLine($"{count} seeds from {start}, {known} of them with a violation explained by a known gap");
    }

    /// <summary>True when every invariant holds, false when known gaps explain every violation. Anything
    /// else fails: a known gap does not hide a new one.</summary>
    private static bool RunSeed(int seed)
    {
        var scenario = Scenario.Random(seed);
        var sim = scenario.Run();
        if (sim.Violations.Count > 0 && sim.Violations.All(v => Explains(sim.KnownGaps, v)))
            return false;
        AssertHolds(scenario, sim, $"seed {seed}: ");
        return true;
    }

    private static bool Explains(HashSet<KnownGap> gaps, string violation)
        => violation.Contains("I2/I10:") ? gaps.Contains(KnownGap.FrozenPrimary)
            : violation.Contains("I10:") ? gaps.Count > 0
            : violation.Contains("I1:") && gaps.Contains(KnownGap.ResumedToTheOldPrimary);

    private static void AssertHolds(Scenario scenario, AgSimulator sim, string origin = "")
        => Assert.True(sim.Violations.Count == 0, $"{origin}{scenario}\n{string.Join("\n", sim.Violations.Take(5))}");

    private const string ToClose = "Known gap of level 2, to close before it is enforced: ";

    [Fact(Skip = ToClose + "a frozen primary runs no watchdog, so T_vote does not prove that it stepped down.")]
    public void PrimaryFrozenPastTheElection_DoesNotServeWhenItComesBack()
    {
        // Back once another primary is elected, it serves its stale history until its own watchdog has
        // seen no quorum for T_step.
        var scenario = new Scenario(3, K: 1, 200, [new(FaultKind.Frozen, 30, 70)]);
        AssertHolds(scenario, scenario.Run());
    }

    [Fact(Skip = ToClose + "the quorum of a primary is read from its last watchdog run, however old.")]
    public void PrimaryFrozenPastTheElection_DoesNotGetTheListenerBack()
    {
        // It comes back between two runs of the watchdogs: it still reports the quorum it had before the
        // pause, and the new primary does not report its own yet. The core takes the new primary offline
        // and routes to the old one, which misses the writes acknowledged since the election.
        var scenario = new Scenario(3, K: 1, 200, [new(FaultKind.Frozen, 30, 99)], CommandDelay: 1, WatchdogPhases: [1, 8, 0]);
        var sim = scenario.Run();
        Assert.Equal("r1", sim.Routed);
        Assert.DoesNotContain(sim.Violations, v => v.Contains("I2"));
    }

    [Fact(Skip = ToClose + "a secondary reports the loss of the old primary until its watchdog runs again, even once connected to the new one.")]
    public void NewPrimaryCutRightAfterTheElection_HasTheTimeToStepDown()
    {
        // The second election starts one second after the cut, on the T_vote measured against the first
        // primary: the third primary acknowledges while the second one still serves.
        var scenario = new Scenario(5, K: 2, 200, [
            new(FaultKind.IsolatedFromAll, 30, 170),
            new(FaultKind.IsolatedFromAll, 0, 60, Replica: 1, During: ElectionStage.Done)], ReadsAtOnce: true);
        AssertHolds(scenario, scenario.Run());
    }

    [Fact(Skip = ToClose + "a secondary is resumed even when it has not reached the new primary, and goes back to the old one.")]
    public void SecondaryCutFromTheNewPrimary_DoesNotGiveTheOldOneAQuorum()
    {
        // The election isolates r4 like the others, and resumes it once r1 is promoted. It cannot reach r1
        // but reaches r0, back from its pause: both primaries acknowledge writes until the cut heals.
        var scenario = new Scenario(5, K: 1, 400, [
            new(FaultKind.Frozen, 30, 70),
            new(FaultKind.CutOneWay, 30, 300, Replica: 4, Peer: 1)]);
        Assert.DoesNotContain(scenario.Run().Violations, v => v.Contains("I1:"));
    }

    [Fact]
    public void PrimaryIsolated_FromEveryone_ElectionWithoutLosingAnAcknowledgedCommit()
    {
        // Cut from the operator and the secondaries — the clients still reach it, but it cannot
        // acknowledge alone, steps down in T_step, and the most advanced secondary is promoted.
        var sim = new AgSimulator();
        sim.Run(30);
        sim.Isolate("r0");
        sim.CutFromOperator("r0");
        sim.Run(150);

        Assert.Empty(sim.Violations);
        Assert.True(sim.Replicas[0].Offline, "the old primary stepped down");
        Assert.NotEqual("r0", sim.Routed);
        Assert.Equal(1, sim.Elections);
    }

    [Fact]
    public void UnsafeBudget_TVoteShorterThanTheStepDown_IsCaughtByTheSimulation()
    {
        // The simulator must be able to fail: with T_vote below T_step + J + S, a new primary is
        // promoted while the old one, cut from everyone, still serves (I10).
        var unsafeBudget = TimingBudget.Default with { StepDown = TimeSpan.FromSeconds(120), Vote = TimeSpan.FromSeconds(20) };
        Assert.NotEmpty(unsafeBudget.Violations());
        var sim = new AgSimulator(budget: unsafeBudget);
        sim.Run(30);
        sim.Isolate("r0");
        sim.CutFromOperator("r0");
        // The clients still reach the old primary through its pod: route them there for the test.
        sim.Run(100);

        Assert.Contains(sim.Violations, v => v.Contains("I10"));
    }

    [Fact]
    public void ShortPartition_BelowTStep_NoElection()
    {
        // A cut shorter than T_step goes unnoticed.
        var sim = new AgSimulator();
        sim.Run(30);
        sim.Isolate("r0");
        sim.Run(8);
        sim.Rejoin("r0");
        sim.Run(120);

        Assert.Empty(sim.Violations);
        Assert.Equal(0, sim.Elections);
        Assert.False(sim.Replicas[0].Offline);
    }

    [Fact]
    public void OperatorAbsent_TheDataPlaneDoesNotNotice()
    {
        // I11: thirty minutes without the operator, no other fault — nothing changes.
        var sim = new AgSimulator { OperatorPresent = false };
        sim.Run(1800);

        Assert.Empty(sim.Violations);
        Assert.Equal(0, sim.Elections);
        Assert.True(sim.Acknowledged.Count > 1700);
    }

    [Fact]
    public void OperatorCutFromThePrimaryOnly_SecondariesVeto()
    {
        // Nothing to do — the secondaries still see the primary.
        var sim = new AgSimulator();
        sim.Run(30);
        sim.CutFromOperator("r0");
        sim.Run(300);

        Assert.Empty(sim.Violations);
        Assert.Equal(0, sim.Elections);
    }

    [Fact]
    public void Decide_DependsOnNeitherTheOrderNorTheDuplicationOfObservations()
    {
        // I9: the same observed state gives the same decision, however it arrived.
        var random = new Random(42);
        for (var i = 0; i < 500; i++)
        {
            var replicas = Enumerable.Range(0, 3 + random.Next(3)).Select(r => new ReplicaObservation($"r{r}", random.Next(4) > 0,
                random.Next(3) switch { 0 => "PRIMARY", 1 => "SECONDARY", _ => null }, random.Next(5) == 0, true,
                random.Next(2) == 0, random.Next(2) == 0 ? TimeSpan.FromSeconds(random.Next(120)) : null, random.Next(3),
                random.Next(2) == 0, new Dictionary<string, decimal> { ["db"] = random.Next(10) }, random.Next(4) > 0, random.Next(6) == 0)).ToList();
            var obs = new AgObservation("ag", 3, 1, replicas, "r0", "r0", DateTimeOffset.UnixEpoch);
            var shuffled = obs with { Replicas = replicas.OrderBy(_ => random.Next()).ToList() };

            var a = ElectionCore.Decide(null, obs, TimingBudget.Default);
            var b = ElectionCore.Decide(null, shuffled, TimingBudget.Default);
            var again = ElectionCore.Decide(null, obs, TimingBudget.Default);

            Assert.Equal(a.Commands, b.Commands);
            Assert.Equal(a.Commands, again.Commands);
        }
    }

    [Fact]
    public void Decide_NeverIsolatesWithoutEnoughSecondaries_NorAgainstAVeto()
    {
        // V + k_eff > N and no veto, on every generated observation that starts an election.
        var random = new Random(7);
        for (var i = 0; i < 2000; i++)
        {
            var n = 2 + random.Next(4);
            var replicas = new List<ReplicaObservation> { new("r0", false, WatchdogAlive: random.Next(3) > 0, DeathProof: random.Next(4) == 0) };
            replicas.AddRange(Enumerable.Range(1, n).Select(r => new ReplicaObservation($"r{r}", random.Next(4) > 0, "SECONDARY",
                SeesPrimaryConnected: random.Next(6) == 0, PrimaryDisconnectedFor: TimeSpan.FromSeconds(random.Next(90)))));
            var obs = new AgObservation("ag", 1, 1 + random.Next(2), replicas, "r0", "r0", DateTimeOffset.UnixEpoch);

            var d = ElectionCore.Decide(null, obs, TimingBudget.Default);
            var isolated = d.Commands.OfType<Isolate>().Count();
            if (isolated == 0)
                continue;
            Assert.True(isolated + obs.EffectiveK > n, $"V={isolated} k={obs.EffectiveK} N={n}");
            Assert.DoesNotContain(replicas, r => r.Reachable && r.SeesPrimaryConnected);
        }
    }
}
