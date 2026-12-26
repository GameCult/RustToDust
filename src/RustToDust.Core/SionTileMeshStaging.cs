using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;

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
            0,
            Array.Empty<Vector2>());

        public StagedRcgaTile(
            int tx,
            int tz,
            Vector3[] positions,
            Vector3[] normals,
            Vector2[] uvs,
            Vector4[] colorsRgba,
            int[] baseIndices,
            int buildingCount,
            Vector2[]? uvs2 = null)
        {
            Tx = tx;
            Tz = tz;
            Positions = positions;
            Normals = normals;
            Uvs = uvs;
            Uvs2 = uvs2 ?? new Vector2[positions.Length];
            ColorsRgba = colorsRgba;
            BaseIndices = baseIndices;
            BuildingCount = buildingCount;
        }

        public int Tx { get; }
        public int Tz { get; }
        public Vector3[] Positions { get; }
        public Vector3[] Normals { get; }
        public Vector2[] Uvs { get; }
        public Vector2[] Uvs2 { get; }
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

    public delegate void KitSlotInstanceEmitter(int slotIndex, in StagedKitInstance inst);
    public delegate void KitOptionalInstanceEmitter(string variantKey, in StagedKitInstance inst);

    public readonly record struct CollapsedZoneCluster(
        ulong ZoneMask,
        Vector3 BoundsMin,
        Vector3 BoundsMax,
        bool IsBaseCluster);

    /// <summary>
    /// Pure-C# Sion visual tile staging builders shared by both async background workers and
    /// synchronous main-thread flushes (<c>Smoke.tscn</c>, <c>--showcase</c>, <c>--ref-pose</c>).
    /// Zero Godot dependencies: all buffers use <see cref="System.Numerics"/> value types matching
    /// Godot <c>Vector3</c>/<c>Vector2</c>/<c>Color</c> memory layout 1:1.
    /// </summary>
    public static class SionTileMeshStaging
    {
        public const float MinKitSegmentSpanUM = 1.65f;
        public const float MinKitSegmentSpanYM = 1.85f;
        public const float MinPilasterInteriorAngleDeg = 65.0f;
        public const float MinProtrudingBaySpanUM = 1.25f;
        public const float NarrowAlleyNoAwningClearWidthM = 4.5f;

        public enum KitCornerKind : byte
        {
            None = 0,
            Convex = 1,
            Concave = 2,
            AcuteConvex = 3,
        }

        public readonly record struct SegmentKitUSpan(
            float UStart,
            float UEnd,
            KitCornerKind MinCorner,
            KitCornerKind MaxCorner,
            bool HasMinPilaster,
            bool HasMaxPilaster,
            float MinInsetM,
            float MaxInsetM)
        {
            public float EffectiveSpanU => MathF.Max(0f, UEnd - UStart);
        }

        public static float GetCornerPilasterHalfWidthM(SionKitId kit) => kit switch
        {
            SionKitId.RonquozIndustrial => 0.29f,
            SionKitId.ModernCommercial => 0.26f,
            _ => 0.24f,
        };

        /// <summary>
        /// Classifies an architectural wall corner (<see cref="CornerQuoinNode"/>) in XZ into
        /// <see cref="KitCornerKind.Convex"/> (eligible for a CornerPilaster when interior angle &gt;= 65 deg),
        /// <see cref="KitCornerKind.AcuteConvex"/> (interior angle &lt; 65 deg, pilaster suppressed),
        /// <see cref="KitCornerKind.Concave"/> (reflex/re-entrant inner corner, pilaster suppressed),
        /// or <see cref="KitCornerKind.None"/> (collinear/degenerate).
        /// </summary>
        public static KitCornerKind ClassifyCornerQuoin(in CornerQuoinNode qn, out float angleDeg)
        {
            float ax = qn.WingADir.X, az = qn.WingADir.Z;
            float aLen = MathF.Sqrt(ax * ax + az * az);
            float bx = qn.WingBDir.X, bz = qn.WingBDir.Z;
            float bLen = MathF.Sqrt(bx * bx + bz * bz);
            if (aLen < 1e-5f || bLen < 1e-5f)
            {
                angleDeg = 180f;
                return KitCornerKind.None;
            }
            ax /= aLen; az /= aLen;
            bx /= bLen; bz /= bLen;

            float nax = qn.WingAOut.X, naz = qn.WingAOut.Z;
            float naLen = MathF.Sqrt(nax * nax + naz * naz);
            float nbx = qn.WingBOut.X, nbz = qn.WingBOut.Z;
            float nbLen = MathF.Sqrt(nbx * nbx + nbz * nbz);
            if (naLen < 1e-5f || nbLen < 1e-5f)
            {
                angleDeg = 180f;
                return KitCornerKind.None;
            }
            nax /= naLen; naz /= naLen;
            nbx /= nbLen; nbz /= nbLen;

            float cosWings = Math.Clamp(ax * bx + az * bz, -1f, 1f);
            angleDeg = MathF.Acos(cosWings) * (180f / MathF.PI);

            // Positive => the meeting wing extends outward in front of the adjacent wall's exterior face (concave/reflex).
            // Negative => the meeting wing bends inward behind the adjacent wall's exterior face (convex exterior corner).
            float convScore = 0.5f * ((bx * nax + bz * naz) + (ax * nbx + az * nbz));
            if (convScore > 0.05f)
            {
                return KitCornerKind.Concave;
            }
            if (convScore < -0.05f)
            {
                return angleDeg < MinPilasterInteriorAngleDeg ? KitCornerKind.AcuteConvex : KitCornerKind.Convex;
            }
            return KitCornerKind.None;
        }

        private static bool HasSuppressingSiblingQuoin(
            ReadOnlySpan<CornerQuoinNode> quoins,
            int quoinIndex)
        {
            ref readonly var target = ref quoins[quoinIndex];
            for (int i = 0; i < quoins.Length; i++)
            {
                if (i == quoinIndex)
                {
                    continue;
                }
                ref readonly var other = ref quoins[i];
                float dx = other.CornerOuterXz.X - target.CornerOuterXz.X;
                float dz = other.CornerOuterXz.Z - target.CornerOuterXz.Z;
                if (dx * dx + dz * dz > 0.0225f) // > 0.15 m apart
                {
                    continue;
                }
                float yOv = MathF.Min(other.YTop, target.YTop) - MathF.Max(other.YBot, target.YBot);
                if (yOv < 0.25f)
                {
                    continue;
                }
                KitCornerKind ok = ClassifyCornerQuoin(in other, out _);
                if (ok == KitCornerKind.Concave || ok == KitCornerKind.AcuteConvex)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsQuoinPilasterActive(
            ReadOnlySpan<CornerQuoinNode> quoins,
            int quoinIndex,
            int zoneCount,
            ulong eligibleZoneMask,
            ulong targetZoneMask,
            ulong deferQuoinZoneMask)
        {
            ref readonly var qn = ref quoins[quoinIndex];
            if (ClassifyCornerQuoin(in qn, out _) != KitCornerKind.Convex)
            {
                return false;
            }
            if (qn.YTop - qn.YBot < MinKitSegmentSpanYM)
            {
                return false;
            }
            if (HasSuppressingSiblingQuoin(quoins, quoinIndex))
            {
                return false;
            }
            bool aEligible = qn.ZoneA < zoneCount && (eligibleZoneMask & (1UL << qn.ZoneA)) != 0UL;
            bool bEligible = qn.ZoneB < zoneCount && (eligibleZoneMask & (1UL << qn.ZoneB)) != 0UL;
            bool aValid = aEligible && (targetZoneMask & (1UL << qn.ZoneA)) != 0UL;
            bool bValid = bEligible && (targetZoneMask & (1UL << qn.ZoneB)) != 0UL;
            if (!aValid && !bValid)
            {
                return false;
            }
            if (deferQuoinZoneMask != 0UL)
            {
                bool aDefer = aEligible && (deferQuoinZoneMask & (1UL << qn.ZoneA)) != 0UL;
                bool bDefer = bEligible && (deferQuoinZoneMask & (1UL << qn.ZoneB)) != 0UL;
                if (aDefer || bDefer)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Computes the mitered/inset U-span <c>[UStart, UEnd]</c> for tiling <c>WallBay</c> and <c>CorniceEave</c>
        /// kit pieces along a wall segment so bays terminate cleanly against convex <c>CornerPilaster</c>s and stay
        /// clear of perpendicular meeting walls at concave/reflex and acute inner corners.
        /// </summary>
        private static void EvalSegmentKitCornerEnd(
            in WallBaySegment seg,
            float pilasterHalfW,
            int zoneIndex,
            int segIndex,
            ReadOnlySpan<CornerQuoinNode> quoins,
            ReadOnlySpan<ushort> qIdxs,
            bool isMax,
            int zoneCount,
            ulong eligibleZoneMask,
            ulong targetZoneMask,
            ulong deferQuoinZoneMask,
            out KitCornerKind kind,
            out bool hasPilaster,
            out float insetM)
        {
            kind = KitCornerKind.None;
            hasPilaster = false;
            insetM = 0f;

            float innerConcaveMiter = isMax
                ? MathF.Max(0f, seg.UMaxInner - seg.UMax)
                : MathF.Max(0f, seg.UMin - seg.UMinInner);
            float innerConvexMiter = isMax
                ? MathF.Max(0f, seg.UMax - seg.UMaxInner)
                : MathF.Max(0f, seg.UMinInner - seg.UMin);

            for (int i = 0; i < qIdxs.Length; i++)
            {
                int qi = qIdxs[i];
                if ((uint)qi >= (uint)quoins.Length)
                {
                    continue;
                }
                ref readonly var qn = ref quoins[qi];
                float yOv = MathF.Min(seg.YTop, qn.YTop) - MathF.Max(seg.YBot, qn.YBot);
                if (yOv < 0.25f)
                {
                    continue;
                }

                KitCornerKind qk = ClassifyCornerQuoin(in qn, out float angDeg);
                if (qk == KitCornerKind.Concave)
                {
                    kind = KitCornerKind.Concave;
                    float halfRad = Math.Clamp(angDeg * 0.5f * (MathF.PI / 180f), 0.25f, 1.45f);
                    float tanHalf = MathF.Max(0.45f, MathF.Tan(halfRad));
                    float peerThick = (qn.ZoneA == zoneIndex && qn.SegA == segIndex) ? qn.WingBThickM : qn.WingAThickM;
                    float baseMiter = MathF.Max(innerConcaveMiter, MathF.Max(0.25f, peerThick * 0.55f));
                    float cInset = Math.Clamp(baseMiter + (0.25f / tanHalf), 0.35f, 0.95f);
                    if (cInset > insetM)
                    {
                        insetM = cInset;
                    }
                }
                else if (qk == KitCornerKind.AcuteConvex)
                {
                    if (kind != KitCornerKind.Concave)
                    {
                        kind = KitCornerKind.AcuteConvex;
                    }
                    float aInset = Math.Clamp(MathF.Max(0.25f, innerConvexMiter * 0.5f), 0.25f, 0.65f);
                    if (aInset > insetM)
                    {
                        insetM = aInset;
                    }
                }
                else if (qk == KitCornerKind.Convex)
                {
                    if (kind == KitCornerKind.None)
                    {
                        kind = KitCornerKind.Convex;
                    }
                    if (IsQuoinPilasterActive(quoins, qi, zoneCount, eligibleZoneMask, targetZoneMask, deferQuoinZoneMask))
                    {
                        hasPilaster = true;
                        if (pilasterHalfW > insetM)
                        {
                            insetM = pilasterHalfW;
                        }
                    }
                }
            }

            // Fallback when a concave miter is baked into UMinInner/UMaxInner without a paired CornerQuoinNode.
            if (kind == KitCornerKind.None && innerConcaveMiter > 0.08f)
            {
                kind = KitCornerKind.Concave;
                insetM = Math.Clamp(innerConcaveMiter + 0.25f, 0.35f, 0.95f);
            }
        }

        /// <summary>
        /// Returns true when the vertical story interval <c>[y0, y1]</c> at a segment end is
        /// fully covered by one or more active convex <c>CornerPilaster</c> quoin nodes.
        /// </summary>
        public static bool IsStoryCoveredByActivePilaster(
            ReadOnlySpan<CornerQuoinNode> quoins,
            ReadOnlySpan<ushort> qIdxs,
            float y0,
            float y1,
            int zoneCount,
            ulong eligibleZoneMask,
            ulong targetZoneMask,
            ulong deferQuoinZoneMask = 0UL)
        {
            const float eps = 0.05f;
            float needBot = y0 + eps;
            float needTop = y1 - eps;
            if (needTop <= needBot)
            {
                return true;
            }

            // Fast path: single active pilaster spans the full story.
            for (int i = 0; i < qIdxs.Length; i++)
            {
                int qi = qIdxs[i];
                if ((uint)qi >= (uint)quoins.Length)
                {
                    continue;
                }
                if (!IsQuoinPilasterActive(quoins, qi, zoneCount, eligibleZoneMask, targetZoneMask, deferQuoinZoneMask))
                {
                    continue;
                }
                ref readonly var qn = ref quoins[qi];
                if (qn.YBot <= needBot && qn.YTop >= needTop)
                {
                    return true;
                }
            }

            // Multi-quoin stacked coverage (no allocation): advance coveredTop until >= needTop.
            float coveredTop = needBot;
            bool progressed = true;
            while (progressed && coveredTop < needTop)
            {
                progressed = false;
                for (int i = 0; i < qIdxs.Length; i++)
                {
                    int qi = qIdxs[i];
                    if ((uint)qi >= (uint)quoins.Length)
                    {
                        continue;
                    }
                    if (!IsQuoinPilasterActive(quoins, qi, zoneCount, eligibleZoneMask, targetZoneMask, deferQuoinZoneMask))
                    {
                        continue;
                    }
                    ref readonly var qn = ref quoins[qi];
                    if (qn.YBot <= coveredTop + eps && qn.YTop > coveredTop)
                    {
                        coveredTop = qn.YTop;
                        progressed = true;
                    }
                }
            }
            return coveredTop >= needTop;
        }

        public static SegmentKitUSpan ComputeSegmentKitUSpan(
            in WallBaySegment seg,
            SionKitId kitId,
            int zoneIndex,
            int segIndex,
            ReadOnlySpan<CornerQuoinNode> quoins,
            ReadOnlySpan<ushort> quoinIndicesMin,
            ReadOnlySpan<ushort> quoinIndicesMax,
            int zoneCount,
            ulong eligibleZoneMask,
            ulong targetZoneMask,
            ulong deferQuoinZoneMask = 0UL)
        {
            float pilasterHalfW = GetCornerPilasterHalfWidthM(kitId);

            EvalSegmentKitCornerEnd(
                in seg, pilasterHalfW, zoneIndex, segIndex, quoins, quoinIndicesMin, isMax: false,
                zoneCount, eligibleZoneMask, targetZoneMask, deferQuoinZoneMask,
                out var minKind, out bool hasMinPilaster, out float minInset);
            EvalSegmentKitCornerEnd(
                in seg, pilasterHalfW, zoneIndex, segIndex, quoins, quoinIndicesMax, isMax: true,
                zoneCount, eligibleZoneMask, targetZoneMask, deferQuoinZoneMask,
                out var maxKind, out bool hasMaxPilaster, out float maxInset);

            float uStart = seg.UMin + minInset;
            float uEnd = seg.UMax - maxInset;
            if (uEnd < uStart)
            {
                float mid = 0.5f * (seg.UMin + seg.UMax);
                uStart = mid;
                uEnd = mid;
            }
            return new SegmentKitUSpan(uStart, uEnd, minKind, maxKind, hasMinPilaster, hasMaxPilaster, minInset, maxInset);
        }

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

        public static bool IsBuildingKitEligible(in CgaBuildingMeta bm, out SionKitId kitId) =>
            IsBuildingKitEligible(in bm, out kitId, replacedBids: null);

        public static bool IsBuildingKitEligible(
            in CgaBuildingMeta bm,
            out SionKitId kitId,
            IReadOnlySet<int>? replacedBids)
        {
            var activeReplaced = replacedBids ?? SionKitCatalog.GetReplacedLandmarkBids();
            if (activeReplaced.Contains(bm.BuildingId))
            {
                kitId = default;
                return false;
            }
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
                if (bm.MicroZone != CgaMicroZone.OldTown &&
                    bm.MicroZone != CgaMicroZone.Civic &&
                    bm.MicroZone != CgaMicroZone.ModernCommercial)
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

        public static bool IsKitWindowedSegment(in WallBaySegment seg) =>
            (seg.UMax - seg.UMin) >= MinKitSegmentSpanUM &&
            (seg.YTop - seg.YBot) >= MinKitSegmentSpanYM;

        public static bool IsZoneKitCovered(SionCityCatalog catalog, in CgaBuildingMeta bm, int zoneIndex) =>
            IsZoneKitCovered(catalog, in bm, zoneIndex, replacedBids: null);

        public static bool IsZoneKitCovered(
            SionCityCatalog catalog,
            in CgaBuildingMeta bm,
            int zoneIndex,
            IReadOnlySet<int>? replacedBids)
        {
            if (!IsBuildingKitEligible(in bm, out _, replacedBids))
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
                if (IsKitWindowedSegment(in zData.Segments[si]))
                {
                    return true;
                }
            }
            return false;
        }

        public static ulong GetKitCoveredZoneMask(SionCityCatalog catalog, ushort buildingId) =>
            GetKitCoveredZoneMask(catalog, buildingId, replacedBids: null);

        public static ulong GetKitCoveredZoneMask(
            SionCityCatalog catalog,
            ushort buildingId,
            IReadOnlySet<int>? replacedBids)
        {
            if (buildingId >= catalog.Buildings.Count)
            {
                return 0UL;
            }
            var bm = catalog.Buildings[buildingId];
            if (!IsBuildingKitEligible(in bm, out _, replacedBids))
            {
                return 0UL;
            }
            var zones = catalog.GetZonesForBuilding(buildingId);
            int count = Math.Min((int)bm.ZoneCount, zones.Length);
            ulong mask = 0UL;
            for (int z = 0; z < count; z++)
            {
                if (IsZoneKitCovered(catalog, in bm, z, replacedBids))
                {
                    mask |= 1UL << z;
                }
            }
            return mask;
        }

        public static StagedRcgaTile BuildRcgaTile(SionCityCatalog catalog, int tx, int tz) =>
            BuildRcgaTile(catalog, tx, tz, replacedBids: null);

        public static StagedRcgaTile BuildRcgaTile(
            SionCityCatalog catalog,
            int tx,
            int tz,
            IReadOnlySet<int>? replacedBids)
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
            var uvs2 = new Vector2[vertCount];
            var colors = (Vector4[])unpacked.ColorsRgba.Clone();

            var bldgs = catalog.Buildings;
            for (int b = 0; b < tile.Buildings.Length; b++)
            {
                ref readonly var bh = ref tile.Buildings[b];
                ushort packed = bh.BuildingId < bldgs.Count ? bldgs[bh.BuildingId].PackedRoofRgb555 : (ushort)0;
                if (packed == 0)
                {
                    continue;
                }
                int hasOrtho = (packed & 0x8000) != 0 ? 1 : 0;
                int r5 = (packed >> 10) & 0x1F;
                int g5 = (packed >> 5) & 0x1F;
                int b5 = packed & 0x1F;
                var uv2 = new Vector2(((r5 << 5) | g5) / 1023f, ((b5 << 1) | hasOrtho) / 63f);
                int vOff = unpacked.BldgVertOffsets[b];
                int vCnt = unpacked.BldgVertCounts[b];
                Array.Fill(uvs2, uv2, vOff, vCnt);
            }

            ConstructiveGeometryKernel.PackTileProceduralWindowChannels(
                catalog, tile, unpacked, baseIndices, uvs, colors);

            // Mask out kit-covered WallBay zones in-place (degenerate 0,0,0 triangles) while preserving
            // exact BldgIdxOffsets / RenderIndexCount layout for WorldCityRenderer index-region updates.
            MaskKitCoveredZonesInPlace(catalog, tile, unpacked, baseIndices, replacedBids);

            return new StagedRcgaTile(
                tx, tz,
                positions, normals, uvs, colors,
                baseIndices,
                tile.Buildings.Length,
                uvs2);
        }

        public static void MaskKitCoveredZonesInPlace(
            SionCityCatalog catalog,
            RcgaTileGeometry tile,
            UnpackedRcgaRenderTile unpacked,
            int[] baseIndices) =>
            MaskKitCoveredZonesInPlace(catalog, tile, unpacked, baseIndices, replacedBids: null);

        public static ulong PackCoveredSegmentKey(ushort buildingId, byte zoneIndex, ushort segIndex) =>
            ((ulong)buildingId << 24) | ((ulong)zoneIndex << 16) | segIndex;

        /// <summary>
        /// Single-authority query: computes the exact set of <c>(buildingId, zoneIndex, segIndex)</c>
        /// segments for which <see cref="StageBuildingZoneKitInstancesCore"/> emits full-coverage kit bays.
        /// Any segment NOT in this set (occluded, partial-occluded, sliver, non-kit, unmapped) is
        /// exclusively owned by RCGA and must never be masked.
        /// </summary>
        public static HashSet<ulong> ComputeKitCoveredSegments(
            SionCityCatalog catalog,
            RcgaTileGeometry tile,
            IReadOnlySet<int>? replacedBids = null)
        {
            ArgumentNullException.ThrowIfNull(catalog);
            ArgumentNullException.ThrowIfNull(tile);

            var activeReplaced = replacedBids ?? SionKitCatalog.GetReplacedLandmarkBids();
            var covered = new HashSet<ulong>(64);
            NearbyWallIndex? wallIndex = null;

            for (int bi = 0; bi < tile.Buildings.Length; bi++)
            {
                ref readonly var bh = ref tile.Buildings[bi];
                if (activeReplaced.Count > 0 && activeReplaced.Contains(bh.BuildingId))
                {
                    continue;
                }
                int zoneCount = bh.ZoneCount;
                ulong allMask = zoneCount >= 64 ? ulong.MaxValue : (zoneCount <= 0 ? 0UL : ((1UL << zoneCount) - 1UL));
                if (allMask == 0UL)
                {
                    continue;
                }

                StageBuildingZoneKitInstancesCore(
                    catalog,
                    tile,
                    bi,
                    targetZoneMask: allMask,
                    occlusionCollapsedMask: 0UL,
                    deferQuoinZoneMask: 0UL,
                    destruction: null,
                    snapshot: null,
                    terrain: null,
                    ref wallIndex,
                    emitSlot: null,
                    emitOptional: null,
                    coveredSegments: covered,
                    replacedBids: activeReplaced);
            }

            return covered;
        }

        public static void MaskKitCoveredZonesInPlace(
            SionCityCatalog catalog,
            RcgaTileGeometry tile,
            UnpackedRcgaRenderTile unpacked,
            int[] baseIndices,
            IReadOnlySet<int>? replacedBids)
        {
            var activeReplaced = replacedBids ?? SionKitCatalog.GetReplacedLandmarkBids();
            var coveredSegments = ComputeKitCoveredSegments(catalog, tile, activeReplaced);

            for (int bi = 0; bi < tile.Buildings.Length; bi++)
            {
                ref readonly var bh = ref tile.Buildings[bi];
                bool isReplacedLandmark = activeReplaced.Count > 0 && activeReplaced.Contains(bh.BuildingId);
                int cursor = unpacked.BldgIdxOffsets[bi];
                for (int z = 0; z < bh.ZoneCount; z++)
                {
                    int iCnt = tile.Slices[bh.FirstZoneSliceIndex + z].RenderIndexCount;
                    if (iCnt <= 0)
                    {
                        continue;
                    }
                    if (isReplacedLandmark)
                    {
                        Array.Clear(baseIndices, cursor, iCnt);
                    }
                    else if (coveredSegments.Count > 0)
                    {
                        int rTriCount = iCnt / 3;
                        if (catalog.TryGetConstructiveZoneData(bh.BuildingId, z, out var zData) &&
                            zData.Segments.Length > 0 &&
                            zData.RenderTriSegIndex.Length == rTriCount)
                        {
                            // Single-authority exclusive ownership: mask ONLY triangles belonging to segments
                            // that StageBuildingZoneKitInstancesCore actually emitted full-coverage kit bays for.
                            // Never clear unmapped triangles (sIdx < 0) or unmapped zones!
                            for (int t = 0; t < rTriCount; t++)
                            {
                                int sIdx = zData.RenderTriSegIndex[t];
                                if ((uint)sIdx < (uint)zData.Segments.Length &&
                                    coveredSegments.Contains(PackCoveredSegmentKey(bh.BuildingId, (byte)z, (ushort)sIdx)))
                                {
                                    int triBase = cursor + t * 3;
                                    baseIndices[triBase] = 0;
                                    baseIndices[triBase + 1] = 0;
                                    baseIndices[triBase + 2] = 0;
                                }
                            }
                        }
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

        public static StagedStreetTile BuildGroundTile(SionGroundCatalog ground, int tx, int tz)
        {
            ArgumentNullException.ThrowIfNull(ground);
            if (!ground.TryGetTile(tx, tz, out var unpacked) || unpacked is null)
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
            var buildingCollapsedMasks = new ulong[tile.Buildings.Length];

            void EmitSlot(int slot, in StagedKitInstance inst)
            {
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
                ulong collapsedMask = snapshot is not null
                    ? snapshot.GetCollapsedMaskForTileSlot(bi, buildingId)
                    : (destruction is not null ? destruction.GetCollapsedMask(buildingId) : 0UL);
                buildingCollapsedMasks[bi] = collapsedMask;

                int zoneCount = bh.ZoneCount;
                ulong allMask = zoneCount >= 64 ? ulong.MaxValue : (zoneCount <= 0 ? 0UL : ((1UL << zoneCount) - 1UL));
                ulong targetZoneMask = allMask & ~collapsedMask;
                if (targetZoneMask == 0UL)
                {
                    continue;
                }

                StageBuildingZoneKitInstancesCore(
                    catalog,
                    tile,
                    bi,
                    targetZoneMask,
                    occlusionCollapsedMask: collapsedMask,
                    deferQuoinZoneMask: 0UL,
                    destruction,
                    snapshot,
                    terrain,
                    ref wallIndex,
                    EmitSlot,
                    EmitOptionalInstance);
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

            return new StagedKitTile(tx, tz, renderVer, finalSlots, totalCount, finalOptionalSlots, buildingCollapsedMasks);
        }

        /// <summary>
        /// Single-authority Brokkr architectural kit placement helper shared by static city tiles
        /// (<see cref="BuildKitTileCore"/>) and collapsing structural assemblies.
        /// </summary>
        public static void StageBuildingZoneKitInstances(
            SionCityCatalog catalog,
            int buildingId,
            ulong zoneMask,
            TerrainField? terrain,
            KitSlotInstanceEmitter emitSlot,
            KitOptionalInstanceEmitter emitOptional,
            SionCityDestructionState? destruction = null,
            ulong previouslyCollapsedMask = 0UL,
            ulong newlyCollapsedTotalMask = 0UL)
        {
            ArgumentNullException.ThrowIfNull(catalog);
            ArgumentNullException.ThrowIfNull(emitSlot);
            ArgumentNullException.ThrowIfNull(emitOptional);
            if ((uint)buildingId >= (uint)catalog.Buildings.Count || zoneMask == 0UL)
            {
                return;
            }

            var bm = catalog.Buildings[buildingId];
            if (!catalog.TryGetTileGeometry(bm.Tx, bm.Tz, out var tile) || tile is null)
            {
                return;
            }

            int bi = -1;
            for (int i = 0; i < tile.Buildings.Length; i++)
            {
                if (tile.Buildings[i].BuildingId == buildingId)
                {
                    bi = i;
                    break;
                }
            }
            if (bi < 0)
            {
                return;
            }

            ulong totalCollapsedNow = destruction is not null ? destruction.GetCollapsedMask((ushort)buildingId) : 0UL;
            ulong standingMask = destruction is not null ? ~totalCollapsedNow : 0UL;
            ulong deferQuoinMask = newlyCollapsedTotalMask != 0UL
                ? (standingMask | (newlyCollapsedTotalMask & ~zoneMask))
                : 0UL;

            NearbyWallIndex? wallIndex = null;
            StageBuildingZoneKitInstancesCore(
                catalog,
                tile,
                bi,
                targetZoneMask: zoneMask,
                occlusionCollapsedMask: previouslyCollapsedMask,
                deferQuoinZoneMask: deferQuoinMask,
                destruction,
                snapshot: null,
                terrain,
                ref wallIndex,
                emitSlot,
                emitOptional);
        }

        /// <summary>
        /// Deterministically partitions <paramref name="newlyCollapsedMask"/> into 1..4 connected
        /// (or sheared) structural zone clusters for hybrid falling assemblies.
        /// </summary>
        public static int ClusterCollapsedZones(
            SionCityCatalog catalog,
            ushort buildingId,
            ulong newlyCollapsedMask,
            Vector3 leanDirXz,
            uint collapseSeed,
            Span<CollapsedZoneCluster> outClusters)
        {
            if (newlyCollapsedMask == 0UL || outClusters.Length == 0 || buildingId >= catalog.Buildings.Count)
            {
                return 0;
            }

            var bm = catalog.Buildings[buildingId];
            var zones = catalog.GetZonesForBuilding(buildingId);
            int zoneCount = Math.Min((int)bm.ZoneCount, zones.Length);
            if (zoneCount <= 0)
            {
                return 0;
            }

            Span<int> zoneIndices = stackalloc int[64];
            int activeCount = 0;
            ulong validMask = 0UL;
            for (int z = 0; z < zoneCount; z++)
            {
                ulong bit = 1UL << z;
                if ((newlyCollapsedMask & bit) != 0UL)
                {
                    zoneIndices[activeCount++] = z;
                    validMask |= bit;
                }
            }
            if (activeCount == 0)
            {
                return 0;
            }

            // 1. Connected components via SupportMask within newlyCollapsedMask
            Span<ulong> compMasks = stackalloc ulong[64];
            Span<Vector3> compMins = stackalloc Vector3[64];
            Span<Vector3> compMaxs = stackalloc Vector3[64];
            int compCount = 0;
            ulong visited = 0UL;
            Span<int> queue = stackalloc int[64];

            for (int i = 0; i < activeCount; i++)
            {
                int startZ = zoneIndices[i];
                ulong startBit = 1UL << startZ;
                if ((visited & startBit) != 0UL)
                {
                    continue;
                }

                int qHead = 0;
                int qTail = 0;
                queue[qTail++] = startZ;
                visited |= startBit;
                ulong cMask = 0UL;
                var cMin = new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
                var cMax = new Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);

                while (qHead < qTail)
                {
                    int cur = queue[qHead++];
                    ulong curBit = 1UL << cur;
                    cMask |= curBit;
                    ref readonly var cz = ref zones[cur];
                    cMin = Vector3.Min(cMin, cz.BoundsMin);
                    cMax = Vector3.Max(cMax, cz.BoundsMax);

                    ulong curSup = cz.SupportMask & validMask;
                    for (int j = 0; j < activeCount; j++)
                    {
                        int other = zoneIndices[j];
                        ulong otherBit = 1UL << other;
                        if ((visited & otherBit) != 0UL)
                        {
                            continue;
                        }
                        if ((curSup & otherBit) != 0UL || (zones[other].SupportMask & curBit) != 0UL)
                        {
                            visited |= otherBit;
                            queue[qTail++] = other;
                        }
                    }
                }

                compMasks[compCount] = cMask;
                compMins[compCount] = cMin;
                compMaxs[compCount] = cMax;
                compCount++;
            }

            // 2. Merge smallest component into nearest neighbor if > 4 components
            while (compCount > 4)
            {
                int smallestIdx = 0;
                int smallestPop = int.MaxValue;
                for (int i = 0; i < compCount; i++)
                {
                    int pop = System.Numerics.BitOperations.PopCount(compMasks[i]);
                    if (pop < smallestPop)
                    {
                        smallestPop = pop;
                        smallestIdx = i;
                    }
                }

                Vector3 sCenter = 0.5f * (compMins[smallestIdx] + compMaxs[smallestIdx]);
                int bestNeighbor = smallestIdx == 0 ? 1 : 0;
                float bestDistSq = float.PositiveInfinity;
                for (int i = 0; i < compCount; i++)
                {
                    if (i == smallestIdx) continue;
                    Vector3 nCenter = 0.5f * (compMins[i] + compMaxs[i]);
                    float d2 = Vector3.DistanceSquared(sCenter, nCenter);
                    if (d2 < bestDistSq)
                    {
                        bestDistSq = d2;
                        bestNeighbor = i;
                    }
                }

                compMasks[bestNeighbor] |= compMasks[smallestIdx];
                compMins[bestNeighbor] = Vector3.Min(compMins[bestNeighbor], compMins[smallestIdx]);
                compMaxs[bestNeighbor] = Vector3.Max(compMaxs[bestNeighbor], compMaxs[smallestIdx]);

                int last = compCount - 1;
                if (smallestIdx != last)
                {
                    compMasks[smallestIdx] = compMasks[last];
                    compMins[smallestIdx] = compMins[last];
                    compMaxs[smallestIdx] = compMaxs[last];
                }
                compCount--;
            }

            // 3. Deterministic split of giant component (>= 6 zones) into 2..4 shearing assemblies
            Vector3 leanNorm = new Vector3(leanDirXz.X, 0f, leanDirXz.Z);
            float leanLenSq = leanNorm.LengthSquared();
            leanNorm = leanLenSq > 1e-6f ? leanNorm / MathF.Sqrt(leanLenSq) : Vector3.UnitX;
            Vector3 perpNorm = new Vector3(-leanNorm.Z, 0f, leanNorm.X);

            if (compCount == 1 && System.Numerics.BitOperations.PopCount(compMasks[0]) >= 6 && outClusters.Length >= 2)
            {
                ulong giantMask = compMasks[0];
                int totalZonesInGiant = System.Numerics.BitOperations.PopCount(giantMask);
                int maxAllowed = Math.Min(4, outClusters.Length);
                int targetParts = totalZonesInGiant >= 12 && maxAllowed >= 3
                    ? (int)(2u + (collapseSeed % (uint)(maxAllowed - 1)))
                    : Math.Min(2 + (int)(collapseSeed & 1u), maxAllowed);
                if (targetParts < 2) targetParts = 2;

                float yMin = float.PositiveInfinity, yMax = float.NegativeInfinity;
                float pMin = float.PositiveInfinity, pMax = float.NegativeInfinity;
                Span<int> gZones = stackalloc int[64];
                int gCount = 0;
                for (int z = 0; z < zoneCount; z++)
                {
                    if ((giantMask & (1UL << z)) == 0UL) continue;
                    gZones[gCount++] = z;
                    Vector3 zc = 0.5f * (zones[z].BoundsMin + zones[z].BoundsMax);
                    if (zc.Y < yMin) yMin = zc.Y;
                    if (zc.Y > yMax) yMax = zc.Y;
                    float p = Vector3.Dot(zc, perpNorm);
                    if (p < pMin) pMin = p;
                    if (p > pMax) pMax = p;
                }

                float yMid = 0.5f * (yMin + yMax);
                float pMid = 0.5f * (pMin + pMax);
                bool canSplitY = (yMax - yMin) >= 4.2f;
                bool canSplitPerp = (pMax - pMin) >= 3.2f;

                Span<ulong> subMasks = stackalloc ulong[4];
                subMasks.Clear();
                if (targetParts >= 3 && canSplitY && canSplitPerp)
                {
                    for (int i = 0; i < gCount; i++)
                    {
                        int z = gZones[i];
                        Vector3 zc = 0.5f * (zones[z].BoundsMin + zones[z].BoundsMax);
                        int bucket = (zc.Y >= yMid ? 2 : 0) | (Vector3.Dot(zc, perpNorm) >= pMid ? 1 : 0);
                        subMasks[bucket] |= 1UL << z;
                    }
                }
                else
                {
                    bool splitByY = canSplitY && (!canSplitPerp || ((collapseSeed & 1u) == 0u));
                    for (int i = 0; i < gCount; i++)
                    {
                        int z = gZones[i];
                        Vector3 zc = 0.5f * (zones[z].BoundsMin + zones[z].BoundsMax);
                        bool upper = splitByY ? (zc.Y >= yMid) : (Vector3.Dot(zc, perpNorm) >= pMid);
                        subMasks[upper ? 1 : 0] |= 1UL << z;
                    }
                }

                // Pack non-empty sub-clusters
                int packed = 0;
                for (int b = 0; b < 4; b++)
                {
                    if (subMasks[b] != 0UL)
                    {
                        compMasks[packed++] = subMasks[b];
                    }
                }

                // Merge if more than targetParts (e.g. 4->3 when targetParts==3)
                while (packed > targetParts)
                {
                    int smallA = packed - 1;
                    int smallB = packed - 2;
                    for (int i = 0; i < packed; i++)
                    {
                        if (System.Numerics.BitOperations.PopCount(compMasks[i]) < System.Numerics.BitOperations.PopCount(compMasks[smallA]))
                        {
                            smallA = i;
                        }
                    }
                    smallB = smallA == 0 ? 1 : 0;
                    for (int i = 0; i < packed; i++)
                    {
                        if (i != smallA && System.Numerics.BitOperations.PopCount(compMasks[i]) < System.Numerics.BitOperations.PopCount(compMasks[smallB]))
                        {
                            smallB = i;
                        }
                    }
                    compMasks[smallB] |= compMasks[smallA];
                    if (smallA != packed - 1)
                    {
                        compMasks[smallA] = compMasks[packed - 1];
                    }
                    packed--;
                }

                // Guaranteed deterministic fallback split if spatial midpoint collapsed everything into 1 bucket
                if (packed < 2)
                {
                    ulong lo = 0UL;
                    ulong hi = 0UL;
                    int half = gCount / 2;
                    for (int i = 0; i < gCount; i++)
                    {
                        if (i < half) lo |= 1UL << gZones[i];
                        else hi |= 1UL << gZones[i];
                    }
                    if (lo != 0UL && hi != 0UL)
                    {
                        compMasks[0] = lo;
                        compMasks[1] = hi;
                        packed = 2;
                    }
                }

                compCount = packed;
            }

            int outCount = Math.Min(compCount, outClusters.Length);
            for (int c = 0; c < outCount; c++)
            {
                ulong m = compMasks[c];
                var bMin = new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
                var bMax = new Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
                for (int z = 0; z < zoneCount; z++)
                {
                    if ((m & (1UL << z)) == 0UL) continue;
                    bMin = Vector3.Min(bMin, zones[z].BoundsMin);
                    bMax = Vector3.Max(bMax, zones[z].BoundsMax);
                }
                bool isBase = bMin.Y <= bm.GroundY + 5.5f;
                outClusters[c] = new CollapsedZoneCluster(m, bMin, bMax, isBase);
            }
            return outCount;
        }

        private static void StageBuildingZoneKitInstancesCore(
            SionCityCatalog catalog,
            RcgaTileGeometry tile,
            int bi,
            ulong targetZoneMask,
            ulong occlusionCollapsedMask,
            ulong deferQuoinZoneMask,
            SionCityDestructionState? destruction,
            SionTileKitSnapshot? snapshot,
            TerrainField? terrain,
            ref NearbyWallIndex? wallIndex,
            KitSlotInstanceEmitter? emitSlot,
            KitOptionalInstanceEmitter? emitOptional,
            HashSet<ulong>? coveredSegments = null,
            IReadOnlySet<int>? replacedBids = null)
        {
            bool emitInstances = emitSlot is not null && emitOptional is not null;

            void EmitInstance(SionKitId kit, SionKitPieceRole role, in StagedKitInstance inst)
            {
                emitSlot?.Invoke(SionKitCatalog.SlotIndex(kit, role), in inst);
            }

            void EmitOptionalInstance(string variantKey, in StagedKitInstance inst)
            {
                emitOptional?.Invoke(variantKey, in inst);
            }

            {
                ref readonly var bh = ref tile.Buildings[bi];
                ushort buildingId = bh.BuildingId;
                var bm = catalog.Buildings[buildingId];

                if (!IsBuildingKitEligible(in bm, out var kitId, replacedBids))
                {
                    return;
                }

                var zones = catalog.GetZonesForBuilding(buildingId);
                int zoneCount = Math.Min((int)bh.ZoneCount, zones.Length);
                if (zoneCount == 0)
                {
                    return;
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
                    return;
                }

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
                float slotA = Math.Clamp((int)bh.LocalSlot, 0, 255) / 255f;
                float bayW = SionKitCatalog.GetBayWidthM(kitId);
                float storyH = SionKitCatalog.GetStoryHeightM(kitId);

                ResolveBuildingShutterAndAwning(kitId, bm.MicroZone, buildingId, out byte bldgShutterPal, out int bldgAwningChoice);
                float shutterAwningB = SionKitCatalog.PackShutterAwningChannel(bldgShutterPal, bldgAwningChoice);
                bool isCivic = bm.MicroZone == CgaMicroZone.Civic;

                byte firstResolvedWallPal = SionKitCatalog.GetDefaultWallPalette(kitId);
                var firstFacadeStyle = SionKitCatalog.GetFacadeStyle(kitId);
                bool hasFirstWallPal = false;
                uint bldgHash = HashU32(((uint)buildingId * 0x9E3779B9u) ^ ((uint)bm.MicroZone * 0x85EBCA6Bu));
                uint bldgArch = bldgHash % 6u;
                List<WallBaySegment>? topStoryWallSegs = null;
                ulong kitCoveredMask = GetKitCoveredZoneMask(catalog, buildingId, replacedBids);
                HashSet<int>? occludedSegKeys = FindOccludedInnerSegments(
                    catalog, buildingId, topo, zoneCount, eligibleZoneMask, occlusionCollapsedMask,
                    buildingHasAnyGroundEntryFlag, minExteriorWallY, out var partialOccludedSpans);

                for (int z = 0; z < zoneCount; z++)
                {
                    if ((eligibleZoneMask & (1UL << z)) == 0UL || (targetZoneMask & (1UL << z)) == 0UL)
                    {
                        continue;
                    }
                    if (!catalog.TryGetConstructiveZoneData(buildingId, z, out var zData) || zData.Segments.Length == 0)
                    {
                        continue;
                    }
                    bool zoneIsKitCovered = (kitCoveredMask & (1UL << z)) != 0UL;

                    byte zoneWallPal = ResolveKitWallPalette(catalog, buildingId, (byte)z, kitId);
                    var zMat = catalog.Zones[bm.FirstZoneIndex + z].MaterialClass;
                    var facadeStyle = ConstructiveKitCatalog.ClassifyFacadeStyle(bm.MicroZone, zMat, zoneWallPal);
                    if (!hasFirstWallPal)
                    {
                        firstResolvedWallPal = zoneWallPal;
                        firstFacadeStyle = facadeStyle;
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
                        int segKey = (z << 8) | si;
                        if (occludedSegKeys is not null && occludedSegKeys.Contains(segKey))
                        {
                            continue;
                        }
                        ref readonly var seg = ref zData.Segments[si];
                        float rawSpanU = seg.UMax - seg.UMin;
                        // Ground kit bays directly at seg.YBot (matching cga_builder omit_render & ZONE_PLINTH top)
                        // so ground-floor walls never drop segments or float above the street/plaza plinth.
                        float baseY = seg.YBot;
                        float spanY = seg.YTop - baseY;
                        bool isWindowedThreshold = IsKitWindowedSegment(in seg);
                        if (!isWindowedThreshold)
                        {
                            if (!zoneIsKitCovered ||
                                rawSpanU < 0.05f ||
                                spanY < 0.05f ||
                                SegmentHasPreservedRenderTris(tile, in bh, z, zData, si))
                            {
                                continue;
                            }
                        }

                        var uSpan = ComputeSegmentKitUSpan(
                            in seg,
                            kitId,
                            z,
                            si,
                            topo.CornerQuoins,
                            zData.QuoinIndicesMin[si],
                            zData.QuoinIndicesMax[si],
                            zoneCount,
                            eligibleZoneMask,
                            targetZoneMask,
                            deferQuoinZoneMask);

                        float spanU = uSpan.EffectiveSpanU;
                        // Collapsed inset span: skip emitting kit pieces and preserve watertight RCGA wall underneath.
                        if (spanU < 0.20f)
                        {
                            continue;
                        }
                        // On short segments (< 1.25 m raw or inset), suppress protruding bays/balconies/canopies/cornices
                        // so kit geometry never overflows into adjacent corners or neighbors.
                        bool suppressProtrudingBays = rawSpanU < MinProtrudingBaySpanUM || spanU < MinProtrudingBaySpanUM;

                        var prof = catalog.ConstructiveProfiles[zData.ProfileIndices[si]];
                        bool hasWinOvr = topo.TryGetWinOverride((byte)z, (byte)si, out _);
                        bool isSolidFlank = !isWindowedThreshold || suppressProtrudingBays || (!hasWinOvr && prof.ProcWinCols == 0 && kitId != SionKitId.RonquozIndustrial);

                        bool segDecomp = zoneDecomp && (snapshot is not null
                            ? snapshot.HasSegmentDecomposedCells(buildingId, (byte)z, (byte)si)
                            : destruction!.HasSegmentDecomposedCells(buildingId, (byte)z, (byte)si));
                        SegmentCellGrid grid = segDecomp
                            ? SegmentCellGrid.ForSegment(in seg, in prof, hasWinOvr, catalog.GetSegmentVisYBot(in seg, terrain), allowProceduralWindows: isWindowedThreshold && !suppressProtrudingBays && kitId != SionKitId.RonquozIndustrial)
                            : default;

                        // Non-windowed fallback slivers and short < 1.25 m spans emit a single centered WallSolid
                        // covering the inset span so narrow patches never split across columns or overflow neighbors.
                        int nCols = (isWindowedThreshold && !suppressProtrudingBays) ? Math.Max(1, (int)MathF.Round(spanU / bayW)) : 1;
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
                        uint segHash = HashU32(bldgHash ^ ((uint)z * 19349663u) ^ ((uint)si * 83492791u));

                        // CRITICAL ground-story rule: segments tagged GroundEntry (or lowest exterior wall zone when legacy
                        // unflagged) get GroundShop on story == 0 so stepped hillside facades mount doors on every street step.
                        bool isGroundEntrySeg = isWindowedThreshold && !suppressProtrudingBays &&
                            ((prof.StructuralFlags & ConstructiveStructuralFlags.GroundEntry) != 0 ||
                            (!buildingHasAnyGroundEntryFlag && seg.YBot <= minExteriorWallY + 0.5f));
                        bool isTopStorySeg = isWindowedThreshold && !suppressProtrudingBays && seg.YTop >= maxExteriorWallY - 0.6f;
                        if (isTopStorySeg && !isSolidFlank)
                        {
                            topStoryWallSegs ??= new List<WallBaySegment>(8);
                            topStoryWallSegs.Add(seg);
                        }

                        List<OccludedSubSpan>? segPartialOcc = null;
                        if (partialOccludedSpans is not null)
                        {
                            partialOccludedSpans.TryGetValue(segKey, out segPartialOcc);
                        }

                        int tenantRunLen = (kitId == SionKitId.OldTownHeritage && nCols >= 4)
                            ? (2 + (int)(bldgHash & 1u))
                            : Math.Max(1, nCols);

                        bool segFullCoverage = true;
                        int segEmittedBays = 0;
                        float pilasterHalfW = GetCornerPilasterHalfWidthM(kitId);

                        for (int story = 0; story < nStories; story++)
                        {
                            float y0 = baseY + story * effStoryH;
                            float y1 = y0 + effStoryH;
                            bool isGroundStory = story == 0 && isGroundEntrySeg;
                            bool isTopStory = isTopStorySeg && story == nStories - 1;

                            // At inset ends (concave/reflex, acute < 65 deg, mixed concave+convex, or any story not
                            // fully covered vertically by an active CornerPilaster), seal the inset masonry strip with
                            // a recessed flush WallSolid return so masking the RCGA wall never opens a corner slit.
                            if (emitInstances)
                            {
                                bool minNeedsReturn = uSpan.MinInsetM > 0.02f &&
                                    (!uSpan.HasMinPilaster ||
                                     uSpan.MinInsetM > pilasterHalfW + 0.02f ||
                                     !IsStoryCoveredByActivePilaster(
                                         topo.CornerQuoins, zData.QuoinIndicesMin[si], y0, y1,
                                         zoneCount, eligibleZoneMask, targetZoneMask, deferQuoinZoneMask));
                                if (minNeedsReturn)
                                {
                                    float f0 = seg.UMin;
                                    float f1 = uSpan.UStart;
                                    if (!segDecomp || IsKitBayIntact(in seg, in grid, zData, si, buildingId, (byte)z, f0, f1, y0, y1, destruction, snapshot))
                                    {
                                        Vector3 fPos = seg.LocalToWorld(0.5f * (f0 + f1), y0, -0.04f);
                                        EmitInstance(kitId, SionKitPieceRole.WallSolid, new StagedKitInstance(
                                            fPos, yawRad, new Vector3((f1 - f0) / bayW, scaleY, 1f), customData));
                                    }
                                }
                                bool maxNeedsReturn = uSpan.MaxInsetM > 0.02f &&
                                    (!uSpan.HasMaxPilaster ||
                                     uSpan.MaxInsetM > pilasterHalfW + 0.02f ||
                                     !IsStoryCoveredByActivePilaster(
                                         topo.CornerQuoins, zData.QuoinIndicesMax[si], y0, y1,
                                         zoneCount, eligibleZoneMask, targetZoneMask, deferQuoinZoneMask));
                                if (maxNeedsReturn)
                                {
                                    float f0 = uSpan.UEnd;
                                    float f1 = seg.UMax;
                                    if (!segDecomp || IsKitBayIntact(in seg, in grid, zData, si, buildingId, (byte)z, f0, f1, y0, y1, destruction, snapshot))
                                    {
                                        Vector3 fPos = seg.LocalToWorld(0.5f * (f0 + f1), y0, -0.04f);
                                        EmitInstance(kitId, SionKitPieceRole.WallSolid, new StagedKitInstance(
                                            fPos, yawRad, new Vector3((f1 - f0) / bayW, scaleY, 1f), customData));
                                    }
                                }
                            }

                            for (int col = 0; col < nCols; col++)
                            {
                                float u0 = uSpan.UStart + col * colW;
                                float u1 = u0 + colW;

                                if (segPartialOcc is not null && IsBayOccluded(segPartialOcc, u0, u1, y0, y1))
                                {
                                    segFullCoverage = false;
                                    continue;
                                }

                                if (segDecomp && !IsKitBayIntact(
                                    in seg, in grid, zData, si, buildingId, (byte)z,
                                    u0, u1, y0, y1, destruction, snapshot))
                                {
                                    segFullCoverage = false;
                                    continue;
                                }

                                segEmittedBays++;
                                if (!emitInstances)
                                {
                                    continue;
                                }

                                bool nearConcaveCorner =
                                    (col == 0 && uSpan.MinCorner == KitCornerKind.Concave) ||
                                    (col == nCols - 1 && uSpan.MaxCorner == KitCornerKind.Concave);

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
                                    wallIndex ??= NearbyWallIndex.BuildForTile(catalog, tile.Tx, tile.Tz);
                                    isNarrowAlley = wallIndex.HasOpposingWallWithin(buildingId, pos, seg.N_Out, y0, y1, NarrowAlleyNoAwningClearWidthM);
                                }

                                if (isGroundStory && kitId == SionKitId.OldTownHeritage && !isSolidFlank)
                                {
                                    int tenantIdx = col / tenantRunLen;
                                    int tenantAwning = (int)(HashU32(bldgHash ^ ((uint)tenantIdx * 0x9E3779B9u) ^ ((uint)si * 0x85EBCA6Bu)) % 8u);
                                    var tenantCustom = nCols >= 4
                                        ? new Vector4(zoneR, wallPalG, SionKitCatalog.PackShutterAwningChannel(bldgShutterPal, tenantAwning), slotA)
                                        : customData;

                                    uint bayHash = HashU32(
                                        ((uint)buildingId * 73856093u) ^ ((uint)z * 19349663u) ^
                                        ((uint)si * 83492791u) ^ ((uint)col * 2246822519u));

                                    if (isNarrowAlley || nearConcaveCorner)
                                    {
                                        if ((col == 0 && nCols >= 3) || (bayHash % 100u) < 32u)
                                        {
                                            EmitInstance(kitId, SionKitPieceRole.WallSolid, new StagedKitInstance(pos, yawRad, new Vector3(scaleX, scaleY, 1f), tenantCustom));
                                        }
                                        else
                                        {
                                            EmitOptionalInstance(SionKitCatalog.OldTownGroundNoAwningKey, new StagedKitInstance(pos, yawRad, new Vector3(scaleX, scaleY, 1f), tenantCustom));
                                        }
                                        continue;
                                    }

                                    // Wide main streets (nCols >= 5, bldgArch % 3 == 0): emit 5.0m ground_arcade_colonnade spanning 2 columns
                                    if (nCols >= 5 && (bldgArch % 3u) == 0u && col > 0 && col + 1 < nCols - 1)
                                    {
                                        float uNext1 = u1 + colW;
                                        bool nextIntact = !segDecomp || IsKitBayIntact(
                                            in seg, in grid, zData, si, buildingId, (byte)z,
                                            u1, uNext1, y0, y1, destruction, snapshot);
                                        if (nextIntact)
                                        {
                                            Vector3 colPos = seg.LocalToWorld(u0 + colW, y0, 0f);
                                            bool nextNarrow = wallIndex is not null &&
                                                wallIndex.HasOpposingWallWithin(buildingId, colPos, seg.N_Out, y0, y1, NarrowAlleyNoAwningClearWidthM);
                                            if (!nextNarrow)
                                            {
                                                EmitOptionalInstance(
                                                    "oldtown_heritage_ground_arcade_colonnade",
                                                    new StagedKitInstance(colPos, yawRad, new Vector3(scaleX, scaleY, 1f), tenantCustom));
                                                col++;
                                                continue;
                                            }
                                        }
                                    }

                                    bool isCornerPier = nCols >= 6 && (col == 0 || col == nCols - 1) && (bldgHash % 5u) < 2u;
                                    uint tenantHash = HashU32(bldgHash ^ ((uint)tenantIdx * 2246822519u) ^ ((uint)si * 3266489917u));
                                    bool isTenantDivider = nCols >= 5 && col > 0 && (col % tenantRunLen) == 0 && (tenantHash % 3u) == 0u;
                                    if (isCornerPier || isTenantDivider)
                                    {
                                        EmitInstance(kitId, SionKitPieceRole.WallSolid, new StagedKitInstance(pos, yawRad, new Vector3(scaleX, scaleY, 1f), tenantCustom));
                                        continue;
                                    }

                                    uint tBucket = tenantHash % 10u;
                                    var tInst = new StagedKitInstance(pos, yawRad, new Vector3(scaleX, scaleY, 1f), tenantCustom);
                                    if (tBucket < 4u)
                                    {
                                        EmitInstance(kitId, SionKitPieceRole.GroundShop, in tInst);
                                    }
                                    else if (tBucket < 7u)
                                    {
                                        EmitOptionalInstance("oldtown_heritage_ground_rusticated_arch", in tInst);
                                    }
                                    else
                                    {
                                        EmitOptionalInstance(SionKitCatalog.OldTownGroundNoAwningKey, in tInst);
                                    }
                                    continue;
                                }

                                if (kitId == SionKitId.RonquozIndustrial && !isSolidFlank)
                                {
                                    var rInst = new StagedKitInstance(pos, yawRad, new Vector3(scaleX, scaleY, 1f), customData);
                                    if (isGroundStory)
                                    {
                                        if (nearConcaveCorner)
                                        {
                                            EmitInstance(kitId, SionKitPieceRole.WallSolid, in rInst);
                                            continue;
                                        }
                                        if (nCols >= 3 && col == 0)
                                        {
                                            EmitOptionalInstance("ronquoz_industrial_office_entry", in rInst);
                                            continue;
                                        }
                                        if (nCols >= 3 && (col == nCols / 2 || (nCols >= 5 && col == nCols / 2 - 1)))
                                        {
                                            EmitOptionalInstance("ronquoz_industrial_loading_canopy", in rInst);
                                            continue;
                                        }
                                        uint rMod = HashU32(((uint)buildingId * 73856093u) ^ ((uint)z * 19349663u) ^ ((uint)si * 83492791u) ^ ((uint)col * 2246822519u)) % 100u;
                                        EmitInstance(kitId, rMod < 55u ? SionKitPieceRole.WallSolid : SionKitPieceRole.GroundShop, in rInst);
                                        continue;
                                    }
                                    if (isTopStory && (segHash % 5u) < 3u)
                                    {
                                        EmitOptionalInstance("ronquoz_industrial_clerestory_bay", in rInst);
                                        continue;
                                    }
                                }

                                SionKitPieceRole role = ChooseBayRole(
                                    kitId, bm.MicroZone, buildingId, z, si, story, col,
                                    isGroundStory, isSolidFlank, isNarrowAlley, nCols, nStories, spanU);

                                // Never emit deeply protruding balconies or shopfront canopies right into a concave corner.
                                if (nearConcaveCorner)
                                {
                                    if (role == SionKitPieceRole.WallBalcony)
                                    {
                                        role = kitId == SionKitId.OldTownHeritage
                                            ? SionKitPieceRole.WallWindowA
                                            : SionKitPieceRole.WallWindowB;
                                    }
                                    else if (role == SionKitPieceRole.GroundShop && kitId != SionKitId.VissigenConcrete)
                                    {
                                        role = SionKitPieceRole.WallSolid;
                                    }
                                }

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

                                if (role == SionKitPieceRole.WallBalcony && kitId == SionKitId.OldTownHeritage)
                                {
                                    uint jHash = HashU32(
                                        ((uint)buildingId * 73856093u) ^ ((uint)z * 19349663u) ^
                                        ((uint)si * 83492791u) ^ ((uint)story * 2654435761u) ^ ((uint)col * 2246822519u));
                                    if ((jHash % 100u) < 40u)
                                    {
                                        EmitOptionalInstance("oldtown_heritage_wall_juliette_balcony", in inst);
                                        continue;
                                    }
                                }

                                EmitInstance(kitId, role, in inst);
                            }
                        }

                        if (segFullCoverage && segEmittedBays > 0 && coveredSegments is not null)
                        {
                            coveredSegments.Add(PackCoveredSegmentKey(buildingId, (byte)z, (ushort)si));
                        }

                        if (!emitInstances)
                        {
                            continue;
                        }

                        // Cornice / Eave along top story eaves: ONLY emit when the supporting top-story wall bay
                        // directly underneath is also intact and unoccluded (never leave floating eave beams),
                        // and tile strictly inside [UStart, UEnd] matching the inset WallBays beneath it.
                        if (isTopStorySeg)
                        {
                            float corniceY = seg.YTop - 0.10f;
                            float topStoryY0 = baseY + (nStories - 1) * effStoryH;
                            float topStoryY1 = topStoryY0 + effStoryH;
                            bool useTimberBracket = (kitId == SionKitId.OldTownHeritage || bm.MicroZone == CgaMicroZone.Clavau) &&
                                                    ((segHash & 1u) == 0u);
                            for (int col = 0; col < nCols; col++)
                            {
                                float u0 = uSpan.UStart + col * colW;
                                float u1 = u0 + colW;
                                if (segPartialOcc is not null && IsBayOccluded(segPartialOcc, u0, u1, topStoryY0, topStoryY1))
                                {
                                    continue;
                                }
                                if (segDecomp && (!IsKitBayIntact(
                                        in seg, in grid, zData, si, buildingId, (byte)z,
                                        u0, u1, topStoryY0, topStoryY1, destruction, snapshot) ||
                                    !IsKitStructuralSpanIntact(
                                        in seg, in grid, zData, si, buildingId, (byte)z,
                                        u0, u1, topStoryY0, topStoryY1, destruction, snapshot)))
                                {
                                    continue;
                                }

                                Vector3 pos = seg.LocalToWorld(0.5f * (u0 + u1), corniceY, 0f);
                                var eaveInst = new StagedKitInstance(
                                    pos,
                                    yawRad,
                                    new Vector3(scaleX, 1f, 1f),
                                    customData);
                                if (useTimberBracket)
                                {
                                    EmitOptionalInstance("oldtown_heritage_eave_timber_bracket", in eaveInst);
                                }
                                else
                                {
                                    EmitInstance(kitId, SionKitPieceRole.CorniceEave, in eaveInst);
                                }
                            }
                        }
                    }
                }

                if (!emitInstances)
                {
                    return;
                }

                StageRoofAccessories(
                    tile, bi, in bm, kitId, buildingId, zones, zoneCount, targetZoneMask,
                    topStoryWallSegs, firstResolvedWallPal, isCivic, firstFacadeStyle, shutterAwningB, slotA,
                    EmitOptionalInstance);

                // Corner pilasters ONLY at exterior convex corners with interior angle >= 65 deg
                // (never on concave/reflex inner corners or ultra-acute < 65 deg corners).
                var quoins = topo.CornerQuoins;
                if (quoins.Length > 0)
                {
                    float defaultWallG = ConstructiveKitCatalog.PackPaletteColorG(firstResolvedWallPal, hasWindows: isCivic, firstFacadeStyle);
                    for (int qi = 0; qi < quoins.Length; qi++)
                    {
                        ref readonly var qn = ref quoins[qi];
                        if (!IsQuoinPilasterActive(quoins, qi, zoneCount, eligibleZoneMask, targetZoneMask, deferQuoinZoneMask))
                        {
                            continue;
                        }

                        float qSpanY = qn.YTop - qn.YBot;
                        bool aValid = qn.ZoneA < zoneCount && (eligibleZoneMask & (1UL << qn.ZoneA)) != 0UL && (targetZoneMask & (1UL << qn.ZoneA)) != 0UL;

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
                SionKitId.ModernCommercial => (h & 1u) == 0 ? (byte)24 : (byte)8,
                SionKitId.RonquozIndustrial => (h & 1u) == 0 ? (byte)20 : (byte)9,
                _ => (byte)14,
            };
        }

        private delegate void OptionalInstanceEmitter(string variantKey, in StagedKitInstance inst);

        private readonly record struct CandSeg(
            int Key,
            WallBaySegment Seg,
            bool IsGroundEntry,
            bool HasWin);

        private readonly record struct OccludedSubSpan(
            float U0,
            float U1,
            float Y0,
            float Y1);

        public static bool SegmentHasPreservedRenderTris(
            RcgaTileGeometry tile,
            in RcgaBuildingHeader bh,
            int zoneIndex,
            SionCityCatalog.FortressWallZoneData zData,
            int segIndex)
        {
            int iCnt = tile.Slices[bh.FirstZoneSliceIndex + zoneIndex].RenderIndexCount;
            if (iCnt < 3 || zData.RenderTriSegIndex.Length != iCnt / 3)
            {
                return false;
            }
            var map = zData.RenderTriSegIndex;
            for (int t = 0; t < map.Length; t++)
            {
                if (map[t] == segIndex)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsBayOccluded(List<OccludedSubSpan> spans, float u0, float u1, float y0, float y1)
        {
            float bayU = u1 - u0;
            float bayY = y1 - y0;
            if (bayU <= 1e-4f || bayY <= 1e-4f)
            {
                return false;
            }
            for (int i = 0; i < spans.Count; i++)
            {
                var s = spans[i];
                float uCov = MathF.Min(u1, s.U1) - MathF.Max(u0, s.U0);
                if (uCov < 0.85f * bayU)
                {
                    continue;
                }
                float yCov = MathF.Min(y1, s.Y1) - MathF.Max(y0, s.Y0);
                if (yCov >= 0.80f * bayY)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Suppress inner occluded segments when a building has overlapping parallel/coplanar WallBays
        /// (e.g. step-back tier closure walls sitting &lt; 0.55 m behind an exterior GroundEntry arcade).
        /// Only drops an entire segment when >= 85% of its U span and >= 80% of its Y height are covered;
        /// partial overlaps suppress only the overlapped bays instead of deleting the entire wall.
        /// </summary>
        private static HashSet<int>? FindOccludedInnerSegments(
            SionCityCatalog catalog,
            ushort buildingId,
            in ConstructiveBuildingTopology topo,
            int zoneCount,
            ulong eligibleZoneMask,
            ulong collapsedMask,
            bool buildingHasAnyGroundEntryFlag,
            float minExteriorWallY,
            out Dictionary<int, List<OccludedSubSpan>>? partialOccludedSpans)
        {
            partialOccludedSpans = null;
            var cands = new List<CandSeg>(32);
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
                for (int si = 0; si < zData.Segments.Length; si++)
                {
                    ref readonly var seg = ref zData.Segments[si];
                    if (!IsKitWindowedSegment(in seg))
                    {
                        continue;
                    }
                    var prof = catalog.ConstructiveProfiles[zData.ProfileIndices[si]];
                    bool isGroundEntry = (prof.StructuralFlags & ConstructiveStructuralFlags.GroundEntry) != 0 ||
                        (!buildingHasAnyGroundEntryFlag && seg.YBot <= minExteriorWallY + 0.5f);
                    bool hasWin = topo.TryGetWinOverride((byte)z, (byte)si, out _) || prof.ProcWinCols > 0;
                    cands.Add(new CandSeg((z << 8) | si, seg, isGroundEntry, hasWin));
                }
            }

            if (cands.Count < 2)
            {
                return null;
            }

            HashSet<int>? occluded = null;
            for (int i = 0; i < cands.Count; i++)
            {
                var a = cands[i];
                Vector3 midA = a.Seg.LocalToWorld(0.5f * (a.Seg.UMin + a.Seg.UMax), 0.5f * (a.Seg.YBot + a.Seg.YTop), 0f);
                for (int j = i + 1; j < cands.Count; j++)
                {
                    var b = cands[j];
                    if (Vector3.Dot(a.Seg.N_Out, b.Seg.N_Out) <= 0.85f)
                    {
                        continue;
                    }

                    float yOverlap = MathF.Min(a.Seg.YTop, b.Seg.YTop) - MathF.Max(a.Seg.YBot, b.Seg.YBot);
                    if (yOverlap <= 0.50f)
                    {
                        continue;
                    }

                    Vector3 midB = b.Seg.LocalToWorld(0.5f * (b.Seg.UMin + b.Seg.UMax), 0.5f * (b.Seg.YBot + b.Seg.YTop), 0f);
                    float dB_on_A = Vector3.Dot(midB, a.Seg.N_Out) - a.Seg.PlaneD;
                    float dA_on_B = Vector3.Dot(midA, b.Seg.N_Out) - b.Seg.PlaneD;
                    if (MathF.Abs(dB_on_A) >= 0.55f || MathF.Abs(dA_on_B) >= 0.55f)
                    {
                        continue;
                    }

                    Vector3 bP0 = b.Seg.LocalToWorld(b.Seg.UMin, 0f, 0f);
                    Vector3 bP1 = b.Seg.LocalToWorld(b.Seg.UMax, 0f, 0f);
                    float ub0 = Vector3.Dot(bP0, a.Seg.T_U);
                    float ub1 = Vector3.Dot(bP1, a.Seg.T_U);
                    float uOverlap = MathF.Min(a.Seg.UMax, MathF.Max(ub0, ub1)) - MathF.Max(a.Seg.UMin, MathF.Min(ub0, ub1));
                    if (uOverlap <= 0.50f)
                    {
                        continue;
                    }

                    // Positive relOut => A sits outward in front of B (so B is inner/occluded).
                    float relOut = 0.5f * (dA_on_B - dB_on_A);
                    bool dropB;
                    if (relOut > 0.03f)
                    {
                        dropB = true;
                    }
                    else if (relOut < -0.03f)
                    {
                        dropB = false;
                    }
                    else if (a.IsGroundEntry != b.IsGroundEntry)
                    {
                        dropB = a.IsGroundEntry;
                    }
                    else if (relOut > 0.002f)
                    {
                        dropB = true;
                    }
                    else if (relOut < -0.002f)
                    {
                        dropB = false;
                    }
                    else if (a.HasWin != b.HasWin)
                    {
                        dropB = a.HasWin;
                    }
                    else
                    {
                        float spanA = a.Seg.UMax - a.Seg.UMin;
                        float spanB = b.Seg.UMax - b.Seg.UMin;
                        dropB = spanA >= spanB;
                    }

                    var inner = dropB ? b : a;
                    var outer = dropB ? a : b;
                    float innerSpanU = inner.Seg.UMax - inner.Seg.UMin;
                    float innerSpanY = inner.Seg.YTop - inner.Seg.YBot;

                    if (uOverlap >= 0.85f * innerSpanU && yOverlap >= 0.80f * innerSpanY)
                    {
                        occluded ??= new HashSet<int>();
                        occluded.Add(inner.Key);
                    }
                    else
                    {
                        Vector3 oP0 = outer.Seg.LocalToWorld(outer.Seg.UMin, 0f, 0f);
                        Vector3 oP1 = outer.Seg.LocalToWorld(outer.Seg.UMax, 0f, 0f);
                        float ou0 = Vector3.Dot(oP0, inner.Seg.T_U);
                        float ou1 = Vector3.Dot(oP1, inner.Seg.T_U);
                        float occU0 = MathF.Max(inner.Seg.UMin, MathF.Min(ou0, ou1));
                        float occU1 = MathF.Min(inner.Seg.UMax, MathF.Max(ou0, ou1));
                        float occY0 = MathF.Max(inner.Seg.YBot, outer.Seg.YBot);
                        float occY1 = MathF.Min(inner.Seg.YTop, outer.Seg.YTop);
                        if (occU1 > occU0 + 0.05f && occY1 > occY0 + 0.05f)
                        {
                            partialOccludedSpans ??= new Dictionary<int, List<OccludedSubSpan>>();
                            if (!partialOccludedSpans.TryGetValue(inner.Key, out var list))
                            {
                                list = new List<OccludedSubSpan>(2);
                                partialOccludedSpans[inner.Key] = list;
                            }
                            list.Add(new OccludedSubSpan(occU0, occU1, occY0, occY1));
                        }
                    }
                }
            }
            return occluded;
        }

        private static void StageRoofAccessories(
            RcgaTileGeometry tile,
            int bi,
            in CgaBuildingMeta bm,
            SionKitId kitId,
            ushort buildingId,
            ReadOnlySpan<CgaZoneMeta> zones,
            int zoneCount,
            ulong targetZoneMask,
            List<WallBaySegment>? topStoryWallSegs,
            byte wallPal,
            bool isCivic,
            ConstructiveFacadeStyle facadeStyle,
            float shutterAwningB,
            float slotA,
            OptionalInstanceEmitter emitOptional)
        {
            bool isPitchedKit = kitId is SionKitId.OldTownHeritage or SionKitId.SwissCrepis;
            bool isFlatKit = kitId is SionKitId.RonquozIndustrial or SionKitId.ModernCommercial or SionKitId.VissigenConcrete;
            if (!isPitchedKit && !isFlatKit)
            {
                return;
            }

            ref readonly var bh = ref tile.Buildings[bi];
            int sliceBase = bh.FirstZoneSliceIndex;
            int firstRoofIdx = -1;
            for (int z = 0; z < zoneCount; z++)
            {
                if (zones[z].Kind == CgaZoneKind.RoofSegment && (targetZoneMask & (1UL << z)) != 0UL)
                {
                    firstRoofIdx = z;
                    break;
                }
            }
            if (firstRoofIdx < 0)
            {
                return;
            }

            var unpacked = tile.GetOrBuildUnpackedRenderTile();
            int bldgVBase = unpacked.BldgVertOffsets[bi];
            int[] zoneIdxOffsets = new int[zoneCount];
            int curIdx = unpacked.BldgIdxOffsets[bi];
            for (int z = 0; z < zoneCount; z++)
            {
                zoneIdxOffsets[z] = curIdx;
                curIdx += tile.Slices[sliceBase + z].RenderIndexCount;
            }

            uint bldgHash = HashU32(((uint)buildingId * 0x9E3779B9u) ^ ((uint)bm.MicroZone * 0x85EBCA6Bu) ^ 0x517CC1B7u);
            float wallPalG = ConstructiveKitCatalog.PackPaletteColorG(wallPal, hasWindows: isCivic, facadeStyle);

            if (isPitchedKit)
            {
                bool wantDormers = (bldgHash % 100u) < 65u && topStoryWallSegs is { Count: > 0 };
                int bestChimneyZone = -1;
                float bestChimneyScore = -1f;
                var pitchedZones = new List<int>(4);

                for (int z = firstRoofIdx; z < zoneCount; z++)
                {
                    if (zones[z].Kind != CgaZoneKind.RoofSegment || (targetZoneMask & (1UL << z)) == 0UL)
                    {
                        continue;
                    }
                    ref readonly var zc = ref zones[z];
                    float dx = zc.BoundsMax.X - zc.BoundsMin.X;
                    float dy = zc.BoundsMax.Y - zc.BoundsMin.Y;
                    float dz = zc.BoundsMax.Z - zc.BoundsMin.Z;
                    if (dy < 1.4f || MathF.Max(dx, dz) < 7.0f)
                    {
                        continue;
                    }
                    if (tile.Slices[sliceBase + z].RenderIndexCount < 3)
                    {
                        continue;
                    }
                    pitchedZones.Add(z);
                    float score = dx * dz + dy * 4f;
                    if (score > bestChimneyScore)
                    {
                        bestChimneyScore = score;
                        bestChimneyZone = z;
                    }
                }

                if (pitchedZones.Count == 0)
                {
                    return;
                }

                if (wantDormers && topStoryWallSegs is not null)
                {
                    topStoryWallSegs.Sort(static (a, b) => (b.UMax - b.UMin).CompareTo(a.UMax - a.UMin));
                    int maxFacades = topStoryWallSegs.Count >= 2 ? 2 : 1;
                    for (int fi = 0; fi < maxFacades; fi++)
                    {
                        var seg = topStoryWallSegs[fi];
                        float spanU = seg.UMax - seg.UMin;
                        if (spanU < 7.0f)
                        {
                            continue;
                        }
                        int maxDormers = Math.Clamp((int)MathF.Floor((spanU - 2.0f) / 5.0f), 1, 4);
                        if (maxDormers > 1 && spanU < 11.0f)
                        {
                            maxDormers = 1;
                        }
                        float stepU = (spanU - 3.0f) / Math.Max(1, maxDormers);
                        float yawRad = MathF.Atan2(seg.N_Out.X, seg.N_Out.Z);

                        for (int di = 0; di < maxDormers; di++)
                        {
                            float u = maxDormers == 1
                                ? 0.5f * (seg.UMin + seg.UMax)
                                : (seg.UMin + 1.5f + (di + 0.5f) * stepU);
                            Vector3 probe = seg.LocalToWorld(u, 0f, -1.2f);
                            int hitZone = -1;
                            float hitY = float.NegativeInfinity;
                            for (int pi = 0; pi < pitchedZones.Count; pi++)
                            {
                                int rz = pitchedZones[pi];
                                ref readonly var rzm = ref zones[rz];
                                if (probe.X < rzm.BoundsMin.X - 0.25f || probe.X > rzm.BoundsMax.X + 0.25f ||
                                    probe.Z < rzm.BoundsMin.Z - 0.25f || probe.Z > rzm.BoundsMax.Z + 0.25f)
                                {
                                    continue;
                                }
                                int iCnt = tile.Slices[sliceBase + rz].RenderIndexCount;
                                if (TrySampleRoofSurfaceY(unpacked, bldgVBase, zoneIdxOffsets[rz], iCnt, probe.X, probe.Z, out float sy) &&
                                    sy > hitY)
                                {
                                    hitY = sy;
                                    hitZone = rz;
                                }
                            }
                            if (hitZone >= 0 && hitY >= seg.YTop - 0.25f && hitY <= zones[hitZone].BoundsMax.Y - 0.65f)
                            {
                                var dCustom = new Vector4(Math.Clamp(hitZone, 0, 63) / 255f, wallPalG, shutterAwningB, slotA);
                                emitOptional("oldtown_heritage_roof_dormer_lucarne", new StagedKitInstance(
                                    new Vector3(probe.X, hitY, probe.Z),
                                    yawRad,
                                    Vector3.One,
                                    dCustom));
                            }
                        }
                    }
                }

                if (bestChimneyZone >= 0)
                {
                    ref readonly var czm = ref zones[bestChimneyZone];
                    int cICnt = tile.Slices[sliceBase + bestChimneyZone].RenderIndexCount;
                    float dx = czm.BoundsMax.X - czm.BoundsMin.X;
                    float dz = czm.BoundsMax.Z - czm.BoundsMin.Z;
                    int nChimneys = MathF.Max(dx, dz) >= 14.0f ? 2 : 1;
                    if (TryFindRidgeAnchor(unpacked, bldgVBase, zoneIdxOffsets[bestChimneyZone], cICnt, out Vector3 ridgePt, out float ridgeYaw))
                    {
                        var cCustom = new Vector4(Math.Clamp(bestChimneyZone, 0, 63) / 255f, wallPalG, shutterAwningB, slotA);
                        float cDirX = MathF.Cos(ridgeYaw);
                        float cDirZ = -MathF.Sin(ridgeYaw);
                        for (int ci = 0; ci < nChimneys; ci++)
                        {
                            float offM = nChimneys == 1 ? 0f : (ci == 0 ? -3.0f : 3.0f);
                            float px = ridgePt.X + cDirX * offM;
                            float pz = ridgePt.Z + cDirZ * offM;
                            if (TrySampleRoofSurfaceY(unpacked, bldgVBase, zoneIdxOffsets[bestChimneyZone], cICnt, px, pz, out float cy) &&
                                cy >= czm.BoundsMin.Y + 0.5f)
                            {
                                emitOptional("oldtown_heritage_roof_chimney_valais", new StagedKitInstance(
                                    new Vector3(px, cy - 0.05f, pz),
                                    ridgeYaw,
                                    Vector3.One,
                                    cCustom));
                            }
                            else if (ci == 0)
                            {
                                emitOptional("oldtown_heritage_roof_chimney_valais", new StagedKitInstance(
                                    new Vector3(ridgePt.X, ridgePt.Y - 0.05f, ridgePt.Z),
                                    ridgeYaw,
                                    Vector3.One,
                                    cCustom));
                            }
                        }
                    }
                }
                return;
            }

            // Flat roofs (RonquozIndustrial, ModernCommercial, VissigenConcrete)
            for (int z = firstRoofIdx; z < zoneCount; z++)
            {
                if (zones[z].Kind != CgaZoneKind.RoofSegment || (targetZoneMask & (1UL << z)) == 0UL)
                {
                    continue;
                }
                ref readonly var zc = ref zones[z];
                float dx = zc.BoundsMax.X - zc.BoundsMin.X;
                float dy = zc.BoundsMax.Y - zc.BoundsMin.Y;
                float dz = zc.BoundsMax.Z - zc.BoundsMin.Z;
                float area = dx * dz;
                if (dy > 1.2f || area < 60f || dx < 7.5f || dz < 6.5f)
                {
                    continue;
                }
                int iCnt = tile.Slices[sliceBase + z].RenderIndexCount;
                if (iCnt < 3)
                {
                    continue;
                }

                int nHvac = area >= 600f ? 3 : (area >= 220f ? 2 : 1);
                bool alignAlongX = dx >= dz;
                float yawH = alignAlongX ? 0f : MathF.PI * 0.5f;
                float halfFootX = alignAlongX ? 2.48f : 1.78f;
                float halfFootZ = alignAlongX ? 1.78f : 2.48f;
                float xMin = zc.BoundsMin.X + 2.5f;
                float xMax = zc.BoundsMax.X - 2.5f;
                float zMin = zc.BoundsMin.Z + 2.5f;
                float zMax = zc.BoundsMax.Z - 2.5f;
                if (xMax <= xMin + 0.1f || zMax <= zMin + 0.1f)
                {
                    continue;
                }

                float cx = 0.5f * (xMin + xMax);
                float cz = 0.5f * (zMin + zMax);
                float roofTopY = zc.BoundsMax.Y;
                var hCustom = new Vector4(Math.Clamp(z, 0, 63) / 255f, wallPalG, shutterAwningB, slotA);

                for (int hi = 0; hi < nHvac; hi++)
                {
                    float frac = nHvac == 1 ? 0.5f : (0.25f + 0.5f * (hi / (float)(nHvac - 1)));
                    float px = alignAlongX ? (xMin + (xMax - xMin) * frac) : cx;
                    float pz = alignAlongX ? cz : (zMin + (zMax - zMin) * frac);

                    bool supported =
                        TrySampleRoofSurfaceY(unpacked, bldgVBase, zoneIdxOffsets[z], iCnt, px, pz, out float yc) &&
                        MathF.Abs(yc - roofTopY) <= 0.30f &&
                        TrySampleRoofSurfaceY(unpacked, bldgVBase, zoneIdxOffsets[z], iCnt, px - halfFootX * 0.85f, pz - halfFootZ * 0.85f, out float y00) &&
                        MathF.Abs(y00 - roofTopY) <= 0.30f &&
                        TrySampleRoofSurfaceY(unpacked, bldgVBase, zoneIdxOffsets[z], iCnt, px + halfFootX * 0.85f, pz - halfFootZ * 0.85f, out float y10) &&
                        MathF.Abs(y10 - roofTopY) <= 0.30f &&
                        TrySampleRoofSurfaceY(unpacked, bldgVBase, zoneIdxOffsets[z], iCnt, px - halfFootX * 0.85f, pz + halfFootZ * 0.85f, out float y01) &&
                        MathF.Abs(y01 - roofTopY) <= 0.30f &&
                        TrySampleRoofSurfaceY(unpacked, bldgVBase, zoneIdxOffsets[z], iCnt, px + halfFootX * 0.85f, pz + halfFootZ * 0.85f, out float y11) &&
                        MathF.Abs(y11 - roofTopY) <= 0.30f;

                    if (supported)
                    {
                        emitOptional("ronquoz_industrial_roof_hvac", new StagedKitInstance(
                            new Vector3(px, yc - 0.05f, pz),
                            yawH,
                            Vector3.One,
                            hCustom));
                    }
                }
            }
        }

        private static bool TrySampleRoofSurfaceY(
            UnpackedRcgaRenderTile unpacked,
            int bldgVBase,
            int zIdxOffset,
            int zIdxCount,
            float px,
            float pz,
            out float hitY)
        {
            hitY = float.NegativeInfinity;
            bool hit = false;
            var pos = unpacked.Positions;
            var idx = unpacked.CwBldgRelativeIndices;
            for (int ii = 0; ii + 2 < zIdxCount; ii += 3)
            {
                Vector3 a = pos[bldgVBase + idx[zIdxOffset + ii]];
                Vector3 b = pos[bldgVBase + idx[zIdxOffset + ii + 1]];
                Vector3 c = pos[bldgVBase + idx[zIdxOffset + ii + 2]];

                // Only test upward-facing roof planes (CW front-face: cross(c - a, b - a) points outward/up)
                Vector3 cr = Vector3.Cross(c - a, b - a);
                float lenSq = cr.LengthSquared();
                if (lenSq < 1e-8f || cr.Y <= 0.15f * MathF.Sqrt(lenSq))
                {
                    continue;
                }

                float minX = MathF.Min(a.X, MathF.Min(b.X, c.X)) - 0.05f;
                float maxX = MathF.Max(a.X, MathF.Max(b.X, c.X)) + 0.05f;
                float minZ = MathF.Min(a.Z, MathF.Min(b.Z, c.Z)) - 0.05f;
                float maxZ = MathF.Max(a.Z, MathF.Max(b.Z, c.Z)) + 0.05f;
                if (px < minX || px > maxX || pz < minZ || pz > maxZ)
                {
                    continue;
                }

                float v0x = b.X - a.X;
                float v0z = b.Z - a.Z;
                float v1x = c.X - a.X;
                float v1z = c.Z - a.Z;
                float den = v0x * v1z - v0z * v1x;
                if (MathF.Abs(den) < 1e-8f)
                {
                    continue;
                }
                float dx = px - a.X;
                float dz = pz - a.Z;
                float u = (dx * v1z - dz * v1x) / den;
                float v = (v0x * dz - v0z * dx) / den;
                if (u >= -0.01f && v >= -0.01f && u + v <= 1.01f)
                {
                    float y = a.Y + u * (b.Y - a.Y) + v * (c.Y - a.Y);
                    if (!hit || y > hitY)
                    {
                        hitY = y;
                        hit = true;
                    }
                }
            }
            return hit;
        }

        private static bool TryFindRidgeAnchor(
            UnpackedRcgaRenderTile unpacked,
            int bldgVBase,
            int zIdxOffset,
            int zIdxCount,
            out Vector3 ridgePt,
            out float ridgeYaw)
        {
            ridgePt = Vector3.Zero;
            ridgeYaw = 0f;
            float maxY = float.NegativeInfinity;
            var pos = unpacked.Positions;
            var idx = unpacked.CwBldgRelativeIndices;
            for (int ii = 0; ii + 2 < zIdxCount; ii += 3)
            {
                Vector3 a = pos[bldgVBase + idx[zIdxOffset + ii]];
                Vector3 b = pos[bldgVBase + idx[zIdxOffset + ii + 1]];
                Vector3 c = pos[bldgVBase + idx[zIdxOffset + ii + 2]];
                Vector3 cr = Vector3.Cross(c - a, b - a);
                float lenSq = cr.LengthSquared();
                if (lenSq < 1e-8f || cr.Y <= 0.15f * MathF.Sqrt(lenSq))
                {
                    continue;
                }
                float triMax = MathF.Max(a.Y, MathF.Max(b.Y, c.Y));
                if (triMax > maxY)
                {
                    maxY = triMax;
                }
            }
            if (!float.IsFinite(maxY))
            {
                return false;
            }

            Vector3 sum = Vector3.Zero;
            int cnt = 0;
            float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
            float minZ = float.PositiveInfinity, maxZ = float.NegativeInfinity;
            for (int ii = 0; ii < zIdxCount; ii++)
            {
                Vector3 p = pos[bldgVBase + idx[zIdxOffset + ii]];
                if (p.Y >= maxY - 0.35f)
                {
                    sum += p;
                    cnt++;
                    if (p.X < minX) minX = p.X;
                    if (p.X > maxX) maxX = p.X;
                    if (p.Z < minZ) minZ = p.Z;
                    if (p.Z > maxZ) maxZ = p.Z;
                }
            }
            if (cnt == 0)
            {
                return false;
            }
            ridgePt = sum / cnt;
            ridgeYaw = (maxX - minX) >= (maxZ - minZ) ? 0f : MathF.PI * 0.5f;
            return true;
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
                else if (kitId == SionKitId.ModernCommercial)
                {
                    if (nCols >= 8 && (col == 0 || col == nCols - 1) && (bldgHash % 3u) == 0u)
                    {
                        return SionKitPieceRole.WallSolid;
                    }
                    return SionKitPieceRole.GroundShop;
                }
                else if (kitId == SionKitId.SwissCrepis && nCols >= 5 && (col == 0 || col == nCols - 1) && (segHash % 3u) == 0u)
                {
                    return SionKitPieceRole.WallSolid;
                }
                return SionKitPieceRole.GroundShop;
            }

            if (kitId == SionKitId.RonquozIndustrial)
            {
                if (mod < 48u) return SionKitPieceRole.WallWindowA;
                if (mod < 82u) return SionKitPieceRole.WallWindowB;
                return SionKitPieceRole.WallSolid;
            }

            bool isEdgeCol = (col == 0 || col == nCols - 1);
            bool canBalcony = nCols >= 2 && (!isEdgeCol || nCols == 2);
            SionKitPieceRole primaryWin = winStyle == 0u ? SionKitPieceRole.WallWindowA : SionKitPieceRole.WallWindowB;
            SionKitPieceRole altWin = winStyle == 0u ? SionKitPieceRole.WallWindowB : SionKitPieceRole.WallWindowA;

            if (kitId == SionKitId.ModernCommercial)
            {
                switch (bldgArch)
                {
                    case 0u:
                        // Full curtain-glass tower with curved balconies on upper corner-adjacent bays
                        if (canBalcony && story >= 1 && (col & 1) == 1 && mod < 45u)
                            return SionKitPieceRole.WallBalcony;
                        return SionKitPieceRole.WallWindowA;
                    case 1u:
                        // Precast concrete grid with alternating curtain-glass bays
                        return (col & 1) == 0 ? SionKitPieceRole.WallWindowB : SionKitPieceRole.WallWindowA;
                    case 2u:
                        // Floor-banded commercial office: curtain glass lower, precast upper
                        if (canBalcony && story == 1 && mod < 40u)
                            return SionKitPieceRole.WallBalcony;
                        return story <= 1 ? SionKitPieceRole.WallWindowA : SionKitPieceRole.WallWindowB;
                    case 3u:
                        // Executive curved-balcony apartment/hotel facade
                        if (canBalcony && story >= 1 && (col == 1 || col == nCols - 2 || mod < 35u))
                            return SionKitPieceRole.WallBalcony;
                        return primaryWin;
                    default:
                        if (canBalcony && story >= 2 && mod < 18u)
                            return SionKitPieceRole.WallBalcony;
                        return mod < 58u ? primaryWin : altWin;
                }
            }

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

        // ====================================================================
        // Cut 2 (city-kit-clod-stream): Flat deterministic CityKit CLOD batch
        // ====================================================================

        public const byte CityKitFlagFlatWallRole = 1;

        public readonly record struct CityKitBayInstance(
            Vector3 Position,
            float YawRad,
            float ScaleX,
            float ScaleY,
            Vector4 CustomData,
            string RelativeGlbPath,
            ushort BuildingId,
            byte ZoneIndex,
            byte LocalSlot,
            byte Flags);

        public sealed class CityKitBatch
        {
            public CityKitBatch(
                CityKitBayInstance[] bays,
                int[] buildingBayStart,
                int[] buildingBayCount,
                int nonEmptyTileCount)
            {
                Bays = bays;
                BuildingBayStart = buildingBayStart;
                BuildingBayCount = buildingBayCount;
                NonEmptyTileCount = nonEmptyTileCount;
            }

            public CityKitBayInstance[] Bays { get; }
            public int[] BuildingBayStart { get; }
            public int[] BuildingBayCount { get; }
            public int NonEmptyTileCount { get; }
        }

        private static readonly string[] CoreSlotRelPaths = BuildCoreSlotRelPaths();
        private static readonly byte[] CoreSlotFlags = BuildCoreSlotFlags();
        private static readonly Dictionary<string, (string RelPath, byte Flags)> OptionalVariantInfo = BuildOptionalVariantInfo();

        private static string[] BuildCoreSlotRelPaths()
        {
            var arr = new string[SionKitCatalog.TotalSlotCount];
            for (int k = 0; k < SionKitCatalog.KitCount; k++)
            {
                for (int r = 0; r < SionKitCatalog.RoleCount; r++)
                {
                    arr[SionKitCatalog.SlotIndex((SionKitId)k, (SionKitPieceRole)r)] =
                        SionKitCatalog.GetRelativeGlbPath((SionKitId)k, (SionKitPieceRole)r);
                }
            }
            return arr;
        }

        private static byte[] BuildCoreSlotFlags()
        {
            var arr = new byte[SionKitCatalog.TotalSlotCount];
            for (int k = 0; k < SionKitCatalog.KitCount; k++)
            {
                for (int r = 0; r < SionKitCatalog.RoleCount; r++)
                {
                    var role = (SionKitPieceRole)r;
                    bool flat = role != SionKitPieceRole.CornerPilaster && role != SionKitPieceRole.CorniceEave;
                    arr[SionKitCatalog.SlotIndex((SionKitId)k, role)] = flat ? CityKitFlagFlatWallRole : (byte)0;
                }
            }
            return arr;
        }

        private static Dictionary<string, (string RelPath, byte Flags)> BuildOptionalVariantInfo()
        {
            var dict = new Dictionary<string, (string, byte)>(SionKitCatalog.OptionalPieces.Count, StringComparer.Ordinal);
            for (int i = 0; i < SionKitCatalog.OptionalPieces.Count; i++)
            {
                var p = SionKitCatalog.OptionalPieces[i];
                bool flat = p.VariantKey is
                    SionKitCatalog.OldTownGroundNoAwningKey or
                    "oldtown_heritage_ground_arcade_colonnade" or
                    "oldtown_heritage_ground_rusticated_arch" or
                    "oldtown_heritage_wall_juliette_balcony" or
                    "ronquoz_industrial_clerestory_bay" or
                    "ronquoz_industrial_office_entry";
                dict[p.VariantKey] = (p.RelativeGlbPath, flat ? CityKitFlagFlatWallRole : (byte)0);
            }
            return dict;
        }

        /// <summary>
        /// Builds the complete deterministic flat bay array across all 256 Sion tiles in parallel
        /// (terrain = null, destruction = null) for upload to <c>ClusterStreamId.CityKit</c>.
        /// </summary>
        public static CityKitBatch BuildCityKitBatch(SionCityCatalog catalog) =>
            BuildCityKitBatch(catalog, replacedBids: null);

        public static CityKitBatch BuildCityKitBatch(
            SionCityCatalog catalog,
            IReadOnlySet<int>? replacedBids)
        {
            ArgumentNullException.ThrowIfNull(catalog);

            int tileCount = SionCityCatalog.TileCount;
            var perTileBays = new List<CityKitBayInstance>?[tileCount];
            var perTileRanges = new List<(ushort BuildingId, int LocalStart, int Count)>?[tileCount];

            Parallel.For(0, tileCount, tileIdx =>
            {
                int tx = tileIdx % SionCityCatalog.TileGrid;
                int tz = tileIdx / SionCityCatalog.TileGrid;
                if (!catalog.TryGetTileGeometry(tx, tz, out var tile) || tile is null || tile.Buildings.Length == 0)
                {
                    return;
                }

                var bays = new List<CityKitBayInstance>(256);
                var ranges = new List<(ushort BuildingId, int LocalStart, int Count)>(tile.Buildings.Length);
                NearbyWallIndex? wallIndex = null;

                ushort curBid = 0;
                byte curLocalSlot = 0;

                void EmitSlot(int slot, in StagedKitInstance inst)
                {
                    byte zIdx = (byte)Math.Clamp((int)MathF.Round(inst.CustomData.X * 255f), 0, 63);
                    bays.Add(new CityKitBayInstance(
                        inst.Position,
                        inst.YawRad,
                        inst.Scale.X,
                        inst.Scale.Y,
                        inst.CustomData,
                        CoreSlotRelPaths[slot],
                        curBid,
                        zIdx,
                        curLocalSlot,
                        CoreSlotFlags[slot]));
                }

                void EmitOptional(string variantKey, in StagedKitInstance inst)
                {
                    if (!OptionalVariantInfo.TryGetValue(variantKey, out var info))
                    {
                        return;
                    }
                    byte zIdx = (byte)Math.Clamp((int)MathF.Round(inst.CustomData.X * 255f), 0, 63);
                    bays.Add(new CityKitBayInstance(
                        inst.Position,
                        inst.YawRad,
                        inst.Scale.X,
                        inst.Scale.Y,
                        inst.CustomData,
                        info.RelPath,
                        curBid,
                        zIdx,
                        curLocalSlot,
                        info.Flags));
                }

                for (int bi = 0; bi < tile.Buildings.Length; bi++)
                {
                    ref readonly var bh = ref tile.Buildings[bi];
                    curBid = bh.BuildingId;
                    curLocalSlot = bh.LocalSlot;
                    int zoneCount = bh.ZoneCount;
                    ulong allMask = zoneCount >= 64 ? ulong.MaxValue : (zoneCount <= 0 ? 0UL : ((1UL << zoneCount) - 1UL));
                    if (allMask == 0UL)
                    {
                        continue;
                    }

                    int start = bays.Count;
                    StageBuildingZoneKitInstancesCore(
                        catalog,
                        tile,
                        bi,
                        targetZoneMask: allMask,
                        occlusionCollapsedMask: 0UL,
                        deferQuoinZoneMask: 0UL,
                        destruction: null,
                        snapshot: null,
                        terrain: null,
                        ref wallIndex,
                        EmitSlot,
                        EmitOptional,
                        coveredSegments: null,
                        replacedBids: replacedBids);
                    int count = bays.Count - start;
                    if (count > 0)
                    {
                        ranges.Add((curBid, start, count));
                    }
                }

                if (bays.Count > 0)
                {
                    perTileBays[tileIdx] = bays;
                    perTileRanges[tileIdx] = ranges;
                }
            });

            int totalBays = 0;
            int nonEmptyTiles = 0;
            for (int t = 0; t < tileCount; t++)
            {
                if (perTileBays[t] is { Count: > 0 } list)
                {
                    totalBays += list.Count;
                    nonEmptyTiles++;
                }
            }

            var flatBays = new CityKitBayInstance[totalBays];
            int bldgCount = catalog.Buildings.Count;
            var bldgStart = new int[bldgCount];
            var bldgCountArr = new int[bldgCount];
            Array.Fill(bldgStart, -1);

            int cursor = 0;
            for (int t = 0; t < tileCount; t++)
            {
                var list = perTileBays[t];
                if (list is null || list.Count == 0)
                {
                    continue;
                }
                list.CopyTo(flatBays, cursor);
                var ranges = perTileRanges[t]!;
                for (int r = 0; r < ranges.Count; r++)
                {
                    var (bid, localStart, count) = ranges[r];
                    if (bid < bldgCount)
                    {
                        bldgStart[bid] = cursor + localStart;
                        bldgCountArr[bid] = count;
                    }
                }
                cursor += list.Count;
            }

            return new CityKitBatch(flatBays, bldgStart, bldgCountArr, nonEmptyTiles);
        }

        /// <summary>
        /// Computes the exact flat bay indices in <paramref name="batch"/> that must be hidden in
        /// <c>KitBayStateBuf</c> for a decomposed building <paramref name="buildingId"/>, hiding only
        /// breached bays while keeping surviving intact sibling bays in the same decomposed zone alive.
        /// </summary>
        public static void ComputeDecomposedHiddenBayIndices(
            SionCityCatalog catalog,
            CityKitBatch batch,
            SionCityDestructionState destruction,
            TerrainField? terrain,
            ushort buildingId,
            List<int> outHiddenBayIndices)
        {
            ArgumentNullException.ThrowIfNull(catalog);
            ArgumentNullException.ThrowIfNull(batch);
            ArgumentNullException.ThrowIfNull(destruction);
            ArgumentNullException.ThrowIfNull(outHiddenBayIndices);

            if (buildingId >= catalog.Buildings.Count || buildingId >= batch.BuildingBayStart.Length)
            {
                return;
            }
            int bayStart = batch.BuildingBayStart[buildingId];
            int bayCount = batch.BuildingBayCount[buildingId];
            if (bayStart < 0 || bayCount <= 0)
            {
                return;
            }

            if (!destruction.HasBuildingDecomposedCells(buildingId))
            {
                return;
            }

            var bm = catalog.Buildings[buildingId];
            if (!catalog.TryGetTileGeometry(bm.Tx, bm.Tz, out var tile) || tile is null)
            {
                return;
            }

            int bi = -1;
            for (int i = 0; i < tile.Buildings.Length; i++)
            {
                if (tile.Buildings[i].BuildingId == buildingId)
                {
                    bi = i;
                    break;
                }
            }
            if (bi < 0)
            {
                return;
            }

            int zoneCount = tile.Buildings[bi].ZoneCount;
            ulong allMask = zoneCount >= 64 ? ulong.MaxValue : (zoneCount <= 0 ? 0UL : ((1UL << zoneCount) - 1UL));
            ulong collapsedMask = destruction.GetCollapsedMask(buildingId);
            ulong targetZoneMask = allMask & ~collapsedMask;

            var survivingKeys = new HashSet<(int Qx, int Qy, int Qz, byte ZoneIdx, string RelPath)>();
            NearbyWallIndex? wallIndex = null;

            void RecordSurviving(string relPath, in StagedKitInstance inst)
            {
                byte zIdx = (byte)Math.Clamp((int)MathF.Round(inst.CustomData.X * 255f), 0, 63);
                survivingKeys.Add((
                    (int)MathF.Round(inst.Position.X * 1000f),
                    (int)MathF.Round(inst.Position.Y * 1000f),
                    (int)MathF.Round(inst.Position.Z * 1000f),
                    zIdx,
                    relPath));
            }

            void EmitSlot(int slot, in StagedKitInstance inst) => RecordSurviving(CoreSlotRelPaths[slot], in inst);
            void EmitOptional(string variantKey, in StagedKitInstance inst)
            {
                if (OptionalVariantInfo.TryGetValue(variantKey, out var info))
                {
                    RecordSurviving(info.RelPath, in inst);
                }
            }

            if (targetZoneMask != 0UL)
            {
                StageBuildingZoneKitInstancesCore(
                    catalog,
                    tile,
                    bi,
                    targetZoneMask: targetZoneMask,
                    occlusionCollapsedMask: collapsedMask,
                    deferQuoinZoneMask: 0UL,
                    destruction: destruction,
                    snapshot: null,
                    terrain: terrain,
                    ref wallIndex,
                    EmitSlot,
                    EmitOptional,
                    coveredSegments: null);
            }

            for (int i = 0; i < bayCount; i++)
            {
                int flatIdx = bayStart + i;
                ref readonly var bay = ref batch.Bays[flatIdx];
                if (!destruction.HasZoneDecomposedCells(buildingId, bay.ZoneIndex))
                {
                    continue;
                }
                var key = (
                    (int)MathF.Round(bay.Position.X * 1000f),
                    (int)MathF.Round(bay.Position.Y * 1000f),
                    (int)MathF.Round(bay.Position.Z * 1000f),
                    bay.ZoneIndex,
                    bay.RelativeGlbPath);
                if (!survivingKeys.Contains(key))
                {
                    outHiddenBayIndices.Add(flatIdx);
                }
            }
        }
    }
}
