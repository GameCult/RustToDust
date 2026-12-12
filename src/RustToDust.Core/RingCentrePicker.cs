using System;
using RustToDust.Core.Navigation;

namespace RustToDust.Core
{
    public static class RingCentrePicker
    {
        public const int MaxCandidates = 64;
        public const float CenterRadiusFraction = 0.6f;
        public const float MinPassableFraction = 0.70f;
        public const float SampleStepMeters = 8f;
        public const float EdgeMarginMeters = 40f;
        private const int SeedXorMask = unchecked((int)0x51A7C3E9);

        public static (float X, float Z) Pick(MatchState state, int seed, NavField pristineNav)
        {
            ArgumentNullException.ThrowIfNull(state);
            ArgumentNullException.ThrowIfNull(pristineNav);

            bool isSion = state.MapKind == ArenaMapKind.Sion;
            float r0 = isSion ? MatchState.SionInitialSafeRadius : SpectatorRing.InitialRadius;
            float rf = isSion ? MatchState.SionMinSafeRadius : SpectatorRing.MinRadius;
            float maxCenterDist = CenterRadiusFraction * MathF.Max(0f, r0 - rf);
            float diskLimit = state.Terrain.MapHalfExtent - EdgeMarginMeters;

            var rng = new Random(seed ^ SeedXorMask);
            float bestX = 0f;
            float bestZ = 0f;
            float bestScore = -1f;
            int bestTier = -1;

            for (int i = 0; i < MaxCandidates; i++)
            {
                float angle = (float)(rng.NextDouble() * Math.Tau);
                float radius = maxCenterDist * MathF.Sqrt((float)rng.NextDouble());
                float cx = MathF.Cos(angle) * radius;
                float cz = MathF.Sin(angle) * radius;

                bool insideMap = MathF.Abs(cx) + rf <= diskLimit && MathF.Abs(cz) + rf <= diskLimit;
                bool inGiant =
                    pristineNav.IntersectsGiantComponent(cx, cz, rf, MobilityKind.Wheeled) &&
                    pristineNav.IntersectsGiantComponent(cx, cz, rf, MobilityKind.Tracked);
                float passFraction = SampleFinalDiskPassableFraction(state, cx, cz, rf);

                if (insideMap && inGiant && passFraction >= MinPassableFraction)
                {
                    return (cx, cz);
                }

                int tier = insideMap ? (inGiant ? 2 : 1) : 0;
                if (tier > bestTier || (tier == bestTier && passFraction > bestScore))
                {
                    bestTier = tier;
                    bestScore = passFraction;
                    bestX = cx;
                    bestZ = cz;
                }
            }

            return (bestX, bestZ);
        }

        public static float SampleFinalDiskPassableFraction(MatchState state, float cx, float cz, float rf)
        {
            ArgumentNullException.ThrowIfNull(state);

            int steps = (int)MathF.Floor(rf / SampleStepMeters);
            float rfSq = rf * rf;
            int total = 0;
            int passable = 0;

            for (int ix = -steps; ix <= steps; ix++)
            {
                float dx = ix * SampleStepMeters;
                for (int iz = -steps; iz <= steps; iz++)
                {
                    float dz = iz * SampleStepMeters;
                    if (dx * dx + dz * dz > rfSq)
                    {
                        continue;
                    }
                    total++;
                    if (GroundTraversal.IsPassable(state, cx + dx, cz + dz, MobilityKind.Wheeled))
                    {
                        passable++;
                    }
                }
            }

            return total > 0 ? passable / (float)total : 0f;
        }
    }
}
