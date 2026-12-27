using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using RustToDust.Core;
using RustToDust.Ymir;
using Xunit;
using Ymir.Box3D;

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
        }

        [Fact]
        public void GroundSionRsgd_Loads256Tiles_ZeroInvertedDecks_ZeroSeamCracks_AndRimMatchesOuterDem()
        {
            var sion = SionMapLoader.Load();
            string rsgdPath = Path.Combine(sion.DirectoryPath, "ground_sion.rsgd");
            Assert.True(File.Exists(rsgdPath), $"Missing baked ground_sion.rsgd at '{rsgdPath}'");

            long fileBytes = new FileInfo(rsgdPath).Length;
            Assert.InRange(fileBytes, 1L, 110L * 1024L * 1024L);

            var ground = SionGroundCatalog.LoadBinary(rsgdPath);
            Assert.Equal(256, ground.PopulatedTileCount);
            Assert.Equal(0u, ground.Flags);
            Assert.True(ground.TotalRenderIndices / 3 > 200_000, $"Expected > 200k render tris, got {ground.TotalRenderIndices / 3}");
            Assert.True(ground.TotalColTris > 200_000, $"Expected > 200k col tris, got {ground.TotalColTris}");

            int checkedTiles = 0;
            int checkedHorizDecks = 0;
            int checkedGroundTris = 0;
            int checkedColTris = 0;
            int checkedCanalWallTris = 0;
            int tallWallColTris = 0;
            int asphaltWithHwDm = 0;
            float maxRimErr = 0f;

            for (int tz = 0; tz < SionGroundCatalog.TileGrid; tz++)
            {
                for (int tx = 0; tx < SionGroundCatalog.TileGrid; tx++)
                {
                    Assert.True(ground.HasTile(tx, tz), $"Tile ({tx},{tz}) missing render mesh");
                    Assert.True(ground.HasTileCollision(tx, tz), $"Tile ({tx},{tz}) missing collision mesh");
                    Assert.True(ground.TryGetTile(tx, tz, out var tile) && tile is not null, $"Failed to unpack tile ({tx},{tz})");
                    checkedTiles++;

                    // Check outer +/-1536m rim vertices against exact bilinear heightmap_outer.u16z
                    if (tx == 0 || tx == SionGroundCatalog.TileGrid - 1 || tz == 0 || tz == SionGroundCatalog.TileGrid - 1)
                    {
                        foreach (var p in tile!.Positions)
                        {
                            if (MathF.Abs(MathF.Abs(p.X) - SionGroundCatalog.ArenaHalfExtent) < 1e-3f ||
                                MathF.Abs(MathF.Abs(p.Z) - SionGroundCatalog.ArenaHalfExtent) < 1e-3f)
                            {
                                float outerY = sion.SampleOuterHeight(p.X, p.Z);
                                float err = MathF.Abs(p.Y - outerY);
                                if (err > maxRimErr) maxRimErr = err;
                                Assert.True(err <= 2e-3f,
                                    $"Tile ({tx},{tz}) rim vertex ({p.X:F2}, {p.Z:F2}) Y={p.Y:F4} != outerDEM {outerY:F4} (err={err:F4}m)");
                            }
                        }
                        foreach (var cp in tile.ColPositions)
                        {
                            if (MathF.Abs(MathF.Abs(cp.X) - SionGroundCatalog.ArenaHalfExtent) < 1e-3f ||
                                MathF.Abs(MathF.Abs(cp.Z) - SionGroundCatalog.ArenaHalfExtent) < 1e-3f)
                            {
                                float outerY = sion.SampleOuterHeight(cp.X, cp.Z);
                                float err = MathF.Abs(cp.Y - outerY);
                                Assert.True(err <= 2e-3f,
                                    $"Tile ({tx},{tz}) rim col vertex ({cp.X:F2}, {cp.Z:F2}) Y={cp.Y:F4} != outerDEM {outerY:F4} (err={err:F4}m)");
                            }
                        }
                    }

                    // CwRenderIndices is CW for Godot cull_back (swapped i1/i2 vs outward CCW)
                    for (int i = 0; i + 2 < tile!.CwRenderIndices.Length; i += 3)
                    {
                        int i0 = tile.CwRenderIndices[i];
                        int i1 = tile.CwRenderIndices[i + 2];
                        int i2 = tile.CwRenderIndices[i + 1];

                        var c = tile.ColorsRgba[i0];
                        byte surfByte = (byte)MathF.Round(c.X * 255f);
                        Assert.InRange(surfByte, (byte)0, (byte)SionGroundSurfaceClass.SetbackGravel);
                        var surf = (SionGroundSurfaceClass)surfByte;
                        byte feat = (byte)MathF.Round(c.Y * 255f);
                        const byte outerSkirtBit = 1 << 6;
                        if ((feat & outerSkirtBit) != 0 ||
                            surf == SionGroundSurfaceClass.GraniteCurb)
                        {
                            continue;
                        }

                        Vector3 e1 = tile.Positions[i1] - tile.Positions[i0];
                        Vector3 e2 = tile.Positions[i2] - tile.Positions[i0];
                        Vector3 cross = Vector3.Cross(e1, e2);
                        float len = cross.Length();
                        if (len <= 1e-6f) continue;

                        float ny = cross.Y / len;
                        if (surf == SionGroundSurfaceClass.CanalWall)
                        {
                            Assert.True(ny > 0.0f,
                                $"Tile ({tx},{tz}) CanalWall tri {i / 3} has inverted Ny={ny:F4}");
                            checkedCanalWallTris++;
                            continue;
                        }

                        bool isHorizDeck = surf <= SionGroundSurfaceClass.RoundaboutIsland;
                        if (isHorizDeck)
                        {
                            Assert.True(ny > 0.015f,
                                $"Tile ({tx},{tz}) horizontal deck tri {i / 3} (surf={surf}) has low/inverted Ny={ny:F3}");
                            if (surf == SionGroundSurfaceClass.Asphalt && (byte)MathF.Round(c.W * 255f) > 0)
                            {
                                asphaltWithHwDm++;
                            }
                            checkedHorizDecks++;
                        }
                        else
                        {
                            Assert.True(ny > 0.0f,
                                $"Tile ({tx},{tz}) ground tri {i / 3} (surf={surf}) has inverted Ny={ny:F3}");
                            checkedGroundTris++;
                        }
                    }

                    // ColIndices is outward CCW looking from +Y; 0 inverted triangles allowed
                    for (int i = 0; i + 2 < tile.ColIndices.Length; i += 3)
                    {
                        int c0 = tile.ColIndices[i];
                        int c1 = tile.ColIndices[i + 1];
                        int c2 = tile.ColIndices[i + 2];
                        Vector3 e1 = tile.ColPositions[c1] - tile.ColPositions[c0];
                        Vector3 e2 = tile.ColPositions[c2] - tile.ColPositions[c0];
                        Vector3 cross = Vector3.Cross(e1, e2);
                        float len = cross.Length();
                        if (len <= 1e-6f) continue;
                        float ny = cross.Y / len;
                        Assert.True(ny > 0.0f,
                            $"Tile ({tx},{tz}) collision tri {i / 3} has inverted Ny={ny:F3}");
                        if (ny <= 0.015f)
                        {
                            tallWallColTris++;
                        }
                        checkedColTris++;
                    }
                }
            }

            Assert.Equal(256, checkedTiles);
            Assert.True(checkedHorizDecks > 100_000);
            Assert.True(asphaltWithHwDm > 10_000);
            Assert.True(checkedGroundTris > 50_000);
            Assert.True(checkedColTris > 200_000);
            Assert.True(checkedCanalWallTris > 100);
            Assert.True(tallWallColTris > 100, $"Expected >100 tall vertical wall collision tris (0<ny<=0.015), got {tallWallColTris}");
            Assert.True(maxRimErr <= 2e-3f);

            // Verify <= 1e-3m cracks at 4m ticks and <= 2e-3m at 2m midpoints across all 30 interior 192m seams
            float maxSeamErr = 0f;
            int seamSamples = 0;
            int oneSidedCurbCrossings = 0;
            for (int tz = 0; tz < SionGroundCatalog.TileGrid; tz++)
            {
                float zBase = SionGroundCatalog.GetTileOrigin(0, tz).Z;
                for (int tx = 1; tx < SionGroundCatalog.TileGrid; tx++)
                {
                    float xSeam = SionGroundCatalog.GetTileOrigin(tx, tz).X;
                    Assert.True(ground.TryGetTile(tx - 1, tz, out var tLeft) && tLeft is not null);
                    Assert.True(ground.TryGetTile(tx, tz, out var tRight) && tRight is not null);
                    var bvhL = tLeft!.GetOrBuildColBvh();
                    var bvhR = tRight!.GetOrBuildColBvh();
                    for (int k = 1; k < 96; k++)
                    {
                        float zProbe = zBase + k * 2.0f;
                        Assert.True(ground.TrySampleGroundHighest(xSeam, zProbe, out _, out _, minNormalY: 0.015f),
                            $"Missing world ground hit at X={xSeam}, Z={zProbe}");
                        bool hitL = bvhL.RaycastVerticalHighest(xSeam, zProbe, out float yL, out _, minNormalY: 0.015f);
                        bool hitR = bvhR.RaycastVerticalHighest(xSeam, zProbe, out float yR, out _, minNormalY: 0.015f);
                        if (hitL && hitR)
                        {
                            float err = MathF.Abs(yL - yR);
                            if (err > 1.8f &&
                                bvhL.RaycastVerticalHighestBelow(xSeam, zProbe, MathF.Min(yL, yR) + 0.05f, out float gL, out _, minNormalY: 0.015f) &&
                                bvhR.RaycastVerticalHighestBelow(xSeam, zProbe, MathF.Min(yL, yR) + 0.05f, out float gR, out _, minNormalY: 0.015f))
                            {
                                err = MathF.Abs(gL - gR);
                            }
                            if (err > maxSeamErr) maxSeamErr = err;
                            float tol = (k % 2 == 0) ? 1e-3f : 2e-3f;
                            Assert.True(err <= tol,
                                $"Interior X-seam crack {err:F5}m > {tol:E1}m at ({xSeam}, {zProbe}): yL={yL:F4} vs yR={yR:F4}");
                            seamSamples++;
                        }
                        else
                        {
                            Assert.True(hitL || hitR, $"Both sides missing seam hit at X={xSeam}, Z={zProbe}");
                            oneSidedCurbCrossings++;
                        }
                    }
                }
            }
            for (int tx = 0; tx < SionGroundCatalog.TileGrid; tx++)
            {
                float xBase = SionGroundCatalog.GetTileOrigin(tx, 0).X;
                for (int tz = 1; tz < SionGroundCatalog.TileGrid; tz++)
                {
                    float zSeam = SionGroundCatalog.GetTileOrigin(tx, tz).Z;
                    Assert.True(ground.TryGetTile(tx, tz - 1, out var tTop) && tTop is not null);
                    Assert.True(ground.TryGetTile(tx, tz, out var tBot) && tBot is not null);
                    var bvhT = tTop!.GetOrBuildColBvh();
                    var bvhB = tBot!.GetOrBuildColBvh();
                    for (int k = 1; k < 96; k++)
                    {
                        float xProbe = xBase + k * 2.0f;
                        Assert.True(ground.TrySampleGroundHighest(xProbe, zSeam, out _, out _, minNormalY: 0.015f),
                            $"Missing world ground hit at X={xProbe}, Z={zSeam}");
                        bool hitT = bvhT.RaycastVerticalHighest(xProbe, zSeam, out float yT, out _, minNormalY: 0.015f);
                        bool hitB = bvhB.RaycastVerticalHighest(xProbe, zSeam, out float yB, out _, minNormalY: 0.015f);
                        if (hitT && hitB)
                        {
                            float err = MathF.Abs(yT - yB);
                            if (err > 1.8f &&
                                bvhT.RaycastVerticalHighestBelow(xProbe, zSeam, MathF.Min(yT, yB) + 0.05f, out float gT, out _, minNormalY: 0.015f) &&
                                bvhB.RaycastVerticalHighestBelow(xProbe, zSeam, MathF.Min(yT, yB) + 0.05f, out float gB, out _, minNormalY: 0.015f))
                            {
                                err = MathF.Abs(gT - gB);
                            }
                            if (err > maxSeamErr) maxSeamErr = err;
                            float tol = (k % 2 == 0) ? 1e-3f : 2e-3f;
                            Assert.True(err <= tol,
                                $"Interior Z-seam crack {err:F5}m > {tol:E1}m at ({xProbe}, {zSeam}): yT={yT:F4} vs yB={yB:F4}");
                            seamSamples++;
                        }
                        else
                        {
                            Assert.True(hitT || hitB, $"Both sides missing seam hit at X={xProbe}, Z={zSeam}");
                            oneSidedCurbCrossings++;
                        }
                    }
                }
            }
            Assert.True(seamSamples > 44_000, $"Expected >44k dual-sided 2m seam probes, got {seamSamples}");
            Assert.True(oneSidedCurbCrossings <= 20, $"Too many one-sided seam crossings: {oneSidedCurbCrossings}");
        }

        [Fact]
        public void GroundSionRsgd_OpenLaSionneCanal_AndBvhParityAcrossSionProbes()
        {
            var sion = SionMapLoader.Load();
            string rsgdPath = Path.Combine(sion.DirectoryPath, "ground_sion.rsgd");
            var ground = SionGroundCatalog.LoadBinary(rsgdPath);

            // 1. Open La Sionne canal strictly below adjacent banks
            Assert.True(ground.TrySampleGroundHighest(94.1f, 39.4f, out float canal1Y, out _));
            Assert.InRange(canal1Y, 17.0f, 18.8f);
            Assert.True(ground.TrySampleGroundHighest(97.0f, 35.0f, out float bank1NY, out _));
            Assert.True(ground.TrySampleGroundHighest(91.0f, 44.0f, out float bank1SY, out _));
            Assert.True(bank1NY >= canal1Y + 2.0f && bank1SY >= canal1Y + 2.0f,
                $"Expected open La Sionne trench at (94.1, 39.4): canal={canal1Y:F2}m, bankN={bank1NY:F2}m, bankS={bank1SY:F2}m");

            Assert.True(ground.TrySampleGroundHighest(460.4f, 295.0f, out float canal2Y, out _));
            Assert.InRange(canal2Y, 4.0f, 5.4f);
            Assert.True(ground.TrySampleGroundHighest(464.0f, 290.0f, out float bank2Y, out _));
            Assert.True(bank2Y >= canal2Y + 2.0f,
                $"Expected open La Sionne trench at (460.4, 295.0): canal={canal2Y:F2}m, bank={bank2Y:F2}m");

            // 2. La Sionne road bridges sit above open canal bed underneath
            (float bx, float bz)[] laSionneBridges =
            {
                (-33.6f, -48.6f),
                (-48.1f, -53.0f),
                (396.9f, 250.5f),
                (483.7f, 310.8f),
                (-89.1f, -67.5f),
                (1.4f, -29.3f),
            };
            foreach (var (bx, bz) in laSionneBridges)
            {
                int btx = Math.Clamp((int)MathF.Floor((bx + SionGroundCatalog.ArenaHalfExtent) / SionGroundCatalog.TileSizeMeters), 0, SionGroundCatalog.TileGrid - 1);
                int btz = Math.Clamp((int)MathF.Floor((bz + SionGroundCatalog.ArenaHalfExtent) / SionGroundCatalog.TileSizeMeters), 0, SionGroundCatalog.TileGrid - 1);
                Assert.True(ground.TryGetTile(btx, btz, out var btile) && btile is not null);
                var bbvh = btile!.GetOrBuildColBvh();
                Assert.True(bbvh.RaycastVerticalHighest(bx, bz, out float bridgeDeckY, out _, minNormalY: 0.45f),
                    $"Expected bridge deck hit at ({bx:F1}, {bz:F1})");
                Assert.True(bbvh.RaycastVerticalHighestBelow(bx, bz, bridgeDeckY - 0.5f, out float underCanalY, out _, minNormalY: 0.45f),
                    $"Expected open canal bed under bridge at ({bx:F1}, {bz:F1}) below deckY={bridgeDeckY:F2}m");
                Assert.True(bridgeDeckY - underCanalY >= 1.0f,
                    $"Expected bridge clearance >= 1.0m at ({bx:F1}, {bz:F1}): deck={bridgeDeckY:F2}m, bed={underCanalY:F2}m");
            }

            // 3. SionTriangleBvh raycast parity across urban / plaza / rail / canal / hillside probes
            (string Label, float X, float Z, float MinY, float MaxY)[] probes =
            {
                ("Place de la Planta", -346.7f, -118.1f, 29.0f, 30.5f),
                ("Rue du Grand-Pont", -178.6f, -225.6f, 33.8f, 35.0f),
                ("Av. de la Gare / Av. de France", -278.2f, 413.6f, 8.0f, 10.5f),
                ("Gare SBB rail corridor", -298.17f, 512.13f, 6.5f, 9.0f),
                ("La Sionne canal", 94.1f, 39.4f, 17.0f, 18.8f),
                ("Valere hillside", 113.17f, -211.13f, 126.0f, 130.0f),
                ("Tourbillon hillside", 330.17f, -510.13f, 170.0f, 174.0f),
                ("Clavau vineyard", 400.17f, -900.13f, 62.5f, 65.5f),
                ("Rhone riverbed", 182.17f, 825.13f, 0.2f, 2.0f),
                ("Stade de Tourbillon", 1015.17f, -160.13f, 5.5f, 7.5f),
            };
            foreach (var (label, px, pz, minY, maxY) in probes)
            {
                int ptx = Math.Clamp((int)MathF.Floor((px + SionGroundCatalog.ArenaHalfExtent) / SionGroundCatalog.TileSizeMeters), 0, SionGroundCatalog.TileGrid - 1);
                int ptz = Math.Clamp((int)MathF.Floor((pz + SionGroundCatalog.ArenaHalfExtent) / SionGroundCatalog.TileSizeMeters), 0, SionGroundCatalog.TileGrid - 1);
                Assert.True(ground.TryGetTile(ptx, ptz, out var ptile) && ptile is not null);
                Assert.True(ground.TrySampleGroundHighest(px, pz, out float bvhY, out Vector3 bvhN, minNormalY: 0.45f),
                    $"Expected BVH hit at {label} ({px}, {pz})");
                Assert.InRange(bvhY, minY, maxY);

                Assert.True(ptile!.GetOrBuildColBvh().RaycastClosest(
                    new Vector3(px, 500f, pz),
                    new Vector3(0f, -1f, 0f),
                    1000f,
                    out float bvhT,
                    out Vector3 bvhRayN,
                    out _,
                    minNormalY: 0.45f));
                Assert.True(BruteForceRaycastClosest(
                    ptile.ColPositions,
                    ptile.ColIndices,
                    new Vector3(px, 500f, pz),
                    new Vector3(0f, -1f, 0f),
                    1000f,
                    0.45f,
                    out float bruteT,
                    out Vector3 bruteN,
                    out _));
                Assert.Equal(500f - bruteT, 500f - bvhT, precision: 5);
                Assert.InRange((bvhRayN - bruteN).Length(), 0f, 1e-5f);
                Assert.InRange(MathF.Abs((500f - bruteT) - bvhY), 0f, 1e-3f);
                Assert.InRange((bvhN - bruteN).Length(), 0f, 1e-4f);
            }
        }

        [Fact]
        public void GroundSionRsgd_BatchH2Fixes_RclfClearance_ZeroRenderHoles_ClippedSeamCurbs_AndWallCol()
        {
            var sion = SionMapLoader.Load();
            string rsgdPath = Path.Combine(sion.DirectoryPath, "ground_sion.rsgd");
            var ground = SionGroundCatalog.LoadBinary(rsgdPath);

            // 1. Unclipped seam curb overhangs & double-deck Asphalt step fixed
            Assert.True(ground.TryGetTile(14, 8, out var tile14_8) && tile14_8 is not null);
            Assert.True(tile14_8!.GetOrBuildColBvh().RaycastVerticalHighest(1343.5f, 124.0f, out float y14_8, out _, minNormalY: 0.20f),
                "Expected clipped GraniteCurb hit inside tile (14,8) at (1343.5, 124.0)");
            Assert.True(TryRaycastRenderHighest(tile14_8, 1343.5f, 124.0f, out _, minNormalY: 0.015f),
                "Expected render hit inside tile (14,8) at (1343.5, 124.0)");

            Assert.True(ground.TryGetTile(1, 10, out var tile1_10) && tile1_10 is not null);
            Assert.True(tile1_10!.GetOrBuildColBvh().RaycastVerticalHighest(-1343.5f, 396.0f, out _, out _, minNormalY: 0.20f),
                "Expected clipped GraniteCurb hit inside tile (1,10) at (-1343.5, 396.0)");
            Assert.True(TryRaycastRenderHighest(tile1_10, -1343.5f, 396.0f, out _, minNormalY: 0.015f),
                "Expected render hit inside tile (1,10) at (-1343.5, 396.0)");

            Assert.True(ground.TryGetTile(2, 8, out var tile2_8) && tile2_8 is not null);
            Assert.True(ground.TryGetTile(2, 9, out var tile2_9) && tile2_9 is not null);
            Assert.True(tile2_8!.GetOrBuildColBvh().RaycastVerticalHighest(-960.05f, 192.0f, out float y2_8, out _, minNormalY: 0.20f));
            Assert.True(tile2_9!.GetOrBuildColBvh().RaycastVerticalHighest(-960.05f, 192.0f, out float y2_9, out _, minNormalY: 0.20f));
            Assert.InRange(MathF.Abs(y2_8 - y2_9), 0f, 1e-3f);

            Assert.True(ground.TryGetTile(12, 4, out var tile12_4) && tile12_4 is not null);
            Assert.True(ground.TryGetTile(13, 4, out var tile13_4) && tile13_4 is not null);
            Assert.True(tile12_4!.GetOrBuildColBvh().RaycastVerticalHighest(960.0f, -618.0f, out float y12_4, out _, minNormalY: 0.20f));
            Assert.True(tile13_4!.GetOrBuildColBvh().RaycastVerticalHighest(960.0f, -618.0f, out float y13_4, out _, minNormalY: 0.20f));
            Assert.InRange(MathF.Abs(y12_4 - y13_4), 0f, 2e-3f);

            // 2. Zero solid-collision render-MISS holes at reported coordinates and across central Sion 8m sweep
            (float X, float Z)[] reportedHoles =
            {
                (-160f, -284f), (-88f, -280f), (-96f, -276f), (-92f, -276f),
                (-108f, -268f), (-116f, -260f), (256f, 348f), (272f, 364f), (270.80f, 365.06f),
            };
            foreach (var (hx, hz) in reportedHoles)
            {
                int tx = Math.Clamp((int)MathF.Floor((hx + SionGroundCatalog.ArenaHalfExtent) / SionGroundCatalog.TileSizeMeters), 0, SionGroundCatalog.TileGrid - 1);
                int tz = Math.Clamp((int)MathF.Floor((hz + SionGroundCatalog.ArenaHalfExtent) / SionGroundCatalog.TileSizeMeters), 0, SionGroundCatalog.TileGrid - 1);
                Assert.True(ground.TryGetTile(tx, tz, out var hTile) && hTile is not null);
                if (hTile!.GetOrBuildColBvh().RaycastVerticalHighest(hx, hz, out float cy, out _, minNormalY: 0.015f))
                {
                    Assert.True(TryRaycastRenderHighest(hTile, hx, hz, out float ry, minNormalY: 0.0f),
                        $"Render-MISS hole over solid collision at ({hx}, {hz}) colY={cy:F3}");
                    Assert.True(MathF.Abs(ry - cy) <= 0.10f,
                        $"Render/col height mismatch at ({hx}, {hz}): render={ry:F3}, col={cy:F3}");
                }
            }

            // Build 4m render spatial grid per central tile [-600..600]^2 and verify 0 col-hit / render-MISS holes at 4m spacing
            int renderHoles = 0;
            for (int tz = 4; tz <= 11; tz++)
            {
                for (int tx = 4; tx <= 11; tx++)
                {
                    Assert.True(ground.TryGetTile(tx, tz, out var cTile) && cTile is not null);
                    var rGrid = BuildRenderGrid(cTile!, 4.0f);
                    var bvh = cTile!.GetOrBuildColBvh();
                    var org = SionGroundCatalog.GetTileOrigin(tx, tz);
                    float xStart = MathF.Max(-600f, org.X + 2f);
                    float xEnd = MathF.Min(600f, org.X + SionGroundCatalog.TileSizeMeters - 2f);
                    float zStart = MathF.Max(-600f, org.Z + 2f);
                    float zEnd = MathF.Min(600f, org.Z + SionGroundCatalog.TileSizeMeters - 2f);
                    for (float pz = zStart; pz <= zEnd; pz += 4.0f)
                    {
                        for (float px = xStart; px <= xEnd; px += 4.0f)
                        {
                            if (bvh.RaycastVerticalHighest(px, pz, out _, out _, minNormalY: 0.015f) &&
                                !TryRaycastRenderGrid(cTile, rGrid, px, pz, out _, minNormalY: 0.0f))
                            {
                                renderHoles++;
                            }
                        }
                    }
                }
            }
            Assert.Equal(0, renderHoles);

            // 3. RCLF cliff clearance: 0 points with TIN > RCLF + 0.05m across 6m cmask>=200 sweep & worst breach points
            string rclfPath = Path.Combine(sion.DirectoryPath, "valere_tourbillon_cliffs.rclf");
            string maskPath = Path.Combine(sion.DirectoryPath, "valere_tourbillon_cliff_mask.png");
            Assert.True(SionHeroCliffMesh.TryLoad(rclfPath, out var cliffMesh) && cliffMesh is not null);
            var (mw, mh, maskPixels) = DecodeR8Png(File.ReadAllBytes(maskPath));
            var rclfGrid = BuildRclfGrid(cliffMesh!, 0f, -750f, 780f, 650f, 2.0f);

            var tileRenderGrids = new Dictionary<(int Tx, int Tz), RenderGrid>();
            RenderGrid GetTileRenderGrid(int tx, int tz)
            {
                if (!tileRenderGrids.TryGetValue((tx, tz), out var g))
                {
                    Assert.True(ground.TryGetTile(tx, tz, out var t) && t is not null);
                    g = BuildRenderGrid(t!, 4.0f);
                    tileRenderGrids[(tx, tz)] = g;
                }
                return g;
            }

            int rclfBreaches = 0;
            int checkedMaskPts = 0;
            for (float pz = -747f; pz <= -100f; pz += 6.0f)
            {
                int fz = Math.Clamp((int)MathF.Round((pz + 750f) / 650f * (mh - 1)), 0, mh - 1);
                int tz = Math.Clamp((int)MathF.Floor((pz + SionGroundCatalog.ArenaHalfExtent) / SionGroundCatalog.TileSizeMeters), 0, SionGroundCatalog.TileGrid - 1);
                for (float px = 3f; px <= 780f; px += 6.0f)
                {
                    int fx = Math.Clamp((int)MathF.Round(px / 780f * (mw - 1)), 0, mw - 1);
                    if (maskPixels[fz * mw + fx] < 200) continue;
                    if (!TryQueryRclfMinY(cliffMesh!, rclfGrid, px, pz, out float rclfMinY)) continue;
                    checkedMaskPts++;
                    int tx = Math.Clamp((int)MathF.Floor((px + SionGroundCatalog.ArenaHalfExtent) / SionGroundCatalog.TileSizeMeters), 0, SionGroundCatalog.TileGrid - 1);
                    Assert.True(ground.TryGetTile(tx, tz, out var t) && t is not null);
                    var rg = GetTileRenderGrid(tx, tz);
                    if (TryRaycastRenderGrid(t!, rg, px, pz, out float tinRenderY, minNormalY: -1f) && tinRenderY > rclfMinY + 0.05f)
                    {
                        rclfBreaches++;
                    }
                }
            }
            Assert.True(checkedMaskPts > 1000);
            Assert.Equal(0, rclfBreaches);

            foreach (var (bx, bz) in new[] { (200.5f, -501.5f), (230.5f, -519.5f), (380.5f, -207.5f), (422.5f, -213.5f) })
            {
                if (TryQueryRclfMinY(cliffMesh!, rclfGrid, bx, bz, out float rclfMinY))
                {
                    int tx = Math.Clamp((int)MathF.Floor((bx + SionGroundCatalog.ArenaHalfExtent) / SionGroundCatalog.TileSizeMeters), 0, SionGroundCatalog.TileGrid - 1);
                    int tz = Math.Clamp((int)MathF.Floor((bz + SionGroundCatalog.ArenaHalfExtent) / SionGroundCatalog.TileSizeMeters), 0, SionGroundCatalog.TileGrid - 1);
                    Assert.True(ground.TryGetTile(tx, tz, out var t) && t is not null);
                    if (TryRaycastRenderHighest(t!, bx, bz, out float tinRenderY, minNormalY: -1f))
                    {
                        Assert.True(tinRenderY <= rclfMinY + 0.05f,
                            $"RCLF breach at ({bx}, {bz}): TIN={tinRenderY:F3} > RCLF+0.05={rclfMinY + 0.05f:F3}");
                    }
                }
            }

            // 4. Baker is decoupled from heightmap_05m.u16z and terrain_surface_mask.png
            DirectoryInfo? dir = new DirectoryInfo(sion.DirectoryPath);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "tools", "maps", "sion", "bake_sion_ground_tin.py")))
            {
                dir = dir.Parent;
            }
            if (dir is not null)
            {
                string bakerSrc = File.ReadAllText(Path.Combine(dir.FullName, "tools", "maps", "sion", "bake_sion_ground_tin.py"));
                Assert.DoesNotContain("heightmap_05m.u16z", bakerSrc, StringComparison.Ordinal);
                Assert.DoesNotContain("terrain_surface_mask.png", bakerSrc, StringComparison.Ordinal);
            }
        }

        private sealed class RenderGrid
        {
            public float OriginX;
            public float OriginZ;
            public float CellSize;
            public int GridN;
            public List<int>[] Cells = Array.Empty<List<int>>();
        }

        private static RenderGrid BuildRenderGrid(UnpackedGroundTile tile, float cellSize)
        {
            int n = (int)MathF.Ceiling(SionGroundCatalog.TileSizeMeters / cellSize);
            var cells = new List<int>[n * n];
            var origin = SionGroundCatalog.GetTileOrigin(tile.Tx, tile.Tz);
            float ox = origin.X;
            float oz = origin.Z;
            int triCount = tile.CwRenderIndices.Length / 3;
            for (int t = 0; t < triCount; t++)
            {
                int b = t * 3;
                Vector3 p0 = tile.Positions[tile.CwRenderIndices[b]];
                Vector3 p1 = tile.Positions[tile.CwRenderIndices[b + 2]];
                Vector3 p2 = tile.Positions[tile.CwRenderIndices[b + 1]];
                float minX = MathF.Min(p0.X, MathF.Min(p1.X, p2.X));
                float maxX = MathF.Max(p0.X, MathF.Max(p1.X, p2.X));
                float minZ = MathF.Min(p0.Z, MathF.Min(p1.Z, p2.Z));
                float maxZ = MathF.Max(p0.Z, MathF.Max(p1.Z, p2.Z));
                int ix0 = Math.Clamp((int)MathF.Floor((minX - ox) / cellSize), 0, n - 1);
                int ix1 = Math.Clamp((int)MathF.Floor((maxX - ox) / cellSize), 0, n - 1);
                int iz0 = Math.Clamp((int)MathF.Floor((minZ - oz) / cellSize), 0, n - 1);
                int iz1 = Math.Clamp((int)MathF.Floor((maxZ - oz) / cellSize), 0, n - 1);
                for (int cz = iz0; cz <= iz1; cz++)
                {
                    for (int cx = ix0; cx <= ix1; cx++)
                    {
                        int ci = cz * n + cx;
                        (cells[ci] ??= new List<int>(8)).Add(t);
                    }
                }
            }
            return new RenderGrid { OriginX = ox, OriginZ = oz, CellSize = cellSize, GridN = n, Cells = cells };
        }

        private static bool TryRaycastRenderGrid(
            UnpackedGroundTile tile,
            RenderGrid grid,
            float wx,
            float wz,
            out float bestY,
            float minNormalY)
        {
            bestY = float.NegativeInfinity;
            int cx = Math.Clamp((int)MathF.Floor((wx - grid.OriginX) / grid.CellSize), 0, grid.GridN - 1);
            int cz = Math.Clamp((int)MathF.Floor((wz - grid.OriginZ) / grid.CellSize), 0, grid.GridN - 1);
            var list = grid.Cells[cz * grid.GridN + cx];
            if (list is null) return false;
            bool hit = false;
            foreach (int t in list)
            {
                int b = t * 3;
                Vector3 p0 = tile.Positions[tile.CwRenderIndices[b]];
                Vector3 p1 = tile.Positions[tile.CwRenderIndices[b + 2]];
                Vector3 p2 = tile.Positions[tile.CwRenderIndices[b + 1]];
                if (TryEvalTriVertical(p0, p1, p2, wx, wz, minNormalY, out float y) && (!hit || y > bestY))
                {
                    bestY = y;
                    hit = true;
                }
            }
            return hit;
        }

        private static bool TryRaycastRenderHighest(
            UnpackedGroundTile tile,
            float wx,
            float wz,
            out float bestY,
            float minNormalY)
        {
            bestY = float.NegativeInfinity;
            bool hit = false;
            int triCount = tile.CwRenderIndices.Length / 3;
            for (int t = 0; t < triCount; t++)
            {
                int b = t * 3;
                Vector3 p0 = tile.Positions[tile.CwRenderIndices[b]];
                Vector3 p1 = tile.Positions[tile.CwRenderIndices[b + 2]];
                Vector3 p2 = tile.Positions[tile.CwRenderIndices[b + 1]];
                if (TryEvalTriVertical(p0, p1, p2, wx, wz, minNormalY, out float y) && (!hit || y > bestY))
                {
                    bestY = y;
                    hit = true;
                }
            }
            return hit;
        }

        private static bool TryEvalTriVertical(
            Vector3 p0,
            Vector3 p1,
            Vector3 p2,
            float wx,
            float wz,
            float minNormalY,
            out float hitY)
        {
            hitY = 0f;
            float minX = MathF.Min(p0.X, MathF.Min(p1.X, p2.X));
            float maxX = MathF.Max(p0.X, MathF.Max(p1.X, p2.X));
            float minZ = MathF.Min(p0.Z, MathF.Min(p1.Z, p2.Z));
            float maxZ = MathF.Max(p0.Z, MathF.Max(p1.Z, p2.Z));
            if (wx < minX - 1e-4f || wx > maxX + 1e-4f || wz < minZ - 1e-4f || wz > maxZ + 1e-4f)
            {
                return false;
            }
            Vector3 cross = Vector3.Cross(p1 - p0, p2 - p0);
            float len = cross.Length();
            if (len <= 1e-7f) return false;
            if (minNormalY > -1f && (cross.Y / len) < minNormalY) return false;

            float det = (p1.Z - p2.Z) * (p0.X - p2.X) + (p2.X - p1.X) * (p0.Z - p2.Z);
            if (MathF.Abs(det) < 1e-9f) return false;
            float w0 = ((p1.Z - p2.Z) * (wx - p2.X) + (p2.X - p1.X) * (wz - p2.Z)) / det;
            float w1 = ((p2.Z - p0.Z) * (wx - p2.X) + (p0.X - p2.X) * (wz - p2.Z)) / det;
            float w2 = 1f - w0 - w1;
            if (w0 < -1e-4f || w1 < -1e-4f || w2 < -1e-4f) return false;
            hitY = w0 * p0.Y + w1 * p1.Y + w2 * p2.Y;
            return true;
        }

        private static RenderGrid BuildRclfGrid(SionHeroCliffMesh mesh, float ox, float oz, float w, float h, float cellSize)
        {
            int gx = (int)MathF.Ceiling(w / cellSize);
            int gz = (int)MathF.Ceiling(h / cellSize);
            var cells = new List<int>[gx * gz];
            int triCount = mesh.TriangleCount;
            for (int t = 0; t < triCount; t++)
            {
                Vector3 p0 = mesh.GetPosition((int)mesh.GetIndex(t * 3 + 0));
                Vector3 p1 = mesh.GetPosition((int)mesh.GetIndex(t * 3 + 1));
                Vector3 p2 = mesh.GetPosition((int)mesh.GetIndex(t * 3 + 2));
                int ix0 = Math.Clamp((int)MathF.Floor((MathF.Min(p0.X, MathF.Min(p1.X, p2.X)) - ox) / cellSize), 0, gx - 1);
                int ix1 = Math.Clamp((int)MathF.Floor((MathF.Max(p0.X, MathF.Max(p1.X, p2.X)) - ox) / cellSize), 0, gx - 1);
                int iz0 = Math.Clamp((int)MathF.Floor((MathF.Min(p0.Z, MathF.Min(p1.Z, p2.Z)) - oz) / cellSize), 0, gz - 1);
                int iz1 = Math.Clamp((int)MathF.Floor((MathF.Max(p0.Z, MathF.Max(p1.Z, p2.Z)) - oz) / cellSize), 0, gz - 1);
                for (int cz = iz0; cz <= iz1; cz++)
                {
                    for (int cx = ix0; cx <= ix1; cx++)
                    {
                        (cells[cz * gx + cx] ??= new List<int>(16)).Add(t);
                    }
                }
            }
            return new RenderGrid { OriginX = ox, OriginZ = oz, CellSize = cellSize, GridN = gx, Cells = cells };
        }

        private static bool TryQueryRclfMinY(
            SionHeroCliffMesh mesh,
            RenderGrid grid,
            float wx,
            float wz,
            out float minY)
        {
            minY = float.PositiveInfinity;
            int cx = (int)MathF.Floor((wx - grid.OriginX) / grid.CellSize);
            int cz = (int)MathF.Floor((wz - grid.OriginZ) / grid.CellSize);
            int gz = grid.Cells.Length / grid.GridN;
            if (cx < 0 || cx >= grid.GridN || cz < 0 || cz >= gz) return false;
            var list = grid.Cells[cz * grid.GridN + cx];
            if (list is null) return false;
            bool hit = false;
            foreach (int t in list)
            {
                Vector3 p0 = mesh.GetPosition((int)mesh.GetIndex(t * 3 + 0));
                Vector3 p1 = mesh.GetPosition((int)mesh.GetIndex(t * 3 + 1));
                Vector3 p2 = mesh.GetPosition((int)mesh.GetIndex(t * 3 + 2));
                if (TryEvalTriVertical(p0, p1, p2, wx, wz, -1f, out float y) && (!hit || y < minY))
                {
                    minY = y;
                    hit = true;
                }
            }
            return hit;
        }

        private static (int Width, int Height, byte[] Pixels) DecodeR8Png(byte[] png)
        {
            int width = 0, height = 0;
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
                        4 => (byte)(v + PaethByte(a, b, c)),
                        _ => throw new InvalidDataException($"Unsupported PNG filter {filter}"),
                    };
                }
            }
            return (width, height, pixels);
        }

        private static byte PaethByte(byte a, byte b, byte c)
        {
            int p = a + b - c;
            int pa = Math.Abs(p - a);
            int pb = Math.Abs(p - b);
            int pc = Math.Abs(p - c);
            if (pa <= pb && pa <= pc) return a;
            return pb <= pc ? b : c;
        }

        [Fact]
        public void SionGroundCut3a_UsesTinModeWithZeroHeightfieldsAndImmutableGroundCraters()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            var state = session.State;
            var terrain = state.Terrain;
            var sion = state.SionMap!;

            Assert.True(sion.Ground.PopulatedTileCount > 0);
            Assert.True(terrain.IsTinMode);
            Assert.False(terrain.IsHeightmapMode);
            Assert.Equal(0, session.TileSync.ResidentTileCount);
            Assert.True(session.TileSync.ResidentStreetTileCount > 0);

            int hfBodies = 0;
            var view = session.World.View;
            for (int lane = 0; lane < view.Count; lane++)
            {
                if ((Box3DSoaKind)view.Kind[lane] == Box3DSoaKind.StaticHeightField)
                {
                    hfBodies++;
                }
            }
            Assert.Equal(0, hfBodies);

            // Exact BVH triangle normal and crater immutability on ground_sion.rsgd
            const float px = -178.0f;
            const float pz = -260.0f;
            Assert.True(sion.Ground.TrySampleGroundHighest(px, pz, out float bvhY, out Vector3 bvhN, minNormalY: 0.25f));
            Assert.Equal(bvhY, terrain.SampleHeight(px, pz), precision: 4);
            var (nx, ny, nz) = terrain.SampleNormal(px, pz);
            Assert.InRange((new Vector3(nx, ny, nz) - Vector3.Normalize(bvhN)).Length(), 0f, 1e-4f);

            state.ApplyTerrainStamp(new TerrainStampEvent
            {
                Kind = (byte)TerrainStampKind.Crater,
                X = px,
                Z = pz,
                Radius = 6f,
                Depth = 2.0f
            }, recordInLedger: true);
            Assert.Equal(bvhY, terrain.SampleHeight(px, pz), precision: 4);
            Assert.Equal(0f, terrain.SampleDeltaHeight(px, pz), precision: 5);
            Assert.Equal(0, session.TileSync.ResidentTileCount);
        }

        [Fact]
        public void SionGroundCut3a_RaycastVerticalLowestFindsRiverbedUnderBridge_AndWadingDistinguishesDeckVsBed()
        {
            var sion = SionMapLoader.Load();
            var ground = sion.Ground;
            Assert.True(ground.PopulatedTileCount > 0);

            var terrain = TerrainField.LoadGroundCatalog(
                ground, sion.Metadata.SizeMeters, sion.Metadata.MinY, sion.Metadata.MaxY, 42UL);

            // Verify synthetic underpass/bridge separation on SionTriangleBvh.RaycastVerticalLowest
            var synthPos = new Vector3[]
            {
                new(0, 10, 0), new(0, 10, 10), new(10, 10, 10), new(10, 10, 0),
                new(2, 18, 2), new(2, 18, 8), new(8, 18, 8), new(8, 18, 2),
            };
            var synthIdx = new int[] { 0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7 };
            var synthBvh = new SionTriangleBvh(synthPos, synthIdx);
            Assert.True(synthBvh.RaycastVerticalHighest(5f, 5f, out float synthTop, out _, minNormalY: 0.25f));
            Assert.True(synthBvh.RaycastVerticalLowest(5f, 5f, out float synthLow, out _, minNormalY: 0.25f));
            Assert.Equal(18f, synthTop, precision: 4);
            Assert.Equal(10f, synthLow, precision: 4);

            // Real Sion La Sionne / Rhone bridge deck vs riverbed
            (float bx, float bz)[] bridgeCandidates = { (-33.6f, -48.6f), (-48.1f, -53.0f), (396.9f, 250.5f), (1.4f, -29.3f) };
            bool checkedBridge = false;
            foreach (var (bx, bz) in bridgeCandidates)
            {
                if (!sion.IsWaterAt(bx, bz)) continue;
                if (ground.TrySampleGroundLowest(bx, bz, out float bedY, out _, 0.25f) &&
                    ground.TrySampleGroundHighest(bx, bz, out float deckY, out _, 0.25f) &&
                    deckY > bedY + 0.25f)
                {
                    float onDeckY = deckY + MatchRules.GetRideHeight(Catalog.Mule);
                    float onBedY = bedY + MatchRules.GetRideHeight(Catalog.Mule);
                    Assert.False(MatchState.IsPointWadingInWater(sion, terrain, Catalog.Mule, bx, onDeckY, bz, isGroundedActive: true));
                    Assert.True(MatchState.IsPointWadingInWater(sion, terrain, Catalog.Mule, bx, onBedY, bz, isGroundedActive: true));
                    checkedBridge = true;
                }
            }
            Assert.True(checkedBridge, "Expected at least one Sion bridge over water with Lowest < Highest");
        }

        [Fact]
        public void SionGroundCut3a_SlopedGroundDriveAndBridgeCrossing_WithoutStreetLiftOrHeightfields()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            var player = session.State.Contenders[0];
            Assert.True(session.State.Terrain.IsTinMode);
            Assert.Equal(0, session.TileSync.ResidentTileCount);

            // Place wheeled contender on sloped Rue du Grand-Pont and drive 30 ticks
            const float gx = -178f;
            const float gz = -260f;
            session.SetContenderPose(player.Id, gx, gz, yaw: 0f);
            float startX = player.X;
            float startZ = player.Z;
            for (int t = 0; t < 30; t++)
            {
                session.SetHumanInput(0, new PlayerInput(
                    Throttle: 1f,
                    Steer: 0f,
                    AimWorldX: gx,
                    AimWorldZ: gz + 50f,
                    Fire: false,
                    InteractPickup: false,
                    Brake: false));
                session.Step();
            }

            float disp = MathF.Sqrt((player.X - startX) * (player.X - startX) + (player.Z - startZ) * (player.Z - startZ));
            Assert.True(disp > 1.5f, $"Expected smooth TIN drive without streetLift, got disp={disp:F2}m");
            float expectedGroundY = session.State.Terrain.SampleHeight(player.X, player.Z);
            float rideH = MatchRules.GetRideHeight(player.Grid.Spec);
            Assert.InRange(player.Y, expectedGroundY + rideH - 0.35f, expectedGroundY + rideH + 0.55f);
            Assert.Equal(0, session.TileSync.ResidentTileCount);
        }

        private sealed class RecordingOrdnanceSink : IOrdnanceTargetSink
        {
            private readonly IOrdnanceTargetSink _inner;
            public readonly List<HitTargetKind> NonActorKinds = new();
            public int SplashCalls;
            public int StampCalls;

            public RecordingOrdnanceSink(IOrdnanceTargetSink inner) => _inner = inner;

            public Box3DSoaWorld World => _inner.World;
            public MatchState State => _inner.State;
            public bool HasLineOfSight(float x0, float y0, float z0, float x1, float y1, float z1) => _inner.HasLineOfSight(x0, y0, z0, x1, y1, z1);
            public bool TryResolveActor(ulong stableId, out bool isContender, out int index) => _inner.TryResolveActor(stableId, out isContender, out index);
            public Vector3 GetActorAimPosition(bool isContender, int index) => _inner.GetActorAimPosition(isContender, index);
            public void ApplyDirectHit(ulong targetStableId, (float X, float Y, float Z) hitPoint, Vector3 shotDir, Vector3 shooterPos, WeaponVisualClass weaponClass, string weaponId, bool isAirburst, float damage, float heatTransfer, ContenderState? shooterContender, string shooterLabel, bool isSpectatorShooter, int shooterEntityId) =>
                _inner.ApplyDirectHit(targetStableId, hitPoint, shotDir, shooterPos, weaponClass, weaponId, isAirburst, damage, heatTransfer, shooterContender, shooterLabel, isSpectatorShooter, shooterEntityId);
            public void ApplySplashDamage(Vector3 center, float radius, float splashDamage, float heatTransfer, WeaponVisualClass weaponClass, string weaponId, ContenderState? shooterContender, string shooterLabel, bool isSpectatorShooter, int shooterEntityId, ulong ignoreStableId)
            {
                SplashCalls++;
                _inner.ApplySplashDamage(center, radius, splashDamage, heatTransfer, weaponClass, weaponId, shooterContender, shooterLabel, isSpectatorShooter, shooterEntityId, ignoreStableId);
            }
            public void EmitTracer(Vector3 start, Vector3 end, uint colorRgba, float ttl, WeaponVisualClass weaponClass, string weaponId, bool isSpectatorShooter, int shooterEntityId) =>
                _inner.EmitTracer(start, end, colorRgba, ttl, weaponClass, weaponId, isSpectatorShooter, shooterEntityId);
            public void EmitNonActorHit(HitTargetKind targetKind, int targetId, Vector3 hitPoint, Vector3 normal, Vector3 shooterPos, WeaponVisualClass weaponClass, string weaponId, bool isAirburst, bool isSpectatorShooter, int shooterEntityId)
            {
                NonActorKinds.Add(targetKind);
                _inner.EmitNonActorHit(targetKind, targetId, hitPoint, normal, shooterPos, weaponClass, weaponId, isAirburst, isSpectatorShooter, shooterEntityId);
            }
            public void StampTerrainImpact(float x, float z, float craterRadius, float craterDepth, float scorchRadius)
            {
                StampCalls++;
                _inner.StampTerrainImpact(x, z, craterRadius, craterDepth, scorchRadius);
            }
            public void PrewarmBuildingRayTiles(Vector3 origin, Vector3 dir, float distance) => _inner.PrewarmBuildingRayTiles(origin, dir, distance);
            public bool TryRaycastNonResidentStatic(Vector3 origin, Vector3 dir, float maxDistance, out ulong stableId, out Vector3 point, out Vector3 normal, out float distance) =>
                _inner.TryRaycastNonResidentStatic(origin, dir, maxDistance, out stableId, out point, out normal, out distance);
            public void ApplyBuildingImpact(ulong targetStableId, Vector3 hitPoint, float splashRadius, float damage) => _inner.ApplyBuildingImpact(targetStableId, hitPoint, splashRadius, damage);
            public void PrewarmTreeRayTiles(Vector3 origin, Vector3 dir, float distance) => _inner.PrewarmTreeRayTiles(origin, dir, distance);
            public void ApplyTreeImpact(ulong targetStableId, Vector3 hitPoint, float splashRadius, float damage) => _inner.ApplyTreeImpact(targetStableId, hitPoint, splashRadius, damage);
            public void PrewarmFloodlightRayTiles(Vector3 origin, Vector3 dir, float distance) => _inner.PrewarmFloodlightRayTiles(origin, dir, distance);
            public void ApplyFloodlightImpact(ulong targetStableId, Vector3 hitPoint, float splashRadius, float damage) => _inner.ApplyFloodlightImpact(targetStableId, hitPoint, splashRadius, damage);
            public void ApplyCuratedPropImpact(ulong targetStableId, Vector3 hitPoint, float splashRadius, float damage) => _inner.ApplyCuratedPropImpact(targetStableId, hitPoint, splashRadius, damage);
            public bool TryHitAirborneTarget(Vector3 origin, Vector3 dir, float maxDist, ulong shooterStableId, out ulong targetStableId, out float hitDist, out Vector3 hitPoint, out Vector3 hitNormal) =>
                _inner.TryHitAirborneTarget(origin, dir, maxDist, shooterStableId, out targetStableId, out hitDist, out hitPoint, out hitNormal);
            public void ApplyAirborneTargetImpact(ulong targetStableId, Vector3 hitPoint, Vector3 shotDir, float damage, ContenderState? shooterContender, bool isSpectatorShooter, int shooterEntityId) =>
                _inner.ApplyAirborneTargetImpact(targetStableId, hitPoint, shotDir, damage, shooterContender, isSpectatorShooter, shooterEntityId);
        }

        [Fact]
        public void SionGroundCut3a_OrdnanceHitOnRsgdTile_ClassifiesAsTerrainAndLegacyStreetsRejected()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            var terrain = session.State.Terrain;
            var sion = session.State.SionMap!;
            Assert.True(terrain.IsTinMode);

            // Single-authority helper pins TIN street tiles as terrain ground
            Assert.True(Box3DPhysicsTileSync.IsTerrainGroundStableId(terrain, Box3DPhysicsTileSync.StreetTileStableIdBase + 7));
            Assert.True(Box3DPhysicsTileSync.IsTerrainGroundStableId(terrain, Box3DPhysicsTileSync.HeightfieldTileStableIdBase + 3));
            Assert.False(Box3DPhysicsTileSync.IsTerrainGroundStableId(terrain, Box3DPhysicsTileSync.BuildingTileStableIdBase + 1));

            // Ensure an RSGD tile is mounted on open Sion ground and verify Box3D hits StreetTileStableIdBase
            const float wx = -178f;
            const float wz = -260f;
            session.TileSync.EnsureStreetTileResidentForWorldPos(session.World, sion.Ground, wx, wz, terrain);
            float groundY = terrain.SampleHeight(wx, wz);
            var ray = session.CastStaticWorldRayClosest(new Vector3(wx, groundY + 4f, wz), new Vector3(0f, -8f, 0f));
            Assert.True(ray.Hit && Box3DPhysicsTileSync.IsStreetTileStableId(ray.StableId));

            var sink = new RecordingOrdnanceSink((IOrdnanceTargetSink)session);
            var ordnance = new OrdnanceRuntime(sink);
            var player = session.State.Contenders[0];
            var baseWeapon = ProceduralWeaponGenerator.CreateDreamWeapon(WeaponArchetypeKind.RotaryAutocannon);
            var dummyModule = new MountedModule(baseWeapon.Module, "hp.weapon.main", baseWeapon.Module.OptimalTemp);
            var muzzle = new Vector3(wx, ray.Point.Y + 3.0f, wz);

            // 1. Hitscan shot straight down into RSGD tile
            var hitscanDef = new OrdnanceNodeDef
            {
                Motion = OrdnanceMotion.HitscanBeam,
                VisualClass = WeaponVisualClass.KineticLight,
                DirectDamage = 25f,
                SplashDamage = 18f,
                SplashRadius = 4.5f,
                CraterRadius = 2.0f,
                CraterDepth = 0.5f,
                ScorchRadius = 2.5f,
                Range = 60f
            };
            ordnance.FireWeapon(new OrdnanceFireRequest(
                dummyModule,
                ArenaSession.ContenderStableIdBase + (ulong)player.Id,
                player,
                "TEST",
                false,
                player.Id,
                muzzle,
                muzzle,
                -Vector3.UnitY,
                3.0f,
                0f,
                0UL,
                hitscanDef,
                baseWeapon.Key));

            Assert.Contains(HitTargetKind.Terrain, sink.NonActorKinds);
            Assert.DoesNotContain(HitTargetKind.StaticCover, sink.NonActorKinds);
            Assert.True(sink.SplashCalls >= 1, $"Expected hitscan splash on RSGD terrain, got {sink.SplashCalls}");
            Assert.True(sink.StampCalls >= 1, $"Expected hitscan terrain impact stamp on RSGD terrain, got {sink.StampCalls}");

            // 2. Projectile shot straight down into RSGD tile
            sink.NonActorKinds.Clear();
            sink.SplashCalls = 0;
            sink.StampCalls = 0;
            var projDef = new OrdnanceNodeDef
            {
                Motion = OrdnanceMotion.Ballistic,
                VisualClass = WeaponVisualClass.KineticLight,
                InitialSpeed = 120f,
                DirectDamage = 25f,
                SplashDamage = 18f,
                SplashRadius = 4.5f,
                CraterRadius = 2.0f,
                CraterDepth = 0.5f,
                ScorchRadius = 2.5f,
                Range = 60f,
                MaxLifetime = 2.0f
            };
            ordnance.FireWeapon(new OrdnanceFireRequest(
                dummyModule,
                ArenaSession.ContenderStableIdBase + (ulong)player.Id,
                player,
                "TEST",
                false,
                player.Id,
                muzzle,
                muzzle,
                -Vector3.UnitY,
                3.0f,
                0f,
                0UL,
                projDef,
                baseWeapon.Key));
            for (int step = 0; step < 10 && sink.NonActorKinds.Count == 0; step++)
            {
                ordnance.Step(0.05f);
            }

            Assert.Contains(HitTargetKind.Terrain, sink.NonActorKinds);
            Assert.DoesNotContain(HitTargetKind.StaticCover, sink.NonActorKinds);
            Assert.True(sink.SplashCalls >= 1, $"Expected projectile splash on RSGD terrain, got {sink.SplashCalls}");
            Assert.True(sink.StampCalls >= 1, $"Expected projectile terrain impact stamp on RSGD terrain, got {sink.StampCalls}");
        }

        [Fact]
        public void RasterizeDerivedHeightU16_2049_MatchesGroundHighestAndIsFast()
        {
            string rsgdPath = Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..", "..",
                "assets", "maps", "sion", "ground_sion.rsgd");
            rsgdPath = Path.GetFullPath(rsgdPath);
            Assert.True(File.Exists(rsgdPath), $"Expected ground_sion.rsgd at {rsgdPath}");

            var ground = SionGroundCatalog.LoadBinary(rsgdPath);
            Assert.Equal(256, ground.PopulatedTileCount);

            // Warm tile decode once so we measure pure rasterization speed cleanly as well,
            // or measure cold/warm; even cold should be fast, warm is <100ms.
            const int GridRes = 2049;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            ushort[] grid = ground.RasterizeDerivedHeightU16(GridRes, out float minY, out float scale);
            sw.Stop();

            Assert.Equal(GridRes * GridRes, grid.Length);
            Assert.True(float.IsFinite(minY) && float.IsFinite(scale) && scale > 0f,
                $"Expected finite minY={minY}, scale={scale}");
            Assert.True(sw.ElapsedMilliseconds < 1500,
                $"Cold RasterizeDerivedHeightU16(2049) took {sw.ElapsedMilliseconds}ms");

            // Measure warm rasterization time (tiles already decoded in cache)
            sw.Restart();
            ushort[] gridWarm = ground.RasterizeDerivedHeightU16(GridRes, out float minYWarm, out float scaleWarm);
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 250,
                $"Warm RasterizeDerivedHeightU16(2049) took {sw.ElapsedMilliseconds}ms (budget < 250ms)");
            Assert.Equal(minY, minYWarm);
            Assert.Equal(scale, scaleWarm);

            // Verify bilinear parity against TrySampleGroundHighest across urban, hill, canal, and rim probes
            float mapSize = SionGroundCatalog.ArenaHalfExtent * 2f;
            float maxIdx = GridRes - 1;
            float SampleBilinear(float wx, float wz)
            {
                float gx = Math.Clamp((wx + SionGroundCatalog.ArenaHalfExtent) / mapSize * maxIdx, 0f, maxIdx);
                float gz = Math.Clamp((wz + SionGroundCatalog.ArenaHalfExtent) / mapSize * maxIdx, 0f, maxIdx);
                int x0 = (int)MathF.Floor(gx);
                int z0 = (int)MathF.Floor(gz);
                int x1 = Math.Min(GridRes - 1, x0 + 1);
                int z1 = Math.Min(GridRes - 1, z0 + 1);
                float fx = gx - x0;
                float fz = gz - z0;
                float h00 = minY + gridWarm[z0 * GridRes + x0] * scale;
                float h10 = minY + gridWarm[z0 * GridRes + x1] * scale;
                float h01 = minY + gridWarm[z1 * GridRes + x0] * scale;
                float h11 = minY + gridWarm[z1 * GridRes + x1] * scale;
                return (h00 * (1f - fx) + h10 * fx) * (1f - fz) + (h01 * (1f - fx) + h11 * fx) * fz;
            }

            var probes = new (float X, float Z)[]
            {
                (-190f, 100f),   // Place de la Planta
                (-288f, 426f),   // Av. de France commercial corner
                (20f, 10f),      // Rue du Grand-Pont
                (94f, 39f),      // La Sionne canal
                (380f, -260f),   // Valere / Tourbillon slope
                (750f, -900f),   // Clavau vineyards
                (-900f, 900f),   // Rhone plain
                (1536f, 0f),     // +X rim
                (-1536f, 512f),  // -X rim
                (0f, -1536f),    // -Z rim
                (0f, 1536f),     // +Z rim
            };

            var errs = new List<float>(probes.Length);
            foreach (var (px, pz) in probes)
            {
                Assert.True(ground.TrySampleGroundHighest(px, pz, out float exactY, out _, minNormalY: 0.25f),
                    $"Expected TrySampleGroundHighest hit at ({px},{pz})");
                float demY = SampleBilinear(px, pz);
                Assert.True(float.IsFinite(demY));
                errs.Add(MathF.Abs(demY - exactY));
            }
            errs.Sort();
            float medianErr = errs[errs.Count / 2];
            Assert.True(medianErr <= 0.15f,
                $"Expected median derived height error <= 0.15m, got {medianErr:F4}m (max={errs[^1]:F4}m)");
        }

        [Fact]
        public void GroundSionRsgd_ZeroUnbridgedInteriorVerticalSteps_OnAuditTiles()
        {
            var sion = SionMapLoader.Load();
            string rsgdPath = Path.Combine(sion.DirectoryPath, "ground_sion.rsgd");
            Assert.True(File.Exists(rsgdPath), $"Missing baked ground_sion.rsgd at '{rsgdPath}'");
            var ground = SionGroundCatalog.LoadBinary(rsgdPath);

            (int Tx, int Tz, string Label)[] auditTiles =
            {
                (8, 8, "La Sionne canal"),
                (5, 7, "bid=1932"),
                (6, 10, "modern_commercial_corner_se"),
                (15, 0, "rim_ne"),
            };

            const float epsSeam = 1e-3f;
            const float stepThreshold = 0.15f;

            foreach (var (tx, tz, label) in auditTiles)
            {
                Assert.True(ground.TryGetTile(tx, tz, out var tile) && tile is not null, $"Tile ({tx},{tz}) missing");
                var origin = SionGroundCatalog.GetTileOrigin(tx, tz);
                float tx0 = origin.X;
                float tz0 = origin.Z;
                float tx1 = tx0 + SionGroundCatalog.TileSizeMeters;
                float tz1 = tz0 + SionGroundCatalog.TileSizeMeters;

                var horizEdges = new Dictionary<((int, int), (int, int)), List<(float Ya, float Yb, float Ox, float Oz, byte Surf)>>();
                var wallTopEdges = new Dictionary<((int, int), (int, int)), List<(float TopYa, float TopYb, float MinY)>>();
                var wallVerts = new Dictionary<(int, int), List<(float TopY, float MinY)>>();

                int triCount = tile!.CwRenderIndices.Length / 3;
                for (int t = 0; t < triCount; t++)
                {
                    int b = t * 3;
                    int i0 = tile.CwRenderIndices[b];
                    int i1 = tile.CwRenderIndices[b + 2];
                    int i2 = tile.CwRenderIndices[b + 1];

                    Vector3 p0 = tile.Positions[i0];
                    Vector3 p1 = tile.Positions[i1];
                    Vector3 p2 = tile.Positions[i2];
                    Vector3 cross = Vector3.Cross(p1 - p0, p2 - p0);
                    float len = cross.Length();
                    if (len <= 1e-6f) continue;
                    float ny = cross.Y / len;

                    byte surf = (byte)MathF.Round(tile.ColorsRgba[i0].X * 255f);
                    byte feat = (byte)MathF.Round(tile.ColorsRgba[i0].Y * 255f);

                    const byte outerSkirtBit = 1 << 6;
                    // Record any wall/skirt triangle's edges as potential step bridges
                    bool isSkirtOrWall =
                        (feat & outerSkirtBit) != 0 ||
                        surf == (byte)SionGroundSurfaceClass.CanalWall ||
                        surf == (byte)SionGroundSurfaceClass.GraniteCurb ||
                        ny <= 0.35f;

                    if (isSkirtOrWall)
                    {
                        float minY = MathF.Min(p0.Y, MathF.Min(p1.Y, p2.Y));
                        for (int eIdx = 0; eIdx < 3; eIdx++)
                        {
                            Vector3 ea = eIdx == 0 ? p0 : (eIdx == 1 ? p1 : p2);
                            Vector3 eb = eIdx == 0 ? p1 : (eIdx == 1 ? p2 : p0);
                            var ka = ((int)MathF.Round(ea.X * 200f), (int)MathF.Round(ea.Z * 200f));
                            var kb = ((int)MathF.Round(eb.X * 200f), (int)MathF.Round(eb.Z * 200f));
                            if (ka == kb) continue;
                            var key = ka.CompareTo(kb) < 0 ? (ka, kb) : (kb, ka);
                            float ya = ka.CompareTo(kb) < 0 ? ea.Y : eb.Y;
                            float yb = ka.CompareTo(kb) < 0 ? eb.Y : ea.Y;
                            if (!wallTopEdges.TryGetValue(key, out var wlist))
                            {
                                wlist = new List<(float, float, float)>(2);
                                wallTopEdges[key] = wlist;
                            }
                            wlist.Add((ya, yb, minY));
                            if (!wallVerts.TryGetValue(ka, out var wva))
                            {
                                wva = new List<(float, float)>(2);
                                wallVerts[ka] = wva;
                            }
                            wva.Add((ea.Y, minY));
                            if (!wallVerts.TryGetValue(kb, out var wvb))
                            {
                                wvb = new List<(float, float)>(2);
                                wallVerts[kb] = wvb;
                            }
                            wvb.Add((eb.Y, minY));
                        }
                    }

                    if ((feat & outerSkirtBit) != 0 ||
                        surf == (byte)SionGroundSurfaceClass.CanalWall ||
                        surf == (byte)SionGroundSurfaceClass.GraniteCurb ||
                        ny <= 0.20f)
                    {
                        continue;
                    }

                    for (int eIdx = 0; eIdx < 3; eIdx++)
                    {
                        Vector3 ea = eIdx == 0 ? p0 : (eIdx == 1 ? p1 : p2);
                        Vector3 eb = eIdx == 0 ? p1 : (eIdx == 1 ? p2 : p0);
                        Vector3 ec = eIdx == 0 ? p2 : (eIdx == 1 ? p0 : p1);
                        var ka = ((int)MathF.Round(ea.X * 200f), (int)MathF.Round(ea.Z * 200f));
                        var kb = ((int)MathF.Round(eb.X * 200f), (int)MathF.Round(eb.Z * 200f));
                        if (ka == kb) continue;
                        var key = ka.CompareTo(kb) < 0 ? (ka, kb) : (kb, ka);
                        float ya = ka.CompareTo(kb) < 0 ? ea.Y : eb.Y;
                        float yb = ka.CompareTo(kb) < 0 ? eb.Y : ea.Y;
                        if (!horizEdges.TryGetValue(key, out var hlist))
                        {
                            hlist = new List<(float, float, float, float, byte)>(2);
                            horizEdges[key] = hlist;
                        }
                        hlist.Add((ya, yb, ec.X, ec.Z, surf));
                    }
                }

                int unbridged = 0;
                float worstDy = 0f;
                string worstDesc = "";

                foreach (var (key, list) in horizEdges)
                {
                    if (list.Count < 2) continue;
                    float ax = key.Item1.Item1 * 0.005f;
                    float az = key.Item1.Item2 * 0.005f;
                    float bx = key.Item2.Item1 * 0.005f;
                    float bz = key.Item2.Item2 * 0.005f;

                    // Skip tile seam edges (already conformed across adjacent tiles)
                    if ((MathF.Abs(ax - tx0) < epsSeam && MathF.Abs(bx - tx0) < epsSeam) ||
                        (MathF.Abs(ax - tx1) < epsSeam && MathF.Abs(bx - tx1) < epsSeam) ||
                        (MathF.Abs(az - tz0) < epsSeam && MathF.Abs(bz - tz0) < epsSeam) ||
                        (MathF.Abs(az - tz1) < epsSeam && MathF.Abs(bz - tz1) < epsSeam))
                    {
                        continue;
                    }

                    float minYa = float.PositiveInfinity, maxYa = float.NegativeInfinity;
                    float minYb = float.PositiveInfinity, maxYb = float.NegativeInfinity;
                    var hi = list[0];
                    var lo = list[0];
                    float hiAvg = float.NegativeInfinity, loAvg = float.PositiveInfinity;
                    foreach (var e in list)
                    {
                        if (e.Ya < minYa) minYa = e.Ya;
                        if (e.Ya > maxYa) maxYa = e.Ya;
                        if (e.Yb < minYb) minYb = e.Yb;
                        if (e.Yb > maxYb) maxYb = e.Yb;
                        float avg = 0.5f * (e.Ya + e.Yb);
                        if (avg > hiAvg) { hiAvg = avg; hi = e; }
                        if (avg < loAvg) { loAvg = avg; lo = e; }
                    }

                    float dy = MathF.Max(maxYa - minYa, maxYb - minYb);
                    if (dy <= stepThreshold) continue;

                    float ex = bx - ax;
                    float ez = bz - az;
                    float sHi = ex * (hi.Oz - az) - ez * (hi.Ox - ax);
                    float sLo = ex * (lo.Oz - az) - ez * (lo.Ox - ax);
                    if (sHi * sLo >= 0f) continue; // Same-side overlapping decks

                    // Check if bridged by a wall/skirt triangle attached to the high edge (or crossing-split sub-segment) reaching down to low Y
                    bool bridged = false;
                    float needTopA = MathF.Max(hi.Ya, lo.Ya);
                    float needTopB = MathF.Max(hi.Yb, lo.Yb);
                    float botA = MathF.Min(hi.Ya, lo.Ya);
                    float botB = MathF.Min(hi.Yb, lo.Yb);
                    float needBot = MathF.Max(botA, botB);
                    if (wallTopEdges.TryGetValue(key, out var walls))
                    {
                        foreach (var w in walls)
                        {
                            if (MathF.Abs(w.TopYa - needTopA) <= 0.12f &&
                                MathF.Abs(w.TopYb - needTopB) <= 0.12f &&
                                w.MinY <= needBot + 0.12f)
                            {
                                bridged = true;
                                break;
                            }
                        }
                    }
                    if (!bridged)
                    {
                        bool aNeeds = (needTopA - botA) > stepThreshold;
                        bool bNeeds = (needTopB - botB) > stepThreshold;
                        bool aOk = !aNeeds || (wallVerts.TryGetValue(key.Item1, out var wvaList) &&
                            wvaList.Exists(w => MathF.Abs(w.TopY - needTopA) <= 0.12f && w.MinY <= botA + 0.12f));
                        bool bOk = !bNeeds || (wallVerts.TryGetValue(key.Item2, out var wvbList) &&
                            wvbList.Exists(w => MathF.Abs(w.TopY - needTopB) <= 0.12f && w.MinY <= botB + 0.12f));
                        if (aOk && bOk)
                        {
                            bridged = true;
                        }
                    }

                    if (!bridged)
                    {
                        unbridged++;
                        if (dy > worstDy)
                        {
                            worstDy = dy;
                            worstDesc = $"({ax:F1},{az:F1})->({bx:F1},{bz:F1}) dy={dy:F2}m hiSurf={hi.Surf} loSurf={lo.Surf}";
                        }
                    }
                }

                Assert.True(unbridged == 0,
                    $"Tile ({tx},{tz}) [{label}] has {unbridged} unbridged interior vertical steps > {stepThreshold:F2}m (worst: {worstDesc})");
            }
        }
    }
}
