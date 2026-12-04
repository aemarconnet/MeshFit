using System;
using System.Collections.Generic;
using System.Linq;
using MeshFit.Core.Analysis;
using MeshFit.Core.Geometry;
using Xunit;
using Xunit.Abstractions;

namespace MeshFit.Core.Tests
{
    /// <summary>
    /// Extrusion Wizard reliability: noisy extruded scans of typical profiles must come back as one clean chain of
    /// lines and arcs — end points shared exactly, arc ends exactly on their circle, the expected number of
    /// segments, tangent where the shape is tangent and within tolerance of the scan.
    /// </summary>
    public class ExtrusionChainTests
    {
        private readonly ITestOutputHelper _out;
        public ExtrusionChainTests(ITestOutputHelper o) { _out = o; }

        /// <summary>A 2D profile drawn like a turtle: straight runs and arcs (signed turn, degrees).</summary>
        private sealed class Turtle
        {
            private readonly List<(bool arc, double len, double r, double turn)> _parts = new List<(bool, double, double, double)>();
            public double X0, Y0, Heading;

            public Turtle Line(double l) { _parts.Add((false, l, 0, 0)); return this; }
            public Turtle Corner(double deg) { _parts.Add((false, 0, 0, deg * Math.PI / 180)); return this; }
            public Turtle Arc(double r, double deg) { _parts.Add((true, Math.Abs(deg) * Math.PI / 180 * r, r, deg * Math.PI / 180)); return this; }
            public double Length => _parts.Sum(p => p.len);
            public int Lines => _parts.Count(p => !p.arc && p.len > 0);
            public int Arcs => _parts.Count(p => p.arc);

            public (double x, double y) At(double u)
            {
                double x = X0, y = Y0, h = Heading;
                foreach (var (arc, len, r, turn) in _parts)
                {
                    double t = Math.Min(u, len);
                    if (!arc)
                    {
                        h += turn;
                        x += t * Math.Cos(h); y += t * Math.Sin(h);
                    }
                    else
                    {
                        double s = Math.Sign(turn), a = t / r * s;
                        // Centre to the left (s > 0) or right of the heading.
                        double cx = x - s * r * Math.Sin(h), cy = y + s * r * Math.Cos(h);
                        double h1 = h + a;
                        x = cx + s * r * Math.Sin(h1); y = cy - s * r * Math.Cos(h1);
                        h = h1;
                    }
                    u -= t;
                    if (u <= 0 && len > 0) break;
                }
                return (x, y);
            }
        }

        private ExtrusionProfile Fit(Turtle t, double noise, double tol, double step = 0.5, int seed = 1)
        {
            double len = t.Length;
            int ns = (int)Math.Ceiling(len / step);
            var m = TestMeshes.Grid((u, z) => { var (x, y) = t.At(u); return new Vec3(x, y, z); }, 0, len, 0, 60 * step, ns, 60, noise, seed);
            var prof = SketchProfiles.Extrusion(m, TestMeshes.All(m), tol);
            _out.WriteLine($"{prof.Segments.Count} segments ({string.Join(", ", prof.Segments)}), closed={prof.Closed}, max {prof.MaxDeviation:0.####}, rms {prof.RmsDeviation:0.####}");
            return prof;
        }

        private static void AssertCleanChain(SketchProfile p)
        {
            var problems = SketchProfiles.ChainProblems(p.Segments, p.Closed);
            Assert.True(problems.Count == 0, string.Join("\n", problems));
            Assert.True(p.FallbackReason == null, "the old fallback fitter was used: " + p.FallbackReason);
        }

        private static void AssertTangentJoints(SketchProfile p, int expectedSharp)
        {
            int n = p.Segments.Count, joints = p.Closed ? n : n - 1, sharp = 0;
            for (int i = 0; i < joints; i++)
            {
                double a = SketchProfiles.JointAngle(p.Segments[i], p.Segments[(i + 1) % n]) * 180 / Math.PI;
                if (a > 0.5) sharp++;
                Assert.True(a < 0.5 || a > 20, $"joint {i}: {a:0.##}° is neither tangent nor a real corner");
                // A joint flagged tangent (it gets a SOLIDWORKS tangent relation) must already be tangent.
                if (p.Segments[i].TangentToNext) Assert.True(a < 0.01, $"joint {i} is flagged tangent but turns {a:0.####}°");
                else Assert.True(a > 0.5, $"joint {i} turns only {a:0.####}° but is not flagged tangent");
            }
            Assert.Equal(expectedSharp, sharp);
        }

