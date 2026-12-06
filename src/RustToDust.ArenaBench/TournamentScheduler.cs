using System;
using System.Collections.Generic;
using RustToDust.Core;

namespace RustToDust.ArenaBench
{
    public enum TournamentMode
    {
        Ffa,
        Trios
    }

    public sealed record MatchFixture(
        int FixtureIndex,
        ArenaMapKind MapKind,
        int Seed,
        byte SquadSize,
        bool WithDrop,
        string[] SlotBotIds,
        string[] SquadBotIds);

    public static class TournamentScheduler
    {
        public static IReadOnlyList<MatchFixture> BuildSchedule(
            IReadOnlyList<SeedSpec> seeds,
            IReadOnlyList<string> botIds,
            TournamentMode mode,
            bool withDrop,
            int mirrors = 4)
        {
            ArgumentNullException.ThrowIfNull(seeds);
            ArgumentNullException.ThrowIfNull(botIds);
            if (botIds.Count == 0)
            {
                throw new ArgumentException("At least one bot id is required.", nameof(botIds));
            }
            if (mirrors < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(mirrors), "Mirrors must be >= 1.");
            }

            return mode switch
            {
                TournamentMode.Ffa => BuildFfaSchedule(seeds, botIds, withDrop, mirrors),
                TournamentMode.Trios => BuildTriosSchedule(seeds, botIds, withDrop, mirrors),
                _ => throw new ArgumentOutOfRangeException(nameof(mode))
            };
        }

        private static List<MatchFixture> BuildFfaSchedule(
            IReadOnlyList<SeedSpec> seeds,
            IReadOnlyList<string> botIds,
            bool withDrop,
            int mirrors)
        {
            const int slotCount = MatchState.ContenderCount;
            int b = botIds.Count;
            var fixtures = new List<MatchFixture>(seeds.Count * mirrors);
            int fixtureIdx = 0;

            if (b <= slotCount)
            {
                int stride = (b > mirrors && b % mirrors == 0) ? b / mirrors : 1;
                for (int sIdx = 0; sIdx < seeds.Count; sIdx++)
                {
                    var seedSpec = seeds[sIdx];
                    for (int m = 0; m < mirrors; m++)
                    {
                        var slots = new string[slotCount];
                        for (int s = 0; s < slotCount; s++)
                        {
                            int botIndex = (sIdx + s + m * stride) % b;
                            slots[s] = botIds[botIndex];
                        }
                        fixtures.Add(new MatchFixture(
                            fixtureIdx++,
                            seedSpec.MapKind,
                            seedSpec.Seed,
                            SquadSize: 1,
                            WithDrop: withDrop,
                            SlotBotIds: slots,
                            SquadBotIds: slots));
                    }
                }
                return fixtures;
            }

            // B > 12: pick balanced 12-bot subset per seed via coprime step, then mirror slots cyclically
            int step = FindCoprimeStep(b, 5);
            int slotStride = Math.Max(1, slotCount / Math.Min(mirrors, slotCount));
            for (int sIdx = 0; sIdx < seeds.Count; sIdx++)
            {
                var seedSpec = seeds[sIdx];
                var subset = new string[slotCount];
                int start = (sIdx * slotCount) % b;
                for (int k = 0; k < slotCount; k++)
                {
                    subset[k] = botIds[(start + k * step) % b];
                }

                for (int m = 0; m < mirrors; m++)
                {
                    var slots = new string[slotCount];
                    int shift = (m * slotStride) % slotCount;
                    for (int s = 0; s < slotCount; s++)
                    {
                        slots[s] = subset[(s + shift) % slotCount];
                    }
                    fixtures.Add(new MatchFixture(
                        fixtureIdx++,
                        seedSpec.MapKind,
                        seedSpec.Seed,
                        SquadSize: 1,
                        WithDrop: withDrop,
                        SlotBotIds: slots,
                        SquadBotIds: slots));
                }
            }

            return fixtures;
        }

