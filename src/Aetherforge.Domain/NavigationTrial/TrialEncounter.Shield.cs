using System;
using System.Collections.Generic;
using System.Linq;

namespace Aetherforge.Domain.NavigationTrial
{
    public enum TrialShieldOrigin { None, Manual, AutoHeavy, AutoEmergency }

    public enum TrialShieldOutcome
    {
        Applied,
        Replay,
        Cooldown,
        GuardDead,
        Blocked,
        InvalidOperationId
    }

    public readonly struct TrialShieldCommandResult
    {
        public string OperationId { get; }
        public TrialShieldOutcome Outcome { get; }
        public long ActivatedAtUs { get; }
        public long ExpiresAtUs { get; }
        public long ReadyAtUs { get; }
        public long ActivationSequence { get; }
        public TrialShieldOrigin Origin { get; }
        public bool Accepted => Outcome == TrialShieldOutcome.Applied;

        internal TrialShieldCommandResult(string operationId, TrialShieldOutcome outcome,
            long activatedAtUs, long expiresAtUs, long readyAtUs, long sequence, TrialShieldOrigin origin)
        {
            OperationId = operationId;
            Outcome = outcome;
            ActivatedAtUs = activatedAtUs;
            ExpiresAtUs = expiresAtUs;
            ReadyAtUs = readyAtUs;
            ActivationSequence = sequence;
            Origin = origin;
        }

        public override string ToString() =>
            $"{OperationId}:{Outcome}:{ActivatedAtUs}:{ExpiresAtUs}:{ReadyAtUs}:{ActivationSequence}:{Origin}";
    }

    public sealed partial class TrialEncounter
    {
        public const long ShieldDurationUs = 4000000;
        public const long ShieldCooldownUs = 12000000;
        public const long ShieldReserveHorizonUs = 12600000;
        public const long AutoShieldLeadUs = 600000;
        public const long InitialHeavyDueUs = 6000000;
        public const long HeavyIntervalUs = 12000000;
        public const long HeavyWindupUs = 900000;
        public const long HeavyEndUs = 1400000;

        private readonly struct QueuedShieldCommand
        {
            internal int InputSequence { get; }
            internal long AtUs { get; }
            internal string OperationId { get; }
            internal QueuedShieldCommand(int seq, long atUs, string operationId)
            {
                InputSequence = seq;
                AtUs = atUs;
                OperationId = operationId;
            }
            public override string ToString() => $"{InputSequence}@{AtUs}:{OperationId}";
        }

        private int[] _defense = { 0, 0, 0, 4 };
        private long _sentryCadenceUs = 2400000;
        private long _heavyDueUs = InitialHeavyDueUs;
        private long _shieldSequence;
        private long _manualShieldCounter;
        private TrialShieldOrigin _shieldOrigin;
        private string _lastAutoShieldKey = "";
        private Dictionary<string, TrialShieldCommandResult> _shieldReceipts =
            new Dictionary<string, TrialShieldCommandResult>(StringComparer.Ordinal);
        private List<QueuedShieldCommand> _queuedShields = new List<QueuedShieldCommand>();
        private List<TrialShieldCommandResult> _queuedShieldResults = new List<TrialShieldCommandResult>();
        private int _queuedShieldCursor;

        public long ShieldExpiresUs => ShieldAtUs < 0 ? -1 : ShieldAtUs + ShieldDurationUs;
        public long ShieldReadyUs => ShieldAtUs < 0 ? 0 : ShieldAtUs + ShieldCooldownUs;
        public bool ShieldActive => ShieldAtUs >= 0 && TimeUs >= ShieldAtUs && TimeUs < ShieldExpiresUs;
        public long ShieldActivationSequence => _shieldSequence;
        public TrialShieldOrigin ShieldOrigin => _shieldOrigin;
        public string LastAutoShieldKey => _lastAutoShieldKey;
        public long HeavyDueUs => _heavyDueUs;
        public IReadOnlyList<TrialShieldCommandResult> QueuedShieldResults => _queuedShieldResults.AsReadOnly();

