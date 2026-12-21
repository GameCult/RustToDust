using System;
using System.Collections.Generic;
using System.Numerics;
using MessagePack;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests;

[Collection("SionShockSolver")]
public sealed class Cut68aAftershockStabilityTests
{
    private readonly ITestOutputHelper _output;

    public Cut68aAftershockStabilityTests(ITestOutputHelper output) => _output = output;

    private static ArenaSession CreateSionSession(int seed = 6801)
    {
        var session = new ArenaSession(seed: seed, mapKind: ArenaMapKind.Sion, skipInitialDrop: true);
        session.State.Phase = MatchPhase.Active;
        return session;
    }

    [Fact]
    public void SionAll3185Buildings_ZeroIntactFalseCollapses_AndZeroTallHoveringUpperStoriesWithOneBaseBay()
    {
        var sion = SionMapLoader.Load();
        var catalog = sion.CityCatalog!;
        Assert.Equal(3185, catalog.Buildings.Count);

        int intactFalseCollapses = 0;
        int tallChecked = 0;
        int tallHoveringUpper = 0;
        int plinthTotalCollapseFailures = 0;

        for (int bi = 0; bi < catalog.Buildings.Count; bi++)
        {
            var b = catalog.Buildings[bi];
            ulong intactCollapsed = catalog.ComputeUnsupportedCollapsedMask(b.BuildingId, 0UL);
            if (intactCollapsed != 0UL)
            {
                intactFalseCollapses++;
            }

            var zones = catalog.GetZonesForBuilding(b.BuildingId);
            int wallCount = 0;
            ulong baseWallMask = 0UL;
            ulong upperZoneMask = 0UL;
            ulong plinthMask = 0UL;

            for (int zi = 0; zi < zones.Length; zi++)
            {
                ulong bit = 1UL << zi;
                ref readonly var zm = ref zones[zi];
                if (zm.Kind == CgaZoneKind.Plinth)
                {
                    plinthMask |= bit;
                    continue;
                }

                bool isBaseWall = false;
                if (zm.Kind == CgaZoneKind.WallBay)
                {
                    wallCount++;
                    ulong effSupport = (zm.SupportMask & ~b.GroundAnchoredMask) != 0UL
                        ? (zm.SupportMask & ~b.GroundAnchoredMask)
                        : zm.SupportMask;
                    isBaseWall = ((effSupport | bit) & b.GroundAnchoredMask) != 0UL;
                    if (isBaseWall)
                    {
                        baseWallMask |= bit;
                    }
                }

                if (!isBaseWall)
                {
                    upperZoneMask |= bit;
                }
            }

            int baseWallCount = BitOperations.PopCount(baseWallMask);
            float height = b.RoofY - b.GroundY;
            if (height >= 12.0f && wallCount >= 12 && baseWallCount >= 3)
            {
                tallChecked++;
                for (int keepZi = 0; keepZi < zones.Length; keepZi++)
                {
                    ulong keepBit = 1UL << keepZi;
                    if ((baseWallMask & keepBit) == 0UL)
                    {
                        continue;
                    }

                    ulong destroyedBaseMask = baseWallMask & ~keepBit;
                    ulong collapsed = catalog.ComputeUnsupportedCollapsedMask(b.BuildingId, destroyedBaseMask);
                    if ((upperZoneMask & ~collapsed) != 0UL)
                    {
                        tallHoveringUpper++;
                        break;
                    }
                }

                if (plinthMask != 0UL)
                {
                    ulong allMask = b.ZoneCount == 64 ? ulong.MaxValue : ((1UL << b.ZoneCount) - 1UL);
                    ulong plinthCollapsed = catalog.ComputeUnsupportedCollapsedMask(b.BuildingId, plinthMask);
                    if (plinthCollapsed != allMask)
                    {
                        plinthTotalCollapseFailures++;
                    }
                }
            }
        }

        _output.WriteLine($"Checked {catalog.Buildings.Count} Sion buildings: intactFalseCollapses={intactFalseCollapses}, tallChecked={tallChecked}, tallHoveringUpper={tallHoveringUpper}, plinthFailures={plinthTotalCollapseFailures}");
        Assert.Equal(0, intactFalseCollapses);
        Assert.True(tallChecked >= 800, $"Expected >= 800 tall Sion buildings (>=12m, >=12 WallBays, >=3 base walls), found {tallChecked}");
        Assert.Equal(0, tallHoveringUpper);
        Assert.Equal(0, plinthTotalCollapseFailures);
    }

