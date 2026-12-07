using System;
using System.Collections.Generic;
using Godot;
using RustToDust.HbGpu;
using RustToDust.ThingBridge;

namespace RustToDust.Client;

/// <summary>
/// Translates Thing 2 <see cref="ThingFrameResult"/> render commands directly onto an
/// <see cref="HbGpuCanvas"/> in a single Vulkan draw call (zero Godot Control widgets).
/// </summary>
public sealed class ThingHbGpuRenderer
{
    private const float Kappa = 0.5522847498f;

    private readonly Dictionary<uint, (float Wght, float Wdth, float Slnt)> _fontAxes = new();
    private readonly Stack<(Rect2 Rect, uint MinPacked, uint MaxPacked)> _clipStack = new(16);

    public void RegisterFontAxes(uint thingFontId, float wght, float wdth = 100f, float slnt = 0f)
    {
        _fontAxes[thingFontId] = (wght, wdth, slnt);
    }

    public void Render(
        ThingFrameResult frame,
        HbGpuCanvas canvas,
        float viewportW,
        float viewportH,
        Action<string, string, Rect2, HbGpuCanvas, uint, uint>? onEmbed = null)
    {
        canvas.BeginFrame();

        _clipStack.Clear();
        var rootRect = new Rect2(0f, 0f, MathF.Max(1f, viewportW), MathF.Max(1f, viewportH));
        HbGpuCommandWriter.PackClipRect(rootRect.Position.X, rootRect.Position.Y, rootRect.Size.X, rootRect.Size.Y,
            out uint rootMin, out uint rootMax);
        _clipStack.Push((rootRect, rootMin, rootMax));

        ThingCmd[] commands = frame.Commands;
        ThingGlyph[] glyphs = frame.Glyphs;
        ThingPoint[] points = frame.Points;
        int upem = canvas.Fonts.GetMetrics(HbGpuCanvas.DefaultFontId).Upem;

        for (int i = 0; i < commands.Length; i++)
        {
            ref readonly ThingCmd cmd = ref commands[i];
            var (curClipRect, clipMin, clipMax) = _clipStack.Peek();

            switch (cmd.Kind)
            {
                case ThingNative.CmdClipPush:
                {
                    var next = new Rect2(cmd.X, cmd.Y, MathF.Max(0f, cmd.W), MathF.Max(0f, cmd.H));
                    Rect2 intersected = curClipRect.Intersection(next);
                    HbGpuCommandWriter.PackClipRect(
                        intersected.Position.X,
                        intersected.Position.Y,
                        intersected.Size.X,
                        intersected.Size.Y,
                        out uint minP,
                        out uint maxP);
                    _clipStack.Push((intersected, minP, maxP));
                    break;
                }

                case ThingNative.CmdClipPop:
                {
                    if (_clipStack.Count > 1)
                    {
                        _clipStack.Pop();
                    }
                    break;
                }

                case ThingNative.CmdFillRect:
                {
                    if (cmd.W <= 0f || cmd.H <= 0f || cmd.Color.A == 0)
                    {
                        break;
                    }
                    Color col = ToColor(cmd.Color);
                    if (cmd.RadiusOrSize <= 0.5f)
                    {
                        canvas.DrawRectFilled(cmd.X, cmd.Y, cmd.W, cmd.H, col, clipMin, clipMax);
                    }
                    else
                    {
                        DrawRoundedRectFilled(canvas, cmd.X, cmd.Y, cmd.W, cmd.H, cmd.RadiusOrSize, col, clipMin, clipMax);
                    }
                    break;
                }

                case ThingNative.CmdStrokeRect:
                {
                    if (cmd.W <= 0f || cmd.H <= 0f || cmd.StrokeWidth <= 0f || cmd.Color.A == 0)
                    {
                        break;
                    }
                    Color col = ToColor(cmd.Color);
                    if (cmd.RadiusOrSize <= 0.5f)
                    {
                        canvas.DrawRectOutline(cmd.X, cmd.Y, cmd.W, cmd.H, cmd.StrokeWidth, col, clipMin, clipMax);
                    }
                    else
                    {
                        DrawRoundedRectStroked(canvas, cmd.X, cmd.Y, cmd.W, cmd.H, cmd.RadiusOrSize, cmd.StrokeWidth, col, clipMin, clipMax);
                    }
                    break;
                }

                case ThingNative.CmdText:
                {
                    if (cmd.Len1 == 0 || cmd.Color.A == 0 || upem <= 0)
                    {
                        break;
                    }
                    uint start = cmd.Off1;
                    uint end = start + cmd.Len1;
                    if (end > (uint)glyphs.Length)
                    {
                        break;
                    }

                    (float wght, float wdth, float slnt) axes = _fontAxes.TryGetValue(cmd.Off2, out var found)
                        ? found
                        : (450f, 100f, 0f);
                    HbGpuStyleKey styleKey = HbGpuStyleKey.FromAxes(HbGpuCanvas.DefaultFontId, axes.wght, axes.wdth, axes.slnt);
                    float scale = cmd.RadiusOrSize / upem;
                    Color col = ToColor(cmd.Color);

                    for (uint gIdx = start; gIdx < end; gIdx++)
                    {
                        ref readonly ThingGlyph g = ref glyphs[gIdx];
                        CachedBlob blob = canvas.Blobs.GetOrEncodeGlyph(
                            canvas.Fonts,
                            HbGpuCanvas.DefaultFontId,
                            g.Id,
                            styleKey.QWght,
                            styleKey.QWdth,
                            styleKey.QSlnt);
                        if (blob.IsValid)
                        {
                            canvas.Writer.DrawBlob(
                                blob,
                                cmd.X + g.X,
                                cmd.Y + g.Y,
                                scale, 0f,
                                0f, -scale,
                                0f, 0f,
                                col.R, col.G, col.B, col.A,
                                stemDarken: true,
                                clipMinPacked: clipMin,
                                clipMaxPacked: clipMax);
                        }
                    }
                    break;
                }

                case ThingNative.CmdPolyline:
                {
                    if (cmd.Len1 < 2 || cmd.StrokeWidth <= 0f || cmd.Color.A == 0)
                    {
                        break;
                    }
                    uint start = cmd.Off1;
                    uint end = start + cmd.Len1;
                    if (end > (uint)points.Length)
                    {
                        break;
                    }
                    Color col = ToColor(cmd.Color);
                    for (uint p = start; p + 1 < end; p++)
                    {
                        canvas.DrawLineSegment(
                            points[p].X, points[p].Y,
                            points[p + 1].X, points[p + 1].Y,
                            cmd.StrokeWidth,
                            col,
                            clipMin,
                            clipMax);
                    }
                    break;
                }

                case ThingNative.CmdPolygon:
                {
                    if (cmd.Len1 < 3 || cmd.Color.A == 0)
                    {
                        break;
                    }
                    uint start = cmd.Off1;
                    uint end = start + cmd.Len1;
                    if (end > (uint)points.Length)
                    {
                        break;
                    }
                    DrawPolygonFilled(canvas, points.AsSpan((int)start, (int)cmd.Len1), ToColor(cmd.Color), clipMin, clipMax);
                    break;
                }

                case ThingNative.CmdEmbed:
                {
                    if (onEmbed is not null)
                    {
                        string slotKind = frame.ReadSpanUtf8(cmd.Off1, cmd.Len1);
                        string slotId = frame.ReadSpanUtf8(cmd.Off2, cmd.Len2);
                        onEmbed(slotKind, slotId, new Rect2(cmd.X, cmd.Y, cmd.W, cmd.H), canvas, clipMin, clipMax);
                    }
                    break;
                }
            }
        }

        canvas.EndFrameAndSubmit();
    }

