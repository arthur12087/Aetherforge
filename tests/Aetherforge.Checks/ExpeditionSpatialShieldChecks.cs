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

        const long bossStart = 100000000;
        var manual = ForemanFight(fifth, bossStart);
        var initial = manual.Sim.TryActivateShield(Shield(manual.Sim));
        Check(initial.Outcome == CommandOutcome.Applied, "T14 seed manual cooldown.");
        long ready = initial.Original!.Shield!.ReadyAtUs;
        manual.At(ready - 900000);
        var together = manual.Commit(3, 0, ExpeditionActionProfile.ForemanHeavy, 31f * 1.8f, ready - 900000);
        manual.At(ready);
        var command = Shield(manual.Sim);
        var applied = manual.Sim.TryActivateShield(command);
        var restored = ExpeditionSimulation.RestoreValidated(manual.Sim.CaptureCheckpoint());
        Check(applied.Outcome == CommandOutcome.Applied && applied.Original!.Shield!.ActivatedAtUs == ready &&
              restored.TryActivateShield(command).Outcome == CommandOutcome.Replay, "T14 same-time manual receipt survives restore.");
        manual.Until(ready + 1);
        var result = manual.Resolve(together);
        float mitigation = Math.Max(1f, 31f * 1.8f - manual.Sim.Party[0].Defense) * .35f;
        Check(View(manual.Sim).Shield.ActivationSequence == 2 && View(manual.Sim).Shield.Origin == TrialShieldOrigin.Manual &&
              result.HealthAfter == result.HealthBefore - mitigation && result.RawAmount == 31f * 1.8f,
            "T14 manual wins the tie; float heavy mitigation uses committed power.");
        var resumed = restored.AdvanceMicroseconds(1);
        Check(resumed.Events.Select(EventKey).SequenceEqual(manual.Sim.Events.Where(e =>
              e.Kind == "ActionResolved" && e.Spatial?.Action == together).Select(EventKey)), "C01 restored shield protects the same impact.");

        foreach (long gap in new[] { 12000000L, 12500000L, 15000000L })
        {
            var exact = ForemanFight(fifth, bossStart);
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
