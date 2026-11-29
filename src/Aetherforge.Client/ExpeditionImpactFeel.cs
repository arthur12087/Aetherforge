using System;
using System.Collections.Generic;
using System.Linq;
using Aetherforge.Domain;
using Godot;

/// <summary>Impact families. Each one differs by shape and motion, not only by colour.</summary>
internal enum ImpactProfile { Common, Heavy, Block, Heal, Shield, Fall, Ricochet }

/// <summary>How a killed enemy leaves: the hammer throws it, a shot topples it, a potion dissolves it.</summary>
internal enum DeathStyle { Launch, Topple, Dissolve }

/// <summary>Accessibility and comfort switches for combat feedback.</summary>
internal static class ImpactFeelOptions
{
    /// <summary>Flashes become dim tints and numbers skip their white pop.</summary>
    internal static bool ReduceFlashes;
    /// <summary>Recoil shrinks, particles slow down, numbers neither pop nor rise and the camera never shakes.</summary>
    internal static bool ReduceMotion;
    /// <summary>Null keeps the default (on, at most 4 px on the compact bar); "--screen-shake=off" disables it.</summary>
    internal static bool? ScreenShake;

    static ImpactFeelOptions()
    {
        foreach (var argument in OS.GetCmdlineUserArgs())
        {
            if (argument == "--reduce-flashes") ReduceFlashes = true;
            else if (argument is "--reduce-motion" or "--reduce-ui-motion") ReduceMotion = true;
            else if (argument.StartsWith("--screen-shake")) ScreenShake = !argument.EndsWith("=off");
        }
    }

    internal static bool Shake(bool compact) => !ReduceMotion && (ScreenShake ?? true);
}

/// <summary>
/// Presentation-only combat feel for the spatial expedition: particles, rings, flashes,
/// recoil, per-actor hit-stop and optional camera shake. Every value is a pure function of
/// the presentation clock (VisualUs) and of confirmed events, so pause, hidden frames and
/// checkpoint restore neither replay nor advance anything. Nothing here reads or writes the
/// simulation, HP, rewards or action cadence.
/// </summary>
internal sealed class ExpeditionImpactFeel
{
    // Hit-stop on every damaging blow (Sakurai/Smash: base + share of the blow, capped).
    // The ratio uses the target's health before the blow, so finishing blows stop longest.
    internal const long BaseStopUs = 15_000, ScaleStopUs = 120_000, MaxStopUs = 130_000;
    internal const long HeavyStopUs = 70_000, FallStopUs = 45_000, CatchUpUs = 110_000;
    // Ranged blows freeze only the target and for less; dense flurries shorten later stops.
    internal const float RangedStopFactor = .6f, DenseStopFactor = .6f;
    internal const long DenseWindowUs = 300_000;
    internal const long JoltStepUs = 16_667, FlashPeakUs = 33_000;
    internal const int SparkCapacity = 96, PuffCapacity = 48, RingCapacity = 16;
    // Phase 2, death as a reward. Times are measured from the end of the killing blow's stop,
    // except the vanish, which is measured from the blow itself (the encounter retires its
    // actors two seconds after the last kill, so every corpse is gone before that).
    internal const long LaunchPeakUs = 340_000, LaunchBounceUs = 220_000, ToppleUs = 300_000, DissolveUs = 650_000;
    internal const long VanishAtUs = 1_600_000, VanishUs = 300_000;
    // Slow motion on the stage's last kill and on the Foreman's death: hold two frames, run at
    // 0.3x, then catch up smoothly. Presentation only; it always rejoins the simulation clock.
    internal const long SlowFreezeUs = 33_333, SlowUs = 320_000, SlowCatchUpUs = 300_000;
    internal const float SlowRate = .3f;
    // Phase 4, camera and budget. Trauma (Eiserloh): big events add trauma, shake = trauma^2 on
    // smooth noise, no rotation, capped to a few pixels on the compact bar; trauma decays linearly.
    internal const float TraumaDecay = 1.6f, CompactShakePx = 4, WindowShakePx = 7, ShakeHz = 18;
    internal const float HeavyTrauma = .5f, ForemanDeathTrauma = .5f, ClearTrauma = .3f, HammerTrauma = .25f;
    // Per frame: at most one shake and two hit-stops; the lowest-priority blows go without.
    internal const int MaxStopsPerFrame = 2;
    /// <summary>
    /// The budget counts by event time in 60 Hz frames, not by batch, so a live run, a slower
    /// sampling and a checkpoint restore (one batch of everything visible) keep the same stops.
    /// </summary>
    internal const long BudgetFrameUs = 16_667;
    private static long Bucket(long atUs) => atUs >= 0 ? atUs / BudgetFrameUs : (atUs - BudgetFrameUs + 1) / BudgetFrameUs;

    private readonly struct Stop
    {
        internal readonly long At, Duration, Base;
        internal readonly int A, B, Id, Priority;
        internal Stop(long at, long duration, int a, int b, int id = 0, int priority = 0, long @base = 0)
        { At = at; Duration = duration; A = a; B = b; Id = id; Priority = priority; Base = @base; }
    }

    /// <summary>
    /// How the struck body sells one blow: it trembles in place during its hit-stop
    /// (Jolt), then is knocked away along the blow (Kick) and settles back unless the blow
    /// was lethal, while it leans away (Lean, enemies only) and squashes with constant volume
    /// (Squash) that rebounds with a small overshoot.
    /// </summary>
    private readonly struct Kick
    {
        internal readonly long At, Hold, Life;
        internal readonly int Slot;
        internal readonly Vector3 Direction;
        internal readonly float Amplitude, Jolt, Lean, Squash;
        internal readonly bool Stay;
        internal Kick(long at, long hold, long life, int slot, Vector3 direction, float amplitude,
            float jolt = 0, float lean = 0, float squash = 0, bool stay = false)
        {
            At = at; Hold = hold; Life = life; Slot = slot; Direction = direction; Amplitude = amplitude;
            Jolt = jolt; Lean = lean; Squash = squash; Stay = stay;
        }
    }

    private readonly struct Flash
    {
        internal readonly long At, Life;
        internal readonly int Slot;
        internal readonly Color Color;
        internal readonly float Peak;
        internal readonly bool White;
        internal Flash(long at, long life, int slot, Color color, float peak = .62f, bool white = false)
        { At = at; Life = life; Slot = slot; Color = color; Peak = peak; White = white; }
    }

    /// <summary>
    /// A killed enemy's exit, sampled analytically from the presentation clock. The body pivots
    /// about its own centre (Center above the feet); Up and Along are its half extents along the
    /// body's up axis and along the turning direction, so a turned body still rests on the floor.
    /// </summary>
    private readonly struct Death
    {
        internal readonly long At, Hold;
        internal readonly int Slot;
        internal readonly DeathStyle Style;
        internal readonly Vector3 Direction, Axis;
        internal readonly float Center, Up, Along, Peak, Reach, Spin;
        internal Death(long at, long hold, int slot, DeathStyle style, Vector3 direction, Vector3 axis,
            float center, float up, float along, float peak, float reach, float spin)
        {
            At = at; Hold = hold; Slot = slot; Style = style; Direction = direction; Axis = axis;
            Center = center; Up = up; Along = along; Peak = peak; Reach = reach; Spin = spin;
        }
        internal float Rest(float angle) => Up * Math.Abs(Mathf.Cos(angle)) + Along * Math.Abs(Mathf.Sin(angle));
    }

