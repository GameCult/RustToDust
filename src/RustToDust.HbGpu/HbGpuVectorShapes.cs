using System;

namespace RustToDust.HbGpu;

/// <summary>
/// Encodes canonical UI/HUD vector primitives into HarfBuzz hb-gpu RGBA16I blobs
/// in a 1000-unit design space ([-500 .. +500] or [0 .. 1000]).
/// </summary>
public static class HbGpuVectorShapes
{
    public const uint DesignUpem = 1000u;

    private static readonly byte[] RectVerbs = { (byte)HbGpuPathVerb.Rect };
    private static readonly float[] UnitFilledRectArgs = { -500f, -500f, 1000f, 1000f, float.NaN };

    private static readonly byte[] CircleVerbs = { (byte)HbGpuPathVerb.Circle };
    private static readonly float[] UnitFilledCircleArgs = { 0f, 0f, 500f, float.NaN };

    // L-corner bracket centered around (0,0) pointing into (+X, +Y), design space 1000x1000
    // Thickness paramB in thousandths (e.g. 100 = 10% of arm length)
    private static readonly byte[] CornerBracketVerbs =
    {
        (byte)HbGpuPathVerb.Move,
        (byte)HbGpuPathVerb.LineTo,
        (byte)HbGpuPathVerb.LineTo,
        (byte)HbGpuPathVerb.LineTo,
        (byte)HbGpuPathVerb.LineTo,
        (byte)HbGpuPathVerb.LineTo,
        (byte)HbGpuPathVerb.Close
    };

    // Equilateral/tactical chevron pointing +Y (Y-up in design space -> -Y in Y-down screen)
    private static readonly byte[] ChevronVerbs =
    {
        (byte)HbGpuPathVerb.Move,
        (byte)HbGpuPathVerb.LineTo,
        (byte)HbGpuPathVerb.LineTo,
        (byte)HbGpuPathVerb.LineTo,
        (byte)HbGpuPathVerb.Close
    };
    private static readonly float[] ChevronArgs =
    {
        0f, 500f,
        420f, -380f,
        0f, -140f,
        -420f, -380f
    };

    // Solid directional arrow pointing +Y in design space
    private static readonly float[] ArrowArgs =
    {
        0f, 520f,
        400f, -360f,
        0f, -180f,
        -400f, -360f
    };

    // Diamond blip centered at (0,0)
    private static readonly float[] DiamondArgs =
    {
        0f, 500f,
        500f, 0f,
        0f, -500f,
        -500f, 0f
    };

    public static CachedBlob GetUnitFilledRect(HbGpuBlobCache cache) =>
        cache.GetOrEncodeStaticPath(
            new VectorBlobKey(VectorShapeKind.UnitFilledRect, 0, 0),
            DesignUpem,
            RectVerbs,
            UnitFilledRectArgs);

    public static CachedBlob GetUnitFilledCircle(HbGpuBlobCache cache) =>
        cache.GetOrEncodeStaticPath(
            new VectorBlobKey(VectorShapeKind.UnitCircleFill, 0, 0),
            DesignUpem,
            CircleVerbs,
            UnitFilledCircleArgs);

    public static CachedBlob GetUnitRingStroke(HbGpuBlobCache cache, ushort strokeUnits = 24)
    {
        var key = new VectorBlobKey(VectorShapeKind.UnitRingStroke, strokeUnits, 0);
        if (cache.TryGetStaticPath(key, out CachedBlob cached))
        {
            return cached;
        }

        Span<float> args = stackalloc float[4];
        args[0] = 0f;
        args[1] = 0f;
        args[2] = 500f;
        args[3] = strokeUnits;
        return cache.GetOrEncodeStaticPath(key, DesignUpem, CircleVerbs, args);
    }

    public static CachedBlob GetTargetBracketCorner(HbGpuBlobCache cache, ushort thicknessUnits = 120)
    {
        var key = new VectorBlobKey(VectorShapeKind.TargetBracketCorner, thicknessUnits, 0);
        if (cache.TryGetStaticPath(key, out CachedBlob cached))
        {
            return cached;
        }

        float t = Math.Clamp((float)thicknessUnits, 10f, 450f);
        Span<float> args = stackalloc float[12];
        args[0] = 0f; args[1] = 0f;
        args[2] = 1000f; args[3] = 0f;
        args[4] = 1000f; args[5] = -t;
        args[6] = t; args[7] = -t;
        args[8] = t; args[9] = -1000f;
        args[10] = 0f; args[11] = -1000f;
        return cache.GetOrEncodeStaticPath(key, DesignUpem, CornerBracketVerbs, args);
    }

    public static CachedBlob GetChevronTriangle(HbGpuBlobCache cache) =>
        cache.GetOrEncodeStaticPath(
            new VectorBlobKey(VectorShapeKind.ChevronTriangle, 0, 0),
            DesignUpem,
            ChevronVerbs,
            ChevronArgs);

    public static CachedBlob GetDirectionalArrow(HbGpuBlobCache cache) =>
        cache.GetOrEncodeStaticPath(
            new VectorBlobKey(VectorShapeKind.DirectionalArrow, 0, 0),
            DesignUpem,
            ChevronVerbs,
            ArrowArgs);

