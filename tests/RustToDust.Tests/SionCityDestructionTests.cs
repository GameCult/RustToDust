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

            using var client = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host.BoundPort), "CityTester");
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
            Assert.True(sync.TryGetResidentBuildingHandle(tx, tz, out _));
            Assert.Equal(1, sync.ResidentBuildingTileCount);
            Assert.Equal(1, world.FreeBodySlots);

            // Trigger a fracture so the tile becomes dirty and needs a rebuild while FreeBodySlots == 1
            ulong firstBit = 1UL;
            Assert.True(city.ApplyFractureState(sampleBldg.BuildingId, firstBit, firstBit));
            Assert.True(city.HasCollapsedBuildingsInTile(tx, tz));

            // Rebuild must refuse cleanly and preserve the live resident building collider rather than stripping it
            Assert.False(sync.EnsureBuildingTileResident(world, city, tx, tz));
            Assert.True(sync.TryGetResidentBuildingHandle(tx, tz, out _));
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
    }
}
