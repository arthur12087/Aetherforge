using System;
using System.Collections.Generic;
using Aetherforge.Domain;

internal enum SoundBus { Sfx, Ambient, Ui }

/// <summary>One sample layer of a cue: level, start offset after the authoritative event, bus and voice priority.</summary>
internal readonly record struct CueLayer(string Layer, float Db, float DelayMs = 0, int Priority = 2,
    SoundBus Bus = SoundBus.Sfx, float PitchJitter = .6f);

/// <summary>A resolved cue. <see cref="Category"/> keeps the previous coarse family for existing observers.</summary>
internal sealed record CombatCue(string Name, string? Category, IReadOnlyList<CueLayer> Layers, bool Duck = false);

/// <summary>Maps authoritative expedition events to layered cues (anticipation, contact, tail).</summary>
internal static class CombatCueCatalog
{
    internal const float StepDb = -24, CombatStepDb = -28;
    /// <summary>Enemy voices enter this soon after the blow's transient (phase 3: at most 30 ms).</summary>
    internal const float VoiceDelayMs = 15;
    /// <summary>Rat yelp pitch jitter: 2.2 semitones is about ±13.5 %.</summary>
    internal const float YelpJitter = 2.2f;
    /// <summary>A single blow of at least this much damage is "heavy" for the Foreman's voice.</summary>
    internal const float HeavyBlow = 30;

    internal static CombatCue? Resolve(ExpeditionEvent e, ExpeditionReadModel view, bool routeComplete = false)
    {
        var action = e.Spatial?.Action;
        switch (e.Kind)
        {
            case "ActionStarted" when action != null:
                return Started(action.Profile);
            case "ActionReleased":
                return Released(action?.Profile);
            case "ShieldActivated":
                return new CombatCue("shield.raise", "shield", new[] { new CueLayer("shield.up", -16, Priority: 4) });
            case "heal":
                return new CombatCue("rest.heal", "heal", new[] { new CueLayer("infusion.bloom", -19, Priority: 3) });
            case "ActionResolved" when e.Spatial is { } impact:
                return Resolved(e, impact, view);
            case "StageWon":
                return routeComplete
                    ? new CombatCue("route.complete", null, new[] { new CueLayer("ui.complete", -15, Priority: 5, Bus: SoundBus.Ui, PitchJitter: 0),
                        new CueLayer("ui.coins", -21, 650, 3, SoundBus.Ui) }, Duck: true)
                    : new CombatCue("stage.victory", null, new[] { new CueLayer("ui.victory", -16, Priority: 5, Bus: SoundBus.Ui, PitchJitter: 0),
                        new CueLayer("ui.coins", -21, 420, 3, SoundBus.Ui) }, Duck: true);
            case "TerminalResultPublished" when e.Spatial?.Reason == nameof(ExpeditionPhase.Defeat):
                return new CombatCue("route.defeat", null, new[] { new CueLayer("ui.defeat", -17, Priority: 5, Bus: SoundBus.Ui, PitchJitter: 0) }, Duck: true);
            default:
                return null;
        }
    }

    /// <summary>The coarse family the presentation used before the layered palette (kept for observers and checks).</summary>
    internal static string? LegacyCategory(ExpeditionEvent e) => e.Kind switch
    {
        "ActionStarted" when e.Spatial?.Action?.Profile == ExpeditionActionProfile.ForemanHeavy => "steam",
        "ActionReleased" => "rifle",
        "ShieldActivated" => "shield",
        "heal" => "heal",
        "ActionResolved" when e.Spatial is { EffectiveAmount: > 0 } impact =>
            impact.Action?.Profile == ExpeditionActionProfile.Infusion ? "heal" : "metal",
        _ => null
    };