    private readonly ImpactPool _sparks, _puffs, _rings;
    private readonly List<Death> _deaths = new();
    private readonly List<long> _slowMotion = new();
    private readonly List<Stop> _stops = new();
    private readonly List<Kick> _kicks = new();
    private readonly List<Flash> _flashes = new();
    private readonly List<(long At, float Add)> _trauma = new();
    private readonly HashSet<int> _shaken = new();
    internal int BudgetedStops { get; private set; }
    internal int TraumaEvents => _trauma.Count;
    private readonly Dictionary<int, (long At, long FirstVisible)> _sync = new();
    private readonly Dictionary<ulong, (MeshInstance3D[] Meshes, StandardMaterial3D Overlay, bool On)> _overlays = new();
    private readonly HashSet<int> _registered = new();
    private readonly HashSet<int> _spawned = new();
    private readonly Dictionary<int, long> _stopFor = new();
    private readonly List<(int Id, long At)> _recentStops = new();
    private Vector3 _screenRight = Vector3.Right;

    internal ExpeditionImpactFeel(Node3D world)
    {
        _sparks = new ImpactPool(world, "ImpactSparks", new BoxMesh { Size = Vector3.One }, SparkCapacity, additive: true);
        _puffs = new ImpactPool(world, "ImpactPuffs",
            new SphereMesh { Radius = .5f, Height = 1, RadialSegments = 10, Rings = 5 }, PuffCapacity, additive: false);
        _rings = new ImpactPool(world, "ImpactRings",
            new TorusMesh { InnerRadius = .44f, OuterRadius = .5f, Rings = 24, RingSegments = 4 }, RingCapacity, additive: true);
    }

    internal int LiveElements => _sparks.Live + _puffs.Live + _rings.Live;
    internal int DrawnElements => _sparks.Drawn + _puffs.Drawn + _rings.Drawn;
    internal int PartyElements => _sparks.PartyLive + _puffs.PartyLive + _rings.PartyLive;
    internal int ActiveStops => _stops.Count;
    internal bool Alive(int id) => _sparks.Contains(id) || _puffs.Contains(id) || _rings.Contains(id);
    internal int PoolDrawCalls => 3;
    /// <summary>Authoritative impact time and the first presentation time any of its VFX were drawn.</summary>
    internal IReadOnlyDictionary<int, (long At, long FirstVisible)> Sync => _sync;

    internal void Reset()
    {
        _sparks.Clear(false); _puffs.Clear(false); _rings.Clear(false);
        _stops.Clear(); _kicks.Clear(); _flashes.Clear(); _trauma.Clear(); _shaken.Clear(); _deaths.Clear(); _slowMotion.Clear();
        _registered.Clear(); _spawned.Clear(); _stopFor.Clear(); _recentStops.Clear();
        foreach (var pair in _overlays) SetOverlay(pair.Value, null);
        _overlays.Clear();
    }

    /// <summary>A new enemy composition keeps party feedback (heals, shields) and drops the rest.</summary>
    internal void ClearEnemyFeedback()
    {
        _sparks.Clear(true); _puffs.Clear(true); _rings.Clear(true);
        _stops.RemoveAll(s => s.A >= 3 || s.B >= 3);
        _kicks.RemoveAll(k => k.Slot >= 3);
        _flashes.RemoveAll(f => f.Slot >= 3);
        _deaths.RemoveAll(d => d.Slot >= 3);
    }

    internal static ImpactProfile Classify(ExpeditionEvent entry)
    {
        var data = entry.Spatial;
        if (entry.Kind == "ShieldActivated") return ImpactProfile.Shield;
        if (entry.Kind == "heal" || data?.Action?.Profile == ExpeditionActionProfile.Infusion) return ImpactProfile.Heal;
        if (data == null || data.EffectiveAmount <= 0) return ImpactProfile.Ricochet;
        if (data.IsLethal) return ImpactProfile.Fall;
        if (data.Action?.Profile == ExpeditionActionProfile.ForemanHeavy) return ImpactProfile.Heavy;
        if (data.PreventedAmount > 0) return ImpactProfile.Block;
        return ImpactProfile.Common;
    }

    /// <summary>Hit-stop for one damaging blow before flurry damping.</summary>
    internal static long StopUs(ExpeditionSpatialEvent data)
    {
        float ratio = Math.Clamp(data.EffectiveAmount / Math.Max(1f, data.HealthBefore), 0, 1);
        double us = BaseStopUs + ScaleStopUs * ratio;
        if (data.Action?.ReleasedAtUs != null) us *= RangedStopFactor;
        if (data.Action?.Profile == ExpeditionActionProfile.ForemanHeavy) us = Math.Max(us, HeavyStopUs);
        if (data.IsLethal) us = Math.Max(us, FallStopUs);
        return (long)Math.Round(Math.Min(us, MaxStopUs));
    }

    /// <summary>Registered hit-stop of an impact (0 when it had none).</summary>
    internal long StopFor(int eventId) => _stopFor.TryGetValue(eventId, out var us) ? us : 0;

    /// <summary>
    /// Register hit-stops before poses are sampled, so the impact frame already freezes. Every
    /// damaging blow stops its target; melee blows also stop the attacker (both hold for the
    /// same time). The third and later stops inside 300 ms shrink, so a flurry never stutters.
    /// </summary>
    internal void RegisterStops(IReadOnlyList<ExpeditionEvent> feedback)
    {
        List<(ExpeditionEvent Entry, ExpeditionSpatialEvent Data, ExpeditionSpatialAction Action, long Base)>? blows = null;
        foreach (var entry in feedback)
        {
            if (entry.Kind != "ActionResolved" || entry.Spatial is not { EffectiveAmount: > 0, Action: { } action } data ||
                action.Profile == ExpeditionActionProfile.Infusion || !_registered.Add(entry.Id)) continue;
            (blows ??= new()).Add((entry, data, action, StopUs(data)));
        }
        if (blows == null) return;
        // Frame budget: two hit-stops at most per 60 Hz frame of event time. The Foreman's slam
        // outranks kills, kills outrank hits, then the longer stop wins. Stops already registered in
        // the same frame compete too, so the outcome does not depend on how events were batched.
        foreach (var frame in blows.GroupBy(b => Bucket(b.Data.AtUs)))
        {
            var existing = _stops.Where(s => Bucket(s.At) == frame.Key).ToArray();
            var kept = existing.Select(s => (s.Id, s.Priority, s.Base))
                .Concat(frame.Select(b => (b.Entry.Id, StopPriority(b.Data), b.Base)))
                .OrderByDescending(c => c.Item2).ThenByDescending(c => c.Item3).ThenBy(c => c.Item1)
                .Take(MaxStopsPerFrame).Select(c => c.Item1).ToHashSet();
            foreach (var stop in existing)
            {
                if (kept.Contains(stop.Id)) continue;
                _stops.RemoveAll(s => s.Id == stop.Id);
                _recentStops.RemoveAll(r => r.Id == stop.Id);
                _stopFor[stop.Id] = 0; BudgetedStops++;
            }
            foreach (var (entry, data, action, stop) in frame)
            {
                if (!kept.Contains(entry.Id)) { _stopFor[entry.Id] = 0; BudgetedStops++; continue; }
                long duration = stop;
                _recentStops.RemoveAll(r => r.At <= data.AtUs - DenseWindowUs);
                if (_recentStops.Count(r => r.At <= data.AtUs) >= 2 && action.Profile != ExpeditionActionProfile.ForemanHeavy)
                    duration = (long)Math.Round(duration * DenseStopFactor);
                _recentStops.Add((entry.Id, data.AtUs));
                int attacker = action.ReleasedAtUs.HasValue ? -1 : action.Source;
                _stops.Add(new Stop(data.AtUs, duration, attacker, entry.Target, entry.Id, StopPriority(data), stop));
                _stopFor[entry.Id] = duration;
            }
        }
    }

