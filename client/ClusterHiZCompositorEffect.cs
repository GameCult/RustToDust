using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;

namespace RustToDust.Client;

/// <summary>
/// PostOpaque Forward+ Vulkan compositor effect (cut-vg3) placed at index 0 in
/// <see cref="AtmosphereSystem"/> (<c>[ClusterHiZEffect, GroundCoverEffect, ContactShadowsEffect, VolumetricEffect]</c>):
/// <list type="bullet">
/// <item>Pass 2a (<c>clod_hiz_downsample.glsl</c>): builds a full Reverse-Z conservative <c>min</c> Hi-Z pyramid
/// (with odd-edge extra taps for non-PoT viewports) from the opaque depth buffer.</item>
/// <item>Pass 2b (<c>clod_cull_phase2.glsl</c> + <c>clod_disocclusion_vert/frag.glsl</c>): re-tests Phase 1
/// candidate-occluded clusters against Frame N's Hi-Z and draws newly disoccluded clusters via
/// <c>DrawListDrawIndirect</c> directly into the PostOpaque color + depth targets.</item>
/// </list>
/// </summary>
public sealed partial class ClusterHiZCompositorEffect : CompositorEffect
{
    public const string HiZDownsampleShaderPath = "res://shaders/clod_hiz_downsample.glsl";
    public const string CullPhase2ShaderPath = "res://shaders/clod_cull_phase2.glsl";
    public const string DisoccVertShaderPath = "res://shaders/clod_disocclusion_vert.glsl";
    public const string DisoccFragShaderPath = "res://shaders/clod_disocclusion_frag.glsl";
    public const string RcgaDisoccVertShaderPath = "res://shaders/clod_rcga_disocc_vert.glsl";
    public const string RcgaDisoccFragShaderPath = "res://shaders/clod_rcga_disocc_frag.glsl";

