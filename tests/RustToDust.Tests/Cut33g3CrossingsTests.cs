using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using RustToDust.ArenaBench;
using RustToDust.Core;
using RustToDust.Core.Navigation;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    [Collection("SionShockSolver")]
    public sealed class Cut33g3CrossingsTests
    {
        private readonly ITestOutputHelper _output;

        public Cut33g3CrossingsTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void Ramp_AxisHeightIsLinearBetweenEnds()
        {
            const float sizeM = 1536f;
            const int res = 385; // 4m grid
            var heights = new float[res * res];
            float step = sizeM / (res - 1);

            for (int iz = 0; iz < res; iz++)
            {
                for (int ix = 0; ix < res; ix++)
                {
                    float wx = -sizeM * 0.5f + ix * step;
                    float h = wx < -8f ? 0f : (wx > 8f ? 8f : (wx < 0f ? 0f : 8f));
                    if (wx >= -4f && wx <= 4f)
                    {
                        h = -4f;
                    }
                    heights[iz * res + ix] = h;
                }
            }

            var terrain = TerrainField.LoadHeightmap(sizeM, res, heights, minY: -50f, maxY: 50f);
            terrain.InitializeStaticBrushes(new[]
            {
                new TerrainBrush(
                    Id: 0,
                    Kind: TerrainBrushKind.Ramp,
                    X: 0f,
                    Z: 0f,
                    RotationRad: 0f,
                    RadiusX: 16f,
                    RadiusZ: 4f,
                    HeightDelta: 0f,
                    Roughness: 0.90f,
                    Metallic: 1.0f,
                    AlbedoR: 0.5f,
                    AlbedoG: 0.47f,
                    AlbedoB: 0.42f,
                    Dynamic: false)
            });

            float hA = terrain.SampleBaseHeight(-16f, 0f);
            float hB = terrain.SampleBaseHeight(+16f, 0f);
            float expectedGrade = (hB - hA) / 32f;

            for (int i = 0; i <= 16; i++)
            {
                float t = i / 16f;
                float px = -16f + t * 32f;
                float expectedY = hA + (hB - hA) * t;
                float actualY = terrain.SampleHeight(px, 0f);
                Assert.True(MathF.Abs(actualY - expectedY) <= 0.05f,
                    $"Ramp axis height at x={px:F1} diverged from linear: expected={expectedY:F3}, actual={actualY:F3}");
            }

            float measuredGrade = (terrain.SampleHeight(+16f, 0f) - terrain.SampleHeight(-16f, 0f)) / 32f;
            Assert.InRange(measuredGrade, expectedGrade * 0.98f, expectedGrade * 1.02f);

            terrain.MapWorldToTile(0f, 0f, out int tx, out int tz);
            int side = terrain.PhysicsTileResolution;
            var tileH = new float[side * side];
            terrain.ExtractTilePhysicsHeights(tx, tz, tileH, out _, out _);
            float cell = terrain.HeightmapCellSize;
            float gx = (0f + terrain.MapHalfExtent) / cell - tx * (side - 1);
            float gz = (0f + terrain.MapHalfExtent) / cell - tz * (side - 1);
            int idx = (int)MathF.Round(gz) * side + (int)MathF.Round(gx);
            Assert.True(MathF.Abs(tileH[idx] - terrain.SampleHeight(0f, 0f)) <= 0.05f,
                $"Ramp physics tile height {tileH[idx]:F3} diverged from SampleHeight {terrain.SampleHeight(0f, 0f):F3}");
        }

        [Fact]
        public void SionMapLoader_AbsentCrossings_DefaultsEmpty_AndFromDocumentIncludesFingerprint()
        {
            var sionBase = SionMapLoader.Load().WithCrossings(SionCrossingCatalog.Empty);
            Assert.Empty(sionBase.Crossings.Ramps);
            Assert.Equal(string.Empty, sionBase.Crossings.AssetHash);

            var doc = new SionCrossingDocument(
                Version: 1,
                GeneratorHash: "test",
                Ramps: new[] { new SionCrossingRamp(0f, 0f, 0f, 8f, 4f, "b", "test") },
                RoadBuildingOverlaps: Array.Empty<SionRoadBuildingOverlapRecord>(),
                Rejected: Array.Empty<SionRejectedCrossing>());
            var cat = SionCrossingCatalog.FromDocument(doc);
            var sionWith = sionBase.WithCrossings(cat);

            Assert.Single(sionWith.Crossings.Brushes);
            Assert.Equal(TerrainBrushKind.Ramp, sionWith.Crossings.Brushes[0].Kind);
            Assert.NotEqual(sionBase.AssetFingerprint, sionWith.AssetFingerprint);
            Assert.Contains($":crossings:{cat.AssetHash}", sionWith.AssetFingerprint, StringComparison.Ordinal);
        }

        [Fact]
        public void Crossings_NeverEnterBuildingInteriors()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var crossings = state.SionMap!.Crossings;
            Assert.NotEmpty(crossings.Ramps);

            var occ = state.Occupancy;
            var city = state.SionCity!;
            var violations = new List<string>();

            foreach (var r in crossings.Ramps)
            {
                if (!NavCrossingsCommand.IsRampClearOfBuildingsAndOccupancy(state, r.X, r.Z, r.YawRad, r.HalfLen, r.HalfWidth))
                {
                    violations.Add($"{r.Kind} ({r.X:F1},{r.Z:F1}) halfLen={r.HalfLen:F1} halfWidth={r.HalfWidth:F1} [{r.Reason}]");
                }

                // Belt-and-suspenders check at endpoints with 2m pad and along centerline
                float cosR = MathF.Cos(r.YawRad);
                float sinR = MathF.Sin(r.YawRad);
                foreach (float sx in new[] { -r.HalfLen, 0f, r.HalfLen })
                {
                    float px = r.X + sx * cosR;
                    float pz = r.Z + sx * sinR;
                    if (occ.IsBuildingInterior(px, pz) || occ.IsBlocked(px, pz, 2f) || city.IsSolidBuildingAtXz(px, pz, 2f))
                    {
                        violations.Add($"Endpoint/mid ({px:F1},{pz:F1}) of {r.Kind} ({r.X:F1},{r.Z:F1}) touches occupancy/building");
                    }
                }
            }

            Assert.True(violations.Count == 0,
                $"Found {violations.Count} ramps touching StaticOccupancy or IsSolidBuildingAtXz:\n" + string.Join("\n", violations.Take(10)));
            _output.WriteLine($"Verified {crossings.Ramps.Count} catalog ramps clear of StaticOccupancy & IsSolidBuildingAtXz.");
        }

        [Fact]
        public void Crossings_GradesSteepOldTownRoadDrops()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var crossings = state.SionMap!.Crossings;

            // Verify central Sion overlaps (#1853, #1232, #251) are recorded in roadBuildingOverlaps
            foreach (int bid in new[] { 1853, 1232, 251 })
            {
                Assert.Contains(crossings.RoadBuildingOverlaps, o => o.BuildingId == bid && o.AreaSqM >= 8);
            }

            // Verify road-grade ramps exist near (-66.0,-305.9) and (-72.3,-329.8) and are bidirectional passable & drivable by jackal
            var jackal = Catalog.AllChassis.First(c => c.Id == "jackal");
            foreach (var (sx, sz, label) in new[]
            {
                (-66.0f, -305.9f, "oldtown-66-306"),
                (-72.3f, -329.8f, "oldtown-72-330")
            })
            {
                var ramp = crossings.Ramps.FirstOrDefault(r =>
                    r.Kind == "road-grade" &&
                    MathF.Sqrt((r.X - sx) * (r.X - sx) + (r.Z - sz) * (r.Z - sz)) <= r.HalfLen + r.HalfWidth + 4f);
                Assert.NotNull(ramp);

                float cosR = MathF.Cos(ramp!.YawRad);
                float sinR = MathF.Sin(ramp.YawRad);
                float ax = ramp.X - ramp.HalfLen * cosR;
                float az = ramp.Z - ramp.HalfLen * sinR;
                float bx = ramp.X + ramp.HalfLen * cosR;
                float bz = ramp.Z + ramp.HalfLen * sinR;

                Assert.True(GroundTraversal.IsStepPassable(state, ax, az, bx, bz, MobilityKind.Wheeled),
                    $"{label}: expected A->B IsStepPassable across ramp ({ax:F1},{az:F1})->({bx:F1},{bz:F1})");
                Assert.True(GroundTraversal.IsStepPassable(state, bx, bz, ax, az, MobilityKind.Wheeled),
                    $"{label}: expected B->A IsStepPassable across ramp ({bx:F1},{bz:F1})->({ax:F1},{az:F1})");

                bool ab = DriveRampSegment(42, jackal, ax, az, bx, bz, out _);
                bool ba = DriveRampSegment(42, jackal, bx, bz, ax, az, out _);
                _output.WriteLine($"{label}: ramp=({ramp.X:F1},{ramp.Z:F1}) halfLen={ramp.HalfLen:F1} halfWidth={ramp.HalfWidth:F1}, jackal AB={ab} BA={ba}");
                Assert.True(ab && ba, $"{label}: jackal failed to drive both ways across road-grade ramp (AB={ab}, BA={ba})");
            }
        }

        [Fact]
        public void NavField_Sion_WithCrossings_OpenGroundInGiant()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var nav = state.Nav;
            var crossings = state.SionMap!.Crossings;

            int passable = 0;
            int giant = 0;
            var nonGiantPockets = new Dictionary<int, List<int>>();
            for (int i = 0; i < nav.CellCount; i++)
            {
                if (!nav.IsCellPassable(i, MobilityKind.Wheeled)) continue;
                passable++;
                if (nav.IsInGiantComponent(i, MobilityKind.Wheeled))
                {
                    giant++;
                }
                else
                {
                    int cid = nav.GetComponentId(i, MobilityKind.Wheeled);
                    if (cid > 0)
                    {
                        if (!nonGiantPockets.TryGetValue(cid, out var list))
                        {
                            list = new List<int>(8);
                            nonGiantPockets[cid] = list;
                        }
                        list.Add(i);
                    }
                }
            }

            double pct = 100.0 * giant / passable;
            _output.WriteLine($"Sion with crossings Wheeled passableInGiant = {giant}/{passable} ({pct:F2}%), >=12 pockets = {nonGiantPockets.Values.Count(l => l.Count >= 12)}, rejected = {crossings.Rejected.Count}");
            Assert.True(pct >= 95.0, $"Expected Wheeled open ground in giant component >= 95%, got {pct:F2}%");

            // Every remaining non-giant open component >= 12 cells must be listed in rejected
            var unlisted = new List<string>();
            foreach (var (cid, cells) in nonGiantPockets.Where(kv => kv.Value.Count >= 12))
            {
                bool inRejected = crossings.Rejected.Any(rej =>
                    cells.Any(c =>
                    {
                        nav.CellToWorld(c, out float wx, out float wz);
                        float dx = rej.X - wx;
                        float dz = rej.Z - wz;
                        return dx * dx + dz * dz <= 20f * 20f;
                    }));
                if (!inRejected)
                {
                    nav.CellToWorld(cells[0], out float wx, out float wz);
                    unlisted.Add($"comp={cid} cells={cells.Count} near ({wx:F1},{wz:F1})");
                }
            }

            Assert.True(unlisted.Count == 0,
                $"Found {unlisted.Count} non-giant >=12-cell Wheeled pockets not in rejected:\n" + string.Join("\n", unlisted));

            // Landmark castle hills (kind 'c') get >= 2 ramps
            Assert.True(crossings.Ramps.Count(r => r.Kind == "c") >= 4,
                $"Expected >= 4 castle-hill ('c') ramps across Valere & Tourbillon");
        }

        [Fact]
        [Trait("Category", "Calibration")]
        public void Crossings_PlayerDrivable()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var ramps = state.SionMap!.Crossings.Ramps;
            Assert.True(ramps.Count >= 20, $"Expected >= 20 catalog ramps, got {ramps.Count}");

            // Deterministic stratified sample of 20 ramps covering road-grade, road-bypass, b, and c
            var sample = new List<SionCrossingRamp>(20);
            foreach (string kind in new[] { "road-grade", "road-bypass", "c", "b" })
            {
                var matching = ramps.Where(r => r.Kind == kind).ToList();
                int take = kind == "road-bypass" ? Math.Min(2, matching.Count) : (kind == "c" ? Math.Min(4, matching.Count) : 5);
                if (matching.Count > 0)
                {
                    int step = Math.Max(1, matching.Count / take);
                    for (int i = 0; i < matching.Count && sample.Count < 20 && i < take * step; i += step)
                    {
                        sample.Add(matching[i]);
                    }
                }
            }
            for (int i = 0; i < ramps.Count && sample.Count < 20; i += Math.Max(1, ramps.Count / 20))
            {
                if (!sample.Contains(ramps[i])) sample.Add(ramps[i]);
            }
            Assert.Equal(20, sample.Count);

            var classes = new[]
            {
                (Id: "jackal", Mobility: MobilityKind.Wheeled),
                (Id: "ironclad", Mobility: MobilityKind.Tracked),
                (Id: "bastion", Mobility: MobilityKind.Walker),
            };

            var failures = new List<string>();
            foreach (var (cid, mob) in classes)
            {
                var spec = Catalog.AllChassis.First(c => c.Id == cid);
                using var session = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true, enableCameraDrones: false);
                for (int i = 1; i < session.State.Contenders.Count; i++)
                {
                    session.SetContenderPose(i, -1480f + i * 12f, -1480f);
                }
                if (session.State.Contenders[0].Grid.Spec.Id != spec.Id)
                {
                    session.SetContenderPose(0, -1460f, -1460f, 0f);
                    session.State.SpawnChassisDrop(-1460f, -1460f, spec);
                    Assert.True(session.TrySwapNearbyChassis(0), $"Failed to swap into {cid}");
                }

                int passed = 0;
                int eligible = 0;

                foreach (var r in sample)
                {
                    float cosR = MathF.Cos(r.YawRad);
                    float sinR = MathF.Sin(r.YawRad);
                    float ax = r.X - r.HalfLen * cosR;
                    float az = r.Z - r.HalfLen * sinR;
                    float bx = r.X + r.HalfLen * cosR;
                    float bz = r.Z + r.HalfLen * sinR;

                    if (!GroundTraversal.IsStepPassable(state, ax, az, bx, bz, mob))
                    {
                        continue;
                    }
                    eligible++;
                    bool ab = DriveRampSegmentOnSession(session, ax, az, bx, bz, out string abInfo);
                    bool ba = DriveRampSegmentOnSession(session, bx, bz, ax, az, out string baInfo);
                    if (ab && ba) passed++;
                    else
                    {
                        int nearProps = state.SionMap.Props.Props.Count(pr => MathF.Abs(pr.X - r.X) <= r.HalfLen + 4f && MathF.Abs(pr.Z - r.Z) <= r.HalfLen + 4f);
                        int nearTrees = state.SionMap.Trees.Trees.Count(tr => MathF.Abs(tr.X - r.X) <= r.HalfLen + 4f && MathF.Abs(tr.Z - r.Z) <= r.HalfLen + 4f);
                        _output.WriteLine($"  FAIL [{cid}] {r.Kind} ({r.X:F1},{r.Z:F1}) halfLen={r.HalfLen:F1} halfWidth={r.HalfWidth:F1} hA={state.Terrain.SampleHeight(ax,az):F2} hB={state.Terrain.SampleHeight(bx,bz):F2} props={nearProps} trees={nearTrees} AB={ab}({abInfo}) BA={ba}({baInfo}) [{r.Reason}]");
                    }
                }

                double pct = eligible > 0 ? 100.0 * passed / eligible : 0.0;
                _output.WriteLine($"Crossings_PlayerDrivable [{cid}/{mob}]: {passed}/{eligible} ({pct:F1}%) drove both up & down");
                if (eligible < 10 || pct < 90.0)
                {
                    failures.Add($"[{cid}/{mob}] {passed}/{eligible} ({pct:F1}%)");
                }
            }
            Assert.True(failures.Count == 0, "Failed classes: " + string.Join(", ", failures));
        }

        [Fact]
        public void Crossings_GeneratorDeterministic()
        {
            string sionDir = SionMapLoader.LocateSionDirectory();
            string committedPath = Path.Combine(sionDir, "crossings_sion.json");
            Assert.True(File.Exists(committedPath), $"Committed crossings catalog missing at {committedPath}");

            var doc1 = NavCrossingsCommand.GenerateSionCrossings(out _);
            var doc2 = NavCrossingsCommand.GenerateSionCrossings(out _);
            string json1 = JsonSerializer.Serialize(doc1, SionCrossingCatalog.JsonOptions).Replace("\r\n", "\n") + "\n";
            string json2 = JsonSerializer.Serialize(doc2, SionCrossingCatalog.JsonOptions).Replace("\r\n", "\n") + "\n";
            string committed = File.ReadAllText(committedPath, Encoding.UTF8).Replace("\r\n", "\n");

            Assert.Equal(json1, json2);
            Assert.Equal(committed, json1);
        }

        private static bool DriveRampSegmentOnSession(ArenaSession s, float sx, float sz, float tx, float tz, out string info)
        {
            float yaw = MathF.Atan2(tx - sx, tz - sz);
            s.SetContenderPose(0, sx, sz, yaw);
            var p = s.State.Contenders[0];
            for (int w = 0; w < 24; w++)
            {
                s.SetHumanInput(0, new PlayerInput(0f, 0f, tx, tz, false, false, true));
                s.Step();
            }

            float d0 = MathF.Sqrt((p.X - tx) * (p.X - tx) + (p.Z - tz) * (p.Z - tz));
            float cap = 12f + d0 / 3f;
            int ticks = (int)(cap / ArenaSession.FixedDt);
            float checkX = p.X, checkZ = p.Z;
            int stallTicks = 0;
            for (int k = 0; k < ticks; k++)
            {
                float desired = MathF.Atan2(tx - p.X, tz - p.Z);
                float err = MatchRules.NormalizeAngle(desired - p.Yaw);
                float steer = -Math.Clamp(err * 1.95f, -1f, 1f);
                float thr = MathF.Abs(err) > 1.2f ? 0.5f : 1f;
                s.SetHumanInput(0, new PlayerInput(thr, steer, tx, tz, false, false, false));
                s.Step();
                float d = MathF.Sqrt((p.X - tx) * (p.X - tx) + (p.Z - tz) * (p.Z - tz));
                if (d < 5f)
                {
                    info = $"ok@{k * ArenaSession.FixedDt:F1}s";
                    return true;
                }
                if ((k & 63) == 63)
                {
                    float moved = MathF.Sqrt((p.X - checkX) * (p.X - checkX) + (p.Z - checkZ) * (p.Z - checkZ));
                    if (moved < 0.35f)
                    {
                        stallTicks += 64;
                        if (stallTicks >= 256) break;
                    }
                    else
                    {
                        stallTicks = 0;
                        checkX = p.X;
                        checkZ = p.Z;
                    }
                }
            }

            float rem = MathF.Sqrt((p.X - tx) * (p.X - tx) + (p.Z - tz) * (p.Z - tz));
            float gh = s.State.Terrain.SampleHeight(p.X, p.Z);
            info = $"pos=({p.X:F1},{p.Y:F1},{p.Z:F1}) terr={gh:F1} rem={rem:F1}m";
            return false;
        }

        private static bool DriveRampSegment(int seed, ChassisSpec spec, float sx, float sz, float tx, float tz, out string info)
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
                    info = "swap-failed";
                    return false;
                }
            }
            return DriveRampSegmentOnSession(s, sx, sz, tx, tz, out info);
        }
    }
}
