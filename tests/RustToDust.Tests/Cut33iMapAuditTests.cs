using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json;
using RustToDust.ArenaBench;
using RustToDust.Core;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    public sealed class Cut33iMapAuditTests
    {
        private readonly ITestOutputHelper _output;

        public Cut33iMapAuditTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void SionLv95Transform_RoundTripAndHeadingAxes()
        {
            string sionDir = SionMapLoader.LocateSionDirectory();
            SionMetadata meta = SionMapLoader.LoadMetadata(Path.Combine(sionDir, "metadata.json"));
            Assert.Equal(2594150.0, meta.CenterE, 3);
            Assert.Equal(1120050.0, meta.CenterN, 3);
            Assert.Equal(483.41, meta.BaseElevationM, 2);

            var (cx, cz) = SionLv95Transform.Lv95ToArena(meta.CenterE, meta.CenterN, meta);
            Assert.Equal(0f, cx, 4);
            Assert.Equal(0f, cz, 4);

            var (ex, ez) = SionLv95Transform.Lv95ToArena(meta.CenterE + 125.5, meta.CenterN, meta);
            Assert.Equal(125.5f, ex, 3);
            Assert.Equal(0f, ez, 4);

            var (nx, nz) = SionLv95Transform.Lv95ToArena(meta.CenterE, meta.CenterN + 250.25, meta);
            Assert.Equal(0f, nx, 4);
            Assert.Equal(-250.25f, nz, 3);

            var (rtE, rtN) = SionLv95Transform.ArenaToLv95(ex, nz, meta);
            Assert.Equal(meta.CenterE + 125.5, rtE, 3);
            Assert.Equal(meta.CenterN + 250.25, rtN, 3);

            Assert.Equal(16.59f, SionLv95Transform.ElevationAslToArenaY(500.0, meta), 2);
            Assert.Equal(500.0, SionLv95Transform.ArenaYToElevationAsl(16.59f, meta), 2);

            // Heading axes: 0 = North (-Z), 90 = East (+X), 180 = South (+Z), 270 = West (-X)
            Vector3 dNorth = SionLv95Transform.CompassHeadingPitchToDirection(0f, 0f);
            Assert.InRange(Vector3.Distance(dNorth, new Vector3(0f, 0f, -1f)), 0f, 1e-5f);

            Vector3 dEast = SionLv95Transform.CompassHeadingPitchToDirection(90f, 0f);
            Assert.InRange(Vector3.Distance(dEast, new Vector3(1f, 0f, 0f)), 0f, 1e-5f);

            Vector3 dSouth = SionLv95Transform.CompassHeadingPitchToDirection(180f, 0f);
            Assert.InRange(Vector3.Distance(dSouth, new Vector3(0f, 0f, 1f)), 0f, 1e-5f);

            Vector3 dWest = SionLv95Transform.CompassHeadingPitchToDirection(270f, 0f);
            Assert.InRange(Vector3.Distance(dWest, new Vector3(-1f, 0f, 0f)), 0f, 1e-5f);

            Vector3 dPitchUp = SionLv95Transform.CompassHeadingPitchToDirection(0f, 30f);
            Assert.True(dPitchUp.Y > 0.49f && dPitchUp.Z < -0.8f);
            Assert.InRange(dPitchUp.Length(), 0.9999f, 1.0001f);

            Vector3 dPitchDown = SionLv95Transform.CompassHeadingPitchToDirection(90f, -13f);
            Assert.True(dPitchDown.Y < -0.22f && dPitchDown.X > 0.95f);
            Assert.InRange(dPitchDown.Length(), 0.9999f, 1.0001f);
        }

        [Fact]
        public void PngWriter_WritesValidNorthUpPng()
        {
            const int w = 8;
            const int h = 6;
            byte[] rgb = new byte[w * h * 3];
            for (int row = 0; row < h; row++)
            {
                for (int col = 0; col < w; col++)
                {
                    int idx = (row * w + col) * 3;
                    if (row == 0)
                    {
                        rgb[idx] = 255; rgb[idx + 1] = 10; rgb[idx + 2] = 20; // North edge (-Z)
                    }
                    else if (row == h - 1)
                    {
                        rgb[idx] = 15; rgb[idx + 1] = 30; rgb[idx + 2] = 250; // South edge (+Z)
                    }
                    else
                    {
                        rgb[idx] = (byte)(col * 20); rgb[idx + 1] = (byte)(row * 30); rgb[idx + 2] = 128;
                    }
                }
            }

            using var ms = new MemoryStream();
            PngWriter.WriteRgb24(ms, w, h, rgb);
            byte[] png = ms.ToArray();

            byte[] sig = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
            Assert.Equal(sig, png[..8]);

            int pos = 8;
            bool sawIhdr = false;
            bool sawIend = false;
            using var idatCompressed = new MemoryStream();

            while (pos < png.Length)
            {
                int len = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos, 4));
                pos += 4;
                ReadOnlySpan<byte> chunkType = png.AsSpan(pos, 4);
                string typeStr = Encoding.ASCII.GetString(chunkType);
                pos += 4;
                ReadOnlySpan<byte> data = png.AsSpan(pos, len);
                pos += len;
                uint actualCrc = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos, 4));
                pos += 4;
                uint expectedCrc = PngWriter.ComputeCrc32(chunkType, data);
                Assert.Equal(expectedCrc, actualCrc);

                if (typeStr == "IHDR")
                {
                    sawIhdr = true;
                    Assert.Equal(13, len);
                    Assert.Equal(w, BinaryPrimitives.ReadInt32BigEndian(data.Slice(0, 4)));
                    Assert.Equal(h, BinaryPrimitives.ReadInt32BigEndian(data.Slice(4, 4)));
                    Assert.Equal(8, data[8]);
                    Assert.Equal(2, data[9]);
                }
                else if (typeStr == "IDAT")
                {
                    idatCompressed.Write(data);
                }
                else if (typeStr == "IEND")
                {
                    sawIend = true;
                    Assert.Equal(0, len);
                }
            }

            Assert.True(sawIhdr);
            Assert.True(sawIend);
            Assert.Equal(png.Length, pos);

            idatCompressed.Position = 0;
            using var z = new ZLibStream(idatCompressed, CompressionMode.Decompress);
            byte[] rawScanlines = new byte[h * (1 + w * 3)];
            int readTotal = 0;
            while (readTotal < rawScanlines.Length)
            {
                int r = z.Read(rawScanlines, readTotal, rawScanlines.Length - readTotal);
                Assert.True(r > 0);
                readTotal += r;
            }
            Assert.Equal(-1, z.ReadByte());

            // Row 0 = North (-Z)
            Assert.Equal(0, rawScanlines[0]);
            Assert.Equal(255, rawScanlines[1]);
            Assert.Equal(10, rawScanlines[2]);
            Assert.Equal(20, rawScanlines[3]);

            // Row h-1 = South (+Z)
            int lastRowStart = (h - 1) * (1 + w * 3);
            Assert.Equal(0, rawScanlines[lastRowStart]);
            Assert.Equal(15, rawScanlines[lastRowStart + 1]);
            Assert.Equal(30, rawScanlines[lastRowStart + 2]);
            Assert.Equal(250, rawScanlines[lastRowStart + 3]);
        }

        [Fact]
        public void GeotagPoseParser_AcceptsJsonAndCsv()
        {
            string sionDir = SionMapLoader.LocateSionDirectory();
            SionMetadata meta = SionMapLoader.LoadMetadata(Path.Combine(sionDir, "metadata.json"));

            // 1. Default benchmark JSON array (all 5 verified Sion poses)
            string benchmarkPath = Path.Combine(sionDir, "geotag_benchmark_sion.json");
            Assert.True(File.Exists(benchmarkPath), $"Missing {benchmarkPath}");
            var benchPoses = GeotagPoseParser.Parse(benchmarkPath, meta);
            Assert.Equal(5, benchPoses.Count);
            foreach (var p in benchPoses)
            {
                Assert.InRange(p.ArenaX, -1536f, 1536f);
                Assert.InRange(p.ArenaZ, -1536f, 1536f);
                Assert.False(string.IsNullOrWhiteSpace(p.Id));
                Assert.False(string.IsNullOrWhiteSpace(p.Source));
            }
            Assert.Equal("rue_du_grand_pont", benchPoses[0].Id);
            Assert.Equal(-156.65f, benchPoses[0].ArenaX, 2);
            Assert.Equal(-306.82f, benchPoses[0].ArenaZ, 2);
            Assert.Equal(205f, benchPoses[0].YawDeg, 1);

            // 2. Inline CSV: E,N,heightM,yawDeg,pitchDeg,fovDeg
            var csvPoses = GeotagPoseParser.Parse("2593993.35,1120356.82,1.6,205,-4,62", meta);
            Assert.Single(csvPoses);
            Assert.Equal(-156.65f, csvPoses[0].ArenaX, 2);
            Assert.Equal(-306.82f, csvPoses[0].ArenaZ, 2);
            Assert.Equal(1.6f, csvPoses[0].HeightM, 2);
            Assert.Equal(205f, csvPoses[0].YawDeg, 2);
            Assert.Equal(-4f, csvPoses[0].PitchDeg, 2);
            Assert.Equal(62f, csvPoses[0].FovDeg, 2);

            // 3. Aliases (e/n, x/z, headingDeg) + wrapper objects (poses/waypoints) + Desert map inference + error paths
            var aliasPoses = GeotagPoseParser.Parse(
                """{"waypoints":[{"e":2594250.0,"n":1120150.0,"headingDeg":123},{"x":-40,"z":80,"headingDeg":275,"source":"map-audit:desert"}]}""",
                meta);
            Assert.Equal(2, aliasPoses.Count);
            Assert.Equal(100f, aliasPoses[0].ArenaX, 2);
            Assert.Equal(-100f, aliasPoses[0].ArenaZ, 2);
            Assert.Equal(123f, aliasPoses[0].YawDeg, 2);
            Assert.Equal(-40f, aliasPoses[1].ArenaX, 2);
            Assert.Equal(80f, aliasPoses[1].ArenaZ, 2);
            Assert.Equal(275f, aliasPoses[1].YawDeg, 2);
            Assert.Equal(2594110.0, aliasPoses[1].Lv95E, 2);
            Assert.Equal(1119970.0, aliasPoses[1].Lv95N, 2);

            string tmpDir = Path.Combine(Path.GetTempPath(), "rtd_33i_infer_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try
            {
                string genericDesertPath = Path.Combine(tmpDir, "tour_waypoints.json");
                File.WriteAllText(genericDesertPath, """[{"x":0,"z":0,"yawDeg":0,"source":"map-audit:desert"}]""");
                Assert.True(GeotagPoseParser.IsDesertTourManifest(genericDesertPath));

                string genericSionPath = Path.Combine(tmpDir, "tour_sion_waypoints.json");
                File.WriteAllText(genericSionPath, """[{"x":0,"z":0,"yawDeg":0,"source":"map-audit:street"}]""");
                Assert.False(GeotagPoseParser.IsDesertTourManifest(genericSionPath));
            }
            finally
            {
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
            }

            Assert.Empty(GeotagPoseParser.Parse("[]", meta));
            Assert.Throws<FormatException>(() => GeotagPoseParser.Parse("""[{"id":"no_coords"}]""", meta));
            Assert.Throws<FormatException>(() => GeotagPoseParser.Parse("2593993.35,notanumber", meta));
            Assert.Throws<FormatException>(() => GeotagPoseParser.ParseCsv("2593993.35"));
            Assert.Throws<FileNotFoundException>(() => GeotagPoseParser.Parse(Path.Combine(Path.GetTempPath(), "missing_pose_manifest_33i.json"), meta));
        }

        [Fact]
        public void DetectOneWayTrapsFromGrid_FindsDropInPit_AndClearsWithEscapeRamp()
        {
            const int gridRes = 5;
            const float cellSize = 8f;
            const float maxSlope = 0.75f; // max rise per 8m step = 6.0m

            // 5x5 rim at y=20m, center cell (2,2) is a pit at y=0m (drop=20m > 6.0m).
            var heights = new float[gridRes * gridRes];
            var unblocked = new bool[gridRes * gridRes];
            var giant = new bool[gridRes * gridRes];
            var passable = new bool[gridRes * gridRes];
            for (int gz = 0; gz < gridRes; gz++)
            {
                for (int gx = 0; gx < gridRes; gx++)
                {
                    int idx = gz * gridRes + gx;
                    unblocked[idx] = true;
                    bool isCenter = gx == 2 && gz == 2;
                    bool isRing = gx >= 1 && gx <= 3 && gz >= 1 && gz <= 3 && !isCenter;
                    if (isCenter)
                    {
                        heights[idx] = 0f;
                        passable[idx] = true;
                        giant[idx] = false;
                    }
                    else if (isRing)
                    {
                        // Inner rim edge: steep drop into center, not in giant component
                        heights[idx] = 20f;
                        passable[idx] = false;
                        giant[idx] = false;
                    }
                    else
                    {
                        heights[idx] = 20f;
                        passable[idx] = true;
                        giant[idx] = true;
                    }
                }
            }

            bool[] traps = MapAuditCommand.DetectOneWayTrapsFromGrid(
                gridRes, cellSize, heights, unblocked, giant, passable, maxSlope, out int trapCount);
            Assert.Equal(1, trapCount);
            Assert.True(traps[2 * gridRes + 2]);

            // Add a gentle climbable 2-step ramp from center (2,2) -> (3,2) y=5 -> (4,2) y=10 (5m/8m = 0.625 <= 0.75) to giant at (4,1)/(4,2)
            heights[2 * gridRes + 3] = 5f;
            heights[2 * gridRes + 4] = 10f;
            heights[1 * gridRes + 4] = 15f;
            bool[] clearedTraps = MapAuditCommand.DetectOneWayTrapsFromGrid(
                gridRes, cellSize, heights, unblocked, giant, passable, maxSlope, out int clearedCount);
            Assert.Equal(0, clearedCount);
            Assert.False(clearedTraps[2 * gridRes + 2]);
        }

        [Fact]
        public void MapAudit_SionAndDesert_ProducesLedgerPngsAndWaypoints()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "rtd_33i_audit_" + Guid.NewGuid().ToString("N"));
            try
            {
                // 1. Desert cropped audit (fast, checks --crop dimension & full pipeline)
                string desertOut = Path.Combine(tempRoot, "desert");
                var desertReport = MapAuditCommand.Execute(
                    ArenaMapKind.Desert,
                    desertOut,
                    new MapAuditCrop(-120f, 120f, -120f, 120f),
                    seed: 42,
                    out string desertSummary);
                _output.WriteLine(desertSummary);
                AssertAuditArtifacts(desertOut, desertReport, expectedWidth: 240, expectedHeight: 240);

                // 2. Full Sion audit
                string sionOut = Path.Combine(tempRoot, "sion");
                var sionReport = MapAuditCommand.Execute(
                    ArenaMapKind.Sion,
                    sionOut,
                    crop: null,
                    seed: 42,
                    out string sionSummary);
                _output.WriteLine(sionSummary);
                AssertAuditArtifacts(sionOut, sionReport, expectedWidth: 3072, expectedHeight: 3072);

                Assert.True(sionReport.MobilitySummary[0].OpenGroundInGiantPct >= 80.0,
                    $"Expected Sion Wheeled openInGiant >= 80%, got {sionReport.MobilitySummary[0].OpenGroundInGiantPct:F2}%");

                // Defend Sion defect ledger detection & counts
                Assert.NotEmpty(sionReport.RoadBuildingOverlaps);
                Assert.True(sionReport.Counts.RoadBuildingOverlapCount > 0);
                Assert.True(sionReport.Counts.RoadBuildingOverlapAreaSqM > 0);
                Assert.All(sionReport.RoadBuildingOverlaps, ov => Assert.True(ov.AreaSqM > 0));

                Assert.NotEmpty(sionReport.SteepRoadDrops);
                Assert.True(sionReport.Counts.SteepRoadDropCount > 0);
                Assert.True(sionReport.SteepRoadDrops[0].MaxSlope > 0.75f);

                Assert.NotEmpty(sionReport.OneWayTraps);
                Assert.True(sionReport.Counts.OneWayTrapBasinCount > 0);
                Assert.Contains(sionReport.MobilitySummary, m => m.OneWayTrapCellCount > 0 && m.OneWayTrapBasinCount > 0);

                Assert.NotEmpty(sionReport.SealedPockets12Plus);
                Assert.True(sionReport.Counts.SealedPocket12PlusCount > 0);
                Assert.All(sionReport.SealedPockets12Plus, pk =>
                {
                    Assert.True(pk.CellCount >= 12);
                    Assert.Equal(pk.CellCount * 64, pk.AreaSqM);
                });

                // Verify Desert tour inference works from the emitted tour_waypoints.json even when path lacks 'desert'
                string neutralCopy = Path.Combine(tempRoot, "neutral_waypoints.json");
                File.Copy(Path.Combine(desertOut, "tour_waypoints.json"), neutralCopy);
                Assert.True(GeotagPoseParser.IsDesertTourManifest(neutralCopy));
                Assert.False(GeotagPoseParser.IsDesertTourManifest(Path.Combine(sionOut, "tour_waypoints.json")));
            }
            finally
            {
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }

        private static void AssertAuditArtifacts(string outDir, MapAuditReport report, int expectedWidth, int expectedHeight)
        {
            string[] expectedPngs =
            {
                "occupancy.png",
                "components_Wheeled.png",
                "components_Tracked.png",
                "components_Walker.png",
                "defects.png"
            };
            byte[] pngSig = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
            byte[] hdr = new byte[24];

            foreach (string name in expectedPngs)
            {
                string path = Path.Combine(outDir, name);
                Assert.True(File.Exists(path), $"Missing PNG {path}");
                var info = new FileInfo(path);
                Assert.True(info.Length > 64, $"Empty PNG {path}");
                using var fs = File.OpenRead(path);
                Assert.Equal(24, fs.Read(hdr, 0, 24));
                Assert.True(hdr.AsSpan(0, 8).SequenceEqual(pngSig), $"Invalid PNG signature in {name}");
                int w = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(16, 4));
                int h = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(20, 4));
                Assert.Equal(expectedWidth, w);
                Assert.Equal(expectedHeight, h);
            }

            string auditPath = Path.Combine(outDir, "audit.json");
            Assert.True(File.Exists(auditPath));
            using (var doc = JsonDocument.Parse(File.ReadAllText(auditPath)))
            {
                var root = doc.RootElement;
                Assert.Equal(report.Map, root.GetProperty("map").GetString());
                Assert.Equal(3, root.GetProperty("mobilitySummary").GetArrayLength());
                Assert.True(root.TryGetProperty("counts", out _));
                Assert.True(root.TryGetProperty("roadBuildingOverlaps", out _));
                Assert.True(root.TryGetProperty("steepRoadDrops", out _));
                Assert.True(root.TryGetProperty("oneWayTraps", out _));
                Assert.True(root.TryGetProperty("sealedPockets12Plus", out _));
            }

            string wpPath = Path.Combine(outDir, "tour_waypoints.json");
            Assert.True(File.Exists(wpPath));
            var poses = GeotagPoseParser.Parse(wpPath);
            Assert.True(poses.Count >= 4, $"Expected >= 4 tour waypoints, got {poses.Count}");
        }
    }
}
