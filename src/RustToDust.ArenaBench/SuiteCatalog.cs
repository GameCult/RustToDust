using System;
using System.Collections.Generic;
using RustToDust.Core;

namespace RustToDust.ArenaBench
{
    public enum BenchmarkSuite
    {
        Quick,
        Dev,
        Eval
    }

    public enum MapSelection
    {
        Both,
        Desert,
        Sion
    }

    public readonly record struct SeedSpec(ArenaMapKind MapKind, int Seed);

    public static class SuiteCatalog
    {
        public static readonly int[] QuickDesertSeeds = { 1001, 1007 };
        public static readonly int[] QuickSionSeeds = { 2001, 2007 };

        public static readonly int[] DevDesertSeeds =
        {
            1103, 1109, 1117, 1123, 1129, 1151, 1153, 1163, 1171, 1193
        };

        public static readonly int[] DevSionSeeds =
        {
            2103, 2111, 2113, 2129, 2131, 2141, 2153, 2161, 2179, 2193
        };

        public static readonly int[] EvalDesertSeeds =
        {
            5101, 5107, 5113, 5119, 5147, 5153, 5167, 5171,
            5189, 5197, 5209, 5227, 5233, 5261, 5279, 5297
        };

        public static readonly int[] EvalSionSeeds =
        {
            6101, 6107, 6113, 6131, 6143, 6151, 6163, 6173,
            6197, 6199, 6203, 6217, 6247, 6257, 6271, 6297
        };

        public static IReadOnlyList<SeedSpec> GetSeeds(BenchmarkSuite suite, MapSelection mapSelection)
        {
            var desert = suite switch
            {
                BenchmarkSuite.Quick => QuickDesertSeeds,
                BenchmarkSuite.Dev => DevDesertSeeds,
                BenchmarkSuite.Eval => EvalDesertSeeds,
                _ => throw new ArgumentOutOfRangeException(nameof(suite))
            };

            var sion = suite switch
            {
                BenchmarkSuite.Quick => QuickSionSeeds,
                BenchmarkSuite.Dev => DevSionSeeds,
                BenchmarkSuite.Eval => EvalSionSeeds,
                _ => throw new ArgumentOutOfRangeException(nameof(suite))
            };

            var list = new List<SeedSpec>(
                (mapSelection is MapSelection.Both or MapSelection.Desert ? desert.Length : 0) +
                (mapSelection is MapSelection.Both or MapSelection.Sion ? sion.Length : 0));

            if (mapSelection is MapSelection.Both or MapSelection.Desert)
            {
                for (int i = 0; i < desert.Length; i++)
                {
                    list.Add(new SeedSpec(ArenaMapKind.Desert, desert[i]));
                }
            }

            if (mapSelection is MapSelection.Both or MapSelection.Sion)
            {
                for (int i = 0; i < sion.Length; i++)
                {
                    list.Add(new SeedSpec(ArenaMapKind.Sion, sion[i]));
                }
            }

            return list;
        }
    }
}
