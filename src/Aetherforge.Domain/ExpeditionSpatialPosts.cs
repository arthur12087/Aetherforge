using System;
using System.Collections.Generic;
using System.Linq;
using Aetherforge.Domain.NavigationTrial;

namespace Aetherforge.Domain;

public sealed partial class ExpeditionSimulation
{
    private const long PostCommitmentUs = 600000, PostSearchLimitUs = 2000000, FocusSearchUs = 1000000;
    private const long CohesionDistance = 8000000, HostileLeash = 6000000;
    private static readonly long[] MeleePost = { 1250000 }, HeavyPost = { 1450000 },
        RangedPosts = { 4000000, 3500000, 4500000 }, SupportPosts = { 3500000, 3000000, 4000000 },
        HealPosts = { 4000000, 5000000, 3000000, 6000000 };

    private void UpdateSpatialPatient()
    {
        var state = _spatial!;
        var combat = state.Combat!;
        var support = combat.Actors[Alchemist];
        if (support.Action != null || Hp(Alchemist) <= 0) return;
        int preferred = state.Now >= Math.Max(state.HealReady, combat.FirstInfusionAt) ? MostWounded(0) : -1;
        if (preferred < 0)
        {
            if (support.Focus < FirstHostile)
                support.Focus = PreferredHostile();
            combat.Patient = -1;
            combat.TriedPatients = 0;
            combat.HealSearchUntil = -1;
            return;
        }

        int patient = MostWounded(combat.TriedPatients);
        if (patient != combat.Patient)
            combat.HealSearchUntil = checked(state.Now + FocusSearchUs);
        if (patient >= 0 && state.Now >= combat.HealSearchUntil && !CanHealPatient(support, patient))
        {
            combat.TriedPatients |= 1 << patient;
            patient = MostWounded(combat.TriedPatients);
            combat.HealSearchUntil = patient >= 0 ? checked(state.Now + FocusSearchUs) : -1;
        }
        combat.Patient = patient >= 0 ? patient : preferred;
        support.Focus = combat.Patient;
    }

    private int MostWounded(int excluded)
    {
        int result = -1;
        for (int i = 0; i < FirstHostile; i++)
        {
            float hp = Hp(i);
            if ((excluded & (1 << i)) != 0 || hp <= 0 || hp > MaxHp(i) * InfusionHealthThreshold) continue;
            if (result < 0 || (double)hp * MaxHp(result) < (double)Hp(result) * MaxHp(i)) result = i;
        }
        return result;
    }

    private bool CanHealPatient(SpatialActor support, int patient)
    {
        var target = _spatial!.Combat!.Actors[patient].Motion.At();
        bool readyHere = support.Motion.SegmentUs == 0 && SpatialFailure(support.Motion.At(), target, 6000000) == null;
        if (readyHere)
        {
            StopAtWaypoint(support);
            return true;
        }
        return support.Moving && support.PostFocus == patient &&
            SpatialFailure(new TrialRational(support.Motion.Goal), target, 6000000) == null;
    }

    private int PreferredHostile()
    {
        var combat = _spatial!.Combat!;
        int focus = combat.Actors[Guard].Focus;
        if (focus >= FirstHostile && Hp(focus) > 0) return focus;
        int first = FirstLivingEnemy();
        return first < 0 ? -1 : first + FirstHostile;
    }

    private int SelectSpatialFocus(SpatialActor actor)
    {
        var combat = _spatial!.Combat!;
        int id = actor.Motion.Id;
        if (id == Alchemist && combat.Patient >= 0) return combat.Patient;
        if (id == Gunner)
        {
            var threat = combat.Actors.FirstOrDefault(a => a.Motion.Id >= FirstHostile && a.Pending &&
                Hp(Alchemist) > 0 && a.Action!.Target == Alchemist && Hp(a.Motion.Id) > 0);
            if (threat != null) return threat.Motion.Id;
        }
        if (id == Guard || (id == Gunner && Hp(Guard) <= 0))
            if (actor.Focus >= FirstHostile && Hp(actor.Focus) > 0) return actor.Focus;
        if (id < FirstHostile) return PreferredHostile();
        int flank = actor.Profile == ExpeditionActionProfile.Drone ? Gunner :
            actor.Profile == ExpeditionActionProfile.Watcher ? Alchemist : -1;
        if (flank >= 0 && actor.Swings % 3 == 2 && Hp(flank) > 0) return flank;
        return FirstLivingHero();
    }

