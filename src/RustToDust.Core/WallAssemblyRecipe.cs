using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace RustToDust.Core;

public enum WallPrimitiveRole : byte
{
    OuterMoellon = 0,
    Boutisse = 1,
    InnerMoellon = 2,
    Blocage = 3,
}

public enum WallBondKind : byte
{
    Bed = 0,
    Head = 1,
    ParementBlocage = 2,
    BoutisseTie = 3,
    BlocageCore = 4,
}

public readonly record struct WallRecipePrimitive(
    int Id,
    WallPrimitiveRole Role,
    string MeshVariant,
    int MeshVariantIndex,
    int Course,
    float UMinM,
    float UMaxM,
    float YMinM,
    float YMaxM,
    float DMinM,
    float DMaxM,
    float MassKg,
    bool WrapsU,
    bool AnchoredToIntactNeighbor,
    float BlockSeed)
{
    public float CenterU => 0.5f * (UMinM + UMaxM);
    public float CenterY => 0.5f * (YMinM + YMaxM);
    public float CenterD => 0.5f * (DMinM + DMaxM);
    public float SizeU => UMaxM - UMinM;
    public float SizeY => YMaxM - YMinM;
    public float SizeD => DMaxM - DMinM;
}

public readonly record struct WallRecipeBond(
    int NodeA,
    int NodeB,
    WallBondKind InterfaceKind,
    float InterfaceFactor,
    float ContactAreaM2,
    Vector3 MortarMinLocal,
    Vector3 MortarMaxLocal);

public readonly record struct WallRecipeBoundaryLink(
    sbyte NeighborDx,
    sbyte NeighborDy,
    int NodeLocal,
    int NodeNeighbor,
    WallBondKind InterfaceKind,
    float InterfaceFactor,
    float ContactAreaM2,
    Vector3 MortarMinLocal,
    Vector3 MortarMaxLocal);

/// <summary>
/// Single-source-of-truth 2.0 m x 2.0 m wall cell assembly recipe loaded from
/// <c>assets/materials/&lt;materialId&gt;/assembly_recipe.json</c>.
/// Pure C# with zero Godot dependencies.
/// </summary>
public sealed class WallAssemblyRecipe
{
    public const string ValereMaterialId = "valere_fortress_wall";
    public const int ExpectedPrimitiveCount = 84;
    public const int AtomicMeshBucketCount = 12; // Moellon_0..5 (0..5), Boutisse_0..1 (6..7), Blocage_0..3 (8..11)

    private static readonly object Gate = new();
    private static WallAssemblyRecipe? _cachedValere;

    private WallAssemblyRecipe(
        int version,
        string materialId,
        byte paletteId,
        float cellWidthM,
        float cellHeightM,
        float defaultWallThicknessM,
        float mortarBondStrength,
        float mortarThicknessM,
        float[] courseHeightsM,
        WallRecipePrimitive[] primitives,
        WallRecipeBond[] bonds,
        WallRecipeBoundaryLink[] boundaryLinks,
        int[][] bondIndicesByNode,
        int[][] boundaryLinkIndicesByNode)
    {
        Version = version;
        MaterialId = materialId;
        PaletteId = paletteId;
        CellWidthM = cellWidthM;
        CellHeightM = cellHeightM;
        DefaultWallThicknessM = defaultWallThicknessM;
        MortarBondStrength = mortarBondStrength;
        MortarThicknessM = mortarThicknessM;
        CourseHeightsM = courseHeightsM;
        Primitives = primitives;
        Bonds = bonds;
        BoundaryLinks = boundaryLinks;
        BondIndicesByNode = bondIndicesByNode;
        BoundaryLinkIndicesByNode = boundaryLinkIndicesByNode;
    }

    public int Version { get; }
    public string MaterialId { get; }
    public byte PaletteId { get; }
    public float CellWidthM { get; }
    public float CellHeightM { get; }
    public float DefaultWallThicknessM { get; }
    public float MortarBondStrength { get; }
    public float MortarThicknessM { get; }
    public float[] CourseHeightsM { get; }
    public WallRecipePrimitive[] Primitives { get; }
    public WallRecipeBond[] Bonds { get; }
    public WallRecipeBoundaryLink[] BoundaryLinks { get; }
    public int[][] BondIndicesByNode { get; }
    public int[][] BoundaryLinkIndicesByNode { get; }

