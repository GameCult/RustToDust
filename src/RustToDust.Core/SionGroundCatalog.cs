using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;

namespace RustToDust.Core
{
    public enum SionGroundSurfaceClass : byte
    {
        Asphalt = 0,
        OldTownPaves = 1,
        SidewalkGranite = 2,
        GraniteCurb = 3,
        PlazaPaves = 4,
        RailBallast = 5,
        SteelRailTimber = 6,
        StadiumPitchMarkings = 7,
        RoundaboutIsland = 8,
        MeadowTurf = 9,
        VineyardSoil = 10,
        ForestFloor = 11,
        AlpineRock = 12,
        RiverShingle = 13,
        CanalWall = 14,
        SetbackGravel = 15,
    }

    public sealed class UnpackedGroundTile
    {
        public UnpackedGroundTile(
            int tx,
            int tz,
            Vector3 boundsMin,
            Vector3 boundsMax,
            Vector3[] positions,
            Vector3[] normals,
            Vector2[] uvs,
            Vector4[] colorsRgba,
            int[] cwRenderIndices,
            Vector3[] colPositions,
            int[] colIndices)
        {
            Tx = tx;
            Tz = tz;
            BoundsMin = boundsMin;
            BoundsMax = boundsMax;
            Positions = positions;
            Normals = normals;
            Uvs = uvs;
            ColorsRgba = colorsRgba;
            CwRenderIndices = cwRenderIndices;
            ColPositions = colPositions;
            ColIndices = colIndices;
        }

        public int Tx { get; }
        public int Tz { get; }
        public Vector3 BoundsMin { get; }
        public Vector3 BoundsMax { get; }
        public Vector3[] Positions { get; }
        public Vector3[] Normals { get; }
        public Vector2[] Uvs { get; }
        public Vector4[] ColorsRgba { get; }
        public int[] CwRenderIndices { get; }
        public Vector3[] ColPositions { get; }
        public int[] ColIndices { get; }

        private SionTriangleBvh? _colBvh;

        public SionTriangleBvh GetOrBuildColBvh()
        {
            var bvh = Volatile.Read(ref _colBvh);
            if (bvh is not null)
            {
                return bvh;
            }
            var built = ColIndices.Length >= 3 && ColPositions.Length > 0
                ? new SionTriangleBvh(ColPositions, ColIndices)
                : SionTriangleBvh.Empty;
            var existing = Interlocked.CompareExchange(ref _colBvh, built, null);
            return existing ?? built;
        }
    }

    /// <summary>
    /// Binary reader/parser for RSGD v1 unified 16x16 tiled uint32 Sion ground TIN
    /// (<c>ground_sion.rsgd</c>). Zero Godot dependencies.
    /// </summary>
    public sealed class SionGroundCatalog
    {
        public const int TileGrid = 16;
        public const int TileCount = TileGrid * TileGrid;
        public const float TileSizeMeters = 192f;
        public const float ArenaHalfExtent = 1536f;
        public const int HeaderBytes = 40;
        public const int DirEntryBytes = 28;
        public const int DirectoryBytes = TileCount * DirEntryBytes;
        public const int RenderVertexBytes = 26;
        public const int ColVertexBytes = 12;

        private readonly record struct DirEntry(
            uint Offset,
            uint CompressedLen,
            uint UncompressedLen,
            uint RenderVertCount,
            uint RenderIndexCount,
            uint ColVertCount,
            uint ColIndexCount);

        private readonly byte[] _fileBytes;
        private readonly DirEntry[] _dir;
        private readonly object _tileLock = new();
        private readonly UnpackedGroundTile?[] _tileCache = new UnpackedGroundTile?[TileCount];

        public static readonly SionGroundCatalog Empty = new();

        private SionGroundCatalog()
        {
            _fileBytes = Array.Empty<byte>();
            _dir = new DirEntry[TileCount];
            AssetHash = string.Empty;
        }

        private SionGroundCatalog(
            byte[] fileBytes,
            DirEntry[] dir,
            uint flags,
            int populatedTileCount,
            int totalRenderVerts,
            int totalRenderIndices,
            int totalColTris,
            string assetHash)
        {
            _fileBytes = fileBytes;
            _dir = dir;
            Flags = flags;
            PopulatedTileCount = populatedTileCount;
            TotalRenderVerts = totalRenderVerts;
            TotalRenderIndices = totalRenderIndices;
            TotalColTris = totalColTris;
            AssetHash = assetHash;
        }

