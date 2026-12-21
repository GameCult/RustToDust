using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using RustToDust.Core;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;
using Ymir.Box3D;

namespace RustToDust.Tests
{
    [Collection("SionPerfSerial")]
    public sealed class SionPhysicsAndDestructionBudgetTests
    {
        private readonly ITestOutputHelper _output;

        public SionPhysicsAndDestructionBudgetTests(ITestOutputHelper output)
        {
            _output = output;
        }
        [Fact]
        public async Task PredecodedIntactCache_ProducesBitIdenticalMeshAndDeterminism()
        {
            using var syncSession = new ArenaSession(
                seed: 1337,
                mapKind: ArenaMapKind.Sion,
                slot0Human: true,
                skipInitialDrop: true,
                enableBackgroundCollisionWarm: false);

            using var warmSession = new ArenaSession(
                seed: 1337,
                mapKind: ArenaMapKind.Sion,
                slot0Human: true,
                skipInitialDrop: true,
                enableBackgroundCollisionWarm: false);

            var p0 = syncSession.State.Contenders[0];
            await warmSession.TileSync.WarmIntactCollisionAsync(
                warmSession.State.Terrain,
                warmSession.State.SionCity!.Catalog,
                warmSession.State.SionMap!.Streets,
                new (float X, float Z)[] { (p0.X, p0.Z) },
                maxWorkers: 2);

            Assert.True(warmSession.TileSync.PredecodedBuildingCacheCount > 100,
                $"Expected predecoded building cache > 100 tiles, got {warmSession.TileSync.PredecodedBuildingCacheCount}");
            Assert.True(warmSession.TileSync.PredecodedStreetCacheCount > 50,
                $"Expected predecoded street cache > 50 tiles, got {warmSession.TileSync.PredecodedStreetCacheCount}");

            // Step 120 ticks with identical human input (move + turn + fire) so new tiles stream in during sim
            for (int tick = 0; tick < 120; tick++)
            {
                float aimX = syncSession.State.Contenders[0].X + MathF.Cos(tick * 0.04f) * 80f;
                float aimZ = syncSession.State.Contenders[0].Z + MathF.Sin(tick * 0.04f) * 80f;
                var input = new PlayerInput(
                    Throttle: 1.0f,
                    Steer: tick < 60 ? 0.15f : -0.25f,
                    AimWorldX: aimX,
                    AimWorldZ: aimZ,
                    Fire: (tick % 10) == 0,
                    InteractPickup: false,
                    Brake: false);
                syncSession.SetHumanInput(0, in input);
                warmSession.SetHumanInput(0, in input);
                syncSession.Step();
                warmSession.Step();
            }

            // Also explicitly activate an untouched far building & street tile on both worlds to verify cache-hit parity
            var cityCat = syncSession.State.SionCity!.Catalog;
            var streets = syncSession.State.SionMap!.Streets;
            int probeBldgTx = -1, probeBldgTz = -1;
            int probeStreetTx = -1, probeStreetTz = -1;
            for (int tz = 1; tz < SionCityCatalog.TileGrid - 1; tz++)
            {
                for (int tx = 1; tx < SionCityCatalog.TileGrid - 1; tx++)
                {
                    if (probeBldgTx < 0 &&
                        cityCat.GetBuildingIdsForTile(tx, tz).Count > 0 &&
                        !syncSession.TileSync.TryGetResidentBuildingHandle(tx, tz, out _))
                    {
                        probeBldgTx = tx;
                        probeBldgTz = tz;
                    }
                    if (probeStreetTx < 0 &&
                        streets.HasTileCollision(tx, tz) &&
                        !syncSession.TileSync.TryGetResidentBuildingHandle(tx, tz, out _))
                    {
                        probeStreetTx = tx;
                        probeStreetTz = tz;
                    }
                    if (probeBldgTx >= 0 && probeStreetTx >= 0) break;
                }
                if (probeBldgTx >= 0 && probeStreetTx >= 0) break;
            }
            Assert.True(probeBldgTx >= 0, "Expected an unactivated populated Sion building tile");
            Assert.True(probeStreetTx >= 0, "Expected an unactivated populated Sion street tile");

            bool syncBuiltB = syncSession.TileSync.EnsureBuildingTileResident(syncSession.World, syncSession.State.SionCity, probeBldgTx, probeBldgTz);
            bool warmBuiltB = warmSession.TileSync.EnsureBuildingTileResident(warmSession.World, warmSession.State.SionCity, probeBldgTx, probeBldgTz);
            Assert.Equal(syncBuiltB, warmBuiltB);

            bool syncBuiltS = syncSession.TileSync.EnsureStreetTileResident(syncSession.World, syncSession.State.SionMap!.Streets, probeStreetTx, probeStreetTz, syncSession.State.Terrain);
            bool warmBuiltS = warmSession.TileSync.EnsureStreetTileResident(warmSession.World, warmSession.State.SionMap!.Streets, probeStreetTx, probeStreetTz, warmSession.State.Terrain);
            Assert.Equal(syncBuiltS, warmBuiltS);

            Assert.Equal(0, syncSession.TileSync.PredecodedBuildingCacheHits);
            Assert.Equal(0, syncSession.TileSync.PredecodedStreetCacheHits);
            Assert.True(warmSession.TileSync.PredecodedBuildingCacheHits > 0,
                $"Expected warm session to hit predecoded building cache, got {warmSession.TileSync.PredecodedBuildingCacheHits}");
            Assert.True(warmSession.TileSync.PredecodedStreetCacheHits > 0,
                $"Expected warm session to hit predecoded street cache, got {warmSession.TileSync.PredecodedStreetCacheHits}");

            // Bit-identical residency and contender state
            Assert.Equal(syncSession.TileSync.ResidentBuildingTileCount, warmSession.TileSync.ResidentBuildingTileCount);
            Assert.Equal(syncSession.TileSync.ResidentStreetTileCount, warmSession.TileSync.ResidentStreetTileCount);
            Assert.Equal(syncSession.State.Contenders.Count, warmSession.State.Contenders.Count);
            for (int i = 0; i < syncSession.State.Contenders.Count; i++)
            {
                var a = syncSession.State.Contenders[i];
                var b = warmSession.State.Contenders[i];
                Assert.Equal(BitConverter.SingleToInt32Bits(a.X), BitConverter.SingleToInt32Bits(b.X));
                Assert.Equal(BitConverter.SingleToInt32Bits(a.Y), BitConverter.SingleToInt32Bits(b.Y));
                Assert.Equal(BitConverter.SingleToInt32Bits(a.Z), BitConverter.SingleToInt32Bits(b.Z));
                Assert.Equal(BitConverter.SingleToInt32Bits(a.Yaw), BitConverter.SingleToInt32Bits(b.Yaw));
                Assert.Equal(a.Alive, b.Alive);
            }

            // 16-ray sweep around contender 0 + probe building tile: bit-identical hit results
            var origin = new Vector3(syncSession.State.Contenders[0].X, syncSession.State.Contenders[0].Y + 3.0f, syncSession.State.Contenders[0].Z);
            for (int r = 0; r < 16; r++)
            {
                float ang = r * (MathF.Tau / 16f);
                var delta = new Vector3(MathF.Cos(ang) * 180f, -6f, MathF.Sin(ang) * 180f);
                Box3DSoaRayHit hitA = syncSession.CastWorldRayClosest(origin, delta);
                Box3DSoaRayHit hitB = warmSession.CastWorldRayClosest(origin, delta);
                Assert.Equal(hitA.Hit, hitB.Hit);
                if (hitA.Hit)
                {
                    Assert.Equal(hitA.StableId, hitB.StableId);
                    Assert.Equal(BitConverter.SingleToInt32Bits(hitA.Fraction), BitConverter.SingleToInt32Bits(hitB.Fraction));
                    Assert.Equal(BitConverter.SingleToInt32Bits(hitA.Point.X), BitConverter.SingleToInt32Bits(hitB.Point.X));
                    Assert.Equal(BitConverter.SingleToInt32Bits(hitA.Point.Y), BitConverter.SingleToInt32Bits(hitB.Point.Y));
                    Assert.Equal(BitConverter.SingleToInt32Bits(hitA.Point.Z), BitConverter.SingleToInt32Bits(hitB.Point.Z));
                    Assert.Equal(BitConverter.SingleToInt32Bits(hitA.Normal.X), BitConverter.SingleToInt32Bits(hitB.Normal.X));
                    Assert.Equal(BitConverter.SingleToInt32Bits(hitA.Normal.Y), BitConverter.SingleToInt32Bits(hitB.Normal.Y));
                    Assert.Equal(BitConverter.SingleToInt32Bits(hitA.Normal.Z), BitConverter.SingleToInt32Bits(hitB.Normal.Z));
                }
            }
        }