    private void DecideSpatialPosts()
    {
        var state = _spatial!;
        var combat = state.Combat!;
        StartCombatRecovery(combat, state.Now);
        for (int i = 0; i < combat.Actors.Length; i++)
        {
            var actor = combat.Actors[i];
            if (Hp(i) <= 0 || actor.Action != null) continue;
            int old = actor.Focus;
            actor.Focus = SelectSpatialFocus(actor);
            if (actor.Returning || i < FirstHostile && combat.RecoveryReason != ExpeditionHold.None && !combat.Regrouped)
                PrepareReturnPath(actor);
            else
            {
                UpdatePost(actor);
                if (i == Guard && actor.Focus == old && actor.BlockedSince >= 0 &&
                    state.Now - actor.BlockedSince >= FocusSearchUs)
                {
                    int alternate = FirstHostile + (actor.Focus == FirstHostile ? 1 : 0);
                    if (Hp(alternate) > 0 && actor.Motion.SegmentUs == 0)
                    {
                        actor.Focus = alternate;
                        UpdatePost(actor);
                    }
                }
            }
        }

        int spent = 0, idle = 0;
        while (spent < 512 && idle < combat.Actors.Length)
        {
            var actor = combat.Actors[combat.SearchCursor];
            combat.SearchCursor = (combat.SearchCursor + 1) % combat.Actors.Length;
            if (actor.Search?.Status != TrialSearchStatus.Pending) { idle++; continue; }
            spent += actor.Search.Expand(state.Grid, 1);
            idle = 0;
        }

        bool anyHostileAvailable = false, anyHostileReturned = false;
        for (int i = 0; i < combat.Actors.Length; i++)
        {
            var actor = combat.Actors[i];
            if (Hp(i) <= 0) continue;
            if (actor.Search?.Status == TrialSearchStatus.Pending && state.Now - actor.PostSince >= PostSearchLimitUs)
            {
                SetTechnicalHold(ExpeditionHold.NavigationBudgetExceeded);
                return;
            }
            if (actor.Search?.Status == TrialSearchStatus.Found)
            {
                var path = actor.Search.Path;
                if (actor.Motion.SegmentUs == 0 && path[0].Equals(actor.Motion.Anchor) &&
                    PathLegal(actor, path) &&
                    (actor.Returning || i < FirstHostile && combat.RecoveryReason != ExpeditionHold.None && !combat.Regrouped ||
                     IsPost(actor, path[path.Count - 1], actor.Focus, arriving: true)))
                {
                    InstallCombatPath(actor, path);
                    actor.BlockedSince = -1;
                }
                actor.Search = null;
            }
            else if (actor.Search?.Status == TrialSearchStatus.NoPath) actor.Search = null;

            bool available = actor.Action != null || (actor.Focus >= 0 && Hp(actor.Focus) > 0 &&
                (CanAim(actor) || actor.Moving || actor.Search != null));
            if (i < FirstHostile)
            {
                if (!available && actor.BlockedSince >= 0 && state.Now - actor.BlockedSince >= 8000000)
                {
                    SetTechnicalHold(ExpeditionHold.NavigationBlocked);
                    return;
                }
                continue;
            }

            if (!actor.Returning && available) actor.NoTargetSince = -1;
            else if (actor.NoTargetSince < 0) actor.NoTargetSince = state.Now;
            if (!actor.Returning && actor.NoTargetSince >= 0 && state.Now - actor.NoTargetSince >= 3000000)
            {
                CancelSpatialAction(actor, "LeashReturn");
                actor.Action = null;
                actor.Returning = true;
                actor.Search = null;
                PrepareReturnPath(actor);
            }
            if (!actor.Returning) anyHostileAvailable = true;
            else if (!actor.Moving && actor.Motion.Anchor.Equals(actor.Spawn)) anyHostileReturned = true;
        }

        if (!anyHostileAvailable && anyHostileReturned && combat.Actors.Skip(FirstHostile).All(actor =>
            Hp(actor.Motion.Id) <= 0 || !actor.Moving && actor.Motion.Anchor.Equals(actor.Spawn)))
        {
            ResetSpatialEncounter();
            return;
        }
        if (combat.RecoveryReason != ExpeditionHold.None)
        {
            if (!combat.Regrouped && combat.Actors.Take(FirstHostile).All(actor =>
                Hp(actor.Motion.Id) <= 0 || !actor.Moving && actor.Motion.Anchor.Equals(actor.Spawn)))
                combat.Regrouped = true;
            if (state.Now >= combat.RecoveryDeadline) SetTechnicalHold(combat.RecoveryReason);
        }
        if (!TechnicalHold && combat.Retrying && state.Now - combat.RetryAt >= 1000000 &&
            combat.Actors.Any(a => a.BlockedSince >= 0))
            SetTechnicalHold(ExpeditionHold.NavigationBlocked);
    }