    private static Color ToColor(ThingRgba c) =>
        new(c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f);

    private static void DrawRoundedRectFilled(
        HbGpuCanvas canvas,
        float x, float y, float w, float h,
        float radius,
        Color col,
        uint clipMin, uint clipMax)
    {
        float r = MathF.Min(radius, MathF.Min(w, h) * 0.5f);
        float rx = r / w * 1000f;
        float ry = r / h * 1000f;

        Span<byte> verbs = stackalloc byte[10];
        Span<float> args = stackalloc float[34];
        WriteRoundedRectContour(verbs, args, -500f, -500f, 500f, 500f, rx, ry, ccw: true, out int vCount, out int aCount);

        CachedBlob blob = canvas.Blobs.EncodeDynamicPath(HbGpuVectorShapes.DesignUpem, verbs[..vCount], args[..aCount]);
        if (blob.IsValid)
        {
            canvas.Writer.DrawBlob(
                blob,
                x + w * 0.5f, y + h * 0.5f,
                w * 0.001f, 0f,
                0f, -h * 0.001f,
                0f, 0f,
                col.R, col.G, col.B, col.A,
                stemDarken: false,
                clipMinPacked: clipMin,
                clipMaxPacked: clipMax);
        }
    }

    private static void DrawRoundedRectStroked(
        HbGpuCanvas canvas,
        float x, float y, float w, float h,
        float radius,
        float strokeWidth,
        Color col,
        uint clipMin, uint clipMax)
    {
        if (strokeWidth * 2f >= w || strokeWidth * 2f >= h)
        {
            DrawRoundedRectFilled(canvas, x, y, w, h, radius, col, clipMin, clipMax);
            return;
        }

        float rOut = MathF.Min(radius, MathF.Min(w, h) * 0.5f);
        float rxOut = rOut / w * 1000f;
        float ryOut = rOut / h * 1000f;

        float sx = strokeWidth / w * 1000f;
        float sy = strokeWidth / h * 1000f;
        float rIn = MathF.Max(0f, rOut - strokeWidth);
        float rxIn = rIn / w * 1000f;
        float ryIn = rIn / h * 1000f;

        Span<byte> verbs = stackalloc byte[20];
        Span<float> args = stackalloc float[68];
        WriteRoundedRectContour(verbs, args, -500f, -500f, 500f, 500f, rxOut, ryOut, ccw: true, out int v1, out int a1);
        WriteRoundedRectContour(verbs[v1..], args[a1..], -500f + sx, -500f + sy, 500f - sx, 500f - sy, rxIn, ryIn, ccw: false, out int v2, out int a2);

        CachedBlob blob = canvas.Blobs.EncodeDynamicPath(HbGpuVectorShapes.DesignUpem, verbs[..(v1 + v2)], args[..(a1 + a2)]);
        if (blob.IsValid)
        {
            canvas.Writer.DrawBlob(
                blob,
                x + w * 0.5f, y + h * 0.5f,
                w * 0.001f, 0f,
                0f, -h * 0.001f,
                0f, 0f,
                col.R, col.G, col.B, col.A,
                stemDarken: false,
                clipMinPacked: clipMin,
                clipMaxPacked: clipMax);
        }
    }

