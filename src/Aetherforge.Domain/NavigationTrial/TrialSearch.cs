using System;
using System.Collections.Generic;
using System.Linq;

namespace Aetherforge.Domain.NavigationTrial
{
    public enum TrialBranch { North, South }
    public enum TrialSearchStatus { Pending, Found, NoPath }

    // Preflight J0 -> R3 in the same ordered legs and with the same destination
    // reservations as marching. These paths are evidence, never live actor routes.
    public sealed class TrialMacroSearch
    {
        private const int FirstLeg = 3, LastLeg = 7;
        private readonly TrialBranch _preferred;
        private readonly bool _reserveRally;
        private long[] _requestKeys = Array.Empty<long>();
        private TrialSearch?[] _probes = Array.Empty<TrialSearch>();
        private int _withdrawnMask;
        private int _cursor;
        private long _pendingSince;
        private long[] _costs = new long[3];

        public long NorthCost { get; }
        public long SouthCost { get; }
        public TrialBranch Candidate { get; private set; }
        public TrialBranch? Choice { get; private set; }
        public int Leg { get; private set; } = FirstLeg;
        public long? StartedUs { get; private set; }
        public long? CommittedUs { get; private set; }
        public string NorthFailure { get; private set; } = "";
        public string SouthFailure { get; private set; } = "";
        public int CancelledBatches { get; private set; }
        public int PendingCount => _probes.Count(probe => probe?.Status == TrialSearchStatus.Pending);
        public string Reason => Choice.HasValue
            ? Choice != _preferred ? "PreferredUnavailable" : NorthCost == SouthCost ? "NorthTieBreak" : "LowerReferenceCost"
            : NorthFailure.Length > 0 && SouthFailure.Length > 0 ? "BothUnavailable" : StartedUs.HasValue ? "Checking" : "AwaitingJ0";
        public long[] PathCosts() => Choice.HasValue ? (long[])_costs.Clone() : Array.Empty<long>();
        internal bool Ready => Leg > LastLeg;

        internal TrialMacroSearch(long northCost, long southCost, bool reserveRally = false)
        {
            if (northCost <= 0) throw new ArgumentOutOfRangeException(nameof(northCost));
            if (southCost <= 0) throw new ArgumentOutOfRangeException(nameof(southCost));
            NorthCost = northCost;
            SouthCost = southCost;
            Candidate = _preferred = northCost <= southCost ? TrialBranch.North : TrialBranch.South;
            _reserveRally = reserveRally;
        }

        internal void Begin(long now, TrialActor[] actors)
        {
            StartedUs = now;
            _requestKeys = actors.Select(actor => actor.RequestKey).ToArray();
            _withdrawnMask = WithdrawnMask(actors);
        }

        private static int WithdrawnMask(TrialActor[] actors)
            => actors.Where(actor => actor.Removed).Sum(actor => 1 << actor.Id);

        private bool RequestsMatch(TrialActor[] actors)
        {
            if (_requestKeys.Length != actors.Length || _withdrawnMask != WithdrawnMask(actors)) return false;
            for (int i = 0; i < actors.Length; i++)
                if (_requestKeys[i] != actors[i].RequestKey) return false;
            return true;
        }

        internal void RestartIfRequestsChanged(TrialActor[] actors, long now)
        {
            if (RequestsMatch(actors)) return;
            // All legs and both branch outcomes belong to the same set of requests.
            _requestKeys = actors.Select(actor => actor.RequestKey).ToArray();
            _withdrawnMask = WithdrawnMask(actors);
            _probes = Array.Empty<TrialSearch>();
            _cursor = 0;
            _pendingSince = now;
            Array.Clear(_costs, 0, _costs.Length);
            Candidate = _preferred;
            Leg = FirstLeg;
            NorthFailure = "";
            SouthFailure = "";
            CancelledBatches++;
        }

        internal void Commit(long now)
        {
            Choice = Candidate;
            CommittedUs = now;
        }

        internal void Resume(long now) => _pendingSince = now;

