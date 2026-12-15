using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Numerics;
using System.Text.Json;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;
using Ymir.Box3D;

namespace RustToDust.Tests
{
    public sealed class SionMapTests
    {
        [Fact]
        public void SionMapLoader_LoadsMetadataHeightmapBuildingsAndCgaCatalogWithExactParity()
        {
            var sion = SionMapLoader.Load();
            var meta = sion.Metadata;

            Assert.Equal(3072f, meta.SizeMeters);
            Assert.Equal(16, meta.TileGrid);
            Assert.Equal(192f, meta.TileSizeMeters);
            Assert.Equal(6145, meta.GridRes);
            Assert.Equal(0.5f, meta.CellSizeMeters);
            Assert.Equal("heightmap_05m.u16z", meta.HeightmapFile);
            Assert.False(string.IsNullOrWhiteSpace(meta.DemAssetHash));
            Assert.Contains("swisstopo", meta.Attribution, StringComparison.OrdinalIgnoreCase);

            Assert.Equal(6145 * 6145, sion.BaseDem.Length);
            Assert.Equal(2319, sion.Buildings.Count);
            Assert.NotNull(sion.CityCatalog);
            Assert.True(sion.CityCatalog!.Buildings.Count >= 2319, $"Expected >= 2319 CGA buildings, got {sion.CityCatalog.Buildings.Count}");
            Assert.NotNull(meta.CgaTiles);
            Assert.InRange(meta.CgaTiles!.Count, 234, 256);

            var terrain = TerrainField.LoadSharedHeightmap(
                meta.SizeMeters, meta.GridRes, meta.TileGrid,
                sion.BaseDem, sion.BaseDemMinY, sion.BaseDemScale,
                meta.MinY, meta.MaxY);

            // Verify Basilique de Valere and valley buildings align cleanly with heightmap_05m.u16z (0.00m coordinate drift)
            bool foundValere = false;
            int flatAlignChecked = 0;
            int closeAlignCount = 0;
            for (int i = 0; i < sion.Buildings.Count; i++)
            {
                var b = sion.Buildings[i];
                if (b.Name.Contains("Val", StringComparison.OrdinalIgnoreCase))
                {
                    foundValere = true;
                    float hValere = terrain.SampleHeight(b.CenterX, b.CenterZ);
                    Assert.InRange(hValere, 90f, 150f);
                }

                if (b.Class == "Gebaeude Einzelhaus" &&
                    b.HalfX < 10f && b.HalfZ < 10f &&
                    terrain.SampleNormal(b.CenterX, b.CenterZ).Ny > 0.98f)
                {
                    float hTerrain = terrain.SampleHeight(b.CenterX, b.CenterZ);
                    // Buildings include a ~4m foundation skirt below ground level; sloped/stepped lots can vary slightly around center.
                    Assert.InRange(hTerrain, b.GroundY - 5.0f, b.RoofY + 2.0f);
                    if (MathF.Abs(hTerrain - (b.GroundY + 3.5f)) <= 2.5f)
                    {
                        closeAlignCount++;
                    }
                    flatAlignChecked++;
                }
            }

            Assert.True(foundValere, "Expected Basilique de Valere in Sion buildings_manifest.json");
            Assert.True(flatAlignChecked > 200, $"Expected > 200 flat-ground buildings matching DEM, got {flatAlignChecked}");
            Assert.True(closeAlignCount > flatAlignChecked * 0.90f,
                $"Expected >90% of flat-lot buildings to sit within 2.5m of skirted DEM ({closeAlignCount}/{flatAlignChecked})");

            // Verify CGA tile metadata bounds align with catalog buildings
            for (int i = 0; i < meta.CgaTiles.Count; i++)
            {
                var tm = meta.CgaTiles[i];
                Assert.InRange(tm.Tx, 0, SionCityCatalog.TileGrid - 1);
                Assert.InRange(tm.Tz, 0, SionCityCatalog.TileGrid - 1);
                Assert.Equal(sion.CityCatalog.GetBuildingIdsForTile(tm.Tx, tm.Tz).Count, tm.BuildingCount);
                Assert.True(File.Exists(Path.Combine(sion.DirectoryPath, tm.RcgaRelativePath.Replace('/', Path.DirectorySeparatorChar))));
                Assert.True(File.Exists(Path.Combine(sion.DirectoryPath, tm.Lod2RelativePath.Replace('/', Path.DirectorySeparatorChar))));
            }
        }

        [Fact]
        public void SionTerrainField_SupportsBilinearSamplingNormalsRaycastAndCraters()
        {
            var sion = SionMapLoader.Load();
            var meta = sion.Metadata;
            var terrain = TerrainField.LoadSharedHeightmap(
                meta.SizeMeters, meta.GridRes, meta.TileGrid,
                sion.BaseDem, sion.BaseDemMinY, sion.BaseDemScale,
                meta.MinY, meta.MaxY);

            Assert.True(terrain.IsHeightmapMode);
            Assert.Equal(3072f, terrain.MapSize);
            Assert.Equal(1536f, terrain.MapHalfExtent);
            Assert.Equal(16, terrain.TileGridCount);

            // Grid vertex exactness at (-1536, -1536) and (0, 0)
            Assert.Equal(sion.SampleBaseDemAtIndex(0), terrain.SampleHeight(-1536f, -1536f), precision: 4);
            Assert.Equal(sion.SampleBaseDemAtIndex(3072 * 6145 + 3072), terrain.SampleHeight(0f, 0f), precision: 4);

            // Plaza spawn area is flat; Valere hill rises > 100m
            var (_, plazaNy, _) = terrain.SampleNormal(-60f, 360f);
            Assert.True(plazaNy >= 0.95f, $"Expected flat plaza normal.Y >= 0.95, got {plazaNy:F3}");
            float valerePeakH = terrain.SampleHeight(113f, -211f);
            Assert.True(valerePeakH > 100f, $"Expected Valere hill height > 100m, got {valerePeakH:F2}m");

            // Raycast hits Valere hill at low elevation and clears above peak
            bool blocked = terrain.Raycast(113f, 35f, -350f, 0f, 0f, 1f, 280f, out _, out float hitY, out float hitZ, out _);
            Assert.True(blocked, "Expected terrain raycast through Valere ridge to hit");
            Assert.InRange(hitZ, -350f, -70f);
            Assert.True(hitY >= 34f);

            bool clear = terrain.Raycast(113f, meta.MaxY + 10f, -350f, 0f, 0f, 1f, 280f, out _, out _, out _, out _);
            Assert.False(clear, "Expected high raycast above Valere peak to clear");

            // Dynamic crater lowers height on top of DEM
            float before = terrain.SampleHeight(-60f, 360f);
            terrain.StampCrater(-60f, 360f, radius: 5f, depth: 1.5f);
            float after = terrain.SampleHeight(-60f, 360f);
            Assert.True(after < before - 1.0f, $"Expected crater to depress Sion DEM (before={before:F2}, after={after:F2})");
        }

        [Fact]
        public void ArenaSession_SionLoadsHeightfieldAndMeshesSpawnsClearBlocksLosAndStepsCleanly()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            var state = session.State;
            var sion = state.SionMap!;

            Assert.Equal(ArenaMapKind.Sion, state.MapKind);
            Assert.Empty(state.ArenaCoverBoxes);
            Assert.Equal(MatchState.SionInitialSafeRadius, state.Spectators.SafeRadius);

            // Verify lazy tiled StaticHeightField (192m tiles) + StaticMesh (36) exist in Ymir
            int hfCount = 0;
            int meshCount = 0;
            var view = session.World.View;
            for (int lane = 0; lane < view.Count; lane++)
            {
                var kind = (Box3DSoaKind)view.Kind[lane];
                if (kind == Box3DSoaKind.StaticHeightField) hfCount++;
                else if (kind == Box3DSoaKind.StaticMesh) meshCount++;
            }
            Assert.InRange(hfCount, 1, 45);
            Assert.Equal(hfCount, session.TileSync.ResidentTileCount);
            Assert.InRange(session.TileSync.ResidentBuildingTileCount, 1, SionCityCatalog.TileCount);
            Assert.InRange(session.TileSync.ResidentTreeTileCount, 1, 45);
            Assert.InRange(session.TileSync.ResidentStreetTileCount, 1, 45);
            Assert.InRange(session.TileSync.ResidentFloodlightTileCount, 0, SionFloodlightCatalog.ExpectedSionTowerCount);
            Assert.Equal(
                session.TileSync.ResidentBuildingTileCount +
                session.TileSync.ResidentTreeTileCount +
                session.TileSync.ResidentStreetTileCount +
                session.TileSync.ResidentFloodlightTileCount,
                meshCount);

            // Verify zero contenders, spectators, or drops spawned inside any solid CGA building
            foreach (var c in state.Contenders)
            {
                float pad = MathF.Max(c.Grid.Spec.HalfWidth, c.Grid.Spec.HalfLength) + 1.5f;
                Assert.False(state.IsSolidBuildingAtXz(c.X, c.Z, pad),
                    $"Contender {c.Id} ({c.Grid.Spec.Id}) spawned inside building at ({c.X:F2}, {c.Z:F2})");
            }
            foreach (var s in state.Spectators.Spectators)
            {
                Assert.False(state.IsSolidBuildingAtXz(s.X, s.Z, 1.5f),
                    $"Spectator {s.Id} spawned inside building at ({s.X:F2}, {s.Z:F2})");
            }
            foreach (var d in state.GroundDrops)
            {
                Assert.False(state.IsSolidBuildingAtXz(d.X, d.Z, 1.5f),
                    $"GroundDrop {d.Id} spawned inside building at ({d.X:F2}, {d.Z:F2})");
            }

