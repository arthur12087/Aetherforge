using Aetherforge.Domain;
using Aetherforge.Domain.NavigationTrial;

internal static partial class ExpeditionSpatialChecks
{
    private sealed class RejectCheckpoint : IExpeditionCheckpointSink
    {
        internal Func<ExpeditionSnapshot, bool> ShouldReject = _ => false;
        public bool Commit(ExpeditionSnapshot candidate) => !ShouldReject(candidate);
    }

    private static void CheckFramePartitions(ExpeditionSnapshot first, ExpeditionSnapshot junction)
    {
        var march = ExpeditionSimulation.RestoreValidated(junction);
        for (int i = 0; i < 600 && View(march).MarchWaypoint != 4; i++) march.AdvanceMicroseconds(50000);
        Check(View(march).MarchWaypoint == 4 && View(march).Branch == TrialBranch.North,
            "C01 reference route reaches the north corridor.");
        march.AdvanceMicroseconds(23001);
        var frozen = march.CaptureCheckpoint();
        var expected = ExpeditionSimulation.RestoreValidated(frozen);
        var replay = ExpeditionSimulation.RestoreValidated(frozen);
        var expectedEvents = expected.AdvanceMicroseconds(2500000).Events.Select(EventKey);
        replay.Paused = true;
        Check(replay.AdvanceMicroseconds(975003).StopReason == AdvanceStopReason.Paused &&
              View(replay).SimulationUs == frozen.View.Spatial!.SimulationUs, "C01 pause does not accrue navigation debt.");
        replay.Paused = false;
        var resumed = replay.AdvanceMicroseconds(739751).Events.Concat(replay.AdvanceMicroseconds(1760249).Events)
            .Select(EventKey);
        Check(OutcomeKey(expected) == OutcomeKey(replay) && expectedEvents.SequenceEqual(resumed) &&
              frozen.View.Spatial!.SimulationUs + 2500000 == View(expected).SimulationUs,
            "C01 exact in-flight march, positions and north reservation-related replay.");
        var marchA = ReadField<TrialSimulation>(SpatialState(expected), "March")!;
        var marchB = ReadField<TrialSimulation>(SpatialState(replay), "March")!;
        Check(marchA.Fingerprint == marchB.Fingerprint, "C01 north navigation frontier, search and reservations replay identically.");
        var encounterAndLoot = expected.AdvanceMicroseconds(50000000);
        var replayedLoot = replay.AdvanceMicroseconds(30000000).Events.Concat(replay.AdvanceMicroseconds(20000000).Events);
        Check(OutcomeKey(expected) == OutcomeKey(replay) &&
              encounterAndLoot.Events.Select(EventKey).SequenceEqual(replayedLoot.Select(EventKey)) &&
              expected.Rewards.Receipts.Count > frozen.Rewards.Count, "C01 restored north march reproduces subsequent impacts, victory and loot.");

        foreach (int fps in new[] { 30, 60, 144 })
        {
            var framed = ExpeditionSimulation.RestoreValidated(first);
            var events = new List<string>();
            for (int frame = 0; frame < fps * 4; frame++)
                events.AddRange(framed.AdvanceDetailed(1d / fps).Events.Select(EventKey));
            long consumed = View(framed).SimulationUs - first.View.Spatial!.SimulationUs;
            var single = ExpeditionSimulation.RestoreValidated(first);
            var whole = single.AdvanceMicroseconds(consumed);
            Check(Math.Abs(4000000 - consumed) <= 1 && View(framed).FractionalUs >= 0 &&
                  View(framed).FractionalUs < 1 && OutcomeKey(single) == OutcomeKey(framed) &&
                  events.SequenceEqual(whole.Events.Select(EventKey)), $"T02 partition invariance at {fps} Hz.");
        }
        var fractional = ExpeditionSimulation.RestoreValidated(first);
        for (int i = 0; i < 4; i++) fractional.Advance(.00000025);
        Check(View(fractional).SimulationUs == first.View.Spatial!.SimulationUs + 1 && View(fractional).FractionalUs == 0,
            "T02 fractional carry survives four quarter-microsecond samples.");
    }

