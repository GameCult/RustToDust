using System;

namespace RustToDust.Core
{
    /// <summary>
    /// Single-authority policy for physical Low-Gear Mechanical Scramble (Cut 23).
    /// Shared identically across server ArenaSession, LocalArenaSession, RemoteArenaSession prediction,
    /// HUD, audio, rig animator, and bots.
    /// </summary>
    public static class ContenderScramble
    {
        public const float CommandVerticalThreshold = 0.10f;
        public const float CommandThrottleThreshold = 0.05f;
        public const float CommandSteerThreshold = 0.10f;

        // Walkers (Biped & Quad)
        public const float WalkerMaxSlopeNormalY = 0.422618f;      // cos(65 deg)
        public const float WalkerHardWallNormalY = 0.342020f;      // cos(70 deg)
        public const float WalkerBaseSpeedMps = 1.85f;
        public const float WalkerMinSpeedMps = 1.40f;
        public const float WalkerMaxSpeedMps = 2.20f;
        public const float WalkerHoistBaseSpeedMps = 1.75f;
        public const float WalkerHoistMinSpeedMps = 1.30f;
        public const float WalkerHoistMaxSpeedMps = 2.10f;
        public const float WalkerHoistPostStepCapVy = 2.35f;
        public const float WalkerHoistTimeoutSec = 3.50f;
        public const float WalkerHoistCooldownSec = 0.30f;
        public const float WalkerMinLedgeReachM = 1.50f;
        public const float WalkerMaxLedgeReachM = 2.75f;
        public const float WalkerLedgeReachHalfHeightRatio = 0.52f;
        public const float WalkerHeatMultiplier = 2.8f;

        // Wheeled & Tracked
        public const float NormalGroundDriveCliffGuardNy = 0.78f;   // ~38.7 deg
        public const float TrackedNormalDriveCliffGuardNy = 0.72f;  // ~43.9 deg
        public const float GroundDriveMaxSlopeNormalY = 0.529919f;  // cos(58 deg)
        public const float TrackedBaseSpeedMps = 1.75f;
        public const float WheeledBaseSpeedMps = 1.50f;
        public const float GroundDriveHeatMultiplier = 3.2f;

        // Normal cruising uses a bounded heat scale so standard driving/hovering stays in the optimal plateau
        // (below ENG HOT and red chassis glow), while combat thermal budget & scramble overload (2.8x/3.2x) stay crisp.
        public const float NormalCruiseEngineHeatScale = 0.75f;

        // HUD Option A stall prompt thresholds (UI-only hint, never drives physics)
        public const float StallPromptDelaySec = 1.20f;
        public const float StallSpeedThresholdMps = 0.55f;
        public const float StallThrottleThreshold = 0.70f;

        public static bool IsScrambleCommanded(ChassisSpec spec, float verticalThrottle, float throttle, float steer) =>
            !spec.IsVtol &&
            verticalThrottle > CommandVerticalThreshold &&
            (MathF.Abs(throttle) > CommandThrottleThreshold || MathF.Abs(steer) > CommandSteerThreshold);

        public static float ComputeWalkerMaxLedgeReach(ChassisSpec spec) =>
            Math.Clamp(WalkerLedgeReachHalfHeightRatio * spec.HalfHeight, WalkerMinLedgeReachM, WalkerMaxLedgeReachM);

        public static float ComputeWalkerScrambleSpeed(float avgIntegrity, float engineThermalPerf)
        {
            float integScale = 0.65f + 0.35f * Math.Clamp(avgIntegrity, 0.25f, 1f);
            float engScale = 0.60f + 0.40f * Math.Clamp(engineThermalPerf, 0f, 1f);
            return Math.Clamp(WalkerBaseSpeedMps * integScale * engScale, WalkerMinSpeedMps, WalkerMaxSpeedMps);
        }

