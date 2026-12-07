using System;
using System.Numerics;
using RustToDust.Core;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBots.Common
{
    public static class BotTacticalQueries
    {
        public static bool TryComputeOrdnanceDodge(
            in BotObservation obs,
            float threatRadiusM,
            out float dodgeX,
            out float dodgeZ,
            out float nearestThreatDist)
        {
            dodgeX = 0f;
            dodgeZ = 0f;
            nearestThreatDist = float.PositiveInfinity;
            float bestThreatDistSq = threatRadiusM * threatRadiusM;
            bool found = false;

            for (int i = 0; i < obs.VisibleOrdnance.Length; i++)
            {
                ref readonly var ord = ref obs.VisibleOrdnance[i];
                if (!ord.IsHostile && !ord.IsTargetingSelf)
                {
                    continue;
                }
                Vector3 toSelf = obs.Self.Position - ord.Position;
                float d2 = toSelf.X * toSelf.X + toSelf.Z * toSelf.Z;
                if (d2 > bestThreatDistSq || d2 < 1f)
                {
                    continue;
                }

                float vx = ord.Velocity.X;
                float vz = ord.Velocity.Z;
                float vLenSq = vx * vx + vz * vz;
                if (vLenSq < 4f)
                {
                    continue;
                }

                float dist = MathF.Sqrt(d2);
                float vLen = MathF.Sqrt(vLenSq);
                float dot = (toSelf.X * vx + toSelf.Z * vz) / (dist * vLen);
                if (dot < 0.65f)
                {
                    continue;
                }

                float invLen = 1f / vLen;
                float perpX = -vz * invLen;
                float perpZ = vx * invLen;
                float side = (toSelf.X * perpX + toSelf.Z * perpZ) >= 0f ? 1f : -1f;
                dodgeX = perpX * side;
                dodgeZ = perpZ * side;
                bestThreatDistSq = d2;
                nearestThreatDist = dist;
                found = true;
            }

            return found;
        }

        /// <summary>
        /// Exploits enemy facing yaw (obs.VisibleContenders[i].Yaw) to compute a flank/rear hemisphere
        /// approach point at desiredStandOffM that stays clear of static geometry and inside the safe ring.
        /// </summary>
        public static (float X, float Z, float FlankAlignmentCos) ComputeFlankApproachPoint(
            in BotObservation obs,
            in BotVisibleContender foe,
            float desiredStandOffM,
            float sideSign)
        {
            float foeFwdX = MathF.Sin(foe.Yaw);
            float foeFwdZ = MathF.Cos(foe.Yaw);

            // Vector from foe to self normalized
            float toSelfX = obs.Self.Position.X - foe.Position.X;
            float toSelfZ = obs.Self.Position.Z - foe.Position.Z;
            float toSelfLen = MathF.Sqrt(toSelfX * toSelfX + toSelfZ * toSelfZ);
            float flankCos = toSelfLen > 1e-3f
                ? (toSelfX * foeFwdX + toSelfZ * foeFwdZ) / toSelfLen
                : 1f;
            // flankCos == +1 means directly in front of foe; -1 means directly behind foe.

            float rearYaw = MatchRules.NormalizeAngle(foe.Yaw + MathF.PI);
            ReadOnlySpan<float> angleOffsets = stackalloc float[] { 0.48f, -0.48f, 0.95f, -0.95f, 0.0f, 1.45f, -1.45f };
            float pad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 1.5f;
            float safeLimit = MathF.Max(30f, obs.Match.SafeRingRadius - 25f);
            float safeLimitSq = safeLimit * safeLimit;

            for (int i = 0; i < angleOffsets.Length; i++)
            {
                float candYaw = MatchRules.NormalizeAngle(rearYaw + sideSign * angleOffsets[i]);
                float cx = foe.Position.X + MathF.Sin(candYaw) * desiredStandOffM;
                float cz = foe.Position.Z + MathF.Cos(candYaw) * desiredStandOffM;

                float rdx = cx - obs.Match.SafeRingCenterX;
                float rdz = cz - obs.Match.SafeRingCenterZ;
                if (rdx * rdx + rdz * rdz > safeLimitSq)
                {
                    continue;
                }
                if (obs.World.IsPointBlocked(cx, cz, pad))
                {
                    continue;
                }
                if (obs.World.SampleTerrainNormal(cx, cz).Ny < 0.72f)
                {
                    continue;
                }
                return (cx, cz, flankCos);
            }

            float fallbackX = foe.Position.X - foeFwdX * desiredStandOffM;
            float fallbackZ = foe.Position.Z - foeFwdZ * desiredStandOffM;
            return (fallbackX, fallbackZ, flankCos);
        }

        /// <summary>
        /// Samples candidate ring offsets around self via FoW-pure world queries to either break LOS
        /// (cover/vent) or establish firing LOS (hull-down/peek).
        /// </summary>
        public static bool TryFindCoverOrHullDownPoint(
            in BotObservation obs,
            Vector3 threatPos,
            bool wantBreakLos,
            float sampleRadiusM,
            out float outX,
            out float outZ)
        {
            outX = obs.Self.Position.X;
            outZ = obs.Self.Position.Z;

            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float eyeOffset = MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis) -
                              obs.World.SampleTerrainHeight(selfX, selfZ);
            float pad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 1.4f;
            float safeLimit = MathF.Max(30f, obs.Match.SafeRingRadius - 24f);
            float safeLimitSq = safeLimit * safeLimit;

            float awayYaw = MathF.Atan2(selfX - threatPos.X, selfZ - threatPos.Z);
            ReadOnlySpan<float> offsets = stackalloc float[] { 0f, 0.75f, -0.75f, 1.50f, -1.50f, 2.25f, -2.25f };
            float bestScore = float.NegativeInfinity;
            bool found = false;

            for (int i = 0; i < offsets.Length; i++)
            {
                float yaw = MatchRules.NormalizeAngle(awayYaw + offsets[i]);
                float cx = selfX + MathF.Sin(yaw) * sampleRadiusM;
                float cz = selfZ + MathF.Cos(yaw) * sampleRadiusM;

                float rdx = cx - obs.Match.SafeRingCenterX;
                float rdz = cz - obs.Match.SafeRingCenterZ;
                if (rdx * rdx + rdz * rdz > safeLimitSq)
                {
                    continue;
                }
                if (obs.World.IsPointBlocked(cx, cz, pad))
                {
                    continue;
                }
                var (_, ny, _) = obs.World.SampleTerrainNormal(cx, cz);
                if (ny < 0.72f)
                {
                    continue;
                }

                float cy = obs.World.SampleTerrainHeight(cx, cz) + Math.Clamp(eyeOffset, 1.6f, 6.0f);
                bool hasLos = obs.World.HasLineOfSight(cx, cy, cz, threatPos.X, threatPos.Y, threatPos.Z);
                if (wantBreakLos && hasLos)
                {
                    continue;
                }
                if (!wantBreakLos && !hasLos)
                {
                    continue;
                }

                float distThreatSq = (cx - threatPos.X) * (cx - threatPos.X) + (cz - threatPos.Z) * (cz - threatPos.Z);
                float score = wantBreakLos ? distThreatSq * 0.001f + ny : -MathF.Abs(offsets[i]) + ny;
                if (score > bestScore)
                {
                    bestScore = score;
                    outX = cx;
                    outZ = cz;
                    found = true;
                }
            }

            return found;
        }

        /// <summary>
        /// Returns positive meters inside safe ring, negative meters outside safe ring.
        /// </summary>
        public static float ComputeRingSafetyMargin(in BotObservation obs)
        {
            float dx = obs.Self.Position.X - obs.Match.SafeRingCenterX;
            float dz = obs.Self.Position.Z - obs.Match.SafeRingCenterZ;
            float dist = MathF.Sqrt(dx * dx + dz * dz);
            return obs.Match.SafeRingRadius - dist;
        }

        public static bool TryComputeSquadCohesionGoal(
            in BotObservation obs,
            float maxSeparationM,
            out float goalX,
            out float goalZ)
        {
            goalX = 0f;
            goalZ = 0f;
            if (obs.Self.SquadSize <= 1 || obs.Allies.Length == 0)
            {
                return false;
            }

            float bestDistSq = float.PositiveInfinity;
            BotAllyState? anchor = null;
            for (int i = 0; i < obs.Allies.Length; i++)
            {
                ref readonly var ally = ref obs.Allies[i];
                if (ally.Lifecycle != ContenderLifecycle.Active)
                {
                    continue;
                }
                float d2 = Vector3.DistanceSquared(obs.Self.Position, ally.Position);
                if (ally.IsSquadLeader)
                {
                    anchor = ally;
                    bestDistSq = d2;
                    break;
                }
                if (d2 < bestDistSq)
                {
                    bestDistSq = d2;
                    anchor = ally;
                }
            }

            if (anchor.HasValue && bestDistSq > maxSeparationM * maxSeparationM)
            {
                goalX = anchor.Value.Position.X;
                goalZ = anchor.Value.Position.Z;
                return true;
            }
            return false;
        }

        public static BotVisibleSpectator? SelectThreatSpectator(in BotObservation obs, float maxWeaponRange)
        {
            BotVisibleSpectator? best = null;
            float bestScore = float.PositiveInfinity;
            float limit = MathF.Min(maxWeaponRange, 220f);

            for (int i = 0; i < obs.VisibleSpectators.Length; i++)
            {
                ref readonly var s = ref obs.VisibleSpectators[i];
                if (!s.IsTargetingSelf && s.Stance == SpectatorStance.Neutral)
                {
                    continue;
                }
                float dist = Vector3.Distance(obs.Self.Position, s.Position);
                if (dist > limit)
                {
                    continue;
                }
                float score = s.IsTargetingSelf ? dist * 0.65f : dist;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = s;
                }
            }
            return best;
        }
    }
}
