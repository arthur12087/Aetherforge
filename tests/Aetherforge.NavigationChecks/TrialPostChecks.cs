using System.Diagnostics;
using Aetherforge.Domain.NavigationTrial;

internal static class TrialPostChecks
{
    internal static object Run(TrialSimulation march, Action<bool, string> check)
    {
        var encounter = new TrialEncounter(march);
        var replay = encounter.Checkpoint();
        var frames = new List<double>();
        var checkpoints = new Dictionary<string, double>();
        var contacts = new List<TrialImpact>();
        var arrivals = Enumerable.Range(0, 3).Select(encounter.Position).ToArray();
        var moved = new bool[3];
        var watch = new Stopwatch();
        for (int tick = 1; tick <= 410 && !encounter.Finished; tick++)
        {
            var planted = Enumerable.Range(0, 3).Select(id => (encounter.Position(id), encounter.Action(id))).ToArray();
            watch.Restart();
            encounter.Advance(50000);
            frames.Add(watch.Elapsed.TotalMilliseconds);
            replay.Advance(17171);
            replay.Advance(32829);
            check(encounter.Fingerprint == replay.Fingerprint, $"N03 partition replay {march.Branch}/{encounter.TimeUs}");
            for (int id = 0; id < 3; id++)
            {
                moved[id] |= !encounter.Position(id).Equals(arrivals[id]);
                if (planted[id].Item2 is TrialAction current && encounter.TimeUs <= current.EndUs)
                    check(encounter.Position(id).Equals(planted[id].Item1), "Windup and recovery plant the root");
            }
            if (encounter.PostStatus(0) == "Reserved" && encounter.Action(0) == null && !checkpoints.ContainsKey("turning"))
            {
                watch.Restart();
                replay = PauseRestore(replay, check);
                checkpoints.Add("turning", watch.Elapsed.TotalMilliseconds);
            }
            if (encounter.Action(0) is { } active && encounter.TimeUs < active.ImpactUs && !checkpoints.ContainsKey("windup"))
            {
                watch.Restart();
                replay = PauseRestore(replay, check);
                checkpoints.Add("windup", watch.Elapsed.TotalMilliseconds);
                contacts.Add(CheckImpactBoundary(replay, active, false, check));
                contacts.Add(CheckImpactBoundary(replay, active, true, check));
            }
        }

