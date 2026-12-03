using System;
using System.Collections.Generic;
using System.Globalization;
using MeshFit.Core.Geometry;

namespace MeshFit.Core.Fitting
{
    public enum ReferenceKind { Plane, Axis, Point }

    /// <summary>
    /// The "core" reference geometry behind a fitted primitive, for modeling from it instead of from a surface:
    /// a plane for a planar region, the central axis of a cylinder, cone or torus, the centre point of a sphere.
    /// </summary>
    public sealed class ReferenceItem
    {
        public ReferenceKind Kind { get; internal set; }
        /// <summary>Plane: point on the plane under the region's centre. Axis: middle of the segment. Point: the point.</summary>
        public Vec3 Origin { get; internal set; }
        /// <summary>Plane: unit normal. Axis: unit direction. Point: zero.</summary>
        public Vec3 Direction { get; internal set; }
        /// <summary>Plane: in-plane X direction (from the fit's frame).</summary>
        public Vec3 XAxis { get; internal set; }
        /// <summary>Axis: ends of the segment covering the region along the axis (plus the margin).</summary>
        public Vec3 Start { get; internal set; }
        public Vec3 End { get; internal set; }
        /// <summary>The surface it comes from.</summary>
        public SurfaceKind Source { get; internal set; }

        public double Length => Start.DistanceTo(End);

        public string Describe(double k, string unit)
        {
            string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
            string P(Vec3 v) => $"({F(v.X * k)}, {F(v.Y * k)}, {F(v.Z * k)}) {unit}";
            string D(Vec3 v) => $"({F(v.X)}, {F(v.Y)}, {F(v.Z)})";
            switch (Kind)
            {
                case ReferenceKind.Plane: return $"Plane through {P(Origin)}, normal {D(Direction)}";
                case ReferenceKind.Axis: return $"Axis of the {Source.ToString().ToLowerInvariant()} through {P(Origin)}, direction {D(Direction)}, length {F(Length * k)} {unit}";
                default: return $"Centre point {P(Origin)}";
            }
        }
    }

    public static class ReferenceGeometry
    {
        /// <summary>
        /// Reference geometry for a fitted surface. <paramref name="regionPoints"/> (the region's scan points) place
        /// the plane origin and size the axis; <paramref name="margin"/> extends the axis past the region at both
        /// ends (fraction of its length). Null for freeform surfaces.
        /// </summary>
        public static ReferenceItem From(FittedSurface s, IReadOnlyList<Vec3> regionPoints, double margin = 0.1)
        {
            if (s == null) return null;
            margin = Math.Max(0, margin);
            switch (s)
            {
                case PlaneSurface p:
                {
                    var c = Centroid(regionPoints, p.Origin);
                    return new ReferenceItem
                    {
                        Kind = ReferenceKind.Plane, Source = s.Kind, Origin = p.Project(c), Direction = p.Normal,
                        XAxis = p.Frame.XAxis, Start = p.Project(c), End = p.Project(c)
                    };
                }
                case CylinderSurface cy: return Axis(s.Kind, cy.AxisPoint, cy.Axis, regionPoints, margin, cy.Radius);
                case ConeSurface co: return Axis(s.Kind, co.Center, co.Axis, regionPoints, margin, Math.Abs(co.Radius));
                case TorusSurface to: return Axis(s.Kind, to.Center, to.Axis, regionPoints, margin, to.MajorRadius + to.MinorRadius);
                case SphereSurface sp:
                    return new ReferenceItem { Kind = ReferenceKind.Point, Source = s.Kind, Origin = sp.Center, Start = sp.Center, End = sp.Center };
                default: return null;
            }
        }

        private static ReferenceItem Axis(SurfaceKind source, Vec3 through, Vec3 dir, IReadOnlyList<Vec3> pts, double margin, double radius)
        {
            dir = dir.Normalized();
            double tMin = double.PositiveInfinity, tMax = double.NegativeInfinity;
            if (pts != null)
                foreach (var q in pts)
                {
                    double t = (q - through).Dot(dir);
                    if (t < tMin) tMin = t;
                    if (t > tMax) tMax = t;
                }
            if (double.IsInfinity(tMin)) { tMin = -radius; tMax = radius; }
            double len = tMax - tMin;
            // A short band (e.g. a thin ring) still gets an axis long enough to pick and to mate to.
            double minLen = Math.Max(radius, 1e-3);
            if (len < minLen) { double mid = (tMin + tMax) / 2; tMin = mid - minLen / 2; tMax = mid + minLen / 2; len = minLen; }
            tMin -= len * margin; tMax += len * margin;
            // Point the axis along the positive side of its largest component (stable, readable direction).
            double ax = Math.Abs(dir.X), ay = Math.Abs(dir.Y), az = Math.Abs(dir.Z);
            double major = ax >= ay && ax >= az ? dir.X : ay >= az ? dir.Y : dir.Z;
            if (major < 0)
            {
                dir = -dir; double t0 = tMin; tMin = -tMax; tMax = -t0;
            }
            var a = through + dir * tMin;
            var b = through + dir * tMax;
            return new ReferenceItem { Kind = ReferenceKind.Axis, Source = source, Origin = (a + b) * 0.5, Direction = dir, Start = a, End = b };
        }

        private static Vec3 Centroid(IReadOnlyList<Vec3> pts, Vec3 fallback)
        {
            if (pts == null || pts.Count == 0) return fallback;
            var sum = new Vec3(0, 0, 0);
            foreach (var p in pts) sum += p;
            return sum / pts.Count;
        }
    }
}
