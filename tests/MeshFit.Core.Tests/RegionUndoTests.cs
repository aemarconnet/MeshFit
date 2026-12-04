using System.Diagnostics;
using System.Linq;
using MeshFit.Core.Geometry;
using MeshFit.Core.Selection;
using Xunit;

namespace MeshFit.Core.Tests
{
    public class RegionUndoTests
    {
        [Fact]
        public void Undo_TriangleChangedTwiceInOneStep_ReturnsToTheStart()
        {
            var mesh = TestMeshes.Grid((s, t) => new Vec3(s, t, 0), 0, 1, 0, 1, 10, 10);
            var set = new RegionSet(mesh);
            var a = set.AddRegion();
            var b = set.AddRegion();
            set.BeginStroke("a"); set.Assign(0, a.Id); set.Assign(1, a.Id); set.EndStroke();

            set.BeginStroke("a→b→None");
            set.Assign(0, b.Id);
            set.Assign(0, RegionSet.None);
            set.Assign(1, b.Id);
            set.Assign(2, b.Id);
            set.Assign(2, b.Id);   // no-op
            set.EndStroke();
            Assert.Equal(RegionSet.None, set.OwnerOf(0));
            Assert.Equal(0, a.TriangleCount);
            Assert.Equal(2, b.TriangleCount);

            set.Undo();
            Assert.Equal(a.Id, set.OwnerOf(0));
            Assert.Equal(a.Id, set.OwnerOf(1));
            Assert.Equal(RegionSet.None, set.OwnerOf(2));
            Assert.Equal(2, a.TriangleCount);
            Assert.Equal(0, b.TriangleCount);

            set.Redo();
            Assert.Equal(RegionSet.None, set.OwnerOf(0));
            Assert.Equal(b.Id, set.OwnerOf(1));
            Assert.Equal(b.Id, set.OwnerOf(2));
        }

        [Fact]
        public void BulkStep_OnAMillionTriangles_IsQuickAndUndoes()
        {
            var mesh = TestMeshes.Grid((s, t) => new Vec3(s, t, 0), 0, 1, 0, 1, 710, 710);   // ~1M triangles
            var set = new RegionSet(mesh);
            var regions = Enumerable.Range(0, 50).Select(_ => set.AddRegion()).ToArray();
            var sw = Stopwatch.StartNew();
            set.BeginStroke("bulk");
            for (int t = 0; t < mesh.TriangleCount; t++) set.Assign(t, regions[t % regions.Length].Id);
            set.EndStroke();
            set.Undo();
            sw.Stop();
            Assert.All(Enumerable.Range(0, mesh.TriangleCount), t => Assert.Equal(RegionSet.None, set.OwnerOf(t)));
            Assert.True(sw.ElapsedMilliseconds < 2000, $"bulk assign + undo took {sw.ElapsedMilliseconds} ms");
        }
    }
}
