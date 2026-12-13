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
