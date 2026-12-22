using Aetherforge.Domain.NavigationTrial;
using System.Diagnostics;

internal static class NorthReturnChecks
{
    internal static List<object> Run(TrialGrid grid, Action<bool,string> check)
    {
        var evidence = new List<object>();
        foreach (int direction in new[] { 1, -1 })
        {
            Return(grid, direction, check, evidence);
            Alternative(grid, direction, check, evidence);
        }
        LateReturnAndNewEpisode(grid, check, evidence);

        var pending = new TrialSimulation(grid, TrialBranch.North) { Budget = 0 };
        pending.Advance(1500000);
        check(pending.Actors.All(a => a.Search?.Status == TrialSearchStatus.Pending && a.BlockedUs == 0) &&
            pending.NorthRecovery.Count == 0, "Pending path search spends no eligible recovery time");
        evidence.Add(new { scenario = "pending", pending.TimeUs, actors = pending.Actors.Select(a => new { a.Id, a.BlockedUs, a.State }) });
        return evidence;
    }

    private static void LateReturnAndNewEpisode(TrialGrid grid, Action<bool,string> check, List<object> evidence)
    {
        var natural = new TrialSimulation(grid);
        while (natural.Reservations.Count < 2 && natural.TimeUs < 21000000) natural.Advance(50000);
        check(natural.Reservations.SequenceEqual(new[] { 0, 1 }), "Repeat recovery fixture has real admissions");
        var admitted = natural.Checkpoint();
        natural.Advance(21850000 - natural.TimeUs);
        check(natural.TimeUs == 21850000 && natural.Reservations.SequenceEqual(new[] { 2 }),
            "Late T reproduction has only the final token");
        var split = TrialSimulation.Restore(natural.Checkpoint(), grid);
        check(natural.RequestNorthReturn(2) && split.RequestNorthReturn(2), "Late request accepted from the last occupant");
        natural.Advance(12000000);
        split.Advance(511417);
        split = TrialSimulation.Restore(split.Checkpoint(), grid);
        split.Paused = true;
        string frozen = split.Fingerprint;
        split.Advance(1350037);
        check(split.Fingerprint == frozen, "Late return pauses between the release and reunion without changing its plan");
        split.Paused = false;
        long? firstReverse = null;
        for (int i=0; i<220 && split.NorthReturnStage!=TrialNorthReturnStage.Returned && split.Hold.Length==0; i++)
        {
            split.Advance(50000);
            if (split.ReservationDirection == -1 && !firstReverse.HasValue)
                firstReverse = split.TimeUs;
        }
        check(natural.NorthReturnStage == TrialNorthReturnStage.Returned && natural.Hold.Length == 0 &&
            split.Fingerprint == natural.Fingerprint && natural.ReservationReleases.Select(r => r.Direction).SequenceEqual(new[] { 1, -1 }) &&
            natural.ReservationReleases[0].TimeUs < natural.NorthReunitedUs && natural.NorthReunitedUs < firstReverse,
            "Late return progresses and replays with the original exit, reunion and reverse admission in order");
        evidence.Add(new { scenario="late return", commandUs=21850000, firstReverse, completed=Sample("returned", natural) });

        admitted.Obstructed = true;
        admitted.Advance(2200000);
        check(admitted.Actors[0].Recovery == 2, "First blocked episode reaches the alternative stage");
        var first = Sample("first episode", admitted);
        admitted.Obstructed = false;
        var whole = admitted.Checkpoint();
        var stopped = admitted.Actors[0].At();
        admitted.Advance(15000);
        long travel = TrialPoint.Length(stopped.Rounded, admitted.Actors[0].At().Rounded);
        check(travel > 0 && travel < 100000 && admitted.Actors[0].Recovery == 2,
            "Subthreshold movement does not rearm recovery");
        admitted = TrialSimulation.Restore(admitted.Checkpoint(), grid);
        admitted.Advance(335000);
        whole.Advance(350000);
        check(admitted.Fingerprint == whole.Fingerprint && admitted.Actors[0].BlockedUs == 0 &&
            admitted.Actors[0].Recovery == 0, "Confirmed progress rearms the first recovery phase across partitions and restore");
        var progress = Sample("after progress", admitted);
        long second = admitted.TimeUs;
        admitted = TrialSimulation.Restore(admitted.Checkpoint(), grid);
        admitted.Obstructed = true;
        admitted.Advance(999999);
        check(admitted.Actors[0].Recovery == 0, "Second encounter waits one full second before replanning");
        admitted.Advance(1);
        check(admitted.Actors[0].Recovery == 1, "Second encounter rearms the replan threshold");
        admitted.Advance(1000000);
        check(admitted.Actors[0].Recovery == 2 &&
            admitted.NorthRecovery.Any(r => r.Actor == 0 && r.Reason == "Replan" && r.TimeUs == second+1000000 && r.BlockedUs==1000000) &&
            admitted.NorthRecovery.Any(r => r.Actor == 0 && r.Reason == "AlternativeDue" && r.TimeUs == second+2000000 && r.BlockedUs==2000000),
            "Second encounter rearms the 1s and 2s thresholds with exact timestamps");
        evidence.Add(new { scenario="second block after progress", first, progress, second=Sample("second episode", admitted) });
    }

