using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Streams 16x16 unified Sion ground TIN tiles from <c>ground_sion.rsgd</c> (all 16 surface
/// classes across the +-1536m basin, falling back to <c>streets_sion.rstr</c> only if Ground
/// is empty in synthetic tests; 1 MeshInstance3D per visible tile, <c>cull_back</c>).
/// </summary>
public partial class StreetRenderer : Node3D
{
    public const float RenderDistanceM = 4500f;
    public const float PreloadDistanceM = 4800f;
    public const int MaxUploadsPerFrame = 4;
    public const double MaxUploadBudgetMs = 2.0;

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
        public Texture? BoundSurfaceTex;
        public bool HasSurfaceTex;
        public Texture? BoundVegTex;
        public bool HasVegTex;
    }

    private readonly List<StreetTileEntry> _tiles = new(256);
    private readonly Dictionary<int, StreetTileEntry> _tileByIdx = new(256);
    private readonly SionAsyncTileStageQueue _stageQueue = new();
    private readonly Godot.Collections.Array _reusableArrays = CreateSurfaceTemplate();
    private long _stagingGeneration = 1;
    private Shader? _shader;
    private TerrainPbrAssets? _pbrAssets;
    private string? _builtForDir;
    private bool _useGroundCatalog;
    private Vector3 _lastCamPos = new(float.NaN, float.NaN, float.NaN);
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

    private static bool HasRenderableGroundOrStreets(SionMapData sionMap) =>
        sionMap.Ground.PopulatedTileCount > 0 || sionMap.Streets.PopulatedTileCount > 0;

    public void Sync(MatchState state, TerrainRenderer terrainRenderer, Vector3 camPos)
    {
        if (state.MapKind != ArenaMapKind.Sion || state.SionMap is null || !HasRenderableGroundOrStreets(state.SionMap))
        {
            Visible = false;
            return;
        }
        SyncInternal(state.SionMap, terrainRenderer, camPos);
    }

    public void SyncBackdrop(SionMapData sionMap, TerrainRenderer terrainRenderer, Vector3 camPos)
    {
        if (!HasRenderableGroundOrStreets(sionMap))
        {
            Visible = false;
            return;
        }
        SyncInternal(sionMap, terrainRenderer, camPos);
    }

    public void FlushVisibleTilesSync(MatchState state, TerrainRenderer terrainRenderer, Vector3 camPos)
    {
        if (state.MapKind != ArenaMapKind.Sion || state.SionMap is null || !HasRenderableGroundOrStreets(state.SionMap))
        {
            Visible = false;
            return;
        }
        FlushVisibleTilesSync(state.SionMap, terrainRenderer, camPos);
    }

    public void FlushVisibleTilesSync(SionMapData sionMap, TerrainRenderer terrainRenderer, Vector3 camPos)
    {
        if (!HasRenderableGroundOrStreets(sionMap))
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
        bool wantGround = sionMap.Ground.PopulatedTileCount > 0;
        if (!IsBuilt ||
            _useGroundCatalog != wantGround ||
            !string.Equals(_builtForDir, sionMap.DirectoryPath, StringComparison.OrdinalIgnoreCase))
        {
            BuildTileEntries(sionMap, wantGround);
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

        int dirtyRebakes = terrainRenderer.DirtyRebakes + terrainRenderer.BakedTileCount;
        bool moved = !_lastCamPos.IsFinite() || _lastCamPos.DistanceSquaredTo(camPos) >= 1.0f;
        if (!moved &&
            dirtyRebakes == _lastSyncedDirtyRebakes &&
            uploadedThisFrame == 0 &&
            !_hasUnloadedVisibleTile &&
            !_stageQueue.HasWork)
        {
            return;
        }
        _lastCamPos = camPos;
        _lastSyncedDirtyRebakes = dirtyRebakes;

        int active = 0;
        bool anyUnloadedVisible = false;

        for (int i = 0; i < _tiles.Count; i++)
        {
            var t = _tiles[i];
            float d2 = DistanceSqXzToTile(camPos.X, camPos.Z, t.Tx, t.Tz);
            if (!SynchronousStreaming && d2 <= preloadSq && t.Mesh is null)
            {
                if (_useGroundCatalog)
                {
                    _stageQueue.EnqueueGround(sionMap.Ground, t.Tx, t.Tz, t.TileIdx, d2);
                }
                else
                {
                    _stageQueue.EnqueueStreet(sionMap.Streets, t.Tx, t.Tz, t.TileIdx, d2);
                }
            }

            // Never rear-cone cull street tiles inside RenderDistanceM: 192m tiles have a 136m half-diagonal
            // that can enter wide-FOV/steep-pitch screen edges. Godot's GPU frustum culler handles per-tile visibility accurately.
            bool culled = d2 > cullSq;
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
                    var staged = _useGroundCatalog
                        ? SionTileMeshStaging.BuildGroundTile(sionMap.Ground, t.Tx, t.Tz)
                        : SionTileMeshStaging.BuildStreetTile(sionMap.Streets, t.Tx, t.Tz);
                    if (staged.IsEmpty)
                    {
                        t.Instance.Visible = false;
                        continue;
                    }
                    UploadStagedStreet(t, staged);
                }
                else
                {
                    if (_useGroundCatalog)
                    {
                        _stageQueue.EnqueueGround(sionMap.Ground, t.Tx, t.Tz, t.TileIdx, d2 * 0.25f);
                    }
                    else
                    {
                        _stageQueue.EnqueueStreet(sionMap.Streets, t.Tx, t.Tz, t.TileIdx, d2 * 0.25f);
                    }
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

            Texture? surfTex = terrainRenderer.SionSurfaceTex;
            bool hasSurfTex = surfTex is not null;
            if (!ReferenceEquals(t.BoundSurfaceTex, surfTex) || t.HasSurfaceTex != hasSurfTex)
            {
                if (surfTex is not null)
                {
                    t.Material.SetShaderParameter("base_surface_tex", surfTex);
                }
                t.Material.SetShaderParameter("has_surface_tex", hasSurfTex ? 1f : 0f);
                t.Material.SetShaderParameter("map_size", terrainRenderer.MapSizeMeters);
                t.BoundSurfaceTex = surfTex;
                t.HasSurfaceTex = hasSurfTex;
            }

            Texture? vegTex = terrainRenderer.SionVegDensityTex;
            bool hasVegTex = vegTex is not null;
            if (!ReferenceEquals(t.BoundVegTex, vegTex) || t.HasVegTex != hasVegTex)
            {
                if (vegTex is not null)
                {
                    t.Material.SetShaderParameter("veg_density_tex", vegTex);
                }
                t.Material.SetShaderParameter("has_veg_density", hasVegTex ? 1f : 0f);
                t.BoundVegTex = vegTex;
                t.HasVegTex = hasVegTex;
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

    private void BuildTileEntries(SionMapData sionMap, bool useGroundCatalog)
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

        _useGroundCatalog = useGroundCatalog;
        int tileGrid = useGroundCatalog ? SionGroundCatalog.TileGrid : SionStreetCatalog.TileGrid;
        for (int tz = 0; tz < tileGrid; tz++)
        {
            for (int tx = 0; tx < tileGrid; tx++)
            {
                bool hasTile = useGroundCatalog
                    ? sionMap.Ground.HasTile(tx, tz)
                    : sionMap.Streets.HasTile(tx, tz);
                if (!hasTile)
                {
                    continue;
                }
                int tileIdx = tz * tileGrid + tx;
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
        if (res.Generation != _stagingGeneration ||
            (res.Kind != SionTileStageKind.GroundRsgd && res.Kind != SionTileStageKind.StreetRstr))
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
        float minX = -SionGroundCatalog.ArenaHalfExtent + tx * SionGroundCatalog.TileSizeMeters;
        float maxX = minX + SionGroundCatalog.TileSizeMeters;
        float minZ = -SionGroundCatalog.ArenaHalfExtent + tz * SionGroundCatalog.TileSizeMeters;
        float maxZ = minZ + SionGroundCatalog.TileSizeMeters;
        float dx = x < minX ? minX - x : (x > maxX ? x - maxX : 0f);
        float dz = z < minZ ? minZ - z : (z > maxZ ? z - maxZ : 0f);
        return dx * dx + dz * dz;
    }
}
