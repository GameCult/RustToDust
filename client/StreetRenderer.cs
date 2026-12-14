using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Streams 16x16 curbed Swiss street, plaza, SBB rail, and Stade pitch marking tiles
/// from <c>streets_sion.rstr</c> (&lt;= 900m render distance, 1 MeshInstance3D per visible tile,
/// <c>cull_back</c>), binding <see cref="TerrainRenderer"/>'s per-tile delta textures so
/// combat craters deform and scorch urban pavement cleanly.
/// </summary>
public partial class StreetRenderer : Node3D
{
    public const float RenderDistanceM = 460f;
    public const float PreloadDistanceM = RenderDistanceM + 120f;
    public const int MaxUploadsPerFrame = 2;
    public const double MaxUploadBudgetMs = 1.5;
    private const float FrustumCullMinDistSq = 130f * 130f;
    private const float FrustumRearConeCosSq = 0.22f * 0.22f;

    private sealed class StreetTileEntry
    {
        public int Tx;
        public int Tz;
        public int TileIdx;
        public Vector3 BoundsMin;
        public Vector3 BoundsMax;
        public MeshInstance3D Instance = null!;
        public ShaderMaterial Material = null!;
        public ArrayMesh? Mesh;
        public Texture2D? BoundDeltaHeight;
        public Texture2D? BoundDeltaAlbedo;
        public Texture? BoundBaseDem;
        public bool HasBaseDem;
        public bool UniformsInitialized;
    }

    private readonly List<StreetTileEntry> _tiles = new(240);
    private readonly Dictionary<int, StreetTileEntry> _tileByIdx = new(256);
    private readonly SionAsyncTileStageQueue _stageQueue = new();
    private readonly Godot.Collections.Array _reusableArrays = CreateSurfaceTemplate();
    private long _stagingGeneration = 1;
    private Shader? _shader;
    private TerrainPbrAssets? _pbrAssets;
    private string? _builtForDir;
    private Vector3 _lastCamPos = new(float.NaN, float.NaN, float.NaN);
    private Vector2 _lastCamFwdXz = new(0f, 1f);
    private bool _lastCamConeActive;
    private int _lastSyncedDirtyRebakes = -1;
    private bool _hasUnloadedVisibleTile;

    public bool SynchronousStreaming { get; set; }
    public bool IsBuilt { get; private set; }
    public bool HasStreetPbr => _pbrAssets is not null && !_pbrAssets.IsFallback;
    public int StreetTileCount => _tiles.Count;
    public int ActiveTileCount { get; private set; }
    public int StagedUploadCount { get; private set; }
    public int LastFrameUploadCount { get; private set; }
    public double LastFrameUploadMs { get; private set; }
    public double MaxSingleUploadMs { get; private set; }
    public int PendingStageCount => _stageQueue.PendingCount + _stageQueue.ReadyCount;

    public override void _ExitTree()
    {
        _stageQueue.Dispose();
        base._ExitTree();
    }

    private static Godot.Collections.Array CreateSurfaceTemplate()
    {
        var arr = new Godot.Collections.Array();
        arr.Resize((int)Mesh.ArrayType.Max);
        return arr;
    }

    public void Sync(MatchState state, TerrainRenderer terrainRenderer, Vector3 camPos)
    {
        if (state.MapKind != ArenaMapKind.Sion || state.SionMap is null || state.SionMap.Streets.PopulatedTileCount == 0)
        {
            Visible = false;
            return;
        }
        SyncInternal(state.SionMap, terrainRenderer, camPos);
    }

    public void SyncBackdrop(SionMapData sionMap, TerrainRenderer terrainRenderer, Vector3 camPos)
    {
        if (sionMap.Streets.PopulatedTileCount == 0)
        {
            Visible = false;
            return;
        }
        SyncInternal(sionMap, terrainRenderer, camPos);
    }

    public void FlushVisibleTilesSync(MatchState state, TerrainRenderer terrainRenderer, Vector3 camPos)
    {
        if (state.MapKind != ArenaMapKind.Sion || state.SionMap is null || state.SionMap.Streets.PopulatedTileCount == 0)
        {
            Visible = false;
            return;
        }
        FlushVisibleTilesSync(state.SionMap, terrainRenderer, camPos);
    }

    public void FlushVisibleTilesSync(SionMapData sionMap, TerrainRenderer terrainRenderer, Vector3 camPos)
    {
        if (sionMap.Streets.PopulatedTileCount == 0)
        {
            Visible = false;
            return;
        }
        bool prev = SynchronousStreaming;
        SynchronousStreaming = true;
        _lastCamPos = new Vector3(float.NaN, float.NaN, float.NaN);
        try
        {
            SyncInternal(sionMap, terrainRenderer, camPos);
        }
        finally
        {
            SynchronousStreaming = prev;
        }
    }