    private static string OutcomeKey(ExpeditionSimulation sim)
    {
        var view = View(sim);
        return $"{sim.Phase}/{sim.StageIndex}/{view.SimulationUs}/{view.EncounterId}/{view.Hold}/{view.Branch}/" +
            $"{sim.Rewards.RandomState}/{sim.Rewards.LastIssuedItemSequence}/{sim.Victories}/" +
            string.Join(";", sim.Party.Select(p => BitConverter.SingleToInt32Bits(p.Health)).Concat(
                sim.Enemies.Select(e => BitConverter.SingleToInt32Bits(e.Health)))) + "/" +
            string.Join(";", view.Actors.Select(a => $"{a.Slot}:{a.Position}:{a.Heading}:{a.Action?.Id}:{a.ActionSettled}:{a.NextBasicUs}"));
    }

    private static void CheckContinuity(ExpeditionSimulation sim)
    {
        var terminal = sim.CaptureCheckpoint();
        var result = View(sim).TerminalResult!;
        Check(sim.AdvanceMicroseconds(4000000).StopReason == AdvanceStopReason.Terminal &&
              View(sim).ContinuationUs == 0, "Terminal remains until driver acknowledgment.");
        var badAck = new ContinuationCommand(Id(), sim.SessionId, sim.AttemptId,
            ContinuationAction.AcknowledgeResult, result.Id + 1, result.EventCursor);
        Check(sim.Execute(badAck).Code == ExpeditionCode.ResultMismatch, "Terminal result identity is required.");
        var acknowledge = Continue(sim, ContinuationAction.AcknowledgeResult);
        Check(sim.Execute(acknowledge).Outcome == CommandOutcome.Applied &&
              sim.Execute(acknowledge).Outcome == CommandOutcome.Replay, "Terminal acknowledgment is idempotent.");
        Check(sim.Execute(Continue(sim, ContinuationAction.StopAtEnd)).Outcome == CommandOutcome.Applied &&
              sim.AdvanceMicroseconds(4000000).Consumed == 0, "Stop at end holds terminal countdown.");
        sim.Execute(Continue(sim, ContinuationAction.StopAtEnd, enabled: false));
        Check(sim.AdvanceMicroseconds(1000000).Consumed == 0, "Clearing stop requires explicit continuation.");
        sim.Execute(Continue(sim, ContinuationAction.ContinueRoute));

        var item = sim.Rewards.Inventory.First();
        var member = sim.Party[(int)item.Role];
        float previousHp = member.Health;
        var comparison = sim.Compare(new ComparisonQuery(sim.SessionId, sim.AttemptId,
            ExpeditionSimulation.GetMemberId(item.Role), item.Slot, EquipmentAction.Equip, item.Id));
        var equip = comparison.Confirm(Id());
        Check(comparison.CanConfirm && sim.Execute(equip).Outcome == CommandOutcome.Applied &&
              member.Loadout.Get(item.Slot)?.Id == item.Id && member.Health == previousHp,
            "Spatial terminal equipment uses the existing preview, ownership and no-free-heal rules.");
        Check(member.Stats.MaxHealth == comparison.After!.MaxHealth && member.Stats.Attack == comparison.After.Attack &&
              member.Stats.Defense == comparison.After.Defense, "Effective stats use the confirmed loadout.");

        sim.AdvanceMicroseconds(3999999);
        sim.Paused = true;
        var paused = sim.CaptureCheckpoint();
        Check(sim.AdvanceMicroseconds(1800000).StopReason == AdvanceStopReason.Paused &&
              View(sim).ContinuationUs == 3999999 && View(sim).SimulationUs == result.AtUs,
            "Separate continuation clock freezes at pause.");
        var sink = new RejectCheckpoint { ShouldReject = candidate => candidate.View.AttemptId > 1 };
        var rejected = ExpeditionSimulation.RestoreValidated(paused, sink);
        rejected.Paused = false;
        var failure = rejected.AdvanceMicroseconds(1);
        Check(failure.StopReason == AdvanceStopReason.CheckpointFailed && View(rejected).ContinuationUs == 3999999 &&
              rejected.AttemptId == 1 && rejected.Rewards.RandomState == terminal.RandomState,
            "Rejected attempt checkpoint does not lose terminal, countdown or RNG.");
        sink.ShouldReject = _ => false;
        var transitioned = rejected.AdvanceMicroseconds(500000);
        Check(transitioned.StopReason == AdvanceStopReason.AttemptStarted && transitioned.Consumed == .000001 &&
              transitioned.Discarded == .499999 && rejected.SessionId == sim.SessionId && rejected.AttemptId == 2 &&
              View(rejected).SimulationUs == 0 && rejected.Phase == ExpeditionPhase.March &&
              rejected.Rewards.LastIssuedItemSequence == terminal.LastIssuedItemSequence &&
              rejected.Rewards.RandomState == terminal.RandomState && rejected.Rewards.Receipts.Count == 5 &&
              rejected.Rewards.Coins == terminal.View.Coins && rejected.Party.All(p => p.Health == p.MaxHealth),
            "Attempt barrier discards excess time and begins with equipment/ledger/RNG intact.");
        Check(rejected.Party[(int)item.Role].Loadout.Get(item.Slot)?.Id == item.Id &&
              rejected.Execute(equip).Outcome == CommandOutcome.Replay, "Session receipt and item survive the automatic attempt.");

        var before = ExpeditionSimulation.RestoreValidated(terminal);
        var stale = before.Compare(new ComparisonQuery(before.SessionId, before.AttemptId,
            ExpeditionSimulation.GetMemberId(item.Role), item.Slot, EquipmentAction.Equip, item.Id)).Confirm(Id());
        before.Execute(Continue(before, ContinuationAction.AcknowledgeResult));
        before.AdvanceMicroseconds(4000000);
        Check(before.Execute(stale).Code == ExpeditionCode.AttemptMismatch, "Equipment confirmation cannot cross new attempts.");
    }

