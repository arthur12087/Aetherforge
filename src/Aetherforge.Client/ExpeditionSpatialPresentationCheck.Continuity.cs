using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Aetherforge.Domain;
using Godot;

public partial class ExpeditionSpatialPresentationCheck
{
    private object? _continuity;

    /// <summary>
    /// Dense 60 Hz pass over a fresh attempt (march, first fights, returns to rest).
    /// Every bone of each ally is sampled per frame in skeleton space, so travel and
    /// heading are excluded. A clip change is any change of the presented clip or
    /// cue. A pose jump is the change frame moving a bone further than the clips
    /// themselves do (99th percentile of frames outside crossfades); crossfade
    /// frames, which also carry the new clip's own motion, may not exceed the
    /// fastest in-clip frame. Uses only Pose and the skeleton, so the same pass
    /// also measures builds without crossfades.
    /// </summary>
    private async Task CheckPoseContinuity()
    {
        Sim.Execute(new RouteCommand(Guid.NewGuid().ToString("N"), Sim.SessionId, Sim.AttemptId, RouteAction.RestartRoute));
        var party = (ExpeditionActor[])Field(typeof(ExpeditionStage), "_party").GetValue(Stage)!;
        var rigs = party.Select(actor => (TrialAllyVisual)Field(typeof(ExpeditionActor), "_rig").GetValue(actor)!).ToArray();
        var skeletons = rigs.Select(rig => (Skeleton3D)Field(typeof(TrialAllyVisual), "_skeleton").GetValue(rig)!).ToArray();
        Vector3[] Joints(int a) => Enumerable.Range(0, skeletons[a].GetBoneCount())
            .Select(bone => skeletons[a].GetBoneGlobalPose(bone).Origin).ToArray();
        var previous = new Vector3[rigs.Length][];
        var poses = rigs.Select(rig => rig.Pose).ToArray();
        var open = new int[rigs.Length];
        Array.Fill(open, -1);
        var other = new List<double>();
        var changes = new List<(int Ally, string From, string To, double First, double Window, long AtUs)>();
        for (int i = 0; i < 60 * 45; i++)
        {
            if (i % 120 == 0) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            var frame = Step(1.0 / 60, null);
            for (int a = 0; a < rigs.Length; a++)
            {
                var joints = Joints(a);
                var pose = rigs[a].Pose;
                bool reset = frame.Reset || previous[a] == null;
                double step = reset ? 0 : joints.Zip(previous[a]!, (x, y) => (double)x.DistanceTo(y)).Max();
                if (reset) open[a] = -1;
                else if (pose.Clip != poses[a].Clip || pose.Cue != poses[a].Cue)
                {
                    changes.Add((a, poses[a].Clip, pose.Clip, step, step, frame.View.Spatial!.SimulationUs));
                    open[a] = changes.Count - 1;
                }
                else if (open[a] >= 0 && pose.BlendFrom != null)
                    changes[open[a]] = changes[open[a]] with { Window = Math.Max(changes[open[a]].Window, step) };
                else
                {
                    open[a] = -1;
                    other.Add(step);
                }
                previous[a] = joints;
                poses[a] = pose;
            }
        }
        var sorted = other.Order().ToArray();
        double p99 = sorted[(int)Math.Ceiling(sorted.Length * .99) - 1];
        var worst = changes.OrderByDescending(c => c.Window).FirstOrDefault();
        double Percentile(IEnumerable<double> values, double q)
        {
            var data = values.Order().ToArray();
            return data.Length == 0 ? 0 : data[(int)Math.Ceiling(data.Length * q) - 1];
        }
        _continuity = new
        {
            frames = 60 * 45, hz = 60, clipP99M = p99, clipMaxM = sorted[^1], transitions = changes.Count,
            changeFrameP95M = Percentile(changes.Select(c => c.First), .95), changeFrameMaxM = changes.Max(c => c.First),
            windowP95M = Percentile(changes.Select(c => c.Window), .95), windowMaxM = worst.Window,
            worst = new { worst.Ally, worst.From, worst.To, worst.AtUs },
            overP99 = changes.Count(c => c.Window > p99),
            kinds = changes.GroupBy(c => c.From + "->" + c.To).Select(g => new { g.Key, count = g.Count(),
                changeFrameMaxM = g.Max(c => c.First), windowMaxM = g.Max(c => c.Window) }).OrderBy(k => k.Key).ToArray()
        };
        Check(changes.Count >= 20 && changes.Any(c => c.To.StartsWith("attack") || c.To == "cast_heal") &&
            changes.Any(c => c.To == "march") && changes.Any(c => c.To == "idle"),
            $"Pose continuity pass covers march, actions and returns to rest ({changes.Count} clip changes)");
        double firstMax = changes.Max(c => c.First);
        Check(firstMax <= p99 && worst.Window <= sorted[^1], $"No pose jump at clip changes: change frame max {firstMax:0.000} m " +
            $"<= in-clip p99 {p99:0.000} m; crossfade frames max {worst.Window:0.000} m <= in-clip max {sorted[^1]:0.000} m per 60 Hz frame");
    }
}
