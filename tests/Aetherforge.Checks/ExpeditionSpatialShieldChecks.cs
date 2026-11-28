using Aetherforge.Domain;
using Aetherforge.Domain.NavigationTrial;

internal static partial class ExpeditionSpatialChecks
{
    private static ShieldCommand Shield(ExpeditionSimulation sim) => new ShieldCommand(Id(), sim.SessionId, sim.AttemptId);

    private static void CheckShield(ExpeditionSnapshot first, ExpeditionSnapshot fifth)
    {
        foreach (long due in new[] { T + 3999999, T + 4000000 })
        {
            var fight = StandardFight(first);
            var accepted = fight.Sim.TryActivateShield(Shield(fight.Sim));
            Check(accepted.Outcome == CommandOutcome.Applied && accepted.Original!.Shield!.ExpiresAtUs == T + 4000000,
                "T13 exactly four seconds of coverage.");
            fight.Until(due - 240000);
            var hit = fight.Commit(3, 0, ExpeditionActionProfile.Rat, 6, due - 240000);
            fight.Until(due);
            float expectedDamage = due < T + 4000000 ? .35f : 1f;
            Check(fight.Resolve(hit).HealthAfter == 180f - expectedDamage &&
                  fight.Sim.TryActivateShield(Shield(fight.Sim)).Code == ExpeditionCode.Cooldown,
                "T13 semi-open coverage and no extra floor after shield.");
        }

        CheckPublicShieldBoundary(fifth);
        CheckHeavyForecast(fifth);
        const long bossStart = 100000000;
        foreach (long gap in new[] { 12000000L, 12500000L, 15000000L })
        {
            var exact = ForemanFight(fifth, bossStart);
            float mitigation = Math.Max(1f, 31f * 1.8f - exact.Sim.Party[0].Defense) * .35f;
            for (int iteration = 0; iteration < 2; iteration++)
            {
                long start = bossStart + iteration * gap;
                if (iteration > 0) exact.Until(start);
                var heavy = exact.Commit(3, 0, ExpeditionActionProfile.ForemanHeavy, 31f * 1.8f, start);
                long lead = heavy.ImpactAtUs - 600000;
                exact.Until(lead - 1);
                Check(View(exact.Sim).Shield.ActivationSequence == iteration, "T15 no activation before the lead.");
                exact.Until(lead);
                Check(View(exact.Sim).Shield.ActivatedAtUs == lead &&
                      View(exact.Sim).Shield.Origin == TrialShieldOrigin.AutoHeavy, "T15 heavy lead on exact/late recurrence.");
                exact.Until(heavy.ImpactAtUs);
                var resolved = exact.Resolve(heavy);
                Check(resolved.HealthAfter == resolved.HealthBefore - mitigation, "T15 mitigated heavy exactly once.");
            }
        }

        foreach (var (power, offset) in new[] {(120f, 0L), (40f, 0L), (120f, 1L)})
        {
            var reserve = ForemanFight(fifth, bossStart);
            var seed = reserve.Sim.TryActivateShield(Shield(reserve.Sim));
            long start = seed.Original!.Shield!.ReadyAtUs;
            const long healWindup = 360000;
            long healAt = start + offset;
            reserve.Sim.Party[0].Health = 50;
            reserve.HeavyDue(healAt + 5000000);
            reserve.At(healAt - 400000);
            var strike = reserve.Commit(3, 0, ExpeditionActionProfile.Sentry, power, healAt - 400000 + offset);
            if (offset > 0) reserve.At(healAt - 400000 + offset);
            reserve.Until(healAt - healWindup);
            reserve.Commit(2, 0, ExpeditionActionProfile.Infusion, 42, healAt - healWindup);
            reserve.Until(start);
            var status = View(reserve.Sim).Shield;
            if (offset == 1)
                Check(status.ReservedForHeavy && status.ActivationSequence == 1,
                    "T16 strictly earlier cure keeps a ready shield reserved until its boundary.");
            reserve.Until(strike.ImpactAtUs);
            float raw = Math.Max(1f, power - reserve.Sim.Party[0].Defense);
            float expected = power == 120f ? 92f - raw * .35f : 92f - raw;
            status = View(reserve.Sim).Shield;
            Check(reserve.Sim.Party[0].Health == expected &&
                  (power == 120f ? status.ActivationSequence == 2 && status.Origin == TrialShieldOrigin.AutoEmergency
                      : status.ActivationSequence == 1 && status.ReservedForHeavy),
                $"T16 reserve with ordered cure, power={power}, offset={offset}.");
        }
    }

