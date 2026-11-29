using Aetherforge.Domain;
using Aetherforge.Domain.NavigationTrial;

internal static partial class ExpeditionSpatialChecks
{
    private const long T = 10000000;

    // Fixtures supply positions, committed actions and clock boundaries. All
    // effects, cancellation, movement and publication go through the aggregate.
    private sealed class Fight
    {
        internal ExpeditionSimulation Sim { get; }
        private object State => SpatialState(Sim);
        internal object Combat => ReadField<object>(State, "Combat")!;
        internal object Actor(int id) => ReadField<Array>(Combat, "Actors")!.GetValue(id)!;
        internal TrialActor Motion(int id) => ReadField<TrialActor>(Actor(id), "Motion")!;
        internal long Now => View(Sim).SimulationUs;

        internal Fight(ExpeditionSnapshot input, long clock = T)
        {
            Sim = ExpeditionSimulation.RestoreValidated(input);
            At(clock);
            SetField(Combat, "LastEffect", clock);
            SetField(Combat, "ActionSequence", 0L);
            SetField(Combat, "Patient", -1);
            SetField(Combat, "TriedPatients", 0);
            SetField(Combat, "HealSearchUntil", -1L);
            SetField(State, "HealReady", clock + 60000000);
            SetField(State, "ShieldAt", -1L);
            SetField(State, "ShieldSequence", 0L);
            SetField(State, "ShieldOrigin", TrialShieldOrigin.None);
            for (int id = 0; id < 5; id++)
            {
                var actor = Actor(id);
                SetField(actor, "Action", null);
                SetField(actor, "Settled", false);
                SetField(actor, "Returning", false);
                SetField(actor, "Search", null);
                SetField(actor, "Focus", -1);
                SetField(actor, "Ready", clock + 60000000);
                SetField(actor, "BlockedSince", -1L);
                SetField(actor, "NoTargetSince", -1L);
            }
        }

        internal void At(long clock, bool decide = false)
        {
            SetField(State, "Now", clock);
            typeof(ExpeditionSimulation).GetProperty(nameof(ExpeditionSimulation.Elapsed))!.SetValue(Sim, clock / 1000000d);
            SetField(Combat, "DecisionAt", decide ? clock : clock + 60000000);
            SetField(Combat, "MotionUntil", clock);
        }

        internal void Put(int id, decimal x, decimal z, decimal? nextX = null, decimal? nextZ = null)
        {
            var motion = Motion(id);
            motion.Anchor = motion.SafeAnchor = motion.Goal = TrialPoint.M(x, z);
            motion.Route = new List<TrialPoint> { motion.Anchor };
            if (nextX.HasValue && nextZ.HasValue)
            {
                motion.Goal = TrialPoint.M(nextX.Value, nextZ.Value);
                motion.Route.Add(motion.Goal);
            }
            motion.Index = 1;
            motion.SegmentUs = 0;
            motion.Reversing = motion.ReplanTail = false;
            motion.Removed = false;
            motion.Search = null;
        }

        internal ExpeditionSpatialAction Commit(int source, int target, ExpeditionActionProfile profile, float power, long started)
        {
            long id = ReadField<long>(Combat, "ActionSequence") + 1;
            SetField(Combat, "ActionSequence", id);
            var action = new ExpeditionSpatialAction(id, source, target, profile, power, started);
            SetField(Actor(source), "Action", action);
            SetField(Actor(source), "Settled", false);
            if (profile == ExpeditionActionProfile.Infusion) HealReady(action.NextEligibleUs);
            else SetField(Actor(source), "Ready", action.NextEligibleUs);
            return action;
        }

        internal void HealReady(long time) => SetField(State, "HealReady", time);
        internal void HeavyDue(long time) => SetField(Combat, "HeavyDue", time);
        internal void Ready(int actor, long time) => SetField(Actor(actor), "Ready", time);
        internal AdvanceResult Until(long end) => Sim.AdvanceMicroseconds(end - Now);
        internal ExpeditionSpatialEvent Resolve(ExpeditionSpatialAction action) => Sim.Events
            .Single(e => e.Kind == "ActionResolved" && e.Spatial?.Action == action).Spatial!;
    }

