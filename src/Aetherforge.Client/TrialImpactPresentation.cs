using Aetherforge.Domain.NavigationTrial;
using System;
using System.Collections.Generic;
using System.Linq;

internal sealed class TrialImpactPresentation
{
    internal const long CueUs = 250000;
    internal const long NumberUs = 650000;
    internal sealed record Snapshot(long Generation, int Cursor, int[] Hp, TrialImpact[] Active, int Summarized);
    private readonly List<TrialImpact> _active = new();
    private readonly int[] _hp = new int[4];
    internal long Generation { get; private set; }
    internal int Cursor { get; private set; }
    internal int Summarized { get; private set; }
    internal IReadOnlyList<TrialImpact> Active => _active;
    internal int Hp(int actor) => _hp[actor];

    internal void Bind(TrialEncounter? encounter)
    {
        Generation = encounter?.Generation ?? 0;
        Cursor = encounter?.ResultCount ?? 0;
        Summarized = 0;
        _active.Clear();
        for (int id = 0; id < _hp.Length; id++) _hp[id] = encounter?.Hp(id) ?? 0;
    }

    internal void Consume(IReadOnlyList<TrialImpact> batch, long now, Action<TrialImpact,string>? trace)
    {
        foreach (var result in batch)
        {
            if (result.Generation != Generation || result.Sequence <= Cursor) continue;
            if (result.Sequence != Cursor + 1 || _hp[result.Target] != result.Before || result.AtUs > now)
                throw new InvalidOperationException("Impact batch is inconsistent with its presentation cursor.");
            _hp[result.Target] = result.After;
            Cursor = result.Sequence;
            if (result.Cancelled) trace?.Invoke(result, "Cancelled");
            else if (now - result.AtUs > CueUs)
            {
                Summarized++;
                trace?.Invoke(result, "Expired");
            }
            else
            {
                _active.Add(result);
                trace?.Invoke(result, result.Delta == 0 ? "Diagnostic" : "Contact");
            }
        }
    }

    internal void Expire(long now)
    {
        if (_active.Count > 0) _active.RemoveAll(result => now - result.AtUs >= NumberUs);
    }

    internal Snapshot Checkpoint() => new(Generation, Cursor, (int[])_hp.Clone(), _active.ToArray(), Summarized);

    internal void Restore(Snapshot snapshot, TrialEncounter? encounter)
    {
        if (snapshot.Generation != (encounter?.Generation ?? 0) || snapshot.Cursor != (encounter?.ResultCount ?? 0) ||
            encounter != null && Enumerable.Range(0, _hp.Length).Any(id => snapshot.Hp[id] != encounter.Hp(id)))
            throw new InvalidOperationException("Impact cursor belongs to another encounter state.");
        Generation = snapshot.Generation;
        Cursor = snapshot.Cursor;
        Summarized = snapshot.Summarized;
        snapshot.Hp.CopyTo(_hp, 0);
        _active.Clear();
        _active.AddRange(snapshot.Active);
    }
}
