using System;
using System.IO;
using RustToDust.Core;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    [Collection("SionShockSolver")]
    public sealed class Cut33g3CrossingsTests
    {
        private readonly ITestOutputHelper _output;

        public Cut33g3CrossingsTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void Ramp_AxisHeightIsLinearBetweenEnds()
        {
            const float sizeM = 1536f;
            const int res = 385; // 4m grid
            var heights = new float[res * res];
            float step = sizeM / (res - 1);

            // Step cliff + concave dip between x=-16 and x=+16 so any non-linear DEM-following brush fails at midpoint
            for (int iz = 0; iz < res; iz++)
            {
                for (int ix = 0; ix < res; ix++)
                {
                    float wx = -sizeM * 0.5f + ix * step;
                    float h = wx < -8f ? 0f : (wx > 8f ? 8f : (wx < 0f ? 0f : 8f));
                    // Add a deep pit in the middle (-4 < wx < 4) so linear interpolation bridges it cleanly
                    if (wx >= -4f && wx <= 4f)
                    {
                        h = -4f;
                    }
                    heights[iz * res + ix] = h;
                }
            }

            var terrain = TerrainField.LoadHeightmap(sizeM, res, heights, minY: -50f, maxY: 50f);
            terrain.InitializeStaticBrushes(new[]
            {
                new TerrainBrush(
                    Id: 0,
                    Kind: TerrainBrushKind.Ramp,
                    X: 0f,
                    Z: 0f,
                    RotationRad: 0f,
                    RadiusX: 16f,
                    RadiusZ: 4f,
                    HeightDelta: 0f,
                    Roughness: 0.90f,
                    Metallic: 1.0f,
                    AlbedoR: 0.5f,
                    AlbedoG: 0.47f,
                    AlbedoB: 0.42f,
                    Dynamic: false)
            });

            float hA = terrain.SampleBaseHeight(-16f, 0f);
            float hB = terrain.SampleBaseHeight(+16f, 0f);
            float expectedGrade = (hB - hA) / 32f; // 8 / 32 = 0.25

            for (int i = 0; i <= 16; i++)
            {
                float t = i / 16f;
                float px = -16f + t * 32f;
                float expectedY = hA + (hB - hA) * t;
                float actualY = terrain.SampleHeight(px, 0f);
                Assert.True(MathF.Abs(actualY - expectedY) <= 0.05f,
                    $"Ramp axis height at x={px:F1} diverged from linear: expected={expectedY:F3}, actual={actualY:F3}");
            }

            // Axis grade equals (hB - hA) / length within 2%
            float measuredGrade = (terrain.SampleHeight(+16f, 0f) - terrain.SampleHeight(-16f, 0f)) / 32f;
            Assert.InRange(measuredGrade, expectedGrade * 0.98f, expectedGrade * 1.02f);

            // Midpoint physics tile height matches SampleHeight
            terrain.MapWorldToTile(0f, 0f, out int tx, out int tz);
            int side = terrain.PhysicsTileResolution;
            var tileH = new float[side * side];
            terrain.ExtractTilePhysicsHeights(tx, tz, tileH, out _, out _);
            float cell = terrain.HeightmapCellSize;
            float gx = (0f + terrain.MapHalfExtent) / cell - tx * (side - 1);
            float gz = (0f + terrain.MapHalfExtent) / cell - tz * (side - 1);
            int idx = (int)MathF.Round(gz) * side + (int)MathF.Round(gx);
            Assert.True(MathF.Abs(tileH[idx] - terrain.SampleHeight(0f, 0f)) <= 0.05f,
                $"Ramp physics tile height {tileH[idx]:F3} diverged from SampleHeight {terrain.SampleHeight(0f, 0f):F3}");
        }

        [Fact]
        public void SionMapLoader_AbsentCrossings_DefaultsEmpty_AndFromDocumentIncludesFingerprint()
        {
            var sionBase = SionMapLoader.Load().WithCrossings(SionCrossingCatalog.Empty);
            Assert.Empty(sionBase.Crossings.Ramps);
            Assert.Equal(string.Empty, sionBase.Crossings.AssetHash);

            var doc = new SionCrossingDocument(
                Version: 1,
                GeneratorHash: "test",
                Ramps: new[] { new SionCrossingRamp(0f, 0f, 0f, 8f, 4f, "b", "test") },
                RoadBuildingOverlaps: Array.Empty<SionRoadBuildingOverlapRecord>(),
                Rejected: Array.Empty<SionRejectedCrossing>());
            var cat = SionCrossingCatalog.FromDocument(doc);
            var sionWith = sionBase.WithCrossings(cat);

            Assert.Single(sionWith.Crossings.Brushes);
            Assert.Equal(TerrainBrushKind.Ramp, sionWith.Crossings.Brushes[0].Kind);
            Assert.NotEqual(sionBase.AssetFingerprint, sionWith.AssetFingerprint);
            Assert.Contains($":crossings:{cat.AssetHash}", sionWith.AssetFingerprint, StringComparison.Ordinal);
        }
    }
}
