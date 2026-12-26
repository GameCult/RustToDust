using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Unified Power-of-2 CDLOD Quadtree terrain renderer for both Desert (49.152 km root,
/// +-1536 m playable) and Sion (49.152 km root, +-1536 m playable).
/// Owns both playable arena tiles (with 256-slot 388x388 GPU scar LRU pool) and outer
/// horizon relief through one unified <c>terrain_surface.gdshader</c> and 5 shared
/// power-of-2-divisible <see cref="PlaneMesh"/> grids (192, 96, 48, 24, 12) with 2:1
/// edge-snap and geomorphing via <c>INSTANCE_CUSTOM</c> (plus pooled 96m scar sub-leaves).
/// </summary>
public partial class TerrainRenderer : Node3D
{
    public const int DeltaTexSize = 388;
    public const float InnerTexelSpan = 384.0f;
    public const float GutterStartIndex = 2.0f;
    public const float GutterCenterOffset = 2.5f;
    public const int MaxGpuScarTiles = TerrainField.RequiredSionGpuScarTiles;
    public const int MaxDirtyRebakesPerSync = 4;
    public const int MaxTracksPerTile = 384;
    public const float DesertRootSizeMeters = 49_152f;
    private const int BrushStrideBytes = 48;
    private const int PushConstantBytes = 64;
    private const int MaxSsboBrushes = 8192;
    private const int GroundTintGridSize = 128;
    private const int DesertEdgeDemRes = 513;
    private const int LeadrPushConstantBytes = 48;
    private const int SionFallbackLeadrRes = 1024;
    private const int SionOuterLeadrRes = 1024;
    private const int DesertLeadrRes = 512;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct LeadrBakePush
    {
        public Vector4 DemInfo; // x=minY, y=scaleSpan (0=>raw float), z=domainSizeM, w=demGridRes
        public uint DstW;
        public uint DstH;
        public uint SrcW;
        public uint SrcH;
        public uint Stage;      // 0=BakeBaseFromDem, 1=DownsampleMip
        public uint SubSamples;
        public uint IsOuterAlps;
        public uint Reserved;
    }

    private static readonly Color DesertAlbedoClear = new(0.69f, 0.50f, 0.31f, 1.0f);
    private static readonly Color NeutralAlpineDustTint = new(0.56f, 0.53f, 0.46f, 1.0f);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct GpuBrush
    {
        public Vector4 PosRot;
        public Vector4 RadDelta;
        public Vector4 MatColor;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TileBakePush
    {
        public Vector4 TileOriginAndSpan;
        public Vector4 BaseColorAndGutter;
        public Vector4 DemInfo;
        public uint BrushStart;
        public uint BrushCount;
        public uint TexSize;
        public uint IsSion;
    }

    private sealed class TileNode
    {
        public int Tx;
        public int Tz;
        public float OriginX;
        public float OriginZ;
        public float MinY = -20f;
        public float MaxY = 60f;
        public readonly float[] SubMinY = new float[4] { -20f, -20f, -20f, -20f };
        public readonly float[] SubMaxY = new float[4] { 60f, 60f, 60f, 60f };
        public MeshInstance3D SurfaceMesh = null!;
        public ShaderMaterial SurfaceMat = null!;
        public int BakedStructuralVersion = -1;
        public int BakedVisualVersion = -1;
        public int LruSlotIndex = -1;
        public float TileQuads = 192f;
        public float SentTileQuads = -1f;
        public Vector4 SentNeighborQuads = new(-1f, -1f, -1f, -1f);
        public float SentMorphStart = -1f;
        public float SentMorphInvRange = -1f;
        public bool MarkedVisible;
    }

    private sealed class ScarSubLeaf
    {
        public MeshInstance3D MeshInst = null!;
        public ShaderMaterial Mat = null!;
        public int MapGeneration = -1;
        public int BoundSlotIndex = -1;
        public float SentTileOriginX = float.NaN;
        public float SentTileOriginZ = float.NaN;
        public float SentTileSize = -1f;
        public float SentLeafOriginX = float.NaN;
        public float SentLeafOriginZ = float.NaN;
        public float SentLeafSize = -1f;
        public float SentTileQuads = -1f;
        public Vector4 SentNeighborQuads = new(-1f, -1f, -1f, -1f);
        public float SentMorphStart = -1f;
        public float SentMorphInvRange = -1f;
    }

    private sealed class LruSlot
    {
        public int SlotIndex;
        public Rid DeltaHeightRid;
        public Rid DeltaAlbedoRid;
        public Rid UniformSetRid;
        public Texture2Drd DeltaHeightTex = null!;
        public Texture2Drd DeltaAlbedoTex = null!;
        public int AssignedTileIndex = -1;
        public ulong LastUsedSeq;
        public bool IsRdAllocated;
    }

    private sealed class PendingBakeJob
    {
        public int SlotIndex;
        public float TileOriginX;
        public float TileOriginZ;
        public float TileSize;
        public bool IsSion;
        public GpuBrush[] Brushes = Array.Empty<GpuBrush>();
    }

    private struct BatchItem
    {
        public Transform3D Xform;
        public Color Custom;
    }

    private TileNode[,]? _tiles;
    private float[]? _playableTileRelief;
    private int _gridCount;
    private float _tileSize = TerrainField.TileSize;
    private float _mapSize = TerrainField.ArenaSize;
    private float _arenaHalfExtent = TerrainField.ArenaSize * 0.5f;
    private float _rootSizeMeters = DesertRootSizeMeters;
    private int _maxDepth = 9;
    private float _desertSeedOffsetX;
    private float _desertSeedOffsetZ;

    private readonly LruSlot[] _lruPool = new LruSlot[MaxGpuScarTiles];
    private ulong _lruClock;
    private readonly List<ScarSubLeaf> _scarSubLeafPool = new(36);
    private int _mapGeneration;

    // 5 power-of-2-divisible shared Unit PlaneMeshes (Size = 1x1, scaled per node)
    private PlaneMesh _mesh192 = null!;
    private PlaneMesh _mesh96 = null!;
    private PlaneMesh _mesh48 = null!;
    private PlaneMesh _mesh24 = null!;
    private PlaneMesh _mesh12 = null!;
    private Shader _surfaceShader = null!;
    private ShaderMaterial _sharedNeutralMat = null!;

    private MultiMeshInstance3D _mmInst192 = null!;
    private MultiMeshInstance3D _mmInst96 = null!;
    private MultiMeshInstance3D _mmInst48 = null!;
    private MultiMeshInstance3D _mmInst24 = null!;
    private MultiMeshInstance3D _mmInst12 = null!;
    private readonly List<BatchItem> _batch192 = new(64);
    private readonly List<BatchItem> _batch96 = new(128);
    private readonly List<BatchItem> _batch48 = new(192);
    private readonly List<BatchItem> _batch24 = new(256);
    private readonly List<BatchItem> _batch12 = new(256);
    private float[]? _staging192;
    private float[]? _staging96;
    private float[]? _staging48;
    private float[]? _staging24;
    private float[]? _staging12;

    // Quadtree builder & frustum scratch (zero per-frame heap allocations)
    private readonly TerrainQuadtree _quadtree = new();
    private readonly (System.Numerics.Vector3 N, float D)[] _frustumPlanes = new (System.Numerics.Vector3, float)[6];

    private ImageTexture _neutralDeltaHeightTex = null!;
    private ImageTexture _neutralDeltaAlbedoTex = null!;
    private ImageTexture _zeroDem1x1Tex = null!;
    private ImageTexture _whiteSurface1x1Tex = null!;
    private ImageTexture _zeroMask1x1Tex = null!;
    private ImageTexture _neutralOuterMask1x1Tex = null!;
    private ImageTexture _blankVegDensity1x1Tex = null!;
    private ImageTexture _neutralLeadrM1Tex = null!;
    private ImageTexture _neutralLeadrM2Tex = null!;
    private TerrainPbrAssets _pbrAssets = null!;
    private TerrainQuality _terrainQuality = TerrainQuality.High;

    private Texture2Drd? _sionDemTexRd;
    private Rid _sionDemRid;
    private byte[]? _pendingSionDemUpload;
    private int _pendingSionDemRes;

    private Texture2Drd? _sionOuterDemTexRd;
    private Rid _sionOuterDemRid;
    private byte[]? _pendingSionOuterDemUpload;
    private int _pendingSionOuterDemRes;

    private ImageTexture? _sionSurfaceTex;
    private ImageTexture? _sionMaskTex;
    private ImageTexture? _sionHeroCliffMaskTex;
    private ImageTexture? _sionOuterMaskTex;
    private ImageTexture? _sionVegDensityTex;
    private bool _heroCliffActive;
    private static readonly Godot.Vector4 SionHeroCliffMaskBounds = new(0f, -750f, 780f, 650f);
    private ImageTexture? _desertEdgeDemTex;
    private TerrainField? _desertEdgeForTerrain;

    // LEADR slope-moment pyramids (zero-repack Track C RDLD v1 layout: M1=RG16F, M2=RGBA16F)
    private bool _leadrRdInitialized;
    private bool _leadrRdFailed;
    private Rid _leadrShaderRid;
    private Rid _leadrPipeRid;
    private Rid _leadrSamplerRid;
    private Rid _leadrDummyM1Rid;
    private Rid _leadrDummyM2Rid;
    private Rid _leadrDummyMaskRid;
    private readonly byte[] _leadrPushBytes = new byte[LeadrPushConstantBytes];

    private Texture2Drd? _sionLeadrM1TexRd;
    private Texture2Drd? _sionLeadrM2TexRd;
    private Rid _sionLeadrM1Rid;
    private Rid _sionLeadrM2Rid;
    private bool _hasSionInnerLeadr;
    private bool _loadedSionHasInnerLeadr;
    private RdldLeadrData? _pendingSionInnerRdld;
    private bool _pendingSionInnerBakeFromDem;

    private Texture2Drd? _outerLeadrM1TexRd;
    private Texture2Drd? _outerLeadrM2TexRd;
    private Rid _outerLeadrM1Rid;
    private Rid _outerLeadrM2Rid;
    private byte[]? _pendingOuterMaskBytes;
    private int _pendingOuterMaskW;
    private int _pendingOuterMaskH;
    private bool _hasSionOuterLeadr;
    private bool _loadedSionHasOuterLeadr;
    private bool _isSionTinMode;

    private Texture2Drd? _desertLeadrM1TexRd;
    private Texture2Drd? _desertLeadrM2TexRd;
    private Rid _desertLeadrM1Rid;
    private Rid _desertLeadrM2Rid;
    private byte[]? _pendingDesertDemBytes;
    private float _pendingDesertMapSize;
    private bool _hasDesertLeadr;
    private bool _loadedDesertHasLeadr;

    private Color[]? _groundTintGrid;
    private float _groundTintSizeM;
    private string? _loadedSionDir;
    private float _sionDemMinY;
    private float _sionDemScaleSpan;
    private float _sionDemGridRes = 1f;

    private float _outerDemMinY;
    private float _outerDemScaleSpan;
    private int _outerDemGridRes;
    private float _outerSizeMeters;
    private float _outerMinY = -50f;
    private float _outerMaxY = 4000f;
    private bool _hasSionOuterDem;
    private bool _loadedSionHasOuterTerrain;
    private const int OuterBoundsGridRes = 64;
    private float[]? _outerMinYGrid;
    private float[]? _outerMaxYGrid;

    private TerrainField? _lastTerrain;
    private SionMapData? _lastSionMap;
    private Godot.Vector3 _lastCamPos;
    private int _rebakeCursor;
    private readonly List<(int Idx, float DistSq)> _scarCandidateScratch = new(256);
    private readonly List<(int Slot, float DistSq)> _lodResidentScratch = new(MaxGpuScarTiles);

    // Render-thread compute state
    private readonly object _jobLock = new();
    private readonly List<PendingBakeJob> _pendingJobs = new();
    private readonly byte[] _ssboStagingBytes = new byte[MaxSsboBrushes * BrushStrideBytes];
    private readonly byte[] _pushBytes = new byte[PushConstantBytes];
    private volatile bool _hasQueuedRdFlush;
    private bool _rdInitialized;
    private bool _rdFailed;
    private Rid _bakeShaderRid;
    private Rid _bakePipeRid;
    private Rid _brushSsboRid;
    private Rid _demSamplerRid;
    private Rid _fallbackDem1x1Rid;

    // Synchronous test readback state
    private Rid _readbackTargetRid;
    private byte[]? _readbackResult;

    public int BakedTileCount { get; private set; }
    public int DirtyRebakes { get; private set; }
    public int ActiveLeafCount { get; private set; }
    public int VisibleLeafCount { get; private set; }
    public int VisiblePlayableLeafCount { get; private set; }
    public string DebugBatchSummary =>
        $"b192={_batch192.Count} b96={_batch96.Count} b48={_batch48.Count} b24={_batch24.Count} b12={_batch12.Count} leaves={VisibleLeafCount}/{ActiveLeafCount}";
    public float RootSizeMeters => _rootSizeMeters;
    public bool OuterLoaded => _lastSionMap is not null
        ? (_hasSionOuterDem && (_sionOuterDemTexRd is not null || RenderingServer.GetRenderingDevice() is null))
        : (_lastTerrain is not null && _desertEdgeDemTex is not null);
    public bool HasActiveSionOuterDem => _lastSionMap is not null && _hasSionOuterDem && _sionOuterDemTexRd is not null;
    public int SionAssetLoadCount { get; private set; }
    public int InvalidateAllCount { get; private set; }
    public bool IsSameSionMapBound(SionMapData? sionMap) =>
        sionMap is not null && ReferenceEquals(_lastSionMap, sionMap) && _tiles is not null;
    public bool ActiveHasOuterDemUniform
    {
        get
        {
            if (_sharedNeutralMat is null)
            {
                return false;
            }
            float hasOuter = _sharedNeutralMat.GetShaderParameter("has_outer_dem").AsSingle();
            var outerTex = _sharedNeutralMat.GetShaderParameter("outer_dem_tex").As<Texture>();
            if (_lastSionMap is not null)
            {
                return hasOuter > 0.5f &&
                       _hasSionOuterDem &&
                       _sionOuterDemTexRd is not null &&
                       ReferenceEquals(outerTex, _sionOuterDemTexRd) &&
                       !ReferenceEquals(outerTex, _zeroDem1x1Tex);
            }
            return hasOuter > 0.5f &&
                   _desertEdgeDemTex is not null &&
                   ReferenceEquals(outerTex, _desertEdgeDemTex) &&
                   !ReferenceEquals(outerTex, _zeroDem1x1Tex);
        }
    }
    public Texture? SionDemTex => _sionDemTexRd;
    public Texture? SionSurfaceTex => _sionSurfaceTex;
    public Texture? SionMaskTex => _sionMaskTex;
    public Texture? SionVegDensityTex => _sionVegDensityTex;
    public Texture? SionOuterDemTex => _sionOuterDemTexRd;
    public Texture? SionOuterMaskTex => _sionOuterMaskTex;
    public Texture? DesertEdgeDemTex => _desertEdgeDemTex;
    public Texture NeutralDeltaHeightTex => _neutralDeltaHeightTex;
    public Texture ZeroDemTex => _zeroDem1x1Tex;
    public float SionDemMinY => _sionDemMinY;
    public float SionDemScaleSpan => _sionDemScaleSpan;
    public float SionDemGridRes => _sionDemGridRes;
    public bool HasSionOuterDem => _hasSionOuterDem;
    public float OuterDemMinY => _outerDemMinY;
    public float OuterDemScaleSpan => _outerDemScaleSpan;
    public int OuterDemGridRes => _outerDemGridRes;
    public float OuterSizeMeters => _outerSizeMeters;
    public float OuterMinY => _outerMinY;
    public float OuterMaxY => _outerMaxY;
    public float MapSizeMeters => _mapSize;
    public float MapMinHeight => _lastTerrain?.MapMinHeight ?? -18f;
    public float MapMaxHeight => _lastTerrain?.MapMaxHeight ?? 52f;

    /// <summary>
    /// Counts active GPU scar slots whose assigned tile index falls outside the playable arena.
    /// Must always be 0 (strict IsInPlayableArena guard).
    /// </summary>
    public int OuterGpuScarSlots
    {
        get
        {
            int outer = 0;
            int maxPlayable = _gridCount * _gridCount;
            for (int i = 0; i < _lruPool.Length; i++)
            {
                var slot = _lruPool[i];
                if (slot is not null && slot.AssignedTileIndex >= maxPlayable)
                {
                    outer++;
                }
            }
            return outer;
        }
    }

    public int TileGridCount => _gridCount;
    public float TileSizeMeters => _tileSize;

    public bool TryGetTileDeltaHeight(float worldX, float worldZ, out Texture tex, out float originX, out float originZ, out float tileSize)
    {
        if (_tiles is not null && _lastTerrain is { } terrain)
        {
            float half = terrain.MapHalfExtent;
            float cx = Math.Clamp(worldX, -half, half);
            float cz = Math.Clamp(worldZ, -half, half);
            terrain.MapWorldToTile(cx, cz, out int tx, out int tz);
            return TryGetTileDeltaHeightByGrid(tx, tz, out tex, out originX, out originZ, out tileSize);
        }
        tex = _neutralDeltaHeightTex;
        originX = 0f;
        originZ = 0f;
        tileSize = _tileSize;
        return false;
    }

    public bool TryGetTileDeltaHeightByGrid(int tx, int tz, out Texture tex, out float originX, out float originZ, out float tileSize)
    {
        if (_tiles is not null && (uint)tx < (uint)_gridCount && (uint)tz < (uint)_gridCount)
        {
            var tile = _tiles[tx, tz];
            if (tile.LruSlotIndex >= 0)
            {
                tex = _lruPool[tile.LruSlotIndex].DeltaHeightTex;
                originX = tile.OriginX;
                originZ = tile.OriginZ;
                tileSize = _tileSize;
                return true;
            }
        }
        tex = _neutralDeltaHeightTex;
        originX = 0f;
        originZ = 0f;
        tileSize = _tileSize;
        return false;
    }

    public int ActiveGpuScarSlots
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _lruPool.Length; i++)
            {
                if (_lruPool[i] is not null && _lruPool[i].AssignedTileIndex >= 0)
                {
                    count++;
                }
            }
            return count;
        }
    }

    public static double PerfBakeTileMs;
    public static int PerfBakeTileCalls;

    public override void _Ready()
    {
        var neutralHImg = Image.CreateEmpty(1, 1, false, Image.Format.Rgbah);
        neutralHImg.SetPixel(0, 0, new Color(0f, 0.88f, 0f, 0f));
        _neutralDeltaHeightTex = ImageTexture.CreateFromImage(neutralHImg);

        var neutralAImg = Image.CreateEmpty(1, 1, false, Image.Format.Rgba8);
        neutralAImg.SetPixel(0, 0, new Color(DesertAlbedoClear.R, DesertAlbedoClear.G, DesertAlbedoClear.B, 1.0f));
        _neutralDeltaAlbedoTex = ImageTexture.CreateFromImage(neutralAImg);

        var zeroDemImg = Image.CreateEmpty(1, 1, false, Image.Format.Rh);
        zeroDemImg.SetPixel(0, 0, new Color(0f, 0f, 0f, 1f));
        _zeroDem1x1Tex = ImageTexture.CreateFromImage(zeroDemImg);

        var surf1x1Img = Image.CreateEmpty(1, 1, false, Image.Format.Rgba8);
        surf1x1Img.SetPixel(0, 0, Colors.White);
        _whiteSurface1x1Tex = ImageTexture.CreateFromImage(surf1x1Img);

        var mask1x1Img = Image.CreateEmpty(1, 1, false, Image.Format.Rgba8);
        mask1x1Img.SetPixel(0, 0, new Color(0f, 0f, 0f, 0f));
        _zeroMask1x1Tex = ImageTexture.CreateFromImage(mask1x1Img);

        var outerMask1x1Img = Image.CreateEmpty(1, 1, false, Image.Format.Rgba8);
        outerMask1x1Img.SetPixel(0, 0, new Color(0f, 0f, 0f, 128f / 255f));
        _neutralOuterMask1x1Tex = ImageTexture.CreateFromImage(outerMask1x1Img);

        var blankVegImg = Image.CreateEmpty(1, 1, false, Image.Format.Rgba8);
        blankVegImg.SetPixel(0, 0, new Color(0f, 0f, 0f, 0f));
        _blankVegDensity1x1Tex = ImageTexture.CreateFromImage(blankVegImg);

        var neutralM1Img = Image.CreateEmpty(1, 1, false, Image.Format.Rgh);
        neutralM1Img.SetPixel(0, 0, new Color(0f, 0f, 0f, 0f));
        _neutralLeadrM1Tex = ImageTexture.CreateFromImage(neutralM1Img);

        var neutralM2Img = Image.CreateEmpty(1, 1, false, Image.Format.Rgbah);
        neutralM2Img.SetPixel(0, 0, new Color(0f, 0f, 0f, 0f));
        _neutralLeadrM2Tex = ImageTexture.CreateFromImage(neutralM2Img);

        _pbrAssets = TerrainPbrLibrary.LoadOrFallback();

        _surfaceShader = GD.Load<Shader>("res://terrain_surface.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://terrain_surface.gdshader");
        _sharedNeutralMat = new ShaderMaterial { Shader = _surfaceShader };
        ApplyQualityUniforms(_sharedNeutralMat);

        // 5 shared power-of-2-divisible PlaneMeshes (Size = 1x1, scaled per instance)
        _mesh192 = new PlaneMesh { Size = new Godot.Vector2(1f, 1f), SubdivideWidth = 191, SubdivideDepth = 191 };
        _mesh96 = new PlaneMesh { Size = new Godot.Vector2(1f, 1f), SubdivideWidth = 95, SubdivideDepth = 95 };
        _mesh48 = new PlaneMesh { Size = new Godot.Vector2(1f, 1f), SubdivideWidth = 47, SubdivideDepth = 47 };
        _mesh24 = new PlaneMesh { Size = new Godot.Vector2(1f, 1f), SubdivideWidth = 23, SubdivideDepth = 23 };
        _mesh12 = new PlaneMesh { Size = new Godot.Vector2(1f, 1f), SubdivideWidth = 11, SubdivideDepth = 11 };

        _mmInst192 = CreateQuadtreeBatch("QuadtreeBatch192", _mesh192, GeometryInstance3D.ShadowCastingSetting.Off, GeometryInstance3D.GIModeEnum.Disabled);
        _mmInst96 = CreateQuadtreeBatch("QuadtreeBatch96", _mesh96, GeometryInstance3D.ShadowCastingSetting.Off, GeometryInstance3D.GIModeEnum.Disabled);
        _mmInst48 = CreateQuadtreeBatch("QuadtreeBatch48", _mesh48, GeometryInstance3D.ShadowCastingSetting.Off, GeometryInstance3D.GIModeEnum.Disabled);
        _mmInst24 = CreateQuadtreeBatch("QuadtreeBatch24", _mesh24, GeometryInstance3D.ShadowCastingSetting.Off, GeometryInstance3D.GIModeEnum.Disabled);
        _mmInst12 = CreateQuadtreeBatch("QuadtreeBatch12", _mesh12, GeometryInstance3D.ShadowCastingSetting.Off, GeometryInstance3D.GIModeEnum.Disabled);

        for (int i = 0; i < MaxGpuScarTiles; i++)
        {
            _lruPool[i] = new LruSlot
            {
                SlotIndex = i,
                DeltaHeightTex = new Texture2Drd(),
                DeltaAlbedoTex = new Texture2Drd()
            };
        }
    }

    private MultiMeshInstance3D CreateQuadtreeBatch(
        string name,
        PlaneMesh mesh,
        GeometryInstance3D.ShadowCastingSetting shadowMode,
        GeometryInstance3D.GIModeEnum giMode)
    {
        var mm = new MultiMesh
        {
            Mesh = mesh,
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = false,
            UseCustomData = true,
            InstanceCount = 32,
            VisibleInstanceCount = 0
        };
        var mmi = new MultiMeshInstance3D
        {
            Name = name,
            Multimesh = mm,
            MaterialOverride = _sharedNeutralMat,
            CastShadow = shadowMode,
            GIMode = giMode,
            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            Visible = false
        };
        AddChild(mmi);
        return mmi;
    }

    public override void _ExitTree()
    {
        base._ExitTree();
        if (RenderingServer.GetRenderingDevice() is not null)
        {
            RenderingServer.CallOnRenderThread(Callable.From(DisposeRdResourcesOnRenderThread));
            RenderingServer.ForceSync();
        }
    }

    public void InvalidateAll()
    {
        InvalidateAllCount++;
        if (_tiles is not null)
        {
            for (int tz = 0; tz < _gridCount; tz++)
            {
                for (int tx = 0; tx < _gridCount; tx++)
                {
                    var t = _tiles[tx, tz];
                    if (t is null) continue;
                    t.BakedStructuralVersion = -1;
                    t.BakedVisualVersion = -1;
                    ReleaseTileSlot(t);
                    if (t.SurfaceMesh is not null && IsInstanceValid(t.SurfaceMesh))
                    {
                        t.SurfaceMesh.Visible = false;
                    }
                }
            }
        }
        for (int i = 0; i < _scarSubLeafPool.Count; i++)
        {
            var sub = _scarSubLeafPool[i];
            sub.BoundSlotIndex = -1;
            if (sub.MeshInst is not null && IsInstanceValid(sub.MeshInst))
            {
                sub.MeshInst.Visible = false;
            }
        }
        for (int i = 0; i < _lruPool.Length; i++)
        {
            if (_lruPool[i] is not null)
            {
                _lruPool[i].AssignedTileIndex = -1;
                _lruPool[i].LastUsedSeq = 0;
            }
        }
        BakedTileCount = 0;
        DirtyRebakes = 0;
        _rebakeCursor = 0;
        _lastTerrain = null;
        _lastSionMap = null;
        _hasSionOuterDem = false;
        _hasSionInnerLeadr = false;
        _hasSionOuterLeadr = false;
        _hasDesertLeadr = false;
    }

    public void Sync(TerrainField terrain, SionMapData? sionMap = null)
    {
        bool terrainRefChanged = !ReferenceEquals(_lastTerrain, terrain);
        bool sionRefChanged = !ReferenceEquals(_lastSionMap, sionMap);
        bool sameSionMapRebind = terrainRefChanged &&
                                 !sionRefChanged &&
                                 sionMap is not null &&
                                 _lastSionMap is not null &&
                                 _tiles is not null &&
                                 _gridCount == terrain.TileGridCount &&
                                 MathF.Abs(_tileSize - terrain.MapTileSize) <= 0.01f;
        bool mapChanged = terrainRefChanged || sionRefChanged;
        if (sameSionMapRebind)
        {
            var prevTerrain = _lastTerrain;
            _lastTerrain = terrain;
            int gridCount = terrain.TileGridCount;
            for (int tz = 0; tz < gridCount; tz++)
            {
                for (int tx = 0; tx < gridCount; tx++)
                {
                    var t = _tiles![tx, tz];
                    bool prevScarred = prevTerrain is not null && prevTerrain.GetTileBrushIndices(tx, tz).Count > 0;
                    bool nextScarred = terrain.GetTileBrushIndices(tx, tz).Count > 0;
                    if (prevScarred || nextScarred || t.LruSlotIndex >= 0)
                    {
                        // Sentinel -2 marks a scarred/slot-holding tile for selective rebind without resetting BakedTileCount.
                        t.BakedStructuralVersion = -2;
                        t.BakedVisualVersion = -2;
                    }
                    else
                    {
                        t.BakedStructuralVersion = terrain.StructuralTileVersions[tx, tz];
                        t.BakedVisualVersion = terrain.VisualTileVersions[tx, tz];
                    }
                }
            }
        }
        else if (mapChanged)
        {
            InvalidateAll();
            EnsureGridAllocated(terrain, sionMap);
            _lastTerrain = terrain;
            _lastSionMap = sionMap;
        }

        if (_tiles is null)
        {
            return;
        }

        int grid = terrain.TileGridCount;
        int totalTiles = grid * grid;
        bool isSion = sionMap is not null;
        float halfTile = _tileSize * 0.5f;

        Span<bool> wantSlot = stackalloc bool[totalTiles];
        bool isSionTin = isSion && (terrain.IsTinMode || sionMap!.Ground.PopulatedTileCount > 0);
        if (!isSion)
        {
            // Desert 8x8 = 64 playable tiles <= MaxGpuScarTiles (256); outer desert tiles never allocate slots.
            wantSlot.Fill(true);
        }
        else if (isSionTin)
        {
            // Immutable Sion CDT TIN: zero GPU scar slots allocated on inner +-1536m until Cut 5 deferred crater tiles.
            wantSlot.Fill(false);
        }
        else
        {
            _scarCandidateScratch.Clear();
            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    if (terrain.GetTileBrushIndices(tx, tz).Count > 0)
                    {
                        var tile = _tiles[tx, tz];
                        float dx = (tile.OriginX + halfTile) - _lastCamPos.X;
                        float dz = (tile.OriginZ + halfTile) - _lastCamPos.Z;
                        _scarCandidateScratch.Add((tz * grid + tx, dx * dx + dz * dz));
                    }
                }
            }

            if (_scarCandidateScratch.Count <= MaxGpuScarTiles)
            {
                for (int i = 0; i < _scarCandidateScratch.Count; i++)
                {
                    wantSlot[_scarCandidateScratch[i].Idx] = true;
                }
            }
            else
            {
                _scarCandidateScratch.Sort((a, b) => a.DistSq.CompareTo(b.DistSq));
                for (int i = 0; i < MaxGpuScarTiles; i++)
                {
                    wantSlot[_scarCandidateScratch[i].Idx] = true;
                }
            }
        }

        // 0. Release LRU slots on playable tiles outside the active top-256 scarred set
        for (int tz = 0; tz < grid; tz++)
        {
            for (int tx = 0; tx < grid; tx++)
            {
                int idx = tz * grid + tx;
                if (!wantSlot[idx])
                {
                    var tile = _tiles[tx, tz];
                    if (tile.LruSlotIndex >= 0)
                    {
                        ReleaseTileSlot(tile);
                        tile.SurfaceMat.SetShaderParameter("delta_height_tex", _neutralDeltaHeightTex);
                        tile.SurfaceMat.SetShaderParameter("delta_albedo_tex", _neutralDeltaAlbedoTex);
                        if (tile.BakedVisualVersion == -2)
                        {
                            DirtyRebakes++;
                        }
                    }
                }
            }
        }

        // 1. Structural dirty tiles, uninitialized tiles, and newly promoted top-256 tiles bake immediately
        for (int tz = 0; tz < grid; tz++)
        {
            for (int tx = 0; tx < grid; tx++)
            {
                int idx = tz * grid + tx;
                var tile = _tiles[tx, tz];
                int structVer = terrain.StructuralTileVersions[tx, tz];
                int visVer = terrain.VisualTileVersions[tx, tz];
                bool isUninit = tile.BakedVisualVersion == -1;
                bool isDirtyRebind = tile.BakedVisualVersion == -2;

                if (!wantSlot[idx])
                {
                    if (isUninit)
                    {
                        BakedTileCount++;
                    }
                    tile.BakedStructuralVersion = structVer;
                    tile.BakedVisualVersion = visVer;
                    continue;
                }

                bool isStructDirty = tile.BakedStructuralVersion != structVer;
                bool needsSlotReacquire = tile.LruSlotIndex < 0;

                if (isUninit || isDirtyRebind || isStructDirty || needsSlotReacquire)
                {
                    EnqueueTileBake(tx, tz, tile, terrain, isSion);
                    if (isUninit)
                    {
                        BakedTileCount++;
                    }
                    else
                    {
                        DirtyRebakes++;
                    }
                    tile.BakedStructuralVersion = structVer;
                    tile.BakedVisualVersion = visVer;
                }
            }
        }

        // 2. Remaining passive visual dirty tiles inside top-256 throttled to <= MaxDirtyRebakesPerSync (4)
        int rebakedThisSync = 0;
        int startCursor = _rebakeCursor;
        for (int step = 0; step < totalTiles; step++)
        {
            int idx = (startCursor + step) % totalTiles;
            if (!wantSlot[idx])
            {
                continue;
            }
            int tx = idx % grid;
            int tz = idx / grid;
            var tile = _tiles[tx, tz];
            int visVer = terrain.VisualTileVersions[tx, tz];
            if (tile.BakedVisualVersion != visVer)
            {
                if (rebakedThisSync < MaxDirtyRebakesPerSync)
                {
                    EnqueueTileBake(tx, tz, tile, terrain, isSion);
                    DirtyRebakes++;
                    tile.BakedStructuralVersion = terrain.StructuralTileVersions[tx, tz];
                    tile.BakedVisualVersion = visVer;
                    rebakedThisSync++;
                    _rebakeCursor = (idx + 1) % totalTiles;
                }
                else
                {
                    break;
                }
            }
        }

        DispatchPendingJobsIfNeeded();

        if (mapChanged)
        {
            RebuildQuadtreeAndBatches(_lastCamPos);
        }
    }

    public int CountPendingDirtyVisualTiles(TerrainField terrain)
    {
        if (_tiles is null || !ReferenceEquals(_lastTerrain, terrain))
        {
            return 0;
        }
        int count = 0;
        int grid = terrain.TileGridCount;
        for (int tz = 0; tz < grid; tz++)
        {
            for (int tx = 0; tx < grid; tx++)
            {
                if (_tiles[tx, tz].BakedVisualVersion != terrain.VisualTileVersions[tx, tz])
                {
                    count++;
                }
            }
        }
        return count;
    }

    public void UpdateTileLod(Godot.Vector3 camPos)
    {
        _lastCamPos = camPos;
        if (_tiles is null)
        {
            return;
        }

        float halfTile = _tileSize * 0.5f;
        _lodResidentScratch.Clear();
        for (int tz = 0; tz < _gridCount; tz++)
        {
            for (int tx = 0; tx < _gridCount; tx++)
            {
                var tile = _tiles[tx, tz];
                if (tile.LruSlotIndex >= 0)
                {
                    float dx = (tile.OriginX + halfTile) - camPos.X;
                    float dz = (tile.OriginZ + halfTile) - camPos.Z;
                    _lodResidentScratch.Add((tile.LruSlotIndex, dx * dx + dz * dz));
                }
            }
        }

        if (_lodResidentScratch.Count > 0)
        {
            _lodResidentScratch.Sort((a, b) => b.DistSq.CompareTo(a.DistSq));
            for (int i = 0; i < _lodResidentScratch.Count; i++)
            {
                _lruPool[_lodResidentScratch[i].Slot].LastUsedSeq = ++_lruClock;
            }
        }

        RebuildQuadtreeAndBatches(camPos);
    }

    private void RebuildQuadtreeAndBatches(Godot.Vector3 camPos)
    {
        if (_tiles is null)
        {
            return;
        }

        float halfRoot = _rootSizeMeters * 0.5f;
        ReadOnlySpan<float> reliefSpan = (_lastSionMap is not null && _playableTileRelief is not null)
            ? _playableTileRelief.AsSpan()
            : ReadOnlySpan<float>.Empty;
        _quadtree.Rebuild(camPos.X, camPos.Z, _rootSizeMeters, _arenaHalfExtent, _tileSize, _maxDepth, reliefSpan, _gridCount);
        var leaves = _quadtree.Leaves;
        ActiveLeafCount = leaves.Count;

        // Build 6 analytic frustum planes synchronously from live GlobalTransform (never cam.GetFrustum(), which lags 1 frame in Godot 4)
        bool useFrustum = false;
        var vp = IsInsideTree() ? GetViewport() : null;
        var cam = vp?.GetCamera3D();
        if (cam is not null && cam.IsInsideTree() && cam.Projection == Camera3D.ProjectionType.Perspective)
        {
            var xf = cam.GlobalTransform;
            var basis = xf.Basis;
            var origin = xf.Origin;
            var vpSize = vp!.GetVisibleRect().Size;
            float aspect = (vpSize.X > 1f && vpSize.Y > 1f) ? (vpSize.X / vpSize.Y) : (16f / 9f);
            float farDist = _hasSionOuterDem ? MathF.Max(cam.Far, 55000f) : MathF.Max(cam.Far, 12000f);
            useFrustum = TerrainQuadtree.BuildAnalyticFrustumPlanes(
                new System.Numerics.Vector3(origin.X, origin.Y, origin.Z),
                new System.Numerics.Vector3(basis.X.X, basis.X.Y, basis.X.Z),
                new System.Numerics.Vector3(basis.Y.X, basis.Y.Y, basis.Y.Z),
                new System.Numerics.Vector3(-basis.Z.X, -basis.Z.Y, -basis.Z.Z),
                cam.Fov,
                cam.KeepAspect == Camera3D.KeepAspectEnum.Width,
                aspect,
                cam.Near,
                farDist,
                _frustumPlanes,
                marginScale: 1.03f);
        }

        float minY = _lastTerrain?.MapMinHeight ?? -20f;
        float maxY = _lastTerrain?.MapMaxHeight ?? 60f;
        bool sionOuterActive = _lastSionMap is not null && _hasSionOuterDem;
        float oMinY = sionOuterActive ? _outerMinY : MathF.Min(minY, -35f);
        float oMaxY = sionOuterActive ? _outerMaxY : MathF.Max(maxY, 95f);

        _batch192.Clear();
        _batch96.Clear();
        _batch48.Clear();
        _batch24.Clear();
        _batch12.Clear();

        // Track which scarred SurfaceMeshes stay visible without flipping Visible false->true in one frame
        for (int tz = 0; tz < _gridCount; tz++)
        {
            for (int tx = 0; tx < _gridCount; tx++)
            {
                _tiles[tx, tz].MarkedVisible = false;
            }
        }

        bool isSion = _lastSionMap is not null;
        bool isSionTin = isSion && (_isSionTinMode || _lastTerrain?.IsTinMode == true || _lastSionMap!.Ground.PopulatedTileCount > 0);
        float spanY = MathF.Max(1f, maxY - minY);
        int usedSubLeaves = 0;

        int visibleLeaves = 0;
        int visiblePlayableLeaves = 0;
        for (int i = 0; i < leaves.Count; i++)
        {
            var leaf = leaves[i];
            if (isSionTin && leaf.IsInPlayableArena)
            {
                leaf.Visible = false;
                continue;
            }
            TileNode? playableTile = null;
            float boxMinY;
            float boxMaxY;
            if (leaf.IsInPlayableArena)
            {
                int tx = Math.Clamp((int)MathF.Floor((leaf.OriginX + leaf.Size * 0.5f + _arenaHalfExtent) / _tileSize), 0, _gridCount - 1);
                int tz = Math.Clamp((int)MathF.Floor((leaf.OriginZ + leaf.Size * 0.5f + _arenaHalfExtent) / _tileSize), 0, _gridCount - 1);
                playableTile = _tiles[tx, tz];
                if (leaf.Size < _tileSize - 0.1f)
                {
                    int qx = (leaf.OriginX + leaf.Size * 0.5f) >= playableTile.OriginX + _tileSize * 0.5f ? 1 : 0;
                    int qz = (leaf.OriginZ + leaf.Size * 0.5f) >= playableTile.OriginZ + _tileSize * 0.5f ? 2 : 0;
                    int qi = qx | qz;
                    boxMinY = playableTile.SubMinY[qi];
                    boxMaxY = playableTile.SubMaxY[qi];
                }
                else
                {
                    boxMinY = playableTile.MinY;
                    boxMaxY = playableTile.MaxY;
                }
            }
            else
            {
                GetOuterLeafYBounds(leaf.OriginX, leaf.OriginZ, leaf.Size, oMinY - 12f, oMaxY + 12f, out boxMinY, out boxMaxY);
            }

            float padXz = MathF.Max(4.0f, leaf.Size * 0.04f);
            boxMinY -= 6f;
            boxMaxY += 6f;

            bool vis = true;
            if (useFrustum)
            {
                vis = IsAabbInFrustum(
                    leaf.OriginX - padXz, boxMinY, leaf.OriginZ - padXz,
                    leaf.OriginX + leaf.Size + padXz, boxMaxY, leaf.OriginZ + leaf.Size + padXz);
            }
            leaf.Visible = vis;
            if (!vis)
            {
                continue;
            }
            visibleLeaves++;
            if (leaf.IsInPlayableArena)
            {
                visiblePlayableLeaves++;
            }

            if (playableTile is not null)
            {
                var tile = playableTile;
                tile.TileQuads = leaf.TileQuads;

                if (tile.LruSlotIndex >= 0)
                {
                    PlaneMesh desiredMesh = GetPlaneMeshForQuads(leaf.TileQuads);
                    var nqVec = new Godot.Vector4(leaf.NqLeft, leaf.NqRight, leaf.NqTop, leaf.NqBottom);

                    if (leaf.Size >= _tileSize - 0.1f)
                    {
                        if (!ReferenceEquals(tile.SurfaceMesh.Mesh, desiredMesh))
                        {
                            tile.SurfaceMesh.Mesh = desiredMesh;
                        }
                        tile.MarkedVisible = true;
                        if (!tile.SurfaceMesh.Visible)
                        {
                            tile.SurfaceMesh.Visible = true;
                        }

                        if (tile.SentTileQuads != leaf.TileQuads)
                        {
                            tile.SurfaceMat.SetShaderParameter("tile_quads", leaf.TileQuads);
                            tile.SentTileQuads = leaf.TileQuads;
                        }
                        if (tile.SentNeighborQuads != nqVec)
                        {
                            tile.SurfaceMat.SetShaderParameter("neighbor_quads", nqVec);
                            tile.SentNeighborQuads = nqVec;
                        }
                        if (tile.SentMorphStart != leaf.MorphStart)
                        {
                            tile.SurfaceMat.SetShaderParameter("leaf_morph_start", leaf.MorphStart);
                            tile.SentMorphStart = leaf.MorphStart;
                        }
                        if (tile.SentMorphInvRange != leaf.MorphInvRange)
                        {
                            tile.SurfaceMat.SetShaderParameter("leaf_morph_inv_range", leaf.MorphInvRange);
                            tile.SentMorphInvRange = leaf.MorphInvRange;
                        }
                    }
                    else
                    {
                        var sub = AcquireScarSubLeaf(usedSubLeaves++, isSion, minY, maxY, spanY);
                        var slot = _lruPool[tile.LruSlotIndex];
                        if (sub.BoundSlotIndex != tile.LruSlotIndex)
                        {
                            sub.Mat.SetShaderParameter("delta_height_tex", slot.DeltaHeightTex);
                            sub.Mat.SetShaderParameter("delta_albedo_tex", slot.DeltaAlbedoTex);
                            sub.BoundSlotIndex = tile.LruSlotIndex;
                        }
                        if (sub.SentTileOriginX != tile.OriginX)
                        {
                            sub.Mat.SetShaderParameter("tile_origin_x", tile.OriginX);
                            sub.SentTileOriginX = tile.OriginX;
                        }
                        if (sub.SentTileOriginZ != tile.OriginZ)
                        {
                            sub.Mat.SetShaderParameter("tile_origin_z", tile.OriginZ);
                            sub.SentTileOriginZ = tile.OriginZ;
                        }
                        if (sub.SentTileSize != _tileSize)
                        {
                            sub.Mat.SetShaderParameter("tile_size", _tileSize);
                            sub.SentTileSize = _tileSize;
                        }
                        if (sub.SentLeafOriginX != leaf.OriginX)
                        {
                            sub.Mat.SetShaderParameter("leaf_origin_x", leaf.OriginX);
                            sub.SentLeafOriginX = leaf.OriginX;
                        }
                        if (sub.SentLeafOriginZ != leaf.OriginZ)
                        {
                            sub.Mat.SetShaderParameter("leaf_origin_z", leaf.OriginZ);
                            sub.SentLeafOriginZ = leaf.OriginZ;
                        }
                        if (sub.SentLeafSize != leaf.Size)
                        {
                            sub.Mat.SetShaderParameter("leaf_size", leaf.Size);
                            sub.SentLeafSize = leaf.Size;
                        }
                        if (sub.SentTileQuads != leaf.TileQuads)
                        {
                            sub.Mat.SetShaderParameter("tile_quads", leaf.TileQuads);
                            sub.SentTileQuads = leaf.TileQuads;
                        }
                        if (sub.SentNeighborQuads != nqVec)
                        {
                            sub.Mat.SetShaderParameter("neighbor_quads", nqVec);
                            sub.SentNeighborQuads = nqVec;
                        }
                        if (sub.SentMorphStart != leaf.MorphStart)
                        {
                            sub.Mat.SetShaderParameter("leaf_morph_start", leaf.MorphStart);
                            sub.SentMorphStart = leaf.MorphStart;
                        }
                        if (sub.SentMorphInvRange != leaf.MorphInvRange)
                        {
                            sub.Mat.SetShaderParameter("leaf_morph_inv_range", leaf.MorphInvRange);
                            sub.SentMorphInvRange = leaf.MorphInvRange;
                        }
                        if (!ReferenceEquals(sub.MeshInst.Mesh, desiredMesh))
                        {
                            sub.MeshInst.Mesh = desiredMesh;
                        }
                        sub.MeshInst.Position = new Godot.Vector3(leaf.OriginX + leaf.Size * 0.5f, 0f, leaf.OriginZ + leaf.Size * 0.5f);
                        sub.MeshInst.Scale = new Godot.Vector3(leaf.Size, 1f, leaf.Size);
                        float subSpanY = MathF.Max(1f, boxMaxY - boxMinY);
                        var subAabb = new Aabb(
                            new Godot.Vector3(-0.5f, boxMinY, -0.5f),
                            new Godot.Vector3(1f, subSpanY, 1f));
                        if (!sub.MeshInst.CustomAabb.IsEqualApprox(subAabb))
                        {
                            sub.MeshInst.CustomAabb = subAabb;
                        }
                        if (!sub.MeshInst.Visible)
                        {
                            sub.MeshInst.Visible = true;
                        }
                    }
                    continue;
                }
            }

            // Unscarred playable tile OR outer quadtree leaf -> shared MultiMesh batch
            var item = new BatchItem
            {
                Xform = new Transform3D(
                    Basis.FromScale(new Godot.Vector3(leaf.Size, 1f, leaf.Size)),
                    new Godot.Vector3(leaf.OriginX + leaf.Size * 0.5f, 0f, leaf.OriginZ + leaf.Size * 0.5f)),
                Custom = new Color(leaf.MorphStart, leaf.MorphInvRange, leaf.EdgeSnapCode, leaf.TileQuads)
            };
            if (leaf.TileQuads >= 191f) _batch192.Add(item);
            else if (leaf.TileQuads >= 95f) _batch96.Add(item);
            else if (leaf.TileQuads >= 47f) _batch48.Add(item);
            else if (leaf.TileQuads >= 23f) _batch24.Add(item);
            else _batch12.Add(item);
        }

        VisibleLeafCount = visibleLeaves;
        VisiblePlayableLeafCount = visiblePlayableLeaves;

        for (int i = usedSubLeaves; i < _scarSubLeafPool.Count; i++)
        {
            var sub = _scarSubLeafPool[i];
            if (sub.MeshInst.Visible)
            {
                sub.MeshInst.Visible = false;
            }
        }

        for (int tz = 0; tz < _gridCount; tz++)
        {
            for (int tx = 0; tx < _gridCount; tx++)
            {
                var t = _tiles[tx, tz];
                if (!t.MarkedVisible && t.SurfaceMesh.Visible)
                {
                    t.SurfaceMesh.Visible = false;
                }
            }
        }

        float minBatchY = MathF.Min(minY - 4f, oMinY - 12f);
        float maxBatchY = MathF.Max(maxY + 4f, oMaxY + 12f);

        FlushBatch(_mmInst192, _batch192, ref _staging192, halfRoot, minBatchY, maxBatchY);
        FlushBatch(_mmInst96, _batch96, ref _staging96, halfRoot, minBatchY, maxBatchY);
        FlushBatch(_mmInst48, _batch48, ref _staging48, halfRoot, minBatchY, maxBatchY);
        FlushBatch(_mmInst24, _batch24, ref _staging24, halfRoot, minBatchY, maxBatchY);
        FlushBatch(_mmInst12, _batch12, ref _staging12, halfRoot, minBatchY, maxBatchY);
    }

    private ScarSubLeaf AcquireScarSubLeaf(int index, bool isSion, float minY, float maxY, float spanY)
    {
        ScarSubLeaf sub;
        if (index < _scarSubLeafPool.Count)
        {
            sub = _scarSubLeafPool[index];
        }
        else
        {
            var mat = new ShaderMaterial { Shader = _surfaceShader };
            var mi = new MeshInstance3D
            {
                Name = $"ScarSubLeaf_{index}",
                Mesh = _mesh192,
                MaterialOverride = mat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                GIMode = GeometryInstance3D.GIModeEnum.Disabled,
                PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
                Visible = false
            };
            AddChild(mi);
            sub = new ScarSubLeaf
            {
                MeshInst = mi,
                Mat = mat
            };
            _scarSubLeafPool.Add(sub);
        }

        if (sub.MapGeneration != _mapGeneration)
        {
            ApplySharedUniforms(sub.Mat, isSion, minY, maxY, useInstanceData: false);
            sub.MapGeneration = _mapGeneration;
            sub.BoundSlotIndex = -1;
            sub.SentTileOriginX = float.NaN;
            sub.SentTileOriginZ = float.NaN;
            sub.SentTileSize = -1f;
            sub.SentLeafOriginX = float.NaN;
            sub.SentLeafOriginZ = float.NaN;
            sub.SentLeafSize = -1f;
            sub.SentTileQuads = -1f;
            sub.SentNeighborQuads = new Godot.Vector4(-1f, -1f, -1f, -1f);
            sub.SentMorphStart = -1f;
            sub.SentMorphInvRange = -1f;
            sub.MeshInst.CustomAabb = new Aabb(
                new Godot.Vector3(-0.5f, minY - 4f, -0.5f),
                new Godot.Vector3(1f, spanY + 8f, 1f));
        }

        return sub;
    }

    private bool IsAabbInFrustum(float minX, float minY, float minZ, float maxX, float maxY, float maxZ) =>
        TerrainQuadtree.IsAabbInFrustum(_frustumPlanes, minX, minY, minZ, maxX, maxY, maxZ);

    private void BuildOuterBoundsGrid(ushort[] outerDem, int gridRes, float minY, float scale)
    {
        int total = OuterBoundsGridRes * OuterBoundsGridRes;
        _outerMinYGrid ??= new float[total];
        _outerMaxYGrid ??= new float[total];
        Array.Fill(_outerMinYGrid, float.PositiveInfinity);
        Array.Fill(_outerMaxYGrid, float.NegativeInfinity);

        int maxIdx = Math.Max(1, gridRes - 1);
        for (int z = 0; z < gridRes; z++)
        {
            int cz = Math.Clamp((z * OuterBoundsGridRes) / gridRes, 0, OuterBoundsGridRes - 1);
            int rowOff = z * gridRes;
            int cellRowOff = cz * OuterBoundsGridRes;
            for (int x = 0; x < gridRes; x++)
            {
                int cx = Math.Clamp((x * OuterBoundsGridRes) / gridRes, 0, OuterBoundsGridRes - 1);
                float h = minY + outerDem[rowOff + x] * scale;
                int cIdx = cellRowOff + cx;
                if (h < _outerMinYGrid[cIdx]) _outerMinYGrid[cIdx] = h;
                if (h > _outerMaxYGrid[cIdx]) _outerMaxYGrid[cIdx] = h;
            }
        }
        for (int i = 0; i < total; i++)
        {
            if (!float.IsFinite(_outerMinYGrid[i])) _outerMinYGrid[i] = _outerMinY;
            if (!float.IsFinite(_outerMaxYGrid[i])) _outerMaxYGrid[i] = _outerMaxY;
        }
    }

    public bool TryGetOuterLeafYBounds(float originX, float originZ, float size, out float outMinY, out float outMaxY)
    {
        if (!_hasSionOuterDem || _outerMinYGrid is null || _outerMaxYGrid is null || _outerSizeMeters <= 1f)
        {
            outMinY = 0f;
            outMaxY = 0f;
            return false;
        }
        GetOuterLeafYBounds(originX, originZ, size, _outerMinY, _outerMaxY, out outMinY, out outMaxY);
        return true;
    }

    private void GetOuterLeafYBounds(float originX, float originZ, float size, float fallbackMinY, float fallbackMaxY, out float outMinY, out float outMaxY)
    {
        if (!_hasSionOuterDem || _outerMinYGrid is null || _outerMaxYGrid is null || _outerSizeMeters <= 1f)
        {
            outMinY = fallbackMinY;
            outMaxY = fallbackMaxY;
            return;
        }
        float halfOuter = _outerSizeMeters * 0.5f;
        float invCell = OuterBoundsGridRes / _outerSizeMeters;
        int x0 = Math.Clamp((int)MathF.Floor((originX + halfOuter) * invCell), 0, OuterBoundsGridRes - 1);
        int x1 = Math.Clamp((int)MathF.Floor((originX + size + halfOuter) * invCell), 0, OuterBoundsGridRes - 1);
        int z0 = Math.Clamp((int)MathF.Floor((originZ + halfOuter) * invCell), 0, OuterBoundsGridRes - 1);
        int z1 = Math.Clamp((int)MathF.Floor((originZ + size + halfOuter) * invCell), 0, OuterBoundsGridRes - 1);
        float minV = float.PositiveInfinity;
        float maxV = float.NegativeInfinity;
        for (int z = z0; z <= z1; z++)
        {
            int rowOff = z * OuterBoundsGridRes;
            for (int x = x0; x <= x1; x++)
            {
                int idx = rowOff + x;
                if (_outerMinYGrid[idx] < minV) minV = _outerMinYGrid[idx];
                if (_outerMaxYGrid[idx] > maxV) maxV = _outerMaxYGrid[idx];
            }
        }
        outMinY = (float.IsFinite(minV) ? minV : fallbackMinY) - 16f;
        outMaxY = (float.IsFinite(maxV) ? maxV : fallbackMaxY) + 16f;
    }

    private PlaneMesh GetPlaneMeshForQuads(float quads) =>
        quads >= 191f ? _mesh192 : (quads >= 95f ? _mesh96 : (quads >= 47f ? _mesh48 : (quads >= 23f ? _mesh24 : _mesh12)));

    private static void FlushBatch(MultiMeshInstance3D mmi, List<BatchItem> items, ref float[]? staging, float halfRoot, float minY, float maxY)
    {
        var mm = mmi.Multimesh;
        int count = items.Count;
        if (count == 0)
        {
            MultiMeshBufferHelper.Commit16(mm, ref staging, 0);
            mmi.Visible = false;
            return;
        }
        if (mm.InstanceCount < count)
        {
            int nextCap = Math.Max(32, (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)count));
            mm.InstanceCount = nextCap;
        }
        float[] buf = MultiMeshBufferHelper.EnsureStagingBuffer16(mm, ref staging);
        for (int i = 0; i < count; i++)
        {
            BatchItem item = items[i];
            MultiMeshBufferHelper.WriteInstance16(buf, i, in item.Xform, in item.Custom);
        }
        MultiMeshBufferHelper.Commit16(mm, ref staging, count);
        float spanY = MathF.Max(10f, maxY - minY);
        Aabb targetAabb = new(
            new Godot.Vector3(-halfRoot, minY, -halfRoot),
            new Godot.Vector3(halfRoot * 2f, spanY, halfRoot * 2f));
        if (!mmi.CustomAabb.IsEqualApprox(targetAabb))
        {
            mmi.CustomAabb = targetAabb;
        }
        mmi.Visible = true;
    }

    public Color SampleGroundTint(float worldX, float worldZ)
    {
        Color[]? grid = _groundTintGrid;
        float sizeM = _groundTintSizeM;
        if (grid is null || sizeM <= 1f || !float.IsFinite(worldX) || !float.IsFinite(worldZ))
        {
            return NeutralAlpineDustTint;
        }

        float half = sizeM * 0.5f;
        float u = (worldX + half) / sizeM;
        float v = (worldZ + half) / sizeM;
        if (u < 0f || u > 1f || v < 0f || v > 1f)
        {
            return NeutralAlpineDustTint;
        }

        float fx = u * (GroundTintGridSize - 1);
        float fy = v * (GroundTintGridSize - 1);
        int x0 = Math.Clamp((int)MathF.Floor(fx), 0, GroundTintGridSize - 1);
        int y0 = Math.Clamp((int)MathF.Floor(fy), 0, GroundTintGridSize - 1);
        int x1 = Math.Min(x0 + 1, GroundTintGridSize - 1);
        int y1 = Math.Min(y0 + 1, GroundTintGridSize - 1);
        float tx = fx - x0;
        float ty = fy - y0;

        Color c00 = grid[y0 * GroundTintGridSize + x0];
        Color c10 = grid[y0 * GroundTintGridSize + x1];
        Color c01 = grid[y1 * GroundTintGridSize + x0];
        Color c11 = grid[y1 * GroundTintGridSize + x1];
        return c00.Lerp(c10, tx).Lerp(c01.Lerp(c11, tx), ty);
    }

    public bool TryGetTileDeltaTextures(
        int tx,
        int tz,
        out Texture2D deltaHeightTex,
        out Texture2D deltaAlbedoTex,
        out float tileOriginX,
        out float tileOriginZ,
        out float tileSize)
    {
        if (_tiles is null || (uint)tx >= (uint)_gridCount || (uint)tz >= (uint)_gridCount)
        {
            deltaHeightTex = _neutralDeltaHeightTex;
            deltaAlbedoTex = _neutralDeltaAlbedoTex;
            tileOriginX = 0f;
            tileOriginZ = 0f;
            tileSize = TerrainField.TileSize;
            return false;
        }
        var tile = _tiles[tx, tz];
        tileOriginX = tile.OriginX;
        tileOriginZ = tile.OriginZ;
        tileSize = _tileSize;
        if (tile.LruSlotIndex >= 0 && _lruPool[tile.LruSlotIndex] is { } slot && slot.AssignedTileIndex == tz * _gridCount + tx)
        {
            deltaHeightTex = slot.DeltaHeightTex;
            deltaAlbedoTex = slot.DeltaAlbedoTex;
            return true;
        }
        deltaHeightTex = _neutralDeltaHeightTex;
        deltaAlbedoTex = _neutralDeltaAlbedoTex;
        return false;
    }

    public bool TryGetHeightImageFormat(out Image.Format format)
    {
        format = Image.Format.Max;
        if (RenderingServer.GetRenderingDevice() is null || _rdFailed)
        {
            return false;
        }
        format = Image.Format.Rgbah;
        return true;
    }

    public bool TrySampleBakedHeight(float wx, float wz, out float bakedHeight)
    {
        bakedHeight = 0f;
        if (_lastTerrain is not { } terrain || _tiles is null)
        {
            return false;
        }
        if (RenderingServer.GetRenderingDevice() is null || _rdFailed)
        {
            return false;
        }

        if (_hasQueuedRdFlush)
        {
            RenderingServer.ForceSync();
        }

        float half = terrain.MapHalfExtent;
        float cx = Math.Clamp(wx, -half, half);
        float cz = Math.Clamp(wz, -half, half);
        terrain.MapWorldToTile(cx, cz, out int tx, out int tz);

        var tile = _tiles[tx, tz];
        float baseH = terrain.SampleBaseHeight(cx, cz);

        if (tile.LruSlotIndex < 0)
        {
            bakedHeight = Math.Clamp(baseH, terrain.MapMinHeight, terrain.MapMaxHeight);
            return true;
        }

        var slot = _lruPool[tile.LruSlotIndex];
        if (!slot.IsRdAllocated || !slot.DeltaHeightRid.IsValid)
        {
            return false;
        }

        _readbackTargetRid = slot.DeltaHeightRid;
        _readbackResult = null;
        RenderingServer.CallOnRenderThread(Callable.From(ReadbackTextureOnRenderThread));
        RenderingServer.ForceSync();

        byte[]? raw = _readbackResult;
        if (raw is null || raw.Length < DeltaTexSize * DeltaTexSize * 8)
        {
            return false;
        }

        float pixelsPerMeter = InnerTexelSpan / _tileSize;
        float px = GutterCenterOffset + (cx - tile.OriginX) * pixelsPerMeter;
        float py = GutterCenterOffset + (cz - tile.OriginZ) * pixelsPerMeter;
        float fx = Math.Clamp(px - 0.5f, 0f, DeltaTexSize - 1.0001f);
        float fy = Math.Clamp(py - 0.5f, 0f, DeltaTexSize - 1.0001f);

        int x0 = (int)MathF.Floor(fx);
        int y0 = (int)MathF.Floor(fy);
        int x1 = Math.Min(x0 + 1, DeltaTexSize - 1);
        int y1 = Math.Min(y0 + 1, DeltaTexSize - 1);
        float txFrac = fx - x0;
        float tyFrac = fy - y0;

        float ReadHalfR(int x, int y)
        {
            int byteOff = (y * DeltaTexSize + x) * 8;
            return (float)BitConverter.ToHalf(raw, byteOff);
        }

        float h00 = ReadHalfR(x0, y0);
        float h10 = ReadHalfR(x1, y0);
        float h01 = ReadHalfR(x0, y1);
        float h11 = ReadHalfR(x1, y1);

        float deltaH = (h00 * (1f - txFrac) + h10 * txFrac) * (1f - tyFrac) +
                       (h01 * (1f - txFrac) + h11 * txFrac) * tyFrac;

        bakedHeight = Math.Clamp(baseH + deltaH, terrain.MapMinHeight, terrain.MapMaxHeight);
        return true;
    }

    private void EnsureGridAllocated(TerrainField terrain, SionMapData? sionMap)
    {
        bool needsRebuild = _tiles is null ||
                            _gridCount != terrain.TileGridCount ||
                            MathF.Abs(_tileSize - terrain.MapTileSize) > 0.01f;

        _mapSize = terrain.MapSize;
        if (sionMap is not null)
        {
            _hasDesertLeadr = false;
            _isSionTinMode = terrain.IsTinMode || sionMap.Ground.PopulatedTileCount > 0;
            EnsureSionLayer0Resources(sionMap);
            _rootSizeMeters = _hasSionOuterDem ? sionMap.Metadata.OuterSizeMeters : terrain.MapSize;
        }
        else
        {
            _lastSionMap = null;
            _isSionTinMode = false;
            _hasSionOuterDem = false;
            _hasSionInnerLeadr = false;
            _hasSionOuterLeadr = false;
            EnsureDesertEdgeResources(terrain);
            _rootSizeMeters = DesertRootSizeMeters;
        }

        _arenaHalfExtent = terrain.MapHalfExtent;
        int ratio = Math.Max(1, (int)MathF.Round(_rootSizeMeters / terrain.MapTileSize));
        _maxDepth = System.Numerics.BitOperations.TrailingZeroCount((uint)ratio) + 1;
        _mapGeneration++;

        if (needsRebuild)
        {
            if (_tiles is not null)
            {
                for (int tz = 0; tz < _gridCount; tz++)
                {
                    for (int tx = 0; tx < _gridCount; tx++)
                    {
                        var old = _tiles[tx, tz];
                        if (old?.SurfaceMesh is not null && IsInstanceValid(old.SurfaceMesh))
                        {
                            old.SurfaceMesh.QueueFree();
                        }
                    }
                }
            }

            _gridCount = terrain.TileGridCount;
            _tileSize = terrain.MapTileSize;
            _mapSize = terrain.MapSize;

            _tiles = new TileNode[_gridCount, _gridCount];
            for (int tz = 0; tz < _gridCount; tz++)
            {
                for (int tx = 0; tx < _gridCount; tx++)
                {
                    float originX = -terrain.MapHalfExtent + tx * _tileSize;
                    float originZ = -terrain.MapHalfExtent + tz * _tileSize;
                    var mat = new ShaderMaterial { Shader = _surfaceShader };
                    var mi = new MeshInstance3D
                    {
                        Name = $"Tile_{tx}_{tz}_Mesh",
                        Mesh = _mesh192,
                        MaterialOverride = mat,
                        CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                        GIMode = GeometryInstance3D.GIModeEnum.Disabled,
                        PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
                        Position = new Godot.Vector3(originX + _tileSize * 0.5f, 0f, originZ + _tileSize * 0.5f),
                        Scale = new Godot.Vector3(_tileSize, 1f, _tileSize),
                        Visible = false
                    };
                    AddChild(mi);

                    _tiles[tx, tz] = new TileNode
                    {
                        Tx = tx,
                        Tz = tz,
                        OriginX = originX,
                        OriginZ = originZ,
                        SurfaceMesh = mi,
                        SurfaceMat = mat
                    };
                }
            }
        }

        bool isSion = sionMap is not null;
        float minY = terrain.MapMinHeight;
        float maxY = terrain.MapMaxHeight;
        float span = MathF.Max(1f, maxY - minY);

        ApplySharedUniforms(_sharedNeutralMat, isSion, minY, maxY, useInstanceData: true);

        Span<float> qMin = stackalloc float[4];
        Span<float> qMax = stackalloc float[4];
        int totalPlayableTiles = _gridCount * _gridCount;
        if (_playableTileRelief is null || _playableTileRelief.Length != totalPlayableTiles)
        {
            _playableTileRelief = new float[totalPlayableTiles];
        }

        for (int tz = 0; tz < _gridCount; tz++)
        {
            for (int tx = 0; tx < _gridCount; tx++)
            {
                var tile = _tiles![tx, tz];
                var mat = tile.SurfaceMat;
                ApplySharedUniforms(mat, isSion, minY, maxY, useInstanceData: false);
                mat.SetShaderParameter("delta_height_tex", _neutralDeltaHeightTex);
                mat.SetShaderParameter("delta_albedo_tex", _neutralDeltaAlbedoTex);
                mat.SetShaderParameter("tile_origin_x", tile.OriginX);
                mat.SetShaderParameter("tile_origin_z", tile.OriginZ);
                mat.SetShaderParameter("tile_size", _tileSize);
                mat.SetShaderParameter("leaf_origin_x", tile.OriginX);
                mat.SetShaderParameter("leaf_origin_z", tile.OriginZ);
                mat.SetShaderParameter("leaf_size", _tileSize);
                mat.SetShaderParameter("leaf_morph_start", 0f);
                mat.SetShaderParameter("leaf_morph_inv_range", 0f);
                tile.SentTileQuads = -1f;
                tile.SentNeighborQuads = new Godot.Vector4(-1f, -1f, -1f, -1f);
                tile.SentMorphStart = -1f;
                tile.SentMorphInvRange = -1f;

                float tMin = float.PositiveInfinity;
                float tMax = float.NegativeInfinity;
                qMin.Fill(float.PositiveInfinity);
                qMax.Fill(float.NegativeInfinity);
                const int samples = 16;
                const int halfSamples = samples / 2;
                float stepM = _tileSize / samples;
                for (int sz = 0; sz <= samples; sz++)
                {
                    float wz = tile.OriginZ + sz * stepM;
                    int z0 = sz <= halfSamples ? 0 : 2;
                    int z1 = sz >= halfSamples ? 2 : 0;
                    for (int sx = 0; sx <= samples; sx++)
                    {
                        float wx = tile.OriginX + sx * stepM;
                        float h = terrain.SampleHeight(wx, wz);
                        if (h < tMin) tMin = h;
                        if (h > tMax) tMax = h;
                        int x0 = sx <= halfSamples ? 0 : 1;
                        int x1 = sx >= halfSamples ? 1 : 0;
                        int i00 = x0 | z0;
                        if (h < qMin[i00]) qMin[i00] = h;
                        if (h > qMax[i00]) qMax[i00] = h;
                        if (x1 != x0)
                        {
                            int i10 = x1 | z0;
                            if (h < qMin[i10]) qMin[i10] = h;
                            if (h > qMax[i10]) qMax[i10] = h;
                        }
                        if (z1 != z0)
                        {
                            int i01 = x0 | z1;
                            if (h < qMin[i01]) qMin[i01] = h;
                            if (h > qMax[i01]) qMax[i01] = h;
                            if (x1 != x0)
                            {
                                int i11 = x1 | z1;
                                if (h < qMin[i11]) qMin[i11] = h;
                                if (h > qMax[i11]) qMax[i11] = h;
                            }
                        }
                    }
                }
                tile.MinY = MathF.Max(minY, (float.IsFinite(tMin) ? tMin : minY) - 6f);
                tile.MaxY = MathF.Min(maxY, (float.IsFinite(tMax) ? tMax : maxY) + 6f);
                _playableTileRelief[tz * _gridCount + tx] =
                    (float.IsFinite(tMin) && float.IsFinite(tMax)) ? MathF.Max(0f, tMax - tMin) : 0f;
                for (int qi = 0; qi < 4; qi++)
                {
                    tile.SubMinY[qi] = MathF.Max(minY, (float.IsFinite(qMin[qi]) ? qMin[qi] : tile.MinY) - 2.5f);
                    tile.SubMaxY[qi] = MathF.Min(maxY, (float.IsFinite(qMax[qi]) ? qMax[qi] : tile.MaxY) + 2.5f);
                }
                float tileSpan = MathF.Max(1f, tile.MaxY - tile.MinY);

                tile.SurfaceMesh.CustomAabb = new Aabb(
                    new Godot.Vector3(-0.5f, tile.MinY - 2f, -0.5f),
                    new Godot.Vector3(1f, tileSpan + 4f, 1f));
            }
        }
    }

    public TerrainQuality QualityTier => _terrainQuality;
    public TerrainPbrAssets? PbrAssets => _pbrAssets;
    public bool HasSionInnerLeadr => _hasSionInnerLeadr;
    public bool HasSionOuterLeadr => _hasSionOuterLeadr;
    public Texture? SionHeroCliffMaskTex => _sionHeroCliffMaskTex;
    public bool IsHeroCliffActive => _heroCliffActive;

    public void SetHeroCliffActive(bool active)
    {
        if (_heroCliffActive == active)
        {
            return;
        }
        _heroCliffActive = active;
        float val = _sionHeroCliffMaskTex is not null && _heroCliffActive ? 1.0f : 0.0f;
        if (_sharedNeutralMat is not null)
        {
            _sharedNeutralMat.SetShaderParameter("hero_cliff_active", val);
        }
        if (_tiles is not null)
        {
            for (int tz = 0; tz < _gridCount; tz++)
            {
                for (int tx = 0; tx < _gridCount; tx++)
                {
                    if (_tiles[tx, tz]?.SurfaceMat is { } mat)
                    {
                        mat.SetShaderParameter("hero_cliff_active", val);
                    }
                }
            }
        }
        for (int i = 0; i < _scarSubLeafPool.Count; i++)
        {
            if (_scarSubLeafPool[i]?.Mat is { } mat)
            {
                mat.SetShaderParameter("hero_cliff_active", val);
            }
        }
    }

    public void ApplyGraphicsSettings(GraphicsSettings settings)
    {
        if (settings is null)
        {
            return;
        }
        _terrainQuality = settings.TerrainQuality;
        if (_sharedNeutralMat is not null)
        {
            ApplyQualityUniforms(_sharedNeutralMat);
        }
        if (_tiles is not null)
        {
            for (int tz = 0; tz < _gridCount; tz++)
            {
                for (int tx = 0; tx < _gridCount; tx++)
                {
                    if (_tiles[tx, tz]?.SurfaceMat is { } mat)
                    {
                        ApplyQualityUniforms(mat);
                    }
                }
            }
        }
        for (int i = 0; i < _scarSubLeafPool.Count; i++)
        {
            if (_scarSubLeafPool[i]?.Mat is { } mat)
            {
                ApplyQualityUniforms(mat);
            }
        }
    }

    private void ApplyQualityUniforms(ShaderMaterial mat)
    {
        TerrainQualityConfig cfg = GraphicsSettings.GetTerrainQualityConfig(_terrainQuality);
        mat.SetShaderParameter("terrain_quality_tier", (float)(int)_terrainQuality);
        mat.SetShaderParameter("terrain_disp_scale", cfg.VertexDisplacementEnabled ? cfg.VertexDispScale : 0.0f);
        mat.SetShaderParameter("terrain_pom_steps", (float)cfg.PomSteps);
        mat.SetShaderParameter("terrain_dual_max_dist", cfg.DualOctaveMaxDistM);
    }

    private void ApplySharedUniforms(ShaderMaterial mat, bool isSion, float minY, float maxY, bool useInstanceData)
    {
        mat.SetShaderParameter("base_dem_tex", isSion && _sionDemTexRd is not null ? _sionDemTexRd : _zeroDem1x1Tex);
        mat.SetShaderParameter("base_surface_tex", isSion && _sionSurfaceTex is not null ? _sionSurfaceTex : _whiteSurface1x1Tex);
        mat.SetShaderParameter("base_mask_tex", isSion && _sionMaskTex is not null ? _sionMaskTex : _zeroMask1x1Tex);
        bool hasHeroMask = isSion && _sionHeroCliffMaskTex is not null;
        mat.SetShaderParameter("hero_cliff_mask_tex", hasHeroMask ? _sionHeroCliffMaskTex! : _zeroMask1x1Tex);
        mat.SetShaderParameter("hero_cliff_mask_bounds", SionHeroCliffMaskBounds);
        mat.SetShaderParameter("hero_cliff_active", hasHeroMask && _heroCliffActive ? 1.0f : 0.0f);
        mat.SetShaderParameter("veg_density_tex", isSion && _sionVegDensityTex is not null ? _sionVegDensityTex : _blankVegDensity1x1Tex);

        if (_pbrAssets is not null)
        {
            mat.SetShaderParameter("pbr_albedo_tex", _pbrAssets.AlbedoArray);
            mat.SetShaderParameter("pbr_normal_tex", _pbrAssets.NormalArray);
            mat.SetShaderParameter("pbr_ormh_tex", _pbrAssets.OrmhArray);
            mat.SetShaderParameter("pbr_layer_means", _pbrAssets.LayerMeanLinearRgb);
            mat.SetShaderParameter("pbr_layer_scales", _pbrAssets.LayerWorldScales);
        }

        if (isSion)
        {
            mat.SetShaderParameter("outer_dem_tex", _hasSionOuterDem && _sionOuterDemTexRd is not null ? _sionOuterDemTexRd : _zeroDem1x1Tex);
            mat.SetShaderParameter("outer_mask_tex", _sionOuterMaskTex is not null ? _sionOuterMaskTex : _neutralOuterMask1x1Tex);
            mat.SetShaderParameter("outer_dem_min_y", _outerDemMinY);
            mat.SetShaderParameter("outer_dem_scale_span", _outerDemScaleSpan);
            mat.SetShaderParameter("outer_dem_grid_res", _outerDemGridRes > 1 ? (float)_outerDemGridRes : 1f);
            mat.SetShaderParameter("outer_size", _outerSizeMeters > 1f ? _outerSizeMeters : _mapSize);
            mat.SetShaderParameter("has_outer_dem", _hasSionOuterDem ? 1f : 0f);
            mat.SetShaderParameter("outer_height_min", _outerMinY);
            mat.SetShaderParameter("outer_height_max", _outerMaxY);

            mat.SetShaderParameter("leadr_m1_tex", _hasSionInnerLeadr && _sionLeadrM1TexRd is not null ? _sionLeadrM1TexRd : _neutralLeadrM1Tex);
            mat.SetShaderParameter("leadr_m2_tex", _hasSionInnerLeadr && _sionLeadrM2TexRd is not null ? _sionLeadrM2TexRd : _neutralLeadrM2Tex);
            mat.SetShaderParameter("has_leadr", _hasSionInnerLeadr ? 1f : 0f);
            mat.SetShaderParameter("outer_leadr_m1_tex", _hasSionOuterLeadr && _outerLeadrM1TexRd is not null ? _outerLeadrM1TexRd : _neutralLeadrM1Tex);
            mat.SetShaderParameter("outer_leadr_m2_tex", _hasSionOuterLeadr && _outerLeadrM2TexRd is not null ? _outerLeadrM2TexRd : _neutralLeadrM2Tex);
            mat.SetShaderParameter("has_outer_leadr", _hasSionOuterLeadr ? 1f : 0f);
        }
        else
        {
            mat.SetShaderParameter("outer_dem_tex", _desertEdgeDemTex is not null ? _desertEdgeDemTex : _zeroDem1x1Tex);
            mat.SetShaderParameter("outer_mask_tex", _neutralOuterMask1x1Tex);
            mat.SetShaderParameter("outer_dem_min_y", 0f);
            mat.SetShaderParameter("outer_dem_scale_span", 0f);
            mat.SetShaderParameter("outer_dem_grid_res", (float)DesertEdgeDemRes);
            mat.SetShaderParameter("outer_size", _mapSize);
            mat.SetShaderParameter("has_outer_dem", _desertEdgeDemTex is not null ? 1f : 0f);
            mat.SetShaderParameter("outer_height_min", -35f);
            mat.SetShaderParameter("outer_height_max", 110f);

            mat.SetShaderParameter("leadr_m1_tex", _hasDesertLeadr && _desertLeadrM1TexRd is not null ? _desertLeadrM1TexRd : _neutralLeadrM1Tex);
            mat.SetShaderParameter("leadr_m2_tex", _hasDesertLeadr && _desertLeadrM2TexRd is not null ? _desertLeadrM2TexRd : _neutralLeadrM2Tex);
            mat.SetShaderParameter("has_leadr", _hasDesertLeadr ? 1f : 0f);
            mat.SetShaderParameter("outer_leadr_m1_tex", _neutralLeadrM1Tex);
            mat.SetShaderParameter("outer_leadr_m2_tex", _neutralLeadrM2Tex);
            mat.SetShaderParameter("has_outer_leadr", 0f);
        }

        if (useInstanceData)
        {
            mat.SetShaderParameter("delta_height_tex", _neutralDeltaHeightTex);
            mat.SetShaderParameter("delta_albedo_tex", _neutralDeltaAlbedoTex);
        }

        mat.SetShaderParameter("dem_min_y", isSion ? _sionDemMinY : 0f);
        mat.SetShaderParameter("dem_scale_span", isSion ? _sionDemScaleSpan : 0f);
        mat.SetShaderParameter("dem_grid_res", isSion ? _sionDemGridRes : 1f);
        mat.SetShaderParameter("desert_seed_offset", isSion ? Vector2.Zero : new Vector2(_desertSeedOffsetX, _desertSeedOffsetZ));
        mat.SetShaderParameter("height_min", minY);
        mat.SetShaderParameter("height_max", maxY);
        mat.SetShaderParameter("map_size", _mapSize);
        mat.SetShaderParameter("inner_span", InnerTexelSpan);
        mat.SetShaderParameter("tex_size", (float)DeltaTexSize);
        mat.SetShaderParameter("gutter_center", GutterCenterOffset);
        mat.SetShaderParameter("is_sion", isSion ? 1f : 0f);
        mat.SetShaderParameter("is_sion_tin", (isSion && _isSionTinMode) ? 1f : 0f);
        mat.SetShaderParameter("use_instance_data", useInstanceData ? 1f : 0f);
        ApplyQualityUniforms(mat);
    }

    private void EnsureDesertEdgeResources(TerrainField terrain)
    {
        if (ReferenceEquals(_desertEdgeForTerrain, terrain) && _desertEdgeDemTex is not null)
        {
            _hasDesertLeadr = _loadedDesertHasLeadr && _desertLeadrM1TexRd is not null && _desertLeadrM2TexRd is not null;
            return;
        }
        _desertEdgeForTerrain = terrain;
        _desertSeedOffsetX = terrain.DesertSeedOffsetX;
        _desertSeedOffsetZ = terrain.DesertSeedOffsetZ;
        float size = terrain.MapSize;
        float half = terrain.MapHalfExtent;
        float step = size / (DesertEdgeDemRes - 1);
        byte[] bytes = new byte[DesertEdgeDemRes * DesertEdgeDemRes * 4];
        for (int z = 0; z < DesertEdgeDemRes; z++)
        {
            float wz = -half + z * step;
            for (int x = 0; x < DesertEdgeDemRes; x++)
            {
                float wx = -half + x * step;
                float h = terrain.SampleHeight(wx, wz);
                int off = (z * DesertEdgeDemRes + x) * 4;
                MemoryMarshal.Write(bytes.AsSpan(off, 4), in h);
            }
        }
        var img = Image.CreateFromData(DesertEdgeDemRes, DesertEdgeDemRes, false, Image.Format.Rf, bytes);
        _desertEdgeDemTex = ImageTexture.CreateFromImage(img);

        if (RenderingServer.GetRenderingDevice() is not null)
        {
            _desertLeadrM1TexRd ??= new Texture2Drd();
            _desertLeadrM2TexRd ??= new Texture2Drd();
            _pendingDesertDemBytes = bytes;
            _pendingDesertMapSize = size;
            _loadedDesertHasLeadr = true;
            _hasDesertLeadr = true;
            RenderingServer.CallOnRenderThread(Callable.From(BakeDesertLeadrOnRenderThread));
        }
        else
        {
            _loadedDesertHasLeadr = false;
            _hasDesertLeadr = false;
        }
    }

    private void EnsureSionLayer0Resources(SionMapData sionMap)
    {
        if (string.Equals(_loadedSionDir, sionMap.DirectoryPath, StringComparison.OrdinalIgnoreCase))
        {
            _hasSionOuterDem = _loadedSionHasOuterTerrain && sionMap.HasOuterTerrain;
            _hasSionInnerLeadr = _loadedSionHasInnerLeadr;
            _hasSionOuterLeadr = _loadedSionHasOuterLeadr;
            return;
        }
        _loadedSionDir = sionMap.DirectoryPath;
        SionAssetLoadCount++;
        bool useTinDerivedDem = sionMap.Ground.PopulatedTileCount > 0;
        ushort[]? derivedTinDem = null;
        if (useTinDerivedDem)
        {
            const int DerivedDemRes = 2049;
            derivedTinDem = sionMap.Ground.RasterizeDerivedHeightU16(DerivedDemRes, out _sionDemMinY, out float derivedScale);
            _sionDemScaleSpan = 65535.0f * derivedScale;
            _sionDemGridRes = DerivedDemRes;
        }
        else
        {
            _sionDemMinY = sionMap.BaseDemMinY;
            _sionDemScaleSpan = 65535.0f * sionMap.BaseDemScale;
            _sionDemGridRes = sionMap.Metadata.GridRes;
        }

        string surfPath = Path.Combine(sionMap.DirectoryPath, sionMap.Metadata.SurfaceTexture);
        if (!File.Exists(surfPath))
        {
            throw new FileNotFoundException($"Missing Sion terrain surface texture: {surfPath}", surfPath);
        }
        var surfImg = Image.LoadFromFile(surfPath)
            ?? throw new InvalidOperationException($"Failed to decode Sion terrain surface texture: {surfPath}");

        var tintImg = (Image)surfImg.Duplicate();
        tintImg.Resize(GroundTintGridSize, GroundTintGridSize, Image.Interpolation.Bilinear);
        var grid = new Color[GroundTintGridSize * GroundTintGridSize];
        for (int y = 0; y < GroundTintGridSize; y++)
        {
            for (int x = 0; x < GroundTintGridSize; x++)
            {
                Color c = tintImg.GetPixel(x, y);
                grid[y * GroundTintGridSize + x] = new Color(
                    Math.Clamp(c.R + 0.11f, 0.20f, 0.90f),
                    Math.Clamp(c.G + 0.11f, 0.20f, 0.88f),
                    Math.Clamp(c.B + 0.10f, 0.18f, 0.84f),
                    1.0f);
            }
        }
        _groundTintGrid = grid;
        _groundTintSizeM = sionMap.Metadata.SizeMeters;

        surfImg.GenerateMipmaps();
        _sionSurfaceTex = ImageTexture.CreateFromImage(surfImg);

        string maskName = string.IsNullOrWhiteSpace(sionMap.Metadata.SurfaceMaskTexture)
            ? "terrain_surface_mask.png"
            : sionMap.Metadata.SurfaceMaskTexture;
        string maskPath = Path.Combine(sionMap.DirectoryPath, maskName);
        if (File.Exists(maskPath))
        {
            var maskImg = Image.LoadFromFile(maskPath);
            if (maskImg is not null && !maskImg.IsEmpty())
            {
                maskImg.GenerateMipmaps();
                _sionMaskTex = ImageTexture.CreateFromImage(maskImg);
            }
        }

        _sionHeroCliffMaskTex = null;
        string heroMaskPath = Path.Combine(sionMap.DirectoryPath, "valere_tourbillon_cliff_mask.png");
        if (File.Exists(heroMaskPath))
        {
            var heroMaskImg = Image.LoadFromFile(heroMaskPath);
            if (heroMaskImg is not null && !heroMaskImg.IsEmpty())
            {
                if (heroMaskImg.GetFormat() != Image.Format.L8)
                {
                    heroMaskImg.Convert(Image.Format.L8);
                }
                _sionHeroCliffMaskTex = ImageTexture.CreateFromImage(heroMaskImg);
            }
        }

        _loadedSionHasOuterTerrain = sionMap.HasOuterTerrain && sionMap.OuterDem is not null;
        _hasSionOuterDem = _loadedSionHasOuterTerrain;
        if (sionMap.HasOuterTerrain && sionMap.OuterDem is { } outerDem)
        {
            _outerDemMinY = sionMap.OuterDemMinY;
            _outerDemScaleSpan = 65535.0f * sionMap.OuterDemScale;
            _outerDemGridRes = sionMap.Metadata.OuterGridRes;
            _outerSizeMeters = sionMap.Metadata.OuterSizeMeters;

            ushort maxQ = 0;
            for (int i = 0; i < outerDem.Length; i++)
            {
                if (outerDem[i] > maxQ) maxQ = outerDem[i];
            }
            _outerMinY = _outerDemMinY - 10f;
            _outerMaxY = _outerDemMinY + maxQ * sionMap.OuterDemScale + 10f;
            BuildOuterBoundsGrid(outerDem, _outerDemGridRes, _outerDemMinY, sionMap.OuterDemScale);

            if (!string.IsNullOrWhiteSpace(sionMap.OuterMaskPath) && File.Exists(sionMap.OuterMaskPath))
            {
                var oMaskImg = Image.LoadFromFile(sionMap.OuterMaskPath);
                if (oMaskImg is not null && !oMaskImg.IsEmpty())
                {
                    if (oMaskImg.GetFormat() != Image.Format.Rgba8)
                    {
                        oMaskImg.Convert(Image.Format.Rgba8);
                    }
                    _pendingOuterMaskBytes = oMaskImg.GetData();
                    _pendingOuterMaskW = oMaskImg.GetWidth();
                    _pendingOuterMaskH = oMaskImg.GetHeight();
                    oMaskImg.GenerateMipmaps();
                    _sionOuterMaskTex = ImageTexture.CreateFromImage(oMaskImg);
                }
            }
        }

        string vegPath = Path.Combine(sionMap.DirectoryPath, "terrain_veg_density.png");
        if (File.Exists(vegPath))
        {
            var vegImg = Image.LoadFromFile(vegPath);
            if (vegImg is not null && !vegImg.IsEmpty())
            {
                vegImg.GenerateMipmaps();
                _sionVegDensityTex = ImageTexture.CreateFromImage(vegImg);
            }
        }

        if (RenderingServer.GetRenderingDevice() is not null)
        {
            _sionDemTexRd ??= new Texture2Drd();
            ushort[] visualDem = derivedTinDem ?? sionMap.BaseDem;
            byte[] demBytes = new byte[visualDem.Length * 2];
            Buffer.BlockCopy(visualDem, 0, demBytes, 0, demBytes.Length);
            _pendingSionDemUpload = demBytes;
            _pendingSionDemRes = (int)_sionDemGridRes;

            if (useTinDerivedDem)
            {
                // Sion TIN mode skips inner playable leaves and terrain_leadr_inner.u16z completely.
                _pendingSionInnerRdld = null;
                _pendingSionInnerBakeFromDem = false;
                _loadedSionHasInnerLeadr = false;
                _hasSionInnerLeadr = false;
            }
            else
            {
                // Load Track C RDLD v1 LiDAR LEADR if present; otherwise fallback to GPU DEM bake
                _sionLeadrM1TexRd ??= new Texture2Drd();
                _sionLeadrM2TexRd ??= new Texture2Drd();
                string rdldPath = Path.Combine(sionMap.DirectoryPath, "terrain_leadr_inner.u16z");
                string? rdldErr = null;
                if (File.Exists(rdldPath) && TerrainPbrLibrary.TryLoadRdldV1(rdldPath, out RdldLeadrData? rdld, out rdldErr) && rdld is not null)
                {
                    _pendingSionInnerRdld = rdld;
                    _pendingSionInnerBakeFromDem = false;
                    _loadedSionHasInnerLeadr = true;
                    _hasSionInnerLeadr = true;
                    GD.Print($"TerrainRenderer: loaded Track C RDLD v1 LiDAR LEADR ({rdld.Resolution}x{rdld.Resolution}, flags={rdld.Flags}) from {rdldPath}");
                }
                else
                {
                    if (File.Exists(rdldPath))
                    {
                        GD.PrintErr($"TerrainRenderer: failed to decode {rdldPath} ({rdldErr}); falling back to GPU DEM LEADR bake.");
                    }
                    _pendingSionInnerRdld = null;
                    _pendingSionInnerBakeFromDem = true;
                    _loadedSionHasInnerLeadr = true;
                    _hasSionInnerLeadr = true;
                }
            }
            RenderingServer.CallOnRenderThread(Callable.From(UploadSionDemOnRenderThread));

            if (sionMap.HasOuterTerrain && sionMap.OuterDem is { } od)
            {
                _sionOuterDemTexRd ??= new Texture2Drd();
                _outerLeadrM1TexRd ??= new Texture2Drd();
                _outerLeadrM2TexRd ??= new Texture2Drd();
                byte[] outerBytes = new byte[od.Length * 2];
                Buffer.BlockCopy(od, 0, outerBytes, 0, outerBytes.Length);
                _pendingSionOuterDemUpload = outerBytes;
                _pendingSionOuterDemRes = sionMap.Metadata.OuterGridRes;
                _loadedSionHasOuterLeadr = true;
                _hasSionOuterLeadr = true;
                RenderingServer.CallOnRenderThread(Callable.From(UploadSionOuterDemOnRenderThread));
            }
            else
            {
                _loadedSionHasOuterLeadr = false;
                _hasSionOuterLeadr = false;
            }
        }
        else
        {
            _loadedSionHasInnerLeadr = false;
            _loadedSionHasOuterLeadr = false;
            _hasSionInnerLeadr = false;
            _hasSionOuterLeadr = false;
        }
    }

    private void EnqueueTileBake(int tx, int tz, TileNode tile, TerrainField terrain, bool isSion)
    {
        // Strict IsInPlayableArena guard: outer quadtree nodes can never allocate _deltaPool slots.
        if ((uint)tx >= (uint)_gridCount || (uint)tz >= (uint)_gridCount)
        {
            return;
        }

        long t0 = RustToDust.Ymir.ArenaSession.PerfEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;

        IReadOnlyList<int> indices = terrain.GetTileBrushIndices(tx, tz);
        if (indices.Count == 0 && isSion)
        {
            ReleaseTileSlot(tile);
            tile.SurfaceMat.SetShaderParameter("delta_height_tex", _neutralDeltaHeightTex);
            tile.SurfaceMat.SetShaderParameter("delta_albedo_tex", _neutralDeltaAlbedoTex);
            return;
        }

        if (_rdFailed)
        {
            ReleaseTileSlot(tile);
            tile.SurfaceMat.SetShaderParameter("delta_height_tex", _neutralDeltaHeightTex);
            tile.SurfaceMat.SetShaderParameter("delta_albedo_tex", _neutralDeltaAlbedoTex);
            return;
        }

        int tileIdx = tz * _gridCount + tx;
        LruSlot slot = AcquireLruSlot(tileIdx, tile);
        tile.SurfaceMat.SetShaderParameter("delta_height_tex", slot.DeltaHeightTex);
        tile.SurfaceMat.SetShaderParameter("delta_albedo_tex", slot.DeltaAlbedoTex);

        if (RenderingServer.GetRenderingDevice() is not null && !_rdFailed)
        {
            var brushes = terrain.Brushes;
            var gpuList = new List<GpuBrush>(Math.Min(indices.Count, MaxTracksPerTile + 128));
            List<int>? trackIndices = null;
            for (int i = 0; i < indices.Count; i++)
            {
                int brushIdx = indices[i];
                var b = brushes[brushIdx];
                if (b.RadiusX <= 0.05f || b.RadiusZ <= 0.05f)
                {
                    continue;
                }
                if (b.Kind == TerrainBrushKind.Track)
                {
                    trackIndices ??= new List<int>(Math.Min(indices.Count, MaxTracksPerTile));
                    trackIndices.Add(brushIdx);
                    continue;
                }
                AppendGpuBrush(gpuList, in b);
            }

            if (trackIndices is { Count: > 0 })
            {
                if (trackIndices.Count > MaxTracksPerTile)
                {
                    trackIndices.Sort((a, c) => brushes[c].Id.CompareTo(brushes[a].Id));
                    for (int i = MaxTracksPerTile - 1; i >= 0; i--)
                    {
                        var b = brushes[trackIndices[i]];
                        AppendGpuBrush(gpuList, in b);
                    }
                }
                else
                {
                    for (int i = 0; i < trackIndices.Count; i++)
                    {
                        var b = brushes[trackIndices[i]];
                        AppendGpuBrush(gpuList, in b);
                    }
                }
            }

            lock (_jobLock)
            {
                _pendingJobs.Add(new PendingBakeJob
                {
                    SlotIndex = slot.SlotIndex,
                    TileOriginX = tile.OriginX,
                    TileOriginZ = tile.OriginZ,
                    TileSize = _tileSize,
                    IsSion = isSion,
                    Brushes = gpuList.ToArray()
                });
            }
        }

        if (t0 != 0)
        {
            PerfBakeTileMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            PerfBakeTileCalls++;
        }
    }

    private static void AppendGpuBrush(List<GpuBrush> gpuList, in TerrainBrush b)
    {
        float invRx = 1f / MathF.Max(0.1f, b.RadiusX);
        float invRz = 1f / MathF.Max(0.1f, b.RadiusZ);
        float maxR = (b.Kind == TerrainBrushKind.GradedTrack || b.Kind == TerrainBrushKind.Ramp)
            ? MathF.Max(0.1f, b.RadiusX + b.RadiusZ)
            : (b.Kind == TerrainBrushKind.Track
                ? MathF.Max(0.1f, MathF.Sqrt(b.RadiusX * b.RadiusX + b.RadiusZ * b.RadiusZ))
                : MathF.Max(0.1f, MathF.Max(b.RadiusX, b.RadiusZ)));
        float packedKind = TerrainField.PackGpuBrushKind(b.Kind, b.Metallic);
        gpuList.Add(new GpuBrush
        {
            PosRot = new Vector4(b.X, b.Z, MathF.Cos(b.RotationRad), MathF.Sin(b.RotationRad)),
            RadDelta = new Vector4(invRx, invRz, b.HeightDelta, maxR * maxR),
            MatColor = new Vector4(b.AlbedoR, b.AlbedoG, b.AlbedoB, packedKind)
        });
    }

    private LruSlot AcquireLruSlot(int tileIdx, TileNode tile)
    {
        if ((uint)tileIdx >= (uint)(_gridCount * _gridCount))
        {
            throw new InvalidOperationException($"Refusing to allocate GPU scar slot outside playable arena (tileIdx={tileIdx}).");
        }

        _lruClock++;
        if (tile.LruSlotIndex >= 0)
        {
            var cur = _lruPool[tile.LruSlotIndex];
            if (cur.AssignedTileIndex == tileIdx)
            {
                cur.LastUsedSeq = _lruClock;
                return cur;
            }
        }

        int bestIdx = -1;
        ulong bestAge = ulong.MaxValue;
        for (int i = 0; i < MaxGpuScarTiles; i++)
        {
            if (_lruPool[i].AssignedTileIndex < 0)
            {
                bestIdx = i;
                break;
            }
            if (_lruPool[i].LastUsedSeq < bestAge)
            {
                bestAge = _lruPool[i].LastUsedSeq;
                bestIdx = i;
            }
        }

        var chosen = _lruPool[bestIdx];
        if (chosen.AssignedTileIndex >= 0 && _tiles is not null)
        {
            int prevTileIdx = chosen.AssignedTileIndex;
            int prevTx = prevTileIdx % _gridCount;
            int prevTz = prevTileIdx / _gridCount;
            if ((uint)prevTx < (uint)_gridCount && (uint)prevTz < (uint)_gridCount)
            {
                var evicted = _tiles[prevTx, prevTz];
                if (evicted.LruSlotIndex == bestIdx)
                {
                    evicted.LruSlotIndex = -1;
                    evicted.BakedVisualVersion = -1;
                    evicted.BakedStructuralVersion = -1;
                    evicted.SurfaceMat.SetShaderParameter("delta_height_tex", _neutralDeltaHeightTex);
                    evicted.SurfaceMat.SetShaderParameter("delta_albedo_tex", _neutralDeltaAlbedoTex);
                }
            }
        }

        chosen.AssignedTileIndex = tileIdx;
        chosen.LastUsedSeq = _lruClock;
        tile.LruSlotIndex = bestIdx;
        return chosen;
    }

    private void ReleaseTileSlot(TileNode tile)
    {
        if (tile.LruSlotIndex >= 0)
        {
            var slot = _lruPool[tile.LruSlotIndex];
            if (slot.AssignedTileIndex == tile.Tz * _gridCount + tile.Tx)
            {
                slot.AssignedTileIndex = -1;
            }
            tile.LruSlotIndex = -1;
        }
    }

    private void DispatchPendingJobsIfNeeded()
    {
        if (RenderingServer.GetRenderingDevice() is null || _rdFailed)
        {
            lock (_jobLock)
            {
                _pendingJobs.Clear();
            }
            return;
        }

        bool any;
        lock (_jobLock)
        {
            any = _pendingJobs.Count > 0;
        }
        if (any)
        {
            _hasQueuedRdFlush = true;
            RenderingServer.CallOnRenderThread(Callable.From(FlushPendingGpuBakesOnRenderThread));
        }
    }

    private void UploadSionDemOnRenderThread()
    {
        RenderingDevice? rd = RenderingServer.GetRenderingDevice();
        byte[]? demBytes = _pendingSionDemUpload;
        int res = _pendingSionDemRes;
        _pendingSionDemUpload = null;
        if (rd is null || demBytes is null || res <= 1)
        {
            return;
        }

        if (_sionDemRid.IsValid)
        {
            if (_sionDemTexRd is not null)
            {
                _sionDemTexRd.TextureRdRid = new Rid();
            }
            rd.FreeRid(_sionDemRid);
            _sionDemRid = new Rid();
        }

        var fmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = RenderingDevice.DataFormat.R16Unorm,
            Width = (uint)res,
            Height = (uint)res,
            Depth = 1,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.CanUpdateBit
        };
        var dataArr = new Godot.Collections.Array<byte[]> { demBytes };
        _sionDemRid = rd.TextureCreate(fmt, new RDTextureView(), dataArr);
        if (_sionDemTexRd is not null && _sionDemRid.IsValid)
        {
            _sionDemTexRd.TextureRdRid = _sionDemRid;
        }

        if (_rdInitialized && _sionDemRid.IsValid)
        {
            for (int i = 0; i < _lruPool.Length; i++)
            {
                var slot = _lruPool[i];
                if (slot is not null && slot.IsRdAllocated)
                {
                    if (slot.UniformSetRid.IsValid)
                    {
                        rd.FreeRid(slot.UniformSetRid);
                    }
                    slot.UniformSetRid = BuildSlotUniformSet(rd, slot);
                }
            }
        }

        RdldLeadrData? rdld = _pendingSionInnerRdld;
        bool bakeFromDem = _pendingSionInnerBakeFromDem;
        _pendingSionInnerRdld = null;
        _pendingSionInnerBakeFromDem = false;
        if (rdld is not null)
        {
            UploadAndDownsampleRdldOnRenderThread(
                rd,
                rdld,
                ref _sionLeadrM1Rid,
                ref _sionLeadrM2Rid,
                _sionLeadrM1TexRd,
                _sionLeadrM2TexRd);
        }
        else if (bakeFromDem && _sionDemRid.IsValid)
        {
            BakeDemLeadrPyramidOnRenderThread(
                rd,
                _sionDemRid,
                _leadrDummyMaskRid,
                SionFallbackLeadrRes,
                _sionDemMinY,
                _sionDemScaleSpan,
                _mapSize,
                _sionDemGridRes,
                subSamples: 6,
                isOuterAlps: false,
                ref _sionLeadrM1Rid,
                ref _sionLeadrM2Rid,
                _sionLeadrM1TexRd,
                _sionLeadrM2TexRd);
        }
    }

    private void UploadSionOuterDemOnRenderThread()
    {
        RenderingDevice? rd = RenderingServer.GetRenderingDevice();
        byte[]? demBytes = _pendingSionOuterDemUpload;
        int res = _pendingSionOuterDemRes;
        byte[]? maskBytes = _pendingOuterMaskBytes;
        int maskW = _pendingOuterMaskW;
        int maskH = _pendingOuterMaskH;
        _pendingSionOuterDemUpload = null;
        _pendingOuterMaskBytes = null;
        if (rd is null || demBytes is null || res <= 1)
        {
            return;
        }

        if (_sionOuterDemRid.IsValid)
        {
            if (_sionOuterDemTexRd is not null)
            {
                _sionOuterDemTexRd.TextureRdRid = new Rid();
            }
            rd.FreeRid(_sionOuterDemRid);
            _sionOuterDemRid = new Rid();
        }

        var fmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = RenderingDevice.DataFormat.R16Unorm,
            Width = (uint)res,
            Height = (uint)res,
            Depth = 1,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.CanUpdateBit
        };
        var dataArr = new Godot.Collections.Array<byte[]> { demBytes };
        _sionOuterDemRid = rd.TextureCreate(fmt, new RDTextureView(), dataArr);
        if (_sionOuterDemTexRd is not null && _sionOuterDemRid.IsValid)
        {
            _sionOuterDemTexRd.TextureRdRid = _sionOuterDemRid;
        }

        if (_sionOuterDemRid.IsValid && EnsureLeadrPipelineOnRenderThread(rd))
        {
            Rid tempMaskRid = new Rid();
            if (maskBytes is not null && maskW > 0 && maskH > 0 && maskBytes.Length == maskW * maskH * 4)
            {
                var maskFmt = new RDTextureFormat
                {
                    TextureType = RenderingDevice.TextureType.Type2D,
                    Format = RenderingDevice.DataFormat.R8G8B8A8Unorm,
                    Width = (uint)maskW,
                    Height = (uint)maskH,
                    Depth = 1,
                    Mipmaps = 1,
                    ArrayLayers = 1,
                    Samples = RenderingDevice.TextureSamples.Samples1,
                    UsageBits = RenderingDevice.TextureUsageBits.SamplingBit
                };
                tempMaskRid = rd.TextureCreate(maskFmt, new RDTextureView(), new Godot.Collections.Array<byte[]> { maskBytes });
            }

            BakeDemLeadrPyramidOnRenderThread(
                rd,
                _sionOuterDemRid,
                tempMaskRid.IsValid ? tempMaskRid : _leadrDummyMaskRid,
                SionOuterLeadrRes,
                _outerDemMinY,
                _outerDemScaleSpan,
                _outerSizeMeters,
                _outerDemGridRes,
                subSamples: 4,
                isOuterAlps: true,
                ref _outerLeadrM1Rid,
                ref _outerLeadrM2Rid,
                _outerLeadrM1TexRd,
                _outerLeadrM2TexRd);

            if (tempMaskRid.IsValid)
            {
                rd.FreeRid(tempMaskRid);
            }
        }
    }

    private void BakeDesertLeadrOnRenderThread()
    {
        RenderingDevice? rd = RenderingServer.GetRenderingDevice();
        byte[]? demBytes = _pendingDesertDemBytes;
        float mapSize = _pendingDesertMapSize;
        _pendingDesertDemBytes = null;
        if (rd is null || demBytes is null || mapSize <= 1f || !EnsureLeadrPipelineOnRenderThread(rd))
        {
            return;
        }

        var demFmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = RenderingDevice.DataFormat.R32Sfloat,
            Width = DesertEdgeDemRes,
            Height = DesertEdgeDemRes,
            Depth = 1,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit
        };
        Rid tempDemRid = rd.TextureCreate(demFmt, new RDTextureView(), new Godot.Collections.Array<byte[]> { demBytes });
        if (!tempDemRid.IsValid)
        {
            return;
        }

        BakeDemLeadrPyramidOnRenderThread(
            rd,
            tempDemRid,
            _leadrDummyMaskRid,
            DesertLeadrRes,
            demMinY: 0f,
            demScaleSpan: 0f,
            domainSizeM: mapSize,
            demGridRes: DesertEdgeDemRes,
            subSamples: 4,
            isOuterAlps: false,
            ref _desertLeadrM1Rid,
            ref _desertLeadrM2Rid,
            _desertLeadrM1TexRd,
            _desertLeadrM2TexRd);

        rd.FreeRid(tempDemRid);
    }

    private bool EnsureLeadrPipelineOnRenderThread(RenderingDevice rd)
    {
        if (_leadrRdInitialized)
        {
            return true;
        }
        if (_leadrRdFailed)
        {
            return false;
        }

        string source = ComputeShaderLoader.LoadGlslSource("res://terrain_leadr_bake.glsl");
        if (string.IsNullOrWhiteSpace(source))
        {
            GD.PrintErr("TerrainRenderer: missing compute shader res://terrain_leadr_bake.glsl");
            _leadrRdFailed = true;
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
            GD.PrintErr($"TerrainRenderer: SPIR-V compile error in terrain_leadr_bake.glsl: {spirv.CompileErrorCompute}");
            _leadrRdFailed = true;
            return false;
        }

        _leadrShaderRid = rd.ShaderCreateFromSpirV(spirv, "terrain_leadr_bake");
        _leadrPipeRid = rd.ComputePipelineCreate(_leadrShaderRid);
        if (!_leadrShaderRid.IsValid || !_leadrPipeRid.IsValid)
        {
            GD.PrintErr("TerrainRenderer: failed to create LEADR compute pipeline");
            _leadrRdFailed = true;
            return false;
        }

        _leadrSamplerRid = rd.SamplerCreate(new RDSamplerState
        {
            MagFilter = RenderingDevice.SamplerFilter.Linear,
            MinFilter = RenderingDevice.SamplerFilter.Linear,
            RepeatU = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatW = RenderingDevice.SamplerRepeatMode.ClampToEdge
        });

        var dummyM1Fmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = RenderingDevice.DataFormat.R16G16Sfloat,
            Width = 1,
            Height = 1,
            Depth = 1,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.StorageBit | RenderingDevice.TextureUsageBits.SamplingBit
        };
        _leadrDummyM1Rid = rd.TextureCreate(dummyM1Fmt, new RDTextureView(), new Godot.Collections.Array<byte[]> { new byte[4] });

        var dummyM2Fmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = RenderingDevice.DataFormat.R16G16B16A16Sfloat,
            Width = 1,
            Height = 1,
            Depth = 1,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.StorageBit | RenderingDevice.TextureUsageBits.SamplingBit
        };
        _leadrDummyM2Rid = rd.TextureCreate(dummyM2Fmt, new RDTextureView(), new Godot.Collections.Array<byte[]> { new byte[8] });

        var dummyMaskFmt = new RDTextureFormat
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
        _leadrDummyMaskRid = rd.TextureCreate(dummyMaskFmt, new RDTextureView(), new Godot.Collections.Array<byte[]> { new byte[] { 0, 0, 0, 128 } });

        _leadrRdInitialized = true;
        return true;
    }

    private Rid BuildLeadrUniformSet(
        RenderingDevice rd,
        Rid dstM1View,
        Rid dstM2View,
        Rid srcDemRid,
        Rid srcMaskRid,
        Rid srcM1View,
        Rid srcM2View)
    {
        var uniforms = new Godot.Collections.Array<RDUniform>
        {
            new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 0, _Ids = new Godot.Collections.Array<Rid> { dstM1View } },
            new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 1, _Ids = new Godot.Collections.Array<Rid> { dstM2View } },
            new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 2, _Ids = new Godot.Collections.Array<Rid> { _leadrSamplerRid, srcDemRid } },
            new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 3, _Ids = new Godot.Collections.Array<Rid> { _leadrSamplerRid, srcMaskRid } },
            new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 4, _Ids = new Godot.Collections.Array<Rid> { srcM1View } },
            new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 5, _Ids = new Godot.Collections.Array<Rid> { srcM2View } }
        };
        return rd.UniformSetCreate(uniforms, _leadrShaderRid, 0);
    }

    private static int CalcMipCount(int size)
    {
        int mips = 1;
        while ((size >> mips) >= 1)
        {
            mips++;
        }
        return mips;
    }

    private static void AllocateLeadrPair(
        RenderingDevice rd,
        int res,
        int mipCount,
        ref Rid m1Rid,
        ref Rid m2Rid,
        Texture2Drd? m1TexRd,
        Texture2Drd? m2TexRd)
    {
        if (m1TexRd is not null) m1TexRd.TextureRdRid = new Rid();
        if (m2TexRd is not null) m2TexRd.TextureRdRid = new Rid();
        if (m1Rid.IsValid) { rd.FreeRid(m1Rid); m1Rid = new Rid(); }
        if (m2Rid.IsValid) { rd.FreeRid(m2Rid); m2Rid = new Rid(); }

        var m1Fmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = RenderingDevice.DataFormat.R16G16Sfloat,
            Width = (uint)res,
            Height = (uint)res,
            Depth = 1,
            Mipmaps = (uint)mipCount,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit |
                        RenderingDevice.TextureUsageBits.StorageBit |
                        RenderingDevice.TextureUsageBits.CanCopyToBit
        };
        var m2Fmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = RenderingDevice.DataFormat.R16G16B16A16Sfloat,
            Width = (uint)res,
            Height = (uint)res,
            Depth = 1,
            Mipmaps = (uint)mipCount,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit |
                        RenderingDevice.TextureUsageBits.StorageBit |
                        RenderingDevice.TextureUsageBits.CanCopyToBit
        };

        m1Rid = rd.TextureCreate(m1Fmt, new RDTextureView());
        m2Rid = rd.TextureCreate(m2Fmt, new RDTextureView());
    }

    private void UploadAndDownsampleRdldOnRenderThread(
        RenderingDevice rd,
        RdldLeadrData rdld,
        ref Rid m1Rid,
        ref Rid m2Rid,
        Texture2Drd? m1TexRd,
        Texture2Drd? m2TexRd)
    {
        if (!EnsureLeadrPipelineOnRenderThread(rd))
        {
            return;
        }

        int res = rdld.Resolution;
        int mipCount = CalcMipCount(res);
        AllocateLeadrPair(rd, res, mipCount, ref m1Rid, ref m2Rid, m1TexRd, m2TexRd);
        if (!m1Rid.IsValid || !m2Rid.IsValid)
        {
            return;
        }

        // Zero-repack upload of Track C mip 0 via 1-mip staging textures -> TextureCopy to mip 0
        var stageM1Fmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = RenderingDevice.DataFormat.R16G16Sfloat,
            Width = (uint)res,
            Height = (uint)res,
            Depth = 1,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.CanCopyFromBit
        };
        var stageM2Fmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = RenderingDevice.DataFormat.R16G16B16A16Sfloat,
            Width = (uint)res,
            Height = (uint)res,
            Depth = 1,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.CanCopyFromBit
        };
        Rid stageM1 = rd.TextureCreate(stageM1Fmt, new RDTextureView(), new Godot.Collections.Array<byte[]> { rdld.M1Bytes });
        Rid stageM2 = rd.TextureCreate(stageM2Fmt, new RDTextureView(), new Godot.Collections.Array<byte[]> { rdld.M2Bytes });
        rd.TextureCopy(stageM1, m1Rid, Godot.Vector3.Zero, Godot.Vector3.Zero, new Godot.Vector3(res, res, 1), 0, 0, 0, 0);
        rd.TextureCopy(stageM2, m2Rid, Godot.Vector3.Zero, Godot.Vector3.Zero, new Godot.Vector3(res, res, 1), 0, 0, 0, 0);
        rd.FreeRid(stageM1);
        rd.FreeRid(stageM2);

        DownsampleLeadrMipsOnRenderThread(rd, res, mipCount, m1Rid, m2Rid);
        if (m1TexRd is not null) m1TexRd.TextureRdRid = m1Rid;
        if (m2TexRd is not null) m2TexRd.TextureRdRid = m2Rid;
    }

    private void BakeDemLeadrPyramidOnRenderThread(
        RenderingDevice rd,
        Rid srcDemRid,
        Rid srcMaskRid,
        int res,
        float demMinY,
        float demScaleSpan,
        float domainSizeM,
        float demGridRes,
        int subSamples,
        bool isOuterAlps,
        ref Rid m1Rid,
        ref Rid m2Rid,
        Texture2Drd? m1TexRd,
        Texture2Drd? m2TexRd)
    {
        if (!EnsureLeadrPipelineOnRenderThread(rd) || !srcDemRid.IsValid)
        {
            return;
        }

        int mipCount = CalcMipCount(res);
        AllocateLeadrPair(rd, res, mipCount, ref m1Rid, ref m2Rid, m1TexRd, m2TexRd);
        if (!m1Rid.IsValid || !m2Rid.IsValid)
        {
            return;
        }

        Rid m1Mip0 = rd.TextureCreateSharedFromSlice(new RDTextureView(), m1Rid, 0, 0, 1, RenderingDevice.TextureSliceType.Slice2D);
        Rid m2Mip0 = rd.TextureCreateSharedFromSlice(new RDTextureView(), m2Rid, 0, 0, 1, RenderingDevice.TextureSliceType.Slice2D);
        Rid stage0Set = BuildLeadrUniformSet(rd, m1Mip0, m2Mip0, srcDemRid, srcMaskRid, _leadrDummyM1Rid, _leadrDummyM2Rid);

        var push = new LeadrBakePush
        {
            DemInfo = new Vector4(demMinY, demScaleSpan, domainSizeM, demGridRes),
            DstW = (uint)res,
            DstH = (uint)res,
            SrcW = (uint)res,
            SrcH = (uint)res,
            Stage = 0u,
            SubSamples = (uint)Math.Max(1, subSamples),
            IsOuterAlps = isOuterAlps ? 1u : 0u,
            Reserved = 0u
        };
        MemoryMarshal.Write(_leadrPushBytes, in push);

        uint groups = (uint)((res + 7) / 8);
        long cl = rd.ComputeListBegin();
        rd.ComputeListBindComputePipeline(cl, _leadrPipeRid);
        rd.ComputeListBindUniformSet(cl, stage0Set, 0);
        rd.ComputeListSetPushConstant(cl, _leadrPushBytes, LeadrPushConstantBytes);
        rd.ComputeListDispatch(cl, groups, groups, 1);
        rd.ComputeListEnd();

        rd.FreeRid(stage0Set);
        rd.FreeRid(m1Mip0);
        rd.FreeRid(m2Mip0);

        DownsampleLeadrMipsOnRenderThread(rd, res, mipCount, m1Rid, m2Rid);
        if (m1TexRd is not null) m1TexRd.TextureRdRid = m1Rid;
        if (m2TexRd is not null) m2TexRd.TextureRdRid = m2Rid;
    }

    private void DownsampleLeadrMipsOnRenderThread(RenderingDevice rd, int baseRes, int mipCount, Rid m1Rid, Rid m2Rid)
    {
        if (mipCount <= 1)
        {
            return;
        }

        var m1Views = new Rid[mipCount];
        var m2Views = new Rid[mipCount];
        var sets = new Rid[mipCount - 1];
        for (int m = 0; m < mipCount; m++)
        {
            m1Views[m] = rd.TextureCreateSharedFromSlice(new RDTextureView(), m1Rid, 0, (uint)m, 1, RenderingDevice.TextureSliceType.Slice2D);
            m2Views[m] = rd.TextureCreateSharedFromSlice(new RDTextureView(), m2Rid, 0, (uint)m, 1, RenderingDevice.TextureSliceType.Slice2D);
        }

        Rid dummyDem = _sionDemRid.IsValid ? _sionDemRid : (_fallbackDem1x1Rid.IsValid ? _fallbackDem1x1Rid : _leadrDummyMaskRid);
        long cl = rd.ComputeListBegin();
        rd.ComputeListBindComputePipeline(cl, _leadrPipeRid);
        for (int m = 1; m < mipCount; m++)
        {
            int srcSize = Math.Max(1, baseRes >> (m - 1));
            int dstSize = Math.Max(1, baseRes >> m);
            sets[m - 1] = BuildLeadrUniformSet(rd, m1Views[m], m2Views[m], dummyDem, _leadrDummyMaskRid, m1Views[m - 1], m2Views[m - 1]);

            var push = new LeadrBakePush
            {
                DemInfo = Vector4.Zero,
                DstW = (uint)dstSize,
                DstH = (uint)dstSize,
                SrcW = (uint)srcSize,
                SrcH = (uint)srcSize,
                Stage = 1u,
                SubSamples = 1u,
                IsOuterAlps = 0u,
                Reserved = 0u
            };
            MemoryMarshal.Write(_leadrPushBytes, in push);

            uint groups = (uint)((dstSize + 7) / 8);
            rd.ComputeListBindUniformSet(cl, sets[m - 1], 0);
            rd.ComputeListSetPushConstant(cl, _leadrPushBytes, LeadrPushConstantBytes);
            rd.ComputeListDispatch(cl, groups, groups, 1);
            rd.ComputeListAddBarrier(cl);
        }
        rd.ComputeListEnd();

        for (int i = 0; i < sets.Length; i++)
        {
            if (sets[i].IsValid) rd.FreeRid(sets[i]);
        }
        for (int m = 0; m < mipCount; m++)
        {
            if (m1Views[m].IsValid) rd.FreeRid(m1Views[m]);
            if (m2Views[m].IsValid) rd.FreeRid(m2Views[m]);
        }
    }

    private bool EnsureComputePipelineOnRenderThread(RenderingDevice rd)
    {
        if (_rdInitialized)
        {
            return true;
        }
        if (_rdFailed)
        {
            return false;
        }

        string source = ComputeShaderLoader.LoadGlslSource("res://terrain_tile_bake.glsl");
        if (string.IsNullOrWhiteSpace(source))
        {
            GD.PrintErr("TerrainRenderer: missing compute shader res://terrain_tile_bake.glsl");
            _rdFailed = true;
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
            GD.PrintErr($"TerrainRenderer: SPIR-V compile error in terrain_tile_bake.glsl: {spirv.CompileErrorCompute}");
            _rdFailed = true;
            return false;
        }

        _bakeShaderRid = rd.ShaderCreateFromSpirV(spirv, "terrain_tile_bake");
        _bakePipeRid = rd.ComputePipelineCreate(_bakeShaderRid);
        if (!_bakeShaderRid.IsValid || !_bakePipeRid.IsValid)
        {
            GD.PrintErr("TerrainRenderer: failed to create compute pipeline");
            _rdFailed = true;
            return false;
        }

        _brushSsboRid = rd.StorageBufferCreate(MaxSsboBrushes * BrushStrideBytes, new byte[MaxSsboBrushes * BrushStrideBytes]);
        _demSamplerRid = rd.SamplerCreate(new RDSamplerState
        {
            MagFilter = RenderingDevice.SamplerFilter.Linear,
            MinFilter = RenderingDevice.SamplerFilter.Linear,
            RepeatU = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatW = RenderingDevice.SamplerRepeatMode.ClampToEdge
        });
        var zeroFmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = RenderingDevice.DataFormat.R16Unorm,
            Width = 1,
            Height = 1,
            Depth = 1,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit
        };
        _fallbackDem1x1Rid = rd.TextureCreate(zeroFmt, new RDTextureView(), new Godot.Collections.Array<byte[]> { new byte[] { 0, 0 } });
        _rdInitialized = true;
        return true;
    }

    private Rid BuildSlotUniformSet(RenderingDevice rd, LruSlot slot)
    {
        Rid demTexRid = _sionDemRid.IsValid ? _sionDemRid : _fallbackDem1x1Rid;
        var uniforms = new Godot.Collections.Array<RDUniform>
        {
            new RDUniform
            {
                UniformType = RenderingDevice.UniformType.Image,
                Binding = 0,
                _Ids = new Godot.Collections.Array<Rid> { slot.DeltaHeightRid }
            },
            new RDUniform
            {
                UniformType = RenderingDevice.UniformType.Image,
                Binding = 1,
                _Ids = new Godot.Collections.Array<Rid> { slot.DeltaAlbedoRid }
            },
            new RDUniform
            {
                UniformType = RenderingDevice.UniformType.StorageBuffer,
                Binding = 2,
                _Ids = new Godot.Collections.Array<Rid> { _brushSsboRid }
            },
            new RDUniform
            {
                UniformType = RenderingDevice.UniformType.SamplerWithTexture,
                Binding = 3,
                _Ids = new Godot.Collections.Array<Rid> { _demSamplerRid, demTexRid }
            }
        };
        return rd.UniformSetCreate(uniforms, _bakeShaderRid, 0);
    }

    private void EnsureSlotRdAllocatedOnRenderThread(RenderingDevice rd, LruSlot slot)
    {
        if (slot.IsRdAllocated)
        {
            return;
        }

        var hFmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = RenderingDevice.DataFormat.R16G16B16A16Sfloat,
            Width = DeltaTexSize,
            Height = DeltaTexSize,
            Depth = 1,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit |
                        RenderingDevice.TextureUsageBits.StorageBit |
                        RenderingDevice.TextureUsageBits.CanCopyFromBit
        };
        slot.DeltaHeightRid = rd.TextureCreate(hFmt, new RDTextureView());

        var aFmt = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Type2D,
            Format = RenderingDevice.DataFormat.R8G8B8A8Unorm,
            Width = DeltaTexSize,
            Height = DeltaTexSize,
            Depth = 1,
            Mipmaps = 1,
            ArrayLayers = 1,
            Samples = RenderingDevice.TextureSamples.Samples1,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.StorageBit
        };
        slot.DeltaAlbedoRid = rd.TextureCreate(aFmt, new RDTextureView());

        slot.UniformSetRid = BuildSlotUniformSet(rd, slot);
        slot.DeltaHeightTex.TextureRdRid = slot.DeltaHeightRid;
        slot.DeltaAlbedoTex.TextureRdRid = slot.DeltaAlbedoRid;
        slot.IsRdAllocated = true;
    }

    private void FlushPendingGpuBakesOnRenderThread()
    {
        PendingBakeJob[] jobs;
        lock (_jobLock)
        {
            if (_pendingJobs.Count == 0)
            {
                _hasQueuedRdFlush = false;
                return;
            }
            jobs = _pendingJobs.ToArray();
            _pendingJobs.Clear();
        }

        RenderingDevice? rd = RenderingServer.GetRenderingDevice();
        if (rd is null || !EnsureComputePipelineOnRenderThread(rd))
        {
            _hasQueuedRdFlush = false;
            return;
        }

        long t0 = RustToDust.Ymir.ArenaSession.PerfEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;

        int totalBrushes = 0;
        int flushCount = 0;
        var brushStarts = new uint[jobs.Length];
        var brushCounts = new uint[jobs.Length];
        for (int j = 0; j < jobs.Length; j++)
        {
            int count = jobs[j].Brushes.Length;
            if (totalBrushes + count > MaxSsboBrushes)
            {
                if (flushCount == 0)
                {
                    count = MaxSsboBrushes;
                }
                else
                {
                    break;
                }
            }
            brushStarts[j] = (uint)totalBrushes;
            brushCounts[j] = (uint)count;
            for (int b = 0; b < count; b++)
            {
                int byteOff = (totalBrushes + b) * BrushStrideBytes;
                MemoryMarshal.Write(_ssboStagingBytes.AsSpan(byteOff, BrushStrideBytes), in jobs[j].Brushes[b]);
            }
            totalBrushes += count;
            flushCount++;
        }

        bool hasDeferred = flushCount < jobs.Length;
        if (hasDeferred)
        {
            lock (_jobLock)
            {
                for (int j = flushCount; j < jobs.Length; j++)
                {
                    _pendingJobs.Insert(j - flushCount, jobs[j]);
                }
            }
        }

        if (totalBrushes > 0)
        {
            rd.BufferUpdate(_brushSsboRid, 0, (uint)(totalBrushes * BrushStrideBytes), _ssboStagingBytes);
        }

        for (int j = 0; j < flushCount; j++)
        {
            EnsureSlotRdAllocatedOnRenderThread(rd, _lruPool[jobs[j].SlotIndex]);
        }

        uint groups = (uint)((DeltaTexSize + 7) / 8);
        long cl = rd.ComputeListBegin();
        rd.ComputeListBindComputePipeline(cl, _bakePipeRid);
        for (int j = 0; j < flushCount; j++)
        {
            var job = jobs[j];
            var slot = _lruPool[job.SlotIndex];
            var push = new TileBakePush
            {
                TileOriginAndSpan = new Vector4(job.TileOriginX, job.TileOriginZ, job.TileSize, InnerTexelSpan),
                BaseColorAndGutter = job.IsSion
                    ? new Vector4(0f, 0f, 0f, GutterStartIndex)
                    : new Vector4(DesertAlbedoClear.R, DesertAlbedoClear.G, DesertAlbedoClear.B, GutterStartIndex),
                DemInfo = job.IsSion
                    ? new Vector4(_sionDemMinY, _sionDemScaleSpan, _mapSize, _sionDemGridRes)
                    : new Vector4(_desertSeedOffsetX, _desertSeedOffsetZ, _mapSize, 0f),
                BrushStart = brushStarts[j],
                BrushCount = brushCounts[j],
                TexSize = DeltaTexSize,
                IsSion = job.IsSion ? 1u : 0u
            };
            MemoryMarshal.Write(_pushBytes, in push);
            rd.ComputeListBindUniformSet(cl, slot.UniformSetRid, 0);
            rd.ComputeListSetPushConstant(cl, _pushBytes, PushConstantBytes);
            rd.ComputeListDispatch(cl, groups, groups, 1);
        }
        rd.ComputeListEnd();
        if (hasDeferred)
        {
            _hasQueuedRdFlush = true;
            RenderingServer.CallOnRenderThread(Callable.From(FlushPendingGpuBakesOnRenderThread));
        }
        else
        {
            _hasQueuedRdFlush = false;
        }

        if (t0 != 0)
        {
            PerfBakeTileMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        }
    }

    private void ReadbackTextureOnRenderThread()
    {
        RenderingDevice? rd = RenderingServer.GetRenderingDevice();
        if (rd is null || !_readbackTargetRid.IsValid)
        {
            _readbackResult = null;
            return;
        }
        _readbackResult = rd.TextureGetData(_readbackTargetRid, 0);
    }

    private void DisposeRdResourcesOnRenderThread()
    {
        RenderingDevice? rd = RenderingServer.GetRenderingDevice();
        if (rd is null)
        {
            return;
        }

        for (int i = 0; i < _lruPool.Length; i++)
        {
            var slot = _lruPool[i];
            if (slot is null || !slot.IsRdAllocated)
            {
                continue;
            }
            slot.DeltaHeightTex.TextureRdRid = new Rid();
            slot.DeltaAlbedoTex.TextureRdRid = new Rid();
            if (slot.UniformSetRid.IsValid) rd.FreeRid(slot.UniformSetRid);
            if (slot.DeltaHeightRid.IsValid) rd.FreeRid(slot.DeltaHeightRid);
            if (slot.DeltaAlbedoRid.IsValid) rd.FreeRid(slot.DeltaAlbedoRid);
            slot.UniformSetRid = new Rid();
            slot.DeltaHeightRid = new Rid();
            slot.DeltaAlbedoRid = new Rid();
            slot.IsRdAllocated = false;
        }

        if (_sionDemTexRd is not null)
        {
            _sionDemTexRd.TextureRdRid = new Rid();
        }
        if (_sionDemRid.IsValid)
        {
            rd.FreeRid(_sionDemRid);
            _sionDemRid = new Rid();
        }
        if (_sionOuterDemTexRd is not null)
        {
            _sionOuterDemTexRd.TextureRdRid = new Rid();
        }
        if (_sionOuterDemRid.IsValid)
        {
            rd.FreeRid(_sionOuterDemRid);
            _sionOuterDemRid = new Rid();
        }
        if (_fallbackDem1x1Rid.IsValid)
        {
            rd.FreeRid(_fallbackDem1x1Rid);
            _fallbackDem1x1Rid = new Rid();
        }
        if (_demSamplerRid.IsValid)
        {
            rd.FreeRid(_demSamplerRid);
            _demSamplerRid = new Rid();
        }
        if (_brushSsboRid.IsValid)
        {
            rd.FreeRid(_brushSsboRid);
            _brushSsboRid = new Rid();
        }
        if (_bakePipeRid.IsValid)
        {
            rd.FreeRid(_bakePipeRid);
            _bakePipeRid = new Rid();
        }
        if (_bakeShaderRid.IsValid)
        {
            rd.FreeRid(_bakeShaderRid);
            _bakeShaderRid = new Rid();
        }

        if (_sionLeadrM1TexRd is not null) _sionLeadrM1TexRd.TextureRdRid = new Rid();
        if (_sionLeadrM2TexRd is not null) _sionLeadrM2TexRd.TextureRdRid = new Rid();
        if (_sionLeadrM1Rid.IsValid) { rd.FreeRid(_sionLeadrM1Rid); _sionLeadrM1Rid = new Rid(); }
        if (_sionLeadrM2Rid.IsValid) { rd.FreeRid(_sionLeadrM2Rid); _sionLeadrM2Rid = new Rid(); }

        if (_outerLeadrM1TexRd is not null) _outerLeadrM1TexRd.TextureRdRid = new Rid();
        if (_outerLeadrM2TexRd is not null) _outerLeadrM2TexRd.TextureRdRid = new Rid();
        if (_outerLeadrM1Rid.IsValid) { rd.FreeRid(_outerLeadrM1Rid); _outerLeadrM1Rid = new Rid(); }
        if (_outerLeadrM2Rid.IsValid) { rd.FreeRid(_outerLeadrM2Rid); _outerLeadrM2Rid = new Rid(); }

        if (_desertLeadrM1TexRd is not null) _desertLeadrM1TexRd.TextureRdRid = new Rid();
        if (_desertLeadrM2TexRd is not null) _desertLeadrM2TexRd.TextureRdRid = new Rid();
        if (_desertLeadrM1Rid.IsValid) { rd.FreeRid(_desertLeadrM1Rid); _desertLeadrM1Rid = new Rid(); }
        if (_desertLeadrM2Rid.IsValid) { rd.FreeRid(_desertLeadrM2Rid); _desertLeadrM2Rid = new Rid(); }

        if (_leadrDummyMaskRid.IsValid) { rd.FreeRid(_leadrDummyMaskRid); _leadrDummyMaskRid = new Rid(); }
        if (_leadrDummyM2Rid.IsValid) { rd.FreeRid(_leadrDummyM2Rid); _leadrDummyM2Rid = new Rid(); }
        if (_leadrDummyM1Rid.IsValid) { rd.FreeRid(_leadrDummyM1Rid); _leadrDummyM1Rid = new Rid(); }
        if (_leadrSamplerRid.IsValid) { rd.FreeRid(_leadrSamplerRid); _leadrSamplerRid = new Rid(); }
        if (_leadrPipeRid.IsValid) { rd.FreeRid(_leadrPipeRid); _leadrPipeRid = new Rid(); }
        if (_leadrShaderRid.IsValid) { rd.FreeRid(_leadrShaderRid); _leadrShaderRid = new Rid(); }
        _leadrRdInitialized = false;
        _rdInitialized = false;
    }
}
