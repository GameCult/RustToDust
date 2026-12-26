using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;

namespace RustToDust.Client;

/// <summary>
/// Forward+ Vulkan compute pipeline (<c>PostTransparent</c>) owning:
/// Pass 0: <c>flow_field_step.glsl</c> (camera-snapped 3m 64x24x64 RGBA16F ping-pong -> <see cref="Texture3Drd"/>)
/// Pass 0b: <c>smoke_mboit_splat.glsl</c> (512x512 light-space 4-moment MBOIT shadow splat)
/// Pass 1: <c>volumetric_tile_cull.glsl</c> (16x16 half-res tiles + 128-element Bitonic sort)
/// Pass 2: <c>volumetric_raymarch.glsl</c> (sorted monotonic sweep-line + Mixwell RDF + Gabor LOD + MBOIT self-shadow)
/// Pass 2b: <c>volumetric_reproject.glsl</c> (half-res temporal reprojection + variance neighborhood clamp)
/// Pass C0: <c>shaders/cloud_weather_map.glsl</c> (256x256 advected 32km weather map)
/// Pass C1: <c>shaders/cloud_raymarch.glsl</c> (4x4 Bayer quarter-res Nubis 3D cloud march)
/// Pass C2: <c>shaders/cloud_reproject.glsl</c> (half-res temporal reprojection + disocclusion reconstruction)
/// Pass C3: <c>shaders/cloud_godrays.glsl</c> (quarter-res crepuscular godray shafts; 0ms skipped when clear)
/// Pass 3: <c>volumetric_composite.glsl</c> (far valley height fog + Option A cloud/smoke shadows + clouds + godrays + combat smoke)
/// </summary>
public sealed partial class VolumetricCompositorEffect : CompositorEffect
{
    public const int FlowDimX = 64;
    public const int FlowDimY = 24;
    public const int FlowDimZ = 64;
    public const float FlowVoxelSizeMeters = 3.0f;
    public const int TileSizeHalfRes = 16;
    public const int TileStrideBytes = 112;
    public const int FrameUboBytes = 512;
    internal static int NativeFrameUboSizeBytes => Marshal.SizeOf<VolumetricFrameUbo>();

    private const int CloudShapeDim = 128;
    private const int CloudDetailDim = 32;
    private const int CloudWeatherDim = 256;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct VolumetricFrameUbo
    {
        public Vector4 InvProj0, InvProj1, InvProj2, InvProj3;
        public Vector4 CamPosTime;
        public Vector4 CamRightAspect;
        public Vector4 CamUpTanHalfFov;
        public Vector4 CamFwdNearFar; // w = nightFactor [0..1]
        public Vector4 SunDirIntensity;
        public Vector4 SunColorExt;
        public Vector4 AmbientColorFog;
        public Vector4 ViewportInfo;
        public uint HalfW, HalfH, TilesX, FrameIndex;
        public Vector4 FlowOriginVoxel;
        public Vector4 FlowInvExtentDt;
        public int DeltaX, DeltaY, DeltaZ, ImpulseCount;
        public uint MaxSteps, MaxIter, IsFullRes, QualityPad;
        public Vector4 LightVp0, LightVp1, LightVp2, LightVp3;
        public Vector4 SmokeShadowParams;
        // Cut 17a/17b extension (bytes 352..511, exact 512 B std140)
        public Vector4 WeatherWindParams;
        public Vector4 WeatherFogParams;
        public Vector4 CloudParams0;
        public Vector4 CloudParams1;
        public uint CloudGridW, CloudGridH, CloudBayerIndex, CloudFlags;
        public Vector4 PrevViewProj0, PrevViewProj1, PrevViewProj2, PrevViewProj3;
        public Vector4 WeatherTintParams;
    }

    private readonly Texture3Drd _flowTexRd;
    private VolumetricEmitterPool _emitterPool;

    // Atmosphere & weather parameters updated from game thread
    private readonly object _atmoLock = new();
    private readonly object _flowLock = new();
    private readonly object _rdDisposeLock = new();
    private Vector3 _flowOriginWorld;
    private Vector3 _flowInvExtent = new(
        1f / (FlowDimX * FlowVoxelSizeMeters),
        1f / (FlowDimY * FlowVoxelSizeMeters),
        1f / (FlowDimZ * FlowVoxelSizeMeters));
    private Vector3 _sunDir = new Vector3(0.45f, 0.55f, 0.70f).Normalized();
    private float _sunEnergy = 1.25f;
    private Color _sunColor = Colors.White;
    private Color _ambientColor = new(0.28f, 0.34f, 0.42f);
    private float _globalExtinctionScale = 0.28f;
    private float _nightFactor;
    private VfxResolutionScale _resolutionScale = VfxResolutionScale.Half;
    private VolumetricSamples _volumetricSamples = VolumetricSamples.Medium;
    private bool _cloudsEnabled = true;

    private Vector3 _weatherWindVel = new(1.25f, 0f, 0.55f);
    private float _farValleyFogDensity = 0.00018f;
    private float _farFogHeightFalloff = 0.0075f;
    private float _farFogBaseY = -8f;
    private float _farFogStrength = 0.35f;
    private Color _farFogLightColor = new(0.46f, 0.54f, 0.64f);
    private float _cloudCover = 0.14f;
    private float _lowCloudCover = 0.10f;
    private float _highCloudCover = 0.22f;
    private float _cloudType = 0.40f;
    private float _precipAbsorption;
    private float _cloudShadowStrength = 0.85f;
    private float _cloudDensityScale = 0.14f;
    private bool _forceCloudHistoryReset = true;

    private byte[]? _pendingSkyViewBytes;
    private Vector2I _pendingSkyViewSize;
    private bool _skyViewDirty;

    // Render-thread RD state
    private RenderingDevice? _rd;
    private bool _rdInitialized;
    private bool _rdFailed;

    private Rid _flowShaderRid, _flowPipeRid;
    private Rid _mboitShaderRid, _mboitPipeRid;
    private Rid _cullShaderRid, _cullPipeRid;
    private Rid _marchShaderRid, _marchPipeRid;
    private Rid _volReprojShaderRid, _volReprojPipeRid;
    private Rid _compShaderRid, _compPipeRid;
    private Rid _bakeShaderRid, _bakePipeRid;
    private Rid _weatherShaderRid, _weatherPipeRid;
    private Rid _cloudMarchShaderRid, _cloudMarchPipeRid;
    private Rid _cloudReprojShaderRid, _cloudReprojPipeRid;
    private Rid _godrayShaderRid, _godrayPipeRid;

    private readonly Rid[] _flowTexRids = new Rid[2];
    private Rid _smokeB0Rid;
    private Rid _smokeMomentsRid;
    private int _flowReadIdx;
    private Vector3I _prevFlowVoxelOrigin;
    private bool _hasPrevFlowOrigin;

    private Rid _cloudShapeTexRid;
    private Rid _cloudDetailTexRid;
    private Rid _cloudWeatherTexRid;
    private Rid _skyViewTexRid;
    private Vector2I _skyViewSize;
    private Rid _cloudQuarterTexRid;
    private Rid _cloudQuarterDepthTexRid;
    private readonly Rid[] _cloudHistTexRids = new Rid[2];
    private readonly Rid[] _cloudHistDepthTexRids = new Rid[2];
    private Vector2I _cloudSize;
    private Vector2I _cloudQuarterSize;
    private int _cloudHistReadIdx;
    private Rid _godrayTexRid;
    private Vector2I _godraySize;
    private bool _godrayTexDirty;

    private Projection _prevViewProj;
    private Vector3 _prevCloudCamPos;
    private bool _hasPrevViewProj;

    private Rid _nearestSamplerRid;
    private Rid _linearSamplerRid;
    private Rid _repeatLinearSamplerRid;
    private Rid _skyViewSamplerRid;
    private Rid _frameUboRid;
    private Rid _flashLightUboRid;
    private Rid _emitterSsboRid;
    private Rid _impulseSsboRid;
    private Rid _vortexSsboRid;
    private Rid _tileSsboRid;
    private int _tileSsboCapacityTiles;

    private Rid _halfVolRid;
    private Rid _halfVolDepthRid;
    private readonly Rid[] _volHistTexRids = new Rid[2];
    private readonly Rid[] _volHistDepthRids = new Rid[2];
    private Vector2I _halfVolSize;
    private int _volHistReadIdx;
    private bool _hadSmokeLastFrame;
    private uint _frameCounter;

    // Pre-allocated CPU staging buffers (zero per-frame allocations)
    private readonly byte[] _uboBytes = new byte[FrameUboBytes];
    private readonly byte[] _bakePushBytes = new byte[16];
    private readonly byte[] _emitterUploadBytes = new byte[VolumetricEmitterPool.MaxEmitters * VolumetricEmitterPool.EmitterStrideBytes];
    private readonly byte[] _impulseUploadBytes = new byte[VolumetricEmitterPool.MaxFlowImpulses * VolumetricEmitterPool.ImpulseStrideBytes];
    private readonly byte[] _vortexUploadBytes = new byte[VolumetricEmitterPool.MaxVortexBrushes * VolumetricEmitterPool.VortexStrideBytes];
    private readonly byte[] _flashLightUploadBytes = new byte[VolumetricEmitterPool.MaxFlashLights * VolumetricEmitterPool.FlashLightStrideBytes];

    // Lightweight RD timestamp telemetry (populated when ProfilingEnabled == true)
    public bool ProfilingEnabled { get; set; }
    private ulong _lastSampledTimestampFrame = ulong.MaxValue;
    public double LastFlowGpuMs { get; private set; }
    public double LastMboitGpuMs { get; private set; }
    public double LastCullGpuMs { get; private set; }
    public double LastMarchGpuMs { get; private set; }
    public double LastCloudGpuMs { get; private set; }
    public double LastGodrayGpuMs { get; private set; }
    public double LastCompGpuMs { get; private set; }
    public double LastTotalGpuMs => LastFlowGpuMs + LastMboitGpuMs + LastCullGpuMs + LastMarchGpuMs + LastCloudGpuMs + LastGodrayGpuMs + LastCompGpuMs;
    public Vector2I LastMarchSize { get; private set; }
    public Vector2I LastCloudSize { get; private set; }
    public int CurrentMaxSteps { get; private set; } = 10;
    public int CurrentMaxIter { get; private set; } = 15;
    public bool LastCloudPassRan { get; private set; }
    public bool LastGodrayPassRan { get; private set; }
    public bool IsGodrayTexDirty => _godrayTexDirty;

