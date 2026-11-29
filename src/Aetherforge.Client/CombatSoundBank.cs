using System;
using System.Collections.Generic;

/// <summary>
/// Original procedural combat palette. Every layer is synthesized here from oscillators,
/// filtered noise and modal (inharmonic) partials; no sampled third-party material.
/// Pure C# so the bank can be rendered, measured and checked without the engine.
/// </summary>
internal static class CombatSoundBank
{
    internal const int Rate = 44100;
    internal const string AmbientLoop = "amb.boiler";
    private const double Tau = Math.PI * 2;

    internal static IReadOnlyDictionary<string, float[][]> Build()
    {
        var bank = new Dictionary<string, float[][]>(StringComparer.Ordinal);
        void Add(string name, int variants, double peakDb, Func<Rng, float[]> make)
        {
            var list = new float[variants][];
            for (int v = 0; v < variants; v++)
            {
                var rng = new Rng(Hash(name) ^ (uint)(v * 0x9E3779B9));
                list[v] = Finish(make(rng), peakDb);
            }
            bank[name] = list;
        }

        // Guard: hammer swing (anticipation), contact and metallic tail.
        Add("guard.swing", 4, -3, r => Whoosh(r, .26, 380 * r.J(.1), 1900 * r.J(.1), 1.3, .22));
        Add("guard.hammer", 4, -1, r =>
        {
            var b = Buf(.36);
            Thump(b, 0, 96 * r.J(.06), 46, .03, .09, 1);
            Modal(b, 0, r, new[] { 310.0, 742, 1190, 1735, 2410 }, new[] { .18, .12, .09, .06, .04 }, new[] { .5, .35, .3, .2, .12 }, .05);
            Click(b, 0, r, 2200, .006, .6);
            Drive(b, 1.6);
            return b;
        });
        Add("metal.ring", 3, -6, r =>
        {
            var b = Buf(.9);
            Modal(b, 0, r, new[] { 523.0, 1307, 2011, 2888 }, new[] { .5, .35, .25, .18 }, new[] { .4, .3, .22, .14 }, .05);
            return Room(b, .35, .55);
        });
        Add("debris", 3, -6, r =>
        {
            var b = Buf(.55);
            Grains(b, r, 0, .45, 70, 2200, 5200, .006, .5);
            Rumble(b, r, 200, .15, .5);
            return b;
        });

        // Gunner: cock, shot (crack, body, boom), bolt mechanics, casing and hall echo.
        Add("gunner.cock", 4, -4, r =>
        {
            var b = Buf(.13);
            Modal(b, 0, r, new[] { 2400.0, 3900, 6100 }, new[] { .012, .01, .008 }, new[] { .6, .45, .3 }, .06);
            Click(b, 0, r, 3000, .003, .5);
            Modal(b, .052 * r.J(.1), r, new[] { 2050.0, 3300, 5200 }, new[] { .014, .011, .008 }, new[] { .7, .45, .3 }, .06);
            return b;
        });
        Add("gunner.bang", 4, -1, r =>
        {
            var b = Buf(.5);
            var lp = new Biquad();
            double seed = r.J(.15);
            for (int i = 0; i < b.Length; i++)
            {
                double t = i / (double)Rate, n = r.Signed();
                lp.LowPass(600 + 5600 * Math.Exp(-t / (.035 * seed)), .7);
                b[i] += (float)(n * Math.Exp(-t / .004) * 1.0 + lp.Run(n) * Math.Exp(-t / .055) * .9);
            }
            Thump(b, 0, 112 * r.J(.08), 52, .02, .07, .8);
            Drive(b, 2);
            return b;
        });
        Add("gunner.echo", 3, -8, r =>
        {
            var b = Buf(1.1);
            foreach (var (at, g) in new[] { (0.0, 1.0), (.085, .55), (.16, .38), (.27, .22), (.41, .12) })
                NoiseBurst(b, r, at * r.J(.08), 1500, .06, g * .5, true);
            return Room(b, .45, .7);
        });
        Add("gunner.mech", 4, -5, r =>
        {
            var b = Buf(.16);
            NoiseBurst(b, r, 0, 1500, .03, .25, false);
            Modal(b, .0, r, new[] { 1800.0, 2700, 4300 }, new[] { .018, .014, .01 }, new[] { .6, .4, .3 }, .07);
            Modal(b, .07 * r.J(.1), r, new[] { 1650.0, 2550, 4100 }, new[] { .02, .015, .01 }, new[] { .7, .45, .3 }, .07);
            return b;
        });
        Add("gunner.casing", 4, -6, r =>
        {
            var b = Buf(.5);
            double at = 0;
            foreach (double g in new[] { 1, .55, .3, .15 })
            {
                Modal(b, at, r, new[] { 4100.0, 6300, 8900 }, new[] { .05, .035, .025 }, new[] { g, g * .6, g * .35 }, .05);
                at += (.11 - at * .25) * r.J(.12);
            }
            return b;
        });

        // Alchemist: cork and slosh, throw, glass shatter and fizz tail.
        Add("alch.uncork", 4, -4, r =>
        {
            var b = Buf(.32);
            Thump(b, 0, 920 * r.J(.08), 300, .01, .015, .7);
            Click(b, 0, r, 2500, .004, .4);
            var bp = new Biquad(); bp.BandPass(620 * r.J(.1), 1.4);
            double lfo = 8.5 * r.J(.15);
            for (int i = (int)(.04 * Rate); i < b.Length; i++)
            {
                double t = i / (double)Rate;
                b[i] += (float)(bp.Run(r.Signed()) * (.5 + .5 * Math.Sin(Tau * lfo * t)) * Math.Sin(Math.PI * (t - .04) / .28) * .9);
            }
            return b;
        });
        Add("alch.throw", 4, -4, r => Whoosh(r, .2, 1700 * r.J(.1), 600 * r.J(.1), 1.6, .1));
        Add("alch.shatter", 4, -1, r =>
        {
            var b = Buf(.5);
            NoiseBurst(b, r, 0, 3000, .03, .8, true);
            for (int k = 0; k < 16; k++)
                Modal(b, r.Range(0, .045), r, new[] { r.Range(2500, 9000) }, new[] { r.Range(.02, .12) }, new[] { r.Range(.15, .4) }, 0);
            Thump(b, 0, 190 * r.J(.1), 120, .01, .03, .5);
            return b;
        });
        Add("alch.fizz", 3, -8, r =>
        {
            var b = Buf(.75);
            var hp = new Biquad(); hp.HighPass(4000, .7);
            for (int i = 0; i < b.Length; i++)
                b[i] += (float)(hp.Run(r.Signed()) * Math.Exp(-i / (double)Rate / .25) * .3);
            Grains(b, r, 0, .6, 120, 3000, 7000, .002, .35);
            for (int k = 0; k < 9; k++)
                Thump(b, r.Range(.02, .55), r.Range(500, 1200), r.Range(700, 1600), .004, .012, .18);
            return b;
        });

        // Infusion: rising charge and bloom.
        Add("infusion.charge", 4, -4, r =>
        {
            var b = Buf(.42);
            double phase = 0, base0 = 330 * r.J(.04);
            for (int i = 0; i < b.Length; i++)
            {
                double t = i / (double)Rate;
                double f = base0 * Math.Pow(2, t / .4) * (1 + .015 * Math.Sin(Tau * 7 * t));
                phase += Tau * f / Rate;
                double env = Math.Pow(Math.Min(1, t / .36), 1.5) * Fade(t, .42, .04);
                b[i] += (float)((Math.Sin(phase) + .4 * Math.Sin(2 * phase) + .2 * Math.Sin(3 * phase)) * env * .5);
            }
            Grains(b, r, .1, .4, 60, 4000, 9000, .004, .12);
            return b;
        });
        Add("infusion.bloom", 4, -3, r =>
        {
            var b = Buf(1.05);
            double j = r.J(.012);
            foreach (double f in new[] { 523.25, 659.25, 783.99, 1046.5 })
            {
                Bell(b, 0, f * j, .35, .22);
                Bell(b, 0, f * j * 1.004, .3, .1);
            }
            for (int k = 0; k < 10; k++)
                Modal(b, r.Range(0, .5), r, new[] { r.Range(2000, 5000) }, new[] { .03 }, new[] { .12 }, 0);
            return Room(b, .3, .6);
        });

        // Guard shield: raise and block.
        Add("shield.up", 4, -3, r =>
        {
            var b = Buf(.56);
            double phase = 0;
            for (int i = 0; i < b.Length; i++)
            {
                double t = i / (double)Rate, f = 90 * r.J(.04) * (1 + Math.Min(1, t / .3));
                phase += Tau * f / Rate;
                double saw = 0;
                for (int k = 1; k <= 6; k++) saw += Math.Sin(k * phase) / k;
                b[i] += (float)(saw * Math.Min(1, t / .15) * Math.Exp(-Math.Max(0, t - .15) / .18) * .35);
            }
            Fm(b, 0, 1400, 2100, 3, .06, .25);
            Modal(b, .12, r, new[] { 800.0, 1900, 3100 }, new[] { .08, .06, .04 }, new[] { .5, .35, .2 }, .05);
            return b;
        });
        Add("shield.block", 4, -1, r =>
        {
            var b = Buf(.5);
            Modal(b, 0, r, new[] { 1250.0, 2820, 4100, 5600 }, new[] { .25, .18, .12, .08 }, new[] { .55, .4, .3, .18 }, .04);
            Fm(b, 0, 900 * r.J(.06), 1300, 5, .06, .5);
            NoiseBurst(b, r, 0, 1500, .01, .6, true);
            return Room(b, .2, .4);
        });

        // Impacts on bodies and materials.
        Add("impact.flesh", 4, -2, r =>
        {
            var b = Buf(.2);
            Thump(b, 0, 140 * r.J(.08), 68, .02, .05, 1);
            var bp = new Biquad(); bp.BandPass(900 * r.J(.15), .8);
            var cr = new Biquad(); cr.BandPass(2500 * r.J(.15), 1.2);
            for (int i = 0; i < b.Length; i++)
            {
                double t = i / (double)Rate, n = r.Signed();
                b[i] += (float)(bp.Run(n) * Math.Exp(-t / .02) * .9 + cr.Run(n) * Math.Exp(-t / .012) * .5);
            }
            return b;
        });
        Add("impact.metal", 4, -2, r =>
        {
            var b = Buf(.32);
            Modal(b, 0, r, new[] { 620.0, 1480, 2350, 3300 }, new[] { .12, .08, .06, .04 }, new[] { .5, .4, .3, .2 }, .06);
            Click(b, 0, r, 2500, .004, .6);
            return b;
        });
        Add("impact.armor", 4, -1, r =>
        {
            var b = Buf(.52);
            Thump(b, 0, 82 * r.J(.06), 44, .03, .1, .9);
            Modal(b, 0, r, new[] { 210.0, 530, 880, 1340, 1900 }, new[] { .35, .25, .18, .12, .08 }, new[] { .45, .4, .3, .2, .12 }, .05);
            Click(b, 0, r, 1800, .005, .5);
            Drive(b, 1.5);
            return b;
        });
        Add("ally.hurt", 4, -2, r =>
        {
            var b = Buf(.22);
            Thump(b, 0, 112 * r.J(.08), 58, .025, .06, .9);
            NoiseBurst(b, r, 0, 700 * r.J(.15), .03, .6, false);
            return b;
        });

        // Hostile voices and attacks.
        Add("rat.squeak", 4, -5, r =>
        {
            var b = Buf(.16);
            double phase = 0, f0 = 2300 * r.J(.08), f1 = 3300 * r.J(.08), vib = 35 * r.J(.2);
            for (int i = 0; i < b.Length; i++)
            {
                double t = i / (double)Rate, f = (f0 + (f1 - f0) * Math.Min(1, t / .1)) * (1 + .05 * Math.Sin(Tau * vib * t));
                phase += Tau * f / Rate;
                b[i] += (float)((Math.Sin(phase) + .25 * Math.Sin(2 * phase)) * Math.Pow(Math.Sin(Math.PI * Math.Min(1, t / .14)), .8) * .6);
            }
            return b;
        });
        // GAMELAB-88 phase 3, the enemy's voice (all synthesized here, original material).
        // Rat yelp: a short 60-120 ms chirp that enters right after the blow's transient.
        Add("rat.yelp", 4, -4, r =>
        {
            double length = .06 + .06 * r.Unit();
            var b = Buf(length);
            double phase = 0, f0 = 2700 * r.J(.06), f1 = 3700 * r.J(.06), drop = 1900 * r.J(.08);
            for (int i = 0; i < b.Length; i++)
            {
                double t = i / (double)Rate, k = t / length;
                // Up-sweep then a quick fall: a pinched "eek", not a sustained squeak.
                double f = k < .45 ? f0 + (f1 - f0) * (k / .45) : f1 - (f1 - drop) * ((k - .45) / .55);
                phase += Tau * f / Rate;
                double env = Math.Min(1, t / .004) * Math.Pow(1 - k, 1.4);
                b[i] += (float)((Math.Sin(phase) + .35 * Math.Sin(2 * phase) + .12 * Math.Sin(3 * phase)) * env * .6);
            }
            NoiseBurst(b, r, 0, 5200, .006, .25, true);
            return b;
        });
        // Foreman under a heavy blow: loose armour plates rattle, and a low grunt.
        Add("foreman.clank", 3, -2, r =>
        {
            var b = Buf(.42);
            Modal(b, 0, r, new[] { 340.0, 760, 1230, 2050, 2890 }, new[] { .16, .11, .08, .05, .035 }, new[] { .5, .42, .3, .2, .12 }, .06);
            for (int k = 0; k < 4; k++)
            {
                double at = .025 + k * .028 * r.J(.25);
                Modal(b, at, r, new[] { r.Range(900, 1500), r.Range(1900, 2700) }, new[] { .03, .02 }, new[] { .3 * (1 - k * .18), .18 }, .05);
                Click(b, at, r, 2400, .003, .25);
            }
            Drive(b, 1.3);
            return b;
        });
        Add("foreman.grunt", 3, -3, r =>
        {
            var b = Buf(.34);
            double phase = 0, f0 = 96 * r.J(.06), f1 = 74 * r.J(.06);
            var formant = new Biquad(); formant.BandPass(470 * r.J(.08), 2.2);
            var chest = new Biquad(); chest.BandPass(190 * r.J(.08), 1.4);
            for (int i = 0; i < b.Length; i++)
            {
                double t = i / (double)Rate, k = Math.Min(1, t / .3);
                phase += Tau * (f0 + (f1 - f0) * k) / Rate;
                // Rough sawtooth voice with a slow sub-harmonic roughness, shaped into a short "hhrn".
                double saw = 2 * (phase / Tau - Math.Floor(phase / Tau + .5));
                double rough = 1 + .35 * Math.Sin(Tau * 31 * t);
                double env = Math.Min(1, t / .015) * Math.Exp(-t / .14);
                double voice = saw * rough * env + r.Signed() * env * .12;
                b[i] += (float)(formant.Run(voice) * 1.6 + chest.Run(voice) * 1.1);
            }
            Drive(b, 1.8);
            return b;
        });
        // Sub weight around 80 Hz, so heavy blows still read on laptop speakers (with the body's harmonics).
        Add("impact.sub", 3, -1, r =>
        {
            var b = Buf(.36);
            Thump(b, 0, 118 * r.J(.05), 76 * r.J(.04), .028, .085, 1);
            // A touch of second harmonic keeps the pitch audible where 80 Hz itself rolls off.
            Thump(b, 0, 236 * r.J(.05), 152, .02, .035, .22);
            return b;
        });
        Add("rat.bite", 4, -2, r =>
        {
            var b = Buf(.18);
            NoiseBurst(b, r, 0, 1800 * r.J(.12), .015, .8, false);
            NoiseBurst(b, r, .04 * r.J(.15), 2100 * r.J(.12), .012, .6, false);
            Thump(b, 0, 160 * r.J(.1), 90, .01, .03, .6);
            return b;
        });
        Add("enemy.swish", 4, -4, r => Whoosh(r, .2, 900 * r.J(.1), 2200 * r.J(.1), 1.4, .16));
        Add("mech.whir", 4, -5, r =>
        {
            var b = Buf(.28);
            double phase = 0, f0 = 220 * r.J(.08);
            for (int i = 0; i < b.Length; i++)
            {
                double t = i / (double)Rate, f = f0 * (1 + t / .28);
                phase += Tau * f / Rate;
                double sq = Math.Sin(phase) + Math.Sin(3 * phase) / 3 + Math.Sin(5 * phase) / 5;
                b[i] += (float)(sq * Math.Sin(Math.PI * t / .28) * .4);
            }
            return b;
        });
        Add("mech.zap", 4, -3, r =>
        {
            var b = Buf(.3);
            double cp = 0, mp = 0, f0 = 1400 * r.J(.08);
            for (int i = 0; i < b.Length; i++)
            {
                double t = i / (double)Rate, fc = 400 + (f0 - 400) * Math.Exp(-t / .07);
                cp += Tau * fc / Rate; mp += Tau * fc * 1.5 / Rate;
                b[i] += (float)(Math.Sin(cp + 4 * Math.Exp(-t / .06) * Math.Sin(mp)) * Math.Exp(-t / .08) * .7);
            }
            return b;
        });
        Add("foreman.swing", 4, -3, r =>
        {
            var b = Whoosh(r, .42, 250 * r.J(.1), 900 * r.J(.1), 1.2, .38);
            double phase = 0;
            for (int i = 0; i < b.Length; i++)
            {
                double t = i / (double)Rate;
                phase += Tau * 120 * (1 + .03 * r.Signed()) / Rate;
                b[i] += (float)(Math.Sin(phase) * Math.Sin(Math.PI * t / .42) * .15);
            }
            return b;
        });
        Add("foreman.windup", 3, -2, r =>
        {
            var b = Buf(.95);
            var bp = new Biquad();
            double drone = 0, whistle = 0;
            for (int i = 0; i < b.Length; i++)
            {
                double t = i / (double)Rate, k = Math.Min(1, t / .9);
                if ((i & 31) == 0) bp.BandPass(1500 + 3500 * k * r.J(.05), 1.5);
                double hiss = bp.Run(r.Signed()) * k * k * .9;
                drone += Tau * (55 + 55 * k) / Rate;
                double low = (Math.Sin(drone) + .5 * Math.Sin(2 * drone) + .25 * Math.Sin(3 * drone)) * k * .45;
                whistle += Tau * (1800 + 800 * k) / Rate;
                double wh = t > .5 ? Math.Sin(whistle) * (t - .5) / .4 * .12 : 0;
                b[i] += (float)((hiss + low + wh) * Fade(t, .95, .04));
            }
            return b;
        });
        Add("foreman.slam", 3, -.5, r =>
        {
            var b = Buf(.85);
            Thump(b, 0, 62 * r.J(.05), 31, .05, .2, 1);
            var lp = new Biquad();
            for (int i = 0; i < b.Length; i++)
            {
                double t = i / (double)Rate;
                if ((i & 31) == 0) lp.LowPass(200 + 700 * Math.Exp(-t / .05), .7);
                b[i] += (float)(lp.Run(r.Signed()) * Math.Exp(-t / .08) * 1.2);
            }
            Modal(b, 0, r, new[] { 180.0, 450, 760, 1210, 1830, 2600 }, new[] { .5, .35, .3, .2, .15, .1 }, new[] { .4, .35, .3, .2, .15, .1 }, .04);
            Drive(b, 2.2);
            return b;
        });
        Add("slam.tail", 3, -6, r =>
        {
            var b = Buf(1.4);
            Rumble(b, r, 150, .45, .9);
            Grains(b, r, .02, 1.0, 45, 1200, 4000, .008, .45);
            return Room(b, .4, .75);
        });

        // Falls and deaths.
        Add("body.fall", 4, -2, r =>
        {
            var b = Buf(.45);
            Thump(b, 0, 90 * r.J(.08), 48, .03, .06, 1);
            NoiseBurst(b, r, 0, 400, .04, .5, false);
            double second = .13 * r.J(.15);
            Thump(b, second, 80 * r.J(.08), 45, .03, .05, .55);
            Grains(b, r, .05, .35, 40, 1800, 4500, .006, .35);
            return b;
        });
        Add("death.rat", 4, -4, r =>
        {
            var b = Buf(.4);
            double phase = 0, f0 = 3000 * r.J(.07), vib = 25 * r.J(.2);
            for (int i = 0; i < b.Length; i++)
            {
                double t = i / (double)Rate, f = (f0 - (f0 - 1400) * Math.Min(1, t / .38)) * (1 + .06 * Math.Sin(Tau * vib * t));
                phase += Tau * f / Rate;
                b[i] += (float)((Math.Sin(phase) + .3 * Math.Sin(2 * phase)) * Math.Sin(Math.PI * Math.Min(1, t / .38)) * .55);
            }
            return b;
        });
        Add("death.mech", 4, -3, r =>
        {
            var b = Buf(.72);
            double phase = 0, f0 = 600 * r.J(.08);
            for (int i = 0; i < b.Length; i++)
            {
                double t = i / (double)Rate, f = 80 + (f0 - 80) * Math.Exp(-t / .18);
                phase += Tau * f / Rate;
                double sq = Math.Sin(phase) + Math.Sin(3 * phase) / 3 + Math.Sin(5 * phase) / 5;
                b[i] += (float)(sq * Math.Exp(-t / .4) * .45);
            }
            Grains(b, r, 0, .4, 80, 3000, 8000, .003, .5);
            return b;
        });
        Add("death.foreman", 2, -1, r =>
        {
            var b = Buf(1.65);
            var hp = new Biquad(); hp.HighPass(2000, .7);
            for (int i = 0; i < b.Length; i++)
            {
                double t = i / (double)Rate;
                b[i] += (float)(hp.Run(r.Signed()) * Math.Min(1, t / .02) * Math.Exp(-t / .6) * .5);
            }
            Modal(b, 0, r, new[] { 140.0, 330, 610, 980 }, new[] { .9, .6, .45, .3 }, new[] { .45, .35, .25, .15 }, .04);
            Thump(b, .35 * r.J(.1), 70, 35, .05, .15, 1);
            Grains(b, r, .4, 1.2, 35, 1500, 4500, .008, .4);
            return Room(b, .35, .8);
        });
        Add("ally.down", 3, -3, r =>
        {
            var b = Buf(.82);
            Thump(b, 0, 92 * r.J(.06), 46, .03, .07, 1);
            NoiseBurst(b, r, 0, 450, .05, .4, false);
            Bell(b, .12, 440, .2, .18);
            Bell(b, .3, 330, .3, .2);
            return b;
        });

        // March.
        Add("step", 6, -3, r =>
        {
            var b = Buf(.1);
            Thump(b, 0, 122 * r.J(.1), 78, .01, .02, .9);
            NoiseBurst(b, r, 0, 2000 * r.J(.2), .015, .45, false);
            Modal(b, .004, r, new[] { 3200.0 * r.J(.1) }, new[] { .012 }, new[] { .18 }, 0);
            return b;
        });

        // UI stings.
        Add("ui.victory", 2, -3, r =>
        {
            var b = Buf(1.05);
            double[] notes = { 392, 523.25, 659.25, 783.99 };
            for (int k = 0; k < notes.Length; k++)
                Brass(b, k * .09, notes[k] * r.J(.004), k == notes.Length - 1 ? .7 : .12, .35);
            return Room(b, .25, .55);
        });
        Add("ui.coins", 3, -5, r =>
        {
            var b = Buf(.62);
            for (int k = 0; k < 6; k++)
            {
                double ratio = r.Range(.9, 1.15);
                Modal(b, r.Range(0, .35), r, new[] { 3200 * ratio, 4300 * ratio, 6100 * ratio }, new[] { r.Range(.06, .12), .05, .03 }, new[] { .5, .3, .18 }, 0);
            }
            return b;
        });
        Add("ui.complete", 1, -3, r =>
        {
            var b = Buf(1.7);
            double[] notes = { 523.25, 659.25, 783.99, 1046.5 };
            for (int k = 0; k < notes.Length; k++) Brass(b, k * .11, notes[k], .12, .3);
            foreach (double f in new[] { 523.25, 659.25, 783.99, 1046.5 }) Brass(b, .5, f, .85, .22);
            return Room(b, .3, .7);
        });
        Add("ui.defeat", 1, -4, r =>
        {
            var b = Buf(1.35);
            double[] notes = { 392, 349.23, 311.13, 261.63 };
            for (int k = 0; k < notes.Length; k++) Bell(b, k * .22, notes[k], k == 3 ? .5 : .25, .3);
            return Room(b, .3, .6);
        });

        bank[AmbientLoop] = new[] { Finish(Loop(new Rng(Hash(AmbientLoop))), -6, fade: false) };
        return bank;
    }

