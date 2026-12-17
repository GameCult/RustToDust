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

    public readonly record struct StealthAmbushSpot(
        float HoldX,
        float HoldZ,
        float PeekX,
        float PeekZ,
        float LaneAimX,
        float LaneAimZ,
        float Score);

    public readonly record struct CornerPeekEdge(
        float HoldX,
        float HoldZ,
        float PeekX,
        float PeekZ,
        float StepOutDistM,
        float Score);

    public readonly record struct LineOfFireAvoidance(
        bool HasHazard,
        bool ShouldYield,
        float EscapeDirX,
        float EscapeDirZ,
        float Strength);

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
            float safeLimit = ResolveAllowedRingLimit(in obs, ringMarginBuffer: 18f);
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
            // (unleashed Cleared/Provoked spectators pursuing targets outside the ring may dodge in any clear direction).
            bool unleashedSpectator = IsUnleashedSpectator(in obs);
            float toCenterX = obs.Match.SafeRingCenterX - selfX;
            float toCenterZ = obs.Match.SafeRingCenterZ - selfZ;
            float toCenterLen = MathF.Sqrt(toCenterX * toCenterX + toCenterZ * toCenterZ);
            float toCenterUnitX = toCenterLen > 1e-3f ? toCenterX / toCenterLen : 0f;
            float toCenterUnitZ = toCenterLen > 1e-3f ? toCenterZ / toCenterLen : 0f;

            for (int i = 0; i < candX.Length; i++)
            {
                float dirX = candX[i];
                float dirZ = candZ[i];
                if (!unleashedSpectator && (dirX * toCenterUnitX + dirZ * toCenterUnitZ) < -0.25f)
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

            float limit = MathF.Min(
                380f,
                MathF.Min(obs.World.MaxSensorRangeMeters, MathF.Max(300f, maxWeaponRange * 1.10f)));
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

            for (int i = 0; i < obs.GunfirePings.Length; i++)
            {
                var p = obs.GunfirePings[i];
                if (RingRisk.LeavesFutureSafeDisk(in obs, p.X, p.Z))
                {
                    continue;
                }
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
                if (RingRisk.LeavesFutureSafeDisk(in obs, ghost.LastSeenX, ghost.LastSeenZ))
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

        /// <summary>
        /// Zero-allocation lookup of a fresh RadarGhost (preferred tracked entity or nearest non-spectator ghost
        /// within <paramref name="maxAgeSec"/>) so cadence corner-peek survives single-tick FoW occlusion behind cover.
        /// </summary>
        public static bool TryFindCornerPeekGhostTarget(
            in BotObservation obs,
            int preferredEntityId,
            float maxAgeSec,
            out int entityId,
            out Vector3 aimPosition)
        {
            entityId = -1;
            aimPosition = default;
            if (obs.RadarGhosts.Length == 0)
            {
                return false;
            }

            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float maxRange = MathF.Max(360f, obs.World.MaxSensorRangeMeters);
            float maxRangeSq = maxRange * maxRange;

            bool found = false;
            float bestDistSq = maxRangeSq;
            float bestX = 0f;
            float bestZ = 0f;

            for (int i = 0; i < obs.RadarGhosts.Length; i++)
            {
                ref readonly var ghost = ref obs.RadarGhosts[i];
                if (ghost.IsSpectator ||
                    ghost.LastSeenAge > maxAgeSec ||
                    !float.IsFinite(ghost.LastSeenX) ||
                    !float.IsFinite(ghost.LastSeenZ))
                {
                    continue;
                }

                float dx = ghost.LastSeenX - selfX;
                float dz = ghost.LastSeenZ - selfZ;
                float d2 = dx * dx + dz * dz;
                if (d2 > maxRangeSq)
                {
                    continue;
                }

                if (preferredEntityId >= 0 && ghost.EntityId == preferredEntityId)
                {
                    float gy = obs.World.SampleTerrainHeight(ghost.LastSeenX, ghost.LastSeenZ) + 2.2f;
                    entityId = ghost.EntityId;
                    aimPosition = new Vector3(ghost.LastSeenX, gy, ghost.LastSeenZ);
                    return true;
                }

                if (d2 < bestDistSq)
                {
                    bestDistSq = d2;
                    entityId = ghost.EntityId;
                    bestX = ghost.LastSeenX;
                    bestZ = ghost.LastSeenZ;
                    found = true;
                }
            }

            if (!found)
            {
                return false;
            }

            float bestGy = obs.World.SampleTerrainHeight(bestX, bestZ) + 2.2f;
            aimPosition = new Vector3(bestX, bestGy, bestZ);
            return true;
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
            float safeLimit = ResolveAllowedRingLimit(in obs, ringMarginBuffer);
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

            // Fallback: step toward safe ring center (or toward target for unleashed Cleared/Provoked spectators)
            float fbAnchorX = IsUnleashedSpectator(in obs) ? foe.Position.X : obs.Match.SafeRingCenterX;
            float fbAnchorZ = IsUnleashedSpectator(in obs) ? foe.Position.Z : obs.Match.SafeRingCenterZ;
            float toRingX = fbAnchorX - selfX;
            float toRingZ = fbAnchorZ - selfZ;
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
            float safeLimit = ResolveAllowedRingLimit(in obs, ringMarginBuffer: 25f);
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

        private static bool TryEvaluateCoverCandidate(
            in BotObservation obs,
            float cx,
            float cz,
            float pad,
            float maxRingDistSq,
            float eyeOffset,
            float minNy,
            out float ringDistSq,
            out float groundY,
            out float eyeY,
            out float ny)
        {
            float rdx = cx - obs.Match.SafeRingCenterX;
            float rdz = cz - obs.Match.SafeRingCenterZ;
            ringDistSq = rdx * rdx + rdz * rdz;
            if (ringDistSq > maxRingDistSq)
            {
                groundY = 0f;
                eyeY = 0f;
                ny = 0f;
                return false;
            }
            if (obs.World.IsPointBlocked(cx, cz, pad))
            {
                groundY = 0f;
                eyeY = 0f;
                ny = 0f;
                return false;
            }
            ny = obs.World.SampleTerrainNormal(cx, cz).Ny;
            if (ny < minNy)
            {
                groundY = 0f;
                eyeY = 0f;
                return false;
            }
            groundY = obs.World.SampleTerrainHeight(cx, cz);
            eyeY = groundY + eyeOffset;
            return true;
        }

        public static bool HasLateralCoverAdjacency(
            IBotWorldQuery world,
            float cx,
            float cz,
            float dirX,
            float dirZ,
            float offsetM = 6f)
        {
            float orthoX = dirZ;
            float orthoZ = -dirX;
            return world.IsPointBlocked(cx + orthoX * offsetM, cz + orthoZ * offsetM, 0.8f) ||
                   world.IsPointBlocked(cx - orthoX * offsetM, cz - orthoZ * offsetM, 0.8f);
        }

        private static bool IsUnleashedSpectator(in BotObservation obs) =>
            obs.Spectator is { Stance: SpectatorStance.Cleared or SpectatorStance.Provoked };

        private static float ResolveAllowedRingLimit(in BotObservation obs, float ringMarginBuffer)
        {
            if (obs.Spectator is { } spec)
            {
                if (spec.Stance == SpectatorStance.Cleared || spec.Stance == SpectatorStance.Provoked)
                {
                    // Cleared/Provoked hunters pursuing a target are bounded only by arena extents (via IsPointBlocked),
                    // not leashed back to SafeRingRadius + 85m. Keep finite so margin math never produces Infinity/NaN.
                    return MathF.Max(60f, obs.Match.ArenaHalfExtent * 3.0f);
                }
                return MathF.Min(MathF.Max(60f, obs.Match.ArenaHalfExtent - 18f), obs.Match.SafeRingRadius + 85f);
            }
            return MathF.Max(30f, obs.Match.SafeRingRadius - ringMarginBuffer);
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
            float safeLimit = ResolveAllowedRingLimit(in obs, ringMarginBuffer);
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

                    if (!TryEvaluateCoverCandidate(
                        in obs, cx, cz, pad, safeLimitSq, clampedEyeOffset, minNy: 0.72f,
                        out float ringDistSq, out _, out float cy, out float ny))
                    {
                        continue;
                    }

                    losProbes++;
                    if (obs.World.HasLineOfSight(cx, cy, cz, threatPos.X, threatPos.Y, threatPos.Z))
                    {
                        continue;
                    }

                    float ringMarginBonus = IsUnleashedSpectator(in obs)
                        ? 0f
                        : (safeLimit - MathF.Sqrt(ringDistSq)) * 0.008f;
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
            float safeLimit = ResolveAllowedRingLimit(in obs, ringMarginBuffer);
            float safeLimitSq = safeLimit * safeLimit;

            float towardYaw = MathF.Atan2(targetPos.X - selfX, targetPos.Z - selfZ);
            float dirX = MathF.Sin(towardYaw);
            float dirZ = MathF.Cos(towardYaw);

            float bestScore = float.NegativeInfinity;
            bool found = false;
            int losProbes = 0;

            bool unleashed = IsUnleashedSpectator(in obs);
            ReadOnlySpan<float> defaultAzimuths = PeekAzimuthOffsets;
            ReadOnlySpan<float> hunterAzimuths = stackalloc float[] { 0f, 0.7853982f, -0.7853982f, 1.5707964f, -1.5707964f, 2.3561945f, -2.3561945f, MathF.PI };
            ReadOnlySpan<float> azimuths = unleashed ? hunterAzimuths : defaultAzimuths;
            ReadOnlySpan<float> defaultRadii = CoverSampleRadii;
            ReadOnlySpan<float> hunterRadii = stackalloc float[] { 18f, 34f, 50f };
            ReadOnlySpan<float> radii = unleashed ? hunterRadii : defaultRadii;
            int maxProbes = unleashed ? 14 : 8;

            for (int a = 0; a < azimuths.Length && losProbes < maxProbes; a++)
            {
                float yaw = MatchRules.NormalizeAngle(towardYaw + azimuths[a]);
                float sinY = MathF.Sin(yaw);
                float cosY = MathF.Cos(yaw);

                for (int r = 0; r < radii.Length && losProbes < maxProbes; r++)
                {
                    float rad = radii[r];
                    float cx = selfX + sinY * rad;
                    float cz = selfZ + cosY * rad;

                    if (!TryEvaluateCoverCandidate(
                        in obs, cx, cz, pad, safeLimitSq, clampedEyeOffset, minNy: 0.72f,
                        out float ringDistSq, out _, out float cy, out float ny))
                    {
                        continue;
                    }

                    losProbes++;
                    if (!obs.World.HasLineOfSight(cx, cy, cz, targetPos.X, targetPos.Y, targetPos.Z))
                    {
                        continue;
                    }

                    bool adjacentToCover = HasLateralCoverAdjacency(obs.World, cx, cz, dirX, dirZ, 6f);
                    float ringMarginBonus = IsUnleashedSpectator(in obs)
                        ? 0f
                        : (safeLimit - MathF.Sqrt(ringDistSq)) * 0.004f;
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

        private struct AmbushPreCandidate
        {
            public float HoldX;
            public float HoldZ;
            public float HoldEyeY;
            public float PeekX;
            public float PeekZ;
            public float PeekEyeY;
            public float PreScore;
            public bool HasLateralCover;
        }

        private static bool HasClear2DBuildingLane(
            IBotWorldQuery world,
            float ax,
            float az,
            float bx,
            float bz)
        {
            return !world.IsPointBlocked(ax + (bx - ax) * 0.25f, az + (bz - az) * 0.25f, 0.5f) &&
                   !world.IsPointBlocked(ax + (bx - ax) * 0.50f, az + (bz - az) * 0.50f, 0.5f) &&
                   !world.IsPointBlocked(ax + (bx - ax) * 0.75f, az + (bz - az) * 0.75f, 0.5f);
        }

        private static void InsertAmbushCandidate(
            Span<AmbushPreCandidate> top,
            ref int topCount,
            in AmbushPreCandidate cand)
        {
            for (int e = 0; e < topCount; e++)
            {
                float ex = top[e].HoldX - cand.HoldX;
                float ez = top[e].HoldZ - cand.HoldZ;
                if (ex * ex + ez * ez < 7.5f * 7.5f)
                {
                    if (cand.PreScore > top[e].PreScore)
                    {
                        top[e] = cand;
                    }
                    return;
                }
            }

            if (topCount < top.Length)
            {
                top[topCount++] = cand;
            }
            else
            {
                int worstIdx = 0;
                for (int e = 1; e < topCount; e++)
                {
                    if (top[e].PreScore < top[worstIdx].PreScore)
                    {
                        worstIdx = e;
                    }
                }
                if (cand.PreScore > top[worstIdx].PreScore)
                {
                    top[worstIdx] = cand;
                }
            }
        }

        private static void ConsiderBuildingCornerFromBlockedHit(
            in BotObservation obs,
            float bx,
            float bz,
            float radX,
            float radZ,
            float selfX,
            float selfZ,
            float interestX,
            float interestZ,
            float prefR,
            float pad,
            float safeLimitSq,
            float clampedEyeOffset,
            float sensorCap,
            float sensorCapSq,
            Span<AmbushPreCandidate> top,
            ref int topCount)
        {
            // rad points outward from interestPos through the blocked building point (bx, bz)
            // toInt = (-radX, -radZ) points from building toward interestPos
            float toIntX = -radX;
            float toIntZ = -radZ;
            float tanX = -radZ;
            float tanZ = radX;
            ReadOnlySpan<float> nudgeFwd = stackalloc float[] { 2.0f, 3.5f, 5.0f, 3.0f, 4.5f, 6.0f, 2.5f };
            ReadOnlySpan<float> nudgeIn = stackalloc float[] { 0f, 0f, 0f, -2.5f, -3.5f, -4.0f, 2.0f };

            for (int side = -1; side <= 1; side += 2)
            {
                // 1. Step tangentially out of the building until we reach the open street edge (ex, ez)
                float ex = 0f;
                float ez = 0f;
                bool foundEdge = false;
                for (int step = 1; step <= 7; step++)
                {
                    float tx = bx + tanX * (side * step * 4.5f);
                    float tz = bz + tanZ * (side * step * 4.5f);
                    if (!obs.World.IsPointBlocked(tx, tz, pad))
                    {
                        ex = tx;
                        ez = tz;
                        foundEdge = true;
                        break;
                    }
                }
                if (!foundEdge)
                {
                    continue;
                }

                // 2. March backward away from interestPos (+rad = -toInt) along the wall edge until the rear corner ends
                //    At the rear corner: Peek sits in the open lane (lx, lz) and Hold tucks <= 8.5m behind the building's rear face!
                for (int bStep = 0; bStep <= 6; bStep++)
                {
                    float lx = ex + radX * (bStep * 4.0f);
                    float lz = ez + radZ * (bStep * 4.0f);
                    if (obs.World.IsPointBlocked(lx, lz, pad))
                    {
                        break;
                    }

                    // Candidate Hold tucked inward behind the building footprint (-side * tan)
                    float hx = lx - tanX * (side * 6.5f);
                    float hz = lz - tanZ * (side * 6.5f);
                    if (obs.World.IsPointBlocked(hx, hz, pad))
                    {
                        continue; // still beside the building's side wall; keep marching to rear corner
                    }

                    // Verify building actually sits ahead of Hold (between Hold and interestPos) so Hold is genuinely concealed
                    float hToIntX = interestX - hx;
                    float hToIntZ = interestZ - hz;
                    float hLen = MathF.Sqrt(hToIntX * hToIntX + hToIntZ * hToIntZ);
                    if (hLen < 14f || hLen > sensorCap)
                    {
                        break;
                    }
                    hToIntX /= hLen;
                    hToIntZ /= hLen;

                    bool wallAhead = obs.World.IsPointBlocked(hx + hToIntX * 5.0f, hz + hToIntZ * 5.0f, 0.8f) ||
                                     obs.World.IsPointBlocked(hx + hToIntX * 9.0f, hz + hToIntZ * 9.0f, 0.8f);
                    if (!wallAhead)
                    {
                        continue;
                    }

                    // Check Hold & Peek validity and clear 2D lane from Peek to interestPos
                    float hsdx = hx - selfX;
                    float hsdz = hz - selfZ;
                    float distFromSelfSq = hsdx * hsdx + hsdz * hsdz;
                    float psdx = lx - selfX;
                    float psdz = lz - selfZ;
                    if (distFromSelfSq > sensorCapSq || psdx * psdx + psdz * psdz > sensorCapSq)
                    {
                        break;
                    }
                    if (!TryEvaluateCoverCandidate(
                        in obs, hx, hz, pad, safeLimitSq, clampedEyeOffset, minNy: 0.72f,
                        out _, out _, out float holdEyeY, out float holdNy))
                    {
                        break;
                    }
                    if (!TryEvaluateCoverCandidate(
                        in obs, lx, lz, pad, safeLimitSq, clampedEyeOffset, minNy: 0.72f,
                        out _, out _, out float peekEyeY, out _))
                    {
                        break;
                    }
                    if (obs.World.IsPointBlocked((hx + lx) * 0.5f, (hz + lz) * 0.5f, pad * 0.55f))
                    {
                        break;
                    }
                    if (!HasClear2DBuildingLane(obs.World, lx, lz, interestX, interestZ))
                    {
                        break;
                    }

                    // Hug the building corner tightly so Hold gains direct ±6m lateral wall adjacency when space permits
                    bool latCover = HasLateralCoverAdjacency(obs.World, hx, hz, hToIntX, hToIntZ, 6f);
                    if (!latCover)
                    {
                        for (int n = 0; n < nudgeFwd.Length; n++)
                        {
                            float nhx = hx + hToIntX * nudgeFwd[n] - tanX * (side * nudgeIn[n]);
                            float nhz = hz + hToIntZ * nudgeFwd[n] - tanZ * (side * nudgeIn[n]);
                            float stepDistSq = (nhx - lx) * (nhx - lx) + (nhz - lz) * (nhz - lz);
                            if (stepDistSq > 8.6f * 8.6f) continue;
                            if (!TryEvaluateCoverCandidate(in obs, nhx, nhz, pad, safeLimitSq, clampedEyeOffset, minNy: 0.72f,
                                    out _, out _, out float nHoldEyeY, out float nHoldNy))
                            {
                                continue;
                            }
                            if (obs.World.IsPointBlocked((nhx + lx) * 0.5f, (nhz + lz) * 0.5f, pad * 0.55f))
                            {
                                continue;
                            }
                            float nToIx = interestX - nhx;
                            float nToIz = interestZ - nhz;
                            float nLen = MathF.Sqrt(nToIx * nToIx + nToIz * nToIz);
                            if (nLen > 12f && HasLateralCoverAdjacency(obs.World, nhx, nhz, nToIx / nLen, nToIz / nLen, 6f))
                            {
                                hx = nhx;
                                hz = nhz;
                                holdEyeY = nHoldEyeY;
                                holdNy = nHoldNy;
                                latCover = true;
                                break;
                            }
                        }
                    }

                    float distFromSelf = MathF.Sqrt(distFromSelfSq);
                    float rangeErr = MathF.Abs(hLen - prefR);
                    float preScore = 16.0f + (latCover ? 14.0f : 0f) + holdNy * 0.8f - distFromSelf * 0.012f - rangeErr * 0.015f;

                    var cand = new AmbushPreCandidate
                    {
                        HoldX = hx,
                        HoldZ = hz,
                        HoldEyeY = holdEyeY,
                        PeekX = lx,
                        PeekZ = lz,
                        PeekEyeY = peekEyeY,
                        PreScore = preScore,
                        HasLateralCover = latCover
                    };
                    InsertAmbushCandidate(top, ref topCount, in cand);
                    break;
                }
            }
        }

        private static void ConsiderAmbushCornerFromOpenPeek(
            in BotObservation obs,
            float px,
            float pz,
            float selfX,
            float selfZ,
            float interestX,
            float interestZ,
            float prefR,
            float pad,
            float safeLimitSq,
            float clampedEyeOffset,
            float sensorCap,
            float sensorCapSq,
            Span<AmbushPreCandidate> top,
            ref int topCount)
        {
            float psdx = px - selfX;
            float psdz = pz - selfZ;
            if (psdx * psdx + psdz * psdz > sensorCapSq)
            {
                return;
            }
            if (!TryEvaluateCoverCandidate(
                in obs, px, pz, pad, safeLimitSq, clampedEyeOffset, minNy: 0.72f,
                out _, out _, out float peekEyeY, out _))
            {
                return;
            }

            float toIntX = interestX - px;
            float toIntZ = interestZ - pz;
            float toIntLen = MathF.Sqrt(toIntX * toIntX + toIntZ * toIntZ);
            if (toIntLen < 16f || toIntLen > sensorCap)
            {
                return;
            }
            if (!HasClear2DBuildingLane(obs.World, px, pz, interestX, interestZ))
            {
                return;
            }

            toIntX /= toIntLen;
            toIntZ /= toIntLen;
            float orthoX = toIntZ;
            float orthoZ = -toIntX;

            // Detect building/cover wall alongside this open firing lane (left or right)
            bool leftWall = obs.World.IsPointBlocked(px + orthoX * 5.5f, pz + orthoZ * 5.5f, 0.7f) ||
                            obs.World.IsPointBlocked(px + orthoX * 9.0f, pz + orthoZ * 9.0f, 0.7f);
            bool rightWall = obs.World.IsPointBlocked(px - orthoX * 5.5f, pz - orthoZ * 5.5f, 0.7f) ||
                             obs.World.IsPointBlocked(px - orthoX * 9.0f, pz - orthoZ * 9.0f, 0.7f);
            if (!leftWall && !rightWall)
            {
                return;
            }

            // March backward along the adjacent wall (-toInt) until the wall ends -> exact rear building corner!
            // Then Hold sits tucked behind the rear corner and Peek steps <= 8.5m laterally back into the open street.
            for (int side = -1; side <= 1; side += 2)
            {
                if (side > 0 && !leftWall) continue;
                if (side < 0 && !rightWall) continue;

                float wallLat = obs.World.IsPointBlocked(px + orthoX * (side * 5.5f), pz + orthoZ * (side * 5.5f), 0.7f)
                    ? 6.2f
                    : 8.2f;

                for (int step = 1; step <= 6; step++)
                {
                    float back = step * 4.0f;
                    float laneX = px - toIntX * back;
                    float laneZ = pz - toIntZ * back;
                    float hx = laneX + orthoX * (side * wallLat);
                    float hz = laneZ + orthoZ * (side * wallLat);

                    if (obs.World.IsPointBlocked(hx, hz, pad))
                    {
                        continue; // still beside the wall body; keep marching to the rear corner
                    }

                    // Found the open space immediately behind the building's rear corner!
                    float hsdx = hx - selfX;
                    float hsdz = hz - selfZ;
                    float distFromSelfSq = hsdx * hsdx + hsdz * hsdz;
                    if (distFromSelfSq > sensorCapSq)
                    {
                        break;
                    }
                    if (!TryEvaluateCoverCandidate(
                        in obs, hx, hz, pad, safeLimitSq, clampedEyeOffset, minNy: 0.72f,
                        out _, out _, out float holdEyeY, out float holdNy))
                    {
                        break;
                    }

                    // Peek steps back out into the open street (<= 8.5m from Hold)
                    float peekX = laneX;
                    float peekZ = laneZ;
                    if (!TryEvaluateCoverCandidate(
                        in obs, peekX, peekZ, pad, safeLimitSq, clampedEyeOffset, minNy: 0.72f,
                        out _, out _, out float cornerPeekEyeY, out _))
                    {
                        break;
                    }
                    if (obs.World.IsPointBlocked((hx + peekX) * 0.5f, (hz + peekZ) * 0.5f, pad * 0.55f))
                    {
                        break;
                    }

                    float hToIntX = interestX - hx;
                    float hToIntZ = interestZ - hz;
                    float hLen = MathF.Sqrt(hToIntX * hToIntX + hToIntZ * hToIntZ);
                    if (hLen < 14f) break;
                    hToIntX /= hLen;
                    hToIntZ /= hLen;

                    // Prefer corners where Hold also has lateral wall adjacency (true L/corner cover)
                    bool latCover = HasLateralCoverAdjacency(obs.World, hx, hz, hToIntX, hToIntZ, 6f);
                    float distFromSelf = MathF.Sqrt(distFromSelfSq);
                    float rangeErr = MathF.Abs(hLen - prefR);
                    float preScore = 14.0f + (latCover ? 6.0f : 0f) + holdNy * 0.8f - distFromSelf * 0.012f - rangeErr * 0.015f;

                    var cand = new AmbushPreCandidate
                    {
                        HoldX = hx,
                        HoldZ = hz,
                        HoldEyeY = holdEyeY,
                        PeekX = peekX,
                        PeekZ = peekZ,
                        PeekEyeY = cornerPeekEyeY,
                        PreScore = preScore,
                        HasLateralCover = latCover
                    };
                    InsertAmbushCandidate(top, ref topCount, in cand);
                    break;
                }
            }
        }

        private static void ConsiderAmbushHoldCandidate(
            in BotObservation obs,
            float hx,
            float hz,
            float selfX,
            float selfZ,
            float interestX,
            float interestZ,
            float prefR,
            float pad,
            float safeLimitSq,
            float clampedEyeOffset,
            float sensorCap,
            float sensorCapSq,
            Span<AmbushPreCandidate> top,
            ref int topCount)
        {
            float sdx = hx - selfX;
            float sdz = hz - selfZ;
            float distFromSelfSq = sdx * sdx + sdz * sdz;
            if (distFromSelfSq > sensorCapSq)
            {
                return;
            }

            if (!TryEvaluateCoverCandidate(
                in obs, hx, hz, pad, safeLimitSq, clampedEyeOffset, minNy: 0.72f,
                out _, out float holdGroundY, out float holdEyeY, out float holdNy))
            {
                return;
            }

            if (distFromSelfSq > 22f * 22f)
            {
                float m1x = selfX + sdx * 0.40f;
                float m1z = selfZ + sdz * 0.40f;
                float m2x = selfX + sdx * 0.75f;
                float m2z = selfZ + sdz * 0.75f;
                if (obs.World.SampleTerrainNormal(m1x, m1z).Ny < 0.70f ||
                    obs.World.SampleTerrainNormal(m2x, m2z).Ny < 0.70f)
                {
                    return;
                }
            }

            float toIntX = interestX - hx;
            float toIntZ = interestZ - hz;
            float toIntLen = MathF.Sqrt(toIntX * toIntX + toIntZ * toIntZ);
            if (toIntLen < 16f || toIntLen > sensorCap)
            {
                return;
            }
            toIntX /= toIntLen;
            toIntZ /= toIntLen;
            float orthoX = toIntZ;
            float orthoZ = -toIntX;

            bool leftBlocked = obs.World.IsPointBlocked(hx + orthoX * 6f, hz + orthoZ * 6f, 0.8f);
            bool rightBlocked = obs.World.IsPointBlocked(hx - orthoX * 6f, hz - orthoZ * 6f, 0.8f);
            bool hasLatCover = leftBlocked || rightBlocked;
            bool fwdBlocked = obs.World.IsPointBlocked(hx + toIntX * 6.5f, hz + toIntZ * 6.5f, 0.7f) ||
                              obs.World.IsPointBlocked(hx + toIntX * 10.5f, hz + toIntZ * 10.5f, 0.7f);

            bool foundPeek = false;
            float bestPx = hx;
            float bestPz = hz;
            float bestPeekEyeY = holdEyeY;
            float coverBonus = 0f;

            // Case A: Urban / cover-box corner
            if (hasLatCover || fwdBlocked)
            {
                float prefSide = leftBlocked && !rightBlocked ? -1f : (rightBlocked && !leftBlocked ? 1f : 1f);
                ReadOnlySpan<float> sideMults = stackalloc float[] { prefSide, -prefSide, prefSide, -prefSide };
                ReadOnlySpan<float> latDists = stackalloc float[] { 7.5f, 7.5f, 7.0f, 7.0f };
                ReadOnlySpan<float> fwdDists = stackalloc float[] { 0f, 0f, 4.2f, 4.2f };

                for (int p = 0; p < 4; p++)
                {
                    float px = hx + orthoX * (sideMults[p] * latDists[p]) + toIntX * fwdDists[p];
                    float pz = hz + orthoZ * (sideMults[p] * latDists[p]) + toIntZ * fwdDists[p];
                    float psdx = px - selfX;
                    float psdz = pz - selfZ;
                    if (psdx * psdx + psdz * psdz > sensorCapSq)
                    {
                        continue;
                    }
                    if (!TryEvaluateCoverCandidate(
                        in obs, px, pz, pad, safeLimitSq, clampedEyeOffset, minNy: 0.72f,
                        out _, out _, out float peekEyeY, out _))
                    {
                        continue;
                    }
                    float midX = (hx + px) * 0.5f;
                    float midZ = (hz + pz) * 0.5f;
                    if (obs.World.IsPointBlocked(midX, midZ, pad * 0.65f))
                    {
                        continue;
                    }

                    bool peekFwdClear = HasClear2DBuildingLane(obs.World, px, pz, interestX, interestZ);
                    float candCover = (hasLatCover ? 4.2f : 1.5f) +
                                      (fwdBlocked ? 3.0f : 0f) +
                                      (leftBlocked ^ rightBlocked ? 2.2f : 0f) +
                                      (peekFwdClear ? 6.5f : -4.0f);
                    if (!foundPeek || candCover > coverBonus)
                    {
                        foundPeek = true;
                        bestPx = px;
                        bestPz = pz;
                        bestPeekEyeY = peekEyeY;
                        coverBonus = candCover;
                    }
                }
            }

            // Case B: Reverse slope (Desert ridge / road berm)
            if (!foundPeek)
            {
                float aheadH = obs.World.SampleTerrainHeight(hx + toIntX * 14f, hz + toIntZ * 14f);
                if (aheadH - holdGroundY >= 1.5f)
                {
                    float px = hx + toIntX * 8.5f;
                    float pz = hz + toIntZ * 8.5f;
                    float psdx = px - selfX;
                    float psdz = pz - selfZ;
                    if (psdx * psdx + psdz * psdz <= sensorCapSq &&
                        TryEvaluateCoverCandidate(
                            in obs, px, pz, pad, safeLimitSq, clampedEyeOffset, minNy: 0.72f,
                            out _, out _, out float peekEyeY, out _))
                    {
                        foundPeek = true;
                        bestPx = px;
                        bestPz = pz;
                        bestPeekEyeY = peekEyeY;
                        coverBonus = 2.4f + MathF.Min(3.0f, (aheadH - holdGroundY) * 0.65f) - holdGroundY * 0.25f;
                    }
                }
            }

            if (!foundPeek)
            {
                return;
            }

            float distFromSelf = MathF.Sqrt(distFromSelfSq);
            float rangeErr = MathF.Abs(toIntLen - prefR);
            float preScore = coverBonus + holdNy * 0.8f - distFromSelf * 0.012f - rangeErr * 0.015f;

            var cand = new AmbushPreCandidate
            {
                HoldX = hx,
                HoldZ = hz,
                HoldEyeY = holdEyeY,
                PeekX = bestPx,
                PeekZ = bestPz,
                PeekEyeY = bestPeekEyeY,
                PreScore = preScore,
                HasLateralCover = hasLatCover
            };
            InsertAmbushCandidate(top, ref topCount, in cand);
        }

        public static bool TryFindStealthAmbushSpot(
            in BotObservation obs,
            Vector3 interestPos,
            float preferredAmbushRange,
            out StealthAmbushSpot spot,
            float ringMarginBuffer = 16f)
        {
            spot = default;
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float eyeOffset = MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis) -
                              obs.World.SampleTerrainHeight(selfX, selfZ);
            float clampedEyeOffset = Math.Clamp(eyeOffset, 1.6f, 6.0f);
            float pad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 0.75f;
            float safeLimit = ResolveAllowedRingLimit(in obs, ringMarginBuffer);
            float safeLimitSq = safeLimit * safeLimit;
            float sensorCap = MathF.Min(obs.World.MaxSensorRangeMeters - 8f, 380f);
            if (sensorCap < 30f)
            {
                return false;
            }
            float sensorCapSq = sensorCap * sensorCap;

            float intGroundY = obs.World.SampleTerrainHeight(interestPos.X, interestPos.Z);
            float interestEyeY = float.IsFinite(interestPos.Y) && interestPos.Y > intGroundY + 0.5f
                ? interestPos.Y
                : intGroundY + 2.4f;

            float toSelfX = selfX - interestPos.X;
            float toSelfZ = selfZ - interestPos.Z;
            float distSelfToInt = MathF.Sqrt(toSelfX * toSelfX + toSelfZ * toSelfZ);
            float baseAngle = distSelfToInt > 1f
                ? MathF.Atan2(toSelfZ, toSelfX)
                : MathF.Atan2(selfZ - obs.Match.SafeRingCenterZ, selfX - obs.Match.SafeRingCenterX);

            float prefR = Math.Clamp(preferredAmbushRange, 28f, 130f);
            ReadOnlySpan<float> sectorAzimuths = stackalloc float[] { 0f, 0.22f, -0.22f, 0.45f, -0.45f, 0.72f, -0.72f, 1.05f, -1.05f, 1.45f, -1.45f };
            ReadOnlySpan<float> sectorRadii = stackalloc float[] { MathF.Max(26f, prefR * 0.48f), prefR * 0.72f, prefR, prefR * 1.25f };

            const int MaxPreCandidates = 10;
            Span<AmbushPreCandidate> top = stackalloc AmbushPreCandidate[MaxPreCandidates];
            int topCount = 0;

            // Sample sector arcs around interestPos:
            // - Open points with a clear lane to interestPos probe adjacent building walls to tuck a concealed corner Hold behind them.
            // - Blocked building hits snap outward along the tangent to locate the building's real corner.
            for (int rIdx = 0; rIdx < sectorRadii.Length; rIdx++)
            {
                float r = sectorRadii[rIdx];
                for (int aIdx = 0; aIdx < sectorAzimuths.Length; aIdx++)
                {
                    float ang = baseAngle + sectorAzimuths[aIdx];
                    float cx = interestPos.X + MathF.Cos(ang) * r;
                    float cz = interestPos.Z + MathF.Sin(ang) * r;
                    if (obs.World.IsPointBlocked(cx, cz, pad))
                    {
                        ConsiderBuildingCornerFromBlockedHit(
                            in obs, cx, cz, MathF.Cos(ang), MathF.Sin(ang),
                            selfX, selfZ, interestPos.X, interestPos.Z,
                            prefR, pad, safeLimitSq, clampedEyeOffset, sensorCap, sensorCapSq,
                            top, ref topCount);
                    }
                    else
                    {
                        ConsiderAmbushCornerFromOpenPeek(
                            in obs, cx, cz,
                            selfX, selfZ, interestPos.X, interestPos.Z,
                            prefR, pad, safeLimitSq, clampedEyeOffset, sensorCap, sensorCapSq,
                            top, ref topCount);
                        ConsiderAmbushHoldCandidate(
                            in obs, cx, cz,
                            selfX, selfZ, interestPos.X, interestPos.Z,
                            prefR, pad, safeLimitSq, clampedEyeOffset, sensorCap, sensorCapSq,
                            top, ref topCount);
                    }
                }
            }

            // Also sample local neighborhood around self so nearby corners are never missed
            if (distSelfToInt > 24f)
            {
                float towardIntYaw = MathF.Atan2(interestPos.X - selfX, interestPos.Z - selfZ);
                ReadOnlySpan<float> localR = stackalloc float[] { 16f, 34f };
                ReadOnlySpan<float> localA = stackalloc float[] { 0f, 0.55f, -0.55f, 1.15f, -1.15f };
                for (int rIdx = 0; rIdx < localR.Length; rIdx++)
                {
                    for (int aIdx = 0; aIdx < localA.Length; aIdx++)
                    {
                        float yaw = MatchRules.NormalizeAngle(towardIntYaw + localA[aIdx]);
                        ConsiderAmbushHoldCandidate(
                            in obs,
                            selfX + MathF.Sin(yaw) * localR[rIdx],
                            selfZ + MathF.Cos(yaw) * localR[rIdx],
                            selfX, selfZ,
                            interestPos.X, interestPos.Z,
                            prefR, pad, safeLimitSq, clampedEyeOffset, sensorCap, sensorCapSq,
                            top, ref topCount);
                    }
                }
            }

            if (topCount == 0)
            {
                return false;
            }

            // Sort top candidates descending by PreScore (insertion sort on <= 5 elements)
            for (int i = 1; i < topCount; i++)
            {
                var key = top[i];
                int j = i - 1;
                while (j >= 0 && top[j].PreScore < key.PreScore)
                {
                    top[j + 1] = top[j];
                    j--;
                }
                top[j + 1] = key;
            }

            // Optional watched contender for cross-angle flank bonus & concealment check
            Vector3? watchedPos = null;
            Vector3 watchedVel = Vector3.Zero;
            if (obs.VisibleContenders.Length > 0)
            {
                ref readonly var closestFoe = ref obs.VisibleContenders[0];
                watchedPos = closestFoe.AimPosition;
                watchedVel = closestFoe.Velocity;
            }

            // Spend at most 10 LOS/raycast probes across the top pre-ranked candidates
            int losProbes = 0;
            bool foundStrict = false;
            float bestFinalScore = float.NegativeInfinity;
            StealthAmbushSpot bestSpot = default;

            for (int i = 0; i < topCount && losProbes < 10; i++)
            {
                ref readonly var c = ref top[i];

                // Probe 1: Hold concealment from interestPos
                losProbes++;
                bool holdExposed = obs.World.HasLineOfSight(c.HoldX, c.HoldEyeY, c.HoldZ, interestPos.X, interestEyeY, interestPos.Z);
                if (holdExposed)
                {
                    continue;
                }

                // Probe 2: Clean firing lane from peek spot
                if (losProbes >= 10)
                {
                    break;
                }
                losProbes++;
                bool peekHasLos = obs.World.HasLineOfSight(c.PeekX, c.PeekEyeY, c.PeekZ, interestPos.X, interestEyeY, interestPos.Z);
                if (!peekHasLos)
                {
                    continue;
                }

                float finalScore = c.PreScore + 3.5f + 4.0f + (c.HasLateralCover ? 8.0f : 0f);

                // Optional secondary concealment check & flank crossfire angle against watched contender
                if (watchedPos.HasValue)
                {
                    Vector3 wp = watchedPos.Value;
                    if (Vector3.DistanceSquared(wp, interestPos) > 16f && losProbes < 10)
                    {
                        losProbes++;
                        if (!obs.World.HasLineOfSight(c.HoldX, c.HoldEyeY, c.HoldZ, wp.X, wp.Y, wp.Z))
                        {
                            finalScore += 1.5f;
                        }
                        else
                        {
                            finalScore -= 2.5f;
                        }
                    }

                    float vLenSq = watchedVel.X * watchedVel.X + watchedVel.Z * watchedVel.Z;
                    if (vLenSq > 1.0f)
                    {
                        float invV = 1f / MathF.Sqrt(vLenSq);
                        float hToIx = interestPos.X - c.HoldX;
                        float hToIz = interestPos.Z - c.HoldZ;
                        float hLen = MathF.Sqrt(hToIx * hToIx + hToIz * hToIz);
                        if (hLen > 1f)
                        {
                            float cosCross = MathF.Abs((hToIx * watchedVel.X + hToIz * watchedVel.Z) * invV / hLen);
                            if (cosCross < 0.65f)
                            {
                                finalScore += 1.6f;
                            }
                        }
                    }
                }

                if (finalScore > bestFinalScore)
                {
                    bestFinalScore = finalScore;
                    bestSpot = new StealthAmbushSpot(
                        HoldX: c.HoldX,
                        HoldZ: c.HoldZ,
                        PeekX: c.PeekX,
                        PeekZ: c.PeekZ,
                        LaneAimX: interestPos.X,
                        LaneAimZ: interestPos.Z,
                        Score: finalScore);
                    foundStrict = true;
                }
            }

            if (foundStrict)
            {
                spot = bestSpot;
                return true;
            }
            return false;
        }

        private struct CornerPeekPreCandidate
        {
            public float HoldX;
            public float HoldZ;
            public float HoldEyeY;
            public float PeekX;
            public float PeekZ;
            public float PeekEyeY;
            public float StepOutDistM;
            public float PreScore;
        }

        private static bool Is2DLaneBlocked(
            IBotWorldQuery world,
            float ax,
            float az,
            float bx,
            float bz)
        {
            if (!HasClear2DBuildingLane(world, ax, az, bx, bz))
            {
                return true;
            }

            float dx = bx - ax;
            float dz = bz - az;
            float len = MathF.Sqrt(dx * dx + dz * dz);
            if (len < 6f)
            {
                return false;
            }
            float dirX = dx / len;
            float dirZ = dz / len;
            return (len > 6f && world.IsPointBlocked(ax + dirX * 4.5f, az + dirZ * 4.5f, 0.55f)) ||
                   (len > 11f && world.IsPointBlocked(ax + dirX * 8.5f, az + dirZ * 8.5f, 0.55f)) ||
                   (len > 16f && world.IsPointBlocked(ax + dirX * 13.5f, az + dirZ * 13.5f, 0.55f)) ||
                   (len > 22f && world.IsPointBlocked(ax + dirX * 20.0f, az + dirZ * 20.0f, 0.55f));
        }

        private static void InsertCornerPeekCandidate(
            Span<CornerPeekPreCandidate> top,
            ref int topCount,
            in CornerPeekPreCandidate cand)
        {
            for (int e = 0; e < topCount; e++)
            {
                float hdx = top[e].HoldX - cand.HoldX;
                float hdz = top[e].HoldZ - cand.HoldZ;
                float pdx = top[e].PeekX - cand.PeekX;
                float pdz = top[e].PeekZ - cand.PeekZ;
                if (hdx * hdx + hdz * hdz < 5f * 5f && pdx * pdx + pdz * pdz < 5f * 5f)
                {
                    if (cand.PreScore > top[e].PreScore)
                    {
                        top[e] = cand;
                    }
                    return;
                }
            }

            if (topCount < top.Length)
            {
                top[topCount++] = cand;
            }
            else
            {
                int worstIdx = 0;
                for (int e = 1; e < topCount; e++)
                {
                    if (top[e].PreScore < top[worstIdx].PreScore)
                    {
                        worstIdx = e;
                    }
                }
                if (cand.PreScore > top[worstIdx].PreScore)
                {
                    top[worstIdx] = cand;
                }
            }
        }

        private static void TryQueueCornerPair(
            in BotObservation obs,
            float hx,
            float hz,
            float px,
            float pz,
            float selfX,
            float selfZ,
            float targetX,
            float targetZ,
            float prefR,
            float minTargetRange,
            float pad,
            float safeLimitSq,
            float clampedEyeOffset,
            Span<CornerPeekPreCandidate> top,
            ref int topCount)
        {
            float stepDx = px - hx;
            float stepDz = pz - hz;
            float stepDistSq = stepDx * stepDx + stepDz * stepDz;
            if (stepDistSq < 3.0f * 3.0f || stepDistSq > 11.5f * 11.5f)
            {
                return;
            }

            if (!TryEvaluateCoverCandidate(
                    in obs, hx, hz, pad, safeLimitSq, clampedEyeOffset, minNy: 0.70f,
                    out _, out _, out float holdEyeY, out _) ||
                !TryEvaluateCoverCandidate(
                    in obs, px, pz, pad, safeLimitSq, clampedEyeOffset, minNy: 0.70f,
                    out _, out _, out float peekEyeY, out _))
            {
                return;
            }

            if (obs.World.IsPointBlocked((hx + px) * 0.5f, (hz + pz) * 0.5f, pad * 0.55f))
            {
                return;
            }

            if (Is2DLaneBlocked(obs.World, px, pz, targetX, targetZ) ||
                !Is2DLaneBlocked(obs.World, hx, hz, targetX, targetZ))
            {
                return;
            }

            float dSelfHold = MathF.Sqrt((hx - selfX) * (hx - selfX) + (hz - selfZ) * (hz - selfZ));
            float dSelfPeek = MathF.Sqrt((px - selfX) * (px - selfX) + (pz - selfZ) * (pz - selfZ));
            float nearDist = MathF.Min(dSelfHold, dSelfPeek);
            if (nearDist > 42f)
            {
                return;
            }

            float pToTgtX = targetX - px;
            float pToTgtZ = targetZ - pz;
            float pToTgtLen = MathF.Sqrt(pToTgtX * pToTgtX + pToTgtZ * pToTgtZ);
            if (pToTgtLen < minTargetRange)
            {
                return;
            }

            float stepDist = MathF.Sqrt(stepDistSq);
            float rangeErr = MathF.Abs(pToTgtLen - prefR);
            float stepErr = MathF.Abs(stepDist - 6.0f);
            float preScore = 18.0f - nearDist * 0.35f - stepErr * 0.45f - rangeErr * 0.04f;

            var cand = new CornerPeekPreCandidate
            {
                HoldX = hx,
                HoldZ = hz,
                HoldEyeY = holdEyeY,
                PeekX = px,
                PeekZ = pz,
                PeekEyeY = peekEyeY,
                StepOutDistM = stepDist,
                PreScore = preScore
            };
            InsertCornerPeekCandidate(top, ref topCount, in cand);
        }

        public static bool TryFindCornerPeekEdge(
            in BotObservation obs,
            Vector3 targetAimPos,
            float preferredRange,
            out CornerPeekEdge edge,
            float ringMarginBuffer = 16f,
            float minTargetRange = 12f)
        {
            edge = default;
            float minRange = MathF.Max(12f, minTargetRange);
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float eyeOffset = MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis) -
                              obs.World.SampleTerrainHeight(selfX, selfZ);
            float clampedEyeOffset = Math.Clamp(eyeOffset, 1.6f, 6.0f);
            float pad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 0.70f;
            float safeLimit = ResolveAllowedRingLimit(in obs, ringMarginBuffer);
            float safeLimitSq = safeLimit * safeLimit;
            float prefR = Math.Clamp(preferredRange, 36f, 265f);

            float tgtGroundY = obs.World.SampleTerrainHeight(targetAimPos.X, targetAimPos.Z);
            float targetEyeY = float.IsFinite(targetAimPos.Y) && targetAimPos.Y > tgtGroundY + 0.4f
                ? targetAimPos.Y
                : tgtGroundY + 2.2f;

            float toTgtX = targetAimPos.X - selfX;
            float toTgtZ = targetAimPos.Z - selfZ;
            float toTgtLen = MathF.Sqrt(toTgtX * toTgtX + toTgtZ * toTgtZ);
            if (toTgtLen < minRange)
            {
                return false;
            }
            float fwdX = toTgtX / toTgtLen;
            float fwdZ = toTgtZ / toTgtLen;
            float rightX = fwdZ;
            float rightZ = -fwdX;

            const int MaxPreCandidates = 5;
            Span<CornerPeekPreCandidate> top = stackalloc CornerPeekPreCandidate[MaxPreCandidates];
            int topCount = 0;

            // 1. Direct local corner around current self position (covers both "currently in Hold" and "currently at Peek")
            ReadOnlySpan<float> latSteps = stackalloc float[] { 4.5f, 7.0f, 9.5f, 11.0f };
            ReadOnlySpan<float> fwdShifts = stackalloc float[] { 0f, 3.5f, -3.5f };
            bool selfHasLane = !Is2DLaneBlocked(obs.World, selfX, selfZ, targetAimPos.X, targetAimPos.Z);
            for (int f = 0; f < fwdShifts.Length; f++)
            {
                for (int l = 0; l < latSteps.Length; l++)
                {
                    for (int side = -1; side <= 1; side += 2)
                    {
                        float ox = rightX * (side * latSteps[l]) + fwdX * fwdShifts[f];
                        float oz = rightZ * (side * latSteps[l]) + fwdZ * fwdShifts[f];
                        float candX = selfX + ox;
                        float candZ = selfZ + oz;
                        if (selfHasLane)
                        {
                            // Self is exposed -> candidate might be Hold behind adjacent wall
                            TryQueueCornerPair(
                                in obs, candX, candZ, selfX, selfZ,
                                selfX, selfZ, targetAimPos.X, targetAimPos.Z,
                                prefR, minRange, pad, safeLimitSq, clampedEyeOffset, top, ref topCount);
                        }
                        else
                        {
                            // Self is occluded -> candidate might be Peek stepping out into lane
                            TryQueueCornerPair(
                                in obs, selfX, selfZ, candX, candZ,
                                selfX, selfZ, targetAimPos.X, targetAimPos.Z,
                                prefR, minRange, pad, safeLimitSq, clampedEyeOffset, top, ref topCount);
                        }
                    }
                }
            }

            // 2. Scan nearby building walls around self and step tangentially along the wall to find true corner edges
            ReadOnlySpan<float> scanRadii = stackalloc float[] { 6f, 12f, 20f, 30f };
            ReadOnlySpan<float> scanAngles = stackalloc float[] { 0f, 0.55f, -0.55f, 1.15f, -1.15f, 1.75f, -1.75f, 2.4f, -2.4f, MathF.PI };
            float baseYaw = MathF.Atan2(fwdX, fwdZ);
            for (int r = 0; r < scanRadii.Length; r++)
            {
                for (int a = 0; a < scanAngles.Length; a++)
                {
                    float ang = baseYaw + scanAngles[a];
                    float wx = selfX + MathF.Sin(ang) * scanRadii[r];
                    float wz = selfZ + MathF.Cos(ang) * scanRadii[r];
                    if (!obs.World.IsPointBlocked(wx, wz, pad * 0.65f))
                    {
                        continue;
                    }

                    for (int side = -1; side <= 1; side += 2)
                    {
                        for (int step = 1; step <= 6; step++)
                        {
                            float d = step * 3.0f;
                            float px = wx + rightX * (side * d);
                            float pz = wz + rightZ * (side * d);
                            if (obs.World.IsPointBlocked(px, pz, pad))
                            {
                                continue;
                            }

                            float hx = px - fwdX * 4.5f - rightX * (side * 4.5f);
                            float hz = pz - fwdZ * 4.5f - rightZ * (side * 4.5f);
                            TryQueueCornerPair(
                                in obs, hx, hz, px, pz,
                                selfX, selfZ, targetAimPos.X, targetAimPos.Z,
                                prefR, minRange, pad, safeLimitSq, clampedEyeOffset, top, ref topCount);

                            float hx2 = px - fwdX * 2.5f - rightX * (side * 6.0f);
                            float hz2 = pz - fwdZ * 2.5f - rightZ * (side * 6.0f);
                            TryQueueCornerPair(
                                in obs, hx2, hz2, px, pz,
                                selfX, selfZ, targetAimPos.X, targetAimPos.Z,
                                prefR, minRange, pad, safeLimitSq, clampedEyeOffset, top, ref topCount);
                            break;
                        }
                    }
                }
            }

            if (topCount == 0)
            {
                return false;
            }

            // Sort descending by PreScore
            for (int i = 1; i < topCount; i++)
            {
                var key = top[i];
                int j = i - 1;
                while (j >= 0 && top[j].PreScore < key.PreScore)
                {
                    top[j + 1] = top[j];
                    j--;
                }
                top[j + 1] = key;
            }

            // Bounded <= 10 LOS probes across pre-ranked candidates
            int losProbes = 0;
            float bestScore = float.NegativeInfinity;
            CornerPeekEdge bestEdge = default;
            bool found = false;

            for (int i = 0; i < topCount && losProbes < 10; i++)
            {
                ref readonly var c = ref top[i];
                losProbes++;
                if (obs.World.HasLineOfSight(c.HoldX, c.HoldEyeY, c.HoldZ, targetAimPos.X, targetEyeY, targetAimPos.Z))
                {
                    continue;
                }

                if (losProbes >= 10)
                {
                    break;
                }
                losProbes++;
                if (!obs.World.HasLineOfSight(c.PeekX, c.PeekEyeY, c.PeekZ, targetAimPos.X, targetEyeY, targetAimPos.Z))
                {
                    continue;
                }

                if (c.PreScore > bestScore)
                {
                    bestScore = c.PreScore;
                    bestEdge = new CornerPeekEdge(
                        HoldX: c.HoldX,
                        HoldZ: c.HoldZ,
                        PeekX: c.PeekX,
                        PeekZ: c.PeekZ,
                        StepOutDistM: c.StepOutDistM,
                        Score: c.PreScore);
                    found = true;
                }
            }

            if (found)
            {
                edge = bestEdge;
                return true;
            }
            return false;
        }

        public static (float WaypointX, float WaypointZ, bool IsExposed) SelectOccludedApproachWaypoint(
            in BotObservation obs,
            float goalX,
            float goalZ,
            float lookaheadM = 30f)
        {
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float toGoalX = goalX - selfX;
            float toGoalZ = goalZ - selfZ;
            float distToGoal = MathF.Sqrt(toGoalX * toGoalX + toGoalZ * toGoalZ);
            if (distToGoal < 2.0f)
            {
                return (goalX, goalZ, false);
            }

            float routeX = goalX;
            float routeZ = goalZ;
            float navWpX = goalX;
            float navWpZ = goalZ;
            bool hasNavWp = !obs.Self.Chassis.IsVtol &&
                            obs.World.TryGetRouteWaypoint(goalX, goalZ, out navWpX, out navWpZ);
            if (hasNavWp)
            {
                float nDx = navWpX - selfX;
                float nDz = navWpZ - selfZ;
                float nDist = MathF.Sqrt(nDx * nDx + nDz * nDz);
                if (nDist >= 1.5f)
                {
                    routeX = navWpX;
                    routeZ = navWpZ;
                    toGoalX = nDx;
                    toGoalZ = nDz;
                    distToGoal = nDist;
                }
            }

            float dirGoalX = toGoalX / distToGoal;
            float dirGoalZ = toGoalZ / distToGoal;
            float pad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 0.75f;
            float safeLimit = ResolveAllowedRingLimit(in obs, ringMarginBuffer: 12f);
            float safeLimitSq = safeLimit * safeLimit;
            float eyeOffset = Math.Clamp(
                MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis) - obs.World.SampleTerrainHeight(selfX, selfZ),
                1.6f,
                6.0f);
            float sensorCap = MathF.Min(obs.World.MaxSensorRangeMeters - 6f, 360f);
            float sensorCapSq = sensorCap * sensorCap;

            // Gather up to 2 highest-priority threats to stay occluded from
            Span<Vector3> threats = stackalloc Vector3[2];
            int threatCount = 0;

            float bestD0 = float.PositiveInfinity;
            float bestD1 = float.PositiveInfinity;
            for (int i = 0; i < obs.VisibleContenders.Length; i++)
            {
                ref readonly var foe = ref obs.VisibleContenders[i];
                float d2 = (foe.Position.X - selfX) * (foe.Position.X - selfX) +
                           (foe.Position.Z - selfZ) * (foe.Position.Z - selfZ);
                if (d2 > sensorCapSq)
                {
                    continue;
                }
                if (d2 < bestD0)
                {
                    if (threatCount >= 1)
                    {
                        threats[1] = threats[0];
                        bestD1 = bestD0;
                        threatCount = 2;
                    }
                    else
                    {
                        threatCount = 1;
                    }
                    threats[0] = foe.AimPosition;
                    bestD0 = d2;
                }
                else if (d2 < bestD1)
                {
                    threats[1] = foe.AimPosition;
                    bestD1 = d2;
                    threatCount = 2;
                }
            }

            if (threatCount == 0)
            {
                for (int i = 0; i < obs.RadarGhosts.Length && threatCount < 2; i++)
                {
                    ref readonly var g = ref obs.RadarGhosts[i];
                    if (g.IsSpectator)
                    {
                        continue;
                    }
                    float d2 = (g.LastSeenX - selfX) * (g.LastSeenX - selfX) +
                               (g.LastSeenZ - selfZ) * (g.LastSeenZ - selfZ);
                    if (d2 <= sensorCapSq)
                    {
                        float gy = obs.World.SampleTerrainHeight(g.LastSeenX, g.LastSeenZ) + 2.4f;
                        threats[threatCount++] = new Vector3(g.LastSeenX, gy, g.LastSeenZ);
                    }
                }
            }

            if (threatCount == 0)
            {
                for (int i = 0; i < obs.GunfirePings.Length && threatCount < 1; i++)
                {
                    ref readonly var p = ref obs.GunfirePings[i];
                    if (p.AgeSeconds > 6.0f)
                    {
                        continue;
                    }
                    float d2 = (p.X - selfX) * (p.X - selfX) + (p.Z - selfZ) * (p.Z - selfZ);
                    if (d2 <= sensorCapSq)
                    {
                        float py = obs.World.SampleTerrainHeight(p.X, p.Z) + 2.4f;
                        threats[threatCount++] = new Vector3(p.X, py, p.Z);
                    }
                }
            }

            float step = MathF.Min(MathF.Max(8f, lookaheadM), distToGoal);
            ReadOnlySpan<float> headingOffsets = hasNavWp
                ? stackalloc float[] { 0f, 0.35f, -0.35f }
                : stackalloc float[] { 0f, 0.52f, -0.52f, 1.05f, -1.05f };

            float bestX = routeX;
            float bestZ = routeZ;
            bool bestExposed = false;
            float bestScore = float.NegativeInfinity;
            bool foundAny = false;
            int losProbes = 0;

            for (int i = 0; i < headingOffsets.Length; i++)
            {
                float c = MathF.Cos(headingOffsets[i]);
                float s = MathF.Sin(headingOffsets[i]);
                float candDirX = dirGoalX * c - dirGoalZ * s;
                float candDirZ = dirGoalX * s + dirGoalZ * c;

                float wx = selfX + candDirX * step;
                float wz = selfZ + candDirZ * step;
                bool valid = TryEvaluateCoverCandidate(
                    in obs, wx, wz, pad, safeLimitSq, eyeOffset, minNy: 0.72f,
                    out _, out float groundY, out float eyeY, out _) &&
                    !obs.World.IsPointBlocked((selfX + wx) * 0.5f, (selfZ + wz) * 0.5f, pad * 0.7f);

                if (!valid && step > 14f)
                {
                    float shortStep = step * 0.55f;
                    wx = selfX + candDirX * shortStep;
                    wz = selfZ + candDirZ * shortStep;
                    valid = TryEvaluateCoverCandidate(
                        in obs, wx, wz, pad, safeLimitSq, eyeOffset, minNy: 0.72f,
                        out _, out groundY, out eyeY, out _) &&
                        !obs.World.IsPointBlocked((selfX + wx) * 0.5f, (selfZ + wz) * 0.5f, pad * 0.7f);
                }

                if (!valid)
                {
                    continue;
                }

                float progress = (candDirX * dirGoalX + candDirZ * dirGoalZ) * (threatCount > 0 ? 2.2f : 4.2f);
                float wallStealth = HasLateralCoverAdjacency(obs.World, wx, wz, candDirX, candDirZ, 7f) ? 1.2f : 0f;

                float orthoX = candDirZ;
                float orthoZ = -candDirX;
                float hL = obs.World.SampleTerrainHeight(wx + orthoX * 10f, wz + orthoZ * 10f);
                float hR = obs.World.SampleTerrainHeight(wx - orthoX * 10f, wz - orthoZ * 10f);
                float avgNeighborH = 0.5f * (hL + hR);
                float reverseSlopeBonus = 0.08f * Math.Clamp(avgNeighborH - groundY, 0f, 6f);

                bool exposed = false;
                if (threatCount > 0 && losProbes < 5)
                {
                    losProbes++;
                    Vector3 t0 = threats[0];
                    if (obs.World.HasLineOfSight(wx, eyeY, wz, t0.X, t0.Y, t0.Z))
                    {
                        exposed = true;
                    }
                    else if (threatCount > 1 && losProbes < 5 && i < 3)
                    {
                        losProbes++;
                        Vector3 t1 = threats[1];
                        if (obs.World.HasLineOfSight(wx, eyeY, wz, t1.X, t1.Y, t1.Z))
                        {
                            exposed = true;
                        }
                    }
                }

                float score = progress + wallStealth + reverseSlopeBonus + (exposed ? -6.0f : 0f);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestX = wx;
                    bestZ = wz;
                    bestExposed = exposed;
                    foundAny = true;
                }
            }

            if (!foundAny)
            {
                return (routeX, routeZ, false);
            }
            return (bestX, bestZ, bestExposed);
        }

        private struct OverwatchCandidate
        {
            public float X;
            public float Z;
            public float EyeY;
            public float InX;
            public float InZ;
            public float ElevScore;
        }

        public static bool TryFindOverwatchPerch(
            in BotObservation obs,
            float sectorAngle,
            out float perchX,
            out float perchZ)
        {
            float fallbackR = MathF.Max(
                obs.Match.SafeRingRadius + 24f,
                obs.Match.SafeRingRadius + (obs.Spectator?.RingOffset ?? 30f));
            float maxBound = MathF.Max(40f, obs.Match.ArenaHalfExtent - 18f);
            (perchX, perchZ) = EnsureOutsideSafeRing(
                in obs,
                obs.Match.SafeRingCenterX + MathF.Cos(sectorAngle) * fallbackR,
                obs.Match.SafeRingCenterZ + MathF.Sin(sectorAngle) * fallbackR,
                minOuterMarginM: 24f);

            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float eyeOffset = Math.Clamp(
                MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis) - obs.World.SampleTerrainHeight(selfX, selfZ),
                1.6f,
                6.0f);
            float pad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 1.4f;
            float sensorLimit = MathF.Max(60f, obs.World.MaxSensorRangeMeters - 6f);
            float sensorLimitSq = sensorLimit * sensorLimit;
            float minFloorRadius = obs.Match.SafeRingRadius + 24f;
            float minFloorRadiusSq = minFloorRadius * minFloorRadius;

            ReadOnlySpan<float> azOffsets = stackalloc float[] { 0f, 0.08f, -0.08f, 0.16f, -0.16f };
            ReadOnlySpan<float> radii = stackalloc float[]
            {
                obs.Match.SafeRingRadius + 30f,
                obs.Match.SafeRingRadius + 55f,
                obs.Match.SafeRingRadius + 80f
            };

            Span<OverwatchCandidate> cands = stackalloc OverwatchCandidate[15];
            int count = 0;

            for (int a = 0; a < azOffsets.Length; a++)
            {
                float ang = sectorAngle + azOffsets[a];
                float cosA = MathF.Cos(ang);
                float sinA = MathF.Sin(ang);

                for (int r = 0; r < radii.Length; r++)
                {
                    float cx = Math.Clamp(obs.Match.SafeRingCenterX + cosA * radii[r], -maxBound, maxBound);
                    float cz = Math.Clamp(obs.Match.SafeRingCenterZ + sinA * radii[r], -maxBound, maxBound);
                    float rdx = cx - obs.Match.SafeRingCenterX;
                    float rdz = cz - obs.Match.SafeRingCenterZ;
                    if (rdx * rdx + rdz * rdz < minFloorRadiusSq)
                    {
                        continue;
                    }

                    if (!TryEvaluateCoverCandidate(
                        in obs, cx, cz, pad, float.PositiveInfinity, eyeOffset, minNy: 0.78f,
                        out _, out float hHere, out float eyeY, out _))
                    {
                        continue;
                    }

                    // Reject perches isolated behind sheer unscalable cliff faces (e.g. tall Desert mesas)
                    float m1x = selfX + (cx - selfX) * 0.35f;
                    float m1z = selfZ + (cz - selfZ) * 0.35f;
                    float m2x = selfX + (cx - selfX) * 0.70f;
                    float m2z = selfZ + (cz - selfZ) * 0.70f;
                    if (obs.World.SampleTerrainNormal(m1x, m1z).Ny < 0.72f ||
                        obs.World.SampleTerrainNormal(m2x, m2z).Ny < 0.72f)
                    {
                        continue;
                    }

                    float toCenterX = obs.Match.SafeRingCenterX - cx;
                    float toCenterZ = obs.Match.SafeRingCenterZ - cz;
                    float len = MathF.Sqrt(toCenterX * toCenterX + toCenterZ * toCenterZ);
                    float inX = len > 1f ? toCenterX / len : -cosA;
                    float inZ = len > 1f ? toCenterZ / len : -sinA;

                    float hInward = obs.World.SampleTerrainHeight(cx + inX * 26f, cz + inZ * 26f);
                    float elevScore = hHere * 2.0f + MathF.Max(0f, hHere - hInward) * 1.1f;
                    if (obs.VisibleContenders.Length > 0 || obs.VisibleOrdnance.Length > 0)
                    {
                        float hazard = AccumulatePointCorridorHazard(in obs, cx, cz, out _, out _);
                        if (hazard > 0f)
                        {
                            elevScore -= 60f * hazard;
                        }
                    }

                    cands[count++] = new OverwatchCandidate
                    {
                        X = cx,
                        Z = cz,
                        EyeY = eyeY,
                        InX = inX,
                        InZ = inZ,
                        ElevScore = elevScore
                    };
                }
            }

            if (count == 0)
            {
                return false;
            }

            // Sort descending by elevation score
            for (int i = 1; i < count; i++)
            {
                var key = cands[i];
                int j = i - 1;
                while (j >= 0 && cands[j].ElevScore < key.ElevScore)
                {
                    cands[j + 1] = cands[j];
                    j--;
                }
                cands[j + 1] = key;
            }

            // Evaluate real interior sightlines on the top 3..4 elevation candidates (bounded <= 8 probes)
            int evalCount = Math.Min(count, 4);
            float bestScore = float.NegativeInfinity;
            int bestIdx = 0;
            ReadOnlySpan<float> watchDists = stackalloc float[] { 90f, 180f };

            for (int i = 0; i < evalCount; i++)
            {
                ref readonly var c = ref cands[i];
                float score = c.ElevScore;

                float sdx = c.X - selfX;
                float sdz = c.Z - selfZ;
                if (sdx * sdx + sdz * sdz <= sensorLimitSq)
                {
                    int clearSightlines = 0;
                    for (int w = 0; w < watchDists.Length; w++)
                    {
                        float wx = c.X + c.InX * watchDists[w];
                        float wz = c.Z + c.InZ * watchDists[w];
                        float wdx = wx - selfX;
                        float wdz = wz - selfZ;
                        float wd2 = wdx * wdx + wdz * wdz;
                        if (wd2 > sensorLimitSq)
                        {
                            float scale = sensorLimit / MathF.Sqrt(wd2);
                            wx = selfX + wdx * scale;
                            wz = selfZ + wdz * scale;
                        }
                        float wy = obs.World.SampleTerrainHeight(wx, wz) + 2.5f;
                        if (obs.World.HasLineOfSight(c.X, c.EyeY, c.Z, wx, wy, wz))
                        {
                            clearSightlines++;
                        }
                    }

                    if (clearSightlines > 0)
                    {
                        score += clearSightlines * 15.0f;
                    }
                    else
                    {
                        // Strongly penalize blind walled craters / alleys with zero interior sightline
                        score -= 25.0f;
                    }
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    bestIdx = i;
                }
            }

            perchX = cands[bestIdx].X;
            perchZ = cands[bestIdx].Z;
            return true;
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

        public static (float X, float Z) EnsureOutsideSafeRing(
            in BotObservation obs,
            float goalX,
            float goalZ,
            float minOuterMarginM = 24f)
        {
            float maxBound = MathF.Max(40f, obs.Match.ArenaHalfExtent - 18f);
            float cx = obs.Match.SafeRingCenterX;
            float cz = obs.Match.SafeRingCenterZ;
            float minR = obs.Match.SafeRingRadius + MathF.Max(0f, minOuterMarginM);

            float dx = goalX - cx;
            float dz = goalZ - cz;
            float d2 = dx * dx + dz * dz;
            if (d2 >= minR * minR)
            {
                return (Math.Clamp(goalX, -maxBound, maxBound), Math.Clamp(goalZ, -maxBound, maxBound));
            }

            float dirX;
            float dirZ;
            if (d2 > 1e-4f)
            {
                float d = MathF.Sqrt(d2);
                dirX = dx / d;
                dirZ = dz / d;
            }
            else
            {
                float sdx = obs.Self.Position.X - cx;
                float sdz = obs.Self.Position.Z - cz;
                float sd2 = sdx * sdx + sdz * sdz;
                if (sd2 > 1e-4f)
                {
                    float sd = MathF.Sqrt(sd2);
                    dirX = sdx / sd;
                    dirZ = sdz / sd;
                }
                else
                {
                    dirX = MathF.Sin(obs.Self.Yaw);
                    dirZ = MathF.Cos(obs.Self.Yaw);
                }
            }

            float outX = Math.Clamp(cx + dirX * minR, -maxBound, maxBound);
            float outZ = Math.Clamp(cz + dirZ * minR, -maxBound, maxBound);
            float pad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 1.4f;
            if (!obs.World.IsPointBlocked(outX, outZ, pad))
            {
                return (outX, outZ);
            }

            float baseAng = MathF.Atan2(dirZ, dirX);
            ReadOnlySpan<float> azSteps = stackalloc float[] { 0.12f, -0.12f, 0.24f, -0.24f, 0.40f, -0.40f };
            for (int rStep = 0; rStep <= 2; rStep++)
            {
                float candR = minR + rStep * 14f;
                for (int a = 0; a < azSteps.Length; a++)
                {
                    float ang = baseAng + azSteps[a];
                    float tx = Math.Clamp(cx + MathF.Cos(ang) * candR, -maxBound, maxBound);
                    float tz = Math.Clamp(cz + MathF.Sin(ang) * candR, -maxBound, maxBound);
                    if (!obs.World.IsPointBlocked(tx, tz, pad))
                    {
                        return (tx, tz);
                    }
                }
            }

            return (outX, outZ);
        }

        public static (float WaypointX, float WaypointZ) ComputeTangentialPerimeterWaypoint(
            in BotObservation obs,
            float goalX,
            float goalZ,
            float minOuterMarginM = 24f,
            float lookaheadM = 38f)
        {
            (float clampedGoalX, float clampedGoalZ) = EnsureOutsideSafeRing(in obs, goalX, goalZ, minOuterMarginM);
            float cx = obs.Match.SafeRingCenterX;
            float cz = obs.Match.SafeRingCenterZ;
            float minR = obs.Match.SafeRingRadius + MathF.Max(0f, minOuterMarginM);
            float maxBound = MathF.Max(40f, obs.Match.ArenaHalfExtent - 18f);

            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float segX = clampedGoalX - selfX;
            float segZ = clampedGoalZ - selfZ;
            float segLenSq = segX * segX + segZ * segZ;
            if (segLenSq < 9f)
            {
                return (clampedGoalX, clampedGoalZ);
            }

            float rsx = selfX - cx;
            float rsz = selfZ - cz;
            float selfR = MathF.Sqrt(rsx * rsx + rsz * rsz);

            float t = Math.Clamp(((cx - selfX) * segX + (cz - selfZ) * segZ) / segLenSq, 0f, 1f);
            float closestX = selfX + segX * t;
            float closestZ = selfZ + segZ * t;
            float closestDistSq = (closestX - cx) * (closestX - cx) + (closestZ - cz) * (closestZ - cz);

            if (selfR >= minR - 2f && closestDistSq >= minR * minR)
            {
                return (clampedGoalX, clampedGoalZ);
            }

            float rgx = clampedGoalX - cx;
            float rgz = clampedGoalZ - cz;
            float goalR = MathF.Sqrt(rgx * rgx + rgz * rgz);

            float selfAng = selfR > 1e-3f ? MathF.Atan2(rsz, rsx) : MathF.Atan2(rgz, rgx);
            float goalAng = goalR > 1e-3f ? MathF.Atan2(rgz, rgx) : selfAng;
            float deltaAng = MatchRules.NormalizeAngle(goalAng - selfAng);
            float sign = deltaAng >= 0f ? 1f : -1f;

            float wpX;
            float wpZ;
            if (selfR > minR + 12f)
            {
                // Far outside perimeter: step along the tangent ray from self to the minR + 0.5m circle
                float tanCircleR = minR + 0.5f;
                float tangentOffset = MathF.Acos(Math.Clamp(tanCircleR / selfR, -1f, 1f));
                float tangentAng = selfAng + sign * tangentOffset;
                float tanX = cx + MathF.Cos(tangentAng) * tanCircleR;
                float tanZ = cz + MathF.Sin(tangentAng) * tanCircleR;
                float toTanX = tanX - selfX;
                float toTanZ = tanZ - selfZ;
                float toTanLen = MathF.Sqrt(toTanX * toTanX + toTanZ * toTanZ);
                float step = MathF.Min(lookaheadM, toTanLen);
                if (toTanLen > 1e-3f)
                {
                    wpX = Math.Clamp(selfX + (toTanX / toTanLen) * step, -maxBound, maxBound);
                    wpZ = Math.Clamp(selfZ + (toTanZ / toTanLen) * step, -maxBound, maxBound);
                }
                else
                {
                    wpX = Math.Clamp(tanX, -maxBound, maxBound);
                    wpZ = Math.Clamp(tanZ, -maxBound, maxBound);
                }
            }
            else
            {
                float targetR = selfR < minR
                    ? MathF.Max(minR, goalR)
                    : MathF.Max(minR, selfR + Math.Clamp(goalR - selfR, -20f, 20f));

                float arcRadius = MathF.Max(minR, selfR);
                float maxArc = MathF.Clamp(lookaheadM / MathF.Max(20f, arcRadius), 0.08f, 0.30f);
                float stepArc = MathF.Min(MathF.Abs(deltaAng), maxArc);
                if (selfR < minR - 2f)
                {
                    stepArc = MathF.Min(stepArc, 0.08f);
                }
                else if (stepArc > 1e-4f)
                {
                    float alpha = MathF.Acos(Math.Clamp(minR / selfR, -1f, 1f));
                    float excessArc = MathF.Max(0f, stepArc - alpha);
                    if (excessArc > 0f && excessArc < MathF.PI * 0.45f)
                    {
                        targetR = MathF.Max(targetR, minR / MathF.Cos(excessArc) + 0.5f);
                    }
                }

                float wpAng = selfAng + sign * stepArc;
                wpX = Math.Clamp(cx + MathF.Cos(wpAng) * targetR, -maxBound, maxBound);
                wpZ = Math.Clamp(cz + MathF.Sin(wpAng) * targetR, -maxBound, maxBound);
            }

            float pad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 1.4f;
            if (!obs.World.IsPointBlocked(wpX, wpZ, pad))
            {
                return (wpX, wpZ);
            }

            float fallbackAng = MathF.Atan2(wpZ - cz, wpX - cx);
            float baseR = MathF.Max(minR, MathF.Sqrt((wpX - cx) * (wpX - cx) + (wpZ - cz) * (wpZ - cz)));
            for (int rStep = 1; rStep <= 3; rStep++)
            {
                float altR = baseR + rStep * 14f;
                float ax = Math.Clamp(cx + MathF.Cos(fallbackAng) * altR, -maxBound, maxBound);
                float az = Math.Clamp(cz + MathF.Sin(fallbackAng) * altR, -maxBound, maxBound);
                if (!obs.World.IsPointBlocked(ax, az, pad))
                {
                    return (ax, az);
                }
            }

            return (wpX, wpZ);
        }

        public static LineOfFireAvoidance ComputeLineOfFireAvoidance(
            in BotObservation obs,
            float goalX,
            float goalZ)
        {
            if (obs.VisibleContenders.Length == 0 && obs.VisibleOrdnance.Length == 0)
            {
                return default;
            }

            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float selfStrength = AccumulatePointCorridorHazard(in obs, selfX, selfZ, out float escX, out float escZ);
            if (selfStrength > 0f)
            {
                return new LineOfFireAvoidance(
                    HasHazard: true,
                    ShouldYield: false,
                    EscapeDirX: escX,
                    EscapeDirZ: escZ,
                    Strength: selfStrength);
            }

            float dx = goalX - selfX;
            float dz = goalZ - selfZ;
            float dist = MathF.Sqrt(dx * dx + dz * dz);
            if (dist >= 2f)
            {
                float probeDist = MathF.Min(dist, 22f);
                float lx = selfX + (dx / dist) * probeDist;
                float lz = selfZ + (dz / dist) * probeDist;
                float lookStrength = AccumulatePointCorridorHazard(in obs, lx, lz, out float lookEscX, out float lookEscZ);
                if (lookStrength > 0f)
                {
                    return new LineOfFireAvoidance(
                        HasHazard: false,
                        ShouldYield: true,
                        EscapeDirX: lookEscX,
                        EscapeDirZ: lookEscZ,
                        Strength: lookStrength);
                }
            }

            return default;
        }

        private static float AccumulatePointCorridorHazard(
            in BotObservation obs,
            float px,
            float pz,
            out float escapeDirX,
            out float escapeDirZ)
        {
            float outDx = px - obs.Match.SafeRingCenterX;
            float outDz = pz - obs.Match.SafeRingCenterZ;
            float outLen = MathF.Sqrt(outDx * outDx + outDz * outDz);
            float outX = outLen > 1e-3f ? outDx / outLen : MathF.Sin(obs.Self.Yaw);
            float outZ = outLen > 1e-3f ? outDz / outLen : MathF.Cos(obs.Self.Yaw);

            float sumX = 0f;
            float sumZ = 0f;
            float maxStrength = 0f;

            // 1. Visible contender active firing cones
            for (int i = 0; i < obs.VisibleContenders.Length; i++)
            {
                ref readonly var c = ref obs.VisibleContenders[i];
                if (!c.IsFiring)
                {
                    continue;
                }
                float aimDx;
                float aimDz;
                if (c.AimPoint != Vector3.Zero)
                {
                    aimDx = c.AimPoint.X - c.Position.X;
                    aimDz = c.AimPoint.Z - c.Position.Z;
                }
                else
                {
                    aimDx = MathF.Sin(c.Yaw);
                    aimDz = MathF.Cos(c.Yaw);
                }

                float aimLenSq = aimDx * aimDx + aimDz * aimDz;
                if (aimLenSq < 1e-4f)
                {
                    aimDx = MathF.Sin(c.Yaw);
                    aimDz = MathF.Cos(c.Yaw);
                }
                else
                {
                    float invAimLen = 1f / MathF.Sqrt(aimLenSq);
                    aimDx *= invAimLen;
                    aimDz *= invAimLen;
                }

                float toPx = px - c.Position.X;
                float toPz = pz - c.Position.Z;
                float along = toPx * aimDx + toPz * aimDz;
                if (along < 0f || along > 215f)
                {
                    continue;
                }

                float perpBaseX = -aimDz;
                float perpBaseZ = aimDx;
                float perpSigned = toPx * perpBaseX + toPz * perpBaseZ;
                float perpDist = MathF.Abs(perpSigned);
                float coneHalfW = 10f + along * 0.22f;
                if (perpDist < coneHalfW)
                {
                    float strength = 1.5f * (1f - perpDist / coneHalfW);
                    float sideSign = perpDist >= 1.0f
                        ? (perpSigned >= 0f ? 1f : -1f)
                        : ((perpBaseX * outX + perpBaseZ * outZ) >= 0f ? 1f : -1f);
                    AddBiasedEscape(perpBaseX * sideSign, perpBaseZ * sideSign, outX, outZ, strength, ref sumX, ref sumZ, ref maxStrength);
                }
            }

            // 2. Active duel corridors between opposing visible contenders
            for (int i = 0; i < obs.VisibleContenders.Length; i++)
            {
                ref readonly var a = ref obs.VisibleContenders[i];
                for (int j = i + 1; j < obs.VisibleContenders.Length; j++)
                {
                    ref readonly var b = ref obs.VisibleContenders[j];
                    if (a.SquadId == b.SquadId || (!a.IsFiring && !b.IsFiring))
                    {
                        continue;
                    }

                    float segX = b.Position.X - a.Position.X;
                    float segZ = b.Position.Z - a.Position.Z;
                    float segLenSq = segX * segX + segZ * segZ;
                    if (segLenSq <= 4f || segLenSq > 220f * 220f)
                    {
                        continue;
                    }

                    float t = Math.Clamp(((px - a.Position.X) * segX + (pz - a.Position.Z) * segZ) / segLenSq, 0f, 1f);
                    float cx = a.Position.X + segX * t;
                    float cz = a.Position.Z + segZ * t;
                    float offX = px - cx;
                    float offZ = pz - cz;
                    float dist = MathF.Sqrt(offX * offX + offZ * offZ);
                    bool activeFire = a.IsFiring || b.IsFiring;
                    float corridorHalfW = activeFire ? 18f : 12f;
                    if (dist < corridorHalfW)
                    {
                        float strength = (activeFire ? 1.4f : 0.9f) * (1f - dist / corridorHalfW);
                        float invSegLen = 1f / MathF.Sqrt(segLenSq);
                        float perpBaseX = -segZ * invSegLen;
                        float perpBaseZ = segX * invSegLen;
                        float sideSign = dist >= 1.0f
                            ? ((offX * perpBaseX + offZ * perpBaseZ) >= 0f ? 1f : -1f)
                            : ((perpBaseX * outX + perpBaseZ * outZ) >= 0f ? 1f : -1f);
                        AddBiasedEscape(perpBaseX * sideSign, perpBaseZ * sideSign, outX, outZ, strength, ref sumX, ref sumZ, ref maxStrength);
                    }
                }
            }

            // 3. Visible ordnance trajectories
            for (int i = 0; i < obs.VisibleOrdnance.Length; i++)
            {
                ref readonly var ord = ref obs.VisibleOrdnance[i];
                if (!ord.IsHostile && !ord.IsTargetingSelf)
                {
                    continue;
                }

                float toPx = px - ord.Position.X;
                float toPz = pz - ord.Position.Z;
                float vXzSq = ord.Velocity.X * ord.Velocity.X + ord.Velocity.Z * ord.Velocity.Z;
                if (vXzSq < 4f)
                {
                    if (ord.ThreatRadius > 0f)
                    {
                        float d2 = toPx * toPx + toPz * toPz;
                        float hazardR = MathF.Max(ord.ThreatRadius, 4f) + 8f;
                        if (d2 < hazardR * hazardR)
                        {
                            float d = MathF.Sqrt(d2);
                            float strength = 1.6f * (1f - d / hazardR);
                            float ax = d > 1e-3f ? toPx / d : outX;
                            float az = d > 1e-3f ? toPz / d : outZ;
                            AddBiasedEscape(ax, az, outX, outZ, strength, ref sumX, ref sumZ, ref maxStrength);
                        }
                    }
                    continue;
                }

                float tCpa = (toPx * ord.Velocity.X + toPz * ord.Velocity.Z) / vXzSq;
                if (tCpa < 0f || tCpa > 1.8f)
                {
                    continue;
                }

                float cpaX = toPx - ord.Velocity.X * tCpa;
                float cpaZ = toPz - ord.Velocity.Z * tCpa;
                float cpaDist = MathF.Sqrt(cpaX * cpaX + cpaZ * cpaZ);
                float ordHazardR = MathF.Max(ord.ThreatRadius, 4f) + 10f;
                if (cpaDist < ordHazardR)
                {
                    float strength = 2.0f * (1f - cpaDist / ordHazardR);
                    float invV = 1f / MathF.Sqrt(vXzSq);
                    float perpBaseX = -ord.Velocity.Z * invV;
                    float perpBaseZ = ord.Velocity.X * invV;
                    float sideSign = cpaDist >= 1.0f
                        ? ((cpaX * perpBaseX + cpaZ * perpBaseZ) >= 0f ? 1f : -1f)
                        : ((perpBaseX * outX + perpBaseZ * outZ) >= 0f ? 1f : -1f);
                    AddBiasedEscape(perpBaseX * sideSign, perpBaseZ * sideSign, outX, outZ, strength, ref sumX, ref sumZ, ref maxStrength);
                }
            }

            float sumLenSq = sumX * sumX + sumZ * sumZ;
            if (sumLenSq > 1e-4f)
            {
                float inv = 1f / MathF.Sqrt(sumLenSq);
                escapeDirX = sumX * inv;
                escapeDirZ = sumZ * inv;
            }
            else
            {
                escapeDirX = outX;
                escapeDirZ = outZ;
            }

            return maxStrength;

            static void AddBiasedEscape(
                float perpX,
                float perpZ,
                float outX,
                float outZ,
                float strength,
                ref float sumX,
                ref float sumZ,
                ref float maxStrength)
            {
                float bx = perpX * 0.88f + outX * 0.35f;
                float bz = perpZ * 0.88f + outZ * 0.35f;
                float bLenSq = bx * bx + bz * bz;
                if (bLenSq > 1e-4f)
                {
                    float inv = 1f / MathF.Sqrt(bLenSq);
                    bx *= inv;
                    bz *= inv;
                }
                else
                {
                    bx = outX;
                    bz = outZ;
                }

                sumX += bx * strength;
                sumZ += bz * strength;
                if (strength > maxStrength)
                {
                    maxStrength = strength;
                }
            }
        }
    }
}
