using System;
using System.Collections.Generic;
using System.Linq;
using Aetherforge.Domain.NavigationTrial;

namespace Aetherforge.Domain;

public sealed partial class ExpeditionSimulation
{
    public const string LegacyRulesetId = "v19-equipment-1";
    public const string SpatialRulesetId = "fornalha-c1/c2.1";
    public ExpeditionRuleset Ruleset { get; private set; }
    public string RulesetId => Ruleset == ExpeditionRuleset.SpatialC2 ? SpatialRulesetId : LegacyRulesetId;

    private const long UsPerSecond = 1000000;
    private const long ContinuationDurationUs = 4000000;
    private static readonly TrialPoint[][] SpatialSpawns =
    {
        new[] { TrialPoint.M(14,19), TrialPoint.M(16,20) },
        new[] { TrialPoint.M(20,6), TrialPoint.M(21,9) },
        new[] { TrialPoint.M(37,14), TrialPoint.M(38,17) },
        new[] { TrialPoint.M(45,12), TrialPoint.M(46,16) },
        new[] { TrialPoint.M(56,14), TrialPoint.M(57,18) }
    };
    private static readonly int[] HostileAreas = { 1, 1, 4, 5, 6 };

    private SpatialState? _spatial;

    private sealed class SpatialState
    {
        internal readonly TrialGrid Grid = new TrialGrid(new TrialMap());
        internal long Now, ContinuationUs, EncounterId, ResultSequence, HealReady, ShieldSequence, LootUntil;
        internal long ShieldAt = -1;
        internal (long Encounter, long At, TrialShieldOrigin Origin, long? CauseAction)? LastAutoShield;
        // Replace the array on mutation so detached checkpoints can share immutable commands.
        internal ShieldCommand[] PendingShields = Array.Empty<ShieldCommand>();
        internal double Carry;
        internal TrialShieldOrigin ShieldOrigin;
        internal TrialBranch Branch;
        internal TrialSimulation? March;
        internal SpatialCombat? Combat;
        internal bool ReturnToRally;
        internal ExpeditionHold Hold;
        internal int StartStage, NextStage;
        internal int? FarmStage;
        internal int AdvanceTarget;
        internal int LeashResets;
        internal int[] Failures = new int[5];
        internal bool StopAtEnd, Acknowledged, ContinuationHeld;
        internal ExpeditionTerminalResult? Result;

        internal long ShieldReady => ShieldAt < 0 ? 0 : checked(ShieldAt + TrialEncounter.ShieldCooldownUs);
        internal long ShieldEnds => ShieldAt < 0 ? -1 : checked(ShieldAt + TrialEncounter.ShieldDurationUs);

        internal void ResetSeries()
        {
            Array.Clear(Failures, 0, Failures.Length);
            FarmStage = null;
            AdvanceTarget = 0;
        }

        internal void BeginAttempt(int startStage)
        {
            Now = ContinuationUs = HealReady = ShieldSequence = LootUntil = 0;
            StartStage = NextStage = startStage;
            ShieldAt = -1;
            LastAutoShield = null;
            PendingShields = Array.Empty<ShieldCommand>();
            ShieldOrigin = TrialShieldOrigin.None;
            Carry = 0;
            Branch = TrialBranch.North;
            Hold = ExpeditionHold.None;
            Result = null;
            Acknowledged = ContinuationHeld = false;
            March = null;
            Combat = null;
            ReturnToRally = false;
            LeashResets = 0;
        }

        internal SpatialState Clone()
        {
            var copy = (SpatialState)MemberwiseClone();
            copy.Failures = (int[])Failures.Clone();
            copy.March = March?.Checkpoint();
            copy.Combat = Combat?.Clone();
            return copy;
        }
    }

    private void BeginSpatialMarch()
    {
        var state = _spatial!;
        var origins = state.Combat?.Actors.Take(3).Select(actor => actor.Motion).ToArray();
        int mask = 0;
        for (int i = 0; i < 3; i++) if (Party[i].Health > 0) mask |= 1 << i;
        state.March = TrialSimulation.ExpeditionLeg(state.Grid, StageIndex, state.Branch, origins, mask, state.ReturnToRally);
        state.ReturnToRally = false;
        state.Combat = null;
        state.LootUntil = 0;
        state.EncounterId = checked(state.EncounterId + 1);
    }

    private void BeginSpatialCombat()
    {
        var state = _spatial!;
        var march = state.March!;
        state.Branch = march.Branch;
        state.Combat = new SpatialCombat(march, SpatialSpawns[StageIndex], state.Grid.Map.Floor[HostileAreas[StageIndex]],
            _enemies, state.Now);
        state.March = null;
        Distance = EncounterAt;
        ChangePhase(ExpeditionPhase.Combat, "Encontro: " + StageName);
        EmitSpatial("EncounterStarted");
        ResolveSpatialBoundary();
    }