        public uint Flags { get; }
        public int PopulatedTileCount { get; }
        public int TotalRenderVerts { get; }
        public int TotalRenderIndices { get; }
        public int TotalColTris { get; }
        public string AssetHash { get; }

        public static Vector3 GetTileOrigin(int tx, int tz) =>
            new(-ArenaHalfExtent + tx * TileSizeMeters, 0f, -ArenaHalfExtent + tz * TileSizeMeters);

        public bool HasTile(int tx, int tz)
        {
            if ((uint)tx >= TileGrid || (uint)tz >= TileGrid)
            {
                return false;
            }
            return _dir[tz * TileGrid + tx].RenderIndexCount >= 3;
        }

        public bool HasTileCollision(int tx, int tz)
        {
            if ((uint)tx >= TileGrid || (uint)tz >= TileGrid)
            {
                return false;
            }
            return _dir[tz * TileGrid + tx].ColIndexCount >= 3;
        }

        public float SampleGroundMaxY(float worldX, float worldZ, float minNormalY = 0.45f)
        {
            return TrySampleGroundHighest(worldX, worldZ, out float hitY, out _, minNormalY)
                ? hitY
                : float.NegativeInfinity;
        }

        public bool TrySampleGroundHighest(
            float worldX,
            float worldZ,
            out float hitY,
            out Vector3 hitNormal,
            float minNormalY = 0.45f)
        {
            if (PopulatedTileCount == 0)
            {
                hitY = float.NegativeInfinity;
                hitNormal = Vector3.UnitY;
                return false;
            }
            int tx = Math.Clamp((int)MathF.Floor((worldX + ArenaHalfExtent) / TileSizeMeters), 0, TileGrid - 1);
            int tz = Math.Clamp((int)MathF.Floor((worldZ + ArenaHalfExtent) / TileSizeMeters), 0, TileGrid - 1);
            if (!HasTileCollision(tx, tz) || !TryGetTile(tx, tz, out var tile) || tile is null)
            {
                hitY = float.NegativeInfinity;
                hitNormal = Vector3.UnitY;
                return false;
            }
            return tile.GetOrBuildColBvh().RaycastVerticalHighest(worldX, worldZ, out hitY, out hitNormal, minNormalY);
        }

        public static SionGroundCatalog LoadBinary(string path)
        {
            byte[] raw = File.ReadAllBytes(path);
            return ParseBytes(raw, path);
        }

