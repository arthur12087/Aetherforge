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

        internal TrialImpact(int sequence, int source, TrialAction action, int before, int after)
        {
            Sequence = sequence;
            Source = source;
            Target = action.Target;
            Kind = action.Kind;
            AtUs = action.ImpactUs;
            Before = before;
            After = after;
        }
    }

    // One fixed-post encounter at the end of the isolated navigation trial.
    // Its integer clock owns impacts and HP; the client only samples the result.
    public sealed class TrialEncounter
    {
        public const int Sentry = 3;
        private readonly TrialPoint[] _posts;
        private readonly bool[,] _inReach = new bool[4,4];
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
        public TrialPoint Post(int id) => _posts[id];
        public int Hp(int id) => _hp[id];
        public TrialAction? Action(int id) => _actions[id];
        public TrialImpact? LastReceived(int id) => _received[id];
        public bool ShieldActive => ShieldAtUs >= 0 && TimeUs < ShieldAtUs + 4000000;

        public TrialEncounter(TrialSimulation navigation, bool lethalSentry = false)
        {
            if (!navigation.Complete) throw new InvalidOperationException("The party must reach the encounter posts.");
            var guard = navigation.Actors[0].At().Rounded;
            _posts = navigation.Actors.Select(actor => actor.At().Rounded)
                .Append(new TrialPoint(guard.X + 1450000, guard.Z)).ToArray();
            _sentryPower = lethalSentry ? 120 : 40;
            _hp = (int[])_maximum.Clone();
            for (int source = 0; source <= Sentry; source++)
                for (int target = 0; target <= Sentry; target++)
                    _inReach[source,target] = HasReach(navigation.Grid.Map, source, target);
        }

        public bool TryShield()
        {
            if (_terminalUs >= 0 || _hp[0] == 0 || ShieldAtUs >= 0 && TimeUs < ShieldAtUs + 12000000) return false;
            ShieldAtUs = TimeUs;
            return true;
        }

        public void Advance(long elapsedUs)
        {
            if (elapsedUs < 0) throw new ArgumentOutOfRangeException(nameof(elapsedUs));
            long horizon = checked(TimeUs + elapsedUs);
            while (TimeUs < horizon)
            {
                if (_terminalUs >= 0) horizon = Math.Min(horizon, _terminalUs + 1000000);
                long next = horizon;
                for (int i = 0; i < _actions.Length; i++)
                {
                    if (_actions[i] is TrialAction active)
                    {
                        next = Math.Min(next, active.EndUs);
                        if (_terminalUs < 0 && active.ImpactUs > TimeUs) next = Math.Min(next, active.ImpactUs);
                    }
                    else if (_terminalUs < 0 && _ready[i] > TimeUs && Target(i) >= 0)
                        next = Math.Min(next, _ready[i]);
                }
                TimeUs = next;
                ResolveBoundary();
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
                if (_inReach[i, action.Target])
                {
                    int power = action.Target == 0 && action.Kind == TrialActionKind.SentryStrike && ShieldActive
                        ? action.Power * 35 / 100 : action.Power;
                    after = action.Kind == TrialActionKind.Infusion
                        ? Math.Min(_maximum[action.Target], before + power) : Math.Max(0, before - power);
                }
                _hp[action.Target] = after;
                var impact = new TrialImpact(_impacts.Count + 1, i, action, before, after);
                _impacts.Add(impact);
                if (before != after) _received[action.Target] = impact;
                if (after == 0) _actions[action.Target] = null;
                if (Won || Lost)
                {
                    _terminalUs = TimeUs;
                    for (int slot = 0; slot < _actions.Length; slot++)
                        if (_actions[slot] is TrialAction pending && pending.ImpactUs >= TimeUs && slot != i)
                            _actions[slot] = null;
                }
            }
            if (_terminalUs >= 0) return;

            for (int i = 0; i < _actions.Length; i++)
            {
                if (_actions[i].HasValue || _ready[i] > TimeUs) continue;
                int target = Target(i);
                if (target < 0) continue;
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
        }

        private int Target(int actor)
        {
            if (_hp[actor] == 0) return -1;
            if (actor < 2) return _inReach[actor, Sentry] ? Sentry : -1;
            int target = -1;
            for (int i = 0; i < Sentry; i++)
            {
                if (_hp[i] == 0 || !_inReach[actor, i]) continue;
                if (actor == Sentry) return i;
                if (_hp[i] * 100 <= _maximum[i] * 72 &&
                    (target < 0 || _hp[i] * _maximum[target] < _hp[target] * _maximum[i])) target = i;
            }
            return target;
        }

        private bool HasReach(TrialMap map, int source, int target)
        {
            long range = source == 1 ? 5000000 : source == 2 ? 6000000 : 1600000;
            var start = _posts[source];
            var end = _posts[target];
            long dx = start.X - end.X, dz = start.Z - end.Z;
            return dx * dx + dz * dz <= range * range &&
                !TrialFirstContact.FirstSightObstruction(map, new TrialRational(start), new TrialRational(end)).HasValue;
        }

        public TrialEncounter Checkpoint()
        {
            var copy = (TrialEncounter)MemberwiseClone();
            copy._hp = (int[])_hp.Clone();
            copy._ready = (long[])_ready.Clone();
            copy._actions = (TrialAction?[])_actions.Clone();
            copy._received = (TrialImpact?[])_received.Clone();
            copy._impacts = new List<TrialImpact>(_impacts);
            return copy;
        }
    }
}
