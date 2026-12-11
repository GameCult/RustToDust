using System;
using System.Numerics;
using RustToDust.Core;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBots.Brains
{
    [BotMetadata(Architecture = "legacy", Strategy = "heuristic_tuned", IsFrozenAnchor = true)]
    public sealed class SimpleTunedBotBrain : IBotBrain
    {
        private string? _lastChassisId;
        private Vector3 _lastPos;
        private float _lastYaw;
        private bool _poseInitialized;

        private float _scavengeCooldown;
        private float _strafeSign = 1f;
        private float _strafeFlipTimer;
        private float _avoidTurnSign = 1f;
        private float _unstuckTurnSign = 1f;
        private float _unstuckTimer;
        private float _stuckTimer;
        private float _progressTimer;
        private float _progressAnchorX;
        private float _progressAnchorZ;
        private int _consecutiveStucks;
        private float _detourYaw;
        private float _detourTimer;
        private int? _chasedDropId;
        private float _dropChaseTimer;
        private int? _ignoredDropId;
        private float _ignoredDropTimer;
        private bool _thermalHold;
        private int _obstScanCooldown;

        public string Id => "simple_tuned";

        public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind)
        {
            _lastChassisId = null;
            _lastPos = Vector3.Zero;
            _lastYaw = 0f;
            _poseInitialized = false;
            _scavengeCooldown = 0f;
            _strafeSign = (slotId & 1) == 0 ? 1f : -1f;
            _strafeFlipTimer = 1.8f + (slotId % 3) * 0.45f;
            _avoidTurnSign = _strafeSign;
            _unstuckTurnSign = _strafeSign;
            _unstuckTimer = 0f;
            _stuckTimer = 0f;
            _progressTimer = 0f;
            _progressAnchorX = 0f;
            _progressAnchorZ = 0f;
            _consecutiveStucks = 0;
            _detourYaw = 0f;
            _detourTimer = 0f;
            _chasedDropId = null;
            _dropChaseTimer = 0f;
            _ignoredDropId = null;
            _ignoredDropTimer = 0f;
            _thermalHold = false;
            _obstScanCooldown = slotId % 10;
        }

        public BotDecision Decide(in BotObservation obs)
        {
            float dt = obs.Match.Dt;
            bool poseJump = _poseInitialized &&
                (Vector3.DistanceSquared(obs.Self.Position, _lastPos) > 3.0f * 3.0f ||
                 MathF.Abs(MatchRules.NormalizeAngle(obs.Self.Yaw - _lastYaw)) > 0.35f);

            if (!_poseInitialized || obs.Self.InDropPod || poseJump)
            {
                _poseInitialized = true;
                _lastChassisId = obs.Self.Chassis.Id;
                _progressAnchorX = obs.Self.Position.X;
                _progressAnchorZ = obs.Self.Position.Z;
                _progressTimer = 0f;
                _stuckTimer = 0f;
                _unstuckTimer = 0f;
                _detourTimer = 0f;
            }
            else if (!string.Equals(_lastChassisId, obs.Self.Chassis.Id, StringComparison.Ordinal))
            {
                _lastChassisId = obs.Self.Chassis.Id;
                _scavengeCooldown = 3.0f;
            }
            _lastPos = obs.Self.Position;
            _lastYaw = obs.Self.Yaw;

            if (obs.Self.InDropPod)
            {
                return DecideDropPod(in obs);
            }

            _scavengeCooldown = MathF.Max(0f, _scavengeCooldown - dt);
            if (_detourTimer > 0f)
            {
                _detourTimer = MathF.Max(0f, _detourTimer - dt);
            }
            if (_ignoredDropTimer > 0f)
            {
                _ignoredDropTimer = MathF.Max(0f, _ignoredDropTimer - dt);
                if (_ignoredDropTimer <= 0f)
                {
                    _ignoredDropId = null;
                }
            }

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
            float safeLimit = MathF.Max(32f, obs.Match.SafeRingRadius - 32f);
            bool outsideSafeRing = distFromRingCenter > safeLimit;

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

            if (!outsideSafeRing && _scavengeCooldown <= 0f)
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
                    if (_ignoredDropId == drop.DropId && _ignoredDropTimer > 0f)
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
                        if (!drop.IsContested && distFromRingCenter > 280f && dropCenterR2 > (distFromRingCenter + 20f) * (distFromRingCenter + 20f))
                        {
                            continue;
                        }
                    }
                    if (obs.World.IsPointBlocked(drop.X, drop.Z, 1.2f))
                    {
                        continue;
                    }
                    float dRingX = drop.X - obs.Match.SafeRingCenterX;
                    float dRingZ = drop.Z - obs.Match.SafeRingCenterZ;
                    if (dRingX * dRingX + dRingZ * dRingZ > safeLimit * safeLimit)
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
                        _scavengeCooldown = MathF.Max(_scavengeCooldown, 2.0f);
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

            // Drop chase timeout
            if (chasedDropId.HasValue && chasedDropId == _chasedDropId)
            {
                _dropChaseTimer += dt;
                if (_dropChaseTimer >= 4.5f)
                {
                    _ignoredDropId = chasedDropId.Value;
                    _ignoredDropTimer = 15.0f;
                    _chasedDropId = null;
                    _dropChaseTimer = 0f;
                }
            }
            else
            {
                _chasedDropId = chasedDropId;
                _dropChaseTimer = 0f;
            }

            // 7. Steering, static avoidance & stuck recovery
            float toGoalX = goalX - selfX;
            float toGoalZ = goalZ - selfZ;
            float goalDistSq = toGoalX * toGoalX + toGoalZ * toGoalZ;
            float desiredYaw = MathF.Atan2(toGoalX, toGoalZ);
            float pad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 1.3f;

            if (!obs.Self.Chassis.IsVtol && goalDistSq > 4f * 4f)
            {
                if (_detourTimer > 0f && !bestContender.HasValue)
                {
                    desiredYaw = IsHeadingPassable(obs.World, selfX, selfZ, _detourYaw, pad)
                        ? _detourYaw
                        : SteerAroundStaticObstacles(obs.World, selfX, selfZ, _detourYaw, pad, ref _avoidTurnSign);
                    _detourYaw = desiredYaw;
                }
                else
                {
                    desiredYaw = SteerAroundStaticObstacles(obs.World, selfX, selfZ, desiredYaw, pad, ref _avoidTurnSign);
                    if (_obstScanCooldown-- <= 0)
                    {
                        _obstScanCooldown = 12;
                        if (obs.Self.Speed < 6.0f &&
                            obs.World.RaycastStatic(
                                eyePos,
                                Vector3.Normalize(new Vector3(MathF.Sin(desiredYaw), 0.14f, MathF.Cos(desiredYaw))),
                                12f,
                                out _))
                        {
                            float alt = MatchRules.NormalizeAngle(desiredYaw + _avoidTurnSign * 0.95f);
                            if (IsHeadingPassable(obs.World, selfX, selfZ, alt, pad))
                            {
                                desiredYaw = alt;
                                _detourYaw = alt;
                                _detourTimer = 1.4f;
                            }
                        }
                    }
                }
            }

            // When aiming forward-locked weapons at a close target, bias yaw enough to keep arc aligned
            if (bestContender.HasValue && obs.Self.OutOfArcWeaponCount > 0 && _unstuckTimer <= 0f)
            {
                float targetYaw = MathF.Atan2(aimX - selfX, aimZ - selfZ);
                if (IsHeadingPassable(obs.World, selfX, selfZ, targetYaw, pad))
                {
                    desiredYaw = targetYaw;
                }
            }

            float yawError = MatchRules.NormalizeAngle(desiredYaw - obs.Self.Yaw);
            float steer = -Math.Clamp(yawError * 1.95f, -1f, 1f);
            float throttle = obs.Self.Speed < 3.0f
                ? (MathF.Abs(yawError) > 1.5f ? 0.55f : 1.0f)
                : (MathF.Abs(yawError) > 1.2f ? 0.42f : 0.92f);

            if ((chasedDropId.HasValue || !bestContender.HasValue) && goalDistSq < 20f * 20f)
            {
                float goalDist = MathF.Sqrt(goalDistSq);
                throttle = MathF.Abs(yawError) > 0.65f
                    ? 0.24f
                    : MathF.Min(throttle, Math.Clamp(goalDist * 0.05f, 0.30f, 0.80f));
            }

            if (!obs.Self.Chassis.IsVtol)
            {
                ApplyStuckRecovery(in obs, dt, goalDistSq, pad, chasedDropId, ref throttle, ref steer);
            }

            float verticalThrottle = 0f;
            if (obs.Self.Chassis.IsVtol)
            {
                float groundH = obs.World.SampleTerrainHeight(selfX, selfZ);
                float currentAgl = obs.Self.Position.Y - obs.Self.Chassis.HalfHeight - groundH;
                float predictedAgl = currentAgl + obs.Self.Velocity.Y * 0.20f;
                float desiredAgl = bestContender.HasValue
                    ? MathF.Min(obs.Self.Chassis.HoverMaxAltitudeM * 0.45f, 13f + 4.5f * MathF.Sin(obs.Match.MatchTime * 1.35f + obs.Self.SlotId))
                    : MathF.Min(obs.Self.Chassis.HoverMaxAltitudeM * 0.55f, 20f);
                verticalThrottle = Math.Clamp((desiredAgl - predictedAgl) * 0.28f, -1f, 1f);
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
                ExtraSpreadRad: 0f,
                DiagnosticTargetContenderId: diagTargetId);
        }

        private void ApplyStuckRecovery(
            in BotObservation obs,
            float dt,
            float goalDistSq,
            float pad,
            int? chasedDropId,
            ref float throttle,
            ref float steer)
        {
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;

            if (_unstuckTimer > 0f)
            {
                _unstuckTimer = MathF.Max(0f, _unstuckTimer - dt);
                if (_unstuckTimer > 0.60f)
                {
                    throttle = -0.95f;
                    steer = _unstuckTurnSign;
                }
                else
                {
                    throttle = 0.95f;
                    steer = -_unstuckTurnSign;
                }
                return;
            }

            if (goalDistSq <= 9f * 9f)
            {
                _stuckTimer = 0f;
                _progressTimer = 0f;
                return;
            }

            _progressTimer += dt;
            if (obs.Self.Speed < 1.35f)
            {
                _stuckTimer += dt;
            }
            else if (_progressTimer >= 0.75f)
            {
                float pdx = selfX - _progressAnchorX;
                float pdz = selfZ - _progressAnchorZ;
                if (pdx * pdx + pdz * pdz < 1.6f * 1.6f)
                {
                    _stuckTimer += _progressTimer;
                }
                else
                {
                    _stuckTimer = MathF.Max(0f, _stuckTimer - 0.5f);
                    _consecutiveStucks = 0;
                }
                _progressAnchorX = selfX;
                _progressAnchorZ = selfZ;
                _progressTimer = 0f;
            }
            else
            {
                _stuckTimer = MathF.Max(0f, _stuckTimer - dt * 1.5f);
            }

            if (_stuckTimer >= 0.70f)
            {
                _stuckTimer = 0f;
                _progressTimer = 0f;
                _progressAnchorX = selfX;
                _progressAnchorZ = selfZ;
                _consecutiveStucks++;
                _unstuckTimer = 1.45f;
                if (_consecutiveStucks >= 3)
                {
                    _unstuckTurnSign = -_unstuckTurnSign;
                    _avoidTurnSign = _unstuckTurnSign;
                    _consecutiveStucks = 0;
                }

                float bestDetour = MatchRules.NormalizeAngle(obs.Self.Yaw + _unstuckTurnSign * 1.45f);
                float eyeY = MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis);
                ReadOnlySpan<float> scanAngles = stackalloc float[] { 0.85f, 1.45f, 2.10f, -0.85f, -1.45f, -2.10f, 2.75f };
                for (int i = 0; i < scanAngles.Length; i++)
                {
                    float cand = MatchRules.NormalizeAngle(obs.Self.Yaw + _unstuckTurnSign * scanAngles[i]);
                    if (!IsHeadingPassable(obs.World, selfX, selfZ, cand, pad))
                    {
                        continue;
                    }
                    if (!obs.World.RaycastStatic(
                        new Vector3(selfX, eyeY, selfZ),
                        Vector3.Normalize(new Vector3(MathF.Sin(cand), 0.14f, MathF.Cos(cand))),
                        16f,
                        out _))
                    {
                        bestDetour = cand;
                        break;
                    }
                }
                _detourYaw = bestDetour;
                _detourTimer = 3.5f;
                if (chasedDropId.HasValue)
                {
                    _ignoredDropId = chasedDropId.Value;
                    _ignoredDropTimer = 15.0f;
                }
                throttle = -0.95f;
                steer = _unstuckTurnSign;
            }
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

        private static bool IsHeadingPassable(IBotWorldQuery world, float selfX, float selfZ, float yaw, float pad)
        {
            float sinY = MathF.Sin(yaw);
            float cosY = MathF.Cos(yaw);

            float p0x = selfX + sinY * 4.5f;
            float p0z = selfZ + cosY * 4.5f;
            if (world.IsPointBlocked(p0x, p0z, pad) || world.SampleTerrainNormal(p0x, p0z).Ny < 0.65f)
            {
                return false;
            }

            float p1x = selfX + sinY * 10.0f;
            float p1z = selfZ + cosY * 10.0f;
            if (world.IsPointBlocked(p1x, p1z, pad) || world.SampleTerrainNormal(p1x, p1z).Ny < 0.65f)
            {
                return false;
            }

            float p2x = selfX + sinY * 16.5f;
            float p2z = selfZ + cosY * 16.5f;
            if (world.IsPointBlocked(p2x, p2z, pad) || world.SampleTerrainNormal(p2x, p2z).Ny < 0.62f)
            {
                return false;
            }

            return true;
        }

        private static float SteerAroundStaticObstacles(
            IBotWorldQuery world,
            float selfX,
            float selfZ,
            float desiredYaw,
            float pad,
            ref float avoidTurnSign)
        {
            if (IsHeadingPassable(world, selfX, selfZ, desiredYaw, pad))
            {
                return desiredYaw;
            }

            ReadOnlySpan<float> offsets = stackalloc float[] { 0.45f, 0.90f, 1.35f, 1.85f, 2.35f };
            float preferred = avoidTurnSign;
            for (int i = 0; i < offsets.Length; i++)
            {
                float off = offsets[i];
                float candA = MatchRules.NormalizeAngle(desiredYaw + preferred * off);
                if (IsHeadingPassable(world, selfX, selfZ, candA, pad))
                {
                    return candA;
                }
                float candB = MatchRules.NormalizeAngle(desiredYaw - preferred * off);
                if (IsHeadingPassable(world, selfX, selfZ, candB, pad))
                {
                    avoidTurnSign = -preferred;
                    return candB;
                }
            }
            return MatchRules.NormalizeAngle(desiredYaw + preferred * 1.45f);
        }

        private static BotDecision DecideDropPod(in BotObservation obs)
        {
            if (obs.Self.PodPhase != OrbitalPodPhase.Freefall)
            {
                return HoldPodCourse(in obs);
            }

            Vector3 podPos = obs.Self.PodPosition;
            if (obs.Self.SquadSize > 1 && obs.Self.PodLastAgl > 140f)
            {
                for (int i = 0; i < obs.Allies.Length; i++)
                {
                    ref readonly var ally = ref obs.Allies[i];
                    if (!ally.IsSquadLeader || !ally.InDropPod || ally.PodPhase != OrbitalPodPhase.Freefall || ally.PodLastAgl <= 140f)
                    {
                        continue;
                    }

                    Vector2 fwd = ally.PodLookForward.LengthSquared() < 1e-4f
                        ? new Vector2(MathF.Sin(ally.PodYaw), MathF.Cos(ally.PodYaw))
                        : Vector2.Normalize(ally.PodLookForward);
                    Vector2 right = new(-fwd.Y, fwd.X);
                    var (fwdOff, sideOff) = GetFormationOffset(obs.Self.SquadRank);
                    float relFwd = fwdOff - 8f;
                    float tx = ally.PodPosition.X + fwd.X * relFwd + right.X * sideOff;
                    float tz = ally.PodPosition.Z + fwd.Y * relFwd + right.Y * sideOff;
                    float fDist = MathF.Sqrt((tx - podPos.X) * (tx - podPos.X) + (tz - podPos.Z) * (tz - podPos.Z));
                    if (fDist > 2.0f)
                    {
                        return new BotDecision(
                            Throttle: Math.Clamp(fDist * 0.08f, 0f, 1f),
                            Steer: 0f,
                            AimWorldX: tx,
                            AimWorldZ: tz,
                            Fire: false);
                    }
                    return HoldPodCourse(in obs);
                }
            }

            float goalX = obs.Match.SafeRingCenterX;
            float goalZ = obs.Match.SafeRingCenterZ;
            bool hasGoal = false;
            bool urgentSplit = false;
            float safeLimit = MathF.Max(40f, obs.Match.SafeRingRadius - 35f);
            float ringDx = podPos.X - obs.Match.SafeRingCenterX;
            float ringDz = podPos.Z - obs.Match.SafeRingCenterZ;
            float distFromCenter = MathF.Sqrt(ringDx * ringDx + ringDz * ringDz);

            if (obs.Self.SquadSize > 1)
            {
                bool tooClose = IsTooCloseToSquadmate(in obs, podPos.X, podPos.Z, 16.5f, out float repulseX, out float repulseZ);
                float footRadius = OrbitalPodPreset.GetContender(obs.Match.MapKind).PodFootRadius;
                bool overInvalid = !obs.Self.AllowFlatRoofLanding && obs.World.IsPointBlocked(podPos.X, podPos.Z, footRadius);
                if (tooClose || overInvalid)
                {
                    urgentSplit = tooClose;
                    goalX = tooClose ? repulseX : obs.Match.SafeRingCenterX;
                    goalZ = tooClose ? repulseZ : obs.Match.SafeRingCenterZ;
                    hasGoal = true;
                }
            }

            if (!hasGoal && distFromCenter > safeLimit)
            {
                goalX = obs.Match.SafeRingCenterX;
                goalZ = obs.Match.SafeRingCenterZ;
                hasGoal = true;
            }
            else if (!hasGoal)
            {
                float bestScore = float.PositiveInfinity;
                float footRadius = OrbitalPodPreset.GetContender(obs.Match.MapKind).PodFootRadius;
                float dropRange = obs.Self.SquadSize > 1 ? 85f : 220f;
                bool fullDurability = (obs.Self.MaxCoreHp <= 0f || obs.Self.CoreHp >= obs.Self.MaxCoreHp - 0.5f)
                    && obs.Self.TotalArmorRatio >= 0.995f;
                for (int i = 0; i < obs.VisibleDrops.Length; i++)
                {
                    ref readonly var d = ref obs.VisibleDrops[i];
                    if (d.RepairKind != FieldRepairKind.None && fullDurability)
                    {
                        continue;
                    }
                    if (!obs.Self.AllowFlatRoofLanding && obs.World.IsPointBlocked(d.X, d.Z, footRadius))
                    {
                        continue;
                    }
                    if (obs.Self.SquadSize > 1 && IsTooCloseToSquadmate(in obs, d.X, d.Z, 16.5f, out _, out _))
                    {
                        continue;
                    }
                    float dx = d.X - podPos.X;
                    float dz = d.Z - podPos.Z;
                    float distSq = dx * dx + dz * dz;
                    if (distSq > dropRange * dropRange)
                    {
                        continue;
                    }
                    float score = MathF.Sqrt(distSq) * (d.Chassis is not null ? 0.45f : 0.85f);
                    if (score < bestScore)
                    {
                        bestScore = score;
                        goalX = d.X;
                        goalZ = d.Z;
                        hasGoal = true;
                    }
                }
            }

            if (hasGoal)
            {
                float dx = goalX - podPos.X;
                float dz = goalZ - podPos.Z;
                float len = MathF.Sqrt(dx * dx + dz * dz);
                if (len > (urgentSplit ? 0.5f : 4f))
                {
                    float throttle = urgentSplit
                        ? Math.Clamp(len * 0.16f, 0.5f, 1.0f)
                        : Math.Clamp(len * 0.04f, 0.25f, 0.65f);
                    return new BotDecision(
                        Throttle: throttle,
                        Steer: 0f,
                        AimWorldX: goalX,
                        AimWorldZ: goalZ,
                        Fire: false);
                }
            }

            return HoldPodCourse(in obs);
        }

        private static (float FwdOffset, float SideOffset) GetFormationOffset(int rank) => rank switch
        {
            0 => (8f, 0f),
            1 => (-6f, -18f),
            2 => (-6f, 18f),
            3 => (-20f, 0f),
            _ => (-20f - (rank - 3) * 14f, 0f)
        };

        private static BotDecision HoldPodCourse(in BotObservation obs)
        {
            Vector3 podPos = obs.Self.PodPosition;
            Vector2 fwd = obs.Self.PodLookForward.LengthSquared() < 1e-4f
                ? new Vector2(MathF.Sin(obs.Self.PodYaw), MathF.Cos(obs.Self.PodYaw))
                : Vector2.Normalize(obs.Self.PodLookForward);
            return new BotDecision(
                Throttle: 0f,
                Steer: 0f,
                AimWorldX: podPos.X + fwd.X * 10f,
                AimWorldZ: podPos.Z + fwd.Y * 10f,
                Fire: false);
        }

        private static bool IsTooCloseToSquadmate(
            in BotObservation obs,
            float x,
            float z,
            float minDist,
            out float repulseX,
            out float repulseZ)
        {
            repulseX = x;
            repulseZ = z;
            float minSq = minDist * minDist;
            float sumRx = 0f;
            float sumRz = 0f;
            bool any = false;

            for (int i = 0; i < obs.Allies.Length; i++)
            {
                ref readonly var ally = ref obs.Allies[i];
                if (!ally.InDropPod)
                {
                    continue;
                }
                float dx = x - ally.PodPosition.X;
                float dz = z - ally.PodPosition.Z;
                float d2 = dx * dx + dz * dz;
                if (d2 < minSq)
                {
                    any = true;
                    float len = MathF.Sqrt(d2);
                    if (len > 0.05f)
                    {
                        sumRx += dx / len;
                        sumRz += dz / len;
                    }
                    else
                    {
                        float ang = obs.Self.SlotId * 2.094f;
                        sumRx += MathF.Cos(ang);
                        sumRz += MathF.Sin(ang);
                    }
                }
            }

            if (!any)
            {
                return false;
            }

            float rLen = MathF.Sqrt(sumRx * sumRx + sumRz * sumRz);
            if (rLen > 1e-4f)
            {
                repulseX = x + (sumRx / rLen) * 20f;
                repulseZ = z + (sumRz / rLen) * 20f;
            }
            return true;
        }
    }
}
