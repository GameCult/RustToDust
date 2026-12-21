using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using RustToDust.Core;

namespace RustToDust.Client;

public enum SionTileStageKind : byte
{
    Lod2Glb = 0,
    Lod1Rcga = 1,
    IntactKit = 2,
    StreetRstr = 3,
    Custom = 4,
    DamagedKit = 5,
    Occluder = 6,
    RcgaCollapsePatch = 7,
    FortressBreach = 8,
}

public readonly record struct SionTileStageKey(SionTileStageKind Kind, int TileIdx);

public readonly record struct SionTileStageResult(
    long Generation,
    SionTileStageKind Kind,
    int Tx,
    int Tz,
    int TileIdx,
    int QualityTier,
    int RenderVer,
    float DistanceSq,
    object? Payload,
    Exception? Error);

/// <summary>
/// Pure-C# bounded background staging queue for Sion <c>.glb</c>, <c>.rcga</c>, <c>.rstr</c>,
/// and Brokkr modular kit tile instance arrays. Workers NEVER touch Godot scene-tree or GPU objects;
/// main-thread uploaders drain completed payloads ordered by camera distance under a per-frame
/// count &amp; millisecond budget.
/// </summary>
public sealed class SionAsyncTileStageQueue : IDisposable
{
    private sealed class PendingRequest
    {
        public long Generation;
        public SionTileStageKind Kind;
        public int Tx;
        public int Tz;
        public int TileIdx;
        public float DistanceSq;
        public int QualityTier;
        public int RenderVer;
        public SionCityCatalog? CityCatalog;
        public SionStreetCatalog? StreetCatalog;
        public TerrainField? Terrain;
        public SionTileKitSnapshot? KitSnapshot;
        public SionTileOccluderSnapshot? OccluderSnapshot;
        public string? Lod2Path;
        public Func<object?>? CustomWork;
    }

    private readonly object _gate = new();
    private readonly Dictionary<SionTileStageKey, PendingRequest> _pendingByKey = new();
    private readonly Dictionary<(SionTileStageKey Key, long Generation), (int RenderVer, int QualityTier)> _inFlight = new();
    private readonly Dictionary<SionTileStageKey, (int RenderVer, int QualityTier)> _readyKeys = new();
    private readonly ConcurrentQueue<SionTileStageResult> _completed = new();
    private readonly List<SionTileStageResult> _readyList = new(64);
    private readonly int _maxWorkers;

    public const float CameraJumpInvalidateThresholdM = 100f;
    public const float CameraJumpInvalidateThresholdSq = CameraJumpInvalidateThresholdM * CameraJumpInvalidateThresholdM;

    private long _generation = 1;
    private int _activeWorkers;
    private bool _disposed;
    private bool _hasLastCamPos;
    private float _lastCamX;
    private float _lastCamZ;

    public SionAsyncTileStageQueue(int? maxWorkers = null)
    {
        _maxWorkers = maxWorkers.HasValue
            ? Math.Max(1, maxWorkers.Value)
            : Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
    }

    public int MaxWorkers => _maxWorkers;

    public long Generation
    {
        get
        {
            lock (_gate)
            {
                return _generation;
            }
        }
    }

