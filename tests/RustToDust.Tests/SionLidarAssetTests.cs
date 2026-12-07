using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using RustToDust.Core;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class SionLidarAssetTests
    {
        private const int ExpectedRes = 2048;

        [Fact]
        public void TerrainLeadrInner_ValidRdldV1HeaderFinitePsdMomentsAndCliffRoughness()
        {
            var sion = SionMapLoader.Load();
            string leadrPath = Path.Combine(sion.DirectoryPath, "terrain_leadr_inner.u16z");
            Assert.True(File.Exists(leadrPath), $"Missing LiDAR LEADR asset at {leadrPath}");

            byte[] data = File.ReadAllBytes(leadrPath);
            Assert.True(data.Length > 24, "terrain_leadr_inner.u16z truncated");
            Assert.True(data.Length <= 14 * 1024 * 1024, $"terrain_leadr_inner.u16z unexpectedly large: {data.Length:N0} B");

            // Exact 24-byte RDLD v1 header: <4sIIIII
            Assert.Equal((byte)'R', data[0]);
            Assert.Equal((byte)'D', data[1]);
            Assert.Equal((byte)'L', data[2]);
            Assert.Equal((byte)'D', data[3]);
            uint version = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4, 4));
            uint res = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8, 4));
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12, 4));
            uint covOffset = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(16, 4));
            uint uncompBytes = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(20, 4));

            Assert.Equal(1u, version);
            Assert.Equal((uint)ExpectedRes, res);
            Assert.True((flags & 0x1u) != 0u, $"Expected float16 flag bit 0 set, got flags={flags}");
            Assert.Equal((uint)(ExpectedRes * ExpectedRes * 2 * 2), covOffset);
            Assert.Equal((uint)(ExpectedRes * ExpectedRes * 6 * 2), uncompBytes);

            byte[] raw = new byte[uncompBytes];
            using (var ms = new MemoryStream(data, 24, data.Length - 24, writable: false))
            using (var zs = new ZLibStream(ms, CompressionMode.Decompress))
            {
                int totalRead = 0;
                while (totalRead < raw.Length)
                {
                    int n = zs.Read(raw, totalRead, raw.Length - totalRead);
                    if (n <= 0) break;
                    totalRead += n;
                }
                Assert.Equal(raw.Length, totalRead);
            }

            int texels = ExpectedRes * ExpectedRes;
            int validCount = 0;
            int cliffSamples = 0;
            int cliffHighRough = 0;
            int plazaSamples = 0;
            int plazaLowRough = 0;
            double worstDetMip0 = double.PositiveInfinity;

            // Accumulators for 2x2 box-averaged Mip 1 (1024x1024) Cauchy-Schwarz verification
            const int mip1Res = ExpectedRes / 2;
            var mip1M1x = new double[mip1Res * mip1Res];
            var mip1M1y = new double[mip1Res * mip1Res];
            var mip1M2xx = new double[mip1Res * mip1Res];
            var mip1M2yy = new double[mip1Res * mip1Res];
            var mip1M2xy = new double[mip1Res * mip1Res];

            for (int i = 0; i < texels; i++)
            {
                int o0 = i * 4;
                int o1 = (int)covOffset + i * 8;
                double m1x = (double)BinaryPrimitives.ReadHalfLittleEndian(raw.AsSpan(o0, 2));
                double m1y = (double)BinaryPrimitives.ReadHalfLittleEndian(raw.AsSpan(o0 + 2, 2));
                double m2xx = (double)BinaryPrimitives.ReadHalfLittleEndian(raw.AsSpan(o1, 2));
                double m2yy = (double)BinaryPrimitives.ReadHalfLittleEndian(raw.AsSpan(o1 + 2, 2));
                double m2xy = (double)BinaryPrimitives.ReadHalfLittleEndian(raw.AsSpan(o1 + 4, 2));
                double valid = (double)BinaryPrimitives.ReadHalfLittleEndian(raw.AsSpan(o1 + 6, 2));

                Assert.True(double.IsFinite(m1x) && double.IsFinite(m1y), $"Non-finite M1 at texel {i}");
                Assert.True(double.IsFinite(m2xx) && double.IsFinite(m2yy) && double.IsFinite(m2xy) && double.IsFinite(valid), $"Non-finite M2 at texel {i}");
                Assert.InRange(valid, 0.0, 1.001);

                double varX = m2xx - m1x * m1x;
                double varY = m2yy - m1y * m1y;
                double covXY = m2xy - m1x * m1y;
                double detCov = varX * varY - covXY * covXY;
                if (detCov < worstDetMip0) worstDetMip0 = detCov;

                Assert.True(varX >= -1e-5, $"Negative Var(sx)={varX} at texel {i}");
                Assert.True(varY >= -1e-5, $"Negative Var(sy)={varY} at texel {i}");
                Assert.True(detCov >= -1e-5, $"Cauchy-Schwarz violated at texel {i}: det(Cov)={detCov:G6} (varX={varX:G6}, varY={varY:G6}, covXY={covXY:G6})");

                int r = i / ExpectedRes;
                int c = i - r * ExpectedRes;
                int m1Idx = (r >> 1) * mip1Res + (c >> 1);
                mip1M1x[m1Idx] += 0.25 * m1x;
                mip1M1y[m1Idx] += 0.25 * m1y;
                mip1M2xx[m1Idx] += 0.25 * m2xx;
                mip1M2yy[m1Idx] += 0.25 * m2yy;
                mip1M2xy[m1Idx] += 0.25 * m2xy;

                if (valid > 0.5)
                {
                    validCount++;
                    float wx = -1536f + (c + 0.5f) * 1.5f;
                    float wz = -1536f + (r + 0.5f) * 1.5f;
                    float stdX = (float)Math.Sqrt(Math.Max(0.0, varX));

                    // Valere / Tourbillon limestone cliffs region
                    if (wx >= 40f && wx <= 360f && wz >= -560f && wz <= -160f)
                    {
                        cliffSamples++;
                        if (stdX > 0.65f) cliffHighRough++;
                    }
                    // Flat valley plaza / sports fields southwest of Old Town
                    if (wx >= -120f && wx <= 0f && wz >= 300f && wz <= 420f)
                    {
                        plazaSamples++;
                        if (stdX < 0.35f) plazaLowRough++;
                    }
                }
            }

            Assert.True(worstDetMip0 >= -1e-5, $"Worst Mip 0 det(Cov) = {worstDetMip0:G6}");
            for (int mi = 0; mi < mip1Res * mip1Res; mi++)
            {
                double vx = mip1M2xx[mi] - mip1M1x[mi] * mip1M1x[mi];
                double vy = mip1M2yy[mi] - mip1M1y[mi] * mip1M1y[mi];
                double cxy = mip1M2xy[mi] - mip1M1x[mi] * mip1M1y[mi];
                double det = vx * vy - cxy * cxy;
                Assert.True(vx >= -1e-5 && vy >= -1e-5 && det >= -1e-5,
                    $"Mip 1 PSD violated at texel {mi}: vx={vx:G6}, vy={vy:G6}, det={det:G6}");
            }

            double validFrac = (double)validCount / texels;
            Assert.InRange(validFrac, 0.55, 0.99);
            Assert.True(cliffSamples > 1000 && cliffHighRough > cliffSamples * 0.08,
                $"Expected steep Valere/Tourbillon cliff micro-roughness (high={cliffHighRough}/{cliffSamples})");
            Assert.True(plazaSamples > 500 && plazaLowRough > plazaSamples * 0.70,
                $"Expected flat valley floor to have low slope variance (low={plazaLowRough}/{plazaSamples})");
        }

        [Fact]
        public void TerrainVegDensityPng_ValidRgba8ChannelsAndExclusionMasks()
        {
            var sion = SionMapLoader.Load();
            string vegPath = Path.Combine(sion.DirectoryPath, "terrain_veg_density.png");
            Assert.True(File.Exists(vegPath), $"Missing LiDAR vegetation density texture at {vegPath}");

            byte[] png = File.ReadAllBytes(vegPath);
            var (w, h, bitDepth, colorType, rgba) = DecodeRgba8Png(png);
            Assert.Equal(ExpectedRes, w);
            Assert.Equal(ExpectedRes, h);
            Assert.Equal(8, bitDepth);
            Assert.Equal(6, colorType); // RGBA8

            int totalPixels = w * h;
            int shrubNonZero = 0;
            int canopyNonZero = 0;
            int heightMismatch = 0;
            int alphaInvalid = 0;
            int hillShrubPixels = 0;
            int hillTotal = 0;

            for (int r = 0; r < h; r++)
            {
                float wz = -1536f + (r + 0.5f) * 1.5f;
                for (int c = 0; c < w; c++)
                {
                    int idx = (r * w + c) * 4;
                    byte chR = rgba[idx];     // woody-shrub density [0.45..3.20m]
                    byte chG = rgba[idx + 1]; // shrub/low-canopy mean height / 4.0m
                    byte chB = rgba[idx + 2]; // tall canopy cover (> 3.20m)
                    byte chA = rgba[idx + 3]; // valid LiDAR coverage (255)

                    if (chA != 255) alphaInvalid++;
                    if (chR > 0) shrubNonZero++;
                    if (chB > 0) canopyNonZero++;
                    if (chR == 0 && chG > 0) heightMismatch++;

                    float wx = -1536f + (c + 0.5f) * 1.5f;
                    if (wx >= 20f && wx <= 380f && wz >= -580f && wz <= -140f)
                    {
                        hillTotal++;
                        if (chR >= 24) hillShrubPixels++;
                    }
                }
            }

            Assert.Equal(0, alphaInvalid);
            Assert.Equal(0, heightMismatch);
            Assert.True(shrubNonZero > totalPixels * 0.02, $"Expected >= 2% woody shrub pixels, got {shrubNonZero}/{totalPixels}");
            Assert.True(canopyNonZero > totalPixels * 0.02, $"Expected >= 2% tall canopy pixels, got {canopyNonZero}/{totalPixels}");
            Assert.True(hillShrubPixels > hillTotal * 0.05,
                $"Expected Valere/Tourbillon slopes to carry woody scrub (got {hillShrubPixels}/{hillTotal})");

            // Verify zero woody shrubs inside Rhone river water channel of terrain_surface_mask.png
            string maskPath = Path.Combine(sion.DirectoryPath, "terrain_surface_mask.png");
            Assert.True(File.Exists(maskPath));
            var (mw, mh, _, mct, maskRgba) = DecodeRgba8Png(File.ReadAllBytes(maskPath));
            Assert.Equal(ExpectedRes, mw);
            Assert.Equal(ExpectedRes, mh);
            Assert.Equal(6, mct);

            int waterChecked = 0;
            int waterShrubLeak = 0;
            for (int i = 0; i < totalPixels; i++)
            {
                if (maskRgba[i * 4 + 3] > 160)
                {
                    waterChecked++;
                    if (rgba[i * 4] > 0) waterShrubLeak++;
                }
            }
            Assert.True(waterChecked > 5000, $"Expected > 5000 Rhone water pixels, got {waterChecked}");
            Assert.Equal(0, waterShrubLeak);

            // Verify metadata.json declares both harmonized LiDAR asset paths
            string metaText = File.ReadAllText(Path.Combine(sion.DirectoryPath, "metadata.json"));
            using var doc = JsonDocument.Parse(metaText);
            Assert.Equal("terrain_leadr_inner.u16z", doc.RootElement.GetProperty("leadrTexture").GetString());
            Assert.Equal("terrain_veg_density.png", doc.RootElement.GetProperty("vegDensityTexture").GetString());
        }

        private static (int Width, int Height, int BitDepth, int ColorType, byte[] Rgba) DecodeRgba8Png(byte[] png)
        {
            Assert.True(png.Length >= 33);
            ReadOnlySpan<byte> sig = stackalloc byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
            Assert.True(png.AsSpan(0, 8).SequenceEqual(sig), "Invalid PNG signature");

            int width = 0, height = 0, bitDepth = 0, colorType = 0;
            using var idat = new MemoryStream();
            int pos = 8;
            while (pos + 12 <= png.Length)
            {
                int chunkLen = (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos, 4));
                string type = System.Text.Encoding.ASCII.GetString(png, pos + 4, 4);
                int dataStart = pos + 8;
                if (type == "IHDR")
                {
                    width = (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(dataStart, 4));
                    height = (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(dataStart + 4, 4));
                    bitDepth = png[dataStart + 8];
                    colorType = png[dataStart + 9];
                }
                else if (type == "IDAT")
                {
                    idat.Write(png, dataStart, chunkLen);
                }
                else if (type == "IEND")
                {
                    break;
                }
                pos = dataStart + chunkLen + 4;
            }

            Assert.Equal(8, bitDepth);
            Assert.Equal(6, colorType);

            int bpp = 4;
            int stride = width * bpp;
            byte[] raw = new byte[height * (stride + 1)];
            idat.Position = 0;
            using (var zs = new ZLibStream(idat, CompressionMode.Decompress))
            {
                int read = 0;
                while (read < raw.Length)
                {
                    int n = zs.Read(raw, read, raw.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                Assert.Equal(raw.Length, read);
            }

            byte[] pixels = new byte[height * stride];
            for (int y = 0; y < height; y++)
            {
                int srcOff = y * (stride + 1);
                byte filter = raw[srcOff];
                int dstOff = y * stride;
                for (int x = 0; x < stride; x++)
                {
                    byte v = raw[srcOff + 1 + x];
                    byte a = x >= bpp ? pixels[dstOff + x - bpp] : (byte)0;
                    byte b = y > 0 ? pixels[dstOff - stride + x] : (byte)0;
                    byte c = (x >= bpp && y > 0) ? pixels[dstOff - stride + x - bpp] : (byte)0;
                    pixels[dstOff + x] = filter switch
                    {
                        0 => v,
                        1 => (byte)(v + a),
                        2 => (byte)(v + b),
                        3 => (byte)(v + ((a + b) >> 1)),
                        4 => (byte)(v + Paeth(a, b, c)),
                        _ => throw new InvalidDataException($"Unsupported PNG filter {filter}"),
                    };
                }
            }

            return (width, height, bitDepth, colorType, pixels);
        }

        private static byte Paeth(byte a, byte b, byte c)
        {
            int p = a + b - c;
            int pa = Math.Abs(p - a);
            int pb = Math.Abs(p - b);
            int pc = Math.Abs(p - c);
            if (pa <= pb && pa <= pc) return a;
            return pb <= pc ? b : c;
        }
    }
}