    private static void SetField(object instance, string name, object? value) => GetField(instance, name).SetValue(instance, value);

    private static ExpeditionSnapshot FirstCombat()
    {
        var sim = Create();
        for (int i = 0; i < 400 && sim.Phase == ExpeditionPhase.March; i++) sim.AdvanceMicroseconds(50000);
        Check(sim.Phase == ExpeditionPhase.Combat, "Entrada activates by rendezvous.");
        return sim.CaptureCheckpoint();
    }

    private static Fight StandardFight(ExpeditionSnapshot input)
    {
        var fight = new Fight(input);
        fight.Put(0, 10, 10);
        fight.Put(1, 9, 11);
        fight.Put(2, 9, 9);
        fight.Put(3, 11.5m, 10);
        fight.Put(4, 12, 12);
        return fight;
    }

    private static void CheckActionBoundaries(ExpeditionSnapshot first)
    {
        var exact = StandardFight(first);
        var hit = exact.Commit(0, 3, ExpeditionActionProfile.Guard, 8, T);
        exact.Until(T + 239999);
        Check(exact.Sim.Enemies[0].Health == 100 && View(exact.Sim).Actors[0].Action == hit, "T01 before impact.");
        var detached = exact.Sim.CaptureCheckpoint();
        var restored = ExpeditionSimulation.RestoreValidated(detached);
        var at = exact.Until(T + 240000);
        var replay = restored.AdvanceMicroseconds(1);
        Check(at.Events.Count == 1 && replay.Events.Count == 1 && EventKey(at.Events[0]) == EventKey(replay.Events[0]) &&
              exact.Resolve(hit).HealthAfter == 92 && View(exact.Sim).Actors[0].ActionSettled &&
              hit.RecoveryEndUs == T + 540000 && hit.NextEligibleUs == T + 1600000, "T01/C01 one confirmed impact at exact time.");
        exact.Until(T + 240001);
        Check(exact.Sim.Enemies[0].Health == 92 && detached.Enemies[0].Health == 100, "T01/C01 detached pre-impact checkpoint.");
        var recovery = ExpeditionSimulation.RestoreValidated(exact.Sim.CaptureCheckpoint());
        Check(recovery.AdvanceMicroseconds(299999).Events.Single(e => e.Kind == "ActionCompleted").Spatial!.Action!.Id == hit.Id,
            "C01 recovery completion survives restore.");

        foreach (var (end, expected) in new[] {(12.1m, "OutOfRange"), (11.6m, "Applied")})
        {
            var moving = StandardFight(first);
            moving.Put(3, 11.5m, 10, end, 10);
            var action = moving.Commit(0, 3, ExpeditionActionProfile.Guard, 8, T);
            moving.Until(action.ImpactAtUs);
            var ev = moving.Resolve(action);
            Check(ev.Reason == expected && ev.HealthAfter == (expected == "Applied" ? 92 : 100) &&
                  ev.SourcePosition!.Value.SamePosition(new TrialRational(TrialPoint.M(10,10))) &&
                  ev.TargetPosition!.Value.SamePosition(new TrialRational(TrialPoint.M(end,10))) &&
                  View(moving.Sim).Actors[0].NextBasicUs == T + 1600000, "T03 authoritative moving target, inclusive exact range and planted source.");
        }

        var captured = StandardFight(first);
        var offense = captured.Commit(0, 3, ExpeditionActionProfile.Guard, captured.Sim.Party[0].Attack, T);
        var hostile = captured.Commit(3, 0, ExpeditionActionProfile.Rat, 17, T);
        captured.Sim.Party[0].GainExperience(CharacterProgression.SpentExperience(6));
        float guardHp = captured.Sim.Party[0].Health;
        captured.Until(T + 240000);
        Check(captured.Resolve(offense).EffectiveAmount == 8 && captured.Sim.Party[0].Attack != 8 &&
              captured.Resolve(hostile).HealthAfter == guardHp - Math.Max(1f, 17f - captured.Sim.Party[0].Defense),
            "T04 committed power and impact-time defense in float.");

        var blocked = StandardFight(first);
        blocked.Put(1, 23.9m, 20.65m);
        blocked.Put(3, 22m, 19.5m, 22m, 19.2m);
        var shot = blocked.Commit(1, 3, ExpeditionActionProfile.Gunner, 18, T);
        blocked.Until(shot.ImpactAtUs);
        var occluded = blocked.Resolve(shot);
        Check(occluded.Reason == "Occluded" && occluded.ObstacleId == "Machine" && occluded.ContactPosition.HasValue &&
              occluded.HealthBefore == occluded.HealthAfter && occluded.PreventedAmount == 0, "T05 first contact with machine.");

        var death = StandardFight(first);
        death.Sim.Enemies[0].Health = 3;
        var kill = death.Commit(0, 3, ExpeditionActionProfile.Guard, 8, T);
        var tie = death.Commit(3, 0, ExpeditionActionProfile.Rat, 17, T);
        death.Until(T + 120000);
        var pending = death.Commit(1, 3, ExpeditionActionProfile.Gunner, 18, T + 120000);
        death.Until(T + 320000);
        Check(death.Resolve(kill).IsLethal && death.Sim.Enemies[1].Health == 90 && death.Sim.Party[0].Health == 180 &&
              Cancelled(death.Sim, pending, "TargetDead") && Cancelled(death.Sim, tie, "SourceDead") &&
              View(death.Sim).Actors[1].Action?.RecoveryEndUs == pending.RecoveryEndUs,
            "T06/T07 cancellation, preserved recovery and ally-first lethal tie.");

        var retreat = StandardFight(first);
        var cancelled = retreat.Commit(0, 3, ExpeditionActionProfile.Guard, 8, T);
        retreat.Sim.Execute(Route(retreat.Sim, RouteAction.Retreat));
        Check(Cancelled(retreat.Sim, cancelled, "Retreat") && retreat.Sim.Rewards.Receipts.Count == 0 &&
              retreat.Sim.AdvanceMicroseconds(1000000).Consumed == 0, "T07 withdrawal cancels once and stays terminal.");
    }

