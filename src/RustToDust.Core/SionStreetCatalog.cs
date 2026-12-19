using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;

namespace RustToDust.Core
{
    public enum SionStreetSurfaceClass : byte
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
    }

    [Flags]
    public enum SionStreetFeatureMask : byte
    {
        None = 0,
        CrosswalkEndA = 1 << 0,
        CrosswalkEndB = 1 << 1,
        BusZigzag = 1 << 2,
        BlueZone = 1 << 3,
        DashedCenterline = 1 << 4,
        ContinuousEdgeLine = 1 << 5,
        OuterSkirt = 1 << 6,
        RoundaboutMarking = 1 << 7,
    }

    public sealed class UnpackedStreetTile
    {
        public UnpackedStreetTile(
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

        private const int ColGridRes = 64;
        private float[]? _colMaxYGrid;

        public float SampleMaxColY(float worldX, float worldZ)
        {
            var grid = System.Threading.Volatile.Read(ref _colMaxYGrid);
            if (grid is null)
            {
                grid = BuildColMaxYGrid();
                System.Threading.Volatile.Write(ref _colMaxYGrid, grid);
            }
            float tileMinX = -SionStreetCatalog.ArenaHalfExtent + Tx * SionStreetCatalog.TileSizeMeters;
            float tileMinZ = -SionStreetCatalog.ArenaHalfExtent + Tz * SionStreetCatalog.TileSizeMeters;
            int gx = Math.Clamp((int)((worldX - tileMinX) * (ColGridRes / SionStreetCatalog.TileSizeMeters)), 0, ColGridRes - 1);
            int gz = Math.Clamp((int)((worldZ - tileMinZ) * (ColGridRes / SionStreetCatalog.TileSizeMeters)), 0, ColGridRes - 1);
            return grid[gz * ColGridRes + gx];
        }

        private float[] BuildColMaxYGrid()
        {
            var grid = new float[ColGridRes * ColGridRes];
            Array.Fill(grid, float.NegativeInfinity);
            if (ColIndices.Length < 3)
            {
                return grid;
            }
            float tileMinX = -SionStreetCatalog.ArenaHalfExtent + Tx * SionStreetCatalog.TileSizeMeters;
            float tileMinZ = -SionStreetCatalog.ArenaHalfExtent + Tz * SionStreetCatalog.TileSizeMeters;
            float invCell = ColGridRes / SionStreetCatalog.TileSizeMeters;

            for (int i = 0; i + 2 < ColIndices.Length; i += 3)
            {
                var p0 = ColPositions[ColIndices[i]];
                var p1 = ColPositions[ColIndices[i + 1]];
                var p2 = ColPositions[ColIndices[i + 2]];
                float minX = MathF.Min(p0.X, MathF.Min(p1.X, p2.X));
                float maxX = MathF.Max(p0.X, MathF.Max(p1.X, p2.X));
                float minZ = MathF.Min(p0.Z, MathF.Min(p1.Z, p2.Z));
                float maxZ = MathF.Max(p0.Z, MathF.Max(p1.Z, p2.Z));
                float maxY = MathF.Max(p0.Y, MathF.Max(p1.Y, p2.Y));

                int x0 = Math.Clamp((int)MathF.Floor((minX - tileMinX) * invCell), 0, ColGridRes - 1);
                int x1 = Math.Clamp((int)MathF.Floor((maxX - tileMinX) * invCell), 0, ColGridRes - 1);
                int z0 = Math.Clamp((int)MathF.Floor((minZ - tileMinZ) * invCell), 0, ColGridRes - 1);
                int z1 = Math.Clamp((int)MathF.Floor((maxZ - tileMinZ) * invCell), 0, ColGridRes - 1);
                for (int gz = z0; gz <= z1; gz++)
                {
                    int row = gz * ColGridRes;
                    for (int gx = x0; gx <= x1; gx++)
                    {
                        if (maxY > grid[row + gx])
                        {
                            grid[row + gx] = maxY;
                        }
                    }
                }
            }
            return grid;
        }
    }

    public sealed class SionStreetCatalog
    {
        public const int TileGrid = 16;
        public const int TileCount = TileGrid * TileGrid;
        public const float TileSizeMeters = 192f;
        public const float ArenaHalfExtent = 1536f;
        public const int HeaderBytes = 40;
        public const int DirEntryBytes = 28;
        public const int DirectoryBytes = TileCount * DirEntryBytes;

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
        private readonly UnpackedStreetTile?[] _tileCache = new UnpackedStreetTile?[TileCount];

        public static readonly SionStreetCatalog Empty = new();

        private SionStreetCatalog()
        {
            _fileBytes = Array.Empty<byte>();
            _dir = new DirEntry[TileCount];
            AssetHash = string.Empty;
        }

        private SionStreetCatalog(
            byte[] fileBytes,
            DirEntry[] dir,
            int populatedTileCount,
            int totalRenderVerts,
            int totalRenderIndices,
            int totalColTris,
            string assetHash)
        {
            _fileBytes = fileBytes;
            _dir = dir;
            PopulatedTileCount = populatedTileCount;
            TotalRenderVerts = totalRenderVerts;
            TotalRenderIndices = totalRenderIndices;
            TotalColTris = totalColTris;
            AssetHash = assetHash;
        }

        public int PopulatedTileCount { get; }
        public int TotalRenderVerts { get; }
        public int TotalRenderIndices { get; }
        public int TotalColTris { get; }
        public string AssetHash { get; }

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

        public float SampleStreetMaxY(float worldX, float worldZ)
        {
            if (PopulatedTileCount == 0)
            {
                return float.NegativeInfinity;
            }
            int tx = Math.Clamp((int)MathF.Floor((worldX + ArenaHalfExtent) / TileSizeMeters), 0, TileGrid - 1);
            int tz = Math.Clamp((int)MathF.Floor((worldZ + ArenaHalfExtent) / TileSizeMeters), 0, TileGrid - 1);
            if (!HasTileCollision(tx, tz) || !TryGetTile(tx, tz, out var tile) || tile is null)
            {
                return float.NegativeInfinity;
            }
            return tile.SampleMaxColY(worldX, worldZ);
        }

        public static SionStreetCatalog LoadBinary(string path)
        {
            byte[] raw = File.ReadAllBytes(path);
            return ParseBytes(raw, path);
        }

        public static SionStreetCatalog ParseBytes(byte[] raw, string sourceName = "streets_sion.rstr")
        {
            if (raw.Length < HeaderBytes + DirectoryBytes)
            {
                throw new InvalidDataException($"RSTR file '{sourceName}' too small ({raw.Length} bytes).");
            }

            ReadOnlySpan<byte> hdr = raw.AsSpan(0, HeaderBytes);
            if (hdr[0] != (byte)'R' || hdr[1] != (byte)'S' || hdr[2] != (byte)'T' || hdr[3] != (byte)'R')
            {
                throw new InvalidDataException($"Invalid RSTR magic in '{sourceName}'.");
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(4, 4));
            if (version != 1)
            {
                throw new InvalidDataException($"Unsupported RSTR version {version} in '{sourceName}'.");
            }

            uint tileGrid = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(8, 4));
            if (tileGrid != TileGrid)
            {
                throw new InvalidDataException($"Unexpected RSTR tileGrid {tileGrid} != {TileGrid} in '{sourceName}'.");
            }

            int popCount = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(12, 4)));
            int totalRv = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(16, 4)));
            int totalRi = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(20, 4)));
            int totalCt = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(24, 4)));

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
                        throw new InvalidDataException($"RSTR tile {i} payload [{off}+{clen}] out of bounds in '{sourceName}'.");
                    }
                    if (rv > 65535u || cv > 65535u || (ri % 3u) != 0 || (ci % 3u) != 0)
                    {
                        throw new InvalidDataException($"RSTR tile {i} invalid counts in '{sourceName}'.");
                    }
                    countedPop++;
                }
                dir[i] = new DirEntry(off, clen, ulen, rv, ri, cv, ci);
            }

            if (countedPop != popCount)
            {
                throw new InvalidDataException($"RSTR populatedTileCount {popCount} != {countedPop} in '{sourceName}'.");
            }

            string assetHash = Convert.ToHexString(SHA256.HashData(raw)).Substring(0, 16).ToLowerInvariant();
            return new SionStreetCatalog(raw, dir, popCount, totalRv, totalRi, totalCt, assetHash);
        }

        public bool TryGetTile(int tx, int tz, out UnpackedStreetTile? tile)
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

            var cached = System.Threading.Volatile.Read(ref _tileCache[idx]);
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
                    System.Threading.Volatile.Write(ref _tileCache[idx], unpacked);
                    existing = unpacked;
                }
                tile = existing;
            }
            return tile is not null;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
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

        private UnpackedStreetTile DecodeTile(int tx, int tz, in DirEntry entry)
        {
            byte[] payload = new byte[entry.UncompressedLen];
            using (var ms = new MemoryStream(_fileBytes, (int)entry.Offset, (int)entry.CompressedLen, writable: false))
            using (var zlib = new ZLibStream(ms, CompressionMode.Decompress))
            {
                int total = 0;
                while (total < payload.Length)
                {
                    int read = zlib.Read(payload, total, payload.Length - total);
                    if (read <= 0)
                    {
                        throw new InvalidDataException($"Unexpected EOF decompressing RSTR tile ({tx},{tz}).");
                    }
                    total += read;
                }
            }

            int rv = (int)entry.RenderVertCount;
            int ri = (int)entry.RenderIndexCount;
            int cv = (int)entry.ColVertCount;
            int ci = (int)entry.ColIndexCount;

            int expectedLen = 24 + rv * 16 + ri * 2 + cv * 6 + ci * 2;
            if (payload.Length != expectedLen)
            {
                throw new InvalidDataException($"RSTR tile ({tx},{tz}) length mismatch: {payload.Length} != {expectedLen}.");
            }

            ReadOnlySpan<byte> p = payload;
            var origin = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(p.Slice(0, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(p.Slice(4, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(p.Slice(8, 4)));
            var scale = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(p.Slice(12, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(p.Slice(16, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(p.Slice(20, 4)));

            int off = 24;
            var positions = new Vector3[rv];
            var normals = new Vector3[rv];
            var uvs = new Vector2[rv];
            var colors = new Vector4[rv];
            var bmin = new Vector3(float.PositiveInfinity);
            var bmax = new Vector3(float.NegativeInfinity);

            for (int i = 0; i < rv; i++)
            {
                short qx = BinaryPrimitives.ReadInt16LittleEndian(p.Slice(off, 2));
                short qy = BinaryPrimitives.ReadInt16LittleEndian(p.Slice(off + 2, 2));
                short qz = BinaryPrimitives.ReadInt16LittleEndian(p.Slice(off + 4, 2));
                sbyte nx = unchecked((sbyte)p[off + 6]);
                sbyte ny = unchecked((sbyte)p[off + 7]);
                short qu = BinaryPrimitives.ReadInt16LittleEndian(p.Slice(off + 8, 2));
                short qv = BinaryPrimitives.ReadInt16LittleEndian(p.Slice(off + 10, 2));
                byte surf = p[off + 12];
                byte feat = p[off + 13];
                byte ao = p[off + 14];
                byte hwDm = p[off + 15];
                off += 16;

                var pos = new Vector3(
                    origin.X + qx * scale.X,
                    origin.Y + qy * scale.Y,
                    origin.Z + qz * scale.Z);
                positions[i] = pos;
                bmin = Vector3.Min(bmin, pos);
                bmax = Vector3.Max(bmax, pos);
                normals[i] = RcgaTileGeometry.DecodeOctNormal(nx, ny);
                uvs[i] = new Vector2(qu * 0.1f, qv * 0.01f);
                colors[i] = new Vector4(surf / 255f, feat / 255f, ao / 255f, hwDm / 255f);
            }

            var cwIndices = new int[ri];
            for (int i = 0; i < ri; i += 3)
            {
                ushort i0 = BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(off, 2));
                ushort i1 = BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(off + 2, 2));
                ushort i2 = BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(off + 4, 2));
                off += 6;
                if (i0 >= rv || i1 >= rv || i2 >= rv)
                {
                    throw new InvalidDataException($"RSTR tile ({tx},{tz}) render index out of range.");
                }
                // Flip CCW outward -> CW for Godot cull_back
                cwIndices[i] = i0;
                cwIndices[i + 1] = i2;
                cwIndices[i + 2] = i1;
            }

            var colPositions = new Vector3[cv];
            for (int i = 0; i < cv; i++)
            {
                short qx = BinaryPrimitives.ReadInt16LittleEndian(p.Slice(off, 2));
                short qy = BinaryPrimitives.ReadInt16LittleEndian(p.Slice(off + 2, 2));
                short qz = BinaryPrimitives.ReadInt16LittleEndian(p.Slice(off + 4, 2));
                off += 6;
                colPositions[i] = new Vector3(
                    origin.X + qx * scale.X,
                    origin.Y + qy * scale.Y,
                    origin.Z + qz * scale.Z);
            }

            var colIndices = new int[ci];
            for (int i = 0; i < ci; i++)
            {
                ushort idx = BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(off, 2));
                off += 2;
                if (idx >= cv)
                {
                    throw new InvalidDataException($"RSTR tile ({tx},{tz}) col index out of range.");
                }
                colIndices[i] = idx;
            }

            return new UnpackedStreetTile(tx, tz, bmin, bmax, positions, normals, uvs, colors, cwIndices, colPositions, colIndices);
        }
    }
}
