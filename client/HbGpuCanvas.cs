using System;
using System.IO;
using System.Runtime.InteropServices;
using Godot;
using RustToDust.HbGpu;

namespace RustToDust.Client;

/// <summary>
/// Single-draw-call HarfBuzz 15.2.0 hb-gpu GLSL renderer on Godot 4.7 Forward+ Vulkan RenderingDevice.
/// Safe in --headless / null-RD mode: preserves CPU shaping/layout without allocating RD resources.
/// </summary>
public partial class HbGpuCanvas : Control
{
    public const byte DefaultFontId = 0;
    private const int PushConstantBytes = 80; // mat4 (64) + vec2 viewport (8) + vec2 logicalSize (8)
    private const int AtlasTexWidth = 1024;
    private const int AtlasTexHeight = 256; // 1024 * 256 = 262,144 == HbGpuAtlasAllocator.TotalTexels

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PushConstants
    {
        // Column-major mat4 for GLSL: col 0, col 1, col 2, col 3
        public float C0R0, C0R1, C0R2, C0R3;
        public float C1R0, C1R1, C1R2, C1R3;
        public float C2R0, C2R1, C2R2, C2R3;
        public float C3R0, C3R1, C3R2, C3R3;
        public float ViewportX, ViewportY;
        public float LogicalW, LogicalH;
    }

    private readonly HbGpuFontCache _fontCache = new();
    private readonly HbGpuAtlasAllocator _atlas = new();
    private readonly HbGpuBlobCache _blobCache;
    private readonly HbGpuCommandWriter _writer = new();

    private readonly object _syncLock = new();
    private readonly HbGpuQuadInstance[] _stagedQuads = new HbGpuQuadInstance[HbGpuCommandWriter.MaxQuads];
    private readonly HbGpuQuadInstance[] _renderQuads = new HbGpuQuadInstance[HbGpuCommandWriter.MaxQuads];
    private readonly byte[] _stagedAtlasMirror = new byte[HbGpuAtlasAllocator.TotalBytes];
    private readonly byte[] _renderAtlasMirror = new byte[HbGpuAtlasAllocator.TotalBytes];
    private bool _stagedAtlasDirty;
    private int _stagedQuadCount;
    private float _stagedLogicalW = 1280f;
    private float _stagedLogicalH = 720f;
    private int _stagedPhysW = 1280;
    private int _stagedPhysH = 720;
    private bool _stagedProfilingEnabled;
    private bool _hasStagedFrame;

    private TextureRect? _outputRect;
    private Texture2Drd? _outputTexRd;
    private HbGpuVulkanBackend? _backend;
    private Callable _renderCallable;
    private Callable _disposeCallable;
    private bool _disposed;

    public bool ProfilingEnabled { get; set; }
    public double LastHbGpuMs => _backend?.LastHbGpuMs ?? 0.0;
    public int LastDrawCallCount => _backend?.LastDrawCallCount ?? 0;
    public int LastQuadCount { get; private set; }
    public uint DynamicAtlasCursor => _atlas.DynamicCursor;
    public int AtlasTextureUpdateCount => _backend?.AtlasTextureUpdateCount ?? 0;
    public bool IsVulkanActive => RenderingServer.GetRenderingDevice() is not null;

    public HbGpuFontCache Fonts => _fontCache;
    public HbGpuBlobCache Blobs => _blobCache;
    public HbGpuCommandWriter Writer => _writer;

    public HbGpuCanvas()
    {
        _blobCache = new HbGpuBlobCache(_atlas);
        MouseFilter = MouseFilterEnum.Ignore;
    }

    public override void _Ready()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;

        LoadDefaultKryptonFont();

