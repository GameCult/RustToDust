using System;
using System.Numerics;
using RustToDust.ArenaBots.Common;
using RustToDust.Core;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBots.Brains
{
    [BotMetadata(Architecture = "legacy", Strategy = "heuristic_tuned", IsFrozenAnchor = true)]
    public sealed class SimpleTunedBotBrain : IBotBrain
    {
        private readonly BotNavigationController _nav = new();
        private float _strafeSign = 1f;
        private float _strafeFlipTimer;
        private bool _thermalHold;

        public string Id => "simple_tuned";

        public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind)
        {
            _nav.Reset(slotId);
            _strafeSign = (slotId & 1) == 0 ? 1f : -1f;
            _strafeFlipTimer = 1.8f + (slotId % 3) * 0.45f;
            _thermalHold = false;
        }

        public BotDecision Decide(in BotObservation obs)
        {
            _nav.BeginTick(in obs);

            if (obs.Self.InDropPod)
            {
                return BotNavigationController.DecideDropPod(in obs, chassisBias: 0.45f);
            }

            float dt = obs.Match.Dt;

            _strafeFlipTimer -= dt;
            if (_strafeFlipTimer <= 0f)
            {
                _strafeSign = -_strafeSign;
                _strafeFlipTimer = 2.2f;
            }

            // 1. Cargo upgrade equipping (prioritize filling empty weapon hardpoints first, then best upgrade)
            var (equipCargoIndex, equipHardpointId) = SelectCargoEquip(in obs);

            // 2. Thermal hysteresis so weapons stay on the Aetheria plateau instead of zeroing out
            if (obs.Self.MaxThermalRatio >= 0.92f)
            {
                _thermalHold = true;
            }
            else if (obs.Self.MaxThermalRatio <= 0.76f)
            {
                _thermalHold = false;
            }

            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float dxRing = selfX - obs.Match.SafeRingCenterX;
            float dzRing = selfZ - obs.Match.SafeRingCenterZ;
            float distFromRingCenter = MathF.Sqrt(dxRing * dxRing + dzRing * dzRing);
            float ringMargin = obs.Match.SafeRingRadius - distFromRingCenter;
            float safeLimit = MathF.Max(32f, obs.Match.SafeRingRadius - 32f);
            bool outsideSafeRing = distFromRingCenter > safeLimit;
            bool urgentRingEscape = RingRisk.ComputeEscapeUrgency(in obs, ringMargin, 32f) >= 1.10f;

            // 3. Target selection (contenders prioritized by finishability, distance, and Trios focus fire)
            float maxWeaponRange = ComputeEffectiveMaxWeaponRange(obs.Mounted);
            BotVisibleContender? bestContender = SelectBestContender(in obs, maxWeaponRange, out float targetDist);
            BotVisibleSpectator? bestSpectator = null;
            if (!bestContender.HasValue)
            {
                bestSpectator = SelectThreatSpectator(in obs, maxWeaponRange);
            }

            // 4. Scavenging selection (aggressive when in starter/low firepower or clear chassis upgrade)
            bool interactPickup = false;
            int? preferredSwapDropId = null;
            int? chasedDropId = null;
            float goalX = obs.Match.SafeRingCenterX;
            float goalZ = obs.Match.SafeRingCenterZ;
            bool hasGoal = outsideSafeRing;

            if (!urgentRingEscape && _nav.ScavengeCooldown <= 0f)
            {
                bool needsGear = string.Equals(obs.Self.Chassis.Id, "jackal", StringComparison.OrdinalIgnoreCase) ||
                                 CountOperationalWeapons(obs.Mounted) < 2;
                float scavengeRadius = needsGear
                    ? (obs.Match.MapKind == ArenaMapKind.Sion ? 330f : 270f)
                    : 145f;
                int currentScore = Catalog.GetChassisUpgradeScore(obs.Self.Chassis);
                float selfHpRatio = obs.Self.MaxCoreHp > 0f ? Math.Clamp(obs.Self.CoreHp / obs.Self.MaxCoreHp, 0f, 1f) : 1f;
                float selfDurability = 0.60f * selfHpRatio + 0.40f * obs.Self.TotalArmorRatio;
                float bestDropScore = float.PositiveInfinity;
                float bestDropDistSq = float.PositiveInfinity;
                BotVisibleDrop? bestDrop = null;

                for (int i = 0; i < obs.VisibleDrops.Length; i++)
                {
                    ref readonly var drop = ref obs.VisibleDrops[i];
                    if (_nav.IsDropIgnored(drop.DropId))
                    {
                        continue;
                    }
                    if (drop.Chassis is not null && drop.ChassisUpgradeScore <= currentScore)
                    {
                        continue;
                    }
                    if (drop.Module is not null && !IsDropModuleUseful(in obs, drop.Module))
                    {
                        continue;
                    }
                    if (drop.RepairKind != FieldRepairKind.None)
                    {
                        if (selfDurability >= 0.92f)
                        {
                            continue;
                        }
                        if (drop.RepairKind == FieldRepairKind.SlowPatch &&
                            obs.Self.ActiveHoTRemainingSec > 2.5f &&
                            selfDurability >= 0.65f)
                        {
                            continue;
                        }
                    }
                    if (obs.Match.MapKind == ArenaMapKind.Sion)
                    {
                        float dropCenterDx = drop.X - obs.Match.SafeRingCenterX;
                        float dropCenterDz = drop.Z - obs.Match.SafeRingCenterZ;
                        float dropCenterR2 = dropCenterDx * dropCenterDx + dropCenterDz * dropCenterDz;
                        if (drop.Chassis is null && !drop.IsContested && distFromRingCenter > 280f && dropCenterR2 > (distFromRingCenter + 20f) * (distFromRingCenter + 20f))
                        {
                            continue;
                        }
                    }
                    if (obs.World.IsPointBlocked(drop.X, drop.Z, 1.2f))
                    {
                        continue;
                    }
                    bool isChassisUpgrade = drop.Chassis is not null;
                    bool isCriticalRepair = drop.RepairKind == FieldRepairKind.InstantCoreKit;
                    float rawDropUtility = isChassisUpgrade
                        ? Math.Clamp(0.65f + (drop.ChassisUpgradeScore - currentScore) * 0.16f, 0.70f, 2.20f)
                        : (isCriticalRepair ? Math.Clamp((1f - selfDurability) * 3.2f, 0.60f, 2.40f) : 1.0f);
                    if (RingRisk.DiscountDropUtility(in obs, drop.X, drop.Z, rawDropUtility, isChassisUpgrade, isCriticalRepair) <= 0f)
                    {
                        continue;
                    }

                    float ddx = drop.X - selfX;
                    float ddz = drop.Z - selfZ;
                    float d2 = ddx * ddx + ddz * ddz;
                    bool contestedOverride = drop.IsContested && selfDurability >= 0.65f;
                    if (!contestedOverride && d2 > scavengeRadius * scavengeRadius)
                    {
                        continue;
                    }

                    float dist = MathF.Sqrt(d2);
                    float weight = drop.RepairKind == FieldRepairKind.InstantCoreKit
                        ? 0.38f
                        : drop.RepairKind == FieldRepairKind.SlowPatch
                            ? 0.62f
                            : (drop.Chassis is not null ? 0.40f : 0.72f);
                    if (drop.IsContested)
                    {
                        weight *= 0.80f;
                    }
                    float score = dist * weight;
                    if (score < bestDropScore)
                    {
                        bestDropScore = score;
                        bestDropDistSq = d2;
                        bestDrop = drop;
                    }
                }

                if (bestDrop.HasValue)
                {
                    var dropVal = bestDrop.Value;
                    bool shouldPursue = !bestContender.HasValue ||
                                        (dropVal.RepairKind != FieldRepairKind.None && selfDurability < 0.72f && (bestDropDistSq < 65f * 65f || targetDist > 45f)) ||
                                        (needsGear && targetDist > 55f) ||
                                        targetDist > 95f;
                    if (shouldPursue)
                    {
                        goalX = dropVal.X;
                        goalZ = dropVal.Z;
                        hasGoal = true;
                        chasedDropId = dropVal.DropId;
                    }

                    if (bestDropDistSq <= 7.0f * 7.0f)
                    {
                        interactPickup = true;
                        preferredSwapDropId = dropVal.DropId;
                        _nav.SetScavengeCooldown(2.0f);
                    }
                }
            }

            // 5. Combat positioning & ordnance evasion
            Vector3 eyePos = new(selfX, MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis), selfZ);
            float aimX = selfX + MathF.Sin(obs.Self.Yaw) * 40f;
            float aimY = eyePos.Y;
            float aimZ = selfZ + MathF.Cos(obs.Self.Yaw) * 40f;
            bool wantFire = false;
            int? diagTargetId = null;

            bool dodgeTriggered = TryComputeOrdnanceDodge(in obs, out float dodgeX, out float dodgeZ);

            if (bestContender.HasValue)
            {
                var foe = bestContender.Value;
                diagTargetId = foe.SlotId;

                float projSpeed = SelectPrimaryProjectileSpeed(obs.Mounted, targetDist);
                Vector3 intercept = SolveBallisticIntercept(eyePos, foe.AimPosition, foe.Velocity, projSpeed);
                aimX = intercept.X;
                aimY = intercept.Y;
                aimZ = intercept.Z;

                Vector3 aimDelta = intercept - eyePos;
                float pitchDeg = MatchRules.ComputeLocalPitchDeg(aimDelta, obs.Self.Rotation);
                bool hasInArcWeapon = HasReadyWeaponInPitchArc(obs.Mounted, pitchDeg, targetDist);
                bool killPush = foe.CoreHpRatio < 0.25f;
                bool heatOk = !_thermalHold || killPush;

                wantFire = hasInArcWeapon &&
                           heatOk &&
                           targetDist <= maxWeaponRange * 1.05f &&
                           obs.World.HasLineOfSight(eyePos.X, eyePos.Y, eyePos.Z, foe.AimPosition.X, foe.AimPosition.Y, foe.AimPosition.Z);

                if (!hasGoal)
                {
                    if (dodgeTriggered)
                    {
                        goalX = selfX + dodgeX * 36f;
                        goalZ = selfZ + dodgeZ * 36f;
                        hasGoal = true;
                    }
                    else
                    {
                        float preferredRange = ComputePreferredCombatRange(in obs, maxWeaponRange, pitchDeg);
                        float toSelfX = selfX - foe.Position.X;
                        float toSelfZ = selfZ - foe.Position.Z;
                        float baseAngle = MathF.Atan2(toSelfZ, toSelfX);
                        float strafeOffset = targetDist <= preferredRange * 1.15f ? 0.62f * _strafeSign : 0.24f * _strafeSign;
                        float candAngle = baseAngle + strafeOffset;
                        float candX = foe.Position.X + MathF.Cos(candAngle) * preferredRange;
                        float candZ = foe.Position.Z + MathF.Sin(candAngle) * preferredRange;

                        if (obs.World.IsPointBlocked(candX, candZ, 2.5f) ||
                            obs.World.SampleTerrainNormal(candX, candZ).Ny < 0.74f)
                        {
                            candAngle = baseAngle - strafeOffset;
                            candX = foe.Position.X + MathF.Cos(candAngle) * preferredRange;
                            candZ = foe.Position.Z + MathF.Sin(candAngle) * preferredRange;
                        }

                        goalX = candX;
                        goalZ = candZ;
                        hasGoal = true;
                    }
                }
            }
            else if (bestSpectator.HasValue)
            {
                var spec = bestSpectator.Value;
                float specDist = Vector3.Distance(obs.Self.Position, spec.Position);
                float projSpeed = SelectPrimaryProjectileSpeed(obs.Mounted, specDist);
                Vector3 intercept = SolveBallisticIntercept(eyePos, spec.AimPosition, spec.Velocity, projSpeed);
                aimX = intercept.X;
                aimY = intercept.Y;
                aimZ = intercept.Z;

                float pitchDeg = MatchRules.ComputeLocalPitchDeg(intercept - eyePos, obs.Self.Rotation);
                wantFire = !_thermalHold &&
                           HasReadyWeaponInPitchArc(obs.Mounted, pitchDeg, specDist) &&
                           specDist <= maxWeaponRange &&
                           obs.World.HasLineOfSight(eyePos.X, eyePos.Y, eyePos.Z, spec.AimPosition.X, spec.AimPosition.Y, spec.AimPosition.Z);

                if (!hasGoal && dodgeTriggered)
                {
                    goalX = selfX + dodgeX * 32f;
                    goalZ = selfZ + dodgeZ * 32f;
                    hasGoal = true;
                }
            }
            else if (dodgeTriggered && !hasGoal)
            {
                goalX = selfX + dodgeX * 36f;
                goalZ = selfZ + dodgeZ * 36f;
                hasGoal = true;
            }

            // 6. Out-of-combat search: gunfire pings, fresh radar ghosts, Trios squad cohesion, or center patrol
            if (!hasGoal)
            {
                if (obs.GunfirePings.Length > 0)
                {
                    goalX = obs.GunfirePings[0].X;
                    goalZ = obs.GunfirePings[0].Z;
                    hasGoal = true;
                }
                else if (obs.RadarGhosts.Length > 0)
                {
                    float bestGhostSq = 400f * 400f;
                    for (int g = 0; g < obs.RadarGhosts.Length; g++)
                    {
                        ref readonly var ghost = ref obs.RadarGhosts[g];
                        if (ghost.IsSpectator || ghost.LastSeenAge > 5.0f)
                        {
                            continue;
                        }
                        float gdx = ghost.LastSeenX - selfX;
                        float gdz = ghost.LastSeenZ - selfZ;
                        float gd2 = gdx * gdx + gdz * gdz;
                        if (gd2 < bestGhostSq && gd2 > 12f * 12f)
                        {
                            bestGhostSq = gd2;
                            goalX = ghost.LastSeenX;
                            goalZ = ghost.LastSeenZ;
                            hasGoal = true;
                        }
                    }
                }
            }

            if (!hasGoal && obs.Self.SquadSize > 1)
            {
                if (TryComputeTriosCohesionGoal(in obs, out float allyGoalX, out float allyGoalZ))
                {
                    goalX = allyGoalX;
                    goalZ = allyGoalZ;
                    hasGoal = true;
                }
            }

            if (!hasGoal)
            {
                if (obs.Match.MapKind == ArenaMapKind.Sion && distFromRingCenter > 380f)
                {
                    goalX = obs.Match.SafeRingCenterX;
                    goalZ = obs.Match.SafeRingCenterZ;
                }
                else
                {
                    float rCap = obs.Match.MapKind == ArenaMapKind.Sion
                        ? MathF.Min(safeLimit * 0.65f, 340f)
                        : MathF.Min(safeLimit * 0.88f, 460f);
                    float sweep = 0.32f + 0.68f * (0.5f + 0.5f * MathF.Sin(obs.Match.MatchTime * 0.24f + obs.Self.SlotId * 1.1f));
                    float maxPatrolR = rCap * sweep;
                    float angle = obs.Self.SlotId * 1.05f + obs.Match.MatchTime * 0.28f;
                    for (int k = 0; k < 4; k++)
                    {
                        float candAng = angle + k * 0.5f;
                        goalX = obs.Match.SafeRingCenterX + MathF.Cos(candAng) * maxPatrolR;
                        goalZ = obs.Match.SafeRingCenterZ + MathF.Sin(candAng) * maxPatrolR;
                        if (!obs.World.IsPointBlocked(goalX, goalZ, 4f))
                        {
                            break;
                        }
                    }
                }
            }

            bool ringGoal = outsideSafeRing && !chasedDropId.HasValue;
            if (!ringGoal && !chasedDropId.HasValue)
            {
                RingRisk.ClampDriftGoal(in obs, ref goalX, ref goalZ);
            }

            // Look toward threat/ghost when detected without active visible target
            if (!bestContender.HasValue && !bestSpectator.HasValue)
            {
                if (obs.Self.DetectedByCount > 0 && obs.GunfirePings.Length > 0)
                {
                    aimX = obs.GunfirePings[0].X;
                    aimZ = obs.GunfirePings[0].Z;
                    aimY = obs.World.SampleTerrainHeight(aimX, aimZ) + 2.0f;
                }
                else
                {
                    float lookDx = goalX - selfX;
                    float lookDz = goalZ - selfZ;
                    float lookLen = MathF.Sqrt(lookDx * lookDx + lookDz * lookDz);
                    if (lookLen > 2f)
                    {
                        aimX = selfX + (lookDx / lookLen) * 50f;
                        aimZ = selfZ + (lookDz / lookLen) * 50f;
                    }
                }
            }

            _nav.TrackChasedDrop(chasedDropId, dt);

            // 7. Shared locomotion, NavField route waypoints, obstacle avoidance, stuck recovery & VTOL hover
            SteeringOutput steering = _nav.SteerTowardGoal(
                in obs,
                goalX,
                goalZ,
                bestContender.HasValue,
                aimX,
                aimZ,
                chasedDropId,
                slowApproach: chasedDropId.HasValue || !bestContender.HasValue,
                ringGoal: ringGoal);

            return new BotDecision(
                Throttle: steering.Throttle,
                Steer: steering.Steer,
                AimWorldX: aimX,
                AimWorldZ: aimZ,
                Fire: wantFire,
                Brake: false,
                AimWorldY: aimY,
                VerticalThrottle: steering.VerticalThrottle,
                InteractPickup: interactPickup,
                PreferredSwapDropId: preferredSwapDropId,
                EquipCargoIndex: equipCargoIndex,
                EquipHardpointId: equipHardpointId,
                ExtraSpreadRad: 0f,
                DiagnosticTargetContenderId: diagTargetId);
        }

        private static (int? CargoIndex, string? HardpointId) SelectCargoEquip(in BotObservation obs)
        {
            if (obs.Cargo.Length == 0)
            {
                return (null, null);
            }

            var hps = obs.Self.Chassis.Hardpoints;
            // Pass 1: fill any empty compatible hardpoint (weapons first)
            for (int c = obs.Cargo.Length - 1; c >= 0; c--)
            {
                var item = obs.Cargo[c];
                for (int h = 0; h < hps.Length; h++)
                {
                    var hp = hps[h];
                    if (!ChassisGrid.CanFit(hp, item))
                    {
                        continue;
                    }
                    if (FindMountedSpec(obs.Mounted, hp.Id) is null)
                    {
                        return (c, hp.Id);
                    }
                }
            }

            // Pass 2: replace strictly inferior mounted modules
            for (int c = obs.Cargo.Length - 1; c >= 0; c--)
            {
                var item = obs.Cargo[c];
                for (int h = 0; h < hps.Length; h++)
                {
                    var hp = hps[h];
                    if (!ChassisGrid.CanFit(hp, item))
                    {
                        continue;
                    }
                    var mounted = FindMountedSpec(obs.Mounted, hp.Id);
                    if (mounted is not null && MatchRules.IsBetterModule(item, mounted))
                    {
                        return (c, hp.Id);
                    }
                }
            }

            return (null, null);
        }

        private static bool IsDropModuleUseful(in BotObservation obs, ModuleSpec candidate)
        {
            var hps = obs.Self.Chassis.Hardpoints;
            for (int h = 0; h < hps.Length; h++)
            {
                var hp = hps[h];
                if (!ChassisGrid.CanFit(hp, candidate))
                {
                    continue;
                }
                var mounted = FindMountedSpec(obs.Mounted, hp.Id);
                if (mounted is null || MatchRules.IsBetterModule(candidate, mounted))
                {
                    return true;
                }
            }
            return false;
        }

        private static ModuleSpec? FindMountedSpec(ReadOnlySpan<BotMountedSlot> mounted, string hardpointId)
        {
            for (int i = 0; i < mounted.Length; i++)
            {
                if (string.Equals(mounted[i].HardpointId, hardpointId, StringComparison.Ordinal))
                {
                    return mounted[i].Spec;
                }
            }
            return null;
        }

        private static int CountOperationalWeapons(ReadOnlySpan<BotMountedSlot> mounted)
        {
            int count = 0;
            for (int i = 0; i < mounted.Length; i++)
            {
                if (mounted[i].IsOperational && mounted[i].Spec.Kind == HardpointKind.Weapon)
                {
                    count++;
                }
            }
            return count;
        }

        private static float ComputeEffectiveMaxWeaponRange(ReadOnlySpan<BotMountedSlot> mounted)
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

        private static BotVisibleContender? SelectBestContender(
            in BotObservation obs,
            float maxWeaponRange,
            out float selectedDist)
        {
            BotVisibleContender? best = null;
            float bestScore = float.PositiveInfinity;
            selectedDist = float.PositiveInfinity;
            float maxConsiderDist = MathF.Max(320f, maxWeaponRange * 1.25f);

            for (int i = 0; i < obs.VisibleContenders.Length; i++)
            {
                ref readonly var foe = ref obs.VisibleContenders[i];
                float dist = Vector3.Distance(obs.Self.Position, foe.Position);
                if (dist > maxConsiderDist)
                {
                    continue;
                }

                float healthFactor = 0.45f + 0.55f * (0.65f * foe.CoreHpRatio + 0.35f * foe.TotalArmorRatio);
                float rangePenalty = dist > maxWeaponRange ? 1.55f : 1.0f;
                float focusBonus = 1.0f;
                if (obs.Self.SquadSize > 1)
                {
                    for (int a = 0; a < obs.Allies.Length; a++)
                    {
                        if (obs.Allies[a].TargetContenderId == foe.SlotId)
                        {
                            focusBonus = 0.72f;
                            break;
                        }
                    }
                }

                float score = dist * healthFactor * rangePenalty * focusBonus;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = foe;
                    selectedDist = dist;
                }
            }

            return best;
        }

        private static BotVisibleSpectator? SelectThreatSpectator(in BotObservation obs, float maxWeaponRange)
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

        private static float SelectPrimaryProjectileSpeed(ReadOnlySpan<BotMountedSlot> mounted, float targetDist)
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

        private static Vector3 SolveBallisticIntercept(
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

        private static bool HasReadyWeaponInPitchArc(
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

        private static float ComputePreferredCombatRange(in BotObservation obs, float maxWeaponRange, float pitchDeg)
        {
            if (obs.Self.AllWeaponsOutOfArc)
            {
                // If target is above pitch arc (e.g. overhead VTOL), open distance to flatten angle
                return pitchDeg > 18f ? MathF.Min(maxWeaponRange * 0.78f, 130f) : 58f;
            }
            float selfCoreRatio = obs.Self.MaxCoreHp > 0f ? obs.Self.CoreHp / obs.Self.MaxCoreHp : 1f;
            if (obs.Self.DetectedByCount >= 2 || selfCoreRatio < 0.62f || obs.Self.TotalArmorRatio < 0.45f)
            {
                // Kite & stand off at medium-long range where exact ballistic lead beats inaccurate brawl spray
                return Math.Clamp(maxWeaponRange * 0.76f, 88f, 150f);
            }
            return Math.Clamp(maxWeaponRange * 0.58f, 68f, 112f);
        }

        private static bool TryComputeOrdnanceDodge(in BotObservation obs, out float dodgeX, out float dodgeZ)
        {
            dodgeX = 0f;
            dodgeZ = 0f;
            float bestThreatDistSq = 55f * 55f;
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

                // Check if projectile is actually heading toward us
                float dot = (toSelf.X * vx + toSelf.Z * vz) / MathF.Sqrt(d2 * vLenSq);
                if (dot < 0.65f)
                {
                    continue;
                }

                float invLen = 1f / MathF.Sqrt(vLenSq);
                float perpX = -vz * invLen;
                float perpZ = vx * invLen;
                // Choose side away from the ray offset
                float side = (toSelf.X * perpX + toSelf.Z * perpZ) >= 0f ? 1f : -1f;
                dodgeX = perpX * side;
                dodgeZ = perpZ * side;
                bestThreatDistSq = d2;
                found = true;
            }

            return found;
        }

        private static bool TryComputeTriosCohesionGoal(in BotObservation obs, out float goalX, out float goalZ)
        {
            goalX = 0f;
            goalZ = 0f;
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

            if (!anchor.HasValue)
            {
                return false;
            }

            if (bestDistSq > 65f * 65f)
            {
                goalX = anchor.Value.Position.X;
                goalZ = anchor.Value.Position.Z;
                return true;
            }

            return false;
        }
    }
}
