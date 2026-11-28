using System;
using System.Collections.Generic;
using System.Linq;

namespace Aetherforge.Domain;

public sealed partial class ExpeditionSimulation
{
    public AdvanceResult AdvanceMicroseconds(long microseconds)
    {
        if (microseconds < 0) throw new ArgumentOutOfRangeException(nameof(microseconds));
        if (_spatial == null) throw new InvalidOperationException("The integer clock belongs to the spatial ruleset.");
        EnterMutation();
        try { return AdvanceSpatial((double)microseconds / UsPerSecond, microseconds); }
        finally { ExitMutation(); }
    }

    private AdvanceResult AdvanceSpatial(double delta, long? exact)
    {
        var initial = _spatial!;
        var blocked = SpatialStopReason();
        if (blocked != AdvanceStopReason.Horizon || delta == 0)
            return new AdvanceResult(0, delta, blocked, StateRevision, Array.Empty<ExpeditionEvent>());

        double sample = exact.HasValue ? 0 : delta * UsPerSecond + initial.Carry;
        long remaining = exact ?? checked((long)Math.Floor(sample));
        double carry = exact.HasValue ? initial.Carry : sample - remaining;
        long consumed = 0;
        long horizon = checked(initial.Now + remaining);
        var events = new List<ExpeditionEvent>();
        AdvanceStopReason reason = AdvanceStopReason.Horizon;
        bool continuation = Terminal;

        do
        {
            var candidate = CloneState();
            var state = candidate._spatial!;
            int marker = _nextEventId;
            long advanced = 0;
            bool newAttempt = false;
            if (continuation)
            {
                advanced = Math.Min(remaining, ContinuationDurationUs - state.ContinuationUs);
                state.ContinuationUs += advanced;
                if (state.ContinuationUs == ContinuationDurationUs)
                {
                    candidate.BeginAttempt(state.NextStage);
                    marker = 0;
                    newAttempt = true;
                }
            }
            else if (remaining > 0)
            {
                long before = state.Now;
                candidate.ClampParty();
                candidate.AdvanceSpatialStep(horizon);
                advanced = state.Now - before;
            }

            reason = newAttempt ? AdvanceStopReason.AttemptStarted :
                !continuation && candidate.Terminal ? AdvanceStopReason.Terminal : candidate.SpatialStopReason();
            bool barrier = newAttempt || candidate.Phase != Phase || candidate.TechnicalHold ||
                candidate.Rewards.Receipts.Count != Rewards.Receipts.Count;
            state.Carry = reason == AdvanceStopReason.Horizon && remaining == advanced ? carry : 0;
            candidate.StateRevision = checked(StateRevision + 1);
            candidate.ValidateState();
            if (barrier && !AcceptCheckpoint(candidate))
            {
                reason = AdvanceStopReason.CheckpointFailed;
                break;
            }
            CopyFrom(candidate);
            events.AddRange(_events.Where(e => e.Id > marker));
            consumed += advanced;
            remaining -= advanced;
        } while (reason == AdvanceStopReason.Horizon && remaining > 0);

        double seconds = (double)consumed / UsPerSecond;
        double discarded = reason == AdvanceStopReason.Horizon ? 0 : Math.Max(0, delta - seconds);
        return new AdvanceResult(seconds, discarded, reason, StateRevision, events.AsReadOnly());
    }

    private AdvanceStopReason SpatialStopReason()
    {
        var state = _spatial!;
        if (Paused) return AdvanceStopReason.Paused;
        if (Management == ExpeditionManagement.Active) return AdvanceStopReason.Management;
        if (TechnicalHold) return AdvanceStopReason.TechnicalHold;
        if (Terminal && (!state.Acknowledged || state.ContinuationHeld || Phase == ExpeditionPhase.Retreated))
            return AdvanceStopReason.Terminal;
        return AdvanceStopReason.Horizon;
    }
}
