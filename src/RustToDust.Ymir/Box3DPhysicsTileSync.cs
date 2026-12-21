using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using RustToDust.Core;
using Ymir.Box3D;

namespace RustToDust.Ymir
{
    public sealed class Box3DPhysicsTileSync : IDisposable
    {
        private sealed record CompiledHeightfieldEntry(
            int Version,
            (float X, float Y, float Z) Origin,
            float MinY,
            float MaxY,
            Box3DCompiledHeightField Compiled);

        private sealed record CompiledStreetEntry(
            int TerrainVersion,
            bool HasTerrainAdjustment,
            Box3DCompiledMesh Compiled);

        private enum WarmTileKind : byte
        {
            Heightfield = 0,
            Building = 1,
            Street = 2
        }

        public const ulong HeightfieldTileStableIdBase = 10_000;
        public const ulong BuildingTileStableIdBase = 11_000;
        public const ulong TreeTileStableIdBase = 12_000;
        public const ulong StreetTileStableIdBase = 13_000;
        public const ulong FloodlightTileStableIdBase = 14_000;
        public const ulong CuratedPropTileStableIdBase = 15_000;
        public const int MaxTiles = 256;
        public const int RayTileGraceTicks = 600;
        public const int DirtyBuildingSwapLagTicks = 4;
        public const int DirtyHeightfieldSwapLagTicks = 4;

        private sealed class PendingDirtyBuildingEntry
        {
            public int SnapshotVer;
            public int TargetApplyTick;
            public Vector3[]? Verts;
            public int[]? Indices;
            public Task<Box3DCompiledMesh?>? CompileTask;
            public CancellationTokenSource? Cts;
            public bool IsEmptyMesh;
        }

        private sealed class PendingDirtyHeightfieldEntry
        {
            public int SnapshotVer;
            public int TargetApplyTick;
            public int Side;
            public float OriginX;
            public float OriginZ;
            public float CellSize;
            public float MinY;
            public float MaxY;
            public float[]? Heights;
            public Task<Box3DCompiledHeightField?>? CompileTask;
            public CancellationTokenSource? Cts;
        }

        private readonly object _warmLock = new();
        private readonly object _warmCacheLock = new();
        private readonly ConcurrentDictionary<int, CompiledHeightfieldEntry> _precompiledHeightfields = new();
        private readonly ConcurrentDictionary<int, Box3DCompiledMesh> _precompiledBuildings = new();
        private readonly ConcurrentDictionary<int, CompiledStreetEntry> _precompiledStreets = new();
        private TerrainField? _precompiledTerrain;
        private SionCityCatalog? _precompiledBuildingCatalog;
        private SionStreetCatalog? _precompiledStreetCatalog;
        private SionStreetCatalog? _activeStreetCatalog;
        private CancellationTokenSource? _warmCts;
        private ManualResetEventSlim? _warmStopSignal;
        private Task? _warmTask;
        private int _disposed;

        private ulong _lastEvictionStepCount = ulong.MaxValue;
        private readonly Box3DSoaBodyHandle[] _residentHandles = new Box3DSoaBodyHandle[MaxTiles];
        private readonly bool[] _residentFlags = new bool[MaxTiles];
        private readonly int[] _syncedStructuralVersions = new int[MaxTiles];
        private readonly int[] _heightfieldLastUsedTick = new int[MaxTiles];
        private int _heightfieldSyncTick;
        private float[]? _scratchHeights;

        private readonly Box3DSoaBodyHandle[] _buildingHandles = new Box3DSoaBodyHandle[MaxTiles];
        private readonly bool[] _buildingResidentFlags = new bool[MaxTiles];
        private readonly bool[] _buildingTileActivated = new bool[MaxTiles];
        private readonly int[] _syncedBuildingVersions = new int[MaxTiles];
        private readonly int[] _buildingLastUsedTick = new int[MaxTiles];
        private int _buildingSyncTick;
        private readonly List<Vector3> _scratchBuildingVerts = new(4096);
        private readonly List<int> _scratchBuildingIndices = new(8192);

        private readonly Box3DSoaBodyHandle[] _treeHandles = new Box3DSoaBodyHandle[MaxTiles];
        private readonly bool[] _treeResidentFlags = new bool[MaxTiles];
        private readonly bool[] _treeTileActivated = new bool[MaxTiles];
        private readonly int[] _syncedTreeVersions = new int[MaxTiles];
        private readonly int[] _treeLastUsedTick = new int[MaxTiles];
        private int _treeSyncTick;
        private readonly List<Vector3> _scratchTreeVerts = new(512);
        private readonly List<int> _scratchTreeIndices = new(1536);

        private readonly Box3DSoaBodyHandle[] _streetHandles = new Box3DSoaBodyHandle[MaxTiles];
        private readonly bool[] _streetResidentFlags = new bool[MaxTiles];
        private readonly bool[] _streetTileActivated = new bool[MaxTiles];
        private readonly int[] _syncedStreetStructuralVersions = new int[MaxTiles];
        private readonly int[] _streetLastUsedTick = new int[MaxTiles];
        private int _streetSyncTick;
        private readonly List<Vector3> _scratchStreetVerts = new(2048);
        private readonly List<int> _scratchStreetIndices = new(4096);
        private readonly List<int> _scratchStreetSubdivIndices = new(4096);
        private readonly List<(float MinX, float MaxX, float MinZ, float MaxZ)> _scratchStreetScarBounds = new(16);

        private readonly Box3DSoaBodyHandle[] _floodlightHandles = new Box3DSoaBodyHandle[MaxTiles];
        private readonly bool[] _floodlightResidentFlags = new bool[MaxTiles];
        private readonly bool[] _floodlightTileActivated = new bool[MaxTiles];
        private readonly int[] _syncedFloodlightVersions = new int[MaxTiles];
        private readonly int[] _floodlightLastUsedTick = new int[MaxTiles];
        private int _floodlightSyncTick;
        private readonly List<Vector3> _scratchFloodlightVerts = new(96);
        private readonly List<int> _scratchFloodlightIndices = new(144);
        private readonly PendingDirtyBuildingEntry?[] _pendingDirtyBuildings = new PendingDirtyBuildingEntry?[MaxTiles];
        private readonly PendingDirtyBuildingEntry?[] _pendingDirtyTrees = new PendingDirtyBuildingEntry?[MaxTiles];
        private readonly PendingDirtyBuildingEntry?[] _pendingDirtyFloodlights = new PendingDirtyBuildingEntry?[MaxTiles];
        private readonly PendingDirtyBuildingEntry?[] _pendingDirtyStreets = new PendingDirtyBuildingEntry?[MaxTiles];
        private readonly PendingDirtyHeightfieldEntry?[] _pendingDirtyHeightfields = new PendingDirtyHeightfieldEntry?[MaxTiles];
        private int _lastHeightfieldScheduleTick = int.MinValue;
        private int _remainingColdRayBuildingTilesThisStep = int.MaxValue;
        private int _remainingDirtyBuildingSwapsThisStep = 1;

        public void BeginStepBudget(int maxColdRayBuildingTilesPerTick = 2, int maxDirtyBuildingSwapsPerTick = 1)
        {
            _remainingColdRayBuildingTilesThisStep = Math.Max(0, maxColdRayBuildingTilesPerTick);
            _remainingDirtyBuildingSwapsThisStep = Math.Max(0, maxDirtyBuildingSwapsPerTick);
            LastStepDirtyBuildingSwaps = 0;
            LastStepDirtyHeightfieldSwaps = 0;
        }

        public bool IsBuildingTileActivated(int idx) =>
            (uint)idx < (uint)_buildingTileActivated.Length && _buildingTileActivated[idx];

        public bool IsTreeTileActivated(int idx) =>
            (uint)idx < (uint)_treeTileActivated.Length && _treeTileActivated[idx];

        public bool IsFloodlightTileActivated(int idx) =>
            (uint)idx < (uint)_floodlightTileActivated.Length && _floodlightTileActivated[idx];

        public static bool IsHeightfieldTileStableId(ulong stableId) =>
            stableId >= HeightfieldTileStableIdBase && stableId < HeightfieldTileStableIdBase + MaxTiles;

        public static bool IsBuildingTileStableId(ulong stableId) =>
            stableId >= BuildingTileStableIdBase && stableId < BuildingTileStableIdBase + MaxTiles;

        public static bool IsTreeTileStableId(ulong stableId) =>
            stableId >= TreeTileStableIdBase && stableId < TreeTileStableIdBase + MaxTiles;

        public static bool IsStreetTileStableId(ulong stableId) =>
            stableId >= StreetTileStableIdBase && stableId < StreetTileStableIdBase + MaxTiles;

        public static bool IsFloodlightStableId(ulong stableId) =>
            stableId >= FloodlightTileStableIdBase && stableId < FloodlightTileStableIdBase + MaxTiles;

        public static bool IsFloodlightTileStableId(ulong stableId) => IsFloodlightStableId(stableId);

        public static bool IsCuratedPropTileStableId(ulong stableId) =>
            stableId >= CuratedPropTileStableIdBase && stableId < CuratedPropTileStableIdBase + MaxTiles;

        public int ResidentTileCount { get; private set; }
        public int ResidentBuildingTileCount { get; private set; }
        public int ResidentTreeTileCount { get; private set; }
        public int ResidentStreetTileCount { get; private set; }
        public int ResidentFloodlightTileCount { get; private set; }
        public int PredecodedBuildingCacheCount => _precompiledBuildings.Count;
        public int PredecodedStreetCacheCount => _precompiledStreets.Count;
        public int PrecompiledHeightfieldCacheCount => _precompiledHeightfields.Count;
        public int PredecodedBuildingCacheHits { get; private set; }
        public int PredecodedStreetCacheHits { get; private set; }
        public int PrecompiledHeightfieldCacheHits { get; private set; }
        public int DirtyTileRebuildCount { get; private set; }
        public int LastStepDirtyBuildingSwaps { get; private set; }
        public int PendingDirtyBuildingAsyncHits { get; private set; }
        public int LastStepDirtyHeightfieldSwaps { get; private set; }
        public int PendingDirtyHeightfieldAsyncHits { get; private set; }

        public int CountPendingDirtyTiles()
        {
            int count = 0;
            for (int i = 0; i < MaxTiles; i++)
            {
                if (_pendingDirtyBuildings[i] is not null) count++;
                if (_pendingDirtyTrees[i] is not null) count++;
                if (_pendingDirtyFloodlights[i] is not null) count++;
                if (_pendingDirtyStreets[i] is not null) count++;
                if (_pendingDirtyHeightfields[i] is not null) count++;
            }
            return count;
        }