    private void StartCombatRecovery(SpatialCombat combat, long now)
    {
        if (combat.RecoveryReason != ExpeditionHold.None) return;
        long blockedSince = combat.Actors.Take(FirstHostile).Where(actor => Hp(actor.Motion.Id) > 0 && actor.BlockedSince >= 0)
            .Select(actor => actor.BlockedSince).DefaultIfEmpty(now).Min();
        if (now - blockedSince >= 5000000)
        {
            combat.RecoveryReason = ExpeditionHold.NavigationBlocked;
            combat.RecoveryDeadline = checked(blockedSince + 8000000);
        }
        else if (now - combat.LastEffect >= (combat.Retrying ? 1000000 : 15000000))
        {
            combat.RecoveryReason = ExpeditionHold.NoCombatProgress;
            combat.RecoveryDeadline = checked(now + (combat.Retrying ? 1000000 : 8000000));
        }
        else return;

        foreach (var actor in combat.Actors.Take(FirstHostile)) actor.Search = null;
        EmitSpatial("NavigationRecovery", reason: combat.RecoveryReason.ToString());
    }

    private void ResetSpatialEncounter()
    {
        var state = _spatial!;
        CancelSpatialActions("LeashReset");
        if (++state.LeashResets >= 2)
        {
            SetTechnicalHold(ExpeditionHold.LeashLoop);
            return;
        }
        state.ReturnToRally = true;
        EmitSpatial("EncounterReset", reason: "Leash");
        BeginMarch();
    }

    private void PrepareReturnPath(SpatialActor actor)
    {
        if (actor.Motion.SegmentUs != 0 || actor.Motion.Anchor.Equals(actor.Spawn) ||
            actor.Moving && actor.Motion.Goal.Equals(actor.Spawn) || actor.Search != null) return;
        StopAtWaypoint(actor);
        var state = _spatial!;
        var path = new[] { actor.Motion.Anchor, actor.Spawn };
        if (PathLegal(actor, path) && StraightUnoccupied(actor, path[0], path[1]))
            InstallCombatPath(actor, path);
        else
        {
            actor.PostSince = state.Now;
            var reserved = state.Combat!.Actors.Where(other => other != actor && Hp(other.Motion.Id) > 0)
                .Select(other => other.Motion.At().Rounded).ToArray();
            actor.Search = new TrialSearch(state.Grid, actor.Motion.Anchor, actor.Spawn, state.Branch,
                checked(++actor.SearchKey), reserved, actor.Motion.Id >= FirstHostile ? state.Combat.HostileArea : (TrialRect?)null);
        }
    }