        private IEnumerable<TrialPoint> ReservedGoals(TrialActor[] actors, int id) => actors
            .Where(actor => !actor.Removed && (_reserveRally && Leg == LastLeg ? actor.Id != id : actor.Id < id))
            .Select(actor => TrialSimulation.GoalAt(Candidate, Leg, actor.Id));

        internal (int Expansions, string Hold) Advance(TrialGrid grid, TrialActor[] actors, long now, int budget)
        {
            if (_probes.Length == 0)
            {
                var goals = actors.Select(actor => TrialSimulation.GoalAt(Candidate, Leg, actor.Id)).ToArray();
                _probes = actors.Select(actor => actor.Removed ? null : new TrialSearch(grid,
                    Leg == FirstLeg ? actor.Anchor : TrialSimulation.GoalAt(Candidate, Leg - 1, actor.Id),
                    goals[actor.Id], Candidate, _requestKeys[actor.Id], ReservedGoals(actors, actor.Id).ToArray())).ToArray();
                _pendingSince = now;
            }

            int expansions = 0, idle = 0;
            int failure = Array.FindIndex(_probes, probe => probe?.Status == TrialSearchStatus.NoPath);
            while (failure < 0 && expansions < budget && idle < _probes.Length)
            {
                int index = _cursor;
                var probe = _probes[index];
                _cursor = (_cursor + 1) % _probes.Length;
                if (probe?.Status != TrialSearchStatus.Pending)
                {
                    idle++;
                    continue;
                }
                expansions += probe.Expand(grid, 1);
                if (probe.Status == TrialSearchStatus.NoPath) failure = index;
                idle = 0;
            }

            if (failure >= 0)
            {
                var diagnostic = $"leg={Leg},actor={actors[failure].Id},NoPath,t={now}";
                if (Candidate == TrialBranch.North) NorthFailure = diagnostic;
                else SouthFailure = diagnostic;
                _probes = Array.Empty<TrialSearch>();
                if (Candidate != _preferred) return (expansions, "NavigationBlocked");
                Candidate = Candidate == TrialBranch.North ? TrialBranch.South : TrialBranch.North;
                Leg = FirstLeg;
                _cursor = 0;
                Array.Clear(_costs, 0, _costs.Length);
            }
            else if (PendingCount == 0)
            {
                for (int i = 0; i < _probes.Length; i++) _costs[i] += _probes[i]?.Cost ?? 0;
                Leg++;
                _probes = Array.Empty<TrialSearch>();
            }
            else if (now - _pendingSince >= 2000000)
            {
                return (expansions, "NavigationBudgetExceeded");
            }
            return (expansions, "");
        }

        internal TrialMacroSearch Clone()
        {
            var copy = (TrialMacroSearch)MemberwiseClone();
            copy._requestKeys = (long[])_requestKeys.Clone();
            copy._costs = (long[])_costs.Clone();
            copy._probes = _probes.Select(probe => probe?.Clone()).ToArray();
            return copy;
        }

