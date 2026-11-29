using System;
using System.Collections.Generic;
using System.Linq;

namespace Aetherforge.Domain.NavigationTrial
{
    public enum TrialActionKind { Melee, Ranged, Infusion, SentryStrike, AlchemistBasic, SentryHeavy }

    public readonly struct TrialAction
    {
        public long Id { get; }
        public TrialActionKind Kind { get; }
        public int Target { get; }
        public long StartUs { get; }
        public long ImpactUs { get; }
        public long? ReleasedUs => Kind == TrialActionKind.Ranged || Kind == TrialActionKind.AlchemistBasic ? ImpactUs : (long?)null;
        public long EndUs { get; }
        internal int Power { get; }

        internal TrialAction(long id, TrialActionKind kind, int target, long start, long windup, long end, int power)
        {
            Id = id;
            Kind = kind;
            Target = target;
            StartUs = start;
            ImpactUs = start + windup;
            EndUs = start + end;
            Power = power;
        }
    }

    public readonly struct TrialImpact
    {
        public long Generation { get; }
        public long ActionId { get; }
        public int Sequence { get; }
        public int Source { get; }
        public int Target { get; }
        public TrialActionKind Kind { get; }
        public long AtUs { get; }
        public long StartUs { get; }
        public long DueUs { get; }
        public long? ReleasedUs { get; }
        public long EndUs { get; }
        public int Before { get; }
        public int After { get; }
        public string Outcome { get; }
        public bool Cancelled { get; }
        public int Power { get; }
        public int Prevented { get; }
        public int Delta => After - Before;
        public TrialRational SourcePosition { get; }
        public TrialRational TargetPosition { get; }
        public int SourceHeading { get; }
        public int TargetHeading { get; }

        internal TrialImpact(TrialEncounter encounter, int sequence, int source, TrialAction action,
            int before, int after, string outcome, bool cancelled, int prevented)
        {
            Generation = encounter.Generation;
            ActionId = action.Id;
            Sequence = sequence;
            Source = source;
            Target = action.Target;
            Kind = action.Kind;
            AtUs = encounter.TimeUs;
            StartUs = action.StartUs;
            DueUs = action.ImpactUs;
            ReleasedUs = cancelled ? null : action.ReleasedUs;
            EndUs = action.EndUs;
            Before = before;
            After = after;
            Outcome = outcome;
            Cancelled = cancelled;
            Power = action.Power;
            Prevented = prevented;
            SourcePosition = encounter.Position(source);
            TargetPosition = encounter.Position(Target);
            SourceHeading = encounter.Heading(source);
            TargetHeading = encounter.Heading(Target);
        }

        public override string ToString() => $"{Generation}:{Sequence}:{ActionId}:{Source}:{Target}:{Kind}:" +
            $"{StartUs}:{DueUs}:{AtUs}:{EndUs}:{Before}:{After}:{Outcome}:{Cancelled}:{Power}:{Prevented}:" +
            $"{SourcePosition}:{SourceHeading}:{TargetPosition}:{TargetHeading}";
    }

    // One encounter at the end of the isolated navigation trial. The client
    // samples confirmed poses, headings and impacts on its integer clock.
    public sealed partial class TrialEncounter
    {
        public const int Sentry = 3;
        private const int Alchemist = 2;
        private readonly bool _impactRegression;
        private readonly int _sentryPower;
        private readonly int _heavyPower;
        private int[] _maximum;
        private enum ActionResult { Pending, Resolved, Cancelled }
        private int[] _hp;
        private TrialAction?[] _actions = new TrialAction?[4];
        private ActionResult[] _settled = new ActionResult[4];
        private long _actionSequence;
        private long[] _ready = { 400000, 600000, 800000, 1000000 };
        private TrialImpact?[] _received = new TrialImpact?[4];
        private List<TrialImpact> _impacts = new List<TrialImpact>();
        private List<TrialImpact> _results = new List<TrialImpact>();
        private long _terminalUs = -1;

