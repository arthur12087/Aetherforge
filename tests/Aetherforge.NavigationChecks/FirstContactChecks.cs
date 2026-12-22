using Aetherforge.Domain.NavigationTrial;
using System.Diagnostics;
using System.Numerics;

internal static class FirstContactChecks
{
    private static TrialRational P(decimal x, decimal z) => new(TrialPoint.M(x, z));
    private static TrialTrajectory Path(TrialRational from, TrialRational to, long start, TrialFraction arrival) =>
        new(from, to, start, arrival);
    private static TrialTrajectory Still(TrialRational pose, long at = 0) => new(pose, pose, at, at);

    internal static List<object> Run(TrialGrid grid, Action<bool, string> check)
    {
        var results = new List<object>();
        TrialContactResult Query(string id, long from, long to, long safe, long? firstInvalid, params TrialTrajectory[] paths)
        {
            var watch = Stopwatch.StartNew();
            var actual = TrialFirstContact.Query(grid.Map, paths, from, to);
            check(!actual.InvalidStart && actual.SafeThroughUs == safe && actual.FirstInvalidUs == firstInvalid,
                $"{id} exact prefix/first invalid: {actual.SafeThroughUs}/{actual.FirstInvalidUs}");
            results.Add(new { id, from, to, actual.SafeThroughUs, actual.FirstInvalidUs, actual.Blocked,
                touch = actual.Touch?.ToString(), contacts = actual.Contacts.Select(c => c.ToString()),
                queryMs = watch.Elapsed.TotalMilliseconds });
            return actual;
        }

        var frontal = Query("FC-01", 0, 1000000, 300000, 300001,
            Path(P(12, 12), P(14, 12), 0, 1000000), Path(P(14, 12), P(12, 12), 0, 1000000));
        check(frontal.Contacts.Single().Time.Rational?.CompareTo(300000) == 0, "FC-01 rational entry");
        var perpendicular = Query("FC-02", 0, 2000000, 717157, 717158,
            Path(P(12, 14), P(16, 14), 0, 2000000), Path(P(14, 12), P(14, 16), 0, 2000000));
        var root = perpendicular.Contacts.Single().Time;
        check(root.Rational == null && root.A == 1 && root.B == -2000000 && root.C == 920000000000,
            "FC-02 absolute primitive polynomial");
        var stationary = Query("FC-03", 0, 100000, 83333, 83334,
            Path(P(12, 12), P(12.24m, 12), 0, 100000), Still(P(13, 12)));
        check(stationary.Contacts.Single().Time.Rational?.CompareTo(new TrialFraction(250000, 3)) == 0, "FC-03 reduced entry");

        TrialRational SubMicro(long x) => new((BigInteger)x * 100000, 10799999999999L, 1000000);
        // x is measured in tenths of a micrometre; z is 10.8 m minus 10^-6 µm.
        var grazing = Path(SubMicro(99719986), SubMicro(100000042), 0, 10002);
        var blocker = Still(P(10, 10));
        var subMicro = Query("FC-04", 9999, 10002, 10000, null, grazing, blocker);
        check(subMicro.Blocked && !subMicro.InvalidStart && subMicro.Contacts.Single().Time.Rational == null, "FC-04 irrational crossing");
        var witness = subMicro.Contacts.Single();
        check(witness.ClearanceSignAt(9999) == 1 && witness.ClearanceSignAt(10000) == 1 &&
            witness.ClearanceSignAt(10001) == 1 && witness.ClearanceSignAt(new TrialFraction(20001,2)) == -1,
            "FC-04 signed integer neighbours and interior");
        check(TrialRational.Swept(grazing.At(10000), grazing.At(10000), blocker.From, blocker.From) &&
            TrialRational.Swept(grazing.At(10001), grazing.At(10001), blocker.From, blocker.From) &&
            !TrialRational.Swept(grazing.At(new TrialFraction(20001, 2)), grazing.At(new TrialFraction(20001, 2)), blocker.From, blocker.From),
            "FC-04 both integer endpoints clear, real midpoint blocked");

        var into = Path(P(12.199999m, 12), P(12.200002m, 12), 0, 3);
        Query("FC-05", 0, 3, 1, 2, into, Still(P(13, 12)));
        var parallel = Query("FC-05-parallel", 0, 10, 10, null,
            Path(P(12.2m, 12), P(12.200010m, 12), 0, 10), Path(P(13, 12), P(13.000010m, 12), 0, 10));
        check(!parallel.Blocked && parallel.Touch?.Time.Rational?.CompareTo(0) == 0, "FC-05 parallel at equality");

        var tangent = Query("FC-06", 0, 2, 2, null,
            Path(P(12.999998m, 12.8m), P(13.000002m, 12.8m), 0, 2), Still(P(13, 12)));
        var sight = TrialFirstContact.FirstSightObstruction(grid.Map, P(22,19), P(24,21));
        check(tangent.Touch?.Time.Rational?.CompareTo(1) == 0 && sight.HasValue &&
            sight.Value.Machine && sight.Value.Parameter.CompareTo(new TrialFraction(1,2)) == 0,
            "FC-06 clearance tangency allowed; sight tangency blocked");

        foreach (int z in new[] { 14, 24 })
        {
            var wall = Query("FC-07-" + z, 0, 5000000, 275000, 275001, Path(P(22, z), P(32, z), 0, 5000000));
            check(wall.Contacts.Single().Kind == (z == 14 ? TrialContactKind.Solid : TrialContactKind.Floor),
                "FC-07 identifies wall and exterior separately");
            check(wall.Contacts.Single().SampleGeometry()?.Normal.X == -1, "FC-07 wall normal faces the moving actor");
            check(grid.Map.Segment(TrialPoint.M(22, z), TrialPoint.M(22,20.8m)) &&
                grid.Map.Segment(TrialPoint.M(22,20.8m), TrialPoint.M(32,20.8m)) &&
                grid.Map.Segment(TrialPoint.M(32,20.8m), TrialPoint.M(32,z)), "FC-07 certified three-segment detour");
        }
        var waypoint = P(22.55m, 14);
        var fractional = Query("FC-08", 0, 1, 1, null,
            Path(P(22.549999m, 14), waypoint, 0, new TrialFraction(1, 2)));
        check(fractional.Touch?.Time.Rational?.CompareTo(new TrialFraction(1, 2)) == 0, "FC-08 clamped arrival touch");
        Query("FC-08-tangent", 1, 2, 2, null, Path(waypoint, P(22.55m,14.000002m), 1, 2));
        Query("FC-08-inward", 1, 2, 1, 2, Path(waypoint, P(22.550002m,14), 1, 2));

        var corner = Query("FC-09", 0, 1100000, 1000000, 1000001,
            Path(P(1.45m, 11.45m), P(.35m, 10.35m), 0, 1100000));
        check(corner.Contacts.Count == 2 && corner.Contacts[0].Edge < corner.Contacts[1].Edge, "FC-09 stable tied edge order");

        var tied = Query("FC-10", 0, 150000, 100000, 100001,
            Still(P(14, 12)), Path(P(13, 12), P(13.3m, 12), 0, 150000), Path(P(15, 12), P(14.7m, 12), 0, 150000));
        check(tied.Contacts.Count == 2 && tied.Contacts[0].SecondActor == 1 && tied.Contacts[1].SecondActor == 2, "FC-10 both pairs retained");

        var invalid = TrialFirstContact.Query(grid.Map, new[]{ Still(P(12.200001m, 12), 7), Still(P(13, 12), 7) }, 7, 7);
        check(invalid.InvalidStart && invalid.SafeThroughUs == 7, "FC-13 zero-duration initial penetration rejected");
        var empty = Query("FC-13-empty", 7, 7, 7, null, Still(P(12.2m, 12), 7), Still(P(13, 12), 7));
        check(empty.Touch?.Time.Rational?.CompareTo(7) == 0 && !empty.Blocked, "FC-13 equality in empty interval");
        check(TrialFirstContact.Query(grid.Map, new[] { Still(P(27,14)) }, 0, 0).InvalidStart, "FC-13 initial machine interior rejected");

        RuntimeSubMicro(grid, check, results);
        RuntimeWaypoint(grid, check, results);
        Priority(grid, check, results);
        Reservation(grid, check, results);
        return results;
    }

