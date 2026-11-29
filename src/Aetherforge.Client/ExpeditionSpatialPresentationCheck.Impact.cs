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
        long hold = at + 30_000;
        Check(feel.LocalUs(0, hold) == at && feel.LocalUs(3, hold) == at &&
            feel.LocalUs(1, hold) == hold && feel.LocalUs(2, hold) == hold,
            "Hit-stop holds only the attacker and target (30 ms sample inside 55 ms)");
        var inside = Step(.03, "impact-heavy-hold");
        Check(inside.View.Spatial!.SimulationUs - simBefore == 30_000 && inside.VisualUs == inside.View.Spatial.SimulationUs,
            "Hit-stop leaves the simulation clock and cadence untouched (sim +30 ms for a 30 ms step)");
        long previous = long.MinValue, maxLag = 0;
        bool monotonic = true;
        for (long t = at - 10_000; t <= at + ExpeditionImpactFeel.HeavyStopUs + ExpeditionImpactFeel.CatchUpUs + 10_000; t += 1_000)
        {
            long local = feel.LocalUs(0, t);
            monotonic &= local >= previous;
            maxLag = Math.Max(maxLag, t - local);
            previous = local;
        }
        Check(monotonic && maxLag == ExpeditionImpactFeel.HeavyStopUs &&
            feel.LocalUs(0, at + ExpeditionImpactFeel.HeavyStopUs + ExpeditionImpactFeel.CatchUpUs) == at + ExpeditionImpactFeel.HeavyStopUs + ExpeditionImpactFeel.CatchUpUs,
            "Hit-stop time is monotonic, lags at most 55 ms and fully catches up in 110 ms without a jump");
        float kick = feel.Recoil(0, at + 25_000).Length();
        Check(kick > .2f && feel.Recoil(0, at + 400_000).Length() == 0 && feel.Recoil(1, at + 25_000).Length() == 0,
            "Heavy recoil kicks only the target and settles");
        Check(feel.Shake(at + 20_000, Basis.Identity, compact: true) == Vector3.Zero ||
            ImpactFeelOptions.ScreenShake == true, "Compact bar keeps camera shake off by default");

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
        _impactChecks = new { heavyKick = kick, maxLagUs = maxLag, capacity = cap };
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
