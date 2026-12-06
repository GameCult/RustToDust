using System;
using System.Collections.Generic;
using System.Numerics;
using RustToDust.Client;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class TerrainQuadtreeTests
    {
        public static IEnumerable<object[]> MapConfigurations()
        {
            // Sion: 49.152 km root, +-1536 m playable, 192 m tile
            yield return new object[] { "Sion", 49_152f, 1536f, 192f, 8 };
            // Desert: 24.576 km root, +-768 m playable, 192 m tile
            yield return new object[] { "Desert", 24_576f, 768f, 192f, 7 };
        }

        [Theory]
        [MemberData(nameof(MapConfigurations))]
        public void Quadtree_ZeroTJunctionsOrMixedNeighborSteps_InsideAndOutsideBorderSweep(
            string mapName,
            float rootSize,
            float arenaHalf,
            float tileSize,
            int maxDepth)
        {
            var qt = new TerrainQuadtree();
            var camPositions = new List<(float X, float Z)>
            {
                (0f, 0f),
                (arenaHalf - 192f + 0.05f, 0f),
                (arenaHalf - 0.05f, arenaHalf - 0.05f),
                (-arenaHalf + 40f, arenaHalf - 210f),
                (310f, -135f), // valere_horizon vantage
                (752f, -1237f) // guerite_brulefer vantage
            };

            // Sweep 100..650 m outside each +-arenaHalf border along straight, shifted, and diagonal axes
            float[] outsideOffsets = { 100f, 140f, 175f, 180f, 220f, 350f, 500f, 650f };
            float[] tangentialCoords = { -arenaHalf + 100f, -384f, -100f, 0f, 192f, arenaHalf - 100f };
            foreach (float dOut in outsideOffsets)
            {
                foreach (float t in tangentialCoords)
                {
                    camPositions.Add((arenaHalf + dOut, t));
                    camPositions.Add((-arenaHalf - dOut, t));
                    camPositions.Add((t, arenaHalf + dOut));
                    camPositions.Add((t, -arenaHalf - dOut));
                }
                camPositions.Add((arenaHalf + dOut, arenaHalf + dOut));
                camPositions.Add((-arenaHalf - dOut, arenaHalf + dOut));
                camPositions.Add((arenaHalf + dOut, -arenaHalf - dOut));
                camPositions.Add((-arenaHalf - dOut, -arenaHalf - dOut));
            }

            foreach (var (camX, camZ) in camPositions)
            {
                qt.Rebuild(camX, camZ, rootSize, arenaHalf, tileSize, maxDepth);
                var leaves = qt.Leaves;
                Assert.True(leaves.Count > 64, $"{mapName} cam=({camX},{camZ}) produced too few leaves: {leaves.Count}");

                for (int i = 0; i < leaves.Count; i++)
                {
                    var leaf = leaves[i];
                    float selfStep = leaf.Size / leaf.TileQuads;
                    float q1 = leaf.Size * 0.25f;
                    float q3 = leaf.Size * 0.75f;

                    var edges = new (int EdgeIdx, float Nq, float P1X, float P1Z, float P2X, float P2Z)[]
                    {
                        (0, leaf.NqLeft, leaf.OriginX - 1f, leaf.OriginZ + q1, leaf.OriginX - 1f, leaf.OriginZ + q3),
                        (1, leaf.NqRight, leaf.OriginX + leaf.Size + 1f, leaf.OriginZ + q1, leaf.OriginX + leaf.Size + 1f, leaf.OriginZ + q3),
                        (2, leaf.NqTop, leaf.OriginX + q1, leaf.OriginZ - 1f, leaf.OriginX + q3, leaf.OriginZ - 1f),
                        (3, leaf.NqBottom, leaf.OriginX + q1, leaf.OriginZ + leaf.Size + 1f, leaf.OriginX + q3, leaf.OriginZ + leaf.Size + 1f),
                    };

                    foreach (var edge in edges)
                    {
                        var nb1 = qt.FindLeafAt(edge.P1X, edge.P1Z);
                        var nb2 = qt.FindLeafAt(edge.P2X, edge.P2Z);
                        if (nb1 is null && nb2 is null)
                        {
                            continue; // Root domain exterior edge
                        }
                        Assert.NotNull(nb1);
                        Assert.NotNull(nb2);

                        // 1. Strict 2:1 quadtree size balance
                        foreach (var nb in new[] { nb1!, nb2! })
                        {
                            float maxS = MathF.Max(leaf.Size, nb.Size);
                            float minS = MathF.Min(leaf.Size, nb.Size);
                            Assert.True(maxS <= minS * 2.01f,
                                $"{mapName} cam=({camX},{camZ}) violated 2:1 balance: leaf=({leaf.OriginX},{leaf.OriginZ},{leaf.Size}) vs nb=({nb.OriginX},{nb.OriginZ},{nb.Size})");
                        }

                        int k = (leaf.EdgeSnapCode >> (edge.EdgeIdx * 4)) & 15;
                        float snappedStep = leaf.Size / edge.Nq;

                        // 2. If leaf borders two smaller (S/2) leaves on this edge, neither half-neighbor may be coarser than selfStep
                        //    (otherwise leaf would straddle mixed steps or have an unsnappable T-junction on one half of its edge).
                        if (nb1!.Size < leaf.Size * 0.9f || nb2!.Size < leaf.Size * 0.9f)
                        {
                            float step1 = nb1.Size / nb1.TileQuads;
                            float step2 = nb2.Size / nb2.TileQuads;
                            Assert.True(step1 <= selfStep + 0.01f && step2 <= selfStep + 0.01f,
                                $"{mapName} cam=({camX},{camZ}) leaf ({leaf.OriginX},{leaf.OriginZ},S={leaf.Size},step={selfStep}) straddles coarser half-neighbor steps ({step1}, {step2}) on edge {edge.EdgeIdx}");
                            Assert.Equal(0, k);
                            Assert.Equal(leaf.TileQuads, edge.Nq);
                        }
                        else
                        {
                            Assert.Same(nb1, nb2);
                            float nbStep = nb1.Size / nb1.TileQuads;
                            float expectedStep = MathF.Max(selfStep, nbStep);
                            Assert.True(MathF.Abs(snappedStep - expectedStep) <= 0.01f,
                                $"{mapName} cam=({camX},{camZ}) leaf ({leaf.OriginX},{leaf.OriginZ},S={leaf.Size},Q={leaf.TileQuads}) edge {edge.EdgeIdx} snappedStep={snappedStep} != expected={expectedStep}");
                            if (nbStep > selfStep + 0.01f)
                            {
                                int ratio = (int)MathF.Round(nbStep / selfStep);
                                Assert.InRange(ratio, 2, 16);
                                Assert.True(BitOperations.IsPow2((uint)ratio),
                                    $"{mapName} non-power-of-2 step ratio {ratio} on edge {edge.EdgeIdx}");
                            }
                        }
                    }
                }
            }
        }
    }
}
