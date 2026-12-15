using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Numerics;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;
using Ymir.Box3D;

namespace RustToDust.Tests
{
    [Collection("SionShockSolver")]
    public sealed class SionCityDestructionTests
    {
        private static (CgaBuildingMeta Bldg, CgaZoneMeta WallZone, Vector3 OutsideA, Vector3 InsideB) FindIsolatedBreachableWallBay(ArenaSession session)
        {
            var city = session.State.SionCity!;
            var sion = session.State.SionMap!;
            var terrain = session.State.Terrain;

            foreach (var b in city.Catalog.Buildings)
            {
                if (b.MicroZone != CgaMicroZone.Suburban)
                {
                    continue;
                }
                if (b.ZoneCount < 6 || MathF.Abs(b.BoundsMin.X) > 650f || MathF.Abs(b.BoundsMin.Z) > 650f)
                {
                    continue;
                }

                float bCx = 0.5f * (b.BoundsMin.X + b.BoundsMax.X);
                float bCz = 0.5f * (b.BoundsMin.Z + b.BoundsMax.Z);
                float halfX = 0.5f * (b.BoundsMax.X - b.BoundsMin.X);
                float halfZ = 0.5f * (b.BoundsMax.Z - b.BoundsMin.Z);
                if (halfX < 4.5f || halfZ < 4.5f)
                {
                    continue;
                }

                var zones = city.Catalog.GetZonesForBuilding(b.BuildingId);
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    var z = zones[zi];
                    if (z.Kind != CgaZoneKind.WallBay || z.BoundsMin.Y > b.GroundY + 7.5f || z.MaxHp > 1800f)
                    {
                        continue;
                    }

                    // Test a ray from outside the building through this WallBay to the interior just behind it
                    float wCx = 0.5f * (z.BoundsMin.X + z.BoundsMax.X);
                    float wCz = 0.5f * (z.BoundsMin.Z + z.BoundsMax.Z);
                    float dx = bCx - wCx;
                    float dz = bCz - wCz;
                    float len = MathF.Sqrt(dx * dx + dz * dz);
                    if (len < 1.5f)
                    {
                        continue;
                    }
                    float nx = dx / len;
                    float nz = dz / len;
                    float rayY = 0.5f * (z.BoundsMin.Y + z.BoundsMax.Y);

                    Vector3 outsideA = new(wCx - nx * 8.0f, rayY, wCz - nz * 8.0f);
                    Vector3 insideB = new(wCx + nx * 2.4f, rayY, wCz + nz * 2.4f);

                    if (sion.IsInsideAnyBuildingXz(outsideA.X, outsideA.Z, 1.5f))
                    {
                        continue;
                    }
                    if (terrain.Raycast(outsideA.X, outsideA.Y, outsideA.Z, nx, 0f, nz, 12f, out _, out _, out _, out _))
                    {
                        continue;
                    }

                    // Ensure Box3D building tile is loaded and ray currently hits a building wall mesh directly
                    if (!session.HasLineOfSight(outsideA.X, outsideA.Y, outsideA.Z, insideB.X, insideB.Y, insideB.Z))
                    {
                        var preHit = session.CastWorldRayClosest(outsideA, insideB - outsideA);
                        if (preHit.Hit && Box3DPhysicsTileSync.IsBuildingTileStableId(preHit.StableId))
                        {
                            return (b, z, outsideA, insideB);
                        }
                    }
                }
            }

            throw new InvalidOperationException("Expected at least one isolated breachable OldTown/Suburban WallBay.");
        }

        [Fact]
        public void SionCityDestruction_BreachOpensLineOfSightAndAllowsFollowUpShotThroughOpening()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            var city = session.State.SionCity!;
            var (bldg, wallZone, outsideA, insideB) = FindIsolatedBreachableWallBay(session);

            Assert.False(session.HasLineOfSight(outsideA.X, outsideA.Y, outsideA.Z, insideB.X, insideB.Y, insideB.Z));

            // Fire heavy Sabot slugs directly into the front WallBay via OrdnanceRuntime
            Vector3 shotDir = Vector3.Normalize(insideB - outsideA);
            var sabot = ProceduralWeaponGenerator.CreateDreamWeapon(WeaponArchetypeKind.SabotSlugCannon);
            var events = new List<ISimEvent>();
            session.DrainStepEvents(events);

            bool sawFracture = false;
            bool sawCollapse = false;
            bool losOpened = false;
            for (int shot = 0; shot < 18 && !losOpened; shot++)
            {
                session.Ordnance.FireWeapon(new OrdnanceFireRequest(
                    Module: new MountedModule(sabot.Module, "hp.weapon.main", sabot.Module.OptimalTemp),
                    ShooterStableId: ArenaSession.ContenderStableIdBase,
                    ShooterContender: session.State.Contenders[0],
                    ShooterLabel: "Breacher",
                    IsSpectatorShooter: false,
                    ShooterEntityId: 0,
                    ShooterPos: outsideA,
                    MuzzlePos: outsideA,
                    AimDir: shotDir,
                    AimDist: 20f,
                    SpreadRad: 0f,
                    TargetEntityStableId: 0UL,
                    RootDef: sabot.RootNode,
                    WeaponKey: sabot.Key));

                for (int t = 0; t < 15; t++)
                {
                    session.Step();
                    events.Clear();
                    session.DrainStepEvents(events);
                    foreach (var ev in events)
                    {
                        if (ev is BuildingFractureEvent bfe && bfe.BuildingId == bldg.BuildingId)
                        {
                            sawFracture = true;
                            if (bfe.NewlyCollapsedMask != 0UL)
                            {
                                sawCollapse = true;
                            }
                        }
                    }
                    if (sawCollapse && session.HasLineOfSight(outsideA.X, outsideA.Y, outsideA.Z, insideB.X, insideB.Y, insideB.Z))
                    {
                        losOpened = true;
                        break;
                    }
                }
            }

            Assert.True(sawFracture, "Expected BuildingFractureEvent on building wall impact");
            Assert.True(sawCollapse, $"Expected at least one WallBay zone on building {bldg.BuildingId} to collapse");
            Assert.NotEqual(0UL, city.GetCollapsedMask(bldg.BuildingId));

            // Immediately after collapse, HasLineOfSight through the breached wall bay flips false -> true!
            Assert.True(session.HasLineOfSight(outsideA.X, outsideA.Y, outsideA.Z, insideB.X, insideB.Y, insideB.Z),
                "Expected HasLineOfSight to flip true across breached WallBay");

            // Under deterministic-async-k4, Box3D dirty building swap commits deterministically at T+4.
            for (int k = 0; k < Box3DPhysicsTileSync.DirtyBuildingSwapLagTicks; k++)
            {
                session.Step();
            }

