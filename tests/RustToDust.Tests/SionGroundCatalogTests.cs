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

        [Fact]
        public void SionGroundCatalog_RejectsMismatchedTotalsOverlapTrailingReservedEmptyOffsetAndSurfaceClass()
        {
            var tile0 = new RsgdTileInput(
                0, 0,
                new[] { new Vector3(0, 1, 0), new Vector3(0, 1, 10), new Vector3(10, 1, 0) },
                new (sbyte, sbyte)[] { (0, 0), (0, 0), (0, 0) },
                new[] { Vector2.Zero, Vector2.UnitY, Vector2.UnitX },
                new (byte, byte, byte, byte)[] { (9, 0, 255, 0), (9, 0, 255, 0), (9, 0, 255, 0) },
                new uint[] { 0, 1, 2 },
                new[] { new Vector3(0, 1, 0), new Vector3(0, 1, 10), new Vector3(10, 1, 0) },
                new uint[] { 0, 1, 2 });
            var tile1 = tile0 with { Tx = 1, Tz = 0 };

            byte[] valid2 = BuildRsgdV1Bytes(new[] { tile0, tile1 });

            // 1. Mismatched header totalRv / totalRi / totalCt
            byte[] badTotalRv = (byte[])valid2.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(badTotalRv.AsSpan(20, 4), 999999u);
            Assert.Throws<InvalidDataException>(() => SionGroundCatalog.ParseBytes(badTotalRv));

            byte[] badTotalRi = (byte[])valid2.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(badTotalRi.AsSpan(24, 4), 0u);
            Assert.Throws<InvalidDataException>(() => SionGroundCatalog.ParseBytes(badTotalRi));

            byte[] badTotalCt = (byte[])valid2.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(badTotalCt.AsSpan(28, 4), 777u);
            Assert.Throws<InvalidDataException>(() => SionGroundCatalog.ParseBytes(badTotalCt));

            // 2. Non-zero reserved header bytes 32..39
            byte[] badReserved = (byte[])valid2.Clone();
            badReserved[35] = 1;
            Assert.Throws<InvalidDataException>(() => SionGroundCatalog.ParseBytes(badReserved));

            // 3. Empty tile with non-zero offset (tile index 2 at HeaderBytes + 2 * DirEntryBytes)
            byte[] badEmptyOff = (byte[])valid2.Clone();
            int emptyDirOff = SionGroundCatalog.HeaderBytes + 2 * SionGroundCatalog.DirEntryBytes;
            BinaryPrimitives.WriteUInt32LittleEndian(badEmptyOff.AsSpan(emptyDirOff, 4), 12345u);
            Assert.Throws<InvalidDataException>(() => SionGroundCatalog.ParseBytes(badEmptyOff));

            // 4. Overlapping tile payloads (point tile 1 offset to tile 0 offset, keeping file length exact)
            byte[] overlap = (byte[])valid2.Clone();
            int dir0Off = SionGroundCatalog.HeaderBytes;
            int dir1Off = SionGroundCatalog.HeaderBytes + SionGroundCatalog.DirEntryBytes;
            uint off0 = BinaryPrimitives.ReadUInt32LittleEndian(overlap.AsSpan(dir0Off, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(overlap.AsSpan(dir1Off, 4), off0);
            Assert.Throws<InvalidDataException>(() => SionGroundCatalog.ParseBytes(overlap));

            // 5. Trailing garbage bytes (populated and empty catalogs)
            byte[] trailing = new byte[valid2.Length + 16];
            Buffer.BlockCopy(valid2, 0, trailing, 0, valid2.Length);
            Assert.Throws<InvalidDataException>(() => SionGroundCatalog.ParseBytes(trailing));

            byte[] emptyValid = BuildRsgdV1Bytes(Array.Empty<RsgdTileInput>());
            Assert.Equal(0, SionGroundCatalog.ParseBytes(emptyValid).PopulatedTileCount);
            byte[] emptyTrailing = new byte[emptyValid.Length + 4];
            Buffer.BlockCopy(emptyValid, 0, emptyTrailing, 0, emptyValid.Length);
            Assert.Throws<InvalidDataException>(() => SionGroundCatalog.ParseBytes(emptyTrailing));

            // 6. Invalid surfaceClass (16 and 255)
            var badSurfTile = tile0 with
            {
                Attrs = new (byte, byte, byte, byte)[] { (255, 0, 255, 0), (0, 0, 255, 0), (0, 0, 255, 0) }
            };
            var catBadSurf = SionGroundCatalog.ParseBytes(BuildRsgdV1Bytes(new[] { badSurfTile }));
            Assert.Throws<InvalidDataException>(() => catBadSurf.TryGetTile(0, 0, out _));

            var badSurf16Tile = tile0 with
            {
                Attrs = new (byte, byte, byte, byte)[] { (16, 0, 255, 0), (0, 0, 255, 0), (0, 0, 255, 0) }
            };
            var catBadSurf16 = SionGroundCatalog.ParseBytes(BuildRsgdV1Bytes(new[] { badSurf16Tile }));
            Assert.Throws<InvalidDataException>(() => catBadSurf16.TryGetTile(0, 0, out _));
        }

        [Fact]
        public void SionGroundCatalog_RejectsDecompressionBombsAndTruncatedAdler32Trailer()
        {
            // 1. Decompression bomb: 20-byte corrupt payload declaring rv=20_000_000, ulen=520_000_000
            uint headerAndDir = SionGroundCatalog.HeaderBytes + SionGroundCatalog.DirectoryBytes;
            byte[] bomb20 = new byte[headerAndDir + 20];
            bomb20[0] = (byte)'R'; bomb20[1] = (byte)'S'; bomb20[2] = (byte)'G'; bomb20[3] = (byte)'D';
            BinaryPrimitives.WriteUInt32LittleEndian(bomb20.AsSpan(4, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(bomb20.AsSpan(8, 4), (uint)SionGroundCatalog.TileGrid);
            BinaryPrimitives.WriteUInt32LittleEndian(bomb20.AsSpan(16, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(bomb20.AsSpan(20, 4), 20_000_000u);
            int d0 = SionGroundCatalog.HeaderBytes;
            BinaryPrimitives.WriteUInt32LittleEndian(bomb20.AsSpan(d0, 4), headerAndDir);
            BinaryPrimitives.WriteUInt32LittleEndian(bomb20.AsSpan(d0 + 4, 4), 20u);
            BinaryPrimitives.WriteUInt32LittleEndian(bomb20.AsSpan(d0 + 8, 4), 520_000_000u);
            BinaryPrimitives.WriteUInt32LittleEndian(bomb20.AsSpan(d0 + 12, 4), 20_000_000u);
            Assert.Throws<InvalidDataException>(() => SionGroundCatalog.ParseBytes(bomb20));

            // 2. Large corrupt payload (600 KB) passing ratio check in ParseBytes must still fail in DecodeTile without 520MB OOM
            byte[] bomb600k = new byte[headerAndDir + 600_000];
            Buffer.BlockCopy(bomb20, 0, bomb600k, 0, (int)headerAndDir);
            BinaryPrimitives.WriteUInt32LittleEndian(bomb600k.AsSpan(d0 + 4, 4), 600_000u);
            var catBomb600k = SionGroundCatalog.ParseBytes(bomb600k);
            Assert.Throws<InvalidDataException>(() => catBomb600k.TryGetTile(0, 0, out _));

            // 3. Truncated Adler-32 trailer (clen - 1) and corrupted Adler-32 byte
            var validTile = new RsgdTileInput(
                0, 0,
                new[] { new Vector3(0, 1, 0), new Vector3(0, 1, 10), new Vector3(10, 1, 0) },
                new (sbyte, sbyte)[] { (0, 0), (0, 0), (0, 0) },
                new[] { Vector2.Zero, Vector2.UnitY, Vector2.UnitX },
                new (byte, byte, byte, byte)[] { (0, 0, 255, 0), (0, 0, 255, 0), (0, 0, 255, 0) },
                new uint[] { 0, 1, 2 },
                new[] { new Vector3(0, 1, 0), new Vector3(0, 1, 10), new Vector3(10, 1, 0) },
                new uint[] { 0, 1, 2 });
            byte[] valid = BuildRsgdV1Bytes(new[] { validTile });

            uint origClen = BinaryPrimitives.ReadUInt32LittleEndian(valid.AsSpan(d0 + 4, 4));
            byte[] trunc = new byte[valid.Length - 1];
            Buffer.BlockCopy(valid, 0, trunc, 0, trunc.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(trunc.AsSpan(d0 + 4, 4), origClen - 1);
            var catTrunc = SionGroundCatalog.ParseBytes(trunc);
            Assert.Throws<InvalidDataException>(() => catTrunc.TryGetTile(0, 0, out _));

            byte[] badAdler = (byte[])valid.Clone();
            badAdler[^1] ^= 0xFF;
            var catBadAdler = SionGroundCatalog.ParseBytes(badAdler);
            Assert.Throws<InvalidDataException>(() => catBadAdler.TryGetTile(0, 0, out _));
        }

        [Fact]
        public void SionGroundCatalog_DecodesNonZeroOctNormalsAndDistinctRenderVsCollisionCounts()
        {
            var octs = new (sbyte Nx, sbyte Ny)[] { (42, -37), (-64, 19), (15, 51), (-20, -45) };
            var renderPos = new Vector3[]
            {
                new(1, 2, 1), new(1, 2, 11), new(11, 2, 11), new(11, 2, 1)
            };
            var renderIdx = new uint[] { 0, 1, 2, 0, 2, 3 };
            var colPos = new Vector3[]
            {
                new(1, 5, 1), new(1, 5, 11), new(11, 5, 1)
            };
            var colIdx = new uint[] { 0, 1, 2 };

            var tile = new RsgdTileInput(
                3, 4,
                renderPos,
                octs,
                new[] { Vector2.Zero, Vector2.UnitY, Vector2.One, Vector2.UnitX },
                new (byte, byte, byte, byte)[] { (1, 2, 200, 3), (2, 4, 180, 0), (3, 8, 160, 1), (4, 16, 140, 2) },
                renderIdx,
                colPos,
                colIdx);

            var cat = SionGroundCatalog.ParseBytes(BuildRsgdV1Bytes(new[] { tile }));
            Assert.Equal(4, cat.TotalRenderVerts);
            Assert.Equal(6, cat.TotalRenderIndices);
            Assert.Equal(1, cat.TotalColTris);
            Assert.True(cat.TryGetTile(3, 4, out var unpacked) && unpacked is not null);
            Assert.Equal(4, unpacked!.Positions.Length);
            Assert.Equal(3, unpacked.ColPositions.Length);
            Assert.NotEqual(unpacked.Positions.Length, unpacked.ColPositions.Length);

            for (int i = 0; i < octs.Length; i++)
            {
                Vector3 expected = RcgaTileGeometry.DecodeOctNormal(octs[i].Nx, octs[i].Ny);
                Assert.InRange((unpacked.Normals[i] - expected).Length(), 0f, 1e-6f);
            }
        }

        [Fact]
        public void SionTriangleBvh_SkipsNonFiniteTrianglesIsImmutableAndAlignsAabbSlack()
        {
            var positions = new Vector3[]
            {
                // Valid triangle 0 at x in [80, 90], z in [0, 10], y=12
                new(80, 12, 0), new(80, 12, 10), new(90, 12, 0),
                // Poisoned NaN triangle
                new(float.NaN, 10, 0), new(10, 10, 10), new(10, 10, 0),
                // Poisoned Inf triangle
                new(0, float.PositiveInfinity, 0), new(0, 5, 10), new(10, 5, 0),
                // Valid triangle 3 at x in [0, 10], z in [0, 10], y=5
                new(0, 5, 0), new(0, 5, 10), new(10, 5, 0),
            };
            var indices = new int[]
            {
                0, 1, 2,
                3, 4, 5,
                6, 7, 8,
                9, 10, 11,
            };

            var bvh = new SionTriangleBvh(positions, indices);
            Assert.Equal(2, bvh.TriangleCount);
            Assert.True(float.IsFinite(bvh.BoundsMin.X) && float.IsFinite(bvh.BoundsMin.Y) && float.IsFinite(bvh.BoundsMin.Z));
            Assert.True(float.IsFinite(bvh.BoundsMax.X) && float.IsFinite(bvh.BoundsMax.Y) && float.IsFinite(bvh.BoundsMax.Z));

            // Valid sibling RaycastClosest & RaycastVerticalHighest remain unpoisoned
            Assert.True(bvh.RaycastClosest(new Vector3(82, 20, 2), -Vector3.UnitY, 50f, out float t82, out _, out _));
            Assert.Equal(8f, t82, precision: 4);
            Assert.True(bvh.RaycastVerticalHighest(2, 2, out float y2, out _));
            Assert.Equal(5f, y2, precision: 4);

            // Mutate caller arrays after construction: BVH must remain immutable
            positions[9] = new Vector3(0, 99, 0);
            positions[0] = new Vector3(80, -99, 0);
            indices[0] = 9;
            Assert.True(bvh.RaycastVerticalHighest(2, 2, out float yAfterMut, out _));
            Assert.Equal(5f, yAfterMut, precision: 4);
            Assert.True(bvh.RaycastClosest(new Vector3(82, 20, 2), -Vector3.UnitY, 50f, out float tAfterMut, out _, out _));
            Assert.Equal(8f, tAfterMut, precision: 4);

            // AABB slack matches 1e-5f barycentric slack on axis-aligned boundary (-1e-6f grazing)
            Assert.True(bvh.RaycastVerticalHighest(-1e-6f, 2f, out float yGraze, out _));
            Assert.Equal(5f, yGraze, precision: 4);
            Assert.True(bvh.RaycastClosest(new Vector3(-1e-6f, 20f, 2f), -Vector3.UnitY, 50f, out float tGraze, out _, out _));
            Assert.Equal(15f, tGraze, precision: 4);
        }

        [Fact]
        public void SionTriangleBvh_RaycastVerticalHighestBelow_SeparatesOverpassAndUnderpass()
        {
            var positions = new Vector3[]
            {
                // Underpass floor at Y=10
                new(0, 10, 0), new(0, 10, 10), new(10, 10, 10), new(10, 10, 0),
                // Overpass deck at Y=20
                new(0, 20, 0), new(0, 20, 10), new(10, 20, 10), new(10, 20, 0),
                // Steep barrier at Y=25 with ny < 0.45
                new(4f, 10, 0), new(4.05f, 25, 0), new(4.05f, 25, 10), new(4f, 10, 10),
            };
            var indices = new int[]
            {
                0, 1, 2, 0, 2, 3,
                4, 5, 6, 4, 6, 7,
                8, 10, 9, 8, 11, 10,
            };

            var bvh = new SionTriangleBvh(positions, indices);
            Assert.True(bvh.RaycastVerticalHighest(5f, 5f, out float yTop, out _, minNormalY: 0.45f));
            Assert.Equal(20f, yTop, precision: 4);

            Assert.True(bvh.RaycastVerticalHighestBelow(5f, 5f, maxY: 15f, out float yUnder, out Vector3 nUnder, minNormalY: 0.45f));
            Assert.Equal(10f, yUnder, precision: 4);
            Assert.True(nUnder.Y > 0.99f);

            // Steep wall ignored by minNormalY=0.45 even when below maxY=24
            Assert.True(bvh.RaycastVerticalHighestBelow(4.03f, 5f, maxY: 24f, out float yWallFiltered, out _, minNormalY: 0.45f));
            Assert.Equal(20f, yWallFiltered, precision: 4);

            Assert.False(bvh.RaycastVerticalHighestBelow(5f, 5f, maxY: 9f, out float yNone, out _));
            Assert.True(float.IsNegativeInfinity(yNone));
        }

        [Fact]
        public void SionGroundAndStreetCatalog_Exact192mSeamHitQueriesAdjacentTileWhenPrimaryEmpty()
        {
            // Tile (0,0) ends cleanly at local x=192 (world x=-1344.0); tile (1,0) is empty.
            var groundTile00 = new RsgdTileInput(
                0, 0,
                new[] { new Vector3(0, 5, 0), new Vector3(0, 5, 192), new Vector3(192, 5, 192), new Vector3(192, 5, 0) },
                new (sbyte, sbyte)[] { (0, 0), (0, 0), (0, 0), (0, 0) },
                new[] { Vector2.Zero, Vector2.UnitY, Vector2.One, Vector2.UnitX },
                new (byte, byte, byte, byte)[] { (0, 0, 255, 0), (0, 0, 255, 0), (0, 0, 255, 0), (0, 0, 255, 0) },
                new uint[] { 0, 1, 2, 0, 2, 3 },
                new[] { new Vector3(0, 5, 0), new Vector3(0, 5, 192), new Vector3(192, 5, 192), new Vector3(192, 5, 0) },
                new uint[] { 0, 1, 2, 0, 2, 3 });

            var groundCat = SionGroundCatalog.ParseBytes(BuildRsgdV1Bytes(new[] { groundTile00 }));
            Assert.False(groundCat.HasTileCollision(1, 0));
            Assert.True(groundCat.TrySampleGroundHighest(-1344.0001f, -1440f, out float gyInside, out _));
            Assert.Equal(5f, gyInside, precision: 4);
            Assert.True(groundCat.TrySampleGroundHighest(-1344.0f, -1440f, out float gySeam, out _));
            Assert.Equal(5f, gySeam, precision: 4);

            // Same 192m seam verification on SionStreetCatalog (RSTR v1)
            byte[] rstrBytes = BuildSingleTileRstrV1(tx: 0, tz: 0, y: 7.5f);
            var streetCat = SionStreetCatalog.ParseBytes(rstrBytes);
            Assert.False(streetCat.HasTileCollision(1, 0));
            Assert.Equal(7.5f, streetCat.SampleStreetMaxY(-1344.0001f, -1440f), precision: 4);
            Assert.Equal(7.5f, streetCat.SampleStreetMaxY(-1344.0f, -1440f), precision: 4);
        }

        private static byte[] BuildSingleTileRstrV1(int tx, int tz, float y)
        {
            const int headerBytes = 40;
            const int dirBytes = 256 * 28;
            Vector3 origin = new(-1536f + tx * 192f, y, -1536f + tz * 192f);
            Vector3 scale = new(192f / 1000f, 1f, 192f / 1000f);

            // 4 col verts spanning [0, 192] x [0, 192] at local y=0 (world y)
            byte[] rawPayload = new byte[24 + 4 * 6 + 6 * 2];
            Span<byte> p = rawPayload;
            BinaryPrimitives.WriteSingleLittleEndian(p.Slice(0, 4), origin.X);
            BinaryPrimitives.WriteSingleLittleEndian(p.Slice(4, 4), origin.Y);
            BinaryPrimitives.WriteSingleLittleEndian(p.Slice(8, 4), origin.Z);
            BinaryPrimitives.WriteSingleLittleEndian(p.Slice(12, 4), scale.X);
            BinaryPrimitives.WriteSingleLittleEndian(p.Slice(16, 4), scale.Y);
            BinaryPrimitives.WriteSingleLittleEndian(p.Slice(20, 4), scale.Z);

            int off = 24;
            (short qx, short qy, short qz)[] verts = { (0, 0, 0), (0, 0, 1000), (1000, 0, 1000), (1000, 0, 0) };
            foreach (var v in verts)
            {
                BinaryPrimitives.WriteInt16LittleEndian(p.Slice(off, 2), v.qx);
                BinaryPrimitives.WriteInt16LittleEndian(p.Slice(off + 2, 2), v.qy);
                BinaryPrimitives.WriteInt16LittleEndian(p.Slice(off + 4, 2), v.qz);
                off += 6;
            }
            ushort[] idx = { 0, 1, 2, 0, 2, 3 };
            foreach (ushort id in idx)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(p.Slice(off, 2), id);
                off += 2;
            }

            byte[] comp;
            using (var ms = new MemoryStream())
            {
                using (var zs = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                {
                    zs.Write(rawPayload, 0, rawPayload.Length);
                }
                comp = ms.ToArray();
            }

            uint dataOff = (uint)(headerBytes + dirBytes);
            byte[] file = new byte[dataOff + comp.Length];
            file[0] = (byte)'R'; file[1] = (byte)'S'; file[2] = (byte)'T'; file[3] = (byte)'R';
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(8, 4), 16u);
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(12, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(24, 4), 2u);

            int dOff = headerBytes + (tz * 16 + tx) * 28;
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(dOff, 4), dataOff);
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(dOff + 4, 4), (uint)comp.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(dOff + 8, 4), (uint)rawPayload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(dOff + 20, 4), 4u);
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(dOff + 24, 4), 6u);
            Buffer.BlockCopy(comp, 0, file, (int)dataOff, comp.Length);
            return file;
        }
    }
}
