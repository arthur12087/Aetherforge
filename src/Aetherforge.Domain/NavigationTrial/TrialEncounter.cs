using System;
using System.Collections.Generic;
using System.Linq;

namespace Aetherforge.Domain.NavigationTrial
{
    public enum TrialActionKind { Melee, Ranged, Infusion, SentryStrike }

    public readonly struct TrialAction
    {
        public TrialActionKind Kind { get; }
        public int Target { get; }
        public long StartUs { get; }
        public long ImpactUs { get; }
        public long EndUs { get; }
        internal int Power { get; }

        internal TrialAction(TrialActionKind kind, int target, long start, long windup, long end, int power)
        {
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
        public int Sequence { get; }
        public int Source { get; }
        public int Target { get; }
        public TrialActionKind Kind { get; }
        public long AtUs { get; }
        public int Before { get; }
        public int After { get; }
        public string Outcome { get; }

        internal TrialImpact(int sequence, int source, TrialAction action, int before, int after, string outcome)
        {
            Sequence = sequence;
            Source = source;
            Target = action.Target;
            Kind = action.Kind;
            AtUs = action.ImpactUs;
            Before = before;
            After = after;
            Outcome = outcome;
        }
    }

    // One encounter at the end of the isolated navigation trial. The client
    // samples confirmed poses, headings and impacts on its integer clock.
    public sealed partial class TrialEncounter
    {
        public const int Sentry = 3;
        private readonly int _sentryPower;
        private readonly int[] _maximum = { 100, 80, 80, 240 };
        private int[] _hp;
        private TrialAction?[] _actions = new TrialAction?[4];
        private long[] _ready = { 400000, 600000, 800000, 1000000 };
        private TrialImpact?[] _received = new TrialImpact?[4];
        private List<TrialImpact> _impacts = new List<TrialImpact>();
        private long _terminalUs = -1;

        public long TimeUs { get; private set; }
        public long ShieldAtUs { get; private set; } = -1;
        public bool Won => _hp[Sentry] == 0;
        public bool Lost => _hp[0] + _hp[1] + _hp[2] == 0;
        public bool Finished => _terminalUs >= 0 && TimeUs == _terminalUs + 1000000;
        public IReadOnlyList<TrialImpact> Impacts => _impacts.AsReadOnly();
        public TrialImpact? LastImpact => _impacts.Count > 0 ? _impacts[_impacts.Count - 1] : (TrialImpact?)null;
        public int Hp(int id) => _hp[id];
        public TrialAction? Action(int id) => _actions[id];
        public TrialImpact? LastReceived(int id) => _received[id];
        public bool ShieldActive => ShieldAtUs >= 0 && TimeUs < ShieldAtUs + 4000000;

        public TrialEncounter(TrialSimulation navigation, bool lethalSentry = false)
        {
            if (!navigation.Complete) throw new InvalidOperationException("The party must reach the encounter posts.");
            var guard = navigation.Actors[0].At().Rounded;
            _movement = TrialSimulation.PostMovement(navigation);
            _sentry = new TrialPoint(guard.X + 1450000, guard.Z);
            _sentryPower = lethalSentry ? 120 : 40;
            _hp = (int[])_maximum.Clone();
            for (int id = 0; id < Sentry; id++)
            {
                var direction = _movement.Actors[id].Heading;
                _heading[id] = TrialYaw.Exact(TrialYaw.Bearing(new TrialRational(new TrialPoint(0, 0)), new TrialRational(direction)));
            }
            _heading[Sentry] = TrialYaw.Exact(180000);
        }

        public bool TryShield()
        {
            if (Paused || Hold.Length > 0 || _terminalUs >= 0 || _hp[0] == 0 || ShieldAtUs >= 0 && TimeUs < ShieldAtUs + 12000000) return false;
            ShieldAtUs = TimeUs;
            return true;
        }

        public void Advance(long elapsedUs)
        {
            if (elapsedUs < 0) throw new ArgumentOutOfRangeException(nameof(elapsedUs));
            if (Paused || Hold.Length > 0 || Finished || elapsedUs == 0) return;
            long horizon = checked(TimeUs + elapsedUs);
            if (_nextDecision == TimeUs) ResolveBoundary();
            while (TimeUs < horizon && Hold.Length == 0 && !Finished)
            {
                long boundary = _terminalUs >= 0 ? _terminalUs + 1000000 : _nextDecision;
                for (int i = 0; i < _actions.Length; i++)
                {
                    if (_actions[i] is TrialAction active)
                    {
                        boundary = Math.Min(boundary, active.EndUs);
                        if (_terminalUs < 0 && active.ImpactUs > TimeUs) boundary = Math.Min(boundary, active.ImpactUs);
                    }
                    else if (_terminalUs < 0 && Eligible(i))
                    {
                        long start = Math.Max(_ready[i], TimeUs + TrialYaw.AlignInUs(_heading[i], _turnGoal[i], TrialYaw.MarchRate));
                        if (start > TimeUs) boundary = Math.Min(boundary, start);
                    }
                }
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
            for (int i = 0; i < _actions.Length; i++)
            {
                if (!(_actions[i] is TrialAction action)) continue;
                if (action.EndUs == TimeUs) _actions[i] = null;
                if (_terminalUs >= 0 || action.ImpactUs != TimeUs || _hp[i] == 0 || _hp[action.Target] == 0) continue;

                int before = _hp[action.Target];
                int after = before;
                string? failure = SpatialFailure(Position(i), Position(action.Target), Range(i));
                if (failure == null)
                {
                    int power = action.Target == 0 && action.Kind == TrialActionKind.SentryStrike && ShieldActive
                        ? action.Power * 35 / 100 : action.Power;
                    after = action.Kind == TrialActionKind.Infusion
                        ? Math.Min(_maximum[action.Target], before + power) : Math.Max(0, before - power);
                }
                _hp[action.Target] = after;
                var impact = new TrialImpact(_impacts.Count + 1, i, action, before, after, failure ?? "Applied");
                _impacts.Add(impact);
                if (before != after) _received[action.Target] = impact;
                if (after == 0)
                {
                    _actions[action.Target] = null;
                    if (action.Target < Sentry) _movement.WithdrawActor(action.Target, true);
                }
                if (Won || Lost)
                {
                    _terminalUs = TimeUs;
                    for (int slot = 0; slot < _actions.Length; slot++)
                        if (_actions[slot] is TrialAction pending && pending.ImpactUs >= TimeUs && slot != i)
                            _actions[slot] = null;
                }
            }
            if (_terminalUs >= 0) return;
            if (_nextDecision == TimeUs)
            {
                DecidePosts();
                _nextDecision += DecisionUs;
                if (Hold.Length > 0) return;
                for (int i = 0; i < _actions.Length; i++) Aim(i);
            }

            for (int i = 0; i < _actions.Length; i++)
            {
                if (_actions[i].HasValue || _ready[i] > TimeUs || !Eligible(i)) continue;
                int target = _aim[i];
                if (SpatialFailure(Position(i), Position(target), Range(i)) != null) continue;
                int bearing = TrialYaw.Bearing(Position(i), Position(target), Heading(i));
                if (TrialYaw.AlignInUs(_heading[i], bearing, TrialYaw.MarchRate) != 0) continue;
                _turnGoal[i] = bearing;
                switch (i)
                {
                    case 0: Start(i, target, TrialActionKind.Melee, 240000, 540000, 1600000, 22); break;
                    case 1: Start(i, target, TrialActionKind.Ranged, 120000, 340000, 1250000, 26); break;
                    case 2: Start(i, target, TrialActionKind.Infusion, 360000, 600000, 4000000, 42); break;
                    case Sentry: Start(i, target, TrialActionKind.SentryStrike, 400000, 750000, 2400000, _sentryPower); break;
                }
            }
        }

        private void Start(int actor, int target, TrialActionKind kind, long windup, long end, long cooldown, int power)
        {
            _actions[actor] = new TrialAction(kind, target, TimeUs, windup, end, power);
            _ready[actor] = TimeUs + cooldown;
            Trace(actor, $"Start {kind} target={target} heading={Heading(actor)} error={TrialYaw.Error(_heading[actor], _turnGoal[actor])} at={Position(actor)}");
        }

        private bool Eligible(int actor) => _hp[actor] > 0 && _aim[actor] >= 0 && _hp[_aim[actor]] > 0 &&
            (actor == Sentry || _onPost[actor] && (actor != 2 || Patient() == _aim[actor]));

        private void Aim(int actor)
        {
            if (_hp[actor] == 0) return;
            int target = actor == Sentry ? Enumerable.Range(0, Sentry).Where(i => _hp[i] > 0 &&
                SpatialFailure(Position(actor), Position(i), Range(actor)) == null).DefaultIfEmpty(-1).First()
                : actor == 2 ? Patient() : Sentry;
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

        private int Patient()
        {
            int target = -1;
            for (int i = 0; i < Sentry; i++)
            {
                if (_hp[i] == 0) continue;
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
            copy._hp = (int[])_hp.Clone();
            copy._ready = (long[])_ready.Clone();
            copy._actions = (TrialAction?[])_actions.Clone();
            copy._received = (TrialImpact?[])_received.Clone();
            copy._impacts = new List<TrialImpact>(_impacts);
            copy._movement = _movement.Checkpoint();
            copy._intents = _intents.Select(p => p.Copy()).ToArray();
            copy._heading = (long[])_heading.Clone();
            copy._turnGoal = (int[])_turnGoal.Clone();
            copy._aim = (int[])_aim.Clone();
            copy._onPost = (bool[])_onPost.Clone();
            copy._postTrace = new List<string>(_postTrace);
            return copy;
        }

        public static TrialEncounter Restore(TrialEncounter saved)
        {
            var copy = saved.Checkpoint();
            copy._movement = TrialSimulation.Restore(saved._movement, saved._movement.Grid);
            return copy;
        }

        public string Fingerprint => $"{TimeUs}:{ShieldAtUs}:{_terminalUs}:{_sentry}:{_nextDecision}:{_searchCursor}:{Hold}:{Paused}:{PostBudget}:" +
            string.Join(",", _hp) + "|" + string.Join(",", _ready) + "|" + string.Join(",", _heading) + "|" + string.Join(",", _turnGoal) +
            "|" + string.Join(",", _aim) + "|" + string.Join(",", _onPost) + "|" + string.Join("|", _intents.Select(p => p.ToString())) +
            "|" + string.Join(";", _actions.Select(a => a is TrialAction t ? $"{t.Kind}:{t.Target}:{t.StartUs}:{t.ImpactUs}:{t.EndUs}:{t.Power}" : "")) +
            "|" + string.Join(";", _impacts.Select(i => $"{i.Sequence}:{i.Source}:{i.Target}:{i.AtUs}:{i.Kind}:{i.Before}:{i.After}:{i.Outcome}")) +
            "|" + string.Join(";", _postTrace) + "|" + _movement.Fingerprint;
    }
}