    private static TrialSimulation Fixture(TrialGrid grid, params (TrialPoint from, TrialPoint to)[] routes)
    {
        var trial = new TrialSimulation(grid, TrialBranch.North);
        foreach (var actor in trial.Actors)
        {
            (actor.Anchor, actor.Goal) = routes[actor.Id];
            actor.SafeAnchor = actor.Anchor;
            actor.Search = null;
            actor.Route = actor.Anchor.Equals(actor.Goal) ? new() { actor.Anchor } : new() { actor.Anchor, actor.Goal };
            actor.State = actor.Arrived ? "Arrived" : "Moving";
        }
        return trial;
    }

    private static void Return(TrialGrid grid, int direction, Action<bool,string> check, List<object> evidence)
    {
        string name = $"N04 {direction}";
        long entry = direction > 0 ? 22500000 : 31500000;
        long exit = 54000000 - entry;
        const long z = 20800000;
        var sim = direction > 0 ? new TrialSimulation(grid) : Fixture(grid,
            (new(entry + 600000,z), new(exit - 960000,z)),
            (new(entry + 1600000,z), new(exit - 1960000,z)),
            (new(entry + 2600000,z), new(exit - 2960000,z)));
        for (int i=0; i<500 && sim.Reservations.Count<2 && sim.Hold.Length==0; i++) sim.Advance(50000);
        check(sim.ReservationDirection == direction && sim.Reservations.SequenceEqual(new[]{0,1}), $"{name}: actual admission before requests");
        sim.Advance(37);
        var beforeRequest = sim.Checkpoint();
        var copy = TrialSimulation.Restore(beforeRequest,grid);
        var trace = new List<object> { Sample("before request",sim) };

        foreach (var current in new[] { sim, copy })
        {
            check(!current.RequestNorthReturn(2), $"{name}: first request needs admission");
            check(current.RequestNorthReturn(0), $"{name}: first admitted request");
            current.Advance(11);
            check(current.RequestNorthReturn(1) && !current.RequestNorthReturn(1), $"{name}: second admitted request coalesces once");
        }
        check(sim.Fingerprint == copy.Fingerprint, $"{name}: same command timestamps after checkpoint");
        trace.Add(Sample("two requests",sim));
        var requested = sim.Checkpoint();
        var timings = new List<double>();
        var watch = new Stopwatch();
        var restores = new List<object>();
        bool reunion = false, oppositeAdmitted = false;

        for (int i=0; i<300 && sim.NorthReturnStage!=TrialNorthReturnStage.Returned && sim.Hold.Length==0; i++)
        {
            var from = sim.Actors.Select(a=>a.At()).ToArray();
            var oldStage = sim.NorthReturnStage;
            int[] oldTokens = sim.Reservations.ToArray();
            int oldDirection = sim.ReservationDirection;
            long delta = 50000 - sim.TimeUs % 50000;
            watch.Restart();
            sim.Advance(delta);
            timings.Add(watch.Elapsed.TotalMilliseconds);
            long first = delta/3;
            copy.Advance(first);
            if(i==6) RestorePaused("occupied",ref copy);
            copy.Advance(delta-first);
            check(sim.Fingerprint==copy.Fingerprint, $"{name}: partitioned suffix at {sim.TimeUs}");

            for (int j=0;j<3;j++)
            {
                var to = sim.Actors[j].At();
                check(TrialPoint.Length(from[j].Rounded,to.Rounded)<=delta*28/10+4, $"{name}: no pose jump");
                check(grid.Map.Clear(to.Rounded), $"{name}: continued solid clearance");
                if (oldStage == TrialNorthReturnStage.FinishingCrossing)
                    check(direction * (to.X * from[j].D - from[j].X * to.D) >= 0, $"{name}: no backwards travel before reunion");
                for (int k=0;k<j;k++)
                    check(TrialPoint.Length(to.Rounded,sim.Actors[k].At().Rounded)>=799998, $"{name}: physical separation");
            }
            int[] retained = oldTokens.Where(id => sim.Reservations.Contains(id)).ToArray();
            check(retained.SequenceEqual(sim.Reservations.Where(id=>oldTokens.Contains(id))), $"{name}: retained token order");
            for (int j=1;j<sim.Reservations.Count;j++)
            {
                var p=sim.Actors[sim.Reservations[j-1]].At();
                var q=sim.Actors[sim.Reservations[j]].At();
                check(sim.ReservationDirection*(p.X*q.D-q.X*p.D)>=800000*p.D*q.D, $"{name}: longitudinal clearance");
            }
            if (oldStage!=sim.NorthReturnStage || oldDirection!=sim.ReservationDirection || !oldTokens.SequenceEqual(sim.Reservations))
                trace.Add(Sample("transition",sim));
            if (oldStage == TrialNorthReturnStage.FinishingCrossing && sim.NorthReturnStage == TrialNorthReturnStage.CrossingBack)
            {
                check(sim.NorthReunitedUs==sim.TimeUs && sim.ReservationDirection==0 && sim.Reservations.Count==0 &&
                    sim.Actors.All(a=>a.At().SamePosition(new TrialRational(a.Goal)) &&
                        direction*(a.Goal.X-exit)>=500000 && a.Goal.Z==z),
                    $"{name}: all live allies reunited at N0/N3 outside the lane before changing direction");
                check(sim.ReservationReleases.Count==1&&sim.ReservationReleases[0].Direction==direction &&
                    sim.ReservationReleases[0].TimeUs<sim.TimeUs, $"{name}: first release precedes reunion");
                RestorePaused("reunion",ref copy);
                reunion = true;
            }
            if (sim.ReservationDirection == -direction)
            {
                check(reunion && sim.NorthReunitedUs<sim.TimeUs, $"{name}: only admit opposite after reunion");
                oppositeAdmitted = true;
            }
        }
        check(reunion && oppositeAdmitted && sim.NorthReturnStage==TrialNorthReturnStage.Returned && sim.Hold.Length==0 &&
            sim.ReservationReleases.Select(r=>r.Direction).SequenceEqual(new[]{direction,-direction}) &&
            sim.NorthReturnRequests.SequenceEqual(new[]{0,1}),
            $"{name}: full return and both final releases {sim.Hold} {sim.TimeUs} {string.Join(",",sim.Actors.Select(a=>a.At()))}");
        check(TrialSimulation.Restore(sim.Checkpoint(),grid).Fingerprint==sim.Fingerprint, $"{name}: terminal return restore");
        var obstructed = TrialSimulation.Restore(requested,grid);
        obstructed.Obstructed = true;
        obstructed.Advance(10000000);
        var partitioned = TrialSimulation.Restore(requested,grid);
        partitioned.Obstructed = true;
        partitioned.Advance(1735119);
        RestorePaused("blocked",ref partitioned);
        partitioned.Advance(10000000);
        check(obstructed.Fingerprint==partitioned.Fingerprint && obstructed.Hold=="NavigationBlocked" &&
            obstructed.ReservationDirection==direction && obstructed.Reservations.SequenceEqual(new[]{0,1}) &&
            obstructed.ReservationReleases.Count==0 && obstructed.NorthReunitedUs==null, $"{name}: persistent obstruction holds original tokens");
        var front = obstructed.NorthRecovery.Where(r=>r.Actor==0).ToArray();
        check(front.Any(r=>r.BlockedUs==1000000&&r.Reason=="Replan") &&
            front.Any(r=>r.BlockedUs==2000000&&r.Reason=="AlternativeDue") &&
            front.Any(r=>r.Reason=="AllIntentsObstructed") &&
            front.Any(r=>r.BlockedUs==5000000&&r.Reason=="RegroupDeferred") &&
            obstructed.NorthRecovery.Any(r=>r.BlockedUs==8000000&&r.Reason=="ObstructedHold"),
            $"{name}: real thresholds 1/2/5/8 seconds and explicit Hold cause");
        var held = Sample("obstructed",obstructed);
        obstructed.Obstructed=false;
        check(obstructed.Resume(), $"{name}: explicit retry");
        obstructed.Advance(15000000);
        check(obstructed.NorthReturnStage==TrialNorthReturnStage.Returned && obstructed.Hold.Length==0, $"{name}: retry obeys the same ordered return");
        evidence.Add(new { scenario="return", direction, trace, held, retry=Sample("cleared",obstructed), restores,
            timing=new { stepUs=50000, samples=timings.Count, p95=timings.Order().ElementAt((int)(timings.Count*.95)), max=timings.Max() } });

        void RestorePaused(string label, ref TrialSimulation current)
        {
            var timer = Stopwatch.StartNew();
            var checkpoint = current.Checkpoint();
            double cloneMs = timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            current = TrialSimulation.Restore(checkpoint,grid);
            double restoreMs = timer.Elapsed.TotalMilliseconds;
            current.Paused = true;
            string paused = current.Fingerprint;
            current.Advance(3100000);
            check(paused==current.Fingerprint, $"{name} {label}: pause adds no debt");
            current.Paused = false;
            restores.Add(new { label,current.TimeUs,cloneMs,restoreMs,combinedMs=cloneMs+restoreMs });
        }
    }

