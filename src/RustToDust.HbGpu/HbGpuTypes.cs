using System;
using System.Runtime.InteropServices;

namespace RustToDust.HbGpu;

[StructLayout(LayoutKind.Sequential)]
public struct RtdHbFontMetrics
{
    public int Upem;
    public int Ascender;
    public int Descender;
    public int LineGap;
}

[StructLayout(LayoutKind.Sequential)]
public struct RtdHbShapedGlyph
{
    public uint GlyphId;
    public uint Cluster;
    public int XAdvance;
    public int YAdvance;
    public int XOffset;
    public int YOffset;
}

[StructLayout(LayoutKind.Sequential)]
public struct RtdHbExtents
{
    public int MinX;
    public int MinY;
    public int MaxX;
    public int MaxY;
}

/// <summary>
/// 80-byte GPU quad instance matching the std430 SSBO layout in HbGpuCanvas.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct HbGpuQuadInstance
{
    public float EmMinX;
    public float EmMinY;
    public float EmMaxX;
    public float EmMaxY;

    public float AnchorEmX;
    public float AnchorEmY;
    public float ScreenX;
    public float ScreenY;

    public float M00;
    public float M01;
    public float M10;
    public float M11;

    public float ColorR;
    public float ColorG;
    public float ColorB;
    public float ColorA;

    public uint AtlasTexelOffset;
    public uint Flags;
    public uint ClipMinPacked;
    public uint ClipMaxPacked;

    public const uint FlagStemDarken = 1u;
    public const uint FlagSolidRect = 2u;
    public const uint Unclipped = 0xFFFFFFFFu;
}

[Flags]
public enum HbGpuFeatureFlags : uint
{
    None = 0u,
    Calt = 1u << 0,
    Liga = 1u << 1,
    Default = Calt | Liga
}

public enum HbGpuPathVerb : byte
{
    Move = 0,
    LineTo = 1,
    QuadTo = 2,
    CubicTo = 3,
    Close = 4,
    Line = 5,
    Rect = 6,
    Circle = 7
}

public enum HbGpuShaderStage : uint
{
    Vertex = 0,
    Fragment = 1
}

public enum HbGpuShaderKind : uint
{
    Shared = 0,
    Draw = 1
}

public enum VectorShapeKind : ushort
{
    UnitFilledRect = 1,
    UnitCircleFill = 2,
    UnitRingStroke = 3,
    CornerLBracket = 4,
    TargetBracketCorner = 5,
    DirectionalArrow = 6,
    ChevronTriangle = 7,
    DiamondBlip = 8,
    HitMarkerArm = 9,
    StrippedHatchX = 10,
    PanelFrame = 11,
    HardpointBracket = 12,
    ThermalHeatArc = 13,
    IncomingHitArc = 14,
    Custom = 100
}

public readonly record struct HbGpuStyleKey(byte FontId, ushort QWght, ushort QWdth, short QSlnt)
{
    public static ushort QuantizeWeight(float wght) =>
        (ushort)Math.Clamp((int)MathF.Round(wght), 100, 1000);

    public static ushort QuantizeWidth(float wdth) =>
        (ushort)Math.Clamp((int)MathF.Round(wdth * 10f), 500, 2000);

    public static short QuantizeSlant(float slnt) =>
        (short)Math.Clamp((int)MathF.Round(slnt * 10f), -200, 200);

    public static HbGpuStyleKey FromAxes(byte fontId, float wght, float wdth, float slnt) =>
        new(fontId, QuantizeWeight(wght), QuantizeWidth(wdth), QuantizeSlant(slnt));
}

public readonly record struct GlyphBlobKey(byte FontId, uint GlyphId, ushort QWght, ushort QWdth, short QSlnt);

public readonly record struct VectorBlobKey(VectorShapeKind Kind, ushort ParamA, ushort ParamB, uint ParamC = 0);

public readonly record struct CachedBlob(
    uint AtlasOffset,
    short MinX,
    short MinY,
    short MaxX,
    short MaxY,
    uint TexelCount,
    bool IsEmpty)
{
    public bool IsValid => TexelCount > 0 && !IsEmpty;
}
