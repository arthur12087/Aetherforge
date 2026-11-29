using System;
using Aetherforge.Domain.NavigationTrial;

namespace Aetherforge.Domain;

internal static class SpatialCombatRules
{
    internal static (long Impact, long End, long Cadence, long Range, bool Ranged) Timing(ExpeditionActionProfile profile)
        => profile switch
        {
            ExpeditionActionProfile.Guard => (240000, 540000, 1600000, 1600000, false),
            ExpeditionActionProfile.Gunner => (120000, 340000, 1250000, 5000000, true),
            ExpeditionActionProfile.Alchemist => (200000, 440000, 2400000, 4500000, true),
            ExpeditionActionProfile.Infusion => (360000, 600000, 4000000, 6000000, false),
            ExpeditionActionProfile.Rat => (240000, 490000, 1800000, 1600000, false),
            ExpeditionActionProfile.Scavenger => (320000, 620000, 2200000, 1600000, false),
            ExpeditionActionProfile.Sentry => (400000, 750000, 2400000, 1600000, false),
            ExpeditionActionProfile.Drone => (180000, 400000, 1700000, 5000000, true),
            ExpeditionActionProfile.Watcher => (240000, 500000, 2300000, 5000000, true),
            ExpeditionActionProfile.Foreman => (380000, 730000, 2500000, 1600000, false),
            ExpeditionActionProfile.ForemanHeavy => (TrialEncounter.HeavyWindupUs, TrialEncounter.HeavyEndUs, 2500000, 1600000, false),
            _ => throw new ArgumentOutOfRangeException(nameof(profile))
        };

    internal static ExpeditionActionProfile EnemyProfile(string kind) => kind switch
    {
        "rat" => ExpeditionActionProfile.Rat,
        "scavenger" => ExpeditionActionProfile.Scavenger,
        "sentry" => ExpeditionActionProfile.Sentry,
        "drone" => ExpeditionActionProfile.Drone,
        "watcher" => ExpeditionActionProfile.Watcher,
        "foreman" => ExpeditionActionProfile.Foreman,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static long Speed(ExpeditionActionProfile profile) => profile switch
    {
        ExpeditionActionProfile.Rat or ExpeditionActionProfile.Drone => 2600000,
        ExpeditionActionProfile.Scavenger or ExpeditionActionProfile.Watcher => 2200000,
        ExpeditionActionProfile.Sentry => 1800000,
        ExpeditionActionProfile.Foreman => 1600000,
        _ => 2400000
    };

    internal static bool Covers(long activationUs, long impactUs) =>
        activationUs >= 0 && impactUs >= activationUs && impactUs - activationUs < TrialEncounter.ShieldDurationUs;

    internal static bool SpendEmergency(bool lowHealth, long lethalAt, bool reserved, long scheduledHeal)
    {
        // A strictly earlier cure supplies a reevaluation boundary. The
        // forecast has already included a cure tied with the lethal impact.
        return reserved ? lethalAt >= 0 && lethalAt <= scheduledHeal : lowHealth || lethalAt >= 0;
    }

    internal static float Damage(float power, float defense, bool shielded)
    {
        float afterDefense = Math.Max(1f, power - defense);
        return shielded ? afterDefense * ExpeditionSimulation.ShieldDamageMultiplier : afterDefense;
    }
}