        [Fact]
        public void FlushDirtyBuildingTiles_HonorsBudgetPrioritizesNearestFocusAndTieBreaksDeterministically()
        {
            using var session = new ArenaSession(
                seed: 77,
                mapKind: ArenaMapKind.Sion,
                slot0Human: false,
                skipInitialDrop: true,
                enableBackgroundCollisionWarm: false);

            var city = session.State.SionCity!;
            var catalog = city.Catalog;
            const int grid = SionCityCatalog.TileGrid;
            const float tileSize = SionCityCatalog.TileSizeMeters;
            const float half = grid * tileSize * 0.5f;

            // Pick 6 populated building tiles spread across Sion, including 2 adjacent tiles (tx, tz) and (tx+1, tz)
            // so we can also test exact equidistant tie-break on their shared border.
            (int Tx, int Tz, ushort BldgId)? pairLow = null;
            (int Tx, int Tz, ushort BldgId)? pairHigh = null;
            for (int tz = 5; tz <= 10 && pairLow is null; tz++)
            {
                for (int tx = 5; tx <= 9; tx++)
                {
                    var idsA = catalog.GetBuildingIdsForTile(tx, tz);
                    var idsB = catalog.GetBuildingIdsForTile(tx + 1, tz);
                    if (idsA.Count > 0 && idsB.Count > 0)
                    {
                        pairLow = (tx, tz, (ushort)idsA[0]);
                        pairHigh = (tx + 1, tz, (ushort)idsB[0]);
                        break;
                    }
                }
            }
            Assert.NotNull(pairLow);
            Assert.NotNull(pairHigh);

            var chosen = new List<(int Tx, int Tz, ushort BldgId)> { pairLow!.Value, pairHigh!.Value };
            var chosenIdx = new HashSet<int>
            {
                pairLow.Value.Tz * grid + pairLow.Value.Tx,
                pairHigh.Value.Tz * grid + pairHigh.Value.Tx
            };
            // Add 4 more distant populated tiles
            for (int tz = 0; tz < grid && chosen.Count < 6; tz++)
            {
                for (int tx = 0; tx < grid && chosen.Count < 6; tx++)
                {
                    int idx = tz * grid + tx;
                    if (chosenIdx.Contains(idx)) continue;
                    var ids = catalog.GetBuildingIdsForTile(tx, tz);
                    if (ids.Count == 0) continue;
                    int dTile = Math.Abs(tx - pairLow.Value.Tx) + Math.Abs(tz - pairLow.Value.Tz);
                    if (dTile >= 3)
                    {
                        chosenIdx.Add(idx);
                        chosen.Add((tx, tz, (ushort)ids[0]));
                    }
                }
            }
            Assert.Equal(6, chosen.Count);

            // Activate all 6 tiles in physics world first
            foreach (var t in chosen)
            {
                session.TileSync.EnsureBuildingTileResident(session.World, city, t.Tx, t.Tz);
            }
            // Capture initial body handles so we can detect which exact tiles rebuilt on each flush!
            var handlesBefore = new Dictionary<int, Box3DSoaBodyHandle>();
            foreach (var t in chosen)
            {
                Assert.True(session.TileSync.TryGetResidentBuildingHandle(t.Tx, t.Tz, out var h));
                handlesBefore[t.Tz * grid + t.Tx] = h;
            }

            // Mark all 6 tiles dirty
            foreach (var t in chosen)
            {
                Assert.True(city.ApplyFractureState(t.BldgId, 1UL, 1UL));
            }

            // Place focus on the exact shared X border between pairLow (tx, tz) and pairHigh (tx+1, tz)
            // -> both have distSq == 0f! Deterministic tie-break MUST rebuild pairLow (lower idx) first under budget=1.
            float borderX = -half + (pairLow.Value.Tx + 1) * tileSize;
            float centerZ = -half + (pairLow.Value.Tz + 0.5f) * tileSize;
            ReadOnlySpan<(float X, float Z)> borderFocus = stackalloc (float, float)[] { (borderX, centerZ) };

            int lowIdx = pairLow.Value.Tz * grid + pairLow.Value.Tx;
            int highIdx = pairHigh.Value.Tz * grid + pairHigh.Value.Tx;

            int rebuiltTick1 = session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 1, borderFocus);
            Assert.Equal(1, rebuiltTick1);
            session.TileSync.TryGetResidentBuildingHandle(pairLow.Value.Tx, pairLow.Value.Tz, out var lowAfter1);
            session.TileSync.TryGetResidentBuildingHandle(pairHigh.Value.Tx, pairHigh.Value.Tz, out var highAfter1);
            Assert.NotEqual(handlesBefore[lowIdx], lowAfter1);
            Assert.Equal(handlesBefore[highIdx], highAfter1);