        public bool AreAllActivatedTilesSynced(
            SionCityDestructionState? city,
            SionTreeDestructionState? trees,
            SionFloodlightDestructionState? floodlights,
            SionStreetCatalog? streets,
            TerrainField? terrain)
        {
            const int grid = SionCityCatalog.TileGrid;
            for (int i = 0; i < MaxTiles; i++)
            {
                if (city is not null && _buildingTileActivated[i] && _syncedBuildingVersions[i] != city.TileColVersions[i])
                {
                    return false;
                }
                if (trees is not null && _treeTileActivated[i] && _syncedTreeVersions[i] != trees.TileColVersions[i])
                {
                    return false;
                }
                if (floodlights is not null && _floodlightTileActivated[i] && _syncedFloodlightVersions[i] != floodlights.TileColVersions[i])
                {
                    return false;
                }
                if (terrain is not null && terrain.IsHeightmapMode)
                {
                    int tx = i % grid;
                    int tz = i / grid;
                    int stVer = terrain.StructuralTileVersions[tx, tz];
                    if (_residentFlags[i] && _syncedStructuralVersions[i] != stVer)
                    {
                        return false;
                    }
                    if (streets is not null && _streetTileActivated[i] && _syncedStreetStructuralVersions[i] != stVer)
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        public void ClearAllPendingDirtyTiles()
        {
            ClearAllPendingDirtyBuildings();
            ClearAllPendingDirtyTrees();
            ClearAllPendingDirtyFloodlights();
            ClearAllPendingDirtyStreets();
            ClearAllPendingDirtyHeightfields();
        }

        /// <summary>
        /// Fires a bounded background off-thread BVH pre-compilation of intact Sion building and street
        /// collision meshes radially outward from <c>(focusX, focusZ)</c>. Strictly a cache warm with
        /// synchronous deterministic fallback on cache miss — physics activation and body handles never
        /// depend on worker timing.
        /// </summary>
        public void StartBackgroundCollisionWarm(
            SionCityCatalog? city,
            SionStreetCatalog? streets,
            float focusX,
            float focusZ,
            int maxWorkers = 2)
        {
            Span<(float X, float Z)> singleFocus = stackalloc (float X, float Z)[1];
            singleFocus[0] = (focusX, focusZ);
            StartBackgroundCollisionWarm(terrain: null, city, streets, singleFocus, maxWorkers);
        }

        public void StartBackgroundCollisionWarm(
            TerrainField? terrain,
            SionCityCatalog? city,
            SionStreetCatalog? streets,
            ReadOnlySpan<(float X, float Z)> focusPoints,
            int maxWorkers = 2)
        {
            Task task = WarmIntactCollisionCoreAsync(
                terrain,
                city,
                streets,
                focusPoints,
                CancellationToken.None,
                maxWorkers,
                initialDelayMs: 30,
                interTileYieldMs: 1);
            if (!task.IsCompletedSuccessfully)
            {
                _ = task.ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }

        public Task WarmIntactCollisionAsync(
            SionCityCatalog? city,
            SionStreetCatalog? streets,
            float focusX,
            float focusZ,
            CancellationToken cancellationToken = default,
            int maxWorkers = 2)
        {
            Span<(float X, float Z)> singleFocus = stackalloc (float X, float Z)[1];
            singleFocus[0] = (focusX, focusZ);
            return WarmIntactCollisionCoreAsync(
                terrain: null,
                city,
                streets,
                singleFocus,
                cancellationToken,
                maxWorkers,
                initialDelayMs: 0,
                interTileYieldMs: 0);
        }

        public Task WarmIntactCollisionAsync(
            TerrainField? terrain,
            SionCityCatalog? city,
            SionStreetCatalog? streets,
            ReadOnlySpan<(float X, float Z)> focusPoints,
            CancellationToken cancellationToken = default,
            int maxWorkers = 2) =>
            WarmIntactCollisionCoreAsync(
                terrain,
                city,
                streets,
                focusPoints,
                cancellationToken,
                maxWorkers,
                initialDelayMs: 0,
                interTileYieldMs: 0);

        private static float MinDistSqToFocus(float cx, float cz, ReadOnlySpan<(float X, float Z)> focusPoints)
        {
            if (focusPoints.IsEmpty)
            {
                return cx * cx + cz * cz;
            }
            float best = float.PositiveInfinity;
            for (int i = 0; i < focusPoints.Length; i++)
            {
                float dx = cx - focusPoints[i].X;
                float dz = cz - focusPoints[i].Z;
                float d2 = dx * dx + dz * dz;
                if (d2 < best)
                {
                    best = d2;
                }
            }
            return best;
        }

        private Task WarmIntactCollisionCoreAsync(
            TerrainField? terrain,
            SionCityCatalog? city,
            SionStreetCatalog? streets,
            ReadOnlySpan<(float X, float Z)> focusPoints,
            CancellationToken cancellationToken,
            int maxWorkers,
            int initialDelayMs,
            int interTileYieldMs)
        {
            bool hasTerrain = terrain is { IsHeightmapMode: true };
            bool hasCity = city is not null;
            bool hasStreets = streets is not null && streets.PopulatedTileCount > 0;
            if ((!hasTerrain && !hasCity && !hasStreets) ||
                cancellationToken.IsCancellationRequested ||
                Volatile.Read(ref _disposed) != 0)
            {
                return Task.CompletedTask;
            }

            if (hasTerrain)
            {
                terrain!.FreezeAllStaticTileHeights();
            }

            CancellationTokenSource cts;
            CancellationToken ct;
            ManualResetEventSlim stopSignal;
            lock (_warmLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return Task.CompletedTask;
                }
                CancelBackgroundWarmLocked();

                lock (_warmCacheLock)
                {
                    if (!ReferenceEquals(_precompiledTerrain, terrain))
                    {
                        DisposeAndClearHeightfieldsLocked();
                        DisposeAndClearStreetsLocked();
                        Volatile.Write(ref _precompiledTerrain, terrain);
                    }
                    if (!ReferenceEquals(_precompiledBuildingCatalog, city))
                    {
                        DisposeAndClearMeshesLocked(_precompiledBuildings);
                        Volatile.Write(ref _precompiledBuildingCatalog, city);
                    }
                    if (!ReferenceEquals(_precompiledStreetCatalog, streets))
                    {
                        DisposeAndClearStreetsLocked();
                        Volatile.Write(ref _precompiledStreetCatalog, streets);
                        Volatile.Write(ref _activeStreetCatalog, streets);
                    }
                }

                cts = cancellationToken.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                    : new CancellationTokenSource();
                ct = cts.Token;
                stopSignal = new ManualResetEventSlim(false);
                _warmCts = cts;
                _warmStopSignal = stopSignal;
            }

            var work = new List<(WarmTileKind Kind, int Tx, int Tz, int Idx, float DistSq)>(MaxTiles * 3);
            if (hasTerrain)
            {
                int grid = terrain!.TileGridCount;
                float tileSize = terrain.MapTileSize;
                float half = terrain.MapHalfExtent;
                for (int tz = 0; tz < grid; tz++)
                {
                    float cz = -half + (tz + 0.5f) * tileSize;
                    for (int tx = 0; tx < grid; tx++)
                    {
                        int idx = tz * grid + tx;
                        if (terrain.HasDynamicStructuralBrushes(tx, tz) || _precompiledHeightfields.ContainsKey(idx))
                        {
                            continue;
                        }
                        float cx = -half + (tx + 0.5f) * tileSize;
                        work.Add((WarmTileKind.Heightfield, tx, tz, idx, MinDistSqToFocus(cx, cz, focusPoints)));
                    }
                }
            }
            if (hasCity)
            {
                const int grid = SionCityCatalog.TileGrid;
                const float tileSize = SionCityCatalog.TileSizeMeters;
                const float half = grid * tileSize * 0.5f;
                for (int tz = 0; tz < grid; tz++)
                {
                    float cz = -half + (tz + 0.5f) * tileSize;
                    for (int tx = 0; tx < grid; tx++)
                    {
                        int idx = tz * grid + tx;
                        if (city!.GetBuildingIdsForTile(tx, tz).Count == 0 || _precompiledBuildings.ContainsKey(idx))
                        {
                            continue;
                        }
                        float cx = -half + (tx + 0.5f) * tileSize;
                        work.Add((WarmTileKind.Building, tx, tz, idx, MinDistSqToFocus(cx, cz, focusPoints)));
                    }
                }
            }
            if (hasStreets)
            {
                const int grid = SionStreetCatalog.TileGrid;
                const float tileSize = SionStreetCatalog.TileSizeMeters;
                const float half = SionStreetCatalog.ArenaHalfExtent;
                for (int tz = 0; tz < grid; tz++)
                {
                    float cz = -half + (tz + 0.5f) * tileSize;
                    for (int tx = 0; tx < grid; tx++)
                    {
                        int idx = tz * grid + tx;
                        if (!streets!.HasTileCollision(tx, tz) || _precompiledStreets.ContainsKey(idx))
                        {
                            continue;
                        }
                        float cx = -half + (tx + 0.5f) * tileSize;
                        work.Add((WarmTileKind.Street, tx, tz, idx, MinDistSqToFocus(cx, cz, focusPoints)));
                    }
                }
            }

            if (work.Count == 0 || ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
            {
                lock (_warmLock)
                {
                    if (ReferenceEquals(_warmCts, cts))
                    {
                        _warmCts = null;
                        _warmStopSignal = null;
                        _warmTask = null;
                    }
                }
                stopSignal.Dispose();
                cts.Dispose();
                return Task.CompletedTask;
            }

            work.Sort(static (a, b) =>
            {
                int cmp = a.DistSq.CompareTo(b.DistSq);
                if (cmp != 0) return cmp;
                cmp = a.Kind.CompareTo(b.Kind);
                if (cmp != 0) return cmp;
                return a.Idx.CompareTo(b.Idx);
            });

            int workerCount = Math.Clamp(maxWorkers, 1, Math.Min(2, work.Count));
            int nextWorkIdx = -1;
            int remainingWorkers = workerCount;
            CancellationTokenRegistration reg = default;
            if (ct.CanBeCanceled)
            {
                reg = ct.Register(static s => ((ManualResetEventSlim)s!).Set(), stopSignal);
            }

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var threads = new Thread[workerCount];
            for (int w = 0; w < workerCount; w++)
            {
                threads[w] = new Thread(() =>
                {
                    try
                    {
                        if (initialDelayMs > 0)
                        {
                            stopSignal.Wait(initialDelayMs);
                        }

                        var localVerts = new List<Vector3>(4096);
                        var localIndices = new List<int>(8192);
                        float[]? localHeights = null;

                        while (true)
                        {
                            if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                            {
                                break;
                            }
                            int wi = Interlocked.Increment(ref nextWorkIdx);
                            if (wi >= work.Count)
                            {
                                break;
                            }

                            var item = work[wi];
                            try
                            {
                                if (item.Kind == WarmTileKind.Heightfield && terrain is not null)
                                {
                                    int grid = terrain.TileGridCount;
                                    int samplesPerTile = (terrain.HeightmapRes - 1) / grid;
                                    int side = samplesPerTile + 1;
                                    int sampleCount = side * side;
                                    if (localHeights is null || localHeights.Length < sampleCount)
                                    {
                                        localHeights = new float[sampleCount];
                                    }

                                    if (terrain.ExtractBaseOrStaticTilePhysicsHeightsThreadSafe(
                                        item.Tx, item.Tz, localHeights, out float minY, out float maxY, out int ver))
                                    {
                                        float originX = -terrain.MapHalfExtent + item.Tx * terrain.MapTileSize;
                                        float originZ = -terrain.MapHalfExtent + item.Tz * terrain.MapTileSize;
                                        if (streets is not null && streets.PopulatedTileCount > 0)
                                        {
                                            streets.ApplyUrbanDeckPhysicsSink(
                                                item.Tx, item.Tz, localHeights.AsSpan(0, sampleCount),
                                                side, originX, originZ, terrain.HeightmapCellSize, ref minY, ref maxY);
                                        }
                                        var compiledHf = Box3DSoaWorld.CompileHeightField(
                                            localHeights.AsSpan(0, sampleCount),
                                            side,
                                            side,
                                            (terrain.HeightmapCellSize, 1.0f, terrain.HeightmapCellSize),
                                            minY - 2f,
                                            maxY + 2f);
                                        bool stored = false;
                                        lock (_warmCacheLock)
                                        {
                                            if (Volatile.Read(ref _disposed) == 0 &&
                                                !ct.IsCancellationRequested &&
                                                ReferenceEquals(_precompiledTerrain, terrain))
                                            {
                                                var entry = new CompiledHeightfieldEntry(
                                                    ver, (originX, 0f, originZ), minY, maxY, compiledHf);
                                                stored = _precompiledHeightfields.TryAdd(item.Idx, entry);
                                            }
                                        }
                                        if (!stored)
                                        {
                                            compiledHf.Dispose();
                                        }
                                    }
                                }
                                else if (item.Kind == WarmTileKind.Building && city is not null)
                                {
                                    city.BuildTileCollisionMesh(
                                        item.Tx,
                                        item.Tz,
                                        getCollapsedMask: null,
                                        localVerts,
                                        localIndices,
                                        destructionState: null);
                                    if (localIndices.Count >= 3 &&
                                        !ct.IsCancellationRequested &&
                                        Volatile.Read(ref _disposed) == 0)
                                    {
                                        var compiledMesh = Box3DSoaWorld.CompileMesh(
                                            CollectionsMarshal.AsSpan(localVerts),
                                            CollectionsMarshal.AsSpan(localIndices));
                                        bool stored = false;
                                        lock (_warmCacheLock)
                                        {
                                            if (Volatile.Read(ref _disposed) == 0 &&
                                                !ct.IsCancellationRequested &&
                                                ReferenceEquals(_precompiledBuildingCatalog, city))
                                            {
                                                stored = _precompiledBuildings.TryAdd(item.Idx, compiledMesh);
                                            }
                                        }
                                        if (!stored)
                                        {
                                            compiledMesh.Dispose();
                                        }
                                    }
                                }
                                else if (item.Kind == WarmTileKind.Street && streets is not null)
                                {
                                    bool ok = streets.BuildTileCollisionMesh(item.Tx, item.Tz, localVerts, localIndices);
                                    if (ok &&
                                        localIndices.Count >= 3 &&
                                        !ct.IsCancellationRequested &&
                                        Volatile.Read(ref _disposed) == 0)
                                    {
                                        int terrainVer = 1;
                                        bool hasTerrainAdj = false;
                                        bool versionStillValid = true;
                                        if (terrain is not null)
                                        {
                                            terrainVer = Volatile.Read(ref terrain.StructuralTileVersions[item.Tx, item.Tz]);
                                            for (int vi = 0; vi < localVerts.Count; vi++)
                                            {
                                                var v = localVerts[vi];
                                                float baseH = terrain.SampleBaseHeight(v.X, v.Z);
                                                float curH = terrain.SampleStaticHeightThreadSafe(v.X, v.Z);
                                                float adjY = TerrainField.ComputeBridgeAdjustedStreetY(v.Y, baseH, curH);
                                                if (adjY != v.Y)
                                                {
                                                    localVerts[vi] = new Vector3(v.X, adjY, v.Z);
                                                }
                                            }
                                            hasTerrainAdj = true;
                                            versionStillValid = Volatile.Read(ref terrain.StructuralTileVersions[item.Tx, item.Tz]) == terrainVer;
                                        }
                                        if (versionStillValid)
                                        {
                                            var compiledMesh = Box3DSoaWorld.CompileMesh(
                                                CollectionsMarshal.AsSpan(localVerts),
                                                CollectionsMarshal.AsSpan(localIndices));
                                            bool stored = false;
                                            lock (_warmCacheLock)
                                            {
                                                if (Volatile.Read(ref _disposed) == 0 &&
                                                    !ct.IsCancellationRequested &&
                                                    ReferenceEquals(_precompiledStreetCatalog, streets) &&
                                                    ReferenceEquals(_precompiledTerrain, terrain))
                                                {
                                                    stored = _precompiledStreets.TryAdd(
                                                        item.Idx,
                                                        new CompiledStreetEntry(terrainVer, hasTerrainAdj, compiledMesh));
                                                }
                                            }
                                            if (!stored)
                                            {
                                                compiledMesh.Dispose();
                                            }
                                        }
                                    }
                                }
                            }
                            catch (OperationCanceledException)
                            {
                                break;
                            }
                            catch
                            {
                                // Cache warm is strictly best-effort; main/sim thread falls back synchronously on miss.
                            }

                            if (interTileYieldMs > 0 &&
                                !ct.IsCancellationRequested &&
                                Volatile.Read(ref _disposed) == 0)
                            {
                                stopSignal.Wait(interTileYieldMs);
                            }
                        }
                    }
                    catch
                    {
                        // Never fault background warm task.
                    }
                    finally
                    {
                        if (Interlocked.Decrement(ref remainingWorkers) == 0)
                        {
                            reg.Dispose();
                            tcs.TrySetResult();
                            stopSignal.Dispose();
                            cts.Dispose();
                        }
                    }
                })
                {
                    IsBackground = true,
                    Priority = ThreadPriority.BelowNormal,
                    Name = $"Box3DCollisionWarm-{w}"
                };
            }

            lock (_warmLock)
            {
                if (Volatile.Read(ref _disposed) != 0 || !ReferenceEquals(_warmCts, cts) || ct.IsCancellationRequested)
                {
                    if (ReferenceEquals(_warmCts, cts))
                    {
                        _warmCts = null;
                        _warmStopSignal = null;
                        _warmTask = null;
                    }
                    reg.Dispose();
                    stopSignal.Dispose();
                    cts.Dispose();
                    tcs.TrySetResult();
                    return Task.CompletedTask;
                }
                _warmTask = tcs.Task;
                for (int w = 0; w < workerCount; w++)
                {
                    threads[w].Start();
                }
            }

            return tcs.Task;
        }

        public void CancelBackgroundWarm()
        {
            lock (_warmLock)
            {
                CancelBackgroundWarmLocked();
            }
        }

        public void ClearPredecodedCache()
        {
            ClearAllPendingDirtyBuildings();
            ClearAllPendingDirtyTrees();
            ClearAllPendingDirtyFloodlights();
            ClearAllPendingDirtyStreets();
            ClearAllPendingDirtyHeightfields();
            lock (_warmLock)
            {
                CancelBackgroundWarmLocked();
                lock (_warmCacheLock)
                {
                    ClearPrecompiledCacheLocked();
                }
            }
        }

        private void DisposeAndClearHeightfieldsLocked()
        {
            foreach (var kv in _precompiledHeightfields)
            {
                if (_precompiledHeightfields.TryRemove(kv.Key, out var entry))
                {
                    entry.Compiled.Dispose();
                }
            }
            _precompiledHeightfields.Clear();
        }

        private static void DisposeAndClearMeshesLocked(ConcurrentDictionary<int, Box3DCompiledMesh> dict)
        {
            foreach (var kv in dict)
            {
                if (dict.TryRemove(kv.Key, out var mesh))
                {
                    mesh.Dispose();
                }
            }
            dict.Clear();
        }

        private void DisposeAndClearStreetsLocked()
        {
            foreach (var kv in _precompiledStreets)
            {
                if (_precompiledStreets.TryRemove(kv.Key, out var entry))
                {
                    entry.Compiled.Dispose();
                }
            }
            _precompiledStreets.Clear();
        }

        private void ClearPrecompiledCacheLocked()
        {
            DisposeAndClearHeightfieldsLocked();
            DisposeAndClearMeshesLocked(_precompiledBuildings);
            DisposeAndClearStreetsLocked();
            Volatile.Write(ref _precompiledTerrain, null);
            Volatile.Write(ref _precompiledBuildingCatalog, null);
            Volatile.Write(ref _precompiledStreetCatalog, null);
            Volatile.Write(ref _activeStreetCatalog, null);
        }

        private void CancelBackgroundWarmLocked()
        {
            if (_warmStopSignal is not null)
            {
                try
                {
                    _warmStopSignal.Set();
                }
                catch
                {
                }
                _warmStopSignal = null;
            }
            if (_warmCts is not null)
            {
                try
                {
                    _warmCts.Cancel();
                }
                catch
                {
                }
                _warmCts = null;
            }
            _warmTask = null;
        }

        public void Dispose()
        {
            Task? inFlight;
            lock (_warmLock)
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }
                inFlight = _warmTask;
                CancelBackgroundWarmLocked();
                lock (_warmCacheLock)
                {
                    ClearPrecompiledCacheLocked();
                }
            }
            if (inFlight is not null && !inFlight.IsCompleted)
            {
                try
                {
                    inFlight.Wait(1000);
                }
                catch
                {
                }
            }
            lock (_warmLock)
            {
                lock (_warmCacheLock)
                {
                    ClearPrecompiledCacheLocked();
                }
            }
            ClearAllPendingDirtyBuildings();
            ClearAllPendingDirtyTrees();
            ClearAllPendingDirtyFloodlights();
            ClearAllPendingDirtyStreets();
            ClearAllPendingDirtyHeightfields();
        }

        public bool TryGetResidentHandle(int tx, int tz, int tileGridCount, out Box3DSoaBodyHandle handle)
        {
            if ((uint)tx < (uint)tileGridCount && (uint)tz < (uint)tileGridCount)
            {
                int idx = tz * tileGridCount + tx;
                if (_residentFlags[idx])
                {
                    handle = _residentHandles[idx];
                    return true;
                }
            }
            handle = default;
            return false;
        }

        public bool TryGetResidentBuildingHandle(int tx, int tz, out Box3DSoaBodyHandle handle)
        {
            if ((uint)tx < (uint)SionCityCatalog.TileGrid && (uint)tz < (uint)SionCityCatalog.TileGrid)
            {
                int idx = tz * SionCityCatalog.TileGrid + tx;
                if (_buildingResidentFlags[idx])
                {
                    handle = _buildingHandles[idx];
                    return true;
                }
            }
            handle = default;
            return false;
        }

        public bool TryGetResidentTreeHandle(int tx, int tz, out Box3DSoaBodyHandle handle)
        {
            if ((uint)tx < (uint)SionTreeCatalog.TileGrid && (uint)tz < (uint)SionTreeCatalog.TileGrid)
            {
                int idx = tz * SionTreeCatalog.TileGrid + tx;
                if (_treeResidentFlags[idx])
                {
                    handle = _treeHandles[idx];
                    return true;
                }
            }
            handle = default;
            return false;
        }

        public bool HasResidentFloorOrBuildingNear(TerrainField terrain, float worldX, float worldZ, float marginMeters = 6f)
        {
            if (!terrain.IsHeightmapMode)
            {
                return true;
            }
            float half = terrain.MapHalfExtent;
            if (MathF.Abs(worldX) >= half - 16f || MathF.Abs(worldZ) >= half - 16f)
            {
                return true;
            }
            terrain.MapWorldToTile(Math.Clamp(worldX - marginMeters, -half, half), Math.Clamp(worldZ - marginMeters, -half, half), out int minTx, out int minTz);
            terrain.MapWorldToTile(Math.Clamp(worldX + marginMeters, -half, half), Math.Clamp(worldZ + marginMeters, -half, half), out int maxTx, out int maxTz);
            int grid = terrain.TileGridCount;
            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    int idx = tz * grid + tx;
                    if (_residentFlags[idx] || _buildingResidentFlags[idx])
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        public bool HasResidentHeightfieldAt(TerrainField terrain, float worldX, float worldZ)
        {
            if (!terrain.IsHeightmapMode)
            {
                return true;
            }
            terrain.MapWorldToTile(worldX, worldZ, out int tx, out int tz);
            return (uint)tx < (uint)terrain.TileGridCount &&
                   (uint)tz < (uint)terrain.TileGridCount &&
                   _residentFlags[tz * terrain.TileGridCount + tx];
        }

        public bool HasResidentBuildingNear(TerrainField terrain, float worldX, float worldZ, float marginMeters = 6f)
        {
            if (!terrain.IsHeightmapMode)
            {
                return false;
            }
            float half = terrain.MapHalfExtent;
            terrain.MapWorldToTile(Math.Clamp(worldX - marginMeters, -half, half), Math.Clamp(worldZ - marginMeters, -half, half), out int minTx, out int minTz);
            terrain.MapWorldToTile(Math.Clamp(worldX + marginMeters, -half, half), Math.Clamp(worldZ + marginMeters, -half, half), out int maxTx, out int maxTz);
            int grid = terrain.TileGridCount;
            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    if (_buildingResidentFlags[tz * grid + tx])
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        public void Reset()
        {
            ClearPredecodedCache();
            PredecodedBuildingCacheHits = 0;
            PredecodedStreetCacheHits = 0;
            PrecompiledHeightfieldCacheHits = 0;
            DirtyTileRebuildCount = 0;
            LastStepDirtyBuildingSwaps = 0;
            PendingDirtyBuildingAsyncHits = 0;
            LastStepDirtyHeightfieldSwaps = 0;
            PendingDirtyHeightfieldAsyncHits = 0;
            _remainingDirtyBuildingSwapsThisStep = 1;
            ClearAllPendingDirtyBuildings();
            ClearAllPendingDirtyTrees();
            ClearAllPendingDirtyFloodlights();
            ClearAllPendingDirtyStreets();
            ClearAllPendingDirtyHeightfields();
            _lastEvictionStepCount = ulong.MaxValue;
            Array.Clear(_residentHandles);
            Array.Clear(_residentFlags);
            Array.Clear(_syncedStructuralVersions);
            Array.Clear(_heightfieldLastUsedTick);
            _heightfieldSyncTick = 0;
            ResidentTileCount = 0;

            Array.Clear(_buildingHandles);
            Array.Clear(_buildingResidentFlags);
            Array.Clear(_buildingTileActivated);
            Array.Clear(_syncedBuildingVersions);
            Array.Clear(_buildingLastUsedTick);
            _buildingSyncTick = 0;
            ResidentBuildingTileCount = 0;

            Array.Clear(_treeHandles);
            Array.Clear(_treeResidentFlags);
            Array.Clear(_treeTileActivated);
            Array.Clear(_syncedTreeVersions);
            Array.Clear(_treeLastUsedTick);
            _treeSyncTick = 0;
            ResidentTreeTileCount = 0;

            Array.Clear(_streetHandles);
            Array.Clear(_streetResidentFlags);
            Array.Clear(_streetTileActivated);
            Array.Clear(_syncedStreetStructuralVersions);
            Array.Clear(_streetLastUsedTick);
            _streetSyncTick = 0;
            ResidentStreetTileCount = 0;

            Array.Clear(_floodlightHandles);
            Array.Clear(_floodlightResidentFlags);
            Array.Clear(_floodlightTileActivated);
            Array.Clear(_syncedFloodlightVersions);
            Array.Clear(_floodlightLastUsedTick);
            _floodlightSyncTick = 0;
            ResidentFloodlightTileCount = 0;
        }

        public bool EnsureTileResident(Box3DSoaWorld world, TerrainField terrain, int tx, int tz)
        {
            if (!terrain.IsHeightmapMode)
            {
                return false;
            }

            int grid = terrain.TileGridCount;
            if ((uint)tx >= (uint)grid || (uint)tz >= (uint)grid)
            {
                return false;
            }

            int idx = tz * grid + tx;
            _heightfieldLastUsedTick[idx] = _heightfieldSyncTick;
            int curVer = terrain.StructuralTileVersions[tx, tz];
            if (_residentFlags[idx] && _syncedStructuralVersions[idx] == curVer)
            {
                if (_pendingDirtyHeightfields[idx] is not null)
                {
                    ClearPendingDirtyHeightfield(idx);
                }
                return false;
            }
            if (_residentFlags[idx])
            {
                ClearPendingDirtyHeightfield(idx);
                int samplesPerTile = (terrain.HeightmapRes - 1) / grid;
                int side = samplesPerTile + 1;
                int sampleCount = side * side;
                if (_scratchHeights is null || _scratchHeights.Length < sampleCount)
                {
                    _scratchHeights = new float[sampleCount];
                }

                terrain.ExtractTilePhysicsHeights(tx, tz, _scratchHeights, out float minY, out float maxY);
                float originX = -terrain.MapHalfExtent + tx * terrain.MapTileSize;
                float originZ = -terrain.MapHalfExtent + tz * terrain.MapTileSize;
                Volatile.Read(ref _activeStreetCatalog)?.ApplyUrbanDeckPhysicsSink(
                    tx, tz, _scratchHeights.AsSpan(0, sampleCount), side, originX, originZ, terrain.HeightmapCellSize, ref minY, ref maxY);
                using var compiled = Box3DSoaWorld.CompileHeightField(
                    _scratchHeights.AsSpan(0, sampleCount),
                    side,
                    side,
                    (terrain.HeightmapCellSize, 1.0f, terrain.HeightmapCellSize),
                    minY - 2f,
                    maxY + 2f);
                _residentHandles[idx] = world.SwapStaticHeightField(
                    _residentHandles[idx],
                    (originX, 0f, originZ),
                    compiled,
                    friction: 0.15f,
                    restitution: 0.0f);
                _syncedStructuralVersions[idx] = curVer;
                DirtyTileRebuildCount++;
                return true;
            }

            if (world.FreeBodySlots < 4)
            {
                TryQueueBoundedEviction(world, tx, tz, keepHeightfieldIdx: idx, keepBuildingIdx: -1, keepTreeIdx: -1, maxEvict: 4);
            }
            if (world.FreeBodySlots < 2)
            {
                return false;
            }

            ulong stableId = HeightfieldTileStableIdBase + (ulong)idx;
            Box3DSoaBodyHandle handle;
            bool attachedPrecompiled = false;
            if (ReferenceEquals(Volatile.Read(ref _precompiledTerrain), terrain) &&
                _precompiledHeightfields.TryRemove(idx, out var preEntry))
            {
                using (preEntry.Compiled)
                {
                    if (!terrain.HasDynamicStructuralBrushes(tx, tz) && preEntry.Version == curVer)
                    {
                        handle = world.AddStaticHeightField(
                            stableId,
                            preEntry.Origin,
                            preEntry.Compiled,
                            friction: 0.15f,
                            restitution: 0.0f);
                        PrecompiledHeightfieldCacheHits++;
                        attachedPrecompiled = true;
                    }
                    else
                    {
                        handle = default;
                    }
                }
            }
            else
            {
                handle = default;
            }

            if (!attachedPrecompiled)
            {
                int samplesPerTile = (terrain.HeightmapRes - 1) / grid;
                int side = samplesPerTile + 1;
                int sampleCount = side * side;
                if (_scratchHeights is null || _scratchHeights.Length < sampleCount)
                {
                    _scratchHeights = new float[sampleCount];
                }

                terrain.ExtractTilePhysicsHeights(tx, tz, _scratchHeights, out float minY, out float maxY);
                float originX = -terrain.MapHalfExtent + tx * terrain.MapTileSize;
                float originZ = -terrain.MapHalfExtent + tz * terrain.MapTileSize;
                Volatile.Read(ref _activeStreetCatalog)?.ApplyUrbanDeckPhysicsSink(
                    tx, tz, _scratchHeights.AsSpan(0, sampleCount), side, originX, originZ, terrain.HeightmapCellSize, ref minY, ref maxY);
                handle = world.AddStaticHeightField(
                    stableId,
                    (originX, 0f, originZ),
                    _scratchHeights.AsSpan(0, sampleCount),
                    side,
                    side,
                    (terrain.HeightmapCellSize, 1.0f, terrain.HeightmapCellSize),
                    minY - 2f,
                    maxY + 2f,
                    friction: 0.15f,
                    restitution: 0.0f);
            }

            _residentHandles[idx] = handle;
            _residentFlags[idx] = true;
            _syncedStructuralVersions[idx] = curVer;
            ResidentTileCount++;
            return true;
        }

        public void EnsureTileRegion(
            Box3DSoaWorld world,
            TerrainField terrain,
            float worldX,
            float worldZ,
            int halfTileRadius,
            bool rebuildDirtyResident = true)
        {
            if (!terrain.IsHeightmapMode)
            {
                return;
            }

            terrain.MapWorldToTile(worldX, worldZ, out int cx, out int cz);
            _heightfieldSyncTick++;
            int grid = terrain.TileGridCount;
            int minTx = Math.Max(0, cx - halfTileRadius);
            int maxTx = Math.Min(grid - 1, cx + halfTileRadius);
            int minTz = Math.Max(0, cz - halfTileRadius);
            int maxTz = Math.Min(grid - 1, cz + halfTileRadius);

            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    int idx = tz * grid + tx;
                    if (!rebuildDirtyResident && _residentFlags[idx])
                    {
                        _heightfieldLastUsedTick[idx] = _heightfieldSyncTick;
                        continue;
                    }
                    EnsureTileResident(world, terrain, tx, tz);
                }
            }
        }

        public bool EnsureBuildingTileResident(Box3DSoaWorld world, SionCityDestructionState? city, int tx, int tz)
        {
            if (city is null || (uint)tx >= (uint)SionCityCatalog.TileGrid || (uint)tz >= (uint)SionCityCatalog.TileGrid)
            {
                return false;
            }
            if (city.Catalog.GetBuildingIdsForTile(tx, tz).Count == 0)
            {
                return false;
            }

            int idx = tz * SionCityCatalog.TileGrid + tx;
            _buildingLastUsedTick[idx] = _buildingSyncTick;
            int curVer = city.TileColVersions[idx];
            bool wasActivated = _buildingTileActivated[idx];
            if (wasActivated && _syncedBuildingVersions[idx] == curVer)
            {
                ClearPendingDirtyBuilding(idx);
                return false;
            }

            if (_pendingDirtyBuildings[idx] is { } pendingEntry)
            {
                if (pendingEntry.SnapshotVer == curVer &&
                    _buildingResidentFlags[idx] &&
                    !pendingEntry.IsEmptyMesh &&
                    pendingEntry.CompileTask is { IsCompletedSuccessfully: true } completedTask)
                {
                    Interlocked.Exchange(ref _pendingDirtyBuildings[idx], null);
                    var precompiledDirty = completedTask.Result;
                    pendingEntry.Cts?.Dispose();
                    if (precompiledDirty is not null)
                    {
                        using (precompiledDirty)
                        {
                            _buildingHandles[idx] = world.SwapStaticMesh(
                                _buildingHandles[idx],
                                (0f, 0f, 0f),
                                precompiledDirty,
                                friction: 0.5f,
                                restitution: 0.05f);
                        }
                        _buildingTileActivated[idx] = true;
                        _syncedBuildingVersions[idx] = curVer;
                        if (wasActivated) DirtyTileRebuildCount++;
                        PendingDirtyBuildingAsyncHits++;
                        return true;
                    }
                }
                else
                {
                    ClearPendingDirtyBuilding(idx);
                }
            }

            if (_buildingResidentFlags[idx])
            {
                city.Catalog.BuildTileCollisionMesh(tx, tz, city.GetCollapsedMask, _scratchBuildingVerts, _scratchBuildingIndices, destructionState: city);
                var vertsSpan = CollectionsMarshal.AsSpan(_scratchBuildingVerts);
                var indicesSpan = CollectionsMarshal.AsSpan(_scratchBuildingIndices);
                if (indicesSpan.Length >= 3)
                {
                    using var compiled = Box3DSoaWorld.CompileMesh(vertsSpan, indicesSpan);
                    _buildingHandles[idx] = world.SwapStaticMesh(
                        _buildingHandles[idx],
                        (0f, 0f, 0f),
                        compiled,
                        friction: 0.5f,
                        restitution: 0.05f);
                }
                else
                {
                    world.RemoveBody(_buildingHandles[idx]);
                    _buildingHandles[idx] = default;
                    _buildingResidentFlags[idx] = false;
                    ResidentBuildingTileCount--;
                }
                _buildingTileActivated[idx] = true;
                _syncedBuildingVersions[idx] = curVer;
                if (wasActivated) DirtyTileRebuildCount++;
                return true;
            }

            bool isIntact = curVer == 0 &&
                !city.HasCollapsedBuildingsInTile(tx, tz) &&
                !city.HasDecomposedCellsInTile(tx, tz);
            if (ReferenceEquals(Volatile.Read(ref _precompiledBuildingCatalog), city.Catalog) &&
                _precompiledBuildings.ContainsKey(idx))
            {
                if (world.FreeBodySlots < 4)
                {
                    TryQueueBoundedEviction(world, tx, tz, keepHeightfieldIdx: -1, keepBuildingIdx: idx, keepTreeIdx: -1, maxEvict: 4);
                }
                if (world.FreeBodySlots < 2)
                {
                    return false;
                }
                if (_precompiledBuildings.TryRemove(idx, out var precompiled))
                {
                    using (precompiled)
                    {
                        var handle = world.AddStaticMesh(
                            BuildingTileStableIdBase + (ulong)idx,
                            (0f, 0f, 0f),
                            precompiled,
                            friction: 0.5f,
                            restitution: 0.05f);
                        PredecodedBuildingCacheHits++;
                        _buildingHandles[idx] = handle;
                        _buildingResidentFlags[idx] = true;
                        ResidentBuildingTileCount++;
                        _buildingTileActivated[idx] = true;
                        // If tile was damaged before activation, leave _syncedBuildingVersions out of sync
                        // so StepDirtyBuildingTiles compiles the damaged mesh asynchronously off-thread.
                        _syncedBuildingVersions[idx] = isIntact ? curVer : (curVer - 1);
                        if (wasActivated) DirtyTileRebuildCount++;
                        return true;
                    }
                }
            }

            city.Catalog.BuildTileCollisionMesh(tx, tz, city.GetCollapsedMask, _scratchBuildingVerts, _scratchBuildingIndices, destructionState: city);
            var syncVerts = CollectionsMarshal.AsSpan(_scratchBuildingVerts);
            var syncIndices = CollectionsMarshal.AsSpan(_scratchBuildingIndices);
            if (syncIndices.Length >= 3)
            {
                if (world.FreeBodySlots < 4)
                {
                    TryQueueBoundedEviction(world, tx, tz, keepHeightfieldIdx: -1, keepBuildingIdx: idx, keepTreeIdx: -1, maxEvict: 4);
                }
                if (world.FreeBodySlots < 2)
                {
                    return false;
                }
                var handle = world.AddStaticMesh(
                    BuildingTileStableIdBase + (ulong)idx,
                    (0f, 0f, 0f),
                    syncVerts,
                    syncIndices,
                    friction: 0.5f,
                    restitution: 0.05f);
                _buildingHandles[idx] = handle;
                _buildingResidentFlags[idx] = true;
                ResidentBuildingTileCount++;
            }

            _buildingTileActivated[idx] = true;
            _syncedBuildingVersions[idx] = curVer;
            if (wasActivated) DirtyTileRebuildCount++;
            return true;
        }

        public bool EnsureBuildingTileResidentForWorldPos(
            Box3DSoaWorld world,
            SionCityDestructionState? city,
            float worldX,
            float worldZ,
            bool rebuildDirtyResident = true)
        {
            if (city is null)
            {
                return false;
            }
            const int grid = SionCityCatalog.TileGrid;
            const float half = SionCityCatalog.TileGrid * SionCityCatalog.TileSizeMeters * 0.5f;
            int tx = Math.Clamp((int)MathF.Floor((worldX + half) / SionCityCatalog.TileSizeMeters), 0, grid - 1);
            int tz = Math.Clamp((int)MathF.Floor((worldZ + half) / SionCityCatalog.TileSizeMeters), 0, grid - 1);
            int idx = tz * grid + tx;
            if (!rebuildDirtyResident && _buildingTileActivated[idx])
            {
                _buildingLastUsedTick[idx] = _buildingSyncTick;
                return false;
            }
            return EnsureBuildingTileResident(world, city, tx, tz);
        }

        public void SyncNeededBuildingTiles(
            Box3DSoaWorld world,
            SionCityDestructionState? city,
            ReadOnlySpan<bool> needed,
            ReadOnlySpan<bool> immediate = default,
            int maxNewPrefetchPerTick = int.MaxValue,
            int maxImmediatePerTick = int.MaxValue,
            ReadOnlySpan<(float X, float Z)> focusPoints = default,
            bool asyncPrefetchFallback = false)
        {
            if (city is null)
            {
                return;
            }

            const int grid = SionCityCatalog.TileGrid;
            _buildingSyncTick++;
            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    int idx = tz * grid + tx;
                    bool keep = needed[idx] || (!immediate.IsEmpty && immediate[idx]);
                    if (keep)
                    {
                        _buildingLastUsedTick[idx] = _buildingSyncTick;
                        continue;
                    }
                    if (_buildingTileActivated[idx] && (_buildingSyncTick - _buildingLastUsedTick[idx]) > RayTileGraceTicks)
                    {
                        ClearPendingDirtyBuilding(idx);
                        if (_buildingResidentFlags[idx])
                        {
                            world.RemoveBody(_buildingHandles[idx]);
                            _buildingHandles[idx] = default;
                            _buildingResidentFlags[idx] = false;
                            ResidentBuildingTileCount--;
                        }
                        _buildingTileActivated[idx] = false;
                        _syncedBuildingVersions[idx] = 0;
                    }
                }
            }

            int immediateBuilt = 0;
            if (!immediate.IsEmpty && maxImmediatePerTick > 0)
            {
                Span<int> immIndices = stackalloc int[MaxTiles];
                Span<float> immDistSq = stackalloc float[MaxTiles];
                int immCount = CollectImmediateCandidates(
                    grid, SionCityCatalog.TileSizeMeters, SionCityCatalog.TileGrid * SionCityCatalog.TileSizeMeters * 0.5f,
                    immediate, _buildingTileActivated, focusPoints, immIndices, immDistSq);
                while (immediateBuilt < maxImmediatePerTick && immCount > 0)
                {
                    int idx = PopBestCandidate(immIndices, immDistSq, ref immCount);
                    if (EnsureBuildingTileResident(world, city, idx % grid, idx / grid))
                    {
                        immediateBuilt++;
                    }
                }
            }
            if (maxImmediatePerTick < int.MaxValue && immediateBuilt >= maxImmediatePerTick)
            {
                return;
            }

            int effectivePrefetchCap = maxImmediatePerTick < int.MaxValue
                ? Math.Max(0, maxNewPrefetchPerTick - immediateBuilt)
                : maxNewPrefetchPerTick;

            int newPrefetch = 0;
            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    if (newPrefetch >= effectivePrefetchCap)
                    {
                        return;
                    }
                    int idx = tz * grid + tx;
                    if (needed[idx] && !_buildingTileActivated[idx])
                    {
                        if (asyncPrefetchFallback &&
                            !(ReferenceEquals(Volatile.Read(ref _precompiledBuildingCatalog), city.Catalog) &&
                              _precompiledBuildings.ContainsKey(idx)))
                        {
                            _buildingTileActivated[idx] = true;
                            _syncedBuildingVersions[idx] = city.TileColVersions[idx] - 1;
                            newPrefetch++;
                        }
                        else if (EnsureBuildingTileResident(world, city, tx, tz))
                        {
                            newPrefetch++;
                        }
                    }
                }
            }
        }

        public int FlushDirtyBuildingTiles(
            Box3DSoaWorld world,
            SionCityDestructionState? city,
            int maxTilesPerTick = 2,
            ReadOnlySpan<(float X, float Z)> focusPoints = default)
        {
            if (city is null || maxTilesPerTick <= 0)
            {
                return 0;
            }

            int rebuilt = 0;
            const int grid = SionCityCatalog.TileGrid;
            if (focusPoints.IsEmpty)
            {
                for (int tz = 0; tz < grid; tz++)
                {
                    for (int tx = 0; tx < grid; tx++)
                    {
                        int idx = tz * grid + tx;
                        if (city.TileColVersions[idx] != _syncedBuildingVersions[idx])
                        {
                            if (!_buildingTileActivated[idx])
                            {
                                _syncedBuildingVersions[idx] = city.TileColVersions[idx];
                                continue;
                            }
                            if (world.FreeBodySlots < 8)
                            {
                                return rebuilt;
                            }
                            if (EnsureBuildingTileResident(world, city, tx, tz))
                            {
                                rebuilt++;
                                if (rebuilt >= maxTilesPerTick)
                                {
                                    return rebuilt;
                                }
                            }
                        }
                    }
                }
                return rebuilt;
            }

            const float tileSize = SionCityCatalog.TileSizeMeters;
            const float half = grid * tileSize * 0.5f;
            Span<int> dirtyIndices = stackalloc int[MaxTiles];
            Span<float> dirtyDistSq = stackalloc float[MaxTiles];
            int dirtyCount = 0;

            for (int tz = 0; tz < grid; tz++)
            {
                float tileMinZ = -half + tz * tileSize;
                float tileMaxZ = tileMinZ + tileSize;
                for (int tx = 0; tx < grid; tx++)
                {
                    int idx = tz * grid + tx;
                    if (city.TileColVersions[idx] == _syncedBuildingVersions[idx])
                    {
                        continue;
                    }
                    if (!_buildingTileActivated[idx])
                    {
                        _syncedBuildingVersions[idx] = city.TileColVersions[idx];
                        continue;
                    }

                    float bestD2 = ComputeTileFocusDistSq(tx, tz, focusPoints);

                    dirtyIndices[dirtyCount] = idx;
                    dirtyDistSq[dirtyCount] = bestD2;
                    dirtyCount++;
                }
            }

            while (rebuilt < maxTilesPerTick && dirtyCount > 0)
            {
                int bestSlot = -1;
                float bestD2 = float.PositiveInfinity;
                int bestIdx = int.MaxValue;
                for (int i = 0; i < dirtyCount; i++)
                {
                    float d2 = dirtyDistSq[i];
                    int idx = dirtyIndices[i];
                    if (bestSlot < 0 || d2 < bestD2 || (d2 == bestD2 && idx < bestIdx))
                    {
                        bestSlot = i;
                        bestD2 = d2;
                        bestIdx = idx;
                    }
                }
                if (bestSlot < 0 || !float.IsFinite(bestD2))
                {
                    break;
                }

                // Consume chosen slot by swap-with-tail
                int last = dirtyCount - 1;
                dirtyIndices[bestSlot] = dirtyIndices[last];
                dirtyDistSq[bestSlot] = dirtyDistSq[last];
                dirtyCount = last;

                if (world.FreeBodySlots < 8)
                {
                    return rebuilt;
                }
                int tx = bestIdx % grid;
                int tz = bestIdx / grid;
                if (EnsureBuildingTileResident(world, city, tx, tz))
                {
                    rebuilt++;
                }
            }
            return rebuilt;
        }

        public int StepDirtyBuildingTiles(
            Box3DSoaWorld world,
            SionCityDestructionState? city,
            int simTick,
            ReadOnlySpan<(float X, float Z)> focusPoints = default,
            int maxSwapsPerTick = 1,
            bool asyncWorkerEnabled = true)
        {
            if (city is null)
            {
                return 0;
            }

            const int grid = SionCityCatalog.TileGrid;
            Span<int> readyIndices = stackalloc int[MaxTiles];
            Span<float> readyDistSq = stackalloc float[MaxTiles];
            int readyCount = 0;

            for (int idx = 0; idx < MaxTiles; idx++)
            {
                int curVer = city.TileColVersions[idx];
                if (!_buildingTileActivated[idx])
                {
                    if (_pendingDirtyBuildings[idx] is not null)
                    {
                        ClearPendingDirtyBuilding(idx);
                    }
                    _syncedBuildingVersions[idx] = curVer;
                    continue;
                }

                if (_syncedBuildingVersions[idx] == curVer)
                {
                    if (_pendingDirtyBuildings[idx] is not null)
                    {
                        ClearPendingDirtyBuilding(idx);
                    }
                    continue;
                }

                var pending = _pendingDirtyBuildings[idx];
                if (pending is not null && pending.SnapshotVer != curVer)
                {
                    ClearPendingDirtyBuilding(idx);
                    pending = null;
                }
                if (pending is null)
                {
                    pending = SchedulePendingDirtyBuilding(city, idx, curVer, simTick + DirtyBuildingSwapLagTicks, asyncWorkerEnabled);
                }

                if (pending.TargetApplyTick <= simTick &&
                    (pending.IsEmptyMesh || pending.CompileTask is null || pending.CompileTask.IsCompleted))
                {
                    readyIndices[readyCount] = idx;
                    readyDistSq[readyCount] = focusPoints.IsEmpty
                        ? 0f
                        : ComputeTileFocusDistSq(idx % grid, idx / grid, focusPoints);
                    readyCount++;
                }
            }

            int budget = Math.Min(Math.Max(0, maxSwapsPerTick), _remainingDirtyBuildingSwapsThisStep);
            int swapped = 0;
            while (swapped < budget && readyCount > 0)
            {
                int bestSlot = 0;
                float bestD2 = readyDistSq[0];
                int bestIdx = readyIndices[0];
                for (int i = 1; i < readyCount; i++)
                {
                    float d2 = readyDistSq[i];
                    int idx = readyIndices[i];
                    if (d2 < bestD2 || (d2 == bestD2 && idx < bestIdx))
                    {
                        bestSlot = i;
                        bestD2 = d2;
                        bestIdx = idx;
                    }
                }
                if (!focusPoints.IsEmpty && !float.IsFinite(bestD2))
                {
                    break;
                }

                int last = readyCount - 1;
                readyIndices[bestSlot] = readyIndices[last];
                readyDistSq[bestSlot] = readyDistSq[last];
                readyCount = last;

                var entry = Interlocked.Exchange(ref _pendingDirtyBuildings[bestIdx], null);
                if (entry is null)
                {
                    continue;
                }

                if (!_buildingResidentFlags[bestIdx] && !entry.IsEmptyMesh && world.FreeBodySlots < 2)
                {
                    TryQueueBoundedEviction(world, bestIdx % grid, bestIdx / grid, keepHeightfieldIdx: -1, keepBuildingIdx: bestIdx, keepTreeIdx: -1, maxEvict: 4);
                    if (world.FreeBodySlots < 2)
                    {
                        _pendingDirtyBuildings[bestIdx] = entry;
                        return swapped;
                    }
                }

                Box3DCompiledMesh? compiled = null;
                bool usedAsync = false;
                try
                {
                    if (!entry.IsEmptyMesh)
                    {
                        if (entry.CompileTask is { } compileTask)
                        {
                            usedAsync = true;
                            compiled = compileTask.IsCompletedSuccessfully ? compileTask.Result : null;
                        }
                        else if (entry.Verts is not null && entry.Indices is not null)
                        {
                            compiled = Box3DSoaWorld.CompileMesh(entry.Verts, entry.Indices);
                        }
                    }

                    using (compiled)
                    {
                        if (entry.IsEmptyMesh || compiled is null)
                        {
                            if (_buildingResidentFlags[bestIdx])
                            {
                                world.RemoveBody(_buildingHandles[bestIdx]);
                                _buildingHandles[bestIdx] = default;
                                _buildingResidentFlags[bestIdx] = false;
                                ResidentBuildingTileCount--;
                            }
                        }
                        else if (_buildingResidentFlags[bestIdx])
                        {
                            _buildingHandles[bestIdx] = world.SwapStaticMesh(
                                _buildingHandles[bestIdx],
                                (0f, 0f, 0f),
                                compiled,
                                friction: 0.5f,
                                restitution: 0.05f);
                        }
                        else
                        {
                            var handle = world.AddStaticMesh(
                                BuildingTileStableIdBase + (ulong)bestIdx,
                                (0f, 0f, 0f),
                                compiled,
                                friction: 0.5f,
                                restitution: 0.05f);
                            _buildingHandles[bestIdx] = handle;
                            _buildingResidentFlags[bestIdx] = true;
                            ResidentBuildingTileCount++;
                        }
                    }
                }
                finally
                {
                    entry.Cts?.Dispose();
                }

                _buildingTileActivated[bestIdx] = true;
                _syncedBuildingVersions[bestIdx] = entry.SnapshotVer;
                DirtyTileRebuildCount++;
                if (usedAsync)
                {
                    PendingDirtyBuildingAsyncHits++;
                }
                _remainingDirtyBuildingSwapsThisStep--;
                LastStepDirtyBuildingSwaps++;
                swapped++;

                int latestVer = city.TileColVersions[bestIdx];
                if (latestVer != _syncedBuildingVersions[bestIdx])
                {
                    SchedulePendingDirtyBuilding(city, bestIdx, latestVer, simTick + DirtyBuildingSwapLagTicks, asyncWorkerEnabled);
                }
            }

            return swapped;
        }

        private PendingDirtyBuildingEntry SchedulePendingDirtyBuilding(
            SionCityDestructionState city,
            int idx,
            int snapshotVer,
            int targetApplyTick,
            bool asyncWorkerEnabled)
        {
            const int grid = SionCityCatalog.TileGrid;
            int tx = idx % grid;
            int tz = idx / grid;

            var entry = new PendingDirtyBuildingEntry
            {
                SnapshotVer = snapshotVer,
                TargetApplyTick = targetApplyTick
            };

            if (asyncWorkerEnabled && Volatile.Read(ref _disposed) == 0)
            {
                var snapshot = city.CaptureTileCollisionSnapshot(tx, tz);
                var catalog = city.Catalog;
                var cts = new CancellationTokenSource();
                var ct = cts.Token;
                entry.Cts = cts;
                entry.CompileTask = Task.Run(() =>
                {
                    if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                    {
                        return (Box3DCompiledMesh?)null;
                    }
                    var verts = new List<Vector3>(2048);
                    var indices = new List<int>(4096);
                    catalog.BuildTileCollisionMesh(tx, tz, snapshot, verts, indices);
                    if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0 || indices.Count < 3)
                    {
                        return (Box3DCompiledMesh?)null;
                    }
                    return Box3DSoaWorld.CompileMesh(
                        CollectionsMarshal.AsSpan(verts),
                        CollectionsMarshal.AsSpan(indices));
                });
            }
            else
            {
                city.Catalog.BuildTileCollisionMesh(tx, tz, city.GetCollapsedMask, _scratchBuildingVerts, _scratchBuildingIndices, destructionState: city);
                if (_scratchBuildingIndices.Count < 3)
                {
                    entry.IsEmptyMesh = true;
                }
                else
                {
                    entry.Verts = _scratchBuildingVerts.ToArray();
                    entry.Indices = _scratchBuildingIndices.ToArray();
                }
            }

            _pendingDirtyBuildings[idx] = entry;
            return entry;
        }

        private static float ComputeTileFocusDistSq(int tx, int tz, ReadOnlySpan<(float X, float Z)> focusPoints)
        {
            const int grid = SionCityCatalog.TileGrid;
            const float tileSize = SionCityCatalog.TileSizeMeters;
            const float half = grid * tileSize * 0.5f;
            float tileMinX = -half + tx * tileSize;
            float tileMaxX = tileMinX + tileSize;
            float tileMinZ = -half + tz * tileSize;
            float tileMaxZ = tileMinZ + tileSize;
            float bestD2 = float.PositiveInfinity;
            for (int fi = 0; fi < focusPoints.Length; fi++)
            {
                var fp = focusPoints[fi];
                float dx = fp.X < tileMinX ? (tileMinX - fp.X) : (fp.X > tileMaxX ? (fp.X - tileMaxX) : 0f);
                float dz = fp.Z < tileMinZ ? (tileMinZ - fp.Z) : (fp.Z > tileMaxZ ? (fp.Z - tileMaxZ) : 0f);
                float d2 = dx * dx + dz * dz;
                if (d2 < bestD2)
                {
                    bestD2 = d2;
                }
            }
            return bestD2;
        }

        private void ClearPendingDirtyBuilding(int idx) => ClearPendingDirtyMeshEntry(_pendingDirtyBuildings, idx);

        private void ClearPendingDirtyTree(int idx) => ClearPendingDirtyMeshEntry(_pendingDirtyTrees, idx);

        private void ClearPendingDirtyFloodlight(int idx) => ClearPendingDirtyMeshEntry(_pendingDirtyFloodlights, idx);

        private void ClearPendingDirtyStreet(int idx) => ClearPendingDirtyMeshEntry(_pendingDirtyStreets, idx);

        private static void ClearPendingDirtyMeshEntry(PendingDirtyBuildingEntry?[] table, int idx)
        {
            var entry = Interlocked.Exchange(ref table[idx], null);
            if (entry is null)
            {
                return;
            }
            try
            {
                entry.Cts?.Cancel();
            }
            catch
            {
            }
            if (entry.CompileTask is { } task)
            {
                if (task.IsCompleted)
                {
                    if (task.IsCompletedSuccessfully)
                    {
                        task.Result?.Dispose();
                    }
                    entry.Cts?.Dispose();
                }
                else
                {
                    var cts = entry.Cts;
                    _ = task.ContinueWith(static (t, state) =>
                    {
                        if (t.IsCompletedSuccessfully)
                        {
                            t.Result?.Dispose();
                        }
                        (state as CancellationTokenSource)?.Dispose();
                    }, cts, TaskScheduler.Default);
                }
            }
            else
            {
                entry.Cts?.Dispose();
            }
        }

        private void ClearAllPendingDirtyTrees()
        {
            for (int i = 0; i < _pendingDirtyTrees.Length; i++)
            {
                if (_pendingDirtyTrees[i] is not null)
                {
                    ClearPendingDirtyTree(i);
                }
            }
        }

        private void ClearAllPendingDirtyFloodlights()
        {
            for (int i = 0; i < _pendingDirtyFloodlights.Length; i++)
            {
                if (_pendingDirtyFloodlights[i] is not null)
                {
                    ClearPendingDirtyFloodlight(i);
                }
            }
        }

        private void ClearAllPendingDirtyStreets()
        {
            for (int i = 0; i < _pendingDirtyStreets.Length; i++)
            {
                if (_pendingDirtyStreets[i] is not null)
                {
                    ClearPendingDirtyStreet(i);
                }
            }
        }

        private void ClearAllPendingDirtyBuildings()
        {
            for (int i = 0; i < _pendingDirtyBuildings.Length; i++)
            {
                if (_pendingDirtyBuildings[i] is not null)
                {
                    ClearPendingDirtyBuilding(i);
                }
            }
        }

        public bool SyncBuildingWindow(
            Box3DSoaWorld world,
            SionCityDestructionState? city,
            float centerX,
            float centerZ,
            int halfTileRadius = 1,
            bool rebuildDirtyResident = true)
        {
            if (city is null)
            {
                return false;
            }

            const int grid = SionCityCatalog.TileGrid;
            const float tileSize = SionCityCatalog.TileSizeMeters;
            const float half = grid * tileSize * 0.5f;
            int cx = Math.Clamp((int)MathF.Floor((centerX + half) / tileSize), 0, grid - 1);
            int cz = Math.Clamp((int)MathF.Floor((centerZ + half) / tileSize), 0, grid - 1);
            int minTx = Math.Max(0, cx - halfTileRadius);
            int maxTx = Math.Min(grid - 1, cx + halfTileRadius);
            int minTz = Math.Max(0, cz - halfTileRadius);
            int maxTz = Math.Min(grid - 1, cz + halfTileRadius);

            Span<bool> windowMask = stackalloc bool[MaxTiles];
            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    windowMask[tz * grid + tx] = true;
                }
            }
            float minX = -half + minTx * tileSize;
            float maxX = -half + (maxTx + 1) * tileSize;
            float minZ = -half + minTz * tileSize;
            float maxZ = -half + (maxTz + 1) * tileSize;
            city.MarkOwnerTilesInBox(minX, minZ, maxX, maxZ, windowMask);

            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    int idx = tz * grid + tx;
                    if (_buildingTileActivated[idx] && !windowMask[idx])
                    {
                        ClearPendingDirtyBuilding(idx);
                        if (_buildingResidentFlags[idx])
                        {
                            world.RemoveBody(_buildingHandles[idx]);
                            _buildingHandles[idx] = default;
                            _buildingResidentFlags[idx] = false;
                            ResidentBuildingTileCount--;
                        }
                        _buildingTileActivated[idx] = false;
                        _syncedBuildingVersions[idx] = 0;
                    }
                }
            }

            bool deferredDirty = false;
            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    int idx = tz * grid + tx;
                    if (windowMask[idx])
                    {
                        if (!rebuildDirtyResident && _buildingTileActivated[idx])
                        {
                            _buildingLastUsedTick[idx] = _buildingSyncTick;
                            if (city.TileColVersions[idx] != _syncedBuildingVersions[idx])
                            {
                                deferredDirty = true;
                            }
                            continue;
                        }
                        EnsureBuildingTileResident(world, city, tx, tz);
                    }
                }
            }
            return deferredDirty;
        }

        public void EnsureBuildingTilesAlongRay(
            Box3DSoaWorld world,
            SionCityDestructionState? city,
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            float maxDistance)
        {
            if (city is null || maxDistance <= 0f)
            {
                return;
            }

            float clampedDist = MathF.Min(maxDistance, 256f);
            Span<int> tileIndices = stackalloc int[64];
            int count = city.CollectIntersectingBuildingTiles(ox, oy, oz, dx, dy, dz, clampedDist, tileIndices);
            for (int i = 0; i < count; i++)
            {
                int idx = tileIndices[i];
                int tx = idx % SionCityCatalog.TileGrid;
                int tz = idx / SionCityCatalog.TileGrid;
                if (_buildingTileActivated[idx])
                {
                    _buildingLastUsedTick[idx] = _buildingSyncTick;
                    continue;
                }
                if (_remainingColdRayBuildingTilesThisStep <= 0)
                {
                    continue;
                }
                if (EnsureBuildingTileResident(world, city, tx, tz) &&
                    _remainingColdRayBuildingTilesThisStep < int.MaxValue)
                {
                    _remainingColdRayBuildingTilesThisStep--;
                }
            }
        }

        public bool EnsureTreeTileResident(Box3DSoaWorld world, SionTreeDestructionState? trees, int tx, int tz)
        {
            if (trees is null || trees.Catalog.Count == 0)
            {
                return false;
            }
            if ((uint)tx >= (uint)SionTreeCatalog.TileGrid || (uint)tz >= (uint)SionTreeCatalog.TileGrid)
            {
                return false;
            }

            int idx = tz * SionTreeCatalog.TileGrid + tx;
            ClearPendingDirtyTree(idx);
            _treeLastUsedTick[idx] = _treeSyncTick;
            int curVer = trees.TileColVersions[idx];
            bool wasActivated = _treeTileActivated[idx];
            if (wasActivated && _syncedTreeVersions[idx] == curVer)
            {
                return false;
            }

            bool hasTreeMesh = trees.BuildTileTrunkCollisionMesh(tx, tz, _scratchTreeVerts, _scratchTreeIndices);
            if (_treeResidentFlags[idx])
            {
                if (hasTreeMesh)
                {
                    using var compiled = Box3DSoaWorld.CompileMesh(
                        CollectionsMarshal.AsSpan(_scratchTreeVerts),
                        CollectionsMarshal.AsSpan(_scratchTreeIndices));
                    _treeHandles[idx] = world.SwapStaticMesh(
                        _treeHandles[idx],
                        (0f, 0f, 0f),
                        compiled,
                        friction: 0.45f,
                        restitution: 0.05f);
                }
                else
                {
                    world.RemoveBody(_treeHandles[idx]);
                    _treeHandles[idx] = default;
                    _treeResidentFlags[idx] = false;
                    ResidentTreeTileCount--;
                }
                _treeTileActivated[idx] = true;
                _syncedTreeVersions[idx] = curVer;
                if (wasActivated) DirtyTileRebuildCount++;
                return true;
            }

            if (hasTreeMesh)
            {
                if (world.FreeBodySlots < 4)
                {
                    TryQueueBoundedEviction(world, tx, tz, keepHeightfieldIdx: -1, keepBuildingIdx: -1, keepTreeIdx: idx, maxEvict: 4);
                }
                if (world.FreeBodySlots < 2)
                {
                    return false;
                }
                var handle = world.AddStaticMesh(
                    TreeTileStableIdBase + (ulong)idx,
                    (0f, 0f, 0f),
                    CollectionsMarshal.AsSpan(_scratchTreeVerts),
                    CollectionsMarshal.AsSpan(_scratchTreeIndices),
                    friction: 0.45f,
                    restitution: 0.05f);
                _treeHandles[idx] = handle;
                _treeResidentFlags[idx] = true;
                ResidentTreeTileCount++;
            }

            _treeTileActivated[idx] = true;
            _syncedTreeVersions[idx] = curVer;
            if (wasActivated) DirtyTileRebuildCount++;
            return true;
        }

        public void SyncNeededTreeTiles(
            Box3DSoaWorld world,
            SionTreeDestructionState? trees,
            ReadOnlySpan<bool> needed,
            ReadOnlySpan<bool> immediate = default,
            int maxNewPrefetchPerTick = int.MaxValue,
            int maxImmediatePerTick = int.MaxValue,
            ReadOnlySpan<(float X, float Z)> focusPoints = default)
        {
            if (trees is null || trees.Catalog.Count == 0)
            {
                return;
            }

            const int grid = SionTreeCatalog.TileGrid;
            _treeSyncTick++;
            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    int idx = tz * grid + tx;
                    bool keep = needed[idx] || (!immediate.IsEmpty && immediate[idx]);
                    if (keep)
                    {
                        _treeLastUsedTick[idx] = _treeSyncTick;
                        continue;
                    }
                    if (_treeTileActivated[idx] && (_treeSyncTick - _treeLastUsedTick[idx]) > RayTileGraceTicks)
                    {
                        if (_treeResidentFlags[idx])
                        {
                            world.RemoveBody(_treeHandles[idx]);
                            _treeHandles[idx] = default;
                            _treeResidentFlags[idx] = false;
                            ResidentTreeTileCount--;
                        }
                        _treeTileActivated[idx] = false;
                        _syncedTreeVersions[idx] = 0;
                    }
                }
            }

            int immediateBuilt = 0;
            if (!immediate.IsEmpty && maxImmediatePerTick > 0)
            {
                Span<int> immIndices = stackalloc int[MaxTiles];
                Span<float> immDistSq = stackalloc float[MaxTiles];
                int immCount = CollectImmediateCandidates(
                    grid, SionTreeCatalog.TileSizeMeters, SionTreeCatalog.ArenaHalfExtent,
                    immediate, _treeTileActivated, focusPoints, immIndices, immDistSq);
                while (immediateBuilt < maxImmediatePerTick && immCount > 0)
                {
                    int idx = PopBestCandidate(immIndices, immDistSq, ref immCount);
                    if (EnsureTreeTileResident(world, trees, idx % grid, idx / grid))
                    {
                        immediateBuilt++;
                    }
                }
            }
            if (maxImmediatePerTick < int.MaxValue && immediateBuilt >= maxImmediatePerTick)
            {
                return;
            }

            int effectivePrefetchCap = maxImmediatePerTick < int.MaxValue
                ? Math.Max(0, maxNewPrefetchPerTick - immediateBuilt)
                : maxNewPrefetchPerTick;

            int newPrefetch = 0;
            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    if (newPrefetch >= effectivePrefetchCap)
                    {
                        return;
                    }
                    int idx = tz * grid + tx;
                    if (needed[idx] && !_treeTileActivated[idx])
                    {
                        if (EnsureTreeTileResident(world, trees, tx, tz))
                        {
                            newPrefetch++;
                        }
                    }
                }
            }
        }

        public int FlushDirtyTreeTiles(Box3DSoaWorld world, SionTreeDestructionState? trees, int maxTilesPerTick = 4)
        {
            if (trees is null || trees.Catalog.Count == 0 || maxTilesPerTick <= 0)
            {
                return 0;
            }

            int rebuilt = 0;
            const int grid = SionTreeCatalog.TileGrid;
            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    int idx = tz * grid + tx;
                    if (trees.TileColVersions[idx] != _syncedTreeVersions[idx])
                    {
                        if (!_treeTileActivated[idx])
                        {
                            _syncedTreeVersions[idx] = trees.TileColVersions[idx];
                            continue;
                        }
                        if (world.FreeBodySlots < 8)
                        {
                            return rebuilt;
                        }
                        if (EnsureTreeTileResident(world, trees, tx, tz))
                        {
                            rebuilt++;
                            if (rebuilt >= maxTilesPerTick)
                            {
                                return rebuilt;
                            }
                        }
                    }
                }
            }
            return rebuilt;
        }

        public int StepDirtyTreeTiles(
            Box3DSoaWorld world,
            SionTreeDestructionState? trees,
            int simTick,
            ReadOnlySpan<(float X, float Z)> focusPoints = default,
            int maxSwapsPerTick = 1,
            bool asyncWorkerEnabled = true)
        {
            if (trees is null || trees.Catalog.Count == 0)
            {
                return 0;
            }

            const int grid = SionTreeCatalog.TileGrid;
            Span<int> readyIndices = stackalloc int[MaxTiles];
            Span<float> readyDistSq = stackalloc float[MaxTiles];
            int readyCount = 0;

            for (int idx = 0; idx < MaxTiles; idx++)
            {
                int curVer = trees.TileColVersions[idx];
                if (!_treeTileActivated[idx])
                {
                    if (_pendingDirtyTrees[idx] is not null)
                    {
                        ClearPendingDirtyTree(idx);
                    }
                    _syncedTreeVersions[idx] = curVer;
                    continue;
                }

                if (_syncedTreeVersions[idx] == curVer)
                {
                    if (_pendingDirtyTrees[idx] is not null)
                    {
                        ClearPendingDirtyTree(idx);
                    }
                    continue;
                }

                var pending = _pendingDirtyTrees[idx];
                if (pending is not null && pending.SnapshotVer != curVer)
                {
                    ClearPendingDirtyTree(idx);
                    pending = null;
                }
                if (pending is null)
                {
                    pending = SchedulePendingDirtyTree(trees, idx, curVer, simTick, asyncWorkerEnabled);
                }

                if (pending.TargetApplyTick <= simTick &&
                    (pending.IsEmptyMesh || pending.CompileTask is null || pending.CompileTask.IsCompleted))
                {
                    readyIndices[readyCount] = idx;
                    readyDistSq[readyCount] = focusPoints.IsEmpty
                        ? 0f
                        : ComputeTileFocusDistSq(idx % grid, idx / grid, focusPoints);
                    readyCount++;
                }
            }

            int budget = Math.Max(0, maxSwapsPerTick);
            int swapped = 0;
            while (swapped < budget && readyCount > 0)
            {
                int bestSlot = 0;
                float bestD2 = readyDistSq[0];
                int bestIdx = readyIndices[0];
                for (int i = 1; i < readyCount; i++)
                {
                    float d2 = readyDistSq[i];
                    int idx = readyIndices[i];
                    if (d2 < bestD2 || (d2 == bestD2 && idx < bestIdx))
                    {
                        bestSlot = i;
                        bestD2 = d2;
                        bestIdx = idx;
                    }
                }
                if (!focusPoints.IsEmpty && !float.IsFinite(bestD2))
                {
                    break;
                }

                int last = readyCount - 1;
                readyIndices[bestSlot] = readyIndices[last];
                readyDistSq[bestSlot] = readyDistSq[last];
                readyCount = last;

                var entry = Interlocked.Exchange(ref _pendingDirtyTrees[bestIdx], null);
                if (entry is null)
                {
                    continue;
                }

                if (!_treeResidentFlags[bestIdx] && !entry.IsEmptyMesh && world.FreeBodySlots < 2)
                {
                    TryQueueBoundedEviction(world, bestIdx % grid, bestIdx / grid, keepHeightfieldIdx: -1, keepBuildingIdx: -1, keepTreeIdx: bestIdx, maxEvict: 4);
                    if (world.FreeBodySlots < 2)
                    {
                        _pendingDirtyTrees[bestIdx] = entry;
                        return swapped;
                    }
                }

                Box3DCompiledMesh? compiled = null;
                try
                {
                    if (!entry.IsEmptyMesh)
                    {
                        if (entry.CompileTask is { } compileTask)
                        {
                            compiled = compileTask.IsCompletedSuccessfully ? compileTask.Result : null;
                        }
                        else if (entry.Verts is not null && entry.Indices is not null)
                        {
                            compiled = Box3DSoaWorld.CompileMesh(entry.Verts, entry.Indices);
                        }
                    }

                    using (compiled)
                    {
                        if (entry.IsEmptyMesh || compiled is null)
                        {
                            if (_treeResidentFlags[bestIdx])
                            {
                                world.RemoveBody(_treeHandles[bestIdx]);
                                _treeHandles[bestIdx] = default;
                                _treeResidentFlags[bestIdx] = false;
                                ResidentTreeTileCount--;
                            }
                        }
                        else if (_treeResidentFlags[bestIdx])
                        {
                            _treeHandles[bestIdx] = world.SwapStaticMesh(
                                _treeHandles[bestIdx],
                                (0f, 0f, 0f),
                                compiled,
                                friction: 0.45f,
                                restitution: 0.05f);
                        }
                        else
                        {
                            var handle = world.AddStaticMesh(
                                TreeTileStableIdBase + (ulong)bestIdx,
                                (0f, 0f, 0f),
                                compiled,
                                friction: 0.45f,
                                restitution: 0.05f);
                            _treeHandles[bestIdx] = handle;
                            _treeResidentFlags[bestIdx] = true;
                            ResidentTreeTileCount++;
                        }
                    }
                }
                finally
                {
                    entry.Cts?.Dispose();
                }

                _treeTileActivated[bestIdx] = true;
                _syncedTreeVersions[bestIdx] = entry.SnapshotVer;
                DirtyTileRebuildCount++;
                swapped++;

                int latestVer = trees.TileColVersions[bestIdx];
                if (latestVer != _syncedTreeVersions[bestIdx])
                {
                    SchedulePendingDirtyTree(trees, bestIdx, latestVer, simTick, asyncWorkerEnabled);
                }
            }

            return swapped;
        }

        private PendingDirtyBuildingEntry SchedulePendingDirtyTree(
            SionTreeDestructionState trees,
            int idx,
            int snapshotVer,
            int targetApplyTick,
            bool asyncWorkerEnabled)
        {
            const int grid = SionTreeCatalog.TileGrid;
            int tx = idx % grid;
            int tz = idx / grid;

            var snapshot = trees.CaptureTileTrunkSnapshot(tx, tz);
            var entry = new PendingDirtyBuildingEntry
            {
                SnapshotVer = snapshotVer,
                TargetApplyTick = targetApplyTick
            };

            if (snapshot.IsEmpty)
            {
                entry.IsEmptyMesh = true;
            }
            else if (asyncWorkerEnabled && Volatile.Read(ref _disposed) == 0)
            {
                var cts = new CancellationTokenSource();
                var ct = cts.Token;
                entry.Cts = cts;
                entry.CompileTask = Task.Run(() =>
                {
                    if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                    {
                        return (Box3DCompiledMesh?)null;
                    }
                    var verts = new List<Vector3>(512);
                    var indices = new List<int>(1536);
                    if (!SionTreeDestructionState.BuildTileTrunkCollisionMesh(in snapshot, verts, indices) ||
                        ct.IsCancellationRequested ||
                        Volatile.Read(ref _disposed) != 0)
                    {
                        return (Box3DCompiledMesh?)null;
                    }
                    return Box3DSoaWorld.CompileMesh(
                        CollectionsMarshal.AsSpan(verts),
                        CollectionsMarshal.AsSpan(indices));
                });
            }
            else
            {
                if (!SionTreeDestructionState.BuildTileTrunkCollisionMesh(in snapshot, _scratchTreeVerts, _scratchTreeIndices))
                {
                    entry.IsEmptyMesh = true;
                }
                else
                {
                    entry.Verts = _scratchTreeVerts.ToArray();
                    entry.Indices = _scratchTreeIndices.ToArray();
                }
            }

            _pendingDirtyTrees[idx] = entry;
            return entry;
        }

        public bool SyncTreeWindow(
            Box3DSoaWorld world,
            SionTreeDestructionState? trees,
            float centerX,
            float centerZ,
            int halfTileRadius = 1,
            bool rebuildDirtyResident = true)
        {
            if (trees is null || trees.Catalog.Count == 0)
            {
                return false;
            }

            const int grid = SionTreeCatalog.TileGrid;
            int cx = Math.Clamp((int)MathF.Floor((centerX + SionTreeCatalog.ArenaHalfExtent) / SionTreeCatalog.TileSizeMeters), 0, grid - 1);
            int cz = Math.Clamp((int)MathF.Floor((centerZ + SionTreeCatalog.ArenaHalfExtent) / SionTreeCatalog.TileSizeMeters), 0, grid - 1);
            int minTx = Math.Max(0, cx - halfTileRadius);
            int maxTx = Math.Min(grid - 1, cx + halfTileRadius);
            int minTz = Math.Max(0, cz - halfTileRadius);
            int maxTz = Math.Min(grid - 1, cz + halfTileRadius);

            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    int idx = tz * grid + tx;
                    if (_treeTileActivated[idx] && (tx < minTx || tx > maxTx || tz < minTz || tz > maxTz))
                    {
                        if (_treeResidentFlags[idx])
                        {
                            world.RemoveBody(_treeHandles[idx]);
                            _treeHandles[idx] = default;
                            _treeResidentFlags[idx] = false;
                            ResidentTreeTileCount--;
                        }
                        _treeTileActivated[idx] = false;
                        _syncedTreeVersions[idx] = 0;
                    }
                }
            }

            bool deferredDirty = false;
            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    int idx = tz * grid + tx;
                    if (!rebuildDirtyResident && _treeTileActivated[idx])
                    {
                        _treeLastUsedTick[idx] = _treeSyncTick;
                        if (trees.TileColVersions[idx] != _syncedTreeVersions[idx])
                        {
                            deferredDirty = true;
                        }
                        continue;
                    }
                    EnsureTreeTileResident(world, trees, tx, tz);
                }
            }
            return deferredDirty;
        }

        public void EnsureTreeTilesAlongRay(
            Box3DSoaWorld world,
            SionTreeDestructionState? trees,
            float ox, float oz,
            float dx, float dz,
            float maxDistance)
        {
            if (trees is null || trees.Catalog.Count == 0 || maxDistance <= 0f)
            {
                return;
            }

            const float half = SionTreeCatalog.ArenaHalfExtent;
            const float tileSize = SionTreeCatalog.TileSizeMeters;
            const int grid = SionTreeCatalog.TileGrid;

            float tMin = 0f;
            float tMax = maxDistance;
            if (!SlabClip(ox, dx, -half, half, ref tMin, ref tMax)) return;
            if (!SlabClip(oz, dz, -half, half, ref tMin, ref tMax)) return;

            float sx = ox + dx * tMin;
            float sz = oz + dz * tMin;
            int tx = Math.Clamp((int)MathF.Floor((sx + half) / tileSize), 0, grid - 1);
            int tz = Math.Clamp((int)MathF.Floor((sz + half) / tileSize), 0, grid - 1);

            float ex = ox + dx * tMax;
            float ez = oz + dz * tMax;
            int endTx = Math.Clamp((int)MathF.Floor((ex + half) / tileSize), 0, grid - 1);
            int endTz = Math.Clamp((int)MathF.Floor((ez + half) / tileSize), 0, grid - 1);

            int stepX = dx > 1e-9f ? 1 : (dx < -1e-9f ? -1 : 0);
            int stepZ = dz > 1e-9f ? 1 : (dz < -1e-9f ? -1 : 0);
            float tDeltaX = stepX != 0 ? tileSize / MathF.Abs(dx) : float.PositiveInfinity;
            float tDeltaZ = stepZ != 0 ? tileSize / MathF.Abs(dz) : float.PositiveInfinity;

            float nextBoundaryX = -half + (tx + (stepX > 0 ? 1 : 0)) * tileSize;
            float nextBoundaryZ = -half + (tz + (stepZ > 0 ? 1 : 0)) * tileSize;
            float tMaxX = stepX != 0 ? tMin + MathF.Max(0f, (nextBoundaryX - sx) / dx) : float.PositiveInfinity;
            float tMaxZ = stepZ != 0 ? tMin + MathF.Max(0f, (nextBoundaryZ - sz) / dz) : float.PositiveInfinity;

            const int maxSteps = grid * 2 + 4;
            for (int iter = 0; iter < maxSteps; iter++)
            {
                EnsureTreeTileResident(world, trees, tx, tz);
                if (tx == endTx && tz == endTz)
                {
                    break;
                }

                float curT;
                if (tMaxX <= tMaxZ)
                {
                    curT = tMaxX;
                    tMaxX += tDeltaX;
                    tx += stepX;
                }
                else
                {
                    curT = tMaxZ;
                    tMaxZ += tDeltaZ;
                    tz += stepZ;
                }

                if ((uint)tx >= grid || (uint)tz >= grid || curT > tMax)
                {
                    break;
                }
            }

            if ((uint)endTx < grid && (uint)endTz < grid)
            {
                EnsureTreeTileResident(world, trees, endTx, endTz);
            }
        }

        public bool EnsureFloodlightTileResident(Box3DSoaWorld world, SionFloodlightDestructionState? floodlights, int tx, int tz)
        {
            if (floodlights is null || floodlights.Catalog.Count == 0)
            {
                return false;
            }
            if ((uint)tx >= (uint)SionFloodlightCatalog.TileGrid || (uint)tz >= (uint)SionFloodlightCatalog.TileGrid)
            {
                return false;
            }

            // Ensure every owner tile whose tower geometry (+/-OverhangMarginM) overlaps tile (tx, tz)
            // is resident so boundary-overhanging towers (e.g. Tower #12) register first-shot hits from adjacent tiles.
            ReadOnlySpan<int> ownerTiles = floodlights.Catalog.GetPrewarmOwnerTiles(tx, tz);
            if (ownerTiles.IsEmpty)
            {
                return false;
            }

            bool anyBuilt = false;
            for (int i = 0; i < ownerTiles.Length; i++)
            {
                int ownerIdx = ownerTiles[i];
                int oTx = ownerIdx % SionFloodlightCatalog.TileGrid;
                int oTz = ownerIdx / SionFloodlightCatalog.TileGrid;
                if (EnsureSingleOwnerFloodlightTileResident(world, floodlights, oTx, oTz))
                {
                    anyBuilt = true;
                }
            }
            return anyBuilt;
        }

        private bool EnsureSingleOwnerFloodlightTileResident(Box3DSoaWorld world, SionFloodlightDestructionState floodlights, int tx, int tz)
        {
            if (floodlights.Catalog.GetTileTowerIndices(tx, tz).IsEmpty)
            {
                return false;
            }

            int idx = tz * SionFloodlightCatalog.TileGrid + tx;
            ClearPendingDirtyFloodlight(idx);
            _floodlightLastUsedTick[idx] = _floodlightSyncTick;
            int curVer = floodlights.TileColVersions[idx];
            bool wasActivated = _floodlightTileActivated[idx];
            if (wasActivated && _syncedFloodlightVersions[idx] == curVer)
            {
                return false;
            }

            bool hasMesh = floodlights.BuildTileCollisionMesh(tx, tz, _scratchFloodlightVerts, _scratchFloodlightIndices);
            if (_floodlightResidentFlags[idx])
            {
                if (hasMesh)
                {
                    using var compiled = Box3DSoaWorld.CompileMesh(
                        CollectionsMarshal.AsSpan(_scratchFloodlightVerts),
                        CollectionsMarshal.AsSpan(_scratchFloodlightIndices));
                    _floodlightHandles[idx] = world.SwapStaticMesh(
                        _floodlightHandles[idx],
                        (0f, 0f, 0f),
                        compiled,
                        friction: 0.45f,
                        restitution: 0.05f);
                }
                else
                {
                    world.RemoveBody(_floodlightHandles[idx]);
                    _floodlightHandles[idx] = default;
                    _floodlightResidentFlags[idx] = false;
                    ResidentFloodlightTileCount--;
                }
                _floodlightTileActivated[idx] = true;
                _syncedFloodlightVersions[idx] = curVer;
                if (wasActivated) DirtyTileRebuildCount++;
                return true;
            }

            if (hasMesh)
            {
                if (world.FreeBodySlots < 4)
                {
                    TryQueueBoundedEviction(world, tx, tz, keepHeightfieldIdx: -1, keepBuildingIdx: -1, keepTreeIdx: -1, maxEvict: 4);
                }
                if (world.FreeBodySlots < 2)
                {
                    return false;
                }
                var handle = world.AddStaticMesh(
                    FloodlightTileStableIdBase + (ulong)idx,
                    (0f, 0f, 0f),
                    CollectionsMarshal.AsSpan(_scratchFloodlightVerts),
                    CollectionsMarshal.AsSpan(_scratchFloodlightIndices),
                    friction: 0.45f,
                    restitution: 0.05f);
                _floodlightHandles[idx] = handle;
                _floodlightResidentFlags[idx] = true;
                ResidentFloodlightTileCount++;
            }

            _floodlightTileActivated[idx] = true;
            _syncedFloodlightVersions[idx] = curVer;
            if (wasActivated) DirtyTileRebuildCount++;
            return true;
        }

        public void SyncNeededFloodlightTiles(
            Box3DSoaWorld world,
            SionFloodlightDestructionState? floodlights,
            ReadOnlySpan<bool> needed,
            ReadOnlySpan<bool> immediate = default,
            int maxNewPrefetchPerTick = int.MaxValue,
            int maxImmediatePerTick = int.MaxValue,
            ReadOnlySpan<(float X, float Z)> focusPoints = default)
        {
            if (floodlights is null || floodlights.Catalog.Count == 0)
            {
                return;
            }

            const int grid = SionFloodlightCatalog.TileGrid;
            _floodlightSyncTick++;

            Span<bool> expandedKeep = stackalloc bool[MaxTiles];
            Span<bool> expandedImmediate = stackalloc bool[MaxTiles];
            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    int idx = tz * grid + tx;
                    bool isImm = !immediate.IsEmpty && immediate[idx];
                    bool isKeep = needed[idx] || isImm;
                    if (!isKeep)
                    {
                        continue;
                    }
                    ReadOnlySpan<int> owners = floodlights.Catalog.GetPrewarmOwnerTiles(tx, tz);
                    for (int k = 0; k < owners.Length; k++)
                    {
                        expandedKeep[owners[k]] = true;
                        if (isImm)
                        {
                            expandedImmediate[owners[k]] = true;
                        }
                    }
                }
            }

            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    int idx = tz * grid + tx;
                    if (expandedKeep[idx])
                    {
                        _floodlightLastUsedTick[idx] = _floodlightSyncTick;
                        continue;
                    }
                    if (_floodlightTileActivated[idx] && (_floodlightSyncTick - _floodlightLastUsedTick[idx]) > RayTileGraceTicks)
                    {
                        if (_floodlightResidentFlags[idx])
                        {
                            world.RemoveBody(_floodlightHandles[idx]);
                            _floodlightHandles[idx] = default;
                            _floodlightResidentFlags[idx] = false;
                            ResidentFloodlightTileCount--;
                        }
                        _floodlightTileActivated[idx] = false;
                        _syncedFloodlightVersions[idx] = 0;
                    }
                }
            }

            int immediateBuilt = 0;
            if (maxImmediatePerTick > 0)
            {
                Span<int> immIndices = stackalloc int[MaxTiles];
                Span<float> immDistSq = stackalloc float[MaxTiles];
                int immCount = CollectImmediateCandidates(
                    grid, SionFloodlightCatalog.TileSizeMeters, SionFloodlightCatalog.ArenaHalfExtent,
                    expandedImmediate, _floodlightTileActivated, focusPoints, immIndices, immDistSq);
                while (immediateBuilt < maxImmediatePerTick && immCount > 0)
                {
                    int idx = PopBestCandidate(immIndices, immDistSq, ref immCount);
                    if (EnsureSingleOwnerFloodlightTileResident(world, floodlights, idx % grid, idx / grid))
                    {
                        immediateBuilt++;
                    }
                }
            }
            if (maxImmediatePerTick < int.MaxValue && immediateBuilt >= maxImmediatePerTick)
            {
                return;
            }

            int effectivePrefetchCap = maxImmediatePerTick < int.MaxValue
                ? Math.Max(0, maxNewPrefetchPerTick - immediateBuilt)
                : maxNewPrefetchPerTick;

            int newPrefetch = 0;
            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    if (newPrefetch >= effectivePrefetchCap)
                    {
                        return;
                    }
                    int idx = tz * grid + tx;
                    if (expandedKeep[idx] && !_floodlightTileActivated[idx])
                    {
                        if (EnsureSingleOwnerFloodlightTileResident(world, floodlights, tx, tz))
                        {
                            newPrefetch++;
                        }
                    }
                }
            }
        }

        public int FlushDirtyFloodlightTiles(Box3DSoaWorld world, SionFloodlightDestructionState? floodlights, int maxTilesPerTick = 4)
        {
            if (floodlights is null || floodlights.Catalog.Count == 0 || maxTilesPerTick <= 0)
            {
                return 0;
            }

            int rebuilt = 0;
            const int grid = SionFloodlightCatalog.TileGrid;
            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    int idx = tz * grid + tx;
                    if (floodlights.TileColVersions[idx] != _syncedFloodlightVersions[idx])
                    {
                        if (!_floodlightTileActivated[idx])
                        {
                            _syncedFloodlightVersions[idx] = floodlights.TileColVersions[idx];
                            continue;
                        }
                        if (world.FreeBodySlots < 8)
                        {
                            return rebuilt;
                        }
                        if (EnsureFloodlightTileResident(world, floodlights, tx, tz))
                        {
                            rebuilt++;
                            if (rebuilt >= maxTilesPerTick)
                            {
                                return rebuilt;
                            }
                        }
                    }
                }
            }
            return rebuilt;
        }

        public int StepDirtyFloodlightTiles(
            Box3DSoaWorld world,
            SionFloodlightDestructionState? floodlights,
            int simTick,
            ReadOnlySpan<(float X, float Z)> focusPoints = default,
            int maxSwapsPerTick = 1,
            bool asyncWorkerEnabled = true)
        {
            if (floodlights is null || floodlights.Catalog.Count == 0)
            {
                return 0;
            }

            const int grid = SionFloodlightCatalog.TileGrid;
            Span<int> readyIndices = stackalloc int[MaxTiles];
            Span<float> readyDistSq = stackalloc float[MaxTiles];
            int readyCount = 0;

            for (int idx = 0; idx < MaxTiles; idx++)
            {
                int curVer = floodlights.TileColVersions[idx];
                if (!_floodlightTileActivated[idx])
                {
                    if (_pendingDirtyFloodlights[idx] is not null)
                    {
                        ClearPendingDirtyFloodlight(idx);
                    }
                    _syncedFloodlightVersions[idx] = curVer;
                    continue;
                }

                if (_syncedFloodlightVersions[idx] == curVer)
                {
                    if (_pendingDirtyFloodlights[idx] is not null)
                    {
                        ClearPendingDirtyFloodlight(idx);
                    }
                    continue;
                }

                var pending = _pendingDirtyFloodlights[idx];
                if (pending is not null && pending.SnapshotVer != curVer)
                {
                    ClearPendingDirtyFloodlight(idx);
                    pending = null;
                }
                if (pending is null)
                {
                    pending = SchedulePendingDirtyFloodlight(floodlights, idx, curVer, simTick, asyncWorkerEnabled);
                }

                if (pending.TargetApplyTick <= simTick &&
                    (pending.IsEmptyMesh || pending.CompileTask is null || pending.CompileTask.IsCompleted))
                {
                    readyIndices[readyCount] = idx;
                    readyDistSq[readyCount] = focusPoints.IsEmpty
                        ? 0f
                        : ComputeTileFocusDistSq(idx % grid, idx / grid, focusPoints);
                    readyCount++;
                }
            }

            int budget = Math.Max(0, maxSwapsPerTick);
            int swapped = 0;
            while (swapped < budget && readyCount > 0)
            {
                int bestSlot = 0;
                float bestD2 = readyDistSq[0];
                int bestIdx = readyIndices[0];
                for (int i = 1; i < readyCount; i++)
                {
                    float d2 = readyDistSq[i];
                    int idx = readyIndices[i];
                    if (d2 < bestD2 || (d2 == bestD2 && idx < bestIdx))
                    {
                        bestSlot = i;
                        bestD2 = d2;
                        bestIdx = idx;
                    }
                }
                if (!focusPoints.IsEmpty && !float.IsFinite(bestD2))
                {
                    break;
                }

                int last = readyCount - 1;
                readyIndices[bestSlot] = readyIndices[last];
                readyDistSq[bestSlot] = readyDistSq[last];
                readyCount = last;

                var entry = Interlocked.Exchange(ref _pendingDirtyFloodlights[bestIdx], null);
                if (entry is null)
                {
                    continue;
                }

                if (!_floodlightResidentFlags[bestIdx] && !entry.IsEmptyMesh && world.FreeBodySlots < 2)
                {
                    TryQueueBoundedEviction(world, bestIdx % grid, bestIdx / grid, keepHeightfieldIdx: -1, keepBuildingIdx: -1, keepTreeIdx: -1, maxEvict: 4);
                    if (world.FreeBodySlots < 2)
                    {
                        _pendingDirtyFloodlights[bestIdx] = entry;
                        return swapped;
                    }
                }

                Box3DCompiledMesh? compiled = null;
                try
                {
                    if (!entry.IsEmptyMesh)
                    {
                        if (entry.CompileTask is { } compileTask)
                        {
                            compiled = compileTask.IsCompletedSuccessfully ? compileTask.Result : null;
                        }
                        else if (entry.Verts is not null && entry.Indices is not null)
                        {
                            compiled = Box3DSoaWorld.CompileMesh(entry.Verts, entry.Indices);
                        }
                    }

                    using (compiled)
                    {
                        if (entry.IsEmptyMesh || compiled is null)
                        {
                            if (_floodlightResidentFlags[bestIdx])
                            {
                                world.RemoveBody(_floodlightHandles[bestIdx]);
                                _floodlightHandles[bestIdx] = default;
                                _floodlightResidentFlags[bestIdx] = false;
                                ResidentFloodlightTileCount--;
                            }
                        }
                        else if (_floodlightResidentFlags[bestIdx])
                        {
                            _floodlightHandles[bestIdx] = world.SwapStaticMesh(
                                _floodlightHandles[bestIdx],
                                (0f, 0f, 0f),
                                compiled,
                                friction: 0.45f,
                                restitution: 0.05f);
                        }
                        else
                        {
                            var handle = world.AddStaticMesh(
                                FloodlightTileStableIdBase + (ulong)bestIdx,
                                (0f, 0f, 0f),
                                compiled,
                                friction: 0.45f,
                                restitution: 0.05f);
                            _floodlightHandles[bestIdx] = handle;
                            _floodlightResidentFlags[bestIdx] = true;
                            ResidentFloodlightTileCount++;
                        }
                    }
                }
                finally
                {
                    entry.Cts?.Dispose();
                }

                _floodlightTileActivated[bestIdx] = true;
                _syncedFloodlightVersions[bestIdx] = entry.SnapshotVer;
                DirtyTileRebuildCount++;
                swapped++;

                int latestVer = floodlights.TileColVersions[bestIdx];
                if (latestVer != _syncedFloodlightVersions[bestIdx])
                {
                    SchedulePendingDirtyFloodlight(floodlights, bestIdx, latestVer, simTick, asyncWorkerEnabled);
                }
            }

            return swapped;
        }

        private PendingDirtyBuildingEntry SchedulePendingDirtyFloodlight(
            SionFloodlightDestructionState floodlights,
            int idx,
            int snapshotVer,
            int targetApplyTick,
            bool asyncWorkerEnabled)
        {
            const int grid = SionFloodlightCatalog.TileGrid;
            int tx = idx % grid;
            int tz = idx / grid;

            var snapshot = floodlights.CaptureTileFloodlightSnapshot(tx, tz);
            var entry = new PendingDirtyBuildingEntry
            {
                SnapshotVer = snapshotVer,
                TargetApplyTick = targetApplyTick
            };

            if (snapshot.IsEmpty)
            {
                entry.IsEmptyMesh = true;
            }
            else if (asyncWorkerEnabled && Volatile.Read(ref _disposed) == 0)
            {
                var cts = new CancellationTokenSource();
                var ct = cts.Token;
                entry.Cts = cts;
                entry.CompileTask = Task.Run(() =>
                {
                    if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                    {
                        return (Box3DCompiledMesh?)null;
                    }
                    var verts = new List<Vector3>(96);
                    var indices = new List<int>(144);
                    if (!SionFloodlightDestructionState.BuildTileCollisionMesh(in snapshot, verts, indices) ||
                        ct.IsCancellationRequested ||
                        Volatile.Read(ref _disposed) != 0)
                    {
                        return (Box3DCompiledMesh?)null;
                    }
                    return Box3DSoaWorld.CompileMesh(
                        CollectionsMarshal.AsSpan(verts),
                        CollectionsMarshal.AsSpan(indices));
                });
            }
            else
            {
                if (!SionFloodlightDestructionState.BuildTileCollisionMesh(in snapshot, _scratchFloodlightVerts, _scratchFloodlightIndices))
                {
                    entry.IsEmptyMesh = true;
                }
                else
                {
                    entry.Verts = _scratchFloodlightVerts.ToArray();
                    entry.Indices = _scratchFloodlightIndices.ToArray();
                }
            }

            _pendingDirtyFloodlights[idx] = entry;
            return entry;
        }

        public bool SyncFloodlightWindow(
            Box3DSoaWorld world,
            SionFloodlightDestructionState? floodlights,
            float centerX,
            float centerZ,
            int halfTileRadius = 1,
            bool rebuildDirtyResident = true)
        {
            if (floodlights is null || floodlights.Catalog.Count == 0)
            {
                return false;
            }

            const int grid = SionFloodlightCatalog.TileGrid;
            int cx = Math.Clamp((int)MathF.Floor((centerX + SionFloodlightCatalog.ArenaHalfExtent) / SionFloodlightCatalog.TileSizeMeters), 0, grid - 1);
            int cz = Math.Clamp((int)MathF.Floor((centerZ + SionFloodlightCatalog.ArenaHalfExtent) / SionFloodlightCatalog.TileSizeMeters), 0, grid - 1);
            int minTx = Math.Max(0, cx - halfTileRadius);
            int maxTx = Math.Min(grid - 1, cx + halfTileRadius);
            int minTz = Math.Max(0, cz - halfTileRadius);
            int maxTz = Math.Min(grid - 1, cz + halfTileRadius);

            Span<bool> keepOwners = stackalloc bool[MaxTiles];
            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    ReadOnlySpan<int> owners = floodlights.Catalog.GetPrewarmOwnerTiles(tx, tz);
                    for (int k = 0; k < owners.Length; k++)
                    {
                        keepOwners[owners[k]] = true;
                    }
                }
            }

            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    int idx = tz * grid + tx;
                    if (_floodlightTileActivated[idx] && !keepOwners[idx])
                    {
                        if (_floodlightResidentFlags[idx])
                        {
                            world.RemoveBody(_floodlightHandles[idx]);
                            _floodlightHandles[idx] = default;
                            _floodlightResidentFlags[idx] = false;
                            ResidentFloodlightTileCount--;
                        }
                        _floodlightTileActivated[idx] = false;
                        _syncedFloodlightVersions[idx] = 0;
                    }
                }
            }

            bool deferredDirty = false;
            for (int idx = 0; idx < MaxTiles; idx++)
            {
                if (keepOwners[idx])
                {
                    if (!rebuildDirtyResident && _floodlightTileActivated[idx])
                    {
                        _floodlightLastUsedTick[idx] = _floodlightSyncTick;
                        if (floodlights.TileColVersions[idx] != _syncedFloodlightVersions[idx])
                        {
                            deferredDirty = true;
                        }
                        continue;
                    }
                    EnsureSingleOwnerFloodlightTileResident(world, floodlights, idx % grid, idx / grid);
                }
            }
            return deferredDirty;
        }

        public void EnsureFloodlightTilesAlongRay(
            Box3DSoaWorld world,
            SionFloodlightDestructionState? floodlights,
            float ox, float oz,
            float dx, float dz,
            float maxDistance)
        {
            if (floodlights is null || floodlights.Catalog.Count == 0 || maxDistance <= 0f)
            {
                return;
            }

            const float half = SionFloodlightCatalog.ArenaHalfExtent;
            const float tileSize = SionFloodlightCatalog.TileSizeMeters;
            const int grid = SionFloodlightCatalog.TileGrid;

            float tMin = 0f;
            float tMax = maxDistance;
            if (!SlabClip(ox, dx, -half, half, ref tMin, ref tMax)) return;
            if (!SlabClip(oz, dz, -half, half, ref tMin, ref tMax)) return;

            float sx = ox + dx * tMin;
            float sz = oz + dz * tMin;
            int tx = Math.Clamp((int)MathF.Floor((sx + half) / tileSize), 0, grid - 1);
            int tz = Math.Clamp((int)MathF.Floor((sz + half) / tileSize), 0, grid - 1);

            float ex = ox + dx * tMax;
            float ez = oz + dz * tMax;
            int endTx = Math.Clamp((int)MathF.Floor((ex + half) / tileSize), 0, grid - 1);
            int endTz = Math.Clamp((int)MathF.Floor((ez + half) / tileSize), 0, grid - 1);

            int stepX = dx > 1e-9f ? 1 : (dx < -1e-9f ? -1 : 0);
            int stepZ = dz > 1e-9f ? 1 : (dz < -1e-9f ? -1 : 0);
            float tDeltaX = stepX != 0 ? tileSize / MathF.Abs(dx) : float.PositiveInfinity;
            float tDeltaZ = stepZ != 0 ? tileSize / MathF.Abs(dz) : float.PositiveInfinity;

            float nextBoundaryX = -half + (tx + (stepX > 0 ? 1 : 0)) * tileSize;
            float nextBoundaryZ = -half + (tz + (stepZ > 0 ? 1 : 0)) * tileSize;
            float tMaxX = stepX != 0 ? tMin + MathF.Max(0f, (nextBoundaryX - sx) / dx) : float.PositiveInfinity;
            float tMaxZ = stepZ != 0 ? tMin + MathF.Max(0f, (nextBoundaryZ - sz) / dz) : float.PositiveInfinity;

            const int maxSteps = grid * 2 + 4;
            for (int iter = 0; iter < maxSteps; iter++)
            {
                EnsureFloodlightTileResident(world, floodlights, tx, tz);
                if (tx == endTx && tz == endTz)
                {
                    break;
                }

                float curT;
                if (tMaxX <= tMaxZ)
                {
                    curT = tMaxX;
                    tMaxX += tDeltaX;
                    tx += stepX;
                }
                else
                {
                    curT = tMaxZ;
                    tMaxZ += tDeltaZ;
                    tz += stepZ;
                }

                if ((uint)tx >= grid || (uint)tz >= grid || curT > tMax)
                {
                    break;
                }
            }

            if ((uint)endTx < grid && (uint)endTz < grid)
            {
                EnsureFloodlightTileResident(world, floodlights, endTx, endTz);
            }
        }

        public void SyncNeededStreetTiles(
            Box3DSoaWorld world,
            SionStreetCatalog? streets,
            ReadOnlySpan<bool> needed,
            ReadOnlySpan<bool> immediate = default,
            int maxNewPrefetchPerTick = int.MaxValue,
            TerrainField? terrain = null,
            int maxImmediatePerTick = int.MaxValue,
            ReadOnlySpan<(float X, float Z)> focusPoints = default,
            bool asyncPrefetchFallback = false)
        {
            if (streets is null || streets.PopulatedTileCount == 0)
            {
                return;
            }

            const int grid = SionStreetCatalog.TileGrid;
            _streetSyncTick++;
            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    int idx = tz * grid + tx;
                    bool keep = needed[idx] || (!immediate.IsEmpty && immediate[idx]);
                    if (keep)
                    {
                        _streetLastUsedTick[idx] = _streetSyncTick;
                        continue;
                    }
                    if (_streetTileActivated[idx] && (_streetSyncTick - _streetLastUsedTick[idx]) > RayTileGraceTicks)
                    {
                        if (_streetResidentFlags[idx])
                        {
                            world.RemoveBody(_streetHandles[idx]);
                            _streetHandles[idx] = default;
                            _streetResidentFlags[idx] = false;
                            ResidentStreetTileCount--;
                        }
                        _streetTileActivated[idx] = false;
                        _syncedStreetStructuralVersions[idx] = 0;
                    }
                }
            }

            int immediateBuilt = 0;
            if (!immediate.IsEmpty && maxImmediatePerTick > 0)
            {
                Span<int> immIndices = stackalloc int[MaxTiles];
                Span<float> immDistSq = stackalloc float[MaxTiles];
                int immCount = CollectImmediateCandidates(
                    grid, SionStreetCatalog.TileSizeMeters, SionStreetCatalog.ArenaHalfExtent,
                    immediate, _streetTileActivated, focusPoints, immIndices, immDistSq);
                while (immediateBuilt < maxImmediatePerTick && immCount > 0)
                {
                    int idx = PopBestCandidate(immIndices, immDistSq, ref immCount);
                    if (EnsureStreetTileResident(world, streets, idx % grid, idx / grid, terrain))
                    {
                        immediateBuilt++;
                    }
                }
            }
            if (maxImmediatePerTick < int.MaxValue && immediateBuilt >= maxImmediatePerTick)
            {
                return;
            }

            int effectivePrefetchCap = maxImmediatePerTick < int.MaxValue
                ? Math.Max(0, maxNewPrefetchPerTick - immediateBuilt)
                : maxNewPrefetchPerTick;

            int newPrefetch = 0;
            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    if (newPrefetch >= effectivePrefetchCap)
                    {
                        return;
                    }
                    int idx = tz * grid + tx;
                    if (needed[idx] && !_streetTileActivated[idx])
                    {
                        if (asyncPrefetchFallback &&
                            terrain is not null &&
                            !(ReferenceEquals(Volatile.Read(ref _precompiledStreetCatalog), streets) &&
                              _precompiledStreets.ContainsKey(idx)))
                        {
                            _streetTileActivated[idx] = true;
                            _syncedStreetStructuralVersions[idx] = terrain.StructuralTileVersions[tx, tz] - 1;
                            newPrefetch++;
                        }
                        else if (EnsureStreetTileResident(world, streets, tx, tz, terrain))
                        {
                            newPrefetch++;
                        }
                    }
                }
            }
        }

        public bool EnsureStreetTileResident(Box3DSoaWorld world, SionStreetCatalog? streets, int tx, int tz, TerrainField? terrain = null)
        {
            if (streets is null || streets.PopulatedTileCount == 0)
            {
                return false;
            }
            if (streets is not null && streets.PopulatedTileCount > 0)
            {
                Volatile.Write(ref _activeStreetCatalog, streets);
            }
            if ((uint)tx >= (uint)SionStreetCatalog.TileGrid || (uint)tz >= (uint)SionStreetCatalog.TileGrid)
            {
                return false;
            }

            int idx = tz * SionStreetCatalog.TileGrid + tx;
            ClearPendingDirtyStreet(idx);
            _streetLastUsedTick[idx] = _streetSyncTick;
            int curVer = terrain is not null ? terrain.StructuralTileVersions[tx, tz] : 1;
            bool wasActivated = _streetTileActivated[idx];
            if (wasActivated && _syncedStreetStructuralVersions[idx] == curVer)
            {
                return false;
            }

            if (!_streetResidentFlags[idx] &&
                ReferenceEquals(Volatile.Read(ref _precompiledStreetCatalog), streets) &&
                _precompiledStreets.TryGetValue(idx, out var peekStreet) &&
                (terrain is null ||
                 (peekStreet.HasTerrainAdjustment &&
                  ReferenceEquals(Volatile.Read(ref _precompiledTerrain), terrain) &&
                  peekStreet.TerrainVersion == curVer &&
                  !terrain.HasDynamicStructuralBrushesNearTile(tx, tz)) ||
                 (!peekStreet.HasTerrainAdjustment && !terrain.HasStructuralBrushesNearTile(tx, tz))))
            {
                if (world.FreeBodySlots < 4)
                {
                    TryQueueBoundedEviction(world, tx, tz, keepHeightfieldIdx: -1, keepBuildingIdx: -1, keepTreeIdx: -1, maxEvict: 4);
                }
                if (world.FreeBodySlots < 2)
                {
                    return false;
                }
                if (_precompiledStreets.TryRemove(idx, out var precompiledEntry))
                {
                    using (precompiledEntry.Compiled)
                    {
                        var handle = world.AddStaticMesh(
                            StreetTileStableIdBase + (ulong)idx,
                            (0f, 0f, 0f),
                            precompiledEntry.Compiled,
                            friction: 0.15f,
                            restitution: 0.0f);
                        PredecodedStreetCacheHits++;
                        _streetHandles[idx] = handle;
                        _streetResidentFlags[idx] = true;
                        ResidentStreetTileCount++;
                        _streetTileActivated[idx] = true;
                        _syncedStreetStructuralVersions[idx] = curVer;
                        if (wasActivated) DirtyTileRebuildCount++;
                        return true;
                    }
                }
            }

            bool hasMesh = streets.BuildTileCollisionMesh(tx, tz, _scratchStreetVerts, _scratchStreetIndices);
            if (hasMesh && terrain is not null)
            {
                terrain.CopyTileDynamicStructuralBounds(tx, tz, _scratchStreetScarBounds);
                if (_scratchStreetScarBounds.Count > 0)
                {
                    SubdivideStreetTrisNearScars(_scratchStreetVerts, _scratchStreetIndices, _scratchStreetSubdivIndices, _scratchStreetScarBounds);
                }
                for (int vi = 0; vi < _scratchStreetVerts.Count; vi++)
                {
                    var v = _scratchStreetVerts[vi];
                    float baseH = terrain.SampleBaseHeight(v.X, v.Z);
                    float curH = terrain.SampleHeight(v.X, v.Z);
                    float adjY = TerrainField.ComputeBridgeAdjustedStreetY(v.Y, baseH, curH);
                    if (adjY != v.Y)
                    {
                        _scratchStreetVerts[vi] = new Vector3(v.X, adjY, v.Z);
                    }
                }
            }
            var vertsSpan = CollectionsMarshal.AsSpan(_scratchStreetVerts);
            var indicesSpan = CollectionsMarshal.AsSpan(_scratchStreetIndices);

            if (_streetResidentFlags[idx])
            {
                if (hasMesh)
                {
                    using var compiled = Box3DSoaWorld.CompileMesh(vertsSpan, indicesSpan);
                    _streetHandles[idx] = world.SwapStaticMesh(
                        _streetHandles[idx],
                        (0f, 0f, 0f),
                        compiled,
                        friction: 0.15f,
                        restitution: 0.0f);
                }
                else
                {
                    world.RemoveBody(_streetHandles[idx]);
                    _streetHandles[idx] = default;
                    _streetResidentFlags[idx] = false;
                    ResidentStreetTileCount--;
                }
                _streetTileActivated[idx] = true;
                _syncedStreetStructuralVersions[idx] = curVer;
                if (wasActivated) DirtyTileRebuildCount++;
                return true;
            }

            if (hasMesh)
            {
                if (world.FreeBodySlots < 4)
                {
                    TryQueueBoundedEviction(world, tx, tz, keepHeightfieldIdx: -1, keepBuildingIdx: -1, keepTreeIdx: -1, maxEvict: 4);
                }
                if (world.FreeBodySlots < 2)
                {
                    return false;
                }
                var handle = world.AddStaticMesh(
                    StreetTileStableIdBase + (ulong)idx,
                    (0f, 0f, 0f),
                    vertsSpan,
                    indicesSpan,
                    friction: 0.15f,
                    restitution: 0.0f);
                _streetHandles[idx] = handle;
                _streetResidentFlags[idx] = true;
                ResidentStreetTileCount++;
            }

            _streetTileActivated[idx] = true;
            _syncedStreetStructuralVersions[idx] = curVer;
            if (wasActivated) DirtyTileRebuildCount++;
            return true;
        }

        private static void SubdivideStreetTrisNearScars(
            List<Vector3> verts,
            List<int> indices,
            List<int> scratchOut,
            List<(float MinX, float MaxX, float MinZ, float MaxZ)> scarBounds)
        {
            const float maxEdgeXzSq = 1.8f * 1.8f;
            for (int pass = 0; pass < 3; pass++)
            {
                bool anySplit = false;
                scratchOut.Clear();
                for (int i = 0; i + 2 < indices.Count; i += 3)
                {
                    int i0 = indices[i];
                    int i1 = indices[i + 1];
                    int i2 = indices[i + 2];
                    Vector3 v0 = verts[i0];
                    Vector3 v1 = verts[i1];
                    Vector3 v2 = verts[i2];

                    float minX = MathF.Min(v0.X, MathF.Min(v1.X, v2.X));
                    float maxX = MathF.Max(v0.X, MathF.Max(v1.X, v2.X));
                    float minZ = MathF.Min(v0.Z, MathF.Min(v1.Z, v2.Z));
                    float maxZ = MathF.Max(v0.Z, MathF.Max(v1.Z, v2.Z));

                    bool overlaps = false;
                    for (int s = 0; s < scarBounds.Count; s++)
                    {
                        var sb = scarBounds[s];
                        if (maxX >= sb.MinX && minX <= sb.MaxX && maxZ >= sb.MinZ && minZ <= sb.MaxZ)
                        {
                            overlaps = true;
                            break;
                        }
                    }

                    if (overlaps)
                    {
                        float e01 = (v1.X - v0.X) * (v1.X - v0.X) + (v1.Z - v0.Z) * (v1.Z - v0.Z);
                        float e12 = (v2.X - v1.X) * (v2.X - v1.X) + (v2.Z - v1.Z) * (v2.Z - v1.Z);
                        float e20 = (v0.X - v2.X) * (v0.X - v2.X) + (v0.Z - v2.Z) * (v0.Z - v2.Z);
                        if (MathF.Max(e01, MathF.Max(e12, e20)) > maxEdgeXzSq)
                        {
                            anySplit = true;
                            int m01 = verts.Count; verts.Add(0.5f * (v0 + v1));
                            int m12 = verts.Count; verts.Add(0.5f * (v1 + v2));
                            int m20 = verts.Count; verts.Add(0.5f * (v2 + v0));
                            scratchOut.Add(i0); scratchOut.Add(m01); scratchOut.Add(m20);
                            scratchOut.Add(m01); scratchOut.Add(i1); scratchOut.Add(m12);
                            scratchOut.Add(m20); scratchOut.Add(m12); scratchOut.Add(i2);
                            scratchOut.Add(m01); scratchOut.Add(m12); scratchOut.Add(m20);
                            continue;
                        }
                    }

                    scratchOut.Add(i0);
                    scratchOut.Add(i1);
                    scratchOut.Add(i2);
                }

                indices.Clear();
                indices.AddRange(scratchOut);
                if (!anySplit)
                {
                    break;
                }
            }
        }

        public int FlushDirtyStreetTiles(Box3DSoaWorld world, SionStreetCatalog? streets, TerrainField terrain, int maxTilesPerTick = 4)
        {
            if (streets is null || streets.PopulatedTileCount == 0 || maxTilesPerTick <= 0)
            {
                return 0;
            }

            const int grid = SionStreetCatalog.TileGrid;
            int rebuilt = 0;
            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    int idx = tz * grid + tx;
                    if (!_streetTileActivated[idx])
                    {
                        continue;
                    }
                    if (terrain.StructuralTileVersions[tx, tz] != _syncedStreetStructuralVersions[idx])
                    {
                        if (world.FreeBodySlots < 8)
                        {
                            return rebuilt;
                        }
                        if (EnsureStreetTileResident(world, streets, tx, tz, terrain))
                        {
                            rebuilt++;
                            if (rebuilt >= maxTilesPerTick)
                            {
                                return rebuilt;
                            }
                        }
                    }
                }
            }
            return rebuilt;
        }

        public int StepDirtyStreetTiles(
            Box3DSoaWorld world,
            SionStreetCatalog? streets,
            TerrainField terrain,
            int simTick,
            ReadOnlySpan<(float X, float Z)> focusPoints = default,
            int maxSwapsPerTick = 1,
            bool asyncWorkerEnabled = true)
        {
            if (streets is null || streets.PopulatedTileCount == 0 || !terrain.IsHeightmapMode)
            {
                return 0;
            }

            const int grid = SionStreetCatalog.TileGrid;
            Span<int> readyIndices = stackalloc int[MaxTiles];
            Span<float> readyDistSq = stackalloc float[MaxTiles];
            int readyCount = 0;

            int newSchedulesThisTick = 0;
            int maxNewSchedulesThisTick = asyncWorkerEnabled ? Math.Max(1, maxSwapsPerTick) : int.MaxValue;
            for (int idx = 0; idx < MaxTiles; idx++)
            {
                int tx = idx % grid;
                int tz = idx / grid;
                int curVer = terrain.StructuralTileVersions[tx, tz];
                if (!_streetTileActivated[idx])
                {
                    if (_pendingDirtyStreets[idx] is not null)
                    {
                        ClearPendingDirtyStreet(idx);
                    }
                    continue;
                }

                if (_syncedStreetStructuralVersions[idx] == curVer)
                {
                    if (_pendingDirtyStreets[idx] is not null)
                    {
                        ClearPendingDirtyStreet(idx);
                    }
                    continue;
                }

                var pending = _pendingDirtyStreets[idx];
                if (pending is not null && pending.SnapshotVer != curVer)
                {
                    ClearPendingDirtyStreet(idx);
                    pending = null;
                }
                if (pending is null)
                {
                    if (newSchedulesThisTick >= maxNewSchedulesThisTick ||
                        (asyncWorkerEnabled && _lastHeightfieldScheduleTick == simTick))
                    {
                        continue;
                    }
                    pending = SchedulePendingDirtyStreet(streets, terrain, tx, tz, idx, curVer, simTick, asyncWorkerEnabled);
                    newSchedulesThisTick++;
                }

                if (pending.TargetApplyTick <= simTick &&
                    (pending.IsEmptyMesh || pending.CompileTask is null || pending.CompileTask.IsCompleted))
                {
                    readyIndices[readyCount] = idx;
                    readyDistSq[readyCount] = focusPoints.IsEmpty
                        ? 0f
                        : ComputeTileFocusDistSq(tx, tz, focusPoints);
                    readyCount++;
                }
            }

            int budget = Math.Max(0, maxSwapsPerTick);
            int swapped = 0;
            while (swapped < budget && readyCount > 0)
            {
                int bestSlot = 0;
                float bestD2 = readyDistSq[0];
                int bestIdx = readyIndices[0];
                for (int i = 1; i < readyCount; i++)
                {
                    float d2 = readyDistSq[i];
                    int idx = readyIndices[i];
                    if (d2 < bestD2 || (d2 == bestD2 && idx < bestIdx))
                    {
                        bestSlot = i;
                        bestD2 = d2;
                        bestIdx = idx;
                    }
                }
                if (!focusPoints.IsEmpty && !float.IsFinite(bestD2))
                {
                    break;
                }

                int last = readyCount - 1;
                readyIndices[bestSlot] = readyIndices[last];
                readyDistSq[bestSlot] = readyDistSq[last];
                readyCount = last;

                var entry = Interlocked.Exchange(ref _pendingDirtyStreets[bestIdx], null);
                if (entry is null)
                {
                    continue;
                }

                int bTx = bestIdx % grid;
                int bTz = bestIdx / grid;
                if (!_streetResidentFlags[bestIdx] && !entry.IsEmptyMesh && world.FreeBodySlots < 2)
                {
                    TryQueueBoundedEviction(world, bTx, bTz, keepHeightfieldIdx: -1, keepBuildingIdx: -1, keepTreeIdx: -1, maxEvict: 4);
                    if (world.FreeBodySlots < 2)
                    {
                        _pendingDirtyStreets[bestIdx] = entry;
                        return swapped;
                    }
                }

                Box3DCompiledMesh? compiled = null;
                try
                {
                    if (!entry.IsEmptyMesh)
                    {
                        if (entry.CompileTask is { } compileTask)
                        {
                            compiled = compileTask.IsCompletedSuccessfully ? compileTask.Result : null;
                        }
                        else if (entry.Verts is not null && entry.Indices is not null)
                        {
                            compiled = Box3DSoaWorld.CompileMesh(entry.Verts, entry.Indices);
                        }
                    }

                    using (compiled)
                    {
                        if (entry.IsEmptyMesh || compiled is null)
                        {
                            if (_streetResidentFlags[bestIdx])
                            {
                                world.RemoveBody(_streetHandles[bestIdx]);
                                _streetHandles[bestIdx] = default;
                                _streetResidentFlags[bestIdx] = false;
                                ResidentStreetTileCount--;
                            }
                        }
                        else if (_streetResidentFlags[bestIdx])
                        {
                            _streetHandles[bestIdx] = world.SwapStaticMesh(
                                _streetHandles[bestIdx],
                                (0f, 0f, 0f),
                                compiled,
                                friction: 0.15f,
                                restitution: 0.0f);
                        }
                        else
                        {
                            var handle = world.AddStaticMesh(
                                StreetTileStableIdBase + (ulong)bestIdx,
                                (0f, 0f, 0f),
                                compiled,
                                friction: 0.15f,
                                restitution: 0.0f);
                            _streetHandles[bestIdx] = handle;
                            _streetResidentFlags[bestIdx] = true;
                            ResidentStreetTileCount++;
                        }
                    }
                }
                finally
                {
                    entry.Cts?.Dispose();
                }

                _streetTileActivated[bestIdx] = true;
                _syncedStreetStructuralVersions[bestIdx] = entry.SnapshotVer;
                DirtyTileRebuildCount++;
                swapped++;

                int latestVer = terrain.StructuralTileVersions[bTx, bTz];
                if (latestVer != _syncedStreetStructuralVersions[bestIdx])
                {
                    SchedulePendingDirtyStreet(streets, terrain, bTx, bTz, bestIdx, latestVer, simTick, asyncWorkerEnabled);
                }
            }

            return swapped;
        }

        private PendingDirtyBuildingEntry SchedulePendingDirtyStreet(
            SionStreetCatalog streets,
            TerrainField terrain,
            int tx,
            int tz,
            int idx,
            int snapshotVer,
            int targetApplyTick,
            bool asyncWorkerEnabled)
        {
            var entry = new PendingDirtyBuildingEntry
            {
                SnapshotVer = snapshotVer,
                TargetApplyTick = targetApplyTick
            };

            if (asyncWorkerEnabled && Volatile.Read(ref _disposed) == 0)
            {
                terrain.CopyTileDynamicStructuralBounds(tx, tz, _scratchStreetScarBounds);
                var scarBoundsArr = _scratchStreetScarBounds.Count > 0
                    ? _scratchStreetScarBounds.ToArray()
                    : Array.Empty<(float MinX, float MaxX, float MinZ, float MaxZ)>();

                int grid = terrain.TileGridCount;
                int samplesPerTile = (terrain.HeightmapRes - 1) / grid;
                int side = samplesPerTile + 1;
                int sampleCount = side * side;
                float[] heights = ArrayPool<float>.Shared.Rent(sampleCount);
                terrain.ExtractTilePhysicsHeights(tx, tz, heights.AsSpan(0, sampleCount), out _, out _);
                float originX = -terrain.MapHalfExtent + tx * terrain.MapTileSize;
                float originZ = -terrain.MapHalfExtent + tz * terrain.MapTileSize;
                float cellSize = terrain.HeightmapCellSize;

                var cts = new CancellationTokenSource();
                var ct = cts.Token;
                entry.Cts = cts;
                entry.CompileTask = Task.Run(() =>
                {
                    try
                    {
                        if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                        {
                            return (Box3DCompiledMesh?)null;
                        }
                        var verts = new List<Vector3>(2048);
                        var indices = new List<int>(4096);
                        if (!streets.BuildTileCollisionMesh(tx, tz, verts, indices) ||
                            ct.IsCancellationRequested ||
                            Volatile.Read(ref _disposed) != 0)
                        {
                            return (Box3DCompiledMesh?)null;
                        }
                        if (scarBoundsArr.Length > 0)
                        {
                            var scarList = new List<(float MinX, float MaxX, float MinZ, float MaxZ)>(scarBoundsArr);
                            var subdiv = new List<int>(indices.Count);
                            SubdivideStreetTrisNearScars(verts, indices, subdiv, scarList);
                        }
                        for (int vi = 0; vi < verts.Count; vi++)
                        {
                            var v = verts[vi];
                            float baseH = terrain.SampleBaseHeight(v.X, v.Z);
                            float curH = SampleTileHeightBilinear(heights, side, originX, originZ, cellSize, v.X, v.Z);
                            float adjY = TerrainField.ComputeBridgeAdjustedStreetY(v.Y, baseH, curH);
                            if (adjY != v.Y)
                            {
                                verts[vi] = new Vector3(v.X, adjY, v.Z);
                            }
                        }
                        if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0 || indices.Count < 3)
                        {
                            return (Box3DCompiledMesh?)null;
                        }
                        return Box3DSoaWorld.CompileMesh(
                            CollectionsMarshal.AsSpan(verts),
                            CollectionsMarshal.AsSpan(indices));
                    }
                    finally
                    {
                        ArrayPool<float>.Shared.Return(heights);
                    }
                });
            }
            else
            {
                bool hasMesh = streets.BuildTileCollisionMesh(tx, tz, _scratchStreetVerts, _scratchStreetIndices);
                if (!hasMesh)
                {
                    entry.IsEmptyMesh = true;
                }
                else
                {
                    terrain.CopyTileDynamicStructuralBounds(tx, tz, _scratchStreetScarBounds);
                    if (_scratchStreetScarBounds.Count > 0)
                    {
                        SubdivideStreetTrisNearScars(_scratchStreetVerts, _scratchStreetIndices, _scratchStreetSubdivIndices, _scratchStreetScarBounds);
                    }
                    for (int vi = 0; vi < _scratchStreetVerts.Count; vi++)
                    {
                        var v = _scratchStreetVerts[vi];
                        float baseH = terrain.SampleBaseHeight(v.X, v.Z);
                        float curH = terrain.SampleHeight(v.X, v.Z);
                        float adjY = TerrainField.ComputeBridgeAdjustedStreetY(v.Y, baseH, curH);
                        if (adjY != v.Y)
                        {
                            _scratchStreetVerts[vi] = new Vector3(v.X, adjY, v.Z);
                        }
                    }
                    entry.Verts = _scratchStreetVerts.ToArray();
                    entry.Indices = _scratchStreetIndices.ToArray();
                }
            }

            _pendingDirtyStreets[idx] = entry;
            return entry;
        }

        private static float SampleTileHeightBilinear(
            float[] heights,
            int side,
            float originX,
            float originZ,
            float cellSize,
            float x,
            float z)
        {
            float fx = Math.Clamp((x - originX) / cellSize, 0f, side - 1f);
            float fz = Math.Clamp((z - originZ) / cellSize, 0f, side - 1f);
            int ix = Math.Clamp((int)fx, 0, side - 2);
            int iz = Math.Clamp((int)fz, 0, side - 2);
            float ux = Math.Clamp(fx - ix, 0f, 1f);
            float uz = Math.Clamp(fz - iz, 0f, 1f);
            int row0 = iz * side;
            int row1 = row0 + side;
            float h00 = heights[row0 + ix];
            float h10 = heights[row0 + ix + 1];
            float h01 = heights[row1 + ix];
            float h11 = heights[row1 + ix + 1];
            return (h00 * (1f - ux) + h10 * ux) * (1f - uz) + (h01 * (1f - ux) + h11 * ux) * uz;
        }

        public bool EnsureStreetTileResidentForWorldPos(Box3DSoaWorld world, SionStreetCatalog? streets, float worldX, float worldZ, TerrainField? terrain = null)
        {
            if (streets is null || streets.PopulatedTileCount == 0)
            {
                return false;
            }
            const int grid = SionStreetCatalog.TileGrid;
            const float half = SionStreetCatalog.ArenaHalfExtent;
            int tx = Math.Clamp((int)MathF.Floor((worldX + half) / SionStreetCatalog.TileSizeMeters), 0, grid - 1);
            int tz = Math.Clamp((int)MathF.Floor((worldZ + half) / SionStreetCatalog.TileSizeMeters), 0, grid - 1);
            return EnsureStreetTileResident(world, streets, tx, tz, terrain);
        }

        public bool SyncStreetWindow(
            Box3DSoaWorld world,
            SionStreetCatalog? streets,
            float centerX,
            float centerZ,
            int halfTileRadius = 1,
            TerrainField? terrain = null,
            bool rebuildDirtyResident = true)
        {
            if (streets is null || streets.PopulatedTileCount == 0)
            {
                return false;
            }

            const int grid = SionStreetCatalog.TileGrid;
            int cx = Math.Clamp((int)MathF.Floor((centerX + SionStreetCatalog.ArenaHalfExtent) / SionStreetCatalog.TileSizeMeters), 0, grid - 1);
            int cz = Math.Clamp((int)MathF.Floor((centerZ + SionStreetCatalog.ArenaHalfExtent) / SionStreetCatalog.TileSizeMeters), 0, grid - 1);
            int minTx = Math.Max(0, cx - halfTileRadius);
            int maxTx = Math.Min(grid - 1, cx + halfTileRadius);
            int minTz = Math.Max(0, cz - halfTileRadius);
            int maxTz = Math.Min(grid - 1, cz + halfTileRadius);

            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    int idx = tz * grid + tx;
                    if (_streetTileActivated[idx] && (tx < minTx || tx > maxTx || tz < minTz || tz > maxTz))
                    {
                        if (_streetResidentFlags[idx])
                        {
                            world.RemoveBody(_streetHandles[idx]);
                            _streetHandles[idx] = default;
                            _streetResidentFlags[idx] = false;
                            ResidentStreetTileCount--;
                        }
                        _streetTileActivated[idx] = false;
                        _syncedStreetStructuralVersions[idx] = 0;
                    }
                }
            }

            bool deferredDirty = false;
            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    int idx = tz * grid + tx;
                    if (!rebuildDirtyResident && _streetTileActivated[idx])
                    {
                        _streetLastUsedTick[idx] = _streetSyncTick;
                        int curVer = terrain is not null ? terrain.StructuralTileVersions[tx, tz] : 1;
                        if (curVer != _syncedStreetStructuralVersions[idx])
                        {
                            deferredDirty = true;
                        }
                        continue;
                    }
                    EnsureStreetTileResident(world, streets, tx, tz, terrain);
                }
            }
            return deferredDirty;
        }

        public static void MarkTileRegion(TerrainField terrain, Span<bool> needed, float worldX, float worldZ, int halfTileRadius)
        {
            if (!terrain.IsHeightmapMode)
            {
                return;
            }

            terrain.MapWorldToTile(worldX, worldZ, out int cx, out int cz);
            int grid = terrain.TileGridCount;
            int minTx = Math.Max(0, cx - halfTileRadius);
            int maxTx = Math.Min(grid - 1, cx + halfTileRadius);
            int minTz = Math.Max(0, cz - halfTileRadius);
            int maxTz = Math.Min(grid - 1, cz + halfTileRadius);

            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    needed[tz * grid + tx] = true;
                }
            }
        }

        public static void MarkTileFootprint(TerrainField terrain, Span<bool> needed, float worldX, float worldZ, float marginMeters)
        {
            if (!terrain.IsHeightmapMode)
            {
                return;
            }

            float half = terrain.MapHalfExtent;
            float r = MathF.Max(0f, marginMeters);
            terrain.MapWorldToTile(Math.Clamp(worldX - r, -half, half), Math.Clamp(worldZ - r, -half, half), out int minTx, out int minTz);
            terrain.MapWorldToTile(Math.Clamp(worldX + r, -half, half), Math.Clamp(worldZ + r, -half, half), out int maxTx, out int maxTz);
            int grid = terrain.TileGridCount;

            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    needed[tz * grid + tx] = true;
                }
            }
        }

        public void SyncNeededTiles(
            Box3DSoaWorld world,
            TerrainField terrain,
            ReadOnlySpan<bool> needed,
            ReadOnlySpan<bool> immediate = default,
            int maxNewPrefetchPerTick = int.MaxValue,
            int maxImmediatePerTick = int.MaxValue,
            ReadOnlySpan<(float X, float Z)> focusPoints = default)
        {
            if (!terrain.IsHeightmapMode)
            {
                return;
            }

            _heightfieldSyncTick++;
            int grid = terrain.TileGridCount;
            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    int idx = tz * grid + tx;
                    bool keep = needed[idx] || (!immediate.IsEmpty && immediate[idx]);
                    if (keep)
                    {
                        _heightfieldLastUsedTick[idx] = _heightfieldSyncTick;
                    }
                    else if (_residentFlags[idx])
                    {
                        ClearPendingDirtyHeightfield(idx);
                        world.RemoveBody(_residentHandles[idx]);
                        _residentHandles[idx] = default;
                        _residentFlags[idx] = false;
                        _syncedStructuralVersions[idx] = 0;
                        ResidentTileCount--;
                    }
                }
            }

            int immediateBuilt = 0;
            if (!immediate.IsEmpty && maxImmediatePerTick > 0)
            {
                Span<int> immIndices = stackalloc int[MaxTiles];
                Span<float> immDistSq = stackalloc float[MaxTiles];
                int immCount = CollectImmediateCandidates(
                    grid, terrain.MapTileSize, terrain.MapHalfExtent,
                    immediate, _residentFlags, focusPoints, immIndices, immDistSq);
                while (immediateBuilt < maxImmediatePerTick && immCount > 0)
                {
                    int idx = PopBestCandidate(immIndices, immDistSq, ref immCount);
                    if (EnsureTileResident(world, terrain, idx % grid, idx / grid))
                    {
                        immediateBuilt++;
                    }
                }
            }
            if (maxImmediatePerTick < int.MaxValue && immediateBuilt >= maxImmediatePerTick)
            {
                return;
            }

            int effectivePrefetchCap = maxImmediatePerTick < int.MaxValue
                ? Math.Max(0, maxNewPrefetchPerTick - immediateBuilt)
                : maxNewPrefetchPerTick;

            int newPrefetch = 0;
            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    if (newPrefetch >= effectivePrefetchCap)
                    {
                        return;
                    }
                    int idx = tz * grid + tx;
                    if (needed[idx] && !_residentFlags[idx])
                    {
                        if (EnsureTileResident(world, terrain, tx, tz))
                        {
                            newPrefetch++;
                        }
                    }
                }
            }
        }

        private static int CollectImmediateCandidates(
            int grid,
            float tileSize,
            float half,
            ReadOnlySpan<bool> immediate,
            ReadOnlySpan<bool> alreadyActivated,
            ReadOnlySpan<(float X, float Z)> focusPoints,
            Span<int> outIndices,
            Span<float> outDistSq)
        {
            int count = 0;
            for (int tz = 0; tz < grid; tz++)
            {
                float tileMinZ = -half + tz * tileSize;
                float tileMaxZ = tileMinZ + tileSize;
                for (int tx = 0; tx < grid; tx++)
                {
                    int idx = tz * grid + tx;
                    if (!immediate[idx] || alreadyActivated[idx])
                    {
                        continue;
                    }
                    float bestD2;
                    if (focusPoints.IsEmpty)
                    {
                        bestD2 = idx;
                    }
                    else
                    {
                        float tileMinX = -half + tx * tileSize;
                        float tileMaxX = tileMinX + tileSize;
                        bestD2 = float.PositiveInfinity;
                        for (int fi = 0; fi < focusPoints.Length; fi++)
                        {
                            var fp = focusPoints[fi];
                            float dx = fp.X < tileMinX ? (tileMinX - fp.X) : (fp.X > tileMaxX ? (fp.X - tileMaxX) : 0f);
                            float dz = fp.Z < tileMinZ ? (tileMinZ - fp.Z) : (fp.Z > tileMaxZ ? (fp.Z - tileMaxZ) : 0f);
                            float d2 = dx * dx + dz * dz;
                            if (d2 < bestD2)
                            {
                                bestD2 = d2;
                            }
                        }
                    }
                    outIndices[count] = idx;
                    outDistSq[count] = bestD2;
                    count++;
                }
            }
            return count;
        }

        private static int PopBestCandidate(Span<int> indices, Span<float> distSq, ref int count)
        {
            int bestSlot = 0;
            float bestD2 = distSq[0];
            int bestIdx = indices[0];
            for (int i = 1; i < count; i++)
            {
                float d2 = distSq[i];
                int idx = indices[i];
                if (d2 < bestD2 || (d2 == bestD2 && idx < bestIdx))
                {
                    bestSlot = i;
                    bestD2 = d2;
                    bestIdx = idx;
                }
            }
            int last = count - 1;
            indices[bestSlot] = indices[last];
            distSq[bestSlot] = distSq[last];
            count = last;
            return bestIdx;
        }

        public void EnsureTilesAlongRay(
            Box3DSoaWorld world,
            TerrainField terrain,
            float ox, float oz,
            float dx, float dz,
            float maxDistance)
        {
            if (!terrain.IsHeightmapMode || maxDistance <= 0f)
            {
                return;
            }

            float half = terrain.MapHalfExtent;
            float tileSize = terrain.MapTileSize;
            int grid = terrain.TileGridCount;

            float tMin = 0f;
            float tMax = maxDistance;
            if (!SlabClip(ox, dx, -half, half, ref tMin, ref tMax)) return;
            if (!SlabClip(oz, dz, -half, half, ref tMin, ref tMax)) return;

            float sx = ox + dx * tMin;
            float sz = oz + dz * tMin;
            terrain.MapWorldToTile(sx, sz, out int tx, out int tz);

            float ex = ox + dx * tMax;
            float ez = oz + dz * tMax;
            terrain.MapWorldToTile(ex, ez, out int endTx, out int endTz);

            int stepX = dx > 1e-9f ? 1 : (dx < -1e-9f ? -1 : 0);
            int stepZ = dz > 1e-9f ? 1 : (dz < -1e-9f ? -1 : 0);
            float tDeltaX = stepX != 0 ? tileSize / MathF.Abs(dx) : float.PositiveInfinity;
            float tDeltaZ = stepZ != 0 ? tileSize / MathF.Abs(dz) : float.PositiveInfinity;

            float nextBoundaryX = -half + (tx + (stepX > 0 ? 1 : 0)) * tileSize;
            float nextBoundaryZ = -half + (tz + (stepZ > 0 ? 1 : 0)) * tileSize;
            float tMaxX = stepX != 0 ? tMin + MathF.Max(0f, (nextBoundaryX - sx) / dx) : float.PositiveInfinity;
            float tMaxZ = stepZ != 0 ? tMin + MathF.Max(0f, (nextBoundaryZ - sz) / dz) : float.PositiveInfinity;

            int maxSteps = grid * 2 + 4;
            for (int iter = 0; iter < maxSteps; iter++)
            {
                EnsureTileResident(world, terrain, tx, tz);
                if (tx == endTx && tz == endTz)
                {
                    break;
                }

                float curT;
                if (tMaxX <= tMaxZ)
                {
                    curT = tMaxX;
                    tMaxX += tDeltaX;
                    tx += stepX;
                }
                else
                {
                    curT = tMaxZ;
                    tMaxZ += tDeltaZ;
                    tz += stepZ;
                }

                if ((uint)tx >= (uint)grid || (uint)tz >= (uint)grid || curT > tMax)
                {
                    break;
                }
            }

            if ((uint)endTx < (uint)grid && (uint)endTz < (uint)grid)
            {
                EnsureTileResident(world, terrain, endTx, endTz);
            }
        }

        public int CountDirtyResidentTiles(TerrainField terrain)
        {
            if (!terrain.IsHeightmapMode)
            {
                return 0;
            }

            int grid = terrain.TileGridCount;
            int count = 0;
            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    int idx = tz * grid + tx;
                    if (_residentFlags[idx] && terrain.StructuralTileVersions[tx, tz] != _syncedStructuralVersions[idx])
                    {
                        count++;
                    }
                }
            }
            return count;
        }

        public int FlushDirtyHeightfields(Box3DSoaWorld world, TerrainField terrain, int maxTilesPerTick = 4)
        {
            if (!terrain.IsHeightmapMode || maxTilesPerTick <= 0)
            {
                return 0;
            }

            int grid = terrain.TileGridCount;
            int rebuilt = 0;
            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    int idx = tz * grid + tx;
                    if (!_residentFlags[idx])
                    {
                        continue;
                    }
                    if (terrain.StructuralTileVersions[tx, tz] != _syncedStructuralVersions[idx])
                    {
                        if (world.FreeBodySlots < 8)
                        {
                            return rebuilt;
                        }
                        if (EnsureTileResident(world, terrain, tx, tz))
                        {
                            rebuilt++;
                            if (rebuilt >= maxTilesPerTick)
                            {
                                return rebuilt;
                            }
                        }
                    }
                }
            }
            return rebuilt;
        }

        public int StepDirtyHeightfieldTiles(
            Box3DSoaWorld world,
            TerrainField terrain,
            int simTick,
            ReadOnlySpan<(float X, float Z)> focusPoints = default,
            int maxSwapsPerTick = 1,
            bool asyncWorkerEnabled = true)
        {
            LastStepDirtyHeightfieldSwaps = 0;
            if (!terrain.IsHeightmapMode)
            {
                return 0;
            }

            int grid = terrain.TileGridCount;
            int tileCount = grid * grid;
            Span<int> readyIndices = stackalloc int[MaxTiles];
            Span<float> readyDistSq = stackalloc float[MaxTiles];
            int readyCount = 0;

            int newSchedulesThisTick = 0;
            int maxNewSchedulesThisTick = asyncWorkerEnabled ? Math.Max(1, maxSwapsPerTick) : int.MaxValue;
            for (int idx = 0; idx < tileCount; idx++)
            {
                int tx = idx % grid;
                int tz = idx / grid;
                int curVer = terrain.StructuralTileVersions[tx, tz];
                if (!_residentFlags[idx])
                {
                    if (_pendingDirtyHeightfields[idx] is not null)
                    {
                        ClearPendingDirtyHeightfield(idx);
                    }
                    continue;
                }

                if (_syncedStructuralVersions[idx] == curVer)
                {
                    if (_pendingDirtyHeightfields[idx] is not null)
                    {
                        ClearPendingDirtyHeightfield(idx);
                    }
                    continue;
                }

                var pending = _pendingDirtyHeightfields[idx];
                if (pending is not null && pending.SnapshotVer != curVer)
                {
                    ClearPendingDirtyHeightfield(idx);
                    pending = null;
                }
                if (pending is null)
                {
                    if (newSchedulesThisTick >= maxNewSchedulesThisTick)
                    {
                        continue;
                    }
                    pending = SchedulePendingDirtyHeightfield(terrain, tx, tz, idx, curVer, simTick + DirtyHeightfieldSwapLagTicks, asyncWorkerEnabled);
                    newSchedulesThisTick++;
                    _lastHeightfieldScheduleTick = simTick;
                }

                if (pending.TargetApplyTick <= simTick &&
                    (pending.CompileTask is null || pending.CompileTask.IsCompleted))
                {
                    readyIndices[readyCount] = idx;
                    readyDistSq[readyCount] = focusPoints.IsEmpty
                        ? 0f
                        : ComputeTileFocusDistSq(grid, terrain.MapTileSize, terrain.MapHalfExtent, tx, tz, focusPoints);
                    readyCount++;
                }
            }

            int budget = Math.Max(0, maxSwapsPerTick);
            int swapped = 0;
            while (swapped < budget && readyCount > 0)
            {
                int bestSlot = 0;
                float bestD2 = readyDistSq[0];
                int bestIdx = readyIndices[0];
                for (int i = 1; i < readyCount; i++)
                {
                    float d2 = readyDistSq[i];
                    int idx = readyIndices[i];
                    if (d2 < bestD2 || (d2 == bestD2 && idx < bestIdx))
                    {
                        bestSlot = i;
                        bestD2 = d2;
                        bestIdx = idx;
                    }
                }
                if (!focusPoints.IsEmpty && !float.IsFinite(bestD2))
                {
                    break;
                }

                int last = readyCount - 1;
                readyIndices[bestSlot] = readyIndices[last];
                readyDistSq[bestSlot] = readyDistSq[last];
                readyCount = last;

                var entry = Interlocked.Exchange(ref _pendingDirtyHeightfields[bestIdx], null);
                if (entry is null)
                {
                    continue;
                }

                Box3DCompiledHeightField? compiled = null;
                bool usedAsync = false;
                try
                {
                    if (entry.CompileTask is { } compileTask)
                    {
                        usedAsync = true;
                        compiled = compileTask.IsCompletedSuccessfully ? compileTask.Result : null;
                    }
                    else if (entry.Heights is { } syncHeights)
                    {
                        try
                        {
                            int count = entry.Side * entry.Side;
                            compiled = Box3DSoaWorld.CompileHeightField(
                                syncHeights.AsSpan(0, count),
                                entry.Side,
                                entry.Side,
                                (entry.CellSize, 1.0f, entry.CellSize),
                                entry.MinY - 2f,
                                entry.MaxY + 2f);
                        }
                        finally
                        {
                            ArrayPool<float>.Shared.Return(syncHeights);
                            entry.Heights = null;
                        }
                    }

                    if (compiled is null)
                    {
                        int tx = bestIdx % grid;
                        int tz = bestIdx / grid;
                        EnsureTileResident(world, terrain, tx, tz);
                    }
                    else
                    {
                        using (compiled)
                        {
                            _residentHandles[bestIdx] = world.SwapStaticHeightField(
                                _residentHandles[bestIdx],
                                (entry.OriginX, 0f, entry.OriginZ),
                                compiled,
                                friction: 0.15f,
                                restitution: 0.0f);
                        }
                        _syncedStructuralVersions[bestIdx] = entry.SnapshotVer;
                        DirtyTileRebuildCount++;
                    }
                }
                finally
                {
                    entry.Cts?.Dispose();
                }

                if (usedAsync)
                {
                    PendingDirtyHeightfieldAsyncHits++;
                }
                LastStepDirtyHeightfieldSwaps++;
                swapped++;

                int bTx = bestIdx % grid;
                int bTz = bestIdx / grid;
                int latestVer = terrain.StructuralTileVersions[bTx, bTz];
                if (latestVer != _syncedStructuralVersions[bestIdx])
                {
                    SchedulePendingDirtyHeightfield(terrain, bTx, bTz, bestIdx, latestVer, simTick + DirtyHeightfieldSwapLagTicks, asyncWorkerEnabled);
                }
            }

            return swapped;
        }

        private PendingDirtyHeightfieldEntry SchedulePendingDirtyHeightfield(
            TerrainField terrain,
            int tx,
            int tz,
            int idx,
            int snapshotVer,
            int targetApplyTick,
            bool asyncWorkerEnabled)
        {
            int grid = terrain.TileGridCount;
            int samplesPerTile = (terrain.HeightmapRes - 1) / grid;
            int side = samplesPerTile + 1;
            int sampleCount = side * side;
            float[] heights = ArrayPool<float>.Shared.Rent(sampleCount);
            terrain.ExtractTilePhysicsHeights(tx, tz, heights.AsSpan(0, sampleCount), out float minY, out float maxY);

            float originX = -terrain.MapHalfExtent + tx * terrain.MapTileSize;
            float originZ = -terrain.MapHalfExtent + tz * terrain.MapTileSize;
            float cellSize = terrain.HeightmapCellSize;
            var streetCatalog = Volatile.Read(ref _activeStreetCatalog);

            var entry = new PendingDirtyHeightfieldEntry
            {
                SnapshotVer = snapshotVer,
                TargetApplyTick = targetApplyTick,
                Side = side,
                OriginX = originX,
                OriginZ = originZ,
                CellSize = cellSize,
                MinY = minY,
                MaxY = maxY
            };

            if (asyncWorkerEnabled && Volatile.Read(ref _disposed) == 0)
            {
                var cts = new CancellationTokenSource();
                var ct = cts.Token;
                entry.Cts = cts;
                entry.CompileTask = Task.Run(() =>
                {
                    try
                    {
                        if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                        {
                            return (Box3DCompiledHeightField?)null;
                        }
                        float localMinY = minY;
                        float localMaxY = maxY;
                        streetCatalog?.ApplyUrbanDeckPhysicsSink(
                            tx, tz, heights.AsSpan(0, sampleCount), side, originX, originZ, cellSize, ref localMinY, ref localMaxY);
                        return Box3DSoaWorld.CompileHeightField(
                            heights.AsSpan(0, sampleCount),
                            side,
                            side,
                            (cellSize, 1.0f, cellSize),
                            localMinY - 2f,
                            localMaxY + 2f);
                    }
                    finally
                    {
                        ArrayPool<float>.Shared.Return(heights);
                    }
                });
            }
            else
            {
                streetCatalog?.ApplyUrbanDeckPhysicsSink(
                    tx, tz, heights.AsSpan(0, sampleCount), side, originX, originZ, cellSize, ref minY, ref maxY);
                entry.MinY = minY;
                entry.MaxY = maxY;
                entry.Heights = heights;
            }

            _pendingDirtyHeightfields[idx] = entry;
            return entry;
        }

        private static float ComputeTileFocusDistSq(
            int grid,
            float tileSize,
            float half,
            int tx,
            int tz,
            ReadOnlySpan<(float X, float Z)> focusPoints)
        {
            float tileMinX = -half + tx * tileSize;
            float tileMaxX = tileMinX + tileSize;
            float tileMinZ = -half + tz * tileSize;
            float tileMaxZ = tileMinZ + tileSize;
            float bestD2 = float.PositiveInfinity;
            for (int fi = 0; fi < focusPoints.Length; fi++)
            {
                var fp = focusPoints[fi];
                float dx = fp.X < tileMinX ? (tileMinX - fp.X) : (fp.X > tileMaxX ? (fp.X - tileMaxX) : 0f);
                float dz = fp.Z < tileMinZ ? (tileMinZ - fp.Z) : (fp.Z > tileMaxZ ? (fp.Z - tileMaxZ) : 0f);
                float d2 = dx * dx + dz * dz;
                if (d2 < bestD2)
                {
                    bestD2 = d2;
                }
            }
            return bestD2;
        }

        private void ClearPendingDirtyHeightfield(int idx)
        {
            var entry = Interlocked.Exchange(ref _pendingDirtyHeightfields[idx], null);
            if (entry is null)
            {
                return;
            }
            try
            {
                entry.Cts?.Cancel();
            }
            catch
            {
            }
            if (entry.CompileTask is { } task)
            {
                if (task.IsCompleted)
                {
                    if (task.IsCompletedSuccessfully)
                    {
                        task.Result?.Dispose();
                    }
                    entry.Cts?.Dispose();
                }
                else
                {
                    var cts = entry.Cts;
                    _ = task.ContinueWith(static (t, state) =>
                    {
                        if (t.IsCompletedSuccessfully)
                        {
                            t.Result?.Dispose();
                        }
                        (state as CancellationTokenSource)?.Dispose();
                    }, cts, TaskScheduler.Default);
                }
            }
            else
            {
                entry.Cts?.Dispose();
            }
            if (entry.Heights is { } syncHeights)
            {
                ArrayPool<float>.Shared.Return(syncHeights);
                entry.Heights = null;
            }
        }

        private void ClearAllPendingDirtyHeightfields()
        {
            for (int i = 0; i < _pendingDirtyHeightfields.Length; i++)
            {
                if (_pendingDirtyHeightfields[i] is not null)
                {
                    ClearPendingDirtyHeightfield(i);
                }
            }
        }

        public bool SyncWindow(
            Box3DSoaWorld world,
            TerrainField terrain,
            float centerX,
            float centerZ,
            int halfTileRadius = 1,
            bool rebuildDirtyResident = true)
        {
            if (!terrain.IsHeightmapMode)
            {
                return false;
            }

            terrain.MapWorldToTile(centerX, centerZ, out int cx, out int cz);
            _heightfieldSyncTick++;
            int grid = terrain.TileGridCount;
            int minTx = Math.Max(0, cx - halfTileRadius);
            int maxTx = Math.Min(grid - 1, cx + halfTileRadius);
            int minTz = Math.Max(0, cz - halfTileRadius);
            int maxTz = Math.Min(grid - 1, cz + halfTileRadius);

            for (int tz = 0; tz < grid; tz++)
            {
                for (int tx = 0; tx < grid; tx++)
                {
                    int idx = tz * grid + tx;
                    if (_residentFlags[idx] && (tx < minTx || tx > maxTx || tz < minTz || tz > maxTz))
                    {
                        ClearPendingDirtyHeightfield(idx);
                        world.RemoveBody(_residentHandles[idx]);
                        _residentHandles[idx] = default;
                        _residentFlags[idx] = false;
                        _syncedStructuralVersions[idx] = 0;
                        ResidentTileCount--;
                    }
                }
            }

            bool deferredDirty = false;
            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    int idx = tz * grid + tx;
                    if (!rebuildDirtyResident && _residentFlags[idx])
                    {
                        _heightfieldLastUsedTick[idx] = _heightfieldSyncTick;
                        if (terrain.StructuralTileVersions[tx, tz] != _syncedStructuralVersions[idx])
                        {
                            deferredDirty = true;
                        }
                        continue;
                    }
                    EnsureTileResident(world, terrain, tx, tz);
                }
            }
            return deferredDirty;
        }

        public int EvictExcessDistantTilesIfLowSlots(Box3DSoaWorld world, int minFreeSlots = 128, int maxEvict = 4)
        {
            if (world.FreeBodySlots >= minFreeSlots || _lastEvictionStepCount == world.StepCount)
            {
                return 0;
            }
            int evicted = EvictDistantOrOldestTiles(
                world, targetTx: -100, targetTz: -100,
                keepHeightfieldIdx: -1, keepBuildingIdx: -1, keepTreeIdx: -1,
                maxEvict: maxEvict, requireStaleAge: true);
            if (evicted > 0)
            {
                _lastEvictionStepCount = world.StepCount;
            }
            return evicted;
        }

        private int TryQueueBoundedEviction(
            Box3DSoaWorld world,
            int targetTx,
            int targetTz,
            int keepHeightfieldIdx,
            int keepBuildingIdx,
            int keepTreeIdx,
            int maxEvict)
        {
            if (_lastEvictionStepCount == world.StepCount)
            {
                return 0;
            }
            int evicted = EvictDistantOrOldestTiles(
                world, targetTx, targetTz, keepHeightfieldIdx, keepBuildingIdx, keepTreeIdx, maxEvict, requireStaleAge: false);
            if (evicted > 0)
            {
                _lastEvictionStepCount = world.StepCount;
            }
            return evicted;
        }

        private int EvictDistantOrOldestTiles(
            Box3DSoaWorld world,
            int targetTx,
            int targetTz,
            int keepHeightfieldIdx,
            int keepBuildingIdx,
            int keepTreeIdx,
            int maxEvict,
            bool requireStaleAge = false)
        {
            const int grid = SionCityCatalog.TileGrid;
            int evicted = 0;
            while (evicted < maxEvict)
            {
                int bestKind = -1; // 0 = heightfield, 1 = building, 2 = tree
                int bestIdx = -1;
                long bestScore = long.MinValue;

                for (int idx = 0; idx < MaxTiles; idx++)
                {
                    int tx = idx % grid;
                    int tz = idx / grid;
                    int dx = tx - targetTx;
                    int dz = tz - targetTz;
                    long dist2 = targetTx >= 0 ? (long)dx * dx + (long)dz * dz : 0L;
                    bool outsideImmediate = targetTx < 0 || Math.Abs(dx) > 1 || Math.Abs(dz) > 1;

                    if (_residentFlags[idx] && idx != keepHeightfieldIdx && outsideImmediate)
                    {
                        long age = Math.Max(0, _heightfieldSyncTick - _heightfieldLastUsedTick[idx]);
                        if (!requireStaleAge || age >= 2)
                        {
                            long score = age * 1024L + dist2;
                            if (score > bestScore)
                            {
                                bestScore = score;
                                bestKind = 0;
                                bestIdx = idx;
                            }
                        }
                    }
                    if (_buildingResidentFlags[idx] && idx != keepBuildingIdx && outsideImmediate)
                    {
                        long age = Math.Max(0, _buildingSyncTick - _buildingLastUsedTick[idx]);
                        if (!requireStaleAge || age >= 2)
                        {
                            long score = age * 1024L + dist2;
                            if (score > bestScore)
                            {
                                bestScore = score;
                                bestKind = 1;
                                bestIdx = idx;
                            }
                        }
                    }
                    if (_treeResidentFlags[idx] && idx != keepTreeIdx && outsideImmediate)
                    {
                        long age = Math.Max(0, _treeSyncTick - _treeLastUsedTick[idx]);
                        if (!requireStaleAge || age >= 2)
                        {
                            long score = age * 1024L + dist2;
                            if (score > bestScore)
                            {
                                bestScore = score;
                                bestKind = 2;
                                bestIdx = idx;
                            }
                        }
                    }
                    if (_streetResidentFlags[idx] && outsideImmediate)
                    {
                        long age = Math.Max(0, _streetSyncTick - _streetLastUsedTick[idx]);
                        if (!requireStaleAge || age >= 2)
                        {
                            long score = age * 1024L + dist2;
                            if (score > bestScore)
                            {
                                bestScore = score;
                                bestKind = 3;
                                bestIdx = idx;
                            }
                        }
                    }
                    if (_floodlightResidentFlags[idx] && outsideImmediate)
                    {
                        long age = Math.Max(0, _floodlightSyncTick - _floodlightLastUsedTick[idx]);
                        if (!requireStaleAge || age >= 2)
                        {
                            long score = age * 1024L + dist2;
                            if (score > bestScore)
                            {
                                bestScore = score;
                                bestKind = 4;
                                bestIdx = idx;
                            }
                        }
                    }
                }

                if (bestKind < 0)
                {
                    break;
                }

                if (bestKind == 0)
                {
                    ClearPendingDirtyHeightfield(bestIdx);
                    world.RemoveBody(_residentHandles[bestIdx]);
                    _residentHandles[bestIdx] = default;
                    _residentFlags[bestIdx] = false;
                    _syncedStructuralVersions[bestIdx] = 0;
                    ResidentTileCount--;
                }
                else if (bestKind == 1)
                {
                    ClearPendingDirtyBuilding(bestIdx);
                    world.RemoveBody(_buildingHandles[bestIdx]);
                    _buildingHandles[bestIdx] = default;
                    _buildingResidentFlags[bestIdx] = false;
                    _buildingTileActivated[bestIdx] = false;
                    _syncedBuildingVersions[bestIdx] = 0;
                    ResidentBuildingTileCount--;
                }
                else if (bestKind == 2)
                {
                    ClearPendingDirtyTree(bestIdx);
                    world.RemoveBody(_treeHandles[bestIdx]);
                    _treeHandles[bestIdx] = default;
                    _treeResidentFlags[bestIdx] = false;
                    _treeTileActivated[bestIdx] = false;
                    _syncedTreeVersions[bestIdx] = 0;
                    ResidentTreeTileCount--;
                }
                else if (bestKind == 3)
                {
                    ClearPendingDirtyStreet(bestIdx);
                    world.RemoveBody(_streetHandles[bestIdx]);
                    _streetHandles[bestIdx] = default;
                    _streetResidentFlags[bestIdx] = false;
                    _streetTileActivated[bestIdx] = false;
                    _syncedStreetStructuralVersions[bestIdx] = 0;
                    ResidentStreetTileCount--;
                }
                else
                {
                    ClearPendingDirtyFloodlight(bestIdx);
                    world.RemoveBody(_floodlightHandles[bestIdx]);
                    _floodlightHandles[bestIdx] = default;
                    _floodlightResidentFlags[bestIdx] = false;
                    _floodlightTileActivated[bestIdx] = false;
                    _syncedFloodlightVersions[bestIdx] = 0;
                    ResidentFloodlightTileCount--;
                }
                evicted++;
            }
            return evicted;
        }

        private static bool SlabClip(float o, float d, float minB, float maxB, ref float tMin, ref float tMax)
        {
            if (MathF.Abs(d) < 1e-9f)
            {
                return o >= minB && o <= maxB;
            }
            float invD = 1f / d;
            float t1 = (minB - o) * invD;
            float t2 = (maxB - o) * invD;
            if (t1 > t2) (t1, t2) = (t2, t1);
            tMin = MathF.Max(tMin, t1);
            tMax = MathF.Min(tMax, t2);
            return tMax >= tMin;
        }
    }
}
