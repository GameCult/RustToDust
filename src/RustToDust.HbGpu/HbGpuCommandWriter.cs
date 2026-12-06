using System;

namespace RustToDust.HbGpu;

/// <summary>
/// Zero-allocation CPU quad builder and text shaper writing 80-byte HbGpuQuadInstance records.
/// </summary>
public sealed unsafe class HbGpuCommandWriter
{
    public const int MaxQuads = 4096;
    public const int ShapingScratchCapacity = 1024;

    private readonly HbGpuQuadInstance[] _quads = new HbGpuQuadInstance[MaxQuads];
    private readonly RtdHbShapedGlyph[] _shapedScratch = new RtdHbShapedGlyph[ShapingScratchCapacity];

    public int QuadCount { get; private set; }

    public ReadOnlySpan<HbGpuQuadInstance> Quads => _quads.AsSpan(0, QuadCount);

    public HbGpuQuadInstance[] RawBuffer => _quads;

    public void BeginFrame()
    {
        QuadCount = 0;
    }

    public static uint PackClipCoord(float minVal, float maxVal)
    {
        ushort lo = (ushort)Math.Clamp((int)MathF.Floor(minVal), 0, 65535);
        ushort hi = (ushort)Math.Clamp((int)MathF.Ceiling(maxVal), 0, 65535);
        return (uint)lo | ((uint)hi << 16);
    }

    public static void PackClipRect(
        float x, float y, float w, float h,
        out uint clipMinPacked,
        out uint clipMaxPacked)
    {
        ushort x0 = (ushort)Math.Clamp((int)MathF.Floor(x), 0, 65535);
        ushort y0 = (ushort)Math.Clamp((int)MathF.Floor(y), 0, 65535);
        ushort x1 = (ushort)Math.Clamp((int)MathF.Ceiling(x + w), 0, 65535);
        ushort y1 = (ushort)Math.Clamp((int)MathF.Ceiling(y + h), 0, 65535);
        clipMinPacked = (uint)x0 | ((uint)y0 << 16);
        clipMaxPacked = (uint)x1 | ((uint)y1 << 16);
    }

    public bool TryAddQuad(in HbGpuQuadInstance quad)
    {
        if (QuadCount >= MaxQuads)
        {
            return false;
        }

        _quads[QuadCount++] = quad;
        return true;
    }

    public void DrawBlob(
        in CachedBlob blob,
        float screenX,
        float screenY,
        float m00,
        float m01,
        float m10,
        float m11,
        float anchorEmX,
        float anchorEmY,
        float r,
        float g,
        float b,
        float a,
        bool stemDarken = false,
        uint clipMinPacked = 0,
        uint clipMaxPacked = HbGpuQuadInstance.Unclipped,
        uint extraFlags = 0u)
    {
        if (!blob.IsValid || QuadCount >= MaxQuads)
        {
            return;
        }

        _quads[QuadCount++] = new HbGpuQuadInstance
        {
            EmMinX = blob.MinX,
            EmMinY = blob.MinY,
            EmMaxX = blob.MaxX,
            EmMaxY = blob.MaxY,
            AnchorEmX = anchorEmX,
            AnchorEmY = anchorEmY,
            ScreenX = screenX,
            ScreenY = screenY,
            M00 = m00,
            M01 = m01,
            M10 = m10,
            M11 = m11,
            ColorR = r,
            ColorG = g,
            ColorB = b,
            ColorA = a,
            AtlasTexelOffset = blob.AtlasOffset,
            Flags = (stemDarken ? HbGpuQuadInstance.FlagStemDarken : 0u) | extraFlags,
            ClipMinPacked = clipMinPacked,
            ClipMaxPacked = clipMaxPacked
        };
    }