    private static int StopPriority(ExpeditionSpatialEvent data) =>
        data.Action?.Profile == ExpeditionActionProfile.ForemanHeavy ? 3 : data.IsLethal ? 2 : 1;

    /// <summary>
    /// Trauma of one frame: only the largest of its big events counts (one shake per frame).
    /// Foreman slam and Foreman death +0.5, the stage-clearing kill +0.3, a heavy or lethal hammer +0.25.
    /// </summary>
    internal void RegisterTrauma(IReadOnlyList<ExpeditionEvent> feedback, Func<int, string> kindOf, bool cleared)
    {
        float add = 0; long at = 0;
        foreach (var entry in feedback)
        {
            if (entry.Kind != "ActionResolved" || entry.Spatial is not { EffectiveAmount: > 0, Action: { } action } data ||
                action.Profile == ExpeditionActionProfile.Infusion || !_shaken.Add(entry.Id)) continue;
            float value = 0;
            if (action.Profile == ExpeditionActionProfile.ForemanHeavy) value = HeavyTrauma;
            if (data.IsLethal && entry.Target >= 3)
                value = Math.Max(value, kindOf(entry.Target) == "foreman" ? ForemanDeathTrauma : cleared ? ClearTrauma : 0);
            if (action.Profile == ExpeditionActionProfile.Guard && entry.Target >= 3 &&
                (data.IsLethal || data.EffectiveAmount >= .25f * Math.Max(1, data.HealthBefore)))
                value = Math.Max(value, HammerTrauma);
            if (value > add) { add = value; at = data.AtUs; }
        }
        if (add <= 0) return;
        // One shake per 60 Hz frame of event time, whatever the batching: the larger add stays.
        int same = _trauma.FindIndex(t => Bucket(t.At) == Bucket(at));
        if (same >= 0)
        {
            if (_trauma[same].Add >= add) return;
            _trauma.RemoveAt(same);
        }
        int index = _trauma.FindIndex(t => t.At > at);
        if (index < 0) _trauma.Add((at, add)); else _trauma.Insert(index, (at, add));
    }

    /// <summary>Trauma at a time: adds clamp at 1 and everything decays linearly.</summary>
    internal float Trauma(long nowUs)
    {
        float value = 0; long last = long.MinValue;
        foreach (var (at, add) in _trauma)
        {
            if (at > nowUs) break;
            if (last != long.MinValue) value = Math.Max(0, value - TraumaDecay * (at - last) / 1e6f);
            value = Math.Min(1, value + add);
            last = at;
        }
        return last == long.MinValue ? 0 : Math.Max(0, value - TraumaDecay * (nowUs - last) / 1e6f);
    }

    /// <summary>
    /// Per-actor presentation time. Inside a stop the actor holds the impact pose; afterwards it
    /// catches up faster than real time, so it never lags behind and never jumps.
    /// </summary>
    internal long LocalUs(int slot, long visualUs)
    {
        long lag = 0;
        foreach (var stop in _stops)
        {
            if (stop.A != slot && stop.B != slot) continue;
            long dt = visualUs - stop.At;
            if (dt <= 0 || dt >= stop.Duration + CatchUpUs) continue;
            long value = dt < stop.Duration ? dt : stop.Duration - (dt - stop.Duration) * stop.Duration / CatchUpUs;
            lag = Math.Max(lag, value);
        }
        return visualUs - lag;
    }

    /// <param name="mass">How much the body yields: 1 for small enemies, low for the armoured Foreman,
    /// about a third for allies, whose own hurt clips carry the reaction.</param>
    /// <param name="kind">Enemy kind of the target; it shapes how a killed body turns and lands.</param>
    internal void Spawn(ExpeditionEvent entry, ImpactProfile profile, Vector3 contact, Vector3 source, Vector3 targetFeet,
        int target, float targetHeight, float mass = 1f, string kind = "")
    {
        if (!_spawned.Add(entry.Id)) return;
        long at = CombatPresentationCoordinator.EventUs(entry);
        bool party = target < 3;
        float motion = ImpactFeelOptions.ReduceMotion ? .45f : 1f;
        var away = contact - source; away.Y = 0;
        away = away.LengthSquared() > 1e-6f ? away.Normalized() : Vector3.Right;
        var side = away.Cross(Vector3.Up).Normalized();
        uint seed = (uint)entry.Id * 2654435761u;
        _sync[entry.Id] = (at, -1);
        long hold = StopFor(entry.Id);
        bool ranged = entry.Spatial?.Action?.ReleasedAtUs != null;
        bool enemy = !party;
        float give = mass * motion;
        // Tremor in place during the stop: ~7 % of body height, a few screen pixels on the bar.
        float jolt = hold > 0 ? Math.Clamp(targetHeight * .07f, .035f, .12f) * (ImpactFeelOptions.ReduceMotion ? .4f : 1f) : 0;
        float lean = enemy ? 1f : 0f;
        float squash = party ? .6f : 1f;
        switch (profile)
        {
            case ImpactProfile.Common:
                Core(entry.Id, at, contact, .34f, .09f, new Color(1, .86f, .58f), party);
                Fan(entry.Id, at, contact, away, side, 6, 3.6f * motion, .22f, new Color(1, .78f, .42f), party, seed, spread: 1.1f);
                _kicks.Add(new Kick(at, hold, 320_000, target, away, (ranged ? .22f : .45f) * give, jolt,
                    (ranged ? .22f : .38f) * lean * motion, (ranged ? .07f : .14f) * squash));
                _flashes.Add(new Flash(at, 100_000, target, new Color(1, .93f, .80f), white: true));
                break;
            case ImpactProfile.Heavy:
                Core(entry.Id, at, contact, .62f, .12f, new Color(1, .74f, .40f), party);
                Fan(entry.Id, at, contact, away, side, 12, 5.2f * motion, .34f, new Color(1, .62f, .26f), party, seed, spread: 1.6f);
                Shockwave(entry.Id, at, targetFeet + Vector3.Up * .05f, 2.6f, .42f, new Color(1, .66f, .30f, .9f), party);
                Dust(entry.Id, at, targetFeet, 7, 1.9f * motion, .55f, party, seed);
                _kicks.Add(new Kick(at, hold, 420_000, target, away, .60f * give, jolt * 1.3f, .50f * lean * motion, .20f * squash));
                _flashes.Add(new Flash(at, 120_000, target, new Color(1, .82f, .62f), white: true));
                break;
            case ImpactProfile.Block:
                // Deflection: short ochre sparks fan sideways and back toward the attacker.
                var deflect = (-away + Vector3.Up * .2f).Normalized();
                Fan(entry.Id, at, contact, deflect, side, 5, 3.0f * motion, .18f, new Color(1, .82f, .36f), party, seed, spread: 1.9f);
                Halo(entry.Id, at, contact, .55f, .95f, .22f, new Color(.95f, .76f, .34f, .9f), party);
                _kicks.Add(new Kick(at, hold, 160_000, target, away, .06f * give, jolt * .6f, .10f * lean * motion, .05f * squash));
                _flashes.Add(new Flash(at, 55_000, target, new Color(.98f, .82f, .46f)));
                break;
            case ImpactProfile.Fall when enemy:
                Core(entry.Id, at, contact, .52f, .12f, new Color(1, .86f, .58f), party);
                Fan(entry.Id, at, contact, away, side, 10, 4.6f * motion, .32f, new Color(1, .72f, .36f), party, seed, spread: 1.3f);
                // The body trembles through the stop; the death motion then owns it (no permanent push).
                _kicks.Add(new Kick(at, hold, 1, target, away, 0, jolt * 1.15f));
                _flashes.Add(new Flash(at, 110_000, target, new Color(1, .90f, .74f), white: true));
                Die(entry, at, hold, target, away, targetFeet, targetHeight, kind, motion, seed);
                break;
            case ImpactProfile.Fall:
                Core(entry.Id, at, contact, .48f, .11f, new Color(1, .86f, .58f), party);
                Fan(entry.Id, at, contact, away, side, 9, 4.2f * motion, .30f, new Color(1, .72f, .36f), party, seed, spread: 1.3f);
                // The body lands roughly 0.38 s later: a flat dust ring and low puffs mark the fall.
                Shockwave(entry.Id, at + 380_000, targetFeet + Vector3.Up * .04f, 1.7f, .50f, new Color(.80f, .70f, .55f, .55f), party);
                Dust(entry.Id, at + 380_000, targetFeet, 6, 1.3f * motion, .70f, party, seed ^ 0x5bd1e995u);
                // Lethal: the body is thrown and stays where it lands (permanence).
                _kicks.Add(new Kick(at, hold, 300_000, target, away, (ranged ? .30f : .55f) * give, jolt * 1.15f,
                    .30f * lean * motion, .12f * squash, stay: true));
                _flashes.Add(new Flash(at, 110_000, target, new Color(1, .90f, .74f), white: true));
                break;
            case ImpactProfile.Heal:
                // Motes spiral upward and a ring climbs from the feet: rising, never radial.
                Rise(entry.Id, at, targetFeet, 8, targetHeight, new Color(.66f, .90f, .62f), party, seed);
                Climb(entry.Id, at, targetFeet, targetHeight * .55f, .72f, new Color(.62f, .86f, .58f, .85f), party);
                _flashes.Add(new Flash(at, 120_000, target, new Color(.62f, .88f, .60f) * .7f));
                break;
            case ImpactProfile.Shield:
                Halo(entry.Id, at, contact, .45f, 1.35f, .55f, new Color(.95f, .76f, .34f, .95f), party);
                Halo(entry.Id, at + 90_000, contact, .35f, 1.05f, .50f, new Color(1, .86f, .52f, .7f), party);
                Orbit(entry.Id, at, contact, 4, new Color(1, .84f, .46f), party);
                break;
            case ImpactProfile.Ricochet:
                Fan(entry.Id, at, contact, -away, side, 3, 2.6f * motion, .16f, new Color(.95f, .62f, .30f), party, seed, spread: 2.2f);
                break;
        }
    }

