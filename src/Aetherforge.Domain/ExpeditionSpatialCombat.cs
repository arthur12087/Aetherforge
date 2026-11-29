using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Aetherforge.Domain.NavigationTrial;

namespace Aetherforge.Domain;

public sealed partial class ExpeditionSimulation
{
    private const int Guard = 0, Gunner = 1, Alchemist = 2, FirstHostile = 3;
    private const long DecisionIntervalUs = 100000, MotionIntervalUs = 50000;

    private sealed class SpatialActor
    {
        internal TrialActor Motion = new TrialActor();
        internal ExpeditionSpatialAction? Action;
        internal ExpeditionActionProfile Profile;
        internal TrialPoint Spawn;
        internal TrialPoint Objective;
        internal bool Settled, Returning, Cancelled;
        internal long Heading, Ready, NoTargetSince = -1, BlockedSince = -1, PostSince, CommittedUntil, SearchKey;
        internal int TurnGoal, Focus = -1, PostFocus = -1, Swings;
        internal TrialSearch? Search;
        internal long Radius => Profile == ExpeditionActionProfile.Foreman ? 550000 : 350000;
        internal bool Moving => Motion.Route.Count > Motion.Index;
        internal bool Pending => Action != null && !Settled;

        internal SpatialActor Clone()
        {
            var result = (SpatialActor)MemberwiseClone();
            result.Motion = Motion.Clone();
            result.Search = Search?.Clone();
            return result;
        }
    }

    private sealed class SpatialCombat
    {
        internal SpatialActor[] Actors;
        internal readonly TrialRect HostileArea;
        internal long DecisionAt, MotionUntil, LastEffect, ActionSequence, HeavyDue = -1, HealSearchUntil = -1;
        internal readonly long FirstInfusionAt;
        internal int MoveMask, Patient = -1, TriedPatients;
        internal int SearchCursor;
        internal bool Retrying;
        internal long RetryAt;
        internal ExpeditionHold RecoveryReason;
        internal long RecoveryDeadline;
        internal bool Regrouped;
        internal long EarliestHeavyImpact(long now, long shieldAt)
        {
            var forecast = Actors.FirstOrDefault(a => a.Profile == ExpeditionActionProfile.Foreman && !a.Motion.Removed);
            if (forecast == null) return -1;
            long earliestStart = Math.Max(HeavyDue, now);
            if (forecast.Pending && forecast.Action is { Profile: ExpeditionActionProfile.ForemanHeavy, Target: Guard } heavy)
            {
                if (!SpatialCombatRules.Covers(shieldAt, heavy.ImpactAtUs)) return heavy.ImpactAtUs;
                earliestStart = Math.Max(earliestStart, Math.Max(heavy.RecoveryEndUs, forecast.Ready));
            }
            return HeavyDue < 0 ? -1 : checked(earliestStart + TrialEncounter.HeavyWindupUs);
        }

        internal SpatialCombat(TrialSimulation march, TrialPoint[] spawns, TrialRect area,
            System.Collections.Generic.IReadOnlyList<ExpeditionEnemy> enemies, long now)
        {
            HostileArea = area;
            MotionUntil = LastEffect = DecisionAt = now;
            FirstInfusionAt = checked(now + 800000);
            Actors = new SpatialActor[FirstHostile + enemies.Count];
            for (int i = 0; i < Actors.Length; i++)
            {
                bool ally = i < FirstHostile;
                var profile = ally ? (ExpeditionActionProfile)i : SpatialCombatRules.EnemyProfile(enemies[i - FirstHostile].Kind);
                TrialActor motion;
                if (ally) motion = march.Actors[i].Clone();
                else
                {
                    var spawn = spawns[i - FirstHostile];
                    motion = new TrialActor
                    {
                        Id = i, Anchor = spawn, SafeAnchor = spawn, Goal = spawn,
                        Heading = new TrialPoint(-1000000, 0), Speed = SpatialCombatRules.Speed(profile)
                    };
                }
                if (!motion.Removed)
                {
                    motion.Route = new System.Collections.Generic.List<TrialPoint> { motion.Anchor };
                    motion.Index = 1;
                    motion.SegmentUs = 0;
                    motion.Search = null;
                    motion.Reversing = motion.ReplanTail = false;
                }
                int facing = TrialYaw.Bearing(new TrialRational(new TrialPoint(0, 0)), new TrialRational(motion.Heading));
                long delay = i < FirstHostile ? 400000 + 200000 * i : 1000000 + 350000 * (i - FirstHostile);
                Actors[i] = new SpatialActor
                {
                    Motion = motion, Profile = profile, Ready = checked(now + delay), Spawn = motion.Anchor,
                    Heading = TrialYaw.Exact(facing), TurnGoal = facing
                };
                if (profile == ExpeditionActionProfile.Foreman) HeavyDue = checked(now + TrialEncounter.InitialHeavyDueUs);
            }
        }

