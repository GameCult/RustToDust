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

        public void BuildTileCollisionMesh(
            int tx,
            int tz,
            Func<ushort, ulong>? getCollapsedMask,
            List<Vector3> outVerts,
            List<int> outIndices)
        {
            outVerts.Clear();
            outIndices.Clear();

            if (!TryGetTileGeometry(tx, tz, out var tile) || tile is null)
            {
                return;
            }

            var bldgs = tile.Buildings;
            var slices = tile.Slices;
            var verts = tile.Vertices;
            var indices = tile.Indices;

            for (int b = 0; b < bldgs.Length; b++)
            {
                ref readonly var bh = ref bldgs[b];
                ulong collapsed = getCollapsedMask is not null ? getCollapsedMask(bh.BuildingId) : 0UL;
                for (int z = 0; z < bh.ZoneCount; z++)
                {
                    if ((collapsed & (1UL << z)) != 0)
                    {
                        continue;
                    }

                    ref readonly var sl = ref slices[bh.FirstZoneSliceIndex + z];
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
