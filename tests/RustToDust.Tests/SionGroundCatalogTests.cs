using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using RustToDust.Core;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class SionGroundCatalogTests
    {
        private static bool BruteForceRaycastClosest(
            Vector3[] positions,
            int[] indices,
            Vector3 origin,
            Vector3 dir,
            float maxDist,
            float minNormalY,
            out float bestT,
            out Vector3 bestNormal,
            out int bestTri)
        {
            bestT = maxDist;
            bestNormal = Vector3.UnitY;
            bestTri = -1;
            int triCount = indices.Length / 3;
            for (int t = 0; t < triCount; t++)
            {
                int b = t * 3;
                Vector3 p0 = positions[indices[b]];
                Vector3 p1 = positions[indices[b + 1]];
                Vector3 p2 = positions[indices[b + 2]];
                Vector3 e1 = p1 - p0;
                Vector3 e2 = p2 - p0;
                Vector3 cross = Vector3.Cross(e1, e2);
                float len = cross.Length();
                if (len <= 1e-8f) continue;
                Vector3 n = cross / len;
                if (n.Y < minNormalY) continue;
                if (SionTriangleBvh.TryIntersectTriangleMollerTrumbore(origin, dir, p0, e1, e2, bestT, out float hitT) &&
                    (hitT < bestT || bestTri < 0))
                {
                    bestT = hitT;
                    bestNormal = n;
                    bestTri = t;
                }
            }
            return bestTri >= 0;
        }

        private readonly record struct RsgdTileInput(
            int Tx,
            int Tz,
            Vector3[] LocalRenderPositions,
            (sbyte Nx, sbyte Ny)[] OctNormals,
            Vector2[] Uvs,
            (byte Surf, byte Feat, byte Ao, byte Reserved)[] Attrs,
            uint[] CcwRenderIndices,
            Vector3[] LocalColPositions,
            uint[] CcwColIndices);

        private static byte[] BuildRsgdV1Bytes(IReadOnlyList<RsgdTileInput> tiles, uint flags = 0)
        {
            int tileGrid = SionGroundCatalog.TileGrid;
            int tileCount = SionGroundCatalog.TileCount;
            var dir = new (uint Off, uint Clen, uint Ulen, uint Rv, uint Ri, uint Cv, uint Ci)[tileCount];
            var compressedChunks = new List<byte[]>();
            uint cursor = SionGroundCatalog.HeaderBytes + SionGroundCatalog.DirectoryBytes;

            uint totalRv = 0, totalRi = 0, totalCt = 0;
            int popCount = 0;

            foreach (var t in tiles)
            {
                int idx = t.Tz * tileGrid + t.Tx;
                uint rv = (uint)t.LocalRenderPositions.Length;
                uint ri = (uint)t.CcwRenderIndices.Length;
                uint cv = (uint)t.LocalColPositions.Length;
                uint ci = (uint)t.CcwColIndices.Length;

                int ulen = checked((int)(rv * SionGroundCatalog.RenderVertexBytes + ri * 4 + cv * SionGroundCatalog.ColVertexBytes + ci * 4));
                byte[] rawPayload = new byte[ulen];
                Span<byte> p = rawPayload;
                int off = 0;

                for (int i = 0; i < rv; i++)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(p.Slice(off, 4), t.LocalRenderPositions[i].X);
                    BinaryPrimitives.WriteSingleLittleEndian(p.Slice(off + 4, 4), t.LocalRenderPositions[i].Y);
                    BinaryPrimitives.WriteSingleLittleEndian(p.Slice(off + 8, 4), t.LocalRenderPositions[i].Z);
                    p[off + 12] = unchecked((byte)t.OctNormals[i].Nx);
                    p[off + 13] = unchecked((byte)t.OctNormals[i].Ny);
                    BinaryPrimitives.WriteSingleLittleEndian(p.Slice(off + 14, 4), t.Uvs[i].X);
                    BinaryPrimitives.WriteSingleLittleEndian(p.Slice(off + 18, 4), t.Uvs[i].Y);
                    p[off + 22] = t.Attrs[i].Surf;
                    p[off + 23] = t.Attrs[i].Feat;
                    p[off + 24] = t.Attrs[i].Ao;
                    p[off + 25] = t.Attrs[i].Reserved;
                    off += SionGroundCatalog.RenderVertexBytes;
                }
                for (int i = 0; i < ri; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(p.Slice(off, 4), t.CcwRenderIndices[i]);
                    off += 4;
                }
                for (int i = 0; i < cv; i++)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(p.Slice(off, 4), t.LocalColPositions[i].X);
                    BinaryPrimitives.WriteSingleLittleEndian(p.Slice(off + 4, 4), t.LocalColPositions[i].Y);
                    BinaryPrimitives.WriteSingleLittleEndian(p.Slice(off + 8, 4), t.LocalColPositions[i].Z);
                    off += SionGroundCatalog.ColVertexBytes;
                }
                for (int i = 0; i < ci; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(p.Slice(off, 4), t.CcwColIndices[i]);
                    off += 4;
                }

                byte[] compressed;
                using (var ms = new MemoryStream())
                {
                    using (var zs = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                    {
                        zs.Write(rawPayload, 0, rawPayload.Length);
                    }
                    compressed = ms.ToArray();
                }

                dir[idx] = (cursor, (uint)compressed.Length, (uint)ulen, rv, ri, cv, ci);
                compressedChunks.Add(compressed);
                cursor += (uint)compressed.Length;
                popCount++;
                totalRv += rv;
                totalRi += ri;
                totalCt += ci / 3;
            }

            byte[] file = new byte[cursor];
            Span<byte> h = file.AsSpan(0, SionGroundCatalog.HeaderBytes);
            h[0] = (byte)'R'; h[1] = (byte)'S'; h[2] = (byte)'G'; h[3] = (byte)'D';
            BinaryPrimitives.WriteUInt32LittleEndian(h.Slice(4, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(h.Slice(8, 4), (uint)tileGrid);
            BinaryPrimitives.WriteUInt32LittleEndian(h.Slice(12, 4), flags);
            BinaryPrimitives.WriteUInt32LittleEndian(h.Slice(16, 4), (uint)popCount);
            BinaryPrimitives.WriteUInt32LittleEndian(h.Slice(20, 4), totalRv);
            BinaryPrimitives.WriteUInt32LittleEndian(h.Slice(24, 4), totalRi);
            BinaryPrimitives.WriteUInt32LittleEndian(h.Slice(28, 4), totalCt);

            int dOff = SionGroundCatalog.HeaderBytes;
            for (int i = 0; i < tileCount; i++)
            {
                var d = dir[i];
                BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(dOff, 4), d.Off);
                BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(dOff + 4, 4), d.Clen);
                BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(dOff + 8, 4), d.Ulen);
                BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(dOff + 12, 4), d.Rv);
                BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(dOff + 16, 4), d.Ri);
                BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(dOff + 20, 4), d.Cv);
                BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(dOff + 24, 4), d.Ci);
                dOff += SionGroundCatalog.DirEntryBytes;
            }

            int writePos = SionGroundCatalog.HeaderBytes + SionGroundCatalog.DirectoryBytes;
            foreach (byte[] chunk in compressedChunks)
            {
                Buffer.BlockCopy(chunk, 0, file, writePos, chunk.Length);
                writePos += chunk.Length;
            }
            return file;
        }

        [Fact]
        public void SionTriangleBvh_OverlappingDecksAndWallMinNormalFilter_ReturnsExactHighestWalkableSurface()
        {
            // Underpass floor at Y=10, elevated bridge deck at Y=16 (both CCW looking from +Y),
            // and a vertical retaining wall rising to Y=24 with Ny=0.
            var positions = new Vector3[]
            {
                // Underpass floor (quad at Y=10, x in [0,10], z in [0,10])
                new(0, 10, 0), new(0, 10, 10), new(10, 10, 10), new(10, 10, 0),
                // Bridge deck (quad at Y=16, x in [2,8], z in [2,8])
                new(2, 16, 2), new(2, 16, 8), new(8, 16, 8), new(8, 16, 2),
                // Vertical/slightly battered retaining wall at x=4..4.05 rising to Y=24 (0 < Ny < 0.01)
                new(4.0f, 10, 0), new(4.05f, 24, 0), new(4.05f, 24, 10), new(4.0f, 10, 10),
            };
            var indices = new int[]
            {
                0, 1, 2,  0, 2, 3,
                4, 5, 6,  4, 6, 7,
                8, 10, 9, 8, 11, 10,
            };

            var bvh = new SionTriangleBvh(positions, indices);
            Assert.Equal(6, bvh.TriangleCount);

            // Underpass area outside bridge -> Y=10
            Assert.True(bvh.RaycastVerticalHighest(1.0f, 5.0f, out float yFloor, out Vector3 nFloor, minNormalY: 0.45f));
            Assert.Equal(10f, yFloor, precision: 4);
            Assert.True(nFloor.Y > 0.99f);

            // Overlapping bridge + underpass -> highest Y=16
            Assert.True(bvh.RaycastVerticalHighest(5.0f, 5.0f, out float yBridge, out Vector3 nBridge, minNormalY: 0.45f));
            Assert.Equal(16f, yBridge, precision: 4);
            Assert.True(nBridge.Y > 0.99f);

            // Over the battered retaining wall at x=4.04 (wall height 21.2m > 16m) -> minNormalY=0.45 rejects the wall and returns bridge Y=16
            Assert.True(bvh.RaycastVerticalHighest(4.04f, 5.0f, out float yFiltered, out _, minNormalY: 0.45f));
            Assert.Equal(16f, yFiltered, precision: 4);

            // With minNormalY=-1 (unfiltered), the battered wall face at x=4.04 is hit above Y=16
            Assert.True(bvh.RaycastVerticalHighest(4.04f, 5.0f, out float yWall, out Vector3 nWall, minNormalY: -1f));
            Assert.True(yWall > 20f && nWall.Y > 0f && nWall.Y < 0.1f, $"Expected battered wall >20m, got y={yWall}, ny={nWall.Y}");

            // Miss outside bounds
            Assert.False(bvh.RaycastVerticalHighest(-1.0f, 5.0f, out float yMiss, out _));
            Assert.True(float.IsNegativeInfinity(yMiss));
        }

        [Fact]
        public void SionTriangleBvh_SeededRandomRays_MatchesBruteForceMollerTrumboreExactly()
        {
            var rng = new Random(133742);
            const int gridN = 20;
            var positions = new Vector3[(gridN + 1) * (gridN + 1)];
            for (int gz = 0; gz <= gridN; gz++)
            {
                for (int gx = 0; gx <= gridN; gx++)
                {
                    float x = gx * 4.5f;
                    float z = gz * 4.5f;
                    float y = MathF.Sin(x * 0.17f) * 3.2f + MathF.Cos(z * 0.21f) * 2.1f + (float)rng.NextDouble() * 0.35f;
                    positions[gz * (gridN + 1) + gx] = new Vector3(x, y, z);
                }
            }
            var indicesList = new List<int>(gridN * gridN * 6);
            for (int gz = 0; gz < gridN; gz++)
            {
                for (int gx = 0; gx < gridN; gx++)
                {
                    int i00 = gz * (gridN + 1) + gx;
                    int i10 = i00 + 1;
                    int i01 = i00 + (gridN + 1);
                    int i11 = i01 + 1;
                    indicesList.Add(i00); indicesList.Add(i01); indicesList.Add(i11);
                    indicesList.Add(i00); indicesList.Add(i11); indicesList.Add(i10);
                }
            }
            var indices = indicesList.ToArray();
            var bvh = new SionTriangleBvh(positions, indices);

            for (int r = 0; r < 250; r++)
            {
                var origin = new Vector3(
                    (float)rng.NextDouble() * 100f - 5f,
                    (float)rng.NextDouble() * 30f + 5f,
                    (float)rng.NextDouble() * 100f - 5f);
                var dir = Vector3.Normalize(new Vector3(
                    (float)rng.NextDouble() * 1.2f - 0.6f,
                    -1.0f - (float)rng.NextDouble(),
                    (float)rng.NextDouble() * 1.2f - 0.6f));
                float maxDist = 80f;
                float minNy = (r % 3 == 0) ? 0.65f : -1f;

                bool bvhHit = bvh.RaycastClosest(origin, dir, maxDist, out float bvhT, out Vector3 bvhN, out int bvhTri, minNy);
                bool refHit = BruteForceRaycastClosest(positions, indices, origin, dir, maxDist, minNy, out float refT, out Vector3 refN, out int refTri);

                Assert.Equal(refHit, bvhHit);
                if (refHit)
                {
                    Assert.Equal(refT, bvhT, precision: 5);
                    Assert.Equal(refTri, bvhTri);
                    Assert.InRange((bvhN - refN).Length(), 0f, 1e-5f);
                }
            }
        }

        [Fact]
        public void SionGroundCatalog_RsgdV1RoundTrip_SupportsUint32Over65535VertsAndZeroSeamSlits()
        {
            // Tile (7, 7): 260 x 260 grid = 67,600 vertices (> 65,535 uint16 limit!)
            // Tile (8, 7): adjacent tile sharing exact x = 192.0 / 0.0 boundary seam
            const int n = 259; // 260 verts per side -> 67,600 vertices
            int rv0 = (n + 1) * (n + 1);
            Assert.True(rv0 > 65535);

            var pos0 = new Vector3[rv0];
            var oct0 = new (sbyte, sbyte)[rv0];
            var uvs0 = new Vector2[rv0];
            var attr0 = new (byte, byte, byte, byte)[rv0];
            for (int gz = 0; gz <= n; gz++)
            {
                float lz = gz * (SionGroundCatalog.TileSizeMeters / n);
                for (int gx = 0; gx <= n; gx++)
                {
                    float lx = gx * (SionGroundCatalog.TileSizeMeters / n);
                    float ly = 12.34567f + MathF.Sin(lz * 0.05f) * 0.75f + (gx / (float)n) * 0.25f;
                    int idx = gz * (n + 1) + gx;
                    pos0[idx] = new Vector3(lx, ly, lz);
                    oct0[idx] = (0, 0);
                    uvs0[idx] = new Vector2(lx, lz);
                    byte surf = (gx == n)
                        ? (byte)SionGroundSurfaceClass.MeadowTurf
                        : (byte)SionGroundSurfaceClass.Asphalt;
                    attr0[idx] = (surf, 0, 255, 0);
                }
            }
            var idx0List = new uint[n * n * 6];
            int k = 0;
            for (int gz = 0; gz < n; gz++)
            {
                for (int gx = 0; gx < n; gx++)
                {
                    uint i00 = (uint)(gz * (n + 1) + gx);
                    uint i10 = i00 + 1;
                    uint i01 = i00 + (uint)(n + 1);
                    uint i11 = i01 + 1;
                    idx0List[k++] = i00; idx0List[k++] = i01; idx0List[k++] = i11;
                    idx0List[k++] = i00; idx0List[k++] = i11; idx0List[k++] = i10;
                }
            }

            // Tile (8, 7): shares exact seam at lx=0 with tile (7,7)'s lx=192
            var pos1 = new Vector3[(n + 1) * 2];
            var oct1 = new (sbyte, sbyte)[pos1.Length];
            var uvs1 = new Vector2[pos1.Length];
            var attr1 = new (byte, byte, byte, byte)[pos1.Length];
            for (int gz = 0; gz <= n; gz++)
            {
                float lz = gz * (SionGroundCatalog.TileSizeMeters / n);
                float seamY = 12.34567f + MathF.Sin(lz * 0.05f) * 0.75f + 0.25f;
                pos1[gz * 2] = new Vector3(0f, seamY, lz);
                pos1[gz * 2 + 1] = new Vector3(12f, seamY, lz);
                oct1[gz * 2] = (0, 0);
                oct1[gz * 2 + 1] = (0, 0);
                uvs1[gz * 2] = new Vector2(0f, lz);
                uvs1[gz * 2 + 1] = new Vector2(12f, lz);
                attr1[gz * 2] = ((byte)SionGroundSurfaceClass.MeadowTurf, 0, 255, 0);
                attr1[gz * 2 + 1] = ((byte)SionGroundSurfaceClass.VineyardSoil, 0, 255, 0);
            }
            var idx1List = new uint[n * 6];
            int k1 = 0;
            for (int gz = 0; gz < n; gz++)
            {
                uint i00 = (uint)(gz * 2);
                uint i10 = i00 + 1;
                uint i01 = i00 + 2;
                uint i11 = i00 + 3;
                idx1List[k1++] = i00; idx1List[k1++] = i01; idx1List[k1++] = i11;
                idx1List[k1++] = i00; idx1List[k1++] = i11; idx1List[k1++] = i10;
            }

            byte[] rsgdBytes = BuildRsgdV1Bytes(new[]
            {
                new RsgdTileInput(7, 7, pos0, oct0, uvs0, attr0, idx0List, pos0, idx0List),
                new RsgdTileInput(8, 7, pos1, oct1, uvs1, attr1, idx1List, pos1, idx1List),
            }, flags: 7u);

            var cat = SionGroundCatalog.ParseBytes(rsgdBytes);
            Assert.Equal(2, cat.PopulatedTileCount);
            Assert.Equal(7u, cat.Flags);
            Assert.Equal(16, cat.AssetHash.Length);
            Assert.True(cat.TotalRenderVerts > 65535);

            Assert.True(cat.TryGetTile(7, 7, out var t0) && t0 is not null);
            Assert.True(cat.TryGetTile(8, 7, out var t1) && t1 is not null);
            Assert.Equal(rv0, t0!.Positions.Length);
            Assert.Equal(rv0, t0.ColPositions.Length);

            // Verify >65535 index survived uint32 round-trip and CW winding flip
            int lastBase = (n * n - 1) * 3 * 2;
            Assert.True(t0.CwRenderIndices[lastBase + 1] > 65535);
            Assert.True(t0.ColIndices[^2] > 65535);

            // Verify 0.000m seam continuity across tile (7,7) right edge and tile (8,7) left edge
            for (int gz = 0; gz <= n; gz++)
            {
                Vector3 leftSeam = t0.Positions[gz * (n + 1) + n];
                Vector3 rightSeam = t1!.Positions[gz * 2];
                Assert.Equal(0f, (leftSeam - rightSeam).Length(), precision: 6);
            }

            // Verify lazy BVH parity against brute-force highest Y on tile (7,7)
            float probeX = SionGroundCatalog.GetTileOrigin(7, 7).X + 83.4f;
            float probeZ = SionGroundCatalog.GetTileOrigin(7, 7).Z + 117.2f;
            Assert.True(cat.TrySampleGroundHighest(probeX, probeZ, out float bvhY, out Vector3 bvhN));
            Assert.True(BruteForceRaycastClosest(
                t0.ColPositions,
                t0.ColIndices,
                new Vector3(probeX, 500f, probeZ),
                new Vector3(0f, -1f, 0f),
                1000f,
                0.45f,
                out float bruteT,
                out Vector3 bruteN,
                out _));
            Assert.Equal(500f - bruteT, bvhY, precision: 4);
            Assert.InRange((bvhN - bruteN).Length(), 0f, 1e-4f);
        }

        [Fact]
        public void SionGroundCatalog_RejectsCorruptHeadersAndOutOfBoundsIndices()
        {
            var validTile = new RsgdTileInput(
                0, 0,
                new[] { new Vector3(0, 1, 0), new Vector3(0, 1, 10), new Vector3(10, 1, 0) },
                new (sbyte, sbyte)[] { (0, 0), (0, 0), (0, 0) },
                new[] { Vector2.Zero, Vector2.UnitY, Vector2.UnitX },
                new (byte, byte, byte, byte)[] { (9, 0, 255, 0), (9, 0, 255, 0), (9, 0, 255, 0) },
                new uint[] { 0, 1, 2 },
                new[] { new Vector3(0, 1, 0), new Vector3(0, 1, 10), new Vector3(10, 1, 0) },
                new uint[] { 0, 1, 2 });

            byte[] valid = BuildRsgdV1Bytes(new[] { validTile });

            // 1. Corrupt magic
            byte[] badMagic = (byte[])valid.Clone();
            badMagic[0] = (byte)'X';
            Assert.Throws<InvalidDataException>(() => SionGroundCatalog.ParseBytes(badMagic));

            // 2. Corrupt version
            byte[] badVer = (byte[])valid.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(badVer.AsSpan(4, 4), 2u);
            Assert.Throws<InvalidDataException>(() => SionGroundCatalog.ParseBytes(badVer));

            // 3. Truncated file
            Assert.Throws<InvalidDataException>(() => SionGroundCatalog.ParseBytes(valid[..100]));

            // 4. Out-of-bounds render index inside compressed payload
            var oobTile = validTile with { CcwRenderIndices = new uint[] { 0, 1, 99 } };
            byte[] badIdx = BuildRsgdV1Bytes(new[] { oobTile });
            var catOob = SionGroundCatalog.ParseBytes(badIdx);
            Assert.Throws<InvalidDataException>(() => catOob.TryGetTile(0, 0, out _));

            // 5. Out-of-bounds col index inside compressed payload
            var oobColTile = validTile with { CcwColIndices = new uint[] { 0, 1, 42 } };
            byte[] badColIdx = BuildRsgdV1Bytes(new[] { oobColTile });
            var catOobCol = SionGroundCatalog.ParseBytes(badColIdx);
            Assert.Throws<InvalidDataException>(() => catOobCol.TryGetTile(0, 0, out _));
        }
    }
}
