using System.Diagnostics;
using Aetherforge.Domain.NavigationTrial;

internal static class MacroChecks
{
    public static object Run(Action<bool, string> check)
    {
        var open = new TrialGrid(new TrialMap());
        var northClosed = new TrialGrid(new TrialMap(), northOpen: false);
        var bothClosed = new TrialGrid(new TrialMap(), northOpen: false, southOpen: false);
        return new[]
        {
            Scenario("default", new TrialSimulation(open), TrialBranch.North, "LowerReferenceCost", check),
            Scenario("tie", new TrialSimulation(open, 28000000, 28000000), TrialBranch.North, "NorthTieBreak", check),
            Scenario("north-unavailable", new TrialSimulation(northClosed), TrialBranch.South, "PreferredUnavailable", check),
            Scenario("both-unavailable", new TrialSimulation(bothClosed), null, "BothUnavailable", check),
            Scenario("pending-timeout", new TrialSimulation(northClosed), TrialBranch.South, "PreferredUnavailable", check, timeout: true),
            Scenario("superseded", new TrialSimulation(open), TrialBranch.North, "LowerReferenceCost", check, invalidate: true)
        };
    }

    private static object Scenario(string name, TrialSimulation sim, TrialBranch? expected, string reason,
        Action<bool, string> check, bool timeout = false, bool invalidate = false)
    {
        var grid = sim.Grid;
        var trace = new List<object>();
        string previous = "";
        var timings = new List<double>();
        var watch = new Stopwatch();
        TrialSimulation? replay = null;
        bool before = false, during = false, after = false, handledTimeout = false;
        string[]? waitingPoses = null;
        var selection = sim.MacroSelection!;
        for (int tick = 0; tick < 1200 && sim.Phase < 8; tick++)
        {
            if (!before && sim.Phase == 2)
            {
                replay = TrialSimulation.Restore(sim.Checkpoint(), grid);
                before = true;
            }
            if (sim.Phase == 3 && selection.Choice == null)
            {
                if (waitingPoses == null)
                {
                    waitingPoses = sim.Actors.Select(actor => actor.At().ToString()).ToArray();
                    if (timeout) sim.Budget = replay!.Budget = 1;
                }
                check(sim.Reservations.Count == 0 && sim.Actors.All(actor => actor.Arrived && actor.Search == null) &&
                    waitingPoses.SequenceEqual(sim.Actors.Select(actor => actor.At().ToString())),
                    $"{name}: J0 probes publish neither movement nor entry reservations");
            }
            bool atChoice = sim.Phase == 3 && selection.Choice == null;
            watch.Restart();
            sim.Advance(50000);
            watch.Stop();
            if (atChoice) timings.Add(watch.Elapsed.TotalMilliseconds);
            if (replay != null)
            {
                replay.Advance(17000);
                replay.Advance(33000);
                check(sim.Fingerprint == replay.Fingerprint, $"{name}: equivalent suffix at {sim.TimeUs}");
            }
            if (!during && selection.PendingCount > 0)
            {
                replay = TrialSimulation.Restore(sim.Checkpoint(), grid);
                during = true;
                if (invalidate)
                {
                    sim.Actors[0].RequestKey++;
                    replay.Actors[0].RequestKey++;
                }
            }
            if (!after && selection.Choice.HasValue)
            {
                replay = TrialSimulation.Restore(sim.Checkpoint(), grid);
                after = true;
            }
            string state = $"{sim.Phase}:{selection.Candidate}:{selection.Leg}:{selection.Choice}:{selection.Reason}:{sim.Hold}";
            if (state != previous)
            {
                previous = state;
                trace.Add(new
                {
                    sim.TimeUs, sim.Phase, selection.Leg, candidate = selection.Candidate.ToString(),
                    choice = selection.Choice?.ToString(), selection.Reason, selection.PendingCount, sim.Hold, sim.LastExpansions,
                    reservations = sim.Reservations.ToArray(), poses = sim.Actors.Select(a => a.At().ToString()).ToArray()
                });
            }
            check(sim.LastExpansions <= sim.Budget, $"{name}: shared expansion budget");
            if (selection.Choice.HasValue)
            {
                check(sim.Branch == expected && selection.Choice == expected, $"{name}: single committed branch through R3");
                foreach (var a in sim.Actors)
                {
                    var p = a.At().Rounded;
                    if (p.X > 23000000 && p.X < 31000000)
                        check(expected == TrialBranch.North ? p.Z >= 20000000 : p.Z <= 8000000,
                            $"{name}: no cross-branch movement");
                    foreach (var b in sim.Actors.Where(b => b.Id > a.Id))
                    {
                        check(TrialRational.Swept(a.At(), a.At(), b.At(), b.At()), $"{name}: separation");
                        check(sim.DistanceBound(a, b) <= 8000000, $"{name}: cohesion");
                    }
                }
            }
            if (sim.Hold == "NavigationBudgetExceeded" && timeout)
            {
                check(!handledTimeout && sim.Phase == 3 && !selection.Choice.HasValue &&
                    selection.NorthFailure == "" && selection.SouthFailure == "" && selection.PendingCount > 0 &&
                    sim.Reservations.Count == 0, "Pending timeout does not declare N unavailable or publish S");
                replay = TrialSimulation.Restore(sim.Checkpoint(), grid);
                sim.Budget = replay.Budget = 512;
                check(sim.Resume() && replay.Resume(), "A budget Hold resumes the retained frontier");
                handledTimeout = true;
            }
            else if (sim.Hold.Length > 0)
            {
                var restored = TrialSimulation.Restore(sim.Checkpoint(), grid);
                restored.Advance(5000000);
                check(restored.Fingerprint == sim.Fingerprint, $"{name}: terminal hold restores and freezes");
                break;
            }
        }

        check(before && during && after == expected.HasValue, $"{name}: checkpoints before, during and after choice");
        check(selection.Choice == expected && selection.Reason == reason, $"{name}: expected decision");
        check(invalidate ? selection.CancelledBatches == 1 : selection.CancelledBatches == 0, $"{name}: stale batch accounting");
        check(handledTimeout == timeout, $"{name}: expected Pending timeout");
        if (expected.HasValue)
        {
            check(sim.Phase == 8 && sim.Reservations.Count == 0 &&
                sim.Actors.All(actor => actor.Anchor.X >= 32000000 && actor.Anchor.Z >= 13200000 &&
                    actor.Anchor.Z <= 14800000), $"{name}: group reunites at R3");
            check(selection.PathCosts().All(cost => cost > 0), $"{name}: per-actor costs of the selected legs");
        }
        else
        {
            check(sim.Phase == 3 && sim.Hold == "NavigationBlocked" && sim.Reservations.Count == 0 &&
                selection.NorthFailure.Contains("NoPath") && selection.SouthFailure.Contains("NoPath"),
                $"{name}: both branches must prove NoPath before Hold");
        }
        if (expected == TrialBranch.South) check(selection.NorthFailure.Contains("NoPath"), "Fallback requires N NoPath");

        return new
        {
            name, selection.NorthCost, selection.SouthCost, choice = selection.Choice?.ToString(), selection.Reason,
            selection.NorthFailure, selection.SouthFailure, selection.StartedUs, selection.CommittedUs,
            selection.CancelledBatches, pathCosts = selection.PathCosts(), sim.TimeUs, sim.Phase, sim.Hold,
            choiceTicks = timings.Count, maxChoiceAdvanceMs = timings.Max(), trace
        };
    }
}
