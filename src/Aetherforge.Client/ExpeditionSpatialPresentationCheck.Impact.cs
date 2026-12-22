using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Aetherforge.Domain;
using Godot;

/// <summary>GAMELAB-87: impact VFX, hit-stop, recoil, budget, sync and framing evidence.</summary>
public partial class ExpeditionSpatialPresentationCheck
{
    private readonly List<long> _syncLagUs = new();
    private readonly List<long> _numberLagUs = new();
    private readonly List<float> _allyHeights = new();
    private readonly List<int> _liveElements = new(), _drawnElements = new(), _nodes = new(), _drawCalls = new();
    private readonly List<double> _feelMs = new();
    private int _syncMissed, _syncChecked;
    private object? _impactChecks;

    private void MeasureImpact(PresentationBatch frame)
    {
        RecordRoute(frame);
        var feel = Stage.Feel;
        _liveElements.Add(feel.LiveElements);
        _drawnElements.Add(feel.DrawnElements);
        _feelMs.Add(Stage.SpatialFeelMs);
        _nodes.Add((int)Performance.GetMonitor(Performance.Monitor.ObjectNodeCount));
        if (Graphical) _drawCalls.Add((int)RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.TotalDrawCallsInFrame));
        if (frame.View.Phase == ExpeditionPhase.Combat)
            for (int slot = 0; slot < 3; slot++)
                if (frame.View.Members[slot].Health > 0 && Stage.ProjectedHeight(slot) is > 0 and var h) _allyHeights.Add(h);
        foreach (var e in frame.Feedback)
        {
            if (e.Kind != "ActionResolved" || e.Spatial is not { EffectiveAmount: > 0 } data) continue;
            // Under slow motion the stage clock lags: a later blow is drawn once that clock reaches it.
            if (data.AtUs > Stage.StageUs) { _deferredSync++; continue; }
            _syncChecked++;
            // VFX must be drawn in the very batch that confirms the authoritative impact.
            if (!feel.Sync.TryGetValue(e.Id, out var sync) || sync.FirstVisible != frame.VisualUs) { _syncMissed++; continue; }
            _syncLagUs.Add(sync.FirstVisible - data.AtUs);
            if (Stage.Hud.SpatialNumbers().Any(n => n.Id == e.Id)) _numberLagUs.Add(frame.VisualUs - data.AtUs);
        }
    }

    private async Task CheckImpactFeel()
    {
        var session = Sim.SessionId;
        Sim.Execute(new RouteCommand(Guid.NewGuid().ToString("N"), session, Sim.AttemptId, RouteAction.RestartRoute));
        while (Sim.Phase == ExpeditionPhase.March && Sim.Elapsed < 30) Step(.05, null);
        Require(Sim.Phase == ExpeditionPhase.Combat && Sim.Enemies.Count > 0, "Impact fixture starts in a real encounter");
        Step(0, "impact-start");
        var feel = Stage.Feel;

        // Heavy impact: only the Foreman slot and its target hold their pose, then catch up.
        var guard = Sim.Party[0];
        float hp = guard.Health;
        Require(hp > 80, "Guard can take the heavy fixture without dying");
        long simBefore = Sim.ReadView().Spatial!.SimulationUs;
        int heavy = Emit("ActionResolved", 3, 0, ExpeditionActionProfile.ForemanHeavy, hp, hp - 40);
        var hit = Step(0, "impact-heavy");
        long at = hit.Feedback.Single(e => e.Id == heavy).Spatial!.AtUs;
        Check(ExpeditionImpactFeel.Classify(hit.Feedback.Single(e => e.Id == heavy)) == ImpactProfile.Heavy &&
            feel.ActiveStops >= 1 && feel.Sync[heavy].FirstVisible == hit.VisualUs, "Heavy impact: hit-stop registered and VFX on the impact frame");
        long stop = feel.StopFor(heavy);
        Check(stop >= ExpeditionImpactFeel.HeavyStopUs && stop <= ExpeditionImpactFeel.MaxStopUs,
            $"Heavy hit-stop sized between its 70 ms floor and the 130 ms cap ({stop / 1000.0:0.#} ms)");
        long hold = at + 30_000;
        Check(feel.LocalUs(0, hold) == at && feel.LocalUs(3, hold) == at &&
            feel.LocalUs(1, hold) == hold && feel.LocalUs(2, hold) == hold,
            "Hit-stop holds only the attacker and target (30 ms sample inside the stop)");
        var inside = Step(.03, "impact-heavy-hold");
        Check(inside.View.Spatial!.SimulationUs - simBefore == 30_000 && inside.VisualUs == inside.View.Spatial.SimulationUs,
            "Hit-stop leaves the simulation clock and cadence untouched (sim +30 ms for a 30 ms step)");
        long previous = long.MinValue, maxLag = 0;
        bool monotonic = true;
        for (long t = at - 10_000; t <= at + stop + ExpeditionImpactFeel.CatchUpUs + 10_000; t += 1_000)
        {
            long local = feel.LocalUs(0, t);
            monotonic &= local >= previous;
            maxLag = Math.Max(maxLag, t - local);
            previous = local;
        }
        Check(monotonic && maxLag == stop &&
            feel.LocalUs(0, at + stop + ExpeditionImpactFeel.CatchUpUs) == at + stop + ExpeditionImpactFeel.CatchUpUs,
            "Hit-stop time is monotonic, lags at most its stop and fully catches up in 110 ms without a jump");
        float kick = feel.Recoil(0, at + stop + 80_000).Length();
        Check(kick > .1f && feel.Recoil(0, at + stop + 700_000).Length() == 0 && feel.Recoil(1, at + stop + 80_000).Length() == 0,
            "Heavy knockback pushes only the target after its stop and settles");
        // Phase 4: the bar shakes now, but only on big events, by trauma, within 4 px, translation only.
        float heavyShake = Stage.LastShakePixels;
        Check(ImpactFeelOptions.ScreenShake == false || ImpactFeelOptions.ReduceMotion ||
            heavyShake > 0 && heavyShake <= (Stage.CompactStage ? ExpeditionImpactFeel.CompactShakePx : ExpeditionImpactFeel.WindowShakePx),
            $"Foreman slam shakes the camera by trauma ({heavyShake:0.0} px, cap {(Stage.CompactStage ? ExpeditionImpactFeel.CompactShakePx : ExpeditionImpactFeel.WindowShakePx):0} px)");
        CheckHudOutsideShake();

        // Phase 1 feel, on an isolated feel instance fed with real emitted events, so live
        // combat blows in the same window cannot change the expected numbers.
        Step(.6, null);
        int shot = Emit("ActionResolved", 1, 3, ExpeditionActionProfile.Gunner, 100, 70);
        var shotFrame = Step(0, "impact-shot");
        var shotEntry = shotFrame.Feedback.Single(e => e.Id == shot);
        var shotData = shotEntry.Spatial!;
        var isoWorld = new Node3D();
        var iso = new ExpeditionImpactFeel(isoWorld);
        iso.RegisterStops(new[] { shotEntry });
        iso.Spawn(shotEntry, ExpeditionImpactFeel.Classify(shotEntry), new Vector3(1, .6f, 0), new Vector3(-3, .8f, 0),
            new Vector3(1, 0, 0), 3, .88f, 1f);
        long sAt = shotData.AtUs, sStop = iso.StopFor(shot);
        iso.Update(sAt, Basis.Identity);
        long expected = (long)Math.Round((ExpeditionImpactFeel.BaseStopUs + ExpeditionImpactFeel.ScaleStopUs * .3) *
            ExpeditionImpactFeel.RangedStopFactor);
        Check(shotData.Action!.ReleasedAtUs != null && sStop == expected &&
            iso.LocalUs(3, sAt + sStop / 2) == sAt && iso.LocalUs(1, sAt + sStop / 2) == sAt + sStop / 2,
            $"Ranged blow stops only its target, sized by the blow ({sStop / 1000.0:0.#} ms for 30 of 100 HP)");
        var j0 = iso.Recoil(3, sAt + 1_000);
        var j1 = iso.Recoil(3, sAt + 1_000 + ExpeditionImpactFeel.JoltStepUs);
        Check(j0.Length() > .02f && Math.Abs(j0.Y) < 1e-5f && j0.Dot(j1) < 0 &&
            iso.Recoil(3, sAt + sStop - 1_000).Length() < j0.Length(),
            "Target trembles horizontally during its stop, alternating each frame and decaying");
        var held = iso.Body(3, sAt + sStop / 2);
        var pushed = iso.Body(3, sAt + sStop + 60_000);
        var later = iso.Body(3, sAt + sStop + 450_000);
        float volume = held.Scale.X * held.Scale.Y * held.Scale.Z;
        Check(held.Scale.Y < 1 && Math.Abs(volume - 1) < 1e-3f && held.Lean != Basis.Identity &&
            pushed.Offset.X > .1f && later.Scale.IsEqualApprox(Vector3.One) && later.Lean == Basis.Identity &&
            later.Offset.Length() < 1e-4f,
            "Struck enemy squashes with constant volume, leans and is knocked away, then settles");
        Check(iso.Body(1, sAt + sStop / 2).Lean == Basis.Identity && iso.Body(1, sAt + sStop / 2).Offset == Vector3.Zero,
            "The shooter neither leans nor moves from its own shot");
        var peak = iso.FlashTint(3, sAt + 10_000);
        var fade = iso.FlashTint(3, sAt + 70_000);
        Check(peak is { } p && (ImpactFeelOptions.ReduceFlashes || p.R == 1 && p.G == 1 && p.B == 1 && p.A == 1) &&
            fade is { } f && f.A < (peak?.A ?? 0) && iso.FlashTint(3, sAt + 200_000) == null,
            "Enemy flashes pure white for two frames, then fades out");
        // A flurry: the third stop inside 300 ms shrinks; a later blow does not.
        Step(.4, null);
        // One blow every 20 ms (a frame apart): the per-frame budget of two stops is checked separately.
        var flurryEntries = new List<ExpeditionEvent>();
        int Blow(string label)
        {
            int id = Emit("ActionResolved", 1, 3, ExpeditionActionProfile.Gunner, 100, 70);
            flurryEntries.AddRange(Step(.02, label).Feedback.Where(e => e.Id == id));
            return id;
        }
        int f1 = Blow("impact-flurry-1"), f2 = Blow("impact-flurry-2"), f3 = Blow("impact-flurry");
        foreach (var entry in flurryEntries) iso.RegisterStops(new[] { entry });
        Check(iso.StopFor(f1) == expected && iso.StopFor(f2) == expected &&
            iso.StopFor(f3) == (long)Math.Round(expected * ExpeditionImpactFeel.DenseStopFactor),
            "Third blow inside 300 ms gets a shorter stop, so a flurry never stutters");
        isoWorld.Free();
        // Live stage: the struck enemy flashes through its own overlay, not the shared material.
        var enemies = (List<ExpeditionActor>)Field(typeof(ExpeditionStage), "_enemies").GetValue(Stage)!;
        int live = Emit("ActionResolved", 1, 3, ExpeditionActionProfile.Gunner, 100, 70);
        Step(0, null);
        Step(.005, null);
        var hitMaterial = ((ExpeditionGeometry)Field(typeof(ExpeditionStage), "_geometry").GetValue(Stage)!).Material("hit");
        var overlays = enemies[0].GetNode<Node3D>("Visual").FindChildren("*", "MeshInstance3D", true, false)
            .Cast<MeshInstance3D>().Select(m => m.MaterialOverlay).Where(m => m != null).Distinct().ToArray();
        Check(enemies[0].ExternalFlash && overlays.Length == 1 && overlays[0] != hitMaterial && feel.StopFor(live) > 0,
            "Enemy flash uses its own per-instance overlay, not the shared hit material");
        Step(.6, null);

        // Distinct profiles per family.
        int common = Emit("ActionResolved", 1, 3, ExpeditionActionProfile.Gunner, 100, 90);
        int block = EmitPrevented(3, 0, ExpeditionActionProfile.Scavenger, guard.Health, guard.Health - 5, 15);
        guard.Health -= 30;
        int heal = Emit("ActionResolved", 2, 0, ExpeditionActionProfile.Infusion, guard.Health, guard.Health + 30);
        guard.Health += 30;
        var mixed = Step(0, "impact-profiles");
        var profiles = mixed.Feedback.Where(e => e.Id == common || e.Id == block || e.Id == heal)
            .Select(ExpeditionImpactFeel.Classify).ToArray();
        Check(profiles.SequenceEqual(new[] { ImpactProfile.Common, ImpactProfile.Block, ImpactProfile.Heal }) &&
            new[] { common, block, heal }.All(id => feel.Sync.TryGetValue(id, out var s) && s.FirstVisible == mixed.VisualUs),
            "Common, block and heal profiles spawn distinct VFX on their impact frame");

        // Budget: a burst far above any real frame stays inside the fixed pools.
        var burst = new List<int>();
        for (int i = 0; i < 40; i++) burst.Add(Emit("ActionResolved", 3, 0, ExpeditionActionProfile.ForemanHeavy, guard.Health, guard.Health - 1));
        for (int i = 0; i < 40; i++) burst.Add(Emit("ActionResolved", 1, 3, ExpeditionActionProfile.Gunner, 100, 90));
        Step(.001, "impact-burst");
        int cap = ExpeditionImpactFeel.SparkCapacity + ExpeditionImpactFeel.PuffCapacity + ExpeditionImpactFeel.RingCapacity;
        Check(feel.LiveElements <= cap && feel.DrawnElements <= cap + 48,
            $"Burst of 80 impacts stays within the {cap}-element pools (live {feel.LiveElements})");
        Step(1.2, "impact-settled");
        Check(burst.Concat(new[] { heavy, common, block, heal }).All(id => !feel.Alive(id)) &&
            feel.LocalUs(0, at + 1_300_000) == at + 1_300_000, "Every fixture element and hit-stop expires");
        Check(Enumerable.Range(0, 101).All(i => ExpeditionVitals.NumberPop(i / 100f) <= 1f),
            "Number pop never exceeds its reserved rect");
        _impactChecks = new { heavyKick = kick, maxLagUs = maxLag, capacity = cap, heavyStopUs = stop, shotStopUs = sStop,
            heldSquashY = held.Scale.Y, heavyShakePx = heavyShake };
        await Capture("impact-fixture");
    }

    private int EmitPrevented(int source, int target, ExpeditionActionProfile profile, float before, float after, float prevented)
    {
        var view = Sim.ReadView();
        long sequence = view.LastEventSequence + 1;
        var action = NewAction(sequence, source, target, profile, 100f, view.Spatial!.SimulationUs);
        typeof(ExpeditionSimulation).GetMethod("EmitSpatial", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(Sim, new object?[] { "ActionResolved", action, "Applied", before, after, prevented, 0f, null });
        return (int)sequence;
    }

    private object ImpactReport()
    {
        static object? Spread(IEnumerable<double> values)
        {
            var data = values.Order().ToArray();
            if (data.Length == 0) return null;
            return new { count = data.Length, min = data[0], p50 = data[data.Length / 2],
                p95 = data[(int)Math.Ceiling(data.Length * .95) - 1], max = data[^1] };
        }
        return new
        {
            compactPitchDegrees = Stage.CompactStage ? ExpeditionStage.CompactPitch * 180 / Math.PI : TrialGroupCamera.Pitch * 180 / Math.PI,
            syncChecked = _syncChecked, syncMissed = _syncMissed,
            vfxLagUs = Spread(_syncLagUs.Select(v => (double)v)), numberLagUs = Spread(_numberLagUs.Select(v => (double)v)),
            allyHeightPx = Spread(_allyHeights.Select(v => (double)v)),
            liveElements = Spread(_liveElements.Select(v => (double)v)), drawnElements = Spread(_drawnElements.Select(v => (double)v)),
            nodes = Spread(_nodes.Select(v => (double)v)), drawCalls = Spread(_drawCalls.Select(v => (double)v)),
            feelMs = Spread(_feelMs), checks = _impactChecks,
            options = new { ImpactFeelOptions.ReduceFlashes, ImpactFeelOptions.ReduceMotion, ImpactFeelOptions.ScreenShake }
        };
    }
}