    private void UpdatePost(SpatialActor actor)
    {
        var state = _spatial!;
        int target = actor.Focus;
        if (target < 0 || Hp(target) <= 0) return;
        var focus = state.Combat!.Actors[target].Motion.At();
        int id = actor.Motion.Id;
        bool healer = id == Alchemist && target < FirstHostile;
        var timing = SpatialCombatRules.Timing(healer ? ExpeditionActionProfile.Infusion : actor.Profile);

        if (actor.Motion.SegmentUs != 0)
        {
            if (actor.BlockedSince >= 0 && state.Now - actor.BlockedSince >= 2000000 &&
                TrialPoint.Length(actor.Motion.Anchor, actor.Motion.At().Rounded) <= 1500000)
                actor.Motion.Reversing = true;
            return;
        }
        var at = actor.Motion.At();
        bool rangedAndCrowded = timing.Ranged && Within(at, focus, 2499999);
        if (SpatialFailure(at, focus, timing.Range) == null && !rangedAndCrowded)
        {
            StopAtWaypoint(actor);
            actor.Search = null;
            actor.BlockedSince = -1;
            return;
        }

        bool sameObjective = actor.PostFocus == target && TrialPoint.Length(actor.Objective, focus.Rounded) < 500000;
        if (actor.Search != null && sameObjective) return;
        if (actor.Moving && sameObjective && IsPost(actor, actor.Motion.Goal, target, arriving: true) &&
            (actor.BlockedSince < 0 || state.Now - actor.BlockedSince < FocusSearchUs))
            return;
        if (actor.Moving && actor.PostFocus == target && state.Now < actor.CommittedUntil &&
            IsPost(actor, actor.Motion.Goal, target, arriving: true)) return;

        StopAtWaypoint(actor);
        actor.Search = null;
        actor.PostFocus = target;
        actor.Objective = focus.Rounded;
        actor.PostSince = state.Now;
        if (actor.BlockedSince < 0) actor.BlockedSince = state.Now;

        var rings = healer ? HealPosts : actor.Profile == ExpeditionActionProfile.Foreman ? HeavyPost :
            id == Alchemist ? SupportPosts : timing.Ranged ? RangedPosts : MeleePost;
        int initial = TrialYaw.Bearing(focus, at);
        var goals = rings.SelectMany(radius => Enumerable.Range(0, 12)
                .Select(index => TrialYaw.Ring(focus.Rounded, radius, initial + index * 30000)))
            .Distinct().Where(point => IsPost(actor, point, target, arriving: true))
            .Select(point => (Point: point, Penalty: id == Alchemist ? SupportPostPenalty(point) : 0L))
            .OrderBy(goal => goal.Penalty).ThenBy(goal => TrialPoint.Length(actor.Motion.Anchor, goal.Point))
            .ToList();
        if (goals.Count == 0) return;
        var best = goals[0].Point;
        var reserved = state.Combat.Actors.Where(a => a != actor && Hp(a.Motion.Id) > 0)
            .Select(a => a.Motion.At().Rounded).ToArray();

        var direct = new[] {actor.Motion.Anchor, best};
        if (PathLegal(actor, direct) && StraightUnoccupied(actor, direct[0], direct[1]))
        {
            InstallCombatPath(actor, direct);
            return;
        }
        if (id >= FirstHostile)
        {
            // Hostiles stay in their own convex room and leash. Prefer a
            // certified direct post to an unconstrained grid detour.
            foreach (var goal in goals.Skip(1))
            {
                var alternative = new[] { actor.Motion.Anchor, goal.Point };
                if (!PathLegal(actor, alternative) || !StraightUnoccupied(actor, alternative[0], alternative[1])) continue;
                InstallCombatPath(actor, alternative);
                return;
            }
            // Moving targets may clear a temporary body obstruction next round.
            return;
        }
        actor.Search = new TrialSearch(state.Grid, actor.Motion.Anchor, state.Branch, checked(++actor.SearchKey),
            goals, reserved);
    }