        internal SpatialCombat Clone()
        {
            var copy = (SpatialCombat)MemberwiseClone();
            copy.Actors = Actors.Select(actor => actor.Clone()).ToArray();
            return copy;
        }

        internal void Retry(long time)
        {
            DecisionAt = MotionUntil = LastEffect = time;
            Retrying = true;
            RetryAt = time;
            RecoveryReason = ExpeditionHold.None;
            RecoveryDeadline = 0;
            Regrouped = false;
            foreach (var actor in Actors)
            {
                actor.Search = null;
                actor.BlockedSince = -1;
                actor.NoTargetSince = -1;
            }
        }

        internal void Validate(SpatialState state, bool restore)
        {
            if (Actors.Length != 5 || ActionSequence < 0 || HeavyDue < -1 || LastEffect < 0 || LastEffect > state.Now ||
                Patient < -1 || Patient >= FirstHostile || MoveMask < 0 || MoveMask >= (1 << Actors.Length))
                throw new InvalidOperationException("Invalid spatial combat state.");
            var activeIds = restore ? new System.Collections.Generic.HashSet<long>() : null;
            for (int i = 0; i < Actors.Length; i++)
            {
                var actor = Actors[i];
                if (actor.Motion.Id != i || actor.Motion.Speed != SpatialCombatRules.Speed(actor.Profile) ||
                    actor.Focus < -1 || actor.Focus >= Actors.Length || actor.Ready < 0 || actor.Swings < 0 ||
                    actor.Motion.SegmentUs < 0 || actor.Motion.Index < 1 ||
                    actor.Motion.Index > Math.Max(actor.Motion.Route.Count, 1) ||
                    (actor.Moving && actor.Motion.SegmentUs >= actor.Motion.Duration))
                    throw new InvalidOperationException("Invalid spatial actor state.");
                var action = actor.Action;
                if (action != null && (action.Source != i || action.Target < 0 || action.Target >= Actors.Length ||
                    action.Id < 1 || action.Id > ActionSequence || action.StartedAtUs > state.Now ||
                    (!actor.Settled && action.ImpactAtUs < state.Now) || action.ImpactAtUs >= action.RecoveryEndUs ||
                    float.IsInfinity(action.Power) || float.IsNaN(action.Power) || action.Power < 0))
                    throw new InvalidOperationException("Invalid committed action.");
                if (!restore) continue;
                if (action != null && !activeIds!.Add(action.Id))
                    throw new InvalidOperationException("Duplicate spatial action identity.");
                if (actor.Motion.Removed) continue;
                var pose = actor.Motion.At();
                var map = state.Grid.Map;
                if (!map.Inside(pose) ||
                    actor.Motion.Route.Zip(actor.Motion.Route.Skip(1), (from, to) =>
                        from.Equals(to) || !map.Segment(from, to, actor.Radius + 100000)).Any(invalid => invalid))
                    throw new InvalidOperationException("Actor pose or path outside the spatial map.");
                for (int j = 0; j < i; j++)
                {
                    var other = Actors[j];
                    if (other.Motion.Removed) continue;
                    var obstacle = other.Motion.At();
                    if (!TrialRational.Swept(pose, pose, obstacle, obstacle, actor.Radius + other.Radius + 100000))
                        throw new InvalidOperationException("Overlapping spatial actor poses.");
                }
            }
        }
    }

    private void AdvanceSpatialCombat(long horizon, List<(ShieldCommand Command, ExpeditionCode Code)>? shields)
    {
        var state = _spatial!;
        var combat = state.Combat!;
        if (combat.DecisionAt == state.Now || combat.MotionUntil == state.Now) ResolveSpatialBoundary(shields);
        if (TechnicalHold || Phase != ExpeditionPhase.Combat) return;
        long boundary = NextSpatialBoundary();
        long next = Math.Min(horizon, boundary);
        if (next <= state.Now) throw new InvalidOperationException("Spatial scheduler did not advance.");
        long duration = next - state.Now;
        for (int i = 0; i < combat.Actors.Length; i++)
        {
            var actor = combat.Actors[i];
            if (Hp(i) <= 0) continue;
            if ((combat.MoveMask & (1 << i)) != 0) actor.Motion.Move(duration);
            actor.Heading = TrialYaw.Turn(actor.Heading, actor.TurnGoal,
                actor.Action == null ? TrialYaw.MarchRate : TrialYaw.PreparationRate, duration);
        }
        SetSpatialTime(next);
        if (next == boundary) ResolveSpatialBoundary(shields);
    }