    private void AdvanceSpatialStep(long horizon, List<(ShieldCommand Command, ExpeditionCode Code)>? shields)
    {
        var state = _spatial!;
        if (FirstLivingHero() < 0)
        {
            CancelSpatialActions("PartyDead");
            FinishSpatialTerminal(ExpeditionPhase.Defeat);
            return;
        }
        if (Phase == ExpeditionPhase.Combat)
        {
            AdvanceSpatialCombat(horizon, shields);
            return;
        }
        if (Phase == ExpeditionPhase.Loot)
        {
            SetSpatialTime(Math.Min(horizon, state.LootUntil));
            if (state.Now == state.LootUntil) EndRest();
            return;
        }
        var march = state.March!;
        for (int i = 0; i < 3; i++) if (Party[i].Health == 0) march.WithdrawActor(i, true);
        long from = march.TimeUs;
        march.Advance(Math.Min(horizon - state.Now, 50000));
        SetSpatialTime(checked(state.Now + march.TimeUs - from));
        if (march.Hold.Length > 0) SetTechnicalHold(march.Hold == "NavigationBudgetExceeded"
            ? ExpeditionHold.NavigationBudgetExceeded : ExpeditionHold.NavigationBlocked);
        else if (march.Complete) BeginSpatialCombat();
    }

    private void SetSpatialTime(long time)
    {
        _spatial!.Now = time;
        Elapsed = (double)time / UsPerSecond;
    }

    private void WonSpatialEncounter()
    {
        var state = _spatial!;
        CancelSpatialActions("EncounterEnded");
        state.Failures[StageIndex] = 0;
        state.LeashResets = 0;
        CreditStageVictory();
        EmitSpatial("StageWon");
        if (state.FarmStage.HasValue) FinishSpatialTerminal(ExpeditionPhase.FarmComplete);
        else if (StageIndex == 4) FinishSpatialTerminal(ExpeditionPhase.Complete);
        else
        {
            BeginLoot();
            state.LootUntil = checked(state.Now + 2000000);
        }
    }

    private void FinishSpatialTerminal(ExpeditionPhase phase)
    {
        var state = _spatial!;
        bool management = Management == ExpeditionManagement.Requested;
        state.Hold = ExpeditionHold.None;
        state.NextStage = state.FarmStage ?? 0;
        if (phase == ExpeditionPhase.Defeat)
        {
            int stage = StageIndex;
            int failures = state.Failures[stage] = checked(state.Failures[stage] + 1);
            state.NextStage = state.FarmStage.HasValue && failures < 2 ? stage : Math.Max(0, stage - 1);
            if (failures >= 2)
            {
                if (!state.FarmStage.HasValue) state.AdvanceTarget = stage;
                if (stage == 0) state.Hold = ExpeditionHold.DefeatFloor;
                else state.FarmStage = state.NextStage;
            }
        }
        state.Acknowledged = false;
        state.ContinuationUs = 0;
        state.ContinuationHeld = state.StopAtEnd || management || state.Hold == ExpeditionHold.DefeatFloor ||
            phase == ExpeditionPhase.Retreated;
        ChangePhase(phase, phase switch
        {
            ExpeditionPhase.Defeat => "A equipe caiu",
            ExpeditionPhase.FarmComplete => "Etapa de cultivo vencida",
            ExpeditionPhase.Retreated => "Equipe recuou; ganhos anteriores preservados",
            _ => "Rota concluída"
        });
        EmitSpatial("TerminalResultPublished", reason: phase.ToString());
        state.ResultSequence = checked(state.ResultSequence + 1);
        state.Result = new ExpeditionTerminalResult(state.ResultSequence, AttemptId, _nextEventId, phase, StageIndex, state.Now);
    }

