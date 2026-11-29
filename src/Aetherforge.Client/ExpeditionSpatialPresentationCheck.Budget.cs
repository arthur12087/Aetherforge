using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Aetherforge.Domain;
using Godot;

/// <summary>GAMELAB-88 phase 4: trauma shake, number hierarchy and merging, and the per-frame budget.</summary>
public partial class ExpeditionSpatialPresentationCheck
{
    private object? _budgetChecks;

    /// <summary>Plates and numbers come from the steady camera: re-placing them without the shake changes nothing.</summary>
    private void CheckHudOutsideShake()
    {
        var camera = (Camera3D)Field(typeof(ExpeditionStage), "_camera").GetValue(Stage)!;
        var shake = Stage.LastShake;
        var shaken = Stage.Hud.SpatialNumbers().Select(n => n.Rect).ToArray();
        camera.Position -= shake;
        Stage.Hud.Refresh();
        var steady = Stage.Hud.SpatialNumbers().Select(n => n.Rect).ToArray();
        camera.Position += shake;
        Check((shake.Length() > 0 || !ImpactFeelOptions.Shake(Stage.CompactStage)) && shaken.Length > 0 && shaken.SequenceEqual(steady),
            "HUD plates and numbers are placed from the steady camera, outside the shake (no rotation)");
    }

