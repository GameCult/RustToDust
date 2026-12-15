using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using RustToDust.Core;
using RustToDust.Core.Navigation;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;
using Ymir.Box3D;

namespace RustToDust.Tests
{
    [Collection("SionShockSolver")]
    public sealed class Cut34dZeroStallRefreshTests
    {
        private readonly ITestOutputHelper _output;

        public Cut34dZeroStallRefreshTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void TreeTrampleNormalTrees_ZeroOccupancyAndNavCost()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var trees = state.SionTrees!;
            state.Nav.Refresh(state, int.MaxValue);

            var normalTrees = new List<SionTreePlacement>(20);
            ReadOnlySpan<SionTreePlacement> allTrees = trees.Catalog.AsSpan();
            for (int i = 0; i < allTrees.Length && normalTrees.Count < 20; i++)
            {
                ref readonly var t = ref allTrees[i];
                if (t.TrunkRadiusM >= SionTreeDestructionState.MinColliderTrunkRadiusM &&
                    !SionTreeDestructionState.IsNonTrampleableCollider(in t))
                {
                    normalTrees.Add(t);
                }
            }
            Assert.Equal(20, normalTrees.Count);

            int occVer0 = state.Occupancy.Version;
            int navVer0 = state.Nav.Version;
            int[] nonTramp0 = (int[])trees.NonTrampleableTileColVersions.Clone();
            int[] tileCol0 = (int[])trees.TileColVersions.Clone();

            for (int i = 0; i < normalTrees.Count; i++)
            {
                Assert.True(state.ApplyTreeState(normalTrees[i].TreeId, SionTreeState.Snapped, recordInLedger: false));
            }

            bool anyBox3dTreeBump = false;
            for (int t = 0; t < tileCol0.Length; t++)
            {
                if (trees.TileColVersions[t] != tileCol0[t])
                {
                    anyBox3dTreeBump = true;
                }
                Assert.Equal(nonTramp0[t], trees.NonTrampleableTileColVersions[t]);
            }
            Assert.True(anyBox3dTreeBump, "Expected TileColVersions to bump for Box3D trunk collider sync");
            Assert.Equal(0, trees.OccupancyDirtySeq);

            long t0 = Stopwatch.GetTimestamp();
            bool occRefreshed = state.Occupancy.Refresh(state);
            state.Nav.Refresh(state);
            double totalMs = (Stopwatch.GetTimestamp() - t0) * (1000.0 / Stopwatch.Frequency);

            _output.WriteLine($"TreeTrampleNormalTrees (20 trees): totalMs={totalMs:F4}, resampled={state.Nav.LastRefreshResampledCells}");

            Assert.False(occRefreshed);
            Assert.Equal(occVer0, state.Occupancy.Version);
            Assert.Equal(navVer0, state.Nav.Version);
            Assert.Equal(0, state.Nav.LastRefreshResampledCells);
        }

        [Fact]
        public void BuildingMinorHit_NoCollapse_ZeroOccupancyNavCost()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var city = state.SionCity!;
            state.Nav.Refresh(state, int.MaxValue);

            // 1. Find a constructive building with a FramedWindowUnit and an upper-story WallCell (CellV >= 1)
            var catalog = city.Catalog;
            ushort targetBldgId = ushort.MaxValue;
            byte targetZoneIdx = 0;
            byte targetSegIdx = 0;
            WallBaySegment targetSeg = default;
            WindowApertureSpec winSpec = default;
            short cellU = 0, cellV = 0;
            bool foundWin = false;
            WallCellKey upperWallKey = default;
            bool foundUpperWall = false;