    private ExpeditionCode ApplyContinuation(ContinuationCommand command)
    {
        if (_spatial is not SpatialState state) return ExpeditionCode.InvalidCommand;
        switch (command.Action)
        {
            case ContinuationAction.AcknowledgeResult:
                if (!Terminal || state.Result == null || command.ResultId != state.Result.Id ||
                    command.EventCursor < state.Result.EventCursor || command.EventCursor > _nextEventId)
                    return ExpeditionCode.ResultMismatch;
                if (state.Acknowledged) return ExpeditionCode.NoChange;
                state.Acknowledged = true;
                break;
            case ContinuationAction.StopAtEnd:
                if (state.StopAtEnd == command.Enabled) return ExpeditionCode.NoChange;
                state.StopAtEnd = command.Enabled;
                if (Terminal && command.Enabled) state.ContinuationHeld = true;
                break;
            case ContinuationAction.ContinueRoute:
                if (!Terminal || Phase == ExpeditionPhase.Retreated) return ExpeditionCode.InvalidCommand;
                if (state.StopAtEnd || state.Hold == ExpeditionHold.DefeatFloor) return ExpeditionCode.ContinuationHeld;
                if (!state.ContinuationHeld) return ExpeditionCode.NoChange;
                state.ContinuationHeld = false;
                break;
            case ContinuationAction.TryAdvance:
                if (!Terminal || Phase == ExpeditionPhase.Retreated || (!state.FarmStage.HasValue && state.Hold != ExpeditionHold.DefeatFloor))
                    return ExpeditionCode.InvalidCommand;
                state.Failures[state.AdvanceTarget] = 0;
                if (state.Hold == ExpeditionHold.DefeatFloor) state.Failures[StageIndex] = 0;
                state.NextStage = state.FarmStage ?? StageIndex;
                state.FarmStage = null;
                state.Hold = ExpeditionHold.None;
                state.ContinuationUs = 0;
                state.Carry = 0;
                state.ContinuationHeld = state.StopAtEnd;
                break;
            default: return ExpeditionCode.InvalidCommand;
        }
        if (state.ContinuationHeld) state.Carry = 0;
        EmitSpatial("ContinuationChanged", reason: command.Action.ToString());
        return ExpeditionCode.Applied;
    }

    private bool TechnicalHold => _spatial != null && _spatial.Hold != ExpeditionHold.None &&
        _spatial.Hold != ExpeditionHold.DefeatFloor;

    private void SetTechnicalHold(ExpeditionHold hold)
    {
        _spatial!.Hold = hold;
        EmitSpatial("HoldChanged", reason: hold.ToString());
    }

    private ExpeditionCode ResumeSpatialNavigation()
    {
        if (_spatial is not SpatialState state) return ExpeditionCode.InvalidCommand;
        if (Paused) return ExpeditionCode.Paused;
        if (Management == ExpeditionManagement.Active) return ExpeditionCode.ManagementActive;
        if (!TechnicalHold) return ExpeditionCode.NoChange;
        if (state.Hold == ExpeditionHold.LeashLoop) return ExpeditionCode.TechnicalHold;
        if (state.March != null && !state.March.Resume()) return ExpeditionCode.TechnicalHold;
        state.Combat?.Retry(state.Now);
        state.Hold = ExpeditionHold.None;
        EmitSpatial("HoldChanged", reason: "Retomar");
        return ExpeditionCode.Applied;
    }

    private ExpeditionCode ApplyManualShield()
    {
        var eligibility = CheckManualShieldContext();
        if (eligibility != ExpeditionCode.Applied) return eligibility;
        if (_spatial != null) return TryActivateSpatialShield(TrialShieldOrigin.Manual)
            ? ExpeditionCode.Applied : ExpeditionCode.Cooldown;
        if (ShieldCooldown > 0) return ExpeditionCode.Cooldown;
        _shieldUntil = Elapsed + ShieldDuration;
        _shieldReadyAt = Elapsed + ShieldRecharge;
        Emit("shield", 0, 0, 0, "Escudo de pressão: 65% de mitigação por 4s");
        return ExpeditionCode.Applied;
    }

    private ExpeditionCode CheckManualShieldContext()
    {
        if (Paused) return ExpeditionCode.Paused;
        if (TechnicalHold) return ExpeditionCode.TechnicalHold;
        if (Phase != ExpeditionPhase.Combat) return ExpeditionCode.NotInCombat;
        return Party[Guard].Health <= 0 ? ExpeditionCode.ActorDead : ExpeditionCode.Applied;
    }

    private ExpeditionCode QueueSpatialShield(ShieldCommand command)
    {
        if (_spatial is not SpatialState state || command.AtUs is not long at || at < 0)
            return ExpeditionCode.InvalidCommand;
        if (at <= state.Now) return ExpeditionCode.BoundaryPassed;
        var eligibility = CheckManualShieldContext();
        if (eligibility != ExpeditionCode.Applied) return eligibility;

        // OrderBy is stable, preserving admission order at the same boundary.
        state.PendingShields = state.PendingShields.Append(command).OrderBy(shield => shield.AtUs).ToArray();
        return ExpeditionCode.Queued;
    }