        check(moved.All(yes => yes) && encounter.Won && encounter.Finished,
            $"All three leave march for combat posts and finish: {string.Join(" | ", encounter.PostTrace)}");
        check(encounter.PostTrace.Where(e => e.Contains(":Reserve ")).Take(3).Select(e => e.Split(':')[1])
            .SequenceEqual(new[] { "0", "1", "2" }), "Reserve in role order");
        check(encounter.PostTrace.Any(e => e.Contains("Occupied=")), "Occupied candidates rejected");
        check(encounter.Impacts.Any(i => i.Kind == TrialActionKind.Infusion && i.After > i.Before) &&
              encounter.Impacts.Any(i => i.Kind == TrialActionKind.SentryHeavy && i.Prevented == 47 && i.Before - i.After == 25) &&
              encounter.ShieldOrigin == TrialShieldOrigin.AutoHeavy && encounter.ShieldActivationSequence == 1,
              "Infusion, announced heavy and automatic shield affect authoritative impacts");
        check(checkpoints.Count == 2 && encounter.PeakPostExpansions <= 512, "Both checkpoints and shared budget exercised");
        var lethal = new TrialEncounter(march, true);
        lethal.Advance(21000000);
        long death = lethal.Impacts.First(i => i.Target == 0 && i.After == 0).AtUs;
        check(lethal.Won && lethal.Finished && lethal.Hp(0) == 0 &&
              lethal.ShieldOrigin == TrialShieldOrigin.AutoEmergency &&
              !lethal.Impacts.Any(i => i.AtUs >= death && (i.Source == 0 || i.Kind == TrialActionKind.Infusion && i.Target == 0)),
              "Death removes the guard and prevents resurrection");
        var firstShot = encounter.Impacts.First(i => i.Source == 1);
        var turn = new TrialEncounter(march);
        long startsAt = firstShot.AtUs - 120000;
        turn.Advance(startsAt - 1);
        check(turn.Action(1) == null, "Shot remains idle one microsecond before achieving alignment");
        turn = TrialEncounter.Restore(turn.Checkpoint());
        turn.Advance(1);
        check(turn.Action(1)?.StartUs == startsAt &&
              turn.PostTrace.Any(e => e.StartsWith($"{startsAt}:1:Start Ranged") && e.Contains("error=15000")),
              "First shot begins at the confirmed alignment boundary");
        var noPathRecovery = CheckNoPathRecovery(march, check);
        var supportAgenda = TrialSupportChecks.Run(march, check);
        var heavyAndShield = TrialShieldChecks.Run(march, check);
        object? directed = null;
        if (march.Branch == TrialBranch.North)
        {
            CheckTurn(check);
            directed = new
            {
                search = CheckSearch(march, check),
                commitment = CheckCommitment(march, check),
                occupied = CheckOccupied(march, check),
                occlusion = CheckOcclusion(march, check),
                impactBatches = TrialImpactChecks.Run(march, check)
            };
        }
        frames.Sort();
        return new
        {
            branch = march.Branch.ToString(),
            encounter.PostTrace,
            encounter.Impacts,
            encounter.PeakPostExpansions,
            encounter.TotalPostExpansions,
            encounter.TimeUs,
            checkpoints,
            firstShotStartsUs = startsAt,
            contacts,
            noPathRecovery,
            supportAgenda,
            heavyAndShield,
            directed,
            advanceMs = new { count = frames.Count, p95 = frames[(int)(.95 * frames.Count)], peak = frames.Last() }
        };
    }

    private static TrialEncounter PauseRestore(TrialEncounter sample, Action<bool, string> check)
    {
        sample.Paused = true;
        var frozen = sample.Fingerprint;
        var restored = TrialEncounter.Restore(sample.Checkpoint());
        restored.Advance(9300000);
        check(restored.Fingerprint == frozen, "Paused restore freezes heading, post search, action and events");
        restored.Paused = false;
        return restored;
    }

    private static TrialImpact CheckImpactBoundary(TrialEncounter sample, TrialAction action, bool displaced, Action<bool, string> check)
    {
        var copy = TrialEncounter.Restore(sample.Checkpoint());
        var root = copy.Position(0);
        if (displaced)
        {
            var target = copy.Post(action.Target);
            check(copy.ObserveSentry(new TrialPoint(target.X + 3100000, target.Z)), "Legal displacement during windup");
            check(copy.Action(0)?.Target == action.Target, "Windup keeps the chosen target");
        }
        copy.Advance(action.ImpactUs - copy.TimeUs - 1);
        check(copy.Impacts.All(i => i.Source != 0), "No guard effect one microsecond before contact");
        int before = copy.Hp(action.Target);
        copy = TrialEncounter.Restore(copy.Checkpoint());
        copy.Advance(1);
        var impact = copy.Impacts.Single(i => i.Source == 0);
        check(copy.Position(0).Equals(root) && impact.Target == action.Target && impact.AtUs == action.ImpactUs &&
              impact.After == before - (displaced ? 0 : 22) && impact.Outcome == (displaced ? "OutOfRange" : "Applied"),
              "Exactly one resolution revalidates the fixed target at contact");
        copy.Advance(1);
        check(copy.Impacts.Count(i => i.Source == 0) == 1, "Resolution is not repeated after checkpoint");
        return impact;
    }

