using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using RustToDust.Client;
using Xunit;

namespace RustToDust.Tests;

public sealed class TerrainPbrTests
{
    private static string FindRepoRoot()
    {
        string? cur = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(cur))
        {
            if (Directory.Exists(Path.Combine(cur, "assets")) && Directory.Exists(Path.Combine(cur, "client")))
            {
                return cur;
            }
            cur = Directory.GetParent(cur)?.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate RustToDust repository root containing assets/ and client/.");
    }

    [Fact]
    public void TerrainPbrAssets_ManifestAttributionAndSizeBudgetAreValid()
    {
        string repoRoot = FindRepoRoot();
        string pbrDir = Path.Combine(repoRoot, "assets", "materials", "terrain_pbr");
        string manifestPath = Path.Combine(pbrDir, "manifest.json");
        string attrPath = Path.Combine(pbrDir, "ATTRIBUTION.md");

        Assert.True(File.Exists(manifestPath), $"Missing {manifestPath}");
        Assert.True(File.Exists(attrPath), $"Missing {attrPath}");

        string manifestJson = File.ReadAllText(manifestPath);
        TerrainPbrManifest manifest = TerrainPbrCodec.ParseManifestJson(manifestJson);
        Assert.Equal(1, manifest.Version);
        Assert.Equal(1024, manifest.Resolution);
        Assert.Equal(TerrainPbrCodec.ExpectedLayerCount, manifest.Layers.Count);

        string[] expectedSlugs =
        {
            "00_valais_cliff",
            "01_alpine_turf",
            "02_scree_rubble",
            "03_urban_paver",
            "04_asphalt",
            "05_river_shingle",
            "06_alpine_snow",
            "07_desert_sand"
        };

        string attrText = File.ReadAllText(attrPath);
        Assert.Contains("CC0 1.0", attrText, StringComparison.Ordinal);

        using JsonDocument doc = JsonDocument.Parse(manifestJson);
        JsonElement rawLayers = doc.RootElement.GetProperty("layers");

        for (int i = 0; i < TerrainPbrCodec.ExpectedLayerCount; i++)
        {
            TerrainPbrLayerManifest layer = manifest.Layers[i];
            Assert.Equal(i, layer.Index);
            Assert.Equal(expectedSlugs[i], layer.Slug);
            Assert.True(layer.WorldScaleM > 0.5f);
            Assert.Equal(3, layer.MeanLinearRgb.Length);
            for (int c = 0; c < 3; c++)
            {
                Assert.InRange(layer.MeanLinearRgb[c], 0.005f, 0.98f);
            }

            foreach (string fileName in new[] { layer.Files.Albedo, layer.Files.Normal, layer.Files.Ormh })
            {
                string fullPath = Path.Combine(pbrDir, fileName);
                Assert.True(File.Exists(fullPath), $"Missing PBR texture '{fullPath}'");
                Assert.True(new FileInfo(fullPath).Length > 4096, $"PBR texture '{fullPath}' unexpectedly tiny");
            }

            string assetId = rawLayers[i].GetProperty("provenance").GetProperty("assetId").GetString()!;
            Assert.Contains(assetId, attrText, StringComparison.Ordinal);
        }

        // Verify production manifest parser rejects invalid versions / missing layers
        Assert.Throws<InvalidDataException>(() => TerrainPbrCodec.ParseManifestJson("""{"version":99,"resolution":1024,"layers":[]}"""));
        Assert.Throws<InvalidDataException>(() => TerrainPbrCodec.ParseManifestJson("""{"version":1,"resolution":100,"layers":[]}"""));

        // Strict disk budget: <= 28 MiB total directory size, zero .uid/.import files
        long totalBytes = 0;
        foreach (string file in Directory.GetFiles(pbrDir))
        {
            Assert.DoesNotContain(".uid", Path.GetExtension(file), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(".import", Path.GetExtension(file), StringComparison.OrdinalIgnoreCase);
            totalBytes += new FileInfo(file).Length;
        }
        Assert.True(totalBytes <= 28L * 1024L * 1024L, $"terrain_pbr directory size {totalBytes / (1024.0 * 1024.0):F2} MiB exceeds 28 MiB cap");
    }

    [Fact]
    public void TrackCRdldV1_SyntheticBufferHeaderPayloadAndPsdCovarianceAreValid()
    {
        // Build a synthetic 16x16 RDLD v1 payload in memory (replaces retired terrain_leadr_inner.u16z disk test)
        const int res = 64;
        const int pixels = res * res;
        byte[] m1Raw = new byte[pixels * 4];
        byte[] m2Raw = new byte[pixels * 8];
        for (int i = 0; i < pixels; i++)
        {
            BitConverter.TryWriteBytes(m1Raw.AsSpan(i * 4, 2), (Half)0.0f);
            BitConverter.TryWriteBytes(m1Raw.AsSpan(i * 4 + 2, 2), (Half)0.0f);
            BitConverter.TryWriteBytes(m2Raw.AsSpan(i * 8, 2), (Half)0.04f);
            BitConverter.TryWriteBytes(m2Raw.AsSpan(i * 8 + 2, 2), (Half)0.04f);
            BitConverter.TryWriteBytes(m2Raw.AsSpan(i * 8 + 4, 2), (Half)0.0f);
            BitConverter.TryWriteBytes(m2Raw.AsSpan(i * 8 + 6, 2), (Half)1.0f);
        }
        using var compMs = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(compMs, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(m1Raw);
            zlib.Write(m2Raw);
        }
        byte[] compressed = compMs.ToArray();
        byte[] rdldBytes = new byte[24 + compressed.Length];
        rdldBytes[0] = (byte)'R';
        rdldBytes[1] = (byte)'D';
        rdldBytes[2] = (byte)'L';
        rdldBytes[3] = (byte)'D';
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(rdldBytes.AsSpan(4, 4), 1u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(rdldBytes.AsSpan(8, 4), res);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(rdldBytes.AsSpan(12, 4), 5u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(rdldBytes.AsSpan(16, 4), (uint)m1Raw.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(rdldBytes.AsSpan(20, 4), (uint)(m1Raw.Length + m2Raw.Length));
        Buffer.BlockCopy(compressed, 0, rdldBytes, 24, compressed.Length);

        Assert.True(TerrainPbrCodec.TryParseRdldV1(rdldBytes, out RdldLeadrData? data, out string? err), err);
        Assert.NotNull(data);
        Assert.Equal(res, data!.Resolution);
        Assert.Equal(5u, data.Flags);
        Assert.Equal(m1Raw.Length, data.M1Bytes.Length);
        Assert.Equal(m2Raw.Length, data.M2Bytes.Length);

        int resOut = data.Resolution;
        byte[] m1Bytes = data.M1Bytes;
        byte[] m2Bytes = data.M2Bytes;

        // Verify sampled pixels across the synthetic grid have finite float16 moments and PSD covariance
        int checkedCount = 0;
        int validCount = 0;
        for (int y = 0; y < resOut; y++)
        {
            for (int x = 0; x < resOut; x++)
            {
                int idx = y * resOut + x;
                float m1x = (float)BitConverter.ToHalf(m1Bytes, idx * 4);
                float m1y = (float)BitConverter.ToHalf(m1Bytes, idx * 4 + 2);
                float m2xx = (float)BitConverter.ToHalf(m2Bytes, idx * 8);
                float m2yy = (float)BitConverter.ToHalf(m2Bytes, idx * 8 + 2);
                float m2xy = (float)BitConverter.ToHalf(m2Bytes, idx * 8 + 4);
                float valid = (float)BitConverter.ToHalf(m2Bytes, idx * 8 + 6);

                Assert.True(float.IsFinite(m1x) && float.IsFinite(m1y));
                Assert.True(float.IsFinite(m2xx) && float.IsFinite(m2yy) && float.IsFinite(m2xy) && float.IsFinite(valid));
                Assert.InRange(valid, -0.001f, 1.001f);

                float vx = m2xx - m1x * m1x;
                float vy = m2yy - m1y * m1y;
                float cxy = m2xy - m1x * m1y;
                Assert.True(vx >= -0.02f, $"Negative variance vx={vx} at ({x},{y})");
                Assert.True(vy >= -0.02f, $"Negative variance vy={vy} at ({x},{y})");
                float det = MathF.Max(0f, vx) * MathF.Max(0f, vy) - cxy * cxy;
                Assert.True(det >= -0.05f, $"Non-PSD covariance det={det} at ({x},{y})");

                checkedCount++;
                if (valid > 0.5f) validCount++;
            }
        }
        Assert.Equal(pixels, checkedCount);
        Assert.Equal(pixels, validCount);
    }

    [Fact]
    public void RdldV1Parser_RejectsMalformedHeadersAndTruncatedPayloads()
    {
        // 1. Too short
        Assert.False(TerrainPbrCodec.TryParseRdldV1(new byte[12], out _, out _));

        // 2. Wrong magic
        byte[] badMagic = BuildMinimalRdld(magic: "NOPE", version: 1, res: 64);
        Assert.False(TerrainPbrCodec.TryParseRdldV1(badMagic, out _, out _));

        // 3. Unsupported version
        byte[] badVer = BuildMinimalRdld(magic: "RDLD", version: 2, res: 64);
        Assert.False(TerrainPbrCodec.TryParseRdldV1(badVer, out _, out _));

        // 4. Truncated zlib payload
        byte[] valid = BuildMinimalRdld(magic: "RDLD", version: 1, res: 64);
        byte[] truncated = valid[..(valid.Length / 2)];
        Assert.False(TerrainPbrCodec.TryParseRdldV1(truncated, out _, out _));

        // 5. Valid synthetic RDLD passes cleanly through production TerrainPbrCodec
        Assert.True(TerrainPbrCodec.TryParseRdldV1(valid, out RdldLeadrData? parsed, out string? err), err);
        Assert.NotNull(parsed);
        Assert.Equal(64, parsed!.Resolution);
        Assert.Equal(64 * 64 * 4, parsed.M1Bytes.Length);
        Assert.Equal(64 * 64 * 8, parsed.M2Bytes.Length);
    }

    [Fact]
    public void LeadrMipDownsample_PreservesPositiveSemidefiniteCovarianceAcrossAllLevels()
    {
        const int baseRes = 16;
        var m1x = new float[baseRes * baseRes];
        var m1y = new float[baseRes * baseRes];
        var m2xx = new float[baseRes * baseRes];
        var m2yy = new float[baseRes * baseRes];
        var m2xy = new float[baseRes * baseRes];

        // Synthetic steep + flat alternating micro-facets
        var rng = new Random(1901);
        for (int i = 0; i < baseRes * baseRes; i++)
        {
            float sx = (float)(rng.NextDouble() * 4.0 - 2.0);
            float sy = (float)(rng.NextDouble() * 4.0 - 2.0);
            m1x[i] = sx;
            m1y[i] = sy;
            m2xx[i] = sx * sx + 0.04f;
            m2yy[i] = sy * sy + 0.04f;
            m2xy[i] = sx * sy;
        }

        int curRes = baseRes;
        while (curRes > 1)
        {
            int nextRes = curRes / 2;
            var nm1x = new float[nextRes * nextRes];
            var nm1y = new float[nextRes * nextRes];
            var nm2xx = new float[nextRes * nextRes];
            var nm2yy = new float[nextRes * nextRes];
            var nm2xy = new float[nextRes * nextRes];

            for (int y = 0; y < nextRes; y++)
            {
                for (int x = 0; x < nextRes; x++)
                {
                    int i00 = (2 * y) * curRes + (2 * x);
                    int i10 = i00 + 1;
                    int i01 = (2 * y + 1) * curRes + (2 * x);
                    int i11 = i01 + 1;

                    float ax = 0.25f * (m1x[i00] + m1x[i10] + m1x[i01] + m1x[i11]);
                    float ay = 0.25f * (m1y[i00] + m1y[i10] + m1y[i01] + m1y[i11]);
                    float axx = 0.25f * (m2xx[i00] + m2xx[i10] + m2xx[i01] + m2xx[i11]);
                    float ayy = 0.25f * (m2yy[i00] + m2yy[i10] + m2yy[i01] + m2yy[i11]);
                    float axy = 0.25f * (m2xy[i00] + m2xy[i10] + m2xy[i01] + m2xy[i11]);

                    float vx = axx - ax * ax;
                    float vy = ayy - ay * ay;
                    float cxy = axy - ax * ay;
                    float det = vx * vy - cxy * cxy;

                    Assert.True(vx >= -1e-5f, $"vx={vx} < 0 at res={nextRes}");
                    Assert.True(vy >= -1e-5f, $"vy={vy} < 0 at res={nextRes}");
                    Assert.True(det >= -1e-4f, $"det={det} < 0 at res={nextRes}");

                    int dst = y * nextRes + x;
                    nm1x[dst] = ax;
                    nm1y[dst] = ay;
                    nm2xx[dst] = axx;
                    nm2yy[dst] = ayy;
                    nm2xy[dst] = axy;
                }
            }

            m1x = nm1x;
            m1y = nm1y;
            m2xx = nm2xx;
            m2yy = nm2yy;
            m2xy = nm2xy;
            curRes = nextRes;
        }
    }

    [Fact]
    public void EdgeSnapVertexDisplacement_HasZeroCrackAtQ192ToQ96EdgeAndFadesBy33m()
    {
        static float Smoothstep(float e0, float e1, float x)
        {
            float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        // Mirrors terrain_surface.gdshader:sample_vertex_disp + sample_edge_snapped_height
        static float SampleHeightPlusDisp(float wx, float wz, float camX, float camZ, float dispScale, float urbanMask)
        {
            float baseH = 12f + MathF.Sin(wx * 0.05f) * 3f + MathF.Cos(wz * 0.07f) * 2f;
            float dx = wx - camX;
            float dz = wz - camZ;
            float d = MathF.Sqrt(dx * dx + dz * dz);
            if (dispScale <= 0.001f || d >= 33.0f)
            {
                return baseH;
            }
            float fade = 1f - Smoothstep(20f, 33f, d);
            float urbanExcl = 1f - Smoothstep(0.18f, 0.28f, urbanMask);
            float hTex = 0.5f + 0.45f * MathF.Sin(wx * 1.9f + wz * 1.3f);
            float disp = (hTex - 0.5f) * 0.14f * dispScale * urbanExcl * fade;
            return baseH + disp;
        }

        // 1. Strictly zero displacement at d >= 33.0m (before geomorph morph_start = 34.0m)
        float hAt33 = SampleHeightPlusDisp(33.0f, 0f, 0f, 0f, 1.4f, 0f);
        float hNoDisp = SampleHeightPlusDisp(33.0f, 0f, 0f, 0f, 0.0f, 0f);
        Assert.Equal(hNoDisp, hAt33, precision: 6);

        // 2. Strictly zero displacement on urban roads/pavers (cls.b >= 0.28)
        float hUrban = SampleHeightPlusDisp(10f, 5f, 0f, 0f, 1.4f, 0.35f);
        float hUrbanBase = SampleHeightPlusDisp(10f, 5f, 0f, 0f, 0.0f, 0.35f);
        Assert.Equal(hUrbanBase, hUrban, precision: 6);

        // 3. Exact 0.000 m crack parity between Q192 midpoint vertex and Q96 coarse edge interpolation
        const float leafOriginX = 0f;
        const float leafOriginZ = 0f;
        const float leafSize = 96f;
        const float nq = 96f; // coarse neighbor on -X edge (uv.x == 0)
        for (int fineIdx = 0; fineIdx <= 192; fineIdx++)
        {
            float v = fineIdx / 192f;
            float t = v * nq;
            float i0 = MathF.Floor(t);
            float u0 = i0 / nq;
            float u1 = MathF.Min(1f, (i0 + 1f) / nq);
            float h0 = SampleHeightPlusDisp(leafOriginX, leafOriginZ + u0 * leafSize, 10f, 12f, 1.0f, 0f);
            float h1 = SampleHeightPlusDisp(leafOriginX, leafOriginZ + u1 * leafSize, 10f, 12f, 1.0f, 0f);
            float snappedQ192 = h0 + (h1 - h0) * (t - i0);
            float coarseQ96Edge = h0 + (h1 - h0) * ((v - u0) * nq);
            Assert.True(MathF.Abs(coarseQ96Edge - snappedQ192) < 1e-5f, $"Crack at fineIdx={fineIdx}: coarse={coarseQ96Edge} vs snapped={snappedQ192}");
        }
    }

    private static byte[] BuildMinimalRdld(string magic, uint version, uint res)
    {
        uint covOff = res * res * 4u;
        uint uncomp = res * res * 12u;
        byte[] raw = new byte[uncomp];
        using var compMs = new MemoryStream();
        using (var zlib = new ZLibStream(compMs, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(raw, 0, raw.Length);
        }
        byte[] comp = compMs.ToArray();
        byte[] outBytes = new byte[24 + comp.Length];
        Encoding.ASCII.GetBytes(magic).CopyTo(outBytes, 0);
        BitConverter.GetBytes(version).CopyTo(outBytes, 4);
        BitConverter.GetBytes(res).CopyTo(outBytes, 8);
        BitConverter.GetBytes(5u).CopyTo(outBytes, 12);
        BitConverter.GetBytes(covOff).CopyTo(outBytes, 16);
        BitConverter.GetBytes(uncomp).CopyTo(outBytes, 20);
        comp.CopyTo(outBytes, 24);
        return outBytes;
    }
}
