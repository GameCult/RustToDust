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

    /// <summary>
    /// Pure-C# Sion visual tile staging builders shared by both async background workers and
    /// synchronous main-thread flushes (<c>Smoke.tscn</c>, <c>--showcase</c>, <c>--ref-pose</c>).
    /// Zero Godot dependencies: all buffers use <see cref="System.Numerics"/> value types matching
    /// Godot <c>Vector3</c>/<c>Vector2</c>/<c>Color</c> memory layout 1:1.
    /// </summary>
    public static class SionTileMeshStaging
    {
        public const float MinKitSegmentSpanUM = 1.6f;
        public const float MinKitSegmentSpanYM = 1.8f;
        public const float NarrowAlleyNoAwningClearWidthM = 4.5f;

        private readonly record struct NearbyWallSeg(
            ushort BuildingId,
            float Ax,
            float Az,
            float Bx,
            float Bz,
            float YBot,
            float YTop);

        private sealed class NearbyWallIndex
        {
            private const float CellSizeM = 8.0f;
            private readonly Dictionary<(int Cx, int Cz), List<NearbyWallSeg>> _cells = new();

            public static NearbyWallIndex BuildForTile(SionCityCatalog catalog, int centerTx, int centerTz)
            {
                var idx = new NearbyWallIndex();
                for (int tz = Math.Max(0, centerTz - 1); tz <= Math.Min(15, centerTz + 1); tz++)
                {
                    for (int tx = Math.Max(0, centerTx - 1); tx <= Math.Min(15, centerTx + 1); tx++)
                    {
                        if (!catalog.TryGetTileGeometry(tx, tz, out var t) || t is null)
                        {
                            continue;
                        }
                        for (int bi = 0; bi < t.Buildings.Length; bi++)
                        {
                            ushort bId = t.Buildings[bi].BuildingId;
                            var zones = catalog.GetZonesForBuilding(bId);
                            int zCnt = Math.Min((int)t.Buildings[bi].ZoneCount, zones.Length);
                            for (int z = 0; z < zCnt; z++)
                            {
                                ref readonly var zm = ref zones[z];
                                if (zm.Kind != CgaZoneKind.WallBay || !zm.IsExterior)
                                {
                                    continue;
                                }
                                if (!catalog.TryGetConstructiveZoneData(bId, z, out var zd) || zd.Segments.Length == 0)
                                {
                                    continue;
                                }
                                for (int si = 0; si < zd.Segments.Length; si++)
                                {
                                    ref readonly var s = ref zd.Segments[si];
                                    if (s.UMax - s.UMin < 0.8f || s.YTop - s.YBot < 1.2f)
                                    {
                                        continue;
                                    }
                                    Vector3 a = s.LocalToWorld(s.UMin, s.YBot, 0f);
                                    Vector3 b = s.LocalToWorld(s.UMax, s.YBot, 0f);
                                    var rec = new NearbyWallSeg(bId, a.X, a.Z, b.X, b.Z, s.YBot, s.YTop);
                                    int cx0 = (int)MathF.Floor(MathF.Min(a.X, b.X) / CellSizeM);
                                    int cx1 = (int)MathF.Floor(MathF.Max(a.X, b.X) / CellSizeM);
                                    int cz0 = (int)MathF.Floor(MathF.Min(a.Z, b.Z) / CellSizeM);
                                    int cz1 = (int)MathF.Floor(MathF.Max(a.Z, b.Z) / CellSizeM);
                                    for (int cz = cz0; cz <= cz1; cz++)
                                    {
                                        for (int cx = cx0; cx <= cx1; cx++)
                                        {
                                            var key = (cx, cz);
                                            if (!idx._cells.TryGetValue(key, out var list))
                                            {
                                                list = new List<NearbyWallSeg>(8);
                                                idx._cells[key] = list;
                                            }
                                            list.Add(rec);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                return idx;
            }

            public bool HasOpposingWallWithin(
                ushort selfBuildingId,
                Vector3 bayOrigin,
                Vector3 nOut,
                float y0,
                float y1,
                float maxDistM)
            {
                float ox = bayOrigin.X;
                float oz = bayOrigin.Z;
                float nx = nOut.X;
                float nz = nOut.Z;
                float nLen = MathF.Sqrt(nx * nx + nz * nz);
                if (nLen < 1e-4f)
                {
                    return false;
                }
                nx /= nLen;
                nz /= nLen;

                float maxDistSq = maxDistM * maxDistM;
                int cx0 = (int)MathF.Floor((ox - maxDistM) / CellSizeM);
                int cx1 = (int)MathF.Floor((ox + maxDistM) / CellSizeM);
                int cz0 = (int)MathF.Floor((oz - maxDistM) / CellSizeM);
                int cz1 = (int)MathF.Floor((oz + maxDistM) / CellSizeM);

                for (int cz = cz0; cz <= cz1; cz++)
                {
                    for (int cx = cx0; cx <= cx1; cx++)
                    {
                        if (!_cells.TryGetValue((cx, cz), out var list))
                        {
                            continue;
                        }
                        for (int i = 0; i < list.Count; i++)
                        {
                            var seg = list[i];
                            if (seg.BuildingId == selfBuildingId)
                            {
                                continue;
                            }
                            if (seg.YTop < y0 - 0.5f || seg.YBot > y1 + 1.0f)
                            {
                                continue;
                            }
                            float ex = seg.Bx - seg.Ax;
                            float ez = seg.Bz - seg.Az;
                            float eLenSq = ex * ex + ez * ez;
                            float t = eLenSq > 1e-6f
                                ? Math.Clamp(((ox - seg.Ax) * ex + (oz - seg.Az) * ez) / eLenSq, 0f, 1f)
                                : 0f;
                            float qx = seg.Ax + ex * t;
                            float qz = seg.Az + ez * t;
                            float dx = qx - ox;
                            float dz = qz - oz;
                            float distSq = dx * dx + dz * dz;
                            if (distSq > maxDistSq || distSq < 0.04f)
                            {
                                continue;
                            }
                            float fwd = dx * nx + dz * nz;
                            if (fwd <= 0.25f)
                            {
                                continue;
                            }
                            float dist = MathF.Sqrt(distSq);
                            if (fwd / dist >= 0.55f)
                            {
                                return true;
                            }
                        }
                    }
                }
                return false;
            }
        }

        private static readonly string[] ExcludedNamedLandmarkTokens =
        {
            "Valère",
            "Tourbillon",
            "Cathédrale",
            "Cathedrale",
            "Église",
            "Eglise",
            "Stade",
            "Patinoire",
            "Floodlight",
            "Catenary",
            "Gare",
            "Perron",
            "Mur en pierres",
            "Mauer",
            "Tour",
            "Guérite",
        };

        public static bool IsNamedBespokeNonResidentialLandmark(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }
            if (name.StartsWith("hero:", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (name.Contains("Pont", StringComparison.OrdinalIgnoreCase) &&
                !name.Contains("Grand-Pont", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            for (int i = 0; i < ExcludedNamedLandmarkTokens.Length; i++)
            {
                if (name.Contains(ExcludedNamedLandmarkTokens[i], StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        public static bool IsBuildingKitEligible(in CgaBuildingMeta bm, out SionKitId kitId)
        {
            if (!SionKitCatalog.TryMapMicroZoneToKit(bm.MicroZone, out kitId))
            {
                return false;
            }
            if (bm.ArchStyle == CgaArchStyle.Fortress ||
                SionCityCatalog.ShouldDeferPlinthToWalls(in bm))
            {
                return false;
            }
            if (!string.IsNullOrWhiteSpace(bm.Name))
            {
                if (bm.MicroZone != CgaMicroZone.OldTown && bm.MicroZone != CgaMicroZone.Civic)
                {
                    return false;
                }
                if (IsNamedBespokeNonResidentialLandmark(bm.Name))
                {
                    return false;
                }
            }
            return true;
        }

        public static bool IsZoneKitCovered(SionCityCatalog catalog, in CgaBuildingMeta bm, int zoneIndex)
        {
            if (!IsBuildingKitEligible(in bm, out _))
            {
                return false;
            }
            var zones = catalog.GetZonesForBuilding(bm.BuildingId);
            if ((uint)zoneIndex >= (uint)zones.Length || !IsKitEligibleWallZone(in zones[zoneIndex]))
            {
                return false;
            }
            if (!catalog.TryGetConstructiveZoneData(bm.BuildingId, zoneIndex, out var zData) || zData.Segments.Length == 0)
            {
                return false;
            }
            for (int si = 0; si < zData.Segments.Length; si++)
            {
                ref readonly var seg = ref zData.Segments[si];
                if (seg.UMax - seg.UMin >= MinKitSegmentSpanUM &&
                    seg.YTop - seg.YBot >= MinKitSegmentSpanYM)
                {
                    return true;
                }
            }
            return false;
        }

        public static ulong GetKitCoveredZoneMask(SionCityCatalog catalog, ushort buildingId)
        {
            if (buildingId >= catalog.Buildings.Count)
            {
                return 0UL;
            }
            var bm = catalog.Buildings[buildingId];
            if (!IsBuildingKitEligible(in bm, out _))
            {
                return 0UL;
            }
            var zones = catalog.GetZonesForBuilding(buildingId);
            int count = Math.Min((int)bm.ZoneCount, zones.Length);
            ulong mask = 0UL;
            for (int z = 0; z < count; z++)
            {
                if (IsZoneKitCovered(catalog, in bm, z))
                {
                    mask |= 1UL << z;
                }
            }
            return mask;
        }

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

            // Mask out kit-covered WallBay zones in-place (degenerate 0,0,0 triangles) while preserving
            // exact BldgIdxOffsets / RenderIndexCount layout for WorldCityRenderer index-region updates.
            MaskKitCoveredZonesInPlace(catalog, tile, unpacked, baseIndices);

            return new StagedRcgaTile(
                tx, tz,
                positions, normals, uvs, colors,
                baseIndices,
                tile.Buildings.Length);
        }

        public static void MaskKitCoveredZonesInPlace(
            SionCityCatalog catalog,
            RcgaTileGeometry tile,
            UnpackedRcgaRenderTile unpacked,
            int[] baseIndices)
        {
            for (int bi = 0; bi < tile.Buildings.Length; bi++)
            {
                ref readonly var bh = ref tile.Buildings[bi];
                ulong kitMask = GetKitCoveredZoneMask(catalog, bh.BuildingId);
                if (kitMask == 0UL)
                {
                    continue;
                }
                int cursor = unpacked.BldgIdxOffsets[bi];
                for (int z = 0; z < bh.ZoneCount; z++)
                {
                    int iCnt = tile.Slices[bh.FirstZoneSliceIndex + z].RenderIndexCount;
                    if (iCnt > 0 && (kitMask & (1UL << z)) != 0UL)
                    {
                        Array.Clear(baseIndices, cursor, iCnt);
                    }
                    cursor += iCnt;
                }
            }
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
        /// Builds per-tile Brokkr modular kit <see cref="StagedKitInstance"/> arrays for tile
        /// <c>(tx, tz)</c> from <c>buildings_cga.bin</c> constructive wall segments and corner quoins.
        /// Background worker callers MUST pass <paramref name="destruction"/> = <see langword="null"/>
        /// and <paramref name="terrain"/> = <see langword="null"/> (or use the immutable
        /// <see cref="SionTileKitSnapshot"/> overload).
        /// </summary>
        public static StagedKitTile BuildKitTile(
            SionCityCatalog catalog,
            int tx,
            int tz,
            SionCityDestructionState? destruction,
            TerrainField? terrain,
            int renderVer = 0) =>
            BuildKitTileCore(catalog, tx, tz, destruction, snapshot: null, terrain, renderVer);

        /// <summary>
        /// Thread-safe background worker overload building per-tile Brokkr kit instances
        /// from an immutable <see cref="SionTileKitSnapshot"/>.
        /// </summary>
        public static StagedKitTile BuildKitTile(
            SionCityCatalog catalog,
            SionTileKitSnapshot snapshot,
            TerrainField? terrain,
            int renderVer = 0)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            return BuildKitTileCore(catalog, snapshot.Tx, snapshot.Tz, destruction: null, snapshot, terrain, renderVer);
        }

        private static StagedKitTile BuildKitTileCore(
            SionCityCatalog catalog,
            int tx,
            int tz,
            SionCityDestructionState? destruction,
            SionTileKitSnapshot? snapshot,
            TerrainField? terrain,
            int renderVer)
        {
            ArgumentNullException.ThrowIfNull(catalog);
            if (!catalog.TryGetTileGeometry(tx, tz, out var tile) || tile is null || tile.Buildings.Length == 0)
            {
                return new StagedKitTile(tx, tz, renderVer, StagedKitTile.CreateEmptySlots(), 0);
            }

            var slotLists = new List<StagedKitInstance>?[SionKitCatalog.TotalSlotCount];
            Dictionary<string, List<StagedKitInstance>>? optionalSlotLists = null;
            NearbyWallIndex? wallIndex = null;
            int totalCount = 0;

            void EmitInstance(SionKitId kit, SionKitPieceRole role, in StagedKitInstance inst)
            {
                int slot = SionKitCatalog.SlotIndex(kit, role);
                var list = slotLists[slot];
                if (list is null)
                {
                    list = new List<StagedKitInstance>(64);
                    slotLists[slot] = list;
                }
                list.Add(inst);
                totalCount++;
            }

            void EmitOptionalInstance(string variantKey, in StagedKitInstance inst)
            {
                optionalSlotLists ??= new Dictionary<string, List<StagedKitInstance>>(2, StringComparer.Ordinal);
                if (!optionalSlotLists.TryGetValue(variantKey, out var list))
                {
                    list = new List<StagedKitInstance>(32);
                    optionalSlotLists[variantKey] = list;
                }
                list.Add(inst);
                totalCount++;
            }

            for (int bi = 0; bi < tile.Buildings.Length; bi++)
            {
                ref readonly var bh = ref tile.Buildings[bi];
                ushort buildingId = bh.BuildingId;
                var bm = catalog.Buildings[buildingId];

                if (!IsBuildingKitEligible(in bm, out var kitId))
                {
                    continue;
                }

                var zones = catalog.GetZonesForBuilding(buildingId);
                int zoneCount = Math.Min((int)bh.ZoneCount, zones.Length);
                if (zoneCount == 0)
                {
                    continue;
                }

                // Identify lowest exterior WallBay (across ALL exterior walls, including bespoke arcades)
                // and highest kit-eligible exterior wall zone so ground-floor bays get GroundShop without
                // floating above ZONE_PLINTH or pushing GroundShop awnings onto upper floors above arcades.
                float minExteriorWallY = float.PositiveInfinity;
                float maxExteriorWallY = float.NegativeInfinity;
                ulong eligibleZoneMask = 0UL;
                for (int zi = 0; zi < zoneCount; zi++)
                {
                    ref readonly var zc = ref zones[zi];
                    if (zc.Kind == CgaZoneKind.WallBay &&
                        zc.IsExterior &&
                        !zc.IsOverpassDeck &&
                        !zc.IsElevatedSpan &&
                        zc.BoundsMin.Y < minExteriorWallY)
                    {
                        minExteriorWallY = zc.BoundsMin.Y;
                    }
                    if (!IsKitEligibleWallZone(in zc))
                    {
                        continue;
                    }
                    eligibleZoneMask |= 1UL << zi;
                    if (zc.BoundsMax.Y > maxExteriorWallY) maxExteriorWallY = zc.BoundsMax.Y;
                }
                if (eligibleZoneMask == 0UL || !float.IsFinite(minExteriorWallY))
                {
                    continue;
                }

                ulong collapsedMask = snapshot is not null
                    ? snapshot.GetCollapsedMaskForTileSlot(bi, buildingId)
                    : (destruction is not null ? destruction.GetCollapsedMask(buildingId) : 0UL);
                bool bldgHasDecomp = snapshot is not null
                    ? snapshot.HasBuildingDecomposedCellsForTileSlot(bi, buildingId)
                    : (destruction is not null && destruction.HasBuildingDecomposedCells(buildingId));

                var topo = catalog.GetConstructiveTopology(buildingId);
                bool buildingHasAnyGroundEntryFlag = false;
                var segRefs = topo.SegRefs;
                for (int i = 0; i < segRefs.Length; i++)
                {
                    if ((segRefs[i].Flags & ConstructiveStructuralFlags.GroundEntry) != 0 ||
                        (catalog.ConstructiveProfiles[segRefs[i].ProfileIdx].StructuralFlags & ConstructiveStructuralFlags.GroundEntry) != 0)
                    {
                        buildingHasAnyGroundEntryFlag = true;
                        break;
                    }
                }
                float slotA = Math.Clamp((int)bh.LocalSlot, 0, 63) / 255f;
                var facadeStyle = SionKitCatalog.GetFacadeStyle(kitId);
                float bayW = SionKitCatalog.GetBayWidthM(kitId);
                float storyH = SionKitCatalog.GetStoryHeightM(kitId);

                ResolveBuildingShutterAndAwning(kitId, bm.MicroZone, buildingId, out byte bldgShutterPal, out int bldgAwningChoice);
                float shutterAwningB = SionKitCatalog.PackShutterAwningChannel(bldgShutterPal, bldgAwningChoice);
                bool isCivic = bm.MicroZone == CgaMicroZone.Civic;

                byte firstResolvedWallPal = SionKitCatalog.GetDefaultWallPalette(kitId);
                bool hasFirstWallPal = false;

                for (int z = 0; z < zoneCount; z++)
                {
                    if ((eligibleZoneMask & (1UL << z)) == 0UL || (collapsedMask & (1UL << z)) != 0UL)
                    {
                        continue;
                    }
                    if (!catalog.TryGetConstructiveZoneData(buildingId, z, out var zData) || zData.Segments.Length == 0)
                    {
                        continue;
                    }

                    byte zoneWallPal = ResolveKitWallPalette(catalog, buildingId, (byte)z, kitId);
                    if (!hasFirstWallPal)
                    {
                        firstResolvedWallPal = zoneWallPal;
                        hasFirstWallPal = true;
                    }

                    float zoneR = Math.Clamp(z, 0, 63) / 255f;
                    // On kit instances v_has_win is always 0, so bit 5 carries isCivic cleanly with zero schema change.
                    float wallPalG = ConstructiveKitCatalog.PackPaletteColorG(zoneWallPal, hasWindows: isCivic, facadeStyle);
                    var customData = new Vector4(zoneR, wallPalG, shutterAwningB, slotA);

                    bool zoneDecomp = bldgHasDecomp && (snapshot is not null
                        ? snapshot.HasZoneDecomposedCells(buildingId, (byte)z)
                        : destruction!.HasZoneDecomposedCells(buildingId, (byte)z));

                    for (int si = 0; si < zData.Segments.Length; si++)
                    {
                        ref readonly var seg = ref zData.Segments[si];
                        float spanU = seg.UMax - seg.UMin;
                        if (spanU < MinKitSegmentSpanUM)
                        {
                            continue;
                        }

                        // Ground kit bays directly at seg.YBot (matching cga_builder omit_render & ZONE_PLINTH top)
                        // so ground-floor walls never drop segments or float above the street/plaza plinth.
                        float baseY = seg.YBot;
                        float spanY = seg.YTop - baseY;
                        if (spanY < MinKitSegmentSpanYM)
                        {
                            continue;
                        }

                        var prof = catalog.ConstructiveProfiles[zData.ProfileIndices[si]];
                        bool hasWinOvr = topo.TryGetWinOverride((byte)z, (byte)si, out _);
                        bool isSolidFlank = !hasWinOvr && prof.ProcWinCols == 0 && kitId != SionKitId.RonquozIndustrial;

                        bool segDecomp = zoneDecomp && (snapshot is not null
                            ? snapshot.HasSegmentDecomposedCells(buildingId, (byte)z, (byte)si)
                            : destruction!.HasSegmentDecomposedCells(buildingId, (byte)z, (byte)si));
                        SegmentCellGrid grid = segDecomp
                            ? SegmentCellGrid.ForSegment(in seg, in prof, hasWinOvr, catalog.GetSegmentVisYBot(in seg, terrain), allowProceduralWindows: kitId != SionKitId.RonquozIndustrial)
                            : default;

                        int nCols = Math.Max(1, (int)MathF.Round(spanU / bayW));
                        float colW = spanU / nCols;
                        float scaleX = colW / bayW;

                        int nStories = kitId == SionKitId.RonquozIndustrial
                            ? Math.Max(1, (int)MathF.Round(spanY / storyH))
                            : SegmentCellGrid.ComputeProceduralStoryCount(spanY);
                        float effStoryH = spanY / nStories;
                        float scaleY = effStoryH / storyH;

                        // WallBaySegment defines T_U x UnitY = N_Out (right-handed), so yaw = Atan2(N_Out.X, N_Out.Z)
                        // aligns kit +X -> T_U, +Y -> Up, +Z -> N_Out cleanly with zero mirroring.
                        float yawRad = MathF.Atan2(seg.N_Out.X, seg.N_Out.Z);

                        // CRITICAL ground-story rule: segments tagged GroundEntry (or lowest exterior wall zone when legacy
                        // unflagged) get GroundShop on story == 0 so stepped hillside facades mount doors on every street step.
                        bool isGroundEntrySeg = (prof.StructuralFlags & ConstructiveStructuralFlags.GroundEntry) != 0 ||
                            (!buildingHasAnyGroundEntryFlag && seg.YBot <= minExteriorWallY + 0.5f);

                        for (int story = 0; story < nStories; story++)
                        {
                            float y0 = baseY + story * effStoryH;
                            float y1 = y0 + effStoryH;
                            bool isGroundStory = story == 0 && isGroundEntrySeg;

                            for (int col = 0; col < nCols; col++)
                            {
                                float u0 = seg.UMin + col * colW;
                                float u1 = u0 + colW;

                                if (segDecomp && !IsKitBayIntact(
                                    in seg, in grid, zData, si, buildingId, (byte)z,
                                    u0, u1, y0, y1, destruction, snapshot))
                                {
                                    continue;
                                }

                                // Detect narrow opposing alleys (< 4.5 m clear width) once per ground bay on OldTownHeritage
                                // so canopies never poke across pedestrian alleys (e.g. Rue des Châteaux) and blind
                                // narrow back-alley sides get varied solid masonry walls instead of endless shopfronts.
                                bool isNarrowAlley = false;
                                string? noAwningKey = isGroundStory
                                    ? SionKitCatalog.GetOptionalGroundNoAwningKey(kitId)
                                    : null;
                                Vector3 pos = seg.LocalToWorld(0.5f * (u0 + u1), y0, 0f);
                                if (noAwningKey is not null)
                                {
                                    wallIndex ??= NearbyWallIndex.BuildForTile(catalog, tx, tz);
                                    isNarrowAlley = wallIndex.HasOpposingWallWithin(buildingId, pos, seg.N_Out, y0, y1, NarrowAlleyNoAwningClearWidthM);
                                }

                                SionKitPieceRole role = ChooseBayRole(
                                    kitId, bm.MicroZone, buildingId, z, si, story, col,
                                    isGroundStory, isSolidFlank, isNarrowAlley, nCols, nStories, spanU);

                                var inst = new StagedKitInstance(
                                    pos,
                                    yawRad,
                                    new Vector3(scaleX, scaleY, 1f),
                                    customData);

                                if (role == SionKitPieceRole.GroundShop && noAwningKey is not null && isNarrowAlley)
                                {
                                    EmitOptionalInstance(noAwningKey, in inst);
                                    continue;
                                }

                                EmitInstance(kitId, role, in inst);
                            }
                        }

                        // Cornice / Eave along top story eaves
                        if (seg.YTop >= maxExteriorWallY - 0.6f)
                        {
                            float corniceY = seg.YTop - 0.10f;
                            for (int col = 0; col < nCols; col++)
                            {
                                float u0 = seg.UMin + col * colW;
                                float u1 = u0 + colW;
                                if (segDecomp && !IsKitStructuralSpanIntact(
                                    in seg, in grid, zData, si, buildingId, (byte)z,
                                    u0, u1, seg.YTop - effStoryH, seg.YTop, destruction, snapshot))
                                {
                                    continue;
                                }

                                Vector3 pos = seg.LocalToWorld(0.5f * (u0 + u1), corniceY, 0f);
                                EmitInstance(kitId, SionKitPieceRole.CorniceEave, new StagedKitInstance(
                                    pos,
                                    yawRad,
                                    new Vector3(scaleX, 1f, 1f),
                                    customData));
                            }
                        }
                    }
                }

                // Corner pilasters at exterior corner vertices (CornerQuoinNode)
                var quoins = topo.CornerQuoins;
                if (quoins.Length > 0)
                {
                    float defaultWallG = ConstructiveKitCatalog.PackPaletteColorG(firstResolvedWallPal, hasWindows: isCivic, facadeStyle);
                    for (int qi = 0; qi < quoins.Length; qi++)
                    {
                        ref readonly var qn = ref quoins[qi];
                        bool aValid = qn.ZoneA < zoneCount && (eligibleZoneMask & (1UL << qn.ZoneA)) != 0UL && (collapsedMask & (1UL << qn.ZoneA)) == 0UL;
                        bool bValid = qn.ZoneB < zoneCount && (eligibleZoneMask & (1UL << qn.ZoneB)) != 0UL && (collapsedMask & (1UL << qn.ZoneB)) == 0UL;
                        if (!aValid && !bValid)
                        {
                            continue;
                        }

                        float qSpanY = qn.YTop - qn.YBot;
                        if (qSpanY < MinKitSegmentSpanYM)
                        {
                            continue;
                        }

                        Vector3 bisector = qn.WingAOut + qn.WingBOut;
                        float bisLenSq = bisector.X * bisector.X + bisector.Z * bisector.Z;
                        float qYaw = bisLenSq > 1e-6f
                            ? MathF.Atan2(bisector.X, bisector.Z)
                            : MathF.Atan2(qn.WingAOut.X, qn.WingAOut.Z);

                        byte refZone = aValid ? qn.ZoneA : qn.ZoneB;
                        var qCustom = new Vector4(Math.Clamp((int)refZone, 0, 63) / 255f, defaultWallG, shutterAwningB, slotA);

                        int qStories = kitId == SionKitId.RonquozIndustrial
                            ? Math.Max(1, (int)MathF.Round(qSpanY / storyH))
                            : SegmentCellGrid.ComputeProceduralStoryCount(qSpanY);
                        float qEffStoryH = qSpanY / qStories;
                        float qScaleY = qEffStoryH / storyH;

                        for (int s = 0; s < qStories; s++)
                        {
                            float qy0 = qn.YBot + s * qEffStoryH;
                            float qy1 = qy0 + qEffStoryH;
                            if (bldgHasDecomp && IsQuoinDecomposed(buildingId, qn.QuoinIndex, qy0, qy1, destruction, snapshot))
                            {
                                continue;
                            }

                            var qPos = new Vector3(qn.CornerOuterXz.X, qy0, qn.CornerOuterXz.Z);
                            EmitInstance(kitId, SionKitPieceRole.CornerPilaster, new StagedKitInstance(
                                qPos,
                                qYaw,
                                new Vector3(1f, qScaleY, 1f),
                                qCustom));
                        }
                    }
                }
            }

            var finalSlots = new StagedKitInstance[SionKitCatalog.TotalSlotCount][];
            for (int i = 0; i < finalSlots.Length; i++)
            {
                finalSlots[i] = slotLists[i] is { Count: > 0 } list
                    ? list.ToArray()
                    : Array.Empty<StagedKitInstance>();
            }

            Dictionary<string, StagedKitInstance[]>? finalOptionalSlots = null;
            if (optionalSlotLists is { Count: > 0 })
            {
                finalOptionalSlots = new Dictionary<string, StagedKitInstance[]>(optionalSlotLists.Count, StringComparer.Ordinal);
                foreach (var kv in optionalSlotLists)
                {
                    if (kv.Value.Count > 0)
                    {
                        finalOptionalSlots[kv.Key] = kv.Value.ToArray();
                    }
                }
            }

            return new StagedKitTile(tx, tz, renderVer, finalSlots, totalCount, finalOptionalSlots);
        }

        private static bool IsKitEligibleWallZone(in CgaZoneMeta zm) =>
            zm.Kind == CgaZoneKind.WallBay &&
            zm.IsExterior &&
            !zm.HasWindowOpenings &&
            !zm.IsOverpassDeck &&
            !zm.IsElevatedSpan &&
            zm.MaterialClass != CgaMaterialClass.FortressStone;

        private static byte ResolveKitWallPalette(SionCityCatalog catalog, ushort buildingId, byte zoneIndex, SionKitId kitId)
        {
            if (catalog.TryResolveZoneWallPaletteId(buildingId, zoneIndex, out byte pal) &&
                pal != 11 && pal != 0 && pal != 15 && pal != 16 && pal != 17 && pal <= 28)
            {
                return pal;
            }
            return SionKitCatalog.GetDefaultWallPalette(kitId);
        }

        private static void ResolveBuildingShutterAndAwning(SionKitId kitId, CgaMicroZone microZone, ushort buildingId, out byte shutterPal, out int awningChoice)
        {
            uint h = HashU32(((uint)buildingId * 2654435761u) ^ ((uint)microZone * 0x85EBCA6Bu) ^ 0x9E3779B9u);
            // Bias Old Town awnings toward authentic burgundy/green/slate/walnut/ochre/cream canvas
            awningChoice = kitId == SionKitId.OldTownHeritage
                ? (int)(h % 8u)
                : (int)(h & 7u);
            shutterPal = kitId switch
            {
                SionKitId.OldTownHeritage => microZone == CgaMicroZone.Civic
                    ? (h % 4u) switch
                    {
                        0 => (byte)12, // forest green (formal civic)
                        1 => (byte)16, // Valais slate blue-grey
                        2 => (byte)13, // historic burgundy red
                        _ => (byte)24, // architectural charcoal
                    }
                    : (h % 5u) switch
                    {
                        0 => (byte)12, // Alpine forest green
                        1 => (byte)13, // Sion burgundy terracotta red
                        2 => (byte)16, // Rue du Grand-Pont slate blue-grey
                        3 => (byte)14, // warm dark walnut
                        _ => (byte)24, // architectural charcoal
                    },
                SionKitId.SwissCrepis => (h % 5u) switch
                {
                    0 => (byte)14, // warm dark walnut
                    1 => (byte)16, // slate blue-grey
                    2 => (byte)12, // Alpine sage/forest green
                    3 => (byte)13, // muted burgundy accent
                    _ => (byte)24, // architectural charcoal
                },
                SionKitId.VissigenConcrete => (h & 1u) == 0 ? (byte)24 : (byte)8,
                SionKitId.RonquozIndustrial => (h & 1u) == 0 ? (byte)20 : (byte)9,
                _ => (byte)14,
            };
        }

        private static SionKitPieceRole ChooseBayRole(
            SionKitId kitId,
            CgaMicroZone microZone,
            ushort buildingId,
            int zoneIndex,
            int segIndex,
            int story,
            int col,
            bool isGroundStory,
            bool isSolidFlank,
            bool isNarrowAlley,
            int nCols,
            int nStories,
            float spanU)
        {
            if (isSolidFlank)
            {
                return SionKitPieceRole.WallSolid;
            }

            // Per-building facade archetype hashed from (buildingId, microZone) so neighboring townhouses
            // read as genuinely distinct historic buildings instead of identical 18/40/36/6 dice rolls.
            uint bldgHash = HashU32(((uint)buildingId * 0x9E3779B9u) ^ ((uint)microZone * 0x85EBCA6Bu));
            uint bldgArch = bldgHash % 6u;
            uint winStyle = (bldgHash >> 4) & 1u; // coherent building-level window family preference
            uint segHash = HashU32(bldgHash ^ ((uint)zoneIndex * 19349663u) ^ ((uint)segIndex * 83492791u));

            uint h = HashU32(
                ((uint)buildingId * 73856093u) ^
                ((uint)zoneIndex * 19349663u) ^
                ((uint)segIndex * 83492791u) ^
                ((uint)story * 2654435761u) ^
                ((uint)col * 2246822519u));
            uint mod = h % 100u;

            if (isGroundStory)
            {
                if (kitId == SionKitId.OldTownHeritage)
                {
                    // On narrow back-alleys, alternate arched stone openings with solid masonry walls
                    // so alleys aren't carpeted edge-to-edge with identical storefronts.
                    if (isNarrowAlley && (col == 0 && nCols >= 3 || (h % 100u) < 32u))
                    {
                        return SionKitPieceRole.WallSolid;
                    }
                    // On very wide street/plaza facades (nCols >= 6), anchor corners with solid stone piers
                    // on ~40% of buildings to break up monotonous storefront strips.
                    if (nCols >= 6 && (col == 0 || col == nCols - 1) && (bldgHash % 5u) < 2u)
                    {
                        return SionKitPieceRole.WallSolid;
                    }
                }
                else if (kitId == SionKitId.SwissCrepis && nCols >= 5 && (col == 0 || col == nCols - 1) && (segHash % 3u) == 0u)
                {
                    return SionKitPieceRole.WallSolid;
                }
                return SionKitPieceRole.GroundShop;
            }

            if (kitId == SionKitId.RonquozIndustrial)
            {
                if (mod < 10u) return SionKitPieceRole.WallBalcony;
                if (mod < 55u) return SionKitPieceRole.WallWindowA;
                if (mod < 85u) return SionKitPieceRole.WallWindowB;
                return SionKitPieceRole.WallSolid;
            }

            bool isEdgeCol = (col == 0 || col == nCols - 1);
            bool canBalcony = nCols >= 2 && (!isEdgeCol || nCols == 2);
            SionKitPieceRole primaryWin = winStyle == 0u ? SionKitPieceRole.WallWindowA : SionKitPieceRole.WallWindowB;
            SionKitPieceRole altWin = winStyle == 0u ? SionKitPieceRole.WallWindowB : SionKitPieceRole.WallWindowA;

            // Civic buildings: formal symmetrical rhythm, solid corner piers on wide facades, piano-nobile balconies
            if (microZone == CgaMicroZone.Civic)
            {
                if (nCols >= 5 && isEdgeCol && (bldgHash & 1u) == 0u)
                {
                    return SionKitPieceRole.WallSolid;
                }
                bool isPianoNobile = (story == 1) || (nStories >= 4 && story == 2 && (bldgHash & 2u) != 0u);
                if (canBalcony && isPianoNobile && (nCols <= 4 || ((col % 2) == 1 && !isEdgeCol)))
                {
                    return SionKitPieceRole.WallBalcony;
                }
                return (story % 2 == 0) ? primaryWin : altWin;
            }

            // Differentiate Clavau hillside houses from Suburban apartment blocks on SwissCrepis
            if (microZone == CgaMicroZone.Clavau)
            {
                if (nCols >= 4 && isEdgeCol && (segHash % 3u) == 0u)
                {
                    return SionKitPieceRole.WallSolid;
                }
                if (canBalcony && story >= 1 && (bldgArch <= 1u ? (mod < 52u) : (mod < 14u)))
                {
                    return SionKitPieceRole.WallBalcony;
                }
                return mod < 74u ? primaryWin : (mod < 92u ? altWin : SionKitPieceRole.WallSolid);
            }

            // Per-building facade archetypes for OldTown, Suburban, Vissigen
            switch (bldgArch)
            {
                case 0u:
                    // Townhouse with coherent horizontal balcony rows on floors 1..3
                    if (canBalcony && story >= 1 && story <= 3 && (mod < 76u || !isEdgeCol))
                    {
                        return SionKitPieceRole.WallBalcony;
                    }
                    return (story == nStories - 1) ? altWin : primaryWin;

                case 1u:
                    // Classic shuttered Swiss facade: clean uniform windows, rare Juliet balconies
                    if (canBalcony && story == 1 && (col == nCols / 2))
                    {
                        return SionKitPieceRole.WallBalcony;
                    }
                    return (story % 2 == 1 && (bldgHash & 2u) != 0u) ? altWin : primaryWin;

                case 2u:
                    // Alternating bay rhythm (paired balconies/windows down each column)
                    if (canBalcony && (col & 1) == 1 && story >= 1 && (nCols >= 3))
                    {
                        return SionKitPieceRole.WallBalcony;
                    }
                    return (col & 1) == 0 ? primaryWin : altWin;

                case 3u:
                    // Framed mansion block with solid masonry corner bays on wide facades
                    if (nCols >= 4 && isEdgeCol && (segHash & 1u) == 0u)
                    {
                        return SionKitPieceRole.WallSolid;
                    }
                    if (canBalcony && story == 2 && mod < 45u)
                    {
                        return SionKitPieceRole.WallBalcony;
                    }
                    return (mod < 65u) ? primaryWin : altWin;

                case 4u:
                    // Floor-banded residential block: consistent A on lower stories, B on upper
                    if (canBalcony && story == (int)(1u + (bldgHash % 2u)) && mod < 62u)
                    {
                        return SionKitPieceRole.WallBalcony;
                    }
                    return (story <= 1) ? primaryWin : altWin;

                default:
                    // Minimalist / quiet Swiss side-return with more solid masonry & restrained balconies
                    if (!isGroundStory && spanU < 5.5f && (segHash % 4u) == 0u)
                    {
                        return SionKitPieceRole.WallSolid;
                    }
                    if (canBalcony && mod < 9u)
                    {
                        return SionKitPieceRole.WallBalcony;
                    }
                    if (mod < 62u) return primaryWin;
                    if (mod < 84u) return altWin;
                    return SionKitPieceRole.WallSolid;
            }
        }

        private static uint HashU32(uint x)
        {
            x ^= x >> 16;
            x *= 0x7FEB352Du;
            x ^= x >> 15;
            x *= 0x846CA68Bu;
            x ^= x >> 16;
            return x;
        }

        private static bool IsKitBayIntact(
            in WallBaySegment seg,
            in SegmentCellGrid grid,
            SionCityCatalog.FortressWallZoneData zData,
            int segIndex,
            ushort buildingId,
            byte zoneIndex,
            float u0,
            float u1,
            float y0,
            float y1,
            SionCityDestructionState? destruction,
            SionTileKitSnapshot? snapshot)
        {
            if (u0 < seg.UMin + ConstructiveKitCatalog.CornerQuoinSpanM &&
                (snapshot is not null
                    ? snapshot.HasAnyActiveQuoin(zData.QuoinIndicesMin[segIndex], buildingId, y0, y1)
                    : zData.HasAnyActiveQuoinMin(segIndex, destruction!, buildingId, y0, y1)))
            {
                return false;
            }
            if (u1 > seg.UMax - ConstructiveKitCatalog.CornerQuoinSpanM &&
                (snapshot is not null
                    ? snapshot.HasAnyActiveQuoin(zData.QuoinIndicesMax[segIndex], buildingId, y0, y1)
                    : zData.HasAnyActiveQuoinMax(segIndex, destruction!, buildingId, y0, y1)))
            {
                return false;
            }

            short cuMin = grid.UToCell(u0 + 0.02f);
            short cuMax = grid.UToCell(u1 - 0.02f);
            short cvMin = grid.YToCell(y0 + 0.02f);
            short cvMax = grid.YToCell(y1 - 0.02f);
            for (short cv = cvMin; cv <= cvMax; cv++)
            {
                for (short cu = cuMin; cu <= cuMax; cu++)
                {
                    bool cellDecomp = snapshot is not null
                        ? snapshot.IsCellDecomposed(buildingId, zoneIndex, (byte)segIndex, cu, cv)
                        : IsCellDecomposed(destruction!, buildingId, zoneIndex, (byte)segIndex, cu, cv);
                    if (cellDecomp)
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        private static bool IsKitStructuralSpanIntact(
            in WallBaySegment seg,
            in SegmentCellGrid grid,
            SionCityCatalog.FortressWallZoneData zData,
            int segIndex,
            ushort buildingId,
            byte zoneIndex,
            float u0,
            float u1,
            float y0,
            float y1,
            SionCityDestructionState? destruction,
            SionTileKitSnapshot? snapshot)
        {
            short cuMin = grid.UToCell(u0 + 0.02f);
            short cuMax = grid.UToCell(u1 - 0.02f);
            short cvMin = grid.YToCell(y0 + 0.02f);
            short cvMax = grid.YToCell(y1 - 0.02f);
            for (short cv = cvMin; cv <= cvMax; cv++)
            {
                for (short cu = cuMin; cu <= cuMax; cu++)
                {
                    bool breached = snapshot is not null
                        ? snapshot.IsCellStructurallyBreached(buildingId, zoneIndex, (byte)segIndex, cu, cv)
                        : ConstructiveGeometryKernel.IsCellStructurallyBreached(destruction!, buildingId, zoneIndex, (byte)segIndex, cu, cv);
                    if (breached)
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        private static bool IsQuoinDecomposed(
            ushort buildingId,
            ushort quoinIndex,
            float y0,
            float y1,
            SionCityDestructionState? destruction,
            SionTileKitSnapshot? snapshot)
        {
            if (snapshot is not null)
            {
                return snapshot.HasActiveQuoinColumn(buildingId, quoinIndex, y0, y1);
            }
            if (destruction is null)
            {
                return false;
            }
            short minQv = (short)MathF.Floor(y0 / ConstructiveGeometryKernel.CellHeightM);
            short maxQv = (short)MathF.Floor((y1 - 1e-4f) / ConstructiveGeometryKernel.CellHeightM);
            for (short qv = minQv; qv <= maxQv; qv++)
            {
                var qk = new WallCellKey(buildingId, 0, 0, (short)quoinIndex, qv, (byte)ConstructiveMemberKind.CornerQuoinColumn);
                if (destruction.TryGetWallCellState(in qk, out var st) && st is not null && st.MissingCount > 0)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsCellDecomposed(SionCityDestructionState destruction, ushort buildingId, byte zoneIndex, byte segIndex, short cu, short cv)
        {
            var wallKey = new WallCellKey(buildingId, zoneIndex, segIndex, cu, cv);
            if (destruction.TryGetWallCellState(in wallKey, out _))
            {
                return true;
            }
            var winKey = new WallCellKey(buildingId, zoneIndex, segIndex, cu, cv, (byte)ConstructiveMemberKind.FramedWindowUnit);
            return destruction.TryGetWallCellState(in winKey, out _);
        }
    }
}
