using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// PostOpaque Forward+ Vulkan Hardware Tessellation compositor pass (Cut 75b) for Sion's
/// Valère &amp; Tourbillon hero cliff massifs (<c>.rclf</c> v1):
/// <list type="bullet">
/// <item>VS + TCS: 6-plane sphere-expanded frustum cull, backface cull, and symmetric endpoint-based edge tessellation (~7 px @ 1080p, Medium=4x, High=8x, Ultra=12x).</item>
/// <item>TES: exact <c>(T, B)</c> Jacobian tangent frame with <c>abs(det) &lt; 1e-6</c> &amp; Gram-Schmidt guards, sub-0.5m mean-centered MaskyMix heightmap displacement (<c>0.36 m</c>, fading over 320..450 m while 1x base mesh persists to 2000 m), and finite-difference normal perturbation.</item>
/// <item>FS: clean arc-length UV sampling (zero triplanar!) of <see cref="TerrainPbrLibrary"/> layers + weather snow/wetness + SkyView IBL + baked cavity AO &amp; sky openness + 12-step screen-space shadow raymarch against pre-cliff depth.</item>
/// </list>
/// </summary>
public sealed partial class HeroCliffTessCompositorEffect : CompositorEffect
{
    public const string VertShaderPath = "res://shaders/hero_cliff_tess_vert.glsl";
    public const string TcsShaderPath = "res://shaders/hero_cliff_tess_tcs.glsl";
    public const string TesShaderPath = "res://shaders/hero_cliff_tess_tes.glsl";
    public const string FragShaderPath = "res://shaders/hero_cliff_tess_frag.glsl";

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct HeroCliffFrameUbo
    {
        public Vector4 Vp0, Vp1, Vp2, Vp3;
        public Vector4 Frustum0, Frustum1, Frustum2, Frustum3, Frustum4, Frustum5;
        public Vector4 CamPosTime;
        public Vector4 SunDirEnergy;
        public Vector4 SunColorHorizon;
        public Vector4 ScreenDepthParams;
        public Vector4 TessDispParams;
        public Vector4 LiveAtmoParams;
        public Vector4 WeatherSurfaceParams;
        public Vector4 SkyBounceColor;
        public Vector4 LayerMeans0;
        public Vector4 LayerMeans1;
        public Vector4 LayerMeans2;
        public Vector4 LayerMeans6;
        public Vector4 LayerWorldScales;
    }

    private static readonly uint FrameUboBytes = (uint)Marshal.SizeOf<HeroCliffFrameUbo>();

    private struct ViewFramebufferEntry
    {
        public Rid FbRid;
        public Rid ColorRid;
        public Rid DepthRid;
    }

    public sealed class RenderSnapshot
    {
        public bool Active;
        public bool IsSion;
        public float ElapsedTime;
        public int QualityTier = 1;

        public SionHeroCliffMesh? CliffMesh;
        public TerrainPbrAssets? PbrAssets;
        public Texture? SkyViewTex;
        public Texture? SurfaceTex;
        public Texture? BaseMaskTex;

        public Vector3 SunDir = new Vector3(0.45f, 0.55f, 0.70f).Normalized();
        public float SunEnergy = 2.5f;
        public Color SunColor = Colors.White;
        public float HorizonElevRad = -0.0124f;
        public float SkyExposure = 1.0f;
        public float NightFactor;
        public Vector4 WeatherSurface = new(0f, 0f, 1650f, 0f);
        public float MapSizeMeters = 3072f;
    }

    private const string DepthCopyComputeGlsl = """
        #version 450
        layout(local_size_x = 16, local_size_y = 16, local_size_z = 1) in;
        layout(set = 0, binding = 0) uniform sampler2D u_srcDepth;
        layout(set = 0, binding = 1, r32f) uniform writeonly image2D u_dstDepth;
        void main() {
            ivec2 px = ivec2(gl_GlobalInvocationID.xy);
            ivec2 sz = imageSize(u_dstDepth);
            if (any(greaterThanEqual(px, sz))) {
                return;
            }
            float d = texelFetch(u_srcDepth, px, 0).r;
            imageStore(u_dstDepth, px, vec4(d, 0.0, 0.0, 0.0));
        }
        """;

    private readonly object _snapshotLock = new();
    private readonly object _rdDisposeLock = new();
    private readonly RenderSnapshot _snapshot = new();
    private readonly bool _isHeadless;

    private RenderingDevice? _rd;
    private bool _rdInitialized;
    private bool _rdFailed;

    private Rid _renderShaderRid;
    private Rid _renderPipeRid;
    private Rid _depthCopyShaderRid;
    private Rid _depthCopyPipeRid;
    private Rid _opaqueDepthCopyRid;
    private Vector2I _opaqueDepthCopySize;
    private long _cachedFbFormat = RenderingDevice.InvalidFormatId;
    private readonly List<ViewFramebufferEntry> _viewFramebuffers = new(4);

    private long _vertexFormatId = RenderingDevice.InvalidFormatId;
    private Rid _vertexBufferRid;
    private Rid _vertexArrayRid;
    private Rid _indexBufferRid;
    private Rid _indexArrayRid;
    private SionHeroCliffMesh? _uploadedMesh;

    private Rid _frameUboRid;
    private Rid _linearClampSamplerRid;
    private Rid _nearestClampSamplerRid;
    private Rid _pbrRepeatSamplerRid;

    private Rid _fallbackR16fRid;
    private Rid _fallbackRgba8Rid;
    private Rid _fallbackRgba8SrgbRid;
    private Rid _fallbackArrSrgbRid;
    private Rid _fallbackArrDataRid;

    private uint _frameCounter;
    private ulong _lastSampledTimestampFrame = ulong.MaxValue;
    private readonly byte[] _uboBytes = new byte[FrameUboBytes];

