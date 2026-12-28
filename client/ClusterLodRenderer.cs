using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

public enum ClusterStreamId
{
    ValereCliffs = 0,
    CityRcga = 1,
    Foliage = 2,
    CityKit = 3,
    RigidSections = 4
}

/// <summary>
/// Multi-stream runtime GPU-driven cluster-LOD renderer (cut-vg3 / cut-vg4a / cut-vg4b2):
/// Stock Godot 4.9 Indirect MultiMesh + shared <see cref="Texture2Drd"/> vertex pulling from a single
/// 256 MiB <see cref="ClusterPageCache"/> + 2-phase Reverse-Z Hi-Z via <see cref="ClusterHiZCompositorEffect"/>
/// (for <see cref="ClusterStreamId.ValereCliffs"/>) + native 4-cascade <see cref="DirectionalLight3D"/> shadows.
/// </summary>
public sealed partial class ClusterLodRenderer : Node3D
{
    public const string CullPhase1ShaderPath = "res://shaders/clod_cull_phase1.glsl";
    public const string CliffMaterialShaderPath = "res://shaders/clod_cluster_cliff.gdshader";
    public const string RcgaMaterialShaderPath = "res://shaders/clod_cluster_rcga.gdshader";
    public const string RcgaShadowShaderPath = "res://shaders/clod_cluster_rcga_shadow.gdshader";
    public const string KitMaterialShaderPath = "res://shaders/clod_cluster_kit.gdshader";
    public const string FoliageCullInstancesShaderPath = "res://shaders/clod_foliage_cull_instances.glsl";
    public const string FoliageCullClustersShaderPath = "res://shaders/clod_foliage_cull_clusters.glsl";
    public const string FoliageMaterialShaderPath = "res://shaders/clod_cluster_foliage.gdshader";
    public const string FoliageOpaqueShaderPath = "res://shaders/clod_cluster_foliage_opaque.gdshader";
    public const string FoliageShadowShaderPath = "res://shaders/clod_cluster_foliage_shadow.gdshader";
    public const string KitCullInstancesShaderPath = "res://shaders/clod_kit_cull_instances.glsl";
    public const string KitCullClustersShaderPath = "res://shaders/clod_kit_cull_clusters.glsl";
    public const string RigidSectionsShaderPath = "res://shaders/clod_cluster_rigid.gdshader";
    public const string RigidSectionsCullInstancesShaderPath = "res://shaders/clod_rigid_cull_instances.glsl";
    public const string RigidSectionsCullClustersShaderPath = "res://shaders/clod_rigid_cull_clusters.glsl";

    public const int MaxMainVisibleClusters = 16_384;
    public const int MaxShadowVisibleClusters = 8_192;
    public const int MaxCandidateOccludedClusters = 16_384;

    public const int RcgaMaxMainVisibleClusters = 131_072;
    public const int RcgaMaxShadowVisibleClusters = 49_152;
    public const int RcgaMaxCandidateOccludedClusters = 65_536;

    public const int FoliageMaxMainInstances = 65_536;
    public const int FoliageMaxFarMainInstances = 131_072;
    public const int FoliageMaxShadowInstances = 65_536;
    public const int FoliageMaxNearTrees = 8_192;
    public const float FoliageCanonicalHeightM = 14.0f;

    public const int CityKitNearMaxMainInstances = 131_072;
    public const int CityKitMaxNearBays = 16_384;
    public const float CityKitFadeStartM = 88f;
    public const float CityKitFadeEndM = 102f;

    public const int RigidSectionsMaxCapacity = RigidSectionTransformTracker.DefaultMaxCapacity;
    public const int RigidSectionsMaxMainInstances = 65_536;
    public const int RigidSectionsMaxShadowInstances = 32_768;
    public const int RigidSectionsMaxNear = 2_048;

    private static readonly Aabb WorldSionAabb = new(new Vector3(-1600f, -100f, -1600f), new Vector3(3200f, 1000f, 3200f));

    public const int DummyMeshVertexCount = 372; // 124 tris * 3 verts (non-indexed)
    public const int FarDummyMeshVertexCount = 96; // 32 tris * 3 verts (non-indexed horizon/shadow proxy)
    public const int PageAtlasWidthTexels = 8192; // 8192 * 8B (RGBA16UI) = 65536B (exact 1 page per row)

