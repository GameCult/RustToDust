using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using RustToDust.Core;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    [CollectionDefinition("SionPerfSerial", DisableParallelization = true)]
    public sealed class SionPerfSerialCollection
    {
    }

    [Collection("SionPerfSerial")]
    public sealed class Cut63AsyncDestructionStressTests
    {
        private readonly ITestOutputHelper _output;

        public Cut63AsyncDestructionStressTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void SingleTickMassDestruction_12BuildingsTreesFloodlightsCraters_ZeroHitchAndConvergesWithin30Ticks()
        {
            SionCityCatalog.PrewarmSionSimulationJit();

            using var session = new ArenaSession(
                seed: 2063,
                mapKind: ArenaMapKind.Sion,
                slot0Human: true,
                skipInitialDrop: true,
                enableBackgroundCollisionWarm: true);

            // Let initial resident tiles and background intact-tile prefetcher settle, and warm 1 destruction
            // cycle so one-time Tier-0/Tier-1 JIT of async capture paths is excluded from steady-state measurements.
            for (int t = 0; t < 45; t++)
            {
                if (t == 20 && session.State.SionCity is { } warmCity && warmCity.Catalog.Buildings.Count > 0)
                {
                    var wb = warmCity.Catalog.Buildings[^1];
                    var wp = new Vector3(0.5f * (wb.BoundsMin.X + wb.BoundsMax.X), wb.GroundY + 2f, 0.5f * (wb.BoundsMin.Z + wb.BoundsMax.Z));
                    warmCity.ApplyBlastDamage(wp, 8f, 1200f, terrain: session.State.Terrain);
                    session.State.Terrain.StampCrater(session.State.Contenders[0].X + 12f, session.State.Contenders[0].Z + 12f, 3f, 0.5f);
                }
                session.Step();
                if (t < 30)
                {
                    Thread.Sleep(10);
                }
            }

            var state = session.State;
            var city = state.SionCity!;
            var catalog = city.Catalog;
            const int grid = SionCityCatalog.TileGrid;

            // Gather 12+ buildings in activated tiles (falling back to nearest buildings if fewer are activated).
            var targetBuildings = new List<CgaBuildingMeta>(16);
            var anchor = new Vector3(state.Contenders[0].X, state.Contenders[0].Y, state.Contenders[0].Z);
            var candidates = new List<(float DistSq, CgaBuildingMeta Meta)>(catalog.Buildings.Count);
            foreach (var b in catalog.Buildings)
            {
                if (b.ZoneCount == 0) continue;
                float cx = 0.5f * (b.BoundsMin.X + b.BoundsMax.X);
                float cz = 0.5f * (b.BoundsMin.Z + b.BoundsMax.Z);
                float dx = cx - anchor.X;
                float dz = cz - anchor.Z;
                candidates.Add((dx * dx + dz * dz, b));
            }
            candidates.Sort((a, b) => a.DistSq.CompareTo(b.DistSq));

            for (int i = 0; i < candidates.Count && targetBuildings.Count < 16; i++)
            {
                var b = candidates[i].Meta;
                int tIdx = b.Tz * grid + b.Tx;
                if (session.TileSync.IsBuildingTileActivated(tIdx))
                {
                    targetBuildings.Add(b);
                }
            }
            for (int i = 0; i < candidates.Count && targetBuildings.Count < 14; i++)
            {
                var b = candidates[i].Meta;
                if (!targetBuildings.Contains(b))
                {
                    targetBuildings.Add(b);
                }
            }

            Assert.True(targetBuildings.Count >= 12, $"Expected >= 12 target buildings, found {targetBuildings.Count}");

            int navVersionBefore = state.Nav.Version;
            int collapsedBuildings = 0;
            int cratersStamped = 0;

            // Detonate ordnance in a single tick: collapse 12+ buildings + stamp terrain craters.
            for (int i = 0; i < targetBuildings.Count; i++)
            {
                var b = targetBuildings[i];
                var center = new Vector3(
                    0.5f * (b.BoundsMin.X + b.BoundsMax.X),
                    b.GroundY + 2.0f,
                    0.5f * (b.BoundsMin.Z + b.BoundsMax.Z));
                city.ApplyBlastDamage(center, 16f, 2500f, terrain: state.Terrain);
                if (city.GetCollapsedMask(b.BuildingId) != 0UL)
                {
                    collapsedBuildings++;
                }

                if (i < 6)
                {
                    state.Terrain.StampCrater(center.X, center.Z, radius: 5.5f, depth: 1.4f);
                    cratersStamped++;
                }
            }

            // Snap adjacent trees in the same tick.
            int snappedTrees = 0;
            if (state.SionTrees is { } trees && trees.Catalog.Count > 0)
            {
                var allTrees = trees.Catalog.AsSpan();
                for (int i = 0; i < allTrees.Length && snappedTrees < 12; i++)
                {
                    ref readonly var t = ref allTrees[i];
                    if (t.TrunkRadiusM >= SionTreeDestructionState.MinColliderTrunkRadiusM &&
                        session.TileSync.IsTreeTileActivated(t.TileIndex) &&
                        trees.SetState(t.TreeId, SionTreeState.Snapped))
                    {
                        snappedTrees++;
                    }
                }
            }

            // Collapse adjacent floodlights in the same tick.
            int collapsedFloodlights = 0;
            if (state.SionFloodlights is { } floodlights && floodlights.Catalog.Count > 0)
            {
                var allTowers = floodlights.Catalog.AsSpan();
                for (int i = 0; i < allTowers.Length && collapsedFloodlights < 3; i++)
                {
                    ref readonly var fl = ref allTowers[i];
                    if (floodlights.SetState(fl.TowerId, FloodlightState.Collapsed, fl.AimYaw))
                    {
                        collapsedFloodlights++;
                    }
                }
            }

            Assert.True(collapsedBuildings >= 12, $"Expected >= 12 buildings collapsed, got {collapsedBuildings}");
            Assert.True(cratersStamped >= 4, $"Expected >= 4 terrain craters, got {cratersStamped}");
            Assert.True(collapsedFloodlights >= 1, $"Expected >= 1 floodlight collapsed, got {collapsedFloodlights}");

            const int totalTicks = 60;
            var physicsStepMs = new double[totalTicks];
            var totalStepMs = new double[totalTicks];
            double maxNavMs = 0.0;
            int worstTick = -1;
            double worstNav = 0, worstAi = 0, worstDrive = 0, worstWorld = 0, worstWeapons = 0;
            int convergedTick = -1;
            double toMs = 1000.0 / Stopwatch.Frequency;
            bool prevPerf = ArenaSession.PerfEnabled;
            ArenaSession.PerfEnabled = true;

            try
            {
                for (int tick = 0; tick < totalTicks; tick++)
                {
                    double pNav0 = ArenaSession.PerfNavMs;
                    double pAi0 = ArenaSession.PerfAiMs;
                    double pDrive0 = ArenaSession.PerfDriveMs;
                    double pWorld0 = ArenaSession.PerfWorldMs;
                    double pWeap0 = ArenaSession.PerfWeaponsMs;

                    long t0 = Stopwatch.GetTimestamp();
                    session.Step();
                    double stepMs = (Stopwatch.GetTimestamp() - t0) * toMs;
                    totalStepMs[tick] = stepMs;

                    double dNav = ArenaSession.PerfNavMs - pNav0;
                    double dAi = ArenaSession.PerfAiMs - pAi0;
                    double dDrive = ArenaSession.PerfDriveMs - pDrive0;
                    double dWorld = ArenaSession.PerfWorldMs - pWorld0;
                    double dWeap = ArenaSession.PerfWeaponsMs - pWeap0;
                    // Physics + tile sync + nav step time
                    physicsStepMs[tick] = dNav + dDrive + dWorld;
                    if (dNav > maxNavMs)
                    {
                        maxNavMs = dNav;
                    }
                    if (worstTick < 0 || stepMs > totalStepMs[worstTick])
                    {
                        worstTick = tick;
                        worstNav = dNav;
                        worstAi = dAi;
                        worstDrive = dDrive;
                        worstWorld = dWorld;
                        worstWeapons = dWeap;
                    }

                    bool navConverged = state.Nav.Version > navVersionBefore && !state.Nav.IsAsyncRefreshInFlight;
                    bool tilesConverged = session.TileSync.CountPendingDirtyTiles() == 0 && !HasAnyUnsyncedActivatedTiles(session);
                    if (convergedTick < 0 && tick >= Box3DPhysicsTileSync.DirtyBuildingSwapLagTicks && navConverged && tilesConverged)
                    {
                        convergedTick = tick;
                    }

                    // Pace faster than 60 Hz (8 ms/tick) so background workers run concurrently without stalling Step().
                    Thread.Sleep(8);
                }
            }
            finally
            {
                ArenaSession.PerfEnabled = prevPerf;
            }

            var sorted = (double[])physicsStepMs.Clone();
            Array.Sort(sorted);
            double maxMs = sorted[^1];
            double p99Ms = sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(sorted.Length * 0.99) - 1)];
            double p95Ms = sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(sorted.Length * 0.95) - 1)];
            double sum = 0.0;
            for (int i = 0; i < sorted.Length; i++) sum += sorted[i];
            double avgMs = sum / sorted.Length;

            _output.WriteLine(
                $"Cut63AsyncMassDestruction: collapsedBldgs={collapsedBuildings}, snappedTrees={snappedTrees}, " +
                $"collapsedFloodlights={collapsedFloodlights}, craters={cratersStamped}, " +
                $"maxPhysicsStepMs={maxMs:F3} ms, p99Ms={p99Ms:F3} ms, p95Ms={p95Ms:F3} ms, avgMs={avgMs:F3} ms, " +
                $"maxNavMs={maxNavMs:F3} ms, worstTick={worstTick} (total={totalStepMs[worstTick]:F3} ms: nav={worstNav:F3}, ai={worstAi:F3}, drive={worstDrive:F3}, world={worstWorld:F3}, weap={worstWeapons:F3}), " +
                $"navVer={navVersionBefore}->{state.Nav.Version}, " +
                $"convergedTick={convergedTick}, asyncBldgHits={session.TileSync.PendingDirtyBuildingAsyncHits}, " +
                $"asyncHfHits={session.TileSync.PendingDirtyHeightfieldAsyncHits}");

            Assert.True(maxMs < 8.0, $"Expected max_physics_step_ms < 8.0 ms, got {maxMs:F3} ms (p99={p99Ms:F3} ms, maxNav={maxNavMs:F3} ms)");
            Assert.True(state.Nav.Version > navVersionBefore, $"Expected NavField.Version to advance past {navVersionBefore}, got {state.Nav.Version}");
            Assert.True(convergedTick >= 0 && convergedTick <= 30, $"Expected physics tiles + NavField to converge within <= 30 ticks, got convergedTick={convergedTick}");
        }

        [Fact]
        public void DeterministicSyncMode_MassDestruction_MatchesBitForBitAcrossRuns()
        {
            using var sessionA = new ArenaSession(
                seed: 2064,
                mapKind: ArenaMapKind.Sion,
                slot0Human: true,
                skipInitialDrop: true,
                enableBackgroundCollisionWarm: false);

            using var sessionB = new ArenaSession(
                seed: 2064,
                mapKind: ArenaMapKind.Sion,
                slot0Human: true,
                skipInitialDrop: true,
                enableBackgroundCollisionWarm: false);

            for (int t = 0; t < 20; t++)
            {
                sessionA.Step();
                sessionB.Step();
            }

            var cat = sessionA.State.SionCity!.Catalog;
            int blasted = 0;
            for (int i = 0; i < cat.Buildings.Count && blasted < 4; i++)
            {
                var b = cat.Buildings[i];
                int tIdx = b.Tz * SionCityCatalog.TileGrid + b.Tx;
                if (b.ZoneCount == 0 || !sessionA.TileSync.IsBuildingTileActivated(tIdx)) continue;
                var pt = new Vector3(0.5f * (b.BoundsMin.X + b.BoundsMax.X), b.GroundY + 2f, 0.5f * (b.BoundsMin.Z + b.BoundsMax.Z));
                sessionA.State.SionCity!.ApplyBlastDamage(pt, 12f, 1500f, terrain: sessionA.State.Terrain);
                sessionB.State.SionCity!.ApplyBlastDamage(pt, 12f, 1500f, terrain: sessionB.State.Terrain);
                blasted++;
            }

            for (int t = 0; t < 15; t++)
            {
                sessionA.Step();
                sessionB.Step();
            }

            Assert.Equal(sessionA.State.Nav.Version, sessionB.State.Nav.Version);
            for (int i = 0; i < sessionA.State.Contenders.Count; i++)
            {
                var a = sessionA.State.Contenders[i];
                var b = sessionB.State.Contenders[i];
                Assert.Equal(BitConverter.SingleToInt32Bits(a.X), BitConverter.SingleToInt32Bits(b.X));
                Assert.Equal(BitConverter.SingleToInt32Bits(a.Y), BitConverter.SingleToInt32Bits(b.Y));
                Assert.Equal(BitConverter.SingleToInt32Bits(a.Z), BitConverter.SingleToInt32Bits(b.Z));
                Assert.Equal(BitConverter.SingleToInt32Bits(a.Yaw), BitConverter.SingleToInt32Bits(b.Yaw));
            }
        }

        private static bool HasAnyUnsyncedActivatedTiles(ArenaSession session)
        {
            var state = session.State;
            if (session.TileSync.CountPendingDirtyTiles() > 0)
            {
                return true;
            }
            return !session.TileSync.AreAllActivatedTilesSynced(
                state.SionCity,
                state.SionTrees,
                state.SionFloodlights,
                state.SionMap?.Streets,
                state.Terrain);
        }
    }
}
