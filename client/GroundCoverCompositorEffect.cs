using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;

namespace RustToDust.Client;

/// <summary>
/// 2-pass Forward+ Vulkan GPU-indirect foliage pipeline (<c>PostOpaque</c>, Cut 13f-3b-2):
/// <list type="bullet">
/// <item>Pass 1 (<c>ground_cover_cull.glsl</c>): 6-plane frustum early reject + DEM/mask/exclusion + 2x2 delta-tile neighborhood sampling + atomic compaction across Ring 1 (&lt;= 185m grass), Ring 2 (&lt;= 600m shrubs/cliff scrub/vineyard/understory), and Ring 3 (540..1,350m panoramic canopy/shrubs).</item>
/// <item>Pass 2 (<c>ground_cover_indirect_vert/frag.glsl</c>): <c>DrawListDrawIndirect</c> with reverse-Z depth test/write into <see cref="RenderSceneBuffersRD"/> before <see cref="VolumetricCompositorEffect"/>.</item>
/// </list>
/// </summary>
public sealed partial class GroundCoverCompositorEffect : CompositorEffect
{
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct GroundCoverVertex
    {
        public float Px, Py, Pz;
        public float Nx, Ny, Nz;
        public float U, V;
        public float Tip, CardPhase;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct GroundCoverFrameUbo
    {
        public Vector4 Vp0, Vp1, Vp2, Vp3;
        public Vector4 Frustum0, Frustum1, Frustum2, Frustum3, Frustum4, Frustum5;
        public Vector4 CamPosTime;
        public Vector4 SunDirEnergy;
        public Vector4 SunColorHorizon;
        public Vector4 HazeColorAerial;
        public Vector4 FogParams;
        public Vector4 DemParams;
        public Vector4 OuterDemParams;
        public Vector4 DeltaTile0, DeltaTile1, DeltaTile2, DeltaTile3;
        public Vector4 DeltaTexParams;
        public Vector4 FlowOriginVoxel;
        public Vector4 FlowInvExtentFlags;
        public uint IsSion, HasOuterDem, FrameIndex, ModePad;
        public Vector4 MapHeightBounds;
        public Vector4 ValleyFogParams;
        public Vector4 LiveAtmoParams;
        public Vector4 WeatherWindParams;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct CullPushConstants
    {
        public Vector4 RingBounds;     // snapOriginX, snapOriginZ, spacingM, minRadiusM
        public Vector4 RingExtents;    // maxRadiusM, bladeScale, densityKeep, cullRadiusM
        public uint Stage;             // 0=reset, 1=cull, 2=clamp
        public uint RingId;            // 0, 1, 2
        public uint GridSide;
        public uint Pad;
    }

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
        public bool HasOuterDem;
        public float ElapsedTime;

        public Vector3 SunDir = new Vector3(0.45f, 0.55f, 0.70f).Normalized();
        public float SunEnergy = 2.5f;
        public Color SunColor = Colors.White;
        public float HorizonElevRad = -0.0124f;
        public Color HazeColor = new(0.55f, 0.62f, 0.72f);
        public float AerialPerspective = 0.85f;
        public float DepthFogBegin = 450f;
        public float DepthFogEnd = 20000f;
        public float DepthFogCurve = 0.85f;
        public float DepthFogDensity = 0.36f;
        public float VolFogDensity = 0.0008f;
        public float VolFogLength = 380f;
        public float ValleyFogDensity = 0.0038f;
        public float ValleyFogBottomY = -35f;
        public float ValleyFogTopY = 75f;
        public float ValleyFogHeightFalloff = 1.65f;
        public float SkyExposure = 1.0f;
        public float NightFactor = 0.0f;
        public Vector4 WeatherWind = new(3.0f, 0f, 1.0f, 3.2f);

        public float DemMinY;
        public float DemScaleSpan;
        public float DemGridRes = 1f;
        public float MapSizeMeters = 3072f;
        public float OuterDemMinY;
        public float OuterDemScaleSpan;
        public float OuterDemGridRes = 1f;
        public float OuterSizeMeters = 49152f;
        public float InnerMinY = -20f;
        public float InnerMaxY = 60f;
        public float OuterMinY = -50f;
        public float OuterMaxY = 4000f;

        public Vector4 DeltaTile0;
        public Vector4 DeltaTile1;
        public Vector4 DeltaTile2;
        public Vector4 DeltaTile3;

        public Vector3 FlowOriginWorld;
        public Vector3 FlowInvExtent = new(
            1f / (VolumetricCompositorEffect.FlowDimX * VolumetricCompositorEffect.FlowVoxelSizeMeters),
            1f / (VolumetricCompositorEffect.FlowDimY * VolumetricCompositorEffect.FlowVoxelSizeMeters),
            1f / (VolumetricCompositorEffect.FlowDimZ * VolumetricCompositorEffect.FlowVoxelSizeMeters));

        public Texture? BaseDemTex;
        public Texture? OuterDemTex;
        public Texture? BaseMaskTex;
        public Texture? OuterMaskTex;
        public Texture? BldgExclTex;
        public Texture? DeltaHeightTex0;
        public Texture? DeltaHeightTex1;
        public Texture? DeltaHeightTex2;
        public Texture? DeltaHeightTex3;
        public Texture? SurfaceTex;
        public Texture? SkyViewTex;
        public Texture? VegDensityTex;
        public bool HasVegDensity;
        public bool FoliageOwnedByClod;
        public int QualityTier = 1;
    }

    private readonly Texture3Drd? _flowTexRd;
    private readonly VolumetricCompositorEffect? _flowBoundsSource;
    private readonly object _snapshotLock = new();
    private readonly object _rdDisposeLock = new();
    private readonly RenderSnapshot _snapshot = new();

    private RenderingDevice? _rd;
    private bool _rdInitialized;
    private bool _rdFailed;

    private Rid _cullShaderRid;
    private Rid _cullPipeRid;
    private Rid _depthCopyShaderRid;
    private Rid _depthCopyPipeRid;
    private Rid _opaqueDepthCopyRid;
    private Vector2I _opaqueDepthCopySize;
    private Rid _renderShaderRid;
    private Rid _renderPipeRid;
    private long _cachedFbFormat = RenderingDevice.InvalidFormatId;
    private readonly List<ViewFramebufferEntry> _viewFramebuffers = new(4);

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

    private long _vertexFormatId = RenderingDevice.InvalidFormatId;
    private Rid _vertexBufferRid;
    private Rid _vertexArrayRid;
    private Rid _indexBufferRid;
    private Rid _indexArrayRid;

    private Rid _frameUboRid;
    private Rid _indirectSsboRid;
    private Rid _instanceSsboRid;

    private Rid _linearSamplerRid;
    private Rid _nearestSamplerRid;
    private Rid _atlasSamplerRid;
    private Rid _fallbackR8Rid;
    private Rid _fallbackRgba8Rid;
    private Rid _fallbackVegDensityRid;
    private Rid _fallbackR16fRid;
    private Rid _fallbackFlow3dRid;
    private Rid _foliageAlbedoArrRid;
    private Rid _foliageNormalArrRid;
    private Rid _foliageOrmtArrRid;

    private uint _frameCounter;
    private readonly byte[] _uboBytes = new byte[GroundCoverLayout.FrameUboBytes];
    private readonly byte[] _pushBytes = new byte[GroundCoverLayout.CullPushConstantBytes];

    public bool ProfilingEnabled { get; set; }
    private ulong _lastSampledTimestampFrame = ulong.MaxValue;
    public double LastCullGpuMs { get; private set; }
    public double LastDrawGpuMs { get; private set; }
    public double LastTotalGpuMs => LastCullGpuMs + LastDrawGpuMs;
    public bool GroundCoverActive { get; private set; }

    public GroundCoverCompositorEffect() : this(null, null)
    {
    }

    public GroundCoverCompositorEffect(Texture3Drd? flowTexRd, VolumetricCompositorEffect? flowBoundsSource = null)
    {
        _flowTexRd = flowTexRd;
        _flowBoundsSource = flowBoundsSource;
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
            GroundCoverActive = false;
        }
    }

