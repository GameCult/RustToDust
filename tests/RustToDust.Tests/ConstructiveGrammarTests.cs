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

namespace RustToDust.Tests;

[Collection("SionShockSolver")]
public sealed class ConstructiveGrammarTests
{
    private static ArenaSession CreateSionSession(int seed = 42)
    {
        var session = new ArenaSession(seed: seed, mapKind: ArenaMapKind.Sion, skipInitialDrop: true);
        session.State.Phase = MatchPhase.Active;
        return session;
    }

    [Fact]
    public void RcgbV2_All3168BuildingsHaveValidConstructiveGrammarSupportDagAndWithin96MiBBudget()
    {
        var sion = SionMapLoader.Load();
        var catalog = sion.CityCatalog!;
        Assert.Equal(3168, catalog.Buildings.Count);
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

        Assert.Equal(160, oldTownBldgs);
        Assert.True(totalSegRefs >= 20_000, $"Expected >= 20,000 segRefs, got {totalSegRefs}");
        Assert.True(totalWinOvrs >= 200, $"Expected >= 200 geometric winOverrides, got {totalWinOvrs}");
        Assert.True(procWinProfiles >= 1_000, $"Expected >= 1,000 procedural window profiles, got {procWinProfiles}");
        Assert.True(totalSlabs >= 3_000, $"Expected >= 3,000 floor slabs, got {totalSlabs}");
        Assert.True(totalQuoins >= 2_000, $"Expected >= 2,000 derived CornerQuoinNodes, got {totalQuoins}");
        Assert.True(superstructureZones > 0, "Expected LiDAR Class 6 HasSuperstructure zone flags populated from building_class6_constraints.npz");

        long totalSionBytes = Directory.EnumerateFiles(sion.DirectoryPath, "*", SearchOption.AllDirectories)
            .Sum(p => new FileInfo(p).Length);
        Assert.True(totalSionBytes <= 96L * 1024L * 1024L,
            $"Total assets/maps/sion {totalSionBytes:N0} B exceeds 96 MiB (100,663,296 B)");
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
        var qKey = new WallCellKey(chosen.BuildingId, chosen.ZoneA, chosen.QuoinIndex, 0, midCv, (byte)ConstructiveMemberKind.CornerQuoinColumn);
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
            if (b.MicroZone != CgaMicroZone.OldTown) continue;
            var zones = catalog.GetZonesForBuilding(b.BuildingId);
            var topo = catalog.GetConstructiveTopology(b.BuildingId);
            for (int zi = 0; zi < zones.Length && !found; zi++)
            {
                if (zones[zi].Kind != CgaZoneKind.WallBay || !ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in b, in zones[zi]))
                    continue;
                if (!catalog.TryGetConstructiveZoneData(b.BuildingId, zi, out var zData))
                    continue;
                for (int si = 0; si < zData.Segments.Length && !found; si++)
                {
                    var prof = catalog.ConstructiveProfiles[zData.ProfileIndices[si]];
                    if (prof.ProcWinCols == 0) continue;
                    ref readonly var candSeg = ref zData.Segments[si];
                    bool hasOvr = topo.TryGetWinOverride((byte)zi, (byte)si, out var ovr);
                    candSeg.GetCellRange(2f, 2f, out short minCu, out short maxCu, out short minCv, out short maxCv);
                    for (short cv = minCv; cv <= maxCv && !found; cv++)
                    {
                        for (short cu = minCu; cu <= maxCu && !found; cu++)
                        {
                            if (ConstructiveGeometryKernel.TryGetWindowApertureForCell(
                                in candSeg, in prof, hasOvr, in ovr, cu, cv, 2f, 2f, out var ws))
                            {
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

        // Compute exact window glass center in world space
        Span<ConstructiveLocalBox> wBoxes = stackalloc ConstructiveLocalBox[ConstructiveKitCatalog.FramedWindowPrimitiveCount];
        ConstructiveGeometryKernel.BuildFramedWindowLocalBoxes(in seg, in winSpec, cellU, cellV, 2f, 2f, wBoxes);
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
                    bldgId = b.BuildingId;
                    slabZoneIdx = sm.ZoneIndex;
                    slabZone = zones[sm.ZoneIndex];
                    slabMeta = sm;
                    found = true;
                    break;
                }
            }
        }
        Assert.True(found, "Expected an OldTown building with a baked ConstructiveFloorSlabMeta.");

        ConstructiveGeometryKernel.GetFloorSlabQuadBounds(in slabZone, 0, out Vector3 qMin, out Vector3 qMax);
        Vector3 qCenter = 0.5f * (qMin + qMax);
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
    }

    [Fact]
    public void ProtocolV3AndConstructivePersistence_ReloadAndLateJoinPreserveMemberKindWithZeroSolvers()
    {
        Assert.Equal((ushort)3, ServerMatchHost.ProtocolVersion);
        Assert.Equal("rtd-8a", JoinReqMsg.CurrentClientVersion);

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

                using var client = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host2.BoundPort), "GrammarJoiner");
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
}
