using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using RustToDust.Core;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class SionStreetTests
    {
        private static bool PointInTriangleXz(float px, float pz, Vector3 a, Vector3 b, Vector3 c)
        {
            float v0x = c.X - a.X, v0z = c.Z - a.Z;
            float v1x = b.X - a.X, v1z = b.Z - a.Z;
            float v2x = px - a.X, v2z = pz - a.Z;
            float dot00 = v0x * v0x + v0z * v0z;
            float dot01 = v0x * v1x + v0z * v1z;
            float dot02 = v0x * v2x + v0z * v2z;
            float dot11 = v1x * v1x + v1z * v1z;
            float dot12 = v1x * v2x + v1z * v2z;
            float denom = dot00 * dot11 - dot01 * dot01;
            if (MathF.Abs(denom) < 1e-9f)
            {
                return false;
            }
            float inv = 1f / denom;
            float u = (dot11 * dot02 - dot01 * dot12) * inv;
            float v = (dot00 * dot12 - dot01 * dot02) * inv;
            return u >= -1e-3f && v >= -1e-3f && (u + v) <= 1.001f;
        }

        [Fact]
        public void SionStreetCatalog_AllPopulatedTilesRespectUint16BoundsUpwardDecksAndDiskBudget()
        {
            var sion = SionMapLoader.Load();
            var streets = sion.Streets;

            Assert.True(streets.PopulatedTileCount >= 200,
                $"Expected >= 200 populated tiles in streets_sion.rstr, got {streets.PopulatedTileCount}");
            Assert.True(streets.TotalRenderIndices / 3 > 100_000,
                $"Expected > 100k street render triangles, got {streets.TotalRenderIndices / 3}");
            Assert.True(streets.TotalColTris > 50_000,
                $"Expected > 50k street collision triangles, got {streets.TotalColTris}");

            string rstrPath = Path.Combine(sion.DirectoryPath, "streets_sion.rstr");
            long rstrBytes = new FileInfo(rstrPath).Length;
            const long maxRstrBytes = (long)(8.70 * 1024 * 1024);
            Assert.True(rstrBytes <= maxRstrBytes,
                $"Expected streets_sion.rstr <= 8.70 MiB ({maxRstrBytes:N0} B), got {rstrBytes:N0} B");

            long totalSionBytes = 0;
            foreach (string file in Directory.EnumerateFiles(sion.DirectoryPath, "*", SearchOption.AllDirectories))
            {
                totalSionBytes += new FileInfo(file).Length;
            }
            const long maxSionBudget = 106L * 1024 * 1024;
            Assert.True(totalSionBytes <= maxSionBudget,
                $"Expected total assets/maps/sion <= 106.00 MiB, got {totalSionBytes / (1024.0 * 1024.0):F2} MiB");

            int checkedTiles = 0;
            int checkedDecks = 0;
            int checkedColTris = 0;
            for (int tz = 0; tz < SionStreetCatalog.TileGrid; tz++)
            {
                for (int tx = 0; tx < SionStreetCatalog.TileGrid; tx++)
                {
                    if (!streets.TryGetTile(tx, tz, out var tile) || tile is null)
                    {
                        continue;
                    }
                    checkedTiles++;
                    Assert.True(tile.Positions.Length <= 65535, $"Tile ({tx},{tz}) exceeded uint16 rv: {tile.Positions.Length}");
                    Assert.True(tile.ColPositions.Length <= 65535, $"Tile ({tx},{tz}) exceeded uint16 cv: {tile.ColPositions.Length}");

                    // CwRenderIndices is CW for Godot cull_back (swapped i1/i2 vs outward CCW).
                    for (int i = 0; i + 2 < tile.CwRenderIndices.Length; i += 3)
                    {
                        int i0 = tile.CwRenderIndices[i];
                        int i1 = tile.CwRenderIndices[i + 2];
                        int i2 = tile.CwRenderIndices[i + 1];

                        var c = tile.ColorsRgba[i0];
                        var surf = (SionStreetSurfaceClass)(int)MathF.Round(c.X * 255f);
                        var feat = (SionStreetFeatureMask)(int)MathF.Round(c.Y * 255f);
                        if ((feat & SionStreetFeatureMask.OuterSkirt) != 0 || surf == SionStreetSurfaceClass.GraniteCurb)
                        {
                            continue;
                        }

                        Vector3 e1 = tile.Positions[i1] - tile.Positions[i0];
                        Vector3 e2 = tile.Positions[i2] - tile.Positions[i0];
                        Vector3 cross = Vector3.Cross(e1, e2);
                        float len = cross.Length();
                        if (len <= 1e-6f)
                        {
                            continue;
                        }
                        float ny = cross.Y / len;
                        Assert.True(ny > 0.30f,
                            $"Tile ({tx},{tz}) horizontal deck triangle {i / 3} (surf={surf}, feat={feat}) has low/inverted Ny={ny:F3}");
                        checkedDecks++;
                    }

                    // ColIndices is outward CCW looking from +Y for Box3D static collision; 0 inverted triangles allowed.
                    for (int i = 0; i + 2 < tile.ColIndices.Length; i += 3)
                    {
                        int c0 = tile.ColIndices[i];
                        int c1 = tile.ColIndices[i + 1];
                        int c2 = tile.ColIndices[i + 2];
                        Vector3 e1 = tile.ColPositions[c1] - tile.ColPositions[c0];
                        Vector3 e2 = tile.ColPositions[c2] - tile.ColPositions[c0];
                        Vector3 cross = Vector3.Cross(e1, e2);
                        float len = cross.Length();
                        if (len <= 1e-6f)
                        {
                            continue;
                        }
                        float ny = cross.Y / len;
                        Assert.True(ny > 0.0f,
                            $"Tile ({tx},{tz}) collision triangle {i / 3} has inverted Ny={ny:F3}");
                        checkedColTris++;
                    }
                }
            }

            Assert.Equal(streets.PopulatedTileCount, checkedTiles);
            Assert.True(checkedDecks > 100_000);
            Assert.True(checkedColTris > 100_000);
        }

        [Theory]
        [InlineData("Place de la Planta", -346.7f, -118.1f, true, true)]
        [InlineData("Rue du Grand-Pont", -178.6f, -225.6f, true, true)]
        [InlineData("Av. de la Gare / Av. de France", -278.2f, 413.6f, true, true)]
        [InlineData("Place du Midi mini-roundabout", -50.6f, 27.4f, true, true)]
        [InlineData("Rue de Condemines 20.6deg Y", -708.4f, 258.8f, true, true)]
        [InlineData("Gare SBB 6-spoke roundabout island", -427.6f, 406.9f, false, false)]
        public void SionStreets_IntersectionCentersHaveZeroInteriorCurbsOrCenterlineBleed(
            string label, float cx, float cz, bool expectRoadDeckAtCenter, bool expectSingleNonOverlappingLayer)
        {
            var sion = SionMapLoader.Load();
            var streets = sion.Streets;
            int tx = Math.Clamp((int)MathF.Floor((cx + SionStreetCatalog.ArenaHalfExtent) / SionStreetCatalog.TileSizeMeters), 0, SionStreetCatalog.TileGrid - 1);
            int tz = Math.Clamp((int)MathF.Floor((cz + SionStreetCatalog.ArenaHalfExtent) / SionStreetCatalog.TileSizeMeters), 0, SionStreetCatalog.TileGrid - 1);

            Assert.True(streets.TryGetTile(tx, tz, out var tile) && tile is not null,
                $"Expected populated street tile at {label} ({cx}, {cz})");

            int roadDeckHitsAtCenter = 0;
            int islandCapHitsAtCenter = 0;
            int interiorCurbTris = 0;
            int interiorLineBleedTris = 0;

            for (int i = 0; i + 2 < tile!.CwRenderIndices.Length; i += 3)
            {
                int i0 = tile.CwRenderIndices[i];
                int i1 = tile.CwRenderIndices[i + 1];
                int i2 = tile.CwRenderIndices[i + 2];
                if (!PointInTriangleXz(cx, cz, tile.Positions[i0], tile.Positions[i1], tile.Positions[i2]))
                {
                    continue;
                }

                var c = tile.ColorsRgba[i0];
                var surf = (SionStreetSurfaceClass)(int)MathF.Round(c.X * 255f);
                var feat = (SionStreetFeatureMask)(int)MathF.Round(c.Y * 255f);
                if ((feat & SionStreetFeatureMask.OuterSkirt) != 0)
                {
                    continue;
                }

                if (surf == SionStreetSurfaceClass.GraniteCurb)
                {
                    interiorCurbTris++;
                }
                else if (surf == SionStreetSurfaceClass.SidewalkGranite)
                {
                    islandCapHitsAtCenter++;
                }
                else if (surf == SionStreetSurfaceClass.Asphalt || surf == SionStreetSurfaceClass.OldTownPaves || surf == SionStreetSurfaceClass.PlazaPaves)
                {
                    roadDeckHitsAtCenter++;
                    if ((feat & (SionStreetFeatureMask.DashedCenterline | SionStreetFeatureMask.ContinuousEdgeLine)) != 0)
                    {
                        interiorLineBleedTris++;
                    }
                }
            }

            if (expectRoadDeckAtCenter)
            {
                Assert.True(roadDeckHitsAtCenter >= 1, $"Expected road deck triangle covering {label} ({cx}, {cz})");
                Assert.Equal(0, islandCapHitsAtCenter);
            }
            else
            {
                // Curbed central roundabout island cap
                Assert.Equal(1, islandCapHitsAtCenter);
            }
            if (expectSingleNonOverlappingLayer)
            {
                Assert.Equal(1, roadDeckHitsAtCenter);
            }
            Assert.Equal(0, interiorCurbTris);
            Assert.Equal(0, interiorLineBleedTris);
        }

        [Theory]
        [InlineData("Rue de la Blancherie buried underpass", -392.5f, 541.0f)]
        [InlineData("Gare SBB subway underpass", -285.4f, 529.0f)]
        public void SionStreets_BuriedUnderpassesAreExcludedFromSurfaceRstr(string label, float ux, float uz)
        {
            var sion = SionMapLoader.Load();
            var streets = sion.Streets;
            int tx = Math.Clamp((int)MathF.Floor((ux + SionStreetCatalog.ArenaHalfExtent) / SionStreetCatalog.TileSizeMeters), 0, SionStreetCatalog.TileGrid - 1);
            int tz = Math.Clamp((int)MathF.Floor((uz + SionStreetCatalog.ArenaHalfExtent) / SionStreetCatalog.TileSizeMeters), 0, SionStreetCatalog.TileGrid - 1);

            if (!streets.TryGetTile(tx, tz, out var tile) || tile is null)
            {
                return;
            }

            int urbanRoadTrisNearUnderpass = 0;
            for (int i = 0; i + 2 < tile.CwRenderIndices.Length; i += 3)
            {
                int i0 = tile.CwRenderIndices[i];
                int i1 = tile.CwRenderIndices[i + 1];
                int i2 = tile.CwRenderIndices[i + 2];
                Vector3 cen = (tile.Positions[i0] + tile.Positions[i1] + tile.Positions[i2]) / 3f;
                float dist = MathF.Sqrt((cen.X - ux) * (cen.X - ux) + (cen.Z - uz) * (cen.Z - uz));
                if (dist > 3.0f)
                {
                    continue;
                }

                var surf = (SionStreetSurfaceClass)(int)MathF.Round(tile.ColorsRgba[i0].X * 255f);
                if (surf == SionStreetSurfaceClass.Asphalt ||
                    surf == SionStreetSurfaceClass.OldTownPaves ||
                    surf == SionStreetSurfaceClass.PlazaPaves ||
                    surf == SionStreetSurfaceClass.GraniteCurb ||
                    surf == SionStreetSurfaceClass.SidewalkGranite)
                {
                    urbanRoadTrisNearUnderpass++;
                }
            }

            Assert.True(urbanRoadTrisNearUnderpass == 0,
                $"Expected 0 urban road/curb tris over {label} ({ux}, {uz}), got {urbanRoadTrisNearUnderpass}");
        }

        [Fact]
        public void ArenaSession_MajorJunctionDecksAreSmoothWithoutCurbSpikeAndDeformOnCrater()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            var streets = session.State.SionMap!.Streets;

            foreach (var (cx, cz, maxDy) in new[] {
                (-178.6f, -225.6f, 0.14f), // Rue du Grand-Pont
                (-278.2f,  413.6f, 0.14f), // Av. de la Gare / Av. de France
                ( -50.6f,   27.4f, 0.14f), // Place du Midi mini-roundabout
                (-346.7f, -118.1f, 0.28f), // Place de la Planta (sloped plaza)
            })
            {
                session.TileSync.EnsureTileRegion(session.World, session.State.Terrain, cx, cz, halfTileRadius: 1);
                session.TileSync.EnsureStreetTileResidentForWorldPos(session.World, streets, cx, cz, session.State.Terrain);

                float terrY = session.State.Terrain.SampleHeight(cx, cz);
                float sampleMaxY = streets.SampleStreetMaxY(cx, cz);
                Assert.True(float.IsFinite(sampleMaxY) && sampleMaxY >= terrY,
                    $"Expected finite SampleStreetMaxY >= terrY at ({cx}, {cz}), got {sampleMaxY:F2} vs {terrY:F2}");

                var ray = session.CastStaticWorldRayClosest(new Vector3(cx, terrY + 4f, cz), new Vector3(0f, -8f, 0f));
                Assert.True(ray.Hit && Box3DPhysicsTileSync.IsStreetTileStableId(ray.StableId),
                    $"Expected static raycast to hit street deck at ({cx}, {cz}), got hit={ray.Hit} id={ray.StableId}");
                Assert.InRange(ray.Point.Y, terrY + 0.03f, terrY + maxDy);
            }

            // Stamp a combat crater in the center of Place de la Planta CDT junction polygon and verify deformation + repair
            const float jx = -346.7f;
            const float jz = -118.1f;
            float preTerrY = session.State.Terrain.SampleHeight(jx, jz);
            var preHit = session.CastStaticWorldRayClosest(new Vector3(jx, preTerrY + 4f, jz), new Vector3(0f, -8f, 0f));
            Assert.True(preHit.Hit && Box3DPhysicsTileSync.IsStreetTileStableId(preHit.StableId));

            session.State.ApplyTerrainStamp(new TerrainStampEvent
            {
                Kind = (byte)TerrainStampKind.Crater,
                X = jx,
                Z = jz,
                Radius = 6.0f,
                Depth = 1.6f
            }, recordInLedger: true);
            session.TileSync.FlushDirtyHeightfields(session.World, session.State.Terrain, maxTilesPerTick: 16);
            session.TileSync.FlushDirtyStreetTiles(session.World, streets, session.State.Terrain, maxTilesPerTick: 16);

            var postHit = session.CastStaticWorldRayClosest(new Vector3(jx, preTerrY + 4f, jz), new Vector3(0f, -8f, 0f));
            Assert.True(postHit.Hit && Box3DPhysicsTileSync.IsStreetTileStableId(postHit.StableId));
            Assert.True(postHit.Point.Y < preHit.Point.Y - 0.70f,
                $"Expected Place de la Planta junction deck to depress >0.70m, got {preHit.Point.Y:F2} -> {postHit.Point.Y:F2}");

            session.RepairArenaScars();
            var repairedHit = session.CastStaticWorldRayClosest(new Vector3(jx, preTerrY + 4f, jz), new Vector3(0f, -8f, 0f));
            Assert.True(repairedHit.Hit);
            Assert.InRange(MathF.Abs(repairedHit.Point.Y - preHit.Point.Y), 0f, 0.05f);
        }

        [Fact]
        public void SionStreets_LocalizedRegionsHaveZeroCurbIntrusionDoubleDecksOrSeamGaps()
        {
            var sion = SionMapLoader.Load();
            var streets = sion.Streets;

            static bool IsDeck(SionStreetSurfaceClass surf) =>
                surf == SionStreetSurfaceClass.Asphalt ||
                surf == SionStreetSurfaceClass.OldTownPaves ||
                surf == SionStreetSurfaceClass.PlazaPaves;

            List<(Vector3 A, Vector3 B, Vector3 C, float MeanY)> CollectDecks(float x0, float x1, float z0, float z1)
            {
                var result = new List<(Vector3, Vector3, Vector3, float)>();
                int tx0 = Math.Clamp((int)MathF.Floor((x0 + SionStreetCatalog.ArenaHalfExtent) / SionStreetCatalog.TileSizeMeters), 0, SionStreetCatalog.TileGrid - 1);
                int tx1 = Math.Clamp((int)MathF.Floor((x1 + SionStreetCatalog.ArenaHalfExtent) / SionStreetCatalog.TileSizeMeters), 0, SionStreetCatalog.TileGrid - 1);
                int tz0 = Math.Clamp((int)MathF.Floor((z0 + SionStreetCatalog.ArenaHalfExtent) / SionStreetCatalog.TileSizeMeters), 0, SionStreetCatalog.TileGrid - 1);
                int tz1 = Math.Clamp((int)MathF.Floor((z1 + SionStreetCatalog.ArenaHalfExtent) / SionStreetCatalog.TileSizeMeters), 0, SionStreetCatalog.TileGrid - 1);
                for (int tz = tz0; tz <= tz1; tz++)
                {
                    for (int tx = tx0; tx <= tx1; tx++)
                    {
                        if (!streets.TryGetTile(tx, tz, out var tile) || tile is null) continue;
                        for (int i = 0; i + 2 < tile.CwRenderIndices.Length; i += 3)
                        {
                            int i0 = tile.CwRenderIndices[i], i1 = tile.CwRenderIndices[i + 1], i2 = tile.CwRenderIndices[i + 2];
                            var c = tile.ColorsRgba[i0];
                            var surf = (SionStreetSurfaceClass)(int)MathF.Round(c.X * 255f);
                            var feat = (SionStreetFeatureMask)(int)MathF.Round(c.Y * 255f);
                            if ((feat & SionStreetFeatureMask.OuterSkirt) != 0 || !IsDeck(surf)) continue;
                            Vector3 p0 = tile.Positions[i0], p1 = tile.Positions[i1], p2 = tile.Positions[i2];
                            Vector3 cen = (p0 + p1 + p2) / 3f;
                            if (cen.X >= x0 - 4f && cen.X <= x1 + 4f && cen.Z >= z0 - 4f && cen.Z <= z1 + 4f)
                            {
                                result.Add((p0, p1, p2, cen.Y));
                            }
                        }
                    }
                }
                return result;
            }

            bool PointDeepInDeckUnion(List<(Vector3 A, Vector3 B, Vector3 C, float MeanY)> decks, float px, float py, float pz, float inset)
            {
                static bool StrictInTri(float sx, float sz, Vector3 a, Vector3 b, Vector3 c)
                {
                    float v0x = c.X - a.X, v0z = c.Z - a.Z;
                    float v1x = b.X - a.X, v1z = b.Z - a.Z;
                    float v2x = sx - a.X, v2z = sz - a.Z;
                    float d00 = v0x * v0x + v0z * v0z, d01 = v0x * v1x + v0z * v1z, d02 = v0x * v2x + v0z * v2z;
                    float d11 = v1x * v1x + v1z * v1z, d12 = v1x * v2x + v1z * v2z;
                    float denom = d00 * d11 - d01 * d01;
                    if (MathF.Abs(denom) < 1e-9f) return false;
                    float inv = 1f / denom;
                    float u = (d11 * d02 - d01 * d12) * inv;
                    float v = (d00 * d12 - d01 * d02) * inv;
                    return u >= 0f && v >= 0f && (u + v) <= 1f;
                }
                bool HitAt(float sx, float sz)
                {
                    foreach (var d in decks)
                    {
                        if (MathF.Abs(d.MeanY - py) < 1.8f && StrictInTri(sx, sz, d.A, d.B, d.C))
                            return true;
                    }
                    return false;
                }
                float diag = inset * 0.70710678f;
                return HitAt(px, pz)
                    && HitAt(px - inset, pz) && HitAt(px + inset, pz)
                    && HitAt(px, pz - inset) && HitAt(px, pz + inset)
                    && HitAt(px - diag, pz - diag) && HitAt(px + diag, pz - diag)
                    && HitAt(px - diag, pz + diag) && HitAt(px + diag, pz + diag);
            }

            // 1. Zero curbs/sidewalks >0.15m inside carriageway decks in Gare SBB, Route d'Herens, and regression boxes
            foreach (var (tag, x0, x1, z0, z1) in new[] {
                ("Gare SBB", -415f, -390f, 512f, 536f),
                ("Route d'Herens (783.8,-824.5)", 770f, 805f, -838f, -810f),
                ("Route d'Herens (827.6,-800.9)", 815f, 840f, -815f, -785f),
                ("Tile(14,5) (1280,-429.4)", 1270f, 1295f, -440f, -415f),
                ("Tile(10,11) (466.67,605.64)", 460f, 475f, 600f, 612f),
                ("Tile(13,5) (1081.35,-543.68)", 1075f, 1092f, -556f, -536f),
                ("Tile(10,7) (493.5,-145.3)", 485f, 502f, -152f, -138f),
                ("Tile(10,7) (471.8,-100.4)", 465f, 480f, -108f, -94f),
                ("Tile(14,9) (1194.75,335.82)", 1188f, 1202f, 328f, 342f),
                ("Tile(11,10) (708.20,494.65)", 700f, 716f, 488f, 502f),
            })
            {
                var decks = CollectDecks(x0, x1, z0, z1);
                Assert.NotEmpty(decks);
                int tx0 = Math.Clamp((int)MathF.Floor((x0 + SionStreetCatalog.ArenaHalfExtent) / SionStreetCatalog.TileSizeMeters), 0, SionStreetCatalog.TileGrid - 1);
                int tx1 = Math.Clamp((int)MathF.Floor((x1 + SionStreetCatalog.ArenaHalfExtent) / SionStreetCatalog.TileSizeMeters), 0, SionStreetCatalog.TileGrid - 1);
                int tz0 = Math.Clamp((int)MathF.Floor((z0 + SionStreetCatalog.ArenaHalfExtent) / SionStreetCatalog.TileSizeMeters), 0, SionStreetCatalog.TileGrid - 1);
                int tz1 = Math.Clamp((int)MathF.Floor((z1 + SionStreetCatalog.ArenaHalfExtent) / SionStreetCatalog.TileSizeMeters), 0, SionStreetCatalog.TileGrid - 1);
                int curbIntrude = 0;
                for (int tz = tz0; tz <= tz1; tz++)
                {
                    for (int tx = tx0; tx <= tx1; tx++)
                    {
                        if (!streets.TryGetTile(tx, tz, out var tile) || tile is null) continue;
                        for (int i = 0; i + 2 < tile.CwRenderIndices.Length; i += 3)
                        {
                            int i0 = tile.CwRenderIndices[i], i1 = tile.CwRenderIndices[i + 1], i2 = tile.CwRenderIndices[i + 2];
                            var c = tile.ColorsRgba[i0];
                            var surf = (SionStreetSurfaceClass)(int)MathF.Round(c.X * 255f);
                            var feat = (SionStreetFeatureMask)(int)MathF.Round(c.Y * 255f);
                            if ((feat & SionStreetFeatureMask.OuterSkirt) != 0) continue;
                            if (surf != SionStreetSurfaceClass.GraniteCurb && surf != SionStreetSurfaceClass.SidewalkGranite) continue;
                            Vector3 cen = (tile.Positions[i0] + tile.Positions[i1] + tile.Positions[i2]) / 3f;
                            if (cen.X < x0 || cen.X > x1 || cen.Z < z0 || cen.Z > z1) continue;
                            if (PointDeepInDeckUnion(decks, cen.X, cen.Y, cen.Z, 0.15f))
                                curbIntrude++;
                        }
                    }
                }
                Assert.Equal(0, curbIntrude);
            }

            // 2. Zero overlapping same-level road decks with |dy| > 0.10m inside Gare SBB, Tile(14,5), and motorway/dual-lane merge boxes
            foreach (var (tag, x0, x1, z0, z1) in new[] {
                ("Gare SBB", -415f, -390f, 512f, 536f),
                ("Tile(14,5) (1280,-429.4)", 1270f, 1295f, -440f, -415f),
                ("Tile(6,13) (-215.44,969.75)", -225f, -205f, 962f, 982f),
                ("Tile(11,10) (612.06,540.64)", 605f, 622f, 534f, 548f),
                ("Tile(13,8) (1106.45,20.91)", 1100f, 1118f, 12f, 28f),
                ("Tile(11,3) (765.09,-817.56)", 755f, 775f, -826f, -808f),
            })
            {
                var decks = CollectDecks(x0, x1, z0, z1);
                int diffHOvl = 0;
                foreach (var d in decks)
                {
                    float cx = (d.A.X + d.B.X + d.C.X) / 3f;
                    float cz = (d.A.Z + d.B.Z + d.C.Z) / 3f;
                    if (cx < x0 || cx > x1 || cz < z0 || cz > z1) continue;
                    foreach (var other in decks)
                    {
                        if (MathF.Abs(other.MeanY - d.MeanY) > 0.10f &&
                            MathF.Abs(other.MeanY - d.MeanY) < 3.0f &&
                            PointInTriangleXz(cx, cz, other.A, other.B, other.C))
                        {
                            diffHOvl++;
                        }
                    }
                }
                Assert.Equal(0, diffHOvl);
            }

            // 3. Tile(8,0) (99.36, -1519.67) and Tile(8,6) (95.51, -346.77) curb-bottom vertices weld <= 0.015m to adjacent deck
            foreach (var (cx, cz) in new[] { (99.36f, -1519.67f), (95.51f, -346.77f) })
            {
                int tx = Math.Clamp((int)MathF.Floor((cx + SionStreetCatalog.ArenaHalfExtent) / SionStreetCatalog.TileSizeMeters), 0, SionStreetCatalog.TileGrid - 1);
                int tz = Math.Clamp((int)MathF.Floor((cz + SionStreetCatalog.ArenaHalfExtent) / SionStreetCatalog.TileSizeMeters), 0, SionStreetCatalog.TileGrid - 1);
                Assert.True(streets.TryGetTile(tx, tz, out var tile) && tile is not null);
                var deckVerts = new List<Vector3>();
                for (int i = 0; i + 2 < tile!.CwRenderIndices.Length; i += 3)
                {
                    int i0 = tile.CwRenderIndices[i], i1 = tile.CwRenderIndices[i + 1], i2 = tile.CwRenderIndices[i + 2];
                    var c = tile.ColorsRgba[i0];
                    var surf = (SionStreetSurfaceClass)(int)MathF.Round(c.X * 255f);
                    var feat = (SionStreetFeatureMask)(int)MathF.Round(c.Y * 255f);
                    if ((feat & SionStreetFeatureMask.OuterSkirt) != 0 || !IsDeck(surf)) continue;
                    foreach (int vi in new[] { i0, i1, i2 })
                    {
                        Vector3 vp = tile.Positions[vi];
                        if (MathF.Sqrt((vp.X - cx) * (vp.X - cx) + (vp.Z - cz) * (vp.Z - cz)) < 2.5f)
                            deckVerts.Add(vp);
                    }
                }
                float maxSeamGap = 0f;
                for (int i = 0; i + 2 < tile.CwRenderIndices.Length; i += 3)
                {
                    int i0 = tile.CwRenderIndices[i], i1 = tile.CwRenderIndices[i + 1], i2 = tile.CwRenderIndices[i + 2];
                    var c = tile.ColorsRgba[i0];
                    var surf = (SionStreetSurfaceClass)(int)MathF.Round(c.X * 255f);
                    var feat = (SionStreetFeatureMask)(int)MathF.Round(c.Y * 255f);
                    if ((feat & SionStreetFeatureMask.OuterSkirt) != 0 || surf != SionStreetSurfaceClass.GraniteCurb) continue;
                    Vector3[] tri = { tile.Positions[i0], tile.Positions[i1], tile.Positions[i2] };
                    Vector3 cen = (tri[0] + tri[1] + tri[2]) / 3f;
                    if (MathF.Sqrt((cen.X - cx) * (cen.X - cx) + (cen.Z - cz) * (cen.Z - cz)) > 2.0f) continue;
                    Array.Sort(tri, (a, b) => a.Y.CompareTo(b.Y));
                    for (int k = 0; k < 2; k++)
                    {
                        foreach (var dv in deckVerts)
                        {
                            float dxz = MathF.Sqrt((tri[k].X - dv.X) * (tri[k].X - dv.X) + (tri[k].Z - dv.Z) * (tri[k].Z - dv.Z));
                            if (dxz < 0.015f)
                                maxSeamGap = MathF.Max(maxSeamGap, MathF.Abs(tri[k].Y - dv.Y));
                        }
                    }
                }
                Assert.True(maxSeamGap <= 0.015f, $"Curb seam gap near ({cx}, {cz}) exceeded 0.015m: {maxSeamGap:F4}m");
            }
        }

        private static float DistancePointToTriangleXz(float px, float pz, Vector3 a, Vector3 b, Vector3 c)
        {
            if (PointInTriangleXz(px, pz, a, b, c))
            {
                return 0f;
            }
            static float SegDist(float x, float z, float x0, float z0, float x1, float z1)
            {
                float dx = x1 - x0, dz = z1 - z0;
                float l2 = dx * dx + dz * dz;
                if (l2 <= 1e-12f) return MathF.Sqrt((x - x0) * (x - x0) + (z - z0) * (z - z0));
                float t = Math.Clamp(((x - x0) * dx + (z - z0) * dz) / l2, 0f, 1f);
                float qx = x0 + t * dx, qz = z0 + t * dz;
                return MathF.Sqrt((x - qx) * (x - qx) + (z - qz) * (z - qz));
            }
            return MathF.Min(
                SegDist(px, pz, a.X, a.Z, b.X, b.Z),
                MathF.Min(SegDist(px, pz, b.X, b.Z, c.X, c.Z), SegDist(px, pz, c.X, c.Z, a.X, a.Z)));
        }

        [Fact]
        public void SionStreets_GlobalBox3DCollisionParityAndZeroCurbIntrusionAcrossAllTiles()
        {
            var sion = SionMapLoader.Load();
            var streets = sion.Streets;
            const int grid = SionStreetCatalog.TileGrid;
            const float half = SionStreetCatalog.ArenaHalfExtent;
            const float tileSz = SionStreetCatalog.TileSizeMeters;
            const int cellN = 32;
            const float cellSz = tileSz / cellN;

            var colGrids = new List<(Vector3 A, Vector3 B, Vector3 C)>[grid, grid, cellN, cellN];
            var deckGrids = new List<(Vector3 A, Vector3 B, Vector3 C, float MeanY)>[grid, grid, cellN, cellN];

            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    if (!streets.TryGetTile(tx, tz, out var tile) || tile is null) continue;
                    float tx0 = -half + tx * tileSz;
                    float tz0 = -half + tz * tileSz;

                    for (int i = 0; i + 2 < tile.ColIndices.Length; i += 3)
                    {
                        Vector3 a = tile.ColPositions[tile.ColIndices[i]];
                        Vector3 b = tile.ColPositions[tile.ColIndices[i + 1]];
                        Vector3 c = tile.ColPositions[tile.ColIndices[i + 2]];
                        int cx0 = Math.Clamp((int)MathF.Floor((MathF.Min(a.X, MathF.Min(b.X, c.X)) - 0.2f - tx0) / cellSz), 0, cellN - 1);
                        int cx1 = Math.Clamp((int)MathF.Floor((MathF.Max(a.X, MathF.Max(b.X, c.X)) + 0.2f - tx0) / cellSz), 0, cellN - 1);
                        int cz0 = Math.Clamp((int)MathF.Floor((MathF.Min(a.Z, MathF.Min(b.Z, c.Z)) - 0.2f - tz0) / cellSz), 0, cellN - 1);
                        int cz1 = Math.Clamp((int)MathF.Floor((MathF.Max(a.Z, MathF.Max(b.Z, c.Z)) + 0.2f - tz0) / cellSz), 0, cellN - 1);
                        var tri = (a, b, c);
                        for (int cz = cz0; cz <= cz1; cz++)
                        {
                            for (int cx = cx0; cx <= cx1; cx++)
                            {
                                (colGrids[tx, tz, cx, cz] ??= new List<(Vector3, Vector3, Vector3)>()).Add(tri);
                            }
                        }
                    }

                    for (int i = 0; i + 2 < tile.CwRenderIndices.Length; i += 3)
                    {
                        int i0 = tile.CwRenderIndices[i], i1 = tile.CwRenderIndices[i + 1], i2 = tile.CwRenderIndices[i + 2];
                        var col = tile.ColorsRgba[i0];
                        var surf = (SionStreetSurfaceClass)(int)MathF.Round(col.X * 255f);
                        var feat = (SionStreetFeatureMask)(int)MathF.Round(col.Y * 255f);
                        if ((feat & SionStreetFeatureMask.OuterSkirt) != 0) continue;
                        if (surf != SionStreetSurfaceClass.Asphalt && surf != SionStreetSurfaceClass.OldTownPaves && surf != SionStreetSurfaceClass.PlazaPaves) continue;
                        Vector3 a = tile.Positions[i0], b = tile.Positions[i1], c = tile.Positions[i2];
                        float my = (a.Y + b.Y + c.Y) / 3f;
                        int cx0 = Math.Clamp((int)MathF.Floor((MathF.Min(a.X, MathF.Min(b.X, c.X)) - 0.2f - tx0) / cellSz), 0, cellN - 1);
                        int cx1 = Math.Clamp((int)MathF.Floor((MathF.Max(a.X, MathF.Max(b.X, c.X)) + 0.2f - tx0) / cellSz), 0, cellN - 1);
                        int cz0 = Math.Clamp((int)MathF.Floor((MathF.Min(a.Z, MathF.Min(b.Z, c.Z)) - 0.2f - tz0) / cellSz), 0, cellN - 1);
                        int cz1 = Math.Clamp((int)MathF.Floor((MathF.Max(a.Z, MathF.Max(b.Z, c.Z)) + 0.2f - tz0) / cellSz), 0, cellN - 1);
                        var dtri = (a, b, c, my);
                        for (int cz = cz0; cz <= cz1; cz++)
                        {
                            for (int cx = cx0; cx <= cx1; cx++)
                            {
                                (deckGrids[tx, tz, cx, cz] ??= new List<(Vector3, Vector3, Vector3, float)>()).Add(dtri);
                            }
                        }
                    }
                }
            }

            int uncoveredUrbanTris = 0;
            int colParityMismatches = 0;
            int globalCurbIntrude = 0;
            int globalSwIntrude = 0;
            const float inset = 0.15f;
            const float diag = inset * 0.70710678f;

            static bool StrictInTri(float sx, float sz, Vector3 a, Vector3 b, Vector3 c)
            {
                float v0x = c.X - a.X, v0z = c.Z - a.Z;
                float v1x = b.X - a.X, v1z = b.Z - a.Z;
                float v2x = sx - a.X, v2z = sz - a.Z;
                float d00 = v0x * v0x + v0z * v0z, d01 = v0x * v1x + v0z * v1z, d02 = v0x * v2x + v0z * v2z;
                float d11 = v1x * v1x + v1z * v1z, d12 = v1x * v2x + v1z * v2z;
                float denom = d00 * d11 - d01 * d01;
                if (MathF.Abs(denom) < 1e-9f) return false;
                float inv = 1f / denom;
                float u = (d11 * d02 - d01 * d12) * inv;
                float v = (d00 * d12 - d01 * d02) * inv;
                return u >= 0f && v >= 0f && (u + v) <= 1f;
            }

            bool DeckHitAt(float sx, float sz, float py)
            {
                int ntx = Math.Clamp((int)MathF.Floor((sx + half) / tileSz), 0, grid - 1);
                int ntz = Math.Clamp((int)MathF.Floor((sz + half) / tileSz), 0, grid - 1);
                int ncx = Math.Clamp((int)MathF.Floor((sx - (-half + ntx * tileSz)) / cellSz), 0, cellN - 1);
                int ncz = Math.Clamp((int)MathF.Floor((sz - (-half + ntz * tileSz)) / cellSz), 0, cellN - 1);
                var list = deckGrids[ntx, ntz, ncx, ncz];
                if (list is null) return false;
                foreach (var d in list)
                {
                    if (MathF.Abs(d.MeanY - py) < 1.8f && StrictInTri(sx, sz, d.A, d.B, d.C))
                        return true;
                }
                return false;
            }

            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    if (!streets.TryGetTile(tx, tz, out var tile) || tile is null) continue;
                    for (int i = 0; i + 2 < tile.CwRenderIndices.Length; i += 3)
                    {
                        int i0 = tile.CwRenderIndices[i], i1 = tile.CwRenderIndices[i + 1], i2 = tile.CwRenderIndices[i + 2];
                        var col = tile.ColorsRgba[i0];
                        var surf = (SionStreetSurfaceClass)(int)MathF.Round(col.X * 255f);
                        var feat = (SionStreetFeatureMask)(int)MathF.Round(col.Y * 255f);
                        if ((feat & SionStreetFeatureMask.OuterSkirt) != 0) continue;

                        Vector3 cen = (tile.Positions[i0] + tile.Positions[i1] + tile.Positions[i2]) / 3f;

                        if (surf == SionStreetSurfaceClass.Asphalt ||
                            surf == SionStreetSurfaceClass.OldTownPaves ||
                            surf == SionStreetSurfaceClass.SidewalkGranite ||
                            surf == SionStreetSurfaceClass.PlazaPaves)
                        {
                            float bestDy = float.PositiveInfinity;
                            float bestDist = float.PositiveInfinity;
                            for (int dtx = -1; dtx <= 1; dtx++)
                            {
                                int ntx = tx + dtx;
                                if ((uint)ntx >= grid) continue;
                                float ntx0 = -half + ntx * tileSz;
                                int cxMin = Math.Clamp((int)MathF.Floor((cen.X - 0.16f - ntx0) / cellSz), 0, cellN - 1);
                                int cxMax = Math.Clamp((int)MathF.Floor((cen.X + 0.16f - ntx0) / cellSz), 0, cellN - 1);
                                for (int dtz = -1; dtz <= 1; dtz++)
                                {
                                    int ntz = tz + dtz;
                                    if ((uint)ntz >= grid) continue;
                                    float ntz0 = -half + ntz * tileSz;
                                    int czMin = Math.Clamp((int)MathF.Floor((cen.Z - 0.16f - ntz0) / cellSz), 0, cellN - 1);
                                    int czMax = Math.Clamp((int)MathF.Floor((cen.Z + 0.16f - ntz0) / cellSz), 0, cellN - 1);
                                    for (int ncz = czMin; ncz <= czMax; ncz++)
                                    {
                                        for (int ncx = cxMin; ncx <= cxMax; ncx++)
                                        {
                                            var cList = colGrids[ntx, ntz, ncx, ncz];
                                            if (cList is null) continue;
                                            foreach (var ct in cList)
                                            {
                                                float d = DistancePointToTriangleXz(cen.X, cen.Z, ct.A, ct.B, ct.C);
                                                if (d < bestDist) bestDist = d;
                                                if (d <= 1e-3f)
                                                {
                                                    float v0x = ct.C.X - ct.A.X, v0z = ct.C.Z - ct.A.Z;
                                                    float v1x = ct.B.X - ct.A.X, v1z = ct.B.Z - ct.A.Z;
                                                    float v2x = cen.X - ct.A.X, v2z = cen.Z - ct.A.Z;
                                                    float d00 = v0x * v0x + v0z * v0z, d01 = v0x * v1x + v0z * v1z, d02 = v0x * v2x + v0z * v2z;
                                                    float d11 = v1x * v1x + v1z * v1z, d12 = v1x * v2x + v1z * v2z;
                                                    float denom = d00 * d11 - d01 * d01;
                                                    if (MathF.Abs(denom) > 1e-9f)
                                                    {
                                                        float inv = 1f / denom;
                                                        float u = (d11 * d02 - d01 * d12) * inv;
                                                        float v = (d00 * d12 - d01 * d02) * inv;
                                                        float cy = ct.A.Y + u * (ct.C.Y - ct.A.Y) + v * (ct.B.Y - ct.A.Y);
                                                        bestDy = MathF.Min(bestDy, MathF.Abs(cy - cen.Y));
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                            if (float.IsPositiveInfinity(bestDy))
                            {
                                if (bestDist > 0.15f) uncoveredUrbanTris++;
                            }
                            else if (bestDy > 0.15f)
                            {
                                colParityMismatches++;
                            }
                        }

                        if (surf == SionStreetSurfaceClass.GraniteCurb || surf == SionStreetSurfaceClass.SidewalkGranite)
                        {
                            bool deepInDeck = DeckHitAt(cen.X, cen.Z, cen.Y)
                                && DeckHitAt(cen.X - inset, cen.Z, cen.Y) && DeckHitAt(cen.X + inset, cen.Z, cen.Y)
                                && DeckHitAt(cen.X, cen.Z - inset, cen.Y) && DeckHitAt(cen.X, cen.Z + inset, cen.Y)
                                && DeckHitAt(cen.X - diag, cen.Z - diag, cen.Y) && DeckHitAt(cen.X + diag, cen.Z - diag, cen.Y)
                                && DeckHitAt(cen.X - diag, cen.Z + diag, cen.Y) && DeckHitAt(cen.X + diag, cen.Z + diag, cen.Y);
                            if (deepInDeck)
                            {
                                if (surf == SionStreetSurfaceClass.GraniteCurb) globalCurbIntrude++;
                                else globalSwIntrude++;
                            }
                        }
                    }
                }
            }

            Assert.Equal(0, uncoveredUrbanTris);
            Assert.Equal(0, colParityMismatches);
            Assert.Equal(0, globalCurbIntrude);
            Assert.Equal(0, globalSwIntrude);
        }

        private static float TriangleOverlapAreaXz(Vector2 a0, Vector2 a1, Vector2 a2, Vector2 b0, Vector2 b1, Vector2 b2)
        {
            static double Cross2(double ux, double uy, double vx, double vy) => ux * vy - uy * vx;

            double ox = a0.X, oy = a0.Y;
            double ax0 = 0.0, ay0 = 0.0;
            double ax1 = a1.X - ox, ay1 = a1.Y - oy;
            double ax2 = a2.X - ox, ay2 = a2.Y - oy;
            double bx0 = b0.X - ox, by0 = b0.Y - oy;
            double bx1 = b1.X - ox, by1 = b1.Y - oy;
            double bx2 = b2.X - ox, by2 = b2.Y - oy;

            double sa = Cross2(ax1, ay1, ax2, ay2);
            if (Math.Abs(sa) <= 1e-8) return 0f;
            if (sa < 0.0) (ax1, ay1, ax2, ay2) = (ax2, ay2, ax1, ay1);

            double sb = Cross2(bx1 - bx0, by1 - by0, bx2 - bx0, by2 - by0);
            if (Math.Abs(sb) <= 1e-8) return 0f;
            if (sb < 0.0) (bx1, by1, bx2, by2) = (bx2, by2, bx1, by1);

            Span<double> bufAx = stackalloc double[8];
            Span<double> bufAy = stackalloc double[8];
            Span<double> bufBx = stackalloc double[8];
            Span<double> bufBy = stackalloc double[8];
            bufAx[0] = bx0; bufAy[0] = by0;
            bufAx[1] = bx1; bufAy[1] = by1;
            bufAx[2] = bx2; bufAy[2] = by2;
            int cnt = 3;

            Span<double> clipX = stackalloc double[3] { ax0, ax1, ax2 };
            Span<double> clipY = stackalloc double[3] { ay0, ay1, ay2 };
            for (int e = 0; e < 3; e++)
            {
                if (cnt < 3) return 0f;
                double e0x = clipX[e], e0y = clipY[e];
                double e1x = clipX[(e + 1) % 3], e1y = clipY[(e + 1) % 3];
                double edx = e1x - e0x, edy = e1y - e0y;
                int outCnt = 0;
                double prevX = bufAx[cnt - 1], prevY = bufAy[cnt - 1];
                double prevD = Cross2(edx, edy, prevX - e0x, prevY - e0y);
                for (int i = 0; i < cnt; i++)
                {
                    double curX = bufAx[i], curY = bufAy[i];
                    double curD = Cross2(edx, edy, curX - e0x, curY - e0y);
                    if (curD >= 0.0)
                    {
                        if (prevD < 0.0)
                        {
                            double t = prevD / (prevD - curD);
                            bufBx[outCnt] = prevX + (curX - prevX) * t;
                            bufBy[outCnt] = prevY + (curY - prevY) * t;
                            outCnt++;
                        }
                        bufBx[outCnt] = curX;
                        bufBy[outCnt] = curY;
                        outCnt++;
                    }
                    else if (prevD >= 0.0)
                    {
                        double t = prevD / (prevD - curD);
                        bufBx[outCnt] = prevX + (curX - prevX) * t;
                        bufBy[outCnt] = prevY + (curY - prevY) * t;
                        outCnt++;
                    }
                    prevX = curX;
                    prevY = curY;
                    prevD = curD;
                }
                for (int i = 0; i < outCnt; i++)
                {
                    bufAx[i] = bufBx[i];
                    bufAy[i] = bufBy[i];
                }
                cnt = outCnt;
            }

            if (cnt < 3) return 0f;
            double area2 = 0.0;
            for (int i = 0; i < cnt; i++)
            {
                int j = (i + 1) % cnt;
                area2 += bufAx[i] * bufAy[j] - bufAx[j] * bufAy[i];
            }
            return (float)(0.5 * Math.Abs(area2));
        }

        [Fact]
        public void SionStreets_GlobalZeroSameLevelDeckOverlapsAndCrosswalkFoldovers()
        {
            var sion = SionMapLoader.Load();
            var streets = sion.Streets;
            const int grid = SionStreetCatalog.TileGrid;
            const float half = SionStreetCatalog.ArenaHalfExtent;
            const float tileSz = SionStreetCatalog.TileSizeMeters;
            const int cellN = 32;
            const float cellSz = tileSz / cellN;

            var tris = new List<(Vector2 P0, Vector2 P1, Vector2 P2, float MeanY, bool IsCw, float MinX, float MaxX, float MinZ, float MaxZ, int Cx0, int Cx1, int Cz0, int Cz1)>(100_000);
            var cellGrid = new List<int>[grid * cellN, grid * cellN];

            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    if (!streets.TryGetTile(tx, tz, out var tile) || tile is null) continue;
                    for (int i = 0; i + 2 < tile.CwRenderIndices.Length; i += 3)
                    {
                        int i0 = tile.CwRenderIndices[i], i1 = tile.CwRenderIndices[i + 1], i2 = tile.CwRenderIndices[i + 2];
                        var col = tile.ColorsRgba[i0];
                        var surf = (SionStreetSurfaceClass)(int)MathF.Round(col.X * 255f);
                        var feat = (SionStreetFeatureMask)(int)MathF.Round(col.Y * 255f);
                        if ((feat & SionStreetFeatureMask.OuterSkirt) != 0) continue;
                        if (surf != SionStreetSurfaceClass.Asphalt && surf != SionStreetSurfaceClass.OldTownPaves && surf != SionStreetSurfaceClass.PlazaPaves) continue;

                        Vector3 a = tile.Positions[i0], b = tile.Positions[i1], c = tile.Positions[i2];
                        float minX = MathF.Min(a.X, MathF.Min(b.X, c.X));
                        float maxX = MathF.Max(a.X, MathF.Max(b.X, c.X));
                        float minZ = MathF.Min(a.Z, MathF.Min(b.Z, c.Z));
                        float maxZ = MathF.Max(a.Z, MathF.Max(b.Z, c.Z));
                        int cx0 = Math.Clamp((int)MathF.Floor((minX + half) / cellSz), 0, grid * cellN - 1);
                        int cx1 = Math.Clamp((int)MathF.Floor((maxX + half) / cellSz), 0, grid * cellN - 1);
                        int cz0 = Math.Clamp((int)MathF.Floor((minZ + half) / cellSz), 0, grid * cellN - 1);
                        int cz1 = Math.Clamp((int)MathF.Floor((maxZ + half) / cellSz), 0, grid * cellN - 1);
                        bool isCw = (feat & (SionStreetFeatureMask.CrosswalkEndA | SionStreetFeatureMask.CrosswalkEndB)) != 0;
                        int idx = tris.Count;
                        tris.Add((new Vector2(a.X, a.Z), new Vector2(b.X, b.Z), new Vector2(c.X, c.Z), (a.Y + b.Y + c.Y) / 3f, isCw, minX, maxX, minZ, maxZ, cx0, cx1, cz0, cz1));
                        for (int cz = cz0; cz <= cz1; cz++)
                        {
                            for (int cx = cx0; cx <= cx1; cx++)
                            {
                                (cellGrid[cx, cz] ??= new List<int>()).Add(idx);
                            }
                        }
                    }
                }
            }

            int[] seenStamp = new int[tris.Count];
            Array.Fill(seenStamp, -1);
            int crosswalkOverlapPairs = 0;
            int verticalStepOverlapPairs = 0;
            int sameLevelZFightPairs = 0;

            for (int i = 0; i < tris.Count; i++)
            {
                var ti = tris[i];
                for (int cz = ti.Cz0; cz <= ti.Cz1; cz++)
                {
                    for (int cx = ti.Cx0; cx <= ti.Cx1; cx++)
                    {
                        var bucket = cellGrid[cx, cz];
                        if (bucket is null) continue;
                        foreach (int j in bucket)
                        {
                            if (j <= i || seenStamp[j] == i) continue;
                            seenStamp[j] = i;
                            var tj = tris[j];
                            if (ti.MaxX < tj.MinX || tj.MaxX < ti.MinX || ti.MaxZ < tj.MinZ || tj.MaxZ < ti.MinZ) continue;
                            float dy = MathF.Abs(ti.MeanY - tj.MeanY);
                            if (dy >= 3.0f) continue;
                            float area = TriangleOverlapAreaXz(ti.P0, ti.P1, ti.P2, tj.P0, tj.P1, tj.P2);
                            if (area > 0.05f)
                            {
                                if (ti.IsCw || tj.IsCw) crosswalkOverlapPairs++;
                                if (dy > 0.10f) verticalStepOverlapPairs++;
                                else sameLevelZFightPairs++;
                            }
                        }
                    }
                }
            }

            Assert.Equal(0, crosswalkOverlapPairs);
            Assert.Equal(0, verticalStepOverlapPairs);
            Assert.Equal(0, sameLevelZFightPairs);
        }

        [Fact]
        public void SionStreets_ZeroDownwardFacingGraniteCurbs()
        {
            var sion = SionMapLoader.Load();
            var streets = sion.Streets;
            int invCurbDown = 0;
            float minCurbNy = 1f;

            for (int tz = 0; tz < SionStreetCatalog.TileGrid; tz++)
            {
                for (int tx = 0; tx < SionStreetCatalog.TileGrid; tx++)
                {
                    if (!streets.TryGetTile(tx, tz, out var tile) || tile is null) continue;
                    // CwRenderIndices is CW for Godot cull_back (swapped i1/i2 vs outward CCW).
                    for (int i = 0; i + 2 < tile.CwRenderIndices.Length; i += 3)
                    {
                        int i0 = tile.CwRenderIndices[i];
                        int i1 = tile.CwRenderIndices[i + 2];
                        int i2 = tile.CwRenderIndices[i + 1];

                        var col = tile.ColorsRgba[i0];
                        var surf = (SionStreetSurfaceClass)(int)MathF.Round(col.X * 255f);
                        var feat = (SionStreetFeatureMask)(int)MathF.Round(col.Y * 255f);
                        if ((feat & SionStreetFeatureMask.OuterSkirt) != 0 || surf != SionStreetSurfaceClass.GraniteCurb)
                        {
                            continue;
                        }

                        Vector3 e1 = tile.Positions[i1] - tile.Positions[i0];
                        Vector3 e2 = tile.Positions[i2] - tile.Positions[i0];
                        Vector3 cross = Vector3.Cross(e1, e2);
                        float len = cross.Length();
                        if (len <= 1e-6f) continue;

                        float ny = cross.Y / len;
                        if (ny < minCurbNy) minCurbNy = ny;
                        if (ny < -0.10f) invCurbDown++;
                    }
                }
            }

            Assert.Equal(0, invCurbDown);
            Assert.True(minCurbNy >= -0.10f, $"Minimum GraniteCurb normal Y was {minCurbNy:F4}");
        }

        [Fact]
        public void SionStreets_BusStopZigzagsArePerSideAndClearOfEdgeLinesAndCrosswalks()
        {
            var sion = SionMapLoader.Load();
            var streets = sion.Streets;

            int busZigzagTris = 0;
            int zigzagWithEdgeLine = 0;
            int zigzagWithCrosswalk = 0;
            int zigzagWithBlueZone = 0;
            int blueZoneWithEdgeLine = 0;
            int leftBusTris = 0;
            int rightBusTris = 0;
            var busPts = new List<(float X, float Z, int Side)>();
            int grandPontApronTris = 0;

            for (int tz = 0; tz < SionStreetCatalog.TileGrid; tz++)
            {
                for (int tx = 0; tx < SionStreetCatalog.TileGrid; tx++)
                {
                    if (!streets.TryGetTile(tx, tz, out var tile) || tile is null) continue;
                    for (int i = 0; i + 2 < tile.CwRenderIndices.Length; i += 3)
                    {
                        int i0 = tile.CwRenderIndices[i];
                        int i1 = tile.CwRenderIndices[i + 1];
                        int i2 = tile.CwRenderIndices[i + 2];
                        var col = tile.ColorsRgba[i0];
                        var surf = (SionStreetSurfaceClass)(int)MathF.Round(col.X * 255f);
                        var feat = (SionStreetFeatureMask)(int)MathF.Round(col.Y * 255f);
                        if ((feat & SionStreetFeatureMask.OuterSkirt) != 0) continue;

                        Vector3 cen = (tile.Positions[i0] + tile.Positions[i1] + tile.Positions[i2]) / 3f;

                        // Check Rue du Grand-Pont urban sidewalk-to-building infill apron east of carriageway (x in [-179, -173], z in [-292, -262])
                        if ((surf == SionStreetSurfaceClass.OldTownPaves || surf == SionStreetSurfaceClass.PlazaPaves) &&
                            cen.X >= -179.0f && cen.X <= -173.0f && cen.Z >= -292.0f && cen.Z <= -262.0f)
                        {
                            grandPontApronTris++;
                        }

                        if ((feat & SionStreetFeatureMask.BusZigzag) != 0)
                        {
                            busZigzagTris++;
                            if ((feat & SionStreetFeatureMask.ContinuousEdgeLine) != 0) zigzagWithEdgeLine++;
                            if ((feat & (SionStreetFeatureMask.CrosswalkEndA | SionStreetFeatureMask.CrosswalkEndB)) != 0) zigzagWithCrosswalk++;
                            if ((feat & SionStreetFeatureMask.BlueZone) != 0) zigzagWithBlueZone++;

                            float meanV = (tile.Uvs[i0].Y + tile.Uvs[i1].Y + tile.Uvs[i2].Y) / 3f;
                            int side = meanV < 0f ? -1 : 1;
                            if (side < 0) leftBusTris++; else rightBusTris++;
                            busPts.Add((cen.X, cen.Z, side));
                        }

                        if ((feat & SionStreetFeatureMask.BlueZone) != 0 &&
                            (feat & SionStreetFeatureMask.ContinuousEdgeLine) != 0)
                        {
                            blueZoneWithEdgeLine++;
                        }
                    }
                }
            }

            Assert.True(busZigzagTris > 20, $"Expected > 20 per-side bus-stop zigzag triangles, got {busZigzagTris}");
            Assert.Equal(0, zigzagWithEdgeLine);
            Assert.Equal(0, zigzagWithCrosswalk);
            Assert.Equal(0, zigzagWithBlueZone);
            Assert.Equal(0, blueZoneWithEdgeLine);
            Assert.True(leftBusTris > 0 && rightBusTris > 0,
                $"Expected both left ({leftBusTris}) and right ({rightBusTris}) single-side bus stops across Sion");

            // Verify per-side attribution: the vast majority of bus-stop triangles must NOT have a mirrored opposite-side zigzag within 5m
            int pairedOpposite = 0;
            for (int i = 0; i < busPts.Count; i++)
            {
                var a = busPts[i];
                for (int j = 0; j < busPts.Count; j++)
                {
                    var b = busPts[j];
                    if (a.Side == b.Side) continue;
                    float dx = a.X - b.X;
                    float dz = a.Z - b.Z;
                    if (dx * dx + dz * dz < 5.0f * 5.0f)
                    {
                        pairedOpposite++;
                        break;
                    }
                }
            }
            float singleSidedRatio = 1f - (pairedOpposite / (float)Math.Max(1, busPts.Count));
            Assert.True(singleSidedRatio >= 0.70f,
                $"Expected >= 70% strictly single-sided bus-stop zigzag triangles (no symmetric mirroring), got {singleSidedRatio:P1} ({pairedOpposite}/{busPts.Count} paired)");

            Assert.True(grandPontApronTris > 0,
                "Expected Rue du Grand-Pont sidewalk-to-building infill apron pavers between sidewalk and corner building plinth");
        }

        [Fact]
        public void SionStreets_UrbanApronAndPaverVerticesHaveZeroSharedXzHeightTears()
        {
            var sion = SionMapLoader.Load();
            var streets = sion.Streets;

            const float cell5cm = 0.05f;
            const float r5Sq = cell5cm * cell5cm;

            var apronRGrid = new Dictionary<(int Gx, int Gz), List<Vector3>>();
            var apronCGrid = new Dictionary<(int Gx, int Gz), List<Vector3>>();
            var swRGrid = new Dictionary<(int Gx, int Gz), List<Vector3>>();
            var swCGrid = new Dictionary<(int Gx, int Gz), List<Vector3>>();
            var apronRVerts = new List<Vector3>(32_000);
            var apronCVerts = new List<Vector3>(32_000);

            int apronTriCount = 0;
            int apronSteepTris = 0;
            float minApronNy = 1f;

            static void AddToGrid(Dictionary<(int, int), List<Vector3>> grid, Vector3 p)
            {
                var k = ((int)MathF.Floor(p.X / cell5cm), (int)MathF.Floor(p.Z / cell5cm));
                if (!grid.TryGetValue(k, out var list))
                {
                    list = new List<Vector3>(4);
                    grid[k] = list;
                }
                list.Add(p);
            }

            for (int tz = 0; tz < SionStreetCatalog.TileGrid; tz++)
            {
                for (int tx = 0; tx < SionStreetCatalog.TileGrid; tx++)
                {
                    if (!streets.TryGetTile(tx, tz, out var tile) || tile is null) continue;

                    var localApronKeys = new HashSet<(int, int)>();
                    var localSwKeys = new HashSet<(int, int)>();
                    var seenApronVi = new HashSet<int>();
                    var seenSwVi = new HashSet<int>();

                    for (int i = 0; i + 2 < tile.CwRenderIndices.Length; i += 3)
                    {
                        int i0 = tile.CwRenderIndices[i];
                        int i1 = tile.CwRenderIndices[i + 2];
                        int i2 = tile.CwRenderIndices[i + 1];
                        var col = tile.ColorsRgba[i0];
                        var surf = (SionStreetSurfaceClass)(int)MathF.Round(col.X * 255f);
                        var feat = (SionStreetFeatureMask)(int)MathF.Round(col.Y * 255f);
                        int hwDm = (int)MathF.Round(col.W * 255f);
                        if ((feat & SionStreetFeatureMask.OuterSkirt) != 0) continue;

                        if (surf == SionStreetSurfaceClass.SidewalkGranite)
                        {
                            for (int k = 0; k < 3; k++)
                            {
                                int vi = tile.CwRenderIndices[i + k];
                                if (!seenSwVi.Add(vi)) continue;
                                Vector3 p = tile.Positions[vi];
                                AddToGrid(swRGrid, p);
                                localSwKeys.Add(((int)MathF.Floor(p.X / cell5cm), (int)MathF.Floor(p.Z / cell5cm)));
                            }
                            continue;
                        }

                        if ((surf == SionStreetSurfaceClass.OldTownPaves || surf == SionStreetSurfaceClass.PlazaPaves) && hwDm == 40)
                        {
                            apronTriCount++;
                            Vector3 e1 = tile.Positions[i1] - tile.Positions[i0];
                            Vector3 e2 = tile.Positions[i2] - tile.Positions[i0];
                            Vector3 cr = Vector3.Cross(e1, e2);
                            float len = cr.Length();
                            if (len > 1e-6f)
                            {
                                float ny = cr.Y / len;
                                if (ny < minApronNy) minApronNy = ny;
                                if (ny < 0.70f) apronSteepTris++;
                            }

                            for (int k = 0; k < 3; k++)
                            {
                                int vi = tile.CwRenderIndices[i + k];
                                if (!seenApronVi.Add(vi)) continue;
                                Vector3 p = tile.Positions[vi];
                                apronRVerts.Add(p);
                                AddToGrid(apronRGrid, p);
                                localApronKeys.Add(((int)MathF.Floor(p.X / cell5cm), (int)MathF.Floor(p.Z / cell5cm)));
                            }
                        }
                    }

                    // Match collision vertices belonging to aprons and sidewalks via exact render vertex proximity (<= 2cm XZ & <= 3cm Y)
                    for (int i = 0; i < tile.ColPositions.Length; i++)
                    {
                        Vector3 cp = tile.ColPositions[i];
                        int gx = (int)MathF.Floor(cp.X / cell5cm);
                        int gz = (int)MathF.Floor(cp.Z / cell5cm);
                        bool matchedApron = false;
                        for (int dx = -1; dx <= 1 && !matchedApron; dx++)
                        {
                            for (int dz = -1; dz <= 1 && !matchedApron; dz++)
                            {
                                if (!localApronKeys.Contains((gx + dx, gz + dz))) continue;
                                if (!apronRGrid.TryGetValue((gx + dx, gz + dz), out var alist)) continue;
                                foreach (var ap in alist)
                                {
                                    float d2 = (cp.X - ap.X) * (cp.X - ap.X) + (cp.Z - ap.Z) * (cp.Z - ap.Z);
                                    if (d2 <= 0.02f * 0.02f && MathF.Abs(cp.Y - ap.Y) <= 0.03f)
                                    {
                                        apronCVerts.Add(cp);
                                        AddToGrid(apronCGrid, cp);
                                        matchedApron = true;
                                        break;
                                    }
                                }
                            }
                        }
                        if (matchedApron) continue;

                        bool matchedSw = false;
                        for (int dx = -1; dx <= 1 && !matchedSw; dx++)
                        {
                            for (int dz = -1; dz <= 1 && !matchedSw; dz++)
                            {
                                if (!localSwKeys.Contains((gx + dx, gz + dz))) continue;
                                if (!swRGrid.TryGetValue((gx + dx, gz + dz), out var slist)) continue;
                                foreach (var sp in slist)
                                {
                                    float d2 = (cp.X - sp.X) * (cp.X - sp.X) + (cp.Z - sp.Z) * (cp.Z - sp.Z);
                                    if (d2 <= 0.02f * 0.02f && MathF.Abs(cp.Y - sp.Y) <= 0.03f)
                                    {
                                        AddToGrid(swCGrid, cp);
                                        matchedSw = true;
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }
            }

            int interApronRenderTears5cm = 0;
            int interApronColTears5cm = 0;
            int apronSwRenderSteps5cm = 0;
            int apronSwColSteps5cm = 0;
            float maxApronTear5cm = 0f;
            float maxSwStep5cm = 0f;

            foreach (var p in apronRVerts)
            {
                int gx = (int)MathF.Floor(p.X / cell5cm);
                int gz = (int)MathF.Floor(p.Z / cell5cm);
                for (int dx = -1; dx <= 1; dx++)
                {
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        if (apronRGrid.TryGetValue((gx + dx, gz + dz), out var alist))
                        {
                            foreach (var o in alist)
                            {
                                float d2 = (p.X - o.X) * (p.X - o.X) + (p.Z - o.Z) * (p.Z - o.Z);
                                if (d2 <= r5Sq)
                                {
                                    float dy = MathF.Abs(p.Y - o.Y);
                                    if (dy < 3.0f && dy > maxApronTear5cm) maxApronTear5cm = dy;
                                    if (dy > 0.05f && dy < 3.0f) interApronRenderTears5cm++;
                                }
                            }
                        }
                        if (swRGrid.TryGetValue((gx + dx, gz + dz), out var slist))
                        {
                            foreach (var s in slist)
                            {
                                float d2 = (p.X - s.X) * (p.X - s.X) + (p.Z - s.Z) * (p.Z - s.Z);
                                if (d2 <= r5Sq)
                                {
                                    float dy = MathF.Abs(p.Y - s.Y);
                                    if (dy < 3.0f && dy > maxSwStep5cm) maxSwStep5cm = dy;
                                    if (dy > 0.15f && dy < 3.0f) apronSwRenderSteps5cm++;
                                }
                            }
                        }
                    }
                }
            }

            foreach (var p in apronCVerts)
            {
                int gx = (int)MathF.Floor(p.X / cell5cm);
                int gz = (int)MathF.Floor(p.Z / cell5cm);
                for (int dx = -1; dx <= 1; dx++)
                {
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        if (apronCGrid.TryGetValue((gx + dx, gz + dz), out var alist))
                        {
                            foreach (var o in alist)
                            {
                                float d2 = (p.X - o.X) * (p.X - o.X) + (p.Z - o.Z) * (p.Z - o.Z);
                                if (d2 <= r5Sq)
                                {
                                    float dy = MathF.Abs(p.Y - o.Y);
                                    if (dy < 3.0f && dy > maxApronTear5cm) maxApronTear5cm = dy;
                                    if (dy > 0.05f && dy < 3.0f) interApronColTears5cm++;
                                }
                            }
                        }
                        if (swCGrid.TryGetValue((gx + dx, gz + dz), out var slist))
                        {
                            foreach (var s in slist)
                            {
                                float d2 = (p.X - s.X) * (p.X - s.X) + (p.Z - s.Z) * (p.Z - s.Z);
                                if (d2 <= r5Sq)
                                {
                                    float dy = MathF.Abs(p.Y - s.Y);
                                    if (dy < 3.0f && dy > maxSwStep5cm) maxSwStep5cm = dy;
                                    if (dy > 0.15f && dy < 3.0f) apronSwColSteps5cm++;
                                }
                            }
                        }
                    }
                }
            }

            Assert.True(apronTriCount > 1000, $"Expected > 1000 urban infill apron triangles, got {apronTriCount}");
            Assert.True(apronSteepTris == 0, $"Found {apronSteepTris} urban apron triangles steeper than 45 deg (min_ny={minApronNy:F3})");
            Assert.True(interApronRenderTears5cm == 0, $"Found {interApronRenderTears5cm / 2} inter-apron render tears > 0.05m within <= 5cm XZ (max={maxApronTear5cm:F4}m)");
            Assert.True(interApronColTears5cm == 0, $"Found {interApronColTears5cm / 2} inter-apron collision tears > 0.05m within <= 5cm XZ (max={maxApronTear5cm:F4}m)");
            Assert.True(apronSwRenderSteps5cm == 0, $"Found {apronSwRenderSteps5cm} apron-to-sidewalk render steps > 0.15m within <= 5cm XZ (max={maxSwStep5cm:F4}m)");
            Assert.True(apronSwColSteps5cm == 0, $"Found {apronSwColSteps5cm} apron-to-sidewalk collision steps > 0.15m within <= 5cm XZ (max={maxSwStep5cm:F4}m)");
        }

        [Fact]
        public void SionStreets_SteelRailTimberAndUnderpassBallastAreSmoothAcrossFilledTrenchesAndLaBorgneBridge()
        {
            var sion = SionMapLoader.Load();
            var streets = sion.Streets;
            var terrain = TerrainField.LoadSharedHeightmap(
                sion.Metadata.SizeMeters, sion.Metadata.GridRes, sion.Metadata.TileGrid,
                sion.BaseDem, sion.BaseDemMinY, sion.BaseDemScale,
                sion.Metadata.MinY, sion.Metadata.MaxY);

            var underpassBoxes = new (float X0, float X1, float Z0, float Z1)[]
            {
                (-410f, -370f, 510f, 580f), // Rue de la Blancherie
                (-730f, -695f, 620f, 655f), // Rue des Creusets
                ( 495f,  545f, -105f, -65f), // Vissigen East Rail
                (-305f, -260f, 525f, 565f), // Gare SBB
            };

            int timberTris = 0;
            float maxTimberSlopeDeg = 0f;
            float maxTimberTriDy = 0f;
            float maxUnderpassBallastSlopeDeg = 0f;
            int borgneColTris = 0;
            float minBorgneColY = float.PositiveInfinity;

            for (int tz = 0; tz < SionStreetCatalog.TileGrid; tz++)
            {
                for (int tx = 0; tx < SionStreetCatalog.TileGrid; tx++)
                {
                    if (!streets.TryGetTile(tx, tz, out var tile) || tile is null) continue;

                    for (int i = 0; i + 2 < tile.CwRenderIndices.Length; i += 3)
                    {
                        int i0 = tile.CwRenderIndices[i], i1 = tile.CwRenderIndices[i + 1], i2 = tile.CwRenderIndices[i + 2];
                        var c = tile.ColorsRgba[i0];
                        var surf = (SionStreetSurfaceClass)(int)MathF.Round(c.X * 255f);
                        var feat = (SionStreetFeatureMask)(int)MathF.Round(c.Y * 255f);
                        if (surf != SionStreetSurfaceClass.SteelRailTimber && surf != SionStreetSurfaceClass.RailBallast)
                        {
                            continue;
                        }

                        Vector3 p0 = tile.Positions[i0], p1 = tile.Positions[i1], p2 = tile.Positions[i2];
                        Vector3 n = Vector3.Cross(p1 - p0, p2 - p0);
                        float nLen = n.Length();
                        if (nLen <= 1e-6f) continue;

                        float ny = Math.Clamp(MathF.Abs(n.Y) / nLen, 0f, 1f);
                        float slopeDeg = MathF.Acos(ny) * (180f / MathF.PI);

                        if (surf == SionStreetSurfaceClass.SteelRailTimber)
                        {
                            timberTris++;
                            maxTimberSlopeDeg = MathF.Max(maxTimberSlopeDeg, slopeDeg);
                            float minY = MathF.Min(p0.Y, MathF.Min(p1.Y, p2.Y));
                            float maxY = MathF.Max(p0.Y, MathF.Max(p1.Y, p2.Y));
                            maxTimberTriDy = MathF.Max(maxTimberTriDy, maxY - minY);
                        }
                        else if ((feat & SionStreetFeatureMask.OuterSkirt) == 0)
                        {
                            Vector3 cen = (p0 + p1 + p2) / 3f;
                            foreach (var box in underpassBoxes)
                            {
                                if (cen.X >= box.X0 && cen.X <= box.X1 && cen.Z >= box.Z0 && cen.Z <= box.Z1)
                                {
                                    maxUnderpassBallastSlopeDeg = MathF.Max(maxUnderpassBallastSlopeDeg, slopeDeg);
                                }
                            }
                        }
                    }

                    for (int i = 0; i + 2 < tile.ColIndices.Length; i += 3)
                    {
                        Vector3 p0 = tile.ColPositions[tile.ColIndices[i]];
                        Vector3 p1 = tile.ColPositions[tile.ColIndices[i + 1]];
                        Vector3 p2 = tile.ColPositions[tile.ColIndices[i + 2]];
                        Vector3 cen = (p0 + p1 + p2) / 3f;
                        if (cen.X >= 515f && cen.X <= 535f && cen.Z >= 380f && cen.Z <= 394f)
                        {
                            borgneColTris++;
                            minBorgneColY = MathF.Min(minBorgneColY, cen.Y);
                        }
                    }
                }
            }

            Assert.True(timberTris > 1000, $"Expected > 1000 SteelRailTimber triangles, got {timberTris}");
            Assert.True(maxTimberSlopeDeg <= 12.0f, $"Expected SteelRailTimber max slope <= 12.0 deg, got {maxTimberSlopeDeg:F2} deg");
            Assert.True(maxTimberTriDy <= 0.85f, $"Expected SteelRailTimber max tri dy <= 0.85m, got {maxTimberTriDy:F3}m");
            Assert.True(maxUnderpassBallastSlopeDeg <= 45.0f, $"Expected underpass RailBallast max slope <= 45.0 deg, got {maxUnderpassBallastSlopeDeg:F2} deg");
            Assert.True(borgneColTris >= 1 && minBorgneColY >= 7.5f,
                $"Expected elevated La Borgne 3D rail bridge collision deck >= 7.5m, got tris={borgneColTris}, minY={minBorgneColY:F2}m");
            Assert.True(terrain.SampleHeight(525.7f, 386.7f) < 2.0f,
                "Expected La Borgne riverbed to remain open (< 2.0m) underneath the 3D rail bridge deck");
        }

        [Fact]
        public void Cut67b_VisualShavedDem_EliminatesGroundDoritosInOldTownAndPlanta()
        {
            var sion = SionMapLoader.Load();
            var streets = sion.Streets;
            int res = sion.Metadata.GridRes;
            float sizeM = sion.Metadata.SizeMeters;
            float half = sizeM * 0.5f;
            float minY = sion.BaseDemMinY;
            float scale = sion.BaseDemScale;
            ushort[] shaved = streets.BuildVisualShavedDem(sion.BaseDem, res, minY, scale, sizeM);

            Assert.Equal(sion.BaseDem.Length, shaved.Length);

            int CountVisualSpikes(float xMin, float xMax, float zMin, float zMax, out float maxPokeM)
            {
                int spikes = 0;
                maxPokeM = 0f;
                int x0 = Math.Clamp((int)MathF.Floor((xMin + half) / sizeM * (res - 1)), 0, res - 1);
                int x1 = Math.Clamp((int)MathF.Ceiling((xMax + half) / sizeM * (res - 1)), 0, res - 1);
                int z0 = Math.Clamp((int)MathF.Floor((zMin + half) / sizeM * (res - 1)), 0, res - 1);
                int z1 = Math.Clamp((int)MathF.Ceiling((zMax + half) / sizeM * (res - 1)), 0, res - 1);
                int rw = x1 - x0 + 1;
                int rh = z1 - z0 + 1;
                var deckYGrid = new float[rw * rh];
                Array.Fill(deckYGrid, float.PositiveInfinity);

                for (int tz = 0; tz < SionStreetCatalog.TileGrid; tz++)
                {
                    for (int tx = 0; tx < SionStreetCatalog.TileGrid; tx++)
                    {
                        if (!streets.TryGetTile(tx, tz, out var tile) || tile is null) continue;
                        for (int i = 0; i + 2 < tile.CwRenderIndices.Length; i += 3)
                        {
                            int i0 = tile.CwRenderIndices[i], i1 = tile.CwRenderIndices[i + 1], i2 = tile.CwRenderIndices[i + 2];
                            var c = tile.ColorsRgba[i0];
                            var surf = (SionStreetSurfaceClass)(int)MathF.Round(c.X * 255f);
                            var feat = (SionStreetFeatureMask)(int)MathF.Round(c.Y * 255f);
                            int hwDm = (int)MathF.Round(c.W * 255f);
                            if ((feat & SionStreetFeatureMask.OuterSkirt) != 0) continue;
                            if (surf == SionStreetSurfaceClass.GraniteCurb && hwDm == 254) continue;
                            Vector3 p0 = tile.Positions[i0], p1 = tile.Positions[i1], p2 = tile.Positions[i2];
                            Vector3 n = Vector3.Cross(p1 - p0, p2 - p0);
                            float nLen = n.Length();
                            if (nLen <= 1e-6f || MathF.Abs(n.Y) / nLen <= 0.45f) continue;

                            float tMinX = MathF.Min(p0.X, MathF.Min(p1.X, p2.X));
                            float tMaxX = MathF.Max(p0.X, MathF.Max(p1.X, p2.X));
                            float tMinZ = MathF.Min(p0.Z, MathF.Min(p1.Z, p2.Z));
                            float tMaxZ = MathF.Max(p0.Z, MathF.Max(p1.Z, p2.Z));
                            if (tMaxX < xMin || tMinX > xMax || tMaxZ < zMin || tMinZ > zMax) continue;

                            int gx0 = Math.Max(x0, (int)MathF.Floor((tMinX + half) / sizeM * (res - 1)));
                            int gx1 = Math.Min(x1, (int)MathF.Ceiling((tMaxX + half) / sizeM * (res - 1)));
                            int gz0 = Math.Max(z0, (int)MathF.Floor((tMinZ + half) / sizeM * (res - 1)));
                            int gz1 = Math.Min(z1, (int)MathF.Ceiling((tMaxZ + half) / sizeM * (res - 1)));
                            for (int gz = gz0; gz <= gz1; gz++)
                            {
                                float wz = -half + (gz / (float)(res - 1)) * sizeM;
                                for (int gx = gx0; gx <= gx1; gx++)
                                {
                                    float wx = -half + (gx / (float)(res - 1)) * sizeM;
                                    if (!PointInTriangleXz(wx, wz, p0, p1, p2)) continue;
                                    float v0x = p2.X - p0.X, v0z = p2.Z - p0.Z;
                                    float v1x = p1.X - p0.X, v1z = p1.Z - p0.Z;
                                    float v2x = wx - p0.X, v2z = wz - p0.Z;
                                    float d00 = v0x * v0x + v0z * v0z;
                                    float d01 = v0x * v1x + v0z * v1z;
                                    float d02 = v0x * v2x + v0z * v2z;
                                    float d11 = v1x * v1x + v1z * v1z;
                                    float d12 = v1x * v2x + v1z * v2z;
                                    float denom = d00 * d11 - d01 * d01;
                                    if (MathF.Abs(denom) < 1e-8f) continue;
                                    float u = (d11 * d02 - d01 * d12) / denom;
                                    float v = (d00 * d12 - d01 * d02) / denom;
                                    float deckY = p0.Y + u * (p2.Y - p0.Y) + v * (p1.Y - p0.Y);
                                    int lidx = (gz - z0) * rw + (gx - x0);
                                    if (deckY < deckYGrid[lidx]) deckYGrid[lidx] = deckY;
                                    float demH = minY + shaved[gz * res + gx] * scale;
                                    float poke = demH - deckY;
                                    if (poke > 0.005f)
                                    {
                                        spikes++;
                                        maxPokeM = MathF.Max(maxPokeM, poke);
                                    }
                                }
                            }
                        }
                    }
                }

                // Also assert 0 spikes on 1-cell uncut neighbor pixels abutting RSTR decks (seam_guard / curb_guard)
                for (int lz = 1; lz < rh - 1; lz++)
                {
                    int gz = z0 + lz;
                    for (int lx = 1; lx < rw - 1; lx++)
                    {
                        int gx = x0 + lx;
                        int lidx = lz * rw + lx;
                        if (!float.IsPositiveInfinity(deckYGrid[lidx])) continue;
                        float minNbrDeck = float.PositiveInfinity;
                        for (int dz = -1; dz <= 1; dz++)
                        {
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                float ny = deckYGrid[(lz + dz) * rw + (lx + dx)];
                                if (ny < minNbrDeck) minNbrDeck = ny;
                            }
                        }
                        if (float.IsPositiveInfinity(minNbrDeck)) continue;
                        float demH = minY + shaved[gz * res + gx] * scale;
                        float rawH = minY + sion.BaseDem[gz * res + gx] * scale;
                        if (rawH - minNbrDeck <= 1.35f)
                        {
                            float poke = demH - minNbrDeck;
                            if (poke > 0.005f)
                            {
                                spikes++;
                                maxPokeM = MathF.Max(maxPokeM, poke);
                            }
                        }
                    }
                }
                return spikes;
            }

            int oldTownSpikes = CountVisualSpikes(-235f, -190f, -135f, -90f, out float otMaxPoke);
            int plantaSpikes = CountVisualSpikes(-420f, -330f, -110f, -40f, out float plMaxPoke);
            Assert.Equal(0, oldTownSpikes);
            Assert.Equal(0, plantaSpikes);
            Assert.True(otMaxPoke <= 0.005f);
            Assert.True(plMaxPoke <= 0.005f);
            Assert.True(ConstructiveGeometryKernel.ComputeProceduralWindowCols(
                8f, 3f, CgaMicroZone.ModernCommercial, CgaArchStyle.Residential, CgaMaterialClass.Concrete, 8, false, 4.21f) > 0);
        }

        [Fact]
        public void Cut67b_BuildingsAndRhoneBridge_VerifyAllInvariants()
        {
            var sion = SionMapLoader.Load();
            var catalog = sion.CityCatalog!;
            Assert.NotNull(catalog);

            // 1. Verify assets/maps/sion total size <= 256 MiB
            long totalBytes = 0;
            foreach (string file in Directory.EnumerateFiles(sion.DirectoryPath, "*", SearchOption.AllDirectories))
            {
                totalBytes += new FileInfo(file).Length;
            }
            Assert.True(totalBytes <= 256L * 1024L * 1024L,
                $"Expected assets/maps/sion <= 256 MiB, got {totalBytes / (1024.0 * 1024.0):F2} MiB");

            // 2. Verify BID=1213 SW Rue de Lausanne wall bays (across lower and upper tiers y=[28..41])
            //    never invert N_Out 180 deg inward toward (+0.58, -0.82); outward SW bays must exist on all tiers.
            var zones1213 = catalog.GetZonesForBuilding(1213);
            int swRueDeLausanneBays = 0;
            for (int zi = 0; zi < zones1213.Length; zi++)
            {
                if (zones1213[zi].Kind != CgaZoneKind.WallBay || !catalog.TryGetConstructiveZoneData(1213, zi, out var zd))
                {
                    continue;
                }
                foreach (var seg in zd.Segments)
                {
                    Vector3 a = seg.LocalToWorld(seg.UMin, seg.YBot, 0f);
                    Vector3 b = seg.LocalToWorld(seg.UMax, seg.YBot, 0f);
                    float mx = 0.5f * (a.X + b.X);
                    float mz = 0.5f * (a.Z + b.Z);
                    if (mx >= -246f && mx <= -233f && mz >= -82f && mz <= -73f && seg.N_Out.X < -0.35f && seg.N_Out.Z > 0.55f)
                    {
                        swRueDeLausanneBays++;
                    }
                }
            }
            Assert.True(swRueDeLausanneBays >= 3,
                $"Expected >= 3 SW-facing Rue de Lausanne wall bays on BID=1213 (all tiers), got {swRueDeLausanneBays}");

            int bid1213Roofs = 0;
            int bid1213EastWingRoofs = 0;
            for (int zi = 0; zi < zones1213.Length; zi++)
            {
                if (zones1213[zi].Kind != CgaZoneKind.RoofSegment) continue;
                bid1213Roofs++;
                if (zones1213[zi].BoundsMax.X >= -214.0f &&
                    zones1213[zi].BoundsMin.Y >= 32.0f &&
                    zones1213[zi].BoundsMax.Y <= 36.0f)
                {
                    bid1213EastWingRoofs++;
                }
            }
            Assert.True(bid1213Roofs >= 6,
                $"Expected >= 6 RoofSegment zones on BID=1213 (incl. east wing z=30,31), got {bid1213Roofs}");
            Assert.True(bid1213EastWingRoofs >= 2,
                $"Expected >= 2 WallBay-supported east-wing RoofSegments on BID=1213, got {bid1213EastWingRoofs}");

            // 3. Verify 0 floating FloorSlabs and 0 unsupported RoofSegments across all 3,185 buildings (incl. 1178, 2205, 1001)
            int floatingSlabs = 0;
            int floatingRoofs = 0;
            for (ushort bid = 0; bid < catalog.Buildings.Count; bid++)
            {
                var zones = catalog.GetZonesForBuilding(bid);
                float maxWallY = float.NegativeInfinity;
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    if (zones[zi].Kind == CgaZoneKind.WallBay)
                    {
                        maxWallY = MathF.Max(maxWallY, zones[zi].BoundsMax.Y);
                    }
                }
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    ref readonly var z = ref zones[zi];
                    if (z.Kind == CgaZoneKind.FloorSlab && !float.IsNegativeInfinity(maxWallY) && z.BoundsMin.Y > maxWallY + 0.35f)
                    {
                        floatingSlabs++;
                    }
                    if (z.Kind == CgaZoneKind.RoofSegment)
                    {
                        bool hasBelow = false;
                        for (int ozi = 0; ozi < zones.Length; ozi++)
                        {
                            if (ozi == zi) continue;
                            ref readonly var oz = ref zones[ozi];
                            if (oz.BoundsMax.Y >= z.BoundsMin.Y - 0.60f &&
                                oz.BoundsMin.Y < z.BoundsMax.Y - 0.10f &&
                                oz.BoundsMax.X >= z.BoundsMin.X - 0.60f && oz.BoundsMin.X <= z.BoundsMax.X + 0.60f &&
                                oz.BoundsMax.Z >= z.BoundsMin.Z - 0.60f && oz.BoundsMin.Z <= z.BoundsMax.Z + 0.60f)
                            {
                                hasBelow = true;
                                break;
                            }
                        }
                        if (!hasBelow)
                        {
                            floatingRoofs++;
                        }
                    }
                }
            }
            Assert.Equal(0, floatingSlabs);
            Assert.Equal(0, floatingRoofs);

            // 4. Verify ModernCommercial (mz=7: BID=39, 405, 251, 1385, 402) has ProcWinCols > 0
            foreach (ushort mcBid in new ushort[] { 39, 405, 251, 1385, 402 })
            {
                Assert.Equal(CgaMicroZone.ModernCommercial, catalog.Buildings[mcBid].MicroZone);
                var zones = catalog.GetZonesForBuilding(mcBid);
                int winColsTotal = 0;
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    if (zones[zi].Kind == CgaZoneKind.WallBay && catalog.TryGetConstructiveZoneData(mcBid, zi, out var zd))
                    {
                        foreach (int profIdx in zd.ProfileIndices)
                        {
                            winColsTotal += catalog.ConstructiveProfiles[profIdx].ProcWinCols;
                        }
                    }
                }
                Assert.True(winColsTotal > 0, $"Expected ModernCommercial BID={mcBid} to have windowed bays (ProcWinCols > 0)");
            }
        }
    }
}
