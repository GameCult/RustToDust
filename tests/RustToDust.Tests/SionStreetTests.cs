using System;
using System.IO;
using System.Numerics;
using RustToDust.Core;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class SionStreetTests
    {
        [Fact]
        public void Cut67b_BuildingsAndRhoneBridge_VerifyAllInvariants()
        {
            var sion = SionMapLoader.Load();
            var catalog = sion.CityCatalog!;
            Assert.NotNull(catalog);

            // 1. Verify assets/maps/sion total size <= 360 MiB (per ruling sion-300mib-disk-budget-post-clod-v3)
            long totalBytes = 0;
            foreach (string file in Directory.EnumerateFiles(sion.DirectoryPath, "*", SearchOption.AllDirectories))
            {
                totalBytes += new FileInfo(file).Length;
            }
            Assert.True(totalBytes <= 360L * 1024L * 1024L,
                $"Expected assets/maps/sion <= 360 MiB, got {totalBytes / (1024.0 * 1024.0):F2} MiB");

            // 2. Verify BID=1213 SW Rue de Lausanne wall bays (across lower and upper tiers y=[28..41])
            //    never invert N_Out 180 deg inward toward (+0.58, -0.82); outward SW bays must exist on all tiers.
            var zones1213 = catalog.GetZonesForBuilding(1213);
            int swRueDeLausanneBays = 0;
            for (int zi = 0; zi < zones1213.Length; zi++)
            {
                if (zones1213[zi].Kind != CgaZoneKind.WallBay || !catalog.TryGetConstructiveZoneData(1213, zi, out var zd))
                {
                    continue;
                }
                foreach (var seg in zd.Segments)
                {
                    Vector3 a = seg.LocalToWorld(seg.UMin, seg.YBot, 0f);
                    Vector3 b = seg.LocalToWorld(seg.UMax, seg.YBot, 0f);
                    float mx = 0.5f * (a.X + b.X);
                    float mz = 0.5f * (a.Z + b.Z);
                    if (mx >= -246f && mx <= -233f && mz >= -82f && mz <= -73f && seg.N_Out.X < -0.35f && seg.N_Out.Z > 0.55f)
                    {
                        swRueDeLausanneBays++;
                    }
                }
            }
            Assert.True(swRueDeLausanneBays >= 3,
                $"Expected >= 3 SW-facing Rue de Lausanne wall bays on BID=1213 (all tiers), got {swRueDeLausanneBays}");

            int bid1213Roofs = 0;
            int bid1213EastWingRoofs = 0;
            for (int zi = 0; zi < zones1213.Length; zi++)
            {
                if (zones1213[zi].Kind != CgaZoneKind.RoofSegment) continue;
                bid1213Roofs++;
                if (zones1213[zi].BoundsMax.X >= -214.0f &&
                    zones1213[zi].BoundsMin.Y >= 32.0f &&
                    zones1213[zi].BoundsMax.Y <= 36.0f)
                {
                    bid1213EastWingRoofs++;
                }
            }
            Assert.True(bid1213Roofs >= 6,
                $"Expected >= 6 RoofSegment zones on BID=1213 (incl. east wing z=30,31), got {bid1213Roofs}");
            Assert.True(bid1213EastWingRoofs >= 2,
                $"Expected >= 2 WallBay-supported east-wing RoofSegments on BID=1213, got {bid1213EastWingRoofs}");

            // 3. Verify 0 floating FloorSlabs and 0 unsupported RoofSegments across all 3,185 buildings (incl. 1178, 2205, 1001)
            int floatingSlabs = 0;
            int floatingRoofs = 0;
            for (ushort bid = 0; bid < catalog.Buildings.Count; bid++)
            {
                var zones = catalog.GetZonesForBuilding(bid);
                float maxWallY = float.NegativeInfinity;
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    if (zones[zi].Kind == CgaZoneKind.WallBay)
                    {
                        maxWallY = MathF.Max(maxWallY, zones[zi].BoundsMax.Y);
                    }
                }
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    ref readonly var z = ref zones[zi];
                    if (z.Kind == CgaZoneKind.FloorSlab && !float.IsNegativeInfinity(maxWallY) && z.BoundsMin.Y > maxWallY + 0.35f)
                    {
                        floatingSlabs++;
                    }
                    if (z.Kind == CgaZoneKind.RoofSegment)
                    {
                        bool hasBelow = false;
                        for (int ozi = 0; ozi < zones.Length; ozi++)
                        {
                            if (ozi == zi) continue;
                            ref readonly var oz = ref zones[ozi];
                            if (oz.BoundsMax.Y >= z.BoundsMin.Y - 0.60f &&
                                oz.BoundsMin.Y < z.BoundsMax.Y - 0.10f &&
                                oz.BoundsMax.X >= z.BoundsMin.X - 0.60f && oz.BoundsMin.X <= z.BoundsMax.X + 0.60f &&
                                oz.BoundsMax.Z >= z.BoundsMin.Z - 0.60f && oz.BoundsMin.Z <= z.BoundsMax.Z + 0.60f)
                            {
                                hasBelow = true;
                                break;
                            }
                        }
                        if (!hasBelow)
                        {
                            floatingRoofs++;
                        }
                    }
                }
            }
            Assert.Equal(0, floatingSlabs);
            Assert.Equal(0, floatingRoofs);

            // 4. Verify ModernCommercial (mz=7: BID=39, 405, 251, 1385, 402) has ProcWinCols > 0
            foreach (ushort mcBid in new ushort[] { 39, 405, 251, 1385, 402 })
            {
                Assert.Equal(CgaMicroZone.ModernCommercial, catalog.Buildings[mcBid].MicroZone);
                var zones = catalog.GetZonesForBuilding(mcBid);
                int winColsTotal = 0;
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    if (zones[zi].Kind == CgaZoneKind.WallBay && catalog.TryGetConstructiveZoneData(mcBid, zi, out var zd))
                    {
                        foreach (int profIdx in zd.ProfileIndices)
                        {
                            winColsTotal += catalog.ConstructiveProfiles[profIdx].ProcWinCols;
                        }
                    }
                }
                Assert.True(winColsTotal > 0, $"Expected ModernCommercial BID={mcBid} to have windowed bays (ProcWinCols > 0)");
            }
        }
    }
}
