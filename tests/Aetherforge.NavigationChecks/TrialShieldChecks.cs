using Aetherforge.Domain.NavigationTrial;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

internal static class TrialShieldChecks
{
    private const int Guard = 0, Gunner = 1, Support = 2, Sentry = TrialEncounter.Sentry;

    internal static object Run(TrialSimulation march, Action<bool, string> check)
    {
        var t13 = CheckT13SemiOpenAndFloor(march, check);
        var t14 = CheckT14SharedCoreAndReplay(march, check);
        var t15 = CheckT15HeavyCadenceAndAutoShield(march, check);
        var t16 = CheckT16ReserveEmergencyAndRisk(march, check);
        CheckT16HealImpactTie(march, check);
        return new { branch = march.Branch.ToString(), t13, t14, t15, t16 };
    }

    private static object CheckT13SemiOpenAndFloor(TrialSimulation march, Action<bool, string> check)
    {
        var baseRun = SilentAllies(march, 500);
        baseRun.ConfigureHostileSchedule(2400000, -1, 500);
        var ready = Ready(baseRun);
        ready[Sentry] = 50000000;
        baseRun.Advance(10000000);
        var open = baseRun.ExecuteShield("op-t13-open");
        check(open.Accepted && open.Outcome == TrialShieldOutcome.Applied &&
              open.ActivatedAtUs == 10000000 && open.ExpiresAtUs == 14000000 && open.ReadyAtUs == 22000000 &&
              baseRun.ShieldActive, $"{march.Branch}/T13: shield opens [10s, 14s) with ReadyAt 22s");

        var hitBeforeExpiry = TrialEncounter.Restore(baseRun.Checkpoint());
        Ready(hitBeforeExpiry)[Sentry] = 13599999; // +400,000 windup => 13,999,999
        hitBeforeExpiry.Advance(3999998);
        check(!hitBeforeExpiry.Impacts.Any(i => i.Source == Sentry) && hitBeforeExpiry.ShieldActive,
            $"{march.Branch}/T13: no impact at 13.999998s");
        hitBeforeExpiry = PauseRestore(hitBeforeExpiry, check);
        var mitigated = hitBeforeExpiry.Advance(1).Single(i => i.Source == Sentry);
        check(mitigated.AtUs == 13999999 && mitigated.Power == 40 && mitigated.Prevented == 26 && mitigated.Delta == -14 &&
              hitBeforeExpiry.ShieldActive, $"{march.Branch}/T13: 13.999999s is inside [10s, 14s) and mitigates 0.35");
        hitBeforeExpiry.Advance(1);
        check(!hitBeforeExpiry.ShieldActive && hitBeforeExpiry.TimeUs == 14000000,
            $"{march.Branch}/T13: expires at exact equality 14.000000s");

        var hitAtExpiry = TrialEncounter.Restore(baseRun.Checkpoint());
        Ready(hitAtExpiry)[Sentry] = 13600000; // +400,000 windup => 14,000,000
        Ready(hitAtExpiry)[Support] = 90000000;
        hitAtExpiry.Advance(3999999);
        check(hitAtExpiry.ShieldActive, $"{march.Branch}/T13: still active at 13.999999s before equality contact");
        hitAtExpiry = PauseRestore(hitAtExpiry, check);
        var unmitigated = hitAtExpiry.Advance(1).Single(i => i.Source == Sentry);
        check(!hitAtExpiry.ShieldActive && unmitigated.AtUs == 14000000 &&
              unmitigated.Prevented == 0 && unmitigated.Delta == -40,
            $"{march.Branch}/T13: 14.000000s is outside [10s, 14s) and applies unmitigated damage");

        var rejectedAt14 = hitAtExpiry.ExecuteShield("op-t13-early-14");
        HpArray(hitAtExpiry)[Guard] = 80;
        Ready(hitAtExpiry)[Sentry] = 21600000; // +400,000 windup => 22,000,000 (non-lethal 40 on 80 HP -> 40 HP > 35%)
        hitAtExpiry.Advance(7999999);
        var rejectedAt21 = hitAtExpiry.ExecuteShield("op-t13-early-21");
        check(rejectedAt14.Outcome == TrialShieldOutcome.Cooldown && rejectedAt21.Outcome == TrialShieldOutcome.Cooldown &&
              hitAtExpiry.ShieldExpiresUs == 14000000 && hitAtExpiry.ShieldReadyUs == 22000000 &&
              hitAtExpiry.ShieldActivationSequence == 1,
            $"{march.Branch}/T13: operations in [14s, 22s) are rejected without extending coverage or cooldown");

