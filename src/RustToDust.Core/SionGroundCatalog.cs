using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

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

        public float SampleGroundMinY(float worldX, float worldZ, float minNormalY = 0.25f)
        {
            return TrySampleGroundLowest(worldX, worldZ, out float hitY, out _, minNormalY)
                ? hitY
                : float.NegativeInfinity;
        }

        public bool TrySampleGroundHighest(
            float worldX,
            float worldZ,
            out float hitY,
            out Vector3 hitNormal,
            float minNormalY = 0.45f) =>
            TrySampleGroundCore(worldX, worldZ, minNormalY, pickHighest: true, out hitY, out hitNormal);

        public bool TrySampleGroundLowest(
            float worldX,
            float worldZ,
            out float hitY,
            out Vector3 hitNormal,
            float minNormalY = 0.25f) =>
            TrySampleGroundCore(worldX, worldZ, minNormalY, pickHighest: false, out hitY, out hitNormal);

        /// <summary>
        /// Rasterizes all upward-facing (<c>ny &gt;= 0.25</c>) collision triangles across the 16x16
        /// <c>ground_sion.rsgd</c> tiles into a contiguous <c>gridRes x gridRes</c> R16Unorm height grid
        /// covering <c>[-ArenaHalfExtent, +ArenaHalfExtent]</c> (0 disk bytes; feeds derived GPU height
        /// cache <c>TerrainRenderer.SionDemTex</c> for GroundCover and WorldCity).
        /// </summary>
        public ushort[] RasterizeDerivedHeightU16(int gridRes, out float minY, out float scale)
        {
            if (gridRes < 2)
            {
                throw new ArgumentOutOfRangeException(nameof(gridRes), gridRes, "gridRes must be >= 2.");
            }

            int totalTexels = checked(gridRes * gridRes);
            var result = new ushort[totalTexels];
            if (PopulatedTileCount == 0)
            {
                minY = 0f;
                scale = 1f / 65535f;
                return result;
            }

            var heights = new float[totalTexels];
            Array.Fill(heights, float.NegativeInfinity);

            float mapSize = ArenaHalfExtent * 2f;
            float maxIdx = gridRes - 1;
            float invStep = maxIdx / mapSize;
            float step = mapSize / maxIdx;
            const float MinNormalYSq = 0.25f * 0.25f;
            const float BarySlack = 1e-4f;

            Parallel.For(0, TileCount, tileIdx =>
            {
                int tx = tileIdx % TileGrid;
                int tz = tileIdx / TileGrid;
                if (!HasTileCollision(tx, tz) || !TryGetTile(tx, tz, out var tile) || tile is null)
                {
                    return;
                }

                Vector3[] pos = tile.ColPositions;
                int[] indices = tile.ColIndices;
                for (int i = 0; i + 2 < indices.Length; i += 3)
                {
                    Vector3 p0 = pos[indices[i]];
                    Vector3 p1 = pos[indices[i + 1]];
                    Vector3 p2 = pos[indices[i + 2]];

                    Vector3 e1 = p1 - p0;
                    Vector3 e2 = p2 - p0;
                    Vector3 cross = Vector3.Cross(e1, e2);
                    float crossLenSq = cross.LengthSquared();
                    if (crossLenSq <= 1e-12f || cross.Y <= 0f || cross.Y * cross.Y < MinNormalYSq * crossLenSq)
                    {
                        continue;
                    }

                    float det = e1.X * e2.Z - e1.Z * e2.X;
                    if (MathF.Abs(det) <= 1e-9f)
                    {
                        continue;
                    }
                    float invDet = 1f / det;

                    float triMinX = MathF.Min(p0.X, MathF.Min(p1.X, p2.X));
                    float triMaxX = MathF.Max(p0.X, MathF.Max(p1.X, p2.X));
                    float triMinZ = MathF.Min(p0.Z, MathF.Min(p1.Z, p2.Z));
                    float triMaxZ = MathF.Max(p0.Z, MathF.Max(p1.Z, p2.Z));

                    int minIx = Math.Clamp((int)MathF.Floor((triMinX + ArenaHalfExtent) * invStep), 0, gridRes - 1);
                    int maxIx = Math.Clamp((int)MathF.Ceiling((triMaxX + ArenaHalfExtent) * invStep), 0, gridRes - 1);
                    int minIz = Math.Clamp((int)MathF.Floor((triMinZ + ArenaHalfExtent) * invStep), 0, gridRes - 1);
                    int maxIz = Math.Clamp((int)MathF.Ceiling((triMaxZ + ArenaHalfExtent) * invStep), 0, gridRes - 1);

                    for (int iz = minIz; iz <= maxIz; iz++)
                    {
                        float wz = -ArenaHalfExtent + iz * step;
                        float dz = wz - p0.Z;
                        int rowBase = iz * gridRes;
                        for (int ix = minIx; ix <= maxIx; ix++)
                        {
                            float wx = -ArenaHalfExtent + ix * step;
                            float dx = wx - p0.X;
                            float u = (dx * e2.Z - dz * e2.X) * invDet;
                            if (u < -BarySlack || u > 1f + BarySlack)
                            {
                                continue;
                            }
                            float v = (e1.X * dz - e1.Z * dx) * invDet;
                            if (v < -BarySlack || u + v > 1f + BarySlack)
                            {
                                continue;
                            }
                            float y = p0.Y + u * e1.Y + v * e2.Y;
                            AtomicMaxFloat(ref heights[rowBase + ix], y);
                        }
                    }
                }
            });

            // Fallback to TrySampleGroundHighest for any uncovered border/crack texels
            float minH = float.PositiveInfinity;
            float maxH = float.NegativeInfinity;
            bool anyUncovered = false;
            for (int iz = 0; iz < gridRes; iz++)
            {
                int rowBase = iz * gridRes;
                float wz = -ArenaHalfExtent + iz * step;
                for (int ix = 0; ix < gridRes; ix++)
                {
                    int idx = rowBase + ix;
                    float h = heights[idx];
                    if (!float.IsFinite(h))
                    {
                        float wx = -ArenaHalfExtent + ix * step;
                        if (TrySampleGroundHighest(wx, wz, out float sampledY, out _, minNormalY: 0.25f) ||
                            TrySampleGroundHighest(wx, wz, out sampledY, out _, minNormalY: 0.0f))
                        {
                            h = sampledY;
                            heights[idx] = h;
                        }
                        else
                        {
                            anyUncovered = true;
                            continue;
                        }
                    }
                    if (h < minH) minH = h;
                    if (h > maxH) maxH = h;
                }
            }

            if (!float.IsFinite(minH) || !float.IsFinite(maxH))
            {
                minY = 0f;
                scale = 1f / 65535f;
                return result;
            }

            if (anyUncovered)
            {
                // Fill any remaining uncovered texels (e.g., synthetic partial catalog) with nearest valid neighbor or minH
                for (int iz = 0; iz < gridRes; iz++)
                {
                    int rowBase = iz * gridRes;
                    for (int ix = 0; ix < gridRes; ix++)
                    {
                        int idx = rowBase + ix;
                        if (float.IsFinite(heights[idx]))
                        {
                            continue;
                        }
                        float fill = minH;
                        if (ix > 0 && float.IsFinite(heights[idx - 1])) fill = heights[idx - 1];
                        else if (iz > 0 && float.IsFinite(heights[idx - gridRes])) fill = heights[idx - gridRes];
                        heights[idx] = fill;
                    }
                }
            }

            minY = minH;
            float span = MathF.Max(1e-3f, maxH - minH);
            scale = span / 65535f;
            float invScale = 65535f / span;

            for (int i = 0; i < totalTexels; i++)
            {
                float q = (heights[i] - minH) * invScale;
                result[i] = (ushort)Math.Clamp((int)MathF.Round(q), 0, 65535);
            }

            return result;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void AtomicMaxFloat(ref float target, float value)
        {
            float cur = Volatile.Read(ref target);
            while (value > cur)
            {
                float prev = Interlocked.CompareExchange(ref target, value, cur);
                if (BitConverter.SingleToInt32Bits(prev) == BitConverter.SingleToInt32Bits(cur))
                {
                    return;
                }
                cur = prev;
            }
        }

        private bool TrySampleGroundCore(
            float worldX,
            float worldZ,
            float minNormalY,
            bool pickHighest,
            out float hitY,
            out Vector3 hitNormal)
        {
            if (PopulatedTileCount == 0 || !float.IsFinite(worldX) || !float.IsFinite(worldZ))
            {
                hitY = float.NegativeInfinity;
                hitNormal = Vector3.UnitY;
                return false;
            }
            float cx = Math.Clamp(worldX, -ArenaHalfExtent, ArenaHalfExtent);
            float cz = Math.Clamp(worldZ, -ArenaHalfExtent, ArenaHalfExtent);
            int tx = Math.Clamp((int)MathF.Floor((cx + ArenaHalfExtent) / TileSizeMeters), 0, TileGrid - 1);
            int tz = Math.Clamp((int)MathF.Floor((cz + ArenaHalfExtent) / TileSizeMeters), 0, TileGrid - 1);
            if (TrySampleTile(tx, tz, cx, cz, minNormalY, pickHighest, out hitY, out hitNormal))
            {
                return true;
            }

            const float SeamEpsilon = 1e-4f;
            float localX = (cx + ArenaHalfExtent) - tx * TileSizeMeters;
            float localZ = (cz + ArenaHalfExtent) - tz * TileSizeMeters;
            int adjTx = localX <= SeamEpsilon && tx > 0 ? tx - 1
                : (localX >= TileSizeMeters - SeamEpsilon && tx < TileGrid - 1 ? tx + 1 : -1);
            int adjTz = localZ <= SeamEpsilon && tz > 0 ? tz - 1
                : (localZ >= TileSizeMeters - SeamEpsilon && tz < TileGrid - 1 ? tz + 1 : -1);

            if (adjTx < 0 && adjTz < 0)
            {
                return false;
            }

            bool found = false;
            float bestY = pickHighest ? float.NegativeInfinity : float.PositiveInfinity;
            Vector3 bestNormal = Vector3.UnitY;

            if (adjTx >= 0 && TrySampleTile(adjTx, tz, cx, cz, minNormalY, pickHighest, out float yx, out Vector3 nx))
            {
                found = true;
                bestY = yx;
                bestNormal = nx;
            }
            if (adjTz >= 0 && TrySampleTile(tx, adjTz, cx, cz, minNormalY, pickHighest, out float yz, out Vector3 nz) &&
                (!found || (pickHighest ? yz > bestY : yz < bestY)))
            {
                found = true;
                bestY = yz;
                bestNormal = nz;
            }
            if (adjTx >= 0 && adjTz >= 0 &&
                TrySampleTile(adjTx, adjTz, cx, cz, minNormalY, pickHighest, out float yxz, out Vector3 nxz) &&
                (!found || (pickHighest ? yxz > bestY : yxz < bestY)))
            {
                found = true;
                bestY = yxz;
                bestNormal = nxz;
            }

            hitY = found ? bestY : float.NegativeInfinity;
            hitNormal = bestNormal;
            return found;
        }

        private bool TrySampleTile(
            int tx,
            int tz,
            float worldX,
            float worldZ,
            float minNormalY,
            bool pickHighest,
            out float hitY,
            out Vector3 hitNormal)
        {
            if (!HasTileCollision(tx, tz) || !TryGetTile(tx, tz, out var tile) || tile is null)
            {
                hitY = float.NegativeInfinity;
                hitNormal = Vector3.UnitY;
                return false;
            }
            var bvh = tile.GetOrBuildColBvh();
            return pickHighest
                ? bvh.RaycastVerticalHighest(worldX, worldZ, out hitY, out hitNormal, minNormalY)
                : bvh.RaycastVerticalLowest(worldX, worldZ, out hitY, out hitNormal, minNormalY);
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
            ulong reservedHdr = BinaryPrimitives.ReadUInt64LittleEndian(hdr.Slice(32, 8));
            if (reservedHdr != 0)
            {
                throw new InvalidDataException($"Non-zero reserved header bytes in '{sourceName}'.");
            }
            if (popCountU > TileCount || totalRvU > int.MaxValue || totalRiU > int.MaxValue || totalCtU > int.MaxValue)
            {
                throw new InvalidDataException($"RSGD header counts out of range in '{sourceName}'.");
            }

            int popCount = (int)popCountU;
            int totalRv = (int)totalRvU;
            int totalRi = (int)totalRiU;
            int totalCt = (int)totalCtU;

            var dir = new DirEntry[TileCount];
            var intervals = new List<(uint Offset, uint Length)>(popCount);
            int dirOff = HeaderBytes;
            int countedPop = 0;
            ulong sumRv = 0, sumRi = 0, sumCt = 0;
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
                    if (clen < 8 || off < HeaderBytes + DirectoryBytes || (ulong)off + clen > (ulong)raw.Length)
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
                    // RFC 1951 deflate theoretical maximum compression ratio is 1032:1 (after 6B zlib header+Adler32).
                    if (ulen > (ulong)(clen - 6) * 1032UL)
                    {
                        throw new InvalidDataException($"RSGD tile {i} uncompressed length {ulen} exceeds max deflate ratio for clen {clen} in '{sourceName}'.");
                    }
                    countedPop++;
                    sumRv += rv;
                    sumRi += ri;
                    sumCt += ci / 3u;
                    intervals.Add((off, clen));
                }
                else if (off != 0 || ulen != 0 || rv != 0 || ri != 0 || cv != 0 || ci != 0)
                {
                    throw new InvalidDataException($"RSGD empty tile {i} has non-zero offset or counts in '{sourceName}'.");
                }

                dir[i] = new DirEntry(off, clen, ulen, rv, ri, cv, ci);
            }

            if (countedPop != popCount)
            {
                throw new InvalidDataException($"RSGD populatedTileCount {popCount} != {countedPop} in '{sourceName}'.");
            }
            if (sumRv != totalRvU || sumRi != totalRiU || sumCt != totalCtU)
            {
                throw new InvalidDataException(
                    $"RSGD header totals ({totalRvU},{totalRiU},{totalCtU}) != directory sums ({sumRv},{sumRi},{sumCt}) in '{sourceName}'.");
            }

            if (intervals.Count == 0)
            {
                if (raw.Length != HeaderBytes + DirectoryBytes)
                {
                    throw new InvalidDataException($"RSGD empty catalog has trailing bytes ({raw.Length} != {HeaderBytes + DirectoryBytes}) in '{sourceName}'.");
                }
            }
            else
            {
                intervals.Sort(static (a, b) => a.Offset.CompareTo(b.Offset));
                ulong prevEnd = HeaderBytes + DirectoryBytes;
                for (int i = 0; i < intervals.Count; i++)
                {
                    var (off, clen) = intervals[i];
                    if (off < prevEnd)
                    {
                        throw new InvalidDataException($"RSGD overlapping or out-of-range tile payload at offset {off} in '{sourceName}'.");
                    }
                    prevEnd = (ulong)off + clen;
                }
                if (prevEnd != (ulong)raw.Length)
                {
                    throw new InvalidDataException($"RSGD trailing bytes after tile payloads ({prevEnd} != {raw.Length}) in '{sourceName}'.");
                }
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
            int rv = checked((int)entry.RenderVertCount);
            int ri = checked((int)entry.RenderIndexCount);
            int cv = checked((int)entry.ColVertCount);
            int ci = checked((int)entry.ColIndexCount);

            ulong expectedLenU = (ulong)rv * RenderVertexBytes + (ulong)ri * 4UL + (ulong)cv * ColVertexBytes + (ulong)ci * 4UL;
            if (expectedLenU != entry.UncompressedLen || entry.UncompressedLen > int.MaxValue)
            {
                throw new InvalidDataException($"RSGD tile ({tx},{tz}) length mismatch: {entry.UncompressedLen} != {expectedLenU}.");
            }
            if (entry.CompressedLen < 8)
            {
                throw new InvalidDataException($"RSGD tile ({tx},{tz}) compressed length {entry.CompressedLen} too small.");
            }

            int ulen = (int)entry.UncompressedLen;
            int clen = checked((int)entry.CompressedLen);
            int fileOff = checked((int)entry.Offset);

            // Stream incrementally into MemoryStream with bounded initial capacity so bogus header ulen cannot OOM.
            int initialCap = Math.Min(ulen, Math.Max(256, (int)Math.Min(int.MaxValue / 8, (long)clen * 8)));
            using var outMs = new MemoryStream(initialCap);
            byte[] scratch = ArrayPool<byte>.Shared.Rent(16384);
            try
            {
                using var ms = new MemoryStream(_fileBytes, fileOff, clen, writable: false);
                using var zlib = new ZLibStream(ms, CompressionMode.Decompress);
                int total = 0;
                while (total < ulen)
                {
                    int toRead = Math.Min(scratch.Length, ulen - total);
                    int read = zlib.Read(scratch, 0, toRead);
                    if (read <= 0)
                    {
                        throw new InvalidDataException($"Unexpected EOF decompressing RSGD tile ({tx},{tz}).");
                    }
                    outMs.Write(scratch, 0, read);
                    total += read;
                }
                if (zlib.ReadByte() != -1)
                {
                    throw new InvalidDataException($"Trailing bytes decompressing RSGD tile ({tx},{tz}).");
                }
                if (ms.Position != clen)
                {
                    throw new InvalidDataException($"RSGD tile ({tx},{tz}) compressed stream position {ms.Position} != {clen}.");
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }

            if (outMs.Length != ulen)
            {
                throw new InvalidDataException($"RSGD tile ({tx},{tz}) decompressed length {outMs.Length} != {ulen}.");
            }

            ReadOnlySpan<byte> p = outMs.GetBuffer().AsSpan(0, ulen);
            uint expectedAdler = BinaryPrimitives.ReadUInt32BigEndian(_fileBytes.AsSpan(fileOff + clen - 4, 4));
            uint actualAdler = ComputeAdler32(p);
            if (actualAdler != expectedAdler)
            {
                throw new InvalidDataException(
                    $"RSGD tile ({tx},{tz}) Adler-32 mismatch (0x{actualAdler:x8} != 0x{expectedAdler:x8}) or truncated trailer.");
            }

            Vector3 origin = GetTileOrigin(tx, tz);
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
                if (surf > (byte)SionGroundSurfaceClass.SetbackGravel)
                {
                    throw new InvalidDataException($"RSGD tile ({tx},{tz}) invalid surfaceClass {surf} at vertex {i}.");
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

        private static uint ComputeAdler32(ReadOnlySpan<byte> data)
        {
            const uint ModAdler = 65521u;
            uint s1 = 1u;
            uint s2 = 0u;
            int idx = 0;
            while (idx < data.Length)
            {
                int chunkEnd = Math.Min(data.Length, idx + 5552);
                while (idx < chunkEnd)
                {
                    s1 += data[idx++];
                    s2 += s1;
                }
                s1 %= ModAdler;
                s2 %= ModAdler;
            }
            return (s2 << 16) | s1;
        }
    }
}
