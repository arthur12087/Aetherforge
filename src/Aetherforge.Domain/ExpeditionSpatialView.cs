using System.Collections.Generic;
using Aetherforge.Domain.NavigationTrial;

namespace Aetherforge.Domain;

public enum ExpeditionActionProfile
{
    Guard, Gunner, Alchemist, Infusion, Rat, Scavenger, Sentry, Drone, Watcher, Foreman, ForemanHeavy
}

public enum ExpeditionHold { None, NavigationBlocked, NavigationBudgetExceeded, NoCombatProgress, LeashLoop, DefeatFloor }

public readonly struct ExpeditionEntityId : System.IEquatable<ExpeditionEntityId>
{
    public long EncounterId { get; }
    public int SpawnSlot { get; }

    internal ExpeditionEntityId(long encounter, int slot)
    { EncounterId = encounter; SpawnSlot = slot; }

    public bool Equals(ExpeditionEntityId other) => EncounterId == other.EncounterId && SpawnSlot == other.SpawnSlot;
    public override bool Equals(object? obj) => obj is ExpeditionEntityId other && Equals(other);
    public override int GetHashCode() => unchecked(EncounterId.GetHashCode() * 397 ^ SpawnSlot);
}

public sealed class ExpeditionSpatialAction
{
    public long Id { get; }
    public int Source { get; }
    public int Target { get; }
    public ExpeditionActionProfile Profile { get; }
    public float Power { get; }
    public long StartedAtUs { get; }
    public long ImpactAtUs { get; }
    public long? ReleasedAtUs { get; }
    public long RecoveryEndUs { get; }
    public long NextEligibleUs { get; }

    internal ExpeditionSpatialAction(long id, int source, int target, ExpeditionActionProfile profile, float power, long now)
    {
        var timing = SpatialCombatRules.Timing(profile);
        Id = id; Source = source; Target = target; Profile = profile; Power = power; StartedAtUs = now;
        ImpactAtUs = checked(now + timing.Impact);
        ReleasedAtUs = timing.Ranged ? ImpactAtUs : (long?)null;
        RecoveryEndUs = checked(now + timing.End);
        NextEligibleUs = checked(now + timing.Cadence);
    }
}

public sealed class ExpeditionSpatialEvent
{
    public string RulesetId => ExpeditionSimulation.SpatialRulesetId;
    public string SessionId { get; }
    public long AttemptId { get; }
    public long EncounterId { get; }
    public long AtUs { get; }
    public string Reason { get; }
    public ExpeditionSpatialAction? Action { get; }
    public ExpeditionEntityId? SourceEntity => Action == null ? (ExpeditionEntityId?)null : new ExpeditionEntityId(EncounterId, Action.Source);
    public ExpeditionEntityId? TargetEntity => Action == null ? (ExpeditionEntityId?)null : new ExpeditionEntityId(EncounterId, Action.Target);
    public TrialRational? SourcePosition { get; }
    public TrialRational? TargetPosition { get; }
    public int? ContactEdge { get; }
    public string? ObstacleId { get; }
    public TrialRational? ContactPosition { get; }
    public float HealthBefore { get; }
    public float HealthAfter { get; }
    public float RawAmount => Action?.Power ?? 0;
    public float PreventedAmount { get; }
    public float EffectiveAmount => System.Math.Abs(HealthAfter - HealthBefore);
    public float ExcessAmount { get; }
    public bool IsLethal => HealthBefore > 0 && HealthAfter == 0;

    internal ExpeditionSpatialEvent(ExpeditionSimulation sim, long encounterId, long atUs, string reason,
        ExpeditionSpatialAction? action, TrialRational? source, TrialRational? target, int? edge,
        string? obstacle, TrialRational? contact, float before, float after, float prevented, float excess)
    {
        SessionId = sim.SessionId; AttemptId = sim.AttemptId; EncounterId = encounterId; AtUs = atUs;
        Reason = reason; Action = action; SourcePosition = source; TargetPosition = target; ContactEdge = edge;
        ObstacleId = obstacle; ContactPosition = contact; HealthBefore = before; HealthAfter = after;
        PreventedAmount = prevented; ExcessAmount = excess;
    }
}

public sealed class ExpeditionSpatialActor
{
    public int Slot { get; }
    public long EncounterId { get; }
    public ExpeditionEntityId EntityId => new ExpeditionEntityId(EncounterId, Slot);
    public TrialRational Position { get; }
    public int Heading { get; }
    public ExpeditionSpatialAction? Action { get; }
    public bool ActionSettled { get; }
    public bool ActionCancelled { get; }
    public bool Moving { get; }
    public long NextBasicUs { get; }
    public int AcceptedHostileAttacks { get; }

