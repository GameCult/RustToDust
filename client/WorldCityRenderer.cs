using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Destructible 16x16 Sion city renderer backed by RCGA v1 tiles (&lt;= 620m) and
/// merged single-surface LOD2 hulls (620..2200m), strictly <c>cull_back</c>.
/// Damaged zones receive procedural crack/soot overlays via a sparse 64x64 R8 mask
/// texture without rebuilding meshes; collapsed zones rebuild only the touched 192m tile.
/// </summary>
public partial class WorldCityRenderer : Node3D
{
    public const float Lod1DistanceM = 450f;
    public const float CullDistanceM = 1550f;
    public const float ShadowDistanceM = 180f;
    private const float FrustumCullMinDistSq = 135f * 135f;
    private const float FrustumShadowMinDistSq = 64f * 64f;
    private const float FrustumRearConeCosSq = 0.22f * 0.22f;

    private static readonly Dictionary<string, byte> MaterialNameToPaletteId = new(StringComparer.OrdinalIgnoreCase)
    {
        ["plinth_stone"] = 0,
        ["fortress_stone"] = 1,
        ["crepis_ochre"] = 2,
        ["crepis_cream"] = 3,
        ["crepis_venetian_red"] = 4,
        ["crepis_sage"] = 5,
        ["crepis_sand"] = 6,
        ["concrete_aggregate"] = 7,
        ["concrete_slab"] = 8,
        ["corrugated_steel"] = 9,
        ["stone_trim"] = 10,
        ["window_dark_glass"] = 11,
        ["shutter_green"] = 12,
        ["shutter_red"] = 13,
        ["shutter_brown"] = 14,
        ["roof_terracotta"] = 15,
        ["roof_lauzes"] = 16,
        ["roof_industrial"] = 17,
        ["interior_plaster"] = 18,
        ["scorched_stone"] = 19,
        ["galvanized_steel"] = 20,
        ["emissive_lamp"] = 21,
        ["stadium_turf"] = 22,
        ["cable_stay_steel"] = 23,
        ["bridge_asphalt"] = 24,
        ["dry_stone_wall"] = 25,
        ["sandstone_civic"] = 26,
        ["swiss_accent_yellow"] = 27,
        ["solar_panel"] = 28
    };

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
        public MeshInstance3D? ArticulationInstance;
        public ArrayMesh? RcgaMesh;
        public ArrayMesh? PatchMesh;
        public ArrayMesh? ArticulationMesh;
        public ArrayMesh? Lod2Mesh;
        public int BuiltRenderVer = -1;
        public int SyncedDamageVer = -1;
        public int ArticulationRenderVer = -1;
        public int ArticulationQualityTier = -1;
        public bool HasArticulationBuilt;
        public bool HasCollapsedZones;
        public bool AllCollapsed;
        public bool UsingNearMaterial;
        public Image? DamageImg;
        public ImageTexture? DamageTex;
        public ShaderMaterial? TileMaterial;
        public int IndexStrideBytes;
        public byte[]? BaseIndexBytes;
        public byte[]? LiveIndexBytes;
        public ulong[]? AppliedCollapsedMasks;
        public HashSet<ushort>? AppliedDecomposedBldgs;
    }

    private readonly List<CityTileEntry> _tiles = new(240);
    private readonly Godot.Collections.Array _reusableSurfaceArrays = CreateSurfaceArrayTemplate();
    private Shader? _shader;
    private Shader? _intactShader;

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
    private Texture? _demTex;
    private float _demMinY;
    private float _demScaleSpan;
    private float _demGridRes = 1f;
    private float _mapSize = 3072f;
    private string? _builtForDir;
    private SionCityDestructionState? _boundDestruction;

    public bool IsBuilt { get; private set; }
    public bool HasValereWallPbr => _valereAssets is not null;
    public bool HasBuildingPbr => _buildingPbrAssets is not null && !_buildingPbrAssets.IsFallback;
    public int BuildingTileCount => _tiles.Count;
    public int ActiveLod1TileCount { get; private set; }
    public int ActiveLod2TileCount { get; private set; }
    public int ActiveArticulationTileCount { get; private set; }
    public int CulledTileCount { get; private set; }
    public int TileRebuilds { get; private set; }
    public double LastRebuildMs { get; private set; }

    private float ArticulationDistanceM => _qualityTier switch
    {
        0 => 0f,     // Medium: off (shader bevels/sills only)
        2 => 240f,   // Ultra: 240m + 3D mullions/transoms
        _ => 140f    // High (GTX 1070 default): 140m sills/lintels/jambs/belts/plinths
    };

    public void ApplyGraphicsSettings(GraphicsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        int nextTier = Math.Clamp((int)settings.TerrainQuality, 0, 2);
        bool tierChanged = nextTier != _qualityTier;
        _qualityTier = nextTier;

        if (_intactMaterial is not null)
        {
            ApplyQualityParams(_intactMaterial);
        }
        if (_lod2Material is not null)
        {
            ApplyQualityParams(_lod2Material);
        }
        for (int i = 0; i < _tiles.Count; i++)
        {
            var t = _tiles[i];
            if (t.TileMaterial is { } mat)
            {
                ApplyQualityParams(mat);
            }
            if (tierChanged)
            {
                if (_qualityTier == 0)
                {
                    if (t.ArticulationInstance is not null && t.ArticulationInstance.Visible)
                    {
                        t.ArticulationInstance.Visible = false;
                    }
                }
                else
                {
                    t.HasArticulationBuilt = false;
                }
            }
        }
    }

    public void Sync(MatchState state, Vector3 camPos)
    {
        if (state.MapKind != ArenaMapKind.Sion || state.SionMap is null || state.SionMap.CityCatalog is null)
        {
            Visible = false;
            return;
        }
        SyncInternal(state.SionMap, state.SionCity, camPos);
    }

    public void SyncBackdrop(SionMapData sionMap, Vector3 camPos)
    {
        if (sionMap.CityCatalog is null)
        {
            Visible = false;
            return;
        }
        SyncInternal(sionMap, null, camPos);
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
        if (_lod2Material is not null)
        {
            ApplyDemParams(_lod2Material);
        }
        for (int i = 0; i < _tiles.Count; i++)
        {
            if (_tiles[i].TileMaterial is { } mat)
            {
                ApplyDemParams(mat);
            }
        }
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

        _intactMaterial = new ShaderMaterial { Shader = _intactShader };
        _intactMaterial.SetShaderParameter("is_lod2", false);
        ApplyDemParams(_intactMaterial);
        ApplyValereWallParams(_intactMaterial);
        ApplyBuildingPbrParams(_intactMaterial);
        ApplyQualityParams(_intactMaterial);

        _lod2Material = new ShaderMaterial { Shader = _intactShader };
        _lod2Material.SetShaderParameter("is_lod2", true);
        ApplyDemParams(_lod2Material);
        ApplyValereWallParams(_lod2Material);
        ApplyBuildingPbrParams(_lod2Material);
        ApplyQualityParams(_lod2Material);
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

    private void ApplyQualityParams(ShaderMaterial mat)
    {
        mat.SetShaderParameter("building_quality_tier", (float)_qualityTier);
    }

    private void SyncInternal(SionMapData sionMap, SionCityDestructionState? destruction, Vector3 camPos)
    {
        EnsureSharedShaderResources();
        Visible = true;

        if (!IsBuilt || !string.Equals(_builtForDir, sionMap.DirectoryPath, StringComparison.OrdinalIgnoreCase))
        {
            BuildTileEntries(sionMap);
        }

        if (!ReferenceEquals(_boundDestruction, destruction))
        {
            _boundDestruction = destruction;
            for (int i = 0; i < _tiles.Count; i++)
            {
                var t = _tiles[i];
                int curVer = destruction is not null ? destruction.TileRenderVersions[t.TileIdx] : 0;
                if (t.HasCollapsedZones || curVer != 0 || t.BuiltRenderVer != curVer)
                {
                    t.BuiltRenderVer = -1;
                    t.HasCollapsedZones = false;
                }
                t.SyncedDamageVer = -1;
                t.HasArticulationBuilt = false;
                t.ArticulationRenderVer = -1;
                t.UsingNearMaterial = false;
                t.Instance.MaterialOverride = _intactMaterial;
                if (t.PatchInstance is not null)
                {
                    t.PatchInstance.MaterialOverride = _intactMaterial;
                }
                if (t.ArticulationInstance is not null)
                {
                    t.ArticulationInstance.MaterialOverride = _intactMaterial;
                }
            }
        }

        const float lod1Sq = Lod1DistanceM * Lod1DistanceM;
        const float cullSq = CullDistanceM * CullDistanceM;
        const float shadowSq = ShadowDistanceM * ShadowDistanceM;
        float artDist = ArticulationDistanceM;
        float artSq = artDist * artDist;

        Vector2 camFwdXz = new(0f, 1f);
        bool useCamCone = false;
        var cam = GetViewport()?.GetCamera3D();
        if (cam is not null)
        {
            Vector3 fwd = -cam.GlobalTransform.Basis.Z;
            if (MathF.Abs(fwd.Y) <= 0.50f)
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
        int artCount = 0;
        int culledCount = 0;

        var catalog = sionMap.CityCatalog!;
        for (int i = 0; i < _tiles.Count; i++)
        {
            var t = _tiles[i];
            float d2 = DistanceSqXzToAabb(camPos.X, camPos.Z, t.BoundsMin, t.BoundsMax);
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
            if (d2 > cullSq || (rearCulled && (destruction is null || t.BuiltRenderVer == destruction.TileRenderVersions[t.TileIdx])))
            {
                if (t.Instance.Visible)
                {
                    t.Instance.Visible = false;
                }
                if (t.PatchInstance is not null && t.PatchInstance.Visible)
                {
                    t.PatchInstance.Visible = false;
                }
                if (t.ArticulationInstance is not null && t.ArticulationInstance.Visible)
                {
                    t.ArticulationInstance.Visible = false;
                }
                culledCount++;
                continue;
            }

            int curRenderVer = destruction is not null ? destruction.TileRenderVersions[t.TileIdx] : 0;
            int curDamageVer = destruction is not null ? destruction.TileDamageVersions[t.TileIdx] : 0;

            bool tileHasCollapse = destruction is not null &&
                (destruction.HasCollapsedBuildingsInTile(t.Tx, t.Tz) || destruction.HasDecomposedCellsInTile(t.Tx, t.Tz));
            bool needsRcgaRebuild = t.RcgaMesh is not null && t.BuiltRenderVer != curRenderVer;
            bool nearLod = d2 <= lod1Sq || t.HasCollapsedZones || tileHasCollapse || needsRcgaRebuild;

            if (nearLod)
            {
                if (t.RcgaMesh is null)
                {
                    long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    t.RcgaMesh = BuildInitialRcgaTileMesh(catalog, t, destruction, out bool hasCollapsed, out bool allCollapsed);
                    t.HasCollapsedZones = hasCollapsed;
                    t.AllCollapsed = allCollapsed;
                    t.BuiltRenderVer = curRenderVer;
                    if (curRenderVer > 0)
                    {
                        TileRebuilds++;
                        LastRebuildMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    }
                }
                else if (t.BuiltRenderVer != curRenderVer)
                {
                    long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    UpdateRcgaTileCollapseIndices(catalog, t, destruction, out bool hasCollapsed, out bool allCollapsed);
                    t.HasCollapsedZones = hasCollapsed;
                    t.AllCollapsed = allCollapsed;
                    t.BuiltRenderVer = curRenderVer;
                    TileRebuilds++;
                    LastRebuildMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                }

                if (t.RcgaMesh.GetSurfaceCount() == 0 || t.AllCollapsed)
                {
                    t.Instance.Visible = false;
                    if (t.PatchInstance is not null && t.PatchInstance.Visible)
                    {
                        t.PatchInstance.Visible = false;
                    }
                    if (t.ArticulationInstance is not null && t.ArticulationInstance.Visible)
                    {
                        t.ArticulationInstance.Visible = false;
                    }
                    continue;
                }

                if (!ReferenceEquals(t.Instance.Mesh, t.RcgaMesh))
                {
                    t.Instance.Mesh = t.RcgaMesh;
                }
                lod1Count++;

                if (destruction is not null && (curDamageVer != t.SyncedDamageVer || !t.UsingNearMaterial))
                {
                    UpdateTileDamageMaterial(catalog, t, destruction);
                    t.SyncedDamageVer = curDamageVer;
                    t.UsingNearMaterial = true;
                }
                else if (destruction is null && !ReferenceEquals(t.Instance.MaterialOverride, _intactMaterial))
                {
                    t.Instance.MaterialOverride = _intactMaterial;
                    t.UsingNearMaterial = false;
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

                bool wantArticulation = artDist > 1f && d2 <= artSq && !rearCulled;
                if (wantArticulation)
                {
                    if (!t.HasArticulationBuilt || t.ArticulationRenderVer != curRenderVer || t.ArticulationQualityTier != _qualityTier)
                    {
                        BuildTileArticulationMesh(sionMap, catalog, t, destruction, includeMullions: _qualityTier >= 2);
                        t.HasArticulationBuilt = true;
                        t.ArticulationRenderVer = curRenderVer;
                        t.ArticulationQualityTier = _qualityTier;
                    }
                    if (t.ArticulationInstance is not null)
                    {
                        bool showArt = t.ArticulationMesh is not null && t.ArticulationMesh.GetSurfaceCount() > 0;
                        if (t.ArticulationInstance.Visible != showArt)
                        {
                            t.ArticulationInstance.Visible = showArt;
                        }
                        if (showArt)
                        {
                            if (!ReferenceEquals(t.ArticulationInstance.MaterialOverride, t.Instance.MaterialOverride))
                            {
                                t.ArticulationInstance.MaterialOverride = t.Instance.MaterialOverride;
                            }
                            artCount++;
                        }
                    }
                }
                else if (t.ArticulationInstance is not null && t.ArticulationInstance.Visible)
                {
                    t.ArticulationInstance.Visible = false;
                }
            }
            else
            {
                if (t.PatchInstance is not null && t.PatchInstance.Visible)
                {
                    t.PatchInstance.Visible = false;
                }
                if (t.ArticulationInstance is not null && t.ArticulationInstance.Visible)
                {
                    t.ArticulationInstance.Visible = false;
                }
                t.Lod2Mesh ??= LoadMergedLod2Glb(t.Lod2Path);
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
            if (t.ArticulationInstance is not null && t.ArticulationInstance.CastShadow != desiredShadow)
            {
                t.ArticulationInstance.CastShadow = desiredShadow;
            }
        }

        ActiveLod1TileCount = lod1Count;
        ActiveLod2TileCount = lod2Count;
        ActiveArticulationTileCount = artCount;
        CulledTileCount = culledCount;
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

        _tiles.Add(new CityTileEntry
        {
            Tx = tx,
            Tz = tz,
            TileIdx = tz * SionCityCatalog.TileGrid + tx,
            CenterX = cx,
            CenterZ = cz,
            BoundsMin = bmin,
            BoundsMax = bmax,
            Lod2Path = lod2Path,
            Instance = mi
        });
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
            return;
        }

        if (t.DamageImg is null)
        {
            t.DamageImg = Image.CreateEmpty(64, 64, false, Image.Format.Rg8);
            t.DamageTex = ImageTexture.CreateFromImage(t.DamageImg);
            t.TileMaterial = new ShaderMaterial { Shader = _shader };
            t.TileMaterial.SetShaderParameter("damage_tex", t.DamageTex);
            t.TileMaterial.SetShaderParameter("has_damage_tex", 1f);
            t.TileMaterial.SetShaderParameter("is_lod2", false);
            ApplyDemParams(t.TileMaterial);
            ApplyValereWallParams(t.TileMaterial);
            ApplyBuildingPbrParams(t.TileMaterial);
            ApplyQualityParams(t.TileMaterial);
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
            int slotY = Math.Clamp((int)bm.LocalSlot, 0, 63);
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
        if (t.ArticulationInstance is not null)
        {
            t.ArticulationInstance.MaterialOverride = t.TileMaterial;
        }
    }

    private static int ResolveStratigraphyClass(in CgaBuildingMeta bm, in CgaZoneMeta zm)
    {
        if (zm.MaterialClass == CgaMaterialClass.Concrete ||
            zm.MaterialClass == CgaMaterialClass.Steel ||
            bm.MicroZone == CgaMicroZone.Ronquoz)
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
        if (bm.ArchStyle == CgaArchStyle.Industrial || bm.MicroZone == CgaMicroZone.Ronquoz)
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

    private ArrayMesh BuildInitialRcgaTileMesh(
        SionCityCatalog catalog,
        CityTileEntry entry,
        SionCityDestructionState? destruction,
        out bool hasCollapsed,
        out bool allCollapsed)
    {
        hasCollapsed = false;
        allCollapsed = true;
        var outMesh = new ArrayMesh();
        if (!catalog.TryGetTileGeometry(entry.Tx, entry.Tz, out var tile) || tile is null)
        {
            return outMesh;
        }

        var unpacked = tile.GetOrBuildUnpackedRenderTile();
        int vertCount = unpacked.Positions.Length;
        int idxCount = unpacked.CwBldgRelativeIndices.Length;
        if (vertCount == 0 || idxCount == 0)
        {
            return outMesh;
        }

        var baseIndices = new int[idxCount];
        tile.CopyFilteredRenderIndices(static _ => 0UL, baseIndices);

        var positions = MemoryMarshal.Cast<System.Numerics.Vector3, Vector3>(unpacked.Positions).ToArray();
        var norms = MemoryMarshal.Cast<System.Numerics.Vector3, Vector3>(unpacked.Normals).ToArray();
        var uvs = MemoryMarshal.Cast<System.Numerics.Vector2, Vector2>(unpacked.Uvs).ToArray();
        var colors = MemoryMarshal.Cast<System.Numerics.Vector4, Color>(unpacked.ColorsRgba).ToArray();
        ConstructiveGeometryKernel.PackTileProceduralWindowChannels(
            catalog, tile, unpacked, baseIndices,
            MemoryMarshal.Cast<Vector2, System.Numerics.Vector2>(uvs),
            MemoryMarshal.Cast<Color, System.Numerics.Vector4>(colors));

        _reusableSurfaceArrays[(int)Mesh.ArrayType.Vertex] = positions;
        _reusableSurfaceArrays[(int)Mesh.ArrayType.Normal] = norms;
        _reusableSurfaceArrays[(int)Mesh.ArrayType.TexUV] = uvs;
        _reusableSurfaceArrays[(int)Mesh.ArrayType.Color] = colors;
        _reusableSurfaceArrays[(int)Mesh.ArrayType.Index] = baseIndices;

        outMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, _reusableSurfaceArrays);
        outMesh.SurfaceSetMaterial(0, _intactMaterial);
        for (int s = 0; s < _reusableSurfaceArrays.Count; s++)
        {
            _reusableSurfaceArrays[s] = default;
        }

        int stride = (int)RenderingServer.MeshSurfaceGetFormatIndexStride(
            (RenderingServer.ArrayFormat)(ulong)outMesh.SurfaceGetFormat(0),
            vertCount);
        entry.IndexStrideBytes = stride;

        var baseBytes = new byte[idxCount * stride];
        if (stride == 2)
        {
            var dst16 = MemoryMarshal.Cast<byte, ushort>(baseBytes.AsSpan());
            for (int k = 0; k < idxCount; k++)
            {
                dst16[k] = (ushort)baseIndices[k];
            }
        }
        else
        {
            MemoryMarshal.Cast<int, byte>(baseIndices.AsSpan()).CopyTo(baseBytes.AsSpan());
        }

        entry.BaseIndexBytes = baseBytes;
        entry.LiveIndexBytes = (byte[])baseBytes.Clone();
        entry.AppliedCollapsedMasks = new ulong[tile.Buildings.Length];
        allCollapsed = false;

        if (destruction is not null)
        {
            entry.RcgaMesh = outMesh;
            UpdateRcgaTileCollapseIndices(catalog, entry, destruction, out hasCollapsed, out allCollapsed);
        }

        return outMesh;
    }

    private void UpdateRcgaTileCollapseIndices(
        SionCityCatalog catalog,
        CityTileEntry entry,
        SionCityDestructionState? destruction,
        out bool hasCollapsed,
        out bool allCollapsed)
    {
        hasCollapsed = false;
        allCollapsed = true;
        if (entry.RcgaMesh is null ||
            entry.RcgaMesh.GetSurfaceCount() == 0 ||
            entry.BaseIndexBytes is null ||
            entry.LiveIndexBytes is null ||
            entry.AppliedCollapsedMasks is null ||
            !catalog.TryGetTileGeometry(entry.Tx, entry.Tz, out var tile) ||
            tile is null)
        {
            return;
        }

        var unpacked = tile.GetOrBuildUnpackedRenderTile();
        int stride = entry.IndexStrideBytes;
        int minDirtyByte = int.MaxValue;
        int maxDirtyByte = 0;

        bool tileHasDecompNow = destruction is not null && destruction.HasDecomposedCellsInTile(entry.Tx, entry.Tz);
        bool hadTileDecompPrev = entry.AppliedDecomposedBldgs is { Count: > 0 };
        bool needPatchRebuild = tileHasDecompNow || hadTileDecompPrev;

        List<Vector3>? patchPos = needPatchRebuild ? new List<Vector3>(128) : null;
        List<Vector3>? patchNorm = needPatchRebuild ? new List<Vector3>(128) : null;
        List<Vector2>? patchUv = needPatchRebuild ? new List<Vector2>(128) : null;
        List<Color>? patchCol = needPatchRebuild ? new List<Color>(128) : null;
        List<int>? patchIdx = needPatchRebuild ? new List<int>(192) : null;
        WallAssemblyRecipe? recipe = tileHasDecompNow ? WallAssemblyRecipe.LoadValereOrThrow() : null;

        for (int b = 0; b < tile.Buildings.Length; b++)
        {
            ref readonly var bh = ref tile.Buildings[b];
            ulong curMask = destruction is not null ? destruction.GetCollapsedMask(bh.BuildingId) : 0UL;
            if (curMask != 0UL)
            {
                hasCollapsed = true;
            }
            ulong allZonesMask = bh.ZoneCount == 64 ? ulong.MaxValue : ((1UL << bh.ZoneCount) - 1UL);
            if ((curMask & allZonesMask) != allZonesMask)
            {
                allCollapsed = false;
            }

            ulong prevMask = entry.AppliedCollapsedMasks[b];
            bool bldgHasDecomp = tileHasDecompNow && destruction!.HasBuildingDecomposedCells(bh.BuildingId);
            bool bldgHadDecomp = entry.AppliedDecomposedBldgs is not null && entry.AppliedDecomposedBldgs.Contains(bh.BuildingId);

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
                bool zoneHasDecomp = bldgHasDecomp && destruction!.HasZoneDecomposedCells(bh.BuildingId, (byte)z);

                if (iCnt > 0 && ((changed & (1UL << z)) != 0UL || zoneHasDecomp || bldgHadDecomp))
                {
                    int byteOff = srcICursor * stride;
                    int byteLen = iCnt * stride;
                    if (zoneCollapsed)
                    {
                        Array.Clear(entry.LiveIndexBytes, byteOff, byteLen);
                    }
                    else
                    {
                        Buffer.BlockCopy(entry.BaseIndexBytes, byteOff, entry.LiveIndexBytes, byteOff, byteLen);

                        if (zoneHasDecomp && recipe is not null)
                        {
                            var bldgZones = catalog.GetZonesForBuilding(bh.BuildingId);
                            if (z < bldgZones.Length && bldgZones[z].Kind == CgaZoneKind.FloorSlab)
                            {
                                // Clear intact slab triangles; emit intact quadrants as patch boxes while decomposed quadrants render via FortressBreachRenderer
                                Array.Clear(entry.LiveIndexBytes, byteOff, byteLen);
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
                                    destruction!, bh.BuildingId, (byte)z, in bldgZones[z], slabColor,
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
                                    bool sd = destruction!.HasSegmentDecomposedCells(bh.BuildingId, (byte)z, (byte)si);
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
                                            Array.Clear(entry.LiveIndexBytes, (srcICursor + t * 3) * stride, 3 * stride);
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
                                        destruction!,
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

            entry.AppliedCollapsedMasks[b] = curMask;
            if (bldgHasDecomp)
            {
                entry.AppliedDecomposedBldgs ??= new HashSet<ushort>();
                entry.AppliedDecomposedBldgs.Add(bh.BuildingId);
            }
            else if (bldgHadDecomp)
            {
                entry.AppliedDecomposedBldgs!.Remove(bh.BuildingId);
            }
        }

        if (maxDirtyByte > minDirtyByte)
        {
            RenderingServer.MeshSurfaceUpdateIndexRegion(
                entry.RcgaMesh.GetRid(),
                0,
                minDirtyByte,
                entry.LiveIndexBytes.AsSpan(minDirtyByte, maxDirtyByte - minDirtyByte));
        }

        if (needPatchRebuild)
        {
            UpdateTilePatchMesh(entry, patchPos!, patchNorm!, patchUv!, patchCol!, patchIdx!);
        }
    }

    private static void EmitIntactFloorSlabQuadPatches(
        SionCityDestructionState destruction,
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
        for (byte q = 0; q < 4; q++)
        {
            var qKey = new WallCellKey(buildingId, zoneIndex, q, 0, 0, (byte)ConstructiveMemberKind.FloorSlabQuadrant);
            if (destruction.TryGetWallCellState(in qKey, out _))
            {
                continue;
            }
            ConstructiveGeometryKernel.GetFloorSlabQuadBounds(in slabZone, q, out var qMin, out var qMax);
            float x0 = qMin.X, y0 = qMin.Y, z0 = qMin.Z;
            float x1 = qMax.X, y1 = qMax.Y, z1 = qMax.Z;
            if (x1 - x0 < 0.05f || z1 - z0 < 0.05f) continue;

            var p000 = new Vector3(x0, y0, z0);
            var p100 = new Vector3(x1, y0, z0);
            var p101 = new Vector3(x1, y0, z1);
            var p001 = new Vector3(x0, y0, z1);
            var p010 = new Vector3(x0, y1, z0);
            var p110 = new Vector3(x1, y1, z0);
            var p111 = new Vector3(x1, y1, z1);
            var p011 = new Vector3(x0, y1, z1);

            static void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 n, Color col,
                List<Vector3> op, List<Vector3> on, List<Vector2> ou, List<Color> oc, List<int> oi)
            {
                int idx = op.Count;
                op.Add(a); op.Add(b); op.Add(c); op.Add(d);
                on.Add(n); on.Add(n); on.Add(n); on.Add(n);
                ou.Add(new Vector2(0, 0)); ou.Add(new Vector2(1, 0)); ou.Add(new Vector2(1, 1)); ou.Add(new Vector2(0, 1));
                oc.Add(col); oc.Add(col); oc.Add(col); oc.Add(col);
                oi.Add(idx); oi.Add(idx + 2); oi.Add(idx + 1);
                oi.Add(idx); oi.Add(idx + 3); oi.Add(idx + 2);
            }

            Quad(p010, p110, p111, p011, Vector3.Up, slabColor, outPos, outNorm, outUv, outCol, outIdx);
            Quad(p001, p101, p100, p000, Vector3.Down, slabColor, outPos, outNorm, outUv, outCol, outIdx);
            Quad(p000, p100, p110, p010, Vector3.Forward, slabColor, outPos, outNorm, outUv, outCol, outIdx);
            Quad(p101, p001, p011, p111, Vector3.Back, slabColor, outPos, outNorm, outUv, outCol, outIdx);
            Quad(p001, p000, p010, p011, Vector3.Left, slabColor, outPos, outNorm, outUv, outCol, outIdx);
            Quad(p100, p101, p111, p110, Vector3.Right, slabColor, outPos, outNorm, outUv, outCol, outIdx);
        }
    }

    private static void EmitIntactSegmentPatchQuads(
        SionCityCatalog catalog,
        SionCityDestructionState destruction,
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

            float segSpanU = seg.UMax - seg.UMin;
            float segSpanY = seg.YTop - segVisYBot;
            bool emitProcWinOuter = allowProcWinZone &&
                !hasGeoWinOpenings &&
                prof.ProcWinCols > 0 &&
                segSpanU >= 1.6f &&
                segSpanY >= SegmentCellGrid.MinProceduralWindowBayHeightM &&
                ConstructiveGeometryKernel.SupportsProceduralWindows((byte)baseWallPal, zoneMat);
            ConstructiveKitCatalog.UnpackPaletteColorG(zoneColor.G, out _, out _, out var patchFacadeStyle);
            Color outerFaceColor = emitProcWinOuter
                ? new Color(
                    zoneColor.R,
                    ConstructiveKitCatalog.PackPaletteColorG(baseWallPal, hasWindows: true, patchFacadeStyle),
                    MathF.Max(zoneColor.B, 0.90f),
                    zoneColor.A)
                : zoneColor;
            segSpanU = MathF.Max(0.1f, segSpanU);
            float segSpanYClamped = MathF.Max(0.1f, segSpanY);
            int segStories = SegmentCellGrid.ComputeProceduralStoryCount(segSpanYClamped);
            float segUvYScale = (segStories * SegmentCellGrid.ProceduralStoryHeightM) / segSpanYClamped;

            bool peerMinDecomp = zoneData.AreAllQuoinPeersDecomposedMin(si, destruction, buildingId, zoneIndex);
            bool peerMaxDecomp = zoneData.AreAllQuoinPeersDecomposedMax(si, destruction, buildingId, zoneIndex);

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
                return !destruction.DecomposedWallCells.ContainsKey(new WallCellKey(buildingId, zoneIndex, (byte)si, nCu, nCv)) &&
                       !destruction.DecomposedWallCells.ContainsKey(new WallCellKey(buildingId, zoneIndex, (byte)si, nCu, nCv, (byte)ConstructiveMemberKind.FramedWindowUnit));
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
                bool quoinMinActive = zoneData.HasAnyActiveQuoinMin(si, destruction, buildingId, y0, y1);
                bool quoinMaxActive = zoneData.HasAnyActiveQuoinMax(si, destruction, buildingId, y0, y1);
                bool quoinMinBelow = (yBelow1 - yBelow0 >= 0.02f) && zoneData.HasAnyActiveQuoinMin(si, destruction, buildingId, yBelow0, yBelow1);
                bool quoinMaxBelow = (yBelow1 - yBelow0 >= 0.02f) && zoneData.HasAnyActiveQuoinMax(si, destruction, buildingId, yBelow0, yBelow1);
                bool quoinMinAbove = (yAbove1 - yAbove0 >= 0.02f) && zoneData.HasAnyActiveQuoinMin(si, destruction, buildingId, yAbove0, yAbove1);
                bool quoinMaxAbove = (yAbove1 - yAbove0 >= 0.02f) && zoneData.HasAnyActiveQuoinMax(si, destruction, buildingId, yAbove0, yAbove1);

                for (short cu = uMinCell; cu <= uMaxCell; cu++)
                {
                    var winKey = new WallCellKey(buildingId, zoneIndex, (byte)si, cu, cv, (byte)ConstructiveMemberKind.FramedWindowUnit);
                    if (destruction.TryGetWallCellState(in winKey, out _))
                    {
                        continue;
                    }

                    var cellKey = new WallCellKey(buildingId, zoneIndex, (byte)si, cu, cv);
                    if (destruction.TryGetWallCellState(in cellKey, out var decompCell))
                    {
                        // Closing solid miter-end cap sub-segments for any breached cell overlapping an intact neighbor's seam
                        // (NEVER suppress an intact peer wall's miter cap!)
                        if (decompCell!.MissingCount > 0)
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

    private void UpdateTilePatchMesh(
        CityTileEntry entry,
        List<Vector3> pos,
        List<Vector3> norm,
        List<Vector2> uv,
        List<Color> col,
        List<int> idx)
    {
        if (pos.Count == 0 || idx.Count == 0)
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

        _reusableSurfaceArrays[(int)Mesh.ArrayType.Vertex] = pos.ToArray();
        _reusableSurfaceArrays[(int)Mesh.ArrayType.Normal] = norm.ToArray();
        _reusableSurfaceArrays[(int)Mesh.ArrayType.TexUV] = uv.ToArray();
        _reusableSurfaceArrays[(int)Mesh.ArrayType.Color] = col.ToArray();
        _reusableSurfaceArrays[(int)Mesh.ArrayType.Index] = idx.ToArray();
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

    private ArrayMesh LoadMergedLod2Glb(string glbPath)
    {
        var outMesh = new ArrayMesh();
        if (!File.Exists(glbPath))
        {
            return outMesh;
        }

        var doc = new GltfDocument();
        var state = new GltfState();
        if (doc.AppendFromFile(glbPath, state) != Error.Ok)
        {
            return outMesh;
        }

        Node? root = doc.GenerateScene(state);
        if (root is null)
        {
            return outMesh;
        }

        try
        {
            var pos = new List<Vector3>(1024);
            var norm = new List<Vector3>(1024);
            var uvs = new List<Vector2>(1024);
            var cols = new List<Color>(1024);
            var idx = new List<int>(2048);

            CollectLod2Meshes(root, Transform3D.Identity, pos, norm, uvs, cols, idx);
            if (pos.Count > 0 && idx.Count > 0)
            {
                var arrays = new Godot.Collections.Array();
                arrays.Resize((int)Mesh.ArrayType.Max);
                arrays[(int)Mesh.ArrayType.Vertex] = pos.ToArray();
                arrays[(int)Mesh.ArrayType.Normal] = norm.ToArray();
                arrays[(int)Mesh.ArrayType.TexUV] = uvs.ToArray();
                arrays[(int)Mesh.ArrayType.Color] = cols.ToArray();
                arrays[(int)Mesh.ArrayType.Index] = idx.ToArray();

                outMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
                outMesh.SurfaceSetMaterial(0, _lod2Material);
            }
            return outMesh;
        }
        finally
        {
            root.Free();
        }
    }

    private static void CollectLod2Meshes(
        Node node,
        Transform3D parentXf,
        List<Vector3> outPos,
        List<Vector3> outNorm,
        List<Vector2> outUv,
        List<Color> outCol,
        List<int> outIdx)
    {
        Transform3D xf = node is Node3D n3 ? parentXf * n3.Transform : parentXf;
        if (node is MeshInstance3D mi && mi.Mesh is not null)
        {
            Basis normalBasis = xf.Basis.Inverse().Transposed();
            int surfCount = mi.Mesh.GetSurfaceCount();
            for (int s = 0; s < surfCount; s++)
            {
                var arr = mi.Mesh.SurfaceGetArrays(s);
                if (arr.Count <= (int)Mesh.ArrayType.Vertex)
                {
                    continue;
                }
                Vector3[] posArr = arr[(int)Mesh.ArrayType.Vertex].AsVector3Array();
                if (posArr.Length == 0)
                {
                    continue;
                }
                Vector3[]? normArr = arr.Count > (int)Mesh.ArrayType.Normal && arr[(int)Mesh.ArrayType.Normal].VariantType == Variant.Type.PackedVector3Array
                    ? arr[(int)Mesh.ArrayType.Normal].AsVector3Array()
                    : null;
                int[]? idxArr = arr.Count > (int)Mesh.ArrayType.Index && arr[(int)Mesh.ArrayType.Index].VariantType == Variant.Type.PackedInt32Array
                    ? arr[(int)Mesh.ArrayType.Index].AsInt32Array()
                    : null;

                byte palId = ResolveLod2PaletteId(mi.Mesh.SurfaceGetMaterial(s));
                var lod2Style = palId switch
                {
                    9 or 20 or 23 => ConstructiveFacadeStyle.IndustrialSteel,
                    7 or 8 => ConstructiveFacadeStyle.VissigenConcrete,
                    0 or 1 or 10 or 19 or 25 or 26 => ConstructiveFacadeStyle.HeritageOldTown,
                    _ => ConstructiveFacadeStyle.SwissCrepis,
                };
                Color vCol = new(0f, ConstructiveKitCatalog.PackPaletteColorG(palId, hasWindows: false, lod2Style), 0.86f, 0f);
                int baseV = outPos.Count;

                for (int v = 0; v < posArr.Length; v++)
                {
                    outPos.Add(xf * posArr[v]);
                    Vector3 n = normArr is not null && v < normArr.Length
                        ? (normalBasis * normArr[v]).Normalized()
                        : Vector3.Up;
                    outNorm.Add(n);
                    outUv.Add(Vector2.Zero);
                    outCol.Add(vCol);
                }

                if (idxArr is not null && idxArr.Length > 0)
                {
                    for (int k = 0; k < idxArr.Length; k++)
                    {
                        outIdx.Add(baseV + idxArr[k]);
                    }
                }
                else
                {
                    for (int k = 0; k < posArr.Length; k++)
                    {
                        outIdx.Add(baseV + k);
                    }
                }
            }
        }

        for (int i = 0; i < node.GetChildCount(); i++)
        {
            CollectLod2Meshes(node.GetChild(i), xf, outPos, outNorm, outUv, outCol, outIdx);
        }
    }

    private static byte ResolveLod2PaletteId(Material? mat)
    {
        if (mat is not null && !string.IsNullOrWhiteSpace(mat.ResourceName) &&
            MaterialNameToPaletteId.TryGetValue(mat.ResourceName, out byte id))
        {
            return id;
        }
        return 6; // PAL_CREPIS_SAND fallback
    }

    private static float DistanceSqXzToAabb(float x, float z, Vector3 min, Vector3 max)
    {
        float dx = x < min.X ? min.X - x : (x > max.X ? x - max.X : 0f);
        float dz = z < min.Z ? min.Z - z : (z > max.Z ? z - max.Z : 0f);
        return dx * dx + dz * dz;
    }

    private void ClearBuilt()
    {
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
            if (t.ArticulationInstance is not null && IsInstanceValid(t.ArticulationInstance))
            {
                t.ArticulationInstance.QueueFree();
            }
        }
        _tiles.Clear();
        IsBuilt = false;
        ActiveLod1TileCount = 0;
        ActiveLod2TileCount = 0;
        ActiveArticulationTileCount = 0;
        CulledTileCount = 0;
    }

    /// <summary>
    /// Cut 19b-1: Runtime close-LOD 3D Facade Articulation (projecting stone sills, lintels,
    /// jamb reveals, story stringcourse belts, plinth water-table caps, and Ultra mullions/transoms).
    /// Derived 1:1 from <see cref="ConstructiveGeometryKernel.GetWindowAperturesForSegment"/>
    /// with zero disk bytes, zero Box3D bodies, and strict breach/collapse cell culling.
    /// </summary>
    private void BuildTileArticulationMesh(
        SionMapData sionMap,
        SionCityCatalog catalog,
        CityTileEntry entry,
        SionCityDestructionState? destruction,
        bool includeMullions)
    {
        if (!catalog.TryGetTileGeometry(entry.Tx, entry.Tz, out var tile) || tile is null)
        {
            ClearTileArticulationMesh(entry);
            return;
        }

        var pos = new List<Vector3>(2048);
        var norm = new List<Vector3>(2048);
        var uv = new List<Vector2>(2048);
        var col = new List<Color>(2048);
        var idx = new List<int>(4096);
        var apertures = new WindowApertureSpec[256];

        for (int bi = 0; bi < tile.Buildings.Length; bi++)
        {
            ref readonly var bh = ref tile.Buildings[bi];
            ushort buildingId = bh.BuildingId;
            var bm = catalog.Buildings[buildingId];
            if (!ConstructiveGeometryKernel.SupportsProceduralWindowsBuilding(bm.MicroZone, bm.ArchStyle))
            {
                continue;
            }

            ulong collapsedMask = destruction is not null ? destruction.GetCollapsedMask(buildingId) : 0UL;
            var zones = catalog.GetZonesForBuilding(buildingId);
            var topo = catalog.GetConstructiveTopology(buildingId);
            bool bldgHasDecomp = destruction is not null && destruction.HasBuildingDecomposedCells(buildingId);
            float slotA = Math.Clamp((int)bh.LocalSlot, 0, 63) / 255f;

            // Compute building wall vertical envelope and pitched-roof presence once for balcony/eave routing
            float bldgMinWallY = float.PositiveInfinity;
            float bldgMaxWallY = float.NegativeInfinity;
            bool bldgHasPitchedRoof = false;
            for (int zi = 0; zi < bh.ZoneCount && zi < zones.Length; zi++)
            {
                ref readonly var zc = ref zones[zi];
                if (zc.Kind == CgaZoneKind.WallBay)
                {
                    if (zc.BoundsMin.Y < bldgMinWallY) bldgMinWallY = zc.BoundsMin.Y;
                    if (zc.BoundsMax.Y > bldgMaxWallY) bldgMaxWallY = zc.BoundsMax.Y;
                }
                else if (zc.Kind == CgaZoneKind.RoofSegment && (zc.BoundsMax.Y - zc.BoundsMin.Y) > 0.65f)
                {
                    bldgHasPitchedRoof = true;
                }
            }
            bool bldgIsMultiStory = float.IsFinite(bldgMinWallY) && float.IsFinite(bldgMaxWallY) && (bldgMaxWallY - bldgMinWallY) >= 5.5f;

            for (int z = 0; z < bh.ZoneCount && z < zones.Length; z++)
            {
                if ((collapsedMask & (1UL << z)) != 0UL)
                {
                    continue;
                }
                ref readonly var zm = ref zones[z];
                if (!catalog.SupportsZoneProceduralWindows(buildingId, (byte)z, in zm))
                {
                    continue;
                }
                if (!catalog.TryGetConstructiveZoneData(buildingId, z, out var zData) || zData.Segments.Length == 0)
                {
                    continue;
                }

                byte zonePal = catalog.TryResolveZoneWallPaletteId(buildingId, (byte)z, out byte resolvedPal)
                    ? resolvedPal
                    : (zm.MaterialClass == CgaMaterialClass.Concrete ? (byte)7 : (byte)3);
                var facadeStyle = ConstructiveKitCatalog.ClassifyFacadeStyle(bm.MicroZone, zm.MaterialClass, zonePal);
                if (facadeStyle == ConstructiveFacadeStyle.IndustrialSteel)
                {
                    continue;
                }

                float zoneR = Math.Clamp(z, 0, 63) / 255f;
                float heritageStoneG = ConstructiveKitCatalog.PackPaletteColorG(10, false, ConstructiveFacadeStyle.HeritageOldTown);
                float crepisSillG = ConstructiveKitCatalog.PackPaletteColorG(18, false, ConstructiveFacadeStyle.SwissCrepis);
                float concSlabG = ConstructiveKitCatalog.PackPaletteColorG(7, false, ConstructiveFacadeStyle.VissigenConcrete);
                float darkTrimG = ConstructiveKitCatalog.PackPaletteColorG(8, false, ConstructiveFacadeStyle.VissigenConcrete);
                float railSteelG = ConstructiveKitCatalog.PackPaletteColorG(9, false, ConstructiveFacadeStyle.IndustrialSteel);
                float woodMullionG = ConstructiveKitCatalog.PackPaletteColorG(14, false, ConstructiveFacadeStyle.HeritageOldTown);

                var sillCol = new Color(zoneR, heritageStoneG, 0.92f, slotA);
                var lintelCol = new Color(zoneR, heritageStoneG, 0.90f, slotA);
                var jambCol = new Color(zoneR, heritageStoneG, 0.85f, slotA);
                var beltCol = new Color(zoneR, heritageStoneG, 0.88f, slotA);
                var plinthCol = new Color(zoneR, heritageStoneG, 0.82f, slotA);
                var mullionCol = new Color(zoneR, woodMullionG, 0.88f, slotA);

                var crepisSillCol = new Color(zoneR, crepisSillG, 0.96f, slotA);
                var crepisPlinthLipCol = new Color(zoneR, concSlabG, 0.86f, slotA);
                var balconySlabCol = new Color(zoneR, concSlabG, 0.92f, slotA);
                var balconyRailCol = new Color(zoneR, railSteelG, 0.72f, slotA);
                var eaveSoffitCol = new Color(zoneR, crepisSillG, 0.88f, slotA);
                var eaveFasciaCol = new Color(zoneR, darkTrimG, 0.82f, slotA);
                var modernSillCol = new Color(zoneR, darkTrimG, 0.86f, slotA);

                bool zoneDecomp = bldgHasDecomp && destruction!.HasZoneDecomposedCells(buildingId, (byte)z);
                for (int si = 0; si < zData.Segments.Length; si++)
                {
                    WallBaySegment seg = zData.Segments[si];
                    float segVisYBot = catalog.GetSegmentVisYBot(in seg);
                    float spanU = seg.UMax - seg.UMin;
                    float spanY = seg.YTop - segVisYBot;
                    if (spanU < 1.6f || spanY < SegmentCellGrid.MinProceduralWindowBayHeightM)
                    {
                        continue;
                    }

                    var prof = catalog.ConstructiveProfiles[zData.ProfileIndices[si]];
                    bool hasWinOvr = topo.TryGetWinOverride((byte)z, (byte)si, out var winOvr);
                    if (!hasWinOvr && prof.ProcWinCols == 0)
                    {
                        continue;
                    }

                    bool segDecomp = zoneDecomp && destruction!.HasSegmentDecomposedCells(buildingId, (byte)z, (byte)si);
                    var grid = SegmentCellGrid.ForSegment(in seg, in prof, hasWinOvr, segVisYBot, allowProceduralWindows: true);
                    float bldgTerrainY = segVisYBot - 0.75f;

                    bool IsSpanIntact(float u0, float u1, float y0, float y1)
                    {
                        if (!segDecomp)
                        {
                            return true;
                        }
                        if (u0 < seg.UMin + ConstructiveKitCatalog.CornerQuoinSpanM &&
                            zData.HasAnyActiveQuoinMin(si, destruction!, buildingId, y0, y1))
                        {
                            return false;
                        }
                        if (u1 > seg.UMax - ConstructiveKitCatalog.CornerQuoinSpanM &&
                            zData.HasAnyActiveQuoinMax(si, destruction!, buildingId, y0, y1))
                        {
                            return false;
                        }
                        short cuMin = grid.UToCell(u0 + 0.01f);
                        short cuMax = grid.UToCell(u1 - 0.01f);
                        short cvMin = grid.YToCell(y0 + 0.01f);
                        short cvMax = grid.YToCell(y1 - 0.01f);
                        for (short cv = cvMin; cv <= cvMax; cv++)
                        {
                            for (short cu = cuMin; cu <= cuMax; cu++)
                            {
                                if (IsCellDecomposed(destruction!, buildingId, (byte)z, (byte)si, cu, cv))
                                {
                                    return false;
                                }
                            }
                        }
                        return true;
                    }

                    void EmitHorizontalBand(float uStart, float uEnd, float y0, float y1, float d0, float d1, Color bandCol)
                    {
                        if (!segDecomp)
                        {
                            AddArticulationBox(in seg, uStart, uEnd, y0, y1, d0, d1, bandCol, pos, norm, uv, col, idx);
                            return;
                        }
                        grid.GetCellRange(in seg, out short minCu, out short maxCu, out _, out _);
                        for (short cu = minCu; cu <= maxCu; cu++)
                        {
                            grid.GetCellBoundsU(cu, out float cu0, out float cu1);
                            float s0 = MathF.Max(uStart, cu0);
                            float s1 = MathF.Min(uEnd, cu1);
                            if (s1 - s0 >= 0.15f && IsSpanIntact(s0, s1, y0, y1))
                            {
                                AddArticulationBox(in seg, s0, s1, y0, y1, d0, d1, bandCol, pos, norm, uv, col, idx);
                            }
                        }
                    }

                    int nStories = SegmentCellGrid.ComputeProceduralStoryCount(spanY);
                    int neededAp = Math.Max(256, prof.ProcWinCols * nStories);
                    if (apertures.Length < neededAp)
                    {
                        apertures = new WindowApertureSpec[neededAp];
                    }

                    // 1. Projecting Window Trim routed by ConstructiveFacadeStyle
                    int nWin = ConstructiveGeometryKernel.GetWindowAperturesForSegment(
                        in seg, in prof, hasWinOvr, in winOvr, apertures, bldgTerrainY, segVisYBot, allowProceduralWindows: true);
                    for (int wi = 0; wi < nWin; wi++)
                    {
                        ref readonly var ap = ref apertures[wi];
                        float wu0 = ap.U0;
                        float wu1 = ap.U1;
                        float wv0 = ap.Y0;
                        float wv1 = ap.Y1;
                        float sillY0 = ap.SillY0;
                        float lintelY1 = ap.LintelY1;

                        float trimU0 = MathF.Max(seg.UMin + 0.02f, wu0 - 0.08f);
                        float trimU1 = MathF.Min(seg.UMax - 0.02f, wu1 + 0.08f);
                        if (!IsSpanIntact(trimU0, trimU1, sillY0, lintelY1))
                        {
                            continue;
                        }

                        if (facadeStyle == ConstructiveFacadeStyle.HeritageOldTown)
                        {
                            // Heritage Old Town: full stone sills, moulded lintels, jamb reveals, and Ultra mullions
                            if (wv0 - sillY0 >= 0.04f && (wv0 - bldgTerrainY) >= 0.92f)
                            {
                                float sU0 = MathF.Max(seg.UMin + 0.02f, wu0 - 0.07f);
                                float sU1 = MathF.Min(seg.UMax - 0.02f, wu1 + 0.07f);
                                AddArticulationBox(in seg, sU0, sU1, sillY0, wv0, -0.015f, 0.095f, sillCol, pos, norm, uv, col, idx);
                            }

                            if (lintelY1 - wv1 >= 0.04f)
                            {
                                AddArticulationBox(in seg, trimU0, trimU1, wv1, lintelY1, -0.015f, 0.075f, lintelCol, pos, norm, uv, col, idx);
                            }

                            float visWv0 = MathF.Max(wv0, segVisYBot);
                            if (wv1 - visWv0 >= 0.20f)
                            {
                                float lj0 = MathF.Max(seg.UMin + 0.02f, wu0 - 0.075f);
                                if (wu0 - lj0 >= 0.025f)
                                {
                                    AddArticulationBox(in seg, lj0, wu0, visWv0, wv1, -0.015f, 0.055f, jambCol, pos, norm, uv, col, idx);
                                }
                                float rj1 = MathF.Min(seg.UMax - 0.02f, wu1 + 0.075f);
                                if (rj1 - wu1 >= 0.025f)
                                {
                                    AddArticulationBox(in seg, wu1, rj1, visWv0, wv1, -0.015f, 0.055f, jambCol, pos, norm, uv, col, idx);
                                }

                                if (includeMullions && (wu1 - wu0) >= 0.55f && (wv1 - visWv0) >= 0.55f)
                                {
                                    float uMid = 0.5f * (wu0 + wu1);
                                    AddArticulationBox(in seg, uMid - 0.02f, uMid + 0.02f, visWv0, wv1, -0.01f, 0.025f, mullionCol, pos, norm, uv, col, idx);
                                    float yTransom = wv0 + 0.66f * (wv1 - wv0);
                                    if (yTransom > visWv0 + 0.12f && yTransom < wv1 - 0.08f)
                                    {
                                        AddArticulationBox(in seg, wu0, wu1, yTransom - 0.02f, yTransom + 0.02f, -0.01f, 0.025f, mullionCol, pos, norm, uv, col, idx);
                                    }
                                }
                            }
                        }
                        else if (facadeStyle == ConstructiveFacadeStyle.SwissCrepis)
                        {
                            // 13 Rue des Rochers SwissCrepis: slim pale limestone sill ONLY (NO heavy stone lintels/jambs!)
                            float slimSillY0 = MathF.Max(segVisYBot + 0.02f, wv0 - 0.065f);
                            if (wv0 - slimSillY0 >= 0.03f)
                            {
                                float sU0 = MathF.Max(seg.UMin + 0.02f, wu0 - 0.035f);
                                float sU1 = MathF.Min(seg.UMax - 0.02f, wu1 + 0.035f);
                                AddArticulationBox(in seg, sU0, sU1, slimSillY0, wv0, -0.012f, 0.065f, crepisSillCol, pos, norm, uv, col, idx);
                            }
                        }
                        else if (facadeStyle == ConstructiveFacadeStyle.VissigenConcrete)
                        {
                            // VissigenConcrete: slim dark anodized concrete/metal sill ONLY (NO medieval stone surrounds!)
                            float slimSillY0 = MathF.Max(segVisYBot + 0.02f, wv0 - 0.055f);
                            if (wv0 - slimSillY0 >= 0.03f)
                            {
                                float sU0 = MathF.Max(seg.UMin + 0.02f, wu0 - 0.025f);
                                float sU1 = MathF.Min(seg.UMax - 0.02f, wu1 + 0.025f);
                                AddArticulationBox(in seg, sU0, sU1, slimSillY0, wv0, -0.012f, 0.055f, modernSillCol, pos, norm, uv, col, idx);
                            }
                        }
                    }

                    // 2. Style-specific facade articulation:
                    //    - HeritageOldTown: horizontal stone stringcourse belts + ground plinth cap
                    //    - SwissCrepis: cantilevered concrete balcony loggias on upper floors + overhanging roof eaves + subtle plinth lip
                    if (facadeStyle == ConstructiveFacadeStyle.HeritageOldTown && spanU >= 2.0f)
                    {
                        float beltU0 = seg.UMin + 0.02f;
                        float beltU1 = seg.UMax - 0.02f;
                        float effStoryH = spanY / nStories;
                        for (int sv = 1; sv < nStories; sv++)
                        {
                            float sy0 = segVisYBot + sv * effStoryH;
                            float sy1 = sy0 + 0.12f;
                            if (sy0 > bldgTerrainY + 1.25f && sy1 < seg.YTop - 0.25f)
                            {
                                EmitHorizontalBand(beltU0, beltU1, sy0, sy1, -0.015f, 0.070f, beltCol);
                            }
                        }

                        // Ground plinth water-table cap cleanly below row-0 windows at segVisYBot
                        float plY1 = segVisYBot;
                        float plY0 = segVisYBot - 0.12f;
                        if (plY0 >= seg.YBot + 0.02f && plY1 <= seg.YTop - 0.35f)
                        {
                            EmitHorizontalBand(beltU0, beltU1, plY0, plY1, -0.015f, 0.085f, plinthCol);
                        }
                    }
                    else if (facadeStyle == ConstructiveFacadeStyle.SwissCrepis)
                    {
                        // 2a. Clean ground plinth water-table lip strictly below segVisYBot (never overlaps ground windows)
                        if (spanU >= 2.0f && segVisYBot >= seg.YBot + 0.08f && segVisYBot <= seg.YTop - 0.35f)
                        {
                            EmitHorizontalBand(seg.UMin + 0.02f, seg.UMax - 0.02f, segVisYBot - 0.07f, segVisYBot, -0.010f, 0.042f, crepisPlinthLipCol);
                        }

                        // 2b. Cantilevered concrete balcony loggias with dark vertical metal pickets (13 Rue des Rochers)
                        bool isUpperFloor = bldgIsMultiStory && seg.YBot >= bldgMinWallY + 2.2f;
                        if (isUpperFloor && !hasWinOvr && prof.ProcWinCols >= 4 && spanU >= 6.5f)
                        {
                            // Building + face-direction hash so balconies stack vertically across upper floors on the same street elevation
                            int nxQ = (int)MathF.Round(seg.N_Out.X * 2f);
                            int nzQ = (int)MathF.Round(seg.N_Out.Z * 2f);
                            uint fh = (uint)(buildingId * 2654435761u ^ (uint)(nxQ + 7) * 2246822519u ^ (uint)(nzQ + 13) * 3266489917u);
                            fh ^= fh >> 16;
                            fh *= 2246822519u;
                            fh ^= fh >> 13;
                            if ((fh & 0xFF) < 122) // ~48% of eligible multi-story SwissCrepis street elevations
                            {
                                float colW = spanU / prof.ProcWinCols;
                                int balcCount = prof.ProcWinCols >= 8 ? 2 : 1;
                                for (int bk = 0; bk < balcCount; bk++)
                                {
                                    float bU0, bU1;
                                    if (balcCount == 1)
                                    {
                                        int cStart = 1;
                                        int cEnd = prof.ProcWinCols - 1;
                                        bU0 = seg.UMin + cStart * colW + 0.08f;
                                        bU1 = seg.UMin + cEnd * colW - 0.08f;
                                        float maxW = 7.6f;
                                        if (bU1 - bU0 > maxW)
                                        {
                                            float mid = 0.5f * (bU0 + bU1);
                                            bU0 = mid - maxW * 0.5f;
                                            bU1 = mid + maxW * 0.5f;
                                        }
                                    }
                                    else
                                    {
                                        int clusterCols = Math.Min(3, Math.Max(2, (prof.ProcWinCols - 3) / 2));
                                        int cStart = bk == 0 ? 1 : (prof.ProcWinCols - 1 - clusterCols);
                                        int cEnd = cStart + clusterCols;
                                        bU0 = seg.UMin + cStart * colW + 0.08f;
                                        bU1 = seg.UMin + cEnd * colW - 0.08f;
                                    }

                                    float balcW = bU1 - bU0;
                                    if (balcW < 2.2f)
                                    {
                                        continue;
                                    }

                                    float slabY0 = segVisYBot - 0.05f;
                                    float slabY1 = segVisYBot + 0.09f;
                                    float railTopY1 = slabY1 + 0.98f;
                                    if (railTopY1 > seg.YTop - 0.10f || !IsSpanIntact(bU0, bU1, slabY0, railTopY1))
                                    {
                                        continue;
                                    }

                                    // Neighbor-building clearance check (never clip across narrow alleys)
                                    var pLeft = seg.LocalToWorld(bU0, slabY1, 1.35f);
                                    var pMid = seg.LocalToWorld(0.5f * (bU0 + bU1), slabY1, 1.35f);
                                    var pRight = seg.LocalToWorld(bU1, slabY1, 1.35f);
                                    if (sionMap.IsInsideAnyBuildingXz(pLeft.X, pLeft.Z, 0.30f) ||
                                        sionMap.IsInsideAnyBuildingXz(pMid.X, pMid.Z, 0.30f) ||
                                        sionMap.IsInsideAnyBuildingXz(pRight.X, pRight.Z, 0.30f))
                                    {
                                        continue;
                                    }

                                    const float balcDepth = 1.05f;
                                    // Cantilevered concrete slab (0.14m thick x 1.05m deep)
                                    AddArticulationBox(in seg, bU0, bU1, slabY0, slabY1, -0.02f, balcDepth, balconySlabCol, pos, norm, uv, col, idx);
                                    // Front top handrail & lower rail bar
                                    AddArticulationBox(in seg, bU0, bU1, railTopY1 - 0.055f, railTopY1, balcDepth - 0.06f, balcDepth, balconyRailCol, pos, norm, uv, col, idx);
                                    AddArticulationBox(in seg, bU0, bU1, slabY1 + 0.05f, slabY1 + 0.09f, balcDepth - 0.05f, balcDepth - 0.01f, balconyRailCol, pos, norm, uv, col, idx);
                                    // Left & right return handrails + bottom bars
                                    AddArticulationBox(in seg, bU0, bU0 + 0.045f, railTopY1 - 0.055f, railTopY1, 0.0f, balcDepth, balconyRailCol, pos, norm, uv, col, idx);
                                    AddArticulationBox(in seg, bU1 - 0.045f, bU1, railTopY1 - 0.055f, railTopY1, 0.0f, balcDepth, balconyRailCol, pos, norm, uv, col, idx);
                                    AddArticulationBox(in seg, bU0, bU0 + 0.040f, slabY1 + 0.05f, slabY1 + 0.09f, 0.0f, balcDepth, balconyRailCol, pos, norm, uv, col, idx);
                                    AddArticulationBox(in seg, bU1 - 0.040f, bU1, slabY1 + 0.05f, slabY1 + 0.09f, 0.0f, balcDepth, balconyRailCol, pos, norm, uv, col, idx);
                                    // Corner posts + side return pickets
                                    AddArticulationBox(in seg, bU0, bU0 + 0.045f, slabY1, railTopY1, balcDepth - 0.055f, balcDepth, balconyRailCol, pos, norm, uv, col, idx);
                                    AddArticulationBox(in seg, bU1 - 0.045f, bU1, slabY1, railTopY1, balcDepth - 0.055f, balcDepth, balconyRailCol, pos, norm, uv, col, idx);
                                    AddArticulationBox(in seg, bU0, bU0 + 0.032f, slabY1 + 0.05f, railTopY1 - 0.05f, 0.48f, 0.52f, balconyRailCol, pos, norm, uv, col, idx);
                                    AddArticulationBox(in seg, bU1 - 0.032f, bU1, slabY1 + 0.05f, railTopY1 - 0.05f, 0.48f, 0.52f, balconyRailCol, pos, norm, uv, col, idx);
                                    // Slender vertical metal front pickets (~0.45m pitch)
                                    int nPickets = Math.Clamp((int)MathF.Round(balcW / 0.45f) - 1, 3, 18);
                                    float picketStep = balcW / (nPickets + 1);
                                    for (int pk = 1; pk <= nPickets; pk++)
                                    {
                                        float pu = bU0 + pk * picketStep;
                                        AddArticulationBox(in seg, pu - 0.016f, pu + 0.016f, slabY1 + 0.05f, railTopY1 - 0.05f, balcDepth - 0.045f, balcDepth - 0.015f, balconyRailCol, pos, norm, uv, col, idx);
                                    }
                                }
                            }
                        }

                        // 2c. ~0.55m overhanging roof eaves on top-floor pitched-roof SwissCrepis walls (13 Rue des Rochers)
                        bool isTopStoryWall = float.IsFinite(bldgMaxWallY) && seg.YTop >= bldgMaxWallY - 0.35f;
                        if (bldgHasPitchedRoof && isTopStoryWall && spanU >= 2.2f)
                        {
                            var eaveMid = seg.LocalToWorld(0.5f * (seg.UMin + seg.UMax), seg.YTop, 0.68f);
                            if (!sionMap.IsInsideAnyBuildingXz(eaveMid.X, eaveMid.Z, 0.25f))
                            {
                                float eU0 = seg.UMin - 0.08f;
                                float eU1 = seg.UMax + 0.08f;
                                EmitHorizontalBand(eU0, eU1, seg.YTop - 0.13f, seg.YTop + 0.04f, -0.02f, 0.55f, eaveSoffitCol);
                                EmitHorizontalBand(eU0, eU1, seg.YTop - 0.11f, seg.YTop + 0.05f, 0.52f, 0.58f, eaveFasciaCol);
                            }
                        }
                    }
                }
            }
        }

        if (pos.Count == 0 || idx.Count == 0)
        {
            ClearTileArticulationMesh(entry);
            return;
        }

        entry.ArticulationMesh ??= new ArrayMesh();
        entry.ArticulationMesh.ClearSurfaces();
        _reusableSurfaceArrays[(int)Mesh.ArrayType.Vertex] = pos.ToArray();
        _reusableSurfaceArrays[(int)Mesh.ArrayType.Normal] = norm.ToArray();
        _reusableSurfaceArrays[(int)Mesh.ArrayType.TexUV] = uv.ToArray();
        _reusableSurfaceArrays[(int)Mesh.ArrayType.Color] = col.ToArray();
        _reusableSurfaceArrays[(int)Mesh.ArrayType.Index] = idx.ToArray();
        entry.ArticulationMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, _reusableSurfaceArrays);
        for (int s = 0; s < _reusableSurfaceArrays.Count; s++)
        {
            _reusableSurfaceArrays[s] = default;
        }

        if (entry.ArticulationInstance is null)
        {
            entry.ArticulationInstance = new MeshInstance3D
            {
                Name = $"CityTileArticulation_{entry.Tx}_{entry.Tz}",
                Mesh = entry.ArticulationMesh,
                MaterialOverride = entry.Instance.MaterialOverride,
                CastShadow = entry.Instance.CastShadow,
                Visible = true
            };
            AddChild(entry.ArticulationInstance);
        }
        else
        {
            entry.ArticulationInstance.Mesh = entry.ArticulationMesh;
            entry.ArticulationInstance.MaterialOverride = entry.Instance.MaterialOverride;
            entry.ArticulationInstance.CastShadow = entry.Instance.CastShadow;
        }
    }

    private static void ClearTileArticulationMesh(CityTileEntry entry)
    {
        if (entry.ArticulationMesh is not null)
        {
            entry.ArticulationMesh.ClearSurfaces();
        }
        if (entry.ArticulationInstance is not null)
        {
            entry.ArticulationInstance.Visible = false;
        }
    }

    private static bool IsCellDecomposed(
        SionCityDestructionState destruction,
        ushort buildingId,
        byte zoneIndex,
        byte segIndex,
        short cu,
        short cv)
    {
        var wallKey = new WallCellKey(buildingId, zoneIndex, segIndex, cu, cv);
        if (destruction.TryGetWallCellState(in wallKey, out _))
        {
            return true;
        }
        var winKey = new WallCellKey(buildingId, zoneIndex, segIndex, cu, cv, (byte)ConstructiveMemberKind.FramedWindowUnit);
        return destruction.TryGetWallCellState(in winKey, out _);
    }

    /// <summary>
    /// Emits a 5-face (front, top, bottom, right, left; back hidden in wall) projecting
    /// architectural trim box in WallBaySegment local coordinates with exact Godot CW front-face winding.
    /// </summary>
    private static void AddArticulationBox(
        in WallBaySegment seg,
        float u0,
        float u1,
        float y0,
        float y1,
        float d0,
        float d1,
        Color color,
        List<Vector3> outPos,
        List<Vector3> outNorm,
        List<Vector2> outUv,
        List<Color> outCol,
        List<int> outIdx)
    {
        if (u1 - u0 < 0.01f || y1 - y0 < 0.01f || d1 - d0 < 0.005f)
        {
            return;
        }

        static Vector3 ToGd(System.Numerics.Vector3 v) => new(v.X, v.Y, v.Z);
        var p000 = ToGd(seg.LocalToWorld(u0, y0, d0));
        var p100 = ToGd(seg.LocalToWorld(u1, y0, d0));
        var p110 = ToGd(seg.LocalToWorld(u1, y1, d0));
        var p010 = ToGd(seg.LocalToWorld(u0, y1, d0));
        var p001 = ToGd(seg.LocalToWorld(u0, y0, d1));
        var p101 = ToGd(seg.LocalToWorld(u1, y0, d1));
        var p111 = ToGd(seg.LocalToWorld(u1, y1, d1));
        var p011 = ToGd(seg.LocalToWorld(u0, y1, d1));

        var nOut = new Vector3(seg.N_Out.X, seg.N_Out.Y, seg.N_Out.Z);
        var tU = new Vector3(seg.T_U.X, seg.T_U.Y, seg.T_U.Z);
        var nUp = Vector3.Up;
        var nDown = Vector3.Down;
        var nLeft = -tU;

        static void EmitQuad(
            Vector3 q0, Vector3 q1, Vector3 q2, Vector3 q3, Vector3 n, Color c,
            List<Vector3> op, List<Vector3> on, List<Vector2> ou, List<Color> oc, List<int> oi)
        {
            int b = op.Count;
            op.Add(q0); op.Add(q1); op.Add(q2); op.Add(q3);
            on.Add(n); on.Add(n); on.Add(n); on.Add(n);
            ou.Add(new Vector2(0f, 0f)); ou.Add(new Vector2(1f, 0f)); ou.Add(new Vector2(1f, 1f)); ou.Add(new Vector2(0f, 1f));
            oc.Add(c); oc.Add(c); oc.Add(c); oc.Add(c);
            oi.Add(b); oi.Add(b + 2); oi.Add(b + 1);
            oi.Add(b); oi.Add(b + 3); oi.Add(b + 2);
        }

        // Front (+N_Out)
        EmitQuad(p001, p101, p111, p011, nOut, color, outPos, outNorm, outUv, outCol, outIdx);
        // Top (+Up)
        EmitQuad(p011, p111, p110, p010, nUp, color, outPos, outNorm, outUv, outCol, outIdx);
        // Bottom (-Up)
        EmitQuad(p000, p100, p101, p001, nDown, color, outPos, outNorm, outUv, outCol, outIdx);
        // Right (+T_U)
        EmitQuad(p101, p100, p110, p111, tU, color, outPos, outNorm, outUv, outCol, outIdx);
        // Left (-T_U)
        EmitQuad(p000, p001, p011, p010, nLeft, color, outPos, outNorm, outUv, outCol, outIdx);
    }
}
