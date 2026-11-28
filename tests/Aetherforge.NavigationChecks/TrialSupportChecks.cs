using Aetherforge.Domain.NavigationTrial;
using System.Reflection;

internal static class TrialSupportChecks
{
    private const int Support = 2, Sentry = TrialEncounter.Sentry;

    internal static object Run(TrialSimulation march, Action<bool, string> check)
    {
        var committed = new TrialEncounter(march);
        Field(committed, "_basicReady").SetValue(committed, 1350000L);
        committed.Advance(1399999);
        var strike = RequireAction(committed, TrialActionKind.AlchemistBasic);
        var root = committed.Position(Support);
        committed.Advance(1);
        check(committed.Hp(0) == 60 && committed.Action(Support)?.Id == strike.Id &&
              committed.Action(Support)?.Target == Sentry && committed.NextInfusionUs == 800000,
            "A new wound during windup does not replace the committed basic");
        var saved = PauseRestore(committed, check);
        var beforeHit = saved.Advance(strike.ImpactUs - saved.TimeUs - 1);
        check(beforeHit.All(i => i.ActionId != strike.Id), "No support release or HP effect before the basic deadline");
        var shot = saved.Advance(1).Single(i => i.ActionId == strike.Id);
        check(shot.ReleasedUs == strike.ImpactUs && shot.AtUs == strike.StartUs + 200000 &&
              shot.EndUs == strike.StartUs + 440000 && shot.Power == 6 && shot.Prevented == 4 && shot.Delta == -2,
            "Basic releases with its damage at +200ms, base 6 less sentry armor 4");
        saved.Advance(strike.EndUs - saved.TimeUs - 1);
        check(saved.Position(Support).SamePosition(root) && saved.Action(Support)?.Id == strike.Id &&
              saved.NextSupportBasicUs == strike.StartUs + 2400000, "Primary remains planted and committed through recovery minus one");
        saved.Advance(1);
        Seek(saved, TrialActionKind.Infusion);
        var heal = RequireAction(saved, TrialActionKind.Infusion);
        check(heal.Target == 0 && heal.StartUs >= strike.EndUs && saved.NextSupportBasicUs == strike.StartUs + 2400000 &&
              saved.NextInfusionUs == heal.StartUs + 4000000, "Priority heal takes the next slot with independent deadlines");
        saved = PauseRestore(saved, check);
        saved.Advance(2500000 - saved.TimeUs);
        committed.Advance(1100000);
        check(saved.Fingerprint == committed.Fingerprint, "Partition and two restores preserve both support actions");

        var tie = Wounded(march, 70, 56, 56);
        Seek(tie, TrialActionKind.Infusion);
        var tieHeal = RequireAction(tie, TrialActionKind.Infusion);
        check(tieHeal.Target == 0 && tie.NextSupportBasicUs == 800000, "Equal health ratios prefer Guard when both abilities are ready");
        var ratio = Wounded(march, 72, 57, 80);
        Seek(ratio, TrialActionKind.Infusion);
        check(RequireAction(ratio, TrialActionKind.Infusion).Target == 1, "Lowest eligible HP ratio wins rather than raw health or slot");
        var threshold = Wounded(march, 72, 58, 80);
        Seek(threshold, TrialActionKind.Infusion);
        check(RequireAction(threshold, TrialActionKind.Infusion).Target == 0, "Exactly 72 percent admits Guard");

        tie.Advance(tieHeal.ImpactUs - tie.TimeUs - 1);
        ((int[])Field(tie, "_hp").GetValue(tie)!)[0] = 100;
        var full = tie.Advance(1).Single(i => i.ActionId == tieHeal.Id);
        check(full.Outcome == "NoMissingHealth" && full.Delta == 0 && full.Power == 42 && !full.ReleasedUs.HasValue &&
              tie.NextInfusionUs == tieHeal.StartUs + 4000000, "A full target yields zero rather than a fictitious heal or refunded cooldown");

