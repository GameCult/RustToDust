using System;
using System.Collections.Generic;
using System.Numerics;
using RustToDust.Core;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests;

[Collection("SionShockSolver")]
public sealed class Cut68bAftershockAssembliesTests
{
    private readonly ITestOutputHelper _output;

    public Cut68bAftershockAssembliesTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void StageBuildingZoneKitInstances_MatchesBuildKitTile_AcrossAllFiveKits()
    {
        var sion = SionMapLoader.Load();
        var catalog = sion.CityCatalog!;
        var coveredKits = new HashSet<SionKitId>();
        int verifiedBuildings = 0;

        // Verify per-tile sum of StageBuildingZoneKitInstances across all buildings in 8 diverse tiles equals BuildKitTile 1:1
        var testedTiles = new HashSet<(int Tx, int Tz)>();
        for (int bi = 0; bi < catalog.Buildings.Count && (coveredKits.Count < 5 || testedTiles.Count < 8); bi++)
        {
            var bm = catalog.Buildings[bi];
            if (!SionTileMeshStaging.IsBuildingKitEligible(in bm, out var kitId))
            {
                continue;
            }
            if (coveredKits.Contains(kitId) && testedTiles.Count >= 8)
            {
                continue;
            }
            var key = ((int)bm.Tx, (int)bm.Tz);
            if (!testedTiles.Add(key))
            {
                continue;
            }
            coveredKits.Add(kitId);

            var fullTile = SionTileMeshStaging.BuildKitTile(catalog, bm.Tx, bm.Tz, destruction: null, terrain: null);
            Assert.NotNull(fullTile.BuildingCollapsedMasks);

            var aggSlots = new List<StagedKitInstance>[SionKitCatalog.TotalSlotCount];
            for (int s = 0; s < aggSlots.Length; s++) aggSlots[s] = new List<StagedKitInstance>();
            var aggOpt = new Dictionary<string, List<StagedKitInstance>>(StringComparer.Ordinal);

            Assert.True(catalog.TryGetTileGeometry(bm.Tx, bm.Tz, out var tile) && tile is not null);
            for (int tbi = 0; tbi < tile!.Buildings.Length; tbi++)
            {
                ushort bid = tile.Buildings[tbi].BuildingId;
                int zCnt = tile.Buildings[tbi].ZoneCount;
                ulong allMask = zCnt >= 64 ? ulong.MaxValue : (zCnt <= 0 ? 0UL : ((1UL << zCnt) - 1UL));
                SionTileMeshStaging.StageBuildingZoneKitInstances(
                    catalog,
                    bid,
                    allMask,
                    terrain: null,
                    (int slotIdx, in StagedKitInstance inst) => aggSlots[slotIdx].Add(inst),
                    (string optKey, in StagedKitInstance inst) =>
                    {
                        if (!aggOpt.TryGetValue(optKey, out var list))
                        {
                            list = new List<StagedKitInstance>();
                            aggOpt[optKey] = list;
                        }
                        list.Add(inst);
                    });
                verifiedBuildings++;
            }

            for (int s = 0; s < SionKitCatalog.TotalSlotCount; s++)
            {
                Assert.Equal(fullTile.SlotInstances[s].Length, aggSlots[s].Count);
                for (int k = 0; k < fullTile.SlotInstances[s].Length; k++)
                {
                    Assert.Equal(fullTile.SlotInstances[s][k], aggSlots[s][k]);
                }
            }

            int fullOptCount = fullTile.OptionalSlotInstances?.Count ?? 0;
            Assert.Equal(fullOptCount, aggOpt.Count);
            if (fullTile.OptionalSlotInstances is not null)
            {
                foreach (var kv in fullTile.OptionalSlotInstances)
                {
                    Assert.True(aggOpt.TryGetValue(kv.Key, out var list));
                    Assert.Equal(kv.Value.Length, list!.Count);
                    for (int k = 0; k < kv.Value.Length; k++)
                    {
                        Assert.Equal(kv.Value[k], list[k]);
                    }
                }
            }
        }

        Assert.Equal(5, coveredKits.Count);
        _output.WriteLine($"Verified 1:1 kit staging parity across {testedTiles.Count} tiles ({verifiedBuildings} buildings, {coveredKits.Count} kits).");
    }

    [Fact]
    public void ClusterCollapsedZones_Deterministic_DisjointUnion_AndSplitsGiantCollapses()
    {
        var sion = SionMapLoader.Load();
        var catalog = sion.CityCatalog!;

        ushort? tallBid = null;
        ulong allZones = 0UL;
        for (int bi = 0; bi < catalog.Buildings.Count; bi++)
        {
            var b = catalog.Buildings[bi];
            if (b.RoofY - b.GroundY >= 12.0f && b.ZoneCount >= 8 && b.ZoneCount <= 60 &&
                SionTileMeshStaging.IsBuildingKitEligible(in b, out _))
            {
                tallBid = b.BuildingId;
                allZones = (1UL << b.ZoneCount) - 1UL;
                break;
            }
        }
        Assert.NotNull(tallBid);
        ushort targetBid = tallBid!.Value;

        Span<CollapsedZoneCluster> clustersA = stackalloc CollapsedZoneCluster[4];
        Span<CollapsedZoneCluster> clustersB = stackalloc CollapsedZoneCluster[4];

        var lean = Vector3.Normalize(new Vector3(0.8f, 0f, 0.6f));
        int countA = SionTileMeshStaging.ClusterCollapsedZones(catalog, targetBid, allZones, lean, 0x1234ABCDu, clustersA);
        int countB = SionTileMeshStaging.ClusterCollapsedZones(catalog, targetBid, allZones, lean, 0x1234ABCDu, clustersB);

        Assert.InRange(countA, 2, 4);
        Assert.Equal(countA, countB);

        ulong union = 0UL;
        for (int i = 0; i < countA; i++)
        {
            Assert.Equal(clustersA[i], clustersB[i]);
            Assert.NotEqual(0UL, clustersA[i].ZoneMask);
            Assert.Equal(0UL, union & clustersA[i].ZoneMask);
            union |= clustersA[i].ZoneMask;
        }
        Assert.Equal(allZones, union);
        _output.WriteLine($"Giant collapse on building {targetBid} ({BitOperations.PopCount(allZones)} zones) split into {countA} assemblies.");
    }
}
