using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Aetherforge.Domain;
using Godot;

/// <summary>
/// Headless audio check: palette integrity, event→cue mapping over the 1× route, no replay on pause,
/// restore, hidden window or restart, cue latency against the authoritative event time, and offline
/// peak/loudness measurement of every cue (WAV renders written for listening).
/// </summary>
public partial class ExpeditionAudioCheck : Node
{
    private const double Frame = 1.0 / 30;
    private ExpeditionView _view = null!;
    private string _directory = "";
    private readonly List<ExpeditionAudio.CueRecord> _records = new();
    private readonly List<(long Attempt, ExpeditionAudio.CueRecord Record)> _all = new();
    private readonly List<string> _verified = new();
    private ExpeditionSimulation Sim => _view.Simulation;

    internal void Bind(ExpeditionView view, string directory)
    { _view = view; _directory = ProjectSettings.GlobalizePath(directory); }

    public override async void _Ready()
    {
        string? error = null;
        object? table = null, route = null, bank = null, voices = null;
        try
        {
            Directory.CreateDirectory(_directory);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            _view.SpatialAudio.CueObserved = r => { _records.Add(r); _all.Add((Sim.AttemptId, r)); };
            bank = CheckBank(out var layers);
            route = CheckRoute();
            voices = CheckVoices(layers);
            table = Measure(layers);
        }
        catch (Exception ex)
        {
            error = ex.ToString();
            GD.PrintErr(error);
        }
        File.WriteAllText(Path.Combine(_directory, "audio.json"), JsonSerializer.Serialize(new
        {
            passed = error == null, error, verified = _verified, bank, route, voices, cues = table
        }, new JsonSerializerOptions { WriteIndented = true }));
        GD.Print($"EXPEDITION AUDIO {(error == null ? "PASS" : "FAIL")} checks={_verified.Count}");
        GetTree().Quit(error == null ? 0 : 1);
    }

    private object CheckBank(out IReadOnlyDictionary<string, float[][]> layers)
    {
        long start = Stopwatch.GetTimestamp();
        layers = CombatSoundBank.Build();
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var again = CombatSoundBank.Build();
        int variants = 0;
        double seconds = 0;
        foreach (var (name, list) in layers)
        {
            Require(list.Length > 0, name + " has variants");
            var hashes = new HashSet<ulong>();
            for (int v = 0; v < list.Length; v++)
            {
                var data = list[v];
                Require(data.Length > 32 && data.All(float.IsFinite), $"{name}[{v}] finite and non-empty");
                Require(data.Max(Math.Abs) <= 1f, $"{name}[{v}] does not clip");
                Require(data.SequenceEqual(again[name][v]), $"{name}[{v}] deterministic");
                hashes.Add(Fingerprint(data));
                variants++; seconds += data.Length / (double)CombatSoundBank.Rate;
            }
            Require(hashes.Count == list.Length, name + " variants are distinct");
        }
        var loop = layers[CombatSoundBank.AmbientLoop][0];
        Require(Math.Abs(loop[^1] - loop[0]) < .02f, "Ambient loop seam is continuous");
        _verified.Add($"Palette: {layers.Count} layers, {variants} distinct deterministic variants, no clipping, seamless ambient loop");
        foreach (var cue in CombatCueCatalog.RareCues())
            foreach (var layer in cue.Layers) Require(layers.ContainsKey(layer.Layer), "Rare cue layer exists: " + layer.Layer);
        return new { layers = layers.Count, variants, seconds = Math.Round(seconds, 2), synthesisMs = Math.Round(ms, 1),
            names = layers.Keys.OrderBy(k => k).ToArray() };
    }

