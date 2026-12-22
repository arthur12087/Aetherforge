using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Aetherforge.Domain.NavigationTrial
{
    public sealed class TrialMovementContact
    {
        public long PublishedUs { get; }
        public int Actor { get; }
        public long RequestKey { get; }
        public TrialRational Position { get; }
        public TrialContactResult Proposal { get; }
        public TrialContactResult Cause { get; }

        internal TrialMovementContact(long publishedUs, TrialActor actor, TrialContactResult proposal, TrialContactResult cause)
        {
            PublishedUs = publishedUs;
            Actor = actor.Id;
            RequestKey = actor.RequestKey;
            Position = actor.At();
            Proposal = proposal;
            Cause = cause;
        }

        public override string ToString() =>
            $"{PublishedUs}:{Actor}:{RequestKey}:{Position}:{Proposal.SafeThroughUs}:{Proposal.FirstInvalidUs}:" +
            string.Join(",", Proposal.Contacts) + ":" + string.Join(",", Cause.Contacts);
    }

    public sealed class TrialReservationRelease
    {
        public long TimeUs { get; }
        public int Direction { get; }
        public int Actor { get; }
        public string Cause { get; }

        internal TrialReservationRelease(long timeUs, int direction, int actor, string cause)
        { TimeUs = timeUs; Direction = direction; Actor = actor; Cause = cause; }

        public override string ToString() => $"{TimeUs}:{Direction}:{Actor}:{Cause}";
    }

    public sealed partial class TrialSimulation
    {
        private const long WestGate = 22500000;
        private const long EastGate = 31500000;
        private bool _tickMoving;
        private long _clockWitnessUs;
        private MotionPlan? _plan;
        private long[] _waitUntil = new long[3];
        private long[] _waitKeys = new long[3];
        private long[] _intentWaitPriority = new long[3];
        private List<TrialMovementContact> _contacts = new List<TrialMovementContact>();
        private List<int> _pendingReservations = new List<int>();
        private List<int> _physicalHolders = new List<int>();
        private List<TrialReservationRelease> _releases = new List<TrialReservationRelease>();
        public IReadOnlyList<TrialMovementContact> Contacts => _contacts.AsReadOnly();
        public IReadOnlyList<int> PendingReservations => _pendingReservations.AsReadOnly();
        public IReadOnlyList<TrialReservationRelease> ReservationReleases => _releases.AsReadOnly();

        private sealed class MotionPlan
        {
            internal readonly long Start, End, RetryAt;
            internal readonly TrialTrajectory[] Paths;
            internal readonly int MoveMask, AdmitMask, Direction;
            internal readonly int[] Order;
            internal readonly string?[] Wait;
            internal readonly TrialContactResult? Proposal;
            internal readonly TrialContactResult?[] Causes;
            internal readonly long[,] Bounds;
            internal readonly long[] Keys;
            internal readonly TrialPoint?[] Waypoints;
            internal readonly bool[] Reversing;
            internal readonly bool Obstructed;
            internal readonly int DelayedActor;
            internal readonly long DelayUntilUs;

            internal MotionPlan(TrialSimulation sim, long end, long retryAt, TrialTrajectory[] paths,
                int moveMask, int admitMask, int direction, int[] order, string?[] wait, TrialContactResult? proposal,
                TrialContactResult?[] causes, long[,] bounds)
            {
                Start = sim.TimeUs;
                End = end;
                RetryAt = retryAt;
                Paths = paths;
                MoveMask = moveMask;
                AdmitMask = admitMask;
                Direction = direction;
                Order = order;
                Wait = wait;
                Proposal = proposal;
                Causes = causes;
                Bounds = bounds;
                Keys = sim.Actors.Select(actor => actor.RequestKey).ToArray();
                Waypoints = sim.Actors.Select(Waypoint).ToArray();
                Reversing = sim.Actors.Select(actor => actor.Reversing).ToArray();
                Obstructed = sim.Obstructed;
                DelayedActor = sim.DelayedActor;
                DelayUntilUs = sim.DelayUntilUs;
            }

            internal bool IsCurrent(TrialSimulation sim) =>
                sim.Obstructed == Obstructed && sim.DelayedActor == DelayedActor && sim.DelayUntilUs == DelayUntilUs &&
                sim.Actors.All(a => a.RequestKey == Keys[a.Id] && a.Reversing == Reversing[a.Id] &&
                    Nullable.Equals(Waypoint(a), Waypoints[a.Id]) && a.At().SamePosition(Paths[a.Id].At(sim.TimeUs)));

            private static TrialPoint? Waypoint(TrialActor actor) =>
                actor.Index < actor.Route.Count ? actor.Route[actor.Reversing ? actor.Index - 1 : actor.Index] : (TrialPoint?)null;
        }

        private static bool Includes(int mask, int actor) => (mask & (1 << actor)) != 0;

        private void AdvanceMotion(long limit, long boundary)
        {
            while (TimeUs < limit && Hold.Length == 0)
            {
                if (_plan != null && !_plan.IsCurrent(this))
                {
                    _plan = null;
                    Array.Clear(_waitUntil, 0, _waitUntil.Length);
                }
                var plan = _plan ??= PlanMotion(boundary);
                long until = Math.Min(limit, plan.End);
                ApplyMotion(plan, until);
            }
        }

        private MotionPlan PlanMotion(long end)
        {
            var paths = Actors.Select(a => a.Trajectory(TimeUs)).ToArray();
            var from = Actors.Select(a => a.At()).ToArray();
            var wait = new string?[3];
            var causes = new TrialContactResult?[3];
            int eligible = 0;
            int entering = 0;
            var direction = Actors.Select(a => Direction(a, from[a.Id])).ToArray();

            foreach (var a in Actors)
            {
                int id = a.Id;
                if (a.Removed || a.Index >= a.Route.Count) continue;
                if (_waitKeys[id] != a.RequestKey) _waitUntil[id] = 0;
                if (LeashedActor >= 0 && id != LeashedActor) wait[id] = "LeashWitness";
                else if (id == DelayedActor && TimeUs < DelayUntilUs)
                {
                    wait[id] = "ControlledDelay";
                    end = Math.Min(end, DelayUntilUs);
                }
                else if (a.Search != null && a.Search.RequestKey != a.RequestKey) wait[id] = "RequestCancelled";
                else if (Obstructed && !a.Reversing && !_regrouping) wait[id] = "Blocked";
                else if (_waitUntil[id] > TimeUs)
                {
                    wait[id] = "SeparationWait";
                    end = Math.Min(end, _waitUntil[id]);
                }
                else
                {
                    eligible |= 1 << id;
                    end = Math.Min(end, paths[id].ArrivalUs.Ceiling());
                }
            }

            if (LeashedActor >= 0 && Includes(eligible, LeashedActor))
            {
                var a = Actors[LeashedActor];
                if (!a.LeashReturning && !WithinLeash(a, paths[a.Id].At(end)))
                {
                    a.LeashReturning = true;
                    a.Reversing = a.SegmentUs > 0;
                    a.State = "LeashReturning";
                    paths[a.Id] = a.Trajectory(TimeUs);
                    if (a.Reversing) end = Math.Min(end, paths[a.Id].ArrivalUs.Ceiling());
                    else
                    {
                        eligible &= ~(1 << a.Id);
                        if (a.Index > 1)
                        {
                            a.Index--;
                            a.SegmentUs = a.Duration;
                            a.Reversing = true;
                            a.ReverseFromWaypoint = true;
                            paths[a.Id] = a.Trajectory(TimeUs);
                        }
                        else
                        {
                            a.Route.Clear();
                            a.State = "LeashReturned";
                        }
                    }
                }
            }

            if (Branch == TrialBranch.North)
            {
                foreach (var a in Actors)
                {
                    int id = a.Id;
                    if (!Includes(eligible, id)) continue;
                    if (Reservations.Contains(id) || _physicalHolders.Contains(id))
                    {
                        long? exit = GateTime(paths[id], ReservationDirection > 0 ? EastGate : WestGate, ReservationDirection, end);
                        if (exit.HasValue && exit > TimeUs) end = Math.Min(end, exit.Value);
                        if (Reservations.Contains(id)) continue;
                    }
                    int dir = direction[id];
                    long gate = dir > 0 ? WestGate : EastGate;
                    if (OccupiesLane(from[id], dir)) continue;
                    long? entry = GateTime(paths[id], gate, dir, end, true);
                    if (entry.HasValue && entry > TimeUs) end = Math.Min(end, entry.Value);
                }

                foreach (var a in Actors)
                {
                    int id = a.Id;
                    if (!Includes(eligible, id) || Reservations.Contains(id)) continue;
                    int dir = direction[id];
                    long gate = dir > 0 ? WestGate : EastGate;
                    var next = paths[id].At(checked(TimeUs + 1));
                    if (OccupiesLane(from[id], dir) ||
                        (OccupiesLane(next, dir) && AtOrBeyond(next, gate, dir) && next.X * from[id].D != from[id].X * next.D))
                        entering |= 1 << id;
                }
            }

            var order = Actors.Where(a => !a.Removed)
                .OrderBy(a => Reservations.Contains(a.Id) ? 0 : OccupiesLane(from[a.Id], direction[a.Id]) && !OnEntry(from[a.Id], direction[a.Id]) ? 1 : 2)
                .ThenBy(a => Reservations.Contains(a.Id) ? Reservations.IndexOf(a.Id) : 0)
                .ThenBy(a => OccupiesLane(from[a.Id], direction[a.Id]) && !OnEntry(from[a.Id], direction[a.Id])
                    ? -direction[a.Id] * (long)(from[a.Id].X / from[a.Id].D)
                    : NearEntrance(a, from[a.Id]) ? EntranceDistance(a, from[a.Id]) : long.MaxValue)
                .ThenByDescending(a => Math.Max(_intentWaitPriority[a.Id], Math.Max(a.WaitUs, a.BlockedUs)))
                .ThenBy(a => a.Id).Select(a => a.Id).ToArray();

            _pendingReservations.RemoveAll(id => Actors[id].Removed || Actors[id].Arrived || Reservations.Contains(id) ||
                !NearEntrance(Actors[id], from[id]));
            foreach (int id in order)
                if (Branch == TrialBranch.North && !Reservations.Contains(id) && !_pendingReservations.Contains(id) &&
                    (Includes(entering, id) || (Includes(eligible, id) && NearEntrance(Actors[id], from[id]) &&
                        !AtOrBeyond(from[id], direction[id] > 0 ? EastGate : WestGate, direction[id]))))
                    _pendingReservations.Add(id);

            var bounds = new long[3, 3];
            for (int i = 0; i < Actors.Length; i++)
                for (int j = i + 1; j < Actors.Length; j++)
                    if (!Actors[i].Removed && !Actors[j].Removed)
                        bounds[i,j] = bounds[j,i] = DistanceBound(Actors[i], Actors[j]);

            TrialTrajectory[] Candidate(int mask) =>
                paths.Select((path, id) => Includes(mask, id) ? path : path.Stop(TimeUs)).ToArray();

            // Mask order represents the lexicographic permissions in encounter priority.
            IEnumerable<int> Masks(int allowed)
            {
                for (int value = (1 << order.Length) - 1; value >= 0; value--)
                {
                    int mask = 0;
                    for (int position = 0; position < order.Length; position++)
                        if (Includes(value, order.Length - position - 1)) mask |= 1 << order[position];
                    if ((mask & ~allowed) == 0) yield return mask;
                }
            }

            bool Reserve(int mask, long through, out int selectedDirection)
            {
                selectedDirection = ReservationDirection;
                var queue = new List<int>(Reservations);
                foreach (int id in order)
                {
                    if (!Includes(mask & entering, id)) continue;
                    int dir = direction[id];
                    if (selectedDirection != 0 && selectedDirection != dir) return false;
                    int ahead = queue.Count == 0 ? -1 : queue[queue.Count - 1];
                    if (ahead < 0)
                    {
                        // An actor physically inside also has priority, even before
                        // its first token or while delayed at the start of a fixture.
                        ahead = order.Where(other => other != id && OccupiesLane(from[other], direction[other]) &&
                            !OnEntry(from[other], direction[other]) &&
                            (direction[other] != dir || dir * (X(from[other]) - X(from[id])) > 0))
                            .DefaultIfEmpty(-1).First();
                        if (ahead >= 0 && direction[ahead] != dir) return false;
                    }
                    if (ahead >= 0 && !HasSpacing(from[ahead], from[id], dir, 900000)) return false;
                    queue.Add(id);
                    selectedDirection = dir;
                }
                for (int i = 1; i < queue.Count; i++)
                {
                    int ahead = queue[i - 1], follower = queue[i];
                    var p = Includes(mask, ahead) ? paths[ahead] : paths[ahead].Stop(TimeUs);
                    var q = Includes(mask, follower) ? paths[follower] : paths[follower].Stop(TimeUs);
                    foreach (var time in TrialFirstContact.Cuts(TimeUs, through, p, q))
                        if (!HasSpacing(p.At(time), q.At(time), selectedDirection, 800000))
                            return false;
                }
                return true;
            }

            bool Cohesive(int mask, long through)
            {
                if (LeashedActor >= 0) return true;
                var travel = new long[3];
                foreach (int id in order)
                    if (Includes(mask, id)) travel[id] = TrialPoint.Length(from[id].Rounded, paths[id].At(through).Rounded) + 4;
                for (int i = 0; i < order.Length; i++)
                    for (int j = i + 1; j < order.Length; j++)
                    {
                        int a = order[i], b = order[j];
                        if ((Includes(mask, a) || Includes(mask, b)) && bounds[a,b] > 8000000 - travel[a] - travel[b])
                            return false;
                    }
                return true;
            }

            TrialContactResult Query(int mask, long through)
            {
                var trajectories = Candidate(mask);
                return TrialFirstContact.QueryMovement(Grid.Map, trajectories, Actors.Select(a => !a.Removed).ToArray(), TimeUs, through);
            }

            int SelectByRules(int allowed, long through, out int dir)
            {
                foreach (int mask in Masks(allowed))
                    if (Reserve(mask, through, out dir) && Cohesive(mask, through)) return mask;
                dir = ReservationDirection;
                return 0;
            }

            long retryAt = end;
            if (entering == 0 && Reservations.Count > 1 && !Reserve(eligible, end, out _))
            {
                long safe = TimeUs;
                long unsafeTime = end;
                while (safe + 1 < unsafeTime)
                {
                    long mid = safe + (unsafeTime - safe) / 2;
                    if (Reserve(eligible, mid, out _)) safe = mid;
                    else unsafeTime = mid;
                }
                if (safe > TimeUs) end = safe;
            }
            long horizon = entering == 0 ? end : Math.Min(end, checked(TimeUs + 1));
            int chosen = SelectByRules(eligible, horizon, out int reservation);
            var proposed = Query(chosen, horizon);
            if (proposed.InvalidStart) throw new InvalidOperationException("Invalid first-contact starting pose");

            if (proposed.Blocked)
            {
                if (proposed.SafeThroughUs > TimeUs) horizon = proposed.SafeThroughUs;
                else
                {
                    horizon = checked(TimeUs + 1);
                    int original = chosen;
                    foreach (int candidate in Masks(eligible))
                    {
                        if (!Reserve(candidate, horizon, out int dir) || !Cohesive(candidate, horizon)) continue;
                        if (Query(candidate, horizon).Blocked) continue;
                        chosen = candidate;
                        reservation = dir;
                        break;
                    }
                    foreach (int id in order)
                    {
                        if (!Includes(original, id) || Includes(chosen, id)) continue;
                        var cause = Query(chosen | (1 << id), horizon);
                        if (cause.Blocked) causes[id] = cause;
                    }
                }
            }
            else if (entering != 0 && (chosen & entering) == 0)
            {
                // Nobody can enter on this cell. Advance the other actors to the
                // next anchored boundary or to the first spacing change that allows admission.
                if (Reservations.Count > 0 && Includes(chosen, Reservations[Reservations.Count - 1]))
                {
                    int last = Reservations[Reservations.Count - 1];
                    foreach (int id in order)
                    {
                        if (!Includes(entering, id) || direction[id] != ReservationDirection) continue;
                        var target = X(from[id]) + ReservationDirection * 900000L;
                        var arrival = CrossX(paths[last], target, ReservationDirection, end);
                        if (arrival is TrialFraction t && t > TimeUs) end = Math.Min(end, t.Ceiling());
                    }
                }
                horizon = end;
                chosen = SelectByRules(eligible & ~entering, horizon, out reservation);
                var follow = Query(chosen, horizon);
                if (follow.Blocked && follow.SafeThroughUs > TimeUs) horizon = follow.SafeThroughUs;
                else if (follow.Blocked)
                {
                    horizon = checked(TimeUs + 1);
                    proposed = follow;
                    foreach (int candidate in Masks(eligible & ~entering))
                    {
                        if (!Reserve(candidate, horizon, out int dir) || !Cohesive(candidate, horizon) || Query(candidate, horizon).Blocked) continue;
                        chosen = candidate;
                        reservation = dir;
                        break;
                    }
                    foreach (int id in order)
                    {
                        if (!Includes(eligible & ~entering, id) || Includes(chosen, id)) continue;
                        var cause = Query(chosen | (1 << id), horizon);
                        if (cause.Blocked) causes[id] = cause;
                    }
                }
            }

            // An admitted follower can violate the lane gap and disk clearance
            // on the same cell. Diagnose its rejected intent against the chosen
            // trajectories while leaving the movement and token masks intact.
            long firstCell = checked(TimeUs + 1);
            for (int i = 1; i < Reservations.Count; i++)
            {
                int id = Reservations[i];
                if (!Includes(eligible, id) || Includes(chosen, id) || causes[id] != null) continue;
                int withFollower = chosen | (1 << id);
                if (Reserve(withFollower, firstCell, out _)) continue;
                var cause = Query(withFollower, firstCell);
                if (!cause.Contacts.Any(contact => contact.Kind == TrialContactKind.Pair &&
                    (contact.FirstActor == id || contact.SecondActor == id))) continue;
                causes[id] = cause;
                horizon = firstCell;
            }

            if ((chosen & entering) == 0 && entering != 0 && causes.Any(cause => cause != null))
                retryAt = Math.Max(retryAt, horizon);
            foreach (int id in order)
            {
                if (!Includes(eligible, id) || Includes(chosen, id)) continue;
                if (causes[id] != null) wait[id] = "SeparationWait";
                else if (!Reserve(chosen | (1 << id), horizon, out _) || Includes(entering, id)) wait[id] = "ReservationWait";
                else wait[id] = "CohesionWait";
            }

            // Recovery transitions are tied to elapsed eligible wait, even when
            // the caller stops in the middle of an anchored intention window.
            foreach (var a in Actors)
            {
                if (wait[a.Id] != "SeparationWait" && wait[a.Id] != "Blocked") continue;
                long threshold = a.Retrying ? 1000000 : a.Recovery == 0 ? 1000000 : a.Recovery == 1 ? 2000000 : a.Recovery == 2 ? 5000000 : 8000000;
                if (a.BlockedUs < threshold) horizon = Math.Min(horizon, checked(TimeUs + threshold - a.BlockedUs));
            }

            return new MotionPlan(this, horizon, retryAt, Candidate(chosen), chosen, chosen & entering,
                reservation, order, wait, proposed.Blocked ? proposed : null, causes, bounds);
        }

        private void ApplyMotion(MotionPlan plan, long until)
        {
            long previous = TimeUs;
            long elapsed = until - previous;
            TimeUs = until;
            foreach (var a in Actors)
            {
                int id = a.Id;
                if (Includes(plan.MoveMask, id))
                {
                    a.WaitUs = 0;
                    _waitUntil[id] = 0;
                    _waitKeys[id] = 0;
                    bool reversed = a.Reversing;
                    a.Move(elapsed);
                    if (reversed && a.Route.Count == 0 && !a.LeashReturning)
                    {
                        if (_postMovement) SetNorthRoute(a,new List<TrialPoint>{a.Anchor},0);
                        else Replan(a, a.Anchor);
                    }
                }
                else if (plan.Wait[id] is string state)
                {
                    a.State = state;
                    if (state == "SeparationWait" || state == "ReservationWait" || state == "CohesionWait")
                        a.WaitUs = checked(a.WaitUs + elapsed);
                    if (state == "SeparationWait" || state == "Blocked")
                    {
                        long request = a.RequestKey;
                        if (_postMovement) a.BlockedUs += elapsed;
                        else Recover(a, elapsed);
                        if (state == "SeparationWait" && a.RequestKey != request &&
                            _waitKeys[id] == request && Reservations.IndexOf(id) > 0)
                        {
                            // The recovery search changes the key while the
                            // admitted follower still has the same blocked intent.
                            _waitKeys[id] = a.RequestKey;
                            _waitUntil[id] = 0;
                        }
                    }
                }
            }

            if (previous == plan.Start)
            {
                if (plan.Wait.Contains("CohesionWait")) CohesionWaits++;
                foreach (int id in plan.Order)
                {
                    if (Includes(plan.AdmitMask, id))
                    {
                        Reservations.Add(id);
                        _physicalHolders.Remove(id);
                        _pendingReservations.Remove(id);
                        ReservationDirection = plan.Direction;
                        PeakReservations = Math.Max(PeakReservations, Reservations.Count);
                    }
                    if (plan.Causes[id] is TrialContactResult cause)
                    {
                        var a = Actors[id];
                        if (_waitKeys[id] != a.RequestKey)
                        {
                            _contacts.Add(new TrialMovementContact(until, a, plan.Proposal ?? cause, cause));
                            CollisionWaits++;
                        }
                        _waitUntil[id] = plan.RetryAt;
                        _waitKeys[id] = a.RequestKey;
                    }
                }
            }

            var before = plan.Paths.Select(path => path.At(plan.Start)).ToArray();
            var poses = Actors.Select(a => a.At()).ToArray();
            var span = new MotionSpan { Start = plan.Start, Duration = until - plan.Start, From = before, To = poses, Paths = plan.Paths };
            if (_motion.Count > 0 && _motion[_motion.Count - 1].Start == plan.Start) _motion[_motion.Count - 1] = span;
            else _motion.Add(span);

            // Only a confirmed prefix can release a token. Preserve the rest of
            // the admitted queue and all live pending requests in their order.
            foreach (int id in Reservations.Concat(_physicalHolders).ToArray())
                if (AtOrBeyond(poses[id], ReservationDirection > 0 ? EastGate : WestGate, ReservationDirection))
                    ReleaseReservation(id, "Exit");

            for (int i = 0; i < Actors.Length; i++)
                for (int j = i + 1; j < Actors.Length; j++)
                {
                    long moved = TrialPoint.Length(before[i].Rounded, poses[i].Rounded) +
                        TrialPoint.Length(before[j].Rounded, poses[j].Rounded) + 8;
                    long cached = plan.Bounds[i,j];
                    long carried = cached <= long.MaxValue - moved ? cached + moved : long.MaxValue;
                    if (Actors[i].Removed || Actors[j].Removed) carried = long.MaxValue;
                    else if (until == plan.End && carried >= 7000000)
                        carried = Math.Min(carried, FreshDistanceBound(Actors[i], Actors[j]));
                    _pairBounds[i,j] = _pairBounds[j,i] = carried;
                    _pairCertificates[i,j] = new PairCertificate(poses[i], poses[j], carried);
                }

            if (_regrouping && !Actors.Any(a => a.Search?.Status == TrialSearchStatus.Pending))
            {
                _regroupUs += elapsed;
                if (_regroupUs >= 8000000) Hold = "NavigationBlocked";
            }
            if (until == plan.End || Hold.Length > 0) _plan = null;
        }

        public bool WithdrawActor(int id, bool died)
        {
            if (Paused || id < 0 || id >= Actors.Length || Actors[id].Removed) return false;
            var a = Actors[id];
            a.Removed = true;
            a.Search = null;
            a.ReplanTail = false;
            a.State = "Withdrawn";
            _pendingReservations.Remove(id);
            ReleaseReservation(id, died ? "Death" : "Withdrawal");
            _plan = null;
            Array.Clear(_waitUntil, 0, _waitUntil.Length);
            return true;
        }

        private void ReleaseReservation(int id, string cause)
        {
            if (!Reservations.Remove(id) && !_physicalHolders.Remove(id)) return;
            // Any change in the queue is a relevant revalidation boundary.
            Array.Clear(_waitUntil, 0, _waitUntil.Length);
            if (Reservations.Count != 0 || _physicalHolders.Count != 0) return;
            _physicalHolders.AddRange(Actors.Where(a => a.Id != id && !a.Removed && InLane(a.At()) &&
                X(a.At()) > WestGate && X(a.At()) < EastGate).Select(a => a.Id));
            if (_physicalHolders.Count > 0) return;
            _releases.Add(new TrialReservationRelease(TimeUs, ReservationDirection, id, cause));
            ReservationDirection = 0;
        }

        private bool WithinLeash(TrialActor a, TrialRational to)
        {
            var p = to.Rounded;
            long cost = TrialPoint.Length(a.Route[a.Index-1], p) + 4;
            for (int k = 1; k < a.Index; k++) cost += TrialPoint.Length(a.Route[k-1], a.Route[k]);
            return cost <= 6000000 && p.X >= _leashArea.X0 + 450004 && p.X <= _leashArea.X1 - 450004 &&
                p.Z >= _leashArea.Z0 + 450004 && p.Z <= _leashArea.Z1 - 450004;
        }

        private static TrialFraction X(TrialRational p) => new TrialFraction(p.X, p.D);
        private static bool HasSpacing(TrialRational ahead, TrialRational follower, int direction, long minimum) =>
            direction * (ahead.X * follower.D - follower.X * ahead.D) >= minimum * ahead.D * follower.D;
        private static bool AtOrBeyond(TrialRational p, long gate, int dir) => dir * (p.X - gate * p.D) >= 0;
        private static bool InLaneZ(TrialRational p) => p.Z >= 20000000 * p.D && p.Z <= 21600000 * p.D;
        private static bool OccupiesLane(TrialRational p, int dir) =>
            InLane(p) && X(p).CompareTo(dir > 0 ? EastGate : WestGate) != 0;
        private static bool OnEntry(TrialRational p, int dir) => X(p).CompareTo(dir > 0 ? WestGate : EastGate) == 0;

        private static TrialFraction? CrossX(TrialTrajectory path, TrialFraction target, int direction, long end)
        {
            var p = X(path.From);
            var q = X(path.To);
            if (direction * (target - p) < 0 || direction * (q - target) < 0 || p.CompareTo(q) == 0) return null;
            var time = path.StartUs + (path.ArrivalUs - path.StartUs) * (target - p) / (q - p);
            return time <= end ? time : (TrialFraction?)null;
        }

        private static long? GateTime(TrialTrajectory path, long gate, int direction, long end, bool entry = false)
        {
            var time = CrossX(path, gate, direction, end);
            if (!(time is TrialFraction t) || entry && !InLaneZ(path.At(t))) return null;
            return entry ? t.Floor() : t.Ceiling();
        }
    }
}
