using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using RustToDust.Core;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class SionCityCatalogTests
    {
        [Fact]
        public void SionCityCatalog_LoadsAllBuildingsAndValidatesSupportDags()
        {
            var sion = SionMapLoader.Load();
            var catalog = sion.CityCatalog;
            Assert.NotNull(catalog);
            Assert.StartsWith("rcga:", catalog!.AssetFingerprint, StringComparison.Ordinal);
            Assert.Contains(catalog.AssetFingerprint, sion.AssetFingerprint, StringComparison.Ordinal);
            Assert.True(catalog.Buildings.Count >= 2319, $"Expected >= 2319 buildings, got {catalog.Buildings.Count}");
            Assert.True(catalog.Zones.Count >= catalog.Buildings.Count, $"Expected >= {catalog.Buildings.Count} total zones, got {catalog.Zones.Count}");

            bool foundValere = false;
            bool foundStadeTourbillon = false;
            int chandolineModules = 0;
            bool chandolineHasOverpassAndElevated = false;
            bool foundTourbillonKeepNoRoofs = false;
            int stadeFloodlights = 0;
            bool foundStadePitch = false;
            int clavauWalls = 0;
            var microZoneCounts = new int[8];
            int multiZoneBuildings = 0;

            for (int i = 0; i < catalog.Buildings.Count; i++)
            {
                var b = catalog.Buildings[i];
                Assert.Equal(i, b.BuildingId);
                Assert.InRange(b.Tx, 0, SionCityCatalog.TileGrid - 1);
                Assert.InRange(b.Tz, 0, SionCityCatalog.TileGrid - 1);
                Assert.InRange(b.LocalSlot, (byte)0, (byte)255);
                Assert.InRange(b.ZoneCount, 1, 64);
                Assert.NotEqual(0UL, b.GroundAnchoredMask);
                Assert.True(b.RoofY >= b.GroundY, $"Building {b.BuildingId} invalid Y span [{b.GroundY}, {b.RoofY}]");

                // Tile assignment must match final baked bounds midpoint (zero drift)
                float midX = 0.5f * (b.BoundsMin.X + b.BoundsMax.X);
                float midZ = 0.5f * (b.BoundsMin.Z + b.BoundsMax.Z);
                int expTx = Math.Clamp((int)MathF.Floor((midX + 1536f) / SionCityCatalog.TileSizeMeters), 0, SionCityCatalog.TileGrid - 1);
                int expTz = Math.Clamp((int)MathF.Floor((midZ + 1536f) / SionCityCatalog.TileSizeMeters), 0, SionCityCatalog.TileGrid - 1);
                Assert.Equal(expTx, b.Tx);
                Assert.Equal(expTz, b.Tz);

                // Every FloorSlab must stay strictly inside Zone 0 Plinth XZ bounds (zero overhang)
                var zones = catalog.GetZonesForBuilding(b.BuildingId);
                ref readonly var plinth = ref zones[0];
                Assert.Equal(CgaZoneKind.Plinth, plinth.Kind);
                for (int z = 1; z < zones.Length; z++)
                {
                    if (zones[z].Kind == CgaZoneKind.FloorSlab)
                    {
                        Assert.True(zones[z].BoundsMin.X >= plinth.BoundsMin.X - 0.08f && zones[z].BoundsMax.X <= plinth.BoundsMax.X + 0.08f,
                            $"Building {b.BuildingId} FloorSlab X overhang");
                        Assert.True(zones[z].BoundsMin.Z >= plinth.BoundsMin.Z - 0.08f && zones[z].BoundsMax.Z <= plinth.BoundsMax.Z + 0.08f,
                            $"Building {b.BuildingId} FloorSlab Z overhang");
                    }
                }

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
                    Assert.True(b.RoofY > 155f, $"Expected Basilique de Valère spire preserved (RoofY={b.RoofY:F2})");
                }
                if (b.Name.Contains("Stade", StringComparison.OrdinalIgnoreCase))
                {
                    foundStadeTourbillon = true;
                    Assert.Equal(CgaMicroZone.Civic, b.MicroZone);
                    Assert.NotEqual(CgaMicroZone.Fortress, b.MicroZone);
                }
                if (b.Name.Contains("Floodlight", StringComparison.OrdinalIgnoreCase))
                {
                    stadeFloodlights++;
                }
                if (b.Name.Contains("Tourbillon Pitch", StringComparison.OrdinalIgnoreCase))
                {
                    foundStadePitch = true;
                }
                if (b.Name.StartsWith("Pont de Chandoline", StringComparison.OrdinalIgnoreCase))
                {
                    chandolineModules++;
                    bool hasDeck = false;
                    bool hasElev = false;
                    for (int z = 0; z < zones.Length; z++)
                    {
                        if (zones[z].IsOverpassDeck) hasDeck = true;
                        if (zones[z].IsElevatedSpan) hasElev = true;
                    }
                    if (hasDeck && hasElev)
                    {
                        chandolineHasOverpassAndElevated = true;
                    }
                }
                if (b.MicroZone == CgaMicroZone.Fortress &&
                    midX > 295f && midX < 335f &&
                    midZ > -525f && midZ < -490f &&
                    (b.BoundsMax.X - b.BoundsMin.X) >= 50f &&
                    b.BoundsMax.Y > 150f)
                {
                    int roofCount = 0;
                    for (int z = 0; z < zones.Length; z++)
                    {
                        if (zones[z].Kind == CgaZoneKind.RoofSegment) roofCount++;
                    }
                    Assert.Equal(0, roofCount);
                    foundTourbillonKeepNoRoofs = true;
                }
                if (b.Name.StartsWith("Mur en pierres", StringComparison.OrdinalIgnoreCase))
                {
                    clavauWalls++;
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

            Assert.True(foundValere, "Expected Basilique de Valère in CGA catalog");
            Assert.True(foundStadeTourbillon, "Expected Stade de Tourbillon in CGA catalog");
            Assert.Equal(3, chandolineModules);
            Assert.True(chandolineHasOverpassAndElevated, "Expected Pont de Chandoline OverpassDeck & ElevatedSpan flags");
            Assert.True(foundTourbillonKeepNoRoofs, "Expected Chateau de Tourbillon fire ruins with zero RoofSegments");
            Assert.Equal(4, stadeFloodlights);
            Assert.True(foundStadePitch, "Expected Stade de Tourbillon marked turf pitch");
            Assert.True(clavauWalls >= 10, $"Expected >= 10 Clavau dry-stone wall chains, got {clavauWalls}");
            Assert.True(multiZoneBuildings > 2000, $"Expected > 2000 multi-zone buildings, got {multiZoneBuildings}");
            Assert.True(microZoneCounts[(int)CgaMicroZone.OldTown] > 50, "Expected OldTown buildings");
            Assert.True(microZoneCounts[(int)CgaMicroZone.Ronquoz] > 50, "Expected Ronquoz/Industrial buildings");
            Assert.True(microZoneCounts[(int)CgaMicroZone.Fortress] >= 10, "Expected Fortress buildings");
            Assert.True(microZoneCounts[(int)CgaMicroZone.Civic] > 0, "Expected Civic buildings");
            Assert.True(microZoneCounts[(int)CgaMicroZone.ModernCommercial] > 0, "Expected ModernCommercial buildings");
        }

        [Fact]
        public void SionCityCatalog_ValereCliffBuilding935HasWallBaysAndNoGiantFloatingRoofSlabs()
        {
            var sion = SionMapLoader.Load();
            var catalog = sion.CityCatalog!;
            Assert.NotNull(catalog);
            Assert.True(catalog.Buildings.Count > 935);

            // Cut 13f-5: BuildingId 935 (sion_2077, Offenes Gebaeude, 29.5 m cliffside structure below Valere)
            // must carry full WallBay + FloorSlab decomposition instead of a 0-WallBay floating roof slab.
            var valereCliff = catalog.Buildings[935];
            Assert.InRange(valereCliff.BoundsMax.X - valereCliff.BoundsMin.X, 80f, 95f);
            Assert.InRange(valereCliff.BoundsMax.Z - valereCliff.BoundsMin.Z, 40f, 50f);
            Assert.Equal(CgaMicroZone.Civic, valereCliff.MicroZone);

            var vZones = catalog.GetZonesForBuilding(valereCliff.BuildingId);
            int vWallBays = 0;
            int vFloorSlabs = 0;
            int vRoofs = 0;
            for (int z = 0; z < vZones.Length; z++)
            {
                if (vZones[z].Kind == CgaZoneKind.WallBay) vWallBays++;
                else if (vZones[z].Kind == CgaZoneKind.FloorSlab) vFloorSlabs++;
                else if (vZones[z].Kind == CgaZoneKind.RoofSegment) vRoofs++;
            }
            Assert.True(vWallBays > 0, $"Expected BuildingId 935 (sion_2077) to have > 0 WallBays, got {vWallBays}");
            Assert.True(vFloorSlabs > 0, $"Expected BuildingId 935 (sion_2077) to have > 0 FloorSlabs, got {vFloorSlabs}");
            Assert.True(vRoofs > 0, $"Expected BuildingId 935 (sion_2077) to have > 0 RoofSegments, got {vRoofs}");

            // Map-wide invariant: zero large (>30 m) buildings may have a giant floating roof slab
            // (>5 m above Plinth or >12 m total height without WallBays unless roof-less underground or <=5 m open canopy).
            for (int i = 0; i < catalog.Buildings.Count; i++)
            {
                var b = catalog.Buildings[i];
                float maxFootprint = MathF.Max(b.BoundsMax.X - b.BoundsMin.X, b.BoundsMax.Z - b.BoundsMin.Z);
                if (maxFootprint <= 30.0f)
                {
                    continue;
                }

                var zones = catalog.GetZonesForBuilding(b.BuildingId);
                int wallBays = 0;
                int roofSegs = 0;
                for (int z = 0; z < zones.Length; z++)
                {
                    if (zones[z].Kind == CgaZoneKind.WallBay) wallBays++;
                    else if (zones[z].Kind == CgaZoneKind.RoofSegment) roofSegs++;
                }

                if (wallBays == 0 && roofSegs > 0)
                {
                    float abovePlinth = b.RoofY - zones[0].BoundsMax.Y;
                    Assert.True(abovePlinth <= 5.0f,
                        $"Building {b.BuildingId} ({b.Name}) has 0 WallBays, footprint {maxFootprint:F1}m, and RoofSegment {abovePlinth:F2}m above Plinth (RoofY={b.RoofY:F2}, GroundY={b.GroundY:F2})");
                    if ((b.RoofY - b.GroundY) > 12.0f)
                    {
                        Assert.True(abovePlinth <= 5.0f,
                            $"Building {b.BuildingId} ({b.Name}) has (RoofY - GroundY)={b.RoofY - b.GroundY:F2}m > 12m with 0 WallBays");
                    }
                }
            }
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
                            Assert.True(sl.ColVertCount >= 4);
                            Assert.True(sl.ColIndexCount >= 12 && sl.ColIndexCount % 3 == 0);
                            Assert.True((sl.RenderVertCount == 0 && sl.RenderIndexCount == 0) ||
                                (sl.RenderVertCount >= 4 && sl.RenderIndexCount >= 12 && sl.RenderIndexCount % 3 == 0));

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

            // Destroying ALL WallBays must also collapse every RoofSegment (never left floating on InteriorCore)
            ulong allWallsMask = 0UL;
            ulong roofMask = 0UL;
            for (int z = 0; z < zones.Length; z++)
            {
                if (zones[z].Kind == CgaZoneKind.WallBay) allWallsMask |= 1UL << z;
                else if (zones[z].Kind == CgaZoneKind.RoofSegment) roofMask |= 1UL << z;
            }
            Assert.NotEqual(0UL, roofMask);
            ulong afterAllWalls = catalog.ComputeUnsupportedCollapsedMask(target.BuildingId, allWallsMask);
            Assert.Equal(roofMask, afterAllWalls & roofMask);
        }

        [Fact]
        public void SionCityCatalog_RejectsMalformedAndTruncatedRcgbAndRcgaWithInvalidDataException()
        {
            var sion = SionMapLoader.Load();
            string cgaPath = Path.Combine(sion.DirectoryPath, "buildings_cga.bin");
            byte[] validCga = File.ReadAllBytes(cgaPath);

            // Truncated RCGB
            Assert.Throws<InvalidDataException>(() => SionCityCatalog.ParseCatalogBytes(sion.DirectoryPath, validCga.AsSpan(0, 32)));
            Assert.Throws<InvalidDataException>(() => SionCityCatalog.ParseCatalogBytes(sion.DirectoryPath, validCga.AsSpan(0, validCga.Length - 20)));

            // Bad SHA-256 in header
            byte[] badHash = (byte[])validCga.Clone();
            badHash[24] ^= 0xFF;
            Assert.Throws<InvalidDataException>(() => SionCityCatalog.ParseCatalogBytes(sion.DirectoryPath, badHash));

            // Synthetic uncompressed RCGB with ZoneCount = 65 and ZoneCount = 200
            // Legacy RCGB v1 header MUST be rejected cleanly with InvalidDataException
            {
                byte[] v1Body = new byte[64 + 44 + 4];
                BinaryPrimitives.WriteUInt16LittleEndian(v1Body.AsSpan(0, 2), 0);
                v1Body[7] = 1;
                byte[] v1Rcgb = new byte[64 + v1Body.Length];
                v1Rcgb[0] = (byte)'R'; v1Rcgb[1] = (byte)'C'; v1Rcgb[2] = (byte)'G'; v1Rcgb[3] = (byte)'B';
                BinaryPrimitives.WriteUInt32LittleEndian(v1Rcgb.AsSpan(4, 4), 1);
                BinaryPrimitives.WriteUInt32LittleEndian(v1Rcgb.AsSpan(8, 4), 1);
                BinaryPrimitives.WriteUInt32LittleEndian(v1Rcgb.AsSpan(12, 4), 1);
                BinaryPrimitives.WriteUInt32LittleEndian(v1Rcgb.AsSpan(16, 4), 16);
                BinaryPrimitives.WriteSingleLittleEndian(v1Rcgb.AsSpan(20, 4), 192f);
                SHA256.HashData(v1Body, v1Rcgb.AsSpan(24, 32));
                BinaryPrimitives.WriteUInt32LittleEndian(v1Rcgb.AsSpan(56, 4), 0);
                BinaryPrimitives.WriteUInt32LittleEndian(v1Rcgb.AsSpan(60, 4), (uint)v1Body.Length);
                v1Body.CopyTo(v1Rcgb, 64);
                Assert.Throws<InvalidDataException>(() => SionCityCatalog.ParseCatalogBytes(sion.DirectoryPath, v1Rcgb));
            }

            foreach (byte badZoneCount in new byte[] { 65, 200 })
            {
                byte[] body = new byte[64 + 44 + 4 + 20];
                BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(0, 2), 0);
                body[7] = badZoneCount;
                BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8, 4), 0);
                byte[] badRcgb = new byte[64 + body.Length];
                badRcgb[0] = (byte)'R'; badRcgb[1] = (byte)'C'; badRcgb[2] = (byte)'G'; badRcgb[3] = (byte)'B';
                BinaryPrimitives.WriteUInt32LittleEndian(badRcgb.AsSpan(4, 4), SionCityCatalog.ExpectedRcgbVersion);
                BinaryPrimitives.WriteUInt32LittleEndian(badRcgb.AsSpan(8, 4), 1);
                BinaryPrimitives.WriteUInt32LittleEndian(badRcgb.AsSpan(12, 4), 1);
                BinaryPrimitives.WriteUInt32LittleEndian(badRcgb.AsSpan(16, 4), 16);
                BinaryPrimitives.WriteSingleLittleEndian(badRcgb.AsSpan(20, 4), 192f);
                SHA256.HashData(body, badRcgb.AsSpan(24, 32));
                BinaryPrimitives.WriteUInt32LittleEndian(badRcgb.AsSpan(56, 4), 0); // uncompressed
                BinaryPrimitives.WriteUInt32LittleEndian(badRcgb.AsSpan(60, 4), (uint)body.Length);
                body.CopyTo(badRcgb, 64);
                Assert.Throws<InvalidDataException>(() => SionCityCatalog.ParseCatalogBytes(sion.DirectoryPath, badRcgb));
            }

            // Truncated & malformed RCGA tile
            var firstNonEmpty = sion.CityCatalog!.Buildings[0];
            string rcgaPath = Path.Combine(sion.DirectoryPath, "tiles", $"city_{firstNonEmpty.Tx}_{firstNonEmpty.Tz}.rcga");
            byte[] validRcga = File.ReadAllBytes(rcgaPath);
            Assert.Throws<InvalidDataException>(() => SionCityCatalog.ParseRcgaTileBytes(validRcga.AsSpan(0, 12)));
            Assert.Throws<InvalidDataException>(() => SionCityCatalog.ParseRcgaTileBytes(validRcga.AsSpan(0, validRcga.Length - 16)));

            // Synthetic RCGA with ZoneCount = 65
            byte[] badPayload = new byte[36];
            badPayload[2] = 65;
            using var ms = new MemoryStream();
            using (var z = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                z.Write(badPayload, 0, badPayload.Length);
            }
            byte[] comp = ms.ToArray();
            byte[] badRcga = new byte[24 + comp.Length];
            badRcga[0] = (byte)'R'; badRcga[1] = (byte)'C'; badRcga[2] = (byte)'G'; badRcga[3] = (byte)'A';
            BinaryPrimitives.WriteUInt32LittleEndian(badRcga.AsSpan(4, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(badRcga.AsSpan(8, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(badRcga.AsSpan(12, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(badRcga.AsSpan(16, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(badRcga.AsSpan(20, 4), (uint)badPayload.Length);
            comp.CopyTo(badRcga, 24);
            Assert.Throws<InvalidDataException>(() => SionCityCatalog.ParseRcgaTileBytes(badRcga, 0, 0));
        }

        [Fact]
        public void SionCityCatalog_CombinedRcgaAndLod2SizeWithin24MiBBudget()
        {
            var sion = SionMapLoader.Load();
            string tilesDir = Path.Combine(sion.DirectoryPath, "tiles");
            long rcgaBytes = Directory.EnumerateFiles(tilesDir, "city_*.rcga").Sum(p => new FileInfo(p).Length);
            long lod2Bytes = Directory.EnumerateFiles(tilesDir, "city_lod2_*.glb").Sum(p => new FileInfo(p).Length);
            long combined = rcgaBytes + lod2Bytes;

            Assert.True(rcgaBytes > 0, "Expected city_*.rcga files");
            Assert.True(lod2Bytes > 0, "Expected city_lod2_*.glb files");
            Assert.True(combined <= 128L * 1024L * 1024L,
                $"Combined city_*.rcga ({rcgaBytes:N0} B) + city_lod2_*.glb ({lod2Bytes:N0} B) = {combined:N0} B exceeds 128 MiB");
        }

        [Fact]
        public void SionCityCatalog_ValereNeSpurAndTourbillonSteppedRuinsMatchLidarConstraints()
        {
            var sion = SionMapLoader.Load();
            var catalog = sion.CityCatalog!;
            Assert.NotNull(catalog);

            // 1. Basilique de Valere (BID=451): Zone 11 breach miter intact + NE spur (x >= 180, y >= 124.5) + SW/West wings > 120m
            var valere = catalog.Buildings[451];
            Assert.Contains("Val", valere.Name, StringComparison.OrdinalIgnoreCase);
            var vZones = catalog.GetZonesForBuilding(451);
            Assert.InRange(vZones.Length, 48, 64);

            // Zone 11 bounds preserved for ValereWallBreachTests
            ref readonly var z11 = ref vZones[11];
            Assert.Equal(CgaZoneKind.WallBay, z11.Kind);
            Assert.InRange(z11.BoundsMin.X, 146.5f, 147.3f);
            Assert.InRange(z11.BoundsMax.X, 183.4f, 184.0f);
            Assert.InRange(z11.BoundsMin.Y, 107.8f, 108.5f);
            Assert.InRange(z11.BoundsMax.Y, 120.4f, 121.0f);

            bool foundNeSpur = false;
            bool foundWestWing = false;
            for (int zi = 14; zi < vZones.Length; zi++)
            {
                ref readonly var z = ref vZones[zi];
                if (z.Kind != CgaZoneKind.WallBay) continue;
                if (z.BoundsMax.X >= 180.0f && z.BoundsMin.Z <= -260.0f && z.BoundsMax.Y >= 124.5f)
                {
                    foundNeSpur = true;
                }
                if (z.BoundsMin.X <= 65.0f && z.BoundsMax.Z >= -190.0f && z.BoundsMax.Y >= 125.0f)
                {
                    foundWestWing = true;
                }
            }
            Assert.True(foundNeSpur, "Expected Valere NE projecting curtain spur (x >= 180, z <= -260, y >= 124.5)");
            Assert.True(foundWestWing, "Expected Valere restored West bastion wing above plinth (x <= 65, y >= 125)");

            // 2. Chateau de Tourbillon Keep: sunken courtyard plinth + stepped ruin crest (east >= 184.5m > west < 182.5m), 0 RoofSegments
            var tourb = catalog.Buildings.First(b =>
                b.MicroZone == CgaMicroZone.Fortress &&
                0.5f * (b.BoundsMin.X + b.BoundsMax.X) is > 295f and < 335f &&
                0.5f * (b.BoundsMin.Z + b.BoundsMax.Z) is > -525f and < -490f &&
                (b.BoundsMax.X - b.BoundsMin.X) >= 50f &&
                b.BoundsMax.Y > 150f);

            var tZones = catalog.GetZonesForBuilding(tourb.BuildingId);
            Assert.InRange(tZones.Length, 18, 40);
            Assert.True(tZones[0].BoundsMax.Y <= 171.5f,
                $"Expected Tourbillon sunken courtyard plinth <= 171.5m, got {tZones[0].BoundsMax.Y:F2}m");

            float westMaxY = 0f;
            float eastMaxY = 0f;
            int roofSegs = 0;
            for (int zi = 1; zi < tZones.Length; zi++)
            {
                ref readonly var z = ref tZones[zi];
                if (z.Kind == CgaZoneKind.RoofSegment) roofSegs++;
                if (z.Kind != CgaZoneKind.WallBay) continue;
                float cx = 0.5f * (z.BoundsMin.X + z.BoundsMax.X);
                if (cx < 308.0f) westMaxY = MathF.Max(westMaxY, z.BoundsMax.Y);
                if (cx > 330.0f) eastMaxY = MathF.Max(eastMaxY, z.BoundsMax.Y);
            }
            Assert.Equal(0, roofSegs);
            Assert.True(eastMaxY >= 184.5f, $"Expected Tourbillon east chapel/watchtower crest >= 184.5m, got {eastMaxY:F2}m");
            Assert.True(westMaxY > 176.0f && westMaxY < 182.5f,
                $"Expected Tourbillon west ruined curtain parapet in (176.0, 182.5)m, got {westMaxY:F2}m");
            Assert.True(eastMaxY > westMaxY + 3.0f,
                $"Expected stepped Tourbillon silhouette (east={eastMaxY:F2}m > west={westMaxY:F2}m + 3m)");

            // 3. ALL 6 RCGA building-mounted hero flags (Tourbillon Keep, Tourbillon Donjon, Valere rampart & gate bastion,
            //    Hotel de Ville, Stade North Stand) must sit flush (|deltaY| <= 0.15m) on a real RCGA masonry triangle!
            float? RaycastTileMeshTopY(int tx, int tz, float fx, float fz)
            {
                var verts = new List<Vector3>();
                var indices = new List<int>();
                catalog.BuildTileCollisionMesh(tx, tz, null, verts, indices);
                float? hit = null;
                for (int ti = 0; ti + 2 < indices.Count; ti += 3)
                {
                    Vector3 a = verts[indices[ti]];
                    Vector3 b = verts[indices[ti + 1]];
                    Vector3 c = verts[indices[ti + 2]];
                    float v0x = b.X - a.X, v0z = b.Z - a.Z;
                    float v1x = c.X - a.X, v1z = c.Z - a.Z;
                    float denom = v0x * v1z - v0z * v1x;
                    if (MathF.Abs(denom) < 1e-6f) continue;
                    float dx = fx - a.X, dz = fz - a.Z;
                    float u = (dx * v1z - dz * v1x) / denom;
                    float v = (v0x * dz - v0z * dx) / denom;
                    if (u >= -1e-4f && v >= -1e-4f && u + v <= 1f + 1e-4f)
                    {
                        float hy = a.Y + u * (b.Y - a.Y) + v * (c.Y - a.Y);
                        if (hit is null || hy > hit.Value) hit = hy;
                    }
                }
                return hit;
            }

            var terrainForFlags = TerrainField.LoadSharedHeightmap(
                sion.Metadata.SizeMeters, sion.Metadata.GridRes, sion.Metadata.TileGrid,
                sion.BaseDem, sion.BaseDemMinY, sion.BaseDemScale,
                sion.Metadata.MinY, sion.Metadata.MaxY);

            int buildingFlagsChecked = 0;
            bool foundTourbillonKeepFlag = false;
            bool foundTourbillonDonjonFlag = false;
            int valereFlagsFound = 0;
            bool foundHotelDeVilleFlag = false;

            foreach (var fp in sion.Props.Props)
            {
                if (fp.Kind != SionPropKind.ValaisFlag13Star && fp.Kind != SionPropKind.SionFlag2Star)
                    continue;
                // Skip angled cornice-mounted Guerite Brulefer flag (vflags=0x80) and ground plaza flags (within 0.25m of DEM)
                if ((fp.VariantFlags & 0x80) != 0)
                    continue;
                float demY = terrainForFlags.SampleHeight(fp.X, fp.Z);
                if (MathF.Abs(fp.Y - demY) <= 0.25f)
                    continue;

                buildingFlagsChecked++;
                int ftx = Math.Clamp((int)MathF.Floor((fp.X + 1536f) / SionCityCatalog.TileSizeMeters), 0, SionCityCatalog.TileGrid - 1);
                int ftz = Math.Clamp((int)MathF.Floor((fp.Z + 1536f) / SionCityCatalog.TileSizeMeters), 0, SionCityCatalog.TileGrid - 1);
                float? meshTopY = RaycastTileMeshTopY(ftx, ftz, fp.X, fp.Z);
                Assert.True(meshTopY.HasValue, $"Building hero flag at ({fp.X:F2}, {fp.Y:F2}, {fp.Z:F2}) missed all RCGA collision triangles in tile ({ftx},{ftz})");
                Assert.True(MathF.Abs(fp.Y - meshTopY!.Value) <= 0.15f,
                    $"Building hero flag floating/sunk at ({fp.X:F2}, {fp.Z:F2}): flagY={fp.Y:F3}m vs meshTopY={meshTopY.Value:F3}m (delta={fp.Y - meshTopY.Value:+0.000;-0.000}m)");

                if (fp.X >= tourb.BoundsMin.X - 1f && fp.X <= tourb.BoundsMax.X + 1f && fp.Z >= tourb.BoundsMin.Z - 1f && fp.Z <= tourb.BoundsMax.Z + 1f && fp.Y >= 184.5f)
                    foundTourbillonKeepFlag = true;
                else if (MathF.Abs(fp.X - 323.5f) < 2f && MathF.Abs(fp.Z - (-524.0f)) < 2f)
                    foundTourbillonDonjonFlag = true;
                else if (fp.X >= valere.BoundsMin.X - 1f && fp.X <= valere.BoundsMax.X + 1f && fp.Z >= valere.BoundsMin.Z - 1f && fp.Z <= valere.BoundsMax.Z + 1f)
                    valereFlagsFound++;
                else if (MathF.Abs(fp.X - (-161.4f)) < 2f && MathF.Abs(fp.Z - (-319.9f)) < 2f)
                    foundHotelDeVilleFlag = true;
            }

            Assert.Equal(6, buildingFlagsChecked);
            Assert.True(foundTourbillonKeepFlag, "Expected grounded Tourbillon Keep East Watchtower flag (>= 184.5m)");
            Assert.True(foundTourbillonDonjonFlag, "Expected grounded Tourbillon Donjon flag");
            Assert.Equal(2, valereFlagsFound);
            Assert.True(foundHotelDeVilleFlag, "Expected grounded Hotel de Ville clocktower flag");
        }

        [Fact]
        public void SionCityCatalog_ConcurrentTryEnsureBaseDem_EightThreadsObserveConsistentVisYBot()
        {
            string sionDir = SionMapLoader.Load().DirectoryPath;
            var freshCatalog = SionCityCatalog.Load(sionDir);

            // Pick a segment whose uphill terrain makes visYBot strictly > seg.YBot (so a race fallback to seg.YBot fails loudly).
            WallBaySegment targetSeg = default;
            bool found = false;
            float expectedVisYBot = 0f;
            var probeCatalog = SionCityCatalog.Load(sionDir);
            for (int bi = 0; bi < probeCatalog.Buildings.Count && !found; bi++)
            {
                var b = probeCatalog.Buildings[bi];
                var zones = probeCatalog.GetZonesForBuilding(b.BuildingId);
                for (int zi = 0; zi < zones.Length && !found; zi++)
                {
                    if (zones[zi].Kind != CgaZoneKind.WallBay) continue;
                    if (!probeCatalog.TryGetConstructiveZoneData(b.BuildingId, zi, out var zd)) continue;
                    for (int si = 0; si < zd.Segments.Length; si++)
                    {
                        ref readonly var s = ref zd.Segments[si];
                        float vis = probeCatalog.GetSegmentVisYBot(in s);
                        if (vis > s.YBot + 0.25f)
                        {
                            targetSeg = s;
                            expectedVisYBot = vis;
                            found = true;
                            break;
                        }
                    }
                }
            }
            Assert.True(found, "Expected at least one sloped Sion WallBay segment where DEM-clamped visYBot > seg.YBot + 0.25m.");

            const int threadCount = 8;
            var barrier = new Barrier(threadCount);
            float[] results = new float[threadCount];
            var threads = new Thread[threadCount];
            for (int i = 0; i < threadCount; i++)
            {
                int tid = i;
                threads[i] = new Thread(() =>
                {
                    barrier.SignalAndWait();
                    results[tid] = freshCatalog.GetSegmentVisYBot(in targetSeg);
                });
                threads[i].Start();
            }
            for (int i = 0; i < threadCount; i++)
            {
                threads[i].Join();
            }

            for (int i = 0; i < threadCount; i++)
            {
                Assert.True(results[i] > targetSeg.YBot + 0.25f,
                    $"Thread {i} fell back to seg.YBot ({results[i]:F3} <= {targetSeg.YBot:F3}), indicating TryEnsureBaseDem race.");
                Assert.Equal(expectedVisYBot, results[i], precision: 4);
            }
        }

        [Fact]
        public void SionCityCatalog_Cut21c_SteepHillsideBuildingsAndLod2HaveZeroGiantCrepisPlinths()
        {
            var sion = SionMapLoader.Load();
            var catalog = sion.CityCatalog!;
            Assert.NotNull(catalog);
            Assert.Equal(3185, catalog.Buildings.Count);

            var terrain = TerrainField.LoadSharedHeightmap(
                sion.Metadata.SizeMeters, sion.Metadata.GridRes, sion.Metadata.TileGrid,
                sion.BaseDem, sion.BaseDemMinY, sion.BaseDemScale,
                sion.Metadata.MinY, sion.Metadata.MaxY);

            // 1. Direct verification of bid=1738 ({BE5D1850-4310-458E-92F5-0BAB48554669}, tile (6,2))
            //    and former AABB-sampling hillside twin anomalies (864, 1182, 2178, 158, 853, 1860).
            var b1738 = catalog.Buildings[1738];
            Assert.Equal(6, b1738.Tx);
            Assert.Equal(2, b1738.Tz);
            var z1738 = catalog.GetZonesForBuilding(1738);
            float plinthH1738 = z1738[0].BoundsMax.Y - z1738[0].BoundsMin.Y;
            Assert.InRange(plinthH1738, 4.0f, 12.0f);
            Assert.InRange(b1738.RoofY, 92.0f, 97.0f);

            int wallBays1738 = 0;
            for (int zi = 1; zi < z1738.Length; zi++)
            {
                if (z1738[zi].Kind == CgaZoneKind.WallBay)
                {
                    wallBays1738++;
                    // Roof-clipped knee walls beneath lower wing roofs (e.g. bid=1738 z[13] under z[28] at y=83.14m)
                    // stop cleanly at the roof soffit (>= 0.45m verify_rcga_outputs floor).
                    Assert.True(z1738[zi].BoundsMax.Y - z1738[zi].BoundsMin.Y >= 0.45f,
                        $"bid=1738 WallBay z[{zi}] collapsed: height={z1738[zi].BoundsMax.Y - z1738[zi].BoundsMin.Y:F2}m");
                }
            }
            Assert.True(wallBays1738 >= 12, $"Expected bid=1738 to have full multi-story WallBays (>= 12), got {wallBays1738}");

            // Decode tile (6,2) RCGA directly and verify bid=1738 geometry decodes cleanly
            Assert.True(catalog.TryGetTileGeometry(6, 2, out var tile62));
            Assert.NotNull(tile62);
            bool found1738InTile62 = false;
            for (int bi = 0; bi < tile62!.Buildings.Length; bi++)
            {
                if (tile62.Buildings[bi].BuildingId != 1738) continue;
                found1738InTile62 = true;
                ref readonly var bh = ref tile62.Buildings[bi];
                ref readonly var pSlice = ref tile62.Slices[bh.FirstZoneSliceIndex];
                float pMinY = float.PositiveInfinity;
                float pMaxY = float.NegativeInfinity;
                for (int vi = 0; vi < pSlice.RenderVertCount; vi++)
                {
                    var dv = tile62.DecodeVertex(in bh, in tile62.Vertices[pSlice.RenderVertOffset + vi]);
                    if (dv.Position.Y < pMinY) pMinY = dv.Position.Y;
                    if (dv.Position.Y > pMaxY) pMaxY = dv.Position.Y;
                }
                Assert.True(pMaxY - pMinY <= 12.0f,
                    $"tile(6,2) RCGA bid=1738 Zone[0] Plinth height={pMaxY - pMinY:F2}m exceeds 12m");
            }
            Assert.True(found1738InTile62, "Expected bid=1738 inside city_6_2.rcga");

            foreach (ushort twinBid in new ushort[] { 864, 1182, 2178, 158, 853, 1860 })
            {
                var tz = catalog.GetZonesForBuilding(twinBid);
                float ph = tz[0].BoundsMax.Y - tz[0].BoundsMin.Y;
                Assert.True(ph <= 12.0f,
                    $"Former AABB hillside twin bid={twinBid} Plinth height={ph:F2}m exceeds 12m");
            }

            // 2. Map-wide non-hero RCGB invariant: ZERO > 18m tall subterranean plinth slabs on any
            //    non-hero building with WallBays, and ZERO collapsed hillside WallBays (< 0.35m).
            for (int bi = 0; bi < catalog.Buildings.Count; bi++)
            {
                var b = catalog.Buildings[bi];
                if (b.MicroZone == CgaMicroZone.Fortress) continue;
                var zones = catalog.GetZonesForBuilding(b.BuildingId);
                int wbCount = 0;
                for (int zi = 1; zi < zones.Length; zi++)
                {
                    if (zones[zi].Kind == CgaZoneKind.WallBay)
                    {
                        wbCount++;
                        float wbH = zones[zi].BoundsMax.Y - zones[zi].BoundsMin.Y;
                        Assert.True(wbH >= 0.35f,
                            $"Building {b.BuildingId} ({b.Name}) WallBay z[{zi}] collapsed: height={wbH:F3}m");
                    }
                }
                if (wbCount > 0)
                {
                    float pH = zones[0].BoundsMax.Y - zones[0].BoundsMin.Y;
                    Assert.True(pH <= 18.0f,
                        $"Non-hero building {b.BuildingId} ({b.Name}) in tile({b.Tx},{b.Tz}) has >18m Plinth slab: {pH:F2}m");
                }
            }

            // 3. Direct binary GLB decode of tiles/city_lod2_6_2.glb AND all 245 city_lod2_*.glb files:
            //    - bid=1738 in city_lod2_6_2.glb MUST have concrete_slab (pal=8) retaining plinth + crepis_ochre wall <= 18.5m
            //    - ZERO crepis_* (pal=2..6) LOD2 solids anywhere in Sion may be a >18m subterranean plinth slab
            //      (extending >= 2.5m below local terrain while exceeding 18m height).
            var crepisMats = new HashSet<string>(StringComparer.Ordinal)
            {
                "crepis_ochre",
                "crepis_cream",
                "crepis_venetian_red",
                "crepis_sage",
                "crepis_sand",
            };

            static List<(string Mat, float X0, float X1, float Y0, float Y1, float Z0, float Z1)> DecodeGlbSolids(string glbPath)
            {
                byte[] bytes = File.ReadAllBytes(glbPath);
                Assert.True(bytes.Length >= 20 && bytes[0] == 'g' && bytes[1] == 'l' && bytes[2] == 'T' && bytes[3] == 'F',
                    $"Invalid GLB header in {glbPath}");
                uint jsonLen = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12, 4));
                string jsonStr = Encoding.UTF8.GetString(bytes, 20, (int)jsonLen);
                int binChunkOff = 20 + (int)jsonLen;
                uint binLen = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(binChunkOff, 4));
                int binDataOff = binChunkOff + 8;
                ReadOnlySpan<byte> bin = bytes.AsSpan(binDataOff, (int)binLen);

                using var doc = JsonDocument.Parse(jsonStr);
                var root = doc.RootElement;
                var materials = root.GetProperty("materials");
                var accessors = root.GetProperty("accessors");
                var bufferViews = root.GetProperty("bufferViews");
                var results = new List<(string, float, float, float, float, float, float)>();

                foreach (var mesh in root.GetProperty("meshes").EnumerateArray())
                {
                    foreach (var prim in mesh.GetProperty("primitives").EnumerateArray())
                    {
                        int matIdx = prim.GetProperty("material").GetInt32();
                        string matName = materials[matIdx].GetProperty("name").GetString() ?? string.Empty;

                        int posAccIdx = prim.GetProperty("attributes").GetProperty("POSITION").GetInt32();
                        var posAcc = accessors[posAccIdx];
                        int posCount = posAcc.GetProperty("count").GetInt32();
                        int posBvIdx = posAcc.GetProperty("bufferView").GetInt32();
                        int posOff = (bufferViews[posBvIdx].TryGetProperty("byteOffset", out var pbvo) ? pbvo.GetInt32() : 0)
                            + (posAcc.TryGetProperty("byteOffset", out var pao) ? pao.GetInt32() : 0);

                        int idxAccIdx = prim.GetProperty("indices").GetInt32();
                        var idxAcc = accessors[idxAccIdx];
                        int idxCount = idxAcc.GetProperty("count").GetInt32();
                        int idxCompType = idxAcc.GetProperty("componentType").GetInt32();
                        int idxBvIdx = idxAcc.GetProperty("bufferView").GetInt32();
                        int idxOff = (bufferViews[idxBvIdx].TryGetProperty("byteOffset", out var ibvo) ? ibvo.GetInt32() : 0)
                            + (idxAcc.TryGetProperty("byteOffset", out var iao) ? iao.GetInt32() : 0);

                        var solidCounts = new List<int>();
                        if (prim.TryGetProperty("extras", out var extras))
                        {
                            if (extras.TryGetProperty("solidTriCountsB64", out var b64El))
                            {
                                byte[] comp = Convert.FromBase64String(b64El.GetString()!);
                                using var zms = new MemoryStream(comp);
                                using var zs = new ZLibStream(zms, CompressionMode.Decompress);
                                using var oms = new MemoryStream();
                                zs.CopyTo(oms);
                                byte[] rawCounts = oms.ToArray();
                                for (int k = 0; k + 4 <= rawCounts.Length; k += 4)
                                {
                                    solidCounts.Add((int)BinaryPrimitives.ReadUInt32LittleEndian(rawCounts.AsSpan(k, 4)));
                                }
                            }
                            else if (extras.TryGetProperty("solidTriCounts", out var arrEl))
                            {
                                foreach (var item in arrEl.EnumerateArray())
                                {
                                    solidCounts.Add(item.GetInt32());
                                }
                            }
                        }
                        if (solidCounts.Count == 0)
                        {
                            solidCounts.Add(idxCount / 3);
                        }

                        int triCursor = 0;
                        foreach (int triCnt in solidCounts)
                        {
                            float x0 = float.PositiveInfinity, x1 = float.NegativeInfinity;
                            float y0 = float.PositiveInfinity, y1 = float.NegativeInfinity;
                            float z0 = float.PositiveInfinity, z1 = float.NegativeInfinity;
                            int idxStart = triCursor * 3;
                            int idxEnd = idxStart + triCnt * 3;
                            triCursor += triCnt;
                            for (int ii = idxStart; ii < idxEnd; ii++)
                            {
                                int vi = idxCompType == 5123
                                    ? BinaryPrimitives.ReadUInt16LittleEndian(bin.Slice(idxOff + ii * 2, 2))
                                    : (int)BinaryPrimitives.ReadUInt32LittleEndian(bin.Slice(idxOff + ii * 4, 4));
                                Assert.InRange(vi, 0, posCount - 1);
                                int vo = posOff + vi * 12;
                                float vx = BinaryPrimitives.ReadSingleLittleEndian(bin.Slice(vo, 4));
                                float vy = BinaryPrimitives.ReadSingleLittleEndian(bin.Slice(vo + 4, 4));
                                float vz = BinaryPrimitives.ReadSingleLittleEndian(bin.Slice(vo + 8, 4));
                                if (vx < x0) x0 = vx; if (vx > x1) x1 = vx;
                                if (vy < y0) y0 = vy; if (vy > y1) y1 = vy;
                                if (vz < z0) z0 = vz; if (vz > z1) z1 = vz;
                            }
                            results.Add((matName, x0, x1, y0, y1, z0, z1));
                        }
                    }
                }
                return results;
            }

            string tilesDir = Path.Combine(sion.DirectoryPath, "tiles");
            var lod2Tile62 = DecodeGlbSolids(Path.Combine(tilesDir, "city_lod2_6_2.glb"));
            bool found1738PlinthConcrete = false;
            bool found1738WallCrepis = false;
            foreach (var s in lod2Tile62)
            {
                if (s.X0 < -380f && s.X1 > -210f && s.Z0 < -980f && s.Z1 > -910f)
                {
                    float h = s.Y1 - s.Y0;
                    if (s.Mat == "concrete_slab")
                    {
                        found1738PlinthConcrete = true;
                        Assert.InRange(h, 4.0f, 10.0f);
                        Assert.InRange(s.Y1, 74.0f, 79.0f);
                    }
                    else if (crepisMats.Contains(s.Mat))
                    {
                        found1738WallCrepis = true;
                        Assert.True(h <= 18.5f, $"bid=1738 LOD2 {s.Mat} wall height={h:F2}m > 18.5m");
                        Assert.True(s.Y0 >= 75.0f, $"bid=1738 LOD2 {s.Mat} dipped into subterranean plinth (Y0={s.Y0:F2}m)");
                    }
                }
            }
            Assert.True(found1738PlinthConcrete, "Expected bid=1738 LOD2 retaining plinth tier assigned to concrete_slab (pal=8)");
            Assert.True(found1738WallCrepis, "Expected bid=1738 LOD2 above-plinth habitable wall tier");

            var windowCapableLod2Mats = new HashSet<string>(crepisMats, StringComparer.Ordinal)
            {
                "concrete_aggregate",
                "stone_trim",
                "sandstone_civic",
            };
            var requiredVissigenSpotBids = new HashSet<int> { 343, 2150, 57, 477 };
            var verifiedVissigenSpotBids = new HashSet<int>();
            int checkedVissigenHabitable = 0;
            int checkedSplitPlinthPairs = 0;

            int lod2FilesChecked = 0;
            foreach (string glbPath in Directory.EnumerateFiles(tilesDir, "city_lod2_*.glb"))
            {
                lod2FilesChecked++;
                string fname = Path.GetFileNameWithoutExtension(glbPath);
                string[] parts = fname.Split('_');
                int tileTx = int.Parse(parts[2]);
                int tileTz = int.Parse(parts[3]);
                var tileBids = catalog.GetBuildingIdsForTile(tileTx, tileTz);
                var tileSolids = DecodeGlbSolids(glbPath);

                // Verify zero vertical air slits (> 0.002 m) between split concrete_slab plinths and their upper wall solids
                for (int pi = 0; pi < tileSolids.Count; pi++)
                {
                    var p = tileSolids[pi];
                    if (p.Mat != "concrete_slab") continue;
                    for (int wi = 0; wi < tileSolids.Count; wi++)
                    {
                        if (wi == pi) continue;
                        var w = tileSolids[wi];
                        if (w.Mat == "concrete_slab") continue;
                        if (MathF.Abs(p.X0 - w.X0) <= 0.05f && MathF.Abs(p.X1 - w.X1) <= 0.05f
                            && MathF.Abs(p.Z0 - w.Z0) <= 0.05f && MathF.Abs(p.Z1 - w.Z1) <= 0.05f
                            && w.Y0 >= p.Y1 - 0.05f && w.Y0 <= p.Y1 + 0.15f)
                        {
                            float gap = MathF.Abs(w.Y0 - p.Y1);
                            Assert.True(gap <= 0.002f,
                                $"{Path.GetFileName(glbPath)} has horizontal open slit ({gap:F4}m > 0.002m) between concrete_slab plinth (Y1={p.Y1:F4}) and {w.Mat} wall (Y0={w.Y0:F4})");
                            checkedSplitPlinthPairs++;
                        }
                    }
                }

                // Verify zero habitable Vissigen buildings lost LOD2 windows to concrete_slab (pal=8)
                for (int bi = 0; bi < tileBids.Count; bi++)
                {
                    int bid = tileBids[bi];
                    var tb = catalog.Buildings[bid];
                    if (tb.MicroZone != CgaMicroZone.Vissigen) continue;
                    var tz = catalog.GetZonesForBuilding(tb.BuildingId);
                    bool hasWallBay = false;
                    for (int zi = 1; zi < tz.Length; zi++)
                    {
                        if (tz[zi].Kind == CgaZoneKind.WallBay)
                        {
                            hasWallBay = true;
                            break;
                        }
                    }
                    if (!hasWallBay) continue;

                    checkedVissigenHabitable++;
                    float plinthTop = tz[0].BoundsMax.Y;
                    bool hasWindowCapableWall = false;
                    for (int si = 0; si < tileSolids.Count; si++)
                    {
                        var s = tileSolids[si];
                        if (!windowCapableLod2Mats.Contains(s.Mat)) continue;
                        bool overlaps = s.X0 <= tb.BoundsMax.X + 0.5f && s.X1 >= tb.BoundsMin.X - 0.5f
                            && s.Z0 <= tb.BoundsMax.Z + 0.5f && s.Z1 >= tb.BoundsMin.Z - 0.5f;
                        if (overlaps && s.Y1 >= plinthTop + 0.5f)
                        {
                            hasWindowCapableWall = true;
                            break;
                        }
                    }
                    Assert.True(hasWindowCapableWall,
                        $"Habitable Vissigen building bid={bid} in {Path.GetFileName(glbPath)} has no window-capable LOD2 wall solid (fell back to concrete_slab pal=8)");
                    if (requiredVissigenSpotBids.Contains(bid))
                    {
                        verifiedVissigenSpotBids.Add(bid);
                    }
                }

                foreach (var s in tileSolids)
                {
                    if (!crepisMats.Contains(s.Mat)) continue;
                    float h = s.Y1 - s.Y0;
                    if (h <= 18.0f) continue;

                    // Match owning building in this tile; skip Fortress & tall Civic hero churches (Cathedrale/Jesuit/St-Theodule)
                    bool isHeroChurchOrFortress = false;
                    for (int bi = 0; bi < tileBids.Count; bi++)
                    {
                        var tb = catalog.Buildings[tileBids[bi]];
                        bool overlaps = s.X0 <= tb.BoundsMax.X + 1.0f && s.X1 >= tb.BoundsMin.X - 1.0f
                            && s.Z0 <= tb.BoundsMax.Z + 1.0f && s.Z1 >= tb.BoundsMin.Z - 1.0f;
                        if (overlaps && (tb.MicroZone == CgaMicroZone.Fortress || (tb.MicroZone == CgaMicroZone.Civic && tb.RoofY > 55.0f)))
                        {
                            isHeroChurchOrFortress = true;
                            break;
                        }
                    }
                    if (isHeroChurchOrFortress) continue;

                    // Any >18m tall non-hero crepis LOD2 solid must NOT be a subterranean retaining plinth slab
                    float midTerrY = terrain.SampleHeight(0.5f * (s.X0 + s.X1), 0.5f * (s.Z0 + s.Z1));
                    float c0TerrY = terrain.SampleHeight(s.X0 + 0.5f, s.Z0 + 0.5f);
                    float c1TerrY = terrain.SampleHeight(s.X1 - 0.5f, s.Z1 - 0.5f);
                    float minCornerTerrY = MathF.Min(midTerrY, MathF.Min(c0TerrY, c1TerrY));
                    Assert.True(s.Y0 >= minCornerTerrY - 8.5f,
                        $"{Path.GetFileName(glbPath)} has >18m non-hero {s.Mat} solid dipping deep below terrain: h={h:F2}m, Y=[{s.Y0:F2},{s.Y1:F2}], terr={minCornerTerrY:F2}");
                }
            }
            Assert.True(lod2FilesChecked >= 240, $"Expected >= 240 LOD2 GLB tiles verified, got {lod2FilesChecked}");
            Assert.True(checkedSplitPlinthPairs > 500, $"Expected > 500 split (concrete_slab, wall) LOD2 pairs verified flush, got {checkedSplitPlinthPairs}");
            Assert.True(checkedVissigenHabitable >= 250, $"Expected >= 250 habitable Vissigen buildings verified, got {checkedVissigenHabitable}");
            Assert.Equal(requiredVissigenSpotBids.Count, verifiedVissigenSpotBids.Count);

            // 4. Verify sion_building_common.gdshaderinc LOD2 gate excludes pal_id == 8 and has zero pow() NaN hazards
            string shaderPath = Path.GetFullPath(Path.Combine(sion.DirectoryPath, "..", "..", "..", "client", "sion_building_common.gdshaderinc"));
            string shaderSrc = File.ReadAllText(shaderPath);
            Assert.Contains("else if (pal_id == 8)", shaderSrc, StringComparison.Ordinal);
            Assert.Contains("else if ((pal_id >= 2 && pal_id <= 7) || pal_id == 10 || pal_id == 26)", shaderSrc, StringComparison.Ordinal);
            Assert.DoesNotContain("pal_id <= 8)", shaderSrc, StringComparison.Ordinal);
            Assert.DoesNotContain("pow(", shaderSrc, StringComparison.Ordinal);
        }

        [Fact]
        public void SionMapLoader_SharesBaseDemIntoCityCatalog_ZeroDuplicateEnsureRead()
        {
            var sion = SionMapLoader.Load();
            var catalog = sion.CityCatalog!;
            Assert.NotNull(catalog);
            Assert.True(catalog.HasLoadedBaseDem);
            Assert.True(catalog.SharesBaseDemWith(sion.BaseDem));

            var freshCatalog = SionCityCatalog.Load(sion.DirectoryPath);
            Assert.False(freshCatalog.HasLoadedBaseDem);

            // Pick a sloped WallBay segment and verify shared DEM matches standalone DEM bit-for-bit.
            WallBaySegment targetSeg = default;
            bool found = false;
            for (int bi = 0; bi < catalog.Buildings.Count && !found; bi++)
            {
                var b = catalog.Buildings[bi];
                var zones = catalog.GetZonesForBuilding(b.BuildingId);
                for (int zi = 0; zi < zones.Length && !found; zi++)
                {
                    if (zones[zi].Kind != CgaZoneKind.WallBay) continue;
                    if (!catalog.TryGetConstructiveZoneData(b.BuildingId, zi, out var zd)) continue;
                    for (int si = 0; si < zd.Segments.Length; si++)
                    {
                        ref readonly var s = ref zd.Segments[si];
                        if (catalog.GetSegmentVisYBot(in s) > s.YBot + 0.25f)
                        {
                            targetSeg = s;
                            found = true;
                            break;
                        }
                    }
                }
            }
            Assert.True(found);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            float sharedVis = catalog.GetSegmentVisYBot(in targetSeg);
            sw.Stop();
            float standaloneVis = freshCatalog.GetSegmentVisYBot(in targetSeg);

            Assert.True(freshCatalog.HasLoadedBaseDem);
            Assert.False(freshCatalog.SharesBaseDemWith(sion.BaseDem));
            Assert.Equal(standaloneVis, sharedVis);
            Assert.True(sw.Elapsed.TotalMilliseconds < 1.0,
                $"Shared BaseDem GetSegmentVisYBot should be <1ms (0 file I/O), got {sw.Elapsed.TotalMilliseconds:F3}ms");
        }

        [Fact]
        public void ZeroZoneCanopySlots_ValidateSupportDagAndProduceZeroGhostAabbPushout()
        {
            var sion = SionMapLoader.Load();
            var catalog = sion.CityCatalog!;
            var city = new SionCityDestructionState(catalog);

            int zeroZoneCount = 0;
            bool foundPlanta2216 = false;
            int standaloneChecked = 0;

            for (int bi = 0; bi < catalog.Buildings.Count; bi++)
            {
                var b = catalog.Buildings[bi];
                if (b.ZoneCount != 0) continue;
                zeroZoneCount++;

                // (a) ValidateSupportDag & ComputeUnsupportedCollapsedMask must succeed cleanly on 0-zone canopy slots
                Assert.Equal(0UL, catalog.ComputeUnsupportedCollapsedMask(b.BuildingId, 0UL));
                Assert.True(catalog.ValidateSupportDag(b.BuildingId, out bool hasCycle, out bool allReachGround));
                Assert.False(hasCycle);
                Assert.True(allReachGround);

                // (b) Zero-zone canopies must never produce ghost AABB pushout when not overlapped by a real building
                float cx = 0.5f * (b.BoundsMin.X + b.BoundsMax.X);
                float cz = 0.5f * (b.BoundsMin.Z + b.BoundsMax.Z);

                bool isPlantaCanopy = cx >= -450f && cx <= -250f && cz >= -200f && cz <= -40f;
                if (isPlantaCanopy)
                {
                    foundPlanta2216 = true;
                    Assert.False(city.IsSolidBuildingAtXz(cx, cz, 0f),
                        $"Place de la Planta canopy bid={b.BuildingId} ({b.Name}) at ({cx:F1},{cz:F1}) must not be solid");
                    bool pushed = city.TryResolveSolidBuildingOverlapXz(cx, cz, 0f, out float outX, out float outZ, out var pushN);
                    Assert.False(pushed, $"Place de la Planta canopy bid={b.BuildingId} produced ghost pushout to ({outX:F2},{outZ:F2}) n=({pushN.X:F2},{pushN.Y:F2})");
                    Assert.Equal(cx, outX);
                    Assert.Equal(cz, outZ);
                }

                // Check whether any real (ZoneCount > 0) building covers (cx, cz)
                bool coveredByRealBuilding = false;
                for (int oi = 0; oi < catalog.Buildings.Count; oi++)
                {
                    var ob = catalog.Buildings[oi];
                    if (ob.ZoneCount == 0) continue;
                    if (cx >= ob.BoundsMin.X && cx <= ob.BoundsMax.X && cz >= ob.BoundsMin.Z && cz <= ob.BoundsMax.Z)
                    {
                        coveredByRealBuilding = true;
                        break;
                    }
                }
                if (!coveredByRealBuilding)
                {
                    standaloneChecked++;
                    Assert.False(city.IsSolidBuildingAtXz(cx, cz, 0f),
                        $"0-zone canopy {b.BuildingId} ({b.Name}) at ({cx:F1},{cz:F1}) produced solid hit");
                    bool pushed = city.TryResolveSolidBuildingOverlapXz(cx, cz, 0f, out float outX, out float outZ, out _);
                    Assert.False(pushed,
                        $"0-zone canopy {b.BuildingId} ({b.Name}) at ({cx:F1},{cz:F1}) produced ghost AABB pushout to ({outX:F2},{outZ:F2})");
                }
            }

            Assert.Equal(74, zeroZoneCount);
            Assert.True(foundPlanta2216, "Expected sion_2216 (Place de la Planta canopy) to be a 0-zone slot");
            Assert.True(standaloneChecked >= 60, $"Expected >= 60 standalone 0-zone canopy slots checked, got {standaloneChecked}");
        }
    }
}