    private void SyncInternal(SionMapData sionMap, TerrainRenderer terrainRenderer, Vector3 camPos)
    {
        _shader ??= GD.Load<Shader>("res://urban_street.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://urban_street.gdshader");
        _pbrAssets ??= TerrainPbrLibrary.LoadOrFallback();

        Visible = true;
        if (!IsBuilt || !string.Equals(_builtForDir, sionMap.DirectoryPath, StringComparison.OrdinalIgnoreCase))
        {
            BuildTileEntries(sionMap);
            _lastCamPos = new Vector3(float.NaN, float.NaN, float.NaN);
            _lastSyncedDirtyRebakes = -1;
            _hasUnloadedVisibleTile = true;
        }

        _stageQueue.NotifyCameraPosition(
            camPos.X,
            camPos.Z,
            (tx, tz, _) => DistanceSqXzToTile(camPos.X, camPos.Z, tx, tz));

        int maxUploads = SynchronousStreaming ? int.MaxValue : MaxUploadsPerFrame;
        double uploadBudgetMs = SynchronousStreaming ? 0.0 : MaxUploadBudgetMs;
        int uploadedThisFrame = _stageQueue.DrainBudgetedClosest(
            maxUploads,
            uploadBudgetMs,
            res => DistanceSqXzToTile(camPos.X, camPos.Z, res.Tx, res.Tz),
            CommitStagedStreet,
            out double uploadMs,
            out double maxSingleMs);
        LastFrameUploadCount = uploadedThisFrame;
        LastFrameUploadMs = uploadMs;
        StagedUploadCount += uploadedThisFrame;
        if (maxSingleMs > MaxSingleUploadMs)
        {
            MaxSingleUploadMs = maxSingleMs;
        }

        const float cullSq = RenderDistanceM * RenderDistanceM;
        const float preloadSq = PreloadDistanceM * PreloadDistanceM;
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

        int dirtyRebakes = terrainRenderer.DirtyRebakes + terrainRenderer.BakedTileCount;
        bool moved = !_lastCamPos.IsFinite() || _lastCamPos.DistanceSquaredTo(camPos) >= 1.0f;
        bool coneChanged = useCamCone != _lastCamConeActive;
        bool turned = useCamCone && (_lastCamFwdXz.X * camFwdXz.X + _lastCamFwdXz.Y * camFwdXz.Y) < 0.9994f;
        if (!moved && !coneChanged && !turned &&
            dirtyRebakes == _lastSyncedDirtyRebakes &&
            uploadedThisFrame == 0 &&
            !_hasUnloadedVisibleTile &&
            !_stageQueue.HasWork)
        {
            return;
        }
        _lastCamPos = camPos;
        _lastCamConeActive = useCamCone;
        _lastCamFwdXz = camFwdXz;
        _lastSyncedDirtyRebakes = dirtyRebakes;

        int active = 0;
        bool anyUnloadedVisible = false;
        const float halfTile = SionStreetCatalog.TileSizeMeters * 0.5f;

        for (int i = 0; i < _tiles.Count; i++)
        {
            var t = _tiles[i];
            float d2 = DistanceSqXzToTile(camPos.X, camPos.Z, t.Tx, t.Tz);
            if (!SynchronousStreaming && d2 <= preloadSq && t.Mesh is null)
            {
                _stageQueue.EnqueueStreet(sionMap.Streets, t.Tx, t.Tz, t.TileIdx, d2);
            }

            bool culled = d2 > cullSq;
            if (!culled && useCamCone && d2 > FrustumCullMinDistSq)
            {
                float cx = -SionStreetCatalog.ArenaHalfExtent + t.Tx * SionStreetCatalog.TileSizeMeters + halfTile;
                float cz = -SionStreetCatalog.ArenaHalfExtent + t.Tz * SionStreetCatalog.TileSizeMeters + halfTile;
                float dx = cx - camPos.X;
                float dz = cz - camPos.Z;
                float cDistSq = dx * dx + dz * dz;
                float dot = dx * camFwdXz.X + dz * camFwdXz.Y;
                if (dot < 0f && dot * dot > cDistSq * FrustumRearConeCosSq)
                {
                    culled = true;
                }
            }
            if (culled)
            {
                if (t.Instance.Visible)
                {
                    t.Instance.Visible = false;
                }
                continue;
            }

            if (t.Mesh is null)
            {
                if (SynchronousStreaming)
                {
                    var staged = SionTileMeshStaging.BuildStreetTile(sionMap.Streets, t.Tx, t.Tz);
                    if (staged.IsEmpty)
                    {
                        t.Instance.Visible = false;
                        continue;
                    }
                    UploadStagedStreet(t, staged);
                }
                else
                {
                    _stageQueue.EnqueueStreet(sionMap.Streets, t.Tx, t.Tz, t.TileIdx, d2 * 0.25f);
                    if (t.Instance.Visible)
                    {
                        t.Instance.Visible = false;
                    }
                    anyUnloadedVisible = true;
                    continue;
                }
            }

            if (t.Mesh is null || t.Mesh.GetSurfaceCount() == 0)
            {
                t.Instance.Visible = false;
                continue;
            }

            terrainRenderer.TryGetTileDeltaTextures(
                t.Tx, t.Tz,
                out Texture2D dhTex, out Texture2D daTex,
                out float ox, out float oz, out float tileSize);

            if (!t.UniformsInitialized)
            {
                t.Material.SetShaderParameter("tile_origin_x", ox);
                t.Material.SetShaderParameter("tile_origin_z", oz);
                t.Material.SetShaderParameter("tile_size", tileSize);
                t.Material.SetShaderParameter("inner_span", TerrainRenderer.InnerTexelSpan);
                t.Material.SetShaderParameter("tex_size", (float)TerrainRenderer.DeltaTexSize);
                t.Material.SetShaderParameter("gutter_center", TerrainRenderer.GutterCenterOffset);
                t.UniformsInitialized = true;
            }

            if (!ReferenceEquals(t.BoundDeltaHeight, dhTex))
            {
                t.Material.SetShaderParameter("delta_height_tex", dhTex);
                t.BoundDeltaHeight = dhTex;
            }
            if (!ReferenceEquals(t.BoundDeltaAlbedo, daTex))
            {
                t.Material.SetShaderParameter("delta_albedo_tex", daTex);
                t.BoundDeltaAlbedo = daTex;
            }
            Texture? demTex = terrainRenderer.SionDemTex;
            bool hasBaseDem = demTex is not null && terrainRenderer.SionDemGridRes > 1.5f && terrainRenderer.SionDemScaleSpan > 0f;
            Texture effectiveDem = demTex ?? terrainRenderer.ZeroDemTex;
            if (!ReferenceEquals(t.BoundBaseDem, effectiveDem) || t.HasBaseDem != hasBaseDem)
            {
                t.Material.SetShaderParameter("base_dem_tex", effectiveDem);
                t.Material.SetShaderParameter("has_base_dem", hasBaseDem ? 1f : 0f);
                if (hasBaseDem)
                {
                    t.Material.SetShaderParameter("dem_min_y", terrainRenderer.SionDemMinY);
                    t.Material.SetShaderParameter("dem_scale_span", terrainRenderer.SionDemScaleSpan);
                    t.Material.SetShaderParameter("dem_grid_res", terrainRenderer.SionDemGridRes);
                    t.Material.SetShaderParameter("map_size", terrainRenderer.MapSizeMeters);
                }
                t.BoundBaseDem = effectiveDem;
                t.HasBaseDem = hasBaseDem;
            }

            if (!t.Instance.Visible)
            {
                t.Instance.Visible = true;
            }
            active++;
        }

        _hasUnloadedVisibleTile = anyUnloadedVisible;
        ActiveTileCount = active;
    }

