using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace RustToDust.Core
{
    public sealed class BuildingDamageState
    {
        public ulong CollapsedMask { get; set; }
        public ulong DamagedMask { get; set; }
        public float[]? ZoneHp { get; set; }
    }

    /// <summary>
    /// Thread-safe read-only projection of Sion city destruction state used by collision mesh builders.
    /// Implemented by live <see cref="SionCityDestructionState"/> (sync paths) and immutable
    /// <see cref="SionTileCollisionSnapshot"/> (off-thread async builders).
    /// </summary>
    public interface ISionDestructionReadView
    {
        ulong GetCollapsedMask(ushort buildingId);
        bool IsZoneCollapsed(ushort buildingId, int zoneIndex);
        bool HasDecomposedCellsInTile(int tx, int tz);
        bool HasBuildingDecomposedCells(ushort buildingId);
        bool HasZoneDecomposedCells(ushort buildingId, byte zoneIndex);
        bool HasSegmentDecomposedCells(ushort buildingId, byte zoneIndex, byte segIndex);
        bool HasCornerQuoinDecomposedAt(ushort buildingId, ushort quoinIndex, short cellV);
        bool IsCornerQuoinPeerWingDecomposed(ushort buildingId, ushort quoinIndex, byte selfZoneIndex, byte selfSegIndex);
        bool TryGetWallCellState(in WallCellKey key, out WallCellState? cell);
    }

    /// <summary>
    /// Immutable point-in-time snapshot of collapsed zone masks and decomposed wall cells for a tile or XZ rect.
    /// Safe to read concurrently from background physics/nav worker threads with zero live state access.
    /// </summary>
    public sealed class SionTileCollisionSnapshot : ISionDestructionReadView
    {
        private readonly SionCityCatalog _catalog;
        private readonly Dictionary<ushort, ulong>? _collapsedMasks;
        private readonly Dictionary<WallCellKey, WallCellState>? _decomposedCells;
        private readonly Dictionary<ushort, WallCellKey[]>? _cellsByBuilding;

        internal SionTileCollisionSnapshot(
            SionCityCatalog catalog,
            ushort[] buildingIds,
            Dictionary<ushort, ulong>? collapsedMasks,
            Dictionary<WallCellKey, WallCellState>? decomposedCells,
            Dictionary<ushort, WallCellKey[]>? cellsByBuilding)
        {
            _catalog = catalog;
            BuildingIds = buildingIds;
            _collapsedMasks = collapsedMasks;
            _decomposedCells = decomposedCells;
            _cellsByBuilding = cellsByBuilding;
        }

        public SionCityCatalog Catalog => _catalog;
        public ushort[] BuildingIds { get; }

        public ulong GetCollapsedMask(ushort buildingId) =>
            _collapsedMasks is not null && _collapsedMasks.TryGetValue(buildingId, out ulong mask) ? mask : 0UL;

        public bool IsZoneCollapsed(ushort buildingId, int zoneIndex) =>
            (uint)zoneIndex < 64u && (GetCollapsedMask(buildingId) & (1UL << zoneIndex)) != 0UL;

        public bool HasDecomposedCellsInTile(int tx, int tz) =>
            _decomposedCells is not null && _decomposedCells.Count > 0;

        public bool HasBuildingDecomposedCells(ushort buildingId) =>
            _cellsByBuilding is not null && _cellsByBuilding.ContainsKey(buildingId);

        public bool HasZoneDecomposedCells(ushort buildingId, byte zoneIndex)
        {
            if (_cellsByBuilding is null || !_cellsByBuilding.TryGetValue(buildingId, out var list))
            {
                return false;
            }
            var topo = _catalog.GetConstructiveTopology(buildingId);
            for (int i = 0; i < list.Length; i++)
            {
                var k = list[i];
                if (k.ZoneIndex == zoneIndex)
                {
                    return true;
                }
                if (k.Kind == ConstructiveMemberKind.CornerQuoinColumn &&
                    topo.TryGetQuoinNode(k.CornerQuoinIndex, out var qn) &&
                    qn.ZoneB == zoneIndex &&
                    _decomposedCells is not null &&
                    _decomposedCells.TryGetValue(k, out var qst) &&
                    qst.MissingCount > 0)
                {
                    return true;
                }
            }
            return false;
        }

        public bool HasSegmentDecomposedCells(ushort buildingId, byte zoneIndex, byte segIndex)
        {
            if (_cellsByBuilding is null || !_cellsByBuilding.TryGetValue(buildingId, out var list))
            {
                return false;
            }
            var topo = _catalog.GetConstructiveTopology(buildingId);
            for (int i = 0; i < list.Length; i++)
            {
                var k = list[i];
                if (k.ZoneIndex == zoneIndex &&
                    k.SegIndex == segIndex &&
                    (k.Kind == ConstructiveMemberKind.WallCell || k.Kind == ConstructiveMemberKind.FramedWindowUnit))
                {
                    return true;
                }
                if (k.Kind == ConstructiveMemberKind.CornerQuoinColumn &&
                    topo.TryGetQuoinNode(k.CornerQuoinIndex, out var qn) &&
                    ((qn.ZoneA == zoneIndex && qn.SegA == segIndex) || (qn.ZoneB == zoneIndex && qn.SegB == segIndex)) &&
                    _decomposedCells is not null &&
                    _decomposedCells.TryGetValue(k, out var qst) &&
                    qst.MissingCount > 0)
                {
                    return true;
                }
            }
            return false;
        }

        public bool HasCornerQuoinDecomposedAt(ushort buildingId, ushort quoinIndex, short cellV)
        {
            if (quoinIndex == ConstructiveKitCatalog.QuoinIndexNone ||
                _cellsByBuilding is null ||
                _decomposedCells is null ||
                !_cellsByBuilding.TryGetValue(buildingId, out var list))
            {
                return false;
            }
            for (int i = 0; i < list.Length; i++)
            {
                var k = list[i];
                if (k.Kind == ConstructiveMemberKind.CornerQuoinColumn &&
                    k.CornerQuoinIndex == quoinIndex &&
                    k.CellV == cellV &&
                    _decomposedCells.TryGetValue(k, out var st) &&
                    st.MissingCount > 0)
                {
                    return true;
                }
            }
            return false;
        }

        public bool IsCornerQuoinPeerWingDecomposed(ushort buildingId, ushort quoinIndex, byte selfZoneIndex, byte selfSegIndex)
        {
            if (quoinIndex == ConstructiveKitCatalog.QuoinIndexNone)
            {
                return false;
            }
            var topo = _catalog.GetConstructiveTopology(buildingId);
            if (!topo.TryGetQuoinNode(quoinIndex, out var qn))
            {
                return false;
            }
            byte peerZone;
            byte peerSeg;
            if (qn.ZoneA == selfZoneIndex && qn.SegA == selfSegIndex)
            {
                peerZone = qn.ZoneB;
                peerSeg = qn.SegB;
            }
            else if (qn.ZoneB == selfZoneIndex && qn.SegB == selfSegIndex)
            {
                peerZone = qn.ZoneA;
                peerSeg = qn.SegA;
            }
            else
            {
                return false;
            }
            return IsZoneCollapsed(buildingId, peerZone) || HasSegmentDecomposedCells(buildingId, peerZone, peerSeg);
        }

        public bool TryGetWallCellState(in WallCellKey key, out WallCellState? cell)
        {
            if (_decomposedCells is not null)
            {
                return _decomposedCells.TryGetValue(key, out cell);
            }
            cell = null;
            return false;
        }
    }

    /// <summary>
    /// Authoritative match-lifetime structural damage and cascading collapse state for the Sion RCGA city.
    /// Sparse per-building allocation: untouched buildings consume 0 extra RAM until struck.
    /// </summary>
    public sealed class SionCityDestructionState : ISionDestructionReadView
    {
        private const int SpatialGridRes = 64;
        private const float ArenaSizeMeters = SionCityCatalog.TileGrid * SionCityCatalog.TileSizeMeters;
        private const float ArenaHalfExtent = ArenaSizeMeters * 0.5f;
        private const float SpatialCellSize = ArenaSizeMeters / SpatialGridRes;
        public const float SmallArmsMinDamage = 20f;
        public const float GlassSmallArmsMinDamage = 14f;
        public const float StructuralBlastDamageScale = 4.5f;

        private readonly SionCityCatalog _catalog;
        private readonly TerrainField? _terrain;
        private readonly Dictionary<ushort, BuildingDamageState> _buildings = new();
        private readonly Dictionary<WallCellKey, WallCellState> _decomposedCells = new();
        private readonly Dictionary<ushort, List<WallCellKey>> _cellsByBuilding = new();
        private readonly bool[] _tileHasDecomposedCells = new bool[SionCityCatalog.TileCount];
        private readonly List<WallCellUpdate> _shockUpdateScratch = new(16);
        private WallAssemblyRecipe? _fortressRecipe;
        private readonly ushort[][] _cellBuildings;
        private readonly int[] _tileColVersions = new int[SionCityCatalog.TileCount];
        private readonly int[] _tileRenderVersions = new int[SionCityCatalog.TileCount];
        private readonly int[] _tileDamageVersions = new int[SionCityCatalog.TileCount];
        private readonly List<OccupancyDirtyRect> _occupancyDirtyRects = new(32);
        private readonly bool[] _tileHasCollapsed = new bool[SionCityCatalog.TileCount];
        private readonly Vector3[] _tileBoundsMin = new Vector3[SionCityCatalog.TileCount];
        private readonly Vector3[] _tileBoundsMax = new Vector3[SionCityCatalog.TileCount];
        private readonly Vector3[] _bldgBoundsMin;
        private readonly Vector3[] _bldgBoundsMax;
        private readonly byte[] _bldgTx;
        private readonly byte[] _bldgTz;
        private readonly byte[] _bldgLocalSlot;
        private readonly bool[] _bldgUseZoneBounds;
        private readonly bool[] _bldgDeferPlinthToWalls;
        private readonly ulong[] _collapsedMasks;
        private readonly bool[] _bldgHasDecomposed;
        private readonly int[] _bldgRenderVersions;
        private readonly List<ushort> _decomposedBuildingIds = new(16);
        private readonly bool[] _decomposedBuildingListed;
        private readonly RcgaTileGeometry?[] _tileCacheFast = new RcgaTileGeometry?[SionCityCatalog.TileCount];

        public SionCityDestructionState(SionCityCatalog catalog, TerrainField? terrain = null)
        {
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            _terrain = terrain;
            for (int i = 0; i < SionCityCatalog.TileCount; i++)
            {
                _tileBoundsMin[i] = new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
                _tileBoundsMax[i] = new Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
            }

            var buckets = new List<ushort>[SpatialGridRes * SpatialGridRes];
            for (int i = 0; i < buckets.Length; i++)
            {
                buckets[i] = new List<ushort>(2);
            }

            var bldgs = _catalog.Buildings;
            int bCount = bldgs.Count;
            _bldgBoundsMin = new Vector3[bCount];
            _bldgBoundsMax = new Vector3[bCount];
            _bldgTx = new byte[bCount];
            _bldgTz = new byte[bCount];
            _bldgLocalSlot = new byte[bCount];
            _bldgUseZoneBounds = new bool[bCount];
            _bldgDeferPlinthToWalls = new bool[bCount];
            _collapsedMasks = new ulong[bCount];
            _bldgHasDecomposed = new bool[bCount];
            _bldgRenderVersions = new int[bCount];
            _decomposedBuildingListed = new bool[bCount];

            for (int i = 0; i < bCount; i++)
            {
                var b = bldgs[i];
                _bldgBoundsMin[i] = b.BoundsMin;
                _bldgBoundsMax[i] = b.BoundsMax;
                _bldgTx[i] = b.Tx;
                _bldgTz[i] = b.Tz;
                _bldgLocalSlot[i] = b.LocalSlot;

                if (b.ZoneCount == 0)
                {
                    // Option-1 empty-mesh canopy slots have no physical geometry; exclude from spatial index and tile bounds.
                    continue;
                }

                bool hasElevatedOrOverpass = false;
                var zones = _catalog.GetZonesForBuilding(b.BuildingId);
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    if (zones[zi].IsElevatedSpan || zones[zi].IsOverpassDeck)
                    {
                        hasElevatedOrOverpass = true;
                        break;
                    }
                }
                bool isHollowOrChain = SionCityCatalog.ShouldDeferPlinthToWalls(in b);
                _bldgDeferPlinthToWalls[i] = isHollowOrChain;
                _bldgUseZoneBounds[i] =
                    hasElevatedOrOverpass ||
                    isHollowOrChain ||
                    SionCityCatalog.IsOpenSpanRailStructure(b.Name);

                int tIdx = b.Tz * SionCityCatalog.TileGrid + b.Tx;
                _tileBoundsMin[tIdx] = Vector3.Min(_tileBoundsMin[tIdx], b.BoundsMin);
                _tileBoundsMax[tIdx] = Vector3.Max(_tileBoundsMax[tIdx], b.BoundsMax);
                WorldToCell(b.BoundsMin.X, b.BoundsMin.Z, out int minCx, out int minCz);
                WorldToCell(b.BoundsMax.X, b.BoundsMax.Z, out int maxCx, out int maxCz);
                for (int cz = minCz; cz <= maxCz; cz++)
                {
                    for (int cx = minCx; cx <= maxCx; cx++)
                    {
                        buckets[cz * SpatialGridRes + cx].Add(b.BuildingId);
                    }
                }
            }

            _cellBuildings = new ushort[buckets.Length][];
            for (int i = 0; i < buckets.Length; i++)
            {
                _cellBuildings[i] = buckets[i].Count == 0 ? Array.Empty<ushort>() : buckets[i].ToArray();
            }
        }

        public SionCityCatalog Catalog => _catalog;
        public IReadOnlyDictionary<ushort, BuildingDamageState> DamagedBuildings => _buildings;
        public IReadOnlyDictionary<WallCellKey, WallCellState> DecomposedWallCells => _decomposedCells;
        public int ActiveDecomposedCellCount => _decomposedCells.Count;
        public int[] TileColVersions => _tileColVersions;
        public int[] TileRenderVersions => _tileRenderVersions;
        public int[] TileDamageVersions => _tileDamageVersions;
        public int ColVersion { get; private set; } = 1;
        public int RenderVersion { get; private set; }
        public int GetBuildingRenderVersion(ushort buildingId) =>
            buildingId < _bldgRenderVersions.Length ? _bldgRenderVersions[buildingId] : 0;
        public IReadOnlyList<ushort> DecomposedBuildingIds => _decomposedBuildingIds;
        public IReadOnlyList<WallCellKey> GetDecomposedCellsForBuilding(ushort buildingId) =>
            _cellsByBuilding.TryGetValue(buildingId, out var list) ? list : Array.Empty<WallCellKey>();
        public IReadOnlyList<OccupancyDirtyRect> OccupancyDirtyRects => _occupancyDirtyRects;
        public int OccupancyDirtySeq => _occupancyDirtyRects.Count;
        public int OccupancyResetSeq { get; private set; }
        public int RepairEpoch { get; private set; }

        private void PushOccupancyDirtyRect(in CgaBuildingMeta b, int dedupeStartIndex = int.MaxValue)
        {
            float minX = b.BoundsMin.X - 4f;
            float minZ = b.BoundsMin.Z - 4f;
            float maxX = b.BoundsMax.X + 4f;
            float maxZ = b.BoundsMax.Z + 4f;
            for (int i = dedupeStartIndex; i < _occupancyDirtyRects.Count; i++)
            {
                var r = _occupancyDirtyRects[i];
                if (r.MinX <= minX && r.MinZ <= minZ && r.MaxX >= maxX && r.MaxZ >= maxZ)
                {
                    return;
                }
            }
            _occupancyDirtyRects.Add(new OccupancyDirtyRect(minX, minZ, maxX, maxZ));
        }

        private WallAssemblyRecipe GetOrLoadFortressRecipe()
        {
            var recipe = Volatile.Read(ref _fortressRecipe);
            if (recipe is not null)
            {
                return recipe;
            }

            var loaded = WallAssemblyRecipe.LoadValereOrThrow();
            Interlocked.CompareExchange(ref _fortressRecipe, loaded, null);
            return Volatile.Read(ref _fortressRecipe)!;
        }

        public bool HasDecomposedCellsInTile(int tx, int tz) =>
            (uint)tx < SionCityCatalog.TileGrid &&
            (uint)tz < SionCityCatalog.TileGrid &&
            _tileHasDecomposedCells[tz * SionCityCatalog.TileGrid + tx];

        public bool TryGetTileWorldBounds(int tx, int tz, out Vector3 boundsMin, out Vector3 boundsMax)
        {
            if ((uint)tx < SionCityCatalog.TileGrid && (uint)tz < SionCityCatalog.TileGrid)
            {
                int idx = tz * SionCityCatalog.TileGrid + tx;
                Vector3 bMin = _tileBoundsMin[idx];
                Vector3 bMax = _tileBoundsMax[idx];
                if (bMin.X <= bMax.X && bMin.Z <= bMax.Z)
                {
                    boundsMin = bMin;
                    boundsMax = bMax;
                    return true;
                }
            }
            boundsMin = default;
            boundsMax = default;
            return false;
        }

        public static void GetOverlappingTileRange(
            float centerX,
            float centerZ,
            float halfExtentMeters,
            out int minTx,
            out int maxTx,
            out int minTz,
            out int maxTz)
        {
            const int grid = SionCityCatalog.TileGrid;
            const float tileSize = SionCityCatalog.TileSizeMeters;
            minTx = Math.Clamp((int)MathF.Floor((centerX - halfExtentMeters + ArenaHalfExtent) / tileSize), 0, grid - 1);
            maxTx = Math.Clamp((int)MathF.Floor((centerX + halfExtentMeters + ArenaHalfExtent) / tileSize), 0, grid - 1);
            minTz = Math.Clamp((int)MathF.Floor((centerZ - halfExtentMeters + ArenaHalfExtent) / tileSize), 0, grid - 1);
            maxTz = Math.Clamp((int)MathF.Floor((centerZ + halfExtentMeters + ArenaHalfExtent) / tileSize), 0, grid - 1);
        }

        /// <summary>
        /// Checks whether any tile overlapping <c>[centerX +/- halfExtentMeters, centerZ +/- halfExtentMeters]</c>
        /// has a newer <see cref="TileRenderVersions"/> entry than <paramref name="prevTileVers"/>
        /// (length &gt;= <see cref="SionCityCatalog.TileCount"/>), updating the checked entries in place.
        /// </summary>
        public bool HasLocalRoofChangeSince(
            float centerX,
            float centerZ,
            float halfExtentMeters,
            Span<int> prevTileVers)
        {
            GetOverlappingTileRange(centerX, centerZ, halfExtentMeters, out int minTx, out int maxTx, out int minTz, out int maxTz);
            bool changed = false;
            const int grid = SionCityCatalog.TileGrid;
            for (int tz = minTz; tz <= maxTz; tz++)
            {
                int row = tz * grid;
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    int idx = row + tx;
                    int cur = _tileRenderVersions[idx];
                    if (prevTileVers[idx] != cur)
                    {
                        prevTileVers[idx] = cur;
                        changed = true;
                    }
                }
            }
            return changed;
        }

        private void MarkBuildingDecomposedListed(ushort bId)
        {
            if (bId < _decomposedBuildingListed.Length && !_decomposedBuildingListed[bId])
            {
                _decomposedBuildingListed[bId] = true;
                _decomposedBuildingIds.Add(bId);
            }
        }

        public bool HasBuildingDecomposedCells(ushort buildingId) =>
            buildingId < _bldgHasDecomposed.Length && _bldgHasDecomposed[buildingId];

        public bool HasZoneDecomposedCells(ushort buildingId, byte zoneIndex)
        {
            if (!HasBuildingDecomposedCells(buildingId) || !_cellsByBuilding.TryGetValue(buildingId, out var list))
            {
                return false;
            }
            var topo = _catalog.GetConstructiveTopology(buildingId);
            for (int i = 0; i < list.Count; i++)
            {
                var k = list[i];
                if (k.ZoneIndex == zoneIndex)
                {
                    return true;
                }
                if (k.Kind == ConstructiveMemberKind.CornerQuoinColumn &&
                    topo.TryGetQuoinNode(k.CornerQuoinIndex, out var qn) &&
                    qn.ZoneB == zoneIndex &&
                    _decomposedCells.TryGetValue(k, out var qst) &&
                    qst.MissingCount > 0)
                {
                    return true;
                }
            }
            return false;
        }

        public bool HasSegmentDecomposedCells(ushort buildingId, byte zoneIndex, byte segIndex)
        {
            if (!HasBuildingDecomposedCells(buildingId) || !_cellsByBuilding.TryGetValue(buildingId, out var list))
            {
                return false;
            }
            var topo = _catalog.GetConstructiveTopology(buildingId);
            for (int i = 0; i < list.Count; i++)
            {
                var k = list[i];
                if (k.ZoneIndex == zoneIndex &&
                    k.SegIndex == segIndex &&
                    (k.Kind == ConstructiveMemberKind.WallCell || k.Kind == ConstructiveMemberKind.FramedWindowUnit))
                {
                    return true;
                }
                if (k.Kind == ConstructiveMemberKind.CornerQuoinColumn &&
                    topo.TryGetQuoinNode(k.CornerQuoinIndex, out var qn) &&
                    ((qn.ZoneA == zoneIndex && qn.SegA == segIndex) || (qn.ZoneB == zoneIndex && qn.SegB == segIndex)) &&
                    _decomposedCells.TryGetValue(k, out var qst) &&
                    qst.MissingCount > 0)
                {
                    return true;
                }
            }
            return false;
        }

        public bool HasCornerQuoinDecomposedAt(ushort buildingId, ushort quoinIndex, short cellV)
        {
            if (quoinIndex == ConstructiveKitCatalog.QuoinIndexNone ||
                !HasBuildingDecomposedCells(buildingId) ||
                !_cellsByBuilding.TryGetValue(buildingId, out var list))
            {
                return false;
            }
            for (int i = 0; i < list.Count; i++)
            {
                var k = list[i];
                if (k.Kind == ConstructiveMemberKind.CornerQuoinColumn &&
                    k.CornerQuoinIndex == quoinIndex &&
                    k.CellV == cellV &&
                    _decomposedCells.TryGetValue(k, out var st) &&
                    st.MissingCount > 0)
                {
                    return true;
                }
            }
            return false;
        }

        public bool IsCornerQuoinPeerWingDecomposed(ushort buildingId, ushort quoinIndex, byte selfZoneIndex, byte selfSegIndex)
        {
            if (quoinIndex == ConstructiveKitCatalog.QuoinIndexNone)
            {
                return false;
            }
            var topo = _catalog.GetConstructiveTopology(buildingId);
            if (!topo.TryGetQuoinNode(quoinIndex, out var qn))
            {
                return false;
            }
            byte peerZone;
            byte peerSeg;
            if (qn.ZoneA == selfZoneIndex && qn.SegA == selfSegIndex)
            {
                peerZone = qn.ZoneB;
                peerSeg = qn.SegB;
            }
            else if (qn.ZoneB == selfZoneIndex && qn.SegB == selfSegIndex)
            {
                peerZone = qn.ZoneA;
                peerSeg = qn.SegA;
            }
            else
            {
                return false;
            }
            return IsZoneCollapsed(buildingId, peerZone) || HasSegmentDecomposedCells(buildingId, peerZone, peerSeg);
        }

        public bool TryGetWallCellState(in WallCellKey key, out WallCellState? cell) =>
            _decomposedCells.TryGetValue(key, out cell);

        public IReadOnlyList<WallCellKey> GetDecomposedCellKeysForBuilding(ushort buildingId) =>
            HasBuildingDecomposedCells(buildingId) && _cellsByBuilding.TryGetValue(buildingId, out var list) ? list : Array.Empty<WallCellKey>();

        public ulong GetCollapsedMask(ushort buildingId) =>
            buildingId < _collapsedMasks.Length ? _collapsedMasks[buildingId] : 0UL;

        public ulong GetDamagedMask(ushort buildingId) =>
            _buildings.TryGetValue(buildingId, out var st) ? st.DamagedMask : 0UL;

        public bool HasAnyDamage(ushort buildingId) =>
            HasAnyZoneDamage(buildingId) || HasBuildingDecomposedCells(buildingId);

        public bool HasAnyZoneDamage(ushort buildingId)
        {
            if (!_buildings.TryGetValue(buildingId, out var st))
            {
                return false;
            }
            if (st.CollapsedMask != 0UL || st.DamagedMask != 0UL)
            {
                return true;
            }
            if (st.ZoneHp is null)
            {
                return false;
            }
            var zones = _catalog.GetZonesForBuilding(buildingId);
            int len = Math.Min(st.ZoneHp.Length, zones.Length);
            for (int z = 0; z < len; z++)
            {
                if (ComputeZoneDamageByte(st.ZoneHp[z], zones[z].MaxHp) > 0)
                {
                    return true;
                }
            }
            return false;
        }

        public byte GetZoneDamageByte(ushort buildingId, int zoneIndex)
        {
            if ((uint)zoneIndex >= 64u || !_buildings.TryGetValue(buildingId, out var st))
            {
                return 0;
            }
            ulong bit = 1UL << zoneIndex;
            if ((st.CollapsedMask & bit) != 0UL)
            {
                return 255;
            }
            if (st.ZoneHp is not null && (uint)zoneIndex < (uint)st.ZoneHp.Length)
            {
                var zones = _catalog.GetZonesForBuilding(buildingId);
                if ((uint)zoneIndex < (uint)zones.Length)
                {
                    return ComputeZoneDamageByte(st.ZoneHp[zoneIndex], zones[zoneIndex].MaxHp);
                }
            }
            return (st.DamagedMask & bit) != 0UL ? (byte)153 : (byte)0;
        }

        private static byte ComputeZoneDamageByte(float hp, float maxHp)
        {
            if (maxHp <= 0f)
            {
                return 0;
            }
            float hpFrac = Math.Clamp(hp / maxHp, 0f, 1f);
            return (byte)Math.Clamp((int)MathF.Round((1f - hpFrac) * 255f), 0, 255);
        }

        public bool IsZoneCollapsed(ushort buildingId, int zoneIndex)
        {
            if ((uint)zoneIndex >= 64u)
            {
                return false;
            }
            return (GetCollapsedMask(buildingId) & (1UL << zoneIndex)) != 0UL;
        }

        public bool IsBuildingFullyCollapsed(ushort buildingId)
        {
            if (buildingId >= _catalog.Buildings.Count)
            {
                return false;
            }
            byte zCnt = _catalog.Buildings[buildingId].ZoneCount;
            ulong allMask = zCnt == 64 ? ulong.MaxValue : ((1UL << zCnt) - 1UL);
            return (GetCollapsedMask(buildingId) & allMask) == allMask;
        }

        public static float GetMaterialDamageMultiplier(CgaMaterialClass matClass) => matClass switch
        {
            CgaMaterialClass.FortressStone => 0.45f,
            CgaMaterialClass.Concrete => 0.65f,
            CgaMaterialClass.Masonry => 0.85f,
            CgaMaterialClass.Steel => 0.75f,
            CgaMaterialClass.TimberOrGlass => 1.25f,
            _ => 0.80f
        };

        public int ApplyBlastDamage(
            Vector3 hitPt,
            float splashRadius,
            float rawDamage,
            List<BuildingFractureEvent>? outFractures = null,
            List<TerrainStampEvent>? outRubbleStamps = null,
            List<WallBreachEvent>? outBreaches = null,
            TerrainField? terrain = null)
        {
            if (_catalog.Buildings.Count == 0 || rawDamage <= 0f || !float.IsFinite(rawDamage))
            {
                return 0;
            }

            float effRadius = MathF.Max(1.5f, splashRadius);
            float effRadiusSq = effRadius * effRadius;
            Span<float> bayBearingBuf = stackalloc float[64];
            WorldToCell(hitPt.X - effRadius - 0.5f, hitPt.Z - effRadius - 0.5f, out int minCx, out int minCz);
            WorldToCell(hitPt.X + effRadius + 0.5f, hitPt.Z + effRadius + 0.5f, out int maxCx, out int maxCz);

            var visited = new HashSet<ushort>();
            int changedBuildings = 0;
            int blastDirtyBatchStart = _occupancyDirtyRects.Count;

            for (int cz = minCz; cz <= maxCz; cz++)
            {
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    ushort[] cellList = _cellBuildings[cz * SpatialGridRes + cx];
                    for (int ci = 0; ci < cellList.Length; ci++)
                    {
                        ushort bId = cellList[ci];
                        if (!visited.Add(bId))
                        {
                            continue;
                        }

                        var b = _catalog.Buildings[bId];
                        if (DistanceSqToAabb(hitPt, b.BoundsMin, b.BoundsMax) > effRadiusSq)
                        {
                            continue;
                        }

                        ulong allMask = b.ZoneCount == 64 ? ulong.MaxValue : ((1UL << b.ZoneCount) - 1UL);
                        _buildings.TryGetValue(bId, out var state);
                        ulong prevCollapsed = state?.CollapsedMask ?? 0UL;
                        ulong prevDamaged = state?.DamagedMask ?? 0UL;
                        if ((prevCollapsed & allMask) == allMask)
                        {
                            continue;
                        }

                        var zones = _catalog.GetZonesForBuilding(bId);
                        ulong directCollapsed = 0UL;
                        ulong nextDamaged = prevDamaged;
                        bool hpChanged = false;
                        bool damageVisualChanged = false;
                        CgaMaterialClass hitMatClass = CgaMaterialClass.Masonry;
                        float bestZoneDistSq = float.PositiveInfinity;

                        for (int z = 0; z < zones.Length; z++)
                        {
                            ulong bit = 1UL << z;
                            if ((prevCollapsed & bit) != 0UL)
                            {
                                continue;
                            }

                            ref readonly var zm = ref zones[z];
                            float dSq = DistanceSqToAabb(hitPt, zm.BoundsMin, zm.BoundsMax);
                            if (dSq > effRadiusSq)
                            {
                                continue;
                            }

                            float minReqDmg = zm.MaterialClass == CgaMaterialClass.TimberOrGlass
                                ? GlassSmallArmsMinDamage
                                : SmallArmsMinDamage;
                            if (rawDamage < minReqDmg)
                            {
                                continue;
                            }

                            float dist = MathF.Sqrt(dSq);
                            float atten = 1f - 0.65f * Math.Clamp(dist / effRadius, 0f, 1f);
                            float scaledDmg = rawDamage * StructuralBlastDamageScale * GetMaterialDamageMultiplier(zm.MaterialClass) * atten;
                            if (scaledDmg <= 0f)
                            {
                                continue;
                            }

                            if (state is null)
                            {
                                state = new BuildingDamageState();
                                _buildings[bId] = state;
                            }
                            if (state.ZoneHp is null)
                            {
                                state.ZoneHp = new float[b.ZoneCount];
                                for (int k = 0; k < zones.Length; k++)
                                {
                                    state.ZoneHp[k] = (prevCollapsed & (1UL << k)) != 0UL ? 0f : zones[k].MaxHp;
                                }
                            }

                            byte prevDmgByte = ComputeZoneDamageByte(state.ZoneHp[z], zm.MaxHp);
                            float nextHp = MathF.Max(0f, state.ZoneHp[z] - scaledDmg);
                            if (nextHp != state.ZoneHp[z])
                            {
                                state.ZoneHp[z] = nextHp;
                                hpChanged = true;
                                byte nextDmgByte = ComputeZoneDamageByte(nextHp, zm.MaxHp);
                                if ((prevDmgByte == 0 && nextDmgByte > 0) || (prevDmgByte >> 2) != (nextDmgByte >> 2))
                                {
                                    damageVisualChanged = true;
                                }
                            }

                            if (dSq < bestZoneDistSq)
                            {
                                bestZoneDistSq = dSq;
                                hitMatClass = zm.MaterialClass;
                            }

                            if (nextHp <= zm.MaxHp * 0.5f)
                            {
                                nextDamaged |= bit;
                            }
                            if (nextHp <= 0f)
                            {
                                directCollapsed |= bit;
                            }
                        }

                        bool canSmallArmsShatterWindow =
                            rawDamage >= WallCellShockSolver.GlassSmallArmsMinDamage &&
                            rawDamage < WallCellShockSolver.MinBreachRawDamage;

                        if (!hpChanged && directCollapsed == 0UL && nextDamaged == prevDamaged && !canSmallArmsShatterWindow)
                        {
                            continue;
                        }

                        ulong nextCollapsed = prevCollapsed;
                        ulong newlyCollapsed = 0UL;
                        if (directCollapsed != 0UL)
                        {
                            nextCollapsed = _catalog.ComputeUnsupportedCollapsedMask(bId, prevCollapsed | directCollapsed);
                            newlyCollapsed = nextCollapsed & ~prevCollapsed;
                            nextDamaged |= nextCollapsed;
                            if (state is not null && state.ZoneHp is not null && newlyCollapsed != 0UL)
                            {
                                for (int z = 0; z < zones.Length; z++)
                                {
                                    if ((newlyCollapsed & (1UL << z)) != 0UL)
                                    {
                                        state.ZoneHp[z] = 0f;
                                    }
                                }
                            }
                        }

                        if (state is not null)
                        {
                            state.CollapsedMask = nextCollapsed;
                            state.DamagedMask = nextDamaged;
                            _collapsedMasks[bId] = nextCollapsed;
                        }

                        int tileIdx = b.Tz * SionCityCatalog.TileGrid + b.Tx;
                        bool pushedOccupancyDirty = false;
                        if (newlyCollapsed != 0UL)
                        {
                            _tileColVersions[tileIdx]++;
                            ColVersion++;
                            _tileRenderVersions[tileIdx]++;
                            _tileHasCollapsed[tileIdx] = true;
                            PushOccupancyDirtyRect(in b, blastDirtyBatchStart);
                            pushedOccupancyDirty = true;
                        }

                        bool maskChanged = nextCollapsed != prevCollapsed || nextDamaged != prevDamaged;
                        bool cellBreachChanged = false;
                        bool groundBandBreachChanged = false;
                        if (rawDamage >= WallCellShockSolver.GlassSmallArmsMinDamage && nextCollapsed != allMask)
                        {
                            bool anyMaterialShockAllowed = false;
                            var topo = _catalog.GetConstructiveTopology(bId);
                            bool countedSolverThisBldg = false;
                            List<WallCellKey>? bCellsCache = null;

                            void RecordUpdates(List<WallCellUpdate> updates)
                            {
                                if (updates.Count == 0) return;
                                cellBreachChanged = true;
                                _tileHasDecomposedCells[tileIdx] = true;
                                _bldgHasDecomposed[bId] = true;
                                MarkBuildingDecomposedListed(bId);
                                if (bCellsCache is null && !_cellsByBuilding.TryGetValue(bId, out bCellsCache))
                                {
                                    bCellsCache = new List<WallCellKey>(8);
                                    _cellsByBuilding[bId] = bCellsCache;
                                }
                                for (int ui = 0; ui < updates.Count; ui++)
                                {
                                    var upd = updates[ui];
                                    if (DoesWallCellOverlapGroundBand(upd.Key, terrain))
                                    {
                                        groundBandBreachChanged = true;
                                    }
                                    if (!bCellsCache.Contains(upd.Key))
                                    {
                                        bCellsCache.Add(upd.Key);
                                    }
                                    if (outBreaches is not null)
                                    {
                                        var missingBytes = new WallCellState(upd.Key, upd.MissingLo, upd.MissingHi).PackMissing11Bytes();
                                        var newDetBytes = new WallCellState(upd.Key, upd.NewlyDetachedLo, upd.NewlyDetachedHi).PackMissing11Bytes();
                                        outBreaches.Add(new WallBreachEvent
                                        {
                                            BuildingId = upd.Key.BuildingId,
                                            ZoneIndex = upd.Key.ZoneIndex,
                                            SegIndex = upd.Key.SegIndex,
                                            CellU = upd.Key.CellU,
                                            CellV = upd.Key.CellV,
                                            MissingMask11 = missingBytes,
                                            NewlyDetachedMask11 = newDetBytes,
                                            HitX = hitPt.X,
                                            HitY = hitPt.Y,
                                            HitZ = hitPt.Z,
                                            Impulse = rawDamage,
                                            MemberKind = upd.Key.MemberKind,
                                        });
                                    }
                                }
                            }

                            for (int z = 0; z < zones.Length; z++)
                            {
                                if ((nextCollapsed & (1UL << z)) != 0UL)
                                {
                                    continue;
                                }
                                ref readonly var zm = ref zones[z];
                                if (!ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in b, in zm))
                                {
                                    continue;
                                }
                                if (DistanceSqToAabb(hitPt, zm.BoundsMin, zm.BoundsMax) > effRadiusSq)
                                {
                                    continue;
                                }

                                var matProfile = ConstructiveMaterialProfile.ForClass(zm.MaterialClass);
                                bool zoneShockAllowed = rawDamage >= matProfile.DamageThreshold;
                                if (zoneShockAllowed)
                                {
                                    anyMaterialShockAllowed = true;
                                }

                                // FloorSlab direct ordnance punch-through (>= profile.DamageThreshold)
                                if (zm.Kind == CgaZoneKind.FloorSlab)
                                {
                                    if (!zoneShockAllowed)
                                    {
                                        continue;
                                    }
                                    FloorSlabZoneGeometry slabGeom = _catalog.GetFloorSlabGeometry(bId, (byte)z);
                                    for (byte q = 0; q < 4; q++)
                                    {
                                        if (slabGeom.DistanceSqToFootprint3D(q, zm.BoundsMin.Y, zm.BoundsMax.Y, hitPt) > effRadiusSq)
                                        {
                                            continue;
                                        }
                                        _shockUpdateScratch.Clear();
                                        if (WallCellShockSolver.SolveFloorSlabQuadImpact(
                                            in zm, bId, (byte)z, q, hitPt, effRadius, rawDamage, in matProfile,
                                            forcePerimeterCollapse: false, _decomposedCells, _shockUpdateScratch,
                                            out _, countInvocation: !countedSolverThisBldg, slabGeom: slabGeom,
                                            cachedBoxes: _catalog.GetFloorSlabQuadBoxes(bId, (byte)z, q)) > 0)
                                        {
                                            countedSolverThisBldg = true;
                                            RecordUpdates(_shockUpdateScratch);
                                        }
                                    }
                                    continue;
                                }

                                if (zm.Kind != CgaZoneKind.WallBay)
                                {
                                    continue;
                                }
                                if (!_catalog.TryGetConstructiveZoneData(bId, z, out var zoneData) || zoneData.Segments.Length == 0)
                                {
                                    continue;
                                }
                                var segs = zoneData.Segments;
                                int bestSeg = -1;
                                float bestSegDistSq = (effRadius + 0.5f) * (effRadius + 0.5f);
                                for (int si = 0; si < segs.Length; si++)
                                {
                                    float sd2 = segs[si].DistanceSqToPoint(hitPt);
                                    if (sd2 < bestSegDistSq)
                                    {
                                        bestSegDistSq = sd2;
                                        bestSeg = si;
                                    }
                                }
                                if (bestSeg < 0)
                                {
                                    continue;
                                }

                                ref readonly var hitSeg = ref segs[bestSeg];
                                var hitProf = _catalog.ConstructiveProfiles[zoneData.ProfileIndices[bestSeg]];
                                bool hasWinOvr = topo.TryGetWinOverride((byte)z, (byte)bestSeg, out var winOvr);
                                bool allowProcWin = _catalog.SupportsZoneProceduralWindows(bId, (byte)z, in zm);
                                bool segHasWindows = hasWinOvr || (allowProcWin && hitProf.ProcWinCols > 0);
                                float segVisYBot = _catalog.GetSegmentVisYBot(in hitSeg, terrain);
                                float segTerrainY = segVisYBot - 0.75f;
                                var grid = SegmentCellGrid.ForSegment(in hitSeg, in hitProf, hasWinOvr, segVisYBot, allowProcWin);
                                Func<short, short, bool>? isWindowSlot = null;
                                int windowMasonryDetached = 0;

                                // Fork #2 Option A: Small arms [14f..60f) can ONLY shatter window glass/shutters on windowed segments;
                                // solid masonry (incl. Valere) remains 100% immune with 0 ShockSolver invocations!
                                // Heavy ordnance (>= 60f) solves BOTH FramedWindowUnit slots AND neighboring solid WallCells
                                // with strict single-authority MemberKind per (cu, cv).
                                if (segHasWindows)
                                {
                                    WallBaySegment capturedSeg = hitSeg;
                                    ConstructiveWallProfile capturedProf = hitProf;
                                    bool capturedHasOvr = hasWinOvr;
                                    var capturedOvr = winOvr;
                                    float capturedGroundY = segTerrainY;
                                    float capturedVisYBot = segVisYBot;
                                    bool capturedAllowProcWin = allowProcWin;
                                    var capturedGrid = grid;
                                    isWindowSlot = (qCu, qCv) => ConstructiveGeometryKernel.TryGetWindowApertureForCell(
                                        in capturedSeg, in capturedProf, capturedHasOvr, in capturedOvr,
                                        in capturedGrid, qCu, qCv, out _, capturedGroundY, capturedVisYBot, capturedAllowProcWin);

                                    hitSeg.WorldToLocal(hitPt, out float hu, out float hy, out _);
                                    short centerCu = grid.UToCell(Math.Clamp(hu, hitSeg.UMin, hitSeg.UMax));
                                    short centerCv = grid.YToCell(Math.Clamp(hy, hitSeg.YBot, hitSeg.YTop));

                                    int radCellsU = zoneShockAllowed
                                        ? Math.Clamp((int)MathF.Ceiling(effRadius / MathF.Max(0.5f, grid.CellW)), 1, 3)
                                        : 0;
                                    int radCellsV = zoneShockAllowed
                                        ? Math.Clamp((int)MathF.Ceiling(effRadius / MathF.Max(0.5f, grid.CellH)), 1, 3)
                                        : 0;
                                    for (int dcv = -radCellsV; dcv <= radCellsV; dcv++)
                                    {
                                        for (int dcu = -radCellsU; dcu <= radCellsU; dcu++)
                                        {
                                            short cu = (short)(centerCu + dcu);
                                            short cv = (short)(centerCv + dcv);
                                            if (!grid.OverlapsCell(in hitSeg, cu, cv)) continue;
                                            if (!ConstructiveGeometryKernel.TryGetWindowApertureForCell(
                                                in hitSeg, in hitProf, hasWinOvr, in winOvr, in grid, cu, cv, out var winSpec, segTerrainY, segVisYBot, allowProcWin))
                                            {
                                                continue;
                                            }
                                            _shockUpdateScratch.Clear();
                                            if (WallCellShockSolver.SolveFramedWindowImpact(
                                                in hitSeg, in winSpec, in grid, bId, (byte)z, cu, cv, hitPt, effRadius, rawDamage, in matProfile,
                                                _decomposedCells, _shockUpdateScratch, out int winDetached, countInvocation: !countedSolverThisBldg) > 0)
                                            {
                                                countedSolverThisBldg = true;
                                                if (zoneShockAllowed)
                                                {
                                                    windowMasonryDetached += winDetached;
                                                }
                                                RecordUpdates(_shockUpdateScratch);
                                            }
                                        }
                                    }

                                    if (!zoneShockAllowed)
                                    {
                                        continue;
                                    }
                                }
                                else if (!zoneShockAllowed)
                                {
                                    continue;
                                }

                                int newlyDetached = 0;
                                float talusX = 0f, talusZ = 0f, talusRad = 0f, talusPeak = 0f;
                                if (!grid.IsProcWindowAligned)
                                {
                                    var fortressRecipe = GetOrLoadFortressRecipe();
                                    int changedCells = WallCellShockSolver.SolveImpact(
                                        fortressRecipe,
                                        bId,
                                        (byte)z,
                                        in hitSeg,
                                        hitPt,
                                        effRadius,
                                        rawDamage,
                                        in matProfile,
                                        terrain,
                                        _decomposedCells,
                                        _shockUpdateScratch,
                                        out newlyDetached,
                                        out talusX,
                                        out talusZ,
                                        out talusRad,
                                        out talusPeak,
                                        isWindowSlot: isWindowSlot,
                                        countInvocation: !countedSolverThisBldg);
                                    if (changedCells > 0)
                                    {
                                        countedSolverThisBldg = true;
                                        RecordUpdates(_shockUpdateScratch);
                                    }
                                }

                                if ((newlyDetached > 0 || (zoneShockAllowed && windowMasonryDetached > 0)) && outRubbleStamps is not null)
                                {
                                    float stampX = newlyDetached > 0 ? talusX : hitPt.X + hitSeg.N_Out.X * 0.65f;
                                    float stampZ = newlyDetached > 0 ? talusZ : hitPt.Z + hitSeg.N_Out.Z * 0.65f;
                                    float stampRad = newlyDetached > 0
                                        ? talusRad
                                        : Math.Clamp(0.85f + windowMasonryDetached * 0.04f, 0.9f, 2.2f);
                                    float stampPeak = newlyDetached > 0
                                        ? talusPeak
                                        : Math.Clamp(0.18f + windowMasonryDetached * 0.015f, 0.20f, 0.55f);

                                    const float MaxRubbleTalusMeters = 1.05f;
                                    float existingRubble = EstimateExistingRubbleHeight(terrain, outRubbleStamps, stampX, stampZ);
                                    float headroom = MathF.Max(0f, MaxRubbleTalusMeters - existingRubble);
                                    if (headroom >= 0.15f)
                                    {
                                        float clampedPeak = MathF.Min(stampPeak, headroom);
                                        outRubbleStamps.Add(new TerrainStampEvent
                                        {
                                            Kind = (byte)TerrainStampKind.RubbleTalus,
                                            X = stampX,
                                            Z = stampZ,
                                            Radius = stampRad,
                                            Depth = clampedPeak,
                                            Yaw = MathF.Atan2(hitSeg.N_Out.Z, hitSeg.N_Out.X)
                                        });
                                    }
                                }
                            }

                            // CornerQuoinColumn shock + cross-bay/cross-zone shear propagation (>= material threshold near an architectural corner)
                            if (rawDamage >= ConstructiveMaterialProfile.ForClass(CgaMaterialClass.TimberOrGlass).DamageThreshold && topo.CornerQuoins.Length > 0)
                            {
                                float quoinHitRad = MathF.Min(effRadius, 1.85f);
                                float quoinHitRadSq = quoinHitRad * quoinHitRad;
                                var quoins = topo.CornerQuoins;
                                for (int qi = 0; qi < quoins.Length; qi++)
                                {
                                    ref readonly var qNode = ref quoins[qi];
                                    bool aCol = (nextCollapsed & (1UL << qNode.ZoneA)) != 0UL;
                                    bool bCol = (nextCollapsed & (1UL << qNode.ZoneB)) != 0UL;
                                    if (aCol && bCol)
                                    {
                                        continue;
                                    }
                                    if (!ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in b, in zones[qNode.ZoneA]) &&
                                        !ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in b, in zones[qNode.ZoneB]))
                                    {
                                        continue;
                                    }
                                    var qMatClass = !aCol ? zones[qNode.ZoneA].MaterialClass : zones[qNode.ZoneB].MaterialClass;
                                    var qProfile = ConstructiveMaterialProfile.ForClass(qMatClass);
                                    if (rawDamage < qProfile.DamageThreshold)
                                    {
                                        continue;
                                    }
                                    if (hitPt.Y < qNode.YBot - quoinHitRad || hitPt.Y > qNode.YTop + quoinHitRad)
                                    {
                                        continue;
                                    }
                                    float qdx = hitPt.X - qNode.CornerOuterXz.X;
                                    float qdz = hitPt.Z - qNode.CornerOuterXz.Z;
                                    if (qdx * qdx + qdz * qdz > quoinHitRadSq)
                                    {
                                        continue;
                                    }

                                    anyMaterialShockAllowed = true;
                                    _shockUpdateScratch.Clear();
                                    bool majorShear = WallCellShockSolver.SolveCornerQuoinImpact(
                                        in qNode, hitPt, effRadius, rawDamage, in qProfile, _decomposedCells, _shockUpdateScratch,
                                        out _, countInvocation: !countedSolverThisBldg);
                                    if (_shockUpdateScratch.Count > 0)
                                    {
                                        countedSolverThisBldg = true;
                                        RecordUpdates(_shockUpdateScratch);

                                        // Cross-bay / cross-zone corner shear weakens both Wing A and Wing B bordering cells
                                        if (majorShear)
                                        {
                                            _ = GetOrLoadFortressRecipe();
                                            PropagateCornerShearToWing(
                                                bId, qNode.ZoneA, qNode.SegA, in b, zones, nextCollapsed,
                                                new Vector3(qNode.CornerOuterXz.X, Math.Clamp(hitPt.Y, qNode.YBot + 0.25f, qNode.YTop - 0.25f), qNode.CornerOuterXz.Z) + qNode.WingADir * 0.45f,
                                                effRadius * 0.85f, rawDamage * 0.85f, terrain, RecordUpdates);
                                            if (qNode.ZoneB != qNode.ZoneA || qNode.SegB != qNode.SegA)
                                            {
                                                PropagateCornerShearToWing(
                                                    bId, qNode.ZoneB, qNode.SegB, in b, zones, nextCollapsed,
                                                    new Vector3(qNode.CornerOuterXz.X, Math.Clamp(hitPt.Y, qNode.YBot + 0.25f, qNode.YTop - 0.25f), qNode.CornerOuterXz.Z) + qNode.WingBDir * 0.45f,
                                                    effRadius * 0.85f, rawDamage * 0.85f, terrain, RecordUpdates);
                                            }
                                        }
                                    }
                                }
                            }

                            // Hierarchical SupportDAG & FloorSlabQuadrant bearing cascade
                            if ((anyMaterialShockAllowed || newlyCollapsed != 0UL) && (cellBreachChanged || newlyCollapsed != 0UL))
                            {
                                Span<float> bayBearing = bayBearingBuf.Slice(0, zones.Length);
                                for (int z = 0; z < zones.Length; z++)
                                {
                                    if ((nextCollapsed & (1UL << z)) != 0UL)
                                    {
                                        bayBearing[z] = 0f;
                                    }
                                    else if (zones[z].Kind == CgaZoneKind.WallBay && HasZoneDecomposedCells(bId, (byte)z))
                                    {
                                        bayBearing[z] = ComputeWallBayBearingIntegrity(bId, (byte)z, terrain);
                                        if (bayBearing[z] < SionCityCatalog.WallBayBearingFailureThreshold)
                                        {
                                            nextCollapsed |= 1UL << z;
                                            nextDamaged |= 1UL << z;
                                            if (state!.ZoneHp is not null && z < state.ZoneHp.Length)
                                            {
                                                state.ZoneHp[z] = 0f;
                                            }
                                        }
                                    }
                                    else
                                    {
                                        bayBearing[z] = 1f;
                                    }
                                }

                                // Evaluate FloorSlab quadrants whose perimeter bays failed OR whose 4 quadrants are all destroyed
                                for (int z = 0; z < zones.Length; z++)
                                {
                                    if (zones[z].Kind != CgaZoneKind.FloorSlab ||
                                        (nextCollapsed & (1UL << z)) != 0UL ||
                                        !ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in b, in zones[z]))
                                    {
                                        continue;
                                    }
                                    byte unsupQuads = _catalog.EvaluateSlabQuadrantSupport(bId, z, nextCollapsed, bayBearing);
                                    if (unsupQuads == 0 && !HasZoneDecomposedCells(bId, (byte)z))
                                    {
                                        continue;
                                    }
                                    int qCount = topo.TryGetSlabMeta((byte)z, out var slabMeta)
                                        ? Math.Clamp((int)slabMeta.QuadCount, 1, 4)
                                        : 4;
                                    FloorSlabZoneGeometry slabGeom = _catalog.GetFloorSlabGeometry(bId, (byte)z);
                                    int collapsedQuads = 0;
                                    for (byte q = 0; q < qCount; q++)
                                    {
                                        if (((unsupQuads >> q) & 1) != 0)
                                        {
                                            _shockUpdateScratch.Clear();
                                            if (WallCellShockSolver.SolveFloorSlabQuadImpact(
                                                in zones[z], bId, (byte)z, q, hitPt, effRadius, rawDamage,
                                                forcePerimeterCollapse: true, _decomposedCells, _shockUpdateScratch,
                                                out _, countInvocation: false, slabGeom: slabGeom,
                                                cachedBoxes: _catalog.GetFloorSlabQuadBoxes(bId, (byte)z, q)) > 0)
                                            {
                                                RecordUpdates(_shockUpdateScratch);
                                            }
                                        }
                                        var qKey = new WallCellKey(bId, (byte)z, q, 0, 0, (byte)ConstructiveMemberKind.FloorSlabQuadrant);
                                        if (_decomposedCells.TryGetValue(qKey, out var existingQ) &&
                                            existingQ.MissingCount >= ConstructiveKitCatalog.FloorSlabQuadPrimitiveCount)
                                        {
                                            collapsedQuads++;
                                        }
                                    }
                                    if (collapsedQuads >= qCount)
                                    {
                                        nextCollapsed |= 1UL << z;
                                        nextDamaged |= 1UL << z;
                                        if (state?.ZoneHp is not null && z < state.ZoneHp.Length)
                                        {
                                            state.ZoneHp[z] = 0f;
                                        }
                                    }
                                }

                                ulong cascaded = _catalog.ComputeUnsupportedCollapsedMask(bId, nextCollapsed);
                                if (cascaded != nextCollapsed)
                                {
                                    ulong extra = cascaded & ~nextCollapsed;
                                    nextCollapsed = cascaded;
                                    nextDamaged |= extra;
                                    if (state?.ZoneHp is not null)
                                    {
                                        for (int z = 0; z < zones.Length && z < state.ZoneHp.Length; z++)
                                        {
                                            if ((extra & (1UL << z)) != 0UL)
                                            {
                                                state.ZoneHp[z] = 0f;
                                            }
                                        }
                                    }
                                }

                                if (nextCollapsed != prevCollapsed || nextDamaged != prevDamaged)
                                {
                                    if (state is null)
                                    {
                                        state = new BuildingDamageState();
                                        _buildings[bId] = state;
                                    }
                                    if (nextCollapsed != state.CollapsedMask || nextDamaged != state.DamagedMask)
                                    {
                                        newlyCollapsed = nextCollapsed & ~prevCollapsed;
                                        state.CollapsedMask = nextCollapsed;
                                        state.DamagedMask = nextDamaged;
                                        _collapsedMasks[bId] = nextCollapsed;
                                        maskChanged = true;
                                        if (newlyCollapsed != 0UL)
                                        {
                                            _tileColVersions[tileIdx]++;
                                            ColVersion++;
                                            _tileRenderVersions[tileIdx]++;
                                            _tileHasCollapsed[tileIdx] = true;
                                            if (!pushedOccupancyDirty)
                                            {
                                                PushOccupancyDirtyRect(in b, blastDirtyBatchStart);
                                                pushedOccupancyDirty = true;
                                            }
                                        }
                                    }
                                }
                            }
                        }

                        if (cellBreachChanged)
                        {
                            _tileColVersions[tileIdx]++;
                            ColVersion++;
                            _tileRenderVersions[tileIdx]++;
                            if (groundBandBreachChanged && !pushedOccupancyDirty)
                            {
                                PushOccupancyDirtyRect(in b, blastDirtyBatchStart);
                                pushedOccupancyDirty = true;
                            }
                        }
                        if (maskChanged || damageVisualChanged || cellBreachChanged)
                        {
                            _tileDamageVersions[tileIdx]++;
                        }
                        if (maskChanged || cellBreachChanged)
                        {
                            _bldgRenderVersions[bId]++;
                            RenderVersion++;
                            changedBuildings++;

                            outFractures?.Add(BuildBuildingFractureEvent(
                                in b,
                                zones,
                                nextCollapsed,
                                nextDamaged,
                                newlyCollapsed,
                                hitPt,
                                hitMatClass,
                                rawDamage));

                            if (newlyCollapsed != 0UL && outRubbleStamps is not null)
                            {
                                EmitRubbleStampsForNewlyCollapsed(in b, zones, newlyCollapsed, nextCollapsed == allMask, terrain, outRubbleStamps);
                            }
                        }
                    }
                }
            }

            return changedBuildings;
        }

        private static BuildingFractureEvent BuildBuildingFractureEvent(
            in CgaBuildingMeta b,
            ReadOnlySpan<CgaZoneMeta> zones,
            ulong nextCollapsed,
            ulong nextDamaged,
            ulong newlyCollapsed,
            Vector3 hitPt,
            CgaMaterialClass hitMatClass,
            float rawDamage)
        {
            float leanDirX = 0f;
            float leanDirZ = 0f;
            float collapseStrength = 0f;
            uint collapseSeed = 0u;
            byte collapseFlags = 0;

            if (newlyCollapsed != 0UL)
            {
                int baseWallTotal = 0;
                int survivingBaseWalls = 0;
                int destroyedBaseWalls = 0;
                int newlyCollapsedBaseWalls = 0;
                int newlyCollapsedUpperZones = 0;
                bool plinthExists = false;
                bool plinthAlive = false;

                float survSumX = 0f, survSumZ = 0f, survMass = 0f;
                float destSumX = 0f, destSumZ = 0f, destMass = 0f;
                float newlyCollapsedMass = 0f;
                float totalBuildingMass = 0f;

                for (int z = 0; z < zones.Length; z++)
                {
                    ulong bit = 1UL << z;
                    ref readonly var zm = ref zones[z];
                    float mass = MathF.Max(100f, zm.MassKg);
                    totalBuildingMass += mass;
                    bool isCollapsed = (nextCollapsed & bit) != 0UL;
                    bool isNewlyCollapsed = (newlyCollapsed & bit) != 0UL;
                    if (isNewlyCollapsed)
                    {
                        newlyCollapsedMass += mass;
                    }

                    if (zm.Kind == CgaZoneKind.Plinth)
                    {
                        plinthExists = true;
                        if (!isCollapsed)
                        {
                            plinthAlive = true;
                        }
                        continue;
                    }

                    bool isBaseWall = false;
                    if (zm.Kind == CgaZoneKind.WallBay)
                    {
                        ulong effSupport = (zm.SupportMask & ~b.GroundAnchoredMask) != 0UL
                            ? (zm.SupportMask & ~b.GroundAnchoredMask)
                            : zm.SupportMask;
                        isBaseWall = ((effSupport | bit) & b.GroundAnchoredMask) != 0UL;
                    }

                    if (isBaseWall)
                    {
                        baseWallTotal++;
                        float mx = 0.5f * (zm.BoundsMin.X + zm.BoundsMax.X);
                        float mz = 0.5f * (zm.BoundsMin.Z + zm.BoundsMax.Z);
                        if (isCollapsed)
                        {
                            destroyedBaseWalls++;
                            destSumX += mx * mass;
                            destSumZ += mz * mass;
                            destMass += mass;
                            if (isNewlyCollapsed)
                            {
                                newlyCollapsedBaseWalls++;
                            }
                        }
                        else
                        {
                            survivingBaseWalls++;
                            survSumX += mx * mass;
                            survSumZ += mz * mass;
                            survMass += mass;
                        }
                    }
                    else if (isNewlyCollapsed)
                    {
                        newlyCollapsedUpperZones++;
                    }
                }

                ulong allMask = zones.Length == 64 ? ulong.MaxValue : ((1UL << zones.Length) - 1UL);
                bool plinthLost = plinthExists && !plinthAlive;
                bool totalCollapse = nextCollapsed == allMask ||
                    plinthLost ||
                    (baseWallTotal > 0 && survivingBaseWalls == 0);

                BuildingCollapseFlags flags = BuildingCollapseFlags.None;
                if (newlyCollapsedBaseWalls > 0 || (destroyedBaseWalls > 0 && newlyCollapsedUpperZones > 0))
                {
                    flags |= BuildingCollapseFlags.BaseFailureTopple;
                }
                if (newlyCollapsedUpperZones > 0 && newlyCollapsedBaseWalls == 0)
                {
                    flags |= BuildingCollapseFlags.UpperShearDrop;
                }
                if (totalCollapse)
                {
                    flags |= BuildingCollapseFlags.TotalCollapse;
                }
                collapseFlags = (byte)flags;

                Vector2 leanDir = Vector2.Zero;
                if (!totalCollapse && survivingBaseWalls > 0 && destroyedBaseWalls > 0 && survMass > 0f && destMass > 0f)
                {
                    Vector2 survCentroid = new(survSumX / survMass, survSumZ / survMass);
                    Vector2 destCentroid = new(destSumX / destMass, destSumZ / destMass);
                    leanDir = destCentroid - survCentroid;
                }

                if (leanDir.LengthSquared() <= 1e-4f)
                {
                    float bx = 0.5f * (b.BoundsMin.X + b.BoundsMax.X);
                    float bz = 0.5f * (b.BoundsMin.Z + b.BoundsMax.Z);
                    leanDir = new Vector2(bx - hitPt.X, bz - hitPt.Z);
                    if (leanDir.LengthSquared() <= 1e-4f)
                    {
                        float angle = (b.BuildingId * 2.3999632f) % MathF.Tau;
                        leanDir = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
                    }
                }

                leanDir = Vector2.Normalize(leanDir);
                leanDirX = leanDir.X;
                leanDirZ = leanDir.Y;

                float massFrac = totalBuildingMass > 0f
                    ? Math.Clamp(newlyCollapsedMass / totalBuildingMass, 0f, 1f)
                    : Math.Clamp(BitOperations.PopCount(newlyCollapsed) / (float)Math.Max(1, zones.Length), 0f, 1f);
                float dmgFactor = Math.Clamp(rawDamage / 250f, 0f, 1f);
                collapseStrength = Math.Clamp(0.65f * massFrac + 0.35f * dmgFactor, 0.10f, 1f);
                if (totalCollapse)
                {
                    collapseStrength = MathF.Max(collapseStrength, 0.75f);
                }

                collapseSeed = HashCollapseSeed(b.BuildingId, nextCollapsed, newlyCollapsed);
            }

            return new BuildingFractureEvent
            {
                BuildingId = b.BuildingId,
                CollapsedMask = nextCollapsed,
                DamagedMask = nextDamaged,
                NewlyCollapsedMask = newlyCollapsed,
                ImpactX = hitPt.X,
                ImpactY = hitPt.Y,
                ImpactZ = hitPt.Z,
                MaterialClass = (byte)hitMatClass,
                LeanDirX = leanDirX,
                LeanDirZ = leanDirZ,
                CollapseStrength = collapseStrength,
                CollapseSeed = collapseSeed,
                CollapseFlags = collapseFlags
            };
        }

        private static uint HashCollapseSeed(ushort buildingId, ulong collapsedMask, ulong newlyCollapsedMask)
        {
            ulong h = 0x9E3779B97F4A7C15UL ^ ((ulong)buildingId * 0xBF58476D1CE4E5B9UL);
            h ^= collapsedMask * 0x94D049BB133111EBUL;
            h = (h ^ (h >> 30)) * 0xBF58476D1CE4E5B9UL;
            h ^= newlyCollapsedMask * 0xD6E8FEB86659FD93UL;
            h = (h ^ (h >> 27)) * 0x94D049BB133111EBUL;
            h ^= h >> 31;
            uint seed = (uint)(h ^ (h >> 32));
            return seed == 0u ? 1u : seed;
        }

        private static void EmitRubbleStampsForNewlyCollapsed(
            in CgaBuildingMeta b,
            ReadOnlySpan<CgaZoneMeta> zones,
            ulong newlyCollapsed,
            bool fullyCollapsed,
            TerrainField? terrain,
            List<TerrainStampEvent> outRubbleStamps)
        {
            const float MaxRubblePerBuildingMeters = 1.85f;

            Vector3 sumPos = Vector3.Zero;
            float totalMass = 0f;
            float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
            float minZ = float.PositiveInfinity, maxZ = float.NegativeInfinity;
            int groundZoneHits = 0;
            int newlyUpperCount = 0;

            for (int z = 0; z < zones.Length; z++)
            {
                if ((newlyCollapsed & (1UL << z)) == 0UL)
                {
                    continue;
                }
                ref readonly var zm = ref zones[z];
                bool isGroundAdjacent = zm.Kind == CgaZoneKind.Plinth ||
                    zm.Kind == CgaZoneKind.InteriorCore ||
                    zm.BoundsMin.Y <= b.GroundY + 5.5f;
                if (!isGroundAdjacent)
                {
                    newlyUpperCount++;
                }
                if (!isGroundAdjacent && !fullyCollapsed)
                {
                    continue;
                }

                groundZoneHits++;
                Vector3 c = 0.5f * (zm.BoundsMin + zm.BoundsMax);
                float w = MathF.Max(100f, zm.MassKg);
                sumPos += c * w;
                totalMass += w;
                if (zm.BoundsMin.X < minX) minX = zm.BoundsMin.X;
                if (zm.BoundsMax.X > maxX) maxX = zm.BoundsMax.X;
                if (zm.BoundsMin.Z < minZ) minZ = zm.BoundsMin.Z;
                if (zm.BoundsMax.Z > maxZ) maxZ = zm.BoundsMax.Z;
            }

            if (groundZoneHits == 0 && newlyUpperCount >= 2)
            {
                for (int z = 0; z < zones.Length; z++)
                {
                    if ((newlyCollapsed & (1UL << z)) == 0UL)
                    {
                        continue;
                    }
                    ref readonly var zm = ref zones[z];
                    groundZoneHits++;
                    Vector3 c = 0.5f * (zm.BoundsMin + zm.BoundsMax);
                    float w = MathF.Max(100f, zm.MassKg);
                    sumPos += c * w;
                    totalMass += w;
                    if (zm.BoundsMin.X < minX) minX = zm.BoundsMin.X;
                    if (zm.BoundsMax.X > maxX) maxX = zm.BoundsMax.X;
                    if (zm.BoundsMin.Z < minZ) minZ = zm.BoundsMin.Z;
                    if (zm.BoundsMax.Z > maxZ) maxZ = zm.BoundsMax.Z;
                }
            }

            if (groundZoneHits == 0 || totalMass <= 0f)
            {
                return;
            }

            Vector3 center = sumPos / totalMass;
            float existingRubble = EstimateExistingRubbleHeight(terrain, outRubbleStamps, center.X, center.Z);
            float remainingRubbleBudget = MathF.Max(0f, MaxRubblePerBuildingMeters - existingRubble);
            if (remainingRubbleBudget < 0.12f)
            {
                return;
            }

            float halfSpanX = 0.5f * (maxX - minX);
            float halfSpanZ = 0.5f * (maxZ - minZ);
            float radius = Math.Clamp(MathF.Max(halfSpanX, halfSpanZ) * 0.92f, 3.0f, 15.0f);
            float rawDelta = fullyCollapsed
                ? Math.Clamp(0.85f + MathF.Min(1.00f, (b.RoofY - b.GroundY) * 0.055f), 0.75f, MaxRubblePerBuildingMeters)
                : Math.Clamp(0.50f + groundZoneHits * 0.12f, 0.50f, 1.45f);
            float heightDelta = MathF.Min(rawDelta, remainingRubbleBudget);

            outRubbleStamps.Add(new TerrainStampEvent
            {
                Kind = (byte)TerrainStampKind.Rubble,
                X = center.X,
                Z = center.Z,
                Radius = radius,
                Depth = heightDelta,
                Yaw = (b.BuildingId * 0.73f) % MathF.Tau
            });
            outRubbleStamps.Add(new TerrainStampEvent
            {
                Kind = (byte)TerrainStampKind.Scorch,
                X = center.X,
                Z = center.Z,
                Radius = Math.Clamp(radius * 0.42f, 1.5f, 4.0f)
            });
        }

        private static float EstimateExistingRubbleHeight(
            TerrainField? terrain,
            List<TerrainStampEvent>? pendingStamps,
            float x,
            float z)
        {
            float total = 0f;
            if (terrain is not null)
            {
                total += terrain.SampleRubbleHeight(x, z);
            }
            if (pendingStamps is not null)
            {
                for (int i = 0; i < pendingStamps.Count; i++)
                {
                    var st = pendingStamps[i];
                    if (st.Kind != (byte)TerrainStampKind.Rubble &&
                        st.Kind != (byte)TerrainStampKind.RubbleTalus)
                    {
                        continue;
                    }
                    float r = MathF.Max(0.1f, st.Radius);
                    float dx = x - st.X;
                    float dz = z - st.Z;
                    float r2 = (dx * dx + dz * dz) / (r * r);
                    if (r2 >= 1f)
                    {
                        continue;
                    }
                    float env = 1f - r2;
                    env *= env;
                    total += MathF.Max(0f, st.Depth) * env;
                }
            }
            return total;
        }

        public bool ApplyFractureState(ushort buildingId, ulong collapsedMask, ulong damagedMask)
        {
            if (buildingId >= _catalog.Buildings.Count)
            {
                return false;
            }

            var b = _catalog.Buildings[buildingId];
            ulong allMask = b.ZoneCount == 64 ? ulong.MaxValue : ((1UL << b.ZoneCount) - 1UL);
            collapsedMask &= allMask;
            damagedMask = (damagedMask & allMask) | collapsedMask;

            _buildings.TryGetValue(buildingId, out var existing);
            ulong prevCollapsed = existing?.CollapsedMask ?? 0UL;
            ulong prevDamaged = existing?.DamagedMask ?? 0UL;

            // Monotonic within a match unless RepairAll is called
            ulong nextCollapsed = prevCollapsed | collapsedMask;
            ulong nextDamaged = prevDamaged | damagedMask | nextCollapsed;

            if (nextCollapsed == prevCollapsed && nextDamaged == prevDamaged)
            {
                return false;
            }

            if (existing is null)
            {
                existing = new BuildingDamageState();
                _buildings[buildingId] = existing;
            }
            existing.CollapsedMask = nextCollapsed;
            existing.DamagedMask = nextDamaged;
            _collapsedMasks[buildingId] = nextCollapsed;

            if (existing.ZoneHp is not null)
            {
                var zones = _catalog.GetZonesForBuilding(buildingId);
                for (int z = 0; z < zones.Length; z++)
                {
                    ulong bit = 1UL << z;
                    if ((nextCollapsed & bit) != 0UL)
                    {
                        existing.ZoneHp[z] = 0f;
                    }
                    else if ((nextDamaged & bit) != 0UL && existing.ZoneHp[z] > zones[z].MaxHp * 0.5f)
                    {
                        existing.ZoneHp[z] = zones[z].MaxHp * 0.5f;
                    }
                }
            }

            int tileIdx = b.Tz * SionCityCatalog.TileGrid + b.Tx;
            if (nextCollapsed != prevCollapsed)
            {
                _tileColVersions[tileIdx]++;
                ColVersion++;
                _tileRenderVersions[tileIdx]++;
                if (nextCollapsed != 0UL)
                {
                    _tileHasCollapsed[tileIdx] = true;
                }
                PushOccupancyDirtyRect(in b);
            }
            _tileDamageVersions[tileIdx]++;
            _bldgRenderVersions[buildingId]++;
            RenderVersion++;
            return true;
        }

        public bool ApplyWallCellMissingMask(in WallCellKey key, ulong missingLo, ulong missingHi)
        {
            if (key.BuildingId >= _catalog.Buildings.Count)
            {
                return false;
            }
            ulong hi = missingHi & WallCellState.HighMaskBits;
            if (_decomposedCells.TryGetValue(key, out var existing) &&
                existing.MissingLo == missingLo &&
                existing.MissingHi == hi)
            {
                return false;
            }

            if (existing is null)
            {
                _decomposedCells[key] = new WallCellState(key, missingLo, hi);
                _bldgHasDecomposed[key.BuildingId] = true;
                MarkBuildingDecomposedListed(key.BuildingId);
                if (!_cellsByBuilding.TryGetValue(key.BuildingId, out var list))
                {
                    list = new List<WallCellKey>(8);
                    _cellsByBuilding[key.BuildingId] = list;
                }
                list.Add(key);
            }
            else
            {
                existing.MissingLo = missingLo;
                existing.MissingHi = hi;
            }

            var b = _catalog.Buildings[key.BuildingId];
            int tileIdx = b.Tz * SionCityCatalog.TileGrid + b.Tx;
            _tileHasDecomposedCells[tileIdx] = true;
            _tileColVersions[tileIdx]++;
            ColVersion++;
            _tileRenderVersions[tileIdx]++;
            _tileDamageVersions[tileIdx]++;
            if (DoesWallCellOverlapGroundBand(key, _terrain))
            {
                PushOccupancyDirtyRect(in b);
            }
            _bldgRenderVersions[key.BuildingId]++;
            RenderVersion++;
            return true;
        }

        private bool DoesWallCellOverlapGroundBand(WallCellKey key, TerrainField? terrain)
        {
            if (key.Kind == ConstructiveMemberKind.FramedWindowUnit)
            {
                return false;
            }
            if (key.CellV <= 0)
            {
                return true;
            }
            TerrainField? t = terrain ?? _terrain;
            if (t is null || key.Kind != ConstructiveMemberKind.WallCell)
            {
                return false;
            }
            if (!_catalog.TryGetConstructiveZoneData(key.BuildingId, key.ZoneIndex, out var zData) ||
                key.SegIndex >= zData.Segments.Length)
            {
                return false;
            }
            var zones = _catalog.GetZonesForBuilding(key.BuildingId);
            if (key.ZoneIndex >= zones.Length)
            {
                return false;
            }
            ref readonly var zm = ref zones[key.ZoneIndex];
            ref readonly var seg = ref zData.Segments[key.SegIndex];
            var prof = _catalog.ConstructiveProfiles[zData.ProfileIndices[key.SegIndex]];
            var topo = _catalog.GetConstructiveTopology(key.BuildingId);
            bool hasOvr = topo.TryGetWinOverride(key.ZoneIndex, key.SegIndex, out _);
            bool allowProcWin = _catalog.SupportsZoneProceduralWindows(key.BuildingId, key.ZoneIndex, in zm);
            float visYBot = _catalog.GetSegmentVisYBot(in seg, t);
            var grid = SegmentCellGrid.ForSegment(in seg, in prof, hasOvr, visYBot, allowProcWin);
            grid.GetCellBoundsU(key.CellU, out float u0, out float u1);
            grid.GetCellBoundsY(in seg, key.CellV, out float y0, out float y1);
            if (y1 - y0 < 0.02f)
            {
                return false;
            }
            float segUMin = MathF.Min(seg.UMin, seg.UMinInner);
            float segUMax = MathF.Max(seg.UMax, seg.UMaxInner);
            u0 = Math.Clamp(u0, segUMin, segUMax);
            u1 = Math.Clamp(u1, segUMin, segUMax);

            float gMin = float.PositiveInfinity;
            float gMax = float.NegativeInfinity;
            ReadOnlySpan<float> uSamples = stackalloc float[3] { u0, 0.5f * (u0 + u1), u1 };
            ReadOnlySpan<float> dSamples = stackalloc float[3] { 0f, 0.75f, -(seg.WallThicknessM + 0.75f) };
            for (int ui = 0; ui < 3; ui++)
            {
                for (int di = 0; di < 3; di++)
                {
                    Vector3 p = seg.LocalToWorld(uSamples[ui], 0f, dSamples[di]);
                    float g = t.SampleHeight(p.X, p.Z);
                    if (g < gMin) gMin = g;
                    if (g > gMax) gMax = g;
                }
            }
            return y1 >= gMin + 0.4f && y0 <= gMax + 2.5f;
        }

        public void ApplyScarEntries(IEnumerable<BuildingScarEntry> entries)
        {
            if (entries is null)
            {
                return;
            }
            foreach (var e in entries)
            {
                if (e.CollapsedMask != 0UL || e.DamagedMask != 0UL)
                {
                    ApplyFractureState(e.BldgId, e.CollapsedMask, e.DamagedMask);
                }
                if (e.DecomposedCells is { Count: > 0 })
                {
                    for (int i = 0; i < e.DecomposedCells.Count; i++)
                    {
                        var c = e.DecomposedCells[i];
                        var (lo, hi) = WallCellState.UnpackMissing11Bytes(c.MissingMask11);
                        ApplyWallCellMissingMask(new WallCellKey(c.BldgId, c.ZoneIndex, c.SegIndex, c.CellU, c.CellV, c.MemberKind), lo, hi);
                    }
                }
            }
        }

        public void RepairAll()
        {
            if (_buildings.Count == 0 && _decomposedCells.Count == 0)
            {
                return;
            }

            bool anyChanged = false;
            foreach (var kv in _buildings)
            {
                var b = _catalog.Buildings[kv.Key];
                int tileIdx = b.Tz * SionCityCatalog.TileGrid + b.Tx;
                if (kv.Value.CollapsedMask != 0UL)
                {
                    _tileColVersions[tileIdx]++;
                    ColVersion++;
                    _tileRenderVersions[tileIdx]++;
                }
                if (kv.Value.DamagedMask != 0UL || kv.Value.CollapsedMask != 0UL || HasAnyZoneDamage(kv.Key))
                {
                    _tileDamageVersions[tileIdx]++;
                    _bldgRenderVersions[kv.Key]++;
                    anyChanged = true;
                }
            }

            foreach (var bid in _cellsByBuilding.Keys)
            {
                var b = _catalog.Buildings[bid];
                int tileIdx = b.Tz * SionCityCatalog.TileGrid + b.Tx;
                _tileColVersions[tileIdx]++;
                ColVersion++;
                _tileRenderVersions[tileIdx]++;
                _tileDamageVersions[tileIdx]++;
                _bldgRenderVersions[bid]++;
                anyChanged = true;
            }

            _buildings.Clear();
            _decomposedCells.Clear();
            _cellsByBuilding.Clear();
            _decomposedBuildingIds.Clear();
            Array.Clear(_collapsedMasks);
            Array.Clear(_bldgHasDecomposed);
            Array.Clear(_decomposedBuildingListed);
            Array.Clear(_tileHasCollapsed);
            Array.Clear(_tileHasDecomposedCells);
            if (_occupancyDirtyRects.Count > 0)
            {
                OccupancyResetSeq++;
                _occupancyDirtyRects.Clear();
            }
            if (anyChanged)
            {
                RenderVersion++;
            }
            RepairEpoch++;
        }

        public bool HasCollapsedBuildingsInTile(int tx, int tz) =>
            (uint)tx < SionCityCatalog.TileGrid &&
            (uint)tz < SionCityCatalog.TileGrid &&
            _tileHasCollapsed[tz * SionCityCatalog.TileGrid + tx];

        public bool TileHasIntactBuildingIntersectingRay(
            int tx, int tz,
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            float maxDistance)
        {
            int idx = tz * SionCityCatalog.TileGrid + tx;
            var tMinB = _tileBoundsMin[idx];
            if (float.IsPositiveInfinity(tMinB.X))
            {
                return false;
            }
            if (!RayIntersectsAabb(ox, oy, oz, dx, dy, dz, maxDistance, tMinB, _tileBoundsMax[idx]))
            {
                return false;
            }
            var ids = _catalog.GetBuildingIdsForTile(tx, tz);
            for (int i = 0; i < ids.Count; i++)
            {
                ushort bId = (ushort)ids[i];
                if (IsBuildingFullyCollapsed(bId))
                {
                    continue;
                }
                var b = _catalog.Buildings[bId];
                if (RayIntersectsAabb(ox, oy, oz, dx, dy, dz, maxDistance, b.BoundsMin, b.BoundsMax))
                {
                    return true;
                }
            }
            return false;
        }

        public bool IntersectsAnyBuildingAabb(
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            float maxDistance)
        {
            if (_catalog.Buildings.Count == 0 || maxDistance <= 0f)
            {
                return false;
            }

            float tMin = 0f;
            float tMax = maxDistance;
            if (!SlabClip1D(ox, dx, -ArenaHalfExtent, ArenaHalfExtent, ref tMin, ref tMax)) return false;
            if (!SlabClip1D(oz, dz, -ArenaHalfExtent, ArenaHalfExtent, ref tMin, ref tMax)) return false;

            float sx = ox + dx * tMin;
            float sz = oz + dz * tMin;
            WorldToCell(sx, sz, out int cx, out int cz);

            float ex = ox + dx * tMax;
            float ez = oz + dz * tMax;
            WorldToCell(ex, ez, out int endCx, out int endCz);

            int stepX = dx > 1e-9f ? 1 : (dx < -1e-9f ? -1 : 0);
            int stepZ = dz > 1e-9f ? 1 : (dz < -1e-9f ? -1 : 0);
            float tDeltaX = stepX != 0 ? SpatialCellSize / MathF.Abs(dx) : float.PositiveInfinity;
            float tDeltaZ = stepZ != 0 ? SpatialCellSize / MathF.Abs(dz) : float.PositiveInfinity;

            float nextBx = -ArenaHalfExtent + (cx + (stepX > 0 ? 1 : 0)) * SpatialCellSize;
            float nextBz = -ArenaHalfExtent + (cz + (stepZ > 0 ? 1 : 0)) * SpatialCellSize;
            float tMaxX = stepX != 0 ? tMin + MathF.Max(0f, (nextBx - sx) / dx) : float.PositiveInfinity;
            float tMaxZ = stepZ != 0 ? tMin + MathF.Max(0f, (nextBz - sz) / dz) : float.PositiveInfinity;

            const int maxSteps = SpatialGridRes * 2 + 4;
            for (int iter = 0; iter < maxSteps; iter++)
            {
                ushort[] list = _cellBuildings[cz * SpatialGridRes + cx];
                for (int i = 0; i < list.Length; i++)
                {
                    ushort bId = list[i];
                    if (IsBuildingFullyCollapsed(bId))
                    {
                        continue;
                    }
                    var b = _catalog.Buildings[bId];
                    if (RayIntersectsAabb(ox, oy, oz, dx, dy, dz, maxDistance, b.BoundsMin, b.BoundsMax))
                    {
                        return true;
                    }
                }

                if (cx == endCx && cz == endCz)
                {
                    break;
                }

                float curT;
                if (tMaxX <= tMaxZ)
                {
                    curT = tMaxX;
                    tMaxX += tDeltaX;
                    cx += stepX;
                }
                else
                {
                    curT = tMaxZ;
                    tMaxZ += tDeltaZ;
                    cz += stepZ;
                }

                if ((uint)cx >= SpatialGridRes || (uint)cz >= SpatialGridRes || curT > tMax)
                {
                    break;
                }
            }

            return false;
        }

        public bool IsRayBlockedByBuildings(
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            float maxDistance,
            bool decodeColdTiles = true,
            Func<int, bool>? isTileResident = null) =>
            RaycastBuildingsCore(ox, oy, oz, dx, dy, dz, maxDistance, findClosest: false, decodeColdTiles, isTileResident, out _);

        public bool TryRaycastBuildings(
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            float maxDistance,
            out float hitDistance,
            bool decodeColdTiles = true,
            Func<int, bool>? isTileResident = null) =>
            RaycastBuildingsCore(ox, oy, oz, dx, dy, dz, maxDistance, findClosest: true, decodeColdTiles, isTileResident, out hitDistance);

        private bool RaycastBuildingsCore(
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            float maxDistance,
            bool findClosest,
            bool decodeColdTiles,
            Func<int, bool>? isTileResident,
            out float hitDistance)
        {
            hitDistance = maxDistance;
            if (_catalog.Buildings.Count == 0 || maxDistance <= 0f)
            {
                return false;
            }

            float tMin = 0f;
            float tMax = maxDistance;
            if (!SlabClip1D(ox, dx, -ArenaHalfExtent, ArenaHalfExtent, ref tMin, ref tMax)) return false;
            if (!SlabClip1D(oz, dz, -ArenaHalfExtent, ArenaHalfExtent, ref tMin, ref tMax)) return false;

            float sx = ox + dx * tMin;
            float sz = oz + dz * tMin;
            WorldToCell(sx, sz, out int cx, out int cz);

            float ex = ox + dx * tMax;
            float ez = oz + dz * tMax;
            WorldToCell(ex, ez, out int endCx, out int endCz);

            int stepX = dx > 1e-9f ? 1 : (dx < -1e-9f ? -1 : 0);
            int stepZ = dz > 1e-9f ? 1 : (dz < -1e-9f ? -1 : 0);
            float tDeltaX = stepX != 0 ? SpatialCellSize / MathF.Abs(dx) : float.PositiveInfinity;
            float tDeltaZ = stepZ != 0 ? SpatialCellSize / MathF.Abs(dz) : float.PositiveInfinity;

            float nextBx = -ArenaHalfExtent + (cx + (stepX > 0 ? 1 : 0)) * SpatialCellSize;
            float nextBz = -ArenaHalfExtent + (cz + (stepZ > 0 ? 1 : 0)) * SpatialCellSize;
            float tMaxX = stepX != 0 ? tMin + MathF.Max(0f, (nextBx - sx) / dx) : float.PositiveInfinity;
            float tMaxZ = stepZ != 0 ? tMin + MathF.Max(0f, (nextBz - sz) / dz) : float.PositiveInfinity;

            var pad = new Vector3(0.05f, 0.05f, 0.05f);
            ushort last0 = ushort.MaxValue;
            ushort last1 = ushort.MaxValue;
            bool hitAny = false;
            float bestDist = maxDistance;
            const int maxSteps = SpatialGridRes * 2 + 4;
            for (int iter = 0; iter < maxSteps; iter++)
            {
                ushort[] list = _cellBuildings[cz * SpatialGridRes + cx];
                for (int i = 0; i < list.Length; i++)
                {
                    ushort bId = list[i];
                    if (bId == last0 || bId == last1)
                    {
                        continue;
                    }
                    last1 = last0;
                    last0 = bId;

                    if (IsBuildingFullyCollapsed(bId))
                    {
                        continue;
                    }
                    if (!RayIntersectsAabb(ox, oy, oz, dx, dy, dz, bestDist, _bldgBoundsMin[bId] - pad, _bldgBoundsMax[bId] + pad))
                    {
                        continue;
                    }
                    int tx = _bldgTx[bId];
                    int tz = _bldgTz[bId];
                    int tIdx = tz * SionCityCatalog.TileGrid + tx;
                    var tile = Volatile.Read(ref _tileCacheFast[tIdx]);
                    if (tile is null)
                    {
                        bool shouldDecode = decodeColdTiles ||
                                            _tileHasDecomposedCells[tIdx] ||
                                            _bldgHasDecomposed[bId] ||
                                            GetCollapsedMask(bId) != 0UL ||
                                            (isTileResident is not null && isTileResident(tIdx));
                        if (!shouldDecode)
                        {
                            ulong coldCollapsed = GetCollapsedMask(bId);
                            var coldZones = _catalog.GetZonesForBuilding(bId);
                            for (int zi = 0; zi < coldZones.Length; zi++)
                            {
                                if ((coldCollapsed & (1UL << zi)) != 0UL)
                                {
                                    continue;
                                }
                                ref readonly var zm = ref coldZones[zi];
                                if (TryRaycastAabb(ox, oy, oz, dx, dy, dz, bestDist, zm.BoundsMin - pad, zm.BoundsMax + pad, out float zoneT, out _) &&
                                    zoneT < bestDist)
                                {
                                    if (!findClosest)
                                    {
                                        hitDistance = zoneT;
                                        return true;
                                    }
                                    bestDist = zoneT;
                                    hitAny = true;
                                }
                            }
                            continue;
                        }
                        if (!_catalog.TryGetTileGeometry(tx, tz, out tile) || tile is null)
                        {
                            continue;
                        }
                        Interlocked.CompareExchange(ref _tileCacheFast[tIdx], tile, null);
                        tile = Volatile.Read(ref _tileCacheFast[tIdx])!;
                    }
                    if (RaycastBuildingExact(
                        tile, bId, ox, oy, oz, dx, dy, dz, pad, findClosest,
                        ref bestDist, ref hitAny, out float earlyHitT))
                    {
                        hitDistance = earlyHitT;
                        return true;
                    }
                }

                if (cx == endCx && cz == endCz)
                {
                    break;
                }

                float curT;
                if (tMaxX <= tMaxZ)
                {
                    curT = tMaxX;
                    tMaxX += tDeltaX;
                    cx += stepX;
                }
                else
                {
                    curT = tMaxZ;
                    tMaxZ += tDeltaZ;
                    cz += stepZ;
                }

                if ((uint)cx >= SpatialGridRes || (uint)cz >= SpatialGridRes || curT > tMax || (hitAny && curT > bestDist + 0.1f))
                {
                    break;
                }
            }

            hitDistance = hitAny ? bestDist : maxDistance;
            return hitAny;
        }

        private void PropagateCornerShearToWing(
            ushort buildingId,
            byte zoneIndex,
            byte segIndex,
            in CgaBuildingMeta bldg,
            ReadOnlySpan<CgaZoneMeta> zones,
            ulong collapsedMask,
            Vector3 wingHitPt,
            float shearRadius,
            float shearDamage,
            TerrainField? terrain,
            Action<List<WallCellUpdate>> recordUpdates)
        {
            if (zoneIndex >= zones.Length || (collapsedMask & (1UL << zoneIndex)) != 0UL)
            {
                return;
            }
            if (!ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in bldg, in zones[zoneIndex]))
            {
                return;
            }
            if (!_catalog.TryGetConstructiveZoneData(buildingId, zoneIndex, out var zData) || segIndex >= zData.Segments.Length)
            {
                return;
            }
            var wingProfile = ConstructiveMaterialProfile.ForClass(zones[zoneIndex].MaterialClass);
            if (shearDamage < wingProfile.DamageThreshold)
            {
                return;
            }

            ref readonly var wingSeg = ref zData.Segments[segIndex];
            var wingProf = _catalog.ConstructiveProfiles[zData.ProfileIndices[segIndex]];
            var topo = _catalog.GetConstructiveTopology(buildingId);
            bool hasWinOvr = topo.TryGetWinOverride(zoneIndex, segIndex, out var winOvr);
            bool allowProcWin = _catalog.SupportsZoneProceduralWindows(buildingId, zoneIndex, in zones[zoneIndex]);
            bool segHasWindows = hasWinOvr || (allowProcWin && wingProf.ProcWinCols > 0);
            float segVisYBot = _catalog.GetSegmentVisYBot(in wingSeg, terrain);
            float segTerrainY = segVisYBot - 0.75f;
            var grid = SegmentCellGrid.ForSegment(in wingSeg, in wingProf, hasWinOvr, segVisYBot, allowProcWin);
            Func<short, short, bool>? isWindowSlot = null;

            if (segHasWindows)
            {
                WallBaySegment capturedSeg = wingSeg;
                ConstructiveWallProfile capturedProf = wingProf;
                bool capturedHasOvr = hasWinOvr;
                var capturedOvr = winOvr;
                float capturedGroundY = segTerrainY;
                float capturedVisYBot = segVisYBot;
                bool capturedAllowProcWin = allowProcWin;
                var capturedGrid = grid;
                isWindowSlot = (qCu, qCv) => ConstructiveGeometryKernel.TryGetWindowApertureForCell(
                    in capturedSeg, in capturedProf, capturedHasOvr, in capturedOvr,
                    in capturedGrid, qCu, qCv, out _, capturedGroundY, capturedVisYBot, capturedAllowProcWin);

                wingSeg.WorldToLocal(wingHitPt, out float hu, out float hy, out _);
                short centerCu = grid.UToCell(Math.Clamp(hu, wingSeg.UMin, wingSeg.UMax));
                short centerCv = grid.YToCell(Math.Clamp(hy, wingSeg.YBot, wingSeg.YTop));
                for (int dcv = -1; dcv <= 1; dcv++)
                {
                    for (int dcu = -1; dcu <= 1; dcu++)
                    {
                        short cu = (short)(centerCu + dcu);
                        short cv = (short)(centerCv + dcv);
                        if (!grid.OverlapsCell(in wingSeg, cu, cv)) continue;
                        if (!ConstructiveGeometryKernel.TryGetWindowApertureForCell(
                            in wingSeg, in wingProf, hasWinOvr, in winOvr, in grid, cu, cv, out var winSpec, segTerrainY, segVisYBot, allowProcWin))
                        {
                            continue;
                        }
                        _shockUpdateScratch.Clear();
                        if (WallCellShockSolver.SolveFramedWindowImpact(
                            in wingSeg, in winSpec, in grid, buildingId, zoneIndex, cu, cv, wingHitPt, shearRadius, shearDamage, in wingProfile,
                            _decomposedCells, _shockUpdateScratch, out _, countInvocation: false) > 0)
                        {
                            recordUpdates(_shockUpdateScratch);
                        }
                    }
                }
            }

            if (grid.IsProcWindowAligned)
            {
                return;
            }

            _shockUpdateScratch.Clear();
            var wingRecipe = GetOrLoadFortressRecipe();
            int changed = WallCellShockSolver.SolveImpact(
                wingRecipe,
                buildingId,
                zoneIndex,
                in wingSeg,
                wingHitPt,
                shearRadius,
                shearDamage,
                in wingProfile,
                terrain,
                _decomposedCells,
                _shockUpdateScratch,
                out _,
                out _,
                out _,
                out _,
                out _,
                isWindowSlot: isWindowSlot,
                countInvocation: false);
            if (changed > 0)
            {
                recordUpdates(_shockUpdateScratch);
            }
        }

        public float GetZoneWallBayBearingIntegrity(ushort buildingId, byte zoneIndex, TerrainField? terrain = null) =>
            ComputeWallBayBearingIntegrity(buildingId, zoneIndex, terrain);

        private float ComputeWallBayBearingIntegrity(ushort buildingId, byte zoneIndex, TerrainField? terrain = null)
        {
            if ((GetCollapsedMask(buildingId) & (1UL << zoneIndex)) != 0UL)
            {
                return 0f;
            }
            if (!_catalog.TryGetConstructiveZoneData(buildingId, zoneIndex, out var zData) || zData.Segments.Length == 0)
            {
                var zonesNoData = _catalog.GetZonesForBuilding(buildingId);
                if (zoneIndex < zonesNoData.Length &&
                    _buildings.TryGetValue(buildingId, out var bState) &&
                    bState.ZoneHp is not null &&
                    zoneIndex < bState.ZoneHp.Length)
                {
                    float maxHp = MathF.Max(1f, zonesNoData[zoneIndex].MaxHp);
                    return Math.Clamp(bState.ZoneHp[zoneIndex] / maxHp, 0f, 1f);
                }
                return 1f;
            }
            var zones = _catalog.GetZonesForBuilding(buildingId);
            bool allowProcWin = zoneIndex < zones.Length &&
                _catalog.SupportsZoneProceduralWindows(buildingId, zoneIndex, in zones[zoneIndex]);
            var topo = _catalog.GetConstructiveTopology(buildingId);
            int totalBaseCells = 0;
            float survivingFractionSum = 0f;
            int endCornerGoneBaseCells = 0;

            for (int si = 0; si < zData.Segments.Length; si++)
            {
                ref readonly var seg = ref zData.Segments[si];
                var prof = _catalog.ConstructiveProfiles[zData.ProfileIndices[si]];
                bool hasWinOvr = topo.TryGetWinOverride(zoneIndex, (byte)si, out _);
                float segVisYBot = _catalog.GetSegmentVisYBot(in seg, terrain);
                var grid = SegmentCellGrid.ForSegment(in seg, in prof, hasWinOvr, segVisYBot, allowProcWin);
                grid.GetCellRange(in seg, out short minCu, out short maxCu, out short minCv, out short maxCv);
                // Measure bearing across the lowest visible above-grade base course (skipping buried/sub-2cm plinth slivers)
                short startCv = grid.IsProcWindowAligned ? Math.Max(minCv, (short)0) : minCv;
                short baseCv = startCv;
                bool foundBaseCv = false;
                for (short cv = startCv; cv <= maxCv; cv++)
                {
                    grid.GetCellBoundsY(in seg, cv, out float y0, out float y1);
                    if (y1 - MathF.Max(y0, segVisYBot) < 0.02f)
                    {
                        continue;
                    }
                    for (short cu = minCu; cu <= maxCu; cu++)
                    {
                        if (grid.OverlapsCell(in seg, cu, cv))
                        {
                            baseCv = cv;
                            foundBaseCv = true;
                            break;
                        }
                    }
                    if (foundBaseCv)
                    {
                        break;
                    }
                }
                if (!foundBaseCv)
                {
                    // Fallback when plinth clearance (segVisYBot = maxT + 0.75m) sits above a low wall's YTop:
                    // evaluate the highest exposed course that overlaps the segment.
                    for (short cv = maxCv; cv >= startCv; cv--)
                    {
                        for (short cu = minCu; cu <= maxCu; cu++)
                        {
                            if (grid.OverlapsCell(in seg, cu, cv))
                            {
                                baseCv = cv;
                                foundBaseCv = true;
                                break;
                            }
                        }
                        if (foundBaseCv)
                        {
                            break;
                        }
                    }
                }
                if (!foundBaseCv)
                {
                    continue;
                }

                int segBaseCells = 0;
                float firstCellSurv = 1f;
                float lastCellSurv = 1f;

                for (short cu = minCu; cu <= maxCu; cu++)
                {
                    if (!grid.OverlapsCell(in seg, cu, baseCv))
                    {
                        continue;
                    }
                    totalBaseCells++;
                    float cellSurv;
                    var winKey = new WallCellKey(buildingId, zoneIndex, (byte)si, cu, baseCv, (byte)ConstructiveMemberKind.FramedWindowUnit);
                    if (_decomposedCells.TryGetValue(winKey, out var winCell))
                    {
                        // Count masonry primitives only (exclude glass 38..43 & shutters 44..47)
                        int masonryMissing = BitOperations.PopCount(winCell.MissingLo & ((1UL << 38) - 1UL));
                        cellSurv = Math.Clamp(1f - masonryMissing / 38f, 0f, 1f);
                    }
                    else
                    {
                        var wallKey = new WallCellKey(buildingId, zoneIndex, (byte)si, cu, baseCv);
                        if (_decomposedCells.TryGetValue(wallKey, out var wallCell))
                        {
                            cellSurv = Math.Clamp(1f - wallCell.MissingCount / (float)WallAssemblyRecipe.ExpectedPrimitiveCount, 0f, 1f);
                        }
                        else
                        {
                            cellSurv = 1f;
                        }
                    }

                    survivingFractionSum += cellSurv;
                    if (segBaseCells == 0)
                    {
                        firstCellSurv = cellSurv;
                    }
                    lastCellSurv = cellSurv;
                    segBaseCells++;
                }

                if (segBaseCells >= 3 && firstCellSurv <= 0.15f && lastCellSurv <= 0.15f)
                {
                    endCornerGoneBaseCells += segBaseCells;
                }
            }

            if (totalBaseCells <= 0)
            {
                return 1f;
            }
            if (endCornerGoneBaseCells * 2 >= totalBaseCells)
            {
                return 0f;
            }
            return survivingFractionSum / totalBaseCells;
        }

        private bool RaycastDecomposedFloorSlab(
            ushort buildingId,
            byte zoneIndex,
            in CgaZoneMeta slabZone,
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            ref float bestDist,
            bool findClosest,
            ref bool hitAny,
            out float fastHitT)
        {
            fastHitT = bestDist;
            var rayOrigin = new Vector3(ox, oy, oz);
            var rayDir = new Vector3(dx, dy, dz);
            FloorSlabZoneGeometry slabGeom = _catalog.GetFloorSlabGeometry(buildingId, zoneIndex);

            for (byte q = 0; q < 4; q++)
            {
                var qKey = new WallCellKey(buildingId, zoneIndex, q, 0, 0, (byte)ConstructiveMemberKind.FloorSlabQuadrant);
                if (!TryGetWallCellState(in qKey, out var qCell))
                {
                    if (ConstructiveGeometryKernel.RaycastClippedFloorSlabQuad(
                        in slabGeom, in slabZone, q, rayOrigin, rayDir, bestDist, out float tIntact))
                    {
                        if (!findClosest) { fastHitT = tIntact; return true; }
                        if (tIntact < bestDist) { bestDist = tIntact; hitAny = true; }
                    }
                    continue;
                }

                var quadBoxes = _catalog.GetFloorSlabQuadBoxes(buildingId, zoneIndex, q);
                int cnt = quadBoxes.Length;
                for (int pid = 0; pid < cnt; pid++)
                {
                    if (qCell!.IsMissing(pid) || !quadBoxes[pid].IsValid) continue;
                    if (ConstructiveGeometryKernel.RayIntersectsObb(in quadBoxes[pid], rayOrigin, rayDir, bestDist, out float tBox))
                    {
                        if (!findClosest) { fastHitT = tBox; return true; }
                        if (tBox < bestDist) { bestDist = tBox; hitAny = true; }
                    }
                }
            }
            return false;
        }

        private bool RaycastDecomposedZone(
            RcgaTileGeometry tile,
            in RcgaBuildingHeader bh,
            in RcgaZoneSlice sl,
            ushort buildingId,
            byte zoneIndex,
            SionCityCatalog.FortressWallZoneData zoneData,
            WallAssemblyRecipe recipe,
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            ref float bestDist,
            bool findClosest,
            ref bool hitAny,
            out float fastHitT)
        {
            fastHitT = bestDist;
            var segments = zoneData.Segments;
            Span<bool> segHasDecomposed = segments.Length <= 128
                ? stackalloc bool[segments.Length]
                : new bool[segments.Length];
            for (int si = 0; si < segments.Length; si++)
            {
                segHasDecomposed[si] = HasSegmentDecomposedCells(buildingId, zoneIndex, (byte)si);
            }

            var verts = tile.Vertices;
            var indices = tile.Indices;
            int idxOff = sl.ColIndexOffset;
            int idxCnt = sl.ColIndexCount;
            int vertOff = sl.ColVertOffset;
            Vector3 pOrig = bh.PosOrigin;
            Vector3 pScale = bh.PosScale;
            int triCount = idxCnt / 3;
            for (int t = 0; t < triCount; t++)
            {
                sbyte sIdx = zoneData.ColTriSegIndex[t];
                if (sIdx >= 0 && segHasDecomposed[sIdx])
                {
                    continue;
                }
                ref readonly var pv0 = ref verts[vertOff + indices[idxOff + t * 3]];
                ref readonly var pv1 = ref verts[vertOff + indices[idxOff + t * 3 + 1]];
                ref readonly var pv2 = ref verts[vertOff + indices[idxOff + t * 3 + 2]];
                var v0 = new Vector3(pOrig.X + pv0.Qx * pScale.X, pOrig.Y + pv0.Qy * pScale.Y, pOrig.Z + pv0.Qz * pScale.Z);
                var v1 = new Vector3(pOrig.X + pv1.Qx * pScale.X, pOrig.Y + pv1.Qy * pScale.Y, pOrig.Z + pv1.Qz * pScale.Z);
                var v2 = new Vector3(pOrig.X + pv2.Qx * pScale.X, pOrig.Y + pv2.Qy * pScale.Y, pOrig.Z + pv2.Qz * pScale.Z);
                if (RayIntersectsTriangleFrontFace(ox, oy, oz, dx, dy, dz, bestDist, in v0, in v1, in v2, out float triT))
                {
                    if (!findClosest)
                    {
                        fastHitT = triT;
                        return true;
                    }
                    if (triT < bestDist)
                    {
                        bestDist = triT;
                        hitAny = true;
                    }
                }
            }

            var rayOrigin = new Vector3(ox, oy, oz);
            var rayDir = new Vector3(dx, dy, dz);
            var topo = _catalog.GetConstructiveTopology(buildingId);
            var bldgZones = _catalog.GetZonesForBuilding(buildingId);
            bool hasLimeMortar = zoneIndex < bldgZones.Length &&
                ConstructiveMaterialProfile.ForClass(bldgZones[zoneIndex].MaterialClass).HasLimeMortar;
            bool allowProcWin = zoneIndex < bldgZones.Length &&
                _catalog.SupportsZoneProceduralWindows(buildingId, zoneIndex, in bldgZones[zoneIndex]);
            Span<Vector2> intactPoly = stackalloc Vector2[8];
            Span<ConstructiveLocalBox> winBoxes = stackalloc ConstructiveLocalBox[ConstructiveKitCatalog.FramedWindowPrimitiveCount];
            for (int si = 0; si < segments.Length; si++)
            {
                if (!segHasDecomposed[si])
                {
                    continue;
                }
                ref readonly var seg = ref segments[si];
                var prof = _catalog.ConstructiveProfiles[zoneData.ProfileIndices[si]];
                bool hasWinOvr = topo.TryGetWinOverride(zoneIndex, (byte)si, out var winOvr);
                float segVisYBot = _catalog.GetSegmentVisYBot(in seg);
                float segTerrainY = segVisYBot - 0.75f;
                var grid = SegmentCellGrid.ForSegment(in seg, in prof, hasWinOvr, segVisYBot, allowProcWin);
                bool peerMinDecomp = zoneData.AreAllQuoinPeersDecomposedMin(si, this, buildingId, zoneIndex);
                bool peerMaxDecomp = zoneData.AreAllQuoinPeersDecomposedMax(si, this, buildingId, zoneIndex);
                seg.WorldToLocal(rayOrigin, out float lu, out float ly, out float ld);
                float dlu = Vector3.Dot(rayDir, seg.T_U);
                float dly = rayDir.Y;
                float dld = Vector3.Dot(rayDir, seg.N_Out);

                grid.GetCellRange(in seg, out short minCu, out short maxCu, out short minCv, out short maxCv);
                for (short cv = minCv; cv <= maxCv; cv++)
                {
                    grid.GetCellBoundsY(in seg, cv, out float cellY0, out float cellY1);
                    if (cellY1 - cellY0 < 0.02f) continue;

                    bool quoinMinActive = zoneData.HasAnyActiveQuoinMin(si, this, buildingId, cellY0, cellY1);
                    bool quoinMaxActive = zoneData.HasAnyActiveQuoinMax(si, this, buildingId, cellY0, cellY1);

                    for (short cu = minCu; cu <= maxCu; cu++)
                    {
                        if (!grid.OverlapsCell(in seg, cu, cv)) continue;

                        var winKey = new WallCellKey(buildingId, zoneIndex, (byte)si, cu, cv, (byte)ConstructiveMemberKind.FramedWindowUnit);
                        if (TryGetWallCellState(in winKey, out var winCell))
                        {
                            if (ConstructiveGeometryKernel.TryGetWindowApertureForCell(
                                in seg, in prof, hasWinOvr, in winOvr, in grid, cu, cv, out var winSpec, segTerrainY, segVisYBot, allowProcWin))
                            {
                                int wCnt = ConstructiveGeometryKernel.BuildFramedWindowLocalBoxes(
                                    in seg, in winSpec, in grid, cu, cv, winBoxes);
                                for (int pid = 0; pid < wCnt; pid++)
                                {
                                    if (winCell!.IsMissing(pid) || !winBoxes[pid].IsValid) continue;
                                    ref readonly var wb = ref winBoxes[pid];
                                    float wu0 = wb.U0, wu1 = wb.U1;
                                    if (!ConstructiveGeometryKernel.TryClipUAgainstActiveQuoins(in seg, quoinMinActive, quoinMaxActive, ref wu0, ref wu1))
                                    {
                                        continue;
                                    }
                                    if (RayIntersectsLocalBox(lu, ly, ld, dlu, dly, dld, bestDist, wu0, wu1, wb.Y0, wb.Y1, wb.D0, wb.D1, out float wBoxT))
                                    {
                                        if (!findClosest) { fastHitT = wBoxT; return true; }
                                        if (wBoxT < bestDist) { bestDist = wBoxT; hitAny = true; }
                                    }
                                }
                            }
                            continue;
                        }

                        var key = new WallCellKey(buildingId, zoneIndex, (byte)si, cu, cv);
                        if (!TryGetWallCellState(in key, out var cell))
                        {
                            grid.GetCellBoundsU(cu, out float cellU0, out float cellU1);
                            int nInt = ConstructiveGeometryKernel.GetIntactCellUIntervals(
                                in seg, cellU0, cellU1, quoinMinActive, quoinMaxActive, out Vector2 int0, out Vector2 int1);
                            for (int ii = 0; ii < nInt; ii++)
                            {
                                Vector2 iv = ii == 0 ? int0 : int1;
                                int polyCount = ConstructiveGeometryKernel.TryGetIntactCellCrossSectionForUInterval(in seg, iv.X, iv.Y, intactPoly);
                                if (polyCount >= 3 &&
                                    RayIntersectsLocalConvexPrism(lu, ly, ld, dlu, dly, dld, bestDist, intactPoly, polyCount, cellY0, cellY1, out float prismT))
                                {
                                    if (!findClosest) { fastHitT = prismT; return true; }
                                    if (prismT < bestDist) { bestDist = prismT; hitAny = true; }
                                }
                            }
                            continue;
                        }

                        int primCount = Math.Min(recipe.Primitives.Length, WallAssemblyRecipe.ExpectedPrimitiveCount);
                        for (int pid = 0; pid < primCount; pid++)
                        {
                            if (cell!.IsMissing(pid)) continue;
                            if (seg.TryClipPrimitive(recipe, pid, cu, cv, out float pu0, out float pu1, out float py0, out float py1, out float pd0, out float pd1) &&
                                ConstructiveGeometryKernel.TryClipUAgainstActiveQuoins(in seg, quoinMinActive, quoinMaxActive, ref pu0, ref pu1) &&
                                RayIntersectsLocalBox(lu, ly, ld, dlu, dly, dld, bestDist, pu0, pu1, py0, py1, pd0, pd1, out float boxT))
                            {
                                if (!findClosest) { fastHitT = boxT; return true; }
                                if (boxT < bestDist) { bestDist = boxT; hitAny = true; }
                            }
                        }

                        // Anchored protruding teeth from intact right-neighbor cell (cu + 1, cv)
                        short rightCu = (short)(cu + 1);
                        if (seg.OverlapsCell(rightCu, cv, recipe.CellWidthM, recipe.CellHeightM) &&
                            !TryGetWallCellState(new WallCellKey(buildingId, zoneIndex, (byte)si, rightCu, cv), out _) &&
                            !TryGetWallCellState(new WallCellKey(buildingId, zoneIndex, (byte)si, rightCu, cv, (byte)ConstructiveMemberKind.FramedWindowUnit), out _))
                        {
                            for (int pid = 0; pid < primCount; pid++)
                            {
                                if (seg.TryClipRightNeighborTooth(recipe, pid, cu, cv, out float pu0, out float pu1, out float py0, out float py1, out float pd0, out float pd1) &&
                                    ConstructiveGeometryKernel.TryClipUAgainstActiveQuoins(in seg, quoinMinActive, quoinMaxActive, ref pu0, ref pu1) &&
                                    RayIntersectsLocalBox(lu, ly, ld, dlu, dly, dld, bestDist, pu0, pu1, py0, py1, pd0, pd1, out float boxT))
                                {
                                    if (!findClosest) { fastHitT = boxT; return true; }
                                    if (boxT < bestDist) { bestDist = boxT; hitAny = true; }
                                }
                            }
                        }

                        if (hasLimeMortar)
                        {
                            var bonds = recipe.Bonds;
                            for (int bi = 0; bi < bonds.Length; bi++)
                            {
                                ref readonly var bond = ref bonds[bi];
                                if (cell!.IsMissing(bond.NodeA) || cell.IsMissing(bond.NodeB)) continue;
                                recipe.GetAdaptedMortarDepthRange(in bond, seg.WallThicknessM, out float md0, out float md1);
                                if (seg.TryClipMortarBox(bond.MortarMinLocal, bond.MortarMaxLocal, md0, md1, cu, cv, recipe.CellWidthM, recipe.CellHeightM,
                                    out float mu0, out float mu1, out float my0, out float my1, out float mcd0, out float mcd1) &&
                                    ConstructiveGeometryKernel.TryClipUAgainstActiveQuoins(in seg, quoinMinActive, quoinMaxActive, ref mu0, ref mu1, minWidthM: 0.004f) &&
                                    RayIntersectsLocalBox(lu, ly, ld, dlu, dly, dld, bestDist, mu0, mu1, my0, my1, mcd0, mcd1, out float boxT))
                                {
                                    if (!findClosest) { fastHitT = boxT; return true; }
                                    if (boxT < bestDist) { bestDist = boxT; hitAny = true; }
                                }
                            }
                        }

                        // Closing solid miter-end cap sub-segments sealing intact neighbor walls (never suppress an intact peer!)
                        if (cell!.MissingCount > 0)
                        {
                            if (zoneData.ShouldEmitMiterCapMin(si, segHasDecomposed, peerMinDecomp) &&
                                SionCityCatalog.TryGetBreachedMiterCapSpan(in seg, isMaxEnd: false, cu, recipe.CellWidthM, out Vector2 minA, out Vector2 minB))
                            {
                                Vector3 vA0 = seg.LocalToWorld(minA.X, cellY0, minA.Y);
                                Vector3 vB0 = seg.LocalToWorld(minB.X, cellY0, minB.Y);
                                Vector3 vB1 = seg.LocalToWorld(minB.X, cellY1, minB.Y);
                                Vector3 vA1 = seg.LocalToWorld(minA.X, cellY1, minA.Y);
                                if (RayIntersectsQuadFrontFace(ox, oy, oz, dx, dy, dz, bestDist, in vA0, in vB0, in vB1, in vA1, out float capT))
                                {
                                    if (!findClosest) { fastHitT = capT; return true; }
                                    if (capT < bestDist) { bestDist = capT; hitAny = true; }
                                }
                            }
                            if (zoneData.ShouldEmitMiterCapMax(si, segHasDecomposed, peerMaxDecomp) &&
                                SionCityCatalog.TryGetBreachedMiterCapSpan(in seg, isMaxEnd: true, cu, recipe.CellWidthM, out Vector2 maxA, out Vector2 maxB))
                            {
                                Vector3 vA0 = seg.LocalToWorld(maxA.X, cellY0, maxA.Y);
                                Vector3 vB0 = seg.LocalToWorld(maxB.X, cellY0, maxB.Y);
                                Vector3 vB1 = seg.LocalToWorld(maxB.X, cellY1, maxB.Y);
                                Vector3 vA1 = seg.LocalToWorld(maxA.X, cellY1, maxA.Y);
                                if (RayIntersectsQuadFrontFace(ox, oy, oz, dx, dy, dz, bestDist, in vA0, in vB0, in vB1, in vA1, out float capT))
                                {
                                    if (!findClosest) { fastHitT = capT; return true; }
                                    if (capT < bestDist) { bestDist = capT; hitAny = true; }
                                }
                            }
                        }
                    }
                }
            }

            // Test surviving CornerQuoinColumn OBBs owned by this zone (matching Box3D BuildDecomposedZoneCollisionMesh)
            var quoins = topo.CornerQuoins;
            if (quoins.Length > 0)
            {
                Span<ConstructiveObb> qBoxes = stackalloc ConstructiveObb[ConstructiveKitCatalog.CornerQuoinPrimitiveCount];
                for (int qi = 0; qi < quoins.Length; qi++)
                {
                    ref readonly var qNode = ref quoins[qi];
                    if (qNode.ZoneA != zoneIndex) continue;
                    short minQv = (short)MathF.Floor(qNode.YBot / recipe.CellHeightM);
                    short maxQv = (short)MathF.Floor((qNode.YTop - 1e-4f) / recipe.CellHeightM);
                    for (short cv = minQv; cv <= maxQv; cv++)
                    {
                        var qKey = WallCellKey.CreateCornerQuoin(buildingId, zoneIndex, qNode.QuoinIndex, cv);
                        if (!TryGetWallCellState(in qKey, out var qCell)) continue;
                        int qCnt = ConstructiveGeometryKernel.BuildCornerQuoinWorldBoxes(in qNode, cv, recipe.CellHeightM, qBoxes);
                        for (int pid = 0; pid < qCnt; pid++)
                        {
                            if (qCell!.IsMissing(pid) || !qBoxes[pid].IsValid) continue;
                            if (ConstructiveGeometryKernel.RayIntersectsObb(in qBoxes[pid], rayOrigin, rayDir, bestDist, out float qT))
                            {
                                if (!findClosest) { fastHitT = qT; return true; }
                                if (qT < bestDist) { bestDist = qT; hitAny = true; }
                            }
                        }
                    }
                }
            }

            return false;
        }

        private static bool RayIntersectsLocalConvexPrism(
            float lu, float ly, float ld,
            float dlu, float dly, float dld,
            float maxDistance,
            ReadOnlySpan<Vector2> polyUD,
            int count,
            float minY, float maxY,
            out float hitT)
        {
            hitT = 0f;
            float tMin = 0f;
            float tMax = maxDistance;
            if (!SlabClip1D(ly, dly, minY, maxY, ref tMin, ref tMax))
            {
                return false;
            }

            for (int i = 0; i < count; i++)
            {
                Vector2 a = polyUD[i];
                Vector2 b = polyUD[(i + 1) % count];
                // Outward normal for CCW polygon edge A -> B in (u, d) is (dd, -du)
                float nu = b.Y - a.Y;
                float nd = -(b.X - a.X);
                float num = nu * (lu - a.X) + nd * (ld - a.Y);
                float den = nu * dlu + nd * dld;
                if (MathF.Abs(den) < 1e-8f)
                {
                    if (num > 1e-6f)
                    {
                        return false;
                    }
                    continue;
                }
                float tEdge = -num / den;
                if (den < 0f)
                {
                    if (tEdge > tMin) tMin = tEdge;
                }
                else
                {
                    if (tEdge < tMax) tMax = tEdge;
                }
                if (tMin > tMax)
                {
                    return false;
                }
            }

            if (tMax >= tMin && tMin > 1e-4f)
            {
                hitT = tMin;
                return true;
            }
            return false;
        }

        private static bool RayIntersectsQuadFrontFace(
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            float maxDistance,
            in Vector3 a, in Vector3 b, in Vector3 c, in Vector3 d,
            out float hitT)
        {
            hitT = maxDistance;
            bool hit = false;
            if (RayIntersectsTriangleFrontFace(ox, oy, oz, dx, dy, dz, hitT, in a, in b, in c, out float t1))
            {
                hitT = t1;
                hit = true;
            }
            if (RayIntersectsTriangleFrontFace(ox, oy, oz, dx, dy, dz, hitT, in a, in c, in d, out float t2))
            {
                hitT = t2;
                hit = true;
            }
            return hit;
        }

        private static bool RayIntersectsTriangleFrontFace(
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            float maxDistance,
            in Vector3 v0, in Vector3 v1, in Vector3 v2,
            out float hitT)
        {
            hitT = 0f;
            float e1x = v1.X - v0.X, e1y = v1.Y - v0.Y, e1z = v1.Z - v0.Z;
            float e2x = v2.X - v0.X, e2y = v2.Y - v0.Y, e2z = v2.Z - v0.Z;
            float px = dy * e2z - dz * e2y;
            float py = dz * e2x - dx * e2z;
            float pz = dx * e2y - dy * e2x;
            // CCW outward triangle: front-facing ray (dot(d, cross(e1, e2)) < 0) has det > 0.
            float det = e1x * px + e1y * py + e1z * pz;
            if (det <= 1e-7f)
            {
                return false;
            }
            float invDet = 1f / det;
            float tx = ox - v0.X, ty = oy - v0.Y, tz = oz - v0.Z;
            float u = (tx * px + ty * py + tz * pz) * invDet;
            if (u < -1e-5f || u > 1.00001f)
            {
                return false;
            }
            float qx = ty * e1z - tz * e1y;
            float qy = tz * e1x - tx * e1z;
            float qz = tx * e1y - ty * e1x;
            float v = (dx * qx + dy * qy + dz * qz) * invDet;
            if (v < -1e-5f || u + v > 1.00001f)
            {
                return false;
            }
            float t = (e2x * qx + e2y * qy + e2z * qz) * invDet;
            if (t > 1e-4f && t <= maxDistance)
            {
                hitT = t;
                return true;
            }
            return false;
        }

        private static bool RayIntersectsLocalBox(
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            float maxDistance,
            float minX, float maxX,
            float minY, float maxY,
            float minZ, float maxZ,
            out float hitT)
        {
            hitT = 0f;
            float tMin = 0f;
            float tMax = maxDistance;
            if (!SlabClip1D(ox, dx, minX, maxX, ref tMin, ref tMax)) return false;
            if (!SlabClip1D(oy, dy, minY, maxY, ref tMin, ref tMax)) return false;
            if (!SlabClip1D(oz, dz, minZ, maxZ, ref tMin, ref tMax)) return false;
            if (tMax >= tMin && tMin > 1e-4f)
            {
                hitT = tMin;
                return true;
            }
            return false;
        }

        private static bool RayIntersectsTriangle(
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            float maxDistance,
            in Vector3 v0, in Vector3 v1, in Vector3 v2,
            out float hitT)
        {
            hitT = 0f;
            float e1x = v1.X - v0.X, e1y = v1.Y - v0.Y, e1z = v1.Z - v0.Z;
            float e2x = v2.X - v0.X, e2y = v2.Y - v0.Y, e2z = v2.Z - v0.Z;
            float px = dy * e2z - dz * e2y;
            float py = dz * e2x - dx * e2z;
            float pz = dx * e2y - dy * e2x;
            float det = e1x * px + e1y * py + e1z * pz;
            if (det > -1e-7f && det < 1e-7f)
            {
                return false;
            }
            float invDet = 1f / det;
            float tx = ox - v0.X, ty = oy - v0.Y, tz = oz - v0.Z;
            float u = (tx * px + ty * py + tz * pz) * invDet;
            if (u < -1e-5f || u > 1.00001f)
            {
                return false;
            }
            float qx = ty * e1z - tz * e1y;
            float qy = tz * e1x - tx * e1z;
            float qz = tx * e1y - ty * e1x;
            float v = (dx * qx + dy * qy + dz * qz) * invDet;
            if (v < -1e-5f || u + v > 1.00001f)
            {
                return false;
            }
            float t = (e2x * qx + e2y * qy + e2z * qz) * invDet;
            if (t > 1e-4f && t <= maxDistance)
            {
                hitT = t;
                return true;
            }
            return false;
        }

        private bool RaycastBuildingExact(
            RcgaTileGeometry tile,
            ushort bId,
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            Vector3 pad,
            bool findClosest,
            ref float bestDist,
            ref bool hitAny,
            out float earlyHitT)
        {
            earlyHitT = 0f;
            ref readonly var bh = ref tile.Buildings[_bldgLocalSlot[bId]];
            ulong collapsed = GetCollapsedMask(bId);
            var zones = _catalog.GetZonesForBuilding(bId);
            var slices = tile.Slices;
            var verts = tile.Vertices;
            var indices = tile.Indices;

            for (int zi = 0; zi < zones.Length; zi++)
            {
                if ((collapsed & (1UL << zi)) != 0UL)
                {
                    continue;
                }
                ref readonly var zm = ref zones[zi];
                if (!RayIntersectsAabb(ox, oy, oz, dx, dy, dz, bestDist, zm.BoundsMin - pad, zm.BoundsMax + pad))
                {
                    continue;
                }
                ref readonly var sl = ref slices[bh.FirstZoneSliceIndex + zi];
                if (HasZoneDecomposedCells(bId, (byte)zi))
                {
                    ref readonly var zMeta = ref zones[zi];
                    if (zMeta.Kind == CgaZoneKind.FloorSlab)
                    {
                        if (RaycastDecomposedFloorSlab(
                            bId, (byte)zi, in zMeta,
                            ox, oy, oz, dx, dy, dz, ref bestDist, findClosest, ref hitAny, out float slabHitT))
                        {
                            earlyHitT = slabHitT;
                            return true;
                        }
                        continue;
                    }
                    if (_catalog.TryGetConstructiveZoneData(bId, zi, out var zoneData))
                    {
                        var fortressRecipe = GetOrLoadFortressRecipe();
                        if (RaycastDecomposedZone(
                            tile, in bh, in sl, bId, (byte)zi, zoneData, fortressRecipe,
                            ox, oy, oz, dx, dy, dz, ref bestDist, findClosest, ref hitAny, out float fastHitT))
                        {
                            earlyHitT = fastHitT;
                            return true;
                        }
                        continue;
                    }
                }
                int idxOff = sl.ColIndexOffset;
                int idxCnt = sl.ColIndexCount;
                int vertOff = sl.ColVertOffset;
                Vector3 pOrig = bh.PosOrigin;
                Vector3 pScale = bh.PosScale;
                for (int ii = 0; ii + 2 < idxCnt; ii += 3)
                {
                    ref readonly var pv0 = ref verts[vertOff + indices[idxOff + ii]];
                    ref readonly var pv1 = ref verts[vertOff + indices[idxOff + ii + 1]];
                    ref readonly var pv2 = ref verts[vertOff + indices[idxOff + ii + 2]];
                    var v0 = new Vector3(pOrig.X + pv0.Qx * pScale.X, pOrig.Y + pv0.Qy * pScale.Y, pOrig.Z + pv0.Qz * pScale.Z);
                    var v1 = new Vector3(pOrig.X + pv1.Qx * pScale.X, pOrig.Y + pv1.Qy * pScale.Y, pOrig.Z + pv1.Qz * pScale.Z);
                    var v2 = new Vector3(pOrig.X + pv2.Qx * pScale.X, pOrig.Y + pv2.Qy * pScale.Y, pOrig.Z + pv2.Qz * pScale.Z);
                    if (RayIntersectsTriangle(ox, oy, oz, dx, dy, dz, bestDist, in v0, in v1, in v2, out float triT))
                    {
                        if (!findClosest)
                        {
                            earlyHitT = triT;
                            return true;
                        }
                        if (triT < bestDist)
                        {
                            bestDist = triT;
                            hitAny = true;
                        }
                    }
                }
            }
            return false;
        }

        public static bool RayIntersectsAabb(
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            float maxDistance,
            Vector3 min, Vector3 max)
        {
            float tMin = 0f;
            float tMax = maxDistance;
            if (!SlabClip1D(ox, dx, min.X, max.X, ref tMin, ref tMax)) return false;
            if (!SlabClip1D(oy, dy, min.Y, max.Y, ref tMin, ref tMax)) return false;
            if (!SlabClip1D(oz, dz, min.Z, max.Z, ref tMin, ref tMax)) return false;
            return tMax >= tMin;
        }

        public static bool TryRaycastAabb(
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            float maxDistance,
            Vector3 min, Vector3 max,
            out float hitT,
            out Vector3 hitNormal)
        {
            hitT = 0f;
            hitNormal = default;
            float tMin = 0f;
            float tMax = maxDistance;
            int hitAxis = -1;
            float hitSign = 0f;

            if (!SlabClip1DWithAxis(ox, dx, min.X, max.X, 0, ref tMin, ref tMax, ref hitAxis, ref hitSign)) return false;
            if (!SlabClip1DWithAxis(oy, dy, min.Y, max.Y, 1, ref tMin, ref tMax, ref hitAxis, ref hitSign)) return false;
            if (!SlabClip1DWithAxis(oz, dz, min.Z, max.Z, 2, ref tMin, ref tMax, ref hitAxis, ref hitSign)) return false;

            if (tMax < tMin || tMin <= 1e-4f || tMin > maxDistance)
            {
                return false;
            }

            hitT = tMin;
            hitNormal = hitAxis switch
            {
                0 => new Vector3(hitSign, 0f, 0f),
                1 => new Vector3(0f, hitSign, 0f),
                2 => new Vector3(0f, 0f, hitSign),
                _ => new Vector3(0f, 1f, 0f)
            };
            return true;
        }

        private static bool SlabClip1DWithAxis(
            float o, float d, float minB, float maxB, int axis,
            ref float tMin, ref float tMax, ref int hitAxis, ref float hitSign)
        {
            if (MathF.Abs(d) < 1e-8f)
            {
                return o >= minB && o <= maxB;
            }
            float invD = 1f / d;
            float t1 = (minB - o) * invD;
            float t2 = (maxB - o) * invD;
            float sign = -1f;
            if (t1 > t2)
            {
                (t1, t2) = (t2, t1);
                sign = 1f;
            }
            if (t1 > tMin)
            {
                tMin = t1;
                hitAxis = axis;
                hitSign = sign;
            }
            if (t2 < tMax) tMax = t2;
            return tMax >= tMin;
        }

        internal static bool SlabClip1D(float o, float d, float minB, float maxB, ref float tMin, ref float tMax)
        {
            if (MathF.Abs(d) < 1e-8f)
            {
                return o >= minB && o <= maxB;
            }
            float invD = 1f / d;
            float t1 = (minB - o) * invD;
            float t2 = (maxB - o) * invD;
            if (t1 > t2) (t1, t2) = (t2, t1);
            if (t1 > tMin) tMin = t1;
            if (t2 < tMax) tMax = t2;
            return tMax >= tMin;
        }

        /// <summary>
        /// Fork 3 Option A: distinguishes intact/standing buildings from leveled rubble footprints.
        /// Once a building (or the ground-supported zones overlapping (x, z)) collapses, the
        /// footprint becomes walkable rubble cover for spawns, drop pods, salvage, and AI.
        /// </summary>
        public bool HasBuildingNear(float x, float z, float radius)
        {
            float pad = MathF.Max(0f, radius);
            WorldToCell(x - pad, z - pad, out int minCx, out int minCz);
            WorldToCell(x + pad, z + pad, out int maxCx, out int maxCz);
            for (int cz = minCz; cz <= maxCz; cz++)
            {
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    ushort[] cellList = _cellBuildings[cz * SpatialGridRes + cx];
                    for (int ci = 0; ci < cellList.Length; ci++)
                    {
                        ushort bId = cellList[ci];
                        if (IsBuildingFullyCollapsed(bId))
                        {
                            continue;
                        }
                        ref readonly var bMin = ref _bldgBoundsMin[bId];
                        ref readonly var bMax = ref _bldgBoundsMax[bId];
                        if (x >= bMin.X - pad && x <= bMax.X + pad &&
                            z >= bMin.Z - pad && z <= bMax.Z + pad)
                        {
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        public int CollectIntersectingBuildingTiles(
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            float maxDistance,
            Span<int> outTileIndices)
        {
            if (_catalog.Buildings.Count == 0 || maxDistance <= 0f || outTileIndices.IsEmpty)
            {
                return 0;
            }

            float tMin = 0f;
            float tMax = maxDistance;
            if (!SlabClip1D(ox, dx, -ArenaHalfExtent, ArenaHalfExtent, ref tMin, ref tMax)) return 0;
            if (!SlabClip1D(oz, dz, -ArenaHalfExtent, ArenaHalfExtent, ref tMin, ref tMax)) return 0;

            float sx = ox + dx * tMin;
            float sz = oz + dz * tMin;
            WorldToCell(sx, sz, out int cx, out int cz);

            float ex = ox + dx * tMax;
            float ez = oz + dz * tMax;
            WorldToCell(ex, ez, out int endCx, out int endCz);

            var pad = new Vector3(0.05f, 0.05f, 0.05f);
            if (cx == endCx && cz == endCz)
            {
                ushort[] singleList = _cellBuildings[cz * SpatialGridRes + cx];
                if (singleList.Length == 0)
                {
                    return 0;
                }
                Span<ulong> seenSingle = stackalloc ulong[4];
                int singleCount = 0;
                for (int i = 0; i < singleList.Length; i++)
                {
                    ushort bId = singleList[i];
                    if (IsBuildingFullyCollapsed(bId)) continue;
                    int ownerIdx = _bldgTz[bId] * SionCityCatalog.TileGrid + _bldgTx[bId];
                    int word = ownerIdx >> 6;
                    ulong bit = 1UL << (ownerIdx & 63);
                    if ((seenSingle[word] & bit) != 0UL) continue;
                    if (!RayIntersectsAabb(ox, oy, oz, dx, dy, dz, maxDistance, _bldgBoundsMin[bId] - pad, _bldgBoundsMax[bId] + pad)) continue;
                    seenSingle[word] |= bit;
                    outTileIndices[singleCount++] = ownerIdx;
                    if (singleCount >= outTileIndices.Length) return singleCount;
                }
                return singleCount;
            }

            int stepX = dx > 1e-9f ? 1 : (dx < -1e-9f ? -1 : 0);
            int stepZ = dz > 1e-9f ? 1 : (dz < -1e-9f ? -1 : 0);
            float tDeltaX = stepX != 0 ? SpatialCellSize / MathF.Abs(dx) : float.PositiveInfinity;
            float tDeltaZ = stepZ != 0 ? SpatialCellSize / MathF.Abs(dz) : float.PositiveInfinity;

            float nextBx = -ArenaHalfExtent + (cx + (stepX > 0 ? 1 : 0)) * SpatialCellSize;
            float nextBz = -ArenaHalfExtent + (cz + (stepZ > 0 ? 1 : 0)) * SpatialCellSize;
            float tMaxX = stepX != 0 ? tMin + MathF.Max(0f, (nextBx - sx) / dx) : float.PositiveInfinity;
            float tMaxZ = stepZ != 0 ? tMin + MathF.Max(0f, (nextBz - sz) / dz) : float.PositiveInfinity;

            Span<ulong> seenTiles = stackalloc ulong[4];
            int count = 0;
            const int maxSteps = SpatialGridRes * 2 + 4;
            for (int iter = 0; iter < maxSteps; iter++)
            {
                ushort[] list = _cellBuildings[cz * SpatialGridRes + cx];
                for (int i = 0; i < list.Length; i++)
                {
                    ushort bId = list[i];
                    if (IsBuildingFullyCollapsed(bId))
                    {
                        continue;
                    }
                    int ownerIdx = _bldgTz[bId] * SionCityCatalog.TileGrid + _bldgTx[bId];
                    int word = ownerIdx >> 6;
                    ulong bit = 1UL << (ownerIdx & 63);
                    if ((seenTiles[word] & bit) != 0UL)
                    {
                        continue;
                    }
                    if (!RayIntersectsAabb(ox, oy, oz, dx, dy, dz, maxDistance, _bldgBoundsMin[bId] - pad, _bldgBoundsMax[bId] + pad))
                    {
                        continue;
                    }
                    seenTiles[word] |= bit;
                    outTileIndices[count++] = ownerIdx;
                    if (count >= outTileIndices.Length)
                    {
                        return count;
                    }
                }

                if (cx == endCx && cz == endCz)
                {
                    break;
                }

                float curT;
                if (tMaxX <= tMaxZ)
                {
                    curT = tMaxX;
                    tMaxX += tDeltaX;
                    cx += stepX;
                }
                else
                {
                    curT = tMaxZ;
                    tMaxZ += tDeltaZ;
                    cz += stepZ;
                }

                if ((uint)cx >= SpatialGridRes || (uint)cz >= SpatialGridRes || curT > tMax)
                {
                    break;
                }
            }

            return count;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void CollectBuildingIdsInXzBounds(
            float minX, float minZ, float maxX, float maxZ,
            List<ushort> outBuildingIds)
        {
            outBuildingIds.Clear();
            if (_catalog.Buildings.Count == 0)
            {
                return;
            }
            WorldToCell(minX, minZ, out int minCx, out int minCz);
            WorldToCell(maxX, maxZ, out int maxCx, out int maxCz);
            for (int cz = minCz; cz <= maxCz; cz++)
            {
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    ushort[] list = _cellBuildings[cz * SpatialGridRes + cx];
                    for (int i = 0; i < list.Length; i++)
                    {
                        ushort bId = list[i];
                        ref readonly var bMin = ref _bldgBoundsMin[bId];
                        ref readonly var bMax = ref _bldgBoundsMax[bId];
                        if (bMax.X >= minX && bMin.X <= maxX &&
                            bMax.Z >= minZ && bMin.Z <= maxZ &&
                            !outBuildingIds.Contains(bId))
                        {
                            outBuildingIds.Add(bId);
                        }
                    }
                }
            }
        }

        public bool TryRaycastNonResidentBuildings(
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            float maxDistance,
            Func<int, bool> isTileResident,
            out int hitTileIdx,
            out Vector3 hitPoint,
            out Vector3 hitNormal,
            out float hitDist)
        {
            hitTileIdx = -1;
            hitPoint = default;
            hitNormal = default;
            hitDist = maxDistance;

            if (_catalog.Buildings.Count == 0 || maxDistance <= 0f)
            {
                return false;
            }

            float tMin = 0f;
            float tMax = maxDistance;
            if (!SlabClip1D(ox, dx, -ArenaHalfExtent, ArenaHalfExtent, ref tMin, ref tMax)) return false;
            if (!SlabClip1D(oz, dz, -ArenaHalfExtent, ArenaHalfExtent, ref tMin, ref tMax)) return false;

            float sx = ox + dx * tMin;
            float sz = oz + dz * tMin;
            WorldToCell(sx, sz, out int cx, out int cz);

            float ex = ox + dx * tMax;
            float ez = oz + dz * tMax;
            WorldToCell(ex, ez, out int endCx, out int endCz);

            int stepX = dx > 1e-9f ? 1 : (dx < -1e-9f ? -1 : 0);
            int stepZ = dz > 1e-9f ? 1 : (dz < -1e-9f ? -1 : 0);
            float tDeltaX = stepX != 0 ? SpatialCellSize / MathF.Abs(dx) : float.PositiveInfinity;
            float tDeltaZ = stepZ != 0 ? SpatialCellSize / MathF.Abs(dz) : float.PositiveInfinity;

            float nextBx = -ArenaHalfExtent + (cx + (stepX > 0 ? 1 : 0)) * SpatialCellSize;
            float nextBz = -ArenaHalfExtent + (cz + (stepZ > 0 ? 1 : 0)) * SpatialCellSize;
            float tMaxX = stepX != 0 ? tMin + MathF.Max(0f, (nextBx - sx) / dx) : float.PositiveInfinity;
            float tMaxZ = stepZ != 0 ? tMin + MathF.Max(0f, (nextBz - sz) / dz) : float.PositiveInfinity;

            float bestDist = maxDistance;
            bool anyHit = false;
            float curT = tMin;
            const int maxSteps = SpatialGridRes * 2 + 4;
            for (int iter = 0; iter < maxSteps; iter++)
            {
                if (curT > bestDist)
                {
                    break;
                }

                ushort[] list = _cellBuildings[cz * SpatialGridRes + cx];
                for (int i = 0; i < list.Length; i++)
                {
                    ushort bId = list[i];
                    if (IsBuildingFullyCollapsed(bId))
                    {
                        continue;
                    }
                    int ownerIdx = _bldgTz[bId] * SionCityCatalog.TileGrid + _bldgTx[bId];
                    if (isTileResident(ownerIdx))
                    {
                        continue;
                    }
                    if (!RayIntersectsAabb(ox, oy, oz, dx, dy, dz, bestDist, _bldgBoundsMin[bId], _bldgBoundsMax[bId]))
                    {
                        continue;
                    }

                    ulong collapsed = GetCollapsedMask(bId);
                    var cachedTile = Volatile.Read(ref _tileCacheFast[ownerIdx]);
                    if (cachedTile is not null ||
                        _tileHasDecomposedCells[ownerIdx] ||
                        _bldgHasDecomposed[bId] ||
                        collapsed != 0UL)
                    {
                        if (cachedTile is null)
                        {
                            int tx = _bldgTx[bId];
                            int tz = _bldgTz[bId];
                            if (_catalog.TryGetTileGeometry(tx, tz, out cachedTile) && cachedTile is not null)
                            {
                                Interlocked.CompareExchange(ref _tileCacheFast[ownerIdx], cachedTile, null);
                                cachedTile = Volatile.Read(ref _tileCacheFast[ownerIdx]);
                            }
                        }
                        if (cachedTile is not null)
                        {
                            float prevBest = bestDist;
                            bool exactHit = false;
                            RaycastBuildingExact(
                                cachedTile, bId, ox, oy, oz, dx, dy, dz, new Vector3(0.05f, 0.05f, 0.05f),
                                findClosest: true, ref bestDist, ref exactHit, out _);
                            if (exactHit && bestDist < prevBest)
                            {
                                hitTileIdx = ownerIdx;
                                hitDist = bestDist;
                                hitPoint = new Vector3(ox + dx * bestDist, oy + dy * bestDist, oz + dz * bestDist);
                                float dLenSq = dx * dx + dy * dy + dz * dz;
                                hitNormal = dLenSq > 1e-8f
                                    ? new Vector3(-dx, -dy, -dz) / MathF.Sqrt(dLenSq)
                                    : new Vector3(0f, 1f, 0f);
                                anyHit = true;
                            }
                            continue;
                        }
                    }

                    var zones = _catalog.GetZonesForBuilding(bId);
                    for (int zi = 0; zi < zones.Length; zi++)
                    {
                        if ((collapsed & (1UL << zi)) != 0UL)
                        {
                            continue;
                        }
                        ref readonly var zm = ref zones[zi];
                        if (TryRaycastAabb(ox, oy, oz, dx, dy, dz, bestDist, zm.BoundsMin, zm.BoundsMax, out float t, out Vector3 n) &&
                            t < bestDist)
                        {
                            bestDist = t;
                            hitTileIdx = ownerIdx;
                            hitNormal = n;
                            hitDist = t;
                            hitPoint = new Vector3(ox + dx * t, oy + dy * t, oz + dz * t);
                            anyHit = true;
                        }
                    }
                }

                if (cx == endCx && cz == endCz)
                {
                    break;
                }

                if (tMaxX <= tMaxZ)
                {
                    curT = tMaxX;
                    tMaxX += tDeltaX;
                    cx += stepX;
                }
                else
                {
                    curT = tMaxZ;
                    tMaxZ += tDeltaZ;
                    cz += stepZ;
                }

                if ((uint)cx >= SpatialGridRes || (uint)cz >= SpatialGridRes || curT > tMax)
                {
                    break;
                }
            }

            return anyHit;
        }

        public void MarkOwnerTilesNear(float x, float z, float marginMeters, Span<bool> targetMask) =>
            MarkOwnerTilesInBox(x - marginMeters, z - marginMeters, x + marginMeters, z + marginMeters, targetMask);

        public void MarkOwnerTilesInBox(float minX, float minZ, float maxX, float maxZ, Span<bool> targetMask)
        {
            if (_catalog.Buildings.Count == 0 || targetMask.Length < SionCityCatalog.TileCount)
            {
                return;
            }
            WorldToCell(minX, minZ, out int minCx, out int minCz);
            WorldToCell(maxX, maxZ, out int maxCx, out int maxCz);
            for (int cz = minCz; cz <= maxCz; cz++)
            {
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    ushort[] list = _cellBuildings[cz * SpatialGridRes + cx];
                    for (int i = 0; i < list.Length; i++)
                    {
                        ushort bId = list[i];
                        if (IsBuildingFullyCollapsed(bId))
                        {
                            continue;
                        }
                        ref readonly var bMin = ref _bldgBoundsMin[bId];
                        ref readonly var bMax = ref _bldgBoundsMax[bId];
                        if (bMax.X >= minX && bMin.X <= maxX && bMax.Z >= minZ && bMin.Z <= maxZ)
                        {
                            targetMask[_bldgTz[bId] * SionCityCatalog.TileGrid + _bldgTx[bId]] = true;
                        }
                    }
                }
            }
        }

        public bool TryResolveIntactBuildingOverlap(
            float x,
            float yBottom,
            float yTop,
            float z,
            float padding,
            out float outX,
            out float outZ,
            out Vector2 pushNormal)
        {
            outX = x;
            outZ = z;
            pushNormal = Vector2.Zero;

            float pad = MathF.Max(0f, padding);
            float curX = x;
            float curZ = z;
            bool anyResolved = false;

            for (int pass = 0; pass < 4; pass++)
            {
                bool moved = false;
                WorldToCell(curX - pad, curZ - pad, out int minCx, out int minCz);
                WorldToCell(curX + pad, curZ + pad, out int maxCx, out int maxCz);

                for (int cz = minCz; cz <= maxCz && !moved; cz++)
                {
                    for (int cx = minCx; cx <= maxCx && !moved; cx++)
                    {
                        ushort[] cellList = _cellBuildings[cz * SpatialGridRes + cx];
                        for (int ci = 0; ci < cellList.Length; ci++)
                        {
                            ushort bId = cellList[ci];
                            ref readonly var bMin = ref _bldgBoundsMin[bId];
                            ref readonly var bMax = ref _bldgBoundsMax[bId];
                            if (curX < bMin.X - pad || curX > bMax.X + pad ||
                                curZ < bMin.Z - pad || curZ > bMax.Z + pad)
                            {
                                continue;
                            }

                            var b = _catalog.Buildings[bId];
                            if (b.ZoneCount == 0 || SionCityCatalog.IsOpenSpanRailStructure(b.Name))
                            {
                                continue;
                            }

                            if (yBottom >= b.RoofY - 0.65f || yTop <= b.GroundY + 0.35f)
                            {
                                continue;
                            }

                            if (TryGetActiveRoofAt(curX, curZ, pad, out var roofHit, out float activeRoofY) &&
                                roofHit.BuildingId == bId &&
                                yBottom >= activeRoofY - 0.85f)
                            {
                                continue;
                            }

                            ulong collapsed = GetCollapsedMask(bId);
                            ulong allMask = b.ZoneCount == 64 ? ulong.MaxValue : ((1UL << b.ZoneCount) - 1UL);
                            if (allMask == 0UL || (collapsed & allMask) == allMask)
                            {
                                continue;
                            }

                            if (SionCityCatalog.IsOpenSpanRailStructure(b.Name))
                            {
                                continue;
                            }

                            if (collapsed == 0UL && !HasBuildingDecomposedCells(bId))
                            {
                                if (_catalog.TryResolveIntactBuildingFootprintOverlapXz(bId, curX, yBottom, yTop, curZ, pad, out float rx, out float rz, out Vector2 pn))
                                {
                                    curX = rx;
                                    curZ = rz;
                                    pushNormal = pn;
                                    moved = true;
                                    anyResolved = true;
                                    break;
                                }
                                continue;
                            }

                            var zones = _catalog.GetZonesForBuilding(bId);
                            bool hasUpperStanding = (~collapsed & ~1UL & allMask) != 0UL;
                            for (int zi = 0; zi < zones.Length; zi++)
                            {
                                if ((collapsed & (1UL << zi)) != 0UL || HasZoneDecomposedCells(bId, (byte)zi))
                                {
                                    continue;
                                }
                                ref readonly var zm = ref zones[zi];
                                if (zm.IsElevatedSpan || zm.IsOverpassDeck)
                                {
                                    continue;
                                }
                                if (yBottom >= zm.BoundsMax.Y - 0.20f || yTop <= zm.BoundsMin.Y + 0.15f)
                                {
                                    continue;
                                }
                                if (zm.Kind == CgaZoneKind.Plinth &&
                                    (_bldgDeferPlinthToWalls[bId] || (!hasUpperStanding && zm.BoundsMax.Y <= b.GroundY + 0.65f)))
                                {
                                    continue;
                                }
                                if (zm.Kind == CgaZoneKind.FloorSlab &&
                                    HasBuildingDecomposedCells(bId) &&
                                    (zm.BoundsMax.Y - zm.BoundsMin.Y) <= 0.65f &&
                                    yBottom < zm.BoundsMin.Y)
                                {
                                    continue;
                                }
                                if (zm.Kind == CgaZoneKind.WallBay)
                                {
                                    if (_catalog.TryGetConstructiveZoneData(bId, zi, out var wallZData) && wallZData.Segments.Length > 0)
                                    {
                                        if (TryResolveWallBaySegmentOverlap(bId, zi, yBottom, yTop, ref curX, ref curZ, pad, ref pushNormal))
                                        {
                                            moved = true;
                                            anyResolved = true;
                                            break;
                                        }
                                        continue;
                                    }
                                }
                                if (zm.Kind != CgaZoneKind.WallBay &&
                                    zm.Kind != CgaZoneKind.InteriorCore &&
                                    !_catalog.IsPointInsideIntactBuildingFootprintOrInteriorXz(bId, curX, yBottom, yTop, curZ, pad))
                                {
                                    continue;
                                }
                                if (curX >= zm.BoundsMin.X - pad && curX <= zm.BoundsMax.X + pad &&
                                    curZ >= zm.BoundsMin.Z - pad && curZ <= zm.BoundsMax.Z + pad)
                                {
                                    PushOutOfRect(ref curX, ref curZ, zm.BoundsMin.X - pad, zm.BoundsMax.X + pad, zm.BoundsMin.Z - pad, zm.BoundsMax.Z + pad, ref pushNormal);
                                    moved = true;
                                    anyResolved = true;
                                    break;
                                }
                            }
                            if (moved) break;
                        }
                    }
                }

                if (!moved)
                {
                    break;
                }
            }

            if (!anyResolved)
            {
                return false;
            }

            outX = Math.Clamp(curX, -(ArenaHalfExtent - 14f), ArenaHalfExtent - 14f);
            outZ = Math.Clamp(curZ, -(ArenaHalfExtent - 14f), ArenaHalfExtent - 14f);
            Vector2 netDelta = new(outX - x, outZ - z);
            if (netDelta.LengthSquared() > 1e-6f)
            {
                pushNormal = Vector2.Normalize(netDelta);
            }
            else if (pushNormal.LengthSquared() < 1e-6f)
            {
                pushNormal = Vector2.UnitX;
            }
            return true;
        }

        public bool TryResolveSolidBuildingOverlapXz(
            float x,
            float z,
            float padding,
            out float outX,
            out float outZ,
            out Vector2 pushNormal)
        {
            outX = x;
            outZ = z;
            pushNormal = Vector2.Zero;
            if (!IsSolidBuildingAtXz(x, z, padding))
            {
                return false;
            }

            float pad = MathF.Max(0f, padding);
            float curX = x;
            float curZ = z;

            for (int pass = 0; pass < 4; pass++)
            {
                bool moved = false;
                WorldToCell(curX - pad, curZ - pad, out int minCx, out int minCz);
                WorldToCell(curX + pad, curZ + pad, out int maxCx, out int maxCz);

                for (int cz = minCz; cz <= maxCz && !moved; cz++)
                {
                    for (int cx = minCx; cx <= maxCx && !moved; cx++)
                    {
                        ushort[] cellList = _cellBuildings[cz * SpatialGridRes + cx];
                        for (int ci = 0; ci < cellList.Length; ci++)
                        {
                            ushort bId = cellList[ci];
                            ref readonly var bMin = ref _bldgBoundsMin[bId];
                            ref readonly var bMax = ref _bldgBoundsMax[bId];
                            if (curX < bMin.X - pad || curX > bMax.X + pad ||
                                curZ < bMin.Z - pad || curZ > bMax.Z + pad)
                            {
                                continue;
                            }

                            var b = _catalog.Buildings[bId];
                            if (b.ZoneCount == 0 || SionCityCatalog.IsOpenSpanRailStructure(b.Name))
                            {
                                continue;
                            }

                            ulong collapsed = GetCollapsedMask(bId);
                            ulong allMask = b.ZoneCount == 64 ? ulong.MaxValue : ((1UL << b.ZoneCount) - 1UL);
                            if (allMask == 0UL || (collapsed & allMask) == allMask)
                            {
                                continue;
                            }

                            if (collapsed == 0UL && !_bldgUseZoneBounds[bId])
                            {
                                PushOutOfRect(ref curX, ref curZ, bMin.X - pad, bMax.X + pad, bMin.Z - pad, bMax.Z + pad, ref pushNormal);
                                moved = true;
                                break;
                            }

                            var zones = _catalog.GetZonesForBuilding(bId);
                            bool hasUpperStanding = (~collapsed & ~1UL & allMask) != 0UL;
                            for (int zi = 0; zi < zones.Length; zi++)
                            {
                                if ((collapsed & (1UL << zi)) != 0UL)
                                {
                                    continue;
                                }
                                ref readonly var zm = ref zones[zi];
                                if (zm.IsElevatedSpan || zm.IsOverpassDeck)
                                {
                                    continue;
                                }
                                if (zm.Kind == CgaZoneKind.Plinth &&
                                    (_bldgDeferPlinthToWalls[bId] || (!hasUpperStanding && zm.BoundsMax.Y <= b.GroundY + 0.65f)))
                                {
                                    continue;
                                }
                                if (curX >= zm.BoundsMin.X - pad && curX <= zm.BoundsMax.X + pad &&
                                    curZ >= zm.BoundsMin.Z - pad && curZ <= zm.BoundsMax.Z + pad)
                                {
                                    PushOutOfRect(ref curX, ref curZ, zm.BoundsMin.X - pad, zm.BoundsMax.X + pad, zm.BoundsMin.Z - pad, zm.BoundsMax.Z + pad, ref pushNormal);
                                    moved = true;
                                    break;
                                }
                            }
                            if (moved) break;
                        }
                    }
                }

                if (!moved)
                {
                    break;
                }
            }

            if (IsSolidBuildingAtXz(curX, curZ, padding))
            {
                const float maxB = ArenaHalfExtent - 16f;
                bool escaped = false;
                for (int r = 4; r <= 48 && !escaped; r += 4)
                {
                    for (int k = 0; k < 12; k++)
                    {
                        float ang = k * (MathF.PI * 2f / 12f);
                        float tx = Math.Clamp(curX + MathF.Cos(ang) * r, -maxB, maxB);
                        float tz = Math.Clamp(curZ + MathF.Sin(ang) * r, -maxB, maxB);
                        if (!IsSolidBuildingAtXz(tx, tz, padding))
                        {
                            Vector2 d = new(tx - x, tz - z);
                            pushNormal = d.LengthSquared() > 1e-6f ? Vector2.Normalize(d) : Vector2.UnitX;
                            curX = tx;
                            curZ = tz;
                            escaped = true;
                            break;
                        }
                    }
                }
            }

            outX = Math.Clamp(curX, -(ArenaHalfExtent - 14f), ArenaHalfExtent - 14f);
            outZ = Math.Clamp(curZ, -(ArenaHalfExtent - 14f), ArenaHalfExtent - 14f);
            if (pushNormal.LengthSquared() < 1e-6f)
            {
                Vector2 d = new(outX - x, outZ - z);
                pushNormal = d.LengthSquared() > 1e-6f ? Vector2.Normalize(d) : Vector2.UnitX;
            }
            return true;
        }

        private static void PushOutOfRect(
            ref float x,
            ref float z,
            float minX,
            float maxX,
            float minZ,
            float maxZ,
            ref Vector2 pushNormal)
        {
            const float eps = 0.08f;
            float dLeft = x - minX;
            float dRight = maxX - x;
            float dDown = z - minZ;
            float dUp = maxZ - z;

            float best = dLeft;
            int side = 0;
            if (dRight < best) { best = dRight; side = 1; }
            if (dDown < best) { best = dDown; side = 2; }
            if (dUp < best) { best = dUp; side = 3; }

            switch (side)
            {
                case 0: x = minX - eps; pushNormal = new Vector2(-1f, 0f); break;
                case 1: x = maxX + eps; pushNormal = new Vector2(1f, 0f); break;
                case 2: z = minZ - eps; pushNormal = new Vector2(0f, -1f); break;
                default: z = maxZ + eps; pushNormal = new Vector2(0f, 1f); break;
            }
        }

        public bool IsSolidBuildingAtXz(float x, float z, float padding = 0f)
        {
            float pad = MathF.Max(0f, padding);
            WorldToCell(x - pad, z - pad, out int minCx, out int minCz);
            WorldToCell(x + pad, z + pad, out int maxCx, out int maxCz);

            for (int cz = minCz; cz <= maxCz; cz++)
            {
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    ushort[] cellList = _cellBuildings[cz * SpatialGridRes + cx];
                    for (int ci = 0; ci < cellList.Length; ci++)
                    {
                        ushort bId = cellList[ci];
                        var b = _catalog.Buildings[bId];
                        if (b.ZoneCount == 0 ||
                            x < b.BoundsMin.X - pad || x > b.BoundsMax.X + pad ||
                            z < b.BoundsMin.Z - pad || z > b.BoundsMax.Z + pad)
                        {
                            continue;
                        }

                        ulong collapsed = GetCollapsedMask(bId);
                        ulong allMask = b.ZoneCount == 64 ? ulong.MaxValue : ((1UL << b.ZoneCount) - 1UL);
                        if (allMask == 0UL || (collapsed & allMask) == allMask || SionCityCatalog.IsOpenSpanRailStructure(b.Name))
                        {
                            continue;
                        }

                        if (collapsed == 0UL && !_bldgUseZoneBounds[bId])
                        {
                            if (_catalog.IsPointInsideIntactBuildingFootprintOrInteriorXz(bId, x, z, pad))
                            {
                                return true;
                            }
                            continue;
                        }

                        var zones = _catalog.GetZonesForBuilding(bId);
                        bool hasUpperStanding = (~collapsed & ~1UL & allMask) != 0UL;
                        for (int zi = 0; zi < zones.Length; zi++)
                        {
                            if ((collapsed & (1UL << zi)) != 0UL)
                            {
                                continue;
                            }
                            ref readonly var zm = ref zones[zi];
                            if (zm.IsElevatedSpan || zm.IsOverpassDeck)
                            {
                                continue;
                            }
                            if (zm.Kind == CgaZoneKind.Plinth &&
                                (_bldgDeferPlinthToWalls[bId] || (!hasUpperStanding && zm.BoundsMax.Y <= b.GroundY + 0.65f)))
                            {
                                continue;
                            }
                            if (x >= zm.BoundsMin.X - pad && x <= zm.BoundsMax.X + pad &&
                                z >= zm.BoundsMin.Z - pad && z <= zm.BoundsMax.Z + pad)
                            {
                                return true;
                            }
                        }
                    }
                }
            }

            return false;
        }

        public bool TryGetActiveRoofAt(float x, float z, float padding, out CgaBuildingMeta building, out float activeRoofY)
            => TryGetActiveRoofAt(x, z, padding, out building, out activeRoofY, out _);

        public bool TryGetActiveRoofAt(float x, float z, float padding, out CgaBuildingMeta building, out float activeRoofY, out bool isOverpassDeck)
        {
            float pad = MathF.Max(0f, padding);
            WorldToCell(x - pad, z - pad, out int minCx, out int minCz);
            WorldToCell(x + pad, z + pad, out int maxCx, out int maxCz);

            bool found = false;
            building = default;
            activeRoofY = float.NegativeInfinity;
            isOverpassDeck = false;

            for (int cz = minCz; cz <= maxCz; cz++)
            {
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    ushort[] cellList = _cellBuildings[cz * SpatialGridRes + cx];
                    for (int ci = 0; ci < cellList.Length; ci++)
                    {
                        ushort bId = cellList[ci];
                        var b = _catalog.Buildings[bId];
                        if (b.RoofY <= activeRoofY ||
                            x < b.BoundsMin.X - pad || x > b.BoundsMax.X + pad ||
                            z < b.BoundsMin.Z - pad || z > b.BoundsMax.Z + pad)
                        {
                            continue;
                        }

                        ulong collapsed = GetCollapsedMask(bId);
                        ulong allMask = b.ZoneCount == 64 ? ulong.MaxValue : ((1UL << b.ZoneCount) - 1UL);
                        if ((collapsed & allMask) == allMask)
                        {
                            continue;
                        }

                        var zones = _catalog.GetZonesForBuilding(bId);
                        for (int zi = zones.Length - 1; zi >= 0; zi--)
                        {
                            if ((collapsed & (1UL << zi)) != 0UL)
                            {
                                continue;
                            }
                            ref readonly var zm = ref zones[zi];
                            if (zm.IsElevatedSpan && !zm.IsOverpassDeck)
                            {
                                continue;
                            }
                            if (x >= zm.BoundsMin.X - pad && x <= zm.BoundsMax.X + pad &&
                                z >= zm.BoundsMin.Z - pad && z <= zm.BoundsMax.Z + pad &&
                                zm.BoundsMax.Y > activeRoofY)
                            {
                                if (zm.Kind == CgaZoneKind.FloorSlab)
                                {
                                    FloorSlabZoneGeometry slabGeom = _catalog.GetFloorSlabGeometry(bId, (byte)zi);
                                    if (!slabGeom.ContainsPointXZ(x, z, pad))
                                    {
                                        continue;
                                    }
                                    if (HasZoneDecomposedCells(bId, (byte)zi) &&
                                        IsFloorSlabPointOpen(bId, (byte)zi, in zm, slabGeom, x, z))
                                    {
                                        continue;
                                    }
                                }
                                // Hollow perimeter WallBays never act as a solid roof over open interior rooms
                                // (even after all FloorSlabQuadrants collapse into CollapsedMask).
                                if (zm.Kind == CgaZoneKind.WallBay &&
                                    !IsPointOverWallBaySegmentPrism(bId, zi, x, z, pad))
                                {
                                    continue;
                                }
                                activeRoofY = zm.BoundsMax.Y;
                                building = b;
                                isOverpassDeck = zm.IsOverpassDeck;
                                found = true;
                            }
                        }
                    }
                }
            }

            return found;
        }

        private bool IsFloorSlabPointOpen(ushort buildingId, byte zoneIndex, in CgaZoneMeta slabZone, FloorSlabZoneGeometry slabGeom, float x, float z)
        {
            if (!slabGeom.ContainsPointXZ(x, z, 0.02f))
            {
                return true;
            }
            float cx = 0.5f * (slabZone.BoundsMin.X + slabZone.BoundsMax.X);
            float cz = 0.5f * (slabZone.BoundsMin.Z + slabZone.BoundsMax.Z);
            byte q;
            if (x <= cx && z <= cz) q = 0;      // NW
            else if (x > cx && z <= cz) q = 1;  // NE
            else if (x > cx && z > cz) q = 2;   // SE
            else q = 3;                         // SW

            var qKey = new WallCellKey(buildingId, zoneIndex, q, 0, 0, (byte)ConstructiveMemberKind.FloorSlabQuadrant);
            if (!_decomposedCells.TryGetValue(qKey, out var qCell))
            {
                return false;
            }
            if (qCell.MissingCount >= ConstructiveKitCatalog.FloorSlabQuadPrimitiveCount)
            {
                return true;
            }

            ConstructiveGeometryKernel.GetFloorSlabQuadBounds(in slabZone, q, out Vector3 qMin, out Vector3 qMax);
            float cellX = MathF.Max(1e-4f, (qMax.X - qMin.X) / 3f);
            float cellZ = MathF.Max(1e-4f, (qMax.Z - qMin.Z) / 3f);
            int ix = Math.Clamp((int)MathF.Floor((x - qMin.X) / cellX), 0, 2);
            int iz = Math.Clamp((int)MathF.Floor((z - qMin.Z) / cellZ), 0, 2);
            int subIdx = iz * 3 + ix;
            var quadBoxes = _catalog.GetFloorSlabQuadBoxes(buildingId, zoneIndex, q);
            bool upperOpen = !quadBoxes[subIdx].IsValid || qCell.IsMissing(subIdx);
            bool lowerOpen = !quadBoxes[9 + subIdx].IsValid || qCell.IsMissing(9 + subIdx);
            return upperOpen && lowerOpen;
        }

        private bool TryResolveWallBaySegmentOverlap(
            ushort buildingId,
            int zoneIndex,
            float yBottom,
            float yTop,
            ref float curX,
            ref float curZ,
            float pad,
            ref Vector2 pushNormal)
        {
            if (!_catalog.TryGetConstructiveZoneData(buildingId, zoneIndex, out var zData) || zData.Segments.Length == 0)
            {
                return false;
            }

            var pt = new Vector3(curX, 0f, curZ);
            var segs = zData.Segments;
            int bestIdx = -1;
            float bestDistSq = float.PositiveInfinity;
            float bestU = 0f;
            float bestD = 0f;

            for (int si = 0; si < segs.Length; si++)
            {
                ref readonly var seg = ref segs[si];
                if (yBottom >= seg.YTop - 0.10f || yTop <= seg.YBot + 0.10f)
                {
                    continue;
                }
                seg.WorldToLocal(pt, out float u, out _, out float d);
                if (d < -seg.WallThicknessM - pad || d > pad)
                {
                    continue;
                }
                seg.GetURangeAtDepth(d, out float uLo, out float uHi);
                if (u < uLo - pad || u > uHi + pad)
                {
                    continue;
                }

                float uClamped = Math.Clamp(u, uLo, uHi);
                float du = u - uClamped;
                float dd = d < 0f ? 0f : d;
                float distSq = du * du + dd * dd;
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    bestIdx = si;
                    bestU = uClamped;
                    bestD = d;
                }
            }

            if (bestIdx < 0)
            {
                return false;
            }

            ref readonly var bestSeg = ref segs[bestIdx];
            Vector2 nOut = new(bestSeg.N_Out.X, bestSeg.N_Out.Z);
            Vector3 edgePt = bestSeg.LocalToWorld(bestU, 0f, 0f);
            Vector2 outDir = nOut;
            if (bestD > 0f)
            {
                Vector2 radial = new(curX - edgePt.X, curZ - edgePt.Z);
                float lenSq = radial.LengthSquared();
                if (lenSq > 1e-8f)
                {
                    radial /= MathF.Sqrt(lenSq);
                    if (Vector2.Dot(radial, nOut) > 0.25f)
                    {
                        outDir = radial;
                    }
                }
            }

            float clearPad = pad + 0.06f;
            float candX = edgePt.X + outDir.X * clearPad;
            float candZ = edgePt.Z + outDir.Y * clearPad;
            if ((candX - curX) * nOut.X + (candZ - curZ) * nOut.Y <= 0f)
            {
                outDir = nOut;
                candX = edgePt.X + nOut.X * clearPad;
                candZ = edgePt.Z + nOut.Y * clearPad;
            }

            curX = candX;
            curZ = candZ;
            pushNormal = outDir;
            return true;
        }

        private bool IsPointOverWallBaySegmentPrism(ushort buildingId, int zoneIndex, float x, float z, float pad)
        {
            if (!_catalog.TryGetConstructiveZoneData(buildingId, zoneIndex, out var zData) || zData.Segments.Length == 0)
            {
                return true;
            }
            var pt = new Vector3(x, 0f, z);
            var segs = zData.Segments;
            for (int si = 0; si < segs.Length; si++)
            {
                ref readonly var seg = ref segs[si];
                seg.WorldToLocal(pt, out float u, out _, out float d);
                if (d < -seg.WallThicknessM - pad || d > pad)
                {
                    continue;
                }
                seg.GetURangeAtDepth(d, out float uLo, out float uHi);
                if (u >= uLo - pad && u <= uHi + pad)
                {
                    return true;
                }
            }
            return false;
        }

        public SionTileCollisionSnapshot CaptureTileCollisionSnapshot(int tx, int tz)
        {
            if (!_catalog.TryGetTileGeometry(tx, tz, out var tile) || tile is null || tile.Buildings.Length == 0)
            {
                return new SionTileCollisionSnapshot(_catalog, Array.Empty<ushort>(), null, null, null);
            }

            var bldgs = tile.Buildings;
            var ids = new ushort[bldgs.Length];
            for (int i = 0; i < bldgs.Length; i++)
            {
                ids[i] = bldgs[i].BuildingId;
            }
            bool tileHasDecomposed = HasDecomposedCellsInTile(tx, tz);
            return CaptureSnapshotForBuildings(ids, checkDecomposed: tileHasDecomposed);
        }

        public SionTileCollisionSnapshot CaptureRectCollisionSnapshot(float minX, float minZ, float maxX, float maxZ)
        {
            var idsList = new List<ushort>(16);
            CollectBuildingIdsInXzBounds(minX, minZ, maxX, maxZ, idsList);
            if (idsList.Count == 0)
            {
                return new SionTileCollisionSnapshot(_catalog, Array.Empty<ushort>(), null, null, null);
            }
            return CaptureSnapshotForBuildings(idsList.ToArray(), checkDecomposed: _decomposedCells.Count > 0);
        }

        private SionTileCollisionSnapshot CaptureSnapshotForBuildings(ushort[] buildingIds, bool checkDecomposed)
        {
            Dictionary<ushort, ulong>? collapsedMasks = null;
            Dictionary<WallCellKey, WallCellState>? decomposedCells = null;
            Dictionary<ushort, WallCellKey[]>? cellsByBuilding = null;

            for (int i = 0; i < buildingIds.Length; i++)
            {
                ushort bId = buildingIds[i];
                ulong mask = bId < _collapsedMasks.Length ? _collapsedMasks[bId] : 0UL;
                if (mask != 0UL)
                {
                    collapsedMasks ??= new Dictionary<ushort, ulong>(8);
                    collapsedMasks[bId] = mask;
                }

                if (checkDecomposed &&
                    bId < _bldgHasDecomposed.Length &&
                    _bldgHasDecomposed[bId] &&
                    _cellsByBuilding.TryGetValue(bId, out var keys) &&
                    keys.Count > 0)
                {
                    cellsByBuilding ??= new Dictionary<ushort, WallCellKey[]>(4);
                    decomposedCells ??= new Dictionary<WallCellKey, WallCellState>(keys.Count);
                    var keyCopy = new WallCellKey[keys.Count];
                    for (int k = 0; k < keys.Count; k++)
                    {
                        var key = keys[k];
                        keyCopy[k] = key;
                        if (_decomposedCells.TryGetValue(key, out var cell))
                        {
                            decomposedCells[key] = new WallCellState(cell.Key, cell.MissingLo, cell.MissingHi);
                        }
                    }
                    cellsByBuilding[bId] = keyCopy;
                }
            }

            return new SionTileCollisionSnapshot(_catalog, buildingIds, collapsedMasks, decomposedCells, cellsByBuilding);
        }

        private static void WorldToCell(float x, float z, out int cx, out int cz)
        {
            float nx = (x + ArenaHalfExtent) / SpatialCellSize;
            float nz = (z + ArenaHalfExtent) / SpatialCellSize;
            cx = Math.Clamp((int)MathF.Floor(nx), 0, SpatialGridRes - 1);
            cz = Math.Clamp((int)MathF.Floor(nz), 0, SpatialGridRes - 1);
        }

        private static float DistanceSqToAabb(Vector3 p, Vector3 min, Vector3 max)
        {
            float dx = p.X < min.X ? min.X - p.X : (p.X > max.X ? p.X - max.X : 0f);
            float dy = p.Y < min.Y ? min.Y - p.Y : (p.Y > max.Y ? p.Y - max.Y : 0f);
            float dz = p.Z < min.Z ? min.Z - p.Z : (p.Z > max.Z ? p.Z - max.Z : 0f);
            return dx * dx + dy * dy + dz * dz;
        }
    }
}