        private static List<MatchFixture> BuildTriosSchedule(
            IReadOnlyList<SeedSpec> seeds,
            IReadOnlyList<string> botIds,
            bool withDrop,
            int mirrors)
        {
            const int squadCount = 4;
            int b = botIds.Count;
            var fixtures = new List<MatchFixture>(seeds.Count * mirrors);
            int fixtureIdx = 0;

            if (b == 1)
            {
                for (int sIdx = 0; sIdx < seeds.Count; sIdx++)
                {
                    var seedSpec = seeds[sIdx];
                    fixtures.Add(CreateTriosFixture(
                        fixtureIdx++, seedSpec, withDrop,
                        new[] { botIds[0], botIds[0], botIds[0], botIds[0] }));
                }
                return fixtures;
            }

            if (b == 2)
            {
                int[][] patterns =
                {
                    new[] { 0, 1, 0, 1 },
                    new[] { 1, 0, 1, 0 },
                    new[] { 0, 1, 1, 0 },
                    new[] { 1, 0, 0, 1 }
                };
                int count = Math.Min(mirrors, patterns.Length);
                for (int sIdx = 0; sIdx < seeds.Count; sIdx++)
                {
                    var seedSpec = seeds[sIdx];
                    for (int m = 0; m < count; m++)
                    {
                        int[] pat = patterns[(m + sIdx * 2) % patterns.Length];
                        fixtures.Add(CreateTriosFixture(
                            fixtureIdx++, seedSpec, withDrop,
                            new[] { botIds[pat[0]], botIds[pat[1]], botIds[pat[2]], botIds[pat[3]] }));
                    }
                }
                return fixtures;
            }

            if (b == 3)
            {
                for (int sIdx = 0; sIdx < seeds.Count; sIdx++)
                {
                    var seedSpec = seeds[sIdx];
                    for (int m = 0; m < mirrors; m++)
                    {
                        int off = (sIdx * mirrors + m) % 3;
                        fixtures.Add(CreateTriosFixture(
                            fixtureIdx++, seedSpec, withDrop,
                            new[]
                            {
                                botIds[off],
                                botIds[(off + 1) % 3],
                                botIds[(off + 2) % 3],
                                botIds[off]
                            }));
                    }
                }
                return fixtures;
            }

            if (b == 4)
            {
                int count = Math.Min(mirrors, squadCount);
                for (int sIdx = 0; sIdx < seeds.Count; sIdx++)
                {
                    var seedSpec = seeds[sIdx];
                    for (int m = 0; m < count; m++)
                    {
                        int shift = (sIdx + m) % squadCount;
                        fixtures.Add(CreateTriosFixture(
                            fixtureIdx++, seedSpec, withDrop,
                            new[]
                            {
                                botIds[(0 + shift) % 4],
                                botIds[(1 + shift) % 4],
                                botIds[(2 + shift) % 4],
                                botIds[(3 + shift) % 4]
                            }));
                    }
                }
                return fixtures;
            }

            // B > 4: deterministic balanced greedy quartet assignment across seeds + 4-way cyclic squad mirrors
            int mirrorCount = Math.Min(mirrors, squadCount);
            int[] totalAppearances = new int[b];
            var mapAppearances = new Dictionary<ArenaMapKind, int[]>();
            int[,] pairCoAppearances = new int[b, b];
            Span<int> quartet = stackalloc int[squadCount];

            for (int sIdx = 0; sIdx < seeds.Count; sIdx++)
            {
                var seedSpec = seeds[sIdx];
                if (!mapAppearances.TryGetValue(seedSpec.MapKind, out int[]? mapCounts))
                {
                    mapCounts = new int[b];
                    mapAppearances[seedSpec.MapKind] = mapCounts;
                }

                for (int qSlot = 0; qSlot < squadCount; qSlot++)
                {
                    int bestBot = -1;
                    int bestTotal = int.MaxValue;
                    int bestMap = int.MaxValue;
                    int bestPair = int.MaxValue;
                    ulong bestTie = ulong.MaxValue;

                    for (int cand = 0; cand < b; cand++)
                    {
                        bool alreadyPicked = false;
                        for (int prev = 0; prev < qSlot; prev++)
                        {
                            if (quartet[prev] == cand)
                            {
                                alreadyPicked = true;
                                break;
                            }
                        }
                        if (alreadyPicked)
                        {
                            continue;
                        }

                        int candTotal = totalAppearances[cand];
                        int candMap = mapCounts[cand];
                        int candPair = 0;
                        for (int prev = 0; prev < qSlot; prev++)
                        {
                            candPair += pairCoAppearances[cand, quartet[prev]];
                        }
                        ulong candTie = DeterministicMix(sIdx, (int)seedSpec.MapKind, seedSpec.Seed, cand);

                        if (candTotal < bestTotal ||
                            (candTotal == bestTotal &&
                             (candMap < bestMap ||
                              (candMap == bestMap &&
                               (candPair < bestPair ||
                                (candPair == bestPair &&
                                 (candTie < bestTie || (candTie == bestTie && cand < bestBot))))))))
                        {
                            bestBot = cand;
                            bestTotal = candTotal;
                            bestMap = candMap;
                            bestPair = candPair;
                            bestTie = candTie;
                        }
                    }

                    quartet[qSlot] = bestBot;
                }

                for (int qSlot = 0; qSlot < squadCount; qSlot++)
                {
                    int bi = quartet[qSlot];
                    totalAppearances[bi]++;
                    mapCounts[bi]++;
                    for (int other = qSlot + 1; other < squadCount; other++)
                    {
                        int bj = quartet[other];
                        pairCoAppearances[bi, bj]++;
                        pairCoAppearances[bj, bi]++;
                    }
                }

                for (int m = 0; m < mirrorCount; m++)
                {
                    fixtures.Add(CreateTriosFixture(
                        fixtureIdx++, seedSpec, withDrop,
                        new[]
                        {
                            botIds[quartet[(0 + m) % 4]],
                            botIds[quartet[(1 + m) % 4]],
                            botIds[quartet[(2 + m) % 4]],
                            botIds[quartet[(3 + m) % 4]]
                        }));
                }
            }

            return fixtures;
        }