        [Theory]
        [InlineData(0, 0, 0, 1)]
        [InlineData(30, 120, -45, 2)]
        [InlineData(-71, -300, 800, 3)]
        [InlineData(135, 5, 5, 4)]
        [InlineData(10, 0, 0, 5)]
        [InlineData(200, 40, 40, 6)]
        public void RotatedAndMovedProfiles_StayClean(double headingDeg, double x0, double y0, int seed)
        {
            // The same channel anywhere on the sketch plane, at any angle, with fresh noise.
            var t = new Turtle { X0 = x0, Y0 = y0, Heading = headingDeg * Math.PI / 180 }
                .Line(30).Arc(6, 90).Line(25).Arc(6, -90).Line(40).Corner(-50).Line(20);
            var p = Fit(t, 0.01, 0.05, seed: seed);
            AssertCleanChain(p);
            Assert.Equal(6, p.Segments.Count);
            Assert.Equal(2, p.Segments.Count(s => s.IsArc));
            AssertTangentJoints(p, 1);
            Assert.True(p.RmsDeviation < 0.02, p.RmsDeviation.ToString());
        }

        [Fact]
        public void LargeRegion_FitsInReasonableTime()
        {
            // ~90k vertices: the live preview re-runs this on every change, so it has to stay quick.
            var t = new Turtle().Line(44).Arc(8, 90).Line(24).Arc(8, 90).Line(44).Arc(8, 90).Line(24).Arc(8, 90);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var p = Fit(t, 0.01, 0.05, step: 0.2);
            sw.Stop();
            _out.WriteLine($"{sw.ElapsedMilliseconds} ms");
            AssertCleanChain(p);
            Assert.Equal(8, p.Segments.Count);
            Assert.True(sw.ElapsedMilliseconds < 15000, sw.ElapsedMilliseconds + " ms");
        }

        [Fact]
        public void RoundedRectangle_ClosedTube()
        {
            var t = new Turtle { X0 = 0, Y0 = 0 }.Line(44).Arc(8, 90).Line(24).Arc(8, 90).Line(44).Arc(8, 90).Line(24).Arc(8, 90);
            var p = Fit(t, 0.003, 0.05);
            Assert.True(p.Closed);
            Assert.Equal(8, p.Segments.Count);
            Assert.Equal(4, p.Segments.Count(s => s.IsArc));
            Assert.All(p.Segments.Where(s => s.IsArc), s => Assert.InRange(s.Radius, 7.8, 8.2));
            AssertCleanChain(p);
            AssertTangentJoints(p, 0);
            Assert.True(p.MaxDeviation < 0.075, p.MaxDeviation.ToString());
        }

        [Fact]
        public void HatChannel_Open()
        {
            var t = new Turtle().Line(30).Arc(6, 90).Line(25).Arc(6, -90).Line(40).Arc(6, -90).Line(25).Arc(6, 90).Line(30);
            var p = Fit(t, 0.003, 0.05);
            Assert.False(p.Closed);
            Assert.Equal(9, p.Segments.Count);
            Assert.Equal(4, p.Segments.Count(s => s.IsArc));
            AssertCleanChain(p);
            AssertTangentJoints(p, 0);
            Assert.True(p.MaxDeviation < 0.075, p.MaxDeviation.ToString());
        }

        [Fact]
        public void SharpL_TwoLines()
        {
            var t = new Turtle().Line(40).Corner(90).Line(30);
            var p = Fit(t, 0.003, 0.05, step: 0.4);
            Assert.Equal(2, p.Segments.Count);
            Assert.All(p.Segments, s => Assert.False(s.IsArc));
            AssertCleanChain(p);
            AssertTangentJoints(p, 1);
            // The corner is sharp and in the right place.
            Assert.True(Math.Abs(p.Segments[0].X1 - p.Segments[1].X0) < 1e-12);
        }

        [Fact]
        public void Slot_Closed()
        {
            var t = new Turtle().Line(50).Arc(10, 180).Line(50).Arc(10, 180);
            var p = Fit(t, 0.003, 0.05);
            Assert.True(p.Closed);
            Assert.Equal(4, p.Segments.Count);
            Assert.Equal(2, p.Segments.Count(s => s.IsArc));
            AssertCleanChain(p);
            AssertTangentJoints(p, 0);
        }

        [Fact]
        public void PanelGentleArc_LineArcLine()
        {
            var t = new Turtle().Line(40).Arc(150, 25).Line(40);
            var p = Fit(t, 0.003, 0.05);
            Assert.Equal(3, p.Segments.Count);
            Assert.True(p.Segments[1].IsArc);
            Assert.InRange(p.Segments[1].Radius, 147, 153);
            AssertCleanChain(p);
            AssertTangentJoints(p, 0);
        }