    public void SetQualityTier(int tier)
    {
        lock (_snapshotLock)
        {
            _snapshot.QualityTier = Math.Clamp(tier, 0, 2);
        }
    }

    public override void _RenderCallback(int effectCallbackType, RenderData renderData)
    {
        if (effectCallbackType != (int)EffectCallbackTypeEnum.PostOpaque || _rdFailed || !Enabled)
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
            GroundCoverActive = false;
            return;
        }

        Vector2I fullSize = sceneBuffers.GetInternalSize();
        if (fullSize.X < 2 || fullSize.Y < 2)
        {
            return;
        }

        RenderSnapshot snap;
        lock (_snapshotLock)
        {
            if (!_snapshot.Active)
            {
                GroundCoverActive = false;
                return;
            }
            snap = new RenderSnapshot
            {
                Active = _snapshot.Active,
                IsSion = _snapshot.IsSion,
                HasOuterDem = _snapshot.HasOuterDem,
                ElapsedTime = _snapshot.ElapsedTime,
                SunDir = _snapshot.SunDir,
                SunEnergy = _snapshot.SunEnergy,
                SunColor = _snapshot.SunColor,
                HorizonElevRad = _snapshot.HorizonElevRad,
                HazeColor = _snapshot.HazeColor,
                AerialPerspective = _snapshot.AerialPerspective,
                DepthFogBegin = _snapshot.DepthFogBegin,
                DepthFogEnd = _snapshot.DepthFogEnd,
                DepthFogCurve = _snapshot.DepthFogCurve,
                DepthFogDensity = _snapshot.DepthFogDensity,
                VolFogDensity = _snapshot.VolFogDensity,
                VolFogLength = _snapshot.VolFogLength,
                ValleyFogDensity = _snapshot.ValleyFogDensity,
                ValleyFogBottomY = _snapshot.ValleyFogBottomY,
                ValleyFogTopY = _snapshot.ValleyFogTopY,
                ValleyFogHeightFalloff = _snapshot.ValleyFogHeightFalloff,
                SkyExposure = _snapshot.SkyExposure,
                NightFactor = _snapshot.NightFactor,
                WeatherWind = _snapshot.WeatherWind,
                DemMinY = _snapshot.DemMinY,
                DemScaleSpan = _snapshot.DemScaleSpan,
                DemGridRes = _snapshot.DemGridRes,
                MapSizeMeters = _snapshot.MapSizeMeters,
                OuterDemMinY = _snapshot.OuterDemMinY,
                OuterDemScaleSpan = _snapshot.OuterDemScaleSpan,
                OuterDemGridRes = _snapshot.OuterDemGridRes,
                OuterSizeMeters = _snapshot.OuterSizeMeters,
                InnerMinY = _snapshot.InnerMinY,
                InnerMaxY = _snapshot.InnerMaxY,
                OuterMinY = _snapshot.OuterMinY,
                OuterMaxY = _snapshot.OuterMaxY,
                DeltaTile0 = _snapshot.DeltaTile0,
                DeltaTile1 = _snapshot.DeltaTile1,
                DeltaTile2 = _snapshot.DeltaTile2,
                DeltaTile3 = _snapshot.DeltaTile3,
                FlowOriginWorld = _snapshot.FlowOriginWorld,
                FlowInvExtent = _snapshot.FlowInvExtent,
                BaseDemTex = _snapshot.BaseDemTex,
                OuterDemTex = _snapshot.OuterDemTex,
                BaseMaskTex = _snapshot.BaseMaskTex,
                OuterMaskTex = _snapshot.OuterMaskTex,
                BldgExclTex = _snapshot.BldgExclTex,
                DeltaHeightTex0 = _snapshot.DeltaHeightTex0,
                DeltaHeightTex1 = _snapshot.DeltaHeightTex1,
                DeltaHeightTex2 = _snapshot.DeltaHeightTex2,
                DeltaHeightTex3 = _snapshot.DeltaHeightTex3,
                SurfaceTex = _snapshot.SurfaceTex,
                SkyViewTex = _snapshot.SkyViewTex,
                VegDensityTex = _snapshot.VegDensityTex,
                HasVegDensity = _snapshot.HasVegDensity,
                FoliageOwnedByClod = _snapshot.FoliageOwnedByClod,
                QualityTier = _snapshot.QualityTier
            };
        }

        if (!_rdInitialized && !TryInitializeRd(rd))
        {
            DisposeRdResources();
            _rdFailed = true;
            GroundCoverActive = false;
            return;
        }

        Rid baseDemRd = ResolveTextureRd(rd, snap.BaseDemTex, _fallbackR16fRid);
        Rid outerDemRd = ResolveTextureRd(rd, snap.OuterDemTex, _fallbackR16fRid);
        Rid baseMaskRd = ResolveTextureRd(rd, snap.BaseMaskTex, _fallbackRgba8Rid);
        Rid outerMaskRd = ResolveTextureRd(rd, snap.OuterMaskTex, _fallbackRgba8Rid);
        Rid bldgExclRd = ResolveTextureRd(rd, snap.BldgExclTex, _fallbackR8Rid);
        Rid deltaRd0 = ResolveTextureRd(rd, snap.DeltaHeightTex0, _fallbackR16fRid);
        Rid deltaRd1 = ResolveTextureRd(rd, snap.DeltaHeightTex1, _fallbackR16fRid);
        Rid deltaRd2 = ResolveTextureRd(rd, snap.DeltaHeightTex2, _fallbackR16fRid);
        Rid deltaRd3 = ResolveTextureRd(rd, snap.DeltaHeightTex3, _fallbackR16fRid);
        Rid surfaceRd = ResolveTextureRd(rd, snap.SurfaceTex, _fallbackRgba8Rid);
        Rid skyViewRd = ResolveTextureRd(rd, snap.SkyViewTex, _fallbackR16fRid);
        Rid vegDensityRd = ResolveTextureRd(rd, snap.VegDensityTex, _fallbackVegDensityRid);
        bool hasVegDensity = snap.HasVegDensity && vegDensityRd != _fallbackVegDensityRid;
        int qualityTier = Math.Clamp(snap.QualityTier, 0, 2);
        (float tierDensity, float ring1MaxM, float ring2MaxM, float ring3MaxM) = GroundCoverLayout.GetTierRingParams(qualityTier);
        float ring3MinM = MathF.Min(GroundCoverLayout.Ring3MinRadiusMeters, MathF.Max(200f, ring2MaxM - 60f));

        Rid flowRd = _fallbackFlow3dRid;
        if (_flowTexRd is not null && GodotObject.IsInstanceValid(_flowTexRd))
        {
            Rid candidate = _flowTexRd.TextureRdRid;
            if (candidate.IsValid && rd.TextureIsValid(candidate))
            {
                flowRd = candidate;
            }
        }