    private long NextSpatialBoundary()
    {
        var state = _spatial!;
        var combat = state.Combat!;
        long next = Math.Min(combat.DecisionAt, combat.MotionUntil);
        void Include(long deadline)
        {
            if (deadline > state.Now) next = Math.Min(next, deadline);
        }

        Include(state.ShieldReady);
        if (state.PendingShields.Length > 0) Include(state.PendingShields[0].AtUs!.Value);
        Include(state.ShieldEnds);
        Include(state.HealReady);
        Include(combat.FirstInfusionAt);
        Include(combat.HealSearchUntil);
        foreach (var actor in combat.Actors)
        {
            if (actor.Action is ExpeditionSpatialAction action)
            {
                Include(action.RecoveryEndUs);
                if (actor.Pending)
                {
                    Include(action.ImpactAtUs);
                    if (action.Profile == ExpeditionActionProfile.ForemanHeavy && action.Target == Guard)
                        Include(action.ImpactAtUs - TrialEncounter.AutoShieldLeadUs);
                }
            }
            else if (CanAim(actor))
            {
                var profile = SelectedProfile(actor);
                long ready = profile == ExpeditionActionProfile.Infusion ? Math.Max(state.HealReady, combat.FirstInfusionAt) : actor.Ready;
                Include(Math.Max(ready, checked(state.Now + TrialYaw.AlignInUs(actor.Heading, actor.TurnGoal, TrialYaw.MarchRate))));
            }
        }
        return next;
    }

    private void ResolveSpatialBoundary(List<(ShieldCommand Command, ExpeditionCode Code)>? shields = null)
    {
        var state = _spatial!;
        var combat = state.Combat!;
        ApplyScheduledShields(shields);
        CancelInvalidSpatialActions();
        EvaluateSpatialShield();
        foreach (var actor in combat.Actors)
        {
            if (!actor.Pending || actor.Action is not ExpeditionSpatialAction action || action.ImpactAtUs != state.Now)
                continue;
            if (action.ReleasedAtUs == state.Now) EmitSpatial("ActionReleased", action);
            ResolveSpatialImpact(actor);
            if (Phase != ExpeditionPhase.Combat) return;
        }
        foreach (var actor in combat.Actors)
        {
            if (actor.Action?.RecoveryEndUs != state.Now) continue;
            EmitSpatial("ActionCompleted", actor.Action);
            actor.Action = null;
            actor.Settled = false;
        }

        UpdateSpatialPatient();
        if (combat.DecisionAt == state.Now)
        {
            combat.DecisionAt = checked(state.Now - state.Now % DecisionIntervalUs + DecisionIntervalUs);
            DecideSpatialPosts();
            if (TechnicalHold || Phase != ExpeditionPhase.Combat) return;
        }

        foreach (var actor in combat.Actors)
        {
            if (Hp(actor.Motion.Id) <= 0) continue;
            int target = actor.Action?.Target ?? actor.Focus;
            if (target >= 0 && Hp(target) > 0)
                actor.TurnGoal = TrialYaw.Bearing(actor.Motion.At(), combat.Actors[target].Motion.At(), actor.TurnGoal);
            if (CanAim(actor)) TryStartSpatialAction(actor);
        }
        EvaluateSpatialShield();
        PlanSpatialMotion();
    }

    private bool CanAim(SpatialActor actor) => actor.Action == null && !actor.Returning &&
        (actor.Motion.Id >= FirstHostile || _spatial!.Combat!.RecoveryReason == ExpeditionHold.None || _spatial.Combat.Regrouped) &&
        Hp(actor.Motion.Id) > 0 && actor.Focus >= 0 && Hp(actor.Focus) > 0 &&
        SpatialFailure(actor.Motion.At(), _spatial!.Combat!.Actors[actor.Focus].Motion.At(),
            SpatialCombatRules.Timing(SelectedProfile(actor)).Range) == null;