    // ---- Instruments ------------------------------------------------------------------

    private static float[] Whoosh(Rng r, double seconds, double from, double to, double q, double peakAt)
    {
        var b = Buf(seconds);
        var bp = new Biquad();
        for (int i = 0; i < b.Length; i++)
        {
            double t = i / (double)Rate, k = Math.Min(1, t / seconds);
            if ((i & 31) == 0) bp.BandPass(from * Math.Pow(to / from, k), q);
            double env = t < peakAt ? Math.Pow(t / peakAt, 2) : Math.Exp(-(t - peakAt) / .025);
            b[i] += (float)(bp.Run(r.Signed()) * env * 1.4);
        }
        return b;
    }

    private static void Thump(float[] b, double at, double from, double to, double sweep, double decay, double gain)
    {
        int start = (int)(at * Rate);
        double phase = 0;
        for (int i = start; i < b.Length; i++)
        {
            double t = (i - start) / (double)Rate;
            if (t > decay * 8) break;
            phase += Tau * (to + (from - to) * Math.Exp(-t / sweep)) / Rate;
            b[i] += (float)(Math.Sin(phase) * Math.Min(1, t / .0015) * Math.Exp(-t / decay) * gain);
        }
    }

    private static void Modal(float[] b, double at, Rng r, double[] freqs, double[] decays, double[] amps, double jitter)
    {
        int start = (int)(at * Rate);
        for (int p = 0; p < freqs.Length; p++)
        {
            double f = freqs[p] * (jitter > 0 ? r.J(jitter) : 1), d = decays[p] * (jitter > 0 ? r.J(.15) : 1);
            double phase = r.Range(0, Tau), step = Tau * f / Rate;
            int end = Math.Min(b.Length, start + (int)(d * 7 * Rate));
            for (int i = start; i < end; i++)
            {
                double t = (i - start) / (double)Rate;
                b[i] += (float)(Math.Sin(phase + step * (i - start)) * Math.Exp(-t / d) * Math.Min(1, t / .0008) * amps[p]);
            }
        }
    }