    public bool ProfilingEnabled { get; set; }
    public double LastDrawGpuMs { get; private set; }
    public bool IsActiveThisFrame { get; private set; }

    public HeroCliffTessCompositorEffect()
    {
        _isHeadless = string.Equals(DisplayServer.GetName(), "headless", StringComparison.OrdinalIgnoreCase);
        EffectCallbackType = EffectCallbackTypeEnum.PostOpaque;
        AccessResolvedColor = true;
        AccessResolvedDepth = true;
        Enabled = true;
    }

    public void UpdateSnapshot(Action<RenderSnapshot> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        lock (_snapshotLock)
        {
            update(_snapshot);
        }
    }

    public void SetActive(bool active)
    {
        lock (_snapshotLock)
        {
            _snapshot.Active = active;
        }
        if (!active)
        {
            IsActiveThisFrame = false;
        }
    }

    public void SetQualityTier(int tier)
    {
        lock (_snapshotLock)
        {
            _snapshot.QualityTier = Math.Clamp(tier, 0, 2);
        }
    }

    public static float GetMaxTessForTier(int tier) => tier switch
    {
        0 => 4.0f,
        2 => 12.0f,
        _ => 8.0f
    };

    public bool CanRenderThisFrame(Viewport? viewport)
    {
        if (!Enabled || _rdFailed || _isHeadless)
        {
            return false;
        }
        if (viewport is not null && viewport.Msaa3D != Viewport.Msaa.Disabled)
        {
            return false;
        }
        lock (_snapshotLock)
        {
            return _snapshot.Active && _snapshot.IsSion && _snapshot.CliffMesh is not null;
        }
    }

