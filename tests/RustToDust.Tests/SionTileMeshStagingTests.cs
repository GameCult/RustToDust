using System;
using System.Collections.Generic;
using System.Numerics;
using RustToDust.Core;
using Xunit;

namespace RustToDust.Tests;

public sealed class SionTileMeshStagingTests
{
    [Fact]
    public void BuildRcgaTile_SingleAuthority_NeverMasksOccludedOrSkippedKitSegments()
    {
        SionMapData sion = SionMapLoader.Load();
        SionCityCatalog catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);

        int occludedWindowedSegsChecked = 0;
        int occludedWindowedTrisPreserved = 0;
        int coveredWindowedTrisMasked = 0;

        for (int tz = 0; tz < SionCityCatalog.TileGrid; tz++)
        {
            for (int tx = 0; tx < SionCityCatalog.TileGrid; tx++)
            {
                if (!catalog.TryGetTileGeometry(tx, tz, out var tile) || tile is null || tile.Buildings.Length == 0)
                {
                    continue;
                }

                var stagedRcga = SionTileMeshStaging.BuildRcgaTile(catalog, tx, tz);
                var covered = SionTileMeshStaging.ComputeKitCoveredSegments(catalog, tile);
                var unpacked = tile.GetOrBuildUnpackedRenderTile();
                var replaced = SionKitCatalog.GetReplacedLandmarkBids();

                for (int bi = 0; bi < tile.Buildings.Length; bi++)
                {
                    ref readonly var bh = ref tile.Buildings[bi];
                    if (replaced.Contains(bh.BuildingId))
                    {
                        continue;
                    }
                    var bm = catalog.Buildings[bh.BuildingId];
                    if (!SionTileMeshStaging.IsBuildingKitEligible(in bm, out _))
                    {
                        continue;
                    }

                    int cursor = unpacked.BldgIdxOffsets[bi];
                    for (int z = 0; z < bh.ZoneCount; z++)
                    {
                        ref readonly var sl = ref tile.Slices[bh.FirstZoneSliceIndex + z];
                        int rTriCount = sl.RenderIndexCount / 3;
                        if (rTriCount > 0 &&
                            catalog.TryGetConstructiveZoneData(bh.BuildingId, z, out var zData) &&
                            zData.Segments.Length > 0 &&
                            zData.RenderTriSegIndex.Length == rTriCount)
                        {
                            var seenOccludedSeg = new HashSet<int>();
                            for (int t = 0; t < rTriCount; t++)
                            {
                                int sIdx = zData.RenderTriSegIndex[t];
                                int triBase = cursor + t * 3;
                                int i0 = stagedRcga.BaseIndices[triBase];
                                int i1 = stagedRcga.BaseIndices[triBase + 1];
                                int i2 = stagedRcga.BaseIndices[triBase + 2];
                                bool isMasked = i0 == 0 && i1 == 0 && i2 == 0;

                                if ((uint)sIdx >= (uint)zData.Segments.Length)
                                {
                                    // Unmapped stub triangle must NEVER be masked.
                                    Assert.False(isMasked,
                                        $"Unmapped triangle t={t} in bldg={bh.BuildingId} z={z} was erroneously masked.");
                                    continue;
                                }

                                ulong key = ((ulong)bh.BuildingId << 24) | ((ulong)(byte)z << 16) | (ushort)sIdx;
                                bool isCoveredByKit = covered.Contains(key);
                                if (isCoveredByKit)
                                {
                                    Assert.True(isMasked,
                                        $"Kit-covered segment ({bh.BuildingId}, z={z}, s={sIdx}) must be masked in RCGA.");
                                    coveredWindowedTrisMasked++;
                                }
                                else
                                {
                                    // Non-emitted segment (occluded, partial-occluded, or sliver) must NEVER be masked!
                                    Assert.False(isMasked,
                                        $"Non-emitted/occluded segment ({bh.BuildingId}, z={z}, s={sIdx}) was masked in RCGA, punching a wall hole.");
                                    if (SionTileMeshStaging.IsKitWindowedSegment(in zData.Segments[sIdx]))
                                    {
                                        if (seenOccludedSeg.Add(sIdx))
                                        {
                                            occludedWindowedSegsChecked++;
                                        }
                                        occludedWindowedTrisPreserved++;
                                    }
                                }
                            }
                        }
                        cursor += sl.RenderIndexCount;
                    }
                }
            }
        }

