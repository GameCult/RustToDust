using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace RustToDust.Core.Navigation
{
    /// <summary>
    /// Immutable point-in-time height snapshot of touched dirty rects for race-free off-thread
    /// occupancy rasterisation and nav-cell slope evaluation.
    /// Samples a compact 4 m grid strictly covering each dirty rect (instead of entire 192 m tiles)
    /// so sim-thread capture takes microseconds.
    /// </summary>
    internal sealed class TerrainTileHeightSnapshot
    {
        private const float PatchCellSize = 8f;

        private readonly struct HeightPatch
        {
            public readonly float MinX;
            public readonly float MinZ;
            public readonly float MaxX;
            public readonly float MaxZ;
            public readonly int W;
            public readonly int H;
            public readonly float[] Heights;

            public HeightPatch(float minX, float minZ, float maxX, float maxZ, int w, int h, float[] heights)
            {
                MinX = minX;
                MinZ = minZ;
                MaxX = maxX;
                MaxZ = maxZ;
                W = w;
                H = h;
                Heights = heights;
            }
        }

        private readonly TerrainField _baseTerrain;
        private readonly float _halfExtent;
        private readonly List<HeightPatch> _patches = new(4);

        public TerrainTileHeightSnapshot(TerrainField terrain)
        {
            _baseTerrain = terrain;
            _halfExtent = terrain.MapHalfExtent;
        }

        public TerrainField BaseTerrain => _baseTerrain;

        public void CaptureTilesForRect(float minX, float minZ, float maxX, float maxZ)
        {
            float cMinX = Math.Clamp(MathF.Floor(minX / PatchCellSize) * PatchCellSize, -_halfExtent, _halfExtent);
            float cMinZ = Math.Clamp(MathF.Floor(minZ / PatchCellSize) * PatchCellSize, -_halfExtent, _halfExtent);
            float cMaxX = Math.Clamp(MathF.Ceiling(maxX / PatchCellSize) * PatchCellSize, -_halfExtent, _halfExtent);
            float cMaxZ = Math.Clamp(MathF.Ceiling(maxZ / PatchCellSize) * PatchCellSize, -_halfExtent, _halfExtent);
            if (cMinX > cMaxX || cMinZ > cMaxZ)
            {
                return;
            }

            // Skip if already covered by an existing patch.
            for (int i = 0; i < _patches.Count; i++)
            {
                var p = _patches[i];
                if (p.MinX <= cMinX && p.MinZ <= cMinZ && p.MaxX >= cMaxX && p.MaxZ >= cMaxZ)
                {
                    return;
                }
            }

            int w = Math.Max(2, (int)MathF.Ceiling((cMaxX - cMinX) / PatchCellSize) + 1);
            int h = Math.Max(2, (int)MathF.Ceiling((cMaxZ - cMinZ) / PatchCellSize) + 1);
            var arr = new float[w * h];
            for (int iz = 0; iz < h; iz++)
            {
                float wz = Math.Min(_halfExtent, cMinZ + iz * PatchCellSize);
                int row = iz * w;
                for (int ix = 0; ix < w; ix++)
                {
                    float wx = Math.Min(_halfExtent, cMinX + ix * PatchCellSize);
                    arr[row + ix] = _baseTerrain.SampleHeight(wx, wz);
                }
            }

            _patches.Add(new HeightPatch(cMinX, cMinZ, cMinX + (w - 1) * PatchCellSize, cMinZ + (h - 1) * PatchCellSize, w, h, arr));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float SampleHeight(float x, float z)
        {
            float cx = Math.Clamp(x, -_halfExtent, _halfExtent);
            float cz = Math.Clamp(z, -_halfExtent, _halfExtent);
            for (int i = 0; i < _patches.Count; i++)
            {
                var p = _patches[i];
                if (cx < p.MinX || cx > p.MaxX || cz < p.MinZ || cz > p.MaxZ)
                {
                    continue;
                }
                float fx = Math.Clamp((cx - p.MinX) * (1f / PatchCellSize), 0f, p.W - 1f);
                float fz = Math.Clamp((cz - p.MinZ) * (1f / PatchCellSize), 0f, p.H - 1f);
                int ix = Math.Clamp((int)fx, 0, p.W - 2);
                int iz = Math.Clamp((int)fz, 0, p.H - 2);
                float ux = Math.Clamp(fx - ix, 0f, 1f);
                float uz = Math.Clamp(fz - iz, 0f, 1f);
                int row0 = iz * p.W;
                int row1 = row0 + p.W;
                var arr = p.Heights;
                float h00 = arr[row0 + ix];
                float h10 = arr[row0 + ix + 1];
                float h01 = arr[row1 + ix];
                float h11 = arr[row1 + ix + 1];
                return (h00 * (1f - ux) + h10 * ux) * (1f - uz) + (h01 * (1f - ux) + h11 * ux) * uz;
            }
            return _baseTerrain.SampleBaseHeight(cx, cz);
        }
    }

    internal sealed class AsyncOccupancyDirtyRectSnapshot
    {
        public OccupancyDirtyRect Rect;
        public SionTileCollisionSnapshot? CitySnapshot;
        public SionTileTreeSnapshot TreeSnapshot;
        public SionTileFloodlightSnapshot FloodlightSnapshot;
    }

    internal sealed class AsyncOccupancyRefreshPayload
    {
        public bool AnyReset;
        public int TargetCitySeq;
        public int TargetTreeSeq;
        public int TargetFloodlightSeq;
        public int TargetCityResetSeq;
        public int TargetTreeResetSeq;
        public int TargetFloodlightResetSeq;
        public AsyncOccupancyDirtyRectSnapshot[] RectSnapshots = Array.Empty<AsyncOccupancyDirtyRectSnapshot>();
        public int[] TouchedTileIndices = Array.Empty<int>();
        public ulong[]?[] DetachedBlocked = Array.Empty<ulong[]>();
        public ulong[]?[] DetachedInterior = Array.Empty<ulong[]>();
        public ulong[]?[] DetachedCityWalls = Array.Empty<ulong[]>();
        public SionCityCatalog? CityCatalog;
        public SionStreetCatalog? Streets;
        public ArenaBoxSpec[]? CoverBoxes;
        public TerrainTileHeightSnapshot TerrainSnapshot = null!;
    }

    /// <summary>
    /// Single-authority 1 m static occupancy raster derived from Box3D's real collision mesh
    /// sources (city walls + non-overpass building interior fill + enclosed-cavity flood fill,
    /// streets, floodlights, non-trampleable tree trunks, and cover boxes).
    /// Pristine raster is built once per process per map fingerprint and shared read-only across
    /// matches; each match holds a copy-on-write per-tile overlay updated when TileColVersions change.
    /// </summary>
    public sealed class StaticOccupancy
    {
        public const float CellSizeMeters = 1f;
        public const float GroundBandMinOffsetM = 0.4f;
        public const float GroundBandMaxOffsetM = 2.5f;
        public const float CellHitRadiusM = 0.71f;
        public const float InteriorMinOffsetM = -1.0f;

        private const float CellHitRadiusSq = CellHitRadiusM * CellHitRadiusM;
        private const int SionTileGrid = SionCityCatalog.TileGrid; // 16
        private const int SionTileCount = SionCityCatalog.TileCount; // 256
        private const int SionTileCells = 192; // 192 m / 1 m
        private const int SionTileBitCount = SionTileCells * SionTileCells; // 36,864
        private const int SionTileUlongCount = SionTileBitCount >> 6; // 576
        private const int MaxCachedPristineEntries = 32;
        private const int DiskCacheFormatVersion = 1;
        private const uint DiskCacheMagic = 0x524F4343u; // "ROCC"
        private const int DiskCacheHeaderBytes = 4 + 4 + 4 + 4 + 32 + 32 + 4; // 84
        private const int SionDiskCachePayloadBytes = 3 * SionTileCount * SionTileUlongCount * sizeof(ulong); // 3,538,944

        private sealed class PristineRaster
        {
            public readonly string Fingerprint;
            public readonly float HalfExtent;
            public readonly int GridRes;
            public readonly bool IsTiledSion;
            public readonly ulong[][]? BlockedTiles;
            public readonly ulong[][]? InteriorTiles;
            public readonly ulong[][]? CityWallTiles;
            public readonly ulong[]? FlatBlocked;
            public readonly ulong[]? FlatInterior;
            public readonly double BuildMs;
            public readonly string Breakdown;

            public PristineRaster(
                string fingerprint,
                float halfExtent,
                int gridRes,
                bool isTiledSion,
                ulong[][]? blockedTiles,
                ulong[][]? interiorTiles,
                ulong[][]? cityWallTiles,
                ulong[]? flatBlocked,
                ulong[]? flatInterior,
                double buildMs,
                string breakdown = "")
            {
                Fingerprint = fingerprint;
                HalfExtent = halfExtent;
                GridRes = gridRes;
                IsTiledSion = isTiledSion;
                BlockedTiles = blockedTiles;
                InteriorTiles = interiorTiles;
                CityWallTiles = cityWallTiles;
                FlatBlocked = flatBlocked;
                FlatInterior = flatInterior;
                BuildMs = buildMs;
                Breakdown = breakdown;
            }
        }

        private static readonly object PristineCacheLock = new();
        private static readonly Dictionary<string, PristineRaster> PristineCache = new(StringComparer.Ordinal);
        private static readonly Queue<string> PristineInsertionOrder = new();
        private static readonly Dictionary<string, Task> InFlightPrewarms = new(StringComparer.Ordinal);

        private readonly PristineRaster _pristine;
        private readonly ulong[]?[] _overlayBlocked;
        private readonly ulong[]?[] _overlayInterior;
        private readonly ulong[]?[] _overlayCityWalls;
        private int _lastCityDirtySeq;
        private int _lastCityResetSeq;
        private int _lastTreeDirtySeq;
        private int _lastTreeResetSeq;
        private int _lastFloodlightDirtySeq;
        private int _lastFloodlightResetSeq;
        private readonly List<OccupancyDirtyRect> _appliedDirtyRects = new(32);
        private readonly List<OccupancyDirtyRect> _pendingDirtyRects = new(32);
        private readonly List<Vector3> _scratchVerts = new(1024);
        private readonly List<int> _scratchColIndices = new(2048);
        private readonly List<int> _scratchIntIndices = new(1024);
        private readonly List<int> _scratchPlinthIndices = new(512);
        private readonly List<ushort> _scratchBuildingIds = new(16);
        private readonly List<ushort> _scratchStandingIds = new(16);
        private readonly FloodFillScratch _bfsScratch = new();
        private float[] _localTerrainCache = Array.Empty<float>();
        private float[] _localBlockMinY = Array.Empty<float>();
        private float[] _localBlockMaxY = Array.Empty<float>();
        private float[] _localBlockSampleBuf = Array.Empty<float>();

        private StaticOccupancy(PristineRaster pristine, MatchState state, bool pristineBuiltHere)
        {
            _pristine = pristine;
            HalfExtent = pristine.HalfExtent;
            GridRes = pristine.GridRes;
            IsTiledSion = pristine.IsTiledSion;
            PristineBuiltByThisInstance = pristineBuiltHere;
            PristineBuildMs = pristine.BuildMs;
            Version = 1;

            if (IsTiledSion)
            {
                _overlayBlocked = new ulong[SionTileCount][];
                _overlayInterior = new ulong[SionTileCount][];
                _overlayCityWalls = new ulong[SionTileCount][];
                _lastCityDirtySeq = state.SionCity?.OccupancyDirtySeq ?? 0;
                _lastCityResetSeq = state.SionCity?.OccupancyResetSeq ?? 0;
                _lastTreeDirtySeq = state.SionTrees?.OccupancyDirtySeq ?? 0;
                _lastTreeResetSeq = state.SionTrees?.OccupancyResetSeq ?? 0;
                _lastFloodlightDirtySeq = state.SionFloodlights?.OccupancyDirtySeq ?? 0;
                _lastFloodlightResetSeq = state.SionFloodlights?.OccupancyResetSeq ?? 0;
            }
            else
            {
                _overlayBlocked = Array.Empty<ulong[]>();
                _overlayInterior = Array.Empty<ulong[]>();
                _overlayCityWalls = Array.Empty<ulong[]>();
            }
        }

        public float HalfExtent { get; }
        public int GridRes { get; }
        public bool IsTiledSion { get; }
        public int Version { get; private set; }
        public int ResetEpoch { get; private set; }
        public IReadOnlyList<OccupancyDirtyRect> AppliedDirtyRects => _appliedDirtyRects;
        public int AppliedDirtySeq => _appliedDirtyRects.Count;
        public double PristineBuildMs { get; }
        public bool PristineBuiltByThisInstance { get; }
        public string PristineBreakdown => _pristine.Breakdown;

        public bool SharesPristineWith(StaticOccupancy other) =>
            other is not null && ReferenceEquals(_pristine, other._pristine);

        public static StaticOccupancy BuildOrSharePristine(MatchState state) =>
            BuildOrSharePristine(state, bypassDiskCache: false, diskCacheDirOverride: null);

        public static StaticOccupancy BuildOrSharePristine(
            MatchState state,
            bool bypassDiskCache,
            string? diskCacheDirOverride = null,
            bool bypassInMemoryCache = false,
            bool forceSequential = false)
        {
            ArgumentNullException.ThrowIfNull(state);

            string fp = state.MapKind == ArenaMapKind.Sion && state.SionMap is not null
                ? state.SionMap.AssetFingerprint
                : $"desert:{state.Seed}:{state.Terrain.MapHalfExtent:F1}";

            if (!bypassInMemoryCache)
            {
                PristineRaster? cached;
                lock (PristineCacheLock)
                {
                    PristineCache.TryGetValue(fp, out cached);
                }

                if (cached is not null)
                {
                    return new StaticOccupancy(cached, state, pristineBuiltHere: false);
                }
            }

            float half = state.Terrain.MapHalfExtent;
            int gridRes = (int)MathF.Ceiling(half * 2f);
            bool isTiledSion = state.MapKind == ArenaMapKind.Sion &&
                               state.SionCity is not null &&
                               gridRes == SionTileGrid * SionTileCells;
            bool canUseDiskCache = isTiledSion &&
                                   !bypassDiskCache &&
                                   state.ArenaCoverBoxes.Count == 0 &&
                                   state.SionMap is not null;

            PristineRaster? built = null;
            byte[]? keyHash = null;
            string? cachePath = null;
            if (canUseDiskCache)
            {
                keyHash = ComputeSionDiskCacheKeySha256(
                    state.SionMap!.AssetFingerprint,
                    half,
                    gridRes,
                    state.SionFloodlights);
                cachePath = ResolveDiskCacheFilePath(keyHash, diskCacheDirOverride);
                TryLoadSionDiskCache(cachePath, fp, half, gridRes, keyHash, out built);
            }

            bool builtFromCold = false;
            if (built is null)
            {
                built = BuildPristineRaster(fp, state, parallel: !forceSequential);
                builtFromCold = true;
                if (canUseDiskCache && cachePath is not null && keyHash is not null && built.IsTiledSion)
                {
                    TrySaveSionDiskCache(cachePath, keyHash, built);
                }
            }

            if (bypassInMemoryCache)
            {
                return new StaticOccupancy(built, state, pristineBuiltHere: builtFromCold);
            }

            bool builtHere = builtFromCold;
            lock (PristineCacheLock)
            {
                if (PristineCache.TryGetValue(fp, out var existing))
                {
                    built = existing;
                    builtHere = false;
                }
                else
                {
                    InsertPristineCacheLocked(fp, built);
                }
            }

            return new StaticOccupancy(built, state, pristineBuiltHere: builtHere);
        }

        private static void InsertPristineCacheLocked(string fp, PristineRaster built)
        {
            if (PristineCache.Count >= MaxCachedPristineEntries)
            {
                while (PristineCache.Count >= MaxCachedPristineEntries && PristineInsertionOrder.Count > 0)
                {
                    string evictKey = PristineInsertionOrder.Dequeue();
                    // Keep Sion map fingerprints pinned; only evict per-seed desert rasters.
                    if (evictKey.StartsWith("desert:", StringComparison.Ordinal))
                    {
                        PristineCache.Remove(evictKey);
                    }
                    else
                    {
                        PristineInsertionOrder.Enqueue(evictKey);
                        break;
                    }
                }
            }
            PristineCache[fp] = built;
            PristineInsertionOrder.Enqueue(fp);
        }

        public static Task PrewarmSionPristineAsync(SionMapData? sionMap, string? diskCacheDirOverride = null)
        {
            if (sionMap?.CityCatalog is null)
            {
                return Task.CompletedTask;
            }

            string fp = sionMap.AssetFingerprint;
            lock (PristineCacheLock)
            {
                if (PristineCache.ContainsKey(fp))
                {
                    return Task.CompletedTask;
                }
                if (InFlightPrewarms.TryGetValue(fp, out var existingTask))
                {
                    return existingTask;
                }

                Task task = Task.Run(() =>
                {
                    try
                    {
                        PrewarmSionPristineCore(sionMap, diskCacheDirOverride);
                    }
                    finally
                    {
                        lock (PristineCacheLock)
                        {
                            InFlightPrewarms.Remove(fp);
                        }
                    }
                });
                InFlightPrewarms[fp] = task;
                return task;
            }
        }

        private static void PrewarmSionPristineCore(SionMapData sionMap, string? diskCacheDirOverride)
        {
            string fp = sionMap.AssetFingerprint;
            lock (PristineCacheLock)
            {
                if (PristineCache.ContainsKey(fp))
                {
                    return;
                }
            }

            SionCityCatalog.PrewarmSionSimulationJit();

            var terrain = sionMap.Ground.PopulatedTileCount > 0
                ? TerrainField.LoadGroundCatalog(
                    sionMap.Ground,
                    sionMap.Metadata.SizeMeters,
                    sionMap.Metadata.MinY,
                    sionMap.Metadata.MaxY,
                    42UL)
                : TerrainField.LoadSharedHeightmap(
                    sionMap.Metadata.SizeMeters,
                    sionMap.Metadata.GridRes,
                    sionMap.Metadata.TileGrid,
                    sionMap.BaseDem,
                    sionMap.BaseDemMinY,
                    sionMap.BaseDemScale,
                    sionMap.Metadata.MinY,
                    sionMap.Metadata.MaxY,
                    42UL);
            if (!terrain.IsTinMode && (sionMap.Tracks.Count > 0 || sionMap.Crossings.Count > 0))
            {
                var staticBrushes = new List<TerrainBrush>(sionMap.Tracks.Count + sionMap.Crossings.Count);
                staticBrushes.AddRange(sionMap.Tracks.Brushes);
                staticBrushes.AddRange(sionMap.Crossings.Brushes);
                terrain.InitializeStaticBrushes(staticBrushes);
            }

            var catalog = sionMap.CityCatalog!;
            var trees = sionMap.Trees.Count > 0 ? new SionTreeDestructionState(sionMap.Trees) : null;
            var floodlights = new SionFloodlightDestructionState(
                SionFloodlightCatalog.CreateSionDefault(terrain, sionMap.Streets));

            float half = terrain.MapHalfExtent;
            int gridRes = (int)MathF.Ceiling(half * 2f);
            byte[] keyHash = ComputeSionDiskCacheKeySha256(fp, half, gridRes, floodlights);
            string cachePath = ResolveDiskCacheFilePath(keyHash, diskCacheDirOverride);

            if (!TryLoadSionDiskCache(cachePath, fp, half, gridRes, keyHash, out var raster) || raster is null)
            {
                raster = BuildPristineRasterCore(
                    fp,
                    terrain,
                    catalog,
                    sionMap.Streets,
                    trees,
                    floodlights,
                    coverBoxes: null,
                    parallel: true);
                if (raster.IsTiledSion)
                {
                    TrySaveSionDiskCache(cachePath, keyHash, raster);
                }
            }

            lock (PristineCacheLock)
            {
                if (!PristineCache.ContainsKey(fp))
                {
                    InsertPristineCacheLocked(fp, raster);
                }
            }
        }

        public static bool ArePristineRastersBitEqual(StaticOccupancy a, StaticOccupancy b)
        {
            if (a._pristine.IsTiledSion != b._pristine.IsTiledSion ||
                a._pristine.GridRes != b._pristine.GridRes)
            {
                return false;
            }
            if (!a._pristine.IsTiledSion)
            {
                return a._pristine.FlatBlocked.AsSpan().SequenceEqual(b._pristine.FlatBlocked) &&
                       a._pristine.FlatInterior.AsSpan().SequenceEqual(b._pristine.FlatInterior);
            }
            for (int t = 0; t < SionTileCount; t++)
            {
                if (!a._pristine.BlockedTiles![t].AsSpan().SequenceEqual(b._pristine.BlockedTiles![t]) ||
                    !a._pristine.InteriorTiles![t].AsSpan().SequenceEqual(b._pristine.InteriorTiles![t]) ||
                    !a._pristine.CityWallTiles![t].AsSpan().SequenceEqual(b._pristine.CityWallTiles![t]))
                {
                    return false;
                }
            }
            return true;
        }

        public bool IsBlocked(float x, float z, float padding = 0f)
        {
            if (!float.IsFinite(x) || !float.IsFinite(z))
            {
                return true;
            }
            if (x < -HalfExtent || x >= HalfExtent || z < -HalfExtent || z >= HalfExtent)
            {
                return true;
            }

            float pad = float.IsFinite(padding) ? MathF.Max(0f, padding) : 0f;
            if (pad <= 0f)
            {
                int gx = Math.Clamp((int)MathF.Floor(x + HalfExtent), 0, GridRes - 1);
                int gz = Math.Clamp((int)MathF.Floor(z + HalfExtent), 0, GridRes - 1);
                return GetBlockedCell(gx, gz);
            }

            int minGx = Math.Clamp((int)MathF.Floor(x - pad + HalfExtent), 0, GridRes - 1);
            int maxGx = Math.Clamp((int)MathF.Floor(x + pad + HalfExtent), 0, GridRes - 1);
            int minGz = Math.Clamp((int)MathF.Floor(z - pad + HalfExtent), 0, GridRes - 1);
            int maxGz = Math.Clamp((int)MathF.Floor(z + pad + HalfExtent), 0, GridRes - 1);
            float padSq = pad * pad;

            for (int gz = minGz; gz <= maxGz; gz++)
            {
                float cellMinZ = -HalfExtent + gz;
                float cellMaxZ = cellMinZ + 1f;
                float dz = z < cellMinZ ? cellMinZ - z : (z > cellMaxZ ? z - cellMaxZ : 0f);
                float dzSq = dz * dz;
                if (dzSq > padSq)
                {
                    continue;
                }
                for (int gx = minGx; gx <= maxGx; gx++)
                {
                    float cellMinX = -HalfExtent + gx;
                    float cellMaxX = cellMinX + 1f;
                    float dx = x < cellMinX ? cellMinX - x : (x > cellMaxX ? x - cellMaxX : 0f);
                    if (dx * dx + dzSq <= padSq && GetBlockedCell(gx, gz))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        public bool IsBuildingInterior(float x, float z)
        {
            if (!float.IsFinite(x) || !float.IsFinite(z) ||
                x < -HalfExtent || x >= HalfExtent || z < -HalfExtent || z >= HalfExtent)
            {
                return false;
            }

            int gx = Math.Clamp((int)MathF.Floor(x + HalfExtent), 0, GridRes - 1);
            int gz = Math.Clamp((int)MathF.Floor(z + HalfExtent), 0, GridRes - 1);
            return GetInteriorCell(gx, gz);
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public bool Refresh(MatchState state)
        {
            ArgumentNullException.ThrowIfNull(state);
            if (!IsTiledSion)
            {
                return false;
            }

            var city = state.SionCity;
            var trees = state.SionTrees;
            var fl = state.SionFloodlights;

            int cityReset = city?.OccupancyResetSeq ?? 0;
            int treeReset = trees?.OccupancyResetSeq ?? 0;
            int flReset = fl?.OccupancyResetSeq ?? 0;
            bool anyReset = cityReset != _lastCityResetSeq ||
                            treeReset != _lastTreeResetSeq ||
                            flReset != _lastFloodlightResetSeq;

            if (anyReset)
            {
                Array.Clear(_overlayBlocked);
                Array.Clear(_overlayInterior);
                Array.Clear(_overlayCityWalls);
                _appliedDirtyRects.Clear();
                _lastCityDirtySeq = 0;
                _lastTreeDirtySeq = 0;
                _lastFloodlightDirtySeq = 0;
                _lastCityResetSeq = cityReset;
                _lastTreeResetSeq = treeReset;
                _lastFloodlightResetSeq = flReset;
                ResetEpoch++;
            }

            int citySeq = city?.OccupancyDirtySeq ?? 0;
            int treeSeq = trees?.OccupancyDirtySeq ?? 0;
            int flSeq = fl?.OccupancyDirtySeq ?? 0;

            if (!anyReset &&
                citySeq == _lastCityDirtySeq &&
                treeSeq == _lastTreeDirtySeq &&
                flSeq == _lastFloodlightDirtySeq)
            {
                return false;
            }

            _pendingDirtyRects.Clear();

            static void AddDeduped(List<OccupancyDirtyRect> dst, in OccupancyDirtyRect r)
            {
                if (r.MaxX < r.MinX || r.MaxZ < r.MinZ)
                {
                    return;
                }
                for (int i = dst.Count - 1; i >= 0; i--)
                {
                    var existing = dst[i];
                    if (existing.MinX <= r.MinX && existing.MinZ <= r.MinZ &&
                        existing.MaxX >= r.MaxX && existing.MaxZ >= r.MaxZ)
                    {
                        return;
                    }
                    if (r.MinX <= existing.MinX && r.MinZ <= existing.MinZ &&
                        r.MaxX >= existing.MaxX && r.MaxZ >= existing.MaxZ)
                    {
                        dst.RemoveAt(i);
                    }
                }
                dst.Add(r);
            }

            if (city is not null && _lastCityDirtySeq < citySeq)
            {
                var rects = city.OccupancyDirtyRects;
                for (int i = _lastCityDirtySeq; i < citySeq; i++)
                {
                    AddDeduped(_pendingDirtyRects, rects[i]);
                }
                _lastCityDirtySeq = citySeq;
            }

            if (trees is not null && _lastTreeDirtySeq < treeSeq)
            {
                var rects = trees.OccupancyDirtyRects;
                for (int i = _lastTreeDirtySeq; i < treeSeq; i++)
                {
                    AddDeduped(_pendingDirtyRects, rects[i]);
                }
                _lastTreeDirtySeq = treeSeq;
            }

            if (fl is not null && _lastFloodlightDirtySeq < flSeq)
            {
                var rects = fl.OccupancyDirtyRects;
                for (int i = _lastFloodlightDirtySeq; i < flSeq; i++)
                {
                    AddDeduped(_pendingDirtyRects, rects[i]);
                }
                _lastFloodlightDirtySeq = flSeq;
            }

            // Coalesce overlapping rects whose union area <= 1.25x sum of areas.
            bool merged;
            do
            {
                merged = false;
                for (int i = 0; i < _pendingDirtyRects.Count && !merged; i++)
                {
                    var a = _pendingDirtyRects[i];
                    float areaA = (a.MaxX - a.MinX) * (a.MaxZ - a.MinZ);
                    for (int j = i + 1; j < _pendingDirtyRects.Count; j++)
                    {
                        var b = _pendingDirtyRects[j];
                        if (a.MinX > b.MaxX || b.MinX > a.MaxX || a.MinZ > b.MaxZ || b.MinZ > a.MaxZ)
                        {
                            continue;
                        }
                        float uMinX = MathF.Min(a.MinX, b.MinX);
                        float uMinZ = MathF.Min(a.MinZ, b.MinZ);
                        float uMaxX = MathF.Max(a.MaxX, b.MaxX);
                        float uMaxZ = MathF.Max(a.MaxZ, b.MaxZ);
                        float areaB = (b.MaxX - b.MinX) * (b.MaxZ - b.MinZ);
                        float areaU = (uMaxX - uMinX) * (uMaxZ - uMinZ);
                        if (areaU <= 1.25f * (areaA + areaB))
                        {
                            _pendingDirtyRects[i] = new OccupancyDirtyRect(uMinX, uMinZ, uMaxX, uMaxZ);
                            _pendingDirtyRects.RemoveAt(j);
                            merged = true;
                            break;
                        }
                    }
                }
            }
            while (merged);

            for (int i = 0; i < _pendingDirtyRects.Count; i++)
            {
                var rect = _pendingDirtyRects[i];
                RasteriseSionDirtyRect(state, in rect);
                _appliedDirtyRects.Add(rect);
            }

            Version++;
            return true;
        }

        internal bool HasPendingDirtyWork(MatchState state)
        {
            if (!IsTiledSion)
            {
                return false;
            }
            var city = state.SionCity;
            var trees = state.SionTrees;
            var fl = state.SionFloodlights;
            int cityReset = city?.OccupancyResetSeq ?? 0;
            int treeReset = trees?.OccupancyResetSeq ?? 0;
            int flReset = fl?.OccupancyResetSeq ?? 0;
            if (cityReset != _lastCityResetSeq || treeReset != _lastTreeResetSeq || flReset != _lastFloodlightResetSeq)
            {
                return true;
            }
            int citySeq = city?.OccupancyDirtySeq ?? 0;
            int treeSeq = trees?.OccupancyDirtySeq ?? 0;
            int flSeq = fl?.OccupancyDirtySeq ?? 0;
            return citySeq != _lastCityDirtySeq || treeSeq != _lastTreeDirtySeq || flSeq != _lastFloodlightDirtySeq;
        }

        internal AsyncOccupancyRefreshPayload? CaptureAsyncRefreshPayload(
            MatchState state,
            TerrainTileHeightSnapshot terrainSnapshot)
        {
            if (!IsTiledSion)
            {
                return null;
            }

            var city = state.SionCity;
            var trees = state.SionTrees;
            var fl = state.SionFloodlights;

            int cityReset = city?.OccupancyResetSeq ?? 0;
            int treeReset = trees?.OccupancyResetSeq ?? 0;
            int flReset = fl?.OccupancyResetSeq ?? 0;
            bool anyReset = cityReset != _lastCityResetSeq ||
                            treeReset != _lastTreeResetSeq ||
                            flReset != _lastFloodlightResetSeq;

            int citySeq = city?.OccupancyDirtySeq ?? 0;
            int treeSeq = trees?.OccupancyDirtySeq ?? 0;
            int flSeq = fl?.OccupancyDirtySeq ?? 0;

            if (!anyReset &&
                citySeq == _lastCityDirtySeq &&
                treeSeq == _lastTreeDirtySeq &&
                flSeq == _lastFloodlightDirtySeq)
            {
                return null;
            }

            int startCitySeq = anyReset ? 0 : _lastCityDirtySeq;
            int startTreeSeq = anyReset ? 0 : _lastTreeDirtySeq;
            int startFlSeq = anyReset ? 0 : _lastFloodlightDirtySeq;

            _pendingDirtyRects.Clear();

            static void AddDedupedAsync(List<OccupancyDirtyRect> dst, in OccupancyDirtyRect r)
            {
                if (r.MaxX < r.MinX || r.MaxZ < r.MinZ)
                {
                    return;
                }
                for (int i = dst.Count - 1; i >= 0; i--)
                {
                    var existing = dst[i];
                    if (existing.MinX <= r.MinX && existing.MinZ <= r.MinZ &&
                        existing.MaxX >= r.MaxX && existing.MaxZ >= r.MaxZ)
                    {
                        return;
                    }
                    if (r.MinX <= existing.MinX && r.MinZ <= existing.MinZ &&
                        r.MaxX >= existing.MaxX && r.MaxZ >= existing.MaxZ)
                    {
                        dst.RemoveAt(i);
                    }
                }
                dst.Add(r);
            }

            if (city is not null && startCitySeq < citySeq)
            {
                var rects = city.OccupancyDirtyRects;
                for (int i = startCitySeq; i < citySeq; i++)
                {
                    AddDedupedAsync(_pendingDirtyRects, rects[i]);
                }
            }

            if (trees is not null && startTreeSeq < treeSeq)
            {
                var rects = trees.OccupancyDirtyRects;
                for (int i = startTreeSeq; i < treeSeq; i++)
                {
                    AddDedupedAsync(_pendingDirtyRects, rects[i]);
                }
            }

            if (fl is not null && startFlSeq < flSeq)
            {
                var rects = fl.OccupancyDirtyRects;
                for (int i = startFlSeq; i < flSeq; i++)
                {
                    AddDedupedAsync(_pendingDirtyRects, rects[i]);
                }
            }

            bool merged;
            do
            {
                merged = false;
                for (int i = 0; i < _pendingDirtyRects.Count && !merged; i++)
                {
                    var a = _pendingDirtyRects[i];
                    float areaA = (a.MaxX - a.MinX) * (a.MaxZ - a.MinZ);
                    for (int j = i + 1; j < _pendingDirtyRects.Count; j++)
                    {
                        var b = _pendingDirtyRects[j];
                        if (a.MinX > b.MaxX || b.MinX > a.MaxX || a.MinZ > b.MaxZ || b.MinZ > a.MaxZ)
                        {
                            continue;
                        }
                        float uMinX = MathF.Min(a.MinX, b.MinX);
                        float uMinZ = MathF.Min(a.MinZ, b.MinZ);
                        float uMaxX = MathF.Max(a.MaxX, b.MaxX);
                        float uMaxZ = MathF.Max(a.MaxZ, b.MaxZ);
                        float areaB = (b.MaxX - b.MinX) * (b.MaxZ - b.MinZ);
                        float areaU = (uMaxX - uMinX) * (uMaxZ - uMinZ);
                        if (areaU <= 1.25f * (areaA + areaB))
                        {
                            _pendingDirtyRects[i] = new OccupancyDirtyRect(uMinX, uMinZ, uMaxX, uMaxZ);
                            _pendingDirtyRects.RemoveAt(j);
                            merged = true;
                            break;
                        }
                    }
                }
            }
            while (merged);

            var detachedBlocked = new ulong[]?[SionTileCount];
            var detachedInterior = new ulong[]?[SionTileCount];
            var detachedCityWalls = new ulong[]?[SionTileCount];
            if (!anyReset)
            {
                Array.Copy(_overlayBlocked, detachedBlocked, SionTileCount);
                Array.Copy(_overlayInterior, detachedInterior, SionTileCount);
                Array.Copy(_overlayCityWalls, detachedCityWalls, SionTileCount);
            }

            Span<bool> touchedMask = stackalloc bool[SionTileCount];
            var touchedList = new List<int>(8);
            var rectSnapshots = new AsyncOccupancyDirtyRectSnapshot[_pendingDirtyRects.Count];
            const float navPad = GroundTraversal.ObstaclePadMeters + NavField.CellSizeMeters + 4f;

            for (int i = 0; i < _pendingDirtyRects.Count; i++)
            {
                var rect = _pendingDirtyRects[i];
                int clipMinGx = Math.Clamp((int)MathF.Floor(rect.MinX + HalfExtent), 0, GridRes - 1);
                int clipMaxGx = Math.Clamp((int)MathF.Floor(rect.MaxX + HalfExtent), 0, GridRes - 1);
                int clipMinGz = Math.Clamp((int)MathF.Floor(rect.MinZ + HalfExtent), 0, GridRes - 1);
                int clipMaxGz = Math.Clamp((int)MathF.Floor(rect.MaxZ + HalfExtent), 0, GridRes - 1);

                if (clipMinGx <= clipMaxGx && clipMinGz <= clipMaxGz)
                {
                    int minTx = clipMinGx / SionTileCells;
                    int maxTx = clipMaxGx / SionTileCells;
                    int minTz = clipMinGz / SionTileCells;
                    int maxTz = clipMaxGz / SionTileCells;
                    for (int tz = minTz; tz <= maxTz; tz++)
                    {
                        for (int tx = minTx; tx <= maxTx; tx++)
                        {
                            int tileIdx = tz * SionTileGrid + tx;
                            if (!touchedMask[tileIdx])
                            {
                                touchedMask[tileIdx] = true;
                                touchedList.Add(tileIdx);
                                ulong[] srcBlk = (!anyReset ? _overlayBlocked[tileIdx] : null) ?? _pristine.BlockedTiles![tileIdx];
                                ulong[] srcInt = (!anyReset ? _overlayInterior[tileIdx] : null) ?? _pristine.InteriorTiles![tileIdx];
                                ulong[] srcWall = (!anyReset ? _overlayCityWalls[tileIdx] : null) ?? _pristine.CityWallTiles![tileIdx];
                                detachedBlocked[tileIdx] = (ulong[])srcBlk.Clone();
                                detachedInterior[tileIdx] = (ulong[])srcInt.Clone();
                                detachedCityWalls[tileIdx] = (ulong[])srcWall.Clone();
                            }
                        }
                    }
                }

                float queryMinX = -HalfExtent + clipMinGx - 1.5f;
                float queryMaxX = -HalfExtent + clipMaxGx + 2.5f;
                float queryMinZ = -HalfExtent + clipMinGz - 1.5f;
                float queryMaxZ = -HalfExtent + clipMaxGz + 2.5f;

                terrainSnapshot.CaptureTilesForRect(rect.MinX - navPad, rect.MinZ - navPad, rect.MaxX + navPad, rect.MaxZ + navPad);

                rectSnapshots[i] = new AsyncOccupancyDirtyRectSnapshot
                {
                    Rect = rect,
                    CitySnapshot = city?.CaptureRectCollisionSnapshot(queryMinX, queryMinZ, queryMaxX, queryMaxZ),
                    TreeSnapshot = trees is not null
                        ? trees.CaptureRectNonTrampleableTrunkSnapshot(queryMinX, queryMinZ, queryMaxX, queryMaxZ)
                        : SionTileTreeSnapshot.Empty,
                    FloodlightSnapshot = fl is not null
                        ? fl.CaptureRectFloodlightSnapshot(queryMinX - 4f, queryMinZ - 4f, queryMaxX + 4f, queryMaxZ + 4f)
                        : SionTileFloodlightSnapshot.Empty,
                };
            }

            ArenaBoxSpec[]? coverCopy = null;
            if (state.ArenaCoverBoxes.Count > 0)
            {
                coverCopy = new ArenaBoxSpec[state.ArenaCoverBoxes.Count];
                for (int i = 0; i < coverCopy.Length; i++)
                {
                    coverCopy[i] = state.ArenaCoverBoxes[i];
                }
            }

            return new AsyncOccupancyRefreshPayload
            {
                AnyReset = anyReset,
                TargetCitySeq = citySeq,
                TargetTreeSeq = treeSeq,
                TargetFloodlightSeq = flSeq,
                TargetCityResetSeq = cityReset,
                TargetTreeResetSeq = treeReset,
                TargetFloodlightResetSeq = flReset,
                RectSnapshots = rectSnapshots,
                TouchedTileIndices = touchedList.ToArray(),
                DetachedBlocked = detachedBlocked,
                DetachedInterior = detachedInterior,
                DetachedCityWalls = detachedCityWalls,
                CityCatalog = city?.Catalog,
                Streets = state.SionMap?.Streets,
                CoverBoxes = coverCopy,
                TerrainSnapshot = terrainSnapshot,
            };
        }

        internal void ExecuteAsyncRefreshOffThread(AsyncOccupancyRefreshPayload payload)
        {
            if (payload.RectSnapshots.Length == 0)
            {
                return;
            }

            var verts = new List<Vector3>(1024);
            var colIndices = new List<int>(2048);
            var intIndices = new List<int>(1024);
            var plinthIndices = new List<int>(512);
            var standingIds = new List<ushort>(16);
            var bfsScratch = new FloodFillScratch();
            float[] terrainCache = Array.Empty<float>();
            float[] blockMinY = Array.Empty<float>();
            float[] blockMaxY = Array.Empty<float>();
            float[] blockSampleBuf = Array.Empty<float>();

            for (int r = 0; r < payload.RectSnapshots.Length; r++)
            {
                RasteriseSionDirtyRectDetached(
                    payload,
                    payload.RectSnapshots[r],
                    verts,
                    colIndices,
                    intIndices,
                    plinthIndices,
                    standingIds,
                    bfsScratch,
                    ref terrainCache,
                    ref blockMinY,
                    ref blockMaxY,
                    ref blockSampleBuf);
            }
        }

        internal bool CommitAsyncRefresh(MatchState state, AsyncOccupancyRefreshPayload payload)
        {
            var city = state.SionCity;
            var trees = state.SionTrees;
            var fl = state.SionFloodlights;
            int curCityReset = city?.OccupancyResetSeq ?? 0;
            int curTreeReset = trees?.OccupancyResetSeq ?? 0;
            int curFlReset = fl?.OccupancyResetSeq ?? 0;
            if (curCityReset != payload.TargetCityResetSeq ||
                curTreeReset != payload.TargetTreeResetSeq ||
                curFlReset != payload.TargetFloodlightResetSeq)
            {
                return false;
            }

            if (payload.AnyReset)
            {
                Array.Clear(_overlayBlocked);
                Array.Clear(_overlayInterior);
                Array.Clear(_overlayCityWalls);
                _appliedDirtyRects.Clear();
                ResetEpoch++;
            }

            for (int i = 0; i < payload.TouchedTileIndices.Length; i++)
            {
                int tileIdx = payload.TouchedTileIndices[i];
                _overlayBlocked[tileIdx] = payload.DetachedBlocked[tileIdx];
                _overlayInterior[tileIdx] = payload.DetachedInterior[tileIdx];
                _overlayCityWalls[tileIdx] = payload.DetachedCityWalls[tileIdx];
            }

            for (int i = 0; i < payload.RectSnapshots.Length; i++)
            {
                _appliedDirtyRects.Add(payload.RectSnapshots[i].Rect);
            }

            _lastCityDirtySeq = payload.TargetCitySeq;
            _lastTreeDirtySeq = payload.TargetTreeSeq;
            _lastFloodlightDirtySeq = payload.TargetFloodlightSeq;
            _lastCityResetSeq = payload.TargetCityResetSeq;
            _lastTreeResetSeq = payload.TargetTreeResetSeq;
            _lastFloodlightResetSeq = payload.TargetFloodlightResetSeq;
            Version++;
            return true;
        }

        internal bool IsBlockedDetached(float x, float z, float padding, ulong[]?[] detachedBlocked)
        {
            if (!float.IsFinite(x) || !float.IsFinite(z) ||
                x < -HalfExtent || x >= HalfExtent || z < -HalfExtent || z >= HalfExtent)
            {
                return true;
            }

            float pad = float.IsFinite(padding) ? MathF.Max(0f, padding) : 0f;
            if (pad <= 0f)
            {
                int gx = Math.Clamp((int)MathF.Floor(x + HalfExtent), 0, GridRes - 1);
                int gz = Math.Clamp((int)MathF.Floor(z + HalfExtent), 0, GridRes - 1);
                return GetBlockedCellDetached(gx, gz, detachedBlocked);
            }

            int minGx = Math.Clamp((int)MathF.Floor(x - pad + HalfExtent), 0, GridRes - 1);
            int maxGx = Math.Clamp((int)MathF.Floor(x + pad + HalfExtent), 0, GridRes - 1);
            int minGz = Math.Clamp((int)MathF.Floor(z - pad + HalfExtent), 0, GridRes - 1);
            int maxGz = Math.Clamp((int)MathF.Floor(z + pad + HalfExtent), 0, GridRes - 1);
            float padSq = pad * pad;

            for (int gz = minGz; gz <= maxGz; gz++)
            {
                float cellMinZ = -HalfExtent + gz;
                float cellMaxZ = cellMinZ + 1f;
                float dz = z < cellMinZ ? cellMinZ - z : (z > cellMaxZ ? z - cellMaxZ : 0f);
                float dzSq = dz * dz;
                if (dzSq > padSq)
                {
                    continue;
                }
                for (int gx = minGx; gx <= maxGx; gx++)
                {
                    float cellMinX = -HalfExtent + gx;
                    float cellMaxX = cellMinX + 1f;
                    float dx = x < cellMinX ? cellMinX - x : (x > cellMaxX ? x - cellMaxX : 0f);
                    if (dx * dx + dzSq <= padSq && GetBlockedCellDetached(gx, gz, detachedBlocked))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool GetBlockedCellDetached(int gx, int gz, ulong[]?[] detachedBlocked)
        {
            if (IsTiledSion)
            {
                int tx = gx / SionTileCells;
                int tz = gz / SionTileCells;
                int tileIdx = tz * SionTileGrid + tx;
                ulong[] bits = detachedBlocked[tileIdx] ?? _pristine.BlockedTiles![tileIdx];
                int localIdx = (gz - tz * SionTileCells) * SionTileCells + (gx - tx * SionTileCells);
                return (bits[localIdx >> 6] & (1UL << (localIdx & 63))) != 0;
            }
            int idx = gz * GridRes + gx;
            return (_pristine.FlatBlocked![idx >> 6] & (1UL << (idx & 63))) != 0;
        }

        private void RasteriseSionDirtyRectDetached(
            AsyncOccupancyRefreshPayload payload,
            AsyncOccupancyDirtyRectSnapshot snap,
            List<Vector3> verts,
            List<int> colIndices,
            List<int> intIndices,
            List<int> plinthIndices,
            List<ushort> standingIds,
            FloodFillScratch bfsScratch,
            ref float[] terrainCache,
            ref float[] blockMinY,
            ref float[] blockMaxY,
            ref float[] blockSampleBuf)
        {
            var rect = snap.Rect;
            int clipMinGx = Math.Clamp((int)MathF.Floor(rect.MinX + HalfExtent), 0, GridRes - 1);
            int clipMaxGx = Math.Clamp((int)MathF.Floor(rect.MaxX + HalfExtent), 0, GridRes - 1);
            int clipMinGz = Math.Clamp((int)MathF.Floor(rect.MinZ + HalfExtent), 0, GridRes - 1);
            int clipMaxGz = Math.Clamp((int)MathF.Floor(rect.MaxZ + HalfExtent), 0, GridRes - 1);
            if (clipMinGx > clipMaxGx || clipMinGz > clipMaxGz)
            {
                return;
            }

            var overlayBlocked = payload.DetachedBlocked;
            var overlayInterior = payload.DetachedInterior;
            var overlayCityWalls = payload.DetachedCityWalls;

            int minTx = clipMinGx / SionTileCells;
            int maxTx = clipMaxGx / SionTileCells;
            int minTz = clipMinGz / SionTileCells;
            int maxTz = clipMaxGz / SionTileCells;

            for (int tz = minTz; tz <= maxTz; tz++)
            {
                int tMinGz = Math.Max(clipMinGz, tz * SionTileCells);
                int tMaxGz = Math.Min(clipMaxGz, (tz + 1) * SionTileCells - 1);
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    int tileIdx = tz * SionTileGrid + tx;
                    ulong[] blk = overlayBlocked[tileIdx]!;
                    ulong[] intr = overlayInterior[tileIdx]!;
                    ulong[] cwall = overlayCityWalls[tileIdx]!;

                    int tMinGx = Math.Max(clipMinGx, tx * SionTileCells);
                    int tMaxGx = Math.Min(clipMaxGx, (tx + 1) * SionTileCells - 1);
                    int baseGx = tx * SionTileCells;
                    int baseGz = tz * SionTileCells;

                    for (int gz = tMinGz; gz <= tMaxGz; gz++)
                    {
                        int rowOff = (gz - baseGz) * SionTileCells;
                        for (int gx = tMinGx; gx <= tMaxGx; gx++)
                        {
                            int localIdx = rowOff + (gx - baseGx);
                            int word = localIdx >> 6;
                            ulong invBit = ~(1UL << (localIdx & 63));
                            blk[word] &= invBit;
                            intr[word] &= invBit;
                            cwall[word] &= invBit;
                        }
                    }
                }
            }

            var terrainSnap = payload.TerrainSnapshot;
            var terrain = terrainSnap.BaseTerrain;
            var catalog = payload.CityCatalog;
            var streets = payload.Streets;
            var citySnap = snap.CitySnapshot;

            int blockBaseBx = clipMinGx >> 2;
            int blockBaseBz = clipMinGz >> 2;
            int blockW = (clipMaxGx >> 2) - blockBaseBx + 1;
            int blockH = (clipMaxGz >> 2) - blockBaseBz + 1;
            int cacheBaseGx = blockBaseBx << 2;
            int cacheBaseGz = blockBaseBz << 2;
            int cacheW = (blockW << 2) + 1;
            int cacheH = (blockH << 2) + 1;
            int blockCount = blockW * blockH;
            int sampleCount = (blockW + 1) * (blockH + 1);
            int cacheSize = cacheW * cacheH;
            if (blockMinY.Length < blockCount)
            {
                blockMinY = new float[blockCount];
                blockMaxY = new float[blockCount];
            }
            if (blockSampleBuf.Length < sampleCount)
            {
                blockSampleBuf = new float[sampleCount];
            }
            if (terrainCache.Length < cacheSize)
            {
                terrainCache = new float[cacheSize];
            }
            Array.Fill(terrainCache, float.NaN, 0, cacheSize);

            ComputeBlock4TerrainMinMax(
                terrain, terrainCache, cacheBaseGx, cacheBaseGz, cacheW, HalfExtent, GridRes,
                blockBaseBx, blockBaseBz, blockW, blockH, blockMinY, blockMaxY, blockSampleBuf,
                out float globalMinY, out float globalMaxY, terrainSnap);

            float queryMinX = -HalfExtent + clipMinGx - 1.5f;
            float queryMaxX = -HalfExtent + clipMaxGx + 2.5f;
            float queryMinZ = -HalfExtent + clipMinGz - 1.5f;
            float queryMaxZ = -HalfExtent + clipMaxGz + 2.5f;

            if (citySnap is not null && catalog is not null && citySnap.BuildingIds.Length > 0)
            {
                standingIds.Clear();
                var bIds = citySnap.BuildingIds;
                for (int bi = 0; bi < bIds.Length; bi++)
                {
                    ushort bId = bIds[bi];
                    ulong collapsed = citySnap.GetCollapsedMask(bId);
                    var bm = catalog.Buildings[bId];
                    ulong allMask = bm.ZoneCount == 64 ? ulong.MaxValue : ((1UL << bm.ZoneCount) - 1UL);
                    if ((collapsed & allMask) == allMask)
                    {
                        continue;
                    }
                    standingIds.Add(bId);
                }

                if (standingIds.Count > 0)
                {
                    verts.Clear();
                    colIndices.Clear();
                    intIndices.Clear();
                    plinthIndices.Clear();

                    float clipColMinY = globalMinY + GroundBandMinOffsetM;
                    float clipColMaxY = globalMaxY + GroundBandMaxOffsetM;
                    float clipIntMinY = globalMinY + InteriorMinOffsetM;
                    float allAboveOffset = MathF.Max(InteriorMinOffsetM, GroundBandMaxOffsetM) + 0.05f;
                    for (int bi = 0; bi < standingIds.Count; bi++)
                    {
                        ushort standId = standingIds[bi];
                        var standBm = catalog.Buildings[standId];
                        int bGx0 = Math.Clamp((int)MathF.Floor(standBm.BoundsMin.X - CellHitRadiusM + HalfExtent), clipMinGx, clipMaxGx);
                        int bGx1 = Math.Clamp((int)MathF.Floor(standBm.BoundsMax.X + CellHitRadiusM + HalfExtent), clipMinGx, clipMaxGx);
                        int bGz0 = Math.Clamp((int)MathF.Floor(standBm.BoundsMin.Z - CellHitRadiusM + HalfExtent), clipMinGz, clipMaxGz);
                        int bGz1 = Math.Clamp((int)MathF.Floor(standBm.BoundsMax.Z + CellHitRadiusM + HalfExtent), clipMinGz, clipMaxGz);
                        float bldgMaxY = globalMaxY;
                        if (bGx0 <= bGx1 && bGz0 <= bGz1)
                        {
                            int bx0 = Math.Clamp((bGx0 >> 2) - blockBaseBx, 0, blockW - 1);
                            int bx1 = Math.Clamp((bGx1 >> 2) - blockBaseBx, 0, blockW - 1);
                            int bz0 = Math.Clamp((bGz0 >> 2) - blockBaseBz, 0, blockH - 1);
                            int bz1 = Math.Clamp((bGz1 >> 2) - blockBaseBz, 0, blockH - 1);
                            float localMax = float.NegativeInfinity;
                            for (int bz = bz0; bz <= bz1; bz++)
                            {
                                int row = bz * blockW;
                                for (int bx = bx0; bx <= bx1; bx++)
                                {
                                    float v = blockMaxY[row + bx];
                                    if (v > localMax) localMax = v;
                                }
                            }
                            if (float.IsFinite(localMax))
                            {
                                bldgMaxY = localMax;
                            }
                        }
                        catalog.AppendBuildingCollisionAndInteriorMeshes(
                            standId,
                            citySnap,
                            verts,
                            colIndices,
                            intIndices,
                            outPlinthIndices: plinthIndices,
                            clipMinX: queryMinX,
                            clipMaxX: queryMaxX,
                            clipMinZ: queryMinZ,
                            clipMaxZ: queryMaxZ,
                            clipColMinY: clipColMinY,
                            clipColMaxY: clipColMaxY,
                            clipIntMinY: clipIntMinY,
                            clipAllAboveIntY: bldgMaxY + allAboveOffset);
                    }

                    if (colIndices.Count > 0)
                    {
                        RasteriseGroundBandTrianglesTiled(
                            verts, colIndices, terrain, terrainCache,
                            cacheBaseGx, cacheBaseGz, cacheW, HalfExtent,
                            overlayBlocked, overlayCityWalls,
                            blockMinY, blockMaxY, blockBaseBx, blockBaseBz, blockW, blockH,
                            clipMinGx, clipMaxGx, clipMinGz, clipMaxGz, globalMinY, globalMaxY, terrainSnap);
                    }
                    if (intIndices.Count > 0)
                    {
                        RasteriseBuildingInteriorTrianglesTiled(
                            verts, intIndices, terrain, terrainCache,
                            cacheBaseGx, cacheBaseGz, cacheW, HalfExtent,
                            overlayBlocked, overlayInterior, overlayCityWalls,
                            blockMinY, blockMaxY, blockBaseBx, blockBaseBz, blockW, blockH,
                            InteriorMinOffsetM,
                            clipMinGx, clipMaxGx, clipMinGz, clipMaxGz, globalMinY, terrainSnap);
                    }
                    if (plinthIndices.Count > 0)
                    {
                        RasteriseBuildingInteriorTrianglesTiled(
                            verts, plinthIndices, terrain, terrainCache,
                            cacheBaseGx, cacheBaseGz, cacheW, HalfExtent,
                            overlayBlocked, overlayInterior, overlayCityWalls,
                            blockMinY, blockMaxY, blockBaseBx, blockBaseBz, blockW, blockH,
                            GroundBandMinOffsetM,
                            clipMinGx, clipMaxGx, clipMinGz, clipMaxGz, globalMinY, terrainSnap);
                    }

                    for (int bi = 0; bi < standingIds.Count; bi++)
                    {
                        ushort bId = standingIds[bi];
                        if (IsAllOverpassOrElevated(catalog, bId, citySnap.GetCollapsedMask(bId)))
                        {
                            continue;
                        }
                        var bm = catalog.Buildings[bId];
                        RunBuildingEnclosedCavityFloodFillTiled(
                            in bm, HalfExtent, GridRes,
                            overlayCityWalls, _pristine.CityWallTiles,
                            overlayBlocked, overlayInterior, bfsScratch,
                            clipMinGx, clipMaxGx, clipMinGz, clipMaxGz);
                    }
                }
            }

            if (streets is not null)
            {
                int qMinTx = Math.Clamp((int)MathF.Floor((queryMinX - 4f + HalfExtent) / SionCityCatalog.TileSizeMeters), 0, SionTileGrid - 1);
                int qMaxTx = Math.Clamp((int)MathF.Floor((queryMaxX + 4f + HalfExtent) / SionCityCatalog.TileSizeMeters), 0, SionTileGrid - 1);
                int qMinTz = Math.Clamp((int)MathF.Floor((queryMinZ - 4f + HalfExtent) / SionCityCatalog.TileSizeMeters), 0, SionTileGrid - 1);
                int qMaxTz = Math.Clamp((int)MathF.Floor((queryMaxZ + 4f + HalfExtent) / SionCityCatalog.TileSizeMeters), 0, SionTileGrid - 1);
                for (int ntz = qMinTz; ntz <= qMaxTz; ntz++)
                {
                    for (int ntx = qMinTx; ntx <= qMaxTx; ntx++)
                    {
                        if (streets.BuildTileCollisionMesh(ntx, ntz, verts, colIndices))
                        {
                            RasteriseStreetGroundBandTrianglesTiled(
                                verts, colIndices, terrain, terrainCache,
                                cacheBaseGx, cacheBaseGz, cacheW, HalfExtent,
                                overlayBlocked, blockMinY, blockMaxY,
                                blockBaseBx, blockBaseBz, blockW, blockH,
                                clipMinGx, clipMaxGx, clipMinGz, clipMaxGz, globalMinY, globalMaxY, terrainSnap);
                        }
                    }
                }
            }

            if (!snap.FloodlightSnapshot.IsEmpty &&
                SionFloodlightDestructionState.BuildTileCollisionMesh(in snap.FloodlightSnapshot, verts, colIndices))
            {
                RasteriseGroundBandTrianglesTiled(
                    verts, colIndices, terrain, terrainCache,
                    cacheBaseGx, cacheBaseGz, cacheW, HalfExtent,
                    overlayBlocked, secondTiles: null,
                    blockMinY, blockMaxY, blockBaseBx, blockBaseBz, blockW, blockH,
                    clipMinGx, clipMaxGx, clipMinGz, clipMaxGz, globalMinY, globalMaxY, terrainSnap);
            }

            if (!snap.TreeSnapshot.IsEmpty &&
                SionTreeDestructionState.BuildTileTrunkCollisionMesh(in snap.TreeSnapshot, verts, colIndices))
            {
                RasteriseGroundBandTrianglesTiled(
                    verts, colIndices, terrain, terrainCache,
                    cacheBaseGx, cacheBaseGz, cacheW, HalfExtent,
                    overlayBlocked, secondTiles: null,
                    blockMinY, blockMaxY, blockBaseBx, blockBaseBz, blockW, blockH,
                    clipMinGx, clipMaxGx, clipMinGz, clipMaxGz, globalMinY, globalMaxY, terrainSnap);
            }

            if (payload.CoverBoxes is { Length: > 0 } coverBoxes)
            {
                RasteriseCoverBoxesTiled(
                    coverBoxes, HalfExtent, GridRes, overlayBlocked,
                    clipMinGx, clipMaxGx, clipMinGz, clipMaxGz);
            }
        }

        private bool GetBlockedCell(int gx, int gz)
        {
            if (IsTiledSion)
            {
                int tx = gx / SionTileCells;
                int tz = gz / SionTileCells;
                int tileIdx = tz * SionTileGrid + tx;
                ulong[] bits = _overlayBlocked[tileIdx] ?? _pristine.BlockedTiles![tileIdx];
                int localIdx = (gz - tz * SionTileCells) * SionTileCells + (gx - tx * SionTileCells);
                return (bits[localIdx >> 6] & (1UL << (localIdx & 63))) != 0;
            }
            else
            {
                int idx = gz * GridRes + gx;
                return (_pristine.FlatBlocked![idx >> 6] & (1UL << (idx & 63))) != 0;
            }
        }

        private bool GetInteriorCell(int gx, int gz)
        {
            if (IsTiledSion)
            {
                int tx = gx / SionTileCells;
                int tz = gz / SionTileCells;
                int tileIdx = tz * SionTileGrid + tx;
                ulong[] bits = _overlayInterior[tileIdx] ?? _pristine.InteriorTiles![tileIdx];
                int localIdx = (gz - tz * SionTileCells) * SionTileCells + (gx - tx * SionTileCells);
                return (bits[localIdx >> 6] & (1UL << (localIdx & 63))) != 0;
            }
            else
            {
                int idx = gz * GridRes + gx;
                return (_pristine.FlatInterior![idx >> 6] & (1UL << (idx & 63))) != 0;
            }
        }

        private static PristineRaster BuildPristineRaster(string fingerprint, MatchState state, bool parallel = true) =>
            BuildPristineRasterCore(
                fingerprint,
                state.Terrain,
                state.SionCity?.Catalog,
                state.SionMap?.Streets,
                state.SionTrees,
                state.SionFloodlights,
                state.ArenaCoverBoxes,
                parallel);

        private sealed class WorkerRasterScratch
        {
            public readonly ulong[][] Blocked = new ulong[SionTileCount][];
            public readonly ulong[][] Interior = new ulong[SionTileCount][];
            public readonly ulong[][] CityWall = new ulong[SionTileCount][];
            public readonly List<Vector3> ColVerts = new(8192);
            public readonly List<int> ColIndices = new(16384);
            public readonly List<int> IntIndices = new(16384);
            public readonly List<int> PlinthIndices = new(4096);
            public long MeshTicks;
            public long CityBandTicks;
            public long InteriorTicks;
            public long StreetTicks;
            public long TreeTicks;
            public long FlTicks;

            public WorkerRasterScratch()
            {
                for (int t = 0; t < SionTileCount; t++)
                {
                    Blocked[t] = new ulong[SionTileUlongCount];
                    Interior[t] = new ulong[SionTileUlongCount];
                    CityWall[t] = new ulong[SionTileUlongCount];
                }
            }
        }

        private static PristineRaster BuildPristineRasterCore(
            string fingerprint,
            TerrainField terrain,
            SionCityCatalog? catalog,
            SionStreetCatalog? streets,
            SionTreeDestructionState? trees,
            SionFloodlightDestructionState? floodlights,
            IReadOnlyList<ArenaBoxSpec>? coverBoxes,
            bool parallel)
        {
            long t0 = Stopwatch.GetTimestamp();
            float half = terrain.MapHalfExtent;
            int gridRes = (int)MathF.Ceiling(half * 2f);
            bool isTiledSion = catalog is not null &&
                               gridRes == SionTileGrid * SionTileCells;

            if (!isTiledSion)
            {
                int bitCount = gridRes * gridRes;
                int ulongCount = (bitCount + 63) >> 6;
                var flatBlocked = new ulong[ulongCount];
                var flatInterior = new ulong[ulongCount];
                if (coverBoxes is not null)
                {
                    RasteriseCoverBoxesFlat(coverBoxes, half, gridRes, flatBlocked);
                }
                double ms = (Stopwatch.GetTimestamp() - t0) * (1000.0 / Stopwatch.Frequency);
                return new PristineRaster(fingerprint, half, gridRes, false, null, null, null, flatBlocked, flatInterior, ms);
            }

            var blockedTiles = new ulong[SionTileCount][];
            var interiorTiles = new ulong[SionTileCount][];
            var cityWallTiles = new ulong[SionTileCount][];
            for (int t = 0; t < SionTileCount; t++)
            {
                blockedTiles[t] = new ulong[SionTileUlongCount];
                interiorTiles[t] = new ulong[SionTileUlongCount];
                cityWallTiles[t] = new ulong[SionTileUlongCount];
            }

            int blockGrid = gridRes >> 2; // 768 for 3072
            var terrainCache = new float[gridRes * gridRes];
            Array.Fill(terrainCache, float.NaN);
            var blockMinY = new float[blockGrid * blockGrid];
            var blockMaxY = new float[blockGrid * blockGrid];
            var sampleBuf = new float[(blockGrid + 1) * (blockGrid + 1)];
            ComputeBlock4TerrainMinMax(
                terrain, terrainCache, 0, 0, gridRes, half, gridRes,
                0, 0, blockGrid, blockGrid, blockMinY, blockMaxY, sampleBuf,
                out _, out _);
            double minMaxMs = (Stopwatch.GetTimestamp() - t0) * (1000.0 / Stopwatch.Frequency);

            long meshTicks = 0, cityBandTicks = 0, interiorTicks = 0, streetTicks = 0, treeTicks = 0, flTicks = 0;

            void RasterizeSingleTile(
                int tileIndex,
                ulong[][] dstBlocked,
                ulong[][] dstInterior,
                ulong[][] dstCityWall,
                List<Vector3> colVerts,
                List<int> colIndices,
                List<int> intIndices,
                List<int> plinthIndices,
                ref long mTicks,
                ref long cbTicks,
                ref long iTicks,
                ref long sTicks,
                ref long trTicks,
                ref long fTicks)
            {
                int tx = tileIndex % SionTileGrid;
                int tz = tileIndex / SionTileGrid;
                long ts0 = Stopwatch.GetTimestamp();
                catalog!.BuildTileCollisionAndInteriorMeshes(tx, tz, null, colVerts, colIndices, intIndices, destructionState: null, outPlinthIndices: plinthIndices);
                long ts1 = Stopwatch.GetTimestamp();
                mTicks += ts1 - ts0;

                RasteriseGroundBandTrianglesTiled(
                    colVerts, colIndices, terrain, terrainCache, 0, 0, gridRes, half,
                    dstBlocked, dstCityWall,
                    blockMinY, blockMaxY, 0, 0, blockGrid, blockGrid,
                    clipMinGx: 0, clipMaxGx: gridRes - 1, clipMinGz: 0, clipMaxGz: gridRes - 1);
                long ts2 = Stopwatch.GetTimestamp();
                cbTicks += ts2 - ts1;

                RasteriseBuildingInteriorTrianglesTiled(
                    colVerts, intIndices, terrain, terrainCache, 0, 0, gridRes, half,
                    dstBlocked, dstInterior, dstCityWall, blockMinY, blockMaxY, 0, 0, blockGrid, blockGrid,
                    InteriorMinOffsetM,
                    clipMinGx: 0, clipMaxGx: gridRes - 1, clipMinGz: 0, clipMaxGz: gridRes - 1);
                if (plinthIndices.Count > 0)
                {
                    RasteriseBuildingInteriorTrianglesTiled(
                        colVerts, plinthIndices, terrain, terrainCache, 0, 0, gridRes, half,
                        dstBlocked, dstInterior, dstCityWall, blockMinY, blockMaxY, 0, 0, blockGrid, blockGrid,
                        GroundBandMinOffsetM,
                        clipMinGx: 0, clipMaxGx: gridRes - 1, clipMinGz: 0, clipMaxGz: gridRes - 1);
                }
                long ts3 = Stopwatch.GetTimestamp();
                iTicks += ts3 - ts2;

                if (streets is not null && streets.BuildTileCollisionMesh(tx, tz, colVerts, colIndices))
                {
                    RasteriseStreetGroundBandTrianglesTiled(
                        colVerts, colIndices, terrain, terrainCache, 0, 0, gridRes, half,
                        dstBlocked, blockMinY, blockMaxY, 0, 0, blockGrid, blockGrid,
                        clipMinGx: 0, clipMaxGx: gridRes - 1, clipMinGz: 0, clipMaxGz: gridRes - 1);
                }
                long ts4 = Stopwatch.GetTimestamp();
                sTicks += ts4 - ts3;

                if (trees is not null && trees.BuildTileNonTrampleableTrunkCollisionMesh(tx, tz, colVerts, colIndices))
                {
                    RasteriseGroundBandTrianglesTiled(
                        colVerts, colIndices, terrain, terrainCache, 0, 0, gridRes, half,
                        dstBlocked, secondTiles: null,
                        blockMinY, blockMaxY, 0, 0, blockGrid, blockGrid,
                        clipMinGx: 0, clipMaxGx: gridRes - 1, clipMinGz: 0, clipMaxGz: gridRes - 1);
                }
                long ts5 = Stopwatch.GetTimestamp();
                trTicks += ts5 - ts4;

                if (floodlights is not null && floodlights.BuildTileCollisionMesh(tx, tz, colVerts, colIndices))
                {
                    RasteriseGroundBandTrianglesTiled(
                        colVerts, colIndices, terrain, terrainCache, 0, 0, gridRes, half,
                        dstBlocked, secondTiles: null,
                        blockMinY, blockMaxY, 0, 0, blockGrid, blockGrid,
                        clipMinGx: 0, clipMaxGx: gridRes - 1, clipMinGz: 0, clipMaxGz: gridRes - 1);
                }
                fTicks += Stopwatch.GetTimestamp() - ts5;
            }

            if (parallel)
            {
                object mergeLock = new();
                var opts = new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8)
                };
                Parallel.For(
                    0,
                    SionTileCount,
                    opts,
                    static () => new WorkerRasterScratch(),
                    (tileIndex, _, worker) =>
                    {
                        RasterizeSingleTile(
                            tileIndex,
                            worker.Blocked,
                            worker.Interior,
                            worker.CityWall,
                            worker.ColVerts,
                            worker.ColIndices,
                            worker.IntIndices,
                            worker.PlinthIndices,
                            ref worker.MeshTicks,
                            ref worker.CityBandTicks,
                            ref worker.InteriorTicks,
                            ref worker.StreetTicks,
                            ref worker.TreeTicks,
                            ref worker.FlTicks);
                        return worker;
                    },
                    worker =>
                    {
                        lock (mergeLock)
                        {
                            for (int t = 0; t < SionTileCount; t++)
                            {
                                ulong[] sBlk = worker.Blocked[t];
                                ulong[] sInt = worker.Interior[t];
                                ulong[] sWal = worker.CityWall[t];
                                ulong[] dBlk = blockedTiles[t];
                                ulong[] dInt = interiorTiles[t];
                                ulong[] dWal = cityWallTiles[t];
                                for (int w = 0; w < SionTileUlongCount; w++)
                                {
                                    if (sBlk[w] != 0UL) dBlk[w] |= sBlk[w];
                                    if (sInt[w] != 0UL) dInt[w] |= sInt[w];
                                    if (sWal[w] != 0UL) dWal[w] |= sWal[w];
                                }
                            }
                            meshTicks += worker.MeshTicks;
                            cityBandTicks += worker.CityBandTicks;
                            interiorTicks += worker.InteriorTicks;
                            streetTicks += worker.StreetTicks;
                            treeTicks += worker.TreeTicks;
                            flTicks += worker.FlTicks;
                        }
                    });
            }
            else
            {
                var colVerts = new List<Vector3>(8192);
                var colIndices = new List<int>(16384);
                var intIndices = new List<int>(16384);
                var plinthIndices = new List<int>(4096);
                for (int t = 0; t < SionTileCount; t++)
                {
                    RasterizeSingleTile(
                        t,
                        blockedTiles,
                        interiorTiles,
                        cityWallTiles,
                        colVerts,
                        colIndices,
                        intIndices,
                        plinthIndices,
                        ref meshTicks,
                        ref cityBandTicks,
                        ref interiorTicks,
                        ref streetTicks,
                        ref treeTicks,
                        ref flTicks);
                }
            }

            // Pass 2: per-building 2D enclosed-cavity flood fill on the 1 m city-wall mask
            // within each building's AABB (+1 cell border).
            long bfs0 = Stopwatch.GetTimestamp();
            var bfsScratch = new FloodFillScratch();
            var buildings = catalog!.Buildings;
            for (int bId = 0; bId < buildings.Count; bId++)
            {
                var bm = buildings[bId];
                if (IsAllOverpassOrElevated(catalog, (ushort)bId, collapsedMask: 0UL))
                {
                    continue;
                }
                RunBuildingEnclosedCavityFloodFillTiled(
                    in bm, half, gridRes,
                    cityWallTiles, fallbackCityWallTiles: null, blockedTiles, interiorTiles,
                    bfsScratch,
                    clipMinGx: 0, clipMaxGx: gridRes - 1, clipMinGz: 0, clipMaxGz: gridRes - 1);
            }
            double bfsMs = (Stopwatch.GetTimestamp() - bfs0) * (1000.0 / Stopwatch.Frequency);

            // Cover boxes (usually empty on Sion, kept for parity if ever populated)
            if (coverBoxes is not null && coverBoxes.Count > 0)
            {
                RasteriseCoverBoxesTiled(coverBoxes, half, gridRes, blockedTiles, 0, gridRes - 1, 0, gridRes - 1);
            }

            double tickToMs = 1000.0 / Stopwatch.Frequency;
            double buildMs = (Stopwatch.GetTimestamp() - t0) * tickToMs;
            string breakdown =
                $"minMax={minMaxMs:F0}ms mesh={meshTicks * tickToMs:F0}ms cityBand={cityBandTicks * tickToMs:F0}ms " +
                $"interior={interiorTicks * tickToMs:F0}ms street={streetTicks * tickToMs:F0}ms " +
                $"tree={treeTicks * tickToMs:F0}ms fl={flTicks * tickToMs:F0}ms bfs={bfsMs:F0}ms";
            return new PristineRaster(fingerprint, half, gridRes, true, blockedTiles, interiorTiles, cityWallTiles, null, null, buildMs, breakdown);
        }

        private static byte[] ComputeSionDiskCacheKeySha256(
            string assetFingerprint,
            float halfExtent,
            int gridRes,
            SionFloodlightDestructionState? floodlights)
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> buf = stackalloc byte[32];
            BinaryPrimitives.WriteInt32LittleEndian(buf[..4], DiskCacheFormatVersion);
            BinaryPrimitives.WriteSingleLittleEndian(buf[4..8], halfExtent);
            BinaryPrimitives.WriteInt32LittleEndian(buf[8..12], gridRes);
            sha.AppendData(buf[..12]);

            byte[] fpBytes = System.Text.Encoding.UTF8.GetBytes(assetFingerprint);
            BinaryPrimitives.WriteInt32LittleEndian(buf[..4], fpBytes.Length);
            sha.AppendData(buf[..4]);
            sha.AppendData(fpBytes);

            if (floodlights is not null)
            {
                var towers = floodlights.Catalog.AsSpan();
                BinaryPrimitives.WriteInt32LittleEndian(buf[..4], towers.Length);
                sha.AppendData(buf[..4]);
                for (int i = 0; i < towers.Length; i++)
                {
                    ref readonly var t = ref towers[i];
                    BinaryPrimitives.WriteUInt16LittleEndian(buf[..2], t.TowerId);
                    BinaryPrimitives.WriteSingleLittleEndian(buf[2..6], t.X);
                    BinaryPrimitives.WriteSingleLittleEndian(buf[6..10], t.GroundY);
                    BinaryPrimitives.WriteSingleLittleEndian(buf[10..14], t.Z);
                    BinaryPrimitives.WriteSingleLittleEndian(buf[14..18], t.HeightM);
                    BinaryPrimitives.WriteSingleLittleEndian(buf[18..22], t.HingeY);
                    sha.AppendData(buf[..22]);
                }
            }
            else
            {
                BinaryPrimitives.WriteInt32LittleEndian(buf[..4], -1);
                sha.AppendData(buf[..4]);
            }

            return sha.GetHashAndReset();
        }

        internal static string ResolveDiskCacheFilePath(byte[] keyHash, string? dirOverride)
        {
            string dir = !string.IsNullOrWhiteSpace(dirOverride)
                ? dirOverride
                : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "RustToDust",
                    "occupancy-cache");
            string hex = Convert.ToHexString(keyHash).ToLowerInvariant()[..16];
            return Path.Combine(dir, $"sion_{hex}_v{DiskCacheFormatVersion}.occ");
        }

        private static bool TryLoadSionDiskCache(
            string cachePath,
            string fingerprint,
            float expectedHalf,
            int expectedGridRes,
            byte[] expectedKeyHash,
            out PristineRaster? raster)
        {
            raster = null;
            if (!File.Exists(cachePath))
            {
                return false;
            }

            long t0 = Stopwatch.GetTimestamp();
            try
            {
                byte[] fileBytes = File.ReadAllBytes(cachePath);
                if (fileBytes.Length <= DiskCacheHeaderBytes)
                {
                    TryDeleteCorruptCacheFile(cachePath);
                    return false;
                }

                ReadOnlySpan<byte> hdr = fileBytes.AsSpan(0, DiskCacheHeaderBytes);
                uint magic = BinaryPrimitives.ReadUInt32LittleEndian(hdr[0..4]);
                int ver = BinaryPrimitives.ReadInt32LittleEndian(hdr[4..8]);
                float half = BinaryPrimitives.ReadSingleLittleEndian(hdr[8..12]);
                int gridRes = BinaryPrimitives.ReadInt32LittleEndian(hdr[12..16]);
                ReadOnlySpan<byte> fileKeyHash = hdr.Slice(16, 32);
                ReadOnlySpan<byte> expectedPayloadSha = hdr.Slice(48, 32);
                int uncompressedLen = BinaryPrimitives.ReadInt32LittleEndian(hdr[80..84]);

                if (magic != DiskCacheMagic ||
                    ver != DiskCacheFormatVersion ||
                    half != expectedHalf ||
                    gridRes != expectedGridRes ||
                    uncompressedLen != SionDiskCachePayloadBytes ||
                    !CryptographicOperations.FixedTimeEquals(fileKeyHash, expectedKeyHash))
                {
                    TryDeleteCorruptCacheFile(cachePath);
                    return false;
                }

                byte[] payload = new byte[SionDiskCachePayloadBytes];
                using (var ms = new MemoryStream(fileBytes, DiskCacheHeaderBytes, fileBytes.Length - DiskCacheHeaderBytes, writable: false))
                using (var zlib = new ZLibStream(ms, CompressionMode.Decompress))
                {
                    int readTotal = 0;
                    while (readTotal < payload.Length)
                    {
                        int n = zlib.Read(payload, readTotal, payload.Length - readTotal);
                        if (n <= 0)
                        {
                            break;
                        }
                        readTotal += n;
                    }
                    if (readTotal != payload.Length)
                    {
                        TryDeleteCorruptCacheFile(cachePath);
                        return false;
                    }
                }

                Span<byte> actualPayloadSha = stackalloc byte[32];
                SHA256.HashData(payload, actualPayloadSha);
                if (!CryptographicOperations.FixedTimeEquals(actualPayloadSha, expectedPayloadSha))
                {
                    TryDeleteCorruptCacheFile(cachePath);
                    return false;
                }

                var blockedTiles = new ulong[SionTileCount][];
                var interiorTiles = new ulong[SionTileCount][];
                var cityWallTiles = new ulong[SionTileCount][];
                int tileBytes = SionTileUlongCount * sizeof(ulong);
                int offset = 0;
                for (int t = 0; t < SionTileCount; t++)
                {
                    blockedTiles[t] = new ulong[SionTileUlongCount];
                    Buffer.BlockCopy(payload, offset, blockedTiles[t], 0, tileBytes);
                    offset += tileBytes;
                }
                for (int t = 0; t < SionTileCount; t++)
                {
                    interiorTiles[t] = new ulong[SionTileUlongCount];
                    Buffer.BlockCopy(payload, offset, interiorTiles[t], 0, tileBytes);
                    offset += tileBytes;
                }
                for (int t = 0; t < SionTileCount; t++)
                {
                    cityWallTiles[t] = new ulong[SionTileUlongCount];
                    Buffer.BlockCopy(payload, offset, cityWallTiles[t], 0, tileBytes);
                    offset += tileBytes;
                }

                double loadMs = (Stopwatch.GetTimestamp() - t0) * (1000.0 / Stopwatch.Frequency);
                raster = new PristineRaster(
                    fingerprint,
                    expectedHalf,
                    expectedGridRes,
                    true,
                    blockedTiles,
                    interiorTiles,
                    cityWallTiles,
                    null,
                    null,
                    loadMs,
                    $"diskCacheHit={loadMs:F1}ms");
                return true;
            }
            catch
            {
                TryDeleteCorruptCacheFile(cachePath);
                return false;
            }
        }

        private static void TrySaveSionDiskCache(string cachePath, byte[] keyHash, PristineRaster raster)
        {
            if (!raster.IsTiledSion ||
                raster.BlockedTiles is null ||
                raster.InteriorTiles is null ||
                raster.CityWallTiles is null)
            {
                return;
            }

            string? dir = Path.GetDirectoryName(cachePath);
            if (string.IsNullOrEmpty(dir))
            {
                return;
            }

            string tmpPath = Path.Combine(dir, $".tmp_{Guid.NewGuid():N}.occ");
            try
            {
                Directory.CreateDirectory(dir);
                byte[] payload = new byte[SionDiskCachePayloadBytes];
                int tileBytes = SionTileUlongCount * sizeof(ulong);
                int offset = 0;
                for (int t = 0; t < SionTileCount; t++)
                {
                    Buffer.BlockCopy(raster.BlockedTiles[t], 0, payload, offset, tileBytes);
                    offset += tileBytes;
                }
                for (int t = 0; t < SionTileCount; t++)
                {
                    Buffer.BlockCopy(raster.InteriorTiles[t], 0, payload, offset, tileBytes);
                    offset += tileBytes;
                }
                for (int t = 0; t < SionTileCount; t++)
                {
                    Buffer.BlockCopy(raster.CityWallTiles[t], 0, payload, offset, tileBytes);
                    offset += tileBytes;
                }

                Span<byte> payloadSha = stackalloc byte[32];
                SHA256.HashData(payload, payloadSha);

                byte[] header = new byte[DiskCacheHeaderBytes];
                BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), DiskCacheMagic);
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), DiskCacheFormatVersion);
                BinaryPrimitives.WriteSingleLittleEndian(header.AsSpan(8, 4), raster.HalfExtent);
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12, 4), raster.GridRes);
                keyHash.CopyTo(header.AsSpan(16, 32));
                payloadSha.CopyTo(header.AsSpan(48, 32));
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(80, 4), SionDiskCachePayloadBytes);

                using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(header, 0, header.Length);
                    using (var zlib = new ZLibStream(fs, CompressionLevel.Fastest, leaveOpen: true))
                    {
                        zlib.Write(payload, 0, payload.Length);
                    }
                    fs.Flush();
                }

                File.Move(tmpPath, cachePath, overwrite: true);
            }
            catch
            {
                TryDeleteCorruptCacheFile(tmpPath);
            }
        }

        private static void TryDeleteCorruptCacheFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }

        private void EnsureLocalBlock4Scratch(int blockCount, int sampleCount, int cacheSize)
        {
            if (_localBlockMinY.Length < blockCount)
            {
                _localBlockMinY = new float[blockCount];
                _localBlockMaxY = new float[blockCount];
            }
            if (_localBlockSampleBuf.Length < sampleCount)
            {
                _localBlockSampleBuf = new float[sampleCount];
            }
            if (_localTerrainCache.Length < cacheSize)
            {
                _localTerrainCache = new float[cacheSize];
            }
            Array.Fill(_localTerrainCache, float.NaN, 0, cacheSize);
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void RasteriseSionDirtyRect(MatchState state, in OccupancyDirtyRect rect)
        {
            int clipMinGx = Math.Clamp((int)MathF.Floor(rect.MinX + HalfExtent), 0, GridRes - 1);
            int clipMaxGx = Math.Clamp((int)MathF.Floor(rect.MaxX + HalfExtent), 0, GridRes - 1);
            int clipMinGz = Math.Clamp((int)MathF.Floor(rect.MinZ + HalfExtent), 0, GridRes - 1);
            int clipMaxGz = Math.Clamp((int)MathF.Floor(rect.MaxZ + HalfExtent), 0, GridRes - 1);
            if (clipMinGx > clipMaxGx || clipMinGz > clipMaxGz)
            {
                return;
            }

            int minTx = clipMinGx / SionTileCells;
            int maxTx = clipMaxGx / SionTileCells;
            int minTz = clipMinGz / SionTileCells;
            int maxTz = clipMaxGz / SionTileCells;

            for (int tz = minTz; tz <= maxTz; tz++)
            {
                int tMinGz = Math.Max(clipMinGz, tz * SionTileCells);
                int tMaxGz = Math.Min(clipMaxGz, (tz + 1) * SionTileCells - 1);
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    int tileIdx = tz * SionTileGrid + tx;
                    ulong[] blk = _overlayBlocked[tileIdx] ??= (ulong[])_pristine.BlockedTiles![tileIdx].Clone();
                    ulong[] intr = _overlayInterior[tileIdx] ??= (ulong[])_pristine.InteriorTiles![tileIdx].Clone();
                    ulong[] cwall = _overlayCityWalls[tileIdx] ??= (ulong[])_pristine.CityWallTiles![tileIdx].Clone();

                    int tMinGx = Math.Max(clipMinGx, tx * SionTileCells);
                    int tMaxGx = Math.Min(clipMaxGx, (tx + 1) * SionTileCells - 1);
                    int baseGx = tx * SionTileCells;
                    int baseGz = tz * SionTileCells;

                    for (int gz = tMinGz; gz <= tMaxGz; gz++)
                    {
                        int rowOff = (gz - baseGz) * SionTileCells;
                        for (int gx = tMinGx; gx <= tMaxGx; gx++)
                        {
                            int localIdx = rowOff + (gx - baseGx);
                            int word = localIdx >> 6;
                            ulong invBit = ~(1UL << (localIdx & 63));
                            blk[word] &= invBit;
                            intr[word] &= invBit;
                            cwall[word] &= invBit;
                        }
                    }
                }
            }

            var terrain = state.Terrain;
            var city = state.SionCity;
            var catalog = city?.Catalog;
            var streets = state.SionMap?.Streets;
            var trees = state.SionTrees;
            var floodlights = state.SionFloodlights;

            int blockBaseBx = clipMinGx >> 2;
            int blockBaseBz = clipMinGz >> 2;
            int blockW = (clipMaxGx >> 2) - blockBaseBx + 1;
            int blockH = (clipMaxGz >> 2) - blockBaseBz + 1;
            int cacheBaseGx = blockBaseBx << 2;
            int cacheBaseGz = blockBaseBz << 2;
            int cacheW = (blockW << 2) + 1;
            int cacheH = (blockH << 2) + 1;
            EnsureLocalBlock4Scratch(blockW * blockH, (blockW + 1) * (blockH + 1), cacheW * cacheH);
            ComputeBlock4TerrainMinMax(
                terrain, _localTerrainCache, cacheBaseGx, cacheBaseGz, cacheW, HalfExtent, GridRes,
                blockBaseBx, blockBaseBz, blockW, blockH, _localBlockMinY, _localBlockMaxY, _localBlockSampleBuf,
                out float globalMinY, out float globalMaxY);

            float queryMinX = -HalfExtent + clipMinGx - 1.5f;
            float queryMaxX = -HalfExtent + clipMaxGx + 2.5f;
            float queryMinZ = -HalfExtent + clipMinGz - 1.5f;
            float queryMaxZ = -HalfExtent + clipMaxGz + 2.5f;

            if (city is not null && catalog is not null)
            {
                city.CollectBuildingIdsInXzBounds(queryMinX, queryMinZ, queryMaxX, queryMaxZ, _scratchBuildingIds);
                _scratchStandingIds.Clear();

                for (int bi = 0; bi < _scratchBuildingIds.Count; bi++)
                {
                    ushort bId = _scratchBuildingIds[bi];
                    ulong collapsed = city.GetCollapsedMask(bId);
                    var bm = catalog.Buildings[bId];
                    ulong allMask = bm.ZoneCount == 64 ? ulong.MaxValue : ((1UL << bm.ZoneCount) - 1UL);
                    if ((collapsed & allMask) == allMask)
                    {
                        continue;
                    }
                    _scratchStandingIds.Add(bId);
                }

                if (_scratchStandingIds.Count > 0)
                {
                    _scratchVerts.Clear();
                    _scratchColIndices.Clear();
                    _scratchIntIndices.Clear();
                    _scratchPlinthIndices.Clear();

                    float clipColMinY = globalMinY + GroundBandMinOffsetM;
                    float clipColMaxY = globalMaxY + GroundBandMaxOffsetM;
                    float clipIntMinY = globalMinY + InteriorMinOffsetM;
                    float allAboveOffset = MathF.Max(InteriorMinOffsetM, GroundBandMaxOffsetM) + 0.05f;
                    for (int bi = 0; bi < _scratchStandingIds.Count; bi++)
                    {
                        ushort standId = _scratchStandingIds[bi];
                        var standBm = catalog.Buildings[standId];
                        int bGx0 = Math.Clamp((int)MathF.Floor(standBm.BoundsMin.X - CellHitRadiusM + HalfExtent), clipMinGx, clipMaxGx);
                        int bGx1 = Math.Clamp((int)MathF.Floor(standBm.BoundsMax.X + CellHitRadiusM + HalfExtent), clipMinGx, clipMaxGx);
                        int bGz0 = Math.Clamp((int)MathF.Floor(standBm.BoundsMin.Z - CellHitRadiusM + HalfExtent), clipMinGz, clipMaxGz);
                        int bGz1 = Math.Clamp((int)MathF.Floor(standBm.BoundsMax.Z + CellHitRadiusM + HalfExtent), clipMinGz, clipMaxGz);
                        float bldgMaxY = globalMaxY;
                        if (bGx0 <= bGx1 && bGz0 <= bGz1)
                        {
                            int bx0 = Math.Clamp((bGx0 >> 2) - blockBaseBx, 0, blockW - 1);
                            int bx1 = Math.Clamp((bGx1 >> 2) - blockBaseBx, 0, blockW - 1);
                            int bz0 = Math.Clamp((bGz0 >> 2) - blockBaseBz, 0, blockH - 1);
                            int bz1 = Math.Clamp((bGz1 >> 2) - blockBaseBz, 0, blockH - 1);
                            float localMax = float.NegativeInfinity;
                            for (int bz = bz0; bz <= bz1; bz++)
                            {
                                int row = bz * blockW;
                                for (int bx = bx0; bx <= bx1; bx++)
                                {
                                    float v = _localBlockMaxY[row + bx];
                                    if (v > localMax) localMax = v;
                                }
                            }
                            if (float.IsFinite(localMax))
                            {
                                bldgMaxY = localMax;
                            }
                        }
                        catalog.AppendBuildingCollisionAndInteriorMeshes(
                            standId,
                            city.GetCollapsedMask,
                            _scratchVerts,
                            _scratchColIndices,
                            _scratchIntIndices,
                            destructionState: city,
                            outPlinthIndices: _scratchPlinthIndices,
                            clipMinX: queryMinX,
                            clipMaxX: queryMaxX,
                            clipMinZ: queryMinZ,
                            clipMaxZ: queryMaxZ,
                            clipColMinY: clipColMinY,
                            clipColMaxY: clipColMaxY,
                            clipIntMinY: clipIntMinY,
                            clipAllAboveIntY: bldgMaxY + allAboveOffset);
                    }

                    if (_scratchColIndices.Count > 0)
                    {
                        RasteriseGroundBandTrianglesTiled(
                            _scratchVerts, _scratchColIndices, terrain, _localTerrainCache,
                            cacheBaseGx, cacheBaseGz, cacheW, HalfExtent,
                            _overlayBlocked, _overlayCityWalls,
                            _localBlockMinY, _localBlockMaxY, blockBaseBx, blockBaseBz, blockW, blockH,
                            clipMinGx, clipMaxGx, clipMinGz, clipMaxGz, globalMinY, globalMaxY);
                    }
                    if (_scratchIntIndices.Count > 0)
                    {
                        RasteriseBuildingInteriorTrianglesTiled(
                            _scratchVerts, _scratchIntIndices, terrain, _localTerrainCache,
                            cacheBaseGx, cacheBaseGz, cacheW, HalfExtent,
                            _overlayBlocked, _overlayInterior, _overlayCityWalls,
                            _localBlockMinY, _localBlockMaxY, blockBaseBx, blockBaseBz, blockW, blockH,
                            InteriorMinOffsetM,
                            clipMinGx, clipMaxGx, clipMinGz, clipMaxGz, globalMinY);
                    }
                    if (_scratchPlinthIndices.Count > 0)
                    {
                        RasteriseBuildingInteriorTrianglesTiled(
                            _scratchVerts, _scratchPlinthIndices, terrain, _localTerrainCache,
                            cacheBaseGx, cacheBaseGz, cacheW, HalfExtent,
                            _overlayBlocked, _overlayInterior, _overlayCityWalls,
                            _localBlockMinY, _localBlockMaxY, blockBaseBx, blockBaseBz, blockW, blockH,
                            GroundBandMinOffsetM,
                            clipMinGx, clipMaxGx, clipMinGz, clipMaxGz, globalMinY);
                    }

                    for (int bi = 0; bi < _scratchStandingIds.Count; bi++)
                    {
                        ushort bId = _scratchStandingIds[bi];
                        if (IsAllOverpassOrElevated(catalog, bId, city.GetCollapsedMask(bId)))
                        {
                            continue;
                        }
                        var bm = catalog.Buildings[bId];
                        RunBuildingEnclosedCavityFloodFillTiled(
                            in bm, HalfExtent, GridRes,
                            _overlayCityWalls, _pristine.CityWallTiles,
                            _overlayBlocked, _overlayInterior, _bfsScratch,
                            clipMinGx, clipMaxGx, clipMinGz, clipMaxGz);
                    }
                }
            }

            int qMinTx = Math.Clamp((int)MathF.Floor((queryMinX - 4f + HalfExtent) / SionCityCatalog.TileSizeMeters), 0, SionTileGrid - 1);
            int qMaxTx = Math.Clamp((int)MathF.Floor((queryMaxX + 4f + HalfExtent) / SionCityCatalog.TileSizeMeters), 0, SionTileGrid - 1);
            int qMinTz = Math.Clamp((int)MathF.Floor((queryMinZ - 4f + HalfExtent) / SionCityCatalog.TileSizeMeters), 0, SionTileGrid - 1);
            int qMaxTz = Math.Clamp((int)MathF.Floor((queryMaxZ + 4f + HalfExtent) / SionCityCatalog.TileSizeMeters), 0, SionTileGrid - 1);

            for (int ntz = qMinTz; ntz <= qMaxTz; ntz++)
            {
                for (int ntx = qMinTx; ntx <= qMaxTx; ntx++)
                {
                    if (streets is not null && streets.BuildTileCollisionMesh(ntx, ntz, _scratchVerts, _scratchColIndices))
                    {
                        RasteriseStreetGroundBandTrianglesTiled(
                            _scratchVerts, _scratchColIndices, terrain, _localTerrainCache,
                            cacheBaseGx, cacheBaseGz, cacheW, HalfExtent,
                            _overlayBlocked, _localBlockMinY, _localBlockMaxY,
                            blockBaseBx, blockBaseBz, blockW, blockH,
                            clipMinGx, clipMaxGx, clipMinGz, clipMaxGz, globalMinY, globalMaxY);
                    }

                    if (floodlights is not null && floodlights.BuildTileCollisionMesh(ntx, ntz, _scratchVerts, _scratchColIndices))
                    {
                        RasteriseGroundBandTrianglesTiled(
                            _scratchVerts, _scratchColIndices, terrain, _localTerrainCache,
                            cacheBaseGx, cacheBaseGz, cacheW, HalfExtent,
                            _overlayBlocked, secondTiles: null,
                            _localBlockMinY, _localBlockMaxY, blockBaseBx, blockBaseBz, blockW, blockH,
                            clipMinGx, clipMaxGx, clipMinGz, clipMaxGz, globalMinY, globalMaxY);
                    }
                }
            }

            if (trees is not null &&
                trees.BuildNonTrampleableTrunkCollisionMeshInRect(queryMinX, queryMinZ, queryMaxX, queryMaxZ, _scratchVerts, _scratchColIndices))
            {
                RasteriseGroundBandTrianglesTiled(
                    _scratchVerts, _scratchColIndices, terrain, _localTerrainCache,
                    cacheBaseGx, cacheBaseGz, cacheW, HalfExtent,
                    _overlayBlocked, secondTiles: null,
                    _localBlockMinY, _localBlockMaxY, blockBaseBx, blockBaseBz, blockW, blockH,
                    clipMinGx, clipMaxGx, clipMinGz, clipMaxGz, globalMinY, globalMaxY);
            }

            if (state.ArenaCoverBoxes.Count > 0)
            {
                RasteriseCoverBoxesTiled(
                    state.ArenaCoverBoxes, HalfExtent, GridRes, _overlayBlocked,
                    clipMinGx, clipMaxGx, clipMinGz, clipMaxGz);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void ComputeBlock4TerrainMinMax(
            TerrainField terrain,
            float[] terrainCache,
            int cacheBaseGx,
            int cacheBaseGz,
            int cacheW,
            float half,
            int gridRes,
            int blockBaseBx,
            int blockBaseBz,
            int blockW,
            int blockH,
            float[] minY,
            float[] maxY,
            float[] samples,
            out float globalMinY,
            out float globalMaxY,
            TerrainTileHeightSnapshot? terrainSnapshot = null)
        {
            int sampleW = blockW + 1;
            int sampleH = blockH + 1;
            for (int sz = 0; sz < sampleH; sz++)
            {
                int gz = Math.Min((blockBaseBz + sz) << 2, gridRes - 1);
                float wz = -half + gz + 0.5f;
                int sRow = sz * sampleW;
                int cRow = (gz - cacheBaseGz) * cacheW;
                for (int sx = 0; sx < sampleW; sx++)
                {
                    int gx = Math.Min((blockBaseBx + sx) << 2, gridRes - 1);
                    float wx = -half + gx + 0.5f;
                    float h = terrainSnapshot is not null ? terrainSnapshot.SampleHeight(wx, wz) : terrain.SampleHeight(wx, wz);
                    samples[sRow + sx] = h;
                    terrainCache[cRow + (gx - cacheBaseGx)] = h;
                }
            }

            float gMin = float.PositiveInfinity;
            float gMax = float.NegativeInfinity;
            for (int bz = 0; bz < blockH; bz++)
            {
                int s0 = bz * sampleW;
                int s1 = s0 + sampleW;
                int bRow = bz * blockW;
                for (int bx = 0; bx < blockW; bx++)
                {
                    float h00 = samples[s0 + bx];
                    float h10 = samples[s0 + bx + 1];
                    float h01 = samples[s1 + bx];
                    float h11 = samples[s1 + bx + 1];
                    float bMin = MathF.Min(MathF.Min(h00, h10), MathF.Min(h01, h11));
                    float bMax = MathF.Max(MathF.Max(h00, h10), MathF.Max(h01, h11));
                    float pad = MathF.Min(0.75f, 0.25f + 0.5f * (bMax - bMin));
                    float lo = bMin - pad;
                    float hi = bMax + pad;
                    minY[bRow + bx] = lo;
                    maxY[bRow + bx] = hi;
                    if (lo < gMin) gMin = lo;
                    if (hi > gMax) gMax = hi;
                }
            }
            globalMinY = gMin;
            globalMaxY = gMax;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float SampleTerrainCached(
            TerrainField terrain,
            float[] cache,
            int cacheBaseGx,
            int cacheBaseGz,
            int cacheW,
            int gx,
            int gz,
            float cx,
            float cz,
            TerrainTileHeightSnapshot? terrainSnapshot = null)
        {
            int idx = (gz - cacheBaseGz) * cacheW + (gx - cacheBaseGx);
            float cached = cache[idx];
            if (!float.IsNaN(cached))
            {
                return cached;
            }
            float h = terrainSnapshot is not null ? terrainSnapshot.SampleHeight(cx, cz) : terrain.SampleHeight(cx, cz);
            cache[idx] = h;
            return h;
        }

        public static bool TestTriHit2DContainsOrNearForTest(Vector3 a, Vector3 b, Vector3 c, float px, float pz) =>
            TriHit2D.Create(a, b, c).ContainsOrNear(px, pz);

        private readonly struct TriHit2D
        {
            public readonly bool IsSegment;
            public readonly float Ax, Az, Abx, Abz, InvAb, T1, InvAbz, Pad1;
            public readonly float Bx, Bz, Bcx, Bcz, InvBc, T2, InvBcz, Pad2;
            public readonly float Cx, Cz, Cax, Caz, InvCa, T3, InvCaz, Pad3;

            private TriHit2D(
                bool isSegment,
                float ax, float az, float abx, float abz, float invAb, float t1, float invAbz, float pad1,
                float bx, float bz, float bcx, float bcz, float invBc, float t2, float invBcz, float pad2,
                float cx, float cz, float cax, float caz, float invCa, float t3, float invCaz, float pad3)
            {
                IsSegment = isSegment;
                Ax = ax; Az = az; Abx = abx; Abz = abz; InvAb = invAb; T1 = t1; InvAbz = invAbz; Pad1 = pad1;
                Bx = bx; Bz = bz; Bcx = bcx; Bcz = bcz; InvBc = invBc; T2 = t2; InvBcz = invBcz; Pad2 = pad2;
                Cx = cx; Cz = cz; Cax = cax; Caz = caz; InvCa = invCa; T3 = t3; InvCaz = invCaz; Pad3 = pad3;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static TriHit2D Create(Vector3 a, Vector3 b, Vector3 c)
            {
                float abx = b.X - a.X, abz = b.Z - a.Z;
                float cax0 = c.X - a.X, caz0 = c.Z - a.Z;
                float area = abx * caz0 - abz * cax0;
                if (MathF.Abs(area) <= 1e-4f)
                {
                    float bcx0 = c.X - b.X, bcz0 = c.Z - b.Z;
                    float abL20 = abx * abx + abz * abz;
                    float bcL20 = bcx0 * bcx0 + bcz0 * bcz0;
                    float caL20 = cax0 * cax0 + caz0 * caz0;
                    float sx, sz, vx, vz, l2;
                    if (abL20 >= bcL20 && abL20 >= caL20)
                    {
                        sx = a.X; sz = a.Z; vx = abx; vz = abz; l2 = abL20;
                    }
                    else if (bcL20 >= caL20)
                    {
                        sx = b.X; sz = b.Z; vx = bcx0; vz = bcz0; l2 = bcL20;
                    }
                    else
                    {
                        sx = a.X; sz = a.Z; vx = cax0; vz = caz0; l2 = caL20;
                    }
                    float inv = l2 > 1e-8f ? 1f / l2 : 0f;
                    float threshSq = l2 > 1e-8f ? CellHitRadiusSq * l2 : 0f;
                    float invVz = MathF.Abs(vz) > 1e-5f ? 1f / vz : 0f;
                    return new TriHit2D(true, sx, sz, vx, vz, inv, threshSq, invVz, l2, 0, 0, 0, 0, 0, 0, 0, MathF.Sqrt(threshSq) + 1e-3f, 0, 0, 0, 0, 0, 0, 0, 0);
                }

                if (area < 0f)
                {
                    (b, c) = (c, b);
                    abx = b.X - a.X; abz = b.Z - a.Z;
                }

                float bcx = c.X - b.X, bcz = c.Z - b.Z;
                float cax = a.X - c.X, caz = a.Z - c.Z;
                float abL2 = abx * abx + abz * abz;
                float bcL2 = bcx * bcx + bcz * bcz;
                float caL2 = cax * cax + caz * caz;
                float t1 = CellHitRadiusSq * abL2;
                float t2 = CellHitRadiusSq * bcL2;
                float t3 = CellHitRadiusSq * caL2;
                return new TriHit2D(
                    false,
                    a.X, a.Z, abx, abz, abL2 > 1e-8f ? 1f / abL2 : 0f, t1, MathF.Abs(abz) > 1e-5f ? 1f / abz : 0f, MathF.Sqrt(t1),
                    b.X, b.Z, bcx, bcz, bcL2 > 1e-8f ? 1f / bcL2 : 0f, t2, MathF.Abs(bcz) > 1e-5f ? 1f / bcz : 0f, MathF.Sqrt(t2),
                    c.X, c.Z, cax, caz, caL2 > 1e-8f ? 1f / caL2 : 0f, t3, MathF.Abs(caz) > 1e-5f ? 1f / caz : 0f, MathF.Sqrt(t3));
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void PrepareRow(float cz, out float r1, out float r2, out float r3)
            {
                r1 = Abx * (cz - Az);
                if (IsSegment)
                {
                    r2 = (cz - Az) * Abz;
                    r3 = 0f;
                    return;
                }
                r2 = Bcx * (cz - Bz);
                r3 = Cax * (cz - Cz);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool ContainsOrNearRow(float px, float pz, float r1, float r2, float r3)
            {
                if (IsSegment)
                {
                    float dpx = px - Ax;
                    float cross = r1 - Abz * dpx;
                    float crossSq = cross * cross;
                    if (Pad1 > 1e-8f && crossSq > T1)
                    {
                        return false;
                    }
                    float dot = dpx * Abx + r2;
                    if (Pad1 > 1e-8f && dot >= 0f && dot <= Pad1 && crossSq <= T1 * 0.999f)
                    {
                        return true;
                    }
                    float u = InvAb > 0f ? Math.Clamp(dot * InvAb, 0f, 1f) : 0f;
                    float dx = px - (Ax + Abx * u);
                    float dz = pz - (Az + Abz * u);
                    return dx * dx + dz * dz <= CellHitRadiusSq;
                }

                float e1 = r1 - Abz * (px - Ax);
                if (e1 < 0f && e1 * e1 > T1) return false;
                float e2 = r2 - Bcz * (px - Bx);
                if (e2 < 0f && e2 * e2 > T2) return false;
                float e3 = r3 - Caz * (px - Cx);
                if (e3 < 0f && e3 * e3 > T3) return false;
                if (e1 >= 0f && e2 >= 0f && e3 >= 0f)
                {
                    return true;
                }

                float minSq = e1 < 0f ? SegDistSqInv(px, pz, Ax, Az, Abx, Abz, InvAb) : float.MaxValue;
                if (e2 < 0f)
                {
                    float d2 = SegDistSqInv(px, pz, Bx, Bz, Bcx, Bcz, InvBc);
                    if (d2 < minSq) minSq = d2;
                }
                if (e3 < 0f)
                {
                    float d3 = SegDistSqInv(px, pz, Cx, Cz, Cax, Caz, InvCa);
                    if (d3 < minSq) minSq = d3;
                }
                return minSq <= CellHitRadiusSq;

                static float SegDistSqInv(float px, float pz, float sx, float sz, float vx, float vz, float invL2)
                {
                    float t = invL2 > 0f ? Math.Clamp(((px - sx) * vx + (pz - sz) * vz) * invL2, 0f, 1f) : 0f;
                    float dx = px - (sx + vx * t);
                    float dz = pz - (sz + vz * t);
                    return dx * dx + dz * dz;
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool ContainsOrNear(float px, float pz)
            {
                PrepareRow(pz, out float r1, out float r2, out float r3);
                return ContainsOrNearRow(px, pz, r1, r2, r3);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool TryGetRowGxRange(float cz, float half, int gx0, int gx1, out int rowGx0, out int rowGx1)
            {
                if (IsSegment)
                {
                    if (InvAbz == 0f)
                    {
                        if (MathF.Abs(cz - Az) > CellHitRadiusM + 1e-3f)
                        {
                            rowGx0 = 1;
                            rowGx1 = 0;
                            return false;
                        }
                        rowGx0 = gx0;
                        rowGx1 = gx1;
                        return true;
                    }
                    const float rPad = CellHitRadiusM + 1e-3f;
                    float segMinX = MathF.Min(Ax, Ax + Abx) - rPad;
                    float segMaxX = MathF.Max(Ax, Ax + Abx) + rPad;
                    float t0 = (cz - rPad - Az) * InvAbz;
                    float t1 = (cz + rPad - Az) * InvAbz;
                    float tMin = MathF.Max(0f, MathF.Min(t0, t1));
                    float tMax = MathF.Min(1f, MathF.Max(t0, t1));
                    if (tMin > tMax)
                    {
                        rowGx0 = 1;
                        rowGx1 = 0;
                        return false;
                    }
                    float xMid = Ax + Abx * ((cz - Az) * InvAbz);
                    float xHalf = Pad2 * MathF.Abs(InvAbz);
                    float x0 = Ax + tMin * Abx;
                    float x1 = Ax + tMax * Abx;
                    float lo = MathF.Max(segMinX, MathF.Max(xMid - xHalf, MathF.Min(x0, x1) - rPad));
                    float hi = MathF.Min(segMaxX, MathF.Min(xMid + xHalf, MathF.Max(x0, x1) + rPad));
                    if (lo > hi)
                    {
                        rowGx0 = 1;
                        rowGx1 = 0;
                        return false;
                    }
                    rowGx0 = Math.Max(gx0, (int)MathF.Ceiling(lo + half - 0.5f - 1e-4f));
                    rowGx1 = Math.Min(gx1, (int)MathF.Floor(hi + half - 0.5f + 1e-4f));
                    return rowGx0 <= rowGx1;
                }

                float minX = -half + gx0 + 0.5f;
                float maxX = -half + gx1 + 0.5f;
                ClipHalfPlaneX(Ax, Az, Abx, Abz, InvAbz, Pad1, cz, ref minX, ref maxX);
                ClipHalfPlaneX(Bx, Bz, Bcx, Bcz, InvBcz, Pad2, cz, ref minX, ref maxX);
                ClipHalfPlaneX(Cx, Cz, Cax, Caz, InvCaz, Pad3, cz, ref minX, ref maxX);

                if (minX > maxX)
                {
                    rowGx0 = 1;
                    rowGx1 = 0;
                    return false;
                }

                rowGx0 = Math.Max(gx0, (int)MathF.Ceiling(minX + half - 0.5f - 1e-4f));
                rowGx1 = Math.Min(gx1, (int)MathF.Floor(maxX + half - 0.5f + 1e-4f));
                return rowGx0 <= rowGx1;

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                static void ClipHalfPlaneX(float px, float pz, float dx, float dz, float invDz, float t, float cz, ref float minX, ref float maxX)
                {
                    if (invDz > 0f)
                    {
                        float hi = px + (dx * (cz - pz) + t + 1e-3f) * invDz;
                        if (hi < maxX) maxX = hi;
                    }
                    else if (invDz < 0f)
                    {
                        float lo = px + (dx * (cz - pz) + t + 1e-3f) * invDz;
                        if (lo > minX) minX = lo;
                    }
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool TryGetRowInteriorGxRange(
                float half, int rowGx0, int rowGx1, float r1, float r2, float r3, out int inGx0, out int inGx1)
            {
                if (IsSegment || rowGx1 - rowGx0 < 2)
                {
                    inGx0 = 1;
                    inGx1 = 0;
                    return false;
                }

                float minX = -half + rowGx0 + 0.5f;
                float maxX = -half + rowGx1 + 0.5f;
                if (!ClipInteriorHalfPlaneX(Ax, r1, InvAbz, ref minX, ref maxX) ||
                    !ClipInteriorHalfPlaneX(Bx, r2, InvBcz, ref minX, ref maxX) ||
                    !ClipInteriorHalfPlaneX(Cx, r3, InvCaz, ref minX, ref maxX) ||
                    minX > maxX)
                {
                    inGx0 = 1;
                    inGx1 = 0;
                    return false;
                }

                inGx0 = Math.Max(rowGx0, (int)MathF.Ceiling(minX + half - 0.5f));
                inGx1 = Math.Min(rowGx1, (int)MathF.Floor(maxX + half - 0.5f));
                return inGx0 <= inGx1;

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                static bool ClipInteriorHalfPlaneX(float px, float r, float invDz, ref float minX, ref float maxX)
                {
                    if (invDz > 0f)
                    {
                        float hi = px + (r - 1e-3f) * invDz;
                        if (hi < maxX) maxX = hi;
                    }
                    else if (invDz < 0f)
                    {
                        float lo = px + (r - 1e-3f) * invDz;
                        if (lo > minX) minX = lo;
                    }
                    else if (r < 0.05f)
                    {
                        return false;
                    }
                    return true;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void RasteriseGroundBandTrianglesTiled(
            List<Vector3> verts,
            List<int> indices,
            TerrainField terrain,
            float[] terrainCache,
            int cacheBaseGx,
            int cacheBaseGz,
            int cacheW,
            float half,
            ulong[]?[] blockedTiles,
            ulong[]?[]? secondTiles,
            float[] blockMinY,
            float[] blockMaxY,
            int blockBaseBx,
            int blockBaseBz,
            int blockW,
            int blockH,
            int clipMinGx,
            int clipMaxGx,
            int clipMinGz,
            int clipMaxGz,
            float globalMinY = float.NegativeInfinity,
            float globalMaxY = float.PositiveInfinity,
            TerrainTileHeightSnapshot? terrainSnapshot = null)
        {
            ulong[]?[] checkSkipTiles = secondTiles ?? blockedTiles;
            ReadOnlySpan<Vector3> vSpan = CollectionsMarshal.AsSpan(verts);
            ReadOnlySpan<int> iSpan = CollectionsMarshal.AsSpan(indices);
            float clipMinX = -half + clipMinGx - CellHitRadiusM;
            float clipMaxX = -half + clipMaxGx + 1f + CellHitRadiusM;
            float clipMinZ = -half + clipMinGz - CellHitRadiusM;
            float clipMaxZ = -half + clipMaxGz + 1f + CellHitRadiusM;
            float clipMinY = globalMinY + GroundBandMinOffsetM;
            float clipMaxY = globalMaxY + GroundBandMaxOffsetM;

            for (int i = 0; i + 2 < iSpan.Length; i += 3)
            {
                Vector3 a = vSpan[iSpan[i]];
                Vector3 b = vSpan[iSpan[i + 1]];
                Vector3 c = vSpan[iSpan[i + 2]];

                float triMinY = MathF.Min(a.Y, MathF.Min(b.Y, c.Y));
                float triMaxY = MathF.Max(a.Y, MathF.Max(b.Y, c.Y));
                if (triMaxY < clipMinY || triMinY > clipMaxY)
                {
                    continue;
                }
                float triMinX = MathF.Min(a.X, MathF.Min(b.X, c.X));
                float triMaxX = MathF.Max(a.X, MathF.Max(b.X, c.X));
                if (triMaxX < clipMinX || triMinX > clipMaxX)
                {
                    continue;
                }
                float triMinZ = MathF.Min(a.Z, MathF.Min(b.Z, c.Z));
                float triMaxZ = MathF.Max(a.Z, MathF.Max(b.Z, c.Z));
                if (triMaxZ < clipMinZ || triMinZ > clipMaxZ)
                {
                    continue;
                }

                int gx0 = Math.Clamp((int)MathF.Floor(triMinX - CellHitRadiusM + half), clipMinGx, clipMaxGx);
                int gx1 = Math.Clamp((int)MathF.Floor(triMaxX + CellHitRadiusM + half), clipMinGx, clipMaxGx);
                int gz0 = Math.Clamp((int)MathF.Floor(triMinZ - CellHitRadiusM + half), clipMinGz, clipMaxGz);
                int gz1 = Math.Clamp((int)MathF.Floor(triMaxZ + CellHitRadiusM + half), clipMinGz, clipMaxGz);
                if (gx0 > gx1 || gz0 > gz1)
                {
                    continue;
                }

                int bx0 = Math.Clamp((gx0 >> 2) - blockBaseBx, 0, blockW - 1);
                int bx1 = Math.Clamp((gx1 >> 2) - blockBaseBx, 0, blockW - 1);
                int bz0 = Math.Clamp((gz0 >> 2) - blockBaseBz, 0, blockH - 1);
                int bz1 = Math.Clamp((gz1 >> 2) - blockBaseBz, 0, blockH - 1);
                float regMinY = float.PositiveInfinity;
                float regMaxY = float.NegativeInfinity;
                if (bx0 == bx1 && bz0 == bz1)
                {
                    int bIdx = bz0 * blockW + bx0;
                    regMinY = blockMinY[bIdx];
                    regMaxY = blockMaxY[bIdx];
                }
                else
                {
                    for (int bz = bz0; bz <= bz1; bz++)
                    {
                        int row = bz * blockW;
                        for (int bx = bx0; bx <= bx1; bx++)
                        {
                            int bIdx = row + bx;
                            float bMin = blockMinY[bIdx];
                            float bMax = blockMaxY[bIdx];
                            if (bMin < regMinY) regMinY = bMin;
                            if (bMax > regMaxY) regMaxY = bMax;
                        }
                    }
                }
                if (triMaxY < regMinY + GroundBandMinOffsetM || triMinY > regMaxY + GroundBandMaxOffsetM)
                {
                    continue;
                }
                bool alwaysInBand = triMaxY >= regMaxY + GroundBandMinOffsetM &&
                                    triMinY <= regMinY + GroundBandMaxOffsetM;

                Vector3 cross = Vector3.Cross(b - a, c - a);
                float crossLenSq = cross.LengthSquared();
                bool isFlat = crossLenSq > 1e-12f && (cross.Y * cross.Y) >= 0.49f * crossLenSq;
                bool usePrecomp = !isFlat || (triMaxY - triMinY) <= 0.02f;

                int minTx = gx0 / SionTileCells, maxTx = gx1 / SionTileCells;
                int minTz = gz0 / SionTileCells, maxTz = gz1 / SionTileCells;
                bool singleTile = minTx == maxTx && minTz == maxTz;

                if (usePrecomp)
                {
                    var tri = TriHit2D.Create(a, b, c);
                    if (singleTile)
                    {
                        int tileIdx = minTz * SionTileGrid + minTx;
                        ulong[] blkArr = blockedTiles[tileIdx]!;
                        ulong[]? secArr = secondTiles?[tileIdx];
                        ulong[] skipArr = checkSkipTiles[tileIdx]!;
                        int fastBaseGx = minTx * SionTileCells;
                        int fastBaseGz = minTz * SionTileCells;

                        for (int gz = gz0; gz <= gz1; gz++)
                        {
                            float cz = -half + gz + 0.5f;
                            if (!tri.TryGetRowGxRange(cz, half, gx0, gx1, out int rowGx0, out int rowGx1))
                            {
                                continue;
                            }
                            int rowWordBase = ((gz - fastBaseGz) * SionTileCells) >> 6;
                            int lx0 = rowGx0 - fastBaseGx;
                            int lx1 = rowGx1 - fastBaseGx;
                            int w0 = lx0 >> 6;
                            int w1 = lx1 >> 6;
                            bool rowPrepped = false;
                            float r1 = 0f, r2 = 0f, r3 = 0f;
                            bool hasIn = false;
                            int inLx0 = 0, inLx1 = -1;
                            int cacheRow = (gz - cacheBaseGz) * cacheW - cacheBaseGx;
                            for (int w = w0; w <= w1; w++)
                            {
                                int bStart = w == w0 ? (lx0 & 63) : 0;
                                int bEnd = w == w1 ? (lx1 & 63) : 63;
                                int count = bEnd - bStart + 1;
                                ulong segMask = count == 64 ? ulong.MaxValue : (((1UL << count) - 1UL) << bStart);
                                int wordIdx = rowWordBase + w;
                                ulong todo = segMask & ~skipArr[wordIdx];
                                if (todo == 0UL)
                                {
                                    continue;
                                }
                                if (!rowPrepped)
                                {
                                    rowPrepped = true;
                                    tri.PrepareRow(cz, out r1, out r2, out r3);
                                    if (!tri.IsSegment && (rowGx1 - rowGx0) >= 2 &&
                                        tri.TryGetRowInteriorGxRange(half, rowGx0, rowGx1, r1, r2, r3, out int inGx0, out int inGx1))
                                    {
                                        hasIn = true;
                                        inLx0 = inGx0 - fastBaseGx;
                                        inLx1 = inGx1 - fastBaseGx;
                                    }
                                }

                                int wordGx = fastBaseGx + (w << 6);
                                ulong setBits = 0UL;
                                if (hasIn)
                                {
                                    int wStartCell = w << 6;
                                    int wEndCell = wStartCell + 63;
                                    int ib0 = Math.Max(inLx0, wStartCell) - wStartCell;
                                    int ib1 = Math.Min(inLx1, wEndCell) - wStartCell;
                                    if (ib0 <= ib1)
                                    {
                                        int iCount = ib1 - ib0 + 1;
                                        ulong inMask = (iCount == 64 ? ulong.MaxValue : (((1UL << iCount) - 1UL) << ib0)) & todo;
                                        if (inMask != 0UL)
                                        {
                                            todo &= ~inMask;
                                            if (alwaysInBand)
                                            {
                                                setBits |= inMask;
                                            }
                                            else
                                            {
                                                while (inMask != 0UL)
                                                {
                                                    int bitIdx = BitOperations.TrailingZeroCount(inMask);
                                                    inMask &= inMask - 1UL;
                                                    int gx = wordGx + bitIdx;
                                                    float g = terrainCache[cacheRow + gx];
                                                    if (float.IsNaN(g))
                                                    {
                                                        g = terrainSnapshot is not null
                                                            ? terrainSnapshot.SampleHeight(-half + gx + 0.5f, cz)
                                                            : terrain.SampleHeight(-half + gx + 0.5f, cz);
                                                        terrainCache[cacheRow + gx] = g;
                                                    }
                                                    if (triMaxY >= g + GroundBandMinOffsetM && triMinY <= g + GroundBandMaxOffsetM)
                                                    {
                                                        setBits |= 1UL << bitIdx;
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                                while (todo != 0UL)
                                {
                                    int bitIdx = BitOperations.TrailingZeroCount(todo);
                                    todo &= todo - 1UL;
                                    int gx = wordGx + bitIdx;
                                    float g = 0f;
                                    bool needSample = !alwaysInBand;
                                    if (needSample)
                                    {
                                        g = terrainCache[cacheRow + gx];
                                        if (!float.IsNaN(g))
                                        {
                                            if (triMaxY < g + GroundBandMinOffsetM || triMinY > g + GroundBandMaxOffsetM)
                                            {
                                                continue;
                                            }
                                            needSample = false;
                                        }
                                    }
                                    float cx = -half + gx + 0.5f;
                                    if (!tri.ContainsOrNearRow(cx, cz, r1, r2, r3))
                                    {
                                        continue;
                                    }
                                    if (needSample)
                                    {
                                        g = terrainSnapshot is not null
                                            ? terrainSnapshot.SampleHeight(cx, cz)
                                            : terrain.SampleHeight(cx, cz);
                                        terrainCache[cacheRow + gx] = g;
                                        if (triMaxY < g + GroundBandMinOffsetM || triMinY > g + GroundBandMaxOffsetM)
                                        {
                                            continue;
                                        }
                                    }
                                    setBits |= 1UL << bitIdx;
                                }
                                if (setBits != 0UL)
                                {
                                    blkArr[wordIdx] |= setBits;
                                    if (secArr is not null) secArr[wordIdx] |= setBits;
                                }
                            }
                        }
                    }
                    else
                    {
                        for (int gz = gz0; gz <= gz1; gz++)
                        {
                            float cz = -half + gz + 0.5f;
                            if (!tri.TryGetRowGxRange(cz, half, gx0, gx1, out int rowGx0, out int rowGx1))
                            {
                                continue;
                            }
                            int tz = gz / SionTileCells;
                            int rowOff = (gz - tz * SionTileCells) * SionTileCells;
                            for (int gx = rowGx0; gx <= rowGx1; gx++)
                            {
                                int tx = gx / SionTileCells;
                                int tileIdx = tz * SionTileGrid + tx;
                                int localIdx = rowOff + (gx - tx * SionTileCells);
                                int word = localIdx >> 6;
                                ulong bit = 1UL << (localIdx & 63);
                                if ((checkSkipTiles[tileIdx]![word] & bit) != 0)
                                {
                                    continue;
                                }

                                float cx = -half + gx + 0.5f;
                                if (!tri.ContainsOrNear(cx, cz))
                                {
                                    continue;
                                }
                                if (!alwaysInBand)
                                {
                                    float g = SampleTerrainCached(terrain, terrainCache, cacheBaseGx, cacheBaseGz, cacheW, gx, gz, cx, cz, terrainSnapshot);
                                    if (triMaxY < g + GroundBandMinOffsetM || triMinY > g + GroundBandMaxOffsetM)
                                    {
                                        continue;
                                    }
                                }

                                blockedTiles[tileIdx]![word] |= bit;
                                if (secondTiles is not null) secondTiles[tileIdx]![word] |= bit;
                            }
                        }
                    }
                }
                else
                {
                    Vector2 a2 = new(a.X, a.Z);
                    Vector2 b2 = new(b.X, b.Z);
                    Vector2 c2 = new(c.X, c.Z);

                    if (singleTile)
                    {
                        int tileIdx = minTz * SionTileGrid + minTx;
                        ulong[] blkArr = blockedTiles[tileIdx]!;
                        ulong[]? secArr = secondTiles?[tileIdx];
                        ulong[] skipArr = checkSkipTiles[tileIdx]!;
                        int fastBaseGx = minTx * SionTileCells;
                        int fastBaseGz = minTz * SionTileCells;

                        for (int gz = gz0; gz <= gz1; gz++)
                        {
                            float cz = -half + gz + 0.5f;
                            int rowOff = (gz - fastBaseGz) * SionTileCells;
                            for (int gx = gx0; gx <= gx1; gx++)
                            {
                                int localIdx = rowOff + (gx - fastBaseGx);
                                int word = localIdx >> 6;
                                ulong bit = 1UL << (localIdx & 63);
                                if ((skipArr[word] & bit) != 0)
                                {
                                    continue;
                                }

                                float cx = -half + gx + 0.5f;
                                if (!PointToTriClosestXZ(cx, cz, a, b, c, a2, b2, c2, out float distSq, out float triYAtClosest) ||
                                    distSq > CellHitRadiusSq)
                                {
                                    continue;
                                }
                                float g = SampleTerrainCached(terrain, terrainCache, cacheBaseGx, cacheBaseGz, cacheW, gx, gz, cx, cz, terrainSnapshot);
                                if (triYAtClosest < g + GroundBandMinOffsetM || triYAtClosest > g + GroundBandMaxOffsetM)
                                {
                                    continue;
                                }

                                blkArr[word] |= bit;
                                if (secArr is not null) secArr[word] |= bit;
                            }
                        }
                    }
                    else
                    {
                        for (int gz = gz0; gz <= gz1; gz++)
                        {
                            float cz = -half + gz + 0.5f;
                            int tz = gz / SionTileCells;
                            int rowOff = (gz - tz * SionTileCells) * SionTileCells;
                            for (int gx = gx0; gx <= gx1; gx++)
                            {
                                int tx = gx / SionTileCells;
                                int tileIdx = tz * SionTileGrid + tx;
                                int localIdx = rowOff + (gx - tx * SionTileCells);
                                int word = localIdx >> 6;
                                ulong bit = 1UL << (localIdx & 63);
                                if ((checkSkipTiles[tileIdx]![word] & bit) != 0)
                                {
                                    continue;
                                }

                                float cx = -half + gx + 0.5f;
                                if (!PointToTriClosestXZ(cx, cz, a, b, c, a2, b2, c2, out float distSq, out float triYAtClosest) ||
                                    distSq > CellHitRadiusSq)
                                {
                                    continue;
                                }
                                float g = SampleTerrainCached(terrain, terrainCache, cacheBaseGx, cacheBaseGz, cacheW, gx, gz, cx, cz, terrainSnapshot);
                                if (triYAtClosest < g + GroundBandMinOffsetM || triYAtClosest > g + GroundBandMaxOffsetM)
                                {
                                    continue;
                                }

                                blockedTiles[tileIdx]![word] |= bit;
                                if (secondTiles is not null) secondTiles[tileIdx]![word] |= bit;
                            }
                        }
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void RasteriseStreetGroundBandTrianglesTiled(
            List<Vector3> verts,
            List<int> indices,
            TerrainField terrain,
            float[] terrainCache,
            int cacheBaseGx,
            int cacheBaseGz,
            int cacheW,
            float half,
            ulong[]?[] blockedTiles,
            float[] blockMinY,
            float[] blockMaxY,
            int blockBaseBx,
            int blockBaseBz,
            int blockW,
            int blockH,
            int clipMinGx,
            int clipMaxGx,
            int clipMinGz,
            int clipMaxGz,
            float globalMinY = float.NegativeInfinity,
            float globalMaxY = float.PositiveInfinity,
            TerrainTileHeightSnapshot? terrainSnapshot = null)
        {
            ReadOnlySpan<Vector3> vSpan = CollectionsMarshal.AsSpan(verts);
            ReadOnlySpan<int> iSpan = CollectionsMarshal.AsSpan(indices);
            float clipMinX = -half + clipMinGx - CellHitRadiusM;
            float clipMaxX = -half + clipMaxGx + 1f + CellHitRadiusM;
            float clipMinZ = -half + clipMinGz - CellHitRadiusM;
            float clipMaxZ = -half + clipMaxGz + 1f + CellHitRadiusM;
            float clipMinY = globalMinY + GroundBandMinOffsetM;
            float clipMaxY = globalMaxY + GroundBandMaxOffsetM;

            for (int i = 0; i + 2 < iSpan.Length; i += 3)
            {
                Vector3 a = vSpan[iSpan[i]];
                Vector3 b = vSpan[iSpan[i + 1]];
                Vector3 c = vSpan[iSpan[i + 2]];

                float triMinY = MathF.Min(a.Y, MathF.Min(b.Y, c.Y));
                float triMaxY = MathF.Max(a.Y, MathF.Max(b.Y, c.Y));
                if (triMaxY < clipMinY || triMinY > clipMaxY)
                {
                    continue;
                }
                float triMinX = MathF.Min(a.X, MathF.Min(b.X, c.X));
                float triMaxX = MathF.Max(a.X, MathF.Max(b.X, c.X));
                if (triMaxX < clipMinX || triMinX > clipMaxX)
                {
                    continue;
                }
                float triMinZ = MathF.Min(a.Z, MathF.Min(b.Z, c.Z));
                float triMaxZ = MathF.Max(a.Z, MathF.Max(b.Z, c.Z));
                if (triMaxZ < clipMinZ || triMinZ > clipMaxZ)
                {
                    continue;
                }

                // Horizontal street triangles are drivable road/bridge decks; vertical curbs/walls block.
                Vector3 cross = Vector3.Cross(b - a, c - a);
                float crossLenSq = cross.LengthSquared();
                if (crossLenSq <= 1e-12f || (cross.Y * cross.Y) >= 0.49f * crossLenSq)
                {
                    continue;
                }

                int gx0 = Math.Clamp((int)MathF.Floor(triMinX - CellHitRadiusM + half), clipMinGx, clipMaxGx);
                int gx1 = Math.Clamp((int)MathF.Floor(triMaxX + CellHitRadiusM + half), clipMinGx, clipMaxGx);
                int gz0 = Math.Clamp((int)MathF.Floor(triMinZ - CellHitRadiusM + half), clipMinGz, clipMaxGz);
                int gz1 = Math.Clamp((int)MathF.Floor(triMaxZ + CellHitRadiusM + half), clipMinGz, clipMaxGz);
                if (gx0 > gx1 || gz0 > gz1)
                {
                    continue;
                }

                int bx0 = Math.Clamp((gx0 >> 2) - blockBaseBx, 0, blockW - 1);
                int bx1 = Math.Clamp((gx1 >> 2) - blockBaseBx, 0, blockW - 1);
                int bz0 = Math.Clamp((gz0 >> 2) - blockBaseBz, 0, blockH - 1);
                int bz1 = Math.Clamp((gz1 >> 2) - blockBaseBz, 0, blockH - 1);
                float regMinY = float.PositiveInfinity;
                float regMaxY = float.NegativeInfinity;
                if (bx0 == bx1 && bz0 == bz1)
                {
                    int bIdx = bz0 * blockW + bx0;
                    regMinY = blockMinY[bIdx];
                    regMaxY = blockMaxY[bIdx];
                }
                else
                {
                    for (int bz = bz0; bz <= bz1; bz++)
                    {
                        int row = bz * blockW;
                        for (int bx = bx0; bx <= bx1; bx++)
                        {
                            int bIdx = row + bx;
                            float bMin = blockMinY[bIdx];
                            float bMax = blockMaxY[bIdx];
                            if (bMin < regMinY) regMinY = bMin;
                            if (bMax > regMaxY) regMaxY = bMax;
                        }
                    }
                }
                if (triMaxY < regMinY + GroundBandMinOffsetM || triMinY > regMaxY + GroundBandMaxOffsetM)
                {
                    continue;
                }
                bool alwaysInBand = triMaxY >= regMaxY + GroundBandMinOffsetM &&
                                    triMinY <= regMinY + GroundBandMaxOffsetM;

                var tri = TriHit2D.Create(a, b, c);
                int minTx = gx0 / SionTileCells, maxTx = gx1 / SionTileCells;
                int minTz = gz0 / SionTileCells, maxTz = gz1 / SionTileCells;
                if (minTx == maxTx && minTz == maxTz)
                {
                    int tileIdx = minTz * SionTileGrid + minTx;
                    ulong[] blkArr = blockedTiles[tileIdx]!;
                    int fastBaseGx = minTx * SionTileCells;
                    int fastBaseGz = minTz * SionTileCells;

                    for (int gz = gz0; gz <= gz1; gz++)
                    {
                        float cz = -half + gz + 0.5f;
                        if (!tri.TryGetRowGxRange(cz, half, gx0, gx1, out int rowGx0, out int rowGx1))
                        {
                            continue;
                        }
                        int rowOff = (gz - fastBaseGz) * SionTileCells;
                        for (int gx = rowGx0; gx <= rowGx1; gx++)
                        {
                            int localIdx = rowOff + (gx - fastBaseGx);
                            int word = localIdx >> 6;
                            ulong bit = 1UL << (localIdx & 63);
                            if ((blkArr[word] & bit) != 0)
                            {
                                continue;
                            }

                            float cx = -half + gx + 0.5f;
                            if (!tri.ContainsOrNear(cx, cz))
                            {
                                continue;
                            }
                            if (!alwaysInBand)
                            {
                                float g = SampleTerrainCached(terrain, terrainCache, cacheBaseGx, cacheBaseGz, cacheW, gx, gz, cx, cz, terrainSnapshot);
                                if (triMaxY < g + GroundBandMinOffsetM || triMinY > g + GroundBandMaxOffsetM)
                                {
                                    continue;
                                }
                            }

                            blkArr[word] |= bit;
                        }
                    }
                }
                else
                {
                    for (int gz = gz0; gz <= gz1; gz++)
                    {
                        float cz = -half + gz + 0.5f;
                        if (!tri.TryGetRowGxRange(cz, half, gx0, gx1, out int rowGx0, out int rowGx1))
                        {
                            continue;
                        }
                        int tz = gz / SionTileCells;
                        int rowOff = (gz - tz * SionTileCells) * SionTileCells;
                        for (int gx = rowGx0; gx <= rowGx1; gx++)
                        {
                            int tx = gx / SionTileCells;
                            int tileIdx = tz * SionTileGrid + tx;
                            int localIdx = rowOff + (gx - tx * SionTileCells);
                            int word = localIdx >> 6;
                            ulong bit = 1UL << (localIdx & 63);
                            if ((blockedTiles[tileIdx]![word] & bit) != 0)
                            {
                                continue;
                            }

                            float cx = -half + gx + 0.5f;
                            if (!tri.ContainsOrNear(cx, cz))
                            {
                                continue;
                            }
                            if (!alwaysInBand)
                            {
                                float g = SampleTerrainCached(terrain, terrainCache, cacheBaseGx, cacheBaseGz, cacheW, gx, gz, cx, cz, terrainSnapshot);
                                if (triMaxY < g + GroundBandMinOffsetM || triMinY > g + GroundBandMaxOffsetM)
                                {
                                    continue;
                                }
                            }

                            blockedTiles[tileIdx]![word] |= bit;
                        }
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void RasteriseBuildingInteriorTrianglesTiled(
            List<Vector3> verts,
            List<int> indices,
            TerrainField terrain,
            float[] terrainCache,
            int cacheBaseGx,
            int cacheBaseGz,
            int cacheW,
            float half,
            ulong[]?[] blockedTiles,
            ulong[]?[] interiorTiles,
            ulong[]?[] cityWallTiles,
            float[] blockMinY,
            float[] blockMaxY,
            int blockBaseBx,
            int blockBaseBz,
            int blockW,
            int blockH,
            float minOffsetM,
            int clipMinGx,
            int clipMaxGx,
            int clipMinGz,
            int clipMaxGz,
            float globalMinY = float.NegativeInfinity,
            TerrainTileHeightSnapshot? terrainSnapshot = null)
        {
            ReadOnlySpan<Vector3> vSpan = CollectionsMarshal.AsSpan(verts);
            ReadOnlySpan<int> iSpan = CollectionsMarshal.AsSpan(indices);
            float clipMinX = -half + clipMinGx - CellHitRadiusM;
            float clipMaxX = -half + clipMaxGx + 1f + CellHitRadiusM;
            float clipMinZ = -half + clipMinGz - CellHitRadiusM;
            float clipMaxZ = -half + clipMaxGz + 1f + CellHitRadiusM;
            float clipMinY = globalMinY + minOffsetM;

            for (int i = 0; i + 2 < iSpan.Length; i += 3)
            {
                Vector3 a = vSpan[iSpan[i]];
                Vector3 b = vSpan[iSpan[i + 1]];
                Vector3 c = vSpan[iSpan[i + 2]];

                float triMaxY = MathF.Max(a.Y, MathF.Max(b.Y, c.Y));
                if (triMaxY < clipMinY)
                {
                    continue;
                }
                float triMinX = MathF.Min(a.X, MathF.Min(b.X, c.X));
                float triMaxX = MathF.Max(a.X, MathF.Max(b.X, c.X));
                if (triMaxX < clipMinX || triMinX > clipMaxX)
                {
                    continue;
                }
                float triMinZ = MathF.Min(a.Z, MathF.Min(b.Z, c.Z));
                float triMaxZ = MathF.Max(a.Z, MathF.Max(b.Z, c.Z));
                if (triMaxZ < clipMinZ || triMinZ > clipMaxZ)
                {
                    continue;
                }

                int gx0 = Math.Clamp((int)MathF.Floor(triMinX - CellHitRadiusM + half), clipMinGx, clipMaxGx);
                int gx1 = Math.Clamp((int)MathF.Floor(triMaxX + CellHitRadiusM + half), clipMinGx, clipMaxGx);
                int gz0 = Math.Clamp((int)MathF.Floor(triMinZ - CellHitRadiusM + half), clipMinGz, clipMaxGz);
                int gz1 = Math.Clamp((int)MathF.Floor(triMaxZ + CellHitRadiusM + half), clipMinGz, clipMaxGz);
                if (gx0 > gx1 || gz0 > gz1)
                {
                    continue;
                }

                int bx0 = Math.Clamp((gx0 >> 2) - blockBaseBx, 0, blockW - 1);
                int bx1 = Math.Clamp((gx1 >> 2) - blockBaseBx, 0, blockW - 1);
                int bz0 = Math.Clamp((gz0 >> 2) - blockBaseBz, 0, blockH - 1);
                int bz1 = Math.Clamp((gz1 >> 2) - blockBaseBz, 0, blockH - 1);
                float regMinY = float.PositiveInfinity;
                float regMaxY = float.NegativeInfinity;
                if (bx0 == bx1 && bz0 == bz1)
                {
                    int bIdx = bz0 * blockW + bx0;
                    regMinY = blockMinY[bIdx];
                    regMaxY = blockMaxY[bIdx];
                }
                else
                {
                    for (int bz = bz0; bz <= bz1; bz++)
                    {
                        int row = bz * blockW;
                        for (int bx = bx0; bx <= bx1; bx++)
                        {
                            int bIdx = row + bx;
                            float bMin = blockMinY[bIdx];
                            float bMax = blockMaxY[bIdx];
                            if (bMin < regMinY) regMinY = bMin;
                            if (bMax > regMaxY) regMaxY = bMax;
                        }
                    }
                }
                if (triMaxY < regMinY + minOffsetM)
                {
                    continue;
                }
                float triMinY = MathF.Min(a.Y, MathF.Min(b.Y, c.Y));
                bool alwaysAboveTerrain = triMaxY >= regMaxY + minOffsetM;
                bool checkWall = triMaxY >= regMinY + GroundBandMinOffsetM &&
                                 triMinY <= regMaxY + GroundBandMaxOffsetM;
                bool wallUsePrecomp = false;
                bool wallAlways = false;
                if (checkWall)
                {
                    Vector3 cross = Vector3.Cross(b - a, c - a);
                    float crossLenSq = cross.LengthSquared();
                    bool isFlat = crossLenSq > 1e-12f && (cross.Y * cross.Y) >= 0.49f * crossLenSq;
                    wallUsePrecomp = !isFlat || (triMaxY - triMinY) <= 0.02f;
                    wallAlways = triMaxY >= regMaxY + GroundBandMinOffsetM &&
                                 triMinY <= regMinY + GroundBandMaxOffsetM;
                }

                var tri = TriHit2D.Create(a, b, c);
                int minTx = gx0 / SionTileCells, maxTx = gx1 / SionTileCells;
                int minTz = gz0 / SionTileCells, maxTz = gz1 / SionTileCells;
                bool singleTile = minTx == maxTx && minTz == maxTz;
                if (singleTile)
                {
                    int tileIdx = minTz * SionTileGrid + minTx;
                    ulong[] blkArr = blockedTiles[tileIdx]!;
                    ulong[] intArr = interiorTiles[tileIdx]!;
                    bool fusedWall = checkWall && wallUsePrecomp;
                    ulong[]? wallArr = fusedWall ? cityWallTiles[tileIdx]! : null;
                    int fastBaseGx = minTx * SionTileCells;
                    int fastBaseGz = minTz * SionTileCells;

                    for (int gz = gz0; gz <= gz1; gz++)
                    {
                        float cz = -half + gz + 0.5f;
                        if (!tri.TryGetRowGxRange(cz, half, gx0, gx1, out int rowGx0, out int rowGx1))
                        {
                            continue;
                        }
                        int rowWordBase = ((gz - fastBaseGz) * SionTileCells) >> 6;
                        int lx0 = rowGx0 - fastBaseGx;
                        int lx1 = rowGx1 - fastBaseGx;
                        int w0 = lx0 >> 6;
                        int w1 = lx1 >> 6;
                        bool rowPrepped = false;
                        float r1 = 0f, r2 = 0f, r3 = 0f;
                        bool hasIn = false;
                        int inLx0 = 0, inLx1 = -1;
                        int cacheRow = (gz - cacheBaseGz) * cacheW - cacheBaseGx;
                        for (int w = w0; w <= w1; w++)
                        {
                            int bStart = w == w0 ? (lx0 & 63) : 0;
                            int bEnd = w == w1 ? (lx1 & 63) : 63;
                            int count = bEnd - bStart + 1;
                            ulong segMask = count == 64 ? ulong.MaxValue : (((1UL << count) - 1UL) << bStart);
                            int wordIdx = rowWordBase + w;
                            ulong intWord = intArr[wordIdx];
                            ulong wallWord = wallArr is not null ? wallArr[wordIdx] : 0UL;
                            ulong doneMask = wallArr is not null ? (intWord & wallWord) : intWord;
                            ulong todo = segMask & ~doneMask;
                            if (todo == 0UL)
                            {
                                continue;
                            }
                            if (!rowPrepped)
                            {
                                rowPrepped = true;
                                tri.PrepareRow(cz, out r1, out r2, out r3);
                                if (!tri.IsSegment && (rowGx1 - rowGx0) >= 2 &&
                                    tri.TryGetRowInteriorGxRange(half, rowGx0, rowGx1, r1, r2, r3, out int inGx0, out int inGx1))
                                {
                                    hasIn = true;
                                    inLx0 = inGx0 - fastBaseGx;
                                    inLx1 = inGx1 - fastBaseGx;
                                }
                            }

                            int wordGx = fastBaseGx + (w << 6);
                            ulong setInt = 0UL;
                            ulong setWall = 0UL;
                            if (hasIn)
                            {
                                int wStartCell = w << 6;
                                int wEndCell = wStartCell + 63;
                                int ib0 = Math.Max(inLx0, wStartCell) - wStartCell;
                                int ib1 = Math.Min(inLx1, wEndCell) - wStartCell;
                                if (ib0 <= ib1)
                                {
                                    int iCount = ib1 - ib0 + 1;
                                    ulong inMask = (iCount == 64 ? ulong.MaxValue : (((1UL << iCount) - 1UL) << ib0)) & todo;
                                    if (inMask != 0UL)
                                    {
                                        todo &= ~inMask;
                                        if (alwaysAboveTerrain && (!fusedWall || wallAlways))
                                        {
                                            setInt |= inMask & ~intWord;
                                            if (fusedWall) setWall |= inMask & ~wallWord;
                                        }
                                        else
                                        {
                                            while (inMask != 0UL)
                                            {
                                                int bitIdx = BitOperations.TrailingZeroCount(inMask);
                                                ulong bit = 1UL << bitIdx;
                                                inMask &= inMask - 1UL;
                                                bool needInt = (intWord & bit) == 0UL;
                                                bool needWall = fusedWall && (wallWord & bit) == 0UL;
                                                float g = 0f;
                                                if ((needInt && !alwaysAboveTerrain) || (needWall && !wallAlways))
                                                {
                                                    int gx = wordGx + bitIdx;
                                                    g = terrainCache[cacheRow + gx];
                                                    if (float.IsNaN(g))
                                                    {
                                                        g = terrainSnapshot is not null
                                                            ? terrainSnapshot.SampleHeight(-half + gx + 0.5f, cz)
                                                            : terrain.SampleHeight(-half + gx + 0.5f, cz);
                                                        terrainCache[cacheRow + gx] = g;
                                                    }
                                                }
                                                if (needInt && (alwaysAboveTerrain || triMaxY >= g + minOffsetM))
                                                {
                                                    setInt |= bit;
                                                }
                                                if (needWall && (wallAlways || (triMaxY >= g + GroundBandMinOffsetM && triMinY <= g + GroundBandMaxOffsetM)))
                                                {
                                                    setWall |= bit;
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                            while (todo != 0UL)
                            {
                                int bitIdx = BitOperations.TrailingZeroCount(todo);
                                ulong bit = 1UL << bitIdx;
                                todo &= todo - 1UL;
                                int gx = wordGx + bitIdx;
                                bool needInt = (intWord & bit) == 0UL;
                                bool needWall = fusedWall && (wallWord & bit) == 0UL;
                                bool checkIntH = needInt && !alwaysAboveTerrain;
                                bool checkWallH = needWall && !wallAlways;
                                float g = 0f;
                                bool hasG = false;
                                if (checkIntH || checkWallH)
                                {
                                    g = terrainCache[cacheRow + gx];
                                    if (!float.IsNaN(g))
                                    {
                                        hasG = true;
                                        bool canInt = needInt && (alwaysAboveTerrain || triMaxY >= g + minOffsetM);
                                        bool canWall = needWall && (wallAlways || (triMaxY >= g + GroundBandMinOffsetM && triMinY <= g + GroundBandMaxOffsetM));
                                        if (!canInt && !canWall)
                                        {
                                            continue;
                                        }
                                    }
                                }
                                float cx = -half + gx + 0.5f;
                                if (!tri.ContainsOrNearRow(cx, cz, r1, r2, r3))
                                {
                                    continue;
                                }
                                if ((checkIntH || checkWallH) && !hasG)
                                {
                                    g = terrainSnapshot is not null
                                        ? terrainSnapshot.SampleHeight(cx, cz)
                                        : terrain.SampleHeight(cx, cz);
                                    terrainCache[cacheRow + gx] = g;
                                }
                                if (needInt && (alwaysAboveTerrain || triMaxY >= g + minOffsetM))
                                {
                                    setInt |= bit;
                                }
                                if (needWall && (wallAlways || (triMaxY >= g + GroundBandMinOffsetM && triMinY <= g + GroundBandMaxOffsetM)))
                                {
                                    setWall |= bit;
                                }
                            }
                            ulong anyBits = setInt | setWall;
                            if (anyBits != 0UL)
                            {
                                blkArr[wordIdx] |= anyBits;
                                if (setInt != 0UL) intArr[wordIdx] = intWord | setInt;
                                if (setWall != 0UL) wallArr![wordIdx] = wallWord | setWall;
                            }
                        }
                    }
                }
                else
                {
                    bool fusedWall = checkWall && wallUsePrecomp;
                    for (int gz = gz0; gz <= gz1; gz++)
                    {
                        float cz = -half + gz + 0.5f;
                        if (!tri.TryGetRowGxRange(cz, half, gx0, gx1, out int rowGx0, out int rowGx1))
                        {
                            continue;
                        }
                        int tz = gz / SionTileCells;
                        int rowOff = (gz - tz * SionTileCells) * SionTileCells;
                        for (int gx = rowGx0; gx <= rowGx1; gx++)
                        {
                            int tx = gx / SionTileCells;
                            int tileIdx = tz * SionTileGrid + tx;
                            int localIdx = rowOff + (gx - tx * SionTileCells);
                            int word = localIdx >> 6;
                            ulong bit = 1UL << (localIdx & 63);
                            bool needInt = (interiorTiles[tileIdx]![word] & bit) == 0;
                            bool needWall = fusedWall && (cityWallTiles[tileIdx]![word] & bit) == 0;
                            if (!needInt && !needWall)
                            {
                                continue;
                            }

                            float cx = -half + gx + 0.5f;
                            if (!tri.ContainsOrNear(cx, cz))
                            {
                                continue;
                            }
                            float g = 0f;
                            if ((needInt && !alwaysAboveTerrain) || (needWall && !wallAlways))
                            {
                                g = SampleTerrainCached(terrain, terrainCache, cacheBaseGx, cacheBaseGz, cacheW, gx, gz, cx, cz, terrainSnapshot);
                            }
                            bool markInt = needInt && (alwaysAboveTerrain || triMaxY >= g + minOffsetM);
                            bool markWall = needWall && (wallAlways || (triMaxY >= g + GroundBandMinOffsetM && triMinY <= g + GroundBandMaxOffsetM));
                            if (markInt || markWall)
                            {
                                blockedTiles[tileIdx]![word] |= bit;
                                if (markInt) interiorTiles[tileIdx]![word] |= bit;
                                if (markWall) cityWallTiles[tileIdx]![word] |= bit;
                            }
                        }
                    }
                }

                if (checkWall && !wallUsePrecomp)
                {
                    Vector2 a2 = new(a.X, a.Z);
                    Vector2 b2 = new(b.X, b.Z);
                    Vector2 c2 = new(c.X, c.Z);
                    for (int gz = gz0; gz <= gz1; gz++)
                    {
                        float cz = -half + gz + 0.5f;
                        int tz = gz / SionTileCells;
                        int rowOff = (gz - tz * SionTileCells) * SionTileCells;
                        for (int gx = gx0; gx <= gx1; gx++)
                        {
                            int tx = gx / SionTileCells;
                            int tileIdx = tz * SionTileGrid + tx;
                            int localIdx = rowOff + (gx - tx * SionTileCells);
                            int word = localIdx >> 6;
                            ulong bit = 1UL << (localIdx & 63);
                            if ((cityWallTiles[tileIdx]![word] & bit) != 0)
                            {
                                continue;
                            }
                            float cx = -half + gx + 0.5f;
                            if (!PointToTriClosestXZ(cx, cz, a, b, c, a2, b2, c2, out float distSq, out float triYAtClosest) ||
                                distSq > CellHitRadiusSq)
                            {
                                continue;
                            }
                            float g = SampleTerrainCached(terrain, terrainCache, cacheBaseGx, cacheBaseGz, cacheW, gx, gz, cx, cz, terrainSnapshot);
                            if (triYAtClosest < g + GroundBandMinOffsetM || triYAtClosest > g + GroundBandMaxOffsetM)
                            {
                                continue;
                            }
                            blockedTiles[tileIdx]![word] |= bit;
                            cityWallTiles[tileIdx]![word] |= bit;
                        }
                    }
                }
            }
        }

        private static bool IsAllOverpassOrElevated(SionCityCatalog catalog, ushort buildingId, ulong collapsedMask)
        {
            var zones = catalog.GetZonesForBuilding(buildingId);
            bool anyStanding = false;
            for (int zi = 0; zi < zones.Length; zi++)
            {
                if ((collapsedMask & (1UL << zi)) != 0UL)
                {
                    continue;
                }
                anyStanding = true;
                ref readonly var zm = ref zones[zi];
                if (!zm.IsOverpassDeck && !zm.IsElevatedSpan)
                {
                    return false;
                }
            }
            return anyStanding;
        }

        private static void GetBuildingFloodBounds(
            in CgaBuildingMeta bm,
            float half,
            int gridRes,
            out int x0,
            out int x1,
            out int z0,
            out int z1)
        {
            // +1 cell border outside the 0.71 m ground-band envelope around the building AABB
            x0 = Math.Clamp((int)MathF.Floor(bm.BoundsMin.X - 1f + half) - 1, 0, gridRes - 1);
            x1 = Math.Clamp((int)MathF.Floor(bm.BoundsMax.X + 1f + half) + 1, 0, gridRes - 1);
            z0 = Math.Clamp((int)MathF.Floor(bm.BoundsMin.Z - 1f + half) - 1, 0, gridRes - 1);
            z1 = Math.Clamp((int)MathF.Floor(bm.BoundsMax.Z + 1f + half) + 1, 0, gridRes - 1);
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void RunBuildingEnclosedCavityFloodFillTiled(
            in CgaBuildingMeta bm,
            float half,
            int gridRes,
            ulong[]?[] cityWallTiles,
            ulong[][]? fallbackCityWallTiles,
            ulong[]?[] blockedTiles,
            ulong[]?[] interiorTiles,
            FloodFillScratch scratch,
            int clipMinGx,
            int clipMaxGx,
            int clipMinGz,
            int clipMaxGz)
        {
            GetBuildingFloodBounds(in bm, half, gridRes, out int x0, out int x1, out int z0, out int z1);
            int bw = x1 - x0 + 1;
            int bh = z1 - z0 + 1;
            if (bw < 3 || bh < 3 ||
                x1 - 1 < clipMinGx || x0 + 1 > clipMaxGx ||
                z1 - 1 < clipMinGz || z0 + 1 > clipMaxGz)
            {
                return;
            }

            int total = bw * bh;
            int minTileX = x0 / SionTileCells;
            int maxTileX = x1 / SionTileCells;
            int minTileZ = z0 / SionTileCells;
            int maxTileZ = z1 / SionTileCells;
            bool singleTile = minTileX == maxTileX && minTileZ == maxTileZ;
            if (singleTile)
            {
                int tileIdx = minTileZ * SionTileGrid + minTileX;
                ulong[] wallBits = cityWallTiles[tileIdx] ?? fallbackCityWallTiles![tileIdx];
                ulong[] intBits = interiorTiles[tileIdx]!;
                int tileBaseGx = minTileX * SionTileCells;
                int tileBaseGz = minTileZ * SionTileCells;

                int ix0 = Math.Max(x0 + 1, clipMinGx);
                int ix1 = Math.Min(x1 - 1, clipMaxGx);
                int iz0 = Math.Max(z0 + 1, clipMinGz);
                int iz1 = Math.Min(z1 - 1, clipMaxGz);
                int ilx0 = ix0 - tileBaseGx;
                int ilx1 = ix1 - tileBaseGx;
                int iw0 = ilx0 >> 6;
                int iw1 = ilx1 >> 6;
                bool anyUnfilled = false;
                for (int gz = iz0; gz <= iz1 && !anyUnfilled; gz++)
                {
                    int rowWordBase = ((gz - tileBaseGz) * SionTileCells) >> 6;
                    for (int w = iw0; w <= iw1; w++)
                    {
                        int bStart = w == iw0 ? (ilx0 & 63) : 0;
                        int bEnd = w == iw1 ? (ilx1 & 63) : 63;
                        int count = bEnd - bStart + 1;
                        ulong segMask = count == 64 ? ulong.MaxValue : (((1UL << count) - 1UL) << bStart);
                        int wIdx = rowWordBase + w;
                        if ((segMask & ~(intBits[wIdx] | wallBits[wIdx])) != 0UL)
                        {
                            anyUnfilled = true;
                            break;
                        }
                    }
                }
                if (!anyUnfilled)
                {
                    return;
                }
            }

            scratch.EnsureFloodSize(total);
            var state = scratch.Visited;
            var queue = scratch.Queue;
            Array.Clear(state, 0, total);

            for (int tz = minTileZ; tz <= maxTileZ; tz++)
            {
                int tileBaseGz = tz * SionTileCells;
                int gzStart = Math.Max(z0, tileBaseGz);
                int gzEnd = Math.Min(z1, tileBaseGz + SionTileCells - 1);
                for (int tx = minTileX; tx <= maxTileX; tx++)
                {
                    int tileIdx = tz * SionTileGrid + tx;
                    ulong[] wallBits = cityWallTiles[tileIdx] ?? fallbackCityWallTiles![tileIdx];
                    int tileBaseGx = tx * SionTileCells;
                    int gxStart = Math.Max(x0, tileBaseGx);
                    int gxEnd = Math.Min(x1, tileBaseGx + SionTileCells - 1);
                    int tlx0 = gxStart - tileBaseGx;
                    int tlx1 = gxEnd - tileBaseGx;
                    int w0 = tlx0 >> 6;
                    int w1 = tlx1 >> 6;
                    for (int gz = gzStart; gz <= gzEnd; gz++)
                    {
                        int rowL = (gz - z0) * bw - x0 + tileBaseGx;
                        int rowWordBase = ((gz - tileBaseGz) * SionTileCells) >> 6;
                        for (int w = w0; w <= w1; w++)
                        {
                            int bStart = w == w0 ? (tlx0 & 63) : 0;
                            int bEnd = w == w1 ? (tlx1 & 63) : 63;
                            int count = bEnd - bStart + 1;
                            ulong segMask = count == 64 ? ulong.MaxValue : (((1UL << count) - 1UL) << bStart);
                            ulong bits = wallBits[rowWordBase + w] & segMask;
                            if (bits == 0UL)
                            {
                                continue;
                            }
                            int wordOff = rowL + (w << 6);
                            while (bits != 0UL)
                            {
                                int bi = BitOperations.TrailingZeroCount(bits);
                                bits &= bits - 1UL;
                                state[wordOff + bi] = 1;
                            }
                        }
                    }
                }
            }

            int head = 0;
            int tail = 0;
            int botRow = bh - 1;
            int botBase = botRow * bw;
            for (int lx = 0; lx < bw; lx++)
            {
                if (state[lx] == 0)
                {
                    state[lx] = 2;
                    queue[tail++] = lx;
                }
                int botIdx = botBase + lx;
                if (state[botIdx] == 0)
                {
                    state[botIdx] = 2;
                    queue[tail++] = (botRow << 16) | lx;
                }
            }
            int rightLx = bw - 1;
            for (int lz = 1; lz < bh - 1; lz++)
            {
                int leftIdx = lz * bw;
                if (state[leftIdx] == 0)
                {
                    state[leftIdx] = 2;
                    queue[tail++] = lz << 16;
                }
                int rightIdx = leftIdx + rightLx;
                if (state[rightIdx] == 0)
                {
                    state[rightIdx] = 2;
                    queue[tail++] = (lz << 16) | rightLx;
                }
            }

            while (head < tail)
            {
                int packed = queue[head++];
                int lx = packed & 0xFFFF;
                int lz = packed >> 16;
                int lIdx = lz * bw + lx;

                if (lx > 0 && state[lIdx - 1] == 0)
                {
                    state[lIdx - 1] = 2;
                    queue[tail++] = packed - 1;
                }
                if (lx + 1 < bw && state[lIdx + 1] == 0)
                {
                    state[lIdx + 1] = 2;
                    queue[tail++] = packed + 1;
                }
                if (lz > 0 && state[lIdx - bw] == 0)
                {
                    state[lIdx - bw] = 2;
                    queue[tail++] = packed - (1 << 16);
                }
                if (lz + 1 < bh && state[lIdx + bw] == 0)
                {
                    state[lIdx + bw] = 2;
                    queue[tail++] = packed + (1 << 16);
                }
            }

            int writeGx0 = Math.Max(x0 + 1, clipMinGx);
            int writeGx1 = Math.Min(x1 - 1, clipMaxGx);
            int writeGz0 = Math.Max(z0 + 1, clipMinGz);
            int writeGz1 = Math.Min(z1 - 1, clipMaxGz);
            for (int tz = minTileZ; tz <= maxTileZ; tz++)
            {
                int tileBaseGz = tz * SionTileCells;
                int gzStart = Math.Max(writeGz0, tileBaseGz);
                int gzEnd = Math.Min(writeGz1, tileBaseGz + SionTileCells - 1);
                if (gzStart > gzEnd)
                {
                    continue;
                }
                for (int tx = minTileX; tx <= maxTileX; tx++)
                {
                    int tileBaseGx = tx * SionTileCells;
                    int gxStart = Math.Max(writeGx0, tileBaseGx);
                    int gxEnd = Math.Min(writeGx1, tileBaseGx + SionTileCells - 1);
                    if (gxStart > gxEnd)
                    {
                        continue;
                    }
                    int tileIdx = tz * SionTileGrid + tx;
                    ulong[] blkBits = blockedTiles[tileIdx]!;
                    ulong[] intBits = interiorTiles[tileIdx]!;
                    for (int gz = gzStart; gz <= gzEnd; gz++)
                    {
                        int rowL = (gz - z0) * bw - x0;
                        int rowCell = (gz - tileBaseGz) * SionTileCells - tileBaseGx;
                        for (int gx = gxStart; gx <= gxEnd; gx++)
                        {
                            if (state[rowL + gx] == 0)
                            {
                                int localIdx = rowCell + gx;
                                int word = localIdx >> 6;
                                ulong bit = 1UL << (localIdx & 63);
                                blkBits[word] |= bit;
                                intBits[word] |= bit;
                            }
                        }
                    }
                }
            }
        }

        private static void RasteriseCoverBoxesFlat(
            IReadOnlyList<ArenaBoxSpec> boxes,
            float half,
            int gridRes,
            ulong[] flatBlocked)
        {
            for (int i = 0; i < boxes.Count; i++)
            {
                var b = boxes[i];
                float minX = b.X - b.HalfX;
                float maxX = b.X + b.HalfX;
                float minZ = b.Z - b.HalfZ;
                float maxZ = b.Z + b.HalfZ;

                int gx0 = Math.Clamp((int)MathF.Floor(minX - CellHitRadiusM + half), 0, gridRes - 1);
                int gx1 = Math.Clamp((int)MathF.Floor(maxX + CellHitRadiusM + half), 0, gridRes - 1);
                int gz0 = Math.Clamp((int)MathF.Floor(minZ - CellHitRadiusM + half), 0, gridRes - 1);
                int gz1 = Math.Clamp((int)MathF.Floor(maxZ + CellHitRadiusM + half), 0, gridRes - 1);

                for (int gz = gz0; gz <= gz1; gz++)
                {
                    float cz = -half + gz + 0.5f;
                    float dz = cz < minZ ? minZ - cz : (cz > maxZ ? cz - maxZ : 0f);
                    float dzSq = dz * dz;
                    if (dzSq > CellHitRadiusSq) continue;
                    int row = gz * gridRes;
                    for (int gx = gx0; gx <= gx1; gx++)
                    {
                        float cx = -half + gx + 0.5f;
                        float dx = cx < minX ? minX - cx : (cx > maxX ? cx - maxX : 0f);
                        if (dx * dx + dzSq <= CellHitRadiusSq)
                        {
                            int idx = row + gx;
                            flatBlocked[idx >> 6] |= 1UL << (idx & 63);
                        }
                    }
                }
            }
        }

        private static void RasteriseCoverBoxesTiled(
            IReadOnlyList<ArenaBoxSpec> boxes,
            float half,
            int gridRes,
            ulong[]?[] blockedTiles,
            int clipMinGx,
            int clipMaxGx,
            int clipMinGz,
            int clipMaxGz)
        {
            for (int i = 0; i < boxes.Count; i++)
            {
                var b = boxes[i];
                float minX = b.X - b.HalfX;
                float maxX = b.X + b.HalfX;
                float minZ = b.Z - b.HalfZ;
                float maxZ = b.Z + b.HalfZ;
                int gx0 = Math.Clamp((int)MathF.Floor(minX - CellHitRadiusM + half), clipMinGx, clipMaxGx);
                int gx1 = Math.Clamp((int)MathF.Floor(maxX + CellHitRadiusM + half), clipMinGx, clipMaxGx);
                int gz0 = Math.Clamp((int)MathF.Floor(minZ - CellHitRadiusM + half), clipMinGz, clipMaxGz);
                int gz1 = Math.Clamp((int)MathF.Floor(maxZ + CellHitRadiusM + half), clipMinGz, clipMaxGz);
                for (int gz = gz0; gz <= gz1; gz++)
                {
                    float cz = -half + gz + 0.5f;
                    float dz = cz < minZ ? minZ - cz : (cz > maxZ ? cz - maxZ : 0f);
                    float dzSq = dz * dz;
                    if (dzSq > CellHitRadiusSq) continue;
                    int tz = gz / SionTileCells;
                    int rowOff = (gz - tz * SionTileCells) * SionTileCells;
                    for (int gx = gx0; gx <= gx1; gx++)
                    {
                        float cx = -half + gx + 0.5f;
                        float dx = cx < minX ? minX - cx : (cx > maxX ? cx - maxX : 0f);
                        if (dx * dx + dzSq <= CellHitRadiusSq)
                        {
                            int tx = gx / SionTileCells;
                            int tileIdx = tz * SionTileGrid + tx;
                            int localIdx = rowOff + (gx - tx * SionTileCells);
                            blockedTiles[tileIdx]![localIdx >> 6] |= 1UL << (localIdx & 63);
                        }
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static bool PointToTriClosestXZ(
            float px,
            float pz,
            in Vector3 a3,
            in Vector3 b3,
            in Vector3 c3,
            Vector2 a,
            Vector2 b,
            Vector2 c,
            out float distSq,
            out float closestY)
        {
            Vector2 p = new(px, pz);
            Vector2 ab = b - a;
            Vector2 ac = c - a;
            Vector2 ap = p - a;
            float d1 = Vector2.Dot(ab, ap);
            float d2 = Vector2.Dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f)
            {
                distSq = Vector2.DistanceSquared(p, a);
                closestY = a3.Y;
                return true;
            }

            Vector2 bp = p - b;
            float d3 = Vector2.Dot(ab, bp);
            float d4 = Vector2.Dot(ac, bp);
            if (d3 >= 0f && d4 <= d3)
            {
                distSq = Vector2.DistanceSquared(p, b);
                closestY = b3.Y;
                return true;
            }

            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f)
            {
                float v = d1 / MathF.Max(1e-12f, d1 - d3);
                distSq = Vector2.DistanceSquared(p, a + v * ab);
                closestY = a3.Y + v * (b3.Y - a3.Y);
                return true;
            }

            Vector2 cp = p - c;
            float d5 = Vector2.Dot(ab, cp);
            float d6 = Vector2.Dot(ac, cp);
            if (d6 >= 0f && d5 <= d6)
            {
                distSq = Vector2.DistanceSquared(p, c);
                closestY = c3.Y;
                return true;
            }

            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f)
            {
                float w = d2 / MathF.Max(1e-12f, d2 - d6);
                distSq = Vector2.DistanceSquared(p, a + w * ac);
                closestY = a3.Y + w * (c3.Y - a3.Y);
                return true;
            }

            float va = d3 * d6 - d5 * d4;
            if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
            {
                float w = (d4 - d3) / MathF.Max(1e-12f, (d4 - d3) + (d5 - d6));
                distSq = Vector2.DistanceSquared(p, b + w * (c - b));
                closestY = b3.Y + w * (c3.Y - b3.Y);
                return true;
            }

            float denom = va + vb + vc;
            if (denom <= 1e-12f)
            {
                distSq = 0f;
                closestY = (a3.Y + b3.Y + c3.Y) * (1f / 3f);
                return true;
            }
            float inv = 1f / denom;
            float bv = vb * inv;
            float cw = vc * inv;
            float au = 1f - bv - cw;
            distSq = 0f;
            closestY = au * a3.Y + bv * b3.Y + cw * c3.Y;
            return true;
        }

        private sealed class FloodFillScratch
        {
            public byte[] Visited = Array.Empty<byte>();
            public int[] Queue = Array.Empty<int>();

            public void EnsureFloodSize(int size)
            {
                if (Visited.Length < size)
                {
                    int cap = Math.Max(size, Visited.Length == 0 ? 4096 : Visited.Length * 2);
                    Visited = new byte[cap];
                    Queue = new int[cap];
                }
            }
        }
    }
}