    private static void RuntimeWaypoint(TrialGrid grid, Action<bool, string> check, List<object> evidence)
    {
        var start = TrialPoint.M(22.549999m,14);
        var bend = TrialPoint.M(22.55m,14);
        var finish = TrialPoint.M(22.55m,14.2m);
        TrialSimulation New()
        {
            var sim = Fixture(grid, TrialBranch.South, (start,finish),
                (TrialPoint.M(21,13),TrialPoint.M(21,13)), (TrialPoint.M(21,15),TrialPoint.M(21,15)));
            sim.Actors[0].Route.Insert(1, bend);
            return sim;
        }
        var bulk = New();
        bulk.Advance(2);
        var split = New();
        split.Advance(1);
        check(split.Actors[0].At().SamePosition(new TrialRational(bend)) &&
            split.AppliedPosition(0, new TrialFraction(1,2)).SamePosition(new TrialRational(bend)) &&
            split.Contacts.Count == 0, "FC-08 confirmed trajectory stays at the bend after fractional arrival");
        split = TrialSimulation.Restore(split.Checkpoint(), grid);
        split.Advance(1);
        check(bulk.Fingerprint == split.Fingerprint && split.Actors[0].At().SamePosition(new TrialRational(112750000,70000014,5)),
            "FC-08 tangential next leg starts only at the following integer");
        evidence.Add(new { id = "FC-08-runtime", waypointUs = 1, endUs = split.TimeUs, position = split.Actors[0].At().ToString() });
    }

