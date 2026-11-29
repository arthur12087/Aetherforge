using System;
using System.Diagnostics;
using Aetherforge.Domain;
using Aetherforge.Domain.NavigationTrial;
using Godot;

public partial class ExpeditionStage
{
    private long _spatialEncounter = long.MinValue;
    private Node3D _heavyPreparation = null!;
    internal double SpatialCameraMs { get; private set; }
    internal Vector2I RenderSize => _viewport.Size;
    internal Rid StageViewportRid => _viewport.GetViewportRid();
    internal int AllyEffects => _effects.FindAll(effect => effect.Party).Count;
    internal ulong EnemyIdentity(int slot) => Actor(slot)?.GetInstanceId() ?? 0;
    internal Vector3 PresentedPosition(int slot) => Actor(slot)?.Position ?? default;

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
        _heavyPreparation = _geometry.Part(_world, "ring", "ember", Vector3.Zero, new Vector3(1.5f, .045f, 1.5f));
        _heavyPreparation.Visible = false;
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
        }
        if (composition)
        {
            ClearEnemies();
            _vitals.ResetEnemyFeedback(0);
            for (int i = _effects.Count - 1; i >= 0; i--)
            {
                if (_effects[i].Party) continue;
                Retire(_effects[i].Node);
                _effects.RemoveAt(i);
            }
            _spatialEncounter = spatial.EncounterId;
            for (int i = 0; i < view.SpatialEnemies.Count; i++)
            {
                var enemy = view.SpatialEnemies[i];
                var actor = new ExpeditionActor { Name = "SpatialEnemy_" + i };
                _world.AddChild(actor);
                actor.Build(_geometry, enemy.Kind, i + 3);
                _enemies.Add(actor);
            }
        }

        foreach (var entry in batch.Feedback)
        {
            if (entry.Kind == "ActionResolved" && entry.Spatial is { EffectiveAmount: > 0 } impact &&
                impact.Action?.Profile != ExpeditionActionProfile.Infusion)
                Actor(entry.Target)?.OnEvent(impact.IsLethal ? "kill" : "hurt", impact.AtUs / 1e6);
        }
        _heavyPreparation.Visible = false;
        foreach (var pose in spatial.Actors)
        {
            var actor = Actor(pose.Slot);
            if (actor == null) continue;
            bool ally = pose.Slot < 3;
            bool alive = ally ? view.Members[pose.Slot].Health > 0 : view.SpatialEnemies[pose.Slot - 3].Health > 0;
            actor.PoseSpatial(pose, Point(pose.Position), batch.VisualUs, alive,
                pose.Slot == 0 && spatial.SimulationUs < spatial.Shield.ExpiresAtUs ? spatial.Shield.ActivatedAtUs : -1,
                batch.Reset || composition && !ally);
            actor.Visible = ally || view.Phase != ExpeditionPhase.March;
            if (pose.Action is { Profile: ExpeditionActionProfile.ForemanHeavy } heavy && !pose.ActionSettled &&
                batch.VisualUs < heavy.ImpactAtUs)
            {
                _heavyPreparation.Position = actor.Position + Vector3.Up * .08f;
                _heavyPreparation.Visible = true;
            }
        }

        foreach (var entry in batch.Feedback) PresentSpatialEvent(entry);
        UpdateEffects(batch.VisualUs / 1e6);
        long start = Stopwatch.GetTimestamp();
        FrameSpatial();
        SpatialCameraMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        // The expedition shows only three allies, so they keep the High LOD0 body even when
        // the compact 976×180 camera projects them at ~30–40 px (below the trial's 80 px switch).
        _vitals.RefreshSpatial(batch);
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
            Vector3 atPoint = data?.TargetPosition is { } p ? Point(p) : target.Position;
            Ring(atPoint + Vector3.Up * (shield ? .8f : .15f), at, shield ? "ochre" : "jade", shield ? "shield" : "heal");
            _effects[^1].Party = true;
            return;
        }

        if (data?.Action is not { } action || Actor(action.Source) is not { } source || target == null) return;
        if (entry.Kind != "ActionResolved" || data.TargetPosition is not { } targetPosition) return;
        // Use the same contact for the tracer and its impact, including occlusion hits.
        var contact = Point(data.ContactPosition ?? targetPosition) + Vector3.Up * .8f;
        if (action.ReleasedAtUs.HasValue && data.SourcePosition is { } origin &&
            (data.EffectiveAmount > 0 || data.ContactPosition.HasValue))
        {
            var from = Point(origin) + Vector3.Up * .8f;
            if (data.ObstacleId == null) from.Y = source.Muzzle.Y;
            if (!from.IsEqualApprox(contact))
                Projectile(from, contact, at, .16f, "beam", action.Source < 3 ? "lamp" : "ember");
        }
        if (data.EffectiveAmount > 0)
        {
            Burst(contact, at, "brass", 3, .25f);
        }
        else if (data.ContactPosition != null) Burst(contact, at, "ember", 2, .18f);
    }

    private void FrameSpatial()
    {
        // Project silhouette envelopes into camera space so narrow panels use the same framing rules.
        _camera.Rotation = new Vector3(-TrialGroupCamera.Pitch, Mathf.DegToRad(20), 0);
        var basis = _camera.Basis;
        float left = float.PositiveInfinity, right = float.NegativeInfinity;
        float bottom = float.PositiveInfinity, top = float.NegativeInfinity;
        void Include(ExpeditionActor actor)
        {
            if (!actor.Visible) return;
            float u = basis.X.Dot(actor.Position), v = basis.Y.Dot(actor.Position);
            left = Math.Min(left, u - 1);
            right = Math.Max(right, u + 1);
            bottom = Math.Min(bottom, v - .7f);
            top = Math.Max(top, Math.Max(v + actor.Height * .85f, basis.Y.Dot(actor.HeadPoint)) + .7f);
        }
        foreach (var actor in _party) Include(actor);
        foreach (var actor in _enemies) Include(actor);
        float aspect = Math.Max(.6f, _viewport.Size.X / (float)Math.Max(2, _viewport.Size.Y));
        float extent = Math.Max(4.6f, Math.Max((right - left) / aspect, top - bottom) * 1.17f);
        _camera.Size = extent;
        _camera.Position = basis.X * ((left + right) * .5f) + basis.Y * ((bottom + top) * .5f) + basis.Z * 28;
    }
}