        var duringCooldown = new TrialEncounter(march);
        duringCooldown.Advance(3100000);
        ((int[])Field(duringCooldown, "_hp").GetValue(duringCooldown)!)[0] = 60;
        duringCooldown.Advance(100000);
        var secondShot = RequireAction(duringCooldown, TrialActionKind.AlchemistBasic);
        check(secondShot.StartUs == 3200000 && duringCooldown.NextInfusionUs == 5400000,
            "Basic begins on its second deadline despite a wounded ally while infusion recharges");

        var lethal = Wounded(march, 60, 80, 80, lethal: true);
        ((long[])Field(lethal, "_ready").GetValue(lethal)!)[Support] = 1300000;
        Field(lethal, "_basicReady").SetValue(lethal, 2000000L);
        lethal.Advance(1399999);
        var doomedHeal = RequireAction(lethal, TrialActionKind.Infusion);
        var cancelled = lethal.Advance(1).Single(i => i.ActionId == doomedHeal.Id);
        check(cancelled.Cancelled && cancelled.Outcome == "TargetDead" && cancelled.DueUs > cancelled.AtUs &&
              cancelled.Delta == 0 && lethal.Hp(0) == 0, "Death cancels an infusion before its fixed impact");
        lethal.Advance(doomedHeal.EndUs - lethal.TimeUs - 1);
        check(lethal.ActionWasCancelled(Support) && lethal.NextInfusionUs == 5300000, "Cancelled infusion retains recovery and cooldown");

        var basicLimit = CheckBasicRange(march, check);
        var healLimit = CheckHealRange(march, check);
        var fallback = CheckFallback(march, check);
        return new { branch = march.Branch.ToString(), committed = saved.PostTrace, shot, full, cancelled,
            priority = new { tie = tieHeal.Target, ratio = ratio.HealingPatient, threshold = threshold.HealingPatient },
            basicDuringHealCooldown = secondShot, basicLimit, healLimit, fallback };
    }

    private static object CheckBasicRange(TrialSimulation march, Action<bool, string> check)
    {
        var encounter = new TrialEncounter(march);
        Seek(encounter, TrialActionKind.AlchemistBasic);
        var action = RequireAction(encounter, TrialActionKind.AlchemistBasic);
        encounter.Advance(action.ImpactUs - encounter.TimeUs - 1);
        var source = encounter.Position(Support).Rounded;
        var outside = TrialEncounter.Restore(encounter.Checkpoint());
        check(encounter.ObserveSentry(new TrialPoint(source.X + 4500000, source.Z)) &&
              outside.ObserveSentry(new TrialPoint(source.X + 4500001, source.Z)), "Both observed range control poses have clearance");
        var at = encounter.Advance(1).Single(i => i.ActionId == action.Id);
        var beyond = outside.Advance(1).Single(i => i.ActionId == action.Id);
        check(at.Delta == -2 && beyond.Outcome == "OutOfRange" && beyond.Delta == 0 &&
              beyond.ReleasedUs == at.ReleasedUs && outside.NextSupportBasicUs == encounter.NextSupportBasicUs,
            "4.50m inclusive, one micrometre beyond resolves zero at the same release deadline");
        return new { at, beyond };
    }

