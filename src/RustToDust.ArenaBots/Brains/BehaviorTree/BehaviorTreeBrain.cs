using System;
using System.Numerics;
using RustToDust.ArenaBots.Common;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBots.Brains.BehaviorTree
{
    public enum BtStatus : byte
    {
        Failure = 0,
        Success = 1,
        Running = 2
    }

    /// <summary>
    /// Pre-allocated per-brain blackboard populated each tick from BotObservation so
    /// BehaviorTree nodes execute completely allocation-free.
    /// </summary>
    public sealed class BotBlackboard
    {
        public float Dt;
        public float MatchTime;
        public int SlotId;
        public ArenaMapKind MapKind;
        public Vector3 SelfPos;
        public Vector3 EyePos;
        public float SelfYaw;
        public float SelfCoreHpRatio;
        public float SelfArmorRatio;
        public float SelfDurability;
        public float MaxWeaponRange;
        public float SelectedWeaponRange;
        public float RingMargin;
        public float EscapeUrgency;
        public float SafeRingCenterX;
        public float SafeRingCenterZ;
        public float SafeLimit;
        public bool ThermalPaused;

        public byte FireGroupMask;
        public bool AllWeaponsHot;
        public float SquadFlankOffsetRad;
        public bool AllyInLineOfFire;

        public bool HasDodge;
        public float DodgeX;
        public float DodgeZ;
        public float OrdnanceUrgency;

        public bool HasTarget;
        public BotVisibleContender Target;
        public float TargetDist;
        public bool TargetHasLos;
        public bool HasReadyInArc;
        public bool TurretFireCleared;
        public float DynamicSpreadRad;
        public Vector3 TargetIntercept;
        public float FlankX;
        public float FlankZ;
        public float FlankCos;
        public float CombatGoalX;
        public float CombatGoalZ;

        public bool HasCoverPoint;
        public float CoverX;
        public float CoverZ;
        public bool HasPeekPoint;
        public float PeekX;
        public float PeekZ;
        public float CoverCacheTimer;
        public int CachedCoverTargetId = -1;
        public int CachedCoverMode;

        public bool HasSpectator;
        public BotVisibleSpectator Spectator;
        public float SpectatorDist;
        public Vector3 SpectatorIntercept;
        public bool SpectatorCanFire;

        public bool HasDrop;
        public bool HasChassisDrop;
        public BotVisibleDrop Drop;
        public float DropDist;

        public bool HasRepairDrop;
        public BotVisibleDrop RepairDrop;
        public float RepairDropDist;

        public bool HasContact;
        public float ContactX;
        public float ContactZ;

        public bool HasSquadAnchor;
        public float SquadAnchorX;
        public float SquadAnchorZ;

        public float PatrolGoalX;
        public float PatrolGoalZ;

        // Live weapon-archetype classification & cadence corner-peek
        public BotWeaponArchetype LiveWeaponArchetype;
        public string EffectiveStrategyId = BotStrategyId.ZoneController;
        public float EffectiveRangeRatio = 0.65f;
        public bool CornerPeekActive;
        public CornerPeekPhase CornerPeekPhase;
        public float CornerPeekGoalX;
        public float CornerPeekGoalZ;
        public bool CornerPeekSlowApproach;
        public bool CornerPeekAllowReverseStep;
        public bool CornerPeekSuppressFire;

        // Mutable persistent BT state
        public float PeekCommitTimer;
        public float CoverBreakTimer;
        public float StrafeSign = 1f;
        public float StrafeTimer;

        // Outputs written by leaf BtAction nodes
        public float GoalX;
        public float GoalZ;
        public bool GoalIsRing;
        public bool WantFire;
        public bool SlowApproach;
        public bool AllowReverseStep;
        public int? ChasedDropId;
        public bool InteractPickup;
        public bool HoldChassisSwap;
        public int? PreferredSwapDropId;
    }

    public abstract class BtNode
    {
        public abstract BtStatus Tick(BotBlackboard bb);
        public virtual void Reset() { }
    }

    public sealed class BtSelector : BtNode
    {
        private readonly BtNode[] _children;
        public BtSelector(params BtNode[] children) => _children = children;

        public override BtStatus Tick(BotBlackboard bb)
        {
            for (int i = 0; i < _children.Length; i++)
            {
                BtStatus st = _children[i].Tick(bb);
                if (st != BtStatus.Failure)
                {
                    return st;
                }
            }
            return BtStatus.Failure;
        }

        public override void Reset()
        {
            for (int i = 0; i < _children.Length; i++)
            {
                _children[i].Reset();
            }
        }
    }

    public sealed class BtSequence : BtNode
    {
        private readonly BtNode[] _children;
        public BtSequence(params BtNode[] children) => _children = children;

        public override BtStatus Tick(BotBlackboard bb)
        {
            for (int i = 0; i < _children.Length; i++)
            {
                BtStatus st = _children[i].Tick(bb);
                if (st != BtStatus.Success)
                {
                    return st;
                }
            }
            return BtStatus.Success;
        }

        public override void Reset()
        {
            for (int i = 0; i < _children.Length; i++)
            {
                _children[i].Reset();
            }
        }
    }

    public sealed class BtMemSequence : BtNode
    {
        private readonly BtNode[] _children;
        private int _runningIndex;

        public BtMemSequence(params BtNode[] children) => _children = children;

        public override BtStatus Tick(BotBlackboard bb)
        {
            for (int i = _runningIndex; i < _children.Length; i++)
            {
                BtStatus st = _children[i].Tick(bb);
                if (st == BtStatus.Running)
                {
                    _runningIndex = i;
                    return BtStatus.Running;
                }
                if (st == BtStatus.Failure)
                {
                    _runningIndex = 0;
                    return BtStatus.Failure;
                }
            }
            _runningIndex = 0;
            return BtStatus.Success;
        }

        public override void Reset()
        {
            _runningIndex = 0;
            for (int i = 0; i < _children.Length; i++)
            {
                _children[i].Reset();
            }
        }
    }

    public sealed class BtCondition : BtNode
    {
        private readonly Func<BotBlackboard, bool> _predicate;
        public BtCondition(Func<BotBlackboard, bool> predicate) => _predicate = predicate;
        public override BtStatus Tick(BotBlackboard bb) => _predicate(bb) ? BtStatus.Success : BtStatus.Failure;
    }

    public sealed class BtCooldown : BtNode
    {
        private readonly BtNode _child;
        private readonly float _cooldownSec;
        private float _remaining;

        public BtCooldown(float cooldownSec, BtNode child)
        {
            _cooldownSec = cooldownSec;
            _child = child;
        }

        public override BtStatus Tick(BotBlackboard bb)
        {
            if (_remaining > 0f)
            {
                _remaining = MathF.Max(0f, _remaining - bb.Dt);
                return BtStatus.Failure;
            }
            BtStatus st = _child.Tick(bb);
            if (st == BtStatus.Success)
            {
                _remaining = _cooldownSec;
            }
            return st;
        }

        public override void Reset()
        {
            _remaining = 0f;
            _child.Reset();
        }
    }

    public sealed class BtAction : BtNode
    {
        private readonly Func<BotBlackboard, BtStatus> _execute;
        public BtAction(Func<BotBlackboard, BtStatus> execute) => _execute = execute;
        public override BtStatus Tick(BotBlackboard bb) => _execute(bb);
    }

    /// <summary>
    /// Allocation-free compositional Behavior Tree brain constructing strategy-specific
    /// priority, acquireFiringLos peek, and stealth/kite/zone subtrees over ArenaBots/Common.
    /// </summary>
    public sealed class BehaviorTreeBrain : IBotBrain
    {
        private readonly string _id;
        private readonly BehaviorTreeStrategyConfig _config;
        private readonly ContenderTuning _tuning;
        private readonly LoadoutPreference _loadoutPref;
        private readonly BotNavigationController _nav = new();
        private readonly BotGunneryController _gunnery = new();
        private readonly BotBlackboard _bb = new();
        private readonly BtNode _root;
        private BotThermalController _thermal;
        private BotCornerPeekController _cornerPeek;
        private float _lastSteer;

        public BehaviorTreeBrain(string id, BehaviorTreeStrategyConfig config)
            : this(id, config, null)
        {
        }

        public BehaviorTreeBrain(string id, BehaviorTreeStrategyConfig config, ContenderTuning? tuning)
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
                BotStrategyId.KiteSniper => new LoadoutPreference(RangeWeight: 1.65f, DamageWeight: 1.20f, CoolingWeight: 1.15f, ArmorWeight: 0.85f),
                BotStrategyId.FlankAmbush => new LoadoutPreference(RangeWeight: 0.95f, DamageWeight: 1.50f, CoolingWeight: 1.10f, ArmorWeight: 0.95f),
                _ => new LoadoutPreference(RangeWeight: 1.30f, DamageWeight: 1.25f, CoolingWeight: 1.25f, ArmorWeight: 1.15f)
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

            _root = BuildTree(config);
        }

        public string Id => _id;
        public BehaviorTreeStrategyConfig Config => _config;

        public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind)
        {
            _nav.Reset(slotId);
            _gunnery.Reset(0f);
            _thermal.Reset();
            _cornerPeek.Reset();
            _root.Reset();
            _lastSteer = 0f;
            _bb.TurretFireCleared = false;
            _bb.DynamicSpreadRad = 0.012f;
            _bb.ThermalPaused = false;
            _bb.AllWeaponsHot = false;
            _bb.FireGroupMask = 0;
            _bb.PeekCommitTimer = 0f;
            _bb.CoverBreakTimer = 0f;
            _bb.CoverCacheTimer = 0f;
            _bb.CachedCoverTargetId = -1;
            _bb.CachedCoverMode = 0;
            _bb.HasCoverPoint = false;
            _bb.HasPeekPoint = false;
            _bb.StrafeSign = ((slotId ^ matchSeed) & 1) == 0 ? 1f : -1f;
            _bb.StrafeTimer = 2.0f + (slotId % 3) * 0.35f;
        }

        public BotDecision Decide(in BotObservation obs)
        {
            bool poseJump = _nav.BeginTick(in obs);
            _gunnery.SyncTick(in obs, poseJump);
            if (poseJump)
            {
                _cornerPeek.Reset();
                _root.Reset();
                _bb.PeekCommitTimer = 0f;
                _bb.CoverBreakTimer = 0f;
                _bb.CoverCacheTimer = 0f;
                _bb.CachedCoverTargetId = -1;
                _bb.CachedCoverMode = 0;
                _bb.HasCoverPoint = false;
                _bb.HasPeekPoint = false;
            }

            if (obs.Self.InDropPod)
            {
                return BotNavigationController.DecideDropPod(in obs, chassisBias: 0.45f, _tuning.IsNeutral ? null : _tuning);
            }

            var (equipCargoIndex, equipHardpointId) = BotLoadoutHelpers.SelectCargoEquip(in obs, _loadoutPref);

            PopulateBlackboard(in obs);
            _root.Tick(_bb);

            // Opportunistic module tap or chassis hold when right on top of a useful drop
            if (!_bb.InteractPickup && !_bb.HoldChassisSwap && _nav.ScavengeCooldown <= 0f && _bb.HasDrop && _bb.DropDist <= 6.8f)
            {
                if (_bb.HasChassisDrop)
                {
                    _bb.HoldChassisSwap = true;
                    _bb.PreferredSwapDropId = _bb.Drop.DropId;
                }
                else
                {
                    _bb.InteractPickup = true;
                    _bb.PreferredSwapDropId = _bb.Drop.DropId;
                    _nav.SetScavengeCooldown(1.8f);
                }
            }

            _nav.TrackChasedDrop(_bb.ChasedDropId, obs.Match.Dt);

            float aimX = _bb.SelfPos.X + MathF.Sin(_bb.SelfYaw) * 40f;
            float aimY = _bb.EyePos.Y;
            float aimZ = _bb.SelfPos.Z + MathF.Cos(_bb.SelfYaw) * 40f;
            float navAimX = aimX;
            float navAimZ = aimZ;
            int? diagTargetId = null;

            if (_bb.HasTarget)
            {
                aimX = _bb.TargetIntercept.X;
                aimY = _bb.TargetIntercept.Y;
                aimZ = _bb.TargetIntercept.Z;
                navAimX = _bb.Target.AimPosition.X;
                navAimZ = _bb.Target.AimPosition.Z;
                diagTargetId = _bb.Target.SlotId;
            }
            else if (_bb.HasSpectator)
            {
                aimX = _bb.SpectatorIntercept.X;
                aimY = _bb.SpectatorIntercept.Y;
                aimZ = _bb.SpectatorIntercept.Z;
                navAimX = _bb.Spectator.AimPosition.X;
                navAimZ = _bb.Spectator.AimPosition.Z;
            }
            else
            {
                float lookX;
                float lookZ;
                if (_bb.CornerPeekActive &&
                    BotTacticalQueries.TryFindCornerPeekGhostTarget(in obs, _cornerPeek.CachedTargetId, 4.5f, out _, out Vector3 ghostAim))
                {
                    lookX = ghostAim.X;
                    lookZ = ghostAim.Z;
                }
                else
                {
                    float ldx = _bb.GoalX - _bb.SelfPos.X;
                    float ldz = _bb.GoalZ - _bb.SelfPos.Z;
                    float len = MathF.Sqrt(ldx * ldx + ldz * ldz);
                    lookX = len > 2f ? _bb.SelfPos.X + (ldx / len) * 50f : aimX;
                    lookZ = len > 2f ? _bb.SelfPos.Z + (ldz / len) * 50f : aimZ;
                }
                _gunnery.StepIdle(
                    in obs,
                    lookAimX: lookX,
                    lookAimZ: lookZ,
                    steer: _lastSteer,
                    out aimX,
                    out aimY,
                    out aimZ);
                navAimX = lookX;
                navAimZ = lookZ;
                _bb.DynamicSpreadRad = _gunnery.DynamicSpreadRad;
            }

            var steerOut = _nav.SteerTowardGoal(
                in obs,
                _bb.GoalX,
                _bb.GoalZ,
                _bb.HasTarget,
                navAimX,
                navAimZ,
                _bb.ChasedDropId,
                _bb.SlowApproach,
                ringGoal: _bb.GoalIsRing,
                allowReverseStep: _bb.AllowReverseStep);
            _lastSteer = steerOut.Steer;

            bool emergencyThreat = _bb.GoalIsRing || _bb.HasDodge;
            var (holdForRepair, useRepairPatch, useNanokit) = BotLoadoutHelpers.EvaluateStoredRepairIntent(in obs, emergencyThreat);
            float throttleOut = holdForRepair ? 0f : steerOut.Throttle;
            float steerCmdOut = holdForRepair ? 0f : steerOut.Steer;
            bool brakeOut = holdForRepair || (_bb.HoldChassisSwap && _bb.HasChassisDrop && _bb.DropDist <= 5.5f);

            return new BotDecision(
                Throttle: throttleOut,
                Steer: steerCmdOut,
                AimWorldX: aimX,
                AimWorldZ: aimZ,
                Fire: _bb.WantFire,
                Brake: brakeOut,
                AimWorldY: aimY,
                VerticalThrottle: holdForRepair ? 0f : steerOut.VerticalThrottle,
                InteractPickup: _bb.InteractPickup,
                PreferredSwapDropId: _bb.PreferredSwapDropId,
                EquipCargoIndex: equipCargoIndex,
                EquipHardpointId: equipHardpointId,
                ExtraSpreadRad: _bb.DynamicSpreadRad,
                DiagnosticTargetContenderId: diagTargetId,
                FireGroupMask: _bb.WantFire ? _bb.FireGroupMask : (byte)0,
                HoldChassisSwap: _bb.HoldChassisSwap,
                UseRepairPatch: useRepairPatch,
                UseNanokit: useNanokit);
        }

        private void PopulateBlackboard(in BotObservation obs)
        {
            float dt = obs.Match.Dt;
            _bb.Dt = dt;
            _bb.MatchTime = obs.Match.MatchTime;
            _bb.SlotId = obs.Self.SlotId;
            _bb.MapKind = obs.Match.MapKind;
            _bb.SelfPos = obs.Self.Position;
            _bb.SelfYaw = obs.Self.Yaw;
            _bb.EyePos = new Vector3(
                obs.Self.Position.X,
                MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis),
                obs.Self.Position.Z);
            _bb.SelfCoreHpRatio = obs.Self.MaxCoreHp > 0f ? Math.Clamp(obs.Self.CoreHp / obs.Self.MaxCoreHp, 0f, 1f) : 1f;
            _bb.SelfArmorRatio = obs.Self.TotalArmorRatio;
            _bb.SelfDurability = 0.60f * _bb.SelfCoreHpRatio + 0.40f * _bb.SelfArmorRatio;
            _bb.MaxWeaponRange = BotBallistics.ComputeEffectiveMaxWeaponRange(obs.Mounted);
            _bb.SelectedWeaponRange = _bb.MaxWeaponRange;
            _bb.RingMargin = BotTacticalQueries.ComputeRingSafetyMargin(in obs);
            _bb.EscapeUrgency = RingRisk.ComputeEscapeUrgency(in obs, _bb.RingMargin, _config.RingEscapeMarginM);
            _bb.SafeRingCenterX = obs.Match.SafeRingCenterX;
            _bb.SafeRingCenterZ = obs.Match.SafeRingCenterZ;
            _bb.SafeLimit = MathF.Max(30f, obs.Match.SafeRingRadius - _config.RingEscapeMarginM);
            _bb.SquadFlankOffsetRad = BotTacticalQueries.ComputeSquadFlankOffsetRad(in obs);

            _bb.StrafeTimer -= dt;
            if (_bb.StrafeTimer <= 0f)
            {
                _bb.StrafeSign = -_bb.StrafeSign;
                _bb.StrafeTimer = 2.2f;
            }
            if (_bb.PeekCommitTimer > 0f)
            {
                _bb.PeekCommitTimer = MathF.Max(0f, _bb.PeekCommitTimer - dt);
            }
            if (_bb.CoverBreakTimer > 0f)
            {
                _bb.CoverBreakTimer = MathF.Max(0f, _bb.CoverBreakTimer - dt);
            }
            if (_bb.CoverCacheTimer > 0f)
            {
                _bb.CoverCacheTimer = MathF.Max(0f, _bb.CoverCacheTimer - dt);
            }

            // Reset per-tick outputs
            _bb.GoalX = _bb.SafeRingCenterX;
            _bb.GoalZ = _bb.SafeRingCenterZ;
            _bb.GoalIsRing = false;
            _bb.WantFire = false;
            _bb.SlowApproach = false;
            _bb.AllowReverseStep = false;
            _bb.ChasedDropId = null;
            _bb.InteractPickup = false;
            _bb.HoldChassisSwap = false;
            _bb.PreferredSwapDropId = null;
            _bb.AllyInLineOfFire = false;

            WeaponLoadoutProfile loadout = BotWeaponClassifier.Classify(obs.Mounted, _config.StrategyId);
            _bb.LiveWeaponArchetype = loadout.PrimaryArchetype;
            _bb.EffectiveStrategyId = loadout.EffectiveStrategyId;
            _bb.EffectiveRangeRatio = Math.Clamp(
                BotWeaponClassifier.BlendStandOffRatio(_config.EngageRangeRatio, in loadout) + _tuning.PreferredRangeBias,
                0.18f,
                0.96f);

            float dodgeRadius = _config.DodgeThreatRadiusM * (_tuning.DodgeSkill > 0f ? Math.Clamp(_tuning.DodgeSkill, 0.65f, 1.45f) : 1.0f);
            OrdnanceThreatAssessment ordThreat = BotTacticalQueries.AssessOrdnanceThreat(in obs, dodgeRadius);
            _bb.HasDodge = ordThreat.HasThreat;
            _bb.DodgeX = ordThreat.EscapeX;
            _bb.DodgeZ = ordThreat.EscapeZ;
            _bb.OrdnanceUrgency = ordThreat.Urgency;

            // Target selection & thermal evaluation via shared Common primitives
            float focusBonus = _tuning.IsNeutral ? 1.30f : Math.Clamp(1.30f * _tuning.FocusSkill, 0.85f, 2.80f);
            TacticalTargetResult targetRes = BotTacticalQueries.SelectTacticalTarget(in obs, _bb.MaxWeaponRange, focusFireBonus: focusBonus);
            _bb.HasTarget = targetRes.HasTarget;

            _bb.HasSpectator = false;
            BotVisibleSpectator? spec = !targetRes.HasTarget
                ? BotTacticalQueries.SelectThreatSpectator(in obs, _bb.MaxWeaponRange)
                : null;

            float thermalPause = _tuning.ThermalHoldTarget > 0f
                ? Math.Clamp((_config.ThermalPauseRatio + _tuning.ThermalHoldTarget) * 0.5f, 0.65f, 0.98f)
                : _config.ThermalPauseRatio;
            float thermalResume = _tuning.ThermalHoldTarget > 0f
                ? Math.Clamp(thermalPause - 0.16f, 0.35f, 0.90f)
                : _config.ThermalResumeRatio;

            WeaponFirePlan firePlan;
            if (targetRes.HasTarget)
            {
                var foe = targetRes.Target;
                bool finishPush = foe.CoreHpRatio < 0.22f;
                float rawPitch = MatchRules.ComputeLocalPitchDeg(foe.AimPosition - _bb.EyePos, obs.Self.Rotation);
                firePlan = _thermal.Evaluate(in obs, targetRes.Distance, rawPitch, thermalPause, thermalResume, finishPush);
            }
            else if (spec.HasValue)
            {
                float specDist = Vector3.Distance(_bb.SelfPos, spec.Value.Position);
                float rawPitch = MatchRules.ComputeLocalPitchDeg(spec.Value.AimPosition - _bb.EyePos, obs.Self.Rotation);
                firePlan = _thermal.Evaluate(in obs, specDist, rawPitch, thermalPause, thermalResume, killPush: false);
            }
            else
            {
                firePlan = _thermal.Evaluate(in obs, 0f, float.NaN, thermalPause, thermalResume, killPush: false);
            }

            _bb.FireGroupMask = firePlan.FireGroupMask;
            _bb.AllWeaponsHot = firePlan.AllUsableWeaponsHot;
            _bb.ThermalPaused = firePlan.AllUsableWeaponsHot;

            _bb.TurretFireCleared = false;
            if (targetRes.HasTarget)
            {
                var foe = targetRes.Target;
                _bb.Target = foe;
                _bb.TargetDist = targetRes.Distance;
                _bb.TargetHasLos = targetRes.HasLineOfSight;
                _bb.TurretFireCleared = _gunnery.StepTargetAim(
                    in obs,
                    targetTrackerId: foe.SlotId,
                    rawTargetAimPos: foe.AimPosition,
                    rawTargetVel: foe.Velocity,
                    targetDist: targetRes.Distance,
                    allowedGroupMask: _bb.FireGroupMask,
                    steer: _lastSteer,
                    out float tx,
                    out float ty,
                    out float tz,
                    out _bb.HasReadyInArc,
                    out _bb.SelectedWeaponRange,
                    out _);
                _bb.TargetIntercept = new Vector3(tx, ty, tz);
                _bb.DynamicSpreadRad = _gunnery.DynamicSpreadRad;
                _bb.AllyInLineOfFire = BotTacticalQueries.HasAllyInLineOfFire(in obs, _bb.EyePos, foe.AimPosition);

                float flankRange = Math.Clamp(_bb.MaxWeaponRange * _bb.EffectiveRangeRatio, 36f, 260f);
                _bb.FlankCos = targetRes.FlankCos;
                if (string.Equals(_bb.EffectiveStrategyId, BotStrategyId.FlankAmbush, StringComparison.Ordinal))
                {
                    (_bb.FlankX, _bb.FlankZ, _bb.FlankCos) = BotTacticalQueries.ComputeFlankApproachPoint(
                        in obs,
                        foe,
                        flankRange,
                        _bb.StrafeSign);
                    RingRisk.ClampDriftGoal(in obs, ref _bb.FlankX, ref _bb.FlankZ);
                }
                else
                {
                    _bb.FlankX = _bb.SelfPos.X;
                    _bb.FlankZ = _bb.SelfPos.Z;
                }

                // Precompute cadence corner-peek first; skip expensive tactical/urban cover probes when it owns the edge
                bool lowHpCover = _bb.SelfCoreHpRatio <= _config.CoverBreakHpRatio || _bb.CoverBreakTimer > 0f;
                float prefRange;
                float desiredRange;
                float strafeOffset;
                if (string.Equals(_bb.EffectiveStrategyId, BotStrategyId.KiteSniper, StringComparison.Ordinal))
                {
                    prefRange = Math.Clamp(_bb.MaxWeaponRange * _bb.EffectiveRangeRatio, 65f, 325f);
                    desiredRange = _bb.TargetDist < prefRange * 0.78f
                        ? Math.Clamp(_bb.TargetDist + 42f, 65f, 325f)
                        : prefRange;
                    strafeOffset = 0.58f;
                }
                else if (string.Equals(_bb.EffectiveStrategyId, BotStrategyId.FlankAmbush, StringComparison.Ordinal))
                {
                    prefRange = flankRange;
                    desiredRange = flankRange;
                    strafeOffset = _tuning.IsNeutral ? 0.45f : Math.Clamp(0.45f * _tuning.FlankSkill, 0.25f, 0.75f);
                }
                else
                {
                    float aggroShift = _tuning.IsNeutral ? 1.0f : Math.Clamp(1.0f - (_tuning.Aggression - 1.0f) * 0.22f, 0.72f, 1.30f);
                    prefRange = Math.Clamp(_bb.MaxWeaponRange * _bb.EffectiveRangeRatio * aggroShift, 36f, 260f);
                    desiredRange = prefRange;
                    strafeOffset = 0.48f;
                }

                CornerPeekCommand peekCmd = _cornerPeek.Step(
                    in obs,
                    in loadout,
                    in firePlan,
                    hasTarget: true,
                    in foe,
                    _bb.TargetHasLos,
                    prefRange,
                    _config.RingEscapeMarginM,
                    suppressPeekOut: lowHpCover);
                _bb.CornerPeekActive = peekCmd.IsActive;
                _bb.CornerPeekPhase = peekCmd.Phase;
                _bb.CornerPeekGoalX = peekCmd.GoalX;
                _bb.CornerPeekGoalZ = peekCmd.GoalZ;
                _bb.CornerPeekSlowApproach = peekCmd.SlowApproach;
                _bb.CornerPeekAllowReverseStep = peekCmd.AllowReverseStep;
                _bb.CornerPeekSuppressFire = peekCmd.SuppressFire;

                if (!peekCmd.IsActive)
                {
                    (_bb.CombatGoalX, _bb.CombatGoalZ) = BotTacticalQueries.ComputeTacticalCombatGoal(
                        in obs,
                        in foe,
                        desiredRange,
                        strafeOffset,
                        _bb.StrafeSign,
                        _config.RingEscapeMarginM,
                        requireLos: _config.RequireLosForFlankPeek && !_bb.TargetHasLos);

                    if (string.Equals(_bb.EffectiveStrategyId, BotStrategyId.ZoneController, StringComparison.Ordinal))
                    {
                        float blendX = _bb.CombatGoalX * 0.78f + _bb.SafeRingCenterX * 0.22f;
                        float blendZ = _bb.CombatGoalZ * 0.78f + _bb.SafeRingCenterZ * 0.22f;
                        float pad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 1.4f;
                        if (!obs.World.IsPointBlocked(blendX, blendZ, pad))
                        {
                            _bb.CombatGoalX = blendX;
                            _bb.CombatGoalZ = blendZ;
                        }
                    }
                    RingRisk.ClampDriftGoal(in obs, ref _bb.CombatGoalX, ref _bb.CombatGoalZ);
                }

                // Multi-ring Sion urban cover / corner-peek (cached 0.35s; skipped when cadence corner-peek already owns edge)
                bool isCoverState = lowHpCover || _bb.AllWeaponsHot;
                bool needCover = isCoverState && !peekCmd.IsActive;
                bool needPeek = !isCoverState && !_bb.TargetHasLos && !peekCmd.IsActive;
                if (needCover || needPeek)
                {
                    int desiredMode = needCover ? 1 : 2;
                    if (_bb.CoverCacheTimer <= 0f || _bb.CachedCoverTargetId != foe.SlotId || _bb.CachedCoverMode != desiredMode)
                    {
                        _bb.CachedCoverTargetId = foe.SlotId;
                        _bb.CachedCoverMode = desiredMode;
                        _bb.CoverCacheTimer = 0.35f;
                        if (needCover)
                        {
                            _bb.HasCoverPoint = BotTacticalQueries.TryFindUrbanCoverPoint(
                                in obs,
                                foe.AimPosition,
                                out _bb.CoverX,
                                out _bb.CoverZ,
                                _config.RingEscapeMarginM);
                            if (_bb.HasCoverPoint)
                            {
                                RingRisk.ClampDriftGoal(in obs, ref _bb.CoverX, ref _bb.CoverZ);
                            }
                            _bb.HasPeekPoint = false;
                        }
                        else
                        {
                            _bb.HasPeekPoint = BotTacticalQueries.TryFindUrbanPeekPoint(
                                in obs,
                                foe.AimPosition,
                                out _bb.PeekX,
                                out _bb.PeekZ,
                                _config.RingEscapeMarginM);
                            if (_bb.HasPeekPoint)
                            {
                                RingRisk.ClampDriftGoal(in obs, ref _bb.PeekX, ref _bb.PeekZ);
                            }
                            _bb.HasCoverPoint = false;
                        }
                    }
                }
                else
                {
                    _bb.HasCoverPoint = false;
                    _bb.HasPeekPoint = false;
                    _bb.CachedCoverMode = 0;
                }
            }
            else
            {
                bool lowHpCover = _bb.SelfCoreHpRatio <= _config.CoverBreakHpRatio || _bb.CoverBreakTimer > 0f;
                float prefRange = Math.Clamp(_bb.MaxWeaponRange * _bb.EffectiveRangeRatio, 36f, 325f);
                BotVisibleContender dummyTarget = default;
                CornerPeekCommand peekCmd = _cornerPeek.Step(
                    in obs,
                    in loadout,
                    in firePlan,
                    hasTarget: false,
                    in dummyTarget,
                    targetHasLos: false,
                    prefRange,
                    _config.RingEscapeMarginM,
                    suppressPeekOut: lowHpCover);
                _bb.CornerPeekActive = peekCmd.IsActive;
                _bb.CornerPeekPhase = peekCmd.Phase;
                _bb.CornerPeekGoalX = peekCmd.GoalX;
                _bb.CornerPeekGoalZ = peekCmd.GoalZ;
                _bb.CornerPeekSlowApproach = peekCmd.SlowApproach;
                _bb.CornerPeekAllowReverseStep = peekCmd.AllowReverseStep;
                _bb.CornerPeekSuppressFire = peekCmd.SuppressFire;
                _bb.HasCoverPoint = false;
                _bb.HasPeekPoint = false;
                _bb.CachedCoverMode = 0;
            }

            if (spec.HasValue)
            {
                _bb.HasSpectator = true;
                _bb.Spectator = spec.Value;
                _bb.SpectatorDist = Vector3.Distance(_bb.SelfPos, spec.Value.Position);
                bool turretCleared = _gunnery.StepTargetAim(
                    in obs,
                    targetTrackerId: BotGunneryController.SpectatorTrackerIdOffset + spec.Value.SpectatorId,
                    rawTargetAimPos: spec.Value.AimPosition,
                    rawTargetVel: spec.Value.Velocity,
                    targetDist: _bb.SpectatorDist,
                    allowedGroupMask: _bb.FireGroupMask,
                    steer: _lastSteer,
                    out float sx,
                    out float sy,
                    out float sz,
                    out bool inArc,
                    out float selectedRange,
                    out _);
                _bb.SpectatorIntercept = new Vector3(sx, sy, sz);
                _bb.DynamicSpreadRad = _gunnery.DynamicSpreadRad;
                bool allyInLof = BotTacticalQueries.HasAllyInLineOfFire(in obs, _bb.EyePos, spec.Value.AimPosition);
                _bb.SpectatorCanFire = turretCleared &&
                                       _bb.FireGroupMask != 0 &&
                                       inArc &&
                                       !allyInLof &&
                                       _bb.SpectatorDist <= MathF.Min(selectedRange * 1.02f, BotGunneryController.MaxBotEngageRangeM) &&
                                       obs.World.HasLineOfSight(
                                           _bb.EyePos.X, _bb.EyePos.Y, _bb.EyePos.Z,
                                           spec.Value.AimPosition.X, spec.Value.AimPosition.Y, spec.Value.AimPosition.Z);
            }

            // Best safe drop
            BotTacticalQueries.FindBestSafeDrops(
                in obs,
                _bb.SafeLimit,
                maxSearchDist: 280f * (_tuning.LootGreed > 0f ? Math.Clamp(_tuning.LootGreed, 0.75f, 1.35f) : 1.0f),
                chassisUpgradeWeight: 1.15f * (_tuning.ChassisUpgradeBias > 0f ? _tuning.ChassisUpgradeBias : 1.0f),
                _loadoutPref,
                _nav,
                out BotVisibleDrop? bestChassis,
                out float chassisUtil,
                out float chassisDist,
                out BotVisibleDrop? bestModule,
                out float moduleUtil,
                out float moduleDist,
                out BotVisibleDrop? bestRepair,
                out _,
                out float repairDist);

            _bb.HasDrop = false;
            _bb.HasChassisDrop = false;
            float chassisScore = bestChassis.HasValue ? chassisUtil / (chassisDist + 25f) : -1f;
            float moduleScore = bestModule.HasValue ? moduleUtil / (moduleDist + 25f) : -1f;
            if (bestChassis.HasValue && chassisScore >= moduleScore)
            {
                _bb.HasDrop = true;
                _bb.HasChassisDrop = true;
                _bb.Drop = bestChassis.Value;
                _bb.DropDist = chassisDist;
            }
            else if (bestModule.HasValue)
            {
                _bb.HasDrop = true;
                _bb.Drop = bestModule.Value;
                _bb.DropDist = moduleDist;
            }

            _bb.HasRepairDrop = bestRepair.HasValue;
            if (bestRepair.HasValue)
            {
                _bb.RepairDrop = bestRepair.Value;
                _bb.RepairDropDist = repairDist;
            }
            else
            {
                _bb.RepairDropDist = float.PositiveInfinity;
            }

            // Contact lead & squad cohesion
            _bb.HasContact = BotTacticalQueries.FindBestContact(in obs, out _bb.ContactX, out _bb.ContactZ, out _);
            if (_bb.HasContact)
            {
                RingRisk.ClampDriftGoal(in obs, ref _bb.ContactX, ref _bb.ContactZ);
            }
            _bb.HasSquadAnchor = BotTacticalQueries.TryComputeSquadCohesionGoal(
                in obs,
                65f,
                out _bb.SquadAnchorX,
                out _bb.SquadAnchorZ);
            if (_bb.HasSquadAnchor)
            {
                RingRisk.ClampDriftGoal(in obs, ref _bb.SquadAnchorX, ref _bb.SquadAnchorZ);
            }

            // Obstacle-safe patrol sweep
            float maxR = _bb.SafeLimit * _config.PatrolSweepRadiusRatio;
            float sweep = 0.35f + 0.65f * (0.5f + 0.5f * MathF.Sin(_bb.MatchTime * 0.25f + _bb.SlotId * 1.1f));
            float r = maxR * sweep;
            float ang = _bb.SlotId * 1.15f + _bb.MatchTime * 0.28f;
            _bb.PatrolGoalX = _bb.SafeRingCenterX;
            _bb.PatrolGoalZ = _bb.SafeRingCenterZ;
            for (int k = 0; k < 4; k++)
            {
                float candAng = ang + k * 0.52f;
                float px = _bb.SafeRingCenterX + MathF.Cos(candAng) * r;
                float pz = _bb.SafeRingCenterZ + MathF.Sin(candAng) * r;
                if (!obs.World.IsPointBlocked(px, pz, 4f))
                {
                    _bb.PatrolGoalX = px;
                    _bb.PatrolGoalZ = pz;
                    break;
                }
            }
            RingRisk.ClampDriftGoal(in obs, ref _bb.PatrolGoalX, ref _bb.PatrolGoalZ);
        }

        private BtNode BuildTree(BehaviorTreeStrategyConfig cfg)
        {
            var ringEscape = new BtSequence(
                new BtCondition(bb =>
                    bb.EscapeUrgency > 0f &&
                    (bb.EscapeUrgency >= 1.10f ||
                     (!bb.HasChassisDrop &&
                      !(bb.HasRepairDrop && bb.RepairDrop.RepairKind == FieldRepairKind.InstantCoreKit && bb.SelfDurability < 0.72f)))),
                new BtAction(bb =>
                {
                    bb.GoalX = bb.SafeRingCenterX;
                    bb.GoalZ = bb.SafeRingCenterZ;
                    bb.GoalIsRing = true;
                    bb.WantFire = CanSnapFire(bb, cfg);
                    return BtStatus.Success;
                }));

            var ordnanceDodge = new BtSequence(
                new BtCondition(bb => bb.HasDodge),
                new BtAction(bb =>
                {
                    bb.GoalX = bb.SelfPos.X + bb.DodgeX * 18f;
                    bb.GoalZ = bb.SelfPos.Z + bb.DodgeZ * 18f;
                    bb.WantFire = CanSnapFire(bb, cfg);
                    return BtStatus.Success;
                }));

            var grabUrgentRepairDrop = new BtSequence(
                new BtCondition(bb => bb.HasRepairDrop &&
                    ((bb.RepairDrop.RepairKind == FieldRepairKind.InstantCoreKit && bb.RepairDropDist < 85f && bb.SelfDurability < 0.75f) ||
                     (bb.SelfDurability < 0.65f && bb.RepairDropDist < 65f))),
                new BtAction(bb =>
                {
                    bb.GoalX = bb.RepairDrop.X;
                    bb.GoalZ = bb.RepairDrop.Z;
                    bb.ChasedDropId = bb.RepairDrop.DropId;
                    bb.WantFire = CanSnapFire(bb, cfg);
                    return BtStatus.Success;
                }));

            var coverBreak = new BtSequence(
                new BtCondition(bb => bb.HasTarget && bb.PeekCommitTimer <= 0f &&
                    (bb.SelfCoreHpRatio <= cfg.CoverBreakHpRatio || bb.AllWeaponsHot || bb.CoverBreakTimer > 0f)),
                new BtAction(bb =>
                {
                    if (bb.SelfCoreHpRatio <= cfg.CoverBreakHpRatio || bb.AllWeaponsHot)
                    {
                        bb.CoverBreakTimer = MathF.Max(bb.CoverBreakTimer, 0.45f);
                    }
                    if (bb.CornerPeekActive &&
                        bb.CornerPeekPhase is CornerPeekPhase.HoldCover or CornerPeekPhase.RetreatCover)
                    {
                        bb.GoalX = bb.CornerPeekGoalX;
                        bb.GoalZ = bb.CornerPeekGoalZ;
                        bb.SlowApproach = bb.CornerPeekSlowApproach;
                        bb.AllowReverseStep = bb.CornerPeekAllowReverseStep;
                    }
                    else if (bb.HasCoverPoint)
                    {
                        bb.GoalX = bb.CoverX;
                        bb.GoalZ = bb.CoverZ;
                    }
                    else
                    {
                        bb.GoalX = bb.CombatGoalX;
                        bb.GoalZ = bb.CombatGoalZ;
                    }
                    bb.WantFire = !bb.AllWeaponsHot && bb.Target.CoreHpRatio < 0.20f && CanSnapFire(bb, cfg);
                    return BtStatus.Success;
                }));

            var grabRepairDrop = new BtSequence(
                new BtCondition(bb => bb.HasRepairDrop && (!bb.HasTarget || bb.TargetDist > 75f || bb.SelfDurability < 0.72f)),
                new BtAction(bb =>
                {
                    bb.GoalX = bb.RepairDrop.X;
                    bb.GoalZ = bb.RepairDrop.Z;
                    bb.ChasedDropId = bb.RepairDrop.DropId;
                    bb.WantFire = CanSnapFire(bb, cfg);
                    return BtStatus.Success;
                }));

            var grabUpgradeDrop = new BtSequence(
                new BtCondition(bb => bb.HasDrop && (!bb.HasTarget || bb.TargetDist > 85f || bb.Drop.Chassis is not null || bb.Drop.IsContested)),
                new BtAction(bb =>
                {
                    bb.GoalX = bb.Drop.X;
                    bb.GoalZ = bb.Drop.Z;
                    bb.ChasedDropId = bb.Drop.DropId;
                    bb.SlowApproach = true;
                    if (bb.DropDist <= 7.0f)
                    {
                        if (bb.Drop.Chassis is not null)
                        {
                            bb.HoldChassisSwap = true;
                            bb.PreferredSwapDropId = bb.Drop.DropId;
                        }
                        else if (bb.Drop.Module is not null)
                        {
                            bb.InteractPickup = true;
                            bb.PreferredSwapDropId = bb.Drop.DropId;
                        }
                    }
                    bb.WantFire = CanSnapFire(bb, cfg);
                    return BtStatus.Success;
                }));

            var acquireFiringLos = new BtSequence(
                new BtCondition(bb => bb.HasTarget && !bb.TargetHasLos && !bb.CornerPeekActive && bb.HasPeekPoint),
                new BtAction(bb =>
                {
                    bb.GoalX = bb.PeekX;
                    bb.GoalZ = bb.PeekZ;
                    bb.WantFire = false;
                    return BtStatus.Success;
                }));

            var flankSubtree = BuildFlankAmbushSubtree(cfg);
            var kiteSubtree = BuildKiteSniperSubtree(cfg);
            var zoneSubtree = BuildZoneControllerSubtree(cfg);
            var combatSubtree = new BtSelector(
                new BtSequence(
                    new BtCondition(bb => string.Equals(bb.EffectiveStrategyId, BotStrategyId.FlankAmbush, StringComparison.Ordinal)),
                    flankSubtree),
                new BtSequence(
                    new BtCondition(bb => string.Equals(bb.EffectiveStrategyId, BotStrategyId.KiteSniper, StringComparison.Ordinal)),
                    kiteSubtree),
                zoneSubtree);

            var spectatorEngage = new BtSequence(
                new BtCondition(bb => bb.HasSpectator),
                new BtAction(bb =>
                {
                    bb.GoalX = bb.SafeRingCenterX;
                    bb.GoalZ = bb.SafeRingCenterZ;
                    bb.WantFire = bb.SpectatorCanFire;
                    return BtStatus.Success;
                }));

            var cornerPeekPersist = new BtSequence(
                new BtCondition(bb => bb.CornerPeekActive),
                new BtAction(bb =>
                {
                    bb.GoalX = bb.CornerPeekGoalX;
                    bb.GoalZ = bb.CornerPeekGoalZ;
                    bb.SlowApproach = bb.CornerPeekSlowApproach;
                    bb.AllowReverseStep = bb.CornerPeekAllowReverseStep;
                    bb.WantFire = false;
                    return BtStatus.Success;
                }));

            var huntContact = new BtSequence(
                new BtCondition(bb => bb.HasContact),
                new BtAction(bb =>
                {
                    bb.GoalX = bb.ContactX;
                    bb.GoalZ = bb.ContactZ;
                    return BtStatus.Success;
                }));

            var squadRegroup = new BtSequence(
                new BtCondition(bb => bb.HasSquadAnchor),
                new BtAction(bb =>
                {
                    bb.GoalX = bb.SquadAnchorX;
                    bb.GoalZ = bb.SquadAnchorZ;
                    return BtStatus.Success;
                }));

            var patrolSweep = new BtAction(bb =>
            {
                bb.GoalX = bb.PatrolGoalX;
                bb.GoalZ = bb.PatrolGoalZ;
                return BtStatus.Success;
            });

            return new BtSelector(
                ringEscape,
                ordnanceDodge,
                grabUrgentRepairDrop,
                coverBreak,
                grabRepairDrop,
                grabUpgradeDrop,
                acquireFiringLos,
                combatSubtree,
                spectatorEngage,
                cornerPeekPersist,
                huntContact,
                squadRegroup,
                patrolSweep);
        }

        private static BtNode BuildFlankAmbushSubtree(BehaviorTreeStrategyConfig cfg)
        {
            var maneuverToFlank = new BtAction(bb =>
            {
                if (!bb.HasTarget)
                {
                    return BtStatus.Failure;
                }
                if (bb.CornerPeekActive)
                {
                    bb.GoalX = bb.CornerPeekGoalX;
                    bb.GoalZ = bb.CornerPeekGoalZ;
                    bb.SlowApproach = bb.CornerPeekSlowApproach;
                    bb.AllowReverseStep = bb.CornerPeekAllowReverseStep;
                    bb.WantFire = CanSnapFire(bb, cfg);
                    return BtStatus.Success;
                }
                if (bb.FlankCos <= cfg.FlankCosThreshold || bb.PeekCommitTimer > 0f)
                {
                    return BtStatus.Success;
                }
                bb.GoalX = bb.FlankX;
                bb.GoalZ = bb.FlankZ;
                bool fireDuringApproach = !cfg.RequireLosForFlankPeek && CanSnapFire(bb, cfg) && bb.TargetDist < bb.SelectedWeaponRange * 0.65f;
                bb.WantFire = fireDuringApproach;
                return BtStatus.Running;
            });

            var commitPeekFire = new BtAction(bb =>
            {
                if (!bb.HasTarget)
                {
                    return BtStatus.Failure;
                }
                if (bb.PeekCommitTimer <= 0f)
                {
                    bb.PeekCommitTimer = cfg.PeekCommitSec;
                }
                if (bb.CornerPeekActive)
                {
                    bb.GoalX = bb.CornerPeekGoalX;
                    bb.GoalZ = bb.CornerPeekGoalZ;
                    bb.SlowApproach = bb.CornerPeekSlowApproach;
                    bb.AllowReverseStep = bb.CornerPeekAllowReverseStep;
                }
                else
                {
                    bb.GoalX = bb.CombatGoalX;
                    bb.GoalZ = bb.CombatGoalZ;
                }
                bool losOk = !cfg.RequireLosForFlankPeek || bb.TargetHasLos;
                bool peekAllowsFire = !bb.CornerPeekActive || !bb.CornerPeekSuppressFire;
                bb.WantFire = bb.TurretFireCleared &&
                              peekAllowsFire &&
                              bb.FireGroupMask != 0 &&
                              !bb.AllWeaponsHot &&
                              bb.HasReadyInArc &&
                              !bb.AllyInLineOfFire &&
                              losOk &&
                              bb.TargetDist <= MathF.Min(bb.SelectedWeaponRange * 1.04f, BotGunneryController.MaxBotEngageRangeM);
                return bb.PeekCommitTimer > 0.05f ? BtStatus.Running : BtStatus.Success;
            });

            return new BtSequence(
                new BtCondition(bb => bb.HasTarget),
                new BtMemSequence(maneuverToFlank, commitPeekFire));
        }

        private static BtNode BuildKiteSniperSubtree(BehaviorTreeStrategyConfig cfg)
        {
            return new BtSequence(
                new BtCondition(bb => bb.HasTarget),
                new BtAction(bb =>
                {
                    if (bb.CornerPeekActive)
                    {
                        bb.GoalX = bb.CornerPeekGoalX;
                        bb.GoalZ = bb.CornerPeekGoalZ;
                        bb.SlowApproach = bb.CornerPeekSlowApproach;
                        bb.AllowReverseStep = bb.CornerPeekAllowReverseStep;
                    }
                    else
                    {
                        bb.GoalX = bb.CombatGoalX;
                        bb.GoalZ = bb.CombatGoalZ;
                    }
                    bb.WantFire = CanSnapFire(bb, cfg);
                    return BtStatus.Success;
                }));
        }

        private static BtNode BuildZoneControllerSubtree(BehaviorTreeStrategyConfig cfg)
        {
            return new BtSequence(
                new BtCondition(bb => bb.HasTarget),
                new BtAction(bb =>
                {
                    if (bb.CornerPeekActive)
                    {
                        bb.GoalX = bb.CornerPeekGoalX;
                        bb.GoalZ = bb.CornerPeekGoalZ;
                        bb.SlowApproach = bb.CornerPeekSlowApproach;
                        bb.AllowReverseStep = bb.CornerPeekAllowReverseStep;
                    }
                    else
                    {
                        bb.GoalX = bb.CombatGoalX;
                        bb.GoalZ = bb.CombatGoalZ;
                    }
                    bb.WantFire = CanSnapFire(bb, cfg);
                    return BtStatus.Success;
                }));
        }

        private static bool CanSnapFire(BotBlackboard bb, BehaviorTreeStrategyConfig cfg)
        {
            if (!bb.HasTarget || bb.FireGroupMask == 0 || bb.AllyInLineOfFire)
            {
                return false;
            }
            if (bb.CornerPeekActive && bb.CornerPeekSuppressFire)
            {
                return false;
            }
            bool finishPush = bb.Target.CoreHpRatio < 0.22f;
            bool losOk = !cfg.RequireLosForFlankPeek || bb.TargetHasLos;
            return bb.TurretFireCleared &&
                   (!bb.AllWeaponsHot || finishPush) &&
                   bb.HasReadyInArc &&
                   losOk &&
                   bb.TargetDist <= MathF.Min(bb.SelectedWeaponRange * 1.04f, BotGunneryController.MaxBotEngageRangeM);
        }
    }
}
