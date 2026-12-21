using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Maintains per-tile conservative <see cref="OccluderInstance3D"/> / <see cref="ArrayOccluder3D"/>
/// volumes for Sion city blocks. Rebuilds a tile's occluder only when its destruction or
/// damage version changes (zero per-frame allocations), and tears down to 0 occluders on Desert
/// or map unload.
/// </summary>
public partial class SionTileOccluderRenderer : Node3D
{
    public const int MaxOccluderUploadsPerFrame = 1;
    private const float CullHysteresisM = 32f;

    private sealed class TileOccluderEntry
    {
        public int Tx;
        public int Tz;
        public int TileIdx;
        public System.Numerics.Vector3 BoundsMin;
        public System.Numerics.Vector3 BoundsMax;
        public OccluderInstance3D? Instance;
        public ArrayOccluder3D? ArrayOccluder;
        public int BuiltDestructionVer = -1;
        public int BuiltDamageVer = -1;
        public int TriangleCount;
        public bool WasActive;
    }

    private readonly List<TileOccluderEntry> _tiles = new(240);
    private readonly Dictionary<int, TileOccluderEntry> _tileByIdx = new(256);
    private WorldLodBudget _lodBudget = GraphicsSettings.GetWorldLodBudget(TerrainQuality.High);
    private string? _builtFingerprint;
    private SionCityDestructionState? _boundDestruction;
    private WorldCityRenderer? _boundWorldCity;
    private WorldCityRenderer? _resolvedWorldCity;

    public bool SynchronousStreaming { get; set; }
    public bool IsBuilt { get; private set; }
    public int TileCount => _tiles.Count;
    public int TotalOccluderCount { get; private set; }
    public int ActiveOccluderCount { get; private set; }
    public int ActiveTriangleCount { get; private set; }
    public int TileRebuilds { get; private set; }
    public int LastFrameOccluderUploads { get; private set; }
    public double LastFrameUploadMs { get; private set; }

    public void BindWorldCityRenderer(WorldCityRenderer? worldCity)
    {
        _boundWorldCity = worldCity;
        _resolvedWorldCity = worldCity;
    }

    private WorldCityRenderer? ResolveWorldCityRenderer()
    {
        if (_boundWorldCity is not null && IsInstanceValid(_boundWorldCity))
        {
            return _boundWorldCity;
        }
        if (_resolvedWorldCity is not null && IsInstanceValid(_resolvedWorldCity))
        {
            return _resolvedWorldCity;
        }
        _resolvedWorldCity = GetParent()?.GetNodeOrNull<WorldCityRenderer>("WorldCity");
        return _resolvedWorldCity;
    }

    public override void _ExitTree()
    {
        ClearBuilt();
        base._ExitTree();
    }

    public void ApplyGraphicsSettings(GraphicsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _lodBudget = GraphicsSettings.GetWorldLodBudget(settings.TerrainQuality);
    }

    public void Sync(MatchState state, Vector3 camPos)
    {
        if (state.MapKind != ArenaMapKind.Sion || state.SionMap?.CityCatalog is null)
        {
            Unload();
            return;
        }

        SyncInternal(state.SionMap, state.SionCity, camPos);
    }

    public void SyncBackdrop(SionMapData? sionMap, Vector3 camPos)
    {
        if (sionMap?.CityCatalog is null)
        {
            Unload();
            return;
        }

        SyncInternal(sionMap, destruction: null, camPos);
    }

    public void Unload()
    {
        if (_tiles.Count > 0 || IsBuilt || Visible)
        {
            ClearBuilt();
        }
        Visible = false;
    }

