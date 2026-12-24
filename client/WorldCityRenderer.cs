using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Destructible 16x16 Sion city renderer backed by RCGA v1 structural tiles (&lt;= 620m),
/// per-tile <see cref="MultiMeshInstance3D"/> Brokkr architectural kit facades, and
/// merged single-surface LOD2 hulls (620..2200m), strictly <c>cull_back</c>.
/// Damaged zones receive procedural crack/soot overlays via a sparse 64x256 R8 mask
/// texture without rebuilding meshes; collapsed zones rebuild only the touched 192m tile.
/// </summary>
public partial class WorldCityRenderer : Node3D
{
    public const int MaxUploadsPerFrame = 4;
    public const double MaxUploadBudgetMs = 3.5;
    public const int MaxDestructionRebuildsPerFrame = 1;
    public const int MaxKitRebuildsPerFrame = 2;
    public const int MaxDamageMaterialUpdatesPerFrame = 2;
    private const float FrustumCullMinDistSq = 135f * 135f;
    private const float FrustumShadowMinDistSq = 64f * 64f;
    private const float FrustumRearConeCosSq = 0.22f * 0.22f;
    private const float Lod1HysteresisM = 16f;

    internal static int ComputeRcgaIndexStrideBytes(int vertexCount) => vertexCount <= 65536 ? 2 : 4;

    private sealed class CityTileEntry
    {
        public int Tx;
        public int Tz;
        public int TileIdx;
        public float CenterX;
        public float CenterZ;
        public Vector3 BoundsMin;
        public Vector3 BoundsMax;
        public string Lod2Path = string.Empty;
        public MeshInstance3D Instance = null!;
        public MeshInstance3D? PatchInstance;
        public Dictionary<int, MultiMeshInstance3D>? KitBySlot;
        public Dictionary<int, MultiMeshInstance3D>? DamagedKitBySlot;
        public Dictionary<string, MultiMeshInstance3D>? KitByOptionalKey;
        public Dictionary<string, MultiMeshInstance3D>? DamagedKitByOptionalKey;
        public List<MultiMeshInstance3D>? KitInstances;
        public StagedKitTile? LastStagedKit;
        public ulong[]? BrickmapDamagedMasksBySlot;
        public ArrayMesh? RcgaMesh;
        public ArrayMesh? PatchMesh;
        public ArrayMesh? Lod2Mesh;
        public int BuiltRenderVer = -1;
        public int SyncedDamageVer = -1;
        public int KitRenderVer = -1;
        public bool HasKitBuilt;
        public bool WasNearLod;
        public bool HasCollapsedZones;
        public bool AllCollapsed;
        public bool UsingNearMaterial;
        public Image? DamageImg;
        public ImageTexture? DamageTex;
        public ShaderMaterial? TileMaterial;
        public ShaderMaterial? KitDamageMaterial;
        public int IndexStrideBytes;
        public byte[]? BaseIndexBytes;
        public byte[]? LiveIndexBytes;
        public ulong[]? AppliedCollapsedMasks;
        public ulong[]? AppliedKitCollapsedMasks;
        public HashSet<ushort>? AppliedDecomposedBldgs;
        public StagedRcgaCollapsePatch? PendingCollapsePatch;
        public StagedKitTile? PendingDamagedKit;
    }

    private FortressBreachRenderer? _boundFortressBreach;
    private FortressBreachRenderer? _resolvedFortressBreach;

    public void BindFortressBreachRenderer(FortressBreachRenderer? breach)
    {
        _boundFortressBreach = breach;
        _resolvedFortressBreach = breach;
    }

    private FortressBreachRenderer? ResolveFortressBreachRenderer()
    {
        if (_boundFortressBreach is not null && IsInstanceValid(_boundFortressBreach))
        {
            return _boundFortressBreach;
        }
        if (_resolvedFortressBreach is not null && IsInstanceValid(_resolvedFortressBreach))
        {
            return _resolvedFortressBreach;
        }
        _resolvedFortressBreach = GetParent()?.GetNodeOrNull<FortressBreachRenderer>("FortressBreach");
        return _resolvedFortressBreach;
    }

    private bool CanCommitDecomposedTileMesh(
        SionCityCatalog catalog,
        CityTileEntry entry,
        SionCityDestructionState? destruction)
    {
        if (SynchronousStreaming || destruction is null || !destruction.HasDecomposedCellsInTile(entry.Tx, entry.Tz))
        {
            return true;
        }
        var breach = ResolveFortressBreachRenderer();
        return breach is null || breach.AreDecomposedBuildingsCommittedForTile(catalog, destruction, entry.Tx, entry.Tz);
    }

    private readonly List<CityTileEntry> _tiles = new(240);
    private readonly Dictionary<int, CityTileEntry> _tileByIdx = new(256);
    private readonly SionAsyncTileStageQueue _stageQueue = new();
    private readonly Godot.Collections.Array _reusableSurfaceArrays = CreateSurfaceArrayTemplate();
    private long _stagingGeneration = 1;
    private Shader? _shader;
    private Shader? _intactShader;
    private Shader? _kitShader;
    private Shader? _kitBrickmapShader;
    private ShaderMaterial? _kitIntactMaterial;
    private ShaderMaterial?[]? _brickmapSlotMaterials;
    private Dictionary<string, ShaderMaterial>? _brickmapOptionalMaterials;
    private SionKitAssets? _kitAssets;
    private readonly List<StagedKitInstance> _scratchIntactInstances = new(128);
    private readonly List<StagedKitInstance> _scratchDamagedInstances = new(32);
    private readonly ulong[] _scratchTileDamageMasks = new ulong[256];
    private ShaderMaterial? _damagePrewarmMat;
    private ArrayMesh? _damagePrewarmMesh;
    private MeshInstance3D? _damagePrewarmInstance;
    private int _damageWarmupFrames;
    private bool _hasPrewarmedDamageShader;

    private static Godot.Collections.Array CreateSurfaceArrayTemplate()
    {
        var arr = new Godot.Collections.Array();
        arr.Resize((int)Mesh.ArrayType.Max);
        return arr;
    }
    private ShaderMaterial? _intactMaterial;
    private ShaderMaterial? _lod2Material;
    private ImageTexture? _neutralDamageTex;
    private ImageTexture? _neutralDemTex;
    private ImageTexture? _neutralWhiteTex;
    private ImageTexture? _neutralNormalTex;
    private ImageTexture? _neutralOrmTex;
    private WallAssemblyAssets? _valereAssets;
    private BuildingPbrAssets? _buildingPbrAssets;
    private int _qualityTier = 1; // 0=Medium, 1=High (default GTX 1070), 2=Ultra
    private WorldLodBudget _lodBudget = GraphicsSettings.GetWorldLodBudget(TerrainQuality.High);
    private Texture? _demTex;
    private float _demMinY;
    private float _demScaleSpan;
    private float _demGridRes = 1f;
    private float _mapSize = 3072f;
    private string? _builtForDir;
    private SionCityCatalog? _boundCatalog;
    private SionCityDestructionState? _boundDestruction;
    private WallAssemblyRecipe? _valereRecipe;
    private Vector3 _lastCamPos;

    internal SionAsyncTileStageQueue StageQueue => _stageQueue;
    internal Vector3 LastCamPos => _lastCamPos;
    internal SionKitAssets? KitAssets => _kitAssets;
    public int MaterialContextVersion { get; private set; }

    public bool SynchronousStreaming { get; set; }
    public bool IsBuilt { get; private set; }
    public bool HasValereWallPbr => _valereAssets is not null;
    public bool HasBuildingPbr => _buildingPbrAssets is not null && !_buildingPbrAssets.IsFallback;
    public int BuildingTileCount => _tiles.Count;
    public int ActiveLod1TileCount { get; private set; }
    public int ActiveLod2TileCount { get; private set; }
    public int ActiveKitTileCount { get; private set; }
    public int CulledTileCount { get; private set; }
    public int TileRebuilds { get; private set; }
    public double LastRebuildMs { get; private set; }
    public int StagedUploadCount { get; private set; }
    public int LastFrameUploadCount { get; private set; }
    public double LastFrameUploadMs { get; private set; }
    public double MaxSingleUploadMs { get; private set; }
    public int LastFrameDestructionRebuilds { get; private set; }
    public int LastFrameKitRebuilds { get; private set; }
    public int LastFrameDamageMaterialUpdates { get; private set; }
    public int PendingStageCount => _stageQueue.PendingCount + _stageQueue.ReadyCount;
    public int KitResetCount { get; private set; }

    public bool HasTileVisibleGeometry(int tileIdx)
    {
        if (!Visible || !_tileByIdx.TryGetValue(tileIdx, out var t))
        {
            return false;
        }
        if (!t.Instance.Visible || t.Instance.Mesh is null || t.Instance.Mesh.GetSurfaceCount() == 0)
        {
            return false;
        }
        if (ReferenceEquals(t.Instance.Mesh, t.RcgaMesh) && _kitAssets is not null && !t.HasKitBuilt)
        {
            return false;
        }
        return true;
    }

    public bool IsBuildingCollapsedMaskHidden(int tileIdx, ushort buildingId, ulong requiredMask)
    {
        if (requiredMask == 0UL || !_tileByIdx.TryGetValue(tileIdx, out var t))
        {
            return false;
        }
        if (!Visible || !t.Instance.Visible)
        {
            return true;
        }
        if (_boundCatalog is null || buildingId >= _boundCatalog.Buildings.Count)
        {
            return false;
        }
        if (!_boundCatalog.TryGetTileGeometry(t.Tx, t.Tz, out var tile) || tile is null)
        {
            return false;
        }

        int slotIdx = -1;
        for (int i = 0; i < tile.Buildings.Length; i++)
        {
            if (tile.Buildings[i].BuildingId == buildingId)
            {
                slotIdx = i;
                break;
            }
        }
        if (slotIdx < 0)
        {
            return false;
        }

        if (t.AllCollapsed && !t.Instance.Visible)
        {
            return true;
        }
        if (t.RcgaMesh is null || !ReferenceEquals(t.Instance.Mesh, t.RcgaMesh))
        {
            return false;
        }
        if (t.AppliedCollapsedMasks is null ||
            (uint)slotIdx >= (uint)t.AppliedCollapsedMasks.Length ||
            (t.AppliedCollapsedMasks[slotIdx] & requiredMask) != requiredMask)
        {
            return false;
        }

        var bm = _boundCatalog.Buildings[buildingId];
        if (_kitAssets is not null && SionTileMeshStaging.IsBuildingKitEligible(in bm, out _))
        {
            if (t.HasKitBuilt && t.KitInstances is { Count: > 0 })
            {
                if (t.AppliedKitCollapsedMasks is null ||
                    (uint)slotIdx >= (uint)t.AppliedKitCollapsedMasks.Length ||
                    (t.AppliedKitCollapsedMasks[slotIdx] & requiredMask) != requiredMask)
                {
                    return false;
                }
            }
            else if (!t.HasKitBuilt && SionTileMeshStaging.GetKitCoveredZoneMask(_boundCatalog, buildingId) != 0UL)
            {
                return false;
            }
        }

        return true;
    }

    internal void PopulateFallingMaterialParams(ShaderMaterial mat, bool includeDamageNeutral)
    {
        EnsureSharedShaderResources();
        if (includeDamageNeutral)
        {
            mat.SetShaderParameter("damage_tex", _neutralDamageTex!);
            mat.SetShaderParameter("has_damage_tex", 0f);
        }
        mat.SetShaderParameter("is_lod2", false);
        ApplyDemParams(mat);
        ApplyValereWallParams(mat);
        ApplyBuildingPbrParams(mat);
        ApplyQualityParams(mat);
    }

    public override void _ExitTree()
    {
        _stageQueue.Dispose();
        base._ExitTree();
    }

    private float Lod1DistanceM => _lodBudget.CityLod1M;
    private float CullDistanceM => _lodBudget.CityCullM;
    private float ShadowDistanceM => _lodBudget.CityShadowM;
    private float Lod1PreloadDistanceM => Lod1DistanceM + 120f;
    private float Lod2PreloadDistanceM => CullDistanceM + 200f;

    public void ApplyGraphicsSettings(GraphicsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        int nextTier = Math.Clamp((int)settings.TerrainQuality, 0, 2);
        bool tierChanged = nextTier != _qualityTier;
        _qualityTier = nextTier;
        _lodBudget = GraphicsSettings.GetWorldLodBudget(settings.TerrainQuality);

        if (_intactMaterial is not null)
        {
            ApplyQualityParams(_intactMaterial);
        }
        if (_kitIntactMaterial is not null)
        {
            ApplyQualityParams(_kitIntactMaterial);
        }
        if (_lod2Material is not null)
        {
            ApplyQualityParams(_lod2Material);
        }
        if (_damagePrewarmMat is not null)
        {
            ApplyQualityParams(_damagePrewarmMat);
        }
        if (_brickmapSlotMaterials is not null)
        {
            for (int s = 0; s < _brickmapSlotMaterials.Length; s++)
            {
                if (_brickmapSlotMaterials[s] is { } bmMat)
                {
                    ApplyQualityParams(bmMat);
                }
            }
        }
        if (_brickmapOptionalMaterials is not null)
        {
            foreach (var kv in _brickmapOptionalMaterials)
            {
                ApplyQualityParams(kv.Value);
            }
        }
        if (tierChanged)
        {
            _stagingGeneration = _stageQueue.CancelAndBumpGeneration();
        }
        for (int i = 0; i < _tiles.Count; i++)
        {
            var t = _tiles[i];
            if (t.TileMaterial is { } mat)
            {
                ApplyQualityParams(mat);
            }
            if (t.KitDamageMaterial is { } kmat)
            {
                ApplyQualityParams(kmat);
            }
        }
        MaterialContextVersion++;
    }

    public void Sync(MatchState state, Vector3 camPos)
    {
        if (state.MapKind != ArenaMapKind.Sion || state.SionMap is null || state.SionMap.CityCatalog is null)
        {
            _damageWarmupFrames = 0;
            if (_damagePrewarmInstance is not null)
            {
                _damagePrewarmInstance.Visible = false;
            }
            Visible = false;
            return;
        }
        SyncInternal(state.SionMap, state.SionCity, state.Terrain, camPos);
    }

    public void SyncBackdrop(SionMapData sionMap, Vector3 camPos)
    {
        if (sionMap.CityCatalog is null)
        {
            Visible = false;
            return;
        }
        SyncInternal(sionMap, null, null, camPos);
    }

    public void FlushPendingTilesSync(MatchState state, Vector3 camPos)
    {
        if (state.MapKind != ArenaMapKind.Sion || state.SionMap is null || state.SionMap.CityCatalog is null)
        {
            _damageWarmupFrames = 0;
            if (_damagePrewarmInstance is not null)
            {
                _damagePrewarmInstance.Visible = false;
            }
            Visible = false;
            return;
        }
        FlushPendingTilesSync(state.SionMap, state.SionCity, state.Terrain, camPos);
    }

    public void FlushPendingTilesSync(SionMapData sionMap, SionCityDestructionState? destruction, TerrainField? terrain, Vector3 camPos)
    {
        if (sionMap.CityCatalog is null)
        {
            Visible = false;
            return;
        }
        bool prev = SynchronousStreaming;
        SynchronousStreaming = true;
        try
        {
            SyncInternal(sionMap, destruction, terrain, camPos);
        }
        finally
        {
            SynchronousStreaming = prev;
        }
    }

    public void SetDemContext(Texture? demTex, float demMinY, float demScaleSpan, float demGridRes, float mapSize)
    {
        bool changed = !ReferenceEquals(_demTex, demTex)
            || MathF.Abs(_demMinY - demMinY) > 1e-4f
            || MathF.Abs(_demScaleSpan - demScaleSpan) > 1e-4f
            || MathF.Abs(_demGridRes - demGridRes) > 1e-4f
            || MathF.Abs(_mapSize - mapSize) > 1e-4f;
        if (!changed)
        {
            return;
        }
        _demTex = demTex;
        _demMinY = demMinY;
        _demScaleSpan = demScaleSpan;
        _demGridRes = MathF.Max(1f, demGridRes);
        _mapSize = MathF.Max(1f, mapSize);
        if (_intactMaterial is not null)
        {
            ApplyDemParams(_intactMaterial);
        }
        if (_kitIntactMaterial is not null)
        {
            ApplyDemParams(_kitIntactMaterial);
        }
        if (_lod2Material is not null)
        {
            ApplyDemParams(_lod2Material);
        }
        if (_damagePrewarmMat is not null)
        {
            ApplyDemParams(_damagePrewarmMat);
        }
        if (_brickmapSlotMaterials is not null)
        {
            for (int s = 0; s < _brickmapSlotMaterials.Length; s++)
            {
                if (_brickmapSlotMaterials[s] is { } bmMat)
                {
                    ApplyDemParams(bmMat);
                }
            }
        }
        if (_brickmapOptionalMaterials is not null)
        {
            foreach (var kv in _brickmapOptionalMaterials)
            {
                ApplyDemParams(kv.Value);
            }
        }
        for (int i = 0; i < _tiles.Count; i++)
        {
            if (_tiles[i].TileMaterial is { } mat)
            {
                ApplyDemParams(mat);
            }
            if (_tiles[i].KitDamageMaterial is { } kmat)
            {
                ApplyDemParams(kmat);
            }
        }
        MaterialContextVersion++;
    }

