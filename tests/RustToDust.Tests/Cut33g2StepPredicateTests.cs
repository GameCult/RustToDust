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

                // Edge North (dir 2) across the retaining wall fails
                Assert.False(GroundTraversal.IsStepPassable(state, wx, wz, wx, wz + 8f, mob),
                    $"Expected across-wall North edge from ({wx},{wz}) to fail for {mob}");
                Assert.False(nav.IsEdgePassable(cell, 2, mob));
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

                Assert.True(passTotal > 0 && passPct >= 90.0,
                    $"[{cid}/{mob}] expected >= 90% of predicate-passable edges crossed both ways, got {passBothWays}/{passTotal} ({passPct:F1}%)");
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

            float d0 = MathF.Sqrt((p.X - tx) * (p.X - tx) + (p.Z - tz) * (p.Z - tz));
            float cap = 12f + d0 / 3f;
            int ticks = (int)(cap / ArenaSession.FixedDt);
            for (int k = 0; k < ticks; k++)
            {
                float desired = MathF.Atan2(tx - p.X, tz - p.Z);
                float err = MatchRules.NormalizeAngle(desired - p.Yaw);
                float steer = -Math.Clamp(err * 1.95f, -1f, 1f);
                float thr = MathF.Abs(err) > 1.2f ? 0.5f : 1f;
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