        var hitAt22NoActivation = hitAtExpiry.Advance(1).Single(i => i.Source == Sentry);
        check(!hitAtExpiry.ShieldActive && hitAtExpiry.ShieldActivationSequence == 1 &&
              hitAt22NoActivation.AtUs == 22000000 && hitAt22NoActivation.Delta == -40 && hitAt22NoActivation.Prevented == 0,
            $"{march.Branch}/T13: ready shield at 22s does not retroactively protect without activation");

        // Post-defense 0.35 without reapplying floor 1:
        // (a) raw 40 - defense 20 = 20 -> shielded 20 * 0.35 = 7 (prevented 33) vs unshielded 20 (prevented 20)
        // (b) raw 40 - defense 50 -> post-defense floor 1 -> shielded 1 * 0.35 = 0 (no second floor 1!) vs unshielded 1
        var postDefShielded = TrialEncounter.Restore(baseRun.Checkpoint());
        postDefShielded.SetDefense(Guard, 20);
        Ready(postDefShielded)[Sentry] = 13599999;
        var postDefHit = postDefShielded.Advance(3999999).Single(i => i.Source == Sentry);
        check(postDefHit.Delta == -7 && postDefHit.Prevented == 33,
            $"{march.Branch}/T13: defense subtracts before 0.35 multiplier");

        var floorShielded = TrialEncounter.Restore(baseRun.Checkpoint());
        floorShielded.SetDefense(Guard, 50);
        Ready(floorShielded)[Sentry] = 13599999;
        var floorZero = floorShielded.Advance(3999999).Single(i => i.Source == Sentry);

        var floorExpired = TrialEncounter.Restore(baseRun.Checkpoint());
        floorExpired.SetDefense(Guard, 50);
        Ready(floorExpired)[Sentry] = 13600000;
        var floorOne = floorExpired.Advance(4000000).Single(i => i.Source == Sentry);
        check(floorZero.Outcome == "Applied" && floorZero.Delta == 0 && floorZero.Prevented == 40 &&
              floorOne.Outcome == "Applied" && floorOne.Delta == -1 && floorOne.Prevented == 39,
            $"{march.Branch}/T13: floor 1 applies post-defense only and is not reapplied after 0.35 shield");

        return new { open, mitigated, unmitigated, postDefHit, floorZero, floorOne };
    }

    private static object CheckT14SharedCoreAndReplay(TrialSimulation march, Action<bool, string> check)
    {
        var setup = SilentAllies(march, 500);
        setup.ConfigureHostileSchedule(2400000, 21100000, 500);
        Ready(setup)[Sentry] = 21100000; // Heavy starts at 21.10s => ImpactAt = 22.00s
        setup.Advance(10000000);
        check(setup.ExecuteShield("op-t14-seed").Accepted && setup.ShieldReadyUs == 22000000,
            $"{march.Branch}/T14: seed shield sets ReadyAt = 22.00s");
        setup.Advance(11100000); // TimeUs = 21,100,000: Heavy announced (ImpactAt = 22,000,000, lead = 21,400,000 < ReadyAt)
        check(setup.AnnouncedHeavy is { ImpactUs: 22000000, Target: Guard } && setup.ShieldActivationSequence == 1,
            $"{march.Branch}/T14: heavy announced for 22.00s while shield is still cooling down");

        // Control A: Auto-only activates at exact ReadyAt == ImpactAt == 22.00s before impact.
        var autoOnly = TrialEncounter.Restore(setup.Checkpoint());
        autoOnly.Advance(899999);
        check(!autoOnly.ShieldActive && autoOnly.ShieldActivationSequence == 1, $"{march.Branch}/T14: still on cooldown at 21.999999s");
        autoOnly = PauseRestore(autoOnly, check);
        var autoHit = autoOnly.Advance(1).Single(i => i.Source == Sentry);
        check(autoOnly.ShieldActive && autoOnly.ShieldOrigin == TrialShieldOrigin.AutoHeavy &&
              autoOnly.ShieldActivationSequence == 2 && autoOnly.ShieldReadyUs == 34000000 &&
              autoHit.Kind == TrialActionKind.SentryHeavy && autoHit.Delta == -25 && autoHit.Prevented == 47,
            $"{march.Branch}/T14: auto activates at ReadyAt=ImpactAt=22s before settling heavy");