    public override void _RenderCallback(int effectCallbackType, RenderData renderData)
    {
        if (effectCallbackType != (int)EffectCallbackTypeEnum.PostOpaque || _rdFailed || !Enabled || _isHeadless)
        {
            IsActiveThisFrame = false;
            return;
        }

        RenderingDevice? rd = RenderingServer.GetRenderingDevice();
        if (rd is null || renderData is null)
        {
            IsActiveThisFrame = false;
            return;
        }

        using RenderSceneBuffers? rawBuffers = renderData.GetRenderSceneBuffers();
        if (rawBuffers is not RenderSceneBuffersRD sceneBuffers)
        {
            IsActiveThisFrame = false;
            return;
        }

        using RenderSceneData? sceneData = renderData.GetRenderSceneData();
        if (sceneData is null)
        {
            IsActiveThisFrame = false;
            return;
        }

        if (sceneBuffers.GetMsaa3D() != RenderingServer.ViewportMsaa.Disabled)
        {
            IsActiveThisFrame = false;
            return;
        }

        Vector2I fullSize = sceneBuffers.GetInternalSize();
        if (fullSize.X < 2 || fullSize.Y < 2)
        {
            IsActiveThisFrame = false;
            return;
        }

        RenderSnapshot snap;
        lock (_snapshotLock)
        {
            if (!_snapshot.Active || !_snapshot.IsSion || _snapshot.CliffMesh is null)
            {
                IsActiveThisFrame = false;
                return;
            }
            snap = new RenderSnapshot
            {
                Active = _snapshot.Active,
                IsSion = _snapshot.IsSion,
                ElapsedTime = _snapshot.ElapsedTime,
                QualityTier = _snapshot.QualityTier,
                CliffMesh = _snapshot.CliffMesh,
                PbrAssets = _snapshot.PbrAssets,
                SkyViewTex = _snapshot.SkyViewTex,
                SurfaceTex = _snapshot.SurfaceTex,
                BaseMaskTex = _snapshot.BaseMaskTex,
                SunDir = _snapshot.SunDir,
                SunEnergy = _snapshot.SunEnergy,
                SunColor = _snapshot.SunColor,
                HorizonElevRad = _snapshot.HorizonElevRad,
                SkyExposure = _snapshot.SkyExposure,
                NightFactor = _snapshot.NightFactor,
                WeatherSurface = _snapshot.WeatherSurface,
                MapSizeMeters = _snapshot.MapSizeMeters
            };
        }

        if (!_rdInitialized && !TryInitializeRd(rd))
        {
            DisposeRdResources();
            _rdFailed = true;
            IsActiveThisFrame = false;
            return;
        }

        if (!EnsureMeshBuffersUploaded(rd, snap.CliffMesh!))
        {
            IsActiveThisFrame = false;
            return;
        }

        Rid skyViewRd = ResolveTextureRd(rd, snap.SkyViewTex, _fallbackR16fRid, srgb: false);
        Rid surfaceRd = ResolveTextureRd(rd, snap.SurfaceTex, _fallbackRgba8SrgbRid, srgb: true);
        Rid baseMaskRd = ResolveTextureRd(rd, snap.BaseMaskTex, _fallbackRgba8Rid, srgb: false);
        Rid pbrAlbRd = ResolveTextureRd(rd, snap.PbrAssets?.AlbedoArray, _fallbackArrSrgbRid, srgb: true);
        Rid pbrNorRd = ResolveTextureRd(rd, snap.PbrAssets?.NormalArray, _fallbackArrDataRid, srgb: false);
        Rid pbrOrmhRd = ResolveTextureRd(rd, snap.PbrAssets?.OrmhArray, _fallbackArrDataRid, srgb: false);

        Vector3[] means = snap.PbrAssets?.LayerMeanLinearRgb ?? Array.Empty<Vector3>();
        float[] scales = snap.PbrAssets?.LayerWorldScales ?? Array.Empty<float>();
        Vector3 mean0 = means.Length > 0 ? means[0] : new Vector3(0.140f, 0.132f, 0.118f);
        Vector3 mean1 = means.Length > 1 ? means[1] : new Vector3(0.085f, 0.145f, 0.036f);
        Vector3 mean2 = means.Length > 2 ? means[2] : new Vector3(0.175f, 0.165f, 0.148f);
        Vector3 mean6 = means.Length > 6 ? means[6] : new Vector3(0.760f, 0.810f, 0.870f);
        float scale0 = scales.Length > 0 && scales[0] > 0.1f ? scales[0] : 4.2f;
        float scale1 = scales.Length > 1 && scales[1] > 0.1f ? scales[1] : 3.2f;
        float scale2 = scales.Length > 2 && scales[2] > 0.1f ? scales[2] : 2.8f;
        float scale6 = scales.Length > 6 && scales[6] > 0.1f ? scales[6] : 4.0f;

        if (ProfilingEnabled)
        {
            SamplePreviousTimestamps(rd);
        }

        _frameCounter++;

        uint viewCount = Math.Max(1u, sceneData.GetViewCount());
        Transform3D camXf = sceneData.GetCamTransform();
        Vector3 camPos = camXf.Origin;
        Projection viewMat = new(camXf.AffineInverse());

        float maxTess = GetMaxTessForTier(snap.QualityTier);
        const float dispAmpM = 0.36f;
        const float targetEdgePxAt1080p = 7.0f;
        float uvWorldScaleM = snap.CliffMesh!.UvWorldScaleM > 0.1f ? snap.CliffMesh.UvWorldScaleM : scale0;

        System.Numerics.Vector3 bMinNum = snap.CliffMesh.BoundsMin;
        System.Numerics.Vector3 bMaxNum = snap.CliffMesh.BoundsMax;
        Vector3 bMin = new(bMinNum.X - 0.5f, bMinNum.Y - 0.5f, bMinNum.Z - 0.5f);
        Vector3 bMax = new(bMaxNum.X + 0.5f, bMaxNum.Y + 0.5f, bMaxNum.Z + 0.5f);
        float distToAabb = DistancePointToAabb(camPos, bMin, bMax);

        Color sunLin = snap.SunColor.SrgbToLinear();
        Vector3 sunDir = snap.SunDir.LengthSquared() > 1e-6f ? snap.SunDir.Normalized() : new Vector3(0.45f, 0.55f, 0.70f).Normalized();

        bool drewAny = false;
        for (uint v = 0; v < viewCount; v++)
        {
            Rid colorLayer = sceneBuffers.GetColorLayer(v, false);
            Rid depthLayer = sceneBuffers.GetDepthLayer(v, false);
            if (!colorLayer.IsValid || !depthLayer.IsValid)
            {
                continue;
            }

            if (!EnsureFramebufferAndPipeline(rd, (int)v, colorLayer, depthLayer, out Rid fbRid))
            {
                IsActiveThisFrame = false;
                return;
            }

            Projection rawProj = sceneData.GetViewProjection(v);
            Projection revProj = BuildVulkanReverseZProj(rawProj);
            Projection vp = revProj * viewMat;
            ExtractFrustumPlanes(vp, out Vector4 f0, out Vector4 f1, out Vector4 f2, out Vector4 f3, out Vector4 f4, out Vector4 f5);

            // Fast whole-massif AABB frustum & 2000 m range cull before depth snapshot or draw
            if (distToAabb > 2050f || !IsAabbInFrustum(bMin, bMax, f0, f1, f2, f3, f4, f5))
            {
                continue;
            }

            Projection invProj = revProj.Inverse();
            Vector4 nearView = invProj * new Vector4(0f, 0f, 1f, 1f);
            Vector4 farView = invProj * new Vector4(0f, 0f, 0f, 1f);
            float zNear = MathF.Max(0.01f, MathF.Abs(nearView.W) > 1e-6f ? -nearView.Z / nearView.W : 0.05f);
            float zFar = MathF.Abs(farView.W) > 1e-6f && (-farView.Z / farView.W) > zNear + 1f
                ? -farView.Z / farView.W
                : 4800f;

            float projFocalY = MathF.Abs(revProj.Y.Y);
            float focalPxDivTarget = (0.5f * projFocalY * fullSize.Y) / targetEdgePxAt1080p;

            var ubo = new HeroCliffFrameUbo
            {
                Vp0 = vp.X,
                Vp1 = vp.Y,
                Vp2 = vp.Z,
                Vp3 = vp.W,
                Frustum0 = f0,
                Frustum1 = f1,
                Frustum2 = f2,
                Frustum3 = f3,
                Frustum4 = f4,
                Frustum5 = f5,
                CamPosTime = new Vector4(camPos.X, camPos.Y, camPos.Z, snap.ElapsedTime),
                SunDirEnergy = new Vector4(sunDir.X, sunDir.Y, sunDir.Z, snap.SunEnergy),
                SunColorHorizon = new Vector4(sunLin.R, sunLin.G, sunLin.B, snap.HorizonElevRad),
                ScreenDepthParams = new Vector4(fullSize.X, fullSize.Y, zNear, zFar),
                TessDispParams = new Vector4(maxTess, dispAmpM, uvWorldScaleM, focalPxDivTarget),
                LiveAtmoParams = new Vector4(snap.SkyExposure, snap.NightFactor, snap.MapSizeMeters, snap.QualityTier),
                WeatherSurfaceParams = snap.WeatherSurface,
                SkyBounceColor = new Vector4(0.46f, 0.50f, 0.56f, 1f),
                LayerMeans0 = new Vector4(mean0.X, mean0.Y, mean0.Z, 1f),
                LayerMeans1 = new Vector4(mean1.X, mean1.Y, mean1.Z, 1f),
                LayerMeans2 = new Vector4(mean2.X, mean2.Y, mean2.Z, 1f),
                LayerMeans6 = new Vector4(mean6.X, mean6.Y, mean6.Z, 1f),
                LayerWorldScales = new Vector4(scale0, scale1, scale2, scale6)
            };

            MemoryMarshal.Write(_uboBytes, in ubo);
            rd.BufferUpdate(_frameUboRid, 0, FrameUboBytes, _uboBytes);

            bool captureThisView = ProfilingEnabled && v == 0 && (_frameCounter & 7u) == 0u && _frameCounter >= 24u && rd.GetCapturedTimestampsCount() < 180;
            if (captureThisView)
            {
                rd.CaptureTimestamp("Cut75b_HeroCliffStart");
            }

            // Snapshot pre-cliff depth into dedicated R32F texture for screen-space shadow raymarching
            Rid opaqueDepthRd = EnsureOpaqueDepthCopy(rd, fullSize);
            if (opaqueDepthRd.IsValid && _depthCopyPipeRid.IsValid)
            {
                Rid copySet = GetDepthCopyUniformSet(depthLayer, opaqueDepthRd);
                long cl = rd.ComputeListBegin();
                rd.ComputeListBindComputePipeline(cl, _depthCopyPipeRid);
                rd.ComputeListBindUniformSet(cl, copySet, 0);
                uint dgx = (uint)((fullSize.X + 15) / 16);
                uint dgy = (uint)((fullSize.Y + 15) / 16);
                rd.ComputeListDispatch(cl, dgx, dgy, 1u);
                rd.ComputeListEnd();
            }
            else
            {
                opaqueDepthRd = _fallbackR16fRid;
            }

            Rid renderSet = GetRenderUniformSet(skyViewRd, pbrAlbRd, pbrNorRd, pbrOrmhRd, opaqueDepthRd, surfaceRd, baseMaskRd);
            long dl = rd.DrawListBegin(fbRid, RenderingDevice.DrawFlags.DefaultAll);
            rd.DrawListBindRenderPipeline(dl, _renderPipeRid);
            rd.DrawListBindUniformSet(dl, renderSet, 0);
            rd.DrawListBindVertexArray(dl, _vertexArrayRid);
            rd.DrawListBindIndexArray(dl, _indexArrayRid);
            rd.DrawListDraw(dl, useIndices: true, instances: 1u);
            rd.DrawListEnd();

            if (captureThisView)
            {
                rd.CaptureTimestamp("Cut75b_HeroCliffEnd");
            }
            drewAny = true;
        }

        IsActiveThisFrame = drewAny;
    }

