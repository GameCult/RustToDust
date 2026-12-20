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
                    // CW winding when viewed from outside: (p1 - p0) x (p2 - p0) points inward toward center.
                    Vector3 inwardCross = Vector3.Cross(p1 - p0, p2 - p0);
                    Vector3 toCenter = center - p0;
                    Assert.True(Vector3.Dot(inwardCross, toCenter) > 0f,
                        $"Expected CW outward-facing triangle winding in tile ({tx},{tz}) box {b} tri {t}");
                }
            }

            // Verify every qualifying building's conservative box is strictly inside its footprint polygon
            // and bounds with >= 0.40 m horizontal inset from exterior walls.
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

                Vector2[] corners =
                {
                    box.GetCornerXz(-1f, -1f),
                    box.GetCornerXz(+1f, -1f),
                    box.GetCornerXz(+1f, +1f),
                    box.GetCornerXz(-1f, +1f),
                };

                for (int c = 0; c < corners.Length; c++)
                {
                    Vector2 pt = corners[c];
                    Assert.True(pt.X >= bldg.BoundsMin.X + 0.40f && pt.X <= bldg.BoundsMax.X - 0.40f,
                        $"Building {bid} corner {c} X={pt.X:F2} not inset >=0.40m in [{bldg.BoundsMin.X:F2}..{bldg.BoundsMax.X:F2}]");
                    Assert.True(pt.Y >= bldg.BoundsMin.Z + 0.40f && pt.Y <= bldg.BoundsMax.Z - 0.40f,
                        $"Building {bid} corner {c} Z={pt.Y:F2} not inset >=0.40m in [{bldg.BoundsMin.Z:F2}..{bldg.BoundsMax.Z:F2}]");
                    Assert.True(SionTileOccluderBuilder.IsPointStrictlyInsideSolidCap(catalog, bid, pt.X, pt.Y, box.MaxY, out float edgeDist),
                        $"Building {bid} corner {c} ({pt.X:F2},{pt.Y:F2}) outside solid cap polygon.");
                    Assert.True(edgeDist >= 0.40f,
                        $"Building {bid} corner {c} clearance {edgeDist:F3}m < 0.40m.");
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

        // Tiny buildings (< 25 m^2 footprint or < 5.0 m height) must emit 0 occluders.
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

        // Pick a qualifying building in tile (7,6) or (6,6).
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

        // Isolate targetBid via replacedLandmarkBids filter to prove targetBid itself drops from 12 tris -> 0 tris.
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