        public static float ComputeWalkerHoistSpeed(float avgIntegrity, float engineThermalPerf)
        {
            float integScale = 0.65f + 0.35f * Math.Clamp(avgIntegrity, 0.25f, 1f);
            float engScale = 0.60f + 0.40f * Math.Clamp(engineThermalPerf, 0f, 1f);
            return Math.Clamp(WalkerHoistBaseSpeedMps * integScale * engScale, WalkerHoistMinSpeedMps, WalkerHoistMaxSpeedMps);
        }

        public static float ComputeGroundDriveScrambleSpeed(ChassisSpec spec, float drivetrainIntegrity, float engineThermalPerf)
        {
            bool isTracked = spec.Mobility == MobilityKind.Tracked;
            float baseSpd = isTracked ? TrackedBaseSpeedMps : WheeledBaseSpeedMps;
            float engScale = 0.55f + 0.45f * Math.Clamp(engineThermalPerf, 0f, 1f);
            float drvScale = Math.Clamp(drivetrainIntegrity, 0.50f, 1f);
            float maxSpd = isTracked ? 1.85f : 1.65f;
            return Math.Clamp(baseSpd * engScale * drvScale, 1.0f, maxSpd);
        }

        public static float ComputeGroundDriveLipReach(ChassisSpec spec) =>
            spec.Mobility == MobilityKind.Tracked
                ? Math.Clamp(1.30f * spec.HalfHeight, 1.10f, 1.35f)
                : Math.Clamp(0.65f * spec.HalfHeight, 0.45f, 0.75f);

        public static float ComputeNormalDriveLipReach(ChassisSpec spec)
        {
            float scrambleReach = ComputeGroundDriveLipReach(spec);
            return spec.Mobility == MobilityKind.Tracked
                ? MathF.Min(scrambleReach, Math.Clamp(1.15f * spec.HalfHeight, 0.95f, 1.15f))
                : MathF.Min(0.58f, scrambleReach * 0.55f);
        }

        public static float ComputeGroundDriveGripScale(MobilityKind mobility, int groundedCorners, bool bellyContact) =>
            mobility == MobilityKind.Tracked
                ? (groundedCorners >= 2 ? 1.0f : (groundedCorners > 0 || bellyContact ? 0.90f : 0f))
                : (groundedCorners > 0 ? (0.4f + 0.6f * (groundedCorners / 4f)) : (bellyContact ? 0.55f : 0f));

        public static float ComputeTrackedUphillTorqueCompensation(
            float massKg,
            float gravity,
            float uphillSin,
            float throttleCmd,
            float forwardAlongDrive,
            float maxSpeed)
        {
            float absThrottle = MathF.Abs(throttleCmd);
            if (absThrottle <= CommandThrottleThreshold || uphillSin <= 0.02f || massKg <= 0f || gravity <= 0f)
            {
                return 0f;
            }
            float fadeSpeed = MathF.Max(2.5f, maxSpeed * 0.55f);
            float speedFade = Math.Clamp(1f - MathF.Max(0f, forwardAlongDrive) / fadeSpeed, 0f, 1f);
            float slopeBias = Math.Clamp((uphillSin - 0.02f) / 0.12f, 0f, 1f);
            return massKg * gravity * uphillSin * 0.72f * slopeBias * speedFade * absThrottle;
        }

        public static bool IsClimbDriveActive(
            ChassisSpec spec,
            bool scrambleActive,
            float throttleCmd,
            bool blockedBySteepCliff = false) =>
            scrambleActive &&
            !blockedBySteepCliff &&
            (spec.IsWalker || MathF.Abs(throttleCmd) > CommandThrottleThreshold);

        public static float ComputeEngineHeatMultiplier(
            ChassisSpec spec,
            bool scrambleActive,
            float throttleCmd,
            bool blockedBySteepCliff = false) =>
            IsClimbDriveActive(spec, scrambleActive, throttleCmd, blockedBySteepCliff)
                ? (spec.IsWalker ? WalkerHeatMultiplier : GroundDriveHeatMultiplier)
                : MathF.Abs(throttleCmd);
    }
}
