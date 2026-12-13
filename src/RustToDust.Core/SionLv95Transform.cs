using System;
using System.Numerics;

namespace RustToDust.Core
{
    /// <summary>
    /// Single owner converting Swiss LV95 (EPSG:2056) coordinates to/from Sion arena XZ,
    /// elevation ASL to/from arena Y, and compass heading + pitch to unit look direction.
    /// </summary>
    public static class SionLv95Transform
    {
        public const double DefaultCenterE = 2594150.0;
        public const double DefaultCenterN = 1120050.0;
        public const double DefaultBaseElevationM = 483.41;

        public static (float ArenaX, float ArenaZ) Lv95ToArena(double lv95E, double lv95N, SionMetadata metadata)
        {
            ArgumentNullException.ThrowIfNull(metadata);
            return Lv95ToArena(lv95E, lv95N, metadata.CenterE, metadata.CenterN);
        }

        public static (float ArenaX, float ArenaZ) Lv95ToArena(
            double lv95E,
            double lv95N,
            double centerE = DefaultCenterE,
            double centerN = DefaultCenterN)
        {
            float x = (float)(lv95E - centerE);
            float z = (float)(-(lv95N - centerN));
            return (x, z);
        }

        public static (double Lv95E, double Lv95N) ArenaToLv95(float arenaX, float arenaZ, SionMetadata metadata)
        {
            ArgumentNullException.ThrowIfNull(metadata);
            return ArenaToLv95(arenaX, arenaZ, metadata.CenterE, metadata.CenterN);
        }

        public static (double Lv95E, double Lv95N) ArenaToLv95(
            float arenaX,
            float arenaZ,
            double centerE = DefaultCenterE,
            double centerN = DefaultCenterN)
        {
            double e = centerE + arenaX;
            double n = centerN - arenaZ;
            return (e, n);
        }

        public static float ElevationAslToArenaY(double elevationAslM, SionMetadata metadata)
        {
            ArgumentNullException.ThrowIfNull(metadata);
            return (float)(elevationAslM - metadata.BaseElevationM);
        }

        public static double ArenaYToElevationAsl(float arenaY, SionMetadata metadata)
        {
            ArgumentNullException.ThrowIfNull(metadata);
            return metadata.BaseElevationM + arenaY;
        }

        /// <summary>
        /// Converts compass heading (yawDeg: 0 = North / -Z, 90 = East / +X) and
        /// pitch (pitchDeg: positive = up / +Y, negative = down / -Y) into a unit look vector.
        /// </summary>
        public static Vector3 CompassHeadingPitchToDirection(float yawDeg, float pitchDeg = 0f)
        {
            float yawRad = yawDeg * (MathF.PI / 180f);
            float pitchRad = Math.Clamp(pitchDeg, -89.5f, 89.5f) * (MathF.PI / 180f);
            float cosPitch = MathF.Cos(pitchRad);
            var dir = new Vector3(
                MathF.Sin(yawRad) * cosPitch,
                MathF.Sin(pitchRad),
                -MathF.Cos(yawRad) * cosPitch);
            return Vector3.Normalize(dir);
        }
    }
}
