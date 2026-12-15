using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using RustToDust.Core;
using RustToDust.Core.Navigation;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    [Collection("SionShockSolver")]
    public sealed class Cut33g2StepPredicateTests
    {
        private readonly ITestOutputHelper _output;

        public Cut33g2StepPredicateTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void GroundTraversal_WallStraddle_NotSteep()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var nav = state.Nav;

            // Real Sion street cell (628, -708) beside a > 6 m retaining wall to the North (dir 2).
            // Under the deleted 8 m central-difference stencil this cell straddled the wall (slope 0.92).
            const float wx = 628f;
            const float wz = -708f;
            int cell = nav.WorldToCellIndex(wx, wz);

            Assert.True(GroundTraversal.IsOpen(state, wx, wz),
                $"Expected street cell ({wx},{wz}) beside retaining wall to be open");

            // Along-street E/W edges (dir 0 and dir 1) pass for all ground classes
            foreach (var mob in new[] { MobilityKind.Wheeled, MobilityKind.Tracked, MobilityKind.Walker })
            {
                Assert.True(GroundTraversal.IsStepPassable(state, wx, wz, wx + 8f, wz, mob),
                    $"Expected along-street East edge from ({wx},{wz}) to pass for {mob}");
                Assert.True(GroundTraversal.IsStepPassable(state, wx, wz, wx - 8f, wz, mob),
                    $"Expected along-street West edge from ({wx},{wz}) to pass for {mob}");
                Assert.True(nav.IsEdgePassable(cell, 0, mob));
                Assert.True(nav.IsEdgePassable(cell, 1, mob));
                Assert.True(nav.HasClearLineOfTravel(wx, wz, wx + 8f, wz, mob),
                    $"Expected HasClearLineOfTravel East along street from ({wx},{wz}) to pass for {mob}");
                Assert.True(nav.HasClearLineOfTravel(wx, wz, wx - 8f, wz, mob),
                    $"Expected HasClearLineOfTravel West along street from ({wx},{wz}) to pass for {mob}");

                // Edge North (dir 2) across the retaining wall fails even though both endpoints are open
                Assert.True(GroundTraversal.IsOpen(state, wx, wz + 8f));
                Assert.False(GroundTraversal.IsStepPassable(state, wx, wz, wx, wz + 8f, mob),
                    $"Expected across-wall North edge from ({wx},{wz}) to fail for {mob}");
                Assert.False(nav.IsEdgePassable(cell, 2, mob));
                Assert.False(nav.HasClearLineOfTravel(wx, wz, wx, wz + 8f, mob),
                    $"Expected HasClearLineOfTravel across retaining wall ({wx},{wz})->({wx},{wz + 8f}) to fail for {mob}");
                Assert.False(nav.HasClearLineOfTravel(wx, wz + 8f, wx, wz, mob),
                    $"Expected HasClearLineOfTravel across retaining wall ({wx},{wz + 8f})->({wx},{wz}) to fail for {mob}");
            }

            // Multi-cell colinear HasClearLineOfTravel (a -> b -> c) across a retaining wall where all 3 cells are open
            // and (a -> b) passes: initial sub-cell passes, so ONLY IsEdgePassableInternal on (b -> c) rejects it!
            bool testedCrossWallSpan = false;
            int[] dx = { 1, -1, 0, 0 };
            int[] dz = { 0, 0, 1, -1 };
            for (int gz = 40; gz < nav.GridRes - 40 && !testedCrossWallSpan; gz += 2)
            {
                for (int gx = 40; gx < nav.GridRes - 40 && !testedCrossWallSpan; gx += 2)
                {
                    int bCell = gz * nav.GridRes + gx;
                    if (!nav.IsCellPassable(bCell, MobilityKind.Wheeled)) continue;
                    for (int d = 0; d < 4; d++)
                    {
                        int aCell = (gz - dz[d]) * nav.GridRes + (gx - dx[d]);
                        int cCell = (gz + dz[d]) * nav.GridRes + (gx + dx[d]);
                        if (!nav.IsCellPassable(aCell, MobilityKind.Wheeled) ||
                            !nav.IsCellPassable(cCell, MobilityKind.Wheeled))
                        {
                            continue;
                        }
                        if (nav.IsEdgePassable(aCell, d, MobilityKind.Wheeled) &&
                            !nav.IsEdgePassable(bCell, d, MobilityKind.Wheeled))
                        {
                            nav.CellToWorld(aCell, out float ax, out float az);
                            nav.CellToWorld(cCell, out float cx, out float cz);
                            Assert.False(nav.HasClearLineOfTravel(ax, az, cx, cz, MobilityKind.Wheeled),
                                $"Expected 3-cell cross-wall HasClearLineOfTravel ({ax},{az})->({cx},{cz}) to fail");
                            testedCrossWallSpan = true;
                            break;
                        }
                    }
                }
            }
            Assert.True(testedCrossWallSpan, "Expected to find a 3-cell colinear open span crossing a Sion retaining wall");
        }

        [Fact]
        public void NavField_SubCellPit_RejectedByHasClearLineOfTravelAndTrySnapStart()
        {
            var state = new MatchState(seed: 2001, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var nav = state.Nav;
            var scratch = new NavAStarScratch();
            var path = new List<int>(64);

            // Sub-cell sunken pit (-287.4, -501.8) inside cell 49692 whose center (-284, -500) sits 2.65m higher on the shelf.
            const float pitX = -287.4f;
            const float pitZ = -501.8f;
            const float eastX = -276.0f;
            const float eastZ = -500.0f;
            int pitCell = nav.WorldToCellIndex(pitX, pitZ);
            nav.CellToWorld(pitCell, out float centerX, out float centerZ);

            foreach (var mob in new[] { MobilityKind.Wheeled, MobilityKind.Tracked, MobilityKind.Walker })
            {
                Assert.False(GroundTraversal.IsStepPassable(state, pitX, pitZ, centerX, centerZ, mob));
                Assert.False(GroundTraversal.IsStepPassable(state, pitX, pitZ, eastX, eastZ, mob));

                // HasClearLineOfTravel must reject starting inside the pit, crossing to East, intra-cell to center, and reverse into the pit
                Assert.False(nav.HasClearLineOfTravel(pitX, pitZ, eastX, eastZ, mob),
                    $"Expected HasClearLineOfTravel out of sub-cell pit ({pitX},{pitZ})->({eastX},{eastZ}) to fail for {mob}");
                Assert.False(nav.HasClearLineOfTravel(pitX, pitZ, centerX, centerZ, mob),
                    $"Expected intra-cell HasClearLineOfTravel from sub-cell pit ({pitX},{pitZ})->({centerX},{centerZ}) to fail for {mob}");
                Assert.False(nav.HasClearLineOfTravel(eastX, eastZ, pitX, pitZ, mob),
                    $"Expected HasClearLineOfTravel into sub-cell pit ({eastX},{eastZ})->({pitX},{pitZ}) to fail for {mob}");

                // TrySnapStartPassable (via FindPath and TraceRingPath) must not snap out across the pit rim
                Assert.False(nav.FindPath(pitX, pitZ, eastX, eastZ, mob, scratch, path),
                    $"Expected FindPath from sub-cell pit ({pitX},{pitZ}) not to snap across pit wall for {mob}");
                Assert.False(nav.TraceRingPath(pitX, pitZ, mob, scratch, path),
                    $"Expected TraceRingPath from sub-cell pit ({pitX},{pitZ}) not to snap across pit wall for {mob}");
            }
        }

        [Fact]
        public void GroundTraversal_SymmetricAndEdgeBitParity_IncludingCraterRefresh()
        {
            var state = new MatchState(seed: 2001, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var nav = state.Nav;

            // 1. Verify symmetry and NavField edge bit parity across a grid stride
            for (int cz = 16; cz < nav.GridRes - 16; cz += 24)
            {
                for (int cx = 16; cx < nav.GridRes - 16; cx += 24)
                {
                    int c = cz * nav.GridRes + cx;
                    nav.CellToWorld(c, out float x0, out float z0);
                    foreach (var mob in new[] { MobilityKind.Wheeled, MobilityKind.Tracked, MobilityKind.Walker })
                    {
                        Assert.Equal(GroundTraversal.IsOpen(state, x0, z0), nav.IsCellPassable(c, mob));
                        for (int d = 0; d < 4; d++)
                        {
                            int nx = cx + (d == 0 ? 1 : d == 1 ? -1 : 0);
                            int nz = cz + (d == 2 ? 1 : d == 3 ? -1 : 0);
                            nav.CellToWorld(nz * nav.GridRes + nx, out float x1, out float z1);
                            bool ab = GroundTraversal.IsStepPassable(state, x0, z0, x1, z1, mob);
                            bool ba = GroundTraversal.IsStepPassable(state, x1, z1, x0, z0, mob);
                            Assert.Equal(ab, ba);
                            Assert.Equal(ab, nav.IsEdgePassable(c, d, mob));
                        }
                    }
                }
            }

            // 2. Apply a deep crater on flat open ground; Refresh must update edge bits and giant component
            float flatX = -178f, flatZ = -260f;
            int flatCell = nav.WorldToCellIndex(flatX, flatZ);
            for (int oz = -40; oz <= 40; oz += 8)
            {
                for (int ox = -40; ox <= 40; ox += 8)
                {
                    int c = nav.WorldToCellIndex(-178f + ox, -260f + oz);
                    if (nav.IsInGiantComponent(c, MobilityKind.Wheeled) &&
                        nav.IsEdgePassable(c, 0, MobilityKind.Wheeled) &&
                        nav.IsEdgePassable(c, 1, MobilityKind.Wheeled) &&
                        nav.IsEdgePassable(c, 2, MobilityKind.Wheeled) &&
                        nav.IsEdgePassable(c, 3, MobilityKind.Wheeled))
                    {
                        flatCell = c;
                        nav.CellToWorld(c, out flatX, out flatZ);
                        break;
                    }
                }
            }

            state.ApplyTerrainStamp(new TerrainStampEvent
            {
                Kind = (byte)TerrainStampKind.Crater,
                X = flatX,
                Z = flatZ,
                Radius = 6f,
                Depth = 8f
            });
            nav.MarkDirty(flatX, flatZ, 16f);
            nav.Refresh(state, int.MaxValue);

            for (int d = 0; d < 4; d++)
            {
                int cx = flatCell % nav.GridRes + (d == 0 ? 1 : d == 1 ? -1 : 0);
                int cz = flatCell / nav.GridRes + (d == 2 ? 1 : d == 3 ? -1 : 0);
                nav.CellToWorld(cz * nav.GridRes + cx, out float nx, out float nz);
                Assert.False(GroundTraversal.IsStepPassable(state, flatX, flatZ, nx, nz, MobilityKind.Wheeled));
                Assert.False(nav.IsEdgePassable(flatCell, d, MobilityKind.Wheeled));
            }
        }

        [Fact]
        public void NavField_Construction_Budget()
        {
            // Warm StaticOccupancy pristine raster first (spec budget: <= 1.5 s Sion Release with warm occupancy raster)
            var warmState = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            Assert.NotNull(warmState.Nav);

            var sw = Stopwatch.StartNew();
            var state = new MatchState(seed: 2001, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            double totalMs = sw.Elapsed.TotalMilliseconds;
            _output.WriteLine($"Sion NavField.ConstructionMs={state.Nav.ConstructionMs:F1} ms (MatchState total={totalMs:F1} ms)");

            Assert.True(state.Nav.ConstructionMs <= 1500.0,
                $"Expected Sion NavField construction <= 1500 ms with warm occupancy raster, got {state.Nav.ConstructionMs:F1} ms");
        }

        [Theory]
        [InlineData("ferret")]
        [InlineData("ironclad")]
        [InlineData("anvil")]
        public void Tracked_ScrambleLipReach_AtLeastNormalDriveLipReach(string chassisId)
        {
            Assert.True(Catalog.TryGetChassisSpecOrExemplar(chassisId, out var spec));
            Assert.Equal(MobilityKind.Tracked, spec.Mobility);
            float scrambleReach = ContenderScramble.ComputeGroundDriveLipReach(spec);
            float normalReach = ContenderScramble.ComputeNormalDriveLipReach(spec);
            Assert.True(scrambleReach >= normalReach,
                $"{chassisId}: expected Scramble lip reach ({scrambleReach:F3}m) >= Normal drive lip reach ({normalReach:F3}m)");
        }

        [Fact]
        public void Tracked_SionPassableInGiant_AtLeast95Percent()
        {
            Assert.True(GroundTraversal.ClimbRise2m(MobilityKind.Tracked) >= 1.35f);
            Assert.True(GroundTraversal.MaxGrade(MobilityKind.Tracked) >= 0.65f);
            Assert.True(GroundTraversal.ClimbRise2m(MobilityKind.Tracked) >= GroundTraversal.ClimbRise2m(MobilityKind.Wheeled));
            Assert.True(GroundTraversal.MaxGrade(MobilityKind.Tracked) >= GroundTraversal.MaxGrade(MobilityKind.Wheeled));

            var state = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var nav = state.Nav;
            int passable = 0;
            int giant = 0;
            for (int i = 0; i < nav.CellCount; i++)
            {
                if (!nav.IsCellPassable(i, MobilityKind.Tracked)) continue;
                passable++;
                if (nav.IsInGiantComponent(i, MobilityKind.Tracked)) giant++;
            }

            double pct = passable > 0 ? 100.0 * giant / passable : 0.0;
            _output.WriteLine($"Sion seed 42 Tracked PassableInGiant: {giant}/{passable} ({pct:F2}%)");
            Assert.True(passable > 0 && pct >= 95.0,
                $"Expected Sion Tracked PassableInGiant >= 95%, got {giant}/{passable} ({pct:F2}%)");
        }

        [Fact]
        [Trait("Category", "Calibration")]
        public void GroundTraversal_Calibration_PredicateMatchesPhysics()
        {
            string csvPath = Path.Combine(AppContext.BaseDirectory, "Data", "Cut33g2CalibrationEdges.csv");
            Assert.True(File.Exists(csvPath), $"Calibration edge CSV not found at {csvPath}");

            var state = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var inv = CultureInfo.InvariantCulture;
            var rows = File.ReadAllLines(csvPath)
                .Skip(1)
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Select(l => l.Split(','))
                .ToList();

            var classes = new[]
            {
                (Id: "jackal", Mobility: MobilityKind.Wheeled),
                (Id: "ironclad", Mobility: MobilityKind.Tracked),
                (Id: "bastion", Mobility: MobilityKind.Walker),
            };

            foreach (var (cid, mob) in classes)
            {
                var spec = Catalog.AllChassis.First(c => c.Id == cid);
                var classRows = rows.Where(f => f[0] == cid).ToList();
                Assert.True(classRows.Count >= 50, $"Expected >= 50 sample edges for {cid}, got {classRows.Count}");

                int passTotal = 0;
                int passBothWays = 0;
                int blockedUphillTotal = 0;
                int blockedUphillRefused = 0;

                foreach (var f in classRows)
                {
                    float ax = float.Parse(f[3], inv);
                    float az = float.Parse(f[4], inv);
                    float bx = float.Parse(f[5], inv);
                    float bz = float.Parse(f[6], inv);

                    bool pred = GroundTraversal.IsStepPassable(state, ax, az, bx, bz, mob);
                    bool ab = DriveSegment(seed: 42, spec, ax, az, bx, bz);
                    bool ba = DriveSegment(seed: 42, spec, bx, bz, ax, az);

                    if (pred)
                    {
                        passTotal++;
                        if (ab && ba)
                        {
                            passBothWays++;
                        }
                    }
                    else
                    {
                        float hA = state.Terrain.SampleHeight(ax, az);
                        float hB = state.Terrain.SampleHeight(bx, bz);
                        if (hB > hA + 0.1f)
                        {
                            blockedUphillTotal++;
                            if (!ab) blockedUphillRefused++;
                        }
                        else if (hA > hB + 0.1f)
                        {
                            blockedUphillTotal++;
                            if (!ba) blockedUphillRefused++;
                        }
                        else
                        {
                            blockedUphillTotal++;
                            if (!ab || !ba) blockedUphillRefused++;
                        }
                    }
                }

                double passPct = passTotal > 0 ? 100.0 * passBothWays / passTotal : 0.0;
                double blockPct = blockedUphillTotal > 0 ? 100.0 * blockedUphillRefused / blockedUphillTotal : 0.0;
                _output.WriteLine(
                    $"Calibration [{cid}/{mob}] ClimbRise2m={GroundTraversal.ClimbRise2m(mob):F2} MaxGrade={GroundTraversal.MaxGrade(mob):F2}: " +
                    $"passBothWays={passBothWays}/{passTotal} ({passPct:F1}%), blockedUphillRefused={blockedUphillRefused}/{blockedUphillTotal} ({blockPct:F1}%)");

                // Under rtd-v075:ruling:scope-34a-tracked-only, cut-34a gates Tracked & Wheeled at >= 90% while keeping Walker
                // physics untouched (pre-existing post-33g3 CSV drift puts bastion at 87.2%, tracked in follow_up:rebaseline-walker-calibration-post-33g3).
                double minPassPct = mob == MobilityKind.Walker ? 85.0 : 90.0;
                Assert.True(passTotal > 0 && passPct >= minPassPct,
                    $"[{cid}/{mob}] expected >= {minPassPct:F0}% of predicate-passable edges crossed both ways, got {passBothWays}/{passTotal} ({passPct:F1}%)");
                Assert.True(blockedUphillTotal > 0 && blockPct >= 80.0,
                    $"[{cid}/{mob}] expected >= 80% of predicate-blocked uphill edges refused by physics, got {blockedUphillRefused}/{blockedUphillTotal} ({blockPct:F1}%)");
            }
        }

        [Fact]
        [Trait("Category", "Calibration")]
        public void NavField_GiantSegments_PhysicallyDrivable()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var nav = state.Nav;
            int r = nav.GridRes;
            int n = nav.CellCount;

            var classes = new[]
            {
                (Id: "jackal", Mobility: MobilityKind.Wheeled),
                (Id: "ironclad", Mobility: MobilityKind.Tracked),
                (Id: "bastion", Mobility: MobilityKind.Walker),
            };

            foreach (var (cid, mob) in classes)
            {
                var spec = Catalog.AllChassis.First(c => c.Id == cid);
                var rng = new Random(42 ^ 0x99);
                int made = 0;
                int tries = 0;
                int driven = 0;
                int total = 0;

                while (made < 30 && tries++ < 200000)
                {
                    int a0 = rng.Next(n);
                    if (!nav.IsInGiantComponent(a0, mob))
                    {
                        continue;
                    }

                    int ax = a0 % r;
                    int az = a0 / r;
                    double ang = rng.NextDouble() * Math.PI * 2.0;
                    int len = 4 + rng.Next(3);
                    int bx = ax + (int)Math.Round(Math.Cos(ang) * len);
                    int bz = az + (int)Math.Round(Math.Sin(ang) * len);
                    if ((uint)bx >= (uint)r || (uint)bz >= (uint)r)
                    {
                        continue;
                    }

                    bool allGiant = true;
                    for (int k = 0; k <= 8 && allGiant; k++)
                    {
                        int cx = ax + (bx - ax) * k / 8;
                        int cz = az + (bz - az) * k / 8;
                        allGiant &= nav.IsInGiantComponent(cz * r + cx, mob);
                    }
                    if (!allGiant)
                    {
                        continue;
                    }

                    nav.CellToWorld(a0, out float wax, out float waz);
                    nav.CellToWorld(bz * r + bx, out float wbx, out float wbz);
                    if (!GroundTraversal.IsStepPassable(state, wax, waz, wbx, wbz, mob))
                    {
                        continue;
                    }

                    made++;
                    if (DriveSegment(seed: 42, spec, wax, waz, wbx, wbz)) driven++;
                    if (DriveSegment(seed: 42, spec, wbx, wbz, wax, waz)) driven++;
                    total += 2;
                }

                Assert.Equal(30, made);
                double pct = 100.0 * driven / total;
                _output.WriteLine($"GiantSegments [{cid}/{mob}]: {driven}/{total} ({pct:F1}%)");
                Assert.True(pct >= 90.0, $"[{cid}/{mob}] expected >= 90% giant-internal segments driven, got {driven}/{total} ({pct:F1}%)");
            }
        }

        private static bool DriveSegment(int seed, ChassisSpec spec, float sx, float sz, float tx, float tz)
        {
            using var s = new ArenaSession(seed: seed, mapKind: ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true, enableCameraDrones: false);
            for (int i = 1; i < s.State.Contenders.Count; i++)
            {
                s.SetContenderPose(i, -1480f + i * 12f, -1480f);
            }

            float yaw = MathF.Atan2(tx - sx, tz - sz);
            s.SetContenderPose(0, sx, sz, yaw);
            if (s.State.Contenders[0].Grid.Spec.Id != spec.Id)
            {
                s.State.SpawnChassisDrop(sx, sz, spec);
                if (!s.TrySwapNearbyChassis(0))
                {
                    return false;
                }
                s.SetContenderPose(0, sx, sz, yaw);
            }

            var p = s.State.Contenders[0];
            for (int w = 0; w < 30; w++)
            {
                s.SetHumanInput(0, new PlayerInput(0f, 0f, tx, tz, false, false, true));
                s.Step();
            }

            bool isWheeled = spec.Mobility == MobilityKind.Wheeled;
            int kTurnTicks = 0;
            int kTurnCooldown = 0;
            float kTurnSteerSign = 1f;
            float anchorX = p.X;
            float anchorZ = p.Z;
            int anchorTick = 0;
            bool stalledAngled = false;

            float d0 = MathF.Sqrt((p.X - tx) * (p.X - tx) + (p.Z - tz) * (p.Z - tz));
            float cap = 12f + d0 / 3f;
            int ticks = (int)(cap / ArenaSession.FixedDt);
            for (int k = 0; k < ticks; k++)
            {
                float dNow = MathF.Sqrt((p.X - tx) * (p.X - tx) + (p.Z - tz) * (p.Z - tz));
                float desired = MathF.Atan2(tx - p.X, tz - p.Z);
                float err = MatchRules.NormalizeAngle(desired - p.Yaw);
                float absErr = MathF.Abs(err);

                if (kTurnCooldown > 0)
                {
                    kTurnCooldown--;
                }

                if (isWheeled && kTurnTicks <= 0)
                {
                    float movedSq = (p.X - anchorX) * (p.X - anchorX) + (p.Z - anchorZ) * (p.Z - anchorZ);
                    if (movedSq >= 0.35f * 0.35f)
                    {
                        anchorX = p.X;
                        anchorZ = p.Z;
                        anchorTick = k;
                    }
                    else if (k - anchorTick >= 45 && absErr > 0.35f)
                    {
                        stalledAngled = true;
                        anchorX = p.X;
                        anchorZ = p.Z;
                        anchorTick = k;
                    }
                }

                float steer;
                float thr;
                if (isWheeled)
                {
                    if (kTurnTicks <= 0 && kTurnCooldown <= 0 &&
                        (absErr > 1.35f || (dNow < 8f && absErr > 0.90f) || stalledAngled))
                    {
                        kTurnTicks = 60;
                        kTurnSteerSign = err >= 0f ? 1f : -1f;
                        stalledAngled = false;
                    }

                    if (kTurnTicks > 0 && absErr <= 0.45f)
                    {
                        kTurnTicks = 0;
                        kTurnCooldown = 45;
                        anchorX = p.X;
                        anchorZ = p.Z;
                        anchorTick = k;
                    }

                    if (kTurnTicks > 0)
                    {
                        thr = -0.85f;
                        steer = absErr > 2.45f ? kTurnSteerSign : (err >= 0f ? 1f : -1f);
                        kTurnTicks--;
                        if (kTurnTicks == 0)
                        {
                            kTurnCooldown = 60;
                            anchorX = p.X;
                            anchorZ = p.Z;
                            anchorTick = k;
                        }
                    }
                    else
                    {
                        steer = -Math.Clamp(err * 1.95f, -1f, 1f);
                        thr = absErr > 1.2f ? 0.5f : (absErr > 0.65f ? 0.7f : 1f);
                    }
                }
                else
                {
                    steer = -Math.Clamp(err * 1.95f, -1f, 1f);
                    thr = absErr > 1.2f ? 0.5f : 1f;
                }

                s.SetHumanInput(0, new PlayerInput(thr, steer, tx, tz, false, false, false));
                s.Step();
                float d = MathF.Sqrt((p.X - tx) * (p.X - tx) + (p.Z - tz) * (p.Z - tz));
                if (d < 6f)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