        // Control B: Manual + replay + distinct manual + auto at the exact same T = 22.00s.
        var whole = TrialEncounter.Restore(setup.Checkpoint());
        whole.EnqueueShield(22000000, "op-t14-manual");
        whole.EnqueueShield(22000000, "op-t14-manual");
        whole.EnqueueShield(22000000, "op-t14-second");
        var split = TrialEncounter.Restore(whole.Checkpoint());

        var wholeHit = whole.Advance(900000).Single(i => i.Source == Sentry);
        split.Advance(299999);
        split = PauseRestore(split, check);
        split.Advance(600000);
        split = PauseRestore(split, check);
        var splitHit = split.Advance(1).Single(i => i.Source == Sentry);

        var results = whole.QueuedShieldResults;
        check(whole.Fingerprint == split.Fingerprint && splitHit.Equals(wholeHit),
            $"{march.Branch}/T14: partitioned + restored simultaneous T matches whole advance");
        check(results.Count == 3 &&
              results[0].Outcome == TrialShieldOutcome.Applied && results[0].ActivationSequence == 2 &&
              results[1].Outcome == TrialShieldOutcome.Replay && results[1].ActivationSequence == 2 && results[1].ReadyAtUs == 34000000 &&
              results[2].Outcome == TrialShieldOutcome.Cooldown &&
              whole.ShieldActivationSequence == 2 && whole.ShieldOrigin == TrialShieldOrigin.Manual &&
              whole.ShieldAtUs == 22000000 && whole.ShieldExpiresUs == 26000000 && whole.ShieldReadyUs == 34000000 &&
              wholeHit.Delta == -25 && wholeHit.Prevented == 47,
            $"{march.Branch}/T14: manual wins at T=22s, auto observes active shield without reactivating, replay/second do not mutate");

        // Retry of the same OperationId AFTER ReadyAt (35s > 34s) still returns Replay without consuming a new cooldown.
        Ready(whole)[Sentry] = 90000000;
        Field<long>(whole, "_heavyDueUs", -1);
        whole.Advance(13000000); // TimeUs = 35,000,000
        var lateReplay = whole.ExecuteShield("op-t14-manual");
        check(lateReplay.Outcome == TrialShieldOutcome.Replay && lateReplay.ActivatedAtUs == 22000000 &&
              lateReplay.ReadyAtUs == 34000000 && !whole.ShieldActive && whole.ShieldActivationSequence == 2 &&
              whole.ShieldReadyUs == 34000000,
            $"{march.Branch}/T14: late retry after cooldown returns Replay without starting a new cooldown");

        return new { autoHit, wholeHit, queued = results.Select(r => r.ToString()).ToArray(), lateReplay = lateReplay.ToString() };
    }

    private static object CheckT15HeavyCadenceAndAutoShield(TrialSimulation march, Action<bool, string> check)
    {
        // T15-A: Canonical 12.5s separation (2.5s cadence => heavies at 6.0s and 18.5s, impacts 6.9s and 19.4s, auto 6.3s and 18.8s, ready 18.3s).
        var canonical = SilentAllies(march, 900);
        canonical.ConfigureHostileSchedule(2500000, 6000000, 900);
        Ready(canonical)[Support] = 800000;
        Field<long>(canonical, "_basicReady", 99000000);
        var partitioned = TrialEncounter.Restore(canonical.Checkpoint());