    private ExpeditionActionProfile SelectedProfile(SpatialActor actor)
    {
        var state = _spatial!;
        if (actor.Motion.Id == Alchemist && actor.Focus < FirstHostile) return ExpeditionActionProfile.Infusion;
        if (actor.Profile == ExpeditionActionProfile.Foreman && state.Now >= state.Combat!.HeavyDue)
            return ExpeditionActionProfile.ForemanHeavy;
        return actor.Profile;
    }

    private void TryStartSpatialAction(SpatialActor actor)
    {
        var state = _spatial!;
        var combat = state.Combat!;
        var profile = SelectedProfile(actor);
        bool infusion = profile == ExpeditionActionProfile.Infusion;
        if (state.Now < (infusion ? Math.Max(state.HealReady, combat.FirstInfusionAt) : actor.Ready) ||
            TrialYaw.AlignInUs(actor.Heading, actor.TurnGoal, TrialYaw.MarchRate) != 0) return;
        int source = actor.Motion.Id;
        float power = source < FirstHostile ? Party[source].Attack : EnemyAttack(_enemies[source - FirstHostile].Kind);
        if (infusion)
        {
            power = CurrentInfusionAmount;
            combat.Patient = -1;
            combat.TriedPatients = 0;
            combat.HealSearchUntil = -1;
        }
        if (profile == ExpeditionActionProfile.ForemanHeavy)
        {
            power *= 1.8f;
            combat.HeavyDue = checked(state.Now + TrialEncounter.HeavyIntervalUs);
        }
        var action = new ExpeditionSpatialAction(checked(++combat.ActionSequence), source, actor.Focus, profile, power, state.Now);
        actor.Action = action;
        actor.Settled = actor.Cancelled = false;
        if (infusion) state.HealReady = action.NextEligibleUs;
        else actor.Ready = action.NextEligibleUs;
        if (source >= FirstHostile) actor.Swings = checked(actor.Swings + 1);
        EmitSpatial("ActionStarted", action);
    }

    private float Hp(int actor) => actor < FirstHostile ? Party[actor].Health : _enemies[actor - FirstHostile].Health;
    private float MaxHp(int actor) => actor < FirstHostile ? Party[actor].MaxHealth : _enemies[actor - FirstHostile].MaxHealth;

    private void SetHp(int actor, float hp)
    {
        if (actor < FirstHostile) Party[actor].Health = hp;
        else _enemies[actor - FirstHostile].Health = hp;
    }

    private static bool Within(TrialRational a, TrialRational b, long range)
    {
        var dx = a.X * b.D - b.X * a.D;
        var dz = a.Z * b.D - b.Z * a.D;
        var threshold = (BigInteger)range * a.D * b.D;
        return dx * dx + dz * dz <= threshold * threshold;
    }

    private string? SpatialFailure(TrialRational a, TrialRational b, long range)
    {
        if (!Within(a, b, range)) return "OutOfRange";
        return TrialFirstContact.FirstSightObstruction(_spatial!.Grid.Map, a, b).HasValue ? "Occluded" : null;
    }

    private void ResolveSpatialImpact(SpatialActor source)
    {
        var state = _spatial!;
        var combat = state.Combat!;
        var action = source.Action!;
        int target = action.Target;
        var from = source.Motion.At();
        var to = combat.Actors[target].Motion.At();
        var timing = SpatialCombatRules.Timing(action.Profile);
        var obstruction = TrialFirstContact.FirstSightObstruction(state.Grid.Map, from, to);
        string? failure = !Within(from, to, timing.Range) ? "OutOfRange" : obstruction.HasValue ? "Occluded" : null;
        float before = Hp(target);
        float after = before;
        float prevented = 0;
        float excess = 0;
        if (failure == null)
        {
            if (action.Profile == ExpeditionActionProfile.Infusion)
            {
                after = Math.Min(MaxHp(target), before + action.Power);
                excess = Math.Max(0, action.Power - (MaxHp(target) - before));
                if (before == after) failure = "NoMissingHealth";
            }
            else
            {
                float defense = target < FirstHostile ? Party[target].Defense : Armor(_enemies[target - FirstHostile].Kind);
                bool shielded = target == Guard && SpatialCombatRules.Covers(state.ShieldAt, state.Now);
                float damage = SpatialCombatRules.Damage(action.Power, defense, shielded);
                prevented = Math.Max(0, action.Power - damage);
                excess = Math.Max(0, damage - before);
                after = Math.Max(0, before - damage);
            }
        }
        SetHp(target, after);
        source.Settled = true;
        if (after != before)
        {
            combat.LastEffect = state.Now;
            combat.Retrying = false;
            if (combat.Regrouped)
            {
                combat.RecoveryReason = ExpeditionHold.None;
                combat.RecoveryDeadline = 0;
                combat.Regrouped = false;
            }
        }
        EmitSpatial("ActionResolved", action, failure ?? "Applied", before, after, prevented, excess, obstruction);
        if (after > 0) return;
        CancelInvalidSpatialActions();
        if (FirstLivingEnemy() < 0) WonSpatialEncounter();
        else if (FirstLivingHero() < 0)
        {
            CancelSpatialActions("EncounterEnded");
            FinishSpatialTerminal(ExpeditionPhase.Defeat);
        }
    }

