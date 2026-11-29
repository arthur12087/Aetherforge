namespace Aetherforge.Domain.NavigationTrial
{
    public sealed partial class TrialEncounter
    {
        private const long HealSearchUs = 1000000;
        private long _basicReady = 800000;
        private int _healingPatient = -1;
        private long _healSearchUntil = -1;
        private int _unreachablePatients;

        public long NextSupportBasicUs => _basicReady;
        public long NextInfusionUs => _ready[Alchemist];
        public int HealingPatient => _healingPatient;
        public long HealingSearchUntilUs => _healSearchUntil;

        private int SupportFocus => _healingPatient >= 0 ? _healingPatient : Sentry;

        private long ReadyAt(int actor) => !_impactRegression && actor == Alchemist && SupportFocus == Sentry
            ? _basicReady : _ready[actor];

        private bool HasHealingPost(int patient)
        {
            var intent = _intents[Alchemist];
            if (intent.Focus != patient || intent.Status != "Reserved" ||
                Reject(Alchemist, intent.Goal!.Value, patient) != null) return false;
            var actor = _movement.Actors[Alchemist];
            return actor.State == "Moving" ||
                SpatialFailure(actor.At(), Position(patient), Range(Alchemist, patient)) == null;
        }

        private bool UpdateHealingPatient()
        {
            if (_impactRegression || _hp[Alchemist] == 0 || _actions[Alchemist].HasValue) return false;
            int previous = _healingPatient;
            bool revalidated = false;
            int preferred = TimeUs >= _ready[Alchemist] ? Patient() : -1;
            if (preferred < 0)
            {
                _healingPatient = -1;
                _healSearchUntil = -1;
                _unreachablePatients = 0;
                return previous >= 0;
            }

            if (_healSearchUntil >= 0 && TimeUs >= _healSearchUntil &&
                previous == Patient(_unreachablePatients) && !HasHealingPost(previous))
            {
                _healSearchUntil = -1;
                // Movement can open sight before the old search finds a post.
                // Reserve the already certified anchor before considering a
                // fallback, even on a deadline between planning rounds.
                if (CanHealAtAnchor(Alchemist, previous))
                {
                    RequestPost(Alchemist, previous, Position(previous).Rounded, "HealPostRevalidated", false);
                    PublishPost(Alchemist);
                    _onPost[Alchemist] = _intents[Alchemist].Status == "Reserved";
                    revalidated = true;
                }
                else
                {
                    _unreachablePatients |= 1 << previous;
                    Trace(Alchemist, $"HealPostUnavailable patient={previous}");
                }
            }

            int next = Patient(_unreachablePatients);
            if (next < 0)
            {
                // All candidates were tried. Keep searching the most wounded
                // through ordinary post recovery, without spending a basic.
                _healingPatient = preferred;
                _healSearchUntil = -1;
            }
            else
            {
                _healingPatient = next;
                bool hasPost = HasHealingPost(next);
                if (previous != next || (_healSearchUntil < 0 && !hasPost)) _healSearchUntil = TimeUs + HealSearchUs;
                else if (hasPost && TimeUs >= _healSearchUntil) _healSearchUntil = -1;
            }

            if (previous != _healingPatient)
                Trace(Alchemist, $"HealPriority patient={_healingPatient} deadline={_healSearchUntil} basic={_basicReady} heal={_ready[Alchemist]}");
            return revalidated || previous != _healingPatient;
        }
    }
}