    private static void Priority(TrialGrid grid, Action<bool, string> check, List<object> evidence)
    {
        var sim = Fixture(grid, TrialBranch.South, (TrialPoint.M(12,12),TrialPoint.M(13,12)),
            (TrialPoint.M(12.800004m,12),TrialPoint.M(11,12)), (TrialPoint.M(11,14),TrialPoint.M(11,14)));
        sim.Actors[0].WaitUs = 3;
        sim.Actors[1].WaitUs = 5;
        sim.Advance(1);
        check(sim.Actors[0].At().SamePosition(P(12,12)) &&
            sim.Actors[1].At().SamePosition(new TrialRational(64000006,60000000,5)) &&
            sim.Contacts.Single().Actor == 0, "FC-10 older eligible actor wins at the conflict cell");
        var rejected = sim.Checkpoint();
        Array.Reverse(rejected.Actors);
        bool refused = false;
        try { TrialSimulation.Restore(rejected, grid); }
        catch (InvalidOperationException) { refused = true; }
        check(refused, "FC-13 permuted checkpoint cannot change actor priority");
        evidence.Add(new { id = "FC-10-priority", positions = sim.Actors.Select(actor => actor.At().ToString()),
            blockedActor = sim.Contacts.Single().Actor, permutedCheckpointRejected = refused });
    }

    private static TrialSimulation Fixture(TrialGrid grid, TrialBranch branch, params (TrialPoint from, TrialPoint to)[] actors)
    {
        var sim = new TrialSimulation(grid, branch) { Budget = 0 };
        for (int i = 0; i < actors.Length; i++)
        {
            var a = sim.Actors[i];
            (a.Anchor, a.Goal) = actors[i];
            a.SafeAnchor = a.Anchor;
            a.Search = null;
            a.Route = a.Anchor.Equals(a.Goal) ? new() { a.Anchor } : new() { a.Anchor, a.Goal };
            a.State = a.Arrived ? "Arrived" : "Moving";
        }
        return sim;
    }

