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
    public sealed class ValereWallBreachTests
    {
        private static void FindFortressBreachTarget(
            SionCityCatalog catalog,
            out ushort bid,
            out byte zoneIdx,
            out byte segIdx,
            out Vector3 hitPoint,
            bool requireCornerNeighbor = false)
        {
            bid = 0;
            zoneIdx = 0;
            segIdx = 0;
            hitPoint = default;
            float bestScore = -1f;

            for (int bi = 0; bi < catalog.Buildings.Count; bi++)
            {
                var bm = catalog.Buildings[bi];
                if (bm.MicroZone != CgaMicroZone.Fortress) continue;
                bool isValere = bm.Name.Contains("Val", StringComparison.OrdinalIgnoreCase);
                var zones = catalog.GetZonesForBuilding(bm.BuildingId);
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    if (zones[zi].Kind != CgaZoneKind.WallBay ||
                        zones[zi].MaterialClass != CgaMaterialClass.FortressStone ||
                        zones[zi].HasWindowOpenings)
                    {
                        continue;
                    }
                    if (!catalog.TryGetFortressWallZoneData(bm.BuildingId, zi, out var zd) || zd.Segments.Length == 0)
                    {
                        continue;
                    }
                    for (int si = 0; si < zd.Segments.Length; si++)
                    {
                        ref readonly var seg = ref zd.Segments[si];
                        float w = seg.UMax - seg.UMin;
                        float h = seg.YTop - seg.YBot;
                        if (w < 6.0f || h < 4.5f) continue;
                        if (requireCornerNeighbor && zd.SegCornerNeighborMin[si] < 0) continue;
                        float score = w * h + (isValere ? 10_000f : 0f) + seg.YBot * 0.1f;
                        if (score > bestScore)
                        {
                            bestScore = score;
                            bid = bm.BuildingId;
                            zoneIdx = (byte)zi;
                            segIdx = (byte)si;
                            hitPoint = seg.LocalToWorld(0.5f * (seg.UMin + seg.UMax), seg.YBot + 0.5f * h, 0.0f);
                        }
                    }
                }
            }
            Assert.True(bestScore > 0f, "Could not locate a suitable Sion FortressStone WallBay breach target.");
        }

        private static Vector3[] MakeFourShotCluster(in WallBaySegment seg)
        {
            float uMid = 0.5f * (seg.UMin + seg.UMax);
            float yMid = seg.YBot + 0.5f * (seg.YTop - seg.YBot);
            return new[]
            {
                seg.LocalToWorld(uMid, yMid, 0.0f),
                seg.LocalToWorld(uMid + 1.2f, yMid - 0.3f, 0.0f),
                seg.LocalToWorld(uMid - 0.9f, yMid + 0.9f, 0.0f),
                seg.LocalToWorld(uMid + 0.4f, yMid - 1.1f, 0.0f),
            };
        }

        private static ArenaSession CreateSionSession(int seed = 42)
        {
            var session = new ArenaSession(seed: seed, mapKind: ArenaMapKind.Sion, skipInitialDrop: true);
            session.State.Phase = MatchPhase.Active;
            return session;
        }

        private static byte FindClosestSegmentIndex(ReadOnlySpan<WallBaySegment> segs, Vector3 worldPt)
        {
            int best = -1;
            float bestDistSq = float.PositiveInfinity;
            for (int i = 0; i < segs.Length; i++)
            {
                float d2 = segs[i].DistanceSqToPoint(worldPt);
                if (d2 < bestDistSq)
                {
                    bestDistSq = d2;
                    best = i;
                }
            }
            Assert.True(best >= 0 && bestDistSq < 1.0f, $"Could not find segment near {worldPt} (best={best}, d2={bestDistSq:F3}).");
            return (byte)best;
        }

        [Fact]
        public void ZeroIdleCost_IntactSionMap_HasZeroDecomposedCellsAndZeroRubbleTalusBrushes()
        {
            using var session = CreateSionSession();
            var city = session.State.SionCity!;
            var terrain = session.State.Terrain;

            FindFortressBreachTarget(city.Catalog, out ushort targetBid, out _, out _, out _);
            Assert.Equal(0, city.ActiveDecomposedCellCount);
            Assert.Empty(city.DecomposedWallCells);
            Assert.False(city.HasBuildingDecomposedCells(targetBid));
            Assert.False(city.HasDecomposedCellsInTile(city.Catalog.Buildings[targetBid].Tx, city.Catalog.Buildings[targetBid].Tz));

            for (int i = 0; i < terrain.Brushes.Count; i++)
            {
                Assert.NotEqual(TerrainBrushKind.Rubble, terrain.Brushes[i].Kind);
            }
        }

        [Fact]
        public void ShockSolver_SmallArmsCannotDecompose_105mmRecoillessBreachesValereWithSteppedMissingMask()
        {
            using var session = CreateSionSession();
            var city = session.State.SionCity!;
            var recipe = WallAssemblyRecipe.LoadValereOrThrow();
            FindFortressBreachTarget(city.Catalog, out ushort targetBid, out byte targetZone, out _, out Vector3 hitPoint);
            var targetZones = city.Catalog.GetZonesForBuilding(targetBid);
            Assert.True(targetZones.Length > targetZone);
            Assert.Equal(CgaMaterialClass.FortressStone, targetZones[targetZone].MaterialClass);

            int solverCountBefore = WallCellShockSolver.ShockSolverInvocationCount;
            var breaches = new List<WallBreachEvent>();
            var stamps = new List<TerrainStampEvent>();
            var fracs = new List<BuildingFractureEvent>();

            // Repeated 7.62mm small arms (< 60f MinBreachRawDamage) cannot trigger shock decomposition.
            for (int i = 0; i < 10; i++)
            {
                city.ApplyBlastDamage(hitPoint, splashRadius: 1.5f, rawDamage: 15f, fracs, stamps, breaches, session.State.Terrain);
            }
            Assert.Equal(solverCountBefore, WallCellShockSolver.ShockSolverInvocationCount);
            Assert.Equal(0, city.ActiveDecomposedCellCount);
            Assert.Empty(breaches);

            // Live 105mm Recoilless shell impact (85f >= 60f) triggers stack-local BFS and max 6 new cells.
            city.ApplyBlastDamage(
                hitPoint,
                splashRadius: 2.8f,
                rawDamage: Catalog.Recoilless.WeaponDamage,
                fracs,
                stamps,
                breaches,
                session.State.Terrain);

            Assert.Equal(solverCountBefore + 1, WallCellShockSolver.ShockSolverInvocationCount);
            Assert.InRange(city.ActiveDecomposedCellCount, 1, 18);
            Assert.NotEmpty(breaches);
            Assert.Contains(stamps, s => s.Kind == (byte)TerrainStampKind.RubbleTalus);

            bool foundSteppedCell = false;
            bool hitTargetZone = false;
            foreach (var kv in city.DecomposedWallCells)
            {
                Assert.Equal(targetBid, kv.Key.BuildingId);
                if (kv.Key.ZoneIndex == targetZone) hitTargetZone = true;
                int missingCount = kv.Value.MissingCount;
                int survivingCount = recipe.Primitives.Length - missingCount;
                if (missingCount > 0 && survivingCount > 0)
                {
                    foundSteppedCell = true;
                }
            }
            Assert.True(hitTargetZone, $"Expected blast to decompose at least one cell on targetZone={targetZone}.");
            Assert.True(foundSteppedCell, "Expected stepped parement detachment leaving both missing and surviving stones.");

            // Gravity/bearing pruning invariant: zero unsupported floating blocage or cantilevered moellons
            var segsTarget = city.Catalog.GetFortressWallSegments(targetBid, targetZone);
            foreach (var kv in city.DecomposedWallCells)
            {
                var segsKv = city.Catalog.GetFortressWallSegments(kv.Key.BuildingId, kv.Key.ZoneIndex);
                if (kv.Key.SegIndex >= segsKv.Length) continue;
                ref readonly var s = ref segsKv[kv.Key.SegIndex];
                bool ok = WallCellShockSolver.AuditCellHasNoFloatingPrimitives(
                    recipe, in s, kv.Key, kv.Value, city.DecomposedWallCells, session.State.Terrain, out string reason);
                Assert.True(ok, reason);
            }
            for (int si = 0; si < segsTarget.Length; si++)
            {
                bool intactOk = WallCellShockSolver.AuditSegmentHasNoFloatingIntactCellsOverVoid(
                    recipe, targetBid, targetZone, in segsTarget[si], city.DecomposedWallCells, session.State.Terrain, out string intactReason);
                Assert.True(intactOk, intactReason);
            }

            // Verify wall thicknesses > 0.68m (e.g. 1.25m outer/inner/blocage) clip cleanly without inversion
            var thickSeg = new WallBaySegment(
                SegIndex: 0,
                T_U: Vector3.UnitZ,
                N_Out: Vector3.UnitX,
                PlaneD: 10f,
                UMin: 0f,
                UMax: 4f,
                UMinInner: 0.4f,
                UMaxInner: 3.6f,
                YBot: 0f,
                YTop: 4f,
                WallThicknessM: 1.25f);
            bool anyInnerShifted = false;
            for (int pid = 0; pid < recipe.Primitives.Length; pid++)
            {
                if (recipe.Primitives[pid].Role == WallPrimitiveRole.InnerMoellon &&
                    thickSeg.TryClipPrimitive(recipe, pid, 0, 0, out float u0, out float u1, out _, out _, out float d0, out float d1))
                {
                    Assert.True(u1 > u0);
                    Assert.True(d0 < -0.68f && d1 <= -0.90f, $"Expected thick inner leaf d <= -0.90, got [{d0:F2}, {d1:F2}]");
                    anyInnerShifted = true;
                }
            }
            Assert.True(anyInnerShifted);
        }

        [Fact]
        public void MortarTrimmingInvariant_OnlyBondsBetweenTwoSurvivingPrimitivesEmitMortar()
        {
            var recipe = WallAssemblyRecipe.LoadValereOrThrow();
            var seg = new WallBaySegment(
                SegIndex: 0,
                T_U: Vector3.UnitZ,
                N_Out: Vector3.UnitX,
                PlaneD: 0f,
                UMin: 0f,
                UMax: 4f,
                UMinInner: 0f,
                UMaxInner: 4f,
                YBot: 0f,
                YTop: 4f,
                WallThicknessM: 0.68f);

            var cells = new Dictionary<WallCellKey, WallCellState>();
            var updates = new List<WallCellUpdate>();
            WallCellShockSolver.SolveImpact(
                recipe,
                451,
                11,
                in seg,
                new Vector3(0f, 2f, 2f),
                splashRadius: 2.5f,
                rawDamage: 85f,
                terrain: null,
                cells,
                updates,
                out _,
                out _,
                out _,
                out _,
                out _);

            Assert.NotEmpty(cells);
            foreach (var kv in cells)
            {
                var st = kv.Value;
                Assert.True(st.MissingCount > 0);
                int survivingBonds = 0;
                int skippedBonds = 0;
                for (int b = 0; b < recipe.Bonds.Length; b++)
                {
                    ref readonly var bond = ref recipe.Bonds[b];
                    bool shouldEmit = !st.IsMissing(bond.NodeA) && !st.IsMissing(bond.NodeB);
                    if (shouldEmit)
                    {
                        // Both endpoints must survive and clip inside segment
                        Assert.False(st.IsMissing(bond.NodeA));
                        Assert.False(st.IsMissing(bond.NodeB));
                        survivingBonds++;
                    }
                    else
                    {
                        skippedBonds++;
                    }
                }
                Assert.True(skippedBonds > 0, "Expected detached stones to trim mortar bonds across the breach cavity.");
                Assert.True(survivingBonds > 0, "Expected surviving wall teeth to retain valid mortar bonds.");
            }
        }

        [Fact]
        public void Box3DCollisionSwap_ZeroExtraBodySlots_OpensRaycastAndRestoresOnRepair()
        {
            using var session = CreateSionSession();
            var city = session.State.SionCity!;
            FindFortressBreachTarget(city.Catalog, out ushort targetBid, out byte targetZone, out _, out Vector3 hitPoint);
            var bldgTarget = city.Catalog.Buildings[targetBid];
            var recipe = WallAssemblyRecipe.LoadValereOrThrow();

            // Ensure tile containing target Fortress building is resident BEFORE breach and capture exact free slot count.
            session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, hitPoint.X, hitPoint.Z);
            Assert.True(session.TileSync.TryGetResidentBuildingHandle(bldgTarget.Tx, bldgTarget.Tz, out _));
            int freeSlotsBefore = session.World.FreeBodySlots;
            int residentBldgsBefore = session.TileSync.ResidentBuildingTileCount;

            var fracs = new List<BuildingFractureEvent>();
            var stamps = new List<TerrainStampEvent>();
            var breaches = new List<WallBreachEvent>();
            for (int shot = 0; shot < 3; shot++)
            {
                city.ApplyBlastDamage(
                    hitPoint,
                    splashRadius: 2.8f,
                    rawDamage: 85f,
                    fracs,
                    stamps,
                    breaches,
                    session.State.Terrain);
            }
            Assert.True(city.ActiveDecomposedCellCount > 0);
            Assert.True(city.HasDecomposedCellsInTile(bldgTarget.Tx, bldgTarget.Tz));

            // Find an open (u, y) point across the breached cell cavity
            var segs = city.Catalog.GetFortressWallSegments(targetBid, targetZone);
            Vector3 outsidePt = default;
            Vector3 insidePt = default;
            bool foundClearPath = false;
            foreach (var kv in city.DecomposedWallCells)
            {
                if (kv.Key.BuildingId != targetBid || kv.Key.ZoneIndex != targetZone) continue;
                ref readonly var seg = ref segs[kv.Key.SegIndex];
                float cellU0 = MathF.Max(kv.Key.CellU * recipe.CellWidthM, seg.UMin);
                float cellU1 = MathF.Min((kv.Key.CellU + 1) * recipe.CellWidthM, seg.UMax);
                float cellY0 = MathF.Max(kv.Key.CellV * recipe.CellHeightM, seg.YBot);
                float cellY1 = MathF.Min((kv.Key.CellV + 1) * recipe.CellHeightM, seg.YTop);
                for (int sy = 1; sy <= 9 && !foundClearPath; sy++)
                {
                    float y = cellY0 + (cellY1 - cellY0) * (sy / 10f);
                    for (int su = 1; su <= 9 && !foundClearPath; su++)
                    {
                        float u = cellU0 + (cellU1 - cellU0) * (su / 10f);
                        bool blocked = false;
                        for (int pid = 0; pid < recipe.Primitives.Length; pid++)
                        {
                            if (kv.Value.IsMissing(pid)) continue;
                            if (seg.TryClipPrimitive(recipe, pid, kv.Key.CellU, kv.Key.CellV, out float pu0, out float pu1, out float py0, out float py1, out _, out _) &&
                                u >= pu0 - 0.05f && u <= pu1 + 0.05f && y >= py0 - 0.05f && y <= py1 + 0.05f)
                            {
                                blocked = true;
                                break;
                            }
                        }
                        if (!blocked)
                        {
                            Vector3 candOut = seg.LocalToWorld(u, y, +2.0f);
                            Vector3 candIn = seg.LocalToWorld(u, y, -(seg.WallThicknessM + 1.2f));
                            float terrMax = MathF.Max(
                                session.State.Terrain.SampleHeight(candOut.X, candOut.Z),
                                session.State.Terrain.SampleHeight(candIn.X, candIn.Z));
                            if (y > terrMax + 0.35f)
                            {
                                outsidePt = candOut;
                                insidePt = candIn;
                                foundClearPath = true;
                            }
                        }
                    }
                }
                if (foundClearPath) break;
            }
            Assert.True(foundClearPath, "Expected 3x 105mm Recoilless blasts to blow at least one clear sightline opening through the wall.");

            // Rebuild Box3D building tile via fixed flush + step so Box3D reclaims removed slot cleanly
            session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 16);
            Assert.Equal(residentBldgsBefore, session.TileSync.ResidentBuildingTileCount);
            session.Step();
            int freeSlotsAfterBreach = session.World.FreeBodySlots;
            Assert.Equal(freeSlotsBefore, freeSlotsAfterBreach);

            var breachedHit = session.CastWorldRayClosest(outsidePt, insidePt - outsidePt);
            Assert.False(breachedHit.Hit && Box3DPhysicsTileSync.IsBuildingTileStableId(breachedHit.StableId),
                $"Expected ray across breached Valere wall cell to pass cleanly through Box3D static collision (frac={breachedHit.Fraction:F2}).");
            Assert.True(session.HasLineOfSight(outsidePt.X, outsidePt.Y, outsidePt.Z, insidePt.X, insidePt.Y, insidePt.Z),
                "Expected HasLineOfSight to pass cleanly through breached Valere opening.");

            // RepairArenaScars restores intact Box3D mesh and closes opening again
            session.RepairArenaScars();
            Assert.Equal(residentBldgsBefore, session.TileSync.ResidentBuildingTileCount);
            session.Step();
            Assert.Equal(0, city.ActiveDecomposedCellCount);
            Assert.Equal(freeSlotsBefore, session.World.FreeBodySlots);
            var repairedHit = session.CastWorldRayClosest(outsidePt, insidePt - outsidePt);
            Assert.True(repairedHit.Hit && Box3DPhysicsTileSync.IsBuildingTileStableId(repairedHit.StableId),
                "Expected RepairArenaScars() to restore Box3D wall collision across the previously breached ray.");
            Assert.False(session.HasLineOfSight(outsidePt.X, outsidePt.Y, outsidePt.Z, insidePt.X, insidePt.Y, insidePt.Z),
                "Expected RepairArenaScars() to close Valere breach in Core LoS.");
        }

        [Fact]
        public void DirectPersistenceAndLateJoin_ReloadAndNetworkSync_ExecuteZeroShockSolversWithIdenticalMasks()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "rtd-cut18a2-valere-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string scarPath = Path.Combine(tempDir, "valere_scars.cultcache");

            try
            {
                var expectedMasks = new Dictionary<WallCellKey, (ulong Lo, ulong Hi)>();
                float talusX;
                float talusZ;
                float talusYHost;
                float baseY;

                using (var host1 = new ServerMatchHost(
                    IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Sion,
                    autoRestartSec: 0, scarFilePath: scarPath, persistScars: true))
                {
                    var state1 = host1.Session.State;
                    var city1 = state1.SionCity!;
                    FindFortressBreachTarget(city1.Catalog, out _, out _, out _, out Vector3 hitPoint);
                    baseY = state1.Terrain.SampleHeight(hitPoint.X, hitPoint.Z);

                    var fracs = new List<BuildingFractureEvent>();
                    var stamps = new List<TerrainStampEvent>();
                    var breaches = new List<WallBreachEvent>();
                    for (int hit = 0; hit < 2; hit++)
                    {
                        city1.ApplyBlastDamage(hitPoint, splashRadius: 2.8f, rawDamage: 85f, fracs, stamps, breaches, state1.Terrain);
                    }
                    Assert.True(city1.ActiveDecomposedCellCount > 0);
                    Assert.Contains(stamps, s => s.Kind == (byte)TerrainStampKind.RubbleTalus);

                    foreach (var b in breaches)
                    {
                        var (mLo, mHi) = WallCellState.UnpackMissing11Bytes(b.MissingMask11);
                        state1.ScarLedger.RecordWallCellState(
                            new WallCellKey(b.BuildingId, b.ZoneIndex, b.SegIndex, b.CellU, b.CellV),
                            mLo,
                            mHi);
                    }
                    TerrainStampEvent? talusStamp = null;
                    foreach (var s in stamps)
                    {
                        state1.ApplyTerrainStamp(s, recordInLedger: true);
                        if (s.Kind == (byte)TerrainStampKind.RubbleTalus)
                        {
                            talusStamp = s;
                        }
                    }
                    Assert.NotNull(talusStamp);
                    talusX = talusStamp!.X;
                    talusZ = talusStamp.Z;
                    talusYHost = state1.Terrain.SampleHeight(talusX, talusZ);
                    Assert.True(talusYHost > state1.Terrain.SampleHeight(talusX + 12f, talusZ + 12f) - 1000f); // finite
                    Assert.Contains(state1.Terrain.Brushes, b => b.Kind == TerrainBrushKind.Rubble);

                    foreach (var kv in city1.DecomposedWallCells)
                    {
                        expectedMasks[kv.Key] = (kv.Value.MissingLo, kv.Value.MissingHi);
                    }

                    // ResetMatch persists scars to cultcache; assert ShockSolverInvocationCount stays untouched on reset
                    int solverBeforeReset = WallCellShockSolver.ShockSolverInvocationCount;
                    host1.ResetMatch(43, ArenaMapKind.Sion, startInLobby: false);
                    Assert.Equal(solverBeforeReset, WallCellShockSolver.ShockSolverInvocationCount);
                    Assert.Equal(expectedMasks.Count, host1.Session.State.SionCity!.ActiveDecomposedCellCount);
                }

                // Cold reload on host2 + late-join RemoteArenaSession MUST run 0 ShockSolver invocations!
                int solverBeforeReload = WallCellShockSolver.ShockSolverInvocationCount;
                using (var host2 = new ServerMatchHost(
                    IPAddress.Loopback, 0, seed: 44, ArenaMapKind.Sion,
                    autoRestartSec: 0, scarFilePath: scarPath, persistScars: true))
                {
                    Assert.Equal(solverBeforeReload, WallCellShockSolver.ShockSolverInvocationCount);
                    var city2 = host2.Session.State.SionCity!;
                    Assert.Equal(expectedMasks.Count, city2.ActiveDecomposedCellCount);
                    foreach (var kv in expectedMasks)
                    {
                        Assert.True(city2.DecomposedWallCells.TryGetValue(kv.Key, out var restored));
                        Assert.Equal(kv.Value.Lo, restored!.MissingLo);
                        Assert.Equal(kv.Value.Hi, restored.MissingHi);
                    }
                    Assert.Equal(talusYHost, host2.Session.State.Terrain.SampleHeight(talusX, talusZ), precision: 3);
                    Assert.Contains(host2.Session.State.Terrain.Brushes, b => b.Kind == TerrainBrushKind.Rubble);

                    // Late-join client receives MissingMask directly with 0 ShockSolver calls and 0 freshly falling bursts
                    using var client = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host2.BoundPort), host2.LocalPeerId, "LateJoiner");
                    long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    for (int i = 0; i < 150 && (!client.IsJoined || client.ViewState.SionCity!.ActiveDecomposedCellCount < expectedMasks.Count); i++)
                    {
                        nowMs += 16;
                        host2.StepOnce(nowMs);
                        client.BeginRenderFrame(1f / 60f, 0f);
                        System.Threading.Thread.Sleep(5);
                    }
                    Assert.True(client.IsJoined);
                    Assert.Equal(solverBeforeReload, WallCellShockSolver.ShockSolverInvocationCount);
                    Assert.Equal(expectedMasks.Count, client.ViewState.SionCity!.ActiveDecomposedCellCount);
                    foreach (var kv in expectedMasks)
                    {
                        Assert.True(client.ViewState.SionCity.DecomposedWallCells.TryGetValue(kv.Key, out var remoteCell));
                        Assert.Equal(kv.Value.Lo, remoteCell!.MissingLo);
                        Assert.Equal(kv.Value.Hi, remoteCell.MissingHi);
                    }
                }
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void UpwardCrossCellGravityCascade_FourShotValereAndGeneric6mWall_LeaveZeroFloatingIntactCellsOverVoid()
        {
            // 1. Live 4x 105mm Recoilless Valere breach matching --showcase=valere_wall_breach
            using var session = CreateSionSession();
            var city = session.State.SionCity!;
            var recipe = WallAssemblyRecipe.LoadValereOrThrow();
            var fracs = new List<BuildingFractureEvent>();
            var stamps = new List<TerrainStampEvent>();
            var breaches = new List<WallBreachEvent>();
            FindFortressBreachTarget(city.Catalog, out ushort targetBid, out byte targetZone, out byte targetSegIdx, out _);
            var segsTarget = city.Catalog.GetFortressWallSegments(targetBid, targetZone);
            var topoTarget = city.Catalog.GetConstructiveTopology(targetBid);
            Vector3[] fourShotTargets = MakeFourShotCluster(in segsTarget[targetSegIdx]);
            foreach (var tgt in fourShotTargets)
            {
                int prevStampCount = stamps.Count;
                city.ApplyBlastDamage(tgt, splashRadius: 2.8f, rawDamage: 85f, fracs, stamps, breaches, session.State.Terrain);
                for (int si = prevStampCount; si < stamps.Count; si++)
                {
                    session.State.ApplyTerrainStamp(stamps[si], recordInLedger: true);
                }
            }
            Assert.NotEmpty(city.DecomposedWallCells);

            foreach (var kv in city.DecomposedWallCells)
            {
                var segsKv = city.Catalog.GetFortressWallSegments(kv.Key.BuildingId, kv.Key.ZoneIndex);
                var topoKv = city.Catalog.GetConstructiveTopology(kv.Key.BuildingId);
                int auditSegIdx = kv.Key.Kind == ConstructiveMemberKind.CornerQuoinColumn
                    ? (topoKv.TryGetQuoinNode(kv.Key.CornerQuoinIndex, out var qn) ? qn.SegA : 0)
                    : kv.Key.SegIndex;
                if (auditSegIdx < 0 || auditSegIdx >= segsKv.Length) continue;
                ref readonly var s = ref segsKv[auditSegIdx];
                Assert.True(
                    WallCellShockSolver.AuditCellHasNoFloatingPrimitives(
                        recipe, in s, kv.Key, kv.Value, city.DecomposedWallCells, session.State.Terrain, out string reason),
                    reason);
            }
            for (int si = 0; si < segsTarget.Length; si++)
            {
                Assert.True(
                    WallCellShockSolver.AuditSegmentHasNoFloatingIntactCellsOverVoid(
                        recipe, targetBid, targetZone, in segsTarget[si], city.DecomposedWallCells, session.State.Terrain, out string intactReason),
                    intactReason);
            }

            // 2. Generic 6 m tall wall (3 cells high: cv=0,1,2) hit 3x by 105mm at mid-wall y=2.5m (cv=1)
            var tallSeg = new WallBaySegment(
                SegIndex: 0,
                T_U: Vector3.UnitZ,
                N_Out: Vector3.UnitX,
                PlaneD: 0f,
                UMin: 0f,
                UMax: 10f,
                UMinInner: 0f,
                UMaxInner: 10f,
                YBot: 0f,
                YTop: 6f,
                WallThicknessM: 0.68f);

            var cells = new Dictionary<WallCellKey, WallCellState>();
            var updates = new List<WallCellUpdate>();
            for (int shot = 0; shot < 3; shot++)
            {
                WallCellShockSolver.SolveImpact(
                    recipe,
                    999,
                    0,
                    in tallSeg,
                    new Vector3(0f, 2.5f, 5.0f),
                    splashRadius: 2.8f,
                    rawDamage: 85f,
                    terrain: null,
                    cells,
                    updates,
                    out _,
                    out _,
                    out _,
                    out _,
                    out _);
            }
            Assert.NotEmpty(cells);
            Assert.True(cells.Keys.Any(k => k.CellV == 2),
                "Expected upward cross-cell gravity cascade to decompose top wall row (cv=2) above mid-wall breach (cv=1).");
            foreach (var kv in cells)
            {
                Assert.True(
                    WallCellShockSolver.AuditCellHasNoFloatingPrimitives(
                        recipe, in tallSeg, kv.Key, kv.Value, cells, terrain: null, out string reason),
                    reason);
            }
            Assert.True(
                WallCellShockSolver.AuditSegmentHasNoFloatingIntactCellsOverVoid(
                    recipe, 999, 0, in tallSeg, cells, terrain: null, out string tallIntactReason),
                tallIntactReason);
        }

        [Fact]
        public void CoreRaycastAndHasLineOfSight_MatchBox3D_AcrossAll8AnchoredProtrudingTeeth()
        {
            using var session = CreateSionSession();
            var city = session.State.SionCity!;
            var recipe = WallAssemblyRecipe.LoadValereOrThrow();
            FindFortressBreachTarget(city.Catalog, out ushort targetBid, out byte targetZone, out byte eastSegIdx, out Vector3 hitPoint);

            session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, hitPoint.X, hitPoint.Z);

            var segs = city.Catalog.GetFortressWallSegments(targetBid, targetZone);
            Assert.True(segs.Length > eastSegIdx);
            ref readonly var seg = ref segs[eastSegIdx];

            // Pick a pair of adjacent interior cells (cu, cv) and (cu + 1, cv) on the bastion segment
            short midCu = (short)MathF.Floor((0.5f * (seg.UMin + seg.UMax) - 0.5f * recipe.CellWidthM) / recipe.CellWidthM);
            short midCv = (short)MathF.Floor((seg.YBot + 0.5f * (seg.YTop - seg.YBot)) / recipe.CellHeightM);
            var missingKey = new WallCellKey(targetBid, targetZone, eastSegIdx, midCu, midCv);
            var intactRightKey = new WallCellKey(targetBid, targetZone, eastSegIdx, (short)(midCu + 1), midCv);
            Assert.True(seg.OverlapsCell(midCu, midCv, recipe.CellWidthM, recipe.CellHeightM));
            Assert.True(seg.OverlapsCell((short)(midCu + 1), midCv, recipe.CellWidthM, recipe.CellHeightM));
            Assert.False(city.TryGetWallCellState(intactRightKey, out _));

            Assert.True(city.ApplyWallCellMissingMask(in missingKey, ~0UL, WallCellState.HighMaskBits));
            session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 16);
            session.Step();

            int testedTeeth = 0;
            for (int pid = 0; pid < recipe.Primitives.Length; pid++)
            {
                if (!seg.TryClipRightNeighborTooth(recipe, pid, midCu, midCv, out float u0, out float u1, out float y0, out float y1, out _, out _))
                {
                    continue;
                }
                testedTeeth++;
                float uMid = 0.5f * (u0 + u1);
                float yMid = 0.5f * (y0 + y1);
                Vector3 outsidePt = seg.LocalToWorld(uMid, yMid, +2.0f);
                Vector3 insidePt = seg.LocalToWorld(uMid, yMid, -(seg.WallThicknessM + 1.2f));
                Vector3 delta = insidePt - outsidePt;
                float rayLen = delta.Length();
                Vector3 dir = delta / rayLen;

                var boxHit = session.CastWorldRayClosest(outsidePt, delta);
                bool boxBlocked = boxHit.Hit && Box3DPhysicsTileSync.IsBuildingTileStableId(boxHit.StableId);
                bool coreRayBlocked = city.TryRaycastBuildings(
                    outsidePt.X, outsidePt.Y, outsidePt.Z,
                    dir.X, dir.Y, dir.Z,
                    rayLen,
                    out float coreDist);
                bool coreLos = session.HasLineOfSight(
                    outsidePt.X, outsidePt.Y, outsidePt.Z,
                    insidePt.X, insidePt.Y, insidePt.Z);

                Assert.True(boxBlocked, $"Expected Box3D ray to hit protruding tooth pid={pid} ({recipe.Primitives[pid].Role}) at u={uMid:F2}, y={yMid:F2}");
                Assert.True(coreRayBlocked, $"Expected Core TryRaycastBuildings to hit protruding tooth pid={pid} ({recipe.Primitives[pid].Role}) (coreDist={coreDist:F2})");
                Assert.False(coreLos, $"Expected Core HasLineOfSight=false across protruding tooth pid={pid} ({recipe.Primitives[pid].Role})");
            }
            Assert.Equal(8, testedTeeth);
        }

        [Fact]
        public void LargeSegmentMultiBreach_Exceeding40CellsOnTallValereWall_CascadesCleanlyWithZeroFloatingIntactCells()
        {
            using var session = CreateSionSession();
            var city = session.State.SionCity!;
            var recipe = WallAssemblyRecipe.LoadValereOrThrow();

            ushort tallBid = 0;
            byte tallZone = 0;
            byte tallSegIdx = 0;
            float bestArea = 0f;
            for (int bi = 0; bi < city.Catalog.Buildings.Count; bi++)
            {
                var bm = city.Catalog.Buildings[bi];
                var zonesCand = city.Catalog.GetZonesForBuilding(bm.BuildingId);
                for (int zi = 0; zi < zonesCand.Length; zi++)
                {
                    if (zonesCand[zi].Kind != CgaZoneKind.WallBay || zonesCand[zi].MaterialClass != CgaMaterialClass.FortressStone)
                        continue;
                    var segsCand = city.Catalog.GetFortressWallSegments(bm.BuildingId, (byte)zi);
                    for (int si = 0; si < segsCand.Length; si++)
                    {
                        float h = segsCand[si].YTop - segsCand[si].YBot;
                        float w = segsCand[si].UMax - segsCand[si].UMin;
                        if (h >= 5f && w >= 12f && w * h > bestArea)
                        {
                            bestArea = w * h;
                            tallBid = bm.BuildingId;
                            tallZone = (byte)zi;
                            tallSegIdx = (byte)si;
                        }
                    }
                }
            }
            Assert.True(bestArea > 60f, $"Expected tall Sion fortress wall segment, bestArea={bestArea:F1}");
            var segsTall = city.Catalog.GetFortressWallSegments(tallBid, tallZone);
            ref readonly var tallSeg = ref segsTall[tallSegIdx];

            var fracs = new List<BuildingFractureEvent>();
            var stamps = new List<TerrainStampEvent>();
            var breaches = new List<WallBreachEvent>();

            float uSpan = tallSeg.UMax - tallSeg.UMin;
            float hSpan = tallSeg.YTop - tallSeg.YBot;
            float yLow = tallSeg.YBot + hSpan * 0.35f;
            float yMid = tallSeg.YBot + hSpan * 0.65f;
            for (int col = 0; col < 8; col++)
            {
                float u = tallSeg.UMin + uSpan * (0.12f + col * 0.105f);
                Vector3 hitA = tallSeg.LocalToWorld(u, yLow, 0f);
                Vector3 hitB = tallSeg.LocalToWorld(u, yMid, 0f);
                for (int shot = 0; shot < 2; shot++)
                {
                    city.ApplyBlastDamage(hitA, splashRadius: 2.8f, rawDamage: 85f, fracs, stamps, breaches, session.State.Terrain);
                    city.ApplyBlastDamage(hitB, splashRadius: 2.8f, rawDamage: 85f, fracs, stamps, breaches, session.State.Terrain);
                }
            }

            int tallCells = city.DecomposedWallCells.Count(kv => kv.Key.BuildingId == tallBid && kv.Key.ZoneIndex == tallZone && kv.Key.SegIndex == tallSegIdx);
            Assert.True(tallCells > 40, $"Expected > 40 decomposed cells on BID={tallBid} z[{tallZone}] seg[{tallSegIdx}], got {tallCells}");

            foreach (var kv in city.DecomposedWallCells)
            {
                var segs = city.Catalog.GetFortressWallSegments(kv.Key.BuildingId, kv.Key.ZoneIndex);
                ref readonly var s = ref segs[kv.Key.SegIndex];
                Assert.True(
                    WallCellShockSolver.AuditCellHasNoFloatingPrimitives(
                        recipe, in s, kv.Key, kv.Value, city.DecomposedWallCells, session.State.Terrain, out string reason),
                    reason);
            }

            Assert.True(
                WallCellShockSolver.AuditSegmentHasNoFloatingIntactCellsOverVoid(
                    recipe, tallBid, tallZone, in tallSeg, city.DecomposedWallCells, session.State.Terrain, out string intactReason),
                intactReason);
        }

        [Fact]
        public void SegmentCapTriangles_VerticalEndCapsAndHorizontalTopBottomCaps_MapToOwningSegInRenderAndCol()
        {
            using var session = CreateSionSession();
            var city = session.State.SionCity!;
            var catalog = city.Catalog;

            static bool PointInsideSeg(in WallBaySegment seg, in Vector3 p, float dPad, float uPad)
            {
                seg.WorldToLocal(p, out float u, out _, out float d);
                if (d < -seg.WallThicknessM - dPad || d > dPad) return false;
                seg.GetURangeAtDepth(d, out float uLo, out float uHi);
                return u >= uLo - uPad && u <= uHi + uPad;
            }

            static void AuditMeshCaps(
                RcgaTileGeometry tile,
                RcgaBuildingHeader bh,
                in SionCityCatalog.FortressWallZoneData zoneData,
                int vertOff, int idxOff, int triCount, sbyte[] triSegIdx,
                ref int mappedHorizCaps, ref int mappedVertEndCaps, ref int unmappedStrictCapTris)
            {
                var verts = tile.Vertices;
                var indices = tile.Indices;

                for (int t = 0; t < triCount; t++)
                {
                    Vector3 p0 = tile.DecodePosition(in bh, in verts[vertOff + indices[idxOff + t * 3]]);
                    Vector3 p1 = tile.DecodePosition(in bh, in verts[vertOff + indices[idxOff + t * 3 + 1]]);
                    Vector3 p2 = tile.DecodePosition(in bh, in verts[vertOff + indices[idxOff + t * 3 + 2]]);
                    Vector3 cross = Vector3.Cross(p1 - p0, p2 - p0);
                    float len = cross.Length();
                    if (len < 1e-5f) continue;
                    Vector3 faceN = cross / len;
                    Vector3 center = (p0 + p1 + p2) * (1f / 3f);
                    sbyte owner = triSegIdx[t];

                    if (MathF.Abs(faceN.Y) >= 0.30f)
                    {
                        if (owner >= 0)
                        {
                            mappedHorizCaps++;
                        }
                        else
                        {
                            for (int si = 0; si < zoneData.Segments.Length; si++)
                            {
                                ref readonly var seg = ref zoneData.Segments[si];
                                float targetY = faceN.Y > 0f ? seg.YTop : seg.YBot;
                                if (MathF.Abs(center.Y - targetY) <= 0.12f &&
                                    PointInsideSeg(in seg, in p0, 0.12f, 0.14f) &&
                                    PointInsideSeg(in seg, in p1, 0.12f, 0.14f) &&
                                    PointInsideSeg(in seg, in p2, 0.12f, 0.14f))
                                {
                                    unmappedStrictCapTris++;
                                    break;
                                }
                            }
                        }
                    }
                    else
                    {
                        if (owner >= 0)
                        {
                            ref readonly var seg = ref zoneData.Segments[owner];
                            if (MathF.Abs(Vector3.Dot(faceN, seg.N_Out)) < 0.65f)
                            {
                                mappedVertEndCaps++;
                            }
                        }
                        else
                        {
                            for (int si = 0; si < zoneData.Segments.Length; si++)
                            {
                                ref readonly var seg = ref zoneData.Segments[si];
                                float minY = MathF.Min(p0.Y, MathF.Min(p1.Y, p2.Y));
                                float maxY = MathF.Max(p0.Y, MathF.Max(p1.Y, p2.Y));
                                if (MathF.Abs(Vector3.Dot(faceN, seg.N_Out)) < 0.65f &&
                                    minY >= seg.YBot - 0.12f && maxY <= seg.YTop + 0.12f &&
                                    PointInsideSeg(in seg, in p0, 0.12f, 0.14f) &&
                                    PointInsideSeg(in seg, in p1, 0.12f, 0.14f) &&
                                    PointInsideSeg(in seg, in p2, 0.12f, 0.14f))
                                {
                                    unmappedStrictCapTris++;
                                    break;
                                }
                            }
                        }
                    }
                }
            }

            int totalRenderHoriz = 0, totalRenderVertEnd = 0, totalRenderUnmapped = 0;
            int totalColHoriz = 0, totalColVertEnd = 0, totalColUnmapped = 0;
            int auditedZones = 0;

            // Audit all fortress-stone WallBay zones across Sion fortress buildings
            for (int bi = 0; bi < catalog.Buildings.Count; bi++)
            {
                var bm = catalog.Buildings[bi];
                if (bm.MicroZone != CgaMicroZone.Fortress)
                {
                    continue;
                }
                if (!catalog.TryGetTileGeometry(bm.Tx, bm.Tz, out var tile) || tile is null)
                {
                    continue;
                }
                var bh = tile.Buildings[bm.LocalSlot];
                var zones = catalog.GetZonesForBuilding(bm.BuildingId);
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    if (zones[zi].Kind != CgaZoneKind.WallBay ||
                        zones[zi].MaterialClass != CgaMaterialClass.FortressStone ||
                        zones[zi].HasWindowOpenings)
                    {
                        continue;
                    }
                    if (!catalog.TryGetFortressWallZoneData(bm.BuildingId, zi, out var zd) || zd.Segments.Length == 0)
                    {
                        continue;
                    }
                    auditedZones++;
                    var sl = tile.Slices[bh.FirstZoneSliceIndex + zi];
                    AuditMeshCaps(tile, bh, in zd, sl.RenderVertOffset, sl.RenderIndexOffset, sl.RenderIndexCount / 3, zd.RenderTriSegIndex,
                        ref totalRenderHoriz, ref totalRenderVertEnd, ref totalRenderUnmapped);
                    AuditMeshCaps(tile, bh, in zd, sl.ColVertOffset, sl.ColIndexOffset, sl.ColIndexCount / 3, zd.ColTriSegIndex,
                        ref totalColHoriz, ref totalColVertEnd, ref totalColUnmapped);
                }
            }

            Assert.True(auditedZones > 0, "Expected at least one fortress wall zone audited on Sion.");
            Assert.True(totalRenderHoriz > 0, $"Expected > 0 mapped horizontal top/bottom cap tris in RenderTriSegIndex, got {totalRenderHoriz}");
            Assert.True(totalColHoriz > 0, $"Expected > 0 mapped horizontal top/bottom cap tris in ColTriSegIndex, got {totalColHoriz}");
            Assert.True(totalRenderVertEnd > 0, $"Expected > 0 mapped vertical end-cap tris in RenderTriSegIndex, got {totalRenderVertEnd}");
            Assert.True(totalColVertEnd > 0, $"Expected > 0 mapped vertical end-cap tris in ColTriSegIndex, got {totalColVertEnd}");
            Assert.Equal(0, totalRenderUnmapped);
            Assert.Equal(0, totalColUnmapped);

            // Specifically verify a Fortress bastion segment owns horizontal top/bottom caps in BOTH arrays.
            FindFortressBreachTarget(catalog, out ushort capBid, out byte capZone, out byte eastSegIdx, out _);
            var bldgCap = catalog.Buildings[capBid];
            Assert.True(catalog.TryGetTileGeometry(bldgCap.Tx, bldgCap.Tz, out var tileCap));
            Assert.True(catalog.TryGetFortressWallZoneData(capBid, capZone, out var zoneDataCap));
            var bhCap = tileCap!.Buildings[bldgCap.LocalSlot];
            var slCap = tileCap.Slices[bhCap.FirstZoneSliceIndex + capZone];
            int seg4RenderHoriz = 0;
            int seg4ColHoriz = 0;
            for (int t = 0; t < slCap.RenderIndexCount / 3; t++)
            {
                if (zoneDataCap.RenderTriSegIndex[t] != eastSegIdx) continue;
                Vector3 p0 = tileCap.DecodePosition(in bhCap, in tileCap.Vertices[slCap.RenderVertOffset + tileCap.Indices[slCap.RenderIndexOffset + t * 3]]);
                Vector3 p1 = tileCap.DecodePosition(in bhCap, in tileCap.Vertices[slCap.RenderVertOffset + tileCap.Indices[slCap.RenderIndexOffset + t * 3 + 1]]);
                Vector3 p2 = tileCap.DecodePosition(in bhCap, in tileCap.Vertices[slCap.RenderVertOffset + tileCap.Indices[slCap.RenderIndexOffset + t * 3 + 2]]);
                Vector3 cross = Vector3.Cross(p1 - p0, p2 - p0);
                if (cross.Length() >= 1e-5f && MathF.Abs(Vector3.Normalize(cross).Y) >= 0.30f) seg4RenderHoriz++;
            }
            for (int t = 0; t < slCap.ColIndexCount / 3; t++)
            {
                if (zoneDataCap.ColTriSegIndex[t] != eastSegIdx) continue;
                Vector3 p0 = tileCap.DecodePosition(in bhCap, in tileCap.Vertices[slCap.ColVertOffset + tileCap.Indices[slCap.ColIndexOffset + t * 3]]);
                Vector3 p1 = tileCap.DecodePosition(in bhCap, in tileCap.Vertices[slCap.ColVertOffset + tileCap.Indices[slCap.ColIndexOffset + t * 3 + 1]]);
                Vector3 p2 = tileCap.DecodePosition(in bhCap, in tileCap.Vertices[slCap.ColVertOffset + tileCap.Indices[slCap.ColIndexOffset + t * 3 + 2]]);
                Vector3 cross = Vector3.Cross(p1 - p0, p2 - p0);
                if (cross.Length() >= 1e-5f && MathF.Abs(Vector3.Normalize(cross).Y) >= 0.30f) seg4ColHoriz++;
            }
            Assert.True(seg4RenderHoriz >= 4, $"Expected BID={capBid} z[{capZone}] seg[{eastSegIdx}] to own >= 4 top/bottom cap tris in RenderTriSegIndex, got {seg4RenderHoriz}");
            Assert.True(seg4ColHoriz >= 4, $"Expected BID={capBid} z[{capZone}] seg[{eastSegIdx}] to own >= 4 top/bottom cap tris in ColTriSegIndex, got {seg4ColHoriz}");
        }

        [Fact]
        public void CoreVsBox3DRaycastParity_BreachedEndAndTopCells_HaveZeroPhantomCapCardsAndZeroMismatches()
        {
            using var session = CreateSionSession();
            var city = session.State.SionCity!;
            var catalog = city.Catalog;
            var recipe = WallAssemblyRecipe.LoadValereOrThrow();

            FindFortressBreachTarget(catalog, out ushort targetBid, out byte targetZone, out byte eastSegIdx, out Vector3 hitPoint);
            session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, hitPoint.X, hitPoint.Z);

            var segs = catalog.GetFortressWallSegments(targetBid, targetZone);
            ref readonly var seg = ref segs[eastSegIdx];
            seg.GetCellRange(recipe.CellWidthM, recipe.CellHeightM, out short minCu, out short maxCu, out short minCv, out short maxCv);

            // Collapse any zones sitting directly above target zone so downward rays through seg.YTop
            // isolate its own horizontal top-cap triangles cleanly in open air.
            var zonesTarget = catalog.GetZonesForBuilding(targetBid);
            ulong aboveCapMask = 0UL;
            for (int zi = 0; zi < zonesTarget.Length; zi++)
            {
                if (zi != targetZone &&
                    zonesTarget[zi].Kind != CgaZoneKind.Plinth &&
                    zonesTarget[zi].BoundsMax.Y >= seg.YTop - 0.1f)
                {
                    aboveCapMask |= 1UL << zi;
                }
            }
            if (aboveCapMask != 0UL)
            {
                city.ApplyFractureState(targetBid, aboveCapMask, aboveCapMask);
            }

            // Clear the left-end top cell (minCu, maxCv) and adjacent top cell (minCu + 1, maxCv) completely
            // so the horizontal top-cap at seg.YTop must be absent (zero phantom -1 cards).
            var endTopKey = new WallCellKey(targetBid, targetZone, eastSegIdx, minCu, maxCv);
            var midTopKey = new WallCellKey(targetBid, targetZone, eastSegIdx, (short)(minCu + 1), maxCv);
            Assert.True(city.ApplyWallCellMissingMask(in endTopKey, ~0UL, WallCellState.HighMaskBits));
            Assert.True(city.ApplyWallCellMissingMask(in midTopKey, ~0UL, WallCellState.HighMaskBits));

            session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 16);
            session.Step();

            int mismatches = 0;
            int totalRays = 0;
            int voidTopPassCount = 0;
            var mismatchDiag = new System.Text.StringBuilder();

            float endUStart = MathF.Max(minCu * recipe.CellWidthM, MathF.Max(seg.UMin, seg.UMinInner));
            float endUEnd = MathF.Min((minCu + 2) * recipe.CellWidthM, MathF.Min(seg.UMax, seg.UMaxInner));

            // 1. Vertical downward rays from open air above seg.YTop through the removed top cap into the breached top cells.
            var topDiag = new System.Text.StringBuilder();
            for (int iu = 1; iu <= 5; iu++)
            {
                float u = endUStart + (endUEnd - endUStart) * (iu / 6f);
                // Avoid right-neighbor protruding teeth near (minCu + 2) * cw
                if (u > (minCu + 2) * recipe.CellWidthM - 0.35f) continue;
                Vector3 rayStart = seg.LocalToWorld(u, seg.YTop + 0.85f, -0.5f * seg.WallThicknessM);
                Vector3 rayEnd = seg.LocalToWorld(u, MathF.Max(maxCv * recipe.CellHeightM, seg.YBot) + 0.25f, -0.5f * seg.WallThicknessM);
                Vector3 delta = rayEnd - rayStart;
                float rayLen = delta.Length();
                Vector3 dir = delta / rayLen;

                var boxHit = session.CastWorldRayClosest(rayStart, delta);
                bool boxBlocked = boxHit.Hit && Box3DPhysicsTileSync.IsBuildingTileStableId(boxHit.StableId);
                bool coreBlocked = city.TryRaycastBuildings(rayStart.X, rayStart.Y, rayStart.Z, dir.X, dir.Y, dir.Z, rayLen, out float coreT);
                bool coreLos = session.HasLineOfSight(rayStart.X, rayStart.Y, rayStart.Z, rayEnd.X, rayEnd.Y, rayEnd.Z);
                topDiag.AppendLine($"  iu={iu} u={u:F2} startY={rayStart.Y:F2} endY={rayEnd.Y:F2} boxHit={boxBlocked}(frac={boxHit.Fraction:F3}) core={coreBlocked}(t={coreT:F3}) los={coreLos}");

                totalRays++;
                if (boxBlocked != coreBlocked || coreBlocked == coreLos)
                {
                    mismatches++;
                    mismatchDiag.AppendLine($"  top iu={iu} u={u:F2} box={boxBlocked} core={coreBlocked} los={coreLos}");
                }
                if (!boxBlocked && !coreBlocked && coreLos) voidTopPassCount++;
            }
            Assert.True(voidTopPassCount > 0, $"Expected downward rays through breached top cells to pass cleanly with zero phantom top-cap card.\nseg4 y=[{seg.YBot:F2},{seg.YTop:F2}] minCu={minCu} maxCv={maxCv}\n{topDiag}");

            // 2. Above-ground cross-wall rays spanning breached top cells AND intact lower/right cells of seg[4]
            float uSafeMin = MathF.Max(seg.UMin, seg.UMinInner) + 0.25f;
            float uSafeMax = MathF.Min(seg.UMax, seg.UMaxInner) - 0.25f;
            for (int iv = 0; iv <= 7; iv++)
            {
                float y = seg.YBot + 0.35f + (seg.YTop - seg.YBot - 0.70f) * (iv / 7f);
                for (int iu = 0; iu <= 9; iu++)
                {
                    float u = uSafeMin + (uSafeMax - uSafeMin) * (iu / 9f);
                    // Skip exact cell boundaries where floating-point grazing hits depend on micro-epsilon
                    float cellFracU = ((u / recipe.CellWidthM) % 1f + 1f) % 1f;
                    float cellFracY = ((y / recipe.CellHeightM) % 1f + 1f) % 1f;
                    if (cellFracU < 0.08f || cellFracU > 0.92f || cellFracY < 0.08f || cellFracY > 0.92f) continue;

                    Vector3 outsidePt = seg.LocalToWorld(u, y, +2.0f);
                    Vector3 insidePt = seg.LocalToWorld(u, y, -(seg.WallThicknessM + 1.2f));
                    // Skip rays below Valere's steep hillside terrain so terrain does not intercept building parity rays
                    if (outsidePt.Y <= session.State.Terrain.SampleHeight(outsidePt.X, outsidePt.Z) + 0.5f ||
                        insidePt.Y <= session.State.Terrain.SampleHeight(insidePt.X, insidePt.Z) + 0.5f)
                    {
                        continue;
                    }

                    Vector3 delta = insidePt - outsidePt;
                    float rayLen = delta.Length();
                    Vector3 dir = delta / rayLen;

                    var boxHit = session.CastWorldRayClosest(outsidePt, delta);
                    bool boxBlocked = boxHit.Hit && Box3DPhysicsTileSync.IsBuildingTileStableId(boxHit.StableId);
                    bool coreBlocked = city.TryRaycastBuildings(outsidePt.X, outsidePt.Y, outsidePt.Z, dir.X, dir.Y, dir.Z, rayLen, out float coreT);
                    bool coreLos = session.HasLineOfSight(outsidePt.X, outsidePt.Y, outsidePt.Z, insidePt.X, insidePt.Y, insidePt.Z);

                    totalRays++;
                    if (boxBlocked != coreBlocked || coreBlocked == coreLos)
                    {
                        mismatches++;
                        mismatchDiag.AppendLine($"  grid iv={iv} iu={iu} u={u:F2} y={y:F2} boxHit={boxHit.Hit}(bldg={boxBlocked},id={boxHit.StableId},f={boxHit.Fraction:F3}) core={coreBlocked}(t={coreT:F2}) los={coreLos}");
                    }
                }
            }

            // 3. Find a real Sion fortress vertical end-cap triangle, decompose its owning cell, and assert
            //    rays through the removed end-cap plane pass cleanly with zero phantom card & zero Core/Box3D mismatch.
            bool testedVertEndCap = false;
            for (int bi = 0; bi < catalog.Buildings.Count && !testedVertEndCap; bi++)
            {
                var bm = catalog.Buildings[bi];
                if (bm.MicroZone != CgaMicroZone.Fortress) continue;
                if (!catalog.TryGetTileGeometry(bm.Tx, bm.Tz, out var tile) || tile is null) continue;
                var bh = tile.Buildings[bm.LocalSlot];
                var zones = catalog.GetZonesForBuilding(bm.BuildingId);
                for (int zi = 0; zi < zones.Length && !testedVertEndCap; zi++)
                {
                    if (zones[zi].Kind != CgaZoneKind.WallBay ||
                        zones[zi].MaterialClass != CgaMaterialClass.FortressStone ||
                        zones[zi].HasWindowOpenings) continue;
                    if (!catalog.TryGetFortressWallZoneData(bm.BuildingId, zi, out var zd) || zd.Segments.Length == 0) continue;

                    var sl = tile.Slices[bh.FirstZoneSliceIndex + zi];
                    int cTris = sl.ColIndexCount / 3;
                    for (int t = 0; t < cTris && !testedVertEndCap; t++)
                    {
                        sbyte ow = zd.ColTriSegIndex[t];
                        if (ow < 0) continue;
                        Vector3 p0 = tile.DecodePosition(in bh, in tile.Vertices[sl.ColVertOffset + tile.Indices[sl.ColIndexOffset + t * 3]]);
                        Vector3 p1 = tile.DecodePosition(in bh, in tile.Vertices[sl.ColVertOffset + tile.Indices[sl.ColIndexOffset + t * 3 + 1]]);
                        Vector3 p2 = tile.DecodePosition(in bh, in tile.Vertices[sl.ColVertOffset + tile.Indices[sl.ColIndexOffset + t * 3 + 2]]);
                        Vector3 cross = Vector3.Cross(p1 - p0, p2 - p0);
                        float len = cross.Length();
                        if (len < 0.05f) continue;
                        Vector3 fn = cross / len;
                        ref readonly var capSeg = ref zd.Segments[ow];
                        if (MathF.Abs(fn.Y) >= 0.30f || MathF.Abs(Vector3.Dot(fn, capSeg.N_Out)) >= 0.65f) continue;

                        Vector3 capCenter = (p0 + p1 + p2) * (1f / 3f);
                        if (capCenter.Y <= session.State.Terrain.SampleHeight(capCenter.X, capCenter.Z) + 0.5f) continue;
                        bool nearOtherBldg = false;
                        for (int obi = 0; obi < catalog.Buildings.Count; obi++)
                        {
                            var obm = catalog.Buildings[obi];
                            if (obm.BuildingId == bm.BuildingId) continue;
                            if (capCenter.X >= obm.BoundsMin.X - 0.5f && capCenter.X <= obm.BoundsMax.X + 0.5f &&
                                capCenter.Y >= obm.BoundsMin.Y - 0.5f && capCenter.Y <= obm.BoundsMax.Y + 0.5f &&
                                capCenter.Z >= obm.BoundsMin.Z - 0.5f && capCenter.Z <= obm.BoundsMax.Z + 0.5f)
                            {
                                nearOtherBldg = true;
                                break;
                            }
                        }
                        if (nearOtherBldg) continue;
                        capSeg.WorldToLocal(capCenter, out float cuVal, out float cyVal, out _);
                        short cellU = (short)MathF.Floor(cuVal / recipe.CellWidthM);
                        short cellV = (short)MathF.Floor(cyVal / recipe.CellHeightM);
                        if (!capSeg.OverlapsCell(cellU, cellV, recipe.CellWidthM, recipe.CellHeightM)) continue;

                        session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, capCenter.X, capCenter.Z);

                        // Isolate zone zi on bm.BuildingId so adjacent zones cannot mask the end-cap raycast.
                        ulong allZoneMask = zones.Length == 64 ? ulong.MaxValue : ((1UL << zones.Length) - 1UL);
                        ulong otherZonesMask = allZoneMask & ~(1UL << zi);
                        if (otherZonesMask != 0UL)
                        {
                            city.ApplyFractureState(bm.BuildingId, otherZonesMask, otherZonesMask);
                        }
                        session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 16);
                        session.Step();

                        // Shoot a short ray right across the vertical end-cap plane (from +0.30m outside to -0.15m inside).
                        // Before breach, BOTH Box3D and Core must hit the intact vertical end-cap.
                        Vector3 rA = capCenter + fn * 0.30f;
                        Vector3 rB = capCenter - fn * 0.15f;
                        Vector3 rDelta = rB - rA;
                        float rLen = rDelta.Length();
                        Vector3 rDir = rDelta / rLen;

                        var preBoxHit = session.CastWorldRayClosest(rA, rDelta);
                        bool preBoxBlk = preBoxHit.Hit && Box3DPhysicsTileSync.IsBuildingTileStableId(preBoxHit.StableId);
                        bool preCoreBlk = city.TryRaycastBuildings(rA.X, rA.Y, rA.Z, rDir.X, rDir.Y, rDir.Z, rLen, out _);
                        if (!preBoxBlk || !preCoreBlk) continue;

                        // Now clear all cells of capSeg so the entire segment (including its vertical end-cap) is removed.
                        capSeg.GetCellRange(recipe.CellWidthM, recipe.CellHeightM, out short cMinU, out short cMaxU, out short cMinV, out short cMaxV);
                        for (short cv = cMinV; cv <= cMaxV; cv++)
                        {
                            for (short cu = cMinU; cu <= cMaxU; cu++)
                            {
                                if (!capSeg.OverlapsCell(cu, cv, recipe.CellWidthM, recipe.CellHeightM)) continue;
                                var k = new WallCellKey(bm.BuildingId, (byte)zi, (byte)ow, cu, cv);
                                city.ApplyWallCellMissingMask(in k, ~0UL, WallCellState.HighMaskBits);
                            }
                        }
                        session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 16);
                        session.Step();

                        var bHit = session.CastWorldRayClosest(rA, rDelta);
                        bool bBlk = bHit.Hit && Box3DPhysicsTileSync.IsBuildingTileStableId(bHit.StableId);
                        bool cBlk = city.TryRaycastBuildings(rA.X, rA.Y, rA.Z, rDir.X, rDir.Y, rDir.Z, rLen, out _);
                        bool cLos = session.HasLineOfSight(rA.X, rA.Y, rA.Z, rB.X, rB.Y, rB.Z);

                        totalRays++;
                        if (bBlk != cBlk || cBlk == cLos)
                        {
                            mismatches++;
                            mismatchDiag.AppendLine($"  endcap BID={bm.BuildingId} z[{zi}] seg[{ow}] bBlk={bBlk} cBlk={cBlk} cLos={cLos} rA.Y={rA.Y:F2}(terr={session.State.Terrain.SampleHeight(rA.X, rA.Z):F2})");
                        }
                        Assert.False(bBlk, $"Expected removed vertical end-cap on BID={bm.BuildingId} z[{zi}] seg[{ow}] to have zero phantom card in Box3D.");
                        Assert.False(cBlk, $"Expected removed vertical end-cap on BID={bm.BuildingId} z[{zi}] seg[{ow}] to have zero phantom card in Core.");
                        testedVertEndCap = true;
                    }
                }
            }

            Assert.True(testedVertEndCap, "Expected at least one vertical end-cap raycast parity check on a Sion fortress wall.");
            Assert.True(totalRays >= 25, $"Expected >= 25 parity rays tested, got {totalRays}");
            Assert.True(mismatches == 0, $"Expected 0 Core/Box3D parity mismatches, got {mismatches}:\n{mismatchDiag}");
        }

        [Fact]
        public void FourShotValereBreach_EmitsZeroScorchOverRubbleTalus_AndUsesWallAlignedOutwardTalus()
        {
            using var session = CreateSionSession();
            var city = session.State.SionCity!;
            var fracs = new List<BuildingFractureEvent>();
            var stamps = new List<TerrainStampEvent>();
            var breaches = new List<WallBreachEvent>();

            FindFortressBreachTarget(city.Catalog, out ushort targetBid, out byte targetZone, out byte eastSegIdx, out _);
            var segsTarget = city.Catalog.GetFortressWallSegments(targetBid, targetZone);
            ref readonly var seg4 = ref segsTarget[eastSegIdx];
            Vector3[] fourShotTargets = MakeFourShotCluster(in seg4);
            foreach (var tgt in fourShotTargets)
            {
                int prevStampCount = stamps.Count;
                city.ApplyBlastDamage(tgt, splashRadius: 2.8f, rawDamage: 85f, fracs, stamps, breaches, session.State.Terrain);
                for (int si = prevStampCount; si < stamps.Count; si++)
                {
                    session.State.ApplyTerrainStamp(stamps[si], recordInLedger: true);
                }
            }

            var talusStamps = stamps.Where(s => s.Kind == (byte)TerrainStampKind.RubbleTalus).ToList();
            var scorchStamps = stamps.Where(s => s.Kind == (byte)TerrainStampKind.Scorch).ToList();

            Assert.NotEmpty(talusStamps);
            Assert.Empty(scorchStamps);

            float expectedYaw = MathF.Atan2(seg4.N_Out.Z, seg4.N_Out.X);

            float maxActualDelta = 0f;
            foreach (var ts in talusStamps)
            {
                Assert.InRange(ts.Radius, 2.8f, 6.4f);
                Assert.InRange(ts.Depth, 0.15f, 0.90f);
                Assert.Equal(expectedYaw, ts.Yaw, precision: 4);

                seg4.WorldToLocal(new Vector3(ts.X, seg4.YBot, ts.Z), out _, out _, out float dOut);
                Assert.Equal(1.65f, dOut, precision: 2);

                float localDelta = session.State.Terrain.SampleDeltaHeight(ts.X, ts.Z);
                if (localDelta > maxActualDelta) maxActualDelta = localDelta;
                Assert.True(localDelta <= 1.10f + 1e-4f, $"Expected local talus height delta <= 1.10m, got {localDelta:F3}m");
            }
            Assert.InRange(maxActualDelta, 0.32f, 1.10f + 1e-4f);
        }

        [Fact]
        public void AllSionFortressZones_RenderAndColTriSegIndexMatchExactly_AndDemolishingBid451Z2Seg2LeavesZeroInvisibleWall()
        {
            using var session = CreateSionSession();
            var city = session.State.SionCity!;
            var catalog = city.Catalog;
            var recipe = WallAssemblyRecipe.LoadValereOrThrow();

            int equalTriZones = 0;
            int totalMismatches = 0;
            var mismatchSample = new System.Text.StringBuilder();

            for (int bi = 0; bi < catalog.Buildings.Count; bi++)
            {
                var bm = catalog.Buildings[bi];
                if (!catalog.TryGetTileGeometry(bm.Tx, bm.Tz, out var tile) || tile is null)
                {
                    continue;
                }
                var bh = tile.Buildings[bm.LocalSlot];
                var zones = catalog.GetZonesForBuilding(bm.BuildingId);
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    if (zones[zi].Kind != CgaZoneKind.WallBay ||
                        zones[zi].MaterialClass != CgaMaterialClass.FortressStone ||
                        zones[zi].HasWindowOpenings)
                    {
                        continue;
                    }
                    if (!catalog.TryGetFortressWallZoneData(bm.BuildingId, zi, out var zd) || zd.Segments.Length == 0)
                    {
                        continue;
                    }
                    var sl = tile.Slices[bh.FirstZoneSliceIndex + zi];
                    int rTris = sl.RenderIndexCount / 3;
                    int cTris = sl.ColIndexCount / 3;
                    if (rTris != cTris)
                    {
                        continue;
                    }
                    equalTriZones++;
                    for (int t = 0; t < rTris; t++)
                    {
                        if (zd.RenderTriSegIndex[t] != zd.ColTriSegIndex[t])
                        {
                            totalMismatches++;
                            if (totalMismatches <= 10)
                            {
                                mismatchSample.AppendLine($"  BID={bm.BuildingId} z[{zi}] tri[{t}]: render={zd.RenderTriSegIndex[t]} col={zd.ColTriSegIndex[t]}");
                            }
                        }
                    }
                }
            }

            Assert.True(equalTriZones >= 500, $"Expected >= 500 Sion fortress zones with rTris==cTris audited, got {equalTriZones}");
            Assert.True(totalMismatches == 0, $"Expected 0 RenderTriSegIndex vs ColTriSegIndex mismatches across {equalTriZones} zones, got {totalMismatches}:\n{mismatchSample}");

            // Negative probe: demolish a Fortress WallBay segment completely and assert ZERO invisible collision wall remains.
            FindFortressBreachTarget(catalog, out ushort demoBid, out byte demoZone, out byte demoSegIdx, out _);
            Assert.True(catalog.TryGetFortressWallZoneData(demoBid, demoZone, out var zd2));
            ref readonly var seg2 = ref zd2.Segments[demoSegIdx];

            // Collapse all zones of demoBid except demoZone so rays strictly test demoSegIdx
            var zonesDemo = catalog.GetZonesForBuilding(demoBid);
            ulong allMask = zonesDemo.Length == 64 ? ulong.MaxValue : ((1UL << zonesDemo.Length) - 1UL);
            city.ApplyFractureState(demoBid, allMask & ~(1UL << demoZone), allMask & ~(1UL << demoZone));

            seg2.GetCellRange(recipe.CellWidthM, recipe.CellHeightM, out short minCu, out short maxCu, out short minCv, out short maxCv);
            for (short cv = minCv; cv <= maxCv; cv++)
            {
                for (short cu = minCu; cu <= maxCu; cu++)
                {
                    if (!seg2.OverlapsCell(cu, cv, recipe.CellWidthM, recipe.CellHeightM)) continue;
                    var key = new WallCellKey(demoBid, demoZone, demoSegIdx, cu, cv);
                    city.ApplyWallCellMissingMask(in key, ~0UL, WallCellState.HighMaskBits);
                }
            }

            float uMid = 0.5f * (MathF.Max(seg2.UMin, seg2.UMinInner) + MathF.Min(seg2.UMax, seg2.UMaxInner));
            float yMid = MathF.Max(seg2.YTop - 1.0f, 0.5f * (seg2.YBot + seg2.YTop));
            Vector3 pOut = seg2.LocalToWorld(uMid, yMid, +1.5f);
            Vector3 pIn = seg2.LocalToWorld(uMid, yMid, -(seg2.WallThicknessM + 1.0f));
            session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, pOut.X, pOut.Z);
            session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 16);
            session.Step();

            Vector3 delta = pIn - pOut;
            float rayLen = delta.Length();
            Vector3 dir = delta / rayLen;
            var boxHit = session.CastWorldRayClosest(pOut, delta);
            bool boxBlocked = boxHit.Hit && Box3DPhysicsTileSync.IsBuildingTileStableId(boxHit.StableId);
            bool coreBlocked = city.TryRaycastBuildings(pOut.X, pOut.Y, pOut.Z, dir.X, dir.Y, dir.Z, rayLen, out _);

            Assert.False(boxBlocked, "Expected demolished BID=451 z[2] seg[2] to leave zero invisible Box3D wall.");
            Assert.False(coreBlocked, "Expected demolished BID=451 z[2] seg[2] to leave zero invisible Core wall.");
        }

        [Fact]
        public void BreachedValereMiterCorner_SealsIntactNeighborSeg7_WithCoreVsBox3DRaycastParityWithin1cm()
        {
            using var session = CreateSionSession();
            var city = session.State.SionCity!;
            var catalog = city.Catalog;

            FindFortressBreachTarget(catalog, out ushort miterBid, out byte miterZone, out byte eastSegIdx, out Vector3 miterHit, requireCornerNeighbor: true);
            session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, miterHit.X, miterHit.Z);

            Assert.True(catalog.TryGetFortressWallZoneData(miterBid, miterZone, out var zd));
            int nbrSegIdx = zd.SegCornerNeighborMin[eastSegIdx];
            Assert.True(nbrSegIdx >= 0, $"Expected intact neighbor segment meeting bastion seg[{eastSegIdx}] UMin miter seam, got {nbrSegIdx}");

            var fracs = new List<BuildingFractureEvent>();
            var stamps = new List<TerrainStampEvent>();
            var breaches = new List<WallBreachEvent>();
            ref readonly var segEast = ref zd.Segments[eastSegIdx];
            foreach (var tgt in MakeFourShotCluster(in segEast))
            {
                city.ApplyBlastDamage(tgt, splashRadius: 2.8f, rawDamage: 85f, fracs, stamps, breaches, session.State.Terrain);
            }
            session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 16);
            session.Step();

            ref readonly var segNbr = ref zd.Segments[nbrSegIdx];
            float yMidN = segNbr.YBot + 0.5f * (segNbr.YTop - segNbr.YBot);
            Vector3 cornerPt = segEast.LocalToWorld(segEast.UMin, yMidN, 0.0f);
            Vector3 camOrigin = cornerPt + Vector3.Normalize(segEast.N_Out + segNbr.N_Out) * 10.0f;
            Vector3[] probeTargets =
            {
                segNbr.LocalToWorld(0.5f * (segNbr.UMin + segNbr.UMax), yMidN, 0.0f),
                segNbr.LocalToWorld(0.5f * (segNbr.UMin + segNbr.UMax), MathF.Min(segNbr.YTop - 0.5f, yMidN + 1.5f), 0.0f),
            };

            foreach (var target in probeTargets)
            {
                Vector3 dir = Vector3.Normalize(target - camOrigin);
                const float maxDist = 25.0f;
                Vector3 delta = dir * maxDist;

                var boxHit = session.CastWorldRayClosest(camOrigin, delta);
                bool boxHitBldg = boxHit.Hit && Box3DPhysicsTileSync.IsBuildingTileStableId(boxHit.StableId);
                float boxDist = boxHit.Fraction * maxDist;
                bool coreHit = city.TryRaycastBuildings(camOrigin.X, camOrigin.Y, camOrigin.Z, dir.X, dir.Y, dir.Z, maxDist, out float coreDist);

                Assert.True(boxHitBldg, $"Expected Box3D ray toward {target} to hit sealed miter/wall.");
                Assert.True(coreHit, $"Expected Core ray toward {target} to hit sealed miter/wall.");
                Assert.True(
                    MathF.Abs(boxDist - coreDist) < 0.01f,
                    $"Expected Core vs Box3D hit distance parity < 0.01m toward {target}, got box={boxDist:F4}m core={coreDist:F4}m (diff={MathF.Abs(boxDist - coreDist):F4}m)");
            }
        }

        [Fact]
        public void ColdReloadRubbleCap_FourShotsPlusReloadPlusFifthShot_StaysWithin110cmCeiling()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "rtd-cut18a3-rubblecap-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string scarPath = Path.Combine(tempDir, "valere_rubble_cap.cultcache");

            try
            {
                float talusX = 0f;
                float talusZ = 0f;

                using (var host1 = new ServerMatchHost(
                    IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Sion,
                    autoRestartSec: 0, scarFilePath: scarPath, persistScars: true))
                {
                    var state1 = host1.Session.State;
                    var city1 = state1.SionCity!;
                    var fracs = new List<BuildingFractureEvent>();
                    var stamps = new List<TerrainStampEvent>();
                    var breaches = new List<WallBreachEvent>();

                    FindFortressBreachTarget(city1.Catalog, out ushort cBid, out byte cZone, out byte cSeg, out _);
                    var segsC = city1.Catalog.GetFortressWallSegments(cBid, cZone);
                    Vector3[] fourShotTargets = MakeFourShotCluster(in segsC[cSeg]);
                    Vector3 fifthShotTarget = segsC[cSeg].LocalToWorld(
                        0.5f * (segsC[cSeg].UMin + segsC[cSeg].UMax),
                        MathF.Min(segsC[cSeg].YTop - 0.6f, segsC[cSeg].YBot + 0.72f * (segsC[cSeg].YTop - segsC[cSeg].YBot)),
                        0.0f);
                    foreach (var tgt in fourShotTargets)
                    {
                        stamps.Clear();
                        breaches.Clear();
                        city1.ApplyBlastDamage(tgt, splashRadius: 2.8f, rawDamage: 85f, fracs, stamps, breaches, state1.Terrain);
                        foreach (var b in breaches)
                        {
                            var (mLo, mHi) = WallCellState.UnpackMissing11Bytes(b.MissingMask11);
                            state1.ScarLedger.RecordWallCellState(new WallCellKey(b.BuildingId, b.ZoneIndex, b.SegIndex, b.CellU, b.CellV), mLo, mHi);
                        }
                        foreach (var s in stamps)
                        {
                            state1.ApplyTerrainStamp(s, recordInLedger: true);
                            if (s.Kind == (byte)TerrainStampKind.RubbleTalus)
                            {
                                talusX = s.X;
                                talusZ = s.Z;
                            }
                        }
                    }

                    Assert.True(talusX != 0f);
                    // Persist scars via ResetMatch
                    host1.ResetMatch(43, ArenaMapKind.Sion, startInLobby: false);
                    _ = fifthShotTarget;
                }

                // Cold reload on host2 (fresh SionCityDestructionState, zero in-memory rubble counters!) + 5th shot
                using (var host2 = new ServerMatchHost(
                    IPAddress.Loopback, 0, seed: 44, ArenaMapKind.Sion,
                    autoRestartSec: 0, scarFilePath: scarPath, persistScars: true))
                {
                    var state2 = host2.Session.State;
                    var city2 = state2.SionCity!;
                    var fracs = new List<BuildingFractureEvent>();
                    var stamps = new List<TerrainStampEvent>();
                    var breaches = new List<WallBreachEvent>();

                    FindFortressBreachTarget(city2.Catalog, out ushort cBid2, out byte cZone2, out byte cSeg2, out _);
                    var segsC2 = city2.Catalog.GetFortressWallSegments(cBid2, cZone2);
                    Vector3 fifthShot = segsC2[cSeg2].LocalToWorld(
                        0.5f * (segsC2[cSeg2].UMin + segsC2[cSeg2].UMax),
                        MathF.Min(segsC2[cSeg2].YTop - 0.6f, segsC2[cSeg2].YBot + 0.72f * (segsC2[cSeg2].YTop - segsC2[cSeg2].YBot)),
                        0.0f);
                    city2.ApplyBlastDamage(fifthShot, splashRadius: 2.8f, rawDamage: 85f, fracs, stamps, breaches, state2.Terrain);
                    foreach (var s in stamps)
                    {
                        state2.ApplyTerrainStamp(s, recordInLedger: true);
                    }

                    float finalDelta = state2.Terrain.SampleDeltaHeight(talusX, talusZ);
                    Assert.True(finalDelta <= 1.10f + 1e-4f, $"Expected persisted TerrainField delta <= 1.10m after cold reload + 5th shot, got {finalDelta:F3}m");

                    // Also sum uncapped Rubble brush contributions at (talusX, talusZ) to ensure GPU terrain never buries stones
                    float rawRubbleSum = 0f;
                    foreach (var br in state2.Terrain.Brushes)
                    {
                        if (br.Kind == TerrainBrushKind.Rubble)
                        {
                            rawRubbleSum += TerrainField.EvaluateBrushHeight(in br, talusX, talusZ);
                        }
                    }
                    Assert.True(rawRubbleSum <= 1.10f + 1e-4f, $"Expected uncapped Rubble brush sum <= 1.10m after cold reload + 5th shot, got {rawRubbleSum:F3}m");
                }
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void SplitMiterEndpointCell_Bid451Z11Seg6_HasVisualCoreAndBox3DParity_AndSeg0EmitsMiterCapOnOuterBreach()
        {
            using var session = CreateSionSession();
            var city = session.State.SionCity!;
            var catalog = city.Catalog;
            var recipe = WallAssemblyRecipe.LoadValereOrThrow();

            // Scan Sion FortressStone WallBay zones for a genuine split-miter endpoint cell (cuOuterMax != cuInnerMax)
            ushort splitBid = 0;
            byte splitZone = 0;
            byte eastSegIdx = 0;
            SionCityCatalog.FortressWallZoneData zd = default;
            bool foundSplit = false;
            for (int bi = 0; bi < catalog.Buildings.Count && !foundSplit; bi++)
            {
                var bm = catalog.Buildings[bi];
                if (bm.MicroZone != CgaMicroZone.Fortress) continue;
                var zSpan = catalog.GetZonesForBuilding(bm.BuildingId);
                for (int zi = 0; zi < zSpan.Length && !foundSplit; zi++)
                {
                    if (zSpan[zi].Kind != CgaZoneKind.WallBay || zSpan[zi].MaterialClass != CgaMaterialClass.FortressStone || zSpan[zi].HasWindowOpenings) continue;
                    if (!catalog.TryGetFortressWallZoneData(bm.BuildingId, zi, out var candZd)) continue;
                    for (int si = 0; si < candZd.Segments.Length; si++)
                    {
                        ref readonly var s = ref candZd.Segments[si];
                        if (s.YTop - s.YBot < 4.0f || s.UMax - s.UMin < 4.0f) continue;
                        short cOut = (short)MathF.Floor(s.UMax / recipe.CellWidthM);
                        short cIn = (short)MathF.Floor(s.UMaxInner / recipe.CellWidthM);
                        if (cOut != cIn && s.UMax > s.UMaxInner + 0.15f)
                        {
                            splitBid = bm.BuildingId;
                            splitZone = (byte)zi;
                            eastSegIdx = (byte)si;
                            zd = candZd;
                            foundSplit = true;
                            break;
                        }
                    }
                }
            }
            Assert.True(foundSplit, "Expected at least one FortressStone split-miter endpoint cell in Sion.");
            ref readonly var eastSeg = ref zd.Segments[eastSegIdx];
            float yProbe = eastSeg.YBot + 0.5f * (eastSeg.YTop - eastSeg.YBot);
            short cvProbe = (short)MathF.Floor(yProbe / recipe.CellHeightM);
            Vector3 segMidW = eastSeg.LocalToWorld(0.5f * (eastSeg.UMin + eastSeg.UMax), yProbe, 0f);
            session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, segMidW.X, segMidW.Z);

            short cuOuterMax = (short)MathF.Floor(eastSeg.UMax / recipe.CellWidthM);
            short cuInnerMax = (short)MathF.Floor(eastSeg.UMaxInner / recipe.CellWidthM);
            Assert.NotEqual(cuOuterMax, cuInnerMax); // Split-miter endpoint cell

            // Verify exact cross-section of intact outer wedge cuOuterMax has >= 3 verts and never extends past UMaxInner
            Span<Vector2> wedgePoly = stackalloc Vector2[8];
            int wedgeCount = SionCityCatalog.TryGetIntactCellCrossSection(in eastSeg, cuOuterMax, recipe.CellWidthM, wedgePoly);
            Assert.True(wedgeCount >= 3, $"Expected non-degenerate wedge cross-section for split-miter cell cu={cuOuterMax}, got {wedgeCount}");
            for (int i = 0; i < wedgeCount; i++)
            {
                Assert.InRange(wedgePoly[i].X, cuOuterMax * recipe.CellWidthM - 1e-4f, (cuOuterMax + 1) * recipe.CellWidthM + 1e-4f);
            }

            // Decompose inner neighbor (cuInnerMax, cvProbe) while keeping outer wedge (cuOuterMax, cvProbe) intact
            var innerKey = new WallCellKey(splitBid, splitZone, eastSegIdx, cuInnerMax, cvProbe);
            Assert.True(city.ApplyWallCellMissingMask(in innerKey, ~0UL, WallCellState.HighMaskBits));
            session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 16);
            session.Step();

            float[] probeUs = { cuOuterMax * recipe.CellWidthM + 0.05f, MathF.Min(eastSeg.UMax - 0.04f, cuOuterMax * recipe.CellWidthM + 0.15f) };
            foreach (float uProbe in probeUs)
            {
                Vector3 outsidePt = eastSeg.LocalToWorld(uProbe, yProbe, +2.0f);
                Vector3 insidePt = eastSeg.LocalToWorld(uProbe, yProbe, -(eastSeg.WallThicknessM + 1.0f));
                Vector3 delta = insidePt - outsidePt;
                float rayLen = delta.Length();
                Vector3 dir = delta / rayLen;

                var boxHit = session.CastWorldRayClosest(outsidePt, delta);
                bool boxHitBldg = boxHit.Hit && Box3DPhysicsTileSync.IsBuildingTileStableId(boxHit.StableId);
                float boxDist = boxHit.Fraction * rayLen;
                bool coreHit = city.TryRaycastBuildings(outsidePt.X, outsidePt.Y, outsidePt.Z, dir.X, dir.Y, dir.Z, rayLen, out float coreDist);

                Assert.True(boxHitBldg, $"Expected Box3D ray at split-miter outer wedge u={uProbe:F2} to HIT visibly solid stone wall.");
                Assert.True(coreHit, $"Expected Core ray at split-miter outer wedge u={uProbe:F2} to HIT visibly solid stone wall.");
                Assert.True(MathF.Abs(boxDist - coreDist) < 0.01f, $"Expected Box3D/Core parity < 0.01m at u={uProbe:F2}, got box={boxDist:F4}m core={coreDist:F4}m");
            }

            // Part B: Check multi-cell split miter if present on the same zone
            int splitSegIdx = -1;
            bool splitIsMaxEnd = false;
            for (int si = 0; si < zd.Segments.Length; si++)
            {
                ref readonly var s = ref zd.Segments[si];
                if (zd.SegCornerNeighborMin[si] != -2 && MathF.Abs(s.UMin - s.UMinInner) > 2.0f)
                {
                    splitSegIdx = si;
                    splitIsMaxEnd = false;
                    break;
                }
                if (zd.SegCornerNeighborMax[si] != -2 && MathF.Abs(s.UMax - s.UMaxInner) > 2.0f)
                {
                    splitSegIdx = si;
                    splitIsMaxEnd = true;
                    break;
                }
            }
            if (splitSegIdx < 0) return;
            ref readonly var seg0 = ref zd.Segments[splitSegIdx];
            short seg0CuOut = (short)MathF.Floor(((splitIsMaxEnd ? seg0.UMax - 1e-4f : seg0.UMin)) / recipe.CellWidthM);
            short seg0CuIn = (short)MathF.Floor(((splitIsMaxEnd ? seg0.UMaxInner - 1e-4f : seg0.UMinInner)) / recipe.CellWidthM);
            Assert.NotEqual(seg0CuOut, seg0CuIn);

            Assert.True(SionCityCatalog.TryGetBreachedMiterCapSpan(in seg0, isMaxEnd: splitIsMaxEnd, seg0CuOut, recipe.CellWidthM, out Vector2 capA, out Vector2 capB));
            var outerBreachKey = new WallCellKey(splitBid, splitZone, (byte)splitSegIdx, seg0CuOut, cvProbe);
            Assert.True(city.ApplyWallCellMissingMask(in outerBreachKey, ~0UL, WallCellState.HighMaskBits));
            session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 16);
            session.Step();

            Vector2 capMid = 0.5f * (capA + capB);
            Vector2 edge = capB - capA;
            Vector3 capNormal = Vector3.Normalize(seg0.T_U * (-edge.Y) + seg0.N_Out * edge.X);
            Vector3 expectedIntoBreach = splitIsMaxEnd ? -seg0.T_U : seg0.T_U;
            if (Vector3.Dot(capNormal, expectedIntoBreach) < 0f) capNormal = -capNormal;
            Vector3 capWorld = seg0.LocalToWorld(capMid.X, yProbe, capMid.Y);
            Vector3 rayFrom = capWorld + capNormal * 0.45f;
            Vector3 rayTo = capWorld - capNormal * 0.20f;
            Vector3 capDelta = rayTo - rayFrom;
            float capRayLen = capDelta.Length();
            Vector3 capDir = capDelta / capRayLen;

            var capBoxHit = session.CastWorldRayClosest(rayFrom, capDelta);
            bool capBoxBldg = capBoxHit.Hit && Box3DPhysicsTileSync.IsBuildingTileStableId(capBoxHit.StableId);
            float capBoxDist = capBoxHit.Fraction * capRayLen;
            bool capCoreHit = city.TryRaycastBuildings(rayFrom.X, rayFrom.Y, rayFrom.Z, capDir.X, capDir.Y, capDir.Z, capRayLen, out float capCoreDist);

            Assert.True(capBoxBldg, $"Expected Box3D ray into breached outer split-miter cell cu={seg0CuOut} on seg[{splitSegIdx}] to hit closing miter cap.");
            Assert.True(capCoreHit, $"Expected Core ray into breached outer split-miter cell cu={seg0CuOut} on seg[{splitSegIdx}] to hit closing miter cap.");
            Assert.True(MathF.Abs(capBoxDist - capCoreDist) < 0.01f, $"Expected Box3D/Core parity < 0.01m on split-miter cap, got box={capBoxDist:F4}m core={capCoreDist:F4}m");
        }

        [Fact]
        public void RubbleHeadroomCap_IgnoresOverlappingCraterAndSimultaneousCornerStamps()
        {
            // Part A: Deep overlapping -1.50 m crater under breach must NOT let subsequent RubbleTalus bypass 1.10 m ceiling.
            using (var session = CreateSionSession())
            {
                var city = session.State.SionCity!;
                var terrain = session.State.Terrain;
                var fracs = new List<BuildingFractureEvent>();
                var stamps = new List<TerrainStampEvent>();
                var breaches = new List<WallBreachEvent>();

                float talusX = 0f, talusZ = 0f;
                Vector3[] firstTwo =
                {
                    new(183.55f, 115.50f, -257.60f),
                    new(183.62f, 115.20f, -256.80f),
                };
                foreach (var tgt in firstTwo)
                {
                    stamps.Clear();
                    city.ApplyBlastDamage(tgt, splashRadius: 2.8f, rawDamage: 85f, fracs, stamps, breaches, terrain);
                    foreach (var s in stamps)
                    {
                        session.State.ApplyTerrainStamp(s, recordInLedger: true);
                        if (s.Kind == (byte)TerrainStampKind.RubbleTalus)
                        {
                            talusX = s.X;
                            talusZ = s.Z;
                        }
                    }
                }
                Assert.True(talusX != 0f);

                // Stamp a deep -1.50 m crater directly onto (talusX, talusZ) so net SampleDeltaHeight goes negative!
                terrain.StampCrater(talusX, talusZ, radius: 4.5f, depth: 1.50f);
                Assert.True(terrain.SampleDeltaHeight(talusX, talusZ) < 0f);

                // Fire 2 more 105mm shots on the same bastion; rubble headroom must ignore the crater!
                Vector3[] nextTwo =
                {
                    new(183.52f, 116.60f, -257.40f),
                    new(183.55f, 114.20f, -257.10f),
                };
                foreach (var tgt in nextTwo)
                {
                    stamps.Clear();
                    city.ApplyBlastDamage(tgt, splashRadius: 2.8f, rawDamage: 85f, fracs, stamps, breaches, terrain);
                    foreach (var s in stamps)
                    {
                        session.State.ApplyTerrainStamp(s, recordInLedger: true);
                    }
                }

                float rawRubbleSum = 0f;
                foreach (var br in terrain.Brushes)
                {
                    if (br.Kind == TerrainBrushKind.Rubble)
                    {
                        rawRubbleSum += TerrainField.EvaluateBrushHeight(in br, talusX, talusZ);
                    }
                }
                Assert.True(rawRubbleSum <= 1.15f + 1e-4f, $"Expected raw Rubble brush sum <= 1.15m despite overlapping -1.50m crater, got {rawRubbleSum:F3}m");
            }

            // Part B: Simultaneous multi-blast same-tick stamps queued into one outRubbleStamps list before TerrainField updates
            using (var session2 = CreateSionSession())
            {
                var city2 = session2.State.SionCity!;
                var terrain2 = session2.State.Terrain;
                var fracs = new List<BuildingFractureEvent>();
                var pendingStamps = new List<TerrainStampEvent>();
                var breaches = new List<WallBreachEvent>();

                // Batch 4 shots into pendingStamps WITHOUT applying to terrain2 between calls
                Vector3[] batchedShots =
                {
                    new(183.55f, 115.50f, -257.60f),
                    new(183.55f, 115.80f, -257.50f),
                    new(183.55f, 116.20f, -257.60f),
                    new(183.55f, 114.60f, -257.50f),
                };
                foreach (var tgt in batchedShots)
                {
                    city2.ApplyBlastDamage(tgt, splashRadius: 2.8f, rawDamage: 85f, fracs, pendingStamps, breaches, terrain2);
                }

                float tx = 0f, tz = 0f;
                foreach (var s in pendingStamps)
                {
                    session2.State.ApplyTerrainStamp(s, recordInLedger: true);
                    if (s.Kind == (byte)TerrainStampKind.RubbleTalus)
                    {
                        tx = s.X;
                        tz = s.Z;
                    }
                }
                Assert.True(tx != 0f);

                float batchedRubbleSum = 0f;
                foreach (var br in terrain2.Brushes)
                {
                    if (br.Kind == TerrainBrushKind.Rubble)
                    {
                        batchedRubbleSum += TerrainField.EvaluateBrushHeight(in br, tx, tz);
                    }
                }
                Assert.True(batchedRubbleSum <= 1.10f + 1e-4f, $"Expected simultaneous batched Rubble brush sum <= 1.10m, got {batchedRubbleSum:F3}m");
            }
        }

        [Fact]
        public void RepairEpoch_IncrementsOnRepairAll_And_ConstructiveGeometryKernelHasAggressiveOptimization()
        {
            using var session = CreateSionSession();
            var city = session.State.SionCity!;
            int epoch0 = city.RepairEpoch;
            city.RepairAll();
            Assert.Equal(epoch0, city.RepairEpoch);

            FindFortressBreachTarget(city.Catalog, out ushort repBid, out _, out _, out Vector3 repHit);
            var fracs = new List<BuildingFractureEvent>();
            var stamps = new List<TerrainStampEvent>();
            var breaches = new List<WallBreachEvent>();
            city.ApplyBlastDamage(repHit, splashRadius: 2.8f, rawDamage: 85f, fracs, stamps, breaches, session.State.Terrain);
            Assert.True(city.ActiveDecomposedCellCount > 0);
            Assert.Contains(repBid, city.DecomposedBuildingIds);

            city.RepairAll();
            Assert.Equal(epoch0 + 1, city.RepairEpoch);
            Assert.Equal(0, city.ActiveDecomposedCellCount);
            Assert.Empty(city.DecomposedBuildingIds);

            city.ApplyBlastDamage(repHit, splashRadius: 2.8f, rawDamage: 85f, fracs, stamps, breaches, session.State.Terrain);
            Assert.True(city.ActiveDecomposedCellCount > 0);
            Assert.Equal(epoch0 + 1, city.RepairEpoch);

            SionCityCatalog.PrewarmSionSimulationJit();
            var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static;
            foreach (string methodName in new[]
            {
                nameof(ConstructiveGeometryKernel.TryGetIntactCellCrossSection),
                nameof(ConstructiveGeometryKernel.TryGetIntactCellCrossSectionForUInterval),
                nameof(ConstructiveGeometryKernel.TryGetBreachedMiterCapSpan),
            })
            {
                var mi = typeof(ConstructiveGeometryKernel).GetMethod(methodName, flags);
                Assert.NotNull(mi);
                Assert.True((mi!.MethodImplementationFlags & System.Reflection.MethodImplAttributes.AggressiveOptimization) != 0,
                    $"Expected AggressiveOptimization on ConstructiveGeometryKernel.{methodName}");
            }
        }
    }
}
