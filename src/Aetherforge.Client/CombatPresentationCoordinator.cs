using Aetherforge.Domain;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;

internal sealed record PresentationBatch(ExpeditionReadModel View, IReadOnlyList<ExpeditionEvent> Confirmed,
    IReadOnlyList<ExpeditionEvent> Feedback, int Cursor, long VisualUs, bool Frozen, bool Reset,
    bool Rebuilding, bool Gap, int Summarized, double AdvanceMs)
{
    internal long Encounter => View.Spatial!.EncounterId;
}

internal sealed class CombatPresentationCoordinator
{
    private const long FreshUs = 250_000, FeedbackLifeUs = 650_000, TerminalTailUs = 700_000;
    private readonly ExpeditionSimulation _simulation;
    private readonly Action<PresentationBatch> _present;
    private (string Session, long Attempt) _epoch;
    private int _cursor, _audioFloor;
    private (string Session, long Attempt) _audioEpoch;
    private bool _wasHidden, _gap;
    private long _tailUs;
    private (long Attempt, long Result) _terminal;
    private readonly List<ExpeditionEvent> _visible = new();
    internal int AdvanceCalls { get; private set; }

    internal CombatPresentationCoordinator(ExpeditionSimulation simulation, Action<PresentationBatch> present)
    {
        _simulation = simulation;
        _present = present;
        var view = simulation.ReadView();
        _epoch = (view.SessionId, view.AttemptId);
        _cursor = view.LastEventSequence;
    }

    internal PresentationBatch Tick(double seconds, bool hidden)
    {
        var before = _simulation.ReadView();
        bool discardAbsence = hidden || _wasHidden;
        _wasHidden = hidden;
        var epoch = (before.SessionId, before.AttemptId);
        bool reset = epoch != _epoch;
        if (reset) ResetEpoch(epoch);
        // A command can publish between display updates. Collect that suffix
        // before Advance can replace the attempt or evict the retained ring.
        var pending = _simulation.Events.Where(e => e.Id > _cursor).ToArray();
        IReadOnlyList<ExpeditionEvent> advanced = Array.Empty<ExpeditionEvent>();
        double advanceMs = 0;
        if (!discardAbsence && seconds > 0 && !Frozen(before))
        {
            long start = Stopwatch.GetTimestamp();
            advanced = _simulation.AdvanceDetailed(seconds).Events;
            advanceMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            AdvanceCalls++;
        }

        var view = _simulation.ReadView();
        var spatial = view.Spatial!;
        epoch = (view.SessionId, view.AttemptId);
        if (_epoch != epoch)
        {
            ResetEpoch(epoch);
            pending = Array.Empty<ExpeditionEvent>();
            reset = true;
        }

        var confirmed = new List<ExpeditionEvent>();
        foreach (var item in pending.Concat(advanced))
        {
            if (item.Id <= _cursor) continue;
            if (item.Id != _cursor + 1)
            {
                confirmed.Clear();
                _visible.Clear();
                _cursor = view.LastEventSequence;
                _gap = reset = true;
                break;
            }
            _cursor = item.Id;
            confirmed.Add(item);
        }
        if (_cursor != view.LastEventSequence)
        {
            confirmed.Clear();
            _visible.Clear();
            _cursor = view.LastEventSequence;
            _gap = reset = true;
        }

        bool frozen = hidden || Frozen(view);
        if (spatial.TerminalResult is { } terminal)
        {
            var key = (terminal.AttemptId, terminal.Id);
            if (_terminal != key) { _terminal = key; _tailUs = 0; }
            else if (!frozen && !discardAbsence)
                _tailUs = Math.Min(TerminalTailUs, _tailUs + (long)(Math.Min(.7, seconds) * 1_000_000));
        }
        long visualUs = spatial.SimulationUs + _tailUs;
        var feedback = confirmed.Where(e => IsFeedback(e) && Matches(view, e) &&
            spatial.SimulationUs - EventUs(e) <= FreshUs).ToArray();
        int summarized = confirmed.Count(IsFeedback) - feedback.Length;
        if (hidden)
        {
            summarized += feedback.Length;
            feedback = Array.Empty<ExpeditionEvent>();
            if (summarized > 0) _gap = true;
        }
        _visible.RemoveAll(e => visualUs - EventUs(e) >= FeedbackLifeUs || !Matches(view, e));
        _visible.AddRange(feedback);
        if (_visible.Count > 128) _visible.RemoveRange(0, _visible.Count - 128);
        var batch = new PresentationBatch(view, confirmed.AsReadOnly(), Array.AsReadOnly(feedback),
            _cursor, visualUs, frozen, reset, false, _gap, summarized, advanceMs);
        _present(batch);
        if (_audioEpoch.Session != _epoch.Session || _audioEpoch.Attempt < _epoch.Attempt)
        {
            _audioEpoch = _epoch;
            _audioFloor = _cursor;
        }
        else if (_audioEpoch == _epoch) _audioFloor = Math.Max(_audioFloor, _cursor);

        // Terminal detail is already on screen before it authorizes a future delta.
        if (!hidden && spatial.TerminalResult is { } result && !spatial.ResultAcknowledged)
            _simulation.Execute(new ContinuationCommand(Guid.NewGuid().ToString("N"), view.SessionId,
                view.AttemptId, ContinuationAction.AcknowledgeResult, result.Id, result.EventCursor));
        return batch;
    }