    private static void RuntimeSubMicro(TrialGrid grid, Action<bool, string> check, List<object> evidence)
    {
        TrialSimulation New()
        {
            var sim = Fixture(grid, TrialBranch.South,
                (new(9972000,10799999),new(12500000,10799999)),
                (new(9999999,9999999),new(17999999,10000000)),
                (TrialPoint.M(11,12),TrialPoint.M(11.5m,12)));
            sim.Actors[1].SegmentUs = 1;
            sim.DelayedActor = 1;
            sim.DelayUntilUs = 50000;
            return sim;
        }

        var bulk = New();
        bulk.Advance(10002);
        var partitioned = New();
        foreach (long delta in new[] { 3333L, 6666, 1 })
        {
            partitioned.Advance(delta);
            partitioned = TrialSimulation.Restore(partitioned.Checkpoint(), grid);
        }
        check(partitioned.TimeUs == 10000 && partitioned.Contacts.Count == 0, "FC-04 no opening at K");
        var stop = partitioned.Actors[0].At();
        string frozen = partitioned.Fingerprint;
        partitioned.Paused = true;
        partitioned.Advance(1800000);
        partitioned.Paused = false;
        check(partitioned.Fingerprint == frozen, "FC-04/12 pause discards wall time at K");
        partitioned.Advance(1);
        var firstCell = partitioned.Contacts.Single();
        check(firstCell.PublishedUs == 10001 && firstCell.Proposal.SafeThroughUs == 10000 &&
            firstCell.Proposal.FirstInvalidUs == null && firstCell.Position.SamePosition(stop),
            "FC-04 publish at K+1 despite I absent");
        check(partitioned.AppliedPosition(0, new TrialFraction(20001,2)).SamePosition(stop), "FC-04 applied midpoint is constant");
        partitioned = TrialSimulation.Restore(partitioned.Checkpoint(), grid);
        var resumed = TrialSimulation.Restore(partitioned.Checkpoint(), grid);
        partitioned.Advance(1);
        check(partitioned.Fingerprint == bulk.Fingerprint && partitioned.Actors[2].At().MetresZ == 12 &&
            partitioned.Actors[2].At().MetresX > 11, "FC-04 bulk and irregular restore replay; uninvolved actor advances");

        resumed.Actors[0].Reversing = true;
        resumed.Actors[0].RequestKey++;
        resumed.Advance(1);
        check(resumed.TimeUs == 10002 && resumed.Actors[0].At().SamePosition(new TrialRational(49999986,53999995,5)) &&
            resumed.Contacts.Count == 1, "FC-04 fresh outward intent resumes from K");
        var withdrawn = New();
        withdrawn.Advance(10000);
        check(withdrawn.WithdrawActor(1, true), "FC-12 fixture death at safe frontier");
        withdrawn.Advance(1);
        check(withdrawn.Contacts.Count == 0 && withdrawn.Actors[0].At().MetresX > stop.MetresX,
            "FC-12 removed blocker revalidates before next cell");

        var changed = bulk.Checkpoint();
        changed.Actors[1].RequestKey++;
        bool refused = false;
        try { TrialSimulation.Restore(changed, grid); }
        catch (InvalidOperationException) { refused = true; }
        check(refused, "FC-13 restore rejects stale applied-motion plan");
        evidence.Add(new { id = "FC-04-runtime", firstCell.PublishedUs, firstCell.Proposal.SafeThroughUs,
            firstCell.Proposal.FirstInvalidUs, position = firstCell.Position.ToString(), stopAfterRestore = partitioned.Actors[0].At().ToString(),
            resumed = resumed.Actors[0].At().ToString(), replay = partitioned.Fingerprint == bulk.Fingerprint,
            witnesses = firstCell.Proposal.Contacts.Select(c=>c.ToString()) });
    }

