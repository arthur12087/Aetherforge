using System;
using System.Diagnostics;
using Aetherforge.Domain;
using Aetherforge.Domain.NavigationTrial;
using Godot;

public partial class ExpeditionStage
{
    /// <summary>
    /// Compact-bar framing: tighter margins and a gentle zoom-in raise the measured ally height from
    /// 27 to 31 px (median) at 976×180 while keeping the approved 55° pitch. "--compact-framing=legacy"
    /// restores the C3 frame for before/after measurement. "--compact-pitch=N" is a tuning aid: 34°
    /// doubles the allies (54 px) but breaks the 30-B number-attribution rule in melee clusters.
    /// </summary>
    internal static readonly (bool Legacy, float Pitch) CompactFraming = ReadCompactFraming();
    internal static float CompactPitch => CompactFraming.Pitch;

    private static (bool, float) ReadCompactFraming()
    {
        bool legacy = false;
        float pitch = TrialGroupCamera.Pitch * 180 / Mathf.Pi;
        foreach (var argument in OS.GetCmdlineUserArgs())
        {
            if (argument == "--compact-framing=legacy") legacy = true;
            else if (argument.StartsWith("--compact-pitch=") &&
                float.TryParse(argument[16..], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value))
                pitch = Math.Clamp(value, 20, 60);
        }
        return (legacy, legacy ? TrialGroupCamera.Pitch : pitch * Mathf.Pi / 180);
    }
    private long _spatialEncounter = long.MinValue;
    private ExpeditionImpactFeel _feel = null!;
    private long _framedUs = long.MinValue;
    private float _framedExtent;
    private readonly ExpeditionActor?[] _posed = new ExpeditionActor?[8];
    private readonly int[] _posedSlots = new int[8];
    private int _posedCount;
    internal double SpatialCameraMs { get; private set; }
    internal double SpatialFeelMs { get; private set; }
    internal ExpeditionImpactFeel Feel => _feel;
    internal bool CompactStage => _viewport.Size.Y <= 240;
    internal Vector2I RenderSize => _viewport.Size;
    internal Rid StageViewportRid => _viewport.GetViewportRid();
    /// <summary>Party feedback (heals, shields) that survives an enemy replacement.</summary>
    internal int AllyEffects => _feel?.PartyElements ?? 0;
    internal ulong EnemyIdentity(int slot) => Actor(slot)?.GetInstanceId() ?? 0;
    internal Vector3 PresentedPosition(int slot) => Actor(slot)?.Position ?? default;

    /// <summary>Projected body height in stage pixels (feet to head anchor), or 0 when hidden.</summary>
    internal float ProjectedHeight(int slot)
    {
        if (Actor(slot) is not { Visible: true } actor) return 0;
        return Math.Abs(_camera.UnprojectPosition(actor.GlobalPosition).Y - _camera.UnprojectPosition(actor.HeadPoint).Y);
    }

    private void BuildSpatialMap()
    {
        var map = new TrialMap();
        var batch = new StaticBatch(_geometry);
        foreach (var floor in map.Floor)
            batch.Box("floor", new Vector3(M(floor.X0 + floor.X1) * .5f, -.12f, M(floor.Z0 + floor.Z1) * .5f),
                new Vector3(M(floor.X1 - floor.X0), .24f, M(floor.Z1 - floor.Z0)));
        foreach (var edge in map.Boundary)
            batch.Rod("brass", Point(edge.A) + Vector3.Up * .04f, Point(edge.B) + Vector3.Up * .04f, .07f);
        batch.Box("soot", new Vector3(27, .85f, 14), new Vector3(8, 1.7f, 12));
        batch.Box("steel", new Vector3(27, 1.72f, 14), new Vector3(7.7f, .13f, 11.7f));
        for (int x = 24; x <= 30; x += 2)
            batch.Box("brass", new Vector3(x, 1.8f, 14), new Vector3(.12f, .04f, 11.5f));
        batch.Flush(_world);
        _feel = new ExpeditionImpactFeel(_world);
        if (ImpactFeelOptions.ReduceFlashes)
        {
            // Enemy flashes live in ExpeditionActor and share this stage-owned material.
            var hit = _geometry.Material("hit");
            hit.AlbedoColor = new Color(hit.AlbedoColor, .10f);
        }
    }

    private static float M(long micrometres) => micrometres / 1_000_000f;
    private static Vector3 Point(TrialPoint p) => new(M(p.X), 0, M(p.Z));
    private static Vector3 Point(TrialRational p) => new((float)p.MetresX, 0, (float)p.MetresZ);

