using System;

namespace RevitIntelligentChat.Core.Revit
{
    /// <summary>View-plane geometry for annotation layout; coordinates use the caller's consistent units.</summary>
    public static class AnnotationGeometry2D
    {
        public readonly struct Point
        {
            public Point(double x, double y) { X = x; Y = y; }
            public double X { get; }
            public double Y { get; }
        }

        public static double DistanceSquared(Point a, Point b)
        {
            var x = a.X - b.X; var y = a.Y - b.Y; return x * x + y * y;
        }

        public static Point ClosestPoint(Point a, Point b, Point p)
        {
            var dx = b.X - a.X; var dy = b.Y - a.Y; var length2 = dx * dx + dy * dy;
            if (length2 < 1e-20) return a;
            var t = Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / length2));
            return new Point(a.X + t * dx, a.Y + t * dy);
        }

        public static bool SegmentIntersectsRectangle(Point a, Point b, double x0, double y0, double x1, double y1, double padding)
        {
            x0 -= padding; y0 -= padding; x1 += padding; y1 += padding;
            var t0 = 0.0; var t1 = 1.0; var dx = b.X - a.X; var dy = b.Y - a.Y;
            return Clip(-dx, a.X - x0, ref t0, ref t1) && Clip(dx, x1 - a.X, ref t0, ref t1) &&
                   Clip(-dy, a.Y - y0, ref t0, ref t1) && Clip(dy, y1 - a.Y, ref t0, ref t1);
        }

        private static bool Clip(double p, double q, ref double t0, ref double t1)
        {
            if (Math.Abs(p) < 1e-12) return q >= 0;
            var r = q / p;
            if (p < 0) { if (r > t1) return false; if (r > t0) t0 = r; }
            else { if (r < t0) return false; if (r < t1) t1 = r; }
            return true;
        }

        private static double Cross(Point a, Point b, Point c) => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
        private static bool OnSegment(Point a, Point b, Point p) => p.X >= Math.Min(a.X, b.X) - 1e-10 && p.X <= Math.Max(a.X, b.X) + 1e-10 &&
            p.Y >= Math.Min(a.Y, b.Y) - 1e-10 && p.Y <= Math.Max(a.Y, b.Y) + 1e-10;

        public static bool SegmentsIntersect(Point a, Point b, Point c, Point d)
        {
            var c1 = Cross(a, b, c); var c2 = Cross(a, b, d); var c3 = Cross(c, d, a); var c4 = Cross(c, d, b);
            if (((c1 > 0 && c2 < 0) || (c1 < 0 && c2 > 0)) && ((c3 > 0 && c4 < 0) || (c3 < 0 && c4 > 0))) return true;
            return (Math.Abs(c1) < 1e-10 && OnSegment(a, b, c)) || (Math.Abs(c2) < 1e-10 && OnSegment(a, b, d)) ||
                   (Math.Abs(c3) < 1e-10 && OnSegment(c, d, a)) || (Math.Abs(c4) < 1e-10 && OnSegment(c, d, b));
        }

        public static bool SegmentsWithinDistance(Point a, Point b, Point c, Point d, double distance)
        {
            if (SegmentsIntersect(a, b, c, d)) return true;
            var limit = distance * distance;
            return DistanceSquared(a, ClosestPoint(c, d, a)) <= limit || DistanceSquared(b, ClosestPoint(c, d, b)) <= limit ||
                   DistanceSquared(c, ClosestPoint(a, b, c)) <= limit || DistanceSquared(d, ClosestPoint(a, b, d)) <= limit;
        }
    }
}