        long[] boundaries = { 5999999, 6000000, 6299999, 6300000, 6899999, 6900000, 10299999, 10300000,
            18299999, 18300000, 18499999, 18500000, 18799999, 18800000, 19399999, 19400000 };
        foreach (long mark in boundaries)
        {
            partitioned.Advance(mark - partitioned.TimeUs);
            if (mark == 6000000)
                check(partitioned.AnnouncedHeavy is { StartUs: 6000000, ImpactUs: 6900000, EndUs: 7400000 } &&
                      partitioned.HeavyDueUs == 18000000 && !partitioned.ShieldActive,
                    $"{march.Branch}/T15-12.5s: heavy 1 announced at 6.0s with next HeavyDue 18.0s");
            if (mark == 6299999) check(!partitioned.ShieldActive, $"{march.Branch}/T15-12.5s: no auto-shield at 6.299999s");
            if (mark == 6300000)
                check(partitioned.ShieldActive && partitioned.ShieldOrigin == TrialShieldOrigin.AutoHeavy &&
                      partitioned.ShieldAtUs == 6300000 && partitioned.ShieldExpiresUs == 10300000 && partitioned.ShieldReadyUs == 18300000,
                    $"{march.Branch}/T15-12.5s: auto-shield fires at 6.3s (ImpactAt - 0.60s)");
            if (mark == 10300000) check(!partitioned.ShieldActive, $"{march.Branch}/T15-12.5s: first auto-shield expires at 10.3s");
            if (mark == 18500000)
                check(partitioned.AnnouncedHeavy is { StartUs: 18500000, ImpactUs: 19400000, EndUs: 19900000 } &&
                      partitioned.HeavyDueUs == 30500000,
                    $"{march.Branch}/T15-12.5s: heavy 2 announced at 18.5s with next HeavyDue 30.5s");
            if (mark == 18800000)
                check(partitioned.ShieldActive && partitioned.ShieldActivationSequence == 2 &&
                      partitioned.ShieldAtUs == 18800000 && partitioned.ShieldExpiresUs == 22800000,
                    $"{march.Branch}/T15-12.5s: second auto-shield fires at 18.8s after 18.3s recharge");
            partitioned = PauseRestore(partitioned, check);
        }
        canonical.Advance(19400000);
        var heavyHits125 = canonical.Impacts.Where(i => i.Kind == TrialActionKind.SentryHeavy).ToArray();
        check(canonical.Fingerprint == partitioned.Fingerprint &&
              heavyHits125.Select(h => (h.StartUs, h.AtUs, h.Delta, h.Prevented)).SequenceEqual(
                  new[] { (6000000L, 6900000L, -25, 47), (18500000L, 19400000L, -25, 47) }),
            $"{march.Branch}/T15-12.5s: 6.9s and 19.4s heavies both mitigated identically across partitions and restores");

        // T15-B: Exact 12.0s separation (heavies at 6.0s and 18.0s => auto-shield 2 at 18.3s == ReadyAt).
        var exact12 = SilentAllies(march, 900);
        exact12.ConfigureHostileSchedule(2000000, 6000000, 900);
        MaxHpArray(exact12)[Guard] = HpArray(exact12)[Guard] = 400;
        Ready(exact12)[Sentry] = 2000000; // 2.0s, 4.0s, 6.0s (heavy 1), 8..16s, 18.0s (heavy 2)
        exact12.Advance(18900000);
        var heavyHits12 = exact12.Impacts.Where(i => i.Kind == TrialActionKind.SentryHeavy).ToArray();
        check(exact12.ShieldActivationSequence == 2 && exact12.ShieldAtUs == 18300000 &&
              heavyHits12.Select(h => (h.StartUs, h.AtUs, h.Delta)).SequenceEqual(
                  new[] { (6000000L, 6900000L, -25), (18000000L, 18900000L, -25) }),
            $"{march.Branch}/T15-12.0s: exact 12s heavy interval aligns second auto-shield with 18.3s recharge");

