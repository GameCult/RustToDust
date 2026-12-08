using System;
using System.Numerics;
using RustToDust.Core;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBots.Common
{
    public static class BotBallistics
    {
        public static BotMountedSlot? SelectBestWeapon(
            ReadOnlySpan<BotMountedSlot> mounted,
            float targetDist,
            float pitchDeg,
            byte allowedGroupMask = WeaponGroupRules.AllGroupsMask)
        {
            if (allowedGroupMask == 0)
            {
                return null;
            }

            bool checkPitch = float.IsFinite(pitchDeg);
            float bestDps = -1f;
            BotMountedSlot? best = null;

            for (int i = 0; i < mounted.Length; i++)
            {
                ref readonly var m = ref mounted[i];
                if (!m.IsOperational || m.Spec.Kind != HardpointKind.Weapon || m.ThermalLocked || m.CurrentPerformance <= 0.05f)
                {
                    continue;
                }

                if (m.FireGroupMask == 0 || (m.FireGroupMask & allowedGroupMask) == 0)
                {
                    continue;
                }

                if (targetDist > m.Spec.WeaponRange * 1.06f)
                {
                    continue;
                }

                if (checkPitch && (pitchDeg < m.MinPitchDeg || pitchDeg > m.MaxPitchDeg))
                {
                    continue;
                }

                float cd = MathF.Max(0.05f, m.Spec.FireCooldown);
                float dps = (m.Spec.WeaponDamage * MathF.Max(1, m.Spec.BurstCount) / cd) *
                            Math.Clamp(m.CurrentPerformance, 0.1f, 1.5f);
                if (m.Cooldown <= 0.08f)
                {
                    dps *= 1.4f;
                }
                else
                {
                    dps /= 1f + m.Cooldown;
                }

                if (dps > bestDps)
                {
                    bestDps = dps;
                    best = m;
                }
            }

            return best;
        }

        public static Vector3 SolveWeaponIntercept(
            Vector3 shooterEye,
            Vector3 targetAimPos,
            Vector3 targetVel,
            ModuleSpec spec)
        {
            OrdnanceNodeDef root = OrdnanceCatalogMapper.ResolveRoot(spec);

            if (root.Motion == OrdnanceMotion.HitscanBeam)
            {
                return targetAimPos;
            }

            if (root.Motion == OrdnanceMotion.Ballistic)
            {
                float speed = MathF.Max(10f, root.InitialSpeed);
                float g = root.LaunchPitchBiasDeg < 0.5f && root.GravityScale > 0f
                    ? 20f * root.GravityScale
                    : 0f;

                float t = SolveFlightTime(shooterEye, targetAimPos, targetVel, speed, maxTime: 1.8f);
                Vector3 leadTarget = targetAimPos + targetVel * MathF.Min(t, 1.4f);

                for (int iter = 0; iter < 2; iter++)
                {
                    float dx = leadTarget.X - shooterEye.X;
                    float dz = leadTarget.Z - shooterEye.Z;
                    float horizDist = MathF.Sqrt(dx * dx + dz * dz);
                    float aimDy = (leadTarget.Y + 0.5f * g * t * t) - shooterEye.Y;
                    float aimLen = MathF.Sqrt(horizDist * horizDist + aimDy * aimDy);
                    float vHoriz = aimLen > 1e-3f ? speed * (horizDist / aimLen) : speed;
                    t = Math.Clamp(horizDist / MathF.Max(1f, vHoriz), 0f, 1.8f);
                    leadTarget = targetAimPos + targetVel * MathF.Min(t, 1.4f);
                }

                Vector3 intercept = leadTarget;
                intercept.Y += 0.5f * g * t * t;
                return intercept;
            }

            if (root.Motion is OrdnanceMotion.RocketBoosted or OrdnanceMotion.HomingMissile)
            {
                float effSpeed = root.BurnTime > 0f && root.MaxSpeed > root.InitialSpeed
                    ? 0.5f * (root.InitialSpeed + root.MaxSpeed)
                    : MathF.Max(10f, root.MaxSpeed > 0f ? root.MaxSpeed : root.InitialSpeed);

                float t = SolveFlightTime(shooterEye, targetAimPos, targetVel, effSpeed, maxTime: 1.4f);
                float leadScale = t > 0.7f ? 1f / (1f + 0.5f * (t - 0.7f)) : 1f;
                return targetAimPos + targetVel * (t * leadScale);
            }

            return targetAimPos;
        }

        public static Vector3 SolveIntercept(
            Vector3 shooterEye,
            Vector3 targetAimPos,
            Vector3 targetVel,
            float projectileSpeed)
        {
            if (projectileSpeed <= 1f)
            {
                return targetAimPos;
            }

            float t = SolveFlightTime(shooterEye, targetAimPos, targetVel, projectileSpeed, maxTime: 1.4f);
            float leadScale = t > 0.7f ? 1f / (1f + 0.5f * (t - 0.7f)) : 1f;
            return targetAimPos + targetVel * (t * leadScale);
        }

        private static float SolveFlightTime(
            Vector3 shooterEye,
            Vector3 targetAimPos,
            Vector3 targetVel,
            float projectileSpeed,
            float maxTime)
        {
            Vector3 rel = targetAimPos - shooterEye;
            float v2 = Vector3.Dot(targetVel, targetVel);
            float s2 = projectileSpeed * projectileSpeed;
            float a = v2 - s2;
            float b = 2f * Vector3.Dot(rel, targetVel);
            float c = Vector3.Dot(rel, rel);

            float t;
            if (MathF.Abs(a) < 1e-4f)
            {
                t = MathF.Abs(b) > 1e-4f ? -c / b : 0f;
            }
            else
            {
                float disc = b * b - 4f * a * c;
                if (disc < 0f)
                {
                    t = MathF.Sqrt(c) / projectileSpeed;
                }
                else
                {
                    float sqrtD = MathF.Sqrt(disc);
                    float t1 = (-b - sqrtD) / (2f * a);
                    float t2 = (-b + sqrtD) / (2f * a);
                    if (t1 > 0f && t2 > 0f) t = MathF.Min(t1, t2);
                    else if (t1 > 0f) t = t1;
                    else if (t2 > 0f) t = t2;
                    else t = 0f;
                }
            }

            return Math.Clamp(t, 0f, maxTime);
        }

        public static float SelectPrimaryProjectileSpeed(ReadOnlySpan<BotMountedSlot> mounted, float targetDist)
        {
            var best = SelectBestWeapon(mounted, targetDist, float.NaN, WeaponGroupRules.AllGroupsMask);
            return best.HasValue ? best.Value.Spec.ProjectileSpeed : 240f;
        }

        public static float ComputeEffectiveMaxWeaponRange(ReadOnlySpan<BotMountedSlot> mounted)
        {
            float best = 0f;
            for (int i = 0; i < mounted.Length; i++)
            {
                ref readonly var m = ref mounted[i];
                if (m.IsOperational && m.Spec.Kind == HardpointKind.Weapon && !m.ThermalLocked && m.CurrentPerformance > 0.05f && m.Spec.WeaponRange > best)
                {
                    best = m.Spec.WeaponRange;
                }
            }
            return best > 0f ? best : 160f;
        }

        public static bool HasReadyWeaponInPitchArc(
            ReadOnlySpan<BotMountedSlot> mounted,
            float pitchDeg,
            float targetDist) =>
            HasReadyWeaponInPitchArc(mounted, pitchDeg, targetDist, WeaponGroupRules.AllGroupsMask);

        public static bool HasReadyWeaponInPitchArc(
            ReadOnlySpan<BotMountedSlot> mounted,
            float pitchDeg,
            float targetDist,
            byte allowedGroupMask)
        {
            if (allowedGroupMask == 0)
            {
                return false;
            }

            for (int i = 0; i < mounted.Length; i++)
            {
                ref readonly var m = ref mounted[i];
                if (!m.IsOperational || m.Spec.Kind != HardpointKind.Weapon || m.ThermalLocked || m.CurrentPerformance <= 0.05f)
                {
                    continue;
                }

                if (m.FireGroupMask == 0 || (m.FireGroupMask & allowedGroupMask) == 0)
                {
                    continue;
                }

                if (targetDist <= m.Spec.WeaponRange * 1.06f &&
                    pitchDeg >= m.MinPitchDeg &&
                    pitchDeg <= m.MaxPitchDeg)
                {
                    return true;
                }
            }
            return false;
        }

        public static Vector3 ComputeDesiredAimPoint(
            in BotObservation obs,
            Vector3 targetAimPos,
            Vector3 targetVel,
            float targetDist,
            out float pitchDeg,
            out bool hasReadyInArc)
        {
            return ComputeDesiredAimPoint(
                in obs,
                targetAimPos,
                targetVel,
                targetDist,
                WeaponGroupRules.AllGroupsMask,
                out pitchDeg,
                out hasReadyInArc,
                out _);
        }

        public static Vector3 ComputeDesiredAimPoint(
            in BotObservation obs,
            Vector3 targetAimPos,
            Vector3 targetVel,
            float targetDist,
            byte allowedGroupMask,
            out float pitchDeg,
            out bool hasReadyInArc,
            out float selectedWeaponRange)
        {
            Vector3 eyePos = new(
                obs.Self.Position.X,
                MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis),
                obs.Self.Position.Z);

            float rawPitch = MatchRules.ComputeLocalPitchDeg(targetAimPos - eyePos, obs.Self.Rotation);

            BotMountedSlot? best = SelectBestWeapon(obs.Mounted, targetDist, rawPitch, allowedGroupMask)
                ?? SelectBestWeapon(obs.Mounted, targetDist, float.NaN, allowedGroupMask)
                ?? SelectBestWeapon(obs.Mounted, targetDist, float.NaN, WeaponGroupRules.AllGroupsMask);

            Vector3 intercept;
            if (best.HasValue)
            {
                intercept = SolveWeaponIntercept(eyePos, targetAimPos, targetVel, best.Value.Spec);
                selectedWeaponRange = best.Value.Spec.WeaponRange;
            }
            else
            {
                // Target is outside every mounted weapon's range: pick longest-range weapon for lead/hitscan consistency
                BotMountedSlot? longest = null;
                float longestRange = -1f;
                for (int i = 0; i < obs.Mounted.Length; i++)
                {
                    ref readonly var m = ref obs.Mounted[i];
                    if (m.IsOperational && m.Spec.Kind == HardpointKind.Weapon && m.Spec.WeaponRange > longestRange)
                    {
                        longestRange = m.Spec.WeaponRange;
                        longest = m;
                    }
                }
                intercept = longest.HasValue
                    ? SolveWeaponIntercept(eyePos, targetAimPos, targetVel, longest.Value.Spec)
                    : targetAimPos;
                selectedWeaponRange = longestRange > 0f ? longestRange : ComputeEffectiveMaxWeaponRange(obs.Mounted);
            }

            pitchDeg = MatchRules.ComputeLocalPitchDeg(intercept - eyePos, obs.Self.Rotation);
            hasReadyInArc = HasReadyWeaponInPitchArc(obs.Mounted, pitchDeg, targetDist, allowedGroupMask);
            return intercept;
        }
    }
}
