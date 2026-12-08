using System;
using System.Numerics;
using RustToDust.Core;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBots.Common
{
    public readonly record struct OrdnanceThreatAssessment(
        bool HasThreat,
        float EscapeX,
        float EscapeZ,
        float NearestDist,
        float Urgency,
        OrdnanceMotion ThreatMotion);

    public readonly record struct TacticalTargetResult(
        bool HasTarget,
        BotVisibleContender Target,
        float Distance,
        float FlankCos,
        bool HasLineOfSight,
        bool IsAllyFocused);

    public static class BotTacticalQueries
    {
        private static readonly float[] CoverSampleRadii = { 11f, 21f, 33f };
        private static readonly float[] CoverAzimuthOffsets = { 0f, 1.5707964f, -1.5707964f, 0.7853982f, -0.7853982f, 2.3561945f, -2.3561945f, MathF.PI };
        private static readonly float[] PeekAzimuthOffsets = { 1.5707964f, -1.5707964f, 0.7853982f, -0.7853982f, 0f, 2.3561945f, -2.3561945f, MathF.PI };

        public static OrdnanceThreatAssessment AssessOrdnanceThreat(in BotObservation obs, float threatRadiusM)
        {
            if (obs.VisibleOrdnance.Length == 0)
            {
                return default;
            }

            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float chassisRadius = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength);
            float pad = chassisRadius + 1.4f;
            float safeLimit = MathF.Max(28f, obs.Match.SafeRingRadius - 18f);
            float safeLimitSq = safeLimit * safeLimit;

            bool found = false;
            float bestUrgency = 0f;
            float bestEscapeX = 0f;
            float bestEscapeZ = 0f;
            float bestDist = float.PositiveInfinity;
            OrdnanceMotion bestMotion = OrdnanceMotion.Ballistic;

            Span<float> candX = stackalloc float[6];
            Span<float> candZ = stackalloc float[6];

            for (int i = 0; i < obs.VisibleOrdnance.Length; i++)
            {
                ref readonly var ord = ref obs.VisibleOrdnance[i];
                if (!ord.IsHostile && !ord.IsTargetingSelf)
                {
                    continue;
                }

                float toSelfX = selfX - ord.Position.X;
                float toSelfZ = selfZ - ord.Position.Z;
                float distXZSq = toSelfX * toSelfX + toSelfZ * toSelfZ;
                float distXZ = MathF.Sqrt(distXZSq);

                float awayX = distXZ > 1e-3f ? toSelfX / distXZ : MathF.Cos(obs.Self.Yaw + MathF.PI * 0.5f);
                float awayZ = distXZ > 1e-3f ? toSelfZ / distXZ : -MathF.Sin(obs.Self.Yaw + MathF.PI * 0.5f);

                float urgency = 0f;
                int candCount = 0;
                float v3Sq = ord.Velocity.LengthSquared();

                if (ord.Motion == OrdnanceMotion.StationaryMine ||
                    ord.VisualShape is OrdnanceVisualShape.Mine or OrdnanceVisualShape.Pool ||
                    (v3Sq < 4f && ord.ThreatRadius > 0f))
                {
                    float triggerR = MathF.Max(ord.ThreatRadius, 2.5f) + chassisRadius + 6.5f;
                    if (distXZ > triggerR || distXZ > threatRadiusM)
                    {
                        continue;
                    }

                    urgency = Math.Clamp(1.0f + 0.4f * (1f - distXZ / MathF.Max(1f, triggerR)), 1.0f, 1.4f);
                    candX[candCount] = awayX;
                    candZ[candCount++] = awayZ;
                    AddRotatedCandidate(awayX, awayZ, 0.70f, candX, candZ, ref candCount);
                    AddRotatedCandidate(awayX, awayZ, -0.70f, candX, candZ, ref candCount);
                    AddRotatedCandidate(awayX, awayZ, 1.35f, candX, candZ, ref candCount);
                    AddRotatedCandidate(awayX, awayZ, -1.35f, candX, candZ, ref candCount);
                }
                else if (ord.Motion == OrdnanceMotion.LoiterOrbit)
                {
                    float triggerR = MathF.Min(42f, MathF.Max(threatRadiusM * 0.85f, 30f));
                    if (distXZ > triggerR)
                    {
                        continue;
                    }

                    urgency = Math.Clamp(0.8f + 0.3f * (1f - distXZ / MathF.Max(1f, triggerR)), 0.8f, 1.1f);
                    float perpX = -awayZ;
                    float perpZ = awayX;
                    AddNormalizedCandidate(perpX + awayX, perpZ + awayZ, candX, candZ, ref candCount);
                    AddNormalizedCandidate(-perpX + awayX, -perpZ + awayZ, candX, candZ, ref candCount);
                    candX[candCount] = awayX;
                    candZ[candCount++] = awayZ;
                }
                else
                {
                    if (v3Sq < 4f || distXZ > threatRadiusM * 1.45f)
                    {
                        continue;
                    }

                    Vector3 toSelf3D = obs.Self.Position - ord.Position;
                    float tCpa = Vector3.Dot(toSelf3D, ord.Velocity) / v3Sq;
                    if (tCpa < 0f || tCpa > 1.65f)
                    {
                        continue;
                    }

                    Vector3 cpaDelta = toSelf3D - ord.Velocity * tCpa;
                    float cpaDist = cpaDelta.Length();
                    float missThreshold = MathF.Max(ord.ThreatRadius, 1.5f) + chassisRadius + 3.2f;
                    if (cpaDist > missThreshold)
                    {
                        continue;
                    }

                    float tFactor = Math.Clamp(1f - tCpa / 1.65f, 0.1f, 1f);
                    float cpaFactor = Math.Clamp(1f - cpaDist / MathF.Max(1f, missThreshold), 0.15f, 1f);
                    urgency = Math.Clamp(
                        0.55f + 0.65f * tFactor * (0.5f + 0.5f * cpaFactor) + (ord.IsTargetingSelf ? 0.15f : 0f),
                        0.55f,
                        1.35f);

                    float vxzSq = ord.Velocity.X * ord.Velocity.X + ord.Velocity.Z * ord.Velocity.Z;
                    if (vxzSq > 1e-3f)
                    {
                        float invLen = 1f / MathF.Sqrt(vxzSq);
                        float perpX = -ord.Velocity.Z * invLen;
                        float perpZ = ord.Velocity.X * invLen;
                        float side = (toSelfX * perpX + toSelfZ * perpZ) >= 0f ? 1f : -1f;
                        float latX = perpX * side;
                        float latZ = perpZ * side;

                        candX[candCount] = latX;
                        candZ[candCount++] = latZ;
                        candX[candCount] = -latX;
                        candZ[candCount++] = -latZ;
                        AddNormalizedCandidate(latX + awayX, latZ + awayZ, candX, candZ, ref candCount);
                        AddNormalizedCandidate(-latX + awayX, -latZ + awayZ, candX, candZ, ref candCount);
                        candX[candCount] = awayX;
                        candZ[candCount++] = awayZ;
                    }
                    else
                    {
                        candX[candCount] = awayX;
                        candZ[candCount++] = awayZ;
                        AddRotatedCandidate(awayX, awayZ, 1.57f, candX, candZ, ref candCount);
                        AddRotatedCandidate(awayX, awayZ, -1.57f, candX, candZ, ref candCount);
                    }
                }

                if (urgency <= bestUrgency)
                {
                    continue;
                }

                if (SelectBestSafeEscapeBearing(
                    in obs,
                    selfX,
                    selfZ,
                    pad,
                    safeLimitSq,
                    candX[..candCount],
                    candZ[..candCount],
                    out float chosenX,
                    out float chosenZ))
                {
                    found = true;
                    bestUrgency = urgency;
                    bestEscapeX = chosenX;
                    bestEscapeZ = chosenZ;
                    bestDist = distXZ;
                    bestMotion = ord.Motion;
                }
            }

            return new OrdnanceThreatAssessment(
                HasThreat: found,
                EscapeX: bestEscapeX,
                EscapeZ: bestEscapeZ,
                NearestDist: bestDist,
                Urgency: bestUrgency,
                ThreatMotion: bestMotion);
        }

        private static bool SelectBestSafeEscapeBearing(
            in BotObservation obs,
            float selfX,
            float selfZ,
            float pad,
            float safeLimitSq,
            ReadOnlySpan<float> candX,
            ReadOnlySpan<float> candZ,
            out float bestX,
            out float bestZ)
        {
            bestX = 0f;
            bestZ = 0f;
            Vector3 eyePos = new(selfX, MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis), selfZ);
            ReadOnlySpan<float> probeDists = stackalloc float[] { 18f, 11f };

            for (int d = 0; d < probeDists.Length; d++)
            {
                float dist = probeDists[d];
                for (int i = 0; i < candX.Length; i++)
                {
                    float dirX = candX[i];
                    float dirZ = candZ[i];
                    float px = selfX + dirX * dist;
                    float pz = selfZ + dirZ * dist;

                    float rdx = px - obs.Match.SafeRingCenterX;
                    float rdz = pz - obs.Match.SafeRingCenterZ;
                    if (rdx * rdx + rdz * rdz > safeLimitSq)
                    {
                        continue;
                    }
                    if (!HasEscapeClearance(in obs, selfX, selfZ, eyePos, dirX, dirZ, dist, pad, minNy: 0.72f))
                    {
                        continue;
                    }

                    bestX = dirX;
                    bestZ = dirZ;
                    return true;
                }
            }

            // Fallback near ring edge: pick any unblocked bearing moving inward toward SafeRingCenter
            float toCenterX = obs.Match.SafeRingCenterX - selfX;
            float toCenterZ = obs.Match.SafeRingCenterZ - selfZ;
            float toCenterLen = MathF.Sqrt(toCenterX * toCenterX + toCenterZ * toCenterZ);
            float toCenterUnitX = toCenterLen > 1e-3f ? toCenterX / toCenterLen : 0f;
            float toCenterUnitZ = toCenterLen > 1e-3f ? toCenterZ / toCenterLen : 0f;

            for (int i = 0; i < candX.Length; i++)
            {
                float dirX = candX[i];
                float dirZ = candZ[i];
                if ((dirX * toCenterUnitX + dirZ * toCenterUnitZ) < -0.25f)
                {
                    continue;
                }
                if (HasEscapeClearance(in obs, selfX, selfZ, eyePos, dirX, dirZ, 12f, pad, minNy: 0.68f))
                {
                    bestX = dirX;
                    bestZ = dirZ;
                    return true;
                }
            }

            return false;
        }

        private static bool HasEscapeClearance(
            in BotObservation obs,
            float selfX,
            float selfZ,
            Vector3 eyePos,
            float dirX,
            float dirZ,
            float dist,
            float pad,
            float minNy)
        {
            ReadOnlySpan<float> steps = dist > 12f
                ? stackalloc float[] { 6f, 12f, dist }
                : stackalloc float[] { 6f, dist };

            for (int s = 0; s < steps.Length; s++)
            {
                float r = steps[s];
                float px = selfX + dirX * r;
                float pz = selfZ + dirZ * r;
                if (obs.World.IsPointBlocked(px, pz, pad) ||
                    obs.World.SampleTerrainNormal(px, pz).Ny < minNy)
                {
                    return false;
                }
            }

            Vector3 rayDir = Vector3.Normalize(new Vector3(dirX, 0.14f, dirZ));
            if (obs.World.RaycastStatic(eyePos, rayDir, dist, out _))
            {
                return false;
            }

            return true;
        }

        private static void AddRotatedCandidate(float dx, float dz, float angleRad, Span<float> candX, Span<float> candZ, ref int count)
        {
            if (count >= candX.Length)
            {
                return;
            }
            float c = MathF.Cos(angleRad);
            float s = MathF.Sin(angleRad);
            candX[count] = dx * c - dz * s;
            candZ[count] = dx * s + dz * c;
            count++;
        }

        private static void AddNormalizedCandidate(float vx, float vz, Span<float> candX, Span<float> candZ, ref int count)
        {
            if (count >= candX.Length)
            {
                return;
            }
            float lenSq = vx * vx + vz * vz;
            if (lenSq <= 1e-4f)
            {
                return;
            }
            float inv = 1f / MathF.Sqrt(lenSq);
            candX[count] = vx * inv;
            candZ[count] = vz * inv;
            count++;
        }

        public static bool TryComputeOrdnanceDodge(
            in BotObservation obs,
            float threatRadiusM,
            out float dodgeX,
            out float dodgeZ,
            out float nearestThreatDist)
        {
            var threat = AssessOrdnanceThreat(in obs, threatRadiusM);
            dodgeX = threat.EscapeX;
            dodgeZ = threat.EscapeZ;
            nearestThreatDist = threat.NearestDist;
            return threat.HasThreat;
        }

        public static float ComputeFlankCos(in BotObservation obs, in BotVisibleContender foe)
        {
            float foeFwdX = MathF.Sin(foe.Yaw);
            float foeFwdZ = MathF.Cos(foe.Yaw);
            float toSelfX = obs.Self.Position.X - foe.Position.X;
            float toSelfZ = obs.Self.Position.Z - foe.Position.Z;
            float toSelfLen = MathF.Sqrt(toSelfX * toSelfX + toSelfZ * toSelfZ);
            return toSelfLen > 1e-3f ? (toSelfX * foeFwdX + toSelfZ * foeFwdZ) / toSelfLen : 1f;
        }

        public static TacticalTargetResult SelectTacticalTarget(
            in BotObservation obs,
            float maxWeaponRange,
            float focusFireBonus = 1.30f)
        {
            if (obs.VisibleContenders.Length == 0)
            {
                return default;
            }

            float limit = MathF.Max(340f, maxWeaponRange * 1.35f);
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float eyeY = MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis);

            BotVisibleContender best = default;
            bool hasBest = false;
            float bestScore = float.PositiveInfinity;
            float bestDist = float.PositiveInfinity;
            float bestFlankCos = 1f;
            bool bestFocused = false;

            BotVisibleContender second = default;
            bool hasSecond = false;
            float secondScore = float.PositiveInfinity;
            float secondDist = float.PositiveInfinity;
            float secondFlankCos = 1f;
            bool secondFocused = false;

            for (int i = 0; i < obs.VisibleContenders.Length; i++)
            {
                ref readonly var foe = ref obs.VisibleContenders[i];
                float dist = Vector3.Distance(obs.Self.Position, foe.Position);
                if (dist > limit)
                {
                    continue;
                }

                float healthFactor = 0.40f + 0.60f * (0.65f * foe.CoreHpRatio + 0.35f * foe.TotalArmorRatio);
                float rangePenalty = dist > maxWeaponRange * 1.05f ? 1.48f : 1.0f;
                float thermalExploit = foe.MaxThermalRatio >= 0.85f ? 0.84f : 1.0f;

                float flankCos = ComputeFlankCos(in obs, in foe);
                float flankBonus = flankCos < 0f ? 0.86f : 1.0f;

                bool allyFocused = false;
                float focusDiv = 1.0f;
                if (obs.Self.SquadSize > 1)
                {
                    for (int a = 0; a < obs.Allies.Length; a++)
                    {
                        if (obs.Allies[a].Lifecycle == ContenderLifecycle.Active &&
                            obs.Allies[a].TargetContenderId == foe.SlotId)
                        {
                            allyFocused = true;
                            focusDiv = MathF.Max(1.0f, focusFireBonus);
                            break;
                        }
                    }
                }

                float score = (dist * healthFactor * rangePenalty * thermalExploit * flankBonus) / focusDiv;

                if (score < bestScore)
                {
                    second = best;
                    hasSecond = hasBest;
                    secondScore = bestScore;
                    secondDist = bestDist;
                    secondFlankCos = bestFlankCos;
                    secondFocused = bestFocused;

                    bestScore = score;
                    best = foe;
                    hasBest = true;
                    bestDist = dist;
                    bestFlankCos = flankCos;
                    bestFocused = allyFocused;
                }
                else if (score < secondScore)
                {
                    secondScore = score;
                    second = foe;
                    hasSecond = true;
                    secondDist = dist;
                    secondFlankCos = flankCos;
                    secondFocused = allyFocused;
                }
            }

            if (!hasBest)
            {
                return default;
            }

            bool bestLos = obs.World.HasLineOfSight(
                selfX, eyeY, selfZ,
                best.AimPosition.X, best.AimPosition.Y, best.AimPosition.Z);

            // If #1 is occluded and #2 is reasonably close in score, prefer #2 if it has direct LOS
            if (!bestLos && hasSecond && secondScore <= bestScore * 1.35f)
            {
                bool secondLos = obs.World.HasLineOfSight(
                    selfX, eyeY, selfZ,
                    second.AimPosition.X, second.AimPosition.Y, second.AimPosition.Z);
                if (secondLos)
                {
                    return new TacticalTargetResult(
                        HasTarget: true,
                        Target: second,
                        Distance: secondDist,
                        FlankCos: secondFlankCos,
                        HasLineOfSight: true,
                        IsAllyFocused: secondFocused);
                }
            }

            return new TacticalTargetResult(
                HasTarget: true,
                Target: best,
                Distance: bestDist,
                FlankCos: bestFlankCos,
                HasLineOfSight: bestLos,
                IsAllyFocused: bestFocused);
        }

        public static void FindBestSafeDrops(
            in BotObservation obs,
            float safeLimit,
            float maxSearchDist,
            float chassisUpgradeWeight,
            LoadoutPreference loadoutPref,
            BotNavigationController nav,
            out BotVisibleDrop? bestChassis,
            out float bestChassisUtil,
            out float bestChassisDist,
            out BotVisibleDrop? bestModule,
            out float bestModuleUtil,
            out float bestModuleDist)
        {
            FindBestSafeDrops(
                in obs,
                safeLimit,
                maxSearchDist,
                chassisUpgradeWeight,
                loadoutPref,
                nav,
                out bestChassis,
                out bestChassisUtil,
                out bestChassisDist,
                out bestModule,
                out bestModuleUtil,
                out bestModuleDist,
                out _,
                out _,
                out _);
        }

        public static void FindBestSafeDrops(
            in BotObservation obs,
            float safeLimit,
            float maxSearchDist,
            float chassisUpgradeWeight,
            LoadoutPreference loadoutPref,
            BotNavigationController nav,
            out BotVisibleDrop? bestChassis,
            out float bestChassisUtil,
            out float bestChassisDist,
            out BotVisibleDrop? bestModule,
            out float bestModuleUtil,
            out float bestModuleDist,
            out BotVisibleDrop? bestRepair,
            out float bestRepairUtil,
            out float bestRepairDist)
        {
            bestChassis = null;
            bestChassisUtil = 0f;
            bestChassisDist = float.PositiveInfinity;
            bestModule = null;
            bestModuleUtil = 0f;
            bestModuleDist = float.PositiveInfinity;
            bestRepair = null;
            bestRepairUtil = 0f;
            bestRepairDist = float.PositiveInfinity;

            if (nav.ScavengeCooldown > 0f || obs.VisibleDrops.Length == 0)
            {
                return;
            }

            float bestChassisScore = 0f;
            float bestModuleScore = 0f;
            float bestRepairScore = 0f;
            float safeLimitSq = safeLimit * safeLimit;
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float selfHpRatio = obs.Self.MaxCoreHp > 0f ? Math.Clamp(obs.Self.CoreHp / obs.Self.MaxCoreHp, 0f, 1f) : 1f;
            float selfDurability = 0.60f * selfHpRatio + 0.40f * obs.Self.TotalArmorRatio;
            float ringBuffer = MathF.Max(18f, obs.Match.SafeRingRadius - safeLimit);

            float maxSearchDistSq = maxSearchDist * maxSearchDist;
            for (int i = 0; i < obs.VisibleDrops.Length; i++)
            {
                ref readonly var drop = ref obs.VisibleDrops[i];
                if (nav.IsDropIgnored(drop.DropId))
                {
                    continue;
                }

                float dx = drop.X - selfX;
                float dz = drop.Z - selfZ;
                float distSq = dx * dx + dz * dz;
                bool contestedOverride = drop.IsContested && selfDurability >= 0.65f;
                if (!contestedOverride && distSq > maxSearchDistSq)
                {
                    continue;
                }

                float rdx = drop.X - obs.Match.SafeRingCenterX;
                float rdz = drop.Z - obs.Match.SafeRingCenterZ;
                if (rdx * rdx + rdz * rdz > safeLimitSq)
                {
                    continue;
                }

                float util = BotLoadoutHelpers.EvaluateDropUtility(
                    in obs,
                    in drop,
                    chassisUpgradeWeight,
                    loadoutPref,
                    ringBuffer);
                if (util <= 0.01f)
                {
                    continue;
                }

                if (obs.World.IsPointBlocked(drop.X, drop.Z, 1.2f))
                {
                    continue;
                }

                float dist = MathF.Sqrt(distSq);
                if (drop.Chassis is not null)
                {
                    float score = util / (dist + 26f);
                    if (score > bestChassisScore)
                    {
                        bestChassisScore = score;
                        bestChassis = drop;
                        bestChassisUtil = util;
                        bestChassisDist = dist;
                    }
                }
                else if (drop.Module is not null)
                {
                    float score = util / (dist + 26f);
                    if (score > bestModuleScore)
                    {
                        bestModuleScore = score;
                        bestModule = drop;
                        bestModuleUtil = util;
                        bestModuleDist = dist;
                    }
                }
                else if (drop.RepairKind != FieldRepairKind.None)
                {
                    float score = util / (dist + 22f);
                    if (score > bestRepairScore)
                    {
                        bestRepairScore = score;
                        bestRepair = drop;
                        bestRepairUtil = util;
                        bestRepairDist = dist;
                    }
                }
            }
        }

        public static bool FindBestContact(in BotObservation obs, out float contactX, out float contactZ, out float dist)
        {
            contactX = 0f;
            contactZ = 0f;
            dist = float.PositiveInfinity;
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;

            if (obs.GunfirePings.Length > 0)
            {
                var p = obs.GunfirePings[0];
                contactX = p.X;
                contactZ = p.Z;
                dist = MathF.Sqrt((p.X - selfX) * (p.X - selfX) + (p.Z - selfZ) * (p.Z - selfZ));
                return true;
            }

            float bestSq = 400f * 400f;
            bool found = false;
            for (int g = 0; g < obs.RadarGhosts.Length; g++)
            {
                ref readonly var ghost = ref obs.RadarGhosts[g];
                if (ghost.IsSpectator || ghost.LastSeenAge > 6.0f)
                {
                    continue;
                }
                float dx = ghost.LastSeenX - selfX;
                float dz = ghost.LastSeenZ - selfZ;
                float d2 = dx * dx + dz * dz;
                if (d2 < bestSq && d2 > 144f)
                {
                    bestSq = d2;
                    contactX = ghost.LastSeenX;
                    contactZ = ghost.LastSeenZ;
                    found = true;
                }
            }

            if (found)
            {
                dist = MathF.Sqrt(bestSq);
            }
            return found;
        }

        public static float ComputeSquadFlankOffsetRad(in BotObservation obs)
        {
            if (obs.Self.SquadSize <= 1)
            {
                return 0f;
            }
            return obs.Self.SquadRank switch
            {
                0 => 0f,
                1 => -0.65f,
                2 => 0.65f,
                _ => ((obs.Self.SquadRank & 1) == 1 ? -1f : 1f) * 0.65f
            };
        }

        public static (float SepX, float SepZ) ComputeAllySeparation(in BotObservation obs, float minSeparationM = 15f)
        {
            if (obs.Self.SquadSize <= 1 || obs.Allies.Length == 0)
            {
                return (0f, 0f);
            }

            float minSq = minSeparationM * minSeparationM;
            float sumX = 0f;
            float sumZ = 0f;
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;

            for (int i = 0; i < obs.Allies.Length; i++)
            {
                ref readonly var ally = ref obs.Allies[i];
                if (ally.Lifecycle != ContenderLifecycle.Active)
                {
                    continue;
                }
                float dx = selfX - ally.Position.X;
                float dz = selfZ - ally.Position.Z;
                float d2 = dx * dx + dz * dz;
                if (d2 < minSq)
                {
                    if (d2 > 1e-3f)
                    {
                        float d = MathF.Sqrt(d2);
                        float weight = (minSeparationM - d) / minSeparationM;
                        sumX += (dx / d) * (weight * 12f);
                        sumZ += (dz / d) * (weight * 12f);
                    }
                    else
                    {
                        float ang = obs.Self.SlotId * 2.094f;
                        sumX += MathF.Cos(ang) * 10f;
                        sumZ += MathF.Sin(ang) * 10f;
                    }
                }
            }

            return (sumX, sumZ);
        }

        public static bool HasAllyInLineOfFire(
            in BotObservation obs,
            Vector3 eyePos,
            Vector3 targetPos,
            float clearanceM = 2.6f)
        {
            if (obs.Self.SquadSize <= 1 || obs.Allies.Length == 0)
            {
                return false;
            }

            Vector3 seg = targetPos - eyePos;
            float segLenSq = seg.LengthSquared();
            if (segLenSq < 1e-4f)
            {
                return false;
            }

            float segLen = MathF.Sqrt(segLenSq);
            float clearanceSq = clearanceM * clearanceM;
            for (int i = 0; i < obs.Allies.Length; i++)
            {
                ref readonly var ally = ref obs.Allies[i];
                if (ally.Lifecycle != ContenderLifecycle.Active)
                {
                    continue;
                }

                Vector3 allyCenter = new(ally.Position.X, ally.Position.Y + 1.4f, ally.Position.Z);
                float t = Vector3.Dot(allyCenter - eyePos, seg) / segLenSq;
                float along = t * segLen;
                if (along < 0.5f || along > segLen - 1.0f)
                {
                    continue;
                }

                Vector3 closest = eyePos + seg * t;
                if (Vector3.DistanceSquared(closest, allyCenter) < clearanceSq)
                {
                    return true;
                }
            }

            return false;
        }

        public static (float GoalX, float GoalZ) ComputeTacticalCombatGoal(
            in BotObservation obs,
            in BotVisibleContender foe,
            float desiredRange,
            float strafeRadians,
            float strafeSign,
            float ringMarginBuffer = 24f,
            bool requireLos = false)
        {
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float toSelfX = selfX - foe.Position.X;
            float toSelfZ = selfZ - foe.Position.Z;
            float squadOffset = ComputeSquadFlankOffsetRad(in obs);
            float baseAngle = MathF.Atan2(toSelfZ, toSelfX) + squadOffset;

            float pad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 1.6f;
            float safeLimit = MathF.Max(30f, obs.Match.SafeRingRadius - ringMarginBuffer);
            float safeLimitSq = safeLimit * safeLimit;
            float eyeOffset = MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis) -
                              obs.World.SampleTerrainHeight(selfX, selfZ);

            Span<float> angles = stackalloc float[]
            {
                strafeRadians * strafeSign,
                -strafeRadians * strafeSign,
                0.25f * strafeRadians * strafeSign,
                -0.25f * strafeRadians * strafeSign,
                0f,
                1.15f * strafeSign,
                -1.15f * strafeSign
            };

            Span<float> ranges = stackalloc float[2];
            ranges[0] = desiredRange;
            ranges[1] = MathF.Max(28f, desiredRange * 0.70f);
            int rangeCount = obs.Match.MapKind == ArenaMapKind.Sion ? 2 : 1;

            var (sepX, sepZ) = ComputeAllySeparation(in obs, 15f);
            bool foundAny = false;
            float bestScore = float.NegativeInfinity;
            float bestX = selfX;
            float bestZ = selfZ;
            int losProbes = 0;

            for (int rIdx = 0; rIdx < rangeCount; rIdx++)
            {
                float r = ranges[rIdx];
                for (int a = 0; a < angles.Length; a++)
                {
                    float ang = baseAngle + angles[a];
                    float cx = foe.Position.X + MathF.Cos(ang) * r;
                    float cz = foe.Position.Z + MathF.Sin(ang) * r;

                    if (sepX != 0f || sepZ != 0f)
                    {
                        float sx = cx + sepX;
                        float sz = cz + sepZ;
                        float srdx = sx - obs.Match.SafeRingCenterX;
                        float srdz = sz - obs.Match.SafeRingCenterZ;
                        if (srdx * srdx + srdz * srdz <= safeLimitSq && !obs.World.IsPointBlocked(sx, sz, pad))
                        {
                            cx = sx;
                            cz = sz;
                        }
                    }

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
                    float ny = obs.World.SampleTerrainNormal(cx, cz).Ny;
                    if (ny < 0.72f)
                    {
                        continue;
                    }

                    float score = -a * 0.15f - rIdx * 0.35f + ny * 0.25f;
                    if (requireLos && losProbes < 4)
                    {
                        losProbes++;
                        float cy = obs.World.SampleTerrainHeight(cx, cz) + Math.Clamp(eyeOffset, 1.6f, 6.0f);
                        if (obs.World.HasLineOfSight(cx, cy, cz, foe.AimPosition.X, foe.AimPosition.Y, foe.AimPosition.Z))
                        {
                            score += 2.0f;
                        }
                    }

                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestX = cx;
                        bestZ = cz;
                        foundAny = true;
                        if (!requireLos && rIdx == 0 && a == 0)
                        {
                            return (bestX, bestZ);
                        }
                    }
                }

                if (foundAny && !requireLos)
                {
                    return (bestX, bestZ);
                }
            }

            if (foundAny)
            {
                return (bestX, bestZ);
            }

            // Fallback: step toward safe ring center across unblocked angles/distances
            float toRingX = obs.Match.SafeRingCenterX - selfX;
            float toRingZ = obs.Match.SafeRingCenterZ - selfZ;
            float toRingLen = MathF.Sqrt(toRingX * toRingX + toRingZ * toRingZ);
            if (toRingLen > 1f)
            {
                float ringYaw = MathF.Atan2(toRingX, toRingZ);
                ReadOnlySpan<float> fbOffsets = stackalloc float[] { 0f, 0.65f, -0.65f, 1.30f, -1.30f };
                ReadOnlySpan<float> fbDists = stackalloc float[] { 20f, 12f, 32f };
                for (int d = 0; d < fbDists.Length; d++)
                {
                    for (int a = 0; a < fbOffsets.Length; a++)
                    {
                        float yaw = MatchRules.NormalizeAngle(ringYaw + fbOffsets[a]);
                        float fx = selfX + MathF.Sin(yaw) * fbDists[d];
                        float fz = selfZ + MathF.Cos(yaw) * fbDists[d];
                        if (!obs.World.IsPointBlocked(fx, fz, pad) &&
                            obs.World.SampleTerrainNormal(fx, fz).Ny >= 0.72f)
                        {
                            return (fx, fz);
                        }
                    }
                }
            }
            return (selfX, selfZ);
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

            float toSelfX = obs.Self.Position.X - foe.Position.X;
            float toSelfZ = obs.Self.Position.Z - foe.Position.Z;
            float toSelfLen = MathF.Sqrt(toSelfX * toSelfX + toSelfZ * toSelfZ);
            float flankCos = toSelfLen > 1e-3f
                ? (toSelfX * foeFwdX + toSelfZ * foeFwdZ) / toSelfLen
                : 1f;

            float squadOffset = ComputeSquadFlankOffsetRad(in obs);
            float rearYaw = MatchRules.NormalizeAngle(foe.Yaw + MathF.PI + squadOffset);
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

            return (obs.Self.Position.X, obs.Self.Position.Z, flankCos);
        }

        public static bool TryFindUrbanCoverPoint(
            in BotObservation obs,
            Vector3 threatPos,
            out float outX,
            out float outZ,
            float ringMarginBuffer = 24f)
        {
            outX = obs.Self.Position.X;
            outZ = obs.Self.Position.Z;

            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float eyeOffset = MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis) -
                              obs.World.SampleTerrainHeight(selfX, selfZ);
            float clampedEyeOffset = Math.Clamp(eyeOffset, 1.6f, 6.0f);
            float pad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 1.4f;
            float safeLimit = MathF.Max(30f, obs.Match.SafeRingRadius - ringMarginBuffer);
            float safeLimitSq = safeLimit * safeLimit;

            // Find optional secondary visible enemy far from primary threat to reward multi-threat cover
            Vector3? secondaryThreat = null;
            for (int i = 0; i < obs.VisibleContenders.Length; i++)
            {
                ref readonly var foe = ref obs.VisibleContenders[i];
                if (Vector3.DistanceSquared(foe.AimPosition, threatPos) > 16f)
                {
                    secondaryThreat = foe.AimPosition;
                    break;
                }
            }

            float awayYaw = MathF.Atan2(selfX - threatPos.X, selfZ - threatPos.Z);
            float bestScore = float.NegativeInfinity;
            bool found = false;
            int losProbes = 0;

            for (int a = 0; a < CoverAzimuthOffsets.Length && losProbes < 8; a++)
            {
                float yaw = MatchRules.NormalizeAngle(awayYaw + CoverAzimuthOffsets[a]);
                float sinY = MathF.Sin(yaw);
                float cosY = MathF.Cos(yaw);

                for (int r = 0; r < CoverSampleRadii.Length && losProbes < 8; r++)
                {
                    float rad = CoverSampleRadii[r];
                    float cx = selfX + sinY * rad;
                    float cz = selfZ + cosY * rad;

                    float rdx = cx - obs.Match.SafeRingCenterX;
                    float rdz = cz - obs.Match.SafeRingCenterZ;
                    float ringDistSq = rdx * rdx + rdz * rdz;
                    if (ringDistSq > safeLimitSq)
                    {
                        continue;
                    }
                    if (obs.World.IsPointBlocked(cx, cz, pad))
                    {
                        continue;
                    }
                    float ny = obs.World.SampleTerrainNormal(cx, cz).Ny;
                    if (ny < 0.72f)
                    {
                        continue;
                    }

                    losProbes++;
                    float cy = obs.World.SampleTerrainHeight(cx, cz) + clampedEyeOffset;
                    if (obs.World.HasLineOfSight(cx, cy, cz, threatPos.X, threatPos.Y, threatPos.Z))
                    {
                        continue;
                    }

                    float ringMarginBonus = (safeLimit - MathF.Sqrt(ringDistSq)) * 0.008f;
                    float distThreatSq = (cx - threatPos.X) * (cx - threatPos.X) + (cz - threatPos.Z) * (cz - threatPos.Z);
                    float score = distThreatSq * 0.0005f + ny + ringMarginBonus - r * 0.12f;

                    if (secondaryThreat.HasValue && losProbes < 8)
                    {
                        losProbes++;
                        Vector3 sec = secondaryThreat.Value;
                        if (!obs.World.HasLineOfSight(cx, cy, cz, sec.X, sec.Y, sec.Z))
                        {
                            score += 0.85f;
                        }
                    }

                    if (score > bestScore)
                    {
                        bestScore = score;
                        outX = cx;
                        outZ = cz;
                        found = true;
                    }
                }
            }

            return found;
        }

        public static bool TryFindUrbanPeekPoint(
            in BotObservation obs,
            Vector3 targetPos,
            out float outX,
            out float outZ,
            float ringMarginBuffer = 24f)
        {
            outX = obs.Self.Position.X;
            outZ = obs.Self.Position.Z;

            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float eyeOffset = MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis) -
                              obs.World.SampleTerrainHeight(selfX, selfZ);
            float clampedEyeOffset = Math.Clamp(eyeOffset, 1.6f, 6.0f);
            float pad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 1.4f;
            float safeLimit = MathF.Max(30f, obs.Match.SafeRingRadius - ringMarginBuffer);
            float safeLimitSq = safeLimit * safeLimit;

            float towardYaw = MathF.Atan2(targetPos.X - selfX, targetPos.Z - selfZ);
            float orthoX = MathF.Cos(towardYaw);
            float orthoZ = -MathF.Sin(towardYaw);

            float bestScore = float.NegativeInfinity;
            bool found = false;
            int losProbes = 0;

            for (int a = 0; a < PeekAzimuthOffsets.Length && losProbes < 8; a++)
            {
                float yaw = MatchRules.NormalizeAngle(towardYaw + PeekAzimuthOffsets[a]);
                float sinY = MathF.Sin(yaw);
                float cosY = MathF.Cos(yaw);

                for (int r = 0; r < CoverSampleRadii.Length && losProbes < 8; r++)
                {
                    float rad = CoverSampleRadii[r];
                    float cx = selfX + sinY * rad;
                    float cz = selfZ + cosY * rad;

                    float rdx = cx - obs.Match.SafeRingCenterX;
                    float rdz = cz - obs.Match.SafeRingCenterZ;
                    float ringDistSq = rdx * rdx + rdz * rdz;
                    if (ringDistSq > safeLimitSq)
                    {
                        continue;
                    }
                    if (obs.World.IsPointBlocked(cx, cz, pad))
                    {
                        continue;
                    }
                    float ny = obs.World.SampleTerrainNormal(cx, cz).Ny;
                    if (ny < 0.72f)
                    {
                        continue;
                    }

                    losProbes++;
                    float cy = obs.World.SampleTerrainHeight(cx, cz) + clampedEyeOffset;
                    if (!obs.World.HasLineOfSight(cx, cy, cz, targetPos.X, targetPos.Y, targetPos.Z))
                    {
                        continue;
                    }

                    bool adjacentToCover =
                        obs.World.IsPointBlocked(cx + orthoX * 6f, cz + orthoZ * 6f, 0.8f) ||
                        obs.World.IsPointBlocked(cx - orthoX * 6f, cz - orthoZ * 6f, 0.8f);

                    float ringMarginBonus = (safeLimit - MathF.Sqrt(ringDistSq)) * 0.004f;
                    float score = (adjacentToCover ? 1.5f : 0f) + ny + ringMarginBonus - rad * 0.025f;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        outX = cx;
                        outZ = cz;
                        found = true;
                    }
                }
            }

            return found;
        }

        /// <summary>
        /// Samples candidate multi-ring offsets around self via FoW-pure world queries to either break LOS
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
            _ = sampleRadiusM;
            return wantBreakLos
                ? TryFindUrbanCoverPoint(in obs, threatPos, out outX, out outZ)
                : TryFindUrbanPeekPoint(in obs, threatPos, out outX, out outZ);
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
