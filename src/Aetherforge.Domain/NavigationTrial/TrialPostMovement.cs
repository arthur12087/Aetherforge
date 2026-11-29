using System.Collections.Generic;

namespace Aetherforge.Domain.NavigationTrial
{
    public sealed partial class TrialSimulation
    {
        // The encounter shares the continuous solver without advancing macro
        // waypoints, or charging march recovery against its own post search.
        internal static TrialSimulation PostMovement(TrialSimulation march)
        {
            var sim = new TrialSimulation(march.Grid, march.Branch) { _postMovement = true };
            foreach (var actor in sim.Actors)
            {
                var source = march.Actors[actor.Id];
                var at = source.At().Rounded;
                actor.Anchor = actor.SafeAnchor = actor.Goal = at;
                actor.Heading = source.Heading;
                actor.Route = new List<TrialPoint> { at };
                actor.Search = null;
                actor.State = "Arrived";
            }
            return sim;
        }

        internal TrialPoint EndPostIntent(int id, bool blocked)
        {
            var actor = Actors[id];
            var prefix = new List<TrialPoint> { actor.Anchor };
            if (actor.SegmentUs > 0) prefix.Add(actor.Route[actor.Index]);
            bool retreat = actor.SegmentUs > 0 && (actor.Reversing || blocked);
            SetNorthRoute(actor, prefix, actor.SegmentUs);
            actor.Reversing = retreat;
            _plan = null;
            return retreat ? actor.Anchor : actor.Goal;
        }

        internal void PublishPostPath(int id, List<TrialPoint> path)
        {
            SetNorthRoute(Actors[id], new List<TrialPoint>(path), 0);
            _plan = null;
        }
    }
}