    private bool IsPost(SpatialActor actor, TrialPoint position, int focus, bool arriving)
    {
        if (focus < 0 || Hp(focus) <= 0) return false;
        var state = _spatial!;
        var combat = state.Combat!;
        int id = actor.Motion.Id;
        bool ally = id < FirstHostile;
        var at = new TrialRational(position);
        var timing = id == Alchemist && focus < FirstHostile
            ? SpatialCombatRules.Timing(ExpeditionActionProfile.Infusion) : SpatialCombatRules.Timing(actor.Profile);
        if (!state.Grid.Map.Clear(position, actor.Radius + 100000) ||
            !ally && !HostilePoint(actor, position) ||
            SpatialFailure(at, combat.Actors[focus].Motion.At(), timing.Range) != null)
            return false;

        foreach (var other in combat.Actors)
        {
            if (other == actor || Hp(other.Motion.Id) <= 0) continue;
            var pose = other.Motion.At();
            long separation = actor.Radius + other.Radius + 100000;
            if (!TrialRational.Swept(at, at, pose, pose, separation)) return false;
            if (arriving && other.Moving && !TrialMap.Separated(position, position, other.Motion.Goal, other.Motion.Goal, separation))
                return false;
            if (ally && other.Motion.Id < FirstHostile && NavigableBound(position, other.Motion.Goal) > CohesionDistance) return false;
        }
        return true;
    }

    private long SupportPostPenalty(TrialPoint point)
    {
        var combat = _spatial!.Combat!;
        var at = new TrialRational(point);
        long score = 0;
        for (int i = 0; i < FirstHostile; i++)
        {
            if (i == Alchemist || Hp(i) == 0 || SpatialFailure(at, combat.Actors[i].Motion.At(), 6000000) == null) continue;
            score += 60000000 + (i == Guard ? 20000000 : 0);
        }
        for (int i = FirstHostile; i < combat.Actors.Length; i++)
            if (Hp(i) > 0 && Within(at, combat.Actors[i].Motion.At(), 2499999)) score += 10000000;
        return score;
    }

    private bool StraightUnoccupied(SpatialActor actor, TrialPoint from, TrialPoint to)
    {
        foreach (var other in _spatial!.Combat!.Actors)
        {
            if (other == actor || Hp(other.Motion.Id) <= 0) continue;
            if (TrialMap.PointNear(other.Motion.At().Rounded, from, to, actor.Radius + other.Radius + 100002, false))
                return false;
        }
        return true;
    }

    private long NavigableBound(TrialPoint a, TrialPoint b)
    {
        var state = _spatial!;
        long distance = TrialPoint.Length(a, b);
        if (distance > CohesionDistance || state.Grid.Map.Segment(a, b)) return distance;
        return state.Grid.DistanceCertificate(a, b, state.Branch);
    }

    private bool HostilePoint(SpatialActor actor, TrialPoint point)
    {
        var state = _spatial!;
        var area = state.Combat!.HostileArea;
        long clearance = actor.Radius + 100000;
        return point.X >= area.X0 + clearance && point.X <= area.X1 - clearance &&
            point.Z >= area.Z0 + clearance && point.Z <= area.Z1 - clearance &&
            TrialPoint.Length(actor.Spawn, point) <= HostileLeash &&
            state.Grid.Map.Segment(actor.Spawn, point, clearance);
    }

    private bool PathLegal(SpatialActor actor, IReadOnlyList<TrialPoint> path)
    {
        var map = _spatial!.Grid.Map;
        long clearance = actor.Radius + 100000;
        if (actor.Motion.Id >= FirstHostile && path.Any(point => !HostilePoint(actor, point))) return false;
        for (int i = 1; i < path.Count; i++)
            if (!map.Segment(path[i - 1], path[i], clearance)) return false;
        return true;
    }

    private void InstallCombatPath(SpatialActor actor, IReadOnlyList<TrialPoint> path)
    {
        var motion = actor.Motion;
        motion.Route = path.Where((point, index) => index == 0 || !point.Equals(path[index - 1])).ToList();
        motion.Index = 1;
        motion.SegmentUs = 0;
        motion.Goal = motion.Route[motion.Route.Count - 1];
        motion.Reversing = false;
        actor.CommittedUntil = checked(_spatial!.Now + PostCommitmentUs);
    }

    private static void StopAtWaypoint(SpatialActor actor)
    {
        actor.Motion.Route = new List<TrialPoint> { actor.Motion.Anchor };
        actor.Motion.Index = 1;
        actor.Motion.Reversing = false;
        actor.Motion.Goal = actor.Motion.Anchor;
    }