    public static CachedBlob GetDiamondBlip(HbGpuBlobCache cache) =>
        cache.GetOrEncodeStaticPath(
            new VectorBlobKey(VectorShapeKind.DiamondBlip, 0, 0),
            DesignUpem,
            ChevronVerbs,
            DiamondArgs);

    /// <summary>
    /// Returns a permanently cached static stroked circular arc in design space (radius=500, Y-up).
    /// Eliminates per-frame dynamic atlas uploads for fixed/quantized HUD arcs.
    /// </summary>
    public static CachedBlob GetStaticArcStroke(
        HbGpuBlobCache cache,
        VectorBlobKey key,
        float startRad,
        float endRad,
        float radius = 500f,
        float halfThickness = 32f)
    {
        if (cache.TryGetStaticPath(key, out CachedBlob cached))
        {
            return cached;
        }

        float sweep = endRad - startRad;
        if (MathF.Abs(sweep) < 1e-4f)
        {
            return default;
        }

        Span<byte> verbs = stackalloc byte[19]; // max 1 + 8 + 1 + 8 + 1
        Span<float> args = stackalloc float[100]; // max 2 + 8*6 + 2 + 8*6
        BuildArcPath(startRad, endRad, radius, halfThickness, verbs, args, out int vCount, out int aCount);
        return cache.GetOrEncodeStaticPath(key, DesignUpem, verbs[..vCount], args[..aCount]);
    }

    /// <summary>
    /// Encodes a stroked circular arc in design space (radius=500, Y-up) using cubic Bezier segments.
    /// Useful for thermal heat arcs and directional incoming-hit arcs.
    /// Angles are in radians counter-clockwise from +X (Y-up).
    /// </summary>
    public static CachedBlob EncodeArcStrokeDynamic(
        HbGpuBlobCache cache,
        float startRad,
        float endRad,
        float radius = 500f,
        float halfThickness = 32f)
    {
        float sweep = endRad - startRad;
        if (MathF.Abs(sweep) < 1e-4f)
        {
            return default;
        }

        Span<byte> verbs = stackalloc byte[19];
        Span<float> args = stackalloc float[100];
        BuildArcPath(startRad, endRad, radius, halfThickness, verbs, args, out int vCount, out int aCount);
        return cache.EncodeDynamicPath(DesignUpem, verbs[..vCount], args[..aCount]);
    }

    private static void BuildArcPath(
        float startRad,
        float endRad,
        float radius,
        float halfThickness,
        Span<byte> verbs,
        Span<float> args,
        out int v,
        out int a)
    {
        float sweep = endRad - startRad;
        int segs = Math.Clamp((int)MathF.Ceiling(MathF.Abs(sweep) / (MathF.PI * 0.4f)), 1, 8);
        float rOut = radius + halfThickness;
        float rIn = MathF.Max(1f, radius - halfThickness);
        float dt = sweep / segs;
        float k = (4f / 3f) * MathF.Tan(dt * 0.25f);

        v = 0;
        a = 0;

        float ca0 = MathF.Cos(startRad);
        float sa0 = MathF.Sin(startRad);
        verbs[v++] = (byte)HbGpuPathVerb.Move;
        args[a++] = rOut * ca0;
        args[a++] = rOut * sa0;

        for (int i = 0; i < segs; i++)
        {
            float t0 = startRad + i * dt;
            float t1 = t0 + dt;
            float c0 = MathF.Cos(t0), s0 = MathF.Sin(t0);
            float c1 = MathF.Cos(t1), s1 = MathF.Sin(t1);
            verbs[v++] = (byte)HbGpuPathVerb.CubicTo;
            args[a++] = rOut * (c0 - k * s0);
            args[a++] = rOut * (s0 + k * c0);
            args[a++] = rOut * (c1 + k * s1);
            args[a++] = rOut * (s1 - k * c1);
            args[a++] = rOut * c1;
            args[a++] = rOut * s1;
        }

        float ce = MathF.Cos(endRad);
        float se = MathF.Sin(endRad);
        verbs[v++] = (byte)HbGpuPathVerb.LineTo;
        args[a++] = rIn * ce;
        args[a++] = rIn * se;

        for (int i = segs - 1; i >= 0; i--)
        {
            float t1 = startRad + (i + 1) * dt;
            float t0 = startRad + i * dt;
            float c1 = MathF.Cos(t1), s1 = MathF.Sin(t1);
            float c0 = MathF.Cos(t0), s0 = MathF.Sin(t0);
            verbs[v++] = (byte)HbGpuPathVerb.CubicTo;
            args[a++] = rIn * (c1 + k * s1);
            args[a++] = rIn * (s1 - k * c1);
            args[a++] = rIn * (c0 - k * s0);
            args[a++] = rIn * (s0 + k * c0);
            args[a++] = rIn * c0;
            args[a++] = rIn * s0;
        }

        verbs[v++] = (byte)HbGpuPathVerb.Close;
    }
}