    private async Task CheckBudgetAndNumbers()
    {
        var session = Sim.SessionId;
        Sim.Execute(new RouteCommand(Guid.NewGuid().ToString("N"), session, Sim.AttemptId, RouteAction.RestartRoute));
        while (Sim.Phase == ExpeditionPhase.March && Sim.Elapsed < 30) Step(.05, null);
        Require(Sim.Phase == ExpeditionPhase.Combat && Sim.Enemies.Count == 2 && Sim.Enemies.All(e => e.Kind == "rat"),
            "Budget fixture starts in the two-rat Entrada wave");
        Step(0, "budget-start");
        var feel = Stage.Feel;
        float max3 = Sim.Enemies[0].MaxHealth, max4 = Sim.Enemies[1].MaxHealth;

        // The three allies hit in the same frame, on both rats: hammer, shot, potion (and a second shot).
        int stopsBefore = feel.BudgetedStops, traumaBefore = feel.TraumaEvents;
        long start = Stopwatch.GetTimestamp();
        int hammer = Emit("ActionResolved", 0, 3, ExpeditionActionProfile.Guard, max3, max3 - 30);
        int shotA = Emit("ActionResolved", 1, 3, ExpeditionActionProfile.Gunner, max3 - 30, max3 - 42);
        int potion = Emit("ActionResolved", 2, 4, ExpeditionActionProfile.Alchemist, max4, max4 - 9);
        int shotB = Emit("ActionResolved", 1, 4, ExpeditionActionProfile.Gunner, max4 - 9, max4 - 20);
        var together = Step(0, "budget-together");
        double frameMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        long at = together.View.Spatial!.SimulationUs;
        var stops = new[] { hammer, shotA, potion, shotB }.Select(feel.StopFor).ToArray();
        long worstLag = Enumerable.Range(0, 5).Max(slot => at + 40_000 - feel.LocalUs(slot, at + 40_000));
        Check(stops.Count(s => s > 0) == ExpeditionImpactFeel.MaxStopsPerFrame && feel.BudgetedStops - stopsBefore == 2 &&
            stops[0] > 0 && worstLag <= ExpeditionImpactFeel.MaxStopUs,
            $"Three allies hitting together: 2 hit-stops kept (hammer first), 2 dropped, no slot lags beyond {ExpeditionImpactFeel.MaxStopUs / 1000} ms");
        var silent = ExpeditionAudio.OverBudget(together.Feedback);
        Check(silent.Count == 1 && !silent.Contains(hammer) && silent.Contains(potion),
            $"Audio budget: at most {ExpeditionAudio.ImpactBudget} impact sounds per frame; the weakest blow stays silent");
        Check(feel.TraumaEvents - traumaBefore == 1, "Only one camera shake per frame (the largest event counts)");

        // Merging: blows on rat A inside 200 ms add up into one growing number; rat B keeps its own.
        var numbers = Stage.Hud.SpatialNumbers().ToArray();
        var ratA = numbers.Single(n => n.Ids.Contains(hammer));
        var ratB = numbers.Single(n => n.Ids.Contains(potion));
        Check(ratA.Ids.SequenceEqual(new[] { hammer, shotA }) && ratA.Text == "−42" &&
            ratB.Ids.SequenceEqual(new[] { potion, shotB }) && ratB.Text == "−20",
            "Same-frame blows on the same rat merge into one number (−30 −12 → −42; −9 −11 → −20)");
        int baseSize = (int)Field(typeof(ExpeditionVitals), "_numberSize").GetValue(Stage.Hud)!;
        Check(ratA.Tier == 1 && ratA.Size > baseSize && ratB.Tier == 0 && ratB.Size == baseSize,
            $"Heavy total (≥ 25 % of max HP) is a tier-1 number ({ratA.Size} px vs {baseSize} px)");
        CheckLegible("budget-together");
        await Capture("budget-together");

        Step(.1, null);
        int late = Emit("ActionResolved", 1, 3, ExpeditionActionProfile.Gunner, max3 - 42, max3 - 52);
        var grown = Step(0, "budget-grow");
        var merged = Stage.Hud.SpatialNumbers().Single(n => n.Ids.Contains(hammer));
        Check(merged.Ids.Contains(late) && merged.Text == "−52" && merged.Rect.Size.X >= ratA.Rect.Size.X - .5f,
            "A blow 100 ms later still merges: the number grows to −52");
        Step(.3, null);
        int apart = Emit("ActionResolved", 0, 4, ExpeditionActionProfile.Guard, max4 - 20, 0);
        Step(0, "budget-kill");
        var kill = Stage.Hud.SpatialNumbers().Single(n => n.Ids.Contains(apart));
        Check(!kill.Ids.Contains(shotB) && kill.Tier == 2,
            "A blow 400 ms after the last one starts its own number; a killing blow is tier 2 (gold, cross)");

        // Legibility over the whole window with several numbers on two rats.
        int samples = 0;
        for (int f = 0; f < 18; f++)
        {
            Step(1.0 / 30, null);
            CheckLegible($"budget-frame-{f}");
            samples++;
            if (f == 6) await Capture("budget-numbers");
        }
        Require(_differences.Count == 0, string.Join(" | ", _differences.Take(4)));
        Check(samples == 18, "Numbers stay legible (inside the bar, apart, attributed) over 18 frames with several rats hit");

        // Isolated: stop priority and the shake model.
        var world = new Node3D();
        var iso = new ExpeditionImpactFeel(world);
        int slam = Emit("ActionResolved", 3, 0, ExpeditionActionProfile.ForemanHeavy, Sim.Party[0].Health, Sim.Party[0].Health - 1);
        int h1 = Emit("ActionResolved", 1, 3, ExpeditionActionProfile.Gunner, 100, 70);
        int h2 = Emit("ActionResolved", 1, 3, ExpeditionActionProfile.Gunner, 100, 60);
        var trio = Step(0, "budget-priority").Feedback.Where(e => e.Id == slam || e.Id == h1 || e.Id == h2).ToArray();
        iso.RegisterStops(trio);
        iso.RegisterTrauma(trio, _ => "rat", false);
        long t0 = trio[0].Spatial!.AtUs;
        float px0 = iso.ShakePixels(t0, true), pxWindow = iso.ShakePixels(t0, false);
        float pxLate = iso.ShakePixels(t0 + 400_000, true);
        var offsets = Enumerable.Range(0, 30).Select(i => iso.Shake(t0 + i * 8_000, Basis.Identity, true)).ToArray();
        float jump = offsets.Zip(offsets.Skip(1)).Max(p => (p.First - p.Second).Length());
        Check(iso.StopFor(slam) > 0 && iso.StopFor(h2) > 0 && iso.StopFor(h1) == 0,
            "Frame budget keeps the Foreman's slam and the larger blow; the smallest loses its stop");
        if (!ImpactFeelOptions.Shake(true))
            Check(px0 == 0 && pxWindow == 0 && offsets.All(o => o == Vector3.Zero), "Screen shake switched off: the camera never moves");
        else
            Check(px0 is > 2 and <= ExpeditionImpactFeel.CompactShakePx && pxWindow > px0 && pxLate == 0 &&
                offsets.All(o => o.Length() <= ExpeditionImpactFeel.CompactShakePx + 1e-3f && o.Z == 0) && jump < 1.6f,
                $"Trauma shake: {px0:0.0} px on the bar (cap 4), {pxWindow:0.0} px in the window, smooth (max step {jump:0.00} px/8 ms), gone by 400 ms");
        var small = new ExpeditionImpactFeel(world);
        small.RegisterTrauma(trio.Where(e => e.Id != slam).ToArray(), _ => "rat", false);
        Check(small.TraumaEvents == 0, "Ordinary shots never shake the camera");
        world.Free();
        _budgetChecks = new { frameMs, stops, worstLagUs = worstLag, silentImpacts = silent.Count, ratA = ratA.Text, ratB = ratB.Text,
            grown = merged.Text, tierSizes = new { baseSize, heavy = ratA.Size, kill = kill.Size }, shakePx = px0, shakeWindowPx = pxWindow,
            shakeMaxStepPx = jump };
        Step(1.2, null);
    }

    /// <summary>Every active number is placed, inside the safe area and apart from the others.</summary>
    private void CheckLegible(string sample)
    {
        var numbers = Stage.Hud.SpatialNumbers().ToArray();
        var safe = new Rect2(Vector2.One * BrassUi.S(6), Stage.Hud.Size - Vector2.One * BrassUi.S(12));
        foreach (var n in numbers)
        {
            bool ok = n.Visible && n.Rect.HasArea() && safe.Encloses(n.Rect) &&
                n.Placement is not ("no-safe-space" or "ambiguous-target") &&
                numbers.All(o => o.Id == n.Id || !o.Visible || !n.Rect.Intersects(o.Rect));
            if (!ok) _differences.Add($"{sample}: {n.Text} on actor {n.Actor}: {n.Placement}");
        }
    }
}