    private static bool Cancelled(ExpeditionSimulation sim, ExpeditionSpatialAction action, string reason) =>
        sim.Events.Count(e => e.Kind == "ActionCancelled" && e.Spatial?.Action == action && e.Spatial.Reason == reason) == 1 &&
        sim.Events.All(e => e.Kind is not ("ActionResolved" or "ActionReleased") || e.Spatial?.Action != action);

    private static void CheckRangedSourceDiesAtImpact(ExpeditionSnapshot fifth)
    {
        const long now = 100000000;
        var fight = ForemanFight(fifth, now);
        fight.Put(4, 55, 12.5m);
        fight.Sim.Enemies[1].Health = 1;
        var guard = fight.Commit(0, 4, ExpeditionActionProfile.Guard, 16, now);
        fight.Until(now + 60000);
        var shot = fight.Commit(4, 0, ExpeditionActionProfile.Drone, 19, now + 60000);
        fight.Until(guard.ImpactAtUs);
        Check(guard.ImpactAtUs == shot.ReleasedAtUs && fight.Resolve(guard).IsLethal && Cancelled(fight.Sim, shot, "SourceDead"),
              "T07/T08 ranged source killed at the exact impact boundary emits only cancellation.");
    }

    private static void CheckCures(ExpeditionSnapshot first)
    {
        var fight = StandardFight(first);
        fight.Sim.Party[0].Health = 100;
        var shot = fight.Commit(1, 3, ExpeditionActionProfile.Gunner, 18, T);
        var heal = fight.Commit(2, 0, ExpeditionActionProfile.Infusion, 42, T);
        fight.Until(T + 120000);
        var release = fight.Sim.Events.Single(e => e.Kind == "ActionReleased");
        Check(release.Spatial!.AtUs == shot.ImpactAtUs && release.Spatial.Action == shot &&
              fight.Resolve(shot).AtUs == shot.ReleasedAtUs && fight.Sim.Party[0].Health == 100,
            "T08 released and resolved together; heal awaits its own boundary.");
        fight.Until(T + 360000);
        Check(fight.Resolve(heal).Action!.ReleasedAtUs == null && fight.Sim.Party[0].Health == 142 && View(fight.Sim).HealReadyAtUs == T + 4000000,
            "T08 infusion without a projectile.");

        var outOfRange = StandardFight(first);
        outOfRange.Put(2, 10, 10);
        outOfRange.Put(0, 15.8m, 10, 16.2m, 10);
        outOfRange.Put(3, 14, 14);
        outOfRange.Sim.Party[0].Health = 100;
        var missed = outOfRange.Commit(2, 0, ExpeditionActionProfile.Infusion, 42, T);
        outOfRange.Until(missed.ImpactAtUs);
        Check(outOfRange.Resolve(missed).Reason == "OutOfRange" && outOfRange.Sim.Party[0].Health == 100 &&
              View(outOfRange.Sim).HealReadyAtUs == missed.NextEligibleUs, "T09 moving patient invalidates the pulse and keeps the cooldown.");

        var dead = StandardFight(first);
        dead.Sim.Party[0].Health = 0;
        var noRevive = dead.Commit(2, 0, ExpeditionActionProfile.Infusion, 42, T);
        dead.Until(noRevive.ImpactAtUs);
        Check(Cancelled(dead.Sim, noRevive, "TargetDead") && dead.Sim.Party[0].Health == 0, "T09 dead patient cancelled.");

        var full = StandardFight(first);
        full.Sim.Party[0].Health = 159;
        var fills = full.Commit(1, 0, ExpeditionActionProfile.Infusion, 42, T);
        var zero = full.Commit(2, 0, ExpeditionActionProfile.Infusion, 42, T);
        full.Until(zero.ImpactAtUs);
        Check(full.Resolve(fills).EffectiveAmount == 21 && full.Resolve(fills).ExcessAmount == 21 &&
              full.Resolve(zero).Reason == "NoMissingHealth" && full.Resolve(zero).EffectiveAmount == 0 &&
              full.Resolve(zero).ExcessAmount == 42 && full.Sim.Party[0].Health == 180,
            "T09/T11 simultaneous cure order, effective health and excess.");

        var priority = StandardFight(first);
        priority.Sim.Party[0].Health = 115;
        priority.Ready(2, T);
        priority.HealReady(T);
        priority.At(T, decide: true);
        priority.Until(T + 200000);
        Check(View(priority.Sim).Actors[2].Action?.Profile == ExpeditionActionProfile.Infusion &&
              View(priority.Sim).Actors[2].NextBasicUs == T, "T10 heal wins ready slot independent of basic cadence.");

        var busy = StandardFight(first);
        busy.Ready(2, T);
        busy.HealReady(T);
        busy.At(T, decide: true);
        busy.Until(T + 200000);
        var basic = View(busy.Sim).Actors[2].Action!;
        Check(basic.Profile == ExpeditionActionProfile.Alchemist, "T10 basic can start with nobody needing a cure.");
        busy.Sim.Party[0].Health = 115;
        busy.Until(basic.RecoveryEndUs - 1);
        Check(View(busy.Sim).Actors[2].Action == basic && busy.Resolve(basic).Reason == "Applied",
            "T10 new wound cannot interrupt the existing primary action.");
        busy.Until(basic.RecoveryEndUs + 400000);
        Check(busy.Sim.Events.Any(e => e.Kind == "ActionStarted" && e.Spatial?.Action?.Profile == ExpeditionActionProfile.Infusion) &&
              View(busy.Sim).Actors[2].NextBasicUs == basic.NextEligibleUs, "T10 healing after recovery keeps basic deadline.");
    }

    private static string EventKey(ExpeditionEvent e)
    {
        var data = e.Spatial;
        return $"{e.Kind}/{e.Actor}/{e.Target}/{e.Amount:R}/{data?.AtUs}/{data?.EncounterId}/" +
            $"{data?.Action?.Id}/{data?.Action?.Profile}/{data?.Reason}/{data?.SourcePosition}/{data?.TargetPosition}/" +
            $"{data?.HealthBefore:R}/{data?.HealthAfter:R}/{data?.PreventedAmount:R}";
    }
}
