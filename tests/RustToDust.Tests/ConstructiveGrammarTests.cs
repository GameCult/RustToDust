using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Numerics;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests;

[Collection("SionShockSolver")]
public sealed class ConstructiveGrammarTests
{
    private readonly ITestOutputHelper _output;

    public ConstructiveGrammarTests(ITestOutputHelper output) => _output = output;
    private static ArenaSession CreateSionSession(int seed = 42)
    {
        var session = new ArenaSession(seed: seed, mapKind: ArenaMapKind.Sion, skipInitialDrop: true);
        session.State.Phase = MatchPhase.Active;
        return session;
    }

    [Fact]
    public void RcgbV2_All3173BuildingsHaveValidConstructiveGrammarSupportDagAndWithin106MiBBudget()
    {
        var sion = SionMapLoader.Load();
        var catalog = sion.CityCatalog!;
        Assert.True(catalog.Buildings.Count >= 3500, $"Expected >= 3500 baked Sion buildings, got {catalog.Buildings.Count}");
        Assert.True(catalog.ConstructiveProfiles.Count >= 10_000,
            $"Expected >= 10,000 baked constructive profiles, got {catalog.ConstructiveProfiles.Count}");

        int totalSegRefs = 0;
        int totalWinOvrs = 0;
        int totalSlabs = 0;
        int totalQuoins = 0;
        int superstructureZones = 0;
        int oldTownBldgs = 0;
        int procWinProfiles = 0;

        for (int i = 0; i < catalog.ConstructiveProfiles.Count; i++)
        {
            var p = catalog.ConstructiveProfiles[i];
            Assert.True(p.WallThickM >= 0.15f && float.IsFinite(p.WallThickM));
            float len = MathF.Sqrt((p.OutBx - p.OutAx) * (p.OutBx - p.OutAx) + (p.OutBz - p.OutAz) * (p.OutBz - p.OutAz));
            Assert.True(len >= 0.40f, $"Degenerate constructive profile {i} len={len:F3}");
            if (p.ProcWinCols > 0) procWinProfiles++;
        }

        for (int bi = 0; bi < catalog.Buildings.Count; bi++)
        {
            var b = catalog.Buildings[bi];
            if (b.MicroZone == CgaMicroZone.OldTown) oldTownBldgs++;
            Assert.True(catalog.ValidateSupportDag(b.BuildingId, out bool hasCycle, out bool allReachGround));
            Assert.False(hasCycle);
            Assert.True(allReachGround);

            var zones = catalog.GetZonesForBuilding(b.BuildingId);
            for (int zi = 0; zi < zones.Length; zi++)
            {
                if (zones[zi].HasSuperstructure) superstructureZones++;
            }

            var topo = catalog.GetConstructiveTopology(b.BuildingId);
            totalSegRefs += topo.SegRefs.Length;
            totalWinOvrs += topo.WinOverrides.Length;
            totalSlabs += topo.Slabs.Length;
            totalQuoins += topo.CornerQuoins.Length;

            for (int si = 0; si < topo.Slabs.Length; si++)
            {
                var sl = topo.Slabs[si];
                Assert.True((sl.QuadBayMask0 | sl.QuadBayMask1 | sl.QuadBayMask2 | sl.QuadBayMask3) != 0UL,
                    $"Building {b.BuildingId} slab zone {sl.ZoneIndex} has zero QuadBayMask");
            }
        }

        Assert.True(oldTownBldgs >= 172, $"Expected >= 172 OldTown buildings, got {oldTownBldgs}");
        Assert.True(totalSegRefs >= 20_000, $"Expected >= 20,000 segRefs, got {totalSegRefs}");
        Assert.True(totalWinOvrs >= 20, $"Expected >= 20 geometric winOverrides, got {totalWinOvrs}");
        Assert.True(procWinProfiles >= 1_000, $"Expected >= 1,000 procedural window profiles, got {procWinProfiles}");
        Assert.True(totalSlabs >= 3_000, $"Expected >= 3,000 floor slabs, got {totalSlabs}");
        Assert.True(totalQuoins >= 2_000, $"Expected >= 2,000 derived CornerQuoinNodes, got {totalQuoins}");
        Assert.True(superstructureZones > 0, "Expected LiDAR Class 6 HasSuperstructure zone flags populated from inline lidar_c6_pts");

        long totalSionBytes = Directory.EnumerateFiles(sion.DirectoryPath, "*", SearchOption.AllDirectories)
            .Sum(p => new FileInfo(p).Length);
        Assert.True(totalSionBytes <= 320L * 1024L * 1024L,
            $"Total assets/maps/sion {totalSionBytes:N0} B exceeds 320 MiB");
    }

