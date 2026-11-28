using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Aetherforge.Domain.NavigationTrial
{
    public readonly struct TrialRational
    {
        public readonly BigInteger X,Z,D;
        public TrialRational(BigInteger x,BigInteger z,BigInteger d) { X=x;Z=z;D=d; }
        public TrialRational(TrialPoint p) : this(p.X,p.Z,1) { }
        public bool SamePosition(TrialRational other) => X * other.D == other.X * D && Z * other.D == other.Z * D;
        public TrialPoint Rounded => new TrialPoint((long)(X/D),(long)(Z/D));
        public double MetresX => (double)X/(double)D/1000000;
        public double MetresZ => (double)Z/(double)D/1000000;
        public override string ToString() => $"{X}/{D},{Z}/{D}";
        public static TrialRational Blend(TrialRational a,TrialRational b,long t,long duration)
        {
            if(duration==0||t>=duration)return b;
            if(t<=0)return a;
            BigInteger d=a.D*b.D*duration;
            return Reduced(a.X*b.D*(duration-t)+b.X*a.D*t,a.Z*b.D*(duration-t)+b.Z*a.D*t,d);
        }
        internal static TrialRational Blend(TrialRational a, TrialRational b, BigInteger elapsed, BigInteger duration) =>
            Reduced(a.X*b.D*(duration-elapsed)+b.X*a.D*elapsed, a.Z*b.D*(duration-elapsed)+b.Z*a.D*elapsed, a.D*b.D*duration);
        private static TrialRational Reduced(BigInteger x, BigInteger z, BigInteger d)
        {
            var divisor = BigInteger.GreatestCommonDivisor(d, BigInteger.GreatestCommonDivisor(x, z));
            return new TrialRational(x/divisor, z/divisor, d/divisor);
        }
        public static bool Swept(TrialRational a,TrialRational a1,TrialRational b,TrialRational b1,long radius=800000)
        {
            BigInteger d=a.D*a1.D*b.D*b1.D;
            BigInteger x=a.X*(d/a.D)-b.X*(d/b.D), z=a.Z*(d/a.D)-b.Z*(d/b.D);
            BigInteger vx=a1.X*(d/a1.D)-b1.X*(d/b1.D)-x, vz=a1.Z*(d/a1.D)-b1.Z*(d/b1.D)-z;
            BigInteger l=vx*vx+vz*vz,dot=-(x*vx+z*vz),r=(BigInteger)radius*radius*d*d;
            if(l==0||dot<=0)return x*x+z*z>=r;
            if(dot>=l)return (x+vx)*(x+vx)+(z+vz)*(z+vz)>=r;
            BigInteger cross=x*vz-z*vx;
            return cross*cross>=r*l;
        }
    }

    public sealed class TrialActor
    {
        private const long SpeedMicrometresPerSecond = 2800000;
        internal long Speed = SpeedMicrometresPerSecond;
        internal static readonly TrialFraction RecoveryProgressThresholdUs = new TrialFraction(100000L * 1000000, SpeedMicrometresPerSecond);
        internal TrialFraction ProgressThresholdUs => Speed == SpeedMicrometresPerSecond
            ? RecoveryProgressThresholdUs : new TrialFraction(100000L * 1000000, Speed);
        public int Id;
        public List<TrialPoint> Route=new List<TrialPoint>();
        public int Index=1;
        public long SegmentUs, PendingSince, BlockedUs, WaitUs, RequestKey;
        public TrialPoint Anchor,Goal,SafeAnchor,Heading=new TrialPoint(1000000,0);
        public string State="PathPending";
        public int Recovery;
        internal TrialFraction RecoveryProgressUs;
        internal bool Retrying;
        public bool Reversing,ReplanTail,LeashReturning;
        internal bool ReverseFromWaypoint;
        internal bool Removed;
        public TrialSearch? Search;
        public bool Arrived => Removed || Route.Count>0 && Index>=Route.Count && !ReplanTail;
        private TrialFraction TravelUs => new TrialFraction(TrialPoint.Length(Route[Index-1],Route[Index])*1000000, Speed);
        public long Duration => Route.Count>Index ? TravelUs.Ceiling() : 0;
        public TrialRational At(long extra=0)
        {
            if(Route.Count<=Index)return new TrialRational(Anchor);
            var p=Route[Index-1];var q=Route[Index];
            var duration = TravelUs;
            TrialFraction phase = SegmentUs + (Reversing ? -extra : extra);
            if (Reversing && ReverseFromWaypoint) phase += duration - duration.Ceiling();
            if (phase <= 0) return new TrialRational(p);
            if (phase >= duration) return new TrialRational(q);
            var progress = phase / duration;
            return TrialRational.Blend(new TrialRational(p), new TrialRational(q), progress.Numerator, progress.Denominator);
        }
        internal TrialTrajectory Trajectory(long now)
        {
            var from = At();
            if (Removed || Index >= Route.Count) return new TrialTrajectory(from, from, now, now);
            var duration = TravelUs;
            var remaining = Reversing
                ? SegmentUs + (ReverseFromWaypoint ? duration - duration.Ceiling() : (TrialFraction)0)
                : duration - SegmentUs;
            var to = new TrialRational(Route[Reversing ? Index - 1 : Index]);
            return remaining > 0 ? new TrialTrajectory(from, to, now, now + remaining) :
                new TrialTrajectory(from, from, now, now);
        }
        public void Move(long us)
        {
            if(Route.Count<=Index)return;
            Heading=new TrialPoint(Route[Index].X-Route[Index-1].X,Route[Index].Z-Route[Index-1].Z);
            if(Reversing)
            {
                RecoveryProgressUs = 0;
                Heading=new TrialPoint(-Heading.X,-Heading.Z);SegmentUs=Math.Max(0,SegmentUs-us);
                State="RecoveryBacktrack";
                if(SegmentUs==0)
                {
                    Anchor=Route[Index-1];
                    if(LeashReturning&&Index>1){Index--;SegmentUs=Duration;ReverseFromWaypoint=true;}
                    else {Reversing=false;ReverseFromWaypoint=false;Route.Clear();Index=1;State=LeashReturning?"LeashReturned":"PathPending";}
                }
                return;
            }
            if (Recovery > 0 || Retrying)
            {
                // The integer arrival tick can include a stationary fraction.
                // Count only the analytically travelled part of this segment.
                var remaining = TravelUs - SegmentUs;
                RecoveryProgressUs += remaining < us ? remaining : us;
                if (RecoveryProgressUs >= ProgressThresholdUs)
                {
                    Recovery = 0;
                    RecoveryProgressUs = 0;
                    Retrying = false;
                }
            }
            SegmentUs+=us;
            if(SegmentUs>=Duration){Anchor=Route[Index];Index++;SegmentUs=0;}
            State=Arrived?"Arrived":"Moving";BlockedUs=0;
        }
        public TrialActor Clone() {
            var a=(TrialActor)MemberwiseClone();a.Route=new List<TrialPoint>(Route);a.Search=Search?.Clone();return a;
        }
        public Dictionary<TrialPoint,long> Witnesses()
        {
            var result=new Dictionary<TrialPoint,long>();
            if(Route.Count==0){result[Anchor]=0;return result;}
            var p=At().Rounded;
            int prev=Math.Min(Index-1,Route.Count-1);
            long d=TrialPoint.Length(p,Route[prev])+4;
            result[Route[prev]]=d;
            for(int i=prev-1;i>=0;i--){d+=TrialPoint.Length(Route[i],Route[i+1]);result[Route[i]]=d;}
            if(Index<Route.Count) {
                d=TrialPoint.Length(p,Route[Index])+4;result[Route[Index]]=d;
                for(int i=Index+1;i<Route.Count;i++){d+=TrialPoint.Length(Route[i-1],Route[i]);result[Route[i]]=d;}
            }
            return result;
        }
    }

    // Volatile, isolated pilot state. Does not serialize or touch production saves.
    public sealed partial class TrialSimulation
    {
        private sealed class MotionSpan
        {
            public long Start,Duration;
            public TrialRational[] From=Array.Empty<TrialRational>(),To=Array.Empty<TrialRational>();
            internal TrialTrajectory[] Paths=Array.Empty<TrialTrajectory>();
        }
        private List<MotionSpan> _motion=new List<MotionSpan>();
        private long[,] _pairBounds=new long[3,3];
        // Volatile certificates are issued only after a geometric witness or a
        // Lipschitz carry. Immutable provenance binds each bound to its endpoints;
        // a copied numeric cache alone is never a safety certificate.
        private sealed class PairCertificate
        {
            internal readonly TrialRational A,B;
            internal readonly long Bound;
            internal PairCertificate(TrialRational a,TrialRational b,long bound){A=a;B=b;Bound=bound;}
            private static bool Same(TrialRational a,TrialRational b)=>a.X*b.D==b.X*a.D&&a.Z*b.D==b.Z*a.D;
            internal bool Matches(TrialRational a,TrialRational b,long bound)=>Bound==bound&&Same(A,a)&&Same(B,b);
        }
        private PairCertificate?[,] _pairCertificates=new PairCertificate?[3,3];
        public readonly TrialGrid Grid;
        public TrialBranch Branch { get; private set; }
        public TrialMacroSearch? MacroSelection { get; private set; }
        public TrialActor[] Actors { get; private set; }
        public long TimeUs { get; private set; }
        private long _inputUs;
        public long MapGeneration { get; private set; }=1;
        public int Phase { get; private set; }
        public bool Paused { get; set; }
        public string Hold { get; private set; }="";
        public bool Complete => Phase>=_finishPhase;
        public List<int> Reservations { get; private set; }=new List<int>();
        public int ReservationDirection { get; private set; }
        // Measured pilot calibration within C2's <=8192 expansion ceiling.
        public int Budget { get; set; }=512;
        public bool Obstructed { get; set; }
        public int LastExpansions { get; private set; }
        public int PeakReservations { get; private set; }
        public long CohesionWaits { get; private set; }
        public long CollisionWaits { get; private set; }
        public int LeashedActor { get; private set; }=-1;
        public int DelayedActor { get; set; }=-1;
        public long DelayUntilUs { get; set; }
        private TrialRect _leashArea;
        private int _cursor;
        private TrialPoint[] _stops;
        private bool _regroupRequested,_regrouping,_resumeAfterRegroup;
        private bool _postMovement;
        private int _finishPhase = 10;
        private bool _expeditionLeg;
        private long _regroupUs;
        private TrialPoint[] _originalGoals=Array.Empty<TrialPoint>();
        private static readonly TrialPoint[] NorthStops = CreateStops(20.8m), SouthStops = CreateStops(6m);

        private static TrialPoint[] CreateStops(decimal bendZ) => new[]
        {
            TrialPoint.M(11,18), TrialPoint.M(17,8), TrialPoint.M(21,14),
            TrialPoint.M(21,bendZ), TrialPoint.M(23.6m,bendZ), TrialPoint.M(30.4m,bendZ), TrialPoint.M(33,bendZ),
            TrialPoint.M(33,14), TrialPoint.M(41.5m,14), TrialPoint.M(50,14)
        };

        private static TrialPoint[] Stops(TrialBranch branch) => branch == TrialBranch.North ? NorthStops : SouthStops;

        internal static TrialPoint GoalAt(TrialBranch branch, int phase, int actor)
        {
            var goal = Stops(branch)[phase];
            bool lane = branch == TrialBranch.North && phase >= 3 && phase <= 6;
            return new TrialPoint(goal.X - (lane ? actor * 1000000 : actor == 0 ? 0 : 1000000),
                goal.Z + (lane ? 0 : actor == 1 ? 800000 : actor == 2 ? -800000 : 0));
        }

        public TrialSimulation(TrialGrid grid) : this(grid, 25600000, 28000000) { }

        public TrialSimulation(TrialGrid grid, long northCost, long southCost) : this(grid, TrialBranch.North)
        {
            MacroSelection = new TrialMacroSearch(northCost, southCost);
        }

        public TrialSimulation(TrialGrid grid,TrialBranch branch)
        {
            Grid=grid;Branch=branch;
            _stops=(TrialPoint[])Stops(branch).Clone();
            Actors=new[]{new TrialActor{Id=0,Anchor=TrialPoint.M(4,14)},new TrialActor{Id=1,Anchor=TrialPoint.M(3,15)},new TrialActor{Id=2,Anchor=TrialPoint.M(3,13)}};
            foreach(var a in Actors)a.SafeAnchor=a.Anchor;
            for(int i=0;i<3;i++)for(int j=0;j<3;j++)_pairBounds[i,j]=i==j?0:long.MaxValue;
            Request();
        }

        internal static TrialSimulation ExpeditionLeg(TrialGrid grid, int stage, TrialBranch branch,
            TrialActor[]? survivors, int livingMask, bool returnToRally)
        {
            int start = returnToRally ? ExpeditionStops[stage] - 1 : stage == 0 ? 0 : ExpeditionStops[stage - 1];
            var sim = new TrialSimulation(grid, branch)
            {
                Phase = start,
                _finishPhase = ExpeditionStops[stage],
                _expeditionLeg = true,
                MacroSelection = stage == 2 && !returnToRally ? new TrialMacroSearch(25600000, 28000000, reserveRally: true) : null
            };
            foreach (var actor in sim.Actors)
            {
                int id = actor.Id;
                if (survivors != null)
                {
                    var source = survivors[id];
                    actor.Anchor = source.Anchor;
                    actor.SegmentUs = source.SegmentUs;
                    actor.Index = source.Index;
                    actor.Route = new List<TrialPoint>(source.Route);
                    actor.Heading = source.Heading;
                }
                else if (start > 0) actor.Anchor = GoalAt(branch, start - 1, id);
                actor.SafeAnchor = actor.Goal = actor.Anchor;
                actor.Search = null;
                actor.Speed = 2400000;
                actor.Removed = (livingMask & (1 << id)) == 0;
                if (actor.Removed)
                {
                    actor.Goal = actor.Route.Count > 0 ? actor.Route[actor.Route.Count - 1] : actor.Anchor;
                    actor.State = "Withdrawn";
                }
            }
            sim.Request();
            return sim;
        }

        private static readonly int[] ExpeditionStops = { 1, 2, 8, 9, 10 };

        private void Request()
        {
            if(Complete)return;
            foreach(var a in Actors)RequireRequestCapacity(a);
            foreach(var a in Actors.Where(a=>!a.Removed))a.Goal=GoalAt(Branch,Phase,a.Id);
            foreach(var a in Actors)
            {
                if(a.Removed)continue;
                if (_expeditionLeg && a.SegmentUs > 0)
                {
                    // Retain the current segment when leaving a combat post.
                    // Search starts from its endpoint, keeping the exact pose.
                    var next = a.Route[a.Index];
                    SetNorthRoute(a, new List<TrialPoint> { a.Anchor, next }, a.SegmentUs);
                    a.Goal = GoalAt(Branch, Phase, a.Id);
                    Replan(a, next);
                    a.ReplanTail = true;
                    continue;
                }
                a.Search=new TrialSearch(Grid,a.Anchor,a.Goal,Branch,NextRequest(a),ReservedMarchGoals(a));
                a.Route.Clear();a.Index=1;a.SegmentUs=0;a.PendingSince=TimeUs;a.State="PathPending";
            }
        }
        public void Advance(long elapsedUs)
        {
            if (elapsedUs < 0) throw new ArgumentOutOfRangeException(nameof(elapsedUs));
            if (Paused || Hold.Length > 0 || Complete || NorthReturnStage == TrialNorthReturnStage.Returned || elapsedUs == 0) return;
            long end = checked(TimeUs + elapsedUs);
            while (TimeUs < end && Hold.Length == 0 && !Complete && NorthReturnStage != TrialNorthReturnStage.Returned)
            {
                if (TimeUs % 50000 == 0)
                {
                    _motion = new List<MotionSpan>();
                    _intentWaitPriority = Actors.Select(a => Math.Max(a.WaitUs, a.BlockedUs)).ToArray();
                    _tickMoving = PrepareTick();
                    if (Hold.Length > 0) break;
                }

                long boundary = checked(TimeUs - TimeUs % 50000 + 50000);
                long limit = Math.Min(end, boundary);
                if (_tickMoving) AdvanceMotion(limit, boundary);
                else TimeUs = limit;
                _clockWitnessUs = TimeUs;

                if (TimeUs == boundary)
                {
                    if (_tickMoving && Hold.Length == 0) FinishTick();
                    _tickMoving = false;
                }
            }
            // Preserve the existing terminal residue diagnostic (R71-1).
            _inputUs = Complete && !_expeditionLeg ? end - TimeUs : 0;
        }

        private bool PrepareTick()
        {
            if (_postMovement) return true;
            if (Phase == 3 && MacroSelection is TrialMacroSearch selection && !selection.Choice.HasValue)
            {
                LastExpansions = 0;
                if (TimeUs % 100000 == 0)
                {
                    selection.RestartIfRequestsChanged(Actors, TimeUs);
                    if (selection.Ready)
                    {
                        foreach (var actor in Actors) RequireRequestCapacity(actor);
                        if (Branch != selection.Candidate)
                        {
                            _pairCertificates = new PairCertificate?[3, 3];
                            for (int i = 0; i < Actors.Length; i++)
                                for (int j = 0; j < Actors.Length; j++)
                                    _pairBounds[i, j] = i == j ? 0 : long.MaxValue;
                        }
                        Branch = selection.Candidate;
                        _stops = (TrialPoint[])Stops(Branch).Clone();
                        selection.Commit(TimeUs);
                        Request();
                    }
                    else
                    {
                        (LastExpansions, Hold) = selection.Advance(Grid, Actors, TimeUs, Budget);
                    }
                }
                if (!selection.Choice.HasValue)
                {
                    return false;
                }
            }
            if (!PrepareNorthReturn()) return false;
            if (_northAlternativePending != 0) TryNorthAlternatives();
            if(_regroupRequested){_regroupRequested=false;StartRegroup();}
            if(TimeUs%100000==0) SearchRound();
            return Hold.Length == 0;
        }

        private void FinishTick()
        {
            if (_postMovement) return;
            if (_northReturn != null) { FinishNorthReturn(); return; }
            if(Actors.All(a=>a.Arrived))
            {
                if(_regrouping){if(_resumeAfterRegroup)ResumeOriginalGoals();}
                else
                {
                    Phase++;
                    if(Phase==1||Phase==2||Phase==8||Phase==9)foreach(var a in Actors)a.SafeAnchor=a.Anchor;
                    if (Phase == 3 && MacroSelection != null)
                    {
                        MacroSelection.Begin(TimeUs, Actors);
                        foreach (var actor in Actors) actor.Search = null;
                    }
                    else Request();
                }
            }
        }
        private void SearchRound()
        {
            LastExpansions=0;
            foreach(var a in Actors)
                if(a.Search!=null&&a.Search.RequestKey!=a.RequestKey)
                {
                    // Invalidation cancels before expansion/publication, including Found results.
                    bool tail=a.ReplanTail&&a.Route.Count>0&&a.Index<=a.Route.Count;
                    a.Search=null;a.ReplanTail=false;
                    a.State=a.Route.Count>a.Index?"Moving":"RequestCancelled";
                    if(a.Route.Count==0)Replan(a,a.Anchor);
                    else if(tail){Replan(a,a.Route[Math.Min(a.Index,a.Route.Count-1)]);a.ReplanTail=true;}
                }
            int idle=0;
            while(LastExpansions<Budget && idle<Actors.Length)
            {
                var a=Actors[_cursor];_cursor=(_cursor+1)%Actors.Length;
                if(a.Search?.Status!=TrialSearchStatus.Pending){idle++;continue;}
                int used=a.Search.Expand(Grid,1);LastExpansions+=used;idle=0;
            }
            foreach(var a in Actors)
            {
                if(a.Search==null)continue;
                if(a.Search.Status==TrialSearchStatus.Found && a.Route.Count==0)
                {
                    if (!PreservesNorthPrefix(a,a.Search.Path))
                    {
                        a.State="Blocked";
                        Recover(a,100000);
                        continue;
                    }
                    a.Route=new List<TrialPoint>(a.Search.Path);a.Index=1;a.SegmentUs=0;a.State="Moving";
                }
                else if(a.Search.Status==TrialSearchStatus.Found && a.ReplanTail && a.Index<=a.Route.Count)
                {
                    if (PreservesNorthPrefix(a,a.Search.Path))
                        a.Route=a.Route.Take(a.Index+1).Concat(a.Search.Path.Skip(1)).ToList();
                    else
                        a.Search=null; // The confirmed forward prefix remains usable.
                    a.ReplanTail=false;
                }
                else if(a.Search.Status==TrialSearchStatus.Pending && TimeUs-a.PendingSince>=2000000)
                {Hold="NavigationBudgetExceeded";return;}
                else if(a.Search.Status==TrialSearchStatus.NoPath) {a.State="NoPath";Recover(a,100000);}
            }
        }
        private static bool InLane(TrialRational p)=>p.X>=22500000*p.D&&p.X<=31500000*p.D&&p.Z>=20000000*p.D&&p.Z<=21600000*p.D;
        private static int Direction(TrialActor a,TrialRational p)
        {
            long dx=a.Route.Count>a.Index?a.Route[a.Index].X-a.Route[a.Index-1].X:0;
            int sign=Math.Sign(dx);
            if(sign==0)sign=(a.Goal.X*p.D).CompareTo(p.X);
            return (sign==0?1:sign)*(a.Reversing?-1:1);
        }
        private bool NearEntrance(TrialActor a,TrialRational p)=>Branch==TrialBranch.North&&p.Z>=20000000*p.D&&p.Z<=21600000*p.D&&
            (InLane(p)||EntranceDistance(a,p)<=1000000);
        private static long EntranceDistance(TrialActor a,TrialRational p)=>(long)BigInteger.Abs(p.X/p.D-(Direction(a,p)>0?22500000:31500000));
        public TrialRational PresentationPosition(int actor) => Actors[actor].At();

        public TrialRational AppliedPosition(int actor, TrialFraction at)
        {
            if (at.CompareTo(TimeUs) == 0) return Actors[actor].At();
            foreach (var span in _motion)
                if (at >= span.Start && at <= checked(span.Start + span.Duration))
                    return span.Paths[actor].At(at);
            throw new ArgumentOutOfRangeException(nameof(at), "Outside the retained motion window");
        }
        public long DistanceBound(TrialActor a,TrialActor b)
        {
            int i=Math.Min(a.Id,b.Id),j=Math.Max(a.Id,b.Id);
            long bound=_pairBounds[i,j];
            return bound<=8000000&&_pairCertificates[i,j]?.Matches(Actors[i].At(),Actors[j].At(),bound)==true?bound:FreshDistanceBound(a,b);
        }
        private long FreshDistanceBound(TrialActor a,TrialActor b)
        {
            var p=a.At().Rounded;var q=b.At().Rounded;
            long direct=Grid.DistanceCertificate(p,q,Branch);
            if(direct<long.MaxValue)return direct+4;
            var wa=a.Witnesses();var wb=b.Witnesses();long best=long.MaxValue;
            foreach(var kv in wa)if(wb.TryGetValue(kv.Key,out long d))best=Math.Min(best,kv.Value+d);
            return best;
        }
        public void EnableLeash(int actor,TrialRect area)
        {if(TimeUs!=0||actor<0||actor>=Actors.Length)throw new InvalidOperationException("Configure a valid pilot leash before motion");LeashedActor=actor;_leashArea=area;}
        private void Recover(TrialActor a,long us)
        {
            a.BlockedUs+=us;
            if(a.BlockedUs>=1000000 && a.Recovery==0)
            {
                a.Recovery=1;a.State="RecoveryReplan";
                if(a.Index<a.Route.Count){Replan(a,a.Route[a.Index]);a.ReplanTail=true;}
                if (InNorthRecovery(a)) RecordNorthRecovery(a, "Replan");
            }
            if(a.BlockedUs>=2000000 && a.Recovery==1)
            {
                a.Recovery=2;a.State="RecoveryAlternative";
                if (InNorthRecovery(a))
                {
                    _northAlternativePending |= 1 << a.Id;
                    RecordNorthRecovery(a, "AlternativeDue");
                }
                else if(a.Index<a.Route.Count && a.SegmentUs>0 && !Reservations.Contains(a.Id) && !_physicalHolders.Contains(a.Id) &&
                    TrialPoint.Length(a.Anchor,a.At().Rounded)<=MaximumNorthDetour)a.Reversing=true;
            }
            if(a.BlockedUs>=5000000 && a.Recovery==2)
            {
                a.Recovery=3;a.State="RecoveryRegroup";
                if (!NorthOccupied && _northReturn == null) _regroupRequested=true;
                if (InNorthRecovery(a)) RecordNorthRecovery(a, NorthOccupied || _northReturn != null ? "RegroupDeferred" : "Regroup");
            }
            if(a.BlockedUs>=8000000 || (a.Retrying&&a.BlockedUs>=1000000))
            {
                if (Hold.Length == 0 && InNorthRecovery(a)) RecordNorthRecovery(a, Obstructed ? "ObstructedHold" : "NoProgressHold");
                Hold="NavigationBlocked";
            }
        }
        private void StartRegroup()
        {
            _regrouping=true;_regroupUs=5000000;_originalGoals=Actors.Select(a=>a.Goal).ToArray();
            foreach(var a in Actors)
            {
                a.Goal=a.SafeAnchor;a.ReplanTail=false;a.Search=null;
                if(a.Index<a.Route.Count&&a.SegmentUs>0)a.Reversing=true;
                else {a.Route.Clear();a.Index=1;a.SegmentUs=0;Replan(a,a.Anchor);}
            }
        }
        private void ResumeOriginalGoals()
        {
            _regrouping=false;_resumeAfterRegroup=false;
            foreach(var a in Actors){a.Goal=_originalGoals[a.Id];a.Route.Clear();a.Index=1;a.SegmentUs=0;a.BlockedUs=0;a.Recovery=0;a.RecoveryProgressUs=0;Replan(a,a.Anchor);}
        }
        private void Replan(TrialActor a,TrialPoint from)
        {
            a.Search=new TrialSearch(Grid,from,a.Goal,Branch,NextRequest(a),ReservedMarchGoals(a));a.PendingSince=TimeUs;
        }

        private TrialPoint[] ReservedMarchGoals(TrialActor actor)
        {
            // In the open rooms, all final rally posts must stay traversable
            // even when a rear role reaches its post before the guard.
            bool rally = _expeditionLeg && (Phase < 3 || Phase > 6);
            return Actors.Where(other => rally ? other != actor && !other.Removed : other.Id < actor.Id)
                .Select(other => other.Goal).ToArray();
        }
        private static void RequireRequestCapacity(TrialActor a)
        {if(a.RequestKey>=long.MaxValue-1)throw new InvalidOperationException("Navigation request identity exhausted");}
        private static long NextRequest(TrialActor a){RequireRequestCapacity(a);return checked(++a.RequestKey);}
        public bool Resume()
        {
            if(Hold.Length==0)return false;
            if (Phase == 3 && MacroSelection is TrialMacroSearch selection && !selection.Choice.HasValue)
            {
                selection.RestartIfRequestsChanged(Actors, TimeUs);
                if (selection.Reason == "BothUnavailable") return false;
                selection.Resume(TimeUs);
            }
            Hold="";
            foreach(var a in Actors){a.BlockedUs=0;a.PendingSince=TimeUs;a.RecoveryProgressUs=0;a.Retrying=true;}
            if(_regrouping){if(Actors.All(a=>a.Arrived))ResumeOriginalGoals();else _resumeAfterRegroup=true;}
            return true;
        }
        public TrialSimulation Checkpoint() {
            var c=(TrialSimulation)MemberwiseClone();c.Actors=Actors.Select(a=>a.Clone()).ToArray();c.Reservations=new List<int>(Reservations);c._stops=(TrialPoint[])_stops.Clone();c._pairBounds=(long[,])_pairBounds.Clone();c._originalGoals=(TrialPoint[])_originalGoals.Clone();
            c._pairCertificates=(PairCertificate?[,])_pairCertificates.Clone();
            c.MacroSelection=MacroSelection?.Clone();
            c._motion=_motion.Select(s=>new MotionSpan{Start=s.Start,Duration=s.Duration,
                From=(TrialRational[])s.From.Clone(),To=(TrialRational[])s.To.Clone(),Paths=(TrialTrajectory[])s.Paths.Clone()}).ToList();
            c._waitUntil=(long[])_waitUntil.Clone();c._waitKeys=(long[])_waitKeys.Clone();
            c._intentWaitPriority=(long[])_intentWaitPriority.Clone();
            c._contacts=new List<TrialMovementContact>(_contacts);
            c._pendingReservations=new List<int>(_pendingReservations);c._releases=new List<TrialReservationRelease>(_releases);
            c._physicalHolders=new List<int>(_physicalHolders);
            c._northReturn=_northReturn?.Copy();
            c._northRecovery=new List<TrialNorthRecovery>(_northRecovery);
            return c;
        }
        public static TrialSimulation Restore(TrialSimulation checkpoint,TrialGrid grid,long generation=1) {
            if(checkpoint==null||grid==null)throw new InvalidOperationException("Missing navigation checkpoint/graph");
            if(checkpoint.Grid.Map.Hash!=grid.Map.Hash || checkpoint.MapGeneration!=generation)throw new InvalidOperationException("Map generation/geometry mismatch");
            if(!ReferenceEquals(checkpoint.Grid,grid))throw new InvalidOperationException("Pilot restore requires the same immutable graph instance");
            // Validate a detached candidate in full before publishing any restored state.
            var candidate=checkpoint.Checkpoint();candidate.Validate();return candidate;
        }
        private void Validate()
        {
            void Require(bool valid){if(!valid)throw new InvalidOperationException("Invalid navigation checkpoint");}
            bool Point(TrialPoint p)=>p.X>=0&&p.X<=62000000&&p.Z>=0&&p.Z<=28000000&&Grid.Map.Clear(p);
            Require(Enum.IsDefined(typeof(TrialBranch),Branch)&&MapGeneration>0&&TimeUs>=0&&TimeUs==_clockWitnessUs&&_inputUs>=0&&(_inputUs==0||Complete));
            Require(Hold==""||Hold=="NavigationBlocked"||Hold=="NavigationBudgetExceeded");
            Require(Hold.Length==0||_inputUs==0);
            Require(Phase>=0&&Phase<=_finishPhase&&_finishPhase<=_stops.Length&&_stops.Length==10&&_stops.All(Point));
            Require(Actors.Length==3&&_cursor>=0&&_cursor<3&&Budget>=0&&Budget<=8192&&DelayedActor>=-1&&DelayedActor<3&&DelayUntilUs>=0);
            Require(_pairBounds.GetLength(0)==3&&_pairBounds.GetLength(1)==3);
            Require(_pairCertificates.GetLength(0)==3&&_pairCertificates.GetLength(1)==3);
            Require(LeashedActor>=-1&&LeashedActor<3&&_regroupUs>=0&&_regroupUs<=8050000&&(_originalGoals.Length==0||_originalGoals.Length==3)&&_originalGoals.All(Point));
            Require(Reservations.Count<=3&&Reservations.Distinct().Count()==Reservations.Count&&Reservations.All(id=>id>=0&&id<3));
            Require(Reservations.Count+_physicalHolders.Count==0?ReservationDirection==0:Branch==TrialBranch.North&&Math.Abs(ReservationDirection)==1);
            Require(_physicalHolders.Distinct().Count()==_physicalHolders.Count&&_physicalHolders.All(id=>
                id>=0&&id<3&&!Reservations.Contains(id)&&!Actors[id].Removed));
            Require(PeakReservations>=Reservations.Count&&PeakReservations<=3&&CohesionWaits>=0&&CollisionWaits>=0&&LastExpansions>=0&&LastExpansions<=8192);
            Require(_waitUntil.Length==3&&_waitKeys.Length==3&&_intentWaitPriority.Length==3&&
                _waitUntil.All(t=>t>=0)&&_waitKeys.All(k=>k>=0)&&_intentWaitPriority.All(t=>t>=0));
            Require(_pendingReservations.Distinct().Count()==_pendingReservations.Count&&
                _pendingReservations.All(id=>id>=0&&id<3&&!Actors[id].Removed&&!Reservations.Contains(id)));
            Require(_contacts.All(c=>c.PublishedUs>0&&c.PublishedUs<=TimeUs&&c.Actor>=0&&c.Actor<3&&c.RequestKey>0&&
                c.Cause.Blocked&&c.Proposal.SafeThroughUs==c.PublishedUs-1));
            Require(_releases.All(r=>r.TimeUs>=0&&r.TimeUs<=TimeUs&&Math.Abs(r.Direction)==1&&r.Actor>=0&&r.Actor<3));
            Require(_northAlternativePending>=0&&_northAlternativePending<(1<<Actors.Length));
            Require(_northRecovery.All(r=>r.TimeUs>=0&&r.TimeUs<=TimeUs&&r.BlockedUs>=0&&
                Math.Abs(r.Direction)<=1&&(!r.Actor.HasValue||r.Actor>=0&&r.Actor<Actors.Length)));
            if (_northReturn is NorthReturn returning)
            {
                Require(Branch==TrialBranch.North && Math.Abs(returning.Direction)==1 &&
                    returning.Requests>0 && returning.Requests<(1<<Actors.Length) &&
                    returning.Stage>=TrialNorthReturnStage.FinishingCrossing && returning.Stage<=TrialNorthReturnStage.Returned &&
                    returning.RequestedUs>=0 && returning.RequestedUs<=TimeUs);
                Require(returning.Stage==TrialNorthReturnStage.FinishingCrossing
                    ? !returning.ReunitedUs.HasValue && (!NorthOccupied || ReservationDirection==returning.Direction)
                    : returning.ReunitedUs>=returning.RequestedUs && returning.ReunitedUs<=TimeUs &&
                      (!NorthOccupied || ReservationDirection==-returning.Direction));
                if(returning.Stage==TrialNorthReturnStage.Returned)
                    Require(returning.LegInstalled&&!NorthOccupied&&Actors.All(a=>a.Arrived));
            }
            MacroSelection?.Validate(Grid,Actors,Phase,Branch,TimeUs,Hold,Reservations.Count);
            for(int i=0;i<3;i++)
            {
                var a=Actors[i];
                Require(a.Speed == (_expeditionLeg ? 2400000 : 2800000));
                Require(a.Id==i&&a.RequestKey>0&&a.RequestKey<long.MaxValue&&a.PendingSince>=0&&a.PendingSince<=TimeUs&&a.BlockedUs>=0&&a.WaitUs>=0&&a.Recovery>=0&&a.Recovery<=3);
                Require(a.RecoveryProgressUs>=0 && a.RecoveryProgressUs<a.ProgressThresholdUs &&
                    (a.Recovery>0 || a.Retrying || a.RecoveryProgressUs.CompareTo(0)==0));
                Require(a.State=="PathPending"||a.State=="Moving"||a.State=="Arrived"||a.State=="RecoveryBacktrack"||a.State=="LeashReturned"||
                    a.State=="RequestCancelled"||a.State=="NoPath"||a.State=="LeashWitness"||a.State=="ControlledDelay"||a.State=="Blocked"||
                    a.State=="LeashReturning"||a.State=="ReservationWait"||a.State=="SeparationWait"||a.State=="CohesionWait"||
                    a.State=="RecoveryReplan"||a.State=="RecoveryAlternative"||a.State=="RecoveryRegroup"||a.State=="Withdrawn");
                Require(a.Heading.X>=-62000000&&a.Heading.X<=62000000&&a.Heading.Z>=-28000000&&a.Heading.Z<=28000000);
                Require(Point(a.Anchor)&&Point(a.Goal)&&Point(a.SafeAnchor)&&a.Index>=1&&a.Index<=Math.Max(1,a.Route.Count)&&a.SegmentUs>=0);
                Require(a.Route.All(Point));
                for(int k=1;k<a.Route.Count;k++)Require(!a.Route[k-1].Equals(a.Route[k])&&Grid.Map.Segment(a.Route[k-1],a.Route[k]));
                Require(a.Route.Count==0?a.SegmentUs==0:a.Anchor.Equals(a.Route[Math.Min(a.Index-1,a.Route.Count-1)]));
                Require(a.Index<a.Route.Count?a.SegmentUs<=a.Duration:a.SegmentUs==0);
                Require(!a.Reversing||a.Index<a.Route.Count);
                Require(!a.ReplanTail||a.Search!=null&&a.Route.Count>0&&a.Index<=a.Route.Count&&a.Search.Start.Equals(a.Route[Math.Min(a.Index,a.Route.Count-1)]));
                Require(a.Route.Count==0||a.Reversing||a.ReplanTail||a.Route[a.Route.Count-1].Equals(a.Goal));
                Require(a.Removed||!a.Arrived||a.Anchor.Equals(a.Goal));
                Require(Point(a.At().Rounded));
                if(a.Search!=null)a.Search.Validate(Grid,Branch,a.RequestKey,a.Goal);
                if(a.Search!=null&&a.Route.Count==0)Require(a.Search.Start.Equals(a.Anchor));
                for(int j=0;j<3;j++)Require(_pairBounds[i,j]>=0&&_pairBounds[i,j]==_pairBounds[j,i]);
                Require(_pairBounds[i,i]==0);
                for(int j=i+1;j<3;j++)
                {
                    var certificate=_pairCertificates[i,j];
                    Require(certificate==null?_pairBounds[i,j]==long.MaxValue:certificate.Matches(a.At(),Actors[j].At(),_pairBounds[i,j]));
                }
                for(int j=0;j<i;j++)Require(a.Removed||Actors[j].Removed||TrialRational.Swept(a.At(),a.At(),Actors[j].At(),Actors[j].At()));
            }
            if(_plan!=null)Require(_tickMoving&&_plan.Start<TimeUs&&TimeUs<_plan.End&&_plan.IsCurrent(this));
            if(Hold.Length==0&&LeashedActor<0)
                for(int i=0;i<3;i++)for(int j=i+1;j<3;j++)Require(Actors[i].Removed||Actors[j].Removed||FreshDistanceBound(Actors[i],Actors[j])<=8000000);
            for(int k=0;k<Reservations.Count;k++)
            {
                var a=Actors[Reservations[k]];
                Require(ReservationDirection>0?a.At().X>=22500000*a.At().D:a.At().X<=31500000*a.At().D);
                Require(!a.Reversing&&(!InLane(a.At())||a.Arrived||Direction(a,a.At())==ReservationDirection));
                if(k>0){var ahead=Actors[Reservations[k-1]].At();var p=a.At();Require(!InLane(ahead)||!InLane(p)||ReservationDirection*(ahead.X*p.D-p.X*ahead.D)>=800000*ahead.D*p.D);}
            }
        }
        public string Fingerprint => $"{Grid.Map.Hash}:{MapGeneration}:{TimeUs}:{_inputUs}:{Phase}:{Branch}:{Hold}:{Paused}:{_cursor}:{ReservationDirection}:{string.Join(",",Reservations)}:{Budget}:{Obstructed}:{LeashedActor}:{_leashArea.Id}:{DelayedActor}:{DelayUntilUs}:"+
            $"{_regroupRequested}:{_regrouping}:{_resumeAfterRegroup}:{_regroupUs}:"+string.Join(";",_originalGoals)+":"+string.Join(",",_pairBounds.Cast<long>())+":"+string.Join("|",Actors.Select(a=>$"{a.Id}:{a.At()}:{a.Heading}:{a.Goal}:{a.SafeAnchor}:{a.Index}:{a.SegmentUs}:{a.PendingSince}:{a.RequestKey}:{a.State}:{a.BlockedUs}:{a.Recovery}:{a.Reversing}:{a.ReplanTail}:{a.LeashReturning}:{a.ReverseFromWaypoint}:{a.Removed}:"+
                $"{a.WaitUs}:{a.Retrying}:{a.RecoveryProgressUs}:"+string.Join(";",a.Route)+":"+a.Search?.Fingerprint))+
            $"|FC:{_tickMoving}:{string.Join(",",_waitUntil)}:{string.Join(",",_waitKeys)}:{string.Join(",",_intentWaitPriority)}:{string.Join(",",_pendingReservations)}:{string.Join(",",_physicalHolders)}:"+
            string.Join(";",_contacts)+":"+string.Join(";",_releases)+
            (MacroSelection == null ? "" : "|J0:" + MacroSelection.Fingerprint) +
            (_northReturn==null&&_northAlternativePending==0&&_northRecovery.Count==0 ? "" :
                $"|N04:{_northReturn}:{_northAlternativePending}:"+string.Join(";",_northRecovery));
    }
}
