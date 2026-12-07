using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace RustToDust.Core
{
    public enum CgaZoneKind : byte
    {
        Plinth = 0,
        WallBay = 1,
        FloorSlab = 2,
        InteriorCore = 3,
        RoofSegment = 4,
    }

    public enum CgaMaterialClass : byte
    {
        FortressStone = 0,
        Concrete = 1,
        Masonry = 2,
        Steel = 3,
        TimberOrGlass = 4,
    }

    public enum CgaMicroZone : byte
    {
        OldTown = 0,
        Clavau = 1,
        Vissigen = 2,
        Ronquoz = 3,
        Suburban = 4,
        Fortress = 5,
        Civic = 6,
    }

    public enum CgaArchStyle : byte
    {
        Residential = 0,
        Industrial = 1,
        Fortress = 2,
    }

    [Flags]
    public enum CgaZoneFlags : byte
    {
        None = 0,
        GroundAnchored = 1 << 0,
        HasWindowOpenings = 1 << 1,
        Exterior = 1 << 2,
        OverpassDeck = 1 << 3,
        ElevatedSpan = 1 << 4,
    }

    public readonly record struct CgaZoneMeta(
        ulong SupportMask,
        CgaZoneKind Kind,
        CgaMaterialClass MaterialClass,
        CgaZoneFlags Flags,
        byte ZoneIndex,
        float MaxHp,
        float MassKg,
        Vector3 BoundsMin,
        Vector3 BoundsMax)
    {
        public bool IsGroundAnchored => (Flags & CgaZoneFlags.GroundAnchored) != 0;
        public bool HasWindowOpenings => (Flags & CgaZoneFlags.HasWindowOpenings) != 0;
        public bool IsExterior => (Flags & CgaZoneFlags.Exterior) != 0;
        public bool IsOverpassDeck => (Flags & CgaZoneFlags.OverpassDeck) != 0;
        public bool IsElevatedSpan => (Flags & CgaZoneFlags.ElevatedSpan) != 0;
    }

    public readonly record struct CgaBuildingMeta(
        ushort BuildingId,
        byte Tx,
        byte Tz,
        byte LocalSlot,
        CgaMicroZone MicroZone,
        CgaArchStyle ArchStyle,
        byte ZoneCount,
        int FirstZoneIndex,
        uint Egid,
        Vector3 BoundsMin,
        Vector3 BoundsMax,
        float GroundY,
        float RoofY,
        ulong GroundAnchoredMask,
        string Name);

    public readonly record struct RcgaPackedVertex(
        short Qx,
        short Qy,
        short Qz,
        sbyte OctNx,
        sbyte OctNy,
        ushort Qu,
        ushort Qv,
        byte ZoneIndex,
        byte MaterialPaletteId,
        byte EdgeWearAo,
        byte BldgLocalSlot);

    public readonly record struct RcgaDecodedVertex(
        Vector3 Position,
        Vector3 Normal,
        Vector2 Uv,
        byte ZoneIndex,
        byte MaterialPaletteId,
        byte EdgeWearAo,
        byte BldgLocalSlot);

    public readonly record struct RcgaBuildingHeader(
        ushort BuildingId,
        byte ZoneCount,
        byte LocalSlot,
        Vector3 PosOrigin,
        Vector3 PosScale,
        int FirstZoneSliceIndex);

    public readonly record struct RcgaZoneSlice(
        int RenderVertOffset,
        int RenderVertCount,
        int RenderIndexOffset,
        int RenderIndexCount,
        int ColVertOffset,
        int ColVertCount,
        int ColIndexOffset,
        int ColIndexCount);

    public sealed class UnpackedRcgaRenderTile
    {
        public UnpackedRcgaRenderTile(
            Vector3[] positions,
            Vector3[] normals,
            Vector2[] uvs,
            Vector4[] colorsRgba,
            int[] cwBldgRelativeIndices,
            int[] bldgVertOffsets,
            int[] bldgVertCounts,
            int[] bldgIdxOffsets,
            int[] bldgIdxCounts)
        {
            Positions = positions;
            Normals = normals;
            Uvs = uvs;
            ColorsRgba = colorsRgba;
            CwBldgRelativeIndices = cwBldgRelativeIndices;
            BldgVertOffsets = bldgVertOffsets;
            BldgVertCounts = bldgVertCounts;
            BldgIdxOffsets = bldgIdxOffsets;
            BldgIdxCounts = bldgIdxCounts;
        }

        public Vector3[] Positions { get; }
        public Vector3[] Normals { get; }
        public Vector2[] Uvs { get; }
        public Vector4[] ColorsRgba { get; }
        public int[] CwBldgRelativeIndices { get; }
        public int[] BldgVertOffsets { get; }
        public int[] BldgVertCounts { get; }
        public int[] BldgIdxOffsets { get; }
        public int[] BldgIdxCounts { get; }
    }

    public sealed class RcgaTileGeometry
    {
        private UnpackedRcgaRenderTile? _unpackedRender;

        internal RcgaTileGeometry(
            int tx,
            int tz,
            RcgaBuildingHeader[] buildings,
            RcgaZoneSlice[] slices,
            RcgaPackedVertex[] vertices,
            ushort[] indices)
        {
            Tx = tx;
            Tz = tz;
            Buildings = buildings;
            Slices = slices;
            Vertices = vertices;
            Indices = indices;
        }

        public int Tx { get; }
        public int Tz { get; }
        public RcgaBuildingHeader[] Buildings { get; }
        public RcgaZoneSlice[] Slices { get; }
        public RcgaPackedVertex[] Vertices { get; }
        public ushort[] Indices { get; }

        public UnpackedRcgaRenderTile GetOrBuildUnpackedRenderTile()
        {
            var cached = _unpackedRender;
            if (cached is not null)
            {
                return cached;
            }

            int totalVerts = 0;
            int totalIndices = 0;
            for (int b = 0; b < Buildings.Length; b++)
            {
                ref readonly var bh = ref Buildings[b];
                for (int z = 0; z < bh.ZoneCount; z++)
                {
                    ref readonly var sl = ref Slices[bh.FirstZoneSliceIndex + z];
                    totalVerts += sl.RenderVertCount;
                    totalIndices += sl.RenderIndexCount;
                }
            }

            var pos = new Vector3[totalVerts];
            var norm = new Vector3[totalVerts];
            var uv = new Vector2[totalVerts];
            var col = new Vector4[totalVerts];
            var idx = new int[totalIndices];
            var bVOff = new int[Buildings.Length];
            var bVCnt = new int[Buildings.Length];
            var bIOff = new int[Buildings.Length];
            var bICnt = new int[Buildings.Length];

            int vCursor = 0;
            int iCursor = 0;
            for (int b = 0; b < Buildings.Length; b++)
            {
                ref readonly var bh = ref Buildings[b];
                int bldgVBase = vCursor;
                int bldgIBase = iCursor;
                bVOff[b] = bldgVBase;
                bIOff[b] = bldgIBase;

                for (int z = 0; z < bh.ZoneCount; z++)
                {
                    ref readonly var sl = ref Slices[bh.FirstZoneSliceIndex + z];
                    int zoneLocalOff = vCursor - bldgVBase;
                    for (int vi = 0; vi < sl.RenderVertCount; vi++)
                    {
                        ref readonly var pv = ref Vertices[sl.RenderVertOffset + vi];
                        pos[vCursor] = DecodePosition(in bh, in pv);
                        norm[vCursor] = DecodeOctNormal(pv.OctNx, pv.OctNy);
                        uv[vCursor] = new Vector2(pv.Qu * SionCityCatalog.UvScale, pv.Qv * SionCityCatalog.UvScale);
                        col[vCursor] = new Vector4(
                            pv.ZoneIndex / 255f,
                            pv.MaterialPaletteId / 255f,
                            pv.EdgeWearAo / 255f,
                            pv.BldgLocalSlot / 255f);
                        vCursor++;
                    }

                    // RCGA triangles are CCW outward; store CW front-face winding once (building-relative vertex index).
                    for (int ii = 0; ii + 2 < sl.RenderIndexCount; ii += 3)
                    {
                        idx[iCursor++] = zoneLocalOff + Indices[sl.RenderIndexOffset + ii];
                        idx[iCursor++] = zoneLocalOff + Indices[sl.RenderIndexOffset + ii + 2];
                        idx[iCursor++] = zoneLocalOff + Indices[sl.RenderIndexOffset + ii + 1];
                    }
                }

                bVCnt[b] = vCursor - bldgVBase;
                bICnt[b] = iCursor - bldgIBase;
            }

            var built = new UnpackedRcgaRenderTile(pos, norm, uv, col, idx, bVOff, bVCnt, bIOff, bICnt);
            _unpackedRender = built;
            return built;
        }

        public void CountActiveRenderIndices(
            Func<ushort, ulong> getCollapsedMask,
            out int totalIndices,
            out bool hasCollapsed)
        {
            totalIndices = 0;
            hasCollapsed = false;
            var unpacked = GetOrBuildUnpackedRenderTile();
            var bICnt = unpacked.BldgIdxCounts;
            for (int b = 0; b < Buildings.Length; b++)
            {
                ref readonly var bh = ref Buildings[b];
                ulong collapsed = getCollapsedMask(bh.BuildingId);
                if (collapsed == 0UL)
                {
                    totalIndices += bICnt[b];
                    continue;
                }
                hasCollapsed = true;
                for (int z = 0; z < bh.ZoneCount; z++)
                {
                    if ((collapsed & (1UL << z)) == 0UL)
                    {
                        totalIndices += Slices[bh.FirstZoneSliceIndex + z].RenderIndexCount;
                    }
                }
            }
        }

        public void CopyFilteredRenderIndices(
            Func<ushort, ulong> getCollapsedMask,
            Span<int> outIndices)
        {
            var unpacked = GetOrBuildUnpackedRenderTile();
            var srcIdx = unpacked.CwBldgRelativeIndices;
            var bVOff = unpacked.BldgVertOffsets;
            var bIOff = unpacked.BldgIdxOffsets;
            var bICnt = unpacked.BldgIdxCounts;
            int iCursor = 0;

            for (int b = 0; b < Buildings.Length; b++)
            {
                ref readonly var bh = ref Buildings[b];
                int bVBase = bVOff[b];
                ulong collapsed = getCollapsedMask(bh.BuildingId);
                if (collapsed == 0UL)
                {
                    int bI = bICnt[b];
                    if (bI > 0)
                    {
                        AddOffsetCopy(srcIdx.AsSpan(bIOff[b], bI), outIndices.Slice(iCursor, bI), bVBase);
                        iCursor += bI;
                    }
                    continue;
                }

                int srcICursor = bIOff[b];
                for (int z = 0; z < bh.ZoneCount; z++)
                {
                    int iCnt = Slices[bh.FirstZoneSliceIndex + z].RenderIndexCount;
                    if ((collapsed & (1UL << z)) == 0UL && iCnt > 0)
                    {
                        AddOffsetCopy(srcIdx.AsSpan(srcICursor, iCnt), outIndices.Slice(iCursor, iCnt), bVBase);
                        iCursor += iCnt;
                    }
                    srcICursor += iCnt;
                }
            }
        }

        public void CountActiveRenderGeometry(
            Func<ushort, ulong> getCollapsedMask,
            out int totalVerts,
            out int totalIndices,
            out bool hasCollapsed)
        {
            totalVerts = 0;
            totalIndices = 0;
            hasCollapsed = false;
            var unpacked = GetOrBuildUnpackedRenderTile();
            var bVCnt = unpacked.BldgVertCounts;
            var bICnt = unpacked.BldgIdxCounts;
            for (int b = 0; b < Buildings.Length; b++)
            {
                ref readonly var bh = ref Buildings[b];
                ulong collapsed = getCollapsedMask(bh.BuildingId);
                if (collapsed == 0UL)
                {
                    totalVerts += bVCnt[b];
                    totalIndices += bICnt[b];
                    continue;
                }
                hasCollapsed = true;
                for (int z = 0; z < bh.ZoneCount; z++)
                {
                    if ((collapsed & (1UL << z)) != 0UL)
                    {
                        continue;
                    }
                    ref readonly var sl = ref Slices[bh.FirstZoneSliceIndex + z];
                    totalVerts += sl.RenderVertCount;
                    totalIndices += sl.RenderIndexCount;
                }
            }
        }

        public void CopyFilteredRenderArrays(
            Func<ushort, ulong> getCollapsedMask,
            Span<Vector3> outPos,
            Span<Vector3> outNorm,
            Span<Vector2> outUv,
            Span<Vector4> outCol,
            Span<int> outIndices)
        {
            var unpacked = GetOrBuildUnpackedRenderTile();
            var srcPos = unpacked.Positions;
            var srcNorm = unpacked.Normals;
            var srcUv = unpacked.Uvs;
            var srcCol = unpacked.ColorsRgba;
            var srcIdx = unpacked.CwBldgRelativeIndices;
            var bVOff = unpacked.BldgVertOffsets;
            var bVCnt = unpacked.BldgVertCounts;
            var bIOff = unpacked.BldgIdxOffsets;
            var bICnt = unpacked.BldgIdxCounts;

            int vCursor = 0;
            int iCursor = 0;

            for (int b = 0; b < Buildings.Length; b++)
            {
                ref readonly var bh = ref Buildings[b];
                ulong collapsed = getCollapsedMask(bh.BuildingId);
                if (collapsed == 0UL)
                {
                    int bV = bVCnt[b];
                    int bI = bICnt[b];
                    if (bV > 0 && bI > 0)
                    {
                        int sv = bVOff[b];
                        srcPos.AsSpan(sv, bV).CopyTo(outPos.Slice(vCursor, bV));
                        srcNorm.AsSpan(sv, bV).CopyTo(outNorm.Slice(vCursor, bV));
                        srcUv.AsSpan(sv, bV).CopyTo(outUv.Slice(vCursor, bV));
                        srcCol.AsSpan(sv, bV).CopyTo(outCol.Slice(vCursor, bV));
                        AddOffsetCopy(srcIdx.AsSpan(bIOff[b], bI), outIndices.Slice(iCursor, bI), vCursor);
                        vCursor += bV;
                        iCursor += bI;
                    }
                    continue;
                }

                int srcVCursor = bVOff[b];
                int srcICursor = bIOff[b];
                int zoneLocalOff = 0;
                for (int z = 0; z < bh.ZoneCount; z++)
                {
                    ref readonly var sl = ref Slices[bh.FirstZoneSliceIndex + z];
                    int vCnt = sl.RenderVertCount;
                    int iCnt = sl.RenderIndexCount;

                    if ((collapsed & (1UL << z)) == 0UL && vCnt > 0 && iCnt > 0)
                    {
                        srcPos.AsSpan(srcVCursor, vCnt).CopyTo(outPos.Slice(vCursor, vCnt));
                        srcNorm.AsSpan(srcVCursor, vCnt).CopyTo(outNorm.Slice(vCursor, vCnt));
                        srcUv.AsSpan(srcVCursor, vCnt).CopyTo(outUv.Slice(vCursor, vCnt));
                        srcCol.AsSpan(srcVCursor, vCnt).CopyTo(outCol.Slice(vCursor, vCnt));
                        AddOffsetCopy(srcIdx.AsSpan(srcICursor, iCnt), outIndices.Slice(iCursor, iCnt), vCursor - zoneLocalOff);

                        vCursor += vCnt;
                        iCursor += iCnt;
                    }

                    srcVCursor += vCnt;
                    srcICursor += iCnt;
                    zoneLocalOff += vCnt;
                }
            }
        }

        private static void AddOffsetCopy(ReadOnlySpan<int> src, Span<int> dst, int offset)
        {
            int len = src.Length;
            int k = 0;
            if (Vector.IsHardwareAccelerated && len >= Vector<int>.Count)
            {
                var vOff = new Vector<int>(offset);
                int width = Vector<int>.Count;
                for (; k <= len - width; k += width)
                {
                    var v = new Vector<int>(src.Slice(k, width)) + vOff;
                    v.CopyTo(dst.Slice(k, width));
                }
            }
            for (; k < len; k++)
            {
                dst[k] = src[k] + offset;
            }
        }

        public Vector3 DecodePosition(in RcgaBuildingHeader bldg, in RcgaPackedVertex v) =>
            new(
                bldg.PosOrigin.X + v.Qx * bldg.PosScale.X,
                bldg.PosOrigin.Y + v.Qy * bldg.PosScale.Y,
                bldg.PosOrigin.Z + v.Qz * bldg.PosScale.Z);

        public static Vector3 DecodeOctNormal(sbyte qx, sbyte qy)
        {
            float ox = Math.Clamp(qx / 127f, -1f, 1f);
            float oy = Math.Clamp(qy / 127f, -1f, 1f);
            float nz = 1f - MathF.Abs(ox) - MathF.Abs(oy);
            if (nz < 0f)
            {
                float oldOx = ox;
                ox = (1f - MathF.Abs(oy)) * (oldOx >= 0f ? 1f : -1f);
                oy = (1f - MathF.Abs(oldOx)) * (oy >= 0f ? 1f : -1f);
            }
            var n = new Vector3(ox, oy, nz);
            float len = n.Length();
            return len > 1e-6f ? n / len : Vector3.UnitY;
        }

        public RcgaDecodedVertex DecodeVertex(in RcgaBuildingHeader bldg, in RcgaPackedVertex v) =>
            new(
                Position: DecodePosition(in bldg, in v),
                Normal: DecodeOctNormal(v.OctNx, v.OctNy),
                Uv: new Vector2(v.Qu * SionCityCatalog.UvScale, v.Qv * SionCityCatalog.UvScale),
                ZoneIndex: v.ZoneIndex,
                MaterialPaletteId: v.MaterialPaletteId,
                EdgeWearAo: v.EdgeWearAo,
                BldgLocalSlot: v.BldgLocalSlot);
    }

    public sealed class SionCityCatalog
    {
        public const int TileGrid = 16;
        public const int TileCount = TileGrid * TileGrid;
        public const float TileSizeMeters = 192f;
        public const float UvScale = 1f / 1024f;

        private readonly string _sionDirectory;
        private readonly CgaBuildingMeta[] _buildings;
        private readonly CgaZoneMeta[] _zones;
        private readonly int[][] _tileBuildingIndices;
        private readonly object _tileLock = new();
        private readonly RcgaTileGeometry?[] _tileCache = new RcgaTileGeometry?[TileCount];
        private readonly object _segLock = new();
        private readonly Dictionary<uint, FortressWallZoneData> _fortressSegCache = new();

        private SionCityCatalog(
            string sionDirectory,
            string assetFingerprint,
            CgaBuildingMeta[] buildings,
            CgaZoneMeta[] zones,
            int[][] tileBuildingIndices)
        {
            _sionDirectory = sionDirectory;
            AssetFingerprint = assetFingerprint;
            _buildings = buildings;
            _zones = zones;
            _tileBuildingIndices = tileBuildingIndices;
        }

        public string AssetFingerprint { get; }
        public IReadOnlyList<CgaBuildingMeta> Buildings => _buildings;
        public IReadOnlyList<CgaZoneMeta> Zones => _zones;

        public ReadOnlySpan<CgaZoneMeta> GetZonesForBuilding(ushort buildingId)
        {
            ref readonly var b = ref _buildings[buildingId];
            return _zones.AsSpan(b.FirstZoneIndex, b.ZoneCount);
        }

        public IReadOnlyList<int> GetBuildingIdsForTile(int tx, int tz)
        {
            if ((uint)tx >= TileGrid || (uint)tz >= TileGrid)
            {
                return Array.Empty<int>();
            }
            return _tileBuildingIndices[tz * TileGrid + tx];
        }

        public static SionCityCatalog Load(string sionDirectory)
        {
            string cgaPath = Path.Combine(sionDirectory, "buildings_cga.bin");
            byte[] raw = File.ReadAllBytes(cgaPath);
            return ParseCatalogBytes(sionDirectory, raw, cgaPath);
        }

        public static SionCityCatalog ParseCatalogBytes(string sionDirectory, ReadOnlySpan<byte> raw, string sourceName = "buildings_cga.bin")
        {
            if (raw.Length < 64)
            {
                throw new InvalidDataException($"buildings_cga.bin '{sourceName}' too small ({raw.Length} bytes).");
            }

            ReadOnlySpan<byte> hdr = raw.Slice(0, 64);
            if (hdr[0] != (byte)'R' || hdr[1] != (byte)'C' || hdr[2] != (byte)'G' || hdr[3] != (byte)'B')
            {
                throw new InvalidDataException($"Invalid RCGB magic in '{sourceName}'.");
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(4, 4));
            if (version != 1)
            {
                throw new InvalidDataException($"Unsupported RCGB version {version} in '{sourceName}'.");
            }

            uint bldgCountU = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(8, 4));
            uint totalZoneCountU = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(12, 4));
            uint tileGrid = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(16, 4));
            if (tileGrid != TileGrid)
            {
                throw new InvalidDataException($"Unexpected RCGB tileGrid {tileGrid} != {TileGrid} in '{sourceName}'.");
            }
            if (bldgCountU > 65535u || totalZoneCountU > 10_000_000u)
            {
                throw new InvalidDataException($"Invalid RCGB counts (bldg={bldgCountU}, zones={totalZoneCountU}) in '{sourceName}'.");
            }

            int bldgCount = (int)bldgCountU;
            int totalZoneCount = (int)totalZoneCountU;

            ReadOnlySpan<byte> expectedSha256 = hdr.Slice(24, 32);
            string fingerprint = "rcga:" + Convert.ToHexString(expectedSha256).ToLowerInvariant();
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(56, 4));
            if ((flags & ~1u) != 0)
            {
                throw new InvalidDataException($"Unsupported RCGB flags 0x{flags:X} in '{sourceName}'.");
            }

            uint uncompLenU = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(60, 4));
            if (uncompLenU > 256u * 1024u * 1024u)
            {
                throw new InvalidDataException($"Unreasonable RCGB uncompressed length {uncompLenU} in '{sourceName}'.");
            }
            int uncompLen = (int)uncompLenU;

            byte[] body;
            if ((flags & 1u) != 0)
            {
                body = new byte[uncompLen];
                try
                {
                    using var ms = new MemoryStream(raw.Slice(64).ToArray(), writable: false);
                    using var z = new ZLibStream(ms, CompressionMode.Decompress);
                    ReadExact(z, body, sourceName);
                }
                catch (InvalidDataException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw new InvalidDataException($"Failed to decompress RCGB body in '{sourceName}': {ex.Message}", ex);
                }
            }
            else
            {
                if (raw.Length - 64 != uncompLen)
                {
                    throw new InvalidDataException($"Uncompressed RCGB body length mismatch in '{sourceName}'.");
                }
                body = raw.Slice(64).ToArray();
            }

            Span<byte> actualSha = stackalloc byte[32];
            SHA256.HashData(body, actualSha);
            if (!CryptographicOperations.FixedTimeEquals(actualSha, expectedSha256))
            {
                throw new InvalidDataException($"RCGB SHA-256 integrity check failed in '{sourceName}'.");
            }

            long expectedMin = (long)bldgCount * 64L + (long)totalZoneCount * 44L + 4L;
            if (body.Length < expectedMin)
            {
                throw new InvalidDataException($"RCGB body truncated in '{sourceName}': {body.Length} < {expectedMin}.");
            }

            ReadOnlySpan<byte> bSpan = body;
            int zBase = bldgCount * 64;
            int strTableOffset = zBase + totalZoneCount * 44;
            uint strBytesLenU = BinaryPrimitives.ReadUInt32LittleEndian(bSpan.Slice(strTableOffset, 4));
            if (strBytesLenU > (uint)(body.Length - strTableOffset - 4))
            {
                throw new InvalidDataException($"RCGB string table length {strBytesLenU} out of bounds in '{sourceName}'.");
            }
            int strBytesLen = (int)strBytesLenU;
            ReadOnlySpan<byte> strBytes = bSpan.Slice(strTableOffset + 4, strBytesLen);

            var buildings = new CgaBuildingMeta[bldgCount];
            var tileLists = new List<int>[TileCount];
            for (int i = 0; i < TileCount; i++)
            {
                tileLists[i] = new List<int>(4);
            }

            for (int i = 0; i < bldgCount; i++)
            {
                int off = i * 64;
                ushort bid = BinaryPrimitives.ReadUInt16LittleEndian(bSpan.Slice(off, 2));
                if (bid != i)
                {
                    throw new InvalidDataException($"RCGB building id mismatch at index {i}: got {bid} in '{sourceName}'.");
                }
                byte tx = bSpan[off + 2];
                byte tz = bSpan[off + 3];
                if (tx >= TileGrid || tz >= TileGrid)
                {
                    throw new InvalidDataException($"RCGB building {bid} tile ({tx},{tz}) out of [0..{TileGrid - 1}] in '{sourceName}'.");
                }
                byte localSlot = bSpan[off + 4];
                var microZone = (CgaMicroZone)bSpan[off + 5];
                var archStyle = (CgaArchStyle)bSpan[off + 6];
                byte zoneCount = bSpan[off + 7];
                if (zoneCount < 1 || zoneCount > 64)
                {
                    throw new InvalidDataException($"RCGB building {bid} invalid zoneCount={zoneCount} (must be 1..64) in '{sourceName}'.");
                }
                uint firstZoneU = BinaryPrimitives.ReadUInt32LittleEndian(bSpan.Slice(off + 8, 4));
                if (firstZoneU > (uint)totalZoneCount || (ulong)firstZoneU + zoneCount > (ulong)totalZoneCount)
                {
                    throw new InvalidDataException($"RCGB building {bid} zone slice [{firstZoneU}+{zoneCount}] exceeds totalZoneCount={totalZoneCount} in '{sourceName}'.");
                }
                int firstZone = (int)firstZoneU;
                uint egid = BinaryPrimitives.ReadUInt32LittleEndian(bSpan.Slice(off + 12, 4));
                var bmin = ReadVec3(bSpan.Slice(off + 16, 12));
                var bmax = ReadVec3(bSpan.Slice(off + 28, 12));
                float groundY = BinaryPrimitives.ReadSingleLittleEndian(bSpan.Slice(off + 40, 4));
                float roofY = BinaryPrimitives.ReadSingleLittleEndian(bSpan.Slice(off + 44, 4));
                ulong groundAnchoredMask = BinaryPrimitives.ReadUInt64LittleEndian(bSpan.Slice(off + 48, 8));
                uint nameOff = BinaryPrimitives.ReadUInt32LittleEndian(bSpan.Slice(off + 56, 4));
                ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(bSpan.Slice(off + 60, 2));

                string name = "";
                if (nameOff != 0xFFFFFFFFu)
                {
                    if ((ulong)nameOff + nameLen > (ulong)strBytesLen)
                    {
                        throw new InvalidDataException($"RCGB building {bid} name slice [{nameOff}+{nameLen}] out of bounds in '{sourceName}'.");
                    }
                    if (nameLen > 0)
                    {
                        name = Encoding.UTF8.GetString(strBytes.Slice((int)nameOff, nameLen));
                    }
                }

                buildings[i] = new CgaBuildingMeta(
                    bid, tx, tz, localSlot, microZone, archStyle, zoneCount, firstZone, egid,
                    bmin, bmax, groundY, roofY, groundAnchoredMask, name);

                tileLists[tz * TileGrid + tx].Add(bid);
            }

            var zones = new CgaZoneMeta[totalZoneCount];
            for (int z = 0; z < totalZoneCount; z++)
            {
                int off = zBase + z * 44;
                ulong supportMask = BinaryPrimitives.ReadUInt64LittleEndian(bSpan.Slice(off, 8));
                var kind = (CgaZoneKind)bSpan[off + 8];
                var matClass = (CgaMaterialClass)bSpan[off + 9];
                var zFlags = (CgaZoneFlags)bSpan[off + 10];
                byte zIdx = bSpan[off + 11];
                float maxHp = BinaryPrimitives.ReadSingleLittleEndian(bSpan.Slice(off + 12, 4));
                float massKg = BinaryPrimitives.ReadSingleLittleEndian(bSpan.Slice(off + 16, 4));
                var zMin = ReadVec3(bSpan.Slice(off + 20, 12));
                var zMax = ReadVec3(bSpan.Slice(off + 32, 12));
                zones[z] = new CgaZoneMeta(supportMask, kind, matClass, zFlags, zIdx, maxHp, massKg, zMin, zMax);
            }

            var tileArrays = new int[TileCount][];
            for (int i = 0; i < TileCount; i++)
            {
                tileArrays[i] = tileLists[i].Count == 0 ? Array.Empty<int>() : tileLists[i].ToArray();
            }

            return new SionCityCatalog(sionDirectory, fingerprint, buildings, zones, tileArrays);
        }

        public bool TryGetTileGeometry(int tx, int tz, out RcgaTileGeometry? tile)
        {
            if ((uint)tx >= TileGrid || (uint)tz >= TileGrid)
            {
                tile = null;
                return false;
            }

            int idx = tz * TileGrid + tx;
            if (_tileBuildingIndices[idx].Length == 0)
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

            string path = Path.Combine(_sionDirectory, "tiles", $"city_{tx}_{tz}.rcga");
            if (!File.Exists(path))
            {
                tile = null;
                return false;
            }

            var loaded = LoadRcgaTile(path, tx, tz);
            lock (_tileLock)
            {
                var existing = _tileCache[idx];
                if (existing is null)
                {
                    System.Threading.Volatile.Write(ref _tileCache[idx], loaded);
                    existing = loaded;
                }
                tile = existing;
            }
            return tile is not null;
        }

        public sealed class FortressWallZoneData
        {
            public static readonly FortressWallZoneData Empty = new(
                Array.Empty<WallBaySegment>(),
                Array.Empty<sbyte>(),
                Array.Empty<sbyte>(),
                Array.Empty<sbyte>(),
                Array.Empty<sbyte>());

            public FortressWallZoneData(
                WallBaySegment[] segments,
                sbyte[] renderTriSegIndex,
                sbyte[] colTriSegIndex,
                sbyte[] segCornerNeighborMin,
                sbyte[] segCornerNeighborMax)
            {
                Segments = segments;
                RenderTriSegIndex = renderTriSegIndex;
                ColTriSegIndex = colTriSegIndex;
                SegCornerNeighborMin = segCornerNeighborMin;
                SegCornerNeighborMax = segCornerNeighborMax;
            }

            public WallBaySegment[] Segments { get; }
            public sbyte[] RenderTriSegIndex { get; }
            public sbyte[] ColTriSegIndex { get; }
            /// <summary>
            /// Per-segment neighbor meeting the UMin seam: &gt;= 0 paired segment index, -1 unmapped intact wall, -2 freestanding open end.
            /// </summary>
            public sbyte[] SegCornerNeighborMin { get; }
            /// <summary>
            /// Per-segment neighbor meeting the UMax seam: &gt;= 0 paired segment index, -1 unmapped intact wall, -2 freestanding open end.
            /// </summary>
            public sbyte[] SegCornerNeighborMax { get; }

            public bool ShouldEmitMiterCapMin(int segIdx, ReadOnlySpan<bool> segHasDecomp)
            {
                sbyte nb = SegCornerNeighborMin[segIdx];
                return nb == -1 || (nb >= 0 && !segHasDecomp[nb]);
            }

            public bool ShouldEmitMiterCapMax(int segIdx, ReadOnlySpan<bool> segHasDecomp)
            {
                sbyte nb = SegCornerNeighborMax[segIdx];
                return nb == -1 || (nb >= 0 && !segHasDecomp[nb]);
            }
        }

        public ReadOnlySpan<WallBaySegment> GetFortressWallSegments(ushort buildingId, int zoneIndex) =>
            TryGetFortressWallZoneData(buildingId, zoneIndex, out var data) ? data.Segments : ReadOnlySpan<WallBaySegment>.Empty;

        public bool TryGetFortressWallZoneData(ushort buildingId, int zoneIndex, out FortressWallZoneData data)
        {
            if (buildingId >= _buildings.Length || (uint)zoneIndex >= _buildings[buildingId].ZoneCount)
            {
                data = FortressWallZoneData.Empty;
                return false;
            }

            ref readonly var zm = ref _zones[_buildings[buildingId].FirstZoneIndex + zoneIndex];
            if (zm.Kind != CgaZoneKind.WallBay ||
                zm.MaterialClass != CgaMaterialClass.FortressStone ||
                zm.HasWindowOpenings)
            {
                data = FortressWallZoneData.Empty;
                return false;
            }

            uint cacheKey = ((uint)buildingId << 8) | (uint)(byte)zoneIndex;
            lock (_segLock)
            {
                if (_fortressSegCache.TryGetValue(cacheKey, out var cached))
                {
                    data = cached;
                    return cached.Segments.Length > 0;
                }
            }

            var built = BuildFortressWallZoneData(buildingId, zoneIndex);
            lock (_segLock)
            {
                if (!_fortressSegCache.TryGetValue(cacheKey, out var existing))
                {
                    _fortressSegCache[cacheKey] = built;
                    existing = built;
                }
                data = existing;
                return existing.Segments.Length > 0;
            }
        }

        private FortressWallZoneData BuildFortressWallZoneData(ushort buildingId, int zoneIndex)
        {
            ref readonly var b = ref _buildings[buildingId];
            if (!TryGetTileGeometry(b.Tx, b.Tz, out var tile) || tile is null)
            {
                return FortressWallZoneData.Empty;
            }

            ref readonly var bh = ref tile.Buildings[b.LocalSlot];
            ref readonly var sl = ref tile.Slices[bh.FirstZoneSliceIndex + zoneIndex];
            int rTriCount = sl.RenderIndexCount / 3;
            int cTriCount = sl.ColIndexCount / 3;
            if (rTriCount <= 0 || cTriCount <= 0)
            {
                return FortressWallZoneData.Empty;
            }

            var verts = tile.Vertices;
            var indices = tile.Indices;

            // Confirm zone contains PAL_FORTRESS_STONE (1); skip PAL_DRY_STONE_WALL (25) etc.
            bool hasPal1 = false;
            for (int vi = 0; vi < sl.RenderVertCount; vi++)
            {
                if (verts[sl.RenderVertOffset + vi].MaterialPaletteId == 1)
                {
                    hasPal1 = true;
                    break;
                }
            }
            if (!hasPal1)
            {
                return FortressWallZoneData.Empty;
            }

            // Collect building plinth top-cap triangles in XZ for exact outside/inside face classification
            var plinthTrisXz = new List<(Vector2 A, Vector2 B, Vector2 C)>(32);
            var zones = GetZonesForBuilding(buildingId);
            for (int zi = 0; zi < zones.Length; zi++)
            {
                if (zones[zi].Kind != CgaZoneKind.Plinth)
                {
                    continue;
                }
                ref readonly var psl = ref tile.Slices[bh.FirstZoneSliceIndex + zi];
                for (int ii = 0; ii + 2 < psl.ColIndexCount; ii += 3)
                {
                    ref readonly var pv0 = ref verts[psl.ColVertOffset + indices[psl.ColIndexOffset + ii]];
                    ref readonly var pv1 = ref verts[psl.ColVertOffset + indices[psl.ColIndexOffset + ii + 1]];
                    ref readonly var pv2 = ref verts[psl.ColVertOffset + indices[psl.ColIndexOffset + ii + 2]];
                    Vector3 n0 = RcgaTileGeometry.DecodeOctNormal(pv0.OctNx, pv0.OctNy);
                    if (n0.Y < 0.75f)
                    {
                        continue;
                    }
                    Vector3 p0 = tile.DecodePosition(in bh, in pv0);
                    Vector3 p1 = tile.DecodePosition(in bh, in pv1);
                    Vector3 p2 = tile.DecodePosition(in bh, in pv2);
                    plinthTrisXz.Add((new Vector2(p0.X, p0.Z), new Vector2(p1.X, p1.Z), new Vector2(p2.X, p2.Z)));
                }
            }

            bool IsInsidePlinthXz(float x, float z)
            {
                var p = new Vector2(x, z);
                for (int i = 0; i < plinthTrisXz.Count; i++)
                {
                    var t = plinthTrisXz[i];
                    if (PointInTri2D(p, t.A, t.B, t.C))
                    {
                        return true;
                    }
                }
                return false;
            }

            // Group vertical render triangles into planar wall faces using exact geometric normals
            // (immune to 8-bit OctNormal quantization drift at 300..650 m from world origin).
            var groups = new List<WallPlaneGroup>(16);

            for (int t = 0; t < rTriCount; t++)
            {
                int i0 = indices[sl.RenderIndexOffset + t * 3];
                int i1 = indices[sl.RenderIndexOffset + t * 3 + 1];
                int i2 = indices[sl.RenderIndexOffset + t * 3 + 2];
                ref readonly var pv0 = ref verts[sl.RenderVertOffset + i0];
                ref readonly var pv1 = ref verts[sl.RenderVertOffset + i1];
                ref readonly var pv2 = ref verts[sl.RenderVertOffset + i2];
                Vector3 p0 = tile.DecodePosition(in bh, in pv0);
                Vector3 p1 = tile.DecodePosition(in bh, in pv1);
                Vector3 p2 = tile.DecodePosition(in bh, in pv2);
                Vector3 faceCross = Vector3.Cross(p1 - p0, p2 - p0);
                float crossLen = faceCross.Length();
                if (crossLen < 1e-5f)
                {
                    continue;
                }
                Vector3 faceN = faceCross / crossLen;
                if (MathF.Abs(faceN.Y) >= 0.25f)
                {
                    continue;
                }
                float hLen = MathF.Sqrt(faceN.X * faceN.X + faceN.Z * faceN.Z);
                if (hLen < 1e-4f)
                {
                    continue;
                }
                Vector3 nHoriz = new(faceN.X / hLen, 0f, faceN.Z / hLen);

                int gIdx = -1;
                for (int gi = 0; gi < groups.Count; gi++)
                {
                    var g = groups[gi];
                    if (Vector3.Dot(g.Normal, nHoriz) > 0.990f &&
                        MathF.Abs(Vector3.Dot(p0, g.Normal) - g.PlaneD) < 0.10f &&
                        MathF.Abs(Vector3.Dot(p1, g.Normal) - g.PlaneD) < 0.10f &&
                        MathF.Abs(Vector3.Dot(p2, g.Normal) - g.PlaneD) < 0.10f)
                    {
                        gIdx = gi;
                        break;
                    }
                }
                if (gIdx < 0)
                {
                    float dPlane = Vector3.Dot((p0 + p1 + p2) * (1f / 3f), nHoriz);
                    Vector3 tu = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, nHoriz));
                    gIdx = groups.Count;
                    groups.Add(new WallPlaneGroup(nHoriz, tu, dPlane));
                }

                groups[gIdx].AddTri(p0, p1, p2, pv0.MaterialPaletteId == 1 || pv1.MaterialPaletteId == 1 || pv2.MaterialPaletteId == 1);
            }

            Vector3 bldgCenter = 0.5f * (b.BoundsMin + b.BoundsMax);
            var segList = new List<WallBaySegment>(8);
            var outerGroupToSeg = new sbyte[groups.Count];
            Array.Fill(outerGroupToSeg, (sbyte)-1);
            var groupUsedAsInner = new bool[groups.Count];

            for (int gi = 0; gi < groups.Count; gi++)
            {
                if (groupUsedAsInner[gi] || outerGroupToSeg[gi] >= 0)
                {
                    continue;
                }
                var ga = groups[gi];
                if (!ga.HasPal1 || (ga.UMax - ga.UMin) < 1.0f || (ga.YTop - ga.YBot) < 0.8f)
                {
                    continue;
                }

                Vector3 midA = ga.Centroid;
                bool aIsOuter;
                if (plinthTrisXz.Count > 0)
                {
                    bool outFree = !IsInsidePlinthXz(midA.X + ga.Normal.X * 0.35f, midA.Z + ga.Normal.Z * 0.35f);
                    bool inFree = !IsInsidePlinthXz(midA.X - ga.Normal.X * 0.35f, midA.Z - ga.Normal.Z * 0.35f);
                    aIsOuter = outFree != inFree
                        ? outFree
                        : Vector3.Dot(midA - bldgCenter, ga.Normal) >= 0f;
                }
                else
                {
                    aIsOuter = Vector3.Dot(midA - bldgCenter, ga.Normal) >= 0f;
                }
                if (!aIsOuter)
                {
                    continue;
                }

                // Find opposing inner planar face (origin-distance-invariant thickness along ga.Normal)
                int bestInner = -1;
                float bestScore = float.PositiveInfinity;
                float bestThick = 0f;
                float bestInnerUMin = ga.UMin;
                float bestInnerUMax = ga.UMax;

                for (int gj = 0; gj < groups.Count; gj++)
                {
                    if (gj == gi || groupUsedAsInner[gj] || outerGroupToSeg[gj] >= 0)
                    {
                        continue;
                    }
                    var gb = groups[gj];
                    if (Vector3.Dot(ga.Normal, gb.Normal) > -0.975f)
                    {
                        continue;
                    }
                    float thick = ga.PlaneD - Vector3.Dot(gb.Centroid, ga.Normal);
                    if (thick < 0.22f || thick > 3.50f)
                    {
                        continue;
                    }

                    gb.ProjectOntoU(ga.T_U, out float buMin, out float buMax);
                    float uOverlap = MathF.Min(ga.UMax, buMax) - MathF.Max(ga.UMin, buMin);
                    float yOverlap = MathF.Min(ga.YTop, gb.YTop) - MathF.Max(ga.YBot, gb.YBot);
                    if (uOverlap < 0.5f || yOverlap < 0.5f)
                    {
                        continue;
                    }

                    if (thick < bestScore)
                    {
                        bestScore = thick;
                        bestInner = gj;
                        bestThick = thick;
                        bestInnerUMin = buMin;
                        bestInnerUMax = buMax;
                    }
                }

                if (bestInner < 0)
                {
                    continue;
                }
                if ((ga.UMax - ga.UMin) < MathF.Max(1.0f, bestThick * 1.15f))
                {
                    continue;
                }
                if (segList.Count >= 120)
                {
                    break;
                }

                byte segIdx = (byte)segList.Count;
                segList.Add(new WallBaySegment(
                    SegIndex: segIdx,
                    T_U: ga.T_U,
                    N_Out: ga.Normal,
                    PlaneD: ga.PlaneD,
                    UMin: ga.UMin,
                    UMax: ga.UMax,
                    UMinInner: bestInnerUMin,
                    UMaxInner: bestInnerUMax,
                    YBot: ga.YBot,
                    YTop: ga.YTop,
                    WallThicknessM: bestThick));

                outerGroupToSeg[gi] = (sbyte)segIdx;
                outerGroupToSeg[bestInner] = (sbyte)segIdx;
                groupUsedAsInner[bestInner] = true;
            }

            if (segList.Count == 0)
            {
                return FortressWallZoneData.Empty;
            }

            var segments = segList.ToArray();

            // Assign BOTH RenderTriSegIndex and ColTriSegIndex through the exact same geometric predicate
            // so visual hiding, Core raycast, and Box3D collision agree on every triangle across Sion.
            var renderTriSegIndex = new sbyte[rTriCount];
            for (int t = 0; t < rTriCount; t++)
            {
                int i0 = indices[sl.RenderIndexOffset + t * 3];
                int i1 = indices[sl.RenderIndexOffset + t * 3 + 1];
                int i2 = indices[sl.RenderIndexOffset + t * 3 + 2];
                Vector3 p0 = tile.DecodePosition(in bh, in verts[sl.RenderVertOffset + i0]);
                Vector3 p1 = tile.DecodePosition(in bh, in verts[sl.RenderVertOffset + i1]);
                Vector3 p2 = tile.DecodePosition(in bh, in verts[sl.RenderVertOffset + i2]);
                renderTriSegIndex[t] = ClassifyZoneTriangleSegment(segments, in p0, in p1, in p2);
            }

            var colTriSegIndex = new sbyte[cTriCount];
            for (int t = 0; t < cTriCount; t++)
            {
                int i0 = indices[sl.ColIndexOffset + t * 3];
                int i1 = indices[sl.ColIndexOffset + t * 3 + 1];
                int i2 = indices[sl.ColIndexOffset + t * 3 + 2];
                Vector3 p0 = tile.DecodePosition(in bh, in verts[sl.ColVertOffset + i0]);
                Vector3 p1 = tile.DecodePosition(in bh, in verts[sl.ColVertOffset + i1]);
                Vector3 p2 = tile.DecodePosition(in bh, in verts[sl.ColVertOffset + i2]);
                colTriSegIndex[t] = ClassifyZoneTriangleSegment(segments, in p0, in p1, in p2);
            }

            // Detect intact neighbor walls meeting each segment's UMin / UMax miter seams so breached endpoint
            // cells emit matching solid closing miter-end caps across Render, Box3D, and Core raycasts.
            var segCornerMin = new sbyte[segments.Length];
            var segCornerMax = new sbyte[segments.Length];
            Array.Fill(segCornerMin, (sbyte)-2);
            Array.Fill(segCornerMax, (sbyte)-2);

            for (int si = 0; si < segments.Length; si++)
            {
                ref readonly var seg = ref segments[si];
                float yMid = 0.5f * (seg.YBot + seg.YTop);
                Vector3 minOut = seg.LocalToWorld(seg.UMin, yMid, 0f);
                Vector3 minIn = seg.LocalToWorld(seg.UMinInner, yMid, -seg.WallThicknessM);
                Vector3 maxOut = seg.LocalToWorld(seg.UMax, yMid, 0f);
                Vector3 maxIn = seg.LocalToWorld(seg.UMaxInner, yMid, -seg.WallThicknessM);

                for (int t = 0; t < rTriCount; t++)
                {
                    sbyte owner = renderTriSegIndex[t];
                    if (owner == si)
                    {
                        continue;
                    }
                    int i0 = indices[sl.RenderIndexOffset + t * 3];
                    int i1 = indices[sl.RenderIndexOffset + t * 3 + 1];
                    int i2 = indices[sl.RenderIndexOffset + t * 3 + 2];
                    Vector3 p0 = tile.DecodePosition(in bh, in verts[sl.RenderVertOffset + i0]);
                    Vector3 p1 = tile.DecodePosition(in bh, in verts[sl.RenderVertOffset + i1]);
                    Vector3 p2 = tile.DecodePosition(in bh, in verts[sl.RenderVertOffset + i2]);
                    Vector3 cross = Vector3.Cross(p1 - p0, p2 - p0);
                    float len = cross.Length();
                    if (len < 1e-5f || MathF.Abs(cross.Y / len) >= 0.30f)
                    {
                        continue;
                    }
                    float minY = MathF.Min(p0.Y, MathF.Min(p1.Y, p2.Y));
                    float maxY = MathF.Max(p0.Y, MathF.Max(p1.Y, p2.Y));
                    if (maxY < seg.YBot - 0.15f || minY > seg.YTop + 0.15f)
                    {
                        continue;
                    }

                    if (TouchesSeamEnd(in p0, in p1, in p2, in minOut, in minIn))
                    {
                        if (owner >= 0)
                        {
                            segCornerMin[si] = owner;
                        }
                        else if (segCornerMin[si] == -2)
                        {
                            segCornerMin[si] = -1;
                        }
                    }

                    if (TouchesSeamEnd(in p0, in p1, in p2, in maxOut, in maxIn))
                    {
                        if (owner >= 0)
                        {
                            segCornerMax[si] = owner;
                        }
                        else if (segCornerMax[si] == -2)
                        {
                            segCornerMax[si] = -1;
                        }
                    }
                }
            }

            return new FortressWallZoneData(segments, renderTriSegIndex, colTriSegIndex, segCornerMin, segCornerMax);
        }

        private static bool TouchesSeamEnd(in Vector3 p0, in Vector3 p1, in Vector3 p2, in Vector3 seamOut, in Vector3 seamIn)
        {
            const float TolSq = 0.15f * 0.15f;
            static bool NearXz(in Vector3 a, in Vector3 b)
            {
                float dx = a.X - b.X;
                float dz = a.Z - b.Z;
                return dx * dx + dz * dz <= TolSq;
            }
            return NearXz(in p0, in seamOut) || NearXz(in p1, in seamOut) || NearXz(in p2, in seamOut) ||
                   NearXz(in p0, in seamIn) || NearXz(in p1, in seamIn) || NearXz(in p2, in seamIn);
        }

        private static sbyte ClassifyZoneTriangleSegment(
            WallBaySegment[] segments,
            in Vector3 p0,
            in Vector3 p1,
            in Vector3 p2)
        {
            Vector3 faceCross = Vector3.Cross(p1 - p0, p2 - p0);
            float crossLen = faceCross.Length();
            if (crossLen < 1e-5f)
            {
                return -1;
            }
            Vector3 faceN = faceCross / crossLen;
            Vector3 triCenter = (p0 + p1 + p2) * (1f / 3f);

            if (MathF.Abs(faceN.Y) < 0.30f)
            {
                int bestSeg = -1;
                float bestPlaneErr = 0.12f;
                for (int si = 0; si < segments.Length; si++)
                {
                    ref readonly var seg = ref segments[si];
                    float nDot = Vector3.Dot(faceN, seg.N_Out);
                    bool outerFace = nDot > 0.96f;
                    bool innerFace = nDot < -0.96f;
                    if (!outerFace && !innerFace)
                    {
                        continue;
                    }
                    float targetD = outerFace ? seg.PlaneD : (seg.PlaneD - seg.WallThicknessM);
                    float e0 = MathF.Abs(Vector3.Dot(p0, seg.N_Out) - targetD);
                    float e1 = MathF.Abs(Vector3.Dot(p1, seg.N_Out) - targetD);
                    float e2 = MathF.Abs(Vector3.Dot(p2, seg.N_Out) - targetD);
                    float maxErr = MathF.Max(e0, MathF.Max(e1, e2));
                    if (maxErr >= 0.12f)
                    {
                        continue;
                    }
                    float tu = Vector3.Dot(triCenter, seg.T_U);
                    float uLo = outerFace ? seg.UMin : seg.UMinInner;
                    float uHi = outerFace ? seg.UMax : seg.UMaxInner;
                    if (tu >= uLo - 0.15f && tu <= uHi + 0.15f &&
                        triCenter.Y >= seg.YBot - 0.15f && triCenter.Y <= seg.YTop + 0.15f &&
                        maxErr < bestPlaneErr)
                    {
                        bestPlaneErr = maxErr;
                        bestSeg = si;
                    }
                }
                if (bestSeg >= 0)
                {
                    return (sbyte)bestSeg;
                }
            }

            return FindOwningSegmentForCapTriangle(segments, in p0, in p1, in p2, in faceN);
        }

        private static sbyte FindOwningSegmentForCapTriangle(
            WallBaySegment[] segments,
            in Vector3 p0,
            in Vector3 p1,
            in Vector3 p2,
            in Vector3 faceN)
        {
            Vector3 triCenter = (p0 + p1 + p2) * (1f / 3f);
            bool isHorizontal = MathF.Abs(faceN.Y) >= 0.30f;

            int bestSeg = -1;
            float bestDistSq = 0.04f;

            for (int si = 0; si < segments.Length; si++)
            {
                ref readonly var seg = ref segments[si];

                if (isHorizontal)
                {
                    float targetY = faceN.Y > 0f ? seg.YTop : seg.YBot;
                    if (MathF.Abs(triCenter.Y - targetY) > 0.15f)
                    {
                        continue;
                    }
                    if (!PointWithinSegmentPrismXz(in seg, in triCenter, dPad: 0.14f, uPad: 0.16f))
                    {
                        continue;
                    }
                    if (!PointWithinSegmentPrismXz(in seg, in p0, dPad: 0.22f, uPad: 0.22f) ||
                        !PointWithinSegmentPrismXz(in seg, in p1, dPad: 0.22f, uPad: 0.22f) ||
                        !PointWithinSegmentPrismXz(in seg, in p2, dPad: 0.22f, uPad: 0.22f))
                    {
                        continue;
                    }
                }
                else
                {
                    if (MathF.Abs(Vector3.Dot(faceN, seg.N_Out)) >= 0.65f)
                    {
                        continue;
                    }
                    float minY = MathF.Min(p0.Y, MathF.Min(p1.Y, p2.Y));
                    float maxY = MathF.Max(p0.Y, MathF.Max(p1.Y, p2.Y));
                    if (minY < seg.YBot - 0.15f || maxY > seg.YTop + 0.15f)
                    {
                        continue;
                    }
                    if (!PointWithinSegmentPrismXz(in seg, in p0, dPad: 0.14f, uPad: 0.18f) ||
                        !PointWithinSegmentPrismXz(in seg, in p1, dPad: 0.14f, uPad: 0.18f) ||
                        !PointWithinSegmentPrismXz(in seg, in p2, dPad: 0.14f, uPad: 0.18f))
                    {
                        continue;
                    }
                }

                float distSq = seg.DistanceSqToPoint(triCenter);
                if (distSq <= bestDistSq && (bestSeg < 0 || distSq < bestDistSq))
                {
                    bestDistSq = distSq;
                    bestSeg = si;
                }
            }

            return bestSeg >= 0 ? (sbyte)bestSeg : (sbyte)-1;
        }

        private static bool PointWithinSegmentPrismXz(in WallBaySegment seg, in Vector3 p, float dPad, float uPad)
        {
            seg.WorldToLocal(p, out float u, out _, out float d);
            if (d < -seg.WallThicknessM - dPad || d > dPad)
            {
                return false;
            }
            seg.GetURangeAtDepth(d, out float uLo, out float uHi);
            return u >= uLo - uPad && u <= uHi + uPad;
        }

        private sealed class WallPlaneGroup
        {
            private readonly List<Vector3> _verts = new(8);
            private Vector3 _sum;
            private int _count;

            public WallPlaneGroup(Vector3 normal, Vector3 tU, float planeD)
            {
                Normal = normal;
                T_U = tU;
                PlaneD = planeD;
                UMin = float.PositiveInfinity;
                UMax = float.NegativeInfinity;
                YBot = float.PositiveInfinity;
                YTop = float.NegativeInfinity;
            }

            public Vector3 Normal { get; }
            public Vector3 T_U { get; }
            public float PlaneD { get; }
            public float UMin { get; private set; }
            public float UMax { get; private set; }
            public float YBot { get; private set; }
            public float YTop { get; private set; }
            public bool HasPal1 { get; private set; }
            public Vector3 Centroid => _count > 0 ? _sum / _count : Vector3.Zero;

            public void AddTri(in Vector3 a, in Vector3 b, in Vector3 c, bool hasPal1)
            {
                HasPal1 |= hasPal1;
                AddVert(a);
                AddVert(b);
                AddVert(c);
            }

            private void AddVert(in Vector3 p)
            {
                _verts.Add(p);
                _sum += p;
                _count++;
                float u = Vector3.Dot(p, T_U);
                if (u < UMin) UMin = u;
                if (u > UMax) UMax = u;
                if (p.Y < YBot) YBot = p.Y;
                if (p.Y > YTop) YTop = p.Y;
            }

            public void ProjectOntoU(Vector3 tU, out float uMin, out float uMax)
            {
                uMin = float.PositiveInfinity;
                uMax = float.NegativeInfinity;
                for (int i = 0; i < _verts.Count; i++)
                {
                    float u = Vector3.Dot(_verts[i], tU);
                    if (u < uMin) uMin = u;
                    if (u > uMax) uMax = u;
                }
            }
        }

        private static bool PointInTri2D(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
        {
            float d1 = Sign2D(p, a, b);
            float d2 = Sign2D(p, b, c);
            float d3 = Sign2D(p, c, a);
            bool hasNeg = (d1 < -1e-4f) || (d2 < -1e-4f) || (d3 < -1e-4f);
            bool hasPos = (d1 > 1e-4f) || (d2 > 1e-4f) || (d3 > 1e-4f);
            return !(hasNeg && hasPos);
        }

        private static float Sign2D(Vector2 p1, Vector2 p2, Vector2 p3) =>
            (p1.X - p3.X) * (p2.Y - p3.Y) - (p2.X - p3.X) * (p1.Y - p3.Y);

        public void BuildTileCollisionMesh(
            int tx,
            int tz,
            Func<ushort, ulong>? getCollapsedMask,
            List<Vector3> outVerts,
            List<int> outIndices,
            SionCityDestructionState? destructionState = null)
        {
            outVerts.Clear();
            outIndices.Clear();

            if (!TryGetTileGeometry(tx, tz, out var tile) || tile is null)
            {
                return;
            }

            bool tileHasDecomposed = destructionState is not null && destructionState.HasDecomposedCellsInTile(tx, tz);
            WallAssemblyRecipe? recipe = tileHasDecomposed ? WallAssemblyRecipe.LoadValereOrThrow() : null;

            var bldgs = tile.Buildings;
            var slices = tile.Slices;
            var verts = tile.Vertices;
            var indices = tile.Indices;

            for (int b = 0; b < bldgs.Length; b++)
            {
                ref readonly var bh = ref bldgs[b];
                ulong collapsed = getCollapsedMask is not null ? getCollapsedMask(bh.BuildingId) : 0UL;
                bool bldgHasDecomposed = tileHasDecomposed && destructionState!.HasBuildingDecomposedCells(bh.BuildingId);

                for (int z = 0; z < bh.ZoneCount; z++)
                {
                    if ((collapsed & (1UL << z)) != 0)
                    {
                        continue;
                    }

                    ref readonly var sl = ref slices[bh.FirstZoneSliceIndex + z];
                    if (bldgHasDecomposed &&
                        destructionState!.HasZoneDecomposedCells(bh.BuildingId, (byte)z) &&
                        TryGetFortressWallZoneData(bh.BuildingId, z, out var zoneData))
                    {
                        BuildDecomposedZoneCollisionMesh(
                            tile,
                            in bh,
                            in sl,
                            bh.BuildingId,
                            (byte)z,
                            zoneData,
                            recipe!,
                            destructionState,
                            outVerts,
                            outIndices);
                        continue;
                    }

                    int baseVertex = outVerts.Count;
                    for (int vi = 0; vi < sl.ColVertCount; vi++)
                    {
                        outVerts.Add(tile.DecodePosition(in bh, in verts[sl.ColVertOffset + vi]));
                    }
                    for (int ii = 0; ii < sl.ColIndexCount; ii++)
                    {
                        outIndices.Add(baseVertex + indices[sl.ColIndexOffset + ii]);
                    }
                }
            }
        }

        private static void BuildDecomposedZoneCollisionMesh(
            RcgaTileGeometry tile,
            in RcgaBuildingHeader bh,
            in RcgaZoneSlice sl,
            ushort buildingId,
            byte zoneIndex,
            FortressWallZoneData zoneData,
            WallAssemblyRecipe recipe,
            SionCityDestructionState destruction,
            List<Vector3> outVerts,
            List<int> outIndices)
        {
            var segments = zoneData.Segments;
            var segHasDecomposed = new bool[segments.Length];
            for (int si = 0; si < segments.Length; si++)
            {
                segHasDecomposed[si] = destruction.HasSegmentDecomposedCells(buildingId, zoneIndex, (byte)si);
            }

            var verts = tile.Vertices;
            var indices = tile.Indices;

            // 1. Emit intact triangles (all triangles NOT belonging to a decomposed segment)
            int cTriCount = sl.ColIndexCount / 3;
            for (int t = 0; t < cTriCount; t++)
            {
                sbyte sIdx = zoneData.ColTriSegIndex[t];
                if (sIdx >= 0 && segHasDecomposed[sIdx])
                {
                    continue;
                }

                Vector3 p0 = tile.DecodePosition(in bh, in verts[sl.ColVertOffset + indices[sl.ColIndexOffset + t * 3]]);
                Vector3 p1 = tile.DecodePosition(in bh, in verts[sl.ColVertOffset + indices[sl.ColIndexOffset + t * 3 + 1]]);
                Vector3 p2 = tile.DecodePosition(in bh, in verts[sl.ColVertOffset + indices[sl.ColIndexOffset + t * 3 + 2]]);
                int bv = outVerts.Count;
                outVerts.Add(p0);
                outVerts.Add(p1);
                outVerts.Add(p2);
                outIndices.Add(bv);
                outIndices.Add(bv + 1);
                outIndices.Add(bv + 2);
            }

            // 2. For each segment with decomposed cells: emit intact 2x2m prisms + surviving bricks/mortar from MissingMask
            Span<Vector2> intactPoly = stackalloc Vector2[8];
            for (int si = 0; si < segments.Length; si++)
            {
                if (!segHasDecomposed[si])
                {
                    continue;
                }
                ref readonly var seg = ref segments[si];
                seg.GetCellRange(recipe.CellWidthM, recipe.CellHeightM, out short minCu, out short maxCu, out short minCv, out short maxCv);

                for (short cv = minCv; cv <= maxCv; cv++)
                {
                    float cellY0 = MathF.Max(cv * recipe.CellHeightM, seg.YBot);
                    float cellY1 = MathF.Min((cv + 1) * recipe.CellHeightM, seg.YTop);
                    if (cellY1 - cellY0 < 0.02f)
                    {
                        continue;
                    }

                    for (short cu = minCu; cu <= maxCu; cu++)
                    {
                        if (!seg.OverlapsCell(cu, cv, recipe.CellWidthM, recipe.CellHeightM))
                        {
                            continue;
                        }

                        var key = new WallCellKey(buildingId, zoneIndex, (byte)si, cu, cv);
                        if (!destruction.TryGetWallCellState(key, out var cell))
                        {
                            // Exact trapezoidal/wedge intact cell prism (100% parity with WorldCityRenderer & Core raycast)
                            int polyCount = TryGetIntactCellCrossSection(in seg, cu, recipe.CellWidthM, intactPoly);
                            if (polyCount >= 3)
                            {
                                EmitCollisionPrismCcw(in seg, intactPoly, polyCount, cellY0, cellY1, outVerts, outIndices);
                            }
                            continue;
                        }

                        // Decomposed 2x2m cell: surviving primitive boxes (!IsMissing(i))
                        int primCount = Math.Min(recipe.Primitives.Length, WallAssemblyRecipe.ExpectedPrimitiveCount);
                        for (int pid = 0; pid < primCount; pid++)
                        {
                            if (cell!.IsMissing(pid))
                            {
                                continue;
                            }
                            if (seg.TryClipPrimitive(recipe, pid, cu, cv, out float pu0, out float pu1, out float py0, out float py1, out float pd0, out float pd1))
                            {
                                EmitCollisionBox(in seg, pu0, pu1, py0, py1, pd0, pd1, outVerts, outIndices);
                            }
                        }

                        // Anchored protruding teeth from intact right-neighbor cell (cu + 1, cv)
                        short rightCu = (short)(cu + 1);
                        if (seg.OverlapsCell(rightCu, cv, recipe.CellWidthM, recipe.CellHeightM) &&
                            !destruction.TryGetWallCellState(new WallCellKey(buildingId, zoneIndex, (byte)si, rightCu, cv), out _))
                        {
                            for (int pid = 0; pid < primCount; pid++)
                            {
                                if (seg.TryClipRightNeighborTooth(recipe, pid, cu, cv, out float pu0, out float pu1, out float py0, out float py1, out float pd0, out float pd1))
                                {
                                    EmitCollisionBox(in seg, pu0, pu1, py0, py1, pd0, pd1, outVerts, outIndices);
                                }
                            }
                        }

                        // Trimmed chaux mortar boxes strictly for surviving bonded pairs (!IsMissing(a) && !IsMissing(b))
                        var bonds = recipe.Bonds;
                        for (int bi = 0; bi < bonds.Length; bi++)
                        {
                            ref readonly var bond = ref bonds[bi];
                            if (cell!.IsMissing(bond.NodeA) || cell.IsMissing(bond.NodeB))
                            {
                                continue;
                            }
                            recipe.GetAdaptedMortarDepthRange(in bond, seg.WallThicknessM, out float md0, out float md1);
                            if (seg.TryClipMortarBox(bond.MortarMinLocal, bond.MortarMaxLocal, md0, md1, cu, cv, recipe.CellWidthM, recipe.CellHeightM,
                                out float mu0, out float mu1, out float my0, out float my1, out float mcd0, out float mcd1))
                            {
                                EmitCollisionBox(in seg, mu0, mu1, my0, my1, mcd0, mcd1, outVerts, outIndices);
                            }
                        }

                        // Closing solid miter-end cap sub-segments for any breached cell overlapping an intact neighbor's seam
                        if (cell!.MissingCount > 0)
                        {
                            if (zoneData.ShouldEmitMiterCapMin(si, segHasDecomposed) &&
                                TryGetBreachedMiterCapSpan(in seg, isMaxEnd: false, cu, recipe.CellWidthM, out Vector2 minA, out Vector2 minB))
                            {
                                Vector3 vA0 = seg.LocalToWorld(minA.X, cellY0, minA.Y);
                                Vector3 vB0 = seg.LocalToWorld(minB.X, cellY0, minB.Y);
                                Vector3 vB1 = seg.LocalToWorld(minB.X, cellY1, minB.Y);
                                Vector3 vA1 = seg.LocalToWorld(minA.X, cellY1, minA.Y);
                                EmitCollisionQuadCcw(in vA0, in vB0, in vB1, in vA1, outVerts, outIndices);
                            }
                            if (zoneData.ShouldEmitMiterCapMax(si, segHasDecomposed) &&
                                TryGetBreachedMiterCapSpan(in seg, isMaxEnd: true, cu, recipe.CellWidthM, out Vector2 maxA, out Vector2 maxB))
                            {
                                Vector3 vA0 = seg.LocalToWorld(maxA.X, cellY0, maxA.Y);
                                Vector3 vB0 = seg.LocalToWorld(maxB.X, cellY0, maxB.Y);
                                Vector3 vB1 = seg.LocalToWorld(maxB.X, cellY1, maxB.Y);
                                Vector3 vA1 = seg.LocalToWorld(maxA.X, cellY1, maxA.Y);
                                EmitCollisionQuadCcw(in vA0, in vB0, in vB1, in vA1, outVerts, outIndices);
                            }
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Computes the exact 2D convex cross-section of an intact cell <paramref name="cu"/> intersected
        /// with the mitered trapezoid of <paramref name="seg"/> in local <c>(u, d)</c> coordinates (CCW order).
        /// Shared by Render (<c>WorldCityRenderer</c>), Box3D (<c>BuildDecomposedZoneCollisionMesh</c>), and Core (<c>RaycastDecomposedZone</c>).
        /// </summary>
        public static int TryGetIntactCellCrossSection(
            in WallBaySegment seg,
            short cu,
            float cw,
            Span<Vector2> outPolyUD)
        {
            if (seg.WallThicknessM < 0.02f || seg.UMax <= seg.UMin + 1e-4f || seg.UMaxInner <= seg.UMinInner + 1e-4f)
            {
                return 0;
            }

            float cellU0 = cu * cw;
            float cellU1 = cellU0 + cw;
            float negT = -seg.WallThicknessM;

            // Segment trapezoid in (u, d) CCW order: outer-left -> inner-left -> inner-right -> outer-right
            Span<Vector2> bufA = stackalloc Vector2[8];
            Span<Vector2> bufB = stackalloc Vector2[8];
            bufA[0] = new Vector2(seg.UMin, 0f);
            bufA[1] = new Vector2(seg.UMinInner, negT);
            bufA[2] = new Vector2(seg.UMaxInner, negT);
            bufA[3] = new Vector2(seg.UMax, 0f);
            int n = 4;

            // Clip 1: u >= cellU0
            int n1 = ClipPolyMinU(bufA, n, cellU0, bufB);
            if (n1 < 3)
            {
                return 0;
            }

            // Clip 2: u <= cellU1
            int n2 = ClipPolyMaxU(bufB, n1, cellU1, bufA);
            if (n2 < 3)
            {
                return 0;
            }

            // Deduplicate near-coincident vertices
            int outCount = 0;
            for (int i = 0; i < n2; i++)
            {
                Vector2 pt = bufA[i];
                if (outCount > 0 && Vector2.DistanceSquared(outPolyUD[outCount - 1], pt) < 1e-8f)
                {
                    continue;
                }
                outPolyUD[outCount++] = pt;
            }
            if (outCount >= 2 && Vector2.DistanceSquared(outPolyUD[outCount - 1], outPolyUD[0]) < 1e-8f)
            {
                outCount--;
            }
            if (outCount < 3)
            {
                return 0;
            }

            // Verify non-degenerate positive area in (u, d)
            float area2 = 0f;
            for (int i = 0; i < outCount; i++)
            {
                Vector2 a = outPolyUD[i];
                Vector2 b = outPolyUD[(i + 1) % outCount];
                area2 += a.X * b.Y - b.X * a.Y;
            }
            return area2 >= 2e-4f ? outCount : 0;

            static int ClipPolyMinU(ReadOnlySpan<Vector2> src, int srcCount, float minU, Span<Vector2> dst)
            {
                int count = 0;
                Vector2 prev = src[srcCount - 1];
                bool prevIn = prev.X >= minU;
                for (int i = 0; i < srcCount; i++)
                {
                    Vector2 cur = src[i];
                    bool curIn = cur.X >= minU;
                    if (curIn != prevIn)
                    {
                        float t = (minU - prev.X) / (cur.X - prev.X);
                        dst[count++] = new Vector2(minU, prev.Y + (cur.Y - prev.Y) * t);
                    }
                    if (curIn)
                    {
                        dst[count++] = cur;
                    }
                    prev = cur;
                    prevIn = curIn;
                }
                return count;
            }

            static int ClipPolyMaxU(ReadOnlySpan<Vector2> src, int srcCount, float maxU, Span<Vector2> dst)
            {
                int count = 0;
                Vector2 prev = src[srcCount - 1];
                bool prevIn = prev.X <= maxU;
                for (int i = 0; i < srcCount; i++)
                {
                    Vector2 cur = src[i];
                    bool curIn = cur.X <= maxU;
                    if (curIn != prevIn)
                    {
                        float t = (maxU - prev.X) / (cur.X - prev.X);
                        dst[count++] = new Vector2(maxU, prev.Y + (cur.Y - prev.Y) * t);
                    }
                    if (curIn)
                    {
                        dst[count++] = cur;
                    }
                    prev = cur;
                    prevIn = curIn;
                }
                return count;
            }
        }

        /// <summary>
        /// Computes the clipped <c>(u, d)</c> sub-segment of a segment's UMin or UMax miter seam that falls inside
        /// breached cell <paramref name="cu"/>. Handles split-miter corners spanning multiple cells (e.g. <c>cuOuter != cuInner</c>).
        /// Vertex order <c>(vA0, vB0, vB1, vA1)</c> is CCW outward facing INTO the breached segment.
        /// </summary>
        public static bool TryGetBreachedMiterCapSpan(
            in WallBaySegment seg,
            bool isMaxEnd,
            short cu,
            float cw,
            out Vector2 ptA_UD,
            out Vector2 ptB_UD)
        {
            float cellU0 = cu * cw;
            float cellU1 = cellU0 + cw;
            float negT = -seg.WallThicknessM;

            Vector2 p0 = isMaxEnd ? new Vector2(seg.UMaxInner, negT) : new Vector2(seg.UMin, 0f);
            Vector2 p1 = isMaxEnd ? new Vector2(seg.UMax, 0f) : new Vector2(seg.UMinInner, negT);
            float du = p1.X - p0.X;

            if (MathF.Abs(du) < 1e-4f)
            {
                short ownerCu = isMaxEnd
                    ? (short)MathF.Floor((p0.X - 1e-4f) / cw)
                    : (short)MathF.Floor((p0.X + 1e-4f) / cw);
                if (cu != ownerCu)
                {
                    ptA_UD = default;
                    ptB_UD = default;
                    return false;
                }
                ptA_UD = p0;
                ptB_UD = p1;
                return seg.WallThicknessM >= 0.02f;
            }

            float sAt0 = (cellU0 - p0.X) / du;
            float sAt1 = (cellU1 - p0.X) / du;
            float sLo = MathF.Max(0f, MathF.Min(sAt0, sAt1));
            float sHi = MathF.Min(1f, MathF.Max(sAt0, sAt1));
            if (sHi - sLo <= 1e-4f)
            {
                ptA_UD = default;
                ptB_UD = default;
                return false;
            }

            ptA_UD = p0 + (p1 - p0) * sLo;
            ptB_UD = p0 + (p1 - p0) * sHi;
            return Vector2.DistanceSquared(ptA_UD, ptB_UD) >= 0.02f * 0.02f;
        }

        private static void EmitCollisionPrismCcw(
            in WallBaySegment seg,
            ReadOnlySpan<Vector2> polyUD,
            int count,
            float y0,
            float y1,
            List<Vector3> outVerts,
            List<int> outIndices)
        {
            int b = outVerts.Count;
            // Bottom ring: b .. b + count - 1; Top ring: b + count .. b + 2*count - 1
            for (int i = 0; i < count; i++)
            {
                outVerts.Add(seg.LocalToWorld(polyUD[i].X, y0, polyUD[i].Y));
            }
            for (int i = 0; i < count; i++)
            {
                outVerts.Add(seg.LocalToWorld(polyUD[i].X, y1, polyUD[i].Y));
            }

            // Side quads: for CCW edge A -> B in (u, d), CCW outward 3D quad is (vB0, vA0, vA1, vB1)
            for (int i = 0; i < count; i++)
            {
                int next = (i + 1) % count;
                int a0 = b + i;
                int b0 = b + next;
                int a1 = b + count + i;
                int b1 = b + count + next;
                outIndices.Add(b0); outIndices.Add(a0); outIndices.Add(a1);
                outIndices.Add(b0); outIndices.Add(a1); outIndices.Add(b1);
            }

            // Bottom cap (-Y CCW outward): (v0, vk, v{k+1})
            for (int k = 1; k + 1 < count; k++)
            {
                outIndices.Add(b);
                outIndices.Add(b + k);
                outIndices.Add(b + k + 1);
            }

            // Top cap (+Y CCW outward): (v0, v{k+1}, vk)
            int topBase = b + count;
            for (int k = 1; k + 1 < count; k++)
            {
                outIndices.Add(topBase);
                outIndices.Add(topBase + k + 1);
                outIndices.Add(topBase + k);
            }
        }

        private static void EmitCollisionQuadCcw(
            in Vector3 a, in Vector3 b, in Vector3 c, in Vector3 d,
            List<Vector3> outVerts,
            List<int> outIndices)
        {
            int bv = outVerts.Count;
            outVerts.Add(a);
            outVerts.Add(b);
            outVerts.Add(c);
            outVerts.Add(d);
            outIndices.Add(bv); outIndices.Add(bv + 1); outIndices.Add(bv + 2);
            outIndices.Add(bv); outIndices.Add(bv + 2); outIndices.Add(bv + 3);
        }

        private static void EmitCollisionBox(
            in WallBaySegment seg,
            float u0, float u1,
            float y0, float y1,
            float d0, float d1,
            List<Vector3> outVerts,
            List<int> outIndices)
        {
            int b = outVerts.Count;
            Vector3 p000 = seg.LocalToWorld(u0, y0, d0);
            Vector3 p100 = seg.LocalToWorld(u1, y0, d0);
            Vector3 p110 = seg.LocalToWorld(u1, y1, d0);
            Vector3 p010 = seg.LocalToWorld(u0, y1, d0);
            Vector3 p001 = seg.LocalToWorld(u0, y0, d1);
            Vector3 p101 = seg.LocalToWorld(u1, y0, d1);
            Vector3 p111 = seg.LocalToWorld(u1, y1, d1);
            Vector3 p011 = seg.LocalToWorld(u0, y1, d1);

            outVerts.Add(p000); // 0
            outVerts.Add(p100); // 1
            outVerts.Add(p110); // 2
            outVerts.Add(p010); // 3
            outVerts.Add(p001); // 4
            outVerts.Add(p101); // 5
            outVerts.Add(p111); // 6
            outVerts.Add(p011); // 7

            // CCW outward winding matching make_box_prism
            // +n front (4,5,6,7)
            outIndices.Add(b + 4); outIndices.Add(b + 5); outIndices.Add(b + 6);
            outIndices.Add(b + 4); outIndices.Add(b + 6); outIndices.Add(b + 7);
            // -n back (0,1,2,3)
            outIndices.Add(b + 0); outIndices.Add(b + 2); outIndices.Add(b + 1);
            outIndices.Add(b + 0); outIndices.Add(b + 3); outIndices.Add(b + 2);
            // -u left (0,4,7,3)
            outIndices.Add(b + 0); outIndices.Add(b + 4); outIndices.Add(b + 7);
            outIndices.Add(b + 0); outIndices.Add(b + 7); outIndices.Add(b + 3);
            // +u right (5,1,2,6)
            outIndices.Add(b + 5); outIndices.Add(b + 1); outIndices.Add(b + 2);
            outIndices.Add(b + 5); outIndices.Add(b + 2); outIndices.Add(b + 6);
            // -v bottom (0,1,5,4)
            outIndices.Add(b + 0); outIndices.Add(b + 1); outIndices.Add(b + 5);
            outIndices.Add(b + 0); outIndices.Add(b + 5); outIndices.Add(b + 4);
            // +v top (7,6,2,3)
            outIndices.Add(b + 7); outIndices.Add(b + 6); outIndices.Add(b + 2);
            outIndices.Add(b + 7); outIndices.Add(b + 2); outIndices.Add(b + 3);
        }

        /// <summary>
        /// Flood-check over SupportMask DAG: returns updated collapsed mask including any
        /// above-ground zones that can no longer transitively reach an IsGroundAnchored zone.
        /// </summary>
        public ulong ComputeUnsupportedCollapsedMask(ushort buildingId, ulong collapsedMask)
        {
            ref readonly var b = ref _buildings[buildingId];
            int n = b.ZoneCount;
            if (n <= 0 || n > 64)
            {
                throw new InvalidDataException($"Building {buildingId} has invalid ZoneCount={n} (expected 1..64).");
            }

            var zones = _zones.AsSpan(b.FirstZoneIndex, n);
            ulong alive = (~collapsedMask) & (n == 64 ? ulong.MaxValue : ((1UL << n) - 1UL));
            ulong supported = alive & b.GroundAnchoredMask;

            bool changed = true;
            while (changed)
            {
                changed = false;
                for (int i = 0; i < n; i++)
                {
                    ulong bit = 1UL << i;
                    if ((alive & bit) == 0 || (supported & bit) != 0)
                    {
                        continue;
                    }
                    if ((zones[i].SupportMask & supported) != 0)
                    {
                        supported |= bit;
                        changed = true;
                    }
                }
            }

            ulong allMask = n == 64 ? ulong.MaxValue : ((1UL << n) - 1UL);
            return collapsedMask | (allMask & ~supported);
        }

        public bool ValidateSupportDag(ushort buildingId, out bool hasCycle, out bool allReachGround)
        {
            ref readonly var b = ref _buildings[buildingId];
            int n = b.ZoneCount;
            var zones = _zones.AsSpan(b.FirstZoneIndex, n);
            Span<byte> color = stackalloc byte[n];
            hasCycle = false;

            for (int i = 0; i < n; i++)
            {
                if (color[i] == 0)
                {
                    DfsCycle(i, zones, color, ref hasCycle);
                }
            }

            ulong collapsedAfterFlood = ComputeUnsupportedCollapsedMask(buildingId, 0UL);
            allReachGround = collapsedAfterFlood == 0UL;
            return !hasCycle && allReachGround;

            static void DfsCycle(int u, ReadOnlySpan<CgaZoneMeta> zs, Span<byte> c, ref bool cycle)
            {
                c[u] = 1;
                ulong sm = zs[u].SupportMask;
                for (int v = 0; v < zs.Length; v++)
                {
                    if (((sm >> v) & 1UL) != 0)
                    {
                        if (c[v] == 1)
                        {
                            cycle = true;
                        }
                        else if (c[v] == 0)
                        {
                            DfsCycle(v, zs, c, ref cycle);
                        }
                    }
                }
                c[u] = 2;
            }
        }

        public static RcgaTileGeometry LoadRcgaTile(string path, int expectedTx = -1, int expectedTz = -1)
        {
            byte[] raw = File.ReadAllBytes(path);
            return ParseRcgaTileBytes(raw, expectedTx, expectedTz, path);
        }

        public static RcgaTileGeometry ParseRcgaTileBytes(ReadOnlySpan<byte> raw, int expectedTx = -1, int expectedTz = -1, string sourceName = "<memory>")
        {
            if (raw.Length < 24)
            {
                throw new InvalidDataException($"RCGA file '{sourceName}' too small ({raw.Length} bytes).");
            }

            ReadOnlySpan<byte> hdr = raw.Slice(0, 24);
            if (hdr[0] != (byte)'R' || hdr[1] != (byte)'C' || hdr[2] != (byte)'G' || hdr[3] != (byte)'A')
            {
                throw new InvalidDataException($"Invalid RCGA magic in '{sourceName}'.");
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(4, 4));
            if (version != 1)
            {
                throw new InvalidDataException($"Unsupported RCGA version {version} in '{sourceName}'.");
            }

            int tx = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(8, 4));
            int tz = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(12, 4));
            if (tx < 0 || tx >= TileGrid || tz < 0 || tz >= TileGrid)
            {
                throw new InvalidDataException($"RCGA tile coords ({tx},{tz}) out of bounds in '{sourceName}'.");
            }
            if ((expectedTx >= 0 && tx != expectedTx) || (expectedTz >= 0 && tz != expectedTz))
            {
                throw new InvalidDataException($"RCGA tile mismatch in '{sourceName}': ({tx},{tz}) != ({expectedTx},{expectedTz}).");
            }

            uint bldgCountU = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(16, 4));
            uint uncompBytesU = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(20, 4));
            if (bldgCountU > 65535u || uncompBytesU > 256u * 1024u * 1024u)
            {
                throw new InvalidDataException($"Invalid RCGA header counts (bldg={bldgCountU}, uncomp={uncompBytesU}) in '{sourceName}'.");
            }
            int bldgCount = (int)bldgCountU;
            int uncompBytes = (int)uncompBytesU;

            byte[] payload = new byte[uncompBytes];
            try
            {
                using var ms = new MemoryStream(raw.Slice(24).ToArray(), writable: false);
                using var z = new ZLibStream(ms, CompressionMode.Decompress);
                ReadExact(z, payload, sourceName);
            }
            catch (InvalidDataException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new InvalidDataException($"Failed to decompress RCGA payload in '{sourceName}': {ex.Message}", ex);
            }

            ReadOnlySpan<byte> p = payload;
            long bldgHdrBytes = (long)bldgCount * 36L;
            if (p.Length < bldgHdrBytes)
            {
                throw new InvalidDataException($"RCGA payload truncated before building headers in '{sourceName}'.");
            }

            int off = 0;
            var bldgs = new RcgaBuildingHeader[bldgCount];
            int totalSlices = 0;
            for (int i = 0; i < bldgCount; i++)
            {
                ushort bid = BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(off, 2));
                byte zCnt = p[off + 2];
                if (zCnt < 1 || zCnt > 64)
                {
                    throw new InvalidDataException($"RCGA building {bid} invalid zoneCount={zCnt} (must be 1..64) in '{sourceName}'.");
                }
                byte localSlot = p[off + 3];
                var origin = ReadVec3(p.Slice(off + 4, 12));
                var scale = ReadVec3(p.Slice(off + 16, 12));
                uint firstSliceU = BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(off + 28, 4));
                if (firstSliceU != (uint)totalSlices)
                {
                    throw new InvalidDataException($"RCGA building {bid} slice offset {firstSliceU} != expected {totalSlices} in '{sourceName}'.");
                }
                bldgs[i] = new RcgaBuildingHeader(bid, zCnt, localSlot, origin, scale, (int)firstSliceU);
                totalSlices += zCnt;
                off += 36;
            }

            long sliceHdrBytes = (long)totalSlices * 16L;
            if ((long)off + sliceHdrBytes > p.Length)
            {
                throw new InvalidDataException($"RCGA payload truncated before zone slice headers in '{sourceName}'.");
            }

            var slices = new RcgaZoneSlice[totalSlices];
            long totalVertsL = 0;
            long totalIndicesL = 0;
            for (int s = 0; s < totalSlices; s++)
            {
                uint rvCntU = BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(off, 4));
                uint riCntU = BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(off + 4, 4));
                uint cvCntU = BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(off + 8, 4));
                uint ciCntU = BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(off + 12, 4));
                off += 16;

                if (rvCntU > 65535u || cvCntU > 65535u || (riCntU % 3u) != 0 || (ciCntU % 3u) != 0)
                {
                    throw new InvalidDataException($"RCGA slice {s} invalid vertex/index counts in '{sourceName}'.");
                }

                int rvCnt = (int)rvCntU;
                int riCnt = (int)riCntU;
                int cvCnt = (int)cvCntU;
                int ciCnt = (int)ciCntU;

                int rVertOff = checked((int)totalVertsL);
                totalVertsL += rvCnt;
                int rIdxOff = checked((int)totalIndicesL);
                totalIndicesL += riCnt;

                int cVertOff = checked((int)totalVertsL);
                totalVertsL += cvCnt;
                int cIdxOff = checked((int)totalIndicesL);
                totalIndicesL += ciCnt;

                slices[s] = new RcgaZoneSlice(rVertOff, rvCnt, rIdxOff, riCnt, cVertOff, cvCnt, cIdxOff, ciCnt);
            }

            long expectedGeoBytes = totalVertsL * 16L + totalIndicesL * 2L;
            if ((long)off + expectedGeoBytes != p.Length)
            {
                throw new InvalidDataException($"RCGA geometry byte length mismatch in '{sourceName}': {(long)off + expectedGeoBytes} != {p.Length}.");
            }

            var allVerts = new RcgaPackedVertex[checked((int)totalVertsL)];
            var allIndices = new ushort[checked((int)totalIndicesL)];
            for (int s = 0; s < totalSlices; s++)
            {
                ref readonly var sl = ref slices[s];
                ReadVertices(p, ref off, allVerts.AsSpan(sl.RenderVertOffset, sl.RenderVertCount));
                var rIdxSpan = allIndices.AsSpan(sl.RenderIndexOffset, sl.RenderIndexCount);
                ReadIndices(p, ref off, rIdxSpan, sl.RenderVertCount, sourceName);
                ReadVertices(p, ref off, allVerts.AsSpan(sl.ColVertOffset, sl.ColVertCount));
                var cIdxSpan = allIndices.AsSpan(sl.ColIndexOffset, sl.ColIndexCount);
                ReadIndices(p, ref off, cIdxSpan, sl.ColVertCount, sourceName);
            }

            return new RcgaTileGeometry(tx, tz, bldgs, slices, allVerts, allIndices);
        }

        private static void ReadVertices(ReadOnlySpan<byte> src, ref int off, Span<RcgaPackedVertex> dst)
        {
            for (int i = 0; i < dst.Length; i++)
            {
                short qx = BinaryPrimitives.ReadInt16LittleEndian(src.Slice(off, 2));
                short qy = BinaryPrimitives.ReadInt16LittleEndian(src.Slice(off + 2, 2));
                short qz = BinaryPrimitives.ReadInt16LittleEndian(src.Slice(off + 4, 2));
                sbyte nx = unchecked((sbyte)src[off + 6]);
                sbyte ny = unchecked((sbyte)src[off + 7]);
                ushort qu = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(off + 8, 2));
                ushort qv = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(off + 10, 2));
                byte c0 = src[off + 12];
                byte c1 = src[off + 13];
                byte c2 = src[off + 14];
                byte c3 = src[off + 15];
                dst[i] = new RcgaPackedVertex(qx, qy, qz, nx, ny, qu, qv, c0, c1, c2, c3);
                off += 16;
            }
        }

        private static void ReadIndices(ReadOnlySpan<byte> src, ref int off, Span<ushort> dst, int vertCount, string sourceName)
        {
            for (int i = 0; i < dst.Length; i++)
            {
                ushort idx = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(off, 2));
                if (idx >= vertCount)
                {
                    throw new InvalidDataException($"RCGA vertex index {idx} >= vertCount {vertCount} in '{sourceName}'.");
                }
                dst[i] = idx;
                off += 2;
            }
        }

        private static Vector3 ReadVec3(ReadOnlySpan<byte> src) =>
            new(
                BinaryPrimitives.ReadSingleLittleEndian(src.Slice(0, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(src.Slice(4, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(src.Slice(8, 4)));

        private static void ReadExact(Stream s, byte[] dst, string path)
        {
            int total = 0;
            while (total < dst.Length)
            {
                int read = s.Read(dst, total, dst.Length - total);
                if (read <= 0)
                {
                    throw new InvalidDataException($"Unexpected EOF decompressing '{path}' at {total}/{dst.Length}.");
                }
                total += read;
            }
        }
    }
}