        // T15-C: Delayed 15.0s separation (heavy 1 at 6.0s, out-of-range across 18.0s..21.0s => single heavy on return, no burst).
        var delayed15 = SilentAllies(march, 900);
        delayed15.ConfigureHostileSchedule(2500000, 6000000, 900);
        MaxHpArray(delayed15)[Guard] = HpArray(delayed15)[Guard] = 400;
        Ready(delayed15)[Sentry] = 6000000;
        var sentryOrigin = delayed15.Post(Sentry);
        var sentryFar = TrialPoint.M(60, 24);
        delayed15.Advance(17500000); // Heavy 1 finished at 7.40s (HeavyDue = 18.0s), basics in between
        check(delayed15.Impacts.Count(i => i.Kind == TrialActionKind.SentryHeavy) == 1 &&
              delayed15.ObserveSentry(sentryFar), $"{march.Branch}/T15-15s: sentry leaves reach before 18.0s HeavyDue");
        delayed15.Advance(3500000); // TimeUs = 21.00s (15.0s after Heavy 1 start, 3.0s overdue, < 8s NoPathHold)
        check(delayed15.Hold == "" && delayed15.Impacts.Count(i => i.Kind == TrialActionKind.SentryHeavy) == 1,
            $"{march.Branch}/T15-15s: out-of-range sentry cannot start overdue heavy");
        check(delayed15.ObserveSentry(sentryOrigin), $"{march.Branch}/T15-15s: sentry returns to reach at 21.00s");
        delayed15.Advance(300000); // Next 100ms decision aims and starts Heavy 2
        long secondStart = delayed15.AnnouncedHeavy?.StartUs ?? -1;
        check(secondStart >= 21000000 && delayed15.HeavyDueUs == secondStart + 12000000,
            $"{march.Branch}/T15-15s: next HeavyDue is start + 12s rather than 18s + 12s");
        delayed15.Advance(3800000); // Past Heavy 2 impact AND next 2.5s basic!
        var afterDelay = delayed15.Impacts.Where(i => i.Source == Sentry && i.StartUs >= 21000000).ToArray();
        check(afterDelay.Length >= 2 && afterDelay[0].Kind == TrialActionKind.SentryHeavy && afterDelay[0].Delta == -25 &&
              afterDelay[1].Kind == TrialActionKind.SentryStrike,
            $"{march.Branch}/T15-15s: delayed heavy resolves once and is followed by a basic, never a burst");

        // Already-covered conservation: manual at 6.0s [6.0s, 10.0s) covers 6.9s heavy without second activation at 6.3s.
        var covered = SilentAllies(march, 900);
        covered.ConfigureHostileSchedule(2500000, 6000000, 900);
        MaxHpArray(covered)[Guard] = HpArray(covered)[Guard] = 400;
        Ready(covered)[Sentry] = 6000000;
        covered.Advance(6000000);
        check(covered.ExecuteShield("op-t15-precover").Accepted, $"{march.Branch}/T15: manual shield at 6.0s accepted");
        covered.Advance(1000000);
        check(covered.ShieldActivationSequence == 1 && covered.ShieldOrigin == TrialShieldOrigin.Manual &&
              covered.Impacts.Single(i => i.Kind == TrialActionKind.SentryHeavy).Delta == -25,
            $"{march.Branch}/T15: already-covered heavy conserves shield without reactivating");

        return new
        {
            canonical = heavyHits125.Select(h => new { h.StartUs, h.AtUs, h.Delta, h.Prevented }).ToArray(),
            exact12 = heavyHits12.Select(h => new { h.StartUs, h.AtUs, h.Delta }).ToArray(),
            delayedSecondStart = secondStart,
            delayedNextHeavyDue = secondStart + 12000000
        };
    }

    private static object CheckT16ReserveEmergencyAndRisk(TrialSimulation march, Action<bool, string> check)
    {
        // T16-A: Reserve boundary at earliestHeavyImpact == TimeUs + 12,600,000 vs + 12,600,001.
        // At TimeUs = 1,000,000, HeavyDue = 12,700,000 => earliestHeavyImpact = 13,600,000 == 1,000,000 + 12,600,000 (reserved).
        // HeavyDue = 12,700,001 => earliestHeavyImpact = 13,600,001 > 1,000,000 + 12,600,000 (not reserved -> HP<=35% uses shield).
        var reservedAtLimit = SilentAllies(march, 500);
        reservedAtLimit.ConfigureHostileSchedule(2400000, 12700000, 500);
        Ready(reservedAtLimit)[Sentry] = 50000000;
        reservedAtLimit.Advance(999999);
        HpArray(reservedAtLimit)[Guard] = 35;
        reservedAtLimit.Advance(1);
        check(reservedAtLimit.EarliestHeavyImpactUs == 13600000 && reservedAtLimit.ShieldReservedForHeavy &&
              !reservedAtLimit.ShieldActive && reservedAtLimit.ShieldActivationSequence == 0 &&
              reservedAtLimit.ShieldAvailabilityReason == "ReservedForHeavy(13600000)",
            $"{march.Branch}/T16-A: Guard at 35% HP holds shield when heavy is predicted at exact now + 12.60s");

