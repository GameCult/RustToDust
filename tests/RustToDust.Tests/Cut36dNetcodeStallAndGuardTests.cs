using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Numerics;
using System.Threading;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class Cut36dNetcodeStallAndGuardTests
    {
        private static void PumpUntilJoined(ServerMatchHost host, RemoteArenaSession client, ref long nowMs, int maxTicks = 120)
        {
            for (int i = 0; i < maxTicks && !client.IsJoined; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                Thread.Sleep(2);
            }
        }

        [Fact]
        public void RemoteArenaSession_HaltsLocalPredictionCleanly_WhenCorePvsStallsOver350ms_DespiteNonCorePvsAndAckTraffic()
        {
            long nowMs = 1_000_000;
            using var host = new ServerMatchHost(
                IPAddress.Loopback,
                port: 0,
                seed: 42,
                mapKind: ArenaMapKind.Desert,
                autoRestartSec: 0,
                startInLobby: false);
            using var client = new RemoteArenaSession(
                new IPEndPoint(IPAddress.Loopback, host.BoundPort),
                expectedServerPeerId: host.LocalPeerId,
                callsign: "StallGuard");

            PumpUntilJoined(host, client, ref nowMs);
            Assert.True(client.IsJoined, $"Client failed to join: {client.ConnectionStatus.LastError}");

            var forwardInput = new PlayerInput(
                Throttle: 1f,
                Steer: 0f,
                AimWorldX: 0f,
                AimWorldZ: 50f,
                Fire: false,
                InteractPickup: false,
                Brake: false);

            // Warm up normal CorePvs flow and verify local prediction advances.
            for (int i = 0; i < 45; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                client.SubmitLocalInput(forwardInput, isPhysicsTick: true);
                client.BeginRenderFrame(ArenaSession.FixedDt, 0f);
                Thread.Sleep(1);
            }

            Assert.False(client.IsCorePvsStale);
            var posBeforeMove = new Vector3(client.LocalContender.X, client.LocalContender.Y, client.LocalContender.Z);
            for (int i = 0; i < 20; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                client.SubmitLocalInput(forwardInput, isPhysicsTick: true);
                client.BeginRenderFrame(ArenaSession.FixedDt, 0f);
                Thread.Sleep(1);
            }
            var posAfterMove = new Vector3(client.LocalContender.X, client.LocalContender.Y, client.LocalContender.Z);
            Assert.True(Vector3.Distance(posBeforeMove, posAfterMove) > 0.05f,
                $"Expected normal CorePvs prediction to move contender, moved only {Vector3.Distance(posBeforeMove, posAfterMove):F4}m");

            // Drop ONLY CorePvs packets while allowing RadarContacts, DroneSwarmState, SpectatorOrbitHalf, and RUDP Acks through.
            int droppedCorePvs = 0;
            client.DebugInboundLatestDropFilter = payload =>
            {
                if (payload.Length > 0 && (LatestPacketKind)payload[0] == LatestPacketKind.CorePvs)
                {
                    droppedCorePvs++;
                    return true;
                }
                return false;
            };

            // Advance past 350 ms CorePvs stall threshold (30 ticks * 16 ms = 480 ms).
            for (int i = 0; i < 30; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                client.SubmitLocalInput(forwardInput, isPhysicsTick: true);
                client.BeginRenderFrame(ArenaSession.FixedDt, 0f);
                Thread.Sleep(1);
            }

            Assert.True(droppedCorePvs > 0, "Expected CorePvs packets to be dropped by filter");
            Assert.True(client.IsJoined, "Session must stay joined during transient >350ms CorePvs stall (<15000ms timeout)");
            Assert.True(client.IsCorePvsStale, "IsCorePvsStale must become true once CorePvs stalls >350ms");

            var frozenPos = new Vector3(client.LocalContender.X, client.LocalContender.Y, client.LocalContender.Z);
            int unackedBefore = client.UnackedInputCount;

            // Across 60 ticks of continued input + render frames while CorePvs stays stalled,
            // local pose must stay frozen within 1e-4 m and _unackedInputs must not grow.
            for (int i = 0; i < 60; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                client.SubmitLocalInput(forwardInput, isPhysicsTick: true);
                client.BeginRenderFrame(ArenaSession.FixedDt, 0f);
                Thread.Sleep(1);

                var currentPos = new Vector3(client.LocalContender.X, client.LocalContender.Y, client.LocalContender.Z);
                float drift = Vector3.Distance(frozenPos, currentPos);
                Assert.True(drift <= 1e-4f,
                    $"Local pose coasted {drift:F6}m on stale tick {i} while IsCorePvsStale was true");
                Assert.Equal(unackedBefore, client.UnackedInputCount);
            }

            // Restore CorePvs delivery: session resumes cleanly.
            client.DebugInboundLatestDropFilter = null;
            for (int i = 0; i < 40; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                client.SubmitLocalInput(forwardInput, isPhysicsTick: true);
                client.BeginRenderFrame(ArenaSession.FixedDt, 0f);
                Thread.Sleep(2);
            }

            Assert.True(client.IsJoined);
            Assert.False(client.IsCorePvsStale, "IsCorePvsStale must clear once fresh CorePvs resumes");
            var resumedPos = new Vector3(client.LocalContender.X, client.LocalContender.Y, client.LocalContender.Z);
            Assert.True(Vector3.Distance(frozenPos, resumedPos) > 0.05f,
                "Local prediction should resume advancing after CorePvs returns");
        }

        [Fact]
        public void RemoteArenaSession_Sion_WarmsOffThreadPrecompiledBvhs_AndCapsFlushDirtyTilesToTwoPerTick()
        {
            long nowMs = 2_000_000;
            using var host = new ServerMatchHost(
                IPAddress.Loopback,
                port: 0,
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                autoRestartSec: 0,
                startInLobby: false);
            var client = new RemoteArenaSession(
                new IPEndPoint(IPAddress.Loopback, host.BoundPort),
                expectedServerPeerId: host.LocalPeerId,
                callsign: "SionWarmTest")
            {
                EnableBackgroundCollisionWarm = true
            };

            try
            {
                PumpUntilJoined(host, client, ref nowMs);
                Assert.True(client.IsJoined, $"Client failed to join Sion: {client.ConnectionStatus.LastError}");
                Assert.NotNull(client.ViewState.SionCity);

                // Wait for background off-thread BVH warm to populate at least one compiled cache entry.
                var tileSync = client.PredictionTileSync;
                int warmedTotal = 0;
                var warmDeadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < warmDeadline)
                {
                    warmedTotal =
                        tileSync.PredecodedBuildingCacheCount +
                        tileSync.PredecodedStreetCacheCount +
                        tileSync.PrecompiledHeightfieldCacheCount +
                        tileSync.PredecodedBuildingCacheHits +
                        tileSync.PredecodedStreetCacheHits +
                        tileSync.PrecompiledHeightfieldCacheHits;
                    if (warmedTotal > 0)
                    {
                        break;
                    }
                    Thread.Sleep(15);
                }
                Assert.True(warmedTotal > 0, "Expected Sion RemoteArenaSession to warm >0 off-thread compiled BVHs");

                // Identify >= 4 distinct resident building tiles in the local 3x3 window around LocalContender.
                var local = client.LocalContender;
                const int grid = SionCityCatalog.TileGrid;
                const float tileSize = SionCityCatalog.TileSizeMeters;
                const float half = grid * tileSize * 0.5f;
                int cx = Math.Clamp((int)MathF.Floor((local.X + half) / tileSize), 0, grid - 1);
                int cz = Math.Clamp((int)MathF.Floor((local.Z + half) / tileSize), 0, grid - 1);

                var hostCity = host.Session.State.SionCity!;
                var targetBuildingsByTile = new Dictionary<int, int>();
                for (int bId = 0; bId < hostCity.Catalog.Buildings.Count; bId++)
                {
                    var b = hostCity.Catalog.Buildings[bId];
                    if (Math.Abs(b.Tx - cx) <= 1 && Math.Abs(b.Tz - cz) <= 1)
                    {
                        int tileIdx = b.Tz * grid + b.Tx;
                        if (!targetBuildingsByTile.ContainsKey(tileIdx))
                        {
                            targetBuildingsByTile[tileIdx] = bId;
                        }
                    }
                }

                // Trigger multi-tile building fractures (plus terrain stamps if fewer than 4 building tiles exist in 3x3)
                // in a single server tick so all events arrive together.
                var sink = (IOrdnanceTargetSink)host.Session;
                foreach (var kv in targetBuildingsByTile)
                {
                    var b = hostCity.Catalog.Buildings[kv.Value];
                    var center = new Vector3((b.BoundsMin.X + b.BoundsMax.X) * 0.5f, b.GroundY + 3f, (b.BoundsMin.Z + b.BoundsMax.Z) * 0.5f);
                    sink.ApplySplashDamage(
                        center,
                        radius: 24f,
                        splashDamage: 5000f,
                        heatTransfer: 0f,
                        WeaponVisualClass.Explosive,
                        "test_breach",
                        shooterContender: null,
                        shooterLabel: "Test",
                        isSpectatorShooter: false,
                        shooterEntityId: -1,
                        ignoreStableId: 0UL);
                }

                // Stamp all 9 resident heightfield tiles in the local 3x3 window around LocalContender
                // so a single server bubble-sync batch dirties 9 terrain + street + building tiles at once.
                var terrain = client.ViewState.Terrain;
                terrain.MapWorldToTile(local.X, local.Z, out int hCx, out int hCz);
                int hGrid = terrain.TileGridCount;
                float hTileSize = terrain.MapTileSize;
                float hHalf = terrain.MapHalfExtent;
                for (int dz = -1; dz <= 1; dz++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int tx = Math.Clamp(hCx + dx, 0, hGrid - 1);
                        int tz = Math.Clamp(hCz + dz, 0, hGrid - 1);
                        float wx = -hHalf + (tx + 0.5f) * hTileSize;
                        float wz = -hHalf + (tz + 0.5f) * hTileSize;
                        sink.StampTerrainImpact(wx, wz, craterRadius: 5f, craterDepth: 1.2f, scorchRadius: 6f);
                    }
                }

                // Keep CorePvs LIVE (DebugInboundLatestDropFilter unset/null) and run SubmitLocalInput every tick
                // so both ApplyCorePvsSnapshot (30 Hz) and grounded StepLocalPredictionTick (60 Hz) execute
                // while FlushPendingPredictionTiles(maxTilesPerTick: 2) remains the sole dirty-tile rebuilder.
                Assert.Null(client.DebugInboundLatestDropFilter);
                var idleInput = new PlayerInput(
                    Throttle: 0f,
                    Steer: 0f,
                    AimWorldX: local.X,
                    AimWorldZ: local.Z + 50f,
                    Fire: false,
                    InteractPickup: false,
                    Brake: true);

                int prevActualRebuilds = tileSync.DirtyTileRebuildCount;
                int ticksWithFlush = 0;
                int totalFlushed = 0;
                int totalActualRebuilds = 0;
                for (int tick = 0; tick < 60; tick++)
                {
                    nowMs += 16;
                    host.StepOnce(nowMs);
                    client.PumpNetwork(nowMs);
                    client.SubmitLocalInput(idleInput, isPhysicsTick: true);
                    Assert.False(client.IsCorePvsStale,
                        $"CorePvs unexpectedly went stale on fracture drain tick {tick}");

                    int actualRebuilds = tileSync.DirtyTileRebuildCount - prevActualRebuilds;
                    prevActualRebuilds = tileSync.DirtyTileRebuildCount;
                    int flushed = client.LastPredictionTileFlushCount;

                    Assert.True(actualRebuilds <= 2,
                        $"Tick {tick} actually rebuilt {actualRebuilds} dirty tiles (cap is 2; reported={flushed})");
                    Assert.True(flushed <= 2,
                        $"Tick {tick} reported {flushed} flushed dirty prediction tiles (cap is 2)");
                    Assert.Equal(flushed, actualRebuilds);

                    if (flushed > 0) ticksWithFlush++;
                    totalFlushed += flushed;
                    totalActualRebuilds += actualRebuilds;
                    Thread.Sleep(2);
                }

                Assert.True(totalActualRebuilds >= 10,
                    $"Expected 9 craters + building/street fractures to rebuild >=10 dirty tiles, rebuilt {totalActualRebuilds}");
                Assert.Equal(totalActualRebuilds, totalFlushed);
                Assert.True(ticksWithFlush >= 5,
                    $"Expected dirty tiles to drain across >=5 ticks due to 2-tile cap, drained in {ticksWithFlush} tick(s)");
                Assert.Equal(0, client.LastPredictionTileFlushCount);

                // Trigger RepairArenaScars under live CorePvs + SubmitLocalInput and verify the 2-tile cap
                // still holds and converges across ticks without any Sync*Window bypass.
                host.RepairArenaScars();
                int repairTicksWithFlush = 0;
                int repairTotalFlushed = 0;
                int repairTotalActual = 0;
                for (int tick = 0; tick < 60; tick++)
                {
                    nowMs += 16;
                    host.StepOnce(nowMs);
                    client.PumpNetwork(nowMs);
                    client.SubmitLocalInput(idleInput, isPhysicsTick: true);
                    Assert.False(client.IsCorePvsStale,
                        $"CorePvs unexpectedly went stale on repair drain tick {tick}");

                    int actualRebuilds = tileSync.DirtyTileRebuildCount - prevActualRebuilds;
                    prevActualRebuilds = tileSync.DirtyTileRebuildCount;
                    int flushed = client.LastPredictionTileFlushCount;

                    Assert.True(actualRebuilds <= 2,
                        $"Repair tick {tick} actually rebuilt {actualRebuilds} dirty tiles (cap is 2; reported={flushed})");
                    Assert.True(flushed <= 2,
                        $"Repair tick {tick} reported {flushed} flushed dirty prediction tiles (cap is 2)");
                    Assert.Equal(flushed, actualRebuilds);

                    if (flushed > 0) repairTicksWithFlush++;
                    repairTotalFlushed += flushed;
                    repairTotalActual += actualRebuilds;
                    Thread.Sleep(2);
                }

                Assert.True(repairTotalActual >= 10,
                    $"Expected RepairArenaScars to rebuild >=10 dirty tiles, rebuilt {repairTotalActual}");
                Assert.Equal(repairTotalActual, repairTotalFlushed);
                Assert.True(repairTicksWithFlush >= 5,
                    $"Expected RepairArenaScars dirty tiles to drain across >=5 ticks, drained in {repairTicksWithFlush} tick(s)");
                Assert.Equal(0, client.LastPredictionTileFlushCount);

                // Dispose must cancel background warm and leak 0 compiled cache handles.
                client.Dispose();
                Assert.Equal(0, tileSync.PredecodedBuildingCacheCount);
                Assert.Equal(0, tileSync.PredecodedStreetCacheCount);
                Assert.Equal(0, tileSync.PrecompiledHeightfieldCacheCount);
            }
            finally
            {
                client.Dispose();
            }
        }

        [Fact]
        public void ServerMatchHost_FlushScarLedgerIfDirty_OffloadsFileIoOffTickThread_AndPersistsOnResetAndDispose()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"rtd-cut36d-scars-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string scarPath = Path.Combine(tempDir, "desert-scars.cultcache");

            try
            {
                int tickThreadId = Environment.CurrentManagedThreadId;
                long nowMs = 3_000_000;

                using (var host = new ServerMatchHost(
                    IPAddress.Loopback,
                    port: 0,
                    seed: 42,
                    mapKind: ArenaMapKind.Desert,
                    autoRestartSec: 0,
                    startInLobby: true,
                    scarFilePath: scarPath,
                    persistScars: true))
                {
                    // Record a scar so ScarLedger.IsDirty becomes true.
                    host.Session.State.ApplyTerrainStamp(
                        new TerrainStampEvent { Kind = 0, X = 12f, Z = -8f, Radius = 4f, Depth = 1.0f },
                        recordInLedger: true);
                    Assert.True(host.Session.State.ScarLedger.IsDirty);

                    // Advance to tick 1800 to trigger periodic FlushScarLedgerIfDirty().
                    for (int i = 0; i < 1800; i++)
                    {
                        nowMs += 16;
                        host.StepOnce(nowMs);
                    }

                    // Tick thread cleared IsDirty immediately without blocking on synchronous I/O.
                    Assert.False(host.Session.State.ScarLedger.IsDirty);

                    // Wait for background worker to finish writing the snapshot to disk.
                    var deadline = DateTime.UtcNow.AddSeconds(5);
                    while (DateTime.UtcNow < deadline && (!File.Exists(scarPath) || host.DebugLastScarSaveThreadId == 0))
                    {
                        Thread.Sleep(10);
                    }

                    Assert.True(File.Exists(scarPath), "Background scar writer did not persist scar file");
                    Assert.NotEqual(0, host.DebugLastScarSaveThreadId);
                    Assert.NotEqual(tickThreadId, host.DebugLastScarSaveThreadId);

                    // Record a second scar and verify ResetMatch() flushes synchronously.
                    host.Session.State.ApplyTerrainStamp(
                        new TerrainStampEvent { Kind = 0, X = -25f, Z = 30f, Radius = 5f, Depth = 1.2f },
                        recordInLedger: true);
                    host.ResetMatch(seed: 42, mapKind: ArenaMapKind.Desert, startInLobby: true, repairScars: false);

                    var afterReset = ArenaScarLedgerStore.Load(scarPath, "desert:42");
                    Assert.NotNull(afterReset);
                    Assert.True(afterReset!.Terrain.Count >= 2,
                        $"Expected >=2 terrain stamps persisted after ResetMatch, found {afterReset.Terrain.Count}");

                    // Record a third scar and let Dispose() flush synchronously.
                    host.Session.State.ApplyTerrainStamp(
                        new TerrainStampEvent { Kind = 0, X = 40f, Z = 40f, Radius = 6f, Depth = 1.5f },
                        recordInLedger: true);
                }

                // Reload after Dispose() must preserve all three scars.
                var afterDispose = ArenaScarLedgerStore.Load(scarPath, "desert:42");
                Assert.NotNull(afterDispose);
                Assert.True(afterDispose!.Terrain.Count >= 3,
                    $"Expected >=3 terrain stamps persisted after Dispose, found {afterDispose.Terrain.Count}");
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
        public void ServerMatchHost_And_RemoteArenaSession_RejectMismatchedSionMapAssetHash()
        {
            long nowMs = 4_000_000;
            using var host = new ServerMatchHost(
                IPAddress.Loopback,
                port: 0,
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                autoRestartSec: 0,
                startInLobby: false);

            // 1. Server rejects JoinReqMsg with empty Sion MapAssetHash.
            using (var emptyClient = new RemoteArenaSession(
                new IPEndPoint(IPAddress.Loopback, host.BoundPort),
                expectedServerPeerId: host.LocalPeerId,
                callsign: "EmptyHash")
            {
                EnableBackgroundCollisionWarm = false,
                DebugSionAssetFingerprintOverride = string.Empty
            })
            {
                for (int i = 0; i < 80 && emptyClient.ConnectionStatus.LastError is null && !emptyClient.IsJoined; i++)
                {
                    nowMs += 16;
                    host.StepOnce(nowMs);
                    emptyClient.PumpNetwork(nowMs);
                    Thread.Sleep(2);
                }
                Assert.False(emptyClient.IsJoined);
                Assert.NotNull(emptyClient.ConnectionStatus.LastError);
                Assert.Contains("Sion map asset mismatch", emptyClient.ConnectionStatus.LastError!, StringComparison.OrdinalIgnoreCase);
            }

            // 2. Server rejects JoinReqMsg with mismatched Sion MapAssetHash.
            using (var badClient = new RemoteArenaSession(
                new IPEndPoint(IPAddress.Loopback, host.BoundPort),
                expectedServerPeerId: host.LocalPeerId,
                callsign: "BadHash")
            {
                EnableBackgroundCollisionWarm = false,
                DebugSionAssetFingerprintOverride = "sion:stale-wrong-hash"
            })
            {
                for (int i = 0; i < 80 && badClient.ConnectionStatus.LastError is null && !badClient.IsJoined; i++)
                {
                    nowMs += 16;
                    host.StepOnce(nowMs);
                    badClient.PumpNetwork(nowMs);
                    Thread.Sleep(2);
                }
                Assert.False(badClient.IsJoined);
                Assert.NotNull(badClient.ConnectionStatus.LastError);
                Assert.Contains("Sion map asset mismatch", badClient.ConnectionStatus.LastError!, StringComparison.OrdinalIgnoreCase);
            }

            // 3. RemoteArenaSession disconnects cleanly before joining when InitialMatchStateDto carries
            //    a stale/empty Sion MapAssetHash.
            string realHash = SionMapLoader.Load().AssetFingerprint;
            int serverFpCallCount = 0;
            host.DebugSionAssetFingerprintOverride = () =>
            {
                // First call is HandleJoin (accepts client's valid hash); second call is BuildInitialMatchStateDto (returns empty/stale).
                return Interlocked.Increment(ref serverFpCallCount) == 1 ? realHash : string.Empty;
            };

            using (var clientRejectingBadServer = new RemoteArenaSession(
                new IPEndPoint(IPAddress.Loopback, host.BoundPort),
                expectedServerPeerId: host.LocalPeerId,
                callsign: "ClientGuard")
            {
                EnableBackgroundCollisionWarm = false
            })
            {
                for (int i = 0; i < 80 && clientRejectingBadServer.ConnectionStatus.LastError is null && !clientRejectingBadServer.IsJoined; i++)
                {
                    nowMs += 16;
                    host.StepOnce(nowMs);
                    clientRejectingBadServer.PumpNetwork(nowMs);
                    Thread.Sleep(2);
                }
                Assert.False(clientRejectingBadServer.IsJoined);
                Assert.NotNull(clientRejectingBadServer.ConnectionStatus.LastError);
                Assert.Contains("Sion map asset mismatch", clientRejectingBadServer.ConnectionStatus.LastError!, StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