    /// <summary>Foreman wind-up: a contracting ground ring, motes drawn into the hammer and a target mark.</summary>
    internal void Telegraph(long nowUs, long startedUs, long impactUs, Vector3 foremanFeet, Vector3 hammer, Vector3? targetFeet)
    {
        float p = Math.Clamp((nowUs - startedUs) / (float)Math.Max(1, impactUs - startedUs), 0, 1);
        float pulse = .55f + .45f * Mathf.Sin((nowUs / 1e6f) * Mathf.Tau * (2.5f + 6f * p));
        float eased = p * p;
        float radius = Mathf.Lerp(2.3f, .85f, eased);
        var ember = new Color(1, .55f + .25f * p, .22f, .35f + .55f * eased * pulse);
        _rings.Transient(new Transform3D(new Basis(Vector3.Right, 0).Scaled(new Vector3(radius, .5f, radius)),
            foremanFeet + Vector3.Up * .06f), ember);
        for (int i = 0; i < 6; i++)
        {
            float phase = (i / 6f + p * 1.7f) % 1f;
            float a = i * 1.0472f + p * 2.4f;
            var from = foremanFeet + new Vector3(Mathf.Cos(a) * 1.4f, .2f, Mathf.Sin(a) * 1.4f);
            var at = from.Lerp(hammer, phase * phase);
            float size = .07f + .05f * phase;
            _sparks.Transient(new Transform3D(Basis.Identity.Scaled(Vector3.One * size), at),
                new Color(1, .70f, .32f, .25f + .75f * phase * Math.Min(1, p * 3)));
        }
        if (targetFeet is { } mark)
        {
            float r = Mathf.Lerp(1.15f, .7f, eased);
            _rings.Transient(new Transform3D(Basis.Identity.Scaled(new Vector3(r, .4f, r)), mark + Vector3.Up * .05f),
                new Color(1, .42f, .20f, (.20f + .6f * eased) * pulse));
        }
    }

    /// <param name="visibleUs">Real presentation time of this frame (the sync record); defaults to nowUs.</param>
    internal void Update(long nowUs, Basis camera, long? visibleUs = null)
    {
        long shown = visibleUs ?? nowUs;
        _slowMotion.RemoveAll(at => nowUs - at > SlowFreezeUs + SlowUs + SlowCatchUpUs + 1_000_000);
        var right = new Vector3(camera.X.X, 0, camera.X.Z);
        if (right.LengthSquared() > 1e-6f) _screenRight = right.Normalized();
        _stops.RemoveAll(s => nowUs - s.At >= s.Duration + CatchUpUs);
        _kicks.RemoveAll(k => !k.Stay && nowUs - k.At >= k.Hold + k.Life);
        _flashes.RemoveAll(f => nowUs - f.At >= f.Life);
        _trauma.RemoveAll(t => nowUs - t.At >= 2_000_000);
        _sparks.Update(nowUs, camera, _sync, shown);
        _puffs.Update(nowUs, camera, _sync, shown);
        _rings.Update(nowUs, camera, _sync, shown);
        if (_sync.Count > 256)
        {
            var stale = new List<int>();
            foreach (var pair in _sync) if (nowUs - pair.Value.At > 2_000_000) stale.Add(pair.Key);
            foreach (var id in stale) { _sync.Remove(id); _registered.Remove(id); _spawned.Remove(id); _stopFor.Remove(id); }
        }
    }

    /// <summary>Body offset of a slot: tremor during its hit-stop, then knockback along the blow.</summary>
    internal Vector3 Recoil(int slot, long nowUs)
    {
        var offset = Vector3.Zero;
        foreach (var kick in _kicks)
        {
            if (kick.Slot != slot) continue;
            long dt = nowUs - kick.At;
            if (dt < 0) continue;
            if (dt < kick.Hold)
            {
                // Sakurai: the victim trembles horizontally, alternating each frame, decaying to rest.
                float sign = (dt / JoltStepUs) % 2 == 0 ? 1 : -1;
                offset += _screenRight * kick.Jolt * (1 - dt / (float)kick.Hold) * sign;
                continue;
            }
            float p = (dt - kick.Hold) / 1e6f, life = kick.Life / 1e6f;
            if (!kick.Stay && p >= life) continue;
            // Fast push out (~30 ms time constant), then an ease back to the post unless it stays.
            float curve = 1 - Mathf.Exp(-p / .03f);
            if (!kick.Stay) curve *= 1 - Mathf.SmoothStep(.07f, life, p);
            offset += kick.Direction * kick.Amplitude * curve;
        }
        return offset;
    }

