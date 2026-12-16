using System;

namespace RustToDust.Core.Navigation
{
    public static class GroundTraversal
    {
        public const float ObstaclePadMeters = 2f;
        public const float StepSampleIntervalMeters = 0.5f;
        public const float StepWindowMeters = 2f;

        public static float ClimbRise2m(MobilityKind mobility) => mobility switch
        {
            MobilityKind.Wheeled => 1.25f,
            MobilityKind.Tracked => 1.40f,
            MobilityKind.Walker => 1.25f,
            MobilityKind.Vtol => float.PositiveInfinity,
            _ => 1.25f
        };

        public static float MaxGrade(MobilityKind mobility) => mobility switch
        {
            MobilityKind.Wheeled => 0.60f,
            MobilityKind.Tracked => 0.68f,
            MobilityKind.Walker => 0.60f,
            MobilityKind.Vtol => float.PositiveInfinity,
            _ => 0.60f
        };

        public static bool IsOpen(MatchState state, float x, float z)
        {
            ArgumentNullException.ThrowIfNull(state);

            if (!float.IsFinite(x) || !float.IsFinite(z))
            {
                return false;
            }

            float bound = state.Terrain.MapHalfExtent - ObstaclePadMeters;
            if (MathF.Abs(x) > bound || MathF.Abs(z) > bound)
            {
                return false;
            }

            if (state.Occupancy is null)
            {
                return state.MapKind == ArenaMapKind.Sion
                    ? !state.IsSolidBuildingAtXz(x, z, ObstaclePadMeters)
                    : !state.IsNearCoverBox(x, z, ObstaclePadMeters);
            }

            return !state.Occupancy.IsBlocked(x, z, ObstaclePadMeters);
        }

        public static bool IsStepPassable(
            MatchState state,
            float x0,
            float z0,
            float x1,
            float z1,
            MobilityKind mobility)
        {
            ArgumentNullException.ThrowIfNull(state);

            if (!IsOpen(state, x0, z0) || !IsOpen(state, x1, z1))
            {
                return false;
            }

            return IsTerrainStepPassable(state.Terrain, x0, z0, x1, z1, mobility);
        }

        internal static bool IsTerrainStepPassable(
            TerrainField terrain,
            float x0,
            float z0,
            float x1,
            float z1,
            MobilityKind mobility)
        {
            float maxRiseLimit = ClimbRise2m(mobility);
            float maxGradeLimit = MaxGrade(mobility);
            if (float.IsInfinity(maxRiseLimit) && float.IsInfinity(maxGradeLimit))
            {
                return true;
            }

            MeasureStep(terrain, x0, z0, x1, z1, out float maxRise2m, out float overallGrade);
            return maxRise2m <= maxRiseLimit && overallGrade <= maxGradeLimit;
        }

        internal static byte EvaluateOpenStepMobilityMask(
            TerrainField terrain,
            float x0,
            float z0,
            float x1,
            float z1)
        {
            MeasureStep(terrain, x0, z0, x1, z1, out float maxRise2m, out float overallGrade);

            byte mask = 0;
            if (maxRise2m <= ClimbRise2m(MobilityKind.Wheeled) && overallGrade <= MaxGrade(MobilityKind.Wheeled))
            {
                mask |= 1 << 0;
            }
            if (maxRise2m <= ClimbRise2m(MobilityKind.Tracked) && overallGrade <= MaxGrade(MobilityKind.Tracked))
            {
                mask |= 1 << 1;
            }
            if (maxRise2m <= ClimbRise2m(MobilityKind.Walker) && overallGrade <= MaxGrade(MobilityKind.Walker))
            {
                mask |= 1 << 2;
            }
            return mask;
        }

        private static void MeasureStep(
            TerrainField terrain,
            float x0,
            float z0,
            float x1,
            float z1,
            out float maxRise2m,
            out float overallGrade)
        {
            if (x0 > x1 || (x0 == x1 && z0 > z1))
            {
                (x0, x1) = (x1, x0);
                (z0, z1) = (z1, z0);
            }

            float dx = x1 - x0;
            float dz = z1 - z0;
            float dist = MathF.Sqrt(dx * dx + dz * dz);
            if (dist <= 1e-4f)
            {
                maxRise2m = 0f;
                overallGrade = 0f;
                return;
            }

            int steps = Math.Max(1, (int)MathF.Ceiling(dist * (1f / StepSampleIntervalMeters)));
            float step = dist / steps;
            int windowSteps = Math.Min(steps, Math.Max(1, (int)MathF.Round(StepWindowMeters / step)));
            int bufSize = windowSteps + 1;
            Span<float> ring = stackalloc float[bufSize];

            float h0 = terrain.SampleHeight(x0, z0);
            float hLast = terrain.SampleHeight(x1, z1);
            ring[0] = h0;

            float invSteps = 1f / steps;
            float maxRise = 0f;
            for (int s = 1; s <= steps; s++)
            {
                float hs;
                if (s == steps)
                {
                    hs = hLast;
                }
                else
                {
                    float t = s * invSteps;
                    hs = terrain.SampleHeight(x0 + dx * t, z0 + dz * t);
                }

                ring[s % bufSize] = hs;
                if (s >= windowSteps)
                {
                    float rise = MathF.Abs(hs - ring[(s - windowSteps) % bufSize]);
                    if (rise > maxRise)
                    {
                        maxRise = rise;
                    }
                }
            }

            maxRise2m = maxRise;
            overallGrade = MathF.Abs(hLast - h0) / dist;
        }
    }
}