    private static void Click(float[] b, double at, Rng r, double highPass, double decay, double gain) =>
        NoiseBurst(b, r, at, highPass, decay, gain, true);

    private static void NoiseBurst(float[] b, Rng r, double at, double cutoff, double decay, double gain, bool high)
    {
        var f = new Biquad();
        if (high) f.HighPass(cutoff, .7); else f.LowPass(cutoff, .7);
        int start = (int)(at * Rate), end = Math.Min(b.Length, start + (int)(decay * 8 * Rate));
        for (int i = start; i < end; i++)
            b[i] += (float)(f.Run(r.Signed()) * Math.Exp(-(i - start) / (double)Rate / decay) * gain);
    }

    private static void Grains(float[] b, Rng r, double from, double to, double density, double lo, double hi, double decay, double gain)
    {
        int count = (int)((to - from) * density);
        for (int k = 0; k < count; k++)
        {
            double at = from + (to - from) * Math.Pow(r.Range(0, 1), 1.6);
            double fade = 1 - (at - from) / (to - from);
            Modal(b, at, r, new[] { r.Range(lo, hi) }, new[] { decay }, new[] { gain * fade * r.Range(.4, 1) }, 0);
        }
    }

    private static void Rumble(float[] b, Rng r, double cutoff, double decay, double gain)
    {
        var lp = new Biquad(); lp.LowPass(cutoff, .7);
        for (int i = 0; i < b.Length; i++)
            b[i] += (float)(lp.Run(r.Signed()) * Math.Exp(-i / (double)Rate / decay) * gain * 2.5);
    }