    private void SyncInternal(SionMapData sionMap, SionCityDestructionState? destruction, Vector3 camPos)
    {
        SionCityCatalog catalog = sionMap.CityCatalog!;
        Visible = true;

        if (!IsBuilt || !string.Equals(_builtFingerprint, catalog.AssetFingerprint, StringComparison.Ordinal))
        {
            BuildEntries(sionMap, catalog);
        }

        bool destructionChanged = !ReferenceEquals(_boundDestruction, destruction);
        if (destructionChanged)
        {
            bool swappedNonNull = _boundDestruction is not null && destruction is not null;
            _boundDestruction = destruction;
            for (int i = 0; i < _tiles.Count; i++)
            {
                TileOccluderEntry entry = _tiles[i];
                int curDestructionVer = destruction is not null ? destruction.TileRenderVersions[entry.TileIdx] : 0;
                int curDamageVer = destruction is not null ? destruction.TileDamageVersions[entry.TileIdx] : 0;
                if (swappedNonNull ||
                    entry.BuiltDestructionVer != curDestructionVer ||
                    entry.BuiltDamageVer != curDamageVer)
                {
                    entry.BuiltDestructionVer = -1;
                    entry.BuiltDamageVer = -1;
                }
            }
        }

        float enterDist = _lodBudget.CityCullM;
        float exitDist = enterDist + CullHysteresisM;
        float enterSq = enterDist * enterDist;
        float exitSq = exitDist * exitDist;

        int totalCount = 0;
        int activeCount = 0;
        int activeTris = 0;

        WorldCityRenderer? worldCity = ResolveWorldCityRenderer();
        bool syncMode = SynchronousStreaming || worldCity is null || worldCity.SynchronousStreaming;
        SionAsyncTileStageQueue? stageQueue = syncMode ? null : worldCity?.StageQueue;

        int uploadsThisFrame = 0;
        double uploadMs = 0.0;
        if (stageQueue is not null)
        {
            uploadsThisFrame = stageQueue.DrainBudgetedClosest(
                MaxOccluderUploadsPerFrame,
                maxBudgetMs: 0.0,
                res => _tileByIdx.TryGetValue(res.TileIdx, out var te)
                    ? DistanceSqXzToAabb(camPos.X, camPos.Z, te.BoundsMin, te.BoundsMax)
                    : float.PositiveInfinity,
                res => CommitStagedOccluder(res, destruction),
                out uploadMs,
                out _,
                canCommit: res => res.Kind == SionTileStageKind.Occluder);
        }

        for (int i = 0; i < _tiles.Count; i++)
        {
            TileOccluderEntry entry = _tiles[i];
            float d2 = DistanceSqXzToAabb(camPos.X, camPos.Z, entry.BoundsMin, entry.BoundsMax);
            bool cityReady = worldCity is null || worldCity.HasTileVisibleGeometry(entry.TileIdx);
            bool isActive = cityReady && d2 <= (entry.WasActive ? exitSq : enterSq);
            entry.WasActive = isActive;

            int curDestructionVer = destruction is not null ? destruction.TileRenderVersions[entry.TileIdx] : 0;
            int curDamageVer = destruction is not null ? destruction.TileDamageVersions[entry.TileIdx] : 0;
            bool isDirty = entry.BuiltDestructionVer != curDestructionVer || entry.BuiltDamageVer != curDamageVer;

            if (isActive && isDirty)
            {
                if (syncMode || stageQueue is null)
                {
                    RebuildTile(catalog, entry, destruction, curDestructionVer, curDamageVer);
                    uploadsThisFrame++;
                    isDirty = false;
                }
                else if (stageQueue.CanEnqueue(SionTileStageKind.Occluder, entry.TileIdx, curDestructionVer, curDamageVer))
                {
                    var snapshot = SionTileOccluderSnapshot.Capture(catalog, entry.Tx, entry.Tz, destruction);
                    stageQueue.EnqueueOccluder(
                        catalog,
                        snapshot,
                        entry.Tx,
                        entry.Tz,
                        entry.TileIdx,
                        d2,
                        curDestructionVer,
                        curDamageVer);
                }
            }

            // Never leave a stale intact occluder visible after a tile takes damage/breaches while the async rebuild is in flight.
            bool showInstance = isActive && !isDirty && entry.TriangleCount > 0;
            if (entry.Instance is not null && entry.TriangleCount > 0)
            {
                totalCount++;
                if (entry.Instance.Visible != showInstance)
                {
                    entry.Instance.Visible = showInstance;
                }
                if (showInstance)
                {
                    activeCount++;
                    activeTris += entry.TriangleCount;
                }
            }
            else if (entry.Instance is not null && entry.Instance.Visible)
            {
                entry.Instance.Visible = false;
            }
        }

        TotalOccluderCount = totalCount;
        ActiveOccluderCount = activeCount;
        ActiveTriangleCount = activeTris;
        LastFrameOccluderUploads = uploadsThisFrame;
        LastFrameUploadMs = uploadMs;
    }

    private bool CommitStagedOccluder(SionTileStageResult res, SionCityDestructionState? destruction)
    {
        if (res.Error is not null)
        {
            GD.PushWarning($"SionTileOccluderRenderer: async occluder build failed for ({res.Tx},{res.Tz}): {res.Error.Message}");
            return false;
        }
        if (!_tileByIdx.TryGetValue(res.TileIdx, out var entry) || res.Payload is not TileOccluderGeometry geom)
        {
            return false;
        }

        int curDestructionVer = destruction is not null ? destruction.TileRenderVersions[entry.TileIdx] : 0;
        int curDamageVer = destruction is not null ? destruction.TileDamageVersions[entry.TileIdx] : 0;
        if (res.RenderVer != curDestructionVer || res.QualityTier != curDamageVer)
        {
            // Stale version: drop without consuming upload budget so the latest version can be enqueued immediately.
            return false;
        }
        if (entry.BuiltDestructionVer == curDestructionVer && entry.BuiltDamageVer == curDamageVer)
        {
            return false;
        }

        ApplyOccluderGeometry(entry, geom, curDestructionVer, curDamageVer);
        return true;
    }