        public TrialAction? AnnouncedHeavy =>
            _actions[Sentry] is TrialAction action && _settled[Sentry] == ActionResult.Pending &&
            action.Kind == TrialActionKind.SentryHeavy && action.ImpactUs >= TimeUs
                ? action : (TrialAction?)null;

        public long EarliestHeavyImpactUs
        {
            get
            {
                if (_impactRegression || _terminalUs >= 0 || _hp[Sentry] == 0 || _hp[0] == 0) return -1;
                if (AnnouncedHeavy is TrialAction heavy && heavy.Target == 0)
                {
                    if (!ShieldCovers(heavy.ImpactUs)) return heavy.ImpactUs;
                    if (_heavyDueUs < 0) return -1;
                    long afterCovered = Math.Max(_heavyDueUs, Math.Max(heavy.EndUs, _ready[Sentry]));
                    return checked(afterCovered + HeavyWindupUs);
                }
                if (_heavyDueUs < 0) return -1;
                long earliestStart = Math.Max(_heavyDueUs, TimeUs);
                return checked(earliestStart + HeavyWindupUs);
            }
        }

        public bool ShieldReservedForHeavy
        {
            get
            {
                if (_impactRegression || _terminalUs >= 0 || _hp[0] == 0) return false;
                if (ShieldAtUs >= 0 && TimeUs < ShieldReadyUs) return false;
                long impact = EarliestHeavyImpactUs;
                return impact >= 0 && impact <= checked(TimeUs + ShieldReserveHorizonUs);
            }
        }

        public bool ShieldAtRisk
        {
            get
            {
                if (_impactRegression || _terminalUs >= 0 || _hp[0] == 0 || ShieldAtUs < 0 || TimeUs >= ShieldReadyUs)
                    return false;
                long impact = EarliestHeavyImpactUs;
                return impact >= 0 && !ShieldCovers(impact) && ShieldReadyUs > impact;
            }
        }

        public string ShieldAvailabilityReason
        {
            get
            {
                if (Paused) return "Paused";
                if (Hold.Length > 0) return Hold;
                if (_terminalUs >= 0) return "NotInCombat";
                if (_hp[0] == 0) return "ActorDead";
                if (ShieldAtUs >= 0 && TimeUs < ShieldReadyUs) return $"Cooldown({ShieldReadyUs})";
                if (ShieldReservedForHeavy) return $"ReservedForHeavy({EarliestHeavyImpactUs})";
                return "Ready";
            }
        }

        public bool ShieldCovers(long timestampUs) =>
            ShieldAtUs >= 0 && timestampUs >= ShieldAtUs && timestampUs < ShieldExpiresUs;

        public bool TryShield()
        {
            string opId = $"manual-{checked(_manualShieldCounter + 1)}";
            var result = ExecuteShield(opId);
            if (result.Accepted) _manualShieldCounter = checked(_manualShieldCounter + 1);
            return result.Accepted;
        }

        public TrialShieldCommandResult ExecuteShield(string operationId)
        {
            if (string.IsNullOrWhiteSpace(operationId))
                return new TrialShieldCommandResult(operationId ?? "", TrialShieldOutcome.InvalidOperationId,
                    ShieldAtUs, ShieldExpiresUs, ShieldReadyUs, _shieldSequence, _shieldOrigin);

            if (_shieldReceipts.TryGetValue(operationId, out var prior))
            {
                return new TrialShieldCommandResult(operationId, TrialShieldOutcome.Replay,
                    prior.ActivatedAtUs, prior.ExpiresAtUs, prior.ReadyAtUs, prior.ActivationSequence, prior.Origin);
            }

            var reject = ValidateShieldActivation();
            if (reject != TrialShieldOutcome.Applied)
                return new TrialShieldCommandResult(operationId, reject,
                    ShieldAtUs, ShieldExpiresUs, ShieldReadyUs, _shieldSequence, _shieldOrigin);

            TryActivateShieldCore(TrialShieldOrigin.Manual, operationId);
            var applied = new TrialShieldCommandResult(operationId, TrialShieldOutcome.Applied,
                ShieldAtUs, ShieldExpiresUs, ShieldReadyUs, _shieldSequence, _shieldOrigin);
            _shieldReceipts.Add(operationId, applied);
            Trace(0, $"ManualShield op={operationId} seq={_shieldSequence} expires={ShieldExpiresUs} ready={ShieldReadyUs} risk={ShieldAtRisk}");
            return applied;
        }