    [Fact]
    public void WallCellShockSolver_DropsUpperEdgeCornerCellWhenBelowMasonryBlownOut()
    {
        var sion = SionMapLoader.Load();
        var catalog = sion.CityCatalog!;
        var recipe = WallAssemblyRecipe.LoadValereOrThrow();

        ushort chosenBid = 0;
        byte chosenZi = 0;
        WallBaySegment chosenSeg = default;
        bool found = false;

        for (int bi = 0; bi < catalog.Buildings.Count && !found; bi++)
        {
            ushort bid = (ushort)bi;
            var zones = catalog.GetZonesForBuilding(bid);
            for (byte zi = 0; zi < zones.Length && !found; zi++)
            {
                if (zones[zi].Kind != CgaZoneKind.WallBay || zones[zi].MaterialClass != CgaMaterialClass.FortressStone)
                {
                    continue;
                }
                if (!catalog.TryGetConstructiveZoneData(bid, zi, out var zd) || zd.Segments.Length == 0)
                {
                    continue;
                }
                for (int si = 0; si < zd.Segments.Length; si++)
                {
                    ref readonly var seg = ref zd.Segments[si];
                    float uSpan = seg.UMax - seg.UMin;
                    float ySpan = seg.YTop - seg.YBot;
                    if (uSpan >= 4.0f && ySpan >= 4.2f)
                    {
                        chosenBid = bid;
                        chosenZi = zi;
                        chosenSeg = seg;
                        found = true;
                        break;
                    }
                }
            }
        }

        Assert.True(found, "Expected a multi-story FortressStone WallBay segment in Sion.");
        chosenSeg.GetCellRange(recipe.CellWidthM, recipe.CellHeightM, out short minCu, out _, out short minCv, out short maxCv);
        Assert.True(maxCv >= minCv + 1, "Expected at least 2 vertical courses of cells.");

        var mat = ConstructiveMaterialProfile.ForClass(CgaMaterialClass.FortressStone);
        var cellDict = new Dictionary<WallCellKey, WallCellState>();
        var updates = new List<WallCellUpdate>(32);

        // Blow out the bottom-left edge corner cell (minCu, minCv) repeatedly until its masonry is gone
        Vector3 cornerHit = chosenSeg.LocalToWorld(chosenSeg.UMin + 0.35f, chosenSeg.YBot + 0.85f, 0f);
        for (int shot = 0; shot < 3; shot++)
        {
            updates.Clear();
            WallCellShockSolver.SolveImpact(
                recipe, chosenBid, chosenZi, in chosenSeg, cornerHit,
                splashRadius: 1.6f, rawDamage: 240f, in mat, terrain: null,
                cellDict, updates, out _, out _, out _, out _, out _, countInvocation: false);
        }

        var bottomCornerKey = new WallCellKey(chosenBid, chosenZi, chosenSeg.SegIndex, minCu, minCv);
        Assert.True(cellDict.TryGetValue(bottomCornerKey, out var botState), "Expected bottom corner cell to be breached.");
        Assert.True(botState!.MissingCount >= 70, $"Expected bottom corner masonry to be blown out, got MissingCount={botState.MissingCount}");

        // Upper edge corner cell directly above (minCu, minCv + 1) must have dropped (no mid-air EdgePinMask hover)
        var upperCornerKey = new WallCellKey(chosenBid, chosenZi, chosenSeg.SegIndex, minCu, (short)(minCv + 1));
        Assert.True(cellDict.TryGetValue(upperCornerKey, out var upState), "Expected upper edge cell directly above blown-out corner to cascade into solver.");

        int survivingUpperEdgePrims = 0;
        int primCount = Math.Min(recipe.Primitives.Length, WallAssemblyRecipe.ExpectedPrimitiveCount);
        for (int pid = 0; pid < primCount; pid++)
        {
            if (!upState!.IsMissing(pid) &&
                chosenSeg.TryClipPrimitive(recipe, pid, upperCornerKey.CellU, upperCornerKey.CellV, out float pu0, out _, out _, out _, out _, out _) &&
                pu0 <= chosenSeg.UMin + 0.28f)
            {
                survivingUpperEdgePrims++;
            }
        }
        Assert.Equal(0, survivingUpperEdgePrims);

        foreach (var kv in cellDict)
        {
            Assert.True(
                WallCellShockSolver.AuditCellHasNoFloatingPrimitives(
                    recipe, in chosenSeg, kv.Key, kv.Value, cellDict, null, out string cellReason),
                cellReason);
        }
        Assert.True(
            WallCellShockSolver.AuditSegmentHasNoFloatingIntactCellsOverVoid(
                recipe, chosenBid, chosenZi, in chosenSeg, cellDict, null, out string segReason),
            segReason);
    }

