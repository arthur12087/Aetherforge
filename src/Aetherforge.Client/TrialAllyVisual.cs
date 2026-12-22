using Aetherforge.Domain.NavigationTrial;
using Aetherforge.Domain;
using Godot;
using System;
using System.Linq;

// One wrapper, player, skeleton and set of equipment sockets per ally. LOD
// replaces the skinned body surface on that same skeleton.
internal sealed class TrialAllyVisual
{
    internal static readonly string[] Roles = { "Guarda", "Pistoleiro", "Alquimista" };
    private static readonly string[] Assets = { "ally-01-guard", "ally-02-gunner", "ally-03-alchemist" };
    private const double BlendSeconds = .085;
    // Spatial crossfades: locomotion and returns to rest are slower than the
    // reactive entries so stance changes read without delaying hits.
    private const double SettleBlendSeconds = .18, ActionBlendSeconds = .08, HurtBlendSeconds = .05,
        DeathBlendSeconds = .10;
    private const long ShieldWindowUs = 800_000;
    private readonly AnimationPlayer _player;
    private readonly Skeleton3D _skeleton;
    private readonly MeshInstance3D _body;
    private readonly BoneAttachment3D[] _attachments;
    private readonly Mesh[] _meshes;
    private readonly Skin[] _skins;
    private readonly Material _material;

    internal Node3D Root { get; }
    internal Aabb FramingBounds { get; }
    internal Marker3D Head { get; }
    internal Marker3D Aim { get; }
    internal Marker3D Muzzle { get; }
    internal string AssetId { get; }
    internal State Pose { get; private set; }
    internal int Lod { get; private set; }
    internal float CoveragePixels { get; private set; }
    internal int BodyTriangles => _body.Mesh.GetFaces().Length / 3;

    internal int Transitions { get; private set; }
    internal float LastTransitionJump { get; private set; }

    // BlendAge counts from the transition; Blend is that transition's duration.
    internal readonly record struct State(string Clip, long Cue, double Sample, double BlendAge,
        Transform3D[]? BlendFrom, Vector3 Position, float Yaw, int Lod, double Blend = BlendSeconds, long BlendStartUs = 0);
    internal readonly record struct Joint(Vector3 Position, Quaternion Rotation, Vector3 Scale);
    internal sealed record Snapshot(State State, Joint[] Joints);

    internal TrialAllyVisual(Node3D pivot, int id)
    {
        AssetId = Assets[id];
        string path = $"res://Assets/Characters/{AssetId}/{AssetId}";
        Root = GD.Load<PackedScene>(path + ".tscn").Instantiate<Node3D>();
        if (Root.Transform != Transform3D.Identity)
            throw new InvalidOperationException($"Wrapper origin or scale changed for {AssetId}.");
        FramingBounds = Root.GetMeta("framing_aabb").AsAabb();
        pivot.AddChild(Root);
        Head = Root.GetNode<Marker3D>("%HeadAnchor");
        Aim = Root.GetNode<Marker3D>("%AimPoint");
        Muzzle = Root.GetNode<Marker3D>("%Muzzle");
        _player = Root.GetNode<AnimationPlayer>("VisualPivot/Model/AnimationPlayer");
        _player.CallbackModeProcess = AnimationMixer.AnimationCallbackModeProcess.Manual;
        _skeleton = Root.FindChildren("*", "Skeleton3D", true, false).OfType<Skeleton3D>().Single();
        _attachments = Root.FindChildren("*", "BoneAttachment3D", true, false).OfType<BoneAttachment3D>().ToArray();
        _body = Body(Root);
        _material = _body.GetActiveMaterial(0);
        var simplified = GD.Load<PackedScene>(path + "_lod1.glb").Instantiate<Node3D>();
        try
        {
            var smallBody = Body(simplified);
            var smallSkeleton = simplified.FindChildren("*", "Skeleton3D", true, false).OfType<Skeleton3D>().Single();
            _meshes = new[] { _body.Mesh, smallBody.Mesh };
            _skins = new[] { _body.Skin, RetargetSkin(smallBody.Skin, smallSkeleton) };
            if (_meshes.Any(mesh => mesh.GetSurfaceCount() != 1) || smallBody.Transform != _body.Transform)
                throw new InvalidOperationException($"Incompatible LOD surface for {AssetId}.");
        }
        finally { simplified.Free(); }
    }

    private static MeshInstance3D Body(Node3D root) => root.FindChildren("*", "MeshInstance3D", true, false)
        .OfType<MeshInstance3D>().Single(mesh => mesh.Skin != null);