    private static void CheckDefeatAndHolds(ExpeditionSnapshot first, ExpeditionSnapshot junction)
    {
        var floor = ExpeditionSimulation.RestoreValidated(first);
        KillParty(floor);
        Check(floor.AdvanceMicroseconds(1).StopReason == AdvanceStopReason.Terminal && floor.Phase == ExpeditionPhase.Defeat &&
              View(floor).Hold == ExpeditionHold.None && floor.Rewards.Receipts.Count == 0,
            "First floor defeat pays nothing and is eligible for recovery.");
        ContinueAttempt(floor);
        KillParty(floor);
        floor.AdvanceMicroseconds(1);
        Check(View(floor).Hold == ExpeditionHold.DefeatFloor && floor.IsTerminal, "Second floor loss holds as a true terminal.");
        floor.Execute(Continue(floor, ContinuationAction.AcknowledgeResult));
        Check(floor.AdvanceMicroseconds(10000000).Consumed == 0, "Defeat floor cannot loop automatically.");
        Check(floor.Execute(Continue(floor, ContinuationAction.TryAdvance)).Outcome == CommandOutcome.Applied &&
              floor.AdvanceMicroseconds(4000000).StopReason == AdvanceStopReason.AttemptStarted &&
              View(floor).ConsecutiveFailures[0] == 0, "Explicit retry clears the authorized defeat-floor series.");

        var fallBack = ExpeditionSimulation.RestoreValidated(junction);
        KillParty(fallBack);
        fallBack.AdvanceMicroseconds(1);
        Check(View(fallBack).ConsecutiveFailures[2] == 1 && fallBack.StageIndex == 2, "Record a defeat on the real attempted stage.");
        ContinueAttempt(fallBack);
        Check(fallBack.StageIndex == 1 && View(fallBack).StartStage == 1 && fallBack.Victories == 0 &&
              !fallBack.CaptureCheckpoint().CurrentAttemptCredited.Any(won => won),
            "Recovery starts one stage back without issuing a skipped reward.");
        for (int i = 0; i < 160 && fallBack.StageIndex == 1; i++) fallBack.AdvanceMicroseconds(500000);
        Check(fallBack.StageIndex == 2 && View(fallBack).ConsecutiveFailures[2] == 1 &&
              fallBack.Rewards.Receipts.Count(x => x.AttemptId == fallBack.AttemptId) == 1,
            "Victory in the previous stage preserves failure series for the barrier.");
        KillParty(fallBack);
        fallBack.AdvanceMicroseconds(1);
        Check(View(fallBack).FarmStage == 1 && View(fallBack).AdvanceTarget == 2, "Second barrier defeat selects the preceding farm stage.");
        ContinueAttempt(fallBack);
        fallBack.AdvanceMicroseconds(120000000);
        Check(fallBack.Phase == ExpeditionPhase.FarmComplete && fallBack.StageIndex == 1 && fallBack.Victories == 1,
            "Farm victory is a distinct stable terminal with one stage credit.");
        ContinueAttempt(fallBack);
        Check(fallBack.StageIndex == 1 && View(fallBack).FarmStage == 1, "Successful farm does not silently attempt the barrier again.");

        var blocked = Create();
        var state = SpatialState(blocked);
        ReadField<TrialSimulation>(state, "March")!.Budget = 0;
        var failed = blocked.AdvanceMicroseconds(3000000);
        Check(failed.StopReason == AdvanceStopReason.TechnicalHold &&
              View(blocked).Hold == ExpeditionHold.NavigationBudgetExceeded && !blocked.IsTerminal &&
              blocked.AdvanceMicroseconds(3000000).Consumed == 0, "Budget hold freezes the clock without a terminal or reward.");
        var restored = ExpeditionSimulation.RestoreValidated(blocked.CaptureCheckpoint());
        ReadField<TrialSimulation>(SpatialState(restored), "March")!.Budget = 512;
        var resume = Route(restored, RouteAction.ResumeNavigation);
        Check(restored.Execute(resume).Outcome == CommandOutcome.Applied && restored.Execute(resume).Outcome == CommandOutcome.Replay &&
              restored.AdvanceMicroseconds(1000000).Consumed == 1 && View(restored).Hold == ExpeditionHold.None,
            "Transactional retry revalidates a restored navigation hold.");

        var combatHold = ExpeditionSimulation.RestoreValidated(first);
        SetField(SpatialState(combatHold), "Hold", ExpeditionHold.NavigationBlocked);
        combatHold.Execute(Route(combatHold, RouteAction.RequestManagement));
        var query = new ComparisonQuery(combatHold.SessionId, combatHold.AttemptId, "tank", LootSlot.Armor, EquipmentAction.Unequip);
        Check(combatHold.Management == ExpeditionManagement.Requested && combatHold.Compare(query).BlockReason == ExpeditionCode.InCombat &&
              combatHold.TryActivateShield(Shield(combatHold)).Code == ExpeditionCode.TechnicalHold,
            "Combat hold never opens equipment management or accepts shield.");
    }