    private static void WriteRoundedRectContour(
        Span<byte> verbs,
        Span<float> args,
        float x0, float y0, float x1, float y1,
        float rx, float ry,
        bool ccw,
        out int v,
        out int a)
    {
        v = 0;
        a = 0;
        float kx = rx * Kappa;
        float ky = ry * Kappa;

        if (ccw)
        {
            // Bottom edge L->R, then BR, TR, TL, BL corners (CCW in Y-up)
            verbs[v++] = (byte)HbGpuPathVerb.Move;
            args[a++] = x0 + rx; args[a++] = y0;

            verbs[v++] = (byte)HbGpuPathVerb.LineTo;
            args[a++] = x1 - rx; args[a++] = y0;

            verbs[v++] = (byte)HbGpuPathVerb.CubicTo;
            args[a++] = x1 - rx + kx; args[a++] = y0;
            args[a++] = x1; args[a++] = y0 + ry - ky;
            args[a++] = x1; args[a++] = y0 + ry;

            verbs[v++] = (byte)HbGpuPathVerb.LineTo;
            args[a++] = x1; args[a++] = y1 - ry;

            verbs[v++] = (byte)HbGpuPathVerb.CubicTo;
            args[a++] = x1; args[a++] = y1 - ry + ky;
            args[a++] = x1 - rx + kx; args[a++] = y1;
            args[a++] = x1 - rx; args[a++] = y1;

            verbs[v++] = (byte)HbGpuPathVerb.LineTo;
            args[a++] = x0 + rx; args[a++] = y1;

            verbs[v++] = (byte)HbGpuPathVerb.CubicTo;
            args[a++] = x0 + rx - kx; args[a++] = y1;
            args[a++] = x0; args[a++] = y1 - ry + ky;
            args[a++] = x0; args[a++] = y1 - ry;

            verbs[v++] = (byte)HbGpuPathVerb.LineTo;
            args[a++] = x0; args[a++] = y0 + ry;

            verbs[v++] = (byte)HbGpuPathVerb.CubicTo;
            args[a++] = x0; args[a++] = y0 + ry - ky;
            args[a++] = x0 + rx - kx; args[a++] = y0;
            args[a++] = x0 + rx; args[a++] = y0;

            verbs[v++] = (byte)HbGpuPathVerb.Close;
        }
        else
        {
            // Reverse winding (CW in Y-up) for inner hole
            verbs[v++] = (byte)HbGpuPathVerb.Move;
            args[a++] = x0 + rx; args[a++] = y0;

            verbs[v++] = (byte)HbGpuPathVerb.CubicTo;
            args[a++] = x0 + rx - kx; args[a++] = y0;
            args[a++] = x0; args[a++] = y0 + ry - ky;
            args[a++] = x0; args[a++] = y0 + ry;

            verbs[v++] = (byte)HbGpuPathVerb.LineTo;
            args[a++] = x0; args[a++] = y1 - ry;

            verbs[v++] = (byte)HbGpuPathVerb.CubicTo;
            args[a++] = x0; args[a++] = y1 - ry + ky;
            args[a++] = x0 + rx - kx; args[a++] = y1;
            args[a++] = x0 + rx; args[a++] = y1;

            verbs[v++] = (byte)HbGpuPathVerb.LineTo;
            args[a++] = x1 - rx; args[a++] = y1;

            verbs[v++] = (byte)HbGpuPathVerb.CubicTo;
            args[a++] = x1 - rx + kx; args[a++] = y1;
            args[a++] = x1; args[a++] = y1 - ry + ky;
            args[a++] = x1; args[a++] = y1 - ry;

            verbs[v++] = (byte)HbGpuPathVerb.LineTo;
            args[a++] = x1; args[a++] = y0 + ry;

            verbs[v++] = (byte)HbGpuPathVerb.CubicTo;
            args[a++] = x1; args[a++] = y0 + ry - ky;
            args[a++] = x1 - rx + kx; args[a++] = y0;
            args[a++] = x1 - rx; args[a++] = y0;

            verbs[v++] = (byte)HbGpuPathVerb.LineTo;
            args[a++] = x0 + rx; args[a++] = y0;

            verbs[v++] = (byte)HbGpuPathVerb.Close;
        }
    }

