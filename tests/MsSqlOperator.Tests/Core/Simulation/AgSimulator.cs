using System.Runtime.InteropServices;
using MsSqlOperator.Core.Election;
using MsSqlOperator.Core.Timing;

namespace MsSqlOperator.Tests.Core.Simulation;

/// <summary>
/// The situations the level 2 protocol does not handle yet. Each has its skipped test in
/// <see cref="SimulationTests"/>; whoever closes one removes it here and there.
/// </summary>
public enum KnownGap
{
    /// <summary>A primary froze while it served: its watchdog does not run, so it has not stepped down
    /// when T_vote is over, and the quorum it reports when it comes back is an old one.</summary>
    FrozenPrimary,
    /// <summary>An election counted, on a secondary connected to the primary, the loss of an earlier one:
    /// the mark stays until the next run of its watchdog.</summary>
    StaleLoss,
    /// <summary>A secondary that has not reached the new primary was resumed: it goes back to the old
    /// one, and gives it a quorum.</summary>
    ResumedToTheOldPrimary,
}

/// <summary>
/// An availability group in virtual time — replicas, links, the commit rule (a write is
/// acknowledged once hardened on k secondaries), the watchdog job of each replica, and the operator
/// applying <see cref="ElectionCore"/>. I1, I2, I10 and I11 are checked at every step.
/// <para>
/// Nobody knows more than it would for real: a cut is seen after the session timeout, the operator
/// reads what the watchdog last recorded (at most a period old), and of a replica it cannot reach it
/// only knows whether the watchdog ran at the last read.
/// </para>
/// </summary>
public sealed class AgSimulator
{
    public sealed class Replica(int index)
    {
        public int Index { get; } = index;
        public string Name { get; } = $"r{index}";
        public string Role { get; set; } = index == 0 ? "PRIMARY" : "SECONDARY";
        public bool Offline { get; set; }
        public bool Alive { get; set; } = true;
        /// <summary>The process is stopped (SIGSTOP, a node that swaps): it keeps its state and does nothing.</summary>
        public bool Frozen { get; set; }
        public bool Running => Alive && !Frozen;
        public bool Suspended { get; set; }
        public List<int> History { get; } = [];
        /// <summary>The primary this secondary is connected to: the last one promoted that it reached.</summary>
        public string Follows { get; set; } = "r0";
        public int PromotedAt { get; set; }
        /// <summary>The epoch of the last command it accepted: a lower one is refused.</summary>
        public int Epoch { get; set; }
        /// <summary>When, in its period, the watchdog job of this replica runs.</summary>
        public int WatchdogPhase { get; set; }

        // What its watchdog last recorded.
        public int LastWatchdogRun { get; set; }
        public int? BelowQuorumSince { get; set; }
        public int? LostPrimaryAt { get; set; }
        public int SyncedAtLastRun { get; set; } = int.MaxValue;

        public bool Serves => Running && Role == "PRIMARY" && !Offline;
        public bool AcceptsWrites(AgSimulator sim) => Serves && sim.Synced(this).Count >= sim.K;
    }

    private readonly TimingBudget _budget;
    private readonly int _session;
    private readonly int _period;
    private readonly int _read;
    /// <summary>How many faults cut the way from the first replica to the second: two of them may overlap.</summary>
    private readonly int[,] _cut;
    private readonly int[] _operatorCut;
    /// <summary>The last second in which the second replica received something from the first.</summary>
    private readonly int[,] _heard;
    private readonly bool[] _watchdogAliveAtLastRead;
    private int _nextWrite = 1;
    private bool _disturbed;

    public int Now { get; private set; }
    public int K { get; }
    public List<Replica> Replicas { get; }
    public string Routed { get; private set; } = "r0";
    public List<int> Acknowledged { get; } = [];
    public List<string> Violations { get; } = [];
    public int Elections { get; private set; }
    /// <summary>The known gaps this run went through: they explain some violations.</summary>
    public HashSet<KnownGap> KnownGaps { get; } = [];

    public AgSimulator(int replicas = 3, int k = 1, TimingBudget? budget = null)
    {
        _budget = budget ?? TimingBudget.Default;
        _session = (int)_budget.SessionTimeout.TotalSeconds;
        _period = (int)_budget.WatchdogPeriod.TotalSeconds;
        _read = (int)_budget.StateRead.TotalSeconds;
        _cut = new int[replicas, replicas];
        _heard = new int[replicas, replicas];
        _operatorCut = new int[replicas];
        _watchdogAliveAtLastRead = new bool[replicas];
        K = k;
        Replicas = Enumerable.Range(0, replicas).Select(i => new Replica(i)).ToList();
    }

