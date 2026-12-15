using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using RustToDust.ArenaBench;
using RustToDust.Core;
using RustToDust.Core.Navigation;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    [Collection("SionShockSolver")]
    public sealed class Cut33g1StaticOccupancyTests
    {
        private readonly ITestOutputHelper _output;

        public Cut33g1StaticOccupancyTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static readonly (float X, float Z)[] ProbeStopPoints =
        {
            (-162.7f, -147.8f),
            (-159.0f, -148.4f),
            (-892.3f, 1380.0f),
            (-1065.8f, 907.2f),
            (-1076.2f, 849.9f),
            (-534.0f, 667.9f),
            (-198.2f, -175.6f),
            (-356.3f, -7.9f),
            (-355.2f, -3.8f),
            (-77.3f, 1285.3f),
            (-74.8f, 1288.8f),
            (650.1f, 548.6f),
            (211.9f, -79.5f),
            (212.2f, -75.7f),
            (745.4f, -122.8f),
            (-825.7f, 819.7f),
            (-828.8f, 791.5f),
            (-655.3f, 46.6f),
            (-651.1f, 68.1f),
            (-308.6f, -905.2f),
        };

        private static readonly (float Ax, float Az, float Bx, float Bz)[] AabbGapBothWayCrossings =
        {
            (-100.0f, 132.0f, -52.0f, 132.0f),
            (1044.0f, 148.0f, 1092.0f, 100.0f),
            (-988.0f, 796.0f, -940.0f, 796.0f),
            (-620.0f, 1316.0f, -620.0f, 1364.0f),
            (-1212.0f, 1260.0f, -1164.0f, 1260.0f),
            (-764.0f, 1140.0f, -716.0f, 1188.0f),
            (452.0f, 620.0f, 500.0f, 572.0f),
            (-1140.0f, 340.0f, -1092.0f, 340.0f),
            (708.0f, 732.0f, 756.0f, 684.0f),
            (788.0f, -444.0f, 836.0f, -444.0f),
            (-492.0f, -348.0f, -444.0f, -396.0f),
            (-988.0f, 828.0f, -940.0f, 828.0f),
            (1140.0f, 524.0f, 1188.0f, 524.0f),
        };

        [Fact]
        public void IsSolidBuildingAtXz_RotatedBuilding_PolygonNotAabb()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var city = state.SionCity!;
            var cat = city.Catalog;

            // Building #475 (Ronquoz, rot=28.6deg, closed=True) has ~9081 m^2 AABB bloat over its footprint.
            var b475 = cat.Buildings[475];
            int aabbCornersOutside = 0;
            float[] cornerXs = { b475.BoundsMin.X + 1.5f, b475.BoundsMax.X - 1.5f };
            float[] cornerZs = { b475.BoundsMin.Z + 1.5f, b475.BoundsMax.Z - 1.5f };
            foreach (float cx in cornerXs)
            {
                foreach (float cz in cornerZs)
                {
                    if (!cat.IsInsideOrNearBuildingFootprintXz(cx, cz, 0.5f) &&
                        !city.IsSolidBuildingAtXz(cx, cz, 0f))
                    {
                        aabbCornersOutside++;
                    }
                }
            }
            Assert.True(aabbCornersOutside >= 2,
                $"Expected rotated building #475 AABB corners outside its polygon to answer IsSolidBuildingAtXz == false, got {aabbCornersOutside}");

            float center475X = 0.5f * (b475.BoundsMin.X + b475.BoundsMax.X);
            float center475Z = 0.5f * (b475.BoundsMin.Z + b475.BoundsMax.Z);
            if (cat.IsInsideOrNearBuildingFootprintXz(center475X, center475Z, 0f))
            {
                Assert.True(city.IsSolidBuildingAtXz(center475X, center475Z, 0f));
            }

            // Unclosed buildings (#251, #1232, #1178) must answer true inside their solid roof/slab interiors at pad=0
            foreach (ushort bid in new ushort[] { 251, 1232, 1178 })
            {
                var bm = cat.Buildings[bid];
                var zones = cat.GetZonesForBuilding(bid);
                var roofOrSlab = zones.ToArray().First(z =>
                    !z.IsOverpassDeck && !z.IsElevatedSpan &&
                    z.Kind is CgaZoneKind.RoofSegment or CgaZoneKind.FloorSlab or CgaZoneKind.InteriorCore);
                float zx = 0.5f * (roofOrSlab.BoundsMin.X + roofOrSlab.BoundsMax.X);
                float zz = 0.5f * (roofOrSlab.BoundsMin.Z + roofOrSlab.BoundsMax.Z);
                // Probe near the center of the roof/slab zone where triangles lie
                bool anyInteriorSolid = false;
                for (float dz = -4f; dz <= 4f && !anyInteriorSolid; dz += 1f)
                {
                    for (float dx = -4f; dx <= 4f && !anyInteriorSolid; dx += 1f)
                    {
                        if (cat.IsPointInsideIntactBuildingFootprintOrInteriorXz(bid, zx + dx, zz + dz, 0f))
                        {
                            Assert.True(city.IsSolidBuildingAtXz(zx + dx, zz + dz, 0f),
                                $"Expected unclosed building #{bid} interior point ({zx + dx:F1},{zz + dz:F1}) to answer IsSolidBuildingAtXz == true");
                            anyInteriorSolid = true;
                        }
                    }
                }
                Assert.True(anyInteriorSolid, $"Expected unclosed building #{bid} ({bm.MicroZone}) to have solid interior points");
            }
        }

        [Fact]
        public void StaticOccupancy_FillsUnclosedBuildingInteriors()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var occ = state.Occupancy;
            var city = state.SionCity!;
            var cat = city.Catalog;

            // Check intact unclosed buildings #251, #1232, #1178, #451:
            // Every 1 m cell overlapping their non-overpass RoofSegment/FloorSlab/InteriorCore triangles
            // must be marked BOTH IsBlocked(0) and IsBuildingInterior(x, z) (ZERO hollow pockets).
            var verts = new List<Vector3>(1024);
            var indices = new List<int>(2048);
            var checkedTiles = new HashSet<(int, int)>();
            foreach (ushort bid in new ushort[] { 251, 1232, 1178, 451 })
            {
                var bm = cat.Buildings[bid];
                if (!cat.TryGetTileGeometry(bm.Tx, bm.Tz, out var tile) || tile is null)
                {
                    continue;
                }
                ref readonly var bh = ref tile.Buildings[bm.LocalSlot];
                var zones = cat.GetZonesForBuilding(bid);
                int checkedTris = 0;
                int missedPoints = 0;

                for (int zi = 0; zi < bh.ZoneCount; zi++)
                {
                    ref readonly var zm = ref zones[zi];
                    if (zm.IsOverpassDeck || zm.IsElevatedSpan)
                    {
                        continue;
                    }
                    if (zm.Kind is not (CgaZoneKind.FloorSlab or CgaZoneKind.InteriorCore or CgaZoneKind.RoofSegment))
                    {
                        continue;
                    }
                    ref readonly var sl = ref tile.Slices[bh.FirstZoneSliceIndex + zi];
                    for (int t = 0; t < sl.ColIndexCount / 3; t++)
                    {
                        Vector3 p0 = tile.DecodePosition(in bh, in tile.Vertices[sl.ColVertOffset + tile.Indices[sl.ColIndexOffset + t * 3]]);
                        Vector3 p1 = tile.DecodePosition(in bh, in tile.Vertices[sl.ColVertOffset + tile.Indices[sl.ColIndexOffset + t * 3 + 1]]);
                        Vector3 p2 = tile.DecodePosition(in bh, in tile.Vertices[sl.ColVertOffset + tile.Indices[sl.ColIndexOffset + t * 3 + 2]]);
                        float maxY = MathF.Max(p0.Y, MathF.Max(p1.Y, p2.Y));
                        float cx = (p0.X + p1.X + p2.X) * (1f / 3f);
                        float cz = (p0.Z + p1.Z + p2.Z) * (1f / 3f);
                        float cellCx = -occ.HalfExtent + MathF.Floor(cx + occ.HalfExtent) + 0.5f;
                        float cellCz = -occ.HalfExtent + MathF.Floor(cz + occ.HalfExtent) + 0.5f;
                        if (maxY < state.Terrain.SampleHeight(cellCx, cellCz) - 1.0f)
                        {
                            continue;
                        }
                        checkedTris++;
                        if (!occ.IsBlocked(cx, cz, 0f) || !occ.IsBuildingInterior(cx, cz))
                        {
                            missedPoints++;
                        }
                    }
                }
                _output.WriteLine($"Building #{bid} ({bm.Name}, {bm.MicroZone}): checkedInteriorTris={checkedTris}, missed={missedPoints}");
                Assert.True(checkedTris > 0, $"Expected non-overpass interior triangles on building #{bid}");
                Assert.Equal(0, missedPoints);
            }

            // OverpassDeck / ElevatedSpan underpasses (Pont de Chandoline) must stay OPEN!
            foreach (var (ux, uz) in new[] { (180f, 818f), (70f, 875f) })
            {
                Assert.False(occ.IsBlocked(ux, uz, 0f), $"Expected overpass underpass ({ux},{uz}) to remain open");
                Assert.False(occ.IsBuildingInterior(ux, uz), $"Expected overpass underpass ({ux},{uz}) not to be marked interior");
            }
        }

        [Fact]
        public void StaticOccupancy_MatchesPhysics_AtProbeSites()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var occ = state.Occupancy;

            int blockedCount = 0;
            int terrainStopCount = 0;
            for (int i = 0; i < ProbeStopPoints.Length; i++)
            {
                var (px, pz) = ProbeStopPoints[i];
                if (occ.IsBlocked(px, pz, GroundTraversal.ObstaclePadMeters))
                {
                    blockedCount++;
                }
                else
                {
                    // Probe #19 (-308.6, -905.2) was stopped by the terrain heightfield cliff (step4m = 3.85m, Box3D sid=10054)
                    // ~3.3m ahead toward (-316, -940), not by a static collider; Terrain.Raycast catches the cliff ahead.
                    Vector3 targetDir = Vector3.Normalize(new Vector3(-316.0f - px, 0f, -940.0f - pz));
                    float oy = state.Terrain.SampleHeight(px, pz) + 1.2f;
                    bool hitCliff = state.Terrain.Raycast(px, oy, pz, targetDir.X, 0f, targetDir.Z, 6.0f, out _, out _, out _, out float hitDist);
                    Assert.True(hitCliff && hitDist <= 6.0f,
                        $"Expected probe stop #{i} at ({px:F1},{pz:F1}) to hit either StaticOccupancy or a steep terrain cliff ahead");
                    terrainStopCount++;
                }
            }
            Assert.Equal(19, blockedCount);
            Assert.Equal(1, terrainStopCount);

            // Per ruling rtd-match-end:ruling:cantilever-interior-fill-kept:
            // - 7 exterior crossings (#0, #1, #3, #6, #8, #10, #11) must stay free along their segments at pad = 0.5f.
            // - 5 crossings (#2, #4, #7, #9, #12) pass under non-overpass cantilevered FloorSlab/RoofSegment/Plinth
            //   zones of unclosed buildings (#2053, #2177, #832, #2296, #629) and are intentionally IsBuildingInterior.
            // - Crossing #5 passes 1.23 m beside b#1419 and is clear at pad = 0f along its segment.
            int exteriorFreeCount = 0;
            int interiorUnderpassCount = 0;
            int narrowPad0FreeCount = 0;
            for (int i = 0; i < AabbGapBothWayCrossings.Length; i++)
            {
                var (ax, az, bx, bz) = AabbGapBothWayCrossings[i];
                const int steps = 16;
                if (i is 2 or 4 or 7 or 9 or 12)
                {
                    bool hitInterior = false;
                    for (int s = 0; s <= steps; s++)
                    {
                        float t = s / (float)steps;
                        float wx = ax + (bx - ax) * t;
                        float wz = az + (bz - az) * t;
                        if (occ.IsBlocked(wx, wz, 0f) && occ.IsBuildingInterior(wx, wz))
                        {
                            hitInterior = true;
                            break;
                        }
                    }
                    Assert.True(hitInterior, $"Expected crossing #{i} ({ax:F0},{az:F0})->({bx:F0},{bz:F0}) to hit IsBuildingInterior per r2");
                    interiorUnderpassCount++;
                    continue;
                }

                float pad = i == 5 ? 0f : 0.5f;
                for (int s = 0; s <= steps; s++)
                {
                    float t = s / (float)steps;
                    float wx = ax + (bx - ax) * t;
                    float wz = az + (bz - az) * t;
                    Assert.False(occ.IsBlocked(wx, wz, pad),
                        $"Expected crossing #{i} ({ax:F0},{az:F0})->({bx:F0},{bz:F0}) to be clear at ({wx:F1},{wz:F1}) with pad={pad:F1}");
                }
                if (i == 5) narrowPad0FreeCount++;
                else exteriorFreeCount++;
            }
            Assert.Equal(7, exteriorFreeCount);
            Assert.Equal(5, interiorUnderpassCount);
            Assert.Equal(1, narrowPad0FreeCount);
        }

        [Fact]
        public void StaticOccupancy_CollapseUpdatesTile()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var city = state.SionCity!;
            var cat = city.Catalog;
            var occ = state.Occupancy;
            var nav = state.Nav;

            // Pick an isolated intact building in Sion with a non-overpass interior point on flat ground
            // whose neighbor street is passable, so collapsing the whole building makes the interior passable.
            ushort targetBldg = 0;
            float probeX = 0f, probeZ = 0f;
            bool found = false;
            for (ushort bid = 0; bid < cat.Buildings.Count && !found; bid++)
            {
                var bm = cat.Buildings[bid];
                float cx = 0.5f * (bm.BoundsMin.X + bm.BoundsMax.X);
                float cz = 0.5f * (bm.BoundsMin.Z + bm.BoundsMax.Z);
                if (MathF.Abs(cx) > 600f || MathF.Abs(cz) > 600f) continue;
                if (bm.BoundsMax.X - bm.BoundsMin.X < 10f || bm.BoundsMax.Z - bm.BoundsMin.Z < 10f) continue;
                if (!occ.IsBuildingInterior(cx, cz) || !occ.IsBlocked(cx, cz, 0f)) continue;

                // Ensure terrain slope at (cx, cz) is well under Wheeled limit and no neighboring building overlaps it
                const float span = NavField.CellSizeMeters;
                const float halfSpan = span * 0.5f;
                float hL = state.Terrain.SampleHeight(cx - halfSpan, cz);
                float hR = state.Terrain.SampleHeight(cx + halfSpan, cz);
                float hD = state.Terrain.SampleHeight(cx, cz - halfSpan);
                float hU = state.Terrain.SampleHeight(cx, cz + halfSpan);
                float rx = (hR - hL) / span;
                float rz = (hU - hD) / span;
                if (MathF.Sqrt(rx * rx + rz * rz) > 0.4f) continue;

                // Check no other building within 4m of (cx, cz)
                bool otherNear = false;
                for (ushort otherId = 0; otherId < cat.Buildings.Count; otherId++)
                {
                    if (otherId == bid) continue;
                    var ob = cat.Buildings[otherId];
                    if (cx >= ob.BoundsMin.X - 4f && cx <= ob.BoundsMax.X + 4f &&
                        cz >= ob.BoundsMin.Z - 4f && cz <= ob.BoundsMax.Z + 4f)
                    {
                        otherNear = true;
                        break;
                    }
                }
                if (otherNear) continue;

                targetBldg = bid;
                probeX = cx;
                probeZ = cz;
                found = true;
            }
            Assert.True(found, "Expected an isolated Sion building on flat ground for collapse test");

            int verBefore = occ.Version;
            int navVerBefore = nav.Version;
            Assert.True(occ.IsBlocked(probeX, probeZ, 0f));
            Assert.True(occ.IsBuildingInterior(probeX, probeZ));
            Assert.False(nav.IsWorldPassable(probeX, probeZ, MobilityKind.Wheeled));

            ulong allMask = cat.Buildings[targetBldg].ZoneCount == 64
                ? ulong.MaxValue
                : ((1UL << cat.Buildings[targetBldg].ZoneCount) - 1UL);
            Assert.True(state.ApplyBuildingFracture(targetBldg, allMask, allMask, recordInLedger: false));

            nav.Refresh(state, int.MaxValue);

            Assert.True(occ.Version > verBefore, $"Expected StaticOccupancy.Version to bump ({occ.Version} > {verBefore})");
            Assert.True(nav.Version > navVerBefore, $"Expected NavField.Version to bump ({nav.Version} > {navVerBefore})");
            Assert.False(occ.IsBlocked(probeX, probeZ, 0f), "Collapsed building wall/interior bits must be cleared");
            Assert.False(occ.IsBuildingInterior(probeX, probeZ), "Collapsed building interior bit must be cleared");
            Assert.True(nav.IsWorldPassable(probeX, probeZ, MobilityKind.Wheeled), "NavField must resample collapsed building cell to passable");
        }

        [Fact]
        public void StaticOccupancy_PristineSharedAcrossMatches()
        {
            var s1 = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var s2 = new MatchState(seed: 2001, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);

            Assert.True(s1.Occupancy.SharesPristineWith(s2.Occupancy),
                "Two Sion MatchStates must share the read-only pristine raster");
            Assert.False(s2.Occupancy.PristineBuiltByThisInstance,
                "Second Sion MatchState must reuse the cached pristine raster");

            // Collapse a building in s1 and verify s2's occupancy stays intact
            var b = s1.SionCity!.Catalog.Buildings[251];
            var z251 = s1.SionCity.Catalog.GetZonesForBuilding(b.BuildingId).ToArray()
                .First(z => !z.IsOverpassDeck && !z.IsElevatedSpan && z.Kind is CgaZoneKind.RoofSegment or CgaZoneKind.FloorSlab);
            float cx = 0.5f * (z251.BoundsMin.X + z251.BoundsMax.X);
            float cz = 0.5f * (z251.BoundsMin.Z + z251.BoundsMax.Z);
            // Find an interior point within z251
            bool foundPt = false;
            for (float dz = -4f; dz <= 4f && !foundPt; dz += 1f)
            {
                for (float dx = -4f; dx <= 4f && !foundPt; dx += 1f)
                {
                    if (s1.Occupancy.IsBuildingInterior(cx + dx, cz + dz))
                    {
                        cx += dx;
                        cz += dz;
                        foundPt = true;
                    }
                }
            }
            Assert.True(foundPt);
            Assert.True(s1.Occupancy.IsBuildingInterior(cx, cz));
            Assert.True(s2.Occupancy.IsBuildingInterior(cx, cz));

            ulong allMask = b.ZoneCount == 64 ? ulong.MaxValue : ((1UL << b.ZoneCount) - 1UL);
            s1.ApplyBuildingFracture(b.BuildingId, allMask, allMask, recordInLedger: false);
            s1.Occupancy.Refresh(s1);

            Assert.False(s1.Occupancy.IsBuildingInterior(cx, cz));
            Assert.True(s2.Occupancy.IsBuildingInterior(cx, cz),
                "Match s2 must keep its own overlay separate from s1");
        }

        [Fact]
        public void NavField_Sion_OpenGroundInGiant_PerClass()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var nav = state.Nav;
            var occ = state.Occupancy;
            int r = nav.GridRes;
            int n = nav.CellCount;
            float bound = state.Terrain.MapHalfExtent - GroundTraversal.ObstaclePadMeters;

            var isOpen = new bool[n];
            int openTotal = 0;
            for (int i = 0; i < n; i++)
            {
                nav.CellToWorld(i, out float wx, out float wz);
                if (MathF.Abs(wx) <= bound && MathF.Abs(wz) <= bound && !occ.IsBlocked(wx, wz, 0f))
                {
                    isOpen[i] = true;
                    openTotal++;
                }
            }

            // Ensure no hollow building interior cell is counted as open or passable
            int interiorOpenLeaks = 0;
            for (int i = 0; i < n; i++)
            {
                nav.CellToWorld(i, out float wx, out float wz);
                if (occ.IsBuildingInterior(wx, wz) && (isOpen[i] || nav.IsCellPassable(i, MobilityKind.Wheeled)))
                {
                    interiorOpenLeaks++;
                }
            }
            Assert.Equal(0, interiorOpenLeaks);

            double wheeledGiantPct = 0.0;
            foreach (var mob in new[] { MobilityKind.Wheeled, MobilityKind.Tracked, MobilityKind.Walker })
            {
                int openInGiant = 0;
                int passableInGiant = 0;
                for (int i = 0; i < n; i++)
                {
                    if (nav.IsInGiantComponent(i, mob))
                    {
                        passableInGiant++;
                        if (isOpen[i]) openInGiant++;
                    }
                }
                double pct = openTotal > 0 ? 100.0 * openInGiant / openTotal : 0.0;
                if (mob == MobilityKind.Wheeled) wheeledGiantPct = pct;
                _output.WriteLine($"Sion seed 42 [{mob}]: openInGiant={openInGiant}/{openTotal} ({pct:F2}%), giantCells={passableInGiant}");
            }

            Assert.True(wheeledGiantPct >= 80.0,
                $"Expected Sion seed 42 open ground in Wheeled giant component >= 80%, got {wheeledGiantPct:F2}%");
        }

        [Fact]
        public void Occupancy_Construction_Budget()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            var coldParallel = StaticOccupancy.BuildOrSharePristine(
                state,
                bypassDiskCache: true,
                diskCacheDirOverride: null,
                bypassInMemoryCache: true,
                forceSequential: false);
            _output.WriteLine($"StaticOccupancy cold parallel build time: {coldParallel.PristineBuildMs:F1} ms [{coldParallel.PristineBreakdown}]");
            Assert.True(coldParallel.PristineBuiltByThisInstance);
            Assert.True(coldParallel.PristineBuildMs <= 2500.0,
                $"Expected cold parallel StaticOccupancy raster build <= 2500 ms, got {coldParallel.PristineBuildMs:F1} ms ({coldParallel.PristineBreakdown})");

            var coldSequential = StaticOccupancy.BuildOrSharePristine(
                state,
                bypassDiskCache: true,
                diskCacheDirOverride: null,
                bypassInMemoryCache: true,
                forceSequential: true);
            Assert.True(StaticOccupancy.ArePristineRastersBitEqual(coldParallel, coldSequential),
                "Expected parallel BuildPristineRaster to have 0-bit diff vs sequential BuildPristineRaster");
        }

        [Fact]
        public void Occupancy_DiskCache_RoundTripAndCorruptAutoRebuild()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Sion, skipInitialDrop: true, enableCameraDrones: false);
            string tempDir = Path.Combine(Path.GetTempPath(), "rtd_occ_cache_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                // 1. Cold miss writes cache file
                var built = StaticOccupancy.BuildOrSharePristine(
                    state,
                    bypassDiskCache: false,
                    diskCacheDirOverride: tempDir,
                    bypassInMemoryCache: true);
                Assert.True(built.PristineBuiltByThisInstance);
                string[] files = Directory.GetFiles(tempDir, "*.occ");
                Assert.Single(files);

                // 2. Warm disk-cache load (bypassing in-memory PristineCache) < 50 ms & 0-bit diff
                var loaded = StaticOccupancy.BuildOrSharePristine(
                    state,
                    bypassDiskCache: false,
                    diskCacheDirOverride: tempDir,
                    bypassInMemoryCache: true);
                Assert.False(loaded.PristineBuiltByThisInstance);
                _output.WriteLine($"Disk cache load time: {loaded.PristineBuildMs:F2} ms [{loaded.PristineBreakdown}]");
                Assert.True(loaded.PristineBuildMs < 50.0,
                    $"Expected Sion disk cache load < 50 ms, got {loaded.PristineBuildMs:F2} ms");
                Assert.True(StaticOccupancy.ArePristineRastersBitEqual(built, loaded));

                // 3. Corrupt disk cache file -> auto-deleted, rebuilt cleanly, and re-saved
                byte[] bytes = File.ReadAllBytes(files[0]);
                bytes[^1] ^= 0xFF;
                File.WriteAllBytes(files[0], bytes);

                var rebuilt = StaticOccupancy.BuildOrSharePristine(
                    state,
                    bypassDiskCache: false,
                    diskCacheDirOverride: tempDir,
                    bypassInMemoryCache: true);
                Assert.True(rebuilt.PristineBuiltByThisInstance);
                Assert.True(StaticOccupancy.ArePristineRastersBitEqual(built, rebuilt));

                var reloadedAfterRepair = StaticOccupancy.BuildOrSharePristine(
                    state,
                    bypassDiskCache: false,
                    diskCacheDirOverride: tempDir,
                    bypassInMemoryCache: true);
                Assert.False(reloadedAfterRepair.PristineBuiltByThisInstance);
                Assert.True(StaticOccupancy.ArePristineRastersBitEqual(built, reloadedAfterRepair));
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [Fact]
        public void TriHit2D_TinySegment_MatchesExactCircleParity()
        {
            // Degenerate triangle whose longest edge has 0 < l2 <= 1e-8f (e.g. 5e-5m edge => l2 = 2.5e-9 <= 1e-8)
            var a = new Vector3(10.0f, 0f, 20.0f);
            var b = new Vector3(10.0f + 5e-5f, 0f, 20.0f);
            var c = new Vector3(10.0f, 0f, 20.0f + 1e-5f);

            // Sample grid around (10, 20) within +/- 1.0m: must match exact 0.71m circle
            float rSq = StaticOccupancy.CellHitRadiusM * StaticOccupancy.CellHitRadiusM;
            for (int iz = -10; iz <= 10; iz++)
            {
                for (int ix = -10; ix <= 10; ix++)
                {
                    float px = a.X + ix * 0.1f;
                    float pz = a.Z + iz * 0.1f;
                    float dx = px - a.X;
                    float dz = pz - a.Z;
                    bool expected = dx * dx + dz * dz <= rSq;
                    bool actual = StaticOccupancy.TestTriHit2DContainsOrNearForTest(a, b, c, px, pz);
                    Assert.Equal(expected, actual);
                }
            }

            // Also test 0-length degenerate point
            Assert.True(StaticOccupancy.TestTriHit2DContainsOrNearForTest(a, a, a, 10.5f, 20.5f)); // dist^2 = 0.5 <= 0.5041
            Assert.False(StaticOccupancy.TestTriHit2DContainsOrNearForTest(a, a, a, 10.6f, 20.6f)); // dist^2 = 0.72 > 0.5041
        }

        [Fact]
        public void BalanceTelemetry_StalledUnderThrottleSec_AccumulatesAndDefaultsZero()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: false);
            var acc = new BalanceTelemetryAccumulator(state.Contenders, squadSize: 1);
            var events = new List<ISimEvent>();

            // Slot 0: alive, grounded, ThrottleCmd >= 0.5, planar speed < 1 m/s -> accumulates
            state.Contenders[0].Lifecycle = ContenderLifecycle.Active;
            state.Contenders[0].ThrottleCmd = 0.8f;
            state.Contenders[0].VelX = 0.4f;
            state.Contenders[0].VelZ = 0.4f; // speed ~0.566 < 1.0

            // Slot 1: alive, grounded, ThrottleCmd >= 0.5, planar speed >= 1 m/s -> does NOT accumulate
            state.Contenders[1].Lifecycle = ContenderLifecycle.Active;
            state.Contenders[1].ThrottleCmd = 0.8f;
            state.Contenders[1].VelX = 1.5f;
            state.Contenders[1].VelZ = 0.0f;

            // Slot 2: alive, grounded, ThrottleCmd < 0.5, planar speed = 0 -> does NOT accumulate
            state.Contenders[2].Lifecycle = ContenderLifecycle.Active;
            state.Contenders[2].ThrottleCmd = 0.4f;
            state.Contenders[2].VelX = 0f;
            state.Contenders[2].VelZ = 0f;

            // Slot 3: deploying (not grounded) -> does NOT accumulate
            state.Contenders[3].Lifecycle = ContenderLifecycle.Deploying;
            state.Contenders[3].ThrottleCmd = 1.0f;
            state.Contenders[3].VelX = 0f;
            state.Contenders[3].VelZ = 0f;

            for (int t = 0; t < 60; t++)
            {
                state.Time += ArenaSession.FixedDt;
                acc.RecordTickAndEvents(state, events);
            }

            string[] roster = Enumerable.Repeat("v0_baseline", MatchState.ContenderCount).ToArray();
            string[] squads = Enumerable.Repeat("v0_baseline", 4).ToArray();
            var fixture = new MatchFixture(0, ArenaMapKind.Desert, 42, 1, false, roster, squads);
            var slotResults = Enumerable.Range(0, MatchState.ContenderCount)
                .Select(i => new SlotMatchResult(i, (byte)i, "v0_baseline", i + 1, true, 0, 0, 0f, 0, state.Time, 0, 1, 0.01, 0))
                .ToArray();

            var rec = acc.BuildMatchRecord(fixture, state.Time, MatchEndReason.LastStanding, slotResults, state.Contenders, "run", "dev", "ffa", "20261212_000000");
            Assert.Equal(2, rec.SchemaVersion);
            Assert.InRange(rec.Contenders[0].StalledUnderThrottleSec, 0.99f, 1.01f);
            Assert.Equal(0f, rec.Contenders[1].StalledUnderThrottleSec, precision: 3);
            Assert.Equal(0f, rec.Contenders[2].StalledUnderThrottleSec, precision: 3);
            Assert.Equal(0f, rec.Contenders[3].StalledUnderThrottleSec, precision: 3);

            // Absent in older v2 NDJSON reads 0
            string tempDir = Path.Combine(Path.GetTempPath(), "rtd_33g1_bal_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string path = Path.Combine(tempDir, "balance.ndjson");
                File.WriteAllText(path,
                    "{\"schemaVersion\":2,\"timestampUtc\":\"t\",\"runId\":\"r\",\"suite\":\"s\",\"mode\":\"ffa\",\"mapKind\":\"Sion\",\"seed\":42,\"squadSize\":1,\"withDrop\":false,\"durationSec\":10,\"timedOut\":false,\"contenders\":[{\"slotId\":0,\"botId\":\"b\",\"startingChassis\":\"jackal\",\"finalChassis\":\"jackal\",\"chassisPilotedSec\":{\"jackal\":10},\"chassisSwapsTo\":{},\"placement\":1,\"won\":true,\"top3\":true,\"kills\":0,\"damageDealt\":0,\"survivalSec\":10,\"finalWeapons\":[],\"weaponCombat\":[]}]}\n",
                    new UTF8Encoding(false));
                var loaded = BalanceTelemetryStore.ReadRecords(path);
                Assert.Single(loaded);
                Assert.Equal(0f, loaded[0].Contenders[0].StalledUnderThrottleSec);

                var summary = BalanceTelemetryAggregator.Summarize(new[] { rec });
                string md = BalanceReportFormatter.FormatMarkdown(summary);
                Assert.Contains("P95StalledUnderThrottleSec", md);
                // 11 slots at 0.0 and 1 slot at 1.0 -> 95th percentile (pos 10.45) = 0.45
                Assert.InRange(summary.All.Completion.P95StalledUnderThrottleSec, 0.44, 0.46);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }
}