    private static void CheckPublicShieldBoundary(ExpeditionSnapshot fifth)
    {
        // Keep the natural foreman encounter running long enough to observe a
        // real impact after the first cooldown. All clock and action inputs
        // below enter through the public aggregate.
        var sim = ExpeditionSimulation.RestoreValidated(fifth);
        sim.Party[1].Health = sim.Party[2].Health = 0;
        var reference = ExpeditionSimulation.RestoreValidated(sim.CaptureCheckpoint());
        long combatAt = View(sim).SimulationUs;
        var announced = reference.AdvanceMicroseconds(17500000).Events
            .Where(e => e.Kind == "ActionResolved" && e.Target == 0 && e.Spatial?.Reason == "Applied" &&
                        e.Spatial.AtUs > combatAt + TrialEncounter.ShieldCooldownUs)
            .GroupBy(e => e.Spatial!.AtUs).First(group => group.Count() == 1).Single().Spatial!;
        long ready = announced.AtUs;
        sim.AdvanceMicroseconds(ready - TrialEncounter.ShieldCooldownUs - combatAt);
        var seed = sim.TryActivateShield(Shield(sim));
        Check(seed.Outcome == CommandOutcome.Applied && seed.Original!.Shield!.ReadyAtUs == ready, "T14 public cooldown seed.");
        sim.AdvanceMicroseconds(ready - View(sim).SimulationUs - 1);
        Check(View(sim).SimulationUs == ready - 1 && View(sim).Actors.Any(a => !a.ActionSettled &&
              a.Action?.Target == 0 && a.Action.ImpactAtUs == ready),
              "T14 a real guard impact is pending one microsecond before readiness.");
        float damage = Math.Max(1f, announced.RawAmount - sim.Party[0].Defense);
        sim.Party[0].Health = damage * .5f;
        Check(sim.TryActivateShield(Shield(sim)).Code == ExpeditionCode.Cooldown, "T14 immediate command one microsecond early is rejected.");
        var auto = ExpeditionSimulation.RestoreValidated(sim.CaptureCheckpoint());
        auto.AdvanceMicroseconds(1);
        Check(View(auto).Shield.Origin is TrialShieldOrigin.AutoHeavy or TrialShieldOrigin.AutoEmergency &&
              View(auto).Shield.ActivatedAtUs == ready, "T14 control would activate the shield automatically at the same boundary.");

        var scheduled = new ShieldCommand(Id(), sim.SessionId, sim.AttemptId, ready);
        var later = new ShieldCommand(Id(), sim.SessionId, sim.AttemptId, ready);
        var admissionSink = new RejectCheckpoint { ShouldReject = candidate => candidate.View.Spatial!.PendingShieldCommands.Count > 0 };
        var admissionRollback = ExpeditionSimulation.RestoreValidated(sim.CaptureCheckpoint(), admissionSink);
        Check(admissionRollback.TryActivateShield(scheduled).Code == ExpeditionCode.CheckpointFailed &&
              View(admissionRollback).PendingShieldCommands.Count == 0 &&
              admissionRollback.CaptureCheckpoint().Operations.All(receipt => receipt.Command.OperationId != scheduled.OperationId),
              "T14 failed admission leaves neither a pending command nor a receipt.");
        Check(sim.TryActivateShield(scheduled).Outcome == CommandOutcome.Queued &&
              sim.TryActivateShield(later).Outcome == CommandOutcome.Queued, "T14 public scheduling while on cooldown.");
        long revision = sim.StateRevision;
        Check(sim.TryActivateShield(scheduled).Outcome == CommandOutcome.Queued && sim.StateRevision == revision &&
              sim.TryActivateShield(new ShieldCommand(scheduled.OperationId, sim.SessionId, sim.AttemptId, ready + 1)).Code ==
                  ExpeditionCode.OperationConflict,
              "T14 pending admission is idempotent and binds the timestamp.");
        sim.Paused = true;
        var pending = sim.CaptureCheckpoint();
        var retired = ExpeditionSimulation.RestoreValidated(pending);
        retired.Retreat();
        Check(View(retired).PendingShieldCommands.Count == 0, "T14 pending commands belong to the active encounter.");
        var sink = new RejectCheckpoint { ShouldReject = candidate => candidate.View.Spatial!.Shield.ActivationSequence == 2 };
        var restored = ExpeditionSimulation.RestoreValidated(pending, sink);
        Check(restored.AdvanceMicroseconds(1).StopReason == AdvanceStopReason.Paused &&
              View(restored).PendingShieldCommands.Select(c => c.OperationId).SequenceEqual(new[] { scheduled.OperationId, later.OperationId }),
              "T14 checkpoint preserves the pending order during pause.");
        restored.Paused = false;
        var rejected = restored.AdvanceMicroseconds(1);
        Check(rejected.StopReason == AdvanceStopReason.CheckpointFailed && rejected.Consumed == 0 &&
              rejected.ShieldResults.Count == 0 && rejected.Events.Count == 0 &&
              View(restored).PendingShieldCommands.Count == 2 && View(restored).SimulationUs == ready - 1 &&
              restored.Party[0].Health == sim.Party[0].Health,
              "T14 checkpoint rejection rolls back the shield, receipt and same-time impact together.");
        sink.ShouldReject = _ => false;
        var committed = restored.AdvanceDetailed(.000001);
        var shield = committed.ShieldResults[0].Original?.Shield;
        var impact = committed.Events.Single(e => e.Kind == "ActionResolved" && e.Target == 0).Spatial!;
        Check(committed.ShieldResults.Select(r => r.Code).SequenceEqual(new[] { ExpeditionCode.Applied, ExpeditionCode.Cooldown }) &&
              shield?.ActivatedAtUs == ready && shield.ActivationSequence == 2 && shield.Origin == TrialShieldOrigin.Manual &&
              committed.Events.First(e => e.Kind is "ShieldActivated" or "ActionResolved").Kind == "ShieldActivated" &&
              impact.AtUs == ready && impact.HealthAfter == impact.HealthBefore - damage * .35f,
              "T14 first manual command wins before auto and impact at ReadyAt.");
        var replay = restored.TryActivateShield(scheduled);
        Check(replay.Outcome == CommandOutcome.Replay && replay.Original == committed.ShieldResults[0].Original &&
              restored.TryActivateShield(later).Code == ExpeditionCode.BoundaryPassed &&
              View(restored).PendingShieldCommands.Count == 0 && pending.View.Spatial!.PendingShieldCommands.Count == 2,
              "T14 replay preserves the receipt, rejects retroactive scheduling and leaves detached checkpoint intact.");
        Console.WriteLine($"T14 public: ReadyAt=ImpactAt={ready}us, Manual seq={shield!.ActivationSequence}, guard HP {impact.HealthBefore:R}->{impact.HealthAfter:R}.");
    }

