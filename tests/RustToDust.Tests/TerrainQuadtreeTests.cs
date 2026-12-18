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
            // Sion: 49.152 km root, +-1536 m playable, 192 m tile (96 m sub-leaf floor -> maxDepth 9)
            yield return new object[] { "Sion", 49_152f, 1536f, 192f, 9 };
            // Desert: 49.152 km root, +-1536 m playable, 192 m tile (96 m sub-leaf floor -> maxDepth 9)
            yield return new object[] { "Desert", 49_152f, 1536f, 192f, 9 };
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
                (96f, 96f),
                (192.4f, -264.0f), // Valere wall breach vantage (0.4m east of X=192 tile seam)
                (192.0f, -264.0f), // exact tile edge
                (arenaHalf - 192f + 1f, 0f),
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

                    // Outer leaves (including 2:1-balanced 192m border splits) must NEVER be marked playable
                    bool geometricallyInside =
                        leaf.OriginX >= -arenaHalf - 0.1f &&
                        leaf.OriginX + leaf.Size <= arenaHalf + 0.1f &&
                        leaf.OriginZ >= -arenaHalf - 0.1f &&
                        leaf.OriginZ + leaf.Size <= arenaHalf + 0.1f;
                    Assert.Equal(geometricallyInside, leaf.IsInPlayableArena);

                    // True 0.50m vertex spacing for every playable leaf within 50m of an in-arena camera
                    bool camInside = MathF.Abs(camX) <= arenaHalf && MathF.Abs(camZ) <= arenaHalf;
                    if (camInside && leaf.IsInPlayableArena)
                    {
                        float dLeaf = TerrainQuadtree.DistanceToBoxXz(camX, camZ, leaf.OriginX, leaf.OriginZ, leaf.Size);
                        if (dLeaf <= 50f)
                        {
                            Assert.True(selfStep <= 0.501f,
                                $"{mapName} cam=({camX},{camZ}) close playable leaf ({leaf.OriginX},{leaf.OriginZ},S={leaf.Size},Q={leaf.TileQuads}) d={dLeaf:F2}m had step={selfStep:F3}m > 0.50m");
                        }
                    }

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
                        // 3. Zero 4:1 step jumps on playable interior transitions
                        if (leaf.IsInPlayableArena)
                        {
                            foreach (var nb in new[] { nb1!, nb2! })
                            {
                                if (nb.IsInPlayableArena)
                                {
                                    float nbS = nb.Size / nb.TileQuads;
                                    float stepRatio = MathF.Max(selfStep, nbS) / MathF.Min(selfStep, nbS);
                                    Assert.True(stepRatio <= 2.01f,
                                        $"{mapName} cam=({camX},{camZ}) playable interior edge jump {stepRatio:F2}x > 2:1 between ({leaf.OriginX},{leaf.OriginZ},step={selfStep}) and ({nb.OriginX},{nb.OriginZ},step={nbS})");
                                }
                            }
                        }
                    }
                }
            }
        }

        [Fact]
        public void ValereBreachVantage_ResolvesCliffAtTrueHalfMeterSpacing()
        {
            var qt = new TerrainQuadtree();
            qt.Rebuild(camX: 192.4f, camZ: -264.0f, rootSizeMeters: 49_152f, arenaHalfExtent: 1536f, tileSize: 192f, maxDepth: 9);

            var cliffLeaf = qt.FindLeafAt(183.55f, -257.60f);
            Assert.NotNull(cliffLeaf);
            Assert.True(cliffLeaf!.IsInPlayableArena);
            Assert.Equal(96f, cliffLeaf.Size);
            Assert.Equal(192f, cliffLeaf.TileQuads);
            Assert.Equal(96f, cliffLeaf.OriginX);
            Assert.Equal(-288f, cliffLeaf.OriginZ);
            Assert.Equal(0.5f, cliffLeaf.Size / cliffLeaf.TileQuads, 1e-4f);
        }
    }
}