        if (RenderingServer.GetRenderingDevice() is not null)
        {
            _outputTexRd = new Texture2Drd();
            _outputRect = new TextureRect
            {
                Name = "HbGpuOutput",
                MouseFilter = MouseFilterEnum.Ignore,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.Scale,
                Texture = _outputTexRd,
                Material = new CanvasItemMaterial
                {
                    BlendMode = CanvasItemMaterial.BlendModeEnum.PremultAlpha
                }
            };
            AddChild(_outputRect);
            _outputRect.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

            _backend = new HbGpuVulkanBackend(_outputTexRd);
            _renderCallable = Callable.From(RenderOnRenderThread);
            _disposeCallable = Callable.From(DisposeOnRenderThread);
        }
    }

    private void LoadDefaultKryptonFont()
    {
        if (_fontCache.TryGetMetrics(DefaultFontId, out _))
        {
            return;
        }

        string path = ResolveKryptonPath();
        _fontCache.RegisterFontFromFile(DefaultFontId, path);
    }

    public static string ResolveKryptonPath()
    {
        ClientAssets.EnsureAssetsRootRegistered();
        string[] candidates =
        {
            Path.Combine(ClientAssets.LocateAssetsDirectory(), "fonts", "Krypton.ttf"),
            Path.GetFullPath(Path.Combine(ProjectSettings.GlobalizePath("res://"), "..", "assets", "fonts", "Krypton.ttf")),
            Path.Combine(AppContext.BaseDirectory, "assets", "fonts", "Krypton.ttf")
        };

        foreach (string c in candidates)
        {
            if (File.Exists(c))
            {
                return c;
            }
        }

        throw new FileNotFoundException("Could not locate assets/fonts/Krypton.ttf.");
    }

    public void BeginFrame()
    {
        _blobCache.EnsureBudgetOrReset();
        _writer.BeginFrame();
    }

    public float DrawText(
        ReadOnlySpan<char> text,
        float x,
        float baselineY,
        float fontSizePx,
        Color color,
        float wght = 200f,
        float wdth = 100f,
        float slnt = 0f,
        HbGpuFeatureFlags features = HbGpuFeatureFlags.Default,
        bool stemDarken = true,
        uint clipMinPacked = 0,
        uint clipMaxPacked = HbGpuQuadInstance.Unclipped)
    {
        return _writer.DrawTextUtf16(
            text, x, baselineY, fontSizePx,
            color.R, color.G, color.B, color.A,
            _fontCache, _blobCache,
            DefaultFontId, wght, wdth, slnt,
            features, stemDarken, clipMinPacked, clipMaxPacked);
    }

    public float MeasureTextWidth(
        ReadOnlySpan<char> text,
        float fontSizePx,
        float wght = 200f,
        float wdth = 100f,
        float slnt = 0f,
        HbGpuFeatureFlags features = HbGpuFeatureFlags.Default)
    {
        return _writer.MeasureTextWidth(text, fontSizePx, _fontCache, DefaultFontId, wght, wdth, slnt, features);
    }

    public void DrawRectFilled(float x, float y, float w, float h, Color color,
        uint clipMinPacked = 0, uint clipMaxPacked = HbGpuQuadInstance.Unclipped)
    {
        CachedBlob blob = HbGpuVectorShapes.GetUnitFilledRect(_blobCache);
        float cx = x + w * 0.5f;
        float cy = y + h * 0.5f;
        _writer.DrawBlob(
            blob, cx, cy,
            w * 0.001f, 0f, 0f, -h * 0.001f,
            0f, 0f,
            color.R, color.G, color.B, color.A,
            stemDarken: false, clipMinPacked, clipMaxPacked,
            extraFlags: HbGpuQuadInstance.FlagSolidRect);
    }

    public void DrawLineSegment(float x0, float y0, float x1, float y1, float thicknessPx, Color color,
        uint clipMinPacked = 0, uint clipMaxPacked = HbGpuQuadInstance.Unclipped)
    {
        float dx = x1 - x0;
        float dy = y1 - y0;
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 1e-4f || thicknessPx <= 0f)
        {
            return;
        }

        CachedBlob blob = HbGpuVectorShapes.GetUnitFilledRect(_blobCache);
        float cos = dx / len;
        float sin = dy / len;
        float sx = len * 0.001f;
        float sy = thicknessPx * 0.001f;
        float cx = (x0 + x1) * 0.5f;
        float cy = (y0 + y1) * 0.5f;
        // Rotate unit rect (X along segment, Y perpendicular) in Y-down screen coords
        _writer.DrawBlob(
            blob, cx, cy,
            cos * sx, -sin * sy,
            sin * sx, cos * sy,
            0f, 0f,
            color.R, color.G, color.B, color.A,
            stemDarken: false, clipMinPacked, clipMaxPacked,
            extraFlags: HbGpuQuadInstance.FlagSolidRect);
    }

    public void DrawCircleFilled(float cx, float cy, float radiusPx, Color color,
        uint clipMinPacked = 0, uint clipMaxPacked = HbGpuQuadInstance.Unclipped)
    {
        CachedBlob blob = HbGpuVectorShapes.GetUnitFilledCircle(_blobCache);
        float s = radiusPx * 0.002f;
        _writer.DrawBlob(
            blob, cx, cy,
            s, 0f, 0f, -s,
            0f, 0f,
            color.R, color.G, color.B, color.A,
            stemDarken: false, clipMinPacked, clipMaxPacked);
    }

    public void DrawCircleRing(float cx, float cy, float radiusPx, float strokePx, Color color,
        uint clipMinPacked = 0, uint clipMaxPacked = HbGpuQuadInstance.Unclipped)
    {
        if (radiusPx <= 0f || strokePx <= 0f)
        {
            return;
        }

        ushort strokeUnits = (ushort)Math.Clamp((int)MathF.Round(strokePx / radiusPx * 500f), 2, 480);
        CachedBlob blob = HbGpuVectorShapes.GetUnitRingStroke(_blobCache, strokeUnits);
        float s = radiusPx * 0.002f;
        _writer.DrawBlob(
            blob, cx, cy,
            s, 0f, 0f, -s,
            0f, 0f,
            color.R, color.G, color.B, color.A,
            stemDarken: false, clipMinPacked, clipMaxPacked);
    }

    public void DrawTargetBracketCorner(float cornerX, float cornerY, float armPx, float thicknessPx, int quadrant, Color color)
    {
        if (armPx <= 0f || thicknessPx <= 0f)
        {
            return;
        }

        ushort thickUnits = (ushort)Math.Clamp((int)MathF.Round(thicknessPx / armPx * 1000f), 10, 450);
        CachedBlob blob = HbGpuVectorShapes.GetTargetBracketCorner(_blobCache, thickUnits);
        float s = armPx * 0.001f;
        // Design space: corner at (0,0), X in [0..1000], Y in [-1000..0] (so -emY points down in screen if m11 = -s -> +s).
        // Rotate per quadrant: 0=top-left (+X,+Y), 1=top-right (-X,+Y), 2=bottom-right (-X,-Y), 3=bottom-left (+X,-Y)
        float sx = (quadrant == 1 || quadrant == 2) ? -s : s;
        float sy = (quadrant == 2 || quadrant == 3) ? s : -s;
        _writer.DrawBlob(
            blob, cornerX, cornerY,
            sx, 0f, 0f, sy,
            0f, 0f,
            color.R, color.G, color.B, color.A);
    }

    public void DrawDirectionalArrow(float cx, float cy, float sizePx, float angleRad, Color color)
    {
        CachedBlob blob = HbGpuVectorShapes.GetDirectionalArrow(_blobCache);
        float s = sizePx * 0.001f;
        float cos = MathF.Cos(angleRad);
        float sin = MathF.Sin(angleRad);
        // Angle 0 points right (+X) in screen space; design arrow points +Y, so rotate by angleRad - PI/2 with Y flip
        // Design (0, +500) -> screen (+cos, +sin) * sizePx * 0.5
        _writer.DrawBlob(
            blob, cx, cy,
            -sin * s, cos * s,
            cos * s, sin * s,
            0f, 0f,
            color.R, color.G, color.B, color.A);
    }

    public void DrawChevron(float cx, float cy, float sizePx, float angleRad, Color color)
    {
        CachedBlob blob = HbGpuVectorShapes.GetChevronTriangle(_blobCache);
        float s = sizePx * 0.001f;
        float cos = MathF.Cos(angleRad);
        float sin = MathF.Sin(angleRad);
        _writer.DrawBlob(
            blob, cx, cy,
            -sin * s, cos * s,
            cos * s, sin * s,
            0f, 0f,
            color.R, color.G, color.B, color.A);
    }

    public void DrawDiamond(float cx, float cy, float radiusPx, Color color,
        uint clipMinPacked = 0, uint clipMaxPacked = HbGpuQuadInstance.Unclipped)
    {
        CachedBlob blob = HbGpuVectorShapes.GetDiamondBlip(_blobCache);
        float s = radiusPx * 0.002f;
        _writer.DrawBlob(
            blob, cx, cy,
            s, 0f, 0f, -s,
            0f, 0f,
            color.R, color.G, color.B, color.A,
            stemDarken: false, clipMinPacked, clipMaxPacked);
    }

    public void DrawRectOutline(float x, float y, float w, float h, float thicknessPx, Color color,
        uint clipMinPacked = 0, uint clipMaxPacked = HbGpuQuadInstance.Unclipped)
    {
        if (w <= 0f || h <= 0f || thicknessPx <= 0f)
        {
            return;
        }
        float t = thicknessPx;
        DrawRectFilled(x, y, w, t, color, clipMinPacked, clipMaxPacked);
        DrawRectFilled(x, y + h - t, w, t, color, clipMinPacked, clipMaxPacked);
        DrawRectFilled(x, y + t, t, MathF.Max(0f, h - 2f * t), color, clipMinPacked, clipMaxPacked);
        DrawRectFilled(x + w - t, y + t, t, MathF.Max(0f, h - 2f * t), color, clipMinPacked, clipMaxPacked);
    }

    public void DrawPanelFrame(Rect2 rect, Color bgCol, Color borderCol, Color accentCol,
        float cornerLen = 12f, float borderPx = 1.5f, bool drawBg = true)
    {
        float x = rect.Position.X;
        float y = rect.Position.Y;
        float w = rect.Size.X;
        float h = rect.Size.Y;
        if (w < 2f || h < 2f)
        {
            return;
        }
        if (drawBg)
        {
            DrawRectFilled(x, y, w, h, bgCol);
        }
        DrawRectOutline(x, y, w, h, borderPx, borderCol);

        float arm = MathF.Min(cornerLen, MathF.Min(w, h) * 0.4f);
        float cThick = MathF.Max(borderPx + 0.5f, 2.0f);
        DrawTargetBracketCorner(x, y, arm, cThick, 0, accentCol);
        DrawTargetBracketCorner(x + w, y, arm, cThick, 1, accentCol);
        DrawTargetBracketCorner(x + w, y + h, arm, cThick, 2, accentCol);
        DrawTargetBracketCorner(x, y + h, arm, cThick, 3, accentCol);
    }

    public void DrawArcStrokeStatic(
        float cx,
        float cy,
        float radiusPx,
        float strokePx,
        float startRadScreen,
        float endRadScreen,
        float rotationRadScreen,
        VectorBlobKey key,
        Color color)
    {
        if (radiusPx <= 0f || strokePx <= 0f)
        {
            return;
        }

        float halfThickDesign = Math.Clamp(strokePx / radiusPx * 250f, 2f, 200f);
        CachedBlob blob = HbGpuVectorShapes.GetStaticArcStroke(
            _blobCache, key, -endRadScreen, -startRadScreen, 500f, halfThickDesign);
        float s = radiusPx * 0.002f;
        if (MathF.Abs(rotationRadScreen) < 1e-5f)
        {
            _writer.DrawBlob(
                blob, cx, cy,
                s, 0f, 0f, -s,
                0f, 0f,
                color.R, color.G, color.B, color.A);
        }
        else
        {
            // Rotate Y-up design space clockwise by rotationRadScreen in Y-down screen space:
            // Screen X = s * (cos*ex + sin*ey), Screen Y = s * (sin*ex - cos*ey)
            float cos = MathF.Cos(rotationRadScreen);
            float sin = MathF.Sin(rotationRadScreen);
            _writer.DrawBlob(
                blob, cx, cy,
                cos * s, sin * s,
                sin * s, -cos * s,
                0f, 0f,
                color.R, color.G, color.B, color.A);
        }
    }

    public void DrawArcStrokeDynamic(float cx, float cy, float radiusPx, float strokePx, float startRadScreen, float endRadScreen, Color color)
    {
        if (radiusPx <= 0f || strokePx <= 0f)
        {
            return;
        }

        float sweep = MathF.Abs(endRadScreen - startRadScreen);
        if (sweep < 1e-4f)
        {
            return;
        }

        sweep = MathF.Min(sweep, MathF.PI * 2f);
        float halfSpan = sweep * 0.5f;
        float midRad = (startRadScreen + endRadScreen) * 0.5f;

        uint packed = HbGpuQuadInstance.PackAnalyticArcParams(halfSpan, radiusPx, strokePx, out float rOuterPx);
        float cos = MathF.Cos(midRad);
        float sin = MathF.Sin(midRad);

        _writer.TryAddQuad(new HbGpuQuadInstance
        {
            EmMinX = -1f,
            EmMinY = -1f,
            EmMaxX = 1f,
            EmMaxY = 1f,
            AnchorEmX = 0f,
            AnchorEmY = 0f,
            ScreenX = cx,
            ScreenY = cy,
            M00 = cos * rOuterPx,
            M01 = -sin * rOuterPx,
            M10 = sin * rOuterPx,
            M11 = cos * rOuterPx,
            ColorR = color.R,
            ColorG = color.G,
            ColorB = color.B,
            ColorA = color.A,
            AtlasTexelOffset = packed,
            Flags = HbGpuQuadInstance.FlagAnalyticArc,
            ClipMinPacked = 0u,
            ClipMaxPacked = HbGpuQuadInstance.Unclipped
        });
    }

    public void EndFrameAndSubmit()
    {
        LastQuadCount = _writer.QuadCount;

        if (_backend is null || _disposed)
        {
            _atlas.ClearPending();
            return;
        }

        ComputeViewportSizes(out float logicalW, out float logicalH, out int physW, out int physH);

        lock (_syncLock)
        {
            int count = _writer.QuadCount;
            if (count > 0)
            {
                Array.Copy(_writer.RawBuffer, 0, _stagedQuads, 0, count);
            }
            if (_atlas.PendingChunkCount > 0)
            {
                _atlas.DrainToMirror(_stagedAtlasMirror);
                _stagedAtlasDirty = true;
            }
            _stagedQuadCount = count;
            _stagedLogicalW = logicalW;
            _stagedLogicalH = logicalH;
            _stagedPhysW = physW;
            _stagedPhysH = physH;
            _stagedProfilingEnabled = ProfilingEnabled;
            _hasStagedFrame = true;
        }

        RenderingServer.CallOnRenderThread(_renderCallable);
    }

    private void ComputeViewportSizes(out float logicalW, out float logicalH, out int physW, out int physH)
    {
        Viewport? vp = GetViewport();
        if (vp is null)
        {
            logicalW = MathF.Max(2f, Size.X);
            logicalH = MathF.Max(2f, Size.Y);
            physW = Math.Max(2, Mathf.RoundToInt(logicalW));
            physH = Math.Max(2, Mathf.RoundToInt(logicalH));
            return;
        }

        Vector2 vis = vp.GetVisibleRect().Size;
        if (vis.X < 2f || vis.Y < 2f)
        {
            vis = Size;
        }

        logicalW = MathF.Max(2f, vis.X);
        logicalH = MathF.Max(2f, vis.Y);

        if (vp is SubViewport sv)
        {
            physW = Math.Max(2, sv.Size.X);
            physH = Math.Max(2, sv.Size.Y);
        }
        else
        {
            Vector2 stretchScale = vp.GetStretchTransform().Scale;
            physW = Math.Max(2, Mathf.RoundToInt(logicalW * stretchScale.X));
            physH = Math.Max(2, Mathf.RoundToInt(logicalH * stretchScale.Y));
        }
    }

    private void RenderOnRenderThread()
    {
        if (_backend is null || _disposed)
        {
            return;
        }

        int quadCount;
        bool atlasDirty;
        float logicalW;
        float logicalH;
        int physW;
        int physH;
        bool profilingEnabled;

        lock (_syncLock)
        {
            if (!_hasStagedFrame)
            {
                return;
            }
            _hasStagedFrame = false;
            quadCount = _stagedQuadCount;
            if (quadCount > 0)
            {
                Array.Copy(_stagedQuads, 0, _renderQuads, 0, quadCount);
            }
            atlasDirty = _stagedAtlasDirty;
            if (atlasDirty)
            {
                Buffer.BlockCopy(_stagedAtlasMirror, 0, _renderAtlasMirror, 0, _stagedAtlasMirror.Length);
                _stagedAtlasDirty = false;
            }
            logicalW = _stagedLogicalW;
            logicalH = _stagedLogicalH;
            physW = _stagedPhysW;
            physH = _stagedPhysH;
            profilingEnabled = _stagedProfilingEnabled;
        }

        _backend.ProfilingEnabled = profilingEnabled;
        _backend.RenderFrame(
            _renderQuads,
            quadCount,
            _renderAtlasMirror,
            atlasDirty,
            logicalW,
            logicalH,
            physW,
            physH);
    }

    private void DisposeOnRenderThread()
    {
        _backend?.DisposeRdResources();
    }

    /// <summary>
    /// Synchronously reads back the current offscreen RGBA8 render target from RenderingDevice.
    /// Intended strictly for verification probes/tests.
    /// </summary>
    public bool TryReadbackRgba8(out byte[] data, out int width, out int height)
    {
        byte[]? captured = null;
        int w = 0, h = 0;

        if (_backend is null || RenderingServer.GetRenderingDevice() is null)
        {
            data = Array.Empty<byte>();
            width = 0;
            height = 0;
            return false;
        }

        RenderingServer.CallOnRenderThread(Callable.From(() =>
        {
            _backend.TryReadbackOnRenderThread(out captured, out w, out h);
        }));
        RenderingServer.ForceSync();

        if (captured is null || w <= 0 || h <= 0)
        {
            data = Array.Empty<byte>();
            width = 0;
            height = 0;
            return false;
        }

        data = captured;
        width = w;
        height = h;
        return true;
    }

    public override void _ExitTree()
    {
        ReleaseResources(disposing: true);
    }

    protected override void Dispose(bool disposing)
    {
        ReleaseResources(disposing);
        base.Dispose(disposing);
    }

    private void ReleaseResources(bool disposing)
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        if (disposing)
        {
            if (_outputTexRd is not null)
            {
                _outputTexRd.TextureRdRid = new Rid();
            }

            if (_backend is not null && RenderingServer.GetRenderingDevice() is not null)
            {
                RenderingServer.CallOnRenderThread(_disposeCallable);
                RenderingServer.ForceSync();
            }
        }

        _fontCache.Dispose();
    }

    private sealed class HbGpuVulkanBackend
    {
        private readonly Texture2Drd _outputTexRd;

        private readonly byte[] _quadUploadBytes = new byte[HbGpuCommandWriter.MaxQuads * 80];
        private readonly byte[] _pushConstantBytes = new byte[PushConstantBytes];
        private static readonly Color[] ClearColors = { new Color(0f, 0f, 0f, 0f) };

        private RenderingDevice? _rd;
        private bool _initialized;
        private bool _failed;

        private Rid _shaderRid;
        private Rid _pipelineRid;
        private Rid _nearestSamplerRid;
        private Rid _atlasTexRid;
        private Rid _quadSsboRid;
        private Rid _uniformSetRid;
        private Rid _colorTexRid;
        private Rid _framebufferRid;
        private int _fbWidth;
        private int _fbHeight;

        private ulong _frameIndex;
        private ulong _lastSampledTimestampFrame = ulong.MaxValue;

        public bool ProfilingEnabled { get; set; }
        public double LastHbGpuMs { get; private set; }
        public int LastDrawCallCount { get; private set; }
        public int AtlasTextureUpdateCount { get; private set; }

        public HbGpuVulkanBackend(Texture2Drd outputTexRd)
        {
            _outputTexRd = outputTexRd;
        }

        public void RenderFrame(
            HbGpuQuadInstance[] quads,
            int quadCount,
            byte[] atlasMirrorBytes,
            bool atlasDirty,
            float logicalW,
            float logicalH,
            int physW,
            int physH)
        {
            if (_failed)
            {
                return;
            }

            RenderingDevice? rd = RenderingServer.GetRenderingDevice();
            if (rd is null)
            {
                return;
            }

            if (!_initialized)
            {
                if (!TryInitialize(rd, atlasMirrorBytes, physW, physH))
                {
                    _failed = true;
                    return;
                }
            }
            else
            {
                if (atlasDirty)
                {
                    rd.TextureUpdate(_atlasTexRid, 0, atlasMirrorBytes);
                    AtlasTextureUpdateCount++;
                }
                if (physW != _fbWidth || physH != _fbHeight)
                {
                    RecreateRenderTarget(rd, physW, physH);
                }
            }

            _rd = rd;
            _frameIndex++;

            // Upload quad instances into SSBO
            if (quadCount > 0)
            {
                uint byteLen = (uint)(quadCount * 80);
                ReadOnlySpan<byte> srcBytes = MemoryMarshal.AsBytes(quads.AsSpan(0, quadCount));
                srcBytes.CopyTo(_quadUploadBytes);
                rd.BufferUpdate(_quadSsboRid, 0, byteLen, _quadUploadBytes);
            }

            bool captureTs = ProfilingEnabled && rd.GetCapturedTimestampsCount() < 180;
            if (ProfilingEnabled)
            {
                SamplePreviousTimestamps(rd);
            }
            if (captureTs)
            {
                rd.CaptureTimestamp("HbGpu_Start");
            }

            long dl = rd.DrawListBegin(_framebufferRid, RenderingDevice.DrawFlags.ClearColorAll, ClearColors);
            if (quadCount > 0)
            {
                var pc = new PushConstants
                {
                    C0R0 = 2.0f / logicalW,
                    C1R1 = 2.0f / logicalH,
                    C2R2 = 1.0f,
                    C3R0 = -1.0f,
                    C3R1 = -1.0f,
                    C3R3 = 1.0f,
                    ViewportX = physW,
                    ViewportY = physH,
                    LogicalW = logicalW,
                    LogicalH = logicalH
                };
                MemoryMarshal.Write(_pushConstantBytes, in pc);

                rd.DrawListBindRenderPipeline(dl, _pipelineRid);
                rd.DrawListBindUniformSet(dl, _uniformSetRid, 0);
                rd.DrawListSetPushConstant(dl, _pushConstantBytes, PushConstantBytes);
                rd.DrawListDraw(dl, useIndices: false, instances: (uint)quadCount, proceduralVertexCount: 6u);
                LastDrawCallCount = 1;
            }
            else
            {
                LastDrawCallCount = 0;
            }
            rd.DrawListEnd();

            if (captureTs)
            {
                rd.CaptureTimestamp("HbGpu_End");
            }
        }

        private void CreateAtlasAndUniformSet(RenderingDevice rd, byte[] initialAtlasBytes)
        {
            var nearestState = new RDSamplerState
            {
                MinFilter = RenderingDevice.SamplerFilter.Nearest,
                MagFilter = RenderingDevice.SamplerFilter.Nearest,
                RepeatU = RenderingDevice.SamplerRepeatMode.ClampToEdge,
                RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge,
                RepeatW = RenderingDevice.SamplerRepeatMode.ClampToEdge
            };
            _nearestSamplerRid = rd.SamplerCreate(nearestState);

            var atlasFmt = new RDTextureFormat
            {
                TextureType = RenderingDevice.TextureType.Type2D,
                Format = RenderingDevice.DataFormat.R16G16B16A16Sint,
                Width = AtlasTexWidth,
                Height = AtlasTexHeight,
                Depth = 1,
                ArrayLayers = 1,
                Mipmaps = 1,
                Samples = RenderingDevice.TextureSamples.Samples1,
                UsageBits = RenderingDevice.TextureUsageBits.SamplingBit
                          | RenderingDevice.TextureUsageBits.CanUpdateBit
            };
            _atlasTexRid = rd.TextureCreate(
                atlasFmt,
                new RDTextureView(),
                new Godot.Collections.Array<byte[]> { initialAtlasBytes });

            var u0 = new RDUniform
            {
                UniformType = RenderingDevice.UniformType.SamplerWithTexture,
                Binding = 0
            };
            u0.AddId(_nearestSamplerRid);
            u0.AddId(_atlasTexRid);

            var u1 = new RDUniform
            {
                UniformType = RenderingDevice.UniformType.StorageBuffer,
                Binding = 1
            };
            u1.AddId(_quadSsboRid);

            _uniformSetRid = rd.UniformSetCreate(new Godot.Collections.Array<RDUniform> { u0, u1 }, _shaderRid, 0);
        }

        private void SamplePreviousTimestamps(RenderingDevice rd)
        {
            uint count = rd.GetCapturedTimestampsCount();
            if (count == 0)
            {
                return;
            }

            ulong tsFrame = rd.GetCapturedTimestampsFrame();
            if (tsFrame == _lastSampledTimestampFrame)
            {
                return;
            }
            _lastSampledTimestampFrame = tsFrame;

            ulong tStart = 0, tEnd = 0;
            for (uint i = 0; i < count; i++)
            {
                string name = rd.GetCapturedTimestampName(i);
                if (name == "HbGpu_Start")
                {
                    tStart = rd.GetCapturedTimestampGpuTime(i);
                }
                else if (name == "HbGpu_End")
                {
                    tEnd = rd.GetCapturedTimestampGpuTime(i);
                }
            }

            if (tStart > 0 && tEnd >= tStart)
            {
                LastHbGpuMs = (tEnd - tStart) / 1_000_000.0;
            }
        }

        private bool TryInitialize(RenderingDevice rd, byte[] initialAtlasBytes, int physW, int physH)
        {
            _rd = rd;

            string vertSrc = BuildVertexShaderSource();
            string fragSrc = BuildFragmentShaderSource();

            using var rdSrc = new RDShaderSource
            {
                Language = RenderingDevice.ShaderLanguage.Glsl,
                SourceVertex = vertSrc,
                SourceFragment = fragSrc
            };

            using RDShaderSpirV spirv = rd.ShaderCompileSpirVFromSource(rdSrc, allowCache: true);
            if (!string.IsNullOrEmpty(spirv.CompileErrorVertex))
            {
                GD.PrintErr($"HbGpuCanvas vertex SPIR-V error: {spirv.CompileErrorVertex}");
                return false;
            }
            if (!string.IsNullOrEmpty(spirv.CompileErrorFragment))
            {
                GD.PrintErr($"HbGpuCanvas fragment SPIR-V error: {spirv.CompileErrorFragment}");
                return false;
            }

            _shaderRid = rd.ShaderCreateFromSpirV(spirv, "HbGpuCanvas");
            if (!_shaderRid.IsValid)
            {
                GD.PrintErr("HbGpuCanvas: ShaderCreateFromSpirV failed.");
                return false;
            }

            _quadSsboRid = rd.StorageBufferCreate((uint)(HbGpuCommandWriter.MaxQuads * 80));
            CreateAtlasAndUniformSet(rd, initialAtlasBytes);

            RecreateRenderTarget(rd, physW, physH);

            long fbFormat = rd.FramebufferGetFormat(_framebufferRid);

            var rasterState = new RDPipelineRasterizationState
            {
                CullMode = RenderingDevice.PolygonCullMode.Disabled
            };
            var msState = new RDPipelineMultisampleState
            {
                SampleCount = RenderingDevice.TextureSamples.Samples1
            };
            var dsState = new RDPipelineDepthStencilState();
            var blendAttachment = new RDPipelineColorBlendStateAttachment
            {
                EnableBlend = true,
                SrcColorBlendFactor = RenderingDevice.BlendFactor.One,
                DstColorBlendFactor = RenderingDevice.BlendFactor.OneMinusSrcAlpha,
                ColorBlendOp = RenderingDevice.BlendOperation.Add,
                SrcAlphaBlendFactor = RenderingDevice.BlendFactor.One,
                DstAlphaBlendFactor = RenderingDevice.BlendFactor.OneMinusSrcAlpha,
                AlphaBlendOp = RenderingDevice.BlendOperation.Add
            };
            var blendState = new RDPipelineColorBlendState();
            blendState.Attachments.Add(blendAttachment);

            _pipelineRid = rd.RenderPipelineCreate(
                _shaderRid,
                fbFormat,
                RenderingDevice.InvalidFormatId,
                RenderingDevice.RenderPrimitive.Triangles,
                rasterState,
                msState,
                dsState,
                blendState);

            if (!_pipelineRid.IsValid)
            {
                GD.PrintErr("HbGpuCanvas: RenderPipelineCreate failed.");
                return false;
            }

            _initialized = true;
            return true;
        }

        private void RecreateRenderTarget(RenderingDevice rd, int physW, int physH)
        {
            if (_framebufferRid.IsValid)
            {
                rd.FreeRid(_framebufferRid);
                _framebufferRid = new Rid();
            }
            if (_colorTexRid.IsValid)
            {
                _outputTexRd.TextureRdRid = new Rid();
                rd.FreeRid(_colorTexRid);
                _colorTexRid = new Rid();
            }

            var fmt = new RDTextureFormat
            {
                TextureType = RenderingDevice.TextureType.Type2D,
                Format = RenderingDevice.DataFormat.R8G8B8A8Unorm,
                Width = (uint)physW,
                Height = (uint)physH,
                Depth = 1,
                ArrayLayers = 1,
                Mipmaps = 1,
                Samples = RenderingDevice.TextureSamples.Samples1,
                UsageBits = RenderingDevice.TextureUsageBits.ColorAttachmentBit
                          | RenderingDevice.TextureUsageBits.SamplingBit
                          | RenderingDevice.TextureUsageBits.CanCopyFromBit
            };
            _colorTexRid = rd.TextureCreate(fmt, new RDTextureView());
            _framebufferRid = rd.FramebufferCreate(new Godot.Collections.Array<Rid> { _colorTexRid });
            _fbWidth = physW;
            _fbHeight = physH;
            _outputTexRd.TextureRdRid = _colorTexRid;
        }

        public void TryReadbackOnRenderThread(out byte[]? data, out int width, out int height)
        {
            if (_rd is null || !_initialized || !_colorTexRid.IsValid)
            {
                data = null;
                width = 0;
                height = 0;
                return;
            }

            data = _rd.TextureGetData(_colorTexRid, 0);
            width = _fbWidth;
            height = _fbHeight;
        }

        public void DisposeRdResources()
        {
            if (_rd is null)
            {
                return;
            }

            _outputTexRd.TextureRdRid = new Rid();

            if (_framebufferRid.IsValid) { _rd.FreeRid(_framebufferRid); _framebufferRid = new Rid(); }
            if (_colorTexRid.IsValid) { _rd.FreeRid(_colorTexRid); _colorTexRid = new Rid(); }
            if (_uniformSetRid.IsValid) { _rd.FreeRid(_uniformSetRid); _uniformSetRid = new Rid(); }
            if (_quadSsboRid.IsValid) { _rd.FreeRid(_quadSsboRid); _quadSsboRid = new Rid(); }
            if (_atlasTexRid.IsValid) { _rd.FreeRid(_atlasTexRid); _atlasTexRid = new Rid(); }
            if (_nearestSamplerRid.IsValid) { _rd.FreeRid(_nearestSamplerRid); _nearestSamplerRid = new Rid(); }
            if (_pipelineRid.IsValid) { _rd.FreeRid(_pipelineRid); _pipelineRid = new Rid(); }
            if (_shaderRid.IsValid) { _rd.FreeRid(_shaderRid); _shaderRid = new Rid(); }

            _initialized = false;
            _rd = null;
        }

        private static string BuildVertexShaderSource()
        {
            string sharedVert = HbGpuNative.GetShaderSource(HbGpuShaderStage.Vertex, HbGpuShaderKind.Shared);
            return $@"#version 450
{sharedVert}

struct QuadInstance {{
    vec4 em_box;
    vec4 pos_anchor;
    vec4 xform;
    vec4 color;
    uvec4 meta;
}};

layout(set = 0, binding = 1, std430) readonly buffer Quads {{
    QuadInstance quads[];
}};

layout(push_constant, std430) uniform Push {{
    mat4 u_mvp;
    vec2 u_viewport;
    vec2 u_logicalSize;
}} pc;

layout(location = 0) out vec2 v_em;
layout(location = 1) out vec4 v_color;
layout(location = 2) flat out uint v_blob_loc;
layout(location = 3) flat out uint v_flags;
layout(location = 4) flat out uvec2 v_clip_packed;

void main() {{
    QuadInstance q = quads[gl_InstanceIndex];
    const uint idxMap[6] = uint[6](0u, 1u, 2u, 0u, 2u, 3u);
    uint c = idxMap[gl_VertexIndex];
    vec2 uv = vec2((c == 1u || c == 2u) ? 1.0 : 0.0, (c >= 2u) ? 1.0 : 0.0);
    vec2 em = mix(q.em_box.xy, q.em_box.zw, uv);
    vec2 emSgn = uv * 2.0 - 1.0;

    vec2 dEm = em - q.pos_anchor.xy;
    float m00 = q.xform.x;
    float m01 = q.xform.y;
    float m10 = q.xform.z;
    float m11 = q.xform.w;
    vec2 pos = q.pos_anchor.zw + vec2(m00 * dEm.x + m01 * dEm.y, m10 * dEm.x + m11 * dEm.y);

    vec2 ax = vec2(m00, m10);
    vec2 ay = vec2(m01, m11);
    float lx = length(ax);
    float ly = length(ay);
    vec2 axisX = lx > 1e-8 ? ax / lx : vec2(1.0, 0.0);
    vec2 axisY = ly > 1e-8 ? ay / ly : vec2(0.0, 1.0);
    vec2 normal = axisX * emSgn.x + axisY * emSgn.y;

    float det = m00 * m11 - m01 * m10;
    float invDet = abs(det) > 1e-12 ? (1.0 / det) : 0.0;
    vec4 jac = vec4(m11, -m01, -m10, m00) * invDet;

    hb_gpu_dilate(pos, em, normal, jac, pc.u_mvp, pc.u_viewport);

    gl_Position = pc.u_mvp * vec4(pos, 0.0, 1.0);
    v_em = em;
    v_color = q.color;
    v_blob_loc = q.meta.x;
    v_flags = q.meta.y;
    v_clip_packed = q.meta.zw;
}}
";
        }

        private static string BuildFragmentShaderSource()
        {
            string sharedFrag = HbGpuNative.GetShaderSource(HbGpuShaderStage.Fragment, HbGpuShaderKind.Shared);
            string drawFrag = HbGpuNative.GetShaderSource(HbGpuShaderStage.Fragment, HbGpuShaderKind.Draw);
            const string oldAtlasDecl = "uniform highp isampler2D hb_gpu_atlas;";
            const string oldWidthDecl = "uniform int hb_gpu_atlas_width;";
            if (!sharedFrag.Contains(oldAtlasDecl, StringComparison.Ordinal) ||
                !sharedFrag.Contains(oldWidthDecl, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Unexpected hb-gpu-fragment.glsl HB_GPU_ATLAS_2D uniform layout.");
            }
            sharedFrag = sharedFrag
                .Replace(oldAtlasDecl, "layout(set = 0, binding = 0) uniform highp isampler2D hb_gpu_atlas;", StringComparison.Ordinal)
                .Replace(oldWidthDecl, $"const int hb_gpu_atlas_width = {AtlasTexWidth};", StringComparison.Ordinal);

            return $@"#version 450
#define HB_GPU_ATLAS_2D
{sharedFrag}
{drawFrag}

layout(push_constant, std430) uniform Push {{
    mat4 u_mvp;
    vec2 u_viewport;
    vec2 u_logicalSize;
}} pc;

layout(location = 0) in vec2 v_em;
layout(location = 1) in vec4 v_color;
layout(location = 2) flat in uint v_blob_loc;
layout(location = 3) flat in uint v_flags;
layout(location = 4) flat in uvec2 v_clip_packed;

layout(location = 0) out vec4 frag_color;

void main() {{
    vec2 dx = dFdx(v_em);
    vec2 dy = dFdy(v_em);
    vec2 em_px = vec2(length(vec2(dx.x, dy.x)), length(vec2(dx.y, dy.y)));
    vec2 pixelsPerEm = 1.0 / max(em_px, vec2(1e-6));
    float cov;

    if ((v_flags & 2u) != 0u) {{
        vec2 edgeDist = (500.0 - abs(v_em)) * pixelsPerEm;
        cov = clamp(min(edgeDist.x, edgeDist.y) + 0.5, 0.0, 1.0);
    }} else if ((v_flags & 4u) != 0u) {{
        float halfSpan = float(v_blob_loc & 0xFFFu) * (3.14159265359 / 4095.0);
        float rRatio = float((v_blob_loc >> 12u) & 0x3FFu) / 1023.0;
        float halfStrokeRatio = float((v_blob_loc >> 22u) & 0x3FFu) / 1023.0;
        vec2 p = vec2(v_em.x, abs(v_em.y));
        float s = sin(halfSpan);
        float c = cos(halfSpan);
        float d = (c * p.y > s * p.x)
            ? length(p - rRatio * vec2(c, s))
            : abs(length(p) - rRatio);
        float sdEm = d - halfStrokeRatio;
        float sdPx = sdEm * min(pixelsPerEm.x, pixelsPerEm.y);
        cov = clamp(0.5 - sdPx, 0.0, 1.0);
    }} else {{
        cov = _hb_gpu_slug(v_em, pixelsPerEm, v_blob_loc);
        if ((v_flags & 1u) != 0u) {{
            float ppem = hb_gpu_ppem(v_em, v_blob_loc);
            if (cov > 0.0 && cov < 1.0) {{
                float brightness = dot(v_color.rgb, vec3(1.0 / 3.0));
                cov = hb_gpu_stem_darken(cov, brightness, ppem);
            }}
        }}
    }}

    if (v_clip_packed.y != 0xFFFFFFFFu) {{
        vec2 logicalPos = gl_FragCoord.xy * (pc.u_logicalSize / pc.u_viewport);
        vec2 cMin = vec2(float(v_clip_packed.x & 0xFFFFu), float(v_clip_packed.x >> 16u));
        vec2 cMax = vec2(float(v_clip_packed.y & 0xFFFFu), float(v_clip_packed.y >> 16u));
        if (logicalPos.x < cMin.x || logicalPos.y < cMin.y || logicalPos.x > cMax.x || logicalPos.y > cMax.y) {{
            cov = 0.0;
        }}
    }}

    float a = clamp(v_color.a * cov, 0.0, 1.0);
    frag_color = vec4(v_color.rgb * a, a);
}}
";
        }
    }
}