        public long TimeUs { get; private set; }
        public long Generation { get; }
        public long ShieldAtUs { get; private set; } = -1;
        public bool Won => _hp[Sentry] == 0;
        public bool Lost => _hp[0] + _hp[1] + _hp[2] == 0;
        public bool Finished => _terminalUs >= 0 && TimeUs == _terminalUs + 1000000;
        public IReadOnlyList<TrialImpact> Impacts => _impacts.AsReadOnly();
        public IReadOnlyList<TrialImpact> Results => _results.AsReadOnly();
        public int ResultCount => _results.Count;
        public int Hp(int id) => _hp[id];
        public int MaxHp(int id) => _maximum[id];
        public TrialAction? Action(int id) => _actions[id];
        public bool ActionWasCancelled(int id) => _actions[id].HasValue && _settled[id] == ActionResult.Cancelled;
        public TrialImpact? LastReceived(int id) => _received[id];

        public TrialEncounter(TrialSimulation navigation, bool lethalSentry = false, long generation = 1)
            : this(navigation, lethalSentry, generation, false) { }

        // Rules used by the accepted 91ac391 double-impact fixture.
        public static TrialEncounter CreateImpactRegression(TrialSimulation navigation, bool lethalSentry = false, long generation = 1) =>
            new TrialEncounter(navigation, lethalSentry, generation, true);

        private TrialEncounter(TrialSimulation navigation, bool lethalSentry, long generation, bool impactRegression)
        {
            if (!navigation.Complete) throw new InvalidOperationException("The party must reach the encounter posts.");
            if (generation <= 0) throw new ArgumentOutOfRangeException(nameof(generation));
            Generation = generation;
            _impactRegression = impactRegression;
            _heavyDueUs = impactRegression ? -1 : InitialHeavyDueUs;
            var guard = navigation.Actors[0].At().Rounded;
            _movement = TrialSimulation.PostMovement(navigation);
            _sentry = new TrialPoint(guard.X + 1450000, guard.Z);
            _sentryPower = lethalSentry ? 120 : 40;
            _heavyPower = _sentryPower * 18 / 10;
            _maximum = new[] { 100, 80, 80, impactRegression ? 240 : 420 };
            _hp = (int[])_maximum.Clone();
            for (int id = 0; id < Sentry; id++)
            {
                var direction = _movement.Actors[id].Heading;
                _heading[id] = TrialYaw.Exact(TrialYaw.Bearing(new TrialRational(new TrialPoint(0, 0)), new TrialRational(direction)));
            }
            _heading[Sentry] = TrialYaw.Exact(180000);
        }

        public IReadOnlyList<TrialImpact> Advance(long elapsedUs)
        {
            int first = _results.Count;
            AdvanceTime(elapsedUs);
            return first == _results.Count ? Array.Empty<TrialImpact>()
                : _results.GetRange(first, _results.Count - first).AsReadOnly();
        }

        private void AdvanceTime(long elapsedUs)
        {
            if (elapsedUs < 0) throw new ArgumentOutOfRangeException(nameof(elapsedUs));
            if (Paused || Hold.Length > 0 || Finished || elapsedUs == 0) return;
            long horizon = checked(TimeUs + elapsedUs);
            if (_nextDecision == TimeUs || HasDueQueuedShield) ResolveBoundary();
            while (TimeUs < horizon && Hold.Length == 0 && !Finished)
            {
                long boundary = _terminalUs >= 0 ? _terminalUs + 1000000 : _nextDecision;
                for (int i = 0; i < _actions.Length; i++)
                {
                    if (_actions[i] is TrialAction active)
                    {
                        boundary = Math.Min(boundary, active.EndUs);
                        if (_settled[i] == ActionResult.Pending && active.ImpactUs > TimeUs)
                            boundary = Math.Min(boundary, active.ImpactUs);
                    }
                    else if (_terminalUs < 0 && Eligible(i))
                    {
                        long start = Math.Max(ReadyAt(i), TimeUs + TrialYaw.AlignInUs(_heading[i], _turnGoal[i], TrialYaw.MarchRate));
                        if (start > TimeUs) boundary = Math.Min(boundary, start);
                    }
                }
                if (!_impactRegression && _terminalUs < 0 && _hp[Alchemist] > 0 && !_actions[Alchemist].HasValue)
                {
                    if (_ready[Alchemist] > TimeUs) boundary = Math.Min(boundary, _ready[Alchemist]);
                    if (_healSearchUntil > TimeUs) boundary = Math.Min(boundary, _healSearchUntil);
                }
                boundary = NextShieldBoundaryUs(boundary);
                long next = Math.Min(horizon, boundary);
                long dt = next - TimeUs;
                if (_terminalUs < 0) _movement.Advance(dt);
                for (int i = 0; i < _actions.Length; i++)
                    if (_hp[i] > 0)
                        _heading[i] = TrialYaw.Turn(_heading[i], _turnGoal[i],
                            _actions[i].HasValue ? TrialYaw.PreparationRate : TrialYaw.MarchRate, dt);
                TimeUs = next;
                if (next == boundary) ResolveBoundary();
            }
        }

