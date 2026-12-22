using Aetherforge.Domain;
using Godot;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

/// <summary>
/// Layered combat audio: original synthesized palette (<see cref="CombatSoundBank"/>), cue mapping
/// (<see cref="CombatCueCatalog"/>), SFX/ambient/UI buses, prioritized voice pool and light ambient ducking.
/// </summary>
public partial class ExpeditionAudio : Node
{
    internal sealed record CueRecord(int EventId, string Kind, CombatCue Cue, long EventUs, long PresentedUs, bool Submitted);

    internal const string SfxBusName = "CombatSfx", AmbientBusName = "CombatAmbient", UiBusName = "CombatUi";
    internal const float AmbientDb = -26, DuckDepthDb = -7, SfxTrimDb = 3, UiTrimDb = 2;
    /// <summary>Big events (Foreman slam and death, stage-clearing kill) duck the other SFX voices.</summary>
    internal const float SfxDuckDb = -4.5f;
    internal const double SfxDuckHold = .22, SfxDuckRelease = .15;
    /// <summary>Per frame at most three impact sounds; the lowest-priority blows stay silent.</summary>
    internal const int ImpactBudget = 3;
    internal int BudgetedImpacts { get; private set; }
    private const int SfxVoices = 16, UiVoices = 4;
    private const long FreshUs = 250_000, StepCadenceUs = 460_000;
    private const double DuckHold = .28, DuckAttackDbPerSecond = 230, DuckReleaseDbPerSecond = 12;

    private static Task<IReadOnlyDictionary<string, float[][]>>? s_build;
    private static Dictionary<string, AudioStreamWav[]>? s_streams;
    internal static double SynthesisMs { get; private set; }

    private sealed class Voice
    {
        public AudioStreamPlayer Player = null!;
        public int Priority;
        public ulong Serial, Frame;
        public string Layer = "";
        public float BaseDb;
        public bool Ducks;
    }

    private ExpeditionSimulation _simulation = null!;
    private readonly List<Voice> _sfx = new(), _ui = new();
    private readonly List<(double Remaining, CueLayer Layer, uint Seed, bool Ducks)> _pending = new();
    private readonly Dictionary<string, int> _lastVariant = new();
    private readonly long[] _nextStepUs = new long[3];
    private AudioStreamPlayer? _room;
    private int _lastEvent, _sfxBus = -1, _ambientBus = -1, _uiBus = -1;
    private double _lastTime, _nextStep, _duckDb, _duckHold, _sfxDuckAge = double.MaxValue;
    internal double SfxDuckApplied { get; private set; }
    internal int SfxDucks { get; private set; }
    private long _lastPresentedUs;
    private ulong _serial;
    private bool _frozen;
    private uint _attemptSalt;

    public bool Muted { get; private set; }
    internal Action<int, string, bool>? SpatialCueObserved { get; set; }
    internal Action<CueRecord>? CueObserved { get; set; }
    internal int DroppedLayers { get; private set; }
    internal int StolenVoices { get; private set; }
    internal int MergedLayers { get; private set; }
    internal int SubmittedLayers { get; private set; }
    internal double DuckDb => _duckDb;
    internal bool Enabled => _sfx.Count > 0;
    private bool Spatial => _simulation.Ruleset == ExpeditionRuleset.SpatialC2;

    public void Bind(ExpeditionSimulation simulation) => _simulation = simulation;

    public override void _Ready()
    {
        if (DisplayServer.GetName() == "headless") { SetProcess(false); SetProcessUnhandledKeyInput(false); return; }
        _sfxBus = EnsureBus(SfxBusName, limiter: true);
        _ambientBus = EnsureBus(AmbientBusName, limiter: false);
        _uiBus = EnsureBus(UiBusName, limiter: true);
        // Synthesis takes about half a second; keep it off the main thread and once per process.
        s_build ??= Task.Run(() =>
        {
            long start = Stopwatch.GetTimestamp();
            var bank = CombatSoundBank.Build();
            SynthesisMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            return bank;
        });
    }

    private bool FinishSetup()
    {
        if (_sfx.Count > 0) return true;
        if (s_streams == null)
        {
            if (s_build is not { IsCompleted: true }) return false;
            s_streams = new Dictionary<string, AudioStreamWav[]>(StringComparer.Ordinal);
            foreach (var (name, variants) in s_build.Result)
                s_streams[name] = variants.Select(v => ToStream(v, name == CombatSoundBank.AmbientLoop)).ToArray();
        }
        for (int i = 0; i < SfxVoices; i++) _sfx.Add(NewVoice("Sfx" + i, SfxBusName));
        for (int i = 0; i < UiVoices; i++) _ui.Add(NewVoice("Ui" + i, UiBusName));
        _room = new AudioStreamPlayer { Name = "BoilerRoom", Stream = s_streams[CombatSoundBank.AmbientLoop][0], VolumeDb = AmbientDb, Bus = AmbientBusName };
        AddChild(_room); _room.Play();
        ApplyPause();
        GD.Print($"EXPEDITION audio layers={s_streams.Count} synth={SynthesisMs:0}ms latency={AudioServer.GetOutputLatency() * 1000:0.0}ms");
        return true;
    }