    /// <summary>
    /// Full body reaction of a slot: offset (tremor + knockback), lean away from the blow and a
    /// constant-volume squash. Held at full strength through the hit-stop, released afterwards.
    /// </summary>
    internal (Vector3 Offset, Basis Lean, Vector3 Scale) Body(int slot, long nowUs)
    {
        float lean = 0, squash = 0;
        var axis = Vector3.Zero;
        foreach (var kick in _kicks)
        {
            if (kick.Slot != slot) continue;
            long dt = nowUs - kick.At;
            if (dt < 0) continue;
            float p = Math.Max(0, dt - kick.Hold) / 1e6f;
            // Lean snaps in on the impact frame (no crossfade in) and eases back in ~0.2 s.
            if (kick.Lean > 0 && p < .3f)
            {
                float l = kick.Lean * Mathf.Exp(-p / .07f);
                if (l > lean) { lean = l; axis = Vector3.Up.Cross(kick.Direction); }
            }
            // Squash holds, then rebounds through a small stretch before settling.
            if (kick.Squash > 0 && p < .3f)
            {
                float s = kick.Squash * Mathf.Exp(-p / .045f) * Mathf.Cos(p * Mathf.Tau / .15f);
                if (Math.Abs(s) > Math.Abs(squash)) squash = s;
            }
        }
        if (DeathPose(slot, nowUs) is { } death) return (Recoil(slot, nowUs) + death.Offset, death.Basis, Vector3.One);
        var basis = lean > 0 && axis.LengthSquared() > 1e-6f ? new Basis(axis.Normalized(), lean) : Basis.Identity;
        float y = 1 - squash, xz = 1 / Mathf.Sqrt(y);
        return (Recoil(slot, nowUs), basis, new Vector3(xz, y, xz));
    }

    /// <summary>Registers how a killed enemy leaves, plus the dust of its landing and of its vanish.</summary>
    private void Die(ExpeditionEvent entry, long at, long hold, int slot, Vector3 away, Vector3 feet, float height,
        string kind, float motion, uint seed)
    {
        var style = entry.Spatial?.Action?.Profile switch
        {
            ExpeditionActionProfile.Guard => DeathStyle.Launch,
            ExpeditionActionProfile.Alchemist => DeathStyle.Dissolve,
            _ => DeathStyle.Topple
        };
        var (center, up, along, side) = Shape(kind, height);
        var lateral = Vector3.Up.Cross(away).Normalized();
        // A shot rat rolls onto its side; everything else turns backwards, away from the blow.
        bool roll = style == DeathStyle.Topple && kind == "rat";
        float extent = roll ? side : along, peak = 0, reach = 0, spin = 0;
        if (style == DeathStyle.Launch)
        {
            // Peak near one body height (the armoured Foreman barely leaves the floor).
            peak = (kind switch { "rat" => .9f * height, "foreman" => .32f * height, _ => Math.Min(.5f * height, 1.1f) }) * motion;
            reach = (kind switch { "rat" => .95f, "foreman" => .5f, _ => .8f }) * motion;
            spin = kind switch { "rat" or "sentry" => Mathf.Pi, "drone" => Mathf.Tau, _ => 1.5f * Mathf.Pi };
        }
        else if (style == DeathStyle.Topple)
        {
            reach = (.1f + Math.Max(0, center - extent) * .6f) * motion;
            spin = Mathf.Pi / 2;
        }
        _deaths.RemoveAll(d => d.Slot == slot);
        _deaths.Add(new Death(at, hold, slot, style, away, roll ? away : lateral, center, up, extent, peak, reach, spin));

        long start = at + hold;
        var rest = feet + away * reach * (style == DeathStyle.Launch ? 1.12f : 1f);
        var dust = new Color(.80f, .70f, .55f, .55f);
        var jade = new Color(.55f, .95f, .50f);
        switch (style)
        {
            case DeathStyle.Launch:
                long land = start + 2 * LaunchPeakUs;
                Shockwave(entry.Id, land, rest + Vector3.Up * .04f, 1.6f, .45f, dust, false);
                Dust(entry.Id, land, rest, 7, 1.7f * motion, .62f, false, seed ^ 0x5bd1e995u);
                Dust(entry.Id, land + LaunchBounceUs, rest, 4, .9f * motion, .45f, false, seed ^ 0x27d4eb2fu);
                break;
            case DeathStyle.Topple:
                Shockwave(entry.Id, start + ToppleUs, rest + Vector3.Up * .04f, 1.3f, .40f, dust, false);
                Dust(entry.Id, start + ToppleUs, rest, 5, 1.2f * motion, .55f, false, seed ^ 0x5bd1e995u);
                break;
            default:
                Rise(entry.Id, start, feet, 9, height * .8f, jade, false, seed);
                Climb(entry.Id, start, feet, height * .45f, .65f, new Color(.50f, .92f, .46f, .8f), false);
                break;
        }
        // Vanish: a last puff where the body lies (jade motes for the dissolved puddle).
        if (style == DeathStyle.Dissolve) Rise(entry.Id, at + VanishAtUs, feet, 5, .6f, jade, false, seed ^ 0x9e3779b9u);
        else Dust(entry.Id, at + VanishAtUs, rest, 5, .9f * motion, .45f, false, seed ^ 0x9e3779b9u);
    }

    /// <summary>Centre height above the feet and half extents (up, along the turn, sideways) per enemy kind.</summary>
    private static (float Center, float Up, float Along, float Side) Shape(string kind, float height) => kind switch
    {
        "rat" => (.44f, .44f, .62f, .30f),
        "foreman" => (1.44f, 1.44f, .62f, .70f),
        "drone" => (1.77f, .45f, .40f, .45f),
        "sentry" => (.80f, .80f, .55f, .55f),
        _ => (height * .5f, height * .5f, .32f, .30f)
    };

    /// <summary>Death motion of a slot after its killing stop, or null while alive or still in the stop.</summary>
    private (Vector3 Offset, Basis Basis)? DeathPose(int slot, long nowUs)
    {
        int index = _deaths.FindLastIndex(d => d.Slot == slot);
        if (index < 0) return null;
        var d = _deaths[index];
        if (nowUs < d.At + d.Hold) return null;
        float p = (nowUs - d.At - d.Hold) / 1e6f;
        float v = Math.Clamp((nowUs - d.At - VanishAtUs) / (float)VanishUs, 0, 1), keep = Math.Max(.001f, 1 - v * v);
        if (d.Style == DeathStyle.Dissolve)
        {
            // Melts into a green puddle about the feet, then the puddle shrinks away.
            float melt = EaseOut(Math.Min(1, p / (DissolveUs / 1e6f)));
            float sy = (1 - .82f * melt) * keep, sxz = (1 + .35f * melt) * keep;
            return (Vector3.Zero, Basis.FromScale(new Vector3(sxz, Math.Max(.001f, sy), sxz)));
        }
        float angle, x, y = 0, squash = 0, center;
        if (d.Style == DeathStyle.Launch)
        {
            // Ballistic arc (peak at LaunchPeakUs) with a steady spin, one small hop, then rest.
            float tp = LaunchPeakUs / 1e6f, t1 = 2 * tp, tb = LaunchBounceUs / 1e6f;
            if (p < t1)
            {
                float s = p / t1, u = (p - tp) / tp;
                y = d.Peak * (1 - u * u);
                x = d.Reach * s;
                angle = d.Spin * s;
                center = Mathf.Lerp(d.Center, d.Rest(d.Spin), Smooth(s));
            }
            else
            {
                float q = p - t1, half = tb / 2, u = (q - half) / half;
                if (q < tb) y = d.Peak * .16f * (1 - u * u);
                x = d.Reach * (1 + .12f * Math.Min(1, q / tb));
                angle = d.Spin;
                center = d.Rest(d.Spin);
                squash = .26f * Mathf.Exp(-q / .045f) + (q >= tb ? .10f * Mathf.Exp(-(q - tb) / .04f) : 0);
            }
        }
        else
        {
            // Falls with gravity (quadratic), rebounds a few degrees on contact.
            float tt = ToppleUs / 1e6f, k = Math.Min(1, p / tt);
            angle = d.Spin * k * k;
            if (p >= tt)
            {
                float q = p - tt;
                angle -= .16f * Mathf.Sin(Math.Min(1, q / .18f) * Mathf.Pi) * Mathf.Exp(-q / .12f);
                squash = .12f * Mathf.Exp(-q / .04f);
            }
            x = d.Reach * Smooth(k);
            center = Mathf.Lerp(d.Center, d.Rest(d.Spin), k * k);
        }
        float sy2 = 1 - squash, sxz2 = 1 / Mathf.Sqrt(sy2);
        var basis = Basis.FromScale(new Vector3(sxz2, sy2, sxz2) * keep) * new Basis(d.Axis, angle);
        // The squash and the vanish shrink about the centre, so the centre drops with them to stay on the floor.
        var target = d.Direction * x + Vector3.Up * (center * sy2 * keep + y);
        return (target - basis * (Vector3.Up * d.Center), basis);
    }