        private void ResolveBoundary()
        {
            ProcessQueuedShields();
            EvaluateAutoShield();
            for (int i = 0; i < _actions.Length; i++)
            {
                if (!(_actions[i] is TrialAction action)) continue;
                if (action.EndUs == TimeUs) _actions[i] = null;
                if (_settled[i] != ActionResult.Pending || action.ImpactUs != TimeUs) continue;

                int before = _hp[action.Target];
                int after = before;
                int prevented = 0;
                string? failure = SpatialFailure(Position(i), Position(action.Target), Range(i, action.Target));
                if (failure == null)
                {
                    int power;
                    if (action.Kind == TrialActionKind.Infusion || action.Kind == TrialActionKind.Melee || action.Kind == TrialActionKind.Ranged)
                        power = action.Power;
                    else if (action.Kind == TrialActionKind.AlchemistBasic)
                        power = Math.Max(1, action.Power - _defense[action.Target]);
                    else
                    {
                        int afterDefense = Math.Max(1, action.Power - _defense[action.Target]);
                        power = action.Target == 0 && ShieldActive ? afterDefense * 35 / 100 : afterDefense;
                    }
                    prevented = action.Power - power;
                    after = action.Kind == TrialActionKind.Infusion
                        ? Math.Min(_maximum[action.Target], before + power) : Math.Max(0, before - power);
                }
                _hp[action.Target] = after;
                var impact = RecordResult(i, action, before, after,
                    failure ?? (action.Kind == TrialActionKind.Infusion && before == after ? "NoMissingHealth" : "Applied"),
                    false, prevented);
                _impacts.Add(impact);
                if (before != after) _received[action.Target] = impact;
                if (after == 0)
                {
                    if (action.Target < Sentry) _movement.WithdrawActor(action.Target, true);
                    if (Won || Lost) _terminalUs = TimeUs;
                    CancelInvalidActions();
                }
            }
            if (_terminalUs >= 0) return;
            bool refreshSupportAim = UpdateHealingPatient();
            if (_nextDecision == TimeUs)
            {
                DecidePosts();
                _nextDecision += DecisionUs;
                if (Hold.Length > 0) return;
                for (int i = 0; i < _actions.Length; i++) Aim(i);
            }
            else if (refreshSupportAim) Aim(Alchemist);

            for (int i = 0; i < _actions.Length; i++)
            {
                if (_actions[i].HasValue || ReadyAt(i) > TimeUs || !Eligible(i)) continue;
                int target = _aim[i];
                if (SpatialFailure(Position(i), Position(target), Range(i, target)) != null) continue;
                int bearing = TrialYaw.Bearing(Position(i), Position(target), Heading(i));
                if (TrialYaw.AlignInUs(_heading[i], bearing, TrialYaw.MarchRate) != 0) continue;
                _turnGoal[i] = bearing;
                switch (i)
                {
                    case 0: StartProfile(i, target, TrialActionKind.Melee, ExpeditionActionProfile.Guard, 22); break;
                    case 1: StartProfile(i, target, TrialActionKind.Ranged, ExpeditionActionProfile.Gunner, 26); break;
                    case Alchemist:
                        if (target == Sentry) StartProfile(i, target, TrialActionKind.AlchemistBasic, ExpeditionActionProfile.Alchemist, 6);
                        else StartProfile(i, target, TrialActionKind.Infusion, ExpeditionActionProfile.Infusion, 42);
                        break;
                    case Sentry:
                        if (!_impactRegression && _heavyDueUs >= 0 && TimeUs >= _heavyDueUs)
                        {
                            _heavyDueUs = checked(TimeUs + HeavyIntervalUs);
                            StartProfile(i, target, TrialActionKind.SentryHeavy, ExpeditionActionProfile.ForemanHeavy, _heavyPower, _sentryCadenceUs);
                            Trace(i, $"HeavyAnnounced action={_actionSequence} target={target} impact={TimeUs + HeavyWindupUs} nextDue={_heavyDueUs}");
                        }
                        else StartProfile(i, target, TrialActionKind.SentryStrike, ExpeditionActionProfile.Sentry, _sentryPower, _sentryCadenceUs);
                        break;
                }
            }
            if (_terminalUs < 0 && Hold.Length == 0) EvaluateAutoShield();
        }

