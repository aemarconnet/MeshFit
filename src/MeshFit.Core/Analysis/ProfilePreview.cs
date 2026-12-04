using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MeshFit.Core.Geometry;

namespace MeshFit.Core.Analysis
{
    /// <summary>
    /// What the Extrusion / Revolution wizards show before ✔: the sketch drawn where it will go, and the text
    /// report. Pure geometry (no SOLIDWORKS), so it is tested; the add-in only copies the result into the overlay.
    /// </summary>
    public sealed class ProfilePreview
    {
        /// <summary>Line segments, each as its two end points.</summary>
        public List<Vec3[]> Lines { get; } = new List<Vec3[]>();
        /// <summary>Arcs, each sampled as a polyline (at most 5° per step).</summary>
        public List<Vec3[]> Arcs { get; } = new List<Vec3[]>();
        /// <summary>Joints between consecutive segments, and whether the joint is tangent.</summary>
        public List<(Vec3 point, bool tangent)> Joints { get; } = new List<(Vec3, bool)>();
        /// <summary>Extrusion only: the profile at the extrusion ends that differ from the sketch position.</summary>
        public List<Vec3[]> EndOutlines { get; } = new List<Vec3[]>();
        /// <summary>Where the sketch sits relative to the fitted profile (non-zero when moved onto a chosen plane).</summary>
        public Vec3 Shift { get; private set; }

        /// <param name="sketchOn">The plane the user chose for the sketch, or null for the automatic plane.</param>
        public static ProfilePreview Build(SketchProfile prof, Frame? sketchOn = null)
        {
            var r = new ProfilePreview();
            if (prof is ExtrusionProfile ep)
            {
                r.Shift = (sketchOn.HasValue ? ShiftOnto(ep, sketchOn.Value) : null) ?? Vec3.Zero;
                foreach (var end in new[] { Vec3.Zero, ep.Direction * ep.Depth })
                    if ((end - r.Shift).Length > 1e-9)
                        foreach (var seg in prof.Segments) r.EndOutlines.Add(Sample(prof, seg).Select(p => p + end).ToArray());
            }
            int n = prof.Segments.Count;
            for (int i = 0; i < n; i++)
            {
                var seg = prof.Segments[i];
                var pts = Sample(prof, seg).Select(p => p + r.Shift).ToArray();
                (seg.IsArc ? r.Arcs : r.Lines).Add(pts);
                if (prof.Closed || i < n - 1) r.Joints.Add((prof.To3D(seg.X1, seg.Y1) + r.Shift, seg.TangentToNext));
            }
            return r;
        }

        /// <summary>
        /// How far the profile moves along the extrusion direction to lie on <paramref name="plane"/>; null when the
        /// plane is not square to the extrusion (within 0.5°).
        /// </summary>
        public static Vec3? ShiftOnto(ExtrusionProfile p, Frame plane)
        {
            Vec3 dir = p.Plane.ZAxis;
            double dn = dir.Dot(plane.ZAxis);
            if (Math.Abs(dn) < Math.Cos(0.5 * Math.PI / 180)) return null;
            return dir * ((plane.Origin - p.Plane.Origin).Dot(plane.ZAxis) / dn);
        }

        /// <summary>The wizard's Result text: the segments, the chain check (✔ or ⚠ problem) and the feature data.</summary>
        public static string Report(SketchProfile prof, double tol)
        {
            var inv = CultureInfo.InvariantCulture;
            int n = prof.Segments.Count, joints = prof.Closed ? n : Math.Max(0, n - 1);
            int tangent = prof.Segments.Take(joints).Count(s => s.TangentToNext);
            var problems = SketchProfiles.ChainProblems(prof.Segments, prof.Closed);
            string text = prof.Describe(1000, "mm");
            text += $"\n{(prof.Closed ? "Closed" : "Open")} chain of {n} segment(s): {tangent} tangent joint(s), {joints - tangent} corner(s)" +
                    (problems.Count == 0 ? " ✔" : $"; ⚠ {problems[0]}");
            if (prof is ExtrusionProfile ep)
                text += $"\nDepth {(ep.Depth * 1000).ToString("0.###", inv)} mm; direction {Direction(ep.Direction)}";
            if (prof is RevolutionProfile rp)
                text += $"\nAxis {Direction(rp.Axis)}; {(rp.Sweep * 180 / Math.PI).ToString("0.#", inv)}°";
            if (prof.FallbackReason != null) text += "\n⚠ Made by the simpler fallback fitter (" + prof.FallbackReason + "): check the joints before ✔.";
            if (prof.MaxDeviation > 3 * tol) text += "\n⚠ The profile deviates more than 3× the tolerance: the regions may not form one simple feature.";
            return text;
        }

        /// <summary>"∥ X" for a unit axis direction, otherwise the components.</summary>
        public static string Direction(Vec3 d)
        {
            var inv = CultureInfo.InvariantCulture;
            if (Math.Abs(Math.Abs(d.X) - 1) < 1e-9) return "∥ X";
            if (Math.Abs(Math.Abs(d.Y) - 1) < 1e-9) return "∥ Y";
            if (Math.Abs(Math.Abs(d.Z) - 1) < 1e-9) return "∥ Z";
            return $"({d.X.ToString("0.###", inv)}, {d.Y.ToString("0.###", inv)}, {d.Z.ToString("0.###", inv)})";
        }

        /// <summary>
        /// Everything a wizard profile depends on, as a string: ✔ reuses the previewed profile only when this matches.
        /// </summary>
        public static string Key(bool revolve, IReadOnlyList<int> tris, double tol, double snapDeg, double margin, int meshTriangles)
        {
            long h = tris.Count;
            unchecked { foreach (int t in tris) h = h * 1000003 + t; }
            var inv = CultureInfo.InvariantCulture;
            return string.Join("|", revolve ? "R" : "E", tris.Count.ToString(inv), h.ToString(inv),
                tol.ToString("R", inv), snapDeg.ToString("R", inv), margin.ToString("R", inv), meshTriangles.ToString(inv));
        }

        /// <summary>A segment as 3D points: a line's two ends, or an arc sampled at most 5° per step.</summary>
        public static Vec3[] Sample(SketchProfile p, ProfileSegment s)
        {
            if (!s.IsArc) return new[] { p.To3D(s.X0, s.Y0), p.To3D(s.X1, s.Y1) };
            double a0 = Math.Atan2(s.Y0 - s.Cy, s.X0 - s.Cx), a1 = Math.Atan2(s.Y1 - s.Cy, s.X1 - s.Cx);
            double sweep = s.CounterClockwise ? a1 - a0 : a0 - a1;
            while (sweep <= 1e-9) sweep += 2 * Math.PI;
            int n = Math.Max(8, (int)(sweep / (Math.PI / 36)));
            var pts = new Vec3[n + 1];
            for (int i = 0; i <= n; i++)
            {
                double a = a0 + (s.CounterClockwise ? 1 : -1) * sweep * i / n;
                pts[i] = p.To3D(s.Cx + s.Radius * Math.Cos(a), s.Cy + s.Radius * Math.Sin(a));
            }
            return pts;
        }
    }
}
