using System;
using RustToDust.ArenaBots.Brains;
using RustToDust.ArenaBots.Brains.Spectators;
using RustToDust.Core;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBots.Contracts
{
    public enum BotDifficultyTier
    {
        Recruit = 0,
        Standard = 1,
        Mixed = 2,
        Apex = 3
    }

    public static class LiveBotRoster
    {
        public const int RosterSlotCapacity = 12;

        public static bool TryParseTier(string? value, out BotDifficultyTier tier)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                tier = BotDifficultyTier.Mixed;
                return false;
            }

            switch (value.Trim().ToLowerInvariant())
            {
                case "recruit":
                    tier = BotDifficultyTier.Recruit;
                    return true;
                case "standard":
                    tier = BotDifficultyTier.Standard;
                    return true;
                case "mixed":
                    tier = BotDifficultyTier.Mixed;
                    return true;
                case "apex":
                    tier = BotDifficultyTier.Apex;
                    return true;
                default:
                    tier = BotDifficultyTier.Mixed;
                    return false;
            }
        }

        public static IBotBrain CreateBrainForSlot(
            int matchSeed,
            int slotId,
            int squadSize,
            BotDifficultyTier tier = BotDifficultyTier.Mixed,
            string? contenderCallsign = null)
        {
            int slot = ((slotId % RosterSlotCapacity) + RosterSlotCapacity) % RosterSlotCapacity;
            int sqSize = Math.Clamp(squadSize, 1, 4);

            ContenderProfile profile = !string.IsNullOrWhiteSpace(contenderCallsign) &&
                                       ContenderRoster.TryGetByCallsign(contenderCallsign, out var byCallsign)
                ? byCallsign
                : ContenderRoster.GetSlotAssignment(matchSeed, slot, sqSize);

            switch (tier)
            {
                case BotDifficultyTier.Recruit:
                {
                    ulong h = SplitMix64((uint)matchSeed, (uint)slot, 0x11u);
                    return (h & 1UL) == 0UL ? new BaselineBotBrain() : new SimpleTunedBotBrain();
                }

                case BotDifficultyTier.Standard:
                {
                    int[] roleOrder = BuildMixedRoleTable(matchSeed, sqSize, simpleCount: 4, salt: 0x22u);
                    int role = roleOrder[slot];
                    if (role < 0)
                    {
                        return new SimpleTunedBotBrain(profile.Tuning);
                    }
                    var starter = StarterPresets.All[role % StarterPresets.All.Count];
                    return BrainArchitectureRegistry.CreateConfiguredBrain(starter.BotId, starter.Config, profile.Tuning);
                }

                case BotDifficultyTier.Mixed:
                {
                    // 75% (9/12) PromotedPresets across all 9 Architecture x Strategy slots + 25% (3/12) SimpleTunedBotBrain
                    int[] roleOrder = BuildMixedRoleTable(matchSeed, sqSize, simpleCount: 3, salt: 0x33u);
                    int role = roleOrder[slot];
                    if (role < 0)
                    {
                        return new SimpleTunedBotBrain(profile.Tuning);
                    }
                    var promoted = PromotedPresets.All[role % PromotedPresets.All.Count];
                    return BrainArchitectureRegistry.CreateConfiguredBrain(promoted.ChampionBotId, promoted.Config, profile.Tuning);
                }

                case BotDifficultyTier.Apex:
                {
                    int count = PromotedPresets.All.Count;
                    Span<int> perm = stackalloc int[count];
                    BuildPermutation(perm, matchSeed, 0x44u);
                    var promoted = PromotedPresets.All[perm[slot % count]];
                    return BrainArchitectureRegistry.CreateConfiguredBrain(promoted.ChampionBotId, promoted.Config, profile.Tuning);
                }

                default:
                    throw new ArgumentOutOfRangeException(nameof(tier), tier, "Unsupported BotDifficultyTier.");
            }
        }

        public static IBotBrain CreateBrainForProfile(ContenderProfile profile, bool useSimpleTuned = false)
        {
            ArgumentNullException.ThrowIfNull(profile);
            if (useSimpleTuned)
            {
                return new SimpleTunedBotBrain(profile.Tuning);
            }

            PromotedPresetSpec promoted = PromotedPresets.TryGetBySlotKey(profile.SlotKey, out var found)
                ? found
                : PromotedPresets.All[0];
            return BrainArchitectureRegistry.CreateConfiguredBrain(promoted.ChampionBotId, promoted.Config, profile.Tuning);
        }

        public static IBotBrain CreateBrainForSpectator(int seed, SpectatorTier tier, int spectatorId)
        {
            int specSeed = unchecked((int)SplitMix64((uint)seed, (uint)spectatorId, 0x5EC7u));
            return new SpectatorBrain(tier, specSeed);
        }

        private static int[] BuildMixedRoleTable(int matchSeed, int squadSize, int simpleCount, uint salt)
        {
            var table = new int[RosterSlotCapacity];
            ContenderRoster.ComputeMatchSlotPlan(matchSeed, squadSize, simpleCount, salt, table);
            return table;
        }

        private static void BuildPermutation(Span<int> perm, int matchSeed, uint salt)
        {
            for (int i = 0; i < perm.Length; i++)
            {
                perm[i] = i;
            }
            for (int i = perm.Length - 1; i > 0; i--)
            {
                int j = (int)(SplitMix64((uint)matchSeed, (uint)i, salt) % (uint)(i + 1));
                (perm[i], perm[j]) = (perm[j], perm[i]);
            }
        }

        private static ulong SplitMix64(uint a, uint b, uint c)
        {
            unchecked
            {
                ulong x = 0x9E3779B97F4A7C15UL ^ a;
                x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
                x ^= b;
                x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
                x ^= c;
                x = (x ^ (x >> 31)) * 0xBF58476D1CE4E5B9UL;
                return x ^ (x >> 30);
            }
        }
    }
}
