using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using RustToDust.ArenaBots;
using RustToDust.ArenaBots.Common;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Core.Navigation;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    [Collection("SionShockSolver")]
    public sealed class Cut33bNavFieldTests
    {
        private readonly ITestOutputHelper _output;

        public Cut33bNavFieldTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void NavField_Sion_BlocksBuildingsAndSteepCuttings()
        {
            var state = new MatchState(seed: 2001, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var nav = state.Nav;

            // 1. Known building cell is impassable for Wheeled
            var bldg = state.SionMap!.Buildings.First(b =>
                b.HalfX >= 6f &&
                b.HalfZ >= 6f &&
                state.IsSolidBuildingAtXz(b.CenterX, b.CenterZ, GroundTraversal.ObstaclePadMeters));
            Assert.False(nav.IsWorldPassable(bldg.CenterX, bldg.CenterZ, MobilityKind.Wheeled),
                $"Expected building cell at ({bldg.CenterX:F1}, {bldg.CenterZ:F1}) to be impassable for Wheeled");

            // 2. GradedTrack cutting wall edge (steep terrain cutting, not inside building) is impassable for Wheeled
            bool foundSteepCutting = false;
            float cuttingX = 0f, cuttingZ = 0f;
            float nbX = 0f, nbZ = 0f;
            int cuttingCell = -1, cuttingDir = -1;

            foreach (var brush in state.Terrain.Brushes)
            {
                if (brush.Kind != TerrainBrushKind.GradedTrack)
                {
                    continue;
                }

                // Sample around the GradedTrack embankment/cutting shoulder
                for (int oz = -24; oz <= 24 && !foundSteepCutting; oz += 8)
                {
                    for (int ox = -24; ox <= 24 && !foundSteepCutting; ox += 8)
                    {
                        float wx = brush.X + ox;
                        float wz = brush.Z + oz;
                        int cellIdx = nav.WorldToCellIndex(wx, wz);
                        nav.CellToWorld(cellIdx, out float cx, out float cz);
                        if (!GroundTraversal.IsOpen(state, cx, cz))
                        {
                            continue;
                        }

                        for (int d = 0; d < 4 && !foundSteepCutting; d++)
                        {
                            float dx = d == 0 ? 8f : d == 1 ? -8f : 0f;
                            float dz = d == 2 ? 8f : d == 3 ? -8f : 0f;
                            float nx = cx + dx;
                            float nz = cz + dz;
                            if (!GroundTraversal.IsOpen(state, nx, nz))
                            {
                                continue;
                            }
                            if (!GroundTraversal.IsStepPassable(state, cx, cz, nx, nz, MobilityKind.Wheeled))
                            {
                                foundSteepCutting = true;
                                cuttingCell = cellIdx;
                                cuttingDir = d;
                                cuttingX = cx;
                                cuttingZ = cz;
                                nbX = nx;
                                nbZ = nz;
                            }
                        }
                    }
                }
                if (foundSteepCutting)
                {
                    break;
                }
            }

            Assert.True(foundSteepCutting, "Expected to find at least one steep GradedTrack cutting edge on Sion");
            Assert.False(nav.IsEdgePassable(cuttingCell, cuttingDir, MobilityKind.Wheeled),
                $"Expected steep GradedTrack cutting edge ({cuttingX:F1},{cuttingZ:F1})->({nbX:F1},{nbZ:F1}) to be impassable for Wheeled");

            // 3. Known street cell (Contender/Sion street near origin/Grand-Pont) is open/passable for Wheeled
            float streetX = float.NaN, streetZ = float.NaN;
            for (int oz = -40; oz <= 40 && float.IsNaN(streetX); oz += 8)
            {
                for (int ox = -40; ox <= 40 && float.IsNaN(streetX); ox += 8)
                {
                    float cx = -178f + ox;
                    float cz = -260f + oz;
                    if (GroundTraversal.IsOpen(state, cx, cz))
                    {
                        streetX = cx;
                        streetZ = cz;
                    }
                }
            }
            Assert.False(float.IsNaN(streetX), "Expected an open street cell near Rue du Grand-Pont");
            Assert.True(GroundTraversal.IsOpen(state, streetX, streetZ));
            Assert.True(nav.IsWorldPassable(streetX, streetZ, MobilityKind.Wheeled),
                $"Expected street cell at ({streetX:F1}, {streetZ:F1}) to be open/passable for Wheeled");
        }

        [Fact]
        public void NavField_RingField_EveryPassableReachableCell_DescendsToFinalDisk()
        {
            int[] seeds = { 2001, 2103, 2111, 2129, 2141, 2161, 2179, 2193 };
            var distinctCentres = new HashSet<(int, int)>();
            var scratch = new NavAStarScratch();
            var path = new List<int>(64);
            var remCosts = new List<float>(64);

            foreach (int seed in seeds)
            {
                var state = new MatchState(seed, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
                var nav = state.Nav;
                float cfx = state.Spectators.FinalCenterX;
                float cfz = state.Spectators.FinalCenterZ;
                float rf = state.Spectators.EndRadius;
                distinctCentres.Add((BitConverter.SingleToInt32Bits(cfx), BitConverter.SingleToInt32Bits(cfz)));

                // Sample 50 passable reachable perimeter cells around 750..960m (contender spawn belt)
                int sampled = 0;
                int passableSeen = 0;
                int finiteSeen = 0;
                for (int k = 0; k < 800 && sampled < 50; k++)
                {
                    float ang = k * (MathF.PI * 2f / 157f);
                    float r = 750f + (k % 5) * 50f;
                    float sx = MathF.Cos(ang) * r;
                    float sz = MathF.Sin(ang) * r;
                    int cell = nav.WorldToCellIndex(sx, sz);
                    if (!nav.IsCellPassable(cell, MobilityKind.Wheeled))
                    {
                        continue;
                    }
                    passableSeen++;
                    float ringCost = nav.GetRingCost(cell, MobilityKind.Wheeled);
                    if (float.IsInfinity(ringCost))
                    {
                        continue;
                    }
                    finiteSeen++;

                    sampled++;
                    nav.CellToWorld(cell, out float curX, out float curZ);
                    float prevCost = ringCost;
                    bool reachedDisk = false;

                    for (int step = 0; step < 60; step++)
                    {
                        float distToFinal = MathF.Sqrt((curX - cfx) * (curX - cfx) + (curZ - cfz) * (curZ - cfz));
                        if (distToFinal <= rf + NavField.CellSizeMeters || nav.GetRingCostAtWorld(curX, curZ, MobilityKind.Wheeled) <= 0f)
                        {
                            reachedDisk = true;
                            break;
                        }

                        Assert.True(nav.TraceRingPath(curX, curZ, MobilityKind.Wheeled, scratch, path, remCosts),
                            $"seed={seed} sample={sampled} step={step}: TraceRingPath returned false at ({curX:F1},{curZ:F1})");
                        Assert.NotEmpty(path);

                        int advanceIdx = path.Count > 1 ? Math.Min(path.Count - 1, 8) : 0;
                        int nextCell = path[advanceIdx];
                        float nextCost = nav.GetRingCost(nextCell, MobilityKind.Wheeled);
                        if (path.Count > 1)
                        {
                            Assert.True(nextCost < prevCost,
                                $"seed={seed} sample={sampled}: ring cost failed to decrease ({nextCost:F2} >= {prevCost:F2})");
                        }
                        prevCost = nextCost;
                        nav.CellToWorld(nextCell, out curX, out curZ);
                    }

                    Assert.True(reachedDisk,
                        $"seed={seed} sample={sampled}: did not reach final disk ({cfx:F1},{cfz:F1} r={rf:F1}) within bounded steps");
                }

                int finiteW = 0, finiteT = 0, finiteWk = 0;
                int passableTotal = 0;
                for (int c = 0; c < nav.CellCount; c++)
                {
                    if (nav.IsCellPassable(c, MobilityKind.Wheeled)) passableTotal++;
                    if (!float.IsInfinity(nav.GetRingCost(c, MobilityKind.Wheeled))) finiteW++;
                    if (!float.IsInfinity(nav.GetRingCost(c, MobilityKind.Tracked))) finiteT++;
                    if (!float.IsInfinity(nav.GetRingCost(c, MobilityKind.Walker))) finiteWk++;
                }
                int contenderFinite = 0;
                for (int ci = 0; ci < state.Contenders.Count; ci++)
                {
                    var cc = state.Contenders[ci];
                    if (!float.IsInfinity(nav.GetRingCostAtWorld(cc.X, cc.Z, cc.Grid.Spec.Mobility)))
                        contenderFinite++;
                }
                if (seed == 2001)
                {
                    int bldgFrontier = 0, slopeFrontier = 0, walkConnects = 0;
                    float sampleWx = 0f, sampleWz = 0f, sampleSlope = 0f;
                    for (int c = 0; c < nav.CellCount; c++)
                    {
                        if (float.IsInfinity(nav.GetRingCost(c, MobilityKind.Wheeled))) continue;
                        int cx = c % nav.GridRes, cz = c / nav.GridRes;
                        for (int d = 0; d < 4; d++)
                        {
                            int nx = cx + (d == 0 ? 1 : d == 1 ? -1 : 0);
                            int nz = cz + (d == 2 ? 1 : d == 3 ? -1 : 0);
                            if ((uint)nx >= (uint)nav.GridRes || (uint)nz >= (uint)nav.GridRes) continue;
                            int nb = nz * nav.GridRes + nx;
                            if (!float.IsInfinity(nav.GetRingCost(nb, MobilityKind.Wheeled))) continue;
                            nav.CellToWorld(nb, out float wx, out float wz);
                            if (nav.IsCellPassable(nb, MobilityKind.Walker))
                            {
                                walkConnects++;
                                if (sampleWx == 0f && sampleWz == 0f)
                                {
                                    sampleWx = wx; sampleWz = wz;
                                    float hL = state.Terrain.SampleHeight(wx - 4f, wz);
                                    float hR = state.Terrain.SampleHeight(wx + 4f, wz);
                                    float hD = state.Terrain.SampleHeight(wx, wz - 4f);
                                    float hU = state.Terrain.SampleHeight(wx, wz + 4f);
                                    float rx = (hR - hL) / 8f, rz = (hU - hD) / 8f;
                                    sampleSlope = MathF.Sqrt(rx * rx + rz * rz);
                                }
                            }
                            if (state.IsSolidBuildingAtXz(wx, wz, GroundTraversal.ObstaclePadMeters)) bldgFrontier++;
                            else slopeFrontier++;
                        }
                    }
                    _output.WriteLine($"2001 frontier: bldg={bldgFrontier}, slope={slopeFrontier}, walkerPassableFrontier={walkConnects}, sample=({sampleWx:F1},{sampleWz:F1}) slope={sampleSlope:F3}");
                }
                Assert.True(sampled == 50,
                    $"seed={seed} cf=({cfx:F1},{cfz:F1}) rf={rf:F1} passableTotal={passableTotal}/{nav.CellCount} finite(W/T/Wk)={finiteW}/{finiteT}/{finiteWk} contenderFinite={contenderFinite}/12: sampled={sampled}");
            }

            Assert.True(distinctCentres.Count >= 6, $"Expected distinct final centres across 8 seeds, got {distinctCentres.Count}");
        }

        [Fact]
        public void NavField_AStar_RoutesAroundBuilding_AndCapReturnsPartial()
        {
            var state = new MatchState(seed: 2001, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var nav = state.Nav;
            var scratch = new NavAStarScratch();
            var path = new List<int>(128);
            var remCosts = new List<float>(128);

            // Find a large Sion building with passable approaches on opposite sides connected to each other
            var building = state.SionMap!.Buildings.First(b =>
                b.HalfX >= 8f &&
                b.HalfZ >= 6f &&
                MathF.Abs(b.CenterX) < 350f &&
                MathF.Abs(b.CenterZ) < 350f &&
                !nav.IsWorldPassable(b.CenterX, b.CenterZ, MobilityKind.Wheeled) &&
                nav.IsWorldPassable(b.CenterX, b.CenterZ - b.HalfZ - 12f, MobilityKind.Wheeled) &&
                nav.IsWorldPassable(b.CenterX, b.CenterZ + b.HalfZ + 12f, MobilityKind.Wheeled) &&
                nav.FindPath(b.CenterX, b.CenterZ - b.HalfZ - 12f, b.CenterX, b.CenterZ + b.HalfZ + 12f, MobilityKind.Wheeled, scratch, path, remCosts) &&
                path.Count >= 4);

            float startX = building.CenterX;
            float startZ = building.CenterZ - building.HalfZ - 12f;
            float goalX = building.CenterX;
            float goalZ = building.CenterZ + building.HalfZ + 12f;

            bool ok = nav.FindPath(startX, startZ, goalX, goalZ, MobilityKind.Wheeled, scratch, path, remCosts);
            Assert.True(ok);
            Assert.True(path.Count >= 3);

            // Straight line crosses the building, so the route must swing laterally and stay passable on every cell
            float maxLateralOffset = 0f;
            for (int i = 0; i < path.Count; i++)
            {
                Assert.True(nav.IsCellPassable(path[i], MobilityKind.Wheeled),
                    $"A* path stepped into impassable cell {path[i]}");
                nav.CellToWorld(path[i], out float px, out float pz);
                maxLateralOffset = MathF.Max(maxLateralOffset, MathF.Abs(px - startX));
            }
            Assert.True(maxLateralOffset >= 4.0f,
                $"Expected A* route around building to deviate laterally from straight line, maxOffset={maxLateralOffset:F2}m");

            // Enclosed/capped goal: a goal inside an impassable/walled core or under an expansion cap returns partial path (true), not false
            float capStartX = state.Contenders[0].X;
            float capStartZ = state.Contenders[0].Z;
            if (!nav.IsWorldPassable(capStartX, capStartZ, MobilityKind.Wheeled))
            {
                capStartX = state.Spectators.FinalCenterX;
                capStartZ = state.Spectators.FinalCenterZ;
            }
            float capGoalX = 700f;
            float capGoalZ = 700f;
            if (!nav.IsWorldPassable(capGoalX, capGoalZ, MobilityKind.Wheeled))
            {
                capGoalX = state.Spectators.FinalCenterX;
                capGoalZ = state.Spectators.FinalCenterZ;
            }
            bool partialOk = nav.FindPath(
                capStartX,
                capStartZ,
                capGoalX,
                capGoalZ,
                MobilityKind.Wheeled,
                scratch,
                path,
                remCosts,
                maxExpansions: 40);
            Assert.True(partialOk, "Expected capped A* search to return a partial path (true), not false");
            Assert.True(path.Count >= 2);
            int startCell = nav.WorldToCellIndex(capStartX, capStartZ);
            int goalCell = nav.WorldToCellIndex(capGoalX, capGoalZ);
            Assert.True(
                nav.OctileHeuristicMeters(path[^1], goalCell) < nav.OctileHeuristicMeters(startCell, goalCell),
                "Expected partial path endpoint to move closer to goal than start");

            // Truly enclosed goal (inside a large solid building interior >= 32m deep): returns partial path outside, not false
            var largeBuilding = state.SionMap.Buildings.First(b =>
                b.HalfX >= 22f &&
                b.HalfZ >= 22f &&
                !nav.IsWorldPassable(b.CenterX, b.CenterZ, MobilityKind.Wheeled));
            int encGoalCell = nav.WorldToCellIndex(largeBuilding.CenterX, largeBuilding.CenterZ);
            // Start nearby on a passable street cell
            float encStartX = largeBuilding.CenterX;
            float encStartZ = largeBuilding.CenterZ - largeBuilding.HalfZ - 16f;
            if (!nav.IsWorldPassable(encStartX, encStartZ, MobilityKind.Wheeled))
            {
                encStartX = -178f;
                encStartZ = -260f;
            }
            bool encOk = nav.FindPath(encStartX, encStartZ, largeBuilding.CenterX, largeBuilding.CenterZ, MobilityKind.Wheeled, scratch, path, remCosts);
            Assert.True(encOk, "Expected enclosed/interior goal to return partial path toward it, not false");
            int encStartCell = nav.WorldToCellIndex(encStartX, encStartZ);
            Assert.True(
                nav.OctileHeuristicMeters(path[^1], encGoalCell) < nav.OctileHeuristicMeters(encStartCell, encGoalCell),
                "Expected enclosed-goal partial path to advance closer to the enclosure");
        }

        [Fact]
        public void NavField_TerrainStampAndCollapse_DirtyOnlyAffectedCells()
        {
            var state = new MatchState(seed: 2001, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var nav = state.Nav;

            // Quiet Refresh with nothing dirty resamples 0 cells and does not bump Version
            int v0 = nav.Version;
            nav.Refresh(state);
            Assert.Equal(0, nav.LastRefreshResampledCells);
            Assert.Equal(v0, nav.Version);

            // 1. Crater terrain stamp marks only local cells dirty
            state.ApplyTerrainStamp(new TerrainStampEvent
            {
                Kind = (byte)TerrainStampKind.Crater,
                X = -178f,
                Z = -260f,
                Radius = 12f,
                Depth = 6f
            });
            nav.Refresh(state);
            Assert.True(nav.Version > v0, "Expected Refresh after Crater stamp to bump NavField.Version");
            Assert.InRange(nav.LastRefreshResampledCells, 1, 150);

            // Drain any pending time-sliced ring rebuild
            while (nav.IsRingRebuildInProgress)
            {
                nav.Refresh(state, maxRebuildPopsPerTick: 50_000);
            }

            // Quiet tick again
            int v1 = nav.Version;
            nav.Refresh(state);
            Assert.Equal(0, nav.LastRefreshResampledCells);
            Assert.Equal(v1, nav.Version);

            // 2. Building collapse bumps SionCity.TileColVersions and Refresh resamples only the dirty AABB cells
            var bldg = state.SionCity!.Catalog.Buildings.First(b =>
                (b.BoundsMax.X - b.BoundsMin.X) >= 12f &&
                (b.BoundsMax.Z - b.BoundsMin.Z) >= 12f &&
                !state.SionCity.Catalog.GetZonesForBuilding(b.BuildingId).ToArray()
                    .All(z => z.IsOverpassDeck || z.IsElevatedSpan));
            ulong allMask = bldg.ZoneCount == 64 ? ulong.MaxValue : ((1UL << bldg.ZoneCount) - 1UL);
            bool fractured = state.ApplyBuildingFracture(bldg.BuildingId, collapsedMask: allMask, damagedMask: allMask);
            Assert.True(fractured);
            nav.Refresh(state);
            Assert.True(nav.Version > v1, "Expected Refresh after building fracture to bump NavField.Version");
            Assert.InRange(nav.LastRefreshResampledCells, 1, 150);
        }

        [Fact]
        public void NavField_ParallelAi_Deterministic()
        {
            using var sSeq = new ArenaSession(
                seed: 2001,
                ArenaMapKind.Sion,
                slot0Human: false,
                skipInitialDrop: true,
                enableParallelAi: false,
                recordStepEvents: false);
            using var sPar = new ArenaSession(
                seed: 2001,
                ArenaMapKind.Sion,
                slot0Human: false,
                skipInitialDrop: true,
                enableParallelAi: true,
                recordStepEvents: false);

            const int ticksFor60Sec = 60 * 60;
            for (int t = 0; t < ticksFor60Sec; t++)
            {
                sSeq.Step();
                sPar.Step();
            }

            Assert.Equal(sSeq.State.Contenders.Count, sPar.State.Contenders.Count);
            for (int i = 0; i < sSeq.State.Contenders.Count; i++)
            {
                var a = sSeq.State.Contenders[i];
                var b = sPar.State.Contenders[i];
                Assert.Equal(a.X, b.X);
                Assert.Equal(a.Y, b.Y);
                Assert.Equal(a.Z, b.Z);
                Assert.Equal(a.Yaw, b.Yaw);
                Assert.Equal(a.Lifecycle, b.Lifecycle);
            }
        }

        private sealed class PenaltyRoutingWorldQuery : IBotWorldQuery, IBotRouteFeedback
        {
            private readonly NavField _nav;
            private readonly NavAStarScratch _scratch = new();
            private readonly List<int> _path = new();
            private readonly List<float> _remCosts = new();
            private readonly List<(int Cell, float ExpiresAt)> _penalties = new();
            private float _lastWpX;
            private float _lastWpZ;
            private float _lastWpRemCost;
            private bool _forceReplan = true;

            public float SelfX;
            public float SelfZ;
            public float SimTime;
            public bool EnableRingRouting;
            public Func<float, float, float>? TerrainHeightFunc;
            public Func<float, float, (float Nx, float Ny, float Nz)>? TerrainNormalFunc;
            public Func<float, float, float, bool>? IsPointBlockedFunc;
            public int PenaltyCount { get; private set; }
            public int LastPenalizedCell { get; private set; } = -1;

            public PenaltyRoutingWorldQuery(NavField nav)
            {
                _nav = nav;
            }

            public float MaxSensorRangeMeters => 450f;
            public float SampleTerrainHeight(float x, float z) =>
                TerrainHeightFunc is not null ? TerrainHeightFunc(x, z) : 0f;
            public (float Nx, float Ny, float Nz) SampleTerrainNormal(float x, float z) =>
                TerrainNormalFunc is not null ? TerrainNormalFunc(x, z) : (0f, 1f, 0f);
            public bool HasLineOfSight(float ax, float ay, float az, float bx, float by, float bz) => true;
            public bool RaycastStatic(Vector3 origin, Vector3 direction, float maxDistance, out float hitDistance)
            {
                hitDistance = 0f;
                return false;
            }
            public bool IsPointBlocked(float x, float z, float padding = 0f) =>
                IsPointBlockedFunc is not null && IsPointBlockedFunc(x, z, padding);

            public bool TryGetRouteWaypoint(float goalX, float goalZ, out float wpX, out float wpZ)
            {
                EnsurePlanned(ringGoal: false, goalX, goalZ);
                wpX = _lastWpX;
                wpZ = _lastWpZ;
                return _path.Count > 0;
            }

            public bool TryGetRingWaypoint(out float wpX, out float wpZ)
            {
                if (!EnableRingRouting)
                {
                    wpX = 0f;
                    wpZ = 0f;
                    return false;
                }
                EnsurePlanned(ringGoal: true, 0f, 0f);
                wpX = _lastWpX;
                wpZ = _lastWpZ;
                return _path.Count > 0;
            }

            public bool TryGetRouteCostToGo(float goalX, float goalZ, bool ringGoal, out float costToGo)
            {
                if (_forceReplan || _path.Count == 0)
                {
                    EnsurePlanned(ringGoal, goalX, goalZ);
                }
                float dx = _lastWpX - SelfX;
                float dz = _lastWpZ - SelfZ;
                costToGo = MathF.Sqrt(dx * dx + dz * dz) + _lastWpRemCost;
                return _path.Count > 0;
            }

            public void PenalizeBlockedRouteCell(float worldX, float worldZ, float durationSec = 10f)
            {
                int selfCell = _nav.WorldToCellIndex(SelfX, SelfZ);
                int cell = _nav.WorldToCellIndex(worldX, worldZ);
                if (cell == selfCell && _path.Count > 1)
                {
                    cell = _path[1];
                }
                _penalties.Add((cell, SimTime + durationSec));
                LastPenalizedCell = cell;
                PenaltyCount++;
                _forceReplan = true;
            }

            private void EnsurePlanned(bool ringGoal, float goalX, float goalZ)
            {
                Span<(int Cell, float Penalty)> penSpan = stackalloc (int Cell, float Penalty)[16];
                int n = 0;
                for (int i = 0; i < _penalties.Count && n < penSpan.Length; i++)
                {
                    if (_penalties[i].ExpiresAt > SimTime)
                    {
                        penSpan[n++] = (_penalties[i].Cell, 160f);
                    }
                }

                if (_forceReplan || _path.Count == 0)
                {
                    if (ringGoal)
                    {
                        _nav.TraceRingPath(SelfX, SelfZ, MobilityKind.Wheeled, _scratch, _path, _remCosts, penSpan[..n]);
                    }
                    else
                    {
                        _nav.FindPath(SelfX, SelfZ, goalX, goalZ, MobilityKind.Wheeled, _scratch, _path, _remCosts, penSpan[..n]);
                    }
                    _forceReplan = false;
                }

                if (_path.Count == 0)
                {
                    _lastWpX = goalX;
                    _lastWpZ = goalZ;
                    _lastWpRemCost = 0f;
                    return;
                }

                int penGen = n > 0 ? _nav.PreparePenaltyOverlay(_scratch, penSpan[..n]) : 0;
                int cursor = 0;
                float bestD2 = float.PositiveInfinity;
                for (int i = 0; i < _path.Count; i++)
                {
                    _nav.CellToWorld(_path[i], out float cx, out float cz);
                    float d2 = (cx - SelfX) * (cx - SelfX) + (cz - SelfZ) * (cz - SelfZ);
                    if (d2 < bestD2)
                    {
                        bestD2 = d2;
                        cursor = i;
                    }
                }

                int chosen = -1;
                for (int i = cursor; i < _path.Count; i++)
                {
                    _nav.CellToWorld(_path[i], out float cx, out float cz);
                    float d2 = (cx - SelfX) * (cx - SelfX) + (cz - SelfZ) * (cz - SelfZ);
                    if (d2 > 12f * 12f && _nav.HasClearLineOfTravel(SelfX, SelfZ, cx, cz, MobilityKind.Wheeled, _scratch, penGen))
                    {
                        chosen = i;
                        break;
                    }
                }
                if (chosen < 0)
                {
                    chosen = Math.Min(cursor + 1, _path.Count - 1);
                }

                if (!ringGoal && chosen == _path.Count - 1 && _path[chosen] == _nav.WorldToCellIndex(goalX, goalZ) &&
                    _nav.HasClearLineOfTravel(SelfX, SelfZ, goalX, goalZ, MobilityKind.Wheeled, _scratch, penGen))
                {
                    _lastWpX = goalX;
                    _lastWpZ = goalZ;
                    _lastWpRemCost = 0f;
                }
                else
                {
                    _nav.CellToWorld(_path[chosen], out _lastWpX, out _lastWpZ);
                    _lastWpRemCost = _remCosts[chosen];
                }
            }
        }

        [Fact]
        public void BotNavigationController_Stuck_PenalisesAndMakesRouteProgress()
        {
            var state = new MatchState(seed: 101, ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: false);
            var nav = state.Nav;

            // Find an open straight north corridor in Desert
            float startX = 0f, startZ = 0f, goalX = 0f, goalZ = 140f;
            bool foundCorridor = false;
            for (float tx = -200f; tx <= 200f && !foundCorridor; tx += 24f)
            {
                bool allClear = true;
                for (float tz = -80f; tz <= 80f; tz += 8f)
                {
                    if (!nav.IsWorldPassable(tx, tz, MobilityKind.Wheeled) ||
                        !nav.IsWorldPassable(tx - 16f, tz, MobilityKind.Wheeled) ||
                        !nav.IsWorldPassable(tx + 16f, tz, MobilityKind.Wheeled))
                    {
                        allClear = false;
                        break;
                    }
                }
                if (allClear)
                {
                    startX = tx;
                    startZ = -70f;
                    goalX = tx;
                    goalZ = 70f;
                    foundCorridor = true;
                }
            }
            Assert.True(foundCorridor);

            // Place a synthetic 4m x 3m blocker directly on the initial route cell ~16m ahead of start
            var initialScratch = new NavAStarScratch();
            var initialPath = new List<int>();
            Assert.True(nav.FindPath(startX, startZ, goalX, goalZ, MobilityKind.Wheeled, initialScratch, initialPath));
            int wallPathIdx = Math.Min(2, initialPath.Count - 1);
            nav.CellToWorld(initialPath[wallPathIdx], out float wallX, out float wallZ);

            var world = new PenaltyRoutingWorldQuery(nav);
            var controller = new BotNavigationController();
            controller.Reset(slotId: 0);

            float posX = startX;
            float posZ = startZ;
            float yaw = 0f;
            float speed = 0f;
            const float dt = 1f / 60f;

            var chassis = Catalog.Jackal;
            float costAtStuck = 0f;
            float costAtEnd = 0f;
            bool sawPenalty = false;
            int yawSignFlips = 0;
            float prevSteerSign = 0f;

            int endTick = 600;
            for (int tick = 0; tick < endTick; tick++) // up to 5.0 s after first penalty/replan
            {
                float simTime = tick * dt;
                world.SelfX = posX;
                world.SelfZ = posZ;
                world.SimTime = simTime;

                var obs = new BotObservation
                {
                    Self = new BotSelfState(
                        SlotId: 0,
                        SquadId: 0,
                        SquadSize: 1,
                        SquadRank: 0,
                        Lifecycle: ContenderLifecycle.Active,
                        RespawnsRemaining: 0,
                        Kills: 0,
                        Position: new Vector3(posX, 0f, posZ),
                        Velocity: new Vector3(MathF.Sin(yaw) * speed, 0f, MathF.Cos(yaw) * speed),
                        Rotation: Quaternion.CreateFromYawPitchRoll(yaw, 0f, 0f),
                        Yaw: yaw,
                        Speed: speed,
                        Chassis: chassis,
                        CoreHp: 100f,
                        MaxCoreHp: 100f,
                        TotalArmorRatio: 1f,
                        MaxThermalRatio: 0.1f,
                        LegIntegrity: 1f,
                        LoadoutVersion: 1,
                        DamageVersion: 1,
                        AimX: goalX,
                        AimY: 1f,
                        AimZ: goalZ,
                        DetectedByCount: 0,
                        AllWeaponsOutOfArc: false,
                        InArcWeaponCount: 1,
                        OutOfArcWeaponCount: 0,
                        DisabledWeaponCount: 0,
                        TargetHoverAltY: 0f,
                        InDropPod: false,
                        PodPhase: OrbitalPodPhase.Popped,
                        PodWaveIndex: 0,
                        PodPosition: Vector3.Zero,
                        PodVelocity: Vector3.Zero,
                        PodYaw: yaw,
                        PodLookForward: new Vector2(MathF.Sin(yaw), MathF.Cos(yaw)),
                        PodLastAgl: 0f,
                        PodTargetX: posX,
                        PodTargetZ: posZ,
                        AllowFlatRoofLanding: false),
                    Match = new BotMatchContext(
                        MatchTime: simTime,
                        Dt: dt,
                        MaxSimTime: 180f,
                        MapKind: ArenaMapKind.Desert,
                        ArenaHalfExtent: state.Terrain.MapHalfExtent,
                        SquadSize: 1,
                        SafeRingCenterX: 0f,
                        SafeRingCenterZ: 0f,
                        SafeRingRadius: 700f,
                        SafeRingStartRadius: 700f,
                        SafeRingEndRadius: 45f,
                        SafeRingShrinkRateMps: 1.5f,
                        GraceRemainingSec: 0f,
                        DropWave: default),
                    World = world
                };

                controller.BeginTick(in obs);
                var steerOut = controller.SteerTowardGoal(in obs, goalX, goalZ, false, goalX, goalZ);

                if (world.PenaltyCount > 0 && !sawPenalty)
                {
                    sawPenalty = true;
                    world.TryGetRouteCostToGo(goalX, goalZ, false, out costAtStuck);
                    endTick = Math.Min(endTick, tick + 300);
                }
                if (sawPenalty && !controller.IsRecovering && MathF.Abs(steerOut.Steer) > 0.25f)
                {
                    float sSign = MathF.Sign(steerOut.Steer);
                    if (prevSteerSign != 0f && sSign != prevSteerSign)
                    {
                        yawSignFlips++;
                    }
                    prevSteerSign = sSign;
                }

                // Kinematic tank-steer integration against synthetic 4m blocker at [wallX-2.0..wallX+2.0, wallZ-1.5..wallZ+1.5]
                yaw = MatchRules.NormalizeAngle(yaw - steerOut.Steer * 2.0f * dt);
                float nextSpeed = steerOut.Throttle * 11f;
                float nextX = posX + MathF.Sin(yaw) * nextSpeed * dt;
                float nextZ = posZ + MathF.Cos(yaw) * nextSpeed * dt;

                bool hitsWall = MathF.Abs(nextX - wallX) <= 2.0f && MathF.Abs(nextZ - wallZ) <= 1.5f;
                if (hitsWall)
                {
                    speed = 0f;
                }
                else
                {
                    posX = nextX;
                    posZ = nextZ;
                    speed = MathF.Abs(nextSpeed);
                }
            }

            world.SelfX = posX;
            world.SelfZ = posZ;
            world.SimTime = 5.0f;
            world.TryGetRouteCostToGo(goalX, goalZ, false, out costAtEnd);

            Assert.True(sawPenalty, "Expected stuck recovery to penalize the blocked cell and replan");
            Assert.True(posZ > wallZ + 4f,
                $"Expected bot to route around synthetic wall past z={wallZ:F1}, ended at ({posX:F1},{posZ:F1}) yaw={yaw:F2} penalties={world.PenaltyCount} penCell={world.LastPenalizedCell} startX={startX:F1}");
            Assert.True(costAtEnd < costAtStuck - 10f,
                $"Expected route cost-to-go to fall within 5 s after replan (stuck={costAtStuck:F1}, end={costAtEnd:F1})");
            Assert.True(yawSignFlips <= 3, $"Expected no back-and-forth steering loop, saw {yawSignFlips} flips");
        }

        [Theory]
        [InlineData("utility__kite_sniper")]
        [InlineData("goap__flank_ambush")]
        [InlineData("bt__zone_controller")]
        public void Brains_RingEscape_RoutesViaRingField_NotRawSafeCenter(string botId)
        {
            var state = new MatchState(seed: 2001, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var nav = state.Nav;

            // Pick a passable giant-component spot >= 120m from FinalCenter so TraceRingPath has a distinct non-zero heading
            float cfx = state.Spectators.FinalCenterX;
            float cfz = state.Spectators.FinalCenterZ;
            float selfX = 0f, selfZ = 0f;
            float ringWpX = 0f, ringWpZ = 0f;
            float fakeSafeCenterX = 0f, fakeSafeCenterZ = 0f;
            float ringYaw = 0f;
            bool found = false;
            var world = new PenaltyRoutingWorldQuery(nav) { EnableRingRouting = true };

            for (int k = 0; k < 400 && !found; k++)
            {
                float ang = k * 0.31f;
                float r = 160f + (k % 5) * 40f;
                float tx = cfx + MathF.Cos(ang) * r;
                float tz = cfz + MathF.Sin(ang) * r;
                if (!nav.IsWorldPassable(tx, tz, MobilityKind.Wheeled) ||
                    float.IsInfinity(nav.GetRingCostAtWorld(tx, tz, MobilityKind.Wheeled)))
                {
                    continue;
                }
                world.SelfX = tx;
                world.SelfZ = tz;
                if (world.TryGetRingWaypoint(out float wx, out float wz))
                {
                    float wDx = wx - tx;
                    float wDz = wz - tz;
                    if (wDx * wDx + wDz * wDz > 6f * 6f)
                    {
                        float rYaw = MathF.Atan2(wDx, wDz);
                        float oYaw = MatchRules.NormalizeAngle(rYaw + MathF.PI);
                        float ox = tx + MathF.Sin(oYaw) * 80f;
                        float oz = tz + MathF.Cos(oYaw) * 80f;
                        if (nav.IsWorldPassable(ox, oz, MobilityKind.Wheeled) &&
                            nav.HasClearLineOfTravel(tx, tz, ox, oz, MobilityKind.Wheeled))
                        {
                            selfX = tx;
                            selfZ = tz;
                            ringWpX = wx;
                            ringWpZ = wz;
                            ringYaw = rYaw;
                            fakeSafeCenterX = ox;
                            fakeSafeCenterZ = oz;
                            found = true;
                        }
                    }
                }
            }
            Assert.True(found);

            // Reset world query cache after probing setup so brain.Decide plans fresh from selfX/selfZ
            world = new PenaltyRoutingWorldQuery(nav) { EnableRingRouting = true, SelfX = selfX, SelfZ = selfZ };

            float safeRadius = 35f; // self is 80m from fakeSafeCenter -> ringMargin = -45m (well outside ring)

            // Face 90 degrees left of ringYaw so turning toward ringWp requires turning RIGHT (steer < 0),
            // whereas turning toward fakeSafeCenter (180 deg from ringWp) requires turning LEFT (steer > 0).
            float startYaw = MatchRules.NormalizeAngle(ringYaw - MathF.PI * 0.5f);

            var brain = BotRegistry.Create(botId);
            brain.Reset(matchSeed: 2001, slotId: 0, squadId: 0, ArenaMapKind.Sion);

            var obs = new BotObservation
            {
                Self = new BotSelfState(
                    SlotId: 0,
                    SquadId: 0,
                    SquadSize: 1,
                    SquadRank: 0,
                    Lifecycle: ContenderLifecycle.Active,
                    RespawnsRemaining: 0,
                    Kills: 0,
                    Position: new Vector3(selfX, 0f, selfZ),
                    Velocity: Vector3.Zero,
                    Rotation: Quaternion.CreateFromYawPitchRoll(startYaw, 0f, 0f),
                    Yaw: startYaw,
                    Speed: 0f,
                    Chassis: Catalog.Jackal,
                    CoreHp: 100f,
                    MaxCoreHp: 100f,
                    TotalArmorRatio: 1f,
                    MaxThermalRatio: 0.1f,
                    LegIntegrity: 1f,
                    LoadoutVersion: 1,
                    DamageVersion: 1,
                    AimX: selfX,
                    AimY: 1f,
                    AimZ: selfZ + 40f,
                    DetectedByCount: 0,
                    AllWeaponsOutOfArc: false,
                    InArcWeaponCount: 1,
                    OutOfArcWeaponCount: 0,
                    DisabledWeaponCount: 0,
                    TargetHoverAltY: 0f,
                    InDropPod: false,
                    PodPhase: OrbitalPodPhase.Popped,
                    PodWaveIndex: 0,
                    PodPosition: Vector3.Zero,
                    PodVelocity: Vector3.Zero,
                    PodYaw: startYaw,
                    PodLookForward: new Vector2(MathF.Sin(startYaw), MathF.Cos(startYaw)),
                    PodLastAgl: 0f,
                    PodTargetX: selfX,
                    PodTargetZ: selfZ,
                    AllowFlatRoofLanding: false),
                Match = new BotMatchContext(
                    MatchTime: 60f,
                    Dt: 1f / 60f,
                    MaxSimTime: 180f,
                    MapKind: ArenaMapKind.Sion,
                    ArenaHalfExtent: state.Terrain.MapHalfExtent,
                    SquadSize: 1,
                    SafeRingCenterX: fakeSafeCenterX,
                    SafeRingCenterZ: fakeSafeCenterZ,
                    SafeRingRadius: safeRadius,
                    SafeRingStartRadius: 1150f,
                    SafeRingEndRadius: 45f,
                    SafeRingShrinkRateMps: 2.0f,
                    GraceRemainingSec: 0f,
                    DropWave: default),
                World = world
            };

            var dec = brain.Decide(in obs);
            // With startYaw = ringYaw - pi/2, yawError(ringYaw) = +pi/2 => steer = -Clamp(pi/2 * 1.95) < -0.5.
            // If ringGoal were mutated to false, routing to fakeSafeCenter (oppYaw) gives yawError = -pi/2 => steer > +0.5.
            Assert.True(dec.Steer < -0.5f,
                $"Expected {botId} to steer via TryGetRingWaypoint (steer < -0.5), got steer={dec.Steer:F2}");
            Assert.True(dec.Throttle > 0.2f);
        }

        [Fact]
        public void BotNavigationController_SteepPit_SustainedClimbPenalizesAndEscapes_AndNeverRamsWalls()
        {
            var state = new MatchState(seed: 101, ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: false);
            var nav = state.Nav;
            float startX = 0f, startZ = -70f, goalX = 0f, goalZ = 70f;
            for (float tx = -200f; tx <= 200f; tx += 24f)
            {
                bool clear = true;
                for (float tz = -80f; tz <= 80f; tz += 8f)
                {
                    if (!nav.IsWorldPassable(tx, tz, MobilityKind.Wheeled))
                    {
                        clear = false;
                        break;
                    }
                }
                if (clear)
                {
                    startX = tx;
                    goalX = tx;
                    break;
                }
            }

            // Part A: Genuine steep pit (Ny < 0.84, rising ground ahead, NO solid obstacle) activates sustained climb,
            // reverses >= 0.70s, applies penalty, and climbs out without getting trapped.
            var pitWorld = new PenaltyRoutingWorldQuery(nav)
            {
                TerrainHeightFunc = (x, z) => z * 0.45f, // steep 0.45 rise/m -> > 0.90m over 3m ahead
                TerrainNormalFunc = (x, z) => (0f, 0.78f, -0.62f), // Ny < 0.84
                IsPointBlockedFunc = (x, z, pad) => false
            };

            var controller = new BotNavigationController();
            controller.Reset(slotId: 0);
            float posX = startX, posZ = startZ, yaw = 0f, speed = 0f;
            const float dt = 1f / 60f;
            int stuckStarts = 0;
            bool wasRecovering = false;
            int reverseTicksOnSecondStuck = 0;
            bool sawSustainedClimbThrottle = false;

            for (int tick = 0; tick < 320; tick++)
            {
                float simTime = tick * dt;
                pitWorld.SelfX = posX;
                pitWorld.SelfZ = posZ;
                pitWorld.SimTime = simTime;

                var obs = new BotObservation
                {
                    Self = new BotSelfState(
                        SlotId: 0, SquadId: 0, SquadSize: 1, SquadRank: 0,
                        Lifecycle: ContenderLifecycle.Active, RespawnsRemaining: 0, Kills: 0,
                        Position: new Vector3(posX, pitWorld.SampleTerrainHeight(posX, posZ), posZ),
                        Velocity: new Vector3(MathF.Sin(yaw) * speed, speed > 2f ? 0.5f : 0f, MathF.Cos(yaw) * speed),
                        Rotation: Quaternion.CreateFromYawPitchRoll(yaw, 0f, 0f),
                        Yaw: yaw, Speed: speed, Chassis: Catalog.Jackal,
                        CoreHp: 100f, MaxCoreHp: 100f, TotalArmorRatio: 1f, MaxThermalRatio: 0.1f, LegIntegrity: 1f,
                        LoadoutVersion: 1, DamageVersion: 1,
                        AimX: goalX, AimY: 1f, AimZ: goalZ,
                        DetectedByCount: 0, AllWeaponsOutOfArc: false, InArcWeaponCount: 1, OutOfArcWeaponCount: 0, DisabledWeaponCount: 0,
                        TargetHoverAltY: 0f, InDropPod: false, PodPhase: OrbitalPodPhase.Popped, PodWaveIndex: 0,
                        PodPosition: Vector3.Zero, PodVelocity: Vector3.Zero, PodYaw: yaw,
                        PodLookForward: new Vector2(MathF.Sin(yaw), MathF.Cos(yaw)),
                        PodLastAgl: 0f, PodTargetX: posX, PodTargetZ: posZ, AllowFlatRoofLanding: false),
                    Match = new BotMatchContext(
                        simTime, dt, 180f, ArenaMapKind.Desert, state.Terrain.MapHalfExtent, 1,
                        0f, 0f, 700f, 700f, 45f, 1.5f, 0f, default),
                    World = pitWorld
                };

                controller.BeginTick(in obs);
                var steerOut = controller.SteerTowardGoal(in obs, goalX, goalZ, false, goalX, goalZ);

                if (steerOut.InUnstuckRecovery && !wasRecovering)
                {
                    stuckStarts++;
                }
                wasRecovering = steerOut.InUnstuckRecovery;

                if (stuckStarts == 2 && steerOut.InUnstuckRecovery)
                {
                    if (steerOut.Throttle < 0f)
                    {
                        reverseTicksOnSecondStuck++;
                    }
                    else if (steerOut.Throttle > 0.9f)
                    {
                        sawSustainedClimbThrottle = true;
                    }
                }

                // First 2.5s stall speed in pit to trigger 2nd stuck (_unstuckSustainedClimb), then allow climbing
                if (tick < 155 && steerOut.Throttle > 0f)
                {
                    speed = 0f;
                }
                else
                {
                    yaw = MatchRules.NormalizeAngle(yaw - steerOut.Steer * 2.0f * dt);
                    float v = steerOut.Throttle * 11f;
                    posX += MathF.Sin(yaw) * v * dt;
                    posZ += MathF.Cos(yaw) * v * dt;
                    speed = MathF.Abs(v);
                }
            }

            Assert.True(stuckStarts >= 2, $"Expected >=2 stuck recoveries to trigger sustained climb, got {stuckStarts}");
            Assert.True(pitWorld.PenaltyCount >= 2, $"Expected sustained climb to penalize blocked cell, got {pitWorld.PenaltyCount}");
            Assert.True(reverseTicksOnSecondStuck >= 40, $"Expected >=0.67s reverse before climb, got {reverseTicksOnSecondStuck} ticks");
            Assert.True(sawSustainedClimbThrottle, "Expected sustained climb forward leg when non-blocked");

            // Part B: Blocked wall with steep terrain normal MUST NOT enter sustained climb or clamp steer into wall
            var wallWorld = new PenaltyRoutingWorldQuery(nav)
            {
                TerrainHeightFunc = (x, z) => z * 0.45f,
                TerrainNormalFunc = (x, z) => (0f, 0.78f, -0.62f),
                IsPointBlockedFunc = (x, z, pad) => z >= -52.5f
            };
            var wallCtrl = new BotNavigationController();
            wallCtrl.Reset(slotId: 0);
            float wPosX = startX, wPosZ = -54f, wYaw = 0f, wSpeed = 0f;
            int clampedFullForwardTicksAgainstWall = 0;

            for (int tick = 0; tick < 240; tick++)
            {
                float simTime = tick * dt;
                wallWorld.SelfX = wPosX;
                wallWorld.SelfZ = wPosZ;
                wallWorld.SimTime = simTime;
                var obs = new BotObservation
                {
                    Self = new BotSelfState(
                        SlotId: 0, SquadId: 0, SquadSize: 1, SquadRank: 0,
                        Lifecycle: ContenderLifecycle.Active, RespawnsRemaining: 0, Kills: 0,
                        Position: new Vector3(wPosX, 0f, wPosZ),
                        Velocity: Vector3.Zero,
                        Rotation: Quaternion.CreateFromYawPitchRoll(wYaw, 0f, 0f),
                        Yaw: wYaw, Speed: wSpeed, Chassis: Catalog.Jackal,
                        CoreHp: 100f, MaxCoreHp: 100f, TotalArmorRatio: 1f, MaxThermalRatio: 0.1f, LegIntegrity: 1f,
                        LoadoutVersion: 1, DamageVersion: 1,
                        AimX: goalX, AimY: 1f, AimZ: goalZ,
                        DetectedByCount: 0, AllWeaponsOutOfArc: false, InArcWeaponCount: 1, OutOfArcWeaponCount: 0, DisabledWeaponCount: 0,
                        TargetHoverAltY: 0f, InDropPod: false, PodPhase: OrbitalPodPhase.Popped, PodWaveIndex: 0,
                        PodPosition: Vector3.Zero, PodVelocity: Vector3.Zero, PodYaw: wYaw,
                        PodLookForward: new Vector2(MathF.Sin(wYaw), MathF.Cos(wYaw)),
                        PodLastAgl: 0f, PodTargetX: wPosX, PodTargetZ: wPosZ, AllowFlatRoofLanding: false),
                    Match = new BotMatchContext(
                        simTime, dt, 180f, ArenaMapKind.Desert, state.Terrain.MapHalfExtent, 1,
                        0f, 0f, 700f, 700f, 45f, 1.5f, 0f, default),
                    World = wallWorld
                };
                wallCtrl.BeginTick(in obs);
                var steerOut = wallCtrl.SteerTowardGoal(in obs, goalX, goalZ, false, goalX, goalZ);
                if (steerOut.InUnstuckRecovery && steerOut.Throttle > 0.9f && MathF.Abs(steerOut.Steer) <= 0.25f)
                {
                    clampedFullForwardTicksAgainstWall++;
                }
                if (steerOut.Throttle < 0f)
                {
                    wYaw = MatchRules.NormalizeAngle(wYaw - steerOut.Steer * 2.0f * dt);
                    wPosX += MathF.Sin(wYaw) * steerOut.Throttle * 11f * dt;
                    wPosZ += MathF.Cos(wYaw) * steerOut.Throttle * 11f * dt;
                    wSpeed = MathF.Abs(steerOut.Throttle * 11f);
                }
                else
                {
                    wSpeed = 0f; // pinned against wall when pushing forward
                }
            }

            Assert.Equal(0, clampedFullForwardTicksAgainstWall);
        }

        [Fact]
        public void BotNavigationController_TrackChasedDrop_DoesNotTimeoutWhileMakingRouteProgress()
        {
            var state = new MatchState(seed: 101, ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: false);
            var nav = state.Nav;
            float startX = 0f, startZ = -120f, goalX = 0f, goalZ = 120f;
            for (float tx = -200f; tx <= 200f; tx += 24f)
            {
                bool clear = true;
                for (float tz = -130f; tz <= 130f; tz += 8f)
                {
                    if (!nav.IsWorldPassable(tx, tz, MobilityKind.Wheeled))
                    {
                        clear = false;
                        break;
                    }
                }
                if (clear)
                {
                    startX = tx;
                    goalX = tx;
                    break;
                }
            }

            var world = new PenaltyRoutingWorldQuery(nav);
            var controller = new BotNavigationController();
            controller.Reset(slotId: 0);

            float posX = startX, posZ = startZ, yaw = 0f, speed = 11f;
            const float dt = 1f / 60f;
            const int dropId = 42;

            // Phase 1: 6.0 seconds (> timeoutSec=4.5s) making steady route progress toward the drop
            for (int tick = 0; tick < 360; tick++)
            {
                float simTime = tick * dt;
                world.SelfX = posX;
                world.SelfZ = posZ;
                world.SimTime = simTime;

                var obs = new BotObservation
                {
                    Self = new BotSelfState(
                        SlotId: 0, SquadId: 0, SquadSize: 1, SquadRank: 0,
                        Lifecycle: ContenderLifecycle.Active, RespawnsRemaining: 0, Kills: 0,
                        Position: new Vector3(posX, 0f, posZ),
                        Velocity: new Vector3(0f, 0f, speed),
                        Rotation: Quaternion.CreateFromYawPitchRoll(yaw, 0f, 0f),
                        Yaw: yaw, Speed: speed, Chassis: Catalog.Jackal,
                        CoreHp: 100f, MaxCoreHp: 100f, TotalArmorRatio: 1f, MaxThermalRatio: 0.1f, LegIntegrity: 1f,
                        LoadoutVersion: 1, DamageVersion: 1,
                        AimX: goalX, AimY: 1f, AimZ: goalZ,
                        DetectedByCount: 0, AllWeaponsOutOfArc: false, InArcWeaponCount: 1, OutOfArcWeaponCount: 0, DisabledWeaponCount: 0,
                        TargetHoverAltY: 0f, InDropPod: false, PodPhase: OrbitalPodPhase.Popped, PodWaveIndex: 0,
                        PodPosition: Vector3.Zero, PodVelocity: Vector3.Zero, PodYaw: yaw,
                        PodLookForward: new Vector2(0f, 1f),
                        PodLastAgl: 0f, PodTargetX: posX, PodTargetZ: posZ, AllowFlatRoofLanding: false),
                    Match = new BotMatchContext(
                        simTime, dt, 180f, ArenaMapKind.Desert, state.Terrain.MapHalfExtent, 1,
                        0f, 0f, 700f, 700f, 45f, 1.5f, 0f, default),
                    World = world
                };

                controller.BeginTick(in obs);
                controller.SteerTowardGoal(in obs, goalX, goalZ, false, goalX, goalZ, chasedDropId: dropId);
                controller.TrackChasedDrop(dropId, dt, timeoutSec: 4.5f);

                posZ += 8.0f * dt;
            }

            Assert.False(controller.IsDropIgnored(dropId),
                "Expected TrackChasedDrop NOT to ignore drop while route cost-to-go is decreasing");

            // Phase 2: freeze in place (no route progress) for 5.0 seconds -> drop must be ignored
            for (int tick = 360; tick < 660; tick++)
            {
                float simTime = tick * dt;
                world.SelfX = posX;
                world.SelfZ = posZ;
                world.SimTime = simTime;

                var obs = new BotObservation
                {
                    Self = new BotSelfState(
                        SlotId: 0, SquadId: 0, SquadSize: 1, SquadRank: 0,
                        Lifecycle: ContenderLifecycle.Active, RespawnsRemaining: 0, Kills: 0,
                        Position: new Vector3(posX, 0f, posZ),
                        Velocity: Vector3.Zero,
                        Rotation: Quaternion.CreateFromYawPitchRoll(yaw, 0f, 0f),
                        Yaw: yaw, Speed: 0f, Chassis: Catalog.Jackal,
                        CoreHp: 100f, MaxCoreHp: 100f, TotalArmorRatio: 1f, MaxThermalRatio: 0.1f, LegIntegrity: 1f,
                        LoadoutVersion: 1, DamageVersion: 1,
                        AimX: goalX, AimY: 1f, AimZ: goalZ,
                        DetectedByCount: 0, AllWeaponsOutOfArc: false, InArcWeaponCount: 1, OutOfArcWeaponCount: 0, DisabledWeaponCount: 0,
                        TargetHoverAltY: 0f, InDropPod: false, PodPhase: OrbitalPodPhase.Popped, PodWaveIndex: 0,
                        PodPosition: Vector3.Zero, PodVelocity: Vector3.Zero, PodYaw: yaw,
                        PodLookForward: new Vector2(0f, 1f),
                        PodLastAgl: 0f, PodTargetX: posX, PodTargetZ: posZ, AllowFlatRoofLanding: false),
                    Match = new BotMatchContext(
                        simTime, dt, 180f, ArenaMapKind.Desert, state.Terrain.MapHalfExtent, 1,
                        0f, 0f, 700f, 700f, 45f, 1.5f, 0f, default),
                    World = world
                };

                controller.BeginTick(in obs);
                controller.SteerTowardGoal(in obs, goalX, goalZ, false, goalX, goalZ, chasedDropId: dropId);
                controller.TrackChasedDrop(dropId, dt, timeoutSec: 4.5f);
            }

            Assert.True(controller.IsDropIgnored(dropId),
                "Expected TrackChasedDrop to ignore drop after 4.5s without route progress");
        }

        [Fact]
        public void NavField_InitialScars_UpdatesPassabilityAndRingField()
        {
            var pristine = new MatchState(seed: 2001, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            // Pick a passable street cell outside the final ring disk
            int streetCell = -1;
            float sx = 0f, sz = 0f;
            for (int c = 0; c < pristine.Nav.CellCount; c++)
            {
                if (!pristine.Nav.IsCellPassable(c, MobilityKind.Wheeled) ||
                    pristine.Nav.GetRingCost(c, MobilityKind.Wheeled) < 80f)
                {
                    continue;
                }
                pristine.Nav.CellToWorld(c, out float wx, out float wz);
                if (MathF.Abs(wx) < 300f && MathF.Abs(wz) < 300f)
                {
                    streetCell = c;
                    sx = wx;
                    sz = wz;
                    break;
                }
            }
            Assert.True(streetCell >= 0);

            pristine.ApplyTerrainStamp(new TerrainStampEvent
            {
                Kind = (byte)TerrainStampKind.Crater,
                X = sx,
                Z = sz,
                Radius = 14f,
                Depth = 8f
            });
            var snapshot = pristine.ScarLedger.ToSnapshot();

            var reloaded = new MatchState(seed: 2001, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false, initialScars: snapshot);
            int mismatches = 0;
            for (int dz = -3; dz <= 3; dz++)
            {
                for (int dx = -3; dx <= 3; dx++)
                {
                    float wx = sx + dx * NavField.CellSizeMeters;
                    float wz = sz + dz * NavField.CellSizeMeters;
                    bool gt = GroundTraversal.IsOpen(reloaded, wx, wz);
                    bool nv = reloaded.Nav.IsWorldPassable(wx, wz, MobilityKind.Wheeled);
                    if (gt != nv)
                    {
                        mismatches++;
                    }
                    int cellIdx = reloaded.Nav.WorldToCellIndex(wx, wz);
                    reloaded.Nav.CellToWorld(cellIdx, out float cx, out float cz);
                    for (int dir = 0; dir < 4; dir++)
                    {
                        float nx = cx + (dir == 0 ? NavField.CellSizeMeters : dir == 1 ? -NavField.CellSizeMeters : 0f);
                        float nz = cz + (dir == 2 ? NavField.CellSizeMeters : dir == 3 ? -NavField.CellSizeMeters : 0f);
                        bool stepGt = GroundTraversal.IsStepPassable(reloaded, cx, cz, nx, nz, MobilityKind.Wheeled);
                        bool edgeNv = reloaded.Nav.IsEdgePassable(cellIdx, dir, MobilityKind.Wheeled);
                        if (stepGt != edgeNv)
                        {
                            mismatches++;
                        }
                    }
                }
            }
            Assert.Equal(0, mismatches);
        }

        [Fact]
        public void NavField_RepeatedCraters_DoNotStarveRingRebuild_AndTraceAvoidsImpassable()
        {
            var state = new MatchState(seed: 2001, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var nav = state.Nav;
            var scratch = new NavAStarScratch();
            var path = new List<int>(64);

            // Pick a contender in giant component outside the final disk and trace its initial ring path
            var c0 = state.Contenders.First(c =>
                nav.IsWorldPassable(c.X, c.Z, MobilityKind.Wheeled) &&
                nav.GetRingCostAtWorld(c.X, c.Z, MobilityKind.Wheeled) > 120f);
            Assert.True(nav.TraceRingPath(c0.X, c0.Z, MobilityKind.Wheeled, scratch, path));
            Assert.True(path.Count >= 6);

            // Crater cell 3 steps ahead on the ring path
            nav.CellToWorld(path[3], out float craterX, out float craterZ);
            state.ApplyTerrainStamp(new TerrainStampEvent
            {
                Kind = (byte)TerrainStampKind.Crater,
                X = craterX,
                Z = craterZ,
                Radius = 14f,
                Depth = 8f
            });
            nav.Refresh(state);
            Assert.True(nav.IsRingRebuildInProgress);

            // Immediately on tick 1 during active rebuild, TraceRingPath must NOT return any impassable cell
            Assert.True(nav.TraceRingPath(c0.X, c0.Z, MobilityKind.Wheeled, scratch, path));
            for (int i = 0; i < path.Count; i++)
            {
                Assert.True(nav.IsCellPassable(path[i], MobilityKind.Wheeled),
                    $"TraceRingPath emitted impassable cell {path[i]} during active rebuild");
            }

            // Stamp additional craters every 15 ticks (well under the ~58-tick rebuild duration) and verify rebuilds complete
            int startCompletions = nav.CompletedRingRebuilds;
            for (int t = 1; t <= 140; t++)
            {
                if (t % 15 == 0)
                {
                    state.ApplyTerrainStamp(new TerrainStampEvent
                    {
                        Kind = (byte)TerrainStampKind.Crater,
                        X = craterX + (t % 3) * 16f,
                        Z = craterZ - 32f,
                        Radius = 10f,
                        Depth = 6f
                    });
                }
                nav.Refresh(state);
            }

            int completions = nav.CompletedRingRebuilds - startCompletions;
            Assert.True(completions >= 2, $"Expected ring rebuilds to complete without starvation under 15-tick craters, got {completions}");
        }

        [Fact]
        public void NavField_TrySnapStart_DoesNotCrossWall()
        {
            var state = new MatchState(seed: 2001, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var nav = state.Nav;
            var scratch = new NavAStarScratch();
            var path = new List<int>(64);

            // Find a Sion building with passable streets on both West and East sides, and pick a start point
            // on the West side physically outside the building footprint (!IsSolidBuildingAtXz(..., 0))
            // yet inside the 2m padding (!nav.IsWorldPassable).
            float startX = 0f, startZ = 0f, westStreetX = 0f, eastStreetX = 0f, streetZ = 0f;
            bool found = false;
            foreach (var b in state.SionMap!.Buildings)
            {
                if (b.HalfX < 4f || b.HalfX > 10f || b.HalfZ < 8f)
                {
                    continue;
                }
                float wx = b.CenterX - b.HalfX - 1.0f; // 1m outside West wall (inside 2m padding)
                float wz = b.CenterZ;
                float wsx = b.CenterX - b.HalfX - 10f;
                float esx = b.CenterX + b.HalfX + 10f;
                if (!state.IsSolidBuildingAtXz(wx, wz, 0.1f) &&
                    !nav.IsWorldPassable(wx, wz, MobilityKind.Wheeled) &&
                    nav.IsWorldPassable(wsx, wz, MobilityKind.Wheeled) &&
                    nav.IsWorldPassable(esx, wz, MobilityKind.Wheeled) &&
                    !float.IsInfinity(nav.GetRingCostAtWorld(wsx, wz, MobilityKind.Wheeled)) &&
                    !float.IsInfinity(nav.GetRingCostAtWorld(esx, wz, MobilityKind.Wheeled)) &&
                    nav.GetComponentId(nav.WorldToCellIndex(wsx, wz), MobilityKind.Wheeled) ==
                    nav.GetComponentId(nav.WorldToCellIndex(esx, wz), MobilityKind.Wheeled))
                {
                    startX = wx;
                    startZ = wz;
                    westStreetX = wsx;
                    eastStreetX = esx;
                    streetZ = wz;
                    found = true;
                    break;
                }
            }
            Assert.True(found, "Expected to find a Sion building wall with padding start and West/East streets");

            Assert.True(nav.FindPath(startX, startZ, eastStreetX, streetZ, MobilityKind.Wheeled, scratch, path));
            nav.CellToWorld(path[0], out float snapX, out float snapZ);
            // Snap cell must be on the West side of the building (not snapped across the building to East street)
            Assert.True(snapX < startX + 2f,
                $"Expected FindPath start snap from West padding ({startX:F1},{startZ:F1}) not to cross wall to East ({snapX:F1},{snapZ:F1})");

            Assert.True(nav.TraceRingPath(startX, startZ, MobilityKind.Wheeled, scratch, path));
            nav.CellToWorld(path[0], out float ringSnapX, out float ringSnapZ);
            Assert.True(ringSnapX < startX + 2f,
                $"Expected TraceRingPath start snap from West padding ({startX:F1},{startZ:F1}) not to cross wall to East ({ringSnapX:F1},{ringSnapZ:F1})");
        }

        [Fact]
        public void BotNavigationController_OutOfArcAim_DoesNotOverrideRingEscapeOrOffRoute()
        {
            var state = new MatchState(seed: 101, ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: false);
            var nav = state.Nav;
            var world = new PenaltyRoutingWorldQuery(nav) { EnableRingRouting = true };

            // Pick a passable spot outside final disk where ring route goes roughly North/South/East/West
            float cfx = state.Spectators.FinalCenterX;
            float cfz = state.Spectators.FinalCenterZ;
            float selfX = 0f, selfZ = 0f, ringWpX = 0f, ringWpZ = 0f;
            bool found = false;
            for (int k = 0; k < 200 && !found; k++)
            {
                float ang = k * 0.37f;
                float tx = cfx + MathF.Cos(ang) * 180f;
                float tz = cfz + MathF.Sin(ang) * 180f;
                if (!nav.IsWorldPassable(tx, tz, MobilityKind.Wheeled) ||
                    float.IsInfinity(nav.GetRingCostAtWorld(tx, tz, MobilityKind.Wheeled)))
                {
                    continue;
                }
                world.SelfX = tx;
                world.SelfZ = tz;
                if (world.TryGetRingWaypoint(out float wx, out float wz) &&
                    (wx - tx) * (wx - tx) + (wz - tz) * (wz - tz) > 8f * 8f)
                {
                    selfX = tx;
                    selfZ = tz;
                    ringWpX = wx;
                    ringWpZ = wz;
                    found = true;
                }
            }
            Assert.True(found);

            float routeYaw = MathF.Atan2(ringWpX - selfX, ringWpZ - selfZ);
            // Face 90 deg left of routeYaw; aim target is 90 deg right (opposite of routeYaw -> +180 deg from routeYaw)
            float selfYaw = MatchRules.NormalizeAngle(routeYaw - MathF.PI * 0.5f);
            float oppYaw = MatchRules.NormalizeAngle(routeYaw + MathF.PI);
            float aimX = selfX + MathF.Sin(oppYaw) * 80f;
            float aimZ = selfZ + MathF.Cos(oppYaw) * 80f;

            var controller = new BotNavigationController();
            controller.Reset(slotId: 0);

            var obs = new BotObservation
            {
                Self = new BotSelfState(
                    SlotId: 0, SquadId: 0, SquadSize: 1, SquadRank: 0,
                    Lifecycle: ContenderLifecycle.Active, RespawnsRemaining: 0, Kills: 0,
                    Position: new Vector3(selfX, 0f, selfZ),
                    Velocity: Vector3.Zero,
                    Rotation: Quaternion.CreateFromYawPitchRoll(selfYaw, 0f, 0f),
                    Yaw: selfYaw, Speed: 0f, Chassis: Catalog.Jackal,
                    CoreHp: 100f, MaxCoreHp: 100f, TotalArmorRatio: 1f, MaxThermalRatio: 0.1f, LegIntegrity: 1f,
                    LoadoutVersion: 1, DamageVersion: 1,
                    AimX: aimX, AimY: 1f, AimZ: aimZ,
                    DetectedByCount: 0, AllWeaponsOutOfArc: false, InArcWeaponCount: 0, OutOfArcWeaponCount: 1, DisabledWeaponCount: 0,
                    TargetHoverAltY: 0f, InDropPod: false, PodPhase: OrbitalPodPhase.Popped, PodWaveIndex: 0,
                    PodPosition: Vector3.Zero, PodVelocity: Vector3.Zero, PodYaw: selfYaw,
                    PodLookForward: new Vector2(MathF.Sin(selfYaw), MathF.Cos(selfYaw)),
                    PodLastAgl: 0f, PodTargetX: selfX, PodTargetZ: selfZ, AllowFlatRoofLanding: false),
                Match = new BotMatchContext(
                    60f, 1f / 60f, 180f, ArenaMapKind.Desert, state.Terrain.MapHalfExtent, 1,
                    cfx, cfz, 60f, 700f, 45f, 1.5f, 0f, default),
                World = world
            };

            controller.BeginTick(in obs);
            var ringSteer = controller.SteerTowardGoal(in obs, cfx, cfz, hasCombatTarget: true, aimX, aimZ, ringGoal: true);
            Assert.True(ringSteer.Steer < -0.5f, $"Ring escape must steer toward route, not opposite aim (steer={ringSteer.Steer:F2})");

            var routeSteer = controller.SteerTowardGoal(in obs, ringWpX, ringWpZ, hasCombatTarget: true, aimX, aimZ, ringGoal: false);
            Assert.True(routeSteer.Steer < -0.5f, $"Off-route out-of-arc aim must not steer opposite route (steer={routeSteer.Steer:F2})");
        }

        [Fact]
        public void NavField_HasClearLineOfTravel_RejectsDiagonalCornerCut()
        {
            // Part A: Real Sion building corner pinch (-564,-596) -> (-556,-588)
            var sionState = new MatchState(seed: 2001, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var sionNav = sionState.Nav;
            Assert.True(sionNav.IsWorldPassable(-564f, -596f, MobilityKind.Wheeled));
            Assert.True(sionNav.IsWorldPassable(-556f, -588f, MobilityKind.Wheeled));
            Assert.True(
                !sionNav.IsWorldPassable(-556f, -596f, MobilityKind.Wheeled) ||
                !sionNav.IsWorldPassable(-564f, -588f, MobilityKind.Wheeled),
                "Expected Sion (-564,-596) -> (-556,-588) to have a blocked orthogonal corner cell");
            Assert.False(sionNav.HasClearLineOfTravel(-564f, -596f, -556f, -588f, MobilityKind.Wheeled),
                "HasClearLineOfTravel must not cut diagonally across Sion building corner (-564,-596)->(-556,-588)");

            // Part B: General diagonal corner pinch on Desert (both cover/terrain corner and synthetic penalty corner)
            var desertState = new MatchState(seed: 101, ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: false);
            var desertNav = desertState.Nav;
            float openX = 0f, openZ = 0f;
            bool foundOpenPatch = false;
            float pinchX = 0f, pinchZ = 0f;
            bool foundDesertPinch = false;
            for (int cz = 1; cz < desertNav.GridRes - 1; cz++)
            {
                for (int cx = 1; cx < desertNav.GridRes - 1; cx++)
                {
                    int c00 = cz * desertNav.GridRes + cx;
                    int c10 = cz * desertNav.GridRes + (cx + 1);
                    int c01 = (cz + 1) * desertNav.GridRes + cx;
                    int c11 = (cz + 1) * desertNav.GridRes + (cx + 1);
                    bool p00 = desertNav.IsCellPassable(c00, MobilityKind.Wheeled);
                    bool p10 = desertNav.IsCellPassable(c10, MobilityKind.Wheeled);
                    bool p01 = desertNav.IsCellPassable(c01, MobilityKind.Wheeled);
                    bool p11 = desertNav.IsCellPassable(c11, MobilityKind.Wheeled);

                    if (!foundOpenPatch && p00 && p10 && p01 && p11)
                    {
                        desertNav.CellToWorld(c00, out openX, out openZ);
                        foundOpenPatch = true;
                    }
                    if (!foundDesertPinch && p00 && p11 && (!p10 || !p01))
                    {
                        desertNav.CellToWorld(c00, out pinchX, out pinchZ);
                        foundDesertPinch = true;
                    }
                    if (foundOpenPatch && foundDesertPinch)
                    {
                        break;
                    }
                }
                if (foundOpenPatch && foundDesertPinch)
                {
                    break;
                }
            }
            Assert.True(foundDesertPinch, "Expected a natural diagonal corner pinch on Desert");
            Assert.False(desertNav.HasClearLineOfTravel(pinchX, pinchZ, pinchX + 8f, pinchZ + 8f, MobilityKind.Wheeled),
                "HasClearLineOfTravel must reject Desert diagonal corner pinch across blocked orthogonal neighbor");

            Assert.True(foundOpenPatch);
            var scratch = new NavAStarScratch();
            Assert.True(desertNav.HasClearLineOfTravel(openX, openZ, openX + 8f, openZ + 8f, MobilityKind.Wheeled, scratch, 0));
            int pinchCornerCell = desertNav.WorldToCellIndex(openX + 8f, openZ);
            int penGen = desertNav.PreparePenaltyOverlay(scratch, new[] { (pinchCornerCell, 160f) });
            Assert.False(desertNav.HasClearLineOfTravel(openX, openZ, openX + 8f, openZ + 8f, MobilityKind.Wheeled, scratch, penGen),
                "HasClearLineOfTravel must reject synthetic diagonal pinch across penalized orthogonal corner");
        }

        [Fact]
        public void NavField_FindPath_GoalSnap_RejectsCrossWallAndRingEscape()
        {
            var state = new MatchState(seed: 2001, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var nav = state.Nav;
            var scratch = new NavAStarScratch();
            var path = new List<int>(64);

            // Part A: Disconnected isolated pocket -> distant giant-component goal must NOT snap back into the pocket
            int pocketCell = -1;
            int giantCell = -1;
            for (int c = 0; c < nav.CellCount; c++)
            {
                if (pocketCell < 0 &&
                    nav.IsCellPassable(c, MobilityKind.Wheeled) &&
                    !nav.IsInGiantComponent(c, MobilityKind.Wheeled))
                {
                    pocketCell = c;
                }
                if (giantCell < 0 &&
                    nav.IsInGiantComponent(c, MobilityKind.Wheeled))
                {
                    nav.CellToWorld(c, out float gx, out float gz);
                    if (MathF.Abs(gx) < 200f && MathF.Abs(gz) < 200f)
                    {
                        giantCell = c;
                    }
                }
                if (pocketCell >= 0 && giantCell >= 0)
                {
                    break;
                }
            }
            Assert.True(pocketCell >= 0, "Expected at least one isolated passable cell on Sion 2001");
            Assert.True(giantCell >= 0);

            nav.CellToWorld(pocketCell, out float pocketX, out float pocketZ);
            nav.CellToWorld(giantCell, out float giantX, out float giantZ);
            Assert.False(
                nav.FindPath(pocketX, pocketZ, giantX, giantZ, MobilityKind.Wheeled, scratch, path),
                $"FindPath from isolated pocket ({pocketX:F1},{pocketZ:F1}) to disconnected giant goal ({giantX:F1},{giantZ:F1}) must return false");

            // Also verify an impassable wall/building goal separated from pocketComp (>32m from all cells in pocketComp) does not snap into pocketComp
            int pocketComp = nav.GetComponentId(pocketCell, MobilityKind.Wheeled);
            Assert.True(pocketComp > 0);
            int farImpassableCell = -1;
            for (int c = 0; c < nav.CellCount; c++)
            {
                if (nav.IsCellPassable(c, MobilityKind.Wheeled))
                {
                    continue;
                }
                int cx = c % nav.GridRes;
                int cz = c / nav.GridRes;
                bool touchesPocket = false;
                for (int dz = -4; dz <= 4 && !touchesPocket; dz++)
                {
                    int nz = cz + dz;
                    if ((uint)nz >= (uint)nav.GridRes) continue;
                    for (int dx = -4; dx <= 4; dx++)
                    {
                        int nx = cx + dx;
                        if ((uint)nx >= (uint)nav.GridRes) continue;
                        if (nav.GetComponentId(nz * nav.GridRes + nx, MobilityKind.Wheeled) == pocketComp)
                        {
                            touchesPocket = true;
                            break;
                        }
                    }
                }
                if (!touchesPocket)
                {
                    nav.CellToWorld(c, out float wx, out float wz);
                    float d2 = (wx - pocketX) * (wx - pocketX) + (wz - pocketZ) * (wz - pocketZ);
                    if (d2 > 50f * 50f && d2 < 200f * 200f)
                    {
                        farImpassableCell = c;
                        break;
                    }
                }
            }
            Assert.True(farImpassableCell >= 0);
            nav.CellToWorld(farImpassableCell, out float wallGoalX, out float wallGoalZ);
            Assert.False(
                nav.FindPath(pocketX, pocketZ, wallGoalX, wallGoalZ, MobilityKind.Wheeled, scratch, path),
                "FindPath from isolated pocket to distant impassable goal must not snap >32m back into pocket");

            // Part B: Shrink safe ring to 120m final disk; ring-interior impassable goals must NEVER snap outside safe ring
            state.Spectators.UpdateSafeRadius(SpectatorRing.GraceDuration + SpectatorRing.ShrinkDuration);
            Assert.Equal(state.Spectators.EndRadius, state.Spectators.SafeRadius, precision: 3);

            int ringStartCell = -1;
            for (int c = 0; c < nav.CellCount; c++)
            {
                if (!nav.IsInGiantComponent(c, MobilityKind.Wheeled))
                {
                    continue;
                }
                nav.CellToWorld(c, out float wx, out float wz);
                if (state.Spectators.OutsideDistance(wx, wz) <= 0f)
                {
                    ringStartCell = c;
                    break;
                }
            }
            Assert.True(ringStartCell >= 0);
            nav.CellToWorld(ringStartCell, out float ringStartX, out float ringStartZ);

            float cfx = state.Spectators.SafeCenterX;
            float cfz = state.Spectators.SafeCenterZ;
            float rf = state.Spectators.SafeRadius;
            nav.WorldToCell(cfx - rf, cfz - rf, out int minGx, out int minGz);
            nav.WorldToCell(cfx + rf, cfz + rf, out int maxGx, out int maxGz);

            int ringInteriorImpassableChecked = 0;
            for (int gz = minGz; gz <= maxGz; gz++)
            {
                for (int gx = minGx; gx <= maxGx; gx++)
                {
                    int c = gz * nav.GridRes + gx;
                    if (nav.IsCellPassable(c, MobilityKind.Wheeled))
                    {
                        continue;
                    }
                    nav.CellToWorld(c, out float wx, out float wz);
                    if (state.Spectators.OutsideDistance(wx, wz) > 0f)
                    {
                        continue;
                    }
                    ringInteriorImpassableChecked++;
                    if (nav.FindPath(ringStartX, ringStartZ, wx, wz, MobilityKind.Wheeled, scratch, path))
                    {
                        Assert.NotEmpty(path);
                        nav.CellToWorld(path[^1], out float endX, out float endZ);
                        Assert.True(state.Spectators.OutsideDistance(endX, endZ) <= 0f,
                            $"Ring-interior goal ({wx:F1},{wz:F1}) snapped outside safe ring to ({endX:F1},{endZ:F1})");
                    }
                }
            }
            Assert.True(ringInteriorImpassableChecked > 0, "Expected impassable cells inside 120m safe ring on Sion 2001");
        }

        private sealed class WorldCaptureBrain : IBotBrain
        {
            public string Id => "test__world_capture";
            public IBotWorldQuery? LastWorld { get; private set; }
            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) { }
            public BotDecision Decide(in BotObservation obs)
            {
                LastWorld = obs.World;
                return new BotDecision(0f, 0f, obs.Self.Position.X, obs.Self.Position.Z, false);
            }
        }

        [Fact]
        public void ArenaSession_NegativePlanCache_RecoversImmediatelyWhenLeavingEnclosedCell()
        {
            using var session = new ArenaSession(seed: 2001, ArenaMapKind.Sion, slot0Human: false, skipInitialDrop: true, recordStepEvents: false);
            var capture = new WorldCaptureBrain();
            session.SetBotBrain(0, capture);
            session.Step();
            var world = capture.LastWorld;
            Assert.NotNull(world);

            var nav = session.State.Nav;
            var scratch = new NavAStarScratch();
            var path = new List<int>(64);

            // Find an enclosed cell where routing fails (TraceRingPath returns false) and a valid giant-component street cell
            float encX = 0f, encZ = 0f;
            bool foundEnclosed = false;
            foreach (var b in session.State.SionMap!.Buildings)
            {
                if (b.HalfX >= 28f && b.HalfZ >= 28f &&
                    !nav.IsWorldPassable(b.CenterX, b.CenterZ, MobilityKind.Wheeled) &&
                    !nav.TraceRingPath(b.CenterX, b.CenterZ, MobilityKind.Wheeled, scratch, path))
                {
                    encX = b.CenterX;
                    encZ = b.CenterZ;
                    foundEnclosed = true;
                    break;
                }
            }
            if (!foundEnclosed)
            {
                for (int c = 0; c < nav.CellCount && !foundEnclosed; c++)
                {
                    if (nav.IsCellPassable(c, MobilityKind.Wheeled)) continue;
                    nav.CellToWorld(c, out float wx, out float wz);
                    if (!nav.TraceRingPath(wx, wz, MobilityKind.Wheeled, scratch, path))
                    {
                        encX = wx;
                        encZ = wz;
                        foundEnclosed = true;
                    }
                }
            }
            Assert.True(foundEnclosed, "Expected at least one enclosed cell where TraceRingPath fails on Sion 2001");

            // Find a passable giant-component street cell outside the 120m final disk and > 48m from a far goal
            float streetX = 0f, streetZ = 0f, farGoalX = 0f, farGoalZ = 0f;
            bool foundStreet = false;
            for (int c = 0; c < nav.CellCount && !foundStreet; c++)
            {
                if (!nav.IsInGiantComponent(c, MobilityKind.Wheeled) ||
                    nav.GetRingCost(c, MobilityKind.Wheeled) < 120f)
                {
                    continue;
                }
                nav.CellToWorld(c, out float wx, out float wz);
                if (MathF.Abs(wx) < 350f && MathF.Abs(wz) < 350f)
                {
                    streetX = wx;
                    streetZ = wz;
                    foundStreet = true;
                }
            }
            Assert.True(foundStreet);

            bool foundFarGoal = false;
            for (int c = 0; c < nav.CellCount && !foundFarGoal; c++)
            {
                if (!nav.IsInGiantComponent(c, MobilityKind.Wheeled)) continue;
                nav.CellToWorld(c, out float gx, out float gz);
                float d2 = (gx - streetX) * (gx - streetX) + (gz - streetZ) * (gz - streetZ);
                if (d2 > 80f * 80f && d2 < 200f * 200f)
                {
                    farGoalX = gx;
                    farGoalZ = gz;
                    foundFarGoal = true;
                }
            }
            Assert.True(foundFarGoal);

            int navVersionBefore = nav.Version;

            // 1. Ring route failure cached at enclosed cell -> immediate recovery after moving out at dt=0.1s
            session.SetContenderPose(0, encX, encZ);
            Assert.False(world!.TryGetRingWaypoint(out _, out _));

            session.State.Time += 0.1f;
            Assert.False(world.TryGetRingWaypoint(out _, out _)); // still enclosed, stays cached false

            session.SetContenderPose(0, streetX, streetZ);
            Assert.Equal(navVersionBefore, nav.Version);
            Assert.True(world.TryGetRingWaypoint(out _, out _),
                "TryGetRingWaypoint must recover immediately (dt=0.1s) after leaving enclosed cell with unchanged Nav.Version");

            // 2. Point-goal route failure cached at enclosed cell -> immediate recovery after moving out at dt=0.1s
            session.SetContenderPose(0, encX, encZ);
            session.State.Time += 2.5f; // ensure fresh plan window
            Assert.False(world.TryGetRouteWaypoint(farGoalX, farGoalZ, out _, out _));

            session.State.Time += 0.1f;
            session.SetContenderPose(0, streetX, streetZ);
            Assert.Equal(navVersionBefore, nav.Version);
            Assert.True(world.TryGetRouteWaypoint(farGoalX, farGoalZ, out _, out _),
                "TryGetRouteWaypoint must recover immediately (dt=0.1s) after leaving enclosed cell with unchanged Nav.Version");
        }
    }
}