    private void BuildTileEntries(SionMapData sionMap)
    {
        _stagingGeneration = _stageQueue.CancelAndBumpGeneration();
        for (int i = 0; i < _tiles.Count; i++)
        {
            if (IsInstanceValid(_tiles[i].Instance))
            {
                _tiles[i].Instance.QueueFree();
            }
        }
        _tiles.Clear();
        _tileByIdx.Clear();

        var streets = sionMap.Streets;
        for (int tz = 0; tz < SionStreetCatalog.TileGrid; tz++)
        {
            for (int tx = 0; tx < SionStreetCatalog.TileGrid; tx++)
            {
                if (!streets.HasTile(tx, tz))
                {
                    continue;
                }
                int tileIdx = tz * SionStreetCatalog.TileGrid + tx;
                var mat = new ShaderMaterial { Shader = _shader };
                ApplyTerrainPbrParams(mat);
                var mi = new MeshInstance3D
                {
                    Name = $"StreetTile_{tx}_{tz}",
                    MaterialOverride = mat,
                    CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                    Visible = false
                };
                AddChild(mi);
                var entry = new StreetTileEntry
                {
                    Tx = tx,
                    Tz = tz,
                    TileIdx = tileIdx,
                    Instance = mi,
                    Material = mat
                };
                _tiles.Add(entry);
                _tileByIdx[tileIdx] = entry;
            }
        }

        _builtForDir = sionMap.DirectoryPath;
        IsBuilt = true;
        LastFrameUploadCount = 0;
        LastFrameUploadMs = 0.0;
    }