    public Replica this[string name] => Replicas.Single(r => r.Name == name);

    // ── Faults ────────────────────────────────────────────────────────────
    // The ones that end are counted: ending one leaves the others in place.

    /// <summary>Nothing goes from one replica to the other any more; the way back is another cut.</summary>
    public void CutOneWay(string from, string to) { _disturbed = true; _cut[this[from].Index, this[to].Index]++; }
    public void HealOneWay(string from, string to) => _cut[this[from].Index, this[to].Index]--;

    public void Isolate(string replica)
    {
        foreach (var other in Replicas.Where(r => r.Name != replica)) { CutOneWay(replica, other.Name); CutOneWay(other.Name, replica); }
    }

    public void Rejoin(string replica)
    {
        foreach (var other in Replicas.Where(r => r.Name != replica)) { HealOneWay(replica, other.Name); HealOneWay(other.Name, replica); }
    }

    public void CutFromOperator(string replica) => _operatorCut[this[replica].Index]++;
    public void ReconnectToOperator(string replica) => _operatorCut[this[replica].Index]--;
    public void Kill(string replica) { _disturbed = true; this[replica].Alive = false; }
    public void Freeze(string replica)
    {
        _disturbed = true;
        if (this[replica].Serves)
            KnownGaps.Add(KnownGap.FrozenPrimary);
        this[replica].Frozen = true;
    }
    public void Thaw(string replica) => this[replica].Frozen = false;

    // ── Links ─────────────────────────────────────────────────────────────
    private bool Flows(Replica from, Replica to) => from.Running && to.Running && _cut[from.Index, to.Index] == 0;
    private bool Linked(Replica a, Replica b) => Flows(a, b) && Flows(b, a);

    /// <summary>
    /// The connection between two replicas, as both see it. A side that hears nothing for the session
    /// timeout closes it, and the other side sees it closed: a one-way cut is a loss for both. A process
    /// that died is seen at once, its connections are reset.
    /// </summary>
    private bool Connected(Replica a, Replica b)
        => a.Alive && b.Alive && Now - _heard[a.Index, b.Index] < _session && Now - _heard[b.Index, a.Index] < _session;

    private Replica? PrimaryOf(Replica secondary)
        => this[secondary.Follows] is { Role: "PRIMARY", Offline: false } primary && primary != secondary ? primary : null;

    private bool SeesPrimary(Replica secondary) => PrimaryOf(secondary) is { } primary && Connected(primary, secondary);

    private static bool IsPrefix(List<int> shorter, List<int> longer)
        => shorter.Count <= longer.Count
           && CollectionsMarshal.AsSpan(longer)[..shorter.Count].SequenceEqual(CollectionsMarshal.AsSpan(shorter));

    private static bool SameHistory(Replica a, Replica b) => a.History.Count == b.History.Count && IsPrefix(a.History, b.History);

    private static bool Joined(Replica secondary, Replica primary)
        => secondary != primary && secondary.Role == "SECONDARY" && !secondary.Suspended && secondary.Follows == primary.Name;

    public List<Replica> Synced(Replica primary)
        => Replicas.Where(s => Joined(s, primary) && Linked(primary, s) && SameHistory(s, primary)).ToList();

    // ── One second ────────────────────────────────────────────────────────
    public void Step()
    {
        Now++;
        Listen();
        Replicate();
        Write();
        Watchdogs();
        Operator();
        Check();
    }

    public void Run(int seconds) { for (var i = 0; i < seconds; i++) Step(); }

    private void Listen()
    {
        foreach (var from in Replicas)
            foreach (var to in Replicas)
                if (from != to && Flows(from, to))
                    _heard[from.Index, to.Index] = Now;
        // A secondary connects to the last primary promoted once it reaches it, suspended or not. A
        // forced promotion leaves its data movement suspended until a resume.
        foreach (var primary in Replicas.Where(p => p.Serves))
            foreach (var s in Replicas.Where(s => s.Role == "SECONDARY" && Linked(s, primary) && this[s.Follows].PromotedAt < primary.PromotedAt))
                (s.Follows, s.Suspended) = (primary.Name, true);
    }

    private void Replicate()
    {
        foreach (var s in Replicas)
            if (PrimaryOf(s) is { } primary && Joined(s, primary) && Flows(primary, s) && IsPrefix(s.History, primary.History))
                s.History.AddRange(primary.History.Skip(s.History.Count));
    }

