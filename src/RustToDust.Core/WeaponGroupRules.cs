using System;
using System.Collections.Generic;

namespace RustToDust.Core
{
    /// <summary>
    /// MechWarrior-style 1..6 weapon group clustering, salvage auto-assignment,
    /// and mask sanitization rules (pure .NET, zero engine dependency).
    /// </summary>
    public static class WeaponGroupRules
    {
        public const int GroupCount = 6;
        public const byte AllGroupsMask = 0x3F;
        public const byte AlphaStrikeBit = 0x40;
        public const byte DefaultGroupMask = 0x01;

        public static byte SanitizeGroupMask(byte mask) => (byte)(mask & AllGroupsMask);

        public static byte SanitizeCommandMask(byte mask) => (byte)(mask & (AllGroupsMask | AlphaStrikeBit));

        public static byte GroupBit(int groupIndex) =>
            (uint)groupIndex < GroupCount ? (byte)(1 << groupIndex) : (byte)0;

        public static void AssignInitialGroups(ChassisGrid grid) => GenerateWeaponGroups(grid);

        /// <summary>
        /// Aetheria-style weapon group generation: clusters mounted weapons by
        /// (Spec.Id / Procedural.Archetype), sorts clusters ascending by average WeaponRange,
        /// and assigns sequential groups G1..G6.
        /// </summary>
        public static void GenerateWeaponGroups(ChassisGrid grid)
        {
            if (grid is null)
            {
                throw new ArgumentNullException(nameof(grid));
            }

            var clusters = new List<WeaponCluster>();
            for (int i = 0; i < grid.Mounted.Count; i++)
            {
                var mod = grid.Mounted[i];
                if (mod.Spec.Kind != HardpointKind.Weapon)
                {
                    continue;
                }

                string key = BuildClusterKey(mod.Spec);
                WeaponCluster? cluster = null;
                for (int c = 0; c < clusters.Count; c++)
                {
                    if (string.Equals(clusters[c].Key, key, StringComparison.Ordinal))
                    {
                        cluster = clusters[c];
                        break;
                    }
                }

                if (cluster is null)
                {
                    cluster = new WeaponCluster(key);
                    clusters.Add(cluster);
                }

                cluster.Weapons.Add(mod);
                cluster.TotalRange += mod.Spec.WeaponRange;
            }

            if (clusters.Count == 0)
            {
                return;
            }

            clusters.Sort(static (a, b) =>
            {
                int rangeCmp = a.AverageRange.CompareTo(b.AverageRange);
                return rangeCmp != 0 ? rangeCmp : string.CompareOrdinal(a.Key, b.Key);
            });

            for (int c = 0; c < clusters.Count; c++)
            {
                byte mask = (byte)(1 << Math.Min(c, GroupCount - 1));
                var weapons = clusters[c].Weapons;
                for (int w = 0; w < weapons.Count; w++)
                {
                    weapons[w].FireGroupMask = mask;
                }
            }
        }

        /// <summary>
        /// Option A non-destructive mid-match salvage assignment:
        /// preserves all manual edits on existing weapons; inherits the group mask of an
        /// already-mounted matching weapon type or same range band, otherwise assigns to the
        /// first unused group in G1..G6 (fallback G1).
        /// </summary>
        public static void AssignNewlyBoltedWeapon(ChassisGrid grid, MountedModule newlyMounted)
        {
            if (grid is null)
            {
                throw new ArgumentNullException(nameof(grid));
            }
            if (newlyMounted is null || newlyMounted.Spec.Kind != HardpointKind.Weapon)
            {
                return;
            }

            // 1. Exact type match (same Spec.Id or same Procedural Archetype)
            for (int i = 0; i < grid.Mounted.Count; i++)
            {
                var other = grid.Mounted[i];
                if (ReferenceEquals(other, newlyMounted) || other.Spec.Kind != HardpointKind.Weapon)
                {
                    continue;
                }

                byte otherMask = SanitizeGroupMask(other.FireGroupMask);
                if (otherMask == 0)
                {
                    continue;
                }

                if (IsSameWeaponType(other.Spec, newlyMounted.Spec))
                {
                    newlyMounted.FireGroupMask = otherMask;
                    return;
                }
            }

            // 2. Same range band & wide-arc parity match (within 20m range delta)
            const float rangeBandToleranceM = 20f;
            float bestRangeDelta = float.PositiveInfinity;
            byte matchedBandMask = 0;

            for (int i = 0; i < grid.Mounted.Count; i++)
            {
                var other = grid.Mounted[i];
                if (ReferenceEquals(other, newlyMounted) || other.Spec.Kind != HardpointKind.Weapon)
                {
                    continue;
                }

                byte otherMask = SanitizeGroupMask(other.FireGroupMask);
                if (otherMask == 0 || other.Spec.IsWideArc != newlyMounted.Spec.IsWideArc)
                {
                    continue;
                }

                float delta = MathF.Abs(other.Spec.WeaponRange - newlyMounted.Spec.WeaponRange);
                if (delta <= rangeBandToleranceM && delta < bestRangeDelta)
                {
                    bestRangeDelta = delta;
                    matchedBandMask = otherMask;
                }
            }

            if (matchedBandMask != 0)
            {
                newlyMounted.FireGroupMask = matchedBandMask;
                return;
            }

            // 3. First unused group in G1..G6
            byte usedMask = 0;
            for (int i = 0; i < grid.Mounted.Count; i++)
            {
                var other = grid.Mounted[i];
                if (ReferenceEquals(other, newlyMounted) || other.Spec.Kind != HardpointKind.Weapon)
                {
                    continue;
                }
                usedMask |= SanitizeGroupMask(other.FireGroupMask);
            }

            for (int g = 0; g < GroupCount; g++)
            {
                byte bit = (byte)(1 << g);
                if ((usedMask & bit) == 0)
                {
                    newlyMounted.FireGroupMask = bit;
                    return;
                }
            }

            newlyMounted.FireGroupMask = DefaultGroupMask;
        }

        private static bool IsSameWeaponType(ModuleSpec a, ModuleSpec b)
        {
            if (a.Procedural is { } pa && b.Procedural is { } pb)
            {
                return pa.Archetype == pb.Archetype;
            }
            if (a.Procedural is null && b.Procedural is null)
            {
                return string.Equals(a.Id, b.Id, StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }

        private static string BuildClusterKey(ModuleSpec spec)
        {
            if (spec.Procedural is { } proc)
            {
                return $"proc:{(int)proc.Archetype}";
            }
            return spec.Id.ToLowerInvariant();
        }

        private sealed class WeaponCluster
        {
            public WeaponCluster(string key) => Key = key;
            public string Key { get; }
            public List<MountedModule> Weapons { get; } = new();
            public float TotalRange { get; set; }
            public float AverageRange => Weapons.Count > 0 ? TotalRange / Weapons.Count : 0f;
        }
    }
}