        Assert.True(coveredWindowedTrisMasked > 0, "Expected >0 kit-covered triangles masked across Sion.");
        Assert.True(occludedWindowedSegsChecked > 0,
            "Expected >0 occluded/partial-occluded windowed segments across Sion to exercise the negative guard.");
        Assert.True(occludedWindowedTrisPreserved > 0,
            "Expected >0 preserved RCGA triangles on occluded/partial-occluded windowed segments.");
    }

    [Fact]
    public void BuildKitTile_CorniceEave_NeverFloatsWhenTopStoryWallBayIsDemolished()
    {
        SionMapData sion = SionMapLoader.Load();
        SionCityCatalog catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);

        int eaveSlotTested = -1;
        CgaBuildingMeta targetBm = default;
        RcgaTileGeometry? targetTile = null;
        int targetBi = -1;
        Vector3 blastHitPt = Vector3.Zero;
        int intactTopWallCount = 0;
        int intactEaveCount = 0;

        static bool IsWallBayRole(SionKitPieceRole role) =>
            role is SionKitPieceRole.GroundShop
                or SionKitPieceRole.WallWindowA
                or SionKitPieceRole.WallWindowB
                or SionKitPieceRole.WallBalcony
                or SionKitPieceRole.WallSolid;

        for (int tz = 0; tz < SionCityCatalog.TileGrid && targetTile is null; tz++)
        {
            for (int tx = 0; tx < SionCityCatalog.TileGrid && targetTile is null; tx++)
            {
                if (!catalog.TryGetTileGeometry(tx, tz, out var tile) || tile is null || tile.Buildings.Length == 0)
                {
                    continue;
                }
                for (int bi = 0; bi < tile.Buildings.Length && targetTile is null; bi++)
                {
                    ushort bid = tile.Buildings[bi].BuildingId;
                    var bm = catalog.Buildings[bid];
                    if (bm.MicroZone != CgaMicroZone.OldTown ||
                        bm.ZoneCount < 4 ||
                        !SionTileMeshStaging.IsBuildingKitEligible(in bm, out var kitId))
                    {
                        continue;
                    }
                    var zones = catalog.GetZonesForBuilding(bid);
                    var topo = catalog.GetConstructiveTopology(bid);
                    if (topo.SegRefs.Length == 0)
                    {
                        continue;
                    }
                    bool hasLiveBreachWall = false;
                    for (int zi = 0; zi < zones.Length; zi++)
                    {
                        if (zones[zi].Kind == CgaZoneKind.WallBay &&
                            zones[zi].IsExterior &&
                            !zones[zi].HasWindowOpenings &&
                            ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in bm, in zones[zi]))
                        {
                            hasLiveBreachWall = true;
                            break;
                        }
                    }
                    if (!hasLiveBreachWall)
                    {
                        continue;
                    }

                    var wallYs = new List<(Vector3 pos, float maxD2)>();
                    var eavePos = new List<Vector3>();
                    int eaveSlot = SionKitCatalog.SlotIndex(kitId, SionKitPieceRole.CorniceEave);
                    ulong allMask = bm.ZoneCount == 64 ? ulong.MaxValue : ((1UL << bm.ZoneCount) - 1UL);
                    SionTileMeshStaging.StageBuildingZoneKitInstances(
                        catalog, bid, allMask, null,
                        (slot, in inst) =>
                        {
                            if (slot == eaveSlot)
                            {
                                eavePos.Add(inst.Position);
                            }
                            else
                            {
                                SionKitCatalog.DecodeSlotIndex(slot, out _, out var role);
                                if (IsWallBayRole(role))
                                {
                                    wallYs.Add((inst.Position, 0.25f));
                                }
                            }
                        },
                        (variantKey, in inst) =>
                        {
                            if (variantKey == "oldtown_heritage_eave_timber_bracket")
                            {
                                eavePos.Add(inst.Position);
                            }
                            else if (variantKey == "oldtown_heritage_ground_arcade_colonnade")
                            {
                                wallYs.Add((inst.Position, 2.25f));
                            }
                            else if (variantKey.Contains("wall", StringComparison.Ordinal) ||
                                     variantKey.Contains("ground", StringComparison.Ordinal) ||
                                     variantKey.Contains("clerestory", StringComparison.Ordinal))
                            {
                                wallYs.Add((inst.Position, 0.25f));
                            }
                        });

                    if (eavePos.Count < 3 || wallYs.Count < 3)
                    {
                        continue;
                    }

                    // Pick an eave whose supporting top-story wall bay sits directly beneath it
                    Vector3 sampleEave = eavePos[eavePos.Count / 2];
                    float bestDistSq = float.MaxValue;
                    Vector3 bestWallPos = Vector3.Zero;
                    foreach (var (wp, maxD2) in wallYs)
                    {
                        float dx = wp.X - sampleEave.X;
                        float dz = wp.Z - sampleEave.Z;
                        float dy = sampleEave.Y - wp.Y;
                        if (dy > 0.5f && dy < 6.5f)
                        {
                            float d2 = dx * dx + dz * dz;
                            if (d2 < maxD2 && d2 < bestDistSq)
                            {
                                bestDistSq = d2;
                                bestWallPos = wp;
                            }
                        }
                    }
                    if (bestDistSq > 2.25f)
                    {
                        continue;
                    }

                    targetBm = bm;
                    targetTile = tile;
                    targetBi = bi;
                    eaveSlotTested = eaveSlot;
                    blastHitPt = new Vector3(sampleEave.X, sampleEave.Y - 0.8f, sampleEave.Z);
                    intactTopWallCount = wallYs.Count;
                    intactEaveCount = eavePos.Count;
                }
            }
        }

        Assert.NotNull(targetTile);
        Assert.True(intactEaveCount >= 2);

        var destruction = new SionCityDestructionState(catalog);
        // Demolish the supporting top-story wall bay via blast damage (decomposes top-story wall cells without collapsing whole zone)
        destruction.ApplyBlastDamage(blastHitPt, splashRadius: 3.2f, rawDamage: 145f);
        Assert.True(destruction.HasBuildingDecomposedCells(targetBm.BuildingId),
            $"Expected blast at top-story wall bay of building {targetBm.BuildingId} to decompose wall cells.");

        ulong collapsedMask = destruction.GetCollapsedMask(targetBm.BuildingId);
        ulong liveMask = (targetBm.ZoneCount == 64 ? ulong.MaxValue : ((1UL << targetBm.ZoneCount) - 1UL)) & ~collapsedMask;

        var postWallPositions = new List<(Vector3 pos, float maxD2)>();
        var postEavePositions = new List<Vector3>();
        SionTileMeshStaging.StageBuildingZoneKitInstances(
            catalog, targetBm.BuildingId, liveMask, null,
            (slot, in inst) =>
            {
                if (slot == eaveSlotTested)
                {
                    postEavePositions.Add(inst.Position);
                }
                else
                {
                    SionKitCatalog.DecodeSlotIndex(slot, out _, out var role);
                    if (IsWallBayRole(role))
                    {
                        postWallPositions.Add((inst.Position, 0.25f));
                    }
                }
            },
            (variantKey, in inst) =>
            {
                if (variantKey == "oldtown_heritage_eave_timber_bracket")
                {
                    postEavePositions.Add(inst.Position);
                }
                else if (variantKey == "oldtown_heritage_ground_arcade_colonnade")
                {
                    postWallPositions.Add((inst.Position, 2.25f));
                }
                else if (variantKey.Contains("wall", StringComparison.Ordinal) ||
                         variantKey.Contains("ground", StringComparison.Ordinal) ||
                         variantKey.Contains("clerestory", StringComparison.Ordinal))
                {
                    postWallPositions.Add((inst.Position, 0.25f));
                }
            },
            destruction);

        Assert.True(postWallPositions.Count < intactTopWallCount,
            $"Expected blast on building {targetBm.BuildingId} to remove >=1 wall bay ({postWallPositions.Count} vs {intactTopWallCount}).");
        Assert.True(postEavePositions.Count < intactEaveCount,
            $"Expected blast on top-story wall bay of building {targetBm.BuildingId} to remove >=1 CorniceEave ({postEavePositions.Count} vs {intactEaveCount}).");

        // Every surviving CorniceEave MUST have an intact wall bay directly beneath it in XZ and within 1 story below in Y.
        foreach (var ep in postEavePositions)
        {
            bool hasSupportingWall = false;
            float minD2 = float.MaxValue;
            Vector3 nearestW = Vector3.Zero;
            foreach (var (wp, maxD2) in postWallPositions)
            {
                float dx = wp.X - ep.X;
                float dz = wp.Z - ep.Z;
                float dy = ep.Y - wp.Y;
                float d2 = dx * dx + dz * dz;
                if (dy > 0.5f && dy < 6.5f)
                {
                    if (d2 < minD2) { minD2 = d2; nearestW = wp; }
                    if (d2 < maxD2)
                    {
                        hasSupportingWall = true;
                        break;
                    }
                }
            }
            Assert.True(hasSupportingWall,
                $"Floating CorniceEave at ({ep.X:F2}, {ep.Y:F2}, {ep.Z:F2}) on building {targetBm.BuildingId} has no intact supporting wall bay underneath! nearestW=({nearestW.X:F2},{nearestW.Y:F2},{nearestW.Z:F2}) d2={minD2:F2} intactEaves={intactEaveCount} postEaves={postEavePositions.Count} intactWalls={intactTopWallCount} postWalls={postWallPositions.Count}");
        }
    }
}
