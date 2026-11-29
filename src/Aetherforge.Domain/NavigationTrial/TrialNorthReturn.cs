using System;
using System.Collections.Generic;
using System.Linq;

namespace Aetherforge.Domain.NavigationTrial
{
    public enum TrialNorthReturnStage { None, FinishingCrossing, CrossingBack, Returned }

    public sealed partial class TrialSimulation
    {
        private const long NorthCenterZ = 20800000;
        private const long MaximumNorthDetour = 1500000;
        private NorthReturn? _northReturn;
        private int _northAlternativePending;
        private List<TrialNorthRecovery> _northRecovery = new List<TrialNorthRecovery>();
        public TrialNorthReturnStage NorthReturnStage => _northReturn?.Stage ?? TrialNorthReturnStage.None;
        public int NorthReturnDirection => _northReturn?.Direction ?? 0;
        public long? NorthReunitedUs => _northReturn?.ReunitedUs;
        public IReadOnlyList<int> NorthReturnRequests => _northReturn == null ? Array.Empty<int>() :
            Enumerable.Range(0, Actors.Length).Where(id => Includes(_northReturn.Requests, id)).ToArray();
        public IReadOnlyList<TrialNorthRecovery> NorthRecovery => _northRecovery.AsReadOnly();
        private bool NorthOccupied => Reservations.Count > 0 || _physicalHolders.Count > 0 ||
            Branch == TrialBranch.North && Actors.Any(actor =>
            {
                var pose = actor.At();
                return !actor.Removed && InLaneZ(pose) && pose.X > WestGate * pose.D && pose.X < EastGate * pose.D;
            });

        private sealed class NorthReturn
        {
            internal int Direction, Requests;
            internal long RequestedUs;
            internal long? ReunitedUs;
            internal TrialNorthReturnStage Stage = TrialNorthReturnStage.FinishingCrossing;
            internal bool LegInstalled;
            internal NorthReturn Copy() => (NorthReturn)MemberwiseClone();
            public override string ToString() => $"{Direction}:{Requests}:{RequestedUs}:{ReunitedUs}:{Stage}:{LegInstalled}";
        }

        public bool RequestNorthReturn(int actorId)
        {
            if (Paused || Complete || Hold.Length > 0 || Branch != TrialBranch.North ||
                ReservationDirection == 0 || !Reservations.Contains(actorId) ||
                LeashedActor >= 0 || _regrouping || _regroupRequested ||
                (_northReturn != null && _northReturn.Stage != TrialNorthReturnStage.FinishingCrossing))
                return false;

            _northReturn ??= new NorthReturn { Direction = ReservationDirection, RequestedUs = TimeUs };
            if (Includes(_northReturn.Requests, actorId)) return false;
            _northReturn.Requests |= 1 << actorId;
            return true;
        }

        private bool PrepareNorthReturn()
        {
            if (_northReturn == null || _northReturn.LegInstalled) return true;
            int direction = _northReturn.Stage == TrialNorthReturnStage.FinishingCrossing
                ? _northReturn.Direction : -_northReturn.Direction;
            if (InstallNorthLeg(direction))
            {
                _northReturn.LegInstalled = true;
                return true;
            }

            Hold = "NavigationBlocked";
            RecordNorthRecovery(null, "NoCertifiedReturnLeg");
            return false;
        }

        private void FinishNorthReturn()
        {
            if (!_northReturn!.LegInstalled || NorthOccupied || !Actors.All(actor => actor.Arrived)) return;
            if (_northReturn.Stage == TrialNorthReturnStage.FinishingCrossing)
            {
                _northReturn.ReunitedUs = TimeUs;
                _northReturn.Stage = TrialNorthReturnStage.CrossingBack;
                _northReturn.LegInstalled = false;
            }
            else
                _northReturn.Stage = TrialNorthReturnStage.Returned;
        }