    /// <summary>Classic (non-spatial) expedition events mapped onto the same palette.</summary>
    internal static CombatCue? Legacy(ExpeditionEvent e, ExpeditionReadModel view) => e.Kind switch
    {
        "heal" => new CombatCue("rest.heal", "heal", new[] { new CueLayer("infusion.bloom", -19, Priority: 3) }),
        "shield" => new CombatCue("shield.raise", "shield", new[] { new CueLayer("shield.up", -16, Priority: 4) }),
        "attack" when e.Actor == 1 => Released(ExpeditionActionProfile.Gunner),
        "attack" when e.Actor == 0 => new CombatCue("guard.hit", "metal", new[] { L("guard.hammer", -14, priority: 4), L("metal.ring", -29, priority: 0) }),
        "attack" when e.Actor == 2 => new CombatCue("alchemist.hit", "metal", new[] { L("alch.shatter", -16, priority: 3), L("alch.fizz", -27, priority: 1) }),
        "attack" when e.Actor >= 3 => new CombatCue("enemy.hit.ally", "metal", new[] { L("rat.bite", -19, priority: 3), L("ally.hurt", -21, priority: 3) }),
        "kill" when e.Target >= 3 => new CombatCue("enemy.kill", "steam", new[] { L("death.rat", -21, 0, 4), L("body.fall", -21, 140, 3) }),
        "kill" => new CombatCue("ally.kill", "steam", new[] { new CueLayer("ally.down", -17, Priority: 5) }),
        _ => null
    };

    private static CombatCue? Started(ExpeditionActionProfile profile) => profile switch
    {
        ExpeditionActionProfile.Guard => Cue("guard.windup", L("guard.swing", -22, priority: 1)),
        ExpeditionActionProfile.Gunner => Cue("gunner.ready", L("gunner.cock", -25, priority: 1)),
        ExpeditionActionProfile.Alchemist => Cue("alchemist.ready", L("alch.uncork", -24, priority: 1)),
        ExpeditionActionProfile.Infusion => Cue("infusion.charge", L("infusion.charge", -22, priority: 2)),
        ExpeditionActionProfile.Rat => Cue("rat.windup", L("rat.squeak", -27, priority: 1)),
        ExpeditionActionProfile.Scavenger => Cue("scavenger.windup", L("enemy.swish", -24, priority: 1)),
        ExpeditionActionProfile.Sentry or ExpeditionActionProfile.Drone or ExpeditionActionProfile.Watcher =>
            Cue("mech.windup", L("mech.whir", -27, priority: 1)),
        ExpeditionActionProfile.Foreman => Cue("foreman.windup", L("foreman.swing", -21, priority: 2)),
        // The heavy telegraph must read clearly: it is the cue the player answers with the shield.
        ExpeditionActionProfile.ForemanHeavy => new CombatCue("foreman.heavy-windup", "steam",
            new[] { new CueLayer("foreman.windup", -15, Priority: 5, PitchJitter: .2f) }),
        _ => null
    };

    private static CombatCue Released(ExpeditionActionProfile? profile) => profile switch
    {
        ExpeditionActionProfile.Gunner => new CombatCue("gunner.shot", "rifle", new[]
        {
            new CueLayer("gunner.bang", -13, Priority: 4, PitchJitter: .8f),
            new CueLayer("gunner.echo", -25, Priority: 1),
            new CueLayer("gunner.mech", -23, 70, 2),
            new CueLayer("gunner.casing", -28, 230, 1, PitchJitter: 1.2f)
        }),
        ExpeditionActionProfile.Alchemist => new CombatCue("alchemist.throw", "rifle", new[] { new CueLayer("alch.throw", -19, Priority: 2) }),
        ExpeditionActionProfile.Drone or ExpeditionActionProfile.Watcher =>
            new CombatCue("mech.shot", "rifle", new[] { new CueLayer("mech.zap", -21, Priority: 2) }),
        _ => new CombatCue("ranged.release", "rifle", new[] { new CueLayer("enemy.swish", -24, Priority: 1) })
    };

