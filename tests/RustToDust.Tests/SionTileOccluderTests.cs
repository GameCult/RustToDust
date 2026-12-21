using System;
using System.Collections.Generic;
using System.Numerics;
using RustToDust.Core;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests;

public sealed class SionTileOccluderTests
{
    private readonly ITestOutputHelper _output;

    public SionTileOccluderTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void OldTownTiles_ProduceConservativeInsetBoxes_StrictlyInsideBuildingBounds()
    {
        SionMapData sion = SionMapLoader.Load();
        SionCityCatalog catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);
        IReadOnlySet<int> replacedBids = SionKitCatalog.GetReplacedLandmarkBids();

        foreach ((int tx, int tz) in new[] { (7, 6), (6, 6) })
        {
            TileOccluderGeometry geom = SionTileOccluderBuilder.BuildTileOccluder(catalog, tx, tz);
            Assert.False(geom.IsEmpty, $"Expected non-empty occluder geometry for Old Town tile ({tx},{tz})");
            Assert.True(geom.BuildingBoxCount > 0);
            Assert.Equal(geom.BuildingBoxCount * 8, geom.Vertices.Length);
            Assert.Equal(geom.BuildingBoxCount * 36, geom.Indices.Length);
            Assert.Equal(geom.BuildingBoxCount * 12, geom.TriangleCount);

            _output.WriteLine($"Tile ({tx},{tz}): boxes={geom.BuildingBoxCount}, tris={geom.TriangleCount}, verts={geom.Vertices.Length}");

            // Validate every emitted box's vertex/index topology and outward CW winding.
            for (int b = 0; b < geom.BuildingBoxCount; b++)
            {
                int vBase = b * 8;
                int iBase = b * 36;
                Vector3 center = Vector3.Zero;
                for (int v = 0; v < 8; v++)
                {
                    Vector3 p = geom.Vertices[vBase + v];
                    Assert.True(float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z));
                    center += p;
                }
                center *= 0.125f;

                for (int t = 0; t < 12; t++)
                {
                    int i0 = geom.Indices[iBase + t * 3 + 0];
                    int i1 = geom.Indices[iBase + t * 3 + 1];
                    int i2 = geom.Indices[iBase + t * 3 + 2];
                    Assert.InRange(i0, vBase, vBase + 7);
                    Assert.InRange(i1, vBase, vBase + 7);
                    Assert.InRange(i2, vBase, vBase + 7);

                    Vector3 p0 = geom.Vertices[i0];
                    Vector3 p1 = geom.Vertices[i1];
                    Vector3 p2 = geom.Vertices[i2];
                    Vector3 inwardCross = Vector3.Cross(p1 - p0, p2 - p0);
                    Vector3 toCenter = center - p0;
                    Assert.True(Vector3.Dot(inwardCross, toCenter) > 0f,
                        $"Expected CW outward-facing triangle winding in tile ({tx},{tz}) box {b} tri {t}");
                }
            }

            IReadOnlyList<int> bldgIds = catalog.GetBuildingIdsForTile(tx, tz);
            int checkedQualifying = 0;
            for (int i = 0; i < bldgIds.Count; i++)
            {
                ushort bid = (ushort)bldgIds[i];
                if (replacedBids.Contains(bid))
                {
                    continue;
                }
                CgaBuildingMeta bldg = catalog.Buildings[bid];
                if (!SionTileOccluderBuilder.TryComputeConservativeBuildingBox(catalog, in bldg, out ConservativeOccluderBox box))
                {
                    continue;
                }

                checkedQualifying++;
                Assert.True(box.FullWidthM >= SionTileOccluderBuilder.MinBoxSpanMeters);
                Assert.True(box.FullDepthM >= SionTileOccluderBuilder.MinBoxSpanMeters);
                Assert.True(box.HeightM >= SionTileOccluderBuilder.MinBoxSpanMeters);
                Assert.True(box.MinY >= bldg.BoundsMin.Y + 0.30f);
                Assert.True(box.MaxY <= bldg.BoundsMax.Y - 0.30f);

                Assert.True(
                    SionTileOccluderBuilder.ValidateBoxAgainstSolidCaps(
                        catalog, bid, in box, out float minClearanceM, out float minLocalCapY),
                    $"Building {bid} box failed 5x5 solid cap coverage audit.");
                Assert.True(minClearanceM >= 0.40f,
                    $"Building {bid} horizontal corner clearance {minClearanceM:F3}m < 0.40m.");
                Assert.True(box.MaxY <= minLocalCapY - 0.30f,
                    $"Building {bid} box.MaxY={box.MaxY:F2} exceeds minLocalCapY-0.30={minLocalCapY - 0.30f:F2}.");

                for (int su = -1; su <= 1; su += 2)
                {
                    for (int sv = -1; sv <= 1; sv += 2)
                    {
                        Vector2 pt = box.GetCornerXz(su, sv);
                        Assert.True(pt.X >= bldg.BoundsMin.X + 0.40f && pt.X <= bldg.BoundsMax.X - 0.40f);
                        Assert.True(pt.Y >= bldg.BoundsMin.Z + 0.40f && pt.Y <= bldg.BoundsMax.Z - 0.40f);
                    }
                }
            }