            // Tick 2 with budget=2: must rebuild pairHigh (remaining distSq == 0) + the single closest remaining distant tile
            int rebuiltTick2 = session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 2, borderFocus);
            Assert.Equal(2, rebuiltTick2);
            session.TileSync.TryGetResidentBuildingHandle(pairHigh.Value.Tx, pairHigh.Value.Tz, out var highAfter2);
            Assert.NotEqual(handlesBefore[highIdx], highAfter2);

            // Verify which 1 of the 4 distant tiles rebuilt on tick 2: must be the strictly closest one
            var distantOrdered = chosen.Skip(2)
                .Select(t =>
                {
                    float minX = -half + t.Tx * tileSize;
                    float maxX = minX + tileSize;
                    float minZ = -half + t.Tz * tileSize;
                    float maxZ = minZ + tileSize;
                    float dx = borderX < minX ? (minX - borderX) : (borderX > maxX ? (borderX - maxX) : 0f);
                    float dz = centerZ < minZ ? (minZ - centerZ) : (centerZ > maxZ ? (centerZ - maxZ) : 0f);
                    return (t.Tx, t.Tz, Idx: t.Tz * grid + t.Tx, DistSq: dx * dx + dz * dz);
                })
                .OrderBy(x => x.DistSq)
                .ThenBy(x => x.Idx)
                .ToList();

            session.TileSync.TryGetResidentBuildingHandle(distantOrdered[0].Tx, distantOrdered[0].Tz, out var nearestDistAfter2);
            session.TileSync.TryGetResidentBuildingHandle(distantOrdered[^1].Tx, distantOrdered[^1].Tz, out var farthestDistAfter2);
            Assert.NotEqual(handlesBefore[distantOrdered[0].Idx], nearestDistAfter2);
            Assert.Equal(handlesBefore[distantOrdered[^1].Idx], farthestDistAfter2);

