using System;
using System.Numerics;
using RustToDust.Core;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBots.Common
{
    public static class BotBallistics
    {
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

            t = Math.Clamp(t, 0f, 1.8f);
            return targetAimPos + targetVel * t;
        }

        public static float SelectPrimaryProjectileSpeed(ReadOnlySpan<BotMountedSlot> mounted, float targetDist)
        {
            float bestDps = -1f;
            float bestSpeed = 240f;
            for (int i = 0; i < mounted.Length; i++)
            {
                ref readonly var m = ref mounted[i];
                if (!m.IsOperational || m.Spec.Kind != HardpointKind.Weapon)
                {
                    continue;
                }
                if (targetDist > m.Spec.WeaponRange * 1.15f)
                {
                    continue;
                }
                float cd = MathF.Max(0.05f, m.Spec.FireCooldown);
                float dps = m.Spec.WeaponDamage * MathF.Max(1, m.Spec.BurstCount) / cd;
                if (m.Cooldown <= 0.1f)
                {
                    dps *= 1.4f;
                }
                if (dps > bestDps)
                {
                    bestDps = dps;
                    bestSpeed = m.Spec.ProjectileSpeed;
                }
            }
            return bestSpeed;
        }

        public static float ComputeEffectiveMaxWeaponRange(ReadOnlySpan<BotMountedSlot> mounted)
        {
            float best = 160f;
            for (int i = 0; i < mounted.Length; i++)
            {
                ref readonly var m = ref mounted[i];
                if (m.IsOperational && m.Spec.Kind == HardpointKind.Weapon && m.Spec.WeaponRange > best)
                {
                    best = m.Spec.WeaponRange;
                }
            }
            return best;
        }

        public static bool HasReadyWeaponInPitchArc(
            ReadOnlySpan<BotMountedSlot> mounted,
            float pitchDeg,
            float targetDist)
        {
            for (int i = 0; i < mounted.Length; i++)
            {
                ref readonly var m = ref mounted[i];
                if (!m.IsOperational || m.Spec.Kind != HardpointKind.Weapon)
                {
                    continue;
                }
                if (targetDist <= m.Spec.WeaponRange * 1.08f &&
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
            Vector3 eyePos = new(
                obs.Self.Position.X,
                MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis),
                obs.Self.Position.Z);
            float projSpeed = SelectPrimaryProjectileSpeed(obs.Mounted, targetDist);
            Vector3 intercept = SolveIntercept(eyePos, targetAimPos, targetVel, projSpeed);
            pitchDeg = MatchRules.ComputeLocalPitchDeg(intercept - eyePos, obs.Self.Rotation);
            hasReadyInArc = HasReadyWeaponInPitchArc(obs.Mounted, pitchDeg, targetDist);
            return intercept;
        }
    }
}