        internal void Validate(TrialGrid grid, TrialActor[] actors, int phase, TrialBranch branch, long now,
            string hold, int reservationCount)
        {
            void Require(bool valid)
            {
                if (!valid) throw new InvalidOperationException("Invalid J0 selection checkpoint");
            }
            Require(Leg >= FirstLeg && Leg <= LastLeg + 1 && _costs.Length == actors.Length &&
                _costs.All(cost => cost >= 0) && _cursor >= 0 && _cursor < actors.Length && CancelledBatches >= 0);
            Require((phase >= FirstLeg) == StartedUs.HasValue && (!StartedUs.HasValue || StartedUs <= now));
            Require(_requestKeys.Length == (StartedUs.HasValue ? actors.Length : 0) &&
                _requestKeys.All(key => key > 0 && key < long.MaxValue));
            Require(Choice.HasValue == CommittedUs.HasValue &&
                (!Choice.HasValue || Ready && Choice == Candidate && branch == Choice && StartedUs <= CommittedUs && CommittedUs <= now));
            Require(phase <= FirstLeg || Choice.HasValue);
            bool preferredFailed = (_preferred == TrialBranch.North ? NorthFailure : SouthFailure).Length > 0;
            bool alternateFailed = (_preferred == TrialBranch.North ? SouthFailure : NorthFailure).Length > 0;
            Require(preferredFailed == (Candidate != _preferred) &&
                (!alternateFailed || preferredFailed && !Choice.HasValue && hold == "NavigationBlocked"));
            if (!StartedUs.HasValue || Choice.HasValue) Require(_probes.Length == 0);
            if (phase == FirstLeg && !Choice.HasValue)
                Require(RequestsMatch(actors) && reservationCount == 0 && actors.All(actor => actor.Removed ||
                    actor.Arrived && actor.Search == null &&
                    actor.Anchor.Equals(TrialSimulation.GoalAt(TrialBranch.North, FirstLeg - 1, actor.Id))));
            if (hold == "NavigationBudgetExceeded" && phase == FirstLeg && !Choice.HasValue) Require(PendingCount > 0);
            if (_probes.Length == 0) return;
            Require(_probes.Length == actors.Length && !Ready && PendingCount > 0 && _pendingSince >= StartedUs && _pendingSince <= now);
            for (int i = 0; i < _probes.Length; i++)
            {
                var probe = _probes[i];
                Require((probe == null) == actors[i].Removed);
                if (probe == null) continue;
                var from = Leg == FirstLeg ? actors[i].Anchor : TrialSimulation.GoalAt(Candidate, Leg - 1, i);
                Require(probe.Start.Equals(from) && probe.Status != TrialSearchStatus.NoPath &&
                    probe.HasReservedGoals(ReservedGoals(actors, i)));
                probe.Validate(grid, Candidate, _requestKeys[i], TrialSimulation.GoalAt(Candidate, Leg, i));
            }
        }

        internal string Fingerprint =>
            $"{NorthCost}:{SouthCost}:{Candidate}:{Choice}:{Leg}:{StartedUs}:{CommittedUs}:{NorthFailure}:{SouthFailure}:" +
            $"{CancelledBatches}:{_cursor}:{_pendingSince}:{string.Join(",", _requestKeys)}:{string.Join(",", _costs)}:" +
            string.Join("|", _probes.Select(probe => probe?.Fingerprint ?? "-"));
    }