    private static void CheckTurn(Action<bool, string> check)
    {
        check(TrialYaw.AlignInUs(TrialYaw.Exact(14999), 0, TrialYaw.MarchRate) == 0 &&
              TrialYaw.AlignInUs(TrialYaw.Exact(15000), 0, TrialYaw.MarchRate) == 0 &&
              TrialYaw.AlignInUs(TrialYaw.Exact(15001), 0, TrialYaw.MarchRate) == 2, "15 degree boundary");
        long start = TrialYaw.Exact(15001);
        check(TrialYaw.Error(TrialYaw.Turn(start, 0, TrialYaw.MarchRate, 1), 0) == 15001 &&
              TrialYaw.Error(TrialYaw.Turn(start, 0, TrialYaw.MarchRate, 2), 0) == 15000, "Exact turn threshold microsecond");
        check(TrialYaw.Millidegrees(TrialYaw.Turn(0, 180000, TrialYaw.MarchRate, 100000)) == 36000 &&
              TrialYaw.Millidegrees(TrialYaw.Turn(0, 180000, TrialYaw.PreparationRate, 100000)) == 54000 &&
              TrialYaw.Millidegrees(TrialYaw.Turn(TrialYaw.Exact(350000), 10000, TrialYaw.MarchRate, 10000)) == 353600,
              "Positive antipode tie, shortest wrap and two speed caps");
        foreach (int angle in Enumerable.Range(0, 12).Select(i => 30000 * i))
        {
            var origin = TrialPoint.M(11, 13);
            var point = TrialYaw.Ring(origin, 6000000, angle);
            check(TrialYaw.Bearing(new TrialRational(origin), new TrialRational(point)) == angle, "CORDIC ring/bearing references");
        }
    }

    private static object CheckSearch(TrialSimulation march, Action<bool, string> check)
    {
        var pending = new TrialEncounter(march) { PostBudget = 0 };
        pending.Advance(100001);
        check(pending.PostStatus(0) == "PathPending" && pending.PeakPostExpansions == 0, "Unspent frontier stays Pending");
        var replay = PauseRestore(pending.Checkpoint(), check);
        pending.Advance(1899998);
        check(pending.Hold == "" && pending.PostStatus(0) == "PathPending", "Queue stays Pending before the deadline");
        pending.Advance(1);
        check(pending.Hold == "NavigationBudgetExceeded", "Two seconds of Pending yields diagnostic Hold");
        replay.PostBudget = 512;
        var whole = TrialEncounter.Restore(replay.Checkpoint());
        whole.Advance(1000000);
        replay.Advance(191111);
        replay.Advance(808889);
        check(replay.PeakPostExpansions > 0 && replay.Fingerprint == whole.Fingerprint &&
              replay.PostStatus(0) == "Reserved", "Restored frontier spends budget and publishes the same post");
        return new
        {
            pending.Hold,
            holdAtUs = pending.TimeUs,
            replay.PeakPostExpansions,
            replay.TotalPostExpansions,
            replay.PostTrace
        };
    }

    private static object CheckNoPathRecovery(TrialSimulation march, Action<bool, string> check)
    {
        var closed = TrialPoint.M(58.25m, 14);
        var reopened = TrialPoint.M(57.76m, 14);
        var sample = new TrialEncounter(march);
        var control = new TrialEncounter(march);
        check(sample.ObserveSentry(closed) && control.ObserveSentry(reopened), "Both sentry poses are valid");
        sample.Advance(1);
        control.Advance(1);
        check(sample.PostStatus(0) == "NoPath" && control.PostStatus(0) == "Reserved", "Establish NoPath and the viable control");
        long failedRequest = sample.PostRequest(0);
        check(sample.ObserveSentry(reopened), "The same sentry moves 0.49 m after NoPath");
        var continuous = sample.Checkpoint();
        var budgeted = sample.Checkpoint();
        sample.Advance(99998);
        check(sample.PostRequest(0) == failedRequest, "NoPath waits for the next planning round");
        sample = PauseRestore(sample, check);
        sample.Advance(1);
        check(sample.PostRequest(0) == failedRequest + 1 && sample.PostStatus(0) == "Reserved" &&
              sample.Post(0).Equals(control.Post(0)) &&
              sample.PostTrace.Any(e => e.StartsWith("100000:0:Request 2 NoPathInputsChanged")),
              "Reopened geometry reserves the same post as the control on the first planning round");
        sample.Advance(17011);
        sample.Advance(2082990);
        continuous.Advance(2200000);
        check(sample.Fingerprint == continuous.Fingerprint && sample.PostStatus(0) == "Reserved" &&
              sample.Hold == "", $"A reopened post survives partition and restore: {string.Join(" | ", sample.PostTrace)}");
        sample.Advance(1000000);
        check(sample.Position(0).SamePosition(new TrialRational(control.Post(0))) &&
              sample.Impacts.Any(i => i.Source == 0 && i.After < i.Before),
              "The guard reaches the reopened post and attacks from it");

