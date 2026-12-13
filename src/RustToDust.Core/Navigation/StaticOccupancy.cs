using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RustToDust.Core.Navigation
{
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

        private sealed class PristineRaster
        {
            public readonly string Fingerprint;
            public readonly float HalfExtent;
            public readonly int GridRes;
            public readonly bool IsTiledSion;
            public readonly ulong[][]? BlockedTiles;
            public readonly ulong[][]? InteriorTiles;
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
                FlatBlocked = flatBlocked;
                FlatInterior = flatInterior;
                BuildMs = buildMs;
                Breakdown = breakdown;
            }
        }

        private static readonly object PristineCacheLock = new();
        private static readonly Dictionary<string, PristineRaster> PristineCache = new(StringComparer.Ordinal);
        private static readonly Queue<string> PristineInsertionOrder = new();

        private readonly PristineRaster _pristine;
        private readonly ulong[]?[] _overlayBlocked;
        private readonly ulong[]?[] _overlayInterior;
        private readonly int[] _tileVersions;
        private readonly int[] _lastCityTileVers;
        private readonly int[] _lastTreeTileVers;
        private readonly int[] _lastFloodlightTileVers;
        private readonly bool[] _dirtyTilesScratch;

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
                _tileVersions = new int[SionTileCount];
                Array.Fill(_tileVersions, 1);
                _dirtyTilesScratch = new bool[SionTileCount];

                _lastCityTileVers = state.SionCity is { } city
                    ? (int[])city.TileColVersions.Clone()
                    : Array.Empty<int>();
                _lastTreeTileVers = state.SionTrees is { } trees
                    ? (int[])trees.TileColVersions.Clone()
                    : Array.Empty<int>();
                _lastFloodlightTileVers = state.SionFloodlights is { } fl
                    ? (int[])fl.TileColVersions.Clone()
                    : Array.Empty<int>();
            }
            else
            {
                _overlayBlocked = Array.Empty<ulong[]>();
                _overlayInterior = Array.Empty<ulong[]>();
                _tileVersions = Array.Empty<int>();
                _dirtyTilesScratch = Array.Empty<bool>();
                _lastCityTileVers = Array.Empty<int>();
                _lastTreeTileVers = Array.Empty<int>();
                _lastFloodlightTileVers = Array.Empty<int>();
            }
        }

        public float HalfExtent { get; }
        public int GridRes { get; }
        public bool IsTiledSion { get; }
        public int Version { get; private set; }
        public double PristineBuildMs { get; }
        public bool PristineBuiltByThisInstance { get; }
        public string PristineBreakdown => _pristine.Breakdown;

        public bool SharesPristineWith(StaticOccupancy other) =>
            other is not null && ReferenceEquals(_pristine, other._pristine);

        public int GetTileVersion(int tileIdx) =>
            (uint)tileIdx < (uint)_tileVersions.Length ? _tileVersions[tileIdx] : 1;

        public static StaticOccupancy BuildOrSharePristine(MatchState state)
        {
            ArgumentNullException.ThrowIfNull(state);

            string fp = state.MapKind == ArenaMapKind.Sion && state.SionMap is not null
                ? state.SionMap.AssetFingerprint
                : $"desert:{state.Seed}:{state.Terrain.MapHalfExtent:F1}";

            PristineRaster? cached;
            lock (PristineCacheLock)
            {
                PristineCache.TryGetValue(fp, out cached);
            }

            if (cached is not null)
            {
                return new StaticOccupancy(cached, state, pristineBuiltHere: false);
            }

            var built = BuildPristineRaster(fp, state);
            bool builtHere = true;
            lock (PristineCacheLock)
            {
                if (PristineCache.TryGetValue(fp, out var existing))
                {
                    built = existing;
                    builtHere = false;
                }
                else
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
            }

            return new StaticOccupancy(built, state, pristineBuiltHere: builtHere);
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

        public bool Refresh(MatchState state)
        {
            ArgumentNullException.ThrowIfNull(state);
            if (!IsTiledSion)
            {
                return false;
            }

            Array.Clear(_dirtyTilesScratch);
            bool anySourceChanged = false;

            if (state.SionCity is { } city && _lastCityTileVers.Length == SionTileCount)
            {
                var curVers = city.TileColVersions;
                for (int st = 0; st < SionTileCount; st++)
                {
                    int cur = curVers[st];
                    if (cur != _lastCityTileVers[st])
                    {
                        _lastCityTileVers[st] = cur;
                        anySourceChanged = true;
                        MarkOverlappingCellTilesForCitySource(city, st);
                    }
                }
            }

            if (state.SionTrees is { } trees && _lastTreeTileVers.Length == SionTileCount)
            {
                var curVers = trees.TileColVersions;
                for (int st = 0; st < SionTileCount; st++)
                {
                    int cur = curVers[st];
                    if (cur != _lastTreeTileVers[st])
                    {
                        _lastTreeTileVers[st] = cur;
                        anySourceChanged = true;
                        MarkCellTileWithBorder(st, marginMeters: 4f);
                    }
                }
            }

            if (state.SionFloodlights is { } fl && _lastFloodlightTileVers.Length == SionTileCount)
            {
                var curVers = fl.TileColVersions;
                for (int st = 0; st < SionTileCount; st++)
                {
                    int cur = curVers[st];
                    if (cur != _lastFloodlightTileVers[st])
                    {
                        _lastFloodlightTileVers[st] = cur;
                        anySourceChanged = true;
                        MarkCellTileWithBorder(st, marginMeters: 4f);
                    }
                }
            }

            if (!anySourceChanged)
            {
                return false;
            }

            var verts = new List<Vector3>(4096);
            var colIndices = new List<int>(8192);
            var intIndices = new List<int>(4096);
            var plinthIndices = new List<int>(1024);
            var bfsScratch = new FloodFillScratch();
            var cityWallTile = new ulong[SionTileUlongCount];

            bool anyUpdated = false;
            for (int ct = 0; ct < SionTileCount; ct++)
            {
                if (!_dirtyTilesScratch[ct])
                {
                    continue;
                }

                var blockedTile = _overlayBlocked[ct] ??= new ulong[SionTileUlongCount];
                var interiorTile = _overlayInterior[ct] ??= new ulong[SionTileUlongCount];
                Array.Clear(blockedTile);
                Array.Clear(interiorTile);
                Array.Clear(cityWallTile);

                RasteriseSionCellTile(
                    state,
                    ct % SionTileGrid,
                    ct / SionTileGrid,
                    blockedTile,
                    interiorTile,
                    cityWallTile,
                    verts,
                    colIndices,
                    intIndices,
                    plinthIndices,
                    bfsScratch);

                Version++;
                _tileVersions[ct] = Version;
                anyUpdated = true;
            }

            return anyUpdated;
        }

        private void MarkOverlappingCellTilesForCitySource(SionCityDestructionState city, int sourceTileIdx)
        {
            int stx = sourceTileIdx % SionTileGrid;
            int stz = sourceTileIdx / SionTileGrid;
            _dirtyTilesScratch[sourceTileIdx] = true;

            if (!city.TryGetTileWorldBounds(stx, stz, out Vector3 bMin, out Vector3 bMax))
            {
                return;
            }

            const float pad = 2f;
            int minTx = Math.Clamp((int)MathF.Floor((bMin.X - pad + HalfExtent) / SionCityCatalog.TileSizeMeters), 0, SionTileGrid - 1);
            int maxTx = Math.Clamp((int)MathF.Floor((bMax.X + pad + HalfExtent) / SionCityCatalog.TileSizeMeters), 0, SionTileGrid - 1);
            int minTz = Math.Clamp((int)MathF.Floor((bMin.Z - pad + HalfExtent) / SionCityCatalog.TileSizeMeters), 0, SionTileGrid - 1);
            int maxTz = Math.Clamp((int)MathF.Floor((bMax.Z + pad + HalfExtent) / SionCityCatalog.TileSizeMeters), 0, SionTileGrid - 1);

            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    _dirtyTilesScratch[tz * SionTileGrid + tx] = true;
                }
            }
        }

        private void MarkCellTileWithBorder(int sourceTileIdx, float marginMeters)
        {
            int stx = sourceTileIdx % SionTileGrid;
            int stz = sourceTileIdx / SionTileGrid;
            float tileMinX = -HalfExtent + stx * SionCityCatalog.TileSizeMeters;
            float tileMaxX = tileMinX + SionCityCatalog.TileSizeMeters;
            float tileMinZ = -HalfExtent + stz * SionCityCatalog.TileSizeMeters;
            float tileMaxZ = tileMinZ + SionCityCatalog.TileSizeMeters;

            int minTx = Math.Clamp((int)MathF.Floor((tileMinX - marginMeters + HalfExtent) / SionCityCatalog.TileSizeMeters), 0, SionTileGrid - 1);
            int maxTx = Math.Clamp((int)MathF.Floor((tileMaxX + marginMeters + HalfExtent) / SionCityCatalog.TileSizeMeters), 0, SionTileGrid - 1);
            int minTz = Math.Clamp((int)MathF.Floor((tileMinZ - marginMeters + HalfExtent) / SionCityCatalog.TileSizeMeters), 0, SionTileGrid - 1);
            int maxTz = Math.Clamp((int)MathF.Floor((tileMaxZ + marginMeters + HalfExtent) / SionCityCatalog.TileSizeMeters), 0, SionTileGrid - 1);

            for (int tz = minTz; tz <= maxTz; tz++)
            {
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    _dirtyTilesScratch[tz * SionTileGrid + tx] = true;
                }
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

        private static PristineRaster BuildPristineRaster(string fingerprint, MatchState state)
        {
            long t0 = Stopwatch.GetTimestamp();
            float half = state.Terrain.MapHalfExtent;
            int gridRes = (int)MathF.Ceiling(half * 2f);
            bool isTiledSion = state.MapKind == ArenaMapKind.Sion &&
                               state.SionCity is not null &&
                               gridRes == SionTileGrid * SionTileCells;

            if (!isTiledSion)
            {
                int bitCount = gridRes * gridRes;
                int ulongCount = (bitCount + 63) >> 6;
                var flatBlocked = new ulong[ulongCount];
                var flatInterior = new ulong[ulongCount];
                RasteriseCoverBoxesFlat(state.ArenaCoverBoxes, half, gridRes, flatBlocked);
                double ms = (Stopwatch.GetTimestamp() - t0) * (1000.0 / Stopwatch.Frequency);
                return new PristineRaster(fingerprint, half, gridRes, false, null, null, flatBlocked, flatInterior, ms);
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

            var terrain = state.Terrain;
            var city = state.SionCity!;
            var catalog = city.Catalog;
            var streets = state.SionMap?.Streets;
            var trees = state.SionTrees;
            var floodlights = state.SionFloodlights;

            var terrainCache = new float[gridRes * gridRes];
            Array.Fill(terrainCache, float.NaN);
            ComputeBlock4TerrainMinMax(terrain, terrainCache, half, gridRes, out float[] blockMinY, out float[] blockMaxY, out int blockGrid);
            double minMaxMs = (Stopwatch.GetTimestamp() - t0) * (1000.0 / Stopwatch.Frequency);

            var colVerts = new List<Vector3>(8192);
            var colIndices = new List<int>(16384);
            var intIndices = new List<int>(16384);
            var plinthIndices = new List<int>(4096);
            long meshTicks = 0, cityBandTicks = 0, interiorTicks = 0, streetTicks = 0, treeTicks = 0, flTicks = 0;

            // Pass 1: rasterise every tile's collision meshes across the whole tiled grid
            // (handling overhanging buildings cleanly across tile borders).
            for (int tz = 0; tz < SionTileGrid; tz++)
            {
                for (int tx = 0; tx < SionTileGrid; tx++)
                {
                    long ts0 = Stopwatch.GetTimestamp();
                    catalog.BuildTileCollisionAndInteriorMeshes(tx, tz, null, colVerts, colIndices, intIndices, destructionState: null, outPlinthIndices: plinthIndices);
                    long ts1 = Stopwatch.GetTimestamp();
                    meshTicks += ts1 - ts0;

                    // 1a. City ground-band collision mesh (walls + ground colliders)
                    RasteriseGroundBandTrianglesTiled(
                        colVerts, colIndices, terrain, terrainCache, half, gridRes,
                        blockedTiles, cityWallTiles,
                        blockMinY, blockMaxY, blockGrid,
                        clipMinGx: 0, clipMaxGx: gridRes - 1, clipMinGz: 0, clipMaxGz: gridRes - 1);
                    long ts2 = Stopwatch.GetTimestamp();
                    cityBandTicks += ts2 - ts1;

                    // 1b. City non-overpass building-interior zones (FloorSlab, InteriorCore, RoofSegment at -1.0m; Plinth above +0.4m)
                    RasteriseBuildingInteriorTrianglesTiled(
                        colVerts, intIndices, terrain, terrainCache, half, gridRes,
                        blockedTiles, interiorTiles, blockMinY, blockMaxY, blockGrid,
                        InteriorMinOffsetM,
                        clipMinGx: 0, clipMaxGx: gridRes - 1, clipMinGz: 0, clipMaxGz: gridRes - 1);
                    if (plinthIndices.Count > 0)
                    {
                        RasteriseBuildingInteriorTrianglesTiled(
                            colVerts, plinthIndices, terrain, terrainCache, half, gridRes,
                            blockedTiles, interiorTiles, blockMinY, blockMaxY, blockGrid,
                            GroundBandMinOffsetM,
                            clipMinGx: 0, clipMaxGx: gridRes - 1, clipMinGz: 0, clipMaxGz: gridRes - 1);
                    }
                    long ts3 = Stopwatch.GetTimestamp();
                    interiorTicks += ts3 - ts2;

                    // 1c. Street ground-band collision mesh (vertical curbs/walls/parapets only; skip flat road decks)
                    if (streets is not null && streets.BuildTileCollisionMesh(tx, tz, colVerts, colIndices))
                    {
                        RasteriseStreetGroundBandTrianglesTiled(
                            colVerts, colIndices, terrain, terrainCache, half, gridRes,
                            blockedTiles, blockMinY, blockMaxY, blockGrid,
                            clipMinGx: 0, clipMaxGx: gridRes - 1, clipMinGz: 0, clipMaxGz: gridRes - 1);
                    }
                    long ts4 = Stopwatch.GetTimestamp();
                    streetTicks += ts4 - ts3;

                    // 1d. Non-trampleable tree trunks
                    if (trees is not null && trees.BuildTileNonTrampleableTrunkCollisionMesh(tx, tz, colVerts, colIndices))
                    {
                        RasteriseGroundBandTrianglesTiled(
                            colVerts, colIndices, terrain, terrainCache, half, gridRes,
                            blockedTiles, secondTiles: null,
                            blockMinY, blockMaxY, blockGrid,
                            clipMinGx: 0, clipMaxGx: gridRes - 1, clipMinGz: 0, clipMaxGz: gridRes - 1);
                    }
                    long ts5 = Stopwatch.GetTimestamp();
                    treeTicks += ts5 - ts4;

                    // 1e. Floodlight towers
                    if (floodlights is not null && floodlights.BuildTileCollisionMesh(tx, tz, colVerts, colIndices))
                    {
                        RasteriseGroundBandTrianglesTiled(
                            colVerts, colIndices, terrain, terrainCache, half, gridRes,
                            blockedTiles, secondTiles: null,
                            blockMinY, blockMaxY, blockGrid,
                            clipMinGx: 0, clipMaxGx: gridRes - 1, clipMinGz: 0, clipMaxGz: gridRes - 1);
                    }
                    flTicks += Stopwatch.GetTimestamp() - ts5;
                }
            }

            // Pass 2: per-building 2D enclosed-cavity flood fill on the 1 m city-wall mask
            // within each building's AABB (+1 cell border).
            long bfs0 = Stopwatch.GetTimestamp();
            var bfsScratch = new FloodFillScratch();
            var buildings = catalog.Buildings;
            for (int bId = 0; bId < buildings.Count; bId++)
            {
                var bm = buildings[bId];
                if (IsAllOverpassOrElevated(catalog, (ushort)bId, collapsedMask: 0UL))
                {
                    continue;
                }
                RunBuildingEnclosedCavityFloodFillTiled(
                    in bm, half, gridRes,
                    cityWallTiles, blockedTiles, interiorTiles,
                    bfsScratch,
                    clipMinGx: 0, clipMaxGx: gridRes - 1, clipMinGz: 0, clipMaxGz: gridRes - 1);
            }
            double bfsMs = (Stopwatch.GetTimestamp() - bfs0) * (1000.0 / Stopwatch.Frequency);

            // Cover boxes (usually empty on Sion, kept for parity if ever populated)
            if (state.ArenaCoverBoxes.Count > 0)
            {
                RasteriseCoverBoxesTiled(state.ArenaCoverBoxes, half, gridRes, blockedTiles, 0, gridRes - 1, 0, gridRes - 1);
            }

            double tickToMs = 1000.0 / Stopwatch.Frequency;
            double buildMs = (Stopwatch.GetTimestamp() - t0) * tickToMs;
            string breakdown =
                $"minMax={minMaxMs:F0}ms mesh={meshTicks * tickToMs:F0}ms cityBand={cityBandTicks * tickToMs:F0}ms " +
                $"interior={interiorTicks * tickToMs:F0}ms street={streetTicks * tickToMs:F0}ms " +
                $"tree={treeTicks * tickToMs:F0}ms fl={flTicks * tickToMs:F0}ms bfs={bfsMs:F0}ms";
            return new PristineRaster(fingerprint, half, gridRes, true, blockedTiles, interiorTiles, null, null, buildMs, breakdown);
        }

        private void RasteriseSionCellTile(
            MatchState state,
            int targetTx,
            int targetTz,
            ulong[] targetBlockedTile,
            ulong[] targetInteriorTile,
            ulong[] cityWallTile,
            List<Vector3> verts,
            List<int> colIndices,
            List<int> intIndices,
            List<int> plinthIndices,
            FloodFillScratch bfsScratch)
        {
            var terrain = state.Terrain;
            var city = state.SionCity;
            var catalog = city?.Catalog;
            var streets = state.SionMap?.Streets;
            var trees = state.SionTrees;
            var floodlights = state.SionFloodlights;

            int clipMinGx = targetTx * SionTileCells;
            int clipMaxGx = clipMinGx + SionTileCells - 1;
            int clipMinGz = targetTz * SionTileCells;
            int clipMaxGz = clipMinGz + SionTileCells - 1;

            float targetMinX = -HalfExtent + clipMinGx;
            float targetMaxX = targetMinX + SionTileCells;
            float targetMinZ = -HalfExtent + clipMinGz;
            float targetMaxZ = targetMinZ + SionTileCells;

            // Collect city source tiles that may overlap target cell-tile (targetTx, targetTz).
            int minNeighborTx = Math.Max(0, targetTx - 1);
            int maxNeighborTx = Math.Min(SionTileGrid - 1, targetTx + 1);
            int minNeighborTz = Math.Max(0, targetTz - 1);
            int maxNeighborTz = Math.Min(SionTileGrid - 1, targetTz + 1);

            if (city is not null && catalog is not null)
            {
                // For enclosed-cavity flood fill of buildings overlapping target tile, we need cityWall
                // over the union of those overlapping buildings' AABBs (+1 border).
                int wallMinGx = clipMinGx;
                int wallMaxGx = clipMaxGx;
                int wallMinGz = clipMinGz;
                int wallMaxGz = clipMaxGz;

                var overlappingBuildings = new List<ushort>(32);
                for (int stz = 0; stz < SionTileGrid; stz++)
                {
                    for (int stx = 0; stx < SionTileGrid; stx++)
                    {
                        if (!city.TryGetTileWorldBounds(stx, stz, out Vector3 tMin, out Vector3 tMax))
                        {
                            continue;
                        }
                        if (tMax.X + 2f < targetMinX || tMin.X - 2f > targetMaxX ||
                            tMax.Z + 2f < targetMinZ || tMin.Z - 2f > targetMaxZ)
                        {
                            continue;
                        }

                        var bIds = catalog.GetBuildingIdsForTile(stx, stz);
                        for (int bi = 0; bi < bIds.Count; bi++)
                        {
                            ushort bId = (ushort)bIds[bi];
                            var bm = catalog.Buildings[bId];
                            if (bm.BoundsMax.X + 2f < targetMinX || bm.BoundsMin.X - 2f > targetMaxX ||
                                bm.BoundsMax.Z + 2f < targetMinZ || bm.BoundsMin.Z - 2f > targetMaxZ)
                            {
                                continue;
                            }
                            ulong collapsed = city.GetCollapsedMask(bId);
                            ulong allMask = bm.ZoneCount == 64 ? ulong.MaxValue : ((1UL << bm.ZoneCount) - 1UL);
                            if ((collapsed & allMask) == allMask || IsAllOverpassOrElevated(catalog, bId, collapsed))
                            {
                                continue;
                            }
                            overlappingBuildings.Add(bId);
                            GetBuildingFloodBounds(in bm, HalfExtent, GridRes, out int bx0, out int bx1, out int bz0, out int bz1);
                            if (bx0 < wallMinGx) wallMinGx = bx0;
                            if (bx1 > wallMaxGx) wallMaxGx = bx1;
                            if (bz0 < wallMinGz) wallMinGz = bz0;
                            if (bz1 > wallMaxGz) wallMaxGz = bz1;
                        }
                    }
                }

                int wallW = wallMaxGx - wallMinGx + 1;
                int wallH = wallMaxGz - wallMinGz + 1;
                bfsScratch.EnsureCityWallScratch(wallW * wallH);
                var wallScratch = bfsScratch.CityWallScratch;
                Array.Clear(wallScratch, 0, wallW * wallH);

                for (int stz = 0; stz < SionTileGrid; stz++)
                {
                    for (int stx = 0; stx < SionTileGrid; stx++)
                    {
                        if (!city.TryGetTileWorldBounds(stx, stz, out Vector3 tMin, out Vector3 tMax))
                        {
                            continue;
                        }
                        if (tMax.X + 2f < -HalfExtent + wallMinGx || tMin.X - 2f > -HalfExtent + wallMaxGx + 1 ||
                            tMax.Z + 2f < -HalfExtent + wallMinGz || tMin.Z - 2f > -HalfExtent + wallMaxGz + 1)
                        {
                            continue;
                        }

                        bool overlapsTarget = !(tMax.X + 2f < targetMinX || tMin.X - 2f > targetMaxX ||
                                                tMax.Z + 2f < targetMinZ || tMin.Z - 2f > targetMaxZ);
                        if (overlapsTarget)
                        {
                            catalog.BuildTileCollisionAndInteriorMeshes(stx, stz, city.GetCollapsedMask, verts, colIndices, intIndices, destructionState: city, outPlinthIndices: plinthIndices);
                            RasteriseGroundBandTrianglesLocal(
                                verts, colIndices, terrain, HalfExtent,
                                wallMinGx, wallMaxGx, wallMinGz, wallMaxGz,
                                clipMinGx, clipMaxGx, clipMinGz, clipMaxGz,
                                targetBlockedTile, wallScratch, wallW);
                            RasteriseBuildingInteriorTrianglesSingleTile(
                                verts, intIndices, terrain, HalfExtent,
                                InteriorMinOffsetM,
                                clipMinGx, clipMaxGx, clipMinGz, clipMaxGz,
                                targetBlockedTile, targetInteriorTile);
                            if (plinthIndices.Count > 0)
                            {
                                RasteriseBuildingInteriorTrianglesSingleTile(
                                    verts, plinthIndices, terrain, HalfExtent,
                                    GroundBandMinOffsetM,
                                    clipMinGx, clipMaxGx, clipMinGz, clipMaxGz,
                                    targetBlockedTile, targetInteriorTile);
                            }
                        }
                        else
                        {
                            catalog.BuildTileCollisionMesh(stx, stz, city.GetCollapsedMask, verts, colIndices, destructionState: city);
                            RasteriseGroundBandTrianglesLocal(
                                verts, colIndices, terrain, HalfExtent,
                                wallMinGx, wallMaxGx, wallMinGz, wallMaxGz,
                                clipMinGx, clipMaxGx, clipMinGz, clipMaxGz,
                                targetBlockedTile, wallScratch, wallW);
                        }
                    }
                }

                for (int bi = 0; bi < overlappingBuildings.Count; bi++)
                {
                    var bm = catalog.Buildings[overlappingBuildings[bi]];
                    RunBuildingEnclosedCavityFloodFillLocal(
                        in bm, HalfExtent, GridRes,
                        wallScratch, wallMinGx, wallMinGz, wallW, wallH,
                        clipMinGx, clipMaxGx, clipMinGz, clipMaxGz,
                        targetBlockedTile, targetInteriorTile, bfsScratch);
                }
            }

            // Streets, non-trampleable trees, floodlights within 3x3 neighborhood clipped to target tile
            for (int ntz = minNeighborTz; ntz <= maxNeighborTz; ntz++)
            {
                for (int ntx = minNeighborTx; ntx <= maxNeighborTx; ntx++)
                {
                    if (streets is not null && streets.BuildTileCollisionMesh(ntx, ntz, verts, colIndices))
                    {
                        RasteriseStreetGroundBandTrianglesSingleTile(
                            verts, colIndices, terrain, HalfExtent,
                            clipMinGx, clipMaxGx, clipMinGz, clipMaxGz,
                            targetBlockedTile);
                    }

                    if (trees is not null && trees.BuildTileNonTrampleableTrunkCollisionMesh(ntx, ntz, verts, colIndices))
                    {
                        RasteriseGroundBandTrianglesLocal(
                            verts, colIndices, terrain, HalfExtent,
                            clipMinGx, clipMaxGx, clipMinGz, clipMaxGz,
                            clipMinGx, clipMaxGx, clipMinGz, clipMaxGz,
                            targetBlockedTile, wallScratch: null, wallW: 0);
                    }

                    if (floodlights is not null && floodlights.BuildTileCollisionMesh(ntx, ntz, verts, colIndices))
                    {
                        RasteriseGroundBandTrianglesLocal(
                            verts, colIndices, terrain, HalfExtent,
                            clipMinGx, clipMaxGx, clipMinGz, clipMaxGz,
                            clipMinGx, clipMaxGx, clipMinGz, clipMaxGz,
                            targetBlockedTile, wallScratch: null, wallW: 0);
                    }
                }
            }

            if (state.ArenaCoverBoxes.Count > 0)
            {
                for (int i = 0; i < state.ArenaCoverBoxes.Count; i++)
                {
                    var b = state.ArenaCoverBoxes[i];
                    RasteriseBoxSingleTile(
                        b.X - b.HalfX, b.X + b.HalfX, b.Z - b.HalfZ, b.Z + b.HalfZ,
                        HalfExtent, clipMinGx, clipMaxGx, clipMinGz, clipMaxGz, targetBlockedTile);
                }
            }
        }

        private static void ComputeBlock4TerrainMinMax(
            TerrainField terrain,
            float[] terrainCache,
            float half,
            int gridRes,
            out float[] minY,
            out float[] maxY,
            out int blockGrid)
        {
            blockGrid = gridRes >> 2; // 768 for 3072
            int sampleGrid = blockGrid + 1;
            var samples = new float[sampleGrid * sampleGrid];
            for (int sz = 0; sz < sampleGrid; sz++)
            {
                int gz = Math.Min(sz << 2, gridRes - 1);
                float wz = -half + gz + 0.5f;
                int sRow = sz * sampleGrid;
                int cRow = gz * gridRes;
                for (int sx = 0; sx < sampleGrid; sx++)
                {
                    int gx = Math.Min(sx << 2, gridRes - 1);
                    float h = terrain.SampleHeight(-half + gx + 0.5f, wz);
                    samples[sRow + sx] = h;
                    terrainCache[cRow + gx] = h;
                }
            }

            int count = blockGrid * blockGrid;
            minY = new float[count];
            maxY = new float[count];
            for (int bz = 0; bz < blockGrid; bz++)
            {
                int s0 = bz * sampleGrid;
                int s1 = s0 + sampleGrid;
                int bRow = bz * blockGrid;
                for (int bx = 0; bx < blockGrid; bx++)
                {
                    float h00 = samples[s0 + bx];
                    float h10 = samples[s0 + bx + 1];
                    float h01 = samples[s1 + bx];
                    float h11 = samples[s1 + bx + 1];
                    float bMin = MathF.Min(MathF.Min(h00, h10), MathF.Min(h01, h11));
                    float bMax = MathF.Max(MathF.Max(h00, h10), MathF.Max(h01, h11));
                    float pad = MathF.Min(0.75f, 0.25f + 0.5f * (bMax - bMin));
                    minY[bRow + bx] = bMin - pad;
                    maxY[bRow + bx] = bMax + pad;
                }
            }
        }

        private static float SampleTerrainCached(TerrainField terrain, float[] cache, int gridRes, int gx, int gz, float cx, float cz)
        {
            int idx = gz * gridRes + gx;
            float cached = cache[idx];
            if (!float.IsNaN(cached))
            {
                return cached;
            }
            float h = terrain.SampleHeight(cx, cz);
            cache[idx] = h;
            return h;
        }

        private readonly struct TriHit2D
        {
            public readonly bool IsSegment;
            public readonly float Ax, Az, Abx, Abz, InvAb, T1;
            public readonly float Bx, Bz, Bcx, Bcz, InvBc, T2;
            public readonly float Cx, Cz, Cax, Caz, InvCa, T3;

            private TriHit2D(
                bool isSegment,
                float ax, float az, float abx, float abz, float invAb, float t1,
                float bx, float bz, float bcx, float bcz, float invBc, float t2,
                float cx, float cz, float cax, float caz, float invCa, float t3)
            {
                IsSegment = isSegment;
                Ax = ax; Az = az; Abx = abx; Abz = abz; InvAb = invAb; T1 = t1;
                Bx = bx; Bz = bz; Bcx = bcx; Bcz = bcz; InvBc = invBc; T2 = t2;
                Cx = cx; Cz = cz; Cax = cax; Caz = caz; InvCa = invCa; T3 = t3;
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
                    float thresh = l2 > 1e-8f ? CellHitRadiusM * MathF.Sqrt(l2) : 0f;
                    return new TriHit2D(true, sx, sz, vx, vz, inv, thresh, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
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
                return new TriHit2D(
                    false,
                    a.X, a.Z, abx, abz, abL2 > 1e-8f ? 1f / abL2 : 0f, CellHitRadiusM * MathF.Sqrt(abL2),
                    b.X, b.Z, bcx, bcz, bcL2 > 1e-8f ? 1f / bcL2 : 0f, CellHitRadiusM * MathF.Sqrt(bcL2),
                    c.X, c.Z, cax, caz, caL2 > 1e-8f ? 1f / caL2 : 0f, CellHitRadiusM * MathF.Sqrt(caL2));
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool ContainsOrNear(float px, float pz)
            {
                if (IsSegment)
                {
                    float cross = Abx * (pz - Az) - Abz * (px - Ax);
                    if (MathF.Abs(cross) > T1)
                    {
                        return false;
                    }
                    float u = InvAb > 0f ? Math.Clamp(((px - Ax) * Abx + (pz - Az) * Abz) * InvAb, 0f, 1f) : 0f;
                    float dx = px - (Ax + Abx * u);
                    float dz = pz - (Az + Abz * u);
                    return dx * dx + dz * dz <= CellHitRadiusSq;
                }

                float e1 = Abx * (pz - Az) - Abz * (px - Ax);
                if (e1 < -T1) return false;
                float e2 = Bcx * (pz - Bz) - Bcz * (px - Bx);
                if (e2 < -T2) return false;
                float e3 = Cax * (pz - Cz) - Caz * (px - Cx);
                if (e3 < -T3) return false;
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
        }

        private static void RasteriseGroundBandTrianglesTiled(
            List<Vector3> verts,
            List<int> indices,
            TerrainField terrain,
            float[] terrainCache,
            float half,
            int gridRes,
            ulong[][] blockedTiles,
            ulong[][]? secondTiles,
            float[] blockMinY,
            float[] blockMaxY,
            int blockGrid,
            int clipMinGx,
            int clipMaxGx,
            int clipMinGz,
            int clipMaxGz)
        {
            ulong[][] checkSkipTiles = secondTiles ?? blockedTiles;
            ReadOnlySpan<Vector3> vSpan = CollectionsMarshal.AsSpan(verts);
            ReadOnlySpan<int> iSpan = CollectionsMarshal.AsSpan(indices);

            for (int i = 0; i + 2 < iSpan.Length; i += 3)
            {
                Vector3 a = vSpan[iSpan[i]];
                Vector3 b = vSpan[iSpan[i + 1]];
                Vector3 c = vSpan[iSpan[i + 2]];

                float triMinY = MathF.Min(a.Y, MathF.Min(b.Y, c.Y));
                float triMaxY = MathF.Max(a.Y, MathF.Max(b.Y, c.Y));
                float triMinX = MathF.Min(a.X, MathF.Min(b.X, c.X));
                float triMaxX = MathF.Max(a.X, MathF.Max(b.X, c.X));
                float triMinZ = MathF.Min(a.Z, MathF.Min(b.Z, c.Z));
                float triMaxZ = MathF.Max(a.Z, MathF.Max(b.Z, c.Z));

                int gx0 = Math.Clamp((int)MathF.Floor(triMinX - CellHitRadiusM + half), clipMinGx, clipMaxGx);
                int gx1 = Math.Clamp((int)MathF.Floor(triMaxX + CellHitRadiusM + half), clipMinGx, clipMaxGx);
                int gz0 = Math.Clamp((int)MathF.Floor(triMinZ - CellHitRadiusM + half), clipMinGz, clipMaxGz);
                int gz1 = Math.Clamp((int)MathF.Floor(triMaxZ + CellHitRadiusM + half), clipMinGz, clipMaxGz);
                if (gx0 > gx1 || gz0 > gz1)
                {
                    continue;
                }

                int bx0 = Math.Min(gx0 >> 2, blockGrid - 1), bx1 = Math.Min(gx1 >> 2, blockGrid - 1);
                int bz0 = Math.Min(gz0 >> 2, blockGrid - 1), bz1 = Math.Min(gz1 >> 2, blockGrid - 1);
                float regMinY = float.PositiveInfinity;
                float regMaxY = float.NegativeInfinity;
                if (bx0 == bx1 && bz0 == bz1)
                {
                    int bIdx = bz0 * blockGrid + bx0;
                    regMinY = blockMinY[bIdx];
                    regMaxY = blockMaxY[bIdx];
                }
                else
                {
                    for (int bz = bz0; bz <= bz1; bz++)
                    {
                        int row = bz * blockGrid;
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
                bool alwaysInBand = triMinY >= regMaxY + GroundBandMinOffsetM &&
                                    triMaxY <= regMinY + GroundBandMaxOffsetM;

                Vector3 cross = Vector3.Cross(b - a, c - a);
                float crossLen = cross.Length();
                bool isFlat = crossLen > 1e-6f && MathF.Abs(cross.Y) >= 0.7f * crossLen;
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
                        ulong[] blkArr = blockedTiles[tileIdx];
                        ulong[]? secArr = secondTiles?[tileIdx];
                        ulong[] skipArr = checkSkipTiles[tileIdx];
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
                                if (!tri.ContainsOrNear(cx, cz))
                                {
                                    continue;
                                }
                                if (!alwaysInBand)
                                {
                                    float g = SampleTerrainCached(terrain, terrainCache, gridRes, gx, gz, cx, cz);
                                    if (triMaxY < g + GroundBandMinOffsetM || triMinY > g + GroundBandMaxOffsetM)
                                    {
                                        continue;
                                    }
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
                                if ((checkSkipTiles[tileIdx][word] & bit) != 0)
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
                                    float g = SampleTerrainCached(terrain, terrainCache, gridRes, gx, gz, cx, cz);
                                    if (triMaxY < g + GroundBandMinOffsetM || triMinY > g + GroundBandMaxOffsetM)
                                    {
                                        continue;
                                    }
                                }

                                blockedTiles[tileIdx][word] |= bit;
                                if (secondTiles is not null) secondTiles[tileIdx][word] |= bit;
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
                        ulong[] blkArr = blockedTiles[tileIdx];
                        ulong[]? secArr = secondTiles?[tileIdx];
                        ulong[] skipArr = checkSkipTiles[tileIdx];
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
                                float g = SampleTerrainCached(terrain, terrainCache, gridRes, gx, gz, cx, cz);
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
                                if ((checkSkipTiles[tileIdx][word] & bit) != 0)
                                {
                                    continue;
                                }

                                float cx = -half + gx + 0.5f;
                                if (!PointToTriClosestXZ(cx, cz, a, b, c, a2, b2, c2, out float distSq, out float triYAtClosest) ||
                                    distSq > CellHitRadiusSq)
                                {
                                    continue;
                                }
                                float g = SampleTerrainCached(terrain, terrainCache, gridRes, gx, gz, cx, cz);
                                if (triYAtClosest < g + GroundBandMinOffsetM || triYAtClosest > g + GroundBandMaxOffsetM)
                                {
                                    continue;
                                }

                                blockedTiles[tileIdx][word] |= bit;
                                if (secondTiles is not null) secondTiles[tileIdx][word] |= bit;
                            }
                        }
                    }
                }
            }
        }

        private static void RasteriseStreetGroundBandTrianglesTiled(
            List<Vector3> verts,
            List<int> indices,
            TerrainField terrain,
            float[] terrainCache,
            float half,
            int gridRes,
            ulong[][] blockedTiles,
            float[] blockMinY,
            float[] blockMaxY,
            int blockGrid,
            int clipMinGx,
            int clipMaxGx,
            int clipMinGz,
            int clipMaxGz)
        {
            ReadOnlySpan<Vector3> vSpan = CollectionsMarshal.AsSpan(verts);
            ReadOnlySpan<int> iSpan = CollectionsMarshal.AsSpan(indices);

            for (int i = 0; i + 2 < iSpan.Length; i += 3)
            {
                Vector3 a = vSpan[iSpan[i]];
                Vector3 b = vSpan[iSpan[i + 1]];
                Vector3 c = vSpan[iSpan[i + 2]];

                // Horizontal street triangles are drivable road/bridge decks; vertical curbs/walls block.
                Vector3 cross = Vector3.Cross(b - a, c - a);
                float crossLen = cross.Length();
                if (crossLen <= 1e-6f || MathF.Abs(cross.Y) >= 0.7f * crossLen)
                {
                    continue;
                }

                float triMinY = MathF.Min(a.Y, MathF.Min(b.Y, c.Y));
                float triMaxY = MathF.Max(a.Y, MathF.Max(b.Y, c.Y));
                float triMinX = MathF.Min(a.X, MathF.Min(b.X, c.X));
                float triMaxX = MathF.Max(a.X, MathF.Max(b.X, c.X));
                float triMinZ = MathF.Min(a.Z, MathF.Min(b.Z, c.Z));
                float triMaxZ = MathF.Max(a.Z, MathF.Max(b.Z, c.Z));

                int gx0 = Math.Clamp((int)MathF.Floor(triMinX - CellHitRadiusM + half), clipMinGx, clipMaxGx);
                int gx1 = Math.Clamp((int)MathF.Floor(triMaxX + CellHitRadiusM + half), clipMinGx, clipMaxGx);
                int gz0 = Math.Clamp((int)MathF.Floor(triMinZ - CellHitRadiusM + half), clipMinGz, clipMaxGz);
                int gz1 = Math.Clamp((int)MathF.Floor(triMaxZ + CellHitRadiusM + half), clipMinGz, clipMaxGz);
                if (gx0 > gx1 || gz0 > gz1)
                {
                    continue;
                }

                int bx0 = Math.Min(gx0 >> 2, blockGrid - 1), bx1 = Math.Min(gx1 >> 2, blockGrid - 1);
                int bz0 = Math.Min(gz0 >> 2, blockGrid - 1), bz1 = Math.Min(gz1 >> 2, blockGrid - 1);
                float regMinY = float.PositiveInfinity;
                float regMaxY = float.NegativeInfinity;
                if (bx0 == bx1 && bz0 == bz1)
                {
                    int bIdx = bz0 * blockGrid + bx0;
                    regMinY = blockMinY[bIdx];
                    regMaxY = blockMaxY[bIdx];
                }
                else
                {
                    for (int bz = bz0; bz <= bz1; bz++)
                    {
                        int row = bz * blockGrid;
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
                bool alwaysInBand = triMinY >= regMaxY + GroundBandMinOffsetM &&
                                    triMaxY <= regMinY + GroundBandMaxOffsetM;

                var tri = TriHit2D.Create(a, b, c);
                int minTx = gx0 / SionTileCells, maxTx = gx1 / SionTileCells;
                int minTz = gz0 / SionTileCells, maxTz = gz1 / SionTileCells;
                if (minTx == maxTx && minTz == maxTz)
                {
                    int tileIdx = minTz * SionTileGrid + minTx;
                    ulong[] blkArr = blockedTiles[tileIdx];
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
                                float g = SampleTerrainCached(terrain, terrainCache, gridRes, gx, gz, cx, cz);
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
                        int tz = gz / SionTileCells;
                        int rowOff = (gz - tz * SionTileCells) * SionTileCells;
                        for (int gx = gx0; gx <= gx1; gx++)
                        {
                            int tx = gx / SionTileCells;
                            int tileIdx = tz * SionTileGrid + tx;
                            int localIdx = rowOff + (gx - tx * SionTileCells);
                            int word = localIdx >> 6;
                            ulong bit = 1UL << (localIdx & 63);
                            if ((blockedTiles[tileIdx][word] & bit) != 0)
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
                                float g = SampleTerrainCached(terrain, terrainCache, gridRes, gx, gz, cx, cz);
                                if (triMaxY < g + GroundBandMinOffsetM || triMinY > g + GroundBandMaxOffsetM)
                                {
                                    continue;
                                }
                            }

                            blockedTiles[tileIdx][word] |= bit;
                        }
                    }
                }
            }
        }

        private static void RasteriseBuildingInteriorTrianglesTiled(
            List<Vector3> verts,
            List<int> indices,
            TerrainField terrain,
            float[] terrainCache,
            float half,
            int gridRes,
            ulong[][] blockedTiles,
            ulong[][] interiorTiles,
            float[] blockMinY,
            float[] blockMaxY,
            int blockGrid,
            float minOffsetM,
            int clipMinGx,
            int clipMaxGx,
            int clipMinGz,
            int clipMaxGz)
        {
            ReadOnlySpan<Vector3> vSpan = CollectionsMarshal.AsSpan(verts);
            ReadOnlySpan<int> iSpan = CollectionsMarshal.AsSpan(indices);

            for (int i = 0; i + 2 < iSpan.Length; i += 3)
            {
                Vector3 a = vSpan[iSpan[i]];
                Vector3 b = vSpan[iSpan[i + 1]];
                Vector3 c = vSpan[iSpan[i + 2]];

                float triMaxY = MathF.Max(a.Y, MathF.Max(b.Y, c.Y));
                float triMinX = MathF.Min(a.X, MathF.Min(b.X, c.X));
                float triMaxX = MathF.Max(a.X, MathF.Max(b.X, c.X));
                float triMinZ = MathF.Min(a.Z, MathF.Min(b.Z, c.Z));
                float triMaxZ = MathF.Max(a.Z, MathF.Max(b.Z, c.Z));

                int gx0 = Math.Clamp((int)MathF.Floor(triMinX - CellHitRadiusM + half), clipMinGx, clipMaxGx);
                int gx1 = Math.Clamp((int)MathF.Floor(triMaxX + CellHitRadiusM + half), clipMinGx, clipMaxGx);
                int gz0 = Math.Clamp((int)MathF.Floor(triMinZ - CellHitRadiusM + half), clipMinGz, clipMaxGz);
                int gz1 = Math.Clamp((int)MathF.Floor(triMaxZ + CellHitRadiusM + half), clipMinGz, clipMaxGz);
                if (gx0 > gx1 || gz0 > gz1)
                {
                    continue;
                }

                int bx0 = Math.Min(gx0 >> 2, blockGrid - 1), bx1 = Math.Min(gx1 >> 2, blockGrid - 1);
                int bz0 = Math.Min(gz0 >> 2, blockGrid - 1), bz1 = Math.Min(gz1 >> 2, blockGrid - 1);
                float regMinY = float.PositiveInfinity;
                float regMaxY = float.NegativeInfinity;
                if (bx0 == bx1 && bz0 == bz1)
                {
                    int bIdx = bz0 * blockGrid + bx0;
                    regMinY = blockMinY[bIdx];
                    regMaxY = blockMaxY[bIdx];
                }
                else
                {
                    for (int bz = bz0; bz <= bz1; bz++)
                    {
                        int row = bz * blockGrid;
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
                bool alwaysAboveTerrain = triMaxY >= regMaxY + minOffsetM;

                var tri = TriHit2D.Create(a, b, c);
                int minTx = gx0 / SionTileCells, maxTx = gx1 / SionTileCells;
                int minTz = gz0 / SionTileCells, maxTz = gz1 / SionTileCells;
                if (minTx == maxTx && minTz == maxTz)
                {
                    int tileIdx = minTz * SionTileGrid + minTx;
                    ulong[] blkArr = blockedTiles[tileIdx];
                    ulong[] intArr = interiorTiles[tileIdx];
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
                            if ((intArr[word] & bit) != 0)
                            {
                                continue;
                            }

                            float cx = -half + gx + 0.5f;
                            if (!tri.ContainsOrNear(cx, cz))
                            {
                                continue;
                            }
                            if (!alwaysAboveTerrain &&
                                triMaxY < SampleTerrainCached(terrain, terrainCache, gridRes, gx, gz, cx, cz) + minOffsetM)
                            {
                                continue;
                            }

                            blkArr[word] |= bit;
                            intArr[word] |= bit;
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
                            if ((interiorTiles[tileIdx][word] & bit) != 0)
                            {
                                continue;
                            }

                            float cx = -half + gx + 0.5f;
                            if (!tri.ContainsOrNear(cx, cz))
                            {
                                continue;
                            }
                            if (!alwaysAboveTerrain &&
                                triMaxY < SampleTerrainCached(terrain, terrainCache, gridRes, gx, gz, cx, cz) + minOffsetM)
                            {
                                continue;
                            }

                            blockedTiles[tileIdx][word] |= bit;
                            interiorTiles[tileIdx][word] |= bit;
                        }
                    }
                }
            }
        }

        private static void RasteriseGroundBandTrianglesLocal(
            List<Vector3> verts,
            List<int> indices,
            TerrainField terrain,
            float half,
            int wallMinGx,
            int wallMaxGx,
            int wallMinGz,
            int wallMaxGz,
            int clipMinGx,
            int clipMaxGx,
            int clipMinGz,
            int clipMaxGz,
            ulong[] targetBlockedTile,
            bool[]? wallScratch,
            int wallW)
        {
            int regMinGx = Math.Min(wallMinGx, clipMinGx);
            int regMaxGx = Math.Max(wallMaxGx, clipMaxGx);
            int regMinGz = Math.Min(wallMinGz, clipMinGz);
            int regMaxGz = Math.Max(wallMaxGz, clipMaxGz);

            for (int i = 0; i + 2 < indices.Count; i += 3)
            {
                Vector3 a = verts[indices[i]];
                Vector3 b = verts[indices[i + 1]];
                Vector3 c = verts[indices[i + 2]];

                float triMinY = MathF.Min(a.Y, MathF.Min(b.Y, c.Y));
                float triMaxY = MathF.Max(a.Y, MathF.Max(b.Y, c.Y));
                float triMinX = MathF.Min(a.X, MathF.Min(b.X, c.X));
                float triMaxX = MathF.Max(a.X, MathF.Max(b.X, c.X));
                float triMinZ = MathF.Min(a.Z, MathF.Min(b.Z, c.Z));
                float triMaxZ = MathF.Max(a.Z, MathF.Max(b.Z, c.Z));

                int gx0 = Math.Clamp((int)MathF.Floor(triMinX - CellHitRadiusM + half), regMinGx, regMaxGx);
                int gx1 = Math.Clamp((int)MathF.Floor(triMaxX + CellHitRadiusM + half), regMinGx, regMaxGx);
                int gz0 = Math.Clamp((int)MathF.Floor(triMinZ - CellHitRadiusM + half), regMinGz, regMaxGz);
                int gz1 = Math.Clamp((int)MathF.Floor(triMaxZ + CellHitRadiusM + half), regMinGz, regMaxGz);
                if (gx0 > gx1 || gz0 > gz1)
                {
                    continue;
                }

                Vector2 a2 = new(a.X, a.Z);
                Vector2 b2 = new(b.X, b.Z);
                Vector2 c2 = new(c.X, c.Z);
                Vector3 cross = Vector3.Cross(b - a, c - a);
                float crossLen = cross.Length();
                bool isFlat = crossLen > 1e-6f && MathF.Abs(cross.Y) >= 0.7f * crossLen;

                for (int gz = gz0; gz <= gz1; gz++)
                {
                    float cz = -half + gz + 0.5f;
                    bool inClipZ = gz >= clipMinGz && gz <= clipMaxGz;
                    bool inWallZ = wallScratch is not null && gz >= wallMinGz && gz <= wallMaxGz;
                    if (!inClipZ && !inWallZ)
                    {
                        continue;
                    }

                    for (int gx = gx0; gx <= gx1; gx++)
                    {
                        bool inClip = inClipZ && gx >= clipMinGx && gx <= clipMaxGx;
                        bool inWall = inWallZ && gx >= wallMinGx && gx <= wallMaxGx;
                        if (!inClip && !inWall)
                        {
                            continue;
                        }

                        float cx = -half + gx + 0.5f;
                        if (!PointToTriClosestXZ(cx, cz, a, b, c, a2, b2, c2, out float distSq, out float triYAtClosest) ||
                            distSq > CellHitRadiusSq)
                        {
                            continue;
                        }

                        float g = terrain.SampleHeight(cx, cz);
                        if (isFlat)
                        {
                            if (triYAtClosest < g + GroundBandMinOffsetM || triYAtClosest > g + GroundBandMaxOffsetM)
                            {
                                continue;
                            }
                        }
                        else
                        {
                            if (triMaxY < g + GroundBandMinOffsetM || triMinY > g + GroundBandMaxOffsetM)
                            {
                                continue;
                            }
                        }

                        if (inClip)
                        {
                            int localIdx = (gz - clipMinGz) * SionTileCells + (gx - clipMinGx);
                            targetBlockedTile[localIdx >> 6] |= 1UL << (localIdx & 63);
                        }
                        if (inWall)
                        {
                            wallScratch![(gz - wallMinGz) * wallW + (gx - wallMinGx)] = true;
                        }
                    }
                }
            }
        }

        private static void RasteriseStreetGroundBandTrianglesSingleTile(
            List<Vector3> verts,
            List<int> indices,
            TerrainField terrain,
            float half,
            int clipMinGx,
            int clipMaxGx,
            int clipMinGz,
            int clipMaxGz,
            ulong[] targetBlockedTile)
        {
            for (int i = 0; i + 2 < indices.Count; i += 3)
            {
                Vector3 a = verts[indices[i]];
                Vector3 b = verts[indices[i + 1]];
                Vector3 c = verts[indices[i + 2]];

                // Horizontal street triangles are drivable road/bridge decks; vertical curbs/walls block.
                Vector3 cross = Vector3.Cross(b - a, c - a);
                float crossLen = cross.Length();
                if (crossLen <= 1e-6f || MathF.Abs(cross.Y) >= 0.7f * crossLen)
                {
                    continue;
                }

                float triMinY = MathF.Min(a.Y, MathF.Min(b.Y, c.Y));
                float triMaxY = MathF.Max(a.Y, MathF.Max(b.Y, c.Y));
                float triMinX = MathF.Min(a.X, MathF.Min(b.X, c.X));
                float triMaxX = MathF.Max(a.X, MathF.Max(b.X, c.X));
                float triMinZ = MathF.Min(a.Z, MathF.Min(b.Z, c.Z));
                float triMaxZ = MathF.Max(a.Z, MathF.Max(b.Z, c.Z));

                int gx0 = Math.Clamp((int)MathF.Floor(triMinX - CellHitRadiusM + half), clipMinGx, clipMaxGx);
                int gx1 = Math.Clamp((int)MathF.Floor(triMaxX + CellHitRadiusM + half), clipMinGx, clipMaxGx);
                int gz0 = Math.Clamp((int)MathF.Floor(triMinZ - CellHitRadiusM + half), clipMinGz, clipMaxGz);
                int gz1 = Math.Clamp((int)MathF.Floor(triMaxZ + CellHitRadiusM + half), clipMinGz, clipMaxGz);
                if (gx0 > gx1 || gz0 > gz1)
                {
                    continue;
                }

                var tri = TriHit2D.Create(a, b, c);
                for (int gz = gz0; gz <= gz1; gz++)
                {
                    float cz = -half + gz + 0.5f;
                    int rowOff = (gz - clipMinGz) * SionTileCells;
                    for (int gx = gx0; gx <= gx1; gx++)
                    {
                        float cx = -half + gx + 0.5f;
                        if (!tri.ContainsOrNear(cx, cz))
                        {
                            continue;
                        }
                        float g = terrain.SampleHeight(cx, cz);
                        if (triMaxY < g + GroundBandMinOffsetM || triMinY > g + GroundBandMaxOffsetM)
                        {
                            continue;
                        }

                        int localIdx = rowOff + (gx - clipMinGx);
                        targetBlockedTile[localIdx >> 6] |= 1UL << (localIdx & 63);
                    }
                }
            }
        }

        private static void RasteriseBuildingInteriorTrianglesSingleTile(
            List<Vector3> verts,
            List<int> indices,
            TerrainField terrain,
            float half,
            float minOffsetM,
            int clipMinGx,
            int clipMaxGx,
            int clipMinGz,
            int clipMaxGz,
            ulong[] targetBlockedTile,
            ulong[] targetInteriorTile)
        {
            for (int i = 0; i + 2 < indices.Count; i += 3)
            {
                Vector3 a = verts[indices[i]];
                Vector3 b = verts[indices[i + 1]];
                Vector3 c = verts[indices[i + 2]];

                float triMaxY = MathF.Max(a.Y, MathF.Max(b.Y, c.Y));
                float triMinX = MathF.Min(a.X, MathF.Min(b.X, c.X));
                float triMaxX = MathF.Max(a.X, MathF.Max(b.X, c.X));
                float triMinZ = MathF.Min(a.Z, MathF.Min(b.Z, c.Z));
                float triMaxZ = MathF.Max(a.Z, MathF.Max(b.Z, c.Z));

                int gx0 = Math.Clamp((int)MathF.Floor(triMinX - CellHitRadiusM + half), clipMinGx, clipMaxGx);
                int gx1 = Math.Clamp((int)MathF.Floor(triMaxX + CellHitRadiusM + half), clipMinGx, clipMaxGx);
                int gz0 = Math.Clamp((int)MathF.Floor(triMinZ - CellHitRadiusM + half), clipMinGz, clipMaxGz);
                int gz1 = Math.Clamp((int)MathF.Floor(triMaxZ + CellHitRadiusM + half), clipMinGz, clipMaxGz);
                if (gx0 > gx1 || gz0 > gz1)
                {
                    continue;
                }

                var tri = TriHit2D.Create(a, b, c);
                for (int gz = gz0; gz <= gz1; gz++)
                {
                    float cz = -half + gz + 0.5f;
                    int rowOff = (gz - clipMinGz) * SionTileCells;
                    for (int gx = gx0; gx <= gx1; gx++)
                    {
                        float cx = -half + gx + 0.5f;
                        if (!tri.ContainsOrNear(cx, cz))
                        {
                            continue;
                        }
                        if (triMaxY < terrain.SampleHeight(cx, cz) + minOffsetM)
                        {
                            continue;
                        }

                        int localIdx = rowOff + (gx - clipMinGx);
                        int word = localIdx >> 6;
                        ulong bit = 1UL << (localIdx & 63);
                        targetBlockedTile[word] |= bit;
                        targetInteriorTile[word] |= bit;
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

        private static bool ReadTileBit(ulong[][] tiles, int gx, int gz)
        {
            int tx = gx / SionTileCells;
            int tz = gz / SionTileCells;
            int tileIdx = tz * SionTileGrid + tx;
            int localIdx = (gz - tz * SionTileCells) * SionTileCells + (gx - tx * SionTileCells);
            return (tiles[tileIdx][localIdx >> 6] & (1UL << (localIdx & 63))) != 0;
        }

        private static void RunBuildingEnclosedCavityFloodFillTiled(
            in CgaBuildingMeta bm,
            float half,
            int gridRes,
            ulong[][] cityWallTiles,
            ulong[][] blockedTiles,
            ulong[][] interiorTiles,
            FloodFillScratch scratch,
            int clipMinGx,
            int clipMaxGx,
            int clipMinGz,
            int clipMaxGz)
        {
            GetBuildingFloodBounds(in bm, half, gridRes, out int x0, out int x1, out int z0, out int z1);
            int bw = x1 - x0 + 1;
            int bh = z1 - z0 + 1;
            if (bw < 3 || bh < 3)
            {
                return;
            }

            int total = bw * bh;
            scratch.EnsureFloodSize(total);
            var visited = scratch.Visited;
            var queue = scratch.Queue;
            Array.Clear(visited, 0, total);

            int head = 0;
            int tail = 0;

            void TrySeed(int lx, int lz)
            {
                int lIdx = lz * bw + lx;
                if (visited[lIdx])
                {
                    return;
                }
                if (ReadTileBit(cityWallTiles, x0 + lx, z0 + lz))
                {
                    return;
                }
                visited[lIdx] = true;
                queue[tail++] = lIdx;
            }

            for (int lx = 0; lx < bw; lx++)
            {
                TrySeed(lx, 0);
                TrySeed(lx, bh - 1);
            }
            for (int lz = 1; lz < bh - 1; lz++)
            {
                TrySeed(0, lz);
                TrySeed(bw - 1, lz);
            }

            while (head < tail)
            {
                int cur = queue[head++];
                int lx = cur % bw;
                int lz = cur / bw;

                if (lx > 0) TrySeed(lx - 1, lz);
                if (lx + 1 < bw) TrySeed(lx + 1, lz);
                if (lz > 0) TrySeed(lx, lz - 1);
                if (lz + 1 < bh) TrySeed(lx, lz + 1);
            }

            for (int lz = 1; lz < bh - 1; lz++)
            {
                int gz = z0 + lz;
                if (gz < clipMinGz || gz > clipMaxGz)
                {
                    continue;
                }
                int tz = gz / SionTileCells;
                int rowOff = (gz - tz * SionTileCells) * SionTileCells;
                for (int lx = 1; lx < bw - 1; lx++)
                {
                    int gx = x0 + lx;
                    if (gx < clipMinGx || gx > clipMaxGx)
                    {
                        continue;
                    }
                    int lIdx = lz * bw + lx;
                    if (visited[lIdx] || ReadTileBit(cityWallTiles, gx, gz))
                    {
                        continue;
                    }

                    int tx = gx / SionTileCells;
                    int tileIdx = tz * SionTileGrid + tx;
                    int localIdx = rowOff + (gx - tx * SionTileCells);
                    int word = localIdx >> 6;
                    ulong bit = 1UL << (localIdx & 63);
                    blockedTiles[tileIdx][word] |= bit;
                    interiorTiles[tileIdx][word] |= bit;
                }
            }
        }

        private static void RunBuildingEnclosedCavityFloodFillLocal(
            in CgaBuildingMeta bm,
            float half,
            int gridRes,
            bool[] wallScratch,
            int wallMinGx,
            int wallMinGz,
            int wallW,
            int wallH,
            int clipMinGx,
            int clipMaxGx,
            int clipMinGz,
            int clipMaxGz,
            ulong[] targetBlockedTile,
            ulong[] targetInteriorTile,
            FloodFillScratch scratch)
        {
            GetBuildingFloodBounds(in bm, half, gridRes, out int x0, out int x1, out int z0, out int z1);
            int bw = x1 - x0 + 1;
            int bh = z1 - z0 + 1;
            if (bw < 3 || bh < 3)
            {
                return;
            }

            int total = bw * bh;
            scratch.EnsureFloodSize(total);
            var visited = scratch.Visited;
            var queue = scratch.Queue;
            Array.Clear(visited, 0, total);

            bool IsWall(int gx, int gz)
            {
                int wx = gx - wallMinGx;
                int wz = gz - wallMinGz;
                if ((uint)wx >= (uint)wallW || (uint)wz >= (uint)wallH)
                {
                    return false;
                }
                return wallScratch[wz * wallW + wx];
            }

            int head = 0;
            int tail = 0;

            void TrySeed(int lx, int lz)
            {
                int lIdx = lz * bw + lx;
                if (visited[lIdx] || IsWall(x0 + lx, z0 + lz))
                {
                    return;
                }
                visited[lIdx] = true;
                queue[tail++] = lIdx;
            }

            for (int lx = 0; lx < bw; lx++)
            {
                TrySeed(lx, 0);
                TrySeed(lx, bh - 1);
            }
            for (int lz = 1; lz < bh - 1; lz++)
            {
                TrySeed(0, lz);
                TrySeed(bw - 1, lz);
            }

            while (head < tail)
            {
                int cur = queue[head++];
                int lx = cur % bw;
                int lz = cur / bw;

                if (lx > 0) TrySeed(lx - 1, lz);
                if (lx + 1 < bw) TrySeed(lx + 1, lz);
                if (lz > 0) TrySeed(lx, lz - 1);
                if (lz + 1 < bh) TrySeed(lx, lz + 1);
            }

            for (int lz = 1; lz < bh - 1; lz++)
            {
                int gz = z0 + lz;
                if (gz < clipMinGz || gz > clipMaxGz)
                {
                    continue;
                }
                int rowOff = (gz - clipMinGz) * SionTileCells;
                for (int lx = 1; lx < bw - 1; lx++)
                {
                    int gx = x0 + lx;
                    if (gx < clipMinGx || gx > clipMaxGx)
                    {
                        continue;
                    }
                    int lIdx = lz * bw + lx;
                    if (visited[lIdx] || IsWall(gx, gz))
                    {
                        continue;
                    }

                    int localIdx = rowOff + (gx - clipMinGx);
                    int word = localIdx >> 6;
                    ulong bit = 1UL << (localIdx & 63);
                    targetBlockedTile[word] |= bit;
                    targetInteriorTile[word] |= bit;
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
            ulong[][] blockedTiles,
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
                            blockedTiles[tileIdx][localIdx >> 6] |= 1UL << (localIdx & 63);
                        }
                    }
                }
            }
        }

        private static void RasteriseBoxSingleTile(
            float minX, float maxX, float minZ, float maxZ,
            float half,
            int clipMinGx, int clipMaxGx, int clipMinGz, int clipMaxGz,
            ulong[] targetTile)
        {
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
                int rowOff = (gz - clipMinGz) * SionTileCells;
                for (int gx = gx0; gx <= gx1; gx++)
                {
                    float cx = -half + gx + 0.5f;
                    float dx = cx < minX ? minX - cx : (cx > maxX ? cx - maxX : 0f);
                    if (dx * dx + dzSq <= CellHitRadiusSq)
                    {
                        int localIdx = rowOff + (gx - clipMinGx);
                        targetTile[localIdx >> 6] |= 1UL << (localIdx & 63);
                    }
                }
            }
        }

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
            public bool[] Visited = Array.Empty<bool>();
            public int[] Queue = Array.Empty<int>();
            public bool[] CityWallScratch = Array.Empty<bool>();

            public void EnsureFloodSize(int size)
            {
                if (Visited.Length < size)
                {
                    int cap = Math.Max(size, Visited.Length == 0 ? 4096 : Visited.Length * 2);
                    Visited = new bool[cap];
                    Queue = new int[cap];
                }
            }

            public void EnsureCityWallScratch(int size)
            {
                if (CityWallScratch.Length < size)
                {
                    CityWallScratch = new bool[size];
                }
            }
        }
    }
}
