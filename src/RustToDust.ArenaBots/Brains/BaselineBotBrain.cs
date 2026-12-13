using System;
using System.Numerics;
using RustToDust.ArenaBots.Common;
using RustToDust.Core;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBots.Brains
{
    public sealed class BaselineBotBrain : IBotBrain
    {
        private readonly bool _disableScavenging;
        private readonly BotNavigationController _nav = new();
        private PhysicalAimTracker _aimTracker;
        private string? _lastChassisId;
        private bool _aimInitialized;
        private byte _hotGroupMask;

        public BaselineBotBrain(bool disableScavenging = false)
        {
            _disableScavenging = disableScavenging;
        }

        public string Id => "v0_baseline";

        public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind)
        {
            _nav.Reset(slotId);
            _aimTracker.Reset(0f);
            _lastChassisId = null;
            _aimInitialized = false;
            _hotGroupMask = 0;
        }

        public BotDecision Decide(in BotObservation obs)
        {
            bool chassisChanged = !string.Equals(_lastChassisId, obs.Self.Chassis.Id, StringComparison.Ordinal);
            bool poseJump = _nav.BeginTick(in obs);

            if (!_aimInitialized || obs.Self.InDropPod || poseJump || chassisChanged)
            {
                _aimTracker.Reset(obs.Self.Yaw);
                _aimInitialized = true;
                _lastChassisId = obs.Self.Chassis.Id;
            }

            if (obs.Self.InDropPod)
            {
                return BotNavigationController.DecideDropPod(in obs, chassisBias: 0.45f);
            }

            float dt = obs.Match.Dt;

            int? equipCargoIndex = null;
            string? equipHardpointId = null;
            if (obs.Cargo.Length > 0)
            {
                var hps = obs.Self.Chassis.Hardpoints;
                for (int c = obs.Cargo.Length - 1; c >= 0 && equipCargoIndex is null; c--)
                {
                    var item = obs.Cargo[c];
                    for (int h = 0; h < hps.Length; h++)
                    {
                        var hp = hps[h];
                        if (!ChassisGrid.CanFit(hp, item))
                        {
                            continue;
                        }

                        ModuleSpec? mountedSpec = FindMountedSpec(obs.Mounted, hp.Id);
                        if (mountedSpec is null || MatchRules.IsBetterModule(item, mountedSpec))
                        {
                            equipCargoIndex = c;
                            equipHardpointId = hp.Id;
                            break;
                        }
                    }
                }
            }

            float safeLimit = MathF.Max(30f, obs.Match.SafeRingRadius - 25f);
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float ringDx = selfX - obs.Match.SafeRingCenterX;
            float ringDz = selfZ - obs.Match.SafeRingCenterZ;
            float distFromCenter = MathF.Sqrt(ringDx * ringDx + ringDz * ringDz);
            float ringMargin = obs.Match.SafeRingRadius - distFromCenter;
            bool outsideSafeRing = distFromCenter > safeLimit;
            bool urgentRingEscape = RingRisk.ComputeEscapeUrgency(in obs, ringMargin, 25f) >= 1.10f;
            float goalX = obs.Match.SafeRingCenterX;
            float goalZ = obs.Match.SafeRingCenterZ;
            bool hasGoal = outsideSafeRing;

            BotVisibleContender? target = null;
            float bestEnemyDistSq = 320f * 320f;
            for (int i = 0; i < obs.VisibleContenders.Length; i++)
            {
                ref readonly var other = ref obs.VisibleContenders[i];
                float dx = other.Position.X - selfX;
                float dz = other.Position.Z - selfZ;
                float d2 = dx * dx + dz * dz;
                if (d2 < bestEnemyDistSq)
                {
                    bestEnemyDistSq = d2;
                    target = other;
                }
            }

            bool interactPickup = false;
            int? preferredSwapDropId = null;
            int? chasedDropId = null;
            bool inStarter = string.Equals(obs.Self.Chassis.Id, "jackal", StringComparison.OrdinalIgnoreCase);

            if (!urgentRingEscape && !_disableScavenging && _nav.ScavengeCooldown <= 0f)
            {
                float scavengeRadius = (inStarter || CountMountedWeapons(obs.Mounted) < 2)
                    ? (obs.Match.MapKind == ArenaMapKind.Sion ? 340f : 260f)
                    : 140f;
                float scavengeRadiusSq = scavengeRadius * scavengeRadius;
                int currentUpgradeScore = Catalog.GetChassisUpgradeScore(obs.Self.Chassis);
                float selfHpRatio = obs.Self.MaxCoreHp > 0f ? obs.Self.CoreHp / obs.Self.MaxCoreHp : 1f;
                float selfDurability = 0.60f * selfHpRatio + 0.40f * obs.Self.TotalArmorRatio;

                BotVisibleDrop? bestDrop = null;
                float bestDropScore = float.PositiveInfinity;
                float bestDropDistSq = float.PositiveInfinity;

                for (int d = 0; d < obs.VisibleDrops.Length; d++)
                {
                    ref readonly var drop = ref obs.VisibleDrops[d];
                    if (_nav.IsDropIgnored(drop.DropId))
                    {
                        continue;
                    }
                    if (drop.Chassis is not null && drop.ChassisUpgradeScore <= currentUpgradeScore)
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
                        if (obs.World.IsPointBlocked(drop.X, drop.Z, 1.0f))
                        {
                            continue;
                        }
                        // Funnel inward on Sion: avoid chasing far-out perimeter drops when already outside central district
                        float dropRingDx = drop.X - obs.Match.SafeRingCenterX;
                        float dropRingDz = drop.Z - obs.Match.SafeRingCenterZ;
                        float dropR2 = dropRingDx * dropRingDx + dropRingDz * dropRingDz;
                        if (drop.Chassis is null && !drop.IsContested && distFromCenter > 300f && dropR2 > (distFromCenter + 25f) * (distFromCenter + 25f))
                        {
                            continue;
                        }
                    }
                    bool isChassisUpgrade = drop.Chassis is not null;
                    bool isCriticalRepair = drop.RepairKind == FieldRepairKind.InstantCoreKit;
                    float rawDropUtility = isChassisUpgrade
                        ? Math.Clamp(0.65f + (drop.ChassisUpgradeScore - currentUpgradeScore) * 0.16f, 0.70f, 2.20f)
                        : (isCriticalRepair ? Math.Clamp((1f - selfDurability) * 3.2f, 0.60f, 2.40f) : 1.0f);
                    if (RingRisk.DiscountDropUtility(in obs, drop.X, drop.Z, rawDropUtility, isChassisUpgrade, isCriticalRepair) <= 0f)
                    {
                        continue;
                    }

                    float dx = drop.X - selfX;
                    float dz = drop.Z - selfZ;
                    float d2 = dx * dx + dz * dz;
                    bool contestedOverride = drop.IsContested && selfDurability >= 0.65f;
                    if (!contestedOverride && d2 > scavengeRadiusSq)
                    {
                        continue;
                    }

                    float dist = MathF.Sqrt(d2);
                    float score;
                    if (drop.RepairKind == FieldRepairKind.InstantCoreKit)
                    {
                        score = dist * 0.38f;
                    }
                    else if (drop.RepairKind == FieldRepairKind.SlowPatch)
                    {
                        score = dist * 0.65f;
                    }
                    else if (inStarter && drop.Chassis is not null)
                    {
                        score = dist * 0.45f;
                    }
                    else
                    {
                        score = dist;
                    }
                    if (drop.IsContested)
                    {
                        score *= 0.80f;
                    }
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
                    bool pushScavenge;
                    if (!target.HasValue)
                    {
                        pushScavenge = true;
                    }
                    else
                    {
                        float enemyDist = MathF.Sqrt(bestEnemyDistSq);
                        float dropDist = MathF.Sqrt(bestDropDistSq);
                        if (dropVal.RepairKind != FieldRepairKind.None && selfDurability < 0.72f)
                        {
                            pushScavenge = dropDist < 65f || enemyDist > 45f;
                        }
                        else if (inStarter && dropVal.Chassis is not null)
                        {
                            pushScavenge = dropDist < enemyDist * 0.85f || enemyDist > 65f;
                        }
                        else
                        {
                            pushScavenge = enemyDist > 65f;
                        }
                    }

                    if (pushScavenge)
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
                        _nav.SetScavengeCooldown(2.5f);
                    }
                }
            }

            if (target.HasValue)
            {
                var tgt = target.Value;
                if (!hasGoal)
                {
                    float dist = MathF.Sqrt(bestEnemyDistSq);
                    if (dist > 75f)
                    {
                        goalX = tgt.Position.X;
                        goalZ = tgt.Position.Z;
                    }
                    else
                    {
                        float baseTangent = MathF.Atan2(selfZ - tgt.Position.Z, selfX - tgt.Position.X);
                        float tangentAngle = baseTangent + 0.7f * _nav.AvoidTurnSign;
                        float candX = tgt.Position.X + MathF.Cos(tangentAngle) * 52f;
                        float candZ = tgt.Position.Z + MathF.Sin(tangentAngle) * 52f;
                        if (obs.World.IsPointBlocked(candX, candZ, 2.5f) ||
                            obs.World.SampleTerrainNormal(candX, candZ).Ny < 0.72f)
                        {
                            tangentAngle = baseTangent - 0.7f * _nav.AvoidTurnSign;
                            candX = tgt.Position.X + MathF.Cos(tangentAngle) * 52f;
                            candZ = tgt.Position.Z + MathF.Sin(tangentAngle) * 52f;
                        }
                        goalX = candX;
                        goalZ = candZ;
                    }
                    hasGoal = true;
                }
            }
            else if (!hasGoal && obs.GunfirePings.Length > 0)
            {
                goalX = obs.GunfirePings[0].X;
                goalZ = obs.GunfirePings[0].Z;
                hasGoal = true;
            }
            else if (!hasGoal && obs.RadarGhosts.Length > 0)
            {
                float bestGhostSq = 420f * 420f;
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
                    if (gd2 < bestGhostSq && gd2 > 10f * 10f)
                    {
                        bestGhostSq = gd2;
                        goalX = ghost.LastSeenX;
                        goalZ = ghost.LastSeenZ;
                        hasGoal = true;
                    }
                }
            }

            if (!hasGoal)
            {
                if (obs.Match.MapKind == ArenaMapKind.Sion)
                {
                    if (distFromCenter > 240f)
                    {
                        goalX = obs.Match.SafeRingCenterX;
                        goalZ = obs.Match.SafeRingCenterZ;
                    }
                    else
                    {
                        float maxPatrolR = MathF.Min(safeLimit * 0.45f, 180f);
                        float r = maxPatrolR * (0.4f + 0.6f * (0.5f + 0.5f * MathF.Sin(obs.Match.MatchTime * 0.11f + obs.Self.SlotId * 1.3f)));
                        float patrolAngle = obs.Self.SlotId * 1.05f + obs.Match.MatchTime * 0.14f;
                        for (int k = 0; k < 4; k++)
                        {
                            float ang = patrolAngle + k * 0.45f;
                            goalX = obs.Match.SafeRingCenterX + MathF.Cos(ang) * r;
                            goalZ = obs.Match.SafeRingCenterZ + MathF.Sin(ang) * r;
                            if (!obs.World.IsPointBlocked(goalX, goalZ, 5f))
                            {
                                break;
                            }
                        }
                    }
                }
                else
                {
                    float patrolAngle = obs.Self.SlotId * 0.9f + obs.Match.MatchTime * 0.12f;
                    float r = MathF.Min(safeLimit * 0.65f, 190f);
                    goalX = obs.Match.SafeRingCenterX + MathF.Cos(patrolAngle) * r;
                    goalZ = obs.Match.SafeRingCenterZ + MathF.Sin(patrolAngle) * r;
                }
            }

            bool ringGoal = outsideSafeRing && !chasedDropId.HasValue;
            if (!ringGoal && !chasedDropId.HasValue)
            {
                RingRisk.ClampDriftGoal(in obs, ref goalX, ref goalZ);
            }

            _nav.TrackChasedDrop(chasedDropId, dt, timeoutSec: 5.5f);

            float navAimX = target.HasValue ? target.Value.AimPosition.X : goalX;
            float navAimZ = target.HasValue ? target.Value.AimPosition.Z : goalZ;
            SteeringOutput steering = _nav.SteerTowardGoal(
                in obs,
                goalX,
                goalZ,
                target.HasValue,
                navAimX,
                navAimZ,
                chasedDropId,
                slowApproach: chasedDropId.HasValue || !target.HasValue,
                ringGoal: ringGoal);

            float throttle = steering.Throttle;
            float steer = steering.Steer;
            float verticalThrottle = steering.VerticalThrottle;

            // Engine thermal pacing: only ease throttle if engine is actually deep in thermal sag
            if (!steering.InUnstuckRecovery && distFromCenter <= safeLimit && obs.Self.Speed > 6f)
            {
                bool engineOverheated = false;
                for (int m = 0; m < obs.Mounted.Length; m++)
                {
                    ref readonly var slot = ref obs.Mounted[m];
                    if (slot.Spec.Kind == HardpointKind.Engine && slot.CurrentPerformance < 0.50f)
                    {
                        engineOverheated = true;
                        break;
                    }
                }
                if (engineOverheated)
                {
                    throttle = MathF.Min(throttle, 0.55f);
                }
            }

            float shooterYawRate = -steer * ComputeTurnRate(obs.Self.Chassis, obs.Self.LegIntegrity, obs.Mounted);
            float aiEyeY = MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis);
            float maxFireRange = ComputeMaxWeaponRange(obs.Mounted);

            AimTrackerHelper.StepTrackedAim(
                ref _aimTracker,
                obs.Self.Chassis,
                obs.Self.CoreHp,
                obs.Self.MaxCoreHp,
                new Vector3(selfX, aiEyeY, selfZ),
                obs.Self.Yaw,
                obs.Self.Speed,
                shooterYawRate,
                target?.SlotId ?? -1,
                target?.AimPosition,
                target?.Velocity ?? Vector3.Zero,
                dt,
                out float aimX,
                out float aimY,
                out float aimZ,
                out bool wantFire,
                maxFireRange: maxFireRange);

            // Keep weapon groups in their optimal thermal plateau and ease engine throttle while firing hot
            byte fireGroupMask = 0;
            if (wantFire && target.HasValue)
            {
                float targetDist = MathF.Sqrt(bestEnemyDistSq);
                bool killPush = target.Value.CoreHpRatio < 0.35f;
                fireGroupMask = SelectCoolFireGroupMask(obs.Mounted, targetDist, killPush);
                if (fireGroupMask == 0)
                {
                    wantFire = false;
                }
                else if (!steering.InUnstuckRecovery && obs.Self.MaxThermalRatio >= 0.58f)
                {
                    // Ease throttle during sustained hot fire to reduce engine waste heat without stalling movement.
                    throttle = MathF.Min(throttle, 0.38f);
                }
            }

            return new BotDecision(
                Throttle: throttle,
                Steer: steer,
                AimWorldX: aimX,
                AimWorldZ: aimZ,
                Fire: wantFire,
                Brake: false,
                AimWorldY: aimY,
                VerticalThrottle: verticalThrottle,
                InteractPickup: interactPickup,
                PreferredSwapDropId: preferredSwapDropId,
                EquipCargoIndex: equipCargoIndex,
                EquipHardpointId: equipHardpointId,
                ExtraSpreadRad: _aimTracker.DynamicSpreadRad,
                DiagnosticTargetContenderId: target?.SlotId,
                FireGroupMask: fireGroupMask);
        }

        private byte SelectCoolFireGroupMask(ReadOnlySpan<BotMountedSlot> mounted, float targetDist, bool killPush)
        {
            byte coolMask = 0;
            byte fallbackMask = 0;

            for (int g = 0; g < WeaponGroupRules.GroupCount; g++)
            {
                byte gBit = (byte)(1 << g);
                bool hasReadyInGroup = false;
                bool hasInRange = false;
                bool anyLockedInGroup = false;
                float groupMaxRatio = 0f;
                float groupMinPerf = 1f;

                for (int m = 0; m < mounted.Length; m++)
                {
                    ref readonly var slot = ref mounted[m];
                    if (!slot.IsOperational || slot.Spec.Kind != HardpointKind.Weapon)
                    {
                        continue;
                    }
                    if (slot.FireGroupMask == 0 || (slot.FireGroupMask & gBit) == 0)
                    {
                        continue;
                    }
                    if (slot.ThermalLocked || slot.CurrentPerformance <= 0.05f)
                    {
                        anyLockedInGroup = true;
                        continue;
                    }

                    hasReadyInGroup = true;
                    float stallThreshold = slot.Spec.OptimalTemp + slot.Spec.PlateauWidth * 0.6f;
                    float span = MathF.Max(15f, stallThreshold - ChassisGrid.AmbientTemp);
                    float ratio = Math.Clamp((slot.CurrentTemp - ChassisGrid.AmbientTemp) / span, 0f, 1.5f);
                    if (ratio > groupMaxRatio)
                    {
                        groupMaxRatio = ratio;
                    }
                    if (slot.CurrentPerformance < groupMinPerf)
                    {
                        groupMinPerf = slot.CurrentPerformance;
                    }
                    if (targetDist <= slot.Spec.WeaponRange * 1.06f)
                    {
                        hasInRange = true;
                    }
                }

                if (!hasReadyInGroup)
                {
                    if (anyLockedInGroup)
                    {
                        _hotGroupMask |= gBit;
                    }
                    else
                    {
                        _hotGroupMask = (byte)(_hotGroupMask & ~gBit);
                    }
                    continue;
                }

                bool isHot = (_hotGroupMask & gBit) != 0;
                if (anyLockedInGroup || groupMaxRatio >= 1.24f)
                {
                    isHot = true;
                }
                else if (groupMaxRatio <= 0.90f)
                {
                    isHot = false;
                }

                if (isHot)
                {
                    _hotGroupMask |= gBit;
                }
                else
                {
                    _hotGroupMask = (byte)(_hotGroupMask & ~gBit);
                }

                if (hasInRange)
                {
                    if (!isHot)
                    {
                        coolMask |= gBit;
                    }
                    else if (killPush && groupMinPerf > 0.30f)
                    {
                        fallbackMask |= gBit;
                    }
                }
            }

            return coolMask != 0 ? coolMask : fallbackMask;
        }

        private static float ComputeMaxWeaponRange(ReadOnlySpan<BotMountedSlot> mounted)
        {
            float bestReady = 0f;
            float bestAny = 165f;
            for (int i = 0; i < mounted.Length; i++)
            {
                ref readonly var m = ref mounted[i];
                if (!m.IsOperational || m.Spec.Kind != HardpointKind.Weapon)
                {
                    continue;
                }
                if (m.Spec.WeaponRange > bestAny)
                {
                    bestAny = m.Spec.WeaponRange;
                }
                if (!m.ThermalLocked && m.CurrentPerformance > 0.05f && m.Spec.WeaponRange > bestReady)
                {
                    bestReady = m.Spec.WeaponRange;
                }
            }
            return bestReady > 0f ? bestReady : bestAny;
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

        private static int CountMountedWeapons(ReadOnlySpan<BotMountedSlot> mounted)
        {
            int count = 0;
            for (int i = 0; i < mounted.Length; i++)
            {
                if (mounted[i].Spec.Kind == HardpointKind.Weapon)
                {
                    count++;
                }
            }
            return count;
        }

        private static float ComputeTurnRate(ChassisSpec spec, float legIntegrity, ReadOnlySpan<BotMountedSlot> mounted)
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
    }
}