    public VolumetricCompositorEffect() : this(new Texture3Drd(), new VolumetricEmitterPool())
    {
    }

    public VolumetricCompositorEffect(Texture3Drd flowTexRd, VolumetricEmitterPool emitterPool)
    {
        _flowTexRd = flowTexRd;
        _emitterPool = emitterPool;
        EffectCallbackType = EffectCallbackTypeEnum.PostTransparent;
        AccessResolvedColor = true;
        AccessResolvedDepth = true;
        Enabled = true;
    }

    public void GetFlowBounds(out Vector3 flowOriginWorld, out Vector3 flowInvExtent)
    {
        lock (_flowLock)
        {
            flowOriginWorld = _flowOriginWorld;
            flowInvExtent = _flowInvExtent;
        }
    }

    public void SetEmitterPool(VolumetricEmitterPool pool)
    {
        _emitterPool = pool ?? throw new ArgumentNullException(nameof(pool));
    }

    public void ResetCloudHistory()
    {
        lock (_atmoLock)
        {
            _forceCloudHistoryReset = true;
        }
    }

    public void SetSkyViewImage(Image? skyViewImage)
    {
        if (skyViewImage is null || skyViewImage.IsEmpty())
        {
            return;
        }
        Image src = skyViewImage.GetFormat() == Image.Format.Rgbah
            ? skyViewImage
            : skyViewImage.Duplicate() as Image ?? skyViewImage;
        if (src.GetFormat() != Image.Format.Rgbah)
        {
            src.Convert(Image.Format.Rgbah);
        }
        byte[] data = src.GetData();
        Vector2I size = new(src.GetWidth(), src.GetHeight());
        if (!ReferenceEquals(src, skyViewImage))
        {
            src.Dispose();
        }
        lock (_atmoLock)
        {
            _pendingSkyViewBytes = data;
            _pendingSkyViewSize = size;
            _skyViewDirty = true;
        }
    }