    private void ApplyDemParams(ShaderMaterial mat)
    {
        bool hasDem = _demTex is not null && _demScaleSpan > 0.01f;
        mat.SetShaderParameter("base_dem_tex", hasDem ? _demTex! : _neutralDemTex!);
        mat.SetShaderParameter("has_dem_tex", hasDem ? 1f : 0f);
        mat.SetShaderParameter("dem_min_y", _demMinY);
        mat.SetShaderParameter("dem_scale_span", _demScaleSpan);
        mat.SetShaderParameter("dem_grid_res", _demGridRes);
        mat.SetShaderParameter("map_size", _mapSize);
    }

    private void EnsureSharedShaderResources()
    {
        if (_shader is not null)
        {
            return;
        }

        _shader = GD.Load<Shader>("res://sion_building.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://sion_building.gdshader");
        _intactShader = GD.Load<Shader>("res://sion_building_intact.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://sion_building_intact.gdshader");
        _kitShader = GD.Load<Shader>("res://sion_building_kit.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://sion_building_kit.gdshader");

        var neutralImg = Image.CreateEmpty(1, 1, false, Image.Format.Rg8);
        neutralImg.SetPixel(0, 0, new Color(0f, 0f, 0f, 1f));
        _neutralDamageTex = ImageTexture.CreateFromImage(neutralImg);

        var neutralDemImg = Image.CreateEmpty(1, 1, false, Image.Format.Rh);
        neutralDemImg.SetPixel(0, 0, new Color(0f, 0f, 0f, 1f));
        _neutralDemTex = ImageTexture.CreateFromImage(neutralDemImg);

        var neutralWhiteImg = Image.CreateEmpty(1, 1, false, Image.Format.Rgba8);
        neutralWhiteImg.SetPixel(0, 0, new Color(0.4f, 0.38f, 0.35f, 1f));
        _neutralWhiteTex = ImageTexture.CreateFromImage(neutralWhiteImg);

        var neutralNormImg = Image.CreateEmpty(1, 1, false, Image.Format.Rgba8);
        neutralNormImg.SetPixel(0, 0, new Color(0.5f, 0.5f, 1f, 1f));
        _neutralNormalTex = ImageTexture.CreateFromImage(neutralNormImg);

        var neutralOrmImg = Image.CreateEmpty(1, 1, false, Image.Format.Rgba8);
        neutralOrmImg.SetPixel(0, 0, new Color(1f, 0.86f, 0.02f, 1f));
        _neutralOrmTex = ImageTexture.CreateFromImage(neutralOrmImg);

        if (!WallAssemblyLibrary.TryLoadValere(out _valereAssets, out string? valereErr) &&
            !string.IsNullOrEmpty(valereErr))
        {
            GD.PushWarning($"WorldCityRenderer: Valere wall PBR unavailable ({valereErr}); using neutral fallback.");
        }

        _buildingPbrAssets = BuildingPbrLibrary.LoadOrFallback();
        _kitAssets = SionKitLibrary.LoadOrNull();

        _intactMaterial = new ShaderMaterial { Shader = _intactShader };
        _intactMaterial.SetShaderParameter("is_lod2", false);
        ApplyDemParams(_intactMaterial);
        ApplyValereWallParams(_intactMaterial);
        ApplyBuildingPbrParams(_intactMaterial);
        ApplyQualityParams(_intactMaterial);

        _kitIntactMaterial = new ShaderMaterial { Shader = _kitShader };
        _kitIntactMaterial.SetShaderParameter("damage_tex", _neutralDamageTex);
        _kitIntactMaterial.SetShaderParameter("has_damage_tex", 0f);
        _kitIntactMaterial.SetShaderParameter("is_lod2", false);
        ApplyDemParams(_kitIntactMaterial);
        ApplyValereWallParams(_kitIntactMaterial);
        ApplyBuildingPbrParams(_kitIntactMaterial);
        ApplyQualityParams(_kitIntactMaterial);

        _lod2Material = new ShaderMaterial { Shader = _intactShader };
        _lod2Material.SetShaderParameter("is_lod2", true);
        ApplyDemParams(_lod2Material);
        ApplyValereWallParams(_lod2Material);
        ApplyBuildingPbrParams(_lod2Material);
        ApplyQualityParams(_lod2Material);

        _damagePrewarmMat = new ShaderMaterial { Shader = _shader };
        _damagePrewarmMat.SetShaderParameter("damage_tex", _neutralDamageTex);
        _damagePrewarmMat.SetShaderParameter("has_damage_tex", 1f);
        _damagePrewarmMat.SetShaderParameter("is_lod2", false);
        ApplyDemParams(_damagePrewarmMat);
        ApplyValereWallParams(_damagePrewarmMat);
        ApplyBuildingPbrParams(_damagePrewarmMat);
        ApplyQualityParams(_damagePrewarmMat);

        if (_kitAssets is not null)
        {
            var ver = Engine.GetVersionInfo();
            int major = ver.TryGetValue("major", out var majVar) ? majVar.AsInt32() : 0;
            int minor = ver.TryGetValue("minor", out var minVar) ? minVar.AsInt32() : 0;
            if (major > 4 || (major == 4 && minor >= 9))
            {
                _kitBrickmapShader = GD.Load<Shader>("res://sion_building_kit_brickmap.gdshader")
                    ?? throw new InvalidOperationException("Failed to load res://sion_building_kit_brickmap.gdshader");
            }
            else
            {
                using var shaderFile = Godot.FileAccess.Open("res://sion_building_kit_brickmap.gdshader", Godot.FileAccess.ModeFlags.Read)
                    ?? throw new InvalidOperationException("Failed to open res://sion_building_kit_brickmap.gdshader");
                _kitBrickmapShader = new Shader
                {
                    Code = shaderFile.GetAsText().Replace(", depth_less", string.Empty)
                };
            }
            _brickmapSlotMaterials = new ShaderMaterial?[SionKitCatalog.TotalSlotCount];
            for (int slot = 0; slot < SionKitCatalog.TotalSlotCount; slot++)
            {
                if (_kitAssets.GetBrickmap(slot) is { } bm)
                {
                    _brickmapSlotMaterials[slot] = CreateBrickmapMaterial(bm);
                }
            }
            if (_kitAssets.OptionalBrickmaps is { Count: > 0 } optBms)
            {
                _brickmapOptionalMaterials = new Dictionary<string, ShaderMaterial>(optBms.Count, StringComparer.Ordinal);
                foreach (var kv in optBms)
                {
                    _brickmapOptionalMaterials[kv.Key] = CreateBrickmapMaterial(kv.Value);
                }
            }
        }

        _damagePrewarmMesh = new ArrayMesh();
        _reusableSurfaceArrays[(int)Mesh.ArrayType.Vertex] = new[]
        {
            new Vector3(0f, 0f, 0f),
            new Vector3(0.001f, 0f, 0f),
            new Vector3(0f, 0.001f, 0f),
        };
        _reusableSurfaceArrays[(int)Mesh.ArrayType.Normal] = new[] { Vector3.Up, Vector3.Up, Vector3.Up };
        _reusableSurfaceArrays[(int)Mesh.ArrayType.TexUV] = new[] { Vector2.Zero, new Vector2(0.001f, 0f), new Vector2(0f, 0.001f) };
        _reusableSurfaceArrays[(int)Mesh.ArrayType.Color] = new[]
        {
            new Color(0f, 0f, 0f, 0f),
            new Color(0f, 0f, 0f, 0f),
            new Color(0f, 0f, 0f, 0f),
        };
        _reusableSurfaceArrays[(int)Mesh.ArrayType.Index] = new[] { 0, 1, 2, 0, 2, 1 };
        _damagePrewarmMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, _reusableSurfaceArrays);
        for (int s = 0; s < _reusableSurfaceArrays.Count; s++)
        {
            _reusableSurfaceArrays[s] = default;
        }