    private static void KillParty(ExpeditionSimulation sim)
    {
        foreach (var member in sim.Party) member.Health = 0;
    }

    private static void ContinueAttempt(ExpeditionSimulation sim)
    {
        sim.Execute(Continue(sim, ContinuationAction.AcknowledgeResult));
        Check(sim.AdvanceMicroseconds(4000000).StopReason == AdvanceStopReason.AttemptStarted,
            "Eligible terminal begins next attempt on the separate clock.");
    }

    private static void CheckCommitRollback(ExpeditionSnapshot first)
    {
        var sink = new RejectCheckpoint { ShouldReject = candidate => candidate.View.Spatial!.Shield.ActivationSequence > 0 };
        var sim = ExpeditionSimulation.RestoreValidated(first, sink);
        var command = Shield(sim);
        var before = OutcomeKey(sim);
        Check(sim.TryActivateShield(command).Code == ExpeditionCode.CheckpointFailed &&
              OutcomeKey(sim) == before && View(sim).Shield.ActivationSequence == 0 && sim.CaptureCheckpoint().Operations.Count == 0,
            "Rejected shield checkpoint neither activates nor reserves its operation ID.");
        sink.ShouldReject = _ => false;
        Check(sim.TryActivateShield(command).Outcome == CommandOutcome.Applied &&
              sim.TryActivateShield(command).Outcome == CommandOutcome.Replay, "Shield can retry successfully after rollback.");

        var fixture = StandardFight(first);
        fixture.Sim.Enemies[0].Health = 0;
        fixture.Motion(3).Removed = true;
        fixture.Sim.Enemies[1].Health = 1;
        fixture.Put(4, 11.5m, 10);
        var pending = fixture.Commit(0, 4, ExpeditionActionProfile.Guard, 8, T);
        var rollback = new RejectCheckpoint { ShouldReject = candidate => candidate.View.Phase == ExpeditionPhase.Loot };
        var winning = ExpeditionSimulation.RestoreValidated(fixture.Sim.CaptureCheckpoint(), rollback);
        var blocked = winning.AdvanceMicroseconds(240000);
        Check(blocked.StopReason == AdvanceStopReason.CheckpointFailed && winning.Enemies[1].Health == 1 &&
              winning.Rewards.Receipts.Count == 0 && winning.Rewards.RandomState == first.RandomState &&
              blocked.Events.All(e => e.Spatial?.Action != pending), "Final impact, reward and RNG rollback as one candidate.");
        rollback.ShouldReject = _ => false;
        winning.AdvanceMicroseconds(40000);
        Check(winning.Phase == ExpeditionPhase.Loot && winning.Rewards.Receipts.Count == 1 &&
              winning.Events.Count(e => e.Kind == "ActionResolved" && e.Spatial?.Action == pending) == 1,
            "Retry commits the final impact and victory exactly once.");
    }

