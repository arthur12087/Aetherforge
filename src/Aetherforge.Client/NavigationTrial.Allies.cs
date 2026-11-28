using Aetherforge.Domain.NavigationTrial;
using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

public partial class NavigationTrial
{
    internal bool UsePrimitiveActors { get; set; }
    private readonly TrialAllyVisual?[] _allies = new TrialAllyVisual?[3];
    private readonly List<object> _allyEvidence = new();
    private TrialEncounter? _encounter;
    private Node3D? _sentry;
    private MeshInstance3D? _beam;
    private StandardMaterial3D? _beamMaterial;
    private long _presentedUs;
    private long _attempt = 1;
    private bool _allyCheck, _lethalSentry, _encounterVerified, _clipFrames;
    private long _clipAt = -50000;
    private int _clipIndex;
    private int _routeFrames;

    private sealed record TrialViewCheckpoint(TrialSimulation Navigation, TrialEncounter? Encounter,
        TrialAllyVisual.Snapshot?[] Allies, (Vector3 focus, float extent, bool bound) Camera, Vector2I Viewport, long Attempt);

    private long PresentationTimeUs => _model.TimeUs + (_encounter?.TimeUs ?? 0);
    private static Vector3 WorldPoint(TrialPoint p) => new(p.X / 1e6f, 0, p.Z / 1e6f);

    private void AdvanceTrial(long elapsed)
    {
        if (_model.Paused || elapsed == 0) return;
        if (!_model.Complete)
        {
            long before = _model.TimeUs;
            _model.Advance(elapsed);
            elapsed -= _model.TimeUs - before;
        }
        if (!_model.Complete || UsePrimitiveActors || _automated && !_allyCheck) return;
        if (_encounter == null)
        {
            _encounter = new TrialEncounter(_model, _lethalSentry);
            _routeFrames = _frames.Count;
        }
        long untilShield = 2600000 - _encounter.TimeUs;
        if (_allyCheck && !_lethalSentry && untilShield > 0 && elapsed >= untilShield)
        {
            _encounter.Advance(untilShield);
            _encounter.TryShield();
            elapsed -= untilShield;
        }
        _encounter.Advance(elapsed);
    }

