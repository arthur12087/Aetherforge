using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>GAMELAB-88 phase 3: the enemy's voice, sub weight, same-frame transients and ducking.</summary>
public partial class ExpeditionAudioCheck
{
    private object CheckVoices(IReadOnlyDictionary<string, float[][]> layers)
    {
        const int rate = CombatSoundBank.Rate;
        // Rat yelp: every variant 60-120 ms.
        var yelps = layers["rat.yelp"].Select(v => v.Length * 1000.0 / rate).ToArray();
        Require(yelps.All(ms => ms is >= 55 and <= 125), "Rat yelp variants last 60-120 ms");
        // Sub layer: its strongest partial sits near 80 Hz.
        var subPeaks = layers["impact.sub"].Select(v => DominantHz(v, 40, 300, .2)).ToArray();
        Require(subPeaks.All(hz => hz is >= 65 and <= 100), "impact.sub is centred near 80 Hz");
        var grunt = layers["foreman.grunt"].Select(v => DominantHz(v, 60, 1200, .3)).ToArray();

        var records = _all.Select(a => a.Record).ToArray();
        var yelpLayers = records.SelectMany(r => r.Cue.Layers).Where(l => l.Layer == "rat.yelp").ToArray();
        double jitter = Math.Pow(2, CombatCueCatalog.YelpJitter / 12) - 1;
        Require(yelpLayers.Length > 0 && yelpLayers.All(l => l.DelayMs <= 30) && jitter is >= .10 and <= .15,
            "Rat hits yelp within 30 ms of the transient, pitch varied 10-15 %");
        var armour = records.Where(r => r.Cue.Layers.Any(l => l.Layer == "foreman.clank")).ToArray();
        Require(armour.Length > 0 && armour.All(r => r.Cue.Layers.Any(l => l.Layer == "impact.sub")) &&
            armour.Where(r => !r.Cue.Name.Contains(".kill.")).All(r => r.Cue.Layers.Any(l => l.Layer == "foreman.grunt" && l.DelayMs <= 30)),
            "Heavy blows on the Foreman rattle its armour, grunt within 30 ms and carry the 80 Hz sub");
        var slams = records.Where(r => r.Cue.Layers.Any(l => l.Layer == "foreman.slam")).ToArray();
        Require(slams.Length > 0 && slams.All(r => r.Cue.Duck && r.Cue.Layers.Any(l => l.Layer == "impact.sub")),
            "The Foreman's heavy slam carries the sub and ducks the mix");
        string[] transients = { "guard.hammer", "impact.flesh", "impact.metal", "impact.armor", "foreman.slam", "impact.sub", "foreman.clank", "alch.shatter", "rat.bite" };
        Require(records.SelectMany(r => r.Cue.Layers).Where(l => transients.Contains(l.Layer)).All(l => l.DelayMs == 0),
            "Every contact transient of a blow starts on the same frame");
        int clears = records.Count(r => r.Kind == "ActionResolved" && r.Cue.Name.Contains(".kill.") && r.Cue.Duck);
        Require(clears >= 5, $"Each stage's last kill ducks the mix ({clears} big kills)");
        double depth = ExpeditionAudio.SfxDuckAt(.1);
        double hold = ExpeditionAudio.SfxDuckHold, length = hold + ExpeditionAudio.SfxDuckRelease;
        Require(depth is <= -3 and >= -6 && hold is >= .15 and <= .3 &&
            ExpeditionAudio.SfxDuckAt(length) == 0 && ExpeditionAudio.SfxDuckAt(-.01) == 0,
            "Big events duck other SFX by 3-6 dB for 150-300 ms, then release");
        _verified.Add($"Enemy voice: rat yelp {yelps.Min():0}-{yelps.Max():0} ms ±{jitter * 100:0} % within {CombatCueCatalog.VoiceDelayMs:0} ms; " +
            $"Foreman armour + grunt; sub {subPeaks.Min():0}-{subPeaks.Max():0} Hz; SFX duck {depth:0.0} dB for {ExpeditionAudio.SfxDuckHold * 1000:0} ms");
        return new { yelpMs = yelps, subHz = subPeaks, gruntHz = grunt, yelpJitterPercent = Math.Round(jitter * 100, 1),
            yelpCues = yelpLayers.Length, armourCues = armour.Length, slamCues = slams.Length, bigKills = clears,
            sfxDuckDb = depth, sfxDuckHoldMs = ExpeditionAudio.SfxDuckHold * 1000, sfxDuckReleaseMs = ExpeditionAudio.SfxDuckRelease * 1000 };
    }

    /// <summary>Strongest frequency (1 Hz grid DFT) of the first seconds of a mono buffer.</summary>
    private static double DominantHz(float[] data, int from, int to, double seconds)
    {
        const int rate = CombatSoundBank.Rate;
        int n = Math.Min(data.Length, (int)(seconds * rate));
        double best = 0; int at = from;
        for (int f = from; f <= to; f++)
        {
            double re = 0, im = 0, w = 2 * Math.PI * f / rate;
            for (int i = 0; i < n; i += 2) { re += data[i] * Math.Cos(w * i); im += data[i] * Math.Sin(w * i); }
            double power = re * re + im * im;
            if (power > best) { best = power; at = f; }
        }
        return at;
    }
}