            // Tick 3 (budget=2) and Tick 4 (budget=2): drains remaining 3 tiles cleanly, then 0
            Assert.Equal(2, session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 2, borderFocus));
            Assert.Equal(1, session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 2, borderFocus));
            Assert.Equal(0, session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 2, borderFocus));
        }

        [Fact]
        public void SionCityDestructionState_FlatCollapsedAndDecompArraysMatchDictionaries()
        {
            SionMapData sion = SionMapLoader.Load();
            SionCityCatalog catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);
            var state = new SionCityDestructionState(catalog);
            int bCount = catalog.Buildings.Count;
            Assert.True(bCount > 100);

            // 1. Clean baseline
            for (int i = 0; i < bCount; i++)
            {
                Assert.Equal(0UL, state.GetCollapsedMask((ushort)i));
                Assert.False(state.HasBuildingDecomposedCells((ushort)i));
            }

            // 2. Apply blast damage (both collapse + wall cell decomposition), explicit fracture state, and explicit wall cell mask
            var oldTownBldg = catalog.Buildings.First(b =>
                b.MicroZone == CgaMicroZone.OldTown &&
                b.ZoneCount >= 6 &&
                MathF.Abs(b.BoundsMin.X) < 350f &&
                MathF.Abs(b.BoundsMin.Z) < 350f);
            var hitPt = new Vector3(
                0.5f * (oldTownBldg.BoundsMin.X + oldTownBldg.BoundsMax.X),
                oldTownBldg.GroundY + 2.5f,
                0.5f * (oldTownBldg.BoundsMin.Z + oldTownBldg.BoundsMax.Z));
            var fracs = new List<BuildingFractureEvent>();
            var rubbles = new List<TerrainStampEvent>();
            var breaches = new List<WallBreachEvent>();
            for (int k = 0; k < 6; k++)
            {
                state.ApplyBlastDamage(hitPt, 14f, 650f, fracs, rubbles, terrain: null, outBreaches: breaches);
            }

            var fractureBldg = catalog.Buildings.First(b =>
                b.BuildingId != oldTownBldg.BuildingId && b.ZoneCount >= 4);
            Assert.True(state.ApplyFractureState(fractureBldg.BuildingId, 0b0011UL, 0b0111UL));

            var cellBldg = catalog.Buildings.First(b =>
                b.BuildingId != oldTownBldg.BuildingId &&
                b.BuildingId != fractureBldg.BuildingId &&
                b.ZoneCount >= 2);
            var syntheticKey = new WallCellKey(cellBldg.BuildingId, 0, 0, 1, 1, (byte)ConstructiveMemberKind.WallCell);
            Assert.True(state.ApplyWallCellMissingMask(syntheticKey, 0x0FUL, 0UL));

            // 3. Exhaustively verify flat arrays match authoritative dictionaries across ALL buildings
            var decomposedByBldg = new HashSet<ushort>(state.DecomposedWallCells.Keys.Select(k => k.BuildingId));
            Assert.True(state.DamagedBuildings.Count >= 2);
            Assert.True(decomposedByBldg.Contains(cellBldg.BuildingId));

            for (int i = 0; i < bCount; i++)
            {
                ushort id = (ushort)i;
                ulong expectedCollapsed = state.DamagedBuildings.TryGetValue(id, out var st) ? st.CollapsedMask : 0UL;
                Assert.Equal(expectedCollapsed, state.GetCollapsedMask(id));

                bool expectedDecomp = decomposedByBldg.Contains(id);
                Assert.Equal(expectedDecomp, state.HasBuildingDecomposedCells(id));
                Assert.Equal(expectedDecomp, state.GetDecomposedCellKeysForBuilding(id).Count > 0);
                if (!expectedDecomp)
                {
                    Assert.False(state.HasZoneDecomposedCells(id, 0));
                    Assert.False(state.HasSegmentDecomposedCells(id, 0, 0));
                }
            }
            Assert.True(state.HasZoneDecomposedCells(cellBldg.BuildingId, 0));

            // 4. Verify HasLocalRoofChangeSince ignores distant collapses and detects local ones
            int[] prevVers = new int[SionCityCatalog.TileCount];
            state.TileRenderVersions.AsSpan().CopyTo(prevVers);
            var farBldg = catalog.Buildings.First(b =>
                b.ZoneCount >= 2 &&
                state.GetCollapsedMask(b.BuildingId) == 0UL &&
                MathF.Sqrt(b.BoundsMin.X * b.BoundsMin.X + b.BoundsMin.Z * b.BoundsMin.Z) >= 700f);
            Assert.True(state.ApplyFractureState(farBldg.BuildingId, 1UL, 1UL));
            Assert.False(state.HasLocalRoofChangeSince(0f, 0f, 68f, prevVers));

            var nearBldg = catalog.Buildings.First(b =>
                b.ZoneCount >= 2 &&
                state.GetCollapsedMask(b.BuildingId) == 0UL &&
                MathF.Abs(b.BoundsMin.X) <= 50f &&
                MathF.Abs(b.BoundsMin.Z) <= 50f);
            Assert.True(state.ApplyFractureState(nearBldg.BuildingId, 1UL, 1UL));
            Assert.True(state.HasLocalRoofChangeSince(0f, 0f, 68f, prevVers));
            Assert.False(state.HasLocalRoofChangeSince(0f, 0f, 68f, prevVers));

            // 5. RepairAll clears flat arrays completely
            state.RepairAll();
            for (int i = 0; i < bCount; i++)
            {
                ushort id = (ushort)i;
                Assert.Equal(0UL, state.GetCollapsedMask(id));
                Assert.False(state.HasBuildingDecomposedCells(id));
            }
        }

        [Fact]
        public async Task EnsureFootprintSpatialIndex_ConcurrentColdInitHasZeroRaces()
        {
            string sionDir = SionMapLoader.LocateSionDirectory();
            // Fresh catalog instance with strictly cold (null) _footprintGrid
            SionCityCatalog coldCatalog = SionCityCatalog.Load(sionDir);
            Assert.NotNull(coldCatalog);

            var probes = new (float X, float Z)[200];
            for (int i = 0; i < probes.Length; i++)
            {
                float x = -450f + (i % 20) * 45f;
                float z = -450f + (i / 20) * 90f;
                probes[i] = (x, z);
            }

            const int threadCount = 8;
            using var barrier = new Barrier(threadCount);
            var results = new bool[threadCount][];
            var tasks = new Task[threadCount];

            for (int t = 0; t < threadCount; t++)
            {
                int slot = t;
                tasks[t] = Task.Run(() =>
                {
                    var local = new bool[probes.Length];
                    barrier.SignalAndWait();
                    for (int i = 0; i < probes.Length; i++)
                    {
                        local[i] = coldCatalog.IsInsideOrNearBuildingFootprintXz(probes[i].X, probes[i].Z, 2.0f);
                    }
                    results[slot] = local;
                });
            }

            await Task.WhenAll(tasks);

            // All 8 threads must agree bit-for-bit with each other and with a sequential reference call
            for (int i = 0; i < probes.Length; i++)
            {
                bool expected = coldCatalog.IsInsideOrNearBuildingFootprintXz(probes[i].X, probes[i].Z, 2.0f);
                for (int t = 0; t < threadCount; t++)
                {
                    Assert.Equal(expected, results[t][i]);
                }
            }
        }

        [Fact]
        public async Task WarmIntactCollisionAsync_ConcurrentDisposeStress_ZeroObjectDisposedOrUnobservedExceptions()
        {
            SionMapData sion = SionMapLoader.Load();
            SionCityCatalog catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);
            SionStreetCatalog streets = sion.Streets;

            int unobservedCount = 0;
            EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, e) =>
            {
                Interlocked.Increment(ref unobservedCount);
                e.SetObserved();
            };
            TaskScheduler.UnobservedTaskException += handler;
            try
            {
                for (int iter = 0; iter < 150; iter++)
                {
                    var sync = new Box3DPhysicsTileSync();
                    using var gate = new ManualResetEventSlim(false);
                    Exception? warmEx = null;
                    Exception? disposeEx = null;

                    Task warmCaller = Task.Run(async () =>
                    {
                        gate.Wait();
                        try
                        {
                            await sync.WarmIntactCollisionAsync(catalog, streets, 0f, 0f, maxWorkers: 2);
                        }
                        catch (Exception ex)
                        {
                            warmEx = ex;
                        }
                    });

                    Task disposer = Task.Run(() =>
                    {
                        gate.Wait();
                        if ((iter & 1) == 1)
                        {
                            Thread.SpinWait((iter % 7) * 64);
                        }
                        try
                        {
                            sync.Dispose();
                        }
                        catch (Exception ex)
                        {
                            disposeEx = ex;
                        }
                    });

                    gate.Set();
                    await Task.WhenAll(warmCaller, disposer);

                    Assert.Null(warmEx);
                    Assert.Null(disposeEx);
                    Assert.Equal(0, sync.PredecodedBuildingCacheCount);
                    Assert.Equal(0, sync.PredecodedStreetCacheCount);

                    // Post-dispose call must return immediately without throwing or populating caches
                    await sync.WarmIntactCollisionAsync(catalog, streets, 0f, 0f, maxWorkers: 2);
                    Assert.Equal(0, sync.PredecodedBuildingCacheCount);
                    Assert.Equal(0, sync.PredecodedStreetCacheCount);
                }

                // Also verify work.Count == 0 path cleans up CTS without leaking or throwing
                using (var steadySync = new Box3DPhysicsTileSync())
                {
                    await steadySync.WarmIntactCollisionAsync(catalog, streets, 0f, 0f, maxWorkers: 2);
                    await steadySync.WarmIntactCollisionAsync(catalog, streets, 0f, 0f, maxWorkers: 2);
                    Assert.True(steadySync.PredecodedBuildingCacheCount > 100);
                }

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                Assert.Equal(0, Volatile.Read(ref unobservedCount));
            }
            finally
            {
                TaskScheduler.UnobservedTaskException -= handler;
            }
        }

        [Fact]
        public void HasLocalRoofChangeSince_CoversMaxOverhangingBuildingBldg832()
        {
            SionMapData sion = SionMapLoader.Load();
            SionCityCatalog catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);
            var state = new SionCityDestructionState(catalog);

            // bldg=832 is owned by tile (2,9) and overhangs west into tile (1,9) across X=-1152m (sample (-1228.9, 348.3))
            var bldg = catalog.Buildings[832];
            Assert.Equal(2, bldg.Tx);
            Assert.Equal(9, bldg.Tz);

            int[] prevOldRadius = new int[SionCityCatalog.TileCount];
            int[] prevNewRadius = new int[SionCityCatalog.TileCount];
            state.TileRenderVersions.AsSpan().CopyTo(prevOldRadius);
            state.TileRenderVersions.AsSpan().CopyTo(prevNewRadius);

            Assert.True(state.ApplyFractureState(bldg.BuildingId, 1UL, 1UL));

            // Prove old 68m radius (36m + 32m) missed this 79.18m overhang while 124m (36m + 88m) catches it!
            Assert.False(state.HasLocalRoofChangeSince(-1228.9f, 348.3f, 68f, prevOldRadius));
            Assert.True(state.HasLocalRoofChangeSince(-1228.9f, 348.3f, 124f, prevNewRadius));
            Assert.False(state.HasLocalRoofChangeSince(-1228.9f, 348.3f, 124f, prevNewRadius));
        }

        [Fact]
        public void WallCellShockSolver_And_ColdMultiZoneApplyBlastDamage_BeatBudget()
        {
            var sion = SionMapLoader.Load();
            var meta = sion.Metadata;
            var terrain = TerrainField.LoadSharedHeightmap(
                meta.SizeMeters, meta.GridRes, meta.TileGrid,
                sion.BaseDem, sion.BaseDemMinY, sion.BaseDemScale,
                meta.MinY, meta.MaxY);
            terrain.InitializeStaticBrushes(sion.Tracks.Brushes);
            var catalog = sion.CityCatalog!;

            // 1. Direct WallCellShockSolver.SolveImpact on bid=18, zone=2, seg=0 with terrain != null
            Assert.True(catalog.TryGetConstructiveZoneData(18, 2, out var zd18));
            ref readonly var seg18 = ref zd18.Segments[0];
            var wallProfile = ConstructiveMaterialProfile.ForClass(catalog.GetZonesForBuilding(18)[2].MaterialClass);
            var recipe = WallAssemblyRecipe.LoadValereOrThrow();
            Vector3 hitPt18 = seg18.LocalToWorld(0.5f * (seg18.UMin + seg18.UMax), seg18.YBot + 1.5f, 0f);
            var cellDictWarm = new Dictionary<WallCellKey, WallCellState>();
            var updatesWarm = new List<WallCellUpdate>(32);
            WallCellShockSolver.SolveImpact(
                recipe, 18, 2, in seg18, hitPt18, 4.5f, 220f, in wallProfile, terrain,
                cellDictWarm, updatesWarm, out _, out _, out _, out _, out _, countInvocation: false);

            var cellDict = new Dictionary<WallCellKey, WallCellState>();
            var updates = new List<WallCellUpdate>(32);
            var swSolve = Stopwatch.StartNew();
            int changed = WallCellShockSolver.SolveImpact(
                recipe, 18, 2, in seg18, hitPt18, 4.5f, 220f, in wallProfile, terrain,
                cellDict, updates, out int detached, out _, out _, out _, out _, countInvocation: false);
            swSolve.Stop();

            _output.WriteLine($"WallCellShockSolver.SolveImpact(bid=18 z=2 s=0, terrain!=null): changed={changed}, detached={detached}, elapsed={swSolve.Elapsed.TotalMilliseconds:F2}ms");
            Assert.True(detached > 0 && changed > 0);
            Assert.True(swSolve.Elapsed.TotalMilliseconds < 15.0,
                $"Single WallCellShockSolver.SolveImpact exceeded 15ms CI budget: {swSolve.Elapsed.TotalMilliseconds:F2}ms");

            // 2. Cold & warm multi-zone ApplyBlastDamage on bid=18, 37, 135, 1178
            ushort[] blastBids = { 18, 37, 135, 1178 };
            var fractures = new List<BuildingFractureEvent>(16);
            var breaches = new List<WallBreachEvent>(16);
            foreach (ushort bid in blastBids)
            {
                var zones = catalog.GetZonesForBuilding(bid);
                Vector3 blastPos = default;
                bool foundWall = false;
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    if (zones[zi].Kind == CgaZoneKind.WallBay &&
                        catalog.TryGetConstructiveZoneData(bid, zi, out var zd) &&
                        zd.Segments.Length > 0)
                    {
                        ref readonly var s = ref zd.Segments[0];
                        blastPos = s.LocalToWorld(0.5f * (s.UMin + s.UMax), s.YBot + 1.5f, 0f);
                        foundWall = true;
                        break;
                    }
                }
                Assert.True(foundWall, $"Expected WallBay on bid={bid}");

                var destCold = new SionCityDestructionState(catalog);
                fractures.Clear();
                breaches.Clear();
                var swCold = Stopwatch.StartNew();
                int damagedCold = destCold.ApplyBlastDamage(
                    blastPos, splashRadius: 8.5f, rawDamage: 240f,
                    outFractures: fractures, outBreaches: breaches, terrain: terrain);
                swCold.Stop();

                var destWarm = new SionCityDestructionState(catalog);
                fractures.Clear();
                breaches.Clear();
                var swWarm = Stopwatch.StartNew();
                int damagedWarm = destWarm.ApplyBlastDamage(
                    blastPos, splashRadius: 8.5f, rawDamage: 240f,
                    outFractures: fractures, outBreaches: breaches, terrain: terrain);
                swWarm.Stop();

                _output.WriteLine($"ApplyBlastDamage bid={bid}: zones={zones.Length}, damagedZones={damagedCold}, fractures={fractures.Count}, breaches={breaches.Count}, cold={swCold.Elapsed.TotalMilliseconds:F2}ms, warm={swWarm.Elapsed.TotalMilliseconds:F2}ms, mat={zones[0].MaterialClass}, quoins={catalog.GetConstructiveTopology(bid).CornerQuoins.Length}");
                Assert.True(damagedCold > 0 || breaches.Count > 0);
                Assert.Equal(damagedCold, damagedWarm);
            }
        }

        [Fact]
        public void BackgroundCollisionWarm_PacedBelowNormalThread_ZeroTick0HitchAndDeterministicParity()
        {
            // Warm Sion static map/JIT first
            using (var j = new ArenaSession(seed: 1, ArenaMapKind.Sion, skipInitialDrop: true, enableBackgroundCollisionWarm: false))
            {
                j.Step();
            }

            using var noWarm = new ArenaSession(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableBackgroundCollisionWarm: false);
            using var withWarm = new ArenaSession(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableBackgroundCollisionWarm: true);

            // Tick 0 must be completely free of ThreadPool contention / 311ms warm hitch
            var swTick0 = Stopwatch.StartNew();
            withWarm.Step();
            swTick0.Stop();
            noWarm.Step();

            for (int t = 1; t <= 60; t++)
            {
                noWarm.Step();
                withWarm.Step();
            }

            _output.WriteLine($"Sion background warm tick-0 latency: {swTick0.Elapsed.TotalMilliseconds:F2}ms, ResidentBuildingTiles={withWarm.TileSync.ResidentBuildingTileCount}");
            Assert.Equal(noWarm.TileSync.ResidentBuildingTileCount, withWarm.TileSync.ResidentBuildingTileCount);
            Assert.True(swTick0.Elapsed.TotalMilliseconds <= 25.0,
                $"Sion tick-0 step exceeded 25ms budget with background collision warm enabled: {swTick0.Elapsed.TotalMilliseconds:F2}ms");
        }

        [Fact]
        public void WallCellShockSolver_DirectSupportTwoPass_ExactHorizontalDetachmentParity()
        {
            var sion = SionMapLoader.Load();
            var catalog = sion.CityCatalog!;
            var recipe = WallAssemblyRecipe.LoadValereOrThrow();
            var terrain = TerrainField.LoadSharedHeightmap(
                sion.Metadata.SizeMeters, sion.Metadata.GridRes, sion.Metadata.TileGrid,
                sion.BaseDem, sion.BaseDemMinY, sion.BaseDemScale,
                sion.Metadata.MinY, sion.Metadata.MaxY);
            terrain.InitializeStaticBrushes(sion.Tracks.Brushes);

            // 1. Exact stone-detachment baselines on bid=37 z=4 s=1 and bid=451 z=11 s=10 (splash=2.2m, rawDamage=120)
            (ushort Bid, byte ZoneIdx, int SegIdx, bool UseTerrain, bool UseZoneMat, bool UseY15, int ExpectedDetached)[] cases =
            {
                (37, 4, 1, false, false, false, 211),
                (37, 4, 1, true, false, false, 102),
                (37, 4, 1, true, true, true, 162),
                (451, 11, 10, false, false, false, 259),
                (451, 11, 10, true, true, true, 68),
            };

            foreach (var (bid, zi, si, useTer, useZoneMat, useY15, expectedDetached) in cases)
            {
                Assert.True(catalog.TryGetConstructiveZoneData(bid, zi, out var zd));
                ref readonly var seg = ref zd.Segments[si];
                var mat = useZoneMat
                    ? ConstructiveMaterialProfile.ForClass(catalog.GetZonesForBuilding(bid)[zi].MaterialClass)
                    : ConstructiveMaterialProfile.ForClass(CgaMaterialClass.FortressStone);
                float hitY = useY15 ? MathF.Min(seg.YTop - 0.5f, seg.YBot + 1.5f) : 0.5f * (seg.YBot + seg.YTop);
                Vector3 hitPt = seg.LocalToWorld(0.5f * (seg.UMin + seg.UMax), hitY, 0f);
                var cellDict = new Dictionary<WallCellKey, WallCellState>();
                var updates = new List<WallCellUpdate>(32);

                WallCellShockSolver.SolveImpact(
                    recipe, bid, zi, in seg, hitPt, splashRadius: 2.2f, rawDamage: 120f, in mat,
                    terrain: useTer ? terrain : null, cellDict, updates, out int detached, out _, out _, out _, out _, countInvocation: false);

                Assert.Equal(expectedDetached, detached);

                // 2. Verify horizontal slot-order invariance (nSlot > slot vs nSlot < slot yields identical DirectSupport & detachments)
                seg.WorldToLocal(hitPt, out float hu, out float hy, out _);
                short cu0 = (short)MathF.Floor(Math.Clamp(hu, seg.UMin, seg.UMax) / recipe.CellWidthM);
                short cv0 = (short)MathF.Floor(Math.Clamp(hy, seg.YBot, seg.YTop) / recipe.CellHeightM);
                var dictLeftFirst = new Dictionary<WallCellKey, WallCellState>();
                var dictRightFirst = new Dictionary<WallCellKey, WallCellState>();
                for (int step = -2; step <= 2; step++)
                {
                    var kL = new WallCellKey(bid, zi, (byte)si, (short)(cu0 + step), cv0);
                    dictLeftFirst[kL] = new WallCellState(kL, 0UL, 0UL);
                    var kR = new WallCellKey(bid, zi, (byte)si, (short)(cu0 - step), cv0);
                    dictRightFirst[kR] = new WallCellState(kR, 0UL, 0UL);
                }

                var upL = new List<WallCellUpdate>(32);
                var upR = new List<WallCellUpdate>(32);
                WallCellShockSolver.SolveImpact(
                    recipe, bid, zi, in seg, hitPt, splashRadius: 2.2f, rawDamage: 120f, in mat,
                    terrain: useTer ? terrain : null, dictLeftFirst, upL, out int detL, out _, out _, out _, out _, countInvocation: false);
                WallCellShockSolver.SolveImpact(
                    recipe, bid, zi, in seg, hitPt, splashRadius: 2.2f, rawDamage: 120f, in mat,
                    terrain: useTer ? terrain : null, dictRightFirst, upR, out int detR, out _, out _, out _, out _, countInvocation: false);

                Assert.Equal(detL, detR);
                Assert.Equal(dictLeftFirst.Count, dictRightFirst.Count);
                foreach (var kv in dictLeftFirst)
                {
                    Assert.True(dictRightFirst.TryGetValue(kv.Key, out var rSt));
                    Assert.Equal(kv.Value.MissingLo, rSt.MissingLo);
                    Assert.Equal(kv.Value.MissingHi, rSt.MissingHi);
                }
            }
        }

        [Fact]
        public void StepDirtyBuildingTiles_CapsAt1PerTick_QueryDropSurfaceZeroCompiles_AndAsyncDeterminismMatchesSync()
        {
            using var syncSession = new ArenaSession(
                seed: 1337,
                mapKind: ArenaMapKind.Sion,
                slot0Human: true,
                skipInitialDrop: true,
                enableBackgroundCollisionWarm: false);

            using var syncSession2 = new ArenaSession(
                seed: 1337,
                mapKind: ArenaMapKind.Sion,
                slot0Human: true,
                skipInitialDrop: true,
                enableBackgroundCollisionWarm: false);

            using var warmSession = new ArenaSession(
                seed: 1337,
                mapKind: ArenaMapKind.Sion,
                slot0Human: true,
                skipInitialDrop: true,
                enableBackgroundCollisionWarm: true);

            // Wait for initial intact tile warm to settle so dirty-swap step measurements are isolated.
            for (int t = 0; t < 45; t++)
            {
                syncSession.Step();
                syncSession2.Step();
                warmSession.Step();
            }

            // Pick 2 distinct activated building tiles near contender 0
            var cat = syncSession.State.SionCity!.Catalog;
            const int grid = SionCityCatalog.TileGrid;
            var targetBldgs = new List<CgaBuildingMeta>(2);
            var seenTiles = new HashSet<int>();
            foreach (var b in cat.Buildings)
            {
                int tIdx = b.Tz * grid + b.Tx;
                if (seenTiles.Contains(tIdx)) continue;
                if (syncSession.TileSync.IsBuildingTileActivated(tIdx) &&
                    warmSession.TileSync.IsBuildingTileActivated(tIdx) &&
                    syncSession.TileSync.TryGetResidentBuildingHandle(b.Tx, b.Tz, out _))
                {
                    seenTiles.Add(tIdx);
                    targetBldgs.Add(b);
                    if (targetBldgs.Count >= 2) break;
                }
            }
            Assert.Equal(2, targetBldgs.Count);

            // Blast both buildings identically on sync, sync2 & warm sessions
            for (int i = 0; i < targetBldgs.Count; i++)
            {
                var b = targetBldgs[i];
                var hitPt = new Vector3(
                    0.5f * (b.BoundsMin.X + b.BoundsMax.X),
                    b.GroundY + 2.0f,
                    0.5f * (b.BoundsMin.Z + b.BoundsMax.Z));
                syncSession.State.SionCity!.ApplyBlastDamage(hitPt, 8.0f, 600f, terrain: syncSession.State.Terrain);
                syncSession2.State.SionCity!.ApplyBlastDamage(hitPt, 8.0f, 600f, terrain: syncSession2.State.Terrain);
                warmSession.State.SionCity!.ApplyBlastDamage(hitPt, 8.0f, 600f, terrain: warmSession.State.Terrain);
            }

            // cut-36d.s2: QueryDropSurface over an activated dirty building tile must trigger 0 sync compiles
            var b0 = targetBldgs[0];
            float qx = 0.5f * (b0.BoundsMin.X + b0.BoundsMax.X);
            float qz = 0.5f * (b0.BoundsMin.Z + b0.BoundsMax.Z);
            int rebuildsBeforeDrop = syncSession.TileSync.DirtyTileRebuildCount;
            syncSession.TileSync.TryGetResidentBuildingHandle(b0.Tx, b0.Tz, out var handleBeforeDrop);
            _ = syncSession.QueryDropSurface(qx, qz, footRadius: 1.5f, referenceMaxY: b0.BoundsMax.Y + 5f);
            Assert.Equal(rebuildsBeforeDrop, syncSession.TileSync.DirtyTileRebuildCount);
            syncSession.TileSync.TryGetResidentBuildingHandle(b0.Tx, b0.Tz, out var handleAfterDrop);
            Assert.Equal(handleBeforeDrop, handleAfterDrop);

            // Step 12 ticks: <= 1 swap/tick, non-blocking async convergence, and bit-identical sync determinism
            double maxWarmStepMs = 0.0;
            double maxSwapStepMs = 0.0;
            double toMs = 1000.0 / Stopwatch.Frequency;
            int totalWarmSwaps = 0;
            for (int tick = 0; tick < 12; tick++)
            {
                syncSession.Step();
                syncSession2.Step();
                long ts0 = Stopwatch.GetTimestamp();
                warmSession.Step();
                double ms = (Stopwatch.GetTimestamp() - ts0) * toMs;
                if (ms > maxWarmStepMs) maxWarmStepMs = ms;

                Assert.InRange(syncSession.TileSync.LastStepDirtyBuildingSwaps, 0, 1);
                Assert.InRange(warmSession.TileSync.LastStepDirtyBuildingSwaps, 0, 1);
                Assert.Equal(syncSession.TileSync.LastStepDirtyBuildingSwaps, syncSession2.TileSync.LastStepDirtyBuildingSwaps);
                if (warmSession.TileSync.LastStepDirtyBuildingSwaps > 0 && ms > maxSwapStepMs)
                {
                    maxSwapStepMs = ms;
                }
                totalWarmSwaps += warmSession.TileSync.LastStepDirtyBuildingSwaps;

                // Ensure ticks 0..3 (before T+4) do NOT swap prematurely
                if (tick < Box3DPhysicsTileSync.DirtyBuildingSwapLagTicks - 1)
                {
                    Assert.Equal(0, warmSession.TileSync.LastStepDirtyBuildingSwaps);
                }

                // Wait briefly between test ticks so background worker finishes within the T+4 window even under CI load
                if (tick < Box3DPhysicsTileSync.DirtyBuildingSwapLagTicks - 1)
                {
                    Thread.Sleep(25);
                }
            }

            _output.WriteLine($"DirtyBuildingAsyncDeterminism: totalSwaps={totalWarmSwaps}, asyncHits={warmSession.TileSync.PendingDirtyBuildingAsyncHits}, maxSwapStepMs={maxSwapStepMs:F3} ms, maxWarmStepMs={maxWarmStepMs:F3} ms");
            Assert.True(totalWarmSwaps >= 2, $"Expected both dirty building tiles to swap within 12 ticks, got {totalWarmSwaps}");
            Assert.True(warmSession.TileSync.PendingDirtyBuildingAsyncHits >= 1, $"Expected >= 1 off-thread dirty BVH compile hit, got {warmSession.TileSync.PendingDirtyBuildingAsyncHits}");
            Assert.True(maxSwapStepMs < 16.0, $"Expected warmSession dirty-building swap step < 16.0 ms, got {maxSwapStepMs:F3} ms");

            // Deterministic sync parity (syncSession == syncSession2 bit-for-bit)
            for (int i = 0; i < syncSession.State.Contenders.Count; i++)
            {
                var a = syncSession.State.Contenders[i];
                var b = syncSession2.State.Contenders[i];
                Assert.Equal(BitConverter.SingleToInt32Bits(a.X), BitConverter.SingleToInt32Bits(b.X));
                Assert.Equal(BitConverter.SingleToInt32Bits(a.Y), BitConverter.SingleToInt32Bits(b.Y));
                Assert.Equal(BitConverter.SingleToInt32Bits(a.Z), BitConverter.SingleToInt32Bits(b.Z));
                Assert.Equal(BitConverter.SingleToInt32Bits(a.Yaw), BitConverter.SingleToInt32Bits(b.Yaw));
            }

            // Converged static collision geometry matches between sync, sync2, and async warm sessions
            var origin = new Vector3(0.5f * (b0.BoundsMin.X + b0.BoundsMax.X), b0.BoundsMax.Y + 4.0f, 0.5f * (b0.BoundsMin.Z + b0.BoundsMax.Z));
            for (int r = 0; r < 16; r++)
            {
                float ang = r * (MathF.Tau / 16f);
                var delta = new Vector3(MathF.Cos(ang) * 40f, -12f, MathF.Sin(ang) * 40f);
                Box3DSoaRayHit hitA = syncSession.CastWorldRayClosest(origin, delta);
                Box3DSoaRayHit hitB = syncSession2.CastWorldRayClosest(origin, delta);
                Box3DSoaRayHit hitWarm = warmSession.CastWorldRayClosest(origin, delta);
                Assert.Equal(hitA.Hit, hitB.Hit);
                Assert.Equal(hitA.Hit, hitWarm.Hit);
                if (hitA.Hit)
                {
                    Assert.Equal(hitA.StableId, hitB.StableId);
                    Assert.Equal(BitConverter.SingleToInt32Bits(hitA.Fraction), BitConverter.SingleToInt32Bits(hitB.Fraction));
                    Assert.Equal(BitConverter.SingleToInt32Bits(hitA.Point.X), BitConverter.SingleToInt32Bits(hitB.Point.X));
                    Assert.Equal(BitConverter.SingleToInt32Bits(hitA.Point.Y), BitConverter.SingleToInt32Bits(hitB.Point.Y));
                    Assert.Equal(BitConverter.SingleToInt32Bits(hitA.Point.Z), BitConverter.SingleToInt32Bits(hitB.Point.Z));

                    Assert.Equal(hitA.StableId, hitWarm.StableId);
                    Assert.Equal(BitConverter.SingleToInt32Bits(hitA.Fraction), BitConverter.SingleToInt32Bits(hitWarm.Fraction));
                    Assert.Equal(BitConverter.SingleToInt32Bits(hitA.Point.X), BitConverter.SingleToInt32Bits(hitWarm.Point.X));
                    Assert.Equal(BitConverter.SingleToInt32Bits(hitA.Point.Y), BitConverter.SingleToInt32Bits(hitWarm.Point.Y));
                    Assert.Equal(BitConverter.SingleToInt32Bits(hitA.Point.Z), BitConverter.SingleToInt32Bits(hitWarm.Point.Z));
                }
            }
        }
    }
}