    /// <summary>Authoritative health wins: a living slot never keeps a death motion.</summary>
    internal void ClearDeath(int slot) => _deaths.RemoveAll(d => d.Slot == slot);

    /// <summary>The killed body has finished vanishing.</summary>
    internal bool Vanished(int slot, long nowUs)
    {
        int index = _deaths.FindLastIndex(d => d.Slot == slot);
        return index >= 0 && nowUs >= _deaths[index].At + VanishAtUs + VanishUs;
    }

    internal DeathStyle? DeathStyleOf(int slot)
    {
        int index = _deaths.FindLastIndex(d => d.Slot == slot);
        return index < 0 ? null : _deaths[index].Style;
    }

    /// <summary>
    /// Space a dying body sweeps, so framing never crops it: the apex of a throw and the far end of
    /// the body where it comes to rest (its centre plus its longest half extent along the blow).
    /// </summary>
    internal (Vector3 Landing, Vector3 Apex) FramingReach(int slot, long nowUs)
    {
        int index = _deaths.FindLastIndex(d => d.Slot == slot);
        if (index < 0 || Vanished(slot, nowUs)) return default;
        var d = _deaths[index];
        float rest = d.Reach * (d.Style == DeathStyle.Launch ? 1.12f : 1f) + Math.Max(d.Up, d.Along);
        return (d.Direction * rest, d.Direction * d.Reach * .5f + Vector3.Up * (d.Peak + d.Up));
    }

    /// <summary>
    /// A dead enemy without a confirmed killing blow in view (restored or summarized history)
    /// is treated as long gone, rather than standing up again.
    /// </summary>
    internal void EnsureDeath(int slot, long nowUs)
    {
        if (_deaths.Exists(d => d.Slot == slot)) return;
        _deaths.Add(new Death(nowUs - VanishAtUs - VanishUs, 0, slot, DeathStyle.Topple, Vector3.Right, Vector3.Back,
            .5f, .5f, .3f, 0, 0, Mathf.Pi / 2));
    }

    /// <summary>Slow motion from a kill; several kills overlap by their largest lag.</summary>
    internal void RegisterSlowMotion(long atUs)
    {
        if (!_slowMotion.Contains(atUs)) _slowMotion.Add(atUs);
    }

    internal int SlowMotionCount => _slowMotion.Count;

    /// <summary>
    /// Stage presentation clock under slow motion: monotonic, never ahead of the input, and equal
    /// to it again <see cref="SlowFreezeUs"/> + <see cref="SlowUs"/> + <see cref="SlowCatchUpUs"/> after the kill.
    /// </summary>
    internal long Warp(long us)
    {
        long lag = 0;
        foreach (var at in _slowMotion) lag = Math.Max(lag, SlowLag(us - at));
        return us - lag;
    }

    internal static long SlowLag(long dt)
    {
        if (dt <= 0) return 0;
        if (dt < SlowFreezeUs) return dt;
        long slow = dt - SlowFreezeUs;
        if (slow < SlowUs) return SlowFreezeUs + (long)Math.Round(slow * (1 - SlowRate));
        long catchUp = slow - SlowUs;
        if (catchUp >= SlowCatchUpUs) return 0;
        // Cubic Hermite: starts at the slow-motion lag with its slope, ends at zero with zero slope.
        double s = catchUp / (double)SlowCatchUpUs, lag = SlowFreezeUs + SlowUs * (1 - SlowRate);
        double h00 = 2 * s * s * s - 3 * s * s + 1, h10 = s * s * s - 2 * s * s + s;
        return (long)Math.Round(h00 * lag + h10 * SlowCatchUpUs * (1 - SlowRate));
    }

    private static float Smooth(float v) { v = Math.Clamp(v, 0, 1); return v * v * (3 - 2 * v); }
    private static float EaseOut(float p) => 1 - (1 - p) * (1 - p) * (1 - p);

    /// <summary>Shake radius in screen pixels: trauma squared, capped (4 px on the compact bar).</summary>
    internal float ShakePixels(long nowUs, bool compact)
    {
        if (!ImpactFeelOptions.Shake(compact)) return 0;
        float trauma = Trauma(nowUs);
        return Math.Min(compact ? CompactShakePx : WindowShakePx, (compact ? 12f : 20f) * trauma * trauma);
    }

    /// <summary>
    /// Camera offset (translation only, never rotation) on smooth value noise. The stage applies it
    /// after the HUD is placed, so plates and numbers stay out of the tremor.
    /// </summary>
    internal Vector3 Shake(long nowUs, Basis camera, bool compact, float worldPerPixel = 1)
    {
        float px = ShakePixels(nowUs, compact);
        if (px <= 0) return Vector3.Zero;
        float t = nowUs / 1e6f * ShakeHz;
        var n = new Vector2(Noise(t, 0x68bc21ebu), Noise(t, 0x02e5be93u));
        if (n.LengthSquared() > 1) n = n.Normalized();
        return (camera.X * n.X + camera.Y * n.Y) * px * worldPerPixel;
    }

    private static float Noise(float t, uint seed)
    {
        int i = (int)Math.Floor(t);
        float f = t - i, a = Hash(seed, i) * 2 - 1, b = Hash(seed, i + 1) * 2 - 1;
        return a + (b - a) * f * f * (3 - 2 * f);
    }