            // And a follow-up Box3D raycast passes straight through the front breach to insideB (does not stop at front wall)
            float dist = Vector3.Distance(outsideA, insideB);
            var followUpHit = session.CastWorldRayClosest(outsideA, shotDir * dist);
            Assert.False(followUpHit.Hit,
                $"Expected follow-up shot ray through breached opening to clear to interior point (hit at {followUpHit.Point})");
        }

        [Fact]
        public void SionCityDestruction_SmallArmsCannotLevelWallsAndFortressStoneResistsMoreThanMasonry()
        {
            var sion = SionMapLoader.Load();
            var city = new SionCityDestructionState(sion.CityCatalog!);

            var masonryBldg = city.Catalog.Buildings.First(b => b.MicroZone == CgaMicroZone.OldTown && b.ZoneCount >= 6);
            var fortressBldg = city.Catalog.Buildings.First(b => b.MicroZone == CgaMicroZone.Fortress && b.ZoneCount >= 2);

            var mZone = city.Catalog.GetZonesForBuilding(masonryBldg.BuildingId).ToArray().First(z => z.Kind == CgaZoneKind.WallBay);
            var fZone = city.Catalog.GetZonesForBuilding(fortressBldg.BuildingId).ToArray().First(z => z.MaterialClass == CgaMaterialClass.FortressStone);

            Vector3 mPt = 0.5f * (mZone.BoundsMin + mZone.BoundsMax);
            Vector3 fPt = 0.5f * (fZone.BoundsMin + fZone.BoundsMax);

            // MG 7.62mm (< 20f) cannot damage or collapse masonry or fortress stone walls
            for (int i = 0; i < 40; i++)
            {
                city.ApplyBlastDamage(mPt, 2.0f, Catalog.Mg762.WeaponDamage);
                city.ApplyBlastDamage(fPt, 2.0f, Catalog.Mg762.WeaponDamage);
            }
            Assert.Equal(0UL, city.GetCollapsedMask(masonryBldg.BuildingId));
            Assert.Equal(0UL, city.GetDamagedMask(masonryBldg.BuildingId));
            Assert.Equal(0UL, city.GetCollapsedMask(fortressBldg.BuildingId));
            Assert.Equal(0UL, city.GetDamagedMask(fortressBldg.BuildingId));

            // Compare material resistance multiplier directly: FortressStone < Concrete < Masonry < TimberOrGlass
            Assert.True(SionCityDestructionState.GetMaterialDamageMultiplier(CgaMaterialClass.FortressStone) <
                        SionCityDestructionState.GetMaterialDamageMultiplier(CgaMaterialClass.Concrete));
            Assert.True(SionCityDestructionState.GetMaterialDamageMultiplier(CgaMaterialClass.Concrete) <
                        SionCityDestructionState.GetMaterialDamageMultiplier(CgaMaterialClass.Masonry));
            Assert.True(SionCityDestructionState.GetMaterialDamageMultiplier(CgaMaterialClass.Masonry) <
                        SionCityDestructionState.GetMaterialDamageMultiplier(CgaMaterialClass.TimberOrGlass));
        }

        [Fact]
        public void SionCityDestruction_GroundSupportCollapseCascadesUpperZonesStampsWalkableRubbleAndUnlocksSpawns()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            var city = session.State.SionCity!;
            var bldg = city.Catalog.Buildings.First(b =>
                b.MicroZone == CgaMicroZone.OldTown &&
                b.ZoneCount >= 8 &&
                MathF.Abs(b.BoundsMin.X) < 600f &&
                MathF.Abs(b.BoundsMin.Z) < 600f);

            float cx = 0.5f * (bldg.BoundsMin.X + bldg.BoundsMax.X);
            float cz = 0.5f * (bldg.BoundsMin.Z + bldg.BoundsMax.Z);

            // Before collapse: footprint is solid and QueryDropSurface detects the building
            Assert.True(session.State.IsSolidBuildingAtXz(cx, cz));
            var preDrop = session.QueryDropSurface(cx, cz, 1.5f, bldg.RoofY + 25f);
            Assert.True(preDrop.IsInsideBuildingFootprint);

            float preTerrainH = session.State.Terrain.SampleHeight(cx, cz);

            // Destroy ground-anchored zones -> cascade collapses ALL upper WallBays, FloorSlabs & RoofSegments
            var fracs = new List<BuildingFractureEvent>();
            var rubbles = new List<TerrainStampEvent>();
            var zones = city.Catalog.GetZonesForBuilding(bldg.BuildingId);
            for (int zi = 0; zi < zones.Length; zi++)
            {
                if (!zones[zi].IsGroundAnchored)
                {
                    continue;
                }
                Vector3 zPt = 0.5f * (zones[zi].BoundsMin + zones[zi].BoundsMax);
                for (int hit = 0; hit < 8 && !city.IsZoneCollapsed(bldg.BuildingId, zi); hit++)
                {
                    city.ApplyBlastDamage(zPt, 6.0f, 900f, fracs, rubbles);
                }
            }

            ulong allMask = bldg.ZoneCount == 64 ? ulong.MaxValue : ((1UL << bldg.ZoneCount) - 1UL);
            Assert.Equal(allMask, city.GetCollapsedMask(bldg.BuildingId));
            Assert.True(city.IsBuildingFullyCollapsed(bldg.BuildingId));
            Assert.Contains(rubbles, r => r.Kind == (byte)TerrainStampKind.Rubble);

            foreach (var r in rubbles)
            {
                session.State.ApplyTerrainStamp(r, recordInLedger: true);
            }

            float postTerrainH = session.State.Terrain.SampleHeight(cx, cz);
            Assert.True(postTerrainH >= preTerrainH + 0.35f,
                $"Expected rubble mound to raise terrain height at leveled building ({preTerrainH:F2} -> {postTerrainH:F2})");

            // Fork 3 Option A: leveled footprint is now walkable rubble cover!
            Assert.False(session.State.IsSolidBuildingAtXz(cx, cz),
                "Expected leveled building footprint to become walkable rubble (IsSolidBuildingAtXz == false)");

            session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 8);
            var postDrop = session.QueryDropSurface(cx, cz, 1.5f, bldg.RoofY + 25f);
            Assert.False(postDrop.IsBuildingRoof);
            Assert.False(postDrop.IsInsideBuildingFootprint);
            Assert.False(postDrop.IsInsideSolidBuilding);
            Assert.True(postDrop.SurfaceY >= preTerrainH + 0.35f);
        }

        [Fact]
        public void SionCityDestruction_PersistsAcrossResetMatchAndHealsOnTick0Repair()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "rtd-cut13c-city-scar-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string scarPath = Path.Combine(tempDir, "sion_city_scars.cultcache");

            try
            {
                ushort targetBldgId;
                float cx, cz;
                ulong expectedCollapsed;
                ulong expectedDamaged;
                float rubbleTerrainY;
                float baseTerrainY;
                int tx, tz;

                using (var host1 = new ServerMatchHost(
                    IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Sion,
                    autoRestartSec: 0, scarFilePath: scarPath, persistScars: true))
                {
                    var city = host1.Session.State.SionCity!;
                    var bldg = city.Catalog.Buildings.First(b =>
                        b.MicroZone == CgaMicroZone.OldTown &&
                        b.ZoneCount >= 6 &&
                        MathF.Abs(b.BoundsMin.X) < 550f &&
                        MathF.Abs(b.BoundsMin.Z) < 550f);
                    targetBldgId = bldg.BuildingId;
                    tx = bldg.Tx;
                    tz = bldg.Tz;
                    cx = 0.5f * (bldg.BoundsMin.X + bldg.BoundsMax.X);
                    cz = 0.5f * (bldg.BoundsMin.Z + bldg.BoundsMax.Z);
                    baseTerrainY = host1.Session.State.Terrain.SampleHeight(cx, cz);

                    var fracs = new List<BuildingFractureEvent>();
                    var rubbles = new List<TerrainStampEvent>();
                    var zones = city.Catalog.GetZonesForBuilding(targetBldgId);
                    for (int zi = 0; zi < zones.Length; zi++)
                    {
                        if (!zones[zi].IsGroundAnchored) continue;
                        Vector3 zPt = 0.5f * (zones[zi].BoundsMin + zones[zi].BoundsMax);
                        for (int h = 0; h < 10 && !city.IsZoneCollapsed(targetBldgId, zi); h++)
                        {
                            city.ApplyBlastDamage(zPt, 6.0f, 900f, fracs, rubbles);
                        }
                    }

                    expectedCollapsed = city.GetCollapsedMask(targetBldgId);
                    expectedDamaged = city.GetDamagedMask(targetBldgId);
                    Assert.NotEqual(0UL, expectedCollapsed);

                    host1.Session.State.ScarLedger.RecordBuildingState(targetBldgId, expectedCollapsed, expectedDamaged);
                    foreach (var r in rubbles)
                    {
                        host1.Session.State.ApplyTerrainStamp(r, recordInLedger: true);
                    }
                    rubbleTerrainY = host1.Session.State.Terrain.SampleHeight(cx, cz);
                    Assert.True(rubbleTerrainY > baseTerrainY + 0.35f);

                    // ResetMatch preserves building scars & rubble in RAM
                    host1.ResetMatch(43, ArenaMapKind.Sion, startInLobby: false);
                    Assert.Equal(expectedCollapsed, host1.Session.State.SionCity!.GetCollapsedMask(targetBldgId));
                    Assert.Equal(expectedDamaged, host1.Session.State.SionCity!.GetDamagedMask(targetBldgId));
                    Assert.Equal(rubbleTerrainY, host1.Session.State.Terrain.SampleHeight(cx, cz), precision: 3);
                    Assert.False(host1.Session.State.IsSolidBuildingAtXz(cx, cz));
                }

                Assert.True(File.Exists(scarPath), "Expected CultCache scar file persisted on disk");

                using (var host2 = new ServerMatchHost(
                    IPAddress.Loopback, 0, seed: 44, ArenaMapKind.Sion,
                    autoRestartSec: 0, scarFilePath: scarPath, persistScars: true))
                {
                    var session2 = host2.Session;
                    var city2 = session2.State.SionCity!;
                    Assert.Equal(expectedCollapsed, city2.GetCollapsedMask(targetBldgId));
                    Assert.Equal(expectedDamaged, city2.GetDamagedMask(targetBldgId));
                    Assert.Equal(rubbleTerrainY, session2.State.Terrain.SampleHeight(cx, cz), precision: 3);
                    Assert.False(session2.State.IsSolidBuildingAtXz(cx, cz));

                    // Activate tile in Box3D, verify leveled building ray does NOT hit building tile
                    session2.TileSync.EnsureBuildingTileResident(session2.World, city2, tx, tz);
                    float rayTop = city2.Catalog.Buildings[targetBldgId].RoofY + 6f;
                    ulong bldgTileStableId = Box3DPhysicsTileSync.BuildingTileStableIdBase + (ulong)(tz * SionCityCatalog.TileGrid + tx);
                    var hitLeveled = session2.CastWorldRayClosest(new Vector3(cx, rayTop, cz), new Vector3(0f, -80f, 0f));
                    Assert.False(hitLeveled.Hit && hitLeveled.StableId == bldgTileStableId,
                        "Expected leveled building not to hit Box3D building tile");

                    // RepairArenaScars restores intact masks, terrain height, solid state, AND Box3D building collider on tick 0!
                    host2.RepairArenaScars();
                    Assert.Equal(0UL, city2.GetCollapsedMask(targetBldgId));
                    Assert.Equal(0UL, city2.GetDamagedMask(targetBldgId));
                    Assert.Equal(baseTerrainY, session2.State.Terrain.SampleHeight(cx, cz), precision: 3);
                    Assert.True(session2.State.IsSolidBuildingAtXz(cx, cz));

                    var hitRepaired = session2.CastWorldRayClosest(new Vector3(cx, rayTop, cz), new Vector3(0f, -80f, 0f));
                    Assert.True(hitRepaired.Hit && hitRepaired.StableId == bldgTileStableId,
                        $"Expected RepairArenaScars to restore Box3D building tile {bldgTileStableId} on tick 0 (Hit={hitRepaired.Hit}, StableId={hitRepaired.StableId})");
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
        public void CultNet_RemoteClientSyncsBuildingFracturesInPersistentScarsBubbleAndRepair()
        {
            using var host = new ServerMatchHost(
                IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Sion,
                autoRestartSec: 0, persistScars: false);

            var hostCity = host.Session.State.SionCity!;
            // Collapse a far historical building (> 900m from spawn) before client joins
            var histBldg = hostCity.Catalog.Buildings.First(b =>
                b.ZoneCount >= 4 &&
                b.BoundsMin.X < -850f &&
                b.BoundsMin.Z < -850f);
            ulong histAll = histBldg.ZoneCount == 64 ? ulong.MaxValue : ((1UL << histBldg.ZoneCount) - 1UL);
            Assert.True(host.Session.State.ApplyBuildingFracture(histBldg.BuildingId, histAll, histAll, recordInLedger: true));

            using var client = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host.BoundPort), host.LocalPeerId, "CityTester");
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            for (int i = 0; i < 120 && !client.IsJoined; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1f / 60f, 0f);
                System.Threading.Thread.Sleep(5);
            }
            Assert.True(client.IsJoined, "Remote client failed to join Sion ServerMatchHost");
            Assert.Equal(histAll, client.ViewState.SionCity!.GetCollapsedMask(histBldg.BuildingId));

            // Pick a nearby building within 450m of the client's local contender (inside 576m bubble)
            var local = client.LocalContender;
            var nearBldg = hostCity.Catalog.Buildings.First(b =>
            {
                if (b.BuildingId == histBldg.BuildingId || b.ZoneCount < 6) return false;
                float bx = 0.5f * (b.BoundsMin.X + b.BoundsMax.X);
                float bz = 0.5f * (b.BoundsMin.Z + b.BoundsMax.Z);
                float dx = bx - local.X;
                float dz = bz - local.Z;
                return dx * dx + dz * dz <= 420f * 420f;
            });

            var nearZones = hostCity.Catalog.GetZonesForBuilding(nearBldg.BuildingId);
            int wallIdx = -1;
            for (int z = 0; z < nearZones.Length; z++)
            {
                if (nearZones[z].Kind == CgaZoneKind.WallBay)
                {
                    wallIdx = z;
                    break;
                }
            }
            Assert.True(wallIdx >= 0);

            Vector3 impactPt = 0.5f * (nearZones[wallIdx].BoundsMin + nearZones[wallIdx].BoundsMax);
            ulong bldgTileStableId = Box3DPhysicsTileSync.BuildingTileStableIdBase + (ulong)(nearBldg.Tz * SionCityCatalog.TileGrid + nearBldg.Tx);

            for (int hit = 0; hit < 10 && !hostCity.IsZoneCollapsed(nearBldg.BuildingId, wallIdx); hit++)
            {
                ((IOrdnanceTargetSink)host.Session).ApplyBuildingImpact(bldgTileStableId, impactPt, splashRadius: 4.5f, damage: 900f);
            }
            Assert.True(hostCity.IsZoneCollapsed(nearBldg.BuildingId, wallIdx));

            for (int i = 0; i < 60 && !client.ViewState.SionCity!.IsZoneCollapsed(nearBldg.BuildingId, wallIdx); i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1f / 60f, 0f);
                System.Threading.Thread.Sleep(5);
            }
            Assert.True(client.ViewState.SionCity!.IsZoneCollapsed(nearBldg.BuildingId, wallIdx),
                "Expected BuildingFractureEvent to replicate inside 576m bubble to RemoteArenaSession");

            // RepairArenaScars propagates to remote client and clears both buildings
            host.RepairArenaScars();
            for (int i = 0; i < 60 && client.ViewState.SionCity!.GetCollapsedMask(nearBldg.BuildingId) != 0UL; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.BeginRenderFrame(1f / 60f, 0f);
                System.Threading.Thread.Sleep(5);
            }
            Assert.Equal(0UL, client.ViewState.SionCity!.GetCollapsedMask(histBldg.BuildingId));
            Assert.Equal(0UL, client.ViewState.SionCity!.GetCollapsedMask(nearBldg.BuildingId));
        }

        [Fact]
        public void EnsureBuildingTileResident_PreservesLiveColliderWhenFreeBodySlotsIsOne()
        {
            var sion = SionMapLoader.Load();
            var city = new SionCityDestructionState(sion.CityCatalog!);
            var sampleBldg = city.Catalog.Buildings.First(b => b.ZoneCount >= 4);
            int tx = sampleBldg.Tx;
            int tz = sampleBldg.Tz;

            using var world = new Box3DSoaWorld(capacity: 2, gravityX: 0f, gravityY: -20f, gravityZ: 0f);
            var sync = new Box3DPhysicsTileSync();

            Assert.True(sync.EnsureBuildingTileResident(world, city, tx, tz));
            Assert.True(sync.TryGetResidentBuildingHandle(tx, tz, out var handleBefore));
            Assert.Equal(1, sync.ResidentBuildingTileCount);
            Assert.Equal(1, world.FreeBodySlots);

            // Trigger a fracture so the tile becomes dirty and needs a rebuild while FreeBodySlots == 1
            ulong firstBit = 1UL;
            Assert.True(city.ApplyFractureState(sampleBldg.BuildingId, firstBit, firstBit));
            Assert.True(city.HasCollapsedBuildingsInTile(tx, tz));

            // With in-place SwapStaticMesh, dirty rebuild succeeds at FreeBodySlots == 1 without consuming a slot
            // while preserving the live resident collider on the same lane with bumped generation.
            Assert.True(sync.EnsureBuildingTileResident(world, city, tx, tz));
            Assert.True(sync.TryGetResidentBuildingHandle(tx, tz, out var handleAfter));
            Assert.Equal(handleBefore.Lane, handleAfter.Lane);
            Assert.Equal(handleBefore.Generation + 1u, handleAfter.Generation);
            Assert.Equal(1, sync.ResidentBuildingTileCount);
            Assert.Equal(1, world.FreeBodySlots);

            float cx = 0.5f * (sampleBldg.BoundsMin.X + sampleBldg.BoundsMax.X);
            float cz = 0.5f * (sampleBldg.BoundsMin.Z + sampleBldg.BoundsMax.Z);
            var rayHit = world.CastRayClosest((cx, sampleBldg.RoofY + 10f, cz), (0f, -80f, 0f));
            ulong expectedStableId = Box3DPhysicsTileSync.BuildingTileStableIdBase + (ulong)(tz * SionCityCatalog.TileGrid + tx);
            Assert.True(rayHit.Hit && rayHit.StableId == expectedStableId,
                $"Expected live collider to remain active at FreeBodySlots==1 (Hit={rayHit.Hit}, StableId={rayHit.StableId})");
        }

        [Fact]
        public void EnsureTileResident_StarvationWithoutStep_DoesNotCannibalizeAndReclaimsAfterStep()
        {
            var sion = SionMapLoader.Load();
            var meta = sion.Metadata;
            var terrain = TerrainField.LoadSharedHeightmap(
                meta.SizeMeters, meta.GridRes, meta.TileGrid,
                sion.BaseDem, sion.BaseDemMinY, sion.BaseDemScale,
                meta.MinY, meta.MaxY);

            using var world = new Box3DSoaWorld(capacity: 30, gravityX: 0f, gravityY: -20f, gravityZ: 0f);
            var sync = new Box3DPhysicsTileSync();

            for (int i = 0; i < 27; i++)
            {
                Assert.True(sync.EnsureTileResident(world, terrain, i % meta.TileGrid, i / meta.TileGrid));
            }
            Assert.Equal(27, sync.ResidentTileCount);
            Assert.Equal(3, world.FreeBodySlots);

            // Occupy 2 more slots so FreeBodySlots == 1 with 27 live resident tiles and 0 pending tombstones.
            world.AddSphere(990_001, (0f, 100f, 0f), 0.5f, 1.0f);
            world.AddSphere(990_002, (2f, 100f, 0f), 0.5f, 1.0f);
            Assert.Equal(1, world.FreeBodySlots);

            // Repeated calls during the same un-stepped tick must queue at most ONE bounded eviction,
            // never cannibalizing remaining resident tiles on every call.
            Assert.False(sync.EnsureTileResident(world, terrain, 15, 15));
            int afterFirstStarvedCall = sync.ResidentTileCount;
            Assert.InRange(afterFirstStarvedCall, 23, 26);

            for (int k = 0; k < 10; k++)
            {
                Assert.False(sync.EnsureTileResident(world, terrain, 15, 15));
                Assert.Equal(afterFirstStarvedCall, sync.ResidentTileCount);
            }

            // Stepping the world once reclaims the queued tombstones so the next request succeeds.
            world.Step(1f / 60f);
            Assert.True(world.FreeBodySlots >= 2, $"Expected reclaimed slots after Step, got {world.FreeBodySlots}");
            Assert.True(sync.EnsureTileResident(world, terrain, 15, 15));
            Assert.True(sync.TryGetResidentHandle(15, 15, terrain.TileGridCount, out _));
            Assert.Equal(afterFirstStarvedCall + 1, sync.ResidentTileCount);
        }

        [Fact]
        public void HeavyTile_RebuildFilteredRenderArrays_UnderBudgetMs()
        {
            var sion = SionMapLoader.Load();
            var catalog = sion.CityCatalog!;
            var city = new SionCityDestructionState(catalog);

            // Pick the heaviest building tile in Sion (typically tile (1,2) with 43 buildings)
            int heavyTx = 0;
            int heavyTz = 0;
            int maxBldgs = -1;
            for (int tz = 0; tz < SionCityCatalog.TileGrid; tz++)
            {
                for (int tx = 0; tx < SionCityCatalog.TileGrid; tx++)
                {
                    int cnt = catalog.GetBuildingIdsForTile(tx, tz).Count;
                    if (cnt > maxBldgs)
                    {
                        maxBldgs = cnt;
                        heavyTx = tx;
                        heavyTz = tz;
                    }
                }
            }
            Assert.True(maxBldgs >= 20, $"Expected heavy tile with >= 20 buildings, got {maxBldgs}");
            Assert.True(catalog.TryGetTileGeometry(heavyTx, heavyTz, out var tile) && tile is not null);

            // Warm unpacked cache once (initial tile load)
            var unpacked = tile!.GetOrBuildUnpackedRenderTile();
            Assert.True(unpacked.Positions.Length > 0);

            ushort bid = (ushort)catalog.GetBuildingIdsForTile(heavyTx, heavyTz)[0];
            city.ApplyFractureState(bid, 1UL, 1UL);

            // Benchmark warm index-only filtered copy (exact work done on WorldCityRenderer collapse rebuild)
            tile.CountActiveRenderIndices(city.GetCollapsedMask, out int ti, out bool hasCol);
            Assert.True(hasCol);
            var idx = new int[ti];

            // Warmup JIT
            tile.CopyFilteredRenderIndices(city.GetCollapsedMask, idx);

            const int iters = 10;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            for (int i = 0; i < iters; i++)
            {
                tile.CountActiveRenderIndices(city.GetCollapsedMask, out int iCnt, out _);
                tile.CopyFilteredRenderIndices(city.GetCollapsedMask, idx.AsSpan(0, iCnt));
            }
            double avgMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency / iters;
            Assert.True(avgMs < 0.8, $"Expected heavy tile ({heavyTx},{heavyTz}, bldgs={maxBldgs}) filtered rebuild < 0.8ms, got {avgMs:F3}ms");
        }

        [Fact]
        public void OverhangingBuilding_SabotSlugCannon_ImpactsOwnerTileAndBlocksLos()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            var city = session.State.SionCity!;
            var terrain = session.State.Terrain;

            // bldg=13 is owned by tile (8,9) and overhangs west across X=0 into tile (7,9)
            var bldg = city.Catalog.Buildings[13];
            Assert.Equal(8, bldg.Tx);
            Assert.Equal(9, bldg.Tz);
            Assert.True(bldg.BoundsMin.X < -1.5f, $"Expected bldg=13 to overhang into tile (7,9), BoundsMin.X={bldg.BoundsMin.X}");

            // Ensure owner tile (8,9) is NOT already resident before the shot (move contenders well outside
            // the 192m proactive building ring and reset the resident building window to (-600, -600)).
            for (int i = 0; i < session.State.Contenders.Count; i++)
            {
                var c = session.State.Contenders[i];
                if (c.X > -350f && c.X < 450f && c.Z > -64f && c.Z < 650f)
                {
                    session.SetContenderPose(c.Id, -600f - i * 12f, -600f, 0f);
                }
            }
            session.TileSync.SyncBuildingWindow(session.World, city, -600f, -600f, halfTileRadius: 1);
            for (int t = 0; t < 5; t++)
            {
                session.Step();
            }
            Assert.False(session.TileSync.TryGetResidentBuildingHandle(8, 9, out _),
                "Expected owner tile (8,9) to be evicted before firing through its (7,9) overhang.");

            // Find an unobstructed approach inside tile (7,9) into bldg=13's overhanging wing at overX = -1.2
            const float overX = -1.2f;
            Vector3 outside = default;
            Vector3 targetWing = default;
            Vector3 intactAltOutside = default;
            Vector3 intactAltTarget = default;
            bool foundShot = false;
            bool foundAltShot = false;
            float baseRayY = MathF.Max(bldg.GroundY + 2.5f, terrain.SampleHeight(overX, 0.5f * (bldg.BoundsMin.Z + bldg.BoundsMax.Z)) + 2.5f);
            float[] approachX = { bldg.BoundsMin.X - 18f, overX, overX };
            float[] approachZ = { 0f, bldg.BoundsMin.Z - 18f, bldg.BoundsMax.Z + 18f };
            Span<int> hitTiles = stackalloc int[8];
            for (float z = bldg.BoundsMin.Z + 1.0f; z <= bldg.BoundsMax.Z - 1.0f && (!foundShot || !foundAltShot); z += 1.5f)
            {
                float groundZ = terrain.SampleHeight(overX, z);
                float testY = MathF.Max(baseRayY, groundZ + 2.2f);
                if (testY > bldg.RoofY - 1.0f) continue;

                for (int mode = 0; mode < 3; mode++)
                {
                    Vector3 candOut = mode == 0
                        ? new Vector3(approachX[0], testY, z)
                        : new Vector3(overX, testY, approachZ[mode]);
                    if (candOut.X >= 0f || candOut.X < -192f || candOut.Z < 192f || candOut.Z >= 384f) continue;
                    Vector3 candIn = new(overX, testY, z);
                    Vector3 dVec = candIn - candOut;
                    float segDist = dVec.Length();
                    if (segDist < 3f) continue;
                    Vector3 dir = dVec / segDist;

                    if (city.IsSolidBuildingAtXz(candOut.X, candOut.Z, 1.5f)) continue;
                    if (terrain.Raycast(candOut.X, candOut.Y, candOut.Z, dir.X, dir.Y, dir.Z, segDist, out _, out _, out _, out _)) continue;
                    if (!city.IsRayBlockedByBuildings(candOut.X, candOut.Y, candOut.Z, dir.X, dir.Y, dir.Z, segDist)) continue;

                    // Confirm first building along the ray is bldg=13's owner tile (8,9)
                    int hitCount = city.CollectIntersectingBuildingTiles(candOut.X, candOut.Y, candOut.Z, dir.X, dir.Y, dir.Z, segDist, hitTiles);
                    if (hitCount != 1 || hitTiles[0] != 9 * SionCityCatalog.TileGrid + 8) continue;

                    if (!foundShot)
                    {
                        outside = candOut;
                        targetWing = candIn;
                        foundShot = true;
                    }
                    else if (Vector3.DistanceSquared(candIn, targetWing) >= 36f)
                    {
                        intactAltOutside = candOut;
                        intactAltTarget = candIn;
                        foundAltShot = true;
                        break;
                    }
                }
            }
            Assert.True(foundShot, $"Expected unobstructed approach in tile (7,9) into bldg=13 at overX={overX}");

            // Ray stays strictly inside tile (7,9) (X in [-192, 0), never crossing X=0 into (8,9)), yet HasLineOfSight is False
            Assert.False(session.HasLineOfSight(outside.X, outside.Y, outside.Z, targetWing.X, targetWing.Y, targetWing.Z));

            Vector3 shotDir = Vector3.Normalize(targetWing - outside);
            var sabot = ProceduralWeaponGenerator.CreateDreamWeapon(WeaponArchetypeKind.SabotSlugCannon);
            var events = new List<ISimEvent>();
            session.DrainStepEvents(events);
            int hitsBefore = session.State.HitEvents.Count;

            bool firstShotImpactedWing = false;
            bool sawFracture = false;
            for (int shot = 0; shot < 24 && !sawFracture; shot++)
            {
                session.Ordnance.FireWeapon(new OrdnanceFireRequest(
                    Module: new MountedModule(sabot.Module, "hp.weapon.main", sabot.Module.OptimalTemp),
                    ShooterStableId: ArenaSession.ContenderStableIdBase,
                    ShooterContender: session.State.Contenders[0],
                    ShooterLabel: "OverhangProbe",
                    IsSpectatorShooter: false,
                    ShooterEntityId: 0,
                    ShooterPos: outside,
                    MuzzlePos: outside,
                    AimDir: shotDir,
                    AimDist: Vector3.Distance(outside, targetWing) + 4f,
                    SpreadRad: 0f,
                    TargetEntityStableId: 0UL,
                    RootDef: sabot.RootNode,
                    WeaponKey: sabot.Key));

                for (int t = 0; t < 15; t++)
                {
                    session.Step();
                    if (shot == 0 && !firstShotImpactedWing && session.State.HitEvents.Count > hitsBefore)
                    {
                        var lastHit = session.State.HitEvents[^1];
                        if (lastHit.TargetKind == HitTargetKind.StaticCover && lastHit.HitX < 0f)
                        {
                            firstShotImpactedWing = true;
                        }
                    }
                    events.Clear();
                    session.DrainStepEvents(events);
                    foreach (var ev in events)
                    {
                        if (ev is BuildingFractureEvent bfe && bfe.BuildingId == bldg.BuildingId)
                        {
                            sawFracture = true;
                        }
                    }
                    if (sawFracture) break;
                }
            }

            Assert.True(firstShotImpactedWing, "Expected first SabotSlugCannon shot inside (7,9) to impact overhanging wing instead of ghosting");
            Assert.True(city.DamagedBuildings.ContainsKey(bldg.BuildingId), "Expected bldg=13 to receive ZoneHp damage from (7,9) overhang shot");
            Assert.True(sawFracture, "Expected SabotSlugCannon shots in (7,9) to fracture overhanging bldg=13");
            for (int k = 0; k < Box3DPhysicsTileSync.DirtyBuildingSwapLagTicks; k++)
            {
                session.Step();
            }
            ulong expectedOwnerStableId = Box3DPhysicsTileSync.BuildingTileStableIdBase + (ulong)(9 * SionCityCatalog.TileGrid + 8);
            Assert.True(session.TileSync.TryGetResidentBuildingHandle(8, 9, out _),
                "Expected owner tile (8,9) to be faulted in by ray prewarm along overhang in (7,9)");
            var checkHit = session.CastWorldRayClosest(outside, targetWing - outside);
            if (city.HasBuildingDecomposedCells(bldg.BuildingId))
            {
                // Cut 18b-2b: SabotSlugCannon breached the impacted cell on bldg=13's overhanging wing, so
                // Core & Box3D agree at the breach while an adjacent intact overhang ray in (7,9) hits owner tile (8,9).
                if (checkHit.Hit)
                {
                    Assert.Equal(expectedOwnerStableId, checkHit.StableId);
                }
                bool coreBlockedAtImpact = !session.HasLineOfSight(outside.X, outside.Y, outside.Z, targetWing.X, targetWing.Y, targetWing.Z);
                Assert.Equal(coreBlockedAtImpact, checkHit.Hit);
                Assert.True(foundAltShot, "Expected an intact secondary overhang ray in (7,9) into bldg=13 >= 6m from impact.");
                var altHit = session.CastWorldRayClosest(intactAltOutside, intactAltTarget - intactAltOutside);
                Assert.True(altHit.Hit && altHit.StableId == expectedOwnerStableId,
                    $"Expected intact Box3D ray in (7,9) to hit owner tile (8,9) StableId={expectedOwnerStableId}, got Hit={altHit.Hit} StableId={altHit.StableId}");
            }
            else
            {
                Assert.True(checkHit.Hit && checkHit.StableId == expectedOwnerStableId,
                    $"Expected Box3D ray in (7,9) to hit owner tile (8,9) StableId={expectedOwnerStableId}, got Hit={checkHit.Hit} StableId={checkHit.StableId}");
            }
        }

        [Fact]
        public void Sion_NeutralWalkerSpectators_600Ticks_NeverSinkOrClipBuildings()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: false, skipInitialDrop: true);
            var city = session.State.SionCity!;
            var terrain = session.State.Terrain;

            for (int tick = 0; tick < 600; tick++)
            {
                session.Step();
                foreach (var s in session.State.Spectators.Spectators)
                {
                    if (!s.Alive || s.Stance != SpectatorStance.Neutral || !s.Grid.Spec.IsWalker)
                    {
                        continue;
                    }
                    float rideH = MatchRules.GetRideHeight(s.Grid.Spec);
                    float terrY = terrain.SampleHeight(s.X, s.Z);
                    Assert.True(s.Y - rideH >= terrY - 0.5f,
                        $"Tick {tick}: Neutral walker spectator #{s.Id} sank underground (s.Y={s.Y:F2}, rideH={rideH:F2}, terrY={terrY:F2}) at ({s.X:F2}, {s.Z:F2})");
                    Assert.False(city.IsSolidBuildingAtXz(s.X, s.Z, 0f),
                        $"Tick {tick}: Neutral walker spectator #{s.Id} clipped inside solid building at ({s.X:F2}, {s.Z:F2})");
                }
            }
        }

        [Fact]
        public void Sion_ContinuousZoneDamageByte_TracksPartialWearBeforeHalfHp()
        {
            var catalog = SionMapLoader.Load().CityCatalog!;
            var city = new SionCityDestructionState(catalog);

            CgaBuildingMeta target = default;
            int wallIdx = -1;
            foreach (var b in catalog.Buildings)
            {
                if (b.MicroZone != CgaMicroZone.OldTown || b.ZoneCount < 4)
                {
                    continue;
                }
                var bZones = catalog.GetZonesForBuilding(b.BuildingId);
                for (int zi = 0; zi < bZones.Length; zi++)
                {
                    if (bZones[zi].Kind == CgaZoneKind.WallBay && bZones[zi].MaxHp > 120f)
                    {
                        target = b;
                        wallIdx = zi;
                        break;
                    }
                }
                if (wallIdx >= 0) break;
            }
            Assert.True(wallIdx >= 0, "Expected an OldTown WallBay with MaxHp > 120");
            var zones = catalog.GetZonesForBuilding(target.BuildingId);
            ref readonly var wall = ref zones[wallIdx];

            int tileIdx = target.Tz * SionCityCatalog.TileGrid + target.Tx;
            int ver0 = city.TileDamageVersions[tileIdx];
            Assert.False(city.HasAnyZoneDamage(target.BuildingId));
            Assert.Equal((byte)0, city.GetZoneDamageByte(target.BuildingId, wallIdx));

            // Apply moderate splash (~20-35% HP loss, well above 50% HP so DamagedMask bit stays 0)
            float desiredRaw = (wall.MaxHp * 0.25f) / (SionCityDestructionState.StructuralBlastDamageScale * SionCityDestructionState.GetMaterialDamageMultiplier(wall.MaterialClass));
            float rawDmg = MathF.Max(SionCityDestructionState.SmallArmsMinDamage, desiredRaw);
            var hitPt = new Vector3(
                0.5f * (wall.BoundsMin.X + wall.BoundsMax.X),
                0.5f * (wall.BoundsMin.Y + wall.BoundsMax.Y),
                0.5f * (wall.BoundsMin.Z + wall.BoundsMax.Z));
            city.ApplyBlastDamage(hitPt, 1.5f, rawDmg);

            byte partialByte = city.GetZoneDamageByte(target.BuildingId, wallIdx);
            Assert.True(partialByte > 0 && partialByte < 200,
                $"Expected partial zone damage byte in (0, 200), got {partialByte}");
            Assert.True(city.HasAnyZoneDamage(target.BuildingId));
            Assert.True(city.TileDamageVersions[tileIdx] > ver0,
                "Expected TileDamageVersions to increment on partial zone HP wear");

            // Collapse completely and verify byte reaches 255
            for (int k = 0; k < 6; k++)
            {
                city.ApplyBlastDamage(hitPt, 2.5f, 900f);
            }
            Assert.Equal((byte)255, city.GetZoneDamageByte(target.BuildingId, wallIdx));
        }

        [Fact]
        public void Sion_RepairAll_ResetsPartialZoneDamageBelowHalfHpAndBumpsTileVersion()
        {
            var catalog = SionMapLoader.Load().CityCatalog!;
            var city = new SionCityDestructionState(catalog);

            CgaBuildingMeta target = default;
            int wallIdx = -1;
            foreach (var b in catalog.Buildings)
            {
                if (b.MicroZone != CgaMicroZone.OldTown || b.ZoneCount < 4)
                {
                    continue;
                }
                var bZones = catalog.GetZonesForBuilding(b.BuildingId);
                for (int zi = 0; zi < bZones.Length; zi++)
                {
                    if (bZones[zi].Kind == CgaZoneKind.WallBay && bZones[zi].MaxHp > 120f)
                    {
                        target = b;
                        wallIdx = zi;
                        break;
                    }
                }
                if (wallIdx >= 0) break;
            }
            Assert.True(wallIdx >= 0, "Expected an OldTown WallBay with MaxHp > 120");
            var zones = catalog.GetZonesForBuilding(target.BuildingId);
            ref readonly var wall = ref zones[wallIdx];

            float desiredRaw = (wall.MaxHp * 0.25f) / (SionCityDestructionState.StructuralBlastDamageScale * SionCityDestructionState.GetMaterialDamageMultiplier(wall.MaterialClass));
            float rawDmg = MathF.Max(SionCityDestructionState.SmallArmsMinDamage, desiredRaw);
            var hitPt = new Vector3(
                0.5f * (wall.BoundsMin.X + wall.BoundsMax.X),
                0.5f * (wall.BoundsMin.Y + wall.BoundsMax.Y),
                0.5f * (wall.BoundsMin.Z + wall.BoundsMax.Z));
            city.ApplyBlastDamage(hitPt, 1.5f, rawDmg);

            int tileIdx = target.Tz * SionCityCatalog.TileGrid + target.Tx;
            int verDamaged = city.TileDamageVersions[tileIdx];
            byte dmgByte = city.GetZoneDamageByte(target.BuildingId, wallIdx);
            Assert.True(dmgByte > 0 && dmgByte < 128, $"Expected partial wear (<50% HP), got {dmgByte}");
            Assert.Equal(0UL, city.GetDamagedMask(target.BuildingId));

            city.RepairAll();

            Assert.True(city.TileDamageVersions[tileIdx] > verDamaged,
                "Expected RepairAll to increment TileDamageVersions even for <50% partial wear");
            Assert.False(city.HasAnyZoneDamage(target.BuildingId));
            Assert.Equal((byte)0, city.GetZoneDamageByte(target.BuildingId, wallIdx));
        }

        [Fact]
        public void BuildingCollapse_WallBayLossCascadesInteriorCoreAndRoof()
        {
            var sion = SionMapLoader.Load();
            var catalog = sion.CityCatalog!;
            var city = new SionCityDestructionState(catalog);

            // 1. Find an even, single-tier Sion building (>= 4 WallBays, no WallBay supported by another WallBay)
            //    so collapsing exact wallTotal/2 WallBays tests the exact 50% boundary (supportedWallBays * 2 == wallTotal)
            //    and pins <= vs < in ComputeUnsupportedCollapsedMask.
            CgaBuildingMeta target = default;
            var wallIndices = new List<int>();
            ulong coreMask = 0UL;
            ulong roofMask = 0UL;
            bool found = false;

            foreach (var b in catalog.Buildings)
            {
                if (b.ZoneCount < 6) continue;
                var zones = catalog.GetZonesForBuilding(b.BuildingId);
                wallIndices.Clear();
                ulong wm = 0UL;
                ulong cm = 0UL;
                ulong rm = 0UL;
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    if (zones[zi].Kind == CgaZoneKind.WallBay)
                    {
                        wallIndices.Add(zi);
                        wm |= 1UL << zi;
                    }
                    else if (zones[zi].Kind == CgaZoneKind.InteriorCore) cm |= 1UL << zi;
                    else if (zones[zi].Kind == CgaZoneKind.RoofSegment) rm |= 1UL << zi;
                }
                if (wallIndices.Count < 4 || (wallIndices.Count & 1) != 0 || cm == 0UL || rm == 0UL) continue;

                // Ensure single-tier WallBays (none supported by another WallBay) so collapsing exactly half
                // cannot cascade an extra WallBay and drop supportedWallBays strictly below wallTotal / 2.
                bool singleTierWalls = true;
                foreach (int wi in wallIndices)
                {
                    if ((zones[wi].SupportMask & wm) != 0UL)
                    {
                        singleTierWalls = false;
                        break;
                    }
                }
                if (!singleTierWalls) continue;

                target = b;
                coreMask = cm;
                roofMask = rm;
                found = true;
                break;
            }

            Assert.True(found, "Expected an even, single-tier Sion building with >=4 WallBays, InteriorCore, and RoofSegment");
            Assert.True(catalog.ValidateSupportDag(target.BuildingId, out bool hasCycle, out bool allReachGround));
            Assert.False(hasCycle);
            Assert.True(allReachGround);

            // Losing (wallTotal/2 - 1) WallBays (strictly < 50% lost, supportedWallBays * 2 > wallTotal) keeps InteriorCore intact
            int halfCount = wallIndices.Count / 2;
            ulong belowHalfMask = 0UL;
            for (int i = 0; i < halfCount - 1; i++)
            {
                belowHalfMask |= 1UL << wallIndices[i];
            }
            ulong afterBelowHalf = catalog.ComputeUnsupportedCollapsedMask(target.BuildingId, belowHalfMask);
            Assert.Equal(0UL, afterBelowHalf & coreMask);

            // Losing exact 50% of WallBays (supportedWallBays * 2 == wallTotal) strips InteriorCore AND all RoofSegments
            ulong exactHalfMask = belowHalfMask | (1UL << wallIndices[halfCount - 1]);
            ulong afterExactHalf = catalog.ComputeUnsupportedCollapsedMask(target.BuildingId, exactHalfMask);
            // Confirm no extra WallBays cascaded (strictly exact 50% surviving WallBays)
            ulong wallMask = 0UL;
            foreach (int wi in wallIndices) wallMask |= 1UL << wi;
            int survivingWalls = System.Numerics.BitOperations.PopCount(wallMask & ~afterExactHalf);
            Assert.Equal(halfCount, survivingWalls);
            Assert.Equal(coreMask, afterExactHalf & coreMask);
            Assert.Equal(roofMask, afterExactHalf & roofMask);

            // 2. Exhaustive regression check across all Sion buildings with WallBays + InteriorCore + RoofSegments:
            //    losing >= 50% of WallBays must collapse BOTH InteriorCore AND all RoofSegments (0 roofs left floating).
            int checkedBuildings = 0;
            int floatingRoofs = 0;
            int survivingCores = 0;
            var tmpWalls = new List<int>(16);
            foreach (var b in catalog.Buildings)
            {
                var zones = catalog.GetZonesForBuilding(b.BuildingId);
                tmpWalls.Clear();
                ulong cm = 0UL;
                ulong rm = 0UL;
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    if (zones[zi].Kind == CgaZoneKind.WallBay) tmpWalls.Add(zi);
                    else if (zones[zi].Kind == CgaZoneKind.InteriorCore) cm |= 1UL << zi;
                    else if (zones[zi].Kind == CgaZoneKind.RoofSegment) rm |= 1UL << zi;
                }
                if (tmpWalls.Count == 0 || cm == 0UL || rm == 0UL) continue;
                checkedBuildings++;

                int need = (tmpWalls.Count + 1) / 2;
                ulong m = 0UL;
                for (int i = 0; i < need; i++) m |= 1UL << tmpWalls[i];
                ulong collapsed = catalog.ComputeUnsupportedCollapsedMask(b.BuildingId, m);
                if ((collapsed & cm) != cm) survivingCores++;
                floatingRoofs += System.Numerics.BitOperations.PopCount(rm & ~collapsed);
            }
            Assert.True(checkedBuildings > 1000, $"Expected >1000 walled Sion buildings with InteriorCore+Roof, checked {checkedBuildings}");
            Assert.Equal(0, survivingCores);
            Assert.Equal(0, floatingRoofs);

            // 3. Verify live SionCityDestructionState.ApplyBlastDamage zeroes InteriorCore & RoofSegment ZoneHp
            var targetZones = catalog.GetZonesForBuilding(target.BuildingId);
            for (int i = 0; i < halfCount; i++)
            {
                var wz = targetZones[wallIndices[i]];
                Vector3 pt = 0.5f * (wz.BoundsMin + wz.BoundsMax);
                for (int hit = 0; hit < 10 && !city.IsZoneCollapsed(target.BuildingId, wallIndices[i]); hit++)
                {
                    city.ApplyBlastDamage(pt, 3.5f, 600f);
                }
            }
            ulong liveCollapsed = city.GetCollapsedMask(target.BuildingId);
            Assert.Equal(coreMask, liveCollapsed & coreMask);
            Assert.Equal(roofMask, liveCollapsed & roofMask);
        }

        [Fact]
        public void ProjectileDetonation_RecoillessAndRocket_BreachMasonryAndCollapseBuilding()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            var city = session.State.SionCity!;
            var sion = session.State.SionMap!;

            // 1. Find an isolated Masonry WallBay and verify Tier-1 DumbRocketPod (Direct < 48, Direct+Splash >= 48) breaches it
            var rocket = ProceduralWeaponGenerator.CreateDreamWeapon(WeaponArchetypeKind.DumbRocketPod, seed: 0x5511UL, tier: 1);
            Assert.True(rocket.RootNode.DirectDamage < 48f,
                $"Expected Tier-1 DumbRocketPod DirectDamage < 48 Masonry threshold, got {rocket.RootNode.DirectDamage}");
            Assert.True(rocket.RootNode.DirectDamage + rocket.RootNode.SplashDamage >= 48f,
                $"Expected Tier-1 DumbRocketPod Direct+Splash >= 48 Masonry threshold");

            CgaBuildingMeta masonryBldg = default;
            CgaZoneMeta masonryWall = default;
            Vector3 rocketFrom = default;
            Vector3 rocketTo = default;
            bool foundMasonry = false;

            foreach (var b in city.Catalog.Buildings)
            {
                if (b.MicroZone != CgaMicroZone.Suburban || b.ZoneCount < 6 ||
                    MathF.Abs(b.BoundsMin.X) > 650f || MathF.Abs(b.BoundsMin.Z) > 650f)
                {
                    continue;
                }
                var zones = city.Catalog.GetZonesForBuilding(b.BuildingId);
                int wallTotal = 0;
                ulong cm = 0UL;
                ulong rm = 0UL;
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    if (zones[zi].Kind == CgaZoneKind.WallBay) wallTotal++;
                    else if (zones[zi].Kind == CgaZoneKind.InteriorCore) cm |= 1UL << zi;
                    else if (zones[zi].Kind == CgaZoneKind.RoofSegment) rm |= 1UL << zi;
                }
                if (wallTotal is < 4 or > 6 || cm == 0UL || rm == 0UL) continue;

                float bCx = 0.5f * (b.BoundsMin.X + b.BoundsMax.X);
                float bCz = 0.5f * (b.BoundsMin.Z + b.BoundsMax.Z);
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    var z = zones[zi];
                    if (z.Kind != CgaZoneKind.WallBay || z.MaterialClass != CgaMaterialClass.Masonry ||
                        z.BoundsMin.Y > b.GroundY + 7.5f || z.MaxHp > 1800f)
                    {
                        continue;
                    }
                    float wCx = 0.5f * (z.BoundsMin.X + z.BoundsMax.X);
                    float wCz = 0.5f * (z.BoundsMin.Z + z.BoundsMax.Z);
                    float dx = bCx - wCx;
                    float dz = bCz - wCz;
                    float len = MathF.Sqrt(dx * dx + dz * dz);
                    if (len < 1.5f) continue;
                    float nx = dx / len;
                    float nz = dz / len;
                    float rayY = 0.5f * (z.BoundsMin.Y + z.BoundsMax.Y);
                    Vector3 outsideA = new(wCx - nx * 10.0f, rayY, wCz - nz * 10.0f);
                    Vector3 insideB = new(wCx + nx * 2.0f, rayY, wCz + nz * 2.0f);
                    if (sion.IsInsideAnyBuildingXz(outsideA.X, outsideA.Z, 1.5f)) continue;
                    if (session.State.Terrain.Raycast(outsideA.X, outsideA.Y, outsideA.Z, nx, 0f, nz, 14f, out _, out _, out _, out _)) continue;
                    var preHit = session.CastWorldRayClosest(outsideA, insideB - outsideA);
                    if (preHit.Hit && Box3DPhysicsTileSync.IsBuildingTileStableId(preHit.StableId))
                    {
                        masonryBldg = b;
                        masonryWall = z;
                        rocketFrom = outsideA;
                        rocketTo = insideB;
                        foundMasonry = true;
                        break;
                    }
                }
                if (foundMasonry) break;
            }
            Assert.True(foundMasonry, "Expected an isolated Suburban Masonry building with 4..6 WallBays, InteriorCore, and RoofSegment");

            var events = new List<ISimEvent>();
            session.DrainStepEvents(events);
            Vector3 rocketDir = Vector3.Normalize(rocketTo - rocketFrom);
            bool sawRocketBreach = false;
            for (int volley = 0; volley < 6 && !sawRocketBreach; volley++)
            {
                session.Ordnance.FireWeapon(new OrdnanceFireRequest(
                    Module: new MountedModule(rocket.Module, "hp.weapon.main", rocket.Module.OptimalTemp),
                    ShooterStableId: ArenaSession.ContenderStableIdBase,
                    ShooterContender: session.State.Contenders[0],
                    ShooterLabel: "RktBreacher",
                    IsSpectatorShooter: false,
                    ShooterEntityId: 0,
                    ShooterPos: rocketFrom,
                    MuzzlePos: rocketFrom,
                    AimDir: rocketDir,
                    AimDist: 16f,
                    SpreadRad: 0f,
                    TargetEntityStableId: 0UL,
                    RootDef: rocket.RootNode,
                    WeaponKey: rocket.Key));

                for (int t = 0; t < 30; t++)
                {
                    session.Step();
                    events.Clear();
                    session.DrainStepEvents(events);
                    foreach (var ev in events)
                    {
                        if (ev is WallBreachEvent wce && wce.BuildingId == masonryBldg.BuildingId)
                        {
                            sawRocketBreach = true;
                        }
                    }
                    if (sawRocketBreach) break;
                }
            }
            Assert.True(sawRocketBreach, "Expected DumbRocketPod projectile detonation (Direct+Splash) to breach Masonry wall cells");

            // 2. Finish collapsing >= 50% of WallBays on that real Sion building with 105mm Recoilless -> InteriorCore + RoofSegments collapse
            var recoillessRoot = OrdnanceCatalogMapper.ResolveRoot(Catalog.Recoilless);
            var bZones = city.Catalog.GetZonesForBuilding(masonryBldg.BuildingId);
            ulong bCoreMask = 0UL;
            ulong bRoofMask = 0UL;
            var bWalls = new List<int>();
            for (int zi = 0; zi < bZones.Length; zi++)
            {
                if (bZones[zi].Kind == CgaZoneKind.WallBay) bWalls.Add(zi);
                else if (bZones[zi].Kind == CgaZoneKind.InteriorCore) bCoreMask |= 1UL << zi;
                else if (bZones[zi].Kind == CgaZoneKind.RoofSegment) bRoofMask |= 1UL << zi;
            }

            float mCx = 0.5f * (masonryBldg.BoundsMin.X + masonryBldg.BoundsMax.X);
            float mCz = 0.5f * (masonryBldg.BoundsMin.Z + masonryBldg.BoundsMax.Z);
            int targetCollapseWalls = (bWalls.Count + 1) / 2;
            int collapsedWalls = 0;

            foreach (int wi in bWalls)
            {
                if (city.IsZoneCollapsed(masonryBldg.BuildingId, wi))
                {
                    collapsedWalls++;
                    continue;
                }
                if (collapsedWalls >= targetCollapseWalls) break;

                var wz = bZones[wi];
                float wCx = 0.5f * (wz.BoundsMin.X + wz.BoundsMax.X);
                float wCz = 0.5f * (wz.BoundsMin.Z + wz.BoundsMax.Z);
                float dx = mCx - wCx;
                float dz = mCz - wCz;
                float len = MathF.Sqrt(dx * dx + dz * dz);
                if (len < 0.5f) continue;
                float nx = dx / len;
                float nz = dz / len;
                float hitY = 0.5f * (wz.BoundsMin.Y + wz.BoundsMax.Y);
                Vector3 muzzle = new(wCx - nx * 6.0f, hitY, wCz - nz * 6.0f);
                Vector3 dir = new(nx, 0f, nz);

                for (int shot = 0; shot < 12 && !city.IsZoneCollapsed(masonryBldg.BuildingId, wi); shot++)
                {
                    session.Ordnance.FireWeapon(new OrdnanceFireRequest(
                        Module: new MountedModule(Catalog.Recoilless, "hp.weapon.main", Catalog.Recoilless.OptimalTemp),
                        ShooterStableId: ArenaSession.ContenderStableIdBase,
                        ShooterContender: session.State.Contenders[0],
                        ShooterLabel: "RecBreacher",
                        IsSpectatorShooter: false,
                        ShooterEntityId: 0,
                        ShooterPos: muzzle,
                        MuzzlePos: muzzle,
                        AimDir: dir,
                        AimDist: 10f,
                        SpreadRad: 0f,
                        TargetEntityStableId: 0UL,
                        RootDef: recoillessRoot,
                        WeaponKey: default));
                    session.Step();
                    events.Clear();
                    session.DrainStepEvents(events);
                }

                if (city.IsZoneCollapsed(masonryBldg.BuildingId, wi))
                {
                    collapsedWalls++;
                }
            }

            Assert.True(collapsedWalls >= targetCollapseWalls,
                $"Expected 105mm Recoilless to collapse >= {targetCollapseWalls} WallBays, collapsed {collapsedWalls}/{bWalls.Count}");
            ulong finalCollapsed = city.GetCollapsedMask(masonryBldg.BuildingId);
            Assert.Equal(bCoreMask, finalCollapsed & bCoreMask);
            Assert.Equal(bRoofMask, finalCollapsed & bRoofMask);
        }

        [Fact]
        public void ProjectileDetonation_RocketBuildingImpact_AppliesSplashOnceNotTwice()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            var city = session.State.SionCity!;
            var sion = session.State.SionMap!;

            // Single Tier-1 DumbRocketPod projectile (Direct < 48 Masonry threshold, Direct+Splash >= 48)
            var rocket = ProceduralWeaponGenerator.CreateDreamWeapon(WeaponArchetypeKind.DumbRocketPod, seed: 0x5511UL, tier: 1);
            var singleRocketRoot = rocket.RootNode;
            Assert.True(singleRocketRoot.DirectDamage > 0f && singleRocketRoot.SplashDamage > 0f && singleRocketRoot.SplashRadius > 0.1f);

            // Find an uncollapsed Masonry WallBay with enough HP to survive both 1x and 2x splash so damage bytes distinguish them cleanly
            ushort bldgId = 0;
            int wallIdx = -1;
            Vector3 from = default;
            Vector3 to = default;
            bool found = false;

            foreach (var b in city.Catalog.Buildings)
            {
                if (b.MicroZone != CgaMicroZone.Suburban || b.ZoneCount < 6 ||
                    MathF.Abs(b.BoundsMin.X) > 650f || MathF.Abs(b.BoundsMin.Z) > 650f)
                {
                    continue;
                }
                var zones = city.Catalog.GetZonesForBuilding(b.BuildingId);
                float bCx = 0.5f * (b.BoundsMin.X + b.BoundsMax.X);
                float bCz = 0.5f * (b.BoundsMin.Z + b.BoundsMax.Z);
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    var z = zones[zi];
                    if (z.Kind != CgaZoneKind.WallBay || z.MaterialClass != CgaMaterialClass.Masonry ||
                        z.MaxHp < 500f || z.MaxHp > 1200f || z.BoundsMin.Y > b.GroundY + 7.5f)
                    {
                        continue;
                    }
                    float wCx = 0.5f * (z.BoundsMin.X + z.BoundsMax.X);
                    float wCz = 0.5f * (z.BoundsMin.Z + z.BoundsMax.Z);
                    float dx = bCx - wCx;
                    float dz = bCz - wCz;
                    float len = MathF.Sqrt(dx * dx + dz * dz);
                    if (len < 1.5f) continue;
                    float nx = dx / len;
                    float nz = dz / len;
                    float rayY = 0.5f * (z.BoundsMin.Y + z.BoundsMax.Y);
                    Vector3 outsideA = new(wCx - nx * 10.0f, rayY, wCz - nz * 10.0f);
                    Vector3 insideB = new(wCx + nx * 2.0f, rayY, wCz + nz * 2.0f);
                    if (sion.IsInsideAnyBuildingXz(outsideA.X, outsideA.Z, 1.5f)) continue;
                    if (session.State.Terrain.Raycast(outsideA.X, outsideA.Y, outsideA.Z, nx, 0f, nz, 14f, out _, out _, out _, out _)) continue;
                    var preHit = session.CastWorldRayClosest(outsideA, insideB - outsideA);
                    if (preHit.Hit && Box3DPhysicsTileSync.IsBuildingTileStableId(preHit.StableId))
                    {
                        bldgId = b.BuildingId;
                        wallIdx = zi;
                        from = outsideA;
                        to = insideB;
                        found = true;
                        break;
                    }
                }
                if (found) break;
            }
            Assert.True(found, "Expected an isolated Sion Masonry WallBay with 500..1200 MaxHp");

            var events = new List<ISimEvent>();
            session.DrainStepEvents(events);
            Vector3 dir = Vector3.Normalize(to - from);
            session.Ordnance.FireWeapon(new OrdnanceFireRequest(
                Module: new MountedModule(rocket.Module with { BurstCount = 1 }, "hp.weapon.main", rocket.Module.OptimalTemp),
                ShooterStableId: ArenaSession.ContenderStableIdBase,
                ShooterContender: session.State.Contenders[0],
                ShooterLabel: "SingleRocketTester",
                IsSpectatorShooter: false,
                ShooterEntityId: 0,
                ShooterPos: from,
                MuzzlePos: from,
                AimDir: dir,
                AimDist: 16f,
                SpreadRad: 0f,
                TargetEntityStableId: 0UL,
                RootDef: singleRocketRoot,
                WeaponKey: rocket.Key));

            Vector3? impactPt = null;
            int impactCount = 0;
            bool sawBreach = false;
            for (int t = 0; t < 40 && impactPt is null; t++)
            {
                session.Step();
                events.Clear();
                session.DrainStepEvents(events);
                foreach (var ev in events)
                {
                    if (ev is HitImpactEvent hit && hit.TargetKind == (byte)HitTargetKind.StaticCover)
                    {
                        impactPt = new Vector3(hit.HitX, hit.HitY, hit.HitZ);
                        impactCount++;
                    }
                    else if (ev is WallBreachEvent wbe && wbe.BuildingId == bldgId)
                    {
                        sawBreach = true;
                    }
                }
            }

            Assert.True(impactPt.HasValue, "Expected single DumbRocketPod projectile to impact StaticCover building wall");
            Assert.Equal(1, impactCount);
            Assert.True(sawBreach, "Expected single DumbRocketPod impact (Direct+Splash) to breach Masonry wall cells");

            // Compare actual zone damage byte against exact single-application (Direct + Splash) vs double-application (Direct + 2*Splash)
            byte actualDmgByte = city.GetZoneDamageByte(bldgId, wallIdx);

            var singleRef = new SionCityDestructionState(city.Catalog);
            singleRef.ApplyBlastDamage(
                impactPt.Value,
                MathF.Max(1.8f, singleRocketRoot.SplashRadius),
                singleRocketRoot.DirectDamage + singleRocketRoot.SplashDamage);
            byte expectedSingleByte = singleRef.GetZoneDamageByte(bldgId, wallIdx);

            var doubleRef = new SionCityDestructionState(city.Catalog);
            doubleRef.ApplyBlastDamage(
                impactPt.Value,
                MathF.Max(1.8f, singleRocketRoot.SplashRadius),
                singleRocketRoot.DirectDamage + singleRocketRoot.SplashDamage);
            doubleRef.ApplyBlastDamage(
                impactPt.Value,
                singleRocketRoot.SplashRadius,
                singleRocketRoot.SplashDamage);
            byte expectedDoubleByte = doubleRef.GetZoneDamageByte(bldgId, wallIdx);

            Assert.True(expectedSingleByte > 0, "Expected non-zero damage on struck WallBay");
            Assert.True(expectedDoubleByte > expectedSingleByte + 10,
                $"Expected double-application ({expectedDoubleByte}) to be clearly separated from single-application ({expectedSingleByte})");
            Assert.Equal(expectedSingleByte, actualDmgByte);
        }

        [Fact]
        public void ProjectileDetonation_RocketBurst2_DoesNotRebuildActiveBuildingTileMidStep()
        {
            using var session = new ArenaSession(
                seed: 1337,
                mapKind: ArenaMapKind.Sion,
                slot0Human: true,
                skipInitialDrop: true,
                enableBackgroundCollisionWarm: false);
            var city = session.State.SionCity!;
            var sion = session.State.SionMap!;

            var rocket = ProceduralWeaponGenerator.CreateDreamWeapon(WeaponArchetypeKind.DumbRocketPod, seed: 0x5511UL, tier: 1);
            Assert.True(rocket.Module.BurstCount >= 2, "Expected DumbRocketPod Tier 1 to have BurstCount >= 2");

            int tileTx = -1, tileTz = -1;
            Vector3 from = default, to = default;
            bool found = false;
            foreach (var b in city.Catalog.Buildings)
            {
                if (b.MicroZone != CgaMicroZone.Suburban || b.ZoneCount < 6 ||
                    MathF.Abs(b.BoundsMin.X) > 650f || MathF.Abs(b.BoundsMin.Z) > 650f)
                {
                    continue;
                }
                var zones = city.Catalog.GetZonesForBuilding(b.BuildingId);
                float bCx = 0.5f * (b.BoundsMin.X + b.BoundsMax.X);
                float bCz = 0.5f * (b.BoundsMin.Z + b.BoundsMax.Z);
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    var z = zones[zi];
                    if (z.Kind != CgaZoneKind.WallBay || z.MaterialClass != CgaMaterialClass.Masonry ||
                        z.MaxHp < 500f || z.MaxHp > 1200f || z.BoundsMin.Y > b.GroundY + 7.5f)
                    {
                        continue;
                    }
                    float wCx = 0.5f * (z.BoundsMin.X + z.BoundsMax.X);
                    float wCz = 0.5f * (z.BoundsMin.Z + z.BoundsMax.Z);
                    float dx = bCx - wCx;
                    float dz = bCz - wCz;
                    float len = MathF.Sqrt(dx * dx + dz * dz);
                    if (len < 1.5f) continue;
                    float nx = dx / len;
                    float nz = dz / len;
                    float rayY = 0.5f * (z.BoundsMin.Y + z.BoundsMax.Y);
                    Vector3 outsideA = new(wCx - nx * 10.0f, rayY, wCz - nz * 10.0f);
                    Vector3 insideB = new(wCx + nx * 2.0f, rayY, wCz + nz * 2.0f);
                    if (sion.IsInsideAnyBuildingXz(outsideA.X, outsideA.Z, 1.5f)) continue;
                    if (session.State.Terrain.Raycast(outsideA.X, outsideA.Y, outsideA.Z, nx, 0f, nz, 14f, out _, out _, out _, out _)) continue;
                    var preHit = session.CastWorldRayClosest(outsideA, insideB - outsideA);
                    if (preHit.Hit && Box3DPhysicsTileSync.IsBuildingTileStableId(preHit.StableId))
                    {
                        const float half = SionCityCatalog.TileGrid * SionCityCatalog.TileSizeMeters * 0.5f;
                        tileTx = Math.Clamp((int)MathF.Floor((wCx + half) / SionCityCatalog.TileSizeMeters), 0, SionCityCatalog.TileGrid - 1);
                        tileTz = Math.Clamp((int)MathF.Floor((wCz + half) / SionCityCatalog.TileSizeMeters), 0, SionCityCatalog.TileGrid - 1);
                        from = outsideA;
                        to = insideB;
                        found = true;
                        break;
                    }
                }
                if (found) break;
            }
            Assert.True(found, "Expected an isolated Sion Masonry WallBay");

            Assert.True(session.TileSync.TryGetResidentBuildingHandle(tileTx, tileTz, out var handleBefore));
            int tileIdx = tileTz * SionCityCatalog.TileGrid + tileTx;
            int verBefore = city.TileColVersions[tileIdx];

            // Dirtify the already-activated building tile, then invoke EnsureBuildingTilesAlongRay:
            // it must NOT rebuild or swap the resident handle mid-step.
            city.ApplyBlastDamage(to, 4.0f, 900f);
            Assert.True(city.TileColVersions[tileIdx] > verBefore, "Expected blast damage to dirty the building tile");

            Vector3 dir = Vector3.Normalize(to - from);
            session.TileSync.EnsureBuildingTilesAlongRay(
                session.World, city, from.X, from.Y, from.Z, dir.X, dir.Y, dir.Z, 16f);

            Assert.True(session.TileSync.TryGetResidentBuildingHandle(tileTx, tileTz, out var handleAfterRay));
            Assert.Equal(handleBefore, handleAfterRay);

            // Now flush dirty tiles (post-step authority) and verify in-place SwapStaticMesh bumped generation on the same lane.
            int flushed = session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 4);
            Assert.True(flushed >= 1, "Expected FlushDirtyBuildingTiles to process the dirty building tile");
            if (session.TileSync.TryGetResidentBuildingHandle(tileTx, tileTz, out var handleAfterFlush))
            {
                Assert.Equal(handleBefore.Lane, handleAfterFlush.Lane);
                Assert.Equal(handleBefore.Generation + 1u, handleAfterFlush.Generation);
            }
        }

        [Fact]
        public void CopseVariant2_EmitsPerStemCollidersMatchingVisualOffsetsAndTrample()
        {
            // 1. Verify GetTreeStems exact count, scaleXZ clamp (>= 0.72f), and Godot Y-up Yaw rotation for all 4 copse species
            var specs = new (SionTreeSpecies Species, float CanonH, int ExpectedStems, (float Lx, float Lz, float Sc)[] Offsets)[]
            {
                (SionTreeSpecies.PinusSylvestris, 14.23f, 4, new[] { (0.0f, 0.0f, 1.02f), (1.85f, 1.05f, 0.94f), (-1.75f, 1.15f, 0.90f), (0.10f, -1.95f, 0.96f) }),
                (SionTreeSpecies.QuercusPubescens, 13.86f, 4, new[] { (0.0f, 0.0f, 1.02f), (1.70f, 0.95f, 0.92f), (-1.60f, 0.95f, 0.90f), (-0.10f, -1.75f, 0.95f) }),
                (SionTreeSpecies.PopulusNigra, 14.71f, 3, new[] { (0.0f, 0.0f, 1.04f), (2.55f, 1.45f, 0.95f), (-2.45f, -1.55f, 0.91f) }),
                (SionTreeSpecies.PiceaAbies, 13.79f, 4, new[] { (0.0f, 0.0f, 1.02f), (1.80f, 1.00f, 0.92f), (-1.70f, 1.05f, 0.88f), (0.08f, -1.85f, 0.95f) }),
            };

            Span<TreeStemWorld> stems = stackalloc TreeStemWorld[SionTreeDestructionState.MaxStemsPerTree];
            float testYaw = 0.87f;
            float cos = MathF.Cos(testYaw);
            float sin = MathF.Sin(testYaw);

            foreach (var sp in specs)
            {
                // Short tree tests scaleXZ clamp at 0.72f; tall tree tests un-clamped scaleXZ
                foreach (float heightM in new[] { 8.5f, sp.CanonH * 1.35f })
                {
                    var tp = new SionTreePlacement(0, 8, 8, 100f, 5f, -40f, testYaw, heightM, 0.34f, sp.Species, Variant: 2);
                    int count = SionTreeDestructionState.GetTreeStems(in tp, stems);
                    Assert.Equal(sp.ExpectedStems, count);

                    float scaleY = Math.Clamp(heightM / sp.CanonH, 0.35f, 2.2f);
                    float scaleXZ = MathF.Max(scaleY, 0.72f);
                    for (int k = 0; k < count; k++)
                    {
                        var (lx, lz, sc) = sp.Offsets[k];
                        float expX = tp.X + (lx * cos + lz * sin) * scaleXZ;
                        float expZ = tp.Z + (-lx * sin + lz * cos) * scaleXZ;
                        Assert.InRange(MathF.Abs(stems[k].X - expX), 0f, 1e-4f);
                        Assert.InRange(MathF.Abs(stems[k].Z - expZ), 0f, 1e-4f);
                        Assert.InRange(MathF.Abs(stems[k].TrunkRadiusM - tp.TrunkRadiusM * sc), 0f, 1e-4f);
                    }
                }
            }

            // 2. Verify BuildTileTrunkCollisionMesh emits exactly 1 prism per stem (12 verts / 36 indices per stem)
            //    and BuildTileNonTrampleableTrunkCollisionMesh + StaticOccupancy match per-stem positions
            var populusNonTrample = new SionTreePlacement(
                TreeId: 0, Tx: 8, Tz: 8,
                X: 24f, Y: 0f, Z: 24f,
                Yaw: 1.1f, HeightM: 18.0f, TrunkRadiusM: 0.72f,
                Species: SionTreeSpecies.PopulusNigra, Variant: 2);
            var popCat = new SionTreeCatalog(new[] { populusNonTrample });
            var popState = new SionTreeDestructionState(popCat);
            var verts = new List<Vector3>();
            var indices = new List<int>();
            Assert.True(popState.BuildTileTrunkCollisionMesh(8, 8, verts, indices));
            Assert.Equal(3 * 12, verts.Count);
            Assert.Equal(3 * 60, indices.Count);

            // BuildTileNonTrampleableTrunkCollisionMesh (consumed by StaticOccupancy) emits all 3 stems when non-trampleable,
            // and 0 stems when trampleable (TrunkRadiusM < 0.70f)
            var ntVerts = new List<Vector3>();
            var ntIndices = new List<int>();
            Assert.True(popState.BuildTileNonTrampleableTrunkCollisionMesh(8, 8, ntVerts, ntIndices));
            Assert.Equal(3 * 12, ntVerts.Count);
            Assert.Equal(3 * 60, ntIndices.Count);

            int stemCount = SionTreeDestructionState.GetTreeStems(in populusNonTrample, stems);
            Assert.Equal(3, stemCount);
            for (int k = 0; k < stemCount; k++)
            {
                // Average the 6 base vertices of prism k -> must equal exact stem (X, Z)
                float avgX = 0f;
                float avgZ = 0f;
                int b0 = k * 12;
                for (int v = 0; v < 6; v++)
                {
                    avgX += verts[b0 + v].X;
                    avgZ += verts[b0 + v].Z;
                }
                avgX /= 6f;
                avgZ /= 6f;
                Assert.InRange(MathF.Abs(avgX - stems[k].X), 0f, 1e-3f);
                Assert.InRange(MathF.Abs(avgZ - stems[k].Z), 0f, 1e-3f);

                float ntAvgX = 0f;
                float ntAvgZ = 0f;
                for (int v = 0; v < 6; v++)
                {
                    ntAvgX += ntVerts[b0 + v].X;
                    ntAvgZ += ntVerts[b0 + v].Z;
                }
                ntAvgX /= 6f;
                ntAvgZ /= 6f;
                Assert.InRange(MathF.Abs(ntAvgX - stems[k].X), 0f, 1e-3f);
                Assert.InRange(MathF.Abs(ntAvgZ - stems[k].Z), 0f, 1e-3f);
            }

            // 3. Verify ApplyWalkerTrample finds and snaps a copse across a 192m tile boundary when ramming its outer stem!
            //    Tile tx=7 ends at X = -1536 + 8*192 = 0.0f. Place copse center in tile tx=8 at X = +1.0f, Yaw = 0,
            //    so stem 2 (-2.45 * scaleXZ) sits inside tile tx=7 at X < -2.0f.
            var borderCopse = new SionTreePlacement(
                TreeId: 0, Tx: 8, Tz: 8,
                X: 1.0f, Y: 0f, Z: 24.0f,
                Yaw: 0f, HeightM: 22.0f, TrunkRadiusM: 0.34f,
                Species: SionTreeSpecies.PopulusNigra, Variant: 2);
            var borderCat = new SionTreeCatalog(new[] { borderCopse });
            var borderState = new SionTreeDestructionState(borderCat);
            Assert.False(borderState.BuildTileNonTrampleableTrunkCollisionMesh(8, 8, ntVerts, ntIndices));
            int bCount = SionTreeDestructionState.GetTreeStems(in borderCopse, stems);
            Assert.Equal(3, bCount);
            TreeStemWorld outerStem = stems[2];
            Assert.True(outerStem.X < -2.0f, $"Expected outer stem to cross into tx=7 (< -2.0f), got X={outerStem.X:F2}");

            // Ram only the outer stem in tx=7 (walker stays well away from center at X=+1.0f)
            var trampleEvents = new List<TreeStateEvent>();
            var trampleRes = borderState.ApplyWalkerTrample(
                worldX: outerStem.X - 1.2f,
                worldZ: outerStem.Z,
                walkerRadius: 2.0f,
                massKg: 4_000f,
                velX: 10.0f,
                velZ: 0f,
                dt: 1f / 60f,
                outEvents: trampleEvents);
            Assert.Equal(1, trampleRes.SnappedCount);
            Assert.Equal(SionTreeState.Snapped, borderState.GetState(0));
            Assert.Single(trampleEvents);
            Assert.True(MathF.Abs(trampleEvents[0].ImpactX - outerStem.X) < 3.0f,
                $"Expected trample impact near outer stem X={outerStem.X:F2}, got {trampleEvents[0].ImpactX:F2}");
            Assert.False(borderState.BuildTileTrunkCollisionMesh(8, 8, verts, indices));
        }
    }
}
