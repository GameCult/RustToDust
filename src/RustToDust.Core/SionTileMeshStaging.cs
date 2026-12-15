using System;
using System.Collections.Generic;
using System.Numerics;

namespace RustToDust.Core
{
    public sealed class StagedRcgaTile
    {
        public static readonly StagedRcgaTile Empty = new(
            -1, -1,
            Array.Empty<Vector3>(),
            Array.Empty<Vector3>(),
            Array.Empty<Vector2>(),
            Array.Empty<Vector4>(),
            Array.Empty<int>(),
            0);

        public StagedRcgaTile(
            int tx,
            int tz,
            Vector3[] positions,
            Vector3[] normals,
            Vector2[] uvs,
            Vector4[] colorsRgba,
            int[] baseIndices,
            int buildingCount)
        {
            Tx = tx;
            Tz = tz;
            Positions = positions;
            Normals = normals;
            Uvs = uvs;
            ColorsRgba = colorsRgba;
            BaseIndices = baseIndices;
            BuildingCount = buildingCount;
        }

        public int Tx { get; }
        public int Tz { get; }
        public Vector3[] Positions { get; }
        public Vector3[] Normals { get; }
        public Vector2[] Uvs { get; }
        public Vector4[] ColorsRgba { get; }
        public int[] BaseIndices { get; }
        public int BuildingCount { get; }
        public bool IsEmpty => Positions.Length == 0 || BaseIndices.Length == 0;
    }

    public sealed class StagedStreetTile
    {
        public static readonly StagedStreetTile Empty = new(
            -1, -1,
            Vector3.Zero,
            Vector3.Zero,
            Array.Empty<Vector3>(),
            Array.Empty<Vector3>(),
            Array.Empty<Vector2>(),
            Array.Empty<Vector4>(),
            Array.Empty<int>());

        public StagedStreetTile(
            int tx,
            int tz,
            Vector3 boundsMin,
            Vector3 boundsMax,
            Vector3[] positions,
            Vector3[] normals,
            Vector2[] uvs,
            Vector4[] colorsRgba,
            int[] cwIndices)
        {
            Tx = tx;
            Tz = tz;
            BoundsMin = boundsMin;
            BoundsMax = boundsMax;
            Positions = positions;
            Normals = normals;
            Uvs = uvs;
            ColorsRgba = colorsRgba;
            CwIndices = cwIndices;
        }

        public int Tx { get; }
        public int Tz { get; }
        public Vector3 BoundsMin { get; }
        public Vector3 BoundsMax { get; }
        public Vector3[] Positions { get; }
        public Vector3[] Normals { get; }
        public Vector2[] Uvs { get; }
        public Vector4[] ColorsRgba { get; }
        public int[] CwIndices { get; }
        public bool IsEmpty => Positions.Length == 0 || CwIndices.Length == 0;
    }

    public sealed class StagedArticulationTile
    {
        public static readonly StagedArticulationTile Empty = new(
            -1, -1, 0, -1,
            Array.Empty<Vector3>(),
            Array.Empty<Vector3>(),
            Array.Empty<Vector2>(),
            Array.Empty<Vector4>(),
            Array.Empty<int>());

        public StagedArticulationTile(
            int tx,
            int tz,
            int renderVer,
            int qualityTier,
            Vector3[] positions,
            Vector3[] normals,
            Vector2[] uvs,
            Vector4[] colorsRgba,
            int[] indices)
        {
            Tx = tx;
            Tz = tz;
            RenderVer = renderVer;
            QualityTier = qualityTier;
            Positions = positions;
            Normals = normals;
            Uvs = uvs;
            ColorsRgba = colorsRgba;
            Indices = indices;
        }

        public int Tx { get; }
        public int Tz { get; }
        public int RenderVer { get; }
        public int QualityTier { get; }
        public Vector3[] Positions { get; }
        public Vector3[] Normals { get; }
        public Vector2[] Uvs { get; }
        public Vector4[] ColorsRgba { get; }
        public int[] Indices { get; }
        public bool IsEmpty => Positions.Length == 0 || Indices.Length == 0;
    }

    /// <summary>
    /// Immutable per-tile snapshot of <see cref="SionCityDestructionState"/> for lock-free
    /// background <c>DamagedArticulation</c> staging on worker threads.
    /// </summary>
    public sealed class SionTileArticulationSnapshot
    {
        private readonly ushort[] _buildingIds;
        private readonly ulong[] _collapsedMasks;
        private readonly bool[] _bldgHasDecomp;
        private readonly Dictionary<WallCellKey, (ulong MissingLo, ulong MissingHi)>? _cellStates;
        private readonly HashSet<(ushort BuildingId, byte ZoneIndex)>? _decompZones;
        private readonly HashSet<(ushort BuildingId, byte ZoneIndex, byte SegIndex)>? _decompSegs;
        private readonly HashSet<(ushort BuildingId, ushort QuoinIndex, short CellV)>? _decompQuoins;
        private readonly HashSet<(ushort BuildingId, byte ZoneIndex, byte SegIndex, short CellU, short CellV)>? _structurallyBreachedCells;

        private SionTileArticulationSnapshot(
            int tx,
            int tz,
            ushort[] buildingIds,
            ulong[] collapsedMasks,
            bool[] bldgHasDecomp,
            Dictionary<WallCellKey, (ulong MissingLo, ulong MissingHi)>? cellStates,
            HashSet<(ushort BuildingId, byte ZoneIndex)>? decompZones,
            HashSet<(ushort BuildingId, byte ZoneIndex, byte SegIndex)>? decompSegs,
            HashSet<(ushort BuildingId, ushort QuoinIndex, short CellV)>? decompQuoins,
            HashSet<(ushort BuildingId, byte ZoneIndex, byte SegIndex, short CellU, short CellV)>? structurallyBreachedCells)
        {
            Tx = tx;
            Tz = tz;
            _buildingIds = buildingIds;
            _collapsedMasks = collapsedMasks;
            _bldgHasDecomp = bldgHasDecomp;
            _cellStates = cellStates;
            _decompZones = decompZones;
            _decompSegs = decompSegs;
            _decompQuoins = decompQuoins;
            _structurallyBreachedCells = structurallyBreachedCells;
        }

        public int Tx { get; }
        public int Tz { get; }