        _damagePrewarmInstance = new MeshInstance3D
        {
            Name = "DamageShaderPrewarm",
            Mesh = _damagePrewarmMesh,
            MaterialOverride = _damagePrewarmMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.On,
            Visible = false,
        };
        AddChild(_damagePrewarmInstance);
        MaterialContextVersion++;
    }

    /// <summary>
    /// Pre-warms damaged <c>sion_building.gdshader</c> for 2 cold frames using a tiny
    /// 0.001-scale triangle so first combat building damage does not stall Vulkan PSO compilation.
    /// </summary>
    public void PrewarmDamageShader(Vector3 nearPos, Vector3 camForward)
    {
        if (_hasPrewarmedDamageShader)
        {
            return;
        }
        _hasPrewarmedDamageShader = true;
        EnsureSharedShaderResources();
        if (_damagePrewarmInstance is not null)
        {
            Vector3 fwd = camForward.LengthSquared() > 1e-4f ? camForward.Normalized() : Vector3.Forward;
            _damagePrewarmInstance.Position = nearPos + fwd * 4f + new Vector3(0f, 1.5f, 0f);
            _damagePrewarmInstance.Visible = true;
            _damageWarmupFrames = 2;
        }
    }

    private void ApplyValereWallParams(ShaderMaterial mat)
    {
        bool hasValere = _valereAssets is not null;
        mat.SetShaderParameter("valere_albedo_tex", hasValere ? _valereAssets!.AlbedoTex : _neutralWhiteTex!);
        mat.SetShaderParameter("valere_normal_tex", hasValere ? _valereAssets!.NormalTex : _neutralNormalTex!);
        mat.SetShaderParameter("valere_orm_tex", hasValere ? _valereAssets!.OrmTex : _neutralOrmTex!);
        mat.SetShaderParameter("valere_height_joint_tex", hasValere ? _valereAssets!.HeightJointTex : _neutralWhiteTex!);
        mat.SetShaderParameter("has_valere_tex", hasValere ? 1f : 0f);
    }

    private void ApplyBuildingPbrParams(ShaderMaterial mat)
    {
        if (_buildingPbrAssets is null)
        {
            mat.SetShaderParameter("has_pbr_array", 0f);
            return;
        }
        mat.SetShaderParameter("pbr_albedo_tex", _buildingPbrAssets.AlbedoArray);
        mat.SetShaderParameter("pbr_normal_tex", _buildingPbrAssets.NormalArray);
        mat.SetShaderParameter("pbr_ormh_tex", _buildingPbrAssets.OrmhArray);
        mat.SetShaderParameter("pbr_layer_means", _buildingPbrAssets.LayerMeanLinearRgb);
        mat.SetShaderParameter("pbr_layer_scales", _buildingPbrAssets.LayerWorldScales);
        mat.SetShaderParameter("has_pbr_array", 1f);
    }

    private ShaderMaterial CreateBrickmapMaterial(SionKitBrickmapAsset bm)
    {
        var mat = new ShaderMaterial { Shader = _kitBrickmapShader };
        mat.SetShaderParameter("coarse_grid_tex", bm.CoarseGridTex);
        mat.SetShaderParameter("brick_pool_tex", bm.BrickPoolTex);
        mat.SetShaderParameter("brick_bounds_min", bm.BoundsMin);
        mat.SetShaderParameter("brick_bounds_max", bm.BoundsMax);
        mat.SetShaderParameter("coarse_dims", bm.CoarseDims);
        mat.SetShaderParameter("voxel_size", bm.VoxelSize);
        mat.SetShaderParameter("is_lod2", false);
        ApplyDemParams(mat);
        ApplyValereWallParams(mat);
        ApplyBuildingPbrParams(mat);
        ApplyQualityParams(mat);
        return mat;
    }

    private void ApplyQualityParams(ShaderMaterial mat)
    {
        mat.SetShaderParameter("building_quality_tier", (float)_qualityTier);
    }

    private void SyncInternal(SionMapData sionMap, SionCityDestructionState? destruction, TerrainField? terrain, Vector3 camPos)
    {
        EnsureSharedShaderResources();
        Visible = true;
        if (_damageWarmupFrames > 0)
        {
            _damageWarmupFrames--;
        }
        else if (_damagePrewarmInstance is not null && _damagePrewarmInstance.Visible)
        {
            _damagePrewarmInstance.Visible = false;
        }

        bool builtEntriesNow = false;
        if (!IsBuilt || !string.Equals(_builtForDir, sionMap.DirectoryPath, StringComparison.OrdinalIgnoreCase))
        {
            BuildTileEntries(sionMap);
            builtEntriesNow = true;
        }

        if (!ReferenceEquals(_boundDestruction, destruction))
        {
            _boundDestruction = destruction;
            bool anyTileInvalidated = builtEntriesNow;
            for (int i = 0; i < _tiles.Count; i++)
            {
                var t = _tiles[i];
                int curVer = destruction is not null ? destruction.TileRenderVersions[t.TileIdx] : 0;
                if (t.HasCollapsedZones || t.AllCollapsed || curVer != 0 || (t.BuiltRenderVer >= 0 && t.BuiltRenderVer != curVer))
                {
                    t.BuiltRenderVer = -1;
                    t.HasCollapsedZones = false;
                    t.AllCollapsed = false;
                    anyTileInvalidated = true;
                }
                if (t.HasKitBuilt && t.KitRenderVer == 0 && curVer == 0)
                {
                    // Pristine == pristine: keep built LOD1 brickmap/kit geometry intact.
                }
                else
                {
                    if (t.HasKitBuilt || t.KitRenderVer > 0 || curVer != 0)
                    {
                        anyTileInvalidated = true;
                        KitResetCount++;
                    }
                    t.HasKitBuilt = false;
                    t.KitRenderVer = -1;
                }
                t.SyncedDamageVer = -1;
                t.PendingCollapsePatch = null;
                t.PendingDamagedKit = null;
                t.UsingNearMaterial = false;
                t.Instance.MaterialOverride = _intactMaterial;
                if (t.PatchInstance is not null)
                {
                    t.PatchInstance.MaterialOverride = _intactMaterial;
                }
                SetTileKitMaterial(t, _kitIntactMaterial);
            }
            if (anyTileInvalidated)
            {
                _stagingGeneration = _stageQueue.CancelAndBumpGeneration();
            }
        }

        float lod1Dist = Lod1DistanceM;
        float lod1ExitDist = lod1Dist + Lod1HysteresisM;
        float cullDist = CullDistanceM;
        float shadowDist = ShadowDistanceM;
        float lod1Sq = lod1Dist * lod1Dist;
        float lod1ExitSq = lod1ExitDist * lod1ExitDist;
        float cullSq = cullDist * cullDist;
        float shadowSq = shadowDist * shadowDist;
        float lod1PreloadSq = Lod1PreloadDistanceM * Lod1PreloadDistanceM;
        float lod2PreloadSq = Lod2PreloadDistanceM * Lod2PreloadDistanceM;

        var catalog = sionMap.CityCatalog!;
        _boundCatalog = catalog;
        _lastCamPos = camPos;
        _stageQueue.NotifyCameraPosition(
            camPos.X,
            camPos.Z,
            (tx, tz, _) => _tileByIdx.TryGetValue(tz * SionCityCatalog.TileGrid + tx, out var te)
                ? DistanceSqXzToAabb(camPos.X, camPos.Z, te.BoundsMin, te.BoundsMax)
                : float.PositiveInfinity);
        int kitRebuildsThisFrame = 0;
        int destructionRebuildsThisFrame = 0;
        FlushPendingAtomicTileSwaps(catalog, destruction, ref kitRebuildsThisFrame, ref destructionRebuildsThisFrame);
        int maxUploads = SynchronousStreaming ? int.MaxValue : MaxUploadsPerFrame;
        double uploadBudgetMs = SynchronousStreaming ? 0.0 : MaxUploadBudgetMs;
        int uploadedThisFrame = _stageQueue.DrainBudgetedClosest(
            maxUploads,
            uploadBudgetMs,
            res =>
            {
                if (_tileByIdx.TryGetValue(res.TileIdx, out var te))
                {
                    return DistanceSqXzToAabb(camPos.X, camPos.Z, te.BoundsMin, te.BoundsMax);
                }
                return float.PositiveInfinity;
            },
            res =>
            {
                bool uploaded = CommitStagedResult(res, catalog, destruction, out bool rebuiltKit, out bool rebuiltDestruction);
                if (rebuiltKit)
                {
                    kitRebuildsThisFrame++;
                }
                if (rebuiltDestruction)
                {
                    destructionRebuildsThisFrame++;
                }
                return uploaded;
            },
            out double uploadMs,
            out double maxSingleMs,
            canCommit: res =>
            {
                if (res.Kind is not (SionTileStageKind.Lod2Glb or SionTileStageKind.Lod1Rcga or SionTileStageKind.IntactKit or SionTileStageKind.DamagedKit or SionTileStageKind.RcgaCollapsePatch))
                {
                    return false;
                }
                if (SynchronousStreaming)
                {
                    return true;
                }
                if (res.Kind is SionTileStageKind.IntactKit or SionTileStageKind.DamagedKit)
                {
                    if (kitRebuildsThisFrame < MaxKitRebuildsPerFrame)
                    {
                        return true;
                    }
                    int curTileRenderVer = destruction is not null && (uint)res.TileIdx < (uint)destruction.TileRenderVersions.Length
                        ? destruction.TileRenderVersions[res.TileIdx]
                        : 0;
                    return res.RenderVer != curTileRenderVer;
                }
                if (res.Kind == SionTileStageKind.RcgaCollapsePatch)
                {
                    if (destructionRebuildsThisFrame < MaxDestructionRebuildsPerFrame)
                    {
                        return true;
                    }
                    int curTileRenderVer = destruction is not null && (uint)res.TileIdx < (uint)destruction.TileRenderVersions.Length
                        ? destruction.TileRenderVersions[res.TileIdx]
                        : 0;
                    return res.RenderVer != curTileRenderVer;
                }
                return true;
            });
        LastFrameUploadCount = uploadedThisFrame;
        LastFrameUploadMs = uploadMs;
        StagedUploadCount += uploadedThisFrame;
        if (maxSingleMs > MaxSingleUploadMs)
        {
            MaxSingleUploadMs = maxSingleMs;
        }

        Vector2 camFwdXz = new(0f, 1f);
        bool useCamCone = false;
        var cam = GetViewport()?.GetCamera3D();
        if (cam is not null)
        {
            Vector3 fwd = -cam.GlobalTransform.Basis.Z;
            // Derive pitch guard from active camera vertical FOV so high-FOV drop-pod freefall
            // (e.g. 82 deg FOV at -58 deg pitch) never rear-culls tiles visible at the bottom edge.
            float maxConeSin = MathF.Max(0.45f, MathF.Cos(cam.Fov * (MathF.PI / 360f)) - 0.08f);
            if (MathF.Abs(fwd.Y) <= maxConeSin)
            {
                float lenSq = fwd.X * fwd.X + fwd.Z * fwd.Z;
                if (lenSq > 1e-4f)
                {
                    float inv = 1f / MathF.Sqrt(lenSq);
                    camFwdXz = new Vector2(fwd.X * inv, fwd.Z * inv);
                    useCamCone = true;
                }
            }
        }

        int lod1Count = 0;
        int lod2Count = 0;
        int kitCount = 0;
        int culledCount = 0;
        int damageMaterialUpdatesThisFrame = 0;

        // In live (non-synchronous) mode, pre-select up to MaxDamageMaterialUpdatesPerFrame (2)
        // nearest dirty LOD1 tiles so multi-tile splash hits spread damage texture & kit mask uploads across frames.
        int allowedDmgTile0 = -1;
        int allowedDmgTile1 = -1;
        if (!SynchronousStreaming && destruction is not null)
        {
            float bestDmgD2_0 = float.PositiveInfinity;
            float bestDmgD2_1 = float.PositiveInfinity;

            for (int i = 0; i < _tiles.Count; i++)
            {
                var t = _tiles[i];
                if (t.RcgaMesh is null ||
                    t.AllCollapsed ||
                    t.RcgaMesh.GetSurfaceCount() == 0 ||
                    (_kitAssets is not null && !t.HasKitBuilt))
                {
                    continue;
                }
                float d2 = DistanceSqXzToAabb(camPos.X, camPos.Z, t.BoundsMin, t.BoundsMax);
                if (d2 > cullSq)
                {
                    continue;
                }
                int curDamageVer = destruction.TileDamageVersions[t.TileIdx];
                if (curDamageVer != t.SyncedDamageVer || !t.UsingNearMaterial)
                {
                    if (d2 < bestDmgD2_0 || (d2 == bestDmgD2_0 && (allowedDmgTile0 < 0 || t.TileIdx < allowedDmgTile0)))
                    {
                        bestDmgD2_1 = bestDmgD2_0;
                        allowedDmgTile1 = allowedDmgTile0;
                        bestDmgD2_0 = d2;
                        allowedDmgTile0 = t.TileIdx;
                    }
                    else if (d2 < bestDmgD2_1 || (d2 == bestDmgD2_1 && (allowedDmgTile1 < 0 || t.TileIdx < allowedDmgTile1)))
                    {
                        bestDmgD2_1 = d2;
                        allowedDmgTile1 = t.TileIdx;
                    }
                }
            }
        }

        for (int i = 0; i < _tiles.Count; i++)
        {
            var t = _tiles[i];
            float d2 = DistanceSqXzToAabb(camPos.X, camPos.Z, t.BoundsMin, t.BoundsMax);
            int curRenderVer = destruction is not null ? destruction.TileRenderVersions[t.TileIdx] : 0;

            if (!SynchronousStreaming)
            {
                if (d2 <= lod2PreloadSq && t.Lod2Mesh is null)
                {
                    _stageQueue.EnqueueLod2(t.Tx, t.Tz, t.TileIdx, d2, t.Lod2Path);
                }
                if (d2 <= lod1PreloadSq && t.RcgaMesh is null)
                {
                    _stageQueue.EnqueueRcga(catalog, t.Tx, t.Tz, t.TileIdx, d2);
                }
                if (_kitAssets is not null && d2 <= lod1PreloadSq && !t.HasKitBuilt)
                {
                    if (curRenderVer == 0)
                    {
                        _stageQueue.EnqueueIntactKit(catalog, t.Tx, t.Tz, t.TileIdx, d2);
                    }
                    else if (_stageQueue.CanEnqueueDamagedKit(t.TileIdx, curRenderVer))
                    {
                        var snapshot = SionTileKitSnapshot.Capture(catalog, t.Tx, t.Tz, destruction);
                        _stageQueue.EnqueueDamagedKit(
                            catalog, terrain, snapshot, t.Tx, t.Tz, t.TileIdx, d2, curRenderVer);
                    }
                }
            }

            bool rearShadowCulled = false;
            bool rearCulled = false;
            if (useCamCone && d2 > FrustumShadowMinDistSq)
            {
                float rdx = t.CenterX - camPos.X;
                float rdz = t.CenterZ - camPos.Z;
                float cDistSq = rdx * rdx + rdz * rdz;
                float dot = rdx * camFwdXz.X + rdz * camFwdXz.Y;
                if (dot < 0f && dot * dot > cDistSq * FrustumRearConeCosSq)
                {
                    rearShadowCulled = true;
                    if (d2 > FrustumCullMinDistSq)
                    {
                        rearCulled = true;
                    }
                }
            }
            if (d2 > cullSq || (rearCulled && (destruction is null || t.BuiltRenderVer == curRenderVer)))
            {
                if (t.Instance.Visible)
                {
                    t.Instance.Visible = false;
                }
                if (t.PatchInstance is not null && t.PatchInstance.Visible)
                {
                    t.PatchInstance.Visible = false;
                }
                SetTileKitVisibility(t, false);
                culledCount++;
                continue;
            }

            int curDamageVer = destruction is not null ? destruction.TileDamageVersions[t.TileIdx] : 0;

            bool tileHasCollapse = destruction is not null &&
                (destruction.HasCollapsedBuildingsInTile(t.Tx, t.Tz) || destruction.HasDecomposedCellsInTile(t.Tx, t.Tz));
            bool needsRcgaRebuild = t.RcgaMesh is not null && t.BuiltRenderVer != curRenderVer;
            float effLod1Sq = t.WasNearLod ? lod1ExitSq : lod1Sq;
            bool nearLod = d2 <= effLod1Sq || t.HasCollapsedZones || tileHasCollapse || needsRcgaRebuild;
            t.WasNearLod = nearLod;

            if (nearLod)
            {
                if (t.RcgaMesh is null)
                {
                    if (SynchronousStreaming)
                    {
                        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                        var stagedRcga = SionTileMeshStaging.BuildRcgaTile(catalog, t.Tx, t.Tz);
                        t.RcgaMesh = UploadStagedRcgaTile(catalog, t, stagedRcga, destruction, out bool hasCollapsed, out bool allCollapsed, out _);
                        t.HasCollapsedZones = hasCollapsed;
                        t.AllCollapsed = allCollapsed;
                        t.BuiltRenderVer = curRenderVer;
                        if (curRenderVer > 0)
                        {
                            TileRebuilds++;
                            LastRebuildMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                        }
                    }
                    else
                    {
                        _stageQueue.EnqueueRcga(catalog, t.Tx, t.Tz, t.TileIdx, d2 * 0.25f);
                        if (_kitAssets is not null && !t.HasKitBuilt)
                        {
                            if (curRenderVer == 0)
                            {
                                _stageQueue.EnqueueIntactKit(catalog, t.Tx, t.Tz, t.TileIdx, d2 * 0.25f);
                            }
                            else if (_stageQueue.CanEnqueueDamagedKit(t.TileIdx, curRenderVer))
                            {
                                var snapshot = SionTileKitSnapshot.Capture(catalog, t.Tx, t.Tz, destruction);
                                _stageQueue.EnqueueDamagedKit(
                                    catalog, terrain, snapshot, t.Tx, t.Tz, t.TileIdx, d2 * 0.25f, curRenderVer);
                            }
                        }
                        ShowLod2StandInOrHide(t, d2, shadowSq, rearShadowCulled, ref lod2Count, ref culledCount);
                        continue;
                    }
                }
                else if (t.BuiltRenderVer != curRenderVer &&
                         (t.PendingCollapsePatch is null || t.PendingCollapsePatch.RenderVer != curRenderVer))
                {
                    if (SynchronousStreaming)
                    {
                        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                        UpdateRcgaTileCollapseIndices(catalog, t, destruction, curRenderVer, out bool hasCollapsed, out bool allCollapsed);
                        t.HasCollapsedZones = hasCollapsed;
                        t.AllCollapsed = allCollapsed;
                        t.BuiltRenderVer = curRenderVer;
                        TileRebuilds++;
                        destructionRebuildsThisFrame++;
                        LastRebuildMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    }
                    else if (_stageQueue.CanEnqueue(SionTileStageKind.RcgaCollapsePatch, t.TileIdx, curRenderVer))
                    {
                        var snap = CaptureRcgaCollapsePatchSnapshot(catalog, t, destruction, curRenderVer);
                        if (snap is not null)
                        {
                            _stageQueue.EnqueueRcgaCollapsePatch(
                                t.Tx,
                                t.Tz,
                                t.TileIdx,
                                d2 * 0.25f,
                                curRenderVer,
                                () => BuildStagedRcgaCollapsePatch(catalog, snap));
                        }
                    }
                }

                if (t.RcgaMesh.GetSurfaceCount() == 0 || t.AllCollapsed)
                {
                    t.Instance.Visible = false;
                    if (t.PatchInstance is not null && t.PatchInstance.Visible)
                    {
                        t.PatchInstance.Visible = false;
                    }
                    ClearTileKitInstances(t);
                    t.HasKitBuilt = true;
                    t.KitRenderVer = curRenderVer;
                    continue;
                }

                // Atomic LOD1 transition: never expose masked RcgaMesh shells before initial Brokkr kit is ready.
                if (_kitAssets is not null && !t.HasKitBuilt)
                {
                    if (SynchronousStreaming)
                    {
                        var stagedKit = SionTileMeshStaging.BuildKitTile(
                            catalog, t.Tx, t.Tz, destruction, terrain, renderVer: curRenderVer);
                        UploadStagedKitTile(t, stagedKit);
                        t.HasKitBuilt = true;
                        t.KitRenderVer = curRenderVer;
                        kitRebuildsThisFrame++;
                    }
                    else
                    {
                        if (curRenderVer == 0)
                        {
                            _stageQueue.EnqueueIntactKit(catalog, t.Tx, t.Tz, t.TileIdx, d2 * 0.5f);
                        }
                        else if (_stageQueue.CanEnqueueDamagedKit(t.TileIdx, curRenderVer))
                        {
                            var snapshot = SionTileKitSnapshot.Capture(catalog, t.Tx, t.Tz, destruction);
                            _stageQueue.EnqueueDamagedKit(
                                catalog, terrain, snapshot, t.Tx, t.Tz, t.TileIdx, d2 * 0.5f, curRenderVer);
                        }
                        ShowLod2StandInOrHide(t, d2, shadowSq, rearShadowCulled, ref lod2Count, ref culledCount);
                        continue;
                    }
                }

                if (!ReferenceEquals(t.Instance.Mesh, t.RcgaMesh))
                {
                    t.Instance.Mesh = t.RcgaMesh;
                }
                lod1Count++;

                if (destruction is not null && (curDamageVer != t.SyncedDamageVer || !t.UsingNearMaterial))
                {
                    if (SynchronousStreaming ||
                        (damageMaterialUpdatesThisFrame < MaxDamageMaterialUpdatesPerFrame &&
                         (t.TileIdx == allowedDmgTile0 || t.TileIdx == allowedDmgTile1)))
                    {
                        UpdateTileDamageMaterial(catalog, t, destruction);
                        t.SyncedDamageVer = curDamageVer;
                        t.UsingNearMaterial = true;
                        damageMaterialUpdatesThisFrame++;
                    }
                }
                else if (destruction is null && !ReferenceEquals(t.Instance.MaterialOverride, _intactMaterial))
                {
                    t.Instance.MaterialOverride = _intactMaterial;
                    t.UsingNearMaterial = false;
                    SetTileKitMaterial(t, _kitIntactMaterial);
                }

                if (t.PatchInstance is not null)
                {
                    bool showPatch = t.PatchMesh is not null && t.PatchMesh.GetSurfaceCount() > 0;
                    if (t.PatchInstance.Visible != showPatch)
                    {
                        t.PatchInstance.Visible = showPatch;
                    }
                    if (showPatch && !ReferenceEquals(t.PatchInstance.MaterialOverride, t.Instance.MaterialOverride))
                    {
                        t.PatchInstance.MaterialOverride = t.Instance.MaterialOverride;
                    }
                }

                if (_kitAssets is not null && !rearCulled)
                {
                    if (t.PendingDamagedKit is { } pendingKit && pendingKit.RenderVer == curRenderVer)
                    {
                        // Keep intact/previous kit mesh visible until atomic breach swap commits.
                    }
                    else if (!t.HasKitBuilt || t.KitRenderVer != curRenderVer)
                    {
                        if (SynchronousStreaming)
                        {
                            var stagedKit = SionTileMeshStaging.BuildKitTile(
                                catalog, t.Tx, t.Tz, destruction, terrain, renderVer: curRenderVer);
                            UploadStagedKitTile(t, stagedKit);
                            t.HasKitBuilt = true;
                            t.KitRenderVer = curRenderVer;
                            kitRebuildsThisFrame++;
                        }
                        else if (curRenderVer == 0)
                        {
                            _stageQueue.EnqueueIntactKit(catalog, t.Tx, t.Tz, t.TileIdx, d2 * 0.5f);
                        }
                        else if (_stageQueue.CanEnqueueDamagedKit(t.TileIdx, curRenderVer))
                        {
                            var snapshot = SionTileKitSnapshot.Capture(catalog, t.Tx, t.Tz, destruction);
                            _stageQueue.EnqueueDamagedKit(
                                catalog, terrain, snapshot, t.Tx, t.Tz, t.TileIdx, d2 * 0.5f, curRenderVer);
                        }
                    }

                    bool showKit = t.HasKitBuilt && t.KitInstances is { Count: > 0 };
                    SetTileKitVisibility(t, showKit);
                    if (showKit)
                    {
                        ShaderMaterial? desiredKitMat = (t.UsingNearMaterial && t.KitDamageMaterial is not null)
                            ? t.KitDamageMaterial
                            : _kitIntactMaterial;
                        SetTileKitMaterial(t, desiredKitMat);
                        kitCount++;
                    }
                }
                else
                {
                    SetTileKitVisibility(t, false);
                }
            }
            else
            {
                if (t.PatchInstance is not null && t.PatchInstance.Visible)
                {
                    t.PatchInstance.Visible = false;
                }
                SetTileKitVisibility(t, false);
                if (t.Lod2Mesh is null)
                {
                    if (SynchronousStreaming)
                    {
                        var stagedLod2 = SionLod2GlbDecoder.DecodeFile(t.Lod2Path);
                        t.Lod2Mesh = UploadStagedLod2Mesh(stagedLod2);
                    }
                    else
                    {
                        _stageQueue.EnqueueLod2(t.Tx, t.Tz, t.TileIdx, d2 * 0.25f, t.Lod2Path);
                        if (t.Instance.Visible)
                        {
                            t.Instance.Visible = false;
                        }
                        culledCount++;
                        continue;
                    }
                }
                if (t.Lod2Mesh.GetSurfaceCount() == 0)
                {
                    t.Instance.Visible = false;
                    culledCount++;
                    continue;
                }
                if (!ReferenceEquals(t.Instance.Mesh, t.Lod2Mesh))
                {
                    t.Instance.Mesh = t.Lod2Mesh;
                }
                if (t.UsingNearMaterial || !ReferenceEquals(t.Instance.MaterialOverride, _lod2Material))
                {
                    t.Instance.MaterialOverride = _lod2Material;
                    t.UsingNearMaterial = false;
                }
                lod2Count++;
            }

            if (!t.Instance.Visible)
            {
                t.Instance.Visible = true;
            }

            var desiredShadow = (d2 <= shadowSq && !rearShadowCulled)
                ? GeometryInstance3D.ShadowCastingSetting.On
                : GeometryInstance3D.ShadowCastingSetting.Off;
            if (t.Instance.CastShadow != desiredShadow)
            {
                t.Instance.CastShadow = desiredShadow;
            }
            if (t.PatchInstance is not null && t.PatchInstance.CastShadow != desiredShadow)
            {
                t.PatchInstance.CastShadow = desiredShadow;
            }
            var desiredKitShadow = (desiredShadow == GeometryInstance3D.ShadowCastingSetting.On && _lodBudget.CityArticulationShadow)
                ? GeometryInstance3D.ShadowCastingSetting.On
                : GeometryInstance3D.ShadowCastingSetting.Off;
            SetTileKitShadow(t, desiredKitShadow);
        }

        ActiveLod1TileCount = lod1Count;
        ActiveLod2TileCount = lod2Count;
        ActiveKitTileCount = kitCount;
        CulledTileCount = culledCount;
        LastFrameDestructionRebuilds = destructionRebuildsThisFrame;
        LastFrameKitRebuilds = kitRebuildsThisFrame;
        LastFrameDamageMaterialUpdates = damageMaterialUpdatesThisFrame;
    }

    private void ShowLod2StandInOrHide(
        CityTileEntry t,
        float d2,
        float shadowSq,
        bool rearShadowCulled,
        ref int lod2Count,
        ref int culledCount)
    {
        if (t.PatchInstance is not null && t.PatchInstance.Visible)
        {
            t.PatchInstance.Visible = false;
        }
        SetTileKitVisibility(t, false);
        if (t.Lod2Mesh is not null && t.Lod2Mesh.GetSurfaceCount() > 0)
        {
            if (!ReferenceEquals(t.Instance.Mesh, t.Lod2Mesh))
            {
                t.Instance.Mesh = t.Lod2Mesh;
            }
            if (t.UsingNearMaterial || !ReferenceEquals(t.Instance.MaterialOverride, _lod2Material))
            {
                t.Instance.MaterialOverride = _lod2Material;
                t.UsingNearMaterial = false;
            }
            if (!t.Instance.Visible)
            {
                t.Instance.Visible = true;
            }
            var lod2StandInShadow = (d2 <= shadowSq && !rearShadowCulled)
                ? GeometryInstance3D.ShadowCastingSetting.On
                : GeometryInstance3D.ShadowCastingSetting.Off;
            if (t.Instance.CastShadow != lod2StandInShadow)
            {
                t.Instance.CastShadow = lod2StandInShadow;
            }
            lod2Count++;
            return;
        }

        if (t.Lod2Mesh is null)
        {
            _stageQueue.EnqueueLod2(t.Tx, t.Tz, t.TileIdx, d2 * 0.5f, t.Lod2Path);
        }
        if (t.Instance.Visible)
        {
            t.Instance.Visible = false;
        }
        culledCount++;
    }

    private void BuildTileEntries(SionMapData sionMap)
    {
        ClearBuilt();
        _builtForDir = sionMap.DirectoryPath;
        var catalog = sionMap.CityCatalog!;
        var cgaTiles = sionMap.Metadata.CgaTiles;

        if (cgaTiles is { Count: > 0 })
        {
            for (int i = 0; i < cgaTiles.Count; i++)
            {
                var ct = cgaTiles[i];
                if (ct.BuildingCount <= 0)
                {
                    continue;
                }
                AddTileEntry(
                    ct.Tx,
                    ct.Tz,
                    ct.Center.X,
                    ct.Center.Z,
                    new Vector3(ct.BoundsMin.X, ct.BoundsMin.Y, ct.BoundsMin.Z),
                    new Vector3(ct.BoundsMax.X, ct.BoundsMax.Y, ct.BoundsMax.Z),
                    Path.Combine(sionMap.DirectoryPath, ct.Lod2RelativePath.Replace('/', Path.DirectorySeparatorChar)));
            }
        }
        else
        {
            const float half = SionCityCatalog.TileGrid * SionCityCatalog.TileSizeMeters * 0.5f;
            for (int tz = 0; tz < SionCityCatalog.TileGrid; tz++)
            {
                for (int tx = 0; tx < SionCityCatalog.TileGrid; tx++)
                {
                    var ids = catalog.GetBuildingIdsForTile(tx, tz);
                    if (ids.Count == 0)
                    {
                        continue;
                    }
                    Vector3 bmin = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
                    Vector3 bmax = new(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
                    for (int k = 0; k < ids.Count; k++)
                    {
                        var bm = catalog.Buildings[ids[k]];
                        bmin = new Vector3(MathF.Min(bmin.X, bm.BoundsMin.X), MathF.Min(bmin.Y, bm.BoundsMin.Y), MathF.Min(bmin.Z, bm.BoundsMin.Z));
                        bmax = new Vector3(MathF.Max(bmax.X, bm.BoundsMax.X), MathF.Max(bmax.Y, bm.BoundsMax.Y), MathF.Max(bmax.Z, bm.BoundsMax.Z));
                    }
                    float cx = -half + (tx + 0.5f) * SionCityCatalog.TileSizeMeters;
                    float cz = -half + (tz + 0.5f) * SionCityCatalog.TileSizeMeters;
                    AddTileEntry(
                        tx,
                        tz,
                        cx,
                        cz,
                        bmin,
                        bmax,
                        Path.Combine(sionMap.DirectoryPath, "tiles", $"city_lod2_{tx}_{tz}.glb"));
                }
            }
        }

        IsBuilt = true;
    }

    private void AddTileEntry(int tx, int tz, float cx, float cz, Vector3 bmin, Vector3 bmax, string lod2Path)
    {
        var mi = new MeshInstance3D
        {
            Name = $"CityTile_{tx}_{tz}",
            MaterialOverride = _intactMaterial,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        AddChild(mi);

        int tileIdx = tz * SionCityCatalog.TileGrid + tx;
        var entry = new CityTileEntry
        {
            Tx = tx,
            Tz = tz,
            TileIdx = tileIdx,
            CenterX = cx,
            CenterZ = cz,
            BoundsMin = bmin,
            BoundsMax = bmax,
            Lod2Path = lod2Path,
            Instance = mi
        };
        _tiles.Add(entry);
        _tileByIdx[tileIdx] = entry;
    }

    private void UpdateTileDamageMaterial(SionCityCatalog catalog, CityTileEntry t, SionCityDestructionState destruction)
    {
        var bldgIds = catalog.GetBuildingIdsForTile(t.Tx, t.Tz);
        bool anyDamaged = false;
        for (int i = 0; i < bldgIds.Count; i++)
        {
            ushort bid = (ushort)bldgIds[i];
            if (destruction.HasAnyZoneDamage(bid))
            {
                anyDamaged = true;
                break;
            }
        }

        if (!anyDamaged)
        {
            t.Instance.MaterialOverride = _intactMaterial;
            SetTileKitMaterial(t, _kitIntactMaterial);
            return;
        }

        if (t.DamageImg is null)
        {
            t.DamageImg = Image.CreateEmpty(64, 256, false, Image.Format.Rg8);
            t.DamageTex = ImageTexture.CreateFromImage(t.DamageImg);
            t.TileMaterial = new ShaderMaterial { Shader = _shader };
            t.TileMaterial.SetShaderParameter("damage_tex", t.DamageTex);
            t.TileMaterial.SetShaderParameter("has_damage_tex", 1f);
            t.TileMaterial.SetShaderParameter("is_lod2", false);
            ApplyDemParams(t.TileMaterial);
            ApplyValereWallParams(t.TileMaterial);
            ApplyBuildingPbrParams(t.TileMaterial);
            ApplyQualityParams(t.TileMaterial);

            t.KitDamageMaterial = new ShaderMaterial { Shader = _kitShader };
            t.KitDamageMaterial.SetShaderParameter("damage_tex", t.DamageTex);
            t.KitDamageMaterial.SetShaderParameter("has_damage_tex", 1f);
            t.KitDamageMaterial.SetShaderParameter("is_lod2", false);
            ApplyDemParams(t.KitDamageMaterial);
            ApplyValereWallParams(t.KitDamageMaterial);
            ApplyBuildingPbrParams(t.KitDamageMaterial);
            ApplyQualityParams(t.KitDamageMaterial);
        }

        t.DamageImg.Fill(new Color(0f, 0f, 0f, 1f));
        for (int i = 0; i < bldgIds.Count; i++)
        {
            ushort bid = (ushort)bldgIds[i];
            if (!destruction.HasAnyZoneDamage(bid))
            {
                continue;
            }
            var bm = catalog.Buildings[bid];
            var zones = catalog.GetZonesForBuilding(bid);
            int slotY = Math.Clamp((int)bm.LocalSlot, 0, 255);
            for (int z = 0; z < bm.ZoneCount; z++)
            {
                byte dmgByte = destruction.GetZoneDamageByte(bid, z);
                if (dmgByte == 0)
                {
                    continue;
                }
                int strat = z < zones.Length
                    ? ResolveStratigraphyClass(in bm, in zones[z])
                    : ResolveBuildingFallbackStratigraphy(in bm);
                t.DamageImg.SetPixel(z, slotY, new Color(dmgByte / 255f, strat / 3f, 0f, 1f));
            }
        }

        t.DamageTex!.Update(t.DamageImg);
        t.Instance.MaterialOverride = t.TileMaterial;
        if (t.PatchInstance is not null)
        {
            t.PatchInstance.MaterialOverride = t.TileMaterial;
        }
        SetTileKitMaterial(t, t.KitDamageMaterial ?? _kitIntactMaterial);
        if (t.HasKitBuilt && t.LastStagedKit is not null)
        {
            BuildTileDamageMasksBySlot(catalog, t.Tx, t.Tz, destruction, _scratchTileDamageMasks);
            bool masksChanged = t.BrickmapDamagedMasksBySlot is null;
            if (!masksChanged)
            {
                for (int i = 0; i < 256; i++)
                {
                    if (t.BrickmapDamagedMasksBySlot![i] != _scratchTileDamageMasks[i])
                    {
                        masksChanged = true;
                        break;
                    }
                }
            }
            if (masksChanged)
            {
                UploadStagedKitTile(t, t.LastStagedKit);
            }
        }
    }

    private static int ResolveStratigraphyClass(in CgaBuildingMeta bm, in CgaZoneMeta zm)
    {
        if (zm.MaterialClass == CgaMaterialClass.Concrete ||
            zm.MaterialClass == CgaMaterialClass.Steel ||
            bm.MicroZone == CgaMicroZone.Ronquoz ||
            bm.MicroZone == CgaMicroZone.ModernCommercial)
        {
            return 2; // Concrete / Industrial -> aggregate + rebar
        }
        if (zm.MaterialClass == CgaMaterialClass.FortressStone ||
            bm.MicroZone == CgaMicroZone.Fortress)
        {
            return 3; // Fortress / Clavau stone -> gneiss / dry-stone fissures
        }
        if (bm.MicroZone == CgaMicroZone.OldTown ||
            bm.MicroZone == CgaMicroZone.Civic ||
            bm.MicroZone == CgaMicroZone.Clavau)
        {
            return 0; // OldTown / Civic / Clavau crepi -> moellons Alpine rubble-stone + lime mortar
        }
        return 1; // Suburban / Vissigen / Residential -> Swiss terracotta hollow clay brick (Backstein)
    }

    private static int ResolveBuildingFallbackStratigraphy(in CgaBuildingMeta bm)
    {
        if (bm.ArchStyle == CgaArchStyle.Industrial || bm.MicroZone == CgaMicroZone.Ronquoz || bm.MicroZone == CgaMicroZone.ModernCommercial)
        {
            return 2;
        }
        if (bm.ArchStyle == CgaArchStyle.Fortress || bm.MicroZone == CgaMicroZone.Fortress)
        {
            return 3;
        }
        if (bm.MicroZone == CgaMicroZone.OldTown || bm.MicroZone == CgaMicroZone.Civic || bm.MicroZone == CgaMicroZone.Clavau)
        {
            return 0;
        }
        return 1;
    }

    private bool CommitStagedResult(
        SionTileStageResult res,
        SionCityCatalog catalog,
        SionCityDestructionState? destruction,
        out bool rebuiltKit,
        out bool rebuiltDestruction)
    {
        rebuiltKit = false;
        rebuiltDestruction = false;
        if (res.Generation != _stagingGeneration)
        {
            return false;
        }
        if (res.Error is not null)
        {
            GD.PushWarning($"WorldCityRenderer: async stage failed for {res.Kind} ({res.Tx},{res.Tz}): {res.Error.Message}");
            return false;
        }
        if (!_tileByIdx.TryGetValue(res.TileIdx, out var entry))
        {
            return false;
        }

        switch (res.Kind)
        {
            case SionTileStageKind.Lod2Glb:
                if (entry.Lod2Mesh is null && res.Payload is StagedLod2Mesh stagedLod2)
                {
                    entry.Lod2Mesh = UploadStagedLod2Mesh(stagedLod2);
                    return true;
                }
                return false;

            case SionTileStageKind.Lod1Rcga:
                if (entry.RcgaMesh is null && res.Payload is StagedRcgaTile stagedRcga)
                {
                    int curRenderVer = destruction is not null ? destruction.TileRenderVersions[entry.TileIdx] : 0;
                    long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    entry.RcgaMesh = UploadStagedRcgaTile(catalog, entry, stagedRcga, destruction, out bool hasCollapsed, out bool allCollapsed, out bool deferredCollapse);
                    entry.HasCollapsedZones = hasCollapsed;
                    entry.AllCollapsed = allCollapsed;
                    entry.BuiltRenderVer = deferredCollapse ? 0 : curRenderVer;
                    if (!deferredCollapse && curRenderVer > 0)
                    {
                        TileRebuilds++;
                        LastRebuildMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    }
                    return true;
                }
                return false;

            case SionTileStageKind.IntactKit:
            case SionTileStageKind.DamagedKit:
                {
                    int curRenderVer = destruction is not null ? destruction.TileRenderVersions[entry.TileIdx] : 0;
                    if (res.RenderVer == curRenderVer &&
                        (!entry.HasKitBuilt || entry.KitRenderVer != curRenderVer) &&
                        res.Payload is StagedKitTile stagedKit)
                    {
                        if (res.Kind == SionTileStageKind.DamagedKit &&
                            entry.HasKitBuilt &&
                            !CanCommitDecomposedTileMesh(catalog, entry, destruction))
                        {
                            entry.PendingDamagedKit = stagedKit;
                            return false;
                        }
                        entry.PendingDamagedKit = null;
                        UploadStagedKitTile(entry, stagedKit);
                        entry.HasKitBuilt = true;
                        entry.KitRenderVer = curRenderVer;
                        rebuiltKit = true;
                        return true;
                    }
                    return false;
                }

            case SionTileStageKind.RcgaCollapsePatch:
                {
                    int curRenderVer = destruction is not null ? destruction.TileRenderVersions[entry.TileIdx] : 0;
                    if (entry.RcgaMesh is not null &&
                        entry.RcgaMesh.GetSurfaceCount() > 0 &&
                        res.RenderVer == curRenderVer &&
                        entry.BuiltRenderVer != curRenderVer &&
                        res.Payload is StagedRcgaCollapsePatch stagedPatch)
                    {
                        if (!CanCommitDecomposedTileMesh(catalog, entry, destruction))
                        {
                            entry.PendingCollapsePatch = stagedPatch;
                            return false;
                        }
                        entry.PendingCollapsePatch = null;
                        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                        ApplyStagedRcgaCollapsePatch(entry, stagedPatch);
                        entry.HasCollapsedZones = stagedPatch.HasCollapsed;
                        entry.AllCollapsed = stagedPatch.AllCollapsed;
                        entry.BuiltRenderVer = curRenderVer;
                        TileRebuilds++;
                        rebuiltDestruction = true;
                        LastRebuildMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                        return true;
                    }
                    return false;
                }
        }
        return false;
    }

    private void FlushPendingAtomicTileSwaps(
        SionCityCatalog catalog,
        SionCityDestructionState? destruction,
        ref int kitRebuildsThisFrame,
        ref int destructionRebuildsThisFrame)
    {
        for (int i = 0; i < _tiles.Count; i++)
        {
            var entry = _tiles[i];
            if (entry.PendingCollapsePatch is null && entry.PendingDamagedKit is null)
            {
                continue;
            }

            int curRenderVer = destruction is not null ? destruction.TileRenderVersions[entry.TileIdx] : 0;
            if (entry.PendingCollapsePatch is { } pendingPatch && pendingPatch.RenderVer != curRenderVer)
            {
                entry.PendingCollapsePatch = null;
            }
            if (entry.PendingDamagedKit is { } pendingKit && pendingKit.RenderVer != curRenderVer)
            {
                entry.PendingDamagedKit = null;
            }

            if (entry.PendingCollapsePatch is null && entry.PendingDamagedKit is null)
            {
                continue;
            }

            if (!CanCommitDecomposedTileMesh(catalog, entry, destruction))
            {
                continue;
            }

            if (entry.PendingCollapsePatch is { } patch &&
                entry.RcgaMesh is not null &&
                entry.RcgaMesh.GetSurfaceCount() > 0 &&
                entry.BuiltRenderVer != curRenderVer &&
                (SynchronousStreaming || destructionRebuildsThisFrame < MaxDestructionRebuildsPerFrame))
            {
                entry.PendingCollapsePatch = null;
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                ApplyStagedRcgaCollapsePatch(entry, patch);
                entry.HasCollapsedZones = patch.HasCollapsed;
                entry.AllCollapsed = patch.AllCollapsed;
                entry.BuiltRenderVer = curRenderVer;
                TileRebuilds++;
                destructionRebuildsThisFrame++;
                LastRebuildMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }

            if (entry.PendingDamagedKit is { } kit &&
                (!entry.HasKitBuilt || entry.KitRenderVer != curRenderVer) &&
                (SynchronousStreaming || kitRebuildsThisFrame < MaxKitRebuildsPerFrame))
            {
                entry.PendingDamagedKit = null;
                UploadStagedKitTile(entry, kit);
                entry.HasKitBuilt = true;
                entry.KitRenderVer = curRenderVer;
                kitRebuildsThisFrame++;
            }
        }
    }

    private ArrayMesh UploadStagedLod2Mesh(StagedLod2Mesh staged)
    {
        var outMesh = new ArrayMesh();
        if (staged.IsEmpty)
        {
            return outMesh;
        }

        _reusableSurfaceArrays[(int)Mesh.ArrayType.Vertex] = MemoryMarshal.Cast<System.Numerics.Vector3, Vector3>(staged.Positions).ToArray();
        _reusableSurfaceArrays[(int)Mesh.ArrayType.Normal] = MemoryMarshal.Cast<System.Numerics.Vector3, Vector3>(staged.Normals).ToArray();
        _reusableSurfaceArrays[(int)Mesh.ArrayType.TexUV] = MemoryMarshal.Cast<System.Numerics.Vector2, Vector2>(staged.Uvs).ToArray();
        _reusableSurfaceArrays[(int)Mesh.ArrayType.TexUV2] = MemoryMarshal.Cast<System.Numerics.Vector2, Vector2>(staged.Uvs2).ToArray();
        _reusableSurfaceArrays[(int)Mesh.ArrayType.Color] = MemoryMarshal.Cast<System.Numerics.Vector4, Color>(staged.ColorsRgba).ToArray();
        _reusableSurfaceArrays[(int)Mesh.ArrayType.Index] = staged.CwIndices;

        outMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, _reusableSurfaceArrays);
        outMesh.SurfaceSetMaterial(0, _lod2Material);
        for (int s = 0; s < _reusableSurfaceArrays.Count; s++)
        {
            _reusableSurfaceArrays[s] = default;
        }
        return outMesh;
    }

    private ArrayMesh UploadStagedRcgaTile(
        SionCityCatalog catalog,
        CityTileEntry entry,
        StagedRcgaTile staged,
        SionCityDestructionState? destruction,
        out bool hasCollapsed,
        out bool allCollapsed,
        out bool deferredCollapse)
    {
        hasCollapsed = false;
        allCollapsed = true;
        deferredCollapse = false;
        var outMesh = new ArrayMesh();
        if (staged.IsEmpty)
        {
            return outMesh;
        }

        int vertCount = staged.Positions.Length;
        int idxCount = staged.BaseIndices.Length;

        _reusableSurfaceArrays[(int)Mesh.ArrayType.Vertex] = MemoryMarshal.Cast<System.Numerics.Vector3, Vector3>(staged.Positions).ToArray();
        _reusableSurfaceArrays[(int)Mesh.ArrayType.Normal] = MemoryMarshal.Cast<System.Numerics.Vector3, Vector3>(staged.Normals).ToArray();
        _reusableSurfaceArrays[(int)Mesh.ArrayType.TexUV] = MemoryMarshal.Cast<System.Numerics.Vector2, Vector2>(staged.Uvs).ToArray();
        _reusableSurfaceArrays[(int)Mesh.ArrayType.TexUV2] = MemoryMarshal.Cast<System.Numerics.Vector2, Vector2>(staged.Uvs2).ToArray();
        _reusableSurfaceArrays[(int)Mesh.ArrayType.Color] = MemoryMarshal.Cast<System.Numerics.Vector4, Color>(staged.ColorsRgba).ToArray();
        _reusableSurfaceArrays[(int)Mesh.ArrayType.Index] = staged.BaseIndices;

        outMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, _reusableSurfaceArrays);
        outMesh.SurfaceSetMaterial(0, _intactMaterial);
        for (int s = 0; s < _reusableSurfaceArrays.Count; s++)
        {
            _reusableSurfaceArrays[s] = default;
        }

        int stride = ComputeRcgaIndexStrideBytes(vertCount);
        entry.IndexStrideBytes = stride;

        var baseBytes = new byte[idxCount * stride];
        if (stride == 2)
        {
            var dst16 = MemoryMarshal.Cast<byte, ushort>(baseBytes.AsSpan());
            for (int k = 0; k < idxCount; k++)
            {
                dst16[k] = (ushort)staged.BaseIndices[k];
            }
        }
        else
        {
            MemoryMarshal.Cast<int, byte>(staged.BaseIndices.AsSpan()).CopyTo(baseBytes.AsSpan());
        }

        entry.BaseIndexBytes = baseBytes;
        entry.LiveIndexBytes = null;
        entry.AppliedCollapsedMasks = new ulong[staged.BuildingCount];
        allCollapsed = false;

        if (destruction is not null &&
            (destruction.HasCollapsedBuildingsInTile(entry.Tx, entry.Tz) || destruction.HasDecomposedCellsInTile(entry.Tx, entry.Tz)))
        {
            if (SynchronousStreaming)
            {
                entry.RcgaMesh = outMesh;
                int curRenderVer = destruction.TileRenderVersions[entry.TileIdx];
                UpdateRcgaTileCollapseIndices(catalog, entry, destruction, curRenderVer, out hasCollapsed, out allCollapsed);
            }
            else
            {
                // Defer collapse/patch CPU build to async RcgaCollapsePatch worker so stream-in never hitches.
                deferredCollapse = true;
            }
        }

        return outMesh;
    }

    private static bool BuildTileDamageMasksBySlot(
        SionCityCatalog? catalog,
        int tx,
        int tz,
        SionCityDestructionState? destruction,
        ulong[] outMasksBySlot)
    {
        Array.Clear(outMasksBySlot, 0, outMasksBySlot.Length);
        if (catalog is null || destruction is null)
        {
            return false;
        }
        var bldgIds = catalog.GetBuildingIdsForTile(tx, tz);
        bool any = false;
        for (int i = 0; i < bldgIds.Count; i++)
        {
            ushort bid = (ushort)bldgIds[i];
            bool hasDmg = destruction.HasAnyZoneDamage(bid);
            bool hasDecomp = destruction.HasBuildingDecomposedCells(bid);
            if (!hasDmg && !hasDecomp)
            {
                continue;
            }
            var bm = catalog.Buildings[bid];
            int slotY = Math.Clamp((int)bm.LocalSlot, 0, 255);
            int zoneCount = Math.Min((int)bm.ZoneCount, 64);
            ulong mask = 0UL;
            for (int z = 0; z < zoneCount; z++)
            {
                if ((hasDmg && destruction.GetZoneDamageByte(bid, z) > 0) ||
                    (hasDecomp && destruction.HasZoneDecomposedCells(bid, (byte)z)))
                {
                    mask |= 1UL << z;
                }
            }
            if (mask != 0UL)
            {
                outMasksBySlot[slotY] |= mask;
                any = true;
            }
        }
        return any;
    }

    private static bool IsKitInstanceInDamagedZone(in StagedKitInstance inst, ulong[] damagedMasksBySlot)
    {
        int z = Math.Clamp((int)MathF.Round(inst.CustomData.X * 255f), 0, 63);
        int slotY = Math.Clamp((int)MathF.Round(inst.CustomData.W * 255f), 0, 255);
        return (damagedMasksBySlot[slotY] & (1UL << z)) != 0UL;
    }

    private static void HideMultiMeshNode(MultiMeshInstance3D mmi)
    {
        if (mmi.Multimesh is not null)
        {
            mmi.Multimesh.VisibleInstanceCount = 0;
        }
        mmi.Visible = false;
    }

    private void PopulateSlotMultiMesh<TKey>(
        CityTileEntry entry,
        Dictionary<TKey, MultiMeshInstance3D> dict,
        TKey key,
        string nodeName,
        IReadOnlyList<StagedKitInstance> instances,
        ArrayMesh templateMesh,
        ShaderMaterial? mat,
        GeometryInstance3D.ShadowCastingSetting shadowSetting) where TKey : notnull
    {
        entry.KitInstances ??= new List<MultiMeshInstance3D>(8);
        if (!dict.TryGetValue(key, out var mmi))
        {
            var mm = new MultiMesh
            {
                TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                UseCustomData = true,
                Mesh = templateMesh,
            };
            mmi = new MultiMeshInstance3D
            {
                Name = nodeName,
                Multimesh = mm,
                MaterialOverride = mat,
                CastShadow = shadowSetting,
                Visible = false,
                PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
            };
            AddChild(mmi);
            dict[key] = mmi;
            entry.KitInstances.Add(mmi);
        }

        var targetMm = mmi.Multimesh!;
        if (targetMm.InstanceCount != instances.Count)
        {
            targetMm.InstanceCount = instances.Count;
        }
        targetMm.VisibleInstanceCount = instances.Count;

        Aabb meshAabb = templateMesh.GetAabb();
        Vector3 localCenter = meshAabb.Position + meshAabb.Size * 0.5f;
        Vector3 localHalf = meshAabb.Size * 0.5f;
        Vector3 worldMin = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        Vector3 worldMax = new(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);

        for (int k = 0; k < instances.Count; k++)
        {
            var inst = instances[k];
            float c = MathF.Cos(inst.YawRad);
            float s = MathF.Sin(inst.YawRad);
            var basis = new Basis(
                new Vector3(c * inst.Scale.X, 0f, -s * inst.Scale.X),
                new Vector3(0f, inst.Scale.Y, 0f),
                new Vector3(s * inst.Scale.Z, 0f, c * inst.Scale.Z));
            var instPos = new Vector3(inst.Position.X, inst.Position.Y, inst.Position.Z);
            targetMm.SetInstanceTransform(k, new Transform3D(basis, instPos));
            targetMm.SetInstanceCustomData(k, new Color(inst.CustomData.X, inst.CustomData.Y, inst.CustomData.Z, inst.CustomData.W));

            Vector3 wc = instPos + basis * localCenter;
            Vector3 wh = new(
                MathF.Abs(basis.X.X) * localHalf.X + MathF.Abs(basis.Y.X) * localHalf.Y + MathF.Abs(basis.Z.X) * localHalf.Z,
                MathF.Abs(basis.X.Y) * localHalf.X + MathF.Abs(basis.Y.Y) * localHalf.Y + MathF.Abs(basis.Z.Y) * localHalf.Z,
                MathF.Abs(basis.X.Z) * localHalf.X + MathF.Abs(basis.Y.Z) * localHalf.Y + MathF.Abs(basis.Z.Z) * localHalf.Z);
            worldMin = worldMin.Min(wc - wh);
            worldMax = worldMax.Max(wc + wh);
        }

        if (targetMm.Mesh != templateMesh)
        {
            targetMm.Mesh = templateMesh;
        }
        if (float.IsFinite(worldMin.X) && float.IsFinite(worldMax.X))
        {
            Vector3 pad = new(0.5f, 0.5f, 0.5f);
            var paddedAabb = new Aabb(worldMin - pad, (worldMax - worldMin) + pad * 2f);
            targetMm.CustomAabb = paddedAabb;
            mmi.CustomAabb = paddedAabb;
        }
        if (!ReferenceEquals(mmi.MaterialOverride, mat))
        {
            mmi.MaterialOverride = mat;
        }
        mmi.CastShadow = shadowSetting;
    }

    private void UploadStagedKitTile(CityTileEntry entry, StagedKitTile staged)
    {
        entry.AppliedKitCollapsedMasks = staged.BuildingCollapsedMasks;
        if (staged.IsEmpty || _kitAssets is null)
        {
            entry.LastStagedKit = null;
            ClearTileKitInstances(entry);
            return;
        }

        entry.LastStagedKit = staged;
        bool anyDamagedZones =
            BuildTileDamageMasksBySlot(_boundCatalog, entry.Tx, entry.Tz, _boundDestruction, _scratchTileDamageMasks);
        entry.BrickmapDamagedMasksBySlot ??= new ulong[256];
        Array.Copy(_scratchTileDamageMasks, entry.BrickmapDamagedMasksBySlot, 256);

        ShaderMaterial? mat = (entry.UsingNearMaterial && entry.KitDamageMaterial is not null)
            ? entry.KitDamageMaterial
            : _kitIntactMaterial;
        var shadowSetting = (entry.Instance.CastShadow == GeometryInstance3D.ShadowCastingSetting.On && _lodBudget.CityArticulationShadow)
            ? GeometryInstance3D.ShadowCastingSetting.On
            : GeometryInstance3D.ShadowCastingSetting.Off;

        for (int slot = 0; slot < SionKitCatalog.TotalSlotCount; slot++)
        {
            var instances = staged.SlotInstances[slot];
            SionKitBrickmapAsset? bm = _kitAssets.GetBrickmap(slot);
            ShaderMaterial? bmMat = (bm is not null && _brickmapSlotMaterials is not null) ? _brickmapSlotMaterials[slot] : null;
            bool useBrickmap = bm is not null && bmMat is not null;

            if (instances.Length == 0)
            {
                if (entry.KitBySlot is not null && entry.KitBySlot.TryGetValue(slot, out var existing))
                {
                    HideMultiMeshNode(existing);
                }
                if (entry.DamagedKitBySlot is not null && entry.DamagedKitBySlot.TryGetValue(slot, out var existingDmg))
                {
                    HideMultiMeshNode(existingDmg);
                }
                continue;
            }

            if (useBrickmap)
            {
                IReadOnlyList<StagedKitInstance> intactList;
                if (!anyDamagedZones)
                {
                    intactList = instances;
                    if (entry.DamagedKitBySlot is not null && entry.DamagedKitBySlot.TryGetValue(slot, out var existingDmg))
                    {
                        HideMultiMeshNode(existingDmg);
                    }
                }
                else
                {
                    _scratchIntactInstances.Clear();
                    _scratchDamagedInstances.Clear();
                    for (int k = 0; k < instances.Length; k++)
                    {
                        if (IsKitInstanceInDamagedZone(in instances[k], _scratchTileDamageMasks))
                        {
                            _scratchDamagedInstances.Add(instances[k]);
                        }
                        else
                        {
                            _scratchIntactInstances.Add(instances[k]);
                        }
                    }
                    intactList = _scratchIntactInstances;

                    if (_scratchDamagedInstances.Count > 0)
                    {
                        ArrayMesh? dmgMesh = _kitAssets.GetMesh(slot);
                        if (dmgMesh is not null)
                        {
                            entry.DamagedKitBySlot ??= new Dictionary<int, MultiMeshInstance3D>(4);
                            PopulateSlotMultiMesh(
                                entry, entry.DamagedKitBySlot, slot,
                                $"CityTileKitDmg_{entry.Tx}_{entry.Tz}_S{slot}",
                                _scratchDamagedInstances, dmgMesh, mat, shadowSetting);
                        }
                    }
                    else if (entry.DamagedKitBySlot is not null && entry.DamagedKitBySlot.TryGetValue(slot, out var existingDmg))
                    {
                        HideMultiMeshNode(existingDmg);
                    }
                }

                if (intactList.Count > 0)
                {
                    entry.KitBySlot ??= new Dictionary<int, MultiMeshInstance3D>(8);
                    PopulateSlotMultiMesh(
                        entry, entry.KitBySlot, slot,
                        $"CityTileKit_{entry.Tx}_{entry.Tz}_S{slot}",
                        intactList, bm!.ProxyBoxMesh, bmMat, shadowSetting);
                }
                else if (entry.KitBySlot is not null && entry.KitBySlot.TryGetValue(slot, out var existingIntact))
                {
                    HideMultiMeshNode(existingIntact);
                }
                continue;
            }

            if (entry.DamagedKitBySlot is not null && entry.DamagedKitBySlot.TryGetValue(slot, out var staleDmg))
            {
                HideMultiMeshNode(staleDmg);
            }
            ArrayMesh? templateMesh = _kitAssets.GetMesh(slot);
            if (templateMesh is null)
            {
                continue;
            }
            entry.KitBySlot ??= new Dictionary<int, MultiMeshInstance3D>(8);
            PopulateSlotMultiMesh(
                entry, entry.KitBySlot, slot,
                $"CityTileKit_{entry.Tx}_{entry.Tz}_S{slot}",
                instances, templateMesh, mat, shadowSetting);
        }

        // Optional per-kit variant slots (e.g. oldtown_heritage_ground_arch_no_awning on narrow alleys)
        if (entry.KitByOptionalKey is not null)
        {
            foreach (var kv in entry.KitByOptionalKey)
            {
                bool stillUsed = staged.OptionalSlotInstances is not null &&
                                 staged.OptionalSlotInstances.TryGetValue(kv.Key, out var nextArr) &&
                                 nextArr.Length > 0;
                if (!stillUsed)
                {
                    HideMultiMeshNode(kv.Value);
                }
            }
        }
        if (entry.DamagedKitByOptionalKey is not null)
        {
            foreach (var kv in entry.DamagedKitByOptionalKey)
            {
                bool stillUsed = anyDamagedZones &&
                                 staged.OptionalSlotInstances is not null &&
                                 staged.OptionalSlotInstances.TryGetValue(kv.Key, out var nextArr) &&
                                 nextArr.Length > 0;
                if (!stillUsed)
                {
                    HideMultiMeshNode(kv.Value);
                }
            }
        }

        if (staged.OptionalSlotInstances is { Count: > 0 })
        {
            foreach (var kv in staged.OptionalSlotInstances)
            {
                string optKey = kv.Key;
                var instances = kv.Value;
                if (instances.Length == 0)
                {
                    continue;
                }

                SionKitBrickmapAsset? optBm = _kitAssets.GetOptionalBrickmap(optKey);
                ShaderMaterial? optBmMat = null;
                if (optBm is not null && _brickmapOptionalMaterials is not null)
                {
                    _brickmapOptionalMaterials.TryGetValue(optKey, out optBmMat);
                }
                bool useOptBrickmap = optBm is not null && optBmMat is not null;

                if (useOptBrickmap)
                {
                    IReadOnlyList<StagedKitInstance> intactList;
                    if (!anyDamagedZones)
                    {
                        intactList = instances;
                        if (entry.DamagedKitByOptionalKey is not null && entry.DamagedKitByOptionalKey.TryGetValue(optKey, out var existingDmg))
                        {
                            HideMultiMeshNode(existingDmg);
                        }
                    }
                    else
                    {
                        _scratchIntactInstances.Clear();
                        _scratchDamagedInstances.Clear();
                        for (int k = 0; k < instances.Length; k++)
                        {
                            if (IsKitInstanceInDamagedZone(in instances[k], _scratchTileDamageMasks))
                            {
                                _scratchDamagedInstances.Add(instances[k]);
                            }
                            else
                            {
                                _scratchIntactInstances.Add(instances[k]);
                            }
                        }
                        intactList = _scratchIntactInstances;

                        if (_scratchDamagedInstances.Count > 0)
                        {
                            ArrayMesh? dmgMesh = _kitAssets.GetOptionalMesh(optKey);
                            if (dmgMesh is not null)
                            {
                                entry.DamagedKitByOptionalKey ??= new Dictionary<string, MultiMeshInstance3D>(2, StringComparer.Ordinal);
                                PopulateSlotMultiMesh(
                                    entry, entry.DamagedKitByOptionalKey, optKey,
                                    $"CityTileKitDmg_{entry.Tx}_{entry.Tz}_{optKey}",
                                    _scratchDamagedInstances, dmgMesh, mat, shadowSetting);
                            }
                        }
                        else if (entry.DamagedKitByOptionalKey is not null && entry.DamagedKitByOptionalKey.TryGetValue(optKey, out var existingDmg))
                        {
                            HideMultiMeshNode(existingDmg);
                        }
                    }

                    if (intactList.Count > 0)
                    {
                        entry.KitByOptionalKey ??= new Dictionary<string, MultiMeshInstance3D>(2, StringComparer.Ordinal);
                        PopulateSlotMultiMesh(
                            entry, entry.KitByOptionalKey, optKey,
                            $"CityTileKit_{entry.Tx}_{entry.Tz}_{optKey}",
                            intactList, optBm!.ProxyBoxMesh, optBmMat, shadowSetting);
                    }
                    else if (entry.KitByOptionalKey is not null && entry.KitByOptionalKey.TryGetValue(optKey, out var existingIntact))
                    {
                        HideMultiMeshNode(existingIntact);
                    }
                    continue;
                }

                if (entry.DamagedKitByOptionalKey is not null && entry.DamagedKitByOptionalKey.TryGetValue(optKey, out var staleOptDmg))
                {
                    HideMultiMeshNode(staleOptDmg);
                }
                ArrayMesh? templateMesh = _kitAssets.GetOptionalMesh(optKey);
                if (templateMesh is null)
                {
                    continue;
                }
                entry.KitByOptionalKey ??= new Dictionary<string, MultiMeshInstance3D>(2, StringComparer.Ordinal);
                PopulateSlotMultiMesh(
                    entry, entry.KitByOptionalKey, optKey,
                    $"CityTileKit_{entry.Tx}_{entry.Tz}_{optKey}",
                    instances, templateMesh, mat, shadowSetting);
            }
        }
    }

    private static void SetTileKitVisibility(CityTileEntry entry, bool visible)
    {
        if (entry.KitInstances is null)
        {
            return;
        }
        for (int i = 0; i < entry.KitInstances.Count; i++)
        {
            var mmi = entry.KitInstances[i];
            bool nodeVis = visible && mmi.Multimesh is { VisibleInstanceCount: > 0 };
            if (mmi.Visible != nodeVis)
            {
                mmi.Visible = nodeVis;
            }
        }
    }

    private void SetTileKitMaterial(CityTileEntry entry, ShaderMaterial? mat)
    {
        if (entry.KitBySlot is not null)
        {
            foreach (var kv in entry.KitBySlot)
            {
                ShaderMaterial? targetMat = (_brickmapSlotMaterials is not null && _brickmapSlotMaterials[kv.Key] is { } bmMat)
                    ? bmMat
                    : mat;
                if (!ReferenceEquals(kv.Value.MaterialOverride, targetMat))
                {
                    kv.Value.MaterialOverride = targetMat;
                }
            }
        }
        if (entry.DamagedKitBySlot is not null)
        {
            foreach (var kv in entry.DamagedKitBySlot)
            {
                if (!ReferenceEquals(kv.Value.MaterialOverride, mat))
                {
                    kv.Value.MaterialOverride = mat;
                }
            }
        }
        if (entry.KitByOptionalKey is not null)
        {
            foreach (var kv in entry.KitByOptionalKey)
            {
                ShaderMaterial? targetMat = (_brickmapOptionalMaterials is not null && _brickmapOptionalMaterials.TryGetValue(kv.Key, out var optBmMat))
                    ? optBmMat
                    : mat;
                if (!ReferenceEquals(kv.Value.MaterialOverride, targetMat))
                {
                    kv.Value.MaterialOverride = targetMat;
                }
            }
        }
        if (entry.DamagedKitByOptionalKey is not null)
        {
            foreach (var kv in entry.DamagedKitByOptionalKey)
            {
                if (!ReferenceEquals(kv.Value.MaterialOverride, mat))
                {
                    kv.Value.MaterialOverride = mat;
                }
            }
        }
    }

    private static void SetTileKitShadow(CityTileEntry entry, GeometryInstance3D.ShadowCastingSetting shadow)
    {
        if (entry.KitInstances is null)
        {
            return;
        }
        for (int i = 0; i < entry.KitInstances.Count; i++)
        {
            var mmi = entry.KitInstances[i];
            if (mmi.CastShadow != shadow)
            {
                mmi.CastShadow = shadow;
            }
        }
    }

    private static void ClearTileKitInstances(CityTileEntry entry)
    {
        if (entry.KitInstances is null)
        {
            return;
        }
        for (int i = 0; i < entry.KitInstances.Count; i++)
        {
            var mmi = entry.KitInstances[i];
            if (mmi.Multimesh is not null)
            {
                mmi.Multimesh.VisibleInstanceCount = 0;
            }
            mmi.Visible = false;
        }
    }

    private sealed class RcgaCollapsePatchSnapshot
    {
        public required int Tx;
        public required int Tz;
        public required int TileIdx;
        public required int RenderVer;
        public required int IndexStrideBytes;
        public required byte[] BaseIndexBytes;
        public required byte[]? PrevLiveIndexBytes;
        public required ulong[] PrevCollapsedMasks;
        public required HashSet<ushort>? PrevDecomposedBldgs;
        public required ulong[] CurCollapsedMasks;
        public required bool TileHasDecompNow;
        public HashSet<ushort>? DecomposedBuildings;
        public HashSet<(ushort BuildingId, byte ZoneIndex)>? DecomposedZones;
        public HashSet<(ushort BuildingId, byte ZoneIndex, byte SegIndex)>? DecomposedSegs;
        public Dictionary<WallCellKey, int>? DecomposedCellMissingCounts;
        public HashSet<(ushort BuildingId, ushort QuoinIndex, short CellV)>? ActiveQuoins;
        public HashSet<(ushort BuildingId, byte ZoneIndex, byte SegIndex, bool IsMaxEnd)>? AllQuoinPeersDecomposed;
        public WallAssemblyRecipe? Recipe;
    }

    private sealed class StagedRcgaCollapsePatch
    {
        public int RenderVer;
        public bool HasCollapsed;
        public bool AllCollapsed;
        public byte[]? LiveIndexBytes;
        public int MinDirtyByte;
        public int MaxDirtyByte;
        public ulong[]? AppliedCollapsedMasks;
        public HashSet<ushort>? AppliedDecomposedBldgs;
        public bool NeedPatchRebuild;
        public Vector3[]? PatchPos;
        public Vector3[]? PatchNorm;
        public Vector2[]? PatchUv;
        public Color[]? PatchCol;
        public int[]? PatchIdx;
    }

    private RcgaCollapsePatchSnapshot? CaptureRcgaCollapsePatchSnapshot(
        SionCityCatalog catalog,
        CityTileEntry entry,
        SionCityDestructionState? destruction,
        int renderVer)
    {
        if (entry.RcgaMesh is null ||
            entry.RcgaMesh.GetSurfaceCount() == 0 ||
            entry.BaseIndexBytes is null ||
            entry.AppliedCollapsedMasks is null ||
            !catalog.TryGetTileGeometry(entry.Tx, entry.Tz, out var tile) ||
            tile is null)
        {
            return null;
        }

        int bCount = tile.Buildings.Length;
        var curCollapsedMasks = new ulong[bCount];
        bool tileHasDecompNow = destruction is not null && destruction.HasDecomposedCellsInTile(entry.Tx, entry.Tz);

        HashSet<ushort>? decompBuildings = null;
        HashSet<(ushort BuildingId, byte ZoneIndex)>? decompZones = null;
        HashSet<(ushort BuildingId, byte ZoneIndex, byte SegIndex)>? decompSegs = null;
        Dictionary<WallCellKey, int>? cellMissingCounts = null;
        HashSet<(ushort BuildingId, ushort QuoinIndex, short CellV)>? activeQuoins = null;
        HashSet<(ushort BuildingId, byte ZoneIndex, byte SegIndex, bool IsMaxEnd)>? allQuoinPeersDecomposed = null;

        for (int b = 0; b < bCount; b++)
        {
            ref readonly var bh = ref tile.Buildings[b];
            ulong curMask = destruction is not null ? destruction.GetCollapsedMask(bh.BuildingId) : 0UL;
            curCollapsedMasks[b] = curMask;

            if (!tileHasDecompNow || !destruction!.HasBuildingDecomposedCells(bh.BuildingId))
            {
                continue;
            }

            decompBuildings ??= new HashSet<ushort>();
            decompBuildings.Add(bh.BuildingId);

            var keys = destruction.GetDecomposedCellKeysForBuilding(bh.BuildingId);
            if (keys.Count > 0)
            {
                cellMissingCounts ??= new Dictionary<WallCellKey, int>(keys.Count);
                for (int ki = 0; ki < keys.Count; ki++)
                {
                    var k = keys[ki];
                    if (!destruction.TryGetWallCellState(in k, out var st) || st is null)
                    {
                        continue;
                    }
                    cellMissingCounts[k] = st.MissingCount;
                    if (k.Kind == ConstructiveMemberKind.CornerQuoinColumn && st.MissingCount > 0)
                    {
                        activeQuoins ??= new HashSet<(ushort BuildingId, ushort QuoinIndex, short CellV)>();
                        activeQuoins.Add((bh.BuildingId, k.CornerQuoinIndex, k.CellV));
                    }
                }
            }

            for (int z = 0; z < bh.ZoneCount; z++)
            {
                if ((curMask & (1UL << z)) != 0UL)
                {
                    continue;
                }
                if (!destruction.HasZoneDecomposedCells(bh.BuildingId, (byte)z))
                {
                    continue;
                }
                decompZones ??= new HashSet<(ushort BuildingId, byte ZoneIndex)>();
                decompZones.Add((bh.BuildingId, (byte)z));

                if (catalog.TryGetConstructiveZoneData(bh.BuildingId, z, out var zoneData) &&
                    zoneData.Segments.Length > 0)
                {
                    for (int si = 0; si < zoneData.Segments.Length; si++)
                    {
                        if (!destruction.HasSegmentDecomposedCells(bh.BuildingId, (byte)z, (byte)si))
                        {
                            continue;
                        }
                        decompSegs ??= new HashSet<(ushort BuildingId, byte ZoneIndex, byte SegIndex)>();
                        decompSegs.Add((bh.BuildingId, (byte)z, (byte)si));
                        if (zoneData.AreAllQuoinPeersDecomposedMin(si, destruction, bh.BuildingId, (byte)z))
                        {
                            allQuoinPeersDecomposed ??= new HashSet<(ushort BuildingId, byte ZoneIndex, byte SegIndex, bool IsMaxEnd)>();
                            allQuoinPeersDecomposed.Add((bh.BuildingId, (byte)z, (byte)si, false));
                        }
                        if (zoneData.AreAllQuoinPeersDecomposedMax(si, destruction, bh.BuildingId, (byte)z))
                        {
                            allQuoinPeersDecomposed ??= new HashSet<(ushort BuildingId, byte ZoneIndex, byte SegIndex, bool IsMaxEnd)>();
                            allQuoinPeersDecomposed.Add((bh.BuildingId, (byte)z, (byte)si, true));
                        }
                    }
                }
            }
        }

        WallAssemblyRecipe? recipe = null;
        if (tileHasDecompNow)
        {
            _valereRecipe ??= WallAssemblyRecipe.LoadValereOrThrow();
            recipe = _valereRecipe;
        }

        return new RcgaCollapsePatchSnapshot
        {
            Tx = entry.Tx,
            Tz = entry.Tz,
            TileIdx = entry.TileIdx,
            RenderVer = renderVer,
            IndexStrideBytes = entry.IndexStrideBytes,
            BaseIndexBytes = entry.BaseIndexBytes,
            PrevLiveIndexBytes = entry.LiveIndexBytes is not null ? (byte[])entry.LiveIndexBytes.Clone() : null,
            PrevCollapsedMasks = (ulong[])entry.AppliedCollapsedMasks.Clone(),
            PrevDecomposedBldgs = entry.AppliedDecomposedBldgs is not null ? new HashSet<ushort>(entry.AppliedDecomposedBldgs) : null,
            CurCollapsedMasks = curCollapsedMasks,
            TileHasDecompNow = tileHasDecompNow,
            DecomposedBuildings = decompBuildings,
            DecomposedZones = decompZones,
            DecomposedSegs = decompSegs,
            DecomposedCellMissingCounts = cellMissingCounts,
            ActiveQuoins = activeQuoins,
            AllQuoinPeersDecomposed = allQuoinPeersDecomposed,
            Recipe = recipe,
        };
    }

    private static bool HasAnyActiveQuoinInSnapshot(
        ushort[] quoins,
        HashSet<(ushort BuildingId, ushort QuoinIndex, short CellV)>? activeQuoins,
        ushort buildingId,
        float cellY0,
        float cellY1)
    {
        if (quoins.Length == 0 || activeQuoins is null)
        {
            return false;
        }
        short minQv = (short)MathF.Floor(cellY0 / ConstructiveGeometryKernel.CellHeightM);
        short maxQv = (short)MathF.Floor((cellY1 - 1e-4f) / ConstructiveGeometryKernel.CellHeightM);
        for (int i = 0; i < quoins.Length; i++)
        {
            ushort qi = quoins[i];
            for (short qv = minQv; qv <= maxQv; qv++)
            {
                if (activeQuoins.Contains((buildingId, qi, qv)))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static StagedRcgaCollapsePatch BuildStagedRcgaCollapsePatch(
        SionCityCatalog catalog,
        RcgaCollapsePatchSnapshot snap)
    {
        bool hasCollapsed = false;
        bool allCollapsed = true;
        if (!catalog.TryGetTileGeometry(snap.Tx, snap.Tz, out var tile) || tile is null)
        {
            return new StagedRcgaCollapsePatch
            {
                RenderVer = snap.RenderVer,
                HasCollapsed = false,
                AllCollapsed = true,
            };
        }

        byte[] liveIndexBytes = snap.PrevLiveIndexBytes ?? (byte[])snap.BaseIndexBytes.Clone();
        ulong[] appliedCollapsedMasks = snap.PrevCollapsedMasks;
        HashSet<ushort>? appliedDecomposedBldgs = snap.PrevDecomposedBldgs;

        var unpacked = tile.GetOrBuildUnpackedRenderTile();
        int stride = snap.IndexStrideBytes;
        int minDirtyByte = int.MaxValue;
        int maxDirtyByte = 0;

        bool tileHasDecompNow = snap.TileHasDecompNow;
        bool hadTileDecompPrev = appliedDecomposedBldgs is { Count: > 0 };
        bool needPatchRebuild = tileHasDecompNow || hadTileDecompPrev;

        List<Vector3>? patchPos = needPatchRebuild ? new List<Vector3>(128) : null;
        List<Vector3>? patchNorm = needPatchRebuild ? new List<Vector3>(128) : null;
        List<Vector2>? patchUv = needPatchRebuild ? new List<Vector2>(128) : null;
        List<Color>? patchCol = needPatchRebuild ? new List<Color>(128) : null;
        List<int>? patchIdx = needPatchRebuild ? new List<int>(192) : null;
        WallAssemblyRecipe? recipe = snap.Recipe;

        for (int b = 0; b < tile.Buildings.Length; b++)
        {
            ref readonly var bh = ref tile.Buildings[b];
            ulong curMask = snap.CurCollapsedMasks[b];
            if (curMask != 0UL)
            {
                hasCollapsed = true;
            }
            ulong allZonesMask = bh.ZoneCount == 64 ? ulong.MaxValue : ((1UL << bh.ZoneCount) - 1UL);
            if ((curMask & allZonesMask) != allZonesMask)
            {
                allCollapsed = false;
            }

            ulong prevMask = appliedCollapsedMasks[b];
            bool bldgHasDecomp = tileHasDecompNow && snap.DecomposedBuildings is not null && snap.DecomposedBuildings.Contains(bh.BuildingId);
            bool bldgHadDecomp = appliedDecomposedBldgs is not null && appliedDecomposedBldgs.Contains(bh.BuildingId);

            if (curMask == prevMask && !bldgHasDecomp && !bldgHadDecomp)
            {
                continue;
            }

            ulong changed = curMask ^ prevMask;
            int srcICursor = unpacked.BldgIdxOffsets[b];
            for (int z = 0; z < bh.ZoneCount; z++)
            {
                int iCnt = tile.Slices[bh.FirstZoneSliceIndex + z].RenderIndexCount;
                bool zoneCollapsed = (curMask & (1UL << z)) != 0UL;
                bool zoneHasDecomp = bldgHasDecomp && snap.DecomposedZones is not null && snap.DecomposedZones.Contains((bh.BuildingId, (byte)z));

                if (iCnt > 0 && ((changed & (1UL << z)) != 0UL || zoneHasDecomp || bldgHadDecomp))
                {
                    int byteOff = srcICursor * stride;
                    int byteLen = iCnt * stride;
                    if (zoneCollapsed)
                    {
                        Array.Clear(liveIndexBytes, byteOff, byteLen);
                    }
                    else
                    {
                        Buffer.BlockCopy(snap.BaseIndexBytes, byteOff, liveIndexBytes, byteOff, byteLen);

                        if (zoneHasDecomp && recipe is not null)
                        {
                            var bldgZones = catalog.GetZonesForBuilding(bh.BuildingId);
                            if (z < bldgZones.Length && bldgZones[z].Kind == CgaZoneKind.FloorSlab)
                            {
                                // Clear intact slab triangles; emit intact quadrants as patch boxes while decomposed quadrants render via FortressBreachRenderer
                                Array.Clear(liveIndexBytes, byteOff, byteLen);
                                int slabPal = bldgZones[z].MaterialClass switch
                                {
                                    CgaMaterialClass.FortressStone => 1,
                                    CgaMaterialClass.Steel => 9,
                                    CgaMaterialClass.TimberOrGlass => 14,
                                    _ => 8,
                                };
                                var slabStyle = ConstructiveKitCatalog.ClassifyFacadeStyle(
                                    catalog.Buildings[bh.BuildingId].MicroZone,
                                    bldgZones[z].MaterialClass,
                                    slabPal);
                                Color slabColor = new Color(
                                    z / 255f,
                                    ConstructiveKitCatalog.PackPaletteColorG(slabPal, hasWindows: false, slabStyle),
                                    1f,
                                    bh.LocalSlot / 255f);
                                EmitIntactFloorSlabQuadPatches(
                                    catalog, snap, bh.BuildingId, (byte)z, in bldgZones[z], slabColor,
                                    patchPos!, patchNorm!, patchUv!, patchCol!, patchIdx!);
                            }
                            else if (catalog.TryGetConstructiveZoneData(bh.BuildingId, z, out var zoneData) &&
                                zoneData.Segments.Length > 0)
                            {
                                var segments = zoneData.Segments;
                                var segHasDecomp = new bool[segments.Length];
                                bool anySegDecomp = false;
                                for (int si = 0; si < segments.Length; si++)
                                {
                                    bool sd = snap.DecomposedSegs is not null && snap.DecomposedSegs.Contains((bh.BuildingId, (byte)z, (byte)si));
                                    segHasDecomp[si] = sd;
                                    if (sd) anySegDecomp = true;
                                }

                                if (anySegDecomp)
                                {
                                    int rTriCount = Math.Min(iCnt / 3, zoneData.RenderTriSegIndex.Length);
                                    for (int t = 0; t < rTriCount; t++)
                                    {
                                        int sIdx = zoneData.RenderTriSegIndex[t];
                                        if (sIdx >= 0 && segHasDecomp[sIdx])
                                        {
                                            Array.Clear(liveIndexBytes, (srcICursor + t * 3) * stride, 3 * stride);
                                        }
                                    }

                                    // Single-authority wall palette & AO resolution (properly offset by BldgVertOffsets[b])
                                    CgaMaterialClass zoneMat = z < bldgZones.Length ? bldgZones[z].MaterialClass : CgaMaterialClass.Masonry;
                                    catalog.ResolveZonePatchAppearance(
                                        unpacked,
                                        b,
                                        in bh,
                                        z,
                                        srcICursor,
                                        iCnt,
                                        zoneMat,
                                        out int baseWallPal,
                                        out var zoneColorRgba);
                                    Color zoneColor = new Color(zoneColorRgba.X, zoneColorRgba.Y, zoneColorRgba.Z, zoneColorRgba.W);
                                    bool hasGeoWinOpenings = z < bldgZones.Length && bldgZones[z].HasWindowOpenings;
                                    bool allowProcWinZone = z < bldgZones.Length &&
                                        catalog.SupportsZoneProceduralWindows(bh.BuildingId, (byte)z, in bldgZones[z]);

                                    EmitIntactSegmentPatchQuads(
                                        catalog,
                                        snap,
                                        recipe,
                                        bh.BuildingId,
                                        (byte)z,
                                        zoneData,
                                        segHasDecomp,
                                        zoneColor,
                                        baseWallPal,
                                        zoneMat,
                                        hasGeoWinOpenings,
                                        allowProcWinZone,
                                        patchPos!,
                                        patchNorm!,
                                        patchUv!,
                                        patchCol!,
                                        patchIdx!);
                                }
                            }
                        }
                    }

                    if (byteOff < minDirtyByte) minDirtyByte = byteOff;
                    if (byteOff + byteLen > maxDirtyByte) maxDirtyByte = byteOff + byteLen;
                }

                srcICursor += iCnt;
            }

            appliedCollapsedMasks[b] = curMask;
            if (bldgHasDecomp)
            {
                appliedDecomposedBldgs ??= new HashSet<ushort>();
                appliedDecomposedBldgs.Add(bh.BuildingId);
            }
            else if (bldgHadDecomp)
            {
                appliedDecomposedBldgs!.Remove(bh.BuildingId);
            }
        }

        return new StagedRcgaCollapsePatch
        {
            RenderVer = snap.RenderVer,
            HasCollapsed = hasCollapsed,
            AllCollapsed = allCollapsed,
            LiveIndexBytes = liveIndexBytes,
            MinDirtyByte = minDirtyByte,
            MaxDirtyByte = maxDirtyByte,
            AppliedCollapsedMasks = appliedCollapsedMasks,
            AppliedDecomposedBldgs = appliedDecomposedBldgs,
            NeedPatchRebuild = needPatchRebuild,
            PatchPos = needPatchRebuild && patchPos!.Count > 0 ? patchPos.ToArray() : null,
            PatchNorm = needPatchRebuild && patchNorm!.Count > 0 ? patchNorm.ToArray() : null,
            PatchUv = needPatchRebuild && patchUv!.Count > 0 ? patchUv.ToArray() : null,
            PatchCol = needPatchRebuild && patchCol!.Count > 0 ? patchCol.ToArray() : null,
            PatchIdx = needPatchRebuild && patchIdx!.Count > 0 ? patchIdx.ToArray() : null,
        };
    }

    private void ApplyStagedRcgaCollapsePatch(CityTileEntry entry, StagedRcgaCollapsePatch staged)
    {
        if (staged.LiveIndexBytes is not null)
        {
            entry.LiveIndexBytes = staged.LiveIndexBytes;
        }
        if (staged.AppliedCollapsedMasks is not null)
        {
            entry.AppliedCollapsedMasks = staged.AppliedCollapsedMasks;
        }
        entry.AppliedDecomposedBldgs = staged.AppliedDecomposedBldgs;

        if (entry.RcgaMesh is not null &&
            entry.LiveIndexBytes is not null &&
            staged.MaxDirtyByte > staged.MinDirtyByte)
        {
            RenderingServer.MeshSurfaceUpdateIndexRegion(
                entry.RcgaMesh.GetRid(),
                0,
                staged.MinDirtyByte,
                entry.LiveIndexBytes.AsSpan(staged.MinDirtyByte, staged.MaxDirtyByte - staged.MinDirtyByte));
        }

        if (staged.NeedPatchRebuild)
        {
            UpdateTilePatchMeshArrays(entry, staged.PatchPos, staged.PatchNorm, staged.PatchUv, staged.PatchCol, staged.PatchIdx);
        }
    }

    private void UpdateRcgaTileCollapseIndices(
        SionCityCatalog catalog,
        CityTileEntry entry,
        SionCityDestructionState? destruction,
        int renderVer,
        out bool hasCollapsed,
        out bool allCollapsed)
    {
        var snap = CaptureRcgaCollapsePatchSnapshot(catalog, entry, destruction, renderVer);
        if (snap is null)
        {
            hasCollapsed = false;
            allCollapsed = true;
            return;
        }
        var staged = BuildStagedRcgaCollapsePatch(catalog, snap);
        ApplyStagedRcgaCollapsePatch(entry, staged);
        hasCollapsed = staged.HasCollapsed;
        allCollapsed = staged.AllCollapsed;
    }

    private static void EmitIntactFloorSlabQuadPatches(
        SionCityCatalog catalog,
        RcgaCollapsePatchSnapshot snap,
        ushort buildingId,
        byte zoneIndex,
        in CgaZoneMeta slabZone,
        Color slabColor,
        List<Vector3> outPos,
        List<Vector3> outNorm,
        List<Vector2> outUv,
        List<Color> outCol,
        List<int> outIdx)
    {
        FloorSlabZoneGeometry slabGeom = catalog.GetFloorSlabGeometry(buildingId, zoneIndex);
        float spanX = MathF.Max(1e-3f, slabZone.BoundsMax.X - slabZone.BoundsMin.X);
        float spanZ = MathF.Max(1e-3f, slabZone.BoundsMax.Z - slabZone.BoundsMin.Z);
        var tmpVerts = new List<System.Numerics.Vector3>(48);
        var tmpNorms = new List<System.Numerics.Vector3>(48);
        var tmpIdx = new List<int>(64);

        for (byte q = 0; q < 4; q++)
        {
            var qKey = new WallCellKey(buildingId, zoneIndex, q, 0, 0, (byte)ConstructiveMemberKind.FloorSlabQuadrant);
            if (snap.DecomposedCellMissingCounts is not null && snap.DecomposedCellMissingCounts.ContainsKey(qKey))
            {
                continue;
            }
            tmpVerts.Clear();
            tmpNorms.Clear();
            tmpIdx.Clear();
            ConstructiveGeometryKernel.EmitClippedFloorSlabQuadMesh(
                in slabGeom, in slabZone, q, clockwiseOutward: true,
                tmpVerts, tmpNorms, tmpIdx);
            if (tmpIdx.Count == 0)
            {
                continue;
            }

            int baseV = outPos.Count;
            for (int i = 0; i < tmpVerts.Count; i++)
            {
                var p = tmpVerts[i];
                var n = tmpNorms[i];
                outPos.Add(new Vector3(p.X, p.Y, p.Z));
                outNorm.Add(new Vector3(n.X, n.Y, n.Z));
                outUv.Add(new Vector2((p.X - slabZone.BoundsMin.X) / spanX, (p.Z - slabZone.BoundsMin.Z) / spanZ));
                outCol.Add(slabColor);
            }
            for (int i = 0; i < tmpIdx.Count; i++)
            {
                outIdx.Add(baseV + tmpIdx[i]);
            }
        }
    }

    private static void EmitIntactSegmentPatchQuads(
        SionCityCatalog catalog,
        RcgaCollapsePatchSnapshot snap,
        WallAssemblyRecipe recipe,
        ushort buildingId,
        byte zoneIndex,
        SionCityCatalog.FortressWallZoneData zoneData,
        ReadOnlySpan<bool> segHasDecomp,
        Color zoneColor,
        int baseWallPal,
        CgaMaterialClass zoneMat,
        bool hasGeoWinOpenings,
        bool allowProcWinZone,
        List<Vector3> outPos,
        List<Vector3> outNorm,
        List<Vector2> outUv,
        List<Color> outCol,
        List<int> outIdx)
    {
        var segments = zoneData.Segments;
        var topo = catalog.GetConstructiveTopology(buildingId);
        float cw = recipe.CellWidthM;
        float ch = recipe.CellHeightM;
        Span<System.Numerics.Vector2> cellPoly = stackalloc System.Numerics.Vector2[8];
        Span<System.Numerics.Vector2> checkPoly = stackalloc System.Numerics.Vector2[8];

        for (int si = 0; si < segments.Length; si++)
        {
            if (!segHasDecomp[si])
            {
                continue;
            }

            ref readonly var seg = ref segments[si];
            var prof = catalog.ConstructiveProfiles[zoneData.ProfileIndices[si]];
            bool hasWinOvr = topo.TryGetWinOverride(zoneIndex, (byte)si, out _);
            float segVisYBot = catalog.GetSegmentVisYBot(in seg);
            var grid = SegmentCellGrid.ForSegment(in seg, in prof, hasWinOvr, segVisYBot, allowProcWinZone);
            grid.GetCellRange(in seg, out short uMinCell, out short uMaxCell, out short vMinCell, out short vMaxCell);

            // LOD1 procedural shader-wallpaper windows are retired; breached patch quads never set has_win=1.
            bool emitProcWinOuter = false;
            Color outerFaceColor = zoneColor;
            float segSpanU = MathF.Max(0.1f, seg.UMax - seg.UMin);
            float segSpanYClamped = MathF.Max(0.1f, seg.YTop - segVisYBot);
            int segStories = SegmentCellGrid.ComputeProceduralStoryCount(segSpanYClamped);
            float segUvYScale = (segStories * SegmentCellGrid.ProceduralStoryHeightM) / segSpanYClamped;

            bool peerMinDecomp = snap.AllQuoinPeersDecomposed is not null &&
                snap.AllQuoinPeersDecomposed.Contains((buildingId, zoneIndex, (byte)si, false));
            bool peerMaxDecomp = snap.AllQuoinPeersDecomposed is not null &&
                snap.AllQuoinPeersDecomposed.Contains((buildingId, zoneIndex, (byte)si, true));

            var nOut = new Vector3(seg.N_Out.X, seg.N_Out.Y, seg.N_Out.Z);
            var nIn = -nOut;
            var tU = new Vector3(seg.T_U.X, seg.T_U.Y, seg.T_U.Z);
            float negThick = -seg.WallThicknessM;

            bool IsCellIntact(in WallBaySegment s, short nCu, short nCv, Span<System.Numerics.Vector2> scratch, bool qMinAct, bool qMaxAct)
            {
                if (nCu < uMinCell || nCu > uMaxCell || nCv < vMinCell || nCv > vMaxCell)
                {
                    return false;
                }
                grid.GetCellBoundsY(in s, nCv, out float ny0, out float ny1);
                if (ny1 - ny0 < 0.02f)
                {
                    return false;
                }
                grid.GetCellBoundsU(nCu, out float nu0, out float nu1);
                int nIntChk = ConstructiveGeometryKernel.GetIntactCellUIntervals(in s, nu0, nu1, qMinAct, qMaxAct, out var ci0, out var ci1);
                bool hasAnyPoly = false;
                for (int ii = 0; ii < nIntChk; ii++)
                {
                    var iv = ii == 0 ? ci0 : ci1;
                    if (ConstructiveGeometryKernel.TryGetIntactCellCrossSectionForUInterval(in s, iv.X, iv.Y, scratch) >= 3)
                    {
                        hasAnyPoly = true;
                        break;
                    }
                }
                if (!hasAnyPoly)
                {
                    return false;
                }
                if (snap.DecomposedCellMissingCounts is null)
                {
                    return true;
                }
                return !snap.DecomposedCellMissingCounts.ContainsKey(new WallCellKey(buildingId, zoneIndex, (byte)si, nCu, nCv)) &&
                       !snap.DecomposedCellMissingCounts.ContainsKey(new WallCellKey(buildingId, zoneIndex, (byte)si, nCu, nCv, (byte)ConstructiveMemberKind.FramedWindowUnit));
            }

            for (short cv = vMinCell; cv <= vMaxCell; cv++)
            {
                grid.GetCellBoundsY(in seg, cv, out float y0, out float y1);
                if (y1 - y0 < 0.02f)
                {
                    continue;
                }

                grid.GetCellBoundsY(in seg, (short)(cv - 1), out float yBelow0, out float yBelow1);
                grid.GetCellBoundsY(in seg, (short)(cv + 1), out float yAbove0, out float yAbove1);
                bool quoinMinActive = HasAnyActiveQuoinInSnapshot(zoneData.QuoinIndicesMin[si], snap.ActiveQuoins, buildingId, y0, y1);
                bool quoinMaxActive = HasAnyActiveQuoinInSnapshot(zoneData.QuoinIndicesMax[si], snap.ActiveQuoins, buildingId, y0, y1);
                bool quoinMinBelow = (yBelow1 - yBelow0 >= 0.02f) && HasAnyActiveQuoinInSnapshot(zoneData.QuoinIndicesMin[si], snap.ActiveQuoins, buildingId, yBelow0, yBelow1);
                bool quoinMaxBelow = (yBelow1 - yBelow0 >= 0.02f) && HasAnyActiveQuoinInSnapshot(zoneData.QuoinIndicesMax[si], snap.ActiveQuoins, buildingId, yBelow0, yBelow1);
                bool quoinMinAbove = (yAbove1 - yAbove0 >= 0.02f) && HasAnyActiveQuoinInSnapshot(zoneData.QuoinIndicesMin[si], snap.ActiveQuoins, buildingId, yAbove0, yAbove1);
                bool quoinMaxAbove = (yAbove1 - yAbove0 >= 0.02f) && HasAnyActiveQuoinInSnapshot(zoneData.QuoinIndicesMax[si], snap.ActiveQuoins, buildingId, yAbove0, yAbove1);

                for (short cu = uMinCell; cu <= uMaxCell; cu++)
                {
                    var winKey = new WallCellKey(buildingId, zoneIndex, (byte)si, cu, cv, (byte)ConstructiveMemberKind.FramedWindowUnit);
                    if (snap.DecomposedCellMissingCounts is not null && snap.DecomposedCellMissingCounts.ContainsKey(winKey))
                    {
                        continue;
                    }

                    var cellKey = new WallCellKey(buildingId, zoneIndex, (byte)si, cu, cv);
                    if (snap.DecomposedCellMissingCounts is not null && snap.DecomposedCellMissingCounts.TryGetValue(cellKey, out int missingCount))
                    {
                        // Closing solid miter-end cap sub-segments for any breached cell overlapping an intact neighbor's seam
                        // (NEVER suppress an intact peer wall's miter cap!)
                        if (missingCount > 0)
                        {
                            if (zoneData.ShouldEmitMiterCapMin(si, segHasDecomp, peerMinDecomp) &&
                                SionCityCatalog.TryGetBreachedMiterCapSpan(in seg, isMaxEnd: false, cu, cw, out var minA, out var minB))
                            {
                                var vA0 = ToGd(seg.LocalToWorld(minA.X, y0, minA.Y));
                                var vB0 = ToGd(seg.LocalToWorld(minB.X, y0, minB.Y));
                                var vB1 = ToGd(seg.LocalToWorld(minB.X, y1, minB.Y));
                                var vA1 = ToGd(seg.LocalToWorld(minA.X, y1, minA.Y));
                                var chord = vB0 - vA0;
                                float chordLen = chord.Length();
                                var nCap = chord.Cross(Vector3.Up);
                                if (chordLen >= 0.02f && nCap.LengthSquared() > 1e-8f)
                                {
                                    nCap = nCap.Normalized();
                                    if (nCap.Dot(tU) < 0f) nCap = -nCap;
                                    AddPatchQuad(vA0, vB0, vB1, vA1, nCap, zoneColor, 0f, chordLen, y0, y1, cw, ch, outPos, outNorm, outUv, outCol, outIdx);
                                }
                            }
                            if (zoneData.ShouldEmitMiterCapMax(si, segHasDecomp, peerMaxDecomp) &&
                                SionCityCatalog.TryGetBreachedMiterCapSpan(in seg, isMaxEnd: true, cu, cw, out var maxA, out var maxB))
                            {
                                var vA0 = ToGd(seg.LocalToWorld(maxA.X, y0, maxA.Y));
                                var vB0 = ToGd(seg.LocalToWorld(maxB.X, y0, maxB.Y));
                                var vB1 = ToGd(seg.LocalToWorld(maxB.X, y1, maxB.Y));
                                var vA1 = ToGd(seg.LocalToWorld(maxA.X, y1, maxA.Y));
                                var chord = vB0 - vA0;
                                float chordLen = chord.Length();
                                var nCap = chord.Cross(Vector3.Up);
                                if (chordLen >= 0.02f && nCap.LengthSquared() > 1e-8f)
                                {
                                    nCap = nCap.Normalized();
                                    if (nCap.Dot(-tU) < 0f) nCap = -nCap;
                                    AddPatchQuad(vA0, vB0, vB1, vA1, nCap, zoneColor, 0f, chordLen, y0, y1, cw, ch, outPos, outNorm, outUv, outCol, outIdx);
                                }
                            }
                        }
                        continue;
                    }

                    // Exact trapezoidal/wedge intact cell prism(s) (100% shared geometry with Box3D & Core raycast),
                    // subtracting ONLY active quoin bands [UMin..UMin+0.62] / [UMax-0.62..UMax] so inner miter wedges stay intact.
                    grid.GetCellBoundsU(cu, out float cellU0, out float cellU1);
                    int nInt = ConstructiveGeometryKernel.GetIntactCellUIntervals(
                        in seg, cellU0, cellU1, quoinMinActive, quoinMaxActive, out var int0, out var int1);
                    if (nInt == 0)
                    {
                        continue;
                    }

                    bool leftIntact = IsCellIntact(in seg, (short)(cu - 1), cv, checkPoly, quoinMinActive, quoinMaxActive);
                    bool rightIntact = IsCellIntact(in seg, (short)(cu + 1), cv, checkPoly, quoinMinActive, quoinMaxActive);

                    for (int ii = 0; ii < nInt; ii++)
                    {
                        var iv = ii == 0 ? int0 : int1;
                        int polyCount = ConstructiveGeometryKernel.TryGetIntactCellCrossSectionForUInterval(in seg, iv.X, iv.Y, cellPoly);
                        if (polyCount < 3)
                        {
                            continue;
                        }

                        for (int ei = 0; ei < polyCount; ei++)
                        {
                            var a = cellPoly[ei];
                            var b = cellPoly[(ei + 1) % polyCount];
                            // Skip internal vertical faces shared between two adjacent intact cells (never skip quoin-clipped end caps!)
                            if (leftIntact && MathF.Abs(a.X - cellU0) < 1e-4f && MathF.Abs(b.X - cellU0) < 1e-4f)
                            {
                                continue;
                            }
                            if (rightIntact && MathF.Abs(a.X - cellU1) < 1e-4f && MathF.Abs(b.X - cellU1) < 1e-4f)
                            {
                                continue;
                            }

                            var vA0 = ToGd(seg.LocalToWorld(a.X, y0, a.Y));
                            var vB0 = ToGd(seg.LocalToWorld(b.X, y0, b.Y));
                            var vB1 = ToGd(seg.LocalToWorld(b.X, y1, b.Y));
                            var vA1 = ToGd(seg.LocalToWorld(a.X, y1, a.Y));
                            var chord = vA0 - vB0;
                            float edgeLen = chord.Length();
                            if (edgeLen < 0.01f)
                            {
                                continue;
                            }

                            bool isOuter = MathF.Abs(a.Y) < 1e-4f && MathF.Abs(b.Y) < 1e-4f;
                            bool isInner = MathF.Abs(a.Y - negThick) < 1e-4f && MathF.Abs(b.Y - negThick) < 1e-4f;
                            if (isOuter && emitProcWinOuter)
                            {
                                float uNorm0 = Math.Clamp((b.X - seg.UMin) / segSpanU, 0f, 1f) * prof.ProcWinCols;
                                float uNorm1 = Math.Clamp((a.X - seg.UMin) / segSpanU, 0f, 1f) * prof.ProcWinCols;
                                float vLoc0 = (y0 - segVisYBot) * segUvYScale;
                                float vLoc1 = (y1 - segVisYBot) * segUvYScale;
                                AddPatchQuadRawUv(vB0, vA0, vA1, vB1, nOut, outerFaceColor, uNorm0, uNorm1, vLoc0, vLoc1, outPos, outNorm, outUv, outCol, outIdx);
                                continue;
                            }

                            Vector3 nSide;
                            float uvU0, uvU1;
                            if (isOuter)
                            {
                                nSide = nOut;
                                uvU0 = b.X;
                                uvU1 = a.X;
                            }
                            else if (isInner)
                            {
                                nSide = nIn;
                                uvU0 = b.X;
                                uvU1 = a.X;
                            }
                            else
                            {
                                // Outward normal for CCW (u, d) edge A -> B is (dd, -du) in local (T_U, N_Out)
                                float du = b.X - a.X;
                                float dd = b.Y - a.Y;
                                var rawN = tU * dd - nOut * du;
                                if (rawN.LengthSquared() < 1e-8f)
                                {
                                    continue;
                                }
                                nSide = rawN.Normalized();
                                uvU0 = 0f;
                                uvU1 = edgeLen;
                            }

                            AddPatchQuad(vB0, vA0, vA1, vB1, nSide, zoneColor, uvU0, uvU1, y0, y1, cw, ch, outPos, outNorm, outUv, outCol, outIdx);
                        }

                        // Exposed -y Bottom Cap (only when cv - 1 is breached, outside segment, or quoin-clipped differently)
                        if (!IsCellIntact(in seg, cu, (short)(cv - 1), checkPoly, quoinMinBelow, quoinMaxBelow) ||
                            quoinMinBelow != quoinMinActive || quoinMaxBelow != quoinMaxActive)
                        {
                            AddPatchPolyCap(in seg, cellPoly, polyCount, y0, isTop: false, zoneColor, cw, ch, outPos, outNorm, outUv, outCol, outIdx);
                        }

                        // Exposed +y Top Cap (only when cv + 1 is breached, outside segment, or quoin-clipped differently)
                        if (!IsCellIntact(in seg, cu, (short)(cv + 1), checkPoly, quoinMinAbove, quoinMaxAbove) ||
                            quoinMinAbove != quoinMinActive || quoinMaxAbove != quoinMaxActive)
                        {
                            AddPatchPolyCap(in seg, cellPoly, polyCount, y1, isTop: true, zoneColor, cw, ch, outPos, outNorm, outUv, outCol, outIdx);
                        }
                    }
                }
            }
        }

        static void AddPatchPolyCap(
            in WallBaySegment seg,
            ReadOnlySpan<System.Numerics.Vector2> polyUD,
            int count,
            float y,
            bool isTop,
            Color col,
            float cw,
            float ch,
            List<Vector3> outPos,
            List<Vector3> outNorm,
            List<Vector2> outUv,
            List<Color> outCol,
            List<int> outIdx)
        {
            Vector3 n = isTop ? Vector3.Up : Vector3.Down;
            int b = outPos.Count;
            for (int i = 0; i < count; i++)
            {
                var p = polyUD[i];
                outPos.Add(ToGd(seg.LocalToWorld(p.X, y, p.Y)));
                outNorm.Add(n);
                outUv.Add(new Vector2(p.X / cw, p.Y / ch));
                outCol.Add(col);
            }
            // CCW outward top fan is (0, k+1, k) -> Godot CW front-face is (0, k, k+1)
            // CCW outward bottom fan is (0, k, k+1) -> Godot CW front-face is (0, k+1, k)
            for (int k = 1; k + 1 < count; k++)
            {
                if (isTop)
                {
                    outIdx.Add(b);
                    outIdx.Add(b + k);
                    outIdx.Add(b + k + 1);
                }
                else
                {
                    outIdx.Add(b);
                    outIdx.Add(b + k + 1);
                    outIdx.Add(b + k);
                }
            }
        }

        static Vector3 ToGd(System.Numerics.Vector3 v) => new(v.X, v.Y, v.Z);

        static void AddPatchQuad(
            Vector3 p00, Vector3 p10, Vector3 p11, Vector3 p01,
            Vector3 n, Color col,
            float u0, float u1, float y0, float y1, float cw, float ch,
            List<Vector3> outPos, List<Vector3> outNorm, List<Vector2> outUv, List<Color> outCol, List<int> outIdx) =>
            AddPatchQuadRawUv(p00, p10, p11, p01, n, col, u0 / cw, u1 / cw, -y0 / ch, -y1 / ch, outPos, outNorm, outUv, outCol, outIdx);

        static void AddPatchQuadRawUv(
            Vector3 p00, Vector3 p10, Vector3 p11, Vector3 p01,
            Vector3 n, Color col,
            float uvX0, float uvX1, float uvY0, float uvY1,
            List<Vector3> outPos, List<Vector3> outNorm, List<Vector2> outUv, List<Color> outCol, List<int> outIdx)
        {
            bool tri1Valid = (p11 - p00).Cross(p10 - p00).LengthSquared() > 1e-10f;
            bool tri2Valid = (p01 - p00).Cross(p11 - p00).LengthSquared() > 1e-10f;
            if (!tri1Valid && !tri2Valid)
            {
                return;
            }

            int b = outPos.Count;
            outPos.Add(p00);
            outPos.Add(p10);
            outPos.Add(p11);
            outPos.Add(p01);
            outNorm.Add(n);
            outNorm.Add(n);
            outNorm.Add(n);
            outNorm.Add(n);
            outUv.Add(new Vector2(uvX0, uvY0));
            outUv.Add(new Vector2(uvX1, uvY0));
            outUv.Add(new Vector2(uvX1, uvY1));
            outUv.Add(new Vector2(uvX0, uvY1));
            outCol.Add(col);
            outCol.Add(col);
            outCol.Add(col);
            outCol.Add(col);
            // CW front-face triangles for Godot cull_back (since T_U = Up x N_Out)
            if (tri1Valid)
            {
                outIdx.Add(b);
                outIdx.Add(b + 2);
                outIdx.Add(b + 1);
            }
            if (tri2Valid)
            {
                outIdx.Add(b);
                outIdx.Add(b + 3);
                outIdx.Add(b + 2);
            }
        }
    }

    private void UpdateTilePatchMeshArrays(
        CityTileEntry entry,
        Vector3[]? pos,
        Vector3[]? norm,
        Vector2[]? uv,
        Color[]? col,
        int[]? idx)
    {
        if (pos is null || norm is null || uv is null || col is null || idx is null || pos.Length == 0 || idx.Length == 0)
        {
            if (entry.PatchMesh is not null)
            {
                entry.PatchMesh.ClearSurfaces();
            }
            if (entry.PatchInstance is not null)
            {
                entry.PatchInstance.Visible = false;
            }
            return;
        }

        entry.PatchMesh ??= new ArrayMesh();
        entry.PatchMesh.ClearSurfaces();

        _reusableSurfaceArrays[(int)Mesh.ArrayType.Vertex] = pos;
        _reusableSurfaceArrays[(int)Mesh.ArrayType.Normal] = norm;
        _reusableSurfaceArrays[(int)Mesh.ArrayType.TexUV] = uv;
        _reusableSurfaceArrays[(int)Mesh.ArrayType.Color] = col;
        _reusableSurfaceArrays[(int)Mesh.ArrayType.Index] = idx;
        entry.PatchMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, _reusableSurfaceArrays);
        for (int s = 0; s < _reusableSurfaceArrays.Count; s++)
        {
            _reusableSurfaceArrays[s] = default;
        }

        if (entry.PatchInstance is null)
        {
            entry.PatchInstance = new MeshInstance3D
            {
                Name = $"CityTilePatch_{entry.Tx}_{entry.Tz}",
                Mesh = entry.PatchMesh,
                MaterialOverride = entry.Instance.MaterialOverride,
                CastShadow = entry.Instance.CastShadow,
                Visible = entry.Instance.Visible
            };
            AddChild(entry.PatchInstance);
        }
        else
        {
            entry.PatchInstance.Mesh = entry.PatchMesh;
            entry.PatchInstance.MaterialOverride = entry.Instance.MaterialOverride;
            entry.PatchInstance.CastShadow = entry.Instance.CastShadow;
            entry.PatchInstance.Visible = entry.Instance.Visible;
        }
    }

    private static float DistanceSqXzToAabb(float x, float z, Vector3 min, Vector3 max)
    {
        float dx = x < min.X ? min.X - x : (x > max.X ? x - max.X : 0f);
        float dz = z < min.Z ? min.Z - z : (z > max.Z ? z - max.Z : 0f);
        return dx * dx + dz * dz;
    }

    private void ClearBuilt()
    {
        _stagingGeneration = _stageQueue.CancelAndBumpGeneration();
        _damageWarmupFrames = 0;
        if (_damagePrewarmInstance is not null)
        {
            _damagePrewarmInstance.Visible = false;
        }
        for (int i = 0; i < _tiles.Count; i++)
        {
            var t = _tiles[i];
            if (IsInstanceValid(t.Instance))
            {
                t.Instance.QueueFree();
            }
            if (t.PatchInstance is not null && IsInstanceValid(t.PatchInstance))
            {
                t.PatchInstance.QueueFree();
            }
            if (t.KitInstances is not null)
            {
                for (int ki = 0; ki < t.KitInstances.Count; ki++)
                {
                    if (IsInstanceValid(t.KitInstances[ki]))
                    {
                        t.KitInstances[ki].QueueFree();
                    }
                }
            }
        }
        _tiles.Clear();
        _tileByIdx.Clear();
        IsBuilt = false;
        ActiveLod1TileCount = 0;
        ActiveLod2TileCount = 0;
        ActiveKitTileCount = 0;
        CulledTileCount = 0;
        LastFrameUploadCount = 0;
        LastFrameUploadMs = 0.0;
    }
}
