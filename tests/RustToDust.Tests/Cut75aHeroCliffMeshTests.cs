using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using RustToDust.Core;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class Cut75aHeroCliffMeshTests
    {
        [Fact]
        public void SionHeroCliffMesh_TryLoad_ValidatesHeaderGeometryNormalsMasksAndBorderFade()
        {
            var sion = SionMapLoader.Load();
            string rclfPath = Path.Combine(sion.DirectoryPath, "valere_tourbillon_cliffs.rclf");
            string maskPath = Path.Combine(sion.DirectoryPath, "valere_tourbillon_cliff_mask.png");

            Assert.True(File.Exists(rclfPath), $"Missing hero cliff mesh at {rclfPath}");
            Assert.True(File.Exists(maskPath), $"Missing hero cliff mask PNG at {maskPath}");

            long maskBytes = new FileInfo(maskPath).Length;
            Assert.InRange(maskBytes, 1024L, 256L * 1024L);

            long totalSionBytes = 0;
            foreach (string f in Directory.EnumerateFiles(sion.DirectoryPath, "*", SearchOption.AllDirectories))
            {
                totalSionBytes += new FileInfo(f).Length;
            }
            Assert.True(totalSionBytes <= 256L * 1024L * 1024L,
                $"Expected total assets/maps/sion <= 256 MiB, got {totalSionBytes / (1024.0 * 1024.0):F2} MiB");

            Assert.True(SionHeroCliffMesh.TryLoad(rclfPath, out SionHeroCliffMesh? mesh));
            Assert.NotNull(mesh);

            Assert.Equal(1, mesh!.Version);
            Assert.True(mesh.VertexCount > 50_000, $"Expected > 50k vertices, got {mesh.VertexCount}");
            Assert.True(mesh.IndexCount >= 3 && (mesh.IndexCount % 3) == 0);
            Assert.Equal(mesh.VertexCount * SionHeroCliffMesh.VertexStrideBytes, mesh.VertexBytes.Length);
            Assert.Equal(mesh.IndexCount * SionHeroCliffMesh.IndexStrideBytes, mesh.IndexBytes.Length);
            Assert.Equal(4.2f, mesh.UvWorldScaleM, 3);
            Assert.Equal(0.40f, mesh.MaxDispM, 3);

            Assert.True(mesh.BoundsMin.X >= 0f && mesh.BoundsMax.X <= 780f,
                $"X bounds [{mesh.BoundsMin.X}, {mesh.BoundsMax.X}] outside [0, 780]");
            Assert.True(mesh.BoundsMin.Z >= -750f && mesh.BoundsMax.Z <= -100f,
                $"Z bounds [{mesh.BoundsMin.Z}, {mesh.BoundsMax.Z}] outside [-750, -100]");
            Assert.True(mesh.BoundsMax.Y > 100f, $"Unexpected low boundsMax.Y={mesh.BoundsMax.Y}");

            var positions = new Vector3[mesh.VertexCount];
            var normals = new Vector3[mesh.VertexCount];
            var borderFade = new byte[mesh.VertexCount];
            int zeroFadeCount = 0;
            int fullFadeCount = 0;

            for (int i = 0; i < mesh.VertexCount; i++)
            {
                Vector3 p = mesh.GetPosition(i);
                Vector3 n = mesh.GetNormal(i);
                Vector2 uv = mesh.GetUv(i);
                uint rgba = mesh.GetMaskRgba(i);

                Assert.True(float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z), $"Non-finite pos at {i}");
                Assert.True(float.IsFinite(n.X) && float.IsFinite(n.Y) && float.IsFinite(n.Z), $"Non-finite normal at {i}");
                Assert.True(float.IsFinite(uv.X) && float.IsFinite(uv.Y), $"Non-finite uv at {i}");

                Assert.InRange(p.X, mesh.BoundsMin.X - 1e-4f, mesh.BoundsMax.X + 1e-4f);
                Assert.InRange(p.Y, mesh.BoundsMin.Y - 1e-4f, mesh.BoundsMax.Y + 1e-4f);
                Assert.InRange(p.Z, mesh.BoundsMin.Z - 1e-4f, mesh.BoundsMax.Z + 1e-4f);

                float nLen = n.Length();
                Assert.InRange(nLen, 0.98f, 1.02f);

                byte gAo = (byte)((rgba >> 8) & 0xFFu);
                byte bFade = (byte)((rgba >> 16) & 0xFFu);
                byte aSky = (byte)((rgba >> 24) & 0xFFu);
                Assert.True(gAo >= 38, $"Expected cavityAO >= 0.15 (38/255), got {gAo} at {i}");
                Assert.True(aSky >= 38, $"Expected skyOpenness >= 0.15 (38/255), got {aSky} at {i}");

                positions[i] = p;
                normals[i] = n;
                borderFade[i] = bFade;
                if (bFade == 0) zeroFadeCount++;
                if (bFade == 255) fullFadeCount++;
            }

            Assert.True(zeroFadeCount > 0, "Expected boundary vertices with borderFade == 0");
            Assert.True(fullFadeCount > 0, "Expected strictly interior vertices with borderFade == 255");

            // Track directed edges on the 0.5 m grid to identify true outer mesh boundary edges
            // (ignoring interior massif-split / seam edges where an identical position exists on the opposite side).
            var edgeCount = new Dictionary<(long ax, long az, long bx, long bz), int>(mesh.TriangleCount);
            static (long qx, long qz) QuantXz(Vector3 v) => ((long)MathF.Round(v.X * 2f), (long)MathF.Round(v.Z * 2f));
            void AddUndirectedEdge(Vector3 a, Vector3 b)
            {
                var qa = QuantXz(a);
                var qb = QuantXz(b);
                var key = qa.qx < qb.qx || (qa.qx == qb.qx && qa.qz <= qb.qz)
                    ? (qa.qx, qa.qz, qb.qx, qb.qz)
                    : (qb.qx, qb.qz, qa.qx, qa.qz);
                edgeCount[key] = edgeCount.TryGetValue(key, out int c) ? c + 1 : 1;
            }

            int triCount = mesh.TriangleCount;
            for (int t = 0; t < triCount; t++)
            {
                uint i0 = mesh.GetIndex(t * 3 + 0);
                uint i1 = mesh.GetIndex(t * 3 + 1);
                uint i2 = mesh.GetIndex(t * 3 + 2);
                Assert.True(i0 < (uint)mesh.VertexCount && i1 < (uint)mesh.VertexCount && i2 < (uint)mesh.VertexCount);
                Assert.True(i0 != i1 && i1 != i2 && i0 != i2, $"Degenerate repeated vertex index in tri {t}");

                Vector3 p0 = positions[i0];
                Vector3 p1 = positions[i1];
                Vector3 p2 = positions[i2];
                Vector3 faceN = Vector3.Cross(p1 - p0, p2 - p0);
                float faceArea2 = faceN.Length();
                Assert.True(faceArea2 > 1e-5f, $"Degenerate zero-area triangle {t}");

                Vector3 avgVn = normals[i0] + normals[i1] + normals[i2];
                Assert.True(Vector3.Dot(faceN, avgVn) > 0f, $"Triangle {t} is not outward CCW");

                AddUndirectedEdge(p0, p1);
                AddUndirectedEdge(p1, p2);
                AddUndirectedEdge(p2, p0);
            }

            // Every outer boundary edge (edge incidence == 1 in quantized XZ) must have borderFade == 0 on both endpoints
            int boundaryEdgeChecked = 0;
            for (int t = 0; t < triCount; t++)
            {
                uint i0 = mesh.GetIndex(t * 3 + 0);
                uint i1 = mesh.GetIndex(t * 3 + 1);
                uint i2 = mesh.GetIndex(t * 3 + 2);
                uint[] idx = { i0, i1, i2 };
                for (int e = 0; e < 3; e++)
                {
                    uint ia = idx[e];
                    uint ib = idx[(e + 1) % 3];
                    var qa = QuantXz(positions[ia]);
                    var qb = QuantXz(positions[ib]);
                    var key = qa.qx < qb.qx || (qa.qx == qb.qx && qa.qz <= qb.qz)
                        ? (qa.qx, qa.qz, qb.qx, qb.qz)
                        : (qb.qx, qb.qz, qa.qx, qa.qz);
                    if (edgeCount[key] == 1)
                    {
                        boundaryEdgeChecked++;
                        Assert.Equal(0, borderFade[ia]);
                        Assert.Equal(0, borderFade[ib]);
                    }
                }
            }
            Assert.True(boundaryEdgeChecked > 100, "Expected > 100 outer boundary edges");

            // Decode 1560x1300 R8 tuck mask PNG and verify ZERO non-zero mask pixels touch any borderFade == 0 outer vertex
            (int maskW, int maskH, byte[] maskPixels) = DecodeGray8Png(File.ReadAllBytes(maskPath));
            Assert.Equal(1560, maskW);
            Assert.Equal(1300, maskH);

            int maskZeroCount = 0;
            int maskFullCount = 0;
            for (int i = 0; i < maskPixels.Length; i++)
            {
                if (maskPixels[i] == 0) maskZeroCount++;
                else if (maskPixels[i] == 255) maskFullCount++;
            }
            Assert.True(maskZeroCount > 0 && maskFullCount > 0,
                $"Expected both 0 and 255 pixels in cliff mask PNG (zero={maskZeroCount}, full={maskFullCount})");

            int checkedZeroFadeVerts = 0;
            for (int i = 0; i < mesh.VertexCount; i++)
            {
                if (borderFade[i] != 0) continue;
                checkedZeroFadeVerts++;
                Vector3 p = positions[i];
                int vc = (int)MathF.Round(p.X * 2f);
                int vr = (int)MathF.Round((p.Z + 750f) * 2f);
                for (int dr = -1; dr <= 0; dr++)
                {
                    int r = vr + dr;
                    if (r < 0 || r >= maskH) continue;
                    for (int dc = -1; dc <= 0; dc++)
                    {
                        int c = vc + dc;
                        if (c < 0 || c >= maskW) continue;
                        byte mv = maskPixels[r * maskW + c];
                        Assert.True(mv == 0,
                            $"Mask pixel ({c},{r}) touching borderFade==0 vertex {i} at ({p.X:F2},{p.Z:F2}) has non-zero tuck {mv}");
                    }
                }
            }
            Assert.True(checkedZeroFadeVerts > 1000, $"Expected > 1000 borderFade==0 vertices, checked {checkedZeroFadeVerts}");
        }

        private static (int Width, int Height, byte[] Pixels) DecodeGray8Png(byte[] png)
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
                string type = Encoding.ASCII.GetString(png, pos + 4, 4);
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
            Assert.Equal(0, colorType);

            byte[] raw = new byte[height * (width + 1)];
            idat.Position = 0;
            using (var zs = new ZLibStream(idat, CompressionMode.Decompress))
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

            byte[] pixels = new byte[height * width];
            for (int y = 0; y < height; y++)
            {
                int srcOff = y * (width + 1);
                byte filter = raw[srcOff];
                int dstOff = y * width;
                for (int x = 0; x < width; x++)
                {
                    byte v = raw[srcOff + 1 + x];
                    byte a = x >= 1 ? pixels[dstOff + x - 1] : (byte)0;
                    byte b = y > 0 ? pixels[dstOff - width + x] : (byte)0;
                    byte c = (x >= 1 && y > 0) ? pixels[dstOff - width + x - 1] : (byte)0;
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

            return (width, height, pixels);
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

        [Fact]
        public void SionHeroCliffMesh_TryLoad_RejectsMissingOrCorruptInput()
        {
            Assert.False(SionHeroCliffMesh.TryLoad("nonexistent_valere_cliffs.rclf", out var missing));
            Assert.Null(missing);

            Assert.False(SionHeroCliffMesh.TryParse(new byte[32], out var tooShort));
            Assert.Null(tooShort);

            var badMagic = new byte[SionHeroCliffMesh.HeaderBytes + 16];
            badMagic[0] = (byte)'B';
            badMagic[1] = (byte)'A';
            badMagic[2] = (byte)'D';
            badMagic[3] = (byte)'!';
            Assert.False(SionHeroCliffMesh.TryParse(badMagic, out var bad));
            Assert.Null(bad);
        }
    }
}