    private static void Reservation(TrialGrid grid, Action<bool, string> check, List<object> evidence)
    {
        foreach (int direction in new[] { 1, -1 })
        {
            var gate = direction > 0 ? TrialPoint.M(31.5m,20.8m) : TrialPoint.M(22.5m,20.8m);
            const long crossingOffset = 3;
            TrialSimulation New()
            {
                var sim = Fixture(grid, TrialBranch.North,
                    (new TrialPoint(gate.X-direction*crossingOffset,21600000), new TrialPoint(gate.X+direction*1000000,21600000)),
                    (gate,new TrialPoint(gate.X-direction*1000000,gate.Z)),
                    (new TrialPoint(gate.X+direction*900000,gate.Z),new TrialPoint(gate.X-direction*2000000,gate.Z)));
                return sim;
            }
            long exitTime = new TrialFraction(crossingOffset * 1000000, 2800000).Ceiling() + 1;
            // Diagonal clearance to the lateral ledge is valid near each gate.
            var bulk = New();
            var split = New();
            split.Advance(exitTime - 2);
            check(split.ReservationDirection == direction && split.Reservations.SequenceEqual(new[] { 0 }),
                "FC-11 exit has not yet released at T-1");
            split = TrialSimulation.Restore(split.Checkpoint(), grid);
            split.Advance(1);
            var release = split.ReservationReleases.Single();
            check(release.TimeUs == exitTime - 1 && release.Cause == "Exit" && split.ReservationDirection == 0 &&
                split.PendingReservations.SequenceEqual(new[] { 1, 2 }), "FC-11 releases at first certified integer, pending order kept");
            var both = TrialSimulation.Restore(split.Checkpoint(), grid);
            check(both.WithdrawActor(0, true) && both.ReservationReleases.Count == 1 &&
                both.ReservationReleases[0].Cause == "Exit", "FC-11 same-timestamp death cannot duplicate the exit release");
            split.Paused = true;
            split = TrialSimulation.Restore(split.Checkpoint(), grid);
            split.Advance(500000);
            check(split.TimeUs == release.TimeUs && split.ReservationDirection == 0, "FC-11 pause at release");
            split.Paused = false;
            split.Advance(1);
            bulk.Advance(exitTime);
            check(split.Fingerprint == bulk.Fingerprint && split.ReservationDirection == -direction &&
                split.Reservations.SequenceEqual(new[] { 1 }), "FC-11 next actor commits in the following cell");

            var death = New();
            death.Advance(1);
            check(death.WithdrawActor(0, true) && death.ReservationReleases.Single().TimeUs == 1 &&
                death.ReservationReleases.Single().Cause == "Death" && death.ReservationDirection == 0,
                "FC-11 last actor death releases immediately");
            death = TrialSimulation.Restore(death.Checkpoint(), grid);
            death.Advance(1);
            check(death.ReservationDirection == -direction && death.Reservations.SequenceEqual(new[] { 1 }),
                "FC-11 re-entry after death");
            evidence.Add(new { id = "FC-11-exit/death", direction, release = release.TimeUs,
                admission = split.TimeUs, position = split.Actors[1].At().ToString(), death = death.ReservationReleases.Single().TimeUs });
        }

        var occupied = Fixture(grid, TrialBranch.North,
            (TrialPoint.M(27,20.8m),TrialPoint.M(32,20.8m)), (TrialPoint.M(26,20.8m),TrialPoint.M(33,20.8m)),
            (TrialPoint.M(31.5m,20.8m),TrialPoint.M(25,20.8m)));
        occupied.Advance(1);
        check(occupied.Reservations.SequenceEqual(new[] { 0, 1 }), "FC-11E two live occupants admitted in order");
        check(occupied.WithdrawActor(0, true), "FC-11E removes first occupant");
        occupied = TrialSimulation.Restore(occupied.Checkpoint(), grid);
        occupied.Advance(1);
        check(occupied.Reservations.SequenceEqual(new[] { 1 }) && occupied.ReservationDirection == 1 &&
            occupied.ReservationReleases.Count == 0 && occupied.PendingReservations.Contains(2) &&
            occupied.Actors[2].At().SamePosition(P(31.5m,20.8m)), "FC-11E direction and waiting request survive nonfinal death");
        evidence.Add(new { id = "FC-11E", admitted = occupied.Reservations, pending = occupied.PendingReservations, occupied.ReservationDirection });

        var physical = Fixture(grid, TrialBranch.North,
            (TrialPoint.M(27,20.8m),TrialPoint.M(32,20.8m)), (TrialPoint.M(26,20.8m),TrialPoint.M(26,20.8m)),
            (TrialPoint.M(31.5m,20.8m),TrialPoint.M(25,20.8m)));
        physical.Advance(1);
        check(physical.Reservations.SequenceEqual(new[] { 0 }) && physical.WithdrawActor(0, true),
            "FC-11E living stationary occupant has no token");
        physical = TrialSimulation.Restore(physical.Checkpoint(), grid);
        physical.Advance(1);
        check(physical.ReservationDirection == 1 && physical.ReservationReleases.Count == 0 &&
            physical.Actors[2].At().SamePosition(P(31.5m,20.8m)), "FC-11E physical occupant prevents reversal");
        check(physical.WithdrawActor(1, false) && physical.ReservationReleases.Single().Cause == "Withdrawal",
            "FC-11E removing the physical occupant ends the cycle");

        var blocked = Fixture(grid, TrialBranch.North,
            (TrialPoint.M(31.499997m,20.8m),TrialPoint.M(31.5m,20.8m)),
            (TrialPoint.M(32.3m,20.8m),TrialPoint.M(30,20.8m)), (TrialPoint.M(33.2m,20.8m),TrialPoint.M(33.2m,20.8m)));
        blocked.DelayedActor = 1;
        blocked.DelayUntilUs = 2;
        blocked.Advance(2);
        check(blocked.ReservationReleases.Single().Cause == "Exit" && blocked.ReservationDirection == 0,
            "FC-11F direction free at the certified threshold");
        blocked = TrialSimulation.Restore(blocked.Checkpoint(), grid);
        blocked.Advance(1);
        check(blocked.Actors[1].At().SamePosition(P(32.3m,20.8m)) && blocked.Contacts.Single().PublishedUs == 3 &&
            blocked.Reservations.Count == 0 && blocked.PendingReservations.Contains(1),
            "FC-11F the exited actor still blocks the next cell geometrically");
        evidence.Add(new { id = "FC-11F", release = blocked.ReservationReleases.Single().TimeUs,
            contact = blocked.Contacts.Single().PublishedUs, admitted = blocked.Reservations, pending = blocked.PendingReservations });

        foreach (int direction in new[] { 1, -1 })
            foreach (long lateral in new[] { 0L, 200000L })
                AdmittedFollower(grid, check, evidence, direction, lateral);
    }