        var beyondLimit = SilentAllies(march, 500);
        beyondLimit.ConfigureHostileSchedule(2400000, 12700001, 500);
        Ready(beyondLimit)[Sentry] = 50000000;
        beyondLimit.Advance(999999);
        HpArray(beyondLimit)[Guard] = 35;
        beyondLimit.Advance(1);
        check(beyondLimit.ShieldActive && beyondLimit.ShieldOrigin == TrialShieldOrigin.AutoEmergency &&
              beyondLimit.ShieldActivationSequence == 1 && !beyondLimit.ShieldAtRisk,
            $"{march.Branch}/T16-A: Guard at 35% HP spends shield when heavy is beyond now + 12.60s");

        // T16-B1: Scheduled heal BEFORE predicted lethal (heal at 1.76s < lethal 40 dmg on 30 HP Guard at 1.80s) -> keeps reserve!
        var savedByStartedHeal = SilentAllies(march, 500);
        HpArray(savedByStartedHeal)[Guard] = 30;
        Ready(savedByStartedHeal)[Support] = 1400000; // Infusion starts at 1.40s => ImpactUs = 1.76s
        Ready(savedByStartedHeal)[Sentry] = 1400000;  // Strike starts at 1.40s => ImpactUs = 1.80s (> 1.76s)
        Field<long>(savedByStartedHeal, "_basicReady", 90000000);
        savedByStartedHeal.Advance(1400000);
        check(savedByStartedHeal.Action(Support) is { Kind: TrialActionKind.Infusion, ImpactUs: 1760000 } &&
              savedByStartedHeal.Action(Sentry) is { Kind: TrialActionKind.SentryStrike, ImpactUs: 1800000 } &&
              !savedByStartedHeal.ShieldActive && savedByStartedHeal.ShieldReservedForHeavy &&
              savedByStartedHeal.ShieldActivationSequence == 0,
            $"{march.Branch}/T16-B1: already-started heal arriving before lethal strike preserves heavy reserve");
        savedByStartedHeal = PauseRestore(savedByStartedHeal, check);
        savedByStartedHeal.Advance(400000);
        check(savedByStartedHeal.Hp(Guard) == 32 && savedByStartedHeal.ShieldActivationSequence == 0 &&
              !savedByStartedHeal.ShieldAtRisk,
            $"{march.Branch}/T16-B1: Guard survives 30->72->32 HP without breaking reserve");

        // T16-B2: Started heal AFTER predicted lethal (strike due 1.80s < started heal due 1.86s) -> breaks reserve and flags risk!
        var healTooLate = SilentAllies(march, 500);
        HpArray(healTooLate)[Guard] = 65; // <= 72% so support targets Guard, > 40 so 1.40s strike isn't lethal yet
        Ready(healTooLate)[Sentry] = 1400000;  // Strike starts at 1.40s => ImpactUs = 1.80s
        Ready(healTooLate)[Support] = 1500000; // Infusion starts at 1.50s => ImpactUs = 1.86s (> 1.80s)
        Field<long>(healTooLate, "_basicReady", 90000000);
        healTooLate.Advance(1500000);
        check(healTooLate.Action(Support) is { Kind: TrialActionKind.Infusion, ImpactUs: 1860000 } &&
              healTooLate.Action(Sentry) is { Kind: TrialActionKind.SentryStrike, ImpactUs: 1800000 } &&
              !healTooLate.ShieldActive,
            $"{march.Branch}/T16-B2: both strike (1.80s) and later heal (1.86s) are in windup");
        HpArray(healTooLate)[Guard] = 30;
        healTooLate.Advance(100000); // 1.60s boundary: 1.80s strike is now lethal before 1.86s heal
        check(healTooLate.ShieldActive && healTooLate.ShieldOrigin == TrialShieldOrigin.AutoEmergency &&
              healTooLate.ShieldActivationSequence == 1 && healTooLate.ShieldAtRisk,
            $"{march.Branch}/T16-B2: lethal damage before an already-started heal breaks reserve and exposes risk");
        healTooLate.Advance(260000);
        check(healTooLate.Hp(Guard) == 58 && healTooLate.ShieldAtRisk,
            $"{march.Branch}/T16-B2: emergency shield saves Guard (30->16->58 HP) while keeping heavy risk active");