    private static object CheckFallback(TrialSimulation march, Action<bool, string> check)
    {
        var fixture = march.Checkpoint();
        var positions = new[] { TrialPoint.M(46.6m, 19.45m), TrialPoint.M(50.7m, 20.7m), TrialPoint.M(51, 21.55m) };
        for (int id = 0; id < positions.Length; id++)
        {
            fixture.Actors[id].Anchor = fixture.Actors[id].Goal = positions[id];
            fixture.Actors[id].Heading = TrialPoint.M(1, 0);
        }
        var blocked = Wounded(fixture, 30, 48, 80);
        var ready = (long[])Field(blocked, "_ready").GetValue(blocked)!;
        ready[0] = ready[1] = ready[Sentry] = 5000000;
        check(TrialFirstContact.FirstSightObstruction(march.Grid.Map, blocked.Position(Support), blocked.Position(0)).HasValue &&
              !TrialFirstContact.FirstSightObstruction(march.Grid.Map, blocked.Position(Support), blocked.Position(1)).HasValue,
            "The D/F shoulder blocks the most wounded patient while the second is visible");
        blocked.Advance(799999);
        blocked.PostBudget = 0;
        blocked.Advance(1);
        var reopened = CheckReopenedHealingPost(blocked.Checkpoint(), check);
        blocked.Advance(400000);
        check(blocked.HealingPatient == 0 && blocked.HealingSearchUntilUs == 1800000 &&
              blocked.PostStatus(Support) == "PathPending", "Priority healing owns a frontier with zero expansion budget");
        var replay = PauseRestore(blocked, check);
        replay.Advance(599999);
        check(replay.HealingPatient == 0 && replay.Action(Support) == null && replay.NextSupportBasicUs == 800000,
            "No basic or alternative starts before the one-second search deadline");
        replay.Advance(1);
        check(replay.HealingPatient == 1 && replay.Hold == "" && replay.NextSupportBasicUs == 800000,
            "Exact deadline selects the next eligible patient under the shared budget");
        var occluded = replay.Checkpoint();
        Seek(occluded, TrialActionKind.Infusion);
        var cast = RequireAction(occluded, TrialActionKind.Infusion);
        occluded.Advance(cast.ImpactUs - occluded.TimeUs - 1);
        ObserveStationaryAlly(occluded, 1, TrialPoint.M(45.9m, 19.45m));
        var missed = occluded.Advance(1).Single(i => i.ActionId == cast.Id);
        check(TrialPoint.Length(missed.SourcePosition.Rounded, missed.TargetPosition.Rounded) < 6000000 &&
              missed.Target == 1 && missed.Outcome == "Occluded" && missed.Delta == 0 &&
              occluded.NextInfusionUs == cast.StartUs + 4000000, "A patient within 6m behind a wall resolves zero on the fixed target");
        blocked.Advance(1200000);
        replay.Advance(600000);
        check(blocked.Fingerprint == replay.Fingerprint && replay.Hp(0) == 30 && replay.Hp(1) == 80 &&
              replay.Impacts.Any(i => i.Kind == TrialActionKind.Infusion && i.Target == 1 && i.Delta == 32),
            "Fallback cures the visible patient once and replays identically");
        return new { replay.PostTrace, replay.Impacts, replay.HealingPatient, replay.NextSupportBasicUs, replay.NextInfusionUs, occluded = missed, reopened };
    }

    private static object CheckReopenedHealingPost(TrialEncounter trial, Action<bool, string> check)
    {
        var motion = (TrialSimulation)Field(trial, "_movement").GetValue(trial)!;
        var before = trial.Position(0).Rounded;
        var opened = new TrialPoint(before.X, before.Z - 200000);
        check(motion.Grid.Map.Segment(before, opened), "The guard has a certified segment that can reopen sight");
        motion.PublishPostPath(0, new List<TrialPoint> { before, opened });
        trial.Advance(999999);
        check(trial.Position(0).Rounded.Equals(opened) && trial.PostStatus(Support) == "PathPending" &&
              !TrialFirstContact.FirstSightObstruction(motion.Grid.Map, trial.Position(Support), trial.Position(0)).HasValue,
            "At deadline minus one the guard is visible but the original cure frontier is pending");
        var replay = PauseRestore(trial, check);
        var funded = replay.Checkpoint();
        funded.PostBudget = 512;
        var betweenRounds = replay.Checkpoint();
        Field(betweenRounds, "_healSearchUntil").SetValue(betweenRounds, 1800001L);
        var noLongerWounded = replay.Checkpoint();
        ((int[])Field(noLongerWounded, "_hp").GetValue(noLongerWounded)!)[0] = 73;