        private bool InstallNorthLeg(int direction)
        {
            var order = Actors.Where(actor => !actor.Removed)
                .OrderByDescending(actor => direction * X(actor.At())).ThenBy(actor => actor.Id).ToArray();
            var routes = new List<TrialPoint>[order.Length];
            var entry = new TrialPoint(direction > 0 ? WestGate : EastGate, NorthCenterZ);
            // N3 and N0 are the middle slots. Rank keeps the nearest actor clear
            // of the exit and leaves every actor on the far side of the gate.
            long end = direction > 0 ? 34000000 : 20000000;
            for (int rank = 0; rank < order.Length; rank++)
            {
                var actor = order[rank];
                var goal = new TrialPoint(end - rank * direction * 1000000, NorthCenterZ);
                bool keepSegment = actor.SegmentUs > 0;
                if (actor.Reversing) return false;
                var from = keepSegment ? actor.Route[actor.Index] : actor.Anchor;
                var at = actor.At();
                // A straight unfinished segment may run past this rally slot.
                // Shorten it on the same axis at unchanged speed and phase.
                if (keepSegment && actor.Anchor.Z == goal.Z && from.Z == goal.Z &&
                    AtOrBeyond(new TrialRational(from), goal.X, direction) &&
                    direction * (goal.X * at.D - at.X) > 0)
                    from = goal;
                if ((Reservations.Contains(actor.Id) || _physicalHolders.Contains(actor.Id)) &&
                    (direction * (from.X - actor.Anchor.X) < 0 || direction * (goal.X - from.X) < 0))
                    return false;

                var route = keepSegment ? new List<TrialPoint> { actor.Anchor, from } : new List<TrialPoint> { from };
                long exit = direction > 0 ? EastGate : WestGate;
                var column = new TrialPoint(goal.X, from.Z);
                // On a late request, allies already outside N can approach from
                // the side. Align them with their slots before entering the
                // rally row, keeping their approaches clear of the last exit.
                if (AtOrBeyond(at, exit, direction) &&
                    direction * (from.X - exit) >= 0 &&
                    !column.Equals(from) && !column.Equals(goal) &&
                    Grid.Map.Segment(from, column) && Grid.Map.Segment(column, goal))
                    route.Add(column);
                else if (!Grid.Map.Segment(from, goal))
                {
                    if (AtOrBeyond(at, entry.X, direction) || !Grid.Map.Segment(from, entry) ||
                        !Grid.Map.Segment(entry, goal)) return false;
                    if (!from.Equals(entry)) route.Add(entry);
                }
                if (!route[route.Count - 1].Equals(goal)) route.Add(goal);
                routes[rank] = route;
                RequireRequestCapacity(actor);
            }

            for (int i = 0; i < order.Length; i++)
                SetNorthRoute(order[i], routes[i], order[i].SegmentUs);
            _plan = null;
            return true;
        }

        private void SetNorthRoute(TrialActor actor, List<TrialPoint> route, long segmentUs)
        {
            NextRequest(actor);
            actor.Route = route;
            actor.Index = 1;
            actor.Anchor = route[0];
            actor.Goal = route[route.Count - 1];
            actor.SegmentUs = segmentUs;
            actor.Search = null;
            actor.ReplanTail = false;
            actor.State = actor.Arrived ? "Arrived" : "Moving";
            _waitUntil[actor.Id] = 0;
            _waitKeys[actor.Id] = 0;
        }

        private bool InNorthRecovery(TrialActor actor)
        {
            var p = actor.At();
            return Branch == TrialBranch.North && LeashedActor < 0 &&
                (Reservations.Contains(actor.Id) || _physicalHolders.Contains(actor.Id) ||
                 p.X >= p.D * 20000000 && p.X <= p.D * 34000000 && InLaneZ(p));
        }

        private bool PreservesNorthPrefix(TrialActor actor, IReadOnlyList<TrialPoint> route)
        {
            if (!Reservations.Contains(actor.Id) && !_physicalHolders.Contains(actor.Id)) return true;
            int direction = ReservationDirection;
            long exit = direction > 0 ? EastGate : WestGate;
            for (int i = 1; i < route.Count && direction * (route[i - 1].X - exit) < 0; i++)
                if (direction * (route[i].X - route[i - 1].X) < 0) return false;
            return true;
        }

