using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Aetherforge.Domain.NavigationTrial
{
    public readonly struct TrialFraction : IComparable<TrialFraction>
    {
        public BigInteger Numerator { get; }
        private readonly BigInteger _denominator;
        public BigInteger Denominator => _denominator.IsZero ? BigInteger.One : _denominator;

        public TrialFraction(BigInteger numerator, BigInteger denominator)
        {
            if (denominator.IsZero) throw new DivideByZeroException();
            var divisor = BigInteger.GreatestCommonDivisor(numerator, denominator) * denominator.Sign;
            Numerator = numerator / divisor;
            _denominator = denominator / divisor;
        }

        public static implicit operator TrialFraction(long value) => new TrialFraction(value, 1);
        public static TrialFraction operator +(TrialFraction a, TrialFraction b) =>
            new TrialFraction(a.Numerator * b.Denominator + b.Numerator * a.Denominator, a.Denominator * b.Denominator);
        public static TrialFraction operator -(TrialFraction a, TrialFraction b) =>
            new TrialFraction(a.Numerator * b.Denominator - b.Numerator * a.Denominator, a.Denominator * b.Denominator);
        public static TrialFraction operator *(TrialFraction a, TrialFraction b) =>
            new TrialFraction(a.Numerator * b.Numerator, a.Denominator * b.Denominator);
        public static TrialFraction operator /(TrialFraction a, TrialFraction b) =>
            new TrialFraction(a.Numerator * b.Denominator, a.Denominator * b.Numerator);
        public int CompareTo(TrialFraction other) => (Numerator * other.Denominator).CompareTo(other.Numerator * Denominator);
        public static bool operator <(TrialFraction a, TrialFraction b) => a.CompareTo(b) < 0;
        public static bool operator >(TrialFraction a, TrialFraction b) => a.CompareTo(b) > 0;
        public static bool operator <=(TrialFraction a, TrialFraction b) => a.CompareTo(b) <= 0;
        public static bool operator >=(TrialFraction a, TrialFraction b) => a.CompareTo(b) >= 0;
        public long Floor()
        {
            var quotient = BigInteger.DivRem(Numerator, Denominator, out var remainder);
            return (long)(remainder.Sign < 0 ? quotient - 1 : quotient);
        }
        public long Ceiling()
        {
            var quotient = BigInteger.DivRem(Numerator, Denominator, out var remainder);
            return (long)(remainder.Sign > 0 ? quotient + 1 : quotient);
        }
        public override string ToString() => FormattableString.Invariant($"{Numerator}/{Denominator}");
    }

    // An exact time is either rational or a selected root of a primitive integer
    // polynomial in absolute simulation microseconds. Floating point is unnecessary.
    public sealed class TrialContactTime : IComparable<TrialContactTime>
    {
        public TrialFraction? Rational { get; }
        public BigInteger A { get; }
        public BigInteger B { get; }
        public BigInteger C { get; }
        public int Root { get; }
        private readonly BigInteger _discriminant;
        private readonly BigInteger _integerSquareRoot;

        internal TrialContactTime(TrialFraction rational) => Rational = rational;

        internal TrialContactTime(TrialFraction a, TrialFraction b, TrialFraction c, int root)
        {
            var ai = a.Numerator * b.Denominator * c.Denominator;
            var bi = b.Numerator * a.Denominator * c.Denominator;
            var ci = c.Numerator * a.Denominator * b.Denominator;
            var divisor = BigInteger.GreatestCommonDivisor(ai, BigInteger.GreatestCommonDivisor(bi, ci));
            A = ai / divisor;
            B = bi / divisor;
            C = ci / divisor;
            Root = root;
            _discriminant = B * B - 4 * A * C;
            _integerSquareRoot = IntegerSquareRoot(_discriminant);
            if (_integerSquareRoot * _integerSquareRoot == _discriminant)
                Rational = new TrialFraction(-B + root * _integerSquareRoot, 2 * A);
        }

        private static BigInteger IntegerSquareRoot(BigInteger value)
        {
            if (value <= 1) return value;
            BigInteger upper = BigInteger.One << (4 * value.ToByteArray().Length);
            while (true)
            {
                BigInteger next = (upper + value / upper) / 2;
                if (next >= upper) return upper;
                upper = next;
            }
        }

        public int CompareTo(TrialFraction time)
        {
            if (Rational is TrialFraction rational) return rational.CompareTo(time);
            var offset = 2 * A * time.Numerator + B * time.Denominator;
            if (offset.Sign != Root) return Root;
            var square = _discriminant * time.Denominator * time.Denominator;
            return Root * square.CompareTo(offset * offset);
        }

        public int CompareTo(TrialContactTime? other)
        {
            if (other == null) return 1;
            if (other.Rational is TrialFraction rational) return CompareTo(rational);
            if (Rational is TrialFraction own) return -other.CompareTo(own);
            if (A == other.A && B == other.B && C == other.C) return Root.CompareTo(other.Root);

            // Irrational quadratics with different primitive polynomials cannot
            // share a root. Refine one isolating interval until it excludes the other.
            var lo = new TrialFraction(-B + Root * _integerSquareRoot - (Root < 0 ? 1 : 0), 2 * A);
            var hi = new TrialFraction(-B + Root * _integerSquareRoot + (Root > 0 ? 1 : 0), 2 * A);
            while (true)
            {
                if (other.CompareTo(lo) <= 0) return 1;
                if (other.CompareTo(hi) >= 0) return -1;
                var mid = (lo + hi) / 2;
                if (CompareTo(mid) < 0) hi = mid;
                else lo = mid;
            }
        }

        public long Floor()
        {
            if (Rational is TrialFraction rational) return rational.Floor();
            var lower = new TrialFraction(-B + Root * _integerSquareRoot - (Root < 0 ? 1 : 0), 2 * A).Floor();
            return CompareTo(checked(lower + 1)) < 0 ? lower : lower + 1;
        }

        public override string ToString() => Rational?.ToString() ??
            FormattableString.Invariant($"({A},{B},{C})[{Root}]");

        internal TrialFraction Approximate()
        {
            if (Rational is TrialFraction rational) return rational;
            BigInteger scale = BigInteger.One << 40;
            return new TrialFraction(-B * scale + Root * IntegerSquareRoot(_discriminant << 80), 2 * A * scale);
        }
    }

    // A straight segment stops at its exact arrival, including when arrival
    // precedes the integer at which the next intent may start.
    public readonly struct TrialTrajectory
    {
        public TrialRational From { get; }
        public TrialRational To { get; }
        public long StartUs { get; }
        public TrialFraction ArrivalUs { get; }

        public TrialTrajectory(TrialRational from, TrialRational to, long startUs, TrialFraction arrivalUs)
        {
            if (arrivalUs < startUs || from.D.Sign <= 0 || to.D.Sign <= 0 ||
                (arrivalUs <= startUs && !from.SamePosition(to)))
                throw new ArgumentException("Invalid navigation trajectory");
            From = from;
            To = to;
            StartUs = startUs;
            ArrivalUs = arrivalUs;
        }

        public TrialRational At(TrialFraction time)
        {
            if (time <= StartUs) return From;
            if (time >= ArrivalUs) return To;
            var elapsed = (time - StartUs) / (ArrivalUs - StartUs);
            return TrialRational.Blend(From, To, elapsed.Numerator, elapsed.Denominator);
        }

        internal TrialTrajectory Stop(long at) => new TrialTrajectory(At(at), At(at), at, at);
    }

    public enum TrialContactKind { Solid, Floor, Pair, Reservation }

    public sealed class TrialContactWitness
    {
        public TrialContactKind Kind { get; }
        public int FirstActor { get; }
        public int SecondActor { get; }
        public int Edge { get; }
        public TrialContactTime Time { get; }
        public TrialPoint EdgeStart { get; }
        public TrialPoint EdgeEnd { get; }
        public TrialTrajectory FirstPath { get; }
        public TrialTrajectory SecondPath { get; }

        internal TrialContactWitness(TrialContactKind kind, int first, int second, int edge,
            TrialContactTime time, TrialTrajectory firstPath, TrialTrajectory secondPath,
            TrialPoint edgeStart = default, TrialPoint edgeEnd = default)
        {
            Kind = kind;
            FirstActor = first;
            SecondActor = second;
            Edge = edge;
            Time = time;
            FirstPath = firstPath;
            SecondPath = secondPath;
            EdgeStart = edgeStart;
            EdgeEnd = edgeEnd;
        }

        public override string ToString() => $"{Kind}:{Edge}:{FirstActor}:{SecondActor}@{Time}";

        // Contact centres are expressed by the two analytic paths and Time.
        // These metre values are for diagnostics and presentation only.
        public ((double X, double Z) First, (double X, double Z) Second, (double X, double Z) Normal)? SampleGeometry()
        {
            var time = Time.Approximate();
            var first = FirstPath.At(time);
            var second = SecondActor >= 0 ? SecondPath.At(time) : ClosestPoint(first);
            double dx = first.MetresX - second.MetresX;
            double dz = first.MetresZ - second.MetresZ;
            double length = Math.Sqrt(dx * dx + dz * dz);
            if (length == 0) return null;
            double nx = dx / length;
            double nz = dz / length;
            return SecondActor >= 0
                ? ((first.MetresX - .35 * nx, first.MetresZ - .35 * nz),
                   (second.MetresX + .35 * nx, second.MetresZ + .35 * nz), (nx, nz))
                : ((first.MetresX, first.MetresZ), (second.MetresX, second.MetresZ), (nx, nz));
        }

        public int ClearanceSignAt(TrialFraction time)
        {
            var first = FirstPath.At(time);
            var second = SecondActor >= 0 ? SecondPath.At(time) : ClosestPoint(first);
            var dx = first.X * second.D - second.X * first.D;
            var dz = first.Z * second.D - second.Z * first.D;
            var radius = (SecondActor >= 0 ? 800000 : 450000) * first.D * second.D;
            return (dx * dx + dz * dz).CompareTo(radius * radius);
        }

        private TrialRational ClosestPoint(TrialRational pose) => new TrialRational(
            BigInteger.Min(EdgeEnd.X * pose.D, BigInteger.Max(EdgeStart.X * pose.D, pose.X)),
            BigInteger.Min(EdgeEnd.Z * pose.D, BigInteger.Max(EdgeStart.Z * pose.D, pose.Z)), pose.D);
    }

    public sealed class TrialContactResult
    {
        public bool InvalidStart { get; }
        public long SafeThroughUs { get; }
        public long? FirstInvalidUs { get; }
        public TrialContactWitness? Touch { get; }
        public IReadOnlyList<TrialContactWitness> Contacts { get; }
        public bool Blocked => Contacts.Count > 0;

        internal TrialContactResult(bool invalid, long safe, long? firstInvalid, TrialContactWitness? touch,
            TrialContactWitness[] contacts)
        {
            InvalidStart = invalid;
            SafeThroughUs = safe;
            FirstInvalidUs = firstInvalid;
            Touch = touch;
            Contacts = Array.AsReadOnly(contacts);
        }
    }

    public static class TrialFirstContact
    {
        public const string Policy = "clearance-100000/trial-boundaries-v1";

        public static string GeometryIdentity(TrialMap map) =>
            $"{TrialMap.Identity}/{map.Hash}/machine-23,31,8,20/{Policy}";

        public static (int Edge, bool Machine, TrialFraction Parameter)? FirstSightObstruction(
            TrialMap map, TrialRational from, TrialRational to)
        {
            (int Edge, bool Machine, TrialFraction Parameter)? result = null;
            for (int edge = 0; edge < map.Boundary.Count; edge++)
            {
                var (a, b) = map.Boundary[edge];
                bool vertical = a.X == b.X;
                var across = Coordinate(from, !vertical);
                var along = Coordinate(from, vertical);
                var acrossStep = Coordinate(to, !vertical) - across;
                var alongStep = Coordinate(to, vertical) - along;
                long line = vertical ? a.X : a.Z;
                long low = vertical ? a.Z : a.X;
                long high = vertical ? b.Z : b.X;
                TrialFraction time = 0;
                if (acrossStep.Numerator.IsZero)
                {
                    if (across.CompareTo(line) != 0) continue;
                    if (along < low || along > high)
                    {
                        if (alongStep.Numerator.IsZero) continue;
                        time = ((along < low ? low : high) - along) / alongStep;
                    }
                }
                else time = (line - across) / acrossStep;
                var at = along + time * alongStep;
                if (time < 0 || time > 1 || at < low || at > high) continue;
                if (result == null || time < result.Value.Parameter)
                    result = (edge, map.IsMachineEdge(a, b), time);
            }
            return result;
        }

        private sealed class Forbidden
        {
            internal readonly TrialContactWitness Witness;
            internal readonly TrialContactTime End;
            internal readonly bool IncludesEnd;
            internal Forbidden(TrialContactWitness witness, TrialContactTime end, bool includesEnd)
            { Witness = witness; End = end; IncludesEnd = includesEnd; }
        }

        public static TrialContactResult Query(TrialMap map, IReadOnlyList<TrialTrajectory> paths, long from, long to)
        {
            if (map == null) throw new ArgumentNullException(nameof(map));
            return QueryCore(map, paths, from, to, null);
        }

        internal static TrialContactResult QueryMovement(TrialMap map, IReadOnlyList<TrialTrajectory> paths,
            bool[] active, long from, long to, long[]? radii = null) => QueryCore(map, paths, from, to, active, radii);

        private static TrialContactResult QueryCore(TrialMap map, IReadOnlyList<TrialTrajectory> paths,
            long from, long to, bool[]? active, long[]? radii = null)
        {
            if (from < 0 || to < from || paths.Any(path => path.StartUs > from))
                throw new ArgumentException("Invalid first-contact interval");
            var forbidden = new List<Forbidden>();
            TrialContactWitness? touch = null;
            bool invalid = false;

            int CompareWitness(TrialContactWitness a, TrialContactWitness b)
            {
                int order = a.Time.CompareTo(b.Time);
                if (order != 0) return order;
                order = (a.Edge < 0).CompareTo(b.Edge < 0);
                if (order != 0) return order;
                order = a.Edge.CompareTo(b.Edge);
                if (order != 0) return order;
                order = a.FirstActor.CompareTo(b.FirstActor);
                return order != 0 ? order : a.SecondActor.CompareTo(b.SecondActor);
            }

            void Measure(TrialFraction lo, TrialFraction hi, TrialFraction x0, TrialFraction z0,
                TrialFraction x1, TrialFraction z1, long radius, TrialContactKind kind, int first,
                int second, int edge, TrialPoint edgeStart = default, TrialPoint edgeEnd = default)
            {
                TrialContactWitness Witness(TrialContactTime time) => new TrialContactWitness(kind, first, second, edge,
                    time, paths[first], second < 0 ? default : paths[second], edgeStart, edgeEnd);
                void Touch(TrialContactTime time)
                {
                    if (active != null) return;
                    var candidate = Witness(time);
                    if (touch == null || CompareWitness(candidate, touch) < 0) touch = candidate;
                }

                var radiusSquared = (TrialFraction)(radius * radius);
                var startSign = (x0 * x0 + z0 * z0).CompareTo(radiusSquared);
                if (lo.CompareTo(from) == 0 && startSign < 0) invalid = true;
                if (startSign == 0) Touch(new TrialContactTime(lo));
                if (hi <= lo) return;
                var dx = x1 - x0;
                var dz = z1 - z0;
                // The common safe case exits before constructing absolute roots.
                var travelSquared = dx * dx + dz * dz;
                if (travelSquared.Numerator.IsZero)
                {
                    if (startSign < 0) forbidden.Add(new Forbidden(Witness(new TrialContactTime(lo)), new TrialContactTime(hi), true));
                    return;
                }
                var endSign = (x1 * x1 + z1 * z1).CompareTo(radiusSquared);
                var dot = x0 * dx + z0 * dz;
                int minimumSign = dot >= 0 ? startSign : dot + travelSquared <= 0 ? endSign :
                    (x0 * x0 + z0 * z0 - dot * dot / travelSquared).CompareTo(radiusSquared);
                if (minimumSign > 0) return;
                var vx = dx / (hi - lo);
                var vz = dz / (hi - lo);
                var x = x0 - vx * lo;
                var z = z0 - vz * lo;
                var a = vx * vx + vz * vz;
                var b = 2 * (x * vx + z * vz);
                var c = x * x + z * z - radiusSquared;
                var entry = new TrialContactTime(a, b, c, -1);
                if (entry.CompareTo(lo) >= 0 && entry.CompareTo(hi) <= 0) Touch(entry);
                if (minimumSign == 0) return;
                var exit = new TrialContactTime(a, b, c, 1);
                if (entry.CompareTo(lo) < 0) entry = new TrialContactTime(lo);
                bool includesEnd = endSign < 0;
                if (includesEnd) exit = new TrialContactTime(hi);
                forbidden.Add(new Forbidden(Witness(entry), exit, includesEnd));
            }

            for (int first = 0; first < paths.Count; first++)
            {
                if (active != null && !active[first]) continue;
                var p = paths[first];
                var start = p.At(from);
                var end = p.At(to);
                long clearance = (radii?[first] ?? 350000) + 100000;
                {
                    if (!map.Inside(start)) invalid = true;
                    for (int edge = 0; edge < map.Boundary.Count; edge++)
                    {
                        var (a, b) = map.Boundary[edge];
                        if (Outside(start.X, start.D, end.X, end.D, Math.Min(a.X,b.X), Math.Max(a.X,b.X), clearance) ||
                            Outside(start.Z, start.D, end.Z, end.D, Math.Min(a.Z,b.Z), Math.Max(a.Z,b.Z), clearance)) continue;
                        bool vertical = a.X == b.X;
                        long alongLow = vertical ? a.Z : a.X;
                        long alongHigh = vertical ? b.Z : b.X;
                        long across = vertical ? a.X : a.Z;
                        var cuts = Cuts(from, to, p);
                        var s = Coordinate(start, vertical);
                        var e = Coordinate(end, vertical);
                        if (s.CompareTo(e) != 0)
                        {
                            var arrival = p.ArrivalUs < to ? p.ArrivalUs : to;
                            foreach (long value in new[] { alongLow, alongHigh })
                            {
                                var time = from + (arrival - from) * (value - s) / (e - s);
                                if (time > from && time < arrival) cuts.Add(time);
                            }
                            cuts.Sort();
                        }
                        var kind = map.IsMachineEdge(a, b) ? TrialContactKind.Solid : TrialContactKind.Floor;
                        foreach (var (lo, hi) in Intervals(cuts))
                        {
                            var l = p.At(lo);
                            var r = p.At(hi);
                            TrialFraction u = Coordinate(l, vertical);
                            TrialFraction v = Coordinate(r, vertical);
                            var mid = (u + v) / 2;
                            var du = mid < alongLow ? u - alongLow : mid > alongHigh ? u - alongHigh : 0;
                            var dv = mid < alongLow ? v - alongLow : mid > alongHigh ? v - alongHigh : 0;
                            Measure(lo, hi, Coordinate(l,!vertical) - across, du, Coordinate(r,!vertical) - across,
                                dv, clearance, kind, first, -1, edge, a, b);
                        }
                    }
                }

                for (int second = first + 1; second < paths.Count; second++)
                {
                    if (active != null && !active[second]) continue;
                    var q = paths[second];
                    long separation = (radii?[first] ?? 350000) + (radii?[second] ?? 350000) + 100000;
                    foreach (var (lo, hi) in Intervals(Cuts(from, to, p, q)))
                    {
                        var l = p.At(lo); var r = p.At(hi);
                        var m = q.At(lo); var n = q.At(hi);
                        // Most intervals have well-separated bodies; keep the
                        // inexpensive exact boolean predicate on that hot path.
                        bool separated = TrialRational.Swept(l, r, m, n, separation);
                        if (active != null && separated) continue;
                        Measure(lo, hi, Coordinate(l,false)-Coordinate(m,false), Coordinate(l,true)-Coordinate(m,true),
                            Coordinate(r,false)-Coordinate(n,false), Coordinate(r,true)-Coordinate(n,true),
                            separation, TrialContactKind.Pair, first, second, -1);
                    }
                }
            }

            if (forbidden.Count == 0)
                return new TrialContactResult(invalid, invalid ? from : to, null, touch, Array.Empty<TrialContactWitness>());
            forbidden.Sort((a, b) => CompareWitness(a.Witness, b.Witness));
            var entryTime = forbidden[0].Witness.Time;
            var ties = forbidden.TakeWhile(part => part.Witness.Time.CompareTo(entryTime) == 0)
                .Select(part => part.Witness).GroupBy(w => (w.Kind, w.Edge, w.FirstActor, w.SecondActor))
                .Select(group => group.First()).ToArray();
            long safe = entryTime.Floor();
            var endTime = forbidden[0].End;
            bool inclusive = forbidden[0].IncludesEnd;
            foreach (var part in forbidden.Skip(1))
            {
                int startOrder = part.Witness.Time.CompareTo(endTime);
                if (startOrder > 0 || (startOrder == 0 && !inclusive)) break;
                int endOrder = part.End.CompareTo(endTime);
                if (endOrder > 0) { endTime = part.End; inclusive = part.IncludesEnd; }
                else if (endOrder == 0) inclusive |= part.IncludesEnd;
            }
            long? firstInvalid = null;
            if (invalid) firstInvalid = from;
            else if (safe < to)
            {
                int compare = endTime.CompareTo(safe + 1);
                if (compare > 0 || (compare == 0 && inclusive)) firstInvalid = safe + 1;
            }
            return new TrialContactResult(invalid, invalid ? from : safe, firstInvalid, touch, ties);
        }

        private static bool Outside(BigInteger start, BigInteger sd, BigInteger end, BigInteger ed, long lo, long hi, long clearance) =>
            (start < (lo - clearance) * sd && end < (lo - clearance) * ed) ||
            (start > (hi + clearance) * sd && end > (hi + clearance) * ed);

        private static TrialFraction Coordinate(TrialRational p, bool z) => new TrialFraction(z ? p.Z : p.X, p.D);

        internal static List<TrialFraction> Cuts(long from, long to, TrialTrajectory a, TrialTrajectory? b = null)
        {
            var cuts = new List<TrialFraction>(4) { from };
            if (a.ArrivalUs > from && a.ArrivalUs < to) cuts.Add(a.ArrivalUs);
            if (b is TrialTrajectory second && second.ArrivalUs > from && second.ArrivalUs < to &&
                second.ArrivalUs.CompareTo(a.ArrivalUs) != 0) cuts.Add(second.ArrivalUs);
            cuts.Add(to);
            cuts.Sort();
            return cuts;
        }

        internal static IEnumerable<(TrialFraction Lo, TrialFraction Hi)> Intervals(List<TrialFraction> cuts)
        {
            for (int i = 1; i < cuts.Count; i++) yield return (cuts[i - 1], cuts[i]);
        }
    }
}