    private const int StreamCount = 5;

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
        public Vector4 SunDirAndReach;
        public Vector4 DistErrRamp;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct GpuFoliageTree
    {
        public Vector4 PosScale; // xyz = worldPos, w = scale
        public Vector4 YawMeta;  // x = yawRad, y = tint01, z = windPhase, w = float(archetypeIdx)
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct GpuFoliageArchetype
    {
        public uint RootOffset;
        public uint RootCount;
        public uint ClusterOffset;
        public uint ClusterCount;
        public float CanonCenterY;
        public float CanonRadius;
        public float MaxRootError;
        public float Lod0Tris;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct FoliageCullUbo
    {
        public Vector4 PrevVp0, PrevVp1, PrevVp2, PrevVp3;
        public Vector4 Frustum0, Frustum1, Frustum2, Frustum3, Frustum4, Frustum5;
        public Vector4 CamPosAndNear;
        public Vector4 LodParams;
        public uint TreeCount;
        public uint MaxMainInstances;
        public uint MaxShadowInstances;
        public uint MaxNearTrees;
        public uint MaxArchetypeChunks;
        public uint PageCount;
        public uint GroupCount;
        public uint ArchetypeCount;
        public uint HasPrevHiZ;
        public uint HiZWidth;
        public uint HiZHeight;
        public uint HiZMipCount;
        public Vector4 PrevCamAndCutout;
        public Vector4 SunDirAndReach;
        public uint MaxFarMainInstances;
        public uint Pad0;
        public uint Pad1;
        public uint Pad2;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct GpuKitInstance
    {
        public Vector4 PosYaw;     // xyz = worldPos, w = yawRad
        public Vector4 ScaleBldg;  // x = scaleX, y = scaleY, z = scaleZ (1.0), w = float(bldgId)
        public Vector4 CustomData; // x = zoneR, y = wallPalG, z = shutterAwningB, w = localSlotA
        public uint ArchIdx;
        public uint BldgId;
        public uint ZoneSlotPacked; // zoneIdx | (localSlot << 6)
        public uint Flags;          // bit 0 = flatWallRole
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct GpuKitArchetype
    {
        public uint RootOffset;
        public uint RootCount;
        public uint ClusterOffset;
        public uint ClusterCount;
        public Vector4 CenterRadius; // xyz = canonCenter, w = canonRadius
        public uint HorizonClusterIdx;
        public uint HorizonTriCount;
        public uint Lod0Tris;
        public uint MaxRootErrorBits;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct KitCullUbo
    {
        public Vector4 PrevVp0, PrevVp1, PrevVp2, PrevVp3;
        public Vector4 Frustum0, Frustum1, Frustum2, Frustum3, Frustum4, Frustum5;
        public Vector4 CamPosAndNear;
        public Vector4 LodParams;    // x = pxPerM, y = mainErrPx, z = kitFadeEndM, w = shadowMaxDistM
        public uint BayCount;
        public uint MaxNearMainInstances;
        public uint MaxFarMainInstances;
        public uint MaxNearBays;
        public uint MaxArchetypeChunks;
        public uint PageCount;
        public uint GroupCount;
        public uint ArchetypeCount;
        public uint MaxShadowInstances;
        public uint HasDamageTex;
        public uint DmgTexWidth;
        public uint DmgTexHeight;
        public uint HasPrevHiZ;
        public uint HiZWidth;
        public uint HiZHeight;
        public uint HiZMipCount;
        public Vector4 PrevCamPos;
        public uint HasBldgBounds;
        public uint BldgBoundsWidth;
        public uint BldgBoundsHeight;
        public uint BldgBoundsCount;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct RigidCullUbo
    {
        public Vector4 Frustum0, Frustum1, Frustum2, Frustum3, Frustum4, Frustum5;
        public Vector4 CamPosAndNear;
        public Vector4 LodParams;    // x = pxPerM, y = mainErrPx, z = shadowErrPx, w = shadowMaxDistM
        public uint SectionCount;
        public uint MaxMainInstances;
        public uint MaxShadowInstances;
        public uint MaxNearSections;
        public uint MaxArchetypeChunks;
        public uint PageCount;
        public uint GroupCount;
        public uint ArchetypeCount;
        public uint EnableIndirectMotionVectors;
        public uint Pad0;
        public uint Pad1;
        public uint Pad2;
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
        public readonly float KitFadeEndM;
        public readonly Vector3 SunDir;

        public FrameDispatchParams(
            Vector4 f0, Vector4 f1, Vector4 f2, Vector4 f3, Vector4 f4, Vector4 f5,
            Vector3 camPos, float nearM, float pxPerM, float mainErrPx, float shadowErrPx, float shadowMaxDistM, float kitFadeEndM, Vector3 sunDir)
        {
            Frustum0 = f0; Frustum1 = f1; Frustum2 = f2; Frustum3 = f3; Frustum4 = f4; Frustum5 = f5;
            CamPos = camPos;
            NearM = nearM;
            PxPerMeterAtUnitDist = pxPerM;
            MainErrorBudgetPx = mainErrPx;
            ShadowErrorBudgetPx = shadowErrPx;
            ShadowMaxDistM = shadowMaxDistM;
            KitFadeEndM = kitFadeEndM;
            SunDir = sunDir;
        }
    }

    private sealed class ClusterStream
    {
        public readonly ClusterStreamId Id;
        public readonly string ShaderPath;
        public readonly int MaxMainInstances;
        public readonly int MaxFarMainInstances;
        public readonly int MaxShadowInstances;
        public readonly int MaxCandidateOccluded;
        public readonly bool EnableHiZCulling;
        public readonly bool UseColorFormat;
        public readonly bool PinAllPages;
        public readonly bool IsInstanced;
        public readonly bool EnableIndirectMotionVectors;

        public ShaderMaterial? Material;
        public ShaderMaterial? FarMaterial;
        public ShaderMaterial? ShadowMaterial;
        public ImageTexture? TileBoundsTex;
        public Rid MainMmRid;
        public Rid FarMmRid;
        public Rid ShadowMmRid;
        public Rid MainInstRid;
        public Rid FarInstRid;
        public Rid ShadowInstRid;
        public bool MultiMeshesAllocated;

        // Render-thread owned RD resources
        public Rid MainCmdRd;
        public Rid MainBufRd;
        public Rid FarCmdRd;
        public Rid FarBufRd;
        public Rid ShadowCmdRd;
        public Rid ShadowBufRd;
        public Rid ClusterDescSsboRd;
        public Rid CandidateOccludedSsboRd;
        public int UploadedClusterCount;
        public int UploadedPageCount;
        public int UploadedGroupCount;

        public ClusterLodAsset? Asset;
        public string? LoadedClodPath;
        public bool IsActive;

        public ClusterStream(
            ClusterStreamId id,
            string shaderPath,
            int maxMainInstances,
            int maxShadowInstances,
            int maxCandidateOccluded,
            bool enableHiZCulling,
            bool useColorFormat = false,
            bool pinAllPages = false,
            bool isInstanced = false,
            int maxFarMainInstances = 0,
            bool enableIndirectMotionVectors = false)
        {
            Id = id;
            ShaderPath = shaderPath;
            MaxMainInstances = maxMainInstances;
            MaxFarMainInstances = maxFarMainInstances;
            MaxShadowInstances = maxShadowInstances;
            MaxCandidateOccluded = maxCandidateOccluded;
            EnableHiZCulling = enableHiZCulling;
            UseColorFormat = useColorFormat;
            PinAllPages = pinAllPages;
            IsInstanced = isInstanced;
            EnableIndirectMotionVectors = enableIndirectMotionVectors;
        }
    }

    private static readonly uint CullPhase1UboBytes = (uint)Marshal.SizeOf<CullPhase1Ubo>();
    private static readonly uint FoliageCullUboBytes = (uint)Marshal.SizeOf<FoliageCullUbo>();
    private static readonly uint KitCullUboBytes = (uint)Marshal.SizeOf<KitCullUbo>();
    private static readonly uint RigidCullUboBytes = (uint)Marshal.SizeOf<RigidCullUbo>();
    private static readonly int GpuClusterBytes = Marshal.SizeOf<GpuClodCluster>();
    private static readonly int GpuFoliageTreeBytes = Marshal.SizeOf<GpuFoliageTree>();
    private static readonly int GpuFoliageArchetypeBytes = Marshal.SizeOf<GpuFoliageArchetype>();
    private static readonly int GpuKitInstanceBytes = Marshal.SizeOf<GpuKitInstance>();
    private static readonly int GpuKitArchetypeBytes = Marshal.SizeOf<GpuKitArchetype>();
    private static readonly int GpuRigidInstanceBytes = Marshal.SizeOf<GpuRigidSectionInstance>();

    private readonly bool _isHeadless;
    private readonly byte[] _cullUboBytes = new byte[CullPhase1UboBytes];
    private readonly byte[] _foliageCullUboBytes = new byte[FoliageCullUboBytes];
    private readonly byte[] _kitCullUboBytes = new byte[KitCullUboBytes];
    private readonly byte[] _rigidCullUboBytes = new byte[RigidCullUboBytes];
    private readonly byte[] _mode0PushBytes = new byte[16];
    private readonly byte[] _mode1PushBytes = new byte[16];
    private readonly byte[] _mode2PushBytes = new byte[16];
    private readonly ClusterPageCache _pageCache = new();
    private readonly ClusterStream[] _streams;

    private Camera3D? _camera;
    private Viewport? _viewport;
    private ClusterHiZCompositorEffect? _hiZEffect;
    private AtmosphereSystem? _atmosphere;

    // Shared RS objects
    private ArrayMesh? _dummyMesh;
    private ArrayMesh? _farDummyMesh;
    private Texture2Drd? _pageAtlasTex2dRd;
    private bool _sharedRsAllocated;

    // Shared render-thread owned RD resources
    private RenderingDevice? _rd;
    private bool _rdInitialized;
    private bool _rdFailed;
    private Rid _cullShaderRid;
    private Rid _cullPipeRid;
    private Rid _cullUboRid;
    private Rid _foliageStageAShaderRid;
    private Rid _foliageStageAPipeRid;
    private Rid _foliageStageBShaderRid;
    private Rid _foliageStageBPipeRid;
    private Rid _foliageCullUboRid;
    private Rid _foliageTreeSsboRd;
    private Rid _foliageArchetypeSsboRd;
    private Rid _foliageTreeStateSsboRd;
    private Rid _foliageNearWorklistSsboRd;
    private Rid _foliageStageBDispatchCmdRd;
    private int _foliageUploadedTreeCount;
    private int _foliageMaxArchetypeChunks;
    private int _foliageArchetypeCount;
    private uint _foliageTreeStateBufferBytes;
    private string? _mountedFoliageCatalogHash;
    private SionTreeDestructionState? _lastSyncedDestruction;
    private int _lastSyncedDestructionVersion = -1;

    // CityKit GPU-instanced CLOD stream resources (Cut 2)
    private Rid _kitStageAShaderRid;
    private Rid _kitStageAPipeRid;
    private Rid _kitStageBShaderRid;
    private Rid _kitStageBPipeRid;
    private Rid _kitCullUboRid;
    private Rid _kitBaySsboRd;
    private Rid _kitArchSsboRd;
    private Rid _kitBayStateSsboRd;
    private Rid _kitNearWorklistSsboRd;
    private Rid _kitStageBDispatchCmdRd;
    private Rid _fallbackDamageTexRd;
    private Rid _fallbackBldgBoundsTexRd;
    private int _kitUploadedBayCount;
    private int _kitMaxArchetypeChunks;
    private int _kitArchetypeCount;
    private uint _kitBayStateBufferBytes;
    private uint[] _kitBayStateWords = Array.Empty<uint>();
    private SionCityCatalog? _mountedCityKitCatalog;
    private SionTileMeshStaging.CityKitBatch? _mountedCityKitBatch;
    private WorldCityRenderer? _cityKitWorldCity;
    private ImageTexture? _bldgBoundsTex;
    private SionCityCatalog? _bldgBoundsCatalog;
    private int _bldgBoundsW;
    private int _bldgBoundsH;
    private int _bldgBoundsCount;
    private readonly System.Collections.Generic.List<int> _kitHiddenScratch = new(256);

    // RigidSections dynamic rigid-transform CLOD stream resources (Cut 4b)
    private Rid _rigidStageAShaderRid;
    private Rid _rigidStageAPipeRid;
    private Rid _rigidStageBShaderRid;
    private Rid _rigidStageBPipeRid;
    private Rid _rigidCullUboRid;
    private Rid _rigidInstanceSsboRd;
    private Rid _rigidArchSsboRd;
    private Rid _rigidNearWorklistSsboRd;
    private Rid _rigidStageBDispatchCmdRd;
    private int _rigidUploadedSectionCount;
    private int _rigidMaxArchetypeChunks;
    private int _rigidArchetypeCount;
    private volatile bool _rigidSectionReadyForUpload;
    private readonly object _rigidTrackerLock = new();
    private readonly RigidSectionTransformTracker _rigidTracker = new(RigidSectionsMaxCapacity);
    private bool _rigidPinAllPages = true;

    private Rid _nearestMipSamplerRid;
    private Rid _fallbackHiZRid;
    private Rid _dummyPageAtlasRd;

    private bool _framePreDrawConnected;
    private float _mainErrorBudgetPx = 1.0f;
    private float _shadowErrorBudgetPx = 4.0f;
    private float _shadowMaxDistM = 280f;
    private float _cityKitFadeStartM = CityKitFadeStartM;
    private float _cityKitFadeEndM = CityKitFadeEndM;

    public bool IsActive =>
        !_rdFailed && !_isHeadless && (
            IsStreamActive(ClusterStreamId.ValereCliffs) ||
            IsStreamActive(ClusterStreamId.CityRcga) ||
            IsStreamActive(ClusterStreamId.Foliage) ||
            IsStreamActive(ClusterStreamId.CityKit) ||
            IsStreamActive(ClusterStreamId.RigidSections));

    public long VirtualizedFoliageTriangleCount { get; private set; }
    public int MountedFoliageInstanceCount { get; private set; }
    public int MountedCityKitBayCount { get; private set; }
    public bool SupportsIndirectMotionVectors { get; private set; }
    public int MountedRigidSectionCount { get; private set; }

    public bool IsStreamActive(ClusterStreamId streamId)
    {
        ClusterStream s = _streams[(int)streamId];
        return s.IsActive && s.Asset is not null && !_rdFailed && !_isHeadless;
    }

    public int LoadedClusterCount
    {
        get
        {
            int sum = 0;
            for (int i = 0; i < _streams.Length; i++)
            {
                sum += _streams[i].Asset?.ClusterCount ?? 0;
            }
            return sum;
        }
    }

    public int LoadedPageCount
    {
        get
        {
            int sum = 0;
            for (int i = 0; i < _streams.Length; i++)
            {
                sum += _streams[i].Asset?.PageCount ?? 0;
            }
            return sum;
        }
    }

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

        _streams = new ClusterStream[StreamCount];
        _streams[(int)ClusterStreamId.ValereCliffs] = new ClusterStream(
            ClusterStreamId.ValereCliffs,
            CliffMaterialShaderPath,
            MaxMainVisibleClusters,
            MaxShadowVisibleClusters,
            MaxCandidateOccludedClusters,
            enableHiZCulling: true);
        _streams[(int)ClusterStreamId.CityRcga] = new ClusterStream(
            ClusterStreamId.CityRcga,
            RcgaMaterialShaderPath,
            RcgaMaxMainVisibleClusters,
            RcgaMaxShadowVisibleClusters,
            RcgaMaxCandidateOccludedClusters,
            enableHiZCulling: true);
        _streams[(int)ClusterStreamId.Foliage] = new ClusterStream(
            ClusterStreamId.Foliage,
            FoliageMaterialShaderPath,
            FoliageMaxMainInstances,
            FoliageMaxShadowInstances,
            maxCandidateOccluded: 64,
            enableHiZCulling: true,
            useColorFormat: true,
            pinAllPages: true,
            isInstanced: true,
            maxFarMainInstances: FoliageMaxFarMainInstances);
        _streams[(int)ClusterStreamId.CityKit] = new ClusterStream(
            ClusterStreamId.CityKit,
            KitMaterialShaderPath,
            CityKitNearMaxMainInstances,
            maxShadowInstances: 0,
            maxCandidateOccluded: 64,
            enableHiZCulling: true,
            useColorFormat: true,
            pinAllPages: true,
            isInstanced: true,
            maxFarMainInstances: 0);
        _streams[(int)ClusterStreamId.RigidSections] = new ClusterStream(
            ClusterStreamId.RigidSections,
            RigidSectionsShaderPath,
            RigidSectionsMaxMainInstances,
            RigidSectionsMaxShadowInstances,
            maxCandidateOccluded: 64,
            enableHiZCulling: false,
            useColorFormat: true,
            pinAllPages: true,
            isInstanced: true,
            enableIndirectMotionVectors: true);
    }

    public void ConfigureCacheBudgetForTest(int maxAtlasSlots)
    {
        _pageCache.ConfigureCacheBudgetForTest(maxAtlasSlots);
        if (!_isHeadless && !_rdFailed && RenderingServer.GetRenderingDevice() is not null)
        {
            bool anyMounted = false;
            for (int i = 0; i < _streams.Length; i++)
            {
                if (_streams[i].Asset is { } asset)
                {
                    UploadStreamAssetToGpu(_streams[i], asset);
                    anyMounted = true;
                }
            }
            if (anyMounted)
            {
                RenderingServer.ForceSync();
            }
        }
    }

    public void FlushPendingPagesSync()
    {
        if (!IsActive || _rdFailed || _isHeadless || RenderingServer.GetRenderingDevice() is null)
        {
            return;
        }
        if (!TryComputeCameraCutParams(
            out System.Numerics.Vector3 camPos,
            out float pxPerM,
            out float nearM,
            out System.Numerics.Vector4[] frustumPlanes))
        {
            return;
        }
        float budgetPx = _mainErrorBudgetPx;
        RenderingServer.CallOnRenderThread(Callable.From(() =>
        {
            if (_rdInitialized && !_rdFailed && _rd is not null && _pageCache.IsAnyStreamMounted)
            {
                _pageCache.FlushAllStreamsForCameraSync(_rd, camPos, pxPerM, nearM, budgetPx, frustumPlanes);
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

    public bool ReadDiagnosticStreamCountsSync(out int rcgaMainCmd, out int kitMainCmd, out int cliffsMainCmd)
    {
        int r = 0, k = 0, c = 0;
        bool ok = false;
        if (_isHeadless || _rdFailed || RenderingServer.GetRenderingDevice() is null)
        {
            rcgaMainCmd = 0;
            kitMainCmd = 0;
            cliffsMainCmd = 0;
            return false;
        }
        RenderingServer.CallOnRenderThread(Callable.From(() =>
        {
            if (!_rdInitialized || _rdFailed || _rd is null)
            {
                return;
            }
            static int ReadCount(RenderingDevice rd, Rid cmdRd)
            {
                if (!cmdRd.IsValid) return 0;
                byte[] data = rd.BufferGetData(cmdRd, 0u, 8u);
                return data is { Length: >= 8 } ? BitConverter.ToInt32(data, 4) : 0;
            }
            r = ReadCount(_rd, _streams[(int)ClusterStreamId.CityRcga].MainCmdRd);
            k = ReadCount(_rd, _streams[(int)ClusterStreamId.CityKit].MainCmdRd);
            c = ReadCount(_rd, _streams[(int)ClusterStreamId.ValereCliffs].MainCmdRd);
            ok = true;
        }));
        RenderingServer.ForceSync();
        rcgaMainCmd = r;
        kitMainCmd = k;
        cliffsMainCmd = c;
        return ok;
    }

    public void ApplyGraphicsSettings(GraphicsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        GeometryDetailConfig geom = GraphicsSettings.GetGeometryDetailConfig(settings.GeometryDetail);
        _mainErrorBudgetPx = geom.MainErrorBudgetPx;
        _shadowErrorBudgetPx = geom.ShadowErrorBudgetPx;
        _cityKitFadeStartM = geom.CityKitFadeStartM;
        _cityKitFadeEndM = geom.CityKitFadeEndM;
        _shadowMaxDistM = GraphicsSettings.GetAtmosphereQualityConfig(settings.TerrainQuality).MaxShadowDistM;
        ApplyKitFadeParamsToMountedCityStreams();
    }

    private void ApplyKitFadeParamsToMountedCityStreams()
    {
        ApplyKitFadeParamsToStream(_streams[(int)ClusterStreamId.CityRcga]);
        ApplyKitFadeParamsToStream(_streams[(int)ClusterStreamId.CityKit]);
    }

    private void ApplyKitFadeParamsToStream(ClusterStream stream)
    {
        if (stream.Material is not null)
        {
            stream.Material.SetShaderParameter("u_kit_fade_start_m", _cityKitFadeStartM);
            stream.Material.SetShaderParameter("u_kit_fade_end_m", _cityKitFadeEndM);
        }
        if (stream.Id == ClusterStreamId.CityRcga)
        {
            float fadeStart = _cityKitFadeStartM;
            _hiZEffect?.UpdateRcgaBinding(b => b.KitFadeStartM = fadeStart);
        }
        else if (stream.ShadowMaterial is not null)
        {
            stream.ShadowMaterial.SetShaderParameter("u_kit_fade_start_m", _cityKitFadeStartM);
            stream.ShadowMaterial.SetShaderParameter("u_kit_fade_end_m", _cityKitFadeEndM);
        }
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
        EnsureSharedRenderingServerObjects();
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
        for (int i = 0; i < _streams.Length; i++)
        {
            SetStreamActive((ClusterStreamId)i, active);
        }
    }

    public void SetStreamActive(ClusterStreamId streamId, bool active)
    {
        ClusterStream stream = _streams[(int)streamId];
        stream.IsActive = active && stream.Asset is not null && !_rdFailed && !_isHeadless;
        if (stream.MainInstRid.IsValid)
        {
            RenderingServer.InstanceSetVisible(stream.MainInstRid, stream.IsActive);
        }
        if (stream.FarInstRid.IsValid)
        {
            RenderingServer.InstanceSetVisible(stream.FarInstRid, stream.IsActive);
        }
        if (stream.ShadowInstRid.IsValid)
        {
            RenderingServer.InstanceSetVisible(stream.ShadowInstRid, stream.IsActive);
        }
        if (stream.Id == ClusterStreamId.ValereCliffs && stream.EnableHiZCulling)
        {
            _hiZEffect?.SetCliffActive(stream.IsActive);
        }
        else if (stream.Id == ClusterStreamId.CityRcga && stream.EnableHiZCulling)
        {
            _hiZEffect?.SetRcgaActive(stream.IsActive);
        }
    }

    public bool TryMountClodFile(
        string clodPath,
        TerrainRenderer terrain,
        AtmosphereSystem atmosphere,
        float elapsedSeconds)
    {
        ClusterStream stream = _streams[(int)ClusterStreamId.ValereCliffs];
        if (_isHeadless || _rdFailed || RenderingServer.GetRenderingDevice() is null)
        {
            SetStreamActive(ClusterStreamId.ValereCliffs, false);
            return false;
        }

        if (string.IsNullOrWhiteSpace(clodPath) || !File.Exists(clodPath))
        {
            SetStreamActive(ClusterStreamId.ValereCliffs, false);
            return false;
        }

        EnsureSharedRenderingServerObjects();
        EnsureStreamRenderingServerObjects(stream);

        if (!string.Equals(stream.LoadedClodPath, clodPath, StringComparison.OrdinalIgnoreCase) || stream.Asset is null)
        {
            try
            {
                ClusterLodAsset loaded = ClusterLodAsset.Open(clodPath);
                stream.Asset = loaded;
                stream.LoadedClodPath = clodPath;
                UploadStreamAssetToGpu(stream, loaded);
            }
            catch (Exception ex)
            {
                GD.PrintErr($"ClusterLodRenderer: failed to load '{clodPath}': {ex.Message}");
                stream.Asset = null;
                stream.LoadedClodPath = null;
                SetStreamActive(ClusterStreamId.ValereCliffs, false);
                return false;
            }
        }

        SyncCliffMaterialAndHiZBinding(terrain, atmosphere, elapsedSeconds);
        SetStreamActive(ClusterStreamId.ValereCliffs, true);
        return IsStreamActive(ClusterStreamId.ValereCliffs);
    }

    private void EnsureBuildingBoundsTexture(SionCityCatalog? catalog)
    {
        if (catalog is null || catalog.Buildings.Count == 0)
        {
            return;
        }
        if (ReferenceEquals(_bldgBoundsCatalog, catalog) && _bldgBoundsTex is not null && GodotObject.IsInstanceValid(_bldgBoundsTex))
        {
            return;
        }

        const int texW = 256;
        int bldgCount = catalog.Buildings.Count;
        int texH = Math.Max(1, (bldgCount + texW - 1) / texW);
        byte[] bytes = new byte[texW * texH * 16];
        Span<Vector4> texels = MemoryMarshal.Cast<byte, Vector4>(bytes.AsSpan());
        var bldgs = catalog.Buildings;
        for (int bid = 0; bid < bldgCount; bid++)
        {
            var b = bldgs[bid];
            System.Numerics.Vector3 c = 0.5f * (b.BoundsMin + b.BoundsMax);
            float rad = 0.5f * System.Numerics.Vector3.Distance(b.BoundsMin, b.BoundsMax);
            texels[bid] = new Vector4(c.X, c.Y, c.Z, MathF.Max(rad, 0.25f));
        }

        using Image img = Image.CreateFromData(texW, texH, false, Image.Format.Rgbaf, bytes);
        _bldgBoundsTex = ImageTexture.CreateFromImage(img);
        _bldgBoundsCatalog = catalog;
        _bldgBoundsW = texW;
        _bldgBoundsH = texH;
        _bldgBoundsCount = bldgCount;
    }

    private void ApplyBuildingBoundsParams(ShaderMaterial mat)
    {
        if (_bldgBoundsTex is not null && GodotObject.IsInstanceValid(_bldgBoundsTex))
        {
            mat.SetShaderParameter("u_bldg_bounds_tex", _bldgBoundsTex);
            mat.SetShaderParameter("u_has_bldg_bounds", true);
        }
        else
        {
            mat.SetShaderParameter("u_has_bldg_bounds", false);
        }
        mat.SetShaderParameter("u_kit_fade_start_m", _cityKitFadeStartM);
        mat.SetShaderParameter("u_kit_fade_end_m", _cityKitFadeEndM);
    }

    private static bool ShouldSkipCityStreamByEnv(string streamTag)
    {
        string? skip = System.Environment.GetEnvironmentVariable("RTD_CLOD_SKIP");
        if (string.IsNullOrWhiteSpace(skip))
        {
            return false;
        }
        return skip.Contains("city", StringComparison.OrdinalIgnoreCase)
            || skip.Contains(streamTag, StringComparison.OrdinalIgnoreCase);
    }

    public bool TryMountRcgaStream(
        string clodPath,
        WorldCityRenderer worldCity,
        AtmosphereSystem atmosphere,
        SionCityCatalog? catalog = null)
    {
        ClusterStream stream = _streams[(int)ClusterStreamId.CityRcga];
        if (_isHeadless || _rdFailed || RenderingServer.GetRenderingDevice() is null || ShouldSkipCityStreamByEnv("rcga"))
        {
            SetStreamActive(ClusterStreamId.CityRcga, false);
            return false;
        }

        if (string.IsNullOrWhiteSpace(clodPath) || !File.Exists(clodPath))
        {
            SetStreamActive(ClusterStreamId.CityRcga, false);
            return false;
        }

        EnsureSharedRenderingServerObjects();
        EnsureStreamRenderingServerObjects(stream);
        EnsureBuildingBoundsTexture(catalog ?? worldCity.BoundCatalog);

        if (!string.Equals(stream.LoadedClodPath, clodPath, StringComparison.OrdinalIgnoreCase) || stream.Asset is null)
        {
            try
            {
                ClusterLodAsset loaded = ClusterLodAsset.Open(clodPath);
                stream.Asset = loaded;
                stream.LoadedClodPath = clodPath;
                UploadStreamAssetToGpu(stream, loaded);
            }
            catch (Exception ex)
            {
                GD.PrintErr($"ClusterLodRenderer: failed to load RCGA '{clodPath}': {ex.Message}");
                stream.Asset = null;
                stream.LoadedClodPath = null;
                SetStreamActive(ClusterStreamId.CityRcga, false);
                return false;
            }
        }

        if (stream.Material is not null)
        {
            worldCity.ApplyRcgaClodMaterialParams(stream.Material);
            ApplyBuildingBoundsParams(stream.Material);
        }
        if (stream.ShadowMaterial is not null)
        {
            if (worldCity.GlobalDamageTex is { } dmgTex && GodotObject.IsInstanceValid(dmgTex))
            {
                stream.ShadowMaterial.SetShaderParameter("u_city_damage_tex", dmgTex);
                stream.ShadowMaterial.SetShaderParameter("u_has_damage_tex", 1f);
            }
            else
            {
                stream.ShadowMaterial.SetShaderParameter("u_has_damage_tex", 0f);
            }
        }

        _atmosphere = atmosphere;
        if (atmosphere.Sun is not null && GodotObject.IsInstanceValid(atmosphere.Sun))
        {
            _shadowMaxDistM = atmosphere.Sun.DirectionalShadowMaxDistance;
        }

        if (_hiZEffect is not null && stream.Asset is not null)
        {
            AtmosphereLutBaker.BakedAtmosphere? baked = atmosphere.CurrentBaked;
            Vector3 bMin = new(stream.Asset.Header.BoundsMin.X, stream.Asset.Header.BoundsMin.Y, stream.Asset.Header.BoundsMin.Z);
            Vector3 bSize = new(
                stream.Asset.Header.BoundsMax.X - stream.Asset.Header.BoundsMin.X,
                stream.Asset.Header.BoundsMax.Y - stream.Asset.Header.BoundsMin.Y,
                stream.Asset.Header.BoundsMax.Z - stream.Asset.Header.BoundsMin.Z);
            ImageTexture? tbTex = stream.TileBoundsTex;
            bool hasTb = tbTex is not null && GodotObject.IsInstanceValid(tbTex);
            ImageTexture? bbTex = _bldgBoundsTex;
            bool hasBb = bbTex is not null && GodotObject.IsInstanceValid(bbTex);
            ImageTexture? dmgTex = worldCity.GlobalDamageTex;
            bool hasDmg = dmgTex is not null && GodotObject.IsInstanceValid(dmgTex);
            float fadeStart = _cityKitFadeStartM;
            int clusCount = stream.Asset.ClusterCount;
            int maxCand = stream.MaxCandidateOccluded;

            _hiZEffect.UpdateRcgaBinding(b =>
            {
                b.ClusterCount = clusCount;
                b.MaxCandidateOccluded = maxCand;
                b.BoundsMin = bMin;
                b.BoundsSize = bSize;
                b.TileBoundsTex = tbTex;
                b.HasTileBounds = hasTb;
                b.BldgBoundsTex = bbTex;
                b.HasBldgBounds = hasBb;
                b.CityDamageTex = dmgTex;
                b.HasDamageTex = hasDmg;
                b.KitFadeStartM = fadeStart;
                b.SkyViewTex = baked?.SkyViewTexture;
                b.SunDir = atmosphere.LiveSunDirection;
                b.SunEnergy = atmosphere.LiveSunEnergy;
                b.SunColor = atmosphere.LiveSunColor;
                b.HorizonElevRad = baked?.HorizonElevationRad ?? -0.0124f;
                b.SkyExposure = atmosphere.LiveSkyExposure;
                b.NightFactor = atmosphere.NightFactor;
            });
        }

        SetStreamActive(ClusterStreamId.CityRcga, true);
        return IsStreamActive(ClusterStreamId.CityRcga);
    }

    public bool TryMountFoliageStream(
        string clodPath,
        SionTreeCatalog trees,
        AtmosphereSystem atmosphere)
    {
        ClusterStream stream = _streams[(int)ClusterStreamId.Foliage];
        if (_isHeadless || _rdFailed || RenderingServer.GetRenderingDevice() is null)
        {
            SetStreamActive(ClusterStreamId.Foliage, false);
            return false;
        }

        if (trees is null || trees.Count == 0 || string.IsNullOrWhiteSpace(clodPath) || !File.Exists(clodPath))
        {
            SetStreamActive(ClusterStreamId.Foliage, false);
            return false;
        }

        string metaPath = Path.Combine(Path.GetDirectoryName(clodPath) ?? string.Empty, "foliage_species_meta.json");
        if (!File.Exists(metaPath))
        {
            SetStreamActive(ClusterStreamId.Foliage, false);
            return false;
        }

        EnsureSharedRenderingServerObjects();
        EnsureStreamRenderingServerObjects(stream);

        bool needAsset = !string.Equals(stream.LoadedClodPath, clodPath, StringComparison.OrdinalIgnoreCase) || stream.Asset is null;
        bool needTrees = !string.Equals(_mountedFoliageCatalogHash, trees.AssetHash, StringComparison.Ordinal) || MountedFoliageInstanceCount != trees.Count;

        if (needAsset || needTrees)
        {
            try
            {
                if (needAsset)
                {
                    ClusterLodAsset loaded = ClusterLodAsset.Open(clodPath);
                    stream.Asset = loaded;
                    stream.LoadedClodPath = clodPath;
                    UploadStreamAssetToGpu(stream, loaded);
                }

                GpuFoliageArchetype[] archetypes = LoadFoliageSpeciesMeta(metaPath, out int maxArchChunks);
                int treeCount = trees.Count;
                var gpuTrees = new GpuFoliageTree[treeCount];
                long totalVirtualTris = 0;
                ReadOnlySpan<SionTreePlacement> span = trees.AsSpan();
                for (int i = 0; i < treeCount; i++)
                {
                    ref readonly SionTreePlacement t = ref span[i];
                    uint h = HashTreeInstance((uint)t.TreeId, t.X, t.Z);
                    float tint01 = (h & 0xFFFFu) * (1f / 65535f);
                    float windPhase = ((h >> 16) & 0xFFFFu) * (1f / 65535f);

                    int archIdx = MapSionSpeciesToFoliageArchetype(t.Species, t.HeightM, t.X, t.Y, t.Z, tint01, archetypes.Length);
                    if (archIdx >= archetypes.Length)
                    {
                        archIdx = 0;
                    }
                    totalVirtualTris += (long)archetypes[archIdx].Lod0Tris;

                    float scale = archIdx switch
                    {
                        4 => Math.Clamp(t.HeightM / 6.0f, 0.55f, 1.15f),
                        8 => Math.Clamp(t.HeightM / 15.0f, 0.48f, 1.45f),
                        11 => Math.Clamp(t.HeightM / 7.5f, 0.55f, 1.40f),
                        _ => Math.Clamp(t.HeightM / FoliageCanonicalHeightM, 0.25f, 3.0f)
                    };
                    // Cathedral courtyard landmark Lebanon/Atlas cedars (id=5828/5832) rise ~18% taller above nave ridge (valere_majorie.jpg)
                    if (archIdx == 7 && (t.TreeId == 5828 || t.TreeId == 5832))
                    {
                        scale = Math.Min(3.0f, scale * 1.18f);
                    }
                    // Cathedral crucifix-shrine pink rose bush (LDV-L4A): compact ~1.35m blooming Valais shrub mound
                    if (archIdx == 4 && MathF.Abs(t.X + 268.5f) < 2.5f && MathF.Abs(t.Z + 217.2f) < 2.5f)
                    {
                        scale = 0.34f;
                    }
                    // Palais du Gouvernement balustrade purple plums: organic per-tree crown fullness variation
                    if ((archIdx == 0 || archIdx == 3 || archIdx == 5)
                        && t.X >= -360.5f && t.X <= -340.5f && t.Z >= -151.0f && t.Z <= -119.5f)
                    {
                        float plumVar = 0.94f + 0.22f * tint01;
                        scale = Math.Min(3.0f, scale * plumVar);
                    }

                    gpuTrees[i] = new GpuFoliageTree
                    {
                        PosScale = new Vector4(t.X, t.Y, t.Z, scale),
                        YawMeta = new Vector4(t.Yaw, tint01, windPhase, archIdx)
                    };
                }

                byte[] treeBytes = new byte[treeCount * GpuFoliageTreeBytes];
                MemoryMarshal.AsBytes(gpuTrees.AsSpan()).CopyTo(treeBytes);
                byte[] archBytes = new byte[archetypes.Length * GpuFoliageArchetypeBytes];
                MemoryMarshal.AsBytes(archetypes.AsSpan()).CopyTo(archBytes);
                uint stateBytesLen = (uint)Math.Max(16, ((treeCount + 15) / 16) * 4);
                byte[] zeroStates = new byte[stateBytesLen];

                int archCount = archetypes.Length;
                RenderingServer.CallOnRenderThread(Callable.From(() =>
                    RenderThreadUploadFoliageInstances(treeBytes, treeCount, archBytes, archCount, maxArchChunks, zeroStates)));

                _mountedFoliageCatalogHash = trees.AssetHash;
                _lastSyncedDestruction = null;
                _lastSyncedDestructionVersion = -1;
                MountedFoliageInstanceCount = treeCount;
                VirtualizedFoliageTriangleCount = totalVirtualTris;
            }
            catch (Exception ex)
            {
                GD.PrintErr($"ClusterLodRenderer: failed to mount Foliage '{clodPath}': {ex.Message}");
                stream.Asset = null;
                stream.LoadedClodPath = null;
                SetStreamActive(ClusterStreamId.Foliage, false);
                return false;
            }
        }

        _atmosphere = atmosphere;
        if (atmosphere.Sun is not null && GodotObject.IsInstanceValid(atmosphere.Sun))
        {
            _shadowMaxDistM = atmosphere.Sun.DirectionalShadowMaxDistance;
        }

        SetStreamActive(ClusterStreamId.Foliage, true);
        return IsStreamActive(ClusterStreamId.Foliage);
    }

    public bool TryMountCityKitStream(
        string clodPath,
        SionCityCatalog? catalog,
        WorldCityRenderer worldCity,
        AtmosphereSystem atmosphere)
    {
        ClusterStream stream = _streams[(int)ClusterStreamId.CityKit];
        if (_isHeadless || _rdFailed || RenderingServer.GetRenderingDevice() is null || ShouldSkipCityStreamByEnv("kit"))
        {
            SetStreamActive(ClusterStreamId.CityKit, false);
            return false;
        }

        if (catalog is null || catalog.Buildings.Count == 0 || string.IsNullOrWhiteSpace(clodPath) || !File.Exists(clodPath))
        {
            SetStreamActive(ClusterStreamId.CityKit, false);
            return false;
        }

        string metaPath = Path.Combine(Path.GetDirectoryName(clodPath) ?? string.Empty, "city_kit_meta.json");
        if (!File.Exists(metaPath))
        {
            SetStreamActive(ClusterStreamId.CityKit, false);
            return false;
        }

        EnsureSharedRenderingServerObjects();
        EnsureStreamRenderingServerObjects(stream);
        EnsureBuildingBoundsTexture(catalog);

        bool needAsset = !string.Equals(stream.LoadedClodPath, clodPath, StringComparison.OrdinalIgnoreCase) || stream.Asset is null;
        bool needBays = !ReferenceEquals(_mountedCityKitCatalog, catalog) || _mountedCityKitBatch is null;

        if (needAsset || needBays)
        {
            try
            {
                if (needAsset)
                {
                    ClusterLodAsset loaded = ClusterLodAsset.Open(clodPath);
                    stream.Asset = loaded;
                    stream.LoadedClodPath = clodPath;
                    UploadStreamAssetToGpu(stream, loaded);
                }

                GpuKitArchetype[] archetypes = LoadCityKitMeta(metaPath, out int maxArchChunks, out var relPathToArchIdx);
                SionTileMeshStaging.CityKitBatch batch = SionTileMeshStaging.BuildCityKitBatch(catalog);
                int bayCount = batch.Bays.Length;
                var gpuBays = new GpuKitInstance[bayCount];
                for (int i = 0; i < bayCount; i++)
                {
                    ref readonly var b = ref batch.Bays[i];
                    int archIdx = relPathToArchIdx.TryGetValue(b.RelativeGlbPath, out int ai) ? ai : 0;
                    gpuBays[i] = new GpuKitInstance
                    {
                        PosYaw = new Vector4(b.Position.X, b.Position.Y, b.Position.Z, b.YawRad),
                        ScaleBldg = new Vector4(b.ScaleX, b.ScaleY, 1.0f, b.BuildingId),
                        CustomData = new Vector4(b.CustomData.X, b.CustomData.Y, b.CustomData.Z, b.CustomData.W),
                        ArchIdx = (uint)archIdx,
                        BldgId = b.BuildingId,
                        ZoneSlotPacked = (uint)b.ZoneIndex | ((uint)b.LocalSlot << 6),
                        Flags = b.Flags
                    };
                }

                byte[] bayBytes = new byte[Math.Max(16, bayCount * GpuKitInstanceBytes)];
                if (bayCount > 0)
                {
                    MemoryMarshal.AsBytes(gpuBays.AsSpan()).CopyTo(bayBytes);
                }
                byte[] archBytes = new byte[Math.Max(16, archetypes.Length * GpuKitArchetypeBytes)];
                if (archetypes.Length > 0)
                {
                    MemoryMarshal.AsBytes(archetypes.AsSpan()).CopyTo(archBytes);
                }
                int stateWordCount = Math.Max(4, (bayCount + 31) / 32);
                _kitBayStateWords = new uint[stateWordCount];
                byte[] zeroStates = new byte[stateWordCount * 4];

                int archCount = archetypes.Length;
                RenderingServer.CallOnRenderThread(Callable.From(() =>
                    RenderThreadUploadCityKitInstances(bayBytes, bayCount, archBytes, archCount, maxArchChunks, zeroStates)));

                _mountedCityKitCatalog = catalog;
                _mountedCityKitBatch = batch;
                MountedCityKitBayCount = bayCount;
            }
            catch (Exception ex)
            {
                GD.PrintErr($"ClusterLodRenderer: failed to mount CityKit '{clodPath}': {ex.Message}");
                stream.Asset = null;
                stream.LoadedClodPath = null;
                SetStreamActive(ClusterStreamId.CityKit, false);
                return false;
            }
        }

        _cityKitWorldCity = worldCity;
        if (stream.Material is not null)
        {
            worldCity.ApplyRcgaClodMaterialParams(stream.Material);
            ApplyBuildingBoundsParams(stream.Material);
        }
        if (stream.ShadowMaterial is not null)
        {
            worldCity.ApplyRcgaClodMaterialParams(stream.ShadowMaterial);
            ApplyBuildingBoundsParams(stream.ShadowMaterial);
        }
        worldCity.BindCityKitDestructionSync(SyncCityKitDestructionTile);

        if (atmosphere.Sun is not null && GodotObject.IsInstanceValid(atmosphere.Sun))
        {
            _shadowMaxDistM = atmosphere.Sun.DirectionalShadowMaxDistance;
        }

        SetStreamActive(ClusterStreamId.CityKit, true);
        return IsStreamActive(ClusterStreamId.CityKit);
    }

    /// <summary>
    /// Mounts a .clod v1 (16B vertex) archetype library onto <see cref="ClusterStreamId.RigidSections"/>.
    /// Accepts metadata JSON matching the <c>city_kit_meta.json</c> <c>{ "archetypes": [...] }</c> schema.
    /// </summary>
    public bool MountRigidSectionLibrary(string clodPath, string metaJsonPath, bool pinAllPages = true)
    {
        ClusterStream stream = _streams[(int)ClusterStreamId.RigidSections];
        if (_isHeadless || _rdFailed || RenderingServer.GetRenderingDevice() is null)
        {
            SetStreamActive(ClusterStreamId.RigidSections, false);
            return false;
        }

        if (string.IsNullOrWhiteSpace(clodPath) || !File.Exists(clodPath) ||
            string.IsNullOrWhiteSpace(metaJsonPath) || !File.Exists(metaJsonPath))
        {
            SetStreamActive(ClusterStreamId.RigidSections, false);
            return false;
        }

        _rigidPinAllPages = pinAllPages;
        _rigidSectionReadyForUpload = false;
        EnsureSharedRenderingServerObjects();
        EnsureStreamRenderingServerObjects(stream);

        try
        {
            ClusterLodAsset loaded = ClusterLodAsset.Open(clodPath);
            stream.Asset = loaded;
            stream.LoadedClodPath = clodPath;
            UploadStreamAssetToGpu(stream, loaded);

            GpuKitArchetype[] archetypes = LoadRigidSectionMeta(metaJsonPath, out int maxArchChunks);
            byte[] archBytes = new byte[Math.Max(16, archetypes.Length * GpuKitArchetypeBytes)];
            if (archetypes.Length > 0)
            {
                MemoryMarshal.AsBytes(archetypes.AsSpan()).CopyTo(archBytes);
            }

            int archCount = archetypes.Length;
            RenderingServer.CallOnRenderThread(Callable.From(() =>
                RenderThreadUploadRigidArchetypes(archBytes, archCount, maxArchChunks)));
        }
        catch (Exception ex)
        {
            GD.PrintErr($"ClusterLodRenderer: failed to mount RigidSections '{clodPath}': {ex.Message}");
            _rigidSectionReadyForUpload = false;
            stream.Asset = null;
            stream.LoadedClodPath = null;
            SetStreamActive(ClusterStreamId.RigidSections, false);
            return false;
        }

        SetStreamActive(ClusterStreamId.RigidSections, true);
        return IsStreamActive(ClusterStreamId.RigidSections);
    }

    public void UnmountRigidSectionLibrary()
    {
        _rigidSectionReadyForUpload = false;
        lock (_rigidTrackerLock)
        {
            _rigidTracker.Clear();
            MountedRigidSectionCount = 0;
        }

        ClusterStream stream = _streams[(int)ClusterStreamId.RigidSections];
        stream.Asset = null;
        stream.LoadedClodPath = null;
        SetStreamActive(ClusterStreamId.RigidSections, false);

        if (!_isHeadless && RenderingServer.GetRenderingDevice() is not null)
        {
            RenderingServer.CallOnRenderThread(Callable.From(() =>
            {
                _pageCache.UnmountStream(_rd, (int)ClusterStreamId.RigidSections);
                if (_rd is not null)
                {
                    if (_rigidArchSsboRd.IsValid)
                    {
                        _rd.FreeRid(_rigidArchSsboRd);
                    }
                    if (stream.ClusterDescSsboRd.IsValid)
                    {
                        _rd.FreeRid(stream.ClusterDescSsboRd);
                    }
                }
                _rigidArchSsboRd = default;
                stream.ClusterDescSsboRd = default;
                stream.UploadedClusterCount = 0;
                stream.UploadedPageCount = 0;
                stream.UploadedGroupCount = 0;
                _rigidArchetypeCount = 0;
                _rigidMaxArchetypeChunks = 0;
                _rigidUploadedSectionCount = 0;
                _rigidSectionReadyForUpload = false;
            }));
        }
    }

    public void SetRigidSectionTransforms(ReadOnlySpan<RigidSectionTransformUpdate> updates, bool clearMissing = false)
    {
        lock (_rigidTrackerLock)
        {
            _rigidTracker.ApplyUpdates(updates, clearMissing);
            MountedRigidSectionCount = _rigidTracker.Count;
        }
    }

    private static GpuKitArchetype[] LoadRigidSectionMeta(string metaPath, out int maxArchChunks)
    {
        using var fs = File.OpenRead(metaPath);
        using var doc = JsonDocument.Parse(fs);
        var arr = doc.RootElement.GetProperty("archetypes");
        int count = arr.GetArrayLength();
        var list = new GpuKitArchetype[count];
        int maxTotal = 1;
        int idx = 0;
        foreach (JsonElement el in arr.EnumerateArray())
        {
            uint rootOff = el.GetProperty("rootOffset").GetUInt32();
            uint rootCnt = el.GetProperty("rootCount").GetUInt32();
            uint clusOff = el.GetProperty("clusterOffset").GetUInt32();
            uint clusCnt = el.GetProperty("clusterCount").GetUInt32();
            uint horizonIdx = el.TryGetProperty("horizonClusterIdx", out var hIdxEl) ? hIdxEl.GetUInt32() : uint.MaxValue;
            uint horizonTris = el.TryGetProperty("horizonTriCount", out var hTriEl) ? hTriEl.GetUInt32() : 0u;
            uint lod0Tris = el.TryGetProperty("lod0Tris", out var lod0El) ? lod0El.GetUInt32() : 0u;
            int archIdx = el.TryGetProperty("archetypeIdx", out var aIdxEl) ? aIdxEl.GetInt32() : idx;
            int dst = (archIdx >= 0 && archIdx < count) ? archIdx : idx;
            var cArr = el.GetProperty("canonCenter");
            float cx = cArr[0].GetSingle();
            float cy = cArr[1].GetSingle();
            float cz = cArr[2].GetSingle();
            float cRad = el.GetProperty("canonRadius").GetSingle();
            float maxRootErr = el.GetProperty("maxRootError").GetSingle();

            list[dst] = new GpuKitArchetype
            {
                RootOffset = rootOff,
                RootCount = rootCnt,
                ClusterOffset = clusOff,
                ClusterCount = clusCnt,
                CenterRadius = new Vector4(cx, cy, cz, cRad),
                HorizonClusterIdx = horizonIdx,
                HorizonTriCount = horizonTris,
                Lod0Tris = lod0Tris,
                MaxRootErrorBits = BitConverter.SingleToUInt32Bits(maxRootErr)
            };
            int total = (int)(rootCnt + clusCnt);
            if (total > maxTotal) maxTotal = total;
            idx++;
        }
        maxArchChunks = Math.Max(1, (maxTotal + 63) / 64);
        return list;
    }

    public void SyncCityKitHiddenBays(System.Collections.Generic.IReadOnlyList<int> hiddenBayIndices, int dirtyStartWord, int dirtyWordCount)
    {
        if (!IsStreamActive(ClusterStreamId.CityKit) || _rdFailed || _isHeadless || _kitBayStateWords.Length == 0)
        {
            return;
        }
        if (dirtyStartWord < 0 || dirtyWordCount <= 0 || dirtyStartWord + dirtyWordCount > _kitBayStateWords.Length)
        {
            return;
        }
        Array.Clear(_kitBayStateWords, dirtyStartWord, dirtyWordCount);
        for (int i = 0; i < hiddenBayIndices.Count; i++)
        {
            int idx = hiddenBayIndices[i];
            if ((uint)idx < (uint)MountedCityKitBayCount)
            {
                _kitBayStateWords[idx >> 5] |= 1u << (idx & 31);
            }
        }
        UploadCityKitBayStateRange(dirtyStartWord, dirtyWordCount);
    }

    private void UploadCityKitBayStateRange(int dirtyStartWord, int dirtyWordCount)
    {
        if (dirtyStartWord < 0 || dirtyWordCount <= 0 || dirtyStartWord + dirtyWordCount > _kitBayStateWords.Length)
        {
            return;
        }
        byte[] sliceBytes = new byte[dirtyWordCount * 4];
        MemoryMarshal.AsBytes(_kitBayStateWords.AsSpan(dirtyStartWord, dirtyWordCount)).CopyTo(sliceBytes);
        uint byteOffset = (uint)(dirtyStartWord * 4);
        RenderingServer.CallOnRenderThread(Callable.From(() =>
        {
            if (_rdInitialized && !_rdFailed && _rd is not null && _kitBayStateSsboRd.IsValid
                && byteOffset + sliceBytes.Length <= _kitBayStateBufferBytes)
            {
                _rd.BufferUpdate(_kitBayStateSsboRd, byteOffset, (uint)sliceBytes.Length, sliceBytes);
            }
        }));
    }

    private void SyncCityKitDestructionTile(
        SionCityCatalog? catalog,
        SionCityDestructionState? destruction,
        TerrainField? terrain,
        int tx,
        int tz)
    {
        if (!IsStreamActive(ClusterStreamId.CityKit) || _mountedCityKitBatch is null || _kitBayStateWords.Length == 0)
        {
            return;
        }

        if (catalog is null || destruction is null || tx < 0 || tz < 0)
        {
            SyncCityKitHiddenBays(Array.Empty<int>(), 0, _kitBayStateWords.Length);
            return;
        }

        var bldgIds = catalog.GetBuildingIdsForTile(tx, tz);
        int minWord = int.MaxValue;
        int maxWord = -1;
        _kitHiddenScratch.Clear();

        for (int i = 0; i < bldgIds.Count; i++)
        {
            ushort bid = (ushort)bldgIds[i];
            if (bid >= _mountedCityKitBatch.BuildingBayStart.Length)
            {
                continue;
            }
            int bayStart = _mountedCityKitBatch.BuildingBayStart[bid];
            int bayCount = _mountedCityKitBatch.BuildingBayCount[bid];
            if (bayStart < 0 || bayCount <= 0)
            {
                continue;
            }

            // Clear previous bits for this building
            for (int k = 0; k < bayCount; k++)
            {
                int idx = bayStart + k;
                int w = idx >> 5;
                uint mask = 1u << (idx & 31);
                if ((_kitBayStateWords[w] & mask) != 0u)
                {
                    _kitBayStateWords[w] &= ~mask;
                    if (w < minWord) minWord = w;
                    if (w > maxWord) maxWord = w;
                }
            }

            if (destruction.HasBuildingDecomposedCells(bid))
            {
                int before = _kitHiddenScratch.Count;
                SionTileMeshStaging.ComputeDecomposedHiddenBayIndices(
                    catalog, _mountedCityKitBatch, destruction, terrain, bid, _kitHiddenScratch);
                for (int h = before; h < _kitHiddenScratch.Count; h++)
                {
                    int idx = _kitHiddenScratch[h];
                    int w = idx >> 5;
                    _kitBayStateWords[w] |= 1u << (idx & 31);
                    if (w < minWord) minWord = w;
                    if (w > maxWord) maxWord = w;
                }
            }
        }

        if (maxWord >= minWord)
        {
            UploadCityKitBayStateRange(minWord, maxWord - minWord + 1);
        }
    }

    private static GpuKitArchetype[] LoadCityKitMeta(
        string metaPath,
        out int maxArchChunks,
        out System.Collections.Generic.Dictionary<string, int> relPathToArchIdx)
    {
        using var fs = File.OpenRead(metaPath);
        using var doc = JsonDocument.Parse(fs);
        var arr = doc.RootElement.GetProperty("archetypes");
        int count = arr.GetArrayLength();
        var list = new GpuKitArchetype[count];
        relPathToArchIdx = new System.Collections.Generic.Dictionary<string, int>(count, StringComparer.Ordinal);
        int maxTotal = 1;
        int idx = 0;
        foreach (JsonElement el in arr.EnumerateArray())
        {
            uint rootOff = el.GetProperty("rootOffset").GetUInt32();
            uint rootCnt = el.GetProperty("rootCount").GetUInt32();
            uint clusOff = el.GetProperty("clusterOffset").GetUInt32();
            uint clusCnt = el.GetProperty("clusterCount").GetUInt32();
            uint horizonIdx = el.TryGetProperty("horizonClusterIdx", out var hIdxEl) ? hIdxEl.GetUInt32() : uint.MaxValue;
            uint horizonTris = el.TryGetProperty("horizonTriCount", out var hTriEl) ? hTriEl.GetUInt32() : 0u;
            int archIdx = el.GetProperty("archetypeIdx").GetInt32();
            int dst = (archIdx >= 0 && archIdx < count) ? archIdx : idx;
            string relPath = el.GetProperty("relativeGlbPath").GetString() ?? string.Empty;
            if (!string.IsNullOrEmpty(relPath))
            {
                relPathToArchIdx[relPath] = dst;
            }
            var cArr = el.GetProperty("canonCenter");
            float cx = cArr[0].GetSingle();
            float cy = cArr[1].GetSingle();
            float cz = cArr[2].GetSingle();
            float cRad = el.GetProperty("canonRadius").GetSingle();
            float maxRootErr = el.GetProperty("maxRootError").GetSingle();
            uint lod0Tris = el.GetProperty("lod0Tris").GetUInt32();

            list[dst] = new GpuKitArchetype
            {
                RootOffset = rootOff,
                RootCount = rootCnt,
                ClusterOffset = clusOff,
                ClusterCount = clusCnt,
                CenterRadius = new Vector4(cx, cy, cz, cRad),
                HorizonClusterIdx = horizonIdx,
                HorizonTriCount = horizonTris,
                Lod0Tris = lod0Tris,
                MaxRootErrorBits = BitConverter.SingleToUInt32Bits(maxRootErr)
            };
            int total = (int)(rootCnt + clusCnt);
            if (total > maxTotal) maxTotal = total;
            idx++;
        }
        maxArchChunks = Math.Max(1, (maxTotal + 63) / 64);
        return list;
    }

    public void SyncFoliageDestruction(SionTreeDestructionState? destruction)
    {
        if (!IsStreamActive(ClusterStreamId.Foliage) || _rdFailed || _isHeadless)
        {
            return;
        }

        int ver = destruction?.RenderVersion ?? 0;
        if (ReferenceEquals(_lastSyncedDestruction, destruction) && _lastSyncedDestructionVersion == ver)
        {
            return;
        }
        _lastSyncedDestruction = destruction;
        _lastSyncedDestructionVersion = ver;

        int treeCount = MountedFoliageInstanceCount;
        uint alignedBytes = (uint)Math.Max(16, ((treeCount + 15) / 16) * 4);
        byte[] stateUpload = new byte[alignedBytes];
        if (destruction is not null)
        {
            ReadOnlySpan<byte> packed = destruction.PackedStates;
            int copyLen = Math.Min(packed.Length, stateUpload.Length);
            packed.Slice(0, copyLen).CopyTo(stateUpload);
        }

        RenderingServer.CallOnRenderThread(Callable.From(() =>
        {
            if (_rdInitialized && !_rdFailed && _rd is not null && _foliageTreeStateSsboRd.IsValid && stateUpload.Length <= _foliageTreeStateBufferBytes)
            {
                _rd.BufferUpdate(_foliageTreeStateSsboRd, 0u, (uint)stateUpload.Length, stateUpload);
            }
        }));
    }

    private static int MapSionSpeciesToFoliageArchetype(
        SionTreeSpecies species,
        float heightM,
        float worldX,
        float worldY,
        float worldZ,
        float tint01,
        int archetypeCount)
    {
        float groveWave = 0.5f
            + 0.26f * MathF.Sin(worldX * 0.021f + worldZ * 0.017f)
            + 0.24f * MathF.Cos(worldX * 0.013f - worldZ * 0.023f);

        // Cycle 2 Wave 2 curated photo-registered hero framing trees (LDV-L1 & LDV-L3):
        // Pin exact archetypes so landmark cypresses, golden boulevard planes, Valere golden
        // foreground broadleaves, and Palais du Gouvernement purple plums never flip to bare/spruce.
        if (archetypeCount > 8 && species == SionTreeSpecies.PiceaAbies)
        {
            bool isPalaisCypress = worldX >= -353.0f && worldX <= -345.0f && worldZ >= -142.0f && worldZ <= -131.0f;
            bool isAvFranceCypress = MathF.Abs(worldX + 455.0f) < 4.0f && MathF.Abs(worldZ - 417.5f) < 4.0f;
            bool isCathedralCypress = MathF.Abs(worldX + 258.5f) < 4.0f && MathF.Abs(worldZ + 220.5f) < 4.0f;
            if (isPalaisCypress || isAvFranceCypress || isCathedralCypress)
            {
                return 8; // Italian Cypress
            }
        }
        if (archetypeCount > 10 && species == SionTreeSpecies.PlatanusAcerifolia
            && worldX >= -505.0f && worldX <= -420.0f && worldZ >= 384.0f && worldZ <= 408.0f)
        {
            return 10; // Avenue de France golden-autumn boulevard plane trees (never bare)
        }
        if (species == SionTreeSpecies.QuercusPubescens)
        {
            bool isValereFgGolden = (MathF.Abs(worldX - 32.06f) < 3.0f && MathF.Abs(worldZ + 216.02f) < 3.0f)
                || (MathF.Abs(worldX - 21.86f) < 3.0f && MathF.Abs(worldZ + 226.80f) < 3.0f)
                || (MathF.Abs(worldX - 7.41f) < 3.0f && MathF.Abs(worldZ + 216.62f) < 3.0f);
            bool isPalaisFraming = worldX >= -368.0f && worldX <= -330.0f && worldZ >= -166.0f && worldZ <= -98.0f;
            bool isCathedralLeft = MathF.Abs(worldX + 277.0f) < 4.0f && MathF.Abs(worldZ + 209.0f) < 4.0f;
            bool isCathedralRoseBush = MathF.Abs(worldX + 268.5f) < 2.5f && MathF.Abs(worldZ + 217.2f) < 2.5f;
            if (isCathedralRoseBush)
            {
                return 4; // Compact blooming Valais rose bush beside Cathedral crucifix shrine (LDV-L4A)
            }
            bool isPalaisPlumRow = worldX >= -360.5f && worldX <= -340.5f && worldZ >= -151.0f && worldZ <= -119.5f;
            if (isPalaisPlumRow)
            {
                // Mix rounded deciduous crown archetypes (downy_oak & orchard_fringe)
                // so adjacent Palais purple plums have varied lush branching without tall spiky poplar whips
                int bucket = Math.Abs((int)MathF.Floor(worldX * 3.1f + worldZ * 2.7f + tint01 * 7.0f)) % 2;
                return (bucket == 1 && archetypeCount > 5) ? 5 : 0;
            }
            if (isValereFgGolden || isPalaisFraming || isCathedralLeft)
            {
                return 0; // Leafy broadleaf (never bare or scrub)
            }
        }

        // Population 3 (archetype 6): Bare silvery-grey winter deciduous crowns, spatially clustered
        // on hillsides & park edges (all BetulaPendula + ~35% grove-clustered mature deciduous trees).
        if (archetypeCount > 6)
        {
            if (species == SionTreeSpecies.BetulaPendula)
            {
                return 6;
            }
            if (heightM >= 7.5f && species is SionTreeSpecies.QuercusPubescens or SionTreeSpecies.PopulusNigra or SionTreeSpecies.PlatanusAcerifolia or SionTreeSpecies.MalusOrchard)
            {
                float bareScore = groveWave * 0.58f + tint01 * 0.42f;
                if (bareScore > 0.62f)
                {
                    return 6;
                }
            }
            // Authentic Valais hillside mixed alpine larch (Larix decidua) & bare winter pockets on mid/high slopes
            if (heightM >= 7.5f && worldY > 24.0f && species == SionTreeSpecies.PinusSylvestris)
            {
                float slopeMix = groveWave * 0.62f + tint01 * 0.38f;
                if (slopeMix > 0.72f)
                {
                    return 6; // bare winter larch/deciduous pocket
                }
                if (slopeMix < 0.30f)
                {
                    return 0; // golden-ochre alpine larch / downy oak grove
                }
            }
        }

        // Broad-bough Atlas / Lebanon Cedar (archetype 7):
        // All explicit Cedrus instances + iconic tall Cathedral courtyard & urban park conifers
        // (matching valere_majorie.jpg broad horizontal cedar boughs behind the Cathedral nave,
        // while steep hillside conifers remain Valais spruce spires / Scots pines).
        if (archetypeCount > 7)
        {
            if (species == SionTreeSpecies.Cedrus)
            {
                return 7;
            }
            bool inCathedralCourtyard = worldX >= -368.0f && worldX <= -332.0f
                && worldZ >= -294.0f && worldZ <= -258.0f;
            if (inCathedralCourtyard && heightM >= 15.0f
                && (species == SionTreeSpecies.PiceaAbies || species == SionTreeSpecies.PinusSylvestris))
            {
                return 7;
            }
            if (worldY < 46.0f && heightM >= 18.0f && species == SionTreeSpecies.PiceaAbies && tint01 > 0.45f)
            {
                return 7;
            }
        }

        // Cycle 2 Valais 12-Species Ecological Routing (archetypes 8..11):
        // 8 = Italian Cypress (Valere/Tourbillon dry slopes & historic churchyards/villas)
        // 9 = Rhone Weeping Willow / River Alder (waterfront banks & riparian corridor)
        // 10 = Old-Town Manicured Boulevard Plane Tree (Platanus avenues & squares)
        // 11 = Valais Apricot / Orchard Tree (lower Rhone valley & Clavau vineyard edges)
        if (archetypeCount > 8)
        {
            bool onValereTourbillonHills = worldX >= -420.0f && worldX <= 580.0f
                && worldZ >= -560.0f && worldZ <= 240.0f && worldY > 28.0f;
            if (onValereTourbillonHills && heightM >= 8.5f && heightM <= 20.0f
                && (species == SionTreeSpecies.PinusSylvestris || species == SionTreeSpecies.PiceaAbies))
            {
                float cypScore = groveWave * 0.40f + tint01 * 0.60f;
                if (cypScore > 0.78f)
                {
                    return 8;
                }
            }
            if (worldY < 42.0f && heightM >= 8.0f && heightM <= 17.5f
                && species == SionTreeSpecies.PiceaAbies && tint01 > 0.72f)
            {
                return 8;
            }
        }

        if (archetypeCount > 9)
        {
            bool nearRhoneWaterfront = worldY < 17.2f && (worldZ > 150.0f || worldX < -550.0f || worldX > 450.0f);
            if ((species == SionTreeSpecies.PopulusNigra || (species == SionTreeSpecies.QuercusPubescens && worldZ > 340.0f && worldY < 16.5f))
                && (nearRhoneWaterfront || worldY < 14.5f))
            {
                float willowScore = groveWave * 0.45f + tint01 * 0.55f;
                if (willowScore > (nearRhoneWaterfront ? 0.42f : 0.54f))
                {
                    return 9;
                }
            }
        }

        if (archetypeCount > 10)
        {
            if (species is SionTreeSpecies.PlatanusAcerifolia or SionTreeSpecies.PlatanusMonumental)
            {
                return 10;
            }
            bool inOldTownOrBoulevard = worldX >= -560.0f && worldX <= 80.0f
                && worldZ >= -440.0f && worldZ <= 460.0f && worldY < 42.0f;
            if (inOldTownOrBoulevard && heightM >= 8.5f && species == SionTreeSpecies.PopulusNigra && tint01 < 0.42f)
            {
                return 10;
            }
        }

        if (archetypeCount > 11)
        {
            if (species == SionTreeSpecies.MalusOrchard && worldY < 105.0f && tint01 < 0.74f)
            {
                return 11;
            }
        }

        return species switch
        {
            SionTreeSpecies.QuercusPubescens => heightM < 7.5f ? 4 : 0,
            SionTreeSpecies.PinusSylvestris or SionTreeSpecies.Cedrus => heightM < 7.2f ? 4 : 1,
            SionTreeSpecies.PiceaAbies or SionTreeSpecies.Sequoiadendron => 2,
            SionTreeSpecies.PopulusNigra or SionTreeSpecies.PlatanusAcerifolia or SionTreeSpecies.BetulaPendula or SionTreeSpecies.PlatanusMonumental => 3,
            SionTreeSpecies.MalusOrchard => 5,
            _ => 0
        };
    }

    private static uint HashTreeInstance(uint treeId, float x, float z)
    {
        uint h = treeId * 0x9E3779B1u ^ (uint)BitConverter.SingleToInt32Bits(x) * 0x85EBCA77u ^ (uint)BitConverter.SingleToInt32Bits(z) * 0xC2B2AE3Du;
        h ^= h >> 16;
        h *= 0x7FEB352Du;
        h ^= h >> 15;
        h *= 0x846CA68Bu;
        h ^= h >> 16;
        return h;
    }

    private static GpuFoliageArchetype[] LoadFoliageSpeciesMeta(string metaPath, out int maxArchChunks)
    {
        using var fs = File.OpenRead(metaPath);
        using var doc = JsonDocument.Parse(fs);
        var arr = doc.RootElement.GetProperty("species");
        int count = arr.GetArrayLength();
        var list = new GpuFoliageArchetype[count];
        int maxTotal = 1;
        int idx = 0;
        foreach (JsonElement el in arr.EnumerateArray())
        {
            uint rootOff = el.GetProperty("rootOffset").GetUInt32();
            uint rootCnt = el.GetProperty("rootCount").GetUInt32();
            uint clusOff = el.GetProperty("clusterOffset").GetUInt32();
            uint clusCnt = el.GetProperty("clusterCount").GetUInt32();
            int archIdx = el.GetProperty("archetypeIdx").GetInt32();
            int dst = (archIdx >= 0 && archIdx < count) ? archIdx : idx;
            list[dst] = new GpuFoliageArchetype
            {
                RootOffset = rootOff,
                RootCount = rootCnt,
                ClusterOffset = clusOff,
                ClusterCount = clusCnt,
                CanonCenterY = el.GetProperty("canonCenterY").GetSingle(),
                CanonRadius = el.GetProperty("canonRadius").GetSingle(),
                MaxRootError = el.GetProperty("maxRootError").GetSingle(),
                Lod0Tris = el.GetProperty("lod0Tris").GetUInt32()
            };
            int total = (int)(rootCnt + clusCnt);
            if (total > maxTotal) maxTotal = total;
            idx++;
        }
        maxArchChunks = Math.Max(1, (maxTotal + 63) / 64);
        return list;
    }

    public void SyncCliffMaterialAndHiZBinding(TerrainRenderer terrain, AtmosphereSystem atmosphere, float elapsedSeconds)
    {
        ClusterStream stream = _streams[(int)ClusterStreamId.ValereCliffs];
        if (stream.Asset is null || stream.Material is null)
        {
            return;
        }

        ShaderMaterial cliffMat = stream.Material;
        TerrainPbrAssets? pbr = terrain.PbrAssets;
        if (pbr is not null)
        {
            cliffMat.SetShaderParameter("u_pbr_albedo_arr", pbr.AlbedoArray);
            cliffMat.SetShaderParameter("u_pbr_normal_arr", pbr.NormalArray);
            cliffMat.SetShaderParameter("u_pbr_ormh_arr", pbr.OrmhArray);
            if (pbr.LayerMeanLinearRgb.Length >= 7)
            {
                Vector3 m0 = pbr.LayerMeanLinearRgb[0];
                Vector3 m1 = pbr.LayerMeanLinearRgb[1];
                Vector3 m2 = pbr.LayerMeanLinearRgb[2];
                Vector3 m6 = pbr.LayerMeanLinearRgb[6];
                cliffMat.SetShaderParameter("u_layer_means_0", new Vector4(m0.X, m0.Y, m0.Z, 1f));
                cliffMat.SetShaderParameter("u_layer_means_1", new Vector4(m1.X, m1.Y, m1.Z, 1f));
                cliffMat.SetShaderParameter("u_layer_means_2", new Vector4(m2.X, m2.Y, m2.Z, 1f));
                cliffMat.SetShaderParameter("u_layer_means_6", new Vector4(m6.X, m6.Y, m6.Z, 1f));
            }
            if (pbr.LayerWorldScales.Length >= 7)
            {
                cliffMat.SetShaderParameter("u_layer_world_scales", new Vector4(
                    pbr.LayerWorldScales[0],
                    pbr.LayerWorldScales[1],
                    pbr.LayerWorldScales[2],
                    pbr.LayerWorldScales[6]));
            }
        }

        if (terrain.SionSurfaceTex is not null)
        {
            cliffMat.SetShaderParameter("u_surface_tex", terrain.SionSurfaceTex);
        }
        if (terrain.SionMaskTex is not null)
        {
            cliffMat.SetShaderParameter("u_base_mask_tex", terrain.SionMaskTex);
        }
        cliffMat.SetShaderParameter("u_map_size_meters", terrain.MapSizeMeters);

        _atmosphere = atmosphere;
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

            Vector3 bMin = new(stream.Asset.Header.BoundsMin.X, stream.Asset.Header.BoundsMin.Y, stream.Asset.Header.BoundsMin.Z);
            Vector3 bSize = new(
                stream.Asset.Header.BoundsMax.X - stream.Asset.Header.BoundsMin.X,
                stream.Asset.Header.BoundsMax.Y - stream.Asset.Header.BoundsMin.Y,
                stream.Asset.Header.BoundsMax.Z - stream.Asset.Header.BoundsMin.Z);

            _hiZEffect.UpdateClusterBinding(b =>
            {
                b.Active = true;
                b.ClusterCount = stream.Asset.ClusterCount;
                b.MaxCandidateOccluded = stream.MaxCandidateOccluded;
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

            _hiZEffect.UpdateRcgaBinding(b =>
            {
                b.SkyViewTex = baked?.SkyViewTexture;
                b.SunDir = atmosphere.LiveSunDirection;
                b.SunEnergy = atmosphere.LiveSunEnergy;
                b.SunColor = atmosphere.LiveSunColor;
                b.HorizonElevRad = baked?.HorizonElevationRad ?? -0.0124f;
                b.SkyExposure = atmosphere.LiveSkyExposure;
                b.NightFactor = atmosphere.NightFactor;
            });
        }
    }

    private void EnsureSharedRenderingServerObjects()
    {
        if (_sharedRsAllocated)
        {
            return;
        }

        // 1. Shared dummy non-indexed 372-vertex ArrayMesh (124 tris max)
        var verts = new Vector3[DummyMeshVertexCount];
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = verts;
        _dummyMesh = new ArrayMesh();
        _dummyMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);

        var farVerts = new Vector3[FarDummyMeshVertexCount];
        var farArrays = new Godot.Collections.Array();
        farArrays.Resize((int)Mesh.ArrayType.Max);
        farArrays[(int)Mesh.ArrayType.Vertex] = farVerts;
        _farDummyMesh = new ArrayMesh();
        _farDummyMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, farArrays);

        _pageAtlasTex2dRd = new Texture2Drd();
        _sharedRsAllocated = true;

        // Initialize shared RD resources + bind valid dummy 8192x1 RGBA16UI page atlas before first draw
        RenderingServer.CallOnRenderThread(Callable.From(RenderThreadInitBaseResources));
    }

    private void EnsureStreamRenderingServerObjects(ClusterStream stream)
    {
        if (stream.MultiMeshesAllocated)
        {
            return;
        }

        EnsureSharedRenderingServerObjects();

        Shader shader = GD.Load<Shader>(stream.ShaderPath)
            ?? throw new InvalidOperationException($"ClusterLodRenderer: failed to load '{stream.ShaderPath}'.");
        stream.Material = new ShaderMaterial { Shader = shader };
        stream.Material.SetShaderParameter("u_page_atlas", _pageAtlasTex2dRd!);
        if (stream.Id == ClusterStreamId.CityRcga)
        {
            Shader rcgaShadowShader = GD.Load<Shader>(RcgaShadowShaderPath)
                ?? throw new InvalidOperationException($"ClusterLodRenderer: failed to load '{RcgaShadowShaderPath}'.");
            stream.ShadowMaterial = new ShaderMaterial { Shader = rcgaShadowShader };
            stream.ShadowMaterial.SetShaderParameter("u_page_atlas", _pageAtlasTex2dRd!);
        }
        else if (stream.Id == ClusterStreamId.Foliage)
        {
            Shader foliageOpaqueShader = GD.Load<Shader>(FoliageOpaqueShaderPath)
                ?? throw new InvalidOperationException($"ClusterLodRenderer: failed to load '{FoliageOpaqueShaderPath}'.");
            stream.FarMaterial = new ShaderMaterial { Shader = foliageOpaqueShader };
            stream.FarMaterial.SetShaderParameter("u_page_atlas", _pageAtlasTex2dRd!);

            Shader foliageShadowShader = GD.Load<Shader>(FoliageShadowShaderPath)
                ?? throw new InvalidOperationException($"ClusterLodRenderer: failed to load '{FoliageShadowShaderPath}'.");
            stream.ShadowMaterial = new ShaderMaterial { Shader = foliageShadowShader };
            stream.ShadowMaterial.SetShaderParameter("u_page_atlas", _pageAtlasTex2dRd!);
        }
        else if (stream.Id == ClusterStreamId.CityKit)
        {
            if (stream.MaxShadowInstances > 0)
            {
                stream.ShadowMaterial = new ShaderMaterial { Shader = shader };
                stream.ShadowMaterial.SetShaderParameter("u_page_atlas", _pageAtlasTex2dRd!);
            }
        }
        else if (stream.Id == ClusterStreamId.RigidSections)
        {
            stream.Material.SetShaderParameter("u_is_shadow_pass", false);
            stream.ShadowMaterial = new ShaderMaterial { Shader = shader };
            stream.ShadowMaterial.SetShaderParameter("u_page_atlas", _pageAtlasTex2dRd!);
            stream.ShadowMaterial.SetShaderParameter("u_is_shadow_pass", true);
        }

        // Exact MultiMesh setup sequence (Soul Fix #2 & Cut 4b):
        // SetMesh -> AllocateData -> (optional multimesh_set_indirect_motion_vectors) -> GetBufferRdRid!
        var initialBounds = new Aabb(new Vector3(-2000f, -500f, -2000f), new Vector3(4000f, 2000f, 4000f));

        stream.MainMmRid = RenderingServer.MultimeshCreate();
        RenderingServer.MultimeshSetMesh(stream.MainMmRid, _dummyMesh!.GetRid());
        RenderingServer.MultimeshAllocateData(
            stream.MainMmRid,
            stream.MaxMainInstances,
            RenderingServer.MultimeshTransformFormat.Transform3D,
            colorFormat: stream.UseColorFormat,
            customDataFormat: true,
            useIndirect: true);
        if (stream.EnableIndirectMotionVectors)
        {
            if (RenderingServer.Singleton is not null &&
                RenderingServer.Singleton.HasMethod("multimesh_set_indirect_motion_vectors"))
            {
                RenderingServer.Singleton.Call("multimesh_set_indirect_motion_vectors", stream.MainMmRid, true);
                SupportsIndirectMotionVectors = true;
            }
            else
            {
                GD.PushError("ClusterLodRenderer: RenderingServer.multimesh_set_indirect_motion_vectors is unavailable in this Godot build; disabling RigidSections indirect motion vectors.");
                SupportsIndirectMotionVectors = false;
            }
        }
        RenderingServer.MultimeshSetCustomAabb(stream.MainMmRid, initialBounds);

        if (stream.MaxFarMainInstances > 0)
        {
            stream.FarMmRid = RenderingServer.MultimeshCreate();
            ArrayMesh farDummy = stream.Id == ClusterStreamId.Foliage ? _dummyMesh! : _farDummyMesh!;
            RenderingServer.MultimeshSetMesh(stream.FarMmRid, farDummy.GetRid());
            RenderingServer.MultimeshAllocateData(
                stream.FarMmRid,
                stream.MaxFarMainInstances,
                RenderingServer.MultimeshTransformFormat.Transform3D,
                colorFormat: stream.UseColorFormat,
                customDataFormat: true,
                useIndirect: true);
            RenderingServer.MultimeshSetCustomAabb(stream.FarMmRid, initialBounds);
        }

        if (stream.MaxShadowInstances > 0)
        {
            stream.ShadowMmRid = RenderingServer.MultimeshCreate();
            ArrayMesh shadowDummy = (stream.MaxFarMainInstances > 0 && stream.Id != ClusterStreamId.Foliage)
                ? _farDummyMesh!
                : _dummyMesh!;
            RenderingServer.MultimeshSetMesh(stream.ShadowMmRid, shadowDummy.GetRid());
            RenderingServer.MultimeshAllocateData(
                stream.ShadowMmRid,
                stream.MaxShadowInstances,
                RenderingServer.MultimeshTransformFormat.Transform3D,
                colorFormat: stream.UseColorFormat,
                customDataFormat: true,
                useIndirect: true);
            RenderingServer.MultimeshSetCustomAabb(stream.ShadowMmRid, initialBounds);
        }

        Rid scenarioRid = GetWorld3D()?.Scenario ?? new Rid();

        stream.MainInstRid = RenderingServer.InstanceCreate();
        RenderingServer.InstanceSetBase(stream.MainInstRid, stream.MainMmRid);
        if (scenarioRid.IsValid)
        {
            RenderingServer.InstanceSetScenario(stream.MainInstRid, scenarioRid);
        }
        RenderingServer.InstanceGeometrySetMaterialOverride(stream.MainInstRid, stream.Material.GetRid());
        RenderingServer.InstanceGeometrySetCastShadowsSetting(stream.MainInstRid, RenderingServer.ShadowCastingSetting.Off);
        RenderingServer.InstanceSetVisible(stream.MainInstRid, false);

        if (stream.FarMmRid.IsValid)
        {
            stream.FarInstRid = RenderingServer.InstanceCreate();
            RenderingServer.InstanceSetBase(stream.FarInstRid, stream.FarMmRid);
            if (scenarioRid.IsValid)
            {
                RenderingServer.InstanceSetScenario(stream.FarInstRid, scenarioRid);
            }
            Rid farMatRid = (stream.FarMaterial ?? stream.Material).GetRid();
            RenderingServer.InstanceGeometrySetMaterialOverride(stream.FarInstRid, farMatRid);
            RenderingServer.InstanceGeometrySetCastShadowsSetting(stream.FarInstRid, RenderingServer.ShadowCastingSetting.Off);
            RenderingServer.InstanceSetVisible(stream.FarInstRid, false);
        }

        if (stream.ShadowMmRid.IsValid)
        {
            stream.ShadowInstRid = RenderingServer.InstanceCreate();
            RenderingServer.InstanceSetBase(stream.ShadowInstRid, stream.ShadowMmRid);
            if (scenarioRid.IsValid)
            {
                RenderingServer.InstanceSetScenario(stream.ShadowInstRid, scenarioRid);
            }
            Rid shadowMatRid = (stream.ShadowMaterial ?? stream.Material).GetRid();
            RenderingServer.InstanceGeometrySetMaterialOverride(stream.ShadowInstRid, shadowMatRid);
            RenderingServer.InstanceGeometrySetCastShadowsSetting(stream.ShadowInstRid, RenderingServer.ShadowCastingSetting.ShadowsOnly);
            RenderingServer.InstanceSetVisible(stream.ShadowInstRid, false);
        }

        stream.MultiMeshesAllocated = true;
    }

    private void UploadStreamAssetToGpu(ClusterStream stream, ClusterLodAsset asset)
    {
        Vector3 bMin = new(asset.Header.BoundsMin.X, asset.Header.BoundsMin.Y, asset.Header.BoundsMin.Z);
        Vector3 bMax = new(asset.Header.BoundsMax.X, asset.Header.BoundsMax.Y, asset.Header.BoundsMax.Z);
        Vector3 bSize = bMax - bMin;
        var boundsAabb = new Aabb(bMin, bSize);

        // Soul Fix 1B: instanced foliage streams must use the world Sion arena AABB for MultiMesh frustum culling,
        // while still passing canonical tree-local bounds to the shader for vertex dequantization.
        Aabb mmAabb = stream.IsInstanced ? WorldSionAabb : boundsAabb;
        if (stream.MainMmRid.IsValid)
        {
            RenderingServer.MultimeshSetCustomAabb(stream.MainMmRid, mmAabb);
        }
        if (stream.FarMmRid.IsValid)
        {
            RenderingServer.MultimeshSetCustomAabb(stream.FarMmRid, mmAabb);
        }
        if (stream.ShadowMmRid.IsValid)
        {
            RenderingServer.MultimeshSetCustomAabb(stream.ShadowMmRid, mmAabb);
        }
        bool hasTileBounds = asset.Header.Version == ClusterLodAsset.FormatVersion3 && asset.TileBounds.Length > 0;
        if (hasTileBounds)
        {
            const int texW = 512;
            byte[] tbBytes = new byte[texW * 16];
            Span<Vector4> texels = MemoryMarshal.Cast<byte, Vector4>(tbBytes.AsSpan());
            ReadOnlySpan<ClodTileBounds> tb = asset.TileBounds;
            int count = Math.Min(tb.Length, 256);
            for (int t = 0; t < count; t++)
            {
                System.Numerics.Vector3 tMin = tb[t].BoundsMin;
                System.Numerics.Vector3 tSize = tb[t].BoundsMax - tMin;
                texels[t * 2 + 0] = new Vector4(tMin.X, tMin.Y, tMin.Z, 0f);
                texels[t * 2 + 1] = new Vector4(tSize.X, tSize.Y, tSize.Z, 0f);
            }
            using Image img = Image.CreateFromData(texW, 1, false, Image.Format.Rgbaf, tbBytes);
            stream.TileBoundsTex = ImageTexture.CreateFromImage(img);
        }
        else
        {
            stream.TileBoundsTex = null;
        }

        if (stream.Material is not null)
        {
            stream.Material.SetShaderParameter("u_bounds_min", bMin);
            stream.Material.SetShaderParameter("u_bounds_size", bSize);
            if (stream.Id == ClusterStreamId.CityRcga)
            {
                if (hasTileBounds && stream.TileBoundsTex is not null)
                {
                    stream.Material.SetShaderParameter("u_tile_bounds_tex", stream.TileBoundsTex);
                }
                stream.Material.SetShaderParameter("u_has_tile_bounds", hasTileBounds);
            }
        }
        if (stream.FarMaterial is not null)
        {
            stream.FarMaterial.SetShaderParameter("u_bounds_min", bMin);
            stream.FarMaterial.SetShaderParameter("u_bounds_size", bSize);
        }
        if (stream.ShadowMaterial is not null)
        {
            stream.ShadowMaterial.SetShaderParameter("u_bounds_min", bMin);
            stream.ShadowMaterial.SetShaderParameter("u_bounds_size", bSize);
            if (stream.Id == ClusterStreamId.CityRcga)
            {
                if (hasTileBounds && stream.TileBoundsTex is not null)
                {
                    stream.ShadowMaterial.SetShaderParameter("u_tile_bounds_tex", stream.TileBoundsTex);
                }
                stream.ShadowMaterial.SetShaderParameter("u_has_tile_bounds", hasTileBounds);
            }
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

        RenderingServer.CallOnRenderThread(Callable.From(() => RenderThreadUploadStreamAsset(stream, asset, clusterBytes, clusterCount)));
    }

    private bool TryComputeCameraCutParams(
        out System.Numerics.Vector3 camPos,
        out float pxPerM,
        out float nearM,
        out System.Numerics.Vector4[] frustumPlanes)
    {
        camPos = default;
        pxPerM = 720f;
        nearM = 0.05f;
        frustumPlanes = Array.Empty<System.Numerics.Vector4>();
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
        float aspect = (float)vpSize.X / vpSize.Y;
        float fovDeg = _camera.Fov;
        nearM = MathF.Max(0.01f, _camera.Near);
        float farM = MathF.Max(nearM + 1f, _camera.Far);
        float tanHalfFov = MathF.Tan(Mathf.DegToRad(fovDeg) * 0.5f);
        pxPerM = (vpSize.Y * 0.5f) / MathF.Max(1e-4f, tanHalfFov);

        Projection rawProj = Projection.CreatePerspective(fovDeg, aspect, nearM, farM, flipFov: false);
        Projection revProj = ClusterHiZCompositorEffect.BuildVulkanReverseZProj(rawProj);
        Projection viewProj = revProj * new Projection(_camera.GlobalTransform.AffineInverse());
        ExtractFrustumPlanes(viewProj, out Vector4 f0, out Vector4 f1, out Vector4 f2, out Vector4 f3, out Vector4 f4, out Vector4 f5);
        frustumPlanes = new System.Numerics.Vector4[]
        {
            new(f0.X, f0.Y, f0.Z, f0.W),
            new(f1.X, f1.Y, f1.Z, f1.W),
            new(f2.X, f2.Y, f2.Z, f2.W),
            new(f3.X, f3.Y, f3.Z, f3.W),
            new(f4.X, f4.Y, f4.Z, f4.W),
            new(f5.X, f5.Y, f5.Z, f5.W)
        };
        return true;
    }

    private void OnFramePreDraw()
    {
        if (!IsActive || _rdFailed || _isHeadless || RenderingServer.GetRenderingDevice() is null)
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

        Vector3 sunDir = (_atmosphere is not null && GodotObject.IsInstanceValid(_atmosphere))
            ? _atmosphere.LiveSunDirection
            : new Vector3(0.45f, 0.55f, 0.70f).Normalized();

        var frameParams = new FrameDispatchParams(
            f0, f1, f2, f3, f4, f5,
            _camera.GlobalPosition,
            nearM,
            pxPerM,
            _mainErrorBudgetPx,
            _shadowErrorBudgetPx,
            _shadowMaxDistM,
            _cityKitFadeEndM,
            sunDir);

        bool activeCliffs = IsStreamActive(ClusterStreamId.ValereCliffs);
        bool activeRcga = IsStreamActive(ClusterStreamId.CityRcga);
        bool activeFoliage = IsStreamActive(ClusterStreamId.Foliage);
        bool activeCityKit = IsStreamActive(ClusterStreamId.CityKit);
        bool activeRigid = IsStreamActive(ClusterStreamId.RigidSections);

        byte[]? rigidUploadBytes = null;
        int rigidSectionCount = 0;
        bool rigidHadChanges = false;
        if (activeRigid && _rigidSectionReadyForUpload)
        {
            lock (_rigidTrackerLock)
            {
                if (_rigidTracker.IsDirty)
                {
                    rigidSectionCount = _rigidTracker.SnapshotBytesAndCommit(out rigidUploadBytes, out rigidHadChanges);
                }
            }
        }

        Rid kitDamageTexRsRid = new();
        int kitDmgW = 0;
        int kitDmgH = 0;
        Rid kitBldgBoundsTexRsRid = new();
        int kitBldgW = 0;
        int kitBldgH = 0;
        int kitBldgCount = 0;
        if (activeCityKit)
        {
            if (_cityKitWorldCity?.GlobalDamageTex is { } dmgTex && GodotObject.IsInstanceValid(dmgTex))
            {
                kitDamageTexRsRid = dmgTex.GetRid();
                kitDmgW = dmgTex.GetWidth();
                kitDmgH = dmgTex.GetHeight();
            }
            if (_bldgBoundsTex is not null && GodotObject.IsInstanceValid(_bldgBoundsTex))
            {
                kitBldgBoundsTexRsRid = _bldgBoundsTex.GetRid();
                kitBldgW = _bldgBoundsW;
                kitBldgH = _bldgBoundsH;
                kitBldgCount = _bldgBoundsCount;
            }
        }

        RenderingServer.CallOnRenderThread(Callable.From(() =>
        {
            if (!_rdInitialized || _rdFailed || _rd is null || !_pageCache.IsAnyStreamMounted)
            {
                return;
            }

            // Phase 0 (all active streams): perform ALL page uploads & cross-stream LRU evictions
            // and flush dirty residency SSBOs ONCE before ANY stream dispatches Phase 1 compute culling.
            var camPosNum = new System.Numerics.Vector3(frameParams.CamPos.X, frameParams.CamPos.Y, frameParams.CamPos.Z);
            if (SynchronousStreaming)
            {
                ReadOnlySpan<System.Numerics.Vector4> syncFrustum = stackalloc System.Numerics.Vector4[6]
                {
                    new(frameParams.Frustum0.X, frameParams.Frustum0.Y, frameParams.Frustum0.Z, frameParams.Frustum0.W),
                    new(frameParams.Frustum1.X, frameParams.Frustum1.Y, frameParams.Frustum1.Z, frameParams.Frustum1.W),
                    new(frameParams.Frustum2.X, frameParams.Frustum2.Y, frameParams.Frustum2.Z, frameParams.Frustum2.W),
                    new(frameParams.Frustum3.X, frameParams.Frustum3.Y, frameParams.Frustum3.Z, frameParams.Frustum3.W),
                    new(frameParams.Frustum4.X, frameParams.Frustum4.Y, frameParams.Frustum4.Z, frameParams.Frustum4.W),
                    new(frameParams.Frustum5.X, frameParams.Frustum5.Y, frameParams.Frustum5.Z, frameParams.Frustum5.W)
                };
                _pageCache.FlushAllStreamsForCameraSync(
                    _rd,
                    camPosNum,
                    frameParams.PxPerMeterAtUnitDist,
                    frameParams.NearM,
                    frameParams.MainErrorBudgetPx,
                    syncFrustum);
            }
            _pageCache.AdvanceFrame(camPosNum);
            if (activeCliffs)
            {
                _pageCache.DrainPendingUploadsForStream(_rd, (int)ClusterStreamId.ValereCliffs, camPosNum);
            }
            if (activeRcga)
            {
                _pageCache.DrainPendingUploadsForStream(_rd, (int)ClusterStreamId.CityRcga, camPosNum);
            }
            if (activeRigid && !_rigidPinAllPages)
            {
                _pageCache.DrainPendingUploadsForStream(_rd, (int)ClusterStreamId.RigidSections, camPosNum);
            }
            _pageCache.FlushAllDirtyResidency(_rd);

            // Phase 1 (all active streams): GPU frustum + resident DAG cut + shadow cull
            if (activeCliffs)
            {
                RenderThreadDispatchPhase1(_streams[(int)ClusterStreamId.ValereCliffs], frameParams);
            }
            if (activeRcga)
            {
                RenderThreadDispatchPhase1(_streams[(int)ClusterStreamId.CityRcga], frameParams);
            }
            if (activeFoliage)
            {
                RenderThreadDispatchFoliage(_streams[(int)ClusterStreamId.Foliage], frameParams);
            }
            if (activeCityKit)
            {
                RenderThreadDispatchCityKit(
                    _streams[(int)ClusterStreamId.CityKit],
                    frameParams,
                    kitDamageTexRsRid,
                    kitDmgW,
                    kitDmgH,
                    kitBldgBoundsTexRsRid,
                    kitBldgW,
                    kitBldgH,
                    kitBldgCount);
            }
            if (activeRigid)
            {
                if (rigidHadChanges &&
                    rigidUploadBytes is not null &&
                    _rigidInstanceSsboRd.IsValid)
                {
                    if (rigidSectionCount > 0)
                    {
                        uint byteLen = (uint)(rigidSectionCount * GpuRigidInstanceBytes);
                        _rd.BufferUpdate(_rigidInstanceSsboRd, 0u, byteLen, rigidUploadBytes);
                    }
                    _rigidUploadedSectionCount = rigidSectionCount;
                }
                RenderThreadDispatchRigidSections(_streams[(int)ClusterStreamId.RigidSections], frameParams);
            }
        }));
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
        if (!TryCompileComputeFromFile(rd, FoliageCullInstancesShaderPath, "clod_foliage_cull_instances", out _foliageStageAShaderRid, out _foliageStageAPipeRid))
        {
            _rdFailed = true;
            return;
        }
        if (!TryCompileComputeFromFile(rd, FoliageCullClustersShaderPath, "clod_foliage_cull_clusters", out _foliageStageBShaderRid, out _foliageStageBPipeRid))
        {
            _rdFailed = true;
            return;
        }
        if (!TryCompileComputeFromFile(rd, KitCullInstancesShaderPath, "clod_kit_cull_instances", out _kitStageAShaderRid, out _kitStageAPipeRid))
        {
            _rdFailed = true;
            return;
        }
        if (!TryCompileComputeFromFile(rd, KitCullClustersShaderPath, "clod_kit_cull_clusters", out _kitStageBShaderRid, out _kitStageBPipeRid))
        {
            _rdFailed = true;
            return;
        }
        if (!TryCompileComputeFromFile(rd, RigidSectionsCullInstancesShaderPath, "clod_rigid_cull_instances", out _rigidStageAShaderRid, out _rigidStageAPipeRid))
        {
            _rdFailed = true;
            return;
        }
        if (!TryCompileComputeFromFile(rd, RigidSectionsCullClustersShaderPath, "clod_rigid_cull_clusters", out _rigidStageBShaderRid, out _rigidStageBPipeRid))
        {
            _rdFailed = true;
            return;
        }

        _cullUboRid = rd.UniformBufferCreate(CullPhase1UboBytes);
        _foliageCullUboRid = rd.UniformBufferCreate(FoliageCullUboBytes);
        _foliageNearWorklistSsboRd = rd.StorageBufferCreate((uint)(8 + FoliageMaxNearTrees * 8));
        // Soul Fix 2A: indirect dispatch buffer MUST carry StorageBufferUsage.Indirect!
        _foliageStageBDispatchCmdRd = rd.StorageBufferCreate(16u, Array.Empty<byte>(), RenderingDevice.StorageBufferUsage.Indirect);

        _kitCullUboRid = rd.UniformBufferCreate(KitCullUboBytes);
        _kitNearWorklistSsboRd = rd.StorageBufferCreate((uint)(8 + CityKitMaxNearBays * 4));
        _kitStageBDispatchCmdRd = rd.StorageBufferCreate(16u, Array.Empty<byte>(), RenderingDevice.StorageBufferUsage.Indirect);

        _rigidCullUboRid = rd.UniformBufferCreate(RigidCullUboBytes);
        _rigidInstanceSsboRd = rd.StorageBufferCreate((uint)(RigidSectionsMaxCapacity * GpuRigidInstanceBytes));
        _rigidNearWorklistSsboRd = rd.StorageBufferCreate((uint)(8 + RigidSectionsMaxNear * 8));
        _rigidStageBDispatchCmdRd = rd.StorageBufferCreate(16u, Array.Empty<byte>(), RenderingDevice.StorageBufferUsage.Indirect);

        var fbDmgFmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = RenderingDevice.DataFormat.R8G8B8A8Unorm,
            Width = 1,
            Height = 1,
            Depth = 1,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit
        };
        _fallbackDamageTexRd = rd.TextureCreate(fbDmgFmt, new RDTextureView(), new Godot.Collections.Array<byte[]> { new byte[4] });

        var fbBldgFmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = RenderingDevice.DataFormat.R32G32B32A32Sfloat,
            Width = 1,
            Height = 1,
            Depth = 1,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit
        };
        _fallbackBldgBoundsTexRd = rd.TextureCreate(fbBldgFmt, new RDTextureView(), new Godot.Collections.Array<byte[]> { new byte[16] });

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

        _rdInitialized = true;
    }

    private void RenderThreadUploadStreamAsset(ClusterStream stream, ClusterLodAsset asset, byte[] clusterBytes, int clusterCount)
    {
        if (!_rdInitialized)
        {
            RenderThreadInitBaseResources();
        }
        if (_rdFailed || _rd is null)
        {
            return;
        }

        if (!stream.MainCmdRd.IsValid && stream.MainMmRid.IsValid
            && (stream.MaxShadowInstances == 0 || stream.ShadowMmRid.IsValid))
        {
            stream.MainCmdRd = RenderingServer.MultimeshGetCommandBufferRdRid(stream.MainMmRid);
            stream.MainBufRd = RenderingServer.MultimeshGetBufferRdRid(stream.MainMmRid);
            if (stream.ShadowMmRid.IsValid)
            {
                stream.ShadowCmdRd = RenderingServer.MultimeshGetCommandBufferRdRid(stream.ShadowMmRid);
                stream.ShadowBufRd = RenderingServer.MultimeshGetBufferRdRid(stream.ShadowMmRid);
            }
            if (stream.FarMmRid.IsValid)
            {
                stream.FarCmdRd = RenderingServer.MultimeshGetCommandBufferRdRid(stream.FarMmRid);
                stream.FarBufRd = RenderingServer.MultimeshGetBufferRdRid(stream.FarMmRid);
            }
            if (!stream.MainCmdRd.IsValid || !stream.MainBufRd.IsValid
                || (stream.ShadowMmRid.IsValid && (!stream.ShadowCmdRd.IsValid || !stream.ShadowBufRd.IsValid))
                || (stream.FarMmRid.IsValid && (!stream.FarCmdRd.IsValid || !stream.FarBufRd.IsValid)))
            {
                GD.PrintErr($"ClusterLodRenderer: failed to obtain indirect MultiMesh RD buffer RIDs for stream {stream.Id}.");
                _rdFailed = true;
                return;
            }
        }

        if (!stream.CandidateOccludedSsboRd.IsValid)
        {
            stream.CandidateOccludedSsboRd = _rd.StorageBufferCreate((uint)((1 + stream.MaxCandidateOccluded) * 4));
        }

        if (stream.ClusterDescSsboRd.IsValid)
        {
            _rd.FreeRid(stream.ClusterDescSsboRd);
            stream.ClusterDescSsboRd = new Rid();
        }

        if (_pageAtlasTex2dRd is not null && _dummyPageAtlasRd.IsValid && !_pageCache.PageAtlasTexRd.IsValid)
        {
            _pageAtlasTex2dRd.TextureRdRid = _dummyPageAtlasRd;
        }

        stream.ClusterDescSsboRd = _rd.StorageBufferCreate((uint)clusterBytes.Length, clusterBytes);
        bool pinAll = stream.Id == ClusterStreamId.RigidSections ? _rigidPinAllPages : stream.PinAllPages;
        bool cacheOk = _pageCache.MountStream(_rd, (int)stream.Id, asset, pinAllPages: pinAll);
        if (!stream.ClusterDescSsboRd.IsValid || !cacheOk || !_pageCache.PageAtlasTexRd.IsValid)
        {
            GD.PrintErr($"ClusterLodRenderer: failed to upload cluster descriptors or mount ClusterPageCache for stream {stream.Id}.");
            _rdFailed = true;
            return;
        }

        if (_pageAtlasTex2dRd is not null)
        {
            _pageAtlasTex2dRd.TextureRdRid = _pageCache.PageAtlasTexRd;
        }
        stream.UploadedClusterCount = clusterCount;
        stream.UploadedPageCount = asset.PageCount;
        stream.UploadedGroupCount = asset.DagGroupCount;

        if (_hiZEffect is not null)
        {
            Rid atlasRd = _pageCache.PageAtlasTexRd;
            if (stream.Id == ClusterStreamId.ValereCliffs && stream.EnableHiZCulling)
            {
                Rid descRd = stream.ClusterDescSsboRd;
                Rid candRd = stream.CandidateOccludedSsboRd;
                Rid pageResRd = _pageCache.GetPageResidentSsboRd((int)stream.Id);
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
            else if (stream.Id == ClusterStreamId.CityRcga && stream.EnableHiZCulling)
            {
                Rid descRd = stream.ClusterDescSsboRd;
                Rid candRd = stream.CandidateOccludedSsboRd;
                Rid pageResRd = _pageCache.GetPageResidentSsboRd((int)stream.Id);
                int pageCount = asset.PageCount;
                _hiZEffect.UpdateRcgaBinding(b =>
                {
                    b.ClusterDescSsboRd = descRd;
                    b.CandidateOccludedSsboRd = candRd;
                    b.PageAtlasTexRd = atlasRd;
                    b.PageResidentSsboRd = pageResRd;
                    b.PageCount = pageCount;
                });
                _hiZEffect.ResetTemporalHistory();
            }

            // Keep Hi-Z atlas RID in sync on all mounted Hi-Z streams in case MountStream reallocated the shared atlas
            if (stream.Id != ClusterStreamId.ValereCliffs && _pageCache.IsStreamMounted((int)ClusterStreamId.ValereCliffs))
            {
                _hiZEffect.UpdateClusterBinding(b => { b.PageAtlasTexRd = atlasRd; });
            }
            if (stream.Id != ClusterStreamId.CityRcga && _pageCache.IsStreamMounted((int)ClusterStreamId.CityRcga))
            {
                _hiZEffect.UpdateRcgaBinding(b => { b.PageAtlasTexRd = atlasRd; });
            }
        }
    }

    private void RenderThreadUploadFoliageInstances(
        byte[] treeBytes,
        int treeCount,
        byte[] archBytes,
        int archCount,
        int maxArchChunks,
        byte[] zeroStates)
    {
        if (!_rdInitialized)
        {
            RenderThreadInitBaseResources();
        }
        if (_rdFailed || _rd is null)
        {
            return;
        }

        if (_foliageTreeSsboRd.IsValid) { _rd.FreeRid(_foliageTreeSsboRd); _foliageTreeSsboRd = new Rid(); }
        if (_foliageArchetypeSsboRd.IsValid) { _rd.FreeRid(_foliageArchetypeSsboRd); _foliageArchetypeSsboRd = new Rid(); }
        if (_foliageTreeStateSsboRd.IsValid) { _rd.FreeRid(_foliageTreeStateSsboRd); _foliageTreeStateSsboRd = new Rid(); }

        _foliageTreeSsboRd = _rd.StorageBufferCreate((uint)treeBytes.Length, treeBytes);
        _foliageArchetypeSsboRd = _rd.StorageBufferCreate((uint)archBytes.Length, archBytes);
        _foliageTreeStateSsboRd = _rd.StorageBufferCreate((uint)zeroStates.Length, zeroStates);
        _foliageTreeStateBufferBytes = (uint)zeroStates.Length;
        _foliageUploadedTreeCount = treeCount;
        _foliageArchetypeCount = archCount;
        _foliageMaxArchetypeChunks = maxArchChunks;
    }

    private void RenderThreadDispatchFoliage(ClusterStream stream, FrameDispatchParams p)
    {
        int streamId = (int)stream.Id;
        if (!_rdInitialized || _rdFailed || _rd is null || _foliageUploadedTreeCount <= 0 || _foliageArchetypeCount <= 0
            || !_pageCache.IsStreamMounted(streamId))
        {
            return;
        }
        if (!stream.ClusterDescSsboRd.IsValid || !stream.MainCmdRd.IsValid || !stream.MainBufRd.IsValid
            || !stream.FarCmdRd.IsValid || !stream.FarBufRd.IsValid
            || !stream.ShadowCmdRd.IsValid || !stream.ShadowBufRd.IsValid
            || !_foliageTreeSsboRd.IsValid || !_foliageArchetypeSsboRd.IsValid || !_foliageTreeStateSsboRd.IsValid
            || !_foliageNearWorklistSsboRd.IsValid || !_foliageStageBDispatchCmdRd.IsValid)
        {
            return;
        }

        bool hasPrevHiZ = false;
        Rid prevHiZRd = _fallbackHiZRid;
        Vector2I hiZSize = new(1, 1);
        int hiZMips = 1;
        Projection prevVp = Projection.Identity;
        Vector3 prevCamPos = p.CamPos;

        if (stream.EnableHiZCulling &&
            _hiZEffect is not null &&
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

        // Organic foliage crowns tolerate ~2.4px screen-space error while keeping mid/far telephoto
        // crowns crisp; split distant trees (> leafCutoutDistM) to opaque Early-Z FarMmRid.
        float foliageMainErrPx = p.MainErrorBudgetPx * 2.4f;
        float foliageShadowErrPx = MathF.Max(p.ShadowErrorBudgetPx * 1.5f, 6.0f);
        float foliageShadowMaxDistM = MathF.Min(p.ShadowMaxDistM, 160f);
        float leafCutoutDistM = 85f * Math.Clamp(p.PxPerMeterAtUnitDist / 677f, 1f, 2.5f);

        var ubo = new FoliageCullUbo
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
            LodParams = new Vector4(p.PxPerMeterAtUnitDist, foliageMainErrPx, foliageShadowErrPx, foliageShadowMaxDistM),
            TreeCount = (uint)_foliageUploadedTreeCount,
            MaxMainInstances = (uint)stream.MaxMainInstances,
            MaxShadowInstances = (uint)stream.MaxShadowInstances,
            MaxNearTrees = FoliageMaxNearTrees,
            MaxArchetypeChunks = (uint)_foliageMaxArchetypeChunks,
            PageCount = (uint)stream.UploadedPageCount,
            GroupCount = (uint)stream.UploadedGroupCount,
            ArchetypeCount = (uint)_foliageArchetypeCount,
            HasPrevHiZ = hasPrevHiZ ? 1u : 0u,
            HiZWidth = (uint)hiZSize.X,
            HiZHeight = (uint)hiZSize.Y,
            HiZMipCount = (uint)hiZMips,
            PrevCamAndCutout = new Vector4(prevCamPos.X, prevCamPos.Y, prevCamPos.Z, leafCutoutDistM),
            SunDirAndReach = new Vector4(p.SunDir.X, p.SunDir.Y, p.SunDir.Z, 45f),
            MaxFarMainInstances = (uint)stream.MaxFarMainInstances
        };
        MemoryMarshal.Write(_foliageCullUboBytes.AsSpan(0, (int)FoliageCullUboBytes), in ubo);
        _rd.BufferUpdate(_foliageCullUboRid, 0u, FoliageCullUboBytes, _foliageCullUboBytes);

        Rid pageResRd = _pageCache.GetPageResidentSsboRd(streamId);
        Rid groupResRd = _pageCache.GetGroupResidentSsboRd(streamId);

        static RDUniform MakeUbo(int binding, Rid rid)
        {
            var u = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = binding };
            u.AddId(rid);
            return u;
        }
        static RDUniform MakeSsbo(int binding, Rid rid)
        {
            var u = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = binding };
            u.AddId(rid);
            return u;
        }
        var uPrevHiZ = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 14 };
        uPrevHiZ.AddId(_nearestMipSamplerRid);
        uPrevHiZ.AddId(prevHiZRd);

        Rid uSetA = UniformSetCacheRD.GetCache(
            _foliageStageAShaderRid,
            0,
            new Godot.Collections.Array<RDUniform>
            {
                MakeUbo(0, _foliageCullUboRid),
                MakeSsbo(1, _foliageTreeSsboRd),
                MakeSsbo(2, _foliageArchetypeSsboRd),
                MakeSsbo(3, stream.ClusterDescSsboRd),
                MakeSsbo(4, pageResRd),
                MakeSsbo(5, _foliageTreeStateSsboRd),
                MakeSsbo(6, stream.MainCmdRd),
                MakeSsbo(7, stream.MainBufRd),
                MakeSsbo(8, stream.ShadowCmdRd),
                MakeSsbo(9, stream.ShadowBufRd),
                MakeSsbo(10, _foliageNearWorklistSsboRd),
                MakeSsbo(11, _foliageStageBDispatchCmdRd),
                MakeSsbo(12, stream.FarCmdRd),
                MakeSsbo(13, stream.FarBufRd),
                uPrevHiZ
            });

        Rid uSetB = UniformSetCacheRD.GetCache(
            _foliageStageBShaderRid,
            0,
            new Godot.Collections.Array<RDUniform>
            {
                MakeUbo(0, _foliageCullUboRid),
                MakeSsbo(1, _foliageTreeSsboRd),
                MakeSsbo(2, _foliageArchetypeSsboRd),
                MakeSsbo(3, stream.ClusterDescSsboRd),
                MakeSsbo(4, pageResRd),
                MakeSsbo(5, groupResRd),
                MakeSsbo(6, _foliageTreeStateSsboRd),
                MakeSsbo(7, stream.MainCmdRd),
                MakeSsbo(8, stream.MainBufRd),
                MakeSsbo(9, stream.ShadowCmdRd),
                MakeSsbo(10, stream.ShadowBufRd),
                MakeSsbo(11, _foliageNearWorklistSsboRd),
                MakeSsbo(12, stream.FarCmdRd),
                MakeSsbo(13, stream.FarBufRd)
            });

        uint treeGroups = (uint)((_foliageUploadedTreeCount + 63) / 64);

        long cl = _rd.ComputeListBegin();
        _rd.ComputeListBindComputePipeline(cl, _foliageStageAPipeRid);
        _rd.ComputeListBindUniformSet(cl, uSetA, 0);

        // Stage A Mode 0: reset indirect draw commands, NearWorkCount, and StageBDispatchCmd
        _rd.ComputeListSetPushConstant(cl, _mode0PushBytes, (uint)_mode0PushBytes.Length);
        _rd.ComputeListDispatch(cl, 1u, 1u, 1u);
        _rd.ComputeListAddBarrier(cl);

        // Stage A Mode 1: per-tree frustum + shadow distance + distant root direct-emit + near worklist append
        _rd.ComputeListSetPushConstant(cl, _mode1PushBytes, (uint)_mode1PushBytes.Length);
        _rd.ComputeListDispatch(cl, Math.Max(1u, treeGroups), 1u, 1u);
        _rd.ComputeListAddBarrier(cl);

        // Stage A Mode 2: clamp NearWorkCount <= 8_192 and write StageBDispatchCmd.x
        _rd.ComputeListSetPushConstant(cl, _mode2PushBytes, (uint)_mode2PushBytes.Length);
        _rd.ComputeListDispatch(cl, 1u, 1u, 1u);
        _rd.ComputeListAddBarrier(cl);

        // Stage B Mode 1: indirect dispatch over near trees x archetype cluster chunks
        _rd.ComputeListBindComputePipeline(cl, _foliageStageBPipeRid);
        _rd.ComputeListBindUniformSet(cl, uSetB, 0);
        _rd.ComputeListSetPushConstant(cl, _mode1PushBytes, (uint)_mode1PushBytes.Length);
        _rd.ComputeListDispatchIndirect(cl, _foliageStageBDispatchCmdRd, 0u);
        _rd.ComputeListAddBarrier(cl);

        // Stage B Mode 2: clamp MainCmd[1] <= 196_608 and ShadowCmd[1] <= 65_536
        _rd.ComputeListSetPushConstant(cl, _mode2PushBytes, (uint)_mode2PushBytes.Length);
        _rd.ComputeListDispatch(cl, 1u, 1u, 1u);
        _rd.ComputeListEnd();
    }

    private void RenderThreadUploadCityKitInstances(
        byte[] bayBytes,
        int bayCount,
        byte[] archBytes,
        int archCount,
        int maxArchChunks,
        byte[] zeroStates)
    {
        if (!_rdInitialized)
        {
            RenderThreadInitBaseResources();
        }
        if (_rdFailed || _rd is null)
        {
            return;
        }

        if (_kitBaySsboRd.IsValid) { _rd.FreeRid(_kitBaySsboRd); _kitBaySsboRd = new Rid(); }
        if (_kitArchSsboRd.IsValid) { _rd.FreeRid(_kitArchSsboRd); _kitArchSsboRd = new Rid(); }
        if (_kitBayStateSsboRd.IsValid) { _rd.FreeRid(_kitBayStateSsboRd); _kitBayStateSsboRd = new Rid(); }

        _kitBaySsboRd = _rd.StorageBufferCreate((uint)bayBytes.Length, bayBytes);
        _kitArchSsboRd = _rd.StorageBufferCreate((uint)archBytes.Length, archBytes);
        _kitBayStateSsboRd = _rd.StorageBufferCreate((uint)zeroStates.Length, zeroStates);
        _kitBayStateBufferBytes = (uint)zeroStates.Length;
        _kitUploadedBayCount = bayCount;
        _kitArchetypeCount = archCount;
        _kitMaxArchetypeChunks = maxArchChunks;
    }

    private void RenderThreadDispatchCityKit(
        ClusterStream stream,
        FrameDispatchParams p,
        Rid damageTexRsRid,
        int dmgW,
        int dmgH,
        Rid bldgBoundsTexRsRid,
        int bldgBoundsW,
        int bldgBoundsH,
        int bldgBoundsCount)
    {
        int streamId = (int)stream.Id;
        if (!_rdInitialized || _rdFailed || _rd is null || _kitUploadedBayCount <= 0 || _kitArchetypeCount <= 0
            || !_pageCache.IsStreamMounted(streamId))
        {
            return;
        }
        if (!stream.ClusterDescSsboRd.IsValid || !stream.MainCmdRd.IsValid || !stream.MainBufRd.IsValid
            || !_kitBaySsboRd.IsValid || !_kitArchSsboRd.IsValid || !_kitBayStateSsboRd.IsValid
            || !_kitNearWorklistSsboRd.IsValid || !_kitStageBDispatchCmdRd.IsValid)
        {
            return;
        }

        Rid dmgTexRd = damageTexRsRid.IsValid ? RenderingServer.TextureGetRdTexture(damageTexRsRid, false) : new Rid();
        bool hasDamageTex = dmgTexRd.IsValid && _rd.TextureIsValid(dmgTexRd) && dmgW > 0 && dmgH > 0;
        if (!hasDamageTex)
        {
            dmgTexRd = _fallbackDamageTexRd;
            dmgW = 1;
            dmgH = 1;
        }

        Rid bldgBoundsTexRd = bldgBoundsTexRsRid.IsValid ? RenderingServer.TextureGetRdTexture(bldgBoundsTexRsRid, false) : new Rid();
        bool hasBldgBounds = bldgBoundsTexRd.IsValid && _rd.TextureIsValid(bldgBoundsTexRd) && bldgBoundsW > 0 && bldgBoundsH > 0 && bldgBoundsCount > 0;
        if (!hasBldgBounds)
        {
            bldgBoundsTexRd = _fallbackBldgBoundsTexRd;
            bldgBoundsW = 1;
            bldgBoundsH = 1;
            bldgBoundsCount = 0;
        }

        bool hasPrevHiZ = false;
        Rid prevHiZRd = _fallbackHiZRid;
        Vector2I hiZSize = new(1, 1);
        int hiZMips = 1;
        Projection prevVp = Projection.Identity;
        Vector3 prevCamPos = p.CamPos;

        if (stream.EnableHiZCulling &&
            _hiZEffect is not null &&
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

        float kitMainErrPx = p.MainErrorBudgetPx * 2.4f;
        float kitFadeEndM = p.KitFadeEndM;
        float kitShadowMaxDistM = MathF.Min(p.ShadowMaxDistM, 65f);

        var ubo = new KitCullUbo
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
            LodParams = new Vector4(p.PxPerMeterAtUnitDist, kitMainErrPx, kitFadeEndM, kitShadowMaxDistM),
            BayCount = (uint)_kitUploadedBayCount,
            MaxNearMainInstances = (uint)stream.MaxMainInstances,
            MaxFarMainInstances = 0u,
            MaxNearBays = CityKitMaxNearBays,
            MaxArchetypeChunks = (uint)_kitMaxArchetypeChunks,
            PageCount = (uint)stream.UploadedPageCount,
            GroupCount = (uint)stream.UploadedGroupCount,
            ArchetypeCount = (uint)_kitArchetypeCount,
            MaxShadowInstances = 0u,
            HasDamageTex = hasDamageTex ? 1u : 0u,
            DmgTexWidth = (uint)dmgW,
            DmgTexHeight = (uint)dmgH,
            HasPrevHiZ = hasPrevHiZ ? 1u : 0u,
            HiZWidth = (uint)hiZSize.X,
            HiZHeight = (uint)hiZSize.Y,
            HiZMipCount = (uint)hiZMips,
            PrevCamPos = new Vector4(prevCamPos.X, prevCamPos.Y, prevCamPos.Z, 0f),
            HasBldgBounds = hasBldgBounds ? 1u : 0u,
            BldgBoundsWidth = (uint)bldgBoundsW,
            BldgBoundsHeight = (uint)bldgBoundsH,
            BldgBoundsCount = (uint)bldgBoundsCount
        };
        MemoryMarshal.Write(_kitCullUboBytes.AsSpan(0, (int)KitCullUboBytes), in ubo);
        _rd.BufferUpdate(_kitCullUboRid, 0u, KitCullUboBytes, _kitCullUboBytes);

        Rid pageResRd = _pageCache.GetPageResidentSsboRd(streamId);
        Rid groupResRd = _pageCache.GetGroupResidentSsboRd(streamId);

        static RDUniform MakeUbo(int binding, Rid rid)
        {
            var u = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = binding };
            u.AddId(rid);
            return u;
        }
        static RDUniform MakeSsbo(int binding, Rid rid)
        {
            var u = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = binding };
            u.AddId(rid);
            return u;
        }
        var uDmg = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 13 };
        uDmg.AddId(_nearestMipSamplerRid);
        uDmg.AddId(dmgTexRd);

        var uHiZ = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 14 };
        uHiZ.AddId(_nearestMipSamplerRid);
        uHiZ.AddId(prevHiZRd);

        var uBldgBounds = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 15 };
        uBldgBounds.AddId(_nearestMipSamplerRid);
        uBldgBounds.AddId(bldgBoundsTexRd);

        Rid uSetA = UniformSetCacheRD.GetCache(
            _kitStageAShaderRid,
            0,
            new Godot.Collections.Array<RDUniform>
            {
                MakeUbo(0, _kitCullUboRid),
                MakeSsbo(1, _kitBaySsboRd),
                MakeSsbo(2, _kitArchSsboRd),
                MakeSsbo(3, stream.ClusterDescSsboRd),
                MakeSsbo(4, pageResRd),
                MakeSsbo(5, _kitBayStateSsboRd),
                MakeSsbo(6, stream.MainCmdRd),
                MakeSsbo(11, _kitNearWorklistSsboRd),
                MakeSsbo(12, _kitStageBDispatchCmdRd),
                uDmg,
                uHiZ,
                uBldgBounds
            });

        Rid uSetB = UniformSetCacheRD.GetCache(
            _kitStageBShaderRid,
            0,
            new Godot.Collections.Array<RDUniform>
            {
                MakeUbo(0, _kitCullUboRid),
                MakeSsbo(1, _kitBaySsboRd),
                MakeSsbo(2, _kitArchSsboRd),
                MakeSsbo(3, stream.ClusterDescSsboRd),
                MakeSsbo(4, pageResRd),
                MakeSsbo(5, groupResRd),
                MakeSsbo(6, stream.MainCmdRd),
                MakeSsbo(7, stream.MainBufRd),
                MakeSsbo(8, _kitNearWorklistSsboRd)
            });

        uint bayGroups = (uint)((_kitUploadedBayCount + 63) / 64);

        long cl = _rd.ComputeListBegin();
        _rd.ComputeListBindComputePipeline(cl, _kitStageAPipeRid);
        _rd.ComputeListBindUniformSet(cl, uSetA, 0);

        // Stage A Mode 0: reset indirect command, NearWorkCount, and StageBDispatchCmd
        _rd.ComputeListSetPushConstant(cl, _mode0PushBytes, (uint)_mode0PushBytes.Length);
        _rd.ComputeListDispatch(cl, 1u, 1u, 1u);
        _rd.ComputeListAddBarrier(cl);

        // Stage A Mode 1: per-bay bitset + damage check + whole-building crossfade-end cull + frustum/backface/Hi-Z + near queue
        _rd.ComputeListSetPushConstant(cl, _mode1PushBytes, (uint)_mode1PushBytes.Length);
        _rd.ComputeListDispatch(cl, Math.Max(1u, bayGroups), 1u, 1u);
        _rd.ComputeListAddBarrier(cl);

        // Stage A Mode 2: clamp NearWorkCount and write StageBDispatchCmd.x
        _rd.ComputeListSetPushConstant(cl, _mode2PushBytes, (uint)_mode2PushBytes.Length);
        _rd.ComputeListDispatch(cl, 1u, 1u, 1u);
        _rd.ComputeListAddBarrier(cl);

        // Stage B Mode 1: indirect dispatch (nearCount, 1, 1) — single workgroup per bay loops over archetype chunks
        _rd.ComputeListBindComputePipeline(cl, _kitStageBPipeRid);
        _rd.ComputeListBindUniformSet(cl, uSetB, 0);
        _rd.ComputeListSetPushConstant(cl, _mode1PushBytes, (uint)_mode1PushBytes.Length);
        _rd.ComputeListDispatchIndirect(cl, _kitStageBDispatchCmdRd, 0u);
        _rd.ComputeListAddBarrier(cl);

        // Stage B Mode 2: clamp MainCmd[1] <= CityKitNearMaxMainInstances
        _rd.ComputeListSetPushConstant(cl, _mode2PushBytes, (uint)_mode2PushBytes.Length);
        _rd.ComputeListDispatch(cl, 1u, 1u, 1u);
        _rd.ComputeListEnd();
    }

    private void RenderThreadUploadRigidArchetypes(byte[] archBytes, int archCount, int maxArchChunks)
    {
        if (!_rdInitialized)
        {
            RenderThreadInitBaseResources();
        }
        if (_rdFailed || _rd is null)
        {
            _rigidSectionReadyForUpload = false;
            return;
        }

        if (_rigidArchSsboRd.IsValid) { _rd.FreeRid(_rigidArchSsboRd); _rigidArchSsboRd = new Rid(); }
        _rigidArchSsboRd = _rd.StorageBufferCreate((uint)archBytes.Length, archBytes);
        _rigidArchetypeCount = archCount;
        _rigidMaxArchetypeChunks = maxArchChunks;
        _rigidSectionReadyForUpload = _rdInitialized
            && !_rdFailed
            && _rigidArchetypeCount > 0
            && _rigidInstanceSsboRd.IsValid
            && _rigidArchSsboRd.IsValid
            && _pageCache.IsStreamMounted((int)ClusterStreamId.RigidSections);
    }

    private void RenderThreadDispatchRigidSections(ClusterStream stream, FrameDispatchParams p)
    {
        int streamId = (int)stream.Id;
        if (!_rdInitialized || _rdFailed || _rd is null || _rigidArchetypeCount <= 0
            || !_pageCache.IsStreamMounted(streamId))
        {
            return;
        }
        if (!stream.ClusterDescSsboRd.IsValid || !stream.MainCmdRd.IsValid || !stream.MainBufRd.IsValid
            || !stream.ShadowCmdRd.IsValid || !stream.ShadowBufRd.IsValid
            || !_rigidInstanceSsboRd.IsValid || !_rigidArchSsboRd.IsValid
            || !_rigidNearWorklistSsboRd.IsValid || !_rigidStageBDispatchCmdRd.IsValid)
        {
            return;
        }

        var ubo = new RigidCullUbo
        {
            Frustum0 = p.Frustum0,
            Frustum1 = p.Frustum1,
            Frustum2 = p.Frustum2,
            Frustum3 = p.Frustum3,
            Frustum4 = p.Frustum4,
            Frustum5 = p.Frustum5,
            CamPosAndNear = new Vector4(p.CamPos.X, p.CamPos.Y, p.CamPos.Z, p.NearM),
            LodParams = new Vector4(p.PxPerMeterAtUnitDist, p.MainErrorBudgetPx, p.ShadowErrorBudgetPx, p.ShadowMaxDistM),
            SectionCount = (uint)_rigidUploadedSectionCount,
            MaxMainInstances = (uint)stream.MaxMainInstances,
            MaxShadowInstances = (uint)stream.MaxShadowInstances,
            MaxNearSections = RigidSectionsMaxNear,
            MaxArchetypeChunks = (uint)_rigidMaxArchetypeChunks,
            PageCount = (uint)stream.UploadedPageCount,
            GroupCount = (uint)stream.UploadedGroupCount,
            ArchetypeCount = (uint)_rigidArchetypeCount,
            EnableIndirectMotionVectors = (stream.EnableIndirectMotionVectors && SupportsIndirectMotionVectors) ? 1u : 0u,
            Pad0 = 0u,
            Pad1 = 0u,
            Pad2 = 0u
        };
        MemoryMarshal.Write(_rigidCullUboBytes.AsSpan(0, (int)RigidCullUboBytes), in ubo);
        _rd.BufferUpdate(_rigidCullUboRid, 0u, RigidCullUboBytes, _rigidCullUboBytes);

        Rid pageResRd = _pageCache.GetPageResidentSsboRd(streamId);
        Rid groupResRd = _pageCache.GetGroupResidentSsboRd(streamId);

        static RDUniform MakeUbo(int binding, Rid rid)
        {
            var u = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = binding };
            u.AddId(rid);
            return u;
        }
        static RDUniform MakeSsbo(int binding, Rid rid)
        {
            var u = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = binding };
            u.AddId(rid);
            return u;
        }