    private static int EnsureBus(string name, bool limiter)
    {
        int index = AudioServer.GetBusIndex(name);
        if (index < 0)
        {
            AudioServer.AddBus();
            index = AudioServer.BusCount - 1;
            AudioServer.SetBusName(index, name);
            AudioServer.SetBusSend(index, "Master");
            if (limiter)
            {
                // Sub-bass below 40 Hz is inaudible on laptop speakers and only eats headroom.
                AudioServer.AddBusEffect(index, new AudioEffectHighPassFilter { CutoffHz = 40 });
                AudioServer.AddBusEffect(index, new AudioEffectHardLimiter { CeilingDb = -1.5f, PreGainDb = 0 });
            }
        }
        AudioServer.SetBusVolumeDb(index, 0);
        return index;
    }

    private Voice NewVoice(string name, string bus)
    {
        var player = new AudioStreamPlayer { Name = name, Bus = bus };
        AddChild(player);
        return new Voice { Player = player };
    }

    public override void _Process(double delta)
    {
        if (_simulation == null || !FinishSetup()) return;
        UpdateDuck(delta);
        if (Spatial) { AdvancePending(delta); return; }

        // Legacy (non-spatial) expedition: same palette, driven by the classic event list.
        if (_simulation.Elapsed < _lastTime) { _lastEvent = 0; _nextStep = 0; StopAll(); }
        _lastTime = _simulation.Elapsed;
        _frozen = _simulation.Paused;
        ApplyPause();
        if (_simulation.Paused) return;
        AdvancePending(delta);
        var view = _simulation.ReadView();
        foreach (var e in _simulation.Events)
        {
            if (e.Id <= _lastEvent) continue;
            _lastEvent = e.Id;
            if (Muted || _simulation.Elapsed - e.At > .3) continue;
            if (CombatCueCatalog.Legacy(e, view) is { } cue) Trigger(cue, (uint)e.Id);
        }
        if (_simulation.Phase == ExpeditionPhase.March && _simulation.Elapsed >= _nextStep)
        {
            _nextStep = _simulation.Elapsed + .42;
            if (!Muted) PlayLayer(new CueLayer("step", CombatCueCatalog.StepDb, Priority: 0, PitchJitter: 1), (uint)(_nextStep * 1000));
        }
    }

    internal void Present(PresentationBatch batch, Func<int, bool> shouldPlay)
    {
        var view = batch.View;
        _frozen = batch.Frozen;
        if (batch.Reset)
        {
            StopAll();
            _attemptSalt = CombatSoundBank.Hash(view.SessionId + ":" + view.AttemptId);
        }
        ApplyPause();
        if (batch.Frozen || batch.Rebuilding) return;

        long now = view.Spatial!.SimulationUs;
        if (now < _lastPresentedUs) Array.Clear(_nextStepUs);
        _lastPresentedUs = now;
        bool routeComplete = batch.Confirmed.Any(e => e.Kind == "TerminalResultPublished" &&
            e.Spatial?.Reason == nameof(ExpeditionPhase.Complete));
        var silent = OverBudget(batch.Feedback.Where(e => shouldPlay(e.Id)));
        BudgetedImpacts += silent.Count;
        foreach (var e in batch.Feedback)
            if (shouldPlay(e.Id)) Handle(e, view, now, routeComplete, silent.Contains(e.Id));
        // Stage outcomes are confirmed, not transient feedback; the same freshness and replay rules apply.
        foreach (var e in batch.Confirmed)
        {
            if (e.Kind is not ("StageWon" or "TerminalResultPublished") || !shouldPlay(e.Id)) continue;
            if (e.Spatial is not { } data || data.SessionId != view.SessionId || data.AttemptId != view.AttemptId) continue;
            if (now - data.AtUs > FreshUs) continue;
            Handle(e, view, now, routeComplete);
        }
        Footsteps(view, now);
    }