    public static string LocateRecipeJson(string materialId = ValereMaterialId)
    {
        string dir = AssetPathResolver.LocateSubdirectory(
            Path.Combine("materials", materialId),
            d => File.Exists(Path.Combine(d, "assembly_recipe.json")),
            $"containing '{materialId}/assembly_recipe.json'");
        return Path.Combine(dir, "assembly_recipe.json");
    }

    public static WallAssemblyRecipe LoadValereOrThrow()
    {
        lock (Gate)
        {
            if (_cachedValere is not null)
            {
                return _cachedValere;
            }
        }

        string path = LocateRecipeJson(ValereMaterialId);
        var loaded = LoadFromFile(path);
        lock (Gate)
        {
            _cachedValere ??= loaded;
            return _cachedValere;
        }
    }

    public static WallAssemblyRecipe LoadFromFile(string jsonPath)
    {
        if (string.IsNullOrWhiteSpace(jsonPath) || !File.Exists(jsonPath))
        {
            throw new FileNotFoundException($"Wall assembly recipe JSON not found: '{jsonPath}'.", jsonPath);
        }

        using var fs = File.OpenRead(jsonPath);
        using var doc = JsonDocument.Parse(fs);
        var root = doc.RootElement;

        int version = root.GetProperty("version").GetInt32();
        string materialId = root.GetProperty("materialId").GetString() ?? string.Empty;
        byte paletteId = (byte)root.GetProperty("paletteId").GetInt32();
        float cellWidthM = root.GetProperty("cellWidthM").GetSingle();
        float cellHeightM = root.GetProperty("cellHeightM").GetSingle();
        float defaultWallThicknessM = root.GetProperty("defaultWallThicknessM").GetSingle();
        float mortarBondStrength = root.GetProperty("mortarBondStrength").GetSingle();
        float mortarThicknessM = root.GetProperty("mortarThicknessM").GetSingle();

        var courseArr = root.GetProperty("courseHeightsM");
        var courseHeights = new float[courseArr.GetArrayLength()];
        for (int i = 0; i < courseHeights.Length; i++)
        {
            courseHeights[i] = courseArr[i].GetSingle();
        }

        var primArr = root.GetProperty("primitives");
        int primCount = primArr.GetArrayLength();
        if (primCount <= 0 || primCount > 128)
        {
            throw new InvalidDataException($"Invalid primitive count {primCount} in '{jsonPath}' (expected 1..128).");
        }
        var primitives = new WallRecipePrimitive[primCount];
        var seen = new bool[primCount];
        foreach (var pe in primArr.EnumerateArray())
        {
            int id = pe.GetProperty("id").GetInt32();
            if ((uint)id >= (uint)primCount || seen[id])
            {
                throw new InvalidDataException($"Invalid or duplicate primitive id {id} in '{jsonPath}'.");
            }
            seen[id] = true;

            string roleStr = pe.GetProperty("role").GetString() ?? string.Empty;
            string variant = pe.GetProperty("meshVariant").GetString() ?? string.Empty;
            primitives[id] = new WallRecipePrimitive(
                Id: id,
                Role: ParseRole(roleStr, jsonPath),
                MeshVariant: variant,
                MeshVariantIndex: ParseMeshVariantIndex(variant, jsonPath),
                Course: pe.GetProperty("course").GetInt32(),
                UMinM: pe.GetProperty("uMinM").GetSingle(),
                UMaxM: pe.GetProperty("uMaxM").GetSingle(),
                YMinM: pe.GetProperty("yMinM").GetSingle(),
                YMaxM: pe.GetProperty("yMaxM").GetSingle(),
                DMinM: pe.GetProperty("dMinM").GetSingle(),
                DMaxM: pe.GetProperty("dMaxM").GetSingle(),
                MassKg: pe.GetProperty("massKg").GetSingle(),
                WrapsU: pe.GetProperty("wrapsU").GetBoolean(),
                AnchoredToIntactNeighbor: pe.GetProperty("anchoredToIntactNeighbor").GetBoolean(),
                BlockSeed: pe.GetProperty("blockSeed").GetSingle());
        }

        var bondsArr = root.GetProperty("bonds");
        var bonds = new WallRecipeBond[bondsArr.GetArrayLength()];
        var bondLists = new List<int>[primCount];
        for (int i = 0; i < primCount; i++)
        {
            bondLists[i] = new List<int>(8);
        }

        int bi = 0;
        foreach (var be in bondsArr.EnumerateArray())
        {
            int a = be.GetProperty("nodeA").GetInt32();
            int b = be.GetProperty("nodeB").GetInt32();
            if ((uint)a >= (uint)primCount || (uint)b >= (uint)primCount || a == b)
            {
                throw new InvalidDataException($"Invalid bond nodes ({a}, {b}) in '{jsonPath}'.");
            }

            bonds[bi] = new WallRecipeBond(
                NodeA: a,
                NodeB: b,
                InterfaceKind: ParseBondKind(be.GetProperty("interfaceKind").GetString() ?? string.Empty, jsonPath),
                InterfaceFactor: be.GetProperty("interfaceFactor").GetSingle(),
                ContactAreaM2: be.GetProperty("contactAreaM2").GetSingle(),
                MortarMinLocal: ReadVec3(be.GetProperty("mortarMinLocal")),
                MortarMaxLocal: ReadVec3(be.GetProperty("mortarMaxLocal")));
            bondLists[a].Add(bi);
            bondLists[b].Add(bi);
            bi++;
        }

        var linksArr = root.GetProperty("boundaryLinks");
        var links = new WallRecipeBoundaryLink[linksArr.GetArrayLength()];
        var linkLists = new List<int>[primCount];
        for (int i = 0; i < primCount; i++)
        {
            linkLists[i] = new List<int>(2);
        }

        int li = 0;
        foreach (var le in linksArr.EnumerateArray())
        {
            int nl = le.GetProperty("nodeLocal").GetInt32();
            int nn = le.GetProperty("nodeNeighbor").GetInt32();
            if ((uint)nl >= (uint)primCount || (uint)nn >= (uint)primCount)
            {
                throw new InvalidDataException($"Invalid boundary link nodes ({nl} -> {nn}) in '{jsonPath}'.");
            }

            links[li] = new WallRecipeBoundaryLink(
                NeighborDx: (sbyte)le.GetProperty("neighborDx").GetInt32(),
                NeighborDy: (sbyte)le.GetProperty("neighborDy").GetInt32(),
                NodeLocal: nl,
                NodeNeighbor: nn,
                InterfaceKind: ParseBondKind(le.GetProperty("interfaceKind").GetString() ?? string.Empty, jsonPath),
                InterfaceFactor: le.GetProperty("interfaceFactor").GetSingle(),
                ContactAreaM2: le.GetProperty("contactAreaM2").GetSingle(),
                MortarMinLocal: ReadVec3(le.GetProperty("mortarMinLocal")),
                MortarMaxLocal: ReadVec3(le.GetProperty("mortarMaxLocal")));
            linkLists[nl].Add(li);
            li++;
        }

        var bondIndicesByNode = new int[primCount][];
        var boundaryLinkIndicesByNode = new int[primCount][];
        for (int i = 0; i < primCount; i++)
        {
            bondIndicesByNode[i] = bondLists[i].ToArray();
            boundaryLinkIndicesByNode[i] = linkLists[i].ToArray();
        }

        return new WallAssemblyRecipe(
            version,
            materialId,
            paletteId,
            cellWidthM,
            cellHeightM,
            defaultWallThicknessM,
            mortarBondStrength,
            mortarThicknessM,
            courseHeights,
            primitives,
            bonds,
            links,
            bondIndicesByNode,
            boundaryLinkIndicesByNode);
    }