    private object CheckRoute()
    {
        var bankLayers = ExpeditionAudioNames();
        var stageWins = new List<int>();
        bool paused = false, restored = false, hidden = false;
        long firstAttempt = Sim.AttemptId;
        Step(0);
        for (int i = 0; i < 6000 && !Sim.IsTerminal; i++)
        {
            var batch = Step(Frame);
            stageWins.AddRange(batch.Confirmed.Where(e => e.Kind == "StageWon").Select(e => e.Id));
            bool impact = batch.Confirmed.Any(e => e.Kind == "ActionResolved");
            if (impact && !paused && batch.View.StageIndex == 0) { paused = true; CheckPause(); }
            else if (impact && !restored && batch.View.StageIndex == 1) { restored = true; CheckRestore(); }
            else if (impact && !hidden && batch.View.StageIndex == 2) { hidden = true; CheckHidden(); }
        }
        Require(Sim.IsTerminal && Sim.Phase == ExpeditionPhase.Complete, "Route completes at 1×");
        Require(paused && restored && hidden, "Pause, restore and hidden probes ran during combat");
        var routeRecords = _all.Where(r => r.Attempt == firstAttempt).Select(r => r.Record).ToArray();
        CheckUnique("route");
        Require(stageWins.Count == 5 && stageWins.All(id => routeRecords.Count(r => r.EventId == id) == 1),
            "Every stage victory sounds exactly once");
        Require(routeRecords.Count(r => r.Cue.Name == "route.complete") == 1 && routeRecords.Count(r => r.Cue.Name == "stage.victory") == 4,
            "Four stage stings and one route-complete sting");
        foreach (var record in routeRecords)
            foreach (var layer in record.Cue.Layers) Require(bankLayers.Contains(layer.Layer), "Cue layer exists: " + layer.Layer);
        var latencies = routeRecords.Select(r => (r.PresentedUs - r.EventUs) / 1000.0).ToArray();
        Require(latencies.All(l => l >= 0 && l <= Frame * 1000 + .01), "Every cue is submitted within one 1× frame of its authoritative event");
        _verified.Add($"Route 1×: {routeRecords.Length} cues, {routeRecords.Select(r => r.Cue.Name).Distinct().Count()} distinct, latency ≤ {latencies.Max():0.0} ms");

        // Restart: the new attempt may reuse sequence numbers but never replays the previous attempt.
        var view = Sim.ReadView();
        Sim.Execute(new RouteCommand(Guid.NewGuid().ToString("N"), view.SessionId, view.AttemptId, RouteAction.RestartRoute));
        _records.Clear();
        var reset = Step(0);
        Require(reset.Reset && _records.Count == 0, "Restart resets presentation without replaying audio");
        for (int i = 0; i < 900 && Sim.Phase != ExpeditionPhase.Combat; i++) Step(Frame);
        for (int i = 0; i < 120; i++) Step(Frame);
        Require(Sim.AttemptId != firstAttempt && _records.Count > 0, "New attempt produces its own cues");
        CheckUnique("restart");
        _verified.Add("Restart: new attempt cues only, none from the finished attempt");

        return new
        {
            frameMs = Math.Round(Frame * 1000, 3),
            cues = routeRecords.Length,
            latencyMs = new { min = Math.Round(latencies.Min(), 2), mean = Math.Round(latencies.Average(), 2),
                p95 = Math.Round(latencies.OrderBy(x => x).ElementAt((int)(latencies.Length * .95)), 2), max = Math.Round(latencies.Max(), 2) },
            byCue = routeRecords.GroupBy(r => r.Cue.Name).OrderByDescending(g => g.Count())
                .Select(g => new { cue = g.Key, count = g.Count(), kind = g.First().Kind, category = g.First().Cue.Category,
                    layers = g.First().Cue.Layers.Select(l => l.Layer).ToArray(), maxLatencyMs = Math.Round(g.Max(r => (r.PresentedUs - r.EventUs) / 1000.0), 2) }).ToArray(),
            timeline = routeRecords.Select(r => new { r.EventId, r.Kind, cue = r.Cue.Name, atMs = r.EventUs / 1000.0,
                latencyMs = (r.PresentedUs - r.EventUs) / 1000.0 }).ToArray()
        };
    }

