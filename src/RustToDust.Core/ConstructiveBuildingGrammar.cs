using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace RustToDust.Core;

public enum ConstructiveMemberKind : byte
{
    WallCell = 0,
    CornerQuoinColumn = 1,
    FramedWindowUnit = 2,
    FloorSlabQuadrant = 3,
}

public enum ConstructiveFacadeStyle : byte
{
    HeritageOldTown = 0,
    SwissCrepis = 1,
    VissigenConcrete = 2,
    IndustrialSteel = 3,
}

[Flags]
public enum ConstructiveStructuralFlags : byte
{
    None = 0,
    IsExterior = 1 << 0,
    IsMultiEdge = 1 << 1,
    HasCustomWindowOverride = 1 << 2,
    ArchArcade = 1 << 3,
}

public enum ConstructivePrimRole : byte
{
    WallStone = 0,
    CornerQuoinWingA = 1,
    CornerQuoinWingB = 2,
    WindowSill = 3,
    WindowLeftJamb = 4,
    WindowRightJamb = 5,
    WindowLintel = 6,
    WindowSpandrel = 7,
    WindowGlass = 8,
    WindowShutter = 9,
    SlabPlateUpper = 10,
    SlabPlateLower = 11,
    SlabJoistRib = 12,
}

public readonly record struct ConstructiveWallProfile(
    float OutAx,
    float OutAz,
    float OutBx,
    float OutBz,
    float UMinInnerDelta,
    float UMaxInnerDelta,
    float WallThickM,
    ushort CornerMinVertexId,
    ushort CornerMaxVertexId,
    byte ProcWinCols,
    ConstructiveStructuralFlags StructuralFlags);

public readonly record struct ConstructiveZoneSegRef(
    ushort BuildingId,
    byte ZoneIndex,
    byte SegIndex,
    ushort ProfileIdx,
    byte WinOverrideLocalIdx,
    ConstructiveStructuralFlags Flags,
    float YBot,
    float YTop);

public readonly record struct ConstructiveWinOverride(
    ushort BuildingId,
    byte ZoneIndex,
    byte SegIndex,
    byte WinCount,
    byte ShutterMask,
    ushort Flags,
    float WinW,
    float WinH,
    float SillRelY,
    float LintelH);

public readonly record struct ConstructiveFloorSlabMeta(
    ushort BuildingId,
    byte ZoneIndex,
    byte QuadCount,
    float ThicknessM,
    ulong QuadBayMask0,
    ulong QuadBayMask1,
    ulong QuadBayMask2,
    ulong QuadBayMask3)
{
    public ulong GetQuadBayMask(int quadIndex) => quadIndex switch
    {
        0 => QuadBayMask0,
        1 => QuadBayMask1,
        2 => QuadBayMask2,
        3 => QuadBayMask3,
        _ => 0UL,
    };
}

public readonly record struct CornerQuoinNode(
    ushort BuildingId,
    ushort CornerVertexId,
    ushort QuoinIndex,
    byte ZoneA,
    byte SegA,
    bool AIsMaxEnd,
    byte ZoneB,
    byte SegB,
    bool BIsMaxEnd,
    Vector3 CornerOuterXz,
    Vector3 WingADir,
    Vector3 WingAOut,
    Vector3 WingBDir,
    Vector3 WingBOut,
    float YBot,
    float YTop,
    float WingAThickM,
    float WingBThickM);

public readonly record struct WindowApertureSpec(
    float U0,
    float U1,
    float Y0,
    float Y1,
    float SillY0,
    float LintelY1,
    bool HasShutterLeft,
    bool HasShutterRight);

public readonly record struct BalconySpanSpec(
    float U0,
    float U1,
    float SlabY0,
    float SlabY1,
    float RailTopY1);

/// <summary>
/// Single-source oriented primitive box in world space shared identically across
/// Core raycasts, static Box3D collision meshes, and pooled MultiMesh rendering.
/// Origin is the (0,0,0) corner; points span Origin + [0..SizeU]*AxisU + [0..SizeV]*AxisV + [0..SizeW]*AxisW.
/// </summary>
public readonly record struct ConstructiveObb(
    byte PrimId,
    ConstructivePrimRole Role,
    Vector3 Origin,
    Vector3 AxisU,
    Vector3 AxisV,
    Vector3 AxisW,
    float SizeU,
    float SizeV,
    float SizeW)
{
    public Vector3 Center => Origin + AxisU * (0.5f * SizeU) + AxisV * (0.5f * SizeV) + AxisW * (0.5f * SizeW);

    public bool IsValid => SizeU >= 0.02f && SizeV >= 0.02f && SizeW >= 0.02f;

    public bool IsRightHanded => Vector3.Dot(Vector3.Cross(AxisU, AxisV), AxisW) > 0f;
}

public readonly record struct ConstructiveLocalBox(
    byte PrimId,
    ConstructivePrimRole Role,
    float U0,
    float U1,
    float Y0,
    float Y1,
    float D0,
    float D1)
{
    public bool IsValid => (U1 - U0) >= 0.02f && (Y1 - Y0) >= 0.02f && (D1 - D0) >= 0.02f;
}

public readonly record struct FloorSlabTopTri(
    float X0,
    float Z0,
    float X1,
    float Z1,
    float X2,
    float Z2,
    byte BoundaryEdgeMask = 0b111);

public sealed class FloorSlabZoneGeometry
{
    internal readonly record struct TriBoundsXZ(float MinX, float MaxX, float MinZ, float MaxZ);
    private const int SpatialGridRes = 16;

    private readonly TriBoundsXZ[] _triBounds;
    private readonly int[]?[]? _gridCells;
    private readonly float _gridMinX;
    private readonly float _gridMinZ;
    private readonly float _gridInvW;
    private readonly float _gridInvH;

    public FloorSlabZoneGeometry(
        FloorSlabTopTri[] topTris,
        Vector3 boundsMin,
        Vector3 boundsMax,
        bool isRectFallback = false,
        bool boundaryEdgesPrecomputed = false)
    {
        TopTris = boundaryEdgesPrecomputed ? topTris : ComputeBoundaryEdgeMasks(topTris);
        BoundsMin = boundsMin;
        BoundsMax = boundsMax;
        CenterX = 0.5f * (boundsMin.X + boundsMax.X);
        CenterZ = 0.5f * (boundsMin.Z + boundsMax.Z);
        IsRectFallback = isRectFallback;

        int len = TopTris.Length;
        _triBounds = new TriBoundsXZ[len];
        float gMinX = boundsMin.X;
        float gMaxX = boundsMax.X;
        float gMinZ = boundsMin.Z;
        float gMaxZ = boundsMax.Z;
        for (int i = 0; i < len; i++)
        {
            ref readonly var t = ref TopTris[i];
            float minX = MathF.Min(t.X0, MathF.Min(t.X1, t.X2));
            float maxX = MathF.Max(t.X0, MathF.Max(t.X1, t.X2));
            float minZ = MathF.Min(t.Z0, MathF.Min(t.Z1, t.Z2));
            float maxZ = MathF.Max(t.Z0, MathF.Max(t.Z1, t.Z2));
            _triBounds[i] = new TriBoundsXZ(minX, maxX, minZ, maxZ);
            if (minX < gMinX) gMinX = minX;
            if (maxX > gMaxX) gMaxX = maxX;
            if (minZ < gMinZ) gMinZ = minZ;
            if (maxZ > gMaxZ) gMaxZ = maxZ;
        }

        _gridMinX = gMinX;
        _gridMinZ = gMinZ;
        float spanX = gMaxX - gMinX;
        float spanZ = gMaxZ - gMinZ;
        if (len > 8 && spanX > 1e-4f && spanZ > 1e-4f)
        {
            _gridInvW = SpatialGridRes / spanX;
            _gridInvH = SpatialGridRes / spanZ;
            var buckets = new List<int>?[SpatialGridRes * SpatialGridRes];
            for (int i = 0; i < len; i++)
            {
                ref readonly var b = ref _triBounds[i];
                int cx0 = Math.Clamp((int)MathF.Floor((b.MinX - _gridMinX) * _gridInvW), 0, SpatialGridRes - 1);
                int cx1 = Math.Clamp((int)MathF.Floor((b.MaxX - _gridMinX) * _gridInvW), 0, SpatialGridRes - 1);
                int cz0 = Math.Clamp((int)MathF.Floor((b.MinZ - _gridMinZ) * _gridInvH), 0, SpatialGridRes - 1);
                int cz1 = Math.Clamp((int)MathF.Floor((b.MaxZ - _gridMinZ) * _gridInvH), 0, SpatialGridRes - 1);
                for (int cz = cz0; cz <= cz1; cz++)
                {
                    int row = cz * SpatialGridRes;
                    for (int cx = cx0; cx <= cx1; cx++)
                    {
                        (buckets[row + cx] ??= new List<int>(4)).Add(i);
                    }
                }
            }
            var cells = new int[]?[SpatialGridRes * SpatialGridRes];
            for (int c = 0; c < cells.Length; c++)
            {
                if (buckets[c] is { Count: > 0 } list)
                {
                    cells[c] = list.ToArray();
                }
            }
            _gridCells = cells;
        }
    }

    public FloorSlabTopTri[] TopTris { get; }
    internal ReadOnlySpan<TriBoundsXZ> TriBounds => _triBounds;
    public Vector3 BoundsMin { get; }
    public Vector3 BoundsMax { get; }
    public float CenterX { get; }
    public float CenterZ { get; }
    public bool IsRectFallback { get; }

    public static FloorSlabZoneGeometry FromBoundsFallback(in CgaZoneMeta slabZone)
    {
        float x0 = slabZone.BoundsMin.X, z0 = slabZone.BoundsMin.Z;
        float x1 = slabZone.BoundsMax.X, z1 = slabZone.BoundsMax.Z;
        var tris = new[]
        {
            new FloorSlabTopTri(x0, z0, x0, z1, x1, z1, 0b011),
            new FloorSlabTopTri(x0, z0, x1, z1, x1, z0, 0b110),
        };
        return new FloorSlabZoneGeometry(tris, slabZone.BoundsMin, slabZone.BoundsMax, isRectFallback: true, boundaryEdgesPrecomputed: true);
    }

