using System;
using System.Collections.Generic;
using System.Numerics;
using RustToDust.Core;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class Cut38fSionWaterMeshTests
    {
        [Fact]
        public void SionWaterMesh_CoversRhoneAndLaSionne_UnderBridges_WithDownstreamFlow_AndZeroCostOnDesert()
        {
            // 1. Null / empty mask (Desert) emits 0 chunks and 0 triangles
            Assert.Empty(SionWaterMeshBuilder.Build(null));

            var sion = SionMapLoader.Load();
            Assert.NotNull(sion.WaterAlphaMask);

            var emptyMaskSion = sion.WithWaterAlphaMask(Array.Empty<byte>(), 0);
            Assert.Empty(SionWaterMeshBuilder.Build(emptyMaskSion));

            // 2. Sion emits 1..64 sparse chunks covering Rhone and La Sionne
            IReadOnlyList<SionWaterChunkData> chunks = SionWaterMeshBuilder.Build(sion);
            Assert.InRange(chunks.Count, 1, 64);

            int totalTris = 0;
            bool coveredRhone = false;
            bool coveredLaSionne = false;
            int bridgeCheckedVerts = 0;
            int badBridgeVerts = 0;
            int rhoneFlowSamples = 0;
            int rhoneFlowBad = 0;
            int sionneFlowSamples = 0;
            int sionneFlowBad = 0;
            int channelCenterSamples = 0;
            int channelCenterBad = 0;
            Vector2 rhoneFlowSum = Vector2.Zero;
            string? firstBadRhone = null;

            foreach (var chunk in chunks)
            {
                Assert.True(chunk.Positions.Length > 0);
                Assert.Equal(chunk.Positions.Length, chunk.Normals.Length);
                Assert.Equal(chunk.Positions.Length, chunk.FlowUv.Length);
                Assert.Equal(chunk.Positions.Length, chunk.FlowColor.Length);
                Assert.True(chunk.Indices.Length >= 3 && chunk.Indices.Length % 3 == 0);
                totalTris += chunk.Indices.Length / 3;

                for (int i = 0; i < chunk.Positions.Length; i++)
                {
                    Vector3 p = chunk.Positions[i];
                    Vector3 n = chunk.Normals[i];
                    Vector2 flow = chunk.FlowUv[i];
                    Vector4 col = chunk.FlowColor[i];

                    Assert.True(float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z));
                    Assert.True(float.IsFinite(n.X) && float.IsFinite(n.Y) && float.IsFinite(n.Z));
                    Assert.True(n.Y > 0.1f, $"Expected upward water normal at ({p.X:F1},{p.Z:F1}), got {n}");

                    float flowLen = flow.Length();
                    Assert.True(float.IsFinite(flowLen) && MathF.Abs(flowLen - 1f) < 1e-3f,
                        $"Expected unit flow vector at ({p.X:F1},{p.Z:F1}), got {flow} (len={flowLen})");
                    Assert.True(col.X > 0f && col.X <= 1.01f, $"Unexpected flowSpeed {col.X}");

                    if (MathF.Abs(p.X - 0f) < 35f && MathF.Abs(p.Z - 1020f) < 35f)
                    {
                        coveredRhone = true;
                    }
                    if (MathF.Abs(p.X - 94f) < 15f && MathF.Abs(p.Z - 39f) < 15f)
                    {
                        coveredLaSionne = true;
                    }

                    bool hasGround = sion.Ground.PopulatedTileCount > 0;
                    float bedY = hasGround && sion.Ground.TrySampleGroundLowest(p.X, p.Z, out float lowY, out _, 0.25f)
                        ? lowY
                        : sion.SampleBaseDemBilinear(p.X, p.Z);
                    float streetY = hasGround
                        ? sion.Ground.SampleGroundMaxY(p.X, p.Z, 0.25f)
                        : sion.Streets.SampleStreetMaxY(p.X, p.Z);
                    bool underBridge = float.IsFinite(streetY) && streetY > bedY + 0.25f;
                    if (underBridge)
                    {
                        bridgeCheckedVerts++;
                        if (streetY - p.Y < 0.35f - 1e-4f)
                        {
                            badBridgeVerts++;
                        }
                    }

                    // Interior core water vertices (bankMask == 0) not under a bridge must sit >= 0.15m above bed
                    if (col.Y < 0.05f && !underBridge)
                    {
                        channelCenterSamples++;
                        if (p.Y - bedY < 0.15f)
                        {
                            channelCenterBad++;
                        }
                    }

                    // Verify downstream flow direction along Rhone (main valley channel near (0, 1020)) -> SW (flowX < 0, flowZ > 0)
                    if (col.Y < 0.05f && MathF.Abs(p.X - 0f) < 40f && MathF.Abs(p.Z - 1020f) < 40f)
                    {
                        rhoneFlowSamples++;
                        rhoneFlowSum += flow;
                        if (flow.X >= 0f || flow.Y <= 0f)
                        {
                            rhoneFlowBad++;
                            firstBadRhone ??= $"pos=({p.X:F1},{p.Z:F1}) flow=({flow.X:F3},{flow.Y:F3}) bedY={bedY:F2} surfY={p.Y:F2}";
                        }
                    }

                    // Verify downstream flow direction along La Sionne canal near (94, 39) -> S (flowZ > 0)
                    if (col.Y < 0.05f && MathF.Abs(p.X - 94f) < 16f && MathF.Abs(p.Z - 39f) < 20f)
                    {
                        sionneFlowSamples++;
                        if (flow.Y <= 0f)
                        {
                            sionneFlowBad++;
                        }
                    }
                }
            }

            Assert.True(totalTris > 10_000, $"Expected dense sparse water mesh on Sion, got {totalTris} tris");
            Assert.True(coveredRhone, "Expected Sion water mesh to cover Rhone near (0, 1020)");
            Assert.True(coveredLaSionne, "Expected Sion water mesh to cover La Sionne near (94, 39)");
            Assert.True(bridgeCheckedVerts > 0, "Expected street bridge overlaps over Sion waterways");
            Assert.Equal(0, badBridgeVerts);
            Assert.True(channelCenterSamples > 1000, "Expected interior channel-center samples");
            Assert.Equal(0, channelCenterBad);
            Assert.True(rhoneFlowSamples > 20, "Expected Rhone flow samples");
            Assert.True(rhoneFlowBad == 0,
                $"Rhone flow bad={rhoneFlowBad}/{rhoneFlowSamples}, avg=({rhoneFlowSum.X / Math.Max(1, rhoneFlowSamples):F3},{rhoneFlowSum.Y / Math.Max(1, rhoneFlowSamples):F3}), firstBad={firstBadRhone}");
            Assert.True(sionneFlowSamples > 5, "Expected La Sionne flow samples");
            Assert.Equal(0, sionneFlowBad);

            // Pin La Sionne canal water surface flatness (wall-lip spikes > 20m must not pull water up retaining walls;
            // natural downstream bed slope across this 30m reach is ~1.36m on ground_sion.rsgd)
            float minSionneY = float.PositiveInfinity, maxSionneY = float.NegativeInfinity;
            foreach (var chunk in chunks)
            {
                for (int i = 0; i < chunk.Positions.Length; i++)
                {
                    var p = chunk.Positions[i];
                    if (p.X >= 84f && p.X <= 114f && p.Z >= 30f && p.Z <= 52f)
                    {
                        if (p.Y < minSionneY) minSionneY = p.Y;
                        if (p.Y > maxSionneY) maxSionneY = p.Y;
                    }
                }
            }
            Assert.True(maxSionneY - minSionneY < 1.50f,
                $"Expected flat La Sionne canal surface, got Y span [{minSionneY:F2}, {maxSionneY:F2}]");
        }
    }
}