        public static SionTileArticulationSnapshot Capture(
            SionCityCatalog catalog,
            int tx,
            int tz,
            SionCityDestructionState? destruction)
        {
            ArgumentNullException.ThrowIfNull(catalog);
            if (!catalog.TryGetTileGeometry(tx, tz, out var tile) || tile is null || tile.Buildings.Length == 0)
            {
                return new SionTileArticulationSnapshot(
                    tx, tz,
                    Array.Empty<ushort>(), Array.Empty<ulong>(), Array.Empty<bool>(),
                    null, null, null, null, null);
            }

            int count = tile.Buildings.Length;
            var buildingIds = new ushort[count];
            var collapsedMasks = new ulong[count];
            var bldgHasDecomp = new bool[count];
            Dictionary<WallCellKey, (ulong MissingLo, ulong MissingHi)>? cellStates = null;
            HashSet<(ushort BuildingId, byte ZoneIndex)>? decompZones = null;
            HashSet<(ushort BuildingId, byte ZoneIndex, byte SegIndex)>? decompSegs = null;
            HashSet<(ushort BuildingId, ushort QuoinIndex, short CellV)>? decompQuoins = null;
            HashSet<(ushort BuildingId, byte ZoneIndex, byte SegIndex, short CellU, short CellV)>? structurallyBreachedCells = null;

            for (int bi = 0; bi < count; bi++)
            {
                ushort bId = tile.Buildings[bi].BuildingId;
                buildingIds[bi] = bId;
                if (destruction is null)
                {
                    continue;
                }
                collapsedMasks[bi] = destruction.GetCollapsedMask(bId);
                if (!destruction.HasBuildingDecomposedCells(bId))
                {
                    continue;
                }
                bldgHasDecomp[bi] = true;
                var keys = destruction.GetDecomposedCellKeysForBuilding(bId);
                if (keys.Count == 0)
                {
                    continue;
                }
                cellStates ??= new Dictionary<WallCellKey, (ulong MissingLo, ulong MissingHi)>();
                decompZones ??= new HashSet<(ushort BuildingId, byte ZoneIndex)>();
                decompSegs ??= new HashSet<(ushort BuildingId, byte ZoneIndex, byte SegIndex)>();
                decompQuoins ??= new HashSet<(ushort BuildingId, ushort QuoinIndex, short CellV)>();

                var topo = catalog.GetConstructiveTopology(bId);
                for (int ki = 0; ki < keys.Count; ki++)
                {
                    var k = keys[ki];
                    if (!destruction.TryGetWallCellState(in k, out var st) || st is null)
                    {
                        continue;
                    }
                    cellStates[k] = (st.MissingLo, st.MissingHi);
                    decompZones.Add((bId, k.ZoneIndex));
                    if (k.Kind == ConstructiveMemberKind.WallCell || k.Kind == ConstructiveMemberKind.FramedWindowUnit)
                    {
                        decompSegs.Add((bId, k.ZoneIndex, k.SegIndex));
                        if (ConstructiveGeometryKernel.IsCellStructurallyBreached(destruction, bId, k.ZoneIndex, k.SegIndex, k.CellU, k.CellV))
                        {
                            structurallyBreachedCells ??= new HashSet<(ushort BuildingId, byte ZoneIndex, byte SegIndex, short CellU, short CellV)>();
                            structurallyBreachedCells.Add((bId, k.ZoneIndex, k.SegIndex, k.CellU, k.CellV));
                        }
                    }
                    else if (k.Kind == ConstructiveMemberKind.CornerQuoinColumn && st.MissingCount > 0)
                    {
                        ushort qi = k.CornerQuoinIndex;
                        decompQuoins.Add((bId, qi, k.CellV));
                        if (topo.TryGetQuoinNode(qi, out var qn))
                        {
                            decompZones.Add((bId, qn.ZoneB));
                            decompSegs.Add((bId, qn.ZoneA, qn.SegA));
                            decompSegs.Add((bId, qn.ZoneB, qn.SegB));
                        }
                    }
                }
            }

            return new SionTileArticulationSnapshot(
                tx, tz, buildingIds, collapsedMasks, bldgHasDecomp,
                cellStates, decompZones, decompSegs, decompQuoins, structurallyBreachedCells);
        }

        internal ulong GetCollapsedMaskForTileSlot(int bi, ushort buildingId) =>
            (uint)bi < (uint)_collapsedMasks.Length && _buildingIds[bi] == buildingId ? _collapsedMasks[bi] : 0UL;

        internal bool HasBuildingDecomposedCellsForTileSlot(int bi, ushort buildingId) =>
            (uint)bi < (uint)_bldgHasDecomp.Length && _buildingIds[bi] == buildingId && _bldgHasDecomp[bi];

        internal bool HasZoneDecomposedCells(ushort buildingId, byte zoneIndex) =>
            _decompZones is not null && _decompZones.Contains((buildingId, zoneIndex));

        internal bool HasSegmentDecomposedCells(ushort buildingId, byte zoneIndex, byte segIndex) =>
            _decompSegs is not null && _decompSegs.Contains((buildingId, zoneIndex, segIndex));

        internal bool HasAnyActiveQuoin(ushort[] quoins, ushort buildingId, float cellY0, float cellY1)
        {
            if (quoins.Length == 0 || _decompQuoins is null)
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
                    if (_decompQuoins.Contains((buildingId, qi, qv)))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        internal bool IsCellDecomposed(ushort buildingId, byte zoneIndex, byte segIndex, short cu, short cv)
        {
            if (_cellStates is null)
            {
                return false;
            }
            var wallKey = new WallCellKey(buildingId, zoneIndex, segIndex, cu, cv);
            if (_cellStates.ContainsKey(wallKey))
            {
                return true;
            }
            var winKey = new WallCellKey(buildingId, zoneIndex, segIndex, cu, cv, (byte)ConstructiveMemberKind.FramedWindowUnit);
            return _cellStates.ContainsKey(winKey);
        }

        internal bool IsCellStructurallyBreached(ushort buildingId, byte zoneIndex, byte segIndex, short cu, short cv) =>
            _structurallyBreachedCells is not null &&
            _structurallyBreachedCells.Contains((buildingId, zoneIndex, segIndex, cu, cv));
    }