    private static CombatCue? Resolved(ExpeditionEvent e, ExpeditionSpatialEvent impact, ExpeditionReadModel view)
    {
        var profile = impact.Action?.Profile;
        bool healing = impact.HealthAfter > impact.HealthBefore;
        if (impact.EffectiveAmount > 0 && healing)
            return new CombatCue("infusion.land", "heal", new[] { new CueLayer("infusion.bloom", -17, Priority: 3) });
        // PreventedAmount also carries armour/defence; only the Guard's active pressure shield "blocks".
        bool blocked = impact.PreventedAmount > 0 && Shielded(e.Target, impact.AtUs, view);
        if (impact.EffectiveAmount <= 0 && !blocked) return null;

        var layers = new List<CueLayer>(8);
        bool duck = false;
        string target = TargetMaterial(e.Target, view);
        string kind = TargetKind(e.Target, view);
        // Sub weight (about 80 Hz): one layer per cue, at the level of the heaviest reason for it.
        float? sub = null;
        void Sub(float db) => sub = Math.Max(sub ?? -99, db);
        switch (profile)
        {
            case ExpeditionActionProfile.Guard:
                layers.Add(L("guard.hammer", -13, priority: 4));
                layers.Add(L("metal.ring", -29, priority: 0));
                layers.Add(L("debris", -30, priority: 0));
                Sub(-16);
                break;
            case ExpeditionActionProfile.Gunner:
                break; // The bullet itself is the release; the contact is the target material below.
            case ExpeditionActionProfile.Alchemist:
                layers.Add(L("alch.shatter", -15, priority: 3));
                layers.Add(L("alch.fizz", -26, priority: 1));
                break;
            case ExpeditionActionProfile.Rat or ExpeditionActionProfile.Scavenger:
                layers.Add(L("rat.bite", -17, priority: 3));
                break;
            case ExpeditionActionProfile.Sentry or ExpeditionActionProfile.Drone or ExpeditionActionProfile.Watcher:
                layers.Add(L("impact.metal", -20, priority: 2));
                break;
            case ExpeditionActionProfile.Foreman:
                layers.Add(L("impact.armor", -16, priority: 3));
                layers.Add(L("debris", -28, priority: 0));
                break;
            case ExpeditionActionProfile.ForemanHeavy:
                layers.Add(new CueLayer("foreman.slam", -9, Priority: 6, PitchJitter: .3f));
                layers.Add(L("slam.tail", -21, priority: 2));
                Sub(-11);
                duck = true;
                break;
        }

        if (impact.EffectiveAmount > 0)
            switch (target)
            {
                case "flesh":
                    layers.Add(L("impact.flesh", profile == ExpeditionActionProfile.Gunner ? -15 : -20, priority: 3));
                    // The rat yelps at once (inside 30 ms of the transient), pitch varied about ±13 %.
                    if (!impact.IsLethal && kind == "rat")
                        layers.Add(new CueLayer("rat.yelp", -20, VoiceDelayMs, 3, PitchJitter: YelpJitter));
                    else if (!impact.IsLethal) layers.Add(L("rat.squeak", -28, 40, 1));
                    break;
                case "metal":
                    layers.Add(L("impact.metal", profile == ExpeditionActionProfile.Gunner ? -15 : -20, priority: 3));
                    break;
                case "armor":
                    layers.Add(L("impact.armor", profile == ExpeditionActionProfile.Gunner ? -15 : -19, priority: 3));
                    // A heavy blow on the Foreman: the armour rattles and he grunts.
                    if (profile == ExpeditionActionProfile.Guard || impact.EffectiveAmount >= HeavyBlow)
                    {
                        layers.Add(L("foreman.clank", -17, 0, 4));
                        if (!impact.IsLethal) layers.Add(new CueLayer("foreman.grunt", -15, VoiceDelayMs + 10, 4, PitchJitter: .5f));
                        Sub(-14);
                    }
                    break;
                case "ally":
                    layers.Add(L("ally.hurt", -19, priority: 3));
                    break;
            }

        if (blocked) layers.Add(new CueLayer("shield.block", -14, Priority: 5));
        if (impact.IsLethal && e.Target >= 3)
        {
            Sub(-15);
            // The stage's last kill is a big event (slow motion on screen): it ducks the rest.
            bool cleared = view.SpatialEnemies.Count > 0;
            foreach (var enemy in view.SpatialEnemies) cleared &= enemy.Health <= 0;
            duck |= cleared;
        }
        if (impact.IsLethal)
        {
            switch (target)
            {
                case "flesh":
                    layers.Add(L("death.rat", -21, 30, 4));
                    layers.Add(L("body.fall", -20, 140, 3));
                    break;
                case "metal":
                    layers.Add(L("death.mech", -19, 20, 4));
                    layers.Add(L("body.fall", -24, 160, 2));
                    break;
                case "armor":
                    layers.Add(new CueLayer("death.foreman", -11, 40, 6, PitchJitter: .2f));
                    duck = true;
                    break;
                case "ally":
                    layers.Add(new CueLayer("ally.down", -16, 60, 5, PitchJitter: .2f));
                    break;
            }
        }
        // Every transient lands on the same frame: the sub has no delay.
        if (sub is { } subDb && impact.EffectiveAmount > 0) layers.Add(L("impact.sub", subDb, 0, 3));
        string name = (profile?.ToString().ToLowerInvariant() ?? "hit") + "." +
            (impact.IsLethal ? "kill" : blocked ? "shielded" : "hit") + "." + target;
        return new CombatCue(name, LegacyCategory(e), layers.ToArray(), duck);
    }

