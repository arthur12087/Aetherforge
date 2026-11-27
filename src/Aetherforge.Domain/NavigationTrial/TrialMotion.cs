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
        public TrialPoint Rounded => new TrialPoint((long)(X/D),(long)(Z/D));
        public double MetresX => (double)X/(double)D/1000000;
        public double MetresZ => (double)Z/(double)D/1000000;
        public override string ToString() => $"{X}/{D},{Z}/{D}";
        public static TrialRational Blend(TrialRational a,TrialRational b,long t,long duration)
        {
            if(duration==0||t>=duration)return b;
            if(t<=0)return a;
            BigInteger d=a.D*b.D*duration;
            return new TrialRational(a.X*b.D*(duration-t)+b.X*a.D*t,a.Z*b.D*(duration-t)+b.Z*a.D*t,d);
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
        public int Id;
        public List<TrialPoint> Route=new List<TrialPoint>();
        public int Index=1;
        public long SegmentUs, PendingSince, BlockedUs, WaitUs, RequestKey;
        public TrialPoint Anchor,Goal,SafeAnchor,Heading=new TrialPoint(1000000,0);
        public string State="PathPending";
        public int Recovery;
        public bool Reversing,ReplanTail,LeashReturning;
        public TrialSearch? Search;
        public bool Arrived => Route.Count>0 && Index>=Route.Count && !ReplanTail;
        public long Duration => Route.Count>Index ? (TrialPoint.Length(Route[Index-1],Route[Index])*1000000+2799999)/2800000 : 0;
        public TrialRational At(long extra=0)
        {
            if(Route.Count<=Index)return new TrialRational(Anchor);
            var p=Route[Index-1];var q=Route[Index];
            long t=Math.Max(0,Math.Min(Duration,SegmentUs+(Reversing?-extra:extra))),length=TrialPoint.Length(p,q);
            if(t>=Duration || length==0)return new TrialRational(q);
            BigInteger d=(BigInteger)length*1000000;
            return new TrialRational(p.X*d+(BigInteger)(q.X-p.X)*2800000*t,p.Z*d+(BigInteger)(q.Z-p.Z)*2800000*t,d);
        }
        public void Move(long us)
        {
            if(Route.Count<=Index)return;
            Heading=new TrialPoint(Route[Index].X-Route[Index-1].X,Route[Index].Z-Route[Index-1].Z);
            if(Reversing)
            {
                Heading=new TrialPoint(-Heading.X,-Heading.Z);SegmentUs=Math.Max(0,SegmentUs-us);
                State="RecoveryBacktrack";
                if(SegmentUs==0)
                {
                    Anchor=Route[Index-1];
                    if(LeashReturning&&Index>1){Index--;SegmentUs=Duration;}
                    else {Reversing=false;Route.Clear();Index=1;State=LeashReturning?"LeashReturned":"PathPending";}
                }
                return;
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
    public sealed class TrialSimulation
    {
        private sealed class MotionSpan
        {
            public long Start,Duration;
            public TrialRational[] From=Array.Empty<TrialRational>(),To=Array.Empty<TrialRational>();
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
        public bool Complete => Phase>=_stops.Length;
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
        private bool _resumed;
        private bool _regroupRequested,_regrouping,_resumeAfterRegroup;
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
        private void Request()
        {
            if(Complete)return;
            foreach(var a in Actors)RequireRequestCapacity(a);
            foreach(var a in Actors)a.Goal=GoalAt(Branch,Phase,a.Id);
            foreach(var a in Actors)
            {
                a.Search=new TrialSearch(Grid,a.Anchor,a.Goal,Branch,NextRequest(a),Actors.Where(b=>b.Id<a.Id).Select(b=>b.Goal).ToArray());
                a.Route.Clear();a.Index=1;a.SegmentUs=0;a.PendingSince=TimeUs;a.State="PathPending";
            }
        }
        public void Advance(long elapsedUs)
        {
            if(elapsedUs<0)throw new ArgumentOutOfRangeException(nameof(elapsedUs));
            if(Paused||Hold.Length>0||Complete)return;
            _inputUs=checked(_inputUs+elapsedUs);
            while(_inputUs>=50000 && Hold.Length==0&&!Complete)
            { _inputUs-=50000; Tick(); }
            // Hold is a time barrier: no part of this call may become resume debt.
            // Ordinary marching/paused checkpoints keep their legitimate sub-tick carry.
            if(Hold.Length>0)_inputUs=0;
        }
        private void Tick()
        {
            _motion=new List<MotionSpan>();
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
                    if (Hold.Length == 0) TimeUs += 50000;
                    return;
                }
            }
            if(_regroupRequested){_regroupRequested=false;StartRegroup();}
            if(TimeUs%100000==0) SearchRound();
            if(Hold.Length>0)return;
            long remaining=50000;
            while(remaining>0)
            {
                long step=remaining;
                foreach(var a in Actors)if(a.Route.Count>a.Index)step=Math.Min(step,a.Reversing?a.SegmentUs:a.Duration-a.SegmentUs);
                MoveInterval(step);remaining-=step;TimeUs+=step;
            }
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
                {a.Route=new List<TrialPoint>(a.Search.Path);a.Index=1;a.SegmentUs=0;a.State="Moving";}
                else if(a.Search.Status==TrialSearchStatus.Found && a.ReplanTail && a.Index<=a.Route.Count)
                {
                    a.Route=a.Route.Take(a.Index+1).Concat(a.Search.Path.Skip(1)).ToList();a.ReplanTail=false;
                }
                else if(a.Search.Status==TrialSearchStatus.Pending && TimeUs-a.PendingSince>=2000000)
                {Hold="NavigationBudgetExceeded";return;}
                else if(a.Search.Status==TrialSearchStatus.NoPath) {a.State="NoPath";Recover(a,100000);}
            }
        }
        private void MoveInterval(long us)
        {
            var starts=Actors.Select(a=>a.At()).ToArray();
            var ends=(TrialRational[])starts.Clone();
            var bounds=new long[3,3];
            for(int i=0;i<3;i++)for(int j=i+1;j<3;j++)bounds[i,j]=bounds[j,i]=DistanceBound(Actors[i],Actors[j]);
            // Committed tokens and physical occupants precede applicants. At an empty
            // entrance use proximity; elsewhere waiting time precedes stable role/Id.
            var order=Actors.OrderBy(a=>Reservations.Contains(a.Id)?0:InLane(starts[a.Id])?1:2)
                .ThenBy(a=>Reservations.Contains(a.Id)?Reservations.IndexOf(a.Id):0)
                .ThenBy(a=>InLane(starts[a.Id])?-Direction(a,starts[a.Id])*(long)(starts[a.Id].X/starts[a.Id].D):
                    NearEntrance(a,starts[a.Id])?EntranceDistance(a,starts[a.Id]):long.MaxValue)
                .ThenByDescending(a=>Math.Max(a.WaitUs,a.BlockedUs)).ThenBy(a=>a.Id).ToArray();
            foreach(var a in order)
            {
                if(a.Route.Count<=a.Index)continue;
                if(LeashedActor>=0&&a.Id!=LeashedActor){a.State="LeashWitness";continue;}
                if(a.Id==DelayedActor&&TimeUs<DelayUntilUs){a.State="ControlledDelay";continue;}
                if(Obstructed&&!a.Reversing&&!_regrouping){a.State="Blocked";Recover(a,us);continue;}
                var from=starts[a.Id];var to=a.At(us);
                if(a.Id==LeashedActor&&!a.LeashReturning)
                {
                    long cost=TrialPoint.Length(a.Route[a.Index-1],to.Rounded)+4;
                    for(int k=1;k<a.Index;k++)cost+=TrialPoint.Length(a.Route[k-1],a.Route[k]);
                    var p=to.Rounded;
                    if(cost>6000000||p.X<_leashArea.X0+450004||p.X>_leashArea.X1-450004||p.Z<_leashArea.Z0+450004||p.Z>_leashArea.Z1-450004)
                    {a.LeashReturning=true;a.Reversing=true;a.State="LeashReturning";continue;}
                }
                bool entering=Branch==TrialBranch.North&&(InLane(from)||InLane(to));
                bool admit=entering&&!Reservations.Contains(a.Id);
                int direction=Direction(a,from);
                if(entering&&Reservations.Count>0)
                {
                    if(direction!=ReservationDirection)
                    {a.State="ReservationWait";a.WaitUs+=us;continue;}
                    int position=Reservations.IndexOf(a.Id);
                    int ahead=admit?Reservations[Reservations.Count-1]:position>0?Reservations[position-1]:-1;
                    if(ahead>=0)
                    {
                        var previous=admit?starts[ahead]:ends[ahead];
                        var candidate=admit?from:to;
                        long spacing=admit?900000:800000;
                        if((admit||InLane(previous))&&direction*(previous.X*candidate.D-candidate.X*previous.D)<spacing*previous.D*candidate.D)
                        {a.State="ReservationWait";a.WaitUs+=us;continue;}
                    }
                }
                bool safe=true;
                foreach(var b in Actors)if(a.Id!=b.Id && !TrialRational.Swept(from,to,starts[b.Id],ends[b.Id])){safe=false;break;}
                if(!safe){a.State="SeparationWait";a.WaitUs+=us;CollisionWaits++;Recover(a,us);continue;}
                long travel=TrialPoint.Length(from.Rounded,to.Rounded)+4;
                foreach(var b in Actors)if(a.Id!=b.Id)
                {
                    // A valid path witness certifies navigable distance, not a Euclidean shortcut.
                    long initial=bounds[a.Id,b.Id];
                    long other=TrialPoint.Length(starts[b.Id].Rounded,ends[b.Id].Rounded)+4;
                    if(initial>8000000-travel-other){safe=false;break;}
                }
                if(!safe){a.State="CohesionWait";a.WaitUs+=us;CohesionWaits++;continue;}
                // Admission commits with the accepted intention, never with a rejected one.
                if(admit){Reservations.Add(a.Id);ReservationDirection=direction;PeakReservations=Math.Max(PeakReservations,Reservations.Count);}
                a.WaitUs=0;
                ends[a.Id]=to;bool reverse=a.Reversing;a.Move(us);
                if(reverse&&a.Route.Count==0&&!a.LeashReturning)Replan(a,a.Anchor);
            }
            // Tokens remain ordered until the LAST member leaves, including inter-stage checkpoints.
            if(Reservations.Count>0 && Actors.All(a=>ReservationDirection>0?a.At().X>=31500000*a.At().D:a.At().X<=22500000*a.At().D)) {Reservations.Clear();ReservationDirection=0;}
            for(int i=0;i<3;i++)for(int j=i+1;j<3;j++)
            {
                long motion=TrialPoint.Length(starts[i].Rounded,Actors[i].At().Rounded)+TrialPoint.Length(starts[j].Rounded,Actors[j].At().Rounded)+8;
                long carried=bounds[i,j]<=long.MaxValue-motion?bounds[i,j]+motion:long.MaxValue;
                // Re-use a valid Lipschitz certificate until it approaches the ceiling.
                // Geometry/path recertification is synchronous and creates no hidden search.
                _pairBounds[i,j]=_pairBounds[j,i]=carried<7000000?carried:Math.Min(carried,FreshDistanceBound(Actors[i],Actors[j]));
                _pairCertificates[i,j]=new PairCertificate(Actors[i].At(),Actors[j].At(),_pairBounds[i,j]);
            }
            _motion.Add(new MotionSpan{Start=TimeUs,Duration=us,From=starts,To=Actors.Select(a=>a.At()).ToArray()});
            if(_regrouping&&!Actors.Any(a=>a.Search?.Status==TrialSearchStatus.Pending))
            {_regroupUs+=us;if(_regroupUs>=8000000)Hold="NavigationBlocked";}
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
        public TrialRational PresentationPosition(int actor)
        {
            long at=TimeUs-50000+Math.Min(_inputUs,50000);
            foreach(var span in _motion)if(at>=span.Start&&at<=span.Start+span.Duration)
                return TrialRational.Blend(span.From[actor],span.To[actor],at-span.Start,span.Duration);
            return Actors[actor].At();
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
            }
            if(a.BlockedUs>=2000000 && a.Recovery==1)
            {
                a.Recovery=2;a.State="RecoveryAlternative";
                if(a.Index<a.Route.Count&&a.SegmentUs>0&&!Reservations.Contains(a.Id))a.Reversing=true;
            }
            if(a.BlockedUs>=5000000 && a.Recovery==2)
            {a.Recovery=3;a.State="RecoveryRegroup";if(Reservations.Count==0)_regroupRequested=true;}
            if(a.BlockedUs>=8000000 || (_resumed&&a.BlockedUs>=1000000))Hold="NavigationBlocked";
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
            foreach(var a in Actors){a.Goal=_originalGoals[a.Id];a.Route.Clear();a.Index=1;a.SegmentUs=0;a.BlockedUs=0;a.Recovery=0;Replan(a,a.Anchor);}
        }
        private void Replan(TrialActor a,TrialPoint from)
        {
            a.Search=new TrialSearch(Grid,from,a.Goal,Branch,NextRequest(a),Actors.Where(b=>b.Id<a.Id).Select(b=>b.Goal).ToArray());a.PendingSince=TimeUs;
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
            Hold="";_resumed=true;
            foreach(var a in Actors){a.BlockedUs=0;a.PendingSince=TimeUs;}
            if(_regrouping){if(Actors.All(a=>a.Arrived))ResumeOriginalGoals();else _resumeAfterRegroup=true;}
            return true;
        }
        public TrialSimulation Checkpoint() {
            var c=(TrialSimulation)MemberwiseClone();c.Actors=Actors.Select(a=>a.Clone()).ToArray();c.Reservations=new List<int>(Reservations);c._stops=(TrialPoint[])_stops.Clone();c._pairBounds=(long[,])_pairBounds.Clone();c._originalGoals=(TrialPoint[])_originalGoals.Clone();
            c._pairCertificates=(PairCertificate?[,])_pairCertificates.Clone();
            c.MacroSelection=MacroSelection?.Clone();
            c._motion=_motion.Select(s=>new MotionSpan{Start=s.Start,Duration=s.Duration,From=(TrialRational[])s.From.Clone(),To=(TrialRational[])s.To.Clone()}).ToList();return c;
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
            Require(Enum.IsDefined(typeof(TrialBranch),Branch)&&MapGeneration>0&&TimeUs>=0&&TimeUs%50000==0&&_inputUs>=0&&(_inputUs<50000||Complete));
            Require(Hold==""||Hold=="NavigationBlocked"||Hold=="NavigationBudgetExceeded");
            Require(Hold.Length==0||_inputUs==0);
            Require(Phase>=0&&Phase<=_stops.Length&&_stops.Length==10&&_stops.All(Point));
            Require(Actors.Length==3&&_cursor>=0&&_cursor<3&&Budget>=0&&Budget<=8192&&DelayedActor>=-1&&DelayedActor<3&&DelayUntilUs>=0);
            Require(_pairBounds.GetLength(0)==3&&_pairBounds.GetLength(1)==3);
            Require(_pairCertificates.GetLength(0)==3&&_pairCertificates.GetLength(1)==3);
            Require(LeashedActor>=-1&&LeashedActor<3&&_regroupUs>=0&&_regroupUs<=8050000&&(_originalGoals.Length==0||_originalGoals.Length==3)&&_originalGoals.All(Point));
            Require(Reservations.Count<=3&&Reservations.Distinct().Count()==Reservations.Count&&Reservations.All(id=>id>=0&&id<3));
            Require(Reservations.Count==0?ReservationDirection==0:Branch==TrialBranch.North&&Math.Abs(ReservationDirection)==1);
            Require(PeakReservations>=Reservations.Count&&PeakReservations<=3&&CohesionWaits>=0&&CollisionWaits>=0&&LastExpansions>=0&&LastExpansions<=8192);
            MacroSelection?.Validate(Grid,Actors,Phase,Branch,TimeUs,Hold,Reservations.Count);
            for(int i=0;i<3;i++)
            {
                var a=Actors[i];
                Require(a.Id==i&&a.RequestKey>0&&a.RequestKey<long.MaxValue&&a.PendingSince>=0&&a.PendingSince<=TimeUs&&a.BlockedUs>=0&&a.WaitUs>=0&&a.Recovery>=0&&a.Recovery<=3);
                Require(a.State=="PathPending"||a.State=="Moving"||a.State=="Arrived"||a.State=="RecoveryBacktrack"||a.State=="LeashReturned"||
                    a.State=="RequestCancelled"||a.State=="NoPath"||a.State=="LeashWitness"||a.State=="ControlledDelay"||a.State=="Blocked"||
                    a.State=="LeashReturning"||a.State=="ReservationWait"||a.State=="SeparationWait"||a.State=="CohesionWait"||
                    a.State=="RecoveryReplan"||a.State=="RecoveryAlternative"||a.State=="RecoveryRegroup");
                Require(a.Heading.X>=-62000000&&a.Heading.X<=62000000&&a.Heading.Z>=-28000000&&a.Heading.Z<=28000000);
                Require(Point(a.Anchor)&&Point(a.Goal)&&Point(a.SafeAnchor)&&a.Index>=1&&a.Index<=Math.Max(1,a.Route.Count)&&a.SegmentUs>=0);
                Require(a.Route.All(Point));
                for(int k=1;k<a.Route.Count;k++)Require(!a.Route[k-1].Equals(a.Route[k])&&Grid.Map.Segment(a.Route[k-1],a.Route[k]));
                Require(a.Route.Count==0?a.SegmentUs==0:a.Anchor.Equals(a.Route[Math.Min(a.Index-1,a.Route.Count-1)]));
                Require(a.Index<a.Route.Count?a.SegmentUs<=a.Duration:a.SegmentUs==0);
                Require(!a.Reversing||a.Index<a.Route.Count);
                Require(!a.ReplanTail||a.Search!=null&&a.Route.Count>0&&a.Index<=a.Route.Count&&a.Search.Start.Equals(a.Route[Math.Min(a.Index,a.Route.Count-1)]));
                Require(a.Route.Count==0||a.Reversing||a.ReplanTail||a.Route[a.Route.Count-1].Equals(a.Goal));
                Require(!a.Arrived||a.Anchor.Equals(a.Goal));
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
                for(int j=0;j<i;j++)Require(TrialRational.Swept(a.At(),a.At(),Actors[j].At(),Actors[j].At()));
            }
            if(Hold.Length==0&&LeashedActor<0)
                for(int i=0;i<3;i++)for(int j=i+1;j<3;j++)Require(FreshDistanceBound(Actors[i],Actors[j])<=8000000);
            for(int k=0;k<Reservations.Count;k++)
            {
                var a=Actors[Reservations[k]];
                Require(ReservationDirection>0?a.At().X>=22500000*a.At().D:a.At().X<=31500000*a.At().D);
                Require(!a.Reversing&&(!InLane(a.At())||a.Arrived||Direction(a,a.At())==ReservationDirection));
                if(k>0){var ahead=Actors[Reservations[k-1]].At();var p=a.At();Require(!InLane(ahead)||!InLane(p)||ReservationDirection*(ahead.X*p.D-p.X*ahead.D)>=800000*ahead.D*p.D);}
            }
        }
        public string Fingerprint => $"{Grid.Map.Hash}:{MapGeneration}:{TimeUs}:{_inputUs}:{Phase}:{Branch}:{Hold}:{Paused}:{_cursor}:{ReservationDirection}:{string.Join(",",Reservations)}:{Budget}:{Obstructed}:{_resumed}:{LeashedActor}:{_leashArea.Id}:{DelayedActor}:{DelayUntilUs}:"+
            $"{_regroupRequested}:{_regrouping}:{_resumeAfterRegroup}:{_regroupUs}:"+string.Join(";",_originalGoals)+":"+string.Join(",",_pairBounds.Cast<long>())+":"+string.Join("|",Actors.Select(a=>$"{a.Id}:{a.At()}:{a.Heading}:{a.Goal}:{a.SafeAnchor}:{a.Index}:{a.SegmentUs}:{a.PendingSince}:{a.RequestKey}:{a.State}:{a.BlockedUs}:{a.Recovery}:{a.Reversing}:{a.ReplanTail}:{a.LeashReturning}:"+
                a.WaitUs+":"+string.Join(";",a.Route)+":"+a.Search?.Fingerprint))+
            (MacroSelection == null ? "" : "|J0:" + MacroSelection.Fingerprint);
    }
}