    /// <summary>
    /// Pure-C# Sion visual tile staging builders shared by both async background workers and
    /// synchronous main-thread flushes (<c>Smoke.tscn</c>, <c>--showcase</c>, <c>--ref-pose</c>).
    /// Zero Godot dependencies: all buffers use <see cref="System.Numerics"/> value types matching
    /// Godot <c>Vector3</c>/<c>Vector2</c>/<c>Color</c> memory layout 1:1.
    /// </summary>
    public static class SionTileMeshStaging
    {
        public static StagedRcgaTile BuildRcgaTile(SionCityCatalog catalog, int tx, int tz)
        {
            ArgumentNullException.ThrowIfNull(catalog);
            if (!catalog.TryGetTileGeometry(tx, tz, out var tile) || tile is null)
            {
                return StagedRcgaTile.Empty;
            }

            var unpacked = tile.GetOrBuildUnpackedRenderTile();
            int vertCount = unpacked.Positions.Length;
            int idxCount = unpacked.CwBldgRelativeIndices.Length;
            if (vertCount == 0 || idxCount == 0)
            {
                return StagedRcgaTile.Empty;
            }

            var baseIndices = new int[idxCount];
            tile.CopyFilteredRenderIndices(static _ => 0UL, baseIndices);

            var positions = unpacked.Positions;
            var normals = unpacked.Normals;
            var uvs = (Vector2[])unpacked.Uvs.Clone();
            var colors = (Vector4[])unpacked.ColorsRgba.Clone();

            ConstructiveGeometryKernel.PackTileProceduralWindowChannels(
                catalog, tile, unpacked, baseIndices, uvs, colors);

            return new StagedRcgaTile(
                tx, tz,
                positions, normals, uvs, colors,
                baseIndices,
                tile.Buildings.Length);
        }

        public static StagedStreetTile BuildStreetTile(SionStreetCatalog streets, int tx, int tz)
        {
            ArgumentNullException.ThrowIfNull(streets);
            if (!streets.TryGetTile(tx, tz, out var unpacked) || unpacked is null)
            {
                return StagedStreetTile.Empty;
            }
            if (unpacked.Positions.Length == 0 || unpacked.CwRenderIndices.Length == 0)
            {
                return StagedStreetTile.Empty;
            }

            return new StagedStreetTile(
                tx, tz,
                unpacked.BoundsMin,
                unpacked.BoundsMax,
                unpacked.Positions,
                unpacked.Normals,
                unpacked.Uvs,
                unpacked.ColorsRgba,
                unpacked.CwRenderIndices);
        }

        /// <summary>
        /// Builds close-LOD 3D facade articulation buffers (sills, lintels, jambs, stringcourse belts,
        /// plinth caps, SwissCrepis balconies/eaves, and Ultra mullions/transoms) in pure C#.
        /// Background worker callers MUST pass <paramref name="destruction"/> = <see langword="null"/>
        /// and <paramref name="terrain"/> = <see langword="null"/> so workers read only immutable catalog/DEM state.
        /// </summary>
        public static StagedArticulationTile BuildArticulationTile(
            SionCityCatalog catalog,
            int tx,
            int tz,
            SionCityDestructionState? destruction,
            TerrainField? terrain,
            bool includeMullions,
            int renderVer = 0,
            int qualityTier = 1) =>
            BuildArticulationTileCore(
                catalog, tx, tz, destruction, snapshot: null, terrain, includeMullions, renderVer, qualityTier);

        /// <summary>
        /// Thread-safe background worker overload building close-LOD 3D facade articulation
        /// from an immutable <see cref="SionTileArticulationSnapshot"/> and base terrain heights only.
        /// </summary>
        public static StagedArticulationTile BuildArticulationTile(
            SionCityCatalog catalog,
            SionTileArticulationSnapshot snapshot,
            TerrainField? terrain,
            bool includeMullions,
            int renderVer = 0,
            int qualityTier = 1)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            return BuildArticulationTileCore(
                catalog, snapshot.Tx, snapshot.Tz, destruction: null, snapshot, terrain, includeMullions, renderVer, qualityTier);
        }