    public const int MaxPhase2Instances = 8_192;
    public const int MaxRcgaPhase2Instances = 16_384;
    private const uint IndirectCommandStrideBytes = 20u;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct CullPhase2Ubo
    {
        public Vector4 Vp0, Vp1, Vp2, Vp3;
        public Vector4 CamPosAndNear;
        public uint MaxCandidateOccluded;
        public uint HiZWidth;
        public uint HiZHeight;
        public uint HiZMipCount;
        public uint MaxPhase2Instances;
        public uint ClusterCount;
        public uint PageCount;
        public uint Pad1;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct DisoccFrameUbo
    {
        public Vector4 Vp0, Vp1, Vp2, Vp3;
        public Vector4 CamPosTime;
        public Vector4 BoundsMin;
        public Vector4 BoundsSize;
        public Vector4 SunDirEnergy;
        public Vector4 SunColorHorizon;
        public Vector4 LiveAtmoParams;
        public Vector4 WeatherSurfaceParams;
        public Vector4 LayerMeans0;
        public Vector4 LayerMeans1;
        public Vector4 LayerMeans2;
        public Vector4 LayerMeans6;
        public Vector4 LayerWorldScales;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct RcgaDisoccFrameUbo
    {
        public Vector4 Vp0, Vp1, Vp2, Vp3;
        public Vector4 CamPosKitFade;
        public Vector4 BoundsMinHasTb;
        public Vector4 BoundsSizeHasBb;
        public Vector4 SunDirEnergy;
        public Vector4 SunColorHorizon;
        public Vector4 LiveAtmoParams;
    }

    private static readonly uint Phase2UboBytes = (uint)Marshal.SizeOf<CullPhase2Ubo>();
    private static readonly uint DisoccFrameUboBytes = (uint)Marshal.SizeOf<DisoccFrameUbo>();
    private static readonly uint RcgaDisoccFrameUboBytes = (uint)Marshal.SizeOf<RcgaDisoccFrameUbo>();

    public sealed class ClusterSceneBinding
    {
        public bool Active;
        public int ClusterCount;
        public int PageCount;
        public int MaxCandidateOccluded;
        public Vector3 BoundsMin;
        public Vector3 BoundsSize;
        public Rid ClusterDescSsboRd;
        public Rid CandidateOccludedSsboRd;
        public Rid PageAtlasTexRd;
        public Rid PageResidentSsboRd;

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
        public float ElapsedTime;
    }

    public sealed class RcgaSceneBinding
    {
        public bool Active;
        public int ClusterCount;
        public int PageCount;
        public int MaxCandidateOccluded;
        public Vector3 BoundsMin;
        public Vector3 BoundsSize;
        public Rid ClusterDescSsboRd;
        public Rid CandidateOccludedSsboRd;
        public Rid PageAtlasTexRd;
        public Rid PageResidentSsboRd;
        public Texture? TileBoundsTex;
        public bool HasTileBounds;
        public Texture? BldgBoundsTex;
        public bool HasBldgBounds;
        public Texture? CityDamageTex;
        public bool HasDamageTex;
        public float KitFadeStartM = 88f;
        public Texture? SkyViewTex;
        public Vector3 SunDir = new Vector3(0.45f, 0.55f, 0.70f).Normalized();
        public float SunEnergy = 2.5f;
        public Color SunColor = Colors.White;
        public float HorizonElevRad = -0.0124f;
        public float SkyExposure = 1.0f;
        public float NightFactor;
    }

    private sealed class ViewHiZEntry
    {
        public Rid TexRid;
        public readonly List<Rid> MipViews = new(12);
        public Vector2I Size;
        public int MipCount;
    }

    private struct ViewFramebufferEntry
    {
        public Rid FbRid;
        public Rid ColorRid;
        public Rid DepthRid;
    }

    private readonly object _bindingLock = new();
    private readonly object _prevHiZLock = new();
    private readonly object _rdDisposeLock = new();
    private readonly ClusterSceneBinding _binding = new();
    private readonly RcgaSceneBinding _rcgaBinding = new();
    private readonly bool _isHeadless;

    private RenderingDevice? _rd;
    private bool _rdInitialized;
    private bool _rdFailed;

    private Rid _hiZShaderRid;
    private Rid _hiZPipeRid;
    private Rid _cullPhase2ShaderRid;
    private Rid _cullPhase2PipeRid;
    private Rid _disoccShaderRid;
    private Rid _disoccPipeRid;
    private Rid _rcgaDisoccShaderRid;
    private Rid _rcgaDisoccPipeRid;
    private long _cachedFbFormat = RenderingDevice.InvalidFormatId;

    private Rid _phase2UboRid;
    private Rid _disoccFrameUboRid;
    private Rid _phase2CmdSsboRid;
    private Rid _phase2InstSsboRid;
    private Rid _rcgaPhase2UboRid;
    private Rid _rcgaDisoccFrameUboRid;
    private Rid _rcgaPhase2CmdSsboRid;
    private Rid _rcgaPhase2InstSsboRid;

    private Rid _nearestClampSamplerRid;
    private Rid _nearestMipClampSamplerRid;
    private Rid _linearClampSamplerRid;
    private Rid _pbrRepeatSamplerRid;

    private Rid _fallbackRgba8Rid;
    private Rid _fallbackRgba8SrgbRid;
    private Rid _fallbackArrSrgbRid;
    private Rid _fallbackArrDataRid;

    private readonly List<ViewHiZEntry> _hiZViews = new(4);
    private readonly List<ViewFramebufferEntry> _viewFramebuffers = new(4);
    private readonly byte[] _phase2UboBytes = new byte[Phase2UboBytes];
    private readonly byte[] _disoccUboBytes = new byte[DisoccFrameUboBytes];
    private readonly byte[] _rcgaPhase2UboBytes = new byte[Phase2UboBytes];
    private readonly byte[] _rcgaDisoccUboBytes = new byte[RcgaDisoccFrameUboBytes];
    private readonly byte[] _hiZPushBytes = new byte[32];
    private readonly byte[] _mode0PushBytes = new byte[16];
    private readonly byte[] _mode1PushBytes = new byte[16];
    private readonly byte[] _mode2PushBytes = new byte[16];

    private bool _hasPrevHiZ;
    private Rid _prevHiZTexRd;
    private Vector2I _prevHiZSize;
    private int _prevHiZMipCount;
    private Projection _prevViewProj = Projection.Identity;
    private Vector3 _prevCamPos;

    public bool HasPrevHiZ
    {
        get { lock (_prevHiZLock) return _hasPrevHiZ; }
    }

    public ClusterHiZCompositorEffect()
    {
        _isHeadless = string.Equals(DisplayServer.GetName(), "headless", StringComparison.OrdinalIgnoreCase);
        EffectCallbackType = EffectCallbackTypeEnum.PostOpaque;
        AccessResolvedColor = true;
        AccessResolvedDepth = true;
        Enabled = true;

        BitConverter.TryWriteBytes(_mode0PushBytes.AsSpan(0, 4), 0u);
        BitConverter.TryWriteBytes(_mode1PushBytes.AsSpan(0, 4), 1u);
        BitConverter.TryWriteBytes(_mode2PushBytes.AsSpan(0, 4), 2u);
    }

    public void UpdateClusterBinding(Action<ClusterSceneBinding> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        lock (_bindingLock)
        {
            update(_binding);
        }
    }

    public void UpdateRcgaBinding(Action<RcgaSceneBinding> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        lock (_bindingLock)
        {
            update(_rcgaBinding);
        }
    }

    public void SetCliffActive(bool active)
    {
        bool anyActive;
        lock (_bindingLock)
        {
            _binding.Active = active;
            anyActive = _binding.Active || _rcgaBinding.Active;
        }
        if (!anyActive)
        {
            ResetTemporalHistory();
        }
    }

    public void SetRcgaActive(bool active)
    {
        bool anyActive;
        lock (_bindingLock)
        {
            _rcgaBinding.Active = active;
            anyActive = _binding.Active || _rcgaBinding.Active;
        }
        if (!anyActive)
        {
            ResetTemporalHistory();
        }
    }

    public void ResetTemporalHistory()
    {
        lock (_prevHiZLock)
        {
            _hasPrevHiZ = false;
        }
    }

    public bool TryGetPrevHiZState(
        out Rid hiZTexRd,
        out Vector2I size,
        out int mipCount,
        out Projection prevViewProj,
        out Vector3 prevCamPos)
    {
        lock (_prevHiZLock)
        {
            if (!_hasPrevHiZ || !_prevHiZTexRd.IsValid || _prevHiZSize.X < 2 || _prevHiZSize.Y < 2 || _prevHiZMipCount < 1)
            {
                hiZTexRd = new Rid();
                size = Vector2I.Zero;
                mipCount = 0;
                prevViewProj = Projection.Identity;
                prevCamPos = Vector3.Zero;
                return false;
            }
            hiZTexRd = _prevHiZTexRd;
            size = _prevHiZSize;
            mipCount = _prevHiZMipCount;
            prevViewProj = _prevViewProj;
            prevCamPos = _prevCamPos;
            return true;
        }
    }

    public override void _RenderCallback(int effectCallbackType, RenderData renderData)
    {
        if (effectCallbackType != (int)EffectCallbackTypeEnum.PostOpaque || _rdFailed || !Enabled || _isHeadless)
        {
            return;
        }

        RenderingDevice? rd = RenderingServer.GetRenderingDevice();
        if (rd is null || renderData is null)
        {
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

        if (sceneBuffers.GetMsaa3D() != RenderingServer.ViewportMsaa.Disabled)
        {
            return;
        }

        Vector2I fullSize = sceneBuffers.GetInternalSize();
        if (fullSize.X < 2 || fullSize.Y < 2)
        {
            return;
        }

        ClusterSceneBinding snap;
        RcgaSceneBinding rcgaSnap;
        lock (_bindingLock)
        {
            bool cliffReady = _binding.Active && _binding.ClusterCount > 0;
            bool rcgaReady = _rcgaBinding.Active && _rcgaBinding.ClusterCount > 0;
            if (!cliffReady && !rcgaReady)
            {
                return;
            }
            snap = new ClusterSceneBinding
            {
                Active = cliffReady,
                ClusterCount = _binding.ClusterCount,
                PageCount = _binding.PageCount,
                MaxCandidateOccluded = _binding.MaxCandidateOccluded,
                BoundsMin = _binding.BoundsMin,
                BoundsSize = _binding.BoundsSize,
                ClusterDescSsboRd = _binding.ClusterDescSsboRd,
                CandidateOccludedSsboRd = _binding.CandidateOccludedSsboRd,
                PageAtlasTexRd = _binding.PageAtlasTexRd,
                PageResidentSsboRd = _binding.PageResidentSsboRd,
                PbrAssets = _binding.PbrAssets,
                SkyViewTex = _binding.SkyViewTex,
                SurfaceTex = _binding.SurfaceTex,
                BaseMaskTex = _binding.BaseMaskTex,
                SunDir = _binding.SunDir,
                SunEnergy = _binding.SunEnergy,
                SunColor = _binding.SunColor,
                HorizonElevRad = _binding.HorizonElevRad,
                SkyExposure = _binding.SkyExposure,
                NightFactor = _binding.NightFactor,
                WeatherSurface = _binding.WeatherSurface,
                MapSizeMeters = _binding.MapSizeMeters,
                ElapsedTime = _binding.ElapsedTime
            };
            rcgaSnap = new RcgaSceneBinding
            {
                Active = rcgaReady,
                ClusterCount = _rcgaBinding.ClusterCount,
                PageCount = _rcgaBinding.PageCount,
                MaxCandidateOccluded = _rcgaBinding.MaxCandidateOccluded,
                BoundsMin = _rcgaBinding.BoundsMin,
                BoundsSize = _rcgaBinding.BoundsSize,
                ClusterDescSsboRd = _rcgaBinding.ClusterDescSsboRd,
                CandidateOccludedSsboRd = _rcgaBinding.CandidateOccludedSsboRd,
                PageAtlasTexRd = _rcgaBinding.PageAtlasTexRd,
                PageResidentSsboRd = _rcgaBinding.PageResidentSsboRd,
                TileBoundsTex = _rcgaBinding.TileBoundsTex,
                HasTileBounds = _rcgaBinding.HasTileBounds,
                BldgBoundsTex = _rcgaBinding.BldgBoundsTex,
                HasBldgBounds = _rcgaBinding.HasBldgBounds,
                CityDamageTex = _rcgaBinding.CityDamageTex,
                HasDamageTex = _rcgaBinding.HasDamageTex,
                KitFadeStartM = _rcgaBinding.KitFadeStartM,
                SkyViewTex = _rcgaBinding.SkyViewTex ?? _binding.SkyViewTex,
                SunDir = _rcgaBinding.SunDir,
                SunEnergy = _rcgaBinding.SunEnergy,
                SunColor = _rcgaBinding.SunColor,
                HorizonElevRad = _rcgaBinding.HorizonElevRad,
                SkyExposure = _rcgaBinding.SkyExposure,
                NightFactor = _rcgaBinding.NightFactor
            };
        }

        if (!_rdInitialized)
        {
            if (!TryInitializeRd(rd))
            {
                _rdFailed = true;
                return;
            }
            _rdInitialized = true;
        }

        uint viewCount = Math.Max(1u, sceneBuffers.GetViewCount());
        Transform3D camTransform = sceneData.GetCamTransform();
        Transform3D viewXform = camTransform.AffineInverse();
        Vector3 camPos = camTransform.Origin;
        var viewProjMat = new Projection(viewXform);

        bool canRunCliffPhase2 = snap.Active
            && snap.ClusterDescSsboRd.IsValid
            && snap.CandidateOccludedSsboRd.IsValid
            && snap.PageResidentSsboRd.IsValid
            && snap.PageAtlasTexRd.IsValid
            && rd.TextureIsValid(snap.PageAtlasTexRd);

        bool canRunRcgaPhase2 = rcgaSnap.Active
            && rcgaSnap.ClusterDescSsboRd.IsValid
            && rcgaSnap.CandidateOccludedSsboRd.IsValid
            && rcgaSnap.PageResidentSsboRd.IsValid
            && rcgaSnap.PageAtlasTexRd.IsValid
            && rd.TextureIsValid(rcgaSnap.PageAtlasTexRd);

        for (uint v = 0; v < viewCount; v++)
        {
            Rid depthLayer = sceneBuffers.GetDepthLayer(v, false);
            Rid colorLayer = sceneBuffers.GetColorLayer(v, false);
            if (!depthLayer.IsValid || !colorLayer.IsValid)
            {
                continue;
            }

            ViewHiZEntry? hiZ = EnsureHiZPyramid(rd, (int)v, fullSize);
            if (hiZ is null || !hiZ.TexRid.IsValid)
            {
                continue;
            }

            // Pass 2a: Copy resolved opaque depth -> mip 0 and downsample conservative Reverse-Z min mips 1..M-1
            DispatchHiZPyramid(rd, depthLayer, hiZ);

            Projection rawProj = sceneData.GetViewProjection(v);
            Projection revProj = BuildVulkanReverseZProj(rawProj);
            Projection viewProj = revProj * viewProjMat;
            float zNear = MathF.Max(0.01f, rawProj.GetZNear());

            // Pass 2b: Re-test ValereCliffs Phase 1 occluded candidates against Frame N's Hi-Z and draw disoccluded clusters
            if (canRunCliffPhase2)
            {
                DispatchPhase2CullAndDraw(
                    rd,
                    (int)v,
                    colorLayer,
                    depthLayer,
                    hiZ,
                    viewProj,
                    camPos,
                    zNear,
                    snap);
            }

            // Pass 2c: Re-test CityRcga Phase 1 occluded candidates against Frame N's Hi-Z and draw disoccluded clusters
            if (canRunRcgaPhase2)
            {
                DispatchRcgaPhase2CullAndDraw(
                    rd,
                    (int)v,
                    colorLayer,
                    depthLayer,
                    hiZ,
                    viewProj,
                    camPos,
                    zNear,
                    rcgaSnap);
            }

            if (v == 0)
            {
                lock (_prevHiZLock)
                {
                    _prevHiZTexRd = hiZ.TexRid;
                    _prevHiZSize = hiZ.Size;
                    _prevHiZMipCount = hiZ.MipCount;
                    _prevViewProj = viewProj;
                    _prevCamPos = camPos;
                    _hasPrevHiZ = true;
                }
            }
        }
    }

    private void DispatchHiZPyramid(RenderingDevice rd, Rid srcDepthLayer, ViewHiZEntry hiZ)
    {
        long cl = rd.ComputeListBegin();
        rd.ComputeListBindComputePipeline(cl, _hiZPipeRid);

        // Mip 0: copy opaque depth layer -> mip 0
        {
            Rid uSet = GetHiZUniformSet(srcDepthLayer, hiZ.MipViews[0]);
            rd.ComputeListBindUniformSet(cl, uSet, 0);
            WriteHiZPushConstants(hiZ.Size.X, hiZ.Size.Y, hiZ.Size.X, hiZ.Size.Y, isCopyMip0: 1);
            rd.ComputeListSetPushConstant(cl, _hiZPushBytes, (uint)_hiZPushBytes.Length);
            rd.ComputeListDispatch(cl, (uint)((hiZ.Size.X + 7) / 8), (uint)((hiZ.Size.Y + 7) / 8), 1u);
        }

        // Mips 1..M-1: conservative Reverse-Z min downsample with odd-edge extra taps
        int srcW = hiZ.Size.X;
        int srcH = hiZ.Size.Y;
        for (int m = 1; m < hiZ.MipCount; m++)
        {
            int dstW = Math.Max(1, srcW >> 1);
            int dstH = Math.Max(1, srcH >> 1);
            rd.ComputeListAddBarrier(cl);
            Rid uSet = GetHiZUniformSet(hiZ.MipViews[m - 1], hiZ.MipViews[m]);
            rd.ComputeListBindUniformSet(cl, uSet, 0);
            WriteHiZPushConstants(srcW, srcH, dstW, dstH, isCopyMip0: 0);
            rd.ComputeListSetPushConstant(cl, _hiZPushBytes, (uint)_hiZPushBytes.Length);
            rd.ComputeListDispatch(cl, (uint)((dstW + 7) / 8), (uint)((dstH + 7) / 8), 1u);
            srcW = dstW;
            srcH = dstH;
        }

        rd.ComputeListEnd();
    }

    private void DispatchPhase2CullAndDraw(
        RenderingDevice rd,
        int viewIndex,
        Rid colorLayer,
        Rid depthLayer,
        ViewHiZEntry hiZ,
        Projection viewProj,
        Vector3 camPos,
        float zNear,
        ClusterSceneBinding snap)
    {
        var p2Ubo = new CullPhase2Ubo
        {
            Vp0 = viewProj.X,
            Vp1 = viewProj.Y,
            Vp2 = viewProj.Z,
            Vp3 = viewProj.W,
            CamPosAndNear = new Vector4(camPos.X, camPos.Y, camPos.Z, zNear),
            MaxCandidateOccluded = (uint)Math.Max(1, snap.MaxCandidateOccluded),
            HiZWidth = (uint)hiZ.Size.X,
            HiZHeight = (uint)hiZ.Size.Y,
            HiZMipCount = (uint)hiZ.MipCount,
            MaxPhase2Instances = MaxPhase2Instances,
            ClusterCount = (uint)snap.ClusterCount,
            PageCount = (uint)Math.Max(1, snap.PageCount)
        };
        WriteStructToBytes(in p2Ubo, _phase2UboBytes);
        rd.BufferUpdate(_phase2UboRid, 0u, Phase2UboBytes, _phase2UboBytes);

        // Compute pass: reset phase2Cmd, re-test candidate occluded clusters against Frame N Hi-Z, then clamp phase2Cmd[1]
        Rid cullSet = GetPhase2CullUniformSet(snap.ClusterDescSsboRd, snap.CandidateOccludedSsboRd, hiZ.TexRid, snap.PageResidentSsboRd);
        uint candGroups = (uint)((Math.Min(snap.ClusterCount, Math.Max(1, snap.MaxCandidateOccluded)) + 63) / 64);

        long cl = rd.ComputeListBegin();
        rd.ComputeListBindComputePipeline(cl, _cullPhase2PipeRid);
        rd.ComputeListBindUniformSet(cl, cullSet, 0);
        rd.ComputeListSetPushConstant(cl, _mode0PushBytes, (uint)_mode0PushBytes.Length);
        rd.ComputeListDispatch(cl, 1u, 1u, 1u);

        rd.ComputeListAddBarrier(cl);
        rd.ComputeListSetPushConstant(cl, _mode1PushBytes, (uint)_mode1PushBytes.Length);
        rd.ComputeListDispatch(cl, Math.Max(1u, candGroups), 1u, 1u);

        rd.ComputeListAddBarrier(cl);
        rd.ComputeListSetPushConstant(cl, _mode2PushBytes, (uint)_mode2PushBytes.Length);
        rd.ComputeListDispatch(cl, 1u, 1u, 1u);
        rd.ComputeListEnd();

        // Graphics pass: DrawListDrawIndirect for newly disoccluded clusters
        if (!EnsureFramebufferAndPipeline(rd, viewIndex, colorLayer, depthLayer, out Rid fbRid))
        {
            return;
        }

        TerrainPbrAssets? pbr = snap.PbrAssets;
        Vector3 m0 = pbr is not null && pbr.LayerMeanLinearRgb.Length > 0 ? pbr.LayerMeanLinearRgb[0] : new Vector3(0.140f, 0.132f, 0.118f);
        Vector3 m1 = pbr is not null && pbr.LayerMeanLinearRgb.Length > 1 ? pbr.LayerMeanLinearRgb[1] : new Vector3(0.085f, 0.145f, 0.036f);
        Vector3 m2 = pbr is not null && pbr.LayerMeanLinearRgb.Length > 2 ? pbr.LayerMeanLinearRgb[2] : new Vector3(0.175f, 0.165f, 0.148f);
        Vector3 m6 = pbr is not null && pbr.LayerMeanLinearRgb.Length > 6 ? pbr.LayerMeanLinearRgb[6] : new Vector3(0.75f, 0.78f, 0.82f);
        float s0 = pbr is not null && pbr.LayerWorldScales.Length > 0 ? pbr.LayerWorldScales[0] : 8f;
        float s1 = pbr is not null && pbr.LayerWorldScales.Length > 1 ? pbr.LayerWorldScales[1] : 8f;
        float s2 = pbr is not null && pbr.LayerWorldScales.Length > 2 ? pbr.LayerWorldScales[2] : 8f;
        float s6 = pbr is not null && pbr.LayerWorldScales.Length > 6 ? pbr.LayerWorldScales[6] : 8f;

        var frameUbo = new DisoccFrameUbo
        {
            Vp0 = viewProj.X,
            Vp1 = viewProj.Y,
            Vp2 = viewProj.Z,
            Vp3 = viewProj.W,
            CamPosTime = new Vector4(camPos.X, camPos.Y, camPos.Z, snap.ElapsedTime),
            BoundsMin = new Vector4(snap.BoundsMin.X, snap.BoundsMin.Y, snap.BoundsMin.Z, 0f),
            BoundsSize = new Vector4(snap.BoundsSize.X, snap.BoundsSize.Y, snap.BoundsSize.Z, 0f),
            SunDirEnergy = new Vector4(snap.SunDir.X, snap.SunDir.Y, snap.SunDir.Z, snap.SunEnergy),
            SunColorHorizon = new Vector4(snap.SunColor.R, snap.SunColor.G, snap.SunColor.B, snap.HorizonElevRad),
            LiveAtmoParams = new Vector4(snap.SkyExposure, snap.NightFactor, snap.MapSizeMeters, 0f),
            WeatherSurfaceParams = snap.WeatherSurface,
            LayerMeans0 = new Vector4(m0.X, m0.Y, m0.Z, 1f),
            LayerMeans1 = new Vector4(m1.X, m1.Y, m1.Z, 1f),
            LayerMeans2 = new Vector4(m2.X, m2.Y, m2.Z, 1f),
            LayerMeans6 = new Vector4(m6.X, m6.Y, m6.Z, 1f),
            LayerWorldScales = new Vector4(s0, s1, s2, s6)
        };
        WriteStructToBytes(in frameUbo, _disoccUboBytes);
        rd.BufferUpdate(_disoccFrameUboRid, 0u, DisoccFrameUboBytes, _disoccUboBytes);

        Rid skyViewRd = ResolveTextureRd(rd, snap.SkyViewTex, _fallbackRgba8Rid, srgb: false);
        Rid pbrAlbRd = ResolveTextureRd(rd, pbr?.AlbedoArray, _fallbackArrSrgbRid, srgb: true);
        Rid pbrNorRd = ResolveTextureRd(rd, pbr?.NormalArray, _fallbackArrDataRid, srgb: false);
        Rid pbrOrmhRd = ResolveTextureRd(rd, pbr?.OrmhArray, _fallbackArrDataRid, srgb: false);
        Rid surfaceRd = ResolveTextureRd(rd, snap.SurfaceTex, _fallbackRgba8SrgbRid, srgb: true);
        Rid baseMaskRd = ResolveTextureRd(rd, snap.BaseMaskTex, _fallbackRgba8Rid, srgb: false);

        Rid drawSet = GetDisoccDrawUniformSet(
            snap.PageAtlasTexRd,
            skyViewRd,
            pbrAlbRd,
            pbrNorRd,
            pbrOrmhRd,
            surfaceRd,
            baseMaskRd);

        long dl = rd.DrawListBegin(fbRid, RenderingDevice.DrawFlags.DefaultAll);
        rd.DrawListBindRenderPipeline(dl, _disoccPipeRid);
        rd.DrawListBindUniformSet(dl, drawSet, 0);
        rd.DrawListDrawIndirect(dl, useIndices: false, _phase2CmdSsboRid, 0u, 1u, IndirectCommandStrideBytes);
        rd.DrawListEnd();
    }

    private void DispatchRcgaPhase2CullAndDraw(
        RenderingDevice rd,
        int viewIndex,
        Rid colorLayer,
        Rid depthLayer,
        ViewHiZEntry hiZ,
        Projection viewProj,
        Vector3 camPos,
        float zNear,
        RcgaSceneBinding snap)
    {
        var p2Ubo = new CullPhase2Ubo
        {
            Vp0 = viewProj.X,
            Vp1 = viewProj.Y,
            Vp2 = viewProj.Z,
            Vp3 = viewProj.W,
            CamPosAndNear = new Vector4(camPos.X, camPos.Y, camPos.Z, zNear),
            MaxCandidateOccluded = (uint)Math.Max(1, snap.MaxCandidateOccluded),
            HiZWidth = (uint)hiZ.Size.X,
            HiZHeight = (uint)hiZ.Size.Y,
            HiZMipCount = (uint)hiZ.MipCount,
            MaxPhase2Instances = MaxRcgaPhase2Instances,
            ClusterCount = (uint)snap.ClusterCount,
            PageCount = (uint)Math.Max(1, snap.PageCount)
        };
        WriteStructToBytes(in p2Ubo, _rcgaPhase2UboBytes);
        rd.BufferUpdate(_rcgaPhase2UboRid, 0u, Phase2UboBytes, _rcgaPhase2UboBytes);

        Rid cullSet = GetPhase2CullUniformSet(
            _rcgaPhase2UboRid,
            snap.ClusterDescSsboRd,
            snap.CandidateOccludedSsboRd,
            _rcgaPhase2CmdSsboRid,
            _rcgaPhase2InstSsboRid,
            hiZ.TexRid,
            snap.PageResidentSsboRd);
        uint candGroups = (uint)((Math.Min(snap.ClusterCount, Math.Max(1, snap.MaxCandidateOccluded)) + 63) / 64);

        long cl = rd.ComputeListBegin();
        rd.ComputeListBindComputePipeline(cl, _cullPhase2PipeRid);
        rd.ComputeListBindUniformSet(cl, cullSet, 0);
        rd.ComputeListSetPushConstant(cl, _mode0PushBytes, (uint)_mode0PushBytes.Length);
        rd.ComputeListDispatch(cl, 1u, 1u, 1u);

        rd.ComputeListAddBarrier(cl);
        rd.ComputeListSetPushConstant(cl, _mode1PushBytes, (uint)_mode1PushBytes.Length);
        rd.ComputeListDispatch(cl, Math.Max(1u, candGroups), 1u, 1u);

        rd.ComputeListAddBarrier(cl);
        rd.ComputeListSetPushConstant(cl, _mode2PushBytes, (uint)_mode2PushBytes.Length);
        rd.ComputeListDispatch(cl, 1u, 1u, 1u);
        rd.ComputeListEnd();

        if (!EnsureFramebufferAndPipeline(rd, viewIndex, colorLayer, depthLayer, out Rid fbRid))
        {
            return;
        }

        Rid tileBoundsRd = ResolveTextureRd(rd, snap.TileBoundsTex, _fallbackRgba8Rid, srgb: false);
        Rid bldgBoundsRd = ResolveTextureRd(rd, snap.BldgBoundsTex, _fallbackRgba8Rid, srgb: false);
        Rid damageTexRd = ResolveTextureRd(rd, snap.CityDamageTex, _fallbackRgba8Rid, srgb: false);
        Rid skyViewRd = ResolveTextureRd(rd, snap.SkyViewTex, _fallbackRgba8Rid, srgb: false);

        bool hasTb = snap.HasTileBounds && tileBoundsRd != _fallbackRgba8Rid;
        bool hasBb = snap.HasBldgBounds && bldgBoundsRd != _fallbackRgba8Rid;
        bool hasDmg = snap.HasDamageTex && damageTexRd != _fallbackRgba8Rid;

        var frameUbo = new RcgaDisoccFrameUbo
        {
            Vp0 = viewProj.X,
            Vp1 = viewProj.Y,
            Vp2 = viewProj.Z,
            Vp3 = viewProj.W,
            CamPosKitFade = new Vector4(camPos.X, camPos.Y, camPos.Z, snap.KitFadeStartM),
            BoundsMinHasTb = new Vector4(snap.BoundsMin.X, snap.BoundsMin.Y, snap.BoundsMin.Z, hasTb ? 1f : 0f),
            BoundsSizeHasBb = new Vector4(snap.BoundsSize.X, snap.BoundsSize.Y, snap.BoundsSize.Z, hasBb ? 1f : 0f),
            SunDirEnergy = new Vector4(snap.SunDir.X, snap.SunDir.Y, snap.SunDir.Z, snap.SunEnergy),
            SunColorHorizon = new Vector4(snap.SunColor.R, snap.SunColor.G, snap.SunColor.B, snap.HorizonElevRad),
            LiveAtmoParams = new Vector4(snap.SkyExposure, snap.NightFactor, hasDmg ? 1f : 0f, 0f)
        };
        WriteStructToBytes(in frameUbo, _rcgaDisoccUboBytes);
        rd.BufferUpdate(_rcgaDisoccFrameUboRid, 0u, RcgaDisoccFrameUboBytes, _rcgaDisoccUboBytes);

        Rid drawSet = GetRcgaDisoccDrawUniformSet(
            snap.PageAtlasTexRd,
            tileBoundsRd,
            bldgBoundsRd,
            damageTexRd,
            skyViewRd);

        long dl = rd.DrawListBegin(fbRid, RenderingDevice.DrawFlags.DefaultAll);
        rd.DrawListBindRenderPipeline(dl, _rcgaDisoccPipeRid);
        rd.DrawListBindUniformSet(dl, drawSet, 0);
        rd.DrawListDrawIndirect(dl, useIndices: false, _rcgaPhase2CmdSsboRid, 0u, 1u, IndirectCommandStrideBytes);
        rd.DrawListEnd();
    }

    private ViewHiZEntry? EnsureHiZPyramid(RenderingDevice rd, int viewIndex, Vector2I size)
    {
        while (_hiZViews.Count <= viewIndex)
        {
            _hiZViews.Add(new ViewHiZEntry());
        }

        ViewHiZEntry entry = _hiZViews[viewIndex];
        if (entry.TexRid.IsValid && entry.Size == size && rd.TextureIsValid(entry.TexRid))
        {
            return entry;
        }

        FreeViewHiZ(rd, entry);

        int maxDim = Math.Max(size.X, size.Y);
        int mipCount = (int)MathF.Floor(MathF.Log2(maxDim)) + 1;
        mipCount = Math.Clamp(mipCount, 1, 14);

        var fmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = RenderingDevice.DataFormat.R32Sfloat,
            Width = (uint)size.X,
            Height = (uint)size.Y,
            Depth = 1,
            Mipmaps = (uint)mipCount,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.StorageBit | RenderingDevice.TextureUsageBits.SamplingBit
        };
        Rid texRid = rd.TextureCreate(fmt, new RDTextureView());
        if (!texRid.IsValid)
        {
            return null;
        }

        entry.TexRid = texRid;
        entry.Size = size;
        entry.MipCount = mipCount;
        for (int m = 0; m < mipCount; m++)
        {
            Rid view = rd.TextureCreateSharedFromSlice(
                new RDTextureView(),
                texRid,
                0u,
                (uint)m,
                1u,
                RenderingDevice.TextureSliceType.Slice2D);
            if (!view.IsValid)
            {
                FreeViewHiZ(rd, entry);
                return null;
            }
            entry.MipViews.Add(view);
        }

        if (viewIndex == 0)
        {
            ResetTemporalHistory();
        }
        return entry;
    }

    private static void FreeViewHiZ(RenderingDevice rd, ViewHiZEntry entry)
    {
        for (int i = 0; i < entry.MipViews.Count; i++)
        {
            if (entry.MipViews[i].IsValid && rd.TextureIsValid(entry.MipViews[i]))
            {
                rd.FreeRid(entry.MipViews[i]);
            }
        }
        entry.MipViews.Clear();
        if (entry.TexRid.IsValid && rd.TextureIsValid(entry.TexRid))
        {
            rd.FreeRid(entry.TexRid);
        }
        entry.TexRid = new Rid();
        entry.Size = Vector2I.Zero;
        entry.MipCount = 0;
    }

    private Rid GetHiZUniformSet(Rid srcDepthRd, Rid dstMipRd)
    {
        var u0 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 0 };
        u0.AddId(_nearestClampSamplerRid);
        u0.AddId(srcDepthRd);
        var u1 = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 1 };
        u1.AddId(dstMipRd);
        return UniformSetCacheRD.GetCache(_hiZShaderRid, 0, new Godot.Collections.Array<RDUniform> { u0, u1 });
    }

