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

            var positions = (Vector3[])unpacked.Positions.Clone();
            var normals = (Vector3[])unpacked.Normals.Clone();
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
            int qualityTier = 1)
        {
            ArgumentNullException.ThrowIfNull(catalog);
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

                ulong collapsedMask = destruction is not null ? destruction.GetCollapsedMask(buildingId) : 0UL;
                var zones = catalog.GetZonesForBuilding(buildingId);
                var topo = catalog.GetConstructiveTopology(buildingId);
                bool bldgHasDecomp = destruction is not null && destruction.HasBuildingDecomposedCells(buildingId);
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
                    float heritageStoneG = ConstructiveKitCatalog.PackPaletteColorG(10, false, ConstructiveFacadeStyle.HeritageOldTown);
                    float crepisSillG = ConstructiveKitCatalog.PackPaletteColorG(18, false, ConstructiveFacadeStyle.SwissCrepis);
                    float concSlabG = ConstructiveKitCatalog.PackPaletteColorG(7, false, ConstructiveFacadeStyle.VissigenConcrete);
                    float darkTrimG = ConstructiveKitCatalog.PackPaletteColorG(8, false, ConstructiveFacadeStyle.VissigenConcrete);
                    float railSteelG = ConstructiveKitCatalog.PackPaletteColorG(9, false, ConstructiveFacadeStyle.IndustrialSteel);
                    float woodMullionG = ConstructiveKitCatalog.PackPaletteColorG(14, false, ConstructiveFacadeStyle.HeritageOldTown);

                    var sillCol = new Vector4(zoneR, heritageStoneG, 0.92f, slotA);
                    var lintelCol = new Vector4(zoneR, heritageStoneG, 0.90f, slotA);
                    var jambCol = new Vector4(zoneR, heritageStoneG, 0.85f, slotA);
                    var beltCol = new Vector4(zoneR, heritageStoneG, 0.88f, slotA);
                    var plinthCol = new Vector4(zoneR, heritageStoneG, 0.82f, slotA);
                    var mullionCol = new Vector4(zoneR, woodMullionG, 0.88f, slotA);

                    var crepisSillCol = new Vector4(zoneR, crepisSillG, 0.96f, slotA);
                    var crepisPlinthLipCol = new Vector4(zoneR, concSlabG, 0.86f, slotA);
                    var balconySlabCol = new Vector4(zoneR, concSlabG, 0.92f, slotA);
                    var balconyRailCol = new Vector4(zoneR, railSteelG, 0.72f, slotA);
                    var eaveSoffitCol = new Vector4(zoneR, crepisSillG, 0.88f, slotA);
                    var eaveFasciaCol = new Vector4(zoneR, darkTrimG, 0.82f, slotA);
                    var modernSillCol = new Vector4(zoneR, darkTrimG, 0.86f, slotA);

                    bool zoneDecomp = bldgHasDecomp && destruction!.HasZoneDecomposedCells(buildingId, (byte)z);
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

                        bool IsStructuralSpanIntact(float u0, float u1, float y0, float y1)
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
                                    if (ConstructiveGeometryKernel.IsCellStructurallyBreached(destruction!, buildingId, (byte)z, (byte)si, cu, cv))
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
                        }
                        else if (facadeStyle == ConstructiveFacadeStyle.SwissCrepis)
                        {
                            if (spanU >= 2.0f && segVisYBot >= seg.YBot + 0.08f && segVisYBot <= seg.YTop - 0.35f)
                            {
                                EmitHorizontalBand(seg.UMin + 0.02f, seg.UMax - 0.02f, segVisYBot - 0.07f, segVisYBot, -0.010f, 0.042f, crepisPlinthLipCol);
                            }

                            int balcCount = ConstructiveGeometryKernel.ComputeSwissCrepisBalconySpans(
                                catalog, buildingId, in seg, in prof, hasWinOvr, bldgIsMultiStory, bldgMinWallY, segVisYBot, balcSpans, terrain);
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