    /// <summary>
    /// Additive tint of a slot at a time. Damaging blows on enemies go pure white for two frames,
    /// then fade; allies keep a softer warm tint because their hurt clips already read.
    /// </summary>
    internal Color? FlashTint(int slot, long nowUs)
    {
        Color? tint = null;
        foreach (var flash in _flashes)
        {
            if (flash.Slot != slot) continue;
            long dt = nowUs - flash.At;
            if (dt < 0 || dt >= flash.Life) continue;
            bool white = flash.White && slot >= 3;
            float peak = ImpactFeelOptions.ReduceFlashes ? .22f : white ? 1f : flash.Peak;
            float strength = white
                ? dt < FlashPeakUs ? peak : peak * .8f * (1 - (dt - FlashPeakUs) / (float)(flash.Life - FlashPeakUs))
                : peak * (1 - dt / (float)flash.Life);
            var color = white && !ImpactFeelOptions.ReduceFlashes ? Colors.White : flash.Color;
            tint = new Color(color.R, color.G, color.B, strength);
        }
        int dying = _deaths.FindLastIndex(d => d.Slot == slot);
        if (dying >= 0 && _deaths[dying] is { Style: DeathStyle.Dissolve } melt && nowUs >= melt.At + melt.Hold &&
            nowUs < melt.At + VanishAtUs + VanishUs)
        {
            // The potion's victim glows jade while it dissolves (dim under reduced flashes).
            float ramp = Math.Min(1, (nowUs - melt.At - melt.Hold) / (float)DissolveUs);
            float green = ImpactFeelOptions.ReduceFlashes ? .2f : .3f + .5f * ramp;
            if (tint is not { } current || current.A < green) tint = new Color(.45f, .95f, .40f, green);
        }
        return tint;
    }

    /// <summary>Per-instance additive overlay on the visible meshes of a slot (never a shared material).</summary>
    internal void ApplyFlash(int slot, ExpeditionActor actor, long nowUs)
    {
        Color? tint = FlashTint(slot, nowUs);
        ulong key = actor.GetInstanceId();
        if (!_overlays.TryGetValue(key, out var overlay))
        {
            if (tint == null) return;
            // Enemy bodies live under their Visual pivot; the ground contact patch must not flash.
            Node root = slot >= 3 ? actor.GetNodeOrNull<Node3D>("Visual") ?? actor : actor;
            var meshes = root.FindChildren("*", "MeshInstance3D", true, false);
            var list = new MeshInstance3D[meshes.Count];
            for (int i = 0; i < meshes.Count; i++) list[i] = (MeshInstance3D)meshes[i];
            overlay = (list, new StandardMaterial3D
            {
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
                BlendMode = BaseMaterial3D.BlendModeEnum.Add
            }, false);
        }
        if (tint is { } color) overlay.Overlay.AlbedoColor = color;
        _overlays[key] = SetOverlay(overlay, tint == null ? null : overlay.Overlay);
    }

    private static (MeshInstance3D[] Meshes, StandardMaterial3D Overlay, bool On) SetOverlay(
        (MeshInstance3D[] Meshes, StandardMaterial3D Overlay, bool On) overlay, Material? material)
    {
        bool on = material != null;
        if (overlay.On == on) return overlay;
        foreach (var mesh in overlay.Meshes)
            if (GodotObject.IsInstanceValid(mesh)) mesh.MaterialOverlay = material;
        return (overlay.Meshes, overlay.Overlay, on);
    }

    private static float Hash(uint seed, int i)
    {
        uint h = seed ^ (uint)(i * 374761393);
        h = (h ^ (h >> 13)) * 1274126177u;
        return ((h ^ (h >> 16)) & 0xFFFF) / 65535f;
    }

    private void Core(int id, long at, Vector3 contact, float size, float life, Color color, bool party) =>
        _puffs.Add(new ImpactPool.Element(id, at, life, contact, Vector3.Zero, Vector3.One * size, color,
            ImpactPool.Motion.Core, party, 0));

    private void Fan(int id, long at, Vector3 contact, Vector3 away, Vector3 side, int count, float speed, float life,
        Color color, bool party, uint seed, float spread)
    {
        for (int i = 0; i < count; i++)
        {
            float a = (Hash(seed, i) - .5f) * spread * 2;
            float up = .35f + Hash(seed, i + 17) * .9f;
            var direction = (away * Mathf.Cos(a) + side * Mathf.Sin(a) + Vector3.Up * up).Normalized();
            float v = speed * (.65f + .5f * Hash(seed, i + 31));
            _sparks.Add(new ImpactPool.Element(id, at, life * (.8f + .4f * Hash(seed, i + 47)), contact,
                direction * v, new Vector3(.035f, .16f, .035f), color, ImpactPool.Motion.Streak, party, i));
        }
    }

    private void Dust(int id, long at, Vector3 feet, int count, float speed, float life, bool party, uint seed)
    {
        for (int i = 0; i < count; i++)
        {
            float a = i * Mathf.Tau / count + Hash(seed, i) * .6f;
            var direction = new Vector3(Mathf.Cos(a), 0, Mathf.Sin(a));
            _puffs.Add(new ImpactPool.Element(id, at, life, feet + direction * .25f + Vector3.Up * .12f,
                direction * speed * (.7f + .5f * Hash(seed, i + 9)), Vector3.One * (.22f + .12f * Hash(seed, i + 3)),
                new Color(.62f, .55f, .45f, .62f), ImpactPool.Motion.Dust, party, i));
        }
    }

    private void Shockwave(int id, long at, Vector3 center, float radius, float life, Color color, bool party) =>
        _rings.Add(new ImpactPool.Element(id, at, life, center, Vector3.Zero, new Vector3(radius, .7f, radius), color,
            ImpactPool.Motion.Shock, party, 0));

    private void Halo(int id, long at, Vector3 center, float from, float to, float life, Color color, bool party) =>
        _rings.Add(new ImpactPool.Element(id, at, life, center, new Vector3(from, to, 0), Vector3.One, color,
            ImpactPool.Motion.Halo, party, 0));

    private void Climb(int id, long at, Vector3 feet, float height, float life, Color color, bool party) =>
        _rings.Add(new ImpactPool.Element(id, at, life, feet + Vector3.Up * .08f, new Vector3(0, height, 0),
            new Vector3(.9f, .6f, .9f), color, ImpactPool.Motion.Climb, party, 0));

    private void Rise(int id, long at, Vector3 feet, int count, float height, Color color, bool party, uint seed)
    {
        for (int i = 0; i < count; i++)
            _sparks.Add(new ImpactPool.Element(id, at + (long)(i * 45_000), .75f, feet,
                new Vector3(.35f + .25f * Hash(seed, i), height * (.7f + .4f * Hash(seed, i + 5)), i * 2.39996f),
                Vector3.One * .07f, color, ImpactPool.Motion.Rise, party, i));
    }

    private void Orbit(int id, long at, Vector3 center, int count, Color color, bool party)
    {
        for (int i = 0; i < count; i++)
            _sparks.Add(new ImpactPool.Element(id, at, .55f, center, new Vector3(.75f, 0, i * Mathf.Tau / count),
                Vector3.One * .06f, color, ImpactPool.Motion.Orbit, party, i));
    }
}

/// <summary>
/// Fixed-capacity MultiMesh: one draw call per pool, no node churn per impact. Elements are
/// analytic in their age; the oldest element yields when the budget is full.
/// </summary>
internal sealed class ImpactPool
{
    internal enum Motion : byte { Streak, Core, Dust, Shock, Halo, Climb, Rise, Orbit }

    internal readonly struct Element
    {
        internal readonly int Id, Index;
        internal readonly long At;
        internal readonly float Life;
        internal readonly Vector3 From, Velocity, Size;
        internal readonly Color Color;
        internal readonly Motion Motion;
        internal readonly bool Party;
        internal Element(int id, long at, float life, Vector3 from, Vector3 velocity, Vector3 size, Color color,
            Motion motion, bool party, int index)
        {
            Id = id; At = at; Life = life; From = from; Velocity = velocity; Size = size; Color = color;
            Motion = motion; Party = party; Index = index;
        }
    }