    public sealed class TrialGrid
    {
        private static readonly int[] Dx={1,0,-1,0,1,-1,-1,1}, Dz={0,1,0,-1,1,1,-1,-1};
        public const int Width=620, Height=280, Count=Width*Height;
        public readonly TrialMap Map;
        private readonly bool[] _mask=new bool[Count];
        private readonly Dictionary<long,bool> _edges=new Dictionary<long,bool>();
        private readonly bool _northOpen, _southOpen;
        public long EdgeCacheHits { get; private set; }
        public TrialGrid(TrialMap map, bool northOpen = true, bool southOpen = true)
        {
            Map=map;
            _northOpen = northOpen;
            _southOpen = southOpen;
            for(int n=0;n<Count;n++) _mask[n]=map.Clear(Point(n));
        }
        public static TrialPoint Point(int n) => new TrialPoint(50000+(n%Width)*100000,50000+(n/Width)*100000);
        public bool Allowed(int n, TrialBranch branch) => n>=0 && n<Count && _mask[n] &&
            (Point(n).X<23000000 || Point(n).X>31000000 ||
                (branch==TrialBranch.North ? _northOpen && Point(n).Z>=20000000 : _southOpen && Point(n).Z<=8000000));
        public IEnumerable<int> Connect(TrialPoint p,TrialBranch branch)
        {
            int ix=(int)((p.X-50000)/100000), iz=(int)((p.Z-50000)/100000);
            for(int j=iz-1;j<=iz+1;j++) for(int i=ix-1;i<=ix+1;i++)
            {
                if(i<0||i>=Width||j<0||j>=Height) continue;
                int n=j*Width+i; var q=Point(n);
                if(Math.Abs(p.X-q.X)<=100000 && Math.Abs(p.Z-q.Z)<=100000 && Allowed(n,branch) && Map.Segment(p,q)) yield return n;
            }
        }
        public IEnumerable<(int Node,long Cost)> Neighbours(int n,TrialBranch branch)
        {
            int x=n%Width,z=n/Width;
            for(int k=0;k<8;k++)
            {
                int i=x+Dx[k],j=z+Dz[k]; if(i<0||i>=Width||j<0||j>=Height) continue;
                int q=j*Width+i; if(!Allowed(q,branch)) continue;
                long key=(long)Math.Min(n,q)*Count+Math.Max(n,q);
                if(!_edges.TryGetValue(key,out bool clear)) { clear=Map.Segment(Point(n),Point(q)); _edges.Add(key,clear); } else EdgeCacheHits++;
                if(clear) yield return (q,k<4?100000:141422);
            }
        }
        // A real path witness on the contracted grid, not Euclidean distance.
        // Two monotone octile paths are sufficient for nearby open-space pairs;
        // around a concave corner callers fall back to their shared route witnesses.
        public long DistanceCertificate(TrialPoint a,TrialPoint b,TrialBranch branch)
        {
            if(!Map.Clear(a)||!Map.Clear(b))return long.MaxValue;
            long best=long.MaxValue;
            var ac=Connect(a,branch).ToArray();var bc=Connect(b,branch).ToArray();
            foreach(int n in ac)foreach(int m in bc)
            {
                var p=Point(n);var q=Point(m);long dx=q.X-p.X,dz=q.Z-p.Z;
                if(!Map.Segment(a,p)||!Map.Segment(q,b))continue;
                long count=Math.Min(Math.Abs(dx),Math.Abs(dz))/100000;
                var corner=new TrialPoint(p.X+Math.Sign(dx)*count*100000,p.Z+Math.Sign(dz)*count*100000);
                var other=new TrialPoint(q.X-Math.Sign(dx)*count*100000,q.Z-Math.Sign(dz)*count*100000);
                long cost=TrialPoint.Length(a,p)+TrialPoint.Length(q,b)+count*141422+Math.Abs(Math.Abs(dx)-Math.Abs(dz));
                if(cost>=best)continue;
                if(Map.Segment(p,corner)&&Map.Segment(corner,q)||Map.Segment(p,other)&&Map.Segment(other,q))best=cost;
            }
            return best;
        }
    }

