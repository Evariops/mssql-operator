using MsSqlOperator.Core.Election;

namespace MsSqlOperator.Tests.Core.Simulation;

public enum FaultKind
{
    /// <summary>Cut from the other replicas, both ways.</summary>
    Isolated,
    /// <summary>Cut from the other replicas and from the operator.</summary>
    IsolatedFromAll,
    /// <summary>What it sends to one other replica is lost; the way back works.</summary>
    CutOneWay,
    CutFromOperator,
    Killed,
    Frozen,
    OperatorAbsent,
    /// <summary>The operator dies in the middle of the commands of an election.</summary>
    OperatorCrash,
}

/// <summary>
/// One fault. It starts <c>At</c> seconds after the start of the run or, with <c>During</c>, after the
/// election reached that stage. <c>Peer</c> is the other replica of a one-way cut, or the number of
/// commands run before an operator crash.
/// </summary>
public sealed record Fault(FaultKind Kind, int At, int Duration, int Replica = 0, int Peer = 0, ElectionStage? During = null)
{
    public void Start(AgSimulator sim)
    {
        var name = $"r{Replica}";
        switch (Kind)
        {
            case FaultKind.Isolated: sim.Isolate(name); break;
            case FaultKind.IsolatedFromAll: sim.Isolate(name); sim.CutFromOperator(name); break;
            case FaultKind.CutOneWay: sim.CutOneWay(name, $"r{Peer}"); break;
            case FaultKind.CutFromOperator: sim.CutFromOperator(name); break;
            case FaultKind.Killed: sim.Kill(name); break;
            case FaultKind.Frozen: sim.Freeze(name); break;
            case FaultKind.OperatorAbsent: sim.OperatorPresent = false; break;
            case FaultKind.OperatorCrash: sim.CrashOperatorDuringElection(Peer, Duration); break;
        }
    }

    public void End(AgSimulator sim)
    {
        var name = $"r{Replica}";
        switch (Kind)
        {
            case FaultKind.Isolated: sim.Rejoin(name); break;
            case FaultKind.IsolatedFromAll: sim.Rejoin(name); sim.ReconnectToOperator(name); break;
            case FaultKind.CutOneWay: sim.HealOneWay(name, $"r{Peer}"); break;
            case FaultKind.CutFromOperator: sim.ReconnectToOperator(name); break;
            case FaultKind.Frozen: sim.Thaw(name); break;
            case FaultKind.OperatorAbsent: sim.OperatorPresent = true; break;
        }
    }
}

/// <summary>A whole run, as data: the same scenario always gives the same run, and one that fails can be
/// cut down to the faults that matter.</summary>
public sealed record Scenario(int Replicas, int K, int Length, IReadOnlyList<Fault> Faults, int CommandDelay = 0,
    IReadOnlyList<int>? WatchdogPhases = null, bool ReadsAtOnce = false)
{
    /// <summary>A first fault, then one or two others that may overlap it, or fall in the middle of the election it started.</summary>
    public static Scenario Random(int seed)
    {
        var random = new Random(seed);
        var (replicas, k) = random.Next(3) switch { 0 => (3, 1), 1 => (5, 1), _ => (5, 2) };
        var kinds = Enum.GetValues<FaultKind>();
        Fault Draw(int at, ElectionStage? during)
        {
            // Half of the faults hit the first primary: the others seldom start an election.
            var replica = random.Next(2) == 0 ? 0 : random.Next(replicas);
            var kind = kinds[random.Next(kinds.Length)];
            var peer = kind == FaultKind.OperatorCrash ? random.Next(replicas + 1) : (replica + 1 + random.Next(replicas - 1)) % replicas;
            return new(kind, at, 1 + random.Next(random.Next(2) == 0 ? 30 : 180), replica, peer, during);
        }

        var start = 20 + random.Next(20);
        List<Fault> faults = [Draw(start, null)];
        for (var others = 1 + random.Next(2); others > 0; others--)
            faults.Add(random.Next(2) == 0
                ? Draw(start + random.Next(150), null)
                : Draw(random.Next(15), (ElectionStage)random.Next((int)ElectionStage.Isolating, (int)ElectionStage.Done + 1)));
        return new(replicas, k, 480, faults, random.Next(6), [.. Enumerable.Range(0, replicas).Select(_ => random.Next(10))],
            random.Next(2) == 0);
    }

    public AgSimulator Run()
    {
        var sim = new AgSimulator(Replicas, K) { CommandDelay = CommandDelay, ReadsAtOnce = ReadsAtOnce };
        foreach (var r in sim.Replicas)
            r.WatchdogPhase = WatchdogPhases?[r.Index] ?? 0;
        var starts = Faults.Select(f => f.During is null ? f.At : (int?)null).ToArray();
        while (sim.Now < Length)
        {
            for (var i = 0; i < Faults.Count; i++)
            {
                if (starts[i] is null && sim.Election?.Stage == Faults[i].During)
                    starts[i] = sim.Now + Faults[i].At;
                if (starts[i] == sim.Now)
                    Faults[i].Start(sim);
                if (starts[i] + Faults[i].Duration == sim.Now)
                    Faults[i].End(sim);
            }
            sim.Step();
        }
        return sim;
    }

    public override string ToString()
        => $"{Replicas} replicas, k={K}, {Length} s, commands take {CommandDelay} s, state read {(ReadsAtOnce ? "at once" : "on schedule")}, watchdog phases [{string.Join(", ", WatchdogPhases ?? [])}]\n  "
           + string.Join("\n  ", Faults);
}