    [Fact]
    public void BuildingFractureEvent_DeterministicLeanSeedFlags_AndRubbleUpTo185m()
    {
        Assert.Equal((ushort)14, ServerMatchHost.ProtocolVersion);
        Assert.Equal(0.50f, SionCityCatalog.WallBayBearingFailureThreshold);

        using var sessionA = CreateSionSession(seed: 6802);
        using var sessionB = CreateSionSession(seed: 6802);
        var cityA = sessionA.State.SionCity!;
        var cityB = sessionB.State.SionCity!;
        var catalog = cityA.Catalog;

        // Pick a tall multi-base-wall Sion building so base wall destruction produces asymmetric LeanDir
        ushort targetBid = 0;
        int firstBaseWallIdx = -1;
        int baseWallCountTarget = 0;
        for (int bi = 0; bi < catalog.Buildings.Count; bi++)
        {
            var b = catalog.Buildings[bi];
            if (b.RoofY - b.GroundY < 10.0f) continue;
            var zones = catalog.GetZonesForBuilding(b.BuildingId);
            int baseCount = 0;
            int candBase = -1;
            for (int zi = 0; zi < zones.Length; zi++)
            {
                ulong bit = 1UL << zi;
                if (zones[zi].Kind == CgaZoneKind.WallBay)
                {
                    ulong eff = (zones[zi].SupportMask & ~b.GroundAnchoredMask) != 0UL
                        ? (zones[zi].SupportMask & ~b.GroundAnchoredMask)
                        : zones[zi].SupportMask;
                    if (((eff | bit) & b.GroundAnchoredMask) != 0UL)
                    {
                        baseCount++;
                        if (candBase < 0) candBase = zi;
                    }
                }
            }
            if (baseCount >= 4 && candBase >= 0)
            {
                targetBid = b.BuildingId;
                firstBaseWallIdx = candBase;
                baseWallCountTarget = baseCount;
                break;
            }
        }
        Assert.True(firstBaseWallIdx >= 0 && baseWallCountTarget >= 4);

        var targetMeta = catalog.Buildings[targetBid];
        var targetZones = catalog.GetZonesForBuilding(targetBid);
        Vector3 hitPt = 0.5f * (targetZones[firstBaseWallIdx].BoundsMin + targetZones[firstBaseWallIdx].BoundsMax);

        sessionA.TileSync.EnsureBuildingTileResidentForWorldPos(sessionA.World, cityA, hitPt.X, hitPt.Z);
        sessionB.TileSync.EnsureBuildingTileResidentForWorldPos(sessionB.World, cityB, hitPt.X, hitPt.Z);

        var fracsA = new List<BuildingFractureEvent>();
        var fracsB = new List<BuildingFractureEvent>();
        var stampsA = new List<TerrainStampEvent>();
        var stampsB = new List<TerrainStampEvent>();

        // Hit hard enough on one flank to collapse base walls and trigger fracture event
        for (int i = 0; i < 6; i++)
        {
            cityA.ApplyBlastDamage(hitPt, splashRadius: 5.5f, rawDamage: 650f, fracsA, stampsA, outBreaches: null, sessionA.State.Terrain);
            cityB.ApplyBlastDamage(hitPt, splashRadius: 5.5f, rawDamage: 650f, fracsB, stampsB, outBreaches: null, sessionB.State.Terrain);
        }

        BuildingFractureEvent? collapseEvA = null;
        for (int i = 0; i < fracsA.Count; i++)
        {
            if (fracsA[i].BuildingId == targetBid && fracsA[i].NewlyCollapsedMask != 0UL)
            {
                collapseEvA = fracsA[i];
                break;
            }
        }
        BuildingFractureEvent? collapseEvB = null;
        for (int i = 0; i < fracsB.Count; i++)
        {
            if (fracsB[i].BuildingId == targetBid && fracsB[i].NewlyCollapsedMask != 0UL)
            {
                collapseEvB = fracsB[i];
                break;
            }
        }

        Assert.NotNull(collapseEvA);
        Assert.NotNull(collapseEvB);
        Assert.Equal(collapseEvA!.CollapseSeed, collapseEvB!.CollapseSeed);
        Assert.Equal(collapseEvA.LeanDirX, collapseEvB.LeanDirX);
        Assert.Equal(collapseEvA.LeanDirZ, collapseEvB.LeanDirZ);
        Assert.Equal(collapseEvA.CollapseFlags, collapseEvB.CollapseFlags);
        Assert.NotEqual(0u, collapseEvA.CollapseSeed);
        Assert.InRange(collapseEvA.CollapseStrength, 0.05f, 1.0f);
        Assert.NotEqual((byte)0, collapseEvA.CollapseFlags);

        float leanLen = MathF.Sqrt(collapseEvA.LeanDirX * collapseEvA.LeanDirX + collapseEvA.LeanDirZ * collapseEvA.LeanDirZ);
        Assert.InRange(leanLen, 0.99f, 1.01f);

        // Verify LeanDir points toward destroyed base side (or away from impact if TotalCollapse)
        var flags = (BuildingCollapseFlags)collapseEvA.CollapseFlags;
        if ((flags & BuildingCollapseFlags.TotalCollapse) == 0)
        {
            Vector2 survC = Vector2.Zero;
            Vector2 destC = Vector2.Zero;
            float survM = 0f, destM = 0f;
            for (int zi = 0; zi < targetZones.Length; zi++)
            {
                ulong bit = 1UL << zi;
                ref readonly var zm = ref targetZones[zi];
                if (zm.Kind != CgaZoneKind.WallBay) continue;
                ulong eff = (zm.SupportMask & ~targetMeta.GroundAnchoredMask) != 0UL
                    ? (zm.SupportMask & ~targetMeta.GroundAnchoredMask)
                    : zm.SupportMask;
                if (((eff | bit) & targetMeta.GroundAnchoredMask) == 0UL) continue;
                float m = MathF.Max(100f, zm.MassKg);
                Vector2 c = new(0.5f * (zm.BoundsMin.X + zm.BoundsMax.X), 0.5f * (zm.BoundsMin.Z + zm.BoundsMax.Z));
                if ((collapseEvA.CollapsedMask & bit) != 0UL)
                {
                    destC += c * m;
                    destM += m;
                }
                else
                {
                    survC += c * m;
                    survM += m;
                }
            }
            if (survM > 0f && destM > 0f)
            {
                Vector2 expectedDir = (destC / destM) - (survC / survM);
                if (expectedDir.LengthSquared() > 1e-4f)
                {
                    float dot = expectedDir.X * collapseEvA.LeanDirX + expectedDir.Y * collapseEvA.LeanDirZ;
                    Assert.True(dot > 0f, $"Expected LeanDir to point toward destroyed base centroid, dot={dot:F4}");
                }
            }
        }

        // Verify MessagePack round-trip preserves trailing Key(8..12) fields
        byte[] packed = MessagePackSerializer.Serialize<ISimEvent>(collapseEvA);
        var unpacked = Assert.IsType<BuildingFractureEvent>(MessagePackSerializer.Deserialize<ISimEvent>(packed));
        Assert.Equal(collapseEvA.LeanDirX, unpacked.LeanDirX);
        Assert.Equal(collapseEvA.LeanDirZ, unpacked.LeanDirZ);
        Assert.Equal(collapseEvA.CollapseStrength, unpacked.CollapseStrength);
        Assert.Equal(collapseEvA.CollapseSeed, unpacked.CollapseSeed);
        Assert.Equal(collapseEvA.CollapseFlags, unpacked.CollapseFlags);

        // Verify tall building total collapse stamps rubble up to 1.85m (> 1.05m old ceiling)
        ushort tallBid = 0;
        for (int bi = 0; bi < catalog.Buildings.Count; bi++)
        {
            var b = catalog.Buildings[bi];
            if (b.BuildingId != targetBid && b.RoofY - b.GroundY >= 18.0f && b.ZoneCount >= 8)
            {
                tallBid = b.BuildingId;
                break;
            }
        }
        Assert.NotEqual(0, tallBid);
        var tallMeta = catalog.Buildings[tallBid];
        Vector3 tallCenter = 0.5f * (tallMeta.BoundsMin + tallMeta.BoundsMax);
        sessionA.TileSync.EnsureBuildingTileResidentForWorldPos(sessionA.World, cityA, tallCenter.X, tallCenter.Z);

        var tallFracs = new List<BuildingFractureEvent>();
        var tallStamps = new List<TerrainStampEvent>();
        for (int step = 0; step < 8; step++)
        {
            tallStamps.Clear();
            cityA.ApplyBlastDamage(
                new Vector3(tallCenter.X, tallMeta.GroundY + 2.0f, tallCenter.Z),
                splashRadius: 18.0f,
                rawDamage: 2500f,
                tallFracs,
                tallStamps,
                outBreaches: null,
                sessionA.State.Terrain);
            foreach (var st in tallStamps)
            {
                sessionA.State.ApplyTerrainStamp(st, recordInLedger: true);
            }
        }

        float rubbleHeight = sessionA.State.Terrain.SampleRubbleHeight(tallCenter.X, tallCenter.Z);
        _output.WriteLine($"Tall building {tallBid} rubble height at center = {rubbleHeight:F3}m");
        Assert.True(rubbleHeight > 1.05f && rubbleHeight <= 1.85f + 0.05f,
            $"Expected tall building collapse rubble height in (1.05, 1.85]m, got {rubbleHeight:F3}m");
    }