    private readonly MultiMesh _mesh;
    private readonly List<Element> _live = new();
    private readonly List<(Transform3D Transform, Color Color)> _transient = new();
    private readonly int _capacity;
    internal int Live => _live.Count;
    internal int Drawn { get; private set; }
    internal int PartyLive { get { int n = 0; foreach (var e in _live) if (e.Party) n++; return n; } }

    internal ImpactPool(Node3D parent, string name, Mesh mesh, int capacity, bool additive)
    {
        _capacity = capacity;
        _mesh = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D, UseColors = true,
            Mesh = mesh, InstanceCount = capacity + 16, VisibleInstanceCount = 0
        };
        parent.AddChild(new MultiMeshInstance3D
        {
            Name = name, Multimesh = _mesh, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            MaterialOverride = new StandardMaterial3D
            {
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, VertexColorUseAsAlbedo = true,
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha, CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                BlendMode = additive ? BaseMaterial3D.BlendModeEnum.Add : BaseMaterial3D.BlendModeEnum.Mix
            },
            // The pool spans the whole map; its AABB must never cull live sparks.
            CustomAabb = new Aabb(new Vector3(-200, -50, -200), new Vector3(400, 100, 400))
        });
    }

    internal bool Contains(int id) { foreach (var e in _live) if (e.Id == id) return true; return false; }

    internal void Add(in Element element)
    {
        if (_live.Count >= _capacity) _live.RemoveAt(0);
        _live.Add(element);
    }

    internal void Transient(Transform3D transform, Color color)
    {
        if (_transient.Count < 16) _transient.Add((transform, color));
    }

    internal void Clear(bool keepParty)
    {
        if (keepParty) _live.RemoveAll(e => !e.Party);
        else _live.Clear();
        _transient.Clear();
        _mesh.VisibleInstanceCount = 0;
        Drawn = 0;
    }

    internal void Update(long nowUs, Basis camera, Dictionary<int, (long At, long FirstVisible)> sync, long shownUs)
    {
        int drawn = 0;
        for (int i = _live.Count - 1; i >= 0; i--)
        {
            var e = _live[i];
            float age = (nowUs - e.At) / 1e6f;
            if (age >= e.Life) { _live.RemoveAt(i); continue; }
        }
        foreach (var e in _live)
        {
            float age = (nowUs - e.At) / 1e6f;
            if (age < 0) continue;
            float p = age / e.Life;
            var (transform, color) = Sample(e, age, p, camera);
            _mesh.SetInstanceTransform(drawn, transform);
            _mesh.SetInstanceColor(drawn, color);
            drawn++;
            if (sync.TryGetValue(e.Id, out var s) && s.FirstVisible < 0) sync[e.Id] = (s.At, shownUs);
        }
        foreach (var (transform, color) in _transient)
        {
            _mesh.SetInstanceTransform(drawn, transform);
            _mesh.SetInstanceColor(drawn, color);
            drawn++;
        }
        _transient.Clear();
        _mesh.VisibleInstanceCount = drawn;
        Drawn = drawn;
    }

    private static float EaseOut(float p) => 1 - (1 - p) * (1 - p) * (1 - p);
    private static float Fade(float p, float from) => 1 - Mathf.SmoothStep(from, 1, p);

    private static (Transform3D, Color) Sample(in Element e, float age, float p, Basis camera)
    {
        var color = e.Color;
        switch (e.Motion)
        {
            case Motion.Streak:
            {
                const float drag = 5.5f, gravity = 9.0f;
                float travel = (1 - Mathf.Exp(-drag * age)) / drag;
                var at = e.From + e.Velocity * travel + Vector3.Down * (.5f * gravity * age * age);
                var velocity = e.Velocity * Mathf.Exp(-drag * age) + Vector3.Down * gravity * age;
                float speed = velocity.Length();
                var direction = speed > 1e-4f ? velocity / speed : Vector3.Up;
                float length = e.Size.Y * Mathf.Clamp(.35f + speed * .09f, .35f, 1.6f);
                float width = e.Size.X * (1 - p * .6f);
                color.A *= Fade(p, .35f);
                return (new Transform3D(Align(direction).Scaled(new Vector3(width, length, width)), at), color);
            }
            case Motion.Core:
            {
                // Hot core: instant full size on the impact frame, then expands and fades.
                float s = e.Size.X * (.75f + .6f * EaseOut(p));
                color.A = (1 - p) * (1 - p);
                return (new Transform3D(Basis.Identity.Scaled(Vector3.One * s), e.From), color);
            }
            case Motion.Dust:
            {
                const float drag = 4.0f;
                float travel = (1 - Mathf.Exp(-drag * age)) / drag;
                var at = e.From + e.Velocity * travel + Vector3.Up * (.25f * EaseOut(p));
                float s = e.Size.X * (.6f + 1.4f * EaseOut(p));
                color.A *= Fade(p, .25f);
                return (new Transform3D(Basis.Identity.Scaled(new Vector3(s, s * .55f, s)), at), color);
            }
            case Motion.Shock:
            {
                float r = e.Size.X * (.18f + .82f * EaseOut(p));
                color.A *= Fade(p, .2f);
                return (new Transform3D(Basis.Identity.Scaled(new Vector3(r, e.Size.Y * (1 - p * .7f), r)), e.From), color);
            }
            case Motion.Halo:
            {
                // Faces the camera: a rim that snaps open and holds briefly.
                float r = Mathf.Lerp(e.Velocity.X, e.Velocity.Y, EaseOut(Math.Min(1, p * 1.8f)));
                color.A *= Fade(p, .45f);
                var basis = new Basis(camera.X, camera.Z, -camera.Y).Scaled(new Vector3(r, .6f, r));
                return (new Transform3D(basis, e.From), color);
            }
            case Motion.Climb:
            {
                float r = e.Size.X * (1 - .45f * p);
                color.A *= Mathf.Sin(Mathf.Pi * p);
                return (new Transform3D(Basis.Identity.Scaled(new Vector3(r, e.Size.Y, r)),
                    e.From + Vector3.Up * (e.Velocity.Y * EaseOut(p))), color);
            }
            case Motion.Rise:
            {
                float angle = e.Velocity.Z + age * 5.5f;
                float radius = e.Velocity.X * (1 - p * .7f);
                var at = e.From + new Vector3(Mathf.Cos(angle) * radius, e.Velocity.Y * EaseOut(p), Mathf.Sin(angle) * radius);
                color.A *= Mathf.Sin(Mathf.Pi * p);
                return (new Transform3D(new Basis(Vector3.Up, angle).Scaled(e.Size * (1 - p * .4f)), at), color);
            }
            default: // Orbit
            {
                float angle = e.Velocity.Z + age * 7f;
                float radius = e.Velocity.X * EaseOut(Math.Min(1, p * 2.5f));
                var at = e.From + camera.X * Mathf.Cos(angle) * radius + camera.Y * Mathf.Sin(angle) * radius;
                color.A *= Fade(p, .5f);
                return (new Transform3D(Basis.Identity.Scaled(e.Size), at), color);
            }
        }
    }

    private static Basis Align(Vector3 direction)
    {
        float dot = Vector3.Up.Dot(direction);
        if (dot > .9999f) return Basis.Identity;
        if (dot < -.9999f) return new Basis(Vector3.Right, Mathf.Pi);
        return new Basis(new Quaternion(Vector3.Up, direction));
    }
}