    public void ApplyGraphicsSettings(GraphicsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_atmoLock)
        {
            _resolutionScale = settings.VfxResolution;
            _volumetricSamples = settings.VolumetricSamples;
            if (_cloudsEnabled != settings.VolumetricCloudsEnabled)
            {
                _cloudsEnabled = settings.VolumetricCloudsEnabled;
                _forceCloudHistoryReset = true;
            }
        }
    }

    public void SetWeather(
        Vector3 windVel,
        float farValleyFogDensity,
        float farFogHeightFalloff,
        float farFogBaseY,
        float farFogStrength,
        Color farFogLightColor,
        float cloudCover = 0.14f,
        float lowCloudCover = 0.10f,
        float highCloudCover = 0.22f,
        float cloudType = 0.40f,
        float precipAbsorption = 0f,
        float cloudShadowStrength = 0.85f)
    {
        lock (_atmoLock)
        {
            _weatherWindVel = windVel;
            _farValleyFogDensity = Math.Clamp(farValleyFogDensity, 0f, 0.05f);
            _farFogHeightFalloff = Math.Clamp(farFogHeightFalloff, 0.0005f, 0.2f);
            _farFogBaseY = float.IsFinite(farFogBaseY) ? farFogBaseY : -8f;
            _farFogStrength = Math.Clamp(farFogStrength, 0f, 1f);
            _farFogLightColor = farFogLightColor;
            _cloudCover = Math.Clamp(cloudCover, 0f, 1f);
            _lowCloudCover = Math.Clamp(lowCloudCover, 0f, 1f);
            _highCloudCover = Math.Clamp(highCloudCover, 0f, 1f);
            _cloudType = Math.Clamp(cloudType, 0f, 1f);
            _precipAbsorption = Math.Clamp(precipAbsorption, 0f, 1f);
            _cloudShadowStrength = Math.Clamp(cloudShadowStrength, 0f, 1f);
        }
    }

    public void SetAtmosphere(
        Vector3 sunDir,
        float sunEnergy,
        Color sunColor,
        Color ambientColor,
        float extinctionScale = 0.28f,
        float nightFactor = 0f)
    {
        lock (_atmoLock)
        {
            _sunDir = sunDir.LengthSquared() > 1e-5f ? sunDir.Normalized() : Vector3.Up;
            _sunEnergy = MathF.Max(0.05f, sunEnergy);
            _sunColor = sunColor;
            _ambientColor = ambientColor;
            _globalExtinctionScale = Math.Clamp(extinctionScale, 0.05f, 2.0f);
            _nightFactor = Math.Clamp(nightFactor, 0f, 1f);
        }
    }

    public override void _RenderCallback(int effectCallbackType, RenderData renderData)
    {
        if (effectCallbackType != (int)EffectCallbackTypeEnum.PostTransparent || _rdFailed)
        {
            return;
        }

        RenderingDevice? rd = RenderingServer.GetRenderingDevice();
        if (rd is null)
        {
            return;
        }

        if (!_rdInitialized && !TryInitializeRd(rd))
        {
            _rdFailed = true;
            return;
        }

        using RenderSceneBuffers? rawBuffers = renderData.GetRenderSceneBuffers();
        if (rawBuffers is not RenderSceneBuffersRD sceneBuffers)
        {
            return;
        }

        using RenderSceneData? sceneData = renderData.GetRenderSceneData();
        if (sceneData is null)
        {
            return;
        }

        Vector2I fullSize = sceneBuffers.GetInternalSize();
        if (fullSize.X < 2 || fullSize.Y < 2)
        {
            return;
        }

        VfxResolutionScale resScale;
        VolumetricSamples volSamples;
        Vector3 sunDir;
        float sunEnergy;
        Color sunCol, ambCol;
        float extScale, nightFactor;
        Vector3 weatherWindVel;
        float farFogDensity, farFogFalloff, farFogBaseY, farFogStrength;
        Color farFogColor;
        float cloudCover, lowCover, highCover, cloudType, precipAbs, cloudShadowStrength, cloudDensityScale;
        bool cloudsEnabled;
        bool resetHistoryReq;
        byte[]? skyBytes = null;
        Vector2I skyBytesSize = Vector2I.Zero;

        lock (_atmoLock)
        {
            resScale = _resolutionScale;
            volSamples = _volumetricSamples;
            sunDir = _sunDir;
            sunEnergy = _sunEnergy;
            sunCol = _sunColor;
            ambCol = _ambientColor;
            extScale = _globalExtinctionScale;
            nightFactor = _nightFactor;
            weatherWindVel = _weatherWindVel;
            farFogDensity = _farValleyFogDensity;
            farFogFalloff = _farFogHeightFalloff;
            farFogBaseY = _farFogBaseY;
            farFogStrength = _farFogStrength;
            farFogColor = _farFogLightColor;
            cloudCover = _cloudCover;
            lowCover = _lowCloudCover;
            highCover = _highCloudCover;
            cloudType = _cloudType;
            precipAbs = _precipAbsorption;
            cloudShadowStrength = _cloudShadowStrength;
            cloudDensityScale = _cloudDensityScale;
            cloudsEnabled = _cloudsEnabled;
            resetHistoryReq = _forceCloudHistoryReset;
            _forceCloudHistoryReset = false;

            if (_skyViewDirty && _pendingSkyViewBytes is not null)
            {
                skyBytes = _pendingSkyViewBytes;
                skyBytesSize = _pendingSkyViewSize;
                _skyViewDirty = false;
            }
        }

        if (skyBytes is not null && skyBytesSize.X > 0 && skyBytesSize.Y > 0)
        {
            EnsureSkyViewTexture(rd, skyBytesSize, skyBytes);
        }

        bool isFullRes = resScale == VfxResolutionScale.Full;
        float resFactor = GraphicsSettings.GetResolutionScaleFactor(resScale);
        Vector2I marchSize = isFullRes
            ? fullSize
            : new Vector2I(
                Math.Max(1, (int)MathF.Round(fullSize.X * resFactor)),
                Math.Max(1, (int)MathF.Round(fullSize.Y * resFactor)));
        int tilesX = Math.Max(1, (marchSize.X + TileSizeHalfRes - 1) / TileSizeHalfRes);
        int tilesY = Math.Max(1, (marchSize.Y + TileSizeHalfRes - 1) / TileSizeHalfRes);
        int totalTiles = tilesX * tilesY;
        (int maxSteps, int maxIter) = GraphicsSettings.GetVolumetricStepBudget(volSamples);

        Vector2I cloudSize = new(
            Math.Max(4, fullSize.X / 2),
            Math.Max(4, fullSize.Y / 2));
        Vector2I cloudQuarterSize = new(
            (cloudSize.X + 3) / 4,
            (cloudSize.Y + 3) / 4);
        Vector2I godraySize = new(
            Math.Max(1, (fullSize.X + 3) / 4),
            Math.Max(1, (fullSize.Y + 3) / 4));

        LastMarchSize = marchSize;
        LastCloudSize = cloudSize;
        CurrentMaxSteps = maxSteps;
        CurrentMaxIter = maxIter;

        bool volTexturesRecreated = EnsureHalfResAndTileBuffers(rd, marchSize, totalTiles);
        bool cloudTexturesRecreated = EnsureCloudAndGodrayBuffers(rd, cloudSize, cloudQuarterSize, godraySize);

        uint viewCount = Math.Max(1u, sceneData.GetViewCount());
        const uint view = 0u;

        Transform3D camXf = sceneData.GetCamTransform();
        Projection rawProj = sceneData.GetViewProjection(view);
        Projection viewMat = new(camXf.AffineInverse());
        Projection curViewProj = BuildVulkanReverseZViewProj(rawProj, viewMat);

        // Validate reverse-Z projection convention [1..0]
        Vector4 testNear = rawProj * new Vector4(0f, 0f, -0.05f, 1f);
        Projection revProj = (testNear.W != 0f && (testNear.Z / testNear.W) < 0f)
            ? Projection.CreateDepthCorrection(flipY: false) * rawProj
            : rawProj;
        Projection invProj = revProj.Inverse();

        Vector4 nearView = invProj * new Vector4(0f, 0f, 1f, 1f);
        Vector4 farView = invProj * new Vector4(0f, 0f, 0f, 1f);
        float zNear = MathF.Max(0.01f, MathF.Abs(nearView.W) > 1e-6f ? -nearView.Z / nearView.W : 0.05f);
        float zFar = MathF.Abs(farView.W) > 1e-6f && (-farView.Z / farView.W) > zNear + 1f
            ? -farView.Z / farView.W
            : 4800f;

        float tanHalfFovY = 1f / MathF.Max(1e-4f, MathF.Abs(rawProj.Y.Y));
        float aspect = MathF.Abs(rawProj.Y.Y) / MathF.Max(1e-4f, MathF.Abs(rawProj.X.X));

        Vector3 camPos = camXf.Origin;
        Vector3 camRight = camXf.Basis.X.Normalized();
        Vector3 camUp = camXf.Basis.Y.Normalized();
        Vector3 camFwd = (-camXf.Basis.Z).Normalized();

        bool camJumped = _hasPrevViewProj && camPos.DistanceSquaredTo(_prevCloudCamPos) > 2500f;
        bool resetHistory = !_hasPrevViewProj || resetHistoryReq || cloudTexturesRecreated || camJumped;
        Projection prevVpForUbo = resetHistory ? curViewProj : _prevViewProj;

        _emitterPool.CopyRenderSnapshot(
            _emitterUploadBytes,
            _impulseUploadBytes,
            _vortexUploadBytes,
            out int emitterCount,
            out int impulseCount,
            out int vortexCount,
            out float elapsedTime,
            out float dt);

        Vector3I newVoxelOrigin = new(
            (int)MathF.Floor((camPos.X - 96f) / FlowVoxelSizeMeters),
            (int)MathF.Floor((camPos.Y - 24f) / FlowVoxelSizeMeters),
            (int)MathF.Floor((camPos.Z - 96f) / FlowVoxelSizeMeters));
        Vector3I flowDelta = _hasPrevFlowOrigin ? (newVoxelOrigin - _prevFlowVoxelOrigin) : Vector3I.Zero;
        _prevFlowVoxelOrigin = newVoxelOrigin;
        _hasPrevFlowOrigin = true;

        Vector3 flowOriginWorld = new(
            newVoxelOrigin.X * FlowVoxelSizeMeters,
            newVoxelOrigin.Y * FlowVoxelSizeMeters,
            newVoxelOrigin.Z * FlowVoxelSizeMeters);
        Vector3 flowInvExtent = new(
            1f / (FlowDimX * FlowVoxelSizeMeters),
            1f / (FlowDimY * FlowVoxelSizeMeters),
            1f / (FlowDimZ * FlowVoxelSizeMeters));

        SmolderMboit.BuildLightViewProjColumns(
            new System.Numerics.Vector3(sunDir.X, sunDir.Y, sunDir.Z),
            new System.Numerics.Vector3(camPos.X, camPos.Y, camPos.Z),
            new System.Numerics.Vector3(camFwd.X, camFwd.Y, camFwd.Z),
            out System.Numerics.Vector4 lv0,
            out System.Numerics.Vector4 lv1,
            out System.Numerics.Vector4 lv2,
            out System.Numerics.Vector4 lv3);

        float stormFog = Math.Clamp(MathF.Max(precipAbs, MathF.Max(0f, farFogStrength - 0.80f) / 0.20f * 0.65f), 0f, 1f);
        float cloudBaseY = Mathf.Lerp(2250f, 560f, stormFog);
        float cloudTopY = cloudBaseY + Mathf.Lerp(1500f, 5700f, SmoothStep(0.15f, 1.0f, cloudType));
        int cloudMarchSteps = volSamples switch
        {
            VolumetricSamples.Low => 20,
            VolumetricSamples.Medium => 28,
            VolumetricSamples.High => 44,
            VolumetricSamples.Ultra => 56,
            _ => 28
        };

        bool volFirstEmit = emitterCount > 0 && !_hadSmokeLastFrame;
        bool resetVolHistory = !_hasPrevViewProj || resetHistoryReq || volTexturesRecreated || camJumped || volFirstEmit;
        bool godraysEnabled = cloudsEnabled && (cloudCover >= 0.42f || precipAbs >= 0.05f || (farFogDensity >= 0.00035f && farFogStrength >= 0.76f));
        uint cloudFlags = (cloudsEnabled ? 1u : 0u)
                        | (resetHistory ? 2u : 0u)
                        | (godraysEnabled ? 4u : 0u)
                        | (resetVolHistory ? 8u : 0u);

        _frameCounter++;
        var ubo = new VolumetricFrameUbo
        {
            InvProj0 = invProj.X,
            InvProj1 = invProj.Y,
            InvProj2 = invProj.Z,
            InvProj3 = invProj.W,
            CamPosTime = new Vector4(camPos.X, camPos.Y, camPos.Z, elapsedTime),
            CamRightAspect = new Vector4(camRight.X, camRight.Y, camRight.Z, aspect),
            CamUpTanHalfFov = new Vector4(camUp.X, camUp.Y, camUp.Z, tanHalfFovY),
            CamFwdNearFar = new Vector4(camFwd.X, camFwd.Y, camFwd.Z, nightFactor),
            SunDirIntensity = new Vector4(sunDir.X, sunDir.Y, sunDir.Z, sunEnergy),
            SunColorExt = new Vector4(sunCol.R, sunCol.G, sunCol.B, extScale),
            AmbientColorFog = new Vector4(ambCol.R, ambCol.G, ambCol.B, zNear),
            ViewportInfo = new Vector4(fullSize.X, fullSize.Y, zFar, emitterCount),
            HalfW = (uint)marchSize.X,
            HalfH = (uint)marchSize.Y,
            TilesX = (uint)tilesX,
            FrameIndex = _frameCounter,
            FlowOriginVoxel = new Vector4(flowOriginWorld.X, flowOriginWorld.Y, flowOriginWorld.Z, FlowVoxelSizeMeters),
            FlowInvExtentDt = new Vector4(flowInvExtent.X, flowInvExtent.Y, flowInvExtent.Z, dt),
            DeltaX = flowDelta.X,
            DeltaY = flowDelta.Y,
            DeltaZ = flowDelta.Z,
            ImpulseCount = impulseCount,
            MaxSteps = (uint)maxSteps,
            MaxIter = (uint)maxIter,
            IsFullRes = isFullRes ? 1u : 0u,
            QualityPad = (uint)Math.Clamp(vortexCount, 0, VolumetricEmitterPool.MaxVortexBrushes),
            LightVp0 = new Vector4(lv0.X, lv0.Y, lv0.Z, lv0.W),
            LightVp1 = new Vector4(lv1.X, lv1.Y, lv1.Z, lv1.W),
            LightVp2 = new Vector4(lv2.X, lv2.Y, lv2.Z, lv2.W),
            LightVp3 = new Vector4(lv3.X, lv3.Y, lv3.Z, lv3.W),
            SmokeShadowParams = new Vector4(
                SmolderMboit.WorldExtentMeters,
                SmolderMboit.DepthSpanMeters,
                SmolderMboit.DefaultShadowStrength,
                SmolderMboit.DefaultAmbientFloor),
            WeatherWindParams = new Vector4(weatherWindVel.X, weatherWindVel.Y, weatherWindVel.Z, farFogDensity),
            WeatherFogParams = new Vector4(farFogFalloff, farFogBaseY, farFogStrength, cloudShadowStrength),
            CloudParams0 = new Vector4(cloudCover, lowCover, highCover, cloudType),
            CloudParams1 = new Vector4(cloudBaseY, cloudTopY, precipAbs, cloudDensityScale),
            CloudGridW = (uint)cloudSize.X,
            CloudGridH = (uint)cloudSize.Y,
            CloudBayerIndex = _frameCounter & 15u,
            CloudFlags = cloudFlags,
            PrevViewProj0 = prevVpForUbo.X,
            PrevViewProj1 = prevVpForUbo.Y,
            PrevViewProj2 = prevVpForUbo.Z,
            PrevViewProj3 = prevVpForUbo.W,
            WeatherTintParams = new Vector4(farFogColor.R, farFogColor.G, farFogColor.B, cloudMarchSteps)
        };

        MemoryMarshal.Write(_uboBytes, in ubo);
        rd.BufferUpdate(_frameUboRid, 0, FrameUboBytes, _uboBytes);

        _emitterPool.CopyFlashLights(_flashLightUploadBytes, out int _);
        rd.BufferUpdate(_flashLightUboRid, 0, (uint)_flashLightUploadBytes.Length, _flashLightUploadBytes);

        if (emitterCount > 0)
        {
            uint emBytes = (uint)(emitterCount * VolumetricEmitterPool.EmitterStrideBytes);
            rd.BufferUpdate(_emitterSsboRid, 0, emBytes, _emitterUploadBytes);
        }
        if (impulseCount > 0)
        {
            uint impBytes = (uint)(impulseCount * VolumetricEmitterPool.ImpulseStrideBytes);
            rd.BufferUpdate(_impulseSsboRid, 0, impBytes, _impulseUploadBytes);
        }
        if (vortexCount > 0)
        {
            uint vtxBytes = (uint)(vortexCount * VolumetricEmitterPool.VortexStrideBytes);
            rd.BufferUpdate(_vortexSsboRid, 0, vtxBytes, _vortexUploadBytes);
        }

        int writeIdx = 1 - _flowReadIdx;
        Rid prevFlowRid = _flowTexRids[_flowReadIdx];
        Rid nextFlowRid = _flowTexRids[writeIdx];

        int cloudWriteIdx = 1 - _cloudHistReadIdx;
        Rid cloudHistReadRid = _cloudHistTexRids[_cloudHistReadIdx];
        Rid cloudHistReadDepthRid = _cloudHistDepthTexRids[_cloudHistReadIdx];
        Rid cloudHistWriteRid = _cloudHistTexRids[cloudWriteIdx];
        Rid cloudHistWriteDepthRid = _cloudHistDepthTexRids[cloudWriteIdx];

        bool captureThisFrame = ProfilingEnabled && (_frameCounter & 7u) == 0u && _frameCounter >= 24u && rd.GetCapturedTimestampsCount() < 180;
        if (ProfilingEnabled)
        {
            SamplePreviousFrameTimestamps(rd);
        }
        if (captureThisFrame)
        {
            rd.CaptureTimestamp("Cut10b_FlowStart");
        }

        if (!godraysEnabled && _godrayTexDirty && _godrayTexRid.IsValid)
        {
            rd.TextureClear(_godrayTexRid, new Color(0f, 0f, 0f, 0f), 0, 1, 0, 1);
            _godrayTexDirty = false;
        }

        // Compute pass list
        long computeList = rd.ComputeListBegin();

        // Pass 0: flow_field_step (64x24x64 / 8x4x8 = 8x6x8 groups)
        Rid flowSet = GetPass0UniformSet(prevFlowRid, nextFlowRid);
        rd.ComputeListBindComputePipeline(computeList, _flowPipeRid);
        rd.ComputeListBindUniformSet(computeList, flowSet, 0);
        rd.ComputeListDispatch(computeList, 8, 6, 8);

        bool farFogActive = farFogDensity > 1e-5f && farFogStrength > 0.002f;

        if (emitterCount > 0)
        {
            // Pass 0b: smoke_mboit_splat (512x512 light-space 4-moment shadow splat, 0ms when emitterCount == 0)
            rd.ComputeListAddBarrier(computeList);
            if (captureThisFrame)
            {
                rd.ComputeListEnd();
                rd.CaptureTimestamp("Cut10b_MboitStart");
                computeList = rd.ComputeListBegin();
            }

            Rid mboitSet = GetPass0bUniformSet();
            rd.ComputeListBindComputePipeline(computeList, _mboitPipeRid);
            rd.ComputeListBindUniformSet(computeList, mboitSet, 0);
            rd.ComputeListDispatch(computeList, 32, 32, 1);

            for (uint v = 0; v < viewCount; v++)
            {
                Rid colorLayer = sceneBuffers.GetColorLayer(v, false);
                Rid depthLayer = sceneBuffers.GetDepthLayer(v, false);
                if (!colorLayer.IsValid || !depthLayer.IsValid)
                {
                    continue;
                }

                // Pass 1: volumetric_tile_cull
                rd.ComputeListAddBarrier(computeList);
                if (captureThisFrame && v == 0)
                {
                    rd.ComputeListEnd();
                    rd.CaptureTimestamp("Cut10b_CullStart");
                    computeList = rd.ComputeListBegin();
                }

                Rid cullSet = GetPass1UniformSet(depthLayer);
                rd.ComputeListBindComputePipeline(computeList, _cullPipeRid);
                rd.ComputeListBindUniformSet(computeList, cullSet, 0);
                rd.ComputeListDispatch(computeList, (uint)tilesX, (uint)tilesY, 1);

                // Pass 2: volumetric_raymarch (reading freshly updated nextFlowRid!)
                rd.ComputeListAddBarrier(computeList);
                if (captureThisFrame && v == 0)
                {
                    rd.ComputeListEnd();
                    rd.CaptureTimestamp("Cut10b_MarchStart");
                    computeList = rd.ComputeListBegin();
                }

                Rid marchSet = GetPass2UniformSet(depthLayer, nextFlowRid);
                rd.ComputeListBindComputePipeline(computeList, _marchPipeRid);
                rd.ComputeListBindUniformSet(computeList, marchSet, 0);
                rd.ComputeListDispatch(computeList, (uint)tilesX, (uint)tilesY, 1);

                // Pass 2b: volumetric_reproject (half-res temporal reprojection + 3x3 variance box clamp)
                if (v == 0)
                {
                    int volWriteIdx = 1 - _volHistReadIdx;
                    Rid volHistReadRid = _volHistTexRids[_volHistReadIdx];
                    Rid volHistReadDepthRid = _volHistDepthRids[_volHistReadIdx];
                    Rid volHistWriteRid = _volHistTexRids[volWriteIdx];
                    Rid volHistWriteDepthRid = _volHistDepthRids[volWriteIdx];

                    rd.ComputeListAddBarrier(computeList);
                    Rid volReprojSet = GetPass2bUniformSet(depthLayer, volHistReadRid, volHistReadDepthRid, volHistWriteRid, volHistWriteDepthRid);
                    rd.ComputeListBindComputePipeline(computeList, _volReprojPipeRid);
                    rd.ComputeListBindUniformSet(computeList, volReprojSet, 0);
                    rd.ComputeListDispatch(computeList, (uint)tilesX, (uint)tilesY, 1);
                    _volHistReadIdx = volWriteIdx;
                }
            }
        }

        LastCloudPassRan = false;
        LastGodrayPassRan = false;
        if (cloudsEnabled)
        {
            Rid depthLayer0 = sceneBuffers.GetDepthLayer(0, false);
            if (depthLayer0.IsValid)
            {
                LastCloudPassRan = true;
                rd.ComputeListAddBarrier(computeList);
                if (captureThisFrame)
                {
                    rd.ComputeListEnd();
                    rd.CaptureTimestamp("Cut17b_CloudStart");
                    computeList = rd.ComputeListBegin();
                }

                // Pass C0: cloud_weather_map (256x256 -> 16x16 groups)
                Rid weatherSet = GetPassC0UniformSet();
                rd.ComputeListBindComputePipeline(computeList, _weatherPipeRid);
                rd.ComputeListBindUniformSet(computeList, weatherSet, 0);
                rd.ComputeListDispatch(computeList, CloudWeatherDim / 16, CloudWeatherDim / 16, 1);

                // Pass C1: cloud_raymarch (4x4 Bayer quarter-res)
                rd.ComputeListAddBarrier(computeList);
                Rid cloudMarchSet = GetPassC1UniformSet(depthLayer0);
                rd.ComputeListBindComputePipeline(computeList, _cloudMarchPipeRid);
                rd.ComputeListBindUniformSet(computeList, cloudMarchSet, 0);
                rd.ComputeListDispatch(
                    computeList,
                    (uint)((cloudQuarterSize.X + 7) / 8),
                    (uint)((cloudQuarterSize.Y + 7) / 8),
                    1);

                // Pass C2: cloud_reproject (half-res)
                rd.ComputeListAddBarrier(computeList);
                Rid cloudReprojSet = GetPassC2UniformSet(
                    depthLayer0,
                    cloudHistReadRid,
                    cloudHistReadDepthRid,
                    cloudHistWriteRid,
                    cloudHistWriteDepthRid);
                rd.ComputeListBindComputePipeline(computeList, _cloudReprojPipeRid);
                rd.ComputeListBindUniformSet(computeList, cloudReprojSet, 0);
                rd.ComputeListDispatch(
                    computeList,
                    (uint)((cloudSize.X + 15) / 16),
                    (uint)((cloudSize.Y + 15) / 16),
                    1);

                if (godraysEnabled)
                {
                    LastGodrayPassRan = true;
                    _godrayTexDirty = true;
                    rd.ComputeListAddBarrier(computeList);
                    if (captureThisFrame)
                    {
                        rd.ComputeListEnd();
                        rd.CaptureTimestamp("Cut17b_GodrayStart");
                        computeList = rd.ComputeListBegin();
                    }

                    // Pass C3: cloud_godrays (quarter full-res)
                    Rid godraySet = GetPassC3UniformSet(depthLayer0);
                    rd.ComputeListBindComputePipeline(computeList, _godrayPipeRid);
                    rd.ComputeListBindUniformSet(computeList, godraySet, 0);
                    rd.ComputeListDispatch(
                        computeList,
                        (uint)((godraySize.X + 15) / 16),
                        (uint)((godraySize.Y + 15) / 16),
                        1);
                }

                _cloudHistReadIdx = cloudWriteIdx;
            }
        }
        else
        {
            LastCloudGpuMs = 0.0;
            LastGodrayGpuMs = 0.0;
        }

        if (!godraysEnabled)
        {
            LastGodrayGpuMs = 0.0;
        }

        if (emitterCount > 0 || farFogActive || cloudsEnabled)
        {
            for (uint v = 0; v < viewCount; v++)
            {
                Rid colorLayer = sceneBuffers.GetColorLayer(v, false);
                Rid depthLayer = sceneBuffers.GetDepthLayer(v, false);
                if (!colorLayer.IsValid || !depthLayer.IsValid)
                {
                    continue;
                }

                // Pass 3: volumetric_composite (far valley fog + MBOIT/cloud shadows + clouds + godrays + combat smoke)
                rd.ComputeListAddBarrier(computeList);
                if (captureThisFrame && v == 0)
                {
                    rd.ComputeListEnd();
                    rd.CaptureTimestamp("Cut10b_CompStart");
                    computeList = rd.ComputeListBegin();
                }

                Rid activeCloudHistRid = _cloudHistTexRids[_cloudHistReadIdx];
                Rid activeCloudDepthRid = _cloudHistDepthTexRids[_cloudHistReadIdx];
                Rid activeVolRid = (emitterCount > 0 && v == 0) ? _volHistTexRids[_volHistReadIdx] : _halfVolRid;
                Rid compSet = GetPass3UniformSet(depthLayer, colorLayer, activeVolRid, activeCloudHistRid, activeCloudDepthRid);
                rd.ComputeListBindComputePipeline(computeList, _compPipeRid);
                rd.ComputeListBindUniformSet(computeList, compSet, 0);
                uint compGroupsX = (uint)((fullSize.X + 15) / 16);
                uint compGroupsY = (uint)((fullSize.Y + 15) / 16);
                rd.ComputeListDispatch(computeList, compGroupsX, compGroupsY, 1);
            }
        }

        rd.ComputeListEnd();

        if (captureThisFrame)
        {
            rd.CaptureTimestamp("Cut10b_End");
        }

        // Advance ping-pong & update global Texture3Drd + flow origin for GPUParticles3D
        _flowReadIdx = writeIdx;
        _flowTexRd.TextureRdRid = nextFlowRid;
        _prevViewProj = curViewProj;
        _prevCloudCamPos = camPos;
        _hasPrevViewProj = true;
        _hadSmokeLastFrame = emitterCount > 0;

        lock (_flowLock)
        {
            _flowOriginWorld = flowOriginWorld;
            _flowInvExtent = flowInvExtent;
        }
        RenderingServer.GlobalShaderParameterSet("rtd_flow_origin", flowOriginWorld);
        RenderingServer.GlobalShaderParameterSet("rtd_flow_inv_extent", flowInvExtent);
    }

    private void SamplePreviousFrameTimestamps(RenderingDevice rd)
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

        ulong tFlow = 0, tMboit = 0, tCull = 0, tMarch = 0, tCloud = 0, tGodray = 0, tComp = 0, tEnd = 0;
        for (uint i = 0; i < count; i++)
        {
            string name = rd.GetCapturedTimestampName(i);
            switch (name)
            {
                case "Cut10b_FlowStart": tFlow = rd.GetCapturedTimestampGpuTime(i); break;
                case "Cut10b_MboitStart": tMboit = rd.GetCapturedTimestampGpuTime(i); break;
                case "Cut10b_CullStart": tCull = rd.GetCapturedTimestampGpuTime(i); break;
                case "Cut10b_MarchStart": tMarch = rd.GetCapturedTimestampGpuTime(i); break;
                case "Cut17b_CloudStart": tCloud = rd.GetCapturedTimestampGpuTime(i); break;
                case "Cut17b_GodrayStart": tGodray = rd.GetCapturedTimestampGpuTime(i); break;
                case "Cut10b_CompStart": tComp = rd.GetCapturedTimestampGpuTime(i); break;
                case "Cut10b_End": tEnd = rd.GetCapturedTimestampGpuTime(i); break;
            }
        }

        if (tFlow == 0 || tEnd < tFlow)
        {
            return;
        }

        ulong NextAfter(ulong cur)
        {
            ulong best = tEnd;
            if (tMboit > cur && tMboit < best) best = tMboit;
            if (tCull > cur && tCull < best) best = tCull;
            if (tMarch > cur && tMarch < best) best = tMarch;
            if (tCloud > cur && tCloud < best) best = tCloud;
            if (tGodray > cur && tGodray < best) best = tGodray;
            if (tComp > cur && tComp < best) best = tComp;
            return best;
        }

        LastFlowGpuMs = (NextAfter(tFlow) - tFlow) / 1_000_000.0;
        LastMboitGpuMs = tMboit > tFlow ? (NextAfter(tMboit) - tMboit) / 1_000_000.0 : 0.0;
        LastCullGpuMs = tCull > tFlow ? (NextAfter(tCull) - tCull) / 1_000_000.0 : 0.0;
        LastMarchGpuMs = tMarch > tFlow ? (NextAfter(tMarch) - tMarch) / 1_000_000.0 : 0.0;
        LastCloudGpuMs = tCloud > tFlow ? (NextAfter(tCloud) - tCloud) / 1_000_000.0 : 0.0;
        LastGodrayGpuMs = tGodray > tFlow ? (NextAfter(tGodray) - tGodray) / 1_000_000.0 : 0.0;
        LastCompGpuMs = tComp > tFlow ? (tEnd - tComp) / 1_000_000.0 : 0.0;
    }

    private bool TryInitializeRd(RenderingDevice rd)
    {
        lock (_rdDisposeLock)
        {
            _rd = rd;
        }

        if (!TryCompileCompute(rd, "res://flow_field_step.glsl", "flow_field_step", out _flowShaderRid, out _flowPipeRid) ||
            !TryCompileCompute(rd, "res://smoke_mboit_splat.glsl", "smoke_mboit_splat", out _mboitShaderRid, out _mboitPipeRid) ||
            !TryCompileCompute(rd, "res://volumetric_tile_cull.glsl", "volumetric_tile_cull", out _cullShaderRid, out _cullPipeRid) ||
            !TryCompileCompute(rd, "res://volumetric_raymarch.glsl", "volumetric_raymarch", out _marchShaderRid, out _marchPipeRid) ||
            !TryCompileCompute(rd, "res://volumetric_reproject.glsl", "volumetric_reproject", out _volReprojShaderRid, out _volReprojPipeRid) ||
            !TryCompileCompute(rd, "res://volumetric_composite.glsl", "volumetric_composite", out _compShaderRid, out _compPipeRid) ||
            !TryCompileCompute(rd, "res://shaders/cloud_noise_bake.glsl", "cloud_noise_bake", out _bakeShaderRid, out _bakePipeRid) ||
            !TryCompileCompute(rd, "res://shaders/cloud_weather_map.glsl", "cloud_weather_map", out _weatherShaderRid, out _weatherPipeRid) ||
            !TryCompileCompute(rd, "res://shaders/cloud_raymarch.glsl", "cloud_raymarch", out _cloudMarchShaderRid, out _cloudMarchPipeRid) ||
            !TryCompileCompute(rd, "res://shaders/cloud_reproject.glsl", "cloud_reproject", out _cloudReprojShaderRid, out _cloudReprojPipeRid) ||
            !TryCompileCompute(rd, "res://shaders/cloud_godrays.glsl", "cloud_godrays", out _godrayShaderRid, out _godrayPipeRid))
        {
            return false;
        }

        var nearestState = new RDSamplerState
        {
            MinFilter = RenderingDevice.SamplerFilter.Nearest,
            MagFilter = RenderingDevice.SamplerFilter.Nearest,
            RepeatU = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatW = RenderingDevice.SamplerRepeatMode.ClampToEdge
        };
        _nearestSamplerRid = rd.SamplerCreate(nearestState);

        var linearState = new RDSamplerState
        {
            MinFilter = RenderingDevice.SamplerFilter.Linear,
            MagFilter = RenderingDevice.SamplerFilter.Linear,
            RepeatU = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatW = RenderingDevice.SamplerRepeatMode.ClampToEdge
        };
        _linearSamplerRid = rd.SamplerCreate(linearState);

        var repeatLinearState = new RDSamplerState
        {
            MinFilter = RenderingDevice.SamplerFilter.Linear,
            MagFilter = RenderingDevice.SamplerFilter.Linear,
            RepeatU = RenderingDevice.SamplerRepeatMode.Repeat,
            RepeatV = RenderingDevice.SamplerRepeatMode.Repeat,
            RepeatW = RenderingDevice.SamplerRepeatMode.Repeat
        };
        _repeatLinearSamplerRid = rd.SamplerCreate(repeatLinearState);

        var skyViewState = new RDSamplerState
        {
            MinFilter = RenderingDevice.SamplerFilter.Linear,
            MagFilter = RenderingDevice.SamplerFilter.Linear,
            RepeatU = RenderingDevice.SamplerRepeatMode.Repeat,
            RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatW = RenderingDevice.SamplerRepeatMode.ClampToEdge
        };
        _skyViewSamplerRid = rd.SamplerCreate(skyViewState);

        var flowFmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type3D,
            Format = RenderingDevice.DataFormat.R16G16B16A16Sfloat,
            Width = FlowDimX,
            Height = FlowDimY,
            Depth = FlowDimZ,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.StorageBit
        };
        byte[] zero3d = new byte[FlowDimX * FlowDimY * FlowDimZ * 8];
        var initArr = new Godot.Collections.Array<byte[]> { zero3d };
        _flowTexRids[0] = rd.TextureCreate(flowFmt, new RDTextureView(), initArr);
        _flowTexRids[1] = rd.TextureCreate(flowFmt, new RDTextureView(), initArr);
        _flowReadIdx = 0;
        _flowTexRd.TextureRdRid = _flowTexRids[0];

        var b0Fmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = RenderingDevice.DataFormat.R16Sfloat,
            Width = SmolderMboit.ShadowMapResolution,
            Height = SmolderMboit.ShadowMapResolution,
            Depth = 1,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.StorageBit
        };
        byte[] zeroB0 = new byte[SmolderMboit.ShadowMapResolution * SmolderMboit.ShadowMapResolution * 2];
        _smokeB0Rid = rd.TextureCreate(b0Fmt, new RDTextureView(), new Godot.Collections.Array<byte[]> { zeroB0 });

        var momentsFmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = RenderingDevice.DataFormat.R16G16B16A16Sfloat,
            Width = SmolderMboit.ShadowMapResolution,
            Height = SmolderMboit.ShadowMapResolution,
            Depth = 1,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.StorageBit
        };
        byte[] zeroMoments = new byte[SmolderMboit.ShadowMapResolution * SmolderMboit.ShadowMapResolution * 8];
        _smokeMomentsRid = rd.TextureCreate(momentsFmt, new RDTextureView(), new Godot.Collections.Array<byte[]> { zeroMoments });

        // Nubis 3D cloud shape (128^3 RGBA8) and detail (32^3 RGBA8) baked once on GPU
        var shapeFmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type3D,
            Format = RenderingDevice.DataFormat.R8G8B8A8Unorm,
            Width = CloudShapeDim,
            Height = CloudShapeDim,
            Depth = CloudShapeDim,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.StorageBit
        };
        _cloudShapeTexRid = rd.TextureCreate(shapeFmt, new RDTextureView());

        var detailFmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type3D,
            Format = RenderingDevice.DataFormat.R8G8B8A8Unorm,
            Width = CloudDetailDim,
            Height = CloudDetailDim,
            Depth = CloudDetailDim,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.StorageBit
        };
        _cloudDetailTexRid = rd.TextureCreate(detailFmt, new RDTextureView());

        var weatherFmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = RenderingDevice.DataFormat.R8G8B8A8Unorm,
            Width = CloudWeatherDim,
            Height = CloudWeatherDim,
            Depth = 1,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.StorageBit
        };
        _cloudWeatherTexRid = rd.TextureCreate(weatherFmt, new RDTextureView());

        // Fallback 4x4 SkyView texture until AtmosphereSystem supplies baked SkyViewImage
        var fallbackSky = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = RenderingDevice.DataFormat.R16G16B16A16Sfloat,
            Width = 4,
            Height = 4,
            Depth = 1,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.CanUpdateBit
        };
        byte[] defaultSkyBytes = BuildFallbackSkyViewBytes(4, 4);
        _skyViewTexRid = rd.TextureCreate(fallbackSky, new RDTextureView(), new Godot.Collections.Array<byte[]> { defaultSkyBytes });
        _skyViewSize = new Vector2I(4, 4);

        // Bake 3D Perlin-Worley shape & Worley detail once on GPU
        BakeCloudNoiseTextures(rd);

        _frameUboRid = rd.UniformBufferCreate(FrameUboBytes, new byte[FrameUboBytes]);
        uint flashUboBytes = (uint)(VolumetricEmitterPool.MaxFlashLights * VolumetricEmitterPool.FlashLightStrideBytes);
        _flashLightUboRid = rd.UniformBufferCreate(flashUboBytes, new byte[flashUboBytes]);
        _emitterSsboRid = rd.StorageBufferCreate(
            (uint)(VolumetricEmitterPool.MaxEmitters * VolumetricEmitterPool.EmitterStrideBytes),
            new byte[VolumetricEmitterPool.MaxEmitters * VolumetricEmitterPool.EmitterStrideBytes]);
        _impulseSsboRid = rd.StorageBufferCreate(
            (uint)(VolumetricEmitterPool.MaxFlowImpulses * VolumetricEmitterPool.ImpulseStrideBytes),
            new byte[VolumetricEmitterPool.MaxFlowImpulses * VolumetricEmitterPool.ImpulseStrideBytes]);
        _vortexSsboRid = rd.StorageBufferCreate(
            (uint)(VolumetricEmitterPool.MaxVortexBrushes * VolumetricEmitterPool.VortexStrideBytes),
            new byte[VolumetricEmitterPool.MaxVortexBrushes * VolumetricEmitterPool.VortexStrideBytes]);

        _rdInitialized = true;
        return true;
    }

    private void BakeCloudNoiseTextures(RenderingDevice rd)
    {
        long bakeList = rd.ComputeListBegin();

        // Mode 0: 128^3 shape
        var uShape = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 0 };
        uShape.AddId(_cloudShapeTexRid);
        Rid shapeSet = UniformSetCacheRD.GetCache(_bakeShaderRid, 0, new Godot.Collections.Array<RDUniform> { uShape });
        WriteBakePush(0u, (uint)CloudShapeDim);
        rd.ComputeListBindComputePipeline(bakeList, _bakePipeRid);
        rd.ComputeListBindUniformSet(bakeList, shapeSet, 0);
        rd.ComputeListSetPushConstant(bakeList, _bakePushBytes, 16);
        rd.ComputeListDispatch(bakeList, CloudShapeDim / 8, CloudShapeDim / 8, CloudShapeDim / 8);

        // Mode 1: 32^3 detail
        rd.ComputeListAddBarrier(bakeList);
        var uDetail = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 0 };
        uDetail.AddId(_cloudDetailTexRid);
        Rid detailSet = UniformSetCacheRD.GetCache(_bakeShaderRid, 0, new Godot.Collections.Array<RDUniform> { uDetail });
        WriteBakePush(1u, (uint)CloudDetailDim);
        rd.ComputeListBindComputePipeline(bakeList, _bakePipeRid);
        rd.ComputeListBindUniformSet(bakeList, detailSet, 0);
        rd.ComputeListSetPushConstant(bakeList, _bakePushBytes, 16);
        rd.ComputeListDispatch(bakeList, CloudDetailDim / 8, CloudDetailDim / 8, CloudDetailDim / 8);

        rd.ComputeListEnd();
    }

    private void WriteBakePush(uint mode, uint dim)
    {
        BitConverter.TryWriteBytes(_bakePushBytes.AsSpan(0, 4), mode);
        BitConverter.TryWriteBytes(_bakePushBytes.AsSpan(4, 4), dim);
        BitConverter.TryWriteBytes(_bakePushBytes.AsSpan(8, 4), 0u);
        BitConverter.TryWriteBytes(_bakePushBytes.AsSpan(12, 4), 0u);
    }

    private static byte[] BuildFallbackSkyViewBytes(int w, int h)
    {
        byte[] bytes = new byte[w * h * 8];
        for (int y = 0; y < h; y++)
        {
            float t = (float)y / Math.Max(1, h - 1);
            float r = Mathf.Lerp(0.55f, 0.16f, t);
            float g = Mathf.Lerp(0.68f, 0.34f, t);
            float b = Mathf.Lerp(0.84f, 0.68f, t);
            for (int x = 0; x < w; x++)
            {
                int off = (y * w + x) * 8;
                BitConverter.TryWriteBytes(bytes.AsSpan(off, 2), (Half)r);
                BitConverter.TryWriteBytes(bytes.AsSpan(off + 2, 2), (Half)g);
                BitConverter.TryWriteBytes(bytes.AsSpan(off + 4, 2), (Half)b);
                BitConverter.TryWriteBytes(bytes.AsSpan(off + 6, 2), (Half)1f);
            }
        }
        return bytes;
    }

    private void EnsureSkyViewTexture(RenderingDevice rd, Vector2I size, byte[] rgba16fBytes)
    {
        if (!_skyViewTexRid.IsValid || _skyViewSize != size)
        {
            FreeIfValid(rd, ref _skyViewTexRid);
            var fmt = new RDTextureFormat
            {
                TextureType = RenderingDevice.TextureType.Type2D,
                Format = RenderingDevice.DataFormat.R16G16B16A16Sfloat,
                Width = (uint)size.X,
                Height = (uint)size.Y,
                Depth = 1,
                Mipmaps = 1,
                ArrayLayers = 1,
                Samples = RenderingDevice.TextureSamples.Samples1,
                UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.CanUpdateBit
            };
            _skyViewTexRid = rd.TextureCreate(fmt, new RDTextureView(), new Godot.Collections.Array<byte[]> { rgba16fBytes });
            _skyViewSize = size;
            return;
        }
        rd.TextureUpdate(_skyViewTexRid, 0, rgba16fBytes);
    }

    private static bool TryCompileCompute(
        RenderingDevice rd,
        string resPath,
        string debugName,
        out Rid shaderRid,
        out Rid pipeRid)
    {
        shaderRid = new Rid();
        pipeRid = new Rid();

        string source = ComputeShaderLoader.LoadGlslSource(resPath);
        if (string.IsNullOrWhiteSpace(source))
        {
            GD.PrintErr($"VolumetricCompositorEffect: missing compute shader '{resPath}'");
            return false;
        }

        using var rdSrc = new RDShaderSource
        {
            Language = RenderingDevice.ShaderLanguage.Glsl,
            SourceCompute = source
        };
        using RDShaderSpirV spirv = rd.ShaderCompileSpirVFromSource(rdSrc, allowCache: true);
        string err = spirv.CompileErrorCompute;
        if (!string.IsNullOrEmpty(err))
        {
            GD.PrintErr($"VolumetricCompositorEffect: SPIR-V compile error in '{resPath}': {err}");
            return false;
        }

        shaderRid = rd.ShaderCreateFromSpirV(spirv, debugName);
        if (!shaderRid.IsValid)
        {
            GD.PrintErr($"VolumetricCompositorEffect: ShaderCreateFromSpirV failed for '{resPath}'");
            return false;
        }
        pipeRid = rd.ComputePipelineCreate(shaderRid);
        if (!pipeRid.IsValid)
        {
            GD.PrintErr($"VolumetricCompositorEffect: ComputePipelineCreate failed for '{resPath}'");
            return false;
        }
        return true;
    }

    private bool EnsureHalfResAndTileBuffers(RenderingDevice rd, Vector2I halfSize, int totalTiles)
    {
        bool recreated = false;
        if (!_halfVolRid.IsValid || _halfVolSize != halfSize)
        {
            FreeIfValid(rd, ref _halfVolRid);
            FreeIfValid(rd, ref _halfVolDepthRid);
            FreeIfValid(rd, ref _volHistTexRids[0]);
            FreeIfValid(rd, ref _volHistTexRids[1]);
            FreeIfValid(rd, ref _volHistDepthRids[0]);
            FreeIfValid(rd, ref _volHistDepthRids[1]);

            var fmt = new RDTextureFormat
            {
                TextureType = RenderingDevice.TextureType.Type2D,
                Format = RenderingDevice.DataFormat.R16G16B16A16Sfloat,
                Width = (uint)halfSize.X,
                Height = (uint)halfSize.Y,
                Depth = 1,
                Mipmaps = 1,
                ArrayLayers = 1,
                Samples = RenderingDevice.TextureSamples.Samples1,
                UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.StorageBit
            };
            byte[] zeroCol = new byte[halfSize.X * halfSize.Y * 8];
            var colInit = new Godot.Collections.Array<byte[]> { zeroCol };
            _halfVolRid = rd.TextureCreate(fmt, new RDTextureView());
            _volHistTexRids[0] = rd.TextureCreate(fmt, new RDTextureView(), colInit);
            _volHistTexRids[1] = rd.TextureCreate(fmt, new RDTextureView(), colInit);

            var dFmt = new RDTextureFormat
            {
                TextureType = RenderingDevice.TextureType.Type2D,
                Format = RenderingDevice.DataFormat.R16Sfloat,
                Width = (uint)halfSize.X,
                Height = (uint)halfSize.Y,
                Depth = 1,
                Mipmaps = 1,
                ArrayLayers = 1,
                Samples = RenderingDevice.TextureSamples.Samples1,
                UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.StorageBit
            };
            byte[] zeroDepth = new byte[halfSize.X * halfSize.Y * 2];
            var depthInit = new Godot.Collections.Array<byte[]> { zeroDepth };
            _halfVolDepthRid = rd.TextureCreate(dFmt, new RDTextureView());
            _volHistDepthRids[0] = rd.TextureCreate(dFmt, new RDTextureView(), depthInit);
            _volHistDepthRids[1] = rd.TextureCreate(dFmt, new RDTextureView(), depthInit);
            _halfVolSize = halfSize;
            recreated = true;
        }

        if (!_tileSsboRid.IsValid || _tileSsboCapacityTiles < totalTiles)
        {
            FreeIfValid(rd, ref _tileSsboRid);
            _tileSsboCapacityTiles = Math.Max(totalTiles, 2048);
            uint sizeBytes = (uint)(_tileSsboCapacityTiles * TileStrideBytes);
            _tileSsboRid = rd.StorageBufferCreate(sizeBytes, new byte[sizeBytes]);
        }
        return recreated;
    }

    private bool EnsureCloudAndGodrayBuffers(
        RenderingDevice rd,
        Vector2I cloudSize,
        Vector2I quarterSize,
        Vector2I godraySize)
    {
        bool recreated = false;
        if (!_cloudQuarterTexRid.IsValid || _cloudQuarterSize != quarterSize)
        {
            FreeIfValid(rd, ref _cloudQuarterTexRid);
            FreeIfValid(rd, ref _cloudQuarterDepthTexRid);

            var qColFmt = new RDTextureFormat
            {
                TextureType = RenderingDevice.TextureType.Type2D,
                Format = RenderingDevice.DataFormat.R16G16B16A16Sfloat,
                Width = (uint)quarterSize.X,
                Height = (uint)quarterSize.Y,
                Depth = 1,
                Mipmaps = 1,
                ArrayLayers = 1,
                Samples = RenderingDevice.TextureSamples.Samples1,
                UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.StorageBit
            };
            _cloudQuarterTexRid = rd.TextureCreate(qColFmt, new RDTextureView());

            var qDepthFmt = new RDTextureFormat
            {
                TextureType = RenderingDevice.TextureType.Type2D,
                Format = RenderingDevice.DataFormat.R16Sfloat,
                Width = (uint)quarterSize.X,
                Height = (uint)quarterSize.Y,
                Depth = 1,
                Mipmaps = 1,
                ArrayLayers = 1,
                Samples = RenderingDevice.TextureSamples.Samples1,
                UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.StorageBit
            };
            _cloudQuarterDepthTexRid = rd.TextureCreate(qDepthFmt, new RDTextureView());
            _cloudQuarterSize = quarterSize;
            recreated = true;
        }

        if (!_cloudHistTexRids[0].IsValid || _cloudSize != cloudSize)
        {
            FreeIfValid(rd, ref _cloudHistTexRids[0]);
            FreeIfValid(rd, ref _cloudHistTexRids[1]);
            FreeIfValid(rd, ref _cloudHistDepthTexRids[0]);
            FreeIfValid(rd, ref _cloudHistDepthTexRids[1]);

            var hColFmt = new RDTextureFormat
            {
                TextureType = RenderingDevice.TextureType.Type2D,
                Format = RenderingDevice.DataFormat.R16G16B16A16Sfloat,
                Width = (uint)cloudSize.X,
                Height = (uint)cloudSize.Y,
                Depth = 1,
                Mipmaps = 1,
                ArrayLayers = 1,
                Samples = RenderingDevice.TextureSamples.Samples1,
                UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.StorageBit
            };
            byte[] zeroCol = new byte[cloudSize.X * cloudSize.Y * 8];
            var colInit = new Godot.Collections.Array<byte[]> { zeroCol };
            _cloudHistTexRids[0] = rd.TextureCreate(hColFmt, new RDTextureView(), colInit);
            _cloudHistTexRids[1] = rd.TextureCreate(hColFmt, new RDTextureView(), colInit);

            var hDepthFmt = new RDTextureFormat
            {
                TextureType = RenderingDevice.TextureType.Type2D,
                Format = RenderingDevice.DataFormat.R16Sfloat,
                Width = (uint)cloudSize.X,
                Height = (uint)cloudSize.Y,
                Depth = 1,
                Mipmaps = 1,
                ArrayLayers = 1,
                Samples = RenderingDevice.TextureSamples.Samples1,
                UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.StorageBit
            };
            byte[] zeroDepth = new byte[cloudSize.X * cloudSize.Y * 2];
            var depthInit = new Godot.Collections.Array<byte[]> { zeroDepth };
            _cloudHistDepthTexRids[0] = rd.TextureCreate(hDepthFmt, new RDTextureView(), depthInit);
            _cloudHistDepthTexRids[1] = rd.TextureCreate(hDepthFmt, new RDTextureView(), depthInit);
            _cloudSize = cloudSize;
            _cloudHistReadIdx = 0;
            recreated = true;
        }

        if (!_godrayTexRid.IsValid || _godraySize != godraySize)
        {
            FreeIfValid(rd, ref _godrayTexRid);
            var grFmt = new RDTextureFormat
            {
                TextureType = RenderingDevice.TextureType.Type2D,
                Format = RenderingDevice.DataFormat.R16G16B16A16Sfloat,
                Width = (uint)godraySize.X,
                Height = (uint)godraySize.Y,
                Depth = 1,
                Mipmaps = 1,
                ArrayLayers = 1,
                Samples = RenderingDevice.TextureSamples.Samples1,
                UsageBits = RenderingDevice.TextureUsageBits.SamplingBit
                          | RenderingDevice.TextureUsageBits.StorageBit
                          | RenderingDevice.TextureUsageBits.CanCopyToBit
                          | RenderingDevice.TextureUsageBits.CanCopyFromBit
            };
            byte[] zeroGr = new byte[godraySize.X * godraySize.Y * 8];
            _godrayTexRid = rd.TextureCreate(grFmt, new RDTextureView(), new Godot.Collections.Array<byte[]> { zeroGr });
            _godraySize = godraySize;
            _godrayTexDirty = false;
        }

        return recreated;
    }

    private Rid GetPass0UniformSet(Rid prevFlowRid, Rid nextFlowRid)
    {
        var u0 = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 0 };
        u0.AddId(_frameUboRid);
        var u1 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 1 };
        u1.AddId(_impulseSsboRid);
        var u2 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 2 };
        u2.AddId(_linearSamplerRid);
        u2.AddId(prevFlowRid);
        var u3 = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 3 };
        u3.AddId(nextFlowRid);
        var u4 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 4 };
        u4.AddId(_vortexSsboRid);
        return UniformSetCacheRD.GetCache(_flowShaderRid, 0, new Godot.Collections.Array<RDUniform> { u0, u1, u2, u3, u4 });
    }

    private Rid GetPass0bUniformSet()
    {
        var u0 = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 0 };
        u0.AddId(_frameUboRid);
        var u1 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 1 };
        u1.AddId(_emitterSsboRid);
        var u2 = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 2 };
        u2.AddId(_smokeB0Rid);
        var u3 = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 3 };
        u3.AddId(_smokeMomentsRid);
        return UniformSetCacheRD.GetCache(_mboitShaderRid, 0, new Godot.Collections.Array<RDUniform> { u0, u1, u2, u3 });
    }

    private Rid GetPass1UniformSet(Rid depthLayer)
    {
        var u0 = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 0 };
        u0.AddId(_frameUboRid);
        var u1 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 1 };
        u1.AddId(_emitterSsboRid);
        var u2 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 2 };
        u2.AddId(_tileSsboRid);
        var u3 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 3 };
        u3.AddId(_nearestSamplerRid);
        u3.AddId(depthLayer);
        return UniformSetCacheRD.GetCache(_cullShaderRid, 0, new Godot.Collections.Array<RDUniform> { u0, u1, u2, u3 });
    }

    private Rid GetPass2UniformSet(Rid depthLayer, Rid flowTexRid)
    {
        var u0 = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 0 };
        u0.AddId(_frameUboRid);
        var u1 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 1 };
        u1.AddId(_emitterSsboRid);
        var u2 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 2 };
        u2.AddId(_tileSsboRid);
        var u3 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 3 };
        u3.AddId(_nearestSamplerRid);
        u3.AddId(depthLayer);
        var u4 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 4 };
        u4.AddId(_linearSamplerRid);
        u4.AddId(flowTexRid);
        var u5 = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 5 };
        u5.AddId(_halfVolRid);
        var u6 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 6 };
        u6.AddId(_vortexSsboRid);
        var u7 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 7 };
        u7.AddId(_linearSamplerRid);
        u7.AddId(_smokeB0Rid);
        var u8 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 8 };
        u8.AddId(_linearSamplerRid);
        u8.AddId(_smokeMomentsRid);
        var u9 = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 9 };
        u9.AddId(_halfVolDepthRid);
        var u10 = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 10 };
        u10.AddId(_flashLightUboRid);
        return UniformSetCacheRD.GetCache(_marchShaderRid, 0, new Godot.Collections.Array<RDUniform> { u0, u1, u2, u3, u4, u5, u6, u7, u8, u9, u10 });
    }

    private Rid GetPass2bUniformSet(
        Rid depthLayer,
        Rid histReadTex,
        Rid histReadDepth,
        Rid histWriteTex,
        Rid histWriteDepth)
    {
        var u0 = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 0 };
        u0.AddId(_frameUboRid);
        var u1 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 1 };
        u1.AddId(_nearestSamplerRid);
        u1.AddId(_halfVolRid);
        var u2 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 2 };
        u2.AddId(_nearestSamplerRid);
        u2.AddId(_halfVolDepthRid);
        var u3 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 3 };
        u3.AddId(_linearSamplerRid);
        u3.AddId(histReadTex);
        var u4 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 4 };
        u4.AddId(_nearestSamplerRid);
        u4.AddId(histReadDepth);
        var u5 = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 5 };
        u5.AddId(histWriteTex);
        var u6 = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 6 };
        u6.AddId(histWriteDepth);
        var u7 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 7 };
        u7.AddId(_nearestSamplerRid);
        u7.AddId(depthLayer);
        return UniformSetCacheRD.GetCache(_volReprojShaderRid, 0, new Godot.Collections.Array<RDUniform> { u0, u1, u2, u3, u4, u5, u6, u7 });
    }

    private Rid GetPassC0UniformSet()
    {
        var u0 = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 0 };
        u0.AddId(_frameUboRid);
        var u1 = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 1 };
        u1.AddId(_cloudWeatherTexRid);
        return UniformSetCacheRD.GetCache(_weatherShaderRid, 0, new Godot.Collections.Array<RDUniform> { u0, u1 });
    }

    private Rid GetPassC1UniformSet(Rid depthLayer)
    {
        var u0 = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 0 };
        u0.AddId(_frameUboRid);
        var u1 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 1 };
        u1.AddId(_nearestSamplerRid);
        u1.AddId(depthLayer);
        var u2 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 2 };
        u2.AddId(_repeatLinearSamplerRid);
        u2.AddId(_cloudShapeTexRid);
        var u3 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 3 };
        u3.AddId(_repeatLinearSamplerRid);
        u3.AddId(_cloudDetailTexRid);
        var u4 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 4 };
        u4.AddId(_repeatLinearSamplerRid);
        u4.AddId(_cloudWeatherTexRid);
        var u5 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 5 };
        u5.AddId(_skyViewSamplerRid);
        u5.AddId(_skyViewTexRid);
        var u6 = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 6 };
        u6.AddId(_cloudQuarterTexRid);
        var u7 = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 7 };
        u7.AddId(_cloudQuarterDepthTexRid);
        return UniformSetCacheRD.GetCache(_cloudMarchShaderRid, 0, new Godot.Collections.Array<RDUniform> { u0, u1, u2, u3, u4, u5, u6, u7 });
    }

    private Rid GetPassC2UniformSet(
        Rid depthLayer,
        Rid histReadTex,
        Rid histReadDepth,
        Rid histWriteTex,
        Rid histWriteDepth)
    {
        var u0 = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 0 };
        u0.AddId(_frameUboRid);
        var u1 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 1 };
        u1.AddId(_nearestSamplerRid);
        u1.AddId(depthLayer);
        var u2 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 2 };
        u2.AddId(_nearestSamplerRid);
        u2.AddId(_cloudQuarterTexRid);
        var u3 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 3 };
        u3.AddId(_nearestSamplerRid);
        u3.AddId(_cloudQuarterDepthTexRid);
        var u4 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 4 };
        u4.AddId(_linearSamplerRid);
        u4.AddId(histReadTex);
        var u5 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 5 };
        u5.AddId(_nearestSamplerRid);
        u5.AddId(histReadDepth);
        var u6 = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 6 };
        u6.AddId(histWriteTex);
        var u7 = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 7 };
        u7.AddId(histWriteDepth);
        return UniformSetCacheRD.GetCache(_cloudReprojShaderRid, 0, new Godot.Collections.Array<RDUniform> { u0, u1, u2, u3, u4, u5, u6, u7 });
    }

    private Rid GetPassC3UniformSet(Rid depthLayer)
    {
        var u0 = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 0 };
        u0.AddId(_frameUboRid);
        var u1 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 1 };
        u1.AddId(_nearestSamplerRid);
        u1.AddId(depthLayer);
        var u2 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 2 };
        u2.AddId(_repeatLinearSamplerRid);
        u2.AddId(_cloudWeatherTexRid);
        var u3 = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 3 };
        u3.AddId(_godrayTexRid);
        return UniformSetCacheRD.GetCache(_godrayShaderRid, 0, new Godot.Collections.Array<RDUniform> { u0, u1, u2, u3 });
    }

    private Rid GetPass3UniformSet(Rid depthLayer, Rid colorLayer, Rid activeVolRid, Rid cloudHistRid, Rid cloudHistDepthRid)
    {
        var u0 = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 0 };
        u0.AddId(_frameUboRid);
        var u1 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 1 };
        u1.AddId(_nearestSamplerRid);
        u1.AddId(depthLayer);
        var u2 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 2 };
        u2.AddId(_linearSamplerRid);
        u2.AddId(activeVolRid);
        var u3 = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 3 };
        u3.AddId(colorLayer);
        var u4 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 4 };
        u4.AddId(_tileSsboRid);
        var u5 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 5 };
        u5.AddId(_linearSamplerRid);
        u5.AddId(_smokeB0Rid);
        var u6 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 6 };
        u6.AddId(_linearSamplerRid);
        u6.AddId(_smokeMomentsRid);
        var u7 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 7 };
        u7.AddId(_linearSamplerRid);
        u7.AddId(cloudHistRid);
        var u8 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 8 };
        u8.AddId(_nearestSamplerRid);
        u8.AddId(cloudHistDepthRid);
        var u9 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 9 };
        u9.AddId(_repeatLinearSamplerRid);
        u9.AddId(_cloudWeatherTexRid);
        var u10 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 10 };
        u10.AddId(_linearSamplerRid);
        u10.AddId(_godrayTexRid);
        var u11 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 11 };
        u11.AddId(_skyViewSamplerRid);
        u11.AddId(_skyViewTexRid);
        return UniformSetCacheRD.GetCache(_compShaderRid, 0, new Godot.Collections.Array<RDUniform> { u0, u1, u2, u3, u4, u5, u6, u7, u8, u9, u10, u11 });
    }

    public void DisposeRdResources()
    {
        _rdInitialized = false;
        Enabled = false;
        if (_flowTexRd is not null && GodotObject.IsInstanceValid(_flowTexRd))
        {
            _flowTexRd.TextureRdRid = new Rid();
        }

        RenderingDevice? rd;
        List<Rid> rids;
        lock (_rdDisposeLock)
        {
            if (!TryDrainRdRidsLocked(out rd, out rids))
            {
                return;
            }
        }
        FreeDrainedRidsOnRenderThread(rd!, rids);
    }

    public override void _Notification(int what)
    {
        if (what != NotificationPredelete)
        {
            return;
        }
        _rdInitialized = false;
        Enabled = false;
        if (_flowTexRd is not null && GodotObject.IsInstanceValid(_flowTexRd))
        {
            _flowTexRd.TextureRdRid = new Rid();
        }
        ScheduleDisposeCapturedRids();
    }

    protected override void Dispose(bool disposing)
    {
        _rdInitialized = false;
        if (disposing && _flowTexRd is not null && GodotObject.IsInstanceValid(_flowTexRd))
        {
            _flowTexRd.TextureRdRid = new Rid();
        }
        ScheduleDisposeCapturedRids();
        base.Dispose(disposing);
    }

    private void ScheduleDisposeCapturedRids()
    {
        RenderingDevice? rd;
        List<Rid> rids;
        lock (_rdDisposeLock)
        {
            if (!TryDrainRdRidsLocked(out rd, out rids))
            {
                return;
            }
        }

        if (RenderingServer.Singleton is null)
        {
            return;
        }

        RenderingServer.CallOnRenderThread(Callable.From(() => FreeDrainedRidsOnRenderThread(rd!, rids)));
    }

    private bool TryDrainRdRidsLocked(out RenderingDevice? rd, out List<Rid> rids)
    {
        rd = _rd;
        if (rd is null)
        {
            rids = new List<Rid>(0);
            return false;
        }

        rids = new List<Rid>(42)
        {
            _flowTexRids[0], _flowTexRids[1],
            _smokeB0Rid, _smokeMomentsRid,
            _halfVolRid, _halfVolDepthRid,
            _volHistTexRids[0], _volHistTexRids[1],
            _volHistDepthRids[0], _volHistDepthRids[1],
            _cloudShapeTexRid, _cloudDetailTexRid, _cloudWeatherTexRid, _skyViewTexRid,
            _cloudQuarterTexRid, _cloudQuarterDepthTexRid,
            _cloudHistTexRids[0], _cloudHistTexRids[1],
            _cloudHistDepthTexRids[0], _cloudHistDepthTexRids[1],
            _godrayTexRid,
            _frameUboRid, _flashLightUboRid, _emitterSsboRid, _impulseSsboRid, _vortexSsboRid, _tileSsboRid,
            _nearestSamplerRid, _linearSamplerRid, _repeatLinearSamplerRid, _skyViewSamplerRid,
            _flowShaderRid, _mboitShaderRid, _cullShaderRid, _marchShaderRid, _volReprojShaderRid, _compShaderRid,
            _bakeShaderRid, _weatherShaderRid, _cloudMarchShaderRid, _cloudReprojShaderRid, _godrayShaderRid
        };

        _flowTexRids[0] = new Rid();
        _flowTexRids[1] = new Rid();
        _smokeB0Rid = new Rid();
        _smokeMomentsRid = new Rid();
        _halfVolRid = new Rid();
        _halfVolDepthRid = new Rid();
        _volHistTexRids[0] = new Rid();
        _volHistTexRids[1] = new Rid();
        _volHistDepthRids[0] = new Rid();
        _volHistDepthRids[1] = new Rid();
        _cloudShapeTexRid = new Rid();
        _cloudDetailTexRid = new Rid();
        _cloudWeatherTexRid = new Rid();
        _skyViewTexRid = new Rid();
        _cloudQuarterTexRid = new Rid();
        _cloudQuarterDepthTexRid = new Rid();
        _cloudHistTexRids[0] = new Rid();
        _cloudHistTexRids[1] = new Rid();
        _cloudHistDepthTexRids[0] = new Rid();
        _cloudHistDepthTexRids[1] = new Rid();
        _godrayTexRid = new Rid();
        _godrayTexDirty = false;
        _frameUboRid = new Rid();
        _flashLightUboRid = new Rid();
        _emitterSsboRid = new Rid();
        _impulseSsboRid = new Rid();
        _vortexSsboRid = new Rid();
        _tileSsboRid = new Rid();
        _nearestSamplerRid = new Rid();
        _linearSamplerRid = new Rid();
        _repeatLinearSamplerRid = new Rid();
        _skyViewSamplerRid = new Rid();
        _flowShaderRid = new Rid();
        _mboitShaderRid = new Rid();
        _cullShaderRid = new Rid();
        _marchShaderRid = new Rid();
        _volReprojShaderRid = new Rid();
        _compShaderRid = new Rid();
        _bakeShaderRid = new Rid();
        _weatherShaderRid = new Rid();
        _cloudMarchShaderRid = new Rid();
        _cloudReprojShaderRid = new Rid();
        _godrayShaderRid = new Rid();
        _flowPipeRid = new Rid();
        _mboitPipeRid = new Rid();
        _cullPipeRid = new Rid();
        _marchPipeRid = new Rid();
        _volReprojPipeRid = new Rid();
        _compPipeRid = new Rid();
        _bakePipeRid = new Rid();
        _weatherPipeRid = new Rid();
        _cloudMarchPipeRid = new Rid();
        _cloudReprojPipeRid = new Rid();
        _godrayPipeRid = new Rid();
        _rd = null;
        return true;
    }

    internal bool VerifyGodrayTexZeroOnRenderThread()
    {
        RenderingDevice? rd = _rd;
        if (rd is null || !_godrayTexRid.IsValid)
        {
            return !_godrayTexDirty;
        }

        byte[] data = rd.TextureGetData(_godrayTexRid, 0);
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] != 0)
            {
                return false;
            }
        }
        return true;
    }

    private static void FreeDrainedRidsOnRenderThread(RenderingDevice rd, List<Rid> rids)
    {
        for (int i = 0; i < rids.Count; i++)
        {
            Rid rid = rids[i];
            if (rid.IsValid)
            {
                rd.FreeRid(rid);
            }
        }
    }

    private static void FreeIfValid(RenderingDevice rd, ref Rid rid)
    {
        if (rid.IsValid)
        {
            rd.FreeRid(rid);
            rid = new Rid();
        }
    }

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / MathF.Max(1e-5f, edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static Projection BuildVulkanReverseZViewProj(Projection rawProj, Projection viewMat)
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

        return revProj * viewMat;
    }
}