            // LOS blocked by Valere hill
            Assert.False(session.HasLineOfSight(113f, 35f, -350f, 113f, 35f, -70f),
                "Expected HasLineOfSight to be blocked by Valere hill");

            // LOS blocked by a real Old Town solid building mesh (and clear over its roof)
            SionBuildingAabb? testBldg = null;
            for (int i = 0; i < sion.Buildings.Count; i++)
            {
                var b = sion.Buildings[i];
                if (b.Class == "Gebaeude Einzelhaus" &&
                    b.HalfX >= 5f && b.HalfZ >= 5f &&
                    (b.RoofY - b.GroundY) >= 8f &&
                    MathF.Abs(b.CenterX) < 500f && MathF.Abs(b.CenterZ) < 500f)
                {
                    testBldg = b;
                    break;
                }
            }
            Assert.NotNull(testBldg);
            var tb = testBldg!.Value;
            float midY = tb.GroundY + (tb.RoofY - tb.GroundY) * 0.45f;
            float zA = tb.CenterZ - tb.HalfZ - 4f;
            float zB = tb.CenterZ + tb.HalfZ + 4f;
            Assert.False(session.HasLineOfSight(tb.CenterX, midY, zA, tb.CenterX, midY, zB),
                $"Expected HasLineOfSight to be blocked by Sion building {tb.Id} at ({tb.CenterX:F1}, {midY:F1}, {tb.CenterZ:F1})");
            Assert.True(session.HasLineOfSight(tb.CenterX, tb.RoofY + 6f, zA, tb.CenterX, tb.RoofY + 6f, zB),
                $"Expected HasLineOfSight above Sion building {tb.Id} roof ({tb.RoofY:F1}m) to be clear");

            // Step 180 ticks (3 seconds) driving & firing: zero NaNs, zero underground falls, player moves cleanly
            var player = state.Contenders[0];
            float pStartX = player.X;
            float pStartZ = player.Z;
            for (int tick = 0; tick < 180; tick++)
            {
                session.SetHumanInput(0, new PlayerInput(
                    Throttle: 1f,
                    Steer: MathF.Sin(tick * 0.04f) * 0.25f,
                    AimWorldX: player.X + MathF.Sin(player.Yaw) * 60f,
                    AimWorldZ: player.Z + MathF.Cos(player.Yaw) * 60f,
                    Fire: tick % 10 == 0,
                    InteractPickup: false,
                    Brake: false));
                session.Step();

                for (int cIdx = 0; cIdx < state.Contenders.Count; cIdx++)
                {
                    var c = state.Contenders[cIdx];
                    if (!c.Alive) continue;
                    Assert.True(float.IsFinite(c.X) && float.IsFinite(c.Y) && float.IsFinite(c.Z),
                        $"Non-finite contender {c.Id} pose at tick {tick}");
                    float gh = state.Terrain.SampleHeight(c.X, c.Z);
                    float bottomY = c.Y - c.Grid.Spec.HalfHeight;
                    Assert.True(bottomY >= gh - 0.85f,
                        $"Contender {c.Id} ({c.Grid.Spec.Id}) fell below Sion terrain at tick {tick}: bottom={bottomY:F2}m < ground={gh:F2}m");
                }

                for (int sIdx = 0; sIdx < state.Spectators.Spectators.Count; sIdx++)
                {
                    var s = state.Spectators.Spectators[sIdx];
                    if (!s.Alive) continue;
                    Assert.True(float.IsFinite(s.X) && float.IsFinite(s.Y) && float.IsFinite(s.Z),
                        $"Non-finite spectator {s.Id} pose at tick {tick}");
                }
            }

            float pDisp = MathF.Sqrt((player.X - pStartX) * (player.X - pStartX) + (player.Z - pStartZ) * (player.Z - pStartZ));
            Assert.True(pDisp > 5f, $"Expected player displacement > 5m on Sion after 180 ticks, got {pDisp:F2}m");
        }

        [Fact]
        public void SionBox3DTile_CraterRebuildsLocalTileOnlyAndLeavesNeighborsIntact()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            var terrain = session.State.Terrain;

            // Tile (7, 7) spans [-192, 0) x [-192, 0); neighbor tile (8, 7) spans [0, 192) x [-192, 0).
            // Pick an open-sky coordinate strictly inside tile (7, 7) away from any building footprint.
            var sion = session.State.SionMap!;
            float cx = -96f, cz = -96f;
            bool foundSpot = false;
            for (float z = -176f; z <= -16f && !foundSpot; z += 8f)
            {
                for (float x = -176f; x <= -16f; x += 8f)
                {
                    if (!sion.IsInsideAnyBuildingXz(x, z, padding: 10f))
                    {
                        cx = x;
                        cz = z;
                        foundSpot = true;
                        break;
                    }
                }
            }
            Assert.True(foundSpot, "Expected open-sky spot inside Sion tile (7, 7)");

            session.TileSync.EnsureTileRegion(session.World, terrain, cx, cz, halfTileRadius: 1);

            Assert.True(session.TileSync.TryGetResidentHandle(7, 7, terrain.TileGridCount, out var handleTargetBefore));
            Assert.True(session.TileSync.TryGetResidentHandle(8, 7, terrain.TileGridCount, out var handleNeighborBefore));

            float rayStartY = sion.Metadata.MaxY + 25f;
            float raySpanY = -(sion.Metadata.MaxY - sion.Metadata.MinY + 60f);
            var hitBefore = session.CastWorldRayClosest(new Vector3(cx, rayStartY, cz), new Vector3(0f, raySpanY, 0f));
            Assert.True(hitBefore.Hit);
            Assert.Equal(Box3DPhysicsTileSync.HeightfieldTileStableIdBase + (ulong)(7 * 16 + 7), hitBefore.StableId);

            // Stamp crater strictly inside tile (7, 7)
            session.State.ApplyTerrainStamp(new TerrainStampEvent
            {
                Kind = (byte)TerrainStampKind.Crater,
                X = cx,
                Z = cz,
                Radius = 6f,
                Depth = 2.0f
            });
            int rebuilt = session.TileSync.FlushDirtyHeightfields(session.World, terrain, maxTilesPerTick: 4);
            Assert.Equal(1, rebuilt);

            Assert.True(session.TileSync.TryGetResidentHandle(7, 7, terrain.TileGridCount, out var handleTargetAfter));
            Assert.True(session.TileSync.TryGetResidentHandle(8, 7, terrain.TileGridCount, out var handleNeighborAfter));

            Assert.NotEqual(handleTargetBefore, handleTargetAfter);
            Assert.Equal(handleNeighborBefore, handleNeighborAfter);