        public static SionGroundCatalog ParseBytes(byte[] raw, string sourceName = "ground_sion.rsgd")
        {
            if (raw is null)
            {
                throw new ArgumentNullException(nameof(raw));
            }
            if (raw.Length < HeaderBytes + DirectoryBytes)
            {
                throw new InvalidDataException($"RSGD file '{sourceName}' too small ({raw.Length} bytes).");
            }

            ReadOnlySpan<byte> hdr = raw.AsSpan(0, HeaderBytes);
            if (hdr[0] != (byte)'R' || hdr[1] != (byte)'S' || hdr[2] != (byte)'G' || hdr[3] != (byte)'D')
            {
                throw new InvalidDataException($"Invalid RSGD magic in '{sourceName}'.");
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(4, 4));
            if (version != 1)
            {
                throw new InvalidDataException($"Unsupported RSGD version {version} in '{sourceName}'.");
            }

            uint tileGrid = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(8, 4));
            if (tileGrid != TileGrid)
            {
                throw new InvalidDataException($"Unexpected RSGD tileGrid {tileGrid} != {TileGrid} in '{sourceName}'.");
            }

            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(12, 4));
            uint popCountU = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(16, 4));
            uint totalRvU = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(20, 4));
            uint totalRiU = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(24, 4));
            uint totalCtU = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(28, 4));
            if (popCountU > TileCount || totalRvU > int.MaxValue || totalRiU > int.MaxValue || totalCtU > int.MaxValue)
            {
                throw new InvalidDataException($"RSGD header counts out of range in '{sourceName}'.");
            }

            int popCount = (int)popCountU;
            int totalRv = (int)totalRvU;
            int totalRi = (int)totalRiU;
            int totalCt = (int)totalCtU;

            var dir = new DirEntry[TileCount];
            int dirOff = HeaderBytes;
            int countedPop = 0;
            for (int i = 0; i < TileCount; i++)
            {
                uint off = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(dirOff, 4));
                uint clen = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(dirOff + 4, 4));
                uint ulen = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(dirOff + 8, 4));
                uint rv = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(dirOff + 12, 4));
                uint ri = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(dirOff + 16, 4));
                uint cv = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(dirOff + 20, 4));
                uint ci = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(dirOff + 24, 4));
                dirOff += DirEntryBytes;

                if (clen > 0)
                {
                    if (off < HeaderBytes + DirectoryBytes || (ulong)off + clen > (ulong)raw.Length)
                    {
                        throw new InvalidDataException($"RSGD tile {i} payload [{off}+{clen}] out of bounds in '{sourceName}'.");
                    }
                    if ((ri % 3u) != 0 || (ci % 3u) != 0)
                    {
                        throw new InvalidDataException($"RSGD tile {i} index count not divisible by 3 in '{sourceName}'.");
                    }
                    if (rv > int.MaxValue / RenderVertexBytes ||
                        ri > int.MaxValue / 4 ||
                        cv > int.MaxValue / ColVertexBytes ||
                        ci > int.MaxValue / 4)
                    {
                        throw new InvalidDataException($"RSGD tile {i} counts overflow limits in '{sourceName}'.");
                    }
                    ulong expectedUlen = (ulong)rv * RenderVertexBytes + (ulong)ri * 4UL + (ulong)cv * ColVertexBytes + (ulong)ci * 4UL;
                    if (expectedUlen != ulen || ulen > int.MaxValue)
                    {
                        throw new InvalidDataException($"RSGD tile {i} uncompressed length {ulen} != expected {expectedUlen} in '{sourceName}'.");
                    }
                    countedPop++;
                }
                else if (ulen != 0 || rv != 0 || ri != 0 || cv != 0 || ci != 0)
                {
                    throw new InvalidDataException($"RSGD empty tile {i} has non-zero counts in '{sourceName}'.");
                }

                dir[i] = new DirEntry(off, clen, ulen, rv, ri, cv, ci);
            }

            if (countedPop != popCount)
            {
                throw new InvalidDataException($"RSGD populatedTileCount {popCount} != {countedPop} in '{sourceName}'.");
            }

            string assetHash = Convert.ToHexString(SHA256.HashData(raw)).Substring(0, 16).ToLowerInvariant();
            return new SionGroundCatalog(raw, dir, flags, popCount, totalRv, totalRi, totalCt, assetHash);
        }

        public bool TryGetTile(int tx, int tz, out UnpackedGroundTile? tile)
        {
            if ((uint)tx >= TileGrid || (uint)tz >= TileGrid)
            {
                tile = null;
                return false;
            }
            int idx = tz * TileGrid + tx;
            if (_dir[idx].CompressedLen == 0)
            {
                tile = null;
                return false;
            }

            var cached = Volatile.Read(ref _tileCache[idx]);
            if (cached is not null)
            {
                tile = cached;
                return true;
            }

            var unpacked = DecodeTile(tx, tz, in _dir[idx]);
            lock (_tileLock)
            {
                var existing = _tileCache[idx];
                if (existing is null)
                {
                    Volatile.Write(ref _tileCache[idx], unpacked);
                    existing = unpacked;
                }
                tile = existing;
            }
            return tile is not null;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public bool BuildTileCollisionMesh(int tx, int tz, List<Vector3> outVerts, List<int> outIndices)
        {
            outVerts.Clear();
            outIndices.Clear();
            if (!TryGetTile(tx, tz, out var tile) || tile is null || tile.ColIndices.Length < 3)
            {
                return false;
            }

            outVerts.AddRange(tile.ColPositions);
            outIndices.AddRange(tile.ColIndices);
            return true;
        }

        private UnpackedGroundTile DecodeTile(int tx, int tz, in DirEntry entry)
        {
            int ulen = checked((int)entry.UncompressedLen);
            byte[] payload = new byte[ulen];
            using (var ms = new MemoryStream(_fileBytes, (int)entry.Offset, (int)entry.CompressedLen, writable: false))
            using (var zlib = new ZLibStream(ms, CompressionMode.Decompress))
            {
                int total = 0;
                while (total < payload.Length)
                {
                    int read = zlib.Read(payload, total, payload.Length - total);
                    if (read <= 0)
                    {
                        throw new InvalidDataException($"Unexpected EOF decompressing RSGD tile ({tx},{tz}).");
                    }
                    total += read;
                }
                if (zlib.ReadByte() != -1)
                {
                    throw new InvalidDataException($"Trailing bytes decompressing RSGD tile ({tx},{tz}).");
                }
            }

            int rv = (int)entry.RenderVertCount;
            int ri = (int)entry.RenderIndexCount;
            int cv = (int)entry.ColVertCount;
            int ci = (int)entry.ColIndexCount;

            int expectedLen = checked(rv * RenderVertexBytes + ri * 4 + cv * ColVertexBytes + ci * 4);
            if (payload.Length != expectedLen)
            {
                throw new InvalidDataException($"RSGD tile ({tx},{tz}) length mismatch: {payload.Length} != {expectedLen}.");
            }

            Vector3 origin = GetTileOrigin(tx, tz);
            ReadOnlySpan<byte> p = payload;
            int off = 0;

            var positions = new Vector3[rv];
            var normals = new Vector3[rv];
            var uvs = new Vector2[rv];
            var colors = new Vector4[rv];
            var bmin = new Vector3(float.PositiveInfinity);
            var bmax = new Vector3(float.NegativeInfinity);

            for (int i = 0; i < rv; i++)
            {
                float lx = BinaryPrimitives.ReadSingleLittleEndian(p.Slice(off, 4));
                float ly = BinaryPrimitives.ReadSingleLittleEndian(p.Slice(off + 4, 4));
                float lz = BinaryPrimitives.ReadSingleLittleEndian(p.Slice(off + 8, 4));
                sbyte nx = unchecked((sbyte)p[off + 12]);
                sbyte ny = unchecked((sbyte)p[off + 13]);
                float u = BinaryPrimitives.ReadSingleLittleEndian(p.Slice(off + 14, 4));
                float v = BinaryPrimitives.ReadSingleLittleEndian(p.Slice(off + 18, 4));
                byte surf = p[off + 22];
                byte feat = p[off + 23];
                byte ao = p[off + 24];
                byte reserved = p[off + 25];
                off += RenderVertexBytes;

                if (!float.IsFinite(lx) || !float.IsFinite(ly) || !float.IsFinite(lz) ||
                    !float.IsFinite(u) || !float.IsFinite(v))
                {
                    throw new InvalidDataException($"RSGD tile ({tx},{tz}) non-finite render vertex {i}.");
                }

                var pos = new Vector3(origin.X + lx, origin.Y + ly, origin.Z + lz);
                positions[i] = pos;
                bmin = Vector3.Min(bmin, pos);
                bmax = Vector3.Max(bmax, pos);
                normals[i] = RcgaTileGeometry.DecodeOctNormal(nx, ny);
                uvs[i] = new Vector2(u, v);
                colors[i] = new Vector4(surf / 255f, feat / 255f, ao / 255f, reserved / 255f);
            }

            if (rv == 0)
            {
                bmin = origin;
                bmax = origin;
            }

            var cwIndices = new int[ri];
            for (int i = 0; i < ri; i += 3)
            {
                uint i0 = BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(off, 4));
                uint i1 = BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(off + 4, 4));
                uint i2 = BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(off + 8, 4));
                off += 12;
                if (i0 >= (uint)rv || i1 >= (uint)rv || i2 >= (uint)rv)
                {
                    throw new InvalidDataException($"RSGD tile ({tx},{tz}) render index out of range.");
                }
                // Flip CCW outward -> CW for Godot cull_back
                cwIndices[i] = (int)i0;
                cwIndices[i + 1] = (int)i2;
                cwIndices[i + 2] = (int)i1;
            }

            var colPositions = new Vector3[cv];
            for (int i = 0; i < cv; i++)
            {
                float lx = BinaryPrimitives.ReadSingleLittleEndian(p.Slice(off, 4));
                float ly = BinaryPrimitives.ReadSingleLittleEndian(p.Slice(off + 4, 4));
                float lz = BinaryPrimitives.ReadSingleLittleEndian(p.Slice(off + 8, 4));
                off += ColVertexBytes;

                if (!float.IsFinite(lx) || !float.IsFinite(ly) || !float.IsFinite(lz))
                {
                    throw new InvalidDataException($"RSGD tile ({tx},{tz}) non-finite col vertex {i}.");
                }
                colPositions[i] = new Vector3(origin.X + lx, origin.Y + ly, origin.Z + lz);
            }

            var colIndices = new int[ci];
            for (int i = 0; i < ci; i++)
            {
                uint idx = BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(off, 4));
                off += 4;
                if (idx >= (uint)cv)
                {
                    throw new InvalidDataException($"RSGD tile ({tx},{tz}) col index out of range.");
                }
                colIndices[i] = (int)idx;
            }

            return new UnpackedGroundTile(tx, tz, bmin, bmax, positions, normals, uvs, colors, cwIndices, colPositions, colIndices);
        }
    }
}