    private Rid GetPhase2CullUniformSet(Rid clusterDescSsbo, Rid candidateSsbo, Rid currHiZTex, Rid pageResidentSsbo) =>
        GetPhase2CullUniformSet(
            _phase2UboRid,
            clusterDescSsbo,
            candidateSsbo,
            _phase2CmdSsboRid,
            _phase2InstSsboRid,
            currHiZTex,
            pageResidentSsbo);

    private Rid GetPhase2CullUniformSet(
        Rid uboRid,
        Rid clusterDescSsbo,
        Rid candidateSsbo,
        Rid cmdSsbo,
        Rid instSsbo,
        Rid currHiZTex,
        Rid pageResidentSsbo)
    {
        var u0 = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 0 };
        u0.AddId(uboRid);
        var u1 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 1 };
        u1.AddId(clusterDescSsbo);
        var u2 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 2 };
        u2.AddId(candidateSsbo);
        var u3 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 3 };
        u3.AddId(cmdSsbo);
        var u4 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 4 };
        u4.AddId(instSsbo);
        var u5 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 5 };
        u5.AddId(_nearestMipClampSamplerRid);
        u5.AddId(currHiZTex);
        var u6 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 6 };
        u6.AddId(pageResidentSsbo);
        return UniformSetCacheRD.GetCache(
            _cullPhase2ShaderRid,
            0,
            new Godot.Collections.Array<RDUniform> { u0, u1, u2, u3, u4, u5, u6 });
    }

    private Rid GetRcgaDisoccDrawUniformSet(
        Rid pageAtlasRd,
        Rid tileBoundsRd,
        Rid bldgBoundsRd,
        Rid damageTexRd,
        Rid skyViewRd)
    {
        var u0 = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 0 };
        u0.AddId(_rcgaDisoccFrameUboRid);
        var u1 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 1 };
        u1.AddId(_rcgaPhase2InstSsboRid);
        var u2 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 2 };
        u2.AddId(_nearestClampSamplerRid);
        u2.AddId(pageAtlasRd);
        var u3 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 3 };
        u3.AddId(_nearestClampSamplerRid);
        u3.AddId(tileBoundsRd);
        var u4 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 4 };
        u4.AddId(_nearestClampSamplerRid);
        u4.AddId(bldgBoundsRd);
        var u5 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 5 };
        u5.AddId(_nearestClampSamplerRid);
        u5.AddId(damageTexRd);
        var u6 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 6 };
        u6.AddId(_linearClampSamplerRid);
        u6.AddId(skyViewRd);
        return UniformSetCacheRD.GetCache(
            _rcgaDisoccShaderRid,
            0,
            new Godot.Collections.Array<RDUniform> { u0, u1, u2, u3, u4, u5, u6 });
    }

    private Rid GetDisoccDrawUniformSet(
        Rid pageAtlasRd,
        Rid skyViewRd,
        Rid pbrAlbRd,
        Rid pbrNorRd,
        Rid pbrOrmhRd,
        Rid surfaceRd,
        Rid baseMaskRd)
    {
        var u0 = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 0 };
        u0.AddId(_disoccFrameUboRid);
        var u1 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 1 };
        u1.AddId(_phase2InstSsboRid);
        var u2 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 2 };
        u2.AddId(_nearestClampSamplerRid);
        u2.AddId(pageAtlasRd);
        var u3 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 3 };
        u3.AddId(_linearClampSamplerRid);
        u3.AddId(skyViewRd);
        var u4 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 4 };
        u4.AddId(_pbrRepeatSamplerRid);
        u4.AddId(pbrAlbRd);
        var u5 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 5 };
        u5.AddId(_pbrRepeatSamplerRid);
        u5.AddId(pbrNorRd);
        var u6 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 6 };
        u6.AddId(_pbrRepeatSamplerRid);
        u6.AddId(pbrOrmhRd);
        var u7 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 7 };
        u7.AddId(_linearClampSamplerRid);
        u7.AddId(surfaceRd);
        var u8 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 8 };
        u8.AddId(_linearClampSamplerRid);
        u8.AddId(baseMaskRd);
        return UniformSetCacheRD.GetCache(
            _disoccShaderRid,
            0,
            new Godot.Collections.Array<RDUniform> { u0, u1, u2, u3, u4, u5, u6, u7, u8 });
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
            entry = new ViewFramebufferEntry { FbRid = newFb, ColorRid = colorLayer, DepthRid = depthLayer };
            _viewFramebuffers[viewIndex] = entry;
            if (!newFb.IsValid)
            {
                fbRid = new Rid();
                return false;
            }
        }

        fbRid = entry.FbRid;
        long fbFormat = rd.FramebufferGetFormat(fbRid);
        if (!_disoccPipeRid.IsValid || !_rcgaDisoccPipeRid.IsValid || _cachedFbFormat != fbFormat)
        {
            if (_disoccPipeRid.IsValid)
            {
                rd.FreeRid(_disoccPipeRid);
                _disoccPipeRid = new Rid();
            }
            if (_rcgaDisoccPipeRid.IsValid)
            {
                rd.FreeRid(_rcgaDisoccPipeRid);
                _rcgaDisoccPipeRid = new Rid();
            }

            var rasterState = new RDPipelineRasterizationState
            {
                CullMode = RenderingDevice.PolygonCullMode.Back,
                FrontFace = RenderingDevice.PolygonFrontFace.Clockwise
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

            _disoccPipeRid = rd.RenderPipelineCreate(
                _disoccShaderRid,
                fbFormat,
                RenderingDevice.InvalidFormatId,
                RenderingDevice.RenderPrimitive.Triangles,
                rasterState,
                msState,
                dsState,
                blendState);

            _rcgaDisoccPipeRid = rd.RenderPipelineCreate(
                _rcgaDisoccShaderRid,
                fbFormat,
                RenderingDevice.InvalidFormatId,
                RenderingDevice.RenderPrimitive.Triangles,
                rasterState,
                msState,
                dsState,
                blendState);

            if (!_disoccPipeRid.IsValid || !_rcgaDisoccPipeRid.IsValid)
            {
                GD.PrintErr("ClusterHiZCompositorEffect: RenderPipelineCreate failed for Phase 2 disocclusion pass.");
                return false;
            }
            _cachedFbFormat = fbFormat;
        }
        return true;
    }

    private bool TryInitializeRd(RenderingDevice rd)
    {
        _rd = rd;

        if (!TryCompileComputeFromFile(rd, HiZDownsampleShaderPath, "clod_hiz_downsample", out _hiZShaderRid, out _hiZPipeRid))
        {
            return false;
        }
        if (!TryCompileComputeFromFile(rd, CullPhase2ShaderPath, "clod_cull_phase2", out _cullPhase2ShaderRid, out _cullPhase2PipeRid))
        {
            return false;
        }
        if (!TryCompileGraphicsFromFiles(rd, DisoccVertShaderPath, DisoccFragShaderPath, "clod_disocclusion", out _disoccShaderRid))
        {
            return false;
        }
        if (!TryCompileGraphicsFromFiles(rd, RcgaDisoccVertShaderPath, RcgaDisoccFragShaderPath, "clod_rcga_disocclusion", out _rcgaDisoccShaderRid))
        {
            return false;
        }

        _phase2UboRid = rd.UniformBufferCreate(Phase2UboBytes);
        _disoccFrameUboRid = rd.UniformBufferCreate(DisoccFrameUboBytes);
        _rcgaPhase2UboRid = rd.UniformBufferCreate(Phase2UboBytes);
        _rcgaDisoccFrameUboRid = rd.UniformBufferCreate(RcgaDisoccFrameUboBytes);

        byte[] initCmd = new byte[IndirectCommandStrideBytes];
        BitConverter.TryWriteBytes(initCmd.AsSpan(0, 4), 372u);
        _phase2CmdSsboRid = rd.StorageBufferCreate(IndirectCommandStrideBytes, initCmd, RenderingDevice.StorageBufferUsage.Indirect);
        _phase2InstSsboRid = rd.StorageBufferCreate((uint)(MaxPhase2Instances * 16));
        _rcgaPhase2CmdSsboRid = rd.StorageBufferCreate(IndirectCommandStrideBytes, initCmd, RenderingDevice.StorageBufferUsage.Indirect);
        _rcgaPhase2InstSsboRid = rd.StorageBufferCreate((uint)(MaxRcgaPhase2Instances * 16));

        _nearestClampSamplerRid = rd.SamplerCreate(new RDSamplerState
        {
            MinFilter = RenderingDevice.SamplerFilter.Nearest,
            MagFilter = RenderingDevice.SamplerFilter.Nearest,
            MipFilter = RenderingDevice.SamplerFilter.Nearest,
            RepeatU = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatW = RenderingDevice.SamplerRepeatMode.ClampToEdge
        });
        _nearestMipClampSamplerRid = rd.SamplerCreate(new RDSamplerState
        {
            MinFilter = RenderingDevice.SamplerFilter.Nearest,
            MagFilter = RenderingDevice.SamplerFilter.Nearest,
            MipFilter = RenderingDevice.SamplerFilter.Nearest,
            MinLod = 0f,
            MaxLod = 16f,
            RepeatU = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatW = RenderingDevice.SamplerRepeatMode.ClampToEdge
        });
        _linearClampSamplerRid = rd.SamplerCreate(new RDSamplerState
        {
            MinFilter = RenderingDevice.SamplerFilter.Linear,
            MagFilter = RenderingDevice.SamplerFilter.Linear,
            RepeatU = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatW = RenderingDevice.SamplerRepeatMode.ClampToEdge
        });
        _pbrRepeatSamplerRid = rd.SamplerCreate(new RDSamplerState
        {
            MinFilter = RenderingDevice.SamplerFilter.Linear,
            MagFilter = RenderingDevice.SamplerFilter.Linear,
            MipFilter = RenderingDevice.SamplerFilter.Linear,
            UseAnisotropy = true,
            AnisotropyMax = 8f,
            RepeatU = RenderingDevice.SamplerRepeatMode.Repeat,
            RepeatV = RenderingDevice.SamplerRepeatMode.Repeat,
            RepeatW = RenderingDevice.SamplerRepeatMode.ClampToEdge
        });

        _fallbackRgba8Rid = CreateFallback2d(rd, RenderingDevice.DataFormat.R8G8B8A8Unorm, new byte[] { 128, 128, 128, 255 });
        _fallbackRgba8SrgbRid = CreateFallback2d(rd, RenderingDevice.DataFormat.R8G8B8A8Srgb, new byte[] { 128, 128, 128, 255 });
        _fallbackArrSrgbRid = CreateFallback2dArray(rd, RenderingDevice.DataFormat.R8G8B8A8Srgb, TerrainPbrAssets.ExpectedLayerCount, new byte[] { 128, 128, 128, 255 });
        _fallbackArrDataRid = CreateFallback2dArray(rd, RenderingDevice.DataFormat.R8G8B8A8Unorm, TerrainPbrAssets.ExpectedLayerCount, new byte[] { 128, 128, 255, 128 });

        return _phase2UboRid.IsValid && _disoccFrameUboRid.IsValid && _phase2CmdSsboRid.IsValid && _phase2InstSsboRid.IsValid
            && _rcgaPhase2UboRid.IsValid && _rcgaDisoccFrameUboRid.IsValid && _rcgaPhase2CmdSsboRid.IsValid && _rcgaPhase2InstSsboRid.IsValid;
    }

    private void WriteHiZPushConstants(int srcW, int srcH, int dstW, int dstH, int isCopyMip0)
    {
        BitConverter.TryWriteBytes(_hiZPushBytes.AsSpan(0, 4), srcW);
        BitConverter.TryWriteBytes(_hiZPushBytes.AsSpan(4, 4), srcH);
        BitConverter.TryWriteBytes(_hiZPushBytes.AsSpan(8, 4), dstW);
        BitConverter.TryWriteBytes(_hiZPushBytes.AsSpan(12, 4), dstH);
        BitConverter.TryWriteBytes(_hiZPushBytes.AsSpan(16, 4), isCopyMip0);
        BitConverter.TryWriteBytes(_hiZPushBytes.AsSpan(20, 4), 0);
        BitConverter.TryWriteBytes(_hiZPushBytes.AsSpan(24, 4), 0);
        BitConverter.TryWriteBytes(_hiZPushBytes.AsSpan(28, 4), 0);
    }

    public static Projection BuildVulkanReverseZProj(Projection rawProj)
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

    private static bool TryCompileComputeFromFile(RenderingDevice rd, string resPath, string name, out Rid shaderRid, out Rid pipeRid)
    {
        shaderRid = new Rid();
        pipeRid = new Rid();
        string src = ComputeShaderLoader.LoadGlslSource(resPath);
        if (string.IsNullOrEmpty(src))
        {
            GD.PrintErr($"ClusterHiZCompositorEffect: failed to read '{resPath}'.");
            return false;
        }
        using var glsl = new RDShaderSource { Language = RenderingDevice.ShaderLanguage.Glsl, SourceCompute = src };
        using RDShaderSpirV spirv = rd.ShaderCompileSpirVFromSource(glsl, false);
        string err = spirv.CompileErrorCompute;
        if (!string.IsNullOrEmpty(err))
        {
            GD.PrintErr($"ClusterHiZCompositorEffect: compute shader '{name}' compile error:\n{err}");
            return false;
        }
        shaderRid = rd.ShaderCreateFromSpirV(spirv, name);
        if (!shaderRid.IsValid)
        {
            GD.PrintErr($"ClusterHiZCompositorEffect: ShaderCreateFromSpirV failed for '{name}'.");
            return false;
        }
        pipeRid = rd.ComputePipelineCreate(shaderRid);
        if (!pipeRid.IsValid)
        {
            GD.PrintErr($"ClusterHiZCompositorEffect: ComputePipelineCreate failed for '{name}'.");
            rd.FreeRid(shaderRid);
            shaderRid = new Rid();
            return false;
        }
        return true;
    }

    private static bool TryCompileGraphicsFromFiles(RenderingDevice rd, string vertPath, string fragPath, string name, out Rid shaderRid)
    {
        shaderRid = new Rid();
        string vSrc = ComputeShaderLoader.LoadGlslSource(vertPath);
        string fSrc = ComputeShaderLoader.LoadGlslSource(fragPath);
        if (string.IsNullOrEmpty(vSrc) || string.IsNullOrEmpty(fSrc))
        {
            GD.PrintErr($"ClusterHiZCompositorEffect: failed to read graphics shaders '{vertPath}' / '{fragPath}'.");
            return false;
        }
        using var glsl = new RDShaderSource
        {
            Language = RenderingDevice.ShaderLanguage.Glsl,
            SourceVertex = vSrc,
            SourceFragment = fSrc
        };
        using RDShaderSpirV spirv = rd.ShaderCompileSpirVFromSource(glsl, false);
        if (!string.IsNullOrEmpty(spirv.CompileErrorVertex))
        {
            GD.PrintErr($"ClusterHiZCompositorEffect: vertex shader '{name}' error:\n{spirv.CompileErrorVertex}");
            return false;
        }
        if (!string.IsNullOrEmpty(spirv.CompileErrorFragment))
        {
            GD.PrintErr($"ClusterHiZCompositorEffect: fragment shader '{name}' error:\n{spirv.CompileErrorFragment}");
            return false;
        }
        shaderRid = rd.ShaderCreateFromSpirV(spirv, name);
        if (!shaderRid.IsValid)
        {
            GD.PrintErr($"ClusterHiZCompositorEffect: ShaderCreateFromSpirV failed for '{name}'.");
            return false;
        }
        return true;
    }

    private static void WriteStructToBytes<T>(in T value, byte[] dst) where T : unmanaged
    {
        MemoryMarshal.Write(dst.AsSpan(0, Marshal.SizeOf<T>()), in value);
    }

    public void DisposeRdResources()
    {
        _rdInitialized = false;
        Enabled = false;
        ResetTemporalHistory();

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
        ResetTemporalHistory();
        ScheduleDisposeCapturedRids();
    }

    protected override void Dispose(bool disposing)
    {
        _rdInitialized = false;
        ResetTemporalHistory();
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

        otherRids = new List<Rid>(32);
        for (int i = 0; i < _hiZViews.Count; i++)
        {
            ViewHiZEntry e = _hiZViews[i];
            for (int m = 0; m < e.MipViews.Count; m++)
            {
                if (e.MipViews[m].IsValid) otherRids.Add(e.MipViews[m]);
            }
            e.MipViews.Clear();
            if (e.TexRid.IsValid) otherRids.Add(e.TexRid);
            e.TexRid = new Rid();
        }
        _hiZViews.Clear();

        otherRids.Add(_rcgaDisoccPipeRid);
        otherRids.Add(_disoccPipeRid);
        otherRids.Add(_cullPhase2PipeRid);
        otherRids.Add(_hiZPipeRid);
        otherRids.Add(_rcgaDisoccShaderRid);
        otherRids.Add(_disoccShaderRid);
        otherRids.Add(_cullPhase2ShaderRid);
        otherRids.Add(_hiZShaderRid);
        otherRids.Add(_rcgaPhase2UboRid);
        otherRids.Add(_rcgaDisoccFrameUboRid);
        otherRids.Add(_rcgaPhase2CmdSsboRid);
        otherRids.Add(_rcgaPhase2InstSsboRid);
        otherRids.Add(_phase2UboRid);
        otherRids.Add(_disoccFrameUboRid);
        otherRids.Add(_phase2CmdSsboRid);
        otherRids.Add(_phase2InstSsboRid);
        otherRids.Add(_nearestClampSamplerRid);
        otherRids.Add(_nearestMipClampSamplerRid);
        otherRids.Add(_linearClampSamplerRid);
        otherRids.Add(_pbrRepeatSamplerRid);
        otherRids.Add(_fallbackRgba8Rid);
        otherRids.Add(_fallbackRgba8SrgbRid);
        otherRids.Add(_fallbackArrSrgbRid);
        otherRids.Add(_fallbackArrDataRid);

        _rcgaDisoccPipeRid = new Rid();
        _disoccPipeRid = new Rid();
        _cullPhase2PipeRid = new Rid();
        _hiZPipeRid = new Rid();
        _rcgaDisoccShaderRid = new Rid();
        _disoccShaderRid = new Rid();
        _cullPhase2ShaderRid = new Rid();
        _hiZShaderRid = new Rid();
        _rcgaPhase2UboRid = new Rid();
        _rcgaDisoccFrameUboRid = new Rid();
        _rcgaPhase2CmdSsboRid = new Rid();
        _rcgaPhase2InstSsboRid = new Rid();
        _phase2UboRid = new Rid();
        _disoccFrameUboRid = new Rid();
        _phase2CmdSsboRid = new Rid();
        _phase2InstSsboRid = new Rid();
        _nearestClampSamplerRid = new Rid();
        _nearestMipClampSamplerRid = new Rid();
        _linearClampSamplerRid = new Rid();
        _pbrRepeatSamplerRid = new Rid();
        _fallbackRgba8Rid = new Rid();
        _fallbackRgba8SrgbRid = new Rid();
        _fallbackArrSrgbRid = new Rid();
        _fallbackArrDataRid = new Rid();
        _rd = null;
        return true;
    }

    private static void FreeDrainedRidsOnRenderThread(RenderingDevice rd, List<Rid> fbRids, List<Rid> otherRids)
    {
        for (int i = 0; i < fbRids.Count; i++)
        {
            if (fbRids[i].IsValid && rd.FramebufferIsValid(fbRids[i]))
            {
                rd.FreeRid(fbRids[i]);
            }
        }
        for (int i = 0; i < otherRids.Count; i++)
        {
            if (otherRids[i].IsValid)
            {
                rd.FreeRid(otherRids[i]);
            }
        }
    }
}