        // T16-B3: Infusion is off cooldown (_ready <= now) at 1.40s, but Alchemist is busy in basic recovery until 1.54s (heal NOT started).
        // Must NOT invent a future unstarted heal -> breaks reserve at 1.40s!
        var unstartedHeal = SilentAllies(march, 500);
        Ready(unstartedHeal)[Support] = 800000;
        Field<long>(unstartedHeal, "_basicReady", 1100000);
        Ready(unstartedHeal)[Sentry] = 1400000;
        unstartedHeal.Advance(1100000); // Alchemist starts basic (1.10s..1.54s) while Guard is still full
        check(unstartedHeal.Action(Support) is { Kind: TrialActionKind.AlchemistBasic, EndUs: 1540000 },
            $"{march.Branch}/T16-B3: support is mid-basic when Guard becomes endangered");
        HpArray(unstartedHeal)[Guard] = 30;
        unstartedHeal.Advance(300000); // 1.40s: Sentry announces lethal strike (Impact 1.80s); heal is ready (0.80s) but NOT started!
        check(unstartedHeal.NextInfusionUs <= unstartedHeal.TimeUs &&
              unstartedHeal.ShieldActive && unstartedHeal.ShieldOrigin == TrialShieldOrigin.AutoEmergency &&
              unstartedHeal.ShieldAtRisk,
            $"{march.Branch}/T16-B3: scheduler does not invent an unstarted heal even when infusion cooldown is ready");

        // T16-C: Manual activation consumes reserved shield, exposes risk, and leaves subsequent heavy unmitigated without reducing cooldown.
        var manualBreak = SilentAllies(march, 500);
        manualBreak.ConfigureHostileSchedule(2500000, 6000000, 500);
        Ready(manualBreak)[Sentry] = 6000000;
        manualBreak.Advance(2000000);
        check(manualBreak.ShieldReservedForHeavy && !manualBreak.ShieldAtRisk, $"{march.Branch}/T16-C: initially reserved");
        var manualCmd = manualBreak.ExecuteShield("op-t16-manual-break");
        check(manualCmd.Accepted && manualBreak.ShieldAtRisk && manualBreak.ShieldReadyUs == 14000000 &&
              manualBreak.EarliestHeavyImpactUs == 6900000,
            $"{march.Branch}/T16-C: manual command overrides reserve and immediately exposes uncovered heavy risk");
        manualBreak = PauseRestore(manualBreak, check);
        manualBreak.Advance(4900000); // TimeUs = 6.90s: shield expired at 6.00s, ReadyAt = 14.00s -> Heavy hits unmitigated!
        var uncoveredHit = manualBreak.Impacts.Single(i => i.Kind == TrialActionKind.SentryHeavy);
        check(!manualBreak.ShieldActive && manualBreak.ShieldActivationSequence == 1 &&
              manualBreak.ShieldReadyUs == 14000000 && uncoveredHit.Delta == -72 && uncoveredHit.Prevented == 0,
            $"{march.Branch}/T16-C: uncovered heavy deals full 72 damage without secret cooldown reduction");

        return new
        {
            reservedReason = reservedAtLimit.ShieldAvailabilityReason,
            savedByStartedHealHp = savedByStartedHeal.Hp(Guard),
            healTooLateRisk = healTooLate.ShieldAtRisk,
            unstartedHealBrokeReserve = unstartedHeal.ShieldOrigin.ToString(),
            manualUncoveredHeavy = new { uncoveredHit.AtUs, uncoveredHit.Delta, uncoveredHit.Prevented, manualBreak.ShieldReadyUs }
        };
    }

