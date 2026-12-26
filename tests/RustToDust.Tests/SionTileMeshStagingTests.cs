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

    [Fact]
    public void CornerPilaster_ZeroEmittedOnReflexOrAcuteCorners_AcrossAllSionBuildings()
    {
        SionMapData sion = SionMapLoader.Load();
        SionCityCatalog catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);
        var replaced = SionKitCatalog.GetReplacedLandmarkBids();

        int reflexQuoinsFound = 0;
        int acuteQuoinsFound = 0;
        int convexPilastersChecked = 0;
        int reflexViolations = 0;
        int acuteViolations = 0;

        for (int bi = 0; bi < catalog.Buildings.Count; bi++)
        {
            var bm = catalog.Buildings[bi];
            if (replaced.Contains(bm.BuildingId) || !SionTileMeshStaging.IsBuildingKitEligible(in bm, out var kitId))
            {
                continue;
            }
            var topo = catalog.GetConstructiveTopology(bm.BuildingId);
            if (topo.CornerQuoins.Length == 0)
            {
                continue;
            }

            var reflexCoords = new List<(Vector3 Pos, float YBot, float YTop)>();
            var acuteCoords = new List<(Vector3 Pos, float YBot, float YTop)>();
            for (int qi = 0; qi < topo.CornerQuoins.Length; qi++)
            {
                ref readonly var qn = ref topo.CornerQuoins[qi];
                var kind = SionTileMeshStaging.ClassifyCornerQuoin(in qn, out _);
                if (kind == SionTileMeshStaging.KitCornerKind.Concave)
                {
                    reflexQuoinsFound++;
                    reflexCoords.Add((qn.CornerOuterXz, qn.YBot, qn.YTop));
                }
                else if (kind == SionTileMeshStaging.KitCornerKind.AcuteConvex)
                {
                    acuteQuoinsFound++;
                    acuteCoords.Add((qn.CornerOuterXz, qn.YBot, qn.YTop));
                }
            }
            if (reflexCoords.Count == 0 && acuteCoords.Count == 0)
            {
                continue;
            }

            int pilasterSlot = SionKitCatalog.SlotIndex(kitId, SionKitPieceRole.CornerPilaster);
            float storyH = SionKitCatalog.GetStoryHeightM(kitId);
            ulong allMask = bm.ZoneCount >= 64 ? ulong.MaxValue : ((1UL << bm.ZoneCount) - 1UL);
            SionTileMeshStaging.StageBuildingZoneKitInstances(
                catalog, bm.BuildingId, allMask, null,
                (slot, in inst) =>
                {
                    if (slot != pilasterSlot)
                    {
                        return;
                    }
                    convexPilastersChecked++;
                    float py0 = inst.Position.Y;
                    float py1 = py0 + inst.Scale.Y * storyH;
                    for (int r = 0; r < reflexCoords.Count; r++)
                    {
                        var rc = reflexCoords[r];
                        float dx = inst.Position.X - rc.Pos.X;
                        float dz = inst.Position.Z - rc.Pos.Z;
                        float yOv = MathF.Min(py1, rc.YTop) - MathF.Max(py0, rc.YBot);
                        if (dx * dx + dz * dz < 0.01f && yOv > 0.25f)
                        {
                            reflexViolations++;
                        }
                    }
                    for (int a = 0; a < acuteCoords.Count; a++)
                    {
                        var ac = acuteCoords[a];
                        float dx = inst.Position.X - ac.Pos.X;
                        float dz = inst.Position.Z - ac.Pos.Z;
                        float yOv = MathF.Min(py1, ac.YTop) - MathF.Max(py0, ac.YBot);
                        if (dx * dx + dz * dz < 0.01f && yOv > 0.25f)
                        {
                            acuteViolations++;
                        }
                    }
                },
                static (_, in _) => { });
        }

        Assert.True(reflexQuoinsFound > 100, $"Expected >100 reflex/concave corners across Sion, got {reflexQuoinsFound}.");
        Assert.True(convexPilastersChecked > 100, $"Expected >100 valid convex pilasters checked, got {convexPilastersChecked}.");
        Assert.Equal(0, reflexViolations);
        Assert.Equal(0, acuteViolations);
    }

    [Fact]
    public void WallBayUSpans_InsetCleanlyAtConvexPilasteredAndConcaveInnerCorners()
    {
        // 1. Deterministic synthetic segment + quoin verification (convex 90 deg at UMin, concave 90 deg at UMax)
        var seg = new WallBaySegment(
            SegIndex: 0,
            T_U: Vector3.UnitX,
            N_Out: Vector3.UnitZ,
            PlaneD: 0f,
            UMin: 0f,
            UMax: 10f,
            UMinInner: 0.45f,
            UMaxInner: 10.45f,
            YBot: 0f,
            YTop: 9.3f,
            WallThicknessM: 0.45f);

        // Convex 90-deg corner at UMin (WingADir=+X, WingAOut=+Z, WingBDir=-Z, WingBOut=-X)
        var convexQuoin = new CornerQuoinNode(
            BuildingId: 1, CornerVertexId: 0, QuoinIndex: 0,
            ZoneA: 1, SegA: 0, AIsMaxEnd: false,
            ZoneB: 1, SegB: 1, BIsMaxEnd: true,
            CornerOuterXz: Vector3.Zero,
            WingADir: Vector3.UnitX, WingAOut: Vector3.UnitZ,
            WingBDir: -Vector3.UnitZ, WingBOut: -Vector3.UnitX,
            YBot: 0f, YTop: 9.3f, WingAThickM: 0.45f, WingBThickM: 0.45f);

        // Concave/reflex 90-deg corner at UMax (WingADir=-X, WingAOut=+Z, WingBDir=+Z, WingBOut=-X)
        var concaveQuoin = new CornerQuoinNode(
            BuildingId: 1, CornerVertexId: 1, QuoinIndex: 1,
            ZoneA: 1, SegA: 0, AIsMaxEnd: true,
            ZoneB: 1, SegB: 2, BIsMaxEnd: false,
            CornerOuterXz: new Vector3(10f, 0f, 0f),
            WingADir: -Vector3.UnitX, WingAOut: Vector3.UnitZ,
            WingBDir: Vector3.UnitZ, WingBOut: -Vector3.UnitX,
            YBot: 0f, YTop: 9.3f, WingAThickM: 0.45f, WingBThickM: 0.45f);

        Assert.Equal(SionTileMeshStaging.KitCornerKind.Convex, SionTileMeshStaging.ClassifyCornerQuoin(in convexQuoin, out float cAng));
        Assert.InRange(cAng, 89.5f, 90.5f);
        Assert.Equal(SionTileMeshStaging.KitCornerKind.Concave, SionTileMeshStaging.ClassifyCornerQuoin(in concaveQuoin, out float rAng));
        Assert.InRange(rAng, 89.5f, 90.5f);

        var quoins = new[] { convexQuoin, concaveQuoin };
        var span = SionTileMeshStaging.ComputeSegmentKitUSpan(
            in seg, SionKitId.ModernCommercial, zoneIndex: 1, segIndex: 0,
            quoins, new ushort[] { 0 }, new ushort[] { 1 },
            zoneCount: 4, eligibleZoneMask: 0b1111UL, targetZoneMask: 0b1111UL);

        Assert.Equal(SionTileMeshStaging.KitCornerKind.Convex, span.MinCorner);
        Assert.True(span.HasMinPilaster);
        Assert.InRange(span.MinInsetM, 0.25f, 0.27f);
        Assert.Equal(seg.UMin + span.MinInsetM, span.UStart, precision: 4);

        Assert.Equal(SionTileMeshStaging.KitCornerKind.Concave, span.MaxCorner);
        Assert.False(span.HasMaxPilaster);
        Assert.True(span.MaxInsetM >= 0.45f, $"Concave end inset must clear miter + protrusion (>= 0.45 m), got {span.MaxInsetM:F3}.");
        Assert.Equal(seg.UMax - span.MaxInsetM, span.UEnd, precision: 4);

        // 2. Real Sion catalog check: verify emitted WallBay & CorniceEave instances stay strictly inside [UStart, UEnd]
        SionMapData sion = SionMapLoader.Load();
        SionCityCatalog catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);
        var replaced = SionKitCatalog.GetReplacedLandmarkBids();
        int realConvexChecked = 0;
        int realConcaveChecked = 0;

        for (int bi = 0; bi < catalog.Buildings.Count && (realConvexChecked < 200 || realConcaveChecked < 200); bi++)
        {
            var bm = catalog.Buildings[bi];
            if (replaced.Contains(bm.BuildingId) || !SionTileMeshStaging.IsBuildingKitEligible(in bm, out var kitId))
            {
                continue;
            }
            var zones = catalog.GetZonesForBuilding(bm.BuildingId);
            var topo = catalog.GetConstructiveTopology(bm.BuildingId);
            if (topo.CornerQuoins.Length == 0)
            {
                continue;
            }
            ulong eligibleMask = 0UL;
            for (int z = 0; z < zones.Length; z++)
            {
                if (zones[z].Kind == CgaZoneKind.WallBay && zones[z].IsExterior && !zones[z].HasWindowOpenings &&
                    !zones[z].IsOverpassDeck && !zones[z].IsElevatedSpan && zones[z].MaterialClass != CgaMaterialClass.FortressStone)
                {
                    eligibleMask |= 1UL << z;
                }
            }
            for (int z = 0; z < zones.Length; z++)
            {
                if ((eligibleMask & (1UL << z)) == 0UL || !catalog.TryGetConstructiveZoneData(bm.BuildingId, z, out var zData))
                {
                    continue;
                }
                for (int si = 0; si < zData.Segments.Length; si++)
                {
                    ref readonly var s = ref zData.Segments[si];
                    if (!SionTileMeshStaging.IsKitWindowedSegment(in s))
                    {
                        continue;
                    }
                    var uSpan = SionTileMeshStaging.ComputeSegmentKitUSpan(
                        in s, kitId, z, si, topo.CornerQuoins,
                        zData.QuoinIndicesMin[si], zData.QuoinIndicesMax[si],
                        zones.Length, eligibleMask, eligibleMask);
                    if (uSpan.HasMinPilaster)
                    {
                        Assert.True(uSpan.UStart >= s.UMin + 0.23f);
                        realConvexChecked++;
                    }
                    if (uSpan.MinCorner == SionTileMeshStaging.KitCornerKind.Concave)
                    {
                        Assert.True(uSpan.UStart >= s.UMin + 0.34f);
                        realConcaveChecked++;
                    }
                    if (uSpan.HasMaxPilaster)
                    {
                        Assert.True(uSpan.UEnd <= s.UMax - 0.23f);
                        realConvexChecked++;
                    }
                    if (uSpan.MaxCorner == SionTileMeshStaging.KitCornerKind.Concave)
                    {
                        Assert.True(uSpan.UEnd <= s.UMax - 0.34f);
                        realConcaveChecked++;
                    }
                }
            }
        }

        Assert.True(realConvexChecked >= 200, $"Expected >=200 real Sion convex pilastered ends checked, got {realConvexChecked}.");
        Assert.True(realConcaveChecked >= 50, $"Expected >=50 real Sion concave corner ends checked, got {realConcaveChecked}.");
    }

    [Fact]
    public void ModernCommercial_CornerPilaster_BoundsAreSymmetricAndCompact()
    {
        string? dir = AppContext.BaseDirectory;
        string? repoRoot = null;
        while (!string.IsNullOrEmpty(dir))
        {
            if (System.IO.File.Exists(System.IO.Path.Combine(dir, "RustToDust.slnx")))
            {
                repoRoot = dir;
                break;
            }
            dir = System.IO.Directory.GetParent(dir)?.FullName;
        }
        Assert.False(string.IsNullOrEmpty(repoRoot));

        string relPath = SionKitCatalog.GetRelativeGlbPath(SionKitId.ModernCommercial, SionKitPieceRole.CornerPilaster);
        Assert.DoesNotContain("chamfer_loggia", relPath, StringComparison.OrdinalIgnoreCase);

        string fullPath = System.IO.Path.Combine(repoRoot!, relPath.Replace('/', System.IO.Path.DirectorySeparatorChar));
        Assert.True(System.IO.File.Exists(fullPath), $"Missing ModernCommercial CornerPilaster GLB: {fullPath}");

        DecodedKitMesh mesh = SionKitGlbDecoder.DecodeFile(fullPath, SionKitCatalog.GetFacadeStyle(SionKitId.ModernCommercial));
        Assert.False(mesh.IsEmpty);

        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        for (int i = 0; i < mesh.Positions.Length; i++)
        {
            min = Vector3.Min(min, mesh.Positions[i]);
            max = Vector3.Max(max, mesh.Positions[i]);
        }

        float spanX = max.X - min.X;
        float spanZ = max.Z - min.Z;
        Assert.InRange(spanX, 0.45f, 0.65f);
        Assert.InRange(spanZ, 0.45f, 0.65f);
        Assert.True(MathF.Abs(min.X + max.X) <= 0.02f, $"Expected symmetric X bounds, got [{min.X:F3}, {max.X:F3}].");
        Assert.True(MathF.Abs(min.Z + max.Z) <= 0.02f, $"Expected symmetric Z bounds, got [{min.Z:F3}, {max.Z:F3}].");
        Assert.True(MathF.Abs(spanX - spanZ) <= 0.02f, $"Expected square symmetric footprint, got {spanX:F3} x {spanZ:F3}.");
    }

    [Fact]
    public void PartialYPilasterAndMixedEnds_ZeroUncoveredSlits_AcrossAllSionBuildings()
    {
        SionMapData sion = SionMapLoader.Load();
        SionCityCatalog catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);
        var replaced = SionKitCatalog.GetReplacedLandmarkBids();

        Assert.Equal(0.24f, SionTileMeshStaging.GetCornerPilasterHalfWidthM(SionKitId.OldTownHeritage));
        Assert.Equal(0.24f, SionTileMeshStaging.GetCornerPilasterHalfWidthM(SionKitId.SwissCrepis));
        Assert.Equal(0.24f, SionTileMeshStaging.GetCornerPilasterHalfWidthM(SionKitId.VissigenConcrete));
        Assert.Equal(0.26f, SionTileMeshStaging.GetCornerPilasterHalfWidthM(SionKitId.ModernCommercial));
        Assert.Equal(0.29f, SionTileMeshStaging.GetCornerPilasterHalfWidthM(SionKitId.RonquozIndustrial));

        var focusPartialBids = new HashSet<int> { 2916, 1606, 3269, 4004 };
        var seenFocusPartialBids = new HashSet<int>();
        bool seenBid2969Mixed = false;

        var partialMisses = new List<string>();
        int partialStoryChecks = 0;
        int mixedEndChecks = 0;
        int uncoveredPartialSlits = 0;
        int uncoveredMixedSlits = 0;

        for (int tz = 0; tz < SionCityCatalog.TileGrid; tz++)
        {
            for (int tx = 0; tx < SionCityCatalog.TileGrid; tx++)
            {
                if (!catalog.TryGetTileGeometry(tx, tz, out var tile) || tile is null || tile.Buildings.Length == 0)
                {
                    continue;
                }
                var covered = SionTileMeshStaging.ComputeKitCoveredSegments(catalog, tile, replaced);
                for (int bi = 0; bi < tile.Buildings.Length; bi++)
                {
                    ushort bid = tile.Buildings[bi].BuildingId;
                    if (replaced.Contains(bid))
                    {
                        continue;
                    }
                    var bm = catalog.Buildings[bid];
                    if (!SionTileMeshStaging.IsBuildingKitEligible(in bm, out var kitId))
                    {
                        continue;
                    }
                    var zones = catalog.GetZonesForBuilding(bid);
                    int zoneCount = Math.Min((int)tile.Buildings[bi].ZoneCount, zones.Length);
                    ulong eligibleMask = 0UL;
                    for (int z = 0; z < zoneCount; z++)
                    {
                        ref readonly var zc = ref zones[z];
                        if (zc.Kind == CgaZoneKind.WallBay && zc.IsExterior && !zc.HasWindowOpenings &&
                            !zc.IsOverpassDeck && !zc.IsElevatedSpan && zc.MaterialClass != CgaMaterialClass.FortressStone)
                        {
                            eligibleMask |= 1UL << z;
                        }
                    }
                    if (eligibleMask == 0UL)
                    {
                        continue;
                    }

                    var topo = catalog.GetConstructiveTopology(bid);
                    float bayW = SionKitCatalog.GetBayWidthM(kitId);
                    float storyH = SionKitCatalog.GetStoryHeightM(kitId);
                    float pilasterHalfW = SionTileMeshStaging.GetCornerPilasterHalfWidthM(kitId);
                    ulong allMask = zoneCount >= 64 ? ulong.MaxValue : ((1UL << zoneCount) - 1UL);

                    // Collect all emitted WallSolid instances for this building
                    var wallSolids = new List<(Vector3 Pos, float Yaw, float Width, float Y0, float Y1)>();
                    int solidSlot = SionKitCatalog.SlotIndex(kitId, SionKitPieceRole.WallSolid);
                    SionTileMeshStaging.StageBuildingZoneKitInstances(
                        catalog, bid, allMask, null,
                        (slot, in inst) =>
                        {
                            if (slot == solidSlot)
                            {
                                wallSolids.Add((inst.Position, inst.YawRad, inst.Scale.X * bayW, inst.Position.Y, inst.Position.Y + inst.Scale.Y * storyH));
                            }
                        },
                        static (_, in _) => { });

                    bool HasFlushReturnAt(in WallBaySegment seg, float f0, float f1, float y0, float y1)
                    {
                        Vector3 exp = seg.LocalToWorld(0.5f * (f0 + f1), y0, -0.04f);
                        float expW = f1 - f0;
                        for (int wi = 0; wi < wallSolids.Count; wi++)
                        {
                            var ws = wallSolids[wi];
                            if (MathF.Abs(ws.Pos.X - exp.X) < 0.05f &&
                                MathF.Abs(ws.Pos.Z - exp.Z) < 0.05f &&
                                MathF.Abs(ws.Y0 - y0) < 0.05f &&
                                MathF.Abs(ws.Y1 - y1) < 0.05f &&
                                ws.Width >= expW - 0.05f)
                            {
                                return true;
                            }
                        }
                        return false;
                    }

                    for (int z = 0; z < zoneCount; z++)
                    {
                        if ((eligibleMask & (1UL << z)) == 0UL || !catalog.TryGetConstructiveZoneData(bid, z, out var zData))
                        {
                            continue;
                        }
                        for (int si = 0; si < zData.Segments.Length; si++)
                        {
                            if (!covered.Contains(SionTileMeshStaging.PackCoveredSegmentKey(bid, (byte)z, (ushort)si)))
                            {
                                continue;
                            }
                            ref readonly var seg = ref zData.Segments[si];
                            var uSpan = SionTileMeshStaging.ComputeSegmentKitUSpan(
                                in seg, kitId, z, si, topo.CornerQuoins,
                                zData.QuoinIndicesMin[si], zData.QuoinIndicesMax[si],
                                zoneCount, eligibleMask, allMask);
                            if (uSpan.EffectiveSpanU < 0.20f)
                            {
                                continue;
                            }

                            float spanY = seg.YTop - seg.YBot;
                            int nStories = kitId == SionKitId.RonquozIndustrial
                                ? Math.Max(1, (int)MathF.Round(spanY / storyH))
                                : SegmentCellGrid.ComputeProceduralStoryCount(spanY);
                            float effStoryH = spanY / nStories;

                            for (int story = 0; story < nStories; story++)
                            {
                                float y0 = seg.YBot + story * effStoryH;
                                float y1 = y0 + effStoryH;

                                // Check min end
                                if (uSpan.MinInsetM > 0.02f && uSpan.HasMinPilaster)
                                {
                                    bool coveredY = SionTileMeshStaging.IsStoryCoveredByActivePilaster(
                                        topo.CornerQuoins, zData.QuoinIndicesMin[si], y0, y1,
                                        zoneCount, eligibleMask, allMask);
                                    bool widerThanPil = uSpan.MinInsetM > pilasterHalfW + 0.02f;
                                    if (!coveredY)
                                    {
                                        partialStoryChecks++;
                                        if (focusPartialBids.Contains(bid)) seenFocusPartialBids.Add(bid);
                                        if (!HasFlushReturnAt(in seg, seg.UMin, uSpan.UStart, y0, y1))
                                        {
                                            uncoveredPartialSlits++;
                                            partialMisses.Add($"bid={bid} z={z} si={si} min s={story}/{nStories} y=[{y0:F2},{y1:F2}] u=[{seg.UMin:F2},{uSpan.UStart:F2}]");
                                        }
                                    }
                                    if (widerThanPil)
                                    {
                                        mixedEndChecks++;
                                        if (bid == 2969) seenBid2969Mixed = true;
                                        if (!HasFlushReturnAt(in seg, seg.UMin, uSpan.UStart, y0, y1))
                                        {
                                            uncoveredMixedSlits++;
                                        }
                                    }
                                }

                                // Check max end
                                if (uSpan.MaxInsetM > 0.02f && uSpan.HasMaxPilaster)
                                {
                                    bool coveredY = SionTileMeshStaging.IsStoryCoveredByActivePilaster(
                                        topo.CornerQuoins, zData.QuoinIndicesMax[si], y0, y1,
                                        zoneCount, eligibleMask, allMask);
                                    bool widerThanPil = uSpan.MaxInsetM > pilasterHalfW + 0.02f;
                                    if (!coveredY)
                                    {
                                        partialStoryChecks++;
                                        if (focusPartialBids.Contains(bid)) seenFocusPartialBids.Add(bid);
                                        if (!HasFlushReturnAt(in seg, uSpan.UEnd, seg.UMax, y0, y1))
                                        {
                                            uncoveredPartialSlits++;
                                            partialMisses.Add($"bid={bid} z={z} si={si} max s={story}/{nStories} y=[{y0:F2},{y1:F2}] u=[{uSpan.UEnd:F2},{seg.UMax:F2}]");
                                        }
                                    }
                                    if (widerThanPil)
                                    {
                                        mixedEndChecks++;
                                        if (bid == 2969) seenBid2969Mixed = true;
                                        if (!HasFlushReturnAt(in seg, uSpan.UEnd, seg.UMax, y0, y1))
                                        {
                                            uncoveredMixedSlits++;
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        Assert.True(partialStoryChecks > 0, "Expected >0 partial-Y pilastered story ends across Sion.");
        Assert.True(uncoveredPartialSlits == 0, $"Uncovered partial-Y slits ({uncoveredPartialSlits}): {string.Join("; ", partialMisses)}");
        Assert.Equal(0, uncoveredMixedSlits);
        Assert.True(seenBid2969Mixed || mixedEndChecks > 0, "Expected mixed concave+convex end checks across Sion.");
        Assert.True(seenFocusPartialBids.Count > 0, "Expected focus bids (2916, 1606, 3269, 4004) to be exercised.");
    }
}
