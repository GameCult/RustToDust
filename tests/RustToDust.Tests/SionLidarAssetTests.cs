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

            // Verify metadata.json declares vegetation density LiDAR asset path
            string metaText = File.ReadAllText(Path.Combine(sion.DirectoryPath, "metadata.json"));
            using var doc = JsonDocument.Parse(metaText);
            Assert.False(doc.RootElement.TryGetProperty("leadrTexture", out _));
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