    private void PlanSpatialMotion()
    {
        var state = _spatial!;
        var combat = state.Combat!;
        long now = state.Now;
        long end = checked(now - now % MotionIntervalUs + MotionIntervalUs);
        var active = combat.Actors.Select(actor => Hp(actor.Motion.Id) > 0).ToArray();
        var radii = combat.Actors.Select(actor => actor.Radius).ToArray();
        var paths = combat.Actors.Select(actor => actor.Motion.Trajectory(now).Stop(now)).ToArray();
        int mask = 0;
        for (int i = 0; i < paths.Length; i++)
        {
            var actor = combat.Actors[i];
            if (!active[i] || !actor.Moving || actor.Action != null) continue;
            if (CanAim(actor))
            {
                var timing = SpatialCombatRules.Timing(SelectedProfile(actor));
                bool crowded = timing.Ranged && Within(actor.Motion.At(), combat.Actors[actor.Focus].Motion.At(), 2499999);
                if (!crowded)
                {
                    actor.BlockedSince = -1;
                    continue;
                }
            }
            var proposed = actor.Motion.Trajectory(now);
            paths[i] = proposed;
            var contact = TrialFirstContact.QueryMovement(state.Grid.Map, paths, active, now, end, radii);
            long safe = contact.SafeThroughUs;
            if (safe <= now || !CohesionDuring(paths, active, now, safe))
            {
                paths[i] = proposed.Stop(now);
                if (actor.BlockedSince < 0) actor.BlockedSince = now;
                continue;
            }
            mask |= 1 << i;
            actor.BlockedSince = -1;
            end = Math.Min(safe, proposed.ArrivalUs.Ceiling());
        }
        combat.MotionUntil = end;
        combat.MoveMask = mask;
    }

    private bool CohesionDuring(TrialTrajectory[] paths, bool[] active, long from, long to)
    {
        for (int i = 0; i < FirstHostile; i++)
        for (int j = i + 1; j < FirstHostile; j++)
        {
            if (!active[i] || !active[j]) continue;
            var first = paths[i];
            var second = paths[j];
            var startFirst = first.At(from);
            var startSecond = second.At(from);
            var finishFirst = first.At(to);
            var finishSecond = second.At(to);
            if (startFirst.SamePosition(finishFirst) && startSecond.SamePosition(finishSecond)) continue;
            var map = _spatial!.Grid.Map;
            // A convex room proves line access for every point on both
            // segments. The maximum separation occurs at a segment endpoint.
            if (map.Floor.Any(room => InsideRoom(room, startFirst) && InsideRoom(room, startSecond) &&
                InsideRoom(room, finishFirst) && InsideRoom(room, finishSecond)))
            {
                if (!Within(startFirst, startSecond, CohesionDistance) ||
                    !Within(finishFirst, finishSecond, CohesionDistance) ||
                    !CohesiveAtArrival(first, second, first.ArrivalUs, from, to) ||
                    !CohesiveAtArrival(first, second, second.ArrivalUs, from, to))
                    return false;
                continue;
            }
            var a = startFirst.Rounded;
            var b = startSecond.Rounded;
            var endA = finishFirst.Rounded;
            var endB = finishSecond.Rounded;
            long startBound = NavigableBound(a, b);
            long travel = TrialPoint.Length(a, endA) + TrialPoint.Length(b, endB) + 8;
            if (startBound <= CohesionDistance - travel) continue;
            return false;
        }
        return true;
    }

    private static bool CohesiveAtArrival(TrialTrajectory a, TrialTrajectory b, TrialFraction arrival, long from, long to)
        => arrival <= from || arrival >= to || Within(a.At(arrival), b.At(arrival), CohesionDistance);

    private static bool InsideRoom(TrialRect room, TrialRational pose)
        => pose.X >= (room.X0 + 450000) * pose.D && pose.X <= (room.X1 - 450000) * pose.D &&
           pose.Z >= (room.Z0 + 450000) * pose.D && pose.Z <= (room.Z1 - 450000) * pose.D;
}