    public bool ContainsPointXZ(float x, float z, float eps = 0f)
    {
        if (TopTris.Length == 0)
        {
            return false;
        }
        if (x < BoundsMin.X - eps || x > BoundsMax.X + eps || z < BoundsMin.Z - eps || z > BoundsMax.Z + eps)
        {
            return false;
        }
        float epsSq = eps <= 0f ? 1e-10f : eps * eps;
        if (_gridCells is not null)
        {
            int cx0 = Math.Clamp((int)MathF.Floor((x - eps - _gridMinX) * _gridInvW), 0, SpatialGridRes - 1);
            int cx1 = Math.Clamp((int)MathF.Floor((x + eps - _gridMinX) * _gridInvW), 0, SpatialGridRes - 1);
            int cz0 = Math.Clamp((int)MathF.Floor((z - eps - _gridMinZ) * _gridInvH), 0, SpatialGridRes - 1);
            int cz1 = Math.Clamp((int)MathF.Floor((z + eps - _gridMinZ) * _gridInvH), 0, SpatialGridRes - 1);
            if (cx0 == cx1 && cz0 == cz1)
            {
                int[]? cell = _gridCells[cz0 * SpatialGridRes + cx0];
                if (cell is null) return false;
                for (int ci = 0; ci < cell.Length; ci++)
                {
                    int ti = cell[ci];
                    ref readonly var tb = ref _triBounds[ti];
                    if (x < tb.MinX - eps || x > tb.MaxX + eps || z < tb.MinZ - eps || z > tb.MaxZ + eps)
                    {
                        continue;
                    }
                    if (PointToTriDistanceSqXZ(x, z, in TopTris[ti]) <= epsSq)
                    {
                        return true;
                    }
                }
                return false;
            }
            for (int cz = cz0; cz <= cz1; cz++)
            {
                int row = cz * SpatialGridRes;
                for (int cx = cx0; cx <= cx1; cx++)
                {
                    int[]? cell = _gridCells[row + cx];
                    if (cell is null) continue;
                    for (int ci = 0; ci < cell.Length; ci++)
                    {
                        int ti = cell[ci];
                        ref readonly var tb = ref _triBounds[ti];
                        if (x < tb.MinX - eps || x > tb.MaxX + eps || z < tb.MinZ - eps || z > tb.MaxZ + eps)
                        {
                            continue;
                        }
                        if (PointToTriDistanceSqXZ(x, z, in TopTris[ti]) <= epsSq)
                        {
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        for (int i = 0; i < TopTris.Length; i++)
        {
            ref readonly var tb = ref _triBounds[i];
            if (x < tb.MinX - eps || x > tb.MaxX + eps || z < tb.MinZ - eps || z > tb.MaxZ + eps)
            {
                continue;
            }
            if (PointToTriDistanceSqXZ(x, z, in TopTris[i]) <= epsSq)
            {
                return true;
            }
        }
        return false;
    }

    internal bool ContainsPointXZInSubset(float x, float z, float eps, scoped ReadOnlySpan<int> subset)
    {
        if (x < BoundsMin.X - eps || x > BoundsMax.X + eps || z < BoundsMin.Z - eps || z > BoundsMax.Z + eps)
        {
            return false;
        }
        float epsSq = eps <= 0f ? 1e-10f : eps * eps;
        for (int ci = 0; ci < subset.Length; ci++)
        {
            int ti = subset[ci];
            ref readonly var tb = ref _triBounds[ti];
            if (x < tb.MinX - eps || x > tb.MaxX + eps || z < tb.MinZ - eps || z > tb.MaxZ + eps)
            {
                continue;
            }
            if (PointToTriDistanceSqXZ(x, z, in TopTris[ti]) <= epsSq)
            {
                return true;
            }
        }
        return false;
    }

    public bool IsQuadEmpty(byte quadIndex)
    {
        ConstructiveGeometryKernel.GetFloorSlabQuadRectXZ(BoundsMin, BoundsMax, quadIndex, out float qx0, out float qz0, out float qx1, out float qz1);
        Span<Vector2> poly = stackalloc Vector2[8];
        Span<bool> ext = stackalloc bool[8];
        float totalArea = 0f;
        for (int i = 0; i < TopTris.Length; i++)
        {
            int n = ConstructiveGeometryKernel.ClipTopTriToRectXZ(in TopTris[i], qx0, qz0, qx1, qz1, poly, ext);
            if (n >= 3)
            {
                totalArea += MathF.Abs(ConstructiveGeometryKernel.SignedAreaXZ(poly.Slice(0, n)));
                if (totalArea >= 1e-3f)
                {
                    return false;
                }
            }
        }
        return true;
    }

    public bool TryGetQuadInteriorPoint(byte quadIndex, out Vector2 ptXZ)
    {
        ConstructiveGeometryKernel.GetFloorSlabQuadRectXZ(BoundsMin, BoundsMax, quadIndex, out float qx0, out float qz0, out float qx1, out float qz1);
        Span<Vector2> poly = stackalloc Vector2[8];
        Span<bool> ext = stackalloc bool[8];
        float bestArea = 0f;
        Vector2 bestPt = default;
        for (int i = 0; i < TopTris.Length; i++)
        {
            int n = ConstructiveGeometryKernel.ClipTopTriToRectXZ(in TopTris[i], qx0, qz0, qx1, qz1, poly, ext);
            if (n < 3)
            {
                continue;
            }
            float area = MathF.Abs(ConstructiveGeometryKernel.SignedAreaXZ(poly.Slice(0, n)));
            if (area > bestArea)
            {
                Vector2 sum = Vector2.Zero;
                for (int k = 0; k < n; k++) sum += poly[k];
                Vector2 c = sum / n;
                if (ContainsPointXZ(c.X, c.Y, 1e-4f))
                {
                    bestArea = area;
                    bestPt = c;
                }
            }
        }
        ptXZ = bestPt;
        return bestArea > 1e-4f;
    }

    public float DistanceSqToFootprint3D(byte quadIndex, float yMin, float yMax, Vector3 p)
    {
        float dy = 0f;
        if (p.Y < yMin) dy = yMin - p.Y;
        else if (p.Y > yMax) dy = p.Y - yMax;

        ConstructiveGeometryKernel.GetFloorSlabQuadRectXZ(BoundsMin, BoundsMax, quadIndex, out float qx0, out float qz0, out float qx1, out float qz1);
        Span<Vector2> poly = stackalloc Vector2[8];
        Span<bool> ext = stackalloc bool[8];
        float minXzSq = float.MaxValue;
        for (int i = 0; i < TopTris.Length; i++)
        {
            int n = ConstructiveGeometryKernel.ClipTopTriToRectXZ(in TopTris[i], qx0, qz0, qx1, qz1, poly, ext);
            if (n < 3)
            {
                continue;
            }
            for (int k = 1; k + 1 < n; k++)
            {
                float dSq = PointToTriDistanceSqXZ(p.X, p.Z, poly[0], poly[k], poly[k + 1]);
                if (dSq < minXzSq)
                {
                    minXzSq = dSq;
                }
            }
        }
        return minXzSq >= float.MaxValue * 0.5f ? float.MaxValue : minXzSq + dy * dy;
    }

    internal static float PointToTriDistanceSqXZ(float px, float pz, in FloorSlabTopTri t) =>
        PointToTriDistanceSqXZ(px, pz, new Vector2(t.X0, t.Z0), new Vector2(t.X1, t.Z1), new Vector2(t.X2, t.Z2));

    internal static float PointToTriDistanceSqXZ(float px, float pz, Vector2 a, Vector2 b, Vector2 c)
    {
        Vector2 p = new(px, pz);
        Vector2 ab = b - a;
        Vector2 ac = c - a;
        Vector2 ap = p - a;
        float d1 = Vector2.Dot(ab, ap);
        float d2 = Vector2.Dot(ac, ap);
        if (d1 <= 0f && d2 <= 0f) return Vector2.DistanceSquared(p, a);

        Vector2 bp = p - b;
        float d3 = Vector2.Dot(ab, bp);
        float d4 = Vector2.Dot(ac, bp);
        if (d3 >= 0f && d4 <= d3) return Vector2.DistanceSquared(p, b);

        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0f && d1 >= 0f && d3 <= 0f)
        {
            float v = d1 / MathF.Max(1e-12f, d1 - d3);
            return Vector2.DistanceSquared(p, a + v * ab);
        }

        Vector2 cp = p - c;
        float d5 = Vector2.Dot(ab, cp);
        float d6 = Vector2.Dot(ac, cp);
        if (d6 >= 0f && d5 <= d6) return Vector2.DistanceSquared(p, c);

        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0f && d2 >= 0f && d6 <= 0f)
        {
            float w = d2 / MathF.Max(1e-12f, d2 - d6);
            return Vector2.DistanceSquared(p, a + w * ac);
        }

        float va = d3 * d6 - d5 * d4;
        if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
        {
            float w = (d4 - d3) / MathF.Max(1e-12f, (d4 - d3) + (d5 - d6));
            return Vector2.DistanceSquared(p, b + w * (c - b));
        }

        return 0f;
    }

    private static FloorSlabTopTri[] ComputeBoundaryEdgeMasks(FloorSlabTopTri[] raw)
    {
        if (raw.Length == 0)
        {
            return raw;
        }
        var result = new FloorSlabTopTri[raw.Length];
        static bool Near(float ax, float az, float bx, float bz) =>
            MathF.Abs(ax - bx) <= 2e-3f && MathF.Abs(az - bz) <= 2e-3f;
        static bool SharesEdge(in FloorSlabTopTri a, in FloorSlabTopTri b, float sx, float sz, float ex, float ez)
        {
            return (Near(sx, sz, b.X0, b.Z0) && Near(ex, ez, b.X1, b.Z1)) ||
                   (Near(sx, sz, b.X1, b.Z1) && Near(ex, ez, b.X0, b.Z0)) ||
                   (Near(sx, sz, b.X1, b.Z1) && Near(ex, ez, b.X2, b.Z2)) ||
                   (Near(sx, sz, b.X2, b.Z2) && Near(ex, ez, b.X1, b.Z1)) ||
                   (Near(sx, sz, b.X2, b.Z2) && Near(ex, ez, b.X0, b.Z0)) ||
                   (Near(sx, sz, b.X0, b.Z0) && Near(ex, ez, b.X2, b.Z2));
        }
        for (int i = 0; i < raw.Length; i++)
        {
            ref readonly var t = ref raw[i];
            bool e0Ext = true, e1Ext = true, e2Ext = true;
            for (int j = 0; j < raw.Length; j++)
            {
                if (i == j) continue;
                ref readonly var o = ref raw[j];
                if (e0Ext && SharesEdge(in t, in o, t.X0, t.Z0, t.X1, t.Z1)) e0Ext = false;
                if (e1Ext && SharesEdge(in t, in o, t.X1, t.Z1, t.X2, t.Z2)) e1Ext = false;
                if (e2Ext && SharesEdge(in t, in o, t.X2, t.Z2, t.X0, t.Z0)) e2Ext = false;
                if (!e0Ext && !e1Ext && !e2Ext) break;
            }
            byte mask = (byte)((e0Ext ? 1 : 0) | (e1Ext ? 2 : 0) | (e2Ext ? 4 : 0));
            result[i] = t with { BoundaryEdgeMask = mask };
        }
        return result;
    }
}

public sealed class ConstructiveBuildingTopology
{
    public static readonly ConstructiveBuildingTopology Empty = new(
        0,
        Array.Empty<ConstructiveZoneSegRef>(),
        Array.Empty<ConstructiveWinOverride>(),
        Array.Empty<ConstructiveFloorSlabMeta>(),
        Array.Empty<CornerQuoinNode>());

    public ConstructiveBuildingTopology(
        ushort buildingId,
        ConstructiveZoneSegRef[] segRefs,
        ConstructiveWinOverride[] winOverrides,
        ConstructiveFloorSlabMeta[] slabs,
        CornerQuoinNode[] cornerQuoins)
    {
        BuildingId = buildingId;
        SegRefs = segRefs;
        WinOverrides = winOverrides;
        Slabs = slabs;
        CornerQuoins = cornerQuoins;
    }

    public ushort BuildingId { get; }
    public ConstructiveZoneSegRef[] SegRefs { get; }
    public ConstructiveWinOverride[] WinOverrides { get; }
    public ConstructiveFloorSlabMeta[] Slabs { get; }
    public CornerQuoinNode[] CornerQuoins { get; }

    public bool TryGetSlabMeta(byte zoneIndex, out ConstructiveFloorSlabMeta meta)
    {
        for (int i = 0; i < Slabs.Length; i++)
        {
            if (Slabs[i].ZoneIndex == zoneIndex)
            {
                meta = Slabs[i];
                return true;
            }
        }
        meta = default;
        return false;
    }

    public bool TryGetWinOverride(byte zoneIndex, byte segIndex, out ConstructiveWinOverride ovr)
    {
        for (int i = 0; i < WinOverrides.Length; i++)
        {
            if (WinOverrides[i].ZoneIndex == zoneIndex && WinOverrides[i].SegIndex == segIndex)
            {
                ovr = WinOverrides[i];
                return true;
            }
        }
        ovr = default;
        return false;
    }

    public bool TryGetQuoinNode(ushort quoinIndex, out CornerQuoinNode node)
    {
        if (quoinIndex < CornerQuoins.Length)
        {
            node = CornerQuoins[quoinIndex];
            return true;
        }
        node = default;
        return false;
    }
}

public readonly record struct ConstructiveMaterialProfile(
    float DamageThreshold,
    float BondMul,
    bool HasLimeMortar,
    bool HasRebarCage)
{
    public static ConstructiveMaterialProfile ForClass(CgaMaterialClass mc) => mc switch
    {
        CgaMaterialClass.FortressStone => new(60f, 1.00f, HasLimeMortar: true, HasRebarCage: false),
        CgaMaterialClass.Masonry => new(48f, 0.72f, HasLimeMortar: true, HasRebarCage: false),
        CgaMaterialClass.Concrete => new(75f, 1.45f, HasLimeMortar: false, HasRebarCage: true),
        CgaMaterialClass.Steel => new(42f, 0.55f, HasLimeMortar: false, HasRebarCage: false),
        CgaMaterialClass.TimberOrGlass => new(28f, 0.48f, HasLimeMortar: false, HasRebarCage: false),
        _ => new(60f, 1.00f, HasLimeMortar: true, HasRebarCage: false),
    };
}

public static class ConstructiveKitCatalog
{
    public const ushort CornerVertexUnmappedIntact = 0xFFFE;
    public const ushort CornerVertexOpen = 0xFFFF;
    public const ushort QuoinIndexNone = 0xFFFF;
    public const int MaxCornerQuoinsPerBuilding = 512;
    public const float CornerQuoinSpanM = 0.62f;
    public const int CornerQuoinPrimitiveCount = 32;
    public const int FramedWindowPrimitiveCount = 48;
    public const int FloorSlabQuadPrimitiveCount = 36;
    public const float BacksteinBrickShaderTintClass = 0.42f;
    public const float ConcreteShaderTintClass = 0.50f;
    public const float SteelShaderTintClass = 0.58f;
    public const float RebarShaderTintClass = 0.66f;
    public const float TimberShaderTintClass = 0.75f;
    public const float GlassShaderTintClass = 1.00f;

    /// <summary>
    /// Cut 18b-2b: Live runtime blast decomposition enabled city-wide across ALL WallBay and FloorSlab
    /// constructive zones (FortressStone, Concrete, Masonry, Steel, TimberOrGlass).
    /// </summary>
    public static bool IsZoneEnabledForLiveBreach(in CgaBuildingMeta bldg, in CgaZoneMeta zone)
    {
        _ = bldg;
        return zone.Kind == CgaZoneKind.WallBay || zone.Kind == CgaZoneKind.FloorSlab;
    }

    /// <summary>
    /// Encodes shader tint class for fortress_breach_stone.gdshader INSTANCE_CUSTOM.w:
    ///   0.00          = Valere FortressStone (dressed valere_albedo_tex + schist quarry)
    ///   0.06 .. 0.312 = Facade plaster/masonry matching exact Sion wall palette ID (0..28) via 0.06 + pal * 0.009
    ///   0.35          = Dressed limestone trim (window sill, lintel, corner quoins)
    ///   0.42          = Backstein brick (Layer 3)
    ///   0.50          = Reinforced concrete / floor slab (Layer 4)
    ///   0.58          = Corrugated steel cladding (Layer 5)
    ///   0.66          = Exposed concrete rebar lattice
    ///   0.75          = Weathered timber / shutter / beam (Layer 9)
    ///   1.00          = Shattered window glass
    /// </summary>
    public static float GetShaderMaterialTintClass(CgaMaterialClass matClass, ConstructivePrimRole role, int wallPaletteId = -1)
    {
        return role switch
        {
            ConstructivePrimRole.WindowGlass => GlassShaderTintClass,
            ConstructivePrimRole.WindowShutter => TimberShaderTintClass,
            ConstructivePrimRole.SlabPlateUpper or ConstructivePrimRole.SlabPlateLower or ConstructivePrimRole.SlabJoistRib =>
                matClass switch
                {
                    CgaMaterialClass.Steel => SteelShaderTintClass,
                    CgaMaterialClass.TimberOrGlass => TimberShaderTintClass,
                    _ => ConcreteShaderTintClass,
                },
            ConstructivePrimRole.WindowLintel or ConstructivePrimRole.WindowSill or
            ConstructivePrimRole.CornerQuoinWingA or ConstructivePrimRole.CornerQuoinWingB =>
                matClass switch
                {
                    CgaMaterialClass.FortressStone => 0.00f,
                    CgaMaterialClass.Concrete => ConcreteShaderTintClass,
                    CgaMaterialClass.Steel => SteelShaderTintClass,
                    CgaMaterialClass.TimberOrGlass => TimberShaderTintClass,
                    _ => 0.35f,
                },
            _ => matClass switch
            {
                CgaMaterialClass.FortressStone => 0.00f,
                CgaMaterialClass.Concrete => ConcreteShaderTintClass,
                CgaMaterialClass.Steel => SteelShaderTintClass,
                CgaMaterialClass.TimberOrGlass => TimberShaderTintClass,
                _ => (wallPaletteId >= 0 && wallPaletteId <= 28)
                    ? EncodeOldTownFacadePaletteTint(wallPaletteId)
                    : BacksteinBrickShaderTintClass,
            },
        };
    }

    public static float EncodeOldTownFacadePaletteTint(int wallPaletteId)
    {
        int pal = Math.Clamp(wallPaletteId, 0, 28);
        return 0.06f + pal * 0.009f;
    }

    public static ConstructiveFacadeStyle ClassifyFacadeStyle(
        CgaMicroZone microZone,
        CgaMaterialClass matClass,
        int wallPaletteId)
    {
        if (matClass == CgaMaterialClass.Steel || wallPaletteId is 9 or 20 or 23)
        {
            return ConstructiveFacadeStyle.IndustrialSteel;
        }
        if (matClass == CgaMaterialClass.Concrete || wallPaletteId is 7 or 8)
        {
            return ConstructiveFacadeStyle.VissigenConcrete;
        }
        if (matClass == CgaMaterialClass.FortressStone ||
            wallPaletteId is 0 or 1 or 10 or 19 or 25 or 26)
        {
            return ConstructiveFacadeStyle.HeritageOldTown;
        }
        if (microZone == CgaMicroZone.OldTown)
        {
            return ConstructiveFacadeStyle.HeritageOldTown;
        }
        if (wallPaletteId is >= 2 and <= 6)
        {
            return ConstructiveFacadeStyle.SwissCrepis;
        }
        return microZone is CgaMicroZone.Suburban or CgaMicroZone.Clavau or CgaMicroZone.Civic
            ? ConstructiveFacadeStyle.SwissCrepis
            : ConstructiveFacadeStyle.HeritageOldTown;
    }

    /// <summary>
    /// Single-source COLOR.g 8-bit packer shared across RCGA tile meshes, breached patch quads,
    /// articulation geometry, LOD2 meshes, and shaders:
    ///   bits 0..4: pal_id (0..31)
    ///   bit  5:    has_win (0..1)
    ///   bits 6..7: facade_style (0..3: HeritageOldTown, SwissCrepis, VissigenConcrete, IndustrialSteel)
    /// Max packed byte is 31 + 32 + 192 = 255 (exact lossless 8-bit round-trip, zero overflow).
    /// </summary>
    public static float PackPaletteColorG(int paletteId, bool hasWindows, ConstructiveFacadeStyle facadeStyle)
    {
        int pal = Math.Clamp(paletteId, 0, 31);
        int bitWin = hasWindows ? 32 : 0;
        int styleBits = ((int)facadeStyle & 3) << 6;
        return (pal | bitWin | styleBits) / 255f;
    }

    public static void UnpackPaletteColorG(
        float colorG,
        out int paletteId,
        out bool hasWindows,
        out ConstructiveFacadeStyle facadeStyle)
    {
        int raw = Math.Clamp((int)MathF.Round(colorG * 255f), 0, 255);
        paletteId = raw & 31;
        hasWindows = ((raw >> 5) & 1) != 0;
        facadeStyle = (ConstructiveFacadeStyle)((raw >> 6) & 3);
    }

    public static int GetPrimitiveCountForKind(ConstructiveMemberKind kind) => kind switch
    {
        ConstructiveMemberKind.WallCell => WallAssemblyRecipe.ExpectedPrimitiveCount,
        ConstructiveMemberKind.CornerQuoinColumn => CornerQuoinPrimitiveCount,
        ConstructiveMemberKind.FramedWindowUnit => FramedWindowPrimitiveCount,
        ConstructiveMemberKind.FloorSlabQuadrant => FloorSlabQuadPrimitiveCount,
        _ => WallAssemblyRecipe.ExpectedPrimitiveCount,
    };
}

/// <summary>
/// Single-authority cell grid for a WallBaySegment:
/// - Procedural-window segments (!hasWinOverride &amp;&amp; ProcWinCols &gt; 0) align 1:1 with sion_building.gdshader
///   columns (colW = spanU / ProcWinCols anchored at seg.UMin) and normalized stories
///   (effStoryH = spanY / ComputeProceduralStoryCount(spanY) anchored at seg.YBot)
///   so every bay has an integer number of complete stories with ZERO chopped stub rows,
///   and breaching a window replaces one exact shader column/story with ZERO sliced neighboring windows.
/// - All other segments (FortressStone, solid masonry, geometric-window overrides) use standard 2.0 m x 2.0 m cells.
/// </summary>
public readonly record struct SegmentCellGrid(
    float UOrigin,
    float CellW,
    float YOrigin,
    float CellH,
    bool IsProcWindowAligned)
{
    public const float ProceduralStoryHeightM = 3.1f;
    public const float MinProceduralWindowBayHeightM = 1.8f;

    public static int ComputeProceduralStoryCount(float spanY)
        => Math.Max(1, (int)MathF.Round(spanY / ProceduralStoryHeightM));

    public static SegmentCellGrid Default2m => new(0f, ConstructiveGeometryKernel.CellWidthM, 0f, ConstructiveGeometryKernel.CellHeightM, false);

    public static SegmentCellGrid ForSegment(
        in WallBaySegment seg,
        in ConstructiveWallProfile profile,
        bool hasWinOverride,
        float? plinthClearY = null,
        bool allowProceduralWindows = true)
    {
        float visYBot = plinthClearY.HasValue ? MathF.Max(seg.YBot, plinthClearY.Value) : seg.YBot;
        float spanU = seg.UMax - seg.UMin;
        float spanY = seg.YTop - visYBot;
        if (!hasWinOverride && allowProceduralWindows && profile.ProcWinCols > 0 && spanU >= 1.6f && spanY >= MinProceduralWindowBayHeightM)
        {
            int nStories = ComputeProceduralStoryCount(spanY);
            return new SegmentCellGrid(
                UOrigin: seg.UMin,
                CellW: spanU / profile.ProcWinCols,
                YOrigin: visYBot,
                CellH: spanY / nStories,
                IsProcWindowAligned: true);
        }
        return Default2m;
    }

    public void GetCellBoundsU(short cu, out float u0, out float u1)
    {
        u0 = UOrigin + cu * CellW;
        u1 = u0 + CellW;
    }

    public void GetCellBoundsY(in WallBaySegment seg, short cv, out float y0, out float y1)
    {
        y0 = MathF.Max(YOrigin + cv * CellH, seg.YBot);
        y1 = MathF.Min(YOrigin + (cv + 1) * CellH, seg.YTop);
    }

    public short UToCell(float u) => (short)MathF.Floor((u - UOrigin) / CellW);

    public short YToCell(float y) => (short)MathF.Floor((y - YOrigin) / CellH);

    public void GetCellRange(in WallBaySegment seg, out short minCu, out short maxCu, out short minCv, out short maxCv)
    {
        float uMinAll = MathF.Min(seg.UMin, seg.UMinInner);
        float uMaxAll = MathF.Max(seg.UMax, seg.UMaxInner);
        minCu = (short)MathF.Floor((uMinAll - UOrigin) / CellW);
        maxCu = (short)MathF.Floor((uMaxAll - UOrigin - 1e-4f) / CellW);
        minCv = (short)MathF.Floor((seg.YBot - YOrigin) / CellH);
        maxCv = (short)MathF.Floor((seg.YTop - YOrigin - 1e-4f) / CellH);
    }

    public bool OverlapsCell(in WallBaySegment seg, short cu, short cv)
    {
        GetCellBoundsU(cu, out float cu0, out float cu1);
        GetCellBoundsY(in seg, cv, out float cy0, out float cy1);
        if (cy1 - cy0 < 0.02f)
        {
            return false;
        }
        float uMinAll = MathF.Min(seg.UMin, seg.UMinInner);
        float uMaxAll = MathF.Max(seg.UMax, seg.UMaxInner);
        return cu1 > uMinAll + 0.02f && cu0 < uMaxAll - 0.02f;
    }
}

/// <summary>
/// Single-source geometric kernel shared by Core raycasts, static Box3D tile collision,
/// and Godot client MultiMesh / patch rendering (< 1 cm parity invariant).
/// </summary>
public static class ConstructiveGeometryKernel
{
    public const float CellWidthM = 2.0f;
    public const float CellHeightM = 2.0f;

    public static WallBaySegment BuildWallBaySegment(
        byte segIndex,
        in ConstructiveWallProfile profile,
        float yBot,
        float yTop)
    {
        float dx = profile.OutBx - profile.OutAx;
        float dz = profile.OutBz - profile.OutAz;
        float len = MathF.Sqrt(dx * dx + dz * dz);
        Vector3 tU = len > 1e-5f ? new Vector3(dx / len, 0f, dz / len) : Vector3.UnitX;
        Vector3 nOut = new(-tU.Z, 0f, tU.X); // Cross(T_U, UnitY)
        var outA = new Vector3(profile.OutAx, 0f, profile.OutAz);
        var outB = new Vector3(profile.OutBx, 0f, profile.OutBz);
        float planeD = Vector3.Dot(outA, nOut);
        float uMin = Vector3.Dot(outA, tU);
        float uMax = Vector3.Dot(outB, tU);
        if (uMax < uMin)
        {
            (uMin, uMax) = (uMax, uMin);
        }
        float uMinInner = uMin + profile.UMinInnerDelta;
        float uMaxInner = uMax + profile.UMaxInnerDelta;
        return new WallBaySegment(
            SegIndex: segIndex,
            T_U: tU,
            N_Out: nOut,
            PlaneD: planeD,
            UMin: uMin,
            UMax: uMax,
            UMinInner: uMinInner,
            UMaxInner: uMaxInner,
            YBot: yBot,
            YTop: yTop,
            WallThicknessM: profile.WallThickM);
    }

    /// <summary>
    /// Single-authority Cut 20a gate for building-level procedural window eligibility.
    /// Excludes Fortress/Ronquoz micro-zones and Industrial/Fortress arch styles while preserving residential/civic/Clavau bays.
    /// </summary>
    public static bool SupportsProceduralWindowsBuilding(CgaMicroZone microZone, CgaArchStyle archStyle) =>
        microZone != CgaMicroZone.Fortress &&
        microZone != CgaMicroZone.Ronquoz &&
        archStyle != CgaArchStyle.Industrial &&
        archStyle != CgaArchStyle.Fortress;

    /// <summary>
    /// Single-authority Cut 20b gate for procedural shader/trim/destructible windows.
    /// Permits crepis palettes (2..6), civic sandstone (26), and Vissigen Concrete (7/8 where ProcWinCols > 0);
    /// Steel and FortressStone always have zero procedural windows.
    /// </summary>
    public static bool SupportsProceduralWindows(byte paletteId, CgaMaterialClass matClass) =>
        matClass switch
        {
            CgaMaterialClass.Steel or CgaMaterialClass.FortressStone => false,
            CgaMaterialClass.Concrete => paletteId is 7 or 8,
            _ => (paletteId >= 2 && paletteId <= 6) || paletteId == 26,
        };

    /// <summary>
    /// Deterministic uncapped (1..255) procedural window column count matching cga_builder.py byte-for-byte.
    /// </summary>
    public static byte ComputeProceduralWindowCols(
        float bayLen,
        float bayH,
        CgaMicroZone microZone,
        CgaArchStyle archStyle,
        CgaMaterialClass matClass,
        int wallPal,
        bool hasGeomWindows,
        float totalWallHeightM = -1f)
    {
        if (hasGeomWindows)
        {
            return 0;
        }
        if (!SupportsProceduralWindowsBuilding(microZone, archStyle))
        {
            return 0;
        }
        if (matClass is CgaMaterialClass.Steel or CgaMaterialClass.FortressStone)
        {
            return 0;
        }
        if (matClass == CgaMaterialClass.Concrete)
        {
            float effWallH = totalWallHeightM < 0f ? bayH : totalWallHeightM;
            if (microZone != CgaMicroZone.Vissigen ||
                effWallH < 8.5f ||
                bayLen < 4.0f ||
                bayH < SegmentCellGrid.MinProceduralWindowBayHeightM ||
                (wallPal != 7 && wallPal != 8))
            {
                return 0;
            }
            return (byte)Math.Clamp((int)MathF.Round(bayLen / 2.5f), 1, 255);
        }
        if (!((wallPal >= 2 && wallPal <= 6) || wallPal == 26))
        {
            return 0;
        }
        if (microZone == CgaMicroZone.Clavau && bayLen < 2.0f)
        {
            return 0;
        }
        if (bayLen < 1.6f || bayH < SegmentCellGrid.MinProceduralWindowBayHeightM)
        {
            return 0;
        }
        return (byte)Math.Clamp((int)MathF.Round(bayLen / 2.5f), 1, 255);
    }

    /// <summary>
    /// Enumerates all window apertures on a WallBaySegment (both geometric HasWindowOpenings and
    /// procedural shader windows).
    /// </summary>
    public static int GetWindowAperturesForSegment(
        in WallBaySegment seg,
        in ConstructiveWallProfile profile,
        bool hasWinOverride,
        in ConstructiveWinOverride winOverride,
        Span<WindowApertureSpec> outSpecs,
        float terrainGroundY = float.NaN,
        float? plinthClearY = null,
        bool allowProceduralWindows = true)
    {
        float bayLen = seg.UMax - seg.UMin;
        float fullBayH = seg.YTop - seg.YBot;
        if (bayLen < 1.2f || fullBayH < 1.5f || outSpecs.IsEmpty)
        {
            return 0;
        }

        int count = 0;
        if (hasWinOverride && winOverride.WinCount > 0)
        {
            int nWin = winOverride.WinCount;
            float stepU = (bayLen - 0.8f) / nWin;
            float wv0 = seg.YBot + winOverride.SillRelY;
            float wv1 = MathF.Min(seg.YTop - 0.20f, wv0 + winOverride.WinH);
            float sillY0 = MathF.Max(seg.YBot + 0.04f, wv0 - 0.12f);
            float lintelY1 = MathF.Min(seg.YTop, wv1 + MathF.Max(0.16f, winOverride.LintelH));
            for (int wi = 0; wi < nWin && count < outSpecs.Length; wi++)
            {
                float uc = seg.UMin + 0.4f + (wi + 0.5f) * stepU;
                float wu0 = uc - winOverride.WinW * 0.5f;
                float wu1 = uc + winOverride.WinW * 0.5f;
                if (wu0 < seg.UMin + 0.25f || wu1 > seg.UMax - 0.25f)
                {
                    continue;
                }
                bool hasShutter = ((winOverride.ShutterMask >> wi) & 1) != 0;
                outSpecs[count++] = new WindowApertureSpec(wu0, wu1, wv0, wv1, sillY0, lintelY1, hasShutter, hasShutter);
            }
            return count;
        }

        float visYBot = plinthClearY.HasValue ? MathF.Max(seg.YBot, plinthClearY.Value) : seg.YBot;
        float bayH = seg.YTop - visYBot;
        if (allowProceduralWindows &&
            profile.ProcWinCols > 0 &&
            bayLen >= 1.6f &&
            bayH >= SegmentCellGrid.MinProceduralWindowBayHeightM)
        {
            int nCols = profile.ProcWinCols;
            float colW = bayLen / nCols;
            int nStories = SegmentCellGrid.ComputeProceduralStoryCount(bayH);
            float effStoryH = bayH / nStories;
            float refGroundY = float.IsFinite(terrainGroundY) ? terrainGroundY : visYBot;
            for (int sv = 0; sv < nStories; sv++)
            {
                float storyY0 = visYBot + sv * effStoryH;
                float hLocalMid = (storyY0 + 0.5f * effStoryH) - refGroundY;
                if (hLocalMid < 0.78f)
                {
                    continue;
                }
                const float u0F = 0.24f;
                const float u1F = 0.76f;
                const float v0F = 0.26f;
                const float v1F = 0.80f;

                float wv0 = storyY0 + v0F * effStoryH;
                float wv1 = storyY0 + v1F * effStoryH;
                if (wv1 - wv0 < 0.35f)
                {
                    continue;
                }
                float sillY0 = MathF.Max(seg.YBot + 0.04f, wv0 - 0.12f);
                float lintelY1 = MathF.Min(seg.YTop, wv1 + 0.20f);
                for (int ci = 0; ci < nCols && count < outSpecs.Length; ci++)
                {
                    float wu0 = seg.UMin + (ci + u0F) * colW;
                    float wu1 = seg.UMin + (ci + u1F) * colW;
                    if (wu1 - wu0 < 0.40f)
                    {
                        continue;
                    }
                    outSpecs[count++] = new WindowApertureSpec(wu0, wu1, wv0, wv1, sillY0, lintelY1, false, false);
                }
            }
        }

        return count;
    }

    /// <summary>
    /// Checks whether a grid cell (cellU, cellV) on <paramref name="seg"/> overlaps a
    /// geometric or procedural window aperture in O(1), returning the window spec for FramedWindowUnit.
    /// </summary>
    public static bool TryGetWindowApertureForCell(
        in WallBaySegment seg,
        in ConstructiveWallProfile profile,
        bool hasWinOverride,
        in ConstructiveWinOverride winOverride,
        short cellU,
        short cellV,
        float cw,
        float ch,
        out WindowApertureSpec cellAperture,
        float terrainGroundY = float.NaN,
        float? plinthClearY = null,
        bool allowProceduralWindows = true)
    {
        var grid = SegmentCellGrid.ForSegment(in seg, in profile, hasWinOverride, plinthClearY, allowProceduralWindows);
        if (!grid.IsProcWindowAligned)
        {
            grid = new SegmentCellGrid(0f, cw, 0f, ch, false);
        }
        return TryGetWindowApertureForCell(in seg, in profile, hasWinOverride, in winOverride, in grid, cellU, cellV, out cellAperture, terrainGroundY, plinthClearY, allowProceduralWindows);
    }

    public static bool TryGetWindowApertureForCell(
        in WallBaySegment seg,
        in ConstructiveWallProfile profile,
        bool hasWinOverride,
        in ConstructiveWinOverride winOverride,
        in SegmentCellGrid grid,
        short cellU,
        short cellV,
        out WindowApertureSpec cellAperture,
        float terrainGroundY = float.NaN,
        float? plinthClearY = null,
        bool allowProceduralWindows = true)
    {
        cellAperture = default;
        if (!hasWinOverride && (!allowProceduralWindows || profile.ProcWinCols == 0))
        {
            return false;
        }

        float bayLen = seg.UMax - seg.UMin;
        float fullBayH = seg.YTop - seg.YBot;
        if (bayLen < 1.2f || fullBayH < 1.5f)
        {
            return false;
        }

        grid.GetCellBoundsU(cellU, out float rawU0, out float rawU1);
        grid.GetCellBoundsY(in seg, cellV, out float cy0, out float cy1);
        float cu0 = MathF.Max(rawU0, MathF.Min(seg.UMin, seg.UMinInner));
        float cu1 = MathF.Min(rawU1, MathF.Max(seg.UMax, seg.UMaxInner));
        if (cu1 - cu0 < 0.25f || cy1 - cy0 < 0.25f)
        {
            return false;
        }

        float bestArea = 0f;
        bool found = false;

        if (hasWinOverride && winOverride.WinCount > 0)
        {
            int nWin = winOverride.WinCount;
            float stepU = (bayLen - 0.8f) / nWin;
            float wv0 = seg.YBot + winOverride.SillRelY;
            float wv1 = MathF.Min(seg.YTop - 0.20f, wv0 + winOverride.WinH);
            float ovY = MathF.Min(cy1, wv1) - MathF.Max(cy0, wv0);
            if (ovY < 0.25f)
            {
                return false;
            }
            float sillY0 = MathF.Max(seg.YBot + 0.04f, wv0 - 0.12f);
            float lintelY1 = MathF.Min(seg.YTop, wv1 + MathF.Max(0.16f, winOverride.LintelH));
            for (int wi = 0; wi < nWin; wi++)
            {
                float uc = seg.UMin + 0.4f + (wi + 0.5f) * stepU;
                float wu0 = uc - winOverride.WinW * 0.5f;
                float wu1 = uc + winOverride.WinW * 0.5f;
                if (wu0 < seg.UMin + 0.25f || wu1 > seg.UMax - 0.25f)
                {
                    continue;
                }
                float ovU = MathF.Min(cu1, wu1) - MathF.Max(cu0, wu0);
                if (ovU >= 0.25f)
                {
                    float a = ovU * ovY;
                    if (a > bestArea)
                    {
                        bestArea = a;
                        bool hasShutter = ((winOverride.ShutterMask >> wi) & 1) != 0;
                        cellAperture = new WindowApertureSpec(wu0, wu1, wv0, wv1, sillY0, lintelY1, hasShutter, hasShutter);
                        found = true;
                    }
                }
            }
            return found;
        }

        float visYBot = plinthClearY.HasValue ? MathF.Max(seg.YBot, plinthClearY.Value) : seg.YBot;
        float bayH = seg.YTop - visYBot;
        if (allowProceduralWindows &&
            profile.ProcWinCols > 0 &&
            bayLen >= 1.6f &&
            bayH >= SegmentCellGrid.MinProceduralWindowBayHeightM)
        {
            int nCols = profile.ProcWinCols;
            float colW = bayLen / nCols;
            int nStories = SegmentCellGrid.ComputeProceduralStoryCount(bayH);
            float effStoryH = bayH / nStories;
            float refGroundY = float.IsFinite(terrainGroundY) ? terrainGroundY : visYBot;

            const float u0F = 0.24f;
            const float u1F = 0.76f;
            const float v0F = 0.26f;
            const float v1F = 0.80f;

            int ciMin = Math.Clamp((int)MathF.Floor((cu0 - seg.UMin) / colW) - 1, 0, nCols - 1);
            int ciMax = Math.Clamp((int)MathF.Ceiling((cu1 - seg.UMin) / colW), 0, nCols - 1);
            int svMin = Math.Clamp((int)MathF.Floor((cy0 - visYBot) / effStoryH) - 1, 0, nStories - 1);
            int svMax = Math.Clamp((int)MathF.Ceiling((cy1 - visYBot) / effStoryH), 0, nStories - 1);

            for (int sv = svMin; sv <= svMax; sv++)
            {
                float storyY0 = visYBot + sv * effStoryH;
                float hLocalMid = (storyY0 + 0.5f * effStoryH) - refGroundY;
                if (hLocalMid < 0.78f)
                {
                    continue;
                }
                float wv0 = storyY0 + v0F * effStoryH;
                float wv1 = storyY0 + v1F * effStoryH;
                if (wv1 - wv0 < 0.35f)
                {
                    continue;
                }
                float ovY = MathF.Min(cy1, wv1) - MathF.Max(cy0, wv0);
                if (ovY < 0.25f)
                {
                    continue;
                }
                float sillY0 = MathF.Max(seg.YBot + 0.04f, wv0 - 0.12f);
                float lintelY1 = MathF.Min(seg.YTop, wv1 + 0.20f);
                for (int ci = ciMin; ci <= ciMax; ci++)
                {
                    float wu0 = seg.UMin + (ci + u0F) * colW;
                    float wu1 = seg.UMin + (ci + u1F) * colW;
                    if (wu1 - wu0 < 0.40f)
                    {
                        continue;
                    }
                    float ovU = MathF.Min(cu1, wu1) - MathF.Max(cu0, wu0);
                    if (ovU >= 0.25f)
                    {
                        float a = ovU * ovY;
                        if (a > bestArea)
                        {
                            bestArea = a;
                            cellAperture = new WindowApertureSpec(wu0, wu1, wv0, wv1, sillY0, lintelY1, false, false);
                            found = true;
                        }
                    }
                }
            }
        }

        return found;
    }

    /// <summary>
    /// Builds deterministic FramedWindowUnit local primitives (48 slots <= 84 -> 11 B MissingMask11):
    ///   0..3   Sill blocks
    ///   4..9   Sub-sill masonry apron
    ///   10..17 Left jamb (4 vertical courses x outer/inner, sealing sillY0..lintelY1 with zero side slits)
    ///   18..25 Right jamb (4 vertical courses x outer/inner, sealing sillY0..lintelY1 with zero side slits)
    ///   26..29 Load-bearing lintel (2 outer + 2 inner spanning [wu0-0.14..wu1+0.14])
    ///   30..37 Upper spandrel courses above lintel
    ///   38..43 Glazing panes (2x3 glass panes recessed at [-0.205..-0.155])
    ///   44..47 Shutters (left/right leaves if HasShutter, else invalid/OOB)
    /// </summary>
    public static int BuildFramedWindowLocalBoxes(
        in WallBaySegment seg,
        in WindowApertureSpec win,
        short cellU,
        short cellV,
        float cw,
        float ch,
        Span<ConstructiveLocalBox> outBoxes) =>
        BuildFramedWindowLocalBoxes(in seg, in win, new SegmentCellGrid(0f, cw, 0f, ch, false), cellU, cellV, outBoxes);

    public static int BuildFramedWindowLocalBoxes(
        in WallBaySegment seg,
        in WindowApertureSpec win,
        in SegmentCellGrid grid,
        short cellU,
        short cellV,
        Span<ConstructiveLocalBox> outBoxes)
    {
        float negT = -seg.WallThicknessM;
        float midD = -0.5f * seg.WallThicknessM;
        grid.GetCellBoundsU(cellU, out float cellU0, out float cellU1);
        grid.GetCellBoundsY(in seg, cellV, out float cellY0, out float cellY1);
        seg.GetURangeAtDepth(midD, out float segULo, out float segUHi);
        float uLo = MathF.Max(cellU0, segULo);
        float uHi = MathF.Min(cellU1, segUHi);

        if (uHi - uLo < 0.20f || cellY1 - cellY0 < 0.20f)
        {
            for (int i = 0; i < ConstructiveKitCatalog.FramedWindowPrimitiveCount; i++)
            {
                outBoxes[i] = new ConstructiveLocalBox((byte)i, ConstructivePrimRole.WallStone, 0, 0, 0, 0, 0, 0);
            }
            return ConstructiveKitCatalog.FramedWindowPrimitiveCount;
        }

        // Clamp window aperture inside cell while preserving jamb/sill/lintel margins safely for narrow edge cells
        float spanU = uHi - uLo;
        float spanY = cellY1 - cellY0;
        float jambMarginU = MathF.Min(0.16f, spanU * 0.20f);
        float minWinW = MathF.Min(0.22f, spanU * 0.36f);
        float wu0Max = MathF.Max(uLo + jambMarginU, uHi - jambMarginU - minWinW);
        float wu0 = Math.Clamp(win.U0, uLo + jambMarginU, wu0Max);
        float wu1Min = MathF.Min(uHi - jambMarginU, wu0 + minWinW);
        float wu1 = Math.Clamp(win.U1, wu1Min, MathF.Max(wu1Min, uHi - jambMarginU));

        float marginY = MathF.Min(0.14f, spanY * 0.20f);
        float minWinH = MathF.Min(0.22f, spanY * 0.36f);
        float wy0Max = MathF.Max(cellY0 + marginY, cellY1 - marginY - minWinH);
        float wy0 = Math.Clamp(win.Y0, cellY0 + marginY, wy0Max);
        float wy1Min = MathF.Min(cellY1 - marginY, wy0 + minWinH);
        float wy1 = Math.Clamp(win.Y1, wy1Min, MathF.Max(wy1Min, cellY1 - marginY));

        float sillY0Max = MathF.Max(cellY0, wy0 - 0.04f);
        float sillY0 = Math.Clamp(win.SillY0, cellY0, sillY0Max);
        float lintelY1Min = MathF.Min(cellY1, wy1 + 0.08f);
        float lintelY1 = Math.Clamp(win.LintelY1, lintelY1Min, cellY1);
        float lintelU0 = MathF.Max(uLo, wu0 - 0.14f);
        float lintelU1 = MathF.Min(uHi, wu1 + 0.14f);

        // 0..3: Sill blocks (4 across width)
        float sillSpan = (MathF.Min(uHi, wu1 + 0.08f) - MathF.Max(uLo, wu0 - 0.08f)) * 0.25f;
        float sillUStart = MathF.Max(uLo, wu0 - 0.08f);
        for (int i = 0; i < 4; i++)
        {
            outBoxes[i] = new ConstructiveLocalBox(
                (byte)i, ConstructivePrimRole.WindowSill,
                sillUStart + i * sillSpan, sillUStart + (i + 1) * sillSpan,
                sillY0, wy0, negT, 0.04f);
        }

        // 4..9: Sub-sill apron (3 cols x 2 depth)
        float apronH = sillY0 - cellY0;
        float apronW = (uHi - uLo) / 3f;
        for (int i = 0; i < 6; i++)
        {
            int col = i % 3;
            bool inner = i >= 3;
            outBoxes[4 + i] = apronH >= 0.04f
                ? new ConstructiveLocalBox(
                    (byte)(4 + i), ConstructivePrimRole.WallStone,
                    uLo + col * apronW, uLo + (col + 1) * apronW,
                    cellY0, sillY0, inner ? negT : midD, inner ? midD : 0f)
                : new ConstructiveLocalBox((byte)(4 + i), ConstructivePrimRole.WallStone, 0, 0, 0, 0, 0, 0);
        }

        // 10..17: Left Jamb (4 vertical courses x 2 depth; c=0 extends down to sillY0, c=3 extends up to lintelY1 so zero side slits!)
        float jambH = (wy1 - wy0) * 0.25f;
        for (int c = 0; c < 4; c++)
        {
            float cyA = c == 0 ? sillY0 : wy0 + c * jambH;
            float cyB = c == 3 ? lintelY1 : wy0 + (c + 1) * jambH;
            outBoxes[10 + c * 2] = new ConstructiveLocalBox(
                (byte)(10 + c * 2), ConstructivePrimRole.WindowLeftJamb,
                uLo, wu0, cyA, cyB, midD, 0f);
            outBoxes[10 + c * 2 + 1] = new ConstructiveLocalBox(
                (byte)(10 + c * 2 + 1), ConstructivePrimRole.WindowLeftJamb,
                uLo, wu0, cyA, cyB, negT, midD);
        }

        // 18..25: Right Jamb (4 vertical courses x 2 depth; c=0 extends down to sillY0, c=3 extends up to lintelY1)
        for (int c = 0; c < 4; c++)
        {
            float cyA = c == 0 ? sillY0 : wy0 + c * jambH;
            float cyB = c == 3 ? lintelY1 : wy0 + (c + 1) * jambH;
            outBoxes[18 + c * 2] = new ConstructiveLocalBox(
                (byte)(18 + c * 2), ConstructivePrimRole.WindowRightJamb,
                wu1, uHi, cyA, cyB, midD, 0f);
            outBoxes[18 + c * 2 + 1] = new ConstructiveLocalBox(
                (byte)(18 + c * 2 + 1), ConstructivePrimRole.WindowRightJamb,
                wu1, uHi, cyA, cyB, negT, midD);
        }

        // 26..29: Load-bearing Lintel (2 outer + 2 inner halves)
        float lintelMidU = 0.5f * (lintelU0 + lintelU1);
        outBoxes[26] = new ConstructiveLocalBox(26, ConstructivePrimRole.WindowLintel, lintelU0, lintelMidU, wy1, lintelY1, midD, 0.02f);
        outBoxes[27] = new ConstructiveLocalBox(27, ConstructivePrimRole.WindowLintel, lintelMidU, lintelU1, wy1, lintelY1, midD, 0.02f);
        outBoxes[28] = new ConstructiveLocalBox(28, ConstructivePrimRole.WindowLintel, lintelU0, lintelMidU, wy1, lintelY1, negT, midD);
        outBoxes[29] = new ConstructiveLocalBox(29, ConstructivePrimRole.WindowLintel, lintelMidU, lintelU1, wy1, lintelY1, negT, midD);

        // 30..37: Upper Spandrel courses above lintel (4 cols x 2 depth)
        float spH = cellY1 - lintelY1;
        float spW = (uHi - uLo) * 0.25f;
        for (int i = 0; i < 8; i++)
        {
            int col = i % 4;
            bool inner = i >= 4;
            outBoxes[30 + i] = spH >= 0.04f
                ? new ConstructiveLocalBox(
                    (byte)(30 + i), ConstructivePrimRole.WindowSpandrel,
                    uLo + col * spW, uLo + (col + 1) * spW,
                    lintelY1, cellY1, inner ? negT : midD, inner ? midD : 0f)
                : new ConstructiveLocalBox((byte)(30 + i), ConstructivePrimRole.WindowSpandrel, 0, 0, 0, 0, 0, 0);
        }

        // 38..43: Glazing Panes (2 cols x 3 rows recessed at [-0.205 .. -0.155])
        float paneW = (wu1 - wu0) * 0.5f;
        float paneH = (wy1 - wy0) / 3f;
        float glassD0 = MathF.Max(negT + 0.02f, -0.205f);
        float glassD1 = MathF.Min(-0.04f, glassD0 + 0.05f);
        for (int r = 0; r < 3; r++)
        {
            for (int c = 0; c < 2; c++)
            {
                int idx = 38 + r * 2 + c;
                outBoxes[idx] = new ConstructiveLocalBox(
                    (byte)idx, ConstructivePrimRole.WindowGlass,
                    wu0 + c * paneW, wu0 + (c + 1) * paneW,
                    wy0 + r * paneH, wy0 + (r + 1) * paneH,
                    glassD0, glassD1);
            }
        }

        // 44..47: Shutters (2 left + 2 right)
        float shW = MathF.Min(0.36f, (wu1 - wu0) * 0.40f);
        float shMidY = 0.5f * (wy0 + wy1);
        bool leftOk = win.HasShutterLeft && wu0 - shW - 0.04f >= uLo;
        bool rightOk = win.HasShutterRight && wu1 + shW + 0.04f <= uHi;
        outBoxes[44] = leftOk
            ? new ConstructiveLocalBox(44, ConstructivePrimRole.WindowShutter, wu0 - shW - 0.03f, wu0 - 0.02f, wy0 + 0.02f, shMidY, -0.02f, 0.045f)
            : new ConstructiveLocalBox(44, ConstructivePrimRole.WindowShutter, 0, 0, 0, 0, 0, 0);
        outBoxes[45] = leftOk
            ? new ConstructiveLocalBox(45, ConstructivePrimRole.WindowShutter, wu0 - shW - 0.03f, wu0 - 0.02f, shMidY, wy1 - 0.02f, -0.02f, 0.045f)
            : new ConstructiveLocalBox(45, ConstructivePrimRole.WindowShutter, 0, 0, 0, 0, 0, 0);
        outBoxes[46] = rightOk
            ? new ConstructiveLocalBox(46, ConstructivePrimRole.WindowShutter, wu1 + 0.02f, wu1 + shW + 0.03f, wy0 + 0.02f, shMidY, -0.02f, 0.045f)
            : new ConstructiveLocalBox(46, ConstructivePrimRole.WindowShutter, 0, 0, 0, 0, 0, 0);
        outBoxes[47] = rightOk
            ? new ConstructiveLocalBox(47, ConstructivePrimRole.WindowShutter, wu1 + 0.02f, wu1 + shW + 0.03f, shMidY, wy1 - 0.02f, -0.02f, 0.045f)
            : new ConstructiveLocalBox(47, ConstructivePrimRole.WindowShutter, 0, 0, 0, 0, 0, 0);

        return ConstructiveKitCatalog.FramedWindowPrimitiveCount;
    }

    /// <summary>
    /// Builds deterministic CornerQuoinColumn OBBs (32 primitives = 8 vertical courses x 4 blocks:
    /// alternating long/short corner stones interlocking Wing A and Wing B).
    /// </summary>
    public static int BuildCornerQuoinWorldBoxes(
        in CornerQuoinNode node,
        short cellV,
        float cellH,
        Span<ConstructiveObb> outBoxes)
    {
        float y0 = MathF.Max(cellV * cellH, node.YBot);
        float y1 = MathF.Min((cellV + 1) * cellH, node.YTop);
        if (y1 - y0 < 0.08f)
        {
            for (int i = 0; i < ConstructiveKitCatalog.CornerQuoinPrimitiveCount; i++)
            {
                outBoxes[i] = default;
            }
            return ConstructiveKitCatalog.CornerQuoinPrimitiveCount;
        }

        float courseH = (y1 - y0) / 8f;
        Vector3 dirA = node.WingADir; // unit XZ pointing INTO Wing A away from corner
        Vector3 outA = node.WingAOut; // unit XZ pointing OUTWARD from Wing A
        Vector3 dirB = node.WingBDir; // unit XZ pointing INTO Wing B away from corner
        Vector3 outB = node.WingBOut; // unit XZ pointing OUTWARD from Wing B
        float thickA = Math.Clamp(node.WingAThickM, 0.25f, 1.50f);
        float thickB = Math.Clamp(node.WingBThickM, 0.25f, 1.50f);
        bool flipA = Vector3.Dot(Vector3.Cross(dirA, Vector3.UnitY), outA) < 0f;
        bool flipB = Vector3.Dot(Vector3.Cross(dirB, Vector3.UnitY), outB) < 0f;
        Vector3 axisUA = flipA ? -dirA : dirA;
        Vector3 axisUB = flipB ? -dirB : dirB;

        static ConstructiveObb MakeRightHandedWingBox(
            byte pid,
            ConstructivePrimRole role,
            Vector3 cornerBase,
            Vector3 dirIntoWing,
            Vector3 axisU,
            Vector3 outN,
            bool flipU,
            float len,
            float courseH,
            float depthOffset,
            float depthSize)
        {
            Vector3 origin = cornerBase - outN * depthOffset;
            if (flipU)
            {
                origin += dirIntoWing * len;
            }
            return new ConstructiveObb(pid, role, origin, axisU, Vector3.UnitY, outN, len, courseH, depthSize);
        }

        for (int c = 0; c < 8; c++)
        {
            float cy0 = y0 + c * courseH;
            bool even = (c & 1) == 0;
            float lenA = even ? ConstructiveKitCatalog.CornerQuoinSpanM : 0.36f;
            float lenB = even ? 0.36f : ConstructiveKitCatalog.CornerQuoinSpanM;
            var cornerBase = new Vector3(node.CornerOuterXz.X, cy0, node.CornerOuterXz.Z);

            // Wing A outer & inner quoin stones (guaranteed right-handed det > 0)
            outBoxes[c * 4 + 0] = MakeRightHandedWingBox(
                (byte)(c * 4 + 0), ConstructivePrimRole.CornerQuoinWingA,
                cornerBase, dirA, axisUA, outA, flipA, lenA, courseH, 0.5f * thickA, 0.5f * thickA);
            outBoxes[c * 4 + 1] = MakeRightHandedWingBox(
                (byte)(c * 4 + 1), ConstructivePrimRole.CornerQuoinWingA,
                cornerBase, dirA, axisUA, outA, flipA, lenA * 0.85f, courseH, thickA, 0.5f * thickA);

            // Wing B outer & inner quoin stones (guaranteed right-handed det > 0)
            outBoxes[c * 4 + 2] = MakeRightHandedWingBox(
                (byte)(c * 4 + 2), ConstructivePrimRole.CornerQuoinWingB,
                cornerBase, dirB, axisUB, outB, flipB, lenB, courseH, 0.5f * thickB, 0.5f * thickB);
            outBoxes[c * 4 + 3] = MakeRightHandedWingBox(
                (byte)(c * 4 + 3), ConstructivePrimRole.CornerQuoinWingB,
                cornerBase, dirB, axisUB, outB, flipB, lenB * 0.85f, courseH, thickB, 0.5f * thickB);
        }

        return ConstructiveKitCatalog.CornerQuoinPrimitiveCount;
    }

    /// <summary>
    /// Clips a segment-local primitive U interval [u0, u1] against ONLY the physical CornerQuoinColumn
    /// exclusion bands [UMin .. UMin + 0.62 m] and [UMax - 0.62 m .. UMax], preserving overhanging
    /// inner miter wedges (u &lt; UMin or u &gt; UMax) intact without amputation.
    /// </summary>
    public static bool TryClipUAgainstActiveQuoins(
        in WallBaySegment seg,
        bool quoinMinActive,
        bool quoinMaxActive,
        ref float u0,
        ref float u1,
        float minWidthM = 0.04f)
    {
        if (quoinMinActive)
        {
            float qLo = seg.UMin;
            float qHi = seg.UMin + ConstructiveKitCatalog.CornerQuoinSpanM;
            if (u1 > qLo && u0 < qHi)
            {
                if (u0 < qLo && u1 <= qHi)
                {
                    // Keep overhanging inner miter wedge [u0 .. UMin]
                    u1 = qLo;
                }
                else if (u0 >= qLo)
                {
                    u0 = MathF.Max(u0, qHi);
                }
                else
                {
                    // Box spans across the entire quoin band: keep larger surviving side
                    if ((qLo - u0) >= (u1 - qHi)) u1 = qLo;
                    else u0 = qHi;
                }
            }
        }
        if (quoinMaxActive)
        {
            float qLo = seg.UMax - ConstructiveKitCatalog.CornerQuoinSpanM;
            float qHi = seg.UMax;
            if (u1 > qLo && u0 < qHi)
            {
                if (u1 > qHi && u0 >= qLo)
                {
                    // Keep overhanging inner miter wedge [UMax .. u1]
                    u0 = qHi;
                }
                else if (u1 <= qHi)
                {
                    u1 = MathF.Min(u1, qLo);
                }
                else
                {
                    if ((u1 - qHi) >= (qLo - u0)) u0 = qHi;
                    else u1 = qLo;
                }
            }
        }
        return (u1 - u0) >= minWidthM;
    }

    /// <summary>
    /// Exact 1D interval subtraction: [cellU0, cellU1] \ (active quoin bands [UMin, UMin+0.62] U [UMax-0.62, UMax]).
    /// Yields 0, 1, or 2 disjoint surviving U intervals so overhanging inner miter wedges (UMinInner &lt; UMin or
    /// UMaxInner &gt; UMax) are NEVER amputated when an outer corner quoin decomposes.
    /// </summary>
    public static int GetIntactCellUIntervals(
        in WallBaySegment seg,
        float cellU0,
        float cellU1,
        bool quoinMinActive,
        bool quoinMaxActive,
        out Vector2 interval0,
        out Vector2 interval1)
    {
        interval0 = default;
        interval1 = default;
        if (cellU1 <= cellU0 + 1e-4f)
        {
            return 0;
        }

        Span<Vector2> cur = stackalloc Vector2[4];
        Span<Vector2> next = stackalloc Vector2[4];
        cur[0] = new Vector2(cellU0, cellU1);
        int count = 1;

        static int SubtractBand(ReadOnlySpan<Vector2> src, int srcCnt, float bLo, float bHi, Span<Vector2> dst)
        {
            int n = 0;
            for (int i = 0; i < srcCnt; i++)
            {
                float a = src[i].X;
                float b = src[i].Y;
                if (b <= bLo + 1e-4f || a >= bHi - 1e-4f)
                {
                    if (n < dst.Length) dst[n++] = new Vector2(a, b);
                }
                else
                {
                    if (bLo - a > 1e-4f && n < dst.Length)
                    {
                        dst[n++] = new Vector2(a, bLo);
                    }
                    if (b - bHi > 1e-4f && n < dst.Length)
                    {
                        dst[n++] = new Vector2(bHi, b);
                    }
                }
            }
            return n;
        }

        if (quoinMinActive)
        {
            count = SubtractBand(cur, count, seg.UMin, seg.UMin + ConstructiveKitCatalog.CornerQuoinSpanM, next);
            next.Slice(0, count).CopyTo(cur);
        }
        if (quoinMaxActive && count > 0)
        {
            count = SubtractBand(cur, count, seg.UMax - ConstructiveKitCatalog.CornerQuoinSpanM, seg.UMax, next);
            next.Slice(0, count).CopyTo(cur);
        }

        if (count >= 1) interval0 = cur[0];
        if (count >= 2) interval1 = cur[1];
        return Math.Min(count, 2);
    }

    public static void GetFloorSlabQuadBounds(
        in CgaZoneMeta slabZone,
        byte quadIndex,
        out Vector3 qMin,
        out Vector3 qMax)
    {
        GetFloorSlabQuadRectXZ(slabZone.BoundsMin, slabZone.BoundsMax, quadIndex, out float x0, out float z0, out float x1, out float z1);
        qMin = new Vector3(x0, slabZone.BoundsMin.Y, z0);
        qMax = new Vector3(x1, slabZone.BoundsMax.Y, z1);
    }

    public static void GetFloorSlabQuadRectXZ(
        Vector3 bmin,
        Vector3 bmax,
        byte quadIndex,
        out float qx0,
        out float qz0,
        out float qx1,
        out float qz1)
    {
        float cx = 0.5f * (bmin.X + bmax.X);
        float cz = 0.5f * (bmin.Z + bmax.Z);
        switch (quadIndex & 3)
        {
            case 0: // NW
                qx0 = bmin.X; qz0 = bmin.Z; qx1 = cx; qz1 = cz;
                break;
            case 1: // NE
                qx0 = cx; qz0 = bmin.Z; qx1 = bmax.X; qz1 = cz;
                break;
            case 2: // SE
                qx0 = cx; qz0 = cz; qx1 = bmax.X; qz1 = bmax.Z;
                break;
            default: // 3: SW
                qx0 = bmin.X; qz0 = cz; qx1 = cx; qz1 = bmax.Z;
                break;
        }
    }

    public static float SignedAreaXZ(ReadOnlySpan<Vector2> poly)
    {
        if (poly.Length < 3)
        {
            return 0f;
        }
        float sum = 0f;
        for (int i = 0; i < poly.Length; i++)
        {
            Vector2 a = poly[i];
            Vector2 b = poly[(i + 1) % poly.Length];
            sum += a.X * b.Y - b.X * a.Y;
        }
        return 0.5f * sum;
    }

    private static float ClipTriAreaRectXZ(Vector2 v0, Vector2 v1, Vector2 v2, float su, float sw)
    {
        Span<Vector2> bufA = stackalloc Vector2[8];
        Span<Vector2> bufB = stackalloc Vector2[8];
        bufA[0] = v0;
        bufA[1] = v1;
        bufA[2] = v2;
        int n = ClipPolyHalfPlaneArea(bufA, 3, 0f, isX: true, keepGreater: true, bufB);
        if (n < 3) return 0f;
        n = ClipPolyHalfPlaneArea(bufB, n, su, isX: true, keepGreater: false, bufA);
        if (n < 3) return 0f;
        n = ClipPolyHalfPlaneArea(bufA, n, 0f, isX: false, keepGreater: true, bufB);
        if (n < 3) return 0f;
        n = ClipPolyHalfPlaneArea(bufB, n, sw, isX: false, keepGreater: false, bufA);
        if (n < 3) return 0f;
        float sum = 0f;
        for (int i = 0; i < n; i++)
        {
            Vector2 a = bufA[i];
            Vector2 b = bufA[(i + 1) % n];
            sum += a.X * b.Y - b.X * a.Y;
        }
        return MathF.Abs(0.5f * sum);
    }

    private static int ClipPolyHalfPlaneArea(
        ReadOnlySpan<Vector2> src,
        int count,
        float bound,
        bool isX,
        bool keepGreater,
        Span<Vector2> dst)
    {
        int outN = 0;
        for (int i = 0; i < count; i++)
        {
            int j = (i + 1) % count;
            Vector2 a = src[i];
            Vector2 b = src[j];
            float da = (isX ? a.X : a.Y) - bound;
            float db = (isX ? b.X : b.Y) - bound;
            if (!keepGreater)
            {
                da = -da;
                db = -db;
            }
            bool inA = da >= -1e-6f;
            bool inB = db >= -1e-6f;
            if (inA && inB)
            {
                if (outN < dst.Length) dst[outN++] = b;
            }
            else if (inA && !inB)
            {
                float t = da / MathF.Max(1e-12f, da - db);
                Vector2 ip = a + (b - a) * t;
                if (isX) ip.X = bound; else ip.Y = bound;
                if (outN < dst.Length) dst[outN++] = ip;
            }
            else if (!inA && inB)
            {
                float t = -da / MathF.Max(1e-12f, db - da);
                Vector2 ip = a + (b - a) * t;
                if (isX) ip.X = bound; else ip.Y = bound;
                if (outN < dst.Length) dst[outN++] = ip;
                if (outN < dst.Length) dst[outN++] = b;
            }
        }
        return outN;
    }

    public static int ClipTopTriToRectXZ(
        in FloorSlabTopTri tri,
        float rx0,
        float rz0,
        float rx1,
        float rz1,
        Span<Vector2> outPoly,
        Span<bool> outEdgeExt)
    {
        Span<Vector2> bufA = stackalloc Vector2[8];
        Span<Vector2> bufB = stackalloc Vector2[8];
        Span<bool> extA = stackalloc bool[8];
        Span<bool> extB = stackalloc bool[8];

        bufA[0] = new Vector2(tri.X0, tri.Z0);
        bufA[1] = new Vector2(tri.X1, tri.Z1);
        bufA[2] = new Vector2(tri.X2, tri.Z2);
        extA[0] = (tri.BoundaryEdgeMask & 1) != 0;
        extA[1] = (tri.BoundaryEdgeMask & 2) != 0;
        extA[2] = (tri.BoundaryEdgeMask & 4) != 0;
        int n = 3;

        // Clip against 4 half-planes: x >= rx0, x <= rx1, z >= rz0, z <= rz1
        n = ClipPolyHalfPlane(bufA, extA, n, rx0, isX: true, keepGreater: true, bufB, extB);
        if (n < 3) return 0;
        n = ClipPolyHalfPlane(bufB, extB, n, rx1, isX: true, keepGreater: false, bufA, extA);
        if (n < 3) return 0;
        n = ClipPolyHalfPlane(bufA, extA, n, rz0, isX: false, keepGreater: true, bufB, extB);
        if (n < 3) return 0;
        n = ClipPolyHalfPlane(bufB, extB, n, rz1, isX: false, keepGreater: false, bufA, extA);
        if (n < 3) return 0;

        for (int i = 0; i < n; i++)
        {
            outPoly[i] = bufA[i];
            outEdgeExt[i] = extA[i];
        }
        return n;
    }

    private static int ClipPolyHalfPlane(
        ReadOnlySpan<Vector2> src,
        ReadOnlySpan<bool> srcExt,
        int count,
        float bound,
        bool isX,
        bool keepGreater,
        Span<Vector2> dst,
        Span<bool> dstExt)
    {
        int outN = 0;
        for (int i = 0; i < count; i++)
        {
            int j = (i + 1) % count;
            Vector2 a = src[i];
            Vector2 b = src[j];
            bool edgeWasExt = srcExt[i];

            float da = (isX ? a.X : a.Y) - bound;
            float db = (isX ? b.X : b.Y) - bound;
            if (!keepGreater)
            {
                da = -da;
                db = -db;
            }

            bool inA = da >= -1e-6f;
            bool inB = db >= -1e-6f;

            if (inA && inB)
            {
                if (outN < dst.Length)
                {
                    dst[outN] = a;
                    dstExt[outN] = edgeWasExt;
                    outN++;
                }
            }
            else if (inA && !inB)
            {
                if (outN < dst.Length)
                {
                    dst[outN] = a;
                    dstExt[outN] = edgeWasExt;
                    outN++;
                }
                Vector2 ip = IntersectPlane(a, b, da, db, bound, isX);
                if (Vector2.DistanceSquared(a, ip) > 1e-10f && outN < dst.Length)
                {
                    dst[outN] = ip;
                    dstExt[outN] = true; // clipped along boundary rect / split line
                    outN++;
                }
                else if (outN > 0)
                {
                    dstExt[outN - 1] = true;
                }
            }
            else if (!inA && inB)
            {
                Vector2 ip = IntersectPlane(a, b, da, db, bound, isX);
                if (outN < dst.Length)
                {
                    dst[outN] = ip;
                    dstExt[outN] = edgeWasExt;
                    outN++;
                }
            }
        }

        // Collapse duplicate vertices while preserving boundary flag if either edge had it
        int write = 0;
        for (int i = 0; i < outN; i++)
        {
            int next = (i + 1) % outN;
            if (Vector2.DistanceSquared(dst[i], dst[next]) > 1e-10f)
            {
                dst[write] = dst[i];
                dstExt[write] = dstExt[i];
                write++;
            }
        }
        return write >= 3 ? write : 0;

        static Vector2 IntersectPlane(Vector2 p0, Vector2 p1, float d0, float d1, float plane, bool xAxis)
        {
            float denom = d0 - d1;
            float t = MathF.Abs(denom) < 1e-9f ? 0.5f : Math.Clamp(d0 / denom, 0f, 1f);
            Vector2 p = p0 + (p1 - p0) * t;
            return xAxis ? new Vector2(plane, p.Y) : new Vector2(p.X, plane);
        }
    }

    public static void EmitClippedFloorSlabQuadMesh(
        in FloorSlabZoneGeometry geom,
        in CgaZoneMeta slabZone,
        byte quadIndex,
        bool clockwiseOutward,
        List<Vector3> outVerts,
        List<Vector3>? outNorms,
        List<int> outIndices)
    {
        GetFloorSlabQuadBounds(in slabZone, quadIndex, out Vector3 qMin, out Vector3 qMax);
        float y0 = qMin.Y;
        float y1 = qMax.Y;
        if (qMax.X - qMin.X < 0.05f || qMax.Z - qMin.Z < 0.05f || y1 - y0 < 0.02f)
        {
            return;
        }

        Span<Vector2> poly = stackalloc Vector2[8];
        Span<bool> ext = stackalloc bool[8];
        Span<Vector2> ccwPoly = stackalloc Vector2[8];
        Span<bool> ccwExt = stackalloc bool[8];

        var topTris = geom.TopTris;
        for (int ti = 0; ti < topTris.Length; ti++)
        {
            int n = ClipTopTriToRectXZ(in topTris[ti], qMin.X, qMin.Z, qMax.X, qMax.Z, poly, ext);
            if (n < 3)
            {
                continue;
            }
            float sArea = SignedAreaXZ(poly.Slice(0, n));
            if (MathF.Abs(sArea) < 1e-4f)
            {
                continue;
            }
            if (sArea > 0f)
            {
                for (int i = 0; i < n; i++) { ccwPoly[i] = poly[i]; ccwExt[i] = ext[i]; }
            }
            else
            {
                for (int i = 0; i < n; i++)
                {
                    int srcIdx = n - 1 - i;
                    int edgeIdx = (srcIdx - 1 + n) % n;
                    ccwPoly[i] = poly[srcIdx];
                    ccwExt[i] = ext[edgeIdx];
                }
            }

            // Top (+Y) & bottom (-Y) caps
            for (int k = 1; k + 1 < n; k++)
            {
                var p0 = ccwPoly[0];
                var p1 = ccwPoly[k];
                var p2 = ccwPoly[k + 1];
                AddOrientedTri(
                    new Vector3(p0.X, y1, p0.Y),
                    new Vector3(p1.X, y1, p1.Y),
                    new Vector3(p2.X, y1, p2.Y),
                    Vector3.UnitY, clockwiseOutward, outVerts, outNorms, outIndices);
                AddOrientedTri(
                    new Vector3(p0.X, y0, p0.Y),
                    new Vector3(p1.X, y0, p1.Y),
                    new Vector3(p2.X, y0, p2.Y),
                    -Vector3.UnitY, clockwiseOutward, outVerts, outNorms, outIndices);
            }

            // Side skirts only on exterior boundary edges or quadrant split cut lines
            for (int e = 0; e < n; e++)
            {
                Vector2 a = ccwPoly[e];
                Vector2 b = ccwPoly[(e + 1) % n];
                bool onSplitLine =
                    (MathF.Abs(a.X - b.X) < 1e-3f && MathF.Abs(a.X - geom.CenterX) < 1e-3f) ||
                    (MathF.Abs(a.Y - b.Y) < 1e-3f && MathF.Abs(a.Y - geom.CenterZ) < 1e-3f);
                if (!ccwExt[e] && !onSplitLine)
                {
                    continue;
                }
                Vector2 edge = b - a;
                if (edge.LengthSquared() < 1e-6f)
                {
                    continue;
                }
                Vector3 sideNorm = Vector3.Normalize(new Vector3(edge.Y, 0f, -edge.X));
                var va0 = new Vector3(a.X, y0, a.Y);
                var vb0 = new Vector3(b.X, y0, b.Y);
                var vb1 = new Vector3(b.X, y1, b.Y);
                var va1 = new Vector3(a.X, y1, a.Y);
                AddOrientedTri(va0, vb0, vb1, sideNorm, clockwiseOutward, outVerts, outNorms, outIndices);
                AddOrientedTri(va0, vb1, va1, sideNorm, clockwiseOutward, outVerts, outNorms, outIndices);
            }
        }
    }

    private static void AddOrientedTri(
        Vector3 v0,
        Vector3 v1,
        Vector3 v2,
        Vector3 outwardNormal,
        bool clockwiseOutward,
        List<Vector3> outVerts,
        List<Vector3>? outNorms,
        List<int> outIndices)
    {
        float dot = Vector3.Dot(Vector3.Cross(v1 - v0, v2 - v0), outwardNormal);
        if (MathF.Abs(dot) <= 1e-7f)
        {
            return;
        }
        bool swap = clockwiseOutward ? (dot > 0f) : (dot < 0f);
        if (swap)
        {
            (v1, v2) = (v2, v1);
        }
        int baseV = outVerts.Count;
        outVerts.Add(v0);
        outVerts.Add(v1);
        outVerts.Add(v2);
        if (outNorms is not null)
        {
            outNorms.Add(outwardNormal);
            outNorms.Add(outwardNormal);
            outNorms.Add(outwardNormal);
        }
        outIndices.Add(baseV);
        outIndices.Add(baseV + 1);
        outIndices.Add(baseV + 2);
    }

    public static void EmitClippedFloorSlabQuadCollisionTriangles(
        in FloorSlabZoneGeometry geom,
        in CgaZoneMeta slabZone,
        byte quadIndex,
        List<Vector3> outVerts,
        List<int> outIndices) =>
        EmitClippedFloorSlabQuadMesh(in geom, in slabZone, quadIndex, clockwiseOutward: false, outVerts, null, outIndices);

    public static bool RaycastClippedFloorSlabQuad(
        in FloorSlabZoneGeometry geom,
        in CgaZoneMeta slabZone,
        byte quadIndex,
        Vector3 rayOrigin,
        Vector3 rayDir,
        float maxDistance,
        out float hitT)
    {
        hitT = float.MaxValue;
        GetFloorSlabQuadBounds(in slabZone, quadIndex, out Vector3 qMin, out Vector3 qMax);
        float y0 = qMin.Y;
        float y1 = qMax.Y;
        if (qMax.X - qMin.X < 0.05f || qMax.Z - qMin.Z < 0.05f || y1 - y0 < 0.02f)
        {
            return false;
        }
        if (!SlabIntersectAabbFast(rayOrigin, rayDir, qMin, qMax, maxDistance))
        {
            return false;
        }

        Span<Vector2> poly = stackalloc Vector2[8];
        Span<bool> ext = stackalloc bool[8];
        bool any = false;
        var topTris = geom.TopTris;
        for (int ti = 0; ti < topTris.Length; ti++)
        {
            int n = ClipTopTriToRectXZ(in topTris[ti], qMin.X, qMin.Z, qMax.X, qMax.Z, poly, ext);
            if (n < 3)
            {
                continue;
            }
            for (int k = 1; k + 1 < n; k++)
            {
                var p0 = poly[0]; var p1 = poly[k]; var p2 = poly[k + 1];
                if (RayIntersectsTriangleTwoSided(rayOrigin, rayDir,
                    new Vector3(p0.X, y1, p0.Y), new Vector3(p1.X, y1, p1.Y), new Vector3(p2.X, y1, p2.Y),
                    MathF.Min(maxDistance, hitT), out float tt))
                { hitT = tt; any = true; }
                if (RayIntersectsTriangleTwoSided(rayOrigin, rayDir,
                    new Vector3(p0.X, y0, p0.Y), new Vector3(p1.X, y0, p1.Y), new Vector3(p2.X, y0, p2.Y),
                    MathF.Min(maxDistance, hitT), out float tb))
                { hitT = tb; any = true; }
            }
            for (int e = 0; e < n; e++)
            {
                Vector2 a = poly[e];
                Vector2 b = poly[(e + 1) % n];
                bool onSplitLine =
                    (MathF.Abs(a.X - b.X) < 1e-3f && MathF.Abs(a.X - geom.CenterX) < 1e-3f) ||
                    (MathF.Abs(a.Y - b.Y) < 1e-3f && MathF.Abs(a.Y - geom.CenterZ) < 1e-3f);
                if (!ext[e] && !onSplitLine)
                {
                    continue;
                }
                var va0 = new Vector3(a.X, y0, a.Y);
                var vb0 = new Vector3(b.X, y0, b.Y);
                var vb1 = new Vector3(b.X, y1, b.Y);
                var va1 = new Vector3(a.X, y1, a.Y);
                if (RayIntersectsTriangleTwoSided(rayOrigin, rayDir, va0, vb0, vb1, MathF.Min(maxDistance, hitT), out float ts0))
                { hitT = ts0; any = true; }
                if (RayIntersectsTriangleTwoSided(rayOrigin, rayDir, va0, vb1, va1, MathF.Min(maxDistance, hitT), out float ts1))
                { hitT = ts1; any = true; }
            }
        }
        return any;

        static bool SlabIntersectAabbFast(Vector3 ro, Vector3 rd, Vector3 mn, Vector3 mx, float maxD)
        {
            float tMin = 0f, tMax = maxD;
            return SlabClip1D(ro.X, rd.X, mn.X, mx.X, ref tMin, ref tMax) &&
                   SlabClip1D(ro.Y, rd.Y, mn.Y, mx.Y, ref tMin, ref tMax) &&
                   SlabClip1D(ro.Z, rd.Z, mn.Z, mx.Z, ref tMin, ref tMax);
        }

        static bool RayIntersectsTriangleTwoSided(Vector3 ro, Vector3 rd, Vector3 a, Vector3 b, Vector3 c, float maxD, out float tOut)
        {
            tOut = 0f;
            Vector3 ab = b - a;
            Vector3 ac = c - a;
            Vector3 pvec = Vector3.Cross(rd, ac);
            float det = Vector3.Dot(ab, pvec);
            if (MathF.Abs(det) < 1e-8f) return false;
            float invDet = 1f / det;
            Vector3 tvec = ro - a;
            float u = Vector3.Dot(tvec, pvec) * invDet;
            if (u < -1e-4f || u > 1.0001f) return false;
            Vector3 qvec = Vector3.Cross(tvec, ab);
            float v = Vector3.Dot(rd, qvec) * invDet;
            if (v < -1e-4f || u + v > 1.0002f) return false;
            float t = Vector3.Dot(ac, qvec) * invDet;
            if (t < 0f || t > maxD) return false;
            tOut = t;
            return true;
        }
    }

    public static int BuildFloorSlabQuadWorldBoxes(
        in CgaZoneMeta slabZone,
        byte quadIndex,
        Span<ConstructiveObb> outBoxes) =>
        BuildFloorSlabQuadWorldBoxes(in slabZone, slabGeom: null, quadIndex, outBoxes);

    /// <summary>
    /// Builds deterministic FloorSlabQuadrant world OBBs (36 primitives <= 84 -> 11 B MissingMask11):
    ///   0..8   Upper concrete slab plates (3x3 grid)
    ///   9..17  Lower ceiling spall plates (3x3 grid)
    ///   18..26 U-running structural joist/rebar ribs (3x3 grid)
    ///   27..35 W-running structural joist/rebar ribs (3x3 grid)
    /// Cells outside the true RCGA polygon footprint (< 8% area or unable to inscribe a valid OBB) remain default (IsValid == false).
    /// </summary>
    public static int BuildFloorSlabQuadWorldBoxes(
        in CgaZoneMeta slabZone,
        FloorSlabZoneGeometry? slabGeom,
        byte quadIndex,
        Span<ConstructiveObb> outBoxes)
    {
        GetFloorSlabQuadBounds(in slabZone, quadIndex, out Vector3 qMin, out Vector3 qMax);
        float sx = qMax.X - qMin.X;
        float sy = MathF.Max(0.10f, qMax.Y - qMin.Y);
        float sz = qMax.Z - qMin.Z;
        if (sx < 0.15f || sz < 0.15f)
        {
            for (int i = 0; i < ConstructiveKitCatalog.FloorSlabQuadPrimitiveCount; i++)
            {
                outBoxes[i] = default;
            }
            return ConstructiveKitCatalog.FloorSlabQuadPrimitiveCount;
        }

        float cellX = sx / 3f;
        float cellZ = sz / 3f;
        float cellArea = cellX * cellZ;
        float halfY = 0.5f * sy;
        float ribH = MathF.Max(0.06f, sy * 0.45f);
        float baseRibW = MathF.Min(0.16f, MathF.Min(cellX, cellZ) * 0.22f);
        float ribY = qMin.Y + 0.5f * (sy - ribH);
        bool clipToGeom = slabGeom is not null && !slabGeom.IsRectFallback && slabGeom.TopTris.Length > 0;

        Span<Vector2> poly = stackalloc Vector2[8];
        Span<bool> ext = stackalloc bool[8];
        int triCount = clipToGeom ? slabGeom!.TopTris.Length : 0;
        int[]? rentedCellTris = triCount > 256 ? ArrayPool<int>.Shared.Rent(triCount) : null;
        Span<int> cellTrisBuf = rentedCellTris is not null ? rentedCellTris : stackalloc int[triCount];
        try
        {
            for (int iz = 0; iz < 3; iz++)
            {
                for (int ix = 0; ix < 3; ix++)
                {
                    int idx = iz * 3 + ix;
                    float x0 = qMin.X + ix * cellX;
                    float z0 = qMin.Z + iz * cellZ;
                    float x1 = x0 + cellX;
                    float z1 = z0 + cellZ;

                    Vector3 originXZ = new(x0, 0f, z0);
                    Vector3 axisU = Vector3.UnitX;
                    Vector3 axisW = Vector3.UnitZ;
                    float sizeU = cellX;
                    float sizeW = cellZ;
                    bool emitCell = true;
                    int activeCount = 0;

                    if (clipToGeom)
                    {
                        const float CellFilterTol = 0.012f;
                        var tris = slabGeom!.TopTris;
                        var triBounds = slabGeom.TriBounds;
                        float clippedArea = 0f;
                        for (int ti = 0; ti < tris.Length; ti++)
                        {
                            ref readonly var tb = ref triBounds[ti];
                            if (tb.MaxX < x0 - CellFilterTol || tb.MinX > x1 + CellFilterTol ||
                                tb.MaxZ < z0 - CellFilterTol || tb.MinZ > z1 + CellFilterTol)
                            {
                                continue;
                            }
                            cellTrisBuf[activeCount++] = ti;
                            int n = ClipTopTriToRectXZ(in tris[ti], x0, z0, x1, z1, poly, ext);
                            if (n >= 3)
                            {
                                clippedArea += MathF.Abs(SignedAreaXZ(poly.Slice(0, n)));
                            }
                        }

                        if (clippedArea < cellArea * 0.08f)
                        {
                            emitCell = false;
                        }
                        else
                        {
                            scoped ReadOnlySpan<int> activeTris = cellTrisBuf.Slice(0, activeCount);
                            bool fullRectInside = clippedArea >= cellArea * 0.998f &&
                                IsBoxInsideFootprintAndCell(new Vector2(x0, z0), Vector2.UnitX, Vector2.UnitY, cellX, cellZ, x0, z0, x1, z1, slabGeom, activeTris);
                            if (!fullRectInside)
                            {
                                emitCell = TryFitInscribedCellObb(
                                    slabGeom, activeTris, x0, z0, x1, z1,
                                    out originXZ, out axisU, out axisW, out sizeU, out sizeW);
                            }
                        }
                    }

                    if (!emitCell)
                    {
                        outBoxes[idx] = default;
                        outBoxes[9 + idx] = default;
                        outBoxes[18 + idx] = default;
                        outBoxes[27 + idx] = default;
                        continue;
                    }

                    float ribW = MathF.Min(baseRibW, MathF.Min(sizeU, sizeW) * 0.45f);
                    Vector3 originUpper = new(originXZ.X, qMin.Y + halfY, originXZ.Z);
                    Vector3 originLower = new(originXZ.X, qMin.Y, originXZ.Z);
                    Vector3 originRibU = new Vector3(originXZ.X, ribY, originXZ.Z) + axisW * (0.5f * (sizeW - ribW));
                    Vector3 originRibW = new Vector3(originXZ.X, ribY, originXZ.Z) + axisU * (0.5f * (sizeU - ribW));

                    // Verify both joist ribs using the exact same polygon footprint + area + boundary check
                    bool ribUOk = true;
                    bool ribWOk = true;
                    if (clipToGeom)
                    {
                        scoped ReadOnlySpan<int> activeTris = cellTrisBuf.Slice(0, activeCount);
                        Vector2 u2 = new(axisU.X, axisU.Z);
                        Vector2 w2 = new(axisW.X, axisW.Z);
                        ribUOk = IsBoxInsideFootprintAndCell(
                            new Vector2(originRibU.X, originRibU.Z), u2, w2, sizeU, ribW, x0, z0, x1, z1, slabGeom!, activeTris);
                        ribWOk = IsBoxInsideFootprintAndCell(
                            new Vector2(originRibW.X, originRibW.Z), u2, w2, ribW, sizeW, x0, z0, x1, z1, slabGeom!, activeTris);
                    }

                    // 0..8: Upper plate
                    outBoxes[idx] = new ConstructiveObb(
                        (byte)idx, ConstructivePrimRole.SlabPlateUpper,
                        originUpper, axisU, Vector3.UnitY, axisW,
                        sizeU, halfY, sizeW);

                    // 9..17: Lower plate
                    outBoxes[9 + idx] = new ConstructiveObb(
                        (byte)(9 + idx), ConstructivePrimRole.SlabPlateLower,
                        originLower, axisU, Vector3.UnitY, axisW,
                        sizeU, halfY, sizeW);

                    // 18..26: U-joist rib
                    outBoxes[18 + idx] = ribUOk
                        ? new ConstructiveObb(
                            (byte)(18 + idx), ConstructivePrimRole.SlabJoistRib,
                            originRibU, axisU, Vector3.UnitY, axisW,
                            sizeU, ribH, ribW)
                        : default;

                    // 27..35: W-joist rib
                    outBoxes[27 + idx] = ribWOk
                        ? new ConstructiveObb(
                            (byte)(27 + idx), ConstructivePrimRole.SlabJoistRib,
                            originRibW, axisU, Vector3.UnitY, axisW,
                            ribW, ribH, sizeW)
                        : default;
                }
            }
        }
        finally
        {
            if (rentedCellTris is not null)
            {
                ArrayPool<int>.Shared.Return(rentedCellTris);
            }
        }

        return ConstructiveKitCatalog.FloorSlabQuadPrimitiveCount;
    }

    private static bool IsBoxInsideFootprintAndCell(
        Vector2 o2, Vector2 u2, Vector2 w2,
        float su, float sw,
        float x0, float z0, float x1, float z1,
        FloorSlabZoneGeometry geom,
        scoped ReadOnlySpan<int> cellTris)
    {
        const float RectTol = 1e-3f;
        const float GeomTol = 0.010f;
        Vector2 p00 = o2;
        Vector2 p10 = o2 + u2 * su;
        Vector2 p11 = p10 + w2 * sw;
        Vector2 p01 = o2 + w2 * sw;

        static bool InCell(Vector2 p, float cx0, float cz0, float cx1, float cz1) =>
            p.X >= cx0 - RectTol && p.X <= cx1 + RectTol && p.Y >= cz0 - RectTol && p.Y <= cz1 + RectTol;

        if (!InCell(p00, x0, z0, x1, z1) || !InCell(p10, x0, z0, x1, z1) ||
            !InCell(p11, x0, z0, x1, z1) || !InCell(p01, x0, z0, x1, z1))
        {
            return false;
        }

        Vector2 mid0 = 0.5f * (p00 + p10);
        Vector2 mid1 = 0.5f * (p10 + p11);
        Vector2 mid2 = 0.5f * (p11 + p01);
        Vector2 mid3 = 0.5f * (p01 + p00);
        Vector2 ctr = 0.5f * (p00 + p11);
        if (!geom.ContainsPointXZ(p00.X, p00.Y, GeomTol) ||
            !geom.ContainsPointXZ(p10.X, p10.Y, GeomTol) ||
            !geom.ContainsPointXZ(p11.X, p11.Y, GeomTol) ||
            !geom.ContainsPointXZ(p01.X, p01.Y, GeomTol) ||
            !geom.ContainsPointXZ(mid0.X, mid0.Y, GeomTol) ||
            !geom.ContainsPointXZ(mid1.X, mid1.Y, GeomTol) ||
            !geom.ContainsPointXZ(mid2.X, mid2.Y, GeomTol) ||
            !geom.ContainsPointXZ(mid3.X, mid3.Y, GeomTol) ||
            !geom.ContainsPointXZ(ctr.X, ctr.Y, GeomTol))
        {
            return false;
        }

        float rectArea = su * sw;
        if (rectArea <= 1e-6f)
        {
            return false;
        }

        float bMinX = MathF.Min(MathF.Min(p00.X, p10.X), MathF.Min(p11.X, p01.X)) - RectTol;
        float bMaxX = MathF.Max(MathF.Max(p00.X, p10.X), MathF.Max(p11.X, p01.X)) + RectTol;
        float bMinZ = MathF.Min(MathF.Min(p00.Y, p10.Y), MathF.Min(p11.Y, p01.Y)) - RectTol;
        float bMaxZ = MathF.Max(MathF.Max(p00.Y, p10.Y), MathF.Max(p11.Y, p01.Y)) + RectTol;

        Span<Vector2> poly = stackalloc Vector2[8];
        Span<bool> ext = stackalloc bool[8];
        Span<Vector2> savedL0 = stackalloc Vector2[32];
        Span<Vector2> savedL1 = stackalloc Vector2[32];
        Span<Vector2> savedL2 = stackalloc Vector2[32];
        Span<byte> savedMask = stackalloc byte[32];
        int overlapCount = 0;
        float coveredArea = 0f;
        var tris = geom.TopTris;
        var triBounds = geom.TriBounds;

        for (int ci = 0; ci < cellTris.Length; ci++)
        {
            int ti = cellTris[ci];
            ref readonly var tb = ref triBounds[ti];
            if (tb.MaxX < bMinX || tb.MinX > bMaxX || tb.MaxZ < bMinZ || tb.MinZ > bMaxZ)
            {
                continue;
            }
            ref readonly var t = ref tris[ti];
            Vector2 d0 = new Vector2(t.X0, t.Z0) - o2;
            Vector2 d1 = new Vector2(t.X1, t.Z1) - o2;
            Vector2 d2 = new Vector2(t.X2, t.Z2) - o2;
            Vector2 l0 = new(Vector2.Dot(d0, u2), Vector2.Dot(d0, w2));
            Vector2 l1 = new(Vector2.Dot(d1, u2), Vector2.Dot(d1, w2));
            Vector2 l2 = new(Vector2.Dot(d2, u2), Vector2.Dot(d2, w2));

            float lMinX = MathF.Min(l0.X, MathF.Min(l1.X, l2.X));
            float lMaxX = MathF.Max(l0.X, MathF.Max(l1.X, l2.X));
            float lMinY = MathF.Min(l0.Y, MathF.Min(l1.Y, l2.Y));
            float lMaxY = MathF.Max(l0.Y, MathF.Max(l1.Y, l2.Y));
            if (lMaxX < -1e-4f || lMinX > su + 1e-4f || lMaxY < -1e-4f || lMinY > sw + 1e-4f)
            {
                continue;
            }

            if (overlapCount < savedMask.Length)
            {
                savedL0[overlapCount] = l0;
                savedL1[overlapCount] = l1;
                savedL2[overlapCount] = l2;
                savedMask[overlapCount] = t.BoundaryEdgeMask;
                overlapCount++;
            }
            else
            {
                overlapCount = int.MaxValue;
            }

            if (lMinX >= 0f && lMaxX <= su && lMinY >= 0f && lMaxY <= sw)
            {
                coveredArea += 0.5f * MathF.Abs((l1.X - l0.X) * (l2.Y - l0.Y) - (l1.Y - l0.Y) * (l2.X - l0.X));
            }
            else if (lMaxX > 0f && lMinX < su && lMaxY > 0f && lMinY < sw)
            {
                coveredArea += ClipTriAreaRectXZ(l0, l1, l2, su, sw);
            }
        }

        float allowedVoid = MathF.Min(5e-4f, rectArea * 0.002f);
        if (rectArea - coveredArea > allowedVoid)
        {
            return false;
        }

        if (overlapCount != int.MaxValue)
        {
            for (int oi = 0; oi < overlapCount; oi++)
            {
                Vector2 l0 = savedL0[oi];
                Vector2 l1 = savedL1[oi];
                Vector2 l2 = savedL2[oi];
                if ((MathF.Max(l0.X, l1.X) >= 0f && MathF.Min(l0.X, l1.X) <= su && MathF.Max(l0.Y, l1.Y) >= 0f && MathF.Min(l0.Y, l1.Y) <= sw &&
                     EdgeCrossesIntoVoid(l0, l1, l2, o2, u2, w2, su, sw, geom)) ||
                    (MathF.Max(l1.X, l2.X) >= 0f && MathF.Min(l1.X, l2.X) <= su && MathF.Max(l1.Y, l2.Y) >= 0f && MathF.Min(l1.Y, l2.Y) <= sw &&
                     EdgeCrossesIntoVoid(l1, l2, l0, o2, u2, w2, su, sw, geom)) ||
                    (MathF.Max(l2.X, l0.X) >= 0f && MathF.Min(l2.X, l0.X) <= su && MathF.Max(l2.Y, l0.Y) >= 0f && MathF.Min(l2.Y, l0.Y) <= sw &&
                     EdgeCrossesIntoVoid(l2, l0, l1, o2, u2, w2, su, sw, geom)))
                {
                    return false;
                }
            }
        }
        else
        {
            for (int ci = 0; ci < cellTris.Length; ci++)
            {
                int ti = cellTris[ci];
                ref readonly var tb = ref triBounds[ti];
                if (tb.MaxX < bMinX || tb.MinX > bMaxX || tb.MaxZ < bMinZ || tb.MinZ > bMaxZ)
                {
                    continue;
                }
                ref readonly var t = ref tris[ti];
                Vector2 d0 = new Vector2(t.X0, t.Z0) - o2;
                Vector2 d1 = new Vector2(t.X1, t.Z1) - o2;
                Vector2 d2 = new Vector2(t.X2, t.Z2) - o2;
                Vector2 l0 = new(Vector2.Dot(d0, u2), Vector2.Dot(d0, w2));
                Vector2 l1 = new(Vector2.Dot(d1, u2), Vector2.Dot(d1, w2));
                Vector2 l2 = new(Vector2.Dot(d2, u2), Vector2.Dot(d2, w2));

                if ((MathF.Max(l0.X, l1.X) >= 0f && MathF.Min(l0.X, l1.X) <= su && MathF.Max(l0.Y, l1.Y) >= 0f && MathF.Min(l0.Y, l1.Y) <= sw &&
                     EdgeCrossesIntoVoid(l0, l1, l2, o2, u2, w2, su, sw, geom)) ||
                    (MathF.Max(l1.X, l2.X) >= 0f && MathF.Min(l1.X, l2.X) <= su && MathF.Max(l1.Y, l2.Y) >= 0f && MathF.Min(l1.Y, l2.Y) <= sw &&
                     EdgeCrossesIntoVoid(l1, l2, l0, o2, u2, w2, su, sw, geom)) ||
                    (MathF.Max(l2.X, l0.X) >= 0f && MathF.Min(l2.X, l0.X) <= su && MathF.Max(l2.Y, l0.Y) >= 0f && MathF.Min(l2.Y, l0.Y) <= sw &&
                     EdgeCrossesIntoVoid(l2, l0, l1, o2, u2, w2, su, sw, geom)))
                {
                    return false;
                }
            }
        }

        return true;

        static bool EdgeCrossesIntoVoid(
            Vector2 a, Vector2 b, Vector2 opp,
            Vector2 boxO, Vector2 boxU, Vector2 boxW, float boxSu, float boxSw,
            FloorSlabZoneGeometry slabGeom)
        {
            Vector2 seg = b - a;
            float lenSq = seg.LengthSquared();
            if (lenSq < 1e-8f) return false;

            float tMin = 0f, tMax = 1f;
            if (!SlabClip1D(a.X, seg.X, 0f, boxSu, ref tMin, ref tMax) ||
                !SlabClip1D(a.Y, seg.Y, 0f, boxSw, ref tMin, ref tMax))
            {
                return false;
            }
            if ((tMax - tMin) * MathF.Sqrt(lenSq) < 1e-3f)
            {
                return false;
            }

            Vector2 outN = new(-seg.Y, seg.X);
            if (Vector2.Dot(outN, opp - a) > 0f) outN = -outN;
            float nLen = outN.Length();
            if (nLen < 1e-6f) return false;
            outN /= nLen;

            Vector2 clipMid = a + seg * (0.5f * (tMin + tMax));
            ReadOnlySpan<float> stepDists = stackalloc float[] { 0.008f, 0.020f, 0.050f };
            for (int di = 0; di < stepDists.Length; di++)
            {
                Vector2 probeLocal = clipMid + outN * stepDists[di];
                if (probeLocal.X >= 0f && probeLocal.X <= boxSu &&
                    probeLocal.Y >= 0f && probeLocal.Y <= boxSw)
                {
                    Vector2 probeWorld = boxO + boxU * probeLocal.X + boxW * probeLocal.Y;
                    if (!slabGeom.ContainsPointXZ(probeWorld.X, probeWorld.Y, GeomTol))
                    {
                        return true;
                    }
                }
            }
            return false;
        }
    }

    private static bool TryFitInscribedCellObb(
        FloorSlabZoneGeometry geom,
        scoped ReadOnlySpan<int> cellTris,
        float x0, float z0, float x1, float z1,
        out Vector3 originXZ,
        out Vector3 axisU,
        out Vector3 axisW,
        out float sizeU,
        out float sizeW)
    {
        Span<float> angles = stackalloc float[12];
        int angleCount = 0;
        angles[angleCount++] = 0f;

        Span<Vector2> pts = stackalloc Vector2[48];
        int ptCount = 0;
        Span<Vector2> poly = stackalloc Vector2[8];
        Span<bool> ext = stackalloc bool[8];

        var tris = geom.TopTris;
        for (int ci = 0; ci < cellTris.Length; ci++)
        {
            int n = ClipTopTriToRectXZ(in tris[cellTris[ci]], x0, z0, x1, z1, poly, ext);
            if (n < 3) continue;
            for (int k = 0; k < n; k++)
            {
                if (ptCount < pts.Length) pts[ptCount++] = poly[k];
                Vector2 e = poly[(k + 1) % n] - poly[k];
                if (e.LengthSquared() > 4e-4f && angleCount < angles.Length)
                {
                    float a = MathF.Atan2(e.Y, e.X);
                    // Normalize to [0, pi/2)
                    a %= (MathF.PI * 0.5f);
                    if (a < 0f) a += MathF.PI * 0.5f;
                    bool dup = false;
                    for (int ai = 0; ai < angleCount; ai++)
                    {
                        float d = MathF.Abs(angles[ai] - a);
                        if (d < 0.02f || MathF.Abs(d - MathF.PI * 0.5f) < 0.02f) { dup = true; break; }
                    }
                    if (!dup) angles[angleCount++] = a;
                }
            }
        }

        float bestArea = 0f;
        Vector2 bestO = default, bestU = Vector2.UnitX, bestW = Vector2.UnitY;
        float bestSu = 0f, bestSw = 0f;

        ReadOnlySpan<(float fu, float fw)> aspects = stackalloc (float, float)[]
        {
            (1f, 1f), (1f, 0.5f), (0.5f, 1f), (1f, 0.25f), (0.25f, 1f)
        };
        ReadOnlySpan<(float au, float aw)> anchors = stackalloc (float, float)[]
        {
            (0.5f, 0.5f), (0.35f, 0.5f), (0.65f, 0.5f), (0.5f, 0.35f), (0.5f, 0.65f)
        };

        for (int ai = 0; ai < angleCount; ai++)
        {
            float th = angles[ai];
            Vector2 u2 = new(MathF.Cos(th), MathF.Sin(th));
            Vector2 w2 = new(-MathF.Sin(th), MathF.Cos(th));
            // Enforce right-handed (AxisU x UnitY) . AxisW > 0:
            // u = (ux, 0, uz), UnitY = (0, 1, 0) -> u x UnitY = (-uz, 0, ux)!
            // With w = (-uz, 0, ux), Dot(u x UnitY, w) = ux^2 + uz^2 = +1! Exact.

            float uMin = float.MaxValue, uMax = float.MinValue;
            float wMin = float.MaxValue, wMax = float.MinValue;
            for (int pi = 0; pi < ptCount; pi++)
            {
                float pu = Vector2.Dot(pts[pi], u2);
                float pw = Vector2.Dot(pts[pi], w2);
                if (pu < uMin) uMin = pu;
                if (pu > uMax) uMax = pu;
                if (pw < wMin) wMin = pw;
                if (pw > wMax) wMax = pw;
            }
            float spanU = uMax - uMin;
            float spanW = wMax - wMin;
            if (spanU < 0.04f || spanW < 0.04f) continue;

            for (int anc = 0; anc < anchors.Length; anc++)
            {
                float uc = uMin + spanU * anchors[anc].au;
                float wc = wMin + spanW * anchors[anc].aw;
                Vector2 c = u2 * uc + w2 * wc;
                if (c.X < x0 || c.X > x1 || c.Y < z0 || c.Y > z1 || !geom.ContainsPointXZ(c.X, c.Y, 0.005f))
                {
                    continue;
                }
                float maxHalfU = MathF.Min(uc - uMin, uMax - uc);
                float maxHalfW = MathF.Min(wc - wMin, wMax - wc);
                if (maxHalfU < 0.02f || maxHalfW < 0.02f) continue;

                for (int asp = 0; asp < aspects.Length; asp++)
                {
                    float baseHu = maxHalfU * aspects[asp].fu;
                    float baseHw = maxHalfW * aspects[asp].fw;
                    if (2f * baseHu < 0.04f || 2f * baseHw < 0.04f) continue;
                    if (4f * baseHu * baseHw <= bestArea) continue;

                    float maxPossibleArea = 4f * baseHu * baseHw;
                    float lo = 0f, hi = 1f, bestS = 0f;
                    for (int step = 0; step < 8; step++)
                    {
                        if (maxPossibleArea * (hi * hi) <= bestArea)
                        {
                            break;
                        }
                        float mid = step == 0 ? 1f : 0.5f * (lo + hi);
                        float hu = baseHu * mid;
                        float hw = baseHw * mid;
                        Vector2 candO = c - u2 * hu - w2 * hw;
                        if (2f * hu >= 0.04f && 2f * hw >= 0.04f &&
                            IsBoxInsideFootprintAndCell(candO, u2, w2, 2f * hu, 2f * hw, x0, z0, x1, z1, geom, cellTris))
                        {
                            bestS = mid;
                            if (step == 0) break;
                            lo = mid;
                        }
                        else
                        {
                            hi = mid;
                        }
                    }

                    if (bestS > 0f)
                    {
                        float su = 2f * baseHu * bestS;
                        float sw = 2f * baseHw * bestS;
                        float area = su * sw;
                        if (area > bestArea && su >= 0.04f && sw >= 0.04f)
                        {
                            bestArea = area;
                            bestO = c - u2 * (0.5f * su) - w2 * (0.5f * sw);
                            bestU = u2;
                            bestW = w2;
                            bestSu = su;
                            bestSw = sw;
                        }
                    }
                }
            }
        }

        if (bestArea > 0f && bestSu >= 0.04f && bestSw >= 0.04f)
        {
            originXZ = new Vector3(bestO.X, 0f, bestO.Y);
            axisU = new Vector3(bestU.X, 0f, bestU.Y);
            axisW = new Vector3(bestW.X, 0f, bestW.Y);
            sizeU = bestSu;
            sizeW = bestSw;
            return true;
        }

        originXZ = default;
        axisU = Vector3.UnitX;
        axisW = Vector3.UnitZ;
        sizeU = 0f;
        sizeW = 0f;
        return false;
    }

    public static bool RayIntersectsObb(
        in ConstructiveObb obb,
        Vector3 rayOrigin,
        Vector3 rayDir,
        float maxDistance,
        out float hitT)
    {
        hitT = 0f;
        if (!obb.IsValid)
        {
            return false;
        }
        Vector3 rel = rayOrigin - obb.Origin;
        float lu = Vector3.Dot(rel, obb.AxisU);
        float lv = Vector3.Dot(rel, obb.AxisV);
        float lw = Vector3.Dot(rel, obb.AxisW);
        float du = Vector3.Dot(rayDir, obb.AxisU);
        float dv = Vector3.Dot(rayDir, obb.AxisV);
        float dw = Vector3.Dot(rayDir, obb.AxisW);

        float tMin = 0f;
        float tMax = maxDistance;
        if (!SlabClip1D(lu, du, 0f, obb.SizeU, ref tMin, ref tMax) ||
            !SlabClip1D(lv, dv, 0f, obb.SizeV, ref tMin, ref tMax) ||
            !SlabClip1D(lw, dw, 0f, obb.SizeW, ref tMin, ref tMax))
        {
            return false;
        }
        hitT = tMin > 0f ? tMin : tMax;
        return hitT >= 0f && hitT <= maxDistance;
    }

    private static bool SlabClip1D(float orig, float dir, float lo, float hi, ref float tMin, ref float tMax)
    {
        if (MathF.Abs(dir) < 1e-8f)
        {
            return orig >= lo && orig <= hi;
        }
        float invD = 1f / dir;
        float t0 = (lo - orig) * invD;
        float t1 = (hi - orig) * invD;
        if (t0 > t1)
        {
            (t0, t1) = (t1, t0);
        }
        if (t0 > tMin) tMin = t0;
        if (t1 < tMax) tMax = t1;
        return tMin <= tMax;
    }

    public static void EmitObbCollisionTriangles(
        in ConstructiveObb obb,
        List<Vector3> outVerts,
        List<int> outIndices)
    {
        if (!obb.IsValid)
        {
            return;
        }
        Vector3 u = obb.AxisU * obb.SizeU;
        Vector3 v = obb.AxisV * obb.SizeV;
        Vector3 w = obb.AxisW * obb.SizeW;
        // Ensure right-handed outward winding even if AxisU x AxisV points opposite AxisW
        bool flip = Vector3.Dot(Vector3.Cross(obb.AxisU, obb.AxisV), obb.AxisW) < 0f;

        int b = outVerts.Count;
        Vector3 p000 = obb.Origin;
        Vector3 p100 = p000 + u;
        Vector3 p110 = p100 + v;
        Vector3 p010 = p000 + v;
        Vector3 p001 = p000 + w;
        Vector3 p101 = p100 + w;
        Vector3 p111 = p110 + w;
        Vector3 p011 = p010 + w;

        outVerts.Add(p000); // 0
        outVerts.Add(p100); // 1
        outVerts.Add(p110); // 2
        outVerts.Add(p010); // 3
        outVerts.Add(p001); // 4
        outVerts.Add(p101); // 5
        outVerts.Add(p111); // 6
        outVerts.Add(p011); // 7

        static void AddQuad(List<int> idx, int i0, int i1, int i2, int i3, bool f)
        {
            if (!f)
            {
                idx.Add(i0); idx.Add(i1); idx.Add(i2);
                idx.Add(i0); idx.Add(i2); idx.Add(i3);
            }
            else
            {
                idx.Add(i0); idx.Add(i2); idx.Add(i1);
                idx.Add(i0); idx.Add(i3); idx.Add(i2);
            }
        }

        AddQuad(outIndices, b + 4, b + 5, b + 6, b + 7, flip); // +w
        AddQuad(outIndices, b + 0, b + 3, b + 2, b + 1, flip); // -w
        AddQuad(outIndices, b + 0, b + 4, b + 7, b + 3, flip); // -u
        AddQuad(outIndices, b + 5, b + 1, b + 2, b + 6, flip); // +u
        AddQuad(outIndices, b + 0, b + 1, b + 5, b + 4, flip); // -v
        AddQuad(outIndices, b + 7, b + 6, b + 2, b + 3, flip); // +v
    }

    /// <summary>
    /// Computes the exact 2D convex cross-section of an intact cell <paramref name="cu"/> intersected
    /// with the mitered trapezoid of <paramref name="seg"/> in local (u, d) coordinates (CCW order).
    /// Shared identically by Render, Box3D, and Core raycast.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int TryGetIntactCellCrossSection(
        in WallBaySegment seg,
        short cu,
        float cw,
        Span<Vector2> outPolyUD,
        bool quoinMinActive = false,
        bool quoinMaxActive = false)
    {
        float cellU0 = cu * cw;
        float cellU1 = cellU0 + cw;
        int nInt = GetIntactCellUIntervals(in seg, cellU0, cellU1, quoinMinActive, quoinMaxActive, out Vector2 i0, out Vector2 i1);
        if (nInt == 0)
        {
            return 0;
        }
        if (nInt == 1)
        {
            return TryGetIntactCellCrossSectionForUInterval(in seg, i0.X, i0.Y, outPolyUD);
        }
        // Single-polygon legacy callers get the wider piece; multi-piece callers iterate GetIntactCellUIntervals + ForUInterval directly
        Vector2 pick = (i0.Y - i0.X) >= (i1.Y - i1.X) ? i0 : i1;
        int cnt = TryGetIntactCellCrossSectionForUInterval(in seg, pick.X, pick.Y, outPolyUD);
        if (cnt >= 3) return cnt;
        Vector2 alt = (i0.Y - i0.X) >= (i1.Y - i1.X) ? i1 : i0;
        return TryGetIntactCellCrossSectionForUInterval(in seg, alt.X, alt.Y, outPolyUD);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int TryGetIntactCellCrossSectionForUInterval(
        in WallBaySegment seg,
        float cellU0,
        float cellU1,
        Span<Vector2> outPolyUD)
    {
        if (seg.WallThicknessM < 0.02f || seg.UMax <= seg.UMin + 1e-4f || seg.UMaxInner <= seg.UMinInner + 1e-4f || cellU1 <= cellU0 + 1e-4f)
        {
            return 0;
        }
        float negT = -seg.WallThicknessM;

        Span<Vector2> bufA = stackalloc Vector2[8];
        Span<Vector2> bufB = stackalloc Vector2[8];
        bufA[0] = new Vector2(seg.UMin, 0f);
        bufA[1] = new Vector2(seg.UMinInner, negT);
        bufA[2] = new Vector2(seg.UMaxInner, negT);
        bufA[3] = new Vector2(seg.UMax, 0f);

        int n1 = ClipPolyMinU(bufA, 4, cellU0, bufB);
        if (n1 < 3)
        {
            return 0;
        }
        int n2 = ClipPolyMaxU(bufB, n1, cellU1, bufA);
        if (n2 < 3)
        {
            return 0;
        }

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

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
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

    /// <summary>
    /// Single-authority RCGA tile vertex UV + COLOR.g (pal | hasWin&lt;&lt;5 | facadeStyle&lt;&lt;6) packer shared between
    /// WorldCityRenderer and regression tests.
    /// Constructive WallBay zones never fall through to the blind Qu/Qv fallback loop.
    /// </summary>
    public static void PackTileProceduralWindowChannels(
        SionCityCatalog catalog,
        RcgaTileGeometry tile,
        UnpackedRcgaRenderTile unpacked,
        ReadOnlySpan<int> cwIndices,
        Span<Vector2> uvs,
        Span<Vector4> colorsRgba)
    {
        var positions = unpacked.Positions;
        var norms = unpacked.Normals;
        int vertCount = positions.Length;
        var triDu = new float[vertCount];
        var triDv = new float[vertCount];
        var segUvAssigned = new bool[vertCount];
        var vertFacadeStyle = new ConstructiveFacadeStyle[vertCount];

        for (int bi = 0; bi < tile.Buildings.Length; bi++)
        {
            ref readonly var bh = ref tile.Buildings[bi];
            var bm = catalog.Buildings[bh.BuildingId];
            var zones = catalog.GetZonesForBuilding(bh.BuildingId);

            int zoneTriCursor = unpacked.BldgIdxOffsets[bi];
            for (int z = 0; z < bh.ZoneCount; z++)
            {
                ref readonly var sl = ref tile.Slices[bh.FirstZoneSliceIndex + z];
                CgaMaterialClass zoneMat = z < zones.Length ? zones[z].MaterialClass : CgaMaterialClass.Masonry;
                bool zoneEligible = z < zones.Length &&
                    catalog.SupportsZoneProceduralWindows(bh.BuildingId, (byte)z, in zones[z]);
                SionCityCatalog.FortressWallZoneData? zData = null;
                if (zoneEligible && catalog.TryGetConstructiveZoneData(bh.BuildingId, z, out var zd) && zd.Segments.Length > 0)
                {
                    zData = zd;
                }

                for (int t = 0; t + 2 < sl.RenderIndexCount; t += 3)
                {
                    int v0 = cwIndices[zoneTriCursor + t];
                    int v1 = cwIndices[zoneTriCursor + t + 1];
                    int v2 = cwIndices[zoneTriCursor + t + 2];

                    int p0 = (int)MathF.Round(colorsRgba[v0].Y * 255f) & 31;
                    int p1 = (int)MathF.Round(colorsRgba[v1].Y * 255f) & 31;
                    int p2 = (int)MathF.Round(colorsRgba[v2].Y * 255f) & 31;

                    if (MathF.Abs(norms[v0].Y) >= 0.35f ||
                        MathF.Abs(norms[v1].Y) >= 0.35f ||
                        MathF.Abs(norms[v2].Y) >= 0.35f)
                    {
                        if (!segUvAssigned[v0])
                        {
                            colorsRgba[v0].Y = ConstructiveKitCatalog.PackPaletteColorG(
                                p0, hasWindows: false, ConstructiveKitCatalog.ClassifyFacadeStyle(bm.MicroZone, zoneMat, p0));
                        }
                        if (!segUvAssigned[v1])
                        {
                            colorsRgba[v1].Y = ConstructiveKitCatalog.PackPaletteColorG(
                                p1, hasWindows: false, ConstructiveKitCatalog.ClassifyFacadeStyle(bm.MicroZone, zoneMat, p1));
                        }
                        if (!segUvAssigned[v2])
                        {
                            colorsRgba[v2].Y = ConstructiveKitCatalog.PackPaletteColorG(
                                p2, hasWindows: false, ConstructiveKitCatalog.ClassifyFacadeStyle(bm.MicroZone, zoneMat, p2));
                        }
                        continue;
                    }

                    if (p0 == 11 && p1 == 11 && p2 == 11)
                    {
                        var style11 = ConstructiveKitCatalog.ClassifyFacadeStyle(bm.MicroZone, zoneMat, 11);
                        float g11 = ConstructiveKitCatalog.PackPaletteColorG(11, hasWindows: false, style11);
                        vertFacadeStyle[v0] = style11;
                        vertFacadeStyle[v1] = style11;
                        vertFacadeStyle[v2] = style11;
                        if (!segUvAssigned[v0]) colorsRgba[v0].Y = g11;
                        if (!segUvAssigned[v1]) colorsRgba[v1].Y = g11;
                        if (!segUvAssigned[v2]) colorsRgba[v2].Y = g11;

                        float du = MathF.Max(uvs[v0].X, MathF.Max(uvs[v1].X, uvs[v2].X));
                        float dv = MathF.Max(uvs[v0].Y, MathF.Max(uvs[v1].Y, uvs[v2].Y));
                        if (du >= 0.35f && dv >= 0.45f)
                        {
                            triDu[v0] = MathF.Max(triDu[v0], du);
                            triDu[v1] = MathF.Max(triDu[v1], du);
                            triDu[v2] = MathF.Max(triDu[v2], du);
                            triDv[v0] = MathF.Max(triDv[v0], dv);
                            triDv[v1] = MathF.Max(triDv[v1], dv);
                            triDv[v2] = MathF.Max(triDv[v2], dv);
                        }
                    }
                    else if (zoneEligible &&
                        zData is not null &&
                        p1 == p0 && p2 == p0 &&
                        SupportsProceduralWindows((byte)p0, zoneMat))
                    {
                        var wallStyle = ConstructiveKitCatalog.ClassifyFacadeStyle(bm.MicroZone, zoneMat, p0);
                        bool assignedWin = false;
                        int triIdx = t / 3;
                        if (triIdx < zData.RenderTriSegIndex.Length)
                        {
                            sbyte sIdx = zData.RenderTriSegIndex[triIdx];
                            if (sIdx >= 0 && sIdx < zData.Segments.Length)
                            {
                                ref readonly var seg = ref zData.Segments[sIdx];
                                var prof = catalog.ConstructiveProfiles[zData.ProfileIndices[sIdx]];
                                float spanU = seg.UMax - seg.UMin;
                                float segVisYBot = catalog.GetSegmentVisYBot(in seg);
                                float spanY = seg.YTop - segVisYBot;
                                if (prof.ProcWinCols > 0 && spanU >= 1.6f && spanY >= SegmentCellGrid.MinProceduralWindowBayHeightM)
                                {
                                    float dotN = norms[v0].X * seg.N_Out.X + norms[v0].Z * seg.N_Out.Z;
                                    if (dotN > 0.70f)
                                    {
                                        int nStories = SegmentCellGrid.ComputeProceduralStoryCount(spanY);
                                        float uvYScale = (nStories * SegmentCellGrid.ProceduralStoryHeightM) / spanY;
                                        float encodedG = ConstructiveKitCatalog.PackPaletteColorG(p0, hasWindows: true, wallStyle);
                                        for (int k = 0; k < 3; k++)
                                        {
                                            int vk = k == 0 ? v0 : (k == 1 ? v1 : v2);
                                            var p = positions[vk];
                                            float lu = p.X * seg.T_U.X + p.Z * seg.T_U.Z;
                                            uvs[vk] = new Vector2(
                                                Math.Clamp((lu - seg.UMin) / spanU, 0f, 1f) * prof.ProcWinCols,
                                                (p.Y - segVisYBot) * uvYScale);
                                            colorsRgba[vk].Y = encodedG;
                                            segUvAssigned[vk] = true;
                                        }
                                        assignedWin = true;
                                    }
                                }
                            }
                        }

                        if (!assignedWin)
                        {
                            float plainG = ConstructiveKitCatalog.PackPaletteColorG(p0, hasWindows: false, wallStyle);
                            if (!segUvAssigned[v0]) colorsRgba[v0].Y = plainG;
                            if (!segUvAssigned[v1]) colorsRgba[v1].Y = plainG;
                            if (!segUvAssigned[v2]) colorsRgba[v2].Y = plainG;
                        }
                    }
                    else
                    {
                        // Fallback for crepis residential/civic walls lacking constructive segments:
                        // assign position-anchored procedural window UVs on flat coplanar triangles,
                        // preserving the resolved wallStyle (e.g. HeritageOldTown vs SwissCrepis).
                        if ((zData is null || zData.Segments.Length == 0) &&
                            p0 is >= 2 and <= 6 && p1 == p0 && p2 == p0 &&
                            Vector3.Dot(norms[v0], norms[v1]) > 0.96f &&
                            Vector3.Dot(norms[v0], norms[v2]) > 0.96f)
                        {
                            var n0 = norms[v0];
                            float nLen = MathF.Sqrt(n0.X * n0.X + n0.Z * n0.Z);
                            if (nLen > 0.5f)
                            {
                                float tx = -n0.Z / nLen;
                                float tz = n0.X / nLen;
                                var fallbackStyle = ConstructiveKitCatalog.ClassifyFacadeStyle(bm.MicroZone, zoneMat, p0);
                                float encodedG = ConstructiveKitCatalog.PackPaletteColorG(
                                    p0, hasWindows: true, fallbackStyle);
                                for (int k = 0; k < 3; k++)
                                {
                                    int vk = k == 0 ? v0 : (k == 1 ? v1 : v2);
                                    var p = positions[vk];
                                    float lu = p.X * tx + p.Z * tz;
                                    uvs[vk] = new Vector2(lu / 2.65f, MathF.Max(0.05f, p.Y - bm.GroundY));
                                    colorsRgba[vk].Y = encodedG;
                                    segUvAssigned[vk] = true;
                                }
                            }
                        }
                        if (!segUvAssigned[v0] && p0 != 11)
                        {
                            colorsRgba[v0].Y = ConstructiveKitCatalog.PackPaletteColorG(
                                p0, hasWindows: false, ConstructiveKitCatalog.ClassifyFacadeStyle(bm.MicroZone, zoneMat, p0));
                        }
                        if (!segUvAssigned[v1] && p1 != 11)
                        {
                            colorsRgba[v1].Y = ConstructiveKitCatalog.PackPaletteColorG(
                                p1, hasWindows: false, ConstructiveKitCatalog.ClassifyFacadeStyle(bm.MicroZone, zoneMat, p1));
                        }
                        if (!segUvAssigned[v2] && p2 != 11)
                        {
                            colorsRgba[v2].Y = ConstructiveKitCatalog.PackPaletteColorG(
                                p2, hasWindows: false, ConstructiveKitCatalog.ClassifyFacadeStyle(bm.MicroZone, zoneMat, p2));
                        }
                    }
                }
                zoneTriCursor += sl.RenderIndexCount;
            }
        }

        for (int v = 0; v < vertCount; v++)
        {
            if (segUvAssigned[v])
            {
                continue;
            }
            float du = triDu[v];
            if (du <= 0f)
            {
                continue;
            }
            int pal = (int)MathF.Round(colorsRgba[v].Y * 255f) & 31;
            if (pal == 11 && triDv[v] >= 0.45f)
            {
                int glassCols = Math.Max(1, (int)MathF.Round(du / 1.15f));
                uvs[v] = new Vector2(
                    Math.Clamp(uvs[v].X / du, 0f, 1f) * glassCols,
                    Math.Clamp(uvs[v].Y / triDv[v], 0f, 1f));
                colorsRgba[v].Y = ConstructiveKitCatalog.PackPaletteColorG(11, hasWindows: true, vertFacadeStyle[v]);
            }
        }
    }

    public const float BalconyDepthM = 1.05f;
    public const float MinBalconyClearanceAboveTerrainM = 2.2f;
    private const ulong FramedWindowMasonryMask = (1UL << 38) - 1UL;

    /// <summary>
    /// Returns true iff the building currently has at least one non-collapsed pitched RoofSegment zone.
    /// Collapsing a building's pitched roof zone(s) immediately suppresses overhanging roof eaves.
    /// </summary>
    public static bool HasIntactPitchedRoof(ReadOnlySpan<CgaZoneMeta> zones, int zoneCount, ulong collapsedMask)
    {
        int count = Math.Min(zoneCount, zones.Length);
        for (int zi = 0; zi < count; zi++)
        {
            if ((collapsedMask & (1UL << zi)) != 0UL)
            {
                continue;
            }
            ref readonly var zc = ref zones[zi];
            if (zc.Kind == CgaZoneKind.RoofSegment && (zc.BoundsMax.Y - zc.BoundsMin.Y) > 0.65f)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Single-authority structural-breach predicate for balconies and overhanging roof eaves:
    /// - True when a WallCell has missing masonry OR a FramedWindowUnit has lost structural masonry primitives (0..37).
    /// - False when a FramedWindowUnit only had glass (38..43) or shutters (44..47) shattered by small arms,
    ///   so reinforced-concrete balconies and eaves never vaporize on single-pane glass shatter.
    /// </summary>
    public static bool IsCellStructurallyBreached(
        SionCityDestructionState destruction,
        ushort buildingId,
        byte zoneIndex,
        byte segIndex,
        short cu,
        short cv)
    {
        var wallKey = new WallCellKey(buildingId, zoneIndex, segIndex, cu, cv);
        if (destruction.TryGetWallCellState(in wallKey, out var wallCell) && wallCell!.MissingCount > 0)
        {
            return true;
        }
        var winKey = new WallCellKey(buildingId, zoneIndex, segIndex, cu, cv, (byte)ConstructiveMemberKind.FramedWindowUnit);
        if (destruction.TryGetWallCellState(in winKey, out var winCell) &&
            (winCell!.MissingLo & FramedWindowMasonryMask) != 0UL)
        {
            return true;
        }
        return false;
    }

    /// <summary>
    /// Single-authority SwissCrepis cantilevered concrete balcony span planner shared between
    /// WorldCityRenderer.BuildTileArticulationMesh and regression tests.
    /// Enforces exact 2D footprint clearance (no self-AABB suppression on diagonal buildings; blocks
    /// concave self-overlap and neighbor overlaps) and local uphill terrain clearance (&gt;= 2.2 m).
    /// </summary>
    public static int ComputeSwissCrepisBalconySpans(
        SionCityCatalog catalog,
        ushort buildingId,
        in WallBaySegment seg,
        in ConstructiveWallProfile prof,
        bool hasWinOvr,
        bool bldgIsMultiStory,
        float bldgMinWallY,
        float segVisYBot,
        Span<BalconySpanSpec> outSpans,
        TerrainField? terrain = null,
        bool staticTerrainOnly = false)
    {
        float spanU = seg.UMax - seg.UMin;
        if (outSpans.IsEmpty ||
            !bldgIsMultiStory ||
            hasWinOvr ||
            prof.ProcWinCols < 4 ||
            spanU < 6.5f ||
            seg.YBot < bldgMinWallY + 2.2f)
        {
            return 0;
        }

        // Building + face-direction hash so balconies stack vertically across upper floors on the same street elevation
        int nxQ = (int)MathF.Round(seg.N_Out.X * 2f);
        int nzQ = (int)MathF.Round(seg.N_Out.Z * 2f);
        uint fh = (uint)(buildingId * 2654435761u ^ (uint)(nxQ + 7) * 2246822519u ^ (uint)(nzQ + 13) * 3266489917u);
        fh ^= fh >> 16;
        fh *= 2246822519u;
        fh ^= fh >> 13;
        if ((fh & 0xFF) >= 122)
        {
            return 0;
        }

        float colW = spanU / prof.ProcWinCols;
        int balcCount = prof.ProcWinCols >= 8 ? 2 : 1;
        int written = 0;

        for (int bk = 0; bk < balcCount && written < outSpans.Length; bk++)
        {
            float bU0, bU1;
            if (balcCount == 1)
            {
                int cStart = 1;
                int cEnd = prof.ProcWinCols - 1;
                bU0 = seg.UMin + cStart * colW + 0.08f;
                bU1 = seg.UMin + cEnd * colW - 0.08f;
                const float maxW = 7.6f;
                if (bU1 - bU0 > maxW)
                {
                    float mid = 0.5f * (bU0 + bU1);
                    bU0 = mid - maxW * 0.5f;
                    bU1 = mid + maxW * 0.5f;
                }
            }
            else
            {
                int clusterCols = Math.Min(3, Math.Max(2, (prof.ProcWinCols - 3) / 2));
                int cStart = bk == 0 ? 1 : (prof.ProcWinCols - 1 - clusterCols);
                int cEnd = cStart + clusterCols;
                bU0 = seg.UMin + cStart * colW + 0.08f;
                bU1 = seg.UMin + cEnd * colW - 0.08f;
            }

            if (bU1 - bU0 < 2.2f)
            {
                continue;
            }

            float slabY0 = segVisYBot - 0.05f;
            float slabY1 = segVisYBot + 0.09f;
            float railTopY1 = slabY1 + 0.98f;
            if (railTopY1 > seg.YTop - 0.10f)
            {
                continue;
            }

            // Local uphill terrain clearance: NEVER emit a balcony < 2.2m above local sidewalk grade
            float localTerrainMaxY = catalog.GetSpanTerrainMaxY(in seg, bU0, bU1, depthOutM: BalconyDepthM, terrain: terrain, staticTerrainOnly: staticTerrainOnly);
            if (slabY0 - localTerrainMaxY < MinBalconyClearanceAboveTerrainM)
            {
                continue;
            }

            // Exact 2D footprint clearance across mid-depth (0.55m) and outer edge (1.25m) + self-wall overhang test
            if (catalog.OverhangIntersectsSelfWall(buildingId, in seg, bU0, bU1, dMin: 0.06f, dMax: BalconyDepthM + 0.05f, slabY0, railTopY1, clearanceM: 0.05f))
            {
                continue;
            }
            float uMid = 0.5f * (bU0 + bU1);
            bool blocked = false;
            for (int di = 0; di < 2 && !blocked; di++)
            {
                float dCheck = di == 0 ? 0.55f : 1.25f;
                Vector3 pL = seg.LocalToWorld(bU0, slabY1, dCheck);
                Vector3 pM = seg.LocalToWorld(uMid, slabY1, dCheck);
                Vector3 pR = seg.LocalToWorld(bU1, slabY1, dCheck);
                if (catalog.IsInsideOrNearBuildingFootprintXz(pL.X, pL.Z, 0.20f, buildingId) ||
                    catalog.IsInsideOrNearBuildingFootprintXz(pM.X, pM.Z, 0.20f, buildingId) ||
                    catalog.IsInsideOrNearBuildingFootprintXz(pR.X, pR.Z, 0.20f, buildingId))
                {
                    blocked = true;
                }
            }
            if (blocked)
            {
                continue;
            }

            outSpans[written++] = new BalconySpanSpec(bU0, bU1, slabY0, slabY1, railTopY1);
        }

        return written;
    }

    /// <summary>
    /// Single-authority SwissCrepis overhanging roof eave eligibility check shared between
    /// WorldCityRenderer.BuildTileArticulationMesh and regression tests.
    /// Uses exact 2D footprint clearance (no AABB self-suppression) and requires an intact pitched roof.
    /// </summary>
    public static bool CanEmitSwissCrepisRoofEave(
        SionCityCatalog catalog,
        ushort buildingId,
        in WallBaySegment seg,
        bool bldgHasIntactPitchedRoof,
        float bldgMaxWallY)
    {
        float spanU = seg.UMax - seg.UMin;
        if (!bldgHasIntactPitchedRoof ||
            !float.IsFinite(bldgMaxWallY) ||
            seg.YTop < bldgMaxWallY - 0.35f ||
            spanU < 2.2f)
        {
            return false;
        }

        // 1. Exact self-wall overhang intersection check (catches reflex L/U wings across full eave span [UMin-0.08..UMax+0.08])
        if (catalog.OverhangIntersectsSelfWall(
            buildingId, in seg,
            seg.UMin - 0.08f, seg.UMax + 0.08f,
            dMin: 0.06f, dMax: 0.60f,
            seg.YTop - 0.80f, seg.YTop + 0.80f,
            clearanceM: 0.05f))
        {
            return false;
        }

        // 2. Dense U sampling along [uL..uR] at mid-overhang (0.30m) and outer fascia (0.62m)
        float inset = MathF.Min(0.45f, spanU * 0.20f);
        float uL = seg.UMin + inset;
        float uR = seg.UMax - inset;
        float usableSpan = MathF.Max(0f, uR - uL);
        int uSteps = Math.Max(3, (int)MathF.Ceiling(spanU / 1.0f));
        const float pad = 0.12f;

        for (int i = 0; i <= uSteps; i++)
        {
            float u = uL + usableSpan * (i / (float)uSteps);
            Vector3 pMidD = seg.LocalToWorld(u, seg.YTop, 0.30f);
            Vector3 pOutD = seg.LocalToWorld(u, seg.YTop, 0.62f);
            if (catalog.IsInsideOrNearBuildingFootprintXz(pMidD.X, pMidD.Z, pad, buildingId) ||
                catalog.IsInsideOrNearBuildingFootprintXz(pOutD.X, pOutD.Z, pad, buildingId))
            {
                return false;
            }
        }
        return true;
    }
}