    private static void CheckT16HealImpactTie(TrialSimulation march, Action<bool, string> check)
    {
        const long healImpact = 12160000;

        var lethalTie = SetUp(lethal: true, guardHp: 50, manualAt: 160000, strikeDelay: 0);
        var split = TrialEncounter.Restore(lethalTie.Checkpoint());
        lethalTie.Advance(healImpact - lethalTie.TimeUs);
        split.Advance(healImpact - split.TimeUs - 1);
        split = PauseRestore(split, check);
        split.Advance(1);
        check(lethalTie.Fingerprint == split.Fingerprint,
            $"{march.Branch}/T16: partition and pause/restore reproduce the lethal tie");
        check(lethalTie.ShieldAtUs == healImpact && lethalTie.ShieldOrigin == TrialShieldOrigin.AutoEmergency &&
              lethalTie.ShieldActivationSequence == 2 && lethalTie.Hp(Guard) == 50 &&
              lethalTie.Impacts.Select(i => (i.Kind, i.AtUs, i.Delta)).SequenceEqual(new[]
              {
                  (TrialActionKind.Infusion, healImpact, 42),
                  (TrialActionKind.SentryStrike, healImpact, -42)
              }),
            $"{march.Branch}/T16: insufficient same-time heal breaks reserve at ReadyAt and Guard survives 50->92->50 HP");

        var sufficientTie = SetUp(lethal: false, guardHp: 30, manualAt: 160000, strikeDelay: 0);
        sufficientTie.Advance(healImpact - sufficientTie.TimeUs);
        check(sufficientTie.Hp(Guard) == 32 && sufficientTie.ShieldActivationSequence == 1 && sufficientTie.ShieldReservedForHeavy,
            $"{march.Branch}/T16: sufficient same-time heal preserves reserve and Guard survives 30->72->32 HP");

        var earlierHeal = SetUp(lethal: true, guardHp: 50, manualAt: 159999, strikeDelay: 1);
        earlierHeal.Advance(healImpact - earlierHeal.TimeUs - 1);
        check(earlierHeal.ShieldReadyUs == earlierHeal.TimeUs && earlierHeal.ShieldReservedForHeavy &&
              earlierHeal.ShieldActivationSequence == 1 && earlierHeal.Hp(Guard) == 50,
            $"{march.Branch}/T16: ready shield stays reserved until the strictly earlier heal resolves");
        earlierHeal.Advance(2);
        check(earlierHeal.ShieldAtUs == healImpact && earlierHeal.ShieldOrigin == TrialShieldOrigin.AutoEmergency &&
              earlierHeal.Hp(Guard) == 50,
            $"{march.Branch}/T16: earlier heal boundary reevaluates the remaining lethal strike");

        TrialEncounter SetUp(bool lethal, int guardHp, long manualAt, long strikeDelay)
        {
            var encounter = SilentAllies(march, 900, lethal);
            encounter.ConfigureHostileSchedule(2400000, 18000000, 900);
            encounter.Advance(manualAt);
            check(encounter.ExecuteShield("op-t16-heal-boundary").Accepted, $"{march.Branch}/T16: seed shield cooldown");
            HpArray(encounter)[Guard] = guardHp;
            Ready(encounter)[Support] = healImpact - 360000;
            Ready(encounter)[Sentry] = healImpact + strikeDelay - 400000;
            return encounter;
        }
    }

    private static TrialEncounter SilentAllies(TrialSimulation march, int sentryHp, bool lethalSentry = false)
    {
        var encounter = new TrialEncounter(march, lethalSentry);
        encounter.ConfigureHostileSchedule(2400000, 6000000, sentryHp);
        var ready = Ready(encounter);
        ready[Guard] = ready[Gunner] = ready[Support] = 95000000;
        Field<long>(encounter, "_basicReady", 95000000);
        return encounter;
    }

    private static int[] MaxHpArray(TrialEncounter encounter) =>
        (int[])typeof(TrialEncounter).GetField("_maximum", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(encounter)!;

    private static long[] Ready(TrialEncounter encounter) =>
        (long[])typeof(TrialEncounter).GetField("_ready", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(encounter)!;

    private static int[] HpArray(TrialEncounter encounter) =>
        (int[])typeof(TrialEncounter).GetField("_hp", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(encounter)!;

    private static void Field<T>(TrialEncounter encounter, string name, T value) =>
        typeof(TrialEncounter).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(encounter, value);

    private static TrialEncounter PauseRestore(TrialEncounter encounter, Action<bool, string> check)
    {
        var paused = encounter.Checkpoint();
        paused.Paused = true;
        string frozen = paused.Fingerprint;
        var restored = TrialEncounter.Restore(paused);
        restored.Advance(4321987);
        check(restored.Fingerprint == frozen, "Pause/restore preserves heavy, shield, receipts and reserve state");
        restored.Paused = false;
        return restored;
    }
}
