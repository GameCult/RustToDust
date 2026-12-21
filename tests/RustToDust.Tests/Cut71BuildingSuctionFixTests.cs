using System;
using System.Collections.Generic;
using System.Numerics;
using RustToDust.Core;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    [Collection("SionShockSolver")]
    public sealed class Cut71BuildingSuctionFixTests
    {
        private readonly ITestOutputHelper _output;

        public Cut71BuildingSuctionFixTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static bool IsOpenEdgeChain(SionCityCatalog catalog, ushort buildingId)
        {
            var segRefs = catalog.GetConstructiveTopology(buildingId).SegRefs;
            var edges = new List<(float Ax, float Az, float Bx, float Bz)>(segRefs.Length);
            var seen = new HashSet<(int, int, int, int)>(segRefs.Length);
            for (int i = 0; i < segRefs.Length; i++)
            {
                ref readonly var sr = ref segRefs[i];
                if ((sr.Flags & ConstructiveStructuralFlags.IsExterior) == 0)
                {
                    continue;
                }
                var prof = catalog.ConstructiveProfiles[sr.ProfileIdx];
                float dx = prof.OutBx - prof.OutAx;
                float dz = prof.OutBz - prof.OutAz;
                if (dx * dx + dz * dz < 1e-4f)
                {
                    continue;
                }
                var key = (
                    (int)MathF.Round(prof.OutAx * 50f),
                    (int)MathF.Round(prof.OutAz * 50f),
                    (int)MathF.Round(prof.OutBx * 50f),
                    (int)MathF.Round(prof.OutBz * 50f));
                if (seen.Add(key))
                {
                    edges.Add((prof.OutAx, prof.OutAz, prof.OutBx, prof.OutBz));
                }
            }

            if (edges.Count < 3)
            {
                return true;
            }

            var cx = new List<float>(edges.Count);
            var cz = new List<float>(edges.Count);
            var netDeg = new List<int>(edges.Count);
            int FindOrAdd(float vx, float vz)
            {
                for (int k = 0; k < cx.Count; k++)
                {
                    float ddx = vx - cx[k];
                    float ddz = vz - cz[k];
                    if (ddx * ddx + ddz * ddz <= 0.12f * 0.12f)
                    {
                        return k;
                    }
                }
                cx.Add(vx);
                cz.Add(vz);
                netDeg.Add(0);
                return cx.Count - 1;
            }

            for (int i = 0; i < edges.Count; i++)
            {
                int a = FindOrAdd(edges[i].Ax, edges[i].Az);
                int b = FindOrAdd(edges[i].Bx, edges[i].Bz);
                if (a != b)
                {
                    netDeg[a]++;
                    netDeg[b]--;
                }
            }

            for (int k = 0; k < netDeg.Count; k++)
            {
                if (netDeg[k] != 0)
                {
                    return true;
                }
            }
            return false;
        }

        private static float PointToSegDistSq(float px, float pz, float ax, float az, float bx, float bz)
        {
            float dx = bx - ax;
            float dz = bz - az;
            float lenSq = dx * dx + dz * dz;
            if (lenSq < 1e-8f)
            {
                float ex = px - ax;
                float ez = pz - az;
                return ex * ex + ez * ez;
            }
            float t = Math.Clamp(((px - ax) * dx + (pz - az) * dz) / lenSq, 0f, 1f);
            float cx = ax + t * dx;
            float cz = az + t * dz;
            float rx = px - cx;
            float rz = pz - cz;
            return rx * rx + rz * rz;
        }

        [Fact]
        public void AllModernCommercialAndUnclosedSionBuildings_ExteriorWallProbes_NeverPushInward()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var city = state.SionCity!;
            var catalog = city.Catalog;
            Assert.NotNull(city);

            float pad = MathF.Min(0.45f, MathF.Min(Catalog.Mule.HalfWidth, Catalog.Mule.HalfLength) * 0.35f);
            int modernCommercialCount = 0;
            int unclosedCount = 0;
            int testedBuildingCount = 0;
            int footprintResolutions = 0;
            int cityOverlapResolutions = 0;
            var inwardFailures = new List<string>();

            float[] sampleOffsets = { pad * 0.5f, -0.15f };

            for (ushort bId = 0; bId < catalog.Buildings.Count; bId++)
            {
                var bm = catalog.Buildings[bId];
                bool isModernCommercial = bm.MicroZone == CgaMicroZone.ModernCommercial;
                bool isUnclosed = IsOpenEdgeChain(catalog, bId);
                if (isModernCommercial) modernCommercialCount++;
                if (isUnclosed) unclosedCount++;
                if (!isModernCommercial && !isUnclosed)
                {
                    continue;
                }
                testedBuildingCount++;

                var segRefs = catalog.GetConstructiveTopology(bId).SegRefs;
                if (segRefs.Length == 0)
                {
                    continue;
                }

                for (int si = 0; si < segRefs.Length; si++)
                {
                    ref readonly var sr = ref segRefs[si];
                    if ((sr.Flags & ConstructiveStructuralFlags.IsExterior) == 0 ||
                        sr.YTop - sr.YBot < 1.0f)
                    {
                        continue;
                    }

                    var prof = catalog.ConstructiveProfiles[sr.ProfileIdx];
                    float segLenSq = (prof.OutBx - prof.OutAx) * (prof.OutBx - prof.OutAx) +
                                     (prof.OutBz - prof.OutAz) * (prof.OutBz - prof.OutAz);
                    if (segLenSq < 0.25f)
                    {
                        continue;
                    }

                    var seg = ConstructiveGeometryKernel.BuildWallBaySegment(sr.SegIndex, in prof, sr.YBot, sr.YTop);
                    float midU = 0.5f * (seg.UMin + seg.UMax);
                    float bodyMinY = sr.YBot + 0.05f;
                    float bodyMaxY = MathF.Min(sr.YTop - 0.05f, sr.YBot + 2.5f);
                    if (bodyMaxY <= bodyMinY)
                    {
                        continue;
                    }

                    for (int oi = 0; oi < sampleOffsets.Length; oi++)
                    {
                        float dOff = sampleOffsets[oi];
                        Vector3 pt = seg.LocalToWorld(midU, sr.YBot, dOff);
                        float ownDistSq = dOff * dOff;

                        // Skip edges where a different Y-overlapping exterior wall of the same building is closer/coincident
                        // (e.g. tight courtyards, overlapping tiers, or acute corners).
                        bool otherEdgeCloser = false;
                        for (int sj = 0; sj < segRefs.Length; sj++)
                        {
                            if (sj == si) continue;
                            ref readonly var other = ref segRefs[sj];
                            if ((other.Flags & ConstructiveStructuralFlags.IsExterior) == 0) continue;
                            if (other.YTop < bodyMinY - 0.15f || other.YBot > bodyMaxY + 0.15f) continue;
                            var op = catalog.ConstructiveProfiles[other.ProfileIdx];
                            float d2 = PointToSegDistSq(pt.X, pt.Z, op.OutAx, op.OutAz, op.OutBx, op.OutBz);
                            if (d2 <= ownDistSq + 1e-3f)
                            {
                                otherEdgeCloser = true;
                                break;
                            }
                        }
                        if (otherEdgeCloser)
                        {
                            continue;
                        }

                        if (!catalog.TryResolveIntactBuildingFootprintOverlapXz(
                                bId, pt.X, bodyMinY, bodyMaxY, pt.Z, pad,
                                out float rx, out float rz, out Vector2 pushN))
                        {
                            inwardFailures.Add($"b#{bId} ({bm.MicroZone}, unclosed={isUnclosed}) seg={si} off={dOff:F2}: failed to resolve overlap");
                            continue;
                        }

                        footprintResolutions++;
                        float dotOut = (rx - pt.X) * seg.N_Out.X + (rz - pt.Z) * seg.N_Out.Z;
                        float dotPush = pushN.X * seg.N_Out.X + pushN.Y * seg.N_Out.Z;
                        if (dotOut <= 0f || dotPush <= 0f)
                        {
                            inwardFailures.Add(
                                $"b#{bId} ({bm.MicroZone}, unclosed={isUnclosed}) seg={si} off={dOff:F2}: INWARD footprint push dotOut={dotOut:F4} dotPush={dotPush:F4}");
                        }

                        // Verify full-city TryResolveIntactBuildingOverlap inside playable arena bounds when no neighboring building overlaps this wall point
                        float playableBound = state.Terrain.MapHalfExtent - 16f;
                        if (MathF.Abs(pt.X) < playableBound && MathF.Abs(pt.Z) < playableBound &&
                            bodyMinY < bm.RoofY - 0.65f && bodyMaxY > bm.GroundY + 0.35f)
                        {
                            bool neighborOverlap = false;
                            for (ushort obId = 0; obId < catalog.Buildings.Count; obId++)
                            {
                                if (obId == bId) continue;
                                var ob = catalog.Buildings[obId];
                                if (pt.X >= ob.BoundsMin.X - pad - 0.5f && pt.X <= ob.BoundsMax.X + pad + 0.5f &&
                                    pt.Z >= ob.BoundsMin.Z - pad - 0.5f && pt.Z <= ob.BoundsMax.Z + pad + 0.5f)
                                {
                                    neighborOverlap = true;
                                    break;
                                }
                            }
                            if (!neighborOverlap &&
                                city.TryResolveIntactBuildingOverlap(
                                    pt.X, bodyMinY, bodyMaxY, pt.Z, pad,
                                    out float crx, out float crz, out Vector2 cpn))
                            {
                                cityOverlapResolutions++;
                                float cityDot = (crx - pt.X) * seg.N_Out.X + (crz - pt.Z) * seg.N_Out.Z;
                                if (cityDot <= 0f)
                                {
                                    // Check if (rx, rz) landed within pad of a different perpendicular/opposing wall or wider plinth of bId
                                    bool hitSameP2 = catalog.TryResolveIntactBuildingFootprintOverlapXz(bId, rx, bodyMinY, bodyMaxY, rz, pad, out float rx2, out float rz2, out Vector2 pn2);
                                    bool secondaryWallOrPlinth = hitSameP2 && Vector2.Dot(pn2, new Vector2(seg.N_Out.X, seg.N_Out.Z)) < 0.25f;
                                    if (!secondaryWallOrPlinth)
                                    {
                                        inwardFailures.Add(
                                            $"b#{bId} '{bm.Name}' ({bm.MicroZone}, unclosed={isUnclosed}) seg={si} off={dOff:F2} pt=({pt.X:F1},{pt.Z:F1}) y=[{bodyMinY:F1},{bodyMaxY:F1}]: INWARD city overlap push cityDot={cityDot:F4} pn=({cpn.X:F2},{cpn.Y:F2}) nOut=({seg.N_Out.X:F2},{seg.N_Out.Z:F2}) p1=({rx - pt.X:F2},{rz - pt.Z:F2}) hitSameP2={hitSameP2} p2=({rx2 - rx:F2},{rz2 - rz:F2})");
                                    }
                                }
                            }
                        }
                    }
                }
            }

            _output.WriteLine(
                $"ModernCommercial={modernCommercialCount}, Unclosed={unclosedCount}, Tested={testedBuildingCount}, " +
                $"FootprintResolutions={footprintResolutions}, CityResolutions={cityOverlapResolutions}, Failures={inwardFailures.Count}");

            Assert.Equal(162, modernCommercialCount);
            Assert.True(unclosedCount >= 2000, $"Expected >= 2000 unclosed Sion buildings, got {unclosedCount}");
            Assert.True(footprintResolutions > 10000, $"Expected > 10000 footprint resolutions, got {footprintResolutions}");
            Assert.True(cityOverlapResolutions > 5000, $"Expected > 5000 city overlap resolutions, got {cityOverlapResolutions}");
            Assert.True(inwardFailures.Count == 0,
                $"Found {inwardFailures.Count} inward push failures:\n" + string.Join("\n", inwardFailures.GetRange(0, Math.Min(10, inwardFailures.Count))));
        }

        [Fact]
        public void StreetLevelVehicle_BeneathHighRoofSegmentOverhang_DoesNotTriggerContainment()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var city = state.SionCity!;
            var catalog = city.Catalog;
            float pad = MathF.Min(0.45f, MathF.Min(Catalog.Mule.HalfWidth, Catalog.Mule.HalfLength) * 0.35f);
            float muleHeight = Catalog.Mule.HalfHeight * 2f;

            var cands = new Vector3[4];
            int checkedOverhangs = 0;
            for (ushort bId = 0; bId < catalog.Buildings.Count && checkedOverhangs < 25; bId++)
            {
                var bm = catalog.Buildings[bId];
                if (bm.ZoneCount == 0 || bm.RoofY - bm.GroundY < 5.0f)
                {
                    continue;
                }
                if (!catalog.TryGetTileGeometry(bm.Tx, bm.Tz, out var tile) || tile is null || bm.LocalSlot >= tile.Buildings.Length)
                {
                    continue;
                }

                float streetMinY = bm.GroundY;
                float streetMaxY = bm.GroundY + muleHeight;
                var zones = catalog.GetZonesForBuilding(bId);
                ref readonly var bh = ref tile.Buildings[bm.LocalSlot];

                // Gather ground-level solid zone bounds (WallBay / FloorSlab / Plinth / InteriorCore overlapping street Y)
                var groundRects = new List<(float MinX, float MaxX, float MinZ, float MaxZ)>();
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    ref readonly var zm = ref zones[zi];
                    if (zm.Kind == CgaZoneKind.RoofSegment || zm.IsOverpassDeck || zm.IsElevatedSpan)
                    {
                        continue;
                    }
                    if (zm.BoundsMax.Y >= streetMinY - 0.15f && zm.BoundsMin.Y <= streetMaxY + 0.15f)
                    {
                        groundRects.Add((zm.BoundsMin.X, zm.BoundsMax.X, zm.BoundsMin.Z, zm.BoundsMax.Z));
                    }
                }
                if (groundRects.Count == 0)
                {
                    continue;
                }

                for (int zi = 0; zi < zones.Length; zi++)
                {
                    ref readonly var zm = ref zones[zi];
                    if (zm.Kind != CgaZoneKind.RoofSegment || zm.IsOverpassDeck || zm.IsElevatedSpan)
                    {
                        continue;
                    }
                    if (zm.BoundsMin.Y <= streetMaxY + 1.0f)
                    {
                        continue;
                    }

                    ref readonly var sl = ref tile.Slices[bh.FirstZoneSliceIndex + zi];
                    int triCount = sl.ColIndexCount / 3;
                    for (int t = 0; t < triCount; t++)
                    {
                        int i0 = tile.Indices[sl.ColIndexOffset + t * 3];
                        int i1 = tile.Indices[sl.ColIndexOffset + t * 3 + 1];
                        int i2 = tile.Indices[sl.ColIndexOffset + t * 3 + 2];
                        Vector3 p0 = tile.DecodePosition(in bh, in tile.Vertices[sl.ColVertOffset + i0]);
                        Vector3 p1 = tile.DecodePosition(in bh, in tile.Vertices[sl.ColVertOffset + i1]);
                        Vector3 p2 = tile.DecodePosition(in bh, in tile.Vertices[sl.ColVertOffset + i2]);
                        float minTriY = MathF.Min(p0.Y, MathF.Min(p1.Y, p2.Y));
                        if (minTriY <= streetMaxY + 1.0f)
                        {
                            continue;
                        }

                        // Test the triangle centroid and vertices as candidate overhang points
                        cands[0] = (p0 + p1 + p2) * (1f / 3f);
                        cands[1] = p0;
                        cands[2] = p1;
                        cands[3] = p2;
                        for (int ci = 0; ci < cands.Length; ci++)
                        {
                            float px = cands[ci].X;
                            float pz = cands[ci].Z;

                            bool nearGroundZone = catalog.IsPointInsideIntactBuildingFootprintOrInteriorXz(bId, px, streetMinY, streetMaxY, pz, pad + 0.35f);
                            if (nearGroundZone)
                            {
                                continue;
                            }

                            // Verify 2D (no-Y) check DOES see the roof overhang, proving this is a real overhang test!
                            if (!catalog.IsPointInsideIntactBuildingFootprintOrInteriorXz(bId, px, pz, pad))
                            {
                                continue;
                            }

                            // Ensure no other building touches (px, pz)
                            bool otherBuildingNear = false;
                            for (ushort obId = 0; obId < catalog.Buildings.Count; obId++)
                            {
                                if (obId == bId) continue;
                                var ob = catalog.Buildings[obId];
                                if (px >= ob.BoundsMin.X - pad - 0.5f && px <= ob.BoundsMax.X + pad + 0.5f &&
                                    pz >= ob.BoundsMin.Z - pad - 0.5f && pz <= ob.BoundsMax.Z + pad + 0.5f)
                                {
                                    otherBuildingNear = true;
                                    break;
                                }
                            }
                            if (otherBuildingNear)
                            {
                                continue;
                            }

                            Assert.False(
                                catalog.IsPointInsideIntactBuildingFootprintOrInteriorXz(bId, px, streetMinY, streetMaxY, pz, pad),
                                $"High RoofSegment overhang on building #{bId} ({bm.MicroZone}, triMinY={minTriY:F2}) triggered street-level containment at Y=[{streetMinY:F2},{streetMaxY:F2}]");
                            Assert.False(
                                catalog.TryResolveIntactBuildingFootprintOverlapXz(bId, px, streetMinY, streetMaxY, pz, pad, out _, out _, out _),
                                $"High RoofSegment overhang on building #{bId} triggered TryResolveIntactBuildingFootprintOverlapXz at street level");
                            Assert.False(
                                city.TryResolveIntactBuildingOverlap(px, streetMinY, streetMaxY, pz, pad, out _, out _, out _),
                                $"High RoofSegment overhang on building #{bId} triggered city.TryResolveIntactBuildingOverlap at street level");

                            checkedOverhangs++;
                            break;
                        }
                        if (checkedOverhangs >= 25) break;
                    }
                    if (checkedOverhangs >= 25) break;
                }
            }

            _output.WriteLine($"Verified {checkedOverhangs} real high RoofSegment overhangs do not block street-level vehicles.");
            Assert.True(checkedOverhangs >= 5, $"Expected >= 5 real high RoofSegment overhang spots in Sion, found {checkedOverhangs}");
        }

        [Fact]
        public void Mule_GrazingAndDrivingAlongsideUnclosedModernCommercialWall_SlidesOutwardAndNeverSuckedIn()
        {
            using var sion = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            for (int i = 1; i < sion.State.Contenders.Count; i++)
            {
                sion.SetContenderPose(i, 500f + i * 18f, 500f, 0f);
            }
            var sionCity = sion.State.SionCity!;
            var catalog = sionCity.Catalog;

            ushort targetBldg = ushort.MaxValue;
            WallBaySegment targetSeg = default;
            for (ushort bId = 0; bId < catalog.Buildings.Count && targetBldg == ushort.MaxValue; bId++)
            {
                var bm = catalog.Buildings[bId];
                if (bm.MicroZone != CgaMicroZone.ModernCommercial || bm.ZoneCount == 0)
                {
                    continue;
                }
                if (!IsOpenEdgeChain(catalog, bId))
                {
                    continue;
                }
                var segRefs = catalog.GetConstructiveTopology(bId).SegRefs;
                for (int si = 0; si < segRefs.Length; si++)
                {
                    ref readonly var sr = ref segRefs[si];
                    if ((sr.Flags & ConstructiveStructuralFlags.IsExterior) == 0 ||
                        sr.YTop - sr.YBot < 2.2f)
                    {
                        continue;
                    }
                    var prof = catalog.ConstructiveProfiles[sr.ProfileIdx];
                    var seg = ConstructiveGeometryKernel.BuildWallBaySegment(sr.SegIndex, in prof, sr.YBot, sr.YTop);
                    float segLen = seg.UMax - seg.UMin;
                    if (segLen < 6.0f)
                    {
                        continue;
                    }

                    // Check against actual local street terrain height (ModernCommercial buildings sit on plinths/slopes)
                    Vector3 midStreet = seg.LocalToWorld(0.5f * (seg.UMin + seg.UMax), sr.YBot, 3.0f);
                    float streetY = sion.State.Terrain.SampleHeight(midStreet.X, midStreet.Z);
                    if (sr.YBot > streetY + 1.8f || sr.YTop < streetY + 1.5f)
                    {
                        continue;
                    }

                    // Ensure open street along the wall segment (no other buildings within 4.5m out from the wall)
                    bool streetClear = true;
                    for (int uStep = 0; uStep <= 4 && streetClear; uStep++)
                    {
                        float uProbe = seg.UMin + 0.5f + (segLen - 1.0f) * (uStep * 0.25f);
                        for (float dProbe = 1.5f; dProbe <= 4.5f; dProbe += 1.5f)
                        {
                            Vector3 p = seg.LocalToWorld(uProbe, sr.YBot, dProbe);
                            if (sionCity.IsSolidBuildingAtXz(p.X, p.Z, 1.0f))
                            {
                                streetClear = false;
                                break;
                            }
                        }
                    }
                    if (!streetClear)
                    {
                        continue;
                    }

                    targetBldg = bId;
                    targetSeg = seg;
                    break;
                }
            }

            Assert.NotEqual(ushort.MaxValue, targetBldg);

            float uStart = targetSeg.UMin + 1.5f;
            Vector3 startPos = targetSeg.LocalToWorld(uStart, targetSeg.YBot, 3.2f);
            // Drive along +T_U while angling ~22 degrees INTO the wall (-N_Out) to test grazing collision & slide
            Vector3 driveDir = Vector3.Normalize(targetSeg.T_U * MathF.Cos(0.38f) - targetSeg.N_Out * MathF.Sin(0.38f));
            float startYaw = MathF.Atan2(driveDir.X, driveDir.Z);

            sion.TileSync.EnsureTileRegion(sion.World, sion.State.Terrain, startPos.X, startPos.Z, halfTileRadius: 1);
            sion.TileSync.EnsureBuildingTileResidentForWorldPos(sion.World, sionCity, startPos.X, startPos.Z);
            sion.SetContenderPose(0, startPos.X, startPos.Z, startYaw);
            sion.State.SpawnChassisDrop(startPos.X, startPos.Z, Catalog.Mule);
            Assert.True(sion.TrySwapNearbyChassis(0));
            sion.SetContenderPose(0, startPos.X, startPos.Z, startYaw);

            var mule = sion.State.Contenders[0];
            float minSignedDist = float.PositiveInfinity;
            float maxU = float.NegativeInfinity;
            float minU = float.PositiveInfinity;

            for (int t = 0; t < 180; t++)
            {
                Vector3 aimPt = new Vector3(mule.X, 0f, mule.Z) + driveDir * 20f;
                sion.SetHumanInput(0, new PlayerInput(
                    Throttle: 1.0f,
                    Steer: 0f,
                    AimWorldX: aimPt.X,
                    AimWorldZ: aimPt.Z,
                    Fire: false,
                    InteractPickup: false,
                    Brake: false));
                sion.Step();

                float signedD = mule.X * targetSeg.N_Out.X + mule.Z * targetSeg.N_Out.Z - targetSeg.PlaneD;
                float uProj = mule.X * targetSeg.T_U.X + mule.Z * targetSeg.T_U.Z;
                if (signedD < minSignedDist) minSignedDist = signedD;
                if (uProj > maxU) maxU = uProj;
                if (uProj < minU) minU = uProj;

                Assert.True(signedD >= -0.05f,
                    $"Mule sucked inside unclosed ModernCommercial building #{targetBldg} at tick {t}: signedD={signedD:F3} m");
            }

            float uProgress = maxU - minU;
            float signedDistBeforeReverse = mule.X * targetSeg.N_Out.X + mule.Z * targetSeg.N_Out.Z - targetSeg.PlaneD;
            Assert.True(uProgress > 2.0f,
                $"Expected Mule to slide along wall of building #{targetBldg} instead of wedging, uProgress={uProgress:F2} m");

            // Reverse away from the wall for 90 ticks: Mule must pull cleanly outward with zero wedging
            for (int t = 0; t < 90; t++)
            {
                Vector3 aimPt = new Vector3(mule.X, 0f, mule.Z) + driveDir * 20f;
                sion.SetHumanInput(0, new PlayerInput(
                    Throttle: -1.0f,
                    Steer: 0f,
                    AimWorldX: aimPt.X,
                    AimWorldZ: aimPt.Z,
                    Fire: false,
                    InteractPickup: false,
                    Brake: false));
                sion.Step();

                float signedD = mule.X * targetSeg.N_Out.X + mule.Z * targetSeg.N_Out.Z - targetSeg.PlaneD;
                Assert.True(signedD >= -0.05f,
                    $"Mule sucked inside wall while reversing at tick {t}: signedD={signedD:F3} m");
            }

            float signedDistAfterReverse = mule.X * targetSeg.N_Out.X + mule.Z * targetSeg.N_Out.Z - targetSeg.PlaneD;
            _output.WriteLine(
                $"Building #{targetBldg} ModernCommercial grazing: minSignedD={minSignedDist:F3} m, " +
                $"uProgress={uProgress:F2} m, beforeRevD={signedDistBeforeReverse:F3} m, afterRevD={signedDistAfterReverse:F3} m");
            Assert.True(signedDistAfterReverse > signedDistBeforeReverse + 0.75f,
                $"Expected Mule to reverse cleanly away from wall (before={signedDistBeforeReverse:F3} m, after={signedDistAfterReverse:F3} m)");

            // Place Mule center directly inside the wall overlap band (d=+0.20m outside AND d=-0.15m slightly inside wall plane)
            // in live ArenaSession.Step(): must push OUTWARD (>= +0.45m) and drive cleanly away, NEVER sucked inward!
            float parallelYaw = MathF.Atan2(targetSeg.T_U.X, targetSeg.T_U.Z);
            foreach (float startOff in new[] { 0.20f, -0.15f })
            {
                Vector3 overlapPos = targetSeg.LocalToWorld(0.5f * (targetSeg.UMin + targetSeg.UMax), targetSeg.YBot, startOff);
                sion.SetContenderPose(0, overlapPos.X, overlapPos.Z, parallelYaw);
                sion.Step();
                float postStepD = mule.X * targetSeg.N_Out.X + mule.Z * targetSeg.N_Out.Z - targetSeg.PlaneD;
                Assert.True(postStepD > 0.40f,
                    $"Expected ArenaSession.Step() from startOff={startOff:F2}m on unclosed ModernCommercial #{targetBldg} to push Mule outward, got postStepD={postStepD:F3}m");

                float awayYaw = MathF.Atan2(targetSeg.N_Out.X, targetSeg.N_Out.Z);
                sion.SetContenderPose(0, mule.X, mule.Z, awayYaw);
                for (int t = 0; t < 45; t++)
                {
                    sion.SetHumanInput(0, new PlayerInput(
                        Throttle: 1.0f,
                        Steer: 0f,
                        AimWorldX: mule.X + targetSeg.N_Out.X * 20f,
                        AimWorldZ: mule.Z + targetSeg.N_Out.Z * 20f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false));
                    sion.Step();
                }
                float escapedD = mule.X * targetSeg.N_Out.X + mule.Z * targetSeg.N_Out.Z - targetSeg.PlaneD;
                Assert.True(escapedD > postStepD + 1.5f,
                    $"Expected Mule to escape cleanly after outward resolution from startOff={startOff:F2}m (postStepD={postStepD:F3}m, escapedD={escapedD:F3}m)");
            }
        }
    }
}
