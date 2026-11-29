using System;
using System.Numerics;

namespace Aetherforge.Domain.NavigationTrial
{
    // CORDIC v1: Q40 vectors and nanodegree angle table, rounded at both outputs.
    // Bearing zero is +X and positive angles point toward +Z.
    internal static class TrialYaw
    {
        private const long Scale = 1000000;
        private const long Q = 1L << 40;
        private const long Circle = 360000 * Scale;
        private const long Tolerance = 15000 * Scale + Scale / 2 - 1;
        public const int MarchRate = 360000;
        public const int PreparationRate = 540000;
        private static readonly long[] Angles =
        {
            45000000000,26565051177,14036243468,7125016349,3576334375,1789910608,895173710,447614171,
            223810500,111905677,55952892,27976453,13988227,6994114,3497057,1748528,
            874264,437132,218566,109283,54642,27321,13660,6830,3415,1708,854,427,213,107,53,27
        };

        public static int Bearing(TrialRational from, TrialRational to, int fallback = 0)
        {
            var dx = to.X * from.D - from.X * to.D;
            var dz = to.Z * from.D - from.Z * to.D;
            if (dx.IsZero) return dz.IsZero ? fallback : dz.Sign > 0 ? 90000 : 270000;
            if (dz.IsZero) return dx.Sign > 0 ? 0 : 180000;
            var max = BigInteger.Max(BigInteger.Abs(dx), BigInteger.Abs(dz));
            long x = (long)(dx * Q / max), z = (long)(dz * Q / max), angle = 0;
            if (x < 0) { angle = z >= 0 ? Circle / 2 : -Circle / 2; x = -x; z = -z; }
            for (int i = 0; i < Angles.Length && z != 0; i++)
            {
                int sign = Math.Sign(z);
                (x, z) = (x + sign * (z >> i), z - sign * (x >> i));
                angle += sign * Angles[i];
            }
            return (int)((Round(angle, Scale) + 360000) % 360000);
        }

        public static TrialPoint Ring(TrialPoint center, long radius, int bearing)
        {
            long angle = ((bearing % 360000 + 360000) % 360000) * Scale;
            if (angle == 0) return new TrialPoint(center.X + radius, center.Z);
            if (angle == Circle / 4) return new TrialPoint(center.X, center.Z + radius);
            if (angle == Circle / 2) return new TrialPoint(center.X - radius, center.Z);
            if (angle == Circle * 3 / 4) return new TrialPoint(center.X, center.Z - radius);
            if (angle > Circle / 2) angle -= Circle;
            long x = 667681663043, z = 0;
            if (Math.Abs(angle) > Circle / 4) { angle -= Math.Sign(angle) * Circle / 2; x = -x; }
            for (int i = 0; i < Angles.Length; i++)
            {
                int sign = angle >= 0 ? 1 : -1;
                (x, z) = (x - sign * (z >> i), z + sign * (x >> i));
                angle -= sign * Angles[i];
            }
            return new TrialPoint(center.X + Round(radius * x, Q), center.Z + Round(radius * z, Q));
        }

        private static long Round(long value, long divisor) => Math.Sign(value) * ((Math.Abs(value) + divisor / 2) / divisor);
        public static long Exact(int bearing) => bearing * Scale;
        public static int Millidegrees(long exact) => (int)((Round(exact, Scale) + 360000) % 360000);
        private static long Delta(long exact, int target)
        {
            long difference = (Exact(target) - exact + Circle) % Circle;
            return difference > Circle / 2 ? difference - Circle : difference;
        }
        public static long AlignInUs(long exact, int target, int rate)
        {
            long left = Math.Max(0, Math.Abs(Delta(exact, target)) - Tolerance);
            return (left + rate - 1) / rate;
        }
        public static int Error(long exact, int target) => (int)Round(Math.Abs(Delta(exact, target)), Scale);
        public static long Turn(long exact, int target, int rate, long elapsedUs)
        {
            long difference = Delta(exact, target);
            long change = Math.Min(Math.Abs(difference), checked(rate * elapsedUs));
            return (exact + Math.Sign(difference) * change + Circle) % Circle;
        }
    }
}