        private void TryNorthAlternatives()
        {
            int pending = _northAlternativePending;
            _northAlternativePending = 0;
            foreach (var actor in Actors)
            {
                if (!Includes(pending, actor.Id) || actor.Removed || actor.Arrived || actor.BlockedUs < 2000000) continue;
                var route = FindNorthDetour(actor);
                if (route == null)
                {
                    RecordNorthRecovery(actor, Obstructed ? "AllIntentsObstructed" : "NoCertifiedDetour");
                    continue;
                }

                SetNorthRoute(actor, route, 0);
                RecordNorthRecovery(actor, "Detour", route);
            }
        }

        private List<TrialPoint>? FindNorthDetour(TrialActor actor)
        {
            if (Obstructed || actor.Reversing) return null;
            var pose = actor.At();
            var start = pose.Rounded;
            if (!pose.SamePosition(new TrialRational(start)) || start.Equals(actor.Goal)) return null;

            int rank = Reservations.IndexOf(actor.Id);
            if (rank > 0 && !HasSpacing(Actors[Reservations[rank - 1]].At(),
                new TrialRational(actor.Goal), ReservationDirection, 800000)) return null;
            int direction = Direction(actor, pose);
            if (NorthOccupied && (rank >= 0 || _physicalHolders.Contains(actor.Id)) &&
                (direction != ReservationDirection || direction * (actor.Goal.X - start.X) < 0)) return null;

            foreach (long lateral in new[] { -250000L, 250000L, -500000L, 500000L, -750000L, 750000L })
            {
                var first = new TrialPoint(start.X, start.Z + lateral);
                var second = new TrialPoint(actor.Goal.X, first.Z);
                if (first.Equals(second) || second.Equals(actor.Goal)) continue;
                long length = TrialPoint.Length(start, first) + TrialPoint.Length(first, second) +
                    TrialPoint.Length(second, actor.Goal);
                if (length - TrialPoint.Length(start, actor.Goal) > MaximumNorthDetour) continue;
                if (!ClearNorthLeg(actor, start, first) || !ClearNorthLeg(actor, first, second) ||
                    !ClearNorthLeg(actor, second, actor.Goal)) continue;
                return new List<TrialPoint> { start, first, second, actor.Goal };
            }
            return null;
        }

        private bool ClearNorthLeg(TrialActor actor, TrialPoint start, TrialPoint end)
        {
            if (!Grid.Map.Segment(start, end)) return false;
            foreach (var other in Actors)
            {
                if (other.Id == actor.Id || other.Removed) continue;
                var at = other.At();
                if (!TrialRational.Swept(new TrialRational(start), new TrialRational(end), at, at)) return false;
            }
            return true;
        }

        private void RecordNorthRecovery(TrialActor? actor, string reason, List<TrialPoint>? route = null)
        {
            _northRecovery.Add(new TrialNorthRecovery(TimeUs, actor?.Id, actor?.BlockedUs ?? 0, reason,
                ReservationDirection, string.Join(",", Reservations), string.Join(";", route ?? actor?.Route ?? Enumerable.Empty<TrialPoint>())));
        }
    }

    public sealed class TrialNorthRecovery
    {
        public long TimeUs { get; }
        public int? Actor { get; }
        public long BlockedUs { get; }
        public string Reason { get; }
        public int Direction { get; }
        public string Tokens { get; }
        public string Route { get; }

        internal TrialNorthRecovery(long time, int? actor, long blocked, string reason, int direction, string tokens, string route)
        {
            TimeUs = time; Actor = actor; BlockedUs = blocked; Reason = reason; Direction = direction; Tokens = tokens; Route = route;
        }
        public override string ToString() => $"{TimeUs}:{Actor}:{BlockedUs}:{Reason}:{Direction}:{Tokens}:{Route}";
    }
}