    private static void Fm(float[] b, double at, double carrier, double modulator, double index, double decay, double gain)
    {
        int start = (int)(at * Rate), end = Math.Min(b.Length, start + (int)(decay * 8 * Rate));
        for (int i = start; i < end; i++)
        {
            double t = (i - start) / (double)Rate;
            b[i] += (float)(Math.Sin(Tau * carrier * t + index * Math.Exp(-t / decay) * Math.Sin(Tau * modulator * t)) * Math.Exp(-t / decay) * gain);
        }
    }

    private static void Bell(float[] b, double at, double f, double decay, double gain)
    {
        int start = (int)(at * Rate), end = Math.Min(b.Length, start + (int)(decay * 7 * Rate));
        for (int i = start; i < end; i++)
        {
            double t = (i - start) / (double)Rate;
            double env = Math.Min(1, t / .005) * Math.Exp(-t / decay);
            b[i] += (float)((Math.Sin(Tau * f * t) + .25 * Math.Sin(Tau * f * 2.01 * t) * Math.Exp(-t / (decay * .4))) * env * gain);
        }
    }

    private static void Brass(float[] b, double at, double f, double hold, double gain)
    {
        int start = (int)(at * Rate), end = Math.Min(b.Length, start + (int)((hold + .25) * Rate));
        for (int i = start; i < end; i++)
        {
            double t = (i - start) / (double)Rate;
            double env = Math.Min(1, t / .025) * (t < hold ? .75 + .25 * Math.Exp(-t / .06) : .75 * Math.Exp(-(t - hold) / .07));
            double bright = Math.Min(1, t / .05);
            double s = 0;
            for (int k = 1; k <= 8; k++) s += Math.Sin(Tau * f * k * t * (1 + .0015 * Math.Sin(Tau * 5.5 * t))) / k * Math.Pow(bright, k * .5);
            b[i] += (float)(s * env * gain);
        }
    }