    internal static bool Shielded(int target, long atUs, ExpeditionReadModel view)
    {
        if (target != 0 || view.Spatial is not { } spatial) return false;
        long from = spatial.Shield.ActivatedAtUs, until = spatial.Shield.ExpiresAtUs;
        return from >= 0 && atUs >= from && atUs < until;
    }

    internal static string TargetKind(int target, ExpeditionReadModel view)
    {
        int index = target - 3;
        return target >= 3 && index < view.SpatialEnemies.Count ? view.SpatialEnemies[index].Kind : "";
    }

    internal static string TargetMaterial(int target, ExpeditionReadModel view)
    {
        if (target < 3) return "ally";
        int index = target - 3;
        string kind = index < view.SpatialEnemies.Count ? view.SpatialEnemies[index].Kind : "";
        return kind switch
        {
            "rat" or "scavenger" => "flesh",
            "foreman" => "armor",
            "sentry" or "drone" or "watcher" => "metal",
            _ => "flesh"
        };
    }

    /// <summary>Cues the scripted route rarely reaches, so measurement still covers them.</summary>
    internal static IEnumerable<CombatCue> RareCues()
    {
        yield return new CombatCue("route.defeat", null, new[] { new CueLayer("ui.defeat", -17, Priority: 5, Bus: SoundBus.Ui, PitchJitter: 0) }, true);
        yield return new CombatCue("rat.kill.ally", "metal", new[] { L("rat.bite", -17, priority: 3), L("ally.hurt", -19, priority: 3),
            new CueLayer("ally.down", -16, 60, 5, PitchJitter: .2f) });
        yield return new CombatCue("gunner.kill.armor", "metal", new[] { L("impact.armor", -15, priority: 3),
            new CueLayer("death.foreman", -11, 40, 6, PitchJitter: .2f) }, true);
        yield return new CombatCue("guard.hit.armor", "metal", new[] { L("guard.hammer", -13, priority: 4),
            L("impact.armor", -19, priority: 3), L("foreman.clank", -17, 0, 4),
            new CueLayer("foreman.grunt", -15, VoiceDelayMs + 10, 4, PitchJitter: .5f), L("impact.sub", -14, 0, 3) });
        yield return new CombatCue("march.step", null, new[] { L("step", StepDb, priority: 0) });
    }

    private static CueLayer L(string layer, float db, float delay = 0, int priority = 2) => new(layer, db, delay, priority);
    private static CombatCue Cue(string name, CueLayer layer) => new(name, null, new[] { layer });
}
