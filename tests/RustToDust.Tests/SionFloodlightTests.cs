using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Numerics;
using System.Text;
using System.Text.Json;
using RustToDust.Core;
using RustToDust.DirectoryService;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class SionFloodlightTests
    {
        [Fact]
        public void GlbAsset_ValidGltf2UnderBudgetWithPedestalHingedHeadAndLampGlass()
        {
            string propsDir = AssetPathResolver.LocateSubdirectory(
                "props",
                dir => Directory.Exists(dir) && File.Exists(Path.Combine(dir, "imperial_floodlight_tower.glb")),
                "containing imperial_floodlight_tower.glb");
            string glbPath = Path.Combine(propsDir, "imperial_floodlight_tower.glb");

            byte[] raw = File.ReadAllBytes(glbPath);
            Assert.True(raw.Length > 1024, "GLB should contain real mesh buffers.");
            Assert.True(raw.Length <= 250 * 1024, $"GLB {raw.Length} bytes exceeds 250 KiB budget.");

            // Validate GLB 2.0 binary header
            Assert.Equal((byte)'g', raw[0]);
            Assert.Equal((byte)'l', raw[1]);
            Assert.Equal((byte)'T', raw[2]);
            Assert.Equal((byte)'F', raw[3]);
            Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(4, 4)));
            Assert.Equal((uint)raw.Length, BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(8, 4)));

            uint jsonLen = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(12, 4));
            uint jsonType = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(16, 4));
            Assert.Equal(0x4E4F534Au, jsonType); // "JSON"

            string jsonText = Encoding.UTF8.GetString(raw, 20, (int)jsonLen).TrimEnd('\0', ' ');
            using var doc = JsonDocument.Parse(jsonText);
            var nodes = doc.RootElement.GetProperty("nodes");

            bool hasBasePedestal = false;
            bool hasUpperTrussHead = false;
            bool hasLampGlass = false;
            float headHingeY = -1f;

            foreach (var n in nodes.EnumerateArray())
            {
                string name = n.GetProperty("name").GetString() ?? "";
                if (name == "BasePedestal")
                {
                    hasBasePedestal = true;
                }
                else if (name == "UpperTrussHead")
                {
                    hasUpperTrussHead = true;
                    var tr = n.GetProperty("translation");
                    headHingeY = tr[1].GetSingle();
                }
                else if (name == "LampGlass")
                {
                    hasLampGlass = true;
                }
            }

            Assert.True(hasBasePedestal, "GLB must contain BasePedestal node.");
            Assert.True(hasUpperTrussHead, "GLB must contain hinged UpperTrussHead node.");
            Assert.True(hasLampGlass, "GLB must contain LampGlass node for blackout swap.");
            Assert.InRange(headHingeY, 2.39f, 2.41f);

            // Verify BasePedestal footing skirt reaches <= -1.34m to prevent floating on steep Sion slopes
            var meshes = doc.RootElement.GetProperty("meshes");
            var accessors = doc.RootElement.GetProperty("accessors");
            float pedestalMinY = float.PositiveInfinity;
            foreach (var m in meshes.EnumerateArray())
            {
                if ((m.GetProperty("name").GetString() ?? "") != "BasePedestal") continue;
                foreach (var prim in m.GetProperty("primitives").EnumerateArray())
                {
                    int posAccIdx = prim.GetProperty("attributes").GetProperty("POSITION").GetInt32();
                    float minY = accessors[posAccIdx].GetProperty("min")[1].GetSingle();
                    if (minY < pedestalMinY) pedestalMinY = minY;
                }
            }
            Assert.True(pedestalMinY <= -1.34f, $"Expected BasePedestal buried footing skirt <= -1.34m, got {pedestalMinY:F3}m.");
        }

        [Fact]
        public void SionPlacements_All20ClearBuildingsAndGroundCleanlyOnDemAndStreets()
        {
            var state = new MatchState(seed: 42, mapKind: ArenaMapKind.Sion, skipInitialDrop: true);
            Assert.NotNull(state.SionFloodlights);

            var catalog = state.SionFloodlights!.Catalog;
            Assert.Equal(SionFloodlightCatalog.ExpectedSionTowerCount, catalog.Count);

            for (int i = 0; i < catalog.Count; i++)
            {
                var t = catalog.Towers[i];
                Assert.Equal((ushort)i, t.TowerId);
                Assert.False(
                    state.IsSolidBuildingAtXz(t.X, t.Z, padding: 1.5f),
                    $"Floodlight #{t.TowerId} ({t.Name}) at ({t.X:F2}, {t.Z:F2}) overlaps a building footprint.");

                float expectedY = SionFloodlightCatalog.ResolvePadGroundY(t.X, t.Z, state.Terrain, state.SionMap?.Streets);
                Assert.InRange(t.GroundY, expectedY - 0.05f, expectedY + 0.05f);
                Assert.Equal(FloodlightState.Intact, state.SionFloodlights.GetState(t.TowerId));

                // Hard 9x9 plinth-corner grounding check: skirt bottom (GroundY - 1.35m) must stay buried under terrain
                float minCornerTerrainY = float.PositiveInfinity;
                for (int gx = 0; gx < 9; gx++)
                {
                    float ox = -1.15f + (2.30f * gx / 8f);
                    for (int gz = 0; gz < 9; gz++)
                    {
                        float oz = -1.15f + (2.30f * gz / 8f);
                        float cy = state.Terrain.SampleHeight(t.X + ox, t.Z + oz);
                        if (cy < minCornerTerrainY) minCornerTerrainY = cy;
                    }
                }
                float skirtBottomY = t.GroundY - SionFloodlightDestructionState.BasePedestalFootingDepthM;
                Assert.True(
                    skirtBottomY <= minCornerTerrainY,
                    $"Floodlight #{t.TowerId} ({t.Name}) footing skirt floats: skirtBottom={skirtBottomY:F3} > minCornerTerrainY={minCornerTerrainY:F3}");
            }
        }

        [Fact]
        public void DestructionStateMachine_BlackoutCollapseMonotonicityAndRepair()
        {
            var catalog = new SionFloodlightCatalog(new[]
            {
                new SionFloodlightPlacement(0, "Test Plaza", 8, 8, 10f, 20f, 15f, 0.8f, 18.0f, 2.4f),
                new SionFloodlightPlacement(1, "Test Corner", 8, 8, 40f, 20f, 15f, -1.2f, 18.0f, 2.4f),
            });
            var state = new SionFloodlightDestructionState(catalog);
            var evs = new List<FloodlightStateEvent>();

            // Sub-threshold chip damage (< 14f) does not transition
            int n0 = state.ApplyImpact(new Vector3(10f, 36.5f, 15f), radius: 3.0f, rawDamage: 10f, evs, directTowerId: 0);
            Assert.Equal(0, n0);
            Assert.Equal(FloodlightState.Intact, state.GetState(0));

            // High cowl hit (hitY >= padY + 13m, dmg < 55f) transitions Intact -> LampBlackout while mast stands
            evs.Clear();
            int n1 = state.ApplyImpact(new Vector3(10f, 36.5f, 15f), radius: 2.5f, rawDamage: 28f, evs, directTowerId: 0);
            Assert.Equal(1, n1);
            Assert.Single(evs);
            Assert.Equal(FloodlightState.LampBlackout, state.GetState(0));
            Assert.Equal((byte)FloodlightState.LampBlackout, evs[0].State);
            Assert.True(state.GetMastHp(0) > 0f);

            // Monotonic guard: cannot revert LampBlackout -> Intact without RepairAll
            Assert.False(state.SetState(0, FloodlightState.Intact));
            Assert.Equal(FloodlightState.LampBlackout, state.GetState(0));

            // Heavy direct mast hit (>= 60f) on Tower 0 transitions LampBlackout -> Collapsed away from hit XZ
            evs.Clear();
            int colVerBefore = state.TileColVersions[catalog.Towers[0].TileIndex];
            int n2 = state.ApplyImpact(new Vector3(4f, 26f, 15f), radius: 2.5f, rawDamage: 72f, evs, directTowerId: 0);
            Assert.Equal(1, n2);
            Assert.Single(evs);
            Assert.Equal(FloodlightState.Collapsed, state.GetState(0));
            Assert.True(state.TileColVersions[catalog.Towers[0].TileIndex] > colVerBefore);
            // Impact was at x=4, tower at x=10 -> collapses toward +X (yaw ~ +PI/2)
            Assert.InRange(state.GetCollapseYaw(0), MathF.PI * 0.5f - 0.05f, MathF.PI * 0.5f + 0.05f);

            // Monotonic guard: cannot downgrade Collapsed -> LampBlackout
            Assert.False(state.SetState(0, FloodlightState.LampBlackout));

            // Heavy splash on Tower 1 (>= 110f) collapses it directly
            evs.Clear();
            int n3 = state.ApplyImpact(new Vector3(40f, 25f, 15f), radius: 6.0f, rawDamage: 140f, evs);
            Assert.Equal(1, n3);
            Assert.Equal(FloodlightState.Collapsed, state.GetState(1));

            // RepairAll restores both towers cleanly
            state.RepairAll();
            Assert.Equal(FloodlightState.Intact, state.GetState(0));
            Assert.Equal(FloodlightState.Intact, state.GetState(1));
            Assert.Equal(SionFloodlightDestructionState.DefaultMastHp, state.GetMastHp(0));
        }

        [Fact]
        public void Box3DColliderLifecycle_RemovesTallMastOnCollapseKeepsPedestalAndRestoresOnRepair()
        {
            using var session = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Sion, skipInitialDrop: true);
            var floodlights = session.State.SionFloodlights!;
            var tower = floodlights.Catalog.Towers[0];

            // Prewarm tower tile in Box3D via ordnance target sink
            Vector3 mastTarget = new(tower.X, tower.GroundY + 10.0f, tower.Z);
            Vector3 rayOrigin = new(tower.X - 18f, tower.GroundY + 10.0f, tower.Z);
            Vector3 rayDir = Vector3.Normalize(mastTarget - rayOrigin);
            ((IOrdnanceTargetSink)session).PrewarmFloodlightRayTiles(rayOrigin, rayDir, 36f);

            // 1. Intact tall mast stops horizontal ray at +10m above pad
            var hitIntact = session.CastWorldRayClosest(rayOrigin, rayDir * 36f);
            Assert.True(hitIntact.Hit, "Expected Box3D ray to hit intact floodlight mast.");
            Assert.True(
                Box3DPhysicsTileSync.IsFloodlightStableId(hitIntact.StableId),
                $"Expected Floodlight stable ID (14_000 range), got {hitIntact.StableId}.");

            // 2. Shell the mast -> collapses and immediately flushes Box3D collider
            ((IOrdnanceTargetSink)session).ApplyFloodlightImpact(
                hitIntact.StableId,
                new Vector3(tower.X - 0.5f, tower.GroundY + 8.0f, tower.Z),
                splashRadius: 3.0f,
                damage: 95f);
            Assert.Equal(FloodlightState.Collapsed, floodlights.GetState(tower.TowerId));
            Assert.True(session.State.ScarLedger.Floodlights.ContainsKey(tower.TowerId));

            // 3. Same ray at +10m now passes cleanly over the collapsed tower!
            var hitAfterCollapse = session.CastWorldRayClosest(rayOrigin, rayDir * 36f);
            Assert.False(
                hitAfterCollapse.Hit && Box3DPhysicsTileSync.IsFloodlightStableId(hitAfterCollapse.StableId),
                "Expected Box3D ray at +10m to pass cleanly over collapsed floodlight mast.");

            // 4. Low ray at +1.2m STILL hits the permanent reinforced concrete BasePedestal
            Vector3 lowOrigin = new(tower.X - 10f, tower.GroundY + 1.2f, tower.Z);
            var hitPedestal = session.CastWorldRayClosest(lowOrigin, new Vector3(20f, 0f, 0f));
            Assert.True(
                hitPedestal.Hit && Box3DPhysicsTileSync.IsFloodlightStableId(hitPedestal.StableId),
                "Expected concrete BasePedestal collider to remain solid after collapse.");

            // 5. RepairArenaScars restores intact state AND tall mast collider
            session.RepairArenaScars();
            Assert.Equal(FloodlightState.Intact, floodlights.GetState(tower.TowerId));
            Assert.Empty(session.State.ScarLedger.Floodlights);
            var hitAfterRepair = session.CastWorldRayClosest(rayOrigin, rayDir * 36f);
            Assert.True(
                hitAfterRepair.Hit && Box3DPhysicsTileSync.IsFloodlightStableId(hitAfterRepair.StableId),
                "Expected tall floodlight mast collider to return after RepairArenaScars.");
        }

        [Fact]
        public void Tower12TileBoundaryOverhang_SouthToNorthRayFromTz4HitsOverhangingFaceOnFirstShot()
        {
            using var session = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Sion, skipInitialDrop: true);
            var floodlights = session.State.SionFloodlights!;
            var tower12 = floodlights.Catalog.Towers[12];

            // Tower #12 sits in (tx=9, tz=3) just north of z = -768.00, while its cowl/pedestal overhangs into tz=4 (z in [-768.00, -767.285])
            Assert.Equal(3, tower12.Tz);
            Assert.True(tower12.Z < -768.0f && tower12.Z > -769.2f, $"Unexpected Tower #12 Z={tower12.Z}");
            var overhangOwners = floodlights.Catalog.GetPrewarmOwnerTiles(tower12.Tx, 4);
            Assert.True(overhangOwners.Contains(tower12.TileIndex),
                "Expected neighbor tile (tx=9, tz=4) to prewarm Tower #12's owner tile (tx=9, tz=3).");

            // Fire a south-to-north ray strictly inside tz=4 (ending at z = -767.45, BEFORE crossing z = -768.00!)
            float targetX = tower12.X + MathF.Sin(tower12.AimYaw) * 0.45f;
            float targetY = tower12.GroundY + tower12.HeightM - 1.0f; // cowl face overhanging into tz=4
            Vector3 origin = new(targetX, targetY, -730.0f);          // strictly in tz=4
            Vector3 endInTz4 = new(targetX, targetY, -767.45f);       // still strictly in tz=4 (> -768.00)
            Vector3 delta = endInTz4 - origin;
            float dist = delta.Length();
            Vector3 dir = delta / dist;

            ((IOrdnanceTargetSink)session).PrewarmFloodlightRayTiles(origin, dir, dist);
            var hit = session.CastWorldRayClosest(origin, delta);
            Assert.True(hit.Hit, "Expected first-shot south-to-north ray staying inside tz=4 to hit Tower #12's overhanging cowl.");
            Assert.True(
                Box3DPhysicsTileSync.IsFloodlightStableId(hit.StableId),
                $"Expected Floodlight stable ID on overhanging hit, got {hit.StableId}.");
            Assert.Equal(Box3DPhysicsTileSync.FloodlightTileStableIdBase + (ulong)tower12.TileIndex, hit.StableId);
        }

        [Fact]
        public void ProjectileDirectHitWithSplash_AppliesDirectPlusSingleSplashNotDoubleSplash()
        {
            using var session = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Sion, skipInitialDrop: true);
            var floodlights = session.State.SionFloodlights!;
            var tower = floodlights.Catalog.Towers[0];

            // Aim a ballistic projectile with DirectDamage=25 and SplashDamage=20 directly at Tower #0's mid-mast (+7m)
            var rootDef = new OrdnanceNodeDef
            {
                Motion = OrdnanceMotion.Ballistic,
                InitialSpeed = 300f,
                GravityScale = 0f,
                MaxLifetime = 1.0f,
                Range = 80f,
                DirectDamage = 25f,
                SplashDamage = 20f,
                SplashRadius = 4.5f,
                VisualClass = WeaponVisualClass.Explosive
            };
            var dummyModSpec = Catalog.Recoilless;
            var mounted = new MountedModule(dummyModSpec, "hp.weapon.main", dummyModSpec.OptimalTemp);
            Vector3 target = new(tower.X, tower.GroundY + 7.0f, tower.Z);
            Vector3 muzzle = new(tower.X - 18f, tower.GroundY + 7.0f, tower.Z);
            Vector3 dir = Vector3.Normalize(target - muzzle);

            session.Ordnance.FireWeapon(new OrdnanceFireRequest(
                Module: mounted,
                ShooterStableId: ArenaSession.ContenderStableIdBase,
                ShooterContender: session.State.Contenders[0],
                ShooterLabel: "SplashAudit",
                IsSpectatorShooter: false,
                ShooterEntityId: 0,
                ShooterPos: muzzle,
                MuzzlePos: muzzle,
                AimDir: dir,
                AimDist: 18f,
                SpreadRad: 0f,
                TargetEntityStableId: 0UL,
                RootDef: rootDef,
                WeaponKey: null));

            for (int step = 0; step < 12; step++)
            {
                session.Ordnance.Step(ArenaSession.FixedDt);
            }

            // Expected total mast damage = Direct(25) + single Splash(~18..20) ~= 43..45 -> MastHp in [64..70].
            // Double splash would have dealt 25 + 20 + 20 = 65 -> MastHp <= 46!
            float mastHp = floodlights.GetMastHp(tower.TowerId);
            Assert.InRange(mastHp, 62f, 70f);
            Assert.Equal(FloodlightState.Intact, floodlights.GetState(tower.TowerId));
        }

        [Fact]
        public void CultNet_ProtocolV4FloodlightReplicationLateJoinPersistenceAndRepair()
        {
            Assert.Equal((ushort)13, ServerMatchHost.ProtocolVersion);
            Assert.Equal("rtd-14a", JoinReqMsg.CurrentClientVersion);
            Assert.Equal(13, new DirectoryHeartbeatRequest().ProtocolVersion);
            Assert.Equal(13, new DirectoryHeartbeatSnapshot("Test", "127.0.0.1", 7777, "sion", 42, 0, 13, "Active", 0).ProtocolVersion);

            string tempDir = Path.Combine(Path.GetTempPath(), "rtd-cut19b2-floodlight-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string scarPath = Path.Combine(tempDir, "floodlight_scars.cultcache");

            try
            {
                using (var host = new ServerMatchHost(
                    IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Sion,
                    autoRestartSec: 0, scarFilePath: scarPath, persistScars: true))
                {
                    var hostFloodlights = host.Session.State.SionFloodlights!;
                    var histTower = hostFloodlights.Catalog.Towers[0];
                    Assert.True(host.Session.State.ApplyFloodlightState(histTower.TowerId, FloodlightState.Collapsed, collapseYaw: 1.25f, recordInLedger: true));

                    using var client = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host.BoundPort), host.LocalPeerId, "FloodTester");
                    long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    for (int i = 0; i < 120 && !client.IsJoined; i++)
                    {
                        nowMs += 16;
                        host.StepOnce(nowMs);
                        client.BeginRenderFrame(1f / 60f, 0f);
                        System.Threading.Thread.Sleep(5);
                    }
                    Assert.True(client.IsJoined, "Remote client failed to join Sion ServerMatchHost v4.");
                    Assert.Equal(FloodlightState.Collapsed, client.ViewState.SionFloodlights!.GetState(histTower.TowerId));
                    Assert.InRange(client.ViewState.SionFloodlights.GetCollapseYaw(histTower.TowerId), 1.24f, 1.26f);

                    // Pick an intact tower and place remote client's contender nearby (inside 576m bubble)
                    var liveTower = hostFloodlights.Catalog.Towers[4]; // Place du Midi West
                    host.Session.SetContenderPose(client.LocalContender.Id, liveTower.X + 18f, liveTower.Z + 18f, 0f);
                    for (int i = 0; i < 12; i++)
                    {
                        nowMs += 16;
                        host.StepOnce(nowMs);
                        client.BeginRenderFrame(1f / 60f, 0f);
                        System.Threading.Thread.Sleep(4);
                    }

                    // 1. Live head hit -> LampBlackout replicated through 576m bubble
                    ((IOrdnanceTargetSink)host.Session).ApplyFloodlightImpact(
                        Box3DPhysicsTileSync.FloodlightTileStableIdBase + (ulong)liveTower.TileIndex,
                        new Vector3(liveTower.X, liveTower.GroundY + 16.5f, liveTower.Z),
                        splashRadius: 2.5f,
                        damage: 30f);

                    for (int i = 0; i < 60 && client.ViewState.SionFloodlights.GetState(liveTower.TowerId) != FloodlightState.LampBlackout; i++)
                    {
                        nowMs += 16;
                        host.StepOnce(nowMs);
                        client.BeginRenderFrame(1f / 60f, 0f);
                        System.Threading.Thread.Sleep(5);
                    }
                    Assert.Equal(FloodlightState.LampBlackout, client.ViewState.SionFloodlights.GetState(liveTower.TowerId));

                    // 2. Live mast kill -> Collapsed replicated through 576m bubble
                    ((IOrdnanceTargetSink)host.Session).ApplyFloodlightImpact(
                        Box3DPhysicsTileSync.FloodlightTileStableIdBase + (ulong)liveTower.TileIndex,
                        new Vector3(liveTower.X - 2f, liveTower.GroundY + 6.0f, liveTower.Z),
                        splashRadius: 3.0f,
                        damage: 90f);

                    for (int i = 0; i < 60 && client.ViewState.SionFloodlights.GetState(liveTower.TowerId) != FloodlightState.Collapsed; i++)
                    {
                        nowMs += 16;
                        host.StepOnce(nowMs);
                        client.BeginRenderFrame(1f / 60f, 0f);
                        System.Threading.Thread.Sleep(5);
                    }
                    Assert.Equal(FloodlightState.Collapsed, client.ViewState.SionFloodlights.GetState(liveTower.TowerId));

                    // 3. RepairArenaScars propagates to remote client
                    host.RepairArenaScars();
                    for (int i = 0; i < 60 && client.ViewState.SionFloodlights.GetState(liveTower.TowerId) != FloodlightState.Intact; i++)
                    {
                        nowMs += 16;
                        host.StepOnce(nowMs);
                        client.BeginRenderFrame(1f / 60f, 0f);
                        System.Threading.Thread.Sleep(5);
                    }
                    Assert.Equal(FloodlightState.Intact, client.ViewState.SionFloodlights.GetState(histTower.TowerId));
                    Assert.Equal(FloodlightState.Intact, client.ViewState.SionFloodlights.GetState(liveTower.TowerId));

                    // 4. Record a new blackout scar and dispose host so it persists to .cultcache
                    Assert.True(host.Session.State.ApplyFloodlightState(liveTower.TowerId, FloodlightState.LampBlackout, collapseYaw: 0f, recordInLedger: true));
                }

                // 5. Fresh host reload from .cultcache preserves [Key(5)] Floodlights verbatim
                using (var host2 = new ServerMatchHost(
                    IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Sion,
                    autoRestartSec: 0, scarFilePath: scarPath, persistScars: true))
                {
                    Assert.Equal(FloodlightState.LampBlackout, host2.Session.State.SionFloodlights!.GetState(4));
                    Assert.Equal(FloodlightState.Intact, host2.Session.State.SionFloodlights.GetState(0));
                }
            }
            finally
            {
                try
                {
                    if (Directory.Exists(tempDir))
                    {
                        Directory.Delete(tempDir, recursive: true);
                    }
                }
                catch
                {
                }
            }
        }

        [Fact]
        public void Cut22_DaytimeFogAndStormBreak_ZeroFloodlightActivation_NightClearAndHeavyRainStormActive()
        {
            // Daytime OvercastFog (LowCloudCover=0.92, Precip=0.12) MUST NOT emit bright daytime floodlights
            Assert.Equal(0f, FloodlightLightingMath.ComputeActivation(nightFactor: 0f, WeatherPresets.OvercastFog));

            // Daytime LiveSion WMO 45 dry fog (LowCloudCover=0.85, Precip=0.0, ValleyFogDensity=0.90) MUST stay 0
            var dryWmo45Fog = new WeatherState
            {
                Mode = WeatherMode.LiveSion,
                LowCloudCover = 0.85f,
                PrecipitationIntensity = 0f,
                ValleyFogDensity = 0.90f
            };
            Assert.Equal(0f, FloodlightLightingMath.ComputeActivation(nightFactor: 0f, dryWmo45Fog));

            // Daytime StormBreak (LowCloudCover=0.68, Precip=0.22) MUST stay 0
            Assert.Equal(0f, FloodlightLightingMath.ComputeActivation(nightFactor: 0f, WeatherPresets.StormBreak));

            // ClearAlpine daytime MUST stay 0 and overcastDim polarity matches AtmosphereSystem (1.0 bright -> 0.34 dark)
            Assert.Equal(0f, FloodlightLightingMath.ComputeActivation(nightFactor: 0f, WeatherPresets.ClearAlpine));
            float clearDim = FloodlightLightingMath.ComputeOvercastDim(WeatherPresets.ClearAlpine);
            float stormDim = FloodlightLightingMath.ComputeOvercastDim(WeatherPresets.RainStorm);
            Assert.True(clearDim > 0.9f && stormDim < 0.45f && clearDim > stormDim,
                $"Expected overcastDim polarity 1.0 (clear) -> 0.34 (heavy storm), got clear={clearDim:F3}, storm={stormDim:F3}");

            // NightClear (night_sion showcase) MUST stay at full activation == 1.0
            Assert.Equal(1f, FloodlightLightingMath.ComputeActivation(nightFactor: 1f, WeatherPresets.NightClear));

            // Deep twilight (nightFactor >= 0.36) MUST be > 0.5
            Assert.True(FloodlightLightingMath.ComputeActivation(nightFactor: 0.38f, WeatherPresets.ClearAlpine) > 0.5f);

            // Heavy thunderstorm (RainStorm: LowCloudCover=0.95, Precip=0.88) MUST activate floodlights even in daytime
            float rainStormActivation = FloodlightLightingMath.ComputeActivation(nightFactor: 0f, WeatherPresets.RainStorm);
            Assert.True(rainStormActivation > 0.8f,
                $"Expected heavy RainStorm daytime floodlight activation > 0.8, got {rainStormActivation:F3}");
        }
    }
}
