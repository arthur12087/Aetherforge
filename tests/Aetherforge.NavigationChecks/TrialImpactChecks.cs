using Aetherforge.Domain.NavigationTrial;
using System.Reflection;

internal static class TrialImpactChecks
{
    internal static object Run(TrialSimulation march, Action<bool, string> check)
    {
        var encounter = TrialEncounter.CreateImpactRegression(march, generation: 7);
        encounter.Advance(2600000);
        check(encounter.TryShield(), "Scripted shield accepted");
        encounter.Advance(1199999);
        var saved = encounter.Checkpoint();
        var batch = encounter.Advance(40001);
        check(batch.Select(i => (i.AtUs, i.Target, i.Before, i.After)).SequenceEqual(
            new[] { (3800000L, 0, 100, 86), (3840000L, 3, 118, 96) }),
            "Both authoritative HP results cross the 40,001 us advance");
        check(batch[0].Prevented == 26 && batch[1].Prevented == 0 && batch.All(i => i.Generation == 7),
            "Power, mitigation and generation belong to each result");
        var replay = TrialEncounter.Restore(saved);
        replay.Paused = true;
        check(replay.Advance(2000000).Count == 0, "A paused scheduler publishes no results");
        replay.Paused = false;
        var partitioned = replay.Advance(1).Concat(replay.Advance(39999)).Concat(replay.Advance(1)).ToArray();
        check(batch.SequenceEqual(partitioned) && encounter.Fingerprint == replay.Fingerprint,
            "Partitioned results preserve exact pose, order and HP");
        var after = TrialEncounter.Restore(encounter.Checkpoint());
        check(after.Advance(1).Count == 0 && after.ResultCount == encounter.ResultCount,
            "Restore on the contact boundary does not settle the action twice");

        var healTie = TrialEncounter.CreateImpactRegression(march);
        FixtureField<long[]>(healTie, "_ready")[2] = 3440000;
        healTie.Advance(3799999);
        var presentation = new TrialImpactPresentation();
        presentation.Bind(healTie);
        var healed = healTie.Advance(1);
        check(healed.Select(i => (i.Source, i.Target, i.Before, i.After)).SequenceEqual(
            new[] { (2, 0, 60, 100), (3, 0, 100, 60) }),
            "Tie applies infusion then sentry damage to the same HP in slot order");
        var cues = new List<string>();
        presentation.Consume(healed, healTie.TimeUs, (_, cue) => cues.Add(cue));
        check(presentation.Hp(0) == 60 && presentation.Active.SequenceEqual(healed) &&
              cues.SequenceEqual(new[] { "Contact", "Contact" }), "The view retains separate healing and damage on a same-target tie");
        presentation.Expire(healTie.TimeUs + TrialImpactPresentation.NumberUs - 1);
        check(presentation.Active.Count == 2, "Both numbers survive through the conclusive presentation microsecond");
        presentation.Expire(healTie.TimeUs + TrialImpactPresentation.NumberUs);
        check(presentation.Active.Count == 0 && presentation.Hp(0) == 60, "Number expiration preserves confirmed HP");

        var lethalTie = TrialEncounter.CreateImpactRegression(march);
        var ready = FixtureField<long[]>(lethalTie, "_ready");
        ready[0] = 1160000;
        ready[1] = 1280000;
        FixtureField<int[]>(lethalTie, "_hp")[TrialEncounter.Sentry] = 22;
        lethalTie.Advance(1399999);
        var tieSave = lethalTie.Checkpoint();
        presentation.Bind(lethalTie);
        cues.Clear();
        var lethal = lethalTie.Advance(1);
        check(lethal.Select(i => (i.Source, i.Outcome, i.Delta)).SequenceEqual(
            new[] { (0, "Applied", -22), (1, "TargetDead", 0), (3, "SourceDead", 0) }) &&
            lethal.Select(i => i.ActionId).Distinct().Count() == 3 && lethalTie.Won,
            "Guard resolves first in a lethal tie and each dependent action is cancelled once");
        presentation.Consume(lethal, lethalTie.TimeUs, (_, cue) => cues.Add(cue));
        check(presentation.Cursor == lethalTie.ResultCount && presentation.Hp(3) == 0 &&
              presentation.Active.Count == 1 && cues.SequenceEqual(new[] { "Contact", "Cancelled", "Cancelled" }),
            "The view consumes both cancellations and presents only the lethal contact");
        var tieReplay = TrialEncounter.Restore(tieSave);
        check(tieReplay.Advance(1000000).SequenceEqual(lethal) &&
              lethalTie.Advance(1000000).Count == 0, "Lethal tie is atomic through restore and later advances");

        var interrupted = TrialEncounter.CreateImpactRegression(march, lethalSentry: true);
        FixtureField<long[]>(interrupted, "_ready")[2] = 1300000;
        FixtureField<int[]>(interrupted, "_hp")[0] = 60;
        interrupted.Advance(1399999);
        var cast = interrupted.Action(2) ?? throw new InvalidOperationException("Expected a live caster before the patient's death.");
        check(cast.ImpactUs == 1660000, "A live caster is preparing before the patient's death");
        var planted = interrupted.Position(2);
        var stopped = interrupted.Advance(1);
        check(stopped.Count == 2 && stopped[0].After == 0 && stopped[1].Cancelled &&
              stopped[1].ActionId == cast.Id && stopped[1].AtUs < stopped[1].DueUs &&
              interrupted.ActionWasCancelled(2), "A death before due cancels the fixed-target cast");
        var end = TrialEncounter.Restore(interrupted.Checkpoint());
        check(end.Advance(259999).Count == 0 && end.Advance(1).Count == 0 &&
              end.Action(2)?.Id == cast.Id && end.Position(2).SamePosition(planted),
            "The live caster stays planted through recovery and its cancelled impact never fires");

        var miss = new TrialEncounter(march);
        miss.Advance(639999);
        check(miss.ObserveSentry(TrialPoint.M(51.800001m, 14)), "Sentry leaves the exact 1.60 m reach");
        presentation.Bind(miss);
        cues.Clear();
        var missed = miss.Advance(1);
        presentation.Consume(missed, miss.TimeUs, (_, cue) => cues.Add(cue));
        check(presentation.Cursor == miss.ResultCount && presentation.Hp(3) == miss.MaxHp(3) &&
              presentation.Active.Single().Outcome == "OutOfRange" && cues.SequenceEqual(new[] { "Diagnostic" }),
            "A spatial miss keeps HP and publishes its diagnostic rather than a contact cue");

        return new { batch = Trace(batch), healed = Trace(healed), lethal = Trace(lethal), stopped = Trace(stopped), missed = Trace(missed) };
    }

    private static object[] Trace(IReadOnlyList<TrialImpact> batch) => batch.Select(i => (object)new
    {
        i.Generation, i.Sequence, i.ActionId, i.Source, i.Target, kind = i.Kind.ToString(), i.StartUs,
        i.DueUs, i.AtUs, i.EndUs, i.Before, i.After, i.Delta, i.Power, i.Prevented, i.Outcome, i.Cancelled,
        sourcePosition = i.SourcePosition.ToString(), targetPosition = i.TargetPosition.ToString(),
        i.SourceHeading, i.TargetHeading
    }).ToArray();

    // Seed readiness/HP only. Starts, contacts, slot ordering and clocks use
    // the same scheduler and post movement as the scene.
    private static T FixtureField<T>(TrialEncounter encounter, string name) =>
        (T)typeof(TrialEncounter).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(encounter)!;
}