        public void EnqueueShield(long atUs, string operationId)
        {
            if (atUs < TimeUs) throw new ArgumentOutOfRangeException(nameof(atUs), "Shield commands cannot be backdated.");
            if (string.IsNullOrWhiteSpace(operationId)) throw new ArgumentException("OperationId is required.", nameof(operationId));
            int seq = checked(_queuedShields.Count + 1);
            var command = new QueuedShieldCommand(seq, atUs, operationId);
            int index = _queuedShields.Count;
            while (index > _queuedShieldCursor && _queuedShields[index - 1].AtUs > atUs) index--;
            _queuedShields.Insert(index, command);
        }

        internal void ConfigureHostileSchedule(long basicCadenceUs, long heavyDueUs, int maxHp)
        {
            if (basicCadenceUs <= 0) throw new ArgumentOutOfRangeException(nameof(basicCadenceUs));
            if (maxHp <= 0) throw new ArgumentOutOfRangeException(nameof(maxHp));
            _sentryCadenceUs = basicCadenceUs;
            _heavyDueUs = heavyDueUs;
            _maximum[Sentry] = maxHp;
            _hp[Sentry] = maxHp;
        }

        internal void SetDefense(int actor, int defense)
        {
            if (actor < 0 || actor >= _defense.Length || defense < 0) throw new ArgumentOutOfRangeException();
            _defense[actor] = defense;
        }

        private bool HasDueQueuedShield =>
            _queuedShieldCursor < _queuedShields.Count && _queuedShields[_queuedShieldCursor].AtUs == TimeUs;

        private long NextShieldBoundaryUs(long fallback)
        {
            long boundary = fallback;
            if (_queuedShieldCursor < _queuedShields.Count)
            {
                long queuedAt = _queuedShields[_queuedShieldCursor].AtUs;
                if (queuedAt > TimeUs) boundary = Math.Min(boundary, queuedAt);
            }
            if (ShieldAtUs >= 0)
            {
                if (ShieldExpiresUs > TimeUs) boundary = Math.Min(boundary, ShieldExpiresUs);
                if (ShieldReadyUs > TimeUs) boundary = Math.Min(boundary, ShieldReadyUs);
            }
            if (!_impactRegression && _terminalUs < 0 && _hp[0] > 0 &&
                _actions[Sentry] is TrialAction hostile && _settled[Sentry] == ActionResult.Pending &&
                hostile.Target == 0)
            {
                long lead = hostile.ImpactUs - AutoShieldLeadUs;
                if (lead > TimeUs) boundary = Math.Min(boundary, lead);
            }
            return boundary;
        }

        private void ProcessQueuedShields()
        {
            while (_queuedShieldCursor < _queuedShields.Count && _queuedShields[_queuedShieldCursor].AtUs == TimeUs)
            {
                var cmd = _queuedShields[_queuedShieldCursor++];
                _queuedShieldResults.Add(ExecuteShield(cmd.OperationId));
            }
        }

        private TrialShieldOutcome ValidateShieldActivation()
        {
            if (Paused || Hold.Length > 0 || _terminalUs >= 0) return TrialShieldOutcome.Blocked;
            if (_hp[0] == 0) return TrialShieldOutcome.GuardDead;
            if (ShieldAtUs >= 0 && TimeUs < ShieldReadyUs) return TrialShieldOutcome.Cooldown;
            return TrialShieldOutcome.Applied;
        }

        private bool TryActivateShieldCore(TrialShieldOrigin origin, string key)
        {
            if (ValidateShieldActivation() != TrialShieldOutcome.Applied) return false;
            _shieldSequence = checked(_shieldSequence + 1);
            ShieldAtUs = TimeUs;
            _shieldOrigin = origin;
            if (origin != TrialShieldOrigin.Manual) _lastAutoShieldKey = key;
            return true;
        }