    /// <summary>
    /// Impacts of one frame beyond <see cref="ImpactBudget"/>, lowest priority first: kills and the
    /// Foreman's slam outrank the hammer, the hammer outranks other blows, then the larger blow wins.
    /// </summary>
    internal static HashSet<int> OverBudget(IEnumerable<ExpeditionEvent> feedback, int budget = ImpactBudget)
    {
        static int Rank(ExpeditionSpatialEvent data) => data.IsLethal || data.Action?.Profile == ExpeditionActionProfile.ForemanHeavy ? 3
            : data.Action?.Profile == ExpeditionActionProfile.Guard ? 2 : 1;
        return feedback.Where(e => e.Kind == "ActionResolved" && e.Spatial is { EffectiveAmount: > 0 } d && d.HealthAfter < d.HealthBefore)
            .OrderByDescending(e => Rank(e.Spatial!)).ThenByDescending(e => e.Spatial!.EffectiveAmount).ThenBy(e => e.Id)
            .Skip(budget).Select(e => e.Id).ToHashSet();
    }

    private void Handle(ExpeditionEvent e, ExpeditionReadModel view, long presentedUs, bool routeComplete, bool silent = false)
    {
        var cue = CombatCueCatalog.Resolve(e, view, routeComplete);
        bool live = !Muted && Enabled && !silent;
        if (cue != null && cue.Layers.Count > 0 && live) Trigger(cue, (uint)e.Id ^ _attemptSalt);
        if (CombatCueCatalog.LegacyCategory(e) is { } category) SpatialCueObserved?.Invoke(e.Id, category, live);
        if (cue != null)
            CueObserved?.Invoke(new CueRecord(e.Id, e.Kind, cue, CombatPresentationCoordinator.EventUs(e),
                presentedUs, live && cue.Layers.Count > 0));
    }

    private void Footsteps(ExpeditionReadModel view, long now)
    {
        bool march = view.Phase == ExpeditionPhase.March;
        if (!march && view.Phase != ExpeditionPhase.Combat) { Array.Clear(_nextStepUs); return; }
        foreach (var actor in view.Spatial!.Actors)
        {
            if (actor.Slot >= 3) continue;
            if (!actor.Moving) { _nextStepUs[actor.Slot] = 0; continue; }
            if (_nextStepUs[actor.Slot] == 0) _nextStepUs[actor.Slot] = now + actor.Slot * 150_000;
            if (now < _nextStepUs[actor.Slot]) continue;
            uint seed = (uint)(now / 1000) ^ (uint)(actor.Slot * 7919) ^ _attemptSalt;
            _nextStepUs[actor.Slot] = now + StepCadenceUs + seed % 40_000;
            if (Muted || !Enabled) continue;
            float db = (march ? CombatCueCatalog.StepDb : CombatCueCatalog.CombatStepDb) + (actor.Slot == 0 ? 1.5f : -actor.Slot);
            PlayLayer(new CueLayer("step", db, Priority: 0, PitchJitter: 1.2f), seed);
        }
    }

    private void Trigger(CombatCue cue, uint seed)
    {
        var rng = new CombatSoundBank.Rng(seed * 2654435761u ^ CombatSoundBank.Hash(cue.Name));
        if (cue.Duck) { _duckHold = DuckHold; _sfxDuckAge = 0; SfxDucks++; }
        foreach (var layer in cue.Layers)
        {
            uint layerSeed = rng.Next();
            // The big event's own leading layers are what the rest makes room for.
            bool ducks = cue.Duck && layer.Priority >= 4;
            if (layer.DelayMs <= 0) PlayLayer(layer, layerSeed, ducks);
            else _pending.Add((layer.DelayMs / 1000.0, layer, layerSeed, ducks));
        }
    }

    /// <summary>SFX duck depth (dB, negative) at a time since the big event: fast attack, hold, release.</summary>
    internal static double SfxDuckAt(double age)
    {
        if (age < 0 || age >= SfxDuckHold + SfxDuckRelease) return 0;
        if (age < .01) return SfxDuckDb * age / .01;
        if (age < SfxDuckHold) return SfxDuckDb;
        return SfxDuckDb * (1 - (age - SfxDuckHold) / SfxDuckRelease);
    }

    private void AdvancePending(double delta)
    {
        if (_frozen || _pending.Count == 0) return;
        for (int i = _pending.Count - 1; i >= 0; i--)
        {
            var item = _pending[i];
            item.Remaining -= delta;
            if (item.Remaining > 0) { _pending[i] = item; continue; }
            _pending.RemoveAt(i);
            if (!Muted) PlayLayer(item.Layer, item.Seed, item.Ducks);
        }
    }