    public int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _pendingByKey.Count + _inFlight.Count;
            }
        }
    }

    public int ReadyCount
    {
        get
        {
            lock (_gate)
            {
                return _readyList.Count + _completed.Count;
            }
        }
    }

    public bool HasWork
    {
        get
        {
            lock (_gate)
            {
                return _pendingByKey.Count > 0 || _inFlight.Count > 0 || _readyList.Count > 0 || !_completed.IsEmpty;
            }
        }
    }

    public bool EnqueueLod2(int tx, int tz, int tileIdx, float distanceSq, string lod2Path) =>
        EnqueueInternal(
            SionTileStageKind.Lod2Glb, tx, tz, tileIdx, distanceSq,
            qualityTier: 0, renderVer: 0,
            cityCatalog: null, streetCatalog: null, terrain: null, kitSnapshot: null, occluderSnapshot: null, lod2Path: lod2Path, customWork: null);

    public bool EnqueueRcga(SionCityCatalog catalog, int tx, int tz, int tileIdx, float distanceSq) =>
        EnqueueInternal(
            SionTileStageKind.Lod1Rcga, tx, tz, tileIdx, distanceSq,
            qualityTier: 0, renderVer: 0,
            cityCatalog: catalog, streetCatalog: null, terrain: null, kitSnapshot: null, occluderSnapshot: null, lod2Path: null, customWork: null);

    public bool EnqueueIntactKit(SionCityCatalog catalog, int tx, int tz, int tileIdx, float distanceSq) =>
        EnqueueInternal(
            SionTileStageKind.IntactKit, tx, tz, tileIdx, distanceSq,
            qualityTier: 0, renderVer: 0,
            cityCatalog: catalog, streetCatalog: null, terrain: null, kitSnapshot: null, occluderSnapshot: null, lod2Path: null, customWork: null);

    public bool EnqueueDamagedKit(
        SionCityCatalog catalog,
        TerrainField? terrain,
        SionTileKitSnapshot snapshot,
        int tx,
        int tz,
        int tileIdx,
        float distanceSq,
        int renderVer)
    {
        terrain?.FreezeAllStaticTileHeights();
        return EnqueueInternal(
            SionTileStageKind.DamagedKit, tx, tz, tileIdx, distanceSq,
            qualityTier: 0, renderVer: renderVer,
            cityCatalog: catalog, streetCatalog: null, terrain: terrain, kitSnapshot: snapshot, occluderSnapshot: null, lod2Path: null, customWork: null);
    }

    public bool EnqueueOccluder(
        SionCityCatalog catalog,
        SionTileOccluderSnapshot snapshot,
        int tx,
        int tz,
        int tileIdx,
        float distanceSq,
        int destructionVer,
        int damageVer) =>
        EnqueueInternal(
            SionTileStageKind.Occluder, tx, tz, tileIdx, distanceSq,
            qualityTier: damageVer, renderVer: destructionVer,
            cityCatalog: catalog, streetCatalog: null, terrain: null, kitSnapshot: null, occluderSnapshot: snapshot, lod2Path: null, customWork: null);

    public bool EnqueueRcgaCollapsePatch(
        int tx,
        int tz,
        int tileIdx,
        float distanceSq,
        int renderVer,
        Func<object?> work) =>
        EnqueueInternal(
            SionTileStageKind.RcgaCollapsePatch, tx, tz, tileIdx, distanceSq,
            qualityTier: 0, renderVer: renderVer,
            cityCatalog: null, streetCatalog: null, terrain: null, kitSnapshot: null, occluderSnapshot: null, lod2Path: null, customWork: work);

    public bool EnqueueFortressBreach(
        int tx,
        int tz,
        int buildingId,
        float distanceSq,
        int renderVer,
        int terrainVerHash,
        Func<object?> work) =>
        EnqueueInternal(
            SionTileStageKind.FortressBreach, tx, tz, buildingId, distanceSq,
            qualityTier: terrainVerHash, renderVer: renderVer,
            cityCatalog: null, streetCatalog: null, terrain: null, kitSnapshot: null, occluderSnapshot: null, lod2Path: null, customWork: work);

    public bool CanEnqueue(SionTileStageKind kind, int keyId, int renderVer, int qualityTier = 0)
    {
        var key = new SionTileStageKey(kind, keyId);
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }
            AbsorbCompletedLocked();
            if (_inFlight.ContainsKey((key, _generation)) || _readyKeys.ContainsKey(key))
            {
                return false;
            }
            if (_pendingByKey.TryGetValue(key, out var pending))
            {
                return pending.RenderVer != renderVer || pending.QualityTier != qualityTier;
            }
            return true;
        }
    }

    public bool IsDamagedKitStagedOrPending(int tileIdx, int renderVer)
    {
        var key = new SionTileStageKey(SionTileStageKind.DamagedKit, tileIdx);
        lock (_gate)
        {
            AbsorbCompletedLocked();
            if (_pendingByKey.TryGetValue(key, out var pending))
            {
                return pending.RenderVer == renderVer;
            }
            if (_inFlight.TryGetValue((key, _generation), out var inFlightMeta))
            {
                return inFlightMeta.RenderVer == renderVer;
            }
            if (_readyKeys.TryGetValue(key, out var readyMeta))
            {
                return readyMeta.RenderVer == renderVer;
            }
            return false;
        }
    }

    public bool CanEnqueueDamagedKit(int tileIdx, int renderVer) =>
        CanEnqueue(SionTileStageKind.DamagedKit, tileIdx, renderVer);

    public bool EnqueueStreet(SionStreetCatalog streets, int tx, int tz, int tileIdx, float distanceSq) =>
        EnqueueInternal(
            SionTileStageKind.StreetRstr, tx, tz, tileIdx, distanceSq,
            qualityTier: 0, renderVer: 0,
            cityCatalog: null, streetCatalog: streets, terrain: null, kitSnapshot: null, occluderSnapshot: null, lod2Path: null, customWork: null);

    public bool EnqueueCustom(int tx, int tz, int tileIdx, float distanceSq, Func<object?> work, int qualityTier = 0, int renderVer = 0) =>
        EnqueueInternal(
            SionTileStageKind.Custom, tx, tz, tileIdx, distanceSq,
            qualityTier: qualityTier, renderVer: renderVer,
            cityCatalog: null, streetCatalog: null, terrain: null, kitSnapshot: null, occluderSnapshot: null, lod2Path: null, customWork: work);

    private bool EnqueueInternal(
        SionTileStageKind kind,
        int tx,
        int tz,
        int tileIdx,
        float distanceSq,
        int qualityTier,
        int renderVer,
        SionCityCatalog? cityCatalog,
        SionStreetCatalog? streetCatalog,
        TerrainField? terrain,
        SionTileKitSnapshot? kitSnapshot,
        SionTileOccluderSnapshot? occluderSnapshot,
        string? lod2Path,
        Func<object?>? customWork)
    {
        var key = new SionTileStageKey(kind, tileIdx);
        bool spawnWorker = false;

        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }
            AbsorbCompletedLocked();
            if (_inFlight.ContainsKey((key, _generation)) || _readyKeys.ContainsKey(key))
            {
                return false;
            }
            if (_pendingByKey.TryGetValue(key, out var existing))
            {
                existing.DistanceSq = distanceSq;
                existing.QualityTier = qualityTier;
                existing.RenderVer = renderVer;
                existing.CityCatalog = cityCatalog;
                existing.StreetCatalog = streetCatalog;
                existing.Terrain = terrain;
                existing.KitSnapshot = kitSnapshot;
                existing.OccluderSnapshot = occluderSnapshot;
                existing.Lod2Path = lod2Path;
                existing.CustomWork = customWork;
                return false;
            }

            _pendingByKey[key] = new PendingRequest
            {
                Generation = _generation,
                Kind = kind,
                Tx = tx,
                Tz = tz,
                TileIdx = tileIdx,
                DistanceSq = distanceSq,
                QualityTier = qualityTier,
                RenderVer = renderVer,
                CityCatalog = cityCatalog,
                StreetCatalog = streetCatalog,
                Terrain = terrain,
                KitSnapshot = kitSnapshot,
                OccluderSnapshot = occluderSnapshot,
                Lod2Path = lod2Path,
                CustomWork = customWork
            };

            if (_activeWorkers < _maxWorkers)
            {
                _activeWorkers++;
                spawnWorker = true;
            }
        }

        if (spawnWorker)
        {
            _ = Task.Run(WorkerLoop);
        }
        return true;
    }

    public long CancelAndBumpGeneration()
    {
        lock (_gate)
        {
            _generation++;
            _pendingByKey.Clear();
            _readyList.Clear();
            _readyKeys.Clear();
            _hasLastCamPos = false;
            while (_completed.TryDequeue(out _)) { }
            return _generation;
        }
    }

    /// <summary>
    /// Tracks camera XZ movement and invalidates or re-evaluates queued pending tile distances
    /// whenever the camera jumps more than <see cref="CameraJumpInvalidateThresholdM"/> meters
    /// (e.g. Wave 1/2 respawn drop, killcam swap, or rematch reset) so newly visible tiles
    /// execute ahead of stale pre-jump queued tiles.
    /// </summary>
    public bool NotifyCameraPosition(
        float camX,
        float camZ,
        Func<int, int, int, float>? distanceSqSelector = null)
    {
        if (!float.IsFinite(camX) || !float.IsFinite(camZ))
        {
            return false;
        }

        bool jumped = false;
        lock (_gate)
        {
            if (_hasLastCamPos)
            {
                float dx = camX - _lastCamX;
                float dz = camZ - _lastCamZ;
                if (dx * dx + dz * dz > CameraJumpInvalidateThresholdSq)
                {
                    jumped = true;
                    InvalidatePendingDistancesLocked(distanceSqSelector);
                }
            }
            _lastCamX = camX;
            _lastCamZ = camZ;
            _hasLastCamPos = true;
        }
        return jumped;
    }

    /// <summary>
    /// Invalidates (sets to <see cref="float.PositiveInfinity"/>) or recomputes all pending
    /// queued tile distances immediately.
    /// </summary>
    public int InvalidatePendingDistances(Func<int, int, int, float>? distanceSqSelector = null)
    {
        lock (_gate)
        {
            return InvalidatePendingDistancesLocked(distanceSqSelector);
        }
    }

    private int InvalidatePendingDistancesLocked(Func<int, int, int, float>? distanceSqSelector)
    {
        int updated = 0;
        foreach (var req in _pendingByKey.Values)
        {
            float nextDist = distanceSqSelector is not null
                ? distanceSqSelector(req.Tx, req.Tz, req.TileIdx)
                : float.PositiveInfinity;
            req.DistanceSq = float.IsNaN(nextDist) ? float.PositiveInfinity : nextDist;
            updated++;
        }
        return updated;
    }

    /// <summary>
    /// Drains one completed staging item (FIFO) if available and matching the current generation.
    /// </summary>
    public bool TryDequeueCompleted(out SionTileStageResult result)
    {
        lock (_gate)
        {
            AbsorbCompletedLocked();
            if (_readyList.Count == 0)
            {
                result = default;
                return false;
            }
            result = _readyList[0];
            _readyList.RemoveAt(0);
            _readyKeys.Remove(new SionTileStageKey(result.Kind, result.TileIdx));
            return true;
        }
    }

    /// <summary>
    /// Drains up to <paramref name="maxUploads"/> completed items (and stops once
    /// <paramref name="maxBudgetMs"/> has elapsed after at least one item if <paramref name="maxUploads"/> &gt; 0),
    /// always selecting the ready item closest to the current camera via <paramref name="distanceSqSelector"/>.
    /// </summary>
    public int DrainBudgetedClosest(
        int maxUploads,
        double maxBudgetMs,
        Func<SionTileStageResult, float> distanceSqSelector,
        Action<SionTileStageResult> commitAction,
        out double elapsedMs,
        out double maxSingleMs,
        Func<SionTileStageResult, bool>? canCommit = null) =>
        DrainBudgetedClosest(
            maxUploads,
            maxBudgetMs,
            distanceSqSelector,
            res =>
            {
                commitAction(res);
                return true;
            },
            out elapsedMs,
            out maxSingleMs,
            canCommit);

    public int DrainBudgetedClosest(
        int maxUploads,
        double maxBudgetMs,
        Func<SionTileStageResult, float> distanceSqSelector,
        Func<SionTileStageResult, bool> tryCommitAction,
        out double elapsedMs,
        out double maxSingleMs,
        Func<SionTileStageResult, bool>? canCommit = null)
    {
        elapsedMs = 0.0;
        maxSingleMs = 0.0;
        if (maxUploads <= 0)
        {
            return 0;
        }

        long frameT0 = Stopwatch.GetTimestamp();
        double toMs = 1000.0 / Stopwatch.Frequency;
        int committed = 0;

        while (committed < maxUploads)
        {
            SionTileStageResult next = default;
            bool found = false;
            lock (_gate)
            {
                AbsorbCompletedLocked();
                if (_readyList.Count == 0)
                {
                    break;
                }

                int bestIdx = -1;
                float bestDist = float.PositiveInfinity;
                for (int i = 0; i < _readyList.Count; i++)
                {
                    var candidate = _readyList[i];
                    if (canCommit is not null && !canCommit(candidate))
                    {
                        continue;
                    }
                    float d = distanceSqSelector(candidate);
                    if (bestIdx < 0 || d < bestDist)
                    {
                        bestDist = d;
                        bestIdx = i;
                    }
                }

                if (bestIdx < 0)
                {
                    break;
                }

                next = _readyList[bestIdx];
                int last = _readyList.Count - 1;
                if (bestIdx != last)
                {
                    _readyList[bestIdx] = _readyList[last];
                }
                _readyList.RemoveAt(last);
                _readyKeys.Remove(new SionTileStageKey(next.Kind, next.TileIdx));
                found = true;
            }

            if (!found)
            {
                break;
            }

            long itemT0 = Stopwatch.GetTimestamp();
            bool didCommit = tryCommitAction(next);
            long itemT1 = Stopwatch.GetTimestamp();

            elapsedMs = (itemT1 - frameT0) * toMs;
            if (!didCommit)
            {
                continue;
            }

            double itemMs = (itemT1 - itemT0) * toMs;
            if (itemMs > maxSingleMs)
            {
                maxSingleMs = itemMs;
            }
            committed++;
            if (maxBudgetMs > 0.0 && elapsedMs >= maxBudgetMs)
            {
                break;
            }
        }

        return committed;
    }

    private void AbsorbCompletedLocked()
    {
        while (_completed.TryDequeue(out var item))
        {
            if (item.Generation != _generation)
            {
                continue;
            }
            var key = new SionTileStageKey(item.Kind, item.TileIdx);
            if (_readyKeys.TryAdd(key, (item.RenderVer, item.QualityTier)))
            {
                _readyList.Add(item);
            }
        }
    }

    private void WorkerLoop()
    {
        while (true)
        {
            PendingRequest? next = null;
            SionTileStageKey nextKey = default;
            long reqGen = 0;

            lock (_gate)
            {
                if (_disposed || _pendingByKey.Count == 0)
                {
                    _activeWorkers--;
                    return;
                }

                float bestDist = float.PositiveInfinity;
                int bestPriority = int.MaxValue;
                foreach (var kv in _pendingByKey)
                {
                    var req = kv.Value;
                    int prio = req.Kind switch
                    {
                        SionTileStageKind.RcgaCollapsePatch => 0,
                        SionTileStageKind.FortressBreach => 0,
                        SionTileStageKind.DamagedKit => 0,
                        SionTileStageKind.Lod1Rcga => 1,
                        SionTileStageKind.StreetRstr => 1,
                        SionTileStageKind.IntactKit => 1,
                        SionTileStageKind.Occluder => 2,
                        SionTileStageKind.Lod2Glb => 2,
                        _ => 2,
                    };
                    bool sameDist = (float.IsPositiveInfinity(req.DistanceSq) && float.IsPositiveInfinity(bestDist)) ||
                        MathF.Abs(req.DistanceSq - bestDist) <= 1f;
                    if (next is null ||
                        req.DistanceSq < bestDist - 1f ||
                        (sameDist && (prio < bestPriority || (prio == bestPriority && req.TileIdx < next.TileIdx))))
                    {
                        next = req;
                        nextKey = kv.Key;
                        bestDist = req.DistanceSq;
                        bestPriority = prio;
                    }
                }

                _pendingByKey.Remove(nextKey);
                reqGen = _generation;
                _inFlight.Add((nextKey, reqGen), (next!.RenderVer, next.QualityTier));
            }

            object? payload = null;
            Exception? error = null;
            try
            {
                payload = next!.Kind switch
                {
                    SionTileStageKind.Lod2Glb => SionLod2GlbDecoder.DecodeFile(next.Lod2Path ?? string.Empty),
                    SionTileStageKind.Lod1Rcga => SionTileMeshStaging.BuildRcgaTile(next.CityCatalog!, next.Tx, next.Tz),
                    SionTileStageKind.IntactKit => SionTileMeshStaging.BuildKitTile(
                        next.CityCatalog!, next.Tx, next.Tz,
                        destruction: null, terrain: null, renderVer: next.RenderVer),
                    SionTileStageKind.DamagedKit => SionTileMeshStaging.BuildKitTile(
                        next.CityCatalog!,
                        next.KitSnapshot!,
                        next.Terrain,
                        renderVer: next.RenderVer),
                    SionTileStageKind.StreetRstr => SionTileMeshStaging.BuildStreetTile(next.StreetCatalog!, next.Tx, next.Tz),
                    SionTileStageKind.Occluder => SionTileOccluderBuilder.BuildTileOccluder(
                        next.CityCatalog!,
                        next.Tx,
                        next.Tz,
                        next.OccluderSnapshot!),
                    SionTileStageKind.RcgaCollapsePatch => next.CustomWork?.Invoke(),
                    SionTileStageKind.FortressBreach => next.CustomWork?.Invoke(),
                    SionTileStageKind.Custom => next.CustomWork?.Invoke(),
                    _ => null
                };
            }
            catch (Exception ex)
            {
                error = ex;
            }

            lock (_gate)
            {
                _inFlight.Remove((nextKey, reqGen));
                if (!_disposed && reqGen == _generation)
                {
                    _completed.Enqueue(new SionTileStageResult(
                        reqGen,
                        next!.Kind,
                        next.Tx,
                        next.Tz,
                        next.TileIdx,
                        next.QualityTier,
                        next.RenderVer,
                        next.DistanceSq,
                        payload,
                        error));
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _generation++;
            _pendingByKey.Clear();
            _readyList.Clear();
            _readyKeys.Clear();
            while (_completed.TryDequeue(out _)) { }
        }
    }
}
