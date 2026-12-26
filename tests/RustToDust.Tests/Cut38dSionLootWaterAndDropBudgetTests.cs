using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Threading;
using RustToDust.Core;
using RustToDust.Core.Audio;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class Cut38dSionLootWaterAndDropBudgetTests
    {
        private static void PumpUntilJoined(ServerMatchHost host, RemoteArenaSession client, ref long nowMs)
        {
            for (int i = 0; i < 400 && !client.IsJoined; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                Thread.Sleep(2);
            }
        }

        [Fact]
        public void SionWave0_Spawns60Drops_AndHasNoSlot0ClusterBiasAcrossSeeds()
        {
            int[] seeds =
            {
                1, 7, 12, 42, 77, 99, 137, 256,
                512, 777, 999, 1337, 2026, 4096, 9001, -17
            };

            double slot0NearestSum = 0.0;
            double otherNearestSum = 0.0;
            int slot0Count60 = 0;
            int otherCount60 = 0;
            int otherSamples = 0;

            foreach (int seed in seeds)
            {
                var stateA = new MatchState(seed: seed, mapKind: ArenaMapKind.Sion, skipInitialDrop: true);
                var stateB = new MatchState(seed: seed, mapKind: ArenaMapKind.Sion, skipInitialDrop: true);

                Assert.Equal(60, stateA.GroundDrops.Count);
                Assert.Equal(60, stateB.GroundDrops.Count);
                Assert.Equal(10, stateA.GroundDrops.Count(d => d.Chassis is not null));
                Assert.Single(stateA.GroundDrops, d => d.Chassis is not null && string.Equals(d.Chassis.Id, Catalog.Kestrel.Id, StringComparison.Ordinal));
                Assert.Equal(36, stateA.GroundDrops.Count(d => d.Module is not null));
                Assert.Equal(14, stateA.GroundDrops.Count(d => d.RepairKind == FieldRepairKind.SlowPatch));

                for (int i = 0; i < stateA.GroundDrops.Count; i++)
                {
                    Assert.Equal(stateA.GroundDrops[i].X, stateB.GroundDrops[i].X);
                    Assert.Equal(stateA.GroundDrops[i].Z, stateB.GroundDrops[i].Z);
                    Assert.Equal(stateA.GroundDrops[i].Chassis?.Id, stateB.GroundDrops[i].Chassis?.Id);
                    Assert.Equal(stateA.GroundDrops[i].Module?.Id, stateB.GroundDrops[i].Module?.Id);
                    Assert.Equal(stateA.GroundDrops[i].RepairKind, stateB.GroundDrops[i].RepairKind);
                }

                for (int cIdx = 0; cIdx < stateA.Contenders.Count; cIdx++)
                {
                    var c = stateA.Contenders[cIdx];
                    float minDist = float.MaxValue;
                    int within60 = 0;
                    for (int dIdx = 0; dIdx < stateA.GroundDrops.Count; dIdx++)
                    {
                        var drop = stateA.GroundDrops[dIdx];
                        float dx = drop.X - c.X;
                        float dz = drop.Z - c.Z;
                        float dist = MathF.Sqrt(dx * dx + dz * dz);
                        if (dist < minDist) minDist = dist;
                        if (dist <= 60f) within60++;
                    }

                    if (cIdx == 0)
                    {
                        slot0NearestSum += minDist;
                        slot0Count60 += within60;
                    }
                    else
                    {
                        otherNearestSum += minDist;
                        otherCount60 += within60;
                        otherSamples++;
                    }
                }
            }

            double slot0MeanNearest = slot0NearestSum / seeds.Length;
            double otherMeanNearest = otherNearestSum / otherSamples;
            double slot0MeanWithin60 = (double)slot0Count60 / seeds.Length;
            double otherMeanWithin60 = (double)otherCount60 / otherSamples;

            // Old bias pinned 4 drops <= 48m of Contenders[0], making Slot 0 mean nearest ~22m and within-60m == 4.0.
            Assert.True(slot0MeanNearest > 48.0,
                $"Expected zero Slot 0 cluster bias across {seeds.Length} seeds; got mean nearest {slot0MeanNearest:F1}m (others {otherMeanNearest:F1}m)");
            Assert.True(Math.Abs(slot0MeanNearest - otherMeanNearest) < 65.0,
                $"Expected Slot 0 mean nearest ({slot0MeanNearest:F1}m) comparable to others ({otherMeanNearest:F1}m)");
            Assert.True(slot0MeanWithin60 < 2.5 && Math.Abs(slot0MeanWithin60 - otherMeanWithin60) < 1.5,
                $"Expected Slot 0 within-60m mean ({slot0MeanWithin60:F2}) comparable to others ({otherMeanWithin60:F2})");
        }

        [Fact]
        public void SionWater_AppliesDragAndFasterCooling_WhenWading_AndNotOnBridgeOrVtol()
        {
            using var waterSession = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            using var drySession = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);

            var sion = waterSession.State.SionMap!;
            Assert.NotNull(sion);

            // Verified La Sionne water cell (94.1, 39.4) and open dry square near (-40, 220)
            const float waterX = 94.1f;
            const float waterZ = 39.4f;
            Assert.True(sion.IsWaterAt(waterX, waterZ));

            float dryX = -40f;
            float dryZ = 220f;
            (dryX, dryZ) = drySession.State.FindClearDropPoint(dryX, dryZ, pad: 4f);
            Assert.False(sion.IsWaterAt(dryX, dryZ, padMeters: 12f));

            // 1. Grounded Wheeled chassis wading drag + climb-out + 1.85x cooling vs dry land
            var waterC = waterSession.State.Contenders[0];
            var dryC = drySession.State.Contenders[0];
            Assert.Equal(MobilityKind.Wheeled, waterC.Grid.Spec.Mobility);

            // Drive along La Sionne canal bed from (94.1, 39.4) toward (113.5, 54.8) so we wade down-canal instead of hitting the bank wall
            float canalYaw = MathF.Atan2(113.5f - waterX, 54.8f - waterZ);
            float aimSin = MathF.Sin(canalYaw);
            float aimCos = MathF.Cos(canalYaw);

            waterSession.SetContenderPose(0, waterX, waterZ, yaw: canalYaw);
            drySession.SetContenderPose(0, dryX, dryZ, yaw: canalYaw);
            for (int t = 0; t < 30; t++)
            {
                waterSession.SetHumanInput(0, new PlayerInput(0f, 0f, waterX + aimSin * 40f, waterZ + aimCos * 40f, false, false, true));
                waterSession.Step();
                drySession.SetHumanInput(0, new PlayerInput(0f, 0f, dryX + aimSin * 40f, dryZ + aimCos * 40f, false, false, true));
                drySession.Step();
            }

            Assert.True(waterSession.State.IsContenderWadingInWater(waterC),
                $"Expected contender at La Sionne ({waterC.X:F1}, {waterC.Y:F2}, {waterC.Z:F1}) to be wading");
            Assert.False(drySession.State.IsContenderWadingInWater(dryC));

            // Inject identical heat into both chassis grids and measure cooling over 90 ticks
            waterC.Grid.InjectHardpointHeat(waterC.Grid.Spec.Hardpoints[0], 5000f);
            dryC.Grid.InjectHardpointHeat(dryC.Grid.Spec.Hardpoints[0], 5000f);
            waterC.Grid.StepHeat(0f); // snapshot no-op check
            float waterStartAvgT = AverageActiveTemp(waterC.Grid);
            float dryStartAvgT = AverageActiveTemp(dryC.Grid);
            Assert.Equal(dryStartAvgT, waterStartAvgT, precision: 3);

            for (int t = 0; t < 90; t++)
            {
                waterSession.SetHumanInput(0, new PlayerInput(1f, 0f, waterC.X + aimSin * 80f, waterC.Z + aimCos * 80f, false, false, false));
                waterSession.Step();
                drySession.SetHumanInput(0, new PlayerInput(1f, 0f, dryC.X + aimSin * 80f, dryC.Z + aimCos * 80f, false, false, false));
                drySession.Step();
            }

            float waterEndAvgT = AverageActiveTemp(waterC.Grid);
            float dryEndAvgT = AverageActiveTemp(dryC.Grid);
            Assert.True(waterEndAvgT < dryEndAvgT - 2.0f,
                $"Expected water wading to cool chassis faster (water={waterEndAvgT:F2}C vs dry={dryEndAvgT:F2}C)");

            // Verify grounded wading speed is noticeably slower than dry land AND vehicle does not get stuck
            float waterDistMoved = MathF.Sqrt((waterC.X - waterX) * (waterC.X - waterX) + (waterC.Z - waterZ) * (waterC.Z - waterZ));
            float dryDistMoved = MathF.Sqrt((dryC.X - dryX) * (dryC.X - dryX) + (dryC.Z - dryZ) * (dryC.Z - dryZ));
            Assert.True(waterDistMoved > 2.5f,
                $"Expected wheeled vehicle in water to keep accelerating and exit without getting stuck, moved {waterDistMoved:F2}m");
            Assert.True(waterC.Speed < dryC.Speed * 0.85f || waterDistMoved < dryDistMoved * 0.88f,
                $"Expected water wading drag to reduce speed (waterSpeed={waterC.Speed:F2}, drySpeed={dryC.Speed:F2}; waterDist={waterDistMoved:F2}, dryDist={dryDistMoved:F2})");

            // 2. Hovering Hornet VTOL over exact same water XZ must NOT trigger wading
            float terrainAtWater = waterSession.State.Terrain.SampleHeight(waterX, waterZ);
            float vtolCenterY = terrainAtWater + MatchRules.GetRideHeight(Catalog.Hornet) + 0.10f;
            Assert.True(Catalog.Hornet.IsVtol);
            Assert.False(MatchState.IsPointWadingInWater(
                sion, waterSession.State.Terrain, Catalog.Hornet,
                waterX, vtolCenterY, waterZ, isGroundedActive: true));

            // 3. Grounded Mule (Wheeled) on elevated Sion bridge deck over water must NOT trigger wading
            (float bx, float bz)[] bridgeCandidates = { (-33.6f, -48.6f), (-48.1f, -53.0f), (396.9f, 250.5f), (1.4f, -29.3f) };
            bool testedBridgeOverWater = false;
            foreach (var (bx, bz) in bridgeCandidates)
            {
                float bBedY = waterSession.State.Terrain.IsTinMode &&
                              sion.Ground.TrySampleGroundLowest(bx, bz, out float lowY, out _, 0.25f)
                    ? lowY
                    : waterSession.State.Terrain.SampleHeight(bx, bz);
                float bDeckY = waterSession.State.Terrain.IsTinMode
                    ? waterSession.State.Terrain.SampleHeight(bx, bz)
                    : sion.Streets.SampleStreetMaxY(bx, bz);
                if (sion.IsWaterAt(bx, bz) && float.IsFinite(bDeckY) && bDeckY > bBedY + 0.25f)
                {
                    float deckCenterY = bDeckY + MatchRules.GetRideHeight(Catalog.Mule);
                    Assert.False(MatchState.IsPointWadingInWater(
                        sion, waterSession.State.Terrain, Catalog.Mule,
                        bx, deckCenterY, bz, isGroundedActive: true),
                        $"Bridge deck at ({bx:F1}, {bz:F1}) deckY={bDeckY:F2} bedY={bBedY:F2} should not count as wading");
                    testedBridgeOverWater = true;
                }
            }
            Assert.True(testedBridgeOverWater, "Expected at least one La Sionne bridge deck directly over water alpha mask");

            // 4. Procedural audio bank / PcmSynth includes deterministic water_splash clip (zero assets)
            var clips = PcmSynth.SynthesizeAll(wetMixMode: true);
            Assert.True(clips.ContainsKey("water_splash"), "Expected PcmSynth to synthesize 'water_splash'");
            Assert.False(clips["water_splash"].IsLoop);
            Assert.True(clips["water_splash"].Samples.Length > 1000);
        }

        [Fact]
        public void RemoteQueryLocalDropSurface_RespectsFlushBudget_OnDirtyResidentAndColdRemoteTiles()
        {
            long nowMs = 3_000_000;
            using var host = new ServerMatchHost(
                IPAddress.Loopback,
                port: 0,
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                autoRestartSec: 0,
                startInLobby: false);
            using var client = new RemoteArenaSession(
                new IPEndPoint(IPAddress.Loopback, host.BoundPort),
                expectedServerPeerId: host.LocalPeerId,
                callsign: "DropBudgetTest")
            {
                EnableBackgroundCollisionWarm = true
            };

            PumpUntilJoined(host, client, ref nowMs);
            Assert.True(client.IsJoined, $"Client failed to join Sion: {client.ConnectionStatus.LastError}");
            Assert.NotNull(client.ViewState.SionCity);

            var tileSync = client.PredictionTileSync;
            var local = client.LocalContender;
            const int grid = SionCityCatalog.TileGrid;
            const float tileSize = SionCityCatalog.TileSizeMeters;
            const float half = grid * tileSize * 0.5f;
            int localTx = Math.Clamp((int)MathF.Floor((local.X + half) / tileSize), 0, grid - 1);
            int localTz = Math.Clamp((int)MathF.Floor((local.Z + half) / tileSize), 0, grid - 1);

            // Wait briefly for local 3x3 resident window to settle before dirtying
            var settleInput = new PlayerInput(0f, 0f, local.X, local.Z + 40f, false, false, true);
            for (int t = 0; t < 15; t++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                client.SubmitLocalInput(settleInput, isPhysicsTick: true);
                client.BeginRenderFrame(ArenaSession.FixedDt, 0f);
                Thread.Sleep(2);
            }

            // (a) Dirty a resident local building tile + stamp craters (PROBE3 scenario)
            var hostCity = host.Session.State.SionCity!;
            var sink = (IOrdnanceTargetSink)host.Session;
            for (int bId = 0; bId < hostCity.Catalog.Buildings.Count; bId++)
            {
                var b = hostCity.Catalog.Buildings[bId];
                if (Math.Abs(b.Tx - localTx) <= 1 && Math.Abs(b.Tz - localTz) <= 1)
                {
                    var center = new Vector3((b.BoundsMin.X + b.BoundsMax.X) * 0.5f, b.GroundY + 3f, (b.BoundsMin.Z + b.BoundsMax.Z) * 0.5f);
                    sink.ApplySplashDamage(center, 20f, 5000f, 0f, WeaponVisualClass.Explosive, "test_breach", null, "Test", false, -1, 0UL);
                    break;
                }
            }
            sink.StampTerrainImpact(local.X, local.Z, craterRadius: 5f, craterDepth: 1.0f, scorchRadius: 6f);

            // (b) Launch multiple low remote pods (< 140m AGL) over unactivated cold building tiles outside 3x3 local window
            var coldTileCoords = new List<(float X, float Z)>();
            var usedColdTiles = new HashSet<int>();
            for (int bId = 0; bId < hostCity.Catalog.Buildings.Count && coldTileCoords.Count < 4; bId++)
            {
                var b = hostCity.Catalog.Buildings[bId];
                if (Math.Abs(b.Tx - localTx) >= 2 || Math.Abs(b.Tz - localTz) >= 2)
                {
                    int tileIdx = b.Tz * grid + b.Tx;
                    if (usedColdTiles.Add(tileIdx))
                    {
                        float bx = (b.BoundsMin.X + b.BoundsMax.X) * 0.5f;
                        float bz = (b.BoundsMin.Z + b.BoundsMax.Z) * 0.5f;
                        coldTileCoords.Add((bx, bz));
                    }
                }
            }
            Assert.True(coldTileCoords.Count >= 3, "Expected >= 3 cold remote building tiles outside local 3x3 window");

            foreach (var (px, pz) in coldTileCoords)
            {
                var pod = host.Session.State.OrbitalDrop.LaunchGearPod(
                    waveIndex: 1,
                    targetX: px,
                    targetZ: pz,
                    chassis: null,
                    module: Catalog.Autocannon,
                    surfaceQuery: host.Session.QueryDropSurface);
                float gY = host.Session.State.Terrain.SampleHeight(px, pz);
                pod.Y = gY + 95f;
                pod.LastAgl = 95f;
            }

            int baselineResidentBuildings = tileSync.ResidentBuildingTileCount;
            int prevRebuilds = tileSync.DirtyTileRebuildCount;

            for (int tick = 0; tick < 25; tick++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                client.SubmitLocalInput(settleInput, isPhysicsTick: true);

                int actualRebuilds = tileSync.DirtyTileRebuildCount - prevRebuilds;
                prevRebuilds = tileSync.DirtyTileRebuildCount;
                int flushed = client.LastPredictionTileFlushCount;

                Assert.True(actualRebuilds <= 2,
                    $"Tick {tick} (Pump+Input): actual dirty/cold tile rebuilds {actualRebuilds} exceeded 2-tile cap (flushed={flushed})");
                Assert.True(flushed <= 2,
                    $"Tick {tick} (Pump+Input): LastPredictionTileFlushCount={flushed} exceeded 2-tile cap");
                Assert.Equal(flushed, actualRebuilds);

                client.BeginRenderFrame(ArenaSession.FixedDt, 0f);
                int renderRebuilds = tileSync.DirtyTileRebuildCount - prevRebuilds;
                prevRebuilds = tileSync.DirtyTileRebuildCount;
                int renderFlushed = client.LastPredictionTileFlushCount;

                Assert.True(renderRebuilds <= 2,
                    $"Tick {tick} (RenderFrame): actual dirty/cold tile rebuilds {renderRebuilds} exceeded 2-tile cap (flushed={renderFlushed})");
                Assert.True(renderFlushed <= 2,
                    $"Tick {tick} (RenderFrame): LastPredictionTileFlushCount={renderFlushed} exceeded 2-tile cap");
                Assert.Equal(renderFlushed, renderRebuilds);

                Assert.True(tileSync.ResidentBuildingTileCount <= Math.Max(9, baselineResidentBuildings),
                    $"Tick {tick}: cold remote pods activated building tiles outside 3x3 local window (resident={tileSync.ResidentBuildingTileCount}, baseline={baselineResidentBuildings})");
                Thread.Sleep(2);
            }
        }

        private static float AverageActiveTemp(ChassisGrid grid)
        {
            float sum = 0f;
            int count = 0;
            var mask = grid.Spec.Mask;
            var temps = grid.Temperature.AsSpan();
            for (int i = 0; i < mask.Length; i++)
            {
                if (mask[i])
                {
                    sum += temps[i];
                    count++;
                }
            }
            return count > 0 ? sum / count : 0f;
        }
    }
}
