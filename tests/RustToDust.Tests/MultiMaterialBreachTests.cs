using System;
using System.Collections.Generic;
using System.Numerics;
using RustToDust.Core;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests;

[Collection("SionShockSolver")]
public sealed class MultiMaterialBreachTests
{
    private static readonly Vector3 ValereHitPoint = new(183.55f, 115.50f, -257.60f);

    private static ArenaSession CreateSionSession(int seed = 42)
    {
        var session = new ArenaSession(seed: seed, mapKind: ArenaMapKind.Sion, skipInitialDrop: true);
        session.State.Phase = MatchPhase.Active;
        return session;
    }

    private static bool TryFindSolidWallBayForMaterial(
        ArenaSession session,
        CgaMaterialClass targetMat,
        CgaMicroZone? requiredMicroZone,
        bool excludeOldTownAndFortress,
        float minZoneHp,
        out CgaBuildingMeta building,
        out byte zoneIndex,
        out WallBaySegment seg,
        out Vector3 hitPt)
    {
        var city = session.State.SionCity!;
        var catalog = city.Catalog;
        var sion = session.State.SionMap!;

        for (int bi = 0; bi < catalog.Buildings.Count; bi++)
        {
            var b = catalog.Buildings[bi];
            if (requiredMicroZone.HasValue && b.MicroZone != requiredMicroZone.Value)
            {
                continue;
            }
            if (excludeOldTownAndFortress &&
                (b.MicroZone == CgaMicroZone.OldTown || b.MicroZone == CgaMicroZone.Fortress))
            {
                continue;
            }

            var zones = catalog.GetZonesForBuilding(b.BuildingId);
            var topo = catalog.GetConstructiveTopology(b.BuildingId);
            for (int zi = 0; zi < zones.Length; zi++)
            {
                ref readonly var zm = ref zones[zi];
                if (zm.Kind != CgaZoneKind.WallBay ||
                    zm.MaterialClass != targetMat ||
                    zm.IsElevatedSpan ||
                    zm.MaxHp < minZoneHp ||
                    !ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in b, in zm))
                {
                    continue;
                }
                if (!catalog.TryGetConstructiveZoneData(b.BuildingId, zi, out var zData) || zData.Segments.Length == 0)
                {
                    continue;
                }

                for (int si = 0; si < zData.Segments.Length; si++)
                {
                    var prof = catalog.ConstructiveProfiles[zData.ProfileIndices[si]];
                    bool hasOvr = topo.TryGetWinOverride((byte)zi, (byte)si, out _);
                    if (hasOvr || prof.ProcWinCols > 0)
                    {
                        continue;
                    }

                    ref readonly var cand = ref zData.Segments[si];
                    float spanU = cand.UMax - cand.UMin;
                    float spanY = cand.YTop - cand.YBot;
                    if (spanU < 2.2f || spanY < 2.2f)
                    {
                        continue;
                    }

                    float midU = 0.5f * (cand.UMin + cand.UMax);
                    float midY = 0.5f * (cand.YBot + cand.YTop);
                    Vector3 wHit = cand.LocalToWorld(midU, midY, 0f);
                    Vector3 wOut = cand.LocalToWorld(midU, midY, +1.6f);
                    Vector3 wIn = cand.LocalToWorld(midU, midY, -(cand.WallThicknessM + 0.9f));

                    if (sion.IsInsideAnyBuildingXz(wOut.X, wOut.Z, 0.25f))
                    {
                        continue;
                    }
                    if (session.State.Terrain.SampleHeight(wOut.X, wOut.Z) > midY - 0.35f ||
                        session.State.Terrain.SampleHeight(wIn.X, wIn.Z) > midY - 0.35f)
                    {
                        continue;
                    }

                    session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, wHit.X, wHit.Z);
                    if (!session.HasLineOfSight(wOut.X, wOut.Y, wOut.Z, wIn.X, wIn.Y, wIn.Z))
                    {
                        var pre = session.CastWorldRayClosest(wOut, wIn - wOut);
                        if (pre.Hit && Box3DPhysicsTileSync.IsBuildingTileStableId(pre.StableId))
                        {
                            building = b;
                            zoneIndex = (byte)zi;
                            seg = cand;
                            hitPt = wHit;
                            return true;
                        }
                    }
                }
            }
        }

        building = default;
        zoneIndex = 0;
        seg = default;
        hitPt = default;
        return false;
    }

    private static bool TryFindOpenGapThroughDecomposedWall(
        SionCityDestructionState city,
        WallAssemblyRecipe recipe,
        ushort buildingId,
        byte zoneIndex,
        in WallBaySegment seg,
        out Vector3 outPt,
        out Vector3 inPt)
    {
        foreach (var kv in city.DecomposedWallCells)
        {
            if (kv.Key.BuildingId != buildingId ||
                kv.Key.ZoneIndex != zoneIndex ||
                kv.Key.SegIndex != seg.SegIndex ||
                kv.Key.Kind != ConstructiveMemberKind.WallCell ||
                kv.Value.MissingCount == 0)
            {
                continue;
            }

            float u0 = MathF.Max(kv.Key.CellU * recipe.CellWidthM, seg.UMin);
            float u1 = MathF.Min((kv.Key.CellU + 1) * recipe.CellWidthM, seg.UMax);
            float y0 = MathF.Max(kv.Key.CellV * recipe.CellHeightM, seg.YBot);
            float y1 = MathF.Min((kv.Key.CellV + 1) * recipe.CellHeightM, seg.YTop);
            if (u1 - u0 < 0.2f || y1 - y0 < 0.2f)
            {
                continue;
            }

            for (int sy = 1; sy <= 9; sy++)
            {
                float y = y0 + (y1 - y0) * (sy / 10f);
                for (int su = 1; su <= 9; su++)
                {
                    float u = u0 + (u1 - u0) * (su / 10f);
                    bool blocked = false;
                    for (int pid = 0; pid < recipe.Primitives.Length; pid++)
                    {
                        if (kv.Value.IsMissing(pid)) continue;
                        if (seg.TryClipPrimitive(recipe, pid, kv.Key.CellU, kv.Key.CellV,
                            out float pu0, out float pu1, out float py0, out float py1, out _, out _) &&
                            u >= pu0 - 0.05f && u <= pu1 + 0.05f && y >= py0 - 0.05f && y <= py1 + 0.05f)
                        {
                            blocked = true;
                            break;
                        }
                    }
                    if (!blocked)
                    {
                        outPt = seg.LocalToWorld(u, y, +1.8f);
                        inPt = seg.LocalToWorld(u, y, -(seg.WallThicknessM + 1.1f));
                        return true;
                    }
                }
            }
        }

        outPt = default;
        inPt = default;
        return false;
    }

    private static void AssertScarLedgerRoundtripZeroSolvers(
        ArenaSession session,
        SionCityDestructionState city,
        IReadOnlyList<WallBreachEvent> breaches)
    {
        foreach (var b in breaches)
        {
            var (mLo, mHi) = WallCellState.UnpackMissing11Bytes(b.MissingMask11);
            session.State.ScarLedger.RecordWallCellState(
                new WallCellKey(b.BuildingId, b.ZoneIndex, b.SegIndex, b.CellU, b.CellV, b.MemberKind),
                mLo,
                mHi);
        }

        var snap = session.State.ScarLedger.ToSnapshot();
        int solversBefore = WallCellShockSolver.ShockSolverInvocationCount;
        var restoredCity = new SionCityDestructionState(city.Catalog);
        restoredCity.ApplyScarEntries(snap.Buildings);

        Assert.Equal(solversBefore, WallCellShockSolver.ShockSolverInvocationCount);
        Assert.Equal(city.ActiveDecomposedCellCount, restoredCity.ActiveDecomposedCellCount);
        foreach (var kv in city.DecomposedWallCells)
        {
            Assert.True(restoredCity.DecomposedWallCells.TryGetValue(kv.Key, out var restoredCell));
            Assert.Equal(kv.Value.MissingLo, restoredCell!.MissingLo);
            Assert.Equal(kv.Value.MissingHi, restoredCell.MissingHi);
        }
    }

    [Fact]
    public void MaterialProfiles_MatchCut18b2bThresholdsAndCityWideGateAndTintClasses()
    {
        var fortress = ConstructiveMaterialProfile.ForClass(CgaMaterialClass.FortressStone);
        Assert.Equal(60f, fortress.DamageThreshold);
        Assert.Equal(1.00f, fortress.BondMul);
        Assert.True(fortress.HasLimeMortar);
        Assert.False(fortress.HasRebarCage);

        var masonry = ConstructiveMaterialProfile.ForClass(CgaMaterialClass.Masonry);
        Assert.Equal(48f, masonry.DamageThreshold);
        Assert.Equal(0.72f, masonry.BondMul);
        Assert.True(masonry.HasLimeMortar);
        Assert.False(masonry.HasRebarCage);

        var concrete = ConstructiveMaterialProfile.ForClass(CgaMaterialClass.Concrete);
        Assert.Equal(75f, concrete.DamageThreshold);
        Assert.Equal(1.45f, concrete.BondMul);
        Assert.False(concrete.HasLimeMortar);
        Assert.True(concrete.HasRebarCage);

        var steel = ConstructiveMaterialProfile.ForClass(CgaMaterialClass.Steel);
        Assert.Equal(42f, steel.DamageThreshold);
        Assert.Equal(0.55f, steel.BondMul);
        Assert.False(steel.HasLimeMortar);
        Assert.False(steel.HasRebarCage);

        var timber = ConstructiveMaterialProfile.ForClass(CgaMaterialClass.TimberOrGlass);
        Assert.Equal(28f, timber.DamageThreshold);
        Assert.Equal(0.48f, timber.BondMul);
        Assert.False(timber.HasLimeMortar);
        Assert.False(timber.HasRebarCage);

        // City-wide gate enables ALL WallBay + FloorSlab zones regardless of microzone
        foreach (CgaMicroZone mz in Enum.GetValues<CgaMicroZone>())
        {
            var dummyBldg = new CgaBuildingMeta(0, 0, 0, 0, mz, CgaArchStyle.Residential, 1, 0, 0, Vector3.Zero, Vector3.One, 0f, 10f, 1UL, "b");
            foreach (CgaMaterialClass mc in Enum.GetValues<CgaMaterialClass>())
            {
                Assert.True(ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in dummyBldg,
                    new CgaZoneMeta(0UL, CgaZoneKind.WallBay, mc, CgaZoneFlags.None, 0, 1000f, 1000f, Vector3.Zero, Vector3.One)));
                Assert.True(ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in dummyBldg,
                    new CgaZoneMeta(0UL, CgaZoneKind.FloorSlab, mc, CgaZoneFlags.None, 0, 1000f, 1000f, Vector3.Zero, Vector3.One)));
                Assert.False(ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in dummyBldg,
                    new CgaZoneMeta(0UL, CgaZoneKind.RoofSegment, mc, CgaZoneFlags.None, 0, 1000f, 1000f, Vector3.Zero, Vector3.One)));
            }
        }

        // Shader tint classes remain non-overlapping across all materials
        Assert.Equal(0.00f, ConstructiveKitCatalog.GetShaderMaterialTintClass(CgaMaterialClass.FortressStone, ConstructivePrimRole.WallStone));
        Assert.Equal(0.42f, ConstructiveKitCatalog.GetShaderMaterialTintClass(CgaMaterialClass.Masonry, ConstructivePrimRole.WallStone, -1));
        Assert.Equal(0.50f, ConstructiveKitCatalog.GetShaderMaterialTintClass(CgaMaterialClass.Concrete, ConstructivePrimRole.WallStone, 8));
        Assert.Equal(0.58f, ConstructiveKitCatalog.GetShaderMaterialTintClass(CgaMaterialClass.Steel, ConstructivePrimRole.WallStone, 9));
        Assert.Equal(0.66f, ConstructiveKitCatalog.RebarShaderTintClass);
        Assert.Equal(0.75f, ConstructiveKitCatalog.GetShaderMaterialTintClass(CgaMaterialClass.TimberOrGlass, ConstructivePrimRole.WallStone, 14));
        Assert.Equal(1.00f, ConstructiveKitCatalog.GetShaderMaterialTintClass(CgaMaterialClass.Masonry, ConstructivePrimRole.WindowGlass));
    }

    [Fact]
    public void ConcreteWallBay_Requires75fThreshold_ExposesRebarSlotsOpensBox3DLoSAndPersists()
    {
        using var session = CreateSionSession();
        var city = session.State.SionCity!;
        var recipe = WallAssemblyRecipe.LoadValereOrThrow();

        Assert.True(TryFindSolidWallBayForMaterial(
            session, CgaMaterialClass.Concrete, requiredMicroZone: null, excludeOldTownAndFortress: true, minZoneHp: 1200f,
            out var bldg, out byte zoneIdx, out var seg, out var hitPt));

        int solversBefore = WallCellShockSolver.ShockSolverInvocationCount;
        var fracs = new List<BuildingFractureEvent>();
        var stamps = new List<TerrainStampEvent>();
        var breaches = new List<WallBreachEvent>();

        // 68f is >= Valere's 60f, but < Concrete's 75f threshold -> MUST NOT breach Concrete
        city.ApplyBlastDamage(hitPt, splashRadius: 2.6f, rawDamage: 68f, fracs, stamps, breaches, session.State.Terrain);
        Assert.Equal(solversBefore, WallCellShockSolver.ShockSolverInvocationCount);
        Assert.Equal(0, city.ActiveDecomposedCellCount);
        Assert.Empty(breaches);

        // >= 75f ordnance breaches Concrete, exposing OuterMoellon/Boutisse rebar cage slots
        for (int shot = 0; shot < 3; shot++)
        {
            city.ApplyBlastDamage(hitPt, splashRadius: 2.8f, rawDamage: 125f, fracs, stamps, breaches, session.State.Terrain);
        }
        Assert.True(WallCellShockSolver.ShockSolverInvocationCount > solversBefore);
        Assert.True(city.HasZoneDecomposedCells(bldg.BuildingId, zoneIdx));
        Assert.Contains(breaches, e => e.BuildingId == bldg.BuildingId && e.ZoneIndex == zoneIdx && e.MemberKind == (byte)ConstructiveMemberKind.WallCell);

        bool anyMissingRebarCarrierSlot = false;
        foreach (var kv in city.DecomposedWallCells)
        {
            if (kv.Key.BuildingId != bldg.BuildingId || kv.Key.ZoneIndex != zoneIdx) continue;
            for (int pid = 0; pid < recipe.Primitives.Length; pid++)
            {
                var role = recipe.Primitives[pid].Role;
                if ((role == WallPrimitiveRole.OuterMoellon || role == WallPrimitiveRole.Boutisse) && kv.Value.IsMissing(pid))
                {
                    anyMissingRebarCarrierSlot = true;
                    break;
                }
            }
        }
        Assert.True(anyMissingRebarCarrierSlot, "Expected breached Concrete WallCell to have missing OuterMoellon/Boutisse slots for rebar grid emission.");

        Assert.True(TryFindOpenGapThroughDecomposedWall(city, recipe, bldg.BuildingId, zoneIdx, in seg, out var gapOut, out var gapIn),
            "Expected breached Concrete cell to open a geometric through-gap.");
        session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 16);
        session.Step();
        Assert.True(session.HasLineOfSight(gapOut.X, gapOut.Y, gapOut.Z, gapIn.X, gapIn.Y, gapIn.Z),
            "Expected Core + Box3D raycast to pass cleanly through breached Concrete gap.");

        AssertScarLedgerRoundtripZeroSolvers(session, city, breaches);
    }

    [Fact]
    public void SuburbanMasonry_Backstein48fThreshold_BreachesAt52fOpensBox3DLoSAndPersists()
    {
        using var session = CreateSionSession();
        var city = session.State.SionCity!;
        var catalog = city.Catalog;

        // Suburban Masonry residential bays use ProcWinCols > 0 FramedWindowUnit (48f Backstein threshold).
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
            if (b.MicroZone != CgaMicroZone.Suburban) continue;
            var zones = catalog.GetZonesForBuilding(b.BuildingId);
            var topo = catalog.GetConstructiveTopology(b.BuildingId);
            for (int zi = 0; zi < zones.Length && !found; zi++)
            {
                ref readonly var zm = ref zones[zi];
                if (zm.Kind != CgaZoneKind.WallBay ||
                    zm.MaterialClass != CgaMaterialClass.Masonry ||
                    zm.MaxHp < 1000f ||
                    !ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in b, in zm))
                {
                    continue;
                }
                if (!catalog.TryGetConstructiveZoneData(b.BuildingId, zi, out var zData)) continue;
                for (int si = 0; si < zData.Segments.Length && !found; si++)
                {
                    var prof = catalog.ConstructiveProfiles[zData.ProfileIndices[si]];
                    if (prof.ProcWinCols == 0) continue;
                    ref readonly var candSeg = ref zData.Segments[si];
                    bool hasOvr = topo.TryGetWinOverride((byte)zi, (byte)si, out var ovr);
                    float segVisYBot = catalog.GetSegmentVisYBot(in candSeg, session.State.Terrain);
                    var grid = SegmentCellGrid.ForSegment(in candSeg, in prof, hasOvr, segVisYBot);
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
                                Vector3 outChk = candSeg.LocalToWorld(wMidU, wMidY, +1.5f);
                                Vector3 inChk = candSeg.LocalToWorld(wMidU, wMidY, -(candSeg.WallThicknessM + 0.6f));
                                if (session.State.SionMap!.IsInsideAnyBuildingXz(outChk.X, outChk.Z, 0.25f)) continue;
                                if (session.State.Terrain.SampleHeight(outChk.X, outChk.Z) > wMidY - 0.35f ||
                                    session.State.Terrain.SampleHeight(inChk.X, inChk.Z) > wMidY - 0.35f) continue;

                                // Verify clean exterior -> interior ray blocked ONLY by this window cell before breach
                                session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, outChk.X, outChk.Z);
                                var preWinHit = session.CastWorldRayClosest(outChk, inChk - outChk);
                                if (!preWinHit.Hit || !Box3DPhysicsTileSync.IsBuildingTileStableId(preWinHit.StableId)) continue;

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
        Assert.True(found, "Expected a Suburban Masonry WallBay with procedural windows.");

        var hitTopo = catalog.GetConstructiveTopology(bldgId);
        catalog.TryGetConstructiveZoneData(bldgId, zoneIdx, out var hitZData);
        var hitProf = catalog.ConstructiveProfiles[hitZData!.ProfileIndices[segIdx]];
        bool hitHasOvr = hitTopo.TryGetWinOverride(zoneIdx, segIdx, out _);
        float hitVisYBot = catalog.GetSegmentVisYBot(in seg, session.State.Terrain);
        var hitGrid = SegmentCellGrid.ForSegment(in seg, in hitProf, hitHasOvr, hitVisYBot);
        Span<ConstructiveLocalBox> wBoxes = stackalloc ConstructiveLocalBox[ConstructiveKitCatalog.FramedWindowPrimitiveCount];
        ConstructiveGeometryKernel.BuildFramedWindowLocalBoxes(in seg, in winSpec, in hitGrid, cellU, cellV, wBoxes);
        float midU = 0.5f * (wBoxes[0].U0 + wBoxes[0].U1);
        float lintelY = 0.5f * (wBoxes[26].Y0 + wBoxes[26].Y1);
        Vector3 masonryHit = seg.LocalToWorld(midU, lintelY, -0.10f);

        session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, masonryHit.X, masonryHit.Z);

        var fracs = new List<BuildingFractureEvent>();
        var stamps = new List<TerrainStampEvent>();
        var breaches = new List<WallBreachEvent>();
        var winKey = new WallCellKey(bldgId, zoneIdx, segIdx, cellU, cellV, (byte)ConstructiveMemberKind.FramedWindowUnit);

        // 44f < 48f Masonry threshold: glass/shutters may shatter, but Backstein masonry (0..37) MUST stay intact
        city.ApplyBlastDamage(masonryHit, splashRadius: 1.5f, rawDamage: 44f, fracs, stamps, breaches, session.State.Terrain);
        Assert.True(city.TryGetWallCellState(in winKey, out var after44));
        for (int pid = 0; pid < 38; pid++)
        {
            if (wBoxes[pid].IsValid)
            {
                Assert.False(after44!.IsMissing(pid), $"44f (< 48f) must not breach Suburban Masonry primitive {pid}");
            }
        }

        // 52f >= 48f Masonry threshold (< Valere 60f!): breaches Suburban Backstein masonry & opens LoS
        city.ApplyBlastDamage(masonryHit, splashRadius: 2.8f, rawDamage: 52f, fracs, stamps, breaches, session.State.Terrain);
        Assert.True(city.TryGetWallCellState(in winKey, out var after52));
        ulong masonryMask = (1UL << 38) - 1UL;
        Assert.True((after52!.MissingLo & masonryMask) != 0UL, "Expected 52f (>= 48f) to breach Suburban Backstein masonry!");

        session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 16);
        session.Step();
        Vector3 outPt = seg.LocalToWorld(midU, 0.5f * (winSpec.Y0 + winSpec.Y1), +1.5f);
        Vector3 inPt = seg.LocalToWorld(midU, 0.5f * (winSpec.Y0 + winSpec.Y1), -(seg.WallThicknessM + 0.6f));
        Assert.True(session.HasLineOfSight(outPt.X, outPt.Y, outPt.Z, inPt.X, inPt.Y, inPt.Z),
            "Expected Box3D raycast to pass through breached Suburban Backstein aperture.");

        AssertScarLedgerRoundtripZeroSolvers(session, city, breaches);
    }

    [Fact]
    public void IndustrialSteel_42fThreshold_BreachesAt45fOpensBox3DLoSAndPersists()
    {
        using var session = CreateSionSession();
        var city = session.State.SionCity!;
        var recipe = WallAssemblyRecipe.LoadValereOrThrow();

        Assert.True(TryFindSolidWallBayForMaterial(
            session, CgaMaterialClass.Steel, requiredMicroZone: CgaMicroZone.Ronquoz, excludeOldTownAndFortress: true, minZoneHp: 800f,
            out var bldg, out byte zoneIdx, out var seg, out var hitPt));

        int solversBefore = WallCellShockSolver.ShockSolverInvocationCount;
        var fracs = new List<BuildingFractureEvent>();
        var stamps = new List<TerrainStampEvent>();
        var breaches = new List<WallBreachEvent>();

        // 38f < Steel 42f threshold -> zero breaches
        city.ApplyBlastDamage(hitPt, splashRadius: 2.5f, rawDamage: 38f, fracs, stamps, breaches, session.State.Terrain);
        Assert.Equal(solversBefore, WallCellShockSolver.ShockSolverInvocationCount);
        Assert.Equal(0, city.ActiveDecomposedCellCount);

        // 45f >= Steel 42f threshold (< Masonry 48f!) -> breaches industrial Steel cladding
        for (int shot = 0; shot < 3; shot++)
        {
            city.ApplyBlastDamage(hitPt, splashRadius: 2.8f, rawDamage: 45f, fracs, stamps, breaches, session.State.Terrain);
        }
        Assert.True(WallCellShockSolver.ShockSolverInvocationCount > solversBefore);
        Assert.True(city.HasZoneDecomposedCells(bldg.BuildingId, zoneIdx));
        Assert.NotEmpty(breaches);

        Assert.True(TryFindOpenGapThroughDecomposedWall(city, recipe, bldg.BuildingId, zoneIdx, in seg, out var gapOut, out var gapIn),
            "Expected breached Industrial Steel cell to open a geometric through-gap.");
        session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 16);
        session.Step();
        Assert.True(session.HasLineOfSight(gapOut.X, gapOut.Y, gapOut.Z, gapIn.X, gapIn.Y, gapIn.Z),
            "Expected Box3D raycast to pass through torn Steel cladding hole.");

        AssertScarLedgerRoundtripZeroSolvers(session, city, breaches);
    }

    [Fact]
    public void TimberOrGlass_28fThreshold_BreachesBelowSteel42fAndPersists()
    {
        using var session = CreateSionSession();
        var city = session.State.SionCity!;
        var recipe = WallAssemblyRecipe.LoadValereOrThrow();
        var timberProfile = ConstructiveMaterialProfile.ForClass(CgaMaterialClass.TimberOrGlass);

        // If a TimberOrGlass WallBay with enough zone HP to survive > 1 shot exists, test live SionCityDestructionState;
        // otherwise verify directly via WallCellShockSolver + ScarLedger persistence.
        if (TryFindSolidWallBayForMaterial(
            session, CgaMaterialClass.TimberOrGlass, requiredMicroZone: null, excludeOldTownAndFortress: true, minZoneHp: 600f,
            out var bldg, out byte zoneIdx, out var seg, out var hitPt))
        {
            int solversBefore = WallCellShockSolver.ShockSolverInvocationCount;
            var fracs = new List<BuildingFractureEvent>();
            var stamps = new List<TerrainStampEvent>();
            var breaches = new List<WallBreachEvent>();

            city.ApplyBlastDamage(hitPt, splashRadius: 2.5f, rawDamage: 25f, fracs, stamps, breaches, session.State.Terrain);
            Assert.Equal(solversBefore, WallCellShockSolver.ShockSolverInvocationCount);
            Assert.Equal(0, city.ActiveDecomposedCellCount);

            for (int shot = 0; shot < 2; shot++)
            {
                city.ApplyBlastDamage(hitPt, splashRadius: 2.6f, rawDamage: 32f, fracs, stamps, breaches, session.State.Terrain);
            }
            Assert.True(WallCellShockSolver.ShockSolverInvocationCount > solversBefore);
            Assert.True(city.HasZoneDecomposedCells(bldg.BuildingId, zoneIdx));
            Assert.NotEmpty(breaches);

            Assert.True(TryFindOpenGapThroughDecomposedWall(city, recipe, bldg.BuildingId, zoneIdx, in seg, out var gapOut, out var gapIn));
            session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 16);
            session.Step();
            Assert.True(session.HasLineOfSight(gapOut.X, gapOut.Y, gapOut.Z, gapIn.X, gapIn.Y, gapIn.Z));
            AssertScarLedgerRoundtripZeroSolvers(session, city, breaches);
        }
        else
        {
            var synthSeg = new WallBaySegment(
                SegIndex: 0,
                T_U: Vector3.UnitX,
                N_Out: Vector3.UnitZ,
                PlaneD: 0f,
                UMin: 0f,
                UMax: 4f,
                UMinInner: 0f,
                UMaxInner: 4f,
                YBot: 0f,
                YTop: 4f,
                WallThicknessM: 0.30f);
            var cells = new Dictionary<WallCellKey, WallCellState>();
            var updates = new List<WallCellUpdate>();
            Vector3 synthHit = synthSeg.LocalToWorld(2.0f, 1.5f, 0f);

            int below = WallCellShockSolver.SolveImpact(
                recipe, 1, 0, in synthSeg, synthHit, 2.2f, 25f, in timberProfile,
                session.State.Terrain, cells, updates, out _, out _, out _, out _, out _, countInvocation: false);
            Assert.Equal(0, below);
            Assert.Empty(cells);

            int above = WallCellShockSolver.SolveImpact(
                recipe, 1, 0, in synthSeg, synthHit, 2.4f, 32f, in timberProfile,
                session.State.Terrain, cells, updates, out int detached, out _, out _, out _, out _, countInvocation: false);
            Assert.True(above > 0 && detached > 0, "Expected 32f (>= 28f) to breach TimberOrGlass WallCell.");

            var timberKey = new WallCellKey(1, 0, 0, 1, 0);
            Assert.True(city.ApplyWallCellMissingMask(in timberKey, cells[timberKey].MissingLo, cells[timberKey].MissingHi));
            session.State.ScarLedger.RecordWallCellState(in timberKey, cells[timberKey].MissingLo, cells[timberKey].MissingHi);
            var snap = session.State.ScarLedger.ToSnapshot();
            var restored = new SionCityDestructionState(city.Catalog);
            restored.ApplyScarEntries(snap.Buildings);
            Assert.True(restored.TryGetWallCellState(in timberKey, out var rc) && rc!.MissingLo == cells[timberKey].MissingLo);
        }
    }

    [Fact]
    public void CityWideFloorSlab_OutsideOldTownAndFortress_PunchesVerticalBox3DLoSAndPersists()
    {
        using var session = CreateSionSession();
        var city = session.State.SionCity!;
        var catalog = city.Catalog;

        ushort bldgId = 0;
        byte slabZoneIdx = 0;
        CgaZoneMeta slabZone = default;
        byte quadIdx = 0;
        Vector3 qCenter = default;
        Vector3 qMin = default;
        Vector3 qMax = default;
        bool found = false;

        for (int bi = 0; bi < catalog.Buildings.Count && !found; bi++)
        {
            var b = catalog.Buildings[bi];
            if (b.MicroZone == CgaMicroZone.OldTown || b.MicroZone == CgaMicroZone.Fortress)
            {
                continue;
            }
            var topo = catalog.GetConstructiveTopology(b.BuildingId);
            if (topo.Slabs.Length == 0) continue;
            var zones = catalog.GetZonesForBuilding(b.BuildingId);
            for (int si = 0; si < topo.Slabs.Length && !found; si++)
            {
                var sm = topo.Slabs[si];
                if (sm.ZoneIndex >= zones.Length ||
                    zones[sm.ZoneIndex].Kind != CgaZoneKind.FloorSlab ||
                    zones[sm.ZoneIndex].MaxHp < 1000f ||
                    !ConstructiveKitCatalog.IsZoneEnabledForLiveBreach(in b, in zones[sm.ZoneIndex]))
                {
                    continue;
                }

                var tGeom = catalog.GetFloorSlabGeometry(b.BuildingId, sm.ZoneIndex);
                byte pickedQ = 0;
                Vector2 ptXZ = default;
                bool hasPt = false;
                for (byte cq = 0; cq < 4; cq++)
                {
                    if (tGeom.TryGetQuadInteriorPoint(cq, out ptXZ))
                    {
                        pickedQ = cq;
                        hasPt = true;
                        break;
                    }
                }
                if (!hasPt) continue;

                ConstructiveGeometryKernel.GetFloorSlabQuadBounds(in zones[sm.ZoneIndex], pickedQ, out var cMin, out var cMax);
                if (cMax.X - cMin.X < 2.0f || cMax.Z - cMin.Z < 2.0f) continue;

                Vector3 mid = new(ptXZ.X, 0.5f * (cMin.Y + cMax.Y), ptXZ.Y);
                float terrY = session.State.Terrain.SampleHeight(mid.X, mid.Z);
                if (cMin.Y < terrY + 1.0f) continue;

                Vector3 aboveTest = new(mid.X, cMax.Y + 0.4f, mid.Z);
                Vector3 belowTest = new(mid.X, cMin.Y - 0.4f, mid.Z);
                session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, mid.X, mid.Z);
                var preHit = session.CastWorldRayClosest(aboveTest, belowTest - aboveTest);
                if (preHit.Hit && Box3DPhysicsTileSync.IsBuildingTileStableId(preHit.StableId) &&
                    !session.HasLineOfSight(aboveTest.X, aboveTest.Y, aboveTest.Z, belowTest.X, belowTest.Y, belowTest.Z))
                {
                    // Confirm no other zone sits along [belowTest.Y .. aboveTest.Y] at (mid.X, mid.Z)
                    bool blockedByOtherZone = false;
                    for (int oz = 0; oz < zones.Length; oz++)
                    {
                        if (oz == sm.ZoneIndex) continue;
                        ref readonly var zOther = ref zones[oz];
                        if (mid.X >= zOther.BoundsMin.X && mid.X <= zOther.BoundsMax.X &&
                            mid.Z >= zOther.BoundsMin.Z && mid.Z <= zOther.BoundsMax.Z &&
                            zOther.BoundsMax.Y >= belowTest.Y && zOther.BoundsMin.Y <= aboveTest.Y)
                        {
                            blockedByOtherZone = true;
                            break;
                        }
                    }
                    if (!blockedByOtherZone)
                    {
                        bldgId = b.BuildingId;
                        slabZoneIdx = sm.ZoneIndex;
                        quadIdx = pickedQ;
                        slabZone = zones[sm.ZoneIndex];
                        qCenter = mid;
                        qMin = cMin;
                        qMax = cMax;
                        found = true;
                    }
                }
            }
        }
        Assert.True(found, "Expected a non-OldTown/non-Fortress building with an unobstructed upper FloorSlab.");

        var fracs = new List<BuildingFractureEvent>();
        var stamps = new List<TerrainStampEvent>();
        var breaches = new List<WallBreachEvent>();
        city.ApplyBlastDamage(qCenter, splashRadius: 3.0f, rawDamage: 140f, fracs, stamps, breaches, session.State.Terrain);

        var slabKey = new WallCellKey(bldgId, slabZoneIdx, quadIdx, 0, 0, (byte)ConstructiveMemberKind.FloorSlabQuadrant);
        Assert.True(city.TryGetWallCellState(in slabKey, out var slabState));
        Assert.True(slabState!.MissingCount > 0);
        Assert.Contains(breaches, e => e.BuildingId == bldgId && e.ZoneIndex == slabZoneIdx && e.MemberKind == (byte)ConstructiveMemberKind.FloorSlabQuadrant);

        session.TileSync.FlushDirtyBuildingTiles(session.World, city, maxTilesPerTick: 16);
        session.Step();

        Vector3 above = new(qCenter.X, qMax.Y + 0.4f, qCenter.Z);
        Vector3 below = new(qCenter.X, qMin.Y - 0.4f, qCenter.Z);
        Assert.True(session.HasLineOfSight(above.X, above.Y, above.Z, below.X, below.Y, below.Z),
            "Expected punched city-wide FloorSlabQuadrant to open vertical LoS.");
        var boxDown = session.CastWorldRayClosest(above, below - above);
        Assert.False(boxDown.Hit && Box3DPhysicsTileSync.IsBuildingTileStableId(boxDown.StableId),
            "Expected Box3D vertical ray to pass cleanly through punched city-wide FloorSlabQuadrant.");

        AssertScarLedgerRoundtripZeroSolvers(session, city, breaches);
    }

    [Fact]
    public void ValereFortressStone_Preserves60fThresholdAndZeroFloatingAuditInvariance()
    {
        using var session = CreateSionSession();
        var city = session.State.SionCity!;
        var recipe = WallAssemblyRecipe.LoadValereOrThrow();
        int solversBefore = WallCellShockSolver.ShockSolverInvocationCount;

        var fracs = new List<BuildingFractureEvent>();
        var stamps = new List<TerrainStampEvent>();
        var breaches = new List<WallBreachEvent>();

        // 55f breaches Masonry (48f), Steel (42f), Timber (28f), but MUST NOT breach Valere FortressStone (60f)
        city.ApplyBlastDamage(ValereHitPoint, splashRadius: 2.5f, rawDamage: 55f, fracs, stamps, breaches, session.State.Terrain);
        Assert.Equal(solversBefore, WallCellShockSolver.ShockSolverInvocationCount);
        Assert.Equal(0, city.ActiveDecomposedCellCount);
        Assert.Empty(breaches);

        // 85f (>= 60f) breaches Valere identically and passes floating-primitive audit
        city.ApplyBlastDamage(ValereHitPoint, splashRadius: 2.8f, rawDamage: 85f, fracs, stamps, breaches, session.State.Terrain);
        Assert.Equal(solversBefore + 1, WallCellShockSolver.ShockSolverInvocationCount);
        Assert.InRange(city.ActiveDecomposedCellCount, 1, 18);

        var auditedZones = new HashSet<(ushort Bid, byte Zone)>();
        foreach (var kv in city.DecomposedWallCells)
        {
            var segsKv = city.Catalog.GetFortressWallSegments(kv.Key.BuildingId, kv.Key.ZoneIndex);
            if (kv.Key.SegIndex >= segsKv.Length) continue;
            ref readonly var s = ref segsKv[kv.Key.SegIndex];
            bool ok = WallCellShockSolver.AuditCellHasNoFloatingPrimitives(
                recipe, in s, kv.Key, kv.Value, city.DecomposedWallCells, session.State.Terrain, out string reason);
            Assert.True(ok, reason);
            auditedZones.Add((kv.Key.BuildingId, kv.Key.ZoneIndex));
        }
        Assert.NotEmpty(auditedZones);
        foreach (var (aBid, aZone) in auditedZones)
        {
            var segsA = city.Catalog.GetFortressWallSegments(aBid, aZone);
            for (int si = 0; si < segsA.Length; si++)
            {
                bool intactOk = WallCellShockSolver.AuditSegmentHasNoFloatingIntactCellsOverVoid(
                    recipe, aBid, aZone, in segsA[si], city.DecomposedWallCells, session.State.Terrain, out string intactReason);
                Assert.True(intactOk, intactReason);
            }
        }
    }

    [Fact]
    public void MortarlessWalls_ConcreteAndSteel_EmitZeroMortarBoxesInCollisionAndRaycast_WhileFortressStoneRetainsMortar()
    {
        using var session = CreateSionSession();
        var city = session.State.SionCity!;
        var recipe = WallAssemblyRecipe.LoadValereOrThrow();

        static (int BondIdx, short Cu, short Cv, Vector3 RayOut, Vector3 RayIn) FindBondTestSite(
            WallAssemblyRecipe r, in WallBaySegment s)
        {
            s.GetCellRange(r.CellWidthM, r.CellHeightM, out short minCu, out short maxCu, out short minCv, out short maxCv);
            short cu = (short)((minCu + maxCu) / 2);
            short cv = (short)((minCv + maxCv) / 2);
            for (int bi = 0; bi < r.Bonds.Length; bi++)
            {
                ref readonly var bond = ref r.Bonds[bi];
                if (bond.InterfaceKind == WallBondKind.BlocageCore) continue;
                if (!s.TryClipPrimitive(r, bond.NodeA, cu, cv, out float au0, out float au1, out float ay0, out float ay1, out float ad0, out float ad1) ||
                    !s.TryClipPrimitive(r, bond.NodeB, cu, cv, out float bu0, out float bu1, out float by0, out float by1, out float bd0, out float bd1))
                {
                    continue;
                }
                r.GetAdaptedMortarDepthRange(in bond, s.WallThicknessM, out float md0, out float md1);
                if (!s.TryClipMortarBox(bond.MortarMinLocal, bond.MortarMaxLocal, md0, md1, cu, cv, r.CellWidthM, r.CellHeightM,
                    out float mu0, out float mu1, out float my0, out float my1, out float mcd0, out float mcd1))
                {
                    continue;
                }
                float muMid = 0.5f * (mu0 + mu1);
                float myMid = 0.5f * (my0 + my1);
                bool insideA = muMid >= au0 - 0.002f && muMid <= au1 + 0.002f && myMid >= ay0 - 0.002f && myMid <= ay1 + 0.002f;
                bool insideB = muMid >= bu0 - 0.002f && muMid <= bu1 + 0.002f && myMid >= by0 - 0.002f && myMid <= by1 + 0.002f;
                if (!insideA && !insideB && mcd1 > mcd0 + 0.005f)
                {
                    return (bi, cu, cv,
                        s.LocalToWorld(muMid, myMid, +0.4f),
                        s.LocalToWorld(muMid, myMid, -(s.WallThicknessM + 0.4f)));
                }
            }
            throw new InvalidOperationException("Expected at least one non-overlapping mortar joint between two bonded blocks.");
        }

        static (ulong Lo, ulong Hi) MaskAllExcept(int primCount, params int[] keep)
        {
            ulong lo = 0UL, hi = 0UL;
            for (int pid = 0; pid < primCount; pid++)
            {
                bool keepPid = false;
                for (int k = 0; k < keep.Length; k++)
                {
                    if (keep[k] == pid) { keepPid = true; break; }
                }
                if (keepPid) continue;
                if (pid < 64) lo |= 1UL << pid;
                else hi |= 1UL << (pid - 64);
            }
            return (lo, hi & WallCellState.HighMaskBits);
        }

        static int MeasureSinglePairTriDelta(
            SionCityDestructionState cityState,
            WallAssemblyRecipe r,
            in CgaBuildingMeta bldg,
            byte zIdx,
            in WallBaySegment seg,
            out Vector3 rOut,
            out Vector3 rIn,
            out string diag)
        {
            var (bi, cu, cv, rayOut, rayIn) = FindBondTestSite(r, in seg);
            rOut = rayOut;
            rIn = rayIn;
            ref readonly var bond = ref r.Bonds[bi];
            var key = new WallCellKey(bldg.BuildingId, zIdx, seg.SegIndex, cu, cv);
            var verts = new List<Vector3>(2048);
            var idxs = new List<int>(4096);

            var (lo0, hi0) = MaskAllExcept(r.Primitives.Length);
            cityState.ApplyWallCellMissingMask(in key, lo0, hi0);
            cityState.Catalog.BuildTileCollisionMesh(bldg.Tx, bldg.Tz, _ => 0UL, verts, idxs, cityState);
            int tris0 = idxs.Count / 3;

            var (loA, hiA) = MaskAllExcept(r.Primitives.Length, bond.NodeA);
            Assert.True(cityState.ApplyWallCellMissingMask(in key, loA, hiA));
            cityState.Catalog.BuildTileCollisionMesh(bldg.Tx, bldg.Tz, _ => 0UL, verts, idxs, cityState);
            int trisA = idxs.Count / 3;

            var (loAB, hiAB) = MaskAllExcept(r.Primitives.Length, bond.NodeA, bond.NodeB);
            Assert.True(cityState.ApplyWallCellMissingMask(in key, loAB, hiAB));
            cityState.Catalog.BuildTileCollisionMesh(bldg.Tx, bldg.Tz, _ => 0UL, verts, idxs, cityState);
            int trisAB = idxs.Count / 3;

            bool rayHit = cityState.TryRaycastBuildings(rOut.X, rOut.Y, rOut.Z,
                Vector3.Normalize(rIn - rOut).X, Vector3.Normalize(rIn - rOut).Y, Vector3.Normalize(rIn - rOut).Z,
                Vector3.Distance(rOut, rIn), out float rayT);
            var mat = cityState.Catalog.GetZonesForBuilding(bldg.BuildingId)[zIdx].MaterialClass;
            diag = $"bldg={bldg.BuildingId} z={zIdx} mat={mat} seg={seg.SegIndex} cu={cu} cv={cv} bi={bi} tris0={tris0} trisA={trisA} trisAB={trisAB} rayHit={rayHit}@{rayT:F3}";
            return trisAB - trisA;
        }

        // 1. Concrete (mortarless): adding NodeB emits ONLY 12 tris (NodeB box, 0 mortar boxes) and ray through mortar gap passes
        Assert.True(TryFindSolidWallBayForMaterial(
            session, CgaMaterialClass.Concrete, requiredMicroZone: null, excludeOldTownAndFortress: true, minZoneHp: 1200f,
            out var concBldg, out byte concZone, out var concSeg, out _));
        int concDelta = MeasureSinglePairTriDelta(city, recipe, in concBldg, concZone, in concSeg, out var concOut, out var concIn, out string concDiag);
        Assert.True(concDelta == 12, $"Concrete expected 12, got {concDelta}: {concDiag}");
        Vector3 concDir = Vector3.Normalize(concIn - concOut);
        Assert.False(city.TryRaycastBuildings(concOut.X, concOut.Y, concOut.Z, concDir.X, concDir.Y, concDir.Z, Vector3.Distance(concOut, concIn), out _),
            "Expected mortarless Concrete joint gap NOT to collide in Core RaycastDecomposedZone.");
        city.RepairAll();

        // 2. Steel (mortarless): adding NodeB emits ONLY 12 tris (0 mortar boxes) and ray through mortar gap passes
        Assert.True(TryFindSolidWallBayForMaterial(
            session, CgaMaterialClass.Steel, requiredMicroZone: CgaMicroZone.Ronquoz, excludeOldTownAndFortress: true, minZoneHp: 800f,
            out var steelBldg, out byte steelZone, out var steelSeg, out _));
        int steelDelta = MeasureSinglePairTriDelta(city, recipe, in steelBldg, steelZone, in steelSeg, out var steelOut, out var steelIn, out string steelDiag);
        Assert.True(steelDelta == 12, $"Steel expected 12, got {steelDelta}: {steelDiag}");
        Vector3 steelDir = Vector3.Normalize(steelIn - steelOut);
        Assert.False(city.TryRaycastBuildings(steelOut.X, steelOut.Y, steelOut.Z, steelDir.X, steelDir.Y, steelDir.Z, Vector3.Distance(steelOut, steelIn), out _),
            "Expected mortarless Steel joint gap NOT to collide in Core RaycastDecomposedZone.");
        city.RepairAll();

        // 3. FortressStone (Valere, HasLimeMortar=true): adding NodeB emits >= 24 tris (NodeB + mortar bond box) and ray hits mortar
        Assert.True(TryFindSolidWallBayForMaterial(
            session, CgaMaterialClass.FortressStone, requiredMicroZone: CgaMicroZone.Fortress, excludeOldTownAndFortress: false, minZoneHp: 1000f,
            out var valereBldg, out byte valereZone, out var valereSeg, out _));
        int valereDelta = MeasureSinglePairTriDelta(city, recipe, in valereBldg, valereZone, in valereSeg, out var valOut, out var valIn, out string valDiag);
        Assert.True(valereDelta >= 24, $"Expected FortressStone to emit NodeB + mortar bond box (>= 24 tris), got {valereDelta}: {valDiag}");
        Vector3 valDir = Vector3.Normalize(valIn - valOut);
        Assert.True(city.TryRaycastBuildings(valOut.X, valOut.Y, valOut.Z, valDir.X, valDir.Y, valDir.Z, Vector3.Distance(valOut, valIn), out _),
            "Expected FortressStone mortar bond box to collide in Core RaycastDecomposedZone.");
    }
}