    [Fact]
    public void UpperStoryOnlyCollapse_AndNoConstructiveDataBearingIntegrity_WorkAsSpecified()
    {
        using var session = CreateSionSession(seed: 6803);
        var city = session.State.SionCity!;
        var catalog = city.Catalog;

        // 1. Find a tall building with >= 2 upper zones (> GroundY + 5.5m) and hit only the roof/upper story
        ushort upperBid = 0;
        bool foundUpper = false;
        Vector3 upperHit = Vector3.Zero;
        for (int bi = 0; bi < catalog.Buildings.Count; bi++)
        {
            var b = catalog.Buildings[bi];
            if (b.RoofY - b.GroundY < 14.0f) continue;
            var zones = catalog.GetZonesForBuilding(b.BuildingId);
            int upperCount = 0;
            Vector3 sumUpper = Vector3.Zero;
            for (int zi = 0; zi < zones.Length; zi++)
            {
                ref readonly var zm = ref zones[zi];
                if (zm.Kind != CgaZoneKind.Plinth &&
                    zm.Kind != CgaZoneKind.InteriorCore &&
                    zm.BoundsMin.Y > b.GroundY + 5.5f)
                {
                    upperCount++;
                    sumUpper += 0.5f * (zm.BoundsMin + zm.BoundsMax);
                }
            }
            if (upperCount >= 3)
            {
                upperBid = b.BuildingId;
                foundUpper = true;
                upperHit = sumUpper / upperCount;
                upperHit.Y = b.RoofY - 1.0f;
                break;
            }
        }

        Assert.True(foundUpper, "Expected a tall Sion building with >= 3 upper zones.");
        session.TileSync.EnsureBuildingTileResidentForWorldPos(session.World, city, upperHit.X, upperHit.Z);
        var fracs = new List<BuildingFractureEvent>();
        var stamps = new List<TerrainStampEvent>();
        city.ApplyBlastDamage(upperHit, splashRadius: 7.5f, rawDamage: 1400f, fracs, stamps, outBreaches: null, session.State.Terrain);

        bool sawUpperCollapse = fracs.Exists(f => f.BuildingId == upperBid && BitOperations.PopCount(f.NewlyCollapsedMask) >= 2);
        bool sawRubbleStamp = stamps.Exists(s => s.Kind == (byte)TerrainStampKind.Rubble || s.Kind == (byte)TerrainStampKind.RubbleTalus);
        Assert.True(sawUpperCollapse, "Expected >= 2 upper zones to collapse from roof/upper blast.");
        Assert.True(sawRubbleStamp, "Expected upper-story collapse (>= 2 upper zones) to still stamp rubble on footprint.");

        // 2. Verify non-constructive zone bearing integrity scales by ZoneHp / MaxHp instead of unconditionally returning 1f
        ushort nonConstructiveBid = 0;
        byte nonConstructiveZi = 0;
        bool foundNonConstructive = false;
        for (int bi = 0; bi < catalog.Buildings.Count && !foundNonConstructive; bi++)
        {
            ushort bid = (ushort)bi;
            var zones = catalog.GetZonesForBuilding(bid);
            for (byte zi = 0; zi < zones.Length; zi++)
            {
                if (zones[zi].Kind == CgaZoneKind.WallBay &&
                    (!catalog.TryGetConstructiveZoneData(bid, zi, out var zd) || zd.Segments.Length == 0))
                {
                    nonConstructiveBid = bid;
                    nonConstructiveZi = zi;
                    foundNonConstructive = true;
                    break;
                }
            }
        }
        if (foundNonConstructive)
        {
            var zm = catalog.GetZonesForBuilding(nonConstructiveBid)[nonConstructiveZi];
            Vector3 hit = 0.5f * (zm.BoundsMin + zm.BoundsMax);
            city.ApplyBlastDamage(hit, splashRadius: 3.0f, rawDamage: zm.MaxHp * 0.6f, null, null, null, session.State.Terrain);
            float integrity = city.GetZoneWallBayBearingIntegrity(nonConstructiveBid, nonConstructiveZi, session.State.Terrain);
            Assert.True(integrity < 1.0f, $"Expected non-constructive WallBay integrity to scale by ZoneHp/MaxHp after damage, got {integrity:F3}");
        }
    }
}