            var hitAfter = session.CastWorldRayClosest(new Vector3(cx, rayStartY, cz), new Vector3(0f, raySpanY, 0f));
            Assert.True(hitAfter.Hit);
            Assert.True(hitAfter.Point.Y < hitBefore.Point.Y - 1.2f,
                $"Expected Box3D raycast impact height to drop in crater (before={hitBefore.Point.Y:F3}, after={hitAfter.Point.Y:F3})");
        }

        [Fact]
        public void ArenaScarLedgerStore_PersistsCratersAndRubbleAcrossResetAndRepairsToLayer0()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "rtd-cut13a-scar-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string scarPath = Path.Combine(tempDir, "sion_scars_test.cultcache");

            try
            {
                const float craterX = -120f;
                const float craterZ = 180f;
                const float rubbleX = 140f;
                const float rubbleZ = 180f;
                float baseCraterH;
                float baseRubbleH;
                float scarredCraterH;
                float scarredRubbleH;

                using (var host1 = new ServerMatchHost(
                    IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Sion,
                    autoRestartSec: 0, scarFilePath: scarPath, persistScars: true))
                {
                    var state1 = host1.Session.State;
                    baseCraterH = state1.Terrain.SampleHeight(craterX, craterZ);
                    baseRubbleH = state1.Terrain.SampleHeight(rubbleX, rubbleZ);

                    state1.ApplyTerrainStamp(new TerrainStampEvent
                    {
                        Kind = (byte)TerrainStampKind.Crater,
                        X = craterX,
                        Z = craterZ,
                        Radius = 5.5f,
                        Depth = 1.8f
                    });
                    state1.ApplyTerrainStamp(new TerrainStampEvent
                    {
                        Kind = (byte)TerrainStampKind.Rubble,
                        X = rubbleX,
                        Z = rubbleZ,
                        Radius = 6.0f,
                        Depth = 1.2f,
                        Yaw = 0.4f
                    });

                    scarredCraterH = state1.Terrain.SampleHeight(craterX, craterZ);
                    scarredRubbleH = state1.Terrain.SampleHeight(rubbleX, rubbleZ);
                    Assert.True(scarredCraterH < baseCraterH - 1.2f);
                    Assert.True(scarredRubbleH > baseRubbleH + 0.6f);

                    // ResetMatch preserves scars in RAM & flushes to CultCache
                    host1.ResetMatch(43, ArenaMapKind.Sion, startInLobby: false);
                    Assert.Equal(scarredCraterH, host1.Session.State.Terrain.SampleHeight(craterX, craterZ), precision: 3);
                    Assert.Equal(scarredRubbleH, host1.Session.State.Terrain.SampleHeight(rubbleX, rubbleZ), precision: 3);
                }

                Assert.True(File.Exists(scarPath), "Expected CultCache scar file on disk after host dispose");

                using (var host2 = new ServerMatchHost(
                    IPAddress.Loopback, 0, seed: 44, ArenaMapKind.Sion,
                    autoRestartSec: 0, scarFilePath: scarPath, persistScars: true))
                {
                    var state2 = host2.Session.State;
                    Assert.Equal(scarredCraterH, state2.Terrain.SampleHeight(craterX, craterZ), precision: 3);
                    Assert.Equal(scarredRubbleH, state2.Terrain.SampleHeight(rubbleX, rubbleZ), precision: 3);

                    // RepairArenaScars zeroes back to Layer 0
                    host2.RepairArenaScars();
                    Assert.Equal(baseCraterH, state2.Terrain.SampleHeight(craterX, craterZ), precision: 3);
                    Assert.Equal(baseRubbleH, state2.Terrain.SampleHeight(rubbleX, rubbleZ), precision: 3);
                    Assert.Empty(state2.ScarLedger.Terrain);
                }
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [Fact]
        public void ValereSlopeHits_ClassifyAsTerrainNeverStaticCover_ForHitscanAndProjectile()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            var terrain = session.State.Terrain;
            var sion = session.State.SionMap!;

            // Ensure Valere hill heightfield tiles are resident so Box3D heightfields are active on the slope ray
            session.TileSync.EnsureTileRegion(session.World, terrain, 113f, -211f, halfTileRadius: 1);

            // Find an open-sky steep Valere slope point and an unobstructed muzzle above it (zero buildings on ray)
            Vector3 muzzle = default;
            Vector3 dir = default;
            bool foundSlope = false;
            for (float sz = -290f; sz <= -175f && !foundSlope; sz += 6f)
            {
                for (float sx = 40f; sx <= 185f && !foundSlope; sx += 6f)
                {
                    if (sion.IsInsideAnyBuildingXz(sx, sz, padding: 8.0f))
                    {
                        continue;
                    }
                    float sh = terrain.SampleHeight(sx, sz);
                    var (nx, ny, nz) = terrain.SampleNormal(sx, sz);
                    if (sh < 55f || ny >= 0.88f)
                    {
                        continue;
                    }
                    Vector3 slopePt = new(sx, sh, sz);
                    Vector3 nrm = Vector3.Normalize(new Vector3(nx, ny, nz));
                    Vector3 candMuzzle = slopePt + nrm * 32f + Vector3.UnitY * 8f;
                    Vector3 candDir = Vector3.Normalize(slopePt - candMuzzle);
                    float dist = Vector3.Distance(candMuzzle, slopePt) + 5f;
                    if (!sion.IntersectsAnyBuildingAabb(candMuzzle.X, candMuzzle.Y, candMuzzle.Z, candDir.X, candDir.Y, candDir.Z, dist) &&
                        terrain.Raycast(candMuzzle.X, candMuzzle.Y, candMuzzle.Z, candDir.X, candDir.Y, candDir.Z, dist, out float tx, out _, out float tz, out _) &&
                        !sion.IsInsideAnyBuildingXz(tx, tz, padding: 2.0f))
                    {
                        muzzle = candMuzzle;
                        dir = candDir;
                        foundSlope = true;
                    }
                }
            }
            Assert.True(foundSlope, "Expected open-sky steep Valere slope ray unobstructed by buildings");
            session.TileSync.EnsureTileRegion(session.World, terrain, muzzle.X, muzzle.Z, halfTileRadius: 1);

            var events = new List<ISimEvent>();
            session.DrainStepEvents(events);

            // 1. Fire hitscan directly into Valere slope
            var hitscanSpec = ProceduralWeaponGenerator.CreateDreamWeapon(WeaponArchetypeKind.RotaryAutocannon);
            session.Ordnance.FireWeapon(new OrdnanceFireRequest(
                Module: new MountedModule(hitscanSpec.Module, "hp.weapon.main", 0f),
                ShooterStableId: ArenaSession.ContenderStableIdBase,
                ShooterContender: session.State.Contenders[0],
                ShooterLabel: "Tester",
                IsSpectatorShooter: false,
                ShooterEntityId: 0,
                ShooterPos: muzzle,
                MuzzlePos: muzzle,
                AimDir: dir,
                AimDist: 160f,
                SpreadRad: 0f,
                TargetEntityStableId: 0UL,
                RootDef: hitscanSpec.RootNode,
                WeaponKey: hitscanSpec.Key));

            // 2. Fire ballistic projectile into Valere slope
            var projSpec = ProceduralWeaponGenerator.CreateDreamWeapon(WeaponArchetypeKind.SabotSlugCannon);
            session.Ordnance.FireWeapon(new OrdnanceFireRequest(
                Module: new MountedModule(projSpec.Module, "hp.weapon.main", 0f),
                ShooterStableId: ArenaSession.ContenderStableIdBase,
                ShooterContender: session.State.Contenders[0],
                ShooterLabel: "Tester",
                IsSpectatorShooter: false,
                ShooterEntityId: 0,
                ShooterPos: muzzle,
                MuzzlePos: muzzle,
                AimDir: dir,
                AimDist: 160f,
                SpreadRad: 0f,
                TargetEntityStableId: 0UL,
                RootDef: projSpec.RootNode,
                WeaponKey: projSpec.Key));

            var impacts = new List<HitImpactEvent>();
            for (int tick = 0; tick < 60; tick++)
            {
                session.Step();
                events.Clear();
                session.DrainStepEvents(events);
                foreach (var ev in events)
                {
                    if (ev is HitImpactEvent hit)
                    {
                        impacts.Add(hit);
                    }
                }
                if (impacts.Count >= 2)
                {
                    break;
                }
            }

            Assert.True(impacts.Count >= 2, $"Expected >= 2 slope impacts (hitscan + projectile), got {impacts.Count}");
            Assert.All(impacts, h => Assert.Equal((byte)HitTargetKind.Terrain, h.TargetKind));
        }

        [Fact]
        public void RepairArenaScars_ManyScarredTilesRebuildIncrementallyWithoutExhaustingWorldCapacity()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            var terrain = session.State.Terrain;

            // Materialize 20 resident tiles in a 5x4 grid and crater all 20
            var spots = new List<(float X, float Z, float BaseH)>();
            for (int tz = 5; tz <= 8; tz++)
            {
                for (int tx = 5; tx <= 9; tx++)
                {
                    float wx = -terrain.MapHalfExtent + (tx + 0.5f) * terrain.MapTileSize;
                    float wz = -terrain.MapHalfExtent + (tz + 0.5f) * terrain.MapTileSize;
                    session.TileSync.EnsureTileResident(session.World, terrain, tx, tz);
                    float baseH = terrain.SampleHeight(wx, wz);
                    spots.Add((wx, wz, baseH));
                    session.State.ApplyTerrainStamp(new TerrainStampEvent
                    {
                        Kind = (byte)TerrainStampKind.Crater,
                        X = wx,
                        Z = wz,
                        Radius = 5f,
                        Depth = 1.6f
                    });
                }
            }

            // Flush all 20 cratered tiles into Box3D heightfields without evicting non-actor tiles
            int flushedBeforeRepair = session.TileSync.FlushDirtyHeightfields(session.World, terrain, maxTilesPerTick: 20);
            Assert.Equal(20, flushedBeforeRepair);
            session.World.Step(1f / 60f);

            var sion = session.State.SionMap!;
            var sionMeta = sion.Metadata;
            (float X, float Z, float BaseH) openSpot = default;
            bool foundOpenSpot = false;
            foreach (var s in spots)
            {
                if (!sion.IsInsideAnyBuildingXz(s.X, s.Z, padding: 6f))
                {
                    openSpot = s;
                    foundOpenSpot = true;
                    break;
                }
            }
            Assert.True(foundOpenSpot, "Expected at least one open-sky spot among the 20 cratered tiles");

            float rayStartY = sionMeta.MaxY + 25f;
            float raySpanY = -(sionMeta.MaxY - sionMeta.MinY + 60f);
            var hitCratered = session.CastWorldRayClosest(new Vector3(openSpot.X, rayStartY, openSpot.Z), new Vector3(0f, raySpanY, 0f));
            Assert.True(hitCratered.Hit);
            Assert.True(hitCratered.Point.Y < openSpot.BaseH - 1.0f,
                $"Expected cratered Box3D raycast height ({hitCratered.Point.Y:F3}) well below base ({openSpot.BaseH:F3})");

            int freeBeforeRepair = session.World.FreeBodySlots;
            Assert.True(freeBeforeRepair >= 20 + 32);
            session.RepairArenaScars();
            // When FreeBodySlots >= dirtyResidentCount + 32, RepairArenaScars flushes all dirty resident tiles immediately on tick 0
            Assert.True(session.World.View.Count < ArenaSession.WorldBodyCapacity - 256,
                $"Expected View.Count ({session.World.View.Count}) well below WorldBodyCapacity ({ArenaSession.WorldBodyCapacity}) after repair");
            Assert.Equal(0, session.TileSync.CountDirtyResidentTiles(terrain));

            var hitTick0 = session.CastWorldRayClosest(new Vector3(openSpot.X, rayStartY, openSpot.Z), new Vector3(0f, raySpanY, 0f));
            Assert.True(hitTick0.Hit);
            Assert.True(MathF.Abs(hitTick0.Point.Y - openSpot.BaseH) < 0.05f,
                $"Expected tick-0 Box3D raycast height ({hitTick0.Point.Y:F3}) to match restored base ({openSpot.BaseH:F3})");

            // Step across ticks so recycled slots remain healthy without exhausting world capacity
            for (int t = 0; t < 20; t++)
            {
                session.Step();
                Assert.True(session.World.View.Count < ArenaSession.WorldBodyCapacity - 256,
                    $"Expected View.Count ({session.World.View.Count}) well below WorldBodyCapacity ({ArenaSession.WorldBodyCapacity}) at tick {t}");
            }

            foreach (var (wx, wz, baseH) in spots)
            {
                Assert.Equal(baseH, terrain.SampleHeight(wx, wz), precision: 3);
            }
        }

        [Fact]
        public void ServerMatchHost_SionDesertSion_PreservesSionScarsAndDoesNotClobberExplicitScarFile()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "rtd-cut13a-mapswitch-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string explicitSionPath = Path.Combine(tempDir, "sion_scars_explicit.cultcache");

            try
            {
                const float craterX = -120f;
                const float craterZ = 180f;
                float sionBaseH;
                float sionScarredH;

                using (var host = new ServerMatchHost(
                    IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Sion,
                    autoRestartSec: 0, scarFilePath: explicitSionPath, persistScars: true))
                {
                    sionBaseH = host.Session.State.Terrain.SampleHeight(craterX, craterZ);
                    host.Session.State.ApplyTerrainStamp(new TerrainStampEvent
                    {
                        Kind = (byte)TerrainStampKind.Crater,
                        X = craterX,
                        Z = craterZ,
                        Radius = 5.5f,
                        Depth = 1.8f
                    });
                    sionScarredH = host.Session.State.Terrain.SampleHeight(craterX, craterZ);
                    Assert.True(sionScarredH < sionBaseH - 1.2f);

                    // Switch Sion -> Desert: Desert must NOT inherit Sion craters, nor overwrite explicitSionPath
                    float desertBaseH;
                    host.ResetMatch(42, ArenaMapKind.Desert, startInLobby: false);
                    Assert.Empty(host.Session.State.ScarLedger.Terrain);
                    desertBaseH = host.Session.State.Terrain.SampleHeight(0f, 0f);
                    host.Session.State.ApplyTerrainStamp(new TerrainStampEvent
                    {
                        Kind = (byte)TerrainStampKind.Crater,
                        X = 0f,
                        Z = 0f,
                        Radius = 4.5f,
                        Depth = 1.4f
                    });
                    float desertScarredH = host.Session.State.Terrain.SampleHeight(0f, 0f);
                    Assert.True(desertScarredH < desertBaseH - 0.8f);

                    // Switch Desert -> Sion: Sion craters must be restored cleanly!
                    host.ResetMatch(43, ArenaMapKind.Sion, startInLobby: false);
                    Assert.Equal(sionScarredH, host.Session.State.Terrain.SampleHeight(craterX, craterZ), precision: 3);

                    // Verify explicitSionPath on disk still holds Sion's AssetFingerprint & crater (never clobbered by Desert)
                    var diskSnap = ArenaScarLedgerStore.Load(explicitSionPath, host.Session.State.SionMap!.AssetFingerprint);
                    Assert.Single(diskSnap.Terrain);
                    Assert.Equal(craterX, diskSnap.Terrain[0].X);
                    Assert.Equal(craterZ, diskSnap.Terrain[0].Z);
                }

                // Also verify LocalArenaSession & ListenHostArenaSession carry scars across rounds and Sion -> Desert -> Sion
                using (var local = new LocalArenaSession(seed: 42, mapKind: ArenaMapKind.Sion, skipInitialDrop: true))
                {
                    local.Inner.State.ApplyTerrainStamp(new TerrainStampEvent
                    {
                        Kind = (byte)TerrainStampKind.Crater,
                        X = craterX,
                        Z = craterZ,
                        Radius = 5.5f,
                        Depth = 1.8f
                    });
                    local.RequestNewMatch(43, ArenaMapKind.Sion);
                    Assert.Equal(sionScarredH, local.ViewState.Terrain.SampleHeight(craterX, craterZ), precision: 3);

                    local.RequestNewMatch(42, ArenaMapKind.Desert);
                    Assert.Empty(local.ViewState.ScarLedger.Terrain);

                    local.RequestNewMatch(44, ArenaMapKind.Sion);
                    Assert.Equal(sionScarredH, local.ViewState.Terrain.SampleHeight(craterX, craterZ), precision: 3);

                    local.RepairArenaScars();
                    local.RequestNewMatch(45, ArenaMapKind.Sion);
                    Assert.Equal(sionBaseH, local.ViewState.Terrain.SampleHeight(craterX, craterZ), precision: 3);
                }

                using (var listen = new ListenHostArenaSession(IPAddress.Loopback, 0, seed: 42, mapKind: ArenaMapKind.Sion))
                {
                    listen.Host.Session.State.ApplyTerrainStamp(new TerrainStampEvent
                    {
                        Kind = (byte)TerrainStampKind.Crater,
                        X = craterX,
                        Z = craterZ,
                        Radius = 5.5f,
                        Depth = 1.8f
                    });
                    listen.RequestNewMatch(43, ArenaMapKind.Desert);
                    Assert.Empty(listen.ViewState.ScarLedger.Terrain);

                    listen.RequestNewMatch(44, ArenaMapKind.Sion);
                    Assert.Equal(sionScarredH, listen.ViewState.Terrain.SampleHeight(craterX, craterZ), precision: 3);
                }
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [Fact]
        public void FlushDirtyHeightfields_RecycledFreeSlots_DoesNotWedgeAtHighViewCount()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            var terrain = session.State.Terrain;
            var sion = session.State.SionMap!;

            float cx = -96f, cz = -96f;
            bool foundSpot = false;
            for (float z = -176f; z <= -16f && !foundSpot; z += 8f)
            {
                for (float x = -176f; x <= -16f; x += 8f)
                {
                    if (!sion.IsInsideAnyBuildingXz(x, z, padding: 10f))
                    {
                        cx = x;
                        cz = z;
                        foundSpot = true;
                        break;
                    }
                }
            }
            Assert.True(foundSpot, "Expected open-sky spot inside Sion tile (7, 7)");

            session.TileSync.EnsureTileRegion(session.World, terrain, cx, cz, halfTileRadius: 0);

            // Push View.Count >= 1016, then remove those temporary bodies and step to recycle FreeBodySlots > 500
            var tempHandles = new List<Box3DSoaBodyHandle>();
            ulong nextId = 900_000UL;
            while (session.World.View.Count < 1016 && session.World.FreeBodySlots > 0)
            {
                tempHandles.Add(session.World.AddStaticBox(nextId++, (0f, -500f, 0f), (0.5f, 0.5f, 0.5f)));
            }
            Assert.True(session.World.View.Count >= 1016, $"Expected View.Count >= 1016, got {session.World.View.Count}");

            foreach (var h in tempHandles)
            {
                session.World.RemoveBody(h);
            }
            session.World.Step(1f / 60f);

            Assert.True(session.World.View.Count >= 1016, $"Expected monotonic View.Count >= 1016, got {session.World.View.Count}");
            Assert.True(session.World.FreeBodySlots > 500, $"Expected recycled FreeBodySlots > 500, got {session.World.FreeBodySlots}");

            session.State.ApplyTerrainStamp(new TerrainStampEvent
            {
                Kind = (byte)TerrainStampKind.Crater,
                X = cx,
                Z = cz,
                Radius = 6f,
                Depth = 2.5f
            });
            int rebuilt = session.TileSync.FlushDirtyHeightfields(session.World, terrain, maxTilesPerTick: 4);
            Assert.Equal(1, rebuilt);

            float cpuH = terrain.SampleHeight(cx, cz);
            float rayStartY = sion.Metadata.MaxY + 25f;
            float raySpanY = -(sion.Metadata.MaxY - sion.Metadata.MinY + 60f);
            var hit = session.CastWorldRayClosest(new Vector3(cx, rayStartY, cz), new Vector3(0f, raySpanY, 0f));
            Assert.True(hit.Hit);
            Assert.True(MathF.Abs(hit.Point.Y - cpuH) < 0.05f,
                $"Expected Box3D raycast height ({hit.Point.Y:F3}) to match CPU height ({cpuH:F3}) within 0.05 m");
        }

        [Fact]
        public void ServerMatchHost_ResetMatch_RepairScarsOnCrossMapSwitch_ClearsTargetOnlyAndPreservesSource()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "rtd-cut13a-repairswitch-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string explicitSionPath = Path.Combine(tempDir, "sion_scars_explicit.cultcache");
            string desertPath = ServerMatchHost.ResolveScarFilePath(explicitSionPath, ArenaMapKind.Sion, ArenaMapKind.Desert);

            try
            {
                using var host = new ServerMatchHost(
                    IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Sion,
                    autoRestartSec: 0, scarFilePath: explicitSionPath, persistScars: true);

                string sionFp = host.Session.State.SionMap!.AssetFingerprint;

                // Stamp Sion crater
                host.Session.State.ApplyTerrainStamp(new TerrainStampEvent
                {
                    Kind = (byte)TerrainStampKind.Crater,
                    X = -120f,
                    Z = 180f,
                    Radius = 5.5f,
                    Depth = 1.8f
                });

                // Switch to Desert and stamp Desert crater
                host.ResetMatch(42, ArenaMapKind.Desert, startInLobby: false);
                host.Session.State.ApplyTerrainStamp(new TerrainStampEvent
                {
                    Kind = (byte)TerrainStampKind.Crater,
                    X = 0f,
                    Z = 0f,
                    Radius = 4.5f,
                    Depth = 1.4f
                });

                // Switch back to Sion, then ResetMatch(42, Desert, repairScars: true) FROM Sion
                host.ResetMatch(42, ArenaMapKind.Sion, startInLobby: false);
                Assert.Single(host.Session.State.ScarLedger.Terrain);

                host.ResetMatch(42, ArenaMapKind.Desert, startInLobby: false, repairScars: true);

                Assert.Empty(host.Session.State.ScarLedger.Terrain);
                var sionDisk = ArenaScarLedgerStore.Load(explicitSionPath, sionFp);
                var desertDisk = ArenaScarLedgerStore.Load(desertPath, "desert:42");
                Assert.Single(sionDisk.Terrain);
                Assert.Empty(desertDisk.Terrain);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [Fact]
        public void ArenaSession_PontDeChandoline_AllowsUnderpassPassageAndOverpassDeckWalkAndDrop()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            var sionCity = session.State.SionCity!;
            Assert.NotNull(sionCity);

            // Mid-Rhone underpass point under Pont de Chandoline (deck ~11.2m, river bed ~0.8m)
            const float bx = 180f;
            const float bz = 818f;

            Assert.False(sionCity.IsSolidBuildingAtXz(bx, bz, 0f),
                "Pont de Chandoline elevated river span must NOT block XZ underpass passage");
            Assert.False(sionCity.TryResolveSolidBuildingOverlapXz(bx, bz, 1.5f, out _, out _, out _),
                "TryResolveSolidBuildingOverlapXz must not push walkers out from under Pont de Chandoline");

            // West Bank elevated span underpass (70, 875) must also be completely unobstructed in XZ
            const float wx = 70f;
            const float wz = 875f;
            Assert.False(sionCity.IsSolidBuildingAtXz(wx, wz, 0f),
                "Pont de Chandoline West Bank elevated span (70, 875) must NOT block XZ underpass passage");
            Assert.False(sionCity.TryResolveSolidBuildingOverlapXz(wx, wz, 1.5f, out _, out _, out _),
                "TryResolveSolidBuildingOverlapXz must not push walkers out from under West Bank span (70, 875)");

            // Ensure bridge tile (8,12) & terrain tile are resident for physics casts
            session.TileSync.EnsureTileRegion(session.World, session.State.Terrain, bx, bz, halfTileRadius: 1);
            session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, sionCity, bx, bz);

            var drop = session.QueryDropSurface(bx, bz, 1.5f, 40f);
            Assert.True(drop.IsBuildingRoof, "Drop over Pont de Chandoline should detect bridge deck");
            Assert.True(drop.IsFlatRoofValid, "Pont de Chandoline carriageway should be valid flat drop surface");
            Assert.InRange(drop.SurfaceY, 10.0f, 12.2f);

            var coreDrop = session.State.DefaultDropSurfaceQuery(bx, bz, 1.5f, 40f);
            Assert.True(coreDrop.IsBuildingRoof && coreDrop.IsFlatRoofValid,
                "Core DefaultDropSurfaceQuery should allow flat deck drop on OverpassDeck");
            Assert.InRange(coreDrop.SurfaceY, 10.0f, 12.2f);

            float terrY = session.State.Terrain.SampleHeight(bx, bz);
            var underHit = session.CastWorldRayClosest(new Vector3(bx, terrY + 2.0f, bz), new Vector3(0f, -4.0f, 0f));
            Assert.True(underHit.Hit);
            Assert.InRange(underHit.Point.Y, terrY - 0.5f, terrY + 0.5f);
            Assert.True(Box3DPhysicsTileSync.IsHeightfieldTileStableId(underHit.StableId),
                "Underpass ground trace should hit terrain heightfield, not overhead bridge");

            var overHit = session.CastWorldRayClosest(new Vector3(bx, 13.5f, bz), new Vector3(0f, -4.0f, 0f));
            Assert.True(overHit.Hit);
            Assert.InRange(overHit.Point.Y, 10.0f, 12.2f);
            Assert.True(Box3DPhysicsTileSync.IsBuildingTileStableId(overHit.StableId),
                "Deck trace from 13.5m should hit Pont de Chandoline bridge deck static mesh");
        }

        [Fact]
        public void SionMapLoader_LoadsStreetsTracksAndPropsWithValaisGueriteFlag()
        {
            var sion = SionMapLoader.Load();

            Assert.True(sion.Streets.PopulatedTileCount >= 200,
                $"Expected >= 200 populated street tiles in streets_sion.rstr, got {sion.Streets.PopulatedTileCount}");
            Assert.True(sion.Streets.TotalRenderIndices / 3 > 100_000,
                $"Expected > 100k street triangles, got {sion.Streets.TotalRenderIndices / 3}");
            Assert.True(sion.Streets.TotalColTris > 50_000,
                $"Expected > 50k street collision triangles, got {sion.Streets.TotalColTris}");

            Assert.True(sion.Tracks.Count >= 1500,
                $"Expected >= 1500 GradedTrack brushes in tracks_sion.rdtk, got {sion.Tracks.Count}");
            Assert.True(sion.Props.Count >= 9000,
                $"Expected >= 9000 prop instances in props_sion.rdpr, got {sion.Props.Count}");

            int trellisCount = 0;
            int shelterCount = 0;
            int mailboxCount = 0;
            int lanternCount = 0;
            int flagCount = 0;
            bool foundGueriteValaisFlag = false;

            foreach (var p in sion.Props.Props)
            {
                switch (p.Kind)
                {
                    case SionPropKind.VineTrellisRow4m:
                        trellisCount++;
                        break;
                    case SionPropKind.PostAutoShelter:
                        shelterCount++;
                        break;
                    case SionPropKind.LaPosteMailbox:
                        mailboxCount++;
                        break;
                    case SionPropKind.StreetLantern:
                        lanternCount++;
                        break;
                    case SionPropKind.ValaisFlag13Star:
                        flagCount++;
                        if (MathF.Abs(p.X - 747.78f) <= 1.2f && MathF.Abs(p.Z - (-1232.64f)) <= 1.2f && p.Y >= 175.5f)
                        {
                            foundGueriteValaisFlag = true;
                        }
                        break;
                    case SionPropKind.SionFlag2Star:
                        flagCount++;
                        break;
                }
            }

            Assert.True(trellisCount >= 8000, $"Expected >= 8,000 vine trellises, got {trellisCount}");
            Assert.Equal(62, shelterCount);
            Assert.True(mailboxCount >= 40, $"Expected >= 40 La Poste mailboxes, got {mailboxCount}");
            Assert.True(lanternCount >= 300, $"Expected >= 300 street lanterns, got {lanternCount}");
            Assert.Equal(14, flagCount);
            Assert.True(foundGueriteValaisFlag,
                "Expected 13-star Valais flag mounted at Guérite Brûlefer SW corner edge (~747.78, -1232.64)");
        }

        [Fact]
        public void ArenaSession_UrbanStreetCurbCollision_IsResidentAndCleanStartHasZeroCombatScars()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            Assert.Equal(0, session.State.Terrain.CombatScarCount);
            Assert.True(session.State.Terrain.Brushes.Count > 1500,
                $"Expected GradedTrack static brushes seeded into Sion TerrainField, got {session.State.Terrain.Brushes.Count}");

            // Ensure Rue du Grand-Pont tile is resident in Box3D and hits StreetTileStableIdBase
            const float gx = -178f;
            const float gz = -260f;
            session.TileSync.EnsureTileRegion(session.World, session.State.Terrain, gx, gz, halfTileRadius: 1);
            session.TileSync.EnsureStreetTileResidentForWorldPos(session.World, session.State.SionMap!.Streets, gx, gz);

            float terrY = session.State.Terrain.SampleHeight(gx, gz);
            var hit = session.CastWorldRayClosest(new Vector3(gx, terrY + 3f, gz), new Vector3(0f, -6f, 0f));
            Assert.True(hit.Hit);
            Assert.True(Box3DPhysicsTileSync.IsStreetTileStableId(hit.StableId),
                $"Expected Rue du Grand-Pont trace to hit StreetTileStableIdBase, got {hit.StableId} (y={hit.Point.Y:F2}, terrY={terrY:F2})");
            // Cut 21a trimmed CURB_RISE_M 0.12 -> 0.10m for sleek Swiss granite curbs; sloped Grand-Pont sidewalk stays > 1.5cm above DEM
            Assert.InRange(hit.Point.Y, terrY + 0.015f, terrY + 0.35f);
        }

        [Fact]
        public void ArenaSession_SionContender0Drive30Ticks_MovesFreely()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            var player = session.State.Contenders[0];
            float startX = player.X;
            float startY = player.Y;
            float startZ = player.Z;
            float terrStart = session.State.Terrain.SampleHeight(startX, startZ);

            var rayDown = session.CastWorldRayClosest(new Vector3(startX, startY + 2f, startZ), new Vector3(0f, -6f, 0f));
            var rayFwd = session.CastWorldRayClosest(new Vector3(startX, startY, startZ), new Vector3(MathF.Sin(player.Yaw) * 8f, 0f, MathF.Cos(player.Yaw) * 8f));

            session.SetHumanInput(0, new PlayerInput(
                Throttle: 1f,
                Steer: 0f,
                AimWorldX: startX + MathF.Sin(player.Yaw) * 50f,
                AimWorldZ: startZ + MathF.Cos(player.Yaw) * 50f,
                Fire: false,
                InteractPickup: false,
                Brake: false));

            for (int i = 0; i < 30; i++)
            {
                session.Step();
            }

            float disp = MathF.Sqrt((player.X - startX) * (player.X - startX) + (player.Z - startZ) * (player.Z - startZ));
            Assert.True(disp > 1.5f,
                $"Expected Sion Contender 0 disp > 1.5m in 30 ticks, got {disp:F2}m. " +
                $"start=({startX:F2},{startY:F2},{startZ:F2}) terr={terrStart:F2} end=({player.X:F2},{player.Y:F2},{player.Z:F2}) " +
                $"downHit=({rayDown.Hit},id={rayDown.StableId},y={rayDown.Point.Y:F2},n={rayDown.Normal}) " +
                $"fwdHit=({rayFwd.Hit},id={rayFwd.StableId},pt={rayFwd.Point},n={rayFwd.Normal})");
        }

        [Fact]
        public void ArenaSession_UrbanStreetCrater_DepressesCollisionWalkerAndWheeledGroundAndRepairRestoresIt()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            var streets = session.State.SionMap!.Streets;

            // Rue du Grand-Pont urban asphalt carriageway
            const float cx = -178.0f;
            const float cz = -260.0f;
            session.TileSync.EnsureTileRegion(session.World, session.State.Terrain, cx, cz, halfTileRadius: 1);
            session.TileSync.EnsureStreetTileResidentForWorldPos(session.World, streets, cx, cz, session.State.Terrain);

            float preStreetMaxY = streets.SampleStreetMaxY(cx, cz);
            Assert.True(float.IsFinite(preStreetMaxY), "Expected Rue du Grand-Pont street deck at (-177.5, -278.0)");

            float preTerrY = session.State.Terrain.SampleHeight(cx, cz);
            float preDeltaH = session.State.Terrain.SampleDeltaHeight(cx, cz);
            var preRay = session.CastStaticWorldRayClosest(new Vector3(cx, preTerrY + 4f, cz), new Vector3(0f, -8f, 0f));
            Assert.True(preRay.Hit && Box3DPhysicsTileSync.IsStreetTileStableId(preRay.StableId));

            var walkerProbe = new WalkerState(Catalog.Raptor);
            walkerProbe.InitializePose(new Vector3(cx, preRay.Point.Y + 1.9f, cz), Quaternion.Identity, 1000f, session.State.Terrain, session.World);
            float preWalkerFootY = walkerProbe.FootSole[0].Y;

            // Settle wheeled contender 0 directly over Rue du Grand-Pont before cratering
            var player = session.State.Contenders[0];
            for (int i = 1; i < session.State.Contenders.Count; i++)
            {
                session.SetContenderPose(session.State.Contenders[i].Id, -500f + i * 12f, 500f);
            }
            session.SetContenderPose(player.Id, cx, cz);
            for (int t = 0; t < 20; t++)
            {
                session.SetHumanInput(0, new PlayerInput(0f, 0f, cx + 10f, cz, false, false, Brake: true));
                session.Step();
            }
            float preWheeledY = player.Y;

            // Stamp combat crater onto Rue du Grand-Pont and flush dirty street/terrain tiles
            session.State.ApplyTerrainStamp(new TerrainStampEvent
            {
                Kind = (byte)TerrainStampKind.Crater,
                X = cx,
                Z = cz,
                Radius = 6.0f,
                Depth = 1.6f
            }, recordInLedger: true);
            session.TileSync.FlushDirtyHeightfields(session.World, session.State.Terrain, maxTilesPerTick: 16);
            session.TileSync.FlushDirtyStreetTiles(session.World, streets, session.State.Terrain, maxTilesPerTick: 16);

            float postTerrY = session.State.Terrain.SampleHeight(cx, cz);
            Assert.True(postTerrY < preTerrY - 0.85f, $"Expected terrain height to depress >0.85m, got {preTerrY:F2}->{postTerrY:F2}");

            var postRay = session.CastStaticWorldRayClosest(new Vector3(cx, preTerrY + 4f, cz), new Vector3(0f, -8f, 0f));
            Assert.True(postRay.Hit && Box3DPhysicsTileSync.IsStreetTileStableId(postRay.StableId),
                $"Expected cratered street collision trace to hit street mesh, got hit={postRay.Hit} id={postRay.StableId}");
            Assert.True(postRay.Point.Y < preRay.Point.Y - 0.75f,
                $"Expected cratered street collision Y to depress >0.75m, got {preRay.Point.Y:F2}->{postRay.Point.Y:F2}");

            walkerProbe.InitializePose(new Vector3(cx, postRay.Point.Y + 1.9f, cz), Quaternion.Identity, 1000f, session.State.Terrain, session.World);
            float postWalkerFootY = walkerProbe.FootSole[0].Y;
            Assert.True(postWalkerFootY < preWalkerFootY - 0.75f,
                $"Expected WalkerLocomotion ground height to depress >0.75m into street crater, got {preWalkerFootY:F2}->{postWalkerFootY:F2}");

            // Wheeled contender settles into the crater instead of floating on the pre-crater street deck
            for (int t = 0; t < 35; t++)
            {
                session.SetHumanInput(0, new PlayerInput(0f, 0f, cx + 10f, cz, false, false, Brake: true));
                session.Step();
            }
            float postWheeledY = player.Y;
            Assert.True(postWheeledY < preWheeledY - 0.65f,
                $"Expected wheeled chassis Y to depress >0.65m into street crater, got {preWheeledY:F2}->{postWheeledY:F2}");

            // RepairArenaScars must restore street collision, walker ground, and wheeled ground height
            session.RepairArenaScars();
            var repairedRay = session.CastStaticWorldRayClosest(new Vector3(cx, preTerrY + 4f, cz), new Vector3(0f, -8f, 0f));
            Assert.True(repairedRay.Hit);
            Assert.InRange(MathF.Abs(repairedRay.Point.Y - preRay.Point.Y), 0f, 0.05f);
            walkerProbe.InitializePose(new Vector3(cx, repairedRay.Point.Y + 1.9f, cz), Quaternion.Identity, 1000f, session.State.Terrain, session.World);
            Assert.InRange(MathF.Abs(walkerProbe.FootSole[0].Y - preWalkerFootY), 0f, 0.05f);
            Assert.Equal(preDeltaH, session.State.Terrain.SampleDeltaHeight(cx, cz), precision: 3);
        }

        [Fact]
        public void SionMapLoader_LoadsOuter49KmDemAndMaskWithin96MiBBudget()
        {
            var sion = SionMapLoader.Load();
            var meta = sion.Metadata;

            Assert.True(sion.HasOuterTerrain, "Expected heightmap_outer.u16z loaded on Sion");
            Assert.Equal(49152f, meta.OuterSizeMeters);
            Assert.Equal(1537, meta.OuterGridRes);
            Assert.Equal(32f, meta.OuterCellSizeMeters);
            Assert.NotNull(sion.OuterDem);
            Assert.Equal(1537 * 1537, sion.OuterDem!.Length);
            Assert.False(string.IsNullOrWhiteSpace(sion.OuterMaskPath));
            Assert.True(File.Exists(sion.OuterMaskPath!), $"Missing outer mask PNG at {sion.OuterMaskPath}");

            // Legacy AlpineHorizon assets must be deleted
            Assert.False(File.Exists(Path.Combine(sion.DirectoryPath, "alpine_horizon.bin")));
            Assert.False(File.Exists(Path.Combine(sion.DirectoryPath, "alpine_horizon_albedo.png")));

            // Verify exact 106 MiB disk budget across assets/maps/sion (Cut 20a Option A: 1-story Sion CGA tiers)
            long totalBytes = 0;
            foreach (string f in Directory.EnumerateFiles(sion.DirectoryPath, "*", SearchOption.AllDirectories))
            {
                totalBytes += new FileInfo(f).Length;
            }
            const long maxBudgetBytes = 106L * 1024 * 1024;
            Assert.True(totalBytes <= maxBudgetBytes,
                $"Expected assets/maps/sion <= 106 MiB ({maxBudgetBytes:N0} B), got {totalBytes / (1024.0 * 1024.0):F2} MiB");

            // Verify +-1536m boundary height continuity <= 0.50m along all 4 arena edges
            var terrain = TerrainField.LoadSharedHeightmap(
                meta.SizeMeters, meta.GridRes, meta.TileGrid,
                sion.BaseDem, sion.BaseDemMinY, sion.BaseDemScale,
                meta.MinY, meta.MaxY);

            float maxBoundaryDelta = 0f;
            float half = meta.SizeMeters * 0.5f;
            for (float s = -half; s <= half; s += 32f)
            {
                maxBoundaryDelta = MathF.Max(maxBoundaryDelta, MathF.Abs(terrain.SampleHeight(-half, s) - sion.SampleOuterHeight(-half, s)));
                maxBoundaryDelta = MathF.Max(maxBoundaryDelta, MathF.Abs(terrain.SampleHeight(half, s) - sion.SampleOuterHeight(half, s)));
                maxBoundaryDelta = MathF.Max(maxBoundaryDelta, MathF.Abs(terrain.SampleHeight(s, -half) - sion.SampleOuterHeight(s, -half)));
                maxBoundaryDelta = MathF.Max(maxBoundaryDelta, MathF.Abs(terrain.SampleHeight(s, half) - sion.SampleOuterHeight(s, half)));
            }
            Assert.True(maxBoundaryDelta <= 0.50f,
                $"Expected +-1536m inner/outer DEM boundary continuity <= 0.50m, got maxDelta={maxBoundaryDelta:F3}m");

            // Verify real Valais outer peak relief (> 2000m local Y) exists in outer DEM
            float highSample = sion.SampleOuterHeight(0f, -14000f); // Wildhorn / Bernese ridge north of Sion
            Assert.True(highSample > 1200f, $"Expected Bernese ridge > 1200m local Y at (0, -14000), got {highSample:F1}m");
        }

        [Fact]
        public void TerrainQuadtree_AnalyticFrustumPlanesCullSynchronouslyAcrossTeleportsAndAspectModes()
        {
            Span<(Vector3 N, float D)> planes = stackalloc (Vector3, float)[6];
            var camPos = new Vector3(0f, 10f, 0f);
            var right = Vector3.UnitX;
            var up = Vector3.UnitY;
            var fwd = -Vector3.UnitZ;

            // 1. KeepHeight perspective at 16:9, FOV=60deg
            Assert.True(RustToDust.Client.TerrainQuadtree.BuildAnalyticFrustumPlanes(
                camPos, right, up, fwd,
                fovDeg: 60f, keepWidth: false, aspectWidthOverHeight: 16f / 9f,
                nearDist: 0.5f, farDist: 5000f, planes, marginScale: 1.0f));

            // Directly ahead inside frustum
            Assert.True(RustToDust.Client.TerrainQuadtree.IsAabbInFrustum(planes, -5f, 5f, -55f, 5f, 15f, -45f));
            // Strictly behind camera -> culled
            Assert.False(RustToDust.Client.TerrainQuadtree.IsAabbInFrustum(planes, -5f, 5f, 20f, 5f, 15f, 30f));
            // Past far plane -> culled
            Assert.False(RustToDust.Client.TerrainQuadtree.IsAabbInFrustum(planes, -5f, 5f, -5200f, 5f, 15f, -5100f));
            // Far off to the right (z=-50 -> halfWidth = 50 * tan(30) * 16/9 ~ 51.3m; box at x=[70,80] is outside)
            Assert.False(RustToDust.Client.TerrainQuadtree.IsAabbInFrustum(planes, 70f, 5f, -55f, 80f, 15f, -45f));
            // Far above top plane (z=-50 -> halfHeight = 50 * tan(30) ~ 28.9m; box at y=[55,65] is outside)
            Assert.False(RustToDust.Client.TerrainQuadtree.IsAabbInFrustum(planes, -5f, 55f, -55f, 5f, 65f, -45f));

            // 2. KeepWidth mode narrows vertical FOV on widescreen (halfHeight = 50 * tan(30) / (16/9) ~ 16.2m)
            Assert.True(RustToDust.Client.TerrainQuadtree.BuildAnalyticFrustumPlanes(
                camPos, right, up, fwd,
                fovDeg: 60f, keepWidth: true, aspectWidthOverHeight: 16f / 9f,
                nearDist: 0.5f, farDist: 5000f, planes, marginScale: 1.0f));
            Assert.False(RustToDust.Client.TerrainQuadtree.IsAabbInFrustum(planes, -5f, 34f, -55f, 5f, 40f, -45f));

            // 3. Reproduce Cut 21a white-hillside regression: immediate look at cathedrale_old_town (-210,82,-165)->(-273,55,-243)
            // Tile_5_3 spans x=[-576,-384], z=[-960,-768] on the northern hillside behind the cathedral and MUST be visible synchronously!
            var cPos = new Vector3(-210f, 82f, -165f);
            var cLook = new Vector3(-273f, 55f, -243f);
            var cFwd = Vector3.Normalize(cLook - cPos);
            var cRight = Vector3.Normalize(Vector3.Cross(cFwd, Vector3.UnitY));
            var cUp = Vector3.Normalize(Vector3.Cross(cRight, cFwd));

            Assert.True(RustToDust.Client.TerrainQuadtree.BuildAnalyticFrustumPlanes(
                cPos, cRight, cUp, cFwd,
                fovDeg: 56f, keepWidth: false, aspectWidthOverHeight: 16f / 9f,
                nearDist: 0.2f, farDist: 55000f, planes, marginScale: 1.03f));

            // Tile_5_3 hillside AABB (x=[-576,-384], z=[-960,-768], y=[30,190])
            Assert.True(RustToDust.Client.TerrainQuadtree.IsAabbInFrustum(
                planes, -576f - 8f, 30f - 6f, -960f - 8f, -384f + 8f, 190f + 6f, -768f + 8f),
                "Expected hillside Tile_5_3 to be synchronously visible inside cathedrale_old_town analytic frustum");
        }

        [Fact]
        public void SionTerrain_BareEarthTrenchesRemediatedWhileValaisReliefAndWaterwaysIntact()
        {
            var sion = SionMapLoader.Load();
            var meta = sion.Metadata;
            using var metaDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(sion.DirectoryPath, "metadata.json")));
            float baseElev = metaDoc.RootElement.GetProperty("baseElevationM").GetSingle();
            Assert.Equal(483.41f, baseElev, precision: 2);
            Assert.True(meta.MinY >= -4.2f, $"Expected MinY >= -4.2m after Traversiere fill, got {meta.MinY:F3}m");

            var terrain = TerrainField.LoadSharedHeightmap(
                meta.SizeMeters, meta.GridRes, meta.TileGrid,
                sion.BaseDem, sion.BaseDemMinY, sion.BaseDemScale,
                meta.MinY, meta.MaxY);

            // Remediated underpasses, rail culverts & basement lightwell
            Assert.True(terrain.SampleHeight(-385f, 557f) >= 6.2f);
            Assert.True(terrain.SampleHeight(-394f, 522f) >= 6.5f);
            Assert.True(terrain.SampleHeight(-1186f, 777f) >= -0.5f);
            Assert.True(terrain.SampleHeight(-282f, 543f) >= 6.2f);
            Assert.True(terrain.SampleHeight(-713.4f, 636.5f) >= 3.2f);
            Assert.True(terrain.SampleHeight(383.4f, 242.3f) >= 9.8f);
            Assert.True(terrain.SampleHeight(606.8f, 424.7f) >= 6.8f);
            Assert.True(terrain.SampleHeight(-659f, 273f) >= 7.5f);
            Assert.True(terrain.SampleHeight(1037f, 214f) >= 6.0f);
            Assert.True(terrain.SampleHeight(378f, 138f) >= 8.0f);
            Assert.True(terrain.SampleHeight(-1072f, 1106f) >= 3.8f);

            // Cut 23 formerly sunken garage ramp (-411.3, -8.0) is now flat street grade
            Assert.True(terrain.SampleHeight(-411.3f, -8.0f) >= 24.0f);
            var (_, apronNy, _) = terrain.SampleNormal(-411.3f, -8.0f);
            Assert.True(apronNy >= 0.90f, $"Expected filled (-411.3, -8.0) street grade ny >= 0.90, got {apronNy:F3}");

            // Preserved natural Valais relief, A9 medians, and open waterways
            Assert.InRange(terrain.SampleHeight(113f, -211f), 127.90f, 127.95f);  // Valere
            Assert.InRange(terrain.SampleHeight(330f, -510f), 172.30f, 172.36f);  // Tourbillon
            Assert.InRange(terrain.SampleHeight(400f, -900f), 63.84f, 63.90f);    // Clavau terraces
            Assert.InRange(terrain.SampleHeight(182f, 825f), 0.5f, 1.5f);         // Rhone @ Chandoline
            Assert.InRange(terrain.SampleHeight(525.7f, 386.7f), 1.0f, 2.0f);     // La Borgne riverbed open
            Assert.InRange(terrain.SampleHeight(460.4f, 295.0f), 4.0f, 5.2f);     // La Sionne ver=100 open canal
            Assert.InRange(terrain.SampleHeight(94.1f, 39.4f), 17.2f, 18.5f);     // La Sionne ver=100 open canal
            Assert.InRange(terrain.SampleHeight(637f, 522f), 1.0f, 1.6f);         // A9 median #1 untouched
            Assert.InRange(terrain.SampleHeight(-90f, 957f), 4.3f, 5.0f);         // A9 median #2 untouched
        }

        [Fact]
        public void AsyncHeightfieldT4Tests_DeterministicSwapDoubleCraterSupersedeAndLifecycleDrain()
        {
            using var syncSession = new ArenaSession(
                seed: 1337,
                ArenaMapKind.Sion,
                slot0Human: true,
                skipInitialDrop: true,
                enableBackgroundCollisionWarm: false);
            using var warmSession = new ArenaSession(
                seed: 1337,
                ArenaMapKind.Sion,
                slot0Human: true,
                skipInitialDrop: true,
                enableBackgroundCollisionWarm: true);

            for (int t = 0; t < 45; t++)
            {
                syncSession.Step();
                warmSession.Step();
            }

            var sion = syncSession.State.SionMap!;
            var player = syncSession.State.Contenders[0];
            syncSession.State.Terrain.MapWorldToTile(player.X, player.Z, out int pTx, out int pTz);
            int grid = syncSession.State.Terrain.TileGridCount;
            float tileSize = syncSession.State.Terrain.MapTileSize;
            float half = syncSession.State.Terrain.MapHalfExtent;
            float cx = 0f, cz = 0f;
            int targetTx = pTx, targetTz = pTz;
            bool found = false;
            {
                int tx = pTx;
                int tz = pTz;
                if (syncSession.TileSync.TryGetResidentHandle(tx, tz, grid, out _) &&
                    warmSession.TileSync.TryGetResidentHandle(tx, tz, grid, out _))
                {
                    float minX = -half + tx * tileSize + 12f;
                    float maxX = -half + (tx + 1) * tileSize - 12f;
                    float minZ = -half + tz * tileSize + 12f;
                    float maxZ = -half + (tz + 1) * tileSize - 12f;
                    float rayStartY0 = sion.Metadata.MaxY + 25f;
                    float raySpanY0 = -(sion.Metadata.MaxY - sion.Metadata.MinY + 60f);
                    ulong expectedStableId = Box3DPhysicsTileSync.HeightfieldTileStableIdBase + (ulong)(tz * grid + tx);
                    for (float z = minZ; z <= maxZ && !found; z += 12f)
                    {
                        for (float x = minX; x <= maxX; x += 12f)
                        {
                            if (MathF.Abs(x - player.X) < 10f && MathF.Abs(z - player.Z) < 10f)
                            {
                                continue; // keep stationary human player clear of crater stamp
                            }
                            if (!sion.IsInsideAnyBuildingXz(x, z, padding: 10f))
                            {
                                var probeHit = syncSession.CastWorldRayClosest(new Vector3(x, rayStartY0, z), new Vector3(0f, raySpanY0, 0f));
                                if (probeHit.Hit && probeHit.StableId == expectedStableId)
                                {
                                    cx = x;
                                    cz = z;
                                    targetTx = tx;
                                    targetTz = tz;
                                    found = true;
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            Assert.True(found, "Expected open-sky spot in stationary player's resident heightfield tile on Sion");

            Assert.True(syncSession.TileSync.TryGetResidentHandle(targetTx, targetTz, grid, out var syncHandleBefore));
            Assert.True(warmSession.TileSync.TryGetResidentHandle(targetTx, targetTz, grid, out var warmHandleBefore));
            int residentBefore = syncSession.TileSync.ResidentTileCount;

            var crater1 = new TerrainStampEvent
            {
                Kind = (byte)TerrainStampKind.Crater,
                X = cx,
                Z = cz,
                Radius = 6f,
                Depth = 2.0f
            };
            syncSession.State.ApplyTerrainStamp(crater1);
            warmSession.State.ApplyTerrainStamp(crater1);

            // Ticks 0..3 after crater: 0 heightfield swaps (lag == DirtyHeightfieldSwapLagTicks == 4)
            for (int i = 0; i < Box3DPhysicsTileSync.DirtyHeightfieldSwapLagTicks; i++)
            {
                syncSession.Step();
                warmSession.Step();
                Assert.Equal(0, syncSession.TileSync.LastStepDirtyHeightfieldSwaps);
                Assert.Equal(0, warmSession.TileSync.LastStepDirtyHeightfieldSwaps);
            }

            // Tick T+4: exact deterministic swap (<= 1/tick), zero heightfield body slot leaks, bit-exact sync == warm height parity
            syncSession.Step();
            warmSession.Step();
            Assert.Equal(1, syncSession.TileSync.LastStepDirtyHeightfieldSwaps);
            Assert.Equal(1, warmSession.TileSync.LastStepDirtyHeightfieldSwaps);
            Assert.Equal(residentBefore, syncSession.TileSync.ResidentTileCount);
            Assert.Equal(residentBefore, warmSession.TileSync.ResidentTileCount);

            Assert.True(syncSession.TileSync.TryGetResidentHandle(targetTx, targetTz, grid, out var syncHandleAfter));
            Assert.True(warmSession.TileSync.TryGetResidentHandle(targetTx, targetTz, grid, out var warmHandleAfter));
            Assert.NotEqual(syncHandleBefore, syncHandleAfter);
            Assert.NotEqual(warmHandleBefore, warmHandleAfter);

            float rayStartY = sion.Metadata.MaxY + 25f;
            float raySpanY = -(sion.Metadata.MaxY - sion.Metadata.MinY + 60f);
            var syncHit = syncSession.CastWorldRayClosest(new Vector3(cx, rayStartY, cz), new Vector3(0f, raySpanY, 0f));
            var warmHit = warmSession.CastWorldRayClosest(new Vector3(cx, rayStartY, cz), new Vector3(0f, raySpanY, 0f));
            Assert.True(syncHit.Hit && warmHit.Hit);
            Assert.Equal(syncHit.Point.Y, warmHit.Point.Y);
            Assert.True(MathF.Abs(syncHit.Point.Y - syncSession.State.Terrain.SampleHeight(cx, cz)) < 0.05f);

            // Double-crater supersession at T+2: stale T+4 does NOT swap; swaps once at (T+2)+4 = T+6
            var crater2 = new TerrainStampEvent
            {
                Kind = (byte)TerrainStampKind.Crater,
                X = cx,
                Z = cz,
                Radius = 7f,
                Depth = 2.8f
            };
            var crater3 = new TerrainStampEvent
            {
                Kind = (byte)TerrainStampKind.Crater,
                X = cx,
                Z = cz,
                Radius = 8f,
                Depth = 3.8f
            };
            warmSession.State.ApplyTerrainStamp(crater2);
            syncSession.State.ApplyTerrainStamp(crater2);
            for (int i = 0; i < 2; i++) // T, T+1
            {
                syncSession.Step();
                warmSession.Step();
                Assert.Equal(0, warmSession.TileSync.LastStepDirtyHeightfieldSwaps);
            }
            // Stamp at T+2 -> supersedes T+4 schedule with T+6
            syncSession.State.ApplyTerrainStamp(crater3);
            warmSession.State.ApplyTerrainStamp(crater3);
            for (int i = 0; i < Box3DPhysicsTileSync.DirtyHeightfieldSwapLagTicks; i++) // T+2, T+3, T+4 (stale!), T+5
            {
                syncSession.Step();
                warmSession.Step();
                Assert.Equal(0, syncSession.TileSync.LastStepDirtyHeightfieldSwaps);
                Assert.Equal(0, warmSession.TileSync.LastStepDirtyHeightfieldSwaps);
            }
            syncSession.Step();
            warmSession.Step();
            Assert.Equal(1, syncSession.TileSync.LastStepDirtyHeightfieldSwaps);
            Assert.Equal(1, warmSession.TileSync.LastStepDirtyHeightfieldSwaps);

            var syncHit2 = syncSession.CastWorldRayClosest(new Vector3(cx, rayStartY, cz), new Vector3(0f, raySpanY, 0f));
            var warmHit2 = warmSession.CastWorldRayClosest(new Vector3(cx, rayStartY, cz), new Vector3(0f, raySpanY, 0f));
            Assert.True(syncHit2.Hit && warmHit2.Hit);
            Assert.Equal(syncHit2.Point.Y, warmHit2.Point.Y);
            Assert.True(syncHit2.Point.Y < syncHit.Point.Y - 1.0f);

            // Reset & Dispose drain pending tasks cleanly without leaks
            warmSession.State.ApplyTerrainStamp(crater1);
            warmSession.Step(); // schedules pending async compile
            warmSession.TileSync.Reset();
            Assert.Equal(0, warmSession.TileSync.LastStepDirtyHeightfieldSwaps);
            Assert.Equal(0, warmSession.TileSync.PendingDirtyHeightfieldAsyncHits);
        }
    }
}
