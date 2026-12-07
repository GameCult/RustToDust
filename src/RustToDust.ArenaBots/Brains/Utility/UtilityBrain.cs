using System;
using System.Numerics;
using RustToDust.ArenaBots.Common;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBots.Brains.Utility
{
    /// <summary>
    /// Multi-consideration continuous response-curve Utility AI with compensation factor
    /// and action hysteresis. Every parameter of UtilityStrategyConfig participates directly
    /// in consideration scoring and combat execution.
    /// </summary>
    public sealed class UtilityBrain : IBotBrain
    {
        private enum UtilityAction
        {
            None = 0,
            EscapeRing,
            DodgeOrdnance,
            ScavengeChassis,
            ScavengeModule,
            EngageStandOff,
            EngagePress,
            HuntContact,
            SquadRegroup,
            PatrolSafeZone
        }

        private readonly string _id;
        private readonly UtilityStrategyConfig _config;
        private readonly LoadoutPreference _loadoutPref;
        private readonly BotNavigationController _nav = new();

        private UtilityAction _activeAction = UtilityAction.None;
        private float _strafeSign = 1f;
        private float _strafeFlipTimer;
        private bool _thermalHold;

        public UtilityBrain(string id, UtilityStrategyConfig config)
        {
            if (!BotRegistry.IsValidBotId(id))
            {
                throw new ArgumentException($"Invalid botId '{id}'.", nameof(id));
            }
            ArgumentNullException.ThrowIfNull(config);
            config.Validate();

            _id = id;
            _config = config;
            _loadoutPref = config.StrategyId switch
            {
                BotStrategyId.KiteSniper => new LoadoutPreference(RangeWeight: 1.65f, DamageWeight: 1.15f, CoolingWeight: 1.1f, ArmorWeight: 0.8f),
                BotStrategyId.ThermalBrawler => new LoadoutPreference(RangeWeight: 0.75f, DamageWeight: 1.45f, CoolingWeight: 1.55f, ArmorWeight: 1.35f),
                BotStrategyId.SalvageScavenger => new LoadoutPreference(RangeWeight: 1.1f, DamageWeight: 1.25f, CoolingWeight: 1.15f, ArmorWeight: 1.15f),
                _ => new LoadoutPreference(RangeWeight: 1.25f, DamageWeight: 1.20f, CoolingWeight: 1.20f, ArmorWeight: 1.15f)
            };
        }

        public string Id => _id;
        public UtilityStrategyConfig Config => _config;

        public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind)
        {
            _nav.Reset(slotId);
            _activeAction = UtilityAction.None;
            _strafeSign = ((slotId ^ matchSeed) & 1) == 0 ? 1f : -1f;
            _strafeFlipTimer = 1.9f + (slotId % 3) * 0.4f;
            _thermalHold = false;
        }

        public BotDecision Decide(in BotObservation obs)
        {
            _nav.BeginTick(in obs);

            if (obs.Self.InDropPod)
            {
                float dropBias = Math.Clamp(0.65f / MathF.Max(0.4f, _config.ChassisUpgradeWeight), 0.25f, 0.85f);
                return BotNavigationController.DecideDropPod(in obs, dropBias);
            }

            float dt = obs.Match.Dt;
            _strafeFlipTimer -= dt;
            if (_strafeFlipTimer <= 0f)
            {
                _strafeSign = -_strafeSign;
                _strafeFlipTimer = 2.1f;
            }

            // 1. Cargo equipping
            var (equipCargoIndex, equipHardpointId) = BotLoadoutHelpers.SelectCargoEquip(in obs, _loadoutPref);

            // 2. Thermal hysteresis (directly parameterized by ThermalHoldRatio / ThermalResumeRatio)
            float thermalHeadroom = BotLoadoutHelpers.ComputeThermalHeadroom(obs.Mounted, obs.Self.MaxThermalRatio);
            float effectiveThermal = MathF.Max(obs.Self.MaxThermalRatio, 1f - thermalHeadroom * 0.92f);
            if (effectiveThermal >= _config.ThermalHoldRatio)
            {
                _thermalHold = true;
            }
            else if (effectiveThermal <= _config.ThermalResumeRatio)
            {
                _thermalHold = false;
            }

            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            Vector3 eyePos = new(selfX, MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis), selfZ);
            float ringMargin = BotTacticalQueries.ComputeRingSafetyMargin(in obs);
            float safeLimit = MathF.Max(30f, obs.Match.SafeRingRadius - _config.RingPanicBufferM);
            float maxWeaponRange = BotBallistics.ComputeEffectiveMaxWeaponRange(obs.Mounted);

            // 3. Sense best contender, spectator, ordnance, drops, contact, squad cohesion
            BotVisibleContender? bestFoe = SelectBestContender(in obs, maxWeaponRange, out float foeDist);
            BotVisibleSpectator? bestSpec = !bestFoe.HasValue
                ? BotTacticalQueries.SelectThreatSpectator(in obs, maxWeaponRange)
                : null;

            bool hasDodge = BotTacticalQueries.TryComputeOrdnanceDodge(
                in obs,
                58f,
                out float dodgeX,
                out float dodgeZ,
                out float dodgeDist);

            FindBestDrops(
                in obs,
                safeLimit,
                out BotVisibleDrop? bestChassisDrop,
                out float chassisDropScore,
                out float chassisDropDist,
                out BotVisibleDrop? bestModuleDrop,
                out float moduleDropScore,
                out float moduleDropDist);

            bool hasContact = FindBestContact(in obs, out float contactX, out float contactZ, out float contactDist);
            bool needRegroup = BotTacticalQueries.TryComputeSquadCohesionGoal(in obs, 64f, out float allyGoalX, out float allyGoalZ);

            // 4. Score all 9 continuous considerations with geometric-mean compensation + hysteresis
            float selfHpRatio = obs.Self.MaxCoreHp > 0f ? Math.Clamp(obs.Self.CoreHp / obs.Self.MaxCoreHp, 0f, 1f) : 1f;
            float selfDurability = 0.65f * selfHpRatio + 0.35f * obs.Self.TotalArmorRatio;
            int weaponCount = BotLoadoutHelpers.CountOperationalWeapons(obs.Mounted);
            bool needsGear = string.Equals(obs.Self.Chassis.Id, "jackal", StringComparison.OrdinalIgnoreCase) || weaponCount < 2;

            float sEscapeRing = ScoreEscapeRing(ringMargin);
            float sDodge = hasDodge ? ScoreDodge(dodgeDist, selfDurability) : 0f;
            float sScavengeChassis = bestChassisDrop.HasValue && _nav.ScavengeCooldown <= 0f
                ? ScoreScavengeChassis(chassisDropScore, chassisDropDist, needsGear, bestFoe.HasValue ? foeDist : 999f)
                : 0f;
            float sScavengeModule = bestModuleDrop.HasValue && _nav.ScavengeCooldown <= 0f
                ? ScoreScavengeModule(moduleDropScore, moduleDropDist, needsGear, bestFoe.HasValue ? foeDist : 999f)
                : 0f;
            float sEngageStandOff = bestFoe.HasValue
                ? ScoreEngageStandOff(bestFoe.Value, foeDist, maxWeaponRange, selfDurability, thermalHeadroom)
                : 0f;
            float sEngagePress = bestFoe.HasValue
                ? ScoreEngagePress(bestFoe.Value, foeDist, maxWeaponRange, selfDurability, thermalHeadroom)
                : 0f;
            float sHunt = !bestFoe.HasValue && hasContact
                ? ScoreHuntContact(contactDist, ringMargin)
                : 0f;
            float sRegroup = needRegroup && !bestFoe.HasValue ? 0.56f : 0f;
            float sPatrol = 0.28f;

            UtilityAction chosen = SelectBestAction(
                sEscapeRing,
                sDodge,
                sScavengeChassis,
                sScavengeModule,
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
            int? preferredSwapDropId = null;
            bool slowApproach = false;

            switch (chosen)
            {
                case UtilityAction.EscapeRing:
                    goalX = obs.Match.SafeRingCenterX;
                    goalZ = obs.Match.SafeRingCenterZ;
                    break;

                case UtilityAction.DodgeOrdnance:
                    goalX = selfX + dodgeX * 36f;
                    goalZ = selfZ + dodgeZ * 36f;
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
                        interactPickup = true;
                        preferredSwapDropId = d.DropId;
                        _nav.SetScavengeCooldown(2.0f);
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

                case UtilityAction.EngageStandOff when bestFoe.HasValue:
                {
                    var foe = bestFoe.Value;
                    float desiredRange = Math.Clamp(maxWeaponRange * _config.PreferredRangeRatio, 46f, 220f);
                    if (obs.Self.AllWeaponsOutOfArc || _thermalHold || selfDurability < 0.45f)
                    {
                        desiredRange = MathF.Min(maxWeaponRange * 0.88f, desiredRange * 1.18f);
                    }
                    ComputeOrbitGoal(in obs, foe.Position, desiredRange, 0.56f, out goalX, out goalZ);
                    break;
                }

                case UtilityAction.EngagePress when bestFoe.HasValue:
                {
                    var foe = bestFoe.Value;
                    float pressRange = Math.Clamp(maxWeaponRange * (_config.PreferredRangeRatio * 0.62f), 32f, 115f);
                    ComputeOrbitGoal(in obs, foe.Position, pressRange, 0.34f, out goalX, out goalZ);
                    break;
                }

                case UtilityAction.HuntContact:
                    goalX = contactX;
                    goalZ = contactZ;
                    break;

                case UtilityAction.SquadRegroup:
                    goalX = allyGoalX;
                    goalZ = allyGoalZ;
                    break;

                default:
                    ComputePatrolGoal(in obs, safeLimit, out goalX, out goalZ);
                    break;
            }

            // Opportunistic instant pickup if passing right over a valuable drop
            if (!interactPickup && _nav.ScavengeCooldown <= 0f)
            {
                if (bestChassisDrop.HasValue && chassisDropDist <= 6.8f)
                {
                    interactPickup = true;
                    preferredSwapDropId = bestChassisDrop.Value.DropId;
                    _nav.SetScavengeCooldown(2.0f);
                }
                else if (bestModuleDrop.HasValue && moduleDropDist <= 6.5f)
                {
                    interactPickup = true;
                    preferredSwapDropId = bestModuleDrop.Value.DropId;
                    _nav.SetScavengeCooldown(1.6f);
                }
            }

            _nav.TrackChasedDrop(chasedDropId, dt);

            // 6. Ballistic aiming & firing discipline
            float aimX = selfX + MathF.Sin(obs.Self.Yaw) * 40f;
            float aimY = eyePos.Y;
            float aimZ = selfZ + MathF.Cos(obs.Self.Yaw) * 40f;
            bool wantFire = false;
            int? diagTargetId = null;

            if (bestFoe.HasValue)
            {
                var foe = bestFoe.Value;
                diagTargetId = foe.SlotId;
                Vector3 intercept = BotBallistics.ComputeDesiredAimPoint(
                    in obs,
                    foe.AimPosition,
                    foe.Velocity,
                    foeDist,
                    out _,
                    out bool hasReadyInArc);
                aimX = intercept.X;
                aimY = intercept.Y;
                aimZ = intercept.Z;

                bool finishPush = foe.CoreHpRatio <= _config.AggressivePushHpRatio;
                bool heatOk = !_thermalHold || finishPush;
                wantFire = hasReadyInArc &&
                           heatOk &&
                           foeDist <= maxWeaponRange * 1.06f &&
                           obs.World.HasLineOfSight(eyePos.X, eyePos.Y, eyePos.Z, foe.AimPosition.X, foe.AimPosition.Y, foe.AimPosition.Z);
            }
            else if (bestSpec.HasValue)
            {
                var spec = bestSpec.Value;
                float specDist = Vector3.Distance(obs.Self.Position, spec.Position);
                Vector3 intercept = BotBallistics.ComputeDesiredAimPoint(
                    in obs,
                    spec.AimPosition,
                    spec.Velocity,
                    specDist,
                    out _,
                    out bool hasReadyInArc);
                aimX = intercept.X;
                aimY = intercept.Y;
                aimZ = intercept.Z;

                wantFire = !_thermalHold &&
                           hasReadyInArc &&
                           specDist <= maxWeaponRange &&
                           obs.World.HasLineOfSight(eyePos.X, eyePos.Y, eyePos.Z, spec.AimPosition.X, spec.AimPosition.Y, spec.AimPosition.Z);
            }
            else if (obs.Self.DetectedByCount > 0 && obs.GunfirePings.Length > 0)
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

            var steerOut = _nav.SteerTowardGoal(
                in obs,
                goalX,
                goalZ,
                bestFoe.HasValue,
                aimX,
                aimZ,
                chasedDropId,
                slowApproach);

            return new BotDecision(
                Throttle: steerOut.Throttle,
                Steer: steerOut.Steer,
                AimWorldX: aimX,
                AimWorldZ: aimZ,
                Fire: wantFire,
                Brake: false,
                AimWorldY: aimY,
                VerticalThrottle: steerOut.VerticalThrottle,
                InteractPickup: interactPickup,
                PreferredSwapDropId: preferredSwapDropId,
                EquipCargoIndex: equipCargoIndex,
                EquipHardpointId: equipHardpointId,
                ExtraSpreadRad: 0f,
                DiagnosticTargetContenderId: diagTargetId);
        }

        private float ScoreEscapeRing(float ringMargin)
        {
            if (ringMargin >= _config.RingPanicBufferM)
            {
                return 0f;
            }
            float deficit = (_config.RingPanicBufferM - ringMargin) / MathF.Max(10f, _config.RingPanicBufferM);
            float urgency = Math.Clamp(0.65f + deficit * 0.60f, 0f, 1.35f);
            return urgency;
        }

        private float ScoreDodge(float threatDist, float selfDurability)
        {
            float prox = Math.Clamp(1f - threatDist / 60f, 0.05f, 1f);
            float vuln = Math.Clamp(1.25f - 0.5f * selfDurability, 0.6f, 1.25f);
            return CompensatedScore(prox, vuln) * _config.OrdnanceDodgeWeight;
        }

        private float ScoreScavengeChassis(float utility, float dist, bool needsGear, float foeDist)
        {
            float distCurve = Math.Clamp(1f - dist / (needsGear ? 340f : 195f), 0.05f, 1f);
            float safetyCurve = Math.Clamp((foeDist - 35f) / 90f, 0.25f, 1f);
            float needBoost = needsGear ? 1.25f : 0.90f;
            float baseScore = CompensatedScore(Math.Clamp(utility * 0.7f, 0.1f, 1f), distCurve, safetyCurve);
            return baseScore * needBoost * Math.Clamp(_config.ChassisUpgradeWeight * 0.72f, 0.25f, 1.45f);
        }

        private float ScoreScavengeModule(float utility, float dist, bool needsGear, float foeDist)
        {
            float distCurve = Math.Clamp(1f - dist / (needsGear ? 280f : 160f), 0.05f, 1f);
            float safetyCurve = Math.Clamp((foeDist - 40f) / 100f, 0.2f, 1f);
            float baseScore = CompensatedScore(Math.Clamp(utility * 0.75f, 0.1f, 1f), distCurve, safetyCurve);
            return baseScore * _config.ScavengeDesire * (needsGear ? 1.15f : 0.85f);
        }

        private float ScoreEngageStandOff(
            in BotVisibleContender foe,
            float foeDist,
            float maxWeaponRange,
            float selfDurability,
            float thermalHeadroom)
        {
            float rangeScore = Math.Clamp(1.1f - MathF.Abs(foeDist / MathF.Max(40f, maxWeaponRange) - _config.PreferredRangeRatio), 0.2f, 1f);
            float targetWeak = Math.Clamp(1.05f - 0.45f * foe.CoreHpRatio, 0.45f, 1f);
            float coolFactor = Math.Clamp(0.45f + 0.55f * thermalHeadroom, 0.35f, 1f);
            float standOffBias = 0.55f + 0.45f * _config.PreferredRangeRatio;
            return CompensatedScore(rangeScore, targetWeak, coolFactor) * standOffBias * (0.85f + 0.25f * selfDurability);
        }

        private float ScoreEngagePress(
            in BotVisibleContender foe,
            float foeDist,
            float maxWeaponRange,
            float selfDurability,
            float thermalHeadroom)
        {
            float foeHurt = foe.CoreHpRatio <= _config.AggressivePushHpRatio
                ? 1.0f
                : Math.Clamp((_config.AggressivePushHpRatio + 0.25f - foe.CoreHpRatio) * 1.8f, 0.05f, 0.75f);
            float enemyOverheated = foe.MaxThermalRatio > 0.85f ? 1.15f : 1.0f;
            float closeEase = Math.Clamp(1f - foeDist / MathF.Max(80f, maxWeaponRange * 1.2f), 0.15f, 1f);
            float brawlerBias = 1.25f - 0.55f * _config.PreferredRangeRatio;
            return CompensatedScore(foeHurt, closeEase, Math.Clamp(selfDurability, 0.2f, 1f), Math.Clamp(0.4f + 0.6f * thermalHeadroom, 0.3f, 1f))
                   * enemyOverheated * brawlerBias;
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
            float sScavengeChassis,
            float sScavengeModule,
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
            Consider(UtilityAction.ScavengeChassis, sScavengeChassis, h, ref best, ref bestScore);
            Consider(UtilityAction.ScavengeModule, sScavengeModule, h, ref best, ref bestScore);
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

        private BotVisibleContender? SelectBestContender(in BotObservation obs, float maxWeaponRange, out float selectedDist)
        {
            BotVisibleContender? best = null;
            float bestScore = float.PositiveInfinity;
            selectedDist = float.PositiveInfinity;
            float maxConsiderDist = MathF.Max(340f, maxWeaponRange * 1.3f);

            for (int i = 0; i < obs.VisibleContenders.Length; i++)
            {
                ref readonly var foe = ref obs.VisibleContenders[i];
                float dist = Vector3.Distance(obs.Self.Position, foe.Position);
                if (dist > maxConsiderDist)
                {
                    continue;
                }

                float healthFactor = 0.42f + 0.58f * (0.65f * foe.CoreHpRatio + 0.35f * foe.TotalArmorRatio);
                float rangePenalty = dist > maxWeaponRange ? 1.50f : 1.0f;
                float focusDiv = 1.0f;
                if (obs.Self.SquadSize > 1)
                {
                    for (int a = 0; a < obs.Allies.Length; a++)
                    {
                        if (obs.Allies[a].TargetContenderId == foe.SlotId)
                        {
                            focusDiv = _config.FocusFireBonus;
                            break;
                        }
                    }
                }

                float score = (dist * healthFactor * rangePenalty) / focusDiv;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = foe;
                    selectedDist = dist;
                }
            }

            return best;
        }

        private void FindBestDrops(
            in BotObservation obs,
            float safeLimit,
            out BotVisibleDrop? bestChassis,
            out float bestChassisUtil,
            out float bestChassisDist,
            out BotVisibleDrop? bestModule,
            out float bestModuleUtil,
            out float bestModuleDist)
        {
            bestChassis = null;
            bestChassisUtil = 0f;
            bestChassisDist = float.PositiveInfinity;
            bestModule = null;
            bestModuleUtil = 0f;
            bestModuleDist = float.PositiveInfinity;

            float bestChassisScore = 0f;
            float bestModuleScore = 0f;
            float safeLimitSq = safeLimit * safeLimit;
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;

            for (int i = 0; i < obs.VisibleDrops.Length; i++)
            {
                ref readonly var drop = ref obs.VisibleDrops[i];
                if (_nav.IsDropIgnored(drop.DropId))
                {
                    continue;
                }
                if (obs.World.IsPointBlocked(drop.X, drop.Z, 1.2f))
                {
                    continue;
                }
                float rdx = drop.X - obs.Match.SafeRingCenterX;
                float rdz = drop.Z - obs.Match.SafeRingCenterZ;
                if (rdx * rdx + rdz * rdz > safeLimitSq)
                {
                    continue;
                }

                float dx = drop.X - selfX;
                float dz = drop.Z - selfZ;
                float dist = MathF.Sqrt(dx * dx + dz * dz);
                if (dist > 340f)
                {
                    continue;
                }

                float util = BotLoadoutHelpers.EvaluateDropUtility(in obs, in drop, _config.ChassisUpgradeWeight, _loadoutPref);
                if (util <= 0.01f)
                {
                    continue;
                }

                float score = util / (dist + 28f);
                if (drop.Chassis is not null)
                {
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
                    if (score > bestModuleScore)
                    {
                        bestModuleScore = score;
                        bestModule = drop;
                        bestModuleUtil = util;
                        bestModuleDist = dist;
                    }
                }
            }
        }

        private static bool FindBestContact(in BotObservation obs, out float contactX, out float contactZ, out float dist)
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
                if (d2 < bestSq && d2 > 12f * 12f)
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

        private void ComputeOrbitGoal(
            in BotObservation obs,
            Vector3 foePos,
            float preferredRange,
            float strafeRadians,
            out float goalX,
            out float goalZ)
        {
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float toSelfX = selfX - foePos.X;
            float toSelfZ = selfZ - foePos.Z;
            float baseAngle = MathF.Atan2(toSelfZ, toSelfX);
            float candAngle = baseAngle + strafeRadians * _strafeSign;
            float candX = foePos.X + MathF.Cos(candAngle) * preferredRange;
            float candZ = foePos.Z + MathF.Sin(candAngle) * preferredRange;

            if (obs.World.IsPointBlocked(candX, candZ, 2.5f) ||
                obs.World.SampleTerrainNormal(candX, candZ).Ny < 0.72f)
            {
                candAngle = baseAngle - strafeRadians * _strafeSign;
                candX = foePos.X + MathF.Cos(candAngle) * preferredRange;
                candZ = foePos.Z + MathF.Sin(candAngle) * preferredRange;
            }

            goalX = candX;
            goalZ = candZ;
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