    private void ResetEpoch((string Session, long Attempt) epoch)
    {
        _epoch = epoch;
        _cursor = 0;
        _tailUs = 0;
        _terminal = default;
        _gap = false;
        _visible.Clear();
    }

    internal sealed record Checkpoint(ExpeditionSnapshot Simulation, int Cursor, long TailUs, bool Gap,
        IReadOnlyList<ExpeditionEvent> Visible);

    internal Checkpoint Capture() => new(_simulation.CaptureCheckpoint(), _cursor, _tailUs, _gap, _visible.ToArray());

    internal bool Restore(Checkpoint checkpoint)
    {
        if (!_simulation.RestoreSpatialCheckpoint(checkpoint.Simulation)) return false;
        var view = _simulation.ReadView();
        var epoch = (view.SessionId, view.AttemptId);
        if (_epoch != epoch) ResetEpoch(epoch);
        _cursor = checkpoint.Cursor;
        _tailUs = checkpoint.TailUs;
        _gap = checkpoint.Gap;
        _terminal = view.Spatial!.TerminalResult is { } terminal ? (terminal.AttemptId, terminal.Id) : default;
        _visible.Clear();
        _visible.AddRange(checkpoint.Visible);
        _present(new PresentationBatch(view, Array.Empty<ExpeditionEvent>(), Array.AsReadOnly(_visible.ToArray()), _cursor,
            view.Spatial.SimulationUs + _tailUs, Frozen(view), true, true, _gap, 0, 0));
        return true;
    }

    internal bool ShouldPlay(int sequence) => _audioEpoch.Session != _epoch.Session ||
        _epoch.Attempt > _audioEpoch.Attempt || _epoch == _audioEpoch && sequence > _audioFloor;
    internal static long EventUs(ExpeditionEvent e) => e.Spatial?.AtUs ?? (long)Math.Round(e.At * 1_000_000);
    private static bool Frozen(ExpeditionReadModel view) => view.Paused || view.Management == ExpeditionManagement.Active ||
        view.Spatial!.Hold is not (ExpeditionHold.None or ExpeditionHold.DefeatFloor);
    private static bool IsFeedback(ExpeditionEvent e) => e.Kind is "ActionStarted" or "ActionResolved" or
        "ActionReleased" or "ShieldActivated" or "heal";
    private static bool Matches(ExpeditionReadModel view, ExpeditionEvent e)
    {
        var data = e.Spatial;
        if (data == null) return e.Kind == "heal"; // Confirmed rest healing belongs to the party.
        if (data.SessionId != view.SessionId || data.AttemptId != view.AttemptId) return false;
        return data.EncounterId == view.Spatial!.EncounterId || e.Kind == "ShieldActivated" ||
            e.Kind == "ActionResolved" && data.Action?.Profile == ExpeditionActionProfile.Infusion;
    }
}
