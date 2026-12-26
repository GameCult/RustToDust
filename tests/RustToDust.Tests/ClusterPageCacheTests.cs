using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using RustToDust.Core;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class ClusterPageCacheTests
    {
        private static string FindRepoRoot()
        {
            string? dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                if (Directory.Exists(Path.Combine(dir, "assets", "maps", "sion")))
                {
                    return dir;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }
            throw new DirectoryNotFoundException("Could not locate repository root containing assets/maps/sion.");
        }

        [Fact]
        public void SortPagesByCameraDistance_PrioritizesForegroundHighPageIdsBeforeFarLowPageIds()
        {
            // Simulate low-ID far tiles (page 0 at 1500m, page 1 at 900m) vs high-ID foreground buildings (page 200 at 140m, page 250 at 60m)
            var pageBounds = new ClodPageBounds[300];
            pageBounds[0] = new ClodPageBounds(new Vector3(1500f, 0f, 0f), 20f);
            pageBounds[1] = new ClodPageBounds(new Vector3(900f, 0f, 0f), 15f);
            pageBounds[10] = new ClodPageBounds(new Vector3(400f, 0f, 0f), 10f);
            pageBounds[200] = new ClodPageBounds(new Vector3(150f, 0f, 0f), 10f); // dist = 140m
            pageBounds[250] = new ClodPageBounds(new Vector3(70f, 0f, 0f), 10f);  // dist = 60m

            var missingPages = new List<ushort> { 0, 1, 10, 200, 250 };
            Vector3 camPos = Vector3.Zero;

            ClusterPageCachePolicy.SortPagesByCameraDistance(missingPages, pageBounds, camPos);

            Assert.Equal(new ushort[] { 250, 200, 10, 1, 0 }, missingPages.ToArray());
        }

        [Fact]
        public void SelectSlotForAllocation_EvictsFarthestRecentDynamicSlotForStrictlyCloserPage_NeverPinnedOrForeground()
        {
            var slots = new ClusterCacheSlotState[4];
            // Slot 0: pinned root far away (must NEVER be evicted)
            slots[0] = new ClusterCacheSlotState
            {
                StreamId = 1,
                PageId = 0,
                Occupied = true,
                Pinned = true,
                LastUsedFrame = 10,
                PageCenter = new Vector3(5000f, 0f, 0f),
                PageRadius = 10f
            };
            // Slot 1: recent foreground page at 140m
            slots[1] = new ClusterCacheSlotState
            {
                StreamId = 1,
                PageId = 10,
                Occupied = true,
                Pinned = false,
                LastUsedFrame = 10,
                PageCenter = new Vector3(150f, 0f, 0f),
                PageRadius = 10f
            };
            // Slot 2: recent midground page at 780m
            slots[2] = new ClusterCacheSlotState
            {
                StreamId = 1,
                PageId = 20,
                Occupied = true,
                Pinned = false,
                LastUsedFrame = 10,
                PageCenter = new Vector3(800f, 0f, 0f),
                PageRadius = 20f
            };
            // Slot 3: recent far horizon page at 1480m (farthest dynamic victim)
            slots[3] = new ClusterCacheSlotState
            {
                StreamId = 1,
                PageId = 30,
                Occupied = true,
                Pinned = false,
                LastUsedFrame = 10,
                PageCenter = new Vector3(1500f, 0f, 0f),
                PageRadius = 20f
            };

            Vector3 camPos = Vector3.Zero;
            ulong frameIndex = 11; // age = 1 < EvictionGraceFrames (4)

            // 1. A 150m foreground request must evict slot 3 (1480m farthest dynamic slot), NOT pinned slot 0
            bool okNear = ClusterPageCachePolicy.SelectSlotForAllocation(
                slots,
                frameIndex,
                evictionGraceFrames: 4,
                allowForceEvict: false,
                hasCamera: true,
                camPos,
                requestedPageDist: 150f,
                out int selectedNearSlot);

            Assert.True(okNear);
            Assert.Equal(3, selectedNearSlot);

            // 2. A 1400m far tile must NOT evict a 140m or 1480m slot (1400 * 1.15 = 1610 > 1480)
            bool okFar = ClusterPageCachePolicy.SelectSlotForAllocation(
                slots,
                frameIndex,
                evictionGraceFrames: 4,
                allowForceEvict: false,
                hasCamera: true,
                camPos,
                requestedPageDist: 1400f,
                out int selectedFarSlot);

            Assert.False(okFar);
            Assert.Equal(-1, selectedFarSlot);

            // 3. Hysteresis guard: a 1350m page must NOT evict a 1480m slot (1350 * 1.15 = 1552.5 > 1480)
            bool okHysteresis = ClusterPageCachePolicy.SelectSlotForAllocation(
                slots,
                frameIndex,
                evictionGraceFrames: 4,
                allowForceEvict: false,
                hasCamera: true,
                camPos,
                requestedPageDist: 1350f,
                out _);

            Assert.False(okHysteresis);
        }

        [Fact]
        public void CityRcgaClod_PageBoundsPrecomputedAndMissingPagesSortNearestFirstFromMenuCamera()
        {
            string clodPath = Path.Combine(FindRepoRoot(), "assets", "maps", "sion", "city_rcga.clod");
            var asset = ClusterLodAsset.Open(clodPath);
            Assert.True(asset.PageCount > asset.PinnedPageCount);

            // Approximate Main Menu orbit camera over Sion (radius 460m, angle 0.65 rad)
            Vector3 menuCamPos = new(
                MathF.Cos(0.65f) * 460f,
                700f,
                MathF.Sin(0.65f) * 460f);

            var missing = new List<ushort>();
            for (int p = asset.PinnedPageCount; p < asset.PageCount; p++)
            {
                ref readonly ClodPageBounds b = ref asset.GetPageBounds(p);
                Assert.True(float.IsFinite(b.SphereRadius) && b.SphereRadius >= 0f);
                missing.Add((ushort)p);
            }

            ClusterPageCachePolicy.SortPagesByCameraDistance(missing, asset.PageBounds, menuCamPos);

            float prevDist = 0f;
            for (int i = 0; i < missing.Count; i++)
            {
                float d = asset.GetPageDistanceToCamera(missing[i], menuCamPos);
                Assert.True(d >= prevDist, $"Expected non-decreasing distance order at index {i}: {d} < {prevDist}");
                prevDist = d;
            }
        }
    }
}