    private static void Alternative(TrialGrid grid, int direction, Action<bool,string> check, List<object> evidence)
    {
        long gate = direction>0?31500000:22500000;
        var start = new TrialPoint(gate,20800000);
        var goal = new TrialPoint(gate+direction*2500000,20800000);
        var blocker = new TrialPoint(gate+direction*640000,21280000);
        var witness = new TrialPoint(goal.X,22000000);
        var sim = Fixture(grid,(start,goal),(blocker,blocker),(witness,witness));
        sim.Advance(1999999);
        check(sim.Actors[0].At().SamePosition(new TrialRational(start)) && sim.Actors[0].BlockedUs==1999999,
            "Tangent obstruction charges one microsecond per eligible wait");
        sim=TrialSimulation.Restore(sim.Checkpoint(),grid);
        sim.Advance(1);
        check(sim.NorthRecovery.Any(e=>e.Reason=="AlternativeDue"&&e.BlockedUs==2000000),
            "Useful alternative is considered at the anchored 2s threshold");
        sim.Advance(1);
        var detour = sim.NorthRecovery.Single(e=>e.Reason=="Detour");
        var route=sim.Actors[0].Route.ToArray();
        check(route.ZippedLength()-TrialPoint.Length(start,goal)<=1500000 && route[^1].Equals(goal) &&
            sim.Actors[0].At().MetresZ<20.8 && Math.Abs(sim.Actors[0].At().MetresX-start.X/1e6)<1e-7,
            "Lateral alternative stays within path budget and starts at the exact stopped pose");
        sim.Advance(500000);
        check(direction*(sim.Actors[0].At().MetresX-blocker.X/1e6)>0 && sim.Actors[0].BlockedUs==0 &&
            sim.Hold.Length==0 && sim.Actors[1].At().SamePosition(new TrialRational(blocker)), "Alternative progresses beyond real blocker");
        evidence.Add(new { scenario="useful detour",direction,detour,after=Sample("progress",sim) });
    }

    private static long ZippedLength(this TrialPoint[] route) =>
        route.Zip(route.Skip(1),TrialPoint.Length).Sum();

    private static object Sample(string label, TrialSimulation sim) => new
    {
        label,sim.TimeUs,sim.Phase,stage=sim.NorthReturnStage.ToString(),sim.NorthReunitedUs,sim.NorthReturnRequests,
        sim.ReservationDirection,tokens=sim.Reservations.ToArray(),pending=sim.PendingReservations.ToArray(),sim.Hold,
        releases=sim.ReservationReleases.Select(x=>x.ToString()).ToArray(),recovery=sim.NorthRecovery.ToArray(),
        actors=sim.Actors.Select(a=>new {a.Id,a.State,a.BlockedUs,a.RequestKey,pose=a.At().ToString(),route=a.Route.Select(p=>p.ToString()).ToArray()}).ToArray()
    };
}