            for (int bi = 0; bi < catalog.Buildings.Count && (!foundWin || !foundUpperWall); bi++)
            {
                var b = catalog.Buildings[bi];
                var zones = catalog.GetZonesForBuilding(b.BuildingId);
                var topo = catalog.GetConstructiveTopology(b.BuildingId);
                for (int zi = 0; zi < zones.Length && (!foundWin || !foundUpperWall); zi++)
                {
                    if (zones[zi].Kind != CgaZoneKind.WallBay ||
                        !ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in b, in zones[zi]))
                    {
                        continue;
                    }
                    if (!catalog.TryGetConstructiveZoneData(b.BuildingId, zi, out var zData))
                    {
                        continue;
                    }
                    for (int si = 0; si < zData.Segments.Length && (!foundWin || !foundUpperWall); si++)
                    {
                        var prof = catalog.ConstructiveProfiles[zData.ProfileIndices[si]];
                        ref readonly var candSeg = ref zData.Segments[si];
                        bool hasOvr = topo.TryGetWinOverride((byte)zi, (byte)si, out var ovr);
                        float segVisYBot = catalog.GetSegmentVisYBot(in candSeg, state.Terrain);
                        var grid = SegmentCellGrid.ForSegment(in candSeg, in prof, hasOvr, segVisYBot);
                        grid.GetCellRange(in candSeg, out short minCu, out short maxCu, out short minCv, out short maxCv);

                        if (!foundUpperWall && maxCv >= 1)
                        {
                            upperWallKey = new WallCellKey(b.BuildingId, (byte)zi, (byte)si, minCu, 1, (byte)ConstructiveMemberKind.WallCell);
                            foundUpperWall = true;
                        }

                        if (!foundWin && prof.ProcWinCols > 0 && grid.IsProcWindowAligned)
                        {
                            for (short cv = minCv; cv <= maxCv && !foundWin; cv++)
                            {
                                for (short cu = minCu; cu <= maxCu && !foundWin; cu++)
                                {
                                    if (ConstructiveGeometryKernel.TryGetWindowApertureForCell(
                                        in candSeg, in prof, hasOvr, in ovr, in grid, cu, cv, out var ws, segVisYBot - 0.75f, segVisYBot))
                                    {
                                        float wMidU = 0.5f * (ws.U0 + ws.U1);
                                        float wMidY = 0.5f * (ws.Y0 + ws.Y1);
                                        Vector3 wOutChk = candSeg.LocalToWorld(wMidU, wMidY, +1.0f);
                                        if (state.Terrain.SampleHeight(wOutChk.X, wOutChk.Z) > wMidY - 0.35f)
                                        {
                                            continue;
                                        }
                                        targetBldgId = b.BuildingId;
                                        targetZoneIdx = (byte)zi;
                                        targetSegIdx = (byte)si;
                                        targetSeg = candSeg;
                                        winSpec = ws;
                                        cellU = cu;
                                        cellV = cv;
                                        foundWin = true;
                                    }
                                }
                            }
                        }
                    }
                }
            }

            Assert.True(foundWin, "Expected a Sion constructive building with a FramedWindowUnit");
            Assert.True(foundUpperWall, "Expected a Sion constructive wall with CellV >= 1");

            var hitTopo = catalog.GetConstructiveTopology(targetBldgId);
            Assert.True(catalog.TryGetConstructiveZoneData(targetBldgId, targetZoneIdx, out var hitZData));
            var hitProf = catalog.ConstructiveProfiles[hitZData.ProfileIndices[targetSegIdx]];
            bool hitHasOvr = hitTopo.TryGetWinOverride(targetZoneIdx, targetSegIdx, out _);
            float hitVisYBot = catalog.GetSegmentVisYBot(in targetSeg, state.Terrain);
            var hitGrid = SegmentCellGrid.ForSegment(in targetSeg, in hitProf, hitHasOvr, hitVisYBot);
            Span<ConstructiveLocalBox> wBoxes = stackalloc ConstructiveLocalBox[ConstructiveKitCatalog.FramedWindowPrimitiveCount];
            ConstructiveGeometryKernel.BuildFramedWindowLocalBoxes(in targetSeg, in winSpec, in hitGrid, cellU, cellV, wBoxes);
            float glassMidU = 0.5f * (wBoxes[38].U0 + wBoxes[43].U1);
            float glassMidY = 0.5f * (wBoxes[38].Y0 + wBoxes[43].Y1);
            Vector3 hitPos = targetSeg.LocalToWorld(glassMidU, glassMidY, -0.18f);

            int occVer0 = state.Occupancy.Version;
            int navVer0 = state.Nav.Version;
            int colVer0 = city.ColVersion;

            // Small-arms glass shatter (18 dmg < 60 breach threshold)
            var fractures = new List<BuildingFractureEvent>(4);
            var rubble = new List<TerrainStampEvent>(4);
            var breaches = new List<WallBreachEvent>(4);
            city.ApplyBlastDamage(hitPos, splashRadius: 1.2f, rawDamage: 18f, fractures, rubble, breaches, state.Terrain);

            // Upper-story wall chip (CellV = 1)
            Assert.True(city.ApplyWallCellMissingMask(upperWallKey, 1UL, 0UL));
            Assert.True(city.ColVersion > colVer0, "Expected Box3D ColVersion to bump on window/wall-cell breach");
            Assert.Equal(0UL, city.GetCollapsedMask(targetBldgId));

            long t0 = Stopwatch.GetTimestamp();
            bool occRefreshed = state.Occupancy.Refresh(state);
            state.Nav.Refresh(state);
            double totalMs = (Stopwatch.GetTimestamp() - t0) * (1000.0 / Stopwatch.Frequency);

            _output.WriteLine($"BuildingMinorHit_NoCollapse: totalMs={totalMs:F4}, resampled={state.Nav.LastRefreshResampledCells}");

            Assert.False(occRefreshed);
            Assert.Equal(occVer0, state.Occupancy.Version);
            Assert.Equal(navVer0, state.Nav.Version);
            Assert.Equal(0, state.Nav.LastRefreshResampledCells);
            Assert.True(totalMs <= 0.5, $"Expected minor hit occupancy+nav refresh <= 0.5 ms, got {totalMs:F4} ms");
        }

        [Fact]
        public void BuildingCollapse_DirtyAabbMatchesFullRaster_AndFast()
        {
            var pristineRef = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var state = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var city = state.SionCity!;
            var cat = city.Catalog;
            state.Nav.Refresh(state, int.MaxValue);

            ushort targetBldg = 0;
            float probeX = 0f;
            float probeZ = 0f;
            bool found = false;
            for (int bi = 0; bi < cat.Buildings.Count && !found; bi++)
            {
                var bm = cat.Buildings[bi];
                float dx = bm.BoundsMax.X - bm.BoundsMin.X;
                float dz = bm.BoundsMax.Z - bm.BoundsMin.Z;
                if (dx < 12f || dz < 12f || dx > 28f || dz > 28f) continue;

                float cx = MathF.Floor(0.5f * (bm.BoundsMin.X + bm.BoundsMax.X)) + 0.5f;
                float cz = MathF.Floor(0.5f * (bm.BoundsMin.Z + bm.BoundsMax.Z)) + 0.5f;
                if (!state.Occupancy.IsBuildingInterior(cx, cz) || !state.Occupancy.IsBlocked(cx, cz, 0f))
                {
                    continue;
                }
                if (state.Nav.IsWorldPassable(cx, cz, MobilityKind.Wheeled))
                {
                    continue;
                }
                // Verify flat passable ground just outside the building footprint
                float outX = bm.BoundsMax.X + 4f;
                float outZ = cz;
                if (state.Occupancy.IsBlocked(outX, outZ, 0f) || !state.Nav.IsWorldPassable(outX, outZ, MobilityKind.Wheeled))
                {
                    continue;
                }
                targetBldg = bm.BuildingId;
                probeX = cx;
                probeZ = cz;
                found = true;
            }
            Assert.True(found, "Expected an isolated Sion building for dirty-AABB collapse test");

            var targetMeta = cat.Buildings[targetBldg];
            // Warm up dirty-AABB rasterization & NavField incremental refresh on a distant sacrificial building
            // so first-ever JIT & RSTR tile unpack do not skew the steady-state dirty-AABB timing.
            var warmupBldg = cat.Buildings.First(b =>
                b.BuildingId != targetBldg &&
                MathF.Abs(b.BoundsMin.X - targetMeta.BoundsMin.X) > 256f);
            ulong warmAllMask = warmupBldg.ZoneCount == 64 ? ulong.MaxValue : ((1UL << warmupBldg.ZoneCount) - 1UL);
            state.ApplyBuildingFracture(warmupBldg.BuildingId, warmAllMask, warmAllMask, recordInLedger: false);
            state.Nav.Refresh(state, int.MaxValue);
            while (state.Nav.IsRingRebuildInProgress)
            {
                state.Nav.Refresh(state, int.MaxValue);
            }
            System.Threading.Thread.Sleep(50);

            ulong allMask = targetMeta.ZoneCount == 64 ? ulong.MaxValue : ((1UL << targetMeta.ZoneCount) - 1UL);
            int occVer0 = state.Occupancy.Version;
            int navVer0 = state.Nav.Version;

            Assert.True(state.ApplyBuildingFracture(targetBldg, allMask, allMask, recordInLedger: false));

            long t0 = Stopwatch.GetTimestamp();
            bool occChanged = state.Occupancy.Refresh(state);
            double occMs = (Stopwatch.GetTimestamp() - t0) * (1000.0 / Stopwatch.Frequency);
            long t1 = Stopwatch.GetTimestamp();
            state.Nav.Refresh(state);
            double navMs = (Stopwatch.GetTimestamp() - t1) * (1000.0 / Stopwatch.Frequency);
            double refreshMs = occMs + navMs;

            _output.WriteLine($"BuildingCollapse dirty-AABB: occMs={occMs:F3}, navMs={navMs:F3}, totalMs={refreshMs:F3}, resampledCells={state.Nav.LastRefreshResampledCells}");

            Assert.True(occChanged);

            Assert.True(state.Occupancy.Version > occVer0);
            Assert.True(state.Nav.Version > navVer0);
            Assert.InRange(state.Nav.LastRefreshResampledCells, 1, 63);
            Assert.True(refreshMs < 4.0, $"Expected dirty-AABB Occupancy+Nav refresh < 4.0 ms, got {refreshMs:F3} ms");

            Assert.False(state.Occupancy.IsBlocked(probeX, probeZ, 0f));
            Assert.False(state.Occupancy.IsBuildingInterior(probeX, probeZ));

            // Check dirty-rect parity: every 1 m cell inside [BoundsMin-4 .. BoundsMax+4] that is outside
            // targetMeta's AABB (expanded by 1 m) must exactly match pristineRef.Occupancy!
            float half = state.Occupancy.HalfExtent;
            int minGx = Math.Clamp((int)MathF.Floor(targetMeta.BoundsMin.X - 4f + half), 0, state.Occupancy.GridRes - 1);
            int maxGx = Math.Clamp((int)MathF.Floor(targetMeta.BoundsMax.X + 4f + half), 0, state.Occupancy.GridRes - 1);
            int minGz = Math.Clamp((int)MathF.Floor(targetMeta.BoundsMin.Z - 4f + half), 0, state.Occupancy.GridRes - 1);
            int maxGz = Math.Clamp((int)MathF.Floor(targetMeta.BoundsMax.Z + 4f + half), 0, state.Occupancy.GridRes - 1);

            for (int gz = minGz; gz <= maxGz; gz++)
            {
                float wz = -half + gz + 0.5f;
                for (int gx = minGx; gx <= maxGx; gx++)
                {
                    float wx = -half + gx + 0.5f;
                    bool insideTarget =
                        wx >= targetMeta.BoundsMin.X - 1f && wx <= targetMeta.BoundsMax.X + 1f &&
                        wz >= targetMeta.BoundsMin.Z - 1f && wz <= targetMeta.BoundsMax.Z + 1f;
                    if (insideTarget)
                    {
                        continue;
                    }
                    Assert.Equal(pristineRef.Occupancy.IsBlocked(wx, wz, 0f), state.Occupancy.IsBlocked(wx, wz, 0f));
                    Assert.Equal(pristineRef.Occupancy.IsBuildingInterior(wx, wz), state.Occupancy.IsBuildingInterior(wx, wz));
                }
            }
        }

        [Fact]
        public void LongRangeWeaponRay_ColdTiles_HitsAnalyticallyWithoutStall()
        {
            using var session = new ArenaSession(
                seed: 42,
                ArenaMapKind.Sion,
                skipInitialDrop: true,
                enableBackgroundCollisionWarm: false,
                enableCameraDrones: false,
                recordStepEvents: false);
            session.Step();

            var city = session.State.SionCity!;
            var trees = session.State.SionTrees!;
            var floodlights = session.State.SionFloodlights!;
            var sink = (IOrdnanceTargetSink)session;

            // Pick a cold building, a cold tree, and a cold floodlight >= 950 m from origin (0,0)
            var shooter = session.State.Contenders[0];
            CgaBuildingMeta coldBldg = default;
            Vector3 bldgOrigin = default;
            Vector3 bldgDir = default;
            float bldgTargetDist = 0f;
            bool foundBldg = false;
            foreach (var b in city.Catalog.Buildings)
            {
                int tileIdx = b.Tz * SionCityCatalog.TileGrid + b.Tx;
                if (session.TileSync.IsBuildingTileActivated(tileIdx)) continue;
                float cx = 0.5f * (b.BoundsMin.X + b.BoundsMax.X);
                float cy = 0.5f * (b.BoundsMin.Y + b.BoundsMax.Y);
                float cz = 0.5f * (b.BoundsMin.Z + b.BoundsMax.Z);
                float d = MathF.Sqrt(cx * cx + cz * cz);
                if (d < 1100f || d > 1350f || (b.BoundsMax.Y - b.BoundsMin.Y) < 8f) continue;

                Vector3 candOrigin = new(shooter.X, cy, shooter.Z);
                Vector3 candTarget = new(cx, cy, cz);
                float distToBldg = Vector3.Distance(candOrigin, candTarget);
                if (distToBldg < 900f || distToBldg > 1380f) continue;
                Vector3 candDir = Vector3.Normalize(candTarget - candOrigin);
                if (!sink.TryRaycastNonResidentStatic(candOrigin, candDir, 1500f, out _, out _, out _, out float candColdDist) ||
                    candColdDist < 300f || candColdDist > 1380f)
                {
                    continue;
                }
                // Ensure the ray is clear of terrain past the cold hit AND clear of resident buildings before it,
                // so ResolveHitscanBeam must hit via TryRaycastNonResidentStatic at candColdDist (and would fly past
                // if TryRaycastNonResidentStatic were disabled).
                if (session.State.Terrain.Raycast(
                    candOrigin.X, candOrigin.Y, candOrigin.Z,
                    candDir.X, candDir.Y, candDir.Z,
                    candColdDist + 80f,
                    out _, out _, out _, out _))
                {
                    continue;
                }
                Vector3 preHit = candOrigin + candDir * (candColdDist - 5f);
                if (!session.HasLineOfSight(candOrigin.X, candOrigin.Y, candOrigin.Z, preHit.X, preHit.Y, preHit.Z))
                {
                    continue;
                }
                coldBldg = b;
                bldgOrigin = candOrigin;
                bldgDir = candDir;
                bldgTargetDist = distToBldg;
                foundBldg = true;
                break;
            }
            Assert.True(foundBldg, "Expected a terrain-clear cold building 1.1-1.35 km from origin");

            SionTreePlacement coldTree = default;
            bool foundTree = false;
            foreach (var t in trees.Catalog.AsSpan())
            {
                if (t.TrunkRadiusM < 0.45f || session.TileSync.IsTreeTileActivated(t.TileIndex)) continue;
                float d = MathF.Sqrt(t.X * t.X + t.Z * t.Z);
                if (d >= 1050f && d <= 1350f)
                {
                    coldTree = t;
                    foundTree = true;
                    break;
                }
            }
            Assert.True(foundTree, "Expected a cold tree 1.05-1.35 km from origin");

            SionFloodlightPlacement coldFl = default;
            bool foundFl = false;
            foreach (var f in floodlights.Catalog.AsSpan())
            {
                if (session.TileSync.IsFloodlightTileActivated(f.TileIndex)) continue;
                float d = MathF.Sqrt(f.X * f.X + f.Z * f.Z);
                if (d >= 900f)
                {
                    coldFl = f;
                    foundFl = true;
                    break;
                }
            }
            Assert.True(foundFl, "Expected a cold floodlight >= 900 m from origin");

            // 1. Direct analytic raycast checks from high vantage (clear of terrain) to each cold target
            // Warm analytic raycast JIT once before timing steady-state ray cost
            sink.TryRaycastNonResidentStatic(bldgOrigin, bldgDir, 1300f, out _, out _, out _, out _);

            long tRay0 = Stopwatch.GetTimestamp();
            bool bldgHit = sink.TryRaycastNonResidentStatic(bldgOrigin, bldgDir, 1500f, out ulong bldgStableId, out _, out _, out float bldgDist);
            double rayMs = (Stopwatch.GetTimestamp() - tRay0) * (1000.0 / Stopwatch.Frequency);
            Assert.True(bldgHit, "Expected 1.2 km analytic ray to hit cold building");
            Assert.InRange(bldgDist, 100f, 1500f);
            Assert.True(
                Box3DPhysicsTileSync.IsBuildingTileStableId(bldgStableId) ||
                Box3DPhysicsTileSync.IsTreeTileStableId(bldgStableId) ||
                Box3DPhysicsTileSync.IsFloodlightStableId(bldgStableId));

            // Cold tree analytic check
            Vector3 treeTarget = new(coldTree.X, coldTree.Y + 2.0f, coldTree.Z);
            Vector3 treeOrigin = treeTarget - Vector3.Normalize(new Vector3(coldTree.X, 0f, coldTree.Z)) * 1200f;
            treeOrigin.Y = treeTarget.Y;
            Vector3 treeDir = Vector3.Normalize(treeTarget - treeOrigin);
            bool treeHit = sink.TryRaycastNonResidentStatic(treeOrigin, treeDir, 1300f, out _, out _, out _, out float treeDist);
            Assert.True(treeHit, "Expected 1.2 km analytic ray to hit along cold tree path");
            Assert.InRange(treeDist, 10f, 1210f);

            // Cold floodlight analytic check (elevated horizontal shot directly at tower mast)
            Vector3 flTarget = new(coldFl.X, coldFl.GroundY + 10.0f, coldFl.Z);
            Vector3 flOrigin = flTarget - new Vector3(1200f, 0f, 0f);
            Vector3 flDir = Vector3.Normalize(flTarget - flOrigin);
            bool flHit = sink.TryRaycastNonResidentStatic(flOrigin, flDir, 1300f, out _, out _, out _, out float flDist);
            Assert.True(flHit, "Expected 1.2 km analytic ray to hit along cold floodlight path");
            Assert.InRange(flDist, 10f, 1210f);

            // 2. Fire a full hitscan beam through OrdnanceRuntime across 1.2 km of cold tiles
            var mod = shooter.Grid.Mounted[0];
            var beamDef = new OrdnanceNodeDef
            {
                Motion = OrdnanceMotion.HitscanBeam,
                Range = 1500f,
                DirectDamage = 40f,
                SplashDamage = 0f,
            };

            // Warm FireWeapon / ResolveHitscanBeam / ApplyBuildingImpact JIT once on a sacrificial distant
            // building so the measurement captures steady-state cold-tile raycast cost, not method JIT.
            var warmupBldg = city.Catalog.Buildings.First(b => b.BuildingId != coldBldg.BuildingId);
            Vector3 warmTarget = 0.5f * (warmupBldg.BoundsMin + warmupBldg.BoundsMax);
            Vector3 warmDir = Vector3.Normalize(warmTarget - bldgOrigin);
            float warmDist = Vector3.Distance(bldgOrigin, warmTarget);
            session.TileSync.BeginStepBudget(2);
            session.Ordnance.FireWeapon(new OrdnanceFireRequest(
                Module: mod,
                ShooterStableId: ArenaSession.ContenderStableIdBase + (ulong)shooter.Id,
                ShooterContender: shooter,
                ShooterLabel: shooter.Name,
                IsSpectatorShooter: false,
                ShooterEntityId: shooter.Id,
                ShooterPos: bldgOrigin,
                MuzzlePos: bldgOrigin,
                AimDir: warmDir,
                AimDist: warmDist,
                SpreadRad: 0f,
                TargetEntityStableId: 0UL,
                RootDef: beamDef,
                WeaponKey: null));

            int resTreesBefore = session.TileSync.ResidentTreeTileCount;
            int resFlBefore = session.TileSync.ResidentFloodlightTileCount;
            int tracersBefore = session.State.Tracers.Count;

            session.TileSync.BeginStepBudget(2);
            long tFire0 = Stopwatch.GetTimestamp();
            session.Ordnance.FireWeapon(new OrdnanceFireRequest(
                Module: mod,
                ShooterStableId: ArenaSession.ContenderStableIdBase + (ulong)shooter.Id,
                ShooterContender: shooter,
                ShooterLabel: shooter.Name,
                IsSpectatorShooter: false,
                ShooterEntityId: shooter.Id,
                ShooterPos: bldgOrigin,
                MuzzlePos: bldgOrigin,
                AimDir: bldgDir,
                AimDist: 1500f,
                SpreadRad: 0f,
                TargetEntityStableId: 0UL,
                RootDef: beamDef,
                WeaponKey: null));
            double fireMs = (Stopwatch.GetTimestamp() - tFire0) * (1000.0 / Stopwatch.Frequency);
            Assert.True(session.State.Tracers.Count > tracersBefore, "Expected hitscan FireWeapon to emit a tracer");
            var lastTracer = session.State.Tracers[^1];
            float tracerDist = Vector3.Distance(bldgOrigin, new Vector3(lastTracer.EndX, lastTracer.EndY, lastTracer.EndZ));

            _output.WriteLine($"LongRangeWeaponRay (1.2 km): rayMs={rayMs:F4}, fireMs={fireMs:F4}, bldgDist={bldgDist:F2}, tracerDist={tracerDist:F2}, targetDist={bldgTargetDist:F2}, resTrees={resTreesBefore}->{session.TileSync.ResidentTreeTileCount}, resFl={resFlBefore}->{session.TileSync.ResidentFloodlightTileCount}");

            Assert.True(fireMs < 4.0, $"Expected 1.2 km cold hitscan FireWeapon < 4.0 ms, got {fireMs:F4} ms");
            Assert.True(MathF.Abs(tracerDist - bldgDist) < 2.0f, $"Expected ResolveHitscanBeam to terminate at cold analytic hit distance {bldgDist:F2}m, got {tracerDist:F2}m");
            Assert.Equal(resTreesBefore, session.TileSync.ResidentTreeTileCount);
            Assert.Equal(resFlBefore, session.TileSync.ResidentFloodlightTileCount);
        }

        [Fact]
        public void OverpassNeighborCollapse_SlopedCellV1_AndNavFieldOracleParity_Hold()
        {
            var pristineRef = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var state = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var city = state.SionCity!;
            var cat = city.Catalog;
            state.Nav.Refresh(state, int.MaxValue);

            // 1. Overpass neighbor collapse parity: collapsing bId=371 adjacent to overpass bId=2326 (Stade de Tourbillon Pitch)
            //    must NOT erase ground-band blocked cells of bId=2326 and must match tiled pristine raster on untouched cells
            //    (including cell (1258, 897)).
            const ushort overpassId = 2326;
            const ushort neighborId = 371;
            var neighborMeta = cat.Buildings[neighborId];
            ulong neighborAllMask = neighborMeta.ZoneCount == 64 ? ulong.MaxValue : ((1UL << neighborMeta.ZoneCount) - 1UL);
            Assert.True(state.ApplyBuildingFracture(neighborId, neighborAllMask, neighborAllMask, recordInLedger: false));
            Assert.True(state.Occupancy.Refresh(state));
            state.Nav.Refresh(state);

            float half = state.Occupancy.HalfExtent;
            int minGx = Math.Clamp((int)MathF.Floor(neighborMeta.BoundsMin.X - 6f + half), 0, state.Occupancy.GridRes - 1);
            int maxGx = Math.Clamp((int)MathF.Floor(neighborMeta.BoundsMax.X + 6f + half), 0, state.Occupancy.GridRes - 1);
            int minGz = Math.Clamp((int)MathF.Floor(neighborMeta.BoundsMin.Z - 6f + half), 0, state.Occupancy.GridRes - 1);
            int maxGz = Math.Clamp((int)MathF.Floor(neighborMeta.BoundsMax.Z + 6f + half), 0, state.Occupancy.GridRes - 1);
            var overpassMeta = cat.Buildings[overpassId];
            int overpassChecked = 0;
            for (int gz = minGz; gz <= maxGz; gz++)
            {
                float wz = -half + gz + 0.5f;
                for (int gx = minGx; gx <= maxGx; gx++)
                {
                    float wx = -half + gx + 0.5f;
                    bool insideNeighbor =
                        wx >= neighborMeta.BoundsMin.X - 1f && wx <= neighborMeta.BoundsMax.X + 1f &&
                        wz >= neighborMeta.BoundsMin.Z - 1f && wz <= neighborMeta.BoundsMax.Z + 1f;
                    if (insideNeighbor) continue;
                    bool inOverpass =
                        wx >= overpassMeta.BoundsMin.X && wx <= overpassMeta.BoundsMax.X &&
                        wz >= overpassMeta.BoundsMin.Z && wz <= overpassMeta.BoundsMax.Z;
                    if (inOverpass && pristineRef.Occupancy.IsBlocked(wx, wz, 0f))
                    {
                        overpassChecked++;
                    }
                    Assert.Equal(pristineRef.Occupancy.IsBlocked(wx, wz, 0f), state.Occupancy.IsBlocked(wx, wz, 0f));
                    Assert.Equal(pristineRef.Occupancy.IsBuildingInterior(wx, wz), state.Occupancy.IsBuildingInterior(wx, wz));
                }
            }
            Assert.True(overpassChecked > 0, "Expected overpass bId=2326 blocked cells inside bId=371 dirty rect");

            // Check specific cell (1258, 897) tiled-vs-local parity
            float c1258X = -half + 1258 + 0.5f;
            float c897Z = -half + 897 + 0.5f;
            Assert.Equal(pristineRef.Occupancy.IsBlocked(c1258X, c897Z, 0f), state.Occupancy.IsBlocked(c1258X, c897Z, 0f));

            // 2. Sloped CellV >= 1 ground-band breach must dirty StaticOccupancy
            //    Find a real Sion WallCell with CellV >= 1 whose vertical bounds overlap [g+0.4, g+2.5] m.
            WallCellKey slopedKey = default;
            bool foundSloped = false;
            for (int bi = 0; bi < cat.Buildings.Count && !foundSloped; bi++)
            {
                var b = cat.Buildings[bi];
                var zones = cat.GetZonesForBuilding(b.BuildingId);
                var topo = cat.GetConstructiveTopology(b.BuildingId);
                for (int zi = 0; zi < zones.Length && !foundSloped; zi++)
                {
                    if (zones[zi].Kind != CgaZoneKind.WallBay ||
                        !ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in b, in zones[zi]))
                    {
                        continue;
                    }
                    if (!cat.TryGetConstructiveZoneData(b.BuildingId, zi, out var zData))
                    {
                        continue;
                    }
                    bool apw = cat.SupportsZoneProceduralWindows(b.BuildingId, (byte)zi, in zones[zi]);
                    for (int si = 0; si < zData.Segments.Length && !foundSloped; si++)
                    {
                        ref readonly var seg = ref zData.Segments[si];
                        var prof = cat.ConstructiveProfiles[zData.ProfileIndices[si]];
                        bool ovr = topo.TryGetWinOverride((byte)zi, (byte)si, out _);
                        float visYBot = cat.GetSegmentVisYBot(in seg, state.Terrain);
                        var grid = SegmentCellGrid.ForSegment(in seg, in prof, ovr, visYBot, apw);
                        grid.GetCellRange(in seg, out short minCu, out short maxCu, out short minCv, out short maxCv);
                        for (short cv = Math.Max((short)1, minCv); cv <= maxCv && !foundSloped; cv++)
                        {
                            grid.GetCellBoundsY(in seg, cv, out float y0, out float y1);
                            if (y1 - y0 < 0.05f) continue;
                            for (short cu = minCu; cu <= maxCu && !foundSloped; cu++)
                            {
                                grid.GetCellBoundsU(cu, out float u0, out float u1);
                                float segUMin = MathF.Min(seg.UMin, seg.UMinInner);
                                float segUMax = MathF.Max(seg.UMax, seg.UMaxInner);
                                float cu0 = Math.Clamp(u0, segUMin, segUMax);
                                float cu1 = Math.Clamp(u1, segUMin, segUMax);
                                Vector3 pm = seg.LocalToWorld(0.5f * (cu0 + cu1), 0f, 0f);
                                float gm = state.Terrain.SampleHeight(pm.X, pm.Z);
                                if (y1 >= gm + 0.4f && y0 <= gm + 2.5f && state.Occupancy.IsBlocked(pm.X, pm.Z, 0f))
                                {
                                    slopedKey = new WallCellKey(b.BuildingId, (byte)zi, (byte)si, cu, cv, (byte)ConstructiveMemberKind.WallCell);
                                    foundSloped = true;
                                }
                            }
                        }
                    }
                }
            }
            Assert.True(foundSloped, "Expected a Sion WallCell with CellV >= 1 overlapping [g+0.4, g+2.5] m");
            int dirtySeqBefore = city.OccupancyDirtySeq;
            Assert.True(city.ApplyWallCellMissingMask(slopedKey, ulong.MaxValue, WallCellState.HighMaskBits));
            Assert.True(city.OccupancyDirtySeq > dirtySeqBefore, $"Expected sloped CellV={slopedKey.CellV} ground-band breach on bId={slopedKey.BuildingId} to push occupancy dirty rect");
            Assert.True(state.Occupancy.Refresh(state));

            // 3. NavField diagonal-shoulder + full-BFS oracle parity across all 3 mobility classes
            //    Collapse bId=455 (known diagonal-shoulder cell 50800) + 2 neighbors using normal live-tick Refresh
            ushort[] collapseIds = { 455, 456, 457 };
            foreach (ushort bId in collapseIds)
            {
                if (bId >= cat.Buildings.Count) continue;
                var bm = cat.Buildings[bId];
                ulong mask = bm.ZoneCount == 64 ? ulong.MaxValue : ((1UL << bm.ZoneCount) - 1UL);
                state.ApplyBuildingFracture(bId, mask, mask, recordInLedger: false);
                state.Occupancy.Refresh(state);
                state.Nav.Refresh(state);
            }

            static void AssertNavOracleParity(MatchState s, string phase)
            {
                var oracle = new NavField(s);
                int totalCells = s.Nav.GridRes * s.Nav.GridRes;
                foreach (var mob in new[] { MobilityKind.Wheeled, MobilityKind.Tracked, MobilityKind.Walker })
                {
                    int mismatches = 0;
                    int firstCell = -1;
                    for (int c = 0; c < totalCells; c++)
                    {
                        if (s.Nav.IsInGiantComponent(c, mob) != oracle.IsInGiantComponent(c, mob))
                        {
                            if (firstCell < 0) firstCell = c;
                            mismatches++;
                        }
                    }
                    Assert.True(mismatches == 0, $"{phase} ({mob}): {mismatches} IsInGiantComponent mismatches vs full-BFS oracle (first cell={firstCell})");
                }
            }

            AssertNavOracleParity(state, "AfterCollapses");

            // 4. RepairAll single-tick parity (zero stale Giant cells on tick 0)
            city.RepairAll();
            state.Occupancy.Refresh(state);
            state.Nav.Refresh(state);
            AssertNavOracleParity(state, "AfterRepairAllTick0");

            // 5. TryRaycastAabb interior origin must NOT self-hit at 0.0000m (unclipped rotated zone AABBs contain open air)
            Vector3 boxMin = new(-5f, 0f, -5f);
            Vector3 boxMax = new(5f, 10f, 5f);
            Assert.False(SionCityDestructionState.TryRaycastAabb(0f, 5f, 0f, 1f, 0f, 0f, 50f, boxMin, boxMax, out _, out _));
            Assert.False(SionCityDestructionState.TryRaycastAabb(5f, 5f, 0f, 1f, 0f, 0f, 50f, boxMin, boxMax, out _, out _));
            Assert.True(SionCityDestructionState.TryRaycastAabb(-10f, 5f, 0f, 1f, 0f, 0f, 50f, boxMin, boxMax, out float enterT, out _));
            Assert.Equal(5f, enterT, precision: 3);
        }

        [Fact]
        public void ColdNonResidentRaycast_NoInteriorSelfHit_AndBreachedBuildingAgreesWithLos()
        {
            using var session = new ArenaSession(
                seed: 42,
                ArenaMapKind.Sion,
                skipInitialDrop: true,
                enableBackgroundCollisionWarm: false,
                enableCameraDrones: false,
                recordStepEvents: false);
            session.Step();

            var city = session.State.SionCity!;
            var cat = city.Catalog;
            var sink = (IOrdnanceTargetSink)session;

            // (a) Interior open-air origin inside a cold rotated zone AABB must NOT self-hit at 0.0000m
            bool testedInterior = false;
            for (int bi = 0; bi < cat.Buildings.Count && !testedInterior; bi++)
            {
                var b = cat.Buildings[bi];
                int tIdx = b.Tz * SionCityCatalog.TileGrid + b.Tx;
                if (session.TileSync.IsBuildingTileActivated(tIdx)) continue;
                var zones = cat.GetZonesForBuilding(b.BuildingId);
                for (int zi = 0; zi < zones.Length && !testedInterior; zi++)
                {
                    ref readonly var zm = ref zones[zi];
                    Vector3 sz = zm.BoundsMax - zm.BoundsMin;
                    if (sz.X < 6f || sz.Y < 4f || sz.Z < 6f) continue;
                    // Corner inside the AABB (often open air for rotated buildings / overpasses)
                    Vector3 origin = new(zm.BoundsMin.X + 0.5f, zm.BoundsMin.Y + 0.5f * sz.Y, zm.BoundsMin.Z + 0.5f);
                    Vector3 dir = Vector3.Normalize(new Vector3(-1f, 0f, -1f));
                    bool hit = sink.TryRaycastNonResidentStatic(origin, dir, 50f, out _, out _, out _, out float hitD);
                    Assert.True(!hit || hitD > 1e-3f, $"Cold non-resident ray from interior AABB point self-hit at {hitD:F4}m on bId={b.BuildingId} z={zi}");
                    testedInterior = true;
                }
            }
            Assert.True(testedInterior, "Expected a cold non-resident building zone for interior AABB check");

            // (b) Breached cold non-resident building: TryRaycastNonResidentStatic must agree with HasLineOfSight
            bool testedBreach = false;
            for (int bi = 0; bi < cat.Buildings.Count && !testedBreach; bi++)
            {
                var b = cat.Buildings[bi];
                int tIdx = b.Tz * SionCityCatalog.TileGrid + b.Tx;
                if (session.TileSync.IsBuildingTileActivated(tIdx)) continue;
                var zones = cat.GetZonesForBuilding(b.BuildingId);
                var topo = cat.GetConstructiveTopology(b.BuildingId);
                for (int zi = 0; zi < zones.Length && !testedBreach; zi++)
                {
                    if (zones[zi].Kind != CgaZoneKind.WallBay ||
                        !ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in b, in zones[zi]))
                    {
                        continue;
                    }
                    if (!cat.TryGetConstructiveZoneData(b.BuildingId, zi, out var zData) || zData.Segments.Length == 0)
                    {
                        continue;
                    }
                    bool apw = cat.SupportsZoneProceduralWindows(b.BuildingId, (byte)zi, in zones[zi]);
                    for (int si = 0; si < zData.Segments.Length && !testedBreach; si++)
                    {
                        ref readonly var seg = ref zData.Segments[si];
                        var prof = cat.ConstructiveProfiles[zData.ProfileIndices[si]];
                        bool ovr = topo.TryGetWinOverride((byte)zi, (byte)si, out _);
                        float visYBot = cat.GetSegmentVisYBot(in seg, session.State.Terrain);
                        var grid = SegmentCellGrid.ForSegment(in seg, in prof, ovr, visYBot, apw);
                        grid.GetCellRange(in seg, out short minCu, out short maxCu, out short minCv, out short maxCv);
                        if (minCu > maxCu || minCv > maxCv) continue;

                        short cu = (short)((minCu + maxCu) / 2);
                        short cv = (short)((minCv + maxCv) / 2);
                        grid.GetCellBoundsU(cu, out float u0, out float u1);
                        grid.GetCellBoundsY(in seg, cv, out float y0, out float y1);
                        if (y1 - y0 < 0.8f) continue;

                        float midU = 0.5f * (Math.Clamp(u0, seg.UMin, seg.UMax) + Math.Clamp(u1, seg.UMin, seg.UMax));
                        float midY = 0.5f * (y0 + y1);
                        Vector3 pOut = seg.LocalToWorld(midU, midY, +1.2f);
                        Vector3 pIn = seg.LocalToWorld(midU, midY, -(seg.WallThicknessM + 1.2f));
                        if (session.State.Terrain.SampleHeight(pOut.X, pOut.Z) >= midY - 0.5f ||
                            session.State.Terrain.SampleHeight(pIn.X, pIn.Z) >= midY - 0.5f)
                        {
                            continue;
                        }
                        Vector3 rayDir = Vector3.Normalize(pIn - pOut);
                        float rayDist = Vector3.Distance(pOut, pIn);

                        // Intact: both LOS and non-resident raycast see the wall
                        if (session.HasLineOfSight(pOut.X, pOut.Y, pOut.Z, pIn.X, pIn.Y, pIn.Z)) continue;

                        // Breach the cell on this cold non-resident building
                        var key = new WallCellKey(b.BuildingId, (byte)zi, (byte)si, cu, cv, (byte)ConstructiveMemberKind.WallCell);
                        Assert.True(city.ApplyWallCellMissingMask(key, ulong.MaxValue, WallCellState.HighMaskBits));
                        Assert.False(session.TileSync.IsBuildingTileActivated(tIdx), "Target tile must remain non-resident");

                        bool losBreached = session.HasLineOfSight(pOut.X, pOut.Y, pOut.Z, pIn.X, pIn.Y, pIn.Z);
                        bool nrHitBreached = sink.TryRaycastNonResidentStatic(pOut, rayDir, rayDist, out _, out _, out _, out _);
                        if (!losBreached) continue;

                        Assert.False(nrHitBreached, $"TryRaycastNonResidentStatic blocked across breached cold wall on bId={b.BuildingId} z={zi} s={si} where HasLineOfSight=True");

                        // Repair: both LOS and non-resident raycast block again
                        city.RepairAll();
                        Assert.False(session.HasLineOfSight(pOut.X, pOut.Y, pOut.Z, pIn.X, pIn.Y, pIn.Z));
                        Assert.True(sink.TryRaycastNonResidentStatic(pOut, rayDir, rayDist, out _, out _, out _, out _));
                        testedBreach = true;
                    }
                }
            }
            Assert.True(testedBreach, "Expected a breachable cold non-resident building wall for LOS vs non-resident raycast parity check");
        }

        [Fact]
        public void LiveSionCombatTrampleAndGunfireSoak_ZeroOwnedStalls()
        {
            using var session = new ArenaSession(
                seed: 42,
                ArenaMapKind.Sion,
                skipInitialDrop: true,
                enableBackgroundCollisionWarm: true,
                enableCameraDrones: true,
                recordStepEvents: false);

            // Warm-up 60 ticks (1 s) for initial tile residency & warmers
            for (int t = 0; t < 60; t++)
            {
                session.Step();
            }

            // Steady-state 600 ticks (10 s) of live Sion combat, tree trampling & gunfire
            const int soakTicks = 600;
            var stepTimes = new double[soakTicks];
            double maxStepMs = 0.0;
            int worstTick = -1;
            double sumMs = 0.0;
            double toMs = 1000.0 / Stopwatch.Frequency;

            // Also inject realistic mid-match tree trample + gunfire building hits during steady state
            var trees = session.State.SionTrees!;
            var normalTreeIds = new List<ushort>(20);
            foreach (var t in trees.Catalog.AsSpan())
            {
                if (t.TrunkRadiusM >= 0.25f && !SionTreeDestructionState.IsNonTrampleableCollider(in t))
                {
                    normalTreeIds.Add(t.TreeId);
                    if (normalTreeIds.Count >= 20) break;
                }
            }
            var city = session.State.SionCity!;
            var bldg0 = city.Catalog.Buildings[0];
            Vector3 bldgPos = new(0.5f * (bldg0.BoundsMin.X + bldg0.BoundsMax.X), bldg0.GroundY + 2f, 0.5f * (bldg0.BoundsMin.Z + bldg0.BoundsMax.Z));
            var fracScratch = new List<BuildingFractureEvent>(4);
            var rubScratch = new List<TerrainStampEvent>(4);
            var breachScratch = new List<WallBreachEvent>(4);

            int trampleCursor = 0;
            for (int t = 0; t < soakTicks; t++)
            {
                if (t % 25 == 0 && trampleCursor < normalTreeIds.Count)
                {
                    session.State.ApplyTreeState(normalTreeIds[trampleCursor++], SionTreeState.Snapped, recordInLedger: false);
                }
                if (t % 30 == 0)
                {
                    city.ApplyBlastDamage(bldgPos, 1.8f, 24f, fracScratch, rubScratch, breachScratch, session.State.Terrain);
                    fracScratch.Clear();
                    rubScratch.Clear();
                    breachScratch.Clear();
                }

                long ts0 = Stopwatch.GetTimestamp();
                session.Step();
                double ms = (Stopwatch.GetTimestamp() - ts0) * toMs;

                stepTimes[t] = ms;
                sumMs += ms;
                if (ms > maxStepMs)
                {
                    maxStepMs = ms;
                    worstTick = t;
                }
            }

            Array.Sort(stepTimes);
            double p95Ms = stepTimes[(int)(soakTicks * 0.95)];
            double avgMs = sumMs / soakTicks;

            int hfHits = session.TileSync.PrecompiledHeightfieldCacheHits;
            int bldgHits = session.TileSync.PredecodedBuildingCacheHits;
            int streetHits = session.TileSync.PredecodedStreetCacheHits;
            int totalCompiledHits = hfHits + bldgHits + streetHits;
            _output.WriteLine($"LiveSionSoak (600 ticks): avg={avgMs:F3} ms, p95={p95Ms:F3} ms, maxStepMs={maxStepMs:F3} ms (tick {worstTick}), maxNavMs={session.MaxNavRefreshMs:F3} ms, compiledHits=(hf:{hfHits}, bldg:{bldgHits}, street:{streetHits})");

            Assert.True(totalCompiledHits > 0, $"Expected off-thread compiled BVH cache hits > 0 during soak, got hf={hfHits}, bldg={bldgHits}, street={streetHits}");
            Assert.True(avgMs <= 6.0, $"Expected steady-state avg ArenaSession.Step <= 6.0 ms, got {avgMs:F3} ms");
            Assert.True(p95Ms <= 10.0, $"Expected steady-state p95 ArenaSession.Step <= 10.0 ms, got {p95Ms:F3} ms");
            Assert.True(session.MaxNavRefreshMs <= 1.0, $"Expected worst NavField.Refresh <= 1.0 ms during soak, got {session.MaxNavRefreshMs:F3} ms");
            Assert.True(maxStepMs <= 16.0, $"Expected worst single-tick ArenaSession.Step <= 16.0 ms, got {maxStepMs:F3} ms at tick {worstTick}");
        }

        [Fact]
        public void OldTownMultiBuildingCollapse_OccupancyAndNavUnder8Ms_AndStepUnder25Ms()
        {
            // 1. Occupancy + Nav budget & oracle parity on dense OldTown multi-building collapse + <=64-cell local closure
            var state = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var city = state.SionCity!;
            var cat = city.Catalog;
            state.Nav.Refresh(state, int.MaxValue);

            var oldTownBldgs = cat.Buildings
                .Where(b => b.MicroZone == CgaMicroZone.OldTown && b.ZoneCount >= 4)
                .Take(6)
                .ToList();
            Assert.True(oldTownBldgs.Count >= 4, "Expected at least 4 OldTown buildings");

            // Warm up JIT + Valere wall assembly recipe cache on non-OldTown buildings
            // (both full multi-zone collapse and partial/decomposed-wall blasts) so the timed loop
            // measures Tier-1 steady-state execution rather than cold JIT or first-time recipe load.
            var warmBldgs = cat.Buildings
                .Where(b => b.MicroZone != CgaMicroZone.OldTown && b.ZoneCount >= 4)
                .OrderByDescending(b => (b.BoundsMax.X - b.BoundsMin.X) * (b.BoundsMax.Z - b.BoundsMin.Z))
                .Take(35)
                .ToList();
            var fracs = new List<BuildingFractureEvent>(16);
            var rubbles = new List<TerrainStampEvent>(16);
            var breaches = new List<WallBreachEvent>(16);
            for (int wi = 0; wi < warmBldgs.Count; wi++)
            {
                var warmB = warmBldgs[wi];
                if (wi == 0)
                {
                    ulong warmMask = warmB.ZoneCount == 64 ? ulong.MaxValue : ((1UL << warmB.ZoneCount) - 1UL);
                    state.ApplyBuildingFracture(warmB.BuildingId, warmMask, warmMask, recordInLedger: false);
                }
                var warmCenter = wi % 2 == 1
                    ? new Vector3(warmB.BoundsMin.X, warmB.GroundY + 2.0f, warmB.BoundsMin.Z)
                    : new Vector3(
                        0.5f * (warmB.BoundsMin.X + warmB.BoundsMax.X),
                        warmB.GroundY + 2.0f,
                        0.5f * (warmB.BoundsMin.Z + warmB.BoundsMax.Z));
                fracs.Clear();
                rubbles.Clear();
                breaches.Clear();
                city.ApplyBlastDamage(warmCenter, wi % 2 == 1 ? 8f : 12f, wi % 2 == 1 ? 260f : 900f, fracs, rubbles, breaches, state.Terrain);
                state.Occupancy.Refresh(state);
                state.Nav.Refresh(state, int.MaxValue);
            }
            while (state.Nav.IsRingRebuildInProgress)
            {
                state.Nav.Refresh(state, int.MaxValue);
            }
            System.Threading.Thread.Sleep(50);

            double maxOccNavMs = 0.0;
            double worstOccMs = 0.0;
            double worstNavMs = 0.0;
            int worstApplied = 0;
            int worstResampled = 0;
            double toMs = 1000.0 / Stopwatch.Frequency;

            for (int i = 0; i < oldTownBldgs.Count; i++)
            {
                var b = oldTownBldgs[i];
                var center = new Vector3(
                    0.5f * (b.BoundsMin.X + b.BoundsMax.X),
                    b.GroundY + 2.0f,
                    0.5f * (b.BoundsMin.Z + b.BoundsMax.Z));
                fracs.Clear();
                rubbles.Clear();
                breaches.Clear();
                city.ApplyBlastDamage(center, 12f, 900f, fracs, rubbles, breaches, state.Terrain);

                int seqBefore = state.Occupancy.AppliedDirtySeq;
                long t0 = Stopwatch.GetTimestamp();
                state.Occupancy.Refresh(state);
                long t1 = Stopwatch.GetTimestamp();
                state.Nav.Refresh(state);
                long t2 = Stopwatch.GetTimestamp();
                double occMs = (t1 - t0) * toMs;
                double navMs = (t2 - t1) * toMs;
                double ms = occMs + navMs;
                _output.WriteLine($"  OldTown iter={i} bId={b.BuildingId}: occ={occMs:F3} ms, nav={navMs:F3} ms, total={ms:F3} ms, resampled={state.Nav.LastRefreshResampledCells}");
                if (ms > maxOccNavMs)
                {
                    maxOccNavMs = ms;
                    worstOccMs = occMs;
                    worstNavMs = navMs;
                    worstApplied = state.Occupancy.AppliedDirtySeq - seqBefore;
                    worstResampled = state.Nav.LastRefreshResampledCells;
                }
            }
            _output.WriteLine($"OldTown multi-building collapse max Occ+Nav = {maxOccNavMs:F3} ms (occ={worstOccMs:F3} ms, nav={worstNavMs:F3} ms, rects={worstApplied}, resampled={worstResampled})");
            Assert.True(maxOccNavMs <= 8.0, $"Expected OldTown blast Occupancy+Nav <= 8.0 ms, got {maxOccNavMs:F3} ms (occ={worstOccMs:F3}, nav={worstNavMs:F3})");

            // Verify <=64-cell local closure path (stamp small crater + tree state) matches full-BFS oracle
            var craterB = oldTownBldgs[0];
            float cx = 0.5f * (craterB.BoundsMin.X + craterB.BoundsMax.X);
            float cz = 0.5f * (craterB.BoundsMin.Z + craterB.BoundsMax.Z);
            state.Terrain.StampCrater(cx, cz, radius: 5.0f, depth: 3.5f);
            state.Nav.MarkDirty(cx, cz, 8.0f);
            state.Nav.Refresh(state);

            var oracle = new NavField(state);
            int totalCells = state.Nav.GridRes * state.Nav.GridRes;
            foreach (var mob in new[] { MobilityKind.Wheeled, MobilityKind.Tracked, MobilityKind.Walker })
            {
                int mismatches = 0;
                for (int c = 0; c < totalCells; c++)
                {
                    if (state.Nav.IsInGiantComponent(c, mob) != oracle.IsInGiantComponent(c, mob))
                    {
                        mismatches++;
                    }
                }
                Assert.Equal(0, mismatches);
            }

            // 2. Live ArenaSession.Step() under repeated OldTown building blasts < 25.0 ms
            using var session = new ArenaSession(
                seed: 42,
                ArenaMapKind.Sion,
                skipInitialDrop: true,
                enableBackgroundCollisionWarm: true,
                enableCameraDrones: false,
                recordStepEvents: false);

            var p0 = session.State.Contenders[0];
            session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, session.State.SionCity, oldTownBldgs[0].BoundsMin.X, oldTownBldgs[0].BoundsMin.Z);
            for (int t = 0; t < 20; t++)
            {
                session.Step();
            }

            double maxStepMs = 0.0;
            for (int t = 0; t < 16; t++)
            {
                if (t < oldTownBldgs.Count)
                {
                    var ob = oldTownBldgs[t];
                    session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, session.State.SionCity, ob.BoundsMin.X, ob.BoundsMin.Z);
                    var hitPt = new Vector3(
                        0.5f * (ob.BoundsMin.X + ob.BoundsMax.X),
                        ob.GroundY + 2.0f,
                        0.5f * (ob.BoundsMin.Z + ob.BoundsMax.Z));
                    session.State.SionCity!.ApplyBlastDamage(hitPt, 14f, 900f, fracs, rubbles, breaches, session.State.Terrain);
                    fracs.Clear();
                    rubbles.Clear();
                    breaches.Clear();
                }

                long ts0 = Stopwatch.GetTimestamp();
                session.Step();
                double stepMs = (Stopwatch.GetTimestamp() - ts0) * toMs;
                if (stepMs > maxStepMs) maxStepMs = stepMs;
            }
            _output.WriteLine($"OldTown blast ArenaSession.Step() max = {maxStepMs:F3} ms");
            Assert.True(maxStepMs < 25.0, $"Expected OldTown blast ArenaSession.Step() < 25.0 ms, got {maxStepMs:F3} ms");
        }

        [Fact]
        public async Task HeightfieldWarm_DynamicCraterStampedAfterWarm_NeverDropsCrater()
        {
            var sion = SionMapLoader.Load();
            var meta = sion.Metadata;
            var terrainSync = TerrainField.LoadSharedHeightmap(
                meta.SizeMeters, meta.GridRes, meta.TileGrid,
                sion.BaseDem, sion.BaseDemMinY, sion.BaseDemScale,
                meta.MinY, meta.MaxY);
            var terrainWarm = TerrainField.LoadSharedHeightmap(
                meta.SizeMeters, meta.GridRes, meta.TileGrid,
                sion.BaseDem, sion.BaseDemMinY, sion.BaseDemScale,
                meta.MinY, meta.MaxY);

            int tx = meta.TileGrid / 2;
            int tz = meta.TileGrid / 2;
            float cx = -terrainWarm.MapHalfExtent + (tx + 0.5f) * terrainWarm.MapTileSize;
            float cz = -terrainWarm.MapHalfExtent + (tz + 0.5f) * terrainWarm.MapTileSize;

            using var syncWorld = new Box3DSoaWorld(capacity: 16, gravityX: 0f, gravityY: -20f, gravityZ: 0f);
            using var warmWorld = new Box3DSoaWorld(capacity: 16, gravityX: 0f, gravityY: -20f, gravityZ: 0f);
            using var syncTileSync = new Box3DPhysicsTileSync();
            using var warmTileSync = new Box3DPhysicsTileSync();

            // Precompile intact heightfields, then stamp a 4.0 m crater before EnsureTileResident attaches the tile.
            await warmTileSync.WarmIntactCollisionAsync(
                terrainWarm, city: null, streets: null, new (float X, float Z)[] { (cx, cz) }, maxWorkers: 2);
            Assert.True(warmTileSync.PrecompiledHeightfieldCacheCount > 0);

            float preCraterY = terrainWarm.SampleHeight(cx, cz);
            terrainSync.StampCrater(cx, cz, radius: 4.0f, depth: 4.0f);
            terrainWarm.StampCrater(cx, cz, radius: 4.0f, depth: 4.0f);

            Assert.True(syncTileSync.EnsureTileResident(syncWorld, terrainSync, tx, tz));
            Assert.True(warmTileSync.EnsureTileResident(warmWorld, terrainWarm, tx, tz));

            var syncRay = syncWorld.CastRayClosest((cx, preCraterY + 20f, cz), (0f, -50f, 0f));
            var warmRay = warmWorld.CastRayClosest((cx, preCraterY + 20f, cz), (0f, -50f, 0f));
            Assert.True(syncRay.Hit && warmRay.Hit);
            Assert.Equal(BitConverter.SingleToInt32Bits(syncRay.Point.Y), BitConverter.SingleToInt32Bits(warmRay.Point.Y));
            Assert.True(warmRay.Point.Y < preCraterY - 1.5f, $"Expected crater depression below {preCraterY - 1.5f:F2}, got {warmRay.Point.Y:F2}");
            Assert.Equal(0, warmTileSync.PrecompiledHeightfieldCacheHits);
        }
    }
}