        private static StagedArticulationTile BuildArticulationTileCore(
            SionCityCatalog catalog,
            int tx,
            int tz,
            SionCityDestructionState? destruction,
            SionTileArticulationSnapshot? snapshot,
            TerrainField? terrain,
            bool includeMullions,
            int renderVer,
            int qualityTier)
        {
            ArgumentNullException.ThrowIfNull(catalog);
            bool baseHeightOnly = snapshot is not null;
            if (!catalog.TryGetTileGeometry(tx, tz, out var tile) || tile is null)
            {
                return new StagedArticulationTile(
                    tx, tz, renderVer, qualityTier,
                    Array.Empty<Vector3>(), Array.Empty<Vector3>(), Array.Empty<Vector2>(),
                    Array.Empty<Vector4>(), Array.Empty<int>());
            }

            var pos = new List<Vector3>(2048);
            var norm = new List<Vector3>(2048);
            var uv = new List<Vector2>(2048);
            var col = new List<Vector4>(2048);
            var idx = new List<int>(4096);
            var apertures = new WindowApertureSpec[256];
            Span<BalconySpanSpec> balcSpans = stackalloc BalconySpanSpec[2];

            for (int bi = 0; bi < tile.Buildings.Length; bi++)
            {
                ref readonly var bh = ref tile.Buildings[bi];
                ushort buildingId = bh.BuildingId;
                var bm = catalog.Buildings[buildingId];
                if (!ConstructiveGeometryKernel.SupportsProceduralWindowsBuilding(bm.MicroZone, bm.ArchStyle))
                {
                    continue;
                }

                ulong collapsedMask = snapshot is not null
                    ? snapshot.GetCollapsedMaskForTileSlot(bi, buildingId)
                    : (destruction is not null ? destruction.GetCollapsedMask(buildingId) : 0UL);
                var zones = catalog.GetZonesForBuilding(buildingId);
                var topo = catalog.GetConstructiveTopology(buildingId);
                bool bldgHasDecomp = snapshot is not null
                    ? snapshot.HasBuildingDecomposedCellsForTileSlot(bi, buildingId)
                    : (destruction is not null && destruction.HasBuildingDecomposedCells(buildingId));
                float slotA = Math.Clamp((int)bh.LocalSlot, 0, 63) / 255f;

                float bldgMinWallY = float.PositiveInfinity;
                float bldgMaxWallY = float.NegativeInfinity;
                for (int zi = 0; zi < bh.ZoneCount && zi < zones.Length; zi++)
                {
                    ref readonly var zc = ref zones[zi];
                    if (zc.Kind == CgaZoneKind.WallBay)
                    {
                        if (zc.BoundsMin.Y < bldgMinWallY) bldgMinWallY = zc.BoundsMin.Y;
                        if (zc.BoundsMax.Y > bldgMaxWallY) bldgMaxWallY = zc.BoundsMax.Y;
                    }
                }
                bool bldgHasPitchedRoof = ConstructiveGeometryKernel.HasIntactPitchedRoof(zones, bh.ZoneCount, collapsedMask);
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
                    float heritageStoneG = ConstructiveKitCatalog.PackPaletteColorG(18, false, ConstructiveFacadeStyle.HeritageOldTown);
                    float crepisSillG = ConstructiveKitCatalog.PackPaletteColorG(18, false, ConstructiveFacadeStyle.SwissCrepis);
                    float concSlabG = ConstructiveKitCatalog.PackPaletteColorG(7, false, ConstructiveFacadeStyle.VissigenConcrete);
                    float darkTrimG = ConstructiveKitCatalog.PackPaletteColorG(8, false, ConstructiveFacadeStyle.VissigenConcrete);
                    float railSteelG = ConstructiveKitCatalog.PackPaletteColorG(9, false, ConstructiveFacadeStyle.IndustrialSteel);
                    float woodMullionG = ConstructiveKitCatalog.PackPaletteColorG(18, false, ConstructiveFacadeStyle.HeritageOldTown);
                    float ironDarkG = ConstructiveKitCatalog.PackPaletteColorG(24, false, ConstructiveFacadeStyle.HeritageOldTown);
                    float shutterBlueG = ConstructiveKitCatalog.PackPaletteColorG(21, false, ConstructiveFacadeStyle.HeritageOldTown);
                    float shutterGreenG = ConstructiveKitCatalog.PackPaletteColorG(12, false, ConstructiveFacadeStyle.HeritageOldTown);
                    float shutterRedG = ConstructiveKitCatalog.PackPaletteColorG(13, false, ConstructiveFacadeStyle.HeritageOldTown);
                    float awningRedG = ConstructiveKitCatalog.PackPaletteColorG(13, false, ConstructiveFacadeStyle.HeritageOldTown);
                    float awningDarkG = ConstructiveKitCatalog.PackPaletteColorG(16, false, ConstructiveFacadeStyle.HeritageOldTown);
                    float awningGreenG = ConstructiveKitCatalog.PackPaletteColorG(12, false, ConstructiveFacadeStyle.HeritageOldTown);

                    var sillCol = new Vector4(zoneR, heritageStoneG, 0.96f, slotA);
                    var lintelCol = new Vector4(zoneR, heritageStoneG, 0.95f, slotA);
                    var jambCol = new Vector4(zoneR, heritageStoneG, 0.92f, slotA);
                    var beltCol = new Vector4(zoneR, heritageStoneG, 0.94f, slotA);
                    var plinthCol = new Vector4(zoneR, heritageStoneG, 0.86f, slotA);
                    var mullionCol = new Vector4(zoneR, woodMullionG, 0.95f, slotA);
                    var ironDarkCol = new Vector4(zoneR, ironDarkG, 0.72f, slotA);
                    var shutterBlueCol = new Vector4(zoneR, shutterBlueG, 0.90f, slotA);
                    var shutterGreenCol = new Vector4(zoneR, shutterGreenG, 0.88f, slotA);
                    var shutterRedCol = new Vector4(zoneR, shutterRedG, 0.88f, slotA);
                    var awningRedCol = new Vector4(zoneR, awningRedG, 0.82f, slotA);
                    var awningDarkCol = new Vector4(zoneR, awningDarkG, 0.80f, slotA);
                    var awningGreenCol = new Vector4(zoneR, awningGreenG, 0.82f, slotA);

                    var crepisSillCol = new Vector4(zoneR, crepisSillG, 0.96f, slotA);
                    var crepisPlinthLipCol = new Vector4(zoneR, concSlabG, 0.86f, slotA);
                    var balconySlabCol = new Vector4(zoneR, concSlabG, 0.92f, slotA);
                    var balconyRailCol = new Vector4(zoneR, railSteelG, 0.72f, slotA);
                    var eaveSoffitCol = new Vector4(zoneR, crepisSillG, 0.88f, slotA);
                    var eaveFasciaCol = new Vector4(zoneR, darkTrimG, 0.82f, slotA);
                    var modernSillCol = new Vector4(zoneR, darkTrimG, 0.86f, slotA);

                    bool zoneDecomp = bldgHasDecomp && (snapshot is not null
                        ? snapshot.HasZoneDecomposedCells(buildingId, (byte)z)
                        : destruction!.HasZoneDecomposedCells(buildingId, (byte)z));
                    for (int si = 0; si < zData.Segments.Length; si++)
                    {
                        WallBaySegment seg = zData.Segments[si];
                        float segVisYBot = catalog.GetSegmentVisYBot(in seg, terrain);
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

                        bool segDecomp = zoneDecomp && (snapshot is not null
                            ? snapshot.HasSegmentDecomposedCells(buildingId, (byte)z, (byte)si)
                            : destruction!.HasSegmentDecomposedCells(buildingId, (byte)z, (byte)si));
                        var grid = SegmentCellGrid.ForSegment(in seg, in prof, hasWinOvr, segVisYBot, allowProceduralWindows: true);
                        float bldgTerrainY = segVisYBot - 0.75f;

                        bool IsSpanIntact(float u0, float u1, float y0, float y1)
                        {
                            if (!segDecomp)
                            {
                                return true;
                            }
                            if (u0 < seg.UMin + ConstructiveKitCatalog.CornerQuoinSpanM &&
                                (snapshot is not null
                                    ? snapshot.HasAnyActiveQuoin(zData.QuoinIndicesMin[si], buildingId, y0, y1)
                                    : zData.HasAnyActiveQuoinMin(si, destruction!, buildingId, y0, y1)))
                            {
                                return false;
                            }
                            if (u1 > seg.UMax - ConstructiveKitCatalog.CornerQuoinSpanM &&
                                (snapshot is not null
                                    ? snapshot.HasAnyActiveQuoin(zData.QuoinIndicesMax[si], buildingId, y0, y1)
                                    : zData.HasAnyActiveQuoinMax(si, destruction!, buildingId, y0, y1)))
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
                                    bool cellDecomp = snapshot is not null
                                        ? snapshot.IsCellDecomposed(buildingId, (byte)z, (byte)si, cu, cv)
                                        : IsCellDecomposed(destruction!, buildingId, (byte)z, (byte)si, cu, cv);
                                    if (cellDecomp)
                                    {
                                        return false;
                                    }
                                }
                            }
                            return true;
                        }

                        bool IsStructuralSpanIntact(float u0, float u1, float y0, float y1)
                        {
                            if (!segDecomp)
                            {
                                return true;
                            }
                            if (u0 < seg.UMin + ConstructiveKitCatalog.CornerQuoinSpanM &&
                                (snapshot is not null
                                    ? snapshot.HasAnyActiveQuoin(zData.QuoinIndicesMin[si], buildingId, y0, y1)
                                    : zData.HasAnyActiveQuoinMin(si, destruction!, buildingId, y0, y1)))
                            {
                                return false;
                            }
                            if (u1 > seg.UMax - ConstructiveKitCatalog.CornerQuoinSpanM &&
                                (snapshot is not null
                                    ? snapshot.HasAnyActiveQuoin(zData.QuoinIndicesMax[si], buildingId, y0, y1)
                                    : zData.HasAnyActiveQuoinMax(si, destruction!, buildingId, y0, y1)))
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
                                    bool cellBreached = snapshot is not null
                                        ? snapshot.IsCellStructurallyBreached(buildingId, (byte)z, (byte)si, cu, cv)
                                        : ConstructiveGeometryKernel.IsCellStructurallyBreached(destruction!, buildingId, (byte)z, (byte)si, cu, cv);
                                    if (cellBreached)
                                    {
                                        return false;
                                    }
                                }
                            }
                            return true;
                        }

