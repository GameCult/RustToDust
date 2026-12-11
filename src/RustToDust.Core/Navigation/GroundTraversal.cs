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

            float bound = state.Terrain.MapHalfExtent - ObstaclePadMeters;
            if (MathF.Abs(x) > bound || MathF.Abs(z) > bound)
            {
                return false;
            }

            if (state.IsSolidBuildingAtXz(x, z, ObstaclePadMeters))
            {
                return false;
            }

            if (state.IsNearCoverBox(x, z, ObstaclePadMeters))
            {
                return false;
            }

            float maxSlope = MaxSlopeFor(mobility);
            if (float.IsInfinity(maxSlope))
            {
                return true;
            }

            const float halfSpan = StencilSpanMeters * 0.5f;
            float hL = state.Terrain.SampleHeight(x - halfSpan, z);
            float hR = state.Terrain.SampleHeight(x + halfSpan, z);
            float hD = state.Terrain.SampleHeight(x, z - halfSpan);
            float hU = state.Terrain.SampleHeight(x, z + halfSpan);

            float riseX = (hR - hL) * (1f / StencilSpanMeters);
            float riseZ = (hU - hD) * (1f / StencilSpanMeters);
            return (riseX * riseX + riseZ * riseZ) <= maxSlope * maxSlope;
        }
    }
}
