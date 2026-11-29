using Aetherforge.Domain;
using Aetherforge.Domain.NavigationTrial;

internal static partial class ExpeditionSpatialChecks
{
    internal static void Run()
    {
        LegacyDefault();
        var first = FirstCombat();
        CheckActionBoundaries(first);
        CheckCures(first);
        var (fifth, junction) = RunFiveStages();
        CheckRangedSourceDiesAtImpact(fifth);
        CheckPatientFallback(first, fifth);
        CheckShield(first, fifth);
        CheckFramePartitions(first, junction);
        CheckDefeatAndHolds(first, junction);
        CheckCommitRollback(first);
        CheckCohesionAndLeash(first, junction);
        Console.WriteLine("PASS: spatial expedition T01-T16, N06/N08, C01, five stages, continuity, equipment and transactional rollback.");
    }

    private static void Check(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }

    private static ExpeditionSimulation Create(bool prepared = false, IExpeditionCheckpointSink? sink = null)
    {
        var sim = new ExpeditionSimulation(ExpeditionRuleset.SpatialC2, ExpeditionRewards.DefaultSeed, sink);
        if (prepared)
            foreach (var member in sim.Party)
                member.GainExperience(CharacterProgression.SpentExperience(20));
        return sim;
    }

    private static string Id() => Guid.NewGuid().ToString("N");
    private static ExpeditionSpatialView View(ExpeditionSimulation sim) => sim.ReadView().Spatial!;
    private static RouteCommand Route(ExpeditionSimulation sim, RouteAction action, bool paused = false) =>
        new RouteCommand(Id(), sim.SessionId, sim.AttemptId, action, paused);

    private static ContinuationCommand Continue(ExpeditionSimulation sim, ContinuationAction action, bool enabled = true)
    {
        var result = View(sim).TerminalResult;
        return new ContinuationCommand(Id(), sim.SessionId, sim.AttemptId, action,
            result?.Id ?? 0, result?.EventCursor ?? 0, enabled);
    }

    private static void LegacyDefault()
    {
        var sim = new ExpeditionSimulation();
        Check(new ExpeditionSimulation(0).Rewards.Seed == 0, "A zero seed still selects the legacy constructor.");
        Check(sim.Ruleset == ExpeditionRuleset.Legacy && sim.CaptureCheckpoint().RulesetId == ExpeditionSimulation.LegacyRulesetId &&
              sim.ReadView().Spatial == null, "Implicit construction retains the legacy ruleset and checkpoint.");
    }

    private static (ExpeditionSnapshot Fifth, ExpeditionSnapshot Junction) RunFiveStages()
    {
        var sink = new RouteCheckpoints();
        var sim = Create(prepared: true, sink);
        var result = sim.AdvanceMicroseconds(300000000);
        var checkpoints = result.Events.Where(e => e.Kind == "EncounterStarted").ToArray();
        Console.WriteLine($"Spatial route: {sim.Phase} stage={sim.StageIndex} hold={View(sim).Hold} time={View(sim).SimulationUs} " +
            $"stop={result.StopReason} starts={checkpoints.Length} HP={string.Join(",", sim.Party.Select(m => m.Health))} " +
            $"enemies={string.Join(",", sim.Enemies.Select(e => e.Health))}");
        if (sim.Phase == ExpeditionPhase.March && ReadField<TrialSimulation>(SpatialState(sim), "March") is TrialSimulation march)
            foreach (var actor in march.Actors)
                Console.WriteLine($"March {march.Phase} {actor.Id}: {actor.At()} goal={actor.Goal} {actor.State} " +
                    $"index={actor.Index}/{actor.Route.Count} t={actor.SegmentUs} retry={actor.Recovery} tail={actor.ReplanTail} " +
                    $"plan={actor.Search?.Status} blocked={actor.BlockedUs} wait={actor.WaitUs}");
        if (sim.Phase == ExpeditionPhase.Combat && ReadField<object>(SpatialState(sim), "Combat") is object combat)
        {
            foreach (var actor in ReadField<Array>(combat, "Actors")!)
            {
                var pose = ReadField<TrialActor>(actor, "Motion")!;
                Console.WriteLine($"Combat {pose.Id}: {pose.At()} goal={pose.Goal} t={pose.SegmentUs} i={pose.Index}/{pose.Route.Count} " +
                    $"focus={ReadField<int>(actor, "Focus")} blocked={ReadField<long>(actor, "BlockedSince")} " +
                    $"NoTarget={ReadField<long>(actor, "NoTargetSince")} return={ReadField<bool>(actor, "Returning")}");
            }
            foreach (var entry in result.Events.Where(e => e.Kind is "NavigationRecovery" or "HoldChanged").TakeLast(5))
                Console.WriteLine(EventKey(entry));
        }
        Check(sim.Phase == ExpeditionPhase.Complete && sim.Victories == 5, "Prepared reference party wins all five spatial encounters.");
        Check(checkpoints.Select(e => e.Spatial!.EncounterId).Distinct().Count() == 5,
            "Each of the five logical stages starts a separate generation.");
        var heavy = result.Events.Where(e => e.Kind == "ActionStarted" &&
            e.Spatial?.Action?.Profile == ExpeditionActionProfile.ForemanHeavy).Select(e => e.Spatial!.Action!).ToArray();
        Check(heavy.Length > 0 && heavy.All(a => a.StartedAtUs >= checkpoints[4].Spatial!.AtUs + 6000000 &&
              a.ImpactAtUs == a.StartedAtUs + 900000 && a.RecoveryEndUs == a.StartedAtUs + 1400000 &&
              a.Power == 31f * 1.8f && a.ReleasedAtUs == null),
            "The live Capataz uses the C2 heavy profile at its first eligible slot.");
        Check(sim.Rewards.Receipts.Select(r => r.StageIndex).SequenceEqual(Enumerable.Range(0, 5)) &&
              sim.Rewards.Receipts.All(r => r.AttemptId == 1) && sim.Rewards.Components == 1,
            "Each victory credits exactly one logical stage and the boss pays one component.");
        Check(result.StopReason == AdvanceStopReason.Terminal && result.Discarded > 0 && sim.AttemptId == 1,
            "The terminal barrier discards remaining input.");
        CheckContinuity(sim);
        return (sink.Fifth!, sink.Junction!);
    }

    private sealed class RouteCheckpoints : IExpeditionCheckpointSink
    {
        internal ExpeditionSnapshot? Fifth;
        internal ExpeditionSnapshot? Junction;
        public bool Commit(ExpeditionSnapshot candidate)
        {
            if (candidate.View.StageIndex == 4 && candidate.View.Phase == ExpeditionPhase.Combat) Fifth ??= candidate;
            if (candidate.View.StageIndex == 2 && candidate.View.Phase == ExpeditionPhase.March) Junction ??= candidate;
            return true;
        }
    }

    private static object SpatialState(ExpeditionSimulation sim) => ReadField<object>(sim, "_spatial")!;

    private static T? ReadField<T>(object instance, string name) => (T?)GetField(instance, name).GetValue(instance);

    private static System.Reflection.FieldInfo GetField(object instance, string name) => instance.GetType().GetField(name,
        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
}
