using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using RustToDust.ArenaBench;
using RustToDust.Core;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    public sealed class ClusterLodAssetTests
    {
        private readonly ITestOutputHelper _output;

        public ClusterLodAssetTests(ITestOutputHelper output)
        {
            _output = output;
        }
        private static string FindRepoRoot()
        {
            string dir = AppContext.BaseDirectory;
            for (int i = 0; i < 8; i++)
            {
                if (Directory.Exists(Path.Combine(dir, "assets", "maps", "sion")) &&
                    File.Exists(Path.Combine(dir, "RustToDust.slnx")))
                {
                    return dir;
                }
                string? parent = Directory.GetParent(dir)?.FullName;
                if (parent is null) break;
                dir = parent;
            }
            throw new DirectoryNotFoundException("Could not locate RustToDust repo root from " + AppContext.BaseDirectory);
        }

        private static string? TryFindClodBakeExe(string repoRoot)
        {
            string[] candidates =
            {
                @"F:\Temp\clod_bake_build\Release\clod_bake.exe",
                @"F:\Temp\clod_bake_build\clod_bake.exe",
                Path.Combine(repoRoot, "tools", "clod_bake", "build", "Release", "clod_bake.exe"),
                Path.Combine(repoRoot, "tools", "clod_bake", "build", "clod_bake.exe"),
            };
            foreach (string c in candidates)
            {
                if (File.Exists(c)) return c;
            }
            return null;
        }

        private static void RunClodBake(string exePath, string args)
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = args,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start clod_bake.");
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(120_000);
            Assert.True(proc.HasExited, "clod_bake timed out.");
            Assert.True(proc.ExitCode == 0, $"clod_bake failed ({proc.ExitCode}): {stderr}\n{stdout}");
        }

        private static string ComputeFileSha256(string path)
        {
            using var fs = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(fs));
        }

        // ====================================================================
        // 1. Pure-C# Synthetic Fixture (zero dependency on native clod_bake)
        // ====================================================================
        private static byte[] BuildSyntheticClodV1(
            bool corruptMagic = false,
            bool corruptPinnedCrc = false,
            bool corruptNonPinnedCrc = false,
            bool placeRootInNonPinnedPage = false,
            bool violateMonotonicError = false,
            bool misalignPageDataOffset = false,
            bool outOfRangeLocalIndex = false)
        {
            var bMin = new Vector3(-10f, 0f, -20f);
            var bMax = new Vector3(10f, 20f, 20f);

            // Helper to pack ClodVertex16
            byte[] PackVert(Vector3 pos, Vector3 nrm, Vector2 uv, byte a0, byte a1, byte a2, byte a3)
            {
                byte[] b = new byte[16];
                Vector3 span = bMax - bMin;
                ushort qx = (ushort)Math.Clamp(MathF.Round((pos.X - bMin.X) / span.X * 65535f), 0f, 65535f);
                ushort qy = (ushort)Math.Clamp(MathF.Round((pos.Y - bMin.Y) / span.Y * 65535f), 0f, 65535f);
                ushort qz = (ushort)Math.Clamp(MathF.Round((pos.Z - bMin.Z) / span.Z * 65535f), 0f, 65535f);
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0, 2), qx);
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2, 2), qy);
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4, 2), qz);

                Vector3 nn = Vector3.Normalize(nrm);
                float l1 = MathF.Abs(nn.X) + MathF.Abs(nn.Y) + MathF.Abs(nn.Z);
                float ox = nn.X / l1;
                float oy = nn.Y / l1;
                if (nn.Z < 0f)
                {
                    float oldOx = ox;
                    ox = (1f - MathF.Abs(oy)) * (oldOx >= 0f ? 1f : -1f);
                    oy = (1f - MathF.Abs(oldOx)) * (oy >= 0f ? 1f : -1f);
                }
                b[6] = unchecked((byte)(sbyte)Math.Clamp((int)MathF.Round(ox * 127f), -127, 127));
                b[7] = unchecked((byte)(sbyte)Math.Clamp((int)MathF.Round(oy * 127f), -127, 127));

                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(8, 2), BitConverter.HalfToUInt16Bits((Half)uv.X));
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(10, 2), BitConverter.HalfToUInt16Bits((Half)uv.Y));
                b[12] = a0;
                b[13] = a1;
                b[14] = a2;
                b[15] = a3;
                return b;
            }

            // Page 0 (pinned root): 1 cluster (LOD 1, 3 verts, 1 tri, 16-byte aligned)
            var p0Raw = new List<byte>();
            p0Raw.AddRange(PackVert(new Vector3(-5f, 2f, -4f), new Vector3(0f, 1f, 0f), new Vector2(0.25f, 0.5f), 1, 2, 3, 4));
            p0Raw.AddRange(PackVert(new Vector3(5f, 2f, -4f), new Vector3(0.2f, 0.9f, -0.3f), new Vector2(1.5f, -0.75f), 5, 6, 7, 8));
            p0Raw.AddRange(PackVert(new Vector3(0f, 10f, 6f), new Vector3(-0.4f, 0.5f, 0.7f), new Vector2(0.0f, 2.0f), 9, 10, 11, 12));
            p0Raw.AddRange(new byte[] { 0, 1, outOfRangeLocalIndex ? (byte)3 : (byte)2 });
            while ((p0Raw.Count & 15) != 0) p0Raw.Add(0);

            // Page 1 (non-pinned LOD 0): 2 child clusters (each 3 verts, 1 tri, 16-byte aligned)
            var p1Raw = new List<byte>();
            int c1Off = 0;
            p1Raw.AddRange(PackVert(new Vector3(-5f, 2f, -4f), new Vector3(0f, 1f, 0f), new Vector2(0.25f, 0.5f), 10, 20, 30, 40));
            p1Raw.AddRange(PackVert(new Vector3(0f, 2f, -4f), new Vector3(0f, 1f, 0f), new Vector2(0.75f, 0.5f), 11, 21, 31, 41));
            p1Raw.AddRange(PackVert(new Vector3(0f, 10f, 6f), new Vector3(0f, 0f, -1f), new Vector2(0.5f, 1.0f), 12, 22, 32, 42));
            p1Raw.AddRange(new byte[] { 0, 1, 2 });
            if (misalignPageDataOffset)
                p1Raw.Add(0); // 52B -> intentionally misaligned (mod 16 != 0)
            else
                while ((p1Raw.Count & 15) != 0) p1Raw.Add(0);
            int c2Off = p1Raw.Count;
            p1Raw.AddRange(PackVert(new Vector3(0f, 2f, -4f), new Vector3(0f, 1f, 0f), new Vector2(0.75f, 0.5f), 11, 21, 31, 41));
            p1Raw.AddRange(PackVert(new Vector3(5f, 2f, -4f), new Vector3(0f, 1f, 0f), new Vector2(1.25f, 0.5f), 13, 23, 33, 43));
            p1Raw.AddRange(PackVert(new Vector3(0f, 10f, 6f), new Vector3(0f, 0f, -1f), new Vector2(0.5f, 1.0f), 12, 22, 32, 42));
            p1Raw.AddRange(new byte[] { 0, 1, 2 });
            while ((p1Raw.Count & 15) != 0) p1Raw.Add(0);

            byte[] p0Arr = p0Raw.ToArray();
            byte[] p1Arr = p1Raw.ToArray();

            static byte[] CompressZlib(byte[] raw)
            {
                using var ms = new MemoryStream();
                using (var zs = new ZLibStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
                {
                    zs.Write(raw, 0, raw.Length);
                }
                return ms.ToArray();
            }

            byte[] p0Comp = CompressZlib(p0Arr);
            byte[] p1Comp = CompressZlib(p1Arr);
            uint p0Crc = ClusterLodAsset.ComputeCrc32(p0Arr) ^ (corruptPinnedCrc ? 1u : 0u);
            uint p1Crc = ClusterLodAsset.ComputeCrc32(p1Arr) ^ (corruptNonPinnedCrc ? 1u : 0u);

            const int pageCount = 2;
            const int clusterCount = 3;
            ulong tablesEnd = (ulong)(ClusterLodAsset.HeaderBytes + pageCount * ClusterLodAsset.PageEntryBytes + clusterCount * ClusterLodAsset.ClusterEntryBytes);
            ulong p0Off = tablesEnd;
            ulong p1Off = p0Off + (ulong)p0Comp.Length;

            using var outMs = new MemoryStream();
            using var bw = new BinaryWriter(outMs);

            // Header (64B)
            bw.Write(corruptMagic ? 0xDEADBEEFu : ClusterLodAsset.Magic);
            bw.Write(ClusterLodAsset.FormatVersion);
            bw.Write(ClusterLodAsset.FlagZlibPages | ClusterLodAsset.FlagSourceWindingCcw);
            bw.Write((uint)clusterCount);
            bw.Write((uint)pageCount);
            bw.Write(1u); // PinnedPageCount
            bw.Write(65536u);
            bw.Write((ushort)64);
            bw.Write((ushort)124);
            bw.Write(bMin.X); bw.Write(bMin.Y); bw.Write(bMin.Z);
            bw.Write(bMax.X); bw.Write(bMax.Y); bw.Write(bMax.Z);
            bw.Write(1u); // RootClusterCount
            bw.Write((byte)1); // MaxLodLevel
            bw.Write((byte)0);
            bw.Write((ushort)1); // MaterialCount

            // PageTable (2 * 32B)
            void WritePage(ulong off, uint comp, uint uncomp, uint firstC, ushort cCnt, ushort flags, uint crc, uint maxLod)
            {
                bw.Write(off);
                bw.Write(comp);
                bw.Write(uncomp);
                bw.Write(firstC);
                bw.Write(cCnt);
                bw.Write(flags);
                bw.Write(crc);
                bw.Write(maxLod);
            }
            WritePage(p0Off, (uint)p0Comp.Length, (uint)p0Arr.Length, 0u, 1, ClusterLodAsset.PageFlagPinnedRoot | ClusterLodAsset.PageFlagCompressed, p0Crc, 1u);
            WritePage(p1Off, (uint)p1Comp.Length, (uint)p1Arr.Length, 1u, 2, ClusterLodAsset.PageFlagCompressed, p1Crc, 0u);

            // ClusterTable (3 * 48B)
            void WriteCluster(Vector3 c, float r, float err, float pErr, Vector3 pc, float pr, ushort pid, ushort poff, byte vc, byte tc, byte lod, byte mat)
            {
                bw.Write(c.X); bw.Write(c.Y); bw.Write(c.Z); bw.Write(r);
                bw.Write(err);
                bw.Write(pErr);
                bw.Write(pc.X); bw.Write(pc.Y); bw.Write(pc.Z); bw.Write(pr);
                bw.Write(pid);
                bw.Write(poff);
                bw.Write(vc);
                bw.Write(tc);
                bw.Write(lod);
                bw.Write(mat);
            }

            var rootSphere = new Vector3(0f, 5f, 0f);
            const float rootRadius = 8.0f;
            const float rootErr = 0.5f;

            // Cluster 0: Root (LOD 1)
            WriteCluster(
                rootSphere, rootRadius, rootErr,
                violateMonotonicError ? 0.25f : float.PositiveInfinity,
                rootSphere, rootRadius,
                placeRootInNonPinnedPage ? (ushort)1 : (ushort)0,
                0, 3, 1, 1, 0);

            // Cluster 1 & 2: LOD 0 children (ParentSphere/ParentError bitwise identical to Cluster 0)
            WriteCluster(new Vector3(-2.5f, 5f, 0f), 5f, 0f, rootErr, rootSphere, rootRadius, 1, (ushort)c1Off, 3, 1, 0, 0);
            WriteCluster(new Vector3(2.5f, 5f, 0f), 5f, 0f, rootErr, rootSphere, rootRadius, 1, (ushort)c2Off, 3, 1, 0, 0);

            // Page payloads
            bw.Write(p0Comp);
            bw.Write(p1Comp);

            return outMs.ToArray();
        }

        [Fact]
        public void SyntheticClod_RoundTrip_CutSelection_And_ResidentFallback()
        {
            byte[] raw = BuildSyntheticClodV1();
            using var ms = new MemoryStream(raw, writable: false);
            var asset = ClusterLodAsset.Open(ms, "synthetic.clod");

            Assert.Equal(3, asset.ClusterCount);
            Assert.Equal(2, asset.PageCount);
            Assert.Equal(1, asset.PinnedPageCount);
            Assert.True(asset.Header.HasZlibPages);
            Assert.True(asset.Header.SourceWindingCcw);

            // Decode pinned root cluster & verify round-trip quantization
            ReadOnlySpan<byte> pinned = asset.GetPinnedPageBytes(0);
            ref readonly var rootC = ref asset.GetCluster(0);
            asset.GetClusterRawSlices(pinned, in rootC, out var rawV, out var rawT);
            Assert.Equal(3 * 16, rawV.Length);
            Assert.Equal(3, rawT.Length);

            Span<ClodDecodedVertex> verts = stackalloc ClodDecodedVertex[3];
            Span<byte> tris = stackalloc byte[3];
            asset.DecodeCluster(pinned, in rootC, verts, tris);

            Assert.InRange(Vector3.Distance(verts[0].Position, new Vector3(-5f, 2f, -4f)), 0f, 0.002f);
            Assert.InRange(Vector3.Distance(verts[1].Position, new Vector3(5f, 2f, -4f)), 0f, 0.002f);
            Assert.InRange(Vector3.Distance(verts[2].Position, new Vector3(0f, 10f, 6f)), 0f, 0.002f);

            Assert.True(Vector3.Dot(verts[0].Normal, Vector3.UnitY) >= 0.995f);
            Assert.True(Vector3.Dot(verts[1].Normal, Vector3.Normalize(new Vector3(0.2f, 0.9f, -0.3f))) >= 0.995f);
            Assert.True(Vector3.Dot(verts[2].Normal, Vector3.Normalize(new Vector3(-0.4f, 0.5f, 0.7f))) >= 0.995f);

            Assert.InRange(MathF.Abs(verts[0].Uv.X - 0.25f), 0f, 0.002f);
            Assert.InRange(MathF.Abs(verts[1].Uv.Y - (-0.75f)), 0f, 0.002f);
            Assert.Equal((uint)(1 | (2 << 8) | (3 << 16) | (4 << 24)), verts[0].AttrRgba);
            Assert.Equal((uint)(5 | (6 << 8) | (7 << 16) | (8 << 24)), verts[1].AttrRgba);
            Assert.Equal(new byte[] { 0, 1, 2 }, tris.ToArray());

            // Cut selection sweep: strict threshold selects LOD 0 children (1, 2); coarse selects root (0)
            var cam = new Vector3(0f, 5f, 20f);
            const float pxPerM = 1000f;
            var cut = new List<int>();
            var missing = new List<ushort>();

            asset.SelectScreenErrorCut(cam, pxPerM, maxScreenErrorPx: 0.01f, cut);
            Assert.Equal(new[] { 1, 2 }, cut);

            asset.SelectScreenErrorCut(cam, pxPerM, maxScreenErrorPx: 1e6f, cut);
            Assert.Equal(new[] { 0 }, cut);

            // Resident fallback: only pinned page 0 is resident -> must return root [0] and request page [1]
            asset.SelectResidentCut(cam, pxPerM, maxScreenErrorPx: 0.01f, pid => pid == 0, cut, missing);
            Assert.Equal(new[] { 0 }, cut);
            Assert.Equal(new ushort[] { 1 }, missing);

            // Once page 1 is resident -> must refine cleanly to [1, 2] with zero missing pages
            asset.SelectResidentCut(cam, pxPerM, maxScreenErrorPx: 0.01f, _ => true, cut, missing);
            Assert.Equal(new[] { 1, 2 }, cut);
            Assert.Empty(missing);

            // ReadPage(1) verifies CRC-32 and decodes child cluster
            byte[] page1 = asset.ReadPage(1);
            asset.DecodeCluster(page1, in asset.GetCluster(1), verts, tris);
            Assert.Equal(10, verts[0].Attr0);
            Assert.Equal(20, verts[0].Attr1);
            Assert.Equal(30, verts[0].Attr2);
            Assert.Equal(40, verts[0].Attr3);
        }

        [Fact]
        public void SyntheticClod_RejectsCorruptionAndInvalidInvariants()
        {
            Assert.Throws<InvalidDataException>(() => ClusterLodAsset.Open(new MemoryStream(BuildSyntheticClodV1(corruptMagic: true))));
            Assert.Throws<InvalidDataException>(() => ClusterLodAsset.Open(new MemoryStream(BuildSyntheticClodV1(corruptPinnedCrc: true))));
            Assert.Throws<InvalidDataException>(() => ClusterLodAsset.Open(new MemoryStream(BuildSyntheticClodV1(placeRootInNonPinnedPage: true))));
            Assert.Throws<InvalidDataException>(() => ClusterLodAsset.Open(new MemoryStream(BuildSyntheticClodV1(violateMonotonicError: true))));
            Assert.Throws<InvalidDataException>(() => ClusterLodAsset.Open(new MemoryStream(BuildSyntheticClodV1(misalignPageDataOffset: true))));

            var badChildCrcAsset = ClusterLodAsset.Open(new MemoryStream(BuildSyntheticClodV1(corruptNonPinnedCrc: true)));
            Assert.Throws<InvalidDataException>(() => badChildCrcAsset.ReadPage(1));

            var badLocalIdxAsset = ClusterLodAsset.Open(new MemoryStream(BuildSyntheticClodV1(outOfRangeLocalIndex: true)));
            Assert.Throws<InvalidDataException>(() =>
            {
                var v = new ClodDecodedVertex[3];
                var t = new byte[3];
                badLocalIdxAsset.DecodeCluster(badLocalIdxAsset.GetPinnedPageBytes(0), in badLocalIdxAsset.GetCluster(0), v, t);
            });
        }

        // ====================================================================
        // 2. Real Sion Asset Verification (RCLF, GLB, RCGA)
        // ====================================================================
        private static void AssertAllClodInvariants(ClusterLodAsset asset)
        {
            Assert.Equal(ClusterLodAsset.Magic, asset.Header.Magic);
            Assert.Equal(ClusterLodAsset.FormatVersion, asset.Header.Version);
            Assert.True(asset.Header.SourceWindingCcw);
            Assert.True(asset.PinnedPageCount >= 1);
            Assert.True(asset.Header.MaxClusterVerts <= 64);
            Assert.True(asset.Header.MaxClusterTris <= 124);

            // Verify every page CRC-32 & bounds
            for (int pi = 0; pi < asset.PageCount; pi++)
            {
                ref readonly var p = ref asset.GetPageDesc(pi);
                Assert.InRange(p.UncompressedBytes, 1u, 65536u);
                Assert.Equal(pi < asset.PinnedPageCount, p.IsPinnedRoot);
                byte[] pageBytes = asset.ReadPage((ushort)pi);
                Assert.Equal((int)p.UncompressedBytes, pageBytes.Length);
            }

            // Build set of (MaterialId, LodLevel, SphereBits, ErrorBits) for parent/child bitwise parity check
            static (byte mat, byte lod, int cx, int cy, int cz, int r, int err) MakeKey(byte mat, byte lod, Vector3 c, float r, float err) =>
                (mat, lod, BitConverter.SingleToInt32Bits(c.X), BitConverter.SingleToInt32Bits(c.Y),
                 BitConverter.SingleToInt32Bits(c.Z), BitConverter.SingleToInt32Bits(r), BitConverter.SingleToInt32Bits(err));

            var selfKeys = new HashSet<(byte, byte, int, int, int, int, int)>();
            int lod0Count = 0;
            int rootCount = 0;

            for (int i = 0; i < asset.ClusterCount; i++)
            {
                ref readonly var c = ref asset.GetCluster(i);
                Assert.InRange(c.VertexCount, (byte)1, (byte)64);
                Assert.InRange(c.TriangleCount, (byte)1, (byte)124);
                Assert.True(c.Error >= 0f && float.IsFinite(c.Error));
                Assert.True(c.ParentError >= c.Error);
                if (c.LodLevel == 0)
                {
                    Assert.Equal(0f, c.Error);
                    lod0Count++;
                }
                if (c.IsRoot)
                {
                    Assert.True(c.PageId < asset.PinnedPageCount);
                    rootCount++;
                }
                selfKeys.Add(MakeKey(c.MaterialId, c.LodLevel, c.SphereCenter, c.SphereRadius, c.Error));
            }

            Assert.Equal((int)asset.Header.RootClusterCount, rootCount);
            Assert.True(lod0Count > 0);

            // Every non-root cluster's (ParentSphere, ParentError) must match a parent cluster's (Sphere, Error) BITWISE
            for (int i = 0; i < asset.ClusterCount; i++)
            {
                ref readonly var c = ref asset.GetCluster(i);
                if (c.IsRoot) continue;
                var parentKey = MakeKey(c.MaterialId, (byte)(c.LodLevel + 1), c.ParentSphereCenter, c.ParentSphereRadius, c.ParentError);
                Assert.True(selfKeys.Contains(parentKey), $"Cluster {i} (lod={c.LodLevel}) parent (Sphere, Error) has no bitwise-matching parent cluster.");
            }

            // Screen-error sweep: 0.01px -> 1e6px
            Vector3 center = (asset.Header.BoundsMin + asset.Header.BoundsMax) * 0.5f;
            float diag = Vector3.Distance(asset.Header.BoundsMin, asset.Header.BoundsMax);
            Vector3 cam = center + new Vector3(0f, diag * 0.15f, diag * 0.45f);
            const float pxPerM = 900f;

            float[] thresholds = { 0.01f, 0.5f, 1.5f, 4.0f, 16.0f, 64.0f, 1e6f };
            var idealCut = new List<int>();
            var residentAllCut = new List<int>();
            var residentPinCut = new List<int>();
            var residentHalfCut = new List<int>();
            var missing = new List<ushort>();

            for (int ti = 0; ti < thresholds.Length; ti++)
            {
                float thr = thresholds[ti];
                asset.SelectScreenErrorCut(cam, pxPerM, thr, idealCut);
                Assert.NotEmpty(idealCut);

                // All-resident SelectResidentCut must match SelectScreenErrorCut identically
                asset.SelectResidentCut(cam, pxPerM, thr, _ => true, residentAllCut, missing);
                Assert.Empty(missing);
                Assert.Equal(idealCut, residentAllCut);

                // Pinned-only SelectResidentCut must emit ONLY pinned root clusters (zero holes)
                asset.SelectResidentCut(cam, pxPerM, thr, pid => pid < asset.PinnedPageCount, residentPinCut, missing);
                Assert.Equal(rootCount, residentPinCut.Count);
                foreach (int ci in residentPinCut)
                {
                    Assert.True(asset.GetCluster(ci).PageId < asset.PinnedPageCount);
                }
                if (thr <= 0.01f && asset.PageCount > asset.PinnedPageCount)
                {
                    Assert.NotEmpty(missing);
                }

                // Partial residency (pinned + even pages): every emitted cluster must be resident, every missing page non-resident
                bool IsHalfResident(ushort pid) => pid < asset.PinnedPageCount || (pid & 1) == 0;
                asset.SelectResidentCut(cam, pxPerM, thr, IsHalfResident, residentHalfCut, missing);
                Assert.NotEmpty(residentHalfCut);
                foreach (int ci in residentHalfCut)
                {
                    Assert.True(IsHalfResident(asset.GetCluster(ci).PageId));
                }
                foreach (ushort mp in missing)
                {
                    Assert.False(IsHalfResident(mp));
                }
            }

            // Very coarse threshold must select exactly the roots
            asset.SelectScreenErrorCut(cam, pxPerM, 1e6f, idealCut);
            Assert.Equal(rootCount, idealCut.Count);
            Assert.All(idealCut, ci => Assert.True(asset.GetCluster(ci).IsRoot));
        }

        [Fact]
        public void RealSionAssets_Rclf_Glb_Rcga_VerifyInvariants_Cracks_Quantization_And_Determinism()
        {
            string repoRoot = FindRepoRoot();
            string? exe = TryFindClodBakeExe(repoRoot);
            if (exe is null)
            {
                // Pure-C# synthetic tests cover CI environments without C++ toolchain.
                return;
            }

            string tmpDir = Path.Combine(Path.GetTempPath(), "rtd_clod_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try
            {
                string rclfSrc = Path.Combine(repoRoot, "assets", "maps", "sion", "valere_tourbillon_cliffs.rclf");
                string glbSrc = Path.Combine(repoRoot, "assets", "kits", "sion", "landmarks", "cathedral", "cathedral_notre_dame.glb");
                string rcgaSrc = Path.Combine(repoRoot, "assets", "maps", "sion", "tiles", "city_7_7.rcga");

                // 1. Bake + SHA-256 determinism on all 3 assets
                string rclfOut1 = Path.Combine(tmpDir, "cliffs_1.clod");
                string rclfOut2 = Path.Combine(tmpDir, "cliffs_2.clod");
                RunClodBake(exe, $"--rclf \"{rclfSrc}\" -o \"{rclfOut1}\" --quiet");
                RunClodBake(exe, $"--rclf \"{rclfSrc}\" -o \"{rclfOut2}\" --quiet");
                Assert.Equal(ComputeFileSha256(rclfOut1), ComputeFileSha256(rclfOut2));

                string glbOut1 = Path.Combine(tmpDir, "cathedral_1.clod");
                string glbOut2 = Path.Combine(tmpDir, "cathedral_2.clod");
                RunClodBake(exe, $"--glb \"{glbSrc}\" -o \"{glbOut1}\" --quiet");
                RunClodBake(exe, $"--glb \"{glbSrc}\" -o \"{glbOut2}\" --quiet");
                Assert.Equal(ComputeFileSha256(glbOut1), ComputeFileSha256(glbOut2));

                string rcgaOut1 = Path.Combine(tmpDir, "city_7_7_1.clod");
                string rcgaOut2 = Path.Combine(tmpDir, "city_7_7_2.clod");
                RunClodBake(exe, $"--rcga \"{rcgaSrc}\" -o \"{rcgaOut1}\" --quiet");
                RunClodBake(exe, $"--rcga \"{rcgaSrc}\" -o \"{rcgaOut2}\" --quiet");
                Assert.Equal(ComputeFileSha256(rcgaOut1), ComputeFileSha256(rcgaOut2));

                var cliffs = ClusterLodAsset.Open(rclfOut1);
                var cathedral = ClusterLodAsset.Open(glbOut1);
                var cityTile = ClusterLodAsset.Open(rcgaOut1);

                AssertAllClodInvariants(cliffs);
                AssertAllClodInvariants(cathedral);
                AssertAllClodInvariants(cityTile);

                // Multi-material preservation on cathedral GLB
                Assert.True(cathedral.Header.MaterialCount > 1, "Expected multi-material landmark GLB.");
                var matIds = new HashSet<byte>();
                for (int i = 0; i < cathedral.ClusterCount; i++) matIds.Add(cathedral.GetCluster(i).MaterialId);
                Assert.Equal(cathedral.Header.MaterialCount, matIds.Count);

                // 2. Zero boundary cracks on mixed-LOD cut of valere_tourbillon_cliffs.rclf
                VerifyZeroBoundaryCracksOnMixedLodCut(cliffs);

                // 3. Round-trip quantization accuracy against source RCLF
                VerifyRclfQuantizationRoundTrip(rclfSrc, cliffs);

                // 4. RCGA Attr0..3 preservation + --skip-bids filtering
                VerifyRcgaAttributesAndSkipBids(exe, rcgaSrc, cityTile, tmpDir);
            }
            finally
            {
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        }

        private static void VerifyZeroBoundaryCracksOnMixedLodCut(ClusterLodAsset cliffs)
        {
            // Place camera right near one corner of the cliff bounds to force a rich mixed-LOD cut
            Vector3 cam = new Vector3(
                cliffs.Header.BoundsMin.X + (cliffs.Header.BoundsMax.X - cliffs.Header.BoundsMin.X) * 0.15f,
                cliffs.Header.BoundsMax.Y + 15f,
                cliffs.Header.BoundsMin.Z + (cliffs.Header.BoundsMax.Z - cliffs.Header.BoundsMin.Z) * 0.2f);

            var cut = new List<int>();
            cliffs.SelectScreenErrorCut(cam, pxPerMeterAtUnitDist: 900f, maxScreenErrorPx: 2.0f, cut);

            var distinctLods = new HashSet<byte>();
            foreach (int ci in cut) distinctLods.Add(cliffs.GetCluster(ci).LodLevel);
            Assert.True(distinctLods.Count >= 3, $"Expected mixed-LOD cut with >=3 LOD levels, got {distinctLods.Count}.");

            // Cache decompressed pages
            var pageCache = new Dictionary<ushort, byte[]>();
            byte[] GetPage(ushort pid)
            {
                if (!pageCache.TryGetValue(pid, out var b))
                {
                    b = cliffs.ReadPage(pid);
                    pageCache[pid] = b;
                }
                return b;
            }

            // Collect directed half-edges (packed quantized posQ -> packed quantized posQ) across the mixed-LOD cut.
            // Also track which LOD levels touch each quantized vertex.
            static ulong PackPosQ(ReadOnlySpan<byte> v16)
            {
                ushort qx = BinaryPrimitives.ReadUInt16LittleEndian(v16.Slice(0, 2));
                ushort qy = BinaryPrimitives.ReadUInt16LittleEndian(v16.Slice(2, 2));
                ushort qz = BinaryPrimitives.ReadUInt16LittleEndian(v16.Slice(4, 2));
                return ((ulong)qx) | ((ulong)qy << 16) | ((ulong)qz << 32);
            }

            // First, find the true exterior boundary vertices of the original LOD 0 mesh (edges without a reverse half-edge)
            var lod0Edges = new Dictionary<(ulong, ulong), int>();
            var vKeys = new ulong[64];
            for (int ci = 0; ci < cliffs.ClusterCount; ci++)
            {
                ref readonly var c = ref cliffs.GetCluster(ci);
                if (c.LodLevel != 0) continue;
                byte[] pg = GetPage(c.PageId);
                cliffs.GetClusterRawSlices(pg, in c, out var rawV, out var rawT);
                for (int vi = 0; vi < c.VertexCount; vi++)
                    vKeys[vi] = PackPosQ(rawV.Slice(vi * 16, 16));

                for (int ti = 0; ti < c.TriangleCount; ti++)
                {
                    ulong a = vKeys[rawT[ti * 3 + 0]];
                    ulong b = vKeys[rawT[ti * 3 + 1]];
                    ulong d = vKeys[rawT[ti * 3 + 2]];
                    if (a == b || b == d || d == a) continue;
                    void AddEdge(ulong u, ulong v)
                    {
                        var k = (u, v);
                        lod0Edges[k] = lod0Edges.TryGetValue(k, out int cnt) ? cnt + 1 : 1;
                    }
                    AddEdge(a, b);
                    AddEdge(b, d);
                    AddEdge(d, a);
                }
            }

            var meshBorderVerts = new HashSet<ulong>();
            foreach (var kv in lod0Edges)
            {
                var rev = (kv.Key.Item2, kv.Key.Item1);
                if (!lod0Edges.TryGetValue(rev, out int revCnt) || revCnt != kv.Value)
                {
                    meshBorderVerts.Add(kv.Key.Item1);
                    meshBorderVerts.Add(kv.Key.Item2);
                }
            }

            // Now collect directed edges + LOD bitmask per vertex in the mixed-LOD cut
            var cutEdges = new Dictionary<(ulong, ulong), int>();
            var vertLodMask = new Dictionary<ulong, uint>();
            foreach (int ci in cut)
            {
                ref readonly var c = ref cliffs.GetCluster(ci);
                byte[] pg = GetPage(c.PageId);
                cliffs.GetClusterRawSlices(pg, in c, out var rawV, out var rawT);
                uint lodBit = 1u << Math.Min((int)c.LodLevel, 31);
                for (int vi = 0; vi < c.VertexCount; vi++)
                {
                    ulong pk = PackPosQ(rawV.Slice(vi * 16, 16));
                    vKeys[vi] = pk;
                    vertLodMask[pk] = vertLodMask.TryGetValue(pk, out uint m) ? (m | lodBit) : lodBit;
                }

                for (int ti = 0; ti < c.TriangleCount; ti++)
                {
                    ulong a = vKeys[rawT[ti * 3 + 0]];
                    ulong b = vKeys[rawT[ti * 3 + 1]];
                    ulong d = vKeys[rawT[ti * 3 + 2]];
                    if (a == b || b == d || d == a) continue;
                    void AddEdge(ulong u, ulong v)
                    {
                        var k = (u, v);
                        cutEdges[k] = cutEdges.TryGetValue(k, out int cnt) ? cnt + 1 : 1;
                    }
                    AddEdge(a, b);
                    AddEdge(b, d);
                    AddEdge(d, a);
                }
            }

            // Count inter-LOD shared vertices (proving mixed-LOD clusters actually meet) and check for interior cracks
            int interLodSharedVerts = 0;
            foreach (var kv in vertLodMask)
            {
                if (BitOperations.PopCount(kv.Value) >= 2) interLodSharedVerts++;
            }
            Assert.True(interLodSharedVerts > 0, "Expected mixed-LOD cut to have shared inter-LOD boundary vertices.");

            int interiorCracks = 0;
            foreach (var kv in cutEdges)
            {
                ulong u = kv.Key.Item1;
                ulong v = kv.Key.Item2;
                if (meshBorderVerts.Contains(u) && meshBorderVerts.Contains(v)) continue;
                if (!cutEdges.TryGetValue((v, u), out int revCnt) || revCnt != kv.Value)
                {
                    interiorCracks++;
                }
            }

            Assert.Equal(0, interiorCracks);
        }

        private static void VerifyRclfQuantizationRoundTrip(string rclfPath, ClusterLodAsset cliffs)
        {
            Assert.True(SionHeroCliffMesh.TryLoad(rclfPath, out var srcMesh) && srcMesh is not null);

            Vector3 span = cliffs.Header.BoundsMax - cliffs.Header.BoundsMin;
            float maxAxisStep = MathF.Max(span.X, MathF.Max(span.Y, span.Z)) / 65535f;
            float maxPosErr = MathF.Sqrt(3f) * (maxAxisStep * 0.5f) + 1e-4f;

            // Map quantized position -> source vertex index for fast spot-check against LOD 0 clusters
            // Check first 50 LOD 0 clusters against exact source vertices
            var srcByPosQ = new Dictionary<(ushort, ushort, ushort), int>(srcMesh.VertexCount);
            for (int i = 0; i < srcMesh.VertexCount; i++)
            {
                Vector3 p = srcMesh.GetPosition(i);
                ushort qx = (ushort)Math.Clamp(MathF.Round((p.X - cliffs.Header.BoundsMin.X) / span.X * 65535f, MidpointRounding.AwayFromZero), 0f, 65535f);
                ushort qy = (ushort)Math.Clamp(MathF.Round((p.Y - cliffs.Header.BoundsMin.Y) / span.Y * 65535f, MidpointRounding.AwayFromZero), 0f, 65535f);
                ushort qz = (ushort)Math.Clamp(MathF.Round((p.Z - cliffs.Header.BoundsMin.Z) / span.Z * 65535f, MidpointRounding.AwayFromZero), 0f, 65535f);
                srcByPosQ.TryAdd((qx, qy, qz), i);
            }

            var vertsBuf = new ClodDecodedVertex[64];
            var trisBuf = new byte[124 * 3];
            int checkedVerts = 0;
            int checkedClusters = 0;
            var pageCache = new Dictionary<ushort, byte[]>();

            for (int ci = 0; ci < cliffs.ClusterCount && checkedClusters < 50; ci++)
            {
                ref readonly var c = ref cliffs.GetCluster(ci);
                if (c.LodLevel != 0) continue;
                if (!pageCache.TryGetValue(c.PageId, out var pg))
                {
                    pg = cliffs.ReadPage(c.PageId);
                    pageCache[c.PageId] = pg;
                }

                cliffs.DecodeCluster(pg, in c, vertsBuf, trisBuf);
                cliffs.GetClusterRawSlices(pg, in c, out var rawV, out _);

                for (int vi = 0; vi < c.VertexCount; vi++)
                {
                    ReadOnlySpan<byte> rv = rawV.Slice(vi * 16, 16);
                    var key = (
                        BinaryPrimitives.ReadUInt16LittleEndian(rv.Slice(0, 2)),
                        BinaryPrimitives.ReadUInt16LittleEndian(rv.Slice(2, 2)),
                        BinaryPrimitives.ReadUInt16LittleEndian(rv.Slice(4, 2)));

                    Assert.True(srcByPosQ.TryGetValue(key, out int srcIdx));
                    Vector3 srcPos = srcMesh.GetPosition(srcIdx);
                    Vector3 srcNrm = Vector3.Normalize(srcMesh.GetNormal(srcIdx));
                    Vector2 srcUv = srcMesh.GetUv(srcIdx);
                    uint srcMask = srcMesh.GetMaskRgba(srcIdx);

                    ref readonly var dv = ref vertsBuf[vi];
                    Assert.True(Vector3.Distance(dv.Position, srcPos) <= maxPosErr);
                    Assert.True(Vector3.Dot(dv.Normal, srcNrm) >= 0.995f);
                    float uvTol = MathF.Max(0.01f, MathF.Max(MathF.Abs(srcUv.X), MathF.Abs(srcUv.Y)) * 0.002f);
                    Assert.True(MathF.Abs(dv.Uv.X - srcUv.X) <= uvTol);
                    Assert.True(MathF.Abs(dv.Uv.Y - srcUv.Y) <= uvTol);
                    Assert.Equal(srcMask, dv.AttrRgba);
                    checkedVerts++;
                }
                checkedClusters++;
            }

            Assert.True(checkedVerts > 500);
        }

        private static void VerifyRcgaAttributesAndSkipBids(string exe, string rcgaSrc, ClusterLodAsset fullTile, string tmpDir)
        {
            var srcTile = SionCityCatalog.LoadRcgaTile(rcgaSrc, 7, 7);
            Assert.True(srcTile.Buildings.Length > 5);

            // Collect valid AttrRgba values from source RCGA render vertices
            var validAttrs = new HashSet<uint>();
            foreach (var bh in srcTile.Buildings)
            {
                for (int z = 0; z < bh.ZoneCount; z++)
                {
                    ref readonly var sl = ref srcTile.Slices[bh.FirstZoneSliceIndex + z];
                    for (int vi = 0; vi < sl.RenderVertCount; vi++)
                    {
                        ref readonly var pv = ref srcTile.Vertices[sl.RenderVertOffset + vi];
                        uint rgba = (uint)(pv.ZoneIndex | (pv.MaterialPaletteId << 8) | (pv.EdgeWearAo << 16) | (pv.BldgLocalSlot << 24));
                        validAttrs.Add(rgba);
                    }
                }
            }

            // Verify every vertex in pinned root page preserves exact [ZoneIndex, MaterialPaletteId, EdgeWearAo, BldgLocalSlot]
            var vertsBuf = new ClodDecodedVertex[64];
            var trisBuf = new byte[124 * 3];
            ReadOnlySpan<byte> pinBytes = fullTile.GetPinnedPageBytes(0);
            ref readonly var rootC = ref fullTile.GetCluster(0);
            fullTile.DecodeCluster(pinBytes, in rootC, vertsBuf, trisBuf);
            for (int vi = 0; vi < rootC.VertexCount; vi++)
            {
                Assert.True(validAttrs.Contains(vertsBuf[vi].AttrRgba),
                    $"RCGA cluster vertex AttrRgba 0x{vertsBuf[vi].AttrRgba:X8} not found in source RCGA tile.");
            }

            // Test --skip-bids omits buildings cleanly
            string skipCsv = string.Join(",", srcTile.Buildings.Take(5).Select(b => b.BuildingId));
            string skippedPath = Path.Combine(tmpDir, "city_7_7_skipped.clod");
            RunClodBake(exe, $"--rcga \"{rcgaSrc}\" --skip-bids {skipCsv} -o \"{skippedPath}\" --quiet");
            var skippedTile = ClusterLodAsset.Open(skippedPath);
            Assert.True(skippedTile.ClusterCount < fullTile.ClusterCount,
                $"Expected --skip-bids to reduce cluster count ({skippedTile.ClusterCount} < {fullTile.ClusterCount}).");
        }

        // ====================================================================
        // 4. Cut-VG4a: GPU evalResidentDagCut + ComputePrefixResidentGroups Equivalence
        // ====================================================================
        private static void RunGpuResidentDagCutMirror(
            ClusterLodAsset asset,
            ReadOnlySpan<bool> pageResident,
            Vector3 camPos,
            float pxPerM,
            float nearM,
            float budgetPx,
            List<int> outClusters,
            uint[] outRequestedGroupMask)
        {
            outClusters.Clear();
            Array.Clear(outRequestedGroupMask);

            uint[] groupResBits = new uint[asset.GroupBitsetWordCount];
            asset.ComputePrefixResidentGroups(pageResident, groupResBits);

            bool GroupCanRefine(uint gIdx)
            {
                if (gIdx == ClusterLodAsset.InvalidGroupIndex || gIdx >= (uint)asset.DagGroupCount)
                {
                    return false;
                }
                return ((groupResBits[gIdx >> 5] >> (int)(gIdx & 31u)) & 1u) != 0u;
            }

            ReadOnlySpan<uint> parentGroups = asset.ClusterParentGroupIndices;
            ReadOnlySpan<uint> ownGroups = asset.ClusterOwnGroupIndices;

            for (int i = 0; i < asset.ClusterCount; i++)
            {
                ref readonly var c = ref asset.GetCluster(i);
                uint parentGroupIdx = parentGroups[i];
                uint ownGroupIdx = ownGroups[i];

                // Exact mirror of clod_cull_phase1.glsl::evalResidentDagCut
                uint res;
                if (!c.IsRoot)
                {
                    if (!GroupCanRefine(parentGroupIdx))
                    {
                        continue;
                    }
                    float parentErr = ClusterLodAsset.ProjectSphereErrorPx(
                        c.ParentSphereCenter, c.ParentSphereRadius, c.ParentError, camPos, pxPerM, nearM);
                    if (parentErr <= budgetPx)
                    {
                        continue;
                    }
                }

                float ownErr = ClusterLodAsset.ProjectSphereErrorPx(
                    c.SphereCenter, c.SphereRadius, c.Error, camPos, pxPerM, nearM);
                bool wantsRefine = (ownErr > budgetPx) && (ownGroupIdx != ClusterLodAsset.InvalidGroupIndex);
                if (!wantsRefine)
                {
                    res = 1u;
                }
                else if (GroupCanRefine(ownGroupIdx))
                {
                    res = 0u;
                }
                else
                {
                    res = 2u;
                }

                if (res != 0u)
                {
                    Assert.True(pageResident[c.PageId], $"GPU evalResidentDagCut emitted cluster {i} on non-resident page {c.PageId}!");
                    outClusters.Add(i);
                    if (res == 2u)
                    {
                        outRequestedGroupMask[ownGroupIdx >> 5] |= 1u << (int)(ownGroupIdx & 31u);
                    }
                }
            }
        }

        private static byte[] BuildSyntheticThreeLevelMultiParentDag()
        {
            var bMin = new Vector3(-20f, 0f, -20f);
            var bMax = new Vector3(20f, 20f, 20f);

            // Minimal 1-triangle payload (64 bytes, 16-byte aligned)
            byte[] tri64 = new byte[64];
            tri64[48] = 0;
            tri64[49] = 1;
            tri64[50] = 2;

            // 7 pages: page 0 pinned (2 roots), pages 1..6 dynamic
            int pageCount = 7;
            byte[][] pageBytes = new byte[pageCount][];
            pageBytes[0] = new byte[128]; // 2 root clusters at offset 0 and 64
            Buffer.BlockCopy(tri64, 0, pageBytes[0], 0, 64);
            Buffer.BlockCopy(tri64, 0, pageBytes[0], 64, 64);
            for (int p = 1; p < pageCount; p++)
            {
                pageBytes[p] = (byte[])tri64.Clone();
            }

            // Branch A (multi-parent DAG join):
            //   c0 (LOD 2, root, page 0, err=10) -> c1 (LOD 1, page 1, err=3) & c2 (LOD 1, page 2, err=3)
            //   {c1, c2} share identical LOD 1 sphere/err -> multi-parent group -> c3 (LOD 0, page 3, err=0) & c4 (LOD 0, page 4, err=0)
            // Branch B (3-level chain for mid-missing / leaf-resident test):
            //   c5 (LOD 2, root, page 0, err=10) -> c6 (LOD 1, page 5, err=3) -> c7 (LOD 0, page 6, err=0)
            var sA2 = new Vector3(-5f, 5f, 0f);
            var sA1 = new Vector3(-5f, 5f, 0f);
            var sB2 = new Vector3(5f, 5f, 0f);
            var sB1 = new Vector3(5f, 5f, 0f);

            var clusters = new (ushort pageId, uint off, byte lod, Vector3 sc, float sr, float err, Vector3 psc, float psr, float perr)[]
            {
                (0,  0u, 2, sA2, 8f, 10f, sA2, 8f, float.PositiveInfinity), // c0: root A
                (1,  0u, 1, sA1, 4f,  3f, sA2, 8f, 10f),                    // c1: mid A0
                (2,  0u, 1, sA1, 4f,  3f, sA2, 8f, 10f),                    // c2: mid A1 (multi-parent join with c1)
                (3,  0u, 0, new Vector3(-6f, 5f, 0f), 2f, 0f, sA1, 4f, 3f), // c3: leaf A0
                (4,  0u, 0, new Vector3(-4f, 5f, 0f), 2f, 0f, sA1, 4f, 3f), // c4: leaf A1
                (0, 64u, 2, sB2, 8f, 10f, sB2, 8f, float.PositiveInfinity), // c5: root B
                (5,  0u, 1, sB1, 4f,  3f, sB2, 8f, 10f),                    // c6: mid B
                (6,  0u, 0, new Vector3(5f, 5f, 0f), 2f, 0f, sB1, 4f, 3f),  // c7: leaf B
            };

            uint pageTableOff = (uint)ClusterLodAsset.HeaderBytes;
            uint clusterTableOff = pageTableOff + (uint)(pageCount * ClusterLodAsset.PageEntryBytes);
            uint dataOff = clusterTableOff + (uint)(clusters.Length * ClusterLodAsset.ClusterEntryBytes);

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);

            // Header (64B exact)
            bw.Write(ClusterLodAsset.Magic);
            bw.Write(ClusterLodAsset.FormatVersion);
            bw.Write(0u); // uncompressed
            bw.Write((uint)clusters.Length);
            bw.Write((uint)pageCount);
            bw.Write(1u); // pinnedPageCount = 1
            bw.Write(65536u);
            bw.Write((ushort)64);
            bw.Write((ushort)124);
            bw.Write(bMin.X); bw.Write(bMin.Y); bw.Write(bMin.Z);
            bw.Write(bMax.X); bw.Write(bMax.Y); bw.Write(bMax.Z);
            bw.Write(2u); // rootClusterCount = 2
            bw.Write((byte)2); // maxLodLevel = 2
            bw.Write((byte)0);
            bw.Write((ushort)1); // materialCount = 1

            // PageTable (pageCount * 32B)
            ulong curOff = dataOff;
            for (int p = 0; p < pageCount; p++)
            {
                byte[] pb = pageBytes[p];
                bw.Write(curOff);
                bw.Write((uint)pb.Length);
                bw.Write((uint)pb.Length);
                bw.Write(0u);
                bw.Write((ushort)(p == 0 ? 2 : 1));
                bw.Write(p == 0 ? ClusterLodAsset.PageFlagPinnedRoot : (ushort)0);
                bw.Write(ClusterLodAsset.ComputeCrc32(pb));
                bw.Write(p == 0 ? 2u : 1u);
                curOff += (ulong)pb.Length;
            }

            // ClusterTable (clusters.Length * 48B)
            foreach (var c in clusters)
            {
                bw.Write(c.sc.X); bw.Write(c.sc.Y); bw.Write(c.sc.Z); bw.Write(c.sr);
                bw.Write(c.err);
                bw.Write(c.perr);
                bw.Write(c.psc.X); bw.Write(c.psc.Y); bw.Write(c.psc.Z); bw.Write(c.psr);
                bw.Write(c.pageId);
                bw.Write((ushort)c.off);
                bw.Write((byte)3);
                bw.Write((byte)1);
                bw.Write(c.lod);
                bw.Write((byte)0);
            }

            for (int p = 0; p < pageCount; p++)
            {
                bw.Write(pageBytes[p]);
            }

            return ms.ToArray();
        }

        [Fact]
        public void GpuEvalResidentDagCut_MatchesSelectResidentCut_OnSyntheticThreeLevelAndMultiParentDag()
        {
            byte[] bytes = BuildSyntheticThreeLevelMultiParentDag();
            using var ms = new MemoryStream(bytes, writable: false);
            ClusterLodAsset asset = ClusterLodAsset.Open(ms, "<synthetic-dag>", retainBytesForPaging: true);

            Assert.Equal(4, asset.DagGroupCount); // rootA->midA, midA->leafA, rootB->midB, midB->leafB

            var camPos = new Vector3(0f, 5f, 12f);
            float pxPerM = 720f;
            float nearM = 0.05f;
            float budgetPx = 1.0f;

            var cpuCut = new List<int>();
            var cpuMissing = new List<ushort>();
            var gpuCut = new List<int>();
            var gpuMissing = new List<ushort>();
            uint[] gpuReqMask = new uint[asset.GroupBitsetWordCount];
            bool[] pageRes = new bool[asset.PageCount];
            pageRes[0] = true; // pinned roots always resident

            // Exhaustively test all 2^6 = 64 partial residency subsets (includes mid-missing/leaf-resident & partial multi-parent joins!)
            for (int mask = 0; mask < 64; mask++)
            {
                for (int p = 1; p < asset.PageCount; p++)
                {
                    pageRes[p] = ((mask >> (p - 1)) & 1) != 0;
                }

                asset.SelectResidentCut(camPos, pxPerM, budgetPx, pid => pageRes[pid], cpuCut, cpuMissing, nearM);
                RunGpuResidentDagCutMirror(asset, pageRes, camPos, pxPerM, nearM, budgetPx, gpuCut, gpuReqMask);
                asset.CollectMissingPagesForRequestedGroups(gpuReqMask, pageRes, gpuMissing);

                cpuCut.Sort();
                gpuCut.Sort();
                Assert.Equal(cpuCut, gpuCut);

                // GPU feedback requests every page needed by SelectResidentCut (and may prefetch
                // children of partially-reachable multi-parent groups one round-trip earlier).
                Assert.All(gpuMissing, p => Assert.False(pageRes[p]));
                var gpuMissingSet = new HashSet<ushort>(gpuMissing);
                foreach (ushort m in cpuMissing)
                {
                    Assert.Contains(m, gpuMissingSet);
                }
            }
        }

        [Fact]
        public void GpuEvalResidentDagCut_MatchesSelectResidentCut_OnBakedValereTourbillonCliffs()
        {
            string repoRoot = FindRepoRoot();
            string clodPath = Path.Combine(repoRoot, "assets", "maps", "sion", "valere_tourbillon_cliffs.clod");
            Assert.True(File.Exists(clodPath), $"Expected baked cliff .clod at '{clodPath}'.");

            ClusterLodAsset cliffs = ClusterLodAsset.Open(clodPath);
            Assert.True(cliffs.DagGroupCount > 100);

            Vector3 center = (cliffs.Header.BoundsMin + cliffs.Header.BoundsMax) * 0.5f;
            var cameras = new[]
            {
                center + new Vector3(0f, 40f, 120f),
                center + new Vector3(-90f, 15f, -60f),
                center + new Vector3(260f, 140f, 220f),
            };

            var rng = new Random(unchecked((int)0xC10D_4A01u));
            var cpuCut = new List<int>(4096);
            var cpuMissing = new List<ushort>(256);
            var gpuCut = new List<int>(4096);
            var gpuMissing = new List<ushort>(256);
            uint[] gpuReqMask = new uint[cliffs.GroupBitsetWordCount];
            bool[] pageRes = new bool[cliffs.PageCount];

            // Pre-identify pages containing LOD 1 vs LOD 0 clusters for forced mid-missing/leaf-resident case
            var lod1Pages = new HashSet<ushort>();
            var lod0Pages = new HashSet<ushort>();
            for (int i = 0; i < cliffs.ClusterCount; i++)
            {
                ref readonly var c = ref cliffs.GetCluster(i);
                if (c.PageId < cliffs.PinnedPageCount) continue;
                if (c.LodLevel == 1) lod1Pages.Add(c.PageId);
                if (c.LodLevel == 0) lod0Pages.Add(c.PageId);
            }

            // 20 subsets: 0 = pinned-only, 1 = forced mid-missing/leaf-resident, 2..19 = random partial residency
            for (int trial = 0; trial < 20; trial++)
            {
                Array.Clear(pageRes);
                for (int p = 0; p < cliffs.PinnedPageCount; p++)
                {
                    pageRes[p] = true;
                }

                if (trial == 1)
                {
                    foreach (ushort p in lod0Pages) pageRes[p] = true;
                    foreach (ushort p in lod1Pages) pageRes[p] = false;
                }
                else if (trial >= 2)
                {
                    double prob = 0.05 + (trial - 2) * 0.05;
                    for (int p = cliffs.PinnedPageCount; p < cliffs.PageCount; p++)
                    {
                        pageRes[p] = rng.NextDouble() < prob;
                    }
                }

                Vector3 camPos = cameras[trial % cameras.Length];
                float budgetPx = (trial % 3 == 0) ? 1.0f : 2.5f;

                cliffs.SelectResidentCut(camPos, 720f, budgetPx, pid => pageRes[pid], cpuCut, cpuMissing, 0.05f);
                RunGpuResidentDagCutMirror(cliffs, pageRes, camPos, 720f, 0.05f, budgetPx, gpuCut, gpuReqMask);
                cliffs.CollectMissingPagesForRequestedGroups(gpuReqMask, pageRes, gpuMissing);

                cpuCut.Sort();
                gpuCut.Sort();
                Assert.True(cpuCut.Count > 0);
                Assert.Equal(cpuCut, gpuCut);

                // GPU feedback requests every page needed by SelectResidentCut (and may prefetch
                // children of partially-reachable multi-parent groups one round-trip earlier).
                Assert.All(gpuMissing, p => Assert.False(pageRes[p]));
                var gpuMissingSet = new HashSet<ushort>(gpuMissing);
                foreach (ushort m in cpuMissing)
                {
                    Assert.Contains(m, gpuMissingSet);
                }
            }
        }

        // ====================================================================
        // 5. Cut-VG4b1: .clod v1 Backward-Compat + .clod v2 (24B) + city_rcga.clod Audit
        // ====================================================================
        [Fact]
        public void ClodV1_BackwardCompat_ValereTourbillonCliffs()
        {
            string repoRoot = FindRepoRoot();
            string clodPath = Path.Combine(repoRoot, "assets", "maps", "sion", "valere_tourbillon_cliffs.clod");
            Assert.True(File.Exists(clodPath), $"Expected baked v1 cliff .clod at '{clodPath}'.");

            var cliffs = ClusterLodAsset.Open(clodPath);
            Assert.Equal(ClusterLodAsset.FormatVersion, cliffs.Header.Version);
            Assert.Equal((byte)ClusterLodAsset.Vertex16Stride, cliffs.Header.VertexStride);
            Assert.True(cliffs.Header.SourceWindingCcw);
            AssertAllClodInvariants(cliffs);

            // Decode pinned root cluster via v1 path
            ReadOnlySpan<byte> pinned = cliffs.GetPinnedPageBytes(0);
            ref readonly var rootC = ref cliffs.GetCluster(0);
            cliffs.GetClusterRawSlices(pinned, in rootC, out var rawV, out var rawT);
            Assert.Equal(rootC.VertexCount * ClusterLodAsset.Vertex16Stride, rawV.Length);
            Assert.Equal(rootC.TriangleCount * 3, rawT.Length);

            var v16 = new ClodDecodedVertex[rootC.VertexCount];
            var tris = new byte[rootC.TriangleCount * 3];
            cliffs.DecodeCluster(pinned, in rootC, v16, tris);

            // Calling DecodeCluster24 on a 16B v1 asset must throw
            var v24 = new ClodDecodedVertex24[rootC.VertexCount];
            Assert.Throws<InvalidOperationException>(() =>
                cliffs.DecodeCluster24(cliffs.GetPinnedPageBytes(0), in cliffs.GetCluster(0), v24, tris));
        }

        private static byte[] BuildSyntheticClodV2(
            byte vertexStride = ClusterLodAsset.Vertex24Stride,
            bool outOfRangeLocalIndex = false)
        {
            var bMin = new Vector3(-100f, 0f, -100f);
            var bMax = new Vector3(100f, 50f, 100f);

            byte[] PackVert24(
                Vector3 pos, Vector3 nrm, Vector2 uv,
                byte zoneIndex, byte palRaw, byte edgeWearAo, byte localSlot,
                uint buildingId, ushort packedRoofRgb555, ushort reserved)
            {
                byte[] b = new byte[24];
                Vector3 span = bMax - bMin;
                ushort qx = (ushort)Math.Clamp(MathF.Round((pos.X - bMin.X) / span.X * 65535f), 0f, 65535f);
                ushort qy = (ushort)Math.Clamp(MathF.Round((pos.Y - bMin.Y) / span.Y * 65535f), 0f, 65535f);
                ushort qz = (ushort)Math.Clamp(MathF.Round((pos.Z - bMin.Z) / span.Z * 65535f), 0f, 65535f);
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0, 2), qx);
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2, 2), qy);
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4, 2), qz);

                Vector3 nn = Vector3.Normalize(nrm);
                float l1 = MathF.Abs(nn.X) + MathF.Abs(nn.Y) + MathF.Abs(nn.Z);
                float ox = nn.X / l1;
                float oy = nn.Y / l1;
                if (nn.Z < 0f)
                {
                    float oldOx = ox;
                    ox = (1f - MathF.Abs(oy)) * (oldOx >= 0f ? 1f : -1f);
                    oy = (1f - MathF.Abs(oldOx)) * (oy >= 0f ? 1f : -1f);
                }
                b[6] = unchecked((byte)(sbyte)Math.Clamp((int)MathF.Round(ox * 127f), -127, 127));
                b[7] = unchecked((byte)(sbyte)Math.Clamp((int)MathF.Round(oy * 127f), -127, 127));

                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(8, 2), BitConverter.HalfToUInt16Bits((Half)uv.X));
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(10, 2), BitConverter.HalfToUInt16Bits((Half)uv.Y));
                b[12] = zoneIndex;
                b[13] = palRaw;
                b[14] = edgeWearAo;
                b[15] = localSlot;
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16, 4), buildingId);
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(20, 2), packedRoofRgb555);
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(22, 2), reserved);
                return b;
            }

            var p0Raw = new List<byte>();
            p0Raw.AddRange(PackVert24(new Vector3(-10f, 5f, -15f), new Vector3(0f, 1f, 0f), new Vector2(0.5f, 1.25f), 7, 143, 213, 3, 12345u, 0xBDEF, 0));
            p0Raw.AddRange(PackVert24(new Vector3(10f, 5f, -15f), new Vector3(0.3f, 0.9f, -0.2f), new Vector2(2.0f, -0.5f), 7, 143, 213, 3, 12345u, 0xBDEF, 0));
            p0Raw.AddRange(PackVert24(new Vector3(0f, 25f, 15f), new Vector3(-0.5f, 0.5f, 0.7f), new Vector2(1.0f, 3.5f), 7, 143, 213, 3, 12345u, 0xBDEF, 0));
            p0Raw.AddRange(new byte[] { 0, 1, outOfRangeLocalIndex ? (byte)3 : (byte)2 });
            while ((p0Raw.Count & 15) != 0) p0Raw.Add(0);

            byte[] p0Arr = p0Raw.ToArray();
            uint p0Crc = ClusterLodAsset.ComputeCrc32(p0Arr);

            ulong dataOff = (ulong)(ClusterLodAsset.HeaderBytes + ClusterLodAsset.PageEntryBytes + ClusterLodAsset.ClusterEntryBytes);

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);

            // Header (64B)
            bw.Write(ClusterLodAsset.Magic);
            bw.Write(ClusterLodAsset.FormatVersion2);
            bw.Write(0u); // uncompressed, CW winding (FlagSourceWindingCcw = 0)
            bw.Write(1u); // ClusterCount
            bw.Write(1u); // PageCount
            bw.Write(1u); // PinnedPageCount
            bw.Write(65536u);
            bw.Write((ushort)64);
            bw.Write((ushort)124);
            bw.Write(bMin.X); bw.Write(bMin.Y); bw.Write(bMin.Z);
            bw.Write(bMax.X); bw.Write(bMax.Y); bw.Write(bMax.Z);
            bw.Write(1u); // RootClusterCount
            bw.Write((byte)0); // MaxLodLevel
            bw.Write(vertexStride); // offset 61: VertexStride
            bw.Write((ushort)1); // MaterialCount

            // PageTable (1 * 32B)
            bw.Write(dataOff);
            bw.Write((uint)p0Arr.Length);
            bw.Write((uint)p0Arr.Length);
            bw.Write(0u);
            bw.Write((ushort)1);
            bw.Write(ClusterLodAsset.PageFlagPinnedRoot);
            bw.Write(p0Crc);
            bw.Write(0u);

            // ClusterTable (1 * 48B)
            bw.Write(0f); bw.Write(10f); bw.Write(0f); bw.Write(30f);
            bw.Write(0f);
            bw.Write(float.PositiveInfinity);
            bw.Write(0f); bw.Write(10f); bw.Write(0f); bw.Write(30f);
            bw.Write((ushort)0);
            bw.Write((ushort)0);
            bw.Write((byte)3);
            bw.Write((byte)1);
            bw.Write((byte)0);
            bw.Write((byte)0);

            bw.Write(p0Arr);
            return ms.ToArray();
        }

        [Fact]
        public void SyntheticClodV2_Vertex24_RoundTrip_And_RejectsInvalidIndicesAndStride()
        {
            byte[] raw = BuildSyntheticClodV2();
            using var ms = new MemoryStream(raw, writable: false);
            var asset = ClusterLodAsset.Open(ms, "synthetic_v2.clod");

            Assert.Equal(ClusterLodAsset.FormatVersion2, asset.Header.Version);
            Assert.Equal((byte)ClusterLodAsset.Vertex24Stride, asset.Header.VertexStride);
            Assert.False(asset.Header.SourceWindingCcw);

            ReadOnlySpan<byte> pinned = asset.GetPinnedPageBytes(0);
            ref readonly var c = ref asset.GetCluster(0);
            asset.GetClusterRawSlices(pinned, in c, out var rawV, out var rawT);
            Assert.Equal(3 * 24, rawV.Length);
            Assert.Equal(3, rawT.Length);

            Span<ClodDecodedVertex24> verts = stackalloc ClodDecodedVertex24[3];
            Span<byte> tris = stackalloc byte[3];
            asset.DecodeCluster24(pinned, in c, verts, tris);

            Assert.InRange(Vector3.Distance(verts[0].Position, new Vector3(-10f, 5f, -15f)), 0f, 0.01f);
            Assert.InRange(Vector3.Distance(verts[1].Position, new Vector3(10f, 5f, -15f)), 0f, 0.01f);
            Assert.InRange(Vector3.Distance(verts[2].Position, new Vector3(0f, 25f, 15f)), 0f, 0.01f);
            Assert.True(Vector3.Dot(verts[0].Normal, Vector3.UnitY) >= 0.995f);
            Assert.InRange(MathF.Abs(verts[0].Uv.X - 0.5f), 0f, 0.005f);
            Assert.InRange(MathF.Abs(verts[0].Uv.Y - 1.25f), 0f, 0.005f);

            for (int i = 0; i < 3; i++)
            {
                Assert.Equal((byte)7, verts[i].ZoneIndex);
                Assert.Equal((byte)143, verts[i].PalRaw);
                Assert.Equal((byte)213, verts[i].EdgeWearAo);
                Assert.Equal((byte)3, verts[i].LocalSlot);
                Assert.Equal(12345u, verts[i].BuildingId);
                Assert.Equal((ushort)0xBDEF, verts[i].PackedRoofRgb555);
                Assert.Equal((ushort)0, verts[i].Reserved);
            }
            Assert.Equal(new byte[] { 0, 1, 2 }, tris.ToArray());

            // Calling v1 DecodeCluster on a 24B asset must throw
            var v16 = new ClodDecodedVertex[3];
            var tBuf = new byte[3];
            Assert.Throws<InvalidOperationException>(() =>
                asset.DecodeCluster(asset.GetPinnedPageBytes(0), in asset.GetCluster(0), v16, tBuf));

            // Bad local index rejected in DecodeCluster24
            var badIdxAsset = ClusterLodAsset.Open(new MemoryStream(BuildSyntheticClodV2(outOfRangeLocalIndex: true)), "bad_idx_v2.clod");
            Assert.Throws<InvalidDataException>(() =>
            {
                var v = new ClodDecodedVertex24[3];
                var t = new byte[3];
                badIdxAsset.DecodeCluster24(badIdxAsset.GetPinnedPageBytes(0), in badIdxAsset.GetCluster(0), v, t);
            });

            // Invalid stride rejected in Open
            Assert.Throws<InvalidDataException>(() =>
                ClusterLodAsset.Open(new MemoryStream(BuildSyntheticClodV2(vertexStride: 20)), "bad_stride_v2.clod"));
        }

        [Fact]
        public void LiveCityRcgaClod_Audit_Invariants_ZeroBleed_ZeroReplacedLandmarks_ZeroKitCoveredWallBays()
        {
            string repoRoot = FindRepoRoot();
            string sionDir = Path.Combine(repoRoot, "assets", "maps", "sion");
            string clodPath = Path.Combine(sionDir, "city_rcga.clod");
            Assert.True(File.Exists(clodPath), $"Expected baked city_rcga.clod at '{clodPath}'.");

            var city = ClusterLodAsset.Open(clodPath);
            Assert.Equal(ClusterLodAsset.Magic, city.Header.Magic);
            Assert.Equal(ClusterLodAsset.FormatVersion3, city.Header.Version);
            Assert.Equal((byte)ClusterLodAsset.Vertex24Stride, city.Header.VertexStride);
            Assert.False(city.Header.SourceWindingCcw);
            Assert.Equal(256, city.TileBounds.Length);
            Assert.InRange(city.PageCount, 1, 65535);
            Assert.InRange(city.PinnedPageCount, 1, 120);
            Assert.True(city.ClusterCount > 1000);
            Assert.True(city.Header.MaxLodLevel >= 2);

            // 0. Per-tile quantization step audit across non-empty tiles
            var nonEmptyQuantSteps = new List<float>(256);
            for (int t = 0; t < city.TileBounds.Length; t++)
            {
                var tb = city.TileBounds[t];
                Vector3 span = tb.BoundsMax - tb.BoundsMin;
                float maxSpan = MathF.Max(span.X, MathF.Max(span.Y, span.Z));
                if (maxSpan > 1e-4f)
                {
                    nonEmptyQuantSteps.Add(maxSpan / 65535f);
                }
            }
            Assert.True(nonEmptyQuantSteps.Count > 100, $"Expected >100 non-empty tiles (got {nonEmptyQuantSteps.Count}).");
            nonEmptyQuantSteps.Sort();
            float maxQuantStepM = nonEmptyQuantSteps[^1];
            float medianQuantStepM = nonEmptyQuantSteps[nonEmptyQuantSteps.Count / 2];
            Assert.True(maxQuantStepM <= 0.0045f, $"Max tile quantization step {maxQuantStepM * 1000f:F3} mm exceeds 4.5 mm.");
            Assert.True(medianQuantStepM <= 0.0033f, $"Median tile quantization step {medianQuantStepM * 1000f:F3} mm exceeds 3.3 mm.");

            // 1. Verify CRC-32 on every page and retain decompressed pages for cluster audit
            var pages = new byte[city.PageCount][];
            for (int pi = 0; pi < city.PageCount; pi++)
            {
                ref readonly var p = ref city.GetPageDesc(pi);
                Assert.InRange(p.UncompressedBytes, 1u, 65536u);
                Assert.Equal(pi < city.PinnedPageCount, p.IsPinnedRoot);
                pages[pi] = city.ReadPage((ushort)pi);
                Assert.Equal((int)p.UncompressedBytes, pages[pi].Length);
            }

            // 2. Verify DAG monotonicity, parent/child bitwise parity, uniform (BuildingId, ZoneIndex, isKit) on EVERY triangle,
            //    0 replaced landmark triangles, 0% glass flips, and collect per-(bid, zone) non-kit LOD 0 triangle counts.
            static (byte mat, byte lod, int cx, int cy, int cz, int r, int err) MakeKey(byte mat, byte lod, Vector3 c, float r, float err) =>
                (mat, lod, BitConverter.SingleToInt32Bits(c.X), BitConverter.SingleToInt32Bits(c.Y),
                 BitConverter.SingleToInt32Bits(c.Z), BitConverter.SingleToInt32Bits(r), BitConverter.SingleToInt32Bits(err));

            var selfKeys = new HashSet<(byte, byte, int, int, int, int, int)>(city.ClusterCount);
            var replacedBids = ExportRcgaClodInputCommand.ResolveReplacedLandmarkBids(sionDir, repoRoot);
            var lod0RcgaTriCountByZone = new Dictionary<(uint Bid, byte Zone), int>();
            var anyLodRcgaZones = new HashSet<(uint Bid, byte Zone)>();
            var vertsBuf = new ClodDecodedVertex24[64];
            var trisBuf = new byte[124 * 3];
            int rootCount = 0;
            long totalLod0RcgaTris = 0;
            long kitTris = 0;
            long glassTris = 0;
            long glassFlipped = 0;

            for (int ci = 0; ci < city.ClusterCount; ci++)
            {
                ref readonly var c = ref city.GetCluster(ci);
                Assert.InRange(c.VertexCount, (byte)1, (byte)64);
                Assert.InRange(c.TriangleCount, (byte)1, (byte)124);
                Assert.True(c.MaterialId < city.TileBounds.Length);
                Assert.True(c.Error >= 0f && float.IsFinite(c.Error));
                Assert.True(c.ParentError >= c.Error);
                if (c.LodLevel == 0) Assert.Equal(0f, c.Error);
                if (c.IsRoot)
                {
                    Assert.True(c.PageId < city.PinnedPageCount);
                    rootCount++;
                }
                selfKeys.Add(MakeKey(c.MaterialId, c.LodLevel, c.SphereCenter, c.SphereRadius, c.Error));

                city.DecodeCluster24(pages[c.PageId], in c, vertsBuf, trisBuf);
                for (int ti = 0; ti < c.TriangleCount; ti++)
                {
                    ref readonly var va = ref vertsBuf[trisBuf[ti * 3 + 0]];
                    ref readonly var vb = ref vertsBuf[trisBuf[ti * 3 + 1]];
                    ref readonly var vc = ref vertsBuf[trisBuf[ti * 3 + 2]];

                    Assert.Equal(va.BuildingId, vb.BuildingId);
                    Assert.Equal(va.BuildingId, vc.BuildingId);
                    Assert.Equal(va.ZoneIndex, vb.ZoneIndex);
                    Assert.Equal(va.ZoneIndex, vc.ZoneIndex);

                    bool kitA = ClodKitVertexAttrs.IsKit(va.Reserved);
                    bool kitB = ClodKitVertexAttrs.IsKit(vb.Reserved);
                    bool kitC = ClodKitVertexAttrs.IsKit(vc.Reserved);
                    Assert.Equal(kitA, kitB);
                    Assert.Equal(kitA, kitC);

                    Assert.False(replacedBids.Contains((int)va.BuildingId),
                        $"Found replaced landmark BuildingId {va.BuildingId} in city_rcga.clod cluster {ci} (LOD {c.LodLevel}).");

                    if (kitA)
                    {
                        kitTris++;
                        byte slotA = ClodKitVertexAttrs.GetKitSlot(va.PalRaw);
                        byte slotB = ClodKitVertexAttrs.GetKitSlot(vb.PalRaw);
                        byte slotC = ClodKitVertexAttrs.GetKitSlot(vc.PalRaw);
                        Assert.True(slotA == slotB && slotA == slotC,
                            $"Mixed kitSlot ({slotA},{slotB},{slotC}) in city_rcga.clod cluster {ci} LOD {c.LodLevel}.");

                        bool glassA = ClodKitVertexAttrs.IsKitWindowGlass(va.PalRaw, va.Reserved);
                        bool glassB = ClodKitVertexAttrs.IsKitWindowGlass(vb.PalRaw, vb.Reserved);
                        bool glassC = ClodKitVertexAttrs.IsKitWindowGlass(vc.PalRaw, vc.Reserved);
                        Assert.Equal(glassA, glassB);
                        Assert.Equal(glassA, glassC);
                        if (glassA)
                        {
                            glassTris++;
                            Vector3 faceN = Vector3.Cross(vc.Position - va.Position, vb.Position - va.Position);
                            float faceLen = faceN.Length();
                            Vector3 avgN = va.Normal + vb.Normal + vc.Normal;
                            if (faceLen > 1e-6f && Vector3.Dot(faceN, avgN) <= 0f)
                            {
                                glassFlipped++;
                            }
                        }
                    }
                    else
                    {
                        var key = (va.BuildingId, va.ZoneIndex);
                        anyLodRcgaZones.Add(key);
                        if (c.LodLevel == 0)
                        {
                            totalLod0RcgaTris++;
                            lod0RcgaTriCountByZone[key] = lod0RcgaTriCountByZone.TryGetValue(key, out int prev) ? prev + 1 : 1;
                        }
                    }
                }
            }

            Assert.Equal((int)city.Header.RootClusterCount, rootCount);
            Assert.True(kitTris > 100_000, $"Expected >100k kit facade tris in city_rcga.clod v3 (got {kitTris}).");
            Assert.True(glassTris > 10_000, $"Expected >10k kit glass tris in city_rcga.clod v3 (got {glassTris}).");
            Assert.Equal(0L, glassFlipped);

            for (int ci = 0; ci < city.ClusterCount; ci++)
            {
                ref readonly var c = ref city.GetCluster(ci);
                if (c.IsRoot) continue;
                var parentKey = MakeKey(c.MaterialId, (byte)(c.LodLevel + 1), c.ParentSphereCenter, c.ParentSphereRadius, c.ParentError);
                Assert.True(selfKeys.Contains(parentKey), $"city_rcga.clod cluster {ci} (lod={c.LodLevel}) parent has no bitwise-matching parent cluster.");
            }

            // 3. Cross-check non-kit RCGA geometry against SionCityCatalog + BuildRcgaTile single authority:
            //    - 0 kit-covered WallBay triangles with isKit==false (exact per-(BuildingId, ZoneIndex) LOD 0 non-kit match,
            //      and 0 non-kit triangles at ANY LOD for every fully kit-covered WallBay zone).
            var catalog = SionCityCatalog.Load(sionDir);
            var expectedUnmaskedTrisByZone = new Dictionary<(uint Bid, byte Zone), int>();
            long totalExpectedTris = 0;
            int fullyCoveredWallBayZones = 0;

            for (int tz = 0; tz < 16; tz++)
            {
                for (int tx = 0; tx < 16; tx++)
                {
                    if (!catalog.TryGetTileGeometry(tx, tz, out var tile) || tile is null) continue;
                    var staged = SionTileMeshStaging.BuildRcgaTile(catalog, tx, tz, replacedBids);
                    if (staged.IsEmpty) continue;

                    var unpacked = tile.GetOrBuildUnpackedRenderTile();
                    var coveredSegments = SionTileMeshStaging.ComputeKitCoveredSegments(catalog, tile);

                    for (int bi = 0; bi < tile.Buildings.Length; bi++)
                    {
                        ref readonly var bh = ref tile.Buildings[bi];
                        int cursor = unpacked.BldgIdxOffsets[bi];
                        for (int z = 0; z < bh.ZoneCount; z++)
                        {
                            int iCnt = tile.Slices[bh.FirstZoneSliceIndex + z].RenderIndexCount;
                            int unmaskedInZone = 0;
                            for (int i = 0; i + 2 < iCnt; i += 3)
                            {
                                int a = staged.BaseIndices[cursor + i + 0];
                                int b = staged.BaseIndices[cursor + i + 1];
                                int d = staged.BaseIndices[cursor + i + 2];
                                if (a != b && b != d && d != a)
                                {
                                    unmaskedInZone++;
                                }
                            }

                            var key = ((uint)bh.BuildingId, (byte)z);
                            if (unmaskedInZone > 0)
                            {
                                expectedUnmaskedTrisByZone[key] = expectedUnmaskedTrisByZone.TryGetValue(key, out int prev) ? prev + unmaskedInZone : unmaskedInZone;
                                totalExpectedTris += unmaskedInZone;
                            }
                            else if (iCnt > 0 && !replacedBids.Contains(bh.BuildingId) &&
                                     catalog.TryGetConstructiveZoneData(bh.BuildingId, z, out var zData) &&
                                     zData.Segments.Length > 0)
                            {
                                bool hasCoveredSeg = false;
                                for (int si = 0; si < zData.Segments.Length; si++)
                                {
                                    if (coveredSegments.Contains(SionTileMeshStaging.PackCoveredSegmentKey(bh.BuildingId, (byte)z, (ushort)si)))
                                    {
                                        hasCoveredSeg = true;
                                        break;
                                    }
                                }
                                if (hasCoveredSeg)
                                {
                                    fullyCoveredWallBayZones++;
                                    Assert.False(anyLodRcgaZones.Contains(key),
                                        $"Fully kit-covered WallBay zone (bid={bh.BuildingId}, zone={z}) leaked non-kit RCGA tris into city_rcga.clod.");
                                }
                            }

                            cursor += iCnt;
                        }
                    }
                }
            }

            Assert.True(fullyCoveredWallBayZones > 0, "Expected at least one fully kit-covered WallBay zone in Sion.");
            Assert.Equal(totalExpectedTris, totalLod0RcgaTris);
            Assert.Equal(expectedUnmaskedTrisByZone.Count, lod0RcgaTriCountByZone.Count);
            foreach (var kv in expectedUnmaskedTrisByZone)
            {
                Assert.True(lod0RcgaTriCountByZone.TryGetValue(kv.Key, out int actual),
                    $"Missing non-kit (bid={kv.Key.Bid}, zone={kv.Key.Zone}) at LOD 0 in city_rcga.clod.");
                Assert.Equal(kv.Value, actual);
            }
        }

        [Fact]
        public void FrustumCulledSelectResidentCut_ConvergesForegroundCityRcgaTo100PercentLod0WithinSharedAtlasBudget()
        {
            string repoRoot = FindRepoRoot();
            string sionDir = Path.Combine(repoRoot, "assets", "maps", "sion");
            var cliffs = ClusterLodAsset.Open(Path.Combine(sionDir, "valere_tourbillon_cliffs.clod"));
            var city = ClusterLodAsset.Open(Path.Combine(sionDir, "city_rcga.clod"));

            const int maxAtlasSlots = 1024;
            int pinnedCount = cliffs.PinnedPageCount + city.PinnedPageCount;
            Assert.True(pinnedCount < maxAtlasSlots);

            // Simulate the shared 1,024-slot LRU cache (Stream 0 = cliffs, Stream 1 = city)
            var slotStream = new int[maxAtlasSlots];
            var slotPage = new ushort[maxAtlasSlots];
            var slotOccupied = new bool[maxAtlasSlots];
            var slotPinned = new bool[maxAtlasSlots];
            var slotLastUsed = new ulong[maxAtlasSlots];

            var streams = new[] { cliffs, city };
            var pageResident = new[] { new bool[cliffs.PageCount], new bool[city.PageCount] };
            var pageToSlot = new[] { new int[cliffs.PageCount], new int[city.PageCount] };
            Array.Fill(pageToSlot[0], -1);
            Array.Fill(pageToSlot[1], -1);

            int nextSlot = 0;
            for (int si = 0; si < streams.Length; si++)
            {
                for (int p = 0; p < streams[si].PinnedPageCount; p++)
                {
                    slotStream[nextSlot] = si;
                    slotPage[nextSlot] = (ushort)p;
                    slotOccupied[nextSlot] = true;
                    slotPinned[nextSlot] = true;
                    pageResident[si][p] = true;
                    pageToSlot[si][p] = nextSlot;
                    nextSlot++;
                }
            }

            static Vector4[] BuildFrustumPlanes(Vector3 camPos, Vector3 lookAt, float fovDeg, float aspect, float nearM, float farM)
            {
                Vector3 fwd = Vector3.Normalize(lookAt - camPos);
                Vector3 right = Vector3.Normalize(Vector3.Cross(fwd, Vector3.UnitY));
                Vector3 up = Vector3.Normalize(Vector3.Cross(right, fwd));

                float halfV = MathF.Tan(fovDeg * 0.5f * MathF.PI / 180f);
                float halfH = halfV * aspect;

                static Vector4 MakePlane(Vector3 n, Vector3 pt)
                {
                    n = Vector3.Normalize(n);
                    return new Vector4(n, -Vector3.Dot(n, pt));
                }

                // Inward-facing planes: dot(n, x) + d >= 0 inside frustum
                Vector3 nearCenter = camPos + fwd * nearM;
                Vector3 farCenter = camPos + fwd * farM;
                return new[]
                {
                    MakePlane(fwd, nearCenter),                                 // Near
                    MakePlane(-fwd, farCenter),                                 // Far
                    MakePlane(Vector3.Cross(up, fwd + right * halfH), camPos),  // Right
                    MakePlane(Vector3.Cross(fwd - right * halfH, up), camPos),  // Left
                    MakePlane(Vector3.Cross(fwd + up * halfV, right), camPos),  // Top
                    MakePlane(Vector3.Cross(right, fwd - up * halfV), camPos),  // Bottom
                };
            }

            ulong frameIndex = 0;
            float fovDeg = 65f;
            float pxPerM = (720f * 0.5f) / MathF.Tan(fovDeg * 0.5f * MathF.PI / 180f);

            (string Name, Vector3 CamPos, Vector3 LookAt)[] poses =
            {
                ("oldtown_overview", new Vector3(-210f, 82f, -165f), new Vector3(-273f, 55f, -243f)),
                ("gare_cff", new Vector3(-152f, 42f, 440f), new Vector3(-240f, 12f, 524f)),
            };

            var cutClusters = new List<int>(4096);
            var prefixPages = new List<ushort>(1024);

            foreach (var pose in poses)
            {
                Vector4[] frustum = BuildFrustumPlanes(pose.CamPos, pose.LookAt, fovDeg, 1280f / 720f, 0.05f, 4000f);

                float[] distanceRings = { 160f, 450f, float.PositiveInfinity };
                foreach (float maxDistM in distanceRings)
                {
                    for (int iter = 0; iter < 12; iter++)
                    {
                        frameIndex++;
                        var missingByStream = new List<ushort>[streams.Length];
                        int totalMissing = 0;

                        for (int si = 0; si < streams.Length; si++)
                        {
                            missingByStream[si] = new List<ushort>(128);
                            bool[] res = pageResident[si];
                            streams[si].SelectResidentCut(
                                pose.CamPos, pxPerM, 1.0f,
                                pid => res[pid],
                                cutClusters, missingByStream[si],
                                nearPlaneM: 0.05f, frustumPlanes: frustum, outRequiredPrefixPages: prefixPages, maxRefineDistM: maxDistM);

                            for (int i = 0; i < prefixPages.Count; i++)
                            {
                                int s = pageToSlot[si][prefixPages[i]];
                                if (s >= 0) slotLastUsed[s] = frameIndex;
                            }
                            totalMissing += missingByStream[si].Count;
                        }

                        if (totalMissing == 0) break;

                        bool uploaded = false;
                        for (int si = 0; si < streams.Length; si++)
                        {
                            foreach (ushort pid in missingByStream[si])
                            {
                                if (pageResident[si][pid]) continue;

                                int targetSlot = -1;
                                for (int s = 0; s < maxAtlasSlots; s++)
                                {
                                    if (!slotOccupied[s]) { targetSlot = s; break; }
                                }
                                if (targetSlot < 0)
                                {
                                    ulong bestFrame = ulong.MaxValue;
                                    for (int s = 0; s < maxAtlasSlots; s++)
                                    {
                                        if (slotPinned[s] || slotLastUsed[s] >= frameIndex) continue;
                                        if (slotLastUsed[s] < bestFrame)
                                        {
                                            bestFrame = slotLastUsed[s];
                                            targetSlot = s;
                                        }
                                    }
                                }
                                if (targetSlot < 0) break;

                                if (slotOccupied[targetSlot])
                                {
                                    int evS = slotStream[targetSlot];
                                    ushort evP = slotPage[targetSlot];
                                    pageResident[evS][evP] = false;
                                    pageToSlot[evS][evP] = -1;
                                }

                                slotStream[targetSlot] = si;
                                slotPage[targetSlot] = pid;
                                slotOccupied[targetSlot] = true;
                                slotPinned[targetSlot] = false;
                                slotLastUsed[targetSlot] = frameIndex;
                                pageResident[si][pid] = true;
                                pageToSlot[si][pid] = targetSlot;
                                uploaded = true;
                            }
                        }

                        if (!uploaded) break;
                    }
                }

                // Verify EVERY frustum-visible foreground city_rcga cluster within 120m reached LOD 0!
                var finalMissing = new List<ushort>();
                city.SelectResidentCut(
                    pose.CamPos, pxPerM, 1.0f,
                    pid => pageResident[1][pid],
                    cutClusters, finalMissing,
                    nearPlaneM: 0.05f, frustumPlanes: frustum);

                int fgTotal = 0;
                int fgLod0 = 0;
                for (int i = 0; i < cutClusters.Count; i++)
                {
                    ref readonly var c = ref city.GetCluster(cutClusters[i]);
                    if (!ClusterLodAsset.IsSphereInFrustum(c.SphereCenter, c.SphereRadius, frustum))
                    {
                        continue;
                    }
                    float dist = Vector3.Distance(pose.CamPos, c.SphereCenter) - c.SphereRadius;
                    if (dist <= 120f)
                    {
                        fgTotal++;
                        if (c.LodLevel == 0) fgLod0++;
                    }
                }

                Assert.True(fgTotal > 0, $"Expected foreground city_rcga clusters within 120m for {pose.Name}.");
                int resCliffs = 0, resCity = 0;
                for (int p = 0; p < pageResident[0].Length; p++) if (pageResident[0][p]) resCliffs++;
                for (int p = 0; p < pageResident[1].Length; p++) if (pageResident[1][p]) resCity++;
                Assert.True(fgTotal == fgLod0,
                    $"{pose.Name}: fgLod0={fgLod0}/{fgTotal}, resCliffs={resCliffs}/{cliffs.PageCount}, resCity={resCity}/{city.PageCount}, finalMissing={finalMissing.Count}");
            }
        }

        [Fact]
        public void CityKitClod_All45ArchetypesDecodeWithValidSlicesKitSlotsEdgeAoAndSubMmQuantization()
        {
            string repoRoot = FindRepoRoot();
            string sionDir = Path.Combine(repoRoot, "assets", "maps", "sion");
            string clodPath = Path.Combine(sionDir, "city_kit.clod");
            string metaPath = Path.Combine(sionDir, "city_kit_meta.json");
            Assert.True(File.Exists(clodPath), $"Expected baked city_kit.clod at '{clodPath}'.");
            Assert.True(File.Exists(metaPath), $"Expected baked city_kit_meta.json at '{metaPath}'.");

            var asset = ClusterLodAsset.Open(clodPath);
            Assert.Equal(ClusterLodAsset.Magic, asset.Header.Magic);
            Assert.Equal(ClusterLodAsset.FormatVersion, asset.Header.Version);
            Assert.Equal((byte)ClusterLodAsset.Vertex16Stride, asset.Header.VertexStride);
            Assert.True(asset.Header.SourceWindingCcw);
            Assert.True(asset.PageCount < 1536, $"Expected city_kit.clod PageCount ({asset.PageCount}) well under 1536 ClusterPageCache slots.");
            AssertAllClodInvariants(asset);

            Vector3 span = asset.Header.BoundsMax - asset.Header.BoundsMin;
            Vector3 quantStep = span / 65535f;
            float maxQuantStepM = MathF.Max(quantStep.X, MathF.Max(quantStep.Y, quantStep.Z));
            Assert.True(maxQuantStepM < 0.001f, $"Expected sub-mm quantization step, got {maxQuantStepM * 1000f:F4} mm.");

            // Enumerate the 45 unique Brokkr kit GLBs matching SionKitCatalog (core + optional, deduplicating ModernCommercial WallSolid)
            var expectedRelPaths = new List<string>(45);
            var seenRelPaths = new HashSet<string>(StringComparer.Ordinal);
            for (int k = 0; k < SionKitCatalog.KitCount; k++)
            {
                var kit = (SionKitId)k;
                for (int r = 0; r < SionKitCatalog.RoleCount; r++)
                {
                    string rel = SionKitCatalog.GetRelativeGlbPath(kit, (SionKitPieceRole)r);
                    if (seenRelPaths.Add(rel))
                    {
                        expectedRelPaths.Add(rel);
                    }
                }
            }
            for (int i = 0; i < SionKitCatalog.OptionalPieces.Count; i++)
            {
                string rel = SionKitCatalog.OptionalPieces[i].RelativeGlbPath;
                Assert.True(seenRelPaths.Add(rel), $"Duplicate optional kit path '{rel}'.");
                expectedRelPaths.Add(rel);
            }
            Assert.Equal(45, expectedRelPaths.Count);

            var validPaletteIds = new HashSet<byte>();
            foreach (string semName in new[]
            {
                "wall_primary", "shutter_primary", "awning_primary",
                "stone_trim", "plinth_stone", "concrete_slab", "window_glass",
                "frame_light", "metal_dark", "metal_galv", "interior_plaster",
                "hazard_yellow", "rubber_black",
            })
            {
                byte pid = SionKitCatalog.ResolveSemanticMaterialPaletteId(semName);
                Assert.InRange(pid, (byte)0, (byte)31);
                validPaletteIds.Add(pid);
            }

            var pages = new byte[asset.PageCount][];
            for (int pi = 0; pi < asset.PageCount; pi++)
            {
                pages[pi] = asset.ReadPage((ushort)pi);
            }

            using var metaDoc = JsonDocument.Parse(File.ReadAllText(metaPath));
            var archetypesEl = metaDoc.RootElement.GetProperty("archetypes");
            Assert.Equal(45, archetypesEl.GetArrayLength());

            var vertsBuf = new ClodDecodedVertex[64];
            var trisBuf = new byte[124 * 3];
            int totalSliceClusters = 0;
            float worstNearestErrM = 0f;

            for (int archIdx = 0; archIdx < 45; archIdx++)
            {
                JsonElement archEl = archetypesEl[archIdx];
                Assert.Equal(archIdx, archEl.GetProperty("archetypeIdx").GetInt32());
                string relGlbPath = archEl.GetProperty("relativeGlbPath").GetString() ?? string.Empty;
                Assert.Equal(expectedRelPaths[archIdx], relGlbPath);

                int lod0TrisMeta = archEl.GetProperty("lod0Tris").GetInt32();
                int rootOffset = archEl.GetProperty("rootOffset").GetInt32();
                int rootCount = archEl.GetProperty("rootCount").GetInt32();
                int clusterOffset = archEl.GetProperty("clusterOffset").GetInt32();
                int clusterCount = archEl.GetProperty("clusterCount").GetInt32();
                Assert.False(archEl.TryGetProperty("horizonClusterIdx", out _),
                    $"Archetype {archIdx} ({relGlbPath}) should not emit synthetic horizonClusterIdx.");
                Assert.False(archEl.TryGetProperty("horizonTriCount", out _),
                    $"Archetype {archIdx} ({relGlbPath}) should not emit synthetic horizonTriCount.");

                Assert.True(rootCount >= 1, $"Archetype {archIdx} ({relGlbPath}) expected >=1 root, got {rootCount}.");
                Assert.InRange(rootOffset, 0, (int)asset.Header.RootClusterCount - 1);
                Assert.True(rootOffset + rootCount <= (int)asset.Header.RootClusterCount);
                if (clusterCount > 0)
                {
                    Assert.InRange(clusterOffset, (int)asset.Header.RootClusterCount, asset.ClusterCount - 1);
                    Assert.True(clusterOffset + clusterCount <= asset.ClusterCount);
                }

                var lod0Positions = new List<Vector3>(lod0TrisMeta * 2);

                void InspectSlice(int offset, int count, bool expectRoot)
                {
                    for (int ci = offset; ci < offset + count; ci++)
                    {
                        ref readonly var c = ref asset.GetCluster(ci);
                        Assert.Equal(expectRoot, c.IsRoot);
                        Assert.Equal((byte)archIdx, c.MaterialId);
                        asset.DecodeCluster(pages[c.PageId], in c, vertsBuf, trisBuf);
                        for (int vi = 0; vi < c.VertexCount; vi++)
                        {
                            ref readonly var v = ref vertsBuf[vi];
                            Assert.Contains(v.Attr0, validPaletteIds);
                            Assert.InRange(v.Attr1, (byte)63, (byte)255);
                            if (c.LodLevel == 0)
                            {
                                lod0Positions.Add(v.Position);
                            }
                        }
                    }
                }

                InspectSlice(rootOffset, rootCount, expectRoot: true);
                InspectSlice(clusterOffset, clusterCount, expectRoot: false);
                totalSliceClusters += rootCount + clusterCount;

                Assert.NotEmpty(lod0Positions);
                string fullGlbPath = Path.Combine(repoRoot, relGlbPath.Replace('/', Path.DirectorySeparatorChar));
                DecodedKitMesh decodedGlb = SionKitGlbDecoder.DecodeFile(fullGlbPath);
                Assert.False(decodedGlb.IsEmpty, $"SionKitGlbDecoder returned empty mesh for '{fullGlbPath}'.");
                Assert.Equal(decodedGlb.CwIndices.Length / 3, lod0TrisMeta);

                foreach (Vector3 p in lod0Positions)
                {
                    float bestD2 = float.PositiveInfinity;
                    for (int gi = 0; gi < decodedGlb.Positions.Length; gi++)
                    {
                        float d2 = Vector3.DistanceSquared(p, decodedGlb.Positions[gi]);
                        if (d2 < bestD2) bestD2 = d2;
                    }
                    float bestD = MathF.Sqrt(bestD2);
                    if (bestD > worstNearestErrM) worstNearestErrM = bestD;
                    Assert.True(bestD < 0.001f,
                        $"Archetype {archIdx} ({relGlbPath}) LOD0 vertex error {bestD * 1000f:F4} mm >= 1 mm.");
                }
            }

            Assert.Equal(asset.ClusterCount, totalSliceClusters);
            Assert.True(worstNearestErrM < 0.001f);
        }

        [Fact]
        public void BuildCityKitBatch_DeterministicAndDecompSiblingHiding()
        {
            SionMapData sion = SionMapLoader.Load();
            SionCityCatalog catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);

            var batchA = SionTileMeshStaging.BuildCityKitBatch(catalog);
            var batchB = SionTileMeshStaging.BuildCityKitBatch(catalog);

            Assert.Equal(304_754, batchA.Bays.Length);
            Assert.Equal(batchA.Bays.Length, batchB.Bays.Length);
            Assert.Equal(batchA.NonEmptyTileCount, batchB.NonEmptyTileCount);
            Assert.True(batchA.NonEmptyTileCount > 200);

            // Spot-check deterministic ordering across full array
            for (int i = 0; i < batchA.Bays.Length; i += 97)
            {
                Assert.Equal(batchA.Bays[i], batchB.Bays[i]);
            }

            // Pick a kit-eligible building with a multi-bay exterior wall segment so breaching 1 cell
            // hides the breached bay(s) while keeping surviving intact sibling bays in the same zone alive.
            ushort targetBid = 0;
            byte targetZone = 0;
            byte targetSeg = 0;
            int zoneBayCount = 0;
            for (int bi = 0; bi < catalog.Buildings.Count && zoneBayCount == 0; bi++)
            {
                ushort bid = (ushort)bi;
                int start = batchA.BuildingBayStart[bid];
                int count = batchA.BuildingBayCount[bid];
                if (start < 0 || count < 8)
                {
                    continue;
                }
                var bm = catalog.Buildings[bid];
                for (byte z = 0; z < bm.ZoneCount; z++)
                {
                    if (!catalog.TryGetConstructiveZoneData(bid, z, out var zData) || zData.Segments.Length == 0)
                    {
                        continue;
                    }
                    int zBays = 0;
                    for (int k = 0; k < count; k++)
                    {
                        if (batchA.Bays[start + k].ZoneIndex == z) zBays++;
                    }
                    if (zBays < 6)
                    {
                        continue;
                    }
                    for (byte si = 0; si < zData.Segments.Length; si++)
                    {
                        ref readonly var seg = ref zData.Segments[si];
                        if ((seg.UMax - seg.UMin) >= 7.5f && (seg.YTop - seg.YBot) >= 2.5f)
                        {
                            targetBid = bid;
                            targetZone = z;
                            targetSeg = si;
                            zoneBayCount = zBays;
                            break;
                        }
                    }
                    if (zoneBayCount > 0) break;
                }
            }
            Assert.True(zoneBayCount >= 6, "Expected a Sion kit-eligible building with a multi-bay exterior wall zone.");

            var destruction = new SionCityDestructionState(catalog);
            var cellKey = new WallCellKey(targetBid, targetZone, targetSeg, 0, 0);
            Assert.True(destruction.ApplyWallCellMissingMask(in cellKey, 0xFFFF_FFFF_FFFF_FFFFUL, 0xFFFF_FFFF_FFFF_FFFFUL));
            Assert.True(destruction.HasZoneDecomposedCells(targetBid, targetZone));

            var hidden = new List<int>();
            SionTileMeshStaging.ComputeDecomposedHiddenBayIndices(
                catalog, batchA, destruction, terrain: null, targetBid, hidden);

            Assert.True(hidden.Count > 0, $"Expected breached cell on bldg={targetBid} zone={targetZone} to hide >=1 bay.");
            Assert.True(hidden.Count < zoneBayCount,
                $"Expected surviving intact sibling bays in decomposed zone {targetZone} to remain alive (hidden={hidden.Count}, zoneBays={zoneBayCount}).");
        }

        [Fact]
        public void ClientGlslShaders_LoadViaEmbeddedComputeShaderLoader_NotRawFileAccess()
        {
            string repoRoot = FindRepoRoot();
            string clientDir = Path.Combine(repoRoot, "client");
            string csprojPath = Path.Combine(clientDir, "RustToDust.Client.csproj");
            Assert.True(File.Exists(csprojPath), $"Missing client csproj at '{csprojPath}'.");

            // 1. Verify RustToDust.Client.csproj embeds **/*.glsl with LogicalName matching ComputeShaderLoader.LoadGlslSource
            XDocument doc = XDocument.Load(csprojPath);
            var embeddedGlsl = doc.Descendants("EmbeddedResource")
                .Where(e =>
                {
                    string inc = (string?)e.Attribute("Include") ?? string.Empty;
                    string normInc = inc.Replace('\\', '/');
                    return string.Equals(normInc, "**/*.glsl", StringComparison.OrdinalIgnoreCase);
                })
                .ToList();
            Assert.NotEmpty(embeddedGlsl);

            XElement glslItem = embeddedGlsl[0];
            string logicalName = (string?)glslItem.Attribute("LogicalName") ?? string.Empty;
            Assert.Equal("%(RecursiveDir)%(Filename)%(Extension)", logicalName);

            string excludeAttr = ((string?)glslItem.Attribute("Exclude") ?? string.Empty).Replace('\\', '/');
            Assert.DoesNotContain("shaders", excludeAttr, StringComparison.OrdinalIgnoreCase);

            string[] requiredShaders =
            {
                "shaders/clod_cull_phase1.glsl",
                "shaders/clod_cull_phase2.glsl",
                "shaders/clod_disocclusion_vert.glsl",
                "shaders/clod_disocclusion_frag.glsl",
                "shaders/clod_rcga_disocc_vert.glsl",
                "shaders/clod_rcga_disocc_frag.glsl",
                "shaders/clod_kit_cull_instances.glsl",
                "shaders/clod_kit_cull_clusters.glsl",
                "shaders/clod_foliage_cull_instances.glsl",
                "shaders/clod_foliage_cull_clusters.glsl",
                "shaders/clod_hiz_downsample.glsl",
                "shaders/clod_rigid_cull_instances.glsl",
                "shaders/clod_rigid_cull_clusters.glsl",
            };
            foreach (string relShader in requiredShaders)
            {
                string fullShaderPath = Path.Combine(clientDir, relShader.Replace('/', Path.DirectorySeparatorChar));
                Assert.True(File.Exists(fullShaderPath), $"Required embedded GLSL shader missing: '{fullShaderPath}'.");
            }

            // 2. Verify zero client/*.cs files outside ComputeShaderLoader.cs call FileAccess.Open / GetFileAsString on .glsl shaders
            static bool IsIgnoredBuildDir(string path, string root)
            {
                string rel = Path.GetRelativePath(root, path);
                string[] parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return parts.Any(p =>
                    string.Equals(p, "obj", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(p, "bin", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(p, ".godot", StringComparison.OrdinalIgnoreCase));
            }

            var offenders = new List<string>();
            foreach (string csFile in Directory.EnumerateFiles(clientDir, "*.cs", SearchOption.AllDirectories))
            {
                if (IsIgnoredBuildDir(csFile, clientDir))
                {
                    continue;
                }
                string rel = Path.GetRelativePath(clientDir, csFile).Replace('\\', '/');
                if (string.Equals(rel, "ComputeShaderLoader.cs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                string text = File.ReadAllText(csFile);
                if (!text.Contains(".glsl", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (text.Contains("FileAccess.Open", StringComparison.Ordinal) ||
                    text.Contains("GetFileAsString", StringComparison.Ordinal))
                {
                    offenders.Add(rel);
                }
            }
            Assert.Empty(offenders);
        }

        private static byte[] BuildSyntheticClodV3(
            ushort materialCount = 4,
            byte vertexStride = ClusterLodAsset.Vertex24Stride,
            byte cluster0TileIdx = 1,
            byte cluster1TileIdx = 3,
            bool badTablesOffset = false,
            bool nonFiniteTileBounds = false,
            bool invertedTileBounds = false)
        {
            var tileBounds = new ClodTileBounds[Math.Max(1, (int)materialCount)];
            for (int i = 0; i < tileBounds.Length; i++)
            {
                tileBounds[i] = new ClodTileBounds(new Vector3(i * 192f, 0f, 0f), new Vector3(i * 192f + 192f, 64f, 192f));
            }
            if (nonFiniteTileBounds && tileBounds.Length > 0)
            {
                tileBounds[0] = new ClodTileBounds(new Vector3(float.NaN, 0f, 0f), new Vector3(10f, 10f, 10f));
            }
            if (invertedTileBounds && tileBounds.Length > 0)
            {
                tileBounds[0] = new ClodTileBounds(new Vector3(50f, 0f, 0f), new Vector3(10f, 10f, 10f));
            }

            static byte[] PackVert24(
                Vector3 pos, Vector3 nrm, Vector2 uv,
                Vector3 bMin, Vector3 bMax,
                byte zoneIndex, byte palRaw, byte edgeWearAo, byte localSlot,
                uint buildingId, ushort packedRoofRgb555, ushort reserved)
            {
                byte[] b = new byte[24];
                Vector3 span = Vector3.Max(bMax - bMin, new Vector3(1e-4f));
                ushort qx = (ushort)Math.Clamp(MathF.Round((pos.X - bMin.X) / span.X * 65535f), 0f, 65535f);
                ushort qy = (ushort)Math.Clamp(MathF.Round((pos.Y - bMin.Y) / span.Y * 65535f), 0f, 65535f);
                ushort qz = (ushort)Math.Clamp(MathF.Round((pos.Z - bMin.Z) / span.Z * 65535f), 0f, 65535f);
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0, 2), qx);
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2, 2), qy);
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4, 2), qz);

                Vector3 nn = Vector3.Normalize(nrm);
                float l1 = MathF.Abs(nn.X) + MathF.Abs(nn.Y) + MathF.Abs(nn.Z);
                float ox = nn.X / l1;
                float oy = nn.Y / l1;
                if (nn.Z < 0f)
                {
                    float oldOx = ox;
                    ox = (1f - MathF.Abs(oy)) * (oldOx >= 0f ? 1f : -1f);
                    oy = (1f - MathF.Abs(oldOx)) * (oy >= 0f ? 1f : -1f);
                }
                b[6] = unchecked((byte)(sbyte)Math.Clamp((int)MathF.Round(ox * 127f), -127, 127));
                b[7] = unchecked((byte)(sbyte)Math.Clamp((int)MathF.Round(oy * 127f), -127, 127));

                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(8, 2), BitConverter.HalfToUInt16Bits((Half)uv.X));
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(10, 2), BitConverter.HalfToUInt16Bits((Half)uv.Y));
                b[12] = zoneIndex;
                b[13] = palRaw;
                b[14] = edgeWearAo;
                b[15] = localSlot;
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16, 4), buildingId);
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(20, 2), packedRoofRgb555);
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(22, 2), reserved);
                return b;
            }

            var tb0 = tileBounds[Math.Min(cluster0TileIdx, (byte)(tileBounds.Length - 1))];
            var tb1 = tileBounds[Math.Min(cluster1TileIdx, (byte)(tileBounds.Length - 1))];

            ClodKitVertexAttrs.Pack(
                isKit: true,
                kitSlot: ClodKitVertexAttrs.WindowGlassSlot,
                isCivic: true,
                facadeStyle: ConstructiveFacadeStyle.VissigenConcrete,
                wallPal: 19,
                shutterPal: 23,
                awningChoice: 5,
                out byte kitPalRaw,
                out ushort kitReserved);

            var p0Raw = new List<byte>();
            // Cluster 0 (RCGA, isKit=0, tile 1)
            p0Raw.AddRange(PackVert24(new Vector3(200f, 4f, 10f), Vector3.UnitZ, new Vector2(0f, 0f), tb0.BoundsMin, tb0.BoundsMax, 2, 15, 200, 1, 42u, 0x5678, 0));
            p0Raw.AddRange(PackVert24(new Vector3(210f, 4f, 10f), Vector3.UnitZ, new Vector2(1f, 0f), tb0.BoundsMin, tb0.BoundsMax, 2, 15, 200, 1, 42u, 0x5678, 0));
            p0Raw.AddRange(PackVert24(new Vector3(205f, 14f, 10f), Vector3.UnitZ, new Vector2(0.5f, 1f), tb0.BoundsMin, tb0.BoundsMax, 2, 15, 200, 1, 42u, 0x5678, 0));
            p0Raw.AddRange(new byte[] { 0, 2, 1 });
            while ((p0Raw.Count & 15) != 0) p0Raw.Add(0);

            ushort c1Off = (ushort)p0Raw.Count;
            // Cluster 1 (Kit glass, isKit=1, tile 3)
            p0Raw.AddRange(PackVert24(new Vector3(600f, 10f, 50f), Vector3.UnitZ, new Vector2(0f, 0f), tb1.BoundsMin, tb1.BoundsMax, 3, kitPalRaw, 220, 4, 777u, 0, kitReserved));
            p0Raw.AddRange(PackVert24(new Vector3(602f, 10f, 50f), Vector3.UnitZ, new Vector2(1f, 0f), tb1.BoundsMin, tb1.BoundsMax, 3, kitPalRaw, 220, 4, 777u, 0, kitReserved));
            p0Raw.AddRange(PackVert24(new Vector3(601f, 12f, 50f), Vector3.UnitZ, new Vector2(0.5f, 1f), tb1.BoundsMin, tb1.BoundsMax, 3, kitPalRaw, 220, 4, 777u, 0, kitReserved));
            p0Raw.AddRange(new byte[] { 0, 2, 1 });
            while ((p0Raw.Count & 15) != 0) p0Raw.Add(0);

            byte[] p0Arr = p0Raw.ToArray();
            uint p0Crc = ClusterLodAsset.ComputeCrc32(p0Arr);

            int tileTableBytes = materialCount * ClusterLodAsset.TileBoundsEntryBytes;
            ulong dataOff = (ulong)(ClusterLodAsset.HeaderBytes + ClusterLodAsset.PageEntryBytes + 2 * ClusterLodAsset.ClusterEntryBytes + (badTablesOffset ? 0 : tileTableBytes));

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);

            // Header (64B)
            bw.Write(ClusterLodAsset.Magic);
            bw.Write(ClusterLodAsset.FormatVersion3);
            bw.Write(0u); // uncompressed, CW
            bw.Write(2u); // ClusterCount
            bw.Write(1u); // PageCount
            bw.Write(1u); // PinnedPageCount
            bw.Write(65536u);
            bw.Write((ushort)64);
            bw.Write((ushort)124);
            bw.Write(0f); bw.Write(0f); bw.Write(0f);
            bw.Write(768f); bw.Write(64f); bw.Write(192f);
            bw.Write(2u); // RootClusterCount
            bw.Write((byte)0);
            bw.Write(vertexStride);
            bw.Write(materialCount);

            // PageTable (1 * 32B)
            bw.Write(dataOff);
            bw.Write((uint)p0Arr.Length);
            bw.Write((uint)p0Arr.Length);
            bw.Write(0u);
            bw.Write((ushort)2);
            bw.Write(ClusterLodAsset.PageFlagPinnedRoot);
            bw.Write(p0Crc);
            bw.Write(0u);

            // ClusterTable (2 * 48B)
            bw.Write(205f); bw.Write(9f); bw.Write(10f); bw.Write(10f);
            bw.Write(0f);
            bw.Write(float.PositiveInfinity);
            bw.Write(205f); bw.Write(9f); bw.Write(10f); bw.Write(10f);
            bw.Write((ushort)0);
            bw.Write((ushort)0);
            bw.Write((byte)3);
            bw.Write((byte)1);
            bw.Write((byte)0);
            bw.Write(cluster0TileIdx);

            bw.Write(601f); bw.Write(11f); bw.Write(50f); bw.Write(2f);
            bw.Write(0f);
            bw.Write(float.PositiveInfinity);
            bw.Write(601f); bw.Write(11f); bw.Write(50f); bw.Write(2f);
            bw.Write((ushort)0);
            bw.Write(c1Off);
            bw.Write((byte)3);
            bw.Write((byte)1);
            bw.Write((byte)0);
            bw.Write(cluster1TileIdx);

            // TileBounds table (materialCount * 32B)
            for (int i = 0; i < materialCount; i++)
            {
                var tb = tileBounds[Math.Min(i, tileBounds.Length - 1)];
                bw.Write(tb.BoundsMin.X); bw.Write(tb.BoundsMin.Y); bw.Write(tb.BoundsMin.Z); bw.Write(0f);
                bw.Write(tb.BoundsMax.X); bw.Write(tb.BoundsMax.Y); bw.Write(tb.BoundsMax.Z); bw.Write(0f);
            }

            bw.Write(p0Arr);
            return ms.ToArray();
        }

        [Fact]
        public void ClodKitVertexAttrs_RoundTripsAll22Bits()
        {
            byte[] slots = { 0, 1, 10, 11, 29, 30, 31 };
            ConstructiveFacadeStyle[] styles =
            {
                ConstructiveFacadeStyle.HeritageOldTown,
                ConstructiveFacadeStyle.SwissCrepis,
                ConstructiveFacadeStyle.VissigenConcrete,
                ConstructiveFacadeStyle.IndustrialSteel,
            };
            byte[] wallPals = { 0, 1, 15, 31 };
            byte[] shutterPals = { 0, 1, 14, 28, 31 };
            byte[] awnings = { 0, 1, 3, 7 };

            // Non-kit: reserved must be 0 regardless of wall/shutter/awning inputs
            foreach (byte slot in slots)
            {
                foreach (var style in styles)
                {
                    foreach (bool civic in new[] { false, true })
                    {
                        ClodKitVertexAttrs.Pack(false, slot, civic, style, 31, 31, 7, out byte palRaw, out ushort reserved);
                        Assert.Equal((ushort)0, reserved);
                        Assert.False(ClodKitVertexAttrs.IsKit(reserved));
                        Assert.False(ClodKitVertexAttrs.IsKitWindowGlass(palRaw, reserved));

                        ClodKitVertexAttrs.Unpack(palRaw, reserved, out bool isKit, out byte uSlot, out bool uCivic, out var uStyle, out byte uWall, out byte uShutter, out byte uAwning);
                        Assert.False(isKit);
                        Assert.Equal(slot, uSlot);
                        Assert.Equal(civic, uCivic);
                        Assert.Equal(style, uStyle);
                        Assert.Equal((byte)0, uWall);
                        Assert.Equal((byte)0, uShutter);
                        Assert.Equal((byte)0, uAwning);
                    }
                }
            }

            // Kit: all 22 bits round-trip losslessly
            foreach (byte slot in slots)
            {
                foreach (var style in styles)
                {
                    foreach (bool civic in new[] { false, true })
                    {
                        foreach (byte wallPal in wallPals)
                        {
                            foreach (byte shutterPal in shutterPals)
                            {
                                foreach (byte awning in awnings)
                                {
                                    ClodKitVertexAttrs.Pack(true, slot, civic, style, wallPal, shutterPal, awning, out byte palRaw, out ushort reserved);
                                    Assert.True(ClodKitVertexAttrs.IsKit(reserved));
                                    Assert.Equal(slot == ClodKitVertexAttrs.WindowGlassSlot, ClodKitVertexAttrs.IsKitWindowGlass(palRaw, reserved));

                                    ClodKitVertexAttrs.Unpack(palRaw, reserved, out bool isKit, out byte uSlot, out bool uCivic, out var uStyle, out byte uWall, out byte uShutter, out byte uAwning);
                                    Assert.True(isKit);
                                    Assert.Equal(slot, uSlot);
                                    Assert.Equal(civic, uCivic);
                                    Assert.Equal(style, uStyle);
                                    Assert.Equal(wallPal, uWall);
                                    Assert.Equal(shutterPal, uShutter);
                                    Assert.Equal(awning, uAwning);
                                }
                            }
                        }
                    }
                }
            }
        }

        [Fact]
        public void ClodV3_SyntheticTileBoundsDecodeAndBleedRejection()
        {
            byte[] valid = BuildSyntheticClodV3();
            using (var ms = new MemoryStream(valid, writable: false))
            {
                var asset = ClusterLodAsset.Open(ms, "synthetic_v3.clod");
                Assert.Equal(ClusterLodAsset.FormatVersion3, asset.Header.Version);
                Assert.Equal((byte)ClusterLodAsset.Vertex24Stride, asset.Header.VertexStride);
                Assert.Equal(4, asset.TileBounds.Length);
                Assert.Equal(2, asset.ClusterCount);

                byte[] page0 = asset.ReadPage(0);
                var verts = new ClodDecodedVertex24[3];
                var tris = new byte[3];

                ref readonly var c0 = ref asset.GetCluster(0);
                Assert.Equal((byte)1, c0.MaterialId);
                asset.DecodeCluster24(page0, in c0, verts, tris);
                Assert.InRange(verts[0].Position.X, 199.99f, 200.01f);
                Assert.InRange(verts[0].Position.Y, 3.99f, 4.01f);
                Assert.InRange(verts[0].Position.Z, 9.99f, 10.01f);
                Assert.Equal((ushort)0, verts[0].Reserved);
                Assert.False(ClodKitVertexAttrs.IsKit(verts[0].Reserved));
                Assert.Equal(42u, verts[0].BuildingId);

                ref readonly var c1 = ref asset.GetCluster(1);
                Assert.Equal((byte)3, c1.MaterialId);
                asset.DecodeCluster24(page0, in c1, verts, tris);
                Assert.InRange(verts[0].Position.X, 599.99f, 600.01f);
                Assert.InRange(verts[0].Position.Y, 9.99f, 10.01f);
                Assert.InRange(verts[0].Position.Z, 49.99f, 50.01f);
                Assert.Equal(777u, verts[0].BuildingId);
                Assert.Equal((ushort)0, verts[0].PackedRoofRgb555);

                ClodKitVertexAttrs.Unpack(verts[0].PalRaw, verts[0].Reserved, out bool isKit, out byte slot, out bool civic, out var style, out byte wallPal, out byte shutterPal, out byte awning);
                Assert.True(isKit);
                Assert.Equal(ClodKitVertexAttrs.WindowGlassSlot, slot);
                Assert.True(civic);
                Assert.Equal(ConstructiveFacadeStyle.VissigenConcrete, style);
                Assert.Equal((byte)19, wallPal);
                Assert.Equal((byte)23, shutterPal);
                Assert.Equal((byte)5, awning);
            }

            // Reject invalid materialCount (0 and >256), bad stride, out-of-range cluster tileIdx, bad tablesEnd, non-finite/inverted TileBounds
            Assert.Throws<InvalidDataException>(() => ClusterLodAsset.Open(new MemoryStream(BuildSyntheticClodV3(materialCount: 0)), "v3_zero_tiles.clod"));
            Assert.Throws<InvalidDataException>(() => ClusterLodAsset.Open(new MemoryStream(BuildSyntheticClodV3(materialCount: 257)), "v3_257_tiles.clod"));
            Assert.Throws<InvalidDataException>(() => ClusterLodAsset.Open(new MemoryStream(BuildSyntheticClodV3(vertexStride: 16)), "v3_stride16.clod"));
            Assert.Throws<InvalidDataException>(() => ClusterLodAsset.Open(new MemoryStream(BuildSyntheticClodV3(cluster1TileIdx: 4)), "v3_bad_tile_idx.clod"));
            Assert.Throws<InvalidDataException>(() => ClusterLodAsset.Open(new MemoryStream(BuildSyntheticClodV3(badTablesOffset: true)), "v3_bad_tables_end.clod"));
            Assert.Throws<InvalidDataException>(() => ClusterLodAsset.Open(new MemoryStream(BuildSyntheticClodV3(nonFiniteTileBounds: true)), "v3_nan_bounds.clod"));
            Assert.Throws<InvalidDataException>(() => ClusterLodAsset.Open(new MemoryStream(BuildSyntheticClodV3(invertedTileBounds: true)), "v3_inv_bounds.clod"));
        }

        [Fact]
        public void ClodV1V2_BackwardCompatUnchanged()
        {
            string repoRoot = FindRepoRoot();
            string sionDir = Path.Combine(repoRoot, "assets", "maps", "sion");

            string[] v1Files =
            {
                "valere_tourbillon_cliffs.clod",
                "foliage_species.clod",
                "city_kit.clod",
            };
            foreach (string file in v1Files)
            {
                string full = Path.Combine(sionDir, file);
                Assert.True(File.Exists(full), $"Expected v1 asset '{full}'.");
                var asset = ClusterLodAsset.Open(full);
                Assert.Equal(ClusterLodAsset.FormatVersion, asset.Header.Version);
                Assert.Equal((byte)ClusterLodAsset.Vertex16Stride, asset.Header.VertexStride);
                Assert.True(asset.TileBounds.IsEmpty);

                ref readonly var c0 = ref asset.GetCluster(0);
                byte[] page = asset.ReadPage(c0.PageId);
                var verts = new ClodDecodedVertex[64];
                var tris = new byte[124 * 3];
                asset.DecodeCluster(page, in c0, verts, tris);
                Assert.True(c0.VertexCount > 0 && c0.TriangleCount > 0);
            }

            var rcga = ClusterLodAsset.Open(new MemoryStream(BuildSyntheticClodV2()), "compat_v2.clod");
            Assert.Equal(ClusterLodAsset.FormatVersion2, rcga.Header.Version);
            Assert.Equal((byte)ClusterLodAsset.Vertex24Stride, rcga.Header.VertexStride);
            Assert.True(rcga.TileBounds.IsEmpty);
            ref readonly var rc0 = ref rcga.GetCluster(0);
            byte[] rPage = rcga.GetPinnedPageBytes(rc0.PageId).ToArray();
            var rVerts = new ClodDecodedVertex24[64];
            var rTris = new byte[124 * 3];
            rcga.DecodeCluster24(rPage, in rc0, rVerts, rTris);
            Assert.Equal((ushort)0, rVerts[0].Reserved);
        }

        [Fact]
        public void LiveSionRcgaV3_TempBakeAudit()
        {
            string repoRoot = FindRepoRoot();
            string? clodBakeExe = TryFindClodBakeExe(repoRoot);
            if (clodBakeExe is null)
            {
                _output.WriteLine("LiveSionRcgaV3_TempBakeAudit skipped: clod_bake.exe not found.");
                return;
            }

            string sionDir = Path.Combine(repoRoot, "assets", "maps", "sion");
            string tempDir = Path.Combine(Path.GetTempPath(), "rtd_clod_v3_audit_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            try
            {
                string rce2Path = Path.Combine(tempDir, "city_rcga_v3.rcgaexp");
                string clodV3Path = Path.Combine(tempDir, "city_rcga_v3.clod");

                var swExport = Stopwatch.StartNew();
                ExportRcgaClodInputCommand.ExportV3(sionDir, rce2Path, repoRoot);
                swExport.Stop();
                Assert.True(File.Exists(rce2Path));

                var swBake = Stopwatch.StartNew();
                var psi = new ProcessStartInfo
                {
                    FileName = clodBakeExe,
                    Arguments = $"--rcga-export-v3 \"{rce2Path}\" -o \"{clodV3Path}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using (var proc = Process.Start(psi)!)
                {
                    string stdout = proc.StandardOutput.ReadToEnd();
                    string stderr = proc.StandardError.ReadToEnd();
                    proc.WaitForExit();
                    swBake.Stop();
                    Assert.True(proc.ExitCode == 0, $"clod_bake --rcga-export-v3 failed (exit {proc.ExitCode}):\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
                }

                var fi = new FileInfo(clodV3Path);
                Assert.True(fi.Exists && fi.Length > 0);
                double diskMiB = fi.Length / (1024.0 * 1024.0);

                var asset = ClusterLodAsset.Open(clodV3Path);
                Assert.Equal(ClusterLodAsset.Magic, asset.Header.Magic);
                Assert.Equal(ClusterLodAsset.FormatVersion3, asset.Header.Version);
                Assert.Equal((byte)ClusterLodAsset.Vertex24Stride, asset.Header.VertexStride);
                Assert.False(asset.Header.SourceWindingCcw);
                Assert.Equal(256, asset.TileBounds.Length);
                Assert.InRange(asset.PageCount, 1, 65535);
                Assert.InRange(asset.PinnedPageCount, 1, 120);

                // Per-tile quantization step audit across non-empty tiles
                var nonEmptyQuantSteps = new List<float>(256);
                var nonEmptyDiagXzSteps = new List<float>(256);
                for (int t = 0; t < asset.TileBounds.Length; t++)
                {
                    var tb = asset.TileBounds[t];
                    Vector3 span = tb.BoundsMax - tb.BoundsMin;
                    float maxSpan = MathF.Max(span.X, MathF.Max(span.Y, span.Z));
                    if (maxSpan > 1e-4f)
                    {
                        nonEmptyQuantSteps.Add(maxSpan / 65535f);
                        float sx = span.X / 65535f;
                        float sz = span.Z / 65535f;
                        nonEmptyDiagXzSteps.Add(MathF.Sqrt(sx * sx + sz * sz));
                    }
                }
                Assert.True(nonEmptyQuantSteps.Count > 100, $"Expected >100 non-empty tiles (got {nonEmptyQuantSteps.Count}).");
                nonEmptyQuantSteps.Sort();
                nonEmptyDiagXzSteps.Sort();
                float maxQuantStepM = nonEmptyQuantSteps[^1];
                float medianQuantStepM = nonEmptyQuantSteps[nonEmptyQuantSteps.Count / 2];
                float maxDiagQuantStepXzM = nonEmptyDiagXzSteps[^1];

                Assert.True(maxQuantStepM <= 0.0045f, $"Max tile quantization step {maxQuantStepM * 1000f:F3} mm exceeds 4.5 mm.");
                Assert.True(medianQuantStepM <= 0.0033f, $"Median tile quantization step {medianQuantStepM * 1000f:F3} mm exceeds 3.3 mm.");

                // Decompress & CRC-32 verify all pages
                var pages = new byte[asset.PageCount][];
                for (int pi = 0; pi < asset.PageCount; pi++)
                {
                    pages[pi] = asset.ReadPage((ushort)pi);
                }

                // Full cluster & triangle audit: zero bleed (including kitSlot & awningChoice on LOD1+),
                // zero replaced landmarks, 0% glass normal flip, +Z glass-to-wall & layer gaps >= 12 mm post-quant
                var replacedBids = ExportRcgaClodInputCommand.ResolveReplacedLandmarkBids(sionDir, repoRoot);
                Assert.True(replacedBids.Count >= 60, $"Expected >= 60 replaced landmark BIDs (got {replacedBids.Count}).");
                var vertsBuf = new ClodDecodedVertex24[64];
                var trisBuf = new byte[124 * 3];

                long totalTris = 0;
                long kitTris = 0;
                long glassTris = 0;
                long glassFlipped = 0;

                for (int ci = 0; ci < asset.ClusterCount; ci++)
                {
                    ref readonly var c = ref asset.GetCluster(ci);
                    Assert.True(c.MaterialId < asset.TileBounds.Length);
                    asset.DecodeCluster24(pages[c.PageId], in c, vertsBuf, trisBuf);

                    for (int ti = 0; ti < c.TriangleCount; ti++)
                    {
                        ref readonly var va = ref vertsBuf[trisBuf[ti * 3 + 0]];
                        ref readonly var vb = ref vertsBuf[trisBuf[ti * 3 + 1]];
                        ref readonly var vc = ref vertsBuf[trisBuf[ti * 3 + 2]];

                        Assert.Equal(va.BuildingId, vb.BuildingId);
                        Assert.Equal(va.BuildingId, vc.BuildingId);
                        Assert.Equal(va.ZoneIndex, vb.ZoneIndex);
                        Assert.Equal(va.ZoneIndex, vc.ZoneIndex);

                        bool kitA = ClodKitVertexAttrs.IsKit(va.Reserved);
                        bool kitB = ClodKitVertexAttrs.IsKit(vb.Reserved);
                        bool kitC = ClodKitVertexAttrs.IsKit(vc.Reserved);
                        Assert.Equal(kitA, kitB);
                        Assert.Equal(kitA, kitC);

                        Assert.False(replacedBids.Contains((int)va.BuildingId),
                            $"Found replaced landmark BuildingId {va.BuildingId} in v3 cluster {ci} LOD {c.LodLevel}.");

                        totalTris++;
                        if (kitA)
                        {
                            kitTris++;
                            byte slotA = ClodKitVertexAttrs.GetKitSlot(va.PalRaw);
                            byte slotB = ClodKitVertexAttrs.GetKitSlot(vb.PalRaw);
                            byte slotC = ClodKitVertexAttrs.GetKitSlot(vc.PalRaw);
                            Assert.True(slotA == slotB && slotA == slotC,
                                $"Mixed kitSlot ({slotA},{slotB},{slotC}) in v3 cluster {ci} LOD {c.LodLevel}.");

                            ClodKitVertexAttrs.Unpack(va.PalRaw, va.Reserved, out _, out _, out _, out _, out _, out _, out byte awnA);
                            ClodKitVertexAttrs.Unpack(vb.PalRaw, vb.Reserved, out _, out _, out _, out _, out _, out _, out byte awnB);
                            ClodKitVertexAttrs.Unpack(vc.PalRaw, vc.Reserved, out _, out _, out _, out _, out _, out _, out byte awnC);
                            Assert.True(awnA == awnB && awnA == awnC,
                                $"Mixed awningChoice ({awnA},{awnB},{awnC}) in v3 cluster {ci} LOD {c.LodLevel}.");

                            bool glassA = ClodKitVertexAttrs.IsKitWindowGlass(va.PalRaw, va.Reserved);
                            bool glassB = ClodKitVertexAttrs.IsKitWindowGlass(vb.PalRaw, vb.Reserved);
                            bool glassC = ClodKitVertexAttrs.IsKitWindowGlass(vc.PalRaw, vc.Reserved);
                            Assert.Equal(glassA, glassB);
                            Assert.Equal(glassA, glassC);

                            if (glassA)
                            {
                                glassTris++;
                                // CW winding: outward face normal is Cross(vc - va, vb - va)
                                Vector3 faceN = Vector3.Cross(vc.Position - va.Position, vb.Position - va.Position);
                                float faceLen = faceN.Length();
                                Vector3 avgN = va.Normal + vb.Normal + vc.Normal;
                                if (faceLen > 1e-6f && Vector3.Dot(faceN, avgN) <= 0f)
                                {
                                    glassFlipped++;
                                }
                            }
                        }
                    }
                }

                Assert.True(kitTris > 100_000, $"Expected >100k kit facade tris in v3 (got {kitTris}).");
                Assert.True(glassTris > 10_000, $"Expected >10k kit glass tris in v3 (got {glassTris}).");
                double glassFlipPct = glassTris > 0 ? (100.0 * glassFlipped / glassTris) : 0.0;
                Assert.Equal(0L, glassFlipped);

                // Audit all simplified kit archetypes for <= 12 tris/bay and >= 12 mm monotonic +Z separation
                // (including post-quantization clearance against worst-case diagonal tile maxDiagQuantStepXzM).
                ExportRcgaClodInputCommand.AuditSimplifiedKitArchetypes(
                    sionDir,
                    repoRoot,
                    out int auditedArchetypes,
                    out int maxTrisPerBay,
                    out float minGlassWallGapM,
                    out float minAnyFrontLayerGapM);
                Assert.True(auditedArchetypes >= 40, $"Expected >= 40 kit archetypes (got {auditedArchetypes}).");
                Assert.InRange(maxTrisPerBay, 1, 12);
                Assert.True(minAnyFrontLayerGapM >= ExportRcgaClodInputCommand.MinFrontLayerGapM,
                    $"Minimum overlapping +Z front layer gap {minAnyFrontLayerGapM * 1000f:F2} mm < {ExportRcgaClodInputCommand.MinFrontLayerGapM * 1000f:F1} mm.");
                Assert.True(minAnyFrontLayerGapM - maxDiagQuantStepXzM >= 0.012f,
                    $"Post-quantization front layer +Z clearance {(minAnyFrontLayerGapM - maxDiagQuantStepXzM) * 1000f:F2} mm < 12.0 mm (diagStep={maxDiagQuantStepXzM * 1000f:F3} mm).");
                Assert.True(minGlassWallGapM >= 0.012f,
                    $"Minimum archetype glass-to-wall +Z gap {minGlassWallGapM * 1000f:F2} mm < 12.0 mm.");
                Assert.True(minGlassWallGapM - maxDiagQuantStepXzM >= 0.012f,
                    $"Post-quantization glass-to-wall +Z clearance {(minGlassWallGapM - maxDiagQuantStepXzM) * 1000f:F2} mm < 12.0 mm.");

                _output.WriteLine(
                    $"LiveSionRcgaV3_TempBakeAudit OK:\n" +
                    $"  diskMiB={diskMiB:F2} MiB ({fi.Length:N0} B)\n" +
                    $"  pages={asset.PageCount}, pinnedPages={asset.PinnedPageCount}, clusters={asset.ClusterCount:N0}, roots={asset.Header.RootClusterCount:N0}, maxLod={asset.Header.MaxLodLevel}\n" +
                    $"  nonEmptyTiles={nonEmptyQuantSteps.Count}/256, maxQuantStepMm={maxQuantStepM * 1000f:F3} mm, maxDiagXzStepMm={maxDiagQuantStepXzM * 1000f:F3} mm, medianQuantStepMm={medianQuantStepM * 1000f:F3} mm\n" +
                    $"  totalTris={totalTris:N0}, kitTris={kitTris:N0}, glassTris={glassTris:N0}, glassFlipPct={glassFlipPct:F3}% ({glassFlipped}/{glassTris})\n" +
                    $"  archetypes={auditedArchetypes}, maxTrisPerBay={maxTrisPerBay}, minGlassWallGapMm={minGlassWallGapM * 1000f:F2} mm, minAnyFrontLayerGapMm={minAnyFrontLayerGapM * 1000f:F2} mm, minPostQuantGapMm={(minAnyFrontLayerGapM - maxDiagQuantStepXzM) * 1000f:F2} mm\n" +
                    $"  exportSec={swExport.Elapsed.TotalSeconds:F2}s, bakeSec={swBake.Elapsed.TotalSeconds:F2}s");
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* best-effort cleanup */ }
            }
        }

        [Fact]
        public void ExportV3_OutsideRepoCwd_ExcludesReplacedLandmarksAndFailsLoudWhenMissing()
        {
            string repoRoot = FindRepoRoot();
            string sionDir = Path.Combine(repoRoot, "assets", "maps", "sion");
            string tempDir = Path.Combine(Path.GetTempPath(), "rtd_cwd_landmark_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string origCwd = Directory.GetCurrentDirectory();

            try
            {
                Directory.SetCurrentDirectory(Path.GetTempPath());

                var expectedBids = SionKitCatalog.DiscoverReplacedLandmarkBids(
                    Path.Combine(repoRoot, "assets", "kits", "sion"));
                Assert.True(expectedBids.Count >= 60);

                var resolvedExplicit = ExportRcgaClodInputCommand.ResolveReplacedLandmarkBids(sionDir, repoRoot);
                Assert.Equal(expectedBids, resolvedExplicit);

                var resolvedFromMapDir = ExportRcgaClodInputCommand.ResolveReplacedLandmarkBids(sionDir, kitsRoot: null);
                Assert.Equal(expectedBids, resolvedFromMapDir);

                // Missing landmarks directory under explicit --kits-root must fail loud
                Assert.Throws<DirectoryNotFoundException>(() =>
                    ExportRcgaClodInputCommand.ResolveReplacedLandmarkBids(sionDir, tempDir));

                // Missing placements.json inside a landmark subdirectory must fail loud
                string fakeLandmark = Path.Combine(tempDir, "assets", "kits", "sion", "landmarks", "missing_manifest");
                Directory.CreateDirectory(fakeLandmark);
                Assert.Throws<FileNotFoundException>(() =>
                    ExportRcgaClodInputCommand.ResolveReplacedLandmarkBids(sionDir, tempDir));

                // End-to-end ExportV3 with CWD = TempPath must exclude all replaced landmark BIDs and emit 230 tiles
                string rce2Path = Path.Combine(tempDir, "cwd_outside.rcgaexp");
                ExportRcgaClodInputCommand.ExportV3(sionDir, rce2Path, repoRoot);

                using var fs = File.OpenRead(rce2Path);
                Span<byte> hdr = stackalloc byte[20];
                Assert.Equal(20, fs.Read(hdr));
                Assert.Equal(ExportRcgaClodInputCommand.MagicRce2, BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(0, 4)));
                uint vertCount = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(4, 4));
                Assert.True(vertCount > 100_000);

                byte[] vertBuf = new byte[4096 * ExportRcgaClodInputCommand.VertexStrideBytesV2];
                var usedTiles = new HashSet<byte>();
                uint remaining = vertCount;
                while (remaining > 0)
                {
                    int batch = (int)Math.Min(4096u, remaining);
                    int bytesNeeded = batch * ExportRcgaClodInputCommand.VertexStrideBytesV2;
                    fs.ReadExactly(vertBuf.AsSpan(0, bytesNeeded));
                    for (int i = 0; i < batch; i++)
                    {
                        var vSpan = vertBuf.AsSpan(i * ExportRcgaClodInputCommand.VertexStrideBytesV2, ExportRcgaClodInputCommand.VertexStrideBytesV2);
                        uint bid = BinaryPrimitives.ReadUInt32LittleEndian(vSpan.Slice(36, 4));
                        Assert.False(expectedBids.Contains((int)bid),
                            $"Replaced landmark BuildingId {bid} leaked into RCE2 exported from TempPath CWD.");
                        usedTiles.Add(vSpan[44]);
                    }
                    remaining -= (uint)batch;
                }
                Assert.Equal(230, usedTiles.Count);
            }
            finally
            {
                Directory.SetCurrentDirectory(origCwd);
                try { Directory.Delete(tempDir, recursive: true); } catch { /* best-effort cleanup */ }
            }
        }

        [Fact]
        public void ClodBakeV3_RejectsNonFinitePositions()
        {
            string repoRoot = FindRepoRoot();
            string? clodBakeExe = TryFindClodBakeExe(repoRoot);
            if (clodBakeExe is null)
            {
                _output.WriteLine("ClodBakeV3_RejectsNonFinitePositions skipped: clod_bake.exe not found.");
                return;
            }

            string tempDir = Path.Combine(Path.GetTempPath(), "rtd_clod_nan_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            try
            {
                string rce2Path = Path.Combine(tempDir, "synth_nan.rcgaexp");
                string clodPath = Path.Combine(tempDir, "synth_nan.clod");

                using (var fs = File.Create(rce2Path))
                {
                    Span<byte> hdr = stackalloc byte[20];
                    BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(0, 4), ExportRcgaClodInputCommand.MagicRce2);
                    BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(4, 4), 3u);
                    BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(8, 4), 3u);
                    BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(12, 4), 0u);
                    BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(16, 4), 1u);
                    fs.Write(hdr);

                    Span<byte> vBuf = stackalloc byte[3 * ExportRcgaClodInputCommand.VertexStrideBytesV2];
                    vBuf.Clear();
                    Vector3[] pts = { new(float.NaN, 0f, 0f), new(1f, 0f, 0f), new(0f, 1f, 0f) };
                    for (int i = 0; i < 3; i++)
                    {
                        var dst = vBuf.Slice(i * ExportRcgaClodInputCommand.VertexStrideBytesV2, ExportRcgaClodInputCommand.VertexStrideBytesV2);
                        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(0, 4), pts[i].X);
                        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(4, 4), pts[i].Y);
                        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(8, 4), pts[i].Z);
                        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(20, 4), 1f);
                    }
                    fs.Write(vBuf);

                    Span<byte> iBuf = stackalloc byte[12];
                    BinaryPrimitives.WriteUInt32LittleEndian(iBuf.Slice(0, 4), 0u);
                    BinaryPrimitives.WriteUInt32LittleEndian(iBuf.Slice(4, 4), 1u);
                    BinaryPrimitives.WriteUInt32LittleEndian(iBuf.Slice(8, 4), 2u);
                    fs.Write(iBuf);
                }

                var psi = new ProcessStartInfo
                {
                    FileName = clodBakeExe,
                    Arguments = $"--rcga-export-v3 \"{rce2Path}\" -o \"{clodPath}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var proc = Process.Start(psi)!;
                string stdout = proc.StandardOutput.ReadToEnd();
                string stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit();

                Assert.NotEqual(0, proc.ExitCode);
                Assert.Contains("non-finite", stderr, StringComparison.OrdinalIgnoreCase);
                Assert.False(File.Exists(clodPath), "clod_bake must not write output when input contains NaN positions.");
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* best-effort cleanup */ }
            }
        }

        [Fact]
        public void SimplifiedKitProxy_PreservesBackFacesGlassAndProtrudingReturns()
        {
            string repoRoot = FindRepoRoot();
            string kitsRoot = Path.Combine(repoRoot, "assets", "kits", "sion");

            // Non-flat HVAC must retain its +Y window_glass skylight (3.12 m^2 projected XZ from 4.13 m^2 sloped GLB panes)
            ExportRcgaClodInputCommand.InspectSimplifiedKitProxy(
                Path.Combine(kitsRoot, "ronquoz_expansion", "ronquoz_industrial_roof_hvac.glb"),
                isFlatWall: false,
                out int hvacTris,
                out _,
                out double hvacGlassArea,
                out _);
            Assert.InRange(hvacTris, 1, 12);
            Assert.True(hvacGlassArea >= 3.0, $"Expected ronquoz_industrial_roof_hvac glass >= 3.0 m^2, got {hvacGlassArea:F2}.");

            // Non-flat freestanding props / symmetric corner pilaster must retain -Z faces when scored
            ExportRcgaClodInputCommand.InspectSimplifiedKitProxy(
                Path.Combine(kitsRoot, "modern_commercial", "modern_commercial_corner_pilaster.glb"),
                isFlatWall: false,
                out int pilasterTris,
                out double pilasterNegZArea,
                out _,
                out _);
            Assert.InRange(pilasterTris, 1, 12);
            Assert.True(pilasterNegZArea > 0.5, $"Expected modern_commercial_corner_pilaster -Z area > 0.5 m^2, got {pilasterNegZArea:F2}.");

            // Flat-wall protruding balconies, entries, and arcades must keep visible protruding side/soffit returns
            (string RelPath, string Label)[] protrudingFlat =
            {
                ("swiss_crepis/swiss_crepis_wall_balcony.glb", "swiss_crepis_wall_balcony"),
                ("modern_commercial/modern_commercial_wall_balcony_curved.glb", "modern_commercial_wall_balcony_curved"),
                ("ronquoz_expansion/ronquoz_industrial_office_entry.glb", "ronquoz_industrial_office_entry"),
                ("oldtown_expansion/oldtown_heritage_ground_arcade_colonnade.glb", "oldtown_heritage_ground_arcade_colonnade"),
            };
            foreach (var (relPath, label) in protrudingFlat)
            {
                ExportRcgaClodInputCommand.InspectSimplifiedKitProxy(
                    Path.Combine(kitsRoot, relPath.Replace('/', Path.DirectorySeparatorChar)),
                    isFlatWall: true,
                    out int tris,
                    out double negZArea,
                    out _,
                    out double sideSoffitArea);
                Assert.InRange(tris, 1, 12);
                Assert.Equal(0.0, negZArea);
                Assert.True(sideSoffitArea > 0.5, $"Expected protruding side/soffit area > 0.5 m^2 on {label}, got {sideSoffitArea:F2}.");
            }
        }
    }
}
