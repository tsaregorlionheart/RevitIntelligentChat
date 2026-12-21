using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitIntelligentChat.Core.Revit
{
    /// <summary>Geometry-only rules used by the Revit network-size audit. Sizes are in mm and areas in mm².</summary>
    public static class MepNetworkSizeRules
    {
        public readonly struct Direction3
        {
            public readonly double X, Y, Z;
            public Direction3(double x, double y, double z) { X = x; Y = y; Z = z; }
            public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
            public double Dot(Direction3 b) => X * b.X + Y * b.Y + Z * b.Z;
        }

        public static double Area(string shape, double width, double height = 0)
        {
            if (width <= 0 || double.IsNaN(width) || double.IsInfinity(width)) return 0;
            if (string.Equals(shape, "round", StringComparison.OrdinalIgnoreCase)) return Math.PI * width * width / 4;
            if (height <= 0 || double.IsNaN(height) || double.IsInfinity(height)) return 0;
            if (string.Equals(shape, "rectangular", StringComparison.OrdinalIgnoreCase)) return width * height;
            if (string.Equals(shape, "oval", StringComparison.OrdinalIgnoreCase))
            {
                // Revit flat oval: straight center plus semicircular ends.
                var major = Math.Max(width, height); var minor = Math.Min(width, height);
                return (major - minor) * minor + Math.PI * minor * minor / 4;
            }
            return 0;
        }

        public static bool Larger(double a, double b, double tolerancePercent) =>
            a > 0 && b > 0 && a > b * (1 + Math.Max(0, tolerancePercent) / 100.0);

        /// <summary>Pick the opposing run ports of a three-port tee; reject ambiguous/non-opposing geometries.</summary>
        public static bool TryTeeRun(IReadOnlyList<Direction3> directions, out int run1, out int run2, out int branch)
        {
            run1 = run2 = branch = -1;
            if (directions == null || directions.Count != 3 || directions.Any(v => v.Length < 1e-8)) return false;
            var pairs = new List<Tuple<double, int, int>>();
            for (var i = 0; i < 3; i++) for (var j = i + 1; j < 3; j++)
                pairs.Add(Tuple.Create(directions[i].Dot(directions[j]) / (directions[i].Length * directions[j].Length), i, j));
            pairs.Sort((a, b) => a.Item1.CompareTo(b.Item1));
            if (pairs[0].Item1 > -0.85 || pairs[1].Item1 - pairs[0].Item1 < 0.1) return false;
            run1 = pairs[0].Item2; run2 = pairs[0].Item3; branch = 3 - run1 - run2;
            return true;
        }

        public static bool BranchExceedsRun(double branchArea, double run1Area, double run2Area, double tolerancePercent) =>
            Larger(branchArea, Math.Max(run1Area, run2Area), tolerancePercent);

        /// <summary>Return pinch/bulge only when the middle run differs from both neighboring runs.</summary>
        public static string LocalReversal(double previous, double middle, double next, double tolerancePercent)
        {
            if (previous <= 0 || middle <= 0 || next <= 0) return null;
            if (Larger(previous, middle, tolerancePercent) && Larger(next, middle, tolerancePercent)) return "local_narrowing";
            if (Larger(middle, previous, tolerancePercent) && Larger(middle, next, tolerancePercent)) return "local_widening";
            return null;
        }

        /// <param name="expectIncreaseAlongFlow">True for collecting/exhaust networks, false for distributing/supply networks; null if unknown.</param>
        public static bool WrongFlowChange(double inletArea, double outletArea, bool? expectIncreaseAlongFlow, double tolerancePercent)
        {
            if (!expectIncreaseAlongFlow.HasValue) return false;
            return expectIncreaseAlongFlow.Value ? Larger(inletArea, outletArea, tolerancePercent) : Larger(outletArea, inletArea, tolerancePercent);
        }
    }
}