        Rid uSetA = UniformSetCacheRD.GetCache(
            _rigidStageAShaderRid,
            0,
            new Godot.Collections.Array<RDUniform>
            {
                MakeUbo(0, _rigidCullUboRid),
                MakeSsbo(1, _rigidInstanceSsboRd),
                MakeSsbo(2, _rigidArchSsboRd),
                MakeSsbo(3, stream.ClusterDescSsboRd),
                MakeSsbo(4, pageResRd),
                MakeSsbo(5, stream.MainCmdRd),
                MakeSsbo(6, stream.MainBufRd),
                MakeSsbo(7, stream.ShadowCmdRd),
                MakeSsbo(8, stream.ShadowBufRd),
                MakeSsbo(9, _rigidNearWorklistSsboRd),
                MakeSsbo(10, _rigidStageBDispatchCmdRd)
            });

        Rid uSetB = UniformSetCacheRD.GetCache(
            _rigidStageBShaderRid,
            0,
            new Godot.Collections.Array<RDUniform>
            {
                MakeUbo(0, _rigidCullUboRid),
                MakeSsbo(1, _rigidInstanceSsboRd),
                MakeSsbo(2, _rigidArchSsboRd),
                MakeSsbo(3, stream.ClusterDescSsboRd),
                MakeSsbo(4, pageResRd),
                MakeSsbo(5, groupResRd),
                MakeSsbo(6, stream.MainCmdRd),
                MakeSsbo(7, stream.MainBufRd),
                MakeSsbo(8, stream.ShadowCmdRd),
                MakeSsbo(9, stream.ShadowBufRd),
                MakeSsbo(10, _rigidNearWorklistSsboRd)
            });