    private Skin RetargetSkin(Skin source, Skeleton3D imported)
    {
        if (imported.GetBoneCount() != _skeleton.GetBoneCount())
            throw new InvalidOperationException($"Incompatible LOD skeleton for {AssetId}.");
        Skin mapped = new();
        for (int i = 0; i < source.GetBindCount(); i++)
        {
            var name = source.GetBindName(i);
            int previous = name.IsEmpty ? source.GetBindBone(i) : imported.FindBone(name);
            name = imported.GetBoneName(previous);
            int bone = _skeleton.FindBone(name);
            if (bone < 0 || !imported.GetBoneGlobalRest(previous).IsEqualApprox(_skeleton.GetBoneGlobalRest(bone)))
                throw new InvalidOperationException($"Incompatible LOD rest pose for {AssetId}/{name}.");
            mapped.AddNamedBind(name, source.GetBindPose(i));
        }
        return mapped;
    }

    internal void Reset(Node3D pivot, Vector3 position, float yaw)
    {
        Pose = default;
        SetLod(0);
        Apply(pivot, new State("idle", -1, 0, BlendSeconds, null, position, yaw, 0));
    }

    internal Snapshot Checkpoint() => new(Pose, Enumerable.Range(0, _skeleton.GetBoneCount()).Select(i =>
        new Joint(_skeleton.GetBonePosePosition(i), _skeleton.GetBonePoseRotation(i), _skeleton.GetBonePoseScale(i))).ToArray());

    internal void Restore(Node3D pivot, Snapshot snapshot)
    {
        Apply(pivot, snapshot.State);
        for (int i = 0; i < snapshot.Joints.Length; i++)
        {
            var joint = snapshot.Joints[i];
            _skeleton.SetBonePosePosition(i, joint.Position);
            _skeleton.SetBonePoseRotation(i, joint.Rotation);
            _skeleton.SetBonePoseScale(i, joint.Scale);
        }
        UpdateAttachments();
    }

    private void Apply(Node3D pivot, State state)
    {
        if (Pose.Clip != state.Clip) _player.Play(state.Clip, 0);
        Pose = state;
        pivot.Position = state.Position;
        pivot.Rotation = new Vector3(0, state.Yaw, 0);
        SetLod(state.Lod);
        Sample();
    }

    internal void Present(Node3D pivot, int actor, Vector3 position, float heading, long elapsedUs, TrialEncounter? encounter)
    {
        var previous = Pose;
        if (elapsedUs == 0) return;
        double delta = elapsedUs / 1e6;
        float travelled = position.DistanceTo(previous.Position);
        string clip = travelled > .00001f ? "march" : "idle";
        long cue = -1;
        double phase = 0;
        if (encounter is not null)
        {
            long now = encounter.TimeUs;
            var received = encounter.LastReceived(actor);
            if (encounter.Hp(actor) == 0 && received is TrialImpact lethal)
            {
                clip = "death"; cue = lethal.AtUs; phase = (now - cue) / 1e6;
            }
            else if (!encounter.ActionWasCancelled(actor) && encounter.Action(actor) is TrialAction action)
            {
                clip = action.Kind switch
                {
                    TrialActionKind.Melee => "attack_melee",
                    TrialActionKind.Ranged => "attack_ranged",
                    _ => "cast_heal"
                };
                cue = action.StartUs;
                phase = ActionPhase(clip, now, cue, action.ImpactUs, action.EndUs);
            }
            else if (actor == 0 && encounter.ShieldAtUs >= 0 && now - encounter.ShieldAtUs < ShieldWindowUs)
            {
                clip = "shield_brace"; cue = encounter.ShieldAtUs; phase = (now - cue) / 1e6;
            }
            else if (received is TrialImpact hit && hit.After < hit.Before && now - hit.AtUs < Length("hurt") * 1e6)
            {
                clip = "hurt"; cue = hit.AtUs; phase = (now - cue) / 1e6;
            }
        }

        float turn = Mathf.AngleDifference(previous.Yaw, heading);
        float yaw = encounter != null ? heading :
            previous.Yaw + Mathf.Clamp(turn, -(float)(Math.Tau * 2 * delta), (float)(Math.Tau * 2 * delta));
        bool changed = previous.Clip != clip || previous.Cue != cue;
        if (clip == "idle") phase = ((changed ? 0 : previous.Sample) + delta) % Length(clip);
        if (clip == "march") phase = ((changed ? 0 : previous.Sample) + travelled / MarchStride * Length(clip)) % Length(clip);
        // A death starts directly at the reviewed fall. Blending from an
        // unrelated action could pull the corrected falling mesh into the floor.
        var from = changed ? clip == "death" ? null : CaptureBones() : previous.BlendFrom;
        double blendAge = changed ? cue < 0 ? 0 : Math.Min(delta, phase) : previous.BlendAge + delta;
        if (blendAge >= BlendSeconds) from = null;
        Apply(pivot, new State(clip, cue, phase, blendAge, from, position, yaw, Lod));
    }