    private void Write()
    {
        // The client writes to the routed primary. The write is acknowledged once K secondaries have
        // hardened it and said so: one whose answer is lost holds a write nobody was promised.
        var target = this[Routed];
        if (!target.Serves)
            return;
        var hardened = Replicas.Where(s => Joined(s, target) && Flows(target, s) && SameHistory(s, target)).ToList();
        var id = _nextWrite++;
        target.History.Add(id);
        foreach (var s in hardened) s.History.Add(id);
        if (hardened.Count(s => Flows(s, target)) < K)
        {
            if (!_disturbed)
                Violations.Add($"t={Now} I11: a write was not acknowledged although every replica and link is up");
            return;
        }
        Acknowledged.Add(id);
        // I10: once a new primary acknowledges, no other primary may still serve its stale history.
        var stale = Replicas.Where(r => r != target && r.Serves).ToList();
        if (stale.Count > 0)
            Violations.Add($"t={Now} I10: {target.Name} acknowledged while {string.Join(",", stale.Select(r => r.Name))} still serves");
    }

    private void Watchdogs()
    {
        foreach (var r in Replicas.Where(r => r.Running && (Now + r.WatchdogPhase) % _period == 0))
        {
            // A long gap between two runs counts as one period for a secondary, never as T_vote.
            var gap = Now - r.LastWatchdogRun;
            if (gap > 3 * _period)
                r.LostPrimaryAt += gap - _period;
            r.LastWatchdogRun = Now;
            if (r.Role == "PRIMARY" && !r.Offline)
            {
                r.SyncedAtLastRun = Replicas.Count(s => Joined(s, r) && Connected(s, r));
                if (r.SyncedAtLastRun < K) r.BelowQuorumSince ??= Now;
                else r.BelowQuorumSince = null;
                if (r.BelowQuorumSince is { } since && Now - since >= _budget.StepDown.TotalSeconds)
                    r.Offline = true; // step-down: no quorum for T_step
            }
            r.LostPrimaryAt = r.Role == "SECONDARY" && !SeesPrimary(r) ? r.LostPrimaryAt ?? Now : null;
        }
    }

    // ── The operator ──────────────────────────────────────────────────────
    private readonly Queue<Command> _commands = new();
    private ElectionState? _recorded;
    private int _epoch = 1;
    private int _nextCommandAt;
    private int _operatorBackAt;
    private bool _leading = true;
    private (int AfterCommands, int DownFor)? _crash;
    private (Command Command, int Epoch, int At)? _inFlight;

    public bool OperatorPresent { get; set; } = true;
    public ElectionState? Election { get; private set; }

    /// <summary>How long each command takes to have its effect; the operator waits for it.</summary>
    public int CommandDelay { get; set; }

    /// <summary>During an election, the operator reads the state again as soon as its commands are done, as a
    /// supervisor woken by events does. The period of the reads otherwise delays every stage, which
    /// hides a promotion that comes too early.</summary>
    public bool ReadsAtOnce { get; set; }

    /// <summary>The next time an election has commands to run, the operator dies after the first
    /// <paramref name="afterCommands"/> of them. The next leader comes <paramref name="downFor"/>
    /// seconds later under a new epoch, with the election as it was recorded; the command that was on
    /// its way still reaches its replica, after that leader started.</summary>
    public void CrashOperatorDuringElection(int afterCommands, int downFor) => _crash = (afterCommands, downFor);

    private void Operator()
    {
        if (_inFlight is { } late && Now >= late.At)
        {
            _inFlight = null;
            Apply(late.Command, late.Epoch);
        }
        var leads = OperatorPresent && Now >= _operatorBackAt;
        if (leads && !_leading)
        {
            // A new leader: a new epoch, and of the election only what was recorded.
            _epoch++;
            Election = _recorded;
            _commands.Clear();
        }
        _leading = leads;
        if (!leads)
            return;
        if (_commands.Count == 0 && (Now % _read == 0 || (ReadsAtOnce && Election is not null)))
            Decide();
        while (_commands.Count > 0 && Now >= _nextCommandAt)
        {
            var command = _commands.Dequeue();
            if (command is not (RecordIntent or ClearIntent) && _crash is { } crash)
            {
                if (crash.AfterCommands == 0)
                {
                    (_crash, _leading, _operatorBackAt) = (null, false, Now + crash.DownFor);
                    _inFlight = (command, _epoch, Now + crash.DownFor + 1);
                    return;
                }
                _crash = crash with { AfterCommands = crash.AfterCommands - 1 };
            }
            Apply(command, _epoch);
            _nextCommandAt = Now + CommandDelay;
        }
    }

