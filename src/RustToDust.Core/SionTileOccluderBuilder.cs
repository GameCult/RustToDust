using System;
using System.Collections.Generic;
using System.Numerics;

namespace RustToDust.Core
{
    public readonly record struct TileOccluderGeometry(
        Vector3[] Vertices,
        int[] Indices,
        int BuildingBoxCount)
    {
        public static readonly TileOccluderGeometry Empty = new(Array.Empty<Vector3>(), Array.Empty<int>(), 0);

        public int TriangleCount => Indices.Length / 3;
        public bool IsEmpty => Indices.Length == 0;
    }

    public readonly record struct ConservativeOccluderBox(
        Vector2 CenterXz,
        Vector2 UAxis,
        Vector2 VAxis,
        float HalfU,
        float HalfV,
        float MinY,
        float MaxY)
    {
        public float FullWidthM => HalfU * 2f;
        public float FullDepthM => HalfV * 2f;
        public float HeightM => MaxY - MinY;

        public Vector2 GetCornerXz(float signU, float signV) =>
            CenterXz + UAxis * (signU * HalfU) + VAxis * (signV * HalfV);
    }

    /// <summary>
    /// Immutable per-tile snapshot of intact building flags for worker-thread
    /// <see cref="SionTileOccluderBuilder.BuildTileOccluder(SionCityCatalog, int, int, SionTileOccluderSnapshot, IReadOnlySet{int}?)"/>
    /// staging without touching mutable <see cref="SionCityDestructionState"/>.
    /// </summary>
    public sealed class SionTileOccluderSnapshot
    {
        private readonly bool[] _intactByTileBuilding;

        private SionTileOccluderSnapshot(int tx, int tz, bool[] intactByTileBuilding)
        {
            Tx = tx;
            Tz = tz;
            _intactByTileBuilding = intactByTileBuilding;
        }

        public int Tx { get; }
        public int Tz { get; }
        public int BuildingCount => _intactByTileBuilding.Length;

        public bool IsIntact(int tileBuildingIndex) =>
            (uint)tileBuildingIndex < (uint)_intactByTileBuilding.Length &&
            _intactByTileBuilding[tileBuildingIndex];

        public static SionTileOccluderSnapshot Capture(
            SionCityCatalog catalog,
            int tx,
            int tz,
            SionCityDestructionState? destruction)
        {
            ArgumentNullException.ThrowIfNull(catalog);
            if ((uint)tx >= SionCityCatalog.TileGrid || (uint)tz >= SionCityCatalog.TileGrid)
            {
                return new SionTileOccluderSnapshot(tx, tz, Array.Empty<bool>());
            }

            IReadOnlyList<int> bldgIds = catalog.GetBuildingIdsForTile(tx, tz);
            if (bldgIds.Count == 0)
            {
                return new SionTileOccluderSnapshot(tx, tz, Array.Empty<bool>());
            }

            var intact = new bool[bldgIds.Count];
            for (int i = 0; i < bldgIds.Count; i++)
            {
                int rawBid = bldgIds[i];
                if ((uint)rawBid >= (uint)catalog.Buildings.Count)
                {
                    continue;
                }

                ushort bid = (ushort)rawBid;
                intact[i] = destruction is null ||
                    (!destruction.HasAnyDamage(bid) && destruction.GetCollapsedMask(bid) == 0UL);
            }

            return new SionTileOccluderSnapshot(tx, tz, intact);
        }
    }

    /// <summary>
    /// Builds conservative closed-box triangle soup (<c>Vector3[] vertices, int[] indices</c>)
    /// for Godot <c>ArrayOccluder3D</c> per 192m Sion city tile.
    /// Only completely intact, non-landmark, enclosed buildings >= 25 m^2 footprint and >= 5.0 m
    /// height emit a single oriented 12-triangle box derived from their solid <c>Plinth</c> or
    /// <c>FloorSlab</c> cap triangulation, strictly inscribed with >= 0.45 m horizontal edge
    /// clearance and clamped <= <c>min(localCapY) - 0.35 m</c> over a 5x5 interior sample grid
    /// (plus interior cap vertices) so sloped terraces, pitched roofs, open-air bleachers, and
    /// damaged/breached buildings never suffer false occlusion popping.
    /// </summary>
    public static class SionTileOccluderBuilder
    {
        public const float HorizontalInsetMeters = 0.45f;
        public const float VerticalInsetMeters = 0.35f;
        public const float MinFootprintAreaSqM = 25.0f;
        public const float MinHeightMeters = 5.0f;
        public const float MinBoxSpanMeters = 0.25f;
        public const float MaxVerticalWallGapMeters = 1.5f;

        private readonly record struct Tri3D(
            float X0, float Y0, float Z0,
            float X1, float Y1, float Z1,
            float X2, float Y2, float Z2);

        private readonly record struct Edge2D(
            float Ax,
            float Az,
            float Bx,
            float Bz,
            float Y0 = float.NegativeInfinity,
            float Y1 = float.PositiveInfinity);
        private readonly record struct EdgeUv(float Au, float Av, float Bu, float Bv);

        public static TileOccluderGeometry BuildTileOccluder(
            SionCityCatalog catalog,
            int tx,
            int tz,
            SionCityDestructionState? destruction = null,
            IReadOnlySet<int>? replacedLandmarkBids = null)
        {
            ArgumentNullException.ThrowIfNull(catalog);
            var snapshot = SionTileOccluderSnapshot.Capture(catalog, tx, tz, destruction);
            return BuildTileOccluder(catalog, tx, tz, snapshot, replacedLandmarkBids);
        }

        public static TileOccluderGeometry BuildTileOccluder(
            SionCityCatalog catalog,
            int tx,
            int tz,
            SionTileOccluderSnapshot snapshot,
            IReadOnlySet<int>? replacedLandmarkBids = null)
        {
            ArgumentNullException.ThrowIfNull(catalog);
            ArgumentNullException.ThrowIfNull(snapshot);
            if ((uint)tx >= SionCityCatalog.TileGrid || (uint)tz >= SionCityCatalog.TileGrid)
            {
                return TileOccluderGeometry.Empty;
            }

            IReadOnlyList<int> bldgIds = catalog.GetBuildingIdsForTile(tx, tz);
            if (bldgIds.Count == 0)
            {
                return TileOccluderGeometry.Empty;
            }

            if (!catalog.TryGetTileGeometry(tx, tz, out RcgaTileGeometry? tile) || tile is null)
            {
                return TileOccluderGeometry.Empty;
            }

            IReadOnlySet<int> replaced = replacedLandmarkBids ?? SionKitCatalog.GetReplacedLandmarkBids();
            var boxes = new List<ConservativeOccluderBox>(bldgIds.Count);

            for (int i = 0; i < bldgIds.Count; i++)
            {
                if (!snapshot.IsIntact(i))
                {
                    continue;
                }

                int rawBid = bldgIds[i];
                if ((uint)rawBid >= (uint)catalog.Buildings.Count)
                {
                    continue;
                }

                ushort bid = (ushort)rawBid;
                if (replaced.Contains(bid))
                {
                    continue;
                }

                CgaBuildingMeta b = catalog.Buildings[bid];
                if (TryComputeConservativeBuildingBox(catalog, tile, in b, out ConservativeOccluderBox box))
                {
                    boxes.Add(box);
                }
            }

            if (boxes.Count == 0)
            {
                return TileOccluderGeometry.Empty;
            }

            var vertices = new Vector3[boxes.Count * 8];
            var indices = new int[boxes.Count * 36];

            for (int i = 0; i < boxes.Count; i++)
            {
                EmitClosedOrientedBox(boxes[i], vertices, indices, i * 8, i * 36);
            }

            return new TileOccluderGeometry(vertices, indices, boxes.Count);
        }