        private static MatchFixture CreateTriosFixture(
            int fixtureIndex,
            SeedSpec seedSpec,
            bool withDrop,
            string[] squadBotIds)
        {
            var slotBotIds = new string[MatchState.ContenderCount];
            for (int slot = 0; slot < slotBotIds.Length; slot++)
            {
                slotBotIds[slot] = squadBotIds[slot / 3];
            }
            return new MatchFixture(
                fixtureIndex,
                seedSpec.MapKind,
                seedSpec.Seed,
                SquadSize: 3,
                WithDrop: withDrop,
                SlotBotIds: slotBotIds,
                SquadBotIds: squadBotIds);
        }

        private static ulong DeterministicMix(int seedIndex, int mapKind, int seed, int botIndex)
        {
            unchecked
            {
                ulong x = 0x9E3779B97F4A7C15UL;
                x ^= (uint)seedIndex;
                x *= 0xBF58476D1CE4E5B9UL;
                x ^= (uint)mapKind;
                x *= 0x94D049BB133111EBUL;
                x ^= (uint)seed;
                x *= 0xBF58476D1CE4E5B9UL;
                x ^= (uint)botIndex;
                x ^= x >> 30;
                x *= 0xBF58476D1CE4E5B9UL;
                x ^= x >> 27;
                x *= 0x94D049BB133111EBUL;
                x ^= x >> 31;
                return x;
            }
        }

        private static int FindCoprimeStep(int n, int preferred)
        {
            for (int candidate = preferred; candidate < n; candidate++)
            {
                if (Gcd(candidate, n) == 1)
                {
                    return candidate;
                }
            }
            return 1;
        }

        private static int Gcd(int a, int b)
        {
            while (b != 0)
            {
                int t = a % b;
                a = b;
                b = t;
            }
            return a;
        }
    }
}
