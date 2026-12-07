using System;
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
            const long maxRstrBytes = (long)(7.35 * 1024 * 1024);
            Assert.True(rstrBytes <= maxRstrBytes,
                $"Expected streets_sion.rstr <= 7.35 MiB ({maxRstrBytes:N0} B), got {rstrBytes:N0} B");

            long totalSionBytes = 0;
            foreach (string file in Directory.EnumerateFiles(sion.DirectoryPath, "*", SearchOption.AllDirectories))
            {
                totalSionBytes += new FileInfo(file).Length;
            }
            const long maxSionBudget = 85L * 1024 * 1024;
            Assert.True(totalSionBytes < maxSionBudget,
                $"Expected total assets/maps/sion < 85.00 MiB, got {totalSionBytes / (1024.0 * 1024.0):F2} MiB");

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
    }
}