    private void CreateEncounterVisuals(Node3D world)
    {
        _sentry = new Node3D { Visible = false };
        world.AddChild(_sentry);
        Box(_sentry, new Vector3(0,.35f,0), new Vector3(.7f,.7f,.7f), new Color(.37f,.19f,.14f));
        Box(_sentry, new Vector3(0,.94f,0), new Vector3(.58f,.48f,.58f), new Color(.69f,.29f,.17f));
        _beamMaterial = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded };
        _beam = new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(.028f,.028f,1) },
            MaterialOverride = _beamMaterial, Visible = false };
        world.AddChild(_beam);
    }

    private void ResetAllyPresentation()
    {
        _presentedUs = PresentationTimeUs;
        for (int i = 0; i < _allies.Length; i++)
        {
            if (_allies[i] is not { } ally) continue;
            var actor = _model.Actors[i];
            var p = actor.At();
            ally.Reset(_actors[i], new Vector3((float)p.MetresX,0,(float)p.MetresZ), Heading(actor));
        }
        if (_sentry != null) _sentry.Visible = false;
        if (_beam != null) _beam.Visible = false;
    }

    private double PresentAllies()
    {
        long elapsed = PresentationTimeUs - _presentedUs;
        _presentedUs = PresentationTimeUs;
        for (int i = 0; i < _allies.Length; i++)
        {
            var p = _encounter?.Position(i) ?? _model.PresentationPosition(i);
            float yaw = _encounter is { } encounter
                ? -Mathf.Pi / 2 - encounter.Heading(i) * (Mathf.Pi / 180000f)
                : Heading(_model.Actors[i]);
            _allies[i]!.Present(_actors[i], i, new Vector3((float)p.MetresX,0,(float)p.MetresZ),
                yaw, elapsed, _encounter);
        }
        PresentEncounterFeedback();
        return elapsed / 1e6;
    }

    private static float Heading(TrialActor actor) => Mathf.Atan2(-actor.Heading.X, -actor.Heading.Z);

    private void PresentEncounterFeedback()
    {
        _sentry!.Visible = _encounter is { Won: false };
        _beam!.Visible = false;
        if (_encounter is not { } encounter) return;
        _sentry.Position = WorldPoint(encounter.Post(TrialEncounter.Sentry));
        _sentry.Scale = encounter.Action(TrialEncounter.Sentry) is { } action && encounter.TimeUs < action.ImpactUs
            ? new Vector3(1,1.12f,1) : Vector3.One;
        if (encounter.LastImpact is not { } impact || encounter.TimeUs - impact.AtUs >= 140000 ||
            impact.Before == impact.After) return;

        var sentryAim = _sentry.Position + new Vector3(0, .94f, 0);
        var from = impact.Source == TrialEncounter.Sentry ? sentryAim : _allies[impact.Source]!.Muzzle.GlobalPosition;
        var to = impact.Target == TrialEncounter.Sentry ? sentryAim : _allies[impact.Target]!.Aim.GlobalPosition;
        _beam.Position = (from + to) / 2;
        if (from.DistanceSquaredTo(to) < .001f) return;
        _beam.LookAt(to, Vector3.Up);
        _beam.Scale = new Vector3(1,1,from.DistanceTo(to));
        _beamMaterial!.AlbedoColor = impact.After > impact.Before ? new Color(.55f,1,.52f) : new Color(1,.66f,.36f);
        _beam.Visible = true;
    }

    private TrialViewCheckpoint CaptureState() => new(_model.Checkpoint(), _encounter?.Checkpoint(),
        _allies.Select(ally => ally?.Checkpoint()).ToArray(), _rig.Checkpoint(), _viewport.Size, _attempt);

    private void RestoreState(TrialViewCheckpoint snapshot)
    {
        _model = TrialSimulation.Restore(snapshot.Navigation, _grid);
        _encounter = snapshot.Encounter is { } encounter ? TrialEncounter.Restore(encounter) : null;
        _attempt = snapshot.Attempt;
        _presentedUs = PresentationTimeUs;
        _accumulator = 0;
        for (int i = 0; i < _allies.Length; i++)
            if (snapshot.Allies[i] is { } pose) _allies[i]!.Restore(_actors[i], pose);
        if (_viewport.Size == snapshot.Viewport) _rig.Restore(snapshot.Camera);
        else _rig.Reset();
    }

    private object? AllyEvidence() => UsePrimitiveActors ? null : _allies.Select((actor, id) => new
    {
        id, generation = _attempt, role = TrialAllyVisual.Roles[id], actor!.AssetId, actor.Pose.Clip,
        actor.Pose.Cue, actor.Pose.Sample, actor.Pose.BlendAge, actor.Lod, actor.CoveragePixels,
        aim = actor.Aim.GlobalPosition.ToString(), muzzle = actor.Muzzle.GlobalPosition.ToString()
    }).ToArray();

    private object? EncounterEvidence() => _encounter is not { } combat ? null : new
    {
        combat.TimeUs, combat.ShieldActive, combat.ShieldAtUs, combat.Won, combat.Lost, combat.Hold,
        combat.PeakPostExpansions, combat.TotalPostExpansions, combat.PostTrace,
        posts = Enumerable.Range(0,3).Select(id => new { id, position=combat.Position(id).ToString(),
            post=combat.Post(id).ToString(), heading=combat.Heading(id), status=combat.PostStatus(id) }).ToArray(),
        hp = Enumerable.Range(0,4).Select(combat.Hp).ToArray(),
        actions = Enumerable.Range(0,4).Select(i => combat.Action(i) is { } action
            ? new { kind = action.Kind.ToString(), action.Target, action.StartUs, action.ImpactUs, action.EndUs,
                phase = combat.TimeUs < action.ImpactUs ? "windup" : "recovery" } : null).ToArray(),
        impacts = combat.Impacts.Select(i => new { i.Sequence, i.Source, i.Target, kind=i.Kind.ToString(), i.AtUs,i.Before,i.After,i.Outcome }).ToArray()
    };

    private void UpdateAllyOverlay()
    {
        if (_encounter is not { } combat) return;
        string status = combat.Hold.Length > 0 ? combat.Hold
            : combat.Won ? "Vitória" : combat.Lost ? "Derrota" : $"Sentinela {combat.Hp(3)} HP";
        _status.Text = $"Pátio de prova · {status} · {combat.TimeUs/1e6:0.00}s · F escudo · Espaço pausa · C/R checkpoint\n" +
            string.Join("   ", _allies.Select((ally, id) =>
            {
                var value = ally!;
                string phase = combat.Action(id) is { } action ? combat.TimeUs < action.ImpactUs ? " preparação" : " recuperação" : "";
                string post = combat.PostStatus(id) switch
                {
                    "PathPending" => " · buscando posto",
                    "NoPath" => " · sem posto",
                    _ => ""
                };
                return $"{TrialAllyVisual.Roles[id]} {combat.Hp(id)} HP · {value.Pose.Clip}{phase}{post} · LOD{value.Lod}";
            }));
        if (combat.Hold == "NavigationBlocked")
            _indicator.Text += " · Enter tenta liberar os postos";
        if (combat.LastImpact is TrialImpact result)
            _indicator.Text += $" · {result.Kind} {result.After-result.Before:+0;-0;0} HP";
    }

    private string? EncounterCapture()
    {
        var combat = _encounter!;
        if (combat.Impacts.Count == 0 && _allies.Any(a => a!.Pose.Clip == "march") &&
            !_captures.Contains("ally-post-march")) return "ally-post-march";
        if (_allies[0]!.Pose.Clip == "shield_brace" && !_captures.Contains("ally-shield-brace")) return "ally-shield-brace";
        if (combat.LastImpact is { } impact)
        {
            string label = $"ally-impact-{impact.Kind}" + (impact.After == 0 ? "-lethal" : "");
            if (!_captures.Contains(label)) return label;
        }
        if (combat.Finished && _allies.Any(a => a!.Pose.Clip == "death") && !_captures.Contains("ally-death-settled"))
            return "ally-death-settled";
        return null;
    }

    private string? CorridorCapture()
    {
        double x = _model.Actors[0].At().MetresX;
        foreach (double marker in new[] { 23.0, 27.0, 31.2 })
        {
            string label = FormattableString.Invariant($"ally-corridor-{marker:0.0}");
            if (x >= marker && x < marker + .18 && !_captures.Contains(label)) return label;
        }
        return null;
    }

    private async Task RecordClipFrame()
    {
        bool corridor = _model.Phase == 5 && _model.Actors[0].At().MetresX < 27;
        if ((!corridor && _encounter == null) || PresentationTimeUs - _clipAt < 49999) return;
        _clipAt = PresentationTimeUs;
        _captureBusy = true;
        try
        {
            await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
            string dir = Path.Combine(_output,"clip-frames");
            Directory.CreateDirectory(dir);
            using var frame = GetViewport().GetTexture().GetImage();
            if (frame.SavePng(Path.Combine(dir,$"{_clipIndex++:0000}.png")) != Error.Ok)
                throw new InvalidOperationException("Failed to record ally clip frame.");
        }
        catch (Exception error) { Fail(error); }
        finally { _captureBusy = false; }
    }

    private bool DriveEncounterCheck()
    {
        if (_encounterVerified || _encounter!.Action(0) is not { Kind: TrialActionKind.Melee } action ||
            _encounter.TimeUs >= action.ImpactUs) return false;
        _ = ExerciseEncounter();
        return true;
    }

    private async Task ExerciseEncounter()
    {
        _checking = true;
        try
        {
            var snapshot = MeasureRestore("encounter-windup");
            var combat = _encounter!;
            if (combat.Action(0) is not { Kind: TrialActionKind.Melee } action || combat.TimeUs >= action.ImpactUs ||
                _allies[0]!.Pose.Clip != "attack_melee")
                throw new InvalidOperationException("Guard windup must precede damage.");
            var window = GetWindow().Size;
            bool compact = _compact;
            _model.Paused = true;
            var frozen = _allies.Select(a => (a!.Pose.Sample, a.Pose.Cue,
                Aim:a.Aim.GlobalPosition, Muzzle:a.Muzzle.GlobalPosition)).ToArray();
            bool Frozen()
            {
                for (int i = 0; i < _allies.Length; i++)
                {
                    var ally = _allies[i]!;
                    var pose = frozen[i];
                    if (ally.Pose.Sample != pose.Sample || ally.Pose.Cue != pose.Cue ||
                        ally.Aim.GlobalPosition.DistanceTo(pose.Aim) > .00005f ||
                        ally.Muzzle.GlobalPosition.DistanceTo(pose.Muzzle) > .00005f) return false;
                }
                return true;
            }
            if (TrialAllyVisual.SelectLod(0,79) != 1 || TrialAllyVisual.SelectLod(1,86) != 1 ||
                TrialAllyVisual.SelectLod(1,93) != 0 || TrialAllyVisual.SelectLod(0,86) != 0)
                throw new InvalidOperationException("LOD hysteresis collapsed into a single threshold.");
            AdvanceTrial(1100000);
            foreach (bool small in new[] { false, true, false })
            {
                _compact = small;
                GetWindow().Size = small ? new Vector2I(1000,320) : new Vector2I(1160,880);
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                ResizeViewport();
                Present(0);
                RequireFraming();
                if (combat.TimeUs != snapshot.Encounter!.TimeUs ||
                    !Frozen() ||
                    _allies.Any(a => a!.Lod != (small ? 1 : 0)))
                    throw new InvalidOperationException($"Pause or LOD changed action pose, anchors or clock at {_viewport.Size}: " +
                        string.Join(", ", _allies.Select(a => $"LOD{a!.Lod} {a.CoveragePixels:0.0}px")));
                await Capture(small ? "ally-windup-lod1" : "ally-windup-lod0");
            }
            _compact = compact;
            GetWindow().Size = window;
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            ResizeViewport();
            var whole = snapshot.Encounter!.Checkpoint();
            var split = snapshot.Encounter.Checkpoint();
            whole.Advance(2500000);
            long span = action.ImpactUs - split.TimeUs;
            split.Advance(span - 1);
            if (split.Impacts.Any(i => i.Source == 0)) throw new InvalidOperationException("Guard damage before impact.");
            int before = split.Hp(TrialEncounter.Sentry);
            split.Advance(1);
            if (split.Impacts.Count(i => i.Source == 0 && i.AtUs == action.ImpactUs &&
                i.Before == before && i.After == before - 22) != 1)
                throw new InvalidOperationException("Guard impact was missing or duplicated.");
            split = TrialEncounter.Restore(split.Checkpoint());
            split.Advance(2500000 - span);
            if (whole.Fingerprint != split.Fingerprint)
                throw new InvalidOperationException("Partition and restore changed encounter results.");
            RestoreState(snapshot);
            Present(0);
            if (!Frozen())
                throw new InvalidOperationException("Restore didn't recover the sampled skeleton and anchors.");
            RequireFraming();
            await Capture("ally-windup-restored");
            _allyEvidence.Add(new { pauseRestoreReplay = true, lodSwitch = true, action.ImpactUs,
                partitionImpacts = split.Impacts.Count, viewport = _viewport.Size.ToString() });
            _encounterVerified = true;
        }
        catch (Exception error) { Fail(error); }
        finally { _checking = false; }
    }

    private void CheckAllyGeometry(string label)
    {
        if (UsePrimitiveActors || DisplayServer.GetName() == "headless" ||
            !(label == "corridor-checkpoint" || label.StartsWith("ally-"))) return;
        foreach (var ally in _allies)
        {
            var visual = ally!;
            bool corridor = label == "corridor-checkpoint" || label.StartsWith("ally-corridor-");
            var geometry = visual.InspectGeometry(_grid.Map, _camera, _viewport.Size, corridor);
            _allyEvidence.Add(new { label, visual.AssetId, visual.Pose.Clip, visual.Lod, visual.BodyTriangles,
                geometry.floor, geometry.outside, wall = corridor ? geometry.wall : (float?)null, geometry.margin });
            if (geometry.outside > .025f || geometry.margin < TrialGroupCamera.MarginPixels - .01f ||
                visual.Pose.Clip == "death" && geometry.floor < -.01f || corridor && geometry.wall < -.01f)
                throw new InvalidOperationException($"Ally geometry {label}/{visual.AssetId}: {geometry}");
        }
    }

    private void RequireEncounterCoverage()
    {
        var encounter = _encounter!;
        if (!_encounterVerified || !encounter.Won || encounter.Impacts.Select(i => i.Sequence).Distinct().Count() != encounter.Impacts.Count ||
            !encounter.Impacts.Any(i => i.Kind == TrialActionKind.Melee && i.After < i.Before) ||
            !encounter.Impacts.Any(i => i.Kind == TrialActionKind.Ranged && i.After < i.Before))
            throw new InvalidOperationException("Missing authoritative encounter or checkpoint coverage.");
        if (_lethalSentry)
        {
            if (encounter.Hp(0) != 0 || _allies[0]!.Pose.Clip != "death" || !_captures.Contains("ally-death-settled") ||
                encounter.Impacts.Any(i => i.Kind == TrialActionKind.Infusion && i.Target == 0))
                throw new InvalidOperationException("Downed guard did not stay down.");
        }
        else if (!_captures.Contains("ally-shield-brace") || !encounter.Impacts.Any(i => i.After > i.Before) ||
            !encounter.Impacts.Any(i => i.Kind == TrialActionKind.SentryStrike && i.Before - i.After == 14))
            throw new InvalidOperationException("Missing brace, shield mitigation or infusion.");
    }
}