    private static void AdmittedFollower(TrialGrid grid, Action<bool, string> check, List<object> evidence, int direction, long lateral)
    {
        // GAMELAB-84: the stationary leader is exactly 800,000 µm ahead at K.
        const long mid = 27000000, z = 20800000, k = 89290, recovery = 1000000, persistent = 1100001;
        string id = $"FC-11 admitted follower {direction}/{lateral}";
        bool physical = lateral == 0;
        var leader = new TrialPoint(mid + 250012 * direction, z + lateral);
        var stop = new TrialRational(new TrialPoint(mid - 549988 * direction, z));
        var support = new TrialPoint(mid - 5700000 * direction, z);
        TrialSimulation New() => Fixture(grid, TrialBranch.North,
            (new TrialPoint(mid + 250000 * direction, leader.Z), leader),
            (new TrialPoint(mid - 800000 * direction, z), new TrialPoint(mid + 800000 * direction, z)),
            (support, support));
        bool LaneUnchanged(TrialSimulation sim) => sim.ReservationDirection == direction &&
            sim.Reservations.SequenceEqual(new[] { 0, 1 }) && sim.PendingReservations.Count == 0 &&
            sim.ReservationReleases.Count == 0;

        var bulk = New();
        bulk.Advance(k + persistent);
        var split = New();
        split.Advance(33333);
        split.Advance(k - 33334);
        split = TrialSimulation.Restore(split.Checkpoint(), grid);
        split.Advance(1);
        check(split.TimeUs == k && split.PresentationPosition(1).SamePosition(stop) &&
            split.Contacts.Count == 0 && split.Actors[1].BlockedUs == 0 && LaneUnchanged(split), $"{id}: safe prefix at K");

        split.Paused = true;
        split = TrialSimulation.Restore(split.Checkpoint(), grid);
        string paused = split.Fingerprint;
        split.Advance(2987351);
        check(split.Fingerprint == paused, $"{id}: pause at K adds no clock debt or contact");
        split.Paused = false;
        split.Advance(1);
        var opening = split.Contacts.SingleOrDefault();
        check(split.TimeUs == k + 1 && split.PresentationPosition(1).SamePosition(stop) &&
            split.AppliedPosition(1, new TrialFraction(2 * k + 1, 2)).SamePosition(stop) &&
            LaneUnchanged(split), $"{id}: applied pose and lane at K+1");
        check(split.Actors[1].State == (physical ? "SeparationWait" : "ReservationWait") &&
            split.Actors[1].BlockedUs == (physical ? 1 : 0), $"{id}: wait classification at K+1");
        check(physical ? opening?.PublishedUs == k + 1 && opening.Actor == 1 &&
            opening.Position.SamePosition(stop) && opening.Proposal.SafeThroughUs == k &&
            opening.Proposal.FirstInvalidUs == k + 1 && opening.Cause.Contacts.Single().Kind == TrialContactKind.Pair
            : opening == null, $"{id}: one Pair only for the physical contact");

        split = TrialSimulation.Restore(split.Checkpoint(), grid);
        split.Advance(recovery - 2);
        check(split.Actors[1].WaitUs == recovery - 1 && split.Actors[1].BlockedUs == (physical ? recovery - 1 : 0) &&
            split.Actors[1].Recovery == 0, $"{id}: charges exactly the elapsed blocked time before recovery");
        split.Advance(1);
        check(split.Actors[1].BlockedUs == (physical ? recovery : 0) &&
            split.Actors[1].Recovery == (physical ? 1 : 0), $"{id}: recovery only at the physical wait threshold");
        split = TrialSimulation.Restore(split.Checkpoint(), grid);
        split.Advance(41731);
        split.Advance(persistent - recovery - 41731);
        var follower = split.Actors[1];
        check(split.Fingerprint == bulk.Fingerprint && LaneUnchanged(split) && follower.At().SamePosition(stop),
            $"{id}: bulk and partitioned replay agree after recovery boundary");
        check(follower.WaitUs == persistent && (physical ? follower.BlockedUs >= persistent : follower.BlockedUs == 0) &&
            split.Contacts.Count == (physical ? 1 : 0), $"{id}: persistent wait with no duplicate opening");
        evidence.Add(new { id = "FC-11-admitted-follower", direction, lateral, safeUs = k, position = stop.ToString(),
            publishedUs = opening?.PublishedUs, contact = opening?.Cause.Contacts.Single().ToString(),
            split.TimeUs, follower.State, follower.BlockedUs, follower.WaitUs, follower.Recovery,
            contacts = split.Contacts.Count, admitted = split.Reservations, pending = split.PendingReservations,
            split.ReservationDirection });
    }
}
