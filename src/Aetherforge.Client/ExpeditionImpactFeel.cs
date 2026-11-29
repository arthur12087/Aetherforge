using System;
using System.Collections.Generic;
using Aetherforge.Domain;
using Godot;

/// <summary>Impact families. Each one differs by shape and motion, not only by colour.</summary>
internal enum ImpactProfile { Common, Heavy, Block, Heal, Shield, Fall, Ricochet }

/// <summary>Accessibility and comfort switches for combat feedback.</summary>
internal static class ImpactFeelOptions
{
    /// <summary>Flashes become dim tints and numbers skip their white pop.</summary>
    internal static bool ReduceFlashes;
    /// <summary>Recoil shrinks, particles slow down, numbers neither pop nor rise and the camera never shakes.</summary>
    internal static bool ReduceMotion;
    /// <summary>Null keeps the default: shake only outside the compact bar.</summary>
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

    internal static bool Shake(bool compact) => !ReduceMotion && (ScreenShake ?? !compact);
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

    private readonly struct Stop
    {
        internal readonly long At, Duration;
        internal readonly int A, B;
        internal Stop(long at, long duration, int a, int b) { At = at; Duration = duration; A = a; B = b; }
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

    private readonly ImpactPool _sparks, _puffs, _rings;
    private readonly List<Stop> _stops = new();
    private readonly List<Kick> _kicks = new();
    private readonly List<Flash> _flashes = new();
    private readonly List<(long At, float Amplitude)> _shakes = new();
    private readonly Dictionary<int, (long At, long FirstVisible)> _sync = new();
    private readonly Dictionary<ulong, (MeshInstance3D[] Meshes, StandardMaterial3D Overlay, bool On)> _overlays = new();
    private readonly HashSet<int> _registered = new();
    private readonly HashSet<int> _spawned = new();
    private readonly Dictionary<int, long> _stopFor = new();
    private readonly List<long> _recentStops = new();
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
        _stops.Clear(); _kicks.Clear(); _flashes.Clear(); _shakes.Clear();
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
        _shakes.Clear();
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
        foreach (var entry in feedback)
        {
            if (entry.Kind != "ActionResolved" || entry.Spatial is not { EffectiveAmount: > 0, Action: { } action } data ||
                action.Profile == ExpeditionActionProfile.Infusion || !_registered.Add(entry.Id)) continue;
            long duration = StopUs(data);
            _recentStops.RemoveAll(at => at <= data.AtUs - DenseWindowUs);
            if (_recentStops.Count >= 2 && action.Profile != ExpeditionActionProfile.ForemanHeavy)
                duration = (long)Math.Round(duration * DenseStopFactor);
            _recentStops.Add(data.AtUs);
            int attacker = action.ReleasedAtUs.HasValue ? -1 : action.Source;
            _stops.Add(new Stop(data.AtUs, duration, attacker, entry.Target));
            _stopFor[entry.Id] = duration;
        }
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
    internal void Spawn(ExpeditionEvent entry, ImpactProfile profile, Vector3 contact, Vector3 source, Vector3 targetFeet,
        int target, float targetHeight, float mass = 1f)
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
                _shakes.Add((at, .085f));
                break;
            case ImpactProfile.Block:
                // Deflection: short ochre sparks fan sideways and back toward the attacker.
                var deflect = (-away + Vector3.Up * .2f).Normalized();
                Fan(entry.Id, at, contact, deflect, side, 5, 3.0f * motion, .18f, new Color(1, .82f, .36f), party, seed, spread: 1.9f);
                Halo(entry.Id, at, contact, .55f, .95f, .22f, new Color(.95f, .76f, .34f, .9f), party);
                _kicks.Add(new Kick(at, hold, 160_000, target, away, .06f * give, jolt * .6f, .10f * lean * motion, .05f * squash));
                _flashes.Add(new Flash(at, 55_000, target, new Color(.98f, .82f, .46f)));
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

    internal void Update(long nowUs, Basis camera)
    {
        var right = new Vector3(camera.X.X, 0, camera.X.Z);
        if (right.LengthSquared() > 1e-6f) _screenRight = right.Normalized();
        _stops.RemoveAll(s => nowUs - s.At >= s.Duration + CatchUpUs);
        _kicks.RemoveAll(k => !k.Stay && nowUs - k.At >= k.Hold + k.Life);
        _flashes.RemoveAll(f => nowUs - f.At >= f.Life);
        _shakes.RemoveAll(s => nowUs - s.At >= 260_000);
        _sparks.Update(nowUs, camera, _sync);
        _puffs.Update(nowUs, camera, _sync);
        _rings.Update(nowUs, camera, _sync);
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
        var basis = lean > 0 && axis.LengthSquared() > 1e-6f ? new Basis(axis.Normalized(), lean) : Basis.Identity;
        float y = 1 - squash, xz = 1 / Mathf.Sqrt(y);
        return (Recoil(slot, nowUs), basis, new Vector3(xz, y, xz));
    }

    internal Vector3 Shake(long nowUs, Basis camera, bool compact)
    {
        if (!ImpactFeelOptions.Shake(compact)) return Vector3.Zero;
        var offset = Vector3.Zero;
        foreach (var (at, amplitude) in _shakes)
        {
            float t = (nowUs - at) / 1e6f;
            if (t < 0) continue;
            float decay = Mathf.Exp(-t * 16f) * amplitude;
            offset += camera.X * Mathf.Sin(t * 83f) * decay + camera.Y * Mathf.Sin(t * 61f + 1.3f) * decay * .7f;
        }
        return offset;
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

    internal void Update(long nowUs, Basis camera, Dictionary<int, (long At, long FirstVisible)> sync)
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
            if (sync.TryGetValue(e.Id, out var s) && s.FirstVisible < 0) sync[e.Id] = (s.At, nowUs);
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