    private void CheckPause()
    {
        Sim.Paused = true;
        _records.Clear();
        for (int i = 0; i < 36; i++) Step(Frame);
        Require(_records.Count == 0, "Paused combat submits no cue");
        Sim.Paused = false;
        _verified.Add("Pause: 1.2 s paused in combat with zero cues; resume continues without replay");
    }

    private void CheckRestore()
    {
        var checkpoint = _view.Presentation.Capture();
        _records.Clear();
        for (int i = 0; i < 45; i++) Step(Frame);
        var played = _records.Select(r => r.EventId).ToHashSet();
        Require(played.Count > 0, "Restore probe heard combat after the checkpoint");
        _records.Clear();
        Require(_view.RestorePresentation(checkpoint) && _records.Count == 0, "Restore rebuilds without audio");
        for (int i = 0; i < 45; i++) Step(Frame);
        Require(_records.All(r => !played.Contains(r.EventId)), "Re-simulated events after restore are not heard twice");
        _verified.Add($"Restore: {played.Count} cues heard before restore, 0 replayed after restoring and re-simulating 1.5 s");
    }

    private void CheckHidden()
    {
        _records.Clear();
        for (int i = 0; i < 30; i++) _view.AdvanceSpatialFrame(Frame, hidden: true);
        Require(_records.Count == 0, "Hidden window submits no cue");
        Step(Frame);
        Require(_records.All(r => r.PresentedUs - r.EventUs <= Frame * 1_000_000 + 1), "Return from hidden plays only fresh cues");
        _verified.Add("Hidden: 1 s minimized with zero cues; nothing stale on return");
    }

    private void CheckUnique(string label)
    {
        var duplicates = _all.GroupBy(r => (r.Attempt, r.Record.EventId)).Where(g => g.Count() > 1).Select(g => g.Key).ToArray();
        Require(duplicates.Length == 0, $"{label}: no event cued twice ({string.Join(",", duplicates.Take(5))})");
    }

    private PresentationBatch Step(double seconds) => _view.AdvanceSpatialFrame(seconds);

    private static HashSet<string> ExpeditionAudioNames() => CombatSoundBank.Build().Keys.ToHashSet();

    private object Measure(IReadOnlyDictionary<string, float[][]> layers)
    {
        var cues = new Dictionary<string, CombatCue>();
        foreach (var r in _all.Select(a => a.Record))
            cues.TryAdd(r.Cue.Name, r.Cue);
        foreach (var cue in CombatCueCatalog.RareCues()) cues.TryAdd(cue.Name, cue);
        string folder = Path.Combine(_directory, "cues");
        Directory.CreateDirectory(folder);
        var rows = new List<object>();
        foreach (var cue in cues.Values.OrderBy(c => c.Name))
        {
            var mix = Render(cue, layers);
            WriteWav(Path.Combine(folder, cue.Name + ".wav"), mix);
            double peak = mix.Length == 0 ? 0 : mix.Max(Math.Abs);
            rows.Add(new
            {
                cue = cue.Name, category = cue.Category, duck = cue.Duck,
                bus = cue.Layers.Any(l => l.Bus == SoundBus.Ui) ? "UI" : "SFX",
                layers = cue.Layers.Select(l => $"{l.Layer} {l.Db:0} dB" + (l.DelayMs > 0 ? $" +{l.DelayMs:0} ms" : "") + $" p{l.Priority}").ToArray(),
                peakDbfs = Math.Round(20 * Math.Log10(Math.Max(peak, 1e-9)), 1),
                momentaryLufs = Math.Round(MomentaryMax(mix), 1),
                seconds = Math.Round(mix.Length / (double)CombatSoundBank.Rate, 2)
            });
        }
        var ambient = layers[CombatSoundBank.AmbientLoop][0].Select(s => s * (float)Math.Pow(10, ExpeditionAudio.AmbientDb / 20)).ToArray();
        rows.Add(new { cue = "ambient.boiler (loop)", category = (string?)null, duck = false, bus = "Ambient",
            layers = new[] { $"amb.boiler {ExpeditionAudio.AmbientDb:0} dB, ducking {ExpeditionAudio.DuckDepthDb:0} dB" },
            peakDbfs = Math.Round(20 * Math.Log10(ambient.Max(Math.Abs)), 1), momentaryLufs = Math.Round(MomentaryMax(ambient), 1),
            seconds = Math.Round(ambient.Length / (double)CombatSoundBank.Rate, 2) });
        _verified.Add($"Measured {rows.Count} cues offline; renders in cues/*.wav");
        return rows;
    }