                        void EmitHorizontalBand(float uStart, float uEnd, float y0, float y1, float d0, float d1, Vector4 bandCol, bool structuralOnly = false)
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
                                bool intact = structuralOnly
                                    ? IsStructuralSpanIntact(s0, s1, y0, y1)
                                    : IsSpanIntact(s0, s1, y0, y1);
                                if (s1 - s0 >= 0.15f && intact)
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
                                float winH = wv1 - wv0;
                                float winW = wu1 - wu0;
                                // Sample exact local terrain elevation under this window so sloped Old Town blocks stay accurate
                                Vector3 winWorld = seg.LocalToWorld(0.5f * (wu0 + wu1), wv0, 0f);
                                float localGroundY = terrain is not null
                                    ? (baseHeightOnly ? terrain.SampleStaticHeightThreadSafe(winWorld.X, winWorld.Z) : terrain.SampleHeight(winWorld.X, winWorld.Z))
                                    : bldgMinWallY;
                                float heightAboveGround = wv0 - localGroundY;
                                bool isUpperStory = heightAboveGround >= 3.0f;
                                bool isGroundShop = heightAboveGround < 3.0f && bm.MicroZone == CgaMicroZone.OldTown;
                                // World-space townhouse band (15m) synchronized with sion_building_common.gdshaderinc plaster tint
                                int houseIdx = (int)MathF.Floor((winWorld.X * 0.25f + winWorld.Z * 0.97f) / 15.0f);
                                float hHash = MathF.Abs(MathF.Sin(houseIdx * 12.9898f + 4.1414f) * 43758.5453f);
                                hHash -= MathF.Floor(hHash);
                                Vector4 shutterCol = hHash < 0.56f
                                    ? shutterBlueCol
                                    : (hHash < 0.80f ? shutterGreenCol : shutterRedCol);

                                if (wv0 - sillY0 >= 0.04f && (wv0 - bldgTerrainY) >= 0.92f)
                                {
                                    float sU0 = MathF.Max(seg.UMin + 0.02f, wu0 - 0.09f);
                                    float sU1 = MathF.Min(seg.UMax - 0.02f, wu1 + 0.09f);
                                    AddArticulationBox(in seg, sU0, sU1, sillY0, wv0, -0.015f, 0.11f, sillCol, pos, norm, uv, col, idx);
                                }

                                if (lintelY1 - wv1 >= 0.04f)
                                {
                                    float lU0 = MathF.Max(seg.UMin + 0.02f, wu0 - 0.10f);
                                    float lU1 = MathF.Min(seg.UMax - 0.02f, wu1 + 0.10f);
                                    AddArticulationBox(in seg, lU0, lU1, wv1, lintelY1 + 0.04f, -0.015f, 0.095f, lintelCol, pos, norm, uv, col, idx);
                                }

