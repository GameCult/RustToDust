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
        public void GpuRampPacking_And_BridgeStreetClamp_Parity()
        {
            // 1. PackGpuBrushKind must preserve gradeWeight = 1.0f exactly across TerrainRenderer -> terrain_tile_bake.glsl
            float packedRamp = TerrainField.PackGpuBrushKind(TerrainBrushKind.Ramp, 1.0f);
            float packedTrack = TerrainField.PackGpuBrushKind(TerrainBrushKind.GradedTrack, 1.0f);
            Assert.Equal(9.5f, packedRamp);
            Assert.Equal(8.5f, packedTrack);

            int unpackedKind = (int)MathF.Floor(packedRamp + 0.01f);
            float unpackedGradeWeight = Math.Clamp((packedRamp - unpackedKind) * 2.0f, 0.0f, 1.0f);
            Assert.Equal(9, unpackedKind);
            Assert.Equal(1.0f, unpackedGradeWeight);

            // 50 m vertical drop ramp: 0.000 m divergence between CPU TerrainField and GLSL math
            const float sizeM = 1536f;
            const int res = 385;
            var heights = new float[res * res];
            float step = sizeM / (res - 1);
            for (int iz = 0; iz < res; iz++)
            {
                for (int ix = 0; ix < res; ix++)
                {
                    float wx = -sizeM * 0.5f + ix * step;
                    heights[iz * res + ix] = wx >= 0f ? 50f : 0f;
                }
            }

            var terrain = TerrainField.LoadHeightmap(sizeM, res, heights, minY: -50f, maxY: 100f);
            var ramp = new TerrainBrush(
                Id: 0,
                Kind: TerrainBrushKind.Ramp,
                X: 0f,
                Z: 0f,
                RotationRad: 0f,
                RadiusX: 40f,
                RadiusZ: 6f,
                HeightDelta: 0f,
                Roughness: 0.90f,
                Metallic: 1.0f,
                AlbedoR: 0.5f,
                AlbedoG: 0.47f,
                AlbedoB: 0.42f,
                Dynamic: false);
            terrain.InitializeStaticBrushes(new[] { ramp });

            float hA = terrain.SampleBaseHeight(-40f, 0f);
            float hB = terrain.SampleBaseHeight(+40f, 0f);
            foreach (float sx in new[] { -30f, -15f, -4f, 0f, 4f, 15f, 30f })
            {
                foreach (float sz in new[] { 0f, 2.5f, 4.0f, 5.1f })
                {
                    float baseH = terrain.SampleBaseHeight(sx, sz);
                    float cpuY = terrain.SampleHeight(sx, sz);

                    // Exact mirror of terrain_tile_bake.glsl lines 102-131 + 298
                    float endGap = MathF.Max(0f, MathF.Abs(sx) - ramp.RadiusX);
                    float d = MathF.Sqrt(endGap * endGap + sz * sz) / ramp.RadiusZ;
                    float tAlong = Math.Clamp((sx + ramp.RadiusX) / (2.0f * ramp.RadiusX), 0f, 1f);
                    float hAxis = hA + (hB - hA) * tAlong;
                    float tBed = Math.Clamp((d - 0.55f) / 0.37f, 0f, 1f);
                    float bedW = 1f - tBed * tBed * (3f - 2f * tBed);
                    float tBerm = Math.Clamp((d - 0.65f) / 0.35f, 0f, 1f);
                    float sBerm = MathF.Sin(MathF.PI * tBerm);
                    float bermW = sBerm * sBerm;
                    float dhTrack = (hAxis + ramp.HeightDelta - baseH) * (bedW * unpackedGradeWeight) + 0.22f * bermW * unpackedGradeWeight;
                    float geomW = MathF.Max(bedW, bermW);
                    float gpuDh = geomW > 1e-5f ? dhTrack : 0f;
                    float gpuY = baseH + gpuDh;

                    Assert.True(MathF.Abs(gpuY - cpuY) <= 1e-4f,
                        $"CPU vs GPU ramp parity diverged at ({sx},{sz}): cpu={cpuY:F4}, gpu={gpuY:F4}");
                }
            }

            // 2. Elevated bridge street deck clamp parity (no sky-launch above physics)
            Assert.Equal(85.0f, TerrainField.ComputeBridgeAdjustedStreetY(rawVertexY: 85.0f, baseH: 74.0f, curH: 80.4f), precision: 4);
            Assert.Equal(80.45f, TerrainField.ComputeBridgeAdjustedStreetY(rawVertexY: 74.05f, baseH: 74.0f, curH: 80.4f), precision: 4);
            Assert.Equal(71.0f, TerrainField.ComputeBridgeAdjustedStreetY(rawVertexY: 74.0f, baseH: 74.0f, curH: 71.0f), precision: 4);

            // 3. Static-brush tile coverage budget covers all 256 Sion playable tiles & client shaders/backdrop stay wired
            Assert.True(TerrainField.RequiredSionGpuScarTiles >= 256,
                $"RequiredSionGpuScarTiles must cover 16x16=256 Sion tiles, got {TerrainField.RequiredSionGpuScarTiles}");

            string repoRoot = Path.GetFullPath(Path.Combine(SionMapLoader.LocateSionDirectory(), "..", "..", ".."));
            string terrainRendererSrc = File.ReadAllText(Path.Combine(repoRoot, "client", "TerrainRenderer.cs"));
            string streetShaderSrc = File.ReadAllText(Path.Combine(repoRoot, "client", "urban_street.gdshader"));
            string mainSrc = File.ReadAllText(Path.Combine(repoRoot, "client", "Main.cs"));
            Assert.Contains("TerrainField.PackGpuBrushKind", terrainRendererSrc, StringComparison.Ordinal);
            Assert.Contains("TerrainField.RequiredSionGpuScarTiles", terrainRendererSrc, StringComparison.Ordinal);
            Assert.Contains("sample_base_dem", streetShaderSrc, StringComparison.Ordinal);
            Assert.Contains("clamp(wp.y - base_h, 0.0, 0.25)", streetShaderSrc, StringComparison.Ordinal);
            Assert.Contains("Crossings.Brushes", mainSrc, StringComparison.Ordinal);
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
        public void Crossings_CrlfAndLfBytes_ProduceIdenticalAssetHashAndFingerprint_AndGitattributesPinsJsonLf()
        {
            string sionDir = SionMapLoader.LocateSionDirectory();
            string crossingsPath = Path.Combine(sionDir, "crossings_sion.json");
            byte[] raw = File.ReadAllBytes(crossingsPath);
            string text = System.Text.Encoding.UTF8.GetString(raw);
            string lfText = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);
            string crlfText = lfText.Replace("\n", "\r\n", StringComparison.Ordinal);

            var catLf = SionCrossingCatalog.ParseBytes(System.Text.Encoding.UTF8.GetBytes(lfText), "lf");
            var catCrlf = SionCrossingCatalog.ParseBytes(System.Text.Encoding.UTF8.GetBytes(crlfText), "crlf");
            Assert.Equal(catLf.AssetHash, catCrlf.AssetHash);

            var sionBase = SionMapLoader.Load();
            Assert.Equal(
                sionBase.WithCrossings(catLf).AssetFingerprint,
                sionBase.WithCrossings(catCrlf).AssetFingerprint);

            string repoRoot = Path.GetFullPath(Path.Combine(sionDir, "..", "..", ".."));
            string gitattributes = File.ReadAllText(Path.Combine(repoRoot, ".gitattributes"));
            Assert.Contains("*.json text eol=lf", gitattributes, StringComparison.Ordinal);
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

                // Belt-and-suspenders 0.25m rotated capsule (d < 1.0) + 0.25m 2m-radius endpoint disks
                float cosR = MathF.Cos(r.YawRad);
                float sinR = MathF.Sin(r.YawRad);
                float maxLx = r.HalfLen + r.HalfWidth;
                float maxLz = r.HalfWidth;
                bool capsuleHit = false;
                for (float lx = -maxLx; lx <= maxLx + 0.005f && !capsuleHit; lx += 0.25f)
                {
                    float clx = Math.Clamp(lx, -maxLx, maxLx);
                    float endGap = MathF.Max(0f, MathF.Abs(clx) - r.HalfLen);
                    for (float lz = -maxLz; lz <= maxLz + 0.005f; lz += 0.25f)
                    {
                        float clz = Math.Clamp(lz, -maxLz, maxLz);
                        float d = MathF.Sqrt(endGap * endGap + clz * clz) / r.HalfWidth;
                        if (d >= 1.0f) continue;

                        float px = r.X + clx * cosR - clz * sinR;
                        float pz = r.Z + clx * sinR + clz * cosR;
                        if (occ.IsBlocked(px, pz, 0f) || occ.IsBuildingInterior(px, pz) || city.IsSolidBuildingAtXz(px, pz, 0f))
                        {
                            violations.Add($"Capsule025m ({px:F2},{pz:F2}) d={d:F2} of {r.Kind} ({r.X:F1},{r.Z:F1}) touches occupancy/building");
                            capsuleHit = true;
                            break;
                        }
                    }
                }

                foreach (float sx in new[] { -r.HalfLen, r.HalfLen })
                {
                    float ex = r.X + sx * cosR;
                    float ez = r.Z + sx * sinR;
                    bool endHit = false;
                    for (float dx = -2.0f; dx <= 2.001f && !endHit; dx += 0.25f)
                    {
                        for (float dz = -2.0f; dz <= 2.001f; dz += 0.25f)
                        {
                            if (dx * dx + dz * dz > 4.001f) continue;
                            float px = ex + dx;
                            float pz = ez + dz;
                            if (occ.IsBlocked(px, pz, 0f) || occ.IsBuildingInterior(px, pz) || city.IsSolidBuildingAtXz(px, pz, 0f))
                            {
                                violations.Add($"EndDisk2m ({px:F2},{pz:F2}) of {r.Kind} ({r.X:F1},{r.Z:F1}) touches occupancy/building");
                                endHit = true;
                                break;
                            }
                        }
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
                ArenaSession? session = null;
                try
                {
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

                        if (session is null || !session.State.Contenders[0].IsGroundedActive || session.State.Time > 90f)
                        {
                            session?.Dispose();
                            session = CreateTestPlayerSession(spec);
                        }

                        eligible++;
                        bool ab = DriveRampSegmentOnSession(session, ax, az, bx, bz, out string abInfo);
                        if (!session.State.Contenders[0].IsGroundedActive || session.State.Time > 90f)
                        {
                            session.Dispose();
                            session = CreateTestPlayerSession(spec);
                        }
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
                finally
                {
                    session?.Dispose();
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

        private static ArenaSession CreateTestPlayerSession(ChassisSpec spec)
        {
            var session = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true, enableCameraDrones: false);
            for (int i = 1; i < session.State.Contenders.Count; i++)
            {
                session.SetContenderPose(i, -1480f + i * 12f, -1480f);
            }
            if (session.State.Contenders[0].Grid.Spec.Id != spec.Id)
            {
                session.SetContenderPose(0, -1460f, -1460f, 0f);
                session.State.SpawnChassisDrop(-1460f, -1460f, spec);
                Assert.True(session.TrySwapNearbyChassis(0), $"Failed to swap into {spec.Id}");
            }
            return session;
        }

        private static bool DriveRampSegmentOnSession(ArenaSession s, float sx, float sz, float tx, float tz, out string info)
        {
            for (int i = 1; i < s.State.Contenders.Count; i++)
            {
                if (s.State.Contenders[i].IsGroundedActive)
                {
                    s.SetContenderPose(i, -1480f + i * 12f, -1480f);
                }
            }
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
