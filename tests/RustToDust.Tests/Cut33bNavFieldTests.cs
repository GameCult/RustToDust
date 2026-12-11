using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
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

            // 2. GradedTrack cutting wall cell (steep slope > 0.75, not inside building) is impassable for Wheeled
            bool foundSteepCutting = false;
            float cuttingX = 0f, cuttingZ = 0f;
            float wheeledMaxSlope = GroundTraversal.MaxSlopeFor(MobilityKind.Wheeled);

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
                        if (MathF.Abs(cx) >= state.Terrain.MapHalfExtent - 8f ||
                            MathF.Abs(cz) >= state.Terrain.MapHalfExtent - 8f)
                        {
                            continue;
                        }
                        if (state.IsSolidBuildingAtXz(cx, cz, GroundTraversal.ObstaclePadMeters))
                        {
                            continue;
                        }

                        float hL = state.Terrain.SampleHeight(cx - 4f, cz);
                        float hR = state.Terrain.SampleHeight(cx + 4f, cz);
                        float hD = state.Terrain.SampleHeight(cx, cz - 4f);
                        float hU = state.Terrain.SampleHeight(cx, cz + 4f);
                        float rx = (hR - hL) / 8f;
                        float rz = (hU - hD) / 8f;
                        if (rx * rx + rz * rz > wheeledMaxSlope * wheeledMaxSlope + 0.04f)
                        {
                            foundSteepCutting = true;
                            cuttingX = cx;
                            cuttingZ = cz;
                        }
                    }
                }
                if (foundSteepCutting)
                {
                    break;
                }
            }

            Assert.True(foundSteepCutting, "Expected to find at least one steep GradedTrack cutting cell on Sion");
            Assert.False(nav.IsWorldPassable(cuttingX, cuttingZ, MobilityKind.Wheeled),
                $"Expected steep GradedTrack cutting wall at ({cuttingX:F1}, {cuttingZ:F1}) to be impassable for Wheeled");

            // 3. Known street cell (Contender/Sion street near origin/Grand-Pont) is passable for Wheeled
            float streetX = float.NaN, streetZ = float.NaN;
            for (int oz = -40; oz <= 40 && float.IsNaN(streetX); oz += 8)
            {
                for (int ox = -40; ox <= 40 && float.IsNaN(streetX); ox += 8)
                {
                    float cx = -178f + ox;
                    float cz = -260f + oz;
                    if (GroundTraversal.IsPassable(state, cx, cz, MobilityKind.Wheeled))
                    {
                        streetX = cx;
                        streetZ = cz;
                    }
                }
            }
            Assert.False(float.IsNaN(streetX), "Expected a passable street cell near Rue du Grand-Pont");
            Assert.True(GroundTraversal.IsPassable(state, streetX, streetZ, MobilityKind.Wheeled));
            Assert.True(nav.IsWorldPassable(streetX, streetZ, MobilityKind.Wheeled),
                $"Expected street cell at ({streetX:F1}, {streetZ:F1}) to be passable for Wheeled");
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

            // 2. Building collapse bumps SionCity.TileColVersions and Refresh resamples only that tile's cells
            var bldg = state.SionCity!.Catalog.Buildings.First(b =>
                (b.BoundsMax.X - b.BoundsMin.X) >= 12f && (b.BoundsMax.Z - b.BoundsMin.Z) >= 12f);
            bool fractured = state.ApplyBuildingFracture(bldg.BuildingId, collapsedMask: 1UL, damagedMask: 1UL);
            Assert.True(fractured);
            nav.Refresh(state);
            Assert.True(nav.Version > v1, "Expected Refresh after building fracture to bump NavField.Version");
            Assert.InRange(nav.LastRefreshResampledCells, 1, 1200);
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
            public int PenaltyCount { get; private set; }
            public int LastPenalizedCell { get; private set; } = -1;

            public PenaltyRoutingWorldQuery(NavField nav)
            {
                _nav = nav;
            }

            public float MaxSensorRangeMeters => 450f;
            public float SampleTerrainHeight(float x, float z) => 0f;
            public (float Nx, float Ny, float Nz) SampleTerrainNormal(float x, float z) => (0f, 1f, 0f);
            public bool HasLineOfSight(float ax, float ay, float az, float bx, float by, float bz) => true;
            public bool RaycastStatic(Vector3 origin, Vector3 direction, float maxDistance, out float hitDistance)
            {
                hitDistance = 0f;
                return false;
            }
            public bool IsPointBlocked(float x, float z, float padding = 0f) => false;

            public bool TryGetRouteWaypoint(float goalX, float goalZ, out float wpX, out float wpZ)
            {
                EnsurePlanned(goalX, goalZ);
                wpX = _lastWpX;
                wpZ = _lastWpZ;
                return _path.Count > 0;
            }

            public bool TryGetRingWaypoint(out float wpX, out float wpZ)
            {
                wpX = 0f;
                wpZ = 0f;
                return false;
            }

            public bool TryGetRouteCostToGo(float goalX, float goalZ, bool ringGoal, out float costToGo)
            {
                if (_forceReplan || _path.Count == 0)
                {
                    EnsurePlanned(goalX, goalZ);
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

            private void EnsurePlanned(float goalX, float goalZ)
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
                    _nav.FindPath(SelfX, SelfZ, goalX, goalZ, MobilityKind.Wheeled, _scratch, _path, _remCosts, penSpan[..n]);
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

                if (chosen == _path.Count - 1 && _path[chosen] == _nav.WorldToCellIndex(goalX, goalZ) &&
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
    }
}
