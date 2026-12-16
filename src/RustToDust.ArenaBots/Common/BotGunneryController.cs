using System;
using System.Numerics;
using RustToDust.Core;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBots.Common
{
    /// <summary>
    /// Shared allocation-free, deterministic MW-style vehicle gunnery controller used by all
    /// contender bot brains. Wraps <see cref="PhysicalAimTracker"/>, <see cref="AimTrackerHelper"/>,
    /// and <see cref="BotBallistics"/> so bots track lagged target estimates, slew turrets at
    /// physical mass/health-scaled deg/s, gate firing on turret cone alignment, and emit
    /// vehicle-motion/range/acquisition-settle dispersion via <see cref="DynamicSpreadRad"/>.
    /// </summary>
    public sealed class BotGunneryController
    {
        public const float MaxBotEngageRangeM = 340f;
        public const int SpectatorTrackerIdOffset = 100000;

        private PhysicalAimTracker _tracker;
        private string? _lastChassisId;
        private bool _initialized;
        private float _aimSpreadBiasRad;
        private float _dynamicSpreadMult = 1f;
        private float _reactionDelaySec;

        public float DynamicSpreadRad => _tracker.DynamicSpreadRad;
        public float TargetAcquireAgeSec => _tracker.TargetAcquireAgeSec;
        public float AimYawWorld => _tracker.AimYawWorld;

        public void ConfigureTuning(ContenderTuning? tuning)
        {
            if (tuning is { } t)
            {
                _aimSpreadBiasRad = t.AimSpreadBiasRad;
                _dynamicSpreadMult = t.DynamicSpreadMult > 0f ? t.DynamicSpreadMult : 1f;
                _reactionDelaySec = MathF.Max(0f, t.ReactionDelaySec);
            }
            else
            {
                _aimSpreadBiasRad = 0f;
                _dynamicSpreadMult = 1f;
                _reactionDelaySec = 0f;
            }
        }

        public void Reset(float yaw = 0f)
        {
            _tracker.Reset(yaw);
            _lastChassisId = null;
            _initialized = false;
        }

        public void SyncTick(in BotObservation obs, bool poseJump)
        {
            bool chassisChanged = !string.Equals(_lastChassisId, obs.Self.Chassis.Id, StringComparison.Ordinal);
            if (!_initialized || obs.Self.InDropPod || poseJump || chassisChanged)
            {
                _tracker.Reset(obs.Self.Yaw);
                _initialized = true;
                _lastChassisId = obs.Self.Chassis.Id;
            }
        }

        public static float ComputeTurnRate(ChassisSpec spec, float legIntegrity, ReadOnlySpan<BotMountedSlot> mounted)
        {
            float bonus = 0f;
            float enginePerfSum = 0f;
            int engineCount = 0;
            for (int i = 0; i < mounted.Length; i++)
            {
                ref readonly var m = ref mounted[i];
                if (m.Spec.Kind == HardpointKind.Engine)
                {
                    bonus += m.Spec.TurnBonus * m.CurrentPerformance;
                    enginePerfSum += m.CurrentPerformance;
                    engineCount++;
                }
            }
            float baseFactor = engineCount > 0 ? Math.Clamp(enginePerfSum / engineCount, 0.35f, 1f) : 0.5f;
            return (spec.BaseTurnRate * baseFactor + bonus) * (0.5f + 0.5f * legIntegrity);
        }

        public void StepIdle(
            in BotObservation obs,
            float lookAimX,
            float lookAimZ,
            float steer,
            out float aimX,
            out float aimY,
            out float aimZ)
        {
            AimTrackerHelper.UpdateVisualEstimate(ref _tracker, targetId: -1, targetPos: null, obs.Match.Dt);

            Vector3 eyePos = new(
                obs.Self.Position.X,
                MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis),
                obs.Self.Position.Z);

            float dx = lookAimX - eyePos.X;
            float dz = lookAimZ - eyePos.Z;
            float desiredYaw = (dx * dx + dz * dz) > 1e-3f ? MathF.Atan2(dx, dz) : obs.Self.Yaw;

            AimTrackerHelper.StepTurretIdle(
                ref _tracker,
                obs.Self.Chassis,
                obs.Self.CoreHp,
                obs.Self.MaxCoreHp,
                eyePos,
                desiredYaw,
                obs.Match.Dt,
                out _,
                out _,
                out _);

            // Preserve the brain's immediate look-ahead / navigation heading for BotDecision.AimWorldX/Z
            // while keeping the internal turret tracker smoothly aligned for the next target acquisition.
            aimX = lookAimX;
            aimY = eyePos.Y;
            aimZ = lookAimZ;
        }

        public bool StepTargetAim(
            in BotObservation obs,
            int targetTrackerId,
            Vector3 rawTargetAimPos,
            Vector3 rawTargetVel,
            float targetDist,
            byte allowedGroupMask,
            float steer,
            out float aimX,
            out float aimY,
            out float aimZ,
            out bool hasReadyInArc,
            out float selectedWeaponRange,
            out float desiredPitchDeg)
        {
            AimTrackerHelper.UpdateVisualEstimate(ref _tracker, targetTrackerId, rawTargetAimPos, obs.Match.Dt);

            Vector3 estPos = new(_tracker.EstPosX, _tracker.EstPosY, _tracker.EstPosZ);
            Vector3 estVel = new(_tracker.EstVelX, _tracker.EstVelY, _tracker.EstVelZ);

            Vector3 desiredAim = BotBallistics.ComputeDesiredAimPoint(
                in obs,
                estPos,
                estVel,
                targetDist,
                allowedGroupMask,
                out desiredPitchDeg,
                out hasReadyInArc,
                out selectedWeaponRange);

            float maxEngageRange = MathF.Min(selectedWeaponRange * 1.04f, MaxBotEngageRangeM);
            float turnRate = ComputeTurnRate(obs.Self.Chassis, obs.Self.LegIntegrity, obs.Mounted);
            float shooterYawRate;
            if (obs.Self.Chassis.Mobility == MobilityKind.Wheeled)
            {
                float sinY = MathF.Sin(obs.Self.Yaw);
                float cosY = MathF.Cos(obs.Self.Yaw);
                float signedForwardSpeed = obs.Self.Velocity.X * sinY + obs.Self.Velocity.Z * cosY;
                shooterYawRate = MatchRules.ComputeWheeledTargetYawRate(
                    obs.Self.Chassis,
                    signedForwardSpeed,
                    steer,
                    turnRate,
                    gripScale: 1f);
            }
            else if (obs.Self.Chassis.IsVtol)
            {
                shooterYawRate = MatchRules.ComputeVtolTargetYawRate(
                    obs.Self.Chassis,
                    obs.Self.Yaw,
                    desiredAim.X,
                    desiredAim.Z,
                    obs.Self.Position.X,
                    obs.Self.Position.Z,
                    turnRate);
            }
            else if (obs.Self.Chassis.IsWalker)
            {
                shooterYawRate = MatchRules.ComputeWalkerTargetYawRate(
                    obs.Self.Chassis,
                    obs.Self.Speed,
                    steer,
                    turnRate,
                    gripScale: 1f,
                    isScrambling: obs.Self.IsScrambling);
            }
            else
            {
                shooterYawRate = -Math.Clamp(steer, -1f, 1f) * turnRate;
            }
            Vector3 eyePos = new(
                obs.Self.Position.X,
                MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis),
                obs.Self.Position.Z);

            AimTrackerHelper.StepTurretAndGunnerySpread(
                ref _tracker,
                obs.Self.Chassis,
                obs.Self.CoreHp,
                obs.Self.MaxCoreHp,
                eyePos,
                obs.Self.Speed,
                shooterYawRate,
                desiredAimPos: desiredAim,
                actualTargetPos: rawTargetAimPos,
                targetVel: rawTargetVel,
                dt: obs.Match.Dt,
                maxFireRange: maxEngageRange,
                out aimX,
                out aimY,
                out aimZ,
                out bool turretCleared,
                maxFireConeRad: AimTrackerHelper.MaxGunneryFireConeRad,
                applyAcquireSettle: true);

            if (_dynamicSpreadMult != 1f || _aimSpreadBiasRad != 0f)
            {
                _tracker.DynamicSpreadRad = Math.Clamp(
                    _tracker.DynamicSpreadRad * _dynamicSpreadMult + _aimSpreadBiasRad,
                    0.002f,
                    0.24f);
            }

            if (_reactionDelaySec > 0f && _tracker.TargetAcquireAgeSec < _reactionDelaySec)
            {
                turretCleared = false;
            }

            return turretCleared;
        }
    }
}
