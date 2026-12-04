using System;
using System.Collections.Generic;
using System.Linq;
using MeshFit.Core.Analysis;
using MeshFit.Core.Geometry;
using Xunit;

namespace MeshFit.Core.Tests
{
    /// <summary>The Extrusion / Revolution wizard preview and report (moved out of the add-in so they are tested).</summary>
    public class ProfilePreviewTests
    {
        // A 30 × 10 mm slot (two lines, two R5 half circles), sketched at z = 10 mm, extruded 20 mm along +Z.
        private static ExtrusionProfile Slot()
        {
            const double L = 0.03, R = 0.005;
            return new ExtrusionProfile
            {
                Plane = new Frame(new Vec3(0, 0, 0.01), new Vec3(0, 0, 1), new Vec3(1, 0, 0)),
                Direction = new Vec3(0, 0, 1),
                Depth = 0.02,
                Closed = true,
                Segments = new List<ProfileSegment>
                {
                    new ProfileSegment { X0 = 0, Y0 = 0, X1 = L, Y1 = 0, TangentToNext = true },
                    new ProfileSegment { IsArc = true, X0 = L, Y0 = 0, X1 = L, Y1 = 2 * R, Cx = L, Cy = R, Radius = R, CounterClockwise = true, TangentToNext = true },
                    new ProfileSegment { X0 = L, Y0 = 2 * R, X1 = 0, Y1 = 2 * R, TangentToNext = true },
                    new ProfileSegment { IsArc = true, X0 = 0, Y0 = 2 * R, X1 = 0, Y1 = 0, Cx = 0, Cy = R, Radius = R, CounterClockwise = true, TangentToNext = true },
                }
            };
        }

        [Fact]
        public void Build_OnTheAutomaticPlane_SplitsLinesArcsAndJoints()
        {
            var prof = Slot();
            var p = ProfilePreview.Build(prof);
            Assert.Equal(2, p.Lines.Count);
            Assert.Equal(2, p.Arcs.Count);
            Assert.Equal(4, p.Joints.Count);
            Assert.All(p.Joints, j => Assert.True(j.tangent));
            Assert.Equal(0, p.Shift.Length, 12);
            // Only the far end differs from the sketch position.
            Assert.Equal(prof.Segments.Count, p.EndOutlines.Count);
            Assert.All(p.EndOutlines.SelectMany(o => o), q => Assert.Equal(0.03, q.Z, 9));
            // Arc samples lie on their circles, at most 5° apart, ending exactly at the segment ends.
            var c = prof.To3D(0.03, 0.005);
            Assert.All(p.Arcs[0], q => Assert.Equal(0.005, (q - c).Length, 9));
            Assert.True(p.Arcs[0].Length >= 37);
            Assert.Equal(0, (p.Arcs[0][0] - prof.To3D(0.03, 0)).Length, 12);
            Assert.Equal(0, (p.Arcs[0][p.Arcs[0].Length - 1] - prof.To3D(0.03, 0.01)).Length, 12);
        }

        [Fact]
        public void ShiftOnto_SquarePlaneMovesTheSketch_TiltedPlaneIsRefused()
        {
            var prof = Slot();
            var plane = new Frame(new Vec3(5, -3, 0.02), new Vec3(0, 0, -1), new Vec3(0, 1, 0));   // mid-height, facing down
            var shift = ProfilePreview.ShiftOnto(prof, plane);
            Assert.True(shift.HasValue);
            Assert.Equal(0.01, shift.Value.Z, 12);
            Assert.Equal(0, shift.Value.X, 12);

            var p = ProfilePreview.Build(prof, plane);
            Assert.All(p.Joints, j => Assert.Equal(0.02, j.point.Z, 12));
            Assert.Equal(2 * prof.Segments.Count, p.EndOutlines.Count);   // both ends differ from the sketch

            double a = 10 * Math.PI / 180;
            var tilted = new Frame(new Vec3(0, 0, 0.03), new Vec3(Math.Sin(a), 0, Math.Cos(a)), new Vec3(1, 0, 0));
            Assert.Null(ProfilePreview.ShiftOnto(prof, tilted));
            Assert.Equal(0, ProfilePreview.Build(prof, tilted).Shift.Length, 12);
        }

        [Fact]
        public void Report_ShowsTheChainCheckAndTheFeatureData()
        {
            var prof = Slot();
            prof.MaxDeviation = 0.00004;
            string text = ProfilePreview.Report(prof, 0.0002);
            Assert.Contains("2 line(s), 2 arc(s) R 5, 5 mm", text);
            Assert.Contains("Closed chain of 4 segment(s): 4 tangent joint(s), 0 corner(s) ✔", text);
            Assert.Contains("Depth 20 mm; direction ∥ Z", text);
            Assert.DoesNotContain("⚠", text);

            prof.Segments[2].X0 += 0.001;   // a 1 mm gap
            prof.MaxDeviation = 0.001;
            text = ProfilePreview.Report(prof, 0.0002);
            Assert.Contains("⚠", text);
            Assert.Contains("3× the tolerance", text);
        }

        [Fact]
        public void Report_OpenChainCountsCornersOnInteriorJointsOnly()
        {
            var prof = Slot();
            prof.Closed = false;
            prof.Segments.RemoveAt(3);
            prof.Segments[1].TangentToNext = false;
            prof.Segments[2].TangentToNext = true;   // the last flag of an open chain means nothing
            string text = ProfilePreview.Report(prof, 0.0002);
            Assert.Contains("Open chain of 3 segment(s): 1 tangent joint(s), 1 corner(s)", text);
        }

        [Fact]
        public void Key_ChangesWithEveryInput()
        {
            var tris = new List<int> { 1, 2, 3 };
            string k = ProfilePreview.Key(false, tris, 0.0002, 1, 0.001, 100);
            Assert.Equal(k, ProfilePreview.Key(false, new List<int> { 1, 2, 3 }, 0.0002, 1, 0.001, 100));
            Assert.NotEqual(k, ProfilePreview.Key(true, tris, 0.0002, 1, 0.001, 100));
            Assert.NotEqual(k, ProfilePreview.Key(false, new List<int> { 1, 2, 4 }, 0.0002, 1, 0.001, 100));
            Assert.NotEqual(k, ProfilePreview.Key(false, new List<int> { 2, 1, 3 }, 0.0002, 1, 0.001, 100));
            Assert.NotEqual(k, ProfilePreview.Key(false, tris, 0.0003, 1, 0.001, 100));
            Assert.NotEqual(k, ProfilePreview.Key(false, tris, 0.0002, 2, 0.001, 100));
            Assert.NotEqual(k, ProfilePreview.Key(false, tris, 0.0002, 1, 0.002, 100));
            Assert.NotEqual(k, ProfilePreview.Key(false, tris, 0.0002, 1, 0.001, 101));
        }

        [Fact]
        public void Direction_NamesAxesAndFormatsOthers()
        {
            Assert.Equal("∥ X", ProfilePreview.Direction(new Vec3(-1, 0, 0)));
            Assert.Equal("∥ Z", ProfilePreview.Direction(new Vec3(0, 0, 1)));
            Assert.Equal("(0.707, 0, 0.707)", ProfilePreview.Direction(new Vec3(Math.Sqrt(0.5), 0, Math.Sqrt(0.5))));
        }
    }
}