        private TrialImpact RecordResult(int actor, TrialAction action, int before, int after,
            string outcome, bool cancelled, int prevented = 0)
        {
            _settled[actor] = cancelled ? ActionResult.Cancelled : ActionResult.Resolved;
            var result = new TrialImpact(this, _results.Count + 1, actor, action, before, after, outcome, cancelled, prevented);
            _results.Add(result);
            return result;
        }

        private void CancelInvalidActions()
        {
            for (int actor = 0; actor < _actions.Length; actor++)
            {
                if (_actions[actor] is not TrialAction action) continue;
                bool sourceDead = _hp[actor] == 0;
                bool targetDead = _hp[action.Target] == 0;
                if (_settled[actor] == ActionResult.Pending && (sourceDead || targetDead || _terminalUs >= 0))
                {
                    string reason = sourceDead ? "SourceDead" : targetDead ? "TargetDead" : "EncounterEnded";
                    int hp = _hp[action.Target];
                    RecordResult(actor, action, hp, hp, reason, true);
                    if (_terminalUs >= 0) _actions[actor] = null;
                }
                if (sourceDead) _actions[actor] = null;
            }
        }

        private void StartProfile(int actor, int target, TrialActionKind kind, ExpeditionActionProfile profile, int power, long? cadence = null)
        {
            var timing = SpatialCombatRules.Timing(profile);
            Start(actor, target, kind, timing.Impact, timing.End, cadence ?? timing.Cadence, power);
        }

        private void Start(int actor, int target, TrialActionKind kind, long windup, long end, long cooldown, int power)
        {
            _actions[actor] = new TrialAction(++_actionSequence, kind, target, TimeUs, windup, end, power);
            _settled[actor] = ActionResult.Pending;
            if (kind == TrialActionKind.AlchemistBasic) _basicReady = TimeUs + cooldown;
            else _ready[actor] = TimeUs + cooldown;
            if (actor == Alchemist && kind == TrialActionKind.Infusion)
            {
                _healSearchUntil = -1;
                _unreachablePatients = 0;
            }
            Trace(actor, $"Start {kind} target={target} heading={Heading(actor)} error={TrialYaw.Error(_heading[actor], _turnGoal[actor])} at={Position(actor)} action={_actionSequence}");
            if (actor == Alchemist && !_impactRegression)
                Trace(actor, $"Cooldowns action={_actionSequence} basic={_basicReady} heal={_ready[Alchemist]}");
        }

        private bool Eligible(int actor) => _hp[actor] > 0 && _aim[actor] >= 0 && _hp[_aim[actor]] > 0 &&
            (actor == Sentry || _onPost[actor] && (actor != Alchemist ||
                (_impactRegression ? Patient() == _aim[actor] :
                    _aim[actor] == SupportFocus && _intents[actor].Focus == SupportFocus)));

        private void Aim(int actor)
        {
            if (_hp[actor] == 0) return;
            int target = actor == Sentry ? Enumerable.Range(0, Sentry).Where(i => _hp[i] > 0 &&
                SpatialFailure(Position(actor), Position(i), Range(actor, i)) == null).DefaultIfEmpty(-1).First()
                : actor == Alchemist ? (_impactRegression ? Patient() : SupportFocus) : Sentry;
            _aim[actor] = target;
            var from = Position(actor);
            int focus = _actions[actor]?.Target ?? (target < 0 ? actor == Sentry ? 0 : Sentry : target);
            var to = Position(focus);
            if (actor < Sentry && !_actions[actor].HasValue && !_movement.Actors[actor].Arrived)
            {
                var model = _movement.Actors[actor];
                if (model.Index < model.Route.Count) to = new TrialRational(model.Route[model.Reversing ? model.Index - 1 : model.Index]);
            }
            _turnGoal[actor] = TrialYaw.Bearing(from, to, Heading(actor));
        }