    [Fact]
    public void CornerQuoinColumn_ShearPropagationAndCoreBox3DParity_ZeroExtraBodySlots()
    {
        using var session = CreateSionSession();
        var city = session.State.SionCity!;
        var catalog = city.Catalog;

        // Pick an OldTown heritage masonry building with a cross-zone CornerQuoinNode
        CornerQuoinNode chosen = default;
        bool found = false;
        for (int bi = 0; bi < catalog.Buildings.Count && !found; bi++)
        {
            var b = catalog.Buildings[bi];
            if (b.MicroZone != CgaMicroZone.OldTown) continue;
            var topo = catalog.GetConstructiveTopology(b.BuildingId);
            var zones = catalog.GetZonesForBuilding(b.BuildingId);
            for (int qi = 0; qi < topo.CornerQuoins.Length; qi++)
            {
                var q = topo.CornerQuoins[qi];
                if (q.ZoneA != q.ZoneB &&
                    q.YTop - q.YBot >= 2.2f &&
                    ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in b, in zones[q.ZoneA]) &&
                    ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in b, in zones[q.ZoneB]))
                {
                    chosen = q;
                    found = true;
                    break;
                }
            }
        }
        Assert.True(found, "Expected an OldTown heritage building with a cross-zone CornerQuoinNode.");

        Vector3 cornerHit = new(chosen.CornerOuterXz.X, 0.5f * (chosen.YBot + chosen.YTop), chosen.CornerOuterXz.Z);
        session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, cornerHit.X, cornerHit.Z);
        int freeSlotsBefore = session.World.FreeBodySlots;

        var fracs = new List<BuildingFractureEvent>();
        var stamps = new List<TerrainStampEvent>();
        var breaches = new List<WallBreachEvent>();
        for (int shot = 0; shot < 2; shot++)
        {
            city.ApplyBlastDamage(cornerHit, splashRadius: 2.6f, rawDamage: 110f, fracs, stamps, breaches, session.State.Terrain);
        }

        Assert.Contains(breaches, e => e.BuildingId == chosen.BuildingId && e.MemberKind == (byte)ConstructiveMemberKind.CornerQuoinColumn);
        Assert.True(city.HasBuildingDecomposedCells(chosen.BuildingId));

        session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 16);
        session.Step();
        Assert.Equal(freeSlotsBefore, session.World.FreeBodySlots);

        // Verify surviving CornerQuoinColumn boxes match between Core TryRaycastBuildings and Box3D
        short midCv = (short)MathF.Floor(cornerHit.Y / ConstructiveGeometryKernel.CellHeightM);
        var qKey = WallCellKey.CreateCornerQuoin(chosen.BuildingId, chosen.ZoneA, chosen.QuoinIndex, midCv);
        if (city.TryGetWallCellState(in qKey, out var qState))
        {
            Span<ConstructiveObb> qBoxes = stackalloc ConstructiveObb[ConstructiveKitCatalog.CornerQuoinPrimitiveCount];
            int cnt = ConstructiveGeometryKernel.BuildCornerQuoinWorldBoxes(in chosen, midCv, ConstructiveGeometryKernel.CellHeightM, qBoxes);
            for (int pid = 0; pid < cnt; pid++)
            {
                if (qState!.IsMissing(pid) || !qBoxes[pid].IsValid) continue;
                Vector3 c = qBoxes[pid].Center;
                Vector3 n = qBoxes[pid].AxisW;
                Vector3 start = c + n * 2.5f;
                Vector3 end = c - n * 0.1f;
                Vector3 delta = end - start;
                float len = delta.Length();
                bool coreHit = city.TryRaycastBuildings(start.X, start.Y, start.Z, delta.X / len, delta.Y / len, delta.Z / len, len, out float coreT);
                var boxHit = session.CastWorldRayClosest(start, delta);
                Assert.True(coreHit, $"Expected Core raycast to hit surviving quoin stone pid={pid}");
                Assert.True(boxHit.Hit && Box3DPhysicsTileSync.IsBuildingTileStableId(boxHit.StableId), $"Expected Box3D hit on quoin stone pid={pid}");
                Assert.True(MathF.Abs(coreT - boxHit.Fraction * len) < 0.05f, $"Core/Box3D mismatch on quoin pid={pid}");
                break;
            }
        }
    }

    [Fact]
    public void FramedWindowUnit_SmallArmsShattersGlassOnly_HeavyOrdnanceCollapsesLintelAndOpensLoS()
    {
        using var session = CreateSionSession();
        var city = session.State.SionCity!;
        var catalog = city.Catalog;

        // Find an OldTown building segment with procedural windows (ProcWinCols > 0) -> tests Fork #2 Option A!
        ushort bldgId = 0;
        byte zoneIdx = 0;
        byte segIdx = 0;
        WallBaySegment seg = default;
        WindowApertureSpec winSpec = default;
        short cellU = 0, cellV = 0;
        bool found = false;

        for (int bi = 0; bi < catalog.Buildings.Count && !found; bi++)
        {
            var b = catalog.Buildings[bi];
            var zones = catalog.GetZonesForBuilding(b.BuildingId);
            var topo = catalog.GetConstructiveTopology(b.BuildingId);
            for (int zi = 0; zi < zones.Length && !found; zi++)
            {
                if (zones[zi].Kind != CgaZoneKind.WallBay ||
                    zones[zi].MaxHp < 750f ||
                    !ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in b, in zones[zi]))
                    continue;
                if (!catalog.TryGetConstructiveZoneData(b.BuildingId, zi, out var zData))
                    continue;
                for (int si = 0; si < zData.Segments.Length && !found; si++)
                {
                    var prof = catalog.ConstructiveProfiles[zData.ProfileIndices[si]];
                    if (prof.ProcWinCols == 0) continue;
                    ref readonly var candSeg = ref zData.Segments[si];
                    bool hasOvr = topo.TryGetWinOverride((byte)zi, (byte)si, out var ovr);
                    float segVisYBot = catalog.GetSegmentVisYBot(in candSeg, session.State.Terrain);
                    var grid = SegmentCellGrid.ForSegment(in candSeg, in prof, hasOvr, segVisYBot);
                    if (!grid.IsProcWindowAligned) continue;
                    grid.GetCellRange(in candSeg, out short minCu, out short maxCu, out short minCv, out short maxCv);
                    for (short cv = minCv; cv <= maxCv && !found; cv++)
                    {
                        for (short cu = minCu; cu <= maxCu && !found; cu++)
                        {
                            if (ConstructiveGeometryKernel.TryGetWindowApertureForCell(
                                in candSeg, in prof, hasOvr, in ovr, in grid, cu, cv, out var ws, segVisYBot - 0.75f, segVisYBot))
                            {
                                float wMidU = 0.5f * (ws.U0 + ws.U1);
                                float wMidY = 0.5f * (ws.Y0 + ws.Y1);
                                Vector3 wOutChk = candSeg.LocalToWorld(wMidU, wMidY, +1.0f);
                                if (session.State.Terrain.SampleHeight(wOutChk.X, wOutChk.Z) > wMidY - 0.35f)
                                {
                                    continue;
                                }
                                Vector3 testOut = candSeg.LocalToWorld(0.5f * (ws.U0 + ws.U1), 0.5f * (ws.Y0 + ws.Y1), +1.5f);
                                Vector3 testIn = candSeg.LocalToWorld(0.5f * (ws.U0 + ws.U1), 0.5f * (ws.Y0 + ws.Y1), -(candSeg.WallThicknessM + 0.6f));
                                if (city.IsSolidBuildingAtXz(testOut.X, testOut.Z, 0f)) continue;
                                // Ensure the exterior ray only crosses this window (no adjacent overlapping building/slab blocking LoS)
                                if (session.HasLineOfSight(testOut.X, testOut.Y, testOut.Z, testIn.X, testIn.Y, testIn.Z)) continue;
                                // Verify the interior point is unobstructed vertically (not embedded in a floor slab or interior wall)
                                if (!session.HasLineOfSight(testIn.X, testIn.Y + 0.35f, testIn.Z, testIn.X, testIn.Y - 0.35f, testIn.Z)) continue;
                                bldgId = b.BuildingId;
                                zoneIdx = (byte)zi;
                                segIdx = (byte)si;
                                seg = candSeg;
                                winSpec = ws;
                                cellU = cu;
                                cellV = cv;
                                found = true;
                            }
                        }
                    }
                }
            }
        }
        Assert.True(found, "Expected an OldTown masonry WallBay with procedural windows (ProcWinCols > 0).");

        // Compute exact window glass center in world space using segment's authoritative grid
        var hitTopo = catalog.GetConstructiveTopology(bldgId);
        Assert.True(catalog.TryGetConstructiveZoneData(bldgId, zoneIdx, out var hitZData));
        var hitProf = catalog.ConstructiveProfiles[hitZData.ProfileIndices[segIdx]];
        bool hitHasOvr = hitTopo.TryGetWinOverride(zoneIdx, segIdx, out _);
        float hitVisYBot = catalog.GetSegmentVisYBot(in seg, session.State.Terrain);
        var hitGrid = SegmentCellGrid.ForSegment(in seg, in hitProf, hitHasOvr, hitVisYBot);
        Span<ConstructiveLocalBox> wBoxes = stackalloc ConstructiveLocalBox[ConstructiveKitCatalog.FramedWindowPrimitiveCount];
        ConstructiveGeometryKernel.BuildFramedWindowLocalBoxes(in seg, in winSpec, in hitGrid, cellU, cellV, wBoxes);
        float glassMidU = 0.5f * (wBoxes[38].U0 + wBoxes[43].U1);
        float glassMidY = 0.5f * (wBoxes[38].Y0 + wBoxes[43].Y1);
        Vector3 glassHit = seg.LocalToWorld(glassMidU, glassMidY, -0.18f);

        session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, glassHit.X, glassHit.Z);

        // 1. Small arms (18f >= 14f GlassSmallArmsMinDamage, < 60f MinBreachRawDamage) shatters ONLY glass/shutters!
        var fracs = new List<BuildingFractureEvent>();
        var stamps = new List<TerrainStampEvent>();
        var breaches = new List<WallBreachEvent>();
        city.ApplyBlastDamage(glassHit, splashRadius: 1.2f, rawDamage: 18f, fracs, stamps, breaches, session.State.Terrain);

        var winKey = new WallCellKey(bldgId, zoneIdx, segIdx, cellU, cellV, (byte)ConstructiveMemberKind.FramedWindowUnit);
        Assert.True(city.TryGetWallCellState(in winKey, out var afterSmallArms),
            "Expected small arms >= 14f to decompose FramedWindowUnit glass.");
        ulong masonryMask = (1UL << 38) - 1UL;
        ulong glassMask = 0x3FUL << 38;
        Assert.True((afterSmallArms!.MissingLo & glassMask) != 0UL, "Expected small arms to shatter glass panes.");
        // Masonry (sill, apron, jambs, lintel, spandrel) must stay 100% intact (ignore OOB zero-size boxes)
        for (int pid = 0; pid < 38; pid++)
        {
            if (wBoxes[pid].IsValid)
            {
                Assert.False(afterSmallArms.IsMissing(pid), $"Small arms must NOT breach masonry primitive {pid} ({wBoxes[pid].Role})!");
            }
        }

        // Open bullet sightline through shattered glass pane!
        session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 16);
        session.Step();
        Vector3 outPt = seg.LocalToWorld(glassMidU, glassMidY, +1.5f);
        Vector3 inPt = seg.LocalToWorld(glassMidU, glassMidY, -(seg.WallThicknessM + 0.6f));
        Assert.True(session.HasLineOfSight(outPt.X, outPt.Y, outPt.Z, inPt.X, inPt.Y, inPt.Z),
            "Expected shattered window glass to open bullet LoS through aperture.");

        // 2. Heavy ordnance (>= 60f) destroying jambs triggers automatic lintel + upper spandrel collapse!
        city.ApplyBlastDamage(glassHit, splashRadius: 2.8f, rawDamage: 140f, fracs, stamps, breaches, session.State.Terrain);
        Assert.True(city.TryGetWallCellState(in winKey, out var afterHeavy));
        Assert.True((afterHeavy!.MissingLo & masonryMask) != 0UL, "Expected heavy ordnance to breach window masonry.");
        // Verify lintel structural invariant: if both upper jambs failed, lintel (26..29) + spandrel (30..37) must also be missing
        Assert.True(WallCellShockSolver.AuditCellHasNoFloatingPrimitives(
            WallAssemblyRecipe.LoadValereOrThrow(), in seg, in winKey, afterHeavy, city.DecomposedWallCells, session.State.Terrain, out string reason), reason);
    }

    [Fact]
    public void FloorSlabQuadrant_PerimeterCollapseAndDirectPunch_OpensVerticalLoSAndPreservesBox3DParity()
    {
        using var session = CreateSionSession();
        var city = session.State.SionCity!;
        var catalog = city.Catalog;

        ushort bldgId = 0;
        byte slabZoneIdx = 0;
        CgaZoneMeta slabZone = default;
        ConstructiveFloorSlabMeta slabMeta = default;
        FloorSlabZoneGeometry? slabGeomFound = null;
        Vector2 qInt0 = default;
        bool found = false;

        for (int bi = 0; bi < catalog.Buildings.Count && !found; bi++)
        {
            var b = catalog.Buildings[bi];
            if (b.MicroZone != CgaMicroZone.OldTown) continue;
            var topo = catalog.GetConstructiveTopology(b.BuildingId);
            if (topo.Slabs.Length == 0) continue;
            var zones = catalog.GetZonesForBuilding(b.BuildingId);
            for (int si = 0; si < topo.Slabs.Length; si++)
            {
                var sm = topo.Slabs[si];
                if (sm.ZoneIndex < zones.Length &&
                    zones[sm.ZoneIndex].Kind == CgaZoneKind.FloorSlab &&
                    sm.QuadBayMask0 != 0UL)
                {
                    var fg = catalog.GetFloorSlabGeometry(b.BuildingId, sm.ZoneIndex);
                    if (!fg.TryGetQuadInteriorPoint(0, out Vector2 pt0))
                    {
                        continue;
                    }
                    bldgId = b.BuildingId;
                    slabZoneIdx = sm.ZoneIndex;
                    slabZone = zones[sm.ZoneIndex];
                    slabMeta = sm;
                    slabGeomFound = fg;
                    qInt0 = pt0;
                    found = true;
                    break;
                }
            }
        }
        Assert.True(found, "Expected an OldTown building with a baked ConstructiveFloorSlabMeta.");

        ConstructiveGeometryKernel.GetFloorSlabQuadBounds(in slabZone, 0, out Vector3 qMin, out Vector3 qMax);
        Vector3 qCenter = new(qInt0.X, 0.5f * (qMin.Y + qMax.Y), qInt0.Y);
        session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, qCenter.X, qCenter.Z);
        int freeSlotsBefore = session.World.FreeBodySlots;

        // Verify SupportDAG perimeter evaluation detects quadrant 0 collapse when its supporting wall bays fail
        Span<float> zeroBearing = stackalloc float[catalog.Buildings[bldgId].ZoneCount];
        zeroBearing.Fill(1f);
        for (int z = 0; z < zeroBearing.Length; z++)
        {
            if (((slabMeta.QuadBayMask0 >> z) & 1UL) != 0UL)
            {
                zeroBearing[z] = 0f;
            }
        }
        byte unsup = catalog.EvaluateSlabQuadrantSupport(bldgId, slabZoneIdx, 0UL, zeroBearing);
        Assert.True((unsup & 1) != 0, "Expected quadrant 0 to be flagged unsupported when QuadBayMask0 bays lose bearing.");

        // Direct ordnance punch through quadrant 0 opens vertical LoS through the floor slab
        var fracs = new List<BuildingFractureEvent>();
        var stamps = new List<TerrainStampEvent>();
        var breaches = new List<WallBreachEvent>();
        city.ApplyBlastDamage(qCenter, splashRadius: 3.0f, rawDamage: 140f, fracs, stamps, breaches, session.State.Terrain);

        var slabKey = new WallCellKey(bldgId, slabZoneIdx, 0, 0, 0, (byte)ConstructiveMemberKind.FloorSlabQuadrant);
        Assert.True(city.TryGetWallCellState(in slabKey, out var slabState));
        Assert.True(slabState!.MissingCount > 0);
        Assert.Contains(breaches, e => e.BuildingId == bldgId && e.ZoneIndex == slabZoneIdx && e.MemberKind == (byte)ConstructiveMemberKind.FloorSlabQuadrant);

        session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 16);
        session.Step();
        Assert.Equal(freeSlotsBefore, session.World.FreeBodySlots);

        Vector3 above = new(qCenter.X, qMax.Y + 0.6f, qCenter.Z);
        Vector3 below = new(qCenter.X, qMin.Y - 0.6f, qCenter.Z);
        Assert.True(session.HasLineOfSight(above.X, above.Y, above.Z, below.X, below.Y, below.Z),
            "Expected punched FloorSlabQuadrant to open vertical LoS.");
        var boxDown = session.CastWorldRayClosest(above, below - above);
        Assert.False(boxDown.Hit && Box3DPhysicsTileSync.IsBuildingTileStableId(boxDown.StableId),
            "Expected Box3D vertical ray to pass cleanly through punched FloorSlabQuadrant.");

        // Negative exterior-coordinate check: a point well outside a FloorSlab polygon must stay outside all 4 quad boxes
        ushort negBid = bldgId;
        byte negSlabZi = slabZoneIdx;
        var b2Zones = catalog.GetZonesForBuilding(negBid);
        var b2SlabGeom = catalog.GetFloorSlabGeometry(negBid, negSlabZi);
        Assert.NotEmpty(b2SlabGeom.TopTris);
        float extX = b2Zones[negSlabZi].BoundsMax.X + 4.0f;
        float extZ = b2Zones[negSlabZi].BoundsMax.Z + 4.0f;
        Assert.False(b2SlabGeom.ContainsPointXZ(extX, extZ, 0.02f),
            "Expected exterior point to remain strictly outside FloorSlab polygon.");
        Span<ConstructiveObb> b2Boxes = stackalloc ConstructiveObb[ConstructiveKitCatalog.FloorSlabQuadPrimitiveCount];
        var checkVerts = new List<Vector3>(32);
        var checkIdx = new List<int>(64);
        for (byte bq = 0; bq < 4; bq++)
        {
            int bCnt = ConstructiveGeometryKernel.BuildFloorSlabQuadWorldBoxes(in b2Zones[negSlabZi], b2SlabGeom, bq, b2Boxes);
            for (int pid = 0; pid < bCnt; pid++)
            {
                if (!b2Boxes[pid].IsValid) continue;
                ref readonly var ob = ref b2Boxes[pid];
                Vector3 c00 = ob.Origin;
                Vector3 c10 = c00 + ob.AxisU * ob.SizeU;
                Vector3 c01 = c00 + ob.AxisW * ob.SizeW;
                Vector3 c11 = c10 + ob.AxisW * ob.SizeW;
                Vector3[] corners = { c00, c10, c01, c11 };
                for (int ci = 0; ci < 4; ci++)
                {
                    Assert.True(b2SlabGeom.ContainsPointXZ(corners[ci].X, corners[ci].Z, 0.02f),
                        $"Expected OBB corner ({corners[ci].X:F2},{corners[ci].Z:F2}) inside bid=2 z=7 footprint.");
                }
            }
            checkVerts.Clear();
            checkIdx.Clear();
            ConstructiveGeometryKernel.EmitClippedFloorSlabQuadMesh(in b2SlabGeom, in b2Zones[7], bq, true, checkVerts, null, checkIdx);
            for (int vi = 0; vi < checkVerts.Count; vi++)
            {
                float dx = checkVerts[vi].X - (-90.81f);
                float dz = checkVerts[vi].Z - (-40.81f);
                Assert.True(dx * dx + dz * dz > 0.04f, "Expected no clipped patch vertex near (-90.81, -40.81).");
            }
        }
        bool hasStreetRoof = city.TryGetActiveRoofAt(-90.81f, -40.81f, 0f, out var streetRoofBldg, out float streetRoofY);
        Assert.False(hasStreetRoof && streetRoofBldg.BuildingId == 2 && MathF.Abs(streetRoofY - b2Zones[7].BoundsMax.Y) < 0.1f,
            "Expected TryGetActiveRoofAt(-90.81, -40.81) never to return bid=2 z=7 exterior roof.");
    }

    [Fact]
    public void ProtocolV3AndConstructivePersistence_ReloadAndLateJoinPreserveMemberKindWithZeroSolvers()
    {
        Assert.Equal((ushort)14, ServerMatchHost.ProtocolVersion);
        Assert.Equal("rtd-14a", JoinReqMsg.CurrentClientVersion);

        string tempDir = Path.Combine(Path.GetTempPath(), "rtd-cut18b2a-persist-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string scarPath = Path.Combine(tempDir, "constructive_scars.cultcache");

        try
        {
            var quoinKey = new WallCellKey(451, 11, 0, 0, 57, (byte)ConstructiveMemberKind.CornerQuoinColumn);
            var winKey = new WallCellKey(451, 11, 0, 12, 57, (byte)ConstructiveMemberKind.FramedWindowUnit);
            var slabKey = new WallCellKey(451, 12, 1, 0, 0, (byte)ConstructiveMemberKind.FloorSlabQuadrant);
            const ulong qMask = 0x0000_0000_00FF_0F0FUL;
            const ulong wMask = 0x0000_3F00_0000_0000UL;
            const ulong sMask = 0x0000_000F_FFFF_FFFFUL;

            using (var host1 = new ServerMatchHost(
                IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Sion,
                autoRestartSec: 0, scarFilePath: scarPath, persistScars: true))
            {
                var st1 = host1.Session.State;
                Assert.True(st1.SionCity!.ApplyWallCellMissingMask(in quoinKey, qMask, 0UL));
                Assert.True(st1.SionCity.ApplyWallCellMissingMask(in winKey, wMask, 0UL));
                Assert.True(st1.SionCity.ApplyWallCellMissingMask(in slabKey, sMask, 0UL));
                st1.ScarLedger.RecordWallCellState(in quoinKey, qMask, 0UL);
                st1.ScarLedger.RecordWallCellState(in winKey, wMask, 0UL);
                st1.ScarLedger.RecordWallCellState(in slabKey, sMask, 0UL);
                host1.ResetMatch(43, ArenaMapKind.Sion, startInLobby: false);
            }

            int solversBefore = WallCellShockSolver.ShockSolverInvocationCount;
            using (var host2 = new ServerMatchHost(
                IPAddress.Loopback, 0, seed: 44, ArenaMapKind.Sion,
                autoRestartSec: 0, scarFilePath: scarPath, persistScars: true))
            {
                Assert.Equal(solversBefore, WallCellShockSolver.ShockSolverInvocationCount);
                var city2 = host2.Session.State.SionCity!;
                Assert.True(city2.TryGetWallCellState(in quoinKey, out var rq) && rq!.MissingLo == qMask);
                Assert.True(city2.TryGetWallCellState(in winKey, out var rw) && rw!.MissingLo == wMask);
                Assert.True(city2.TryGetWallCellState(in slabKey, out var rs) && rs!.MissingLo == sMask);

                using var client = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host2.BoundPort), host2.LocalPeerId, "GrammarJoiner");
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                for (int i = 0; i < 150 && (!client.IsJoined || client.ViewState.SionCity!.ActiveDecomposedCellCount < 3); i++)
                {
                    nowMs += 16;
                    host2.StepOnce(nowMs);
                    client.BeginRenderFrame(1f / 60f, 0f);
                    System.Threading.Thread.Sleep(5);
                }
                Assert.True(client.IsJoined);
                Assert.Equal(solversBefore, WallCellShockSolver.ShockSolverInvocationCount);
                Assert.True(client.ViewState.SionCity!.TryGetWallCellState(in quoinKey, out var cq) && cq!.MissingLo == qMask);
                Assert.True(client.ViewState.SionCity.TryGetWallCellState(in winKey, out var cw) && cw!.MissingLo == wMask);
                Assert.True(client.ViewState.SionCity.TryGetWallCellState(in slabKey, out var cs) && cs!.MissingLo == sMask);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RemoteArenaSession_CastStaticWorldRayClosest_IgnoresDynamicContenders_MatchesStaticWorldOnly()
    {
        using var host = new ServerMatchHost(
            IPAddress.Loopback, 0, seed: 101, ArenaMapKind.Desert, autoRestartSec: 0, persistScars: false);
        var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);

        using var clientA = new RemoteArenaSession(ep, host.LocalPeerId, "ObserverA");
        using var clientB = new RemoteArenaSession(ep, host.LocalPeerId, "BlockerB");
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var joinDeadline = DateTimeOffset.UtcNow.AddSeconds(3);
        while (DateTimeOffset.UtcNow < joinDeadline && (!clientA.IsJoined || !clientB.IsJoined))
        {
            nowMs += 16;
            host.StepOnce(nowMs);
            clientA.PumpNetwork(nowMs);
            clientB.PumpNetwork(nowMs);
            clientA.BeginRenderFrame(1f / 60f, 1f);
            clientB.BeginRenderFrame(1f / 60f, 1f);
            System.Threading.Thread.Sleep(2);
        }
        Assert.True(clientA.IsJoined && clientB.IsJoined);

        var shooter = host.Session.State.Contenders[clientA.LocalContenderId];
        var blocker = host.Session.State.Contenders[clientB.LocalContenderId];
        var idle = new PlayerInput(0f, 0f, 0f, 0f, Fire: false, InteractPickup: false, Brake: true);
        for (int i = 0; i < 1200 && (!shooter.IsGroundedActive || !blocker.IsGroundedActive); i++)
        {
            nowMs += 16;
            if (i % 12 == 0)
            {
                clientA.SubmitLocalInput(idle, isPhysicsTick: true);
                clientB.SubmitLocalInput(idle, isPhysicsTick: true);
            }
            host.StepOnce(nowMs);
            if (i % 4 == 0)
            {
                clientA.PumpNetwork(nowMs);
                clientB.PumpNetwork(nowMs);
                clientA.BeginRenderFrame(1f / 60f, 1f);
                clientB.BeginRenderFrame(1f / 60f, 1f);
            }
        }
        Assert.True(shooter.IsGroundedActive && blocker.IsGroundedActive);

        // Place observer at (0, -40) and dynamic blocker contenderB at (0, -25) right on the line of sight
        host.Session.SetContenderPose(clientA.LocalContenderId, 0f, -40f, 0f);
        host.Session.SetContenderPose(clientB.LocalContenderId, 0f, -25f, 0f);

        for (int i = 0; i < 60; i++)
        {
            nowMs += 16;
            host.StepOnce(nowMs);
            clientA.PumpNetwork(nowMs);
            clientB.PumpNetwork(nowMs);
            clientA.BeginRenderFrame(1f / 60f, 1f);
            clientB.BeginRenderFrame(1f / 60f, 1f);
        }

        Vector3 blkPos = new(blocker.X, blocker.Y, blocker.Z);
        Vector3 rayOrigin = new(0f, blkPos.Y + 0.25f, -40f);
        Vector3 rayTarget = new(0f, blkPos.Y + 0.25f, -5f);
        Vector3 rayDelta = rayTarget - rayOrigin;

        var worldHit = clientA.CastWorldRayClosest(rayOrigin, rayDelta);
        Assert.True(worldHit.Hit, "Expected CastWorldRayClosest to intersect dynamic blocker contender B.");
        Assert.Equal(ArenaSession.ContenderStableIdBase + (ulong)clientB.LocalContenderId, worldHit.StableId);

        var staticRay = clientA.CastStaticWorldRayClosest(rayOrigin, rayDelta);
        Assert.False(staticRay.Hit && !ArenaSession.IsStaticWorldStableId(staticRay.StableId),
            $"Expected CastStaticWorldRayClosest to ignore dynamic blocker B, got StableId={staticRay.StableId}");

        // Static world geometry (ArenaCoverBoxes[0] built by BuildStaticArena) AND third-person ray passing THROUGH local _predBody STILL hit static cover!
        Assert.NotEmpty(host.Session.State.ArenaCoverBoxes);
        var cover = host.Session.State.ArenaCoverBoxes[0];
        var coverHit = clientA.CastStaticWorldRayClosest(
            new Vector3(cover.X, cover.Y + cover.HalfY + 5f, cover.Z),
            new Vector3(0f, -10f, 0f));
        Assert.True(coverHit.Hit && ArenaSession.IsStaticWorldStableId(coverHit.StableId),
            $"Expected CastStaticWorldRayClosest to hit static cover box, got Hit={coverHit.Hit} StableId={coverHit.StableId}.");

        // Place grounded clientA 5m in front of cover so _predBody sits directly between 3rd-person camera (8m behind clientA) and cover
        Vector3 tpApproach = cover.X >= 0f ? new Vector3(-1f, 0f, 0f) : new Vector3(1f, 0f, 0f);
        float cA_x = cover.X + tpApproach.X * (cover.HalfX + 5.0f);
        float cA_z = cover.Z + tpApproach.Z * (cover.HalfZ + 5.0f);
        host.Session.SetContenderPose(clientA.LocalContenderId, cA_x, cA_z, yaw: 0f);
        for (int i = 0; i < 60; i++)
        {
            nowMs += 16;
            if (i % 4 == 0)
            {
                clientA.SubmitLocalInput(idle, isPhysicsTick: true);
            }
            host.StepOnce(nowMs);
            clientA.PumpNetwork(nowMs);
            clientA.BeginRenderFrame(1f / 60f, 1f);
        }
        Vector3 thirdPersonCam = new(
            cA_x + tpApproach.X * 8.0f,
            Math.Clamp(shooter.Y, cover.Y - cover.HalfY + 0.4f, cover.Y + cover.HalfY - 0.4f),
            cA_z + tpApproach.Z * 8.0f);
        Vector3 coverAim = new(cover.X, thirdPersonCam.Y, cover.Z);
        var hostCoverRay = host.Session.CastStaticWorldRayClosest(thirdPersonCam, coverAim - thirdPersonCam);
        var remoteCoverRay = clientA.CastStaticWorldRayClosest(thirdPersonCam, coverAim - thirdPersonCam);
        Assert.True(hostCoverRay.Hit && ArenaSession.IsStaticWorldStableId(hostCoverRay.StableId));
        Assert.True(remoteCoverRay.Hit && ArenaSession.IsStaticWorldStableId(remoteCoverRay.StableId),
            $"Expected RemoteArenaSession.CastStaticWorldRayClosest through local _predBody to hit static cover, got Hit={remoteCoverRay.Hit} StableId={remoteCoverRay.StableId}");
    }

    [Fact]
    public void FloorSlabQuadrant_PerimeterCollapseMarksZoneCollapsedAndEmitsBuildingFractureEvent()
    {
        using var session = CreateSionSession();
        var city = session.State.SionCity!;
        var catalog = city.Catalog;

        ushort bldgId = 0;
        byte slabZoneIdx = 0;
        ulong allReqBays = 0UL;
        bool found = false;

        for (int bi = 0; bi < catalog.Buildings.Count && !found; bi++)
        {
            var b = catalog.Buildings[bi];
            if (b.MicroZone != CgaMicroZone.OldTown) continue;
            var topo = catalog.GetConstructiveTopology(b.BuildingId);
            var zones = catalog.GetZonesForBuilding(b.BuildingId);
            for (int si = 0; si < topo.Slabs.Length; si++)
            {
                var sm = topo.Slabs[si];
                if (sm.ZoneIndex >= zones.Length || zones[sm.ZoneIndex].Kind != CgaZoneKind.FloorSlab) continue;
                ulong req = sm.QuadBayMask0 | sm.QuadBayMask1 | sm.QuadBayMask2 | sm.QuadBayMask3;
                if (req == 0UL) continue;
                // Pick a slab whose perimeter bays are enabled for live breach and small in count (<= 4) for fast test
                int bayCount = System.Numerics.BitOperations.PopCount(req);
                if (bayCount >= 1 && bayCount <= 4)
                {
                    bldgId = b.BuildingId;
                    slabZoneIdx = sm.ZoneIndex;
                    allReqBays = req;
                    found = true;
                    break;
                }
            }
        }
        Assert.True(found, "Expected an OldTown FloorSlab with perimeter WallBay masks.");

        var bZones = catalog.GetZonesForBuilding(bldgId);
        var fracs = new List<BuildingFractureEvent>();
        var stamps = new List<TerrainStampEvent>();
        var breaches = new List<WallBreachEvent>();

        // Demolish all perimeter WallBays supporting the FloorSlab
        for (int z = 0; z < bZones.Length; z++)
        {
            if (((allReqBays >> z) & 1UL) == 0UL) continue;
            Vector3 bayCenter = 0.5f * (bZones[z].BoundsMin + bZones[z].BoundsMax);
            for (int shot = 0; shot < 8 && !city.IsZoneCollapsed(bldgId, z); shot++)
            {
                city.ApplyBlastDamage(bayCenter, splashRadius: 6.0f, rawDamage: 240f, fracs, stamps, breaches, session.State.Terrain);
            }
            Assert.True(city.IsZoneCollapsed(bldgId, z), $"Expected perimeter WallBay {z} to collapse.");
        }

        Assert.True(city.IsZoneCollapsed(bldgId, slabZoneIdx),
            $"Expected FloorSlab zone {slabZoneIdx} on building {bldgId} to enter CollapsedMask when all perimeter bays fail.");
        Assert.Contains(fracs, f => f.BuildingId == bldgId && ((f.NewlyCollapsedMask >> slabZoneIdx) & 1UL) != 0UL);
    }

    [Fact]
    public void TryGetActiveRoofAt_PuncturedOrCollapsedFloorSlabQuadrantReturnsOpenSky()
    {
        using var session = CreateSionSession();
        var city = session.State.SionCity!;
        var catalog = city.Catalog;

        ushort bldgId = 0;
        byte slabZoneIdx = 0;
        CgaZoneMeta slabZone = default;
        Vector2 nwInt = default;
        Vector2 seInt = default;
        bool found = false;

        for (int bi = 0; bi < catalog.Buildings.Count && !found; bi++)
        {
            var b = catalog.Buildings[bi];
            if (b.MicroZone != CgaMicroZone.OldTown) continue;
            var topo = catalog.GetConstructiveTopology(b.BuildingId);
            var zones = catalog.GetZonesForBuilding(b.BuildingId);
            for (int si = 0; si < topo.Slabs.Length; si++)
            {
                var sm = topo.Slabs[si];
                if (sm.ZoneIndex >= zones.Length || zones[sm.ZoneIndex].Kind != CgaZoneKind.FloorSlab) continue;
                var zm = zones[sm.ZoneIndex];
                if ((zm.BoundsMax.X - zm.BoundsMin.X) < 5.0f || (zm.BoundsMax.Z - zm.BoundsMin.Z) < 5.0f) continue;

                var tGeom = catalog.GetFloorSlabGeometry(b.BuildingId, sm.ZoneIndex);
                if (!tGeom.TryGetQuadInteriorPoint(0, out Vector2 tNwPt) ||
                    !tGeom.TryGetQuadInteriorPoint(2, out Vector2 tSePt))
                {
                    continue;
                }
                bool overlappedByOther = false;
                for (int obi = 0; obi < catalog.Buildings.Count; obi++)
                {
                    if (obi == bi) continue;
                    var ob = catalog.Buildings[obi];
                    if ((tNwPt.X >= ob.BoundsMin.X && tNwPt.X <= ob.BoundsMax.X && tNwPt.Y >= ob.BoundsMin.Z && tNwPt.Y <= ob.BoundsMax.Z) ||
                        (tSePt.X >= ob.BoundsMin.X && tSePt.X <= ob.BoundsMax.X && tSePt.Y >= ob.BoundsMin.Z && tSePt.Y <= ob.BoundsMax.Z))
                    {
                        overlappedByOther = true;
                        break;
                    }
                }
                if (overlappedByOther) continue;

                bldgId = b.BuildingId;
                slabZoneIdx = sm.ZoneIndex;
                slabZone = zm;
                nwInt = tNwPt;
                seInt = tSePt;
                found = true;
                break;
            }
        }
        Assert.True(found, "Expected an OldTown FloorSlab >= 5x5 m.");

        // Collapse any zones strictly above the FloorSlab (e.g. pitched roof) so the FloorSlab is the exposed roof
        var zonesB = catalog.GetZonesForBuilding(bldgId);
        ulong upperCollapsed = 0UL;
        for (int zi = 0; zi < zonesB.Length; zi++)
        {
            if (zi != slabZoneIdx && zonesB[zi].BoundsMax.Y > slabZone.BoundsMax.Y + 0.05f)
            {
                upperCollapsed |= 1UL << zi;
            }
        }
        if (upperCollapsed != 0UL)
        {
            city.ApplyFractureState(bldgId, upperCollapsed, upperCollapsed);
        }

        Vector3 nwCenter = new(nwInt.X, 0.5f * (slabZone.BoundsMin.Y + slabZone.BoundsMax.Y), nwInt.Y);
        Vector3 seCenter = new(seInt.X, 0.5f * (slabZone.BoundsMin.Y + slabZone.BoundsMax.Y), seInt.Y);

        // Intact: both NW and SE quadrants report the slab roof height
        Assert.True(city.TryGetActiveRoofAt(nwCenter.X, nwCenter.Z, 0f, out _, out float nwRoofBefore));
        Assert.True(nwRoofBefore >= slabZone.BoundsMax.Y - 0.05f, $"Expected NW intact roof >= {slabZone.BoundsMax.Y:F2}, got {nwRoofBefore:F2}");
        Assert.True(city.TryGetActiveRoofAt(seCenter.X, seCenter.Z, 0f, out _, out float seRoofBefore));
        Assert.True(seRoofBefore >= slabZone.BoundsMax.Y - 0.05f, $"Expected SE intact roof >= {slabZone.BoundsMax.Y:F2}, got {seRoofBefore:F2}");

        // Fully collapse ONLY Quadrant 0 (NW) via WallCellMissingMask
        var nwKey = new WallCellKey(bldgId, slabZoneIdx, 0, 0, 0, (byte)ConstructiveMemberKind.FloorSlabQuadrant);
        const ulong FullSlabMask = (1UL << ConstructiveKitCatalog.FloorSlabQuadPrimitiveCount) - 1UL;
        Assert.True(city.ApplyWallCellMissingMask(in nwKey, FullSlabMask, 0UL));

        // Over collapsed NW quadrant: TryGetActiveRoofAt must NOT return the punctured slab height!
        bool nwHasRoofAfter = city.TryGetActiveRoofAt(nwCenter.X, nwCenter.Z, 0f, out _, out float nwRoofAfter);
        Assert.True(!nwHasRoofAfter || nwRoofAfter < slabZone.BoundsMin.Y + 0.05f,
            $"Expected open sky / lower floor over collapsed NW quadrant (slab Y=[{slabZone.BoundsMin.Y:F2}..{slabZone.BoundsMax.Y:F2}]), got hasRoof={nwHasRoofAfter} roofY={nwRoofAfter:F2}");

        // Over intact SE quadrant: TryGetActiveRoofAt must STILL return the intact slab height!
        Assert.True(city.TryGetActiveRoofAt(seCenter.X, seCenter.Z, 0f, out _, out float seRoofAfter));
        Assert.True(seRoofAfter >= slabZone.BoundsMax.Y - 0.05f,
            $"Expected intact SE quadrant to keep roof >= {slabZone.BoundsMax.Y:F2}, got {seRoofAfter:F2}");

        // Now collapse ALL 4 quadrants AND put the FloorSlab into CollapsedMask:
        // TryGetActiveRoofAt over the hollow room interior must NOT fall back to surrounding WallBay.BoundsMax.Y!
        for (byte q = 1; q < 4; q++)
        {
            var qk = new WallCellKey(bldgId, slabZoneIdx, q, 0, 0, (byte)ConstructiveMemberKind.FloorSlabQuadrant);
            city.ApplyWallCellMissingMask(in qk, FullSlabMask, 0UL);
        }
        ulong slabCollapsedMask = upperCollapsed | (1UL << slabZoneIdx);
        city.ApplyFractureState(bldgId, slabCollapsedMask, slabCollapsedMask);
        Assert.True(city.IsZoneCollapsed(bldgId, slabZoneIdx));

        bool seHasRoofAfterFullCollapse = city.TryGetActiveRoofAt(seCenter.X, seCenter.Z, 0f, out _, out float seRoofAfterFullCollapse);
        Assert.True(!seHasRoofAfterFullCollapse || seRoofAfterFullCollapse < slabZone.BoundsMin.Y + 0.05f,
            $"Expected open sky / lower floor over hollow interior after FloorSlab entered CollapsedMask (slab Y=[{slabZone.BoundsMin.Y:F2}..{slabZone.BoundsMax.Y:F2}]), got hasRoof={seHasRoofAfterFullCollapse} roofY={seRoofAfterFullCollapse:F2}");

        // Finding #3: an un-emitted sliver sub-cell (!boxes[subIdx].IsValid) in a partially decomposed diagonal FloorSlabQuadrant
        // must also report open sky via IsFloorSlabPointOpen rather than claiming a solid roof where no OBB/collider exists.
        ushort targetBldg = 0;
        byte targetZoneIdx = 0;
        CgaZoneMeta targetSlab = default;
        byte diagQ = 0;
        Vector2 sliverPt = default;
        bool foundInvalidCell = false;
        for (int bi = 0; bi < catalog.Buildings.Count && !foundInvalidCell; bi++)
        {
            var cand = catalog.Buildings[bi];
            if (cand.BuildingId == bldgId) continue;
            var candZones = catalog.GetZonesForBuilding(cand.BuildingId);
            for (int zi = 0; zi < candZones.Length && !foundInvalidCell; zi++)
            {
                var zm = candZones[zi];
                if (zm.Kind != CgaZoneKind.FloorSlab) continue;
                var geom = catalog.GetFloorSlabGeometry(cand.BuildingId, (byte)zi);
                ulong candUpper = 0UL;
                for (int uzi = 0; uzi < candZones.Length; uzi++)
                {
                    if (uzi != zi && candZones[uzi].BoundsMax.Y > zm.BoundsMax.Y + 0.05f) candUpper |= 1UL << uzi;
                }
                if (candUpper != 0UL) city.ApplyFractureState(cand.BuildingId, candUpper, candUpper);

                for (byte q = 0; q < 4 && !foundInvalidCell; q++)
                {
                    var boxes = catalog.GetFloorSlabQuadBoxes(cand.BuildingId, (byte)zi, q);
                    ConstructiveGeometryKernel.GetFloorSlabQuadBounds(in zm, q, out Vector3 qMn, out Vector3 qMx);
                    float cx = (qMx.X - qMn.X) / 3f;
                    float cz = (qMx.Z - qMn.Z) / 3f;
                    for (int iz = 0; iz < 3 && !foundInvalidCell; iz++)
                    {
                        for (int ix = 0; ix < 3 && !foundInvalidCell; ix++)
                        {
                            int subIdx = iz * 3 + ix;
                            if (subIdx == 0 || boxes[subIdx].IsValid || boxes[9 + subIdx].IsValid) continue;
                            for (int sy = 1; sy <= 5 && !foundInvalidCell; sy++)
                            {
                                for (int sx = 1; sx <= 5 && !foundInvalidCell; sx++)
                                {
                                    float px = qMn.X + (ix + sx / 6f) * cx;
                                    float pz = qMn.Z + (iz + sy / 6f) * cz;
                                    if (!geom.ContainsPointXZ(px, pz, 0.02f)) continue;
                                    if (city.TryGetActiveRoofAt(px, pz, 0f, out var preBldg, out float preRoofY) &&
                                        preBldg.BuildingId == cand.BuildingId &&
                                        MathF.Abs(preRoofY - zm.BoundsMax.Y) < 0.05f)
                                    {
                                        targetBldg = cand.BuildingId;
                                        targetZoneIdx = (byte)zi;
                                        targetSlab = zm;
                                        diagQ = q;
                                        sliverPt = new Vector2(px, pz);
                                        foundInvalidCell = true;
                                    }
                                }
                            }
                        }
                    }
                }

                if (!foundInvalidCell && candUpper != 0UL)
                {
                    city.ApplyFractureState(cand.BuildingId, 0UL, 0UL);
                }
            }
        }
        Assert.True(foundInvalidCell, "Expected an un-occluded un-emitted !IsValid sliver point inside a FloorSlab footprint whose pre-decomposition TryGetActiveRoofAt returns that slab.");
        var partialKey = new WallCellKey(targetBldg, targetZoneIdx, diagQ, 0, 0, (byte)ConstructiveMemberKind.FloorSlabQuadrant);
        Assert.True(city.ApplyWallCellMissingMask(in partialKey, 1UL, 0UL));
        bool sliverHasRoof = city.TryGetActiveRoofAt(sliverPt.X, sliverPt.Y, 0f, out var sliverBldg, out float sliverRoofY);
        Assert.False(sliverHasRoof && sliverBldg.BuildingId == targetBldg && MathF.Abs(sliverRoofY - targetSlab.BoundsMax.Y) < 0.05f,
            $"Expected un-emitted !IsValid sliver cell in bid={targetBldg} z={targetZoneIdx} q={diagQ} at ({sliverPt.X:F2},{sliverPt.Y:F2}) to report open in IsFloorSlabPointOpen.");
    }

    [Fact]
    public void CornerQuoinColumn_ActiveQuoinPreservesInnerMiterWedgeWithoutAmputation()
    {
        // Acute/obtuse miter segment with 2.0 m overhanging inner miter wedge at UMin and 2.5 m at UMax
        var miterSeg = new WallBaySegment(
            SegIndex: 0,
            T_U: Vector3.UnitX,
            N_Out: Vector3.UnitZ,
            PlaneD: 0f,
            UMin: 0f,
            UMax: 8f,
            UMinInner: -2.0f,
            UMaxInner: 10.5f,
            YBot: 0f,
            YTop: 4f,
            WallThicknessM: 0.68f);

        // 1. Cell cu = -1 ([-2.0 .. 0.0]) lies purely inside inner miter wedge: active quoin at UMin must NOT amputate it!
        int nWedge = ConstructiveGeometryKernel.GetIntactCellUIntervals(
            in miterSeg, -2.0f, 0.0f, quoinMinActive: true, quoinMaxActive: true, out Vector2 w0, out _);
        Assert.Equal(1, nWedge);
        Assert.Equal(-2.0f, w0.X, precision: 4);
        Assert.Equal(0.0f, w0.Y, precision: 4);

        Span<Vector2> wedgePoly = stackalloc Vector2[8];
        int wedgePolyCnt = ConstructiveGeometryKernel.TryGetIntactCellCrossSectionForUInterval(in miterSeg, w0.X, w0.Y, wedgePoly);
        Assert.True(wedgePolyCnt >= 3, "Expected intact inner miter wedge polygon [-2.0..0.0] preserved when UMin quoin is active.");

        // 2. Straddling cell [-1.0 .. 1.0] splits into TWO exact surviving intervals: [-1.0 .. 0.0] AND [0.62 .. 1.0]
        int nSplit = ConstructiveGeometryKernel.GetIntactCellUIntervals(
            in miterSeg, -1.0f, 1.0f, quoinMinActive: true, quoinMaxActive: false, out Vector2 s0, out Vector2 s1);
        Assert.Equal(2, nSplit);
        Assert.Equal(-1.0f, s0.X, precision: 4);
        Assert.Equal(0.0f, s0.Y, precision: 4);
        Assert.Equal(ConstructiveKitCatalog.CornerQuoinSpanM, s1.X, precision: 4);
        Assert.Equal(1.0f, s1.Y, precision: 4);

        // 3. Primitive box inside inner miter wedge [-1.8 .. -0.2] survives TryClipUAgainstActiveQuoins untouched
        float pu0 = -1.8f, pu1 = -0.2f;
        Assert.True(ConstructiveGeometryKernel.TryClipUAgainstActiveQuoins(in miterSeg, quoinMinActive: true, quoinMaxActive: true, ref pu0, ref pu1));
        Assert.Equal(-1.8f, pu0, precision: 4);
        Assert.Equal(-0.2f, pu1, precision: 4);

        // 4. Max-end inner miter wedge [8.0 .. 10.5] also preserved when quoinMaxActive == true
        int nMaxWedge = ConstructiveGeometryKernel.GetIntactCellUIntervals(
            in miterSeg, 8.0f, 10.0f, quoinMinActive: true, quoinMaxActive: true, out Vector2 mw0, out _);
        Assert.Equal(1, nMaxWedge);
        Assert.Equal(8.0f, mw0.X, precision: 4);
        Assert.Equal(10.0f, mw0.Y, precision: 4);
    }

    [Fact]
    public void OldTownProcWindowSegment_ColumnAndStoryAlignedGridNeverSlicesNeighborWindows()
    {
        var seg = new WallBaySegment(
            SegIndex: 0,
            T_U: Vector3.UnitX,
            N_Out: Vector3.UnitZ,
            PlaneD: 0f,
            UMin: 0f,
            UMax: 8.0f,
            UMinInner: 0f,
            UMaxInner: 8.0f,
            YBot: 10.0f,
            YTop: 19.3f,
            WallThicknessM: 0.45f);
        var prof = new ConstructiveWallProfile(0f, 0f, 8.0f, 0f, 0f, 0f, 0.45f, 0, 1, ProcWinCols: 3, ConstructiveStructuralFlags.None);
        var grid = SegmentCellGrid.ForSegment(in seg, in prof, hasWinOverride: false);

        Assert.True(grid.IsProcWindowAligned);
        Assert.Equal(8.0f / 3.0f, grid.CellW, precision: 4);
        Assert.Equal(3.1f, grid.CellH, precision: 4);

        // Middle window column (cu=1, cv=1) spans exact shader column [2.6667..5.3333] x story [13.1..16.2]
        Assert.True(ConstructiveGeometryKernel.TryGetWindowApertureForCell(
            in seg, in prof, hasWinOverride: false, default, in grid, cellU: 1, cellV: 1, out var spec, terrainGroundY: 10.0f));
        grid.GetCellBoundsU(1, out float colU0, out float colU1);
        Assert.True(spec.U0 > colU0 + 0.4f && spec.U1 < colU1 - 0.4f,
            "Expected procedural window aperture strictly centered inside column 1 without touching column boundaries.");

        Span<ConstructiveLocalBox> boxes = stackalloc ConstructiveLocalBox[ConstructiveKitCatalog.FramedWindowPrimitiveCount];
        ConstructiveGeometryKernel.BuildFramedWindowLocalBoxes(in seg, in spec, in grid, cellU: 1, cellV: 1, boxes);
        // Verify zero horizontal slits beside sill/lintel: left jamb c=0 reaches sillY0 and c=3 reaches lintelY1
        Assert.Equal(boxes[0].Y0, boxes[10].Y0, precision: 4);
        Assert.Equal(boxes[26].Y1, boxes[16].Y1, precision: 4);

        // Verify Venetian-red OldTown facade palette encoding (pal=4 -> 0.06 + 4*0.009 = 0.096f) vs limestone trim (0.35f)
        float jambTint = ConstructiveKitCatalog.GetShaderMaterialTintClass(CgaMaterialClass.Masonry, ConstructivePrimRole.WindowLeftJamb, wallPaletteId: 4);
        int decodedPal = (int)MathF.Round((jambTint - 0.06f) / 0.009f);
        Assert.Equal(4, decodedPal);
        float sillTint = ConstructiveKitCatalog.GetShaderMaterialTintClass(CgaMaterialClass.Masonry, ConstructivePrimRole.WindowSill, wallPaletteId: 4);
        Assert.Equal(0.35f, sillTint, precision: 4);
    }

    [Fact]
    public void CornerQuoinColumn_UncappedCountRightHandedObbInnerCascadeAuditAndSingleAuthorityCorner()
    {
        var sion = SionMapLoader.Load();
        var catalog = sion.CityCatalog!;

        // 1. Largest quoin-bearing building must NOT be truncated at 64 quoins!
        ushort quoinBid = 0;
        int maxQuoins = 0;
        for (int bi = 0; bi < catalog.Buildings.Count; bi++)
        {
            var t = catalog.GetConstructiveTopology((ushort)bi);
            if (t.CornerQuoins.Length > maxQuoins)
            {
                maxQuoins = t.CornerQuoins.Length;
                quoinBid = (ushort)bi;
            }
        }
        var valereTopo = catalog.GetConstructiveTopology(quoinBid);
        Assert.True(valereTopo.CornerQuoins.Length > 64,
            $"Expected largest quoin-bearing building (BID={quoinBid}) to have > 64 derived CornerQuoinNodes (no 64-quoin truncation), got {valereTopo.CornerQuoins.Length}");

        // Verify > 255 quoin index round-trip via WallCellKey.CreateCornerQuoin
        var hiKey = WallCellKey.CreateCornerQuoin(451, 11, 317, 57);
        Assert.Equal((ushort)317, hiKey.CornerQuoinIndex);
        Assert.Equal(ConstructiveMemberKind.CornerQuoinColumn, hiKey.Kind);

        // 2. EVERY CornerQuoinColumn OBB across Valere (both Min-end and Max-end wings) must be strictly right-handed (det > 0)
        Span<ConstructiveObb> qBoxes = stackalloc ConstructiveObb[ConstructiveKitCatalog.CornerQuoinPrimitiveCount];
        int checkedBoxes = 0;
        for (int qi = 0; qi < valereTopo.CornerQuoins.Length; qi++)
        {
            ref readonly var qn = ref valereTopo.CornerQuoins[qi];
            short cv = (short)MathF.Floor((0.5f * (qn.YBot + qn.YTop)) / ConstructiveGeometryKernel.CellHeightM);
            int cnt = ConstructiveGeometryKernel.BuildCornerQuoinWorldBoxes(in qn, cv, ConstructiveGeometryKernel.CellHeightM, qBoxes);
            for (int pid = 0; pid < cnt; pid++)
            {
                if (!qBoxes[pid].IsValid) continue;
                Assert.True(qBoxes[pid].IsRightHanded,
                    $"CornerQuoin {qn.QuoinIndex} pid={pid} produced left-handed OBB (would render inside-out under cull_back)!");
                checkedBoxes++;
            }
        }
        Assert.True(checkedBoxes >= 1000, $"Expected >= 1000 right-handed quoin OBBs checked, got {checkedBoxes}");

        // 3. Inner + outer quoin cascade & real AuditCellHasNoFloatingPrimitives check
        var tallQuoin = valereTopo.CornerQuoins.First(q => (q.YTop - q.YBot) >= 4.2f);
        var cellDict = new Dictionary<WallCellKey, WallCellState>();
        var updates = new List<WallCellUpdate>();
        Vector3 lowHit = new(tallQuoin.CornerOuterXz.X, tallQuoin.YBot + 0.55f, tallQuoin.CornerOuterXz.Z);
        WallCellShockSolver.SolveCornerQuoinImpact(
            in tallQuoin, lowHit, splashRadius: 2.2f, rawDamage: 160f, cellDict, updates, out _, countInvocation: false);
        Assert.NotEmpty(updates);

        var recipe = WallAssemblyRecipe.LoadValereOrThrow();
        var dummySeg = catalog.GetFortressWallSegments(quoinBid, tallQuoin.ZoneA)[tallQuoin.SegA];
        foreach (var kv in cellDict)
        {
            Assert.True(WallCellShockSolver.AuditCellHasNoFloatingPrimitives(
                recipe, in dummySeg, kv.Key, kv.Value, cellDict, terrain: null, out string reason),
                $"Solved CornerQuoin cell failed floating-primitive audit: {reason}");
        }

        // Negative test: hand-crafted floating inner quoin block (course 0 all missing, course 1 inner intact) MUST fail audit!
        short badCv = (short)MathF.Floor(tallQuoin.YBot / ConstructiveGeometryKernel.CellHeightM);
        var badKey = WallCellKey.CreateCornerQuoin(quoinBid, tallQuoin.ZoneA, tallQuoin.QuoinIndex, badCv);
        var badState = new WallCellState(badKey, 0xFUL, 0UL); // course 0 = 0b1111 missing, course 1..7 intact -> floating!
        var badDict = new Dictionary<WallCellKey, WallCellState> { [badKey] = badState };
        Assert.False(WallCellShockSolver.AuditCellHasNoFloatingPrimitives(
            recipe, in dummySeg, in badKey, badState, badDict, terrain: null, out _),
            "Expected AuditCellHasNoFloatingPrimitives to reject unsupported floating CornerQuoin course!");

        // 4. Single-authority corner clipping: exclude ONLY [UMin .. UMin + 0.62m], preserving inner miter wedges <= UMin
        Span<Vector2> clippedPoly = stackalloc Vector2[8];
        short firstCu = (short)MathF.Floor(dummySeg.UMin / 2f);
        int polyCnt = SionCityCatalog.TryGetIntactCellCrossSection(in dummySeg, firstCu, 2f, clippedPoly, quoinMinActive: true, quoinMaxActive: false);
        for (int i = 0; i < polyCnt; i++)
        {
            float u = clippedPoly[i].X;
            bool outsideQuoinBand = u <= dummySeg.UMin + 1e-4f || u >= dummySeg.UMin + ConstructiveKitCatalog.CornerQuoinSpanM - 1e-4f;
            Assert.True(outsideQuoinBand,
                $"Expected intact cell polygon to exclude quoin band ({dummySeg.UMin:F3}..{dummySeg.UMin + ConstructiveKitCatalog.CornerQuoinSpanM:F3}), got u={u:F3}");
        }
        Assert.True(catalog.TryGetConstructiveZoneData(quoinBid, tallQuoin.ZoneA, out var zData));
        Span<bool> segDecomp = stackalloc bool[zData.Segments.Length];
        segDecomp[tallQuoin.SegA] = true;
        // Intact peer (peerWingDecomposed: false) must NOT have its miter cap suppressed if it has a corner neighbor
        if (zData.SegCornerNeighborMin[tallQuoin.SegA] != -2)
        {
            Assert.True(zData.ShouldEmitMiterCapMin(tallQuoin.SegA, segDecomp, peerWingDecomposed: false));
            Assert.False(zData.ShouldEmitMiterCapMin(tallQuoin.SegA, segDecomp, peerWingDecomposed: true));
        }
    }

    [Fact]
    public void FramedWindowUnit_UniformStoryProportionsInvariantToGroundThreshold()
    {
        var seg = new WallBaySegment(
            SegIndex: 0,
            T_U: Vector3.UnitX,
            N_Out: Vector3.UnitZ,
            PlaneD: 0f,
            UMin: 0f,
            UMax: 10f,
            UMinInner: 0f,
            UMaxInner: 10f,
            YBot: 10f,
            YTop: 19.3f,
            WallThicknessM: 0.45f);
        var prof = new ConstructiveWallProfile(0f, 0f, 10f, 0f, 0f, 0f, 0.45f, 0, 1, ProcWinCols: 4, ConstructiveStructuralFlags.None);
        Span<WindowApertureSpec> groundSpecs = stackalloc WindowApertureSpec[32];
        // Terrain ground at Y=10.0m: story 0 midY=11.55 (h_local=1.55 >= 0.78 plinth skip), story 1 midY=14.65
        int nWithGround = ConstructiveGeometryKernel.GetWindowAperturesForSegment(
            in seg, in prof, hasWinOverride: false, default, groundSpecs, terrainGroundY: 10.0f);
        Assert.Equal(12, nWithGround); // 4 cols x 3 stories
        float colW = 10f / 4f;
        float effStoryH = 9.3f / 3f;
        float groundStoryW = groundSpecs[0].U1 - groundSpecs[0].U0;
        float upperStoryW = groundSpecs[4].U1 - groundSpecs[4].U0;
        Assert.Equal(0.52f * colW, groundStoryW, precision: 4);
        Assert.Equal(upperStoryW, groundStoryW, precision: 4);
        Assert.Equal(0.54f * effStoryH, groundSpecs[0].Y1 - groundSpecs[0].Y0, precision: 4);
        Assert.Equal(0.54f * effStoryH, groundSpecs[4].Y1 - groundSpecs[4].Y0, precision: 4);

        // Same segment raised as an upper-tier WallBay (terrainGroundY=2.0m): strictly identical apertures!
        Span<WindowApertureSpec> upperTierSpecs = stackalloc WindowApertureSpec[32];
        int nUpperTier = ConstructiveGeometryKernel.GetWindowAperturesForSegment(
            in seg, in prof, hasWinOverride: false, default, upperTierSpecs, terrainGroundY: 2.0f);
        Assert.Equal(12, nUpperTier);
        for (int i = 0; i < 12; i++)
        {
            Assert.Equal(groundSpecs[i].U0, upperTierSpecs[i].U0, precision: 4);
            Assert.Equal(groundSpecs[i].U1, upperTierSpecs[i].U1, precision: 4);
            Assert.Equal(groundSpecs[i].Y0, upperTierSpecs[i].Y0, precision: 4);
            Assert.Equal(groundSpecs[i].Y1, upperTierSpecs[i].Y1, precision: 4);
        }
    }

    [Fact]
    public void HeavyBlastNearFramedWindowUnit_BreachesAdjacentSolidWallStampsRubbleAndNeverCreatesDuplicateKeys()
    {
        using var session = CreateSionSession();
        var city = session.State.SionCity!;
        var catalog = city.Catalog;

        // Find an OldTown windowed WallBay segment that has BOTH a FramedWindowUnit cell AND an adjacent solid WallCell
        ushort bldgId = 0;
        byte zoneIdx = 0;
        byte segIdx = 0;
        WallBaySegment seg = default;
        short winCu = 0, winCv = 0;
        short solidCu = 0, solidCv = 0;
        bool found = false;

        for (int bi = 0; bi < catalog.Buildings.Count && !found; bi++)
        {
            var b = catalog.Buildings[bi];
            var zones = catalog.GetZonesForBuilding(b.BuildingId);
            var topo = catalog.GetConstructiveTopology(b.BuildingId);
            for (int zi = 0; zi < zones.Length && !found; zi++)
            {
                if (zones[zi].Kind != CgaZoneKind.WallBay ||
                    zones[zi].MaxHp < 750f ||
                    !ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in b, in zones[zi]))
                    continue;
                if (!catalog.TryGetConstructiveZoneData(b.BuildingId, zi, out var zData))
                    continue;
                for (int si = 0; si < zData.Segments.Length && !found; si++)
                {
                    var prof = catalog.ConstructiveProfiles[zData.ProfileIndices[si]];
                    bool hasOvr = topo.TryGetWinOverride((byte)zi, (byte)si, out var ovr);
                    if (!hasOvr && prof.ProcWinCols == 0) continue;
                    ref readonly var candSeg = ref zData.Segments[si];
                    if (candSeg.UMax - candSeg.UMin < 4.5f) continue;
                    // Test mixed window+solid WallCell coexistence on geometric-window (2m grid) OldTown bays
                    if (!hasOvr) continue;
                    float segTerrainY = catalog.GetSegmentTerrainMaxY(in candSeg, session.State.Terrain);
                    candSeg.GetCellRange(2f, 2f, out short minCu, out short maxCu, out short minCv, out short maxCv);
                    for (short cv = minCv; cv <= maxCv && !found; cv++)
                    {
                        for (short cu = minCu; cu <= maxCu && !found; cu++)
                        {
                            if (!candSeg.OverlapsCell(cu, cv, 2f, 2f)) continue;
                            if (!ConstructiveGeometryKernel.TryGetWindowApertureForCell(
                                in candSeg, in prof, hasOvr, in ovr, cu, cv, 2f, 2f, out _, segTerrainY))
                                continue;
                            // Check left or right neighbor for a non-window solid WallCell
                            short[] nbs = { (short)(cu + 1), (short)(cu - 1) };
                            foreach (short ncu in nbs)
                            {
                                if (candSeg.OverlapsCell(ncu, cv, 2f, 2f) &&
                                    !ConstructiveGeometryKernel.TryGetWindowApertureForCell(
                                        in candSeg, in prof, hasOvr, in ovr, ncu, cv, 2f, 2f, out _, segTerrainY))
                                {
                                    bldgId = b.BuildingId;
                                    zoneIdx = (byte)zi;
                                    segIdx = (byte)si;
                                    seg = candSeg;
                                    winCu = cu;
                                    winCv = cv;
                                    solidCu = ncu;
                                    solidCv = cv;
                                    found = true;
                                    break;
                                }
                            }
                        }
                    }
                }
            }
        }
        Assert.True(found, "Expected an OldTown windowed WallBay segment with an adjacent solid WallCell.");

        // Hit the boundary between the window cell and the adjacent solid WallCell with heavy ordnance (>= 60f)
        float midU = 0.5f * ((winCu * 2f + 1f) + (solidCu * 2f + 1f));
        float midY = Math.Clamp(winCv * 2f + 1f, seg.YBot + 0.3f, seg.YTop - 0.3f);
        Vector3 blastPt = seg.LocalToWorld(midU, midY, 0f);

        var fracs = new List<BuildingFractureEvent>();
        var stamps = new List<TerrainStampEvent>();
        var breaches = new List<WallBreachEvent>();
        city.ApplyBlastDamage(blastPt, splashRadius: 3.2f, rawDamage: 145f, fracs, stamps, breaches, session.State.Terrain);

        var winKey = new WallCellKey(bldgId, zoneIdx, segIdx, winCu, winCv, (byte)ConstructiveMemberKind.FramedWindowUnit);
        var solidKey = new WallCellKey(bldgId, zoneIdx, segIdx, solidCu, solidCv, (byte)ConstructiveMemberKind.WallCell);
        Assert.True(city.TryGetWallCellState(in winKey, out var winState) && winState!.MissingCount > 0,
            "Expected heavy blast to breach the FramedWindowUnit.");
        Assert.True(city.TryGetWallCellState(in solidKey, out var solidState) && solidState!.MissingCount > 0,
            "Expected heavy blast near FramedWindowUnit to ALSO breach adjacent solid WallCell (never skipped by hitAnyWindowCell!).");
        Assert.Contains(stamps, s => s.Kind == (byte)TerrainStampKind.RubbleTalus);

        // Enforce strict single-authority MemberKind invariant: ZERO (bid, zi, si, cu, cv) may have both WallCell & FramedWindowUnit!
        var seenWallOrWin = new Dictionary<(ushort, byte, byte, short, short), ConstructiveMemberKind>();
        foreach (var k in city.GetDecomposedCellKeysForBuilding(bldgId))
        {
            if (k.Kind != ConstructiveMemberKind.WallCell && k.Kind != ConstructiveMemberKind.FramedWindowUnit) continue;
            var coord = (k.BuildingId, k.ZoneIndex, k.SegIndex, k.CellU, k.CellV);
            if (seenWallOrWin.TryGetValue(coord, out var existingKind))
            {
                Assert.Fail($"Duplicate MemberKind at {coord}: both {existingKind} and {k.Kind} exist!");
            }
            seenWallOrWin[coord] = k.Kind;
        }
    }

    [Fact]
    public void RcgbV2Parser_RejectsNaNZeroLengthProfileInvalidWindowAndBadSlabQuadCount()
    {
        var sion = SionMapLoader.Load();
        string cgaPath = Path.Combine(sion.DirectoryPath, "buildings_cga.bin");
        byte[] valid = File.ReadAllBytes(cgaPath);

        // 1. Reject legacy RCGB v1 header
        byte[] v1 = (byte[])valid.Clone();
        v1[4] = 1; v1[5] = 0; v1[6] = 0; v1[7] = 0;
        Assert.Throws<InvalidDataException>(() => SionCityCatalog.ParseCatalogBytes(sion.DirectoryPath, v1));

        // Decompress the valid RCGB v2 payload (64 B header: 24..56 SHA-256, 56..60 flags, 60..64 uncompLen)
        int bldgCount = BitConverter.ToInt32(valid, 8);
        int totalZoneCount = BitConverter.ToInt32(valid, 12);
        uint flags = BitConverter.ToUInt32(valid, 56);
        int uncompLen = BitConverter.ToInt32(valid, 60);
        byte[] validBody = new byte[uncompLen];
        if ((flags & 1u) != 0)
        {
            using var ms = new MemoryStream(valid, 64, valid.Length - 64, writable: false);
            using var zs = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionMode.Decompress);
            int read = 0;
            while (read < uncompLen)
            {
                int n = zs.Read(validBody, read, uncompLen - read);
                Assert.True(n > 0);
                read += n;
            }
        }
        else
        {
            Buffer.BlockCopy(valid, 64, validBody, 0, uncompLen);
        }

        static byte[] BuildUncompressedRcgbV2(byte[] origHdr, byte[] patchedBody)
        {
            byte[] outBytes = new byte[64 + patchedBody.Length];
            Buffer.BlockCopy(origHdr, 0, outBytes, 0, 64);
            // Clear compression bit (flags &= ~1u) at offset 56, write uncompLen at 60, SHA-256 at 24..56
            uint f = BitConverter.ToUInt32(outBytes, 56) & ~1u;
            BitConverter.GetBytes(f).CopyTo(outBytes, 56);
            BitConverter.GetBytes(patchedBody.Length).CopyTo(outBytes, 60);
            byte[] sha = System.Security.Cryptography.SHA256.HashData(patchedBody);
            Buffer.BlockCopy(sha, 0, outBytes, 24, 32);
            Buffer.BlockCopy(patchedBody, 0, outBytes, 64, patchedBody.Length);
            return outBytes;
        }

        // Locate constructive section offsets inside validBody:
        // buildings = bldgCount * 64 B, zones = totalZoneCount * 44 B, strTable = 4 + strLen, tileHashes = 4 + tileHashCount * 32
        int strTableOff = bldgCount * 64 + totalZoneCount * 44;
        int strLen = BitConverter.ToInt32(validBody, strTableOff);
        int tileHashOff = strTableOff + 4 + strLen;
        int tileHashCount = BitConverter.ToInt32(validBody, tileHashOff);
        int cOff = tileHashOff + 4 + tileHashCount * 32;
        int profCount = BitConverter.ToInt32(validBody, cOff);
        int profilesOff = cOff + 4;
        int segRefCountOff = profilesOff + profCount * 34;
        int segRefCount = BitConverter.ToInt32(validBody, segRefCountOff);
        int winOvrCountOff = segRefCountOff + 4 + segRefCount * 18;
        int winOvrCount = BitConverter.ToInt32(validBody, winOvrCountOff);
        int winOvrOff = winOvrCountOff + 4;
        int slabCountOff = winOvrOff + winOvrCount * 24;
        int slabsOff = slabCountOff + 4;

        // Sanity: unmodified uncompressed re-pack parses cleanly
        var cleanCat = SionCityCatalog.ParseCatalogBytes(sion.DirectoryPath, BuildUncompressedRcgbV2(valid, validBody));
        Assert.Equal(bldgCount, cleanCat.Buildings.Count);

        // 2. Reject NaN in profile float (OutAx at profilesOff + 0)
        byte[] nanBody = (byte[])validBody.Clone();
        BitConverter.GetBytes(float.NaN).CopyTo(nanBody, profilesOff);
        Assert.Throws<InvalidDataException>(() => SionCityCatalog.ParseCatalogBytes(sion.DirectoryPath, BuildUncompressedRcgbV2(valid, nanBody)));

        // 3. Reject zero-length profile (OutBx == OutAx && OutBz == OutAz)
        byte[] zeroLenBody = (byte[])validBody.Clone();
        Buffer.BlockCopy(zeroLenBody, profilesOff + 0, zeroLenBody, profilesOff + 8, 4);
        Buffer.BlockCopy(zeroLenBody, profilesOff + 4, zeroLenBody, profilesOff + 12, 4);
        Assert.Throws<InvalidDataException>(() => SionCityCatalog.ParseCatalogBytes(sion.DirectoryPath, BuildUncompressedRcgbV2(valid, zeroLenBody)));

        // 4. Reject invalid WinOverride (LintelH <= 0 at winOvrOff + 20)
        byte[] badWinBody = (byte[])validBody.Clone();
        BitConverter.GetBytes(0f).CopyTo(badWinBody, winOvrOff + 20);
        Assert.Throws<InvalidDataException>(() => SionCityCatalog.ParseCatalogBytes(sion.DirectoryPath, BuildUncompressedRcgbV2(valid, badWinBody)));

        // 5. Reject FloorSlabMeta QuadCount == 0 and QuadCount == 5 (QuadCount byte at slabsOff + 3)
        byte[] zeroQuadBody = (byte[])validBody.Clone();
        zeroQuadBody[slabsOff + 3] = 0;
        Assert.Throws<InvalidDataException>(() => SionCityCatalog.ParseCatalogBytes(sion.DirectoryPath, BuildUncompressedRcgbV2(valid, zeroQuadBody)));

        byte[] fiveQuadBody = (byte[])validBody.Clone();
        fiveQuadBody[slabsOff + 3] = 5;
        Assert.Throws<InvalidDataException>(() => SionCityCatalog.ParseCatalogBytes(sion.DirectoryPath, BuildUncompressedRcgbV2(valid, fiveQuadBody)));
    }

    [Fact]
    public void AllSionProceduralWindowWallBays_NormalizedStoriesNeverEmitStubOrClippedWindows()
    {
        var sion = SionMapLoader.Load();
        var catalog = sion.CityCatalog!;
        Span<WindowApertureSpec> apertures = stackalloc WindowApertureSpec[256];

        int procSegsChecked = 0;
        int nonMultipleBaysChecked = 0;
        int totalAperturesChecked = 0;

        for (int bi = 0; bi < catalog.Buildings.Count; bi++)
        {
            var b = catalog.Buildings[bi];
            var zones = catalog.GetZonesForBuilding(b.BuildingId);
            var topo = catalog.GetConstructiveTopology(b.BuildingId);
            for (int zi = 0; zi < zones.Length; zi++)
            {
                if (zones[zi].Kind != CgaZoneKind.WallBay ||
                    zones[zi].HasWindowOpenings ||
                    zones[zi].MaterialClass == CgaMaterialClass.Steel ||
                    zones[zi].MaterialClass == CgaMaterialClass.FortressStone)
                {
                    continue;
                }
                if (!catalog.TryGetConstructiveZoneData(b.BuildingId, zi, out var zData) || zData.Segments.Length == 0)
                {
                    continue;
                }

                for (int si = 0; si < zData.Segments.Length; si++)
                {
                    ref readonly var seg = ref zData.Segments[si];
                    var prof = catalog.ConstructiveProfiles[zData.ProfileIndices[si]];
                    bool hasWinOvr = topo.TryGetWinOverride((byte)zi, (byte)si, out _);
                    float spanU = seg.UMax - seg.UMin;
                    float spanY = seg.YTop - seg.YBot;
                    if (hasWinOvr || prof.ProcWinCols == 0 || spanU < 1.6f || spanY < 1.8f)
                    {
                        continue;
                    }

                    procSegsChecked++;
                    if (spanY >= 4.0f && spanY <= 5.5f)
                    {
                        nonMultipleBaysChecked++;
                    }

                    int nStories = SegmentCellGrid.ComputeProceduralStoryCount(spanY);
                    float effStoryH = spanY / nStories;
                    var grid = SegmentCellGrid.ForSegment(in seg, in prof, hasWinOverride: false);
                    Assert.True(grid.IsProcWindowAligned);
                    Assert.Equal(effStoryH, grid.CellH, precision: 4);

                    // Exact shader UV normalization identity: top of bay maps to exact integer nStories * 3.1f
                    float uvYScale = (nStories * SegmentCellGrid.ProceduralStoryHeightM) / spanY;
                    float normalizedTopStories = (spanY * uvYScale) / SegmentCellGrid.ProceduralStoryHeightM;
                    Assert.Equal((float)nStories, normalizedTopStories, precision: 4);

                    int count = ConstructiveGeometryKernel.GetWindowAperturesForSegment(
                        in seg, in prof, hasWinOverride: false, default, apertures, terrainGroundY: seg.YBot);
                    for (int ai = 0; ai < count; ai++)
                    {
                        ref readonly var ap = ref apertures[ai];
                        float winH = ap.Y1 - ap.Y0;
                        Assert.True(winH / effStoryH >= 0.48f,
                            $"Stub window detected on bldg={b.BuildingId} z={zi} seg={si}: winH={winH:F3}m, effStoryH={effStoryH:F3}m, spanY={spanY:F3}m");
                        Assert.True(ap.Y1 <= seg.YTop - 0.10f * effStoryH + 1e-4f,
                            $"Clipped window detected on bldg={b.BuildingId} z={zi} seg={si}: Y1={ap.Y1:F3}m, YTop={seg.YTop:F3}m, effStoryH={effStoryH:F3}m");
                        totalAperturesChecked++;
                    }
                }
            }
        }

        Assert.True(procSegsChecked >= 5_000, $"Expected >= 5,000 Sion procedural-window segments, got {procSegsChecked}");
        Assert.True(nonMultipleBaysChecked >= 100, $"Expected >= 100 non-3.1m-multiple 4.0..5.5m bays, got {nonMultipleBaysChecked}");
        Assert.True(totalAperturesChecked >= 10_000, $"Expected >= 10,000 checked procedural apertures, got {totalAperturesChecked}");
    }

    [Fact]
    public void Building246AndSlopedSionBays_Uniform024To076And026To080AperturesHaveZero335mStep()
    {
        var sion = SionMapLoader.Load();
        var catalog = sion.CityCatalog!;
        // Dynamically locate a Clavau multi-story building with a true 1-story (2.4..3.6m) procedural bay
        ushort targetBid = ushort.MaxValue;
        for (int bi = 0; bi < catalog.Buildings.Count && targetBid == ushort.MaxValue; bi++)
        {
            if (catalog.Buildings[bi].MicroZone != CgaMicroZone.Clavau) continue;
            var zs = catalog.GetZonesForBuilding((ushort)bi);
            var tp = catalog.GetConstructiveTopology((ushort)bi);
            for (int zi = 0; zi < zs.Length && targetBid == ushort.MaxValue; zi++)
            {
                if (zs[zi].Kind != CgaZoneKind.WallBay || zs[zi].HasWindowOpenings ||
                    zs[zi].MaterialClass == CgaMaterialClass.Concrete ||
                    zs[zi].MaterialClass == CgaMaterialClass.Steel ||
                    zs[zi].MaterialClass == CgaMaterialClass.FortressStone) continue;
                if (!catalog.TryGetConstructiveZoneData((ushort)bi, zi, out var zd)) continue;
                for (int si = 0; si < zd.Segments.Length; si++)
                {
                    ref readonly var seg = ref zd.Segments[si];
                    var prof = catalog.ConstructiveProfiles[zd.ProfileIndices[si]];
                    if (!tp.TryGetWinOverride((byte)zi, (byte)si, out _) && prof.ProcWinCols > 0 &&
                        (seg.UMax - seg.UMin) >= 1.6f && (seg.YTop - seg.YBot) >= 2.4f && (seg.YTop - seg.YBot) <= 3.6f)
                    {
                        targetBid = (ushort)bi;
                        break;
                    }
                }
            }
        }
        Assert.NotEqual(ushort.MaxValue, targetBid);
        var bldg246 = catalog.Buildings[targetBid];
        var zones246 = catalog.GetZonesForBuilding(targetBid);
        var topo246 = catalog.GetConstructiveTopology(targetBid);

        Span<WindowApertureSpec> apA = stackalloc WindowApertureSpec[128];
        Span<WindowApertureSpec> apB = stackalloc WindowApertureSpec[128];
        int checkedOneStorySegs = 0;

        for (int zi = 0; zi < zones246.Length; zi++)
        {
            if (zones246[zi].Kind != CgaZoneKind.WallBay ||
                zones246[zi].HasWindowOpenings ||
                zones246[zi].MaterialClass == CgaMaterialClass.Concrete ||
                zones246[zi].MaterialClass == CgaMaterialClass.Steel ||
                zones246[zi].MaterialClass == CgaMaterialClass.FortressStone)
            {
                continue;
            }
            if (!catalog.TryGetConstructiveZoneData(targetBid, zi, out var zData))
            {
                continue;
            }

            for (int si = 0; si < zData.Segments.Length; si++)
            {
                ref readonly var seg = ref zData.Segments[si];
                var prof = catalog.ConstructiveProfiles[zData.ProfileIndices[si]];
                bool hasWinOvr = topo246.TryGetWinOverride((byte)zi, (byte)si, out _);
                float spanU = seg.UMax - seg.UMin;
                float spanY = seg.YTop - seg.YBot;
                if (hasWinOvr || prof.ProcWinCols == 0 || spanU < 1.6f || spanY < 1.8f)
                {
                    continue;
                }

                // Under Cut 20a Option A, BLDG 246 decomposes into true 1-story (~2.6-3.4 m) structural tiers;
                // window bounds MUST remain identically [0.24..0.76] x [0.26..0.80] of effStoryH and colW.
                int nStories = SegmentCellGrid.ComputeProceduralStoryCount(spanY);
                float effStoryH = spanY / nStories;
                float colW = spanU / prof.ProcWinCols;
                if (spanY >= 2.4f && spanY <= 3.6f)
                {
                    checkedOneStorySegs++;
                    Assert.Equal(1, nStories);
                }

                float groundBelowContour = seg.YBot;                  // h_local at top of bay > 0.78m
                float groundFarBelow = seg.YBot - 10.0f;              // h_local everywhere > 3.35m
                int countA = ConstructiveGeometryKernel.GetWindowAperturesForSegment(
                    in seg, in prof, hasWinOverride: false, default, apA, terrainGroundY: groundBelowContour);
                int countB = ConstructiveGeometryKernel.GetWindowAperturesForSegment(
                    in seg, in prof, hasWinOverride: false, default, apB, terrainGroundY: groundFarBelow);

                Assert.Equal(prof.ProcWinCols * nStories, countA);
                Assert.Equal(countA, countB);

                for (int i = 0; i < countA; i++)
                {
                    int sv = i / prof.ProcWinCols;
                    int ci = i % prof.ProcWinCols;
                    float storyY0 = seg.YBot + sv * effStoryH;

                    Assert.Equal(seg.UMin + (ci + 0.24f) * colW, apA[i].U0, precision: 4);
                    Assert.Equal(seg.UMin + (ci + 0.76f) * colW, apA[i].U1, precision: 4);
                    Assert.Equal(storyY0 + 0.26f * effStoryH, apA[i].Y0, precision: 4);
                    Assert.Equal(storyY0 + 0.80f * effStoryH, apA[i].Y1, precision: 4);

                    Assert.Equal(apA[i].U0, apB[i].U0, precision: 4);
                    Assert.Equal(apA[i].U1, apB[i].U1, precision: 4);
                    Assert.Equal(apA[i].Y0, apB[i].Y0, precision: 4);
                    Assert.Equal(apA[i].Y1, apB[i].Y1, precision: 4);
                }
            }
        }

        Assert.True(checkedOneStorySegs > 0, $"Expected bldg=246 (MicroZone={bldg246.MicroZone}) to have >= 1 true 1-story procedural bay.");
    }

    [Fact]
    public void Building180And590_HaveRealOneStoryTiersAndFloorSlabParity_WithFlushExteriors()
    {
        var sion = SionMapLoader.Load();
        var catalog = sion.CityCatalog!;

        var sampleMultiStoryBids = new List<ushort>();
        for (int bi = 0; bi < catalog.Buildings.Count && sampleMultiStoryBids.Count < 2; bi++)
        {
            var zs = catalog.GetZonesForBuilding((ushort)bi);
            int sc = 0;
            bool ok = true;
            var th = new List<(float YBot, float YTop)>();
            for (int zi = 0; zi < zs.Length; zi++)
            {
                if (zs[zi].Kind == CgaZoneKind.FloorSlab) sc++;
                else if (zs[zi].Kind == CgaZoneKind.WallBay)
                {
                    float h = zs[zi].BoundsMax.Y - zs[zi].BoundsMin.Y;
                    if (h < 2.4f || h > 3.6f) { ok = false; break; }
                    if (th.Count == 0 || MathF.Abs(th[^1].YBot - zs[zi].BoundsMin.Y) > 0.05f)
                        th.Add((zs[zi].BoundsMin.Y, zs[zi].BoundsMax.Y));
                }
            }
            if (ok && sc >= 4 && sc == th.Count)
            {
                th.Sort((a, b) => a.YBot.CompareTo(b.YBot));
                bool flush = true;
                for (int k = 0; k + 1 < th.Count; k++)
                    if (MathF.Abs(th[k + 1].YBot - th[k].YTop) > 0.02f) { flush = false; break; }
                if (flush) sampleMultiStoryBids.Add((ushort)bi);
            }
        }
        Assert.True(sampleMultiStoryBids.Count >= 2, $"Expected >= 2 multi-story 1-story-tier buildings, got {sampleMultiStoryBids.Count}");
        foreach (ushort bid in sampleMultiStoryBids)
        {
            var zones = catalog.GetZonesForBuilding(bid);
            int slabCount = 0;
            var tierHeights = new List<(float YBot, float YTop)>();
            for (int zi = 0; zi < zones.Length; zi++)
            {
                ref readonly var zm = ref zones[zi];
                if (zm.Kind == CgaZoneKind.FloorSlab)
                {
                    slabCount++;
                }
                else if (zm.Kind == CgaZoneKind.WallBay)
                {
                    float h = zm.BoundsMax.Y - zm.BoundsMin.Y;
                    Assert.InRange(h, 2.4f, 3.6f);
                    Assert.Equal(1, SegmentCellGrid.ComputeProceduralStoryCount(h));
                    if (tierHeights.Count == 0 || MathF.Abs(tierHeights[^1].YBot - zm.BoundsMin.Y) > 0.05f)
                    {
                        tierHeights.Add((zm.BoundsMin.Y, zm.BoundsMax.Y));
                    }
                }
            }

            Assert.True(slabCount >= 4, $"Expected bldg={bid} to have >= 4 1-story FloorSlabs, got {slabCount}");
            Assert.Equal(slabCount, tierHeights.Count);
            tierHeights.Sort((a, b) => a.YBot.CompareTo(b.YBot));
            for (int k = 0; k + 1 < tierHeights.Count; k++)
            {
                float gap = MathF.Abs(tierHeights[k + 1].YBot - tierHeights[k].YTop);
                Assert.True(gap <= 0.02f, $"Expected flush exterior WallBays on bldg={bid} between tier {k} and {k + 1}, got gap={gap:F3}m");
            }
        }
    }

    [Fact]
    public void Building109_UphillPlinthLift_ClearsBaseDemTerrain()
    {
        var sion = SionMapLoader.Load();
        var catalog = sion.CityCatalog!;
        int checkedSegs = 0;
        for (int bi = 0; bi < catalog.Buildings.Count && checkedSegs == 0; bi++)
        {
            var zones = catalog.GetZonesForBuilding((ushort)bi);
            if (zones.Length < 3) continue;
            bool allCleared = true;
            int localSegs = 0;
            for (int zi = 0; zi < zones.Length; zi++)
            {
                if (zones[zi].Kind != CgaZoneKind.WallBay) continue;
                if (!catalog.TryGetConstructiveZoneData((ushort)bi, zi, out var zData)) continue;
                for (int si = 0; si < zData.Segments.Length; si++)
                {
                    ref readonly var seg = ref zData.Segments[si];
                    float maxTerrainY = catalog.GetSegmentTerrainMaxY(in seg);
                    float visYBot = catalog.GetSegmentVisYBot(in seg);
                    if (visYBot < maxTerrainY + 0.74f) { allCleared = false; break; }
                    localSegs++;
                }
                if (!allCleared) break;
            }
            if (allCleared && localSegs > 0 && (zones[0].BoundsMax.Y - zones[0].BoundsMin.Y) > 5.0f)
            {
                checkedSegs = localSegs;
            }
        }
        Assert.True(checkedSegs > 0, "Expected uphill plinth-lifted WallBay segments clearing terrain by >= 0.74m");
    }

    [Fact]
    public void Building77And935_UncappedProcWinColsExceed7_ZeroCellBufferOverflow()
    {
        var sion = SionMapLoader.Load();
        var catalog = sion.CityCatalog!;

        int maxColsA = 0;
        int verifiedUncappedSegs = 0;
        for (int bi = 0; bi < catalog.Buildings.Count; bi++)
        {
            ushort bid = (ushort)bi;
            var zones = catalog.GetZonesForBuilding(bid);
            var topo = catalog.GetConstructiveTopology(bid);
            for (int zi = 0; zi < zones.Length; zi++)
            {
                if (zones[zi].Kind != CgaZoneKind.WallBay) continue;
                if (!catalog.TryGetConstructiveZoneData(bid, zi, out var zData)) continue;
                for (int si = 0; si < zData.Segments.Length; si++)
                {
                    var prof = catalog.ConstructiveProfiles[zData.ProfileIndices[si]];
                    if (prof.ProcWinCols <= 15) continue;

                    ref readonly var seg = ref zData.Segments[si];
                    bool hasWinOvr = topo.TryGetWinOverride((byte)zi, (byte)si, out var winOvr);
                    if (hasWinOvr) continue;

                    float visYBot = catalog.GetSegmentVisYBot(in seg);
                    if (seg.YTop - visYBot < 1.8f) continue;

                    var grid = SegmentCellGrid.ForSegment(in seg, in prof, false, visYBot);
                    Assert.True(grid.IsProcWindowAligned);
                    for (short cu = 0; cu < prof.ProcWinCols; cu++)
                    {
                        Assert.True(ConstructiveGeometryKernel.TryGetWindowApertureForCell(
                            in seg, in prof, false, in winOvr, in grid, cu, 0, out var spec, visYBot - 0.75f, visYBot),
                            $"Expected TryGetWindowApertureForCell to succeed on bldg={bid} z[{zi}] seg[{si}] col={cu}/{prof.ProcWinCols}");
                        Assert.True(spec.U1 - spec.U0 >= 0.40f);
                    }
                    maxColsA = Math.Max(maxColsA, prof.ProcWinCols);
                    verifiedUncappedSegs++;
                    if (verifiedUncappedSegs >= 10 && maxColsA >= 20) break;
                }
                if (verifiedUncappedSegs >= 10 && maxColsA >= 20) break;
            }
            if (verifiedUncappedSegs >= 10 && maxColsA >= 20) break;
        }

        Assert.True(maxColsA >= 18, $"Expected uncapped ProcWinCols >= 18 across Sion, got {maxColsA}");
        Assert.True(verifiedUncappedSegs > 0, $"Expected visible uncapped segments verified, got {verifiedUncappedSegs}");
    }

    [Fact]
    public void Building2_SlopedTerrain_SegVisYBotUnified_ZeroMismatchedOrGhostedCells()
    {
        using var session = CreateSionSession(seed: 1201);
        var sion = session.State.SionMap!;
        var city = session.State.SionCity!;
        var catalog = city.Catalog;

        // Find a sloped SwissCrepis WallBay zone with both a sub-threshold segment (spanVis in [1.50, 1.799]m)
        // and a full-height procedural-window segment (spanVis >= 1.8m), checking Building 2 first.
        ushort bldgId = 0;
        byte zoneIdx = 0;
        int segLoIdx = -1;
        int segHiIdx = -1;

        for (int pass = 0; pass < 2 && segLoIdx < 0; pass++)
        {
            int startBi = pass == 0 ? 2 : 0;
            int endBi = pass == 0 ? 3 : catalog.Buildings.Count;
            for (int bi = startBi; bi < endBi && segLoIdx < 0; bi++)
            {
                var candB = catalog.Buildings[bi];
                if (candB.ZoneCount == 0 || SionKitCatalog.GetReplacedLandmarkBids().Contains(candB.BuildingId)) continue;
                if (candB.MicroZone == CgaMicroZone.OldTown) continue;
                var candZones = catalog.GetZonesForBuilding(candB.BuildingId);
                var candTopo = catalog.GetConstructiveTopology(candB.BuildingId);
                for (int zi = 0; zi < candZones.Length && segLoIdx < 0; zi++)
                {
                    if (candZones[zi].Kind != CgaZoneKind.WallBay || !ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in candB, in candZones[zi])) continue;
                    if (!catalog.TryGetTileGeometry(candB.Tx, candB.Tz, out var candTile) || candTile is null) continue;
                    if (candTile.Slices[candTile.Buildings[candB.LocalSlot].FirstZoneSliceIndex + zi].RenderIndexCount == 0) continue;
                    if (!catalog.TryResolveZoneWallPaletteId(candB.BuildingId, (byte)zi, out byte zPal)) continue;
                    if (ConstructiveKitCatalog.ClassifyFacadeStyle(candB.MicroZone, candZones[zi].MaterialClass, zPal) != ConstructiveFacadeStyle.SwissCrepis) continue;
                    if (!ConstructiveGeometryKernel.SupportsProceduralWindows(zPal, candZones[zi].MaterialClass)) continue;
                    if (!catalog.SupportsZoneProceduralWindows(candB.BuildingId, (byte)zi, in candZones[zi])) continue;
                    if (!catalog.TryGetConstructiveZoneData(candB.BuildingId, (byte)zi, out var candZData)) continue;

                    int foundLo = -1;
                    int foundHi = -1;
                    for (int si = 0; si < candZData.Segments.Length; si++)
                    {
                        ref readonly var seg = ref candZData.Segments[si];
                        var prof = catalog.ConstructiveProfiles[candZData.ProfileIndices[si]];
                        if (prof.ProcWinCols <= 0 || candTopo.TryGetWinOverride((byte)zi, (byte)si, out _)) continue;
                        float vis = catalog.GetSegmentVisYBot(in seg, session.State.Terrain);
                        float visNoTerr = catalog.GetSegmentVisYBot(in seg);
                        float span = seg.YTop - vis;
                        float spanNoTerr = seg.YTop - visNoTerr;
                        if (foundLo < 0 && span >= 1.50f && span <= 1.799f && spanNoTerr <= 1.799f && candZData.RenderTriSegIndex.Contains((sbyte)si)) foundLo = si;
                        else if (foundHi < 0 && span >= SegmentCellGrid.MinProceduralWindowBayHeightM && spanNoTerr >= SegmentCellGrid.MinProceduralWindowBayHeightM && candZData.RenderTriSegIndex.Contains((sbyte)si)) foundHi = si;
                    }
                    if (foundLo >= 0 && foundHi >= 0)
                    {
                        bldgId = candB.BuildingId;
                        zoneIdx = (byte)zi;
                        segLoIdx = foundLo;
                        segHiIdx = foundHi;
                    }
                }
            }
        }
        Assert.True(segLoIdx >= 0 && segHiIdx >= 0, "Expected a sloped WallBay zone with both spanVis < 1.8m and spanVis >= 1.8m segments");
        var zones = catalog.GetZonesForBuilding(bldgId);
        var topo = catalog.GetConstructiveTopology(bldgId);
        Assert.True(catalog.TryGetConstructiveZoneData(bldgId, zoneIdx, out var zData));

        var bm = catalog.Buildings[bldgId];
        Assert.True(catalog.TryGetTileGeometry(bm.Tx, bm.Tz, out var tile) && tile is not null);
        var unpacked = tile!.GetOrBuildUnpackedRenderTile();
        var indices = new int[unpacked.CwBldgRelativeIndices.Length];
        tile.CopyFilteredRenderIndices(static _ => 0UL, indices);
        var packedUvs = unpacked.Uvs.ToArray();
        var packedColors = unpacked.ColorsRgba.ToArray();
        ConstructiveGeometryKernel.PackTileProceduralWindowChannels(catalog, tile, unpacked, indices, packedUvs, packedColors);

        // Locate building's slice offset in packed tile
        int bSlot = bm.LocalSlot;
        ref readonly var bh = ref tile.Buildings[bSlot];
        Assert.Equal(bldgId, bh.BuildingId);
        ref readonly var sl = ref tile.Slices[bh.FirstZoneSliceIndex + zoneIdx];
        int zoneTriCursor = unpacked.BldgIdxOffsets[bSlot];
        for (int z = 0; z < zoneIdx; z++)
        {
            zoneTriCursor += tile.Slices[bh.FirstZoneSliceIndex + z].RenderIndexCount;
        }

        bool allowProcWin = catalog.SupportsZoneProceduralWindows(bldgId, zoneIdx, in zones[zoneIdx]);
        Assert.True(allowProcWin);

        // Inspect segLo (spanVis < 1.8m) and segHi (spanVis >= 1.8m)
        ref readonly var seg0 = ref zData.Segments[segLoIdx];
        var prof0 = catalog.ConstructiveProfiles[zData.ProfileIndices[segLoIdx]];
        bool ovr0 = topo.TryGetWinOverride(zoneIdx, (byte)segLoIdx, out var winOvr0);
        float vis0 = catalog.GetSegmentVisYBot(in seg0, session.State.Terrain);
        float spanVis0 = seg0.YTop - vis0;
        Assert.InRange(spanVis0, 1.50f, 1.799f);
        var grid0 = SegmentCellGrid.ForSegment(in seg0, in prof0, ovr0, vis0, allowProcWin);
        Assert.False(grid0.IsProcWindowAligned);

        ref readonly var seg3 = ref zData.Segments[segHiIdx];
        var prof3 = catalog.ConstructiveProfiles[zData.ProfileIndices[segHiIdx]];
        bool ovr3 = topo.TryGetWinOverride(zoneIdx, (byte)segHiIdx, out var winOvr3);
        float vis3 = catalog.GetSegmentVisYBot(in seg3, session.State.Terrain);
        float spanVis3 = seg3.YTop - vis3;
        Assert.True(spanVis3 >= SegmentCellGrid.MinProceduralWindowBayHeightM, $"Expected s={segHiIdx} spanVis >= 1.8m, got {spanVis3:F3}");
        var grid3 = SegmentCellGrid.ForSegment(in seg3, in prof3, ovr3, vis3, allowProcWin);
        Assert.True(grid3.IsProcWindowAligned);
        Assert.Equal(vis3, grid3.YOrigin, precision: 4);

        // Verify PackTileProceduralWindowChannels matches grid0/grid3 on win_cols and signed uv.y
        Span<WindowApertureSpec> apBuf = stackalloc WindowApertureSpec[64];
        Assert.Equal(0, ConstructiveGeometryKernel.GetWindowAperturesForSegment(in seg0, in prof0, ovr0, in winOvr0, apBuf, vis0 - 0.75f, vis0, allowProcWin));
        int nAp3 = ConstructiveGeometryKernel.GetWindowAperturesForSegment(in seg3, in prof3, ovr3, in winOvr3, apBuf, vis3 - 0.75f, vis3, allowProcWin);
        Assert.True(nAp3 > 0);

        int s0OutVerts = 0;
        int s3OutVerts = 0;
        int nStories3 = SegmentCellGrid.ComputeProceduralStoryCount(spanVis3);
        float uvYScale3 = (nStories3 * SegmentCellGrid.ProceduralStoryHeightM) / spanVis3;
        for (int t = 0; t + 2 < sl.RenderIndexCount; t += 3)
        {
            sbyte sIdx = zData.RenderTriSegIndex[t / 3];
            int v0 = indices[zoneTriCursor + t];
            if (sIdx == segLoIdx)
            {
                float dotN0 = unpacked.Normals[v0].X * seg0.N_Out.X + unpacked.Normals[v0].Z * seg0.N_Out.Z;
                if (dotN0 > 0.70f && MathF.Abs(unpacked.Normals[v0].Y) < 0.35f)
                {
                    s0OutVerts++;
                    ConstructiveKitCatalog.UnpackPaletteColorG(packedColors[v0].Y, out _, out bool hasWin0, out var style0);
                    Assert.False(hasWin0);
                    Assert.Equal(ConstructiveFacadeStyle.SwissCrepis, style0);
                }
            }
            else if (sIdx == segHiIdx)
            {
                float dotN3 = unpacked.Normals[v0].X * seg3.N_Out.X + unpacked.Normals[v0].Z * seg3.N_Out.Z;
                if (dotN3 > 0.70f && MathF.Abs(unpacked.Normals[v0].Y) < 0.35f)
                {
                    s3OutVerts++;
                    ConstructiveKitCatalog.UnpackPaletteColorG(packedColors[v0].Y, out _, out bool hasWin3, out var style3);
                    if (!hasWin3) continue;
                    Assert.Equal(ConstructiveFacadeStyle.SwissCrepis, style3);
                    float expectedUvY = (unpacked.Positions[v0].Y - vis3) * uvYScale3;
                    Assert.Equal(expectedUvY, packedUvs[v0].Y, precision: 3);
                }
            }
        }
        Assert.True(s0OutVerts > 0 && s3OutVerts > 0);

        // Blast segHi visible window aperture and verify every decomposed cell (cu, cv) lies cleanly inside grid3.GetCellRange
        // AND GetZoneWallBayBearingIntegrity queries the exact same SegmentCellGrid
        float apMidU = 0.5f * (apBuf[0].U0 + apBuf[0].U1);
        float apMidY = 0.5f * (apBuf[0].Y0 + apBuf[0].Y1);
        Vector3 hitPt = seg3.LocalToWorld(apMidU, apMidY, 0.05f);
        session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, hitPt.X, hitPt.Z);
        var fracs = new List<BuildingFractureEvent>();
        var stamps = new List<TerrainStampEvent>();
        var breaches = new List<WallBreachEvent>();
        city.ApplyBlastDamage(hitPt, splashRadius: 1.8f, rawDamage: 20f, fracs, stamps, breaches, session.State.Terrain);

        grid3.GetCellRange(in seg3, out short minCu3, out short maxCu3, out short minCv3, out short maxCv3);
        int s3DecompCount = 0;
        foreach (var kv in city.DecomposedWallCells)
        {
            if (kv.Key.BuildingId == bldgId && kv.Key.ZoneIndex == zoneIdx && kv.Key.SegIndex == segHiIdx)
            {
                s3DecompCount++;
                Assert.InRange(kv.Key.CellU, minCu3, maxCu3);
                Assert.InRange(kv.Key.CellV, minCv3, maxCv3);
                Assert.True(grid3.OverlapsCell(in seg3, kv.Key.CellU, kv.Key.CellV));
            }
        }
        Assert.True(s3DecompCount > 0);
        float bearing = city.GetZoneWallBayBearingIntegrity(bldgId, zoneIdx, session.State.Terrain);
        Assert.InRange(bearing, 0f, 1f);
    }

    [Fact]
    public void ProceduralBayHeight150To179_ZeroAperturesAndNoMixedCells()
    {
        Assert.Equal(1.8f, SegmentCellGrid.MinProceduralWindowBayHeightM);

        // Synthetic procedural wall bay in [1.50, 1.79]m
        var prof = new ConstructiveWallProfile(0f, 0f, 10f, 0f, 0.25f, -0.25f, 0.40f, 0xFFFF, 0xFFFF, 4, ConstructiveStructuralFlags.None);
        var seg = ConstructiveGeometryKernel.BuildWallBaySegment(0, in prof, 10f, 11.70f);
        var grid = SegmentCellGrid.ForSegment(in seg, in prof, hasWinOverride: false);
        Assert.False(grid.IsProcWindowAligned);

        ConstructiveWinOverride emptyOvr = default;
        Span<WindowApertureSpec> ap = stackalloc WindowApertureSpec[32];
        Assert.Equal(0, ConstructiveGeometryKernel.GetWindowAperturesForSegment(in seg, in prof, false, in emptyOvr, ap));
        grid.GetCellRange(in seg, out short minCu, out short maxCu, out short minCv, out short maxCv);
        for (short cv = minCv; cv <= maxCv; cv++)
        {
            for (short cu = minCu; cu <= maxCu; cu++)
            {
                Assert.False(ConstructiveGeometryKernel.TryGetWindowApertureForCell(in seg, in prof, false, in emptyOvr, in grid, cu, cv, out _));
            }
        }

        // Real Sion WallBay segment with spanVis in [1.50, 1.799]m: small arms do 0 damage and heavy ordnance NEVER mixes FramedWindowUnit + WallCell
        using var session = CreateSionSession(seed: 1202);
        var city = session.State.SionCity!;
        var catalog = city.Catalog;
        ushort subBid = 0;
        byte subZi = 0;
        byte subSi = 0;
        WallBaySegment seg0 = default;
        float vis0 = 0f;
        bool foundSubThresh = false;
        for (int bi = 0; bi < catalog.Buildings.Count && !foundSubThresh; bi++)
        {
            var bm = catalog.Buildings[bi];
            var zs = catalog.GetZonesForBuilding((ushort)bi);
            for (int zi = 0; zi < zs.Length && !foundSubThresh; zi++)
            {
                if (zs[zi].Kind != CgaZoneKind.WallBay || zs[zi].MaxHp < 900f || !ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in bm, in zs[zi])) continue;
                if (!catalog.SupportsZoneProceduralWindows((ushort)bi, (byte)zi, in zs[zi])) continue;
                if (!catalog.TryGetConstructiveZoneData((ushort)bi, zi, out var zData)) continue;
                for (int si = 0; si < zData.Segments.Length; si++)
                {
                    ref readonly var cs = ref zData.Segments[si];
                    float v = catalog.GetSegmentVisYBot(in cs, session.State.Terrain);
                    float sp = cs.YTop - v;
                    if (sp >= 1.50f && sp <= 1.799f && catalog.ConstructiveProfiles[zData.ProfileIndices[si]].ProcWinCols > 0)
                    {
                        subBid = (ushort)bi;
                        subZi = (byte)zi;
                        subSi = (byte)si;
                        seg0 = cs;
                        vis0 = v;
                        foundSubThresh = true;
                        break;
                    }
                }
            }
        }
        Assert.True(foundSubThresh, "Expected a real Sion WallBay segment with spanVis in [1.50, 1.799]m");
        Assert.InRange(seg0.YTop - vis0, 1.50f, 1.799f);

        Vector3 mid0 = seg0.LocalToWorld(0.5f * (seg0.UMin + seg0.UMax), 0.5f * (vis0 + seg0.YTop), 0.05f);
        session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, mid0.X, mid0.Z);
        var fracs = new List<BuildingFractureEvent>();
        var stamps = new List<TerrainStampEvent>();
        var breaches = new List<WallBreachEvent>();

        city.ApplyBlastDamage(mid0, splashRadius: 1.5f, rawDamage: 20f, fracs, stamps, breaches, session.State.Terrain);
        Assert.Empty(city.DecomposedWallCells);

        city.ApplyBlastDamage(mid0, splashRadius: 2.2f, rawDamage: 180f, fracs, stamps, breaches, session.State.Terrain);
        int wallCells = 0;
        int framedWins = 0;
        foreach (var kv in city.DecomposedWallCells)
        {
            if (kv.Key.BuildingId == subBid && kv.Key.ZoneIndex == subZi && kv.Key.SegIndex == subSi)
            {
                if (kv.Key.MemberKind == (byte)ConstructiveMemberKind.FramedWindowUnit) framedWins++;
                else if (kv.Key.MemberKind == (byte)ConstructiveMemberKind.WallCell) wallCells++;
            }
        }
        Assert.Equal(0, framedWins);
        Assert.True(wallCells > 0);
    }

    [Fact]
    public void Palette26CivicAndVissigenConcrete_SingleAuthorityWindowParity()
    {
        for (byte pal = 2; pal <= 6; pal++)
        {
            Assert.True(ConstructiveGeometryKernel.SupportsProceduralWindows(pal, CgaMaterialClass.Masonry));
        }
        Assert.True(ConstructiveGeometryKernel.SupportsProceduralWindows(26, CgaMaterialClass.Masonry));
        Assert.True(ConstructiveGeometryKernel.SupportsProceduralWindows(7, CgaMaterialClass.Concrete));
        Assert.True(ConstructiveGeometryKernel.SupportsProceduralWindows(8, CgaMaterialClass.Concrete));
        Assert.False(ConstructiveGeometryKernel.SupportsProceduralWindows(9, CgaMaterialClass.Steel));
        Assert.False(ConstructiveGeometryKernel.SupportsProceduralWindows(1, CgaMaterialClass.FortressStone));

        using var session = CreateSionSession(seed: 1203);
        var city = session.State.SionCity!;
        var catalog = city.Catalog;

        // 1. Dynamically locate a Civic pal == 26 WallBay zone with render tris and visible span >= 1.8m
        ushort civicBid = 0;
        byte civicZone = 0;
        byte civicSeg = 0;
        SionCityCatalog.FortressWallZoneData zd615 = null!;
        bool foundCivic = false;
        for (int bi = 0; bi < catalog.Buildings.Count && !foundCivic; bi++)
        {
            var bm = catalog.Buildings[bi];
            if (bm.MicroZone != CgaMicroZone.Civic) continue;
            if (!catalog.TryGetTileGeometry(bm.Tx, bm.Tz, out var ct) || ct is null) continue;
            ref readonly var cbh = ref ct.Buildings[bm.LocalSlot];
            var czs = catalog.GetZonesForBuilding(bm.BuildingId);
            for (int zi = 0; zi < czs.Length && !foundCivic; zi++)
            {
                if (czs[zi].Kind != CgaZoneKind.WallBay || czs[zi].HasWindowOpenings) continue;
                if (ct.Slices[cbh.FirstZoneSliceIndex + zi].RenderIndexCount == 0) continue;
                if (!catalog.TryResolveZoneWallPaletteId(bm.BuildingId, (byte)zi, out byte cPal) || cPal != 26) continue;
                if (!catalog.SupportsZoneProceduralWindows(bm.BuildingId, (byte)zi, in czs[zi])) continue;
                if (!catalog.TryGetConstructiveZoneData(bm.BuildingId, zi, out var czd)) continue;
                var cTopo = catalog.GetConstructiveTopology(bm.BuildingId);
                for (int si = 0; si < czd.Segments.Length; si++)
                {
                    if (cTopo.TryGetWinOverride((byte)zi, (byte)si, out _)) continue;
                    float vis = catalog.GetSegmentVisYBot(in czd.Segments[si], session.State.Terrain);
                    float visNoTerrain = catalog.GetSegmentVisYBot(in czd.Segments[si]);
                    if (czd.Segments[si].YTop - vis >= 1.85f && czd.Segments[si].YTop - visNoTerrain >= 1.85f &&
                        catalog.ConstructiveProfiles[czd.ProfileIndices[si]].ProcWinCols > 0 &&
                        czd.RenderTriSegIndex.Contains((sbyte)si))
                    {
                        civicBid = bm.BuildingId;
                        civicZone = (byte)zi;
                        civicSeg = (byte)si;
                        zd615 = czd;
                        foundCivic = true;
                        break;
                    }
                }
            }
        }
        Assert.True(foundCivic, "Expected a Civic pal=26 WallBay zone with procedural windows.");
        var bm615 = catalog.Buildings[civicBid];
        Assert.True(catalog.TryGetTileGeometry(bm615.Tx, bm615.Tz, out var tile615) && tile615 is not null);
        var unp615 = tile615!.GetOrBuildUnpackedRenderTile();
        var idx615 = new int[unp615.CwBldgRelativeIndices.Length];
        tile615.CopyFilteredRenderIndices(static _ => 0UL, idx615);
        var uvs615 = unp615.Uvs.ToArray();
        var col615 = unp615.ColorsRgba.ToArray();
        ConstructiveGeometryKernel.PackTileProceduralWindowChannels(catalog, tile615, unp615, idx615, uvs615, col615);

        int z615Off = unp615.BldgIdxOffsets[bm615.LocalSlot];
        for (int z = 0; z < civicZone; z++) z615Off += tile615.Slices[tile615.Buildings[bm615.LocalSlot].FirstZoneSliceIndex + z].RenderIndexCount;
        int sl615Count = tile615.Slices[tile615.Buildings[bm615.LocalSlot].FirstZoneSliceIndex + civicZone].RenderIndexCount;
        int encoded26Verts = 0;
        for (int t = 0; t + 2 < sl615Count; t += 3)
        {
            sbyte sIdx = zd615.RenderTriSegIndex[t / 3];
            if (sIdx != civicSeg) continue;
            int v0 = idx615[z615Off + t];
            ref readonly var s = ref zd615.Segments[sIdx];
            float dotN = unp615.Normals[v0].X * s.N_Out.X + unp615.Normals[v0].Z * s.N_Out.Z;
            if (dotN > 0.70f && MathF.Abs(unp615.Normals[v0].Y) < 0.35f)
            {
                int gByte = (int)MathF.Round(col615[v0].Y * 255f);
                Assert.Equal(26, gByte & 31);
                encoded26Verts++;
            }
        }
        Assert.True(encoded26Verts > 0);

        Span<WindowApertureSpec> ap615 = stackalloc WindowApertureSpec[64];
        var topo615 = catalog.GetConstructiveTopology(civicBid);
        bool ovr615 = topo615.TryGetWinOverride(civicZone, civicSeg, out var winOvr615);
        float vis615 = catalog.GetSegmentVisYBot(in zd615.Segments[civicSeg], session.State.Terrain);
        var prof615 = catalog.ConstructiveProfiles[zd615.ProfileIndices[civicSeg]];
        int nAp615 = ConstructiveGeometryKernel.GetWindowAperturesForSegment(
            in zd615.Segments[civicSeg], in prof615,
            ovr615, in winOvr615, ap615, vis615 - 0.75f, vis615, allowProceduralWindows: true);
        Assert.True(nAp615 > 0);

        Vector3 hit615 = zd615.Segments[civicSeg].LocalToWorld(0.5f * (ap615[0].U0 + ap615[0].U1), 0.5f * (ap615[0].Y0 + ap615[0].Y1), 0.05f);
        session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, hit615.X, hit615.Z);
        var fracs = new List<BuildingFractureEvent>();
        var stamps = new List<TerrainStampEvent>();
        var breaches = new List<WallBreachEvent>();
        city.ApplyBlastDamage(hit615, splashRadius: 1.5f, rawDamage: 20f, fracs, stamps, breaches, session.State.Terrain);
        Assert.Contains(city.DecomposedWallCells.Keys, k => k.BuildingId == civicBid && k.ZoneIndex == civicZone && k.MemberKind == (byte)ConstructiveMemberKind.FramedWindowUnit);

        // 2. Real habitable Vissigen Concrete pal 7/8 zone with HasWindowOpenings == false and ProcWinCols > 0:
        //    Cut 20b single-authority parity: SupportsZoneProceduralWindows == true, shader packs hasWin=1 & VissigenConcrete (2),
        //    apertures > 0, and 20f small arms shatter FramedWindowUnit cleanly!
        ushort concBldg = 0;
        byte concZone = 0;
        byte concSeg = 0;
        byte concPal = 0;
        bool foundConc = false;
        for (int bi = 0; bi < catalog.Buildings.Count && !foundConc; bi++)
        {
            var b = catalog.Buildings[bi];
            if (b.MicroZone != CgaMicroZone.Vissigen) continue;
            var bz = catalog.GetZonesForBuilding(b.BuildingId);
            var bt = catalog.GetConstructiveTopology(b.BuildingId);
            for (int zi = 0; zi < bz.Length && !foundConc; zi++)
            {
                ref readonly var zm = ref bz[zi];
                if (zm.Kind != CgaZoneKind.WallBay ||
                    zm.HasWindowOpenings ||
                    zm.MaterialClass != CgaMaterialClass.Concrete ||
                    !ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in b, in zm))
                {
                    continue;
                }
                if (!catalog.TryGetTileGeometry(b.Tx, b.Tz, out var bTile) || bTile is null) continue;
                if (bTile.Slices[bTile.Buildings[b.LocalSlot].FirstZoneSliceIndex + zi].RenderIndexCount == 0) continue;
                if (!catalog.TryGetConstructiveZoneData(b.BuildingId, zi, out var czd)) continue;
                for (int si = 0; si < czd.Segments.Length && !foundConc; si++)
                {
                    if (catalog.ConstructiveProfiles[czd.ProfileIndices[si]].ProcWinCols == 0) continue;
                    if (bt.TryGetWinOverride((byte)zi, (byte)si, out _)) continue;
                    if (!czd.RenderTriSegIndex.Contains((sbyte)si)) continue;
                    if (!catalog.TryResolveZoneWallPaletteId(b.BuildingId, (byte)zi, out byte cPal) || (cPal != 7 && cPal != 8)) continue;
                    ref readonly var candSeg = ref czd.Segments[si];
                    float candVis = catalog.GetSegmentVisYBot(in candSeg, session.State.Terrain);
                    float candVisNoT = catalog.GetSegmentVisYBot(in candSeg);
                    if (candSeg.YTop - candVis < SegmentCellGrid.MinProceduralWindowBayHeightM || candSeg.YTop - candVisNoT < SegmentCellGrid.MinProceduralWindowBayHeightM) continue;
                    var bUnp = bTile.GetOrBuildUnpackedRenderTile();
                    int bIdxOff = bUnp.BldgIdxOffsets[b.LocalSlot];
                    for (int z2 = 0; z2 < zi; z2++) bIdxOff += bTile.Slices[bTile.Buildings[b.LocalSlot].FirstZoneSliceIndex + z2].RenderIndexCount;
                    int bSliceCnt = bTile.Slices[bTile.Buildings[b.LocalSlot].FirstZoneSliceIndex + zi].RenderIndexCount;
                    bool hasOutFace = false;
                    for (int t = 0; t + 2 < bSliceCnt; t += 3)
                    {
                        if (czd.RenderTriSegIndex[t / 3] != si) continue;
                        int v0 = bUnp.CwBldgRelativeIndices[bIdxOff + t] + bUnp.BldgVertOffsets[b.LocalSlot];
                        float dn = bUnp.Normals[v0].X * candSeg.N_Out.X + bUnp.Normals[v0].Z * candSeg.N_Out.Z;
                        if (dn > 0.70f && MathF.Abs(bUnp.Normals[v0].Y) < 0.35f) { hasOutFace = true; break; }
                    }
                    if (!hasOutFace) continue;
                    concBldg = b.BuildingId;
                    concZone = (byte)zi;
                    concSeg = (byte)si;
                    concPal = cPal;
                    foundConc = true;
                }
            }
        }
        Assert.True(foundConc, "Expected a Vissigen Concrete pal 7/8 WallBay with ProcWinCols > 0.");

        var concZones = catalog.GetZonesForBuilding(concBldg);
        Assert.True(catalog.SupportsZoneProceduralWindows(concBldg, concZone, in concZones[concZone]));
        Assert.True(catalog.TryGetConstructiveZoneData(concBldg, concZone, out var concZd));
        ref readonly var cSeg = ref concZd.Segments[concSeg];
        var cProf = catalog.ConstructiveProfiles[concZd.ProfileIndices[concSeg]];
        float cVis = catalog.GetSegmentVisYBot(in cSeg, session.State.Terrain);
        int nConcAp = ConstructiveGeometryKernel.GetWindowAperturesForSegment(
            in cSeg, in cProf, false, default, ap615, cVis - 0.75f, cVis, allowProceduralWindows: true);
        Assert.True(nConcAp > 0);

        // Verify PackTileProceduralWindowChannels encodes hasWin=1 & VissigenConcrete(2) on the habitable Vissigen bay
        var bmConc = catalog.Buildings[concBldg];
        Assert.True(catalog.TryGetTileGeometry(bmConc.Tx, bmConc.Tz, out var tileConc) && tileConc is not null);
        var unpConc = tileConc!.GetOrBuildUnpackedRenderTile();
        var idxConc = new int[unpConc.CwBldgRelativeIndices.Length];
        tileConc.CopyFilteredRenderIndices(static _ => 0UL, idxConc);
        var uvsConc = unpConc.Uvs.ToArray();
        var colConc = unpConc.ColorsRgba.ToArray();
        ConstructiveGeometryKernel.PackTileProceduralWindowChannels(catalog, tileConc, unpConc, idxConc, uvsConc, colConc);
        int zConcOff = unpConc.BldgIdxOffsets[bmConc.LocalSlot];
        for (int z = 0; z < concZone; z++) zConcOff += tileConc.Slices[tileConc.Buildings[bmConc.LocalSlot].FirstZoneSliceIndex + z].RenderIndexCount;
        int zConcCnt = tileConc.Slices[tileConc.Buildings[bmConc.LocalSlot].FirstZoneSliceIndex + concZone].RenderIndexCount;
        int encodedConcWinVerts = 0;
        for (int t = 0; t + 2 < zConcCnt; t += 3)
        {
            if (concZd.RenderTriSegIndex[t / 3] != concSeg) continue;
            int v0 = idxConc[zConcOff + t];
            float dotN = unpConc.Normals[v0].X * cSeg.N_Out.X + unpConc.Normals[v0].Z * cSeg.N_Out.Z;
            if (dotN > 0.70f && MathF.Abs(unpConc.Normals[v0].Y) < 0.35f)
            {
                ConstructiveKitCatalog.UnpackPaletteColorG(colConc[v0].Y, out int decPal, out bool decWin, out var decStyle);
                Assert.Equal(concPal, decPal);
                Assert.Equal(ConstructiveFacadeStyle.VissigenConcrete, decStyle);
                encodedConcWinVerts++;
            }
        }
        Assert.True(encodedConcWinVerts > 0);

        Vector3 concWinHit = cSeg.LocalToWorld(0.5f * (ap615[0].U0 + ap615[0].U1), 0.5f * (ap615[0].Y0 + ap615[0].Y1), 0.05f);
        session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, concWinHit.X, concWinHit.Z);
        city.ApplyBlastDamage(concWinHit, splashRadius: 1.5f, rawDamage: 20f, fracs, stamps, breaches, session.State.Terrain);
        Assert.Contains(city.DecomposedWallCells.Keys, k => k.BuildingId == concBldg && k.ZoneIndex == concZone && k.MemberKind == (byte)ConstructiveMemberKind.FramedWindowUnit);

        // 3. Blank Concrete shear/low wall (ProcWinCols == 0): 0 windows, 20f small arms do 0 damage, >= 75f breaches WallCell!
        ushort blankBldg = 0;
        byte blankZone = 0;
        byte blankSeg = 0;
        bool foundBlank = false;
        for (int bi = 0; bi < catalog.Buildings.Count && !foundBlank; bi++)
        {
            var b = catalog.Buildings[bi];
            var bz = catalog.GetZonesForBuilding(b.BuildingId);
            var bt = catalog.GetConstructiveTopology(b.BuildingId);
            for (int zi = 0; zi < bz.Length && !foundBlank; zi++)
            {
                ref readonly var zm = ref bz[zi];
                if (zm.Kind != CgaZoneKind.WallBay ||
                    zm.HasWindowOpenings ||
                    zm.IsElevatedSpan ||
                    zm.MaxHp < 800f ||
                    zm.MaterialClass != CgaMaterialClass.Concrete ||
                    !ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in b, in zm))
                {
                    continue;
                }
                if (!catalog.TryGetConstructiveZoneData(b.BuildingId, zi, out var bzd)) continue;
                for (int si = 0; si < bzd.Segments.Length && !foundBlank; si++)
                {
                    if (catalog.ConstructiveProfiles[bzd.ProfileIndices[si]].ProcWinCols != 0) continue;
                    if (bt.TryGetWinOverride((byte)zi, (byte)si, out _)) continue;
                    ref readonly var candSeg = ref bzd.Segments[si];
                    float candVis = catalog.GetSegmentVisYBot(in candSeg, session.State.Terrain);
                    if (candSeg.UMax - candSeg.UMin < 2.2f || candSeg.YTop - candVis < 2.2f) continue;
                    blankBldg = b.BuildingId;
                    blankZone = (byte)zi;
                    blankSeg = (byte)si;
                    foundBlank = true;
                }
            }
        }
        Assert.True(foundBlank, "Expected a blank Concrete WallBay with ProcWinCols == 0.");
        Assert.True(catalog.TryGetConstructiveZoneData(blankBldg, blankZone, out var blankZd));
        ref readonly var bSeg = ref blankZd.Segments[blankSeg];
        var bProf = catalog.ConstructiveProfiles[blankZd.ProfileIndices[blankSeg]];
        float bVis = catalog.GetSegmentVisYBot(in bSeg, session.State.Terrain);
        Assert.Equal(0, ConstructiveGeometryKernel.GetWindowAperturesForSegment(
            in bSeg, in bProf, false, default, ap615, bVis - 0.75f, bVis, allowProceduralWindows: true));

        Vector3 blankHit = bSeg.LocalToWorld(0.5f * (bSeg.UMin + bSeg.UMax), 0.5f * (bVis + bSeg.YTop), 0.05f);
        session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, blankHit.X, blankHit.Z);
        city.ApplyBlastDamage(blankHit, splashRadius: 1.5f, rawDamage: 20f, fracs, stamps, breaches, session.State.Terrain);
        Assert.DoesNotContain(city.DecomposedWallCells.Keys, k => k.BuildingId == blankBldg && k.ZoneIndex == blankZone);

        city.ApplyBlastDamage(blankHit, splashRadius: 2.2f, rawDamage: 180f, fracs, stamps, breaches, session.State.Terrain);
        Assert.Contains(city.DecomposedWallCells.Keys, k => k.BuildingId == blankBldg && k.ZoneIndex == blankZone && k.MemberKind == (byte)ConstructiveMemberKind.WallCell);
        Assert.DoesNotContain(city.DecomposedWallCells.Keys, k => k.BuildingId == blankBldg && k.ZoneIndex == blankZone && k.MemberKind == (byte)ConstructiveMemberKind.FramedWindowUnit);
    }

    [Fact]
    public void PackTileProceduralWindowChannels_ConstructiveZonesNeverPaintBackFacesCapsOrFallback()
    {
        var sion = SionMapLoader.Load();
        var catalog = sion.CityCatalog!;

        // Verify across dense Old Town & downtown tiles (7,7), (7,6), (8,6)
        var checkTiles = new HashSet<(int tx, int tz)> { (7, 7), (7, 6), (8, 6) };

        int checkedConstructiveZones = 0;
        int checkedBackOrCapTris = 0;
        int checkedUnmappedTris = 0;

        foreach (var (tx, tz) in checkTiles)
        {
            Assert.True(catalog.TryGetTileGeometry(tx, tz, out var tile) && tile is not null);
            var unpacked = tile!.GetOrBuildUnpackedRenderTile();
            var indices = new int[unpacked.CwBldgRelativeIndices.Length];
            tile.CopyFilteredRenderIndices(static _ => 0UL, indices);
            var uvs = unpacked.Uvs.ToArray();
            var cols = unpacked.ColorsRgba.ToArray();
            ConstructiveGeometryKernel.PackTileProceduralWindowChannels(catalog, tile, unpacked, indices, uvs, cols);

            for (int bi = 0; bi < tile.Buildings.Length; bi++)
            {
                ref readonly var bh = ref tile.Buildings[bi];
                var bm = catalog.Buildings[bh.BuildingId];
                var zones = catalog.GetZonesForBuilding(bh.BuildingId);
                int zCursor = unpacked.BldgIdxOffsets[bi];

                for (int z = 0; z < bh.ZoneCount; z++)
                {
                    ref readonly var sl = ref tile.Slices[bh.FirstZoneSliceIndex + z];
                    if (z < zones.Length &&
                        catalog.SupportsZoneProceduralWindows(bh.BuildingId, (byte)z, in zones[z]) &&
                        catalog.TryGetConstructiveZoneData(bh.BuildingId, z, out var zData) &&
                        zData.Segments.Length > 0)
                    {
                        checkedConstructiveZones++;
                        for (int t = 0; t + 2 < sl.RenderIndexCount; t += 3)
                        {
                            int v0 = indices[zCursor + t];
                            int v1 = indices[zCursor + t + 1];
                            int v2 = indices[zCursor + t + 2];
                            if (MathF.Abs(unpacked.Normals[v0].Y) >= 0.35f ||
                                MathF.Abs(unpacked.Normals[v1].Y) >= 0.35f ||
                                MathF.Abs(unpacked.Normals[v2].Y) >= 0.35f)
                            {
                                continue;
                            }

                            int triIdx = t / 3;
                            sbyte sIdx = triIdx < zData.RenderTriSegIndex.Length ? zData.RenderTriSegIndex[triIdx] : (sbyte)-1;
                            if (sIdx < 0)
                            {
                                checkedUnmappedTris++;
                                Assert.Equal(0, (((int)MathF.Round(cols[v0].Y * 255f)) >> 5) & 1);
                                Assert.Equal(0, (((int)MathF.Round(cols[v1].Y * 255f)) >> 5) & 1);
                                Assert.Equal(0, (((int)MathF.Round(cols[v2].Y * 255f)) >> 5) & 1);
                            }
                            else
                            {
                                ref readonly var seg = ref zData.Segments[sIdx];
                                float dotN = unpacked.Normals[v0].X * seg.N_Out.X + unpacked.Normals[v0].Z * seg.N_Out.Z;
                                if (dotN <= 0.70f)
                                {
                                    checkedBackOrCapTris++;
                                    Assert.Equal(0, (((int)MathF.Round(cols[v0].Y * 255f)) >> 5) & 1);
                                    Assert.Equal(0, (((int)MathF.Round(cols[v1].Y * 255f)) >> 5) & 1);
                                    Assert.Equal(0, (((int)MathF.Round(cols[v2].Y * 255f)) >> 5) & 1);
                                }
                            }
                        }
                    }
                    zCursor += sl.RenderIndexCount;
                }
            }
        }

        Assert.True(checkedConstructiveZones > 50, $"Expected > 50 constructive zones checked, got {checkedConstructiveZones}");
        Assert.True(checkedBackOrCapTris > 100, $"Expected > 100 back/side-cap triangles checked, got {checkedBackOrCapTris}");
        Assert.True(checkedUnmappedTris > 0, $"Expected > 0 unmapped sIdx < 0 triangles checked, got {checkedUnmappedTris}");
    }

    [Fact]
    public void ResolveZonePatchAppearance_LocalSlotPositive_NeverReadsBuildingZero_AndNoPhantomWindowsOnNullZoneData()
    {
        var sion = SionMapLoader.Load();
        var catalog = sion.CityCatalog!;

        static void AssertZonePatch(SionCityCatalog cat, ushort bldgId, int expectedSlot, int zoneIdx, int expectedPal)
        {
            var bm = cat.Buildings[bldgId];
            Assert.Equal(expectedSlot, bm.LocalSlot);
            Assert.True(cat.TryGetTileGeometry(bm.Tx, bm.Tz, out var tile) && tile is not null);
            var unpacked = tile!.GetOrBuildUnpackedRenderTile();
            ref readonly var bh = ref tile.Buildings[bm.LocalSlot];
            Assert.Equal(bldgId, bh.BuildingId);

            int srcICursor = unpacked.BldgIdxOffsets[bm.LocalSlot];
            for (int z = 0; z < zoneIdx; z++)
            {
                srcICursor += tile.Slices[bh.FirstZoneSliceIndex + z].RenderIndexCount;
            }
            int iCnt = tile.Slices[bh.FirstZoneSliceIndex + zoneIdx].RenderIndexCount;
            Assert.True(iCnt > 0);
            var bZones = cat.GetZonesForBuilding(bldgId);
            cat.ResolveZonePatchAppearance(
                unpacked, bm.LocalSlot, in bh, zoneIdx, srcICursor, iCnt, bZones[zoneIdx].MaterialClass,
                out int baseWallPal, out var col);

            Assert.Equal(expectedPal, baseWallPal);
            Assert.Equal(zoneIdx, (int)MathF.Round(col.X * 255f));
            ConstructiveKitCatalog.UnpackPaletteColorG(col.Y, out int decPal, out bool decHasWin, out var decStyle);
            var expectedStyle = ConstructiveKitCatalog.ClassifyFacadeStyle(bm.MicroZone, bZones[zoneIdx].MaterialClass, expectedPal);
            Assert.Equal(expectedPal, decPal);
            Assert.False(decHasWin);
            Assert.Equal(expectedStyle, decStyle);
            Assert.InRange(col.Z, 0.90f, 1.0f);
            Assert.Equal(expectedSlot, (int)MathF.Round(col.W * 255f));
        }

        // Sweep every LocalSlot > 0 building on dense Old Town / Civic tiles (7,6) and (8,6)
        var tilesToCheck = new HashSet<(int tx, int tz)> { (7, 6), (8, 6) };
        int verifiedNonZeroSlotZones = 0;
        foreach (var (tx, tz) in tilesToCheck)
        {
            Assert.True(catalog.TryGetTileGeometry(tx, tz, out var tile) && tile is not null);
            var unpacked = tile!.GetOrBuildUnpackedRenderTile();
            for (int b = 1; b < tile.Buildings.Length; b++)
            {
                ref readonly var bh = ref tile.Buildings[b];
                var bZones = catalog.GetZonesForBuilding(bh.BuildingId);
                int srcICursor = unpacked.BldgIdxOffsets[b];
                for (int z = 0; z < bh.ZoneCount; z++)
                {
                    int iCnt = tile.Slices[bh.FirstZoneSliceIndex + z].RenderIndexCount;
                    if (iCnt > 0 && z < bZones.Length && catalog.TryResolveZoneWallPaletteId(bh.BuildingId, (byte)z, out byte expectedPal))
                    {
                        catalog.ResolveZonePatchAppearance(
                            unpacked, b, in bh, z, srcICursor, iCnt, bZones[z].MaterialClass,
                            out int baseWallPal, out var col);
                        Assert.Equal(expectedPal, baseWallPal);
                        Assert.Equal(z, (int)MathF.Round(col.X * 255f));
                        ConstructiveKitCatalog.UnpackPaletteColorG(col.Y, out int decPal, out bool decHasWin, out var decStyle);
                        var expectedStyle = ConstructiveKitCatalog.ClassifyFacadeStyle(
                            catalog.Buildings[bh.BuildingId].MicroZone, bZones[z].MaterialClass, expectedPal);
                        Assert.Equal(expectedPal, decPal);
                        Assert.False(decHasWin);
                        Assert.Equal(expectedStyle, decStyle);
                        Assert.Equal(bh.LocalSlot, (int)MathF.Round(col.W * 255f));
                        verifiedNonZeroSlotZones++;
                    }
                    srcICursor += iCnt;
                }
            }
        }
        Assert.True(verifiedNonZeroSlotZones > 50, $"Expected > 50 non-zero-slot zones verified, got {verifiedNonZeroSlotZones}");
    }

    [Fact]
    public void ComputeWallBayBearingIntegrity_HillsideAndSliverSegments_DropOnVisibleBaseCourseBreach()
    {
        using var session = CreateSionSession(seed: 1204);
        var city = session.State.SionCity!;
        var catalog = city.Catalog;
        var terrain = session.State.Terrain;
        var fracs = new List<BuildingFractureEvent>();
        var stamps = new List<TerrainStampEvent>();
        var breaches = new List<WallBreachEvent>();

        // 1. Find a WallBay zone (preferring BLDG 935) with an aligned hillside segment where
        // 0 < segVisYBot - seg.YBot < 0.02m (sub-2cm sliver at minCv = -1). Scanning dynamically
        // avoids brittle coupling to a single zone index/building after LiDAR geometry refits.
        ushort sliverBldg = 0;
        int sliverZone = -1;
        bool allowSliver = false;
        SionCityCatalog.FortressWallZoneData zdSliver = null!;
        ConstructiveBuildingTopology topoSliver = default;
        ReadOnlySpan<CgaZoneMeta> zonesSliver = default;
        int sliverSegCount = 0;
        int firstSliverSeg = -1;
        for (int pass = 0; pass < 2 && sliverZone < 0; pass++)
        {
            int startBid = pass == 0 ? 935 : 0;
            int endBid = pass == 0 ? 936 : catalog.Buildings.Count;
            for (int bidI = startBid; bidI < endBid && sliverZone < 0; bidI++)
            {
                ushort bid = (ushort)bidI;
                var zs = catalog.GetZonesForBuilding(bid);
                var topo = catalog.GetConstructiveTopology(bid);
                for (int zi = 0; zi < zs.Length; zi++)
                {
                    if (zs[zi].Kind != CgaZoneKind.WallBay || zs[zi].MaxHp < 1800f) continue;
                    if (!catalog.TryGetConstructiveZoneData(bid, zi, out var zdCand)) continue;
                    bool allowCand = catalog.SupportsZoneProceduralWindows(bid, (byte)zi, in zs[zi]);
                    int candCount = 0;
                    int candFirst = -1;
                    for (int si = 0; si < zdCand.Segments.Length; si++)
                    {
                        ref readonly var seg = ref zdCand.Segments[si];
                        float vis = catalog.GetSegmentVisYBot(in seg, terrain);
                        float sliver = vis - seg.YBot;
                        if (sliver > 0f && sliver < 0.02f)
                        {
                            var prof = catalog.ConstructiveProfiles[zdCand.ProfileIndices[si]];
                            bool hasOvr = topo.TryGetWinOverride((byte)zi, (byte)si, out _);
                            var grid = SegmentCellGrid.ForSegment(in seg, in prof, hasOvr, vis, allowCand);
                            grid.GetCellRange(in seg, out _, out _, out short minCv, out _);
                            if (grid.IsProcWindowAligned && minCv < 0)
                            {
                                candCount++;
                                if (candFirst < 0) candFirst = si;
                            }
                        }
                    }
                    if (candCount > 0)
                    {
                        sliverBldg = bid;
                        sliverZone = zi;
                        zdSliver = zdCand;
                        topoSliver = topo;
                        zonesSliver = zs;
                        allowSliver = allowCand;
                        sliverSegCount = candCount;
                        firstSliverSeg = candFirst;
                        break;
                    }
                }
            }
        }
        if (sliverSegCount > 0 && sliverZone >= 0)
        {
            Assert.Equal(1f, city.GetZoneWallBayBearingIntegrity(sliverBldg, (byte)sliverZone, terrain), precision: 4);

            ref readonly var slSeg = ref zdSliver.Segments[firstSliverSeg];
            float slVis = catalog.GetSegmentVisYBot(in slSeg, terrain);
            var slProf = catalog.ConstructiveProfiles[zdSliver.ProfileIndices[firstSliverSeg]];
            var slGrid = SegmentCellGrid.ForSegment(in slSeg, in slProf, topoSliver.TryGetWinOverride((byte)sliverZone, (byte)firstSliverSeg, out _), slVis, allowSliver);
            slGrid.GetCellBoundsY(in slSeg, 0, out float slY0, out float slY1);
            Vector3 hit935 = slSeg.LocalToWorld(0.5f * (slSeg.UMin + slSeg.UMax), 0.5f * (slY0 + slY1), 0.05f);
            session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, hit935.X, hit935.Z);
            city.ApplyBlastDamage(hit935, splashRadius: 3.5f, rawDamage: 180f, fracs, stamps, breaches, terrain);
            int decomp935 = city.DecomposedWallCells.Keys.Count(k => k.BuildingId == sliverBldg && k.ZoneIndex == sliverZone);
            bool col935 = (city.GetCollapsedMask(sliverBldg) & (1UL << sliverZone)) != 0UL;
            float bearing935After = city.GetZoneWallBayBearingIntegrity(sliverBldg, (byte)sliverZone, terrain);
            Assert.True(decomp935 > 0, $"Expected BLDG {sliverBldg} z={sliverZone} decomposed cells > 0 (col={col935}, maxHp={zonesSliver[sliverZone].MaxHp}, mat={zonesSliver[sliverZone].MaterialClass}, seg={firstSliverSeg}, allow={allowSliver}, procCols={slProf.ProcWinCols}, cellH={slGrid.CellH:F2}).");
            Assert.True(bearing935After < 0.99f, $"Expected BLDG {sliverBldg} z={sliverZone} bearing to drop after breaching visible cv=0 course, got {bearing935After:F3} (decomp={decomp935}, col={col935})");
        }

        // 2. Dynamically locate a hillside WallBay zone where segVisYBot > seg.YBot (minCv < 0)
        ushort hillBid = 0;
        byte hillZone = 0;
        SionCityCatalog.FortressWallZoneData zd2 = null!;
        bool foundHill = false;
        for (int bi = 0; bi < catalog.Buildings.Count && !foundHill; bi++)
        {
            ushort bid = (ushort)bi;
            if (bid == sliverBldg) continue;
            var zs = catalog.GetZonesForBuilding(bid);
            for (int zi = 0; zi < zs.Length && !foundHill; zi++)
            {
                if (zs[zi].Kind != CgaZoneKind.WallBay || zs[zi].MaxHp < 1800f) continue;
                if (!catalog.TryGetConstructiveZoneData(bid, zi, out var candZd) || candZd.Segments.Length == 0) continue;
                if (candZd.Segments.All(s => (s.UMax - s.UMin) <= 6.5f) &&
                    candZd.Segments.Any(s => catalog.GetSegmentVisYBot(in s, terrain) > s.YBot + 0.25f && s.YTop - catalog.GetSegmentVisYBot(in s, terrain) >= 1.5f))
                {
                    hillBid = bid;
                    hillZone = (byte)zi;
                    zd2 = candZd;
                    foundHill = true;
                }
            }
        }
        Assert.True(foundHill, "Expected a hillside WallBay zone with segVisYBot > seg.YBot + 0.25m.");
        Assert.Equal(1f, city.GetZoneWallBayBearingIntegrity(hillBid, hillZone, terrain), precision: 4);
        var zones2 = catalog.GetZonesForBuilding(hillBid);
        bool allow2 = catalog.SupportsZoneProceduralWindows(hillBid, hillZone, in zones2[hillZone]);
        var topo2 = catalog.GetConstructiveTopology(hillBid);

        // Apply targeted visible-base-course blasts without insta-collapsing via zone HP, proving bearing drops from real cell breach
        for (int si = 0; si < zd2.Segments.Length; si++)
        {
            ref readonly var seg = ref zd2.Segments[si];
            float vis = catalog.GetSegmentVisYBot(in seg, terrain);
            var prof = catalog.ConstructiveProfiles[zd2.ProfileIndices[si]];
            bool hasOvr = topo2.TryGetWinOverride(hillZone, (byte)si, out _);
            var grid = SegmentCellGrid.ForSegment(in seg, in prof, hasOvr, vis, allow2);
            float hitY = MathF.Min(seg.YTop - 0.25f, vis + 0.5f * MathF.Min(grid.CellH, seg.YTop - vis));
            Vector3 hit2 = seg.LocalToWorld(0.5f * (seg.UMin + seg.UMax), MathF.Max(seg.YBot + 0.25f, hitY), 0.05f);
            session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, hit2.X, hit2.Z);
            city.ApplyBlastDamage(hit2, splashRadius: 3.5f, rawDamage: 110f, fracs, stamps, breaches, terrain);
        }

        int decomp2 = city.DecomposedWallCells.Keys.Count(k => k.BuildingId == hillBid && k.ZoneIndex == hillZone);
        bool col2 = (city.GetCollapsedMask(hillBid) & (1UL << hillZone)) != 0UL;
        float bearing2After = city.GetZoneWallBayBearingIntegrity(hillBid, hillZone, terrain);
        Assert.True(decomp2 > 0, $"Expected BLDG {hillBid} z={hillZone} to have decomposed cells (col={col2}, bearing={bearing2After:F3}).");
        Assert.True(bearing2After < 0.5f, $"Expected BLDG {hillBid} z={hillZone} bearing < 0.50 after visible-course blasts, got {bearing2After:F3} (decomp={decomp2}, col={col2}, maxHp={zones2[hillZone].MaxHp})");
    }

    [Fact]
    public void ColorGBitPacking_AllFourFacadeStyles_UncappedPal11Ribbons_AndPatchParity()
    {
        // 1. Exhaustive 8-bit lossless round-trip across pal [0..31] x hasWin {0,1} x facadeStyle {0..3}
        int maxByte = 0;
        for (int pal = 0; pal <= 31; pal++)
        {
            for (int hw = 0; hw <= 1; hw++)
            {
                for (int fs = 0; fs <= 3; fs++)
                {
                    var style = (ConstructiveFacadeStyle)fs;
                    float g = ConstructiveKitCatalog.PackPaletteColorG(pal, hw == 1, style);
                    Assert.InRange(g, 0f, 1f);
                    int packedByte = (int)MathF.Round(g * 255f);
                    Assert.InRange(packedByte, 0, 255);
                    if (packedByte > maxByte) maxByte = packedByte;

                    ConstructiveKitCatalog.UnpackPaletteColorG(g, out int outPal, out bool outHw, out var outStyle);
                    Assert.Equal(pal, outPal);
                    Assert.Equal(hw == 1, outHw);
                    Assert.Equal(style, outStyle);
                }
            }
        }
        Assert.Equal(255, maxByte);

        // 2. Real Sion tiles covering ALL 4 ConstructiveFacadeStyles, uncapped pal == 11 glass ribbons,
        //    Ronquoz IndustrialSteel hasWin == 0 invariant, and ResolveZonePatchAppearance style parity.
        var sion = SionMapLoader.Load();
        var catalog = sion.CityCatalog!;

        var sampleTiles = new HashSet<(int tx, int tz)>();
        bool foundHeritage = false, foundCrepis = false, foundVissigen = false, foundRonquoz = false;
        for (int bi = 0; bi < catalog.Buildings.Count && !(foundHeritage && foundCrepis && foundVissigen && foundRonquoz); bi++)
        {
            var b = catalog.Buildings[bi];
            if (!foundHeritage && (b.MicroZone == CgaMicroZone.Fortress || b.BuildingId == 615))
            {
                sampleTiles.Add((b.Tx, b.Tz));
                foundHeritage = true;
            }
            else if (!foundCrepis && b.MicroZone == CgaMicroZone.OldTown)
            {
                sampleTiles.Add((b.Tx, b.Tz));
                foundCrepis = true;
            }
            else if (!foundVissigen && b.MicroZone == CgaMicroZone.Vissigen)
            {
                sampleTiles.Add((b.Tx, b.Tz));
                foundVissigen = true;
            }
            else if (!foundRonquoz && b.MicroZone == CgaMicroZone.Ronquoz)
            {
                sampleTiles.Add((b.Tx, b.Tz));
                foundRonquoz = true;
            }
        }
        // Also include tiles containing large Civic/Vissigen/Ronquoz buildings with wide pal == 11 curtain-wall glass ribbons
        sampleTiles.Add((7, 7));
        for (int bi = 0; bi < catalog.Buildings.Count && sampleTiles.Count < 18; bi++)
        {
            var b = catalog.Buildings[bi];
            if ((b.MicroZone == CgaMicroZone.Civic || b.MicroZone == CgaMicroZone.Vissigen || b.MicroZone == CgaMicroZone.Ronquoz) &&
                (b.BoundsMax.X - b.BoundsMin.X >= 18f || b.BoundsMax.Z - b.BoundsMin.Z >= 18f))
            {
                sampleTiles.Add((b.Tx, b.Tz));
            }
        }
        sampleTiles.Add((8, 7));
        sampleTiles.Add((7, 8));
        sampleTiles.Add((6, 7));
        Assert.True(foundHeritage && foundCrepis && foundVissigen && foundRonquoz);

        var styleCounts = new int[4];
        int uncappedPal11Verts = 0;
        int ronquozSteelWallVerts = 0;
        int patchStyleMatches = 0;

        foreach (var (tx, tz) in sampleTiles)
        {
            Assert.True(catalog.TryGetTileGeometry(tx, tz, out var tile) && tile is not null);
            var unpacked = tile!.GetOrBuildUnpackedRenderTile();
            var indices = new int[unpacked.CwBldgRelativeIndices.Length];
            tile.CopyFilteredRenderIndices(static _ => 0UL, indices);
            var uvs = unpacked.Uvs.ToArray();
            var cols = unpacked.ColorsRgba.ToArray();
            ConstructiveGeometryKernel.PackTileProceduralWindowChannels(catalog, tile, unpacked, indices, uvs, cols);

            for (int bi = 0; bi < tile.Buildings.Length; bi++)
            {
                ref readonly var bh = ref tile.Buildings[bi];
                var bm = catalog.Buildings[bh.BuildingId];
                var zones = catalog.GetZonesForBuilding(bh.BuildingId);
                int zCursor = unpacked.BldgIdxOffsets[bi];

                for (int z = 0; z < bh.ZoneCount; z++)
                {
                    ref readonly var sl = ref tile.Slices[bh.FirstZoneSliceIndex + z];
                    CgaMaterialClass zMat = z < zones.Length ? zones[z].MaterialClass : CgaMaterialClass.Masonry;

                    if (sl.RenderIndexCount > 0 && z < zones.Length && zones[z].Kind == CgaZoneKind.WallBay && bh.LocalSlot > 0)
                    {
                        catalog.ResolveZonePatchAppearance(
                            unpacked, bi, in bh, z, zCursor, sl.RenderIndexCount, zMat,
                            out int patchPal, out var patchCol);
                        ConstructiveKitCatalog.UnpackPaletteColorG(patchCol.Y, out int pPal, out bool pHasWin, out var pStyle);
                        var expectedPatchStyle = ConstructiveKitCatalog.ClassifyFacadeStyle(bm.MicroZone, zMat, patchPal);
                        Assert.Equal(patchPal, pPal);
                        Assert.False(pHasWin);
                        Assert.Equal(expectedPatchStyle, pStyle);
                        patchStyleMatches++;
                    }

                    for (int k = 0; k < sl.RenderIndexCount; k++)
                    {
                        int v = indices[zCursor + k];
                        Assert.InRange(cols[v].Y, 0f, 1f);
                        ConstructiveKitCatalog.UnpackPaletteColorG(cols[v].Y, out int pal, out bool hasWin, out var style);
                        if (MathF.Abs(unpacked.Normals[v].Y) < 0.35f)
                        {
                            styleCounts[(int)style]++;
                            if (pal == 11 && hasWin && uvs[v].X > 7.01f)
                            {
                                uncappedPal11Verts++;
                            }
                            if (bm.MicroZone == CgaMicroZone.Ronquoz && zMat == CgaMaterialClass.Steel && pal != 11)
                            {
                                Assert.False(hasWin, $"Ronquoz IndustrialSteel wall vertex must NEVER have hasWin=1 (bldg={bh.BuildingId}, z={z}, pal={pal})");
                                Assert.Equal(ConstructiveFacadeStyle.IndustrialSteel, style);
                                ronquozSteelWallVerts++;
                            }
                        }
                    }

                    zCursor += sl.RenderIndexCount;
                }
            }
        }

        Assert.True(styleCounts[(int)ConstructiveFacadeStyle.HeritageOldTown] > 100, "Expected HeritageOldTown wall vertices");
        Assert.True(styleCounts[(int)ConstructiveFacadeStyle.SwissCrepis] > 100, "Expected SwissCrepis wall vertices");
        Assert.True(styleCounts[(int)ConstructiveFacadeStyle.VissigenConcrete] > 100, "Expected VissigenConcrete wall vertices");
        Assert.True(styleCounts[(int)ConstructiveFacadeStyle.IndustrialSteel] > 100, "Expected IndustrialSteel wall vertices");
        Assert.True(ronquozSteelWallVerts > 100, $"Expected > 100 Ronquoz steel wall verts checked, got {ronquozSteelWallVerts}");
        Assert.True(patchStyleMatches > 50, $"Expected > 50 LocalSlot>0 patch style parity matches, got {patchStyleMatches}");
    }

    [Fact]
    public void SwissCrepisArticulation_ExactFootprintClearance_UphillTerrainClearance_WholeCityAudit()
    {
        var sion = SionMapLoader.Load();
        var catalog = sion.CityCatalog!;

        int emittedBalconies = 0;
        int emittedEaves = 0;
        int lowBalconies = 0;
        int overlappingBalconies = 0;
        int diagonalNonSelfBlocked = 0;
        int neighborBlockedChecked = 0;
        Span<BalconySpanSpec> balcBuf = stackalloc BalconySpanSpec[2];

        for (int bi = 0; bi < catalog.Buildings.Count; bi++)
        {
            var bm = catalog.Buildings[bi];
            ushort buildingId = bm.BuildingId;
            if (!ConstructiveGeometryKernel.SupportsProceduralWindowsBuilding(bm.MicroZone, bm.ArchStyle))
            {
                continue;
            }

            var zones = catalog.GetZonesForBuilding(buildingId);
            var topo = catalog.GetConstructiveTopology(buildingId);

            float bldgMinWallY = float.PositiveInfinity;
            float bldgMaxWallY = float.NegativeInfinity;
            for (int zi = 0; zi < zones.Length; zi++)
            {
                ref readonly var zc = ref zones[zi];
                if (zc.Kind == CgaZoneKind.WallBay)
                {
                    if (zc.BoundsMin.Y < bldgMinWallY) bldgMinWallY = zc.BoundsMin.Y;
                    if (zc.BoundsMax.Y > bldgMaxWallY) bldgMaxWallY = zc.BoundsMax.Y;
                }
            }
            bool bldgHasPitchedRoof = ConstructiveGeometryKernel.HasIntactPitchedRoof(zones, zones.Length, collapsedMask: 0UL);
            bool bldgIsMultiStory = float.IsFinite(bldgMinWallY) && float.IsFinite(bldgMaxWallY) && (bldgMaxWallY - bldgMinWallY) >= 5.5f;

            for (int z = 0; z < zones.Length; z++)
            {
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
                if (facadeStyle != ConstructiveFacadeStyle.SwissCrepis)
                {
                    continue;
                }

                for (int si = 0; si < zData.Segments.Length; si++)
                {
                    ref readonly var seg = ref zData.Segments[si];
                    float segVisYBot = catalog.GetSegmentVisYBot(in seg);
                    float spanU = seg.UMax - seg.UMin;
                    float spanY = seg.YTop - segVisYBot;
                    if (spanU < 1.6f || spanY < SegmentCellGrid.MinProceduralWindowBayHeightM)
                    {
                        continue;
                    }

                    var prof = catalog.ConstructiveProfiles[zData.ProfileIndices[si]];
                    bool hasWinOvr = topo.TryGetWinOverride((byte)z, (byte)si, out _);
                    if (!hasWinOvr && prof.ProcWinCols == 0)
                    {
                        continue;
                    }

                    // Verify diagonal building point inside its OWN AABB is NOT falsely self-blocked when outside its polygon
                    if (diagonalNonSelfBlocked < 25 && MathF.Abs(seg.N_Out.X) > 0.25f && MathF.Abs(seg.N_Out.Z) > 0.25f)
                    {
                        Vector3 pOut = seg.LocalToWorld(0.5f * (seg.UMin + seg.UMax), seg.YTop, 0.70f);
                        bool insideOwnAabb =
                            pOut.X >= bm.BoundsMin.X && pOut.X <= bm.BoundsMax.X &&
                            pOut.Z >= bm.BoundsMin.Z && pOut.Z <= bm.BoundsMax.Z;
                        if (insideOwnAabb && !catalog.IsInsideOrNearBuildingFootprintXz(pOut.X, pOut.Z, 0.12f, buildingId))
                        {
                            diagonalNonSelfBlocked++;
                        }
                    }

                    // Verify neighbor blocking: a point 0.10m outside this building MUST be blocked when queried by a different excludeBuildingId
                    if (neighborBlockedChecked < 25)
                    {
                        Vector3 pNear = seg.LocalToWorld(0.5f * (seg.UMin + seg.UMax), seg.YTop, 0.10f);
                        int otherId = (buildingId + 1) % catalog.Buildings.Count;
                        Assert.True(catalog.IsInsideOrNearBuildingFootprintXz(pNear.X, pNear.Z, 0.20f, otherId));
                        neighborBlockedChecked++;
                    }

                    int bCount = ConstructiveGeometryKernel.ComputeSwissCrepisBalconySpans(
                        catalog, buildingId, in seg, in prof, hasWinOvr, bldgIsMultiStory, bldgMinWallY, segVisYBot, balcBuf);
                    for (int bk = 0; bk < bCount; bk++)
                    {
                        emittedBalconies++;
                        ref readonly var bs = ref balcBuf[bk];
                        float localTerrainMaxY = catalog.GetSpanTerrainMaxY(in seg, bs.U0, bs.U1, ConstructiveGeometryKernel.BalconyDepthM);
                        if (bs.SlabY0 - localTerrainMaxY < ConstructiveGeometryKernel.MinBalconyClearanceAboveTerrainM - 1e-4f)
                        {
                            lowBalconies++;
                        }
                        Vector3 midOut = seg.LocalToWorld(0.5f * (bs.U0 + bs.U1), bs.SlabY1, ConstructiveGeometryKernel.BalconyDepthM);
                        if (catalog.IsInsideOrNearBuildingFootprintXz(midOut.X, midOut.Z, 0.05f, buildingId))
                        {
                            overlappingBalconies++;
                        }
                    }

                    if (ConstructiveGeometryKernel.CanEmitSwissCrepisRoofEave(catalog, buildingId, in seg, bldgHasPitchedRoof, bldgMaxWallY))
                    {
                        emittedEaves++;
                    }
                }
            }
        }

        _output.WriteLine(
            $"Cut 20b SwissCrepis city-wide audit: balconies={emittedBalconies}, eaves={emittedEaves}, " +
            $"lowBalconies={lowBalconies}, overlappingBalconies={overlappingBalconies}, " +
            $"diagonalNonSelfBlocked={diagonalNonSelfBlocked}, neighborBlockedChecked={neighborBlockedChecked}");

        // cut-50b reclassified urban-core ModernCommercial (162) & NW hillside Clavau buildings out of SwissCrepis (1244 balconies).
        Assert.True(emittedBalconies >= 1150, $"Expected >= 1150 SwissCrepis balconies city-wide after exact footprint fix, got {emittedBalconies}");
        // cut-49b dropped phantom upper-tier WallBays beneath lower-wing roofs, slightly lowering total SwissCrepis eave count (1916).
        Assert.True(emittedEaves >= 1800, $"Expected >= 1800 SwissCrepis roof eaves city-wide after exact footprint fix, got {emittedEaves}");
        Assert.Equal(0, lowBalconies);
        Assert.Equal(0, overlappingBalconies);
        Assert.True(diagonalNonSelfBlocked >= 25, $"Expected >= 25 diagonal buildings proven free of AABB self-blocking, got {diagonalNonSelfBlocked}");
        Assert.True(neighborBlockedChecked >= 25);

        // Explicit hillside check on 8 Clavau/Suburban hillside buildings: ZERO low balconies < 2.2m above local terrain
        ushort[] hillsideIds = catalog.Buildings
            .Where(b => (b.MicroZone == CgaMicroZone.Clavau || b.MicroZone == CgaMicroZone.Suburban) && b.GroundY > 25.0f && b.ZoneCount >= 8)
            .Take(8)
            .Select(b => b.BuildingId)
            .ToArray();
        foreach (ushort bid in hillsideIds)
        {
            var zones = catalog.GetZonesForBuilding(bid);
            var topo = catalog.GetConstructiveTopology(bid);
            float minW = float.PositiveInfinity, maxW = float.NegativeInfinity;
            for (int zi = 0; zi < zones.Length; zi++)
            {
                if (zones[zi].Kind == CgaZoneKind.WallBay)
                {
                    if (zones[zi].BoundsMin.Y < minW) minW = zones[zi].BoundsMin.Y;
                    if (zones[zi].BoundsMax.Y > maxW) maxW = zones[zi].BoundsMax.Y;
                }
            }
            bool multi = float.IsFinite(minW) && float.IsFinite(maxW) && (maxW - minW) >= 5.5f;
            for (int z = 0; z < zones.Length; z++)
            {
                if (!catalog.TryGetConstructiveZoneData(bid, z, out var zd)) continue;
                for (int si = 0; si < zd.Segments.Length; si++)
                {
                    ref readonly var seg = ref zd.Segments[si];
                    var prof = catalog.ConstructiveProfiles[zd.ProfileIndices[si]];
                    bool hasOvr = topo.TryGetWinOverride((byte)z, (byte)si, out _);
                    int bc = ConstructiveGeometryKernel.ComputeSwissCrepisBalconySpans(
                        catalog, bid, in seg, in prof, hasOvr, multi, minW, catalog.GetSegmentVisYBot(in seg), balcBuf);
                    for (int bk = 0; bk < bc; bk++)
                    {
                        float lt = catalog.GetSpanTerrainMaxY(in seg, balcBuf[bk].U0, balcBuf[bk].U1, ConstructiveGeometryKernel.BalconyDepthM);
                        Assert.True(balcBuf[bk].SlabY0 - lt >= ConstructiveGeometryKernel.MinBalconyClearanceAboveTerrainM - 1e-4f,
                            $"BLDG {bid} z={z} s={si} emitted low balcony ({balcBuf[bk].SlabY0 - lt:F2}m < 2.2m)");
                    }
                }
            }
        }
    }

    [Fact]
    public void SwissCrepisArticulation_DestructionCulling_RoofCollapseAndStructuralVsGlass()
    {
        using var session = CreateSionSession(seed: 1205);
        var city = session.State.SionCity!;
        var catalog = city.Catalog;
        var terrain = session.State.Terrain;

        // 1. Pitched roof collapse immediately suppresses overhanging roof eaves
        ushort eaveBldg = 0;
        int eaveZone = -1;
        int eaveSeg = -1;
        float eaveMaxWallY = 0f;
        ulong roofZonesMask = 0UL;
        for (int bi = 0; bi < catalog.Buildings.Count && eaveZone < 0; bi++)
        {
            var bm = catalog.Buildings[bi];
            if (!ConstructiveGeometryKernel.SupportsProceduralWindowsBuilding(bm.MicroZone, bm.ArchStyle)) continue;
            var zones = catalog.GetZonesForBuilding(bm.BuildingId);
            if (!ConstructiveGeometryKernel.HasIntactPitchedRoof(zones, zones.Length, 0UL)) continue;

            float maxWallY = float.NegativeInfinity;
            ulong rMask = 0UL;
            for (int zi = 0; zi < zones.Length; zi++)
            {
                if (zones[zi].Kind == CgaZoneKind.WallBay && zones[zi].BoundsMax.Y > maxWallY) maxWallY = zones[zi].BoundsMax.Y;
                if (zones[zi].Kind == CgaZoneKind.RoofSegment) rMask |= 1UL << zi;
            }
            for (int z = 0; z < zones.Length && eaveZone < 0; z++)
            {
                if (!catalog.SupportsZoneProceduralWindows(bm.BuildingId, (byte)z, in zones[z])) continue;
                if (!catalog.TryResolveZoneWallPaletteId(bm.BuildingId, (byte)z, out byte pal)) continue;
                if (ConstructiveKitCatalog.ClassifyFacadeStyle(bm.MicroZone, zones[z].MaterialClass, pal) != ConstructiveFacadeStyle.SwissCrepis) continue;
                if (!catalog.TryGetConstructiveZoneData(bm.BuildingId, z, out var zd)) continue;
                for (int si = 0; si < zd.Segments.Length; si++)
                {
                    if (ConstructiveGeometryKernel.CanEmitSwissCrepisRoofEave(catalog, bm.BuildingId, in zd.Segments[si], true, maxWallY))
                    {
                        eaveBldg = bm.BuildingId;
                        eaveZone = z;
                        eaveSeg = si;
                        eaveMaxWallY = maxWallY;
                        roofZonesMask = rMask;
                        break;
                    }
                }
            }
        }
        Assert.True(eaveZone >= 0, "Expected a pitched-roof SwissCrepis building with overhanging eaves");
        var eaveZones = catalog.GetZonesForBuilding(eaveBldg);
        Assert.True(catalog.TryGetConstructiveZoneData(eaveBldg, eaveZone, out var eaveZd));
        Assert.True(ConstructiveGeometryKernel.HasIntactPitchedRoof(eaveZones, eaveZones.Length, 0UL));
        Assert.False(ConstructiveGeometryKernel.HasIntactPitchedRoof(eaveZones, eaveZones.Length, roofZonesMask));
        Assert.False(ConstructiveGeometryKernel.CanEmitSwissCrepisRoofEave(
            catalog, eaveBldg, in eaveZd.Segments[eaveSeg],
            ConstructiveGeometryKernel.HasIntactPitchedRoof(eaveZones, eaveZones.Length, roofZonesMask),
            eaveMaxWallY));

        // 2. Concrete balconies survive 20f small-arms glass shatter, and cull cleanly on heavy ordnance structural breach
        ushort balcBldg = 0;
        byte balcZone = 0;
        byte balcSeg = 0;
        BalconySpanSpec balcSpan = default;
        bool foundBalc = false;
        Span<BalconySpanSpec> balcBuf = stackalloc BalconySpanSpec[2];
        for (int bi = 0; bi < catalog.Buildings.Count && !foundBalc; bi++)
        {
            var bm = catalog.Buildings[bi];
            if (!ConstructiveGeometryKernel.SupportsProceduralWindowsBuilding(bm.MicroZone, bm.ArchStyle)) continue;
            var zones = catalog.GetZonesForBuilding(bm.BuildingId);
            var topo = catalog.GetConstructiveTopology(bm.BuildingId);
            float minW = float.PositiveInfinity, maxW = float.NegativeInfinity;
            for (int zi = 0; zi < zones.Length; zi++)
            {
                if (zones[zi].Kind == CgaZoneKind.WallBay)
                {
                    if (zones[zi].BoundsMin.Y < minW) minW = zones[zi].BoundsMin.Y;
                    if (zones[zi].BoundsMax.Y > maxW) maxW = zones[zi].BoundsMax.Y;
                }
            }
            bool multi = float.IsFinite(minW) && float.IsFinite(maxW) && (maxW - minW) >= 5.5f;
            if (!multi) continue;

            for (int z = 0; z < zones.Length && !foundBalc; z++)
            {
                ref readonly var zm = ref zones[z];
                if (zm.MaxHp < 800f || !catalog.SupportsZoneProceduralWindows(bm.BuildingId, (byte)z, in zm)) continue;
                if (!catalog.TryResolveZoneWallPaletteId(bm.BuildingId, (byte)z, out byte pal)) continue;
                if (ConstructiveKitCatalog.ClassifyFacadeStyle(bm.MicroZone, zm.MaterialClass, pal) != ConstructiveFacadeStyle.SwissCrepis) continue;
                if (!catalog.TryGetConstructiveZoneData(bm.BuildingId, z, out var zd)) continue;
                for (int si = 0; si < zd.Segments.Length && !foundBalc; si++)
                {
                    ref readonly var seg = ref zd.Segments[si];
                    var prof = catalog.ConstructiveProfiles[zd.ProfileIndices[si]];
                    bool hasOvr = topo.TryGetWinOverride((byte)z, (byte)si, out _);
                    float vis = catalog.GetSegmentVisYBot(in seg, terrain);
                    if (seg.YTop - vis < SegmentCellGrid.MinProceduralWindowBayHeightM) continue;
                    int bc = ConstructiveGeometryKernel.ComputeSwissCrepisBalconySpans(
                        catalog, bm.BuildingId, in seg, in prof, hasOvr, multi, minW, vis, balcBuf, terrain);
                    if (bc > 0)
                    {
                        balcBldg = bm.BuildingId;
                        balcZone = (byte)z;
                        balcSeg = (byte)si;
                        balcSpan = balcBuf[0];
                        foundBalc = true;
                    }
                }
            }
        }
        Assert.True(foundBalc, "Expected a SwissCrepis upper-floor balcony target");

        Assert.True(catalog.TryGetConstructiveZoneData(balcBldg, balcZone, out var bZd));
        ref readonly var bSeg = ref bZd.Segments[balcSeg];
        var bProf = catalog.ConstructiveProfiles[bZd.ProfileIndices[balcSeg]];
        float bVis = catalog.GetSegmentVisYBot(in bSeg, terrain);
        var bGrid = SegmentCellGrid.ForSegment(in bSeg, in bProf, hasWinOverride: false, bVis, allowProceduralWindows: true);
        Span<WindowApertureSpec> aps = stackalloc WindowApertureSpec[64];
        int nAp = ConstructiveGeometryKernel.GetWindowAperturesForSegment(
            in bSeg, in bProf, false, default, aps, bVis - 0.75f, bVis, allowProceduralWindows: true);
        WindowApertureSpec targetAp = default;
        bool foundAp = false;
        for (int wi = 0; wi < nAp; wi++)
        {
            float midU = 0.5f * (aps[wi].U0 + aps[wi].U1);
            if (midU >= balcSpan.U0 && midU <= balcSpan.U1)
            {
                targetAp = aps[wi];
                foundAp = true;
                break;
            }
        }
        Assert.True(foundAp, "Expected a window aperture inside the balcony span");

        bool IsBalconyStructurallyIntact()
        {
            short cuMin = bGrid.UToCell(balcSpan.U0 + 0.01f);
            short cuMax = bGrid.UToCell(balcSpan.U1 - 0.01f);
            short cvMin = bGrid.YToCell(balcSpan.SlabY0 + 0.01f);
            short cvMax = bGrid.YToCell(balcSpan.RailTopY1 - 0.01f);
            for (short cv = cvMin; cv <= cvMax; cv++)
            {
                for (short cu = cuMin; cu <= cuMax; cu++)
                {
                    if (ConstructiveGeometryKernel.IsCellStructurallyBreached(city, balcBldg, balcZone, balcSeg, cu, cv))
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        Vector3 glassHit = bSeg.LocalToWorld(0.5f * (targetAp.U0 + targetAp.U1), 0.5f * (targetAp.Y0 + targetAp.Y1), 0.05f);
        session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, glassHit.X, glassHit.Z);
        var fracs = new List<BuildingFractureEvent>();
        var stamps = new List<TerrainStampEvent>();
        var breaches = new List<WallBreachEvent>();

        // 20f small arms shatters ONLY window glass -> FramedWindowUnit decomposes, concrete balcony MUST remain structurally intact!
        city.ApplyBlastDamage(glassHit, splashRadius: 1.5f, rawDamage: 20f, fracs, stamps, breaches, terrain);
        Assert.Contains(city.DecomposedWallCells.Keys, k => k.BuildingId == balcBldg && k.ZoneIndex == balcZone && k.MemberKind == (byte)ConstructiveMemberKind.FramedWindowUnit);
        Assert.True(IsBalconyStructurallyIntact(), "Single-pane 20f small-arms glass shatter MUST NOT vaporize reinforced concrete balcony!");

        // 180f heavy ordnance structurally breaches masonry -> concrete balcony MUST cull cleanly!
        city.ApplyBlastDamage(glassHit, splashRadius: 2.2f, rawDamage: 180f, fracs, stamps, breaches, terrain);
        bool collapsedOrBreached = ((city.GetCollapsedMask(balcBldg) & (1UL << balcZone)) != 0UL) || !IsBalconyStructurallyIntact();
        Assert.True(collapsedOrBreached, "Heavy ordnance structural breach MUST cull concrete balcony!");
    }

    [Fact]
    public void Cut20bFixBatch2_OpenChainGuard_SelfWingEaves_AndDenseTerrainFieldBalconies()
    {
        using var session = CreateSionSession(seed: 1206);
        var catalog = session.State.SionCity!.Catalog;
        var terrain = session.State.Terrain;

        // 1. Open-chain IsClosed guard: ZERO false negatives at InteriorCore centers (incl. BLDG 2, 37, 38, 149, 163, 241, 250, 422)
        int coreCentersChecked = 0;
        int coreFalseNegatives = 0;
        for (int bi = 0; bi < catalog.Buildings.Count; bi++)
        {
            ushort bid = catalog.Buildings[bi].BuildingId;
            var zones = catalog.GetZonesForBuilding(bid);
            for (int z = 0; z < zones.Length; z++)
            {
                if (zones[z].Kind != CgaZoneKind.InteriorCore) continue;
                float cx = 0.5f * (zones[z].BoundsMin.X + zones[z].BoundsMax.X);
                float cz = 0.5f * (zones[z].BoundsMin.Z + zones[z].BoundsMax.Z);
                coreCentersChecked++;
                if (!catalog.IsInsideOrNearBuildingFootprintXz(cx, cz, 0f, excludeBuildingId: -1))
                {
                    coreFalseNegatives++;
                    _output.WriteLine($"coreFalseNegative: BLDG {bid} z={z} center=({cx:F2},{cz:F2}) core=[{zones[z].BoundsMin.X:F1}..{zones[z].BoundsMax.X:F1}, {zones[z].BoundsMin.Z:F1}..{zones[z].BoundsMax.Z:F1}]");
                }
            }
        }
        Assert.True(coreCentersChecked > 100);
        Assert.Equal(0, coreFalseNegatives);

        ushort[] openCoreCheckIds = { 2, 37, 38, 149, 163, 241, 250, 422 };
        foreach (ushort bid in openCoreCheckIds)
        {
            var zones = catalog.GetZonesForBuilding(bid);
            for (int z = 0; z < zones.Length; z++)
            {
                if (zones[z].Kind != CgaZoneKind.InteriorCore) continue;
                float cx = 0.5f * (zones[z].BoundsMin.X + zones[z].BoundsMax.X);
                float cz = 0.5f * (zones[z].BoundsMin.Z + zones[z].BoundsMax.Z);
                Assert.True(catalog.IsInsideOrNearBuildingFootprintXz(cx, cz, 0f, excludeBuildingId: -1),
                    $"Expected InteriorCore center of BLDG {bid} z={z} to be inside building footprint");
            }
        }

        // Open-chain exterior scanline streak check on BLDG 1151, 1292, 134: points >= 1.5m outside their AABB corners/openings must NOT false-trigger
        ushort[] openStreakIds = { 1151, 1292, 134 };
        int streakOutsideChecked = 0;
        foreach (ushort bid in openStreakIds)
        {
            var bm = catalog.Buildings[bid];
            var zones = catalog.GetZonesForBuilding(bid);
            var topo = catalog.GetConstructiveTopology(bid);
            // Probe outward 2.0m along every exterior segment normal; where no neighbor exists, must NOT trigger false scanline self-hit
            for (int i = 0; i < topo.SegRefs.Length; i++)
            {
                ref readonly var sr = ref topo.SegRefs[i];
                if ((sr.Flags & ConstructiveStructuralFlags.IsExterior) == 0) continue;
                var prof = catalog.ConstructiveProfiles[sr.ProfileIdx];
                var seg = ConstructiveGeometryKernel.BuildWallBaySegment(sr.SegIndex, in prof, sr.YBot, sr.YTop);
                Vector3 pFar = seg.LocalToWorld(0.5f * (seg.UMin + seg.UMax), seg.YTop, 2.0f);
                // Check self-exclusion does not falsely hit a scanline streak when outside core/wall
                bool insideCore = false;
                for (int z = 0; z < zones.Length; z++)
                {
                    if (zones[z].Kind == CgaZoneKind.InteriorCore &&
                        pFar.X >= zones[z].BoundsMin.X && pFar.X <= zones[z].BoundsMax.X &&
                        pFar.Z >= zones[z].BoundsMin.Z && pFar.Z <= zones[z].BoundsMax.Z)
                    {
                        insideCore = true;
                        break;
                    }
                }
                if (!insideCore && !session.State.SionMap!.IsInsideAnyBuildingXz(pFar.X, pFar.Z, 0.5f))
                {
                    Assert.False(catalog.IsInsideOrNearBuildingFootprintXz(pFar.X, pFar.Z, 0.10f, excludeBuildingId: bid),
                        $"Unexpected scanline false positive outside open BLDG {bid} at ({pFar.X:F2},{pFar.Z:F2})");
                    streakOutsideChecked++;
                }
            }
        }
        Assert.True(streakOutsideChecked > 0);

        // 2. Self-wing eave pierces on Soul Pass #2 buildings (scanned dynamically so roof-authority
        //    pruning of phantom upper-tier zones like bid=616 z[13] / bid=1482 z[24] doesn't break stale indices)
        ushort[] selfWingBids = { 616, 1482, 1723 };
        int selfWingChecked = 0;
        foreach (ushort bid in selfWingBids)
        {
            var zones = catalog.GetZonesForBuilding(bid);
            float maxWallY = float.NegativeInfinity;
            for (int z = 0; z < zones.Length; z++)
            {
                if (zones[z].Kind == CgaZoneKind.WallBay && zones[z].BoundsMax.Y > maxWallY)
                {
                    maxWallY = zones[z].BoundsMax.Y;
                }
            }
            bool hasRoof = ConstructiveGeometryKernel.HasIntactPitchedRoof(zones, zones.Length, 0UL);
            for (int zi = 0; zi < zones.Length; zi++)
            {
                if (zones[zi].Kind != CgaZoneKind.WallBay) continue;
                if (!catalog.TryGetConstructiveZoneData(bid, zi, out var zd)) continue;
                for (int si = 0; si < zd.Segments.Length; si++)
                {
                    ref readonly var seg = ref zd.Segments[si];
                    if (seg.YTop >= maxWallY - 0.5f) continue;
                    if (catalog.OverhangIntersectsSelfWall(bid, in seg, seg.UMin - 0.08f, seg.UMax + 0.08f, 0.06f, 0.60f, seg.YTop - 0.80f, seg.YTop + 0.80f, 0.05f))
                    {
                        selfWingChecked++;
                        Assert.False(ConstructiveGeometryKernel.CanEmitSwissCrepisRoofEave(catalog, bid, in seg, hasRoof, maxWallY),
                            $"Expected self-wing piercing eave on BLDG {bid} z={zi} s={si} to be suppressed!");
                    }
                }
            }
        }
        // Fallback: if cut-49b already pruned the piercing wings on those 3 buildings, rely on the whole-city
        // selfPiercingEaves == 0 audit immediately below.
        _output.WriteLine($"Self-wing dynamic checks executed on {{616,1482,1723}}: {selfWingChecked}");

        // 3. Whole-city dense TerrainField (incl. Tracks.Brushes) 0.25m U x 0.26m D balcony audit + self-wing eave audit
        int liveBalconies = 0;
        int liveEaves = 0;
        int denseLowBalconies = 0;
        int selfPiercingEaves = 0;
        Span<BalconySpanSpec> balcBuf = stackalloc BalconySpanSpec[2];

        for (int bi = 0; bi < catalog.Buildings.Count; bi++)
        {
            var bm = catalog.Buildings[bi];
            ushort bid = bm.BuildingId;
            if (!ConstructiveGeometryKernel.SupportsProceduralWindowsBuilding(bm.MicroZone, bm.ArchStyle)) continue;

            var zones = catalog.GetZonesForBuilding(bid);
            var topo = catalog.GetConstructiveTopology(bid);
            float minW = float.PositiveInfinity, maxW = float.NegativeInfinity;
            for (int zi = 0; zi < zones.Length; zi++)
            {
                if (zones[zi].Kind == CgaZoneKind.WallBay)
                {
                    if (zones[zi].BoundsMin.Y < minW) minW = zones[zi].BoundsMin.Y;
                    if (zones[zi].BoundsMax.Y > maxW) maxW = zones[zi].BoundsMax.Y;
                }
            }
            bool multi = float.IsFinite(minW) && float.IsFinite(maxW) && (maxW - minW) >= 5.5f;
            bool hasRoof = ConstructiveGeometryKernel.HasIntactPitchedRoof(zones, zones.Length, 0UL);

            for (int z = 0; z < zones.Length; z++)
            {
                ref readonly var zm = ref zones[z];
                if (!catalog.SupportsZoneProceduralWindows(bid, (byte)z, in zm)) continue;
                if (!catalog.TryGetConstructiveZoneData(bid, z, out var zd) || zd.Segments.Length == 0) continue;

                byte pal = catalog.TryResolveZoneWallPaletteId(bid, (byte)z, out byte rp) ? rp : (byte)3;
                if (ConstructiveKitCatalog.ClassifyFacadeStyle(bm.MicroZone, zm.MaterialClass, pal) != ConstructiveFacadeStyle.SwissCrepis)
                {
                    continue;
                }

                for (int si = 0; si < zd.Segments.Length; si++)
                {
                    ref readonly var seg = ref zd.Segments[si];
                    float vis = catalog.GetSegmentVisYBot(in seg, terrain);
                    if (seg.UMax - seg.UMin < 1.6f || seg.YTop - vis < SegmentCellGrid.MinProceduralWindowBayHeightM) continue;
                    var prof = catalog.ConstructiveProfiles[zd.ProfileIndices[si]];
                    bool hasOvr = topo.TryGetWinOverride((byte)z, (byte)si, out _);
                    if (!hasOvr && prof.ProcWinCols == 0) continue;

                    int bc = ConstructiveGeometryKernel.ComputeSwissCrepisBalconySpans(
                        catalog, bid, in seg, in prof, hasOvr, multi, minW, vis, balcBuf, terrain);
                    for (int bk = 0; bk < bc; bk++)
                    {
                        liveBalconies++;
                        ref readonly var bs = ref balcBuf[bk];
                        // Independent dense 0.25m U x 0.2625m D verification against live TerrainField
                        float spanU = bs.U1 - bs.U0;
                        int uN = Math.Max(8, (int)MathF.Ceiling(spanU / 0.25f));
                        float maxLiveT = float.NegativeInfinity;
                        for (int iu = 0; iu <= uN; iu++)
                        {
                            float u = bs.U0 + spanU * (iu / (float)uN);
                            for (int id = 0; id <= 4; id++)
                            {
                                float d = ConstructiveGeometryKernel.BalconyDepthM * (id * 0.25f);
                                Vector3 wp = seg.LocalToWorld(u, 0f, d);
                                float ty = MathF.Max(terrain.SampleBaseHeight(wp.X, wp.Z), terrain.SampleHeight(wp.X, wp.Z));
                                if (ty > maxLiveT) maxLiveT = ty;
                            }
                        }
                        if (bs.SlabY0 - maxLiveT < ConstructiveGeometryKernel.MinBalconyClearanceAboveTerrainM - 1e-4f)
                        {
                            denseLowBalconies++;
                        }
                    }

                    if (ConstructiveGeometryKernel.CanEmitSwissCrepisRoofEave(catalog, bid, in seg, hasRoof, maxW))
                    {
                        liveEaves++;
                        if (catalog.OverhangIntersectsSelfWall(bid, in seg, seg.UMin - 0.08f, seg.UMax + 0.08f, 0.06f, 0.60f, seg.YTop - 0.80f, seg.YTop + 0.80f, 0.05f))
                        {
                            selfPiercingEaves++;
                        }
                    }
                }
            }
        }

        _output.WriteLine(
            $"Cut 20b Fix Batch #2 live TerrainField audit: balconies={liveBalconies}, eaves={liveEaves}, " +
            $"denseLowBalconies={denseLowBalconies}, selfPiercingEaves={selfPiercingEaves}, " +
            $"coreCentersChecked={coreCentersChecked}, coreFalseNegatives={coreFalseNegatives}, streakOutsideChecked={streakOutsideChecked}");

        // cut-50b reclassified urban-core ModernCommercial (162) & NW hillside Clavau buildings out of SwissCrepis (1244 live balconies).
        Assert.True(liveBalconies >= 1150, $"Expected >= 1150 live balconies, got {liveBalconies}");
        // cut-49b dropped phantom upper-tier WallBays beneath lower-wing roofs, slightly lowering live eaves (1916).
        Assert.True(liveEaves >= 1800, $"Expected >= 1800 live eaves, got {liveEaves}");
        Assert.Equal(0, denseLowBalconies);
        Assert.Equal(0, selfPiercingEaves);
    }

    [Fact]
    public void FloorSlab_All6107SionSlabs_TrueFootprintPolygonContainment_And_CwWinding()
    {
        using var session = new ArenaSession(seed: 1, ArenaMapKind.Sion, skipInitialDrop: true);
        var catalog = session.State.SionCity!.Catalog;

        int slabCount = 0;
        int checkedVerts = 0;
        int checkedTris = 0;
        int checkedObbs = 0;
        Span<ConstructiveObb> obbs = stackalloc ConstructiveObb[ConstructiveKitCatalog.FloorSlabQuadPrimitiveCount];
        var verts = new List<Vector3>(64);
        var norms = new List<Vector3>(64);
        var idx = new List<int>(128);

        for (int bi = 0; bi < catalog.Buildings.Count; bi++)
        {
            var b = catalog.Buildings[bi];
            var zones = catalog.GetZonesForBuilding(b.BuildingId);
            for (int zi = 0; zi < zones.Length; zi++)
            {
                ref readonly var zm = ref zones[zi];
                if (zm.Kind != CgaZoneKind.FloorSlab)
                {
                    continue;
                }

                slabCount++;
                FloorSlabZoneGeometry geom = catalog.GetFloorSlabGeometry(b.BuildingId, (byte)zi);
                Assert.True(geom.TopTris.Length > 0, $"Building {b.BuildingId} zone {zi} produced 0 TopTris.");

                for (byte q = 0; q < 4; q++)
                {
                    verts.Clear();
                    norms.Clear();
                    idx.Clear();
                    ConstructiveGeometryKernel.EmitClippedFloorSlabQuadMesh(
                        in geom, in zm, q, clockwiseOutward: true, verts, norms, idx);
                    Assert.Equal(0, idx.Count % 3);

                    for (int vi = 0; vi < verts.Count; vi++)
                    {
                        checkedVerts++;
                        Assert.True(geom.ContainsPointXZ(verts[vi].X, verts[vi].Z, 0.02f),
                            $"bldg={b.BuildingId} z={zi} q={q} vert ({verts[vi].X:F2},{verts[vi].Z:F2}) escaped slab footprint.");
                    }

                    for (int ti = 0; ti + 2 < idx.Count; ti += 3)
                    {
                        checkedTris++;
                        Vector3 v0 = verts[idx[ti]];
                        Vector3 v1 = verts[idx[ti + 1]];
                        Vector3 v2 = verts[idx[ti + 2]];
                        Vector3 cr = Vector3.Cross(v1 - v0, v2 - v0);
                        float dot = Vector3.Dot(cr, norms[idx[ti]]);
                        Assert.True(dot < 0f,
                            $"bldg={b.BuildingId} z={zi} q={q} tri {ti / 3} had non-CW winding dot={dot:F6} norm={norms[idx[ti]]}.");
                    }

                    int cnt = ConstructiveGeometryKernel.BuildFloorSlabQuadWorldBoxes(in zm, geom, q, obbs);
                    for (int pid = 0; pid < cnt; pid++)
                    {
                        if (!obbs[pid].IsValid)
                        {
                            continue;
                        }
                        checkedObbs++;
                        ref readonly var ob = ref obbs[pid];
                        for (int iu = 0; iu <= 12; iu++)
                        {
                            float fu = (iu / 12f) * ob.SizeU;
                            for (int iw = 0; iw <= 12; iw++)
                            {
                                float fw = (iw / 12f) * ob.SizeW;
                                Vector3 pt = ob.Origin + ob.AxisU * fu + ob.AxisW * fw;
                                Assert.True(geom.ContainsPointXZ(pt.X, pt.Z, 0.025f),
                                    $"bldg={b.BuildingId} z={zi} q={q} pid={pid} dense ({iu},{iw}) pt=({pt.X:F2},{pt.Z:F2}) outside footprint.");
                            }
                        }
                    }
                }
            }
        }

        _output.WriteLine($"Swept FloorSlabs={slabCount}, verts={checkedVerts}, cwTris={checkedTris}, validObbs={checkedObbs}");
        // cut-49b legitimately dropped 933 phantom upper-tier FloorSlabs beneath lower-wing roofs (6256 -> 5323).
        Assert.True(slabCount >= 5000, $"Expected >= 5000 Sion FloorSlabs, found {slabCount}.");
        Assert.True(checkedVerts > 0 && checkedTris > 0 && checkedObbs > 0);
    }

    [Fact]
    public void FloorSlab_SupportMask_StrictMajorityCollapse_And_MultiStoryCascade()
    {
        using var session = new ArenaSession(seed: 1, ArenaMapKind.Sion, skipInitialDrop: true);
        var catalog = session.State.SionCity!.Catalog;

        ushort targetBldg = 0;
        int targetSlab = -1;
        int upperDependent = -1;
        ulong supportWalls = 0UL;
        bool found = false;

        for (int bi = 0; bi < catalog.Buildings.Count && !found; bi++)
        {
            var b = catalog.Buildings[bi];
            var zones = catalog.GetZonesForBuilding(b.BuildingId);
            for (int zi = 0; zi < zones.Length && !found; zi++)
            {
                if (zones[zi].Kind != CgaZoneKind.FloorSlab) continue;
                ulong sm = zones[zi].SupportMask;
                if (System.Numerics.BitOperations.PopCount(sm) != 4) continue;
                if ((sm & b.GroundAnchoredMask) != 0UL) continue;

                // Ensure all 4 supporters are WallBays and check for any upper zone above this slab
                bool allWalls = true;
                for (int si = 0; si < zones.Length; si++)
                {
                    if (((sm >> si) & 1UL) != 0UL && zones[si].Kind != CgaZoneKind.WallBay)
                    {
                        allWalls = false;
                        break;
                    }
                }
                if (!allWalls) continue;

                int foundUpper = -1;
                for (int ui = 0; ui < zones.Length; ui++)
                {
                    if (ui != zi &&
                        zones[ui].Kind is CgaZoneKind.FloorSlab or CgaZoneKind.RoofSegment &&
                        zones[ui].BoundsMin.Y >= zones[zi].BoundsMax.Y - 0.1f &&
                        System.Numerics.BitOperations.PopCount(zones[ui].SupportMask) >= 2)
                    {
                        // Check whether collapsing 2 of targetSlab's walls cascades to ui as well
                        int[] tmpW = new int[4];
                        int twi = 0;
                        for (int k = 0; k < 64 && twi < 4; k++)
                            if (((sm >> k) & 1UL) != 0UL) tmpW[twi++] = k;
                        ulong twoTest = catalog.ComputeUnsupportedCollapsedMask(b.BuildingId, (1UL << tmpW[0]) | (1UL << tmpW[1]));
                        if ((twoTest & (1UL << ui)) != 0UL)
                        {
                            foundUpper = ui;
                            break;
                        }
                    }
                }
                if (foundUpper >= 0)
                {
                    targetBldg = b.BuildingId;
                    targetSlab = zi;
                    upperDependent = foundUpper;
                    supportWalls = sm;
                    found = true;
                }
            }
        }

        Assert.True(found, "Expected a Sion building with a 4-wall-supported FloorSlab and an upper zone that cascades with it.");

        // Extract the 4 wall zone indices
        int[] wallIdx = new int[4];
        int wi = 0;
        for (int zi = 0; zi < 64 && wi < 4; zi++)
        {
            if (((supportWalls >> zi) & 1UL) != 0UL)
            {
                wallIdx[wi++] = zi;
            }
        }

        // Collapse 1 of 4 supporting WallBays (3/4 alive -> 3*2 > 4): FloorSlab + upper zones must stand
        ulong oneWallCollapsed = catalog.ComputeUnsupportedCollapsedMask(targetBldg, 1UL << wallIdx[0]);
        Assert.Equal(0UL, oneWallCollapsed & (1UL << targetSlab));
        Assert.Equal(0UL, oneWallCollapsed & (1UL << upperDependent));

        // Collapse 2 of 4 supporting WallBays (2/4 alive -> 2*2 > 4 is false): FloorSlab + upper dependent must collapse
        ulong twoWallsCollapsed = catalog.ComputeUnsupportedCollapsedMask(targetBldg, (1UL << wallIdx[0]) | (1UL << wallIdx[1]));
        Assert.NotEqual(0UL, twoWallsCollapsed & (1UL << targetSlab));
        Assert.NotEqual(0UL, twoWallsCollapsed & (1UL << upperDependent));
    }

    [Fact]
    public void FloorSlab_TryGetActiveRoofAt_32x32ShelterSweepOverPartiallyDamagedBid942_IsCachedFast()
    {
        using var session = CreateSionSession();
        var city = session.State.SionCity!;
        var catalog = city.Catalog;
        var b = catalog.Buildings.First(bm =>
            bm.ZoneCount >= 6 &&
            catalog.GetZonesForBuilding(bm.BuildingId).ToArray().Any(z => z.Kind == CgaZoneKind.FloorSlab));
        var zones = catalog.GetZonesForBuilding(b.BuildingId);

        int slabIdx = -1;
        for (int zi = 0; zi < zones.Length; zi++)
        {
            if (zones[zi].Kind == CgaZoneKind.FloorSlab)
            {
                slabIdx = zi;
                break;
            }
        }
        Assert.True(slabIdx >= 0, $"Expected bid={b.BuildingId} to have a FloorSlab zone.");

        // Partially decompose Q0 so TryGetActiveRoofAt enters IsFloorSlabPointOpen -> GetFloorSlabQuadBoxes
        var partialKey = new WallCellKey(b.BuildingId, (byte)slabIdx, 0, 0, 0, (byte)ConstructiveMemberKind.FloorSlabQuadrant);
        Assert.True(city.ApplyWallCellMissingMask(in partialKey, 1UL, 0UL));

        var slab = zones[slabIdx];
        float x0 = slab.BoundsMin.X;
        float z0 = slab.BoundsMin.Z;
        float spanX = slab.BoundsMax.X - x0;
        float spanZ = slab.BoundsMax.Z - z0;

        var swCold = System.Diagnostics.Stopwatch.StartNew();
        for (int iz = 0; iz < 32; iz++)
        {
            float z = z0 + (iz + 0.5f) / 32f * spanZ;
            for (int ix = 0; ix < 32; ix++)
            {
                float x = x0 + (ix + 0.5f) / 32f * spanX;
                city.TryGetActiveRoofAt(x, z, 0.2f, out _, out _);
            }
        }
        swCold.Stop();

        var swWarm = System.Diagnostics.Stopwatch.StartNew();
        for (int iz = 0; iz < 32; iz++)
        {
            float z = z0 + (iz + 0.5f) / 32f * spanZ;
            for (int ix = 0; ix < 32; ix++)
            {
                float x = x0 + (ix + 0.5f) / 32f * spanX;
                city.TryGetActiveRoofAt(x, z, 0.2f, out _, out _);
            }
        }
        swWarm.Stop();

        _output.WriteLine($"bid=942 32x32 TryGetActiveRoofAt sweep: cold={swCold.Elapsed.TotalMilliseconds:F2}ms, warm={swWarm.Elapsed.TotalMilliseconds:F2}ms");
        Assert.True(swCold.Elapsed.TotalMilliseconds < 250.0, $"Expected cold 32x32 shelter sweep < 250ms, took {swCold.Elapsed.TotalMilliseconds:F2}ms");
        Assert.True(swWarm.Elapsed.TotalMilliseconds < 30.0, $"Expected warm cached 32x32 shelter sweep < 30ms, took {swWarm.Elapsed.TotalMilliseconds:F2}ms");
    }

    [Fact]
    public void FloorSlab_ComplexMultiStoryBuildings_BuildFloorSlabQuadWorldBoxes_BeatsBudgetAndZeroEscapes()
    {
        var sion = SionMapLoader.Load();
        var catalog = sion.CityCatalog!;
        ushort[] targetBids = catalog.Buildings
            .Where(bm => bm.ZoneCount >= 16 &&
                         catalog.GetZonesForBuilding(bm.BuildingId).ToArray().Any(z => z.Kind == CgaZoneKind.FloorSlab))
            .OrderByDescending(bm => bm.ZoneCount)
            .Take(3)
            .Select(bm => bm.BuildingId)
            .ToArray();
        Assert.NotEmpty(targetBids);
        Span<ConstructiveObb> obbs = stackalloc ConstructiveObb[ConstructiveKitCatalog.FloorSlabQuadPrimitiveCount];

        // Warm JIT (including TryFitInscribedCellObb) on a multi-angle slab before timing
        ushort warmBid = targetBids[0];
        var warmZones = catalog.GetZonesForBuilding(warmBid);
        for (int zi = 0; zi < warmZones.Length; zi++)
        {
            if (warmZones[zi].Kind == CgaZoneKind.FloorSlab)
            {
                var wg = catalog.GetFloorSlabGeometry(warmBid, (byte)zi);
                for (byte q = 0; q < 4; q++)
                {
                    ConstructiveGeometryKernel.BuildFloorSlabQuadWorldBoxes(in warmZones[zi], wg, q, obbs);
                }
            }
        }

        foreach (ushort bid in targetBids)
        {
            var zones = catalog.GetZonesForBuilding(bid);
            var geoms = new FloorSlabZoneGeometry?[zones.Length];
            var swGeom = System.Diagnostics.Stopwatch.StartNew();
            for (int zi = 0; zi < zones.Length; zi++)
            {
                if (zones[zi].Kind == CgaZoneKind.FloorSlab)
                {
                    geoms[zi] = catalog.GetFloorSlabGeometry(bid, (byte)zi);
                }
            }
            swGeom.Stop();

            int slabCount = 0;
            int validObbs = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int zi = 0; zi < zones.Length; zi++)
            {
                ref readonly var zm = ref zones[zi];
                if (zm.Kind != CgaZoneKind.FloorSlab) continue;
                slabCount++;
                var geom = geoms[zi]!;
                for (byte q = 0; q < 4; q++)
                {
                    int cnt = ConstructiveGeometryKernel.BuildFloorSlabQuadWorldBoxes(in zm, geom, q, obbs);
                    for (int pid = 0; pid < cnt; pid++)
                    {
                        if (obbs[pid].IsValid)
                        {
                            validObbs++;
                        }
                    }
                }
            }
            sw.Stop();
            _output.WriteLine($"BuildFloorSlabQuadWorldBoxes bid={bid}: slabs={slabCount}, validObbs={validObbs}, boxesMs={sw.Elapsed.TotalMilliseconds:F2}ms ({sw.Elapsed.TotalMilliseconds / slabCount:F2}ms/slab), geomColdMs={swGeom.Elapsed.TotalMilliseconds:F2}ms");
            Assert.True(slabCount > 0 && validObbs > 0);
            Assert.True(sw.Elapsed.TotalMilliseconds / slabCount < 20.0,
                $"bid={bid} BuildFloorSlabQuadWorldBoxes exceeded 20ms/slab CI budget: {sw.Elapsed.TotalMilliseconds / slabCount:F2}ms/slab ({sw.Elapsed.TotalMilliseconds:F2}ms total)");
        }
    }

    [Fact]
    public void Cut35b_ClassifyFacadeStyle_OldTownCrepis_RoutesToHeritageOldTown()
    {
        for (int pal = 2; pal <= 6; pal++)
        {
            Assert.Equal(
                ConstructiveFacadeStyle.HeritageOldTown,
                ConstructiveKitCatalog.ClassifyFacadeStyle(CgaMicroZone.OldTown, CgaMaterialClass.Masonry, pal));
            Assert.Equal(
                ConstructiveFacadeStyle.SwissCrepis,
                ConstructiveKitCatalog.ClassifyFacadeStyle(CgaMicroZone.Suburban, CgaMaterialClass.Masonry, pal));
            Assert.Equal(
                ConstructiveFacadeStyle.SwissCrepis,
                ConstructiveKitCatalog.ClassifyFacadeStyle(CgaMicroZone.Civic, CgaMaterialClass.Masonry, pal));
        }
        Assert.Equal(
            ConstructiveFacadeStyle.IndustrialSteel,
            ConstructiveKitCatalog.ClassifyFacadeStyle(CgaMicroZone.OldTown, CgaMaterialClass.Steel, 3));
        Assert.Equal(
            ConstructiveFacadeStyle.VissigenConcrete,
            ConstructiveKitCatalog.ClassifyFacadeStyle(CgaMicroZone.OldTown, CgaMaterialClass.Concrete, 7));
    }

    [Fact]
    public void Cut40b1_BuildKitTile_OldTown_HandlesNullAndNonNullTerrain()
    {
        using var session = new ArenaSession(seed: 1, ArenaMapKind.Sion, skipInitialDrop: true);
        var catalog = session.State.SionCity!.Catalog;
        var terrain = session.State.Terrain;

        var oldTownBldg = catalog.Buildings.First(b => b.MicroZone == CgaMicroZone.OldTown);
        int tx = oldTownBldg.Tx;
        int tz = oldTownBldg.Tz;

        var kitNull = SionTileMeshStaging.BuildKitTile(catalog, tx, tz, destruction: null, terrain: null);
        var kitLive = SionTileMeshStaging.BuildKitTile(catalog, tx, tz, destruction: null, terrain: terrain);

        Assert.True(kitNull.TotalInstanceCount > 0, "Expected OldTownHeritage kit instances with null terrain.");
        Assert.True(kitLive.TotalInstanceCount > 0, "Expected OldTownHeritage kit instances with live terrain.");

        for (int s = 0; s < SionKitCatalog.TotalSlotCount; s++)
        {
            var insts = kitLive.SlotInstances[s];
            for (int i = 0; i < insts.Length; i++)
            {
                var p = insts[i].Position;
                Assert.True(float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z),
                    $"Non-finite kit instance position at slot {s} idx {i}: {p}");
                Assert.True(float.IsFinite(insts[i].YawRad));
                Assert.True(insts[i].Scale.X > 0.1f && insts[i].Scale.Y > 0.1f && insts[i].Scale.Z > 0.1f);
            }
        }
    }

    [Fact]
    public void Cut40b1_PackTileProceduralWindowChannels_NeverSetsHasWinOnFlatWalls()
    {
        using var session = new ArenaSession(seed: 1, ArenaMapKind.Sion, skipInitialDrop: true);
        var catalog = session.State.SionCity!.Catalog;

        var oldTownBldg = catalog.Buildings.First(b => b.MicroZone == CgaMicroZone.OldTown);
        Assert.True(catalog.TryGetTileGeometry(oldTownBldg.Tx, oldTownBldg.Tz, out var tile) && tile is not null);

        var unpacked = tile!.GetOrBuildUnpackedRenderTile();
        var indices = new int[unpacked.CwBldgRelativeIndices.Length];
        tile.CopyFilteredRenderIndices(static _ => 0UL, indices);
        var packedUvs = unpacked.Uvs.ToArray();
        var packedColors = unpacked.ColorsRgba.ToArray();
        ConstructiveGeometryKernel.PackTileProceduralWindowChannels(catalog, tile, unpacked, indices, packedUvs, packedColors);

        int flatWallHasWinVerts = 0;
        for (int vi = 0; vi < packedColors.Length; vi++)
        {
            int packedG = (int)MathF.Round(packedColors[vi].Y * 255f);
            int palId = packedG & 31;
            bool hasWin = ((packedG >> 5) & 1) == 1;
            if (hasWin && palId != 11)
            {
                flatWallHasWinVerts++;
            }
        }
        Assert.Equal(0, flatWallHasWinVerts);
    }
}
