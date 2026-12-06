using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using RustToDust.Core;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class SionCityCatalogTests
    {
        [Fact]
        public void SionCityCatalog_LoadsAll2319BuildingsAndValidatesSupportDags()
        {
            var sion = SionMapLoader.Load();
            var catalog = sion.CityCatalog;
            Assert.NotNull(catalog);
            Assert.StartsWith("rcga:", catalog!.AssetFingerprint, StringComparison.Ordinal);
            Assert.Equal(2319, catalog.Buildings.Count);
            Assert.True(catalog.Zones.Count >= 2319, $"Expected >= 2319 total zones, got {catalog.Zones.Count}");

            bool foundValere = false;
            var microZoneCounts = new int[7];
            int multiZoneBuildings = 0;

            for (int i = 0; i < catalog.Buildings.Count; i++)
            {
                var b = catalog.Buildings[i];
                Assert.Equal(i, b.BuildingId);
                Assert.InRange(b.Tx, 0, SionCityCatalog.TileGrid - 1);
                Assert.InRange(b.Tz, 0, SionCityCatalog.TileGrid - 1);
                Assert.InRange(b.ZoneCount, 1, 64);
                Assert.NotEqual(0UL, b.GroundAnchoredMask);
                Assert.True(b.RoofY >= b.GroundY, $"Building {b.BuildingId} invalid Y span [{b.GroundY}, {b.RoofY}]");

                microZoneCounts[(int)b.MicroZone]++;
                if (b.ZoneCount > 1)
                {
                    multiZoneBuildings++;
                }

                if (b.Name.Contains("Val", StringComparison.OrdinalIgnoreCase))
                {
                    foundValere = true;
                    Assert.Equal(CgaMicroZone.Fortress, b.MicroZone);
                    Assert.Equal(CgaArchStyle.Fortress, b.ArchStyle);
                }

                bool valid = catalog.ValidateSupportDag(b.BuildingId, out bool hasCycle, out bool allReachGround);
                Assert.False(hasCycle, $"Building {b.BuildingId} ({b.Name}) has a SupportMask cycle");
                Assert.True(allReachGround, $"Building {b.BuildingId} ({b.Name}) has an unreachable above-ground zone");
                Assert.True(valid);

                // Destroying all ground-anchored zones must cascade collapse to every zone in the building
                ulong allMask = b.ZoneCount == 64 ? ulong.MaxValue : ((1UL << b.ZoneCount) - 1UL);
                ulong cascaded = catalog.ComputeUnsupportedCollapsedMask(b.BuildingId, b.GroundAnchoredMask);
                Assert.Equal(allMask, cascaded);
            }

            Assert.True(foundValere, "Expected Valère fortress building in CGA catalog");
            Assert.True(multiZoneBuildings > 2000, $"Expected > 2000 multi-zone buildings, got {multiZoneBuildings}");
            Assert.True(microZoneCounts[(int)CgaMicroZone.OldTown] > 50, "Expected OldTown buildings");
            Assert.True(microZoneCounts[(int)CgaMicroZone.Ronquoz] > 50, "Expected Ronquoz/Industrial buildings");
            Assert.True(microZoneCounts[(int)CgaMicroZone.Fortress] >= 10, "Expected Fortress buildings");
        }

        [Fact]
        public void SionCityCatalog_RcgaTilesDecodeExactFiniteVerticesAndNormals()
        {
            var sion = SionMapLoader.Load();
            var catalog = sion.CityCatalog!;
            Assert.NotNull(catalog);

            int nonEmptyTiles = 0;
            int totalDecodedRenderVerts = 0;
            int totalDecodedColTris = 0;

            for (int tz = 0; tz < SionCityCatalog.TileGrid; tz++)
            {
                for (int tx = 0; tx < SionCityCatalog.TileGrid; tx++)
                {
                    var bldgIds = catalog.GetBuildingIdsForTile(tx, tz);
                    if (bldgIds.Count == 0)
                    {
                        Assert.False(catalog.TryGetTileGeometry(tx, tz, out _));
                        continue;
                    }

                    nonEmptyTiles++;
                    Assert.True(catalog.TryGetTileGeometry(tx, tz, out var tile));
                    Assert.NotNull(tile);
                    Assert.Equal(bldgIds.Count, tile!.Buildings.Length);

                    for (int bi = 0; bi < tile.Buildings.Length; bi++)
                    {
                        ref readonly var bh = ref tile.Buildings[bi];
                        var meta = catalog.Buildings[bh.BuildingId];
                        Assert.Equal(meta.ZoneCount, bh.ZoneCount);

                        for (int z = 0; z < bh.ZoneCount; z++)
                        {
                            ref readonly var sl = ref tile.Slices[bh.FirstZoneSliceIndex + z];
                            Assert.True(sl.RenderVertCount >= 4);
                            Assert.True(sl.RenderIndexCount >= 12 && sl.RenderIndexCount % 3 == 0);
                            Assert.True(sl.ColVertCount >= 4);
                            Assert.True(sl.ColIndexCount >= 12 && sl.ColIndexCount % 3 == 0);

                            totalDecodedRenderVerts += sl.RenderVertCount;
                            totalDecodedColTris += sl.ColIndexCount / 3;

                            for (int vi = 0; vi < sl.RenderVertCount; vi++)
                            {
                                var dv = tile.DecodeVertex(in bh, in tile.Vertices[sl.RenderVertOffset + vi]);
                                Assert.True(float.IsFinite(dv.Position.X) && float.IsFinite(dv.Position.Y) && float.IsFinite(dv.Position.Z));
                                Assert.True(float.IsFinite(dv.Normal.X) && float.IsFinite(dv.Normal.Y) && float.IsFinite(dv.Normal.Z));
                                Assert.InRange(dv.Normal.Length(), 0.96f, 1.04f);
                                Assert.Equal((byte)z, dv.ZoneIndex);
                                Assert.Equal(bh.LocalSlot, dv.BldgLocalSlot);

                                // Decoded vertex must lie inside building bounds (within quantization tolerance)
                                Assert.InRange(dv.Position.X, meta.BoundsMin.X - 0.15f, meta.BoundsMax.X + 0.15f);
                                Assert.InRange(dv.Position.Y, meta.BoundsMin.Y - 0.15f, meta.BoundsMax.Y + 0.15f);
                                Assert.InRange(dv.Position.Z, meta.BoundsMin.Z - 0.15f, meta.BoundsMax.Z + 0.15f);
                            }

                            for (int ii = 0; ii < sl.RenderIndexCount; ii++)
                            {
                                Assert.True(tile.Indices[sl.RenderIndexOffset + ii] < sl.RenderVertCount);
                            }
                            for (int ii = 0; ii < sl.ColIndexCount; ii++)
                            {
                                Assert.True(tile.Indices[sl.ColIndexOffset + ii] < sl.ColVertCount);
                            }
                        }
                    }
                }
            }

            Assert.InRange(nonEmptyTiles, 60, 256);
            Assert.True(totalDecodedRenderVerts > 50_000);
            Assert.True(totalDecodedColTris > 50_000);
        }

        [Fact]
        public void SionCityCatalog_BuildTileCollisionMeshOmitsCollapsedZonesWhilePreservingNeighbors()
        {
            var sion = SionMapLoader.Load();
            var catalog = sion.CityCatalog!;
            Assert.NotNull(catalog);

            // Pick a dense OldTown multi-zone building tile
            var target = catalog.Buildings.First(b => b.MicroZone == CgaMicroZone.OldTown && b.ZoneCount >= 8);
            var vertsFull = new List<Vector3>();
            var indicesFull = new List<int>();
            catalog.BuildTileCollisionMesh(target.Tx, target.Tz, null, vertsFull, indicesFull);
            Assert.True(vertsFull.Count > 0 && indicesFull.Count > 0 && indicesFull.Count % 3 == 0);

            // Find a ground-story WallBay zone in target building and compute cascade collapse
            var zones = catalog.GetZonesForBuilding(target.BuildingId);
            int wallBayIdx = -1;
            for (int z = 0; z < zones.Length; z++)
            {
                if (zones[z].Kind == CgaZoneKind.WallBay)
                {
                    wallBayIdx = z;
                    break;
                }
            }
            Assert.True(wallBayIdx >= 0);

            ulong collapsedMask = catalog.ComputeUnsupportedCollapsedMask(target.BuildingId, 1UL << wallBayIdx);
            Assert.NotEqual(0UL, collapsedMask & (1UL << wallBayIdx));
            // Plinth (zone 0) and InteriorCore must remain intact!
            Assert.Equal(0UL, collapsedMask & target.GroundAnchoredMask);

            var vertsDamaged = new List<Vector3>();
            var indicesDamaged = new List<int>();
            catalog.BuildTileCollisionMesh(
                target.Tx,
                target.Tz,
                bid => bid == target.BuildingId ? collapsedMask : 0UL,
                vertsDamaged,
                indicesDamaged);

            Assert.True(indicesDamaged.Count > 0, "Neighboring bays & plinth must remain intact");
            Assert.True(indicesDamaged.Count < indicesFull.Count, "Collapsed zone triangles must be omitted");

            // Collapsing every building in the tile produces an empty collision mesh cleanly
            var vertsEmpty = new List<Vector3>();
            var indicesEmpty = new List<int>();
            catalog.BuildTileCollisionMesh(target.Tx, target.Tz, _ => ulong.MaxValue, vertsEmpty, indicesEmpty);
            Assert.Empty(vertsEmpty);
            Assert.Empty(indicesEmpty);
        }

        [Fact]
        public void SionCityCatalog_CombinedRcgaAndLod2SizeWithin16MiBBudget()
        {
            var sion = SionMapLoader.Load();
            string tilesDir = Path.Combine(sion.DirectoryPath, "tiles");
            long rcgaBytes = Directory.EnumerateFiles(tilesDir, "city_*.rcga").Sum(p => new FileInfo(p).Length);
            long lod2Bytes = Directory.EnumerateFiles(tilesDir, "city_lod2_*.glb").Sum(p => new FileInfo(p).Length);
            long combined = rcgaBytes + lod2Bytes;

            Assert.True(rcgaBytes > 0, "Expected city_*.rcga files");
            Assert.True(lod2Bytes > 0, "Expected city_lod2_*.glb files");
            Assert.True(combined <= 16L * 1024L * 1024L,
                $"Combined city_*.rcga ({rcgaBytes:N0} B) + city_lod2_*.glb ({lod2Bytes:N0} B) = {combined:N0} B exceeds 16 MiB");
        }
    }
}