        private int Patient(int excluded = 0)
        {
            int target = -1;
            for (int i = 0; i < Sentry; i++)
            {
                if (_hp[i] == 0 || (excluded & (1 << i)) != 0) continue;
                if (_hp[i] * 100 <= _maximum[i] * 72 &&
                    (target < 0 || _hp[i] * _maximum[target] < _hp[target] * _maximum[i])) target = i;
            }
            return target;
        }

        // Directed witness can change the observed sentry pose at an exact
        // timestamp. Reject positions overlapping an actor or its current path.
        internal bool ObserveSentry(TrialPoint point)
        {
            if (Paused || !_movement.Grid.Map.Clear(point)) return false;
            var disk = new TrialRational(point);
            foreach (var actor in _movement.Actors.Where(a => !a.Removed))
            {
                var from = actor.At();
                if (!TrialRational.Swept(from, from, disk, disk)) return false;
                for (int i = actor.Index; i < actor.Route.Count; i++)
                {
                    var to = new TrialRational(actor.Route[i]);
                    if (!TrialRational.Swept(from, to, disk, disk)) return false;
                    from = to;
                }
            }
            _sentry = point;
            Trace(Sentry, $"Observation {point}");
            return true;
        }

        public TrialEncounter Checkpoint()
        {
            var copy = (TrialEncounter)MemberwiseClone();
            copy._maximum = (int[])_maximum.Clone();
            copy._hp = (int[])_hp.Clone();
            copy._defense = (int[])_defense.Clone();
            copy._ready = (long[])_ready.Clone();
            copy._actions = (TrialAction?[])_actions.Clone();
            copy._settled = (ActionResult[])_settled.Clone();
            copy._received = (TrialImpact?[])_received.Clone();
            copy._impacts = new List<TrialImpact>(_impacts);
            copy._results = new List<TrialImpact>(_results);
            copy._movement = _movement.Checkpoint();
            copy._intents = _intents.Select(p => p.Copy()).ToArray();
            copy._heading = (long[])_heading.Clone();
            copy._turnGoal = (int[])_turnGoal.Clone();
            copy._aim = (int[])_aim.Clone();
            copy._onPost = (bool[])_onPost.Clone();
            copy._postTrace = new List<string>(_postTrace);
            copy._shieldReceipts = new Dictionary<string, TrialShieldCommandResult>(_shieldReceipts, StringComparer.Ordinal);
            copy._queuedShields = new List<QueuedShieldCommand>(_queuedShields);
            copy._queuedShieldResults = new List<TrialShieldCommandResult>(_queuedShieldResults);
            return copy;
        }

        public static TrialEncounter Restore(TrialEncounter saved)
        {
            var copy = saved.Checkpoint();
            copy._movement = TrialSimulation.Restore(saved._movement, saved._movement.Grid);
            return copy;
        }

        public string Fingerprint => $"{Generation}:{_actionSequence}:{TimeUs}:{ShieldAtUs}:{_terminalUs}:{_sentry}:{_nextDecision}:{_searchCursor}:{Hold}:{Paused}:{PostBudget}:" +
            $"{_impactRegression}:{_basicReady}:{_healingPatient}:{_healSearchUntil}:{_unreachablePatients}:{ShieldFingerprint}:" +
            string.Join(",", _maximum) + "|" + string.Join(",", _hp) + "|" + string.Join(",", _ready) + "|" + string.Join(",", _heading) + "|" + string.Join(",", _turnGoal) +
            "|" + string.Join(",", _aim) + "|" + string.Join(",", _onPost) + "|" + string.Join("|", _intents.Select(p => p.ToString())) +
            "|" + string.Join(";", _actions.Select((a, i) => a is TrialAction t
                ? $"{t.Id}:{t.Kind}:{t.Target}:{t.StartUs}:{t.ImpactUs}:{t.EndUs}:{t.Power}:{_settled[i]}" : "")) +
            "|" + string.Join(";", _results) +
            "|" + string.Join(";", _postTrace) + "|" + _movement.Fingerprint;
    }
}