    private static float[] Render(CombatCue cue, IReadOnlyDictionary<string, float[][]> layers)
    {
        int length = 0;
        foreach (var l in cue.Layers)
            length = Math.Max(length, (int)(l.DelayMs / 1000 * CombatSoundBank.Rate) + layers[l.Layer][0].Length);
        var mix = new float[length];
        foreach (var l in cue.Layers)
        {
            var src = layers[l.Layer][0];
            int offset = (int)(l.DelayMs / 1000 * CombatSoundBank.Rate);
            float gain = (float)Math.Pow(10, (l.Db + ExpeditionAudio.TrimDb(l.Bus)) / 20);
            for (int i = 0; i < src.Length; i++) mix[offset + i] += src[i] * gain;
        }
        return mix;
    }

    /// <summary>Max momentary loudness (BS.1770 K-weighting, 400 ms window), mono source played dual-mono.</summary>
    internal static double MomentaryMax(float[] mono)
    {
        const int rate = CombatSoundBank.Rate;
        var k = KWeight(mono);
        int window = rate * 4 / 10, hop = rate / 100;
        double best = 0;
        for (int start = -window + hop; start < k.Length; start += hop)
        {
            double sum = 0;
            for (int i = Math.Max(0, start); i < Math.Min(k.Length, start + window); i++) sum += k[i] * k[i];
            best = Math.Max(best, sum / window);
        }
        return best <= 0 ? -120 : -0.691 + 10 * Math.Log10(2 * best);
    }

    private static double[] KWeight(float[] x)
    {
        // Pre-filter (high shelf) and RLB high-pass for 44.1 kHz, from the BS.1770 reference design.
        var y = new double[x.Length];
        Filter(x.Select(v => (double)v).ToArray(), y, 1.53084123, -2.65097999, 1.16916686, -1.66363795, .71266046);
        var z = new double[x.Length];
        Filter(y, z, 1, -2, 1, -1.98916967, .98919093);
        return z;
    }

    private static void Filter(double[] x, double[] y, double b0, double b1, double b2, double a1, double a2)
    {
        double x1 = 0, x2 = 0, y1 = 0, y2 = 0;
        for (int i = 0; i < x.Length; i++)
        {
            double v = b0 * x[i] + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2;
            x2 = x1; x1 = x[i]; y2 = y1; y1 = v; y[i] = v;
        }
    }

    private static void WriteWav(string path, float[] samples)
    {
        using var w = new BinaryWriter(File.Create(path));
        int bytes = samples.Length * 2;
        w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVE"u8); w.Write("fmt "u8);
        w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(CombatSoundBank.Rate); w.Write(CombatSoundBank.Rate * 2);
        w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write(bytes);
        foreach (float s in samples) w.Write((short)Math.Clamp(Math.Round(s * 32767), -32768, 32767));
    }

    private static ulong Fingerprint(float[] data)
    {
        ulong h = 1469598103934665603;
        foreach (float v in data) { h ^= (ulong)BitConverter.SingleToInt32Bits(v); h *= 1099511628211; }
        return h;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Audio check failed: " + message);
    }
}