                                float visWv0 = MathF.Max(wv0, segVisYBot);
                                if (wv1 - visWv0 >= 0.20f)
                                {
                                    float lj0 = MathF.Max(seg.UMin + 0.02f, wu0 - 0.085f);
                                    if (wu0 - lj0 >= 0.025f)
                                    {
                                        AddArticulationBox(in seg, lj0, wu0, visWv0, wv1, -0.015f, 0.060f, jambCol, pos, norm, uv, col, idx);
                                    }
                                    float rj1 = MathF.Min(seg.UMax - 0.02f, wu1 + 0.085f);
                                    if (rj1 - wu1 >= 0.025f)
                                    {
                                        AddArticulationBox(in seg, wu1, rj1, visWv0, wv1, -0.015f, 0.060f, jambCol, pos, norm, uv, col, idx);
                                    }

                                    // 3D Hinged Louvered Wooden Shutters (volets battants) flanking every upper-story Old Town window
                                    if (isUpperStory && bm.MicroZone == CgaMicroZone.OldTown && winW >= 0.65f && winH >= 0.90f)
                                    {
                                        float shW = Math.Clamp(winW * 0.42f, 0.28f, 0.48f);
                                        float lSh1 = wu0 - 0.06f;
                                        float lSh0 = lSh1 - shW;
                                        if (lSh0 >= seg.UMin + 0.03f)
                                        {
                                            AddArticulationBox(in seg, lSh0, lSh1, visWv0 + 0.02f, wv1 - 0.02f, 0.01f, 0.065f, shutterCol, pos, norm, uv, col, idx);
                                        }
                                        float rSh0 = wu1 + 0.06f;
                                        float rSh1 = rSh0 + shW;
                                        if (rSh1 <= seg.UMax - 0.03f)
                                        {
                                            AddArticulationBox(in seg, rSh0, rSh1, visWv0 + 0.02f, wv1 - 0.02f, 0.01f, 0.065f, shutterCol, pos, norm, uv, col, idx);
                                        }

                                        // Ornate Wrought-Iron Juliet / Cantilevered Balconies on select 2nd/3rd story Old Town windows
                                        int winHash = Math.Abs(buildingId * 31 + si * 13 + wi * 7);
                                        if (heightAboveGround >= 3.4f && heightAboveGround <= 10.5f && (winHash % 5) == 0 && winW >= 0.85f)
                                        {
                                            float bU0 = MathF.Max(seg.UMin + 0.04f, wu0 - 0.30f);
                                            float bU1 = MathF.Min(seg.UMax - 0.04f, wu1 + 0.30f);
                                            float bDepth = 0.72f;
                                            float slabY1 = visWv0 + 0.02f;
                                            float slabY0 = slabY1 - 0.12f;
                                            float railY1 = slabY1 + 0.88f;
                                            AddArticulationBox(in seg, bU0, bU1, slabY0, slabY1, -0.02f, bDepth, sillCol, pos, norm, uv, col, idx);
                                            AddArticulationBox(in seg, bU0 + 0.14f, bU0 + 0.28f, slabY0 - 0.26f, slabY0, 0.0f, bDepth * 0.75f, sillCol, pos, norm, uv, col, idx);
                                            AddArticulationBox(in seg, bU1 - 0.28f, bU1 - 0.14f, slabY0 - 0.26f, slabY0, 0.0f, bDepth * 0.75f, sillCol, pos, norm, uv, col, idx);
                                            AddArticulationBox(in seg, bU0, bU1, railY1 - 0.045f, railY1, bDepth - 0.045f, bDepth, ironDarkCol, pos, norm, uv, col, idx);
                                            AddArticulationBox(in seg, bU0, bU1, slabY1 + 0.05f, slabY1 + 0.085f, bDepth - 0.04f, bDepth - 0.005f, ironDarkCol, pos, norm, uv, col, idx);
                                            AddArticulationBox(in seg, bU0, bU0 + 0.04f, railY1 - 0.045f, railY1, 0.0f, bDepth, ironDarkCol, pos, norm, uv, col, idx);
                                            AddArticulationBox(in seg, bU1 - 0.04f, bU1, railY1 - 0.045f, railY1, 0.0f, bDepth, ironDarkCol, pos, norm, uv, col, idx);
                                            int nP = Math.Clamp((int)MathF.Round((bU1 - bU0) / 0.18f), 5, 14);
                                            float pStep = (bU1 - bU0) / (nP + 1);
                                            for (int pk = 1; pk <= nP; pk++)
                                            {
                                                float pu = bU0 + pk * pStep;
                                                AddArticulationBox(in seg, pu - 0.012f, pu + 0.012f, slabY1 + 0.05f, railY1 - 0.04f, bDepth - 0.035f, bDepth - 0.01f, ironDarkCol, pos, norm, uv, col, idx);
                                            }
                                        }
                                    }

                                    // Projecting Ground-Floor Shopfront Fabric Awnings on Old Town story 0
                                    if (isGroundShop && winW >= 0.70f)
                                    {
                                        int awnPick = Math.Abs(houseIdx * 11 + buildingId * 3) % 3;
                                        Vector4 awnCol = awnPick == 0 ? awningRedCol : (awnPick == 1 ? awningDarkCol : awningGreenCol);
                                        float aU0 = MathF.Max(seg.UMin + 0.03f, wu0 - 0.28f);
                                        float aU1 = MathF.Min(seg.UMax - 0.03f, wu1 + 0.28f);
                                        float aTop = MathF.Min(seg.YTop - 0.15f, wv1 + 0.22f);
                                        AddArticulationBox(in seg, aU0, aU1, aTop - 0.14f, aTop, 0.0f, 0.42f, awnCol, pos, norm, uv, col, idx);
                                        AddArticulationBox(in seg, aU0, aU1, aTop - 0.28f, aTop - 0.12f, 0.36f, 0.80f, awnCol, pos, norm, uv, col, idx);
                                        AddArticulationBox(in seg, aU0, aU1, aTop - 0.42f, aTop - 0.26f, 0.74f, 1.15f, awnCol, pos, norm, uv, col, idx);
                                        AddArticulationBox(in seg, aU0, aU1, aTop - 0.60f, aTop - 0.40f, 1.10f, 1.16f, awnCol, pos, norm, uv, col, idx);
                                    }

                                    if (includeMullions && (wu1 - wu0) >= 0.55f && (wv1 - visWv0) >= 0.55f)
                                    {
                                        float uMid = 0.5f * (wu0 + wu1);
                                        AddArticulationBox(in seg, uMid - 0.022f, uMid + 0.022f, visWv0, wv1, -0.01f, 0.025f, mullionCol, pos, norm, uv, col, idx);
                                        float yTransom = wv0 + 0.64f * (wv1 - wv0);
                                        if (yTransom > visWv0 + 0.12f && yTransom < wv1 - 0.08f)
                                        {
                                            AddArticulationBox(in seg, wu0, wu1, yTransom - 0.020f, yTransom + 0.020f, -0.01f, 0.025f, mullionCol, pos, norm, uv, col, idx);
                                        }
                                        float yLow = wv0 + 0.32f * (wv1 - wv0);
                                        if (yLow > visWv0 + 0.10f && yLow < yTransom - 0.10f)
                                        {
                                            AddArticulationBox(in seg, wu0, wu1, yLow - 0.016f, yLow + 0.016f, -0.01f, 0.022f, mullionCol, pos, norm, uv, col, idx);
                                        }
                                    }
                                }
                            }
                            else if (facadeStyle == ConstructiveFacadeStyle.SwissCrepis)
                            {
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
                                float slimSillY0 = MathF.Max(segVisYBot + 0.02f, wv0 - 0.055f);
                                if (wv0 - slimSillY0 >= 0.03f)
                                {
                                    float sU0 = MathF.Max(seg.UMin + 0.02f, wu0 - 0.025f);
                                    float sU1 = MathF.Min(seg.UMax - 0.02f, wu1 + 0.025f);
                                    AddArticulationBox(in seg, sU0, sU1, slimSillY0, wv0, -0.012f, 0.055f, modernSillCol, pos, norm, uv, col, idx);
                                }
                            }
                        }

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

                            float plY1 = segVisYBot;
                            float plY0 = segVisYBot - 0.12f;
                            if (plY0 >= seg.YBot + 0.02f && plY1 <= seg.YTop - 0.35f)
                            {
                                EmitHorizontalBand(beltU0, beltU1, plY0, plY1, -0.015f, 0.085f, plinthCol);
                            }

                            // Historic Old Town projecting roofline cornice, pitched roof slope & triangular gable pediment
                            if (seg.YTop >= bldgMaxWallY - 6.0f && (seg.YTop - bldgMinWallY) >= 10.5f)
                            {
                                float cU0 = seg.UMin - 0.06f;
                                float cU1 = seg.UMax + 0.06f;
                                float roofTileG = ConstructiveKitCatalog.PackPaletteColorG(16, false, ConstructiveFacadeStyle.HeritageOldTown);
                                var roofCol = new Vector4(zoneR, roofTileG, 0.84f, slotA);
                                var wallPlasterCol = new Vector4(zoneR, ConstructiveKitCatalog.PackPaletteColorG(zonePal, false, ConstructiveFacadeStyle.HeritageOldTown), 0.92f, slotA);

                                // Molded stone cornice + dark timber soffit overhang
                                EmitHorizontalBand(cU0, cU1, seg.YTop - 0.24f, seg.YTop - 0.08f, -0.02f, 0.24f, beltCol, structuralOnly: true);
                                EmitHorizontalBand(cU0, cU1, seg.YTop - 0.08f, seg.YTop + 0.08f, -0.02f, 0.56f, ironDarkCol, structuralOnly: true);

                                // Visible stepped pitched roof slope rising above cornice so facades never read as flat modern slabs
                                for (int rs = 0; rs < 5; rs++)
                                {
                                    float ry0 = seg.YTop + 0.06f + rs * 0.42f;
                                    float ry1 = ry0 + 0.45f;
                                    float rd1 = 0.52f - rs * 0.48f;
                                    float rd0 = rd1 - 0.54f;
                                    EmitHorizontalBand(cU0, cU1, ry0, ry1, rd0, rd1, roofCol, structuralOnly: true);
                                }

                                // Classic Sion triangular gable pediment with limestone rake molding on wide Old Town street facades
                                if (bm.MicroZone == CgaMicroZone.OldTown && spanU >= 8.0f)
                                {
                                    float gMid = 0.5f * (seg.UMin + seg.UMax);
                                    float gHalfW = MathF.Min(3.4f, spanU * 0.26f);
                                    const int pedSteps = 6;
                                    float pedH = 2.45f;
                                    for (int ps = 0; ps < pedSteps; ps++)
                                    {
                                        float t0 = ps / (float)pedSteps;
                                        float t1 = (ps + 1) / (float)pedSteps;
                                        float hw = gHalfW * (1.0f - t0 * 0.92f);
                                        float py0 = seg.YTop + 0.06f + t0 * pedH;
                                        float py1 = seg.YTop + 0.06f + t1 * pedH;
                                        AddArticulationBox(in seg, gMid - hw, gMid + hw, py0, py1, -0.04f, 0.14f, wallPlasterCol, pos, norm, uv, col, idx);
                                        AddArticulationBox(in seg, gMid - hw - 0.16f, gMid - hw + 0.04f, py0, py1 + 0.08f, -0.02f, 0.26f, beltCol, pos, norm, uv, col, idx);
                                        AddArticulationBox(in seg, gMid + hw - 0.04f, gMid + hw + 0.16f, py0, py1 + 0.08f, -0.02f, 0.26f, beltCol, pos, norm, uv, col, idx);
                                    }
                                    // Oval oculus frame in pediment center
                                    AddArticulationBox(in seg, gMid - 0.36f, gMid + 0.36f, seg.YTop + 0.72f, seg.YTop + 1.52f, 0.10f, 0.20f, beltCol, pos, norm, uv, col, idx);
                                    AddArticulationBox(in seg, gMid - 0.24f, gMid + 0.24f, seg.YTop + 0.84f, seg.YTop + 1.40f, 0.14f, 0.22f, ironDarkCol, pos, norm, uv, col, idx);
                                }
                            }
                        }
                        else if (facadeStyle == ConstructiveFacadeStyle.SwissCrepis)
                        {
                            if (spanU >= 2.0f && segVisYBot >= seg.YBot + 0.08f && segVisYBot <= seg.YTop - 0.35f)
                            {
                                EmitHorizontalBand(seg.UMin + 0.02f, seg.UMax - 0.02f, segVisYBot - 0.07f, segVisYBot, -0.010f, 0.042f, crepisPlinthLipCol);
                            }

                            int balcCount = ConstructiveGeometryKernel.ComputeSwissCrepisBalconySpans(
                                catalog, buildingId, in seg, in prof, hasWinOvr, bldgIsMultiStory, bldgMinWallY, segVisYBot, balcSpans, terrain, staticTerrainOnly: baseHeightOnly);
                            for (int bk = 0; bk < balcCount; bk++)
                            {
                                ref readonly var bs = ref balcSpans[bk];
                                float bU0 = bs.U0;
                                float bU1 = bs.U1;
                                float slabY0 = bs.SlabY0;
                                float slabY1 = bs.SlabY1;
                                float railTopY1 = bs.RailTopY1;
                                if (!IsStructuralSpanIntact(bU0, bU1, slabY0, railTopY1))
                                {
                                    continue;
                                }

                                float balcW = bU1 - bU0;
                                const float balcDepth = ConstructiveGeometryKernel.BalconyDepthM;
                                AddArticulationBox(in seg, bU0, bU1, slabY0, slabY1, -0.02f, balcDepth, balconySlabCol, pos, norm, uv, col, idx);
                                AddArticulationBox(in seg, bU0, bU1, railTopY1 - 0.055f, railTopY1, balcDepth - 0.06f, balcDepth, balconyRailCol, pos, norm, uv, col, idx);
                                AddArticulationBox(in seg, bU0, bU1, slabY1 + 0.05f, slabY1 + 0.09f, balcDepth - 0.05f, balcDepth - 0.01f, balconyRailCol, pos, norm, uv, col, idx);
                                AddArticulationBox(in seg, bU0, bU0 + 0.045f, railTopY1 - 0.055f, railTopY1, 0.0f, balcDepth, balconyRailCol, pos, norm, uv, col, idx);
                                AddArticulationBox(in seg, bU1 - 0.045f, bU1, railTopY1 - 0.055f, railTopY1, 0.0f, balcDepth, balconyRailCol, pos, norm, uv, col, idx);
                                AddArticulationBox(in seg, bU0, bU0 + 0.040f, slabY1 + 0.05f, slabY1 + 0.09f, 0.0f, balcDepth, balconyRailCol, pos, norm, uv, col, idx);
                                AddArticulationBox(in seg, bU1 - 0.040f, bU1, slabY1 + 0.05f, slabY1 + 0.09f, 0.0f, balcDepth, balconyRailCol, pos, norm, uv, col, idx);
                                AddArticulationBox(in seg, bU0, bU0 + 0.045f, slabY1, railTopY1, balcDepth - 0.055f, balcDepth, balconyRailCol, pos, norm, uv, col, idx);
                                AddArticulationBox(in seg, bU1 - 0.045f, bU1, slabY1, railTopY1, balcDepth - 0.055f, balcDepth, balconyRailCol, pos, norm, uv, col, idx);
                                AddArticulationBox(in seg, bU0, bU0 + 0.032f, slabY1 + 0.05f, railTopY1 - 0.05f, 0.48f, 0.52f, balconyRailCol, pos, norm, uv, col, idx);
                                AddArticulationBox(in seg, bU1 - 0.032f, bU1, slabY1 + 0.05f, railTopY1 - 0.05f, 0.48f, 0.52f, balconyRailCol, pos, norm, uv, col, idx);
                                int nPickets = Math.Clamp((int)MathF.Round(balcW / 0.45f) - 1, 3, 18);
                                float picketStep = balcW / (nPickets + 1);
                                for (int pk = 1; pk <= nPickets; pk++)
                                {
                                    float pu = bU0 + pk * picketStep;
                                    AddArticulationBox(in seg, pu - 0.016f, pu + 0.016f, slabY1 + 0.05f, railTopY1 - 0.05f, balcDepth - 0.045f, balcDepth - 0.015f, balconyRailCol, pos, norm, uv, col, idx);
                                }
                            }

                            if (ConstructiveGeometryKernel.CanEmitSwissCrepisRoofEave(catalog, buildingId, in seg, bldgHasPitchedRoof, bldgMaxWallY))
                            {
                                float eU0 = seg.UMin - 0.08f;
                                float eU1 = seg.UMax + 0.08f;
                                EmitHorizontalBand(eU0, eU1, seg.YTop - 0.13f, seg.YTop + 0.04f, -0.02f, 0.55f, eaveSoffitCol, structuralOnly: true);
                                EmitHorizontalBand(eU0, eU1, seg.YTop - 0.11f, seg.YTop + 0.05f, 0.52f, 0.58f, eaveFasciaCol, structuralOnly: true);
                            }
                        }
                    }
                }
            }

            if (pos.Count == 0 || idx.Count == 0)
            {
                return new StagedArticulationTile(
                    tx, tz, renderVer, qualityTier,
                    Array.Empty<Vector3>(), Array.Empty<Vector3>(), Array.Empty<Vector2>(),
                    Array.Empty<Vector4>(), Array.Empty<int>());
            }

            return new StagedArticulationTile(
                tx, tz, renderVer, qualityTier,
                pos.ToArray(), norm.ToArray(), uv.ToArray(), col.ToArray(), idx.ToArray());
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

        private static void AddArticulationBox(
            in WallBaySegment seg,
            float u0,
            float u1,
            float y0,
            float y1,
            float d0,
            float d1,
            Vector4 color,
            List<Vector3> outPos,
            List<Vector3> outNorm,
            List<Vector2> outUv,
            List<Vector4> outCol,
            List<int> outIdx)
        {
            if (u1 - u0 < 0.01f || y1 - y0 < 0.01f || d1 - d0 < 0.005f)
            {
                return;
            }

            Vector3 p000 = seg.LocalToWorld(u0, y0, d0);
            Vector3 p100 = seg.LocalToWorld(u1, y0, d0);
            Vector3 p110 = seg.LocalToWorld(u1, y1, d0);
            Vector3 p010 = seg.LocalToWorld(u0, y1, d0);
            Vector3 p001 = seg.LocalToWorld(u0, y0, d1);
            Vector3 p101 = seg.LocalToWorld(u1, y0, d1);
            Vector3 p111 = seg.LocalToWorld(u1, y1, d1);
            Vector3 p011 = seg.LocalToWorld(u0, y1, d1);

            Vector3 nOut = seg.N_Out;
            Vector3 tU = seg.T_U;
            Vector3 nUp = Vector3.UnitY;
            Vector3 nDown = -Vector3.UnitY;
            Vector3 nLeft = -tU;

            static void EmitQuad(
                Vector3 q0, Vector3 q1, Vector3 q2, Vector3 q3, Vector3 n, Vector4 c,
                List<Vector3> op, List<Vector3> on, List<Vector2> ou, List<Vector4> oc, List<int> oi)
            {
                int b = op.Count;
                op.Add(q0); op.Add(q1); op.Add(q2); op.Add(q3);
                on.Add(n); on.Add(n); on.Add(n); on.Add(n);
                ou.Add(new Vector2(0f, 0f)); ou.Add(new Vector2(1f, 0f)); ou.Add(new Vector2(1f, 1f)); ou.Add(new Vector2(0f, 1f));
                oc.Add(c); oc.Add(c); oc.Add(c); oc.Add(c);
                oi.Add(b); oi.Add(b + 2); oi.Add(b + 1);
                oi.Add(b); oi.Add(b + 3); oi.Add(b + 2);
            }

            EmitQuad(p001, p101, p111, p011, nOut, color, outPos, outNorm, outUv, outCol, outIdx);
            EmitQuad(p011, p111, p110, p010, nUp, color, outPos, outNorm, outUv, outCol, outIdx);
            EmitQuad(p000, p100, p101, p001, nDown, color, outPos, outNorm, outUv, outCol, outIdx);
            EmitQuad(p101, p100, p110, p111, tU, color, outPos, outNorm, outUv, outCol, outIdx);
            EmitQuad(p000, p001, p011, p010, nLeft, color, outPos, outNorm, outUv, outCol, outIdx);
        }
    }
}
