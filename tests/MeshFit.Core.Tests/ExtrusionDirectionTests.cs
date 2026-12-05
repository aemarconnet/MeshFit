using System;
using System.Linq;
using MeshFit.Core.Analysis;
using MeshFit.Core.Geometry;
using MeshFit.Core.Mesh;
using Xunit;

namespace MeshFit.Core.Tests
{
    /// <summary>Extrusion Wizard direction choices: the ranked candidates ("Try another direction") and a forced direction.</summary>
    public class ExtrusionDirectionTests
    {
        // A noisy arc (R 40) swept 60 along Z: the extrusion direction is Z.
        private static TriMesh ArcAlongZ() =>
            TestMeshes.Grid((a, z) => new Vec3(40 * Math.Cos(a), 40 * Math.Sin(a), z), 0, 1.6, 0, 60, 60, 40, 0.02, 3);

        [Fact]
        public void Candidates_PutTheTrueDirectionFirst_AndHaveNoDuplicates()
        {
            var m = ArcAlongZ();
            var c = SketchProfiles.ExtrusionDirections(m, TestMeshes.All(m));
            Assert.True(c.Count >= 3);
            Assert.True(Math.Abs(c[0].Direction.Dot(Vec3.UnitZ)) > 0.999, $"first candidate {c[0].Direction}");
            Assert.True(c[0].Residual < 0.05);
            for (int i = 1; i < c.Count; i++)
            {
                Assert.True(c[i].Residual >= c[i - 1].Residual);
                for (int j = 0; j < i; j++) Assert.True(Math.Abs(c[i].Direction.Dot(c[j].Direction)) < Math.Cos(2 * Math.PI / 180));
            }
        }

        [Fact]
        public void ForcedDirection_IsUsedAsGiven()
        {
            var m = ArcAlongZ();
            var tilted = new Vec3(0.2, 0, 1).Normalized();
            var prof = SketchProfiles.Extrusion(m, TestMeshes.All(m), 0.05, 0.05, 1, tilted);
            Assert.True(prof.Direction.Dot(tilted) > 0.99999);
            // The wrong direction shows in the residual; the automatic one is clean.
            var auto = SketchProfiles.Extrusion(m, TestMeshes.All(m), 0.05);
            Assert.True(prof.DirectionResidual > auto.DirectionResidual + 0.05);
        }
    }
}