    private ExpeditionOperationReceipt NewShieldReceipt(ShieldCommand command, long revision)
        => new ExpeditionOperationReceipt(command, revision, shield: ReadSpatialShield());

    private void ApplyScheduledShields(List<(ShieldCommand Command, ExpeditionCode Code)>? results)
    {
        var state = _spatial!;
        int count = 0;
        foreach (var shield in state.PendingShields)
        {
            if (shield.AtUs != state.Now) break;
            var code = ApplyManualShield();
            if (code == ExpeditionCode.Applied)
                _operations.Add(shield.OperationId, NewShieldReceipt(shield, checked(StateRevision + 1)));
            results!.Add((shield, code));
            count++;
        }
        if (count > 0) state.PendingShields = state.PendingShields.Skip(count).ToArray();
    }

    private bool TryActivateSpatialShield(TrialShieldOrigin origin, long? causeAction = null)
    {
        var state = _spatial!;
        if (state.Now < state.ShieldReady || Hp(Guard) <= 0) return false;
        var decision = (state.EncounterId, state.Now, origin, causeAction);
        if (origin != TrialShieldOrigin.Manual && state.LastAutoShield == decision) return false;
        state.ShieldAt = state.Now;
        state.ShieldOrigin = origin;
        if (origin != TrialShieldOrigin.Manual) state.LastAutoShield = decision;
        state.ShieldSequence = checked(state.ShieldSequence + 1);
        EmitSpatial("ShieldActivated", reason: origin.ToString());
        return true;
    }

    private ExpeditionShieldView? ReadSpatialShield()
    {
        if (_spatial is not SpatialState state) return null;
        long heavy = Phase == ExpeditionPhase.Combat && Party[Guard].Health > 0
            ? state.Combat!.EarliestHeavyImpact(state.Now, state.ShieldAt) : -1;
        return new ExpeditionShieldView(state.ShieldAt, state.ShieldEnds, state.ShieldReady, state.ShieldSequence, state.ShieldOrigin,
            state.ShieldOrigin == TrialShieldOrigin.Manual ? null : state.LastAutoShield?.CauseAction, heavy,
            heavy >= 0 && state.Now >= state.ShieldReady && heavy - state.Now <= TrialEncounter.ShieldReserveHorizonUs,
            heavy >= 0 && state.ShieldReady > heavy && !SpatialCombatRules.Covers(state.ShieldAt, heavy));
    }

    private void EmitSpatial(string kind, ExpeditionSpatialAction? action = null, string reason = "",
        float before = 0, float after = 0, float prevented = 0, float excess = 0,
        (int Edge, bool Machine, TrialFraction Parameter)? obstruction = null)
    {
        var state = _spatial!;
        TrialRational? source = action == null ? (TrialRational?)null : state.Combat!.Actors[action.Source].Motion.At();
        TrialRational? target = action == null ? (TrialRational?)null : state.Combat!.Actors[action.Target].Motion.At();
        TrialRational? contact = obstruction.HasValue
            ? TrialRational.Blend(source!.Value, target!.Value, obstruction.Value.Parameter.Numerator, obstruction.Value.Parameter.Denominator)
            : kind == "ActionResolved" && reason != "OutOfRange" ? target : null;
        string? obstacle = obstruction.HasValue ? obstruction.Value.Machine ? "Machine" : "FloorEdge-" + obstruction.Value.Edge : null;
        var spatial = new ExpeditionSpatialEvent(this, state.EncounterId, state.Now, reason, action,
            source, target, obstruction?.Edge, obstacle, contact, before, after, prevented, excess);
        Emit(kind, action?.Source ?? 0, action?.Target ?? 0, Math.Abs(after - before), kind, spatial);
    }