    private static float DistancePointToAabb(Vector3 p, Vector3 min, Vector3 max)
    {
        float dx = MathF.Max(0f, MathF.Max(min.X - p.X, p.X - max.X));
        float dy = MathF.Max(0f, MathF.Max(min.Y - p.Y, p.Y - max.Y));
        float dz = MathF.Max(0f, MathF.Max(min.Z - p.Z, p.Z - max.Z));
        return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    private static bool IsAabbInFrustum(
        Vector3 min,
        Vector3 max,
        Vector4 f0,
        Vector4 f1,
        Vector4 f2,
        Vector4 f3,
        Vector4 f4,
        Vector4 f5)
    {
        Span<Vector4> planes = stackalloc Vector4[] { f0, f1, f2, f3, f4, f5 };
        for (int i = 0; i < 6; i++)
        {
            Vector4 p = planes[i];
            float px = p.X >= 0f ? max.X : min.X;
            float py = p.Y >= 0f ? max.Y : min.Y;
            float pz = p.Z >= 0f ? max.Z : min.Z;
            if (p.X * px + p.Y * py + p.Z * pz + p.W < 0f)
            {
                return false;
            }
        }
        return true;
    }

    private bool EnsureMeshBuffersUploaded(RenderingDevice rd, SionHeroCliffMesh mesh)
    {
        if (ReferenceEquals(_uploadedMesh, mesh) && _vertexArrayRid.IsValid && _indexArrayRid.IsValid)
        {
            return true;
        }

        FreeMeshBuffers(rd);

        if (mesh.VertexBytes.Length == 0 || mesh.IndexBytes.Length == 0 || mesh.IndexCount == 0)
        {
            return false;
        }

        _vertexBufferRid = rd.VertexBufferCreate((uint)mesh.VertexBytes.Length, mesh.VertexBytes);
        _indexBufferRid = rd.IndexBufferCreate((uint)mesh.IndexCount, RenderingDevice.IndexBufferFormat.Uint32, mesh.IndexBytes);
        if (!_vertexBufferRid.IsValid || !_indexBufferRid.IsValid)
        {
            GD.PrintErr("HeroCliffTessCompositorEffect: failed to allocate VB/IB on RenderingDevice.");
            FreeMeshBuffers(rd);
            return false;
        }

        _vertexArrayRid = rd.VertexArrayCreate((uint)mesh.VertexCount, _vertexFormatId, new Godot.Collections.Array<Rid> { _vertexBufferRid });
        _indexArrayRid = rd.IndexArrayCreate(_indexBufferRid, 0u, (uint)mesh.IndexCount);
        if (!_vertexArrayRid.IsValid || !_indexArrayRid.IsValid)
        {
            GD.PrintErr("HeroCliffTessCompositorEffect: failed to create VertexArray/IndexArray.");
            FreeMeshBuffers(rd);
            return false;
        }

        _uploadedMesh = mesh;
        return true;
    }

    private void FreeMeshBuffers(RenderingDevice rd)
    {
        if (_vertexArrayRid.IsValid) { rd.FreeRid(_vertexArrayRid); _vertexArrayRid = new Rid(); }
        if (_indexArrayRid.IsValid) { rd.FreeRid(_indexArrayRid); _indexArrayRid = new Rid(); }
        if (_vertexBufferRid.IsValid) { rd.FreeRid(_vertexBufferRid); _vertexBufferRid = new Rid(); }
        if (_indexBufferRid.IsValid) { rd.FreeRid(_indexBufferRid); _indexBufferRid = new Rid(); }
        _uploadedMesh = null;
    }

    private static Projection BuildVulkanReverseZProj(Projection rawProj)
    {
        Vector4 testNear = rawProj * new Vector4(0f, 0f, -0.05f, 1f);
        Projection revProj = (testNear.W != 0f && (testNear.Z / testNear.W) < 0f)
            ? Projection.CreateDepthCorrection(flipY: false) * rawProj
            : rawProj;

        Vector4 testTop = revProj * new Vector4(0f, 1f, -2f, 1f);
        if (MathF.Abs(testTop.W) > 1e-6f && (testTop.Y / testTop.W) > 0f)
        {
            revProj.X = new Vector4(revProj.X.X, -revProj.X.Y, revProj.X.Z, revProj.X.W);
            revProj.Y = new Vector4(revProj.Y.X, -revProj.Y.Y, revProj.Y.Z, revProj.Y.W);
            revProj.Z = new Vector4(revProj.Z.X, -revProj.Z.Y, revProj.Z.Z, revProj.Z.W);
            revProj.W = new Vector4(revProj.W.X, -revProj.W.Y, revProj.W.Z, revProj.W.W);
        }

        return revProj;
    }

    private static void ExtractFrustumPlanes(
        Projection m,
        out Vector4 left,
        out Vector4 right,
        out Vector4 bottom,
        out Vector4 top,
        out Vector4 farPlane,
        out Vector4 nearPlane)
    {
        Vector4 r0 = new(m.X.X, m.Y.X, m.Z.X, m.W.X);
        Vector4 r1 = new(m.X.Y, m.Y.Y, m.Z.Y, m.W.Y);
        Vector4 r2 = new(m.X.Z, m.Y.Z, m.Z.Z, m.W.Z);
        Vector4 r3 = new(m.X.W, m.Y.W, m.Z.W, m.W.W);

        left = NormalizePlane(r3 + r0);
        right = NormalizePlane(r3 - r0);
        bottom = NormalizePlane(r3 + r1);
        top = NormalizePlane(r3 - r1);
        farPlane = NormalizePlane(r2);
        nearPlane = NormalizePlane(r3 - r2);
    }

    private static Vector4 NormalizePlane(Vector4 p)
    {
        float len = MathF.Sqrt(p.X * p.X + p.Y * p.Y + p.Z * p.Z);
        return len > 1e-6f ? p / len : new Vector4(0f, 1f, 0f, 0f);
    }

    private static Rid ResolveTextureRd(RenderingDevice rd, Texture? tex, Rid fallbackRd, bool srgb)
    {
        if (tex is null || !GodotObject.IsInstanceValid(tex))
        {
            return fallbackRd;
        }
        Rid rsRid = tex.GetRid();
        if (!rsRid.IsValid)
        {
            return fallbackRd;
        }
        Rid rdRid = RenderingServer.TextureGetRdTexture(rsRid, srgb);
        return rdRid.IsValid && rd.TextureIsValid(rdRid) ? rdRid : fallbackRd;
    }

    private Rid EnsureOpaqueDepthCopy(RenderingDevice rd, Vector2I size)
    {
        if (_opaqueDepthCopyRid.IsValid && _opaqueDepthCopySize == size && rd.TextureIsValid(_opaqueDepthCopyRid))
        {
            return _opaqueDepthCopyRid;
        }
        if (_opaqueDepthCopyRid.IsValid && rd.TextureIsValid(_opaqueDepthCopyRid))
        {
            rd.FreeRid(_opaqueDepthCopyRid);
        }
        var texFmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = RenderingDevice.DataFormat.R32Sfloat,
            Width = (uint)size.X,
            Height = (uint)size.Y,
            Depth = 1,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.StorageBit | RenderingDevice.TextureUsageBits.SamplingBit
        };
        _opaqueDepthCopyRid = rd.TextureCreate(texFmt, new RDTextureView());
        _opaqueDepthCopySize = _opaqueDepthCopyRid.IsValid ? size : Vector2I.Zero;
        return _opaqueDepthCopyRid;
    }