    /// <summary>
    /// Spatial poses stay sampled from absolute time: the clip phase never
    /// accumulates frame deltas, so the authoritative impact lands on the clip's
    /// "impact" marker. Clip changes crossfade from the pose on screen; the blend
    /// clock starts at the first frame that shows the new clip, so that frame is
    /// the previous pose (no jump) and pause keeps both clip and blend frozen.
    /// </summary>
    internal void PresentSpatial(Node3D pivot, Vector3 position, float yaw, long now,
        ExpeditionSpatialActor actor, bool alive, long shieldAt, double hurtAt, double deathAt,
        string hurtClip = "hurt", bool snap = false)
    {
        var previous = Pose;
        string clip = actor.Moving ? "march" : "idle";
        long cue = -1;
        double phase = 0, blend = SettleBlendSeconds;
        long hurt = (long)Math.Round(hurtAt * 1e6);
        if (!_player.HasAnimation(hurtClip)) hurtClip = "hurt";
        if (!alive)
        {
            clip = "death"; blend = DeathBlendSeconds;
            cue = deathAt < 0 ? now - 700_000 : (long)Math.Round(deathAt * 1e6);
            phase = (now - cue) / 1e6;
        }
        else if (actor.Action is { } action && !actor.ActionCancelled && now < action.RecoveryEndUs)
        {
            clip = action.Profile switch
            {
                // Repeated swings alternate A/B by the authoritative action id.
                ExpeditionActionProfile.Guard => action.Id % 2 == 1 && _player.HasAnimation("attack_melee_b")
                    ? "attack_melee_b" : "attack_melee",
                ExpeditionActionProfile.Gunner => "attack_ranged",
                ExpeditionActionProfile.Alchemist when _player.HasAnimation("attack_ranged") => "attack_ranged",
                _ => "cast_heal"
            };
            cue = action.StartedAtUs;
            phase = ActionPhase(clip, now, cue, action.ImpactAtUs, action.RecoveryEndUs);
            // Leave most of the windup to the clip's own anticipation.
            blend = Math.Min(ActionBlendSeconds, .5 * (action.ImpactAtUs - cue) / 1e6);
        }
        else if (shieldAt >= 0 && now - shieldAt < ShieldWindowUs)
        {
            clip = "shield_brace"; cue = shieldAt; phase = (now - cue) / 1e6; blend = ActionBlendSeconds;
        }
        else if (now >= hurt && now - hurt < Length(hurtClip) * 1e6)
        {
            clip = hurtClip; cue = hurt; phase = (now - cue) / 1e6; blend = HurtBlendSeconds;
        }
        if (cue < 0) phase = now / 1e6 % Length(clip);

        if (snap || previous.Clip == null)
        {
            Apply(pivot, new State(clip, cue, phase, blend, null, position, yaw, Lod, blend, now));
            return;
        }
        if (previous.Clip != clip || previous.Cue != cue)
        {
            var from = CaptureBones();
            var shown = JointPositions();
            Apply(pivot, new State(clip, cue, phase, blend, null, position, yaw, Lod, blend, now));
            var target = JointPositions();
            LastTransitionJump = shown.Zip(target, (a, b) => a.DistanceTo(b)).Max();
            Transitions++;
            Apply(pivot, new State(clip, cue, phase, 0, from, position, yaw, Lod, blend, now));
            return;
        }
        double age = (now - previous.BlendStartUs) / 1e6;
        Apply(pivot, previous with { Sample = phase, BlendAge = Math.Max(0, age),
            BlendFrom = age >= previous.Blend ? null : previous.BlendFrom, Position = position, Yaw = yaw, Lod = Lod });
    }

    /// <summary>Windup maps start..impact onto 0..impact marker and recovery maps
    /// impact..end onto the impact..settle markers of the clip.</summary>
    private double ActionPhase(string clip, long now, long start, long impactUs, long endUs)
    {
        var animation = _player.GetAnimation(clip);
        double impact = animation.HasMarker("impact") ? animation.GetMarkerTime("impact") : animation.Length * .45;
        double settle = animation.HasMarker("settle") ? animation.GetMarkerTime("settle") : animation.Length;
        return now < impactUs
            ? impact * (now - start) / Math.Max(1, impactUs - start)
            : impact + (settle - impact) * Math.Min(1, (now - impactUs) / (double)Math.Max(1, endUs - impactUs));
    }

    // Retargeted march clips carry their stride; trial march advances by distance.
    private double MarchStride => _player.GetAnimation("march").HasMeta("stride_m")
        ? _player.GetAnimation("march").GetMeta("stride_m").AsDouble() : 2.8 * (25.0 / 30.0);