    public float MeasureTextWidth(
        ReadOnlySpan<char> text,
        float fontSizePx,
        HbGpuFontCache fonts,
        byte fontId = 0,
        float wght = 200f,
        float wdth = 100f,
        float slnt = 0f,
        HbGpuFeatureFlags features = HbGpuFeatureFlags.Default)
    {
        if (text.IsEmpty)
        {
            return 0f;
        }

        HbGpuStyleKey styleKey = HbGpuStyleKey.FromAxes(fontId, wght, wdth, slnt);
        IntPtr fontHandle = fonts.GetOrCreateStyle(styleKey);
        int upem = fonts.GetMetrics(fontId).Upem;
        float scale = fontSizePx / upem;

        uint glyphCount;
        fixed (char* textPtr = text)
        fixed (RtdHbShapedGlyph* outPtr = _shapedScratch)
        {
            glyphCount = HbGpuNative.ShapeUtf16(
                fontHandle,
                textPtr,
                (uint)text.Length,
                (uint)features,
                outPtr,
                (uint)_shapedScratch.Length);
        }

        int count = (int)Math.Min(glyphCount, (uint)_shapedScratch.Length);
        int adv = 0;
        for (int i = 0; i < count; i++)
        {
            adv += _shapedScratch[i].XAdvance;
        }

        return adv * scale;
    }

    /// <summary>
    /// Shapes UTF-16 text directly and appends glyph quads. (x, baselineY) is the pen baseline origin in logical pixels (Y-down).
    /// Returns the total horizontal advance in logical pixels.
    /// </summary>
    public float DrawTextUtf16(
        ReadOnlySpan<char> text,
        float x,
        float baselineY,
        float fontSizePx,
        float r,
        float g,
        float b,
        float a,
        HbGpuFontCache fonts,
        HbGpuBlobCache blobs,
        byte fontId = 0,
        float wght = 200f,
        float wdth = 100f,
        float slnt = 0f,
        HbGpuFeatureFlags features = HbGpuFeatureFlags.Default,
        bool stemDarken = true,
        uint clipMinPacked = 0,
        uint clipMaxPacked = HbGpuQuadInstance.Unclipped)
    {
        if (text.IsEmpty)
        {
            return 0f;
        }

        HbGpuStyleKey styleKey = HbGpuStyleKey.FromAxes(fontId, wght, wdth, slnt);
        IntPtr fontHandle = fonts.GetOrCreateStyle(styleKey);
        int upem = fonts.GetMetrics(fontId).Upem;
        float scale = fontSizePx / upem;

        uint glyphCount;
        fixed (char* textPtr = text)
        fixed (RtdHbShapedGlyph* outPtr = _shapedScratch)
        {
            glyphCount = HbGpuNative.ShapeUtf16(
                fontHandle,
                textPtr,
                (uint)text.Length,
                (uint)features,
                outPtr,
                (uint)_shapedScratch.Length);
        }

        int count = (int)Math.Min(glyphCount, (uint)_shapedScratch.Length);
        float penX = x;
        float penY = baselineY;

        for (int i = 0; i < count; i++)
        {
            RtdHbShapedGlyph sg = _shapedScratch[i];
            CachedBlob blob = blobs.GetOrEncodeGlyph(
                fonts,
                fontId,
                sg.GlyphId,
                styleKey.QWght,
                styleKey.QWdth,
                styleKey.QSlnt);

            if (blob.IsValid && QuadCount < MaxQuads)
            {
                float gx = penX + sg.XOffset * scale;
                float gy = penY - sg.YOffset * scale; // Y-up font offset -> Y-down screen
                _quads[QuadCount++] = new HbGpuQuadInstance
                {
                    EmMinX = blob.MinX,
                    EmMinY = blob.MinY,
                    EmMaxX = blob.MaxX,
                    EmMaxY = blob.MaxY,
                    AnchorEmX = 0f,
                    AnchorEmY = 0f,
                    ScreenX = gx,
                    ScreenY = gy,
                    M00 = scale,
                    M01 = 0f,
                    M10 = 0f,
                    M11 = -scale,
                    ColorR = r,
                    ColorG = g,
                    ColorB = b,
                    ColorA = a,
                    AtlasTexelOffset = blob.AtlasOffset,
                    Flags = stemDarken ? HbGpuQuadInstance.FlagStemDarken : 0u,
                    ClipMinPacked = clipMinPacked,
                    ClipMaxPacked = clipMaxPacked
                };
            }

            penX += sg.XAdvance * scale;
            penY -= sg.YAdvance * scale;
        }

        return penX - x;
    }
}