    private void CommitStagedStreet(SionTileStageResult res)
    {
        if (res.Generation != _stagingGeneration || res.Kind != SionTileStageKind.StreetRstr)
        {
            return;
        }
        if (res.Error is not null)
        {
            GD.PushWarning($"StreetRenderer: async stage failed for ({res.Tx},{res.Tz}): {res.Error.Message}");
            return;
        }
        if (!_tileByIdx.TryGetValue(res.TileIdx, out var entry) || entry.Mesh is not null)
        {
            return;
        }
        if (res.Payload is StagedStreetTile staged)
        {
            UploadStagedStreet(entry, staged);
        }
    }

    private void UploadStagedStreet(StreetTileEntry entry, StagedStreetTile staged)
    {
        if (staged.IsEmpty)
        {
            entry.Mesh = new ArrayMesh();
            return;
        }

        _reusableArrays[(int)Mesh.ArrayType.Vertex] = MemoryMarshal.Cast<System.Numerics.Vector3, Vector3>(staged.Positions).ToArray();
        _reusableArrays[(int)Mesh.ArrayType.Normal] = MemoryMarshal.Cast<System.Numerics.Vector3, Vector3>(staged.Normals).ToArray();
        _reusableArrays[(int)Mesh.ArrayType.TexUV] = MemoryMarshal.Cast<System.Numerics.Vector2, Vector2>(staged.Uvs).ToArray();
        _reusableArrays[(int)Mesh.ArrayType.Color] = MemoryMarshal.Cast<System.Numerics.Vector4, Color>(staged.ColorsRgba).ToArray();
        _reusableArrays[(int)Mesh.ArrayType.Index] = staged.CwIndices;

        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, _reusableArrays);
        for (int s = 0; s < _reusableArrays.Count; s++)
        {
            _reusableArrays[s] = default;
        }

        entry.Mesh = mesh;
        entry.BoundsMin = new Vector3(staged.BoundsMin.X, staged.BoundsMin.Y, staged.BoundsMin.Z);
        entry.BoundsMax = new Vector3(staged.BoundsMax.X, staged.BoundsMax.Y, staged.BoundsMax.Z);
        entry.Instance.Mesh = mesh;
        entry.Instance.CustomAabb = new Aabb(
            entry.BoundsMin - new Vector3(0.5f, 4.0f, 0.5f),
            (entry.BoundsMax - entry.BoundsMin) + new Vector3(1.0f, 8.0f, 1.0f));
    }

    private void ApplyTerrainPbrParams(ShaderMaterial mat)
    {
        if (_pbrAssets is null)
        {
            mat.SetShaderParameter("has_pbr_array", 0f);
            return;
        }
        mat.SetShaderParameter("pbr_albedo_tex", _pbrAssets.AlbedoArray);
        mat.SetShaderParameter("pbr_normal_tex", _pbrAssets.NormalArray);
        mat.SetShaderParameter("pbr_ormh_tex", _pbrAssets.OrmhArray);
        mat.SetShaderParameter("pbr_layer_means", _pbrAssets.LayerMeanLinearRgb);
        mat.SetShaderParameter("pbr_layer_scales", _pbrAssets.LayerWorldScales);
        mat.SetShaderParameter("has_pbr_array", 1f);
    }

    private static float DistanceSqXzToTile(float x, float z, int tx, int tz)
    {
        float minX = -SionStreetCatalog.ArenaHalfExtent + tx * SionStreetCatalog.TileSizeMeters;
        float maxX = minX + SionStreetCatalog.TileSizeMeters;
        float minZ = -SionStreetCatalog.ArenaHalfExtent + tz * SionStreetCatalog.TileSizeMeters;
        float maxZ = minZ + SionStreetCatalog.TileSizeMeters;
        float dx = x < minX ? minX - x : (x > maxX ? x - maxX : 0f);
        float dz = z < minZ ? minZ - z : (z > maxZ ? z - maxZ : 0f);
        return dx * dx + dz * dz;
    }
}
