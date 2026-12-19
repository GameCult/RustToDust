using System;
using System.Numerics;
using RustToDust.ArenaBots.Common;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBots.Brains.Utility
{
    /// <summary>
    /// Multi-consideration continuous response-curve Utility AI with compensation factor,
    /// per-group thermal cycling, CPA/mine ordnance evasion, and urban cover/peek selection.
    /// </summary>
    public sealed class UtilityBrain : IBotBrain
    {
        private enum UtilityAction
        {
            None = 0,
            EscapeRing,
            DodgeOrdnance,
            CoverVent,
            RepositionPeek,
            ScavengeChassis,
            ScavengeModule,
            ScavengeRepair,
            EngageStandOff,
            EngagePress,
            HuntContact,
            SquadRegroup,
            PatrolSafeZone
        }

        private readonly string _id;
        private readonly UtilityStrategyConfig _config;
        private readonly ContenderTuning _tuning;
        private readonly LoadoutPreference _loadoutPref;
        private readonly BotNavigationController _nav = new();
        private readonly BotGunneryController _gunnery = new();
        private BotThermalController _thermal;
        private BotCornerPeekController _cornerPeek;

        private UtilityAction _activeAction = UtilityAction.None;
        private float _strafeSign = 1f;
        private float _strafeFlipTimer;

        private float _coverCacheTimer;
        private int _cachedCoverTargetId = -1;
        private int _cachedCoverMode;
        private bool _hasCachedCover;
        private float _cachedCoverX;
        private float _cachedCoverZ;

        public UtilityBrain(string id, UtilityStrategyConfig config)
            : this(id, config, null)
        {
        }

        public UtilityBrain(string id, UtilityStrategyConfig config, ContenderTuning? tuning)
        {
            if (!BotRegistry.IsValidBotId(id))
            {
                throw new ArgumentException($"Invalid botId '{id}'.", nameof(id));
            }
            ArgumentNullException.ThrowIfNull(config);
            config.Validate();

            _id = id;
            _config = config;
            _tuning = tuning ?? ContenderTuning.Neutral;
            _gunnery.ConfigureTuning(tuning);

            LoadoutPreference basePref = config.StrategyId switch
            {
                BotStrategyId.KiteSniper => new LoadoutPreference(RangeWeight: 1.65f, DamageWeight: 1.15f, CoolingWeight: 1.1f, ArmorWeight: 0.8f),
                BotStrategyId.ThermalBrawler => new LoadoutPreference(RangeWeight: 0.75f, DamageWeight: 1.45f, CoolingWeight: 1.55f, ArmorWeight: 1.35f),
                BotStrategyId.SalvageScavenger => new LoadoutPreference(RangeWeight: 1.1f, DamageWeight: 1.25f, CoolingWeight: 1.15f, ArmorWeight: 1.15f),
                _ => new LoadoutPreference(RangeWeight: 1.25f, DamageWeight: 1.20f, CoolingWeight: 1.20f, ArmorWeight: 1.15f)
            };
            _loadoutPref = _tuning.IsNeutral
                ? basePref
                : basePref with
                {
                    CoolingWeight = basePref.CoolingWeight * Math.Clamp(_tuning.CoolingWeight, 0.45f, 1.85f),
                    WeaponAffinity = _tuning.WeaponAffinity,
                    ChassisPref = _tuning.ChassisPref,
                    LootGreed = _tuning.LootGreed > 0f ? _tuning.LootGreed : 1.0f,
                    ChassisUpgradeBias = _tuning.ChassisUpgradeBias > 0f ? _tuning.ChassisUpgradeBias : 1.0f
                };
        }

        public string Id => _id;
        public UtilityStrategyConfig Config => _config;

        public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind)
        {
            _nav.Reset(slotId);
            _gunnery.Reset(0f);
            _thermal.Reset();
            _cornerPeek.Reset();
            _activeAction = UtilityAction.None;
            _strafeSign = ((slotId ^ matchSeed) & 1) == 0 ? 1f : -1f;
            _strafeFlipTimer = 1.9f + (slotId % 3) * 0.4f;
            _coverCacheTimer = 0f;
            _cachedCoverTargetId = -1;
            _cachedCoverMode = 0;
            _hasCachedCover = false;
        }

        public BotDecision Decide(in BotObservation obs)
        {
            bool poseJump = _nav.BeginTick(in obs);
            _gunnery.SyncTick(in obs, poseJump);
            if (poseJump)
            {
                _cornerPeek.Reset();
                _coverCacheTimer = 0f;
                _cachedCoverTargetId = -1;
                _cachedCoverMode = 0;
                _hasCachedCover = false;
            }

            if (obs.Self.InDropPod)
            {
                float dropBias = Math.Clamp(0.65f / MathF.Max(0.4f, _config.ChassisUpgradeWeight), 0.25f, 0.85f);
                return BotNavigationController.DecideDropPod(in obs, dropBias, _tuning.IsNeutral ? null : _tuning);
            }

            float dt = obs.Match.Dt;
            _strafeFlipTimer -= dt;
            if (_strafeFlipTimer <= 0f)
            {
                _strafeSign = -_strafeSign;
                _strafeFlipTimer = 2.1f;
            }
            if (_coverCacheTimer > 0f)
            {
                _coverCacheTimer = MathF.Max(0f, _coverCacheTimer - dt);
            }

            // 1. Cargo equipping & live weapon-archetype classification
            var (equipCargoIndex, equipHardpointId) = BotLoadoutHelpers.SelectCargoEquip(in obs, _loadoutPref);
            WeaponLoadoutProfile loadout = BotWeaponClassifier.Classify(obs.Mounted, _config.StrategyId);
            float effectiveRangeRatio = Math.Clamp(
                BotWeaponClassifier.BlendStandOffRatio(_config.PreferredRangeRatio, in loadout) + _tuning.PreferredRangeBias,
                0.18f,
                0.96f);

            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            Vector3 eyePos = new(selfX, MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis), selfZ);
            float ringMargin = BotTacticalQueries.ComputeRingSafetyMargin(in obs);
            float safeLimit = MathF.Max(30f, obs.Match.SafeRingRadius - _config.RingPanicBufferM);
            float maxWeaponRange = BotBallistics.ComputeEffectiveMaxWeaponRange(obs.Mounted);

            // 2. Sense targets, ordnance threats, drops, contact, squad cohesion
            float focusBonus = _tuning.IsNeutral
                ? _config.FocusFireBonus
                : Math.Clamp(_config.FocusFireBonus * _tuning.FocusSkill, 0.85f, 3.25f);
            TacticalTargetResult targetRes = BotTacticalQueries.SelectTacticalTarget(in obs, maxWeaponRange, focusBonus);
            BotVisibleSpectator? bestSpec = !targetRes.HasTarget
                ? BotTacticalQueries.SelectThreatSpectator(in obs, maxWeaponRange)
                : null;

            float thermalHold = _tuning.ThermalHoldTarget > 0f
                ? Math.Clamp((_config.ThermalHoldRatio + _tuning.ThermalHoldTarget) * 0.5f, 0.65f, 0.98f)
                : _config.ThermalHoldRatio;
            float thermalResume = _tuning.ThermalHoldTarget > 0f
                ? Math.Clamp(thermalHold - 0.16f, 0.35f, 0.90f)
                : _config.ThermalResumeRatio;

            WeaponFirePlan firePlan;
            if (targetRes.HasTarget)
            {
                bool finishPush = targetRes.Target.CoreHpRatio <= _config.AggressivePushHpRatio;
                float rawPitch = MatchRules.ComputeLocalPitchDeg(targetRes.Target.AimPosition - eyePos, obs.Self.Rotation);
                firePlan = _thermal.Evaluate(
                    in obs,
                    targetRes.Distance,
                    rawPitch,
                    thermalHold,
                    thermalResume,
                    finishPush);
            }
            else if (bestSpec.HasValue)
            {
                float specDist = Vector3.Distance(obs.Self.Position, bestSpec.Value.Position);
                float rawPitch = MatchRules.ComputeLocalPitchDeg(bestSpec.Value.AimPosition - eyePos, obs.Self.Rotation);
                firePlan = _thermal.Evaluate(
                    in obs,
                    specDist,
                    rawPitch,
                    thermalHold,
                    thermalResume,
                    killPush: false);
            }
            else
            {
                firePlan = _thermal.Evaluate(
                    in obs,
                    0f,
                    float.NaN,
                    thermalHold,
                    thermalResume,
                    killPush: false);
            }

            OrdnanceThreatAssessment ordThreat = BotTacticalQueries.AssessOrdnanceThreat(in obs, 58f);

            BotTacticalQueries.FindBestSafeDrops(
                in obs,
                safeLimit,
                maxSearchDist: 340f,
                _config.ChassisUpgradeWeight * (_tuning.ChassisUpgradeBias > 0f ? _tuning.ChassisUpgradeBias : 1.0f),
                _loadoutPref,
                _nav,
                out BotVisibleDrop? bestChassisDrop,
                out float chassisDropScore,
                out float chassisDropDist,
                out BotVisibleDrop? bestModuleDrop,
                out float moduleDropScore,
                out float moduleDropDist,
                out BotVisibleDrop? bestRepairDrop,
                out float repairDropScore,
                out float repairDropDist);

            bool hasContact = BotTacticalQueries.FindBestContact(in obs, out float contactX, out float contactZ, out float contactDist);
            bool needRegroup = BotTacticalQueries.TryComputeSquadCohesionGoal(in obs, 64f, out float allyGoalX, out float allyGoalZ);

            float selfHpRatio = obs.Self.MaxCoreHp > 0f ? Math.Clamp(obs.Self.CoreHp / obs.Self.MaxCoreHp, 0f, 1f) : 1f;
            float selfDurability = 0.65f * selfHpRatio + 0.35f * obs.Self.TotalArmorRatio;
            bool lowHpCover = selfDurability < 0.42f && obs.Self.DetectedByCount >= 2;

            float preferredCombatRange = Math.Clamp(maxWeaponRange * effectiveRangeRatio, 36f, 325f);
            BotVisibleContender peekTarget = targetRes.HasTarget ? targetRes.Target : default;
            CornerPeekCommand peekCmd = _cornerPeek.Step(
                in obs,
                in loadout,
                in firePlan,
                hasTarget: targetRes.HasTarget,
                in peekTarget,
                targetRes.HasTarget && targetRes.HasLineOfSight,
                preferredCombatRange,
                _config.RingPanicBufferM,
                suppressPeekOut: lowHpCover);

            // 3. Urban cover / peek sampling (cached 0.35s per target/mode; skipped when cadence corner-peek already owns edge)
            bool wantCoverVent = targetRes.HasTarget && (firePlan.AllUsableWeaponsHot || lowHpCover);
            bool needCoverSample = wantCoverVent && !peekCmd.IsActive;
            bool wantPeekLos = targetRes.HasTarget && !wantCoverVent && !targetRes.HasLineOfSight && !peekCmd.IsActive;

            if (targetRes.HasTarget && (needCoverSample || wantPeekLos))
            {
                int desiredMode = needCoverSample ? 1 : 2;
                if (_coverCacheTimer <= 0f || _cachedCoverTargetId != targetRes.Target.SlotId || _cachedCoverMode != desiredMode)
                {
                    _cachedCoverTargetId = targetRes.Target.SlotId;
                    _cachedCoverMode = desiredMode;
                    _coverCacheTimer = 0.35f;
                    _hasCachedCover = needCoverSample
                        ? BotTacticalQueries.TryFindUrbanCoverPoint(
                            in obs,
                            targetRes.Target.AimPosition,
                            out _cachedCoverX,
                            out _cachedCoverZ,
                            _config.RingPanicBufferM)
                        : BotTacticalQueries.TryFindUrbanPeekPoint(
                            in obs,
                            targetRes.Target.AimPosition,
                            out _cachedCoverX,
                            out _cachedCoverZ,
                            _config.RingPanicBufferM);
                }
            }
            else
            {
                _hasCachedCover = false;
                _cachedCoverMode = 0;
            }

            // 4. Score all continuous considerations with geometric-mean compensation + hysteresis
            int weaponCount = BotLoadoutHelpers.CountOperationalWeapons(obs.Mounted);
            bool needsGear = string.Equals(obs.Self.Chassis.Id, "jackal", StringComparison.OrdinalIgnoreCase) || weaponCount < 2;
            float thermalHeadroom = Math.Clamp(1f - firePlan.AggregateThermalPressure, 0f, 1f);
            float foeDist = targetRes.HasTarget ? targetRes.Distance : 999f;

            float sEscapeRing = ScoreEscapeRing(in obs, ringMargin);
            float sDodge = ordThreat.HasThreat ? ScoreDodge(ordThreat.NearestDist, ordThreat.Urgency, selfDurability) : 0f;
            float sCoverVent = wantCoverVent && (peekCmd.IsActive || _hasCachedCover)
                ? ScoreCoverVent(firePlan.AllUsableWeaponsHot, selfDurability, obs.Self.DetectedByCount) * Math.Clamp(_tuning.CoolingWeight, 0.55f, 1.55f)
                : 0f;
            float sRepositionPeek = wantPeekLos && _hasCachedCover
                ? ScoreRepositionPeek(targetRes.Distance, maxWeaponRange)
                : 0f;
            float sScavengeChassis = bestChassisDrop.HasValue && _nav.ScavengeCooldown <= 0f
                ? ScoreScavengeChassis(chassisDropScore, chassisDropDist, needsGear, foeDist, bestChassisDrop.Value.IsContested)
                : 0f;
            float sScavengeModule = bestModuleDrop.HasValue && _nav.ScavengeCooldown <= 0f
                ? ScoreScavengeModule(moduleDropScore, moduleDropDist, needsGear, foeDist, bestModuleDrop.Value.IsContested)
                : 0f;
            float sScavengeRepair = bestRepairDrop.HasValue && _nav.ScavengeCooldown <= 0f
                ? ScoreScavengeRepair(bestRepairDrop.Value, repairDropScore, repairDropDist, selfDurability, foeDist)
                : 0f;

            // Yield RingEscape below an already RingRisk-approved chassis upgrade or critical repair while aggro is low.
            bool hasCriticalRepair = bestRepairDrop.HasValue &&
                                     bestRepairDrop.Value.RepairKind == FieldRepairKind.InstantCoreKit;
            float approvedExcursionScore = MathF.Max(sScavengeChassis, hasCriticalRepair ? sScavengeRepair : 0f);
            if (sEscapeRing >= 1.10f && approvedExcursionScore > 0f)
            {
                sEscapeRing = MathF.Max(sEscapeRing, approvedExcursionScore + _config.ActionHysteresis + 0.10f);
            }
            else if (sEscapeRing < 1.10f && approvedExcursionScore > 0f)
            {
                float maxEscapeWhileDipping = MathF.Max(0f, approvedExcursionScore - _config.ActionHysteresis - 0.05f);
                sEscapeRing = MathF.Min(sEscapeRing, maxEscapeWhileDipping);
            }
            float sEngageStandOff = targetRes.HasTarget
                ? ScoreEngageStandOff(targetRes.Target, targetRes.Distance, maxWeaponRange, effectiveRangeRatio, selfDurability, thermalHeadroom)
                : 0f;
            float sEngagePress = targetRes.HasTarget
                ? ScoreEngagePress(targetRes.Target, targetRes.Distance, maxWeaponRange, effectiveRangeRatio, loadout.PrimaryArchetype, selfDurability, thermalHeadroom)
                : 0f;
            float sHunt = !targetRes.HasTarget && hasContact
                ? ScoreHuntContact(contactDist, ringMargin)
                : 0f;
            float sRegroup = needRegroup && !targetRes.HasTarget ? 0.56f : 0f;
            float sPatrol = 0.28f;

            UtilityAction chosen = SelectBestAction(
                sEscapeRing,
                sDodge,
                sCoverVent,
                sRepositionPeek,
                sScavengeChassis,
                sScavengeModule,
                sScavengeRepair,
                sEngageStandOff,
                sEngagePress,
                sHunt,
                sRegroup,
                sPatrol);
            _activeAction = chosen;

            // 5. Execute chosen utility action -> (goalX, goalZ, chasedDropId, interactPickup)
            float goalX = obs.Match.SafeRingCenterX;
            float goalZ = obs.Match.SafeRingCenterZ;
            int? chasedDropId = null;
            bool interactPickup = false;
            bool holdChassisSwap = false;
            int? preferredSwapDropId = null;
            bool slowApproach = false;
            bool ringGoal = false;
            bool allowReverseStep = false;
            bool applyCornerPeekFireGate = false;

            switch (chosen)
            {
                case UtilityAction.EscapeRing:
                    goalX = obs.Match.SafeRingCenterX;
                    goalZ = obs.Match.SafeRingCenterZ;
                    ringGoal = true;
                    break;

                case UtilityAction.DodgeOrdnance:
                    goalX = selfX + ordThreat.EscapeX * 18f;
                    goalZ = selfZ + ordThreat.EscapeZ * 18f;
                    break;

                case UtilityAction.CoverVent:
                    if (peekCmd.IsActive && (!lowHpCover || peekCmd.Phase is CornerPeekPhase.HoldCover or CornerPeekPhase.RetreatCover))
                    {
                        goalX = peekCmd.GoalX;
                        goalZ = peekCmd.GoalZ;
                        slowApproach = peekCmd.SlowApproach;
                        allowReverseStep = peekCmd.AllowReverseStep;
                        applyCornerPeekFireGate = true;
                    }
                    else
                    {
                        goalX = _cachedCoverX;
                        goalZ = _cachedCoverZ;
                    }
                    RingRisk.ClampDriftGoal(in obs, ref goalX, ref goalZ);
                    break;

                case UtilityAction.RepositionPeek:
                    if (peekCmd.IsActive)
                    {
                        goalX = peekCmd.GoalX;
                        goalZ = peekCmd.GoalZ;
                        slowApproach = peekCmd.SlowApproach;
                        allowReverseStep = peekCmd.AllowReverseStep;
                        applyCornerPeekFireGate = true;
                    }
                    else
                    {
                        goalX = _cachedCoverX;
                        goalZ = _cachedCoverZ;
                    }
                    RingRisk.ClampDriftGoal(in obs, ref goalX, ref goalZ);
                    break;

                case UtilityAction.ScavengeChassis when bestChassisDrop.HasValue:
                {
                    var d = bestChassisDrop.Value;
                    goalX = d.X;
                    goalZ = d.Z;
                    chasedDropId = d.DropId;
                    slowApproach = true;
                    if (chassisDropDist <= 7.0f)
                    {
                        holdChassisSwap = true;
                        preferredSwapDropId = d.DropId;
                    }
                    break;
                }

                case UtilityAction.ScavengeModule when bestModuleDrop.HasValue:
                {
                    var d = bestModuleDrop.Value;
                    goalX = d.X;
                    goalZ = d.Z;
                    chasedDropId = d.DropId;
                    slowApproach = true;
                    if (moduleDropDist <= 7.0f)
                    {
                        interactPickup = true;
                        preferredSwapDropId = d.DropId;
                        _nav.SetScavengeCooldown(1.8f);
                    }
                    break;
                }

                case UtilityAction.ScavengeRepair when bestRepairDrop.HasValue:
                {
                    var d = bestRepairDrop.Value;
                    goalX = d.X;
                    goalZ = d.Z;
                    chasedDropId = d.DropId;
                    break;
                }

                case UtilityAction.EngageStandOff when targetRes.HasTarget:
                {
                    if (peekCmd.IsActive)
                    {
                        goalX = peekCmd.GoalX;
                        goalZ = peekCmd.GoalZ;
                        slowApproach = peekCmd.SlowApproach;
                        allowReverseStep = peekCmd.AllowReverseStep;
                        applyCornerPeekFireGate = true;
                    }
                    else
                    {
                        var foe = targetRes.Target;
                        float desiredRange = Math.Clamp(maxWeaponRange * effectiveRangeRatio, 36f, 325f);
                        if (obs.Self.AllWeaponsOutOfArc || firePlan.AllUsableWeaponsHot || selfDurability < 0.45f)
                        {
                            desiredRange = MathF.Min(maxWeaponRange * 0.90f, desiredRange * 1.18f);
                        }
                        (goalX, goalZ) = BotTacticalQueries.ComputeTacticalCombatGoal(
                            in obs,
                            in foe,
                            desiredRange,
                            strafeRadians: 0.56f,
                            _strafeSign,
                            _config.RingPanicBufferM);
                    }
                    RingRisk.ClampDriftGoal(in obs, ref goalX, ref goalZ);
                    break;
                }

                case UtilityAction.EngagePress when targetRes.HasTarget:
                {
                    if (peekCmd.IsActive)
                    {
                        goalX = peekCmd.GoalX;
                        goalZ = peekCmd.GoalZ;
                        slowApproach = peekCmd.SlowApproach;
                        allowReverseStep = peekCmd.AllowReverseStep;
                        applyCornerPeekFireGate = true;
                    }
                    else
                    {
                        var foe = targetRes.Target;
                        float pressRange = Math.Clamp(maxWeaponRange * (effectiveRangeRatio * 0.62f), 30f, 165f);
                        (goalX, goalZ) = BotTacticalQueries.ComputeTacticalCombatGoal(
                            in obs,
                            in foe,
                            pressRange,
                            strafeRadians: 0.34f,
                            _strafeSign,
                            _config.RingPanicBufferM);
                    }
                    RingRisk.ClampDriftGoal(in obs, ref goalX, ref goalZ);
                    break;
                }

                case UtilityAction.HuntContact:
                    if (peekCmd.IsActive)
                    {
                        goalX = peekCmd.GoalX;
                        goalZ = peekCmd.GoalZ;
                        slowApproach = peekCmd.SlowApproach;
                        allowReverseStep = peekCmd.AllowReverseStep;
                        applyCornerPeekFireGate = true;
                    }
                    else
                    {
                        goalX = contactX;
                        goalZ = contactZ;
                    }
                    RingRisk.ClampDriftGoal(in obs, ref goalX, ref goalZ);
                    break;

                case UtilityAction.SquadRegroup:
                    goalX = allyGoalX;
                    goalZ = allyGoalZ;
                    RingRisk.ClampDriftGoal(in obs, ref goalX, ref goalZ);
                    break;

                default:
                    if (peekCmd.IsActive)
                    {
                        goalX = peekCmd.GoalX;
                        goalZ = peekCmd.GoalZ;
                        slowApproach = peekCmd.SlowApproach;
                        allowReverseStep = peekCmd.AllowReverseStep;
                        applyCornerPeekFireGate = true;
                    }
                    else
                    {
                        ComputePatrolGoal(in obs, safeLimit, out goalX, out goalZ);
                    }
                    RingRisk.ClampDriftGoal(in obs, ref goalX, ref goalZ);
                    break;
            }

            // Opportunistic module tap or chassis hold when passing right over a valuable drop
            if (!interactPickup && !holdChassisSwap && _nav.ScavengeCooldown <= 0f)
            {
                if (bestChassisDrop.HasValue && chassisDropDist <= 6.8f)
                {
                    holdChassisSwap = true;
                    preferredSwapDropId = bestChassisDrop.Value.DropId;
                }
                else if (bestModuleDrop.HasValue && moduleDropDist <= 6.5f)
                {
                    interactPickup = true;
                    preferredSwapDropId = bestModuleDrop.Value.DropId;
                    _nav.SetScavengeCooldown(1.6f);
                }
            }

            _nav.TrackChasedDrop(chasedDropId, dt);

            // 6. Ballistic aiming & per-group firing discipline
            float lookAimX = selfX + MathF.Sin(obs.Self.Yaw) * 40f;
            float lookAimZ = selfZ + MathF.Cos(obs.Self.Yaw) * 40f;
            int? diagTargetId = null;

            if (targetRes.HasTarget)
            {
                diagTargetId = targetRes.Target.SlotId;
                lookAimX = targetRes.Target.AimPosition.X;
                lookAimZ = targetRes.Target.AimPosition.Z;
            }
            else if (peekCmd.IsActive &&
                     BotTacticalQueries.TryFindCornerPeekGhostTarget(in obs, _cornerPeek.CachedTargetId, 4.5f, out _, out Vector3 ghostAim))
            {
                lookAimX = ghostAim.X;
                lookAimZ = ghostAim.Z;
            }
            else if (bestSpec.HasValue)
            {
                lookAimX = bestSpec.Value.AimPosition.X;
                lookAimZ = bestSpec.Value.AimPosition.Z;
            }
            else if (obs.Self.DetectedByCount > 0 && obs.GunfirePings.Length > 0)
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

            var steerOut = _nav.SteerTowardGoal(
                in obs,
                goalX,
                goalZ,
                targetRes.HasTarget,
                lookAimX,
                lookAimZ,
                chasedDropId,
                slowApproach,
                ringGoal: ringGoal,
                allowReverseStep: allowReverseStep);

            float aimX;
            float aimY;
            float aimZ;
            bool wantFire = false;
            byte emitFireMask = 0;

            if (targetRes.HasTarget)
            {
                var foe = targetRes.Target;
                bool turretCleared = _gunnery.StepTargetAim(
                    in obs,
                    targetTrackerId: foe.SlotId,
                    rawTargetAimPos: foe.AimPosition,
                    rawTargetVel: foe.Velocity,
                    targetDist: targetRes.Distance,
                    allowedGroupMask: firePlan.FireGroupMask,
                    steer: steerOut.Steer,
                    out aimX,
                    out aimY,
                    out aimZ,
                    out bool hasReadyInArc,
                    out float selectedRange,
                    out _);

                bool allyInLof = BotTacticalQueries.HasAllyInLineOfFire(in obs, eyePos, foe.AimPosition);
                bool peekAllowsFire = !applyCornerPeekFireGate || !peekCmd.SuppressFire;
                wantFire = turretCleared &&
                           peekAllowsFire &&
                           firePlan.AnyWeaponToFire &&
                           hasReadyInArc &&
                           !allyInLof &&
                           targetRes.Distance <= MathF.Min(selectedRange * 1.04f, BotGunneryController.MaxBotEngageRangeM) &&
                           targetRes.HasLineOfSight;
                emitFireMask = wantFire ? firePlan.FireGroupMask : (byte)0;
            }
            else if (bestSpec.HasValue)
            {
                var spec = bestSpec.Value;
                float specDist = Vector3.Distance(obs.Self.Position, spec.Position);
                bool turretCleared = _gunnery.StepTargetAim(
                    in obs,
                    targetTrackerId: BotGunneryController.SpectatorTrackerIdOffset + spec.SpectatorId,
                    rawTargetAimPos: spec.AimPosition,
                    rawTargetVel: spec.Velocity,
                    targetDist: specDist,
                    allowedGroupMask: firePlan.FireGroupMask,
                    steer: steerOut.Steer,
                    out aimX,
                    out aimY,
                    out aimZ,
                    out bool hasReadyInArc,
                    out float selectedRange,
                    out _);

                bool allyInLof = BotTacticalQueries.HasAllyInLineOfFire(in obs, eyePos, spec.AimPosition);
                wantFire = turretCleared &&
                           firePlan.AnyWeaponToFire &&
                           hasReadyInArc &&
                           !allyInLof &&
                           specDist <= MathF.Min(selectedRange * 1.02f, BotGunneryController.MaxBotEngageRangeM) &&
                           obs.World.HasLineOfSight(eyePos.X, eyePos.Y, eyePos.Z, spec.AimPosition.X, spec.AimPosition.Y, spec.AimPosition.Z);
                emitFireMask = wantFire ? firePlan.FireGroupMask : (byte)0;
            }
            else
            {
                _gunnery.StepIdle(
                    in obs,
                    lookAimX: lookAimX,
                    lookAimZ: lookAimZ,
                    steer: steerOut.Steer,
                    out aimX,
                    out aimY,
                    out aimZ);
            }

            bool emergencyThreat = chosen == UtilityAction.EscapeRing || chosen == UtilityAction.DodgeOrdnance;
            var (holdForRepair, useRepairPatch, useNanokit) = BotLoadoutHelpers.EvaluateStoredRepairIntent(in obs, emergencyThreat);
            float throttleOut = holdForRepair ? 0f : steerOut.Throttle;
            float steerCmdOut = holdForRepair ? 0f : steerOut.Steer;
            bool brakeOut = holdForRepair || (holdChassisSwap && chassisDropDist <= 5.5f);

            return new BotDecision(
                Throttle: throttleOut,
                Steer: steerCmdOut,
                AimWorldX: aimX,
                AimWorldZ: aimZ,
                Fire: wantFire,
                Brake: brakeOut,
                AimWorldY: aimY,
                VerticalThrottle: holdForRepair ? 0f : steerOut.VerticalThrottle,
                InteractPickup: interactPickup,
                PreferredSwapDropId: preferredSwapDropId,
                EquipCargoIndex: equipCargoIndex,
                EquipHardpointId: equipHardpointId,
                ExtraSpreadRad: _gunnery.DynamicSpreadRad,
                DiagnosticTargetContenderId: diagTargetId,
                FireGroupMask: emitFireMask,
                HoldChassisSwap: holdChassisSwap,
                UseRepairPatch: useRepairPatch,
                UseNanokit: useNanokit);
        }

        private float ScoreEscapeRing(in BotObservation obs, float ringMargin) =>
            RingRisk.ComputeEscapeUrgency(in obs, ringMargin, _config.RingPanicBufferM);

        private float ScoreDodge(float threatDist, float threatUrgency, float selfDurability)
        {
            float prox = Math.Clamp(1f - threatDist / 60f, 0.15f, 1f);
            float vuln = Math.Clamp(1.25f - 0.5f * selfDurability, 0.6f, 1.25f);
            float dodgeSkill = _tuning.DodgeSkill > 0f ? _tuning.DodgeSkill : 1.0f;
            return CompensatedScore(prox, vuln) * Math.Clamp(threatUrgency, 0.55f, 1.35f) * _config.OrdnanceDodgeWeight * dodgeSkill;
        }

        private static float ScoreCoverVent(bool allHot, float selfDurability, int detectedByCount)
        {
            if (allHot)
            {
                return 0.88f;
            }
            float threat = Math.Clamp(detectedByCount * 0.35f, 0.4f, 1f);
            float hurt = Math.Clamp((0.50f - selfDurability) * 2.2f, 0.2f, 1f);
            return CompensatedScore(threat, hurt) * 0.92f;
        }

        private static float ScoreRepositionPeek(float targetDist, float maxWeaponRange)
        {
            float rangeFit = Math.Clamp(1.1f - targetDist / MathF.Max(80f, maxWeaponRange * 1.4f), 0.45f, 1f);
            return 0.86f * rangeFit;
        }

        private float ScoreScavengeChassis(float utility, float dist, bool needsGear, float foeDist, bool isContested)
        {
            float distScale = isContested ? 760f : (needsGear ? 340f : 195f);
            float distCurve = Math.Clamp(1f - dist / distScale, isContested ? 0.25f : 0.05f, 1f);
            float safetyCurve = Math.Clamp((foeDist - 35f) / 90f, 0.25f, 1f);
            float needBoost = needsGear ? 1.25f : (isContested ? 1.18f : 0.90f);
            float baseScore = CompensatedScore(Math.Clamp(utility * 0.7f, 0.1f, 1f), distCurve, safetyCurve);
            float greedMult = _tuning.IsNeutral ? 1f : Math.Clamp(_tuning.ChassisUpgradeBias * (0.7f + 0.3f * _tuning.LootGreed), 0.55f, 1.85f);
            return baseScore * needBoost * Math.Clamp(_config.ChassisUpgradeWeight * 0.72f, 0.25f, 1.45f) * greedMult;
        }

        private float ScoreScavengeModule(float utility, float dist, bool needsGear, float foeDist, bool isContested)
        {
            float distScale = isContested ? 650f : (needsGear ? 280f : 160f);
            float distCurve = Math.Clamp(1f - dist / distScale, isContested ? 0.20f : 0.05f, 1f);
            float safetyCurve = Math.Clamp((foeDist - 40f) / 100f, 0.2f, 1f);
            float baseScore = CompensatedScore(Math.Clamp(utility * 0.75f, 0.1f, 1f), distCurve, safetyCurve);
            float greedMult = _tuning.LootGreed > 0f ? _tuning.LootGreed : 1.0f;
            return baseScore * _config.ScavengeDesire * greedMult * (needsGear ? 1.15f : (isContested ? 1.08f : 0.85f));
        }

        private static float ScoreScavengeRepair(
            in BotVisibleDrop drop,
            float utility,
            float dist,
            float selfDurability,
            float foeDist)
        {
            float missing = Math.Clamp(1f - selfDurability, 0f, 1f);
            if (missing < 0.06f)
            {
                return 0f;
            }
            bool isInstant = drop.RepairKind == FieldRepairKind.InstantCoreKit;
            float distScale = drop.IsContested ? 560f : (isInstant ? 280f : 220f);
            float distCurve = Math.Clamp(1f - dist / distScale, 0.12f, 1f);
            float urgency = Math.Clamp(missing * (isInstant ? 1.95f : 1.45f), 0.12f, 1f);
            float safetyCurve = (isInstant && dist < 85f)
                ? 0.92f
                : Math.Clamp((foeDist - 25f) / 80f, 0.30f, 1f);
            float baseScore = CompensatedScore(Math.Clamp(utility * 0.45f, 0.15f, 1f), distCurve, urgency, safetyCurve);
            float boost = (isInstant ? 1.42f : 1.18f) * (drop.IsContested ? 1.12f : 1.0f);
            return Math.Clamp(baseScore * boost, 0f, 1.18f);
        }

        private float ScoreEngageStandOff(
            in BotVisibleContender foe,
            float foeDist,
            float maxWeaponRange,
            float effectiveRangeRatio,
            float selfDurability,
            float thermalHeadroom)
        {
            float rangeScore = Math.Clamp(1.1f - MathF.Abs(foeDist / MathF.Max(40f, maxWeaponRange) - effectiveRangeRatio), 0.2f, 1f);
            float targetWeak = Math.Clamp(1.05f - 0.45f * foe.CoreHpRatio, 0.45f, 1f);
            float coolFactor = Math.Clamp(0.45f + 0.55f * thermalHeadroom, 0.35f, 1f);
            float standOffBias = 0.55f + 0.45f * effectiveRangeRatio;
            float flankBias = _tuning.IsNeutral ? 1f : Math.Clamp(0.85f + 0.15f * _tuning.FlankSkill, 0.75f, 1.25f);
            return CompensatedScore(rangeScore, targetWeak, coolFactor) * standOffBias * (0.85f + 0.25f * selfDurability) * flankBias;
        }

        private float ScoreEngagePress(
            in BotVisibleContender foe,
            float foeDist,
            float maxWeaponRange,
            float effectiveRangeRatio,
            BotWeaponArchetype archetype,
            float selfDurability,
            float thermalHeadroom)
        {
            float foeHurt = foe.CoreHpRatio <= _config.AggressivePushHpRatio
                ? 1.0f
                : Math.Clamp((_config.AggressivePushHpRatio + 0.25f - foe.CoreHpRatio) * 1.8f, 0.05f, 0.75f);
            float enemyOverheated = foe.MaxThermalRatio > 0.85f ? 1.15f : 1.0f;
            float closeEase = Math.Clamp(1f - foeDist / MathF.Max(80f, maxWeaponRange * 1.2f), 0.15f, 1f);
            float brawlerBias = 1.25f - 0.55f * effectiveRangeRatio;
            float archetypeMult = archetype == BotWeaponArchetype.Sniper && foe.CoreHpRatio > _config.AggressivePushHpRatio
                ? 0.45f
                : (archetype == BotWeaponArchetype.Brawler ? 1.18f : 1.0f);
            float aggroMult = _tuning.Aggression > 0f ? _tuning.Aggression : 1.0f;
            return CompensatedScore(foeHurt, closeEase, Math.Clamp(selfDurability, 0.2f, 1f), Math.Clamp(0.4f + 0.6f * thermalHeadroom, 0.3f, 1f))
                   * enemyOverheated * brawlerBias * archetypeMult * aggroMult;
        }

        private float ScoreHuntContact(float contactDist, float ringMargin)
        {
            float distCurve = Math.Clamp(1f - contactDist / 420f, 0.15f, 1f);
            float ringCurve = Math.Clamp(ringMargin / MathF.Max(25f, _config.RingPanicBufferM * 1.5f), 0.3f, 1f);
            return CompensatedScore(distCurve, ringCurve) * 0.72f;
        }

        private UtilityAction SelectBestAction(
            float sEscapeRing,
            float sDodge,
            float sCoverVent,
            float sRepositionPeek,
            float sScavengeChassis,
            float sScavengeModule,
            float sScavengeRepair,
            float sEngageStandOff,
            float sEngagePress,
            float sHunt,
            float sRegroup,
            float sPatrol)
        {
            float h = _config.ActionHysteresis;
            UtilityAction best = UtilityAction.PatrolSafeZone;
            float bestScore = sPatrol + (_activeAction == UtilityAction.PatrolSafeZone ? h : 0f);

            Consider(UtilityAction.EscapeRing, sEscapeRing, h, ref best, ref bestScore);
            Consider(UtilityAction.DodgeOrdnance, sDodge, h, ref best, ref bestScore);
            Consider(UtilityAction.CoverVent, sCoverVent, h, ref best, ref bestScore);
            Consider(UtilityAction.RepositionPeek, sRepositionPeek, h, ref best, ref bestScore);
            Consider(UtilityAction.ScavengeChassis, sScavengeChassis, h, ref best, ref bestScore);
            Consider(UtilityAction.ScavengeModule, sScavengeModule, h, ref best, ref bestScore);
            Consider(UtilityAction.ScavengeRepair, sScavengeRepair, h, ref best, ref bestScore);
            Consider(UtilityAction.EngageStandOff, sEngageStandOff, h, ref best, ref bestScore);
            Consider(UtilityAction.EngagePress, sEngagePress, h, ref best, ref bestScore);
            Consider(UtilityAction.HuntContact, sHunt, h, ref best, ref bestScore);
            Consider(UtilityAction.SquadRegroup, sRegroup, h, ref best, ref bestScore);
            return best;
        }

        private void Consider(
            UtilityAction cand,
            float score,
            float hysteresis,
            ref UtilityAction best,
            ref float bestScore)
        {
            float adjusted = score + (cand == _activeAction && score > 0.01f ? hysteresis : 0f);
            if (adjusted > bestScore)
            {
                bestScore = adjusted;
                best = cand;
            }
        }

        private static float CompensatedScore(float a, float b)
        {
            float prod = Math.Clamp(a, 0f, 1f) * Math.Clamp(b, 0f, 1f);
            return MathF.Sqrt(prod);
        }

        private static float CompensatedScore(float a, float b, float c)
        {
            float prod = Math.Clamp(a, 0f, 1f) * Math.Clamp(b, 0f, 1f) * Math.Clamp(c, 0f, 1f);
            return MathF.Cbrt(prod);
        }

        private static float CompensatedScore(float a, float b, float c, float d)
        {
            float prod = Math.Clamp(a, 0f, 1f) * Math.Clamp(b, 0f, 1f) * Math.Clamp(c, 0f, 1f) * Math.Clamp(d, 0f, 1f);
            return MathF.Sqrt(MathF.Sqrt(prod));
        }

        private void ComputePatrolGoal(in BotObservation obs, float safeLimit, out float goalX, out float goalZ)
        {
            float zoneTightness = string.Equals(_config.StrategyId, BotStrategyId.ZoneController, StringComparison.Ordinal)
                ? 0.42f
                : 0.72f;
            float rCap = obs.Match.MapKind == ArenaMapKind.Sion
                ? MathF.Min(safeLimit * zoneTightness, 300f)
                : MathF.Min(safeLimit * zoneTightness, 420f);
            float sweep = 0.30f + 0.70f * (0.5f + 0.5f * MathF.Sin(obs.Match.MatchTime * 0.25f + obs.Self.SlotId * 1.1f));
            float patrolR = rCap * sweep;
            float angle = obs.Self.SlotId * 1.07f + obs.Match.MatchTime * 0.26f;

            goalX = obs.Match.SafeRingCenterX;
            goalZ = obs.Match.SafeRingCenterZ;
            for (int k = 0; k < 4; k++)
            {
                float candAng = angle + k * 0.52f;
                float cx = obs.Match.SafeRingCenterX + MathF.Cos(candAng) * patrolR;
                float cz = obs.Match.SafeRingCenterZ + MathF.Sin(candAng) * patrolR;
                if (!obs.World.IsPointBlocked(cx, cz, 4f))
                {
                    goalX = cx;
                    goalZ = cz;
                    break;
                }
            }
        }
    }
}