    private static float[] Loop(Rng r)
    {
        const double seconds = 4, cross = .5;
        var b = Buf(seconds + cross);
        var lp = new Biquad(); lp.LowPass(120, .7);
        var hiss = new Biquad(); hiss.BandPass(2400, .9);
        for (int i = 0; i < b.Length; i++)
        {
            double t = i / (double)Rate;
            double hum = Math.Sin(Tau * 50 * t) * .45 + Math.Sin(Tau * 100 * t) * .14 + Math.Sin(Tau * 150 * t) * .05;
            double swell = .8 + .2 * Math.Sin(Tau * .5 * t);
            b[i] = (float)(hum * swell + lp.Run(r.Signed()) * 1.8 + hiss.Run(r.Signed()) * .025);
        }
        int n = (int)(seconds * Rate), x = (int)(cross * Rate);
        var loop = new float[n];
        Array.Copy(b, loop, n);
        for (int i = 0; i < x; i++)
        {
            double k = i / (double)x;
            loop[i] = (float)(loop[i] * Math.Sqrt(k) + b[n + i] * Math.Sqrt(1 - k));
        }
        return loop;
    }

    private static float[] Room(float[] dry, double wet, double size)
    {
        int tail = (int)(size * Rate);
        var o = new float[dry.Length + tail];
        Array.Copy(dry, o, dry.Length);
        int[] combs = { 1557, 1617, 1491, 1422 };
        int[] passes = { 225, 556 };
        var mix = new double[o.Length];
        double feedback = Math.Min(.86, .6 + size * .3);
        foreach (int length in combs)
        {
            var line = new double[length];
            double damp = 0;
            for (int i = 0; i < o.Length; i++)
            {
                double y = line[i % length];
                damp = y * .6 + damp * .4;
                line[i % length] = (i < dry.Length ? dry[i] : 0) + damp * feedback;
                mix[i] += y * .25;
            }
        }
        foreach (int length in passes)
        {
            var line = new double[length];
            for (int i = 0; i < o.Length; i++)
            {
                double buffered = line[i % length], input = mix[i];
                mix[i] = -input + buffered;
                line[i % length] = input + buffered * .5;
            }
        }
        for (int i = 0; i < o.Length; i++) o[i] += (float)(mix[i] * wet);
        return o;
    }

