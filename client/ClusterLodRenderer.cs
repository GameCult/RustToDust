using System;
using System.IO;
using System.Runtime.InteropServices;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Runtime GPU-driven cluster-LOD renderer (cut-vg3, Option A: Stock Godot 4.9 Indirect MultiMesh +
/// <see cref="Texture2Drd"/> vertex pulling + 2-phase Reverse-Z Hi-Z via <see cref="ClusterHiZCompositorEffect"/>
/// + native 4-cascade <see cref="DirectionalLight3D"/> shadows).
/// </summary>
public sealed partial class ClusterLodRenderer : Node3D
{
    public const string CullPhase1ShaderPath = "res://shaders/clod_cull_phase1.glsl";
    public const string CliffMaterialShaderPath = "res://shaders/clod_cluster_cliff.gdshader";

    public const int MaxMainVisibleClusters = 16_384;
    public const int MaxShadowVisibleClusters = 8_192;
    public const int MaxCandidateOccludedClusters = 16_384;
    public const int DummyMeshVertexCount = 372; // 124 tris * 3 verts (non-indexed)
    public const int PageAtlasWidthTexels = 8192; // 8192 * 8B (RGBA16UI) = 65536B (exact 1 page per row)

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct GpuClodCluster
    {
        public Vector4 Sphere;       // xyz = center, w = radius
        public Vector4 ParentSphere; // xyz = parentCenter, w = parentRadius
        public Vector4 Errors;       // x = error, y = parentError (1e35 for root), z = isRoot, w = lodLevel
        public uint PageId;          // logical page ID (translated to atlasSlot via PageResidentBuf)
        public uint PageDataOffsetTexels;
        public uint TriCount;
        public uint PackedMetaW;     // materialId | (vertCount << 8) | (clodFlags << 16)
        public uint ParentGroupIdx;  // 0xFFFFFFFF if root
        public uint OwnGroupIdx;     // 0xFFFFFFFF if leaf
        public uint Pad0;
        public uint Pad1;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct CullPhase1Ubo
    {
        public Vector4 PrevVp0, PrevVp1, PrevVp2, PrevVp3;
        public Vector4 Frustum0, Frustum1, Frustum2, Frustum3, Frustum4, Frustum5;
        public Vector4 CamPosAndNear;
        public Vector4 LodParams;    // x = pxPerM, y = mainErrPx, z = shadowErrPx, w = shadowMaxDistM
        public uint ClusterCount;
        public uint MaxMainInstances;
        public uint MaxShadowInstances;
        public uint MaxCandidateOccluded;
        public uint HasPrevHiZ;
        public uint HiZWidth;
        public uint HiZHeight;
        public uint HiZMipCount;
        public Vector4 PrevCamPos;
        public uint PageCount;
        public uint GroupCount;
        public uint FeedbackGroupOffsetWords;
        public uint FeedbackEnabled;
    }

    private readonly struct FrameDispatchParams
    {
        public readonly Vector4 Frustum0, Frustum1, Frustum2, Frustum3, Frustum4, Frustum5;
        public readonly Vector3 CamPos;
        public readonly float NearM;
        public readonly float PxPerMeterAtUnitDist;
        public readonly float MainErrorBudgetPx;
        public readonly float ShadowErrorBudgetPx;
        public readonly float ShadowMaxDistM;

        public FrameDispatchParams(
            Vector4 f0, Vector4 f1, Vector4 f2, Vector4 f3, Vector4 f4, Vector4 f5,
            Vector3 camPos, float nearM, float pxPerM, float mainErrPx, float shadowErrPx, float shadowMaxDistM)
        {
            Frustum0 = f0; Frustum1 = f1; Frustum2 = f2; Frustum3 = f3; Frustum4 = f4; Frustum5 = f5;
            CamPos = camPos;
            NearM = nearM;
            PxPerMeterAtUnitDist = pxPerM;
            MainErrorBudgetPx = mainErrPx;
            ShadowErrorBudgetPx = shadowErrPx;
            ShadowMaxDistM = shadowMaxDistM;
        }
    }

    private static readonly uint CullPhase1UboBytes = (uint)Marshal.SizeOf<CullPhase1Ubo>();
    private static readonly int GpuClusterBytes = Marshal.SizeOf<GpuClodCluster>();

    private readonly bool _isHeadless;
    private readonly byte[] _cullUboBytes = new byte[CullPhase1UboBytes];
    private readonly byte[] _mode0PushBytes = new byte[16];
    private readonly byte[] _mode1PushBytes = new byte[16];
    private readonly byte[] _mode2PushBytes = new byte[16];
    private readonly ClusterPageCache _pageCache = new();

    private Camera3D? _camera;
    private Viewport? _viewport;
    private ClusterHiZCompositorEffect? _hiZEffect;

    private ArrayMesh? _dummyMesh;
    private ShaderMaterial? _cliffMat;
    private Texture2Drd? _pageAtlasTex2dRd;

    private Rid _mainMmRid;
    private Rid _shadowMmRid;
    private Rid _mainInstRid;
    private Rid _shadowInstRid;
    private bool _multiMeshesAllocated;

    // Render-thread owned RD resources
    private RenderingDevice? _rd;
    private bool _rdInitialized;
    private bool _rdFailed;
    private Rid _cullShaderRid;
    private Rid _cullPipeRid;
    private Rid _cullUboRid;
    private Rid _nearestMipSamplerRid;
    private Rid _fallbackHiZRid;
    private Rid _dummyPageAtlasRd;

    private Rid _mainCmdRd;
    private Rid _mainBufRd;
    private Rid _shadowCmdRd;
    private Rid _shadowBufRd;

    private Rid _clusterDescSsboRd;
    private Rid _candidateOccludedSsboRd;
    private int _uploadedClusterCount;
    private int _uploadedPageCount;
    private int _uploadedGroupCount;

    private ClusterLodAsset? _asset;
    private string? _loadedClodPath;
    private bool _isActive;
    private bool _framePreDrawConnected;
    private float _mainErrorBudgetPx = 1.0f;
    private float _shadowErrorBudgetPx = 4.0f;
    private float _shadowMaxDistM = 280f;

    public bool IsActive => _isActive && _asset is not null && !_rdFailed && !_isHeadless;
    public int LoadedClusterCount => _asset?.ClusterCount ?? 0;
    public int LoadedPageCount => _asset?.PageCount ?? 0;
    public int PinnedPageCount => _pageCache.PinnedPageCount;
    public int ResidentPageCount => _pageCache.ResidentPageCount;
    public int PendingIoCount => _pageCache.PendingIoCount;
    public int EvictionCount => _pageCache.EvictionCount;
    public int MaxAtlasSlots => _pageCache.MaxAtlasSlots;
    public bool SynchronousStreaming { get; set; }

    public ClusterLodRenderer()
    {
        _isHeadless = string.Equals(DisplayServer.GetName(), "headless", StringComparison.OrdinalIgnoreCase);
        BitConverter.TryWriteBytes(_mode0PushBytes.AsSpan(0, 4), 0u);
        BitConverter.TryWriteBytes(_mode1PushBytes.AsSpan(0, 4), 1u);
        BitConverter.TryWriteBytes(_mode2PushBytes.AsSpan(0, 4), 2u);
    }

    public void ConfigureCacheBudgetForTest(int maxAtlasSlots)
    {
        _pageCache.ConfigureCacheBudgetForTest(maxAtlasSlots);
        if (_asset is not null && !_isHeadless && !_rdFailed && RenderingServer.GetRenderingDevice() is not null)
        {
            UploadAssetToGpu(_asset);
            RenderingServer.ForceSync();
        }
    }

    public void FlushPendingPagesSync()
    {
        if (!_isActive || _asset is null || _rdFailed || _isHeadless || RenderingServer.GetRenderingDevice() is null)
        {
            return;
        }
        if (!TryComputeCameraCutParams(out System.Numerics.Vector3 camPos, out float pxPerM, out float nearM))
        {
            return;
        }
        float budgetPx = _mainErrorBudgetPx;
        RenderingServer.CallOnRenderThread(Callable.From(() =>
        {
            if (_rdInitialized && !_rdFailed && _rd is not null && _pageCache.IsMounted)
            {
                _pageCache.FlushPagesForCameraSync(_rd, camPos, pxPerM, nearM, budgetPx);
            }
        }));
        RenderingServer.ForceSync();
    }

    public void Bind(Camera3D camera, Viewport? viewport, ClusterHiZCompositorEffect? hiZEffect)
    {
        _camera = camera;
        _viewport = viewport;
        _hiZEffect = hiZEffect;
    }

    public void ApplyGraphicsSettings(GraphicsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _mainErrorBudgetPx = settings.TerrainQuality switch
        {
            TerrainQuality.Medium => 1.5f,
            TerrainQuality.Ultra => 0.75f,
            _ => 1.0f
        };
        _shadowErrorBudgetPx = settings.TerrainQuality switch
        {
            TerrainQuality.Medium => 5.0f,
            TerrainQuality.Ultra => 3.0f,
            _ => 4.0f
        };
        _shadowMaxDistM = GraphicsSettings.GetAtmosphereQualityConfig(settings.TerrainQuality).MaxShadowDistM;
    }

    public void ResetTemporalHistory()
    {
        _hiZEffect?.ResetTemporalHistory();
    }

    public override void _Ready()
    {
        if (_isHeadless || RenderingServer.GetRenderingDevice() is null)
        {
            return;
        }
        EnsureRenderingServerObjects();
        if (!_framePreDrawConnected && RenderingServer.Singleton is not null)
        {
            RenderingServer.Singleton.FramePreDraw += OnFramePreDraw;
            _framePreDrawConnected = true;
        }
    }

    public override void _ExitTree()
    {
        if (_framePreDrawConnected && RenderingServer.Singleton is not null)
        {
            RenderingServer.Singleton.FramePreDraw -= OnFramePreDraw;
            _framePreDrawConnected = false;
        }
        SetActive(false);
        CleanupResources();
    }

    public void SetActive(bool active)
    {
        _isActive = active && _asset is not null && !_rdFailed && !_isHeadless;
        if (_mainInstRid.IsValid)
        {
            RenderingServer.InstanceSetVisible(_mainInstRid, _isActive);
        }
        if (_shadowInstRid.IsValid)
        {
            RenderingServer.InstanceSetVisible(_shadowInstRid, _isActive);
        }
        _hiZEffect?.SetClusterActive(_isActive);
    }

    public bool TryMountClodFile(
        string clodPath,
        TerrainRenderer terrain,
        AtmosphereSystem atmosphere,
        float elapsedSeconds)
    {
        if (_isHeadless || _rdFailed || RenderingServer.GetRenderingDevice() is null)
        {
            SetActive(false);
            return false;
        }

        if (string.IsNullOrWhiteSpace(clodPath) || !File.Exists(clodPath))
        {
            SetActive(false);
            return false;
        }

        EnsureRenderingServerObjects();

        if (!string.Equals(_loadedClodPath, clodPath, StringComparison.OrdinalIgnoreCase) || _asset is null)
        {
            try
            {
                ClusterLodAsset loaded = ClusterLodAsset.Open(clodPath);
                _asset = loaded;
                _loadedClodPath = clodPath;
                UploadAssetToGpu(loaded);
            }
            catch (Exception ex)
            {
                GD.PrintErr($"ClusterLodRenderer: failed to load '{clodPath}': {ex.Message}");
                _asset = null;
                _loadedClodPath = null;
                SetActive(false);
                return false;
            }
        }

        SyncCliffMaterialAndHiZBinding(terrain, atmosphere, elapsedSeconds);
        SetActive(true);
        return IsActive;
    }

    public void SyncCliffMaterialAndHiZBinding(TerrainRenderer terrain, AtmosphereSystem atmosphere, float elapsedSeconds)
    {
        if (_asset is null || _cliffMat is null)
        {
            return;
        }

        TerrainPbrAssets? pbr = terrain.PbrAssets;
        if (pbr is not null)
        {
            _cliffMat.SetShaderParameter("u_pbr_albedo_arr", pbr.AlbedoArray);
            _cliffMat.SetShaderParameter("u_pbr_normal_arr", pbr.NormalArray);
            _cliffMat.SetShaderParameter("u_pbr_ormh_arr", pbr.OrmhArray);
            if (pbr.LayerMeanLinearRgb.Length >= 7)
            {
                Vector3 m0 = pbr.LayerMeanLinearRgb[0];
                Vector3 m1 = pbr.LayerMeanLinearRgb[1];
                Vector3 m2 = pbr.LayerMeanLinearRgb[2];
                Vector3 m6 = pbr.LayerMeanLinearRgb[6];
                _cliffMat.SetShaderParameter("u_layer_means_0", new Vector4(m0.X, m0.Y, m0.Z, 1f));
                _cliffMat.SetShaderParameter("u_layer_means_1", new Vector4(m1.X, m1.Y, m1.Z, 1f));
                _cliffMat.SetShaderParameter("u_layer_means_2", new Vector4(m2.X, m2.Y, m2.Z, 1f));
                _cliffMat.SetShaderParameter("u_layer_means_6", new Vector4(m6.X, m6.Y, m6.Z, 1f));
            }
            if (pbr.LayerWorldScales.Length >= 7)
            {
                _cliffMat.SetShaderParameter("u_layer_world_scales", new Vector4(
                    pbr.LayerWorldScales[0],
                    pbr.LayerWorldScales[1],
                    pbr.LayerWorldScales[2],
                    pbr.LayerWorldScales[6]));
            }
        }

        if (terrain.SionSurfaceTex is not null)
        {
            _cliffMat.SetShaderParameter("u_surface_tex", terrain.SionSurfaceTex);
        }
        if (terrain.SionMaskTex is not null)
        {
            _cliffMat.SetShaderParameter("u_base_mask_tex", terrain.SionMaskTex);
        }
        _cliffMat.SetShaderParameter("u_map_size_meters", terrain.MapSizeMeters);

        _shadowMaxDistM = atmosphere.Sun is not null && GodotObject.IsInstanceValid(atmosphere.Sun)
            ? atmosphere.Sun.DirectionalShadowMaxDistance
            : _shadowMaxDistM;

        if (_hiZEffect is not null)
        {
            AtmosphereLutBaker.BakedAtmosphere? baked = atmosphere.CurrentBaked;
            WeatherState weather = atmosphere.CurrentVisualWeather;
            Vector4 weatherSurface = new(
                weather.SurfaceWetness,
                weather.SnowCover,
                weather.GetSnowLineWorldY(),
                elapsedSeconds);

            Vector3 bMin = new(_asset.Header.BoundsMin.X, _asset.Header.BoundsMin.Y, _asset.Header.BoundsMin.Z);
            Vector3 bSize = new(
                _asset.Header.BoundsMax.X - _asset.Header.BoundsMin.X,
                _asset.Header.BoundsMax.Y - _asset.Header.BoundsMin.Y,
                _asset.Header.BoundsMax.Z - _asset.Header.BoundsMin.Z);

            _hiZEffect.UpdateClusterBinding(b =>
            {
                b.Active = true;
                b.ClusterCount = _asset.ClusterCount;
                b.MaxCandidateOccluded = MaxCandidateOccludedClusters;
                b.BoundsMin = bMin;
                b.BoundsSize = bSize;
                b.PbrAssets = pbr;
                b.SkyViewTex = baked?.SkyViewTexture;
                b.SurfaceTex = terrain.SionSurfaceTex;
                b.BaseMaskTex = terrain.SionMaskTex;
                b.SunDir = atmosphere.LiveSunDirection;
                b.SunEnergy = atmosphere.LiveSunEnergy;
                b.SunColor = atmosphere.LiveSunColor;
                b.HorizonElevRad = baked?.HorizonElevationRad ?? -0.0124f;
                b.SkyExposure = atmosphere.LiveSkyExposure;
                b.NightFactor = atmosphere.NightFactor;
                b.WeatherSurface = weatherSurface;
                b.MapSizeMeters = terrain.MapSizeMeters;
                b.ElapsedTime = elapsedSeconds;
            });
        }
    }

    private void EnsureRenderingServerObjects()
    {
        if (_multiMeshesAllocated)
        {
            return;
        }

        // 1. Dummy non-indexed 372-vertex ArrayMesh (124 tris max)
        var verts = new Vector3[DummyMeshVertexCount];
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = verts;
        _dummyMesh = new ArrayMesh();
        _dummyMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);

        Shader cliffShader = GD.Load<Shader>(CliffMaterialShaderPath)
            ?? throw new InvalidOperationException($"ClusterLodRenderer: failed to load '{CliffMaterialShaderPath}'.");
        _cliffMat = new ShaderMaterial { Shader = cliffShader };
        _pageAtlasTex2dRd = new Texture2Drd();
        _cliffMat.SetShaderParameter("u_page_atlas", _pageAtlasTex2dRd);

        // 2-4. Exact MultiMesh setup sequence (Soul Fix #2):
        //      SetMesh BEFORE AllocateData; NEVER call SetVisibleInstances/SetTransform/SetBuffer after allocation!
        var initialBounds = new Aabb(new Vector3(-2000f, -500f, -2000f), new Vector3(4000f, 2000f, 4000f));

        _mainMmRid = RenderingServer.MultimeshCreate();
        RenderingServer.MultimeshSetMesh(_mainMmRid, _dummyMesh.GetRid());
        RenderingServer.MultimeshAllocateData(
            _mainMmRid,
            MaxMainVisibleClusters,
            RenderingServer.MultimeshTransformFormat.Transform3D,
            colorFormat: false,
            customDataFormat: true,
            useIndirect: true);
        RenderingServer.MultimeshSetCustomAabb(_mainMmRid, initialBounds);

        _shadowMmRid = RenderingServer.MultimeshCreate();
        RenderingServer.MultimeshSetMesh(_shadowMmRid, _dummyMesh.GetRid());
        RenderingServer.MultimeshAllocateData(
            _shadowMmRid,
            MaxShadowVisibleClusters,
            RenderingServer.MultimeshTransformFormat.Transform3D,
            colorFormat: false,
            customDataFormat: true,
            useIndirect: true);
        RenderingServer.MultimeshSetCustomAabb(_shadowMmRid, initialBounds);

        Rid scenarioRid = GetWorld3D()?.Scenario ?? new Rid();

        _mainInstRid = RenderingServer.InstanceCreate();
        RenderingServer.InstanceSetBase(_mainInstRid, _mainMmRid);
        if (scenarioRid.IsValid)
        {
            RenderingServer.InstanceSetScenario(_mainInstRid, scenarioRid);
        }
        RenderingServer.InstanceGeometrySetMaterialOverride(_mainInstRid, _cliffMat.GetRid());
        RenderingServer.InstanceGeometrySetCastShadowsSetting(_mainInstRid, RenderingServer.ShadowCastingSetting.Off);
        RenderingServer.InstanceSetVisible(_mainInstRid, false);

        _shadowInstRid = RenderingServer.InstanceCreate();
        RenderingServer.InstanceSetBase(_shadowInstRid, _shadowMmRid);
        if (scenarioRid.IsValid)
        {
            RenderingServer.InstanceSetScenario(_shadowInstRid, scenarioRid);
        }
        RenderingServer.InstanceGeometrySetMaterialOverride(_shadowInstRid, _cliffMat.GetRid());
        RenderingServer.InstanceGeometrySetCastShadowsSetting(_shadowInstRid, RenderingServer.ShadowCastingSetting.ShadowsOnly);
        RenderingServer.InstanceSetVisible(_shadowInstRid, false);

        _multiMeshesAllocated = true;

        // Initialize RD resources + bind valid dummy 4096x1 RGBA32UI page atlas before first draw
        RenderingServer.CallOnRenderThread(Callable.From(RenderThreadInitBaseResources));
    }

    private void UploadAssetToGpu(ClusterLodAsset asset)
    {
        Vector3 bMin = new(asset.Header.BoundsMin.X, asset.Header.BoundsMin.Y, asset.Header.BoundsMin.Z);
        Vector3 bMax = new(asset.Header.BoundsMax.X, asset.Header.BoundsMax.Y, asset.Header.BoundsMax.Z);
        Vector3 bSize = bMax - bMin;
        var boundsAabb = new Aabb(bMin, bSize);

        if (_mainMmRid.IsValid)
        {
            RenderingServer.MultimeshSetCustomAabb(_mainMmRid, boundsAabb);
        }
        if (_shadowMmRid.IsValid)
        {
            RenderingServer.MultimeshSetCustomAabb(_shadowMmRid, boundsAabb);
        }
        if (_cliffMat is not null)
        {
            _cliffMat.SetShaderParameter("u_bounds_min", bMin);
            _cliffMat.SetShaderParameter("u_bounds_size", bSize);
        }

        // Pack 80-byte cluster descriptors (logical PageId + DAG group indices; dynamic pages stream on demand)
        int clusterCount = asset.ClusterCount;
        var gpuClusters = new GpuClodCluster[clusterCount];
        uint clodFlagsByte = asset.Header.Flags & 0xFFu;
        ReadOnlySpan<ClodCluster> srcClusters = asset.Clusters;
        ReadOnlySpan<uint> parentGroups = asset.ClusterParentGroupIndices;
        ReadOnlySpan<uint> ownGroups = asset.ClusterOwnGroupIndices;
        for (int i = 0; i < clusterCount; i++)
        {
            ref readonly ClodCluster c = ref srcClusters[i];
            float parentErr = c.IsRoot ? 1e35f : c.ParentError;
            uint packedMetaW = (uint)c.MaterialId | ((uint)c.VertexCount << 8) | (clodFlagsByte << 16);
            gpuClusters[i] = new GpuClodCluster
            {
                Sphere = new Vector4(c.SphereCenter.X, c.SphereCenter.Y, c.SphereCenter.Z, c.SphereRadius),
                ParentSphere = new Vector4(c.ParentSphereCenter.X, c.ParentSphereCenter.Y, c.ParentSphereCenter.Z, c.ParentSphereRadius),
                Errors = new Vector4(c.Error, parentErr, c.IsRoot ? 1f : 0f, c.LodLevel),
                PageId = c.PageId,
                PageDataOffsetTexels = (uint)(c.PageDataOffset >> 3),
                TriCount = c.TriangleCount,
                PackedMetaW = packedMetaW,
                ParentGroupIdx = parentGroups[i],
                OwnGroupIdx = ownGroups[i],
                Pad0 = 0u,
                Pad1 = 0u
            };
        }
        byte[] clusterBytes = new byte[clusterCount * GpuClusterBytes];
        MemoryMarshal.AsBytes(gpuClusters.AsSpan()).CopyTo(clusterBytes);

        RenderingServer.CallOnRenderThread(Callable.From(() => RenderThreadUploadAsset(asset, clusterBytes, clusterCount)));
    }

    private bool TryComputeCameraCutParams(out System.Numerics.Vector3 camPos, out float pxPerM, out float nearM)
    {
        camPos = default;
        pxPerM = 720f;
        nearM = 0.05f;
        if (_camera is null || !GodotObject.IsInstanceValid(_camera) || !_camera.IsInsideTree())
        {
            return false;
        }
        Viewport? vp = _viewport;
        if (vp is null || !GodotObject.IsInstanceValid(vp))
        {
            return false;
        }
        Vector2I vpSize = vp is SubViewport subVp
            ? subVp.Size
            : (Vector2I)vp.GetVisibleRect().Size;
        if (vpSize.X < 2 || vpSize.Y < 2)
        {
            return false;
        }
        Vector3 gp = _camera.GlobalPosition;
        camPos = new System.Numerics.Vector3(gp.X, gp.Y, gp.Z);
        nearM = MathF.Max(0.01f, _camera.Near);
        float tanHalfFov = MathF.Tan(Mathf.DegToRad(_camera.Fov) * 0.5f);
        pxPerM = (vpSize.Y * 0.5f) / MathF.Max(1e-4f, tanHalfFov);
        return true;
    }

    private void OnFramePreDraw()
    {
        if (!_isActive || _asset is null || _rdFailed || _isHeadless || RenderingServer.GetRenderingDevice() is null)
        {
            return;
        }
        if (_camera is null || !GodotObject.IsInstanceValid(_camera) || !_camera.IsInsideTree())
        {
            return;
        }

        Viewport? vp = _viewport;
        if (vp is null || !GodotObject.IsInstanceValid(vp))
        {
            return;
        }
        if (vp is SubViewport sv)
        {
            if (sv.RenderTargetUpdateMode == SubViewport.UpdateMode.Disabled)
            {
                return;
            }
            if (sv.Size.X < 2 || sv.Size.Y < 2)
            {
                return;
            }
        }
        Vector2I vpSize = vp is SubViewport subVp
            ? subVp.Size
            : (Vector2I)vp.GetVisibleRect().Size;
        if (vpSize.X < 2 || vpSize.Y < 2)
        {
            return;
        }

        float aspect = (float)vpSize.X / vpSize.Y;
        float fovDeg = _camera.Fov;
        float nearM = MathF.Max(0.01f, _camera.Near);
        float farM = MathF.Max(nearM + 1f, _camera.Far);

        Projection rawProj = Projection.CreatePerspective(fovDeg, aspect, nearM, farM, flipFov: false);
        Projection revProj = ClusterHiZCompositorEffect.BuildVulkanReverseZProj(rawProj);
        Projection viewProj = revProj * new Projection(_camera.GlobalTransform.AffineInverse());

        ExtractFrustumPlanes(viewProj, out Vector4 f0, out Vector4 f1, out Vector4 f2, out Vector4 f3, out Vector4 f4, out Vector4 f5);

        float tanHalfFov = MathF.Tan(Mathf.DegToRad(fovDeg) * 0.5f);
        float pxPerM = (vpSize.Y * 0.5f) / MathF.Max(1e-4f, tanHalfFov);

        var frameParams = new FrameDispatchParams(
            f0, f1, f2, f3, f4, f5,
            _camera.GlobalPosition,
            nearM,
            pxPerM,
            _mainErrorBudgetPx,
            _shadowErrorBudgetPx,
            _shadowMaxDistM);

        RenderingServer.CallOnRenderThread(Callable.From(() => RenderThreadDispatchPhase1(frameParams)));
    }

    private void RenderThreadInitBaseResources()
    {
        if (_rdInitialized || _rdFailed)
        {
            return;
        }

        RenderingDevice? rd = RenderingServer.GetRenderingDevice();
        if (rd is null)
        {
            _rdFailed = true;
            return;
        }
        _rd = rd;

        if (!TryCompileComputeFromFile(rd, CullPhase1ShaderPath, "clod_cull_phase1", out _cullShaderRid, out _cullPipeRid))
        {
            _rdFailed = true;
            return;
        }

        _cullUboRid = rd.UniformBufferCreate(CullPhase1UboBytes);
        _candidateOccludedSsboRd = rd.StorageBufferCreate((uint)((1 + MaxCandidateOccludedClusters) * 4));

        _nearestMipSamplerRid = rd.SamplerCreate(new RDSamplerState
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

        // 1x1 R32Sfloat fallback Hi-Z (0.0 = far plane in Reverse-Z, never occludes)
        var fbHiZFmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = RenderingDevice.DataFormat.R32Sfloat,
            Width = 1,
            Height = 1,
            Depth = 1,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit
        };
        _fallbackHiZRid = rd.TextureCreate(fbHiZFmt, new RDTextureView(), new Godot.Collections.Array<byte[]> { new byte[4] });

        // Valid dummy 8192x1 RGBA16UI page atlas bound to Texture2Drd before first draw (never DEFAULT_RD_TEXTURE_WHITE)
        var dummyAtlasFmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = RenderingDevice.DataFormat.R16G16B16A16Uint,
            Width = PageAtlasWidthTexels,
            Height = 1,
            Depth = 1,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit
        };
        _dummyPageAtlasRd = rd.TextureCreate(dummyAtlasFmt, new RDTextureView(), new Godot.Collections.Array<byte[]> { new byte[PageAtlasWidthTexels * 8] });
        if (_pageAtlasTex2dRd is not null && _dummyPageAtlasRd.IsValid)
        {
            _pageAtlasTex2dRd.TextureRdRid = _dummyPageAtlasRd;
        }

        // Cache indirect MultiMesh RD RIDs on the render thread
        _mainCmdRd = RenderingServer.MultimeshGetCommandBufferRdRid(_mainMmRid);
        _mainBufRd = RenderingServer.MultimeshGetBufferRdRid(_mainMmRid);
        _shadowCmdRd = RenderingServer.MultimeshGetCommandBufferRdRid(_shadowMmRid);
        _shadowBufRd = RenderingServer.MultimeshGetBufferRdRid(_shadowMmRid);

        if (!_mainCmdRd.IsValid || !_mainBufRd.IsValid || !_shadowCmdRd.IsValid || !_shadowBufRd.IsValid)
        {
            GD.PrintErr("ClusterLodRenderer: failed to obtain indirect MultiMesh RD buffer RIDs.");
            _rdFailed = true;
            return;
        }

        _rdInitialized = true;
    }

    private void RenderThreadUploadAsset(ClusterLodAsset asset, byte[] clusterBytes, int clusterCount)
    {
        if (!_rdInitialized)
        {
            RenderThreadInitBaseResources();
        }
        if (_rdFailed || _rd is null)
        {
            return;
        }

        if (_clusterDescSsboRd.IsValid)
        {
            _rd.FreeRid(_clusterDescSsboRd);
            _clusterDescSsboRd = new Rid();
        }
        if (_pageAtlasTex2dRd is not null && _dummyPageAtlasRd.IsValid)
        {
            _pageAtlasTex2dRd.TextureRdRid = _dummyPageAtlasRd;
        }

        _clusterDescSsboRd = _rd.StorageBufferCreate((uint)clusterBytes.Length, clusterBytes);
        bool cacheOk = _pageCache.MountAsset(_rd, asset);
        if (!_clusterDescSsboRd.IsValid || !cacheOk || !_pageCache.PageAtlasTexRd.IsValid)
        {
            GD.PrintErr("ClusterLodRenderer: failed to upload cluster descriptors or mount ClusterPageCache.");
            _rdFailed = true;
            return;
        }

        if (_pageAtlasTex2dRd is not null)
        {
            _pageAtlasTex2dRd.TextureRdRid = _pageCache.PageAtlasTexRd;
        }
        _uploadedClusterCount = clusterCount;
        _uploadedPageCount = asset.PageCount;
        _uploadedGroupCount = asset.DagGroupCount;

        if (_hiZEffect is not null)
        {
            Rid descRd = _clusterDescSsboRd;
            Rid candRd = _candidateOccludedSsboRd;
            Rid atlasRd = _pageCache.PageAtlasTexRd;
            Rid pageResRd = _pageCache.PageResidentSsboRd;
            int pageCount = asset.PageCount;
            _hiZEffect.UpdateClusterBinding(b =>
            {
                b.ClusterDescSsboRd = descRd;
                b.CandidateOccludedSsboRd = candRd;
                b.PageAtlasTexRd = atlasRd;
                b.PageResidentSsboRd = pageResRd;
                b.PageCount = pageCount;
            });
            _hiZEffect.ResetTemporalHistory();
        }
    }

    private void RenderThreadDispatchPhase1(FrameDispatchParams p)
    {
        if (!_rdInitialized || _rdFailed || _rd is null || _uploadedClusterCount <= 0 || !_pageCache.IsMounted)
        {
            return;
        }
        if (!_clusterDescSsboRd.IsValid || !_mainCmdRd.IsValid || !_mainBufRd.IsValid || !_shadowCmdRd.IsValid || !_shadowBufRd.IsValid)
        {
            return;
        }

        if (SynchronousStreaming)
        {
            _pageCache.FlushPagesForCameraSync(
                _rd,
                new System.Numerics.Vector3(p.CamPos.X, p.CamPos.Y, p.CamPos.Z),
                p.PxPerMeterAtUnitDist,
                p.NearM,
                p.MainErrorBudgetPx);
        }

        _pageCache.BeginFrame(_rd, out Rid feedbackSsboRd, out int ringIdx, out bool feedbackEnabled);
        if (!feedbackSsboRd.IsValid)
        {
            return;
        }

        bool hasPrevHiZ = false;
        Rid prevHiZRd = _fallbackHiZRid;
        Vector2I hiZSize = new(1, 1);
        int hiZMips = 1;
        Projection prevVp = Projection.Identity;
        Vector3 prevCamPos = p.CamPos;

        if (_hiZEffect is not null &&
            _hiZEffect.TryGetPrevHiZState(out Rid candHiZ, out Vector2I candSize, out int candMips, out Projection candVp, out Vector3 candCamPos) &&
            _rd.TextureIsValid(candHiZ))
        {
            hasPrevHiZ = true;
            prevHiZRd = candHiZ;
            hiZSize = candSize;
            hiZMips = candMips;
            prevVp = candVp;
            prevCamPos = candCamPos;
        }

        var ubo = new CullPhase1Ubo
        {
            PrevVp0 = prevVp.X,
            PrevVp1 = prevVp.Y,
            PrevVp2 = prevVp.Z,
            PrevVp3 = prevVp.W,
            Frustum0 = p.Frustum0,
            Frustum1 = p.Frustum1,
            Frustum2 = p.Frustum2,
            Frustum3 = p.Frustum3,
            Frustum4 = p.Frustum4,
            Frustum5 = p.Frustum5,
            CamPosAndNear = new Vector4(p.CamPos.X, p.CamPos.Y, p.CamPos.Z, p.NearM),
            LodParams = new Vector4(p.PxPerMeterAtUnitDist, p.MainErrorBudgetPx, p.ShadowErrorBudgetPx, p.ShadowMaxDistM),
            ClusterCount = (uint)_uploadedClusterCount,
            MaxMainInstances = MaxMainVisibleClusters,
            MaxShadowInstances = MaxShadowVisibleClusters,
            MaxCandidateOccluded = MaxCandidateOccludedClusters,
            HasPrevHiZ = hasPrevHiZ ? 1u : 0u,
            HiZWidth = (uint)hiZSize.X,
            HiZHeight = (uint)hiZSize.Y,
            HiZMipCount = (uint)hiZMips,
            PrevCamPos = new Vector4(prevCamPos.X, prevCamPos.Y, prevCamPos.Z, 0f),
            PageCount = (uint)_uploadedPageCount,
            GroupCount = (uint)_uploadedGroupCount,
            FeedbackGroupOffsetWords = (uint)_pageCache.PageBitsetWordCount,
            FeedbackEnabled = feedbackEnabled ? 1u : 0u
        };
        MemoryMarshal.Write(_cullUboBytes.AsSpan(0, (int)CullPhase1UboBytes), in ubo);
        _rd.BufferUpdate(_cullUboRid, 0u, CullPhase1UboBytes, _cullUboBytes);

        var u0 = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 0 };
        u0.AddId(_cullUboRid);
        var u1 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 1 };
        u1.AddId(_clusterDescSsboRd);
        var u2 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 2 };
        u2.AddId(_mainCmdRd);
        var u3 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 3 };
        u3.AddId(_mainBufRd);
        var u4 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 4 };
        u4.AddId(_shadowCmdRd);
        var u5 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 5 };
        u5.AddId(_shadowBufRd);
        var u6 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 6 };
        u6.AddId(_candidateOccludedSsboRd);
        var u7 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 7 };
        u7.AddId(_nearestMipSamplerRid);
        u7.AddId(prevHiZRd);
        var u8 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 8 };
        u8.AddId(_pageCache.PageResidentSsboRd);
        var u9 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 9 };
        u9.AddId(_pageCache.GroupResidentSsboRd);
        var u10 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 10 };
        u10.AddId(feedbackSsboRd);

        Rid uSet = UniformSetCacheRD.GetCache(
            _cullShaderRid,
            0,
            new Godot.Collections.Array<RDUniform> { u0, u1, u2, u3, u4, u5, u6, u7, u8, u9, u10 });

        uint groups = (uint)((_uploadedClusterCount + 63) / 64);

        long cl = _rd.ComputeListBegin();
        _rd.ComputeListBindComputePipeline(cl, _cullPipeRid);
        _rd.ComputeListBindUniformSet(cl, uSet, 0);

        // Mode 0: reset indirect instance counts & candidate counter (preserving vertexCount=372u)
        _rd.ComputeListSetPushConstant(cl, _mode0PushBytes, (uint)_mode0PushBytes.Length);
        _rd.ComputeListDispatch(cl, 1u, 1u, 1u);

        _rd.ComputeListAddBarrier(cl);

        // Mode 1: evaluate resident DAG cut + frustum + previous-frame Hi-Z + shadow distance + feedback
        _rd.ComputeListSetPushConstant(cl, _mode1PushBytes, (uint)_mode1PushBytes.Length);
        _rd.ComputeListDispatch(cl, Math.Max(1u, groups), 1u, 1u);

        _rd.ComputeListAddBarrier(cl);

        // Mode 2: clamp mainCmd[1], shadowCmd[1], and candCount to hard buffer capacities
        _rd.ComputeListSetPushConstant(cl, _mode2PushBytes, (uint)_mode2PushBytes.Length);
        _rd.ComputeListDispatch(cl, 1u, 1u, 1u);
        _rd.ComputeListEnd();

        if (feedbackEnabled)
        {
            _pageCache.SubmitFeedbackReadback(_rd, ringIdx);
        }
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

    private static bool TryCompileComputeFromFile(RenderingDevice rd, string resPath, string name, out Rid shaderRid, out Rid pipeRid)
    {
        shaderRid = new Rid();
        pipeRid = new Rid();
        using Godot.FileAccess? f = Godot.FileAccess.Open(resPath, Godot.FileAccess.ModeFlags.Read);
        string? src = f?.GetAsText();
        if (string.IsNullOrEmpty(src))
        {
            GD.PrintErr($"ClusterLodRenderer: failed to read '{resPath}'.");
            return false;
        }
        using var glsl = new RDShaderSource { Language = RenderingDevice.ShaderLanguage.Glsl, SourceCompute = src };
        using RDShaderSpirV spirv = rd.ShaderCompileSpirVFromSource(glsl, false);
        if (!string.IsNullOrEmpty(spirv.CompileErrorCompute))
        {
            GD.PrintErr($"ClusterLodRenderer: compute shader '{name}' compile error:\n{spirv.CompileErrorCompute}");
            return false;
        }
        shaderRid = rd.ShaderCreateFromSpirV(spirv, name);
        if (!shaderRid.IsValid)
        {
            GD.PrintErr($"ClusterLodRenderer: ShaderCreateFromSpirV failed for '{name}'.");
            return false;
        }
        pipeRid = rd.ComputePipelineCreate(shaderRid);
        if (!pipeRid.IsValid)
        {
            GD.PrintErr($"ClusterLodRenderer: ComputePipelineCreate failed for '{name}'.");
            rd.FreeRid(shaderRid);
            shaderRid = new Rid();
            return false;
        }
        return true;
    }

    private void CleanupResources()
    {
        if (_pageAtlasTex2dRd is not null)
        {
            _pageAtlasTex2dRd.TextureRdRid = new Rid();
        }
        if (_mainInstRid.IsValid) { RenderingServer.FreeRid(_mainInstRid); _mainInstRid = new Rid(); }
        if (_shadowInstRid.IsValid) { RenderingServer.FreeRid(_shadowInstRid); _shadowInstRid = new Rid(); }
        if (_mainMmRid.IsValid) { RenderingServer.FreeRid(_mainMmRid); _mainMmRid = new Rid(); }
        if (_shadowMmRid.IsValid) { RenderingServer.FreeRid(_shadowMmRid); _shadowMmRid = new Rid(); }
        _multiMeshesAllocated = false;

        if (RenderingServer.GetRenderingDevice() is not null)
        {
            RenderingServer.CallOnRenderThread(Callable.From(RenderThreadDisposeResources));
        }
    }

    private void RenderThreadDisposeResources()
    {
        RenderingDevice? rd = _rd;
        _rd = null;
        _rdInitialized = false;
        if (rd is null)
        {
            return;
        }

        _pageCache.DisposeRdResources(rd);
        if (_cullPipeRid.IsValid) { rd.FreeRid(_cullPipeRid); _cullPipeRid = new Rid(); }
        if (_cullShaderRid.IsValid) { rd.FreeRid(_cullShaderRid); _cullShaderRid = new Rid(); }
        if (_cullUboRid.IsValid) { rd.FreeRid(_cullUboRid); _cullUboRid = new Rid(); }
        if (_nearestMipSamplerRid.IsValid) { rd.FreeRid(_nearestMipSamplerRid); _nearestMipSamplerRid = new Rid(); }
        if (_fallbackHiZRid.IsValid) { rd.FreeRid(_fallbackHiZRid); _fallbackHiZRid = new Rid(); }
        if (_clusterDescSsboRd.IsValid) { rd.FreeRid(_clusterDescSsboRd); _clusterDescSsboRd = new Rid(); }
        if (_candidateOccludedSsboRd.IsValid) { rd.FreeRid(_candidateOccludedSsboRd); _candidateOccludedSsboRd = new Rid(); }
        if (_dummyPageAtlasRd.IsValid) { rd.FreeRid(_dummyPageAtlasRd); _dummyPageAtlasRd = new Rid(); }
    }
}
