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
        public float MaxWeaponRange;
        public float RingMargin;
        public float SafeRingCenterX;
        public float SafeRingCenterZ;
        public float SafeLimit;
        public bool ThermalPaused;

        public bool HasDodge;
        public float DodgeX;
        public float DodgeZ;

        public bool HasTarget;
        public BotVisibleContender Target;
        public float TargetDist;
        public bool TargetHasLos;
        public bool HasReadyInArc;
        public Vector3 TargetIntercept;
        public float FlankX;
        public float FlankZ;
        public float FlankCos;

        public bool HasCoverPoint;
        public float CoverX;
        public float CoverZ;

        public bool HasSpectator;
        public BotVisibleSpectator Spectator;
        public float SpectatorDist;
        public Vector3 SpectatorIntercept;
        public bool SpectatorCanFire;

        public bool HasDrop;
        public BotVisibleDrop Drop;
        public float DropDist;

        public bool HasContact;
        public float ContactX;
        public float ContactZ;

        public bool HasSquadAnchor;
        public float SquadAnchorX;
        public float SquadAnchorZ;

        // Mutable persistent BT state
        public float PeekCommitTimer;
        public float CoverBreakTimer;
        public float StrafeSign = 1f;
        public float StrafeTimer;

        // Outputs written by leaf BtAction nodes
        public float GoalX;
        public float GoalZ;
        public bool WantFire;
        public bool SlowApproach;
        public int? ChasedDropId;
        public bool InteractPickup;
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
    /// priority and stealth/kite/zone subtrees from BehaviorTreeStrategyConfig.
    /// </summary>
    public sealed class BehaviorTreeBrain : IBotBrain
    {
        private readonly string _id;
        private readonly BehaviorTreeStrategyConfig _config;
        private readonly LoadoutPreference _loadoutPref;
        private readonly BotNavigationController _nav = new();
        private readonly BotBlackboard _bb = new();
        private readonly BtNode _root;

        public BehaviorTreeBrain(string id, BehaviorTreeStrategyConfig config)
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
                BotStrategyId.KiteSniper => new LoadoutPreference(RangeWeight: 1.65f, DamageWeight: 1.20f, CoolingWeight: 1.15f, ArmorWeight: 0.85f),
                BotStrategyId.FlankAmbush => new LoadoutPreference(RangeWeight: 0.95f, DamageWeight: 1.50f, CoolingWeight: 1.10f, ArmorWeight: 0.95f),
                _ => new LoadoutPreference(RangeWeight: 1.30f, DamageWeight: 1.25f, CoolingWeight: 1.25f, ArmorWeight: 1.15f)
            };

            _root = BuildTree(config);
        }

        public string Id => _id;
        public BehaviorTreeStrategyConfig Config => _config;

        public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind)
        {
            _nav.Reset(slotId);
            _root.Reset();
            _bb.ThermalPaused = false;
            _bb.PeekCommitTimer = 0f;
            _bb.CoverBreakTimer = 0f;
            _bb.StrafeSign = ((slotId ^ matchSeed) & 1) == 0 ? 1f : -1f;
            _bb.StrafeTimer = 2.0f + (slotId % 3) * 0.35f;
        }

        public BotDecision Decide(in BotObservation obs)
        {
            bool poseJump = _nav.BeginTick(in obs);
            if (poseJump)
            {
                _root.Reset();
                _bb.PeekCommitTimer = 0f;
                _bb.CoverBreakTimer = 0f;
            }

            if (obs.Self.InDropPod)
            {
                return BotNavigationController.DecideDropPod(in obs, chassisBias: 0.45f);
            }

            var (equipCargoIndex, equipHardpointId) = BotLoadoutHelpers.SelectCargoEquip(in obs, _loadoutPref);

            PopulateBlackboard(in obs);
            _root.Tick(_bb);

            // Opportunistic instant pickup when right on top of a useful drop
            if (!_bb.InteractPickup && _bb.HasDrop && _bb.DropDist <= 6.8f && _nav.ScavengeCooldown <= 0f)
            {
                _bb.InteractPickup = true;
                _bb.PreferredSwapDropId = _bb.Drop.DropId;
                _nav.SetScavengeCooldown(1.8f);
            }

            _nav.TrackChasedDrop(_bb.ChasedDropId, obs.Match.Dt);

            float aimX = _bb.SelfPos.X + MathF.Sin(_bb.SelfYaw) * 40f;
            float aimY = _bb.EyePos.Y;
            float aimZ = _bb.SelfPos.Z + MathF.Cos(_bb.SelfYaw) * 40f;
            int? diagTargetId = null;

            if (_bb.HasTarget)
            {
                aimX = _bb.TargetIntercept.X;
                aimY = _bb.TargetIntercept.Y;
                aimZ = _bb.TargetIntercept.Z;
                diagTargetId = _bb.Target.SlotId;
            }
            else if (_bb.HasSpectator)
            {
                aimX = _bb.SpectatorIntercept.X;
                aimY = _bb.SpectatorIntercept.Y;
                aimZ = _bb.SpectatorIntercept.Z;
            }
            else
            {
                float ldx = _bb.GoalX - _bb.SelfPos.X;
                float ldz = _bb.GoalZ - _bb.SelfPos.Z;
                float len = MathF.Sqrt(ldx * ldx + ldz * ldz);
                if (len > 2f)
                {
                    aimX = _bb.SelfPos.X + (ldx / len) * 50f;
                    aimZ = _bb.SelfPos.Z + (ldz / len) * 50f;
                }
            }

            var steerOut = _nav.SteerTowardGoal(
                in obs,
                _bb.GoalX,
                _bb.GoalZ,
                _bb.HasTarget,
                aimX,
                aimZ,
                _bb.ChasedDropId,
                _bb.SlowApproach);

            return new BotDecision(
                Throttle: steerOut.Throttle,
                Steer: steerOut.Steer,
                AimWorldX: aimX,
                AimWorldZ: aimZ,
                Fire: _bb.WantFire,
                Brake: false,
                AimWorldY: aimY,
                VerticalThrottle: steerOut.VerticalThrottle,
                InteractPickup: _bb.InteractPickup,
                PreferredSwapDropId: _bb.PreferredSwapDropId,
                EquipCargoIndex: equipCargoIndex,
                EquipHardpointId: equipHardpointId,
                ExtraSpreadRad: 0f,
                DiagnosticTargetContenderId: diagTargetId);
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
            _bb.MaxWeaponRange = BotBallistics.ComputeEffectiveMaxWeaponRange(obs.Mounted);
            _bb.RingMargin = BotTacticalQueries.ComputeRingSafetyMargin(in obs);
            _bb.SafeRingCenterX = obs.Match.SafeRingCenterX;
            _bb.SafeRingCenterZ = obs.Match.SafeRingCenterZ;
            _bb.SafeLimit = MathF.Max(30f, obs.Match.SafeRingRadius - _config.RingEscapeMarginM);

            float thermalHeadroom = BotLoadoutHelpers.ComputeThermalHeadroom(obs.Mounted, obs.Self.MaxThermalRatio);
            float effHeat = MathF.Max(obs.Self.MaxThermalRatio, 1f - thermalHeadroom * 0.90f);
            if (effHeat >= _config.ThermalPauseRatio)
            {
                _bb.ThermalPaused = true;
            }
            else if (effHeat <= _config.ThermalResumeRatio)
            {
                _bb.ThermalPaused = false;
            }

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

            // Reset per-tick outputs
            _bb.GoalX = _bb.SafeRingCenterX;
            _bb.GoalZ = _bb.SafeRingCenterZ;
            _bb.WantFire = false;
            _bb.SlowApproach = false;
            _bb.ChasedDropId = null;
            _bb.InteractPickup = false;
            _bb.PreferredSwapDropId = null;

            _bb.HasDodge = BotTacticalQueries.TryComputeOrdnanceDodge(
                in obs,
                _config.DodgeThreatRadiusM,
                out _bb.DodgeX,
                out _bb.DodgeZ,
                out _);

            // Target selection
            _bb.HasTarget = false;
            _bb.HasCoverPoint = false;
            BotVisibleContender? bestFoe = null;
            float bestScore = float.PositiveInfinity;
            float bestDist = float.PositiveInfinity;
            float considerLimit = MathF.Max(340f, _bb.MaxWeaponRange * 1.30f);

            for (int i = 0; i < obs.VisibleContenders.Length; i++)
            {
                ref readonly var foe = ref obs.VisibleContenders[i];
                float dist = Vector3.Distance(_bb.SelfPos, foe.Position);
                if (dist > considerLimit)
                {
                    continue;
                }
                float score = dist * (0.45f + 0.55f * foe.CoreHpRatio);
                if (score < bestScore)
                {
                    bestScore = score;
                    bestFoe = foe;
                    bestDist = dist;
                }
            }

            if (bestFoe.HasValue)
            {
                var foe = bestFoe.Value;
                _bb.HasTarget = true;
                _bb.Target = foe;
                _bb.TargetDist = bestDist;
                _bb.TargetIntercept = BotBallistics.ComputeDesiredAimPoint(
                    in obs,
                    foe.AimPosition,
                    foe.Velocity,
                    bestDist,
                    out _,
                    out _bb.HasReadyInArc);
                _bb.TargetHasLos = obs.World.HasLineOfSight(
                    _bb.EyePos.X, _bb.EyePos.Y, _bb.EyePos.Z,
                    foe.AimPosition.X, foe.AimPosition.Y, foe.AimPosition.Z);

                float flankRange = Math.Clamp(_bb.MaxWeaponRange * _config.EngageRangeRatio, 40f, 185f);
                (_bb.FlankX, _bb.FlankZ, _bb.FlankCos) = BotTacticalQueries.ComputeFlankApproachPoint(
                    in obs,
                    foe,
                    flankRange,
                    _bb.StrafeSign);

                if (_bb.SelfCoreHpRatio <= _config.CoverBreakHpRatio || _bb.ThermalPaused)
                {
                    _bb.HasCoverPoint = BotTacticalQueries.TryFindCoverOrHullDownPoint(
                        in obs,
                        foe.AimPosition,
                        wantBreakLos: true,
                        sampleRadiusM: 30f,
                        out _bb.CoverX,
                        out _bb.CoverZ);
                }
            }

            // Spectator fallback
            _bb.HasSpectator = false;
            if (!_bb.HasTarget)
            {
                var spec = BotTacticalQueries.SelectThreatSpectator(in obs, _bb.MaxWeaponRange);
                if (spec.HasValue)
                {
                    _bb.HasSpectator = true;
                    _bb.Spectator = spec.Value;
                    _bb.SpectatorDist = Vector3.Distance(_bb.SelfPos, spec.Value.Position);
                    _bb.SpectatorIntercept = BotBallistics.ComputeDesiredAimPoint(
                        in obs,
                        spec.Value.AimPosition,
                        spec.Value.Velocity,
                        _bb.SpectatorDist,
                        out _,
                        out bool inArc);
                    _bb.SpectatorCanFire = !_bb.ThermalPaused &&
                                           inArc &&
                                           _bb.SpectatorDist <= _bb.MaxWeaponRange &&
                                           obs.World.HasLineOfSight(
                                               _bb.EyePos.X, _bb.EyePos.Y, _bb.EyePos.Z,
                                               spec.Value.AimPosition.X, spec.Value.AimPosition.Y, spec.Value.AimPosition.Z);
                }
            }

            // Best upgrade drop
            _bb.HasDrop = false;
            if (_nav.ScavengeCooldown <= 0f)
            {
                float bestDropScore = 0f;
                float safeLimitSq = _bb.SafeLimit * _bb.SafeLimit;
                for (int i = 0; i < obs.VisibleDrops.Length; i++)
                {
                    ref readonly var drop = ref obs.VisibleDrops[i];
                    if (_nav.IsDropIgnored(drop.DropId) || obs.World.IsPointBlocked(drop.X, drop.Z, 1.2f))
                    {
                        continue;
                    }
                    float rdx = drop.X - _bb.SafeRingCenterX;
                    float rdz = drop.Z - _bb.SafeRingCenterZ;
                    if (rdx * rdx + rdz * rdz > safeLimitSq)
                    {
                        continue;
                    }
                    float dist = MathF.Sqrt((drop.X - _bb.SelfPos.X) * (drop.X - _bb.SelfPos.X) + (drop.Z - _bb.SelfPos.Z) * (drop.Z - _bb.SelfPos.Z));
                    if (dist > 280f)
                    {
                        continue;
                    }
                    float util = BotLoadoutHelpers.EvaluateDropUtility(in obs, in drop, 1.15f, _loadoutPref);
                    if (util <= 0.01f)
                    {
                        continue;
                    }
                    float sc = util / (dist + 25f);
                    if (sc > bestDropScore)
                    {
                        bestDropScore = sc;
                        _bb.HasDrop = true;
                        _bb.Drop = drop;
                        _bb.DropDist = dist;
                    }
                }
            }

            // Contact lead
            _bb.HasContact = false;
            if (obs.GunfirePings.Length > 0)
            {
                _bb.HasContact = true;
                _bb.ContactX = obs.GunfirePings[0].X;
                _bb.ContactZ = obs.GunfirePings[0].Z;
            }
            else
            {
                float bestSq = 400f * 400f;
                for (int g = 0; g < obs.RadarGhosts.Length; g++)
                {
                    ref readonly var ghost = ref obs.RadarGhosts[g];
                    if (ghost.IsSpectator || ghost.LastSeenAge > 6.0f)
                    {
                        continue;
                    }
                    float d2 = (ghost.LastSeenX - _bb.SelfPos.X) * (ghost.LastSeenX - _bb.SelfPos.X) +
                               (ghost.LastSeenZ - _bb.SelfPos.Z) * (ghost.LastSeenZ - _bb.SelfPos.Z);
                    if (d2 < bestSq && d2 > 144f)
                    {
                        bestSq = d2;
                        _bb.HasContact = true;
                        _bb.ContactX = ghost.LastSeenX;
                        _bb.ContactZ = ghost.LastSeenZ;
                    }
                }
            }

            _bb.HasSquadAnchor = BotTacticalQueries.TryComputeSquadCohesionGoal(
                in obs,
                65f,
                out _bb.SquadAnchorX,
                out _bb.SquadAnchorZ);
        }

        private BtNode BuildTree(BehaviorTreeStrategyConfig cfg)
        {
            // Shared survival preemption subtrees
            var ringEscape = new BtSequence(
                new BtCondition(bb => bb.RingMargin < cfg.RingEscapeMarginM),
                new BtAction(bb =>
                {
                    bb.GoalX = bb.SafeRingCenterX;
                    bb.GoalZ = bb.SafeRingCenterZ;
                    bb.WantFire = CanSnapFire(bb, cfg);
                    return BtStatus.Success;
                }));

            var ordnanceDodge = new BtSequence(
                new BtCondition(bb => bb.HasDodge),
                new BtAction(bb =>
                {
                    bb.GoalX = bb.SelfPos.X + bb.DodgeX * 36f;
                    bb.GoalZ = bb.SelfPos.Z + bb.DodgeZ * 36f;
                    bb.WantFire = CanSnapFire(bb, cfg);
                    return BtStatus.Success;
                }));

            var coverBreak = new BtSequence(
                new BtCondition(bb => bb.HasTarget && bb.PeekCommitTimer <= 0f &&
                    (bb.SelfCoreHpRatio <= cfg.CoverBreakHpRatio || bb.ThermalPaused || bb.CoverBreakTimer > 0f)),
                new BtAction(bb =>
                {
                    if (bb.SelfCoreHpRatio <= cfg.CoverBreakHpRatio || bb.ThermalPaused)
                    {
                        bb.CoverBreakTimer = MathF.Max(bb.CoverBreakTimer, 0.45f);
                    }
                    if (bb.HasCoverPoint)
                    {
                        bb.GoalX = bb.CoverX;
                        bb.GoalZ = bb.CoverZ;
                    }
                    else
                    {
                        float awayYaw = MathF.Atan2(bb.SelfPos.X - bb.Target.Position.X, bb.SelfPos.Z - bb.Target.Position.Z);
                        bb.GoalX = bb.SelfPos.X + MathF.Sin(awayYaw) * 35f;
                        bb.GoalZ = bb.SelfPos.Z + MathF.Cos(awayYaw) * 35f;
                    }
                    bb.WantFire = !bb.ThermalPaused && bb.Target.CoreHpRatio < 0.20f && CanSnapFire(bb, cfg);
                    return BtStatus.Success;
                }));

            var grabUpgradeDrop = new BtSequence(
                new BtCondition(bb => bb.HasDrop && (!bb.HasTarget || bb.TargetDist > 85f || bb.Drop.Chassis is not null)),
                new BtAction(bb =>
                {
                    bb.GoalX = bb.Drop.X;
                    bb.GoalZ = bb.Drop.Z;
                    bb.ChasedDropId = bb.Drop.DropId;
                    bb.SlowApproach = true;
                    if (bb.DropDist <= 7.0f)
                    {
                        bb.InteractPickup = true;
                        bb.PreferredSwapDropId = bb.Drop.DropId;
                    }
                    bb.WantFire = CanSnapFire(bb, cfg);
                    return BtStatus.Success;
                }));

            var combatSubtree = cfg.StrategyId switch
            {
                BotStrategyId.FlankAmbush => BuildFlankAmbushSubtree(cfg),
                BotStrategyId.KiteSniper => BuildKiteSniperSubtree(cfg),
                _ => BuildZoneControllerSubtree(cfg)
            };

            var spectatorEngage = new BtSequence(
                new BtCondition(bb => bb.HasSpectator),
                new BtAction(bb =>
                {
                    bb.GoalX = bb.SafeRingCenterX;
                    bb.GoalZ = bb.SafeRingCenterZ;
                    bb.WantFire = bb.SpectatorCanFire;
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
                float maxR = bb.SafeLimit * cfg.PatrolSweepRadiusRatio;
                float sweep = 0.35f + 0.65f * (0.5f + 0.5f * MathF.Sin(bb.MatchTime * 0.25f + bb.SlotId * 1.1f));
                float r = maxR * sweep;
                float ang = bb.SlotId * 1.15f + bb.MatchTime * 0.28f;
                bb.GoalX = bb.SafeRingCenterX + MathF.Cos(ang) * r;
                bb.GoalZ = bb.SafeRingCenterZ + MathF.Sin(ang) * r;
                return BtStatus.Success;
            });

            return new BtSelector(
                ringEscape,
                ordnanceDodge,
                coverBreak,
                grabUpgradeDrop,
                combatSubtree,
                spectatorEngage,
                huntContact,
                squadRegroup,
                patrolSweep);
        }

        private static BtNode BuildFlankAmbushSubtree(BehaviorTreeStrategyConfig cfg)
        {
            // MemSequence: first maneuver out of enemy forward cone (FlankCos <= FlankCosThreshold),
            // then commit to a timed PeekCommitSec ambush burst!
            var maneuverToFlank = new BtAction(bb =>
            {
                if (!bb.HasTarget)
                {
                    return BtStatus.Failure;
                }
                if (bb.FlankCos <= cfg.FlankCosThreshold || bb.PeekCommitTimer > 0f)
                {
                    return BtStatus.Success;
                }
                bb.GoalX = bb.FlankX;
                bb.GoalZ = bb.FlankZ;
                bool fireDuringApproach = !cfg.RequireLosForFlankPeek && CanSnapFire(bb, cfg) && bb.TargetDist < bb.MaxWeaponRange * 0.65f;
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
                float desiredRange = Math.Clamp(bb.MaxWeaponRange * cfg.EngageRangeRatio, 40f, 185f);
                OrbitPoint(bb, desiredRange, 0.45f);
                bool losOk = !cfg.RequireLosForFlankPeek || bb.TargetHasLos;
                bb.WantFire = !bb.ThermalPaused &&
                              bb.HasReadyInArc &&
                              losOk &&
                              bb.TargetDist <= bb.MaxWeaponRange * 1.05f;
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
                    float desiredRange = Math.Clamp(bb.MaxWeaponRange * cfg.EngageRangeRatio, 75f, 230f);
                    if (bb.TargetDist < desiredRange * 0.78f)
                    {
                        float awayYaw = MathF.Atan2(bb.SelfPos.X - bb.Target.Position.X, bb.SelfPos.Z - bb.Target.Position.Z);
                        float kiteYaw = awayYaw + 0.35f * bb.StrafeSign;
                        bb.GoalX = bb.SelfPos.X + MathF.Sin(kiteYaw) * 40f;
                        bb.GoalZ = bb.SelfPos.Z + MathF.Cos(kiteYaw) * 40f;
                    }
                    else
                    {
                        OrbitPoint(bb, desiredRange, 0.58f);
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
                    // Anchor between safe ring center and engagement range so we never get pushed out of zone
                    float desiredRange = Math.Clamp(bb.MaxWeaponRange * cfg.EngageRangeRatio, 55f, 195f);
                    OrbitPoint(bb, desiredRange, 0.48f);
                    bb.GoalX = bb.GoalX * 0.78f + bb.SafeRingCenterX * 0.22f;
                    bb.GoalZ = bb.GoalZ * 0.78f + bb.SafeRingCenterZ * 0.22f;
                    bb.WantFire = CanSnapFire(bb, cfg);
                    return BtStatus.Success;
                }));
        }

        private static void OrbitPoint(BotBlackboard bb, float desiredRange, float strafeOffset)
        {
            float toSelfX = bb.SelfPos.X - bb.Target.Position.X;
            float toSelfZ = bb.SelfPos.Z - bb.Target.Position.Z;
            float baseAng = MathF.Atan2(toSelfZ, toSelfX) + strafeOffset * bb.StrafeSign;
            bb.GoalX = bb.Target.Position.X + MathF.Cos(baseAng) * desiredRange;
            bb.GoalZ = bb.Target.Position.Z + MathF.Sin(baseAng) * desiredRange;
        }

        private static bool CanSnapFire(BotBlackboard bb, BehaviorTreeStrategyConfig cfg)
        {
            if (!bb.HasTarget)
            {
                return false;
            }
            bool finishPush = bb.Target.CoreHpRatio < 0.22f;
            bool losOk = !cfg.RequireLosForFlankPeek || bb.TargetHasLos;
            return (!bb.ThermalPaused || finishPush) &&
                   bb.HasReadyInArc &&
                   losOk &&
                   bb.TargetDist <= bb.MaxWeaponRange * 1.05f;
        }
    }
}
