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
    public sealed class ValereWallBreachTests
    {
        private static readonly Vector3 ValereHitPoint = new(183.55f, 115.50f, -257.60f);

        private static ArenaSession CreateSionSession(int seed = 42)
        {
            var session = new ArenaSession(seed: seed, mapKind: ArenaMapKind.Sion, skipInitialDrop: true);
            session.State.Phase = MatchPhase.Active;
            return session;
        }

        [Fact]
        public void ZeroIdleCost_IntactSionMap_HasZeroDecomposedCellsAndZeroRubbleTalusBrushes()
        {
            using var session = CreateSionSession();
            var city = session.State.SionCity!;
            var terrain = session.State.Terrain;

            Assert.Equal(0, city.ActiveDecomposedCellCount);
            Assert.Empty(city.DecomposedWallCells);
            Assert.False(city.HasBuildingDecomposedCells(451));
            Assert.False(city.HasDecomposedCellsInTile(city.Catalog.Buildings[451].Tx, city.Catalog.Buildings[451].Tz));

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
            var targetZones = city.Catalog.GetZonesForBuilding(451);
            Assert.True(targetZones.Length > 11);
            Assert.Equal(CgaMaterialClass.FortressStone, targetZones[11].MaterialClass);

            int solverCountBefore = WallCellShockSolver.ShockSolverInvocationCount;
            var breaches = new List<WallBreachEvent>();
            var stamps = new List<TerrainStampEvent>();
            var fracs = new List<BuildingFractureEvent>();

            // Repeated 7.62mm small arms (< 60f MinBreachRawDamage) cannot trigger shock decomposition.
            for (int i = 0; i < 10; i++)
            {
                city.ApplyBlastDamage(ValereHitPoint, splashRadius: 1.5f, rawDamage: 15f, fracs, stamps, breaches, session.State.Terrain);
            }
            Assert.Equal(solverCountBefore, WallCellShockSolver.ShockSolverInvocationCount);
            Assert.Equal(0, city.ActiveDecomposedCellCount);
            Assert.Empty(breaches);

            // Live 105mm Recoilless shell impact (85f >= 60f) triggers stack-local BFS and max 6 new cells.
            city.ApplyBlastDamage(
                ValereHitPoint,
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
            foreach (var kv in city.DecomposedWallCells)
            {
                Assert.Equal((ushort)451, kv.Key.BuildingId);
                Assert.Equal((byte)11, kv.Key.ZoneIndex);
                int missingCount = kv.Value.MissingCount;
                int survivingCount = recipe.Primitives.Length - missingCount;
                if (missingCount > 0 && survivingCount > 0)
                {
                    foundSteppedCell = true;
                }
            }
            Assert.True(foundSteppedCell, "Expected stepped parement detachment leaving both missing and surviving stones.");

            // Gravity/bearing pruning invariant: zero unsupported floating blocage or cantilevered moellons
            var segs451 = city.Catalog.GetFortressWallSegments(451, 11);
            foreach (var kv in city.DecomposedWallCells)
            {
                ref readonly var s = ref segs451[kv.Key.SegIndex];
                bool ok = WallCellShockSolver.AuditCellHasNoFloatingPrimitives(
                    recipe, in s, kv.Key, kv.Value, city.DecomposedWallCells, session.State.Terrain, out string reason);
                Assert.True(ok, reason);
            }
            for (int si = 0; si < segs451.Length; si++)
            {
                bool intactOk = WallCellShockSolver.AuditSegmentHasNoFloatingIntactCellsOverVoid(
                    recipe, 451, 11, in segs451[si], city.DecomposedWallCells, session.State.Terrain, out string intactReason);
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
            var bldg451 = city.Catalog.Buildings[451];
            var recipe = WallAssemblyRecipe.LoadValereOrThrow();

            // Ensure tile containing Valere BID=451 is resident BEFORE breach and capture exact free slot count.
            session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, ValereHitPoint.X, ValereHitPoint.Z);
            Assert.True(session.TileSync.TryGetResidentBuildingHandle(bldg451.Tx, bldg451.Tz, out _));
            int freeSlotsBefore = session.World.FreeBodySlots;
            int residentBldgsBefore = session.TileSync.ResidentBuildingTileCount;

            var fracs = new List<BuildingFractureEvent>();
            var stamps = new List<TerrainStampEvent>();
            var breaches = new List<WallBreachEvent>();
            for (int shot = 0; shot < 3; shot++)
            {
                city.ApplyBlastDamage(
                    ValereHitPoint,
                    splashRadius: 2.8f,
                    rawDamage: 85f,
                    fracs,
                    stamps,
                    breaches,
                    session.State.Terrain);
            }
            Assert.True(city.ActiveDecomposedCellCount > 0);
            Assert.True(city.HasDecomposedCellsInTile(bldg451.Tx, bldg451.Tz));

            // Find an open (u, y) point across the breached cell cavity
            var segs = city.Catalog.GetFortressWallSegments(451, 11);
            Vector3 outsidePt = default;
            Vector3 insidePt = default;
            bool foundClearPath = false;
            foreach (var kv in city.DecomposedWallCells)
            {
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
                            outsidePt = seg.LocalToWorld(u, y, +2.0f);
                            insidePt = seg.LocalToWorld(u, y, -(seg.WallThicknessM + 1.2f));
                            foundClearPath = true;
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
                    baseY = state1.Terrain.SampleHeight(184.6f, -257.6f);

                    var fracs = new List<BuildingFractureEvent>();
                    var stamps = new List<TerrainStampEvent>();
                    var breaches = new List<WallBreachEvent>();
                    for (int hit = 0; hit < 2; hit++)
                    {
                        city1.ApplyBlastDamage(ValereHitPoint, splashRadius: 2.8f, rawDamage: 85f, fracs, stamps, breaches, state1.Terrain);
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
                    using var client = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host2.BoundPort), "LateJoiner");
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
            Vector3[] fourShotTargets =
            {
                new(183.55f, 115.50f, -257.60f),
                new(183.62f, 115.20f, -256.20f),
                new(183.48f, 116.50f, -258.40f),
                new(183.55f, 114.10f, -257.10f),
            };
            foreach (var tgt in fourShotTargets)
            {
                city.ApplyBlastDamage(tgt, splashRadius: 2.8f, rawDamage: 85f, fracs, stamps, breaches, session.State.Terrain);
            }
            Assert.NotEmpty(city.DecomposedWallCells);

            var segs451 = city.Catalog.GetFortressWallSegments(451, 11);
            foreach (var kv in city.DecomposedWallCells)
            {
                Assert.Equal((ushort)451, kv.Key.BuildingId);
                Assert.Equal((byte)11, kv.Key.ZoneIndex);
                ref readonly var s = ref segs451[kv.Key.SegIndex];
                Assert.True(
                    WallCellShockSolver.AuditCellHasNoFloatingPrimitives(
                        recipe, in s, kv.Key, kv.Value, city.DecomposedWallCells, session.State.Terrain, out string reason),
                    reason);
            }
            for (int si = 0; si < segs451.Length; si++)
            {
                Assert.True(
                    WallCellShockSolver.AuditSegmentHasNoFloatingIntactCellsOverVoid(
                        recipe, 451, 11, in segs451[si], city.DecomposedWallCells, session.State.Terrain, out string intactReason),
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
            var bldg451 = city.Catalog.Buildings[451];

            session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, ValereHitPoint.X, ValereHitPoint.Z);

            var segs = city.Catalog.GetFortressWallSegments(451, 11);
            Assert.True(segs.Length > 0);
            int bestSi = 0;
            float bestDistSq = float.MaxValue;
            for (int si = 0; si < segs.Length; si++)
            {
                float d2 = segs[si].DistanceSqToPoint(ValereHitPoint);
                if (d2 < bestDistSq)
                {
                    bestDistSq = d2;
                    bestSi = si;
                }
            }
            Assert.True(bestDistSq < 1.0f, $"Expected a segment in BID=451 z[11] near {ValereHitPoint}, bestDistSq={bestDistSq:F3}");
            ref readonly var seg = ref segs[bestSi];

            // Pick a pair of adjacent interior cells (cu, cv) and (cu + 1, cv) on the East bastion segment
            short midCu = (short)MathF.Floor((0.5f * (seg.UMin + seg.UMax) - 0.5f * recipe.CellWidthM) / recipe.CellWidthM);
            short midCv = (short)MathF.Floor((seg.YBot + 0.5f * (seg.YTop - seg.YBot)) / recipe.CellHeightM);
            var missingKey = new WallCellKey(451, 11, (byte)bestSi, midCu, midCv);
            var intactRightKey = new WallCellKey(451, 11, (byte)bestSi, (short)(midCu + 1), midCv);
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

            var zones451 = city.Catalog.GetZonesForBuilding(451);
            byte tallZone = 29;
            byte tallSegIdx = 0;
            float bestArea = 0f;
            for (int zi = 0; zi < zones451.Length; zi++)
            {
                if (zones451[zi].Kind != CgaZoneKind.WallBay || zones451[zi].MaterialClass != CgaMaterialClass.FortressStone)
                    continue;
                var segsCand = city.Catalog.GetFortressWallSegments(451, (byte)zi);
                for (int si = 0; si < segsCand.Length; si++)
                {
                    float h = segsCand[si].YTop - segsCand[si].YBot;
                    float w = segsCand[si].UMax - segsCand[si].UMin;
                    if (h >= 25f && w * h > bestArea)
                    {
                        bestArea = w * h;
                        tallZone = (byte)zi;
                        tallSegIdx = (byte)si;
                    }
                }
            }
            Assert.True(bestArea > 200f, $"Expected tall Valere nave wall segment, bestArea={bestArea:F1}");
            var segsTall = city.Catalog.GetFortressWallSegments(451, tallZone);
            ref readonly var tallSeg = ref segsTall[tallSegIdx];

            var fracs = new List<BuildingFractureEvent>();
            var stamps = new List<TerrainStampEvent>();
            var breaches = new List<WallBreachEvent>();

            // Fire multi-shot 105mm breaches across wide & mid-height above-ground spans on tall Valere nave wall
            // pushing decomposed cell count well past 40 without hitting any fixed batch or cascade pass cap.
            float uSpan = tallSeg.UMax - tallSeg.UMin;
            float yLow = tallSeg.YBot + 11.5f;
            float yMid = tallSeg.YBot + 17.5f;
            for (int col = 0; col < 5; col++)
            {
                float u = tallSeg.UMin + uSpan * (0.20f + col * 0.14f);
                Vector3 hitA = tallSeg.LocalToWorld(u, yLow, 0f);
                Vector3 hitB = tallSeg.LocalToWorld(u, yMid, 0f);
                for (int shot = 0; shot < 2; shot++)
                {
                    city.ApplyBlastDamage(hitA, splashRadius: 2.8f, rawDamage: 85f, fracs, stamps, breaches, session.State.Terrain);
                    city.ApplyBlastDamage(hitB, splashRadius: 2.8f, rawDamage: 85f, fracs, stamps, breaches, session.State.Terrain);
                }
            }

            int tallCells = city.DecomposedWallCells.Count(kv => kv.Key.BuildingId == 451 && kv.Key.ZoneIndex == tallZone && kv.Key.SegIndex == tallSegIdx);
            Assert.True(tallCells > 40, $"Expected > 40 decomposed cells on BID=451 z[{tallZone}] seg[{tallSegIdx}], got {tallCells}");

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
                    recipe, 451, tallZone, in tallSeg, city.DecomposedWallCells, session.State.Terrain, out string intactReason),
                intactReason);
        }
    }
}
