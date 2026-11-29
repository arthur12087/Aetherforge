using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Aetherforge.Domain;
using Aetherforge.Domain.NavigationTrial;
using Godot;

public partial class ExpeditionSpatialPresentationCheck : Node
{
    private ExpeditionView _view = null!;
    private ExpeditionSimulation Sim => _view.Simulation;
    private ExpeditionStage Stage => _view.Stage;
    private bool Graphical => DisplayServer.GetName() != "headless";
    private string _directory = "";
    private bool _fixtureOnly;
    private readonly List<object> _trace = new();
    private readonly List<(int Id, string Cue, bool Submitted)> _cues = new();
    private readonly List<FrameMeasurement> _frames = new();
    private readonly List<string> _verified = new();
    private readonly List<string> _differences = new();
    private double _restoreMs;
    private object? _continuity;
    private long _wall;

    private sealed record FrameMeasurement(string Phase, int Stage, long AtUs, double CadenceMs,
        double UpdateMs, double AdvanceMs, double CameraMs, double RootCpuMs, double RootGpuMs,
        double StageCpuMs, double StageGpuMs);

    internal void Bind(ExpeditionView view, string directory, bool fixtureOnly)
    { _view = view; _directory = ProjectSettings.GlobalizePath(directory); _fixtureOnly = fixtureOnly; }