        public static bool TryComputeConservativeBuildingBox(
            SionCityCatalog catalog,
            in CgaBuildingMeta b,
            out ConservativeOccluderBox box)
        {
            ArgumentNullException.ThrowIfNull(catalog);
            if (!catalog.TryGetTileGeometry(b.Tx, b.Tz, out RcgaTileGeometry? tile) || tile is null)
            {
                box = default;
                return false;
            }
            return TryComputeConservativeBuildingBox(catalog, tile, in b, out box);
        }

        /// <summary>
        /// Audits that a conservative occluder box's 5x5 horizontal sample grid is 100% covered
        /// by at least one solid <c>Plinth</c> or <c>FloorSlab</c> cap surface whose local cap
        /// height across all 25 points is >= <paramref name="box"/>.<see cref="ConservativeOccluderBox.MaxY"/>
        /// and whose horizontal edge clearance at all 4 corners meets <paramref name="minCornerClearanceM"/>.
        /// </summary>
        public static bool ValidateBoxAgainstSolidCaps(
            SionCityCatalog catalog,
            ushort buildingId,
            in ConservativeOccluderBox box,
            out float minCornerClearanceM,
            out float minLocalCapY)
        {
            ArgumentNullException.ThrowIfNull(catalog);
            minCornerClearanceM = 0f;
            minLocalCapY = float.NaN;
            if (buildingId >= catalog.Buildings.Count)
            {
                return false;
            }

            CgaBuildingMeta b = catalog.Buildings[buildingId];
            if (!catalog.TryGetTileGeometry(b.Tx, b.Tz, out RcgaTileGeometry? tile) || tile is null ||
                b.LocalSlot >= tile.Buildings.Length)
            {
                return false;
            }

            ReadOnlySpan<CgaZoneMeta> zones = catalog.GetZonesForBuilding(buildingId);
            ref readonly RcgaBuildingHeader bh = ref tile.Buildings[b.LocalSlot];
            var tris = new List<Tri3D>(16);

            for (int z = 0; z < bh.ZoneCount && z < zones.Length; z++)
            {
                ref readonly CgaZoneMeta zm = ref zones[z];
                if (zm.IsOverpassDeck || zm.IsElevatedSpan)
                {
                    continue;
                }
                if (zm.Kind != CgaZoneKind.Plinth && zm.Kind != CgaZoneKind.FloorSlab)
                {
                    continue;
                }
                tris.Clear();
                ExtractUpwardCapTriangles3D(tile, in bh, z, tris);
                if (tris.Count == 0)
                {
                    continue;
                }

                if (!SampleBoxGridAgainstCaps(in box, tris, out float capMinY))
                {
                    continue;
                }
                if (box.MaxY > capMinY - VerticalInsetMeters + 0.05f)
                {
                    continue;
                }

                List<Edge2D> edges = ExtractBoundaryEdges(tris);
                if (edges.Count < 3)
                {
                    continue;
                }

                float worstCornerDist = float.PositiveInfinity;
                for (int su = -1; su <= 1; su += 2)
                {
                    for (int sv = -1; sv <= 1; sv += 2)
                    {
                        Vector2 pt = box.GetCornerXz(su, sv);
                        float d = MathF.Sqrt(MinDistSqToEdges2D(edges, pt.X, pt.Y));
                        if (d < worstCornerDist)
                        {
                            worstCornerDist = d;
                        }
                    }
                }

                if (worstCornerDist > minCornerClearanceM)
                {
                    minCornerClearanceM = worstCornerDist;
                    minLocalCapY = capMinY;
                }
            }

            return float.IsFinite(minLocalCapY);
        }

        /// <summary>
        /// Audits that a conservative occluder box's 5x5 horizontal sample grid is 100% inside the
        /// building's closed exterior <c>WallBay</c> XZ perimeter with &gt;= <see cref="HorizontalInsetMeters"/>
        /// corner clearance and has zero vertical <c>WallBay</c> gaps &gt;= <see cref="MaxVerticalWallGapMeters"/>.
        /// </summary>
        public static bool ValidateBoxAgainstWallBayEnclosure(
            SionCityCatalog catalog,
            ushort buildingId,
            in ConservativeOccluderBox box,
            out float minWallCornerClearanceM,
            out float maxVerticalGapM)
        {
            ArgumentNullException.ThrowIfNull(catalog);
            minWallCornerClearanceM = 0f;
            maxVerticalGapM = float.PositiveInfinity;
            if (buildingId >= catalog.Buildings.Count)
            {
                return false;
            }

            ReadOnlySpan<CgaZoneMeta> zones = catalog.GetZonesForBuilding(buildingId);
            CgaBuildingMeta b = catalog.Buildings[buildingId];
            if (!catalog.TryGetTileGeometry(b.Tx, b.Tz, out RcgaTileGeometry? tile) || tile is null ||
                b.LocalSlot >= tile.Buildings.Length)
            {
                return false;
            }
            ref readonly RcgaBuildingHeader bh = ref tile.Buildings[b.LocalSlot];
            if (!TryExtractWallBayEnclosure(
                    catalog, tile, in bh, buildingId, zones,
                    out List<Edge2D> allWallSegs,
                    out List<Edge2D> outerWallSegs,
                    out List<(float Y0, float Y1)> wallIntervals,
                    out float minWallY,
                    out float maxWallY))
            {
                return false;
            }

            if (box.MaxY > maxWallY + 0.35f)
            {
                return false;
            }

            float enclosureMaxSegY = MathF.Max(box.MaxY + VerticalInsetMeters, minWallY) + 1.0f;
            for (int iv = 0; iv <= 4; iv++)
            {
                float sv = -1f + iv * 0.5f;
                for (int iu = 0; iu <= 4; iu++)
                {
                    float su = -1f + iu * 0.5f;
                    Vector2 pt = box.GetCornerXz(su, sv);
                    if (!IsPointEnclosedByWallSegments(allWallSegs, pt.X, pt.Y, enclosureMaxSegY))
                    {
                        return false;
                    }
                }
            }

            float worstCornerDist = HorizontalInsetMeters;
            if (outerWallSegs.Count > 0)
            {
                float cornerBest = float.PositiveInfinity;
                for (int su = -1; su <= 1; su += 2)
                {
                    for (int sv = -1; sv <= 1; sv += 2)
                    {
                        Vector2 pt = box.GetCornerXz(su, sv);
                        float dSq = MinDistSqToEdges2D(outerWallSegs, pt.X, pt.Y, enclosureMaxSegY);
                        if (float.IsFinite(dSq))
                        {
                            float d = MathF.Sqrt(dSq);
                            if (d < cornerBest)
                            {
                                cornerBest = d;
                            }
                        }
                    }
                }
                if (float.IsFinite(cornerBest))
                {
                    worstCornerDist = cornerBest;
                }
            }
            minWallCornerClearanceM = worstCornerDist;

            float checkStartY = MathF.Max(box.MinY, minWallY);
            maxVerticalGapM = ComputeMaxVerticalGap(wallIntervals, checkStartY, box.MaxY);
            return worstCornerDist >= HorizontalInsetMeters - 0.05f &&
                   maxVerticalGapM < MaxVerticalWallGapMeters;
        }