        budgeted.PostBudget = 0;
        budgeted.Advance(99999);
        check(budgeted.PostStatus(0) == "PathPending" && budgeted.TotalPostExpansions == 0 && budgeted.Hold == "",
              "A reopened search with no expansion budget stays Pending");
        budgeted = PauseRestore(budgeted, check);
        budgeted.PostBudget = 512;
        budgeted.Advance(2000000);
        check(budgeted.PostStatus(0) == "Reserved" && budgeted.PeakPostExpansions is > 0 and <= 512,
              "The restored retry shares the ordinary expansion budget");

        var impossible = new TrialEncounter(march);
        var start = impossible.Position(0);
        check(impossible.ObserveSentry(TrialPoint.M(60, 24)), "Persistent NoPath fixture has valid floor");
        impossible.Advance(7999999);
        check(impossible.Hold == "" && impossible.PostStatus(0) == "NoPath" && impossible.PostRequest(0) == 2 &&
              impossible.PostTrace.Any(e => e.StartsWith("1000000:0:Request 2 NoPathRecovery")),
              "One recovery search revisits unchanged geometry before the eight-second deadline");
        impossible = PauseRestore(impossible, check);
        impossible.Advance(1);
        check(impossible.Hold == "NavigationBlocked" && impossible.TimeUs == 8000000 &&
              impossible.Position(0).SamePosition(start) && impossible.Impacts.Count == 0 &&
              !impossible.Won && !impossible.Lost, "Persistent NoPath holds without moving, applying HP or deciding the encounter");
        var held = impossible.Fingerprint;
        impossible = TrialEncounter.Restore(impossible.Checkpoint());
        impossible.Advance(9000000);
        check(impossible.Fingerprint == held && impossible.ResumePostRecovery(), "Restore keeps the Hold until an explicit retry");
        impossible.Advance(1000000);
        check(impossible.Hold == "NavigationBlocked" && impossible.TimeUs == 9000000 && impossible.PostRequest(0) == 3,
              "Unchanged geometry returns to Hold one second after retry");
        check(impossible.ObserveSentry(reopened) && impossible.ResumePostRecovery(), "Retry accepts newly feasible geometry");
        impossible.Advance(100000);
        check(impossible.Hold == "" && impossible.PostStatus(0) == "Reserved" && impossible.Post(0).Equals(control.Post(0)),
              "Retry reserves the recovered post without resetting the encounter");

        return new
        {
            controlPost = control.Post(0).ToString(),
            reopenedPost = sample.Post(0).ToString(),
            reopening = sample.PostTrace,
            budgeted.PeakPostExpansions,
            budgeted.TotalPostExpansions,
            persistent = impossible.PostTrace
        };
    }

