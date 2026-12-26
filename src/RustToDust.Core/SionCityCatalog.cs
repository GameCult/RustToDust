using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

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
        ModernCommercial = 7,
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
        HasSuperstructure = 1 << 5,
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
        public bool HasSuperstructure => (Flags & CgaZoneFlags.HasSuperstructure) != 0;
    }

    public readonly record struct OccupancyDirtyRect(
        float MinX,
        float MinZ,
        float MaxX,
        float MaxZ);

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
        string Name,
        ushort PackedRoofRgb555 = 0);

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
            var cached = Volatile.Read(ref _unpackedRender);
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
            return Interlocked.CompareExchange(ref _unpackedRender, built, null) ?? built;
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
        public const uint ExpectedRcgbVersion = 2u;

        private readonly string _sionDirectory;
        private readonly CgaBuildingMeta[] _buildings;
        private readonly CgaZoneMeta[] _zones;
        private readonly int[][] _tileBuildingIndices;
        private readonly ConstructiveWallProfile[] _constructiveProfiles;
        private readonly ConstructiveBuildingTopology[] _constructiveTopologies;
        private readonly object _tileLock = new();
        private readonly RcgaTileGeometry?[] _tileCache = new RcgaTileGeometry?[TileCount];
        private readonly object _segLock = new();
        private readonly Dictionary<uint, FortressWallZoneData> _fortressSegCache = new();
        private readonly Dictionary<uint, FloorSlabZoneGeometry> _floorSlabGeomCache = new();
        private readonly Dictionary<uint, ConstructiveObb[]> _floorSlabQuadBoxesCache = new();
        private readonly object _paletteLock = new();
        private readonly Dictionary<uint, short> _zoneWallPaletteCache = new();
        private readonly object _baseDemLock = new();
        private bool _baseDemLoadAttempted;
        private ushort[]? _baseDem;
        private int _baseDemGridRes;
        private float _baseDemSizeM;
        private float _baseDemMinY;
        private float _baseDemScale;
        private SionGroundCatalog? _groundCatalog;

        private readonly record struct FootprintEdge2D(
            float Ax,
            float Az,
            float Bx,
            float Bz,
            float OutNx,
            float OutNz,
            float YMin,
            float YMax,
            ushort ClusterA,
            ushort ClusterB);
        private readonly record struct Rect2D(
            float MinX,
            float MaxX,
            float MinZ,
            float MaxZ,
            float YMin,
            float YMax);
        private sealed record BuildingFootprint2D(
            FootprintEdge2D[] Edges,
            bool IsClosed,
            int ClusterCount,
            Rect2D[] InteriorCoreRects,
            Rect2D[] NeighborFallbackRects);
        private readonly record struct InteriorTri2D(
            float X0, float Z0, float X1, float Z1, float X2, float Z2,
            float MinX, float MaxX, float MinZ, float MaxZ,
            float YMin, float YMax,
            bool IsRoofSegment);
        private const int FootprintGridRes = 64;
        private readonly object _footprintLock = new();
        private List<ushort>[]? _footprintGrid;
        private float _fpGridMinX;
        private float _fpGridMinZ;
        private float _fpGridInvCellX;
        private float _fpGridInvCellZ;
        private BuildingFootprint2D?[]? _buildingFootprints;
        private InteriorTri2D[]?[]? _buildingInteriorTris;

        private SionCityCatalog(
            string sionDirectory,
            string assetFingerprint,
            CgaBuildingMeta[] buildings,
            CgaZoneMeta[] zones,
            int[][] tileBuildingIndices,
            ConstructiveWallProfile[] constructiveProfiles,
            ConstructiveBuildingTopology[] constructiveTopologies)
        {
            _sionDirectory = sionDirectory;
            AssetFingerprint = assetFingerprint;
            _buildings = buildings;
            _zones = zones;
            _tileBuildingIndices = tileBuildingIndices;
            _constructiveProfiles = constructiveProfiles;
            _constructiveTopologies = constructiveTopologies;
        }

        public string AssetFingerprint { get; }
        public IReadOnlyList<CgaBuildingMeta> Buildings => _buildings;
        public IReadOnlyList<CgaZoneMeta> Zones => _zones;
        public IReadOnlyList<ConstructiveWallProfile> ConstructiveProfiles => _constructiveProfiles;

        public ConstructiveBuildingTopology GetConstructiveTopology(ushort buildingId) =>
            buildingId < _constructiveTopologies.Length
                ? _constructiveTopologies[buildingId]
                : ConstructiveBuildingTopology.Empty;

        public ReadOnlySpan<CgaZoneMeta> GetZonesForBuilding(ushort buildingId)
        {
            ref readonly var b = ref _buildings[buildingId];
            return _zones.AsSpan(b.FirstZoneIndex, b.ZoneCount);
        }

        public bool TryResolveZoneWallPaletteId(ushort buildingId, byte zoneIndex, out byte paletteId)
        {
            paletteId = 0;
            if (buildingId >= _buildings.Length || zoneIndex >= _buildings[buildingId].ZoneCount)
            {
                return false;
            }
            uint cacheKey = ((uint)buildingId << 8) | zoneIndex;
            lock (_paletteLock)
            {
                if (_zoneWallPaletteCache.TryGetValue(cacheKey, out short cached))
                {
                    if (cached < 0)
                    {
                        return false;
                    }
                    paletteId = (byte)cached;
                    return true;
                }
            }

            short resolved = -1;
            ref readonly var b = ref _buildings[buildingId];
            if (TryGetTileGeometry(b.Tx, b.Tz, out var tile) && tile is not null && b.LocalSlot < tile.Buildings.Length)
            {
                ref readonly var bh = ref tile.Buildings[b.LocalSlot];
                if (zoneIndex < bh.ZoneCount)
                {
                    ref readonly var sl = ref tile.Slices[bh.FirstZoneSliceIndex + zoneIndex];
                    int vertOff = sl.RenderVertCount > 0 ? sl.RenderVertOffset : sl.ColVertOffset;
                    int vertCount = sl.RenderVertCount > 0 ? sl.RenderVertCount : sl.ColVertCount;
                    for (int vi = 0; vi < vertCount; vi++)
                    {
                        int pal = tile.Vertices[vertOff + vi].MaterialPaletteId & 31;
                        if (pal == 0 || pal == 1 || (pal >= 2 && pal <= 10) ||
                            (pal >= 12 && pal <= 14) || pal == 18 || pal == 19 ||
                            pal == 20 || pal == 23 || pal == 24 || pal == 25 || pal == 26)
                        {
                            resolved = (short)pal;
                            break;
                        }
                    }
                }
            }

            lock (_paletteLock)
            {
                _zoneWallPaletteCache[cacheKey] = resolved;
            }
            if (resolved < 0)
            {
                return false;
            }
            paletteId = (byte)resolved;
            return true;
        }

        /// <summary>
        /// Single-authority patch appearance resolver for decomposed wall bays.
        /// Uses <see cref="TryResolveZoneWallPaletteId"/> for wall palette selection and
        /// offsets building-relative indices by <c>unpacked.BldgVertOffsets[tileBldgIndex]</c>
        /// when reading per-vertex AO so <c>LocalSlot &gt; 0</c> buildings never read Building 0's vertices.
        /// </summary>
        public void ResolveZonePatchAppearance(
            UnpackedRcgaRenderTile unpacked,
            int tileBldgIndex,
            in RcgaBuildingHeader bh,
            int zoneIndex,
            int zoneIdxOffset,
            int zoneIdxCount,
            CgaMaterialClass zoneMat,
            out int baseWallPal,
            out Vector4 zoneColorRgba)
        {
            int defaultPal = zoneMat switch
            {
                CgaMaterialClass.FortressStone => 1,
                CgaMaterialClass.Concrete => 8,
                CgaMaterialClass.Steel => 9,
                CgaMaterialClass.TimberOrGlass => 14,
                _ => 3,
            };

            int bVOff = (uint)tileBldgIndex < (uint)unpacked.BldgVertOffsets.Length
                ? unpacked.BldgVertOffsets[tileBldgIndex]
                : 0;
            var cwIdx = unpacked.CwBldgRelativeIndices;
            var colors = unpacked.ColorsRgba;

            bool hasResolvedPal = TryResolveZoneWallPaletteId(bh.BuildingId, (byte)zoneIndex, out byte resolvedPal);
            baseWallPal = hasResolvedPal ? resolvedPal : defaultPal;

            float baseAo = 1f;
            bool pickedAo = false;
            bool hasFirstVert = false;
            float firstVertAo = 1f;
            int firstVertPal = defaultPal;

            int endIdx = Math.Min(zoneIdxOffset + zoneIdxCount, cwIdx.Length);
            for (int k = zoneIdxOffset; k < endIdx; k++)
            {
                int gv = bVOff + cwIdx[k];
                if ((uint)gv >= (uint)colors.Length)
                {
                    continue;
                }
                var vc = colors[gv];
                int pal = (int)MathF.Round(vc.Y * 255f) & 31;
                if (!hasFirstVert)
                {
                    hasFirstVert = true;
                    firstVertAo = vc.Z;
                    firstVertPal = pal;
                }
                if (pal == baseWallPal)
                {
                    baseAo = vc.Z;
                    pickedAo = true;
                    break;
                }
            }

            if (!hasResolvedPal && hasFirstVert &&
                firstVertPal != 11 && firstVertPal != 15 && firstVertPal != 16 &&
                firstVertPal != 17 && firstVertPal != 21 && firstVertPal != 28)
            {
                baseWallPal = firstVertPal;
            }
            if (!pickedAo && hasFirstVert)
            {
                baseAo = firstVertAo;
            }

            var facadeStyle = bh.BuildingId < _buildings.Length
                ? ConstructiveKitCatalog.ClassifyFacadeStyle(_buildings[bh.BuildingId].MicroZone, zoneMat, baseWallPal)
                : ConstructiveKitCatalog.ClassifyFacadeStyle(CgaMicroZone.OldTown, zoneMat, baseWallPal);

            zoneColorRgba = new Vector4(
                zoneIndex / 255f,
                ConstructiveKitCatalog.PackPaletteColorG(baseWallPal, hasWindows: false, facadeStyle),
                MathF.Max(baseAo, 0.90f),
                bh.LocalSlot / 255f);
        }

        public bool SupportsZoneProceduralWindows(ushort buildingId, byte zoneIndex, in CgaZoneMeta zm)
        {
            if (buildingId >= _buildings.Length)
            {
                return false;
            }
            ref readonly var bm = ref _buildings[buildingId];
            if (!ConstructiveGeometryKernel.SupportsProceduralWindowsBuilding(bm.MicroZone, bm.ArchStyle))
            {
                return false;
            }
            if (zm.Kind != CgaZoneKind.WallBay ||
                zm.HasWindowOpenings ||
                zm.MaterialClass is CgaMaterialClass.Steel or CgaMaterialClass.FortressStone)
            {
                return false;
            }
            if (zm.MaterialClass == CgaMaterialClass.Concrete &&
                bm.MicroZone is not (CgaMicroZone.Vissigen or CgaMicroZone.ModernCommercial))
            {
                return false;
            }
            if (TryResolveZoneWallPaletteId(buildingId, zoneIndex, out byte palId))
            {
                return ConstructiveGeometryKernel.SupportsProceduralWindows(palId, zm.MaterialClass);
            }
            return zm.MaterialClass == CgaMaterialClass.Masonry;
        }

        public float GetSpanTerrainMaxY(in WallBaySegment seg, float u0, float u1, float depthOutM = 0f, TerrainField? terrain = null, bool staticTerrainOnly = false)
        {
            float spanU = MathF.Max(0f, u1 - u0);
            int uSteps = Math.Max(5, (int)MathF.Ceiling(spanU / 0.25f));
            int dSteps = depthOutM > 0.01f ? 4 : 0;
            float maxT = float.NegativeInfinity;
            bool any = false;
            for (int iu = 0; iu <= uSteps; iu++)
            {
                float u = u0 + spanU * (iu / (float)uSteps);
                for (int id = 0; id <= dSteps; id++)
                {
                    float d = dSteps > 0 ? depthOutM * (id / (float)dSteps) : 0f;
                    Vector3 wp = seg.LocalToWorld(u, 0f, d);
                    float ty;
                    if (terrain is not null)
                    {
                        ty = staticTerrainOnly
                            ? MathF.Max(terrain.SampleBaseHeight(wp.X, wp.Z), terrain.SampleStaticHeightThreadSafe(wp.X, wp.Z))
                            : MathF.Max(terrain.SampleBaseHeight(wp.X, wp.Z), terrain.SampleHeight(wp.X, wp.Z));
                    }
                    else if (!TrySampleBaseDemY(wp.X, wp.Z, null, out ty))
                    {
                        continue;
                    }
                    if (!any || ty > maxT) maxT = ty;
                    any = true;
                }
            }
            return any ? maxT : seg.YBot - 0.80f;
        }

        /// <summary>
        /// Single-authority exact 2D XZ building footprint clearance query (broad-phase spatial grid +
        /// narrow-phase exact closed-loop winding-number point-in-polygon and edge distance).
        /// - Never calls winding-number on unclosed edge chains (zero horizontal scanline streaks outside open buildings).
        /// - Never self-blocks on axis-aligned bounding boxes of diagonal/L/U-shaped buildings.
        /// - Blocks concave self-intersections, InteriorCore interiors on open chains, and any neighbor within <paramref name="padding"/>.
        /// </summary>
        public bool IsInsideOrNearBuildingFootprintXz(
            float x,
            float z,
            float padding,
            int excludeBuildingId = -1)
        {
            if (_buildings.Length == 0)
            {
                return false;
            }
            EnsureFootprintSpatialIndex();
            var grid = Volatile.Read(ref _footprintGrid)!;
            float pad = MathF.Max(0f, padding);
            float padSq = pad * pad;

            int minCx = Math.Clamp((int)MathF.Floor((x - pad - _fpGridMinX) * _fpGridInvCellX), 0, FootprintGridRes - 1);
            int maxCx = Math.Clamp((int)MathF.Floor((x + pad - _fpGridMinX) * _fpGridInvCellX), 0, FootprintGridRes - 1);
            int minCz = Math.Clamp((int)MathF.Floor((z - pad - _fpGridMinZ) * _fpGridInvCellZ), 0, FootprintGridRes - 1);
            int maxCz = Math.Clamp((int)MathF.Floor((z + pad - _fpGridMinZ) * _fpGridInvCellZ), 0, FootprintGridRes - 1);

            for (int cz = minCz; cz <= maxCz; cz++)
            {
                int rowOff = cz * FootprintGridRes;
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    var bucket = grid[rowOff + cx];
                    for (int i = 0; i < bucket.Count; i++)
                    {
                        ushort candId = bucket[i];
                        ref readonly var cb = ref _buildings[candId];
                        if (x < cb.BoundsMin.X - pad || x > cb.BoundsMax.X + pad ||
                            z < cb.BoundsMin.Z - pad || z > cb.BoundsMax.Z + pad)
                        {
                            continue;
                        }

                        var fp = GetOrBuildBuildingFootprint(candId);
                        if (candId == excludeBuildingId)
                        {
                            if ((fp.IsClosed && IsPointInsidePolygonWinding(fp.Edges, x, z)) ||
                                ContainsAnyRect(fp.InteriorCoreRects, x, z, 0f))
                            {
                                return true;
                            }
                            continue;
                        }

                        if (fp.IsClosed)
                        {
                            if (IsPointInsidePolygonWinding(fp.Edges, x, z))
                            {
                                return true;
                            }
                            if (pad > 0f && MinDistSqToEdges(fp.Edges, x, z) <= padSq)
                            {
                                return true;
                            }
                            if (ContainsAnyRect(fp.InteriorCoreRects, x, z, pad))
                            {
                                return true;
                            }
                        }
                        else
                        {
                            // Unclosed edge chain or non-constructive building: NEVER run winding-number!
                            if (fp.Edges.Length > 0 && pad > 0f && MinDistSqToEdges(fp.Edges, x, z) <= padSq)
                            {
                                return true;
                            }
                            if (ContainsAnyRect(fp.NeighborFallbackRects, x, z, pad))
                            {
                                return true;
                            }
                        }
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Exact 2D local-frame segment-vs-rectangle intersection check testing whether an overhang
        /// spanning [u0, u1] x [dMin, dMax] along <paramref name="seg"/> at elevation [yMin, yMax]
        /// pierces or comes within <paramref name="clearanceM"/> of any other exterior WallBaySegment
        /// of the same building (catches reflex L/U wings even on open SegRef chains).
        /// </summary>
        public bool OverhangIntersectsSelfWall(
            ushort buildingId,
            in WallBaySegment seg,
            float u0,
            float u1,
            float dMin,
            float dMax,
            float yMin,
            float yMax,
            float clearanceM = 0.05f)
        {
            if (buildingId >= _constructiveTopologies.Length)
            {
                return false;
            }
            var segRefs = _constructiveTopologies[buildingId].SegRefs;
            if (segRefs.Length == 0)
            {
                return false;
            }
            float clear = MathF.Max(0f, clearanceM);
            float rU0 = u0 - clear;
            float rU1 = u1 + clear;
            float rD0 = MathF.Max(0.03f, dMin - clear);
            float rD1 = dMax + clear;

            for (int i = 0; i < segRefs.Length; i++)
            {
                ref readonly var sr = ref segRefs[i];
                if ((sr.Flags & ConstructiveStructuralFlags.IsExterior) == 0 ||
                    sr.YTop <= yMin || sr.YBot >= yMax)
                {
                    continue;
                }
                ref readonly var prof = ref _constructiveProfiles[sr.ProfileIdx];
                float dx = prof.OutBx - prof.OutAx;
                float dz = prof.OutBz - prof.OutAz;
                float len = MathF.Sqrt(dx * dx + dz * dz);
                if (len < 1e-4f)
                {
                    continue;
                }
                float otUx = dx / len;
                float otUz = dz / len;
                float onX = -otUz;
                float onZ = otUx;

                float uA = prof.OutAx * seg.T_U.X + prof.OutAz * seg.T_U.Z;
                float dA = (prof.OutAx * seg.N_Out.X + prof.OutAz * seg.N_Out.Z) - seg.PlaneD;
                float uB = prof.OutBx * seg.T_U.X + prof.OutBz * seg.T_U.Z;
                float dB = (prof.OutBx * seg.N_Out.X + prof.OutBz * seg.N_Out.Z) - seg.PlaneD;

                // Skip the emitting wall (and co-planar stacked wall tiers on the same outer plane)
                if (onX * seg.N_Out.X + onZ * seg.N_Out.Z > 0.98f && MathF.Abs(dA) < 0.05f && MathF.Abs(dB) < 0.05f)
                {
                    continue;
                }

                // Compute inner face endpoints of this solid wall trapezoid (catches acute spikes whose inner wall protrudes into +N_Out!)
                float inAx = prof.OutAx + otUx * prof.UMinInnerDelta - onX * prof.WallThickM;
                float inAz = prof.OutAz + otUz * prof.UMinInnerDelta - onZ * prof.WallThickM;
                float inBx = prof.OutBx + otUx * prof.UMaxInnerDelta - onX * prof.WallThickM;
                float inBz = prof.OutBz + otUz * prof.UMaxInnerDelta - onZ * prof.WallThickM;
                float uiA = inAx * seg.T_U.X + inAz * seg.T_U.Z;
                float diA = (inAx * seg.N_Out.X + inAz * seg.N_Out.Z) - seg.PlaneD;
                float uiB = inBx * seg.T_U.X + inBz * seg.T_U.Z;
                float diB = (inBx * seg.N_Out.X + inBz * seg.N_Out.Z) - seg.PlaneD;

                if (SegmentIntersectsRect2D(uA, dA, uB, dB, rU0, rD0, rU1, rD1) ||
                    SegmentIntersectsRect2D(uB, dB, uiB, diB, rU0, rD0, rU1, rD1) ||
                    SegmentIntersectsRect2D(uiB, diB, uiA, diA, rU0, rD0, rU1, rD1) ||
                    SegmentIntersectsRect2D(uiA, diA, uA, dA, rU0, rD0, rU1, rD1))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool SegmentIntersectsRect2D(
            float x0, float y0, float x1, float y1,
            float rMinX, float rMinY, float rMaxX, float rMaxY)
        {
            float dx = x1 - x0;
            float dy = y1 - y0;
            float tMin = 0f;
            float tMax = 1f;

            if (MathF.Abs(dx) < 1e-7f)
            {
                if (x0 < rMinX || x0 > rMaxX) return false;
            }
            else
            {
                float inv = 1f / dx;
                float t1 = (rMinX - x0) * inv;
                float t2 = (rMaxX - x0) * inv;
                if (t1 > t2) (t1, t2) = (t2, t1);
                if (t1 > tMin) tMin = t1;
                if (t2 < tMax) tMax = t2;
                if (tMin > tMax) return false;
            }

            if (MathF.Abs(dy) < 1e-7f)
            {
                if (y0 < rMinY || y0 > rMaxY) return false;
            }
            else
            {
                float inv = 1f / dy;
                float t1 = (rMinY - y0) * inv;
                float t2 = (rMaxY - y0) * inv;
                if (t1 > t2) (t1, t2) = (t2, t1);
                if (t1 > tMin) tMin = t1;
                if (t2 < tMax) tMax = t2;
                if (tMin > tMax) return false;
            }

            return true;
        }

        private static bool ContainsAnyRect(
            ReadOnlySpan<Rect2D> rects,
            float x,
            float z,
            float pad,
            float bodyMinY = float.NegativeInfinity,
            float bodyMaxY = float.PositiveInfinity,
            bool filterByY = false,
            float yTol = 0.15f)
        {
            for (int i = 0; i < rects.Length; i++)
            {
                ref readonly var r = ref rects[i];
                if (filterByY && (r.YMax <= bodyMinY + yTol || r.YMin >= bodyMaxY - yTol))
                {
                    continue;
                }
                if (x >= r.MinX - pad && x <= r.MaxX + pad && z >= r.MinZ - pad && z <= r.MaxZ + pad)
                {
                    return true;
                }
            }
            return false;
        }

        private void EnsureFootprintSpatialIndex()
        {
            if (Volatile.Read(ref _footprintGrid) is not null)
            {
                return;
            }
            lock (_footprintLock)
            {
                if (Volatile.Read(ref _footprintGrid) is not null)
                {
                    return;
                }
                float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
                float minZ = float.PositiveInfinity, maxZ = float.NegativeInfinity;
                for (int i = 0; i < _buildings.Length; i++)
                {
                    ref readonly var b = ref _buildings[i];
                    if (b.BoundsMin.X < minX) minX = b.BoundsMin.X;
                    if (b.BoundsMax.X > maxX) maxX = b.BoundsMax.X;
                    if (b.BoundsMin.Z < minZ) minZ = b.BoundsMin.Z;
                    if (b.BoundsMax.Z > maxZ) maxZ = b.BoundsMax.Z;
                }
                if (!float.IsFinite(minX))
                {
                    minX = -1536f; maxX = 1536f; minZ = -1536f; maxZ = 1536f;
                }
                minX -= 4f; maxX += 4f; minZ -= 4f; maxZ += 4f;
                float invX = FootprintGridRes / MathF.Max(1f, maxX - minX);
                float invZ = FootprintGridRes / MathF.Max(1f, maxZ - minZ);

                var grid = new List<ushort>[FootprintGridRes * FootprintGridRes];
                for (int i = 0; i < grid.Length; i++)
                {
                    grid[i] = new List<ushort>(4);
                }

                for (int bi = 0; bi < _buildings.Length; bi++)
                {
                    ref readonly var b = ref _buildings[bi];
                    int x0 = Math.Clamp((int)MathF.Floor((b.BoundsMin.X - minX) * invX), 0, FootprintGridRes - 1);
                    int x1 = Math.Clamp((int)MathF.Floor((b.BoundsMax.X - minX) * invX), 0, FootprintGridRes - 1);
                    int z0 = Math.Clamp((int)MathF.Floor((b.BoundsMin.Z - minZ) * invZ), 0, FootprintGridRes - 1);
                    int z1 = Math.Clamp((int)MathF.Floor((b.BoundsMax.Z - minZ) * invZ), 0, FootprintGridRes - 1);
                    ushort id = (ushort)bi;
                    for (int cz = z0; cz <= z1; cz++)
                    {
                        int row = cz * FootprintGridRes;
                        for (int cx = x0; cx <= x1; cx++)
                        {
                            grid[row + cx].Add(id);
                        }
                    }
                }

                _fpGridMinX = minX;
                _fpGridMinZ = minZ;
                _fpGridInvCellX = invX;
                _fpGridInvCellZ = invZ;
                Volatile.Write(ref _buildingFootprints, new BuildingFootprint2D?[_buildings.Length]);
                Volatile.Write(ref _buildingInteriorTris, new InteriorTri2D[]?[_buildings.Length]);
                Volatile.Write(ref _footprintGrid, grid);
            }
        }

        public static bool ShouldDeferPlinthToWalls(in CgaBuildingMeta b) =>
            b.Name.StartsWith("Mur en pierres", StringComparison.OrdinalIgnoreCase) ||
            (b.MicroZone == CgaMicroZone.Fortress && (b.BoundsMax.X - b.BoundsMin.X) > 40f);

        public static bool IsOpenSpanRailStructure(string? name) =>
            !string.IsNullOrEmpty(name) &&
            (name.Contains("SBB Catenary", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("Perron Canopy", StringComparison.OrdinalIgnoreCase));

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static bool IsBuildingInteriorFillZone(
            in CgaBuildingMeta b,
            in CgaZoneMeta zm,
            bool hasUpperStanding)
        {
            if (zm.IsOverpassDeck || zm.IsElevatedSpan || IsOpenSpanRailStructure(b.Name))
            {
                return false;
            }
            return zm.Kind switch
            {
                CgaZoneKind.FloorSlab or CgaZoneKind.InteriorCore or CgaZoneKind.RoofSegment => true,
                CgaZoneKind.Plinth => !ShouldDeferPlinthToWalls(in b) &&
                    (zm.IsGroundAnchored || hasUpperStanding) &&
                    (hasUpperStanding || zm.BoundsMax.Y > b.GroundY + 0.65f),
                _ => false,
            };
        }

        public bool IsPointInsideIntactBuildingFootprintOrInteriorXz(ushort buildingId, float x, float z, float padding = 0f) =>
            IsPointInsideIntactBuildingFootprintOrInteriorXzCore(
                buildingId, x, float.NegativeInfinity, float.PositiveInfinity, z, padding,
                filterByY: false, excludeRoofSegments: false);

        public bool IsPointInsideIntactBuildingFootprintOrInteriorXz(
            ushort buildingId,
            float x,
            float bodyMinY,
            float bodyMaxY,
            float z,
            float padding = 0f) =>
            IsPointInsideIntactBuildingFootprintOrInteriorXzCore(
                buildingId, x, bodyMinY, bodyMaxY, z, padding,
                filterByY: float.IsFinite(bodyMinY) && float.IsFinite(bodyMaxY),
                excludeRoofSegments: true);

        private bool IsPointInsideIntactBuildingFootprintOrInteriorXzCore(
            ushort buildingId,
            float x,
            float bodyMinY,
            float bodyMaxY,
            float z,
            float padding,
            bool filterByY,
            bool excludeRoofSegments)
        {
            if (buildingId >= _buildings.Length)
            {
                return false;
            }

            const float yTol = 0.10f;
            EnsureFootprintSpatialIndex();
            var fp = GetOrBuildBuildingFootprint(buildingId);
            float pad = MathF.Max(0f, padding);
            float padSq = pad * pad;

            bool activeClosed = fp.IsClosed &&
                (!filterByY || AreEdgesClosed(fp.Edges, fp.ClusterCount, bodyMinY, bodyMaxY, yTol));

            if (activeClosed)
            {
                if (IsPointInsidePolygonWinding(fp.Edges, x, z, bodyMinY, bodyMaxY, filterByY, yTol))
                {
                    return true;
                }
                if (pad > 0f && MinDistSqToEdges(fp.Edges, x, z, bodyMinY, bodyMaxY, filterByY, yTol) <= padSq)
                {
                    return true;
                }
                if (ContainsAnyRect(fp.InteriorCoreRects, x, z, pad, bodyMinY, bodyMaxY, filterByY, yTol))
                {
                    return true;
                }
                return false;
            }

            if (fp.Edges.Length > 0 && pad > 0f && MinDistSqToEdges(fp.Edges, x, z, bodyMinY, bodyMaxY, filterByY, yTol) <= padSq)
            {
                return true;
            }
            if (ContainsAnyRect(fp.InteriorCoreRects, x, z, pad, bodyMinY, bodyMaxY, filterByY, yTol))
            {
                return true;
            }

            var tris = GetOrBuildBuildingInteriorTris(buildingId);
            for (int i = 0; i < tris.Length; i++)
            {
                ref readonly var t = ref tris[i];
                if (excludeRoofSegments && t.IsRoofSegment)
                {
                    continue;
                }
                if (filterByY && (t.YMax <= bodyMinY + yTol || t.YMin >= bodyMaxY - yTol))
                {
                    continue;
                }
                if (x < t.MinX - pad || x > t.MaxX + pad ||
                    z < t.MinZ - pad || z > t.MaxZ + pad)
                {
                    continue;
                }
                if (FloorSlabZoneGeometry.PointToTriDistanceSqXZ(
                        x, z,
                        new Vector2(t.X0, t.Z0),
                        new Vector2(t.X1, t.Z1),
                        new Vector2(t.X2, t.Z2)) <= padSq)
                {
                    return true;
                }
            }
            return false;
        }

        public bool TryResolveIntactBuildingFootprintOverlapXz(
            ushort buildingId,
            float x,
            float z,
            float padding,
            out float outX,
            out float outZ,
            out Vector2 pushNormal) =>
            TryResolveIntactBuildingFootprintOverlapXz(
                buildingId, x, float.NegativeInfinity, float.PositiveInfinity, z, padding,
                out outX, out outZ, out pushNormal);

        public bool TryResolveIntactBuildingFootprintOverlapXz(
            ushort buildingId,
            float x,
            float bodyMinY,
            float bodyMaxY,
            float z,
            float padding,
            out float outX,
            out float outZ,
            out Vector2 pushNormal)
        {
            outX = x;
            outZ = z;
            pushNormal = Vector2.Zero;
            bool filterByY = float.IsFinite(bodyMinY) && float.IsFinite(bodyMaxY);
            if (!IsPointInsideIntactBuildingFootprintOrInteriorXzCore(
                    buildingId, x, bodyMinY, bodyMaxY, z, padding,
                    filterByY: filterByY, excludeRoofSegments: filterByY))
            {
                return false;
            }

            const float yTol = 0.10f;
            float pad = MathF.Max(0f, padding);
            float padSq = pad * pad;
            float clearPad = pad + 0.06f;
            var fp = GetOrBuildBuildingFootprint(buildingId);
            bool activeClosed = fp.IsClosed &&
                (!filterByY || AreEdgesClosed(fp.Edges, fp.ClusterCount, bodyMinY, bodyMaxY, yTol));

            if (fp.Edges.Length > 0)
            {
                float bestDistSq = float.PositiveInfinity;
                float bestCx = x;
                float bestCz = z;
                int bestEdgeIdx = -1;
                for (int i = 0; i < fp.Edges.Length; i++)
                {
                    ref readonly var e = ref fp.Edges[i];
                    if (filterByY && (e.YMax <= bodyMinY + yTol || e.YMin >= bodyMaxY - yTol))
                    {
                        continue;
                    }
                    float dx = e.Bx - e.Ax;
                    float dz = e.Bz - e.Az;
                    float lenSq = dx * dx + dz * dz;
                    float cx, cz;
                    if (lenSq < 1e-8f)
                    {
                        cx = e.Ax;
                        cz = e.Az;
                    }
                    else
                    {
                        float t = Math.Clamp(((x - e.Ax) * dx + (z - e.Az) * dz) / lenSq, 0f, 1f);
                        cx = e.Ax + t * dx;
                        cz = e.Az + t * dz;
                    }
                    float ex = x - cx;
                    float ez = z - cz;
                    float dSq = ex * ex + ez * ez;
                    if (dSq < bestDistSq)
                    {
                        bestDistSq = dSq;
                        bestCx = cx;
                        bestCz = cz;
                        bestEdgeIdx = i;
                    }
                }

                if (bestEdgeIdx >= 0)
                {
                    ref readonly var be = ref fp.Edges[bestEdgeIdx];
                    Vector2 edgeOut = new(be.OutNx, be.OutNz);
                    bool insidePoly = activeClosed && IsPointInsidePolygonWinding(fp.Edges, x, z, bodyMinY, bodyMaxY, filterByY, yTol);
                    float signedDist = (x - bestCx) * edgeOut.X + (z - bestCz) * edgeOut.Y;

                    if (bestDistSq <= padSq || insidePoly || signedDist < 0f)
                    {
                        Vector2 outDir;
                        if (signedDist < 0f)
                        {
                            if (insidePoly && bestDistSq > 1e-8f)
                            {
                                float invD = 1f / MathF.Sqrt(bestDistSq);
                                Vector2 toEdge = new((bestCx - x) * invD, (bestCz - z) * invD);
                                outDir = Vector2.Dot(toEdge, edgeOut) > 0.25f ? toEdge : edgeOut;
                            }
                            else
                            {
                                outDir = edgeOut;
                            }
                        }
                        else if (bestDistSq > 1e-8f)
                        {
                            float invD = 1f / MathF.Sqrt(bestDistSq);
                            Vector2 radial = new((x - bestCx) * invD, (z - bestCz) * invD);
                            outDir = Vector2.Dot(radial, edgeOut) > 0.25f ? radial : edgeOut;
                        }
                        else
                        {
                            outDir = edgeOut;
                        }

                        float candX = bestCx + outDir.X * clearPad;
                        float candZ = bestCz + outDir.Y * clearPad;
                        Vector2 move = new(candX - x, candZ - z);
                        if (Vector2.Dot(move, edgeOut) > 0f &&
                            (!activeClosed || !IsPointInsidePolygonWinding(fp.Edges, candX, candZ, bodyMinY, bodyMaxY, filterByY, yTol)))
                        {
                            outX = candX;
                            outZ = candZ;
                            pushNormal = outDir;
                            return true;
                        }
                    }
                }
            }

            Rect2D[] rects = fp.InteriorCoreRects.Length > 0
                ? fp.InteriorCoreRects
                : (fp.NeighborFallbackRects.Length > 0
                    ? fp.NeighborFallbackRects
                    : new[] { new Rect2D(_buildings[buildingId].BoundsMin.X, _buildings[buildingId].BoundsMax.X, _buildings[buildingId].BoundsMin.Z, _buildings[buildingId].BoundsMax.Z, _buildings[buildingId].GroundY, _buildings[buildingId].RoofY) });
            for (int r = 0; r < rects.Length; r++)
            {
                ref readonly var rc = ref rects[r];
                if (filterByY && (rc.YMax <= bodyMinY + yTol || rc.YMin >= bodyMaxY - yTol))
                {
                    continue;
                }
                if (x >= rc.MinX - pad && x <= rc.MaxX + pad &&
                    z >= rc.MinZ - pad && z <= rc.MaxZ + pad)
                {
                    float dL = x - (rc.MinX - pad);
                    float dR = (rc.MaxX + pad) - x;
                    float dD = z - (rc.MinZ - pad);
                    float dU = (rc.MaxZ + pad) - z;
                    float best = dL;
                    int side = 0;
                    if (dR < best) { best = dR; side = 1; }
                    if (dD < best) { best = dD; side = 2; }
                    if (dU < best) { side = 3; }
                    switch (side)
                    {
                        case 0: outX = rc.MinX - pad - 0.06f; pushNormal = new Vector2(-1f, 0f); break;
                        case 1: outX = rc.MaxX + pad + 0.06f; pushNormal = new Vector2(1f, 0f); break;
                        case 2: outZ = rc.MinZ - pad - 0.06f; pushNormal = new Vector2(0f, -1f); break;
                        default: outZ = rc.MaxZ + pad + 0.06f; pushNormal = new Vector2(0f, 1f); break;
                    }
                    return true;
                }
            }

            ref readonly var bm = ref _buildings[buildingId];
            float cxB = 0.5f * (bm.BoundsMin.X + bm.BoundsMax.X);
            float czB = 0.5f * (bm.BoundsMin.Z + bm.BoundsMax.Z);
            Vector2 fb = new(x - cxB, z - czB);
            pushNormal = fb.LengthSquared() > 1e-6f ? Vector2.Normalize(fb) : Vector2.UnitX;
            outX = x + pushNormal.X * MathF.Max(0.25f, clearPad);
            outZ = z + pushNormal.Y * MathF.Max(0.25f, clearPad);
            return true;
        }

        private InteriorTri2D[] GetOrBuildBuildingInteriorTris(ushort buildingId)
        {
            var cache = Volatile.Read(ref _buildingInteriorTris)!;
            var existing = Volatile.Read(ref cache[buildingId]);
            if (existing is not null)
            {
                return existing;
            }

            ref readonly var b = ref _buildings[buildingId];
            InteriorTri2D[] built = Array.Empty<InteriorTri2D>();
            if (TryGetTileGeometry(b.Tx, b.Tz, out var tile) && tile is not null && b.LocalSlot < tile.Buildings.Length)
            {
                ref readonly var bh = ref tile.Buildings[b.LocalSlot];
                var list = new List<InteriorTri2D>(32);
                var verts = tile.Vertices;
                var indices = tile.Indices;
                var slices = tile.Slices;
                bool hasUpperStanding = b.ZoneCount > 1;
                for (int z = 0; z < bh.ZoneCount; z++)
                {
                    ref readonly var zm = ref _zones[b.FirstZoneIndex + z];
                    if (!IsBuildingInteriorFillZone(in b, in zm, hasUpperStanding))
                    {
                        continue;
                    }
                    bool isRoof = zm.Kind == CgaZoneKind.RoofSegment;
                    ref readonly var sl = ref slices[bh.FirstZoneSliceIndex + z];
                    int triCount = sl.ColIndexCount / 3;
                    for (int t = 0; t < triCount; t++)
                    {
                        int i0 = indices[sl.ColIndexOffset + t * 3];
                        int i1 = indices[sl.ColIndexOffset + t * 3 + 1];
                        int i2 = indices[sl.ColIndexOffset + t * 3 + 2];
                        Vector3 p0 = tile.DecodePosition(in bh, in verts[sl.ColVertOffset + i0]);
                        Vector3 p1 = tile.DecodePosition(in bh, in verts[sl.ColVertOffset + i1]);
                        Vector3 p2 = tile.DecodePosition(in bh, in verts[sl.ColVertOffset + i2]);
                        float minX = MathF.Min(p0.X, MathF.Min(p1.X, p2.X));
                        float maxX = MathF.Max(p0.X, MathF.Max(p1.X, p2.X));
                        float minY = MathF.Min(p0.Y, MathF.Min(p1.Y, p2.Y));
                        float maxY = MathF.Max(p0.Y, MathF.Max(p1.Y, p2.Y));
                        float minZ = MathF.Min(p0.Z, MathF.Min(p1.Z, p2.Z));
                        float maxZ = MathF.Max(p0.Z, MathF.Max(p1.Z, p2.Z));
                        list.Add(new InteriorTri2D(p0.X, p0.Z, p1.X, p1.Z, p2.X, p2.Z, minX, maxX, minZ, maxZ, minY, maxY, isRoof));
                    }
                }
                if (list.Count > 0)
                {
                    built = list.ToArray();
                }
            }

            Volatile.Write(ref cache[buildingId], built);
            return built;
        }

        private BuildingFootprint2D GetOrBuildBuildingFootprint(ushort buildingId)
        {
            var cache = Volatile.Read(ref _buildingFootprints)!;
            var existing = Volatile.Read(ref cache[buildingId]);
            if (existing is not null)
            {
                return existing;
            }

            var topo = GetConstructiveTopology(buildingId);
            var segRefs = topo.SegRefs;
            ref readonly var bMeta = ref _buildings[buildingId];
            bool deferPlinth = ShouldDeferPlinthToWalls(in bMeta);
            var list = new List<FootprintEdge2D>(Math.Min(segRefs.Length, 16));
            if (segRefs.Length > 0)
            {
                // Merge stacked floor tiers that share 2 cm quantized directed outer endpoints and contiguous/overlapping Y bands,
                // while preserving separate Y bands for stepped/overhanging tiers or vertical gaps.
                var seenByKey = new Dictionary<(int, int, int, int), List<int>>(segRefs.Length);
                for (int i = 0; i < segRefs.Length; i++)
                {
                    ref readonly var sr = ref segRefs[i];
                    if ((sr.Flags & ConstructiveStructuralFlags.IsExterior) == 0)
                    {
                        continue;
                    }
                    ref readonly var srZone = ref _zones[bMeta.FirstZoneIndex + sr.ZoneIndex];
                    if (srZone.IsElevatedSpan || srZone.IsOverpassDeck)
                    {
                        continue;
                    }
                    ref readonly var prof = ref _constructiveProfiles[sr.ProfileIdx];
                    float dx = prof.OutBx - prof.OutAx;
                    float dz = prof.OutBz - prof.OutAz;
                    float lenSq = dx * dx + dz * dz;
                    if (lenSq < 1e-4f)
                    {
                        continue;
                    }
                    var key = (
                        (int)MathF.Round(prof.OutAx * 50f),
                        (int)MathF.Round(prof.OutAz * 50f),
                        (int)MathF.Round(prof.OutBx * 50f),
                        (int)MathF.Round(prof.OutBz * 50f));
                    if (!seenByKey.TryGetValue(key, out var idxList))
                    {
                        idxList = new List<int>(2);
                        seenByKey[key] = idxList;
                    }

                    bool merged = false;
                    for (int li = 0; li < idxList.Count; li++)
                    {
                        int existingIdx = idxList[li];
                        var ex = list[existingIdx];
                        if (sr.YBot <= ex.YMax + 0.05f && sr.YTop >= ex.YMin - 0.05f)
                        {
                            list[existingIdx] = ex with
                            {
                                YMin = MathF.Min(ex.YMin, sr.YBot),
                                YMax = MathF.Max(ex.YMax, sr.YTop),
                            };
                            merged = true;
                            break;
                        }
                    }
                    if (!merged)
                    {
                        var seg = ConstructiveGeometryKernel.BuildWallBaySegment((byte)(i & 0xFF), in prof, sr.YBot, sr.YTop);
                        idxList.Add(list.Count);
                        list.Add(new FootprintEdge2D(
                            prof.OutAx, prof.OutAz, prof.OutBx, prof.OutBz,
                            seg.N_Out.X, seg.N_Out.Z,
                            sr.YBot, sr.YTop,
                            ClusterA: 0, ClusterB: 0));
                    }
                }
            }

            // Cluster endpoints within 0.12m and verify directed cycle balance (outDeg == inDeg at every vertex)
            bool isClosed = false;
            int clusterCount = 0;
            FootprintEdge2D[] edges;
            if (list.Count >= 3)
            {
                var cx = new List<float>(list.Count);
                var cz = new List<float>(list.Count);
                var netDeg = new List<int>(list.Count);
                var edgeStartCluster = new int[list.Count];
                var edgeEndCluster = new int[list.Count];

                int FindOrAdd(float vx, float vz)
                {
                    for (int k = 0; k < cx.Count; k++)
                    {
                        float ddx = vx - cx[k];
                        float ddz = vz - cz[k];
                        if (ddx * ddx + ddz * ddz <= 0.12f * 0.12f)
                        {
                            return k;
                        }
                    }
                    cx.Add(vx);
                    cz.Add(vz);
                    netDeg.Add(0);
                    return cx.Count - 1;
                }

                for (int i = 0; i < list.Count; i++)
                {
                    int a = FindOrAdd(list[i].Ax, list[i].Az);
                    int b = FindOrAdd(list[i].Bx, list[i].Bz);
                    edgeStartCluster[i] = a;
                    edgeEndCluster[i] = b;
                    if (a != b)
                    {
                        netDeg[a]++;
                        netDeg[b]--;
                    }
                }

                clusterCount = cx.Count;
                isClosed = true;
                for (int k = 0; k < netDeg.Count; k++)
                {
                    if (netDeg[k] != 0)
                    {
                        isClosed = false;
                        break;
                    }
                }

                edges = new FootprintEdge2D[list.Count];
                if (isClosed)
                {
                    // Snap endpoints to cluster representatives so scanlines can never slip through <=12cm seams
                    for (int i = 0; i < list.Count; i++)
                    {
                        int a = edgeStartCluster[i];
                        int b = edgeEndCluster[i];
                        var src = list[i];
                        edges[i] = src with
                        {
                            Ax = cx[a],
                            Az = cz[a],
                            Bx = cx[b],
                            Bz = cz[b],
                            ClusterA = (ushort)a,
                            ClusterB = (ushort)b,
                        };
                    }
                }
                else
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        edges[i] = list[i] with
                        {
                            ClusterA = (ushort)edgeStartCluster[i],
                            ClusterB = (ushort)edgeEndCluster[i],
                        };
                    }
                }
            }
            else
            {
                edges = list.Count > 0 ? list.ToArray() : Array.Empty<FootprintEdge2D>();
            }

            bool isOpenSpanRail = IsOpenSpanRailStructure(bMeta.Name);
            var zones = GetZonesForBuilding(buildingId);
            var cores = new List<Rect2D>(2);
            var slabs = !isClosed ? new List<Rect2D>(4) : null;
            if (!isOpenSpanRail)
            {
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    ref readonly var zm = ref zones[zi];
                    if (zm.IsElevatedSpan || zm.IsOverpassDeck)
                    {
                        continue;
                    }
                    if (zm.Kind == CgaZoneKind.InteriorCore)
                    {
                        cores.Add(new Rect2D(zm.BoundsMin.X, zm.BoundsMax.X, zm.BoundsMin.Z, zm.BoundsMax.Z, zm.BoundsMin.Y, zm.BoundsMax.Y));
                    }
                    else if (slabs is not null &&
                             (zm.Kind == CgaZoneKind.FloorSlab || (zm.Kind == CgaZoneKind.Plinth && !deferPlinth)))
                    {
                        slabs.Add(new Rect2D(zm.BoundsMin.X, zm.BoundsMax.X, zm.BoundsMin.Z, zm.BoundsMax.Z, zm.BoundsMin.Y, zm.BoundsMax.Y));
                    }
                }
            }
            Rect2D[] coreRects = cores.Count > 0 ? cores.ToArray() : Array.Empty<Rect2D>();
            Rect2D[] fallbackRects = Array.Empty<Rect2D>();
            if (!isClosed && !isOpenSpanRail)
            {
                if (coreRects.Length > 0)
                {
                    fallbackRects = coreRects;
                }
                else if (slabs is { Count: > 0 })
                {
                    fallbackRects = slabs.ToArray();
                }
                else
                {
                    fallbackRects = new[] { new Rect2D(bMeta.BoundsMin.X, bMeta.BoundsMax.X, bMeta.BoundsMin.Z, bMeta.BoundsMax.Z, bMeta.GroundY, bMeta.RoofY) };
                }
            }

            var built = new BuildingFootprint2D(edges, isClosed, clusterCount, coreRects, fallbackRects);
            Volatile.Write(ref cache[buildingId], built);
            return built;
        }

        private static bool AreEdgesClosed(
            ReadOnlySpan<FootprintEdge2D> edges,
            int clusterCount,
            float bodyMinY,
            float bodyMaxY,
            float yTol)
        {
            if (clusterCount <= 0 || edges.Length < 3)
            {
                return false;
            }
            int[]? rented = clusterCount > 128 ? new int[clusterCount] : null;
            Span<int> netDeg = rented is not null ? rented.AsSpan() : stackalloc int[clusterCount];
            netDeg.Clear();
            int count = 0;
            for (int i = 0; i < edges.Length; i++)
            {
                ref readonly var e = ref edges[i];
                if (e.YMax <= bodyMinY + yTol || e.YMin >= bodyMaxY - yTol)
                {
                    continue;
                }
                count++;
                if (e.ClusterA != e.ClusterB)
                {
                    netDeg[e.ClusterA]++;
                    netDeg[e.ClusterB]--;
                }
            }
            if (count < 3)
            {
                return false;
            }
            for (int k = 0; k < clusterCount; k++)
            {
                if (netDeg[k] != 0)
                {
                    return false;
                }
            }
            return true;
        }

        private static bool IsPointInsidePolygonWinding(
            ReadOnlySpan<FootprintEdge2D> edges,
            float px,
            float pz,
            float bodyMinY = float.NegativeInfinity,
            float bodyMaxY = float.PositiveInfinity,
            bool filterByY = false,
            float yTol = 0.15f)
        {
            int winding = 0;
            for (int i = 0; i < edges.Length; i++)
            {
                ref readonly var e = ref edges[i];
                if (filterByY && (e.YMax <= bodyMinY + yTol || e.YMin >= bodyMaxY - yTol))
                {
                    continue;
                }
                if (e.Az <= pz)
                {
                    if (e.Bz > pz)
                    {
                        float cross = (e.Bx - e.Ax) * (pz - e.Az) - (px - e.Ax) * (e.Bz - e.Az);
                        if (cross > 0f) winding++;
                    }
                }
                else
                {
                    if (e.Bz <= pz)
                    {
                        float cross = (e.Bx - e.Ax) * (pz - e.Az) - (px - e.Ax) * (e.Bz - e.Az);
                        if (cross < 0f) winding--;
                    }
                }
            }
            return winding != 0;
        }

        private static float MinDistSqToEdges(
            ReadOnlySpan<FootprintEdge2D> edges,
            float px,
            float pz,
            float bodyMinY = float.NegativeInfinity,
            float bodyMaxY = float.PositiveInfinity,
            bool filterByY = false,
            float yTol = 0.15f)
        {
            float best = float.PositiveInfinity;
            for (int i = 0; i < edges.Length; i++)
            {
                ref readonly var e = ref edges[i];
                if (filterByY && (e.YMax <= bodyMinY + yTol || e.YMin >= bodyMaxY - yTol))
                {
                    continue;
                }
                float dx = e.Bx - e.Ax;
                float dz = e.Bz - e.Az;
                float lenSq = dx * dx + dz * dz;
                float dSq;
                if (lenSq < 1e-8f)
                {
                    float ex = px - e.Ax;
                    float ez = pz - e.Az;
                    dSq = ex * ex + ez * ez;
                }
                else
                {
                    float t = Math.Clamp(((px - e.Ax) * dx + (pz - e.Az) * dz) / lenSq, 0f, 1f);
                    float rx = px - (e.Ax + t * dx);
                    float rz = pz - (e.Az + t * dz);
                    dSq = rx * rx + rz * rz;
                }
                if (dSq < best)
                {
                    best = dSq;
                }
            }
            return best;
        }

        public float GetSegmentTerrainMaxY(in WallBaySegment seg, TerrainField? terrain = null)
        {
            float spanU = seg.UMax - seg.UMin;
            float maxT = float.NegativeInfinity;
            bool any = false;
            for (int i = 0; i < 5; i++)
            {
                float u = seg.UMin + spanU * (i * 0.25f);
                Vector3 wp = seg.LocalToWorld(u, 0f, 0f);
                if (TrySampleBaseDemY(wp.X, wp.Z, terrain, out float ty))
                {
                    if (!any || ty > maxT)
                    {
                        maxT = ty;
                    }
                    any = true;
                }
            }
            return any ? maxT : seg.YBot - 0.80f;
        }

        public float GetSegmentVisYBot(in WallBaySegment seg, TerrainField? terrain = null)
        {
            float spanU = seg.UMax - seg.UMin;
            float maxT = float.NegativeInfinity;
            bool any = false;
            for (int i = 0; i < 5; i++)
            {
                float u = seg.UMin + spanU * (i * 0.25f);
                Vector3 wp = seg.LocalToWorld(u, 0f, 0f);
                if (TrySampleBaseDemY(wp.X, wp.Z, terrain, out float ty))
                {
                    if (!any || ty > maxT)
                    {
                        maxT = ty;
                    }
                    any = true;
                }
            }
            return any ? MathF.Max(seg.YBot, maxT + 0.75f) : seg.YBot;
        }

        private bool TrySampleBaseDemY(float wx, float wz, TerrainField? terrain, out float y)
        {
            if (terrain is not null)
            {
                y = terrain.SampleBaseHeight(wx, wz);
                return true;
            }
            var ground = Volatile.Read(ref _groundCatalog);
            if (ground is not null && ground.PopulatedTileCount > 0)
            {
                if (ground.TrySampleGroundHighest(wx, wz, out y, out _, minNormalY: 0.25f))
                {
                    return true;
                }
            }
            if (!TryEnsureBaseDem() || _baseDem is null || _baseDemGridRes <= 1 || _baseDemSizeM <= 1f)
            {
                y = 0f;
                return false;
            }
            float half = _baseDemSizeM * 0.5f;
            float step = _baseDemSizeM / (_baseDemGridRes - 1);
            float fx = Math.Clamp((wx + half) / step, 0f, _baseDemGridRes - 1.0001f);
            float fz = Math.Clamp((wz + half) / step, 0f, _baseDemGridRes - 1.0001f);
            int x0 = (int)MathF.Floor(fx);
            int z0 = (int)MathF.Floor(fz);
            int x1 = Math.Min(x0 + 1, _baseDemGridRes - 1);
            int z1 = Math.Min(z0 + 1, _baseDemGridRes - 1);
            float tx = fx - x0;
            float tz = fz - z0;
            float h00 = _baseDemMinY + _baseDem[z0 * _baseDemGridRes + x0] * _baseDemScale;
            float h10 = _baseDemMinY + _baseDem[z0 * _baseDemGridRes + x1] * _baseDemScale;
            float h01 = _baseDemMinY + _baseDem[z1 * _baseDemGridRes + x0] * _baseDemScale;
            float h11 = _baseDemMinY + _baseDem[z1 * _baseDemGridRes + x1] * _baseDemScale;
            y = (h00 * (1f - tx) + h10 * tx) * (1f - tz) + (h01 * (1f - tx) + h11 * tx) * tz;
            return true;
        }

        public bool HasLoadedBaseDem => Volatile.Read(ref _baseDemLoadAttempted) && _baseDem is not null;

        public bool SharesBaseDemWith(ushort[]? baseDem) =>
            baseDem is not null && ReferenceEquals(Volatile.Read(ref _baseDem), baseDem);

        internal void AttachGroundCatalog(SionGroundCatalog? ground)
        {
            if (ground is not null && ground.PopulatedTileCount > 0)
            {
                Volatile.Write(ref _groundCatalog, ground);
            }
        }

        internal bool AttachSharedBaseDem(ushort[] baseDem, int gridRes, float sizeMeters, float minY, float scale)
        {
            if (baseDem is null || gridRes <= 1 || sizeMeters <= 1f || baseDem.Length != gridRes * gridRes)
            {
                return false;
            }
            lock (_baseDemLock)
            {
                if (_baseDem is not null)
                {
                    Volatile.Write(ref _baseDemLoadAttempted, true);
                    return true;
                }
                _baseDemGridRes = gridRes;
                _baseDemSizeM = sizeMeters;
                _baseDemMinY = minY;
                _baseDemScale = scale;
                Volatile.Write(ref _baseDem, baseDem);
                Volatile.Write(ref _baseDemLoadAttempted, true);
                return true;
            }
        }

        private bool TryEnsureBaseDem()
        {
            if (Volatile.Read(ref _baseDemLoadAttempted))
            {
                return _baseDem is not null;
            }
            lock (_baseDemLock)
            {
                if (Volatile.Read(ref _baseDemLoadAttempted))
                {
                    return _baseDem is not null;
                }
                try
                {
                    if (string.IsNullOrWhiteSpace(_sionDirectory))
                    {
                        return false;
                    }
                    string metaPath = Path.Combine(_sionDirectory, "metadata.json");
                    string hmFile = "heightmap_05m.u16z";
                    float sizeM = TileGrid * TileSizeMeters;
                    int expectedRes = 0;
                    if (File.Exists(metaPath))
                    {
                        using var stream = File.OpenRead(metaPath);
                        using var doc = JsonDocument.Parse(stream);
                        var r = doc.RootElement;
                        if (r.TryGetProperty("heightmapFile", out var hf) && !string.IsNullOrWhiteSpace(hf.GetString()))
                        {
                            hmFile = hf.GetString()!;
                        }
                        if (r.TryGetProperty("sizeMeters", out var sm))
                        {
                            sizeM = sm.GetSingle();
                        }
                        if (r.TryGetProperty("gridRes", out var gr))
                        {
                            expectedRes = gr.GetInt32();
                        }
                    }
                    string hmPath = Path.Combine(_sionDirectory, hmFile);
                    if (!File.Exists(hmPath))
                    {
                        return false;
                    }
                    byte[] fileBytes = File.ReadAllBytes(hmPath);
                    if (fileBytes.Length < 24)
                    {
                        return false;
                    }
                    ReadOnlySpan<byte> hdr = fileBytes.AsSpan(0, 24);
                    if (hdr[0] != (byte)'R' || hdr[1] != (byte)'D' || hdr[2] != (byte)'H' || hdr[3] != (byte)'M')
                    {
                        return false;
                    }
                    uint ver = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(4, 4));
                    int gridRes = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(8, 4)));
                    if (ver != 2 || gridRes <= 1 || (expectedRes > 0 && gridRes != expectedRes))
                    {
                        return false;
                    }
                    float minY = BinaryPrimitives.ReadSingleLittleEndian(hdr.Slice(12, 4));
                    float scale = BinaryPrimitives.ReadSingleLittleEndian(hdr.Slice(16, 4));
                    int rawByteCount = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(20, 4)));
                    int expectedSamples = gridRes * gridRes;
                    if (rawByteCount != expectedSamples * 2)
                    {
                        return false;
                    }
                    byte[] raw = new byte[rawByteCount];
                    using (var ms = new MemoryStream(fileBytes, 24, fileBytes.Length - 24, writable: false))
                    using (var z = new ZLibStream(ms, CompressionMode.Decompress))
                    {
                        ReadExact(z, raw, hmPath);
                    }
                    var heights = new ushort[expectedSamples];
                    ReadOnlySpan<byte> span = raw;
                    for (int r = 0; r < gridRes; r++)
                    {
                        int rowStart = r * gridRes;
                        ushort pred = r > 0 ? heights[(r - 1) * gridRes] : (ushort)0;
                        for (int c = 0; c < gridRes; c++)
                        {
                            int idx = rowStart + c;
                            ushort zz = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(idx * 2, 2));
                            short d = unchecked((short)((zz >> 1) ^ -(zz & 1)));
                            ushort val = unchecked((ushort)(pred + d));
                            heights[idx] = val;
                            pred = val;
                        }
                    }
                    _baseDemGridRes = gridRes;
                    _baseDemSizeM = sizeM;
                    _baseDemMinY = minY;
                    _baseDemScale = scale;
                    _baseDem = heights;
                    return true;
                }
                catch
                {
                    return false;
                }
                finally
                {
                    Volatile.Write(ref _baseDemLoadAttempted, true);
                }
            }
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
            if (version != ExpectedRcgbVersion)
            {
                throw new InvalidDataException($"Unsupported RCGB version {version} (expected {ExpectedRcgbVersion}) in '{sourceName}'.");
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
                if (zoneCount > 64)
                {
                    throw new InvalidDataException($"RCGB building {bid} invalid zoneCount={zoneCount} (must be 0..64) in '{sourceName}'.");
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
                ushort packedRoofRgb555 = BinaryPrimitives.ReadUInt16LittleEndian(bSpan.Slice(off + 62, 2));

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
                    bmin, bmax, groundY, roofY, groundAnchoredMask, name, packedRoofRgb555);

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

            // Parse RCGB v2 Constructive Grammar section (after tileHashBlob)
            int cOff = strTableOffset + 4 + strBytesLen;
            if (cOff + 4 > body.Length)
            {
                throw new InvalidDataException($"RCGB v2 truncated before tileHashCount in '{sourceName}'.");
            }
            uint tileHashCount = BinaryPrimitives.ReadUInt32LittleEndian(bSpan.Slice(cOff, 4));
            cOff += 4;
            long tileHashBytes = (long)tileHashCount * 32L;
            if (tileHashBytes < 0 || cOff + tileHashBytes + 16L > body.Length)
            {
                throw new InvalidDataException($"RCGB v2 truncated in tileHashBlob/grammar header in '{sourceName}'.");
            }
            cOff += (int)tileHashBytes;

            uint profileCountU = BinaryPrimitives.ReadUInt32LittleEndian(bSpan.Slice(cOff, 4));
            cOff += 4;
            if (profileCountU > 1_000_000u || cOff + (long)profileCountU * 34L > body.Length)
            {
                throw new InvalidDataException($"RCGB v2 invalid profileCount={profileCountU} in '{sourceName}'.");
            }
            var profiles = new ConstructiveWallProfile[profileCountU];
            for (int i = 0; i < profiles.Length; i++)
            {
                float outAx = BinaryPrimitives.ReadSingleLittleEndian(bSpan.Slice(cOff + 0, 4));
                float outAz = BinaryPrimitives.ReadSingleLittleEndian(bSpan.Slice(cOff + 4, 4));
                float outBx = BinaryPrimitives.ReadSingleLittleEndian(bSpan.Slice(cOff + 8, 4));
                float outBz = BinaryPrimitives.ReadSingleLittleEndian(bSpan.Slice(cOff + 12, 4));
                float uMinInD = BinaryPrimitives.ReadSingleLittleEndian(bSpan.Slice(cOff + 16, 4));
                float uMaxInD = BinaryPrimitives.ReadSingleLittleEndian(bSpan.Slice(cOff + 20, 4));
                float wallThick = BinaryPrimitives.ReadSingleLittleEndian(bSpan.Slice(cOff + 24, 4));
                ushort cornerMinId = BinaryPrimitives.ReadUInt16LittleEndian(bSpan.Slice(cOff + 28, 2));
                ushort cornerMaxId = BinaryPrimitives.ReadUInt16LittleEndian(bSpan.Slice(cOff + 30, 2));
                byte procWinCols = bSpan[cOff + 32];
                var sFlags = (ConstructiveStructuralFlags)bSpan[cOff + 33];
                cOff += 34;

                float dx = outBx - outAx;
                float dz = outBz - outAz;
                if (!float.IsFinite(outAx) || !float.IsFinite(outAz) ||
                    !float.IsFinite(outBx) || !float.IsFinite(outBz) ||
                    !float.IsFinite(uMinInD) || !float.IsFinite(uMaxInD) ||
                    !float.IsFinite(wallThick) || wallThick < 0.15f ||
                    dx * dx + dz * dz < 1e-6f)
                {
                    throw new InvalidDataException($"RCGB v2 invalid wall profile {i} (thick={wallThick}) in '{sourceName}'.");
                }
                profiles[i] = new ConstructiveWallProfile(
                    outAx, outAz, outBx, outBz, uMinInD, uMaxInD, wallThick,
                    cornerMinId, cornerMaxId, procWinCols, sFlags);
            }

            if (cOff + 4 > body.Length)
            {
                throw new InvalidDataException($"RCGB v2 truncated before segRefCount in '{sourceName}'.");
            }
            uint segRefCountU = BinaryPrimitives.ReadUInt32LittleEndian(bSpan.Slice(cOff, 4));
            cOff += 4;
            if (segRefCountU > 2_000_000u || cOff + (long)segRefCountU * 18L > body.Length)
            {
                throw new InvalidDataException($"RCGB v2 invalid segRefCount={segRefCountU} in '{sourceName}'.");
            }
            var segRefsByBldg = new List<ConstructiveZoneSegRef>?[bldgCount];
            for (int i = 0; i < (int)segRefCountU; i++)
            {
                ushort bid = BinaryPrimitives.ReadUInt16LittleEndian(bSpan.Slice(cOff + 0, 2));
                byte zIdx = bSpan[cOff + 2];
                byte sIdx = bSpan[cOff + 3];
                uint profIdx = BinaryPrimitives.ReadUInt32LittleEndian(bSpan.Slice(cOff + 4, 4));
                byte winOvrIdx = bSpan[cOff + 8];
                var sFlags = (ConstructiveStructuralFlags)bSpan[cOff + 9];
                float yBot = BinaryPrimitives.ReadSingleLittleEndian(bSpan.Slice(cOff + 10, 4));
                float yTop = BinaryPrimitives.ReadSingleLittleEndian(bSpan.Slice(cOff + 14, 4));
                cOff += 18;

                if (bid >= bldgCount || zIdx >= buildings[bid].ZoneCount || profIdx >= (uint)profiles.Length ||
                    !float.IsFinite(yBot) || !float.IsFinite(yTop) || yTop <= yBot)
                {
                    throw new InvalidDataException($"RCGB v2 invalid segRef {i} (bid={bid}, z={zIdx}, prof={profIdx}) in '{sourceName}'.");
                }
                segRefsByBldg[bid] ??= new List<ConstructiveZoneSegRef>(8);
                segRefsByBldg[bid]!.Add(new ConstructiveZoneSegRef(bid, zIdx, sIdx, (int)profIdx, winOvrIdx, sFlags, yBot, yTop));
            }

            if (cOff + 4 > body.Length)
            {
                throw new InvalidDataException($"RCGB v2 truncated before winOverrideCount in '{sourceName}'.");
            }
            uint winOvrCountU = BinaryPrimitives.ReadUInt32LittleEndian(bSpan.Slice(cOff, 4));
            cOff += 4;
            if (winOvrCountU > 500_000u || cOff + (long)winOvrCountU * 24L > body.Length)
            {
                throw new InvalidDataException($"RCGB v2 invalid winOverrideCount={winOvrCountU} in '{sourceName}'.");
            }
            var winOvrsByBldg = new List<ConstructiveWinOverride>?[bldgCount];
            for (int i = 0; i < (int)winOvrCountU; i++)
            {
                ushort bid = BinaryPrimitives.ReadUInt16LittleEndian(bSpan.Slice(cOff + 0, 2));
                byte zIdx = bSpan[cOff + 2];
                byte sIdx = bSpan[cOff + 3];
                byte winCnt = bSpan[cOff + 4];
                byte shutterMask = bSpan[cOff + 5];
                ushort wFlags = BinaryPrimitives.ReadUInt16LittleEndian(bSpan.Slice(cOff + 6, 2));
                float winW = BinaryPrimitives.ReadSingleLittleEndian(bSpan.Slice(cOff + 8, 4));
                float winH = BinaryPrimitives.ReadSingleLittleEndian(bSpan.Slice(cOff + 12, 4));
                float sillRelY = BinaryPrimitives.ReadSingleLittleEndian(bSpan.Slice(cOff + 16, 4));
                float lintelH = BinaryPrimitives.ReadSingleLittleEndian(bSpan.Slice(cOff + 20, 4));
                cOff += 24;

                if (bid >= bldgCount || zIdx >= buildings[bid].ZoneCount || winCnt == 0 ||
                    !float.IsFinite(winW) || !float.IsFinite(winH) ||
                    !float.IsFinite(sillRelY) || !float.IsFinite(lintelH) ||
                    winW <= 0.1f || winH <= 0.1f || sillRelY < 0f || lintelH <= 0f)
                {
                    throw new InvalidDataException($"RCGB v2 invalid winOverride {i} (bid={bid}) in '{sourceName}'.");
                }
                winOvrsByBldg[bid] ??= new List<ConstructiveWinOverride>(2);
                winOvrsByBldg[bid]!.Add(new ConstructiveWinOverride(bid, zIdx, sIdx, winCnt, shutterMask, wFlags, winW, winH, sillRelY, lintelH));
            }

            if (cOff + 4 > body.Length)
            {
                throw new InvalidDataException($"RCGB v2 truncated before slabCount in '{sourceName}'.");
            }
            uint slabCountU = BinaryPrimitives.ReadUInt32LittleEndian(bSpan.Slice(cOff, 4));
            cOff += 4;
            if (slabCountU > 500_000u || cOff + (long)slabCountU * 40L > body.Length)
            {
                throw new InvalidDataException($"RCGB v2 invalid slabCount={slabCountU} in '{sourceName}'.");
            }
            var slabsByBldg = new List<ConstructiveFloorSlabMeta>?[bldgCount];
            for (int i = 0; i < (int)slabCountU; i++)
            {
                ushort bid = BinaryPrimitives.ReadUInt16LittleEndian(bSpan.Slice(cOff + 0, 2));
                byte zIdx = bSpan[cOff + 2];
                byte qCnt = bSpan[cOff + 3];
                float thickM = BinaryPrimitives.ReadSingleLittleEndian(bSpan.Slice(cOff + 4, 4));
                ulong q0 = BinaryPrimitives.ReadUInt64LittleEndian(bSpan.Slice(cOff + 8, 8));
                ulong q1 = BinaryPrimitives.ReadUInt64LittleEndian(bSpan.Slice(cOff + 16, 8));
                ulong q2 = BinaryPrimitives.ReadUInt64LittleEndian(bSpan.Slice(cOff + 24, 8));
                ulong q3 = BinaryPrimitives.ReadUInt64LittleEndian(bSpan.Slice(cOff + 32, 8));
                cOff += 40;

                if (bid >= bldgCount || zIdx >= buildings[bid].ZoneCount ||
                    qCnt < 1 || qCnt > 4 ||
                    !float.IsFinite(thickM) || thickM < 0.05f)
                {
                    throw new InvalidDataException($"RCGB v2 invalid floorSlab {i} (bid={bid}, qCnt={qCnt}, thick={thickM}) in '{sourceName}'.");
                }
                slabsByBldg[bid] ??= new List<ConstructiveFloorSlabMeta>(2);
                slabsByBldg[bid]!.Add(new ConstructiveFloorSlabMeta(bid, zIdx, qCnt, thickM, q0, q1, q2, q3));
            }

            if (cOff != body.Length)
            {
                throw new InvalidDataException($"RCGB v2 body trailing bytes ({cOff} != {body.Length}) in '{sourceName}'.");
            }

            var topologies = new ConstructiveBuildingTopology[bldgCount];
            for (int bid = 0; bid < bldgCount; bid++)
            {
                var sList = segRefsByBldg[bid];
                var wList = winOvrsByBldg[bid];
                var slList = slabsByBldg[bid];
                if (sList is null && wList is null && slList is null)
                {
                    topologies[bid] = ConstructiveBuildingTopology.Empty;
                    continue;
                }
                var segArr = sList is null ? Array.Empty<ConstructiveZoneSegRef>() : sList.ToArray();
                var winArr = wList is null ? Array.Empty<ConstructiveWinOverride>() : wList.ToArray();
                var slabArr = slList is null ? Array.Empty<ConstructiveFloorSlabMeta>() : slList.ToArray();
                var quoins = BuildCornerQuoinNodes((ushort)bid, segArr, profiles);
                topologies[bid] = new ConstructiveBuildingTopology((ushort)bid, segArr, winArr, slabArr, quoins);
            }

            return new SionCityCatalog(sionDirectory, fingerprint, buildings, zones, tileArrays, profiles, topologies);
        }

        private static CornerQuoinNode[] BuildCornerQuoinNodes(
            ushort buildingId,
            ConstructiveZoneSegRef[] segRefs,
            ConstructiveWallProfile[] profiles)
        {
            if (segRefs.Length < 2)
            {
                return Array.Empty<CornerQuoinNode>();
            }

            List<CornerQuoinNode>? nodes = null;
            for (int i = 0; i < segRefs.Length; i++)
            {
                ref readonly var srA = ref segRefs[i];
                ref readonly var prA = ref profiles[srA.ProfileIdx];
                var segA = ConstructiveGeometryKernel.BuildWallBaySegment(srA.SegIndex, in prA, srA.YBot, srA.YTop);

                for (int endA = 0; endA < 2; endA++)
                {
                    ushort cidA = endA == 0 ? prA.CornerMinVertexId : prA.CornerMaxVertexId;
                    if (cidA >= ConstructiveKitCatalog.CornerVertexUnmappedIntact)
                    {
                        continue;
                    }

                    for (int j = i + 1; j < segRefs.Length; j++)
                    {
                        ref readonly var srB = ref segRefs[j];
                        ref readonly var prB = ref profiles[srB.ProfileIdx];
                        int endB = -1;
                        if (prB.CornerMinVertexId == cidA) endB = 0;
                        else if (prB.CornerMaxVertexId == cidA) endB = 1;
                        if (endB < 0)
                        {
                            continue;
                        }

                        float yBot = MathF.Max(srA.YBot, srB.YBot);
                        float yTop = MathF.Min(srA.YTop, srB.YTop);
                        if (yTop - yBot < 0.25f)
                        {
                            continue;
                        }

                        var segB = ConstructiveGeometryKernel.BuildWallBaySegment(srB.SegIndex, in prB, srB.YBot, srB.YTop);
                        // Require an architectural corner angle (not a collinear splice)
                        if (MathF.Abs(Vector3.Dot(segA.N_Out, segB.N_Out)) >= 0.92f)
                        {
                            continue;
                        }

                        nodes ??= new List<CornerQuoinNode>(16);
                        if (nodes.Count >= ConstructiveKitCatalog.MaxCornerQuoinsPerBuilding)
                        {
                            break;
                        }

                        Vector3 cornerPt = endA == 0
                            ? new Vector3(prA.OutAx, 0f, prA.OutAz)
                            : new Vector3(prA.OutBx, 0f, prA.OutBz);
                        Vector3 wingADir = endA == 0 ? segA.T_U : -segA.T_U;
                        Vector3 wingBDir = endB == 0 ? segB.T_U : -segB.T_U;

                        nodes.Add(new CornerQuoinNode(
                            BuildingId: buildingId,
                            CornerVertexId: cidA,
                            QuoinIndex: (ushort)nodes.Count,
                            ZoneA: srA.ZoneIndex,
                            SegA: srA.SegIndex,
                            AIsMaxEnd: endA == 1,
                            ZoneB: srB.ZoneIndex,
                            SegB: srB.SegIndex,
                            BIsMaxEnd: endB == 1,
                            CornerOuterXz: cornerPt,
                            WingADir: wingADir,
                            WingAOut: segA.N_Out,
                            WingBDir: wingBDir,
                            WingBOut: segB.N_Out,
                            YBot: yBot,
                            YTop: yTop,
                            WingAThickM: prA.WallThickM,
                            WingBThickM: prB.WallThickM));
                    }
                }
            }

            return nodes is null ? Array.Empty<CornerQuoinNode>() : nodes.ToArray();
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
                Array.Empty<int>(),
                Array.Empty<sbyte>(),
                Array.Empty<sbyte>(),
                Array.Empty<sbyte>(),
                Array.Empty<sbyte>(),
                Array.Empty<ushort>(),
                Array.Empty<ushort>(),
                Array.Empty<ushort[]>(),
                Array.Empty<ushort[]>());

            public FortressWallZoneData(
                WallBaySegment[] segments,
                int[] profileIndices,
                sbyte[] renderTriSegIndex,
                sbyte[] colTriSegIndex,
                sbyte[] segCornerNeighborMin,
                sbyte[] segCornerNeighborMax,
                ushort[] quoinIndexMin,
                ushort[] quoinIndexMax,
                ushort[][]? quoinIndicesMin = null,
                ushort[][]? quoinIndicesMax = null)
            {
                Segments = segments;
                ProfileIndices = profileIndices;
                RenderTriSegIndex = renderTriSegIndex;
                ColTriSegIndex = colTriSegIndex;
                SegCornerNeighborMin = segCornerNeighborMin;
                SegCornerNeighborMax = segCornerNeighborMax;
                QuoinIndexMin = quoinIndexMin;
                QuoinIndexMax = quoinIndexMax;
                QuoinIndicesMin = quoinIndicesMin ?? BuildSingleSlotFallback(quoinIndexMin);
                QuoinIndicesMax = quoinIndicesMax ?? BuildSingleSlotFallback(quoinIndexMax);
            }

            private static ushort[][] BuildSingleSlotFallback(ushort[] arr)
            {
                var res = new ushort[arr.Length][];
                for (int i = 0; i < arr.Length; i++)
                {
                    res[i] = arr[i] == ConstructiveKitCatalog.QuoinIndexNone ? Array.Empty<ushort>() : new[] { arr[i] };
                }
                return res;
            }

            public WallBaySegment[] Segments { get; }
            public int[] ProfileIndices { get; }
            public sbyte[] RenderTriSegIndex { get; }
            public sbyte[] ColTriSegIndex { get; }
            /// <summary>
            /// Per-segment neighbor meeting the UMin seam: &gt;= 0 paired same-zone segment index, -1 adjacent/unmapped intact wall, -2 freestanding open end.
            /// </summary>
            public sbyte[] SegCornerNeighborMin { get; }
            /// <summary>
            /// Per-segment neighbor meeting the UMax seam: &gt;= 0 paired same-zone segment index, -1 adjacent/unmapped intact wall, -2 freestanding open end.
            /// </summary>
            public sbyte[] SegCornerNeighborMax { get; }
            /// <summary>Primary CornerQuoinNode index at UMin (0xFFFF = none).</summary>
            public ushort[] QuoinIndexMin { get; }
            /// <summary>Primary CornerQuoinNode index at UMax (0xFFFF = none).</summary>
            public ushort[] QuoinIndexMax { get; }
            /// <summary>All CornerQuoinNode indices meeting UMin (supports multi-wing T-junctions without overwriting).</summary>
            public ushort[][] QuoinIndicesMin { get; }
            /// <summary>All CornerQuoinNode indices meeting UMax (supports multi-wing T-junctions without overwriting).</summary>
            public ushort[][] QuoinIndicesMax { get; }

            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            public bool HasAnyActiveQuoinMin(int segIdx, ISionDestructionReadView destruction, ushort buildingId, float cellY0, float cellY1) =>
                HasAnyActiveQuoin(QuoinIndicesMin[segIdx], destruction, buildingId, cellY0, cellY1);

            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            public bool HasAnyActiveQuoinMax(int segIdx, ISionDestructionReadView destruction, ushort buildingId, float cellY0, float cellY1) =>
                HasAnyActiveQuoin(QuoinIndicesMax[segIdx], destruction, buildingId, cellY0, cellY1);

            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            private static bool HasAnyActiveQuoin(ushort[] quoins, ISionDestructionReadView destruction, ushort buildingId, float cellY0, float cellY1)
            {
                if (quoins.Length == 0) return false;
                short minQv = (short)MathF.Floor(cellY0 / ConstructiveGeometryKernel.CellHeightM);
                short maxQv = (short)MathF.Floor((cellY1 - 1e-4f) / ConstructiveGeometryKernel.CellHeightM);
                for (int i = 0; i < quoins.Length; i++)
                {
                    ushort qi = quoins[i];
                    for (short qv = minQv; qv <= maxQv; qv++)
                    {
                        if (destruction.HasCornerQuoinDecomposedAt(buildingId, qi, qv))
                        {
                            return true;
                        }
                    }
                }
                return false;
            }

            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            public bool AreAllQuoinPeersDecomposedMin(int segIdx, ISionDestructionReadView destruction, ushort buildingId, byte selfZoneIndex) =>
                AreAllQuoinPeersDecomposed(QuoinIndicesMin[segIdx], destruction, buildingId, selfZoneIndex, (byte)segIdx);

            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            public bool AreAllQuoinPeersDecomposedMax(int segIdx, ISionDestructionReadView destruction, ushort buildingId, byte selfZoneIndex) =>
                AreAllQuoinPeersDecomposed(QuoinIndicesMax[segIdx], destruction, buildingId, selfZoneIndex, (byte)segIdx);

            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            private static bool AreAllQuoinPeersDecomposed(ushort[] quoins, ISionDestructionReadView destruction, ushort buildingId, byte selfZoneIndex, byte selfSegIndex)
            {
                if (quoins.Length == 0) return false;
                for (int i = 0; i < quoins.Length; i++)
                {
                    if (!destruction.IsCornerQuoinPeerWingDecomposed(buildingId, quoins[i], selfZoneIndex, selfSegIndex))
                    {
                        return false;
                    }
                }
                return true;
            }

            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            public bool ShouldEmitMiterCapMin(int segIdx, ReadOnlySpan<bool> segHasDecomp, bool peerWingDecomposed = false)
            {
                if (peerWingDecomposed)
                {
                    return false;
                }
                sbyte nb = SegCornerNeighborMin[segIdx];
                return nb == -1 || (nb >= 0 && !segHasDecomp[nb]);
            }

            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            public bool ShouldEmitMiterCapMax(int segIdx, ReadOnlySpan<bool> segHasDecomp, bool peerWingDecomposed = false)
            {
                if (peerWingDecomposed)
                {
                    return false;
                }
                sbyte nb = SegCornerNeighborMax[segIdx];
                return nb == -1 || (nb >= 0 && !segHasDecomp[nb]);
            }
        }

        public ReadOnlySpan<WallBaySegment> GetFortressWallSegments(ushort buildingId, int zoneIndex) =>
            TryGetConstructiveZoneData(buildingId, zoneIndex, out var data) ? data.Segments : ReadOnlySpan<WallBaySegment>.Empty;

        public bool TryGetFortressWallZoneData(ushort buildingId, int zoneIndex, out FortressWallZoneData data) =>
            TryGetConstructiveZoneData(buildingId, zoneIndex, out data);

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public bool TryGetConstructiveZoneData(ushort buildingId, int zoneIndex, out FortressWallZoneData data)
        {
            if (buildingId >= _buildings.Length || (uint)zoneIndex >= _buildings[buildingId].ZoneCount)
            {
                data = FortressWallZoneData.Empty;
                return false;
            }

            ref readonly var zm = ref _zones[_buildings[buildingId].FirstZoneIndex + zoneIndex];
            if (zm.Kind != CgaZoneKind.WallBay)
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

            var built = BuildConstructiveZoneDataFromGrammar(buildingId, zoneIndex);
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

        public FloorSlabZoneGeometry GetFloorSlabGeometry(ushort buildingId, byte zoneIndex)
        {
            if (buildingId >= _buildings.Length || zoneIndex >= _buildings[buildingId].ZoneCount)
            {
                throw new ArgumentOutOfRangeException(nameof(zoneIndex), $"Invalid building={buildingId} zone={zoneIndex}");
            }

            uint cacheKey = ((uint)buildingId << 8) | zoneIndex;
            lock (_segLock)
            {
                if (_floorSlabGeomCache.TryGetValue(cacheKey, out var cached))
                {
                    return cached;
                }
            }

            ref readonly var b = ref _buildings[buildingId];
            ref readonly var zm = ref _zones[b.FirstZoneIndex + zoneIndex];
            FloorSlabZoneGeometry built;
            if (TryGetTileGeometry(b.Tx, b.Tz, out var tile) && tile is not null && b.LocalSlot < tile.Buildings.Length)
            {
                ref readonly var bh = ref tile.Buildings[b.LocalSlot];
                if (zoneIndex < bh.ZoneCount)
                {
                    ref readonly var sl = ref tile.Slices[bh.FirstZoneSliceIndex + zoneIndex];
                    int cTriCount = sl.ColIndexCount / 3;
                    var topTris = new List<FloorSlabTopTri>(Math.Max(2, cTriCount / 4));
                    var verts = tile.Vertices;
                    var indices = tile.Indices;
                    for (int t = 0; t < cTriCount; t++)
                    {
                        int i0 = indices[sl.ColIndexOffset + t * 3];
                        int i1 = indices[sl.ColIndexOffset + t * 3 + 1];
                        int i2 = indices[sl.ColIndexOffset + t * 3 + 2];
                        Vector3 p0 = tile.DecodePosition(in bh, in verts[sl.ColVertOffset + i0]);
                        Vector3 p1 = tile.DecodePosition(in bh, in verts[sl.ColVertOffset + i1]);
                        Vector3 p2 = tile.DecodePosition(in bh, in verts[sl.ColVertOffset + i2]);
                        Vector3 cr = Vector3.Cross(p1 - p0, p2 - p0);
                        float lenSq = cr.LengthSquared();
                        if (lenSq > 1e-8f && cr.Y > 0.7f * MathF.Sqrt(lenSq))
                        {
                            topTris.Add(new FloorSlabTopTri(p0.X, p0.Z, p1.X, p1.Z, p2.X, p2.Z));
                        }
                    }

                    built = topTris.Count > 0
                        ? new FloorSlabZoneGeometry(topTris.ToArray(), zm.BoundsMin, zm.BoundsMax, isRectFallback: false)
                        : FloorSlabZoneGeometry.FromBoundsFallback(in zm);
                }
                else
                {
                    built = FloorSlabZoneGeometry.FromBoundsFallback(in zm);
                }
            }
            else
            {
                built = FloorSlabZoneGeometry.FromBoundsFallback(in zm);
            }

            lock (_segLock)
            {
                if (!_floorSlabGeomCache.TryGetValue(cacheKey, out var existing))
                {
                    _floorSlabGeomCache[cacheKey] = built;
                    existing = built;
                }
                return existing;
            }
        }

        public ConstructiveObb[] GetFloorSlabQuadBoxes(ushort buildingId, byte zoneIndex, byte quadIndex)
        {
            if (buildingId >= _buildings.Length || zoneIndex >= _buildings[buildingId].ZoneCount)
            {
                throw new ArgumentOutOfRangeException(nameof(zoneIndex), $"Invalid building={buildingId} zone={zoneIndex}");
            }

            byte q = (byte)(quadIndex & 3);
            uint cacheKey = ((uint)buildingId << 10) | ((uint)zoneIndex << 2) | q;
            lock (_segLock)
            {
                if (_floorSlabQuadBoxesCache.TryGetValue(cacheKey, out var cached))
                {
                    return cached;
                }
            }

            ref readonly var b = ref _buildings[buildingId];
            ref readonly var zm = ref _zones[b.FirstZoneIndex + zoneIndex];
            FloorSlabZoneGeometry slabGeom = GetFloorSlabGeometry(buildingId, zoneIndex);
            var built = new ConstructiveObb[ConstructiveKitCatalog.FloorSlabQuadPrimitiveCount];
            ConstructiveGeometryKernel.BuildFloorSlabQuadWorldBoxes(in zm, slabGeom, q, built);

            lock (_segLock)
            {
                if (!_floorSlabQuadBoxesCache.TryGetValue(cacheKey, out var existing))
                {
                    _floorSlabQuadBoxesCache[cacheKey] = built;
                    existing = built;
                }
                return existing;
            }
        }

        private FortressWallZoneData BuildConstructiveZoneDataFromGrammar(ushort buildingId, int zoneIndex)
        {
            var topo = _constructiveTopologies[buildingId];
            var segRefs = topo.SegRefs;
            int segCount = 0;
            for (int i = 0; i < segRefs.Length; i++)
            {
                if (segRefs[i].ZoneIndex == zoneIndex)
                {
                    segCount++;
                }
            }
            if (segCount == 0)
            {
                return FortressWallZoneData.Empty;
            }

            var segments = new WallBaySegment[segCount];
            var profileIndices = new int[segCount];
            var segCornerMin = new sbyte[segCount];
            var segCornerMax = new sbyte[segCount];
            var quoinIdxMin = new ushort[segCount];
            var quoinIdxMax = new ushort[segCount];
            Array.Fill(segCornerMin, (sbyte)-2);
            Array.Fill(segCornerMax, (sbyte)-2);
            Array.Fill(quoinIdxMin, ConstructiveKitCatalog.QuoinIndexNone);
            Array.Fill(quoinIdxMax, ConstructiveKitCatalog.QuoinIndexNone);

            int writeIdx = 0;
            for (int i = 0; i < segRefs.Length; i++)
            {
                ref readonly var sr = ref segRefs[i];
                if (sr.ZoneIndex != zoneIndex)
                {
                    continue;
                }
                ref readonly var prof = ref _constructiveProfiles[sr.ProfileIdx];
                segments[writeIdx] = ConstructiveGeometryKernel.BuildWallBaySegment((byte)writeIdx, in prof, sr.YBot, sr.YTop);
                profileIndices[writeIdx] = sr.ProfileIdx;
                writeIdx++;
            }

            // Resolve corner adjacency directly from baked RCGB v2 CornerVertexId (zero runtime triangle guessing!)
            for (int si = 0; si < segCount; si++)
            {
                ref readonly var prof = ref _constructiveProfiles[profileIndices[si]];
                ushort cidMin = prof.CornerMinVertexId;
                ushort cidMax = prof.CornerMaxVertexId;

                if (cidMin == ConstructiveKitCatalog.CornerVertexUnmappedIntact)
                {
                    segCornerMin[si] = -1;
                }
                else if (cidMin < ConstructiveKitCatalog.CornerVertexUnmappedIntact)
                {
                    sbyte sameZonePeer = -1;
                    for (int sj = 0; sj < segCount; sj++)
                    {
                        if (sj == si) continue;
                        ref readonly var pOther = ref _constructiveProfiles[profileIndices[sj]];
                        if (pOther.CornerMinVertexId == cidMin || pOther.CornerMaxVertexId == cidMin)
                        {
                            sameZonePeer = (sbyte)sj;
                            break;
                        }
                    }
                    // Cross-zone corner neighbor stays -1 (intact adjacent wall bay unless quoin is decomposed)
                    segCornerMin[si] = sameZonePeer;
                }

                if (cidMax == ConstructiveKitCatalog.CornerVertexUnmappedIntact)
                {
                    segCornerMax[si] = -1;
                }
                else if (cidMax < ConstructiveKitCatalog.CornerVertexUnmappedIntact)
                {
                    sbyte sameZonePeer = -1;
                    for (int sj = 0; sj < segCount; sj++)
                    {
                        if (sj == si) continue;
                        ref readonly var pOther = ref _constructiveProfiles[profileIndices[sj]];
                        if (pOther.CornerMinVertexId == cidMax || pOther.CornerMaxVertexId == cidMax)
                        {
                            sameZonePeer = (sbyte)sj;
                            break;
                        }
                    }
                    segCornerMax[si] = sameZonePeer;
                }
            }

            // Bind ALL CornerQuoinNode indices onto segment endpoints (supports multi-wing corners without overwriting)
            var quoinListsMin = new List<ushort>?[segCount];
            var quoinListsMax = new List<ushort>?[segCount];
            var quoins = topo.CornerQuoins;
            static void AddEndQuoin(ushort[] primary, List<ushort>?[] lists, int segIdx, ushort qIdx)
            {
                if (primary[segIdx] == ConstructiveKitCatalog.QuoinIndexNone)
                {
                    primary[segIdx] = qIdx;
                }
                var l = lists[segIdx] ??= new List<ushort>(2);
                if (!l.Contains(qIdx))
                {
                    l.Add(qIdx);
                }
            }
            for (int qi = 0; qi < quoins.Length; qi++)
            {
                ref readonly var q = ref quoins[qi];
                if (q.ZoneA == zoneIndex && q.SegA < segCount)
                {
                    if (q.AIsMaxEnd) AddEndQuoin(quoinIdxMax, quoinListsMax, q.SegA, q.QuoinIndex);
                    else AddEndQuoin(quoinIdxMin, quoinListsMin, q.SegA, q.QuoinIndex);
                }
                if (q.ZoneB == zoneIndex && q.SegB < segCount)
                {
                    if (q.BIsMaxEnd) AddEndQuoin(quoinIdxMax, quoinListsMax, q.SegB, q.QuoinIndex);
                    else AddEndQuoin(quoinIdxMin, quoinListsMin, q.SegB, q.QuoinIndex);
                }
            }
            var quoinIndicesMin = new ushort[segCount][];
            var quoinIndicesMax = new ushort[segCount][];
            for (int si = 0; si < segCount; si++)
            {
                quoinIndicesMin[si] = quoinListsMin[si] is null ? Array.Empty<ushort>() : quoinListsMin[si]!.ToArray();
                quoinIndicesMax[si] = quoinListsMax[si] is null ? Array.Empty<ushort>() : quoinListsMax[si]!.ToArray();
            }

            ref readonly var b = ref _buildings[buildingId];
            if (!TryGetTileGeometry(b.Tx, b.Tz, out var tile) || tile is null)
            {
                return new FortressWallZoneData(
                    segments, profileIndices, Array.Empty<sbyte>(), Array.Empty<sbyte>(),
                    segCornerMin, segCornerMax, quoinIdxMin, quoinIdxMax, quoinIndicesMin, quoinIndicesMax);
            }

            ref readonly var bh = ref tile.Buildings[b.LocalSlot];
            ref readonly var sl = ref tile.Slices[bh.FirstZoneSliceIndex + zoneIndex];
            int rTriCount = sl.RenderIndexCount / 3;
            int cTriCount = sl.ColIndexCount / 3;
            var verts = tile.Vertices;
            var indices = tile.Indices;

            var renderTriSegIndex = new sbyte[rTriCount];
            var colTriSegIndex = new sbyte[cTriCount];
            if (segCount == 1)
            {
                // Single-segment WallBay (including windowed bays): every triangle belongs to segment 0 directly
                Array.Fill(renderTriSegIndex, (sbyte)0);
                Array.Fill(colTriSegIndex, (sbyte)0);
            }
            else
            {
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
            }

            return new FortressWallZoneData(
                segments, profileIndices, renderTriSegIndex, colTriSegIndex,
                segCornerMin, segCornerMax, quoinIdxMin, quoinIdxMax, quoinIndicesMin, quoinIndicesMax);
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

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void BuildTileCollisionMesh(
            int tx,
            int tz,
            Func<ushort, ulong>? getCollapsedMask,
            List<Vector3> outVerts,
            List<int> outIndices,
            SionCityDestructionState? destructionState = null)
            => BuildTileCollisionMeshCore(tx, tz, getCollapsedMask, outVerts, outIndices, destructionState, interiorZonesOnly: false);

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void BuildTileCollisionMesh(
            int tx,
            int tz,
            SionTileCollisionSnapshot snapshot,
            List<Vector3> outVerts,
            List<int> outIndices)
            => BuildTileCollisionMeshCore(tx, tz, snapshot.GetCollapsedMask, outVerts, outIndices, snapshot, interiorZonesOnly: false);

        public void BuildTileBuildingInteriorMesh(
            int tx,
            int tz,
            Func<ushort, ulong>? getCollapsedMask,
            List<Vector3> outVerts,
            List<int> outIndices,
            SionCityDestructionState? destructionState = null)
            => BuildTileCollisionMeshCore(tx, tz, getCollapsedMask, outVerts, outIndices, destructionState, interiorZonesOnly: true);

        internal void BuildTileCollisionAndInteriorMeshes(
            int tx,
            int tz,
            Func<ushort, ulong>? getCollapsedMask,
            List<Vector3> outColVerts,
            List<int> outColIndices,
            List<int> outIntIndices,
            SionCityDestructionState? destructionState = null,
            List<int>? outPlinthIndices = null)
        {
            outColVerts.Clear();
            outColIndices.Clear();
            outIntIndices.Clear();
            outPlinthIndices?.Clear();

            if (!TryGetTileGeometry(tx, tz, out var tile) || tile is null)
            {
                return;
            }

            bool tileHasDecomposed = destructionState is not null && destructionState.HasDecomposedCellsInTile(tx, tz);
            WallAssemblyRecipe? recipe = tileHasDecomposed ? WallAssemblyRecipe.LoadValereOrThrow() : null;

            var bldgs = tile.Buildings;
            for (int b = 0; b < bldgs.Length; b++)
            {
                ref readonly var bh = ref bldgs[b];
                ref readonly var bm = ref _buildings[bh.BuildingId];
                bool bldgHasDecomposed = tileHasDecomposed && destructionState!.HasBuildingDecomposedCells(bh.BuildingId);
                AppendBuildingCollisionAndInteriorMeshesCore(
                    tile,
                    in bh,
                    in bm,
                    getCollapsedMask,
                    bldgHasDecomposed,
                    recipe,
                    outColVerts,
                    outColIndices,
                    outIntIndices,
                    destructionState,
                    outPlinthIndices);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal void AppendBuildingCollisionAndInteriorMeshes(
            ushort bId,
            SionTileCollisionSnapshot snapshot,
            List<Vector3> outColVerts,
            List<int> outColIndices,
            List<int> outIntIndices,
            List<int>? outPlinthIndices = null,
            float clipMinX = float.NegativeInfinity,
            float clipMaxX = float.PositiveInfinity,
            float clipMinZ = float.NegativeInfinity,
            float clipMaxZ = float.PositiveInfinity,
            float clipColMinY = float.NegativeInfinity,
            float clipColMaxY = float.PositiveInfinity,
            float clipIntMinY = float.NegativeInfinity,
            float clipAllAboveIntY = float.PositiveInfinity)
            => AppendBuildingCollisionAndInteriorMeshes(
                bId,
                snapshot.GetCollapsedMask,
                outColVerts,
                outColIndices,
                outIntIndices,
                (ISionDestructionReadView)snapshot,
                outPlinthIndices,
                clipMinX,
                clipMaxX,
                clipMinZ,
                clipMaxZ,
                clipColMinY,
                clipColMaxY,
                clipIntMinY,
                clipAllAboveIntY);

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal void AppendBuildingCollisionAndInteriorMeshes(
            ushort bId,
            Func<ushort, ulong>? getCollapsedMask,
            List<Vector3> outColVerts,
            List<int> outColIndices,
            List<int> outIntIndices,
            ISionDestructionReadView? destructionState = null,
            List<int>? outPlinthIndices = null,
            float clipMinX = float.NegativeInfinity,
            float clipMaxX = float.PositiveInfinity,
            float clipMinZ = float.NegativeInfinity,
            float clipMaxZ = float.PositiveInfinity,
            float clipColMinY = float.NegativeInfinity,
            float clipColMaxY = float.PositiveInfinity,
            float clipIntMinY = float.NegativeInfinity,
            float clipAllAboveIntY = float.PositiveInfinity)
        {
            if (bId >= _buildings.Length)
            {
                return;
            }
            ref readonly var bm = ref _buildings[bId];
            if (!TryGetTileGeometry(bm.Tx, bm.Tz, out var tile) || tile is null)
            {
                return;
            }

            var bldgs = tile.Buildings;
            int slot = bm.LocalSlot < bldgs.Length && bldgs[bm.LocalSlot].BuildingId == bId
                ? bm.LocalSlot
                : -1;
            if (slot < 0)
            {
                for (int i = 0; i < bldgs.Length; i++)
                {
                    if (bldgs[i].BuildingId == bId)
                    {
                        slot = i;
                        break;
                    }
                }
                if (slot < 0)
                {
                    return;
                }
            }

            ref readonly var bh = ref bldgs[slot];
            bool bldgHasDecomposed = destructionState is not null && destructionState.HasBuildingDecomposedCells(bId);
            WallAssemblyRecipe? recipe = bldgHasDecomposed ? WallAssemblyRecipe.LoadValereOrThrow() : null;
            AppendBuildingCollisionAndInteriorMeshesCore(
                tile,
                in bh,
                in bm,
                getCollapsedMask,
                bldgHasDecomposed,
                recipe,
                outColVerts,
                outColIndices,
                outIntIndices,
                destructionState,
                outPlinthIndices,
                clipMinX,
                clipMaxX,
                clipMinZ,
                clipMaxZ,
                clipColMinY,
                clipColMaxY,
                clipIntMinY,
                clipAllAboveIntY);
        }

        private static int _sionSimulationJitPrewarmed;

        public static void PrewarmSionSimulationJit()
        {
            if (Interlocked.Exchange(ref _sionSimulationJitPrewarmed, 1) != 0)
            {
                return;
            }

            PreparePrivateMethod(typeof(SionCityCatalog), nameof(BuildDecomposedZoneCollisionMesh), BindingFlags.Static);
            PreparePrivateMethod(typeof(SionCityCatalog), nameof(AppendBuildingCollisionAndInteriorMeshes), BindingFlags.Instance);
            PreparePrivateMethod(typeof(SionCityCatalog), nameof(AppendBuildingCollisionAndInteriorMeshesCore), BindingFlags.Instance);
            PreparePrivateMethod(typeof(SionCityCatalog), nameof(BuildTileCollisionMesh), BindingFlags.Instance | BindingFlags.Public);
            PreparePrivateMethod(typeof(SionCityCatalog), nameof(BuildTileCollisionMeshCore), BindingFlags.Instance);
            PreparePrivateMethod(typeof(SionCityCatalog), nameof(IsBuildingInteriorFillZone), BindingFlags.Static);
            PreparePrivateMethod(typeof(SionCityCatalog), nameof(TryGetConstructiveZoneData), BindingFlags.Instance | BindingFlags.Public);
            PreparePrivateMethod(typeof(SionCityCatalog), nameof(TryGetIntactCellCrossSection), BindingFlags.Static | BindingFlags.Public);
            PreparePrivateMethod(typeof(SionCityCatalog), nameof(TryGetBreachedMiterCapSpan), BindingFlags.Static | BindingFlags.Public);
            PreparePrivateMethod(typeof(ConstructiveGeometryKernel), nameof(ConstructiveGeometryKernel.TryGetIntactCellCrossSection), BindingFlags.Static | BindingFlags.Public);
            PreparePrivateMethod(typeof(ConstructiveGeometryKernel), nameof(ConstructiveGeometryKernel.TryGetIntactCellCrossSectionForUInterval), BindingFlags.Static | BindingFlags.Public);
            PreparePrivateMethod(typeof(ConstructiveGeometryKernel), nameof(ConstructiveGeometryKernel.TryGetBreachedMiterCapSpan), BindingFlags.Static | BindingFlags.Public);
            PreparePrivateMethod(typeof(FortressWallZoneData), nameof(FortressWallZoneData.HasAnyActiveQuoinMin), BindingFlags.Instance | BindingFlags.Public);
            PreparePrivateMethod(typeof(FortressWallZoneData), nameof(FortressWallZoneData.HasAnyActiveQuoinMax), BindingFlags.Instance | BindingFlags.Public);
            PreparePrivateMethod(typeof(FortressWallZoneData), "HasAnyActiveQuoin", BindingFlags.Static);
            PreparePrivateMethod(typeof(FortressWallZoneData), nameof(FortressWallZoneData.AreAllQuoinPeersDecomposedMin), BindingFlags.Instance | BindingFlags.Public);
            PreparePrivateMethod(typeof(FortressWallZoneData), nameof(FortressWallZoneData.AreAllQuoinPeersDecomposedMax), BindingFlags.Instance | BindingFlags.Public);
            PreparePrivateMethod(typeof(FortressWallZoneData), "AreAllQuoinPeersDecomposed", BindingFlags.Static);
            PreparePrivateMethod(typeof(FortressWallZoneData), nameof(FortressWallZoneData.ShouldEmitMiterCapMin), BindingFlags.Instance | BindingFlags.Public);
            PreparePrivateMethod(typeof(FortressWallZoneData), nameof(FortressWallZoneData.ShouldEmitMiterCapMax), BindingFlags.Instance | BindingFlags.Public);
            PreparePrivateMethod(typeof(SionCityDestructionState), nameof(SionCityDestructionState.CollectBuildingIdsInXzBounds), BindingFlags.Instance | BindingFlags.Public);
            PreparePrivateMethod(typeof(SionStreetCatalog), nameof(SionStreetCatalog.BuildTileCollisionMesh), BindingFlags.Instance | BindingFlags.Public);
            PreparePrivateMethod(typeof(Navigation.StaticOccupancy), "PointToTriClosestXZ", BindingFlags.Static);
            PreparePrivateMethod(typeof(SionCityCatalog), nameof(BuildDecomposedFloorSlabCollisionMesh), BindingFlags.Static);
            PreparePrivateMethod(typeof(SionCityCatalog), nameof(EmitCollisionBox), BindingFlags.Static);
            PreparePrivateMethod(typeof(SionCityCatalog), nameof(EmitCollisionPrismCcw), BindingFlags.Static);
            PreparePrivateMethod(typeof(SionCityCatalog), nameof(EmitCollisionQuadCcw), BindingFlags.Static);
            PreparePrivateMethod(typeof(Navigation.StaticOccupancy), "Refresh", BindingFlags.Instance | BindingFlags.Public);
            PreparePrivateMethod(typeof(Navigation.StaticOccupancy), "RasteriseSionDirtyRect", BindingFlags.Instance);
            PreparePrivateMethod(typeof(Navigation.StaticOccupancy), "ComputeBlock4TerrainMinMax", BindingFlags.Static);
            PreparePrivateMethod(typeof(Navigation.StaticOccupancy), "RasteriseGroundBandTrianglesTiled", BindingFlags.Static);
            PreparePrivateMethod(typeof(Navigation.StaticOccupancy), "RasteriseBuildingInteriorTrianglesTiled", BindingFlags.Static);
            PreparePrivateMethod(typeof(Navigation.StaticOccupancy), "RasteriseStreetGroundBandTrianglesTiled", BindingFlags.Static);
            PreparePrivateMethod(typeof(Navigation.StaticOccupancy), "RunBuildingEnclosedCavityFloodFillTiled", BindingFlags.Static);
            PreparePrivateMethod(typeof(TerrainField), "SampleBaseHeight", BindingFlags.Instance | BindingFlags.Public);
            PreparePrivateMethod(typeof(TerrainField), "SampleHeightWithOptionalExtraRamp", BindingFlags.Instance);
            PreparePrivateMethod(typeof(TerrainField), "EvaluateBrushHeightFast", BindingFlags.Static);
            PreparePrivateMethod(typeof(Navigation.NavField), "Refresh", BindingFlags.Instance | BindingFlags.Public);
            PreparePrivateMethod(typeof(Navigation.NavField), "StepAsyncRefresh", BindingFlags.Instance | BindingFlags.Public);
            PreparePrivateMethod(typeof(Navigation.StaticOccupancy), "CaptureAsyncRefreshPayload", BindingFlags.Instance);
            PreparePrivateMethod(typeof(Navigation.StaticOccupancy), "CommitAsyncRefresh", BindingFlags.Instance);
            PreparePrivateMethod(typeof(Navigation.TerrainTileHeightSnapshot), "CaptureTilesForRect", BindingFlags.Instance | BindingFlags.Public);
            PreparePrivateMethod(typeof(SionCityDestructionState), nameof(SionCityDestructionState.CaptureTileCollisionSnapshot), BindingFlags.Instance | BindingFlags.Public);
            PreparePrivateMethod(typeof(SionCityDestructionState), nameof(SionCityDestructionState.CaptureRectCollisionSnapshot), BindingFlags.Instance | BindingFlags.Public);
            PreparePrivateMethod(typeof(SionTreeDestructionState), nameof(SionTreeDestructionState.CaptureTileTrunkSnapshot), BindingFlags.Instance | BindingFlags.Public);
            PreparePrivateMethod(typeof(SionTreeDestructionState), nameof(SionTreeDestructionState.CaptureRectNonTrampleableTrunkSnapshot), BindingFlags.Instance | BindingFlags.Public);
            PreparePrivateMethod(typeof(SionFloodlightDestructionState), nameof(SionFloodlightDestructionState.CaptureTileFloodlightSnapshot), BindingFlags.Instance | BindingFlags.Public);
            PreparePrivateMethod(typeof(SionFloodlightDestructionState), nameof(SionFloodlightDestructionState.CaptureRectFloodlightSnapshot), BindingFlags.Instance | BindingFlags.Public);
            PreparePrivateMethod(typeof(Navigation.NavField), "ResampleDirtyAndTileColChanges", BindingFlags.Instance);
            PreparePrivateMethod(typeof(Navigation.NavField), "TryPropagateOpenedComponentsForMobility", BindingFlags.Instance);
            PreparePrivateMethod(typeof(Navigation.NavField), "TryVerifyLocalClosureNoSplit", BindingFlags.Instance);
            PreparePrivateMethod(typeof(Navigation.NavField), "RecomputeCellEdges", BindingFlags.Instance);
            PreparePrivateMethod(typeof(Navigation.NavField), "SampleCellOpenAndHeight", BindingFlags.Instance);
            PreparePrivateMethod(typeof(Navigation.NavField), "ComputeComponentsForMobility", BindingFlags.Instance);

            static void PreparePrivateMethod(Type type, string name, BindingFlags kind)
            {
                var flags = (kind & BindingFlags.Public) != 0
                    ? kind
                    : BindingFlags.NonPublic | kind;
                var methods = type.GetMethods(flags);
                for (int i = 0; i < methods.Length; i++)
                {
                    if (methods[i].Name == name && !methods[i].IsGenericMethodDefinition)
                    {
                        RuntimeHelpers.PrepareMethod(methods[i].MethodHandle);
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void AppendBuildingCollisionAndInteriorMeshesCore(
            RcgaTileGeometry tile,
            in RcgaBuildingHeader bh,
            in CgaBuildingMeta bm,
            Func<ushort, ulong>? getCollapsedMask,
            bool bldgHasDecomposed,
            WallAssemblyRecipe? recipe,
            List<Vector3> outColVerts,
            List<int> outColIndices,
            List<int> outIntIndices,
            ISionDestructionReadView? destructionState,
            List<int>? outPlinthIndices,
            float clipMinX = float.NegativeInfinity,
            float clipMaxX = float.PositiveInfinity,
            float clipMinZ = float.NegativeInfinity,
            float clipMaxZ = float.PositiveInfinity,
            float clipColMinY = float.NegativeInfinity,
            float clipColMaxY = float.PositiveInfinity,
            float clipIntMinY = float.NegativeInfinity,
            float clipAllAboveIntY = float.PositiveInfinity)
        {
            var slices = tile.Slices;
            var verts = tile.Vertices;
            var indices = tile.Indices;

            ulong collapsed = getCollapsedMask is not null ? getCollapsedMask(bh.BuildingId) : 0UL;
            ulong allMask = bm.ZoneCount == 64 ? ulong.MaxValue : ((1UL << bm.ZoneCount) - 1UL);
            bool hasUpperStanding = (~collapsed & ~1UL & allMask) != 0UL;
            bool hasClip = float.IsFinite(clipMinX);
            Span<int> alwaysAboveIntZones = stackalloc int[16];
            int alwaysAboveIntCount = 0;

            for (int z = 0; z < bh.ZoneCount; z++)
            {
                if ((collapsed & (1UL << z)) != 0)
                {
                    continue;
                }

                ref readonly var zm = ref _zones[bm.FirstZoneIndex + z];
                bool isInterior = IsBuildingInteriorFillZone(in bm, in zm, hasUpperStanding);
                bool inColBand = true;
                if (hasClip)
                {
                    if (zm.BoundsMax.X < clipMinX || zm.BoundsMin.X > clipMaxX ||
                        zm.BoundsMax.Z < clipMinZ || zm.BoundsMin.Z > clipMaxZ)
                    {
                        continue;
                    }
                    inColBand = zm.BoundsMax.Y >= clipColMinY - 0.05f && zm.BoundsMin.Y <= clipColMaxY + 0.05f;
                    float floorMinY = isInterior
                        ? (zm.Kind == CgaZoneKind.Plinth && outPlinthIndices is not null ? clipColMinY : clipIntMinY)
                        : clipColMinY;
                    if (zm.BoundsMax.Y < floorMinY - 0.05f || (!inColBand && !isInterior))
                    {
                        continue;
                    }
                }
                List<int>? intTarget = isInterior
                    ? (zm.Kind == CgaZoneKind.Plinth && outPlinthIndices is not null ? outPlinthIndices : outIntIndices)
                    : null;
                ref readonly var sl = ref slices[bh.FirstZoneSliceIndex + z];

                if (bldgHasDecomposed &&
                    destructionState!.HasZoneDecomposedCells(bh.BuildingId, (byte)z))
                {
                    if (zm.Kind == CgaZoneKind.FloorSlab)
                    {
                        BuildDecomposedFloorSlabCollisionMesh(
                            this,
                            bh.BuildingId,
                            (byte)z,
                            in zm,
                            destructionState,
                            outColVerts,
                            intTarget ?? outColIndices);
                        continue;
                    }
                    if (inColBand && TryGetConstructiveZoneData(bh.BuildingId, z, out var zoneData))
                    {
                        BuildDecomposedZoneCollisionMesh(
                            this,
                            tile,
                            in bh,
                            in sl,
                            bh.BuildingId,
                            (byte)z,
                            zoneData,
                            recipe!,
                            destructionState,
                            outColVerts,
                            outColIndices);
                        continue;
                    }
                    if (!inColBand)
                    {
                        continue;
                    }
                }

                bool trackAlwaysAboveInt = intTarget == outIntIndices && zm.BoundsMin.Y >= clipAllAboveIntY;
                if (trackAlwaysAboveInt)
                {
                    bool duplicateFootprint = false;
                    for (int pi = 0; pi < alwaysAboveIntCount; pi++)
                    {
                        int pz = alwaysAboveIntZones[pi];
                        ref readonly var pzm = ref _zones[bm.FirstZoneIndex + pz];
                        ref readonly var psl = ref slices[bh.FirstZoneSliceIndex + pz];
                        if (sl.ColVertCount == psl.ColVertCount &&
                            sl.ColIndexCount == psl.ColIndexCount &&
                            zm.BoundsMin.X == pzm.BoundsMin.X &&
                            zm.BoundsMax.X == pzm.BoundsMax.X &&
                            zm.BoundsMin.Z == pzm.BoundsMin.Z &&
                            zm.BoundsMax.Z == pzm.BoundsMax.Z)
                        {
                            bool match = true;
                            for (int vi = 0; vi < sl.ColVertCount; vi++)
                            {
                                ref readonly var va = ref verts[sl.ColVertOffset + vi];
                                ref readonly var vb = ref verts[psl.ColVertOffset + vi];
                                if (va.Qx != vb.Qx || va.Qz != vb.Qz)
                                {
                                    match = false;
                                    break;
                                }
                            }
                            if (match)
                            {
                                for (int ii = 0; ii < sl.ColIndexCount; ii++)
                                {
                                    if (indices[sl.ColIndexOffset + ii] != indices[psl.ColIndexOffset + ii])
                                    {
                                        match = false;
                                        break;
                                    }
                                }
                            }
                            if (match)
                            {
                                duplicateFootprint = true;
                                break;
                            }
                        }
                    }
                    if (duplicateFootprint)
                    {
                        continue;
                    }
                    if (alwaysAboveIntCount < alwaysAboveIntZones.Length)
                    {
                        alwaysAboveIntZones[alwaysAboveIntCount++] = z;
                    }
                }

                int baseColV = outColVerts.Count;
                for (int vi = 0; vi < sl.ColVertCount; vi++)
                {
                    outColVerts.Add(tile.DecodePosition(in bh, in verts[sl.ColVertOffset + vi]));
                }
                List<int>? colDest = intTarget ?? (inColBand ? outColIndices : null);
                if (colDest is not null)
                {
                    for (int ii = 0; ii < sl.ColIndexCount; ii++)
                    {
                        colDest.Add(baseColV + indices[sl.ColIndexOffset + ii]);
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void BuildTileCollisionMeshCore(
            int tx,
            int tz,
            Func<ushort, ulong>? getCollapsedMask,
            List<Vector3> outVerts,
            List<int> outIndices,
            ISionDestructionReadView? destructionState,
            bool interiorZonesOnly)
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
                ref readonly var bm = ref _buildings[bh.BuildingId];
                ulong collapsed = getCollapsedMask is not null ? getCollapsedMask(bh.BuildingId) : 0UL;
                ulong allMask = bm.ZoneCount == 64 ? ulong.MaxValue : ((1UL << bm.ZoneCount) - 1UL);
                bool hasUpperStanding = (~collapsed & ~1UL & allMask) != 0UL;
                bool bldgHasDecomposed = tileHasDecomposed && destructionState!.HasBuildingDecomposedCells(bh.BuildingId);

                for (int z = 0; z < bh.ZoneCount; z++)
                {
                    if ((collapsed & (1UL << z)) != 0)
                    {
                        continue;
                    }

                    ref readonly var zm = ref _zones[bm.FirstZoneIndex + z];
                    if (interiorZonesOnly && !IsBuildingInteriorFillZone(in bm, in zm, hasUpperStanding))
                    {
                        continue;
                    }

                    ref readonly var sl = ref slices[bh.FirstZoneSliceIndex + z];
                    if (bldgHasDecomposed &&
                        destructionState!.HasZoneDecomposedCells(bh.BuildingId, (byte)z))
                    {
                        if (zm.Kind == CgaZoneKind.FloorSlab)
                        {
                            BuildDecomposedFloorSlabCollisionMesh(
                                this,
                                bh.BuildingId,
                                (byte)z,
                                in zm,
                                destructionState,
                                outVerts,
                                outIndices);
                            continue;
                        }
                        if (!interiorZonesOnly && TryGetConstructiveZoneData(bh.BuildingId, z, out var zoneData))
                        {
                            BuildDecomposedZoneCollisionMesh(
                                this,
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

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void BuildDecomposedFloorSlabCollisionMesh(
            SionCityCatalog catalog,
            ushort buildingId,
            byte zoneIndex,
            in CgaZoneMeta slabZone,
            ISionDestructionReadView destruction,
            List<Vector3> outVerts,
            List<int> outIndices)
        {
            FloorSlabZoneGeometry slabGeom = catalog.GetFloorSlabGeometry(buildingId, zoneIndex);
            for (byte q = 0; q < 4; q++)
            {
                var qKey = new WallCellKey(buildingId, zoneIndex, q, 0, 0, (byte)ConstructiveMemberKind.FloorSlabQuadrant);
                if (!destruction.TryGetWallCellState(in qKey, out var qCell))
                {
                    ConstructiveGeometryKernel.EmitClippedFloorSlabQuadCollisionTriangles(
                        in slabGeom, in slabZone, q, outVerts, outIndices);
                    continue;
                }

                var quadBoxes = catalog.GetFloorSlabQuadBoxes(buildingId, zoneIndex, q);
                int cnt = quadBoxes.Length;
                for (int pid = 0; pid < cnt; pid++)
                {
                    if (!qCell!.IsMissing(pid) && quadBoxes[pid].IsValid)
                    {
                        ConstructiveGeometryKernel.EmitObbCollisionTriangles(in quadBoxes[pid], outVerts, outIndices);
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void BuildDecomposedZoneCollisionMesh(
            SionCityCatalog catalog,
            RcgaTileGeometry tile,
            in RcgaBuildingHeader bh,
            in RcgaZoneSlice sl,
            ushort buildingId,
            byte zoneIndex,
            FortressWallZoneData zoneData,
            WallAssemblyRecipe recipe,
            ISionDestructionReadView destruction,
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

            var topo = catalog.GetConstructiveTopology(buildingId);
            ref readonly var zoneMeta = ref catalog._zones[catalog._buildings[buildingId].FirstZoneIndex + zoneIndex];
            var zoneMatClass = zoneMeta.MaterialClass;
            bool allowProcWin = catalog.SupportsZoneProceduralWindows(buildingId, zoneIndex, in zoneMeta);
            bool hasLimeMortar = ConstructiveMaterialProfile.ForClass(zoneMatClass).HasLimeMortar;

            // 2. For each segment with decomposed cells: emit intact prisms + surviving WallCell / FramedWindowUnit geometry
            Span<Vector2> intactPoly = stackalloc Vector2[8];
            Span<ConstructiveLocalBox> winBoxes = stackalloc ConstructiveLocalBox[ConstructiveKitCatalog.FramedWindowPrimitiveCount];
            for (int si = 0; si < segments.Length; si++)
            {
                if (!segHasDecomposed[si])
                {
                    continue;
                }
                ref readonly var seg = ref segments[si];
                ref readonly var prof = ref catalog._constructiveProfiles[zoneData.ProfileIndices[si]];
                bool hasWinOvr = topo.TryGetWinOverride(zoneIndex, (byte)si, out var winOvr);
                float segVisYBot = catalog.GetSegmentVisYBot(in seg);
                float segTerrainY = segVisYBot - 0.75f;
                var grid = SegmentCellGrid.ForSegment(in seg, in prof, hasWinOvr, segVisYBot, allowProcWin);
                bool peerMinDecomp = zoneData.AreAllQuoinPeersDecomposedMin(si, destruction, buildingId, zoneIndex);
                bool peerMaxDecomp = zoneData.AreAllQuoinPeersDecomposedMax(si, destruction, buildingId, zoneIndex);
                grid.GetCellRange(in seg, out short minCu, out short maxCu, out short minCv, out short maxCv);

                for (short cv = minCv; cv <= maxCv; cv++)
                {
                    grid.GetCellBoundsY(in seg, cv, out float cellY0, out float cellY1);
                    if (cellY1 - cellY0 < 0.02f)
                    {
                        continue;
                    }

                    bool quoinMinActive = zoneData.HasAnyActiveQuoinMin(si, destruction, buildingId, cellY0, cellY1);
                    bool quoinMaxActive = zoneData.HasAnyActiveQuoinMax(si, destruction, buildingId, cellY0, cellY1);

                    for (short cu = minCu; cu <= maxCu; cu++)
                    {
                        if (!grid.OverlapsCell(in seg, cu, cv))
                        {
                            continue;
                        }

                        var winKey = new WallCellKey(buildingId, zoneIndex, (byte)si, cu, cv, (byte)ConstructiveMemberKind.FramedWindowUnit);
                        if (destruction.TryGetWallCellState(in winKey, out var winCell))
                        {
                            if (ConstructiveGeometryKernel.TryGetWindowApertureForCell(
                                in seg, in prof, hasWinOvr, in winOvr, in grid, cu, cv, out var winSpec, segTerrainY, segVisYBot, allowProcWin))
                            {
                                int wCnt = ConstructiveGeometryKernel.BuildFramedWindowLocalBoxes(
                                    in seg, in winSpec, in grid, cu, cv, winBoxes);
                                for (int pid = 0; pid < wCnt; pid++)
                                {
                                    if (!winCell!.IsMissing(pid) && winBoxes[pid].IsValid)
                                    {
                                        ref readonly var wb = ref winBoxes[pid];
                                        float wu0 = wb.U0, wu1 = wb.U1;
                                        if (ConstructiveGeometryKernel.TryClipUAgainstActiveQuoins(in seg, quoinMinActive, quoinMaxActive, ref wu0, ref wu1))
                                        {
                                            EmitCollisionBox(in seg, wu0, wu1, wb.Y0, wb.Y1, wb.D0, wb.D1, outVerts, outIndices);
                                        }
                                    }
                                }
                            }
                            continue;
                        }

                        var key = new WallCellKey(buildingId, zoneIndex, (byte)si, cu, cv);
                        if (!destruction.TryGetWallCellState(key, out var cell))
                        {
                            // Exact trapezoidal/wedge intact cell prism(s) (100% parity with WorldCityRenderer & Core raycast),
                            // subtracting ONLY active quoin bands [UMin..UMin+0.62] / [UMax-0.62..UMax] so inner miter wedges stay intact.
                            grid.GetCellBoundsU(cu, out float cellU0, out float cellU1);
                            int nInt = ConstructiveGeometryKernel.GetIntactCellUIntervals(
                                in seg, cellU0, cellU1, quoinMinActive, quoinMaxActive, out Vector2 int0, out Vector2 int1);
                            for (int ii = 0; ii < nInt; ii++)
                            {
                                Vector2 iv = ii == 0 ? int0 : int1;
                                int polyCount = ConstructiveGeometryKernel.TryGetIntactCellCrossSectionForUInterval(in seg, iv.X, iv.Y, intactPoly);
                                if (polyCount >= 3)
                                {
                                    EmitCollisionPrismCcw(in seg, intactPoly, polyCount, cellY0, cellY1, outVerts, outIndices);
                                }
                            }
                            continue;
                        }

                        // Decomposed 2x2m cell: surviving primitive boxes (!IsMissing(i)), clipped against active CornerQuoinColumn
                        int primCount = Math.Min(recipe.Primitives.Length, WallAssemblyRecipe.ExpectedPrimitiveCount);
                        for (int pid = 0; pid < primCount; pid++)
                        {
                            if (cell!.IsMissing(pid))
                            {
                                continue;
                            }
                            if (seg.TryClipPrimitive(recipe, pid, cu, cv, out float pu0, out float pu1, out float py0, out float py1, out float pd0, out float pd1) &&
                                ConstructiveGeometryKernel.TryClipUAgainstActiveQuoins(in seg, quoinMinActive, quoinMaxActive, ref pu0, ref pu1))
                            {
                                EmitCollisionBox(in seg, pu0, pu1, py0, py1, pd0, pd1, outVerts, outIndices);
                            }
                        }

                        // Anchored protruding teeth from intact right-neighbor cell (cu + 1, cv)
                        short rightCu = (short)(cu + 1);
                        if (seg.OverlapsCell(rightCu, cv, recipe.CellWidthM, recipe.CellHeightM) &&
                            !destruction.TryGetWallCellState(new WallCellKey(buildingId, zoneIndex, (byte)si, rightCu, cv), out _) &&
                            !destruction.TryGetWallCellState(new WallCellKey(buildingId, zoneIndex, (byte)si, rightCu, cv, (byte)ConstructiveMemberKind.FramedWindowUnit), out _))
                        {
                            for (int pid = 0; pid < primCount; pid++)
                            {
                                if (seg.TryClipRightNeighborTooth(recipe, pid, cu, cv, out float pu0, out float pu1, out float py0, out float py1, out float pd0, out float pd1) &&
                                    ConstructiveGeometryKernel.TryClipUAgainstActiveQuoins(in seg, quoinMinActive, quoinMaxActive, ref pu0, ref pu1))
                                {
                                    EmitCollisionBox(in seg, pu0, pu1, py0, py1, pd0, pd1, outVerts, outIndices);
                                }
                            }
                        }

                        // Trimmed chaux mortar boxes strictly for mortar-bearing walls (FortressStone & Masonry)
                        if (hasLimeMortar)
                        {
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
                                    out float mu0, out float mu1, out float my0, out float my1, out float mcd0, out float mcd1) &&
                                    ConstructiveGeometryKernel.TryClipUAgainstActiveQuoins(in seg, quoinMinActive, quoinMaxActive, ref mu0, ref mu1, minWidthM: 0.004f))
                                {
                                    EmitCollisionBox(in seg, mu0, mu1, my0, my1, mcd0, mcd1, outVerts, outIndices);
                                }
                            }
                        }

                        // Closing solid miter-end cap sub-segments sealing intact neighbor walls (never suppress an intact peer!)
                        if (cell!.MissingCount > 0)
                        {
                            if (zoneData.ShouldEmitMiterCapMin(si, segHasDecomposed, peerMinDecomp) &&
                                TryGetBreachedMiterCapSpan(in seg, isMaxEnd: false, cu, recipe.CellWidthM, out Vector2 minA, out Vector2 minB))
                            {
                                Vector3 vA0 = seg.LocalToWorld(minA.X, cellY0, minA.Y);
                                Vector3 vB0 = seg.LocalToWorld(minB.X, cellY0, minB.Y);
                                Vector3 vB1 = seg.LocalToWorld(minB.X, cellY1, minB.Y);
                                Vector3 vA1 = seg.LocalToWorld(minA.X, cellY1, minA.Y);
                                EmitCollisionQuadCcw(in vA0, in vB0, in vB1, in vA1, outVerts, outIndices);
                            }
                            if (zoneData.ShouldEmitMiterCapMax(si, segHasDecomposed, peerMaxDecomp) &&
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

            // 3. Emit surviving CornerQuoinColumn boxes for any decomposed quoins owned by this zone
            var quoins = topo.CornerQuoins;
            if (quoins.Length > 0)
            {
                Span<ConstructiveObb> qBoxes = stackalloc ConstructiveObb[ConstructiveKitCatalog.CornerQuoinPrimitiveCount];
                for (int qi = 0; qi < quoins.Length; qi++)
                {
                    ref readonly var qNode = ref quoins[qi];
                    if (qNode.ZoneA != zoneIndex)
                    {
                        continue;
                    }
                    short minQv = (short)MathF.Floor(qNode.YBot / recipe.CellHeightM);
                    short maxQv = (short)MathF.Floor((qNode.YTop - 1e-4f) / recipe.CellHeightM);
                    for (short cv = minQv; cv <= maxQv; cv++)
                    {
                        var qKey = WallCellKey.CreateCornerQuoin(buildingId, zoneIndex, qNode.QuoinIndex, cv);
                        if (!destruction.TryGetWallCellState(in qKey, out var qCell))
                        {
                            continue;
                        }
                        int qCnt = ConstructiveGeometryKernel.BuildCornerQuoinWorldBoxes(in qNode, cv, recipe.CellHeightM, qBoxes);
                        for (int pid = 0; pid < qCnt; pid++)
                        {
                            if (!qCell!.IsMissing(pid) && qBoxes[pid].IsValid)
                            {
                                ConstructiveGeometryKernel.EmitObbCollisionTriangles(in qBoxes[pid], outVerts, outIndices);
                            }
                        }
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static int TryGetIntactCellCrossSection(
            in WallBaySegment seg,
            short cu,
            float cw,
            Span<Vector2> outPolyUD,
            bool quoinMinActive = false,
            bool quoinMaxActive = false) =>
            ConstructiveGeometryKernel.TryGetIntactCellCrossSection(in seg, cu, cw, outPolyUD, quoinMinActive, quoinMaxActive);

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static bool TryGetBreachedMiterCapSpan(
            in WallBaySegment seg,
            bool isMaxEnd,
            short cu,
            float cw,
            out Vector2 ptA_UD,
            out Vector2 ptB_UD) =>
            ConstructiveGeometryKernel.TryGetBreachedMiterCapSpan(in seg, isMaxEnd, cu, cw, out ptA_UD, out ptB_UD);

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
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

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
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

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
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

        public const float WallBayBearingFailureThreshold = 0.50f;
        private const float CenterOfMassOverhangMarginM = 0.75f;

        /// <summary>
        /// Flood-check over SupportMask DAG: returns updated collapsed mask including any
        /// above-ground zones that can no longer transitively reach an IsGroundAnchored zone,
        /// with a bounded fixed-point stability loop (global wall loss, base bearing loss,
        /// and mass-weighted Center-of-Mass overhang).
        /// </summary>
        public ulong ComputeUnsupportedCollapsedMask(ushort buildingId, ulong collapsedMask)
        {
            ref readonly var b = ref _buildings[buildingId];
            int n = b.ZoneCount;
            if (n == 0)
            {
                return 0UL;
            }
            if (n < 0 || n > 64)
            {
                throw new InvalidDataException($"Building {buildingId} has invalid ZoneCount={n} (expected 0..64).");
            }

            var zones = _zones.AsSpan(b.FirstZoneIndex, n);
            ulong allMask = n == 64 ? ulong.MaxValue : ((1UL << n) - 1UL);
            ulong alive = (~collapsedMask) & allMask;
            ulong supported = FloodSupportedZones(zones, alive, b.GroundAnchoredMask);

            for (int iter = 0; iter < 4; iter++)
            {
                int wallTotal = 0;
                int supportedWallBays = 0;
                int baseWallTotal = 0;
                int supportedBaseWalls = 0;
                ulong wallMask = 0UL;
                ulong supportedBaseWallMask = 0UL;
                ulong interiorCoreMask = 0UL;
                ulong floorSlabMask = 0UL;
                ulong roofMask = 0UL;

                float baseMinX = float.PositiveInfinity, baseMaxX = float.NegativeInfinity;
                float baseMinZ = float.PositiveInfinity, baseMaxZ = float.NegativeInfinity;
                float sumMassX = 0f, sumMassZ = 0f, totalNonPlinthMass = 0f;

                for (int i = 0; i < n; i++)
                {
                    ulong bit = 1UL << i;
                    ref readonly var zm = ref zones[i];
                    CgaZoneKind kind = zm.Kind;
                    bool isSupported = (supported & bit) != 0UL;

                    if (kind == CgaZoneKind.WallBay)
                    {
                        wallMask |= bit;
                        wallTotal++;
                        if (isSupported)
                        {
                            supportedWallBays++;
                        }

                        ulong effSupport = (zm.SupportMask & ~b.GroundAnchoredMask) != 0UL
                            ? (zm.SupportMask & ~b.GroundAnchoredMask)
                            : zm.SupportMask;
                        if (((effSupport | bit) & b.GroundAnchoredMask) != 0UL)
                        {
                            baseWallTotal++;
                            if (isSupported)
                            {
                                supportedBaseWalls++;
                                supportedBaseWallMask |= bit;
                                if (zm.BoundsMin.X < baseMinX) baseMinX = zm.BoundsMin.X;
                                if (zm.BoundsMax.X > baseMaxX) baseMaxX = zm.BoundsMax.X;
                                if (zm.BoundsMin.Z < baseMinZ) baseMinZ = zm.BoundsMin.Z;
                                if (zm.BoundsMax.Z > baseMaxZ) baseMaxZ = zm.BoundsMax.Z;
                            }
                        }
                    }
                    else if (kind == CgaZoneKind.InteriorCore)
                    {
                        interiorCoreMask |= bit;
                    }
                    else if (kind == CgaZoneKind.FloorSlab)
                    {
                        floorSlabMask |= bit;
                    }
                    else if (kind == CgaZoneKind.RoofSegment)
                    {
                        roofMask |= bit;
                    }

                    if (isSupported && kind != CgaZoneKind.Plinth)
                    {
                        float mass = MathF.Max(100f, zm.MassKg);
                        float midX = 0.5f * (zm.BoundsMin.X + zm.BoundsMax.X);
                        float midZ = 0.5f * (zm.BoundsMin.Z + zm.BoundsMax.Z);
                        sumMassX += midX * mass;
                        sumMassZ += midZ * mass;
                        totalNonPlinthMass += mass;
                    }
                }

                bool unstable = false;
                if (wallTotal > 0 && supportedWallBays * 2 <= wallTotal)
                {
                    unstable = true;
                }
                else if (baseWallTotal >= 3 && supportedBaseWalls * 2 <= baseWallTotal)
                {
                    unstable = true;
                }
                else if (baseWallTotal >= 3 &&
                         supportedBaseWalls > 0 &&
                         supportedBaseWalls < baseWallTotal &&
                         totalNonPlinthMass > 0f)
                {
                    float cx = sumMassX / totalNonPlinthMass;
                    float cz = sumMassZ / totalNonPlinthMass;
                    if (cx < baseMinX - CenterOfMassOverhangMarginM ||
                        cx > baseMaxX + CenterOfMassOverhangMarginM ||
                        cz < baseMinZ - CenterOfMassOverhangMarginM ||
                        cz > baseMaxZ + CenterOfMassOverhangMarginM)
                    {
                        unstable = true;
                    }
                }

                if (!unstable)
                {
                    break;
                }

                ulong cascadeStrip = interiorCoreMask | roofMask | floorSlabMask | (wallMask & ~supportedBaseWallMask);
                if ((alive & cascadeStrip) == 0UL)
                {
                    break;
                }

                alive &= ~cascadeStrip;
                supported = FloodSupportedZones(zones, alive, b.GroundAnchoredMask);
            }

            return collapsedMask | (allMask & ~supported);
        }

        private static ulong FloodSupportedZones(ReadOnlySpan<CgaZoneMeta> zones, ulong alive, ulong groundAnchoredMask)
        {
            int n = zones.Length;
            ulong supported = alive & groundAnchoredMask;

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
                    bool stands;
                    if (zones[i].Kind is CgaZoneKind.FloorSlab or CgaZoneKind.RoofSegment)
                    {
                        int supTotal = BitOperations.PopCount(zones[i].SupportMask);
                        int supAlive = BitOperations.PopCount(zones[i].SupportMask & supported);
                        stands = supTotal > 0 && supAlive * 2 > supTotal;
                    }
                    else
                    {
                        ulong effSupport = zones[i].Kind == CgaZoneKind.WallBay && (zones[i].SupportMask & ~groundAnchoredMask) != 0UL
                            ? (zones[i].SupportMask & ~groundAnchoredMask)
                            : zones[i].SupportMask;
                        stands = (effSupport & supported) != 0;
                    }
                    if (stands)
                    {
                        supported |= bit;
                        changed = true;
                    }
                }
            }

            return supported;
        }

        /// <summary>
        /// Evaluates which quadrants (bits 0..3 = NW/NE/SE/SW) of <paramref name="slabZoneIdx"/> have
        /// lost all perimeter WallBay bearing support (either via CollapsedMask or bayBearingIntegrity &lt; WallBayBearingFailureThreshold).
        /// </summary>
        public byte EvaluateSlabQuadrantSupport(
            ushort buildingId,
            int slabZoneIdx,
            ulong collapsedMask,
            ReadOnlySpan<float> bayBearingIntegrity)
        {
            if (buildingId >= _constructiveTopologies.Length)
            {
                return 0;
            }
            if (!_constructiveTopologies[buildingId].TryGetSlabMeta((byte)slabZoneIdx, out var slabMeta))
            {
                return 0;
            }

            // Build bitmask of bays still providing structural bearing
            ulong bearingBays = ~collapsedMask;
            int n = Math.Min(bayBearingIntegrity.Length, 64);
            for (int z = 0; z < n; z++)
            {
                if (bayBearingIntegrity[z] < WallBayBearingFailureThreshold)
                {
                    bearingBays &= ~(1UL << z);
                }
            }

            byte unsupportedQuadMask = 0;
            int qCount = Math.Clamp((int)slabMeta.QuadCount, 1, 4);
            for (int q = 0; q < qCount; q++)
            {
                ulong reqMask = slabMeta.GetQuadBayMask(q);
                if (reqMask != 0UL && (reqMask & bearingBays) == 0UL)
                {
                    unsupportedQuadMask |= (byte)(1 << q);
                }
            }
            return unsupportedQuadMask;
        }

        public bool ValidateSupportDag(ushort buildingId, out bool hasCycle, out bool allReachGround)
        {
            ref readonly var b = ref _buildings[buildingId];
            int n = b.ZoneCount;
            if (n == 0)
            {
                hasCycle = false;
                allReachGround = true;
                return true;
            }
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
                if (zCnt > 64)
                {
                    throw new InvalidDataException($"RCGA building {bid} invalid zoneCount={zCnt} (must be 0..64) in '{sourceName}'.");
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
