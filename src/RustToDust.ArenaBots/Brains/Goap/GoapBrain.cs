using System;
using System.Numerics;
using RustToDust.ArenaBots.Common;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBots.Brains.Goap
{
    [Flags]
    public enum GoapFact : uint
    {
        None = 0,
        InsideSafeRing = 1u << 0,
        ThermalReady = 1u << 1,
        HasUpgradeChassis = 1u << 2,
        HasTargetWeapons = 1u << 3,
        HasChassisDropVisible = 1u << 4,
        HasModuleDropVisible = 1u << 5,
        HasVisibleEnemy = 1u << 6,
        HasFlankPosition = 1u << 7,
        HasContactLead = 1u << 8,
        InZoneControl = 1u << 9,
        EnemyNeutralized = 1u << 10,
        OrdnanceSafe = 1u << 11,
        HasFiringLos = 1u << 12,
        HasRepairDropVisible = 1u << 13,
        HullRepaired = 1u << 14
    }

    public enum GoapActionKind : byte
    {
        None = 0,
        EscapeRing,
        VentInCover,
        AcquireChassis,
        AcquireModule,
        FlankTarget,
        Assault,
        SearchContact,
        HoldZone,
        EvadeOrdnance,
        PeekForLos,
        AcquireRepair
    }

    public readonly record struct GoapOperator(
        GoapActionKind Kind,
        GoapFact RequiredTrue,
        GoapFact RequiredFalse,
        GoapFact AddFacts,
        GoapFact RemoveFacts,
        float Cost);

    /// <summary>
    /// Deterministic, zero-allocation bounded A* symbolic GOAP planner over GoapFact bitmasks.
    /// </summary>
    public static class GoapPlanner
    {
        private const int MaxExpandedNodes = 64;

        private struct SearchNode
        {
            public GoapFact State;
            public float G;
            public float F;
            public int ParentIndex;
            public GoapActionKind Action;
            public int Depth;
            public bool Closed;
        }

        public static int Plan(
            GoapFact startState,
            GoapFact goalRequiredTrue,
            ReadOnlySpan<GoapOperator> operators,
            int maxHorizon,
            Span<GoapActionKind> outPlan)
        {
            if ((startState & goalRequiredTrue) == goalRequiredTrue)
            {
                return 0;
            }

            Span<SearchNode> nodes = stackalloc SearchNode[MaxExpandedNodes];
            int count = 1;
            nodes[0] = new SearchNode
            {
                State = startState,
                G = 0f,
                F = Heuristic(startState, goalRequiredTrue),
                ParentIndex = -1,
                Action = GoapActionKind.None,
                Depth = 0,
                Closed = false
            };

            int goalIndex = -1;
            int bestPartialIndex = 0;
            int bestPartialMissing = BitOperations.PopCount((uint)(goalRequiredTrue & ~startState));

            while (true)
            {
                int currentIdx = -1;
                float bestF = float.PositiveInfinity;
                for (int i = 0; i < count; i++)
                {
                    if (!nodes[i].Closed && nodes[i].F < bestF)
                    {
                        bestF = nodes[i].F;
                        currentIdx = i;
                    }
                }

                if (currentIdx < 0)
                {
                    break;
                }

                nodes[currentIdx].Closed = true;
                var cur = nodes[currentIdx];

                if ((cur.State & goalRequiredTrue) == goalRequiredTrue)
                {
                    goalIndex = currentIdx;
                    break;
                }

                if (cur.Depth >= maxHorizon)
                {
                    continue;
                }

                for (int opIdx = 0; opIdx < operators.Length; opIdx++)
                {
                    ref readonly var op = ref operators[opIdx];
                    if ((cur.State & op.RequiredTrue) != op.RequiredTrue)
                    {
                        continue;
                    }
                    if ((cur.State & op.RequiredFalse) != 0)
                    {
                        continue;
                    }

                    GoapFact nextState = (cur.State | op.AddFacts) & ~op.RemoveFacts;
                    if (nextState == cur.State)
                    {
                        continue;
                    }

                    float nextG = cur.G + op.Cost;
                    float h = Heuristic(nextState, goalRequiredTrue);
                    float nextF = nextG + h;
                    int missingCount = BitOperations.PopCount((uint)(goalRequiredTrue & ~nextState));

                    int nextDepth = cur.Depth + 1;
                    bool dominated = false;
                    int sameDepthIdx = -1;
                    for (int i = 0; i < count; i++)
                    {
                        if (nodes[i].State == nextState)
                        {
                            if (nodes[i].Depth <= nextDepth && nodes[i].G <= nextG)
                            {
                                dominated = true;
                                break;
                            }
                            if (nodes[i].Depth == nextDepth)
                            {
                                sameDepthIdx = i;
                            }
                        }
                    }

                    if (dominated)
                    {
                        continue;
                    }

                    if (sameDepthIdx >= 0)
                    {
                        nodes[sameDepthIdx].G = nextG;
                        nodes[sameDepthIdx].F = nextF;
                        nodes[sameDepthIdx].ParentIndex = currentIdx;
                        nodes[sameDepthIdx].Action = op.Kind;
                        nodes[sameDepthIdx].Closed = false;

                        if (missingCount < bestPartialMissing ||
                            (missingCount == bestPartialMissing && nextG < nodes[bestPartialIndex].G))
                        {
                            bestPartialMissing = missingCount;
                            bestPartialIndex = sameDepthIdx;
                        }
                    }
                    else if (count < MaxExpandedNodes)
                    {
                        int idx = count++;
                        nodes[idx] = new SearchNode
                        {
                            State = nextState,
                            G = nextG,
                            F = nextF,
                            ParentIndex = currentIdx,
                            Action = op.Kind,
                            Depth = nextDepth,
                            Closed = false
                        };

                        if (missingCount < bestPartialMissing ||
                            (missingCount == bestPartialMissing && nextG < nodes[bestPartialIndex].G))
                        {
                            bestPartialMissing = missingCount;
                            bestPartialIndex = idx;
                        }
                    }
                }
            }

            int traceIdx = goalIndex >= 0 ? goalIndex : bestPartialIndex;
            if (traceIdx <= 0)
            {
                return 0;
            }

            Span<GoapActionKind> reversed = stackalloc GoapActionKind[8];
            int len = 0;
            while (traceIdx > 0 && len < reversed.Length)
            {
                reversed[len++] = nodes[traceIdx].Action;
                traceIdx = nodes[traceIdx].ParentIndex;
            }

            int writeLen = Math.Min(len, outPlan.Length);
            for (int i = 0; i < writeLen; i++)
            {
                outPlan[i] = reversed[len - 1 - i];
            }
            return writeLen;
        }

        private static float Heuristic(GoapFact state, GoapFact goal) => 0f;
    }

    /// <summary>
    /// Symbolic Goal-Oriented Action Planning brain executing multi-step A* plans
    /// (EvadeOrdnance -> VentInCover -> AcquireChassis -> PeekForLos -> FlankTarget -> Assault)
    /// over shared ArenaBots/Common primitives.
    /// </summary>
    public sealed class GoapBrain : IBotBrain
    {
        private readonly string _id;
        private readonly GoapStrategyConfig _config;
        private readonly ContenderTuning _tuning;
        private readonly LoadoutPreference _loadoutPref;
        private readonly BotNavigationController _nav = new();
        private readonly BotGunneryController _gunnery = new();
        private BotThermalController _thermal;
        private BotCornerPeekController _cornerPeek;

        private readonly GoapActionKind[] _plan = new GoapActionKind[8];
        private int _planLength;
        private int _planStepIndex;
        private float _replanTimer;
        private GoapFact _lastWorldState;
        private bool _lastUrgentRingEscape;
        private float _flankSideSign = 1f;

        private float _coverCacheTimer;
        private int _cachedCoverTargetId = -1;
        private int _cachedCoverMode;
        private bool _hasCachedCover;
        private float _cachedCoverX;
        private float _cachedCoverZ;

        public GoapBrain(string id, GoapStrategyConfig config)
            : this(id, config, null)
        {
        }

        public GoapBrain(string id, GoapStrategyConfig config, ContenderTuning? tuning)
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
                BotStrategyId.SalvageScavenger => new LoadoutPreference(RangeWeight: 1.15f, DamageWeight: 1.35f, CoolingWeight: 1.25f, ArmorWeight: 1.20f),
                BotStrategyId.FlankAmbush => new LoadoutPreference(RangeWeight: 0.90f, DamageWeight: 1.50f, CoolingWeight: 1.10f, ArmorWeight: 0.95f),
                BotStrategyId.ThermalBrawler => new LoadoutPreference(RangeWeight: 0.80f, DamageWeight: 1.45f, CoolingWeight: 1.60f, ArmorWeight: 1.30f),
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
        public GoapStrategyConfig Config => _config;
        public GoapActionKind CurrentPlannedAction => _planStepIndex < _planLength ? _plan[_planStepIndex] : GoapActionKind.None;

        public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind)
        {
            _nav.Reset(slotId);
            _gunnery.Reset(0f);
            _thermal.Reset();
            _cornerPeek.Reset();
            _planLength = 0;
            _planStepIndex = 0;
            _replanTimer = 0f;
            _lastWorldState = GoapFact.None;
            _lastUrgentRingEscape = false;
            _flankSideSign = ((slotId + matchSeed) & 1) == 0 ? 1f : -1f;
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
                _planLength = 0;
                _planStepIndex = 0;
                _replanTimer = 0f;
                _coverCacheTimer = 0f;
                _cachedCoverTargetId = -1;
                _cachedCoverMode = 0;
                _hasCachedCover = false;
            }

            if (obs.Self.InDropPod)
            {
                float dropBias = string.Equals(_config.StrategyId, BotStrategyId.SalvageScavenger, StringComparison.Ordinal) ? 0.30f : 0.48f;
                return BotNavigationController.DecideDropPod(in obs, dropBias, _tuning.IsNeutral ? null : _tuning);
            }

            float dt = obs.Match.Dt;
            if (_coverCacheTimer > 0f)
            {
                _coverCacheTimer = MathF.Max(0f, _coverCacheTimer - dt);
            }

            var (equipCargoIndex, equipHardpointId) = BotLoadoutHelpers.SelectCargoEquip(in obs, _loadoutPref);
            WeaponLoadoutProfile loadout = BotWeaponClassifier.Classify(obs.Mounted, _config.StrategyId);
            float effectiveRangeRatio = Math.Clamp(
                BotWeaponClassifier.BlendStandOffRatio(_config.PreferRangeRatio, in loadout) + _tuning.PreferredRangeBias,
                0.18f,
                0.96f);

            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            Vector3 eyePos = new(selfX, MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis), selfZ);
            float ringMargin = BotTacticalQueries.ComputeRingSafetyMargin(in obs);
            float safeLimit = MathF.Max(30f, obs.Match.SafeRingRadius - _config.RingMarginM);
            float maxWeaponRange = BotBallistics.ComputeEffectiveMaxWeaponRange(obs.Mounted);

            float focusBonus = _tuning.IsNeutral ? 1.30f : Math.Clamp(1.30f * _tuning.FocusSkill, 0.85f, 2.80f);
            TacticalTargetResult targetRes = BotTacticalQueries.SelectTacticalTarget(in obs, maxWeaponRange, focusFireBonus: focusBonus);
            BotVisibleSpectator? bestSpec = !targetRes.HasTarget
                ? BotTacticalQueries.SelectThreatSpectator(in obs, maxWeaponRange)
                : null;

            float thermalHold = _tuning.ThermalHoldTarget > 0f
                ? Math.Clamp((_config.ThermalVentThreshold + _tuning.ThermalHoldTarget) * 0.5f, 0.65f, 0.98f)
                : _config.ThermalVentThreshold;
            float resumeRatio = Math.Clamp(thermalHold - 0.16f, 0.35f, 0.90f);
            WeaponFirePlan firePlan;
            if (targetRes.HasTarget)
            {
                bool killPush = targetRes.Target.CoreHpRatio < 0.24f;
                float rawPitch = MatchRules.ComputeLocalPitchDeg(targetRes.Target.AimPosition - eyePos, obs.Self.Rotation);
                firePlan = _thermal.Evaluate(in obs, targetRes.Distance, rawPitch, thermalHold, resumeRatio, killPush);
            }
            else if (bestSpec.HasValue)
            {
                float specDist = Vector3.Distance(obs.Self.Position, bestSpec.Value.Position);
                float rawPitch = MatchRules.ComputeLocalPitchDeg(bestSpec.Value.AimPosition - eyePos, obs.Self.Rotation);
                firePlan = _thermal.Evaluate(in obs, specDist, rawPitch, thermalHold, resumeRatio, killPush: false);
            }
            else
            {
                firePlan = _thermal.Evaluate(in obs, 0f, float.NaN, thermalHold, resumeRatio, killPush: false);
            }

            OrdnanceThreatAssessment ordThreat = BotTacticalQueries.AssessOrdnanceThreat(in obs, 52f * (_tuning.DodgeSkill > 0f ? Math.Clamp(_tuning.DodgeSkill, 0.70f, 1.40f) : 1.0f));

            BotTacticalQueries.FindBestSafeDrops(
                in obs,
                safeLimit,
                maxSearchDist: 340f,
                chassisUpgradeWeight: 1.2f * (_tuning.ChassisUpgradeBias > 0f ? _tuning.ChassisUpgradeBias : 1.0f),
                _loadoutPref,
                _nav,
                out BotVisibleDrop? bestChassisDrop,
                out _,
                out float chassisDist,
                out BotVisibleDrop? bestModuleDrop,
                out _,
                out float moduleDist,
                out BotVisibleDrop? bestRepairDrop,
                out _,
                out float repairDist);

            float selfHpRatio = obs.Self.MaxCoreHp > 0f ? Math.Clamp(obs.Self.CoreHp / obs.Self.MaxCoreHp, 0f, 1f) : 1f;
            float selfDurability = 0.60f * selfHpRatio + 0.40f * obs.Self.TotalArmorRatio;
            bool hasContestedChassis = bestChassisDrop.HasValue && bestChassisDrop.Value.IsContested;

            bool hasContact = BotTacticalQueries.FindBestContact(in obs, out float contactX, out float contactZ, out _);

            float flankCos = targetRes.HasTarget ? targetRes.FlankCos : 1f;

            float preferredCombatRange = Math.Clamp(maxWeaponRange * effectiveRangeRatio, 36f, 325f);
            bool lowHpCover = selfDurability < 0.42f && obs.Self.DetectedByCount >= 2;
            BotVisibleContender peekTarget = targetRes.HasTarget ? targetRes.Target : default;
            CornerPeekCommand peekCmd = _cornerPeek.Step(
                in obs,
                in loadout,
                in firePlan,
                hasTarget: targetRes.HasTarget,
                in peekTarget,
                targetRes.HasTarget && targetRes.HasLineOfSight,
                preferredCombatRange,
                _config.RingMarginM,
                suppressPeekOut: lowHpCover);

            bool wantCoverSearch = targetRes.HasTarget && firePlan.AllUsableWeaponsHot && !peekCmd.IsActive;
            bool wantPeekSearch = targetRes.HasTarget && !firePlan.AllUsableWeaponsHot && !targetRes.HasLineOfSight && !peekCmd.IsActive;
            if (targetRes.HasTarget && (wantCoverSearch || wantPeekSearch))
            {
                int desiredMode = wantCoverSearch ? 1 : 2;
                if (_coverCacheTimer <= 0f || _cachedCoverTargetId != targetRes.Target.SlotId || _cachedCoverMode != desiredMode)
                {
                    _cachedCoverTargetId = targetRes.Target.SlotId;
                    _cachedCoverMode = desiredMode;
                    _coverCacheTimer = 0.35f;
                    _hasCachedCover = wantCoverSearch
                        ? BotTacticalQueries.TryFindUrbanCoverPoint(
                            in obs,
                            targetRes.Target.AimPosition,
                            out _cachedCoverX,
                            out _cachedCoverZ,
                            _config.RingMarginM)
                        : BotTacticalQueries.TryFindUrbanPeekPoint(
                            in obs,
                            targetRes.Target.AimPosition,
                            out _cachedCoverX,
                            out _cachedCoverZ,
                            _config.RingMarginM);
                }
            }
            else
            {
                _hasCachedCover = false;
                _cachedCoverMode = 0;
            }

            float escapeUrgency = RingRisk.ComputeEscapeUrgency(in obs, ringMargin, _config.RingMarginM);
            bool hasChassisDrop = bestChassisDrop.HasValue && _nav.ScavengeCooldown <= 0f;
            bool allowOutsideChassisTrip = hasChassisDrop && escapeUrgency < 1.10f;
            bool hasCriticalRepairDrop = bestRepairDrop.HasValue &&
                                         bestRepairDrop.Value.RepairKind == FieldRepairKind.InstantCoreKit &&
                                         _nav.ScavengeCooldown <= 0f;
            bool allowOutsideRepairTrip = hasCriticalRepairDrop && escapeUrgency < 1.10f;

            // 1. Build symbolic world state bitmask
            GoapFact worldState = BuildWorldState(
                in obs,
                ringMargin,
                escapeUrgency,
                !ordThreat.HasThreat,
                !firePlan.AllUsableWeaponsHot,
                targetRes.HasTarget,
                targetRes.HasLineOfSight,
                flankCos,
                hasChassisDrop,
                bestModuleDrop.HasValue && _nav.ScavengeCooldown <= 0f,
                bestRepairDrop.HasValue && _nav.ScavengeCooldown <= 0f,
                selfDurability,
                hasContestedChassis,
                hasContact);

            bool needsUrgentGear = string.Equals(obs.Self.Chassis.Id, "jackal", StringComparison.OrdinalIgnoreCase) ||
                                   BotLoadoutHelpers.CountOperationalWeapons(obs.Mounted) < 2 ||
                                   (hasContestedChassis && selfDurability >= 0.65f);
            bool hasCloseThreat = targetRes.HasTarget && targetRes.Distance < 75f;

            // 2. Replan via A* when interval expires, plan exhausted, or critical fact flipped
            _replanTimer -= dt;
            bool urgentRingEscape = escapeUrgency >= 1.10f;
            bool criticalFlip = ((worldState ^ _lastWorldState) &
                                 (GoapFact.InsideSafeRing |
                                  GoapFact.OrdnanceSafe |
                                  GoapFact.ThermalReady |
                                  GoapFact.HasVisibleEnemy |
                                  GoapFact.HasFiringLos |
                                  GoapFact.HasChassisDropVisible |
                                  GoapFact.HasUpgradeChassis |
                                  GoapFact.HasRepairDropVisible |
                                  GoapFact.HullRepaired)) != 0;
            if (_replanTimer <= 0f ||
                _planStepIndex >= _planLength ||
                criticalFlip ||
                urgentRingEscape != _lastUrgentRingEscape ||
                (_planStepIndex < _planLength && IsActionSatisfied(_plan[_planStepIndex], worldState)))
            {
                Replan(
                    worldState,
                    ringMargin,
                    escapeUrgency,
                    allowOutsideChassisTrip,
                    allowOutsideRepairTrip,
                    needsUrgentGear,
                    hasCloseThreat,
                    selfDurability,
                    repairDist);
                _replanTimer = _config.ReplanIntervalSec;
                _lastWorldState = worldState;
                _lastUrgentRingEscape = urgentRingEscape;
            }

            GoapActionKind activeAction = _planStepIndex < _planLength
                ? _plan[_planStepIndex]
                : GoapActionKind.HoldZone;

            // Advance step if current action's goal fact is already satisfied
            if (IsActionSatisfied(activeAction, worldState) && _planStepIndex + 1 < _planLength)
            {
                _planStepIndex++;
                activeAction = _plan[_planStepIndex];
            }

            // 3. Execute symbolically planned action
            float goalX = obs.Match.SafeRingCenterX;
            float goalZ = obs.Match.SafeRingCenterZ;
            int? chasedDropId = null;
            bool interactPickup = false;
            bool holdChassisSwap = false;
            int? preferredSwapDropId = null;
            bool slowApproach = false;
            bool suppressFireForVent = false;
            bool ringGoal = false;
            bool allowReverseStep = false;
            bool applyCornerPeekFireGate = false;

            switch (activeAction)
            {
                case GoapActionKind.EscapeRing:
                    goalX = obs.Match.SafeRingCenterX;
                    goalZ = obs.Match.SafeRingCenterZ;
                    ringGoal = true;
                    break;

                case GoapActionKind.EvadeOrdnance:
                    goalX = selfX + ordThreat.EscapeX * 18f;
                    goalZ = selfZ + ordThreat.EscapeZ * 18f;
                    break;

                case GoapActionKind.VentInCover:
                    suppressFireForVent = true;
                    if (peekCmd.IsActive && (!lowHpCover || peekCmd.Phase is CornerPeekPhase.HoldCover or CornerPeekPhase.RetreatCover))
                    {
                        goalX = peekCmd.GoalX;
                        goalZ = peekCmd.GoalZ;
                        slowApproach = peekCmd.SlowApproach;
                        allowReverseStep = peekCmd.AllowReverseStep;
                        applyCornerPeekFireGate = true;
                    }
                    else if (_hasCachedCover && _cachedCoverMode == 1)
                    {
                        goalX = _cachedCoverX;
                        goalZ = _cachedCoverZ;
                    }
                    else if (targetRes.HasTarget)
                    {
                        float ventRange = Math.Clamp(maxWeaponRange * 1.15f, 75f, 260f);
                        (goalX, goalZ) = BotTacticalQueries.ComputeTacticalCombatGoal(
                            in obs,
                            targetRes.Target,
                            ventRange,
                            strafeRadians: 0.70f,
                            _flankSideSign,
                            _config.RingMarginM);
                    }
                    else
                    {
                        goalX = obs.Match.SafeRingCenterX;
                        goalZ = obs.Match.SafeRingCenterZ;
                    }
                    RingRisk.ClampDriftGoal(in obs, ref goalX, ref goalZ);
                    break;

                case GoapActionKind.AcquireChassis when bestChassisDrop.HasValue:
                    goalX = bestChassisDrop.Value.X;
                    goalZ = bestChassisDrop.Value.Z;
                    chasedDropId = bestChassisDrop.Value.DropId;
                    slowApproach = true;
                    if (chassisDist <= 7.0f)
                    {
                        holdChassisSwap = true;
                        preferredSwapDropId = bestChassisDrop.Value.DropId;
                    }
                    break;

                case GoapActionKind.AcquireModule when bestModuleDrop.HasValue:
                    goalX = bestModuleDrop.Value.X;
                    goalZ = bestModuleDrop.Value.Z;
                    chasedDropId = bestModuleDrop.Value.DropId;
                    slowApproach = true;
                    if (moduleDist <= 7.0f)
                    {
                        interactPickup = true;
                        preferredSwapDropId = bestModuleDrop.Value.DropId;
                        _nav.SetScavengeCooldown(1.8f);
                    }
                    break;

                case GoapActionKind.AcquireRepair when bestRepairDrop.HasValue:
                    goalX = bestRepairDrop.Value.X;
                    goalZ = bestRepairDrop.Value.Z;
                    chasedDropId = bestRepairDrop.Value.DropId;
                    break;

                case GoapActionKind.PeekForLos when targetRes.HasTarget:
                    if (peekCmd.IsActive)
                    {
                        goalX = peekCmd.GoalX;
                        goalZ = peekCmd.GoalZ;
                        slowApproach = peekCmd.SlowApproach;
                        allowReverseStep = peekCmd.AllowReverseStep;
                        applyCornerPeekFireGate = true;
                    }
                    else if (_hasCachedCover && _cachedCoverMode == 2)
                    {
                        goalX = _cachedCoverX;
                        goalZ = _cachedCoverZ;
                    }
                    else
                    {
                        float standOff = Math.Clamp(maxWeaponRange * effectiveRangeRatio, 36f, 325f);
                        (goalX, goalZ, _) = BotTacticalQueries.ComputeFlankApproachPoint(in obs, targetRes.Target, standOff, _flankSideSign);
                    }
                    RingRisk.ClampDriftGoal(in obs, ref goalX, ref goalZ);
                    break;

                case GoapActionKind.FlankTarget when targetRes.HasTarget:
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
                        float standOff = Math.Clamp(maxWeaponRange * effectiveRangeRatio, 36f, 325f);
                        (goalX, goalZ, _) = BotTacticalQueries.ComputeFlankApproachPoint(in obs, targetRes.Target, standOff, _flankSideSign);
                    }
                    RingRisk.ClampDriftGoal(in obs, ref goalX, ref goalZ);
                    break;
                }

                case GoapActionKind.Assault when targetRes.HasTarget:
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
                        (goalX, goalZ) = BotTacticalQueries.ComputeTacticalCombatGoal(
                            in obs,
                            in foe,
                            desiredRange,
                            strafeRadians: 0.42f,
                            _flankSideSign,
                            _config.RingMarginM);
                    }
                    RingRisk.ClampDriftGoal(in obs, ref goalX, ref goalZ);
                    break;
                }

                case GoapActionKind.SearchContact when hasContact:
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
                        ComputeZoneHoldGoal(in obs, safeLimit, out goalX, out goalZ);
                    }
                    RingRisk.ClampDriftGoal(in obs, ref goalX, ref goalZ);
                    break;
            }

            if (!interactPickup && !holdChassisSwap && _nav.ScavengeCooldown <= 0f)
            {
                if (bestChassisDrop.HasValue && chassisDist <= 6.8f)
                {
                    holdChassisSwap = true;
                    preferredSwapDropId = bestChassisDrop.Value.DropId;
                }
                else if (bestModuleDrop.HasValue && moduleDist <= 6.5f)
                {
                    interactPickup = true;
                    preferredSwapDropId = bestModuleDrop.Value.DropId;
                    _nav.SetScavengeCooldown(1.6f);
                }
            }

            _nav.TrackChasedDrop(chasedDropId, dt);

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
            else
            {
                float lookDx = goalX - selfX;
                float lookDz = goalZ - selfZ;
                float lookLen = MathF.Sqrt(lookDx * lookDx + lookDz * lookDz);
                if (lookLen > 2f)
                {
                    lookAimX = selfX + (lookDx / lookLen) * 48f;
                    lookAimZ = selfZ + (lookDz / lookLen) * 48f;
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
                           !suppressFireForVent &&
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

            bool emergencyThreat = activeAction == GoapActionKind.EscapeRing || activeAction == GoapActionKind.EvadeOrdnance;
            var (holdForRepair, useRepairPatch, useNanokit) = BotLoadoutHelpers.EvaluateStoredRepairIntent(in obs, emergencyThreat);
            float throttleOut = holdForRepair ? 0f : steerOut.Throttle;
            float steerCmdOut = holdForRepair ? 0f : steerOut.Steer;
            bool brakeOut = holdForRepair || (holdChassisSwap && chassisDist <= 5.5f);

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

        private GoapFact BuildWorldState(
            in BotObservation obs,
            float ringMargin,
            float escapeUrgency,
            bool ordnanceSafe,
            bool thermalReady,
            bool hasVisibleEnemy,
            bool targetHasLos,
            float flankCos,
            bool hasChassisDrop,
            bool hasModuleDrop,
            bool hasRepairDrop,
            float selfDurability,
            bool hasContestedChassis,
            bool hasContact)
        {
            GoapFact facts = GoapFact.None;

            if (ringMargin >= _config.RingMarginM && escapeUrgency < 0.75f)
            {
                facts |= GoapFact.InsideSafeRing;
            }
            if (ordnanceSafe)
            {
                facts |= GoapFact.OrdnanceSafe;
            }
            if (thermalReady)
            {
                facts |= GoapFact.ThermalReady;
            }
            if (Catalog.GetChassisUpgradeScore(obs.Self.Chassis) >= _config.MinUpgradeChassisScore && !hasContestedChassis)
            {
                facts |= GoapFact.HasUpgradeChassis;
            }
            if (BotLoadoutHelpers.CountOperationalWeapons(obs.Mounted) >= _config.TargetUpgradeCount)
            {
                facts |= GoapFact.HasTargetWeapons;
            }
            if (hasChassisDrop)
            {
                facts |= GoapFact.HasChassisDropVisible;
            }
            if (hasModuleDrop)
            {
                facts |= GoapFact.HasModuleDropVisible;
            }
            if (hasRepairDrop)
            {
                facts |= GoapFact.HasRepairDropVisible;
            }
            if (selfDurability >= 0.85f)
            {
                facts |= GoapFact.HullRepaired;
            }
            if (hasVisibleEnemy)
            {
                facts |= GoapFact.HasVisibleEnemy;
                if (flankCos <= _config.FlankAngleBias)
                {
                    facts |= GoapFact.HasFlankPosition;
                }
                if (targetHasLos)
                {
                    facts |= GoapFact.HasFiringLos;
                }
            }
            else
            {
                facts |= GoapFact.HasFiringLos;
            }
            if (hasContact)
            {
                facts |= GoapFact.HasContactLead;
            }
            float distCenter = MathF.Sqrt(
                (obs.Self.Position.X - obs.Match.SafeRingCenterX) * (obs.Self.Position.X - obs.Match.SafeRingCenterX) +
                (obs.Self.Position.Z - obs.Match.SafeRingCenterZ) * (obs.Self.Position.Z - obs.Match.SafeRingCenterZ));
            if (distCenter <= MathF.Max(55f, obs.Match.SafeRingRadius * 0.45f))
            {
                facts |= GoapFact.InZoneControl;
            }

            return facts;
        }

        private void Replan(
            GoapFact worldState,
            float ringMargin,
            float escapeUrgency,
            bool allowOutsideChassisTrip,
            bool allowOutsideRepairTrip,
            bool needsUrgentGear,
            bool hasCloseThreat,
            float selfDurability,
            float repairDist)
        {
            Span<GoapOperator> ops = stackalloc GoapOperator[12];
            int opCount = 0;

            if ((worldState & GoapFact.InsideSafeRing) == 0)
            {
                float escapeCost = _config.ActionCostRingEscape / MathF.Max(0.5f, escapeUrgency);
                ops[opCount++] = new GoapOperator(
                    GoapActionKind.EscapeRing,
                    RequiredTrue: GoapFact.None,
                    RequiredFalse: GoapFact.InsideSafeRing,
                    AddFacts: GoapFact.InsideSafeRing,
                    RemoveFacts: GoapFact.None,
                    Cost: escapeCost);
            }

            if ((worldState & GoapFact.OrdnanceSafe) == 0)
            {
                float dodgeScale = _tuning.DodgeSkill > 0f ? Math.Clamp(_tuning.DodgeSkill, 0.50f, 1.80f) : 1.0f;
                ops[opCount++] = new GoapOperator(
                    GoapActionKind.EvadeOrdnance,
                    RequiredTrue: GoapFact.None,
                    RequiredFalse: GoapFact.OrdnanceSafe,
                    AddFacts: GoapFact.OrdnanceSafe,
                    RemoveFacts: GoapFact.None,
                    Cost: (_config.ActionCostRingEscape * 0.85f) / dodgeScale);
            }

            if ((worldState & GoapFact.ThermalReady) == 0)
            {
                float coolScale = _tuning.CoolingWeight > 0f ? Math.Clamp(_tuning.CoolingWeight, 0.45f, 1.85f) : 1.0f;
                ops[opCount++] = new GoapOperator(
                    GoapActionKind.VentInCover,
                    RequiredTrue: GoapFact.InsideSafeRing | GoapFact.OrdnanceSafe,
                    RequiredFalse: GoapFact.ThermalReady,
                    AddFacts: GoapFact.ThermalReady,
                    RemoveFacts: GoapFact.None,
                    Cost: _config.ActionCostVentInCover / coolScale);
            }

            if ((worldState & GoapFact.HasChassisDropVisible) != 0 && (worldState & GoapFact.HasUpgradeChassis) == 0)
            {
                GoapFact chassisReq = allowOutsideChassisTrip
                    ? GoapFact.OrdnanceSafe | GoapFact.HasChassisDropVisible
                    : GoapFact.InsideSafeRing | GoapFact.OrdnanceSafe | GoapFact.HasChassisDropVisible;
                float chassisGreed = _tuning.IsNeutral ? 1.0f : Math.Clamp(_tuning.LootGreed * _tuning.ChassisUpgradeBias, 0.45f, 2.50f);
                ops[opCount++] = new GoapOperator(
                    GoapActionKind.AcquireChassis,
                    RequiredTrue: chassisReq,
                    RequiredFalse: GoapFact.HasUpgradeChassis,
                    AddFacts: GoapFact.HasUpgradeChassis,
                    RemoveFacts: GoapFact.None,
                    Cost: _config.ActionCostScavenge / chassisGreed);
            }

            if ((worldState & GoapFact.HasModuleDropVisible) != 0 && (worldState & GoapFact.HasTargetWeapons) == 0)
            {
                float modGreed = _tuning.LootGreed > 0f ? Math.Clamp(_tuning.LootGreed, 0.45f, 2.20f) : 1.0f;
                ops[opCount++] = new GoapOperator(
                    GoapActionKind.AcquireModule,
                    RequiredTrue: GoapFact.InsideSafeRing | GoapFact.OrdnanceSafe | GoapFact.HasModuleDropVisible,
                    RequiredFalse: GoapFact.HasTargetWeapons,
                    AddFacts: GoapFact.HasTargetWeapons,
                    RemoveFacts: GoapFact.None,
                    Cost: (_config.ActionCostScavenge * 1.15f) / modGreed);
            }

            if ((worldState & GoapFact.HasRepairDropVisible) != 0 && (worldState & GoapFact.HullRepaired) == 0)
            {
                float missing = Math.Clamp(1f - selfDurability, 0.06f, 1f);
                float repairCost = Math.Clamp(_config.ActionCostScavenge * (1.25f - missing), 0.25f, 1.8f);
                GoapFact repairReq = allowOutsideRepairTrip
                    ? GoapFact.OrdnanceSafe | GoapFact.HasRepairDropVisible
                    : GoapFact.InsideSafeRing | GoapFact.OrdnanceSafe | GoapFact.HasRepairDropVisible;
                ops[opCount++] = new GoapOperator(
                    GoapActionKind.AcquireRepair,
                    RequiredTrue: repairReq,
                    RequiredFalse: GoapFact.HullRepaired,
                    AddFacts: GoapFact.HullRepaired,
                    RemoveFacts: GoapFact.None,
                    Cost: repairCost);
            }

            if ((worldState & GoapFact.HasFiringLos) == 0)
            {
                ops[opCount++] = new GoapOperator(
                    GoapActionKind.PeekForLos,
                    RequiredTrue: GoapFact.InsideSafeRing | GoapFact.OrdnanceSafe | GoapFact.ThermalReady | GoapFact.HasVisibleEnemy,
                    RequiredFalse: GoapFact.HasFiringLos,
                    AddFacts: GoapFact.HasFiringLos,
                    RemoveFacts: GoapFact.None,
                    Cost: _config.ActionCostFlank * 0.75f);
            }

            if ((worldState & GoapFact.HasFlankPosition) == 0)
            {
                float flankScale = _tuning.FlankSkill > 0f ? Math.Clamp(_tuning.FlankSkill, 0.50f, 1.80f) : 1.0f;
                ops[opCount++] = new GoapOperator(
                    GoapActionKind.FlankTarget,
                    RequiredTrue: GoapFact.InsideSafeRing | GoapFact.OrdnanceSafe | GoapFact.ThermalReady | GoapFact.HasVisibleEnemy,
                    RequiredFalse: GoapFact.HasFlankPosition,
                    AddFacts: GoapFact.HasFlankPosition,
                    RemoveFacts: GoapFact.None,
                    Cost: _config.ActionCostFlank / flankScale);
            }

            GoapFact assaultPrecond = GoapFact.InsideSafeRing | GoapFact.OrdnanceSafe | GoapFact.ThermalReady | GoapFact.HasVisibleEnemy | GoapFact.HasFiringLos;
            if (string.Equals(_config.StrategyId, BotStrategyId.FlankAmbush, StringComparison.Ordinal))
            {
                assaultPrecond |= GoapFact.HasFlankPosition;
            }
            float aggroScale = _tuning.Aggression > 0f ? Math.Clamp(_tuning.Aggression, 0.50f, 1.80f) : 1.0f;
            ops[opCount++] = new GoapOperator(
                GoapActionKind.Assault,
                RequiredTrue: assaultPrecond,
                RequiredFalse: GoapFact.None,
                AddFacts: GoapFact.EnemyNeutralized,
                RemoveFacts: GoapFact.None,
                Cost: _config.ActionCostAssault / aggroScale);

            if ((worldState & GoapFact.HasVisibleEnemy) == 0)
            {
                if ((worldState & GoapFact.HasContactLead) != 0)
                {
                    ops[opCount++] = new GoapOperator(
                        GoapActionKind.SearchContact,
                        RequiredTrue: GoapFact.InsideSafeRing | GoapFact.OrdnanceSafe | GoapFact.HasContactLead,
                        RequiredFalse: GoapFact.HasVisibleEnemy,
                        AddFacts: GoapFact.HasVisibleEnemy | GoapFact.HasFiringLos,
                        RemoveFacts: GoapFact.None,
                        Cost: _config.ActionCostAssault * 1.1f);
                }

                ops[opCount++] = new GoapOperator(
                    GoapActionKind.HoldZone,
                    RequiredTrue: GoapFact.InsideSafeRing | GoapFact.OrdnanceSafe,
                    RequiredFalse: GoapFact.HasVisibleEnemy,
                    AddFacts: GoapFact.InZoneControl | GoapFact.HasVisibleEnemy | GoapFact.HasFiringLos,
                    RemoveFacts: GoapFact.None,
                    Cost: _config.ActionCostAssault * 1.4f);
            }

            GoapFact goal = SelectGoal(
                worldState,
                ringMargin,
                escapeUrgency,
                allowOutsideChassisTrip,
                allowOutsideRepairTrip,
                needsUrgentGear,
                hasCloseThreat,
                selfDurability,
                repairDist);
            _planLength = GoapPlanner.Plan(worldState, goal, ops.Slice(0, opCount), _config.PlanHorizon, _plan);
            _planStepIndex = 0;

            if (_planLength == 0)
            {
                _plan[0] = (worldState & GoapFact.InsideSafeRing) == 0
                    ? GoapActionKind.EscapeRing
                    : ((worldState & GoapFact.OrdnanceSafe) == 0 ? GoapActionKind.EvadeOrdnance : GoapActionKind.HoldZone);
                _planLength = 1;
            }
        }

        private GoapFact SelectGoal(
            GoapFact worldState,
            float ringMargin,
            float escapeUrgency,
            bool allowOutsideChassisTrip,
            bool allowOutsideRepairTrip,
            bool needsUrgentGear,
            bool hasCloseThreat,
            float selfDurability,
            float repairDist)
        {
            if (escapeUrgency >= 1.10f)
            {
                return GoapFact.InsideSafeRing;
            }
            if ((worldState & GoapFact.OrdnanceSafe) == 0)
            {
                return (worldState & GoapFact.InsideSafeRing) == 0
                    ? GoapFact.InsideSafeRing | GoapFact.OrdnanceSafe
                    : GoapFact.OrdnanceSafe;
            }
            if (allowOutsideRepairTrip &&
                (worldState & GoapFact.HullRepaired) == 0 &&
                (worldState & GoapFact.HasRepairDropVisible) != 0 &&
                (selfDurability < 0.72f || !hasCloseThreat || repairDist < 65f))
            {
                return GoapFact.OrdnanceSafe | GoapFact.HullRepaired;
            }
            if (allowOutsideChassisTrip &&
                (worldState & GoapFact.HasUpgradeChassis) == 0 &&
                (worldState & GoapFact.HasChassisDropVisible) != 0 &&
                (string.Equals(_config.StrategyId, BotStrategyId.SalvageScavenger, StringComparison.Ordinal) ||
                 (needsUrgentGear && !hasCloseThreat) ||
                 ringMargin < _config.RingMarginM))
            {
                return GoapFact.OrdnanceSafe | GoapFact.HasUpgradeChassis;
            }
            if ((worldState & GoapFact.InsideSafeRing) == 0)
            {
                return GoapFact.InsideSafeRing;
            }

            if ((worldState & GoapFact.HullRepaired) == 0 &&
                (worldState & GoapFact.HasRepairDropVisible) != 0 &&
                (selfDurability < 0.72f || !hasCloseThreat || repairDist < 65f))
            {
                return GoapFact.InsideSafeRing | GoapFact.OrdnanceSafe | GoapFact.HullRepaired;
            }

            if (string.Equals(_config.StrategyId, BotStrategyId.SalvageScavenger, StringComparison.Ordinal) ||
                (needsUrgentGear && !hasCloseThreat))
            {
                if ((worldState & GoapFact.HasUpgradeChassis) == 0 && (worldState & GoapFact.HasChassisDropVisible) != 0)
                {
                    return GoapFact.InsideSafeRing | GoapFact.OrdnanceSafe | GoapFact.HasUpgradeChassis;
                }
                if ((worldState & GoapFact.HasTargetWeapons) == 0 && (worldState & GoapFact.HasModuleDropVisible) != 0)
                {
                    return GoapFact.InsideSafeRing | GoapFact.OrdnanceSafe | GoapFact.HasTargetWeapons;
                }
            }

            switch (_config.StrategyId)
            {
                case BotStrategyId.SalvageScavenger:
                    return GoapFact.InsideSafeRing | GoapFact.OrdnanceSafe | GoapFact.ThermalReady | GoapFact.HasFiringLos | GoapFact.EnemyNeutralized;

                case BotStrategyId.FlankAmbush:
                    if ((worldState & GoapFact.HasVisibleEnemy) != 0)
                    {
                        return GoapFact.InsideSafeRing | GoapFact.OrdnanceSafe | GoapFact.ThermalReady | GoapFact.HasFiringLos | GoapFact.HasFlankPosition | GoapFact.EnemyNeutralized;
                    }
                    GoapFact flankGoal = GoapFact.InsideSafeRing | GoapFact.OrdnanceSafe | GoapFact.ThermalReady | GoapFact.EnemyNeutralized;
                    if ((worldState & GoapFact.HasContactLead) != 0)
                    {
                        flankGoal |= GoapFact.HasVisibleEnemy;
                    }
                    return flankGoal;

                case BotStrategyId.ZoneController:
                    if ((worldState & GoapFact.HasVisibleEnemy) != 0)
                    {
                        return GoapFact.InsideSafeRing | GoapFact.OrdnanceSafe | GoapFact.ThermalReady | GoapFact.HasFiringLos | GoapFact.EnemyNeutralized;
                    }
                    return GoapFact.InsideSafeRing | GoapFact.OrdnanceSafe | GoapFact.InZoneControl;

                default: // ThermalBrawler
                    return GoapFact.InsideSafeRing | GoapFact.OrdnanceSafe | GoapFact.ThermalReady | GoapFact.HasFiringLos | GoapFact.EnemyNeutralized;
            }
        }

        private static bool IsActionSatisfied(GoapActionKind action, GoapFact facts) => action switch
        {
            GoapActionKind.EscapeRing => (facts & GoapFact.InsideSafeRing) != 0,
            GoapActionKind.EvadeOrdnance => (facts & GoapFact.OrdnanceSafe) != 0,
            GoapActionKind.VentInCover => (facts & GoapFact.ThermalReady) != 0,
            GoapActionKind.AcquireChassis => (facts & GoapFact.HasUpgradeChassis) != 0 || (facts & GoapFact.HasChassisDropVisible) == 0,
            GoapActionKind.AcquireModule => (facts & GoapFact.HasTargetWeapons) != 0 || (facts & GoapFact.HasModuleDropVisible) == 0,
            GoapActionKind.AcquireRepair => (facts & GoapFact.HullRepaired) != 0 || (facts & GoapFact.HasRepairDropVisible) == 0,
            GoapActionKind.PeekForLos => (facts & GoapFact.HasFiringLos) != 0 || (facts & GoapFact.HasVisibleEnemy) == 0,
            GoapActionKind.FlankTarget => (facts & GoapFact.HasFlankPosition) != 0 || (facts & GoapFact.HasVisibleEnemy) == 0,
            GoapActionKind.SearchContact => (facts & GoapFact.HasVisibleEnemy) != 0 || (facts & GoapFact.HasContactLead) == 0,
            _ => false
        };

        private static void ComputeZoneHoldGoal(in BotObservation obs, float safeLimit, out float goalX, out float goalZ)
        {
            float rCap = MathF.Min(safeLimit * 0.45f, obs.Match.MapKind == ArenaMapKind.Sion ? 250f : 340f);
            float ang = obs.Self.SlotId * 1.15f + obs.Match.MatchTime * 0.22f;
            goalX = obs.Match.SafeRingCenterX;
            goalZ = obs.Match.SafeRingCenterZ;
            for (int k = 0; k < 4; k++)
            {
                float cx = obs.Match.SafeRingCenterX + MathF.Cos(ang + k * 0.6f) * rCap * 0.55f;
                float cz = obs.Match.SafeRingCenterZ + MathF.Sin(ang + k * 0.6f) * rCap * 0.55f;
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