    // Incremental A*. All mutable search state is deep-cloned, including heap duplicates.
    public sealed class TrialSearch
    {
        private struct Entry
        {
            public int Node; public long G,H;
            public Entry(int n,long g,long h) { Node=n; G=g; H=h; }
        }
        public readonly TrialPoint Start, Destination;
        public readonly TrialBranch Branch;
        public readonly long RequestKey;
        public TrialSearchStatus Status { get; private set; }=TrialSearchStatus.Pending;
        public int Expansions { get; private set; }
        public List<TrialPoint> Path { get; private set; }=new List<TrialPoint>();
        public long Cost { get; private set; }
        private List<Entry> _heap=new List<Entry>();
        private Dictionary<int,long> _g=new Dictionary<int,long>();
        private Dictionary<int,int> _parent=new Dictionary<int,int>();
        private HashSet<int> _closed=new HashSet<int>();
        private Dictionary<int,long> _goals=new Dictionary<int,long>();
        // Encounter-only endpoints. Connectors share one frontier, and their
        // ranked penalties dominate any path length on the trial grid.
        private readonly Dictionary<int,(TrialPoint Point,long Penalty,int Order)>? _postGoals;
        private int _best=-1;
        private long _bestCost=long.MaxValue;
        private TrialPoint[] _reserved;
        private TrialRect? _area;
        public int OpenCount => _heap.Count;
        internal bool HasReservedGoals(IEnumerable<TrialPoint> goals) => !_area.HasValue && _reserved.SequenceEqual(goals);
        public TrialSearch(TrialGrid grid,TrialPoint start,TrialPoint destination,TrialBranch branch,long requestKey,TrialPoint[]? reserved=null,TrialRect? area=null)
        {
            Start=start; Destination=destination; Branch=branch; RequestKey=requestKey;
            _reserved=reserved==null?Array.Empty<TrialPoint>():(TrialPoint[])reserved.Clone();
            _area=area;
            if(!InArea(start)||!InArea(destination)){Status=TrialSearchStatus.NoPath;return;}
            foreach(int n in grid.Connect(destination,branch)) if(InArea(TrialGrid.Point(n))&&Free(destination,TrialGrid.Point(n))) _goals[n]=TrialPoint.Length(TrialGrid.Point(n),destination);
            if(_goals.Count==0){Status=TrialSearchStatus.NoPath;return;}
            foreach(int n in grid.Connect(start,branch))
            { if(!InArea(TrialGrid.Point(n))||!Free(start,TrialGrid.Point(n)))continue;long g=TrialPoint.Length(start,TrialGrid.Point(n)); _g[n]=g; _parent[n]=-1; Push(new Entry(n,g,H(n))); }
            if(_goals.Count==0||_heap.Count==0) Status=TrialSearchStatus.NoPath;
        }
        internal TrialSearch(TrialGrid grid, TrialPoint start, TrialBranch branch, long key,
            IReadOnlyList<(TrialPoint Point,long Penalty)> goals, TrialPoint[] reserved)
        {
            Start=start; Destination=start; Branch=branch; RequestKey=key;
            _reserved=reserved;
            _postGoals=new Dictionary<int,(TrialPoint,long,int)>();
            for(int i=0;i<goals.Count;i++)
            {
                var goal=goals[i];
                foreach(int n in grid.Connect(goal.Point,branch))
                {
                    var connector=TrialGrid.Point(n);
                    if(!Free(goal.Point,connector))continue;
                    long cost=goal.Penalty+TrialPoint.Length(connector,goal.Point);
                    if(_goals.TryGetValue(n,out long old)&&old<=cost)continue;
                    _goals[n]=cost;
                    _postGoals[n]=(goal.Point,goal.Penalty,i);
                }
            }
            if(_goals.Count>0)
                foreach(int n in grid.Connect(start,branch))
                {
                    var connector=TrialGrid.Point(n);
                    if(!Free(start,connector))continue;
                    long cost=TrialPoint.Length(start,connector);
                    _g[n]=cost;_parent[n]=-1;Push(new Entry(n,cost,H(n)));
                }
            if(_heap.Count==0)Status=TrialSearchStatus.NoPath;
        }
        private bool InArea(TrialPoint p) => !_area.HasValue || p.X>=_area.Value.X0+450000 && p.X<=_area.Value.X1-450000 && p.Z>=_area.Value.Z0+450000 && p.Z<=_area.Value.Z1-450000;
        private bool Free(TrialPoint a,TrialPoint b)
        {
            for(int i=0;i<_reserved.Length;i++)if(TrialMap.PointNear(_reserved[i],a,b,800000,false))return false;
            return true;
        }
        private long H(int n)
        {
            // Exact connector-to-destination lower bound; octile costs on the grid.
            long best=long.MaxValue;
            foreach(var goal in _goals) {
                long dx=Math.Abs(n%620-goal.Key%620),dz=Math.Abs(n/620-goal.Key/620);
                long h=Math.Min(dx,dz)*141422+Math.Abs(dx-dz)*100000+goal.Value;
                if(h<best) best=h;
            }
            return best;
        }
        private static bool Before(Entry a,Entry b) => a.G+a.H!=b.G+b.H ? a.G+a.H<b.G+b.H : a.H!=b.H ? a.H<b.H : a.Node<b.Node;
        private void Push(Entry e) {
            int i=_heap.Count; _heap.Add(e);
            while(i>0) {int p=(i-1)/2;if(!Before(e,_heap[p]))break;_heap[i]=_heap[p];i=p;} _heap[i]=e;
        }
        private Entry Pop() {
            var root=_heap[0]; var e=_heap[_heap.Count-1]; _heap.RemoveAt(_heap.Count-1);
            if(_heap.Count==0)return root;
            int i=0;
            while(i*2+1<_heap.Count){int c=i*2+1;if(c+1<_heap.Count&&Before(_heap[c+1],_heap[c]))c++;if(!Before(_heap[c],e))break;_heap[i]=_heap[c];i=c;} _heap[i]=e;return root;
        }
        public int Expand(TrialGrid grid,int budget)
        {
            int used=0;
            while(Status==TrialSearchStatus.Pending && used<budget)
            {
                if(_heap.Count==0 || (_best>=0 && _heap[0].G+_heap[0].H>_bestCost)) { Finish(); break; }
                var e=Pop();
                if(_closed.Contains(e.Node)||_g[e.Node]!=e.G)continue;
                _closed.Add(e.Node); used++; Expansions++;
                if(_goals.TryGetValue(e.Node,out long final)) {
                    long cost=e.G+final;
                    bool earlierPost=_postGoals!=null && _best>=0 && _postGoals[e.Node].Order!=_postGoals[_best].Order
                        ? _postGoals[e.Node].Order<_postGoals[_best].Order : e.Node<_best;
                    if(cost<_bestCost || (cost==_bestCost && earlierPost)) {_best=e.Node;_bestCost=cost;}
                }
                foreach(var next in grid.Neighbours(e.Node,Branch))
                {
                    if(!InArea(TrialGrid.Point(next.Node))||!Free(TrialGrid.Point(e.Node),TrialGrid.Point(next.Node)))continue;
                    long cost=e.G+next.Cost;
                    if(_closed.Contains(next.Node))
                    {if(_g[next.Node]==cost&&e.Node<_parent[next.Node])_parent[next.Node]=e.Node;continue;}
                    if(!_g.TryGetValue(next.Node,out long old)||cost<old) {
                        _g[next.Node]=cost;_parent[next.Node]=e.Node;Push(new Entry(next.Node,cost,H(next.Node)));
                    } else if(cost==old && e.Node<_parent[next.Node]) _parent[next.Node]=e.Node;
                }
            }
            return used;
        }
        private void Finish() {
            if(_best<0){Status=TrialSearchStatus.NoPath;return;}
            var endpoint=_postGoals==null ? Destination : _postGoals[_best].Point;
            var list=new List<TrialPoint>{endpoint};
            for(int n=_best;n>=0;n=_parent[n])list.Add(TrialGrid.Point(n));
            list.Add(Start);list.Reverse();Path=new List<TrialPoint>();
            foreach(var p in list)if(Path.Count==0||!Path[Path.Count-1].Equals(p))Path.Add(p);
            Cost=_bestCost-(_postGoals==null?0:_postGoals[_best].Penalty);Status=TrialSearchStatus.Found;
        }
        public TrialSearch Clone() {
            var copy=(TrialSearch)MemberwiseClone();
            copy._heap=new List<Entry>(_heap);copy._g=new Dictionary<int,long>(_g);copy._parent=new Dictionary<int,int>(_parent);
            copy._closed=new HashSet<int>(_closed);copy._goals=new Dictionary<int,long>(_goals);copy.Path=new List<TrialPoint>(Path);copy._reserved=(TrialPoint[])_reserved.Clone();return copy;
        }
        internal void Validate(TrialGrid grid,TrialBranch branch,long key,TrialPoint goal)
        {
            void Require(bool valid){if(!valid)throw new InvalidOperationException("Invalid navigation search checkpoint");}
            bool Point(TrialPoint p)=>p.X>=0&&p.X<=62000000&&p.Z>=0&&p.Z<=28000000&&grid.Map.Clear(p);
            Require(Branch==branch&&RequestKey==key&&Destination.Equals(goal)&&Point(Start)&&Point(Destination));
            Require(Enum.IsDefined(typeof(TrialSearchStatus),Status)&&Expansions==_closed.Count&&Expansions<=TrialGrid.Count&&Cost>=0);
            Require(_g.Count==_parent.Count&&_g.Count<=TrialGrid.Count&&_heap.Count<=TrialGrid.Count*8&&_goals.Count<=9);
            Require(_reserved.All(Point));
            // Reconstruct the connectors, including area and reserved-disc filters.
            var initial=new TrialSearch(grid,Start,Destination,Branch,RequestKey,_reserved,_area);
            Require(_goals.Count==initial._goals.Count&&_goals.All(e=>initial._goals.TryGetValue(e.Key,out long cost)&&cost==e.Value));
            foreach(var e in _g)
            {
                Require(grid.Allowed(e.Key,Branch)&&InArea(TrialGrid.Point(e.Key))&&e.Value>=0&&e.Value<=1000000000000&&_parent.ContainsKey(e.Key));
                int parent=_parent[e.Key];
                if(parent==-1)Require(initial._g.TryGetValue(e.Key,out long rootCost)&&rootCost==e.Value);
                else Require(_closed.Contains(parent)&&_g.ContainsKey(parent)&&
                    grid.Neighbours(parent,Branch).Any(n=>n.Node==e.Key&&_g[parent]+n.Cost==e.Value)&&
                    Free(TrialGrid.Point(parent),TrialGrid.Point(e.Key)));
            }
            foreach(int n in _closed)
            {
                Require(_g.ContainsKey(n));
                // Every expanded edge was relaxed. Missing work cannot become NoPath.
                foreach(var next in grid.Neighbours(n,Branch))
                    if(InArea(TrialGrid.Point(next.Node))&&Free(TrialGrid.Point(n),TrialGrid.Point(next.Node)))
                        Require(_g.TryGetValue(next.Node,out long cost)&&cost<=_g[n]+next.Cost);
            }
            foreach(var root in initial._g)Require(_g.TryGetValue(root.Key,out long cost)&&cost<=root.Value);
            foreach(var e in _goals)Require(grid.Allowed(e.Key,Branch)&&e.Value>=0&&e.Value==TrialPoint.Length(TrialGrid.Point(e.Key),Destination)&&grid.Map.Segment(TrialGrid.Point(e.Key),Destination));
            for(int i=0;i<_heap.Count;i++)
            {
                var e=_heap[i];Require(_g.ContainsKey(e.Node)&&e.G>=_g[e.Node]&&e.G<=1000000000000&&e.H==H(e.Node));
                if(i>0)Require(!Before(e,_heap[(i-1)/2]));
            }
            var queued=new HashSet<int>(_heap.Where(e=>!_closed.Contains(e.Node)&&e.G==_g[e.Node]).Select(e=>e.Node));
            foreach(int n in _g.Keys)Require(_closed.Contains(n)||queued.Contains(n));
            // Pending may legitimately have an empty heap after its last budgeted pop.
            var best=_closed.Where(n=>_goals.ContainsKey(n)).OrderBy(n=>_g[n]+_goals[n]).ThenBy(n=>n).DefaultIfEmpty(-1).First();
            Require(_best==best);
            Require(_best==-1?_bestCost==long.MaxValue:_closed.Contains(_best)&&_goals.ContainsKey(_best)&&_bestCost==_g[_best]+_goals[_best]);
            Require(Status!=TrialSearchStatus.NoPath||_best==-1&&_heap.Count==0);
            Require(Status!=TrialSearchStatus.Found||_best>=0&&(_heap.Count==0||_heap[0].G+_heap[0].H>_bestCost));
            Require(Status!=TrialSearchStatus.Found||Path.Count>0&&Path[0].Equals(Start)&&Path[Path.Count-1].Equals(Destination)&&Cost==_bestCost);
            Require(Status==TrialSearchStatus.Found||Path.Count==0);
            Require(Path.All(Point));
            for(int i=1;i<Path.Count;i++)Require(grid.Map.Segment(Path[i-1],Path[i])&&Free(Path[i-1],Path[i]));
            if(Status==TrialSearchStatus.Found)
            {
                var expected=Clone();expected.Finish();
                Require(Path.SequenceEqual(expected.Path));
            }
        }
        public string Fingerprint => $"{RequestKey}:{Status}:{Expansions}:{_heap.Count}:{_closed.Count}:{_best}:{_bestCost}:"+
            string.Join(";",_heap.Select(e=>$"{e.Node},{e.G},{e.H}"))+"|"+string.Join(";",_g.OrderBy(e=>e.Key).Select(e=>$"{e.Key},{e.Value},{_parent[e.Key]}"));
    }
}