        uint viewCount = Math.Max(1u, sceneData.GetViewCount());
        Transform3D camXf = sceneData.GetCamTransform();
        Vector3 camPos = camXf.Origin;
        Projection viewMat = new(camXf.AffineInverse());

        Vector3 flowOrigin = snap.FlowOriginWorld;
        Vector3 flowInvExtent = snap.FlowInvExtent;
        if (_flowBoundsSource is not null)
        {
            _flowBoundsSource.GetFlowBounds(out flowOrigin, out flowInvExtent);
        }
        if (flowInvExtent.LengthSquared() < 1e-10f)
        {
            flowInvExtent = new Vector3(
                1f / (VolumetricCompositorEffect.FlowDimX * VolumetricCompositorEffect.FlowVoxelSizeMeters),
                1f / (VolumetricCompositorEffect.FlowDimY * VolumetricCompositorEffect.FlowVoxelSizeMeters),
                1f / (VolumetricCompositorEffect.FlowDimZ * VolumetricCompositorEffect.FlowVoxelSizeMeters));
        }

        if (ProfilingEnabled)
        {
            SamplePreviousTimestamps(rd);
        }

        _frameCounter++;
        bool renderedAny = false;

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
                continue;
            }

            Projection rawProj = sceneData.GetViewProjection(v);
            Projection revProj = BuildVulkanReverseZProj(rawProj);
            Projection vp = revProj * viewMat;
            Projection invProj = revProj.Inverse();
            Vector4 nearView = invProj * new Vector4(0f, 0f, 1f, 1f);
            Vector4 farView = invProj * new Vector4(0f, 0f, 0f, 1f);
            float zNear = MathF.Max(0.01f, MathF.Abs(nearView.W) > 1e-6f ? -nearView.Z / nearView.W : 0.05f);
            float zFar = MathF.Abs(farView.W) > 1e-6f && (-farView.Z / farView.W) > zNear + 1f
                ? -farView.Z / farView.W
                : 4800f;
            ExtractFrustumPlanes(vp, out Vector4 f0, out Vector4 f1, out Vector4 f2, out Vector4 f3, out Vector4 f4, out Vector4 f5);

            var ubo = new GroundCoverFrameUbo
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
                SunDirEnergy = new Vector4(snap.SunDir.X, snap.SunDir.Y, snap.SunDir.Z, snap.SunEnergy),
                SunColorHorizon = new Vector4(snap.SunColor.R, snap.SunColor.G, snap.SunColor.B, snap.HorizonElevRad),
                HazeColorAerial = new Vector4(snap.HazeColor.R, snap.HazeColor.G, snap.HazeColor.B, snap.AerialPerspective),
                FogParams = new Vector4(fullSize.X, fullSize.Y, zNear, zFar),
                DemParams = new Vector4(snap.DemMinY, snap.DemScaleSpan, snap.DemGridRes, snap.MapSizeMeters),
                OuterDemParams = new Vector4(snap.OuterDemMinY, snap.OuterDemScaleSpan, snap.OuterDemGridRes, snap.OuterSizeMeters),
                DeltaTile0 = snap.DeltaTile0,
                DeltaTile1 = snap.DeltaTile1,
                DeltaTile2 = snap.DeltaTile2,
                DeltaTile3 = snap.DeltaTile3,
                DeltaTexParams = new Vector4(TerrainRenderer.InnerTexelSpan, TerrainRenderer.DeltaTexSize, TerrainRenderer.GutterCenterOffset, snap.VolFogDensity),
                FlowOriginVoxel = new Vector4(flowOrigin.X, flowOrigin.Y, flowOrigin.Z, VolumetricCompositorEffect.FlowVoxelSizeMeters),
                FlowInvExtentFlags = new Vector4(flowInvExtent.X, flowInvExtent.Y, flowInvExtent.Z, 1f),
                IsSion = snap.IsSion ? 1u : 0u,
                HasOuterDem = snap.HasOuterDem ? 1u : 0u,
                FrameIndex = _frameCounter,
                ModePad = ((uint)qualityTier & 3u) | (hasVegDensity ? 4u : 0u),
                MapHeightBounds = new Vector4(snap.InnerMinY, snap.InnerMaxY, snap.OuterMinY, snap.OuterMaxY),
                ValleyFogParams = new Vector4(snap.ValleyFogDensity, snap.ValleyFogBottomY, snap.ValleyFogTopY, snap.ValleyFogHeightFalloff),
                LiveAtmoParams = new Vector4(snap.SkyExposure, snap.VolFogLength, snap.NightFactor, 0f),
                WeatherWindParams = snap.WeatherWind
            };

            MemoryMarshal.Write(_uboBytes, in ubo);
            rd.BufferUpdate(_frameUboRid, 0, GroundCoverLayout.FrameUboBytes, _uboBytes);

            bool captureThisView = ProfilingEnabled && v == 0 && (_frameCounter & 7u) == 0u && _frameCounter >= 24u && rd.GetCapturedTimestampsCount() < 180;
            if (captureThisView)
            {
                rd.CaptureTimestamp("Cut13f3b_GcCullStart");
            }

            // Pass 1: Compute Cull (Reset -> Ring 1 -> Ring 2 -> Ring 3 -> Clamp)
            Rid cullSet = GetCullUniformSet(baseDemRd, outerDemRd, baseMaskRd, outerMaskRd, bldgExclRd, deltaRd0, deltaRd1, deltaRd2, deltaRd3, surfaceRd, vegDensityRd);
            long cl = rd.ComputeListBegin();
            rd.ComputeListBindComputePipeline(cl, _cullPipeRid);
            rd.ComputeListBindUniformSet(cl, cullSet, 0);

            DispatchCullStage(rd, cl, stage: 0u, ringId: 0u, snapX: 0f, snapZ: 0f, spacing: 1f, minR: 0f, maxR: 0f, bladeScale: 1f, densityKeep: 1f, cullR: 1f, gridSide: 1u);
            rd.ComputeListAddBarrier(cl);

            DispatchRing(rd, cl, ringId: 0u, camPos, GroundCoverLayout.Ring1SpacingMeters, 0f, ring1MaxM, bladeScale: 1.05f, densityKeep: tierDensity, cullR: 1.4f);

            if (snap.IsSion)
            {
                DispatchRing(rd, cl, ringId: 1u, camPos, GroundCoverLayout.Ring2SpacingMeters, 0f, ring2MaxM, bladeScale: 1.45f, densityKeep: tierDensity, cullR: 3.2f);
                // Retire Ring 3 panoramic canopy cards whenever .clod ClusterStreamId.Foliage owns standing trees (zero double-canopy overdraw)
                if (!snap.FoliageOwnedByClod)
                {
                    DispatchRing(rd, cl, ringId: 2u, camPos, GroundCoverLayout.Ring3SpacingMeters, ring3MinM, ring3MaxM, bladeScale: 2.85f, densityKeep: tierDensity, cullR: 5.5f);
                }
            }

            rd.ComputeListAddBarrier(cl);
            DispatchCullStage(rd, cl, stage: 2u, ringId: 0u, snapX: 0f, snapZ: 0f, spacing: 1f, minR: 0f, maxR: 0f, bladeScale: 1f, densityKeep: 1f, cullR: 1f, gridSide: 1u);

            // Snapshot pre-grass opaque depth into a dedicated R32F texture so ground_cover_indirect_frag
            // can raymarch screen-space shadows without a Vulkan read-write hazard on the depth attachment.
            Rid opaqueDepthRd = EnsureOpaqueDepthCopy(rd, fullSize);
            if (opaqueDepthRd.IsValid && _depthCopyPipeRid.IsValid)
            {
                Rid copySet = GetDepthCopyUniformSet(depthLayer, opaqueDepthRd);
                rd.ComputeListBindComputePipeline(cl, _depthCopyPipeRid);
                rd.ComputeListBindUniformSet(cl, copySet, 0);
                uint dgx = (uint)((fullSize.X + 15) / 16);
                uint dgy = (uint)((fullSize.Y + 15) / 16);
                rd.ComputeListDispatch(cl, dgx, dgy, 1u);
            }
            else
            {
                opaqueDepthRd = _fallbackR16fRid;
            }
            rd.ComputeListEnd();

            if (captureThisView)
            {
                rd.CaptureTimestamp("Cut13f3b_GcDrawStart");
            }

            // Pass 2: Graphics DrawListDrawIndirect into PostOpaque color + depth
            Rid renderSet = GetRenderUniformSet(flowRd, skyViewRd, surfaceRd, opaqueDepthRd);
            long dl = rd.DrawListBegin(fbRid, RenderingDevice.DrawFlags.DefaultAll);
            rd.DrawListBindRenderPipeline(dl, _renderPipeRid);
            rd.DrawListBindUniformSet(dl, renderSet, 0);
            rd.DrawListBindVertexArray(dl, _vertexArrayRid);
            rd.DrawListBindIndexArray(dl, _indexArrayRid);
            rd.DrawListDrawIndirect(dl, useIndices: true, _indirectSsboRid, offset: 0u, drawCount: 1u, stride: GroundCoverLayout.IndirectCommandStrideBytes);
            rd.DrawListDrawIndirect(dl, useIndices: true, _indirectSsboRid, offset: GroundCoverLayout.IndirectCommandStrideBytes, drawCount: 1u, stride: GroundCoverLayout.IndirectCommandStrideBytes);
            rd.DrawListDrawIndirect(dl, useIndices: true, _indirectSsboRid, offset: GroundCoverLayout.IndirectCommandStrideBytes * 2u, drawCount: 1u, stride: GroundCoverLayout.IndirectCommandStrideBytes);
            rd.DrawListEnd();

            if (captureThisView)
            {
                rd.CaptureTimestamp("Cut13f3b_GcEnd");
            }

            renderedAny = true;
        }

        GroundCoverActive = renderedAny;
    }

    private void DispatchRing(
        RenderingDevice rd,
        long cl,
        uint ringId,
        Vector3 camPos,
        float spacing,
        float minR,
        float maxR,
        float bladeScale,
        float densityKeep,
        float cullR)
    {
        int halfN = GroundCoverLayout.ComputeGridHalfCells(maxR, spacing);
        uint gridSide = (uint)(halfN * 2 + 1);
        float snapX = MathF.Floor(camPos.X / spacing) * spacing;
        float snapZ = MathF.Floor(camPos.Z / spacing) * spacing;
        DispatchCullStage(rd, cl, stage: 1u, ringId, snapX, snapZ, spacing, minR, maxR, bladeScale, densityKeep, cullR, gridSide);
    }

    private void DispatchCullStage(
        RenderingDevice rd,
        long cl,
        uint stage,
        uint ringId,
        float snapX,
        float snapZ,
        float spacing,
        float minR,
        float maxR,
        float bladeScale,
        float densityKeep,
        float cullR,
        uint gridSide)
    {
        var push = new CullPushConstants
        {
            RingBounds = new Vector4(snapX, snapZ, spacing, minR),
            RingExtents = new Vector4(maxR, bladeScale, densityKeep, cullR),
            Stage = stage,
            RingId = ringId,
            GridSide = gridSide,
            Pad = 0u
        };
        MemoryMarshal.Write(_pushBytes, in push);
        rd.ComputeListSetPushConstant(cl, _pushBytes, GroundCoverLayout.CullPushConstantBytes);
        uint totalCells = stage == 1u ? gridSide * gridSide : 1u;
        uint groups = Math.Max(1u, (totalCells + 63u) / 64u);
        rd.ComputeListDispatch(cl, groups, 1u, 1u);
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
        u0.AddId(_nearestSamplerRid);
        u0.AddId(srcDepthRd);
        var u1 = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 1 };
        u1.AddId(dstDepthRd);
        return UniformSetCacheRD.GetCache(_depthCopyShaderRid, 0, new Godot.Collections.Array<RDUniform> { u0, u1 });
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

    private static Rid ResolveTextureRd(RenderingDevice rd, Texture? tex, Rid fallbackRd)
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
        Rid rdRid = RenderingServer.TextureGetRdTexture(rsRid, false);
        return rdRid.IsValid && rd.TextureIsValid(rdRid) ? rdRid : fallbackRd;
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

            var rasterState = new RDPipelineRasterizationState
            {
                CullMode = RenderingDevice.PolygonCullMode.Disabled,
                FrontFace = RenderingDevice.PolygonFrontFace.CounterClockwise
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
                RenderingDevice.RenderPrimitive.Triangles,
                rasterState,
                msState,
                dsState,
                blendState);

            if (!_renderPipeRid.IsValid)
            {
                GD.PrintErr("GroundCoverCompositorEffect: RenderPipelineCreate failed.");
                return false;
            }
            _cachedFbFormat = fbFormat;
        }

        return true;
    }

    private bool TryInitializeRd(RenderingDevice rd)
    {
        _rd = rd;

        if (!TryCompileCompute(rd, GroundCoverLayout.CullShaderPath, "ground_cover_cull", out _cullShaderRid, out _cullPipeRid))
        {
            return false;
        }
        if (!TryCompileComputeFromSource(rd, DepthCopyComputeGlsl, "ground_cover_depth_copy", out _depthCopyShaderRid, out _depthCopyPipeRid))
        {
            return false;
        }
        if (!TryCompileGraphicsShader(rd, GroundCoverLayout.IndirectVertexShaderPath, GroundCoverLayout.IndirectFragmentShaderPath, "ground_cover_indirect", out _renderShaderRid))
        {
            return false;
        }

        _linearSamplerRid = rd.SamplerCreate(new RDSamplerState
        {
            MinFilter = RenderingDevice.SamplerFilter.Linear,
            MagFilter = RenderingDevice.SamplerFilter.Linear,
            RepeatU = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatW = RenderingDevice.SamplerRepeatMode.ClampToEdge
        });
        _nearestSamplerRid = rd.SamplerCreate(new RDSamplerState
        {
            MinFilter = RenderingDevice.SamplerFilter.Nearest,
            MagFilter = RenderingDevice.SamplerFilter.Nearest,
            RepeatU = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatW = RenderingDevice.SamplerRepeatMode.ClampToEdge
        });
        _atlasSamplerRid = rd.SamplerCreate(new RDSamplerState
        {
            MinFilter = RenderingDevice.SamplerFilter.Linear,
            MagFilter = RenderingDevice.SamplerFilter.Linear,
            MipFilter = RenderingDevice.SamplerFilter.Linear,
            RepeatU = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatW = RenderingDevice.SamplerRepeatMode.ClampToEdge
        });

        _fallbackR8Rid = CreateFallback2d(rd, RenderingDevice.DataFormat.R8Unorm, new byte[] { 0 });
        _fallbackRgba8Rid = CreateFallback2d(rd, RenderingDevice.DataFormat.R8G8B8A8Unorm, new byte[] { 0, 255, 0, 0 });
        _fallbackVegDensityRid = CreateFallback2d(rd, RenderingDevice.DataFormat.R8G8B8A8Unorm, new byte[] { 0, 0, 0, 0 });
        _fallbackR16fRid = CreateFallback2d(rd, RenderingDevice.DataFormat.R16G16B16A16Sfloat, new byte[8]);
        _fallbackFlow3dRid = CreateFallback3d(rd);

        GroundCoverAtlasGpuData atlas = GroundCoverAtlasLibrary.LoadOrFallback();
        _foliageAlbedoArrRid = atlas.CreateAlbedoArray(rd);
        _foliageNormalArrRid = atlas.CreateNormalArray(rd);
        _foliageOrmtArrRid = atlas.CreateOrmtArray(rd);
        if (!_foliageAlbedoArrRid.IsValid || !_foliageNormalArrRid.IsValid || !_foliageOrmtArrRid.IsValid)
        {
            GD.PrintErr("GroundCoverCompositorEffect: failed to create 8-layer botanical Texture2DArray RIDs.");
            return false;
        }

        BuildSharedGeometryBuffers(rd);

        _frameUboRid = rd.UniformBufferCreate(GroundCoverLayout.FrameUboBytes, new byte[GroundCoverLayout.FrameUboBytes]);
        byte[] indirectInit = GroundCoverLayout.BuildInitialIndirectBufferBytes();
        _indirectSsboRid = rd.StorageBufferCreate(
            GroundCoverLayout.IndirectBufferBytes,
            indirectInit,
            RenderingDevice.StorageBufferUsage.Indirect);
        _instanceSsboRid = rd.StorageBufferCreate(
            (uint)(GroundCoverLayout.MaxVisibleInstances * GroundCoverLayout.InstanceStrideBytes));

        _rdInitialized = true;
        return true;
    }

    private void BuildSharedGeometryBuffers(RenderingDevice rd)
    {
        var verts = new GroundCoverVertex[GroundCoverLayout.TotalVertexCount];
        var indices = new uint[GroundCoverLayout.TotalIndexCount];

        // Cmd 0 (vertices 0..34, indices 0..74): 5 opaque 3-segment curved tapered Valais steppe grass/weed blades per tuft
        // Zero alpha-test discard in Cmd 0; each blade has 3 left/right rows + 1 pointed apex tip = 7 verts, 5 tris (15 indices).
        float[] bladeAz = { 0.05f, 1.31f, 2.55f, 3.84f, 5.10f };
        float[] bladeCrownR = { 0.03f, 0.085f, 0.05f, 0.11f, 0.07f };
        float[] bladeTangOff = { -0.02f, 0.03f, -0.03f, 0.02f, 0.015f };
        float[] bladeHeightMul = { 0.84f, 1.08f, 0.95f, 1.18f, 0.88f };
        float[] bladeArchReach = { 0.22f, 0.28f, 0.25f, 0.31f, 0.23f };
        float[] bladeBaseHalfW = { 0.020f, 0.023f, 0.019f, 0.022f, 0.020f };
        float[] segT = { 0.00f, 0.35f, 0.70f, 1.00f };
        float[] segY = { 0.00f, 0.19f, 0.34f, 0.42f };
        float[] segR = { 0.00f, 0.22f, 0.60f, 1.00f };
        float[] segWidthMul = { 1.00f, 0.78f, 0.44f, 0.00f };
        float[] segUpW = { 0.62f, 0.76f, 0.86f, 0.90f };
        float[] segOutW = { 0.78f, 0.65f, 0.51f, 0.43f };

        for (int b = 0; b < GroundCoverLayout.Cmd0BladesPerTuft; b++)
        {
            float az = bladeAz[b];
            Vector3 outDir = new(MathF.Cos(az), 0f, MathF.Sin(az));
            Vector3 right = Vector3.Up.Cross(outDir).Normalized();
            Vector3 crownBase = outDir * bladeCrownR[b] + right * bladeTangOff[b];
            float hMul = bladeHeightMul[b];
            float arch = bladeArchReach[b];
            float bw = bladeBaseHalfW[b];
            float bladePhase = b / (float)GroundCoverLayout.Cmd0BladesPerTuft;
            int vBase = GroundCoverLayout.Cmd0VertexOffset + b * 7;

            for (int row = 0; row < 3; row++)
            {
                float t = segT[row];
                float vCoord = 1.0f - t;
                float hw = bw * segWidthMul[row];
                Vector3 center = crownBase + outDir * (segR[row] * arch) + new Vector3(0f, segY[row] * hMul, 0f);
                Vector3 nMid = (Vector3.Up * segUpW[row] + outDir * segOutW[row]).Normalized();
                Vector3 nL = (nMid - right * 0.22f).Normalized();
                Vector3 nR = (nMid + right * 0.22f).Normalized();

                Vector3 pL = center - right * hw;
                Vector3 pR = center + right * hw;
                verts[vBase + row * 2 + 0] = new GroundCoverVertex
                {
                    Px = pL.X, Py = pL.Y, Pz = pL.Z,
                    Nx = nL.X, Ny = nL.Y, Nz = nL.Z,
                    U = 0.0f, V = vCoord, Tip = t, CardPhase = bladePhase
                };
                verts[vBase + row * 2 + 1] = new GroundCoverVertex
                {
                    Px = pR.X, Py = pR.Y, Pz = pR.Z,
                    Nx = nR.X, Ny = nR.Y, Nz = nR.Z,
                    U = 1.0f, V = vCoord, Tip = t, CardPhase = bladePhase
                };
            }

            // Pointed tapered apex vertex (row 3)
            Vector3 tipCenter = crownBase + outDir * (segR[3] * arch) + new Vector3(0f, segY[3] * hMul, 0f);
            Vector3 nTip = (Vector3.Up * segUpW[3] + outDir * segOutW[3]).Normalized();
            verts[vBase + 6] = new GroundCoverVertex
            {
                Px = tipCenter.X, Py = tipCenter.Y, Pz = tipCenter.Z,
                Nx = nTip.X, Ny = nTip.Y, Nz = nTip.Z,
                U = 0.5f, V = 0.0f, Tip = 1.0f, CardPhase = bladePhase
            };

            int iBase = GroundCoverLayout.Cmd0FirstIndex + b * 15;
            uint lv = (uint)(b * 7);
            // Lower quad (rows 0->1)
            indices[iBase + 0] = lv + 0; indices[iBase + 1] = lv + 1; indices[iBase + 2] = lv + 2;
            indices[iBase + 3] = lv + 1; indices[iBase + 4] = lv + 3; indices[iBase + 5] = lv + 2;
            // Upper quad (rows 1->2)
            indices[iBase + 6] = lv + 2; indices[iBase + 7] = lv + 3; indices[iBase + 8] = lv + 4;
            indices[iBase + 9] = lv + 3; indices[iBase + 10] = lv + 5; indices[iBase + 11] = lv + 4;
            // Pointed tip triangle (row 2 -> apex 6)
            indices[iBase + 12] = lv + 4; indices[iBase + 13] = lv + 5; indices[iBase + 14] = lv + 6;
        }

        // Cmd 1 (vertices 35..54, local indices 0..19 with vertexOffset=35, indices 75..104):
        // 3 upright flared branchlet cards + 2 angled canopy umbrella cards (28 deg pitch) = 20 verts, 30 indices
        float[] cardAngles = { 0.0f, MathF.PI / 3.0f, 2.0f * MathF.PI / 3.0f };
        float[] cardHalfWidths = { 0.66f, 0.72f, 0.64f };
        float[] cardHeights = { 1.10f, 1.22f, 1.04f };
        float[] cardTilts = { 0.15f, -0.17f, 0.13f };

        for (int c = 0; c < 3; c++)
        {
            float a = cardAngles[c];
            float ca = MathF.Cos(a);
            float sa = MathF.Sin(a);
            Vector3 right = new(ca, 0f, sa);
            Vector3 perp = new(-sa, 0f, ca); // Up x perp == right
            float hw = cardHalfWidths[c];
            float h = cardHeights[c];
            float tilt = cardTilts[c];
            float phase = c / 5.0f;

            Vector3 nBot = (Vector3.Up * 0.78f + perp * 0.62f).Normalized();
            Vector3 nTop = (Vector3.Up * 0.90f + perp * 0.44f).Normalized();

            int vBase = GroundCoverLayout.Cmd1VertexOffset + c * 4;
            Vector3 p0 = -right * (hw * 0.80f);
            Vector3 p1 = right * (hw * 0.80f);
            Vector3 p2 = -right * (hw * 1.08f) + perp * tilt + new Vector3(0f, h, 0f);
            Vector3 p3 = right * (hw * 1.08f) + perp * tilt + new Vector3(0f, h, 0f);

            verts[vBase + 0] = new GroundCoverVertex { Px = p0.X, Py = p0.Y, Pz = p0.Z, Nx = nBot.X, Ny = nBot.Y, Nz = nBot.Z, U = 0f, V = 1f, Tip = 0.05f, CardPhase = phase };
            verts[vBase + 1] = new GroundCoverVertex { Px = p1.X, Py = p1.Y, Pz = p1.Z, Nx = nBot.X, Ny = nBot.Y, Nz = nBot.Z, U = 1f, V = 1f, Tip = 0.05f, CardPhase = phase };
            verts[vBase + 2] = new GroundCoverVertex { Px = p2.X, Py = p2.Y, Pz = p2.Z, Nx = nTop.X, Ny = nTop.Y, Nz = nTop.Z, U = 0f, V = 0f, Tip = 1.00f, CardPhase = phase };
            verts[vBase + 3] = new GroundCoverVertex { Px = p3.X, Py = p3.Y, Pz = p3.Z, Nx = nTop.X, Ny = nTop.Y, Nz = nTop.Z, U = 1f, V = 0f, Tip = 1.00f, CardPhase = phase };

            uint lv0 = (uint)(c * 4);
            int iBase = GroundCoverLayout.Cmd1FirstIndex + c * 6;
            indices[iBase + 0] = lv0 + 0;
            indices[iBase + 1] = lv0 + 1;
            indices[iBase + 2] = lv0 + 2;
            indices[iBase + 3] = lv0 + 1;
            indices[iBase + 4] = lv0 + 3;
            indices[iBase + 5] = lv0 + 2;
        }

        // 2 angled crown umbrella cards (28 deg pitch from horizontal) so elevated/cockpit cameras see solid branching crowns
        float[] crownAngles = { MathF.PI / 6.0f, 2.0f * MathF.PI / 3.0f + 0.15f };
        float[] crownCentersY = { 0.68f, 0.78f };
        float pitchRad = 28.0f * MathF.PI / 180.0f;
        float cosPitch = MathF.Cos(pitchRad);
        float sinPitch = MathF.Sin(pitchRad);

        for (int k = 0; k < 2; k++)
        {
            int c = 3 + k;
            float a = crownAngles[k];
            float ca = MathF.Cos(a);
            float sa = MathF.Sin(a);
            Vector3 right = new(ca, 0f, sa);
            Vector3 perp = new(-sa, 0f, ca);
            // Card plane tilts 28 deg from horizontal; slopeDir goes from lower-outer to upper-inner crown
            Vector3 slopeDir = (-perp * cosPitch + Vector3.Up * sinPitch).Normalized();
            Vector3 nCrown = (Vector3.Up * cosPitch + perp * sinPitch).Normalized();
            float hw = 0.66f;
            float halfChord = 0.56f;
            Vector3 center = new(0f, crownCentersY[k], 0f);
            float phase = c / 5.0f;

            Vector3 p0 = center - right * hw - slopeDir * halfChord;
            Vector3 p1 = center + right * hw - slopeDir * halfChord;
            Vector3 p2 = center - right * hw + slopeDir * halfChord;
            Vector3 p3 = center + right * hw + slopeDir * halfChord;

            int vBase = GroundCoverLayout.Cmd1VertexOffset + c * 4;
            // Sample upper leafy crown region (V in [0.02..0.72]) to avoid showing bare ground trunk horizontally
            verts[vBase + 0] = new GroundCoverVertex { Px = p0.X, Py = p0.Y, Pz = p0.Z, Nx = nCrown.X, Ny = nCrown.Y, Nz = nCrown.Z, U = 0f, V = 0.72f, Tip = 0.52f, CardPhase = phase };
            verts[vBase + 1] = new GroundCoverVertex { Px = p1.X, Py = p1.Y, Pz = p1.Z, Nx = nCrown.X, Ny = nCrown.Y, Nz = nCrown.Z, U = 1f, V = 0.72f, Tip = 0.52f, CardPhase = phase };
            verts[vBase + 2] = new GroundCoverVertex { Px = p2.X, Py = p2.Y, Pz = p2.Z, Nx = nCrown.X, Ny = nCrown.Y, Nz = nCrown.Z, U = 0f, V = 0.02f, Tip = 0.96f, CardPhase = phase };
            verts[vBase + 3] = new GroundCoverVertex { Px = p3.X, Py = p3.Y, Pz = p3.Z, Nx = nCrown.X, Ny = nCrown.Y, Nz = nCrown.Z, U = 1f, V = 0.02f, Tip = 0.96f, CardPhase = phase };

            uint lv0 = (uint)(c * 4);
            int iBase = GroundCoverLayout.Cmd1FirstIndex + c * 6;
            indices[iBase + 0] = lv0 + 0;
            indices[iBase + 1] = lv0 + 1;
            indices[iBase + 2] = lv0 + 2;
            indices[iBase + 3] = lv0 + 1;
            indices[iBase + 4] = lv0 + 3;
            indices[iBase + 5] = lv0 + 2;
        }

        // Cmd 2 (vertices 55..62, local indices 0..7 with vertexOffset=55, indices 105..140):
        // 8-vertex, 12-triangle angular limestone/ironstone scree wedge with deep buried base (Py in [-0.42, +0.26])
        Vector3[] rockPos =
        {
            new(-0.32f, -0.42f, -0.22f),
            new(+0.30f, -0.40f, -0.26f),
            new(+0.34f, -0.42f, +0.24f),
            new(-0.28f, -0.38f, +0.28f),
            new(-0.20f, +0.14f, -0.14f),
            new(+0.18f, +0.22f, -0.16f),
            new(+0.22f, +0.16f, +0.15f),
            new(-0.14f, +0.26f, +0.12f)
        };
        uint[] rockTris =
        {
            // 4 angular sides (8 tris, outward CCW winding)
            0, 5, 4,  0, 1, 5,
            1, 6, 5,  1, 2, 6,
            2, 7, 6,  2, 3, 7,
            3, 4, 7,  3, 0, 4,
            // Top ridge (2 tris, +Y outward)
            4, 6, 7,  4, 5, 6,
            // Deep base cap (2 tris, -Y outward)
            0, 2, 1,  0, 3, 2
        };
        Vector3 rockCenter = new(0f, -0.10f, 0f);
        var rockNormals = new Vector3[8];
        for (int t = 0; t < rockTris.Length; t += 3)
        {
            uint ia = rockTris[t + 0];
            uint ib = rockTris[t + 1];
            uint ic = rockTris[t + 2];
            Vector3 fn = (rockPos[ib] - rockPos[ia]).Cross(rockPos[ic] - rockPos[ia]);
            Vector3 triCenter = (rockPos[ia] + rockPos[ib] + rockPos[ic]) / 3f;
            if (fn.Dot(triCenter - rockCenter) < 0f)
            {
                fn = -fn;
            }
            if (fn.LengthSquared() > 1e-8f)
            {
                fn = fn.Normalized();
                rockNormals[ia] += fn;
                rockNormals[ib] += fn;
                rockNormals[ic] += fn;
            }
        }
        for (int v = 0; v < 8; v++)
        {
            Vector3 p = rockPos[v];
            Vector3 n = rockNormals[v].LengthSquared() > 1e-6f ? rockNormals[v].Normalized() : Vector3.Up;
            float tip = Math.Clamp((p.Y + 0.42f) / 0.68f, 0f, 1f);
            verts[GroundCoverLayout.Cmd2VertexOffset + v] = new GroundCoverVertex
            {
                Px = p.X,
                Py = p.Y,
                Pz = p.Z,
                Nx = n.X,
                Ny = n.Y,
                Nz = n.Z,
                U = p.X + 0.5f,
                V = p.Z + 0.5f,
                Tip = tip,
                CardPhase = 0f
            };
        }
        for (int i = 0; i < rockTris.Length; i++)
        {
            indices[GroundCoverLayout.Cmd2FirstIndex + i] = rockTris[i];
        }

        byte[] vBytes = MemoryMarshal.AsBytes(verts.AsSpan()).ToArray();
        byte[] iBytes = MemoryMarshal.AsBytes(indices.AsSpan()).ToArray();

        _vertexBufferRid = rd.VertexBufferCreate((uint)vBytes.Length, vBytes);
        _indexBufferRid = rd.IndexBufferCreate((uint)GroundCoverLayout.TotalIndexCount, RenderingDevice.IndexBufferFormat.Uint32, iBytes);

        var attrs = new Godot.Collections.Array<RDVertexAttribute>
        {
            new() { Binding = 0, Location = 0, Offset = 0, Format = RenderingDevice.DataFormat.R32G32B32Sfloat, Stride = GroundCoverLayout.VertexStrideBytes, Frequency = RenderingDevice.VertexFrequency.Vertex },
            new() { Binding = 0, Location = 1, Offset = 12, Format = RenderingDevice.DataFormat.R32G32B32Sfloat, Stride = GroundCoverLayout.VertexStrideBytes, Frequency = RenderingDevice.VertexFrequency.Vertex },
            new() { Binding = 0, Location = 2, Offset = 24, Format = RenderingDevice.DataFormat.R32G32Sfloat, Stride = GroundCoverLayout.VertexStrideBytes, Frequency = RenderingDevice.VertexFrequency.Vertex },
            new() { Binding = 0, Location = 3, Offset = 32, Format = RenderingDevice.DataFormat.R32G32Sfloat, Stride = GroundCoverLayout.VertexStrideBytes, Frequency = RenderingDevice.VertexFrequency.Vertex }
        };
        _vertexFormatId = rd.VertexFormatCreate(attrs);
        _vertexArrayRid = rd.VertexArrayCreate((uint)GroundCoverLayout.TotalVertexCount, _vertexFormatId, new Godot.Collections.Array<Rid> { _vertexBufferRid });
        _indexArrayRid = rd.IndexArrayCreate(_indexBufferRid, 0u, (uint)GroundCoverLayout.TotalIndexCount);
    }

    private Rid GetCullUniformSet(
        Rid baseDemRd,
        Rid outerDemRd,
        Rid baseMaskRd,
        Rid outerMaskRd,
        Rid bldgExclRd,
        Rid deltaRd0,
        Rid deltaRd1,
        Rid deltaRd2,
        Rid deltaRd3,
        Rid surfaceRd,
        Rid vegDensityRd)
    {
        var u0 = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 0 };
        u0.AddId(_frameUboRid);
        var u1 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 1 };
        u1.AddId(_indirectSsboRid);
        var u2 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 2 };
        u2.AddId(_instanceSsboRid);
        var u3 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 3 };
        u3.AddId(_linearSamplerRid);
        u3.AddId(baseDemRd);
        var u4 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 4 };
        u4.AddId(_linearSamplerRid);
        u4.AddId(outerDemRd);
        var u5 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 5 };
        u5.AddId(_linearSamplerRid);
        u5.AddId(baseMaskRd);
        var u6 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 6 };
        u6.AddId(_linearSamplerRid);
        u6.AddId(outerMaskRd);
        var u7 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 7 };
        u7.AddId(_linearSamplerRid);
        u7.AddId(bldgExclRd);
        var u8 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 8 };
        u8.AddId(_linearSamplerRid);
        u8.AddId(deltaRd0);
        var u9 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 9 };
        u9.AddId(_linearSamplerRid);
        u9.AddId(surfaceRd);
        var u10 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 10 };
        u10.AddId(_linearSamplerRid);
        u10.AddId(deltaRd1);
        var u11 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 11 };
        u11.AddId(_linearSamplerRid);
        u11.AddId(deltaRd2);
        var u12 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 12 };
        u12.AddId(_linearSamplerRid);
        u12.AddId(deltaRd3);
        var u13 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 13 };
        u13.AddId(_linearSamplerRid);
        u13.AddId(vegDensityRd);

        return UniformSetCacheRD.GetCache(
            _cullShaderRid,
            0,
            new Godot.Collections.Array<RDUniform> { u0, u1, u2, u3, u4, u5, u6, u7, u8, u9, u10, u11, u12, u13 });
    }

    private Rid GetRenderUniformSet(Rid flowRd, Rid skyViewRd, Rid surfaceRd, Rid opaqueDepthRd)
    {
        var u0 = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 0 };
        u0.AddId(_frameUboRid);
        var u1 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 1 };
        u1.AddId(_instanceSsboRid);
        var u2 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 2 };
        u2.AddId(_linearSamplerRid);
        u2.AddId(flowRd);
        var u3 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 3 };
        u3.AddId(_linearSamplerRid);
        u3.AddId(skyViewRd);
        var u4 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 4 };
        u4.AddId(_linearSamplerRid);
        u4.AddId(surfaceRd);
        var u5 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 5 };
        u5.AddId(_atlasSamplerRid);
        u5.AddId(_foliageAlbedoArrRid);
        var u6 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 6 };
        u6.AddId(_atlasSamplerRid);
        u6.AddId(_foliageNormalArrRid);
        var u7 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 7 };
        u7.AddId(_atlasSamplerRid);
        u7.AddId(_foliageOrmtArrRid);
        var u8 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 8 };
        u8.AddId(_nearestSamplerRid);
        u8.AddId(opaqueDepthRd);

        return UniformSetCacheRD.GetCache(_renderShaderRid, 0, new Godot.Collections.Array<RDUniform> { u0, u1, u2, u3, u4, u5, u6, u7, u8 });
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
            GD.PrintErr($"GroundCoverCompositorEffect: SPIR-V compile error in '{debugName}': {spirv.CompileErrorCompute}");
            return false;
        }
        shaderRid = rd.ShaderCreateFromSpirV(spirv, debugName);
        if (!shaderRid.IsValid)
        {
            GD.PrintErr($"GroundCoverCompositorEffect: ShaderCreateFromSpirV failed for '{debugName}'");
            return false;
        }
        pipeRid = rd.ComputePipelineCreate(shaderRid);
        if (!pipeRid.IsValid)
        {
            GD.PrintErr($"GroundCoverCompositorEffect: ComputePipelineCreate failed for '{debugName}'");
            return false;
        }
        return true;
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
            GD.PrintErr($"GroundCoverCompositorEffect: missing compute shader '{resPath}'");
            return false;
        }

        using var rdSrc = new RDShaderSource
        {
            Language = RenderingDevice.ShaderLanguage.Glsl,
            SourceCompute = source
        };
        using RDShaderSpirV spirv = rd.ShaderCompileSpirVFromSource(rdSrc, allowCache: true);
        if (!string.IsNullOrEmpty(spirv.CompileErrorCompute))
        {
            GD.PrintErr($"GroundCoverCompositorEffect: SPIR-V compile error in '{resPath}': {spirv.CompileErrorCompute}");
            return false;
        }

        shaderRid = rd.ShaderCreateFromSpirV(spirv, debugName);
        if (!shaderRid.IsValid)
        {
            GD.PrintErr($"GroundCoverCompositorEffect: ShaderCreateFromSpirV failed for '{resPath}'");
            return false;
        }
        pipeRid = rd.ComputePipelineCreate(shaderRid);
        if (!pipeRid.IsValid)
        {
            GD.PrintErr($"GroundCoverCompositorEffect: ComputePipelineCreate failed for '{resPath}'");
            return false;
        }
        return true;
    }

    private static bool TryCompileGraphicsShader(
        RenderingDevice rd,
        string vertResPath,
        string fragResPath,
        string debugName,
        out Rid shaderRid)
    {
        shaderRid = new Rid();
        string vertSrc = ComputeShaderLoader.LoadGlslSource(vertResPath);
        string fragSrc = ComputeShaderLoader.LoadGlslSource(fragResPath);
        if (string.IsNullOrWhiteSpace(vertSrc) || string.IsNullOrWhiteSpace(fragSrc))
        {
            GD.PrintErr($"GroundCoverCompositorEffect: missing graphics shader '{vertResPath}' or '{fragResPath}'");
            return false;
        }

        using var rdSrc = new RDShaderSource
        {
            Language = RenderingDevice.ShaderLanguage.Glsl,
            SourceVertex = vertSrc,
            SourceFragment = fragSrc
        };
        using RDShaderSpirV spirv = rd.ShaderCompileSpirVFromSource(rdSrc, allowCache: true);
        if (!string.IsNullOrEmpty(spirv.CompileErrorVertex))
        {
            GD.PrintErr($"GroundCoverCompositorEffect: vertex SPIR-V error in '{vertResPath}': {spirv.CompileErrorVertex}");
            return false;
        }
        if (!string.IsNullOrEmpty(spirv.CompileErrorFragment))
        {
            GD.PrintErr($"GroundCoverCompositorEffect: fragment SPIR-V error in '{fragResPath}': {spirv.CompileErrorFragment}");
            return false;
        }

        shaderRid = rd.ShaderCreateFromSpirV(spirv, debugName);
        if (!shaderRid.IsValid)
        {
            GD.PrintErr($"GroundCoverCompositorEffect: ShaderCreateFromSpirV failed for '{debugName}'");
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

    private static Rid CreateFallback3d(RenderingDevice rd)
    {
        var texFmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type3D,
            Format = RenderingDevice.DataFormat.R16G16B16A16Sfloat,
            Width = 1,
            Height = 1,
            Depth = 1,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit
        };
        return rd.TextureCreate(texFmt, new RDTextureView(), new Godot.Collections.Array<byte[]> { new byte[8] });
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

        ulong tCull = 0, tDraw = 0, tEnd = 0;
        for (uint i = 0; i < count; i++)
        {
            string name = rd.GetCapturedTimestampName(i);
            switch (name)
            {
                case "Cut13f3b_GcCullStart": tCull = rd.GetCapturedTimestampGpuTime(i); break;
                case "Cut13f3b_GcDrawStart": tDraw = rd.GetCapturedTimestampGpuTime(i); break;
                case "Cut13f3b_GcEnd": tEnd = rd.GetCapturedTimestampGpuTime(i); break;
            }
        }
        if (tCull > 0 && tDraw >= tCull && tEnd >= tDraw)
        {
            _lastSampledTimestampFrame = tsFrame;
            LastCullGpuMs = (tDraw - tCull) / 1_000_000.0;
            LastDrawGpuMs = (tEnd - tDraw) / 1_000_000.0;
        }
    }

    public void DisposeRdResources()
    {
        _rdInitialized = false;
        Enabled = false;
        GroundCoverActive = false;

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
        GroundCoverActive = false;
        ScheduleDisposeCapturedRids();
    }

    protected override void Dispose(bool disposing)
    {
        _rdInitialized = false;
        GroundCoverActive = false;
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

        otherRids = new List<Rid>(27)
        {
            _renderPipeRid,
            _cullPipeRid,
            _depthCopyPipeRid,
            _renderShaderRid,
            _cullShaderRid,
            _depthCopyShaderRid,
            _opaqueDepthCopyRid,
            _vertexArrayRid,
            _indexArrayRid,
            _vertexBufferRid,
            _indexBufferRid,
            _frameUboRid,
            _indirectSsboRid,
            _instanceSsboRid,
            _linearSamplerRid,
            _nearestSamplerRid,
            _atlasSamplerRid,
            _fallbackR8Rid,
            _fallbackRgba8Rid,
            _fallbackVegDensityRid,
            _fallbackR16fRid,
            _fallbackFlow3dRid,
            _foliageAlbedoArrRid,
            _foliageNormalArrRid,
            _foliageOrmtArrRid
        };

        _renderPipeRid = new Rid();
        _cullPipeRid = new Rid();
        _depthCopyPipeRid = new Rid();
        _renderShaderRid = new Rid();
        _cullShaderRid = new Rid();
        _depthCopyShaderRid = new Rid();
        _opaqueDepthCopyRid = new Rid();
        _opaqueDepthCopySize = Vector2I.Zero;
        _vertexArrayRid = new Rid();
        _indexArrayRid = new Rid();
        _vertexBufferRid = new Rid();
        _indexBufferRid = new Rid();
        _frameUboRid = new Rid();
        _indirectSsboRid = new Rid();
        _instanceSsboRid = new Rid();
        _linearSamplerRid = new Rid();
        _nearestSamplerRid = new Rid();
        _atlasSamplerRid = new Rid();
        _fallbackR8Rid = new Rid();
        _fallbackRgba8Rid = new Rid();
        _fallbackVegDensityRid = new Rid();
        _fallbackR16fRid = new Rid();
        _fallbackFlow3dRid = new Rid();
        _foliageAlbedoArrRid = new Rid();
        _foliageNormalArrRid = new Rid();
        _foliageOrmtArrRid = new Rid();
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
