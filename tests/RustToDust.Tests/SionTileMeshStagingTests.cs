using System.Collections.Generic;
using RustToDust.Core;
using Xunit;

namespace RustToDust.Tests;

public sealed class SionTileMeshStagingTests
{
    [Fact]
    public void BuildRcgaTile_SingleAuthority_NeverMasksOccludedOrSkippedKitSegments()
    {
        SionMapData sion = SionMapLoader.Load();
        SionCityCatalog catalog = Assert.IsType<SionCityCatalog>(sion.CityCatalog);

        int occludedWindowedSegsChecked = 0;
        int occludedWindowedTrisPreserved = 0;
        int coveredWindowedTrisMasked = 0;

        for (int tz = 0; tz < SionCityCatalog.TileGrid; tz++)
        {
            for (int tx = 0; tx < SionCityCatalog.TileGrid; tx++)
            {
                if (!catalog.TryGetTileGeometry(tx, tz, out var tile) || tile is null || tile.Buildings.Length == 0)
                {
                    continue;
                }

                var stagedRcga = SionTileMeshStaging.BuildRcgaTile(catalog, tx, tz);
                var covered = SionTileMeshStaging.ComputeKitCoveredSegments(catalog, tile);
                var unpacked = tile.GetOrBuildUnpackedRenderTile();
                var replaced = SionKitCatalog.GetReplacedLandmarkBids();

                for (int bi = 0; bi < tile.Buildings.Length; bi++)
                {
                    ref readonly var bh = ref tile.Buildings[bi];
                    if (replaced.Contains(bh.BuildingId))
                    {
                        continue;
                    }
                    var bm = catalog.Buildings[bh.BuildingId];
                    if (!SionTileMeshStaging.IsBuildingKitEligible(in bm, out _))
                    {
                        continue;
                    }

                    int cursor = unpacked.BldgIdxOffsets[bi];
                    for (int z = 0; z < bh.ZoneCount; z++)
                    {
                        ref readonly var sl = ref tile.Slices[bh.FirstZoneSliceIndex + z];
                        int rTriCount = sl.RenderIndexCount / 3;
                        if (rTriCount > 0 &&
                            catalog.TryGetConstructiveZoneData(bh.BuildingId, z, out var zData) &&
                            zData.Segments.Length > 0 &&
                            zData.RenderTriSegIndex.Length == rTriCount)
                        {
                            var seenOccludedSeg = new HashSet<int>();
                            for (int t = 0; t < rTriCount; t++)
                            {
                                int sIdx = zData.RenderTriSegIndex[t];
                                int triBase = cursor + t * 3;
                                int i0 = stagedRcga.BaseIndices[triBase];
                                int i1 = stagedRcga.BaseIndices[triBase + 1];
                                int i2 = stagedRcga.BaseIndices[triBase + 2];
                                bool isMasked = i0 == 0 && i1 == 0 && i2 == 0;

                                if ((uint)sIdx >= (uint)zData.Segments.Length)
                                {
                                    // Unmapped stub triangle must NEVER be masked.
                                    Assert.False(isMasked,
                                        $"Unmapped triangle t={t} in bldg={bh.BuildingId} z={z} was erroneously masked.");
                                    continue;
                                }

                                ulong key = ((ulong)bh.BuildingId << 24) | ((ulong)(byte)z << 16) | (ushort)sIdx;
                                bool isCoveredByKit = covered.Contains(key);
                                if (isCoveredByKit)
                                {
                                    Assert.True(isMasked,
                                        $"Kit-covered segment ({bh.BuildingId}, z={z}, s={sIdx}) must be masked in RCGA.");
                                    coveredWindowedTrisMasked++;
                                }
                                else
                                {
                                    // Non-emitted segment (occluded, partial-occluded, or sliver) must NEVER be masked!
                                    Assert.False(isMasked,
                                        $"Non-emitted/occluded segment ({bh.BuildingId}, z={z}, s={sIdx}) was masked in RCGA, punching a wall hole.");
                                    if (SionTileMeshStaging.IsKitWindowedSegment(in zData.Segments[sIdx]))
                                    {
                                        if (seenOccludedSeg.Add(sIdx))
                                        {
                                            occludedWindowedSegsChecked++;
                                        }
                                        occludedWindowedTrisPreserved++;
                                    }
                                }
                            }
                        }
                        cursor += sl.RenderIndexCount;
                    }
                }
            }
        }

        Assert.True(coveredWindowedTrisMasked > 0, "Expected >0 kit-covered triangles masked across Sion.");
        Assert.True(occludedWindowedSegsChecked > 0,
            "Expected >0 occluded/partial-occluded windowed segments across Sion to exercise the negative guard.");
        Assert.True(occludedWindowedTrisPreserved > 0,
            "Expected >0 preserved RCGA triangles on occluded/partial-occluded windowed segments.");
    }
}