        private static bool IsExcludedStructure(in CgaBuildingMeta b)
        {
            if (b.ZoneCount == 0 ||
                SionCityCatalog.ShouldDeferPlinthToWalls(in b) ||
                b.Name.StartsWith("SBB Catenary", StringComparison.OrdinalIgnoreCase) ||
                b.Name.StartsWith("hero:", StringComparison.OrdinalIgnoreCase) ||
                b.Name.Contains("Stade", StringComparison.OrdinalIgnoreCase) ||
                b.Name.Contains("Stand", StringComparison.OrdinalIgnoreCase) ||
                b.Name.Contains("Canopy", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (b.Name.Contains("Pont", StringComparison.OrdinalIgnoreCase) &&
                !b.Name.Contains("Grand-Pont", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        private static bool TryComputeConservativeBuildingBox(
            SionCityCatalog catalog,
            RcgaTileGeometry tile,
            in CgaBuildingMeta b,
            out ConservativeOccluderBox box)
        {
            box = default;

            if (IsExcludedStructure(in b) || b.LocalSlot >= tile.Buildings.Length)
            {
                return false;
            }

            ReadOnlySpan<CgaZoneMeta> zones = catalog.GetZonesForBuilding(b.BuildingId);
            if (zones.Length == 0)
            {
                return false;
            }

            ref readonly RcgaBuildingHeader bh = ref tile.Buildings[b.LocalSlot];
            if (bh.ZoneCount == 0)
            {
                return false;
            }

            bool hasPlinth = false;
            bool hasFloorSlab = false;
            bool hasInteriorCore = false;
            int wallBayZoneCount = 0;
            float plinthMinY = float.PositiveInfinity;
            var plinthUnionTris = new List<Tri3D>(16);

            for (int z = 0; z < zones.Length && z < bh.ZoneCount; z++)
            {
                ref readonly CgaZoneMeta zm = ref zones[z];
                if (zm.IsOverpassDeck || zm.IsElevatedSpan)
                {
                    continue;
                }
                if (zm.Kind == CgaZoneKind.Plinth)
                {
                    hasPlinth = true;
                    plinthMinY = MathF.Min(plinthMinY, zm.BoundsMin.Y);
                    ExtractUpwardCapTriangles3D(tile, in bh, z, plinthUnionTris);
                }
                else if (zm.Kind == CgaZoneKind.FloorSlab)
                {
                    hasFloorSlab = true;
                }
                else if (zm.Kind == CgaZoneKind.InteriorCore)
                {
                    hasInteriorCore = true;
                }
                else if (zm.Kind == CgaZoneKind.WallBay)
                {
                    wallBayZoneCount++;
                }
            }

            // Open-air canopies/shelters with FloorSlab/InteriorCore and zero enclosing WallBays must emit 0 occluders.
            if (wallBayZoneCount == 0 && (hasFloorSlab || hasInteriorCore))
            {
                return false;
            }

            List<Edge2D>? allWallSegs = null;
            List<Edge2D>? outerWallSegs = null;
            List<(float Y0, float Y1)>? wallBayIntervals = null;
            float minWallBayY = float.PositiveInfinity;
            float maxWallBayY = float.NegativeInfinity;
            if (wallBayZoneCount > 0)
            {
                if (!TryExtractWallBayEnclosure(
                        catalog, tile, in bh, b.BuildingId, zones,
                        out allWallSegs,
                        out outerWallSegs,
                        out wallBayIntervals,
                        out minWallBayY,
                        out maxWallBayY))
                {
                    return false;
                }
            }

            bool hasBest = false;
            ConservativeOccluderBox bestBox = default;
            float bestVol = 0f;

            var zoneTris = new List<Tri3D>(16);

            // Evaluate each solid Plinth zone (clamped strictly to <= min(localCapY) - 0.35 m and inside WallBay XZ).
            for (int z = 0; z < zones.Length && z < bh.ZoneCount; z++)
            {
                ref readonly CgaZoneMeta zm = ref zones[z];
                if (zm.IsOverpassDeck || zm.IsElevatedSpan || zm.Kind != CgaZoneKind.Plinth)
                {
                    continue;
                }
                zoneTris.Clear();
                ExtractUpwardCapTriangles3D(tile, in bh, z, zoneTris);
                if (zoneTris.Count == 0)
                {
                    continue;
                }

                if (TryBuildBoxFromCapTriangles(
                    zoneTris,
                    zm.BoundsMin.Y,
                    supportBaseTris: null,
                    allWallSegs,
                    outerWallSegs,
                    minWallBayY,
                    out ConservativeOccluderBox candBox,
                    out float candVol) &&
                    IsVerticallyEnclosedByWallBays(
                        in candBox, isFromFloorSlab: false, plinthSupportTris: null,
                        wallBayZoneCount, wallBayIntervals, minWallBayY, maxWallBayY) &&
                    (!hasBest || candVol > bestVol))
                {
                    hasBest = true;
                    bestBox = candBox;
                    bestVol = candVol;
                }
            }

            // Evaluate each solid FloorSlab zone (clamped strictly to <= min(localSlabCapY) - 0.35 m and inside WallBay XZ).
            for (int z = 0; z < zones.Length && z < bh.ZoneCount; z++)
            {
                ref readonly CgaZoneMeta zm = ref zones[z];
                if (zm.IsOverpassDeck || zm.IsElevatedSpan || zm.Kind != CgaZoneKind.FloorSlab)
                {
                    continue;
                }
                zoneTris.Clear();
                ExtractUpwardCapTriangles3D(tile, in bh, z, zoneTris);
                if (zoneTris.Count == 0)
                {
                    continue;
                }

                float baseMinY = hasPlinth ? plinthMinY : zm.BoundsMin.Y;
                List<Tri3D>? supportTris = plinthUnionTris.Count > 0 ? plinthUnionTris : null;
                if (TryBuildBoxFromCapTriangles(
                    zoneTris,
                    baseMinY,
                    supportTris,
                    allWallSegs,
                    outerWallSegs,
                    minWallBayY,
                    out ConservativeOccluderBox candBox,
                    out float candVol) &&
                    IsVerticallyEnclosedByWallBays(
                        in candBox, isFromFloorSlab: true, supportTris,
                        wallBayZoneCount, wallBayIntervals, minWallBayY, maxWallBayY) &&
                    (!hasBest || candVol > bestVol))
                {
                    hasBest = true;
                    bestBox = candBox;
                    bestVol = candVol;
                }
            }

            if (!hasBest)
            {
                return false;
            }

            box = bestBox;
            return true;
        }

        private static bool TryBuildBoxFromCapTriangles(
            List<Tri3D> capTris,
            float baseMinY,
            List<Tri3D>? supportBaseTris,
            List<Edge2D>? wallEnclosureSegs,
            List<Edge2D>? outerWallSegs,
            float minWallY,
            out ConservativeOccluderBox box,
            out float volume)
        {
            box = default;
            volume = 0f;

            if (!float.IsFinite(baseMinY))
            {
                return false;
            }

            List<Edge2D> edges = ExtractBoundaryEdges(capTris);
            if (edges.Count < 3)
            {
                return false;
            }

            Vector2 uAxis = Vector2.UnitX;
            float bestEdgeLenSq = 0f;
            for (int i = 0; i < edges.Count; i++)
            {
                Edge2D e = edges[i];
                float dx = e.Bx - e.Ax;
                float dz = e.Bz - e.Az;
                float lenSq = dx * dx + dz * dz;
                if (lenSq > bestEdgeLenSq)
                {
                    bestEdgeLenSq = lenSq;
                    float inv = 1f / MathF.Sqrt(lenSq);
                    uAxis = new Vector2(dx * inv, dz * inv);
                }
            }
            if (bestEdgeLenSq < 1e-4f)
            {
                return false;
            }
            Vector2 vAxis = new(-uAxis.Y, uAxis.X);

            var edgesUv = new EdgeUv[edges.Count];
            float uPolyMin = float.PositiveInfinity;
            float uPolyMax = float.NegativeInfinity;
            float vPolyMin = float.PositiveInfinity;
            float vPolyMax = float.NegativeInfinity;
            for (int i = 0; i < edges.Count; i++)
            {
                Edge2D e = edges[i];
                float au = e.Ax * uAxis.X + e.Az * uAxis.Y;
                float av = e.Ax * vAxis.X + e.Az * vAxis.Y;
                float bu = e.Bx * uAxis.X + e.Bz * uAxis.Y;
                float bv = e.Bx * vAxis.X + e.Bz * vAxis.Y;
                edgesUv[i] = new EdgeUv(au, av, bu, bv);
                uPolyMin = MathF.Min(uPolyMin, MathF.Min(au, bu));
                uPolyMax = MathF.Max(uPolyMax, MathF.Max(au, bu));
                vPolyMin = MathF.Min(vPolyMin, MathF.Min(av, bv));
                vPolyMax = MathF.Max(vPolyMax, MathF.Max(av, bv));
            }

            float polySpanU = uPolyMax - uPolyMin;
            float polySpanV = vPolyMax - vPolyMin;
            if (polySpanU <= HorizontalInsetMeters * 2f || polySpanV <= HorizontalInsetMeters * 2f)
            {
                return false;
            }

            float padSq = HorizontalInsetMeters * HorizontalInsetMeters;
            float bestSeedDistSq = padSq;
            float seedU = 0f;
            float seedV = 0f;
            bool hasSeed = false;

            void TrySeed(float wx, float wz)
            {
                if (!TrySampleMinCapYAt(capTris, wx, wz, out float capY))
                {
                    return;
                }
                if (supportBaseTris is not null && !TrySampleMinCapYAt(supportBaseTris, wx, wz, out _))
                {
                    return;
                }
                float maxSegBaseY = float.IsFinite(minWallY) ? MathF.Max(capY, minWallY) + 1.0f : capY + 1.0f;
                if (wallEnclosureSegs is not null && !IsPointEnclosedByWallSegments(wallEnclosureSegs, wx, wz, maxSegBaseY))
                {
                    return;
                }
                float dSq = MinDistSqToEdges2D(edges, wx, wz);
                if (outerWallSegs is not null && outerWallSegs.Count > 0)
                {
                    float wallDSq = MinDistSqToEdges2D(outerWallSegs, wx, wz, maxSegBaseY);
                    if (float.IsFinite(wallDSq))
                    {
                        dSq = MathF.Min(dSq, wallDSq);
                    }
                }
                if (dSq > bestSeedDistSq)
                {
                    bestSeedDistSq = dSq;
                    seedU = wx * uAxis.X + wz * uAxis.Y;
                    seedV = wx * vAxis.X + wz * vAxis.Y;
                    hasSeed = true;
                }
            }

            for (int t = 0; t < capTris.Count; t++)
            {
                Tri3D tr = capTris[t];
                TrySeed((tr.X0 + tr.X1 + tr.X2) / 3f, (tr.Z0 + tr.Z1 + tr.Z2) / 3f);
            }

            const int gridSteps = 7;
            for (int iv = 1; iv <= gridSteps; iv++)
            {
                float tv = iv / (float)(gridSteps + 1);
                float candV = vPolyMin + polySpanV * tv;
                for (int iu = 1; iu <= gridSteps; iu++)
                {
                    float tu = iu / (float)(gridSteps + 1);
                    float candU = uPolyMin + polySpanU * tu;
                    float wx = uAxis.X * candU + vAxis.X * candV;
                    float wz = uAxis.Y * candU + vAxis.Y * candV;
                    TrySeed(wx, wz);
                }
            }

            if (!hasSeed)
            {
                return false;
            }

            List<Edge2D>? supportEdges = supportBaseTris is not null ? ExtractBoundaryEdges(supportBaseTris) : null;
            EdgeUv[]? supportEdgesUv = null;
            if (supportEdges is { Count: > 0 })
            {
                supportEdgesUv = new EdgeUv[supportEdges.Count];
                for (int i = 0; i < supportEdges.Count; i++)
                {
                    Edge2D e = supportEdges[i];
                    supportEdgesUv[i] = new EdgeUv(
                        e.Ax * uAxis.X + e.Az * uAxis.Y,
                        e.Ax * vAxis.X + e.Az * vAxis.Y,
                        e.Bx * uAxis.X + e.Bz * uAxis.Y,
                        e.Bx * vAxis.X + e.Bz * vAxis.Y);
                }
            }

            float capMinYBound = float.PositiveInfinity;
            for (int t = 0; t < capTris.Count; t++)
            {
                Tri3D tr = capTris[t];
                capMinYBound = MathF.Min(capMinYBound, MathF.Min(tr.Y0, MathF.Min(tr.Y1, tr.Y2)));
            }

            float outerSegCutoffY = float.IsFinite(minWallY) ? MathF.Max(capMinYBound, minWallY) + 1.0f : capMinYBound + 1.0f;
            EdgeUv[]? wallEdgesUv = null;
            if (outerWallSegs is { Count: > 0 })
            {
                var filteredOuter = new List<Edge2D>(outerWallSegs.Count);
                for (int i = 0; i < outerWallSegs.Count; i++)
                {
                    Edge2D e = outerWallSegs[i];
                    if (e.Y0 <= outerSegCutoffY)
                    {
                        filteredOuter.Add(e);
                    }
                }
                if (filteredOuter.Count > 0)
                {
                    wallEdgesUv = new EdgeUv[filteredOuter.Count];
                    for (int i = 0; i < filteredOuter.Count; i++)
                    {
                        Edge2D e = filteredOuter[i];
                        wallEdgesUv[i] = new EdgeUv(
                            e.Ax * uAxis.X + e.Az * uAxis.Y,
                            e.Ax * vAxis.X + e.Az * vAxis.Y,
                            e.Bx * uAxis.X + e.Bz * uAxis.Y,
                            e.Bx * vAxis.X + e.Bz * vAxis.Y);
                    }
                }
            }

            bool IsBoxValid(float u0, float u1, float v0, float v1)
            {
                if (!IsRectConservativeInside(edgesUv, u0, u1, v0, v1, padSq))
                {
                    return false;
                }
                if (supportEdgesUv is not null && !IsRectConservativeInside(supportEdgesUv, u0, u1, v0, v1, padSq))
                {
                    return false;
                }
                if (wallEdgesUv is not null && !IsRectConservativeInside(wallEdgesUv, u0, u1, v0, v1, padSq))
                {
                    return false;
                }
                return true;
            }

            float maxExpandU = MathF.Max(seedU - uPolyMin, uPolyMax - seedU);
            float maxExpandV = MathF.Max(seedV - vPolyMin, vPolyMax - seedV);
            float lo = 0f;
            float hi = 1.0f;
            for (int iter = 0; iter < 12; iter++)
            {
                float mid = 0.5f * (lo + hi);
                if (IsBoxValid(
                    seedU - maxExpandU * mid,
                    seedU + maxExpandU * mid,
                    seedV - maxExpandV * mid,
                    seedV + maxExpandV * mid))
                {
                    lo = mid;
                }
                else
                {
                    hi = mid;
                }
            }

            float uLo = seedU - maxExpandU * lo;
            float uHi = seedU + maxExpandU * lo;
            float vLo = seedV - maxExpandV * lo;
            float vHi = seedV + maxExpandV * lo;

            for (int pass = 0; pass < 2; pass++)
            {
                float a = uLo;
                float r = uPolyMin;
                for (int iter = 0; iter < 12; iter++)
                {
                    float m = 0.5f * (a + r);
                    if (IsBoxValid(m, uHi, vLo, vHi)) a = m;
                    else r = m;
                }
                uLo = a;

                a = uHi;
                r = uPolyMax;
                for (int iter = 0; iter < 12; iter++)
                {
                    float m = 0.5f * (a + r);
                    if (IsBoxValid(uLo, m, vLo, vHi)) a = m;
                    else r = m;
                }
                uHi = a;

                a = vLo;
                r = vPolyMin;
                for (int iter = 0; iter < 12; iter++)
                {
                    float m = 0.5f * (a + r);
                    if (IsBoxValid(uLo, uHi, m, vHi)) a = m;
                    else r = m;
                }
                vLo = a;

                a = vHi;
                r = vPolyMax;
                for (int iter = 0; iter < 12; iter++)
                {
                    float m = 0.5f * (a + r);
                    if (IsBoxValid(uLo, uHi, vLo, m)) a = m;
                    else r = m;
                }
                vHi = a;
            }

            float spanU = uHi - uLo;
            float spanV = vHi - vLo;
            if (spanU < MinBoxSpanMeters || spanV < MinBoxSpanMeters)
            {
                return false;
            }

            float estFootprintWidth = spanU + 2f * HorizontalInsetMeters;
            float estFootprintDepth = spanV + 2f * HorizontalInsetMeters;
            if (estFootprintWidth * estFootprintDepth < MinFootprintAreaSqM)
            {
                return false;
            }

            float cu = 0.5f * (uLo + uHi);
            float cv = 0.5f * (vLo + vHi);
            Vector2 centerXz = uAxis * cu + vAxis * cv;

            var candidate = new ConservativeOccluderBox(
                centerXz,
                uAxis,
                vAxis,
                spanU * 0.5f,
                spanV * 0.5f,
                0f,
                0f);

            // Sample 5x5 grid (and interior cap vertices) to guarantee 100% cap coverage
            // and clamp top strictly to <= min(localCapY) - VerticalInsetMeters.
            if (!SampleBoxGridAgainstCaps(in candidate, capTris, out float minLocalCapY))
            {
                return false;
            }
            if (supportBaseTris is not null && !SampleBoxGridAgainstCaps(in candidate, supportBaseTris, out _))
            {
                return false;
            }
            if (wallEnclosureSegs is not null)
            {
                float maxCheckSegY = float.IsFinite(minWallY) ? MathF.Max(minLocalCapY, minWallY) + 1.0f : minLocalCapY + 1.0f;
                for (int iv = 0; iv <= 4; iv++)
                {
                    float sv = -1f + iv * 0.5f;
                    for (int iu = 0; iu <= 4; iu++)
                    {
                        float su = -1f + iu * 0.5f;
                        Vector2 pt = candidate.GetCornerXz(su, sv);
                        if (!IsPointEnclosedByWallSegments(wallEnclosureSegs, pt.X, pt.Y, maxCheckSegY))
                        {
                            return false;
                        }
                    }
                }
            }

            float rawHeight = minLocalCapY - baseMinY;
            if (!float.IsFinite(rawHeight) || rawHeight < MinHeightMeters)
            {
                return false;
            }

            float minY = baseMinY + VerticalInsetMeters;
            float maxY = minLocalCapY - VerticalInsetMeters;
            if (maxY - minY < MinBoxSpanMeters)
            {
                return false;
            }

            box = candidate with { MinY = minY, MaxY = maxY };
            volume = spanU * spanV * (maxY - minY);
            return true;
        }

        private static bool SampleBoxGridAgainstCaps(
            in ConservativeOccluderBox box,
            List<Tri3D> capTris,
            out float minLocalCapY)
        {
            minLocalCapY = float.PositiveInfinity;
            for (int iv = 0; iv <= 4; iv++)
            {
                float sv = -1f + iv * 0.5f;
                for (int iu = 0; iu <= 4; iu++)
                {
                    float su = -1f + iu * 0.5f;
                    Vector2 pt = box.GetCornerXz(su, sv);
                    if (!TrySampleMinCapYAt(capTris, pt.X, pt.Y, out float capY))
                    {
                        return false;
                    }
                    if (capY < minLocalCapY)
                    {
                        minLocalCapY = capY;
                    }
                }
            }

            // Also include any cap vertex falling inside the box footprint so local terrace dips
            // between 5x5 grid points cannot be skipped.
            for (int i = 0; i < capTris.Count; i++)
            {
                Tri3D t = capTris[i];
                CheckInteriorVertex(in box, t.X0, t.Y0, t.Z0, ref minLocalCapY);
                CheckInteriorVertex(in box, t.X1, t.Y1, t.Z1, ref minLocalCapY);
                CheckInteriorVertex(in box, t.X2, t.Y2, t.Z2, ref minLocalCapY);
            }

            return float.IsFinite(minLocalCapY);
        }

        private static void CheckInteriorVertex(
            in ConservativeOccluderBox box,
            float vx,
            float vy,
            float vz,
            ref float minLocalCapY)
        {
            float dx = vx - box.CenterXz.X;
            float dz = vz - box.CenterXz.Y;
            float u = dx * box.UAxis.X + dz * box.UAxis.Y;
            float v = dx * box.VAxis.X + dz * box.VAxis.Y;
            if (MathF.Abs(u) <= box.HalfU && MathF.Abs(v) <= box.HalfV && vy < minLocalCapY)
            {
                minLocalCapY = vy;
            }
        }

        private static bool TryExtractWallBayEnclosure(
            SionCityCatalog catalog,
            RcgaTileGeometry tile,
            in RcgaBuildingHeader bh,
            ushort buildingId,
            ReadOnlySpan<CgaZoneMeta> zones,
            out List<Edge2D> allWallSegs,
            out List<Edge2D> outerWallSegs,
            out List<(float Y0, float Y1)> wallIntervals,
            out float minWallY,
            out float maxWallY)
        {
            allWallSegs = new List<Edge2D>(64);
            outerWallSegs = new List<Edge2D>(32);
            wallIntervals = new List<(float Y0, float Y1)>();
            minWallY = float.PositiveInfinity;
            maxWallY = float.NegativeInfinity;

            for (int z = 0; z < bh.ZoneCount && z < zones.Length; z++)
            {
                ref readonly var zm = ref zones[z];
                if (zm.Kind != CgaZoneKind.WallBay || zm.IsOverpassDeck || zm.IsElevatedSpan)
                {
                    continue;
                }

                ref readonly RcgaZoneSlice sl = ref tile.Slices[bh.FirstZoneSliceIndex + z];
                int vOff = sl.ColIndexCount > 0 ? sl.ColVertOffset : sl.RenderVertOffset;
                int iOff = sl.ColIndexCount > 0 ? sl.ColIndexOffset : sl.RenderIndexOffset;
                int iCnt = sl.ColIndexCount > 0 ? sl.ColIndexCount : sl.RenderIndexCount;

                for (int ii = 0; ii + 2 < iCnt; ii += 3)
                {
                    Vector3 p0 = tile.DecodePosition(in bh, in tile.Vertices[vOff + tile.Indices[iOff + ii]]);
                    Vector3 p1 = tile.DecodePosition(in bh, in tile.Vertices[vOff + tile.Indices[iOff + ii + 1]]);
                    Vector3 p2 = tile.DecodePosition(in bh, in tile.Vertices[vOff + tile.Indices[iOff + ii + 2]]);

                    Vector3 cross = Vector3.Cross(p1 - p0, p2 - p0);
                    float len = cross.Length();
                    if (len < 1e-4f)
                    {
                        continue;
                    }
                    Vector3 n = cross / len;
                    if (MathF.Abs(n.Y) > 0.7f)
                    {
                        continue;
                    }

                    float y0 = MathF.Min(p0.Y, MathF.Min(p1.Y, p2.Y));
                    float y1 = MathF.Max(p0.Y, MathF.Max(p1.Y, p2.Y));
                    if (y1 - y0 > 0.02f)
                    {
                        wallIntervals.Add((y0, y1));
                        if (y0 < minWallY) minWallY = y0;
                        if (y1 > maxWallY) maxWallY = y1;
                    }

                    float nxzLen = MathF.Sqrt(n.X * n.X + n.Z * n.Z);
                    if (nxzLen < 1e-4f)
                    {
                        continue;
                    }
                    Vector2 n2 = new Vector2(n.X / nxzLen, n.Z / nxzLen);
                    Vector2 t2 = new Vector2(-n2.Y, n2.X);
                    float t0 = p0.X * t2.X + p0.Z * t2.Y;
                    float t1 = p1.X * t2.X + p1.Z * t2.Y;
                    float t2v = p2.X * t2.X + p2.Z * t2.Y;
                    float tMin = MathF.Min(t0, MathF.Min(t1, t2v));
                    float tMax = MathF.Max(t0, MathF.Max(t1, t2v));
                    if (tMax - tMin < 0.05f)
                    {
                        continue;
                    }

                    float d = ((p0.X + p1.X + p2.X) * n2.X + (p0.Z + p1.Z + p2.Z) * n2.Y) / 3f;
                    Vector2 a = n2 * d + t2 * tMin;
                    Vector2 b = n2 * d + t2 * tMax;
                    allWallSegs.Add(new Edge2D(a.X, a.Y, b.X, b.Y, y0, y1));
                }
            }

            var topo = catalog.GetConstructiveTopology(buildingId);
            var segRefs = topo.SegRefs;
            for (int i = 0; i < segRefs.Length; i++)
            {
                ref readonly var sr = ref segRefs[i];
                if (sr.ZoneIndex >= zones.Length)
                {
                    continue;
                }
                ref readonly var zm = ref zones[sr.ZoneIndex];
                if (zm.Kind != CgaZoneKind.WallBay || zm.IsOverpassDeck || zm.IsElevatedSpan)
                {
                    continue;
                }

                float y0 = MathF.Min(sr.YBot, sr.YTop);
                float y1 = MathF.Max(sr.YBot, sr.YTop);
                if (y1 - y0 > 0.02f)
                {
                    wallIntervals.Add((y0, y1));
                    if (y0 < minWallY) minWallY = y0;
                    if (y1 > maxWallY) maxWallY = y1;
                }

                var prof = catalog.ConstructiveProfiles[sr.ProfileIdx];
                float dx = prof.OutBx - prof.OutAx;
                float dz = prof.OutBz - prof.OutAz;
                if (dx * dx + dz * dz < 1e-4f)
                {
                    continue;
                }
                var seg = new Edge2D(prof.OutAx, prof.OutAz, prof.OutBx, prof.OutBz, y0, y1);
                allWallSegs.Add(seg);
                if ((sr.Flags & ConstructiveStructuralFlags.IsExterior) != 0)
                {
                    outerWallSegs.Add(seg);
                }
            }

            return allWallSegs.Count >= 3 && wallIntervals.Count > 0 && float.IsFinite(minWallY);
        }

        private static bool IsVerticallyEnclosedByWallBays(
            in ConservativeOccluderBox box,
            bool isFromFloorSlab,
            List<Tri3D>? plinthSupportTris,
            int wallBayZoneCount,
            List<(float Y0, float Y1)>? wallIntervals,
            float minWallY,
            float maxWallY)
        {
            if (wallBayZoneCount == 0)
            {
                return !isFromFloorSlab;
            }
            if (wallIntervals is null || wallIntervals.Count == 0 || !float.IsFinite(minWallY))
            {
                return false;
            }
            if (box.MaxY > maxWallY + 0.35f)
            {
                return false;
            }

            if (isFromFloorSlab)
            {
                if (plinthSupportTris is { Count: > 0 } &&
                    SampleBoxGridAgainstCaps(in box, plinthSupportTris, out float plinthCapMinY))
                {
                    if (plinthCapMinY < minWallY - MaxVerticalWallGapMeters)
                    {
                        return false;
                    }
                }
                else if (box.MinY < minWallY - MaxVerticalWallGapMeters)
                {
                    return false;
                }
            }

            float checkStartY = MathF.Max(box.MinY, minWallY);
            if (box.MaxY <= checkStartY + 0.05f)
            {
                return true;
            }

            return ComputeMaxVerticalGap(wallIntervals, checkStartY, box.MaxY) < MaxVerticalWallGapMeters;
        }

        private static float ComputeMaxVerticalGap(
            List<(float Y0, float Y1)> intervals,
            float rangeMinY,
            float rangeMaxY)
        {
            if (rangeMaxY <= rangeMinY)
            {
                return 0f;
            }
            if (intervals.Count == 0)
            {
                return rangeMaxY - rangeMinY;
            }

            intervals.Sort(static (a, b) => a.Y0.CompareTo(b.Y0));
            float coveredUntil = rangeMinY;
            float maxGap = 0f;

            for (int i = 0; i < intervals.Count; i++)
            {
                (float y0, float y1) = intervals[i];
                if (y1 <= rangeMinY || y0 >= rangeMaxY)
                {
                    continue;
                }
                if (y0 > coveredUntil)
                {
                    float gap = y0 - coveredUntil;
                    if (gap > maxGap)
                    {
                        maxGap = gap;
                    }
                }
                if (y1 > coveredUntil)
                {
                    coveredUntil = MathF.Min(rangeMaxY, y1);
                }
            }

            if (rangeMaxY > coveredUntil)
            {
                float tailGap = rangeMaxY - coveredUntil;
                if (tailGap > maxGap)
                {
                    maxGap = tailGap;
                }
            }

            return maxGap;
        }

        private static bool IsPointEnclosedByWallSegments(
            IReadOnlyList<Edge2D> wallSegs,
            float x,
            float z,
            float maxSegBaseY)
        {
            const int RayCount = 32;
            const float AngleStep = (2f * MathF.PI) / RayCount;
            const float AngleOffset = 7f * MathF.PI / 180f;

            for (int r = 0; r < RayCount; r++)
            {
                float ang = AngleOffset + r * AngleStep;
                float dx = MathF.Cos(ang);
                float dz = MathF.Sin(ang);
                bool hit = false;

                for (int i = 0; i < wallSegs.Count; i++)
                {
                    Edge2D e = wallSegs[i];
                    if (e.Y0 > maxSegBaseY)
                    {
                        continue;
                    }
                    float abx = e.Bx - e.Ax;
                    float abz = e.Bz - e.Az;
                    float denom = dx * abz - dz * abx;
                    if (MathF.Abs(denom) < 1e-6f)
                    {
                        continue;
                    }
                    float acx = e.Ax - x;
                    float acz = e.Az - z;
                    float t = (acx * abz - acz * abx) / denom;
                    if (t <= 0f)
                    {
                        continue;
                    }
                    float u = (acx * dz - acz * dx) / denom;
                    if (u >= -1e-3f && u <= 1f + 1e-3f)
                    {
                        hit = true;
                        break;
                    }
                }

                if (!hit)
                {
                    return false;
                }
            }

            return true;
        }

        private static void ExtractUpwardCapTriangles3D(
            RcgaTileGeometry tile,
            in RcgaBuildingHeader bh,
            int zoneIndex,
            List<Tri3D> outTris)
        {
            ref readonly RcgaZoneSlice sl = ref tile.Slices[bh.FirstZoneSliceIndex + zoneIndex];
            int vOff = sl.ColIndexCount > 0 ? sl.ColVertOffset : sl.RenderVertOffset;
            int iOff = sl.ColIndexCount > 0 ? sl.ColIndexOffset : sl.RenderIndexOffset;
            int iCnt = sl.ColIndexCount > 0 ? sl.ColIndexCount : sl.RenderIndexCount;

            for (int ii = 0; ii + 2 < iCnt; ii += 3)
            {
                Vector3 p0 = tile.DecodePosition(in bh, in tile.Vertices[vOff + tile.Indices[iOff + ii]]);
                Vector3 p1 = tile.DecodePosition(in bh, in tile.Vertices[vOff + tile.Indices[iOff + ii + 1]]);
                Vector3 p2 = tile.DecodePosition(in bh, in tile.Vertices[vOff + tile.Indices[iOff + ii + 2]]);

                Vector3 cross = Vector3.Cross(p1 - p0, p2 - p0);
                float lenSq = cross.LengthSquared();
                if (lenSq > 1e-8f && cross.Y > 0.7f * MathF.Sqrt(lenSq))
                {
                    outTris.Add(new Tri3D(p0.X, p0.Y, p0.Z, p1.X, p1.Y, p1.Z, p2.X, p2.Y, p2.Z));
                }
            }
        }

        private static List<Edge2D> ExtractBoundaryEdges(List<Tri3D> tris)
        {
            static long PackVertKey(float x, float z)
            {
                int qx = (int)MathF.Round(x * 50f); // 2cm quantization
                int qz = (int)MathF.Round(z * 50f);
                return ((long)qx << 32) ^ (uint)qz;
            }

            var edgeCounts = new Dictionary<(long, long), (int Count, Edge2D Edge)>(tris.Count * 3);

            void AddEdge(float ax, float az, float bx, float bz)
            {
                long ka = PackVertKey(ax, az);
                long kb = PackVertKey(bx, bz);
                if (ka == kb)
                {
                    return;
                }
                (long, long) key = ka < kb ? (ka, kb) : (kb, ka);
                if (edgeCounts.TryGetValue(key, out var existing))
                {
                    edgeCounts[key] = (existing.Count + 1, existing.Edge);
                }
                else
                {
                    edgeCounts[key] = (1, new Edge2D(ax, az, bx, bz));
                }
            }

            for (int i = 0; i < tris.Count; i++)
            {
                Tri3D t = tris[i];
                AddEdge(t.X0, t.Z0, t.X1, t.Z1);
                AddEdge(t.X1, t.Z1, t.X2, t.Z2);
                AddEdge(t.X2, t.Z2, t.X0, t.Z0);
            }

            var result = new List<Edge2D>(edgeCounts.Count);
            foreach (var kv in edgeCounts)
            {
                if (kv.Value.Count == 1)
                {
                    result.Add(kv.Value.Edge);
                }
            }
            return result;
        }

        private static bool TrySampleMinCapYAt(List<Tri3D> tris, float px, float pz, out float minY)
        {
            bool hit = false;
            minY = float.PositiveInfinity;

            for (int i = 0; i < tris.Count; i++)
            {
                Tri3D t = tris[i];
                float d1 = (px - t.X1) * (t.Z0 - t.Z1) - (t.X0 - t.X1) * (pz - t.Z1);
                float d2 = (px - t.X2) * (t.Z1 - t.Z2) - (t.X1 - t.X2) * (pz - t.Z2);
                float d3 = (px - t.X0) * (t.Z2 - t.Z0) - (t.X2 - t.X0) * (pz - t.Z0);
                bool hasNeg = d1 < 0f || d2 < 0f || d3 < 0f;
                bool hasPos = d1 > 0f || d2 > 0f || d3 > 0f;
                if (hasNeg && hasPos)
                {
                    continue;
                }

                float denom = (t.Z1 - t.Z2) * (t.X0 - t.X2) + (t.X2 - t.X1) * (t.Z0 - t.Z2);
                float y;
                if (MathF.Abs(denom) > 1e-8f)
                {
                    float w0 = ((t.Z1 - t.Z2) * (px - t.X2) + (t.X2 - t.X1) * (pz - t.Z2)) / denom;
                    float w1 = ((t.Z2 - t.Z0) * (px - t.X2) + (t.X0 - t.X2) * (pz - t.Z2)) / denom;
                    float w2 = 1f - w0 - w1;
                    y = w0 * t.Y0 + w1 * t.Y1 + w2 * t.Y2;
                }
                else
                {
                    y = MathF.Min(t.Y0, MathF.Min(t.Y1, t.Y2));
                }

                if (y < minY)
                {
                    minY = y;
                }
                hit = true;
            }

            return hit;
        }

        private static float MinDistSqToEdges2D(
            List<Edge2D> edges,
            float px,
            float pz,
            float maxSegBaseY = float.PositiveInfinity)
        {
            float best = float.PositiveInfinity;
            for (int i = 0; i < edges.Count; i++)
            {
                Edge2D e = edges[i];
                if (e.Y0 > maxSegBaseY)
                {
                    continue;
                }
                float dSq = DistanceSqPointToSegment(px, pz, e.Ax, e.Az, e.Bx, e.Bz);
                if (dSq < best)
                {
                    best = dSq;
                }
            }
            return best;
        }

        private static bool IsRectConservativeInside(
            ReadOnlySpan<EdgeUv> edges,
            float u0,
            float u1,
            float v0,
            float v1,
            float minEdgeDistSq)
        {
            if (u0 > u1 || v0 > v1)
            {
                return false;
            }
            for (int i = 0; i < edges.Length; i++)
            {
                ref readonly EdgeUv e = ref edges[i];
                if (DistanceSqSegmentToRect(e.Au, e.Av, e.Bu, e.Bv, u0, u1, v0, v1) < minEdgeDistSq)
                {
                    return false;
                }
            }
            return true;
        }

        private static float DistanceSqSegmentToRect(
            float ax,
            float ay,
            float bx,
            float by,
            float minX,
            float maxX,
            float minY,
            float maxY)
        {
            if (SegmentIntersectsRect(ax, ay, bx, by, minX, maxX, minY, maxY))
            {
                return 0f;
            }

            float best = DistanceSqPointToRect(ax, ay, minX, maxX, minY, maxY);
            best = MathF.Min(best, DistanceSqPointToRect(bx, by, minX, maxX, minY, maxY));
            best = MathF.Min(best, DistanceSqPointToSegment(minX, minY, ax, ay, bx, by));
            best = MathF.Min(best, DistanceSqPointToSegment(maxX, minY, ax, ay, bx, by));
            best = MathF.Min(best, DistanceSqPointToSegment(minX, maxY, ax, ay, bx, by));
            best = MathF.Min(best, DistanceSqPointToSegment(maxX, maxY, ax, ay, bx, by));
            return best;
        }

        private static bool SegmentIntersectsRect(
            float ax,
            float ay,
            float bx,
            float by,
            float minX,
            float maxX,
            float minY,
            float maxY)
        {
            float dx = bx - ax;
            float dy = by - ay;
            float t0 = 0f;
            float t1 = 1f;

            if (!ClipInterval(-dx, ax - minX, ref t0, ref t1)) return false;
            if (!ClipInterval(dx, maxX - ax, ref t0, ref t1)) return false;
            if (!ClipInterval(-dy, ay - minY, ref t0, ref t1)) return false;
            if (!ClipInterval(dy, maxY - ay, ref t0, ref t1)) return false;
            return t0 <= t1;
        }

        private static bool ClipInterval(float p, float q, ref float t0, ref float t1)
        {
            if (MathF.Abs(p) < 1e-8f)
            {
                return q >= 0f;
            }
            float r = q / p;
            if (p < 0f)
            {
                if (r > t1) return false;
                if (r > t0) t0 = r;
            }
            else
            {
                if (r < t0) return false;
                if (r < t1) t1 = r;
            }
            return true;
        }

        private static float DistanceSqPointToRect(float px, float py, float minX, float maxX, float minY, float maxY)
        {
            float dx = px < minX ? minX - px : (px > maxX ? px - maxX : 0f);
            float dy = py < minY ? minY - py : (py > maxY ? py - maxY : 0f);
            return dx * dx + dy * dy;
        }

        private static float DistanceSqPointToSegment(float px, float py, float ax, float ay, float bx, float by)
        {
            float dx = bx - ax;
            float dy = by - ay;
            float lenSq = dx * dx + dy * dy;
            if (lenSq < 1e-8f)
            {
                float ex = px - ax;
                float ey = py - ay;
                return ex * ex + ey * ey;
            }
            float t = Math.Clamp(((px - ax) * dx + (py - ay) * dy) / lenSq, 0f, 1f);
            float rx = px - (ax + t * dx);
            float ry = py - (ay + t * dy);
            return rx * rx + ry * ry;
        }

        private static void EmitClosedOrientedBox(
            in ConservativeOccluderBox box,
            Vector3[] vertices,
            int[] indices,
            int vBase,
            int iBase)
        {
            Vector2 c00 = box.GetCornerXz(-1f, -1f);
            Vector2 c10 = box.GetCornerXz(+1f, -1f);
            Vector2 c11 = box.GetCornerXz(+1f, +1f);
            Vector2 c01 = box.GetCornerXz(-1f, +1f);

            float y0 = box.MinY;
            float y1 = box.MaxY;

            vertices[vBase + 0] = new Vector3(c00.X, y0, c00.Y);
            vertices[vBase + 1] = new Vector3(c10.X, y0, c10.Y);
            vertices[vBase + 2] = new Vector3(c10.X, y1, c10.Y);
            vertices[vBase + 3] = new Vector3(c00.X, y1, c00.Y);
            vertices[vBase + 4] = new Vector3(c01.X, y0, c01.Y);
            vertices[vBase + 5] = new Vector3(c11.X, y0, c11.Y);
            vertices[vBase + 6] = new Vector3(c11.X, y1, c11.Y);
            vertices[vBase + 7] = new Vector3(c01.X, y1, c01.Y);

            // Outward CW winding matching Godot's front-face convention.
            // +V face
            indices[iBase + 0] = vBase + 4;
            indices[iBase + 1] = vBase + 7;
            indices[iBase + 2] = vBase + 6;
            indices[iBase + 3] = vBase + 4;
            indices[iBase + 4] = vBase + 6;
            indices[iBase + 5] = vBase + 5;

            // -V face
            indices[iBase + 6] = vBase + 1;
            indices[iBase + 7] = vBase + 2;
            indices[iBase + 8] = vBase + 3;
            indices[iBase + 9] = vBase + 1;
            indices[iBase + 10] = vBase + 3;
            indices[iBase + 11] = vBase + 0;

            // +U face
            indices[iBase + 12] = vBase + 5;
            indices[iBase + 13] = vBase + 6;
            indices[iBase + 14] = vBase + 2;
            indices[iBase + 15] = vBase + 5;
            indices[iBase + 16] = vBase + 2;
            indices[iBase + 17] = vBase + 1;

            // -U face
            indices[iBase + 18] = vBase + 0;
            indices[iBase + 19] = vBase + 3;
            indices[iBase + 20] = vBase + 7;
            indices[iBase + 21] = vBase + 0;
            indices[iBase + 22] = vBase + 7;
            indices[iBase + 23] = vBase + 4;

            // +Y face
            indices[iBase + 24] = vBase + 7;
            indices[iBase + 25] = vBase + 3;
            indices[iBase + 26] = vBase + 2;
            indices[iBase + 27] = vBase + 7;
            indices[iBase + 28] = vBase + 2;
            indices[iBase + 29] = vBase + 6;

            // -Y face
            indices[iBase + 30] = vBase + 0;
            indices[iBase + 31] = vBase + 4;
            indices[iBase + 32] = vBase + 5;
            indices[iBase + 33] = vBase + 0;
            indices[iBase + 34] = vBase + 5;
            indices[iBase + 35] = vBase + 1;
        }
    }
}