    public float ComputeBondResistance(in WallRecipeBond bond, float normalizedHeight01)
    {
        float factor = bond.InterfaceKind == WallBondKind.Bed
            ? bond.InterfaceFactor + 0.15f * Math.Clamp(1f - normalizedHeight01, 0f, 1f)
            : bond.InterfaceFactor;
        return MortarBondStrength * bond.ContactAreaM2 * factor;
    }

    public float ComputeBoundaryBondResistance(in WallRecipeBoundaryLink link, float normalizedHeight01)
    {
        float factor = link.InterfaceKind == WallBondKind.Bed
            ? link.InterfaceFactor + 0.15f * Math.Clamp(1f - normalizedHeight01, 0f, 1f)
            : link.InterfaceFactor;
        return MortarBondStrength * link.ContactAreaM2 * factor;
    }

    /// <summary>
    /// Returns primitive bounds adapted for wall thicknesses &gt; 0.68 m per Section 5.2
    /// without stretching stone faces: outer parement anchors at d=0, inner parement anchors at d=-wallThick,
    /// boutisses tie min(wallThick - 0.12, 0.62) m, and blocage spans [-wallThick + 0.18, -0.18].
    /// </summary>
    public void GetAdaptedDepthRange(
        in WallRecipePrimitive prim,
        float wallThicknessM,
        out float dMinM,
        out float dMaxM)
    {
        float thick = MathF.Max(0.24f, wallThicknessM);
        if (MathF.Abs(thick - DefaultWallThicknessM) <= 0.02f)
        {
            dMinM = prim.DMinM;
            dMaxM = prim.DMaxM;
            return;
        }

        if (thick < DefaultWallThicknessM)
        {
            float scale = thick / DefaultWallThicknessM;
            dMinM = prim.DMinM * scale;
            dMaxM = prim.DMaxM * scale;
            return;
        }

        switch (prim.Role)
        {
            case WallPrimitiveRole.OuterMoellon:
                dMinM = prim.DMinM;
                dMaxM = prim.DMaxM;
                break;
            case WallPrimitiveRole.Boutisse:
                dMaxM = 0f;
                dMinM = -MathF.Max(MathF.Abs(prim.DMinM), MathF.Min(thick - 0.12f, 0.62f));
                break;
            case WallPrimitiveRole.InnerMoellon:
            {
                float shift = -(thick - DefaultWallThicknessM);
                dMinM = prim.DMinM + shift;
                dMaxM = prim.DMaxM + shift;
                break;
            }
            case WallPrimitiveRole.Blocage:
                dMinM = -(thick - 0.18f);
                dMaxM = -0.192f;
                break;
            default:
                dMinM = prim.DMinM;
                dMaxM = prim.DMaxM;
                break;
        }
    }