    private Rid GetDepthCopyUniformSet(Rid srcDepthRd, Rid dstDepthRd)
    {
        var u0 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 0 };
        u0.AddId(_nearestClampSamplerRid);
        u0.AddId(srcDepthRd);
        var u1 = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 1 };
        u1.AddId(dstDepthRd);
        return UniformSetCacheRD.GetCache(_depthCopyShaderRid, 0, new Godot.Collections.Array<RDUniform> { u0, u1 });
    }

    private Rid GetRenderUniformSet(
        Rid skyViewRd,
        Rid pbrAlbRd,
        Rid pbrNorRd,
        Rid pbrOrmhRd,
        Rid opaqueDepthRd,
        Rid surfaceRd,
        Rid baseMaskRd)
    {
        var u0 = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 0 };
        u0.AddId(_frameUboRid);
        var u1 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 1 };
        u1.AddId(_linearClampSamplerRid);
        u1.AddId(skyViewRd);
        var u2 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 2 };
        u2.AddId(_pbrRepeatSamplerRid);
        u2.AddId(pbrAlbRd);
        var u3 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 3 };
        u3.AddId(_pbrRepeatSamplerRid);
        u3.AddId(pbrNorRd);
        var u4 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 4 };
        u4.AddId(_pbrRepeatSamplerRid);
        u4.AddId(pbrOrmhRd);
        var u5 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 5 };
        u5.AddId(_nearestClampSamplerRid);
        u5.AddId(opaqueDepthRd);
        var u6 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 6 };
        u6.AddId(_linearClampSamplerRid);
        u6.AddId(surfaceRd);
        var u7 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 7 };
        u7.AddId(_linearClampSamplerRid);
        u7.AddId(baseMaskRd);

        return UniformSetCacheRD.GetCache(
            _renderShaderRid,
            0,
            new Godot.Collections.Array<RDUniform> { u0, u1, u2, u3, u4, u5, u6, u7 });
    }

    private bool EnsureFramebufferAndPipeline(
        RenderingDevice rd,
        int viewIndex,
        Rid colorLayer,
        Rid depthLayer,
        out Rid fbRid)
    {
        while (_viewFramebuffers.Count <= viewIndex)
        {
            _viewFramebuffers.Add(default);
        }

        ViewFramebufferEntry entry = _viewFramebuffers[viewIndex];
        if (!entry.FbRid.IsValid || entry.ColorRid != colorLayer || entry.DepthRid != depthLayer || !rd.FramebufferIsValid(entry.FbRid))
        {
            if (entry.FbRid.IsValid && rd.FramebufferIsValid(entry.FbRid))
            {
                rd.FreeRid(entry.FbRid);
            }
            Rid newFb = rd.FramebufferCreate(new Godot.Collections.Array<Rid> { colorLayer, depthLayer });
            entry = new ViewFramebufferEntry
            {
                FbRid = newFb,
                ColorRid = colorLayer,
                DepthRid = depthLayer
            };
            _viewFramebuffers[viewIndex] = entry;
            if (!newFb.IsValid)
            {
                fbRid = new Rid();
                return false;
            }
        }

        fbRid = entry.FbRid;
        long fbFormat = rd.FramebufferGetFormat(fbRid);
        if (!_renderPipeRid.IsValid || _cachedFbFormat != fbFormat)
        {
            if (_renderPipeRid.IsValid)
            {
                rd.FreeRid(_renderPipeRid);
                _renderPipeRid = new Rid();
            }

            // World-space CCW triangles projected with Y-flipped Vulkan Reverse-Z map to Clockwise in Vulkan NDC
            var rasterState = new RDPipelineRasterizationState
            {
                CullMode = RenderingDevice.PolygonCullMode.Back,
                FrontFace = RenderingDevice.PolygonFrontFace.Clockwise,
                PatchControlPoints = 3
            };
            var msState = new RDPipelineMultisampleState
            {
                SampleCount = RenderingDevice.TextureSamples.Samples1
            };
            var dsState = new RDPipelineDepthStencilState
            {
                EnableDepthTest = true,
                EnableDepthWrite = true,
                DepthCompareOperator = RenderingDevice.CompareOperator.GreaterOrEqual
            };
            var blendAttach = new RDPipelineColorBlendStateAttachment
            {
                EnableBlend = false,
                WriteR = true,
                WriteG = true,
                WriteB = true,
                WriteA = true
            };
            var blendState = new RDPipelineColorBlendState();
            blendState.Attachments.Add(blendAttach);

            _renderPipeRid = rd.RenderPipelineCreate(
                _renderShaderRid,
                fbFormat,
                _vertexFormatId,
                RenderingDevice.RenderPrimitive.TesselationPatch,
                rasterState,
                msState,
                dsState,
                blendState);

            if (!_renderPipeRid.IsValid)
            {
                GD.PrintErr("HeroCliffTessCompositorEffect: RenderPipelineCreate failed.");
                return false;
            }
            _cachedFbFormat = fbFormat;
        }

        return true;
    }

    private bool TryInitializeRd(RenderingDevice rd)
    {
        _rd = rd;

        if (!TryCompileComputeFromSource(rd, DepthCopyComputeGlsl, "hero_cliff_depth_copy", out _depthCopyShaderRid, out _depthCopyPipeRid))
        {
            return false;
        }

        if (!TryCompileTessellationShader(rd, VertShaderPath, TcsShaderPath, TesShaderPath, FragShaderPath, "hero_cliff_tess", out _renderShaderRid))
        {
            return false;
        }

        _linearClampSamplerRid = rd.SamplerCreate(new RDSamplerState
        {
            MinFilter = RenderingDevice.SamplerFilter.Linear,
            MagFilter = RenderingDevice.SamplerFilter.Linear,
            RepeatU = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatW = RenderingDevice.SamplerRepeatMode.ClampToEdge
        });
        _nearestClampSamplerRid = rd.SamplerCreate(new RDSamplerState
        {
            MinFilter = RenderingDevice.SamplerFilter.Nearest,
            MagFilter = RenderingDevice.SamplerFilter.Nearest,
            RepeatU = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatW = RenderingDevice.SamplerRepeatMode.ClampToEdge
        });
        _pbrRepeatSamplerRid = rd.SamplerCreate(new RDSamplerState
        {
            MinFilter = RenderingDevice.SamplerFilter.Linear,
            MagFilter = RenderingDevice.SamplerFilter.Linear,
            MipFilter = RenderingDevice.SamplerFilter.Linear,
            RepeatU = RenderingDevice.SamplerRepeatMode.Repeat,
            RepeatV = RenderingDevice.SamplerRepeatMode.Repeat,
            RepeatW = RenderingDevice.SamplerRepeatMode.Repeat,
            UseAnisotropy = true,
            AnisotropyMax = 8.0f
        });

        _fallbackR16fRid = CreateFallback2d(rd, RenderingDevice.DataFormat.R16G16B16A16Sfloat, new byte[8]);
        _fallbackRgba8Rid = CreateFallback2d(rd, RenderingDevice.DataFormat.R8G8B8A8Unorm, new byte[] { 255, 0, 0, 0 });
        _fallbackRgba8SrgbRid = CreateFallback2d(rd, RenderingDevice.DataFormat.R8G8B8A8Srgb, new byte[] { 128, 128, 128, 255 });
        _fallbackArrSrgbRid = CreateFallback2dArray(rd, RenderingDevice.DataFormat.R8G8B8A8Srgb, TerrainPbrAssets.ExpectedLayerCount, new byte[] { 128, 128, 128, 255 });
        _fallbackArrDataRid = CreateFallback2dArray(rd, RenderingDevice.DataFormat.R8G8B8A8Unorm, TerrainPbrAssets.ExpectedLayerCount, new byte[] { 128, 128, 128, 128 });

        var attrs = new Godot.Collections.Array<RDVertexAttribute>
        {
            new() { Binding = 0, Location = 0, Offset = 0,  Format = RenderingDevice.DataFormat.R32G32B32Sfloat, Stride = SionHeroCliffMesh.VertexStrideBytes, Frequency = RenderingDevice.VertexFrequency.Vertex },
            new() { Binding = 0, Location = 1, Offset = 12, Format = RenderingDevice.DataFormat.R32G32B32Sfloat, Stride = SionHeroCliffMesh.VertexStrideBytes, Frequency = RenderingDevice.VertexFrequency.Vertex },
            new() { Binding = 0, Location = 2, Offset = 24, Format = RenderingDevice.DataFormat.R32G32Sfloat,    Stride = SionHeroCliffMesh.VertexStrideBytes, Frequency = RenderingDevice.VertexFrequency.Vertex },
            new() { Binding = 0, Location = 3, Offset = 32, Format = RenderingDevice.DataFormat.R8G8B8A8Unorm,    Stride = SionHeroCliffMesh.VertexStrideBytes, Frequency = RenderingDevice.VertexFrequency.Vertex }
        };
        _vertexFormatId = rd.VertexFormatCreate(attrs);
        _frameUboRid = rd.UniformBufferCreate(FrameUboBytes, new byte[FrameUboBytes]);

        _rdInitialized = true;
        return true;
    }

    private static bool TryCompileComputeFromSource(
        RenderingDevice rd,
        string source,
        string debugName,
        out Rid shaderRid,
        out Rid pipeRid)
    {
        shaderRid = new Rid();
        pipeRid = new Rid();
        using var rdSrc = new RDShaderSource
        {
            Language = RenderingDevice.ShaderLanguage.Glsl,
            SourceCompute = source
        };
        using RDShaderSpirV spirv = rd.ShaderCompileSpirVFromSource(rdSrc, allowCache: true);
        if (!string.IsNullOrEmpty(spirv.CompileErrorCompute))
        {
            GD.PrintErr($"HeroCliffTessCompositorEffect: SPIR-V compile error in '{debugName}': {spirv.CompileErrorCompute}");
            return false;
        }
        shaderRid = rd.ShaderCreateFromSpirV(spirv, debugName);
        if (!shaderRid.IsValid)
        {
            GD.PrintErr($"HeroCliffTessCompositorEffect: ShaderCreateFromSpirV failed for '{debugName}'");
            return false;
        }
        pipeRid = rd.ComputePipelineCreate(shaderRid);
        if (!pipeRid.IsValid)
        {
            GD.PrintErr($"HeroCliffTessCompositorEffect: ComputePipelineCreate failed for '{debugName}'");
            return false;
        }
        return true;
    }

    private static bool TryCompileTessellationShader(
        RenderingDevice rd,
        string vertResPath,
        string tcsResPath,
        string tesResPath,
        string fragResPath,
        string debugName,
        out Rid shaderRid)
    {
        shaderRid = new Rid();
        string vertSrc = ComputeShaderLoader.LoadGlslSource(vertResPath);
        string tcsSrc = ComputeShaderLoader.LoadGlslSource(tcsResPath);
        string tesSrc = ComputeShaderLoader.LoadGlslSource(tesResPath);
        string fragSrc = ComputeShaderLoader.LoadGlslSource(fragResPath);

        if (string.IsNullOrWhiteSpace(vertSrc) ||
            string.IsNullOrWhiteSpace(tcsSrc) ||
            string.IsNullOrWhiteSpace(tesSrc) ||
            string.IsNullOrWhiteSpace(fragSrc))
        {
            GD.PrintErr($"HeroCliffTessCompositorEffect: missing embedded GLSL stage(s) for '{debugName}'.");
            return false;
        }

        using var rdSrc = new RDShaderSource
        {
            Language = RenderingDevice.ShaderLanguage.Glsl,
            SourceVertex = vertSrc,
            SourceTesselationControl = tcsSrc,
            SourceTesselationEvaluation = tesSrc,
            SourceFragment = fragSrc
        };
        using RDShaderSpirV spirv = rd.ShaderCompileSpirVFromSource(rdSrc, allowCache: true);
        if (!string.IsNullOrEmpty(spirv.CompileErrorVertex))
        {
            GD.PrintErr($"HeroCliffTessCompositorEffect: vertex SPIR-V error in '{vertResPath}': {spirv.CompileErrorVertex}");
            return false;
        }
        if (!string.IsNullOrEmpty(spirv.CompileErrorTesselationControl))
        {
            GD.PrintErr($"HeroCliffTessCompositorEffect: TCS SPIR-V error in '{tcsResPath}': {spirv.CompileErrorTesselationControl}");
            return false;
        }
        if (!string.IsNullOrEmpty(spirv.CompileErrorTesselationEvaluation))
        {
            GD.PrintErr($"HeroCliffTessCompositorEffect: TES SPIR-V error in '{tesResPath}': {spirv.CompileErrorTesselationEvaluation}");
            return false;
        }
        if (!string.IsNullOrEmpty(spirv.CompileErrorFragment))
        {
            GD.PrintErr($"HeroCliffTessCompositorEffect: fragment SPIR-V error in '{fragResPath}': {spirv.CompileErrorFragment}");
            return false;
        }

        shaderRid = rd.ShaderCreateFromSpirV(spirv, debugName);
        if (!shaderRid.IsValid)
        {
            GD.PrintErr($"HeroCliffTessCompositorEffect: ShaderCreateFromSpirV failed for '{debugName}'.");
            return false;
        }
        return true;
    }

    private static Rid CreateFallback2d(RenderingDevice rd, RenderingDevice.DataFormat fmt, byte[] pixelBytes)
    {
        var texFmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = fmt,
            Width = 1,
            Height = 1,
            Depth = 1,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit
        };
        return rd.TextureCreate(texFmt, new RDTextureView(), new Godot.Collections.Array<byte[]> { pixelBytes });
    }

    private static Rid CreateFallback2dArray(RenderingDevice rd, RenderingDevice.DataFormat fmt, int layers, byte[] pixelBytes)
    {
        var texFmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2DArray,
            Format = fmt,
            Width = 1,
            Height = 1,
            Depth = 1,
            Mipmaps = 1,
            ArrayLayers = (uint)layers,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit
        };
        var data = new Godot.Collections.Array<byte[]>();
        for (int i = 0; i < layers; i++)
        {
            data.Add(pixelBytes);
        }
        return rd.TextureCreate(texFmt, new RDTextureView(), data);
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

        ulong tStart = 0, tEnd = 0;
        for (uint i = 0; i < count; i++)
        {
            string name = rd.GetCapturedTimestampName(i);
            switch (name)
            {
                case "Cut75b_HeroCliffStart": tStart = rd.GetCapturedTimestampGpuTime(i); break;
                case "Cut75b_HeroCliffEnd": tEnd = rd.GetCapturedTimestampGpuTime(i); break;
            }
        }
        if (tStart > 0 && tEnd >= tStart)
        {
            _lastSampledTimestampFrame = tsFrame;
            LastDrawGpuMs = (tEnd - tStart) / 1_000_000.0;
        }
    }

    public void DisposeRdResources()
    {
        _rdInitialized = false;
        Enabled = false;
        IsActiveThisFrame = false;

        RenderingDevice? rd;
        List<Rid> fbRids;
        List<Rid> otherRids;
        lock (_rdDisposeLock)
        {
            if (!TryDrainRdRidsLocked(out rd, out fbRids, out otherRids))
            {
                return;
            }
        }
        FreeDrainedRidsOnRenderThread(rd!, fbRids, otherRids);
    }

    public override void _Notification(int what)
    {
        if (what != NotificationPredelete)
        {
            return;
        }
        _rdInitialized = false;
        Enabled = false;
        IsActiveThisFrame = false;
        ScheduleDisposeCapturedRids();
    }

    protected override void Dispose(bool disposing)
    {
        _rdInitialized = false;
        IsActiveThisFrame = false;
        ScheduleDisposeCapturedRids();
        base.Dispose(disposing);
    }

    private void ScheduleDisposeCapturedRids()
    {
        RenderingDevice? rd;
        List<Rid> fbRids;
        List<Rid> otherRids;
        lock (_rdDisposeLock)
        {
            if (!TryDrainRdRidsLocked(out rd, out fbRids, out otherRids))
            {
                return;
            }
        }

        if (RenderingServer.Singleton is null)
        {
            return;
        }

        RenderingServer.CallOnRenderThread(Callable.From(() => FreeDrainedRidsOnRenderThread(rd!, fbRids, otherRids)));
    }

    private bool TryDrainRdRidsLocked(out RenderingDevice? rd, out List<Rid> fbRids, out List<Rid> otherRids)
    {
        rd = _rd;
        if (rd is null)
        {
            fbRids = new List<Rid>(0);
            otherRids = new List<Rid>(0);
            return false;
        }

        fbRids = new List<Rid>(_viewFramebuffers.Count);
        for (int i = 0; i < _viewFramebuffers.Count; i++)
        {
            if (_viewFramebuffers[i].FbRid.IsValid)
            {
                fbRids.Add(_viewFramebuffers[i].FbRid);
            }
        }
        _viewFramebuffers.Clear();
        _cachedFbFormat = RenderingDevice.InvalidFormatId;

        otherRids = new List<Rid>(18)
        {
            _renderPipeRid,
            _depthCopyPipeRid,
            _renderShaderRid,
            _depthCopyShaderRid,
            _opaqueDepthCopyRid,
            _vertexArrayRid,
            _indexArrayRid,
            _vertexBufferRid,
            _indexBufferRid,
            _frameUboRid,
            _linearClampSamplerRid,
            _nearestClampSamplerRid,
            _pbrRepeatSamplerRid,
            _fallbackR16fRid,
            _fallbackRgba8Rid,
            _fallbackRgba8SrgbRid,
            _fallbackArrSrgbRid,
            _fallbackArrDataRid
        };

        _renderPipeRid = new Rid();
        _depthCopyPipeRid = new Rid();
        _renderShaderRid = new Rid();
        _depthCopyShaderRid = new Rid();
        _opaqueDepthCopyRid = new Rid();
        _opaqueDepthCopySize = Vector2I.Zero;
        _vertexArrayRid = new Rid();
        _indexArrayRid = new Rid();
        _vertexBufferRid = new Rid();
        _indexBufferRid = new Rid();
        _frameUboRid = new Rid();
        _linearClampSamplerRid = new Rid();
        _nearestClampSamplerRid = new Rid();
        _pbrRepeatSamplerRid = new Rid();
        _fallbackR16fRid = new Rid();
        _fallbackRgba8Rid = new Rid();
        _fallbackRgba8SrgbRid = new Rid();
        _fallbackArrSrgbRid = new Rid();
        _fallbackArrDataRid = new Rid();
        _uploadedMesh = null;
        _rd = null;
        return true;
    }

    private static void FreeDrainedRidsOnRenderThread(RenderingDevice rd, List<Rid> fbRids, List<Rid> otherRids)
    {
        for (int i = 0; i < fbRids.Count; i++)
        {
            Rid fb = fbRids[i];
            if (fb.IsValid && rd.FramebufferIsValid(fb))
            {
                rd.FreeRid(fb);
            }
        }
        for (int i = 0; i < otherRids.Count; i++)
        {
            Rid rid = otherRids[i];
            if (rid.IsValid)
            {
                rd.FreeRid(rid);
            }
        }
    }
}