        long cl = _rd.ComputeListBegin();
        _rd.ComputeListBindComputePipeline(cl, _rigidStageAPipeRid);
        _rd.ComputeListBindUniformSet(cl, uSetA, 0);

        // Stage A Mode 0: reset indirect draw commands, NearWorkCount, and StageBDispatchCmd
        _rd.ComputeListSetPushConstant(cl, _mode0PushBytes, (uint)_mode0PushBytes.Length);
        _rd.ComputeListDispatch(cl, 1u, 1u, 1u);
        _rd.ComputeListAddBarrier(cl);

        if (_rigidUploadedSectionCount > 0)
        {
            uint sectionGroups = (uint)((_rigidUploadedSectionCount + 63) / 64);

            // Stage A Mode 1: per-section frustum + shadow distance + paired distant root emit + near worklist append
            _rd.ComputeListSetPushConstant(cl, _mode1PushBytes, (uint)_mode1PushBytes.Length);
            _rd.ComputeListDispatch(cl, Math.Max(1u, sectionGroups), 1u, 1u);
            _rd.ComputeListAddBarrier(cl);

            // Stage A Mode 2: clamp NearWorkCount <= RigidSectionsMaxNear and write StageBDispatchCmd.x
            _rd.ComputeListSetPushConstant(cl, _mode2PushBytes, (uint)_mode2PushBytes.Length);
            _rd.ComputeListDispatch(cl, 1u, 1u, 1u);
            _rd.ComputeListAddBarrier(cl);

            // Stage B Mode 1: indirect dispatch over near sections x archetype cluster chunks
            _rd.ComputeListBindComputePipeline(cl, _rigidStageBPipeRid);
            _rd.ComputeListBindUniformSet(cl, uSetB, 0);
            _rd.ComputeListSetPushConstant(cl, _mode1PushBytes, (uint)_mode1PushBytes.Length);
            _rd.ComputeListDispatchIndirect(cl, _rigidStageBDispatchCmdRd, 0u);
            _rd.ComputeListAddBarrier(cl);

            // Stage B Mode 2: clamp MainCmd[1] <= RigidSectionsMaxMainInstances and ShadowCmd[1] <= RigidSectionsMaxShadowInstances
            _rd.ComputeListSetPushConstant(cl, _mode2PushBytes, (uint)_mode2PushBytes.Length);
            _rd.ComputeListDispatch(cl, 1u, 1u, 1u);
        }
        _rd.ComputeListEnd();
    }

    private void RenderThreadDispatchPhase1(ClusterStream stream, FrameDispatchParams p)
    {
        int streamId = (int)stream.Id;
        if (!_rdInitialized || _rdFailed || _rd is null || stream.UploadedClusterCount <= 0 || !_pageCache.IsStreamMounted(streamId))
        {
            return;
        }
        if (!stream.ClusterDescSsboRd.IsValid || !stream.MainCmdRd.IsValid || !stream.MainBufRd.IsValid
            || !stream.ShadowCmdRd.IsValid || !stream.ShadowBufRd.IsValid || !stream.CandidateOccludedSsboRd.IsValid)
        {
            return;
        }

        _pageCache.AcquireFeedbackSlot(_rd, streamId, out Rid feedbackSsboRd, out int ringIdx, out bool feedbackEnabled);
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

        if (stream.EnableHiZCulling &&
            _hiZEffect is not null &&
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

        bool isRcga = stream.Id == ClusterStreamId.CityRcga;
        float mainErrPx = isRcga ? p.MainErrorBudgetPx * 1.6f : p.MainErrorBudgetPx;
        float shadowErrPx = isRcga
            ? MathF.Max(p.ShadowErrorBudgetPx * 2.5f, 10.0f)
            : p.ShadowErrorBudgetPx;
        float shadowCastReachM = isRcga ? 65f : 180f;
        Vector4 distErrRamp = isRcga ? new Vector4(350f, 1100f, 1.75f, 1f) : new Vector4(0f, 0f, 1f, 0f);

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
            LodParams = new Vector4(p.PxPerMeterAtUnitDist, mainErrPx, shadowErrPx, p.ShadowMaxDistM),
            ClusterCount = (uint)stream.UploadedClusterCount,
            MaxMainInstances = (uint)stream.MaxMainInstances,
            MaxShadowInstances = (uint)stream.MaxShadowInstances,
            MaxCandidateOccluded = (uint)stream.MaxCandidateOccluded,
            HasPrevHiZ = hasPrevHiZ ? 1u : 0u,
            HiZWidth = (uint)hiZSize.X,
            HiZHeight = (uint)hiZSize.Y,
            HiZMipCount = (uint)hiZMips,
            PrevCamPos = new Vector4(prevCamPos.X, prevCamPos.Y, prevCamPos.Z, 0f),
            PageCount = (uint)stream.UploadedPageCount,
            GroupCount = (uint)stream.UploadedGroupCount,
            FeedbackGroupOffsetWords = (uint)_pageCache.GetPageBitsetWordCount(streamId),
            FeedbackEnabled = feedbackEnabled ? 1u : 0u,
            SunDirAndReach = new Vector4(p.SunDir.X, p.SunDir.Y, p.SunDir.Z, shadowCastReachM),
            DistErrRamp = distErrRamp
        };
        MemoryMarshal.Write(_cullUboBytes.AsSpan(0, (int)CullPhase1UboBytes), in ubo);
        _rd.BufferUpdate(_cullUboRid, 0u, CullPhase1UboBytes, _cullUboBytes);

        var u0 = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 0 };
        u0.AddId(_cullUboRid);
        var u1 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 1 };
        u1.AddId(stream.ClusterDescSsboRd);
        var u2 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 2 };
        u2.AddId(stream.MainCmdRd);
        var u3 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 3 };
        u3.AddId(stream.MainBufRd);
        var u4 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 4 };
        u4.AddId(stream.ShadowCmdRd);
        var u5 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 5 };
        u5.AddId(stream.ShadowBufRd);
        var u6 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 6 };
        u6.AddId(stream.CandidateOccludedSsboRd);
        var u7 = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 7 };
        u7.AddId(_nearestMipSamplerRid);
        u7.AddId(prevHiZRd);
        var u8 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 8 };
        u8.AddId(_pageCache.GetPageResidentSsboRd(streamId));
        var u9 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 9 };
        u9.AddId(_pageCache.GetGroupResidentSsboRd(streamId));
        var u10 = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 10 };
        u10.AddId(feedbackSsboRd);

        Rid uSet = UniformSetCacheRD.GetCache(
            _cullShaderRid,
            0,
            new Godot.Collections.Array<RDUniform> { u0, u1, u2, u3, u4, u5, u6, u7, u8, u9, u10 });

        uint groups = (uint)((stream.UploadedClusterCount + 63) / 64);

        long cl = _rd.ComputeListBegin();
        _rd.ComputeListBindComputePipeline(cl, _cullPipeRid);
        _rd.ComputeListBindUniformSet(cl, uSet, 0);

        // Mode 0: reset indirect instance counts & candidate counter (preserving vertexCount=372u)
        _rd.ComputeListSetPushConstant(cl, _mode0PushBytes, (uint)_mode0PushBytes.Length);
        _rd.ComputeListDispatch(cl, 1u, 1u, 1u);

        _rd.ComputeListAddBarrier(cl);

        // Mode 1: evaluate resident DAG cut + frustum + optional previous-frame Hi-Z + shadow distance + feedback
        _rd.ComputeListSetPushConstant(cl, _mode1PushBytes, (uint)_mode1PushBytes.Length);
        _rd.ComputeListDispatch(cl, Math.Max(1u, groups), 1u, 1u);

        _rd.ComputeListAddBarrier(cl);

        // Mode 2: clamp mainCmd[1], shadowCmd[1], and candCount to hard buffer capacities
        _rd.ComputeListSetPushConstant(cl, _mode2PushBytes, (uint)_mode2PushBytes.Length);
        _rd.ComputeListDispatch(cl, 1u, 1u, 1u);
        _rd.ComputeListEnd();

        if (feedbackEnabled)
        {
            _pageCache.SubmitFeedbackReadback(_rd, streamId, ringIdx);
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
        string src = ComputeShaderLoader.LoadGlslSource(resPath);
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
        for (int i = 0; i < _streams.Length; i++)
        {
            ClusterStream s = _streams[i];
            if (s.MainInstRid.IsValid) { RenderingServer.FreeRid(s.MainInstRid); s.MainInstRid = new Rid(); }
            if (s.FarInstRid.IsValid) { RenderingServer.FreeRid(s.FarInstRid); s.FarInstRid = new Rid(); }
            if (s.ShadowInstRid.IsValid) { RenderingServer.FreeRid(s.ShadowInstRid); s.ShadowInstRid = new Rid(); }
            if (s.MainMmRid.IsValid) { RenderingServer.FreeRid(s.MainMmRid); s.MainMmRid = new Rid(); }
            if (s.FarMmRid.IsValid) { RenderingServer.FreeRid(s.FarMmRid); s.FarMmRid = new Rid(); }
            if (s.ShadowMmRid.IsValid) { RenderingServer.FreeRid(s.ShadowMmRid); s.ShadowMmRid = new Rid(); }
            s.MultiMeshesAllocated = false;
        }
        _sharedRsAllocated = false;

        if (RenderingServer.GetRenderingDevice() is not null)
        {
            RenderingServer.CallOnRenderThread(Callable.From(RenderThreadDisposeResources));
        }
    }

    private void RenderThreadDisposeResources()
    {
        _rigidSectionReadyForUpload = false;
        RenderingDevice? rd = _rd;
        _rd = null;
        _rdInitialized = false;
        if (rd is null)
        {
            return;
        }

        _pageCache.DisposeRdResources(rd);
        for (int i = 0; i < _streams.Length; i++)
        {
            ClusterStream s = _streams[i];
            if (s.ClusterDescSsboRd.IsValid) { rd.FreeRid(s.ClusterDescSsboRd); s.ClusterDescSsboRd = new Rid(); }
            if (s.CandidateOccludedSsboRd.IsValid) { rd.FreeRid(s.CandidateOccludedSsboRd); s.CandidateOccludedSsboRd = new Rid(); }
        }
        if (_cullPipeRid.IsValid) { rd.FreeRid(_cullPipeRid); _cullPipeRid = new Rid(); }
        if (_cullShaderRid.IsValid) { rd.FreeRid(_cullShaderRid); _cullShaderRid = new Rid(); }
        if (_cullUboRid.IsValid) { rd.FreeRid(_cullUboRid); _cullUboRid = new Rid(); }
        if (_foliageStageAPipeRid.IsValid) { rd.FreeRid(_foliageStageAPipeRid); _foliageStageAPipeRid = new Rid(); }
        if (_foliageStageAShaderRid.IsValid) { rd.FreeRid(_foliageStageAShaderRid); _foliageStageAShaderRid = new Rid(); }
        if (_foliageStageBPipeRid.IsValid) { rd.FreeRid(_foliageStageBPipeRid); _foliageStageBPipeRid = new Rid(); }
        if (_foliageStageBShaderRid.IsValid) { rd.FreeRid(_foliageStageBShaderRid); _foliageStageBShaderRid = new Rid(); }
        if (_foliageCullUboRid.IsValid) { rd.FreeRid(_foliageCullUboRid); _foliageCullUboRid = new Rid(); }
        if (_foliageTreeSsboRd.IsValid) { rd.FreeRid(_foliageTreeSsboRd); _foliageTreeSsboRd = new Rid(); }
        if (_foliageArchetypeSsboRd.IsValid) { rd.FreeRid(_foliageArchetypeSsboRd); _foliageArchetypeSsboRd = new Rid(); }
        if (_foliageTreeStateSsboRd.IsValid) { rd.FreeRid(_foliageTreeStateSsboRd); _foliageTreeStateSsboRd = new Rid(); }
        if (_foliageNearWorklistSsboRd.IsValid) { rd.FreeRid(_foliageNearWorklistSsboRd); _foliageNearWorklistSsboRd = new Rid(); }
        if (_foliageStageBDispatchCmdRd.IsValid) { rd.FreeRid(_foliageStageBDispatchCmdRd); _foliageStageBDispatchCmdRd = new Rid(); }
        if (_kitStageAPipeRid.IsValid) { rd.FreeRid(_kitStageAPipeRid); _kitStageAPipeRid = new Rid(); }
        if (_kitStageAShaderRid.IsValid) { rd.FreeRid(_kitStageAShaderRid); _kitStageAShaderRid = new Rid(); }
        if (_kitStageBPipeRid.IsValid) { rd.FreeRid(_kitStageBPipeRid); _kitStageBPipeRid = new Rid(); }
        if (_kitStageBShaderRid.IsValid) { rd.FreeRid(_kitStageBShaderRid); _kitStageBShaderRid = new Rid(); }
        if (_kitCullUboRid.IsValid) { rd.FreeRid(_kitCullUboRid); _kitCullUboRid = new Rid(); }
        if (_kitBaySsboRd.IsValid) { rd.FreeRid(_kitBaySsboRd); _kitBaySsboRd = new Rid(); }
        if (_kitArchSsboRd.IsValid) { rd.FreeRid(_kitArchSsboRd); _kitArchSsboRd = new Rid(); }
        if (_kitBayStateSsboRd.IsValid) { rd.FreeRid(_kitBayStateSsboRd); _kitBayStateSsboRd = new Rid(); }
        if (_kitNearWorklistSsboRd.IsValid) { rd.FreeRid(_kitNearWorklistSsboRd); _kitNearWorklistSsboRd = new Rid(); }
        if (_kitStageBDispatchCmdRd.IsValid) { rd.FreeRid(_kitStageBDispatchCmdRd); _kitStageBDispatchCmdRd = new Rid(); }
        if (_rigidStageAPipeRid.IsValid) { rd.FreeRid(_rigidStageAPipeRid); _rigidStageAPipeRid = new Rid(); }
        if (_rigidStageAShaderRid.IsValid) { rd.FreeRid(_rigidStageAShaderRid); _rigidStageAShaderRid = new Rid(); }
        if (_rigidStageBPipeRid.IsValid) { rd.FreeRid(_rigidStageBPipeRid); _rigidStageBPipeRid = new Rid(); }
        if (_rigidStageBShaderRid.IsValid) { rd.FreeRid(_rigidStageBShaderRid); _rigidStageBShaderRid = new Rid(); }
        if (_rigidCullUboRid.IsValid) { rd.FreeRid(_rigidCullUboRid); _rigidCullUboRid = new Rid(); }
        if (_rigidInstanceSsboRd.IsValid) { rd.FreeRid(_rigidInstanceSsboRd); _rigidInstanceSsboRd = new Rid(); }
        if (_rigidArchSsboRd.IsValid) { rd.FreeRid(_rigidArchSsboRd); _rigidArchSsboRd = new Rid(); }
        if (_rigidNearWorklistSsboRd.IsValid) { rd.FreeRid(_rigidNearWorklistSsboRd); _rigidNearWorklistSsboRd = new Rid(); }
        if (_rigidStageBDispatchCmdRd.IsValid) { rd.FreeRid(_rigidStageBDispatchCmdRd); _rigidStageBDispatchCmdRd = new Rid(); }
        if (_fallbackDamageTexRd.IsValid) { rd.FreeRid(_fallbackDamageTexRd); _fallbackDamageTexRd = new Rid(); }
        if (_fallbackBldgBoundsTexRd.IsValid) { rd.FreeRid(_fallbackBldgBoundsTexRd); _fallbackBldgBoundsTexRd = new Rid(); }
        if (_nearestMipSamplerRid.IsValid) { rd.FreeRid(_nearestMipSamplerRid); _nearestMipSamplerRid = new Rid(); }
        if (_fallbackHiZRid.IsValid) { rd.FreeRid(_fallbackHiZRid); _fallbackHiZRid = new Rid(); }
        if (_dummyPageAtlasRd.IsValid) { rd.FreeRid(_dummyPageAtlasRd); _dummyPageAtlasRd = new Rid(); }
    }
}
