using System;
using System.Linq;
using MeshFit.Core.Fitting;
using MeshFit.Core.Geometry;
using Xunit;

namespace MeshFit.Core.Tests
{
    public class ReferenceGeometryTests
    {
        private static Vec3[] Points(MeshFit.Core.Mesh.TriMesh m) =>
            TestMeshes.All(m).Select(t => m.Centroids[t]).ToArray();

        private static FitResult Fit(MeshFit.Core.Mesh.TriMesh m, FitRequest req) =>
            SurfaceFitter.Fit(m, TestMeshes.All(m), new FitOptions { Request = req, Tolerance = 0.05 });

        [Fact]
        public void Cylinder_GivesCentralAxisCoveringTheRegion()
        {
            var axis = new Vec3(1, 2, 0.5).Normalized();
            var f = Frame.FromAxis(new Vec3(100, 0, -40), axis);
            var m = TestMeshes.Grid((s, t) => f.ToWorld(60 * Math.Cos(s), 60 * Math.Sin(s), t), 0.2, 2.0, -100, 150, 40, 30, noise: 0.02);
            var r = Fit(m, FitRequest.Cylinder);
            var item = ReferenceGeometry.From(r.Surface, Points(m), 0.1);
            Assert.Equal(ReferenceKind.Axis, item.Kind);
            Assert.True(Math.Abs(Math.Abs(item.Direction.Dot(axis)) - 1) < 1e-5);
            Assert.True(item.Direction.Y > 0); // largest component made positive
            // The segment lies on the true axis and spans the 250 long region plus 10 % at each end.
            foreach (var p in new[] { item.Start, item.End, item.Origin })
            {
                var d = p - f.Origin;
                Assert.True((d - axis * d.Dot(axis)).Length < 0.1);
            }
            Assert.InRange(item.Length, 290, 310);
        }

        [Fact]
        public void Cone_GivesItsAxis()
        {
            var axis = new Vec3(0, 0.3, 1).Normalized();
            var f = Frame.FromAxis(new Vec3(5, 5, 5), axis);
            double alpha = 15 * Math.PI / 180, r0 = 80;
            var m = TestMeshes.Grid((s, t) => f.ToWorld((r0 + t * Math.Tan(alpha)) * Math.Cos(s), (r0 + t * Math.Tan(alpha)) * Math.Sin(s), t),
                -0.8, 0.8, 0, 120, 40, 30, noise: 0.01);
            var r = Fit(m, FitRequest.Cone);
            var item = ReferenceGeometry.From(r.Surface, Points(m), 0);
            Assert.Equal(ReferenceKind.Axis, item.Kind);
            Assert.Equal(SurfaceKind.Cone, item.Source);
            Assert.True(Math.Abs(Math.Abs(item.Direction.Dot(axis)) - 1) < 1e-4);
            var d = item.Origin - f.Origin;
            Assert.True((d - axis * d.Dot(axis)).Length < 0.2);
            Assert.InRange(item.Length, 110, 130);
        }

        [Fact]
        public void Plane_GivesPlaneUnderTheRegionCentre()
        {
            var n = new Vec3(0.2, -0.3, 0.9).Normalized();
            var f = Frame.FromAxis(new Vec3(5, 6, 7), n);
            var m = TestMeshes.Grid((s, t) => f.ToWorld(s, t, 0), 0, 100, 0, 40, 30, 20, noise: 0.01);
            var r = Fit(m, FitRequest.Plane);
            var item = ReferenceGeometry.From(r.Surface, Points(m));
            Assert.Equal(ReferenceKind.Plane, item.Kind);
            Assert.True(Math.Abs(Math.Abs(item.Direction.Dot(n)) - 1) < 1e-5);
            Assert.True(item.Origin.DistanceTo(f.ToWorld(50, 20, 0)) < 1.0);
        }

        [Fact]
        public void Sphere_GivesCentrePoint_AndFreeformGivesNothing()
        {
            var c = new Vec3(10, -20, 30);
            var item = ReferenceGeometry.From(new SphereSurface(c, 25), new[] { c + new Vec3(25, 0, 0) });
            Assert.Equal(ReferenceKind.Point, item.Kind);
            Assert.Equal(0, item.Origin.DistanceTo(c), 9);
            Assert.Null(ReferenceGeometry.From(null, new Vec3[0]));
        }

        [Fact]
        public void ShortBand_StillGetsAUsableAxis()
        {
            var cy = new CylinderSurface(new Vec3(0, 0, 0), new Vec3(0, 0, -1), 20);
            var pts = Enumerable.Range(0, 36).Select(i => new Vec3(20 * Math.Cos(i * 0.17), 20 * Math.Sin(i * 0.17), 3)).ToArray();
            var item = ReferenceGeometry.From(cy, pts, 0);
            Assert.True(item.Length >= 20 - 1e-9);
            Assert.True(item.Direction.Z > 0);
            Assert.Equal(3, item.Origin.Z, 6);
        }
    }
}