        private void EvaluateAutoShield()
        {
            if (_impactRegression || ValidateShieldActivation() != TrialShieldOutcome.Applied) return;

            if (AnnouncedHeavy is TrialAction heavy && heavy.Target == 0 && TimeUs >= heavy.ImpactUs - AutoShieldLeadUs)
            {
                if (ShieldCovers(heavy.ImpactUs)) return;
                string key = $"{Generation}:{TimeUs}:heavy-{heavy.Id}";
                if (_lastAutoShieldKey == key) return;
                if (TryActivateShieldCore(TrialShieldOrigin.AutoHeavy, key))
                    Trace(0, $"AutoShield Heavy key={key} action={heavy.Id} impact={heavy.ImpactUs} expires={ShieldExpiresUs} ready={ShieldReadyUs}");
                return;
            }

            bool lowHp = _hp[0] * 100 <= _maximum[0] * 35;
            long lethalAt = PredictedLethalImpactInWindow(checked(TimeUs + AutoShieldLeadUs));
            bool lethalSoon = lethalAt >= 0;
            if (!lowHp && !lethalSoon) return;

            if (ShieldReservedForHeavy)
            {
                long scheduledHeal = ScheduledGuardHealImpactUs;
                // A strictly earlier heal gives us another boundary to reconsider.
                // For a tie, the lethal forecast already accounts for the heal.
                if (!lethalSoon || lethalAt > scheduledHeal) return;
            }

            string cause = lethalSoon ? $"lethal-{lethalAt}" : $"hp-{_hp[0]}";
            string emergencyKey = $"{Generation}:{TimeUs}:{cause}";
            if (_lastAutoShieldKey == emergencyKey) return;
            if (TryActivateShieldCore(TrialShieldOrigin.AutoEmergency, emergencyKey))
                Trace(0, $"AutoShield Emergency key={emergencyKey} expires={ShieldExpiresUs} ready={ShieldReadyUs} risk={ShieldAtRisk}");
        }

        private long ScheduledGuardHealImpactUs =>
            _actions[Alchemist] is TrialAction heal && _settled[Alchemist] == ActionResult.Pending &&
            heal.Kind == TrialActionKind.Infusion && heal.Target == 0 && heal.ImpactUs >= TimeUs
                ? heal.ImpactUs : long.MaxValue;

        private long PredictedLethalImpactInWindow(long horizonUs)
        {
            var due = new List<(int Source, TrialAction Action)>(2);
            for (int actor = 0; actor < _actions.Length; actor++)
            {
                if (_hp[actor] == 0 || !(_actions[actor] is TrialAction action) || _settled[actor] != ActionResult.Pending)
                    continue;
                if (action.Target == 0 && action.ImpactUs >= TimeUs && action.ImpactUs <= horizonUs)
                    due.Add((actor, action));
            }
            if (due.Count == 0) return -1;
            due.Sort((a, b) =>
            {
                int cmp = a.Action.ImpactUs.CompareTo(b.Action.ImpactUs);
                if (cmp != 0) return cmp;
                cmp = a.Source.CompareTo(b.Source);
                return cmp != 0 ? cmp : a.Action.Id.CompareTo(b.Action.Id);
            });

            int projectedHp = _hp[0];
            foreach (var item in due)
            {
                var action = item.Action;
                if (action.Kind == TrialActionKind.Infusion)
                {
                    projectedHp = Math.Min(_maximum[0], projectedHp + action.Power);
                    continue;
                }
                int afterDef = Math.Max(1, action.Power - _defense[0]);
                int damage = ShieldCovers(action.ImpactUs) ? afterDef * 35 / 100 : afterDef;
                projectedHp -= damage;
                if (projectedHp <= 0) return action.ImpactUs;
            }
            return -1;
        }

        private string ShieldFingerprint =>
            $"{_heavyDueUs}:{_sentryCadenceUs}:{_shieldSequence}:{_shieldOrigin}:{_lastAutoShieldKey}:{_manualShieldCounter}:{_queuedShieldCursor}:" +
            string.Join(",", _defense) + ":" +
            string.Join(",", _shieldReceipts.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Value.ToString())) + ":" +
            string.Join(",", _queuedShields) + ":" +
            string.Join(",", _queuedShieldResults);
    }
}
