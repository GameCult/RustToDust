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
        public void CultNet_ProtocolV4FloodlightReplicationLateJoinPersistenceAndRepair()
        {
            Assert.Equal((ushort)4, ServerMatchHost.ProtocolVersion);
            Assert.Equal("rtd-9a", JoinReqMsg.CurrentClientVersion);
            Assert.Equal(4, new DirectoryHeartbeatRequest().ProtocolVersion);
            Assert.Equal(4, new DirectoryHeartbeatSnapshot("Test", "127.0.0.1", 7777, "sion", 42, 0, 12, "Active", 0).ProtocolVersion);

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

                    using var client = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host.BoundPort), "FloodTester");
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
    }
}