    internal void PresentSpatial(PresentationBatch batch)
    {
        var view = batch.View;
        var spatial = view.Spatial!;
        bool composition = batch.Reset || _spatialEncounter != spatial.EncounterId || _enemies.Count != view.SpatialEnemies.Count;
        if (batch.Reset)
        {
            ResetPresentation();
            _feel.Reset();
            _framedUs = long.MinValue;
        }
        if (composition)
        {
            ClearEnemies();
            _feel.ClearEnemyFeedback();
            _vitals.ResetEnemyFeedback(0);
            // Only tracers remain in _effects here; party feedback lives in the impact pools.
            foreach (var fx in _effects) Retire(fx.Node);
            _effects.Clear();
            _spatialEncounter = spatial.EncounterId;
            for (int i = 0; i < view.SpatialEnemies.Count; i++)
            {
                var enemy = view.SpatialEnemies[i];
                var actor = new ExpeditionActor { Name = "SpatialEnemy_" + i };
                _world.AddChild(actor);
                actor.Build(_geometry, enemy.Kind, i + 3);
                // Enemy flashes come from the impact feel (per instance, white peak).
                actor.ExternalFlash = true;
                _enemies.Add(actor);
            }
        }

        foreach (var entry in batch.Feedback)
        {
            if (entry.Kind == "ActionResolved" && entry.Spatial is { EffectiveAmount: > 0 } impact &&
                impact.Action?.Profile != ExpeditionActionProfile.Infusion)
                Actor(entry.Target)?.OnSpatialImpact(impact);
        }
        // Hit-stops must exist before the poses of their impact frame are sampled.
        _feel.RegisterStops(batch.Feedback);
        _posedCount = 0;
        foreach (var pose in spatial.Actors)
        {
            var actor = Actor(pose.Slot);
            if (actor == null) continue;
            bool ally = pose.Slot < 3;
            bool alive = ally ? view.Members[pose.Slot].Health > 0 : view.SpatialEnemies[pose.Slot - 3].Health > 0;
            actor.PoseSpatial(pose, Point(pose.Position), _feel.LocalUs(pose.Slot, batch.VisualUs), alive,
                pose.Slot == 0 && spatial.SimulationUs < spatial.Shield.ExpiresAtUs ? spatial.Shield.ActivatedAtUs : -1,
                batch.Reset || composition && !ally);
            actor.Visible = ally || view.Phase != ExpeditionPhase.March;
            if (_posedCount < _posed.Length) { _posed[_posedCount] = actor; _posedSlots[_posedCount++] = pose.Slot; }
            if (pose.Action is { Profile: ExpeditionActionProfile.ForemanHeavy } heavy && !pose.ActionSettled &&
                batch.VisualUs < heavy.ImpactAtUs && actor.Visible)
                _feel.Telegraph(batch.VisualUs, heavy.StartedAtUs, heavy.ImpactAtUs, actor.Position, actor.Muzzle,
                    Actor(heavy.Target) is { } marked ? marked.Position : null);
        }

        foreach (var entry in batch.Feedback) PresentSpatialEvent(entry);
        UpdateEffects(batch.VisualUs / 1e6);
        long start = Stopwatch.GetTimestamp();
        FrameSpatial(batch.VisualUs);
        SpatialCameraMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        start = Stopwatch.GetTimestamp();
        _feel.Update(batch.VisualUs, _camera.GlobalBasis);
        for (int i = 0; i < _posedCount; i++) _feel.ApplyFlash(_posedSlots[i], _posed[i]!, batch.VisualUs);
        // The expedition shows only three allies, so they keep the High LOD0 body even when
        // the compact 976×180 camera projects them small (below the trial's 80 px switch).
        _vitals.RefreshSpatial(batch);
        // Body reactions and shake come after framing and plates: the camera fit and HP/name plates
        // stay steady while bodies tremble, kick, lean and squash. Poses reassign position and
        // rotation absolutely on the next frame, and the basis is rebuilt here without the old scale.
        for (int i = 0; i < _posedCount; i++)
        {
            var actor = _posed[i]!;
            var (offset, lean, scale) = _feel.Body(_posedSlots[i], batch.VisualUs);
            actor.Transform = new Transform3D(lean * Basis.FromEuler(actor.Rotation) * Basis.FromScale(scale),
                actor.Position + offset);
        }
        _camera.Position += _feel.Shake(batch.VisualUs, _camera.Basis, CompactStage);
        SpatialFeelMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    private void PresentSpatialEvent(ExpeditionEvent entry)
    {
        double at = CombatPresentationCoordinator.EventUs(entry) / 1e6;
        var data = entry.Spatial;
        var target = Actor(entry.Target);
        if (entry.Kind is "heal" or "ShieldActivated" ||
            entry.Kind == "ActionResolved" && data?.Action?.Profile == ExpeditionActionProfile.Infusion)
        {
            bool shield = entry.Kind == "ShieldActivated";
            if (shield) target = _party[0];
            if (target == null || !shield && (data?.EffectiveAmount ?? entry.Amount) <= 0) return;
            Vector3 feet = data?.TargetPosition is { } p ? Point(p) : target.Position;
            _feel.Spawn(entry, shield ? ImpactProfile.Shield : ImpactProfile.Heal,
                shield ? feet + Vector3.Up * target.Height * .6f : feet + Vector3.Up * .15f,
                feet, feet, shield ? 0 : entry.Target, target.Height);
            return;
        }

        if (data?.Action is not { } action || Actor(action.Source) is not { } source || target == null) return;
        if (entry.Kind != "ActionResolved" || data.TargetPosition is not { } targetPosition) return;
        // Use the same contact for the tracer and its impact, including occlusion hits.
        var contact = Point(data.ContactPosition ?? targetPosition) + Vector3.Up * .8f;
        var origin = data.SourcePosition is { } sourcePosition ? Point(sourcePosition) + Vector3.Up * .8f : source.Position + Vector3.Up * .8f;
        if (action.ReleasedAtUs.HasValue && data.SourcePosition != null &&
            (data.EffectiveAmount > 0 || data.ContactPosition.HasValue))
        {
            var from = origin;
            if (data.ObstacleId == null) from.Y = source.Muzzle.Y;
            if (!from.IsEqualApprox(contact))
                Projectile(from, contact, at, .16f, "beam", action.Source < 3 ? "lamp" : "ember");
        }
        if (data.EffectiveAmount > 0 || data.ContactPosition != null)
            _feel.Spawn(entry, ExpeditionImpactFeel.Classify(entry), contact, origin, Point(targetPosition),
                entry.Target, target.Height, entry.Target < 3 ? .35f : target.Kind == "foreman" ? .15f : 1f);
    }

    private void FrameSpatial(long visualUs)
    {
        // Project silhouette envelopes into camera space so narrow panels use the same framing rules.
        bool compact = CompactStage && !CompactFraming.Legacy;
        _camera.Rotation = new Vector3(-(compact ? CompactPitch : TrialGroupCamera.Pitch), Mathf.DegToRad(20), 0);
        var basis = _camera.Basis;
        float left = float.PositiveInfinity, right = float.NegativeInfinity;
        float bottom = float.PositiveInfinity, top = float.NegativeInfinity;
        void Include(ExpeditionActor actor)
        {
            if (!actor.Visible) return;
            float u = basis.X.Dot(actor.Position), v = basis.Y.Dot(actor.Position);
            left = Math.Min(left, u - 1);
            right = Math.Max(right, u + 1);
            bottom = Math.Min(bottom, v - (compact ? .45f : .7f));
            top = Math.Max(top, Math.Max(v + actor.Height * .85f, basis.Y.Dot(actor.HeadPoint)) + (compact ? .55f : .7f));
        }
        foreach (var actor in _party) Include(actor);
        foreach (var actor in _enemies) Include(actor);
        float aspect = Math.Max(.6f, _viewport.Size.X / (float)Math.Max(2, _viewport.Size.Y));
        float fit = Math.Max((right - left) / aspect, top - bottom);
        float extent = Math.Max(compact ? 3.6f : 4.6f, fit * (compact ? 1.08f : 1.17f));
        // Zoom out at once (nothing is ever cropped) but zoom in gently on the presentation clock,
        // so a fallen enemy never pops the frame. Pause keeps dt at zero; a reset snaps.
        if (_framedUs != long.MinValue && extent < _framedExtent && visualUs >= _framedUs)
        {
            float dt = (visualUs - _framedUs) / 1e6f;
            extent = Math.Max(fit, Mathf.Lerp(_framedExtent, extent, 1 - Mathf.Exp(-dt * 3.5f)));
        }
        _framedUs = visualUs;
        _framedExtent = extent;
        _camera.Size = extent;
        _camera.Position = basis.X * ((left + right) * .5f) + basis.Y * ((bottom + top) * .5f) + basis.Z * 28;
    }
}