    private void RebuildTile(
        SionCityCatalog catalog,
        TileOccluderEntry entry,
        SionCityDestructionState? destruction,
        int curDestructionVer,
        int curDamageVer)
    {
        TileOccluderGeometry geom = SionTileOccluderBuilder.BuildTileOccluder(
            catalog,
            entry.Tx,
            entry.Tz,
            destruction);

        ApplyOccluderGeometry(entry, geom, curDestructionVer, curDamageVer);
    }

    private void ApplyOccluderGeometry(
        TileOccluderEntry entry,
        TileOccluderGeometry geom,
        int curDestructionVer,
        int curDamageVer)
    {
        entry.BuiltDestructionVer = curDestructionVer;
        entry.BuiltDamageVer = curDamageVer;
        TileRebuilds++;

        if (geom.IsEmpty)
        {
            entry.TriangleCount = 0;
            if (entry.Instance is not null)
            {
                entry.Instance.Visible = false;
                entry.Instance.Occluder = null;
            }
            entry.ArrayOccluder = null;
            return;
        }

        entry.ArrayOccluder ??= new ArrayOccluder3D();
        entry.ArrayOccluder.SetArrays(
            MemoryMarshal.Cast<System.Numerics.Vector3, Vector3>(geom.Vertices),
            geom.Indices);
        entry.TriangleCount = geom.TriangleCount;

        if (entry.Instance is null)
        {
            entry.Instance = new OccluderInstance3D
            {
                Name = $"CityOccluder_{entry.Tx}_{entry.Tz}",
                Occluder = entry.ArrayOccluder,
                Visible = entry.WasActive,
            };
            AddChild(entry.Instance);
        }
        else if (!ReferenceEquals(entry.Instance.Occluder, entry.ArrayOccluder))
        {
            entry.Instance.Occluder = entry.ArrayOccluder;
        }
    }

    private void BuildEntries(SionMapData sionMap, SionCityCatalog catalog)
    {
        ClearBuilt();
        _builtFingerprint = catalog.AssetFingerprint;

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
                AddEntry(
                    ct.Tx,
                    ct.Tz,
                    new System.Numerics.Vector3(ct.BoundsMin.X, ct.BoundsMin.Y, ct.BoundsMin.Z),
                    new System.Numerics.Vector3(ct.BoundsMax.X, ct.BoundsMax.Y, ct.BoundsMax.Z));
            }
        }
        else
        {
            for (int tz = 0; tz < SionCityCatalog.TileGrid; tz++)
            {
                for (int tx = 0; tx < SionCityCatalog.TileGrid; tx++)
                {
                    IReadOnlyList<int> ids = catalog.GetBuildingIdsForTile(tx, tz);
                    if (ids.Count == 0)
                    {
                        continue;
                    }
                    System.Numerics.Vector3 bmin = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
                    System.Numerics.Vector3 bmax = new(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
                    for (int k = 0; k < ids.Count; k++)
                    {
                        CgaBuildingMeta bm = catalog.Buildings[ids[k]];
                        bmin = System.Numerics.Vector3.Min(bmin, bm.BoundsMin);
                        bmax = System.Numerics.Vector3.Max(bmax, bm.BoundsMax);
                    }
                    AddEntry(tx, tz, bmin, bmax);
                }
            }
        }

        IsBuilt = true;
    }

    private void AddEntry(int tx, int tz, System.Numerics.Vector3 bmin, System.Numerics.Vector3 bmax)
    {
        int tileIdx = tz * SionCityCatalog.TileGrid + tx;
        var entry = new TileOccluderEntry
        {
            Tx = tx,
            Tz = tz,
            TileIdx = tileIdx,
            BoundsMin = bmin,
            BoundsMax = bmax,
        };
        _tiles.Add(entry);
        _tileByIdx[tileIdx] = entry;
    }

    private void ClearBuilt()
    {
        for (int i = 0; i < _tiles.Count; i++)
        {
            TileOccluderEntry entry = _tiles[i];
            if (entry.Instance is not null)
            {
                if (IsInstanceValid(entry.Instance))
                {
                    entry.Instance.Occluder = null;
                    if (entry.Instance.GetParent() == this)
                    {
                        RemoveChild(entry.Instance);
                    }
                    entry.Instance.QueueFree();
                }
                entry.Instance = null;
            }
            entry.ArrayOccluder = null;
        }
        _tiles.Clear();
        _tileByIdx.Clear();
        _builtFingerprint = null;
        _boundDestruction = null;
        IsBuilt = false;
        TotalOccluderCount = 0;
        ActiveOccluderCount = 0;
        ActiveTriangleCount = 0;
        TileRebuilds = 0;
        LastFrameOccluderUploads = 0;
        LastFrameUploadMs = 0.0;
    }

    private static float DistanceSqXzToAabb(float x, float z, System.Numerics.Vector3 min, System.Numerics.Vector3 max)
    {
        float dx = x < min.X ? min.X - x : (x > max.X ? x - max.X : 0f);
        float dz = z < min.Z ? min.Z - z : (z > max.Z ? z - max.Z : 0f);
        return dx * dx + dz * dz;
    }
}