    private static object CheckCommitment(TrialSimulation march, Action<bool, string> check)
    {
        var sample = new TrialEncounter(march);
        sample.Advance(1);
        var center = sample.Post(TrialEncounter.Sentry);
        var key = sample.PostRequest(0);
        check(sample.ObserveSentry(new TrialPoint(center.X, center.Z + 490000)), "0.49 m observation");
        sample.Advance(199999);
        check(sample.PostRequest(0) == key, "0.49 m retains the valid post");
        check(sample.ObserveSentry(new TrialPoint(center.X, center.Z + 500000)), "0.50 m observation");
        sample.Advance(100000);
        check(sample.PostRequest(0) == key, "0.50 m alone cannot break the 0.60 s commitment");
        var supportRequest = sample.PostRequest(2);
        sample.Advance(299999);
        check(sample.PostRequest(2) == supportRequest, "Support keeps the valid post at commitment minus one microsecond");
        sample.Advance(1);
        check(sample.PostRequest(2) > supportRequest &&
              sample.PostTrace.Any(e => e.StartsWith("600000:2:Request 2 Displaced")),
              "Support may reselect at the exact 0.60 s boundary");
        sample.Advance(1000000);
        check(sample.PostRequest(0) > key && sample.PostTrace.Any(e => e.Contains(" Displaced ")),
            "0.50 m triggers a new request once commitment and the action allow it");
        var invalid = new TrialEncounter(march);
        invalid.Advance(1);
        check(invalid.ObserveSentry(new TrialPoint(center.X + 2000000, center.Z)), "Post-invalidating observation");
        invalid.Advance(99999);
        check(invalid.PostTrace.Any(e => e.StartsWith("100000:0:Request 2 InvalidPost")), "Invalid post breaks commitment");
        return new { displacement = sample.PostTrace, invalidated = invalid.PostTrace };
    }

    private static object CheckOcclusion(TrialSimulation march, Action<bool, string> check)
    {
        // The F/D shoulder has a reentrant corner at (48,20). Both sides
        // can be in range while the segment crosses the wall above D.
        var fixture = march.Checkpoint();
        var points = new[] { TrialPoint.M(48.6m, 19.5m), TrialPoint.M(49, 22), TrialPoint.M(50, 21) };
        foreach (var actor in fixture.Actors)
        {
            actor.Anchor = points[actor.Id];
            actor.Goal = actor.Anchor;
        }
        var encounter = new TrialEncounter(fixture);
        for (int i = 0; i < 100 && encounter.Action(1) == null; i++) encounter.Advance(50000);
        check(encounter.Action(1) is { Kind: TrialActionKind.Ranged }, "Gunner finds a visible post at the shoulder");
        var shot = encounter.Action(1)!.Value;
        var from = encounter.Position(1);
        var blocked = TrialPoint.M(47.2m, 19.55m);
        check(TrialPoint.Length(from.Rounded, blocked) < 5000000 && !march.Grid.Map.Segment(from.Rounded, blocked, 0) &&
              encounter.ObserveSentry(blocked), $"Fixed target moves behind the shoulder within shot range ({from})");
        encounter.Advance(shot.ImpactUs - encounter.TimeUs);
        var miss = encounter.Impacts.Single(i => i.Source == 1);
        check(miss.AtUs == shot.ImpactUs && miss.Target == shot.Target && miss.Outcome == "Occluded" &&
              miss.Before == miss.After && encounter.Position(1).Equals(from), "Occlusion alone consumes the shot without damage");
        return new { from = from.ToString(), observedTarget = blocked.ToString(), miss, encounter.PostTrace };
    }

    private static object CheckOccupied(TrialSimulation march, Action<bool, string> check)
    {
        var encounter = new TrialEncounter(march);
        var target = TrialPoint.M(48.25m, 15.75m);
        check(encounter.ObserveSentry(target), "Sentry observation creates a contested first choice");
        int initial = TrialYaw.Bearing(encounter.Position(TrialEncounter.Sentry), encounter.Position(0));
        var preferred = TrialYaw.Ring(target, 1250000, initial);
        check(TrialPoint.Length(preferred, encounter.Position(1).Rounded) < 800000, "Nearest guard post is occupied");
        encounter.Advance(1000000);
        check(encounter.PostStatus(0) == "Reserved" && !preferred.Equals(encounter.Post(0)) &&
              encounter.PostTrace.Any(e => e.StartsWith("0:0:Request ") && e.Contains("Occupied=")),
              "Guard reserves a reachable alternative to the occupied first choice");
        return new { preferred = preferred.ToString(), reserved = encounter.Post(0).ToString(), encounter.PostTrace };
    }
}