    /// <summary>
    /// Adapts mortar pocket depth range cleanly to <paramref name="wallThicknessM"/> while
    /// preserving outer/inner parement thickness and stretching core joints only.
    /// </summary>
    public void GetAdaptedMortarDepthRange(
        in WallRecipeBond bond,
        float wallThicknessM,
        out float dMinM,
        out float dMaxM)
    {
        float rawMin = bond.MortarMinLocal.Z;
        float rawMax = bond.MortarMaxLocal.Z;
        float thick = MathF.Max(0.24f, wallThicknessM);
        if (MathF.Abs(thick - DefaultWallThicknessM) <= 0.02f)
        {
            dMinM = rawMin;
            dMaxM = rawMax;
            return;
        }

        if (thick < DefaultWallThicknessM)
        {
            float scale = thick / DefaultWallThicknessM;
            dMinM = rawMin * scale;
            dMaxM = rawMax * scale;
            return;
        }

        float extra = thick - DefaultWallThicknessM;
        var roleA = Primitives[bond.NodeA].Role;
        var roleB = Primitives[bond.NodeB].Role;
        if (roleA == WallPrimitiveRole.InnerMoellon && roleB == WallPrimitiveRole.InnerMoellon)
        {
            dMinM = rawMin - extra;
            dMaxM = rawMax - extra;
        }
        else if (roleA == WallPrimitiveRole.InnerMoellon || roleB == WallPrimitiveRole.InnerMoellon)
        {
            dMinM = rawMin - extra;
            dMaxM = rawMax - extra;
        }
        else if (roleA == WallPrimitiveRole.Blocage || roleB == WallPrimitiveRole.Blocage)
        {
            dMinM = MathF.Min(rawMin, -(thick - 0.19f));
            dMaxM = rawMax;
        }
        else
        {
            dMinM = rawMin;
            dMaxM = rawMax;
        }
    }