    internal ExpeditionSpatialView? ReadSpatial()
    {
        if (_spatial is not SpatialState state) return null;
        var actors = new List<ExpeditionSpatialActor>(5);
        if (state.Combat != null)
            for (int i = 0; i < state.Combat.Actors.Length; i++)
            {
                var actor = state.Combat.Actors[i];
                actors.Add(new ExpeditionSpatialActor(i, state.EncounterId, actor.Motion.At(),
                    TrialYaw.Millidegrees(actor.Heading), actor.Action, actor.Settled, actor.Ready, actor.Swings, actor.Cancelled,
                    !actor.Motion.Removed && (state.Combat.MoveMask & (1 << i)) != 0));
            }
        else if (state.March != null)
        {
            foreach (var actor in state.March.Actors)
            {
                int heading = TrialYaw.Bearing(new TrialRational(new TrialPoint(0, 0)), new TrialRational(actor.Heading));
                actors.Add(new ExpeditionSpatialActor(actor.Id, state.EncounterId, actor.At(), heading, null, false, 0, 0,
                    moving: !actor.Removed && actor.Index < actor.Route.Count));
            }
            for (int i = 0; i < _enemies.Count; i++)
                actors.Add(new ExpeditionSpatialActor(i + 3, state.EncounterId, new TrialRational(SpatialSpawns[StageIndex][i]),
                    180000, null, false, 0, 0));
        }
        return new ExpeditionSpatialView(state.Grid.Map.Hash, state.Now, state.Carry, state.ContinuationUs, state.EncounterId,
            state.March?.Branch ?? state.Branch, state.March?.Phase, state.StartStage, state.FarmStage, state.AdvanceTarget,
            state.StopAtEnd, state.Acknowledged, state.ContinuationHeld, state.Hold, state.HealReady, state.Combat?.HeavyDue ?? -1,
            ReadSpatialShield()!, state.Result, Array.AsReadOnly((int[])state.Failures.Clone()), actors.AsReadOnly(),
            Array.AsReadOnly(state.PendingShields));
    }

    private void ValidateSpatialState(bool restore = false)
    {
        var state = _spatial!;
        if (state.PendingShields.Length > 0)
        {
            var operations = new HashSet<string>(StringComparer.Ordinal);
            long previous = state.Now;
            foreach (var shield in state.PendingShields)
            {
                if (Phase != ExpeditionPhase.Combat || shield.AtUs is not long at || at <= state.Now || at < previous ||
                    shield.SessionId != SessionId || shield.AttemptId != AttemptId || !ValidId(shield.OperationId) ||
                    !operations.Add(shield.OperationId) || _operations.ContainsKey(shield.OperationId))
                    throw new InvalidOperationException("Invalid pending shield command.");
                previous = at;
            }
        }
        if (state.Now < 0 || Elapsed != (double)state.Now / UsPerSecond || state.Carry < 0 || state.Carry >= 1 ||
            double.IsNaN(state.Carry) || state.EncounterId < 1 || state.ContinuationUs < 0 ||
            state.ContinuationUs >= ContinuationDurationUs || state.StartStage < 0 || state.StartStage > StageIndex ||
            state.NextStage < 0 || state.NextStage > 4 || state.FarmStage is < 0 or > 4 ||
            state.AdvanceTarget is < 0 or > 4 || state.Failures.Length != 5 || state.Failures.Any(n => n < 0) ||
            state.ShieldAt < -1 || state.ShieldAt > state.Now || state.ShieldSequence < 0 || state.HealReady < 0 ||
            (state.ShieldSequence == 0) != (state.ShieldAt < 0) ||
            (state.ShieldAt < 0) != (state.ShieldOrigin == TrialShieldOrigin.None) ||
            (state.LastAutoShield.HasValue && (state.LastAutoShield.Value.At > state.Now ||
                state.LastAutoShield.Value.Encounter > state.EncounterId)) ||
            Terminal != (state.Result != null) || Victories != Rewards.Credited.Count(won => won) ||
            (Phase == ExpeditionPhase.March && state.March == null) ||
            ((Phase == ExpeditionPhase.Combat || Phase == ExpeditionPhase.Loot) && state.Combat == null))
            throw new InvalidOperationException("Invalid spatial expedition state.");
        bool won = Phase is ExpeditionPhase.Complete or ExpeditionPhase.Loot or ExpeditionPhase.FarmComplete;
        if ((Phase != ExpeditionPhase.Retreated && Rewards.Credited[StageIndex] != won) ||
            (Phase == ExpeditionPhase.Complete && StageIndex != 4) ||
            (Phase == ExpeditionPhase.FarmComplete && state.FarmStage != StageIndex) ||
            (state.Result != null && (state.Result.AttemptId != AttemptId || state.Result.Phase != Phase ||
                 state.Result.StageIndex != StageIndex || state.Result.AtUs != state.Now ||
                 state.Result.Id != state.ResultSequence || state.Result.EventCursor <= 0 || state.Result.EventCursor > _nextEventId)))
            throw new InvalidOperationException("Invalid spatial result or victory ledger.");
        if (restore)
        {
            var credited = Rewards.Credited;
            for (int stage = 0; stage < credited.Count; stage++)
                if (stage != StageIndex && credited[stage] != (stage >= state.StartStage && stage < StageIndex))
                    throw new InvalidOperationException("Noncontiguous spatial victory ledger.");
        }
        if (restore && state.March != null) state.March = TrialSimulation.Restore(state.March, state.Grid);
        state.Combat?.Validate(state, restore);
    }
}
