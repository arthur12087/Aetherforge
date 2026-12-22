using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Aetherforge.Domain.NavigationTrial
{
    public sealed partial class TrialEncounter
    {
        private const long DecisionUs = 100000, CommitmentUs = 600000, PriorityCost = 1000000000000;
        private const long NoPathRecoveryUs = 1000000, NoPathHoldUs = 8000000;
        private static readonly long[][] Rings =
        {
            new[]{1250000L}, new[]{4000000L,3500000,4500000}, new[]{3500000L,3000000,4000000},
            new[]{4000000L,5000000,3000000,6000000}
        };
        private TrialSimulation _movement;
        private TrialPoint _sentry;
        private PostIntent[] _intents = { new PostIntent(), new PostIntent(), new PostIntent() };
        private long[] _heading = new long[4];
        private int[] _turnGoal = new int[4], _aim = new int[4];
        private bool[] _onPost = new bool[3];
        private long _nextDecision;
        private int _searchCursor;
        private List<string> _postTrace = new List<string>();
        public IReadOnlyList<string> PostTrace => _postTrace.AsReadOnly();
        public string Hold { get; private set; } = "";
        public bool Paused { get; set; }
        public int PostBudget { get; set; } = 512;
        public int PeakPostExpansions { get; private set; }
        public int TotalPostExpansions { get; private set; }
        public TrialRational Position(int id) => id == Sentry ? new TrialRational(_sentry) : _movement.Actors[id].At();
        public TrialPoint Post(int id) => id == Sentry ? _sentry : _intents[id].Goal ?? _movement.Actors[id].Goal;
        public int Heading(int id) => TrialYaw.Millidegrees(_heading[id]);
        public string PostStatus(int id) => _intents[id].Status;
        public long PostRequest(int id) => _intents[id].Key;

        private sealed class PostIntent
        {
            internal TrialPoint? Goal;
            internal TrialPoint Objective, Origin;
            internal int Focus = -1;
            internal long Key, Since, Until;
            internal long NoPathSince = -1, NoPathDeadline;
            internal string Status = "Unassigned";
            internal string SearchInputs = "";
            internal TrialSearch? Search;
            internal List<TrialPoint>? Path;
            internal PostIntent Copy()
            {
                var copy = (PostIntent)MemberwiseClone();
                copy.Search = Search?.Clone();
                return copy;
            }
            public override string ToString() => $"{Key}:{Focus}:{Objective}:{Origin}:{Goal}:{Since}:{Until}:{Status}:" +
                $"{NoPathSince}:{NoPathDeadline}:{SearchInputs}:" +
                $"{Search?.Fingerprint}:{(Path == null ? "" : string.Join(";", Path))}";
        }

        private void DecidePosts()
        {
            // Publish/reserve in role order. Pending actors retain their frontier.
            for (int id = 0; id < Sentry; id++)
            {
                if (_hp[id] == 0 || _actions[id].HasValue) continue;
                int focus = id != Alchemist ? Sentry : !_impactRegression ? SupportFocus : Patient();
                if (focus < 0) focus = Sentry;
                var intent = _intents[id];
                var center = Position(focus).Rounded;
                bool changed = intent.Focus != focus;
                long dx = intent.Objective.X - center.X, dz = intent.Objective.Z - center.Z;
                bool displaced = dx * dx + dz * dz >= 500000L * 500000;
                bool invalid = intent.Status == "Reserved" && Reject(id, intent.Goal!.Value, focus) != null;
                var actor = _movement.Actors[id];
                bool blocked = actor.BlockedUs >= 1000000;
                bool healHere = CanHealAtAnchor(id, focus);
                if (!_impactRegression && id == Alchemist && changed && intent.Status == "PathPending")
                {
                    intent.Status = "Stale";
                    intent.Search = null;
                    intent.Goal = null;
                    intent.Path = null;
                }
                // The displacement threshold protects a reservation. A failed
                // query can be retried when its inputs change by any amount.
                long recoveryAt = intent.NoPathSince + NoPathRecoveryUs;
                bool noPath = intent.Status == "NoPath";
                bool recover = noPath && intent.Since < recoveryAt && TimeUs >= recoveryAt && recoveryAt < intent.NoPathDeadline;
                bool recheck = noPath && intent.SearchInputs != PostSearchInputs(id);
                bool relocate = !noPath && displaced && TimeUs >= intent.Until;
                // A first assignment waits for the earlier role's recovery
                // window. Existing posts keep their commitment and movement.
                if ((intent.Key == 0 || intent.Status == "Stale" || changed || invalid || blocked || relocate || recover || recheck) &&
                    (healHere || !_intents.Take(id).Where((post, slot) => _hp[slot] > 0).Any(post =>
                        post.Status == "PathPending" ||
                        intent.Key == 0 && post.Status == "NoPath" && TimeUs < post.NoPathSince + NoPathRecoveryUs)))
                {
                    string reason = changed ? "Focus" : invalid ? "InvalidPost" : blocked ? "Blocked" :
                        recover ? "NoPathRecovery" : recheck ? "NoPathInputsChanged" : relocate ? "Displaced" : "Initial";
                    RequestPost(id, focus, center, reason, blocked);
                }
                PublishPost(id);
            }

            int budget = Math.Max(0, Math.Min(8192, PostBudget)), spent = 0, idle = 0;
            while (spent < budget && idle < 3)
            {
                int id = _searchCursor;
                _searchCursor = (_searchCursor + 1) % 3;
                var search = _intents[id].Search;
                if (_hp[id] == 0 || _actions[id].HasValue || search?.Status != TrialSearchStatus.Pending) { idle++; continue; }
                spent += search.Expand(_movement.Grid, 1);
                idle = 0;
            }
            TotalPostExpansions += spent;
            PeakPostExpansions = Math.Max(PeakPostExpansions, spent);
            for (int id = 0; id < Sentry; id++)
            {
                PublishPost(id);
                var intent = _intents[id];
                if (_hp[id] > 0 && intent.Search?.Status == TrialSearchStatus.Pending && TimeUs - intent.Since >= 2000000)
                {
                    Hold = "NavigationBudgetExceeded";
                    Trace(id, Hold);
                }
                _onPost[id] = _hp[id] > 0 && intent.Status == "Reserved" && _movement.Actors[id].Arrived;
            }
            if (Hold.Length > 0) return;
            for (int id = 0; id < Sentry; id++)
            {
                var intent = _intents[id];
                if (_hp[id] == 0 || intent.Status != "NoPath" || TimeUs < intent.NoPathDeadline) continue;
                Hold = "NavigationBlocked";
                Trace(id, $"{Hold} NoPath since={intent.NoPathSince} target={intent.Focus} objective={intent.Objective}");
                break;
            }
        }

        public bool ResumePostRecovery()
        {
            if (Paused || Hold != "NavigationBlocked") return false;
            for (int id = 0; id < Sentry; id++)
            {
                var intent = _intents[id];
                if (_hp[id] == 0 || intent.Status != "NoPath") continue;
                intent.NoPathSince = TimeUs;
                intent.NoPathDeadline = TimeUs + NoPathRecoveryUs;
                intent.SearchInputs = "";
                Trace(id, "ResumeNoPath");
            }
            Hold = "";
            return true;
        }

        private string PostSearchInputs(int id) => string.Join("|", Enumerable.Range(0, Sentry + 1).Select(slot =>
            _hp[slot] == 0 ? "-" : $"{Position(slot)}:{(slot < Sentry && slot != id ? _intents[slot].Goal : null)}"));

        private void RequestPost(int id, int focus, TrialPoint center, string reason, bool blocked)
        {
            var intent = _intents[id];
            intent.Origin = _movement.EndPostIntent(id, blocked);
            _movement.Actors[id].BlockedUs = 0;
            intent.Focus = focus; intent.Objective = center; intent.Key++; intent.Since = TimeUs;
            intent.Until = TimeUs + CommitmentUs; intent.Goal = null; intent.Path = null; intent.Search = null;
            intent.SearchInputs = PostSearchInputs(id);

            // A valid stationary cure can use the position already occupied.
            if (CanHealAtAnchor(id, focus))
            {
                intent.Goal = intent.Origin;
                intent.Path = new List<TrialPoint> { intent.Origin };
                intent.Status = "PathPending";
                Trace(id, $"Request {intent.Key} {reason} target={focus} current healing post");
                return;
            }

            var ordered = CandidatePosts(id, focus, center);
            var rejects = new SortedDictionary<string, int>();
            var goals = new List<(TrialPoint Point, long Penalty)>();
            foreach (var position in ordered)
            {
                var why = Reject(id, position, focus);
                if (why != null) { rejects.TryGetValue(why, out int n); rejects[why] = n + 1; continue; }
                long penalty = id == 2 ? SupportPenalty(position) : 0;
                goals.Add((position, penalty));
            }
            Trace(id, $"Request {intent.Key} {reason} target={focus} choice={goals.Count} " +
                string.Join(",", rejects.Select(item => $"{item.Key}={item.Value}")));
            if (goals.Count == 0) { PostNoPath(id); return; }

            var reserved = _intents.Where((post, slot) => slot != id && _hp[slot] > 0 && post.Goal.HasValue)
                .Select(post => post.Goal!.Value).Append(_sentry).ToArray();
            var first = goals.OrderBy(g => g.Penalty).ThenBy(g => TrialPoint.Length(intent.Origin, g.Point)).First();
            // A clear exact segment attains the lower bound for this objective.
            if (PostBudget > 0 && _movement.Grid.Map.Segment(intent.Origin, first.Point) &&
                reserved.All(p => !TrialMap.PointNear(p, intent.Origin, first.Point, 800000, false)))
            {
                intent.Goal = first.Point;
                intent.Path = intent.Origin.Equals(first.Point) ? new List<TrialPoint> { first.Point } : new List<TrialPoint> { intent.Origin, first.Point };
            }
            else
                intent.Search = new TrialSearch(_movement.Grid, intent.Origin, _movement.Branch, intent.Key, goals, reserved);
            intent.Status = "PathPending";
        }

        private bool CanHealAtAnchor(int id, int focus) => !_impactRegression && id == Alchemist && focus != Sentry &&
            _movement.Actors[id].SegmentUs == 0 && Reject(id, _movement.Actors[id].Anchor, focus) == null;

        private IEnumerable<TrialPoint> CandidatePosts(int id, int focus, TrialPoint center)
        {
            var rings = Rings[id == 2 && focus != Sentry ? 3 : id];
            long desired = rings[0];
            int initial = TrialYaw.Bearing(Position(focus), Position(id));
            return rings.SelectMany((radius, index) => Enumerable.Range(0, 12).Select(angle => new
            {
                Point = TrialYaw.Ring(center, radius, initial + angle * 30000),
                Error = Math.Abs(radius - desired),
                Index = index,
                Angle = angle
            })).OrderBy(candidate => candidate.Error).ThenBy(candidate => candidate.Index).ThenBy(candidate => candidate.Angle)
                .Select(candidate => candidate.Point).Distinct();
        }

        private void PublishPost(int id)
        {
            if (_hp[id] == 0 || _actions[id].HasValue) return;
            var intent = _intents[id];
            if (intent.Status != "PathPending") return;
            if (intent.Search?.Status == TrialSearchStatus.NoPath) { PostNoPath(id); return; }
            if (intent.Search?.Status == TrialSearchStatus.Found)
            {
                intent.Path = intent.Search.Path;
                intent.Goal = intent.Path[intent.Path.Count - 1];
                intent.Search = null;
            }
            if (intent.Path == null || !_movement.Actors[id].Arrived) return;
            var goal = intent.Goal!.Value;
            if (Reject(id, goal, intent.Focus) != null ||
                intent.Path.Zip(intent.Path.Skip(1), (a, b) => TrialMap.PointNear(_sentry, a, b, 800000, false)).Any(hit => hit))
            {
                intent.Status = "Stale";
                intent.Goal = null;
                intent.Path = null;
                Trace(id, "Stale before reservation");
                return;
            }
            _movement.PublishPostPath(id, intent.Path);
            intent.Path = null; intent.Status = "Reserved"; intent.Until = TimeUs + CommitmentUs;
            intent.NoPathSince = -1; intent.NoPathDeadline = 0; intent.SearchInputs = "";
            Trace(id, $"Reserve {goal} until={intent.Until}");
            if (id == 2)
            {
                var uncovered = UncoveredAllies(goal);
                if (uncovered.Length > 0) Trace(id, $"PartialCoverage {string.Join(",", uncovered)}");
            }
        }

        private void PostNoPath(int id)
        {
            var intent = _intents[id];
            intent.Status = "NoPath"; intent.Goal = null; intent.Path = null; intent.Search = null;
            if (intent.NoPathSince < 0)
            {
                intent.NoPathSince = TimeUs;
                intent.NoPathDeadline = TimeUs + NoPathHoldUs;
            }
            Trace(id, "NoPath");
        }

        private string? Reject(int id, TrialPoint point, int focus)
        {
            var map = _movement.Grid.Map;
            if (!map.Clear(point)) return "Solid";
            var at = new TrialRational(point);
            // The movement solver already certifies the occupied pose. Casting
            // here does not require a new cohesion certificate to future posts.
            if (!_impactRegression && id == Alchemist && focus != Sentry && at.SamePosition(Position(id)))
                return SpatialFailure(at, Position(focus), Range(id, focus));
            for (int j = 0; j <= Sentry; j++)
            {
                if (j == id || _hp[j] == 0) continue;
                var other = Position(j);
                if (!TrialRational.Swept(at, at, other, other)) return "Occupied";
                if (j == Sentry) continue;
                var dest = _intents[j].Goal ?? other.Rounded;
                if (!TrialMap.Separated(point, point, dest, dest)) return "Occupied";
                if (!CohesivePost(point, dest) || !CohesivePost(point, other.Rounded)) return "Cohesion";
            }
            return SpatialFailure(at, Position(focus), Range(id, focus));
        }

        private bool CohesivePost(TrialPoint a, TrialPoint b)
        {
            if (TrialPoint.Length(a, b) > 8000000) return false;
            return _movement.Grid.Map.Segment(a, b) || _movement.Grid.DistanceCertificate(a, b, _movement.Branch) <= 8000000;
        }

        private long SupportPenalty(TrialPoint point)
        {
            var uncovered = UncoveredAllies(point);
            var guard = Post(0);
            bool ahead = _hp[0] > 0 &&
                (point.X - guard.X) * (_sentry.X - guard.X) + (point.Z - guard.Z) * (_sentry.Z - guard.Z) > 0;
            bool nearHostile = TrialPoint.Length(point, _sentry) < 2500000;
            return (uncovered.Length * 8 + (uncovered.Contains(0) ? 4 : 0) +
                (nearHostile ? 2 : 0) + (ahead ? 1 : 0)) * PriorityCost;
        }

        private int[] UncoveredAllies(TrialPoint point)
        {
            var at = new TrialRational(point);
            return Enumerable.Range(0, Sentry).Where(id => id != Alchemist && _hp[id] > 0 &&
                SpatialFailure(at, Position(id), Range(Alchemist, id)) != null).ToArray();
        }

        private static long Range(int id, int target) => id == 1 ? 5000000 :
            id == Alchemist ? (target == Sentry ? 4500000 : 6000000) : 1600000;
        private string? SpatialFailure(TrialRational a, TrialRational b, long max)
        {
            BigInteger d = a.D * b.D, x = a.X * b.D - b.X * a.D, z = a.Z * b.D - b.Z * a.D;
            if (x * x + z * z > (max * d) * (max * d)) return "OutOfRange";
            return TrialFirstContact.FirstSightObstruction(_movement.Grid.Map, a, b).HasValue ? "Occluded" : null;
        }
        private void Trace(int id, string e) => _postTrace.Add($"{TimeUs}:{id}:{e}");
    }
}