    private void PlayLayer(CueLayer layer, uint seed, bool ducks = false)
    {
        if (s_streams == null || !s_streams.TryGetValue(layer.Layer, out var variants)) return;
        var pool = layer.Bus == SoundBus.Ui ? _ui : _sfx;
        ulong frame = Engine.GetProcessFrames();
        // Identical layers landing on the same frame read as one hit; stacking them only adds level.
        if (pool.Any(v => v.Player.Playing && v.Layer == layer.Layer && v.Frame == frame)) { MergedLayers++; return; }
        var voice = Acquire(pool, layer.Priority);
        if (voice == null) { DroppedLayers++; return; }
        int variant = PickVariant(layer.Layer, variants.Length, seed);
        float semitones = layer.PitchJitter * (float)((seed % 2001) / 1000.0 - 1);
        voice.Player.Stream = variants[variant];
        voice.BaseDb = layer.Db + TrimDb(layer.Bus);
        voice.Ducks = ducks || layer.Bus != SoundBus.Sfx;
        voice.Player.VolumeDb = voice.BaseDb + (voice.Ducks ? 0 : (float)SfxDuckAt(_sfxDuckAge));
        voice.Player.PitchScale = Mathf.Pow(2, semitones / 12f);
        voice.Priority = layer.Priority;
        voice.Serial = ++_serial;
        voice.Frame = frame;
        voice.Layer = layer.Layer;
        voice.Player.Play();
        SubmittedLayers++;
    }

    internal static float TrimDb(SoundBus bus) => bus == SoundBus.Ui ? UiTrimDb : SfxTrimDb;

    private Voice? Acquire(List<Voice> pool, int priority)
    {
        Voice? free = pool.FirstOrDefault(v => !v.Player.Playing);
        if (free != null) return free;
        Voice? victim = null;
        foreach (var v in pool)
            if (v.Priority <= priority && (victim == null || v.Priority < victim.Priority ||
                v.Priority == victim.Priority && v.Serial < victim.Serial)) victim = v;
        if (victim != null) { victim.Player.Stop(); StolenVoices++; }
        return victim;
    }

    private int PickVariant(string layer, int count, uint seed)
    {
        int index = (int)(seed % (uint)count);
        if (count > 1 && _lastVariant.TryGetValue(layer, out int last) && last == index)
            index = (index + 1 + (int)(seed / 7 % (uint)(count - 1))) % count;
        _lastVariant[layer] = index;
        return index;
    }

    private void UpdateDuck(double delta)
    {
        if (!_frozen && _sfxDuckAge < 10) _sfxDuckAge += delta;
        float sfx = (float)SfxDuckAt(_sfxDuckAge);
        SfxDuckApplied = Math.Min(SfxDuckApplied, sfx);
        foreach (var v in _sfx)
            if (v.Player.Playing && !v.Ducks) v.Player.VolumeDb = v.BaseDb + sfx;
        _duckHold = Math.Max(0, _duckHold - delta);
        double target = _duckHold > 0 ? DuckDepthDb : 0;
        _duckDb = target < _duckDb
            ? Math.Max(target, _duckDb - DuckAttackDbPerSecond * delta)
            : Math.Min(target, _duckDb + DuckReleaseDbPerSecond * delta);
        if (_ambientBus >= 0) AudioServer.SetBusVolumeDb(_ambientBus, (float)_duckDb);
    }

    private void ApplyPause()
    {
        bool paused = Muted || _frozen;
        if (_room != null) _room.StreamPaused = paused;
        foreach (var v in _sfx) v.Player.StreamPaused = paused;
        foreach (var v in _ui) v.Player.StreamPaused = paused;
    }

    private void StopAll()
    {
        foreach (var v in _sfx) v.Player.Stop();
        foreach (var v in _ui) v.Player.Stop();
        _pending.Clear();
        Array.Clear(_nextStepUs);
        _duckHold = 0;
        _sfxDuckAge = double.MaxValue;
    }

    public override void _UnhandledKeyInput(InputEvent e)
    {
        if (e is InputEventKey { Pressed: true, Echo: false, Keycode: Key.M })
        {
            Muted = !Muted;
            StopAll();
            foreach (int bus in new[] { _sfxBus, _ambientBus, _uiBus })
                if (bus >= 0) AudioServer.SetBusMute(bus, Muted);
            ApplyPause();
            GD.Print("EXPEDITION audio=" + (Muted ? "muted" : "on"));
            GetViewport().SetInputAsHandled();
        }
    }

    internal static AudioStreamWav ToStream(float[] samples, bool loop)
    {
        var data = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            short value = (short)Math.Clamp(Math.Round(samples[i] * 32767), -32768, 32767);
            data[i * 2] = (byte)(value & 255); data[i * 2 + 1] = (byte)((value >> 8) & 255);
        }
        var stream = new AudioStreamWav { Format = AudioStreamWav.FormatEnum.Format16Bits, MixRate = CombatSoundBank.Rate, Stereo = false, Data = data };
        if (loop) { stream.LoopMode = AudioStreamWav.LoopModeEnum.Forward; stream.LoopBegin = 0; stream.LoopEnd = samples.Length; }
        return stream;
    }
}