        trial.Advance(600001);
        replay.Advance(1);
        check(replay.HealingPatient == 0 && replay.PostStatus(Support) == "Reserved" && replay.HealingSearchUntilUs == -1 &&
              replay.Position(Support).SamePosition(trial.Position(Support)),
            "The deadline reserves the stationary healing post and keeps the guard");
        replay.Advance(600000);
        funded.Advance(600001);
        betweenRounds.Advance(2);
        noLongerWounded.Advance(1);
        var pulse = replay.Impacts.Single(i => i.Source == Support);
        var fundedPulse = funded.Impacts.Single(i => i.Source == Support);
        check(replay.Fingerprint == trial.Fingerprint && pulse.Target == 0 && pulse.Before == 30 && pulse.After == 72 &&
              fundedPulse.Equals(pulse) && replay.Hp(1) == 48 && replay.NextSupportBasicUs == 800000 &&
              !replay.PostTrace.Any(e => e.Contains("HealPostUnavailable patient=0")),
            "Restore, partitions and restored budget all heal the guard exactly once");
        check(noLongerWounded.HealingPatient == 1, "Revalidation excludes a patient that has recovered past 72 percent");
        check(betweenRounds.HealingPatient == 0 && betweenRounds.PostStatus(Support) == "Reserved" &&
              betweenRounds.PostTrace.Any(e => e.StartsWith("1800001:2:Request") && e.Contains("HealPostRevalidated")),
            "A deadline between planning rounds can publish the current post");
        return new { pulse, fundedPulse, replay.PostTrace };
    }

    private static object CheckHealRange(TrialSimulation march, Action<bool, string> check)
    {
        var trial = Wounded(march, 60, 80, 80);
        Seek(trial, TrialActionKind.Infusion);
        var cast = RequireAction(trial, TrialActionKind.Infusion);
        trial.Advance(cast.ImpactUs - trial.TimeUs - 1);
        var source = trial.Position(Support).Rounded;
        var beyond = TrialEncounter.Restore(trial.Checkpoint());
        ObserveStationaryAlly(trial, 0, new TrialPoint(source.X + 6000000, source.Z));
        ObserveStationaryAlly(beyond, 0, new TrialPoint(source.X + 6000001, source.Z));
        var yes = trial.Advance(1).Single(i => i.ActionId == cast.Id);
        var no = beyond.Advance(1).Single(i => i.ActionId == cast.Id);
        check(yes.Delta == 40 && !yes.ReleasedUs.HasValue && yes.AtUs == cast.StartUs + 360000 &&
              no.Outcome == "OutOfRange" && no.Delta == 0 && beyond.NextInfusionUs == trial.NextInfusionUs,
            "6.00m inclusive and one micrometre beyond at the infusion deadline");
        return new { at = yes, beyond = no };
    }

    // Directed observation just before impact, with both endpoints on floor.
    private static void ObserveStationaryAlly(TrialEncounter encounter, int id, TrialPoint position)
    {
        var motion = (TrialSimulation)Field(encounter, "_movement").GetValue(encounter)!;
        if (!motion.Grid.Map.Clear(position)) throw new InvalidOperationException("Observed ally is outside clearance.");
        motion.PublishPostPath(id, new List<TrialPoint> { position });
    }

    private static TrialEncounter Wounded(TrialSimulation march, int guard, int gunner, int support, bool lethal = false)
    {
        var encounter = new TrialEncounter(march, lethal);
        var hp = (int[])Field(encounter, "_hp").GetValue(encounter)!;
        hp[0] = guard;
        hp[1] = gunner;
        hp[2] = support;
        return encounter;
    }

    private static FieldInfo Field(TrialEncounter encounter, string name) =>
        encounter.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static void Seek(TrialEncounter encounter, TrialActionKind kind)
    {
        for (int step = 0; step < 160 && encounter.Action(Support)?.Kind != kind; step++) encounter.Advance(10000);
    }

    private static TrialAction RequireAction(TrialEncounter encounter, TrialActionKind kind) =>
        encounter.Action(Support) is { } action && action.Kind == kind ? action :
            throw new InvalidOperationException($"Expected {kind} at {encounter.TimeUs}: {string.Join(" | ", encounter.PostTrace)}");

    private static TrialEncounter PauseRestore(TrialEncounter encounter, Action<bool, string> check)
    {
        var paused = encounter.Checkpoint();
        paused.Paused = true;
        var restored = TrialEncounter.Restore(paused);
        restored.Advance(7100000);
        check(restored.Fingerprint == paused.Fingerprint, "Pause/restore holds both deadlines, intent and primary");
        restored.Paused = false;
        return restored;
    }
}
