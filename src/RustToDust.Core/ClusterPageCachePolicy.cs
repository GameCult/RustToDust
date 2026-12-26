using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;

namespace RustToDust.Core
{
    public readonly record struct ClodPageBounds(Vector3 SphereCenter, float SphereRadius)
    {
        public float DistanceToCamera(Vector3 camPos) =>
            MathF.Max(0f, Vector3.Distance(camPos, SphereCenter) - SphereRadius);
    }

    public struct ClusterCacheSlotState
    {
        public int StreamId;
        public ushort PageId;
        public bool Occupied;
        public bool Pinned;
        public ulong LastUsedFrame;
        public Vector3 PageCenter;
        public float PageRadius;
    }

    /// <summary>
    /// Shared pure-C# distance-priority ordering and slot eviction policy for <see cref="ClusterLodAsset"/>
    /// streaming caches. Prevents low-ID distant horizon tiles from starving foreground geometry.
    /// </summary>
    public static class ClusterPageCachePolicy
    {
        public const float DistanceEvictionHysteresis = 1.15f;

        private readonly struct PageDistKey : IComparable<PageDistKey>
        {
            public readonly float Distance;
            public readonly ushort PageId;

            public PageDistKey(float distance, ushort pageId)
            {
                Distance = distance;
                PageId = pageId;
            }

            public int CompareTo(PageDistKey other)
            {
                int cmp = Distance.CompareTo(other.Distance);
                return cmp != 0 ? cmp : PageId.CompareTo(other.PageId);
            }
        }

        public static void SortPagesByCameraDistance(
            List<ushort> pages,
            ReadOnlySpan<ClodPageBounds> pageBounds,
            Vector3 camPos)
        {
            if (pages is null || pages.Count <= 1 || pageBounds.Length == 0)
            {
                return;
            }

            int count = pages.Count;
            PageDistKey[] keys = ArrayPool<PageDistKey>.Shared.Rent(count);
            try
            {
                for (int i = 0; i < count; i++)
                {
                    ushort pid = pages[i];
                    float dist = pid < pageBounds.Length
                        ? pageBounds[pid].DistanceToCamera(camPos)
                        : float.PositiveInfinity;
                    keys[i] = new PageDistKey(dist, pid);
                }

                Array.Sort(keys, 0, count);

                for (int i = 0; i < count; i++)
                {
                    pages[i] = keys[i].PageId;
                }
            }
            finally
            {
                ArrayPool<PageDistKey>.Shared.Return(keys, clearArray: false);
            }
        }

        public static bool SelectSlotForAllocation(
            ReadOnlySpan<ClusterCacheSlotState> slots,
            ulong frameIndex,
            int evictionGraceFrames,
            bool allowForceEvict,
            bool hasCamera,
            Vector3 camPos,
            float requestedPageDist,
            out int outSlot)
        {
            // 1. Prefer any unoccupied dynamic slot
            for (int s = 0; s < slots.Length; s++)
            {
                if (!slots[s].Occupied)
                {
                    outSlot = s;
                    return true;
                }
            }

            // 2. Otherwise pick the least-recently-used non-pinned slot respecting the grace window
            //    (tie-broken by farthest distance to camera when camera position is known).
            int bestStaleSlot = -1;
            ulong bestStaleFrame = ulong.MaxValue;
            float bestStaleDist = -1f;
            for (int s = 0; s < slots.Length; s++)
            {
                ref readonly ClusterCacheSlotState slot = ref slots[s];
                if (slot.Pinned)
                {
                    continue;
                }

                ulong age = frameIndex >= slot.LastUsedFrame ? (frameIndex - slot.LastUsedFrame) : 0UL;
                if (allowForceEvict)
                {
                    if (slot.LastUsedFrame >= frameIndex)
                    {
                        continue;
                    }
                }
                else if (age < (ulong)evictionGraceFrames)
                {
                    continue;
                }

                float slotDist = hasCamera
                    ? MathF.Max(0f, Vector3.Distance(camPos, slot.PageCenter) - slot.PageRadius)
                    : 0f;

                if (slot.LastUsedFrame < bestStaleFrame ||
                    (slot.LastUsedFrame == bestStaleFrame && slotDist > bestStaleDist))
                {
                    bestStaleFrame = slot.LastUsedFrame;
                    bestStaleDist = slotDist;
                    bestStaleSlot = s;
                }
            }

            if (bestStaleSlot >= 0)
            {
                outSlot = bestStaleSlot;
                return true;
            }

            // 3. Distance-priority eviction: if all non-pinned slots are recently used, allow a strictly
            //    closer requested page (reqDist * 1.15f < victimDist) to evict the farthest dynamic slot.
            if (hasCamera && float.IsFinite(requestedPageDist))
            {
                float threshold = requestedPageDist * DistanceEvictionHysteresis;
                int bestFarSlot = -1;
                float bestFarDist = threshold;
                ulong bestFarFrame = ulong.MaxValue;

                for (int s = 0; s < slots.Length; s++)
                {
                    ref readonly ClusterCacheSlotState slot = ref slots[s];
                    if (slot.Pinned)
                    {
                        continue;
                    }

                    float victimDist = MathF.Max(0f, Vector3.Distance(camPos, slot.PageCenter) - slot.PageRadius);
                    if (victimDist <= threshold)
                    {
                        continue;
                    }

                    if (victimDist > bestFarDist ||
                        (victimDist == bestFarDist && slot.LastUsedFrame < bestFarFrame))
                    {
                        bestFarDist = victimDist;
                        bestFarFrame = slot.LastUsedFrame;
                        bestFarSlot = s;
                    }
                }

                if (bestFarSlot >= 0)
                {
                    outSlot = bestFarSlot;
                    return true;
                }
            }

            outSlot = -1;
            return false;
        }
    }
}
