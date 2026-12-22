using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Aetherforge.Domain;
using Godot;

/// <summary>GAMELAB-88 phase 2: death as a reward, slow motion, and the route left untouched by presentation.</summary>
public partial class ExpeditionSpatialPresentationCheck
{
    private readonly SortedDictionary<int, string> _routeEvents = new();
    private readonly HashSet<int> _slowStages = new();
    private long _maxSlowLagUs;
    private int _slowFrames, _deferredSync, _corpseFrames, _hiddenCorpses;
    private object? _deathChecks, _routeIdentity;

    /// <summary>Per measured route frame: authoritative events, slow-motion lag and vanished corpses.</summary>
    private void RecordRoute(PresentationBatch frame)
    {
        foreach (var e in frame.Confirmed) _routeEvents[e.Id] = RouteKey(e);
        long lag = ExpeditionStage.StageClock(frame) - Stage.StageUs;
        if (lag > 0)
        {
            _slowFrames++;
            _slowStages.Add(frame.View.StageIndex);
            _maxSlowLagUs = Math.Max(_maxSlowLagUs, lag);
        }
        var enemies = frame.View.SpatialEnemies;
        if (frame.View.Phase == ExpeditionPhase.March) return;
        for (int i = 0; i < enemies.Count; i++)
        {
            if (enemies[i].Health > 0 || !Stage.Feel.Vanished(i + 3, Stage.StageUs)) continue;
            _corpseFrames++;
            if (!Stage.ActorVisible(i + 3)) _hiddenCorpses++;
        }
    }

    private static string RouteKey(ExpeditionEvent e)
    {
        var data = e.Spatial;
        static string F(float? v) => v?.ToString("R", CultureInfo.InvariantCulture) ?? "-";
        return string.Join("|", e.Id, e.Kind, CombatPresentationCoordinator.EventUs(e), e.Actor, e.Target, F(e.Amount),
            F(data?.HealthBefore), F(data?.HealthAfter), F(data?.PreventedAmount), data?.Action?.Id, data?.Action?.Profile,
            data?.Reason, data?.EncounterId);
    }

    /// <summary>
    /// The route seen through the full presentation (hit-stop, slow motion, deaths, numbers, audio)
    /// must equal a pure domain run of the same seed and party: same ids, kinds, times and HP.
    /// </summary>
    private void CheckRouteIdentity(IReadOnlyList<int> experience)
    {
        var shadow = new ExpeditionSimulation(ExpeditionRuleset.SpatialC2, ExpeditionRewards.DefaultSeed);
        for (int i = 0; i < shadow.Party.Count; i++) shadow.Party[i].GainExperience(experience[i]);
        var expected = new List<string>();
        for (int i = 0; i < 20_000 && !shadow.IsTerminal; i++)
            foreach (var e in shadow.AdvanceDetailed(.05).Events) expected.Add(RouteKey(e));
        int terminal = _routeEvents.Values.ToList().FindIndex(k => k.Contains("|TerminalResultPublished|"));
        var presented = _routeEvents.Values.Take(terminal + 1).ToList();
        int last = expected.FindIndex(k => k.Contains("|TerminalResultPublished|"));
        expected = expected.Take(last + 1).ToList();
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", presented))));
        int differ = presented.Zip(expected).Count(pair => pair.First != pair.Second);
        _routeIdentity = new { events = presented.Count, expected = expected.Count, differ, sha256 = hash,
            resolved = presented.Count(k => k.Contains("|ActionResolved|")) };
        Check(terminal > 0 && presented.Count == expected.Count && differ == 0,
            $"Route events (id, kind, time, HP before/after) equal a pure domain run: {presented.Count} events, sha256 {hash[..12]}");
        // The Hermite catch-up keeps the slow-motion slope for a moment, so the lag peaks slightly above
        // freeze + 0.7 x slow (about 267 ms) before it eases back to zero.
        Check(_slowStages.Count == 5 && _maxSlowLagUs <= 300_000,
            $"Slow motion on each stage's last kill ({_slowStages.Count} stages, {_slowFrames} frames, max lag {_maxSlowLagUs / 1000.0:0} ms) and it always rejoins");
        Check(_corpseFrames > 0 && _hiddenCorpses == _corpseFrames,
            $"Killed enemies vanish after lying on the floor ({_corpseFrames} sampled frames)");
    }