    private static void Drive(float[] b, double amount)
    {
        double norm = Math.Tanh(amount);
        for (int i = 0; i < b.Length; i++) b[i] = (float)(Math.Tanh(b[i] * amount) / norm);
    }

    private static float[] Finish(float[] b, double peakDb, bool fade = true)
    {
        // DC blocker, edge fades, peak normalisation; trailing silence trimmed.
        // Loops skip the stateful blocker so the seam stays continuous (their content is DC-free).
        double x1 = 0, y1 = 0, peak = 0;
        for (int i = 0; fade && i < b.Length; i++)
        {
            double y = b[i] - x1 + .995 * y1;
            x1 = b[i]; y1 = y;
            b[i] = (float)y;
        }
        int last = b.Length - 1;
        while (last > 0 && Math.Abs(b[last]) < 1e-4) last--;
        if (fade && last + 1 < b.Length) Array.Resize(ref b, Math.Max(64, last + 1));
        for (int i = 0; i < b.Length; i++)
        {
            if (fade) b[i] *= (float)(Math.Min(1, i / 24.0) * Math.Min(1, (b.Length - 1 - i) / 256.0));
            if (float.IsNaN(b[i]) || float.IsInfinity(b[i])) b[i] = 0;
            peak = Math.Max(peak, Math.Abs(b[i]));
        }
        if (peak > 0)
        {
            float k = (float)(Math.Pow(10, peakDb / 20) / peak);
            for (int i = 0; i < b.Length; i++) b[i] *= k;
        }
        return b;
    }