    public override async void _Ready()
    {
        string? error = null;
        try
        {
            Directory.CreateDirectory(_directory);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            _view.SpatialAudio.SpatialCueObserved = (id, cue, submitted) => _cues.Add((id, cue, submitted));
            if (Graphical)
            {
                RenderingServer.ViewportSetMeasureRenderTime(GetViewport().GetViewportRid(), true);
                RenderingServer.ViewportSetMeasureRenderTime(Stage.StageViewportRid, true);
            }

            if (!_fixtureOnly) await CheckRoute();
            await CheckFeedback();
            if (Stage.RenderSize == new Vector2I(976, 180))
            {
                await CheckMarchNameplates();
                CheckNaturalEntrada();
            }
            await CheckPoseContinuity();
            Require(_differences.Count == 0, string.Join(" | ", _differences.Take(4)));
            _verified.Add("29-D and 30-B visible throughout all 20 active samples");
        }
        catch (Exception ex)
        {
            error = ex.ToString();
            GD.PrintErr(error);
        }

        var result = new
        {
            passed = error == null, error, verified = _verified, visualDifferences = _differences,
            renderer = Graphical ? RenderingServer.GetVideoAdapterName() : "headless",
            renderingMethod = RenderingServer.GetCurrentRenderingMethod(),
            renderingDriver = RenderingServer.GetCurrentRenderingDriverName(),
            cpu = OS.GetProcessorName(), platform = OS.GetVersion(), uiScale = BrassUi.Scale,
            root = SizeOf(GetWindow().Size), stage = SizeOf(Stage.RenderSize),
            requestedCadenceUs = Graphical ? 100_000 : 50_000,
            restoreMs = _restoreMs, poseContinuity = _continuity,
            all = Metrics(_frames), navigation = Metrics(_frames.Where(f => f.Phase == "March")),
            combat = Metrics(_frames.Where(f => f.Phase == "Combat")),
            frames = _frames, trace = _trace
        };
        File.WriteAllText(Path.Combine(_directory, "presentation.json"),
            JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        GD.Print($"SPATIAL PRESENTATION {(error == null ? "PASS" : "FAIL")} checks={_verified.Count} visual-differences={_differences.Count} stage={Stage.RenderSize}");
        GetTree().Quit(error == null ? 0 : 1);
    }

    private async Task CheckRoute()
    {
        var first = Step(0, "start");
        ulong attempt = (ulong)first.View.AttemptId;
        var encounters = new HashSet<long>();
        var stageNames = new List<string>();
        int maxImpacts = 0, cursor = first.Cursor;
        bool capturedPause = false, capturedHeal = false;
        for (int i = 0; i < 2600 && !Sim.IsTerminal; i++)
        {
            if (Graphical || i % 30 == 0) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            var frame = Step(Graphical ? .1 : .05, null, measure: true);
            Require(frame.Confirmed.Select(e => e.Id).SequenceEqual(Enumerable.Range(cursor + 1, frame.Confirmed.Count)),
                "Contiguous ordered route events");
            cursor = frame.Cursor;
            foreach (var e in frame.Confirmed.Where(e => e.Kind == "EncounterStarted"))
            {
                encounters.Add(e.Spatial!.EncounterId);
                stageNames.Add(Sim.StageName);
                await Capture($"stage-{frame.View.StageIndex + 1}");
            }
            int impacts = frame.Confirmed.Count(e => e.Kind == "ActionResolved");
            maxImpacts = Math.Max(maxImpacts, impacts);
            if (impacts >= 2 && !capturedPause)
            {
                capturedPause = true;
                var checkpoint = _view.Presentation.Capture();
                var expected = StateKey(frame.View);
                var currentPose = Stage.PresentedPosition(0);
                var numberIds = Stage.Hud.SpatialNumbers().Select(n => n.Id).ToArray();
                await Capture("impact-batch");
                Sim.Paused = true;
                var paused = Step(1.2, "paused");
                Require(paused.VisualUs == frame.VisualUs && Stage.PresentedPosition(0) == currentPose &&
                    Stage.Hud.SpatialNumbers().Select(n => n.Id).SequenceEqual(numberIds),
                    "Pause freezes camera clock, pose and active feedback");
                Restore(checkpoint);
                Require(StateKey(Sim.ReadView()) == expected && Stage.PresentedPosition(0) == currentPose && _cues.Count == 0,
                    "Restore rebuilds snapshot without audio");
                Require(Step(1, "minimized", hidden: true).VisualUs == frame.VisualUs &&
                    Step(1, "return").VisualUs == frame.VisualUs, "Suspension and first return frame drop absent wall time");
                cursor = frame.Cursor;
                await Capture("paused-restored");
            }
            if (!capturedHeal && frame.Feedback.Any(e => e.Kind == "heal" ||
                e.Spatial?.Action?.Profile == ExpeditionActionProfile.Infusion && e.Spatial.EffectiveAmount > 0))
            {
                capturedHeal = true;
                await Capture("natural-heal");
            }
        }

        Check(encounters.Count == 5 && Sim.Victories == 5 && Sim.Phase == ExpeditionPhase.Complete,
            "Actual UI route passes five generations: " + string.Join(", ", stageNames));
        Check(maxImpacts >= 2 && capturedPause, "Multiple authoritative impacts in one advance");
        Check(capturedHeal, "Natural healing in the route");
        var terminal = Sim.ReadView();
        var receipts = Sim.Rewards.Receipts.ToArray();
        Check(receipts.Length == 5 && receipts.Select(r => (r.AttemptId, r.StageIndex)).Distinct().Count() == 5 &&
            terminal.Components == 1 && terminal.Spatial!.ResultAcknowledged && _view.PresentedStageEvent.Contains("5/5"),
            "Terminal UI, acknowledgement and exactly one credit per stage");
        _trace.Add(new { label = "rewards", receipts, terminal.Spatial!.TerminalResult, terminal.Coins, terminal.Components });
        await Capture("victory-result");
        var resultCheckpoint = _view.Presentation.Capture();
        var tail = Step(.7, "visual-tail");
        Sim.Paused = true;
        var pausedTail = Step(2, "terminal-pause");
        Require(tail.VisualUs == terminal.Spatial!.SimulationUs + 700_000 && pausedTail.VisualUs == tail.VisualUs &&
            pausedTail.View.Spatial!.ContinuationUs == 700_000, "Visual tail and pause of continuation");
        Restore(resultCheckpoint);
        var tick = Step(3.999999, "continuation-last-microsecond");
        Require(tick.View.Spatial!.ContinuationUs == 3_999_999 && (ulong)tick.View.AttemptId == attempt &&
            Sim.Rewards.Receipts.Count == 5, "Continuation before 4 seconds does not credit or restart");
        var next = Step(.000001, "continuation-boundary");
        Check((ulong)next.View.AttemptId > attempt && next.Reset && next.Confirmed.Any(e => e.Kind == "AttemptStarted") &&
            next.Cursor < cursor && Sim.Rewards.Receipts.Count == 5, "New attempt at 4 seconds reuses sequence without losing reward state");
    }

    private async Task CheckFeedback()
    {
        // The fixture changes the encounter epoch between samples. Confirmed records
        // still pass through the real event ring, coordinator and three consumers.
        while (Sim.Phase == ExpeditionPhase.March && Sim.Elapsed < 30) Step(.05, null);
        Require(Sim.Phase == ExpeditionPhase.Combat, "Fixture starts from a real first encounter");
        Step(0, "fixture-start");
        var oldIdentity = Stage.EnemyIdentity(3);
        var party = Sim.Party[0];
        party.Health = party.MaxHealth - 36;
        int oldActive = Emit("ActionResolved", 1, 3, ExpeditionActionProfile.Gunner, 100, 90);
        party.Health += 36;
        int ally = Emit("ActionResolved", 2, 0, ExpeditionActionProfile.Infusion, party.Health - 36, party.Health);
        var before = Step(0, "29-before");
        Require(Stage.Hud.SpatialNumbers().Any(n => n.Id == oldActive && n.Identity == oldIdentity) &&
            Stage.Hud.SpatialNumbers().Any(n => n.Id == ally) && Stage.AllyEffects > 0, "29 prerequisite: old enemy and ally feedback active");
        await Capture("29-before");
        int pending = Emit("ActionResolved", 1, 3, ExpeditionActionProfile.Gunner, 90, 80);
        var state = Field(typeof(ExpeditionSimulation), "_spatial").GetValue(Sim)!;
        Field(state.GetType(), "EncounterId").SetValue(state, before.Encounter + 1);
        int shot = Emit("ActionReleased", 1, 3, ExpeditionActionProfile.Gunner, 100, 100);
        int fresh = Emit("ActionResolved", 1, 3, ExpeditionActionProfile.Gunner, 100, 90, shot);
        int cancelled = Emit("ActionCancelled", 3, 0, ExpeditionActionProfile.Drone, party.Health, party.Health);
        int kill = Emit("ActionResolved", 0, 4, ExpeditionActionProfile.Guard, 1, 0);
        var after = Step(0, "29-after-first-sample");
        Require(after.Confirmed.Select(e => e.Id).SequenceEqual(new[] { pending, shot, fresh, cancelled, kill }),
            "Same-time authored order survives in full");
        Check(after.Feedback.All(e => e.Id != pending) && Stage.EnemyIdentity(3) != oldIdentity &&
            Stage.Hud.SpatialNumbers().All(n => n.Id != oldActive && n.Id != pending), "29-A stale active and pending enemy records excluded");
        Check(after.Feedback.Select(e => e.Id).SequenceEqual(new[] { shot, fresh, kill }) &&
            Stage.Hud.SpatialNumbers().Count(n => n.Id == fresh && n.Identity == Stage.EnemyIdentity(3)) == 1 &&
            _cues.Count(c => c.Id == fresh && c.Cue == "metal") == 1 && _cues.Count(c => c.Id == shot && c.Cue == "rifle") == 1 && _cues.All(c => c.Id != cancelled),
            "29-B fresh hurt/kill before first sample; cancelled shot supplies no cue");
        Check(Stage.Hud.SpatialNumbers().Count(n => n.Id == ally) == 1 && Stage.AllyEffects > 0 &&
            after.View.Members[0].Health == party.MaxHealth, "29-C HP, +36 number and ally VFX survive enemy replacement");
        await Capture("29-after");
        var resumed = Step(0, "29-idempotent");
        Check(resumed.Feedback.Count == 0 && _cues.Count == 0, "Re-sampling consumes no cue or effect twice");

        (int Id, int Actor, string Text)[] feedback = [(fresh, 3, "−10"), (kill, 4, "−1"), (ally, 0, "+36")];
        CheckNumberCoverage("30-B frame 0", feedback);
        for (int f = 1; f <= 20; f++)
        {
            // A retained, authored fixture uses the actual lifecycle clock,
            // while the battle decision phase remains outside this short window.
            var frame = Step(.033333, "30-window-" + f);
            if (f < 20) CheckNumberCoverage($"30-B frame {f}", feedback);
            if (f == 9) CheckPausedFeedback("30-B", frame, feedback);
            if (f is 9 or 19) await Capture("30-window-" + f);
        }
        Check(Stage.Hud.SpatialNumbers().All(n => n.Id != fresh && n.Id != kill && n.Id != ally),
            "30-B feedback expires at 650 ms");

        for (int i = 0; i < 300; i++)
            Emit("ActionResolved", 1, 3, ExpeditionActionProfile.Gunner, 100, 90);
        var gap = Step(0, "history-gap");
        Check(gap.Gap && gap.Reset && gap.Confirmed.Count == 0 && _cues.Count == 0 && Stage.Hud.ActiveFeedbackCount == 0,
            "Gap rebuilds current snapshot without historical HUD or audio");
        var session = Sim.SessionId;
        var attempt = Sim.AttemptId;
        Sim.Execute(new RouteCommand(Guid.NewGuid().ToString("N"), session, attempt, RouteAction.RestartRoute));
        while (Sim.Phase == ExpeditionPhase.March && Sim.Elapsed < 30) Step(.05, null);
        await CheckScheduledTie();
        CheckRetreatControl();
    }

    private async Task CheckScheduledTie()
    {
        var state = Field(typeof(ExpeditionSimulation), "_spatial").GetValue(Sim)!;
        var combat = Field(state.GetType(), "Combat").GetValue(state)!;
        var actors = (Array)Field(combat.GetType(), "Actors").GetValue(combat)!;
        object guard = actors.GetValue(0)!, gunner = actors.GetValue(1)!;
        long now = Sim.ReadView().Spatial!.SimulationUs;
        long impact = now + 1;
        var motion = (TrialActor)Field(guard.GetType(), "Motion").GetValue(guard)!;
        motion.Anchor = motion.SafeAnchor = motion.Goal = TrialPoint.M(13m, 19m);
        motion.Route = new List<TrialPoint> { motion.Anchor };
        motion.Index = 1;
        Field(combat.GetType(), "DecisionAt").SetValue(combat, now + 1_000_000);
        Field(combat.GetType(), "MotionUntil").SetValue(combat, now);
        Field(combat.GetType(), "MoveMask").SetValue(combat, 0);
        Field(combat.GetType(), "ActionSequence").SetValue(combat, 2L);
        typeof(ExpeditionEnemy).GetProperty(nameof(ExpeditionEnemy.Health))!.SetValue(Sim.Enemies[0], 10f);
        Commit(guard, NewAction(1, 0, 3, ExpeditionActionProfile.Guard, 500, impact - 240_000));
        Commit(gunner, NewAction(2, 1, 3, ExpeditionActionProfile.Gunner, 50, impact - 120_000));

        var batch = Step(.000001, "scheduled-tie");
        var settled = batch.Confirmed.Where(e => e.Spatial?.AtUs == impact).ToArray();
        Check(settled.Length >= 2 && settled[0].Kind == "ActionResolved" &&
            settled[0].Spatial is { IsLethal: true, EffectiveAmount: 10f } &&
            settled[1].Kind == "ActionCancelled" && settled[1].Spatial?.Reason == "TargetDead" &&
            settled.All(e => e.Kind != "ActionReleased") && _cues.Count == 1 && _cues[0].Cue == "metal",
            "Scheduler tie: first lethal impact cancels due ranged action at the same microsecond");
        int lethal = settled[0].Id;
        (int Id, int Actor, string Text)[] feedback = [(lethal, 3, "−10")];
        CheckNumberCoverage("29-D frame 0", feedback);
        await Capture("scheduled-tie");
        for (int frame = 1; frame <= 20; frame++)
        {
            var sample = Step(.033333, $"29-D-lethal-{frame}");
            if (frame < 20) CheckNumberCoverage($"29-D frame {frame}", feedback);
            if (frame == 9) CheckPausedFeedback("29-D", sample, feedback);
            if (frame is 9 or 19) await Capture($"29-D-lethal-{frame}");
        }
        Check(Stage.Hud.SpatialNumbers().All(n => n.Id != lethal), "29-D lethal −10 sampled and expired on the same 650 ms window");
    }

    private async Task CheckMarchNameplates()
    {
        var checkpoint = _view.Presentation.Capture();
        var camera = (Camera3D)Field(typeof(ExpeditionStage), "_camera").GetValue(Stage)!;
        var party = (ExpeditionActor[])Field(typeof(ExpeditionStage), "_party").GetValue(Stage)!;
        var rigs = party.Select(actor => (TrialAllyVisual)Field(typeof(ExpeditionActor), "_rig").GetValue(actor)!).ToArray();
        var setLod = typeof(TrialAllyVisual).GetMethod("SetLod", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var plates = (Array)Field(typeof(ExpeditionVitals), "_actors").GetValue(Stage.Hud)!;
        // Keep the real 976×180 camera while exercising both mesh levels at the same poses.
        bool prepared = false, marching = false;
        for (int sample = 0; sample <= 20; sample++)
        {
            var frame = Step(sample == 0 ? 0 : .05, null);
            long timeUs = frame.View.Spatial!.SimulationUs;
            Require(rigs.All(rig => rig.Lod == 0 && rig.BodyTriangles >= 15_000),
                "Expedition allies keep the High LOD0 body on the compact camera");
            prepared |= rigs[1].Pose.Clip == "idle";
            marching |= rigs[1].Pose.Clip == "march";
            var healthRows = HealthRows();
            for (int lod = 1; lod >= 0; lod--)
            {
                foreach (var rig in rigs) setLod.Invoke(rig, [lod]);
                Stage.Hud.Refresh();
                Require(healthRows.SequenceEqual(HealthRows()), "LOD changes preserve projected HP and feedback anchors");
                var gunner = ScreenEnvelope(rigs[1]);
                var guard = plates.GetValue(0)!;
                var name = (string)Field(guard.GetType(), "ShownName").GetValue(guard)!;
                var rect = (Rect2)Field(guard.GetType(), "NameRect").GetValue(guard)!;
                var safe = new Rect2(Vector2.One * BrassUi.S(6), Stage.Hud.Size - Vector2.One * BrassUi.S(12));
                bool identified = (name is "Guarda" or "Guarda da Caldeira") && rect.HasArea() && safe.Encloses(rect);
                if (!identified || rect.Intersects(gunner))
                    _differences.Add($"March at {timeUs} us, LOD{lod}: guard name '{name}', {rect}, gunner {gunner}");
                _trace.Add(new { label = "march-nameplate", at = timeUs, lod, clip = rigs[1].Pose.Clip,
                    triangles = timeUs == 600_000 ? rigs[1].BodyTriangles : (int?)null,
                    name, nameRect = RectOf(rect), gunner = RectOf(gunner), identified,
                    overlap = rect.Intersects(gunner) });
                if (timeUs == 600_000)
                    await Capture($"march-nameplate-lod{lod}");
            }
        }
        Require(prepared && marching, "Observe Pistoleiro preparing and marching");
        Restore(checkpoint);
        _verified.Add("March plate preserves Guard identification and clears Pistoleiro at both LODs");

        (Vector2 Anchor, Rect2 Health)[] HealthRows() => plates.Cast<object>().Take(3).Select(plate =>
            ((Vector2)Field(plate.GetType(), "Anchor").GetValue(plate)!,
             (Rect2)Field(plate.GetType(), "Rect").GetValue(plate)!)).ToArray();

        Rect2 ScreenEnvelope(TrialAllyVisual rig)
        {
            var bounds = rig.Root.GetMeta("framing_aabb").AsAabb();
            var first = camera.UnprojectPosition(rig.Root.GlobalTransform * bounds.GetEndpoint(0));
            var envelope = new Rect2(first, Vector2.Zero);
            for (int i = 1; i < 8; i++)
                envelope = envelope.Expand(camera.UnprojectPosition(rig.Root.GlobalTransform * bounds.GetEndpoint(i)));
            return envelope;
        }
    }

    private void CheckNaturalEntrada()
    {
        // CheckFeedback ends with a fresh prepared attempt. Follow its real event schedule at 30 updates/s.
        var cases = new[]
        {
            (AtUs: 6_570_000L, Actor: 3, Text: "−33", Amount: 33f),
            (AtUs: 9_070_000L, Actor: 4, Text: "−6", Amount: 6f),
            (AtUs: 11_070_000L, Actor: 0, Text: "+3", Amount: 3f)
        };
        var active = new List<(int Id, int Actor, string Text, long AtUs)>();
        int expired = 0;
        for (int sample = 0; sample < 375 && expired < cases.Length; sample++)
        {
            var frame = Step(1.0 / 30, null);
            foreach (var entry in frame.Confirmed)
            {
                long atUs = CombatPresentationCoordinator.EventUs(entry);
                foreach (var expected in cases)
                {
                    if (atUs != expected.AtUs || entry.Target != expected.Actor) continue;
                    bool matches = expected.Actor == 0
                        ? entry.Kind == "heal" && entry.Amount == expected.Amount && frame.View.StageIndex == 1
                        : entry.Kind == "ActionResolved" && entry.Spatial is { IsLethal: true } hit && hit.EffectiveAmount == expected.Amount;
                    if (!matches) continue;
                    active.Add((entry.Id, expected.Actor, expected.Text, atUs));
                    CheckPausedFeedback($"Entrada {expected.Text}", frame, [(entry.Id, expected.Actor, expected.Text)]);
                }
            }

            if (active.Count == 0) continue;
            Trace(frame, "natural-entrada-" + sample);
            for (int i = active.Count - 1; i >= 0; i--)
            {
                var number = active[i];
                if (frame.VisualUs - number.AtUs < 650_000)
                {
                    CheckNumberCoverage($"Entrada natural frame {sample}", [(number.Id, number.Actor, number.Text)]);
                    continue;
                }
                Require(Stage.Hud.SpatialNumbers().All(n => n.Id != number.Id), $"Natural {number.Text} expires at 650 ms");
                active.RemoveAt(i);
                expired++;
            }
        }
        Check(expired == cases.Length, "Natural Entrada at 976×180 sampled both lethal hits and the rest heal until expiration");
    }

    /// <summary>
    /// Dense 60 Hz pass over a fresh attempt (march, first fights, returns to rest).
    /// Every bone of each ally is sampled per frame in skeleton space, so travel and
    /// heading are excluded. A clip change is any change of the presented clip or
    /// cue. A pose jump is the change frame moving a bone further than the clips
    /// themselves do (99th percentile of frames outside crossfades); crossfade
    /// frames, which also carry the new clip's own motion, may not exceed the
    /// fastest in-clip frame. Uses only Pose and the skeleton, so the same pass
    /// also measures builds without crossfades.
    /// </summary>
    private async Task CheckPoseContinuity()
    {
        Sim.Execute(new RouteCommand(Guid.NewGuid().ToString("N"), Sim.SessionId, Sim.AttemptId, RouteAction.RestartRoute));
        var party = (ExpeditionActor[])Field(typeof(ExpeditionStage), "_party").GetValue(Stage)!;
        var rigs = party.Select(actor => (TrialAllyVisual)Field(typeof(ExpeditionActor), "_rig").GetValue(actor)!).ToArray();
        var skeletons = rigs.Select(rig => (Skeleton3D)Field(typeof(TrialAllyVisual), "_skeleton").GetValue(rig)!).ToArray();
        Vector3[] Joints(int a) => Enumerable.Range(0, skeletons[a].GetBoneCount())
            .Select(bone => skeletons[a].GetBoneGlobalPose(bone).Origin).ToArray();
        var previous = new Vector3[rigs.Length][];
        var poses = rigs.Select(rig => rig.Pose).ToArray();
        var open = new int[rigs.Length];
        Array.Fill(open, -1);
        var other = new List<double>();
        var changes = new List<(int Ally, string From, string To, double First, double Window, long AtUs)>();
        for (int i = 0; i < 60 * 45; i++)
        {
            if (i % 120 == 0) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            var frame = Step(1.0 / 60, null);
            for (int a = 0; a < rigs.Length; a++)
            {
                var joints = Joints(a);
                var pose = rigs[a].Pose;
                bool reset = frame.Reset || previous[a] == null;
                double step = reset ? 0 : joints.Zip(previous[a]!, (x, y) => (double)x.DistanceTo(y)).Max();
                if (reset) open[a] = -1;
                else if (pose.Clip != poses[a].Clip || pose.Cue != poses[a].Cue)
                {
                    changes.Add((a, poses[a].Clip, pose.Clip, step, step, frame.View.Spatial!.SimulationUs));
                    open[a] = changes.Count - 1;
                }
                else if (open[a] >= 0 && pose.BlendFrom != null)
                    changes[open[a]] = changes[open[a]] with { Window = Math.Max(changes[open[a]].Window, step) };
                else
                {
                    open[a] = -1;
                    other.Add(step);
                }
                previous[a] = joints;
                poses[a] = pose;
            }
        }
        var sorted = other.Order().ToArray();
        double p99 = sorted[(int)Math.Ceiling(sorted.Length * .99) - 1];
        var worst = changes.OrderByDescending(c => c.Window).FirstOrDefault();
        double Percentile(IEnumerable<double> values, double q)
        {
            var data = values.Order().ToArray();
            return data.Length == 0 ? 0 : data[(int)Math.Ceiling(data.Length * q) - 1];
        }
        _continuity = new
        {
            frames = 60 * 45, hz = 60, clipP99M = p99, clipMaxM = sorted[^1], transitions = changes.Count,
            changeFrameP95M = Percentile(changes.Select(c => c.First), .95), changeFrameMaxM = changes.Max(c => c.First),
            windowP95M = Percentile(changes.Select(c => c.Window), .95), windowMaxM = worst.Window,
            worst = new { worst.Ally, worst.From, worst.To, worst.AtUs },
            overP99 = changes.Count(c => c.Window > p99),
            kinds = changes.GroupBy(c => c.From + "->" + c.To).Select(g => new { g.Key, count = g.Count(),
                changeFrameMaxM = g.Max(c => c.First), windowMaxM = g.Max(c => c.Window) }).OrderBy(k => k.Key).ToArray()
        };
        Check(changes.Count >= 20 && changes.Any(c => c.To.StartsWith("attack") || c.To == "cast_heal") &&
            changes.Any(c => c.To == "march") && changes.Any(c => c.To == "idle"),
            $"Pose continuity pass covers march, actions and returns to rest ({changes.Count} clip changes)");
        double firstMax = changes.Max(c => c.First);
        Check(firstMax <= p99 && worst.Window <= sorted[^1], $"No pose jump at clip changes: change frame max {firstMax:0.000} m " +
            $"<= in-clip p99 {p99:0.000} m; crossfade frames max {worst.Window:0.000} m <= in-clip max {sorted[^1]:0.000} m per 60 Hz frame");
    }

    private void CheckPausedFeedback(string label, PresentationBatch frame, (int Id, int Actor, string Text)[] expected)
    {
        var checkpoint = _view.Presentation.Capture();
        Sim.Paused = true;
        var paused = Step(.2, label + " paused");
        Require(paused.VisualUs == frame.VisualUs, label + " pause freezes feedback age");
        CheckNumberCoverage(label + " paused", expected);
        Restore(checkpoint);
        var restored = Step(0, label + " restored");
        Check(restored.VisualUs == frame.VisualUs && _cues.Count == 0, label + " restore preserves age without replaying audio");
        CheckNumberCoverage(label + " restored", expected);
    }

    private void CheckNumberCoverage(string sample, (int Id, int Actor, string Text)[] expected)
    {
        var numbers = Stage.Hud.SpatialNumbers().ToArray();
        foreach (var target in expected)
        {
            var number = numbers.SingleOrDefault(n => n.Id == target.Id);
            var safe = new Rect2(Vector2.One * BrassUi.S(6), Stage.Hud.Size - Vector2.One * BrassUi.S(12));
            bool visible = number.Actor == target.Actor && number.Identity != 0 &&
                number.Identity == Stage.EnemyIdentity(target.Actor) && number.Text == target.Text &&
                number.Visible && number.Rect.HasArea() && safe.Encloses(number.Rect) &&
                number.Placement is not ("no-safe-space" or "ambiguous-target") &&
                numbers.All(other => other.Id == number.Id || !other.Visible || !number.Rect.Intersects(other.Rect));
            if (!visible)
                _differences.Add($"{sample}: {target.Text} for actor {target.Actor} (event {target.Id}): {number.Placement ?? "missing"}");
        }
    }

    private void CheckRetreatControl()
    {
        long attempt = Sim.AttemptId;
        int count = Sim.Rewards.Receipts.Count;
        Sim.Execute(new RouteCommand(Guid.NewGuid().ToString("N"), Sim.SessionId, attempt, RouteAction.Retreat));
        var retreated = Step(0, "retreat-result");
        Require(retreated.View.Phase == ExpeditionPhase.Retreated, "Retreat publishes its terminal state");
        var pauseButtons = (List<Button>)Field(typeof(ExpeditionView), "_pauseButtons").GetValue(_view)!;
        pauseButtons[0].EmitSignal(BaseButton.SignalName.Pressed);
        var next = Step(0, "retreat-restart");
        Check(next.View.AttemptId > attempt && next.View.Phase == ExpeditionPhase.March &&
            Sim.Rewards.Receipts.Count == count, "Restart control returns from retreat with the original receipts");
    }

    private static void Commit(object actor, ExpeditionSpatialAction action)
    {
        Field(actor.GetType(), "Action").SetValue(actor, action);
        Field(actor.GetType(), "Settled").SetValue(actor, false);
        Field(actor.GetType(), "Ready").SetValue(actor, action.NextEligibleUs);
    }

    private static ExpeditionSpatialAction NewAction(long id, int source, int target, ExpeditionActionProfile profile, float power, long at)
    {
        var ctor = typeof(ExpeditionSpatialAction).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
        return (ExpeditionSpatialAction)ctor.Invoke(new object[] { id, source, target, profile, power, at });
    }

    private static FieldInfo Field(Type type, string name) => type.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!;

    private int Emit(string kind, int source, int target, ExpeditionActionProfile profile, float before, float after, int? actionId = null)
    {
        var view = Sim.ReadView();
        var spatial = view.Spatial!;
        long sequence = view.LastEventSequence + 1;
        var action = NewAction((long?)actionId ?? sequence, source, target, profile, 100f, spatial.SimulationUs);
        typeof(ExpeditionSimulation).GetMethod("EmitSpatial", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(Sim, new object?[] { kind, action, kind == "ActionCancelled" ? "SourceDead" : "Applied",
                before, after, 0f, 0f, null });
        return (int)sequence;
    }

    private PresentationBatch Step(double seconds, string? label, bool hidden = false, bool measure = false)
    {
        _cues.Clear();
        long start = Stopwatch.GetTimestamp();
        int calls = _view.Presentation.AdvanceCalls;
        var frame = _view.AdvanceSpatialFrame(seconds, hidden);
        Require(_view.Presentation.AdvanceCalls - calls <= 1, "One or zero AdvanceDetailed calls per update");
        double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (measure)
        {
            var root = GetViewport().GetViewportRid();
            var viewport = Stage.StageViewportRid;
            _frames.Add(new FrameMeasurement(frame.View.Phase.ToString(), frame.View.StageIndex,
                frame.View.Spatial!.SimulationUs, _wall == 0 ? 0 : Stopwatch.GetElapsedTime(_wall, start).TotalMilliseconds,
                elapsed, frame.AdvanceMs, Stage.SpatialCameraMs,
                Graphical ? RenderingServer.ViewportGetMeasuredRenderTimeCpu(root) : 0,
                Graphical ? RenderingServer.ViewportGetMeasuredRenderTimeGpu(root) : 0,
                Graphical ? RenderingServer.ViewportGetMeasuredRenderTimeCpu(viewport) : 0,
                Graphical ? RenderingServer.ViewportGetMeasuredRenderTimeGpu(viewport) : 0));
            _wall = start;
        }
        if (label != null || frame.Confirmed.Count > 0) Trace(frame, label ?? "route");
        return frame;
    }

    private void Trace(PresentationBatch frame, string label)
    {
        var view = frame.View;
        _trace.Add(new
        {
            label, view.SessionId, view.RulesetId, view.Spatial!.MapId, view.Spatial.MapHash, view.AttemptId, frame.Encounter, stage = view.StageIndex, phase = view.Phase.ToString(),
            simulationUs = view.Spatial!.SimulationUs, frame.VisualUs, view.Spatial.ContinuationUs, frame.Cursor,
            frame.Frozen, frame.Reset, frame.Gap, frame.Summarized, stageTitle = _view.PresentedStageTitle,
            hp = view.Members.Select(m => m.Health).ToArray(), allyEffects = Stage.AllyEffects,
            poses = view.Spatial.Actors.Select(a => new { a.Slot, x = a.Position.MetresX, z = a.Position.MetresZ,
                a.Heading, action = a.Action?.Id, stage = Stage.PresentedPosition(a.Slot).ToString() }).ToArray(),
            events = frame.Confirmed.Select(e => new { e.Id, e.Kind, at = CombatPresentationCoordinator.EventUs(e),
                encounter = e.Spatial?.EncounterId, action = e.Spatial?.Action?.Id, profile = e.Spatial?.Action?.Profile.ToString(),
                e.Actor, e.Target, e.Amount, before = e.Spatial?.HealthBefore, after = e.Spatial?.HealthAfter,
                effective = e.Spatial?.EffectiveAmount, reason = e.Spatial?.Reason, obstacle = e.Spatial?.ObstacleId,
                sourcePosition = e.Spatial?.SourcePosition?.ToString(), targetPosition = e.Spatial?.TargetPosition?.ToString(),
                contact = e.Spatial?.ContactPosition?.ToString(), due = e.Spatial?.Action?.ImpactAtUs, feedback = frame.Feedback.Contains(e) }).ToArray(),
            cues = _cues.Select(c => new { c.Id, c.Cue, c.Submitted }).ToArray(),
            layout = Layout(frame.VisualUs / 1e6)
        });
    }

    private object Layout(double visualSeconds)
    {
        var hud = Stage.Hud;
        var type = typeof(ExpeditionVitals);
        var occupied = (Rect2[])Field(type, "_occupied").GetValue(hud)!;
        int count = (int)Field(type, "_occupiedCount").GetValue(hud)!;
        return new
        {
            root = SizeOf(GetWindow().Size), stage = SizeOf(Stage.RenderSize), hud.VisibleAllyCount, hud.VisibleNameCount,
            hud.VisibleVitalCount, hud.VisibleHealing, hud.VisibleDamage,
            fontSize = Field(type, "_numberSize").GetValue(hud),
            occupied = occupied.Take(count).Select(RectOf).ToArray(),
            plates = ((Array)Field(type, "_actors").GetValue(hud)!).Cast<object>().Select((p, i) => new
            {
                actor = i, head = RectOf((Rect2)Field(p.GetType(), "Head").GetValue(p)!),
                health = Field(p.GetType(), "Health").GetValue(p),
                vitalRect = RectOf((Rect2)Field(p.GetType(), "Rect").GetValue(p)!),
                nameRect = RectOf((Rect2)Field(p.GetType(), "NameRect").GetValue(p)!),
                name = Field(p.GetType(), "ShownName").GetValue(p),
                identity = Field(p.GetType(), "Identity").GetValue(p),
                visible = Field(p.GetType(), "Visible").GetValue(p)
            }).ToArray(),
            numbers = hud.SpatialNumbers().Select(n => new { n.Id, n.Actor, n.Identity, n.Text, n.Visible,
                rect = RectOf(n.Rect), n.Placement, age = visualSeconds - n.At }).ToArray()
        };
    }

    private void Restore(CombatPresentationCoordinator.Checkpoint checkpoint)
    {
        _cues.Clear();
        long start = Stopwatch.GetTimestamp();
        Require(_view.RestorePresentation(checkpoint), "In-memory restore accepted");
        _restoreMs = Math.Max(_restoreMs, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    private async Task Capture(string name)
    {
        if (!Graphical) return;
        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        var root = GetViewport().GetTexture().GetImage();
        var stage = Stage.GetGlobalRect();
        var region = new Rect2I((Vector2I)stage.Position, (Vector2I)stage.Size);
        Require(new Rect2I(Vector2I.Zero, root.GetSize()).Encloses(region) &&
            region.Size == Stage.RenderSize, "Stage crop is the actual viewport, wholly visible");
        Require(root.SavePng(Path.Combine(_directory, name + "-root.png")) == Error.Ok &&
            root.GetRegion(region).SavePng(Path.Combine(_directory, name + "-stage.png")) == Error.Ok, "Capture saved");
    }

    private static object RectOf(Rect2 rect) => new { x = rect.Position.X, y = rect.Position.Y, w = rect.Size.X, h = rect.Size.Y };
    private static object SizeOf(Vector2I size) => new { width = size.X, height = size.Y };
    private static string StateKey(ExpeditionReadModel view) => JsonSerializer.Serialize(new
    {
        view.AttemptId, view.Spatial!.SimulationUs, view.LastEventSequence, view.RewardSequence,
        hp = view.Members.Select(m => m.Health), action = view.Spatial.Actors.Select(a => a.Action?.Id),
        poses = view.Spatial.Actors.Select(a => a.Position.ToString())
    });

    private void Check(bool condition, string message) { Require(condition, message); _verified.Add(message); }
    private static void Require(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }

    private static object? Metrics(IEnumerable<FrameMeasurement> frames)
    {
        var data = frames.ToArray();
        if (data.Length == 0) return null;
        return new
        {
            count = data.Length, cadence = Stats(data.Select(f => f.CadenceMs)), update = Stats(data.Select(f => f.UpdateMs)),
            advance = Stats(data.Select(f => f.AdvanceMs)), camera = Stats(data.Select(f => f.CameraMs)),
            rootCpu = Stats(data.Select(f => f.RootCpuMs)), rootGpu = Stats(data.Select(f => f.RootGpuMs)),
            stageCpu = Stats(data.Select(f => f.StageCpuMs)), stageGpu = Stats(data.Select(f => f.StageGpuMs))
        };
    }

    private static object Stats(IEnumerable<double> values)
    {
        var data = values.Order().ToArray();
        return new { p95 = data[(int)Math.Ceiling(data.Length * .95) - 1], max = data[^1] };
    }
}