    private static void CheckCohesionAndLeash(ExpeditionSnapshot first, ExpeditionSnapshot junction)
    {
        var cohesion = StandardFight(first);
        cohesion.Put(0, 17.9m, 10, 18m, 10);
        cohesion.Put(1, 10, 10);
        cohesion.Put(2, 11, 11);
        cohesion.Put(3, 19.5m, 13);
        cohesion.Put(4, 20, 14);
        cohesion.Until(T + 50000);
        var edge = new TrialRational(TrialPoint.M(18,10));
        Check(View(cohesion.Sim).Actors[0].Position.SamePosition(edge), "N06 exact 8 m cohesion is allowed.");
        cohesion.Put(0, 18m, 10, 18.1m, 10);
        cohesion.At(T + 50000);
        cohesion.Until(T + 100000);
        Check(View(cohesion.Sim).Actors[0].Position.SamePosition(edge), "N06 movement cannot go past cohesion.");

        var leash = StandardFight(first);
        var canFollow = typeof(ExpeditionSimulation).GetMethod("HostilePoint",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        SetField(leash.Actor(3), "Spawn", TrialPoint.M(14, 19));
        bool IsLeashed(TrialPoint goal) => (bool)canFollow.Invoke(leash.Sim, new[] { leash.Actor(3), (object)goal })!;
        Check(IsLeashed(TrialPoint.M(20, 19)) && !IsLeashed(new TrialPoint(20000001, 19000000)),
            "N06 exactly 6 m inside the hostile room is allowed, one micrometre outside is rejected.");
        var separated = StandardFight(first);
        SeparateFromHostiles(separated);
        var shield = separated.Sim.TryActivateShield(Shield(separated.Sim));
        var oldGeneration = View(separated.Sim).EncounterId;
        var reset = separated.Until(T + 3000000);
        Check(separated.Sim.Phase == ExpeditionPhase.March &&
              reset.Events.Count(e => e.Kind == "EncounterReset") == 1 &&
              View(separated.Sim).EncounterId == oldGeneration + 1 &&
              View(separated.Sim).Shield.ReadyAtUs == shield.Original!.Shield!.ReadyAtUs &&
              separated.Sim.Party[0].Health == 180 && separated.Sim.Rewards.Receipts.Count == 0,
            "N08 leash reset creates an encounter identity and preserves HP, shield recharge and no reward.");
        for (int i = 0; i < 500 && separated.Sim.Phase == ExpeditionPhase.March; i++)
            separated.Sim.AdvanceMicroseconds(50000);
        Check(separated.Sim.Phase == ExpeditionPhase.Combat, "N08 restart regroups at the same stage.");
        var second = new Fight(separated.Sim.CaptureCheckpoint(), View(separated.Sim).SimulationUs);
        SeparateFromHostiles(second);
        var held = second.Until(second.Now + 3100000);
        Check(held.StopReason == AdvanceStopReason.TechnicalHold && View(second.Sim).Hold == ExpeditionHold.LeashLoop &&
              !second.Sim.IsTerminal && second.Sim.Rewards.Receipts.Count == 0, "N08 repeated reset becomes technical hold.");

        var stalled = StandardFight(first);
        stalled.Put(1, 10, 13);
        stalled.Put(2, 9, 7);
        stalled.Put(4, 10, 11.5m);
        for (int id = 0; id < 5; id++) SetField(stalled.Actor(id), "Spawn", stalled.Motion(id).Anchor);
        stalled.At(T, decide: true);
        var recovery = stalled.Until(T + 15000000);
        Check(recovery.Events.Any(e => e.Kind == "NavigationRecovery" && e.Spatial!.Reason == "NoCombatProgress") &&
              View(stalled.Sim).Hold == ExpeditionHold.None, "N08 fifteen seconds without contact initiates recovery.");
        stalled.Until(T + 23000000);
        Check(View(stalled.Sim).Hold == ExpeditionHold.NoCombatProgress && !stalled.Sim.IsTerminal,
            "N08 unsuccessful recovery holds instead of counting a defeat or paying a reward.");

        var casualty = ExpeditionSimulation.RestoreValidated(junction);
        casualty.Party[1].Health = 0;
        for (int i = 0; i < 600 && View(casualty).MarchWaypoint != 3 && !casualty.IsTerminal; i++)
            casualty.AdvanceMicroseconds(50000);
        Check(View(casualty).MarchWaypoint == 3, "Only surviving allies need to assemble at J0.");
        var withoutFallen = ExpeditionSimulation.RestoreValidated(casualty.CaptureCheckpoint());
        for (int i = 0; i < 1200 && withoutFallen.Phase == ExpeditionPhase.March; i++) withoutFallen.AdvanceMicroseconds(50000);
        Check(withoutFallen.Phase == ExpeditionPhase.Combat && withoutFallen.Party[1].Health == 0,
            "A fallen ally does not block macro proof or the next rally and is not revived.");
    }

    private static void SeparateFromHostiles(Fight fight)
    {
        fight.Put(0, 10, 24);
        fight.Put(1, 9, 24);
        fight.Put(2, 10, 25);
        fight.Put(3, 20, 5);
        fight.Put(4, 21, 6);
        SetField(fight.Actor(3), "Spawn", TrialPoint.M(20, 5));
        SetField(fight.Actor(4), "Spawn", TrialPoint.M(21, 6));
        fight.At(fight.Now, decide: true);
    }
}