    private static WallPrimitiveRole ParseRole(string role, string path) => role switch
    {
        "outer_moellon" => WallPrimitiveRole.OuterMoellon,
        "boutisse" => WallPrimitiveRole.Boutisse,
        "inner_moellon" => WallPrimitiveRole.InnerMoellon,
        "blocage" => WallPrimitiveRole.Blocage,
        _ => throw new InvalidDataException($"Unknown primitive role '{role}' in '{path}'.")
    };

    private static WallBondKind ParseBondKind(string kind, string path) => kind switch
    {
        "bed" => WallBondKind.Bed,
        "head" => WallBondKind.Head,
        "parement_blocage" => WallBondKind.ParementBlocage,
        "boutisse_tie" => WallBondKind.BoutisseTie,
        "blocage_core" => WallBondKind.BlocageCore,
        _ => throw new InvalidDataException($"Unknown bond kind '{kind}' in '{path}'.")
    };

    public static int ParseMeshVariantIndex(string variant, string path = "")
    {
        if (variant.StartsWith("Moellon_", StringComparison.Ordinal) &&
            int.TryParse(variant.AsSpan(8), out int mIdx) && (uint)mIdx < 6u)
        {
            return mIdx;
        }
        if (variant.StartsWith("Boutisse_", StringComparison.Ordinal) &&
            int.TryParse(variant.AsSpan(9), out int btIdx) && (uint)btIdx < 2u)
        {
            return 6 + btIdx;
        }
        if (variant.StartsWith("Blocage_", StringComparison.Ordinal) &&
            int.TryParse(variant.AsSpan(8), out int blIdx) && (uint)blIdx < 4u)
        {
            return 8 + blIdx;
        }
        throw new InvalidDataException($"Unknown meshVariant '{variant}' in '{path}'.");
    }

    private static Vector3 ReadVec3(JsonElement arr) =>
        new(arr[0].GetSingle(), arr[1].GetSingle(), arr[2].GetSingle());
}