    private void Decide()
    {
        var obs = new AgObservation("ag", _epoch, K, Replicas.Select(Observe).ToList(), Routed, Routed,
            DateTimeOffset.UnixEpoch.AddSeconds(Now));
        var decision = ElectionCore.Decide(Election, obs, _budget);
        if (Election is null && decision.State is not null && Replicas.Any(r => Reaches(r) && r.LostPrimaryAt is not null && SeesPrimary(r)))
            KnownGaps.Add(KnownGap.StaleLoss);
        Election = decision.State;
        foreach (var command in decision.Commands.Where(c => c is not (Report or RaiseNeedsAttention or ConfirmRole)))
            _commands.Enqueue(command);
        _nextCommandAt = Now + CommandDelay;
    }

    private bool Reaches(Replica r) => r.Running && _operatorCut[r.Index] == 0;

    private ReplicaObservation Observe(Replica r)
    {
        if (!Reaches(r))
            return new(r.Name, false, WatchdogAlive: _watchdogAliveAtLastRead[r.Index], DeathProof: !r.Alive);
        var alive = _watchdogAliveAtLastRead[r.Index] = Now - r.LastWatchdogRun <= 3 * _period;
        return new(r.Name, true, r.Role, r.Offline || r.Role == "RESOLVING",
            SeesPrimaryConnected: r.Role == "SECONDARY" && r.LostPrimaryAt is null,
            PrimaryDisconnectedFor: r.LostPrimaryAt is { } at ? TimeSpan.FromSeconds(Now - at) : null,
            SynchronizedSecondaries: r.Role == "PRIMARY" ? r.SyncedAtLastRun : 0,
            Suspended: r.Suspended,
            HardenedLsn: new Dictionary<string, decimal> { ["db"] = r.History.Count },
            WatchdogAlive: alive);
    }

    private void Apply(Command command, int epoch)
    {
        switch (command)
        {
            case RecordIntent intent when epoch == _epoch:
                _recorded = intent.State;
                break;
            case ClearIntent when epoch == _epoch:
                _recorded = null;
                break;
            case Route route when epoch == _epoch:
                Routed = route.Replica;
                break;
            case MsSqlOperator.Core.Election.Isolate i when Accepts(this[i.Replica], epoch):
                if (!SeesPrimary(this[i.Replica]))
                    this[i.Replica].Suspended = true; // refused while the primary is seen
                break;
            case Promote p when Accepts(this[p.Replica], epoch):
                Promoted(this[p.Replica]);
                break;
            case Resume r when Accepts(this[r.Replica], epoch):
                Resumed(this[r.Replica]);
                break;
            case TakeOffline o when Accepts(this[o.Replica], epoch):
                this[o.Replica].Offline = true;
                break;
        }
    }

    /// <summary>The replica answers, and the author is not older than the last one it obeyed.</summary>
    private bool Accepts(Replica r, int epoch)
    {
        if (!Reaches(r) || epoch < r.Epoch)
            return false;
        r.Epoch = epoch;
        return true;
    }

    private void Promoted(Replica target)
    {
        if (target.Serves)
            return; // issued again before it was seen
        Elections++;
        target.PromotedAt = Now;
        target.Role = "PRIMARY";
        target.Suspended = false;
        target.Offline = false;
        target.BelowQuorumSince = null;
        target.SyncedAtLastRun = 0;
        // The old primary learns of it only when it can reach the new one; until then it
        // keeps its role — offline if its watchdog stepped it down, serving otherwise.
        foreach (var other in Replicas.Where(o => o != target && o.Role == "PRIMARY" && Linked(o, target)))
            other.Role = "RESOLVING";
    }

    private void Resumed(Replica s)
    {
        s.Suspended = false;
        if (s.Follows != Routed)
            KnownGaps.Add(KnownGap.ResumedToTheOldPrimary);
        if (PrimaryOf(s) is { } primary && !IsPrefix(s.History, primary.History))
            s.History.Clear(); // re-seeded: never more than the primary
    }

    /// <summary>I1: at most one replica accepts writes. I2: every acknowledged write is on the routed
    /// primary while it serves. I10: the routed primary never serves a history missing an acknowledged write.</summary>
    private void Check()
    {
        var writers = Replicas.Where(r => r.AcceptsWrites(this)).ToList();
        if (writers.Count > 1)
            Violations.Add($"t={Now} I1: {string.Join(",", writers.Select(w => w.Name))} accept writes");
        var routed = this[Routed];
        if (!routed.Serves)
            return;
        // Both are in the order of the writes.
        var next = 0;
        foreach (var id in routed.History)
            if (next < Acknowledged.Count && Acknowledged[next] == id)
                next++;
        if (next < Acknowledged.Count)
            Violations.Add($"t={Now} I2/I10: routed primary {routed.Name} misses acknowledged write {Acknowledged[next]}");
    }
}
