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
        EnemyNeutralized = 1u << 10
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
        HoldZone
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
            float bestPartialH = Heuristic(startState, goalRequiredTrue);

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

                    int existingIdx = -1;
                    for (int i = 0; i < count; i++)
                    {
                        if (nodes[i].State == nextState)
                        {
                            existingIdx = i;
                            break;
                        }
                    }

                    if (existingIdx >= 0)
                    {
                        if (nextG < nodes[existingIdx].G)
                        {
                            nodes[existingIdx].G = nextG;
                            nodes[existingIdx].F = nextF;
                            nodes[existingIdx].ParentIndex = currentIdx;
                            nodes[existingIdx].Action = op.Kind;
                            nodes[existingIdx].Depth = cur.Depth + 1;
                            nodes[existingIdx].Closed = false;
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
                            Depth = cur.Depth + 1,
                            Closed = false
                        };

                        if (h < bestPartialH)
                        {
                            bestPartialH = h;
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

        private static float Heuristic(GoapFact state, GoapFact goal)
        {
            uint missing = (uint)(goal & ~state);
            return BitOperations.PopCount(missing) * 0.75f;
        }
    }

    /// <summary>
    /// Symbolic Goal-Oriented Action Planning brain executing multi-step A* plans
    /// (e.g., VentInCover -> AcquireChassis -> FlankTarget -> Assault) over ArenaBots/Common.
    /// </summary>
    public sealed class GoapBrain : IBotBrain
    {
        private readonly string _id;
        private readonly GoapStrategyConfig _config;
        private readonly LoadoutPreference _loadoutPref;
        private readonly BotNavigationController _nav = new();

        private readonly GoapActionKind[] _plan = new GoapActionKind[8];
        private int _planLength;
        private int _planStepIndex;
        private float _replanTimer;
        private GoapFact _lastWorldState;
        private float _flankSideSign = 1f;
        private bool _ventingHeat;

        public GoapBrain(string id, GoapStrategyConfig config)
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
                BotStrategyId.SalvageScavenger => new LoadoutPreference(RangeWeight: 1.15f, DamageWeight: 1.35f, CoolingWeight: 1.25f, ArmorWeight: 1.20f),
                BotStrategyId.FlankAmbush => new LoadoutPreference(RangeWeight: 0.90f, DamageWeight: 1.50f, CoolingWeight: 1.10f, ArmorWeight: 0.95f),
                BotStrategyId.ThermalBrawler => new LoadoutPreference(RangeWeight: 0.80f, DamageWeight: 1.45f, CoolingWeight: 1.60f, ArmorWeight: 1.30f),
                _ => new LoadoutPreference(RangeWeight: 1.25f, DamageWeight: 1.20f, CoolingWeight: 1.20f, ArmorWeight: 1.15f)
            };
        }

        public string Id => _id;
        public GoapStrategyConfig Config => _config;
        public GoapActionKind CurrentPlannedAction => _planStepIndex < _planLength ? _plan[_planStepIndex] : GoapActionKind.None;

        public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind)
        {
            _nav.Reset(slotId);
            _planLength = 0;
            _planStepIndex = 0;
            _replanTimer = 0f;
            _lastWorldState = GoapFact.None;
            _flankSideSign = ((slotId + matchSeed) & 1) == 0 ? 1f : -1f;
            _ventingHeat = false;
        }

        public BotDecision Decide(in BotObservation obs)
        {
            bool poseJump = _nav.BeginTick(in obs);
            if (poseJump)
            {
                _planLength = 0;
                _planStepIndex = 0;
                _replanTimer = 0f;
            }

            if (obs.Self.InDropPod)
            {
                float dropBias = string.Equals(_config.StrategyId, BotStrategyId.SalvageScavenger, StringComparison.Ordinal) ? 0.30f : 0.48f;
                return BotNavigationController.DecideDropPod(in obs, dropBias);
            }

            float dt = obs.Match.Dt;
            var (equipCargoIndex, equipHardpointId) = BotLoadoutHelpers.SelectCargoEquip(in obs, _loadoutPref);

            float thermalHeadroom = BotLoadoutHelpers.ComputeThermalHeadroom(obs.Mounted, obs.Self.MaxThermalRatio);
            float effectiveHeat = MathF.Max(obs.Self.MaxThermalRatio, 1f - thermalHeadroom * 0.90f);
            if (effectiveHeat >= _config.ThermalVentThreshold)
            {
                _ventingHeat = true;
            }
            else if (effectiveHeat <= _config.ThermalVentThreshold - 0.16f)
            {
                _ventingHeat = false;
            }

            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            Vector3 eyePos = new(selfX, MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis), selfZ);
            float ringMargin = BotTacticalQueries.ComputeRingSafetyMargin(in obs);
            float safeLimit = MathF.Max(30f, obs.Match.SafeRingRadius - _config.RingMarginM);
            float maxWeaponRange = BotBallistics.ComputeEffectiveMaxWeaponRange(obs.Mounted);

            BotVisibleContender? bestFoe = SelectBestContender(in obs, maxWeaponRange, out float foeDist);
            BotVisibleSpectator? bestSpec = !bestFoe.HasValue
                ? BotTacticalQueries.SelectThreatSpectator(in obs, maxWeaponRange)
                : null;

            FindBestDrops(
                in obs,
                safeLimit,
                out BotVisibleDrop? bestChassisDrop,
                out float chassisDist,
                out BotVisibleDrop? bestModuleDrop,
                out float moduleDist);

            bool hasContact = FindContact(in obs, out float contactX, out float contactZ);

            float flankCos = 1f;
            float flankX = selfX;
            float flankZ = selfZ;
            if (bestFoe.HasValue)
            {
                float standOff = Math.Clamp(maxWeaponRange * _config.PreferRangeRatio, 40f, 180f);
                (flankX, flankZ, flankCos) = BotTacticalQueries.ComputeFlankApproachPoint(in obs, bestFoe.Value, standOff, _flankSideSign);
            }

            // 1. Build symbolic world state bitmask
            GoapFact worldState = BuildWorldState(
                in obs,
                ringMargin,
                bestFoe.HasValue,
                flankCos,
                bestChassisDrop.HasValue && _nav.ScavengeCooldown <= 0f,
                bestModuleDrop.HasValue && _nav.ScavengeCooldown <= 0f,
                hasContact);

            // 2. Replan via A* when interval expires, plan exhausted, or critical fact flipped
            _replanTimer -= dt;
            bool criticalFlip = ((worldState ^ _lastWorldState) &
                                 (GoapFact.InsideSafeRing | GoapFact.ThermalReady | GoapFact.HasVisibleEnemy | GoapFact.HasUpgradeChassis)) != 0;
            if (_replanTimer <= 0f || _planStepIndex >= _planLength || criticalFlip)
            {
                Replan(worldState);
                _replanTimer = _config.ReplanIntervalSec;
                _lastWorldState = worldState;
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

            // 3. Ordnance dodge reflex (layered over locomotion without corrupting symbolic plan)
            bool hasDodge = BotTacticalQueries.TryComputeOrdnanceDodge(in obs, 52f, out float dodgeX, out float dodgeZ, out _);

            float goalX = obs.Match.SafeRingCenterX;
            float goalZ = obs.Match.SafeRingCenterZ;
            int? chasedDropId = null;
            bool interactPickup = false;
            int? preferredSwapDropId = null;
            bool slowApproach = false;
            bool suppressFireForVent = false;

            if (hasDodge && activeAction != GoapActionKind.EscapeRing)
            {
                goalX = selfX + dodgeX * 34f;
                goalZ = selfZ + dodgeZ * 34f;
            }
            else
            {
                switch (activeAction)
                {
                    case GoapActionKind.EscapeRing:
                        goalX = obs.Match.SafeRingCenterX;
                        goalZ = obs.Match.SafeRingCenterZ;
                        break;

                    case GoapActionKind.VentInCover:
                        suppressFireForVent = true;
                        if (bestFoe.HasValue &&
                            BotTacticalQueries.TryFindCoverOrHullDownPoint(
                                in obs,
                                bestFoe.Value.AimPosition,
                                wantBreakLos: true,
                                sampleRadiusM: 28f,
                                out float covX,
                                out float covZ))
                        {
                            goalX = covX;
                            goalZ = covZ;
                        }
                        else if (bestFoe.HasValue)
                        {
                            float awayYaw = MathF.Atan2(selfX - bestFoe.Value.Position.X, selfZ - bestFoe.Value.Position.Z);
                            goalX = selfX + MathF.Sin(awayYaw) * 32f;
                            goalZ = selfZ + MathF.Cos(awayYaw) * 32f;
                        }
                        else
                        {
                            goalX = obs.Match.SafeRingCenterX;
                            goalZ = obs.Match.SafeRingCenterZ;
                        }
                        break;

                    case GoapActionKind.AcquireChassis when bestChassisDrop.HasValue:
                        goalX = bestChassisDrop.Value.X;
                        goalZ = bestChassisDrop.Value.Z;
                        chasedDropId = bestChassisDrop.Value.DropId;
                        slowApproach = true;
                        if (chassisDist <= 7.0f)
                        {
                            interactPickup = true;
                            preferredSwapDropId = bestChassisDrop.Value.DropId;
                            _nav.SetScavengeCooldown(2.0f);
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

                    case GoapActionKind.FlankTarget when bestFoe.HasValue:
                        goalX = flankX;
                        goalZ = flankZ;
                        break;

                    case GoapActionKind.Assault when bestFoe.HasValue:
                    {
                        var foe = bestFoe.Value;
                        float desiredRange = Math.Clamp(maxWeaponRange * _config.PreferRangeRatio, 38f, 175f);
                        float toSelfX = selfX - foe.Position.X;
                        float toSelfZ = selfZ - foe.Position.Z;
                        float baseAng = MathF.Atan2(toSelfZ, toSelfX) + 0.42f * _flankSideSign;
                        goalX = foe.Position.X + MathF.Cos(baseAng) * desiredRange;
                        goalZ = foe.Position.Z + MathF.Sin(baseAng) * desiredRange;
                        break;
                    }

                    case GoapActionKind.SearchContact when hasContact:
                        goalX = contactX;
                        goalZ = contactZ;
                        break;

                    default:
                        ComputeZoneHoldGoal(in obs, safeLimit, out goalX, out goalZ);
                        break;
                }
            }

            if (!interactPickup && _nav.ScavengeCooldown <= 0f)
            {
                if (bestChassisDrop.HasValue && chassisDist <= 6.8f)
                {
                    interactPickup = true;
                    preferredSwapDropId = bestChassisDrop.Value.DropId;
                    _nav.SetScavengeCooldown(2.0f);
                }
                else if (bestModuleDrop.HasValue && moduleDist <= 6.5f)
                {
                    interactPickup = true;
                    preferredSwapDropId = bestModuleDrop.Value.DropId;
                    _nav.SetScavengeCooldown(1.6f);
                }
            }

            _nav.TrackChasedDrop(chasedDropId, dt);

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

                bool killPush = foe.CoreHpRatio < 0.24f;
                bool heatOk = (!suppressFireForVent && !_ventingHeat) || killPush;
                wantFire = hasReadyInArc &&
                           heatOk &&
                           foeDist <= maxWeaponRange * 1.05f &&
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

                wantFire = !_ventingHeat &&
                           hasReadyInArc &&
                           specDist <= maxWeaponRange &&
                           obs.World.HasLineOfSight(eyePos.X, eyePos.Y, eyePos.Z, spec.AimPosition.X, spec.AimPosition.Y, spec.AimPosition.Z);
            }
            else
            {
                float lookDx = goalX - selfX;
                float lookDz = goalZ - selfZ;
                float lookLen = MathF.Sqrt(lookDx * lookDx + lookDz * lookDz);
                if (lookLen > 2f)
                {
                    aimX = selfX + (lookDx / lookLen) * 48f;
                    aimZ = selfZ + (lookDz / lookLen) * 48f;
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

        private GoapFact BuildWorldState(
            in BotObservation obs,
            float ringMargin,
            bool hasVisibleEnemy,
            float flankCos,
            bool hasChassisDrop,
            bool hasModuleDrop,
            bool hasContact)
        {
            GoapFact facts = GoapFact.None;

            if (ringMargin >= _config.RingMarginM)
            {
                facts |= GoapFact.InsideSafeRing;
            }
            if (!_ventingHeat)
            {
                facts |= GoapFact.ThermalReady;
            }
            if (Catalog.GetChassisUpgradeScore(obs.Self.Chassis) >= _config.MinUpgradeChassisScore)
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
            if (hasVisibleEnemy)
            {
                facts |= GoapFact.HasVisibleEnemy;
                if (flankCos <= _config.FlankAngleBias)
                {
                    facts |= GoapFact.HasFlankPosition;
                }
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

        private void Replan(GoapFact worldState)
        {
            Span<GoapOperator> ops = stackalloc GoapOperator[8];
            int opCount = 0;

            ops[opCount++] = new GoapOperator(
                GoapActionKind.EscapeRing,
                RequiredTrue: GoapFact.None,
                RequiredFalse: GoapFact.InsideSafeRing,
                AddFacts: GoapFact.InsideSafeRing,
                RemoveFacts: GoapFact.None,
                Cost: _config.ActionCostRingEscape);

            ops[opCount++] = new GoapOperator(
                GoapActionKind.VentInCover,
                RequiredTrue: GoapFact.InsideSafeRing,
                RequiredFalse: GoapFact.ThermalReady,
                AddFacts: GoapFact.ThermalReady,
                RemoveFacts: GoapFact.None,
                Cost: _config.ActionCostVentInCover);

            ops[opCount++] = new GoapOperator(
                GoapActionKind.AcquireChassis,
                RequiredTrue: GoapFact.InsideSafeRing | GoapFact.HasChassisDropVisible,
                RequiredFalse: GoapFact.HasUpgradeChassis,
                AddFacts: GoapFact.HasUpgradeChassis,
                RemoveFacts: GoapFact.None,
                Cost: _config.ActionCostScavenge);

            ops[opCount++] = new GoapOperator(
                GoapActionKind.AcquireModule,
                RequiredTrue: GoapFact.InsideSafeRing | GoapFact.HasModuleDropVisible,
                RequiredFalse: GoapFact.HasTargetWeapons,
                AddFacts: GoapFact.HasTargetWeapons,
                RemoveFacts: GoapFact.None,
                Cost: _config.ActionCostScavenge * 1.15f);

            ops[opCount++] = new GoapOperator(
                GoapActionKind.FlankTarget,
                RequiredTrue: GoapFact.InsideSafeRing | GoapFact.HasVisibleEnemy,
                RequiredFalse: GoapFact.HasFlankPosition,
                AddFacts: GoapFact.HasFlankPosition,
                RemoveFacts: GoapFact.None,
                Cost: _config.ActionCostFlank);

            GoapFact assaultPrecond = GoapFact.InsideSafeRing | GoapFact.ThermalReady | GoapFact.HasVisibleEnemy;
            if (string.Equals(_config.StrategyId, BotStrategyId.FlankAmbush, StringComparison.Ordinal))
            {
                assaultPrecond |= GoapFact.HasFlankPosition;
            }
            ops[opCount++] = new GoapOperator(
                GoapActionKind.Assault,
                RequiredTrue: assaultPrecond,
                RequiredFalse: GoapFact.None,
                AddFacts: GoapFact.EnemyNeutralized,
                RemoveFacts: GoapFact.None,
                Cost: _config.ActionCostAssault);

            ops[opCount++] = new GoapOperator(
                GoapActionKind.SearchContact,
                RequiredTrue: GoapFact.InsideSafeRing | GoapFact.HasContactLead,
                RequiredFalse: GoapFact.HasVisibleEnemy,
                AddFacts: GoapFact.HasVisibleEnemy,
                RemoveFacts: GoapFact.None,
                Cost: _config.ActionCostAssault * 1.1f);

            ops[opCount++] = new GoapOperator(
                GoapActionKind.HoldZone,
                RequiredTrue: GoapFact.InsideSafeRing,
                RequiredFalse: GoapFact.None,
                AddFacts: GoapFact.InZoneControl | GoapFact.HasVisibleEnemy,
                RemoveFacts: GoapFact.None,
                Cost: _config.ActionCostAssault * 1.4f);

            GoapFact goal = SelectGoal(worldState);
            _planLength = GoapPlanner.Plan(worldState, goal, ops.Slice(0, opCount), _config.PlanHorizon, _plan);
            _planStepIndex = 0;

            if (_planLength == 0)
            {
                _plan[0] = (worldState & GoapFact.InsideSafeRing) == 0
                    ? GoapActionKind.EscapeRing
                    : GoapActionKind.HoldZone;
                _planLength = 1;
            }
        }

        private GoapFact SelectGoal(GoapFact worldState)
        {
            if ((worldState & GoapFact.InsideSafeRing) == 0)
            {
                return GoapFact.InsideSafeRing;
            }

            switch (_config.StrategyId)
            {
                case BotStrategyId.SalvageScavenger:
                    if ((worldState & GoapFact.HasUpgradeChassis) == 0 && (worldState & GoapFact.HasChassisDropVisible) != 0)
                    {
                        return GoapFact.InsideSafeRing | GoapFact.HasUpgradeChassis;
                    }
                    if ((worldState & GoapFact.HasTargetWeapons) == 0 && (worldState & GoapFact.HasModuleDropVisible) != 0)
                    {
                        return GoapFact.InsideSafeRing | GoapFact.HasTargetWeapons;
                    }
                    return GoapFact.InsideSafeRing | GoapFact.ThermalReady | GoapFact.EnemyNeutralized;

                case BotStrategyId.FlankAmbush:
                    if ((worldState & GoapFact.HasVisibleEnemy) != 0)
                    {
                        return GoapFact.InsideSafeRing | GoapFact.ThermalReady | GoapFact.HasFlankPosition | GoapFact.EnemyNeutralized;
                    }
                    return GoapFact.InsideSafeRing | GoapFact.EnemyNeutralized;

                case BotStrategyId.ZoneController:
                    if ((worldState & GoapFact.HasVisibleEnemy) != 0)
                    {
                        return GoapFact.InsideSafeRing | GoapFact.ThermalReady | GoapFact.EnemyNeutralized;
                    }
                    return GoapFact.InsideSafeRing | GoapFact.InZoneControl;

                default: // ThermalBrawler
                    return GoapFact.InsideSafeRing | GoapFact.ThermalReady | GoapFact.EnemyNeutralized;
            }
        }

        private static bool IsActionSatisfied(GoapActionKind action, GoapFact facts) => action switch
        {
            GoapActionKind.EscapeRing => (facts & GoapFact.InsideSafeRing) != 0,
            GoapActionKind.VentInCover => (facts & GoapFact.ThermalReady) != 0,
            GoapActionKind.AcquireChassis => (facts & GoapFact.HasUpgradeChassis) != 0 || (facts & GoapFact.HasChassisDropVisible) == 0,
            GoapActionKind.AcquireModule => (facts & GoapFact.HasTargetWeapons) != 0 || (facts & GoapFact.HasModuleDropVisible) == 0,
            GoapActionKind.FlankTarget => (facts & GoapFact.HasFlankPosition) != 0 || (facts & GoapFact.HasVisibleEnemy) == 0,
            GoapActionKind.SearchContact => (facts & GoapFact.HasVisibleEnemy) != 0 || (facts & GoapFact.HasContactLead) == 0,
            _ => false
        };

        private static BotVisibleContender? SelectBestContender(in BotObservation obs, float maxWeaponRange, out float selectedDist)
        {
            BotVisibleContender? best = null;
            float bestScore = float.PositiveInfinity;
            selectedDist = float.PositiveInfinity;
            float limit = MathF.Max(340f, maxWeaponRange * 1.25f);

            for (int i = 0; i < obs.VisibleContenders.Length; i++)
            {
                ref readonly var foe = ref obs.VisibleContenders[i];
                float dist = Vector3.Distance(obs.Self.Position, foe.Position);
                if (dist > limit)
                {
                    continue;
                }
                float hpScale = 0.45f + 0.55f * foe.CoreHpRatio;
                float score = dist * hpScale;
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
            out float chassisDist,
            out BotVisibleDrop? bestModule,
            out float moduleDist)
        {
            bestChassis = null;
            chassisDist = float.PositiveInfinity;
            bestModule = null;
            moduleDist = float.PositiveInfinity;
            float safeLimitSq = safeLimit * safeLimit;
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;

            for (int i = 0; i < obs.VisibleDrops.Length; i++)
            {
                ref readonly var drop = ref obs.VisibleDrops[i];
                if (_nav.IsDropIgnored(drop.DropId) || obs.World.IsPointBlocked(drop.X, drop.Z, 1.2f))
                {
                    continue;
                }
                float rdx = drop.X - obs.Match.SafeRingCenterX;
                float rdz = drop.Z - obs.Match.SafeRingCenterZ;
                if (rdx * rdx + rdz * rdz > safeLimitSq)
                {
                    continue;
                }
                float dist = MathF.Sqrt((drop.X - selfX) * (drop.X - selfX) + (drop.Z - selfZ) * (drop.Z - selfZ));
                if (dist > 340f)
                {
                    continue;
                }
                float util = BotLoadoutHelpers.EvaluateDropUtility(in obs, in drop, 1.2f, _loadoutPref);
                if (util <= 0.01f)
                {
                    continue;
                }

                if (drop.Chassis is not null && dist < chassisDist)
                {
                    bestChassis = drop;
                    chassisDist = dist;
                }
                else if (drop.Module is not null && dist < moduleDist)
                {
                    bestModule = drop;
                    moduleDist = dist;
                }
            }
        }

        private static bool FindContact(in BotObservation obs, out float x, out float z)
        {
            if (obs.GunfirePings.Length > 0)
            {
                x = obs.GunfirePings[0].X;
                z = obs.GunfirePings[0].Z;
                return true;
            }
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float bestSq = 400f * 400f;
            x = 0f;
            z = 0f;
            bool found = false;
            for (int i = 0; i < obs.RadarGhosts.Length; i++)
            {
                ref readonly var g = ref obs.RadarGhosts[i];
                if (g.IsSpectator || g.LastSeenAge > 6f)
                {
                    continue;
                }
                float d2 = (g.LastSeenX - selfX) * (g.LastSeenX - selfX) + (g.LastSeenZ - selfZ) * (g.LastSeenZ - selfZ);
                if (d2 < bestSq && d2 > 144f)
                {
                    bestSq = d2;
                    x = g.LastSeenX;
                    z = g.LastSeenZ;
                    found = true;
                }
            }
            return found;
        }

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