    private void CancelInvalidSpatialActions()
    {
        var combat = _spatial!.Combat!;
        for (int i = 0; i < combat.Actors.Length; i++)
        {
            var actor = combat.Actors[i];
            bool dead = Hp(i) <= 0;
            if (actor.Pending && (dead || Hp(actor.Action!.Target) <= 0))
                CancelSpatialAction(actor, dead ? "SourceDead" : "TargetDead");
            if (dead)
            {
                actor.Motion.Removed = true;
                actor.Action = null;
                actor.Settled = false;
                actor.Search = null;
            }
        }
    }

    private void CancelSpatialAction(SpatialActor actor, string reason)
    {
        if (!actor.Pending) return;
        float hp = Hp(actor.Action!.Target);
        EmitSpatial("ActionCancelled", actor.Action, reason, hp, hp);
        actor.Settled = actor.Cancelled = true;
    }

    private void CancelSpatialActions(string reason)
    {
        if (_spatial!.Combat == null) return;
        foreach (var actor in _spatial.Combat.Actors)
        {
            CancelSpatialAction(actor, reason);
            actor.Action = null;
            actor.Settled = false;
            actor.Search = null;
        }
    }

    private void EvaluateSpatialShield()
    {
        var state = _spatial!;
        var combat = state.Combat!;
        if (Hp(Guard) <= 0 || state.Now < state.ShieldReady) return;
        var heavy = combat.Actors.Select(actor => actor.Pending ? actor.Action : null)
            .FirstOrDefault(action => action?.Profile == ExpeditionActionProfile.ForemanHeavy && action.Target == Guard);
        if (heavy != null && state.Now >= heavy.ImpactAtUs - TrialEncounter.AutoShieldLeadUs)
        {
            if (!SpatialCombatRules.Covers(state.ShieldAt, heavy.ImpactAtUs))
                TryActivateSpatialShield(TrialShieldOrigin.AutoHeavy, heavy.Id);
            return;
        }

        var pending = combat.Actors.Where(actor => actor.Pending).Select(actor => actor.Action!)
            .Where(action => action.Target == Guard && action.ImpactAtUs - state.Now <= TrialEncounter.AutoShieldLeadUs)
            .OrderBy(action => action.ImpactAtUs).ThenBy(action => action.Source).ThenBy(action => action.Id);
        float projected = Hp(Guard);
        long lethal = -1;
        long? lethalAction = null;
        foreach (var action in pending)
        {
            if (action.Profile == ExpeditionActionProfile.Infusion) projected = Math.Min(MaxHp(Guard), projected + action.Power);
            else projected -= SpatialCombatRules.Damage(action.Power, Party[Guard].Defense,
                SpatialCombatRules.Covers(state.ShieldAt, action.ImpactAtUs));
            if (projected > 0) continue;
            lethal = action.ImpactAtUs;
            lethalAction = action.Id;
            break;
        }
        var support = combat.Actors[Alchemist];
        long scheduled = support.Pending && support.Action!.Profile == ExpeditionActionProfile.Infusion &&
            support.Action.Target == Guard ? support.Action.ImpactAtUs : long.MaxValue;
        long earliest = combat.EarliestHeavyImpact(state.Now, state.ShieldAt);
        bool reserved = earliest >= 0 && earliest - state.Now <= TrialEncounter.ShieldReserveHorizonUs;
        if (SpatialCombatRules.SpendEmergency(Hp(Guard) <= MaxHp(Guard) * .35f, lethal, reserved, scheduled))
            TryActivateSpatialShield(TrialShieldOrigin.AutoEmergency, lethalAction);
    }
}
