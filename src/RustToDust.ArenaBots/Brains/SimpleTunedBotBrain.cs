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
        private readonly BotGunneryController _gunnery = new();
        private readonly ContenderTuning _tuning;
        private readonly LoadoutPreference _loadoutPref;
        private float _strafeSign = 1f;
        private float _strafeFlipTimer;
        private bool _thermalHold;
        private int _lastTargetSlotId = -1;

        public SimpleTunedBotBrain()
            : this(ContenderTuning.Neutral)
        {
        }

        public SimpleTunedBotBrain(ContenderTuning tuning)
        {
            _tuning = tuning;
            _gunnery.ConfigureTuning(tuning.IsNeutral ? null : tuning);
            _loadoutPref = tuning.IsNeutral
                ? LoadoutPreference.Balanced
                : new LoadoutPreference(
                    RangeWeight: Math.Clamp(1.0f + tuning.PreferredRangeBias, 0.55f, 1.65f),
                    DamageWeight: Math.Clamp(1.0f + (tuning.Aggression - 1.0f) * 0.45f, 0.65f, 1.65f),
                    CoolingWeight: Math.Clamp(tuning.CoolingWeight, 0.45f, 1.85f),
                    ArmorWeight: 1.0f,
                    WeaponAffinity: tuning.WeaponAffinity,
                    ChassisPref: tuning.ChassisPref,
                    LootGreed: tuning.LootGreed > 0f ? tuning.LootGreed : 1.0f,
                    ChassisUpgradeBias: tuning.ChassisUpgradeBias > 0f ? tuning.ChassisUpgradeBias : 1.0f);
        }

        public string Id => "simple_tuned";

        public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind)
        {
            _nav.Reset(slotId);
            _gunnery.Reset(0f);
            _strafeSign = (slotId & 1) == 0 ? 1f : -1f;
            _strafeFlipTimer = 1.8f + (slotId % 3) * 0.45f;
            _thermalHold = false;
            _lastTargetSlotId = -1;
        }

        public BotDecision Decide(in BotObservation obs)
        {
            bool poseJump = _nav.BeginTick(in obs);
            _gunnery.SyncTick(in obs, poseJump);

            if (obs.Self.InDropPod)
            {
                return _tuning.IsNeutral
                    ? BotNavigationController.DecideDropPod(in obs, chassisBias: 0.45f)
                    : BotNavigationController.DecideDropPod(in obs, chassisBias: 0.45f, _tuning);
            }

            float dt = obs.Match.Dt;

            float dodgeSkill = _tuning.IsNeutral
                ? 1.0f
                : (_tuning.DodgeSkill > 0f ? Math.Clamp(_tuning.DodgeSkill, 0.40f, 1.80f) : 1.0f);
            float flankSkill = _tuning.IsNeutral
                ? 1.0f
                : (_tuning.FlankSkill > 0f ? Math.Clamp(_tuning.FlankSkill, 0.40f, 1.80f) : 1.0f);
            float strafeFlipPeriod = _tuning.IsNeutral
                ? 2.2f
                : 2.2f / Math.Clamp(dodgeSkill, 0.60f, 1.65f);

            _strafeFlipTimer -= dt;
            if (_strafeFlipTimer <= 0f)
            {
                _strafeSign = -_strafeSign;
                _strafeFlipTimer = strafeFlipPeriod;
            }

            // 1. Cargo upgrade equipping (prioritize filling empty weapon hardpoints first, then best upgrade)
            var (equipCargoIndex, equipHardpointId) = _tuning.IsNeutral
                ? SelectCargoEquip(in obs)
                : BotLoadoutHelpers.SelectCargoEquip(in obs, _loadoutPref);

            // 2. Thermal hysteresis so weapons stay on the Aetheria plateau instead of zeroing out
            float thermalHoldThreshold = _tuning.ThermalHoldTarget > 0f
                ? Math.Clamp(_tuning.ThermalHoldTarget, 0.65f, 0.96f)
                : 0.92f;
            float thermalResumeThreshold = _tuning.ThermalHoldTarget > 0f
                ? Math.Clamp(thermalHoldThreshold - 0.16f, 0.35f, 0.88f)
                : 0.76f;
            if (obs.Self.MaxThermalRatio >= thermalHoldThreshold)
            {
                _thermalHold = true;
            }
            else if (obs.Self.MaxThermalRatio <= thermalResumeThreshold)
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
            float maxWeaponRange = BotBallistics.ComputeEffectiveMaxWeaponRange(obs.Mounted);
            BotVisibleContender? bestContender = SelectBestContender(in obs, maxWeaponRange, out float targetDist);
            BotVisibleSpectator? bestSpectator = null;
            if (!bestContender.HasValue)
            {
                bestSpectator = SelectThreatSpectator(in obs, maxWeaponRange);
            }

            // 4. Scavenging selection (aggressive when in starter/low firepower or clear chassis upgrade)
            bool interactPickup = false;
            bool holdChassisSwap = false;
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
                    if (!_tuning.IsNeutral)
                    {
                        if (drop.Chassis is not null)
                        {
                            float bias = _tuning.ChassisUpgradeBias > 0f ? _tuning.ChassisUpgradeBias : 1.0f;
                            float prefMult = BotLoadoutHelpers.GetChassisPreferenceMultiplier(drop.Chassis, _tuning.ChassisPref);
                            weight /= Math.Clamp(bias * prefMult, 0.55f, 2.10f);
                        }
                        else if (drop.Module is not null)
                        {
                            float greed = _tuning.LootGreed > 0f ? _tuning.LootGreed : 1.0f;
                            weight /= Math.Clamp(greed, 0.60f, 2.00f);
                            if (BotLoadoutHelpers.MatchesWeaponAffinity(drop.Module, _tuning.WeaponAffinity))
                            {
                                weight *= 0.42f;
                            }
                        }
                    }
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
                        if (dropVal.Chassis is not null)
                        {
                            holdChassisSwap = true;
                            preferredSwapDropId = dropVal.DropId;
                        }
                        else if (dropVal.Module is not null)
                        {
                            interactPickup = true;
                            preferredSwapDropId = dropVal.DropId;
                            _nav.SetScavengeCooldown(2.0f);
                        }
                    }
                }
            }

            // 5. Combat positioning & ordnance evasion
            Vector3 eyePos = new(selfX, MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis), selfZ);
            float lookAimX = selfX + MathF.Sin(obs.Self.Yaw) * 40f;
            float lookAimZ = selfZ + MathF.Cos(obs.Self.Yaw) * 40f;
            int? diagTargetId = null;

            bool dodgeTriggered = TryComputeOrdnanceDodge(in obs, dodgeSkill, out float dodgeX, out float dodgeZ);
            float dodgeStepDist = _tuning.IsNeutral
                ? 36f
                : 36f * Math.Clamp(dodgeSkill, 0.50f, 1.55f);

            if (bestContender.HasValue)
            {
                var foe = bestContender.Value;
                diagTargetId = foe.SlotId;
                lookAimX = foe.AimPosition.X;
                lookAimZ = foe.AimPosition.Z;

                float rawPitchDeg = MatchRules.ComputeLocalPitchDeg(foe.AimPosition - eyePos, obs.Self.Rotation);

                if (!hasGoal)
                {
                    if (dodgeTriggered)
                    {
                        goalX = selfX + dodgeX * dodgeStepDist;
                        goalZ = selfZ + dodgeZ * dodgeStepDist;
                        hasGoal = true;
                    }
                    else
                    {
                        float preferredRange = ComputePreferredCombatRange(in obs, maxWeaponRange, rawPitchDeg);
                        if (!_tuning.IsNeutral)
                        {
                            float aggroScale = Math.Clamp(1.0f - (_tuning.Aggression - 1.0f) * 0.25f + _tuning.PreferredRangeBias, 0.55f, 1.45f);
                            preferredRange = Math.Clamp(preferredRange * aggroScale, 36f, MathF.Max(140f, maxWeaponRange * 0.96f));
                        }
                        float toSelfX = selfX - foe.Position.X;
                        float toSelfZ = selfZ - foe.Position.Z;
                        float baseAngle = MathF.Atan2(toSelfZ, toSelfX);
                        float baseStrafe = targetDist <= preferredRange * 1.15f ? 0.62f : 0.24f;
                        float strafeOffset = _tuning.IsNeutral
                            ? baseStrafe * _strafeSign
                            : Math.Clamp(baseStrafe * flankSkill, 0.10f, 1.15f) * _strafeSign;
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
                lookAimX = spec.AimPosition.X;
                lookAimZ = spec.AimPosition.Z;

                if (!hasGoal && dodgeTriggered)
                {
                    float specDodgeStep = _tuning.IsNeutral
                        ? 32f
                        : 32f * Math.Clamp(dodgeSkill, 0.50f, 1.55f);
                    goalX = selfX + dodgeX * specDodgeStep;
                    goalZ = selfZ + dodgeZ * specDodgeStep;
                    hasGoal = true;
                }
            }
            else if (dodgeTriggered && !hasGoal)
            {
                goalX = selfX + dodgeX * dodgeStepDist;
                goalZ = selfZ + dodgeZ * dodgeStepDist;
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
                    lookAimX = obs.GunfirePings[0].X;
                    lookAimZ = obs.GunfirePings[0].Z;
                }
                else
                {
                    float lookDx = goalX - selfX;
                    float lookDz = goalZ - selfZ;
                    float lookLen = MathF.Sqrt(lookDx * lookDx + lookDz * lookDz);
                    if (lookLen > 2f)
                    {
                        lookAimX = selfX + (lookDx / lookLen) * 50f;
                        lookAimZ = selfZ + (lookDz / lookLen) * 50f;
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
                lookAimX,
                lookAimZ,
                chasedDropId,
                slowApproach: chasedDropId.HasValue || !bestContender.HasValue,
                ringGoal: ringGoal);

            float aimX;
            float aimY;
            float aimZ;
            bool wantFire = false;

            if (bestContender.HasValue)
            {
                var foe = bestContender.Value;
                bool turretCleared = _gunnery.StepTargetAim(
                    in obs,
                    targetTrackerId: foe.SlotId,
                    rawTargetAimPos: foe.AimPosition,
                    rawTargetVel: foe.Velocity,
                    targetDist: targetDist,
                    allowedGroupMask: WeaponGroupRules.AllGroupsMask,
                    steer: steering.Steer,
                    out aimX,
                    out aimY,
                    out aimZ,
                    out bool hasReadyInArc,
                    out float selectedRange,
                    out _);

                bool killPush = foe.CoreHpRatio < 0.25f;
                bool heatOk = !_thermalHold || killPush;
                wantFire = turretCleared &&
                           hasReadyInArc &&
                           heatOk &&
                           targetDist <= MathF.Min(selectedRange * 1.04f, BotGunneryController.MaxBotEngageRangeM) &&
                           obs.World.HasLineOfSight(eyePos.X, eyePos.Y, eyePos.Z, foe.AimPosition.X, foe.AimPosition.Y, foe.AimPosition.Z);
            }
            else if (bestSpectator.HasValue)
            {
                var spec = bestSpectator.Value;
                float specDist = Vector3.Distance(obs.Self.Position, spec.Position);
                bool turretCleared = _gunnery.StepTargetAim(
                    in obs,
                    targetTrackerId: BotGunneryController.SpectatorTrackerIdOffset + spec.SpectatorId,
                    rawTargetAimPos: spec.AimPosition,
                    rawTargetVel: spec.Velocity,
                    targetDist: specDist,
                    allowedGroupMask: WeaponGroupRules.AllGroupsMask,
                    steer: steering.Steer,
                    out aimX,
                    out aimY,
                    out aimZ,
                    out bool hasReadyInArc,
                    out float selectedRange,
                    out _);

                wantFire = turretCleared &&
                           !_thermalHold &&
                           hasReadyInArc &&
                           specDist <= MathF.Min(selectedRange * 1.02f, BotGunneryController.MaxBotEngageRangeM) &&
                           obs.World.HasLineOfSight(eyePos.X, eyePos.Y, eyePos.Z, spec.AimPosition.X, spec.AimPosition.Y, spec.AimPosition.Z);
            }
            else
            {
                _gunnery.StepIdle(
                    in obs,
                    lookAimX: lookAimX,
                    lookAimZ: lookAimZ,
                    steer: steering.Steer,
                    out aimX,
                    out aimY,
                    out aimZ);
            }

            var (holdForRepair, useRepairPatch, useNanokit) = BotLoadoutHelpers.EvaluateStoredRepairIntent(in obs, emergencyThreat: urgentRingEscape || dodgeTriggered);
            float throttleOut = holdForRepair ? 0f : steering.Throttle;
            float steerOut = holdForRepair ? 0f : steering.Steer;
            float vertOut = holdForRepair ? 0f : steering.VerticalThrottle;
            bool brakeOut = holdForRepair || holdChassisSwap;

            return new BotDecision(
                Throttle: throttleOut,
                Steer: steerOut,
                AimWorldX: aimX,
                AimWorldZ: aimZ,
                Fire: wantFire,
                Brake: brakeOut,
                AimWorldY: aimY,
                VerticalThrottle: vertOut,
                InteractPickup: interactPickup,
                PreferredSwapDropId: preferredSwapDropId,
                EquipCargoIndex: equipCargoIndex,
                EquipHardpointId: equipHardpointId,
                ExtraSpreadRad: _gunnery.DynamicSpreadRad,
                DiagnosticTargetContenderId: diagTargetId,
                HoldChassisSwap: holdChassisSwap,
                UseRepairPatch: useRepairPatch,
                UseNanokit: useNanokit);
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

        private bool IsDropModuleUseful(in BotObservation obs, ModuleSpec candidate)
        {
            var hps = obs.Self.Chassis.Hardpoints;
            float candScore = !_tuning.IsNeutral && BotLoadoutHelpers.MatchesWeaponAffinity(candidate, _loadoutPref.WeaponAffinity)
                ? BotLoadoutHelpers.ScoreModule(candidate, _loadoutPref)
                : 0f;
            bool candidateHasAffinity = candScore > 0f;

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
                if (candidateHasAffinity &&
                    !BotLoadoutHelpers.MatchesWeaponAffinity(mounted, _loadoutPref.WeaponAffinity) &&
                    candScore - BotLoadoutHelpers.ScoreModule(mounted, _loadoutPref) > 8f)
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

        private BotVisibleContender? SelectBestContender(
            in BotObservation obs,
            float maxWeaponRange,
            out float selectedDist)
        {
            BotVisibleContender? best = null;
            float bestScore = float.PositiveInfinity;
            selectedDist = float.PositiveInfinity;
            float maxConsiderDist = MathF.Max(320f, maxWeaponRange * 1.25f);
            float focusScale = _tuning.IsNeutral
                ? 1.0f
                : (_tuning.FocusSkill > 0f ? Math.Clamp(_tuning.FocusSkill, 0.40f, 1.80f) : 1.0f);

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
                            focusBonus = _tuning.IsNeutral
                                ? 0.72f
                                : Math.Clamp(0.72f / MathF.Sqrt(focusScale), 0.50f, 0.95f);
                            break;
                        }
                    }
                }

                float lockPersistMult = !_tuning.IsNeutral && foe.SlotId == _lastTargetSlotId
                    ? Math.Clamp(1.0f - (focusScale - 0.35f) * 0.24f, 0.58f, 0.99f)
                    : 1.0f;

                float score = dist * healthFactor * rangePenalty * focusBonus * lockPersistMult;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = foe;
                    selectedDist = dist;
                }
            }

            _lastTargetSlotId = best.HasValue ? best.Value.SlotId : -1;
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

        private bool TryComputeOrdnanceDodge(in BotObservation obs, float dodgeSkill, out float dodgeX, out float dodgeZ)
        {
            dodgeX = 0f;
            dodgeZ = 0f;
            float threatDist = _tuning.IsNeutral ? 55f : 55f * Math.Clamp(dodgeSkill, 0.55f, 1.55f);
            float bestThreatDistSq = threatDist * threatDist;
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