    internal ExpeditionSpatialActor(int slot, long encounter, TrialRational position, int heading,
        ExpeditionSpatialAction? action, bool settled, long ready, int swings, bool cancelled = false, bool moving = false)
    {
        Slot = slot; EncounterId = encounter; Position = position; Heading = heading; Action = action;
        ActionSettled = settled; NextBasicUs = ready; AcceptedHostileAttacks = swings;
        ActionCancelled = action != null && cancelled; Moving = moving;
    }
}

public sealed class ExpeditionShieldView
{
    public long ActivatedAtUs { get; }
    public long ExpiresAtUs { get; }
    public long ReadyAtUs { get; }
    public long ActivationSequence { get; }
    public TrialShieldOrigin Origin { get; }
    public long? CauseActionId { get; }
    public long EarliestHeavyImpactUs { get; }
    public bool ReservedForHeavy { get; }
    public bool AtRisk { get; }

    internal ExpeditionShieldView(long activated, long expires, long ready, long sequence,
        TrialShieldOrigin origin, long? causeActionId, long earliestHeavyImpactUs, bool reserved, bool risk)
    {
        ActivatedAtUs = activated; ExpiresAtUs = expires; ReadyAtUs = ready;
        ActivationSequence = sequence; Origin = origin; CauseActionId = causeActionId; ReservedForHeavy = reserved; AtRisk = risk;
        EarliestHeavyImpactUs = earliestHeavyImpactUs;
    }
}

public sealed class ExpeditionTerminalResult
{
    public long Id { get; }
    public long AttemptId { get; }
    public int EventCursor { get; }
    public ExpeditionPhase Phase { get; }
    public int StageIndex { get; }
    public long AtUs { get; }

    internal ExpeditionTerminalResult(long id, long attempt, int cursor, ExpeditionPhase phase, int stage, long at)
    { Id = id; AttemptId = attempt; EventCursor = cursor; Phase = phase; StageIndex = stage; AtUs = at; }
}

public sealed class ExpeditionSpatialView
{
    public string MapId => TrialMap.Identity;
    public string MapHash { get; }
    public long SimulationUs { get; }
    public double FractionalUs { get; }
    public long ContinuationUs { get; }
    public long EncounterId { get; }
    public TrialBranch Branch { get; }
    public int? MarchWaypoint { get; }
    public int StartStage { get; }
    public int? FarmStage { get; }
    public int AdvanceTarget { get; }
    public bool StopAtEnd { get; }
    public bool ResultAcknowledged { get; }
    public bool ContinuationHeld { get; }
    public ExpeditionHold Hold { get; }
    public long HealReadyAtUs { get; }
    public long HeavyDueUs { get; }
    public ExpeditionShieldView Shield { get; }
    public ExpeditionTerminalResult? TerminalResult { get; }
    public IReadOnlyList<int> ConsecutiveFailures { get; }
    public IReadOnlyList<ExpeditionSpatialActor> Actors { get; }
    public IReadOnlyList<ShieldCommand> PendingShieldCommands { get; }

    internal ExpeditionSpatialView(string hash, long simulationUs, double fractionalUs, long continuationUs,
        long encounterId, TrialBranch branch, int? marchWaypoint, int start, int? farm, int advanceTarget, bool stop,
        bool acknowledged, bool held, ExpeditionHold hold, long heal, long heavy, ExpeditionShieldView shield,
        ExpeditionTerminalResult? result, IReadOnlyList<int> failures, IReadOnlyList<ExpeditionSpatialActor> actors,
        IReadOnlyList<ShieldCommand> pendingShieldCommands)
    {
        MapHash = hash; SimulationUs = simulationUs; FractionalUs = fractionalUs; ContinuationUs = continuationUs;
        EncounterId = encounterId; Branch = branch; MarchWaypoint = marchWaypoint; StartStage = start;
        FarmStage = farm; AdvanceTarget = advanceTarget; StopAtEnd = stop; ResultAcknowledged = acknowledged;
        ContinuationHeld = held; Hold = hold; HealReadyAtUs = heal; HeavyDueUs = heavy;
        Shield = shield; TerminalResult = result; ConsecutiveFailures = failures; Actors = actors;
        PendingShieldCommands = pendingShieldCommands;
    }
}