    private static void DrawPolygonFilled(
        HbGpuCanvas canvas,
        ReadOnlySpan<ThingPoint> pts,
        Color col,
        uint clipMin, uint clipMax)
    {
        float minX = pts[0].X, maxX = pts[0].X;
        float minY = pts[0].Y, maxY = pts[0].Y;
        for (int i = 1; i < pts.Length; i++)
        {
            minX = MathF.Min(minX, pts[i].X);
            maxX = MathF.Max(maxX, pts[i].X);
            minY = MathF.Min(minY, pts[i].Y);
            maxY = MathF.Max(maxY, pts[i].Y);
        }

        float w = maxX - minX;
        float h = maxY - minY;
        if (w < 1e-3f || h < 1e-3f)
        {
            return;
        }

        float cx = (minX + maxX) * 0.5f;
        float cy = (minY + maxY) * 0.5f;
        int n = pts.Length;
        byte[] verbs = new byte[n + 1];
        float[] args = new float[n * 2];

        for (int i = 0; i < n; i++)
        {
            verbs[i] = i == 0 ? (byte)HbGpuPathVerb.Move : (byte)HbGpuPathVerb.LineTo;
            args[i * 2] = (pts[i].X - cx) / w * 1000f;
            args[i * 2 + 1] = -(pts[i].Y - cy) / h * 1000f;
        }
        verbs[n] = (byte)HbGpuPathVerb.Close;

        CachedBlob blob = canvas.Blobs.EncodeDynamicPath(HbGpuVectorShapes.DesignUpem, verbs, args);
        if (blob.IsValid)
        {
            canvas.Writer.DrawBlob(
                blob,
                cx, cy,
                w * 0.001f, 0f,
                0f, -h * 0.001f,
                0f, 0f,
                col.R, col.G, col.B, col.A,
                stemDarken: false,
                clipMinPacked: clipMin,
                clipMaxPacked: clipMax);
        }
    }
}