    private static void CheckHeavyForecast(ExpeditionSnapshot fifth)
    {
        var fight = ForemanFight(fifth, 105000000);
        Check(fight.Sim.TryActivateShield(Shield(fight.Sim)).Outcome == CommandOutcome.Applied, "T16 seed shield for an overdue heavy.");
        fight.HeavyDue(106000000);
        fight.Until(108500000);
        var status = View(fight.Sim).Shield;
        Check(status.EarliestHeavyImpactUs == 109400000 && status.AtRisk, "T16 overdue heavy cannot forecast an impact in the past.");

        var covered = ForemanFight(fifth, 105000000);
        covered.Sim.TryActivateShield(Shield(covered.Sim));
        covered.Commit(3, 0, ExpeditionActionProfile.ForemanHeavy, 31f * 1.8f, covered.Now);
        covered.HeavyDue(106000000);
        var forecast = View(covered.Sim).Shield;
        Check(forecast.EarliestHeavyImpactUs == 108400000 && !forecast.AtRisk,
            "T16 a covered announcement projects the next slot using both cooldown and recovery.");
        covered.HeavyDue(109000000);
        forecast = View(covered.Sim).Shield;
        Check(forecast.EarliestHeavyImpactUs == 109900000 && forecast.AtRisk,
            "T16 a covered announcement does not hide the next uncovered heavy.");
    }

    private static Fight ForemanFight(ExpeditionSnapshot fifth, long clock)
    {
        var fight = new Fight(fifth, clock);
        fight.HeavyDue(-1);
        fight.Put(0, 55, 14);
        fight.Put(1, 53, 15);
        fight.Put(2, 53, 13);
        fight.Put(3, 56.5m, 14);
        fight.Put(4, 57, 17);
        return fight;
    }

    private static void CheckPatientFallback(ExpeditionSnapshot first, ExpeditionSnapshot fifth)
    {
        var triage = StandardFight(first);
        triage.Put(0, 22m, 19.2m);
        triage.Put(1, 25m, 20.8m);
        triage.Put(2, 23.9m, 20.65m);
        triage.Sim.Party[0].Health = 60;
        triage.Sim.Party[1].Health = 65;
        triage.HealReady(T);
        triage.Ready(2, T);
        triage.Until(T + 999999);
        Check(triage.Sim.Events.All(e => e.Kind != "ActionStarted" || e.Actor != 2), "T12 priority search suppresses the basic.");
        triage.Until(T + 2000000);
        var chosen = triage.Sim.Events.Single(e => e.Kind == "ActionStarted" && e.Actor == 2).Spatial!.Action!;
        Check(chosen.Profile == ExpeditionActionProfile.Infusion && chosen.Target == 1 && chosen.StartedAtUs >= T + 1000000 &&
              triage.Sim.Party[0].Health == 60 && triage.Sim.Party[1].Health == 100,
            "T12 try next reachable patient after an inaccessible one.");

        const long clock = 100000000;
        var threat = ForemanFight(fifth, clock);
        threat.Put(4, 55m, 16m);
        threat.Ready(4, clock);
        SetField(threat.Actor(4), "Swings", 2);
        threat.At(clock, decide: true);
        threat.Until(clock + 700000);
        var announced = threat.Sim.Events.Single(e => e.Kind == "ActionStarted" && e.Actor == 4 && e.Spatial!.AtUs >= clock).Spatial!.Action!;
        Check(announced.Profile == ExpeditionActionProfile.Drone && announced.Target == 1 &&
              View(threat.Sim).Actors[4].AcceptedHostileAttacks == 3, "T12 third accepted drone attack targets the gunner.");
    }
}