    private static float[] Buf(double seconds) => new float[(int)(seconds * Rate)];
    private static double Fade(double t, double length, double tail) => Math.Min(1, Math.Max(0, (length - t) / tail));

    internal static uint Hash(string text)
    {
        uint h = 2166136261;
        foreach (char c in text) { h ^= c; h *= 16777619; }
        return h == 0 ? 1 : h;
    }

    internal sealed class Rng
    {
        private uint _state;
        internal Rng(uint seed) => _state = seed == 0 ? 0x6D2B79F5u : seed;
        internal uint Next() { _state ^= _state << 13; _state ^= _state >> 17; _state ^= _state << 5; return _state; }
        internal double Unit() => (Next() >> 8) / 16777216.0;
        internal double Signed() => Unit() * 2 - 1;
        internal double Range(double lo, double hi) => lo + (hi - lo) * Unit();
        /// <summary>Multiplicative jitter around 1 (for instance, J(.1) is 0.9 to 1.1).</summary>
        internal double J(double amount) => 1 + amount * Signed();
    }

    private sealed class Biquad
    {
        private double _b0, _b1, _b2, _a1, _a2, _x1, _x2, _y1, _y2;
        internal void LowPass(double f, double q) => Set(f, q, 0);
        internal void HighPass(double f, double q) => Set(f, q, 1);
        internal void BandPass(double f, double q) => Set(f, q, 2);

        private void Set(double f, double q, int kind)
        {
            double w = Tau * Math.Min(f, Rate * .45) / Rate, cos = Math.Cos(w), alpha = Math.Sin(w) / (2 * q), a0 = 1 + alpha;
            (_b0, _b1, _b2) = kind switch
            {
                0 => ((1 - cos) / 2, 1 - cos, (1 - cos) / 2),
                1 => ((1 + cos) / 2, -(1 + cos), (1 + cos) / 2),
                _ => (alpha, 0, -alpha)
            };
            _b0 /= a0; _b1 /= a0; _b2 /= a0; _a1 = -2 * cos / a0; _a2 = (1 - alpha) / a0;
        }

        internal double Run(double x)
        {
            double y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
            _x2 = _x1; _x1 = x; _y2 = _y1; _y1 = y;
            return y;
        }
    }
}