            Assert.Equal(geom.BuildingBoxCount, checkedQualifying);
        }

        // Report Sion center 3x3 tiles (6..8, 6..8) occluder triangle counts.
        int centerBoxes = 0;
        int centerTris = 0;
        for (int tz = 6; tz <= 8; tz++)
        {
            for (int tx = 6; tx <= 8; tx++)
            {
                TileOccluderGeometry g = SionTileOccluderBuilder.BuildTileOccluder(catalog, tx, tz);
                centerBoxes += g.BuildingBoxCount;
                centerTris += g.TriangleCount;
                _output.WriteLine($"Center tile ({tx},{tz}): boxes={g.BuildingBoxCount}, tris={g.TriangleCount}");
            }
        }
        Assert.True(centerBoxes > 0 && centerTris > 0);
    }

    [Fact]
    public void WholeCityAudit_All256TilesHaveZeroCapOvershootAndZeroOutsideCorners_AndSkipBleachers()
    {
        SionMapData sion = SionMapLoader.Load();
        SionCityCatalog catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);
        IReadOnlySet<int> replacedBids = SionKitCatalog.GetReplacedLandmarkBids();

        // Open-air stadium bleachers, hero shell structures, Perron canopies, and unenclosed Plinth/FloorSlab
        // overhangs (e.g. bid=1317) must emit 0 occluders.
        foreach (ushort excludedBid in new ushort[] { 371, 250, 1317, 2327, 2328 })
        {
            CgaBuildingMeta ex = catalog.Buildings[excludedBid];
            Assert.False(
                SionTileOccluderBuilder.TryComputeConservativeBuildingBox(catalog, in ex, out _),
                $"Expected 0 occluder for excluded/unenclosed structure bid={excludedBid} ('{ex.Name}').");
        }

        int totalBoxes = 0;
        int totalTris = 0;
        int activeTiles = 0;
        int overshootViolations = 0;
        int capMissViolations = 0;
        int clearanceViolations = 0;
        int wallEnclosureViolations = 0;

        for (int tz = 0; tz < SionCityCatalog.TileGrid; tz++)
        {
            for (int tx = 0; tx < SionCityCatalog.TileGrid; tx++)
            {
                TileOccluderGeometry geom = SionTileOccluderBuilder.BuildTileOccluder(catalog, tx, tz);
                if (geom.BuildingBoxCount > 0)
                {
                    activeTiles++;
                    totalBoxes += geom.BuildingBoxCount;
                    totalTris += geom.TriangleCount;
                }

                IReadOnlyList<int> ids = catalog.GetBuildingIdsForTile(tx, tz);
                int tileBoxCount = 0;
                for (int i = 0; i < ids.Count; i++)
                {
                    ushort bid = (ushort)ids[i];
                    if (replacedBids.Contains(bid))
                    {
                        continue;
                    }
                    CgaBuildingMeta bldg = catalog.Buildings[bid];
                    if (!SionTileOccluderBuilder.TryComputeConservativeBuildingBox(catalog, in bldg, out ConservativeOccluderBox box))
                    {
                        continue;
                    }
                    tileBoxCount++;

                    if (!SionTileOccluderBuilder.ValidateBoxAgainstSolidCaps(
                        catalog, bid, in box, out float minClearanceM, out float minLocalCapY))
                    {
                        capMissViolations++;
                        _output.WriteLine($"CAP_MISS bid={bid} tile=({tx},{tz}) name='{bldg.Name}'");
                        continue;
                    }

                    if (box.MaxY > minLocalCapY + 0.05f || box.MaxY > minLocalCapY - 0.30f)
                    {
                        overshootViolations++;
                        _output.WriteLine($"CAP_OVERSHOOT bid={bid} tile=({tx},{tz}) boxMaxY={box.MaxY:F2} minLocalCapY={minLocalCapY:F2}");
                    }

                    if (minClearanceM < 0.40f)
                    {
                        clearanceViolations++;
                        _output.WriteLine($"CLEARANCE_FAIL bid={bid} tile=({tx},{tz}) clearance={minClearanceM:F3}");
                    }

                    var bZones = catalog.GetZonesForBuilding(bid);
                    bool hasWb = false;
                    for (int zi = 0; zi < bZones.Length; zi++)
                    {
                        if (bZones[zi].Kind == CgaZoneKind.WallBay && !bZones[zi].IsOverpassDeck && !bZones[zi].IsElevatedSpan)
                        {
                            hasWb = true;
                            break;
                        }
                    }
                    if (hasWb && !SionTileOccluderBuilder.ValidateBoxAgainstWallBayEnclosure(
                        catalog, bid, in box, out float wallClearM, out float vGapM))
                    {
                        wallEnclosureViolations++;
                        _output.WriteLine($"WALL_ENCLOSURE_FAIL bid={bid} tile=({tx},{tz}) wallClear={wallClearM:F3} vGap={vGapM:F2}");
                    }
                }

                Assert.Equal(geom.BuildingBoxCount, tileBoxCount);
            }
        }

        // Verify sloped/stepped hillside buildings (bid=985, bid=135) stay strictly below local downhill caps.
        foreach (ushort slopedBid in new ushort[] { 985, 135 })
        {
            CgaBuildingMeta sb = catalog.Buildings[slopedBid];
            if (SionTileOccluderBuilder.TryComputeConservativeBuildingBox(catalog, in sb, out ConservativeOccluderBox sBox))
            {
                Assert.True(SionTileOccluderBuilder.ValidateBoxAgainstSolidCaps(
                    catalog, slopedBid, in sBox, out float sc, out float sMinCapY));
                Assert.True(sc >= 0.40f);
                Assert.True(sBox.MaxY <= sMinCapY - 0.30f,
                    $"Sloped bid={slopedBid} boxMaxY={sBox.MaxY:F2} > sMinCapY-0.30={sMinCapY - 0.30f:F2}");
                _output.WriteLine($"Sloped bid={slopedBid}: box=[{sBox.MinY:F2}..{sBox.MaxY:F2}], minLocalCapY={sMinCapY:F2}, clearance={sc:F2}m");
            }
        }

        _output.WriteLine($"Citywide audit: activeTiles={activeTiles}/256, totalBoxes={totalBoxes}, totalTris={totalTris}, capMiss={capMissViolations}, overshoot={overshootViolations}, clearanceFail={clearanceViolations}, wallEnclosureFail={wallEnclosureViolations}");
        Assert.True(totalBoxes > 500, $"Expected >500 citywide occluder boxes, got {totalBoxes}");
        Assert.Equal(0, capMissViolations);
        Assert.Equal(0, overshootViolations);
        Assert.Equal(0, clearanceViolations);
        Assert.Equal(0, wallEnclosureViolations);
    }

    [Fact]
    public void ReplacedHeroCastles_AndTinyBuildings_EmitZeroOccluders()
    {
        SionMapData sion = SionMapLoader.Load();
        SionCityCatalog catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);
        IReadOnlySet<int> replacedBids = SionKitCatalog.GetReplacedLandmarkBids();

        foreach (int landmarkBid in new[] { 451, 1370 })
        {
            Assert.Contains(landmarkBid, replacedBids);
            CgaBuildingMeta bm = catalog.Buildings[landmarkBid];

            var excludeAllExceptLandmark = new HashSet<int>();
            IReadOnlyList<int> tileIds = catalog.GetBuildingIdsForTile(bm.Tx, bm.Tz);
            for (int i = 0; i < tileIds.Count; i++)
            {
                int id = tileIds[i];
                if (id != landmarkBid)
                {
                    excludeAllExceptLandmark.Add(id);
                }
            }

            var combinedExcluded = new HashSet<int>(excludeAllExceptLandmark);
            foreach (int r in replacedBids)
            {
                combinedExcluded.Add(r);
            }
            TileOccluderGeometry onlyLandmarkDefault = SionTileOccluderBuilder.BuildTileOccluder(
                catalog, bm.Tx, bm.Tz, destruction: null, replacedLandmarkBids: combinedExcluded);
            Assert.Equal(0, onlyLandmarkDefault.TriangleCount);
            Assert.Equal(0, onlyLandmarkDefault.BuildingBoxCount);
        }

        int checkedTiny = 0;
        for (int i = 0; i < catalog.Buildings.Count; i++)
        {
            CgaBuildingMeta b = catalog.Buildings[i];
            float w = b.BoundsMax.X - b.BoundsMin.X;
            float d = b.BoundsMax.Z - b.BoundsMin.Z;
            float h = b.BoundsMax.Y - b.BoundsMin.Y;
            if (w * d < SionTileOccluderBuilder.MinFootprintAreaSqM || h < SionTileOccluderBuilder.MinHeightMeters)
            {
                checkedTiny++;
                Assert.False(
                    SionTileOccluderBuilder.TryComputeConservativeBuildingBox(catalog, in b, out _),
                    $"Tiny building {b.BuildingId} ({w:F1}x{d:F1}x{h:F1}m) must not emit an occluder box.");
            }
        }
        Assert.True(checkedTiny > 0, "Expected tiny buildings in Sion catalog to verify size threshold.");
    }

    [Fact]
    public void DamagedCollapsedOrBreachedBuilding_ImmediatelyDropsItsOccluder()
    {
        SionMapData sion = SionMapLoader.Load();
        SionCityCatalog catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);
        IReadOnlySet<int> replacedBids = SionKitCatalog.GetReplacedLandmarkBids();

        ushort targetBid = 0;
        bool found = false;
        foreach ((int tx, int tz) in new[] { (7, 6), (6, 6) })
        {
            IReadOnlyList<int> ids = catalog.GetBuildingIdsForTile(tx, tz);
            for (int i = 0; i < ids.Count; i++)
            {
                ushort bid = (ushort)ids[i];
                if (replacedBids.Contains(bid))
                {
                    continue;
                }
                CgaBuildingMeta bm = catalog.Buildings[bid];
                if (SionTileOccluderBuilder.TryComputeConservativeBuildingBox(catalog, in bm, out _))
                {
                    targetBid = bid;
                    found = true;
                    break;
                }
            }
            if (found) break;
        }
        Assert.True(found, "Expected a qualifying occluder building in Old Town (7,6)/(6,6)");

        CgaBuildingMeta target = catalog.Buildings[targetBid];
        var destruction = new SionCityDestructionState(catalog);

        var isolateTarget = new HashSet<int>(replacedBids);
        IReadOnlyList<int> tileBldgs = catalog.GetBuildingIdsForTile(target.Tx, target.Tz);
        for (int i = 0; i < tileBldgs.Count; i++)
        {
            if (tileBldgs[i] != targetBid)
            {
                isolateTarget.Add(tileBldgs[i]);
            }
        }

        TileOccluderGeometry intactFullTile = SionTileOccluderBuilder.BuildTileOccluder(catalog, target.Tx, target.Tz, destruction);
        TileOccluderGeometry intactSingle = SionTileOccluderBuilder.BuildTileOccluder(catalog, target.Tx, target.Tz, destruction, isolateTarget);
        Assert.Equal(1, intactSingle.BuildingBoxCount);
        Assert.Equal(12, intactSingle.TriangleCount);

        // 1. Zone damage (non-collapsed): immediately drops the building's 12 occluder tris.
        Assert.True(destruction.ApplyFractureState(targetBid, collapsedMask: 0UL, damagedMask: 1UL));
        Assert.True(destruction.HasAnyDamage(targetBid));
        TileOccluderGeometry damagedSingle = SionTileOccluderBuilder.BuildTileOccluder(catalog, target.Tx, target.Tz, destruction, isolateTarget);
        TileOccluderGeometry damagedFullTile = SionTileOccluderBuilder.BuildTileOccluder(catalog, target.Tx, target.Tz, destruction);
        Assert.Equal(0, damagedSingle.TriangleCount);
        Assert.Equal(intactFullTile.BuildingBoxCount - 1, damagedFullTile.BuildingBoxCount);
        Assert.Equal(intactFullTile.TriangleCount - 12, damagedFullTile.TriangleCount);

        // 2. Zone collapse: remains 0 occluder tris.
        Assert.True(destruction.ApplyFractureState(targetBid, collapsedMask: 1UL, damagedMask: 1UL));
        TileOccluderGeometry collapsedSingle = SionTileOccluderBuilder.BuildTileOccluder(catalog, target.Tx, target.Tz, destruction, isolateTarget);
        Assert.Equal(0, collapsedSingle.TriangleCount);

        // 3. RepairAll restores the intact occluder, and a decomposed wall cell breach alone also drops it to 0 tris.
        destruction.RepairAll();
        TileOccluderGeometry repairedSingle = SionTileOccluderBuilder.BuildTileOccluder(catalog, target.Tx, target.Tz, destruction, isolateTarget);
        Assert.Equal(12, repairedSingle.TriangleCount);

        var cellKey = new WallCellKey(targetBid, 0, 0, 0, 0);
        Assert.True(destruction.ApplyWallCellMissingMask(in cellKey, 1UL, 0UL));
        Assert.True(destruction.HasAnyDamage(targetBid));
        TileOccluderGeometry breachedSingle = SionTileOccluderBuilder.BuildTileOccluder(catalog, target.Tx, target.Tz, destruction, isolateTarget);
        Assert.Equal(0, breachedSingle.TriangleCount);
    }
}