public readonly record struct WallBaySegment(
    byte SegIndex,
    Vector3 T_U,
    Vector3 N_Out,
    float PlaneD,
    float UMin,
    float UMax,
    float UMinInner,
    float UMaxInner,
    float YBot,
    float YTop,
    float WallThicknessM)
{
    public Vector3 LocalToWorld(float u, float y, float d) =>
        T_U * u + Vector3.UnitY * y + N_Out * (PlaneD + d);

    public void WorldToLocal(Vector3 p, out float u, out float y, out float d)
    {
        u = Vector3.Dot(p, T_U);
        y = p.Y;
        d = Vector3.Dot(p, N_Out) - PlaneD;
    }

    public void GetURangeAtDepth(float d, out float uLo, out float uHi)
    {
        float t = WallThicknessM > 1e-4f ? Math.Clamp(-d / WallThicknessM, 0f, 1f) : 0f;
        uLo = UMin + (UMinInner - UMin) * t;
        uHi = UMax + (UMaxInner - UMax) * t;
        if (uHi < uLo)
        {
            float mid = 0.5f * (uLo + uHi);
            uLo = mid;
            uHi = mid;
        }
    }

    public float DistanceSqToPoint(Vector3 p)
    {
        WorldToLocal(p, out float u, out float y, out float d);
        float cd = Math.Clamp(d, -WallThicknessM, 0f);
        GetURangeAtDepth(cd, out float uLo, out float uHi);
        float cu = Math.Clamp(u, uLo, uHi);
        float cy = Math.Clamp(y, YBot, YTop);
        float du = u - cu;
        float dy = y - cy;
        float dd = d - cd;
        return du * du + dy * dy + dd * dd;
    }

    public void GetCellRange(float cellW, float cellH, out short minCu, out short maxCu, out short minCv, out short maxCv)
    {
        float allUMin = MathF.Min(UMin, UMinInner);
        float allUMax = MathF.Max(UMax, UMaxInner);
        minCu = (short)MathF.Floor(allUMin / cellW);
        maxCu = (short)MathF.Floor((allUMax - 1e-4f) / cellW);
        minCv = (short)MathF.Floor(YBot / cellH);
        maxCv = (short)MathF.Floor((YTop - 1e-4f) / cellH);
    }

    public bool OverlapsCell(short cellU, short cellV, float cellW, float cellH)
    {
        float u0 = cellU * cellW;
        float u1 = u0 + cellW;
        float y0 = cellV * cellH;
        float y1 = y0 + cellH;
        float allUMin = MathF.Min(UMin, UMinInner);
        float allUMax = MathF.Max(UMax, UMaxInner);
        return u1 > allUMin + 0.02f && u0 < allUMax - 0.02f &&
               y1 > YBot + 0.02f && y0 < YTop - 0.02f;
    }

    public bool TryClipPrimitive(
        WallAssemblyRecipe recipe,
        int primId,
        short cellU,
        short cellV,
        out float u0,
        out float u1,
        out float y0,
        out float y1,
        out float d0,
        out float d1)
    {
        ref readonly var prim = ref recipe.Primitives[primId];
        float baseU = cellU * recipe.CellWidthM;
        float baseY = cellV * recipe.CellHeightM;
        recipe.GetAdaptedDepthRange(in prim, WallThicknessM, out d0, out d1);
        float dMid = 0.5f * (d0 + d1);
        GetURangeAtDepth(dMid, out float segULo, out float segUHi);

        u0 = MathF.Max(baseU + prim.UMinM, segULo);
        u1 = MathF.Min(baseU + prim.UMaxM, segUHi);
        y0 = MathF.Max(baseY + prim.YMinM, YBot);
        y1 = MathF.Min(baseY + prim.YMaxM, YTop);
        return (u1 - u0) >= 0.04f && (y1 - y0) >= 0.04f && (d1 - d0) >= 0.04f;
    }

    public bool TryClipRightNeighborTooth(
        WallAssemblyRecipe recipe,
        int primId,
        short decomposedCellU,
        short cellV,
        out float u0,
        out float u1,
        out float y0,
        out float y1,
        out float d0,
        out float d1)
    {
        short rightCu = (short)(decomposedCellU + 1);
        if (!recipe.Primitives[primId].AnchoredToIntactNeighbor ||
            !OverlapsCell(rightCu, cellV, recipe.CellWidthM, recipe.CellHeightM) ||
            !TryClipPrimitive(recipe, primId, rightCu, cellV, out u0, out u1, out y0, out y1, out d0, out d1))
        {
            u0 = u1 = y0 = y1 = d0 = d1 = 0f;
            return false;
        }
        float cellRightEdge = rightCu * recipe.CellWidthM;
        u1 = MathF.Min(u1, cellRightEdge);
        return (u1 - u0) >= 0.04f;
    }

    public bool TryClipMortarBox(
        Vector3 mortarMinLocal,
        Vector3 mortarMaxLocal,
        float dMinAdapted,
        float dMaxAdapted,
        short cellU,
        short cellV,
        float cellW,
        float cellH,
        out float u0,
        out float u1,
        out float y0,
        out float y1,
        out float d0,
        out float d1)
    {
        float baseU = cellU * cellW;
        float baseY = cellV * cellH;
        d0 = dMinAdapted;
        d1 = dMaxAdapted;
        float dMid = 0.5f * (d0 + d1);
        GetURangeAtDepth(dMid, out float segULo, out float segUHi);

        u0 = MathF.Max(baseU + mortarMinLocal.X, segULo);
        u1 = MathF.Min(baseU + mortarMaxLocal.X, segUHi);
        y0 = MathF.Max(baseY + mortarMinLocal.Y, YBot);
        y1 = MathF.Min(baseY + mortarMaxLocal.Y, YTop);
        return (u1 - u0) >= 0.004f && (y1 - y0) >= 0.004f && (d1 - d0) >= 0.004f;
    }
}