    private double Length(string clip) => _player.GetAnimation(clip).Length;

    internal Vector3[] JointPositions() => Enumerable.Range(0, _skeleton.GetBoneCount())
        .Select(bone => _skeleton.GetBoneGlobalPose(bone).Origin).ToArray();

    private Transform3D[] CaptureBones() => Enumerable.Range(0, _skeleton.GetBoneCount())
        .Select(bone => _skeleton.GetBonePose(bone)).ToArray();

    private void Sample()
    {
        _player.Seek(Math.Clamp(Pose.Sample, 0, Length(Pose.Clip)), true, true);
        if (Pose.BlendFrom is { } from)
        {
            // Smoothstep keeps both ends of the crossfade free of velocity jumps.
            float amount = (float)Math.Clamp(Pose.BlendAge / Pose.Blend, 0, 1);
            amount = amount * amount * (3 - 2 * amount);
            for (int i = 0; i < from.Length; i++)
                _skeleton.SetBonePose(i, from[i].InterpolateWith(_skeleton.GetBonePose(i), amount));
        }
        UpdateAttachments();
    }

    private void UpdateAttachments()
    {
        foreach (var attachment in _attachments) attachment.OnSkeletonUpdate();
    }


    internal void UpdateLod(Camera3D camera)
    {
        CoveragePixels = Math.Abs(camera.UnprojectPosition(Head.GlobalPosition).Y -
            camera.UnprojectPosition(Root.GlobalPosition).Y);
        SetLod(SelectLod(Lod, CoveragePixels));
        Pose = Pose with { Lod = Lod };
    }

    internal static int SelectLod(int previous, float coverage) => previous == 0
        ? coverage < 80 ? 1 : 0
        : coverage > 92 ? 0 : 1;

    private void SetLod(int lod)
    {
        if (lod == Lod) return;
        Lod = lod;
        _body.Mesh = _meshes[lod];
        _body.Skin = _skins[lod];
        _body.SetSurfaceOverrideMaterial(0, _material);
    }

    internal (float floor, float outside, float wall, float margin) InspectGeometry(
        TrialMap map, Camera3D camera, Vector2I viewport, bool checkWall)
    {
        float floor = float.PositiveInfinity, outside = 0, wall = float.PositiveInfinity;
        var bounds = FramingBounds;
        var inverse = Root.GlobalTransform.AffineInverse();
        var view = camera.GlobalTransform.AffineInverse();
        float margin = float.PositiveInfinity, pixelsPerMetre = viewport.Y / camera.Size;
        var baked = _body.BakeMeshFromCurrentSkeletonPose();
        if (baked == null) throw new InvalidOperationException("Missing posed body geometry.");
        try
        {
            foreach (var mesh in Root.FindChildren("*", "MeshInstance3D", true, false).OfType<MeshInstance3D>())
            {
                if (mesh.Name == "ContactShadow") continue;
                var points = mesh == _body ? baked.GetFaces() : mesh.Mesh.GetFaces();
                if (points.Length == 0) throw new InvalidOperationException("Missing posed mesh triangles.");
                var world = mesh.GlobalTransform;
                var local = inverse * world;
                foreach (var p in points)
                {
                    var v = local * p;
                    floor = Math.Min(floor, v.Y);
                    var gap = (bounds.Position - v).Max(v - bounds.End);
                    outside = Math.Max(outside, Math.Max(gap.X, Math.Max(gap.Y, gap.Z)));
                    var point = world * p;
                    var screen = view * point;
                    margin = Math.Min(margin, Math.Min(viewport.X * .5f - Math.Abs(screen.X) * pixelsPerMetre,
                        viewport.Y * .5f - Math.Abs(screen.Y) * pixelsPerMetre));
                    if (!checkWall || v.Y > .4f) continue;
                    var floorPoint = new TrialPoint((long)(point.X * 1e6), (long)(point.Z * 1e6));
                    wall = Math.Min(wall, Clearance(map, floorPoint));
                }
            }
        }
        finally { baked.Dispose(); }
        return (floor, outside, wall, margin);
    }

    private static float Clearance(TrialMap map, TrialPoint point)
    {
        long distance = long.MaxValue;
        foreach (var edge in map.Boundary)
        {
            long x = Math.Clamp(point.X, Math.Min(edge.A.X, edge.B.X), Math.Max(edge.A.X, edge.B.X));
            long z = Math.Clamp(point.Z, Math.Min(edge.A.Z, edge.B.Z), Math.Max(edge.A.Z, edge.B.Z));
            distance = Math.Min(distance, TrialPoint.Length(point, new TrialPoint(x, z)));
        }
        return (map.Inside(point) ? distance : -distance) / 1e6f - .035f;
    }
}