    private void CheckDeathFeel()
    {
        // Real emitted events (lethal, per killer) on isolated feel instances.
        Step(.6, null);
        int hammer = Emit("ActionResolved", 0, 3, ExpeditionActionProfile.Guard, 12, 0);
        int shot = Emit("ActionResolved", 1, 4, ExpeditionActionProfile.Gunner, 12, 0);
        int potion = Emit("ActionResolved", 2, 3, ExpeditionActionProfile.Alchemist, 12, 0);
        var frame = Step(0, "death-fixture");
        Step(0, null);
        // The live enemies are still alive in the simulation: authoritative HP wins over the fixture.
        var living = Enumerable.Range(0, Sim.Enemies.Count).Where(i => Sim.Enemies[i].Health > 0).Select(i => i + 3).ToArray();
        Check(living.Length > 0 && living.All(slot => Stage.ActorVisible(slot) && Stage.Feel.DeathStyleOf(slot) == null),
            $"A death motion never plays on an enemy the simulation keeps alive ({living.Length} living fixture targets)");
        ExpeditionEvent Entry(int id) => frame.Feedback.Single(e => e.Id == id);
        var source = new Vector3(-3, .8f, 0);
        var contact = new Vector3(1, .6f, 0);
        var feet = new Vector3(1, 0, 0);

        // Hammer: thrown back and up about one body, spinning, one hop with squash, rests, vanishes.
        var world = new Node3D();
        var iso = new ExpeditionImpactFeel(world);
        var kill = Entry(hammer);
        iso.RegisterStops(new[] { kill });
        iso.Spawn(kill, ExpeditionImpactFeel.Classify(kill), contact, source, feet, 3, .88f, 1f, "rat");
        long at = kill.Spatial!.AtUs, hold = iso.StopFor(hammer);
        const float center = .44f, height = .88f;
        float Center(long t) { var b = iso.Body(3, t); return (b.Offset + b.Lean * (Vector3.Up * center)).Y; }
        float peak = 0; long peakAt = 0;
        for (long t = at; t <= at + 1_000_000; t += 2_000)
        {
            float y = Center(t);
            if (y > peak) { peak = y; peakAt = t - at; }
        }
        long land = at + hold + 2 * ExpeditionImpactFeel.LaunchPeakUs;
        var landed = iso.Body(3, land + 8_000);
        float hop = 0;
        for (long t = land + 20_000; t < land + ExpeditionImpactFeel.LaunchBounceUs; t += 5_000) hop = Math.Max(hop, Center(t));
        var rest = iso.Body(3, at + 1_400_000);
        float spin = rest.Lean.Orthonormalized().GetRotationQuaternion().GetAngle();
        float rise = (peak - center) / height;
        Check(iso.DeathStyleOf(3) == DeathStyle.Launch && rise is >= .75f and <= 1.1f && peakAt is >= 350_000 and <= 500_000,
            $"Hammer kill throws the body {rise:0.00} bodies up, peaking {peakAt / 1000.0:0} ms after the blow");
        Check(rest.Offset.X > .5f && Math.Abs(spin - Mathf.Pi) < .05f && landed.Lean.Y.Length() < .9f &&
            hop > Center(at + 1_400_000) + .04f,
            $"It flies away from the attacker, spins {Mathf.RadToDeg(spin):0}°, lands with a squash and hops once");
        Check(Math.Abs(Center(at + 1_400_000) - center) < .02f && Math.Abs(Center(at + 1_400_000) - Center(at + 1_550_000)) < 1e-4f &&
            !iso.Vanished(3, at + 1_550_000) && iso.Vanished(3, at + 1_900_000),
            "The body rests on the floor until 1.6 s after the blow, then vanishes by 1.9 s");
        Check(Enumerable.Range(0, 200).All(i => iso.Body(3, at + i * 10_000).Offset.Y >= -1f) &&
            iso.FramingReach(3, at + 200_000).Apex.Y > .7f &&
            iso.FramingReach(3, at + 200_000).Landing.X >= rest.Offset.X + .6f * center,
            "Framing reserves the whole arc of the throw and the spot where the body lands");

        // Shot: a short topple onto its back, with a small rebound.
        var shotEntry = Entry(shot);
        iso.RegisterStops(new[] { shotEntry });
        iso.Spawn(shotEntry, ExpeditionImpactFeel.Classify(shotEntry), contact, source, feet, 4, 2.25f, 1f, "scavenger");
        long shotHold = iso.StopFor(shot);
        var fallen = iso.Body(4, shotEntry.Spatial!.AtUs + shotHold + 700_000);
        float tilt = fallen.Lean.Orthonormalized().GetRotationQuaternion().GetAngle();
        float lying = (fallen.Offset + fallen.Lean * (Vector3.Up * 1.125f)).Y;
        Check(iso.DeathStyleOf(4) == DeathStyle.Topple && Math.Abs(tilt - Mathf.Pi / 2) < .03f && lying < .4f &&
            iso.Body(4, shotEntry.Spatial.AtUs + shotHold + ExpeditionImpactFeel.ToppleUs / 2).Lean.Orthonormalized()
                .GetRotationQuaternion().GetAngle() < Mathf.Pi / 4,
            $"Shot kill topples the body onto its back in {ExpeditionImpactFeel.ToppleUs / 1000} ms (falls with gravity)");
        world.Free();

        // Potion: dissolves into a green puddle, no rotation.
        var melt = new Node3D();
        var acid = new ExpeditionImpactFeel(melt);
        var potionEntry = Entry(potion);
        acid.RegisterStops(new[] { potionEntry });
        acid.Spawn(potionEntry, ExpeditionImpactFeel.Classify(potionEntry), contact, source, feet, 3, .88f, 1f, "rat");
        long pAt = potionEntry.Spatial!.AtUs + acid.StopFor(potion);
        var puddle = acid.Body(3, pAt + ExpeditionImpactFeel.DissolveUs + 50_000);
        var glow = acid.FlashTint(3, pAt + 400_000);
        Check(acid.DeathStyleOf(3) == DeathStyle.Dissolve && puddle.Lean.Y.Length() < .25f && puddle.Lean.X.Length() > 1.2f &&
            puddle.Offset == Vector3.Zero && glow is { } g && (ImpactFeelOptions.ReduceFlashes || g.G > g.R && g.A >= .5f),
            "Potion kill dissolves the body into a jade puddle at its feet");
        melt.Free();

        // Slow motion: two frozen frames, 0.3x, then a smooth, monotonic catch-up.
        long total = ExpeditionImpactFeel.SlowFreezeUs + ExpeditionImpactFeel.SlowUs + ExpeditionImpactFeel.SlowCatchUpUs;
        var timeline = new Node3D();
        var clock = new ExpeditionImpactFeel(timeline);
        clock.RegisterSlowMotion(1_000_000);
        long a = 1_000_000 + ExpeditionImpactFeel.SlowFreezeUs + 50_000, b = a + 200_000;
        double rate = (clock.Warp(b) - clock.Warp(a)) / (double)(b - a);
        bool monotonic = true; double fastest = 0;
        for (long t = 990_000; t <= 1_000_000 + total + 10_000; t += 1_000)
        {
            long step = clock.Warp(t + 1_000) - clock.Warp(t);
            monotonic &= step >= 0 && clock.Warp(t) <= t;
            fastest = Math.Max(fastest, step / 1000.0);
        }
        Check(clock.Warp(1_030_000) == 1_000_000 && Math.Abs(rate - ExpeditionImpactFeel.SlowRate) < .01 && monotonic &&
            clock.Warp(1_000_000 + total) == 1_000_000 + total && fastest < 2.6,
            $"Slow motion holds 2 frames, runs at {rate:0.00}x, catches up in {ExpeditionImpactFeel.SlowCatchUpUs / 1000} ms (peak {fastest:0.0}x) and rejoins");
        timeline.Free();
        _deathChecks = new { launchRiseBodies = rise, launchPeakMs = peakAt / 1000.0, launchSpinDeg = Mathf.RadToDeg(spin),
            toppleDeg = Mathf.RadToDeg(tilt), slowRate = rate, catchUpPeakRate = fastest, deferredSync = _deferredSync };
        Step(1.2, null);
    }
}
