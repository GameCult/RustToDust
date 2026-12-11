using System;

namespace RustToDust.Core.Navigation
{
    public static class GroundTraversal
    {
        public const float ObstaclePadMeters = 2f;
        public const float StencilSpanMeters = 8f;

        public static float MaxSlopeFor(MobilityKind mobility) => mobility switch
        {
            MobilityKind.Wheeled => 0.75f,
            MobilityKind.Tracked => 0.9f,
            MobilityKind.Walker => 1.1f,
            MobilityKind.Vtol => float.PositiveInfinity,
            _ => 0.75f
        };

        public static bool IsPassable(MatchState state, float x, float z, MobilityKind mobility)
        {
            ArgumentNullException.ThrowIfNull(state);

            if (!TrySampleTraversableSlope(state, x, z, out float slope))
            {
                return false;
            }

            float maxSlope = MaxSlopeFor(mobility);
            return float.IsInfinity(maxSlope) || slope <= maxSlope;
        }

        internal static bool TrySampleTraversableSlope(MatchState state, float x, float z, out float slope)
        {
            float bound = state.Terrain.MapHalfExtent - ObstaclePadMeters;
            if (MathF.Abs(x) > bound || MathF.Abs(z) > bound)
            {
                slope = float.PositiveInfinity;
                return false;
            }

            if (state.IsSolidBuildingAtXz(x, z, ObstaclePadMeters))
            {
                slope = float.PositiveInfinity;
                return false;
            }

            if (state.IsNearCoverBox(x, z, ObstaclePadMeters))
            {
                slope = float.PositiveInfinity;
                return false;
            }

            const float halfSpan = StencilSpanMeters * 0.5f;
            float hL = state.Terrain.SampleHeight(x - halfSpan, z);
            float hR = state.Terrain.SampleHeight(x + halfSpan, z);
            float hD = state.Terrain.SampleHeight(x, z - halfSpan);
            float hU = state.Terrain.SampleHeight(x, z + halfSpan);

            float riseX = (hR - hL) * (1f / StencilSpanMeters);
            float riseZ = (hU - hD) * (1f / StencilSpanMeters);
            slope = MathF.Sqrt(riseX * riseX + riseZ * riseZ);
            return true;
        }
    }
}