        [Fact]
        public void SCurve_TwoTangentArcs()
        {
            var t = new Turtle().Arc(30, 40).Arc(30, -40);
            var p = Fit(t, 0.003, 0.05);
            Assert.Equal(2, p.Segments.Count);
            Assert.All(p.Segments, s => Assert.True(s.IsArc));
            AssertCleanChain(p);
            AssertTangentJoints(p, 0);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public void NoisierScans_StillCleanChains(int seed)
        {
            // Scanner noise at 1/3 of the tolerance, different random draws.
            var t = new Turtle().Line(30).Arc(6, 90).Line(25).Arc(6, -90).Line(40);
            var p = Fit(t, 0.017, 0.05, seed: seed);
            AssertCleanChain(p);
            Assert.InRange(p.Segments.Count, 5, 5);
            AssertTangentJoints(p, 0);

            var r = new Turtle().Line(44).Arc(8, 90).Line(24).Arc(8, 90).Line(44).Arc(8, 90).Line(24).Arc(8, 90);
            var q = Fit(r, 0.017, 0.05, seed: seed);
            AssertCleanChain(q);
            Assert.Equal(8, q.Segments.Count);
            AssertTangentJoints(q, 0);
        }

        [Fact]
        public void RoundTube_TwoHalfArcsOfOneCircle()
        {
            var t = new Turtle().Arc(15, 360);
            var p = Fit(t, 0.003, 0.05);
            Assert.True(p.Closed);
            Assert.InRange(p.Segments.Count, 2, 2);
            Assert.All(p.Segments, s => { Assert.True(s.IsArc); Assert.InRange(s.Radius, 14.9, 15.1); });
            AssertCleanChain(p);
            AssertTangentJoints(p, 0);
        }

        [Fact]
        public void DShape_SharpCornersBetweenLineAndArc()
        {
            var t = new Turtle().Line(40).Corner(90).Arc(20, 180).Corner(90);
            var p = Fit(t, 0.003, 0.05, step: 0.4);
            Assert.True(p.Closed);
            Assert.Equal(2, p.Segments.Count);
            Assert.Equal(1, p.Segments.Count(s => s.IsArc));
            AssertCleanChain(p);
            AssertTangentJoints(p, 2);
            Assert.All(p.Segments, s => Assert.False(s.TangentToNext));
        }

        [Fact]
        public void TangentFlags_MatchTheGeometry()
        {
            var t = new Turtle().Line(30).Arc(6, 90).Line(25).Corner(60).Line(20);
            var p = Fit(t, 0.003, 0.05);
            Assert.Equal(4, p.Segments.Count);
            AssertCleanChain(p);
            Assert.True(p.Segments[0].TangentToNext);
            Assert.True(p.Segments[1].TangentToNext);
            Assert.False(p.Segments[2].TangentToNext);
        }

        [Fact]
        public void Revolution_ProfileIsACleanChain()
        {
            // Cylinder R50, tangent R10 round, flat annulus: the revolve sketch must be a clean chain too.
            var axis = new Vec3(0, 0, 1);
            var f = Frame.FromAxis(new Vec3(0, 0, 0), axis);
            const double Rc = 10;
            double l1 = 20, l2 = Math.PI / 2 * Rc, l3 = 20;
            (double rho, double h) Prof(double u)
            {
                if (u < l1) return (50, u);
                if (u < l1 + l2) { double a = (u - l1) / Rc; return (60 - Rc * Math.Cos(a), 20 + Rc * Math.Sin(a)); }
                return (60 + (u - l1 - l2), 30);
            }
            Vec3 S(double ang, double u) { var (r, h) = Prof(u); return f.ToWorld(r * Math.Cos(ang), r * Math.Sin(ang), h); }
            var m = TestMeshes.Grid(S, 0, 2.1, 0, l1 + l2 + l3, 120, 120, noise: 0.01);
            var prof = SketchProfiles.Revolution(m, TestMeshes.All(m), tolerance: 0.05);
            Assert.Equal(3, prof.Segments.Count);
            AssertCleanChain(prof);
            Assert.True(prof.Segments[0].TangentToNext && prof.Segments[1].TangentToNext);
        }

        [Fact]
        public void MetreUnits_LikeTheAddin()
        {
            // The add-in works in metres with a 0.2 mm tolerance.
            var t = new Turtle().Line(0.044).Arc(0.008, 90).Line(0.024).Arc(0.008, 90).Line(0.044).Arc(0.008, 90).Line(0.024).Arc(0.008, 90);
            var p = Fit(t, 0.00004, 0.0002, step: 0.0006);
            Assert.True(p.Closed);
            Assert.Equal(8, p.Segments.Count);
            AssertCleanChain(p);
            AssertTangentJoints(p, 0);
        }
    }
}
