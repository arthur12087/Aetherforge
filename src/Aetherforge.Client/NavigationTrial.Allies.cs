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
    private MeshInstance3D? _sentryHead;
    private readonly TrialImpactPresentation _impacts = new();
    private readonly List<(MeshInstance3D Beam, Label3D Number)> _impactVisuals = new();
    private readonly List<object> _impactTrace = new();
    private Node3D? _impactRoot;
    private long _presentedUs;
    private long _attempt = 1;
    private long _nextAttempt = 1;
    private bool _batchVerified;
    private bool _impactRegression;
    private bool _impactReplay;
    private bool _allyCheck, _lethalSentry, _encounterVerified, _clipFrames;
    private long _clipAt = -50000;
    private int _clipIndex;
    private int _routeFrames;

    private sealed record TrialViewCheckpoint(TrialSimulation Navigation, TrialEncounter? Encounter,
        TrialAllyVisual.Snapshot?[] Allies, (Vector3 focus, float extent, bool bound) Camera, Vector2I Viewport,
        long Attempt, TrialImpactPresentation.Snapshot Impacts);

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
            _encounter = _impactRegression ? TrialEncounter.CreateImpactRegression(_model, _lethalSentry, _attempt)
                : new TrialEncounter(_model, _lethalSentry, _attempt);
            _impacts.Bind(_encounter);
            _routeFrames = _frames.Count;
        }
        long untilShield = 2600000 - _encounter.TimeUs;
        IReadOnlyList<TrialImpact> beforeShield = Array.Empty<TrialImpact>();
        if (_allyCheck && _impactRegression && !_lethalSentry && untilShield > 0 && elapsed >= untilShield)
        {
            beforeShield = _encounter.Advance(untilShield);
            _encounter.TryShield();
            elapsed -= untilShield;
        }
        var batch = _encounter.Advance(elapsed);
        if (beforeShield.Count > 0) _impacts.Consume(beforeShield, _encounter.TimeUs, _allyCheck ? TraceImpact : null);
        if (batch.Count > 0) _impacts.Consume(batch, _encounter.TimeUs, _allyCheck ? TraceImpact : null);
        _impacts.Expire(_encounter.TimeUs);
    }

    private void CreateEncounterVisuals(Node3D world)
    {
        _sentry = new Node3D { Visible = false };
        world.AddChild(_sentry);
        Box(_sentry, new Vector3(0,.35f,0), new Vector3(.7f,.7f,.7f), new Color(.37f,.19f,.14f));
        _sentryHead = new MeshInstance3D { Position = new Vector3(0,.94f,0), Mesh = new BoxMesh { Size = new Vector3(.58f,.48f,.58f) }, MaterialOverride = Material(new Color(.69f,.29f,.17f)) };
        _sentry.AddChild(_sentryHead);
        _impactRoot = new Node3D();
        world.AddChild(_impactRoot);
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
        _impacts.Bind(null);
        if (_impactRoot != null) _impactRoot.Visible = false;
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
        _impactRoot!.Visible = _encounter != null;
        if (_encounter is not { } encounter) return;
        _sentry.Position = WorldPoint(encounter.Post(TrialEncounter.Sentry));
        bool sentryWindup = encounter.Action(TrialEncounter.Sentry) is { } action && encounter.TimeUs < action.ImpactUs;
        bool heavyWindup = sentryWindup && encounter.Action(TrialEncounter.Sentry)!.Value.Kind == TrialActionKind.SentryHeavy;
        _sentry.Scale = heavyWindup ? new Vector3(1.12f, 1.26f, 1.12f) : sentryWindup ? new Vector3(1, 1.12f, 1) : Vector3.One;
        if (_sentryHead?.MaterialOverride is StandardMaterial3D headMat)
            headMat.AlbedoColor = heavyWindup ? new Color(.95f, .42f, .14f) : new Color(.69f, .29f, .17f);
        Span<int> lane = stackalloc int[4];
        lane.Clear();
        for (int i = 0; i < _impacts.Active.Count; i++)
        {
            var impact = _impacts.Active[i];
            var (beam, number) = ImpactVisual(i);
            long age = encounter.TimeUs - impact.AtUs;
            var from = ContactPoint(impact.SourcePosition);
            var to = ContactPoint(impact.TargetPosition);
            var color = impact.Delta > 0 ? new Color(.55f,1,.52f) :
                impact.Delta < 0 ? new Color(1,.66f,.36f) : new Color(.88f,.88f,.88f);
            beam.Visible = impact.Delta != 0 && age <= TrialImpactPresentation.CueUs &&
                from.DistanceSquaredTo(to) > .001f;
            if (beam.Visible)
            {
                var offset = Vector3.Up * (.05f * impact.Source);
                beam.Position = (from + to) / 2 + offset;
                beam.LookAt(to + offset, Vector3.Up);
                beam.Scale = new Vector3(1,1,from.DistanceTo(to));
                ((StandardMaterial3D)beam.MaterialOverride).AlbedoColor = color;
            }
            int slot = lane[impact.Target]++;
            float offsetX = slot % 2 == 0 ? -.86f * (slot / 2) : .86f * ((slot + 1) / 2);
            number.Position = to + Vector3.Up * .59f + _camera.GlobalBasis.X * offsetX;
            number.Modulate = color;
            number.Text = ImpactText(impact);
            number.Visible = true;
        }
        for (int i = _impacts.Active.Count; i < _impactVisuals.Count; i++)
        {
            _impactVisuals[i].Beam.Hide();
            _impactVisuals[i].Number.Hide();
        }
    }

    private static Vector3 ContactPoint(TrialRational position) =>
        new((float)position.MetresX, .94f, (float)position.MetresZ);

    private static string ImpactText(TrialImpact impact) => impact.Delta != 0
        ? $"{impact.Delta:+0;-0} HP" : impact.Outcome switch
        {
            "OutOfRange" => "Fora de alcance",
            "Occluded" => "Sem visão",
            "NoMissingHealth" => "HP cheio",
            _ => impact.Outcome
        };

    private (MeshInstance3D Beam, Label3D Number) ImpactVisual(int index)
    {
        if (index == _impactVisuals.Count)
        {
            var beam = new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(.028f,.028f,1) },
                MaterialOverride = new StandardMaterial3D { ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded } };
            var number = new Label3D { FontSize = 54, PixelSize = .004f, OutlineSize = 10,
                Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, NoDepthTest = true };
            _impactRoot!.AddChild(beam);
            _impactRoot.AddChild(number);
            _impactVisuals.Add((beam, number));
        }
        return _impactVisuals[index];
    }

    private void TraceImpact(TrialImpact impact, string cue) => _impactTrace.Add(new
    {
        result = ImpactEvidence(impact), cue, frame = _frame, presentedAtUs = _encounter!.TimeUs, replay = _impactReplay
    });

    private static object ImpactEvidence(TrialImpact i) => new
    {
        i.Generation,i.Sequence,i.ActionId,i.Source,i.Target,kind=i.Kind.ToString(),i.StartUs,i.DueUs,i.ReleasedUs,
        i.AtUs,i.EndUs,i.Before,i.After,i.Delta,i.Power,i.Prevented,i.Outcome,i.Cancelled,
        sourcePosition=i.SourcePosition.ToString(),targetPosition=i.TargetPosition.ToString(),i.SourceHeading,i.TargetHeading
    };

    private TrialViewCheckpoint CaptureState() => new(_model.Checkpoint(), _encounter?.Checkpoint(),
        _allies.Select(ally => ally?.Checkpoint()).ToArray(), _rig.Checkpoint(), _viewport.Size, _attempt, _impacts.Checkpoint());

    private void RestoreState(TrialViewCheckpoint snapshot)
    {
        _model = TrialSimulation.Restore(snapshot.Navigation, _grid);
        _encounter = snapshot.Encounter is { } encounter ? TrialEncounter.Restore(encounter) : null;
        _impacts.Restore(snapshot.Impacts, _encounter);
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
        combat.TimeUs, combat.ShieldActive, combat.ShieldAtUs, combat.ShieldExpiresUs, combat.ShieldReadyUs,
        shieldOrigin = combat.ShieldOrigin.ToString(), combat.ShieldActivationSequence, combat.LastAutoShieldKey,
        combat.HeavyDueUs, combat.EarliestHeavyImpactUs, combat.ShieldReservedForHeavy, combat.ShieldAtRisk,
        combat.ShieldAvailabilityReason,
        announcedHeavy = combat.AnnouncedHeavy is { } heavy
            ? new { heavy.Id, heavy.Target, heavy.StartUs, heavy.ImpactUs, heavy.EndUs } : null,
        combat.Won, combat.Lost, combat.Hold,
        combat.PeakPostExpansions, combat.TotalPostExpansions, combat.PostTrace,
        impactRegression = _impactRegression,
        combat.NextSupportBasicUs, combat.NextInfusionUs, combat.HealingPatient, combat.HealingSearchUntilUs,
        posts = Enumerable.Range(0,3).Select(id => new { id, position=combat.Position(id).ToString(),
            post=combat.Post(id).ToString(), heading=combat.Heading(id), status=combat.PostStatus(id) }).ToArray(),
        hp = Enumerable.Range(0,4).Select(_impacts.Hp).ToArray(),
        _impacts.Cursor, _impacts.Generation, _impacts.Summarized,
        activeImpacts = _impacts.Active.Select(ImpactEvidence).ToArray(),
        actions = Enumerable.Range(0,4).Select(i => combat.Action(i) is { } action
            ? new { action.Id, kind = action.Kind.ToString(), action.Target, action.StartUs, action.ImpactUs, action.ReleasedUs, action.EndUs,
                phase = combat.ActionWasCancelled(i) ? "cancelled" : combat.TimeUs < action.ImpactUs ? "windup" : "recovery" } : null).ToArray(),
        impacts = combat.Impacts.Select(ImpactEvidence).ToArray(),
        cancellations = combat.Results.Where(i => i.Cancelled).Select(ImpactEvidence).ToArray()
    };

    private static string FormatShieldHud(TrialEncounter combat)
    {
        string heavy = combat.AnnouncedHeavy is { } announced
            ? $" · Pesado→{TrialAllyVisual.Roles[announced.Target]} {announced.ImpactUs / 1e6:0.00}s" : "";
        string origin = combat.ShieldOrigin switch
        {
            TrialShieldOrigin.Manual => "manual",
            TrialShieldOrigin.AutoHeavy => "auto",
            TrialShieldOrigin.AutoEmergency => "emergência",
            _ => ""
        };
        string risk = combat.ShieldAtRisk ? $" · RISCO pesado {combat.EarliestHeavyImpactUs / 1e6:0.00}s descoberto" : "";
        if (combat.ShieldActive)
            return $"{heavy} · Escudo ativo ({origin}, até {combat.ShieldExpiresUs / 1e6:0.00}s){risk}";
        if (combat.ShieldAtUs >= 0 && combat.TimeUs < combat.ShieldReadyUs)
            return $"{heavy} · Escudo recarga {combat.ShieldReadyUs / 1e6:0.00}s{risk}";
        if (combat.ShieldReservedForHeavy)
            return $"{heavy} · Escudo reservado ({combat.EarliestHeavyImpactUs / 1e6:0.00}s)";
        if (combat.Hp(0) == 0)
            return $"{heavy} · Escudo inativo";
        return $"{heavy} · Escudo pronto";
    }

    private void UpdateAllyOverlay()
    {
        if (_encounter is not { } combat) return;
        string status = combat.Hold.Length > 0 ? combat.Hold
            : combat.Won ? "Vitória" : combat.Lost ? "Derrota" : $"Sentinela {_impacts.Hp(3)} HP";
        string shieldHud = _impactRegression ? "" : FormatShieldHud(combat);
        _status.Text = $"Pátio de prova · {status} · {combat.TimeUs/1e6:0.00}s{shieldHud} · F escudo · Espaço pausa · C/R checkpoint\n" +
            string.Join("   ", _allies.Select((ally, id) =>
            {
                var value = ally!;
                string phase = combat.ActionWasCancelled(id) ? " ação cancelada" :
                    combat.Action(id) is { } action ? combat.TimeUs < action.ImpactUs ? " preparação" : " recuperação" : "";
                if (id == 2 && combat.Action(id) is { } support)
                    phase = (support.Kind == TrialActionKind.Infusion ? " infusão" : " ataque") + phase;
                string post = combat.PostStatus(id) switch
                {
                    "PathPending" => " · buscando posto",
                    "NoPath" => " · sem posto",
                    _ => ""
                };
                return $"{TrialAllyVisual.Roles[id]} {_impacts.Hp(id)} HP · {value.Pose.Clip}{phase}{post} · LOD{value.Lod}";
            }));
    }

    private void AppendImpactIndicator()
    {
        if (_encounter is not { } combat) return;
        if (combat.Hold == "NavigationBlocked")
            _indicator.Text += " · Enter tenta liberar os postos";
        if (_impacts.Active.Count > 0)
            _indicator.Text += " · " + string.Join(" · ", _impacts.Active.Select(impact =>
                $"{(impact.Target == TrialEncounter.Sentry ? "Sentinela" : TrialAllyVisual.Roles[impact.Target])} {ImpactText(impact)}"));
        else if (_impacts.Summarized > 0)
            _indicator.Text += $" · {_impacts.Summarized} impactos resumidos";
    }

    private string? EncounterCapture()
    {
        var combat = _encounter!;
        if (combat.Impacts.Count == 0 && _allies.Any(a => a!.Pose.Clip == "march") &&
            !_captures.Contains("ally-post-march")) return "ally-post-march";
        if (_allies[0]!.Pose.Clip == "shield_brace" && !_captures.Contains("ally-shield-brace")) return "ally-shield-brace";
        foreach (var impact in _impacts.Active)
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
        if (_impactRegression && _encounterVerified && !_batchVerified && !_lethalSentry &&
            _encounter!.TimeUs >= 3700000)
        {
            _ = ExerciseImpactBatch();
            return true;
        }
        if (_encounterVerified || _encounter!.Action(0) is not { Kind: TrialActionKind.Melee } action ||
            _encounter.TimeUs >= action.ImpactUs) return false;
        _ = ExerciseEncounter();
        return true;
    }

    private async Task ExerciseImpactBatch()
    {
        _checking = true;
        try
        {
            const long beforeUs = 3799999;
            AdvanceTrial(beforeUs - _encounter!.TimeUs);
            Present(0);
            var before = CaptureState();
            AdvanceTrial(40001);
            Present(0);
            UpdateIndicator();
            UpdateAllyOverlay();
            var pair = _impacts.Active.Where(i => i.AtUs > beforeUs).ToArray();
            if (pair.Length != 2 || pair[0].AtUs != 3800000 || pair[0].Delta != -14 ||
                pair[1].AtUs != 3840000 || pair[1].Delta != -22 ||
                _impacts.Hp(0) != 86 || _impacts.Hp(TrialEncounter.Sentry) != 96 ||
                _impactVisuals.Count(visual => visual.Beam.Visible) != 2 ||
                !_indicator.Text.Contains("Guarda -14 HP") || !_indicator.Text.Contains("Sentinela -22 HP"))
                throw new InvalidOperationException("Both confirmed impacts must present their respective HP and cues.");
            string footer = _indicator.Text;
            UpdateIndicator();
            if (_indicator.Text != footer || footer.Split(" · ").Count(part => part == "Sentinela -26 HP") != 1)
                throw new InvalidOperationException("Impact capture footer was duplicated.");
            var after = CaptureState();
            var whole = _encounter.Fingerprint;
            await Capture("ally-impact-batch-40001us");

            _model.Paused = true;
            AdvanceTrial(980000);
            Present(0);
            if (_encounter.Fingerprint != whole || !_impacts.Active.Contains(pair[0]) || !_impacts.Active.Contains(pair[1]))
                throw new InvalidOperationException("Pause expired impact feedback.");
            RestoreState(after);
            int traces = _impactTrace.Count;
            _impacts.Consume(pair, _encounter.TimeUs, TraceImpact);
            if (_impactTrace.Count != traces || _impacts.Cursor != pair[1].Sequence)
                throw new InvalidOperationException("Restore after impact replayed a consumed cue.");

            _impactReplay = true;
            RestoreState(before);
            AdvanceTrial(1);
            AdvanceTrial(39999);
            AdvanceTrial(1);
            if (_encounter.Fingerprint != whole || !_impacts.Active.SequenceEqual(after.Impacts.Active) ||
                _impacts.Cursor != after.Impacts.Cursor || _impactTrace.Count != traces + 2)
                throw new InvalidOperationException("Partition and restore changed the impact batch.");
            RestoreState(after);
            Present(0);
            RequireFraming();
            VerifyImpactGeneration();
            _allyEvidence.Add(new { impactBatch = true, elapsedUs = 40001, cursor = _impacts.Cursor,
                bothBeams = true, footer, pauseRestoreReplay = true, results = pair.Select(ImpactEvidence).ToArray() });
            _batchVerified = true;
        }
        catch (Exception error) { Fail(error); }
        finally { _impactReplay = false; _checking = false; }
    }

    private void VerifyImpactGeneration()
    {
        var old = new TrialEncounter(_model, generation: _attempt);
        var fresh = new TrialEncounter(_model, generation: _nextAttempt + 1);
        var presentation = new TrialImpactPresentation();
        presentation.Bind(old);
        var oldBatch = old.Advance(640000);
        presentation.Consume(oldBatch, old.TimeUs, null);
        presentation.Bind(fresh);
        var freshBatch = fresh.Advance(640000);
        int cues = 0;
        presentation.Consume(oldBatch, fresh.TimeUs, (_, _) => cues++);
        presentation.Consume(freshBatch, fresh.TimeUs, (_, _) => cues++);
        if (cues != 1 || presentation.Cursor != 1 || presentation.Hp(TrialEncounter.Sentry) != fresh.Hp(TrialEncounter.Sentry) ||
            fresh.Hp(TrialEncounter.Sentry) != fresh.MaxHp(TrialEncounter.Sentry) - 22)
            throw new InvalidOperationException("A fresh generation did not consume its own sequence 1.");

        var slow = new TrialEncounter(_model, generation: fresh.Generation);
        presentation.Bind(slow);
        var expired = slow.Advance(900001);
        presentation.Consume(expired, slow.TimeUs, null);
        if (presentation.Cursor != 1 || presentation.Summarized != 1 || presentation.Active.Count != 0 ||
            presentation.Hp(TrialEncounter.Sentry) != slow.Hp(TrialEncounter.Sentry))
            throw new InvalidOperationException("An expired cue discarded HP or appeared late.");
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
            string? reserveHud = null, riskHud = null;
            if (!_impactRegression && !_lethalSentry)
            {
                UpdateAllyOverlay();
                reserveHud = _status.Text;
                if (!reserveHud.Contains("Escudo reservado"))
                    throw new InvalidOperationException("Trial HUD did not expose heavy shield reservation.");
                if (!_encounter!.ExecuteShield("hud-probe-manual").Accepted)
                    throw new InvalidOperationException("Manual shield should override heavy reservation.");
                UpdateAllyOverlay();
                riskHud = _status.Text;
                if (!riskHud.Contains("RISCO pesado") || !riskHud.Contains("descoberto"))
                    throw new InvalidOperationException("Trial HUD did not expose uncovered heavy risk after manual shield.");
                RestoreState(snapshot);
                UpdateAllyOverlay();
            }
            Present(0);
            if (!Frozen())
                throw new InvalidOperationException("Restore didn't recover the sampled skeleton and anchors.");
            RequireFraming();
            await Capture("ally-windup-restored");
            _allyEvidence.Add(new { pauseRestoreReplay = true, lodSwitch = true, action.ImpactUs,
                partitionImpacts = split.Impacts.Count, viewport = _viewport.Size.ToString(), reserveHud, riskHud });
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
        if (!_encounterVerified || (_impactRegression && !_lethalSentry && !_batchVerified) || !encounter.Won ||
            _impacts.Cursor != encounter.ResultCount ||
            encounter.Results.Select(i => i.ActionId).Distinct().Count() != encounter.ResultCount ||
            !encounter.Impacts.Any(i => i.Kind == TrialActionKind.Melee && i.After < i.Before) ||
            !encounter.Impacts.Any(i => i.Kind == TrialActionKind.Ranged && i.After < i.Before))
            throw new InvalidOperationException("Missing authoritative encounter or checkpoint coverage.");
        if (_lethalSentry)
        {
            long? guardDeath = encounter.Impacts.Where(i => i.Target == 0 && i.After == 0).Select(i => (long?)i.AtUs).FirstOrDefault();
            if (!guardDeath.HasValue || encounter.Hp(0) != 0 || _allies[0]!.Pose.Clip != "death" ||
                !_captures.Contains("ally-death-settled") ||
                encounter.Impacts.Any(i => i.AtUs >= guardDeath.Value && (i.Source == 0 || i.Kind == TrialActionKind.Infusion && i.Target == 0)))
                throw new InvalidOperationException("Downed guard did not stay down.");
        }
        else if (!_captures.Contains("ally-shield-brace") || !encounter.Impacts.Any(i => i.After > i.Before) ||
            !(_impactRegression
                ? encounter.Impacts.Any(i => i.Kind == TrialActionKind.SentryStrike && i.Before - i.After == 14)
                : encounter.Impacts.Any(i => i.Kind == TrialActionKind.SentryHeavy && i.Prevented == 47 && i.Before - i.After == 25) &&
                  encounter.ShieldOrigin == TrialShieldOrigin.AutoHeavy))
            throw new InvalidOperationException("Missing brace, shield mitigation or infusion.");
        if (!_impactRegression && !encounter.Impacts.Any(i => i.Kind == TrialActionKind.AlchemistBasic && i.Delta == -2))
            throw new InvalidOperationException("Missing authoritative alchemist basic attack.");
    }
}
