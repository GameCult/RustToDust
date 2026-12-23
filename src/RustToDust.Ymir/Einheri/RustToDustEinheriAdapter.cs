using System;
using System.Collections.Generic;
using System.Numerics;
using GameCult.Einherjar;
using RustToDust.ArenaBots.Common;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Core.Navigation;

namespace RustToDust.Ymir.Einheri
{
    /// <summary>SAS+ integrity state variable for <see cref="BreachableWallVerb"/>.</summary>
    public enum WallIntegrity
    {
        Intact = 0,
        Breached = 1
    }

    /// <summary>SAS+ drop-kind state variable for <see cref="GroundDropVerb"/>.</summary>
    public enum DropKind
    {
        Salvage = 0,
        Repair = 1
    }

    /// <summary>Affordance verbs for Sion breachable wall/building contacts.</summary>
    public enum BreachableWallVerb
    {
        BreachWall
    }

    /// <summary>Affordance verbs for arena ground drops (repair drops advertise both loot and repair).</summary>
    public enum GroundDropVerb
    {
        Loot,
        Repair
    }

    /// <summary>Affordance verbs for the Sion stadium football objective.</summary>
    public enum FootballVerb
    {
        ScoreGoal
    }

    /// <summary>Affordance verbs for the safe-ring hold objective.</summary>
    public enum RingVerb
    {
        HoldRing
    }

    /// <summary>
    /// Canonical RustToDust SAS+ smart-object ontology and cached handles/snapshots
    /// (<c>"loot"</c>, <c>"repair"</c>, <c>"score_goal"</c>, <c>"breach_wall"</c>, <c>"hold_ring"</c>).
    /// </summary>
    public static class RustToDustAffordances
    {
        public const string LootName = "loot";
        public const string RepairName = "repair";
        public const string ScoreGoalName = "score_goal";
        public const string BreachWallName = "breach_wall";
        public const string HoldRingName = "hold_ring";

        public static SmartObjectOntology Ontology { get; }

        public static StateVar<WallIntegrity> WallIntegrityVar { get; }
        public static StateVar<DropKind> DropKindVar { get; }

        public static AffordanceHandle<BreachableWallVerb> BreachWall { get; }
        public static AffordanceHandle<GroundDropVerb> Loot { get; }
        public static AffordanceHandle<GroundDropVerb> Repair { get; }
        public static AffordanceHandle<FootballVerb> ScoreGoal { get; }
        public static AffordanceHandle<RingVerb> HoldRing { get; }

        public static SmartObjectSnapshot IntactWallSnapshot { get; }
        public static SmartObjectSnapshot BreachedWallSnapshot { get; }
        public static SmartObjectSnapshot SalvageDropSnapshot { get; }
        public static SmartObjectSnapshot RepairDropSnapshot { get; }
        public static SmartObjectSnapshot FootballSnapshot { get; }
        public static SmartObjectSnapshot RingSnapshot { get; }

        static RustToDustAffordances()
        {
            var builder = new SmartObjectOntologyBuilder();

            SmartObjectArchetype<BreachableWallVerb> wallArch = builder.DefineArchetype<BreachableWallVerb>();
            WallIntegrityVar = wallArch.AddStateVar<WallIntegrity>();
            wallArch.When(
                WallIntegrityVar.Is(WallIntegrity.Intact),
                implies: SmartObjectWorldEffects.BlocksNavigation | SmartObjectWorldEffects.BlocksLineOfSight);
            BreachWall = wallArch.AddAffordance(
                BreachableWallVerb.BreachWall,
                when: WallIntegrityVar.Is(WallIntegrity.Intact),
                then: WallIntegrityVar.Set(WallIntegrity.Breached),
                requiredCapabilities: EinheriCapabilities.AttackStructure);

            SmartObjectArchetype<GroundDropVerb> dropArch = builder.DefineArchetype<GroundDropVerb>();
            DropKindVar = dropArch.AddStateVar<DropKind>();
            Loot = dropArch.AddAffordance(
                GroundDropVerb.Loot,
                requiredCapabilities: EinheriCapabilities.Loot);
            Repair = dropArch.AddAffordance(
                GroundDropVerb.Repair,
                when: DropKindVar.Is(DropKind.Repair),
                requiredCapabilities: EinheriCapabilities.Repair);

            SmartObjectArchetype<FootballVerb> footballArch = builder.DefineArchetype<FootballVerb>();
            ScoreGoal = footballArch.AddAffordance(
                FootballVerb.ScoreGoal,
                requiredCapabilities: EinheriCapabilities.InteractObjective);

            SmartObjectArchetype<RingVerb> ringArch = builder.DefineArchetype<RingVerb>();
            HoldRing = ringArch.AddAffordance(
                RingVerb.HoldRing,
                requiredCapabilities: EinheriCapabilities.InteractObjective);

            Ontology = builder.Build();

            IntactWallSnapshot = wallArch.Snapshot(WallIntegrityVar.Set(WallIntegrity.Intact));
            BreachedWallSnapshot = wallArch.Snapshot(WallIntegrityVar.Set(WallIntegrity.Breached));
            SalvageDropSnapshot = dropArch.Snapshot(DropKindVar.Set(DropKind.Salvage));
            RepairDropSnapshot = dropArch.Snapshot(DropKindVar.Set(DropKind.Repair));
            FootballSnapshot = footballArch.Snapshot();
            RingSnapshot = ringArch.Snapshot();
        }
    }

    /// <summary>
    /// Host motion and line-of-sight model backed by <see cref="NavField"/>, vehicle kinematics,
    /// <see cref="RingRisk"/>, and <see cref="IBotWorldQuery"/>.
    /// </summary>
    public sealed class RustToDustMotionModel : IEinheriMotionModel
    {
        private readonly ArenaSession _session;
        private readonly int _slotId;
        private readonly NavAStarScratch _astarScratch = new();
        private readonly List<int> _pathScratch = new(64);
        private readonly List<float> _remCostScratch = new(64);

        public RustToDustMotionModel(ArenaSession session, int slotId)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _slotId = slotId;
        }

        public EinheriReachEstimate EstimateReach(Vector3 from, Vector3 to)
        {
            if (!IsFinite(from) || !IsFinite(to))
            {
                return EinheriReachEstimate.Unreachable;
            }

            MatchState state = _session.State;
            ContenderState self = state.Contenders[_slotId];
            ChassisSpec spec = self.Grid.Spec;
            float maxSpeed = MathF.Max(1f, spec.MaxSpeed);
            float halfExtent = state.Terrain.MapHalfExtent;

            if (MathF.Abs(to.X) > halfExtent || MathF.Abs(to.Z) > halfExtent)
            {
                return EinheriReachEstimate.Unreachable;
            }

            float distXZ = MathF.Sqrt((to.X - from.X) * (to.X - from.X) + (to.Z - from.Z) * (to.Z - from.Z));
            float dist3D = Vector3.Distance(from, to);

            float riskCost = 0f;
            float outsideDist = state.Spectators.OutsideDistance(to.X, to.Z);
            if (outsideDist > 0f)
            {
                riskCost = Math.Clamp(0.25f + outsideDist / 60f, 0.25f, 1.5f);
            }

            if (spec.IsVtol)
            {
                float maxAccel = MathF.Max(4f, self.Grid.ComputeDriveThrust() / MathF.Max(1f, spec.MassKg));
                float turnRate = MathF.Max(0.2f, self.Grid.ComputeTurnRate());
                var kin = new KinematicMotionModel(maxSpeed, maxAccel, turnRate, new Vector3(self.VelX, self.VelY, self.VelZ));
                EinheriReachEstimate est = kin.EstimateReach(from, to);
                return est.IsReachable
                    ? EinheriReachEstimate.Reachable(est.EstimatedTimeSec, riskCost, usesDiscontinuousJump: false)
                    : EinheriReachEstimate.Unreachable;
            }

            NavField nav = state.Nav;
            if (nav.Version > 0)
            {
                if (distXZ <= 32f &&
                    nav.IsWorldPassable(from.X, from.Z, spec.Mobility) &&
                    nav.IsWorldPassable(to.X, to.Z, spec.Mobility) &&
                    nav.HasClearLineOfTravel(from.X, from.Z, to.X, to.Z, spec.Mobility))
                {
                    return EinheriReachEstimate.Reachable(distXZ / maxSpeed, riskCost, usesDiscontinuousJump: false);
                }

                if (!nav.FindPath(from.X, from.Z, to.X, to.Z, spec.Mobility, _astarScratch, _pathScratch, _remCostScratch))
                {
                    return EinheriReachEstimate.Unreachable;
                }

                float pathMeters = _remCostScratch.Count > 0 ? MathF.Max(distXZ, _remCostScratch[0]) : distXZ;
                return EinheriReachEstimate.Reachable(pathMeters / maxSpeed, riskCost, usesDiscontinuousJump: false);
            }

            return EinheriReachEstimate.Reachable(dist3D / maxSpeed, riskCost, usesDiscontinuousJump: false);
        }

        public bool HasLineOfSight(Vector3 from, Vector3 to)
        {
            if (!IsFinite(from) || !IsFinite(to))
            {
                return false;
            }
            return _session.GetBotWorldQuery(_slotId).HasLineOfSight(from.X, from.Y, from.Z, to.X, to.Y, to.Z);
        }

        private static bool IsFinite(Vector3 v)
            => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    }

    /// <summary>
    /// Host-side <see cref="IEinheri"/> adapter over an <see cref="ArenaSession"/> contender slot.
    /// Builds truthful sensor-gated <see cref="EinheriObservation"/> snapshots and routes all
    /// <see cref="TacticalIntent"/> commands through RTD's shared controllers into
    /// <see cref="MatchRules.ApplyBotDecision"/> (single applier invariant).
    /// </summary>
    public sealed class RustToDustEinheriAdapter : IEinheri, IDisposable
    {
        public const ulong DropHandleBase = 100_000UL;
        public const ulong PodHandleBase = 200_000UL;
        public const ulong OrdnanceHandleBase = 300_000UL;
        public const ulong StructureHandleBase = 400_000UL;
        public const ulong HoldRingObjectiveHandle = 500_000UL;

        private const float MaxStructureSenseRangeM = 180f;
        private const int MaxStructureContacts = 6;

        private readonly ArenaSession _session;
        private readonly int _slotId;
        private readonly RustToDustMotionModel _motionModel;
        private readonly BotNavigationController _nav = new();
        private readonly BotGunneryController _gunnery = new();
        private BotThermalController _thermal;
        private BotCornerPeekController _cornerPeek;

        private readonly List<EinheriContact> _contacts = new(64);
        private readonly List<ContenderCollisionRecord> _collisions = new(16);
        private readonly LoadoutPreference _loadoutPref = LoadoutPreference.Balanced;

        private EinheriExecutionFeedback _lastFeedback;
        private TacticalIntentKind _lastIntentKind;
        private ulong _lastIntentHandle;
        private float _intentAgeSec;
        private float _lastSteer;
        private float _flankSideSign;
        private float _stuckHoldTimer;
        private float _progressAnchorX;
        private float _progressAnchorZ;
        private bool _progressAnchorValid;
        private float _noProgressTimer;
        private bool _hasExternalControl;
        private bool _disposed;

        public RustToDustEinheriAdapter(ArenaSession session, int slotId, bool takeExternalControl = true)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            if ((uint)slotId >= (uint)session.State.Contenders.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(slotId));
            }
            _slotId = slotId;
            _motionModel = new RustToDustMotionModel(session, slotId);
            _flankSideSign = ((slotId + session.State.Seed) & 1) == 0 ? 1f : -1f;
            _nav.Reset(slotId);
            _gunnery.Reset(session.State.Contenders[slotId].Yaw);
            _thermal.Reset();
            _cornerPeek.Reset();

            if (takeExternalControl)
            {
                SetExternalControl(true);
            }
        }

        public int SlotId => _slotId;
        public bool HasExternalControl => _hasExternalControl;
        public bool HasActiveAimTarget { get; private set; }
        public Vector3 LastAimWorldPos { get; private set; }

        public void SetExternalControl(bool controlled)
        {
            _hasExternalControl = controlled;
            _session.SetExternalEinheriControlled(_slotId, controlled);
        }

        public void ReleaseControl() => SetExternalControl(false);

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            ReleaseControl();
        }

        public EinheriCapabilities Capabilities =>
            _session.State.Contenders[_slotId].Grid.Spec.IsVtol
                ? EinheriCapabilities.Standard3D
                : EinheriCapabilities.StandardGround;

        public IEinheriMotionModel MotionModel => _motionModel;

        public EinheriExecutionFeedback LastFeedback => _lastFeedback;

        public EinheriObservation Observe()
        {
            BotObservation botObs = _session.PrepareAndBuildBotObservation(_slotId);
            MatchState state = _session.State;
            ContenderState selfContender = state.Contenders[_slotId];
            ChassisSpec spec = botObs.Self.Chassis;

            float selfX = botObs.Self.Position.X;
            float selfZ = botObs.Self.Position.Z;
            Vector3 eyePos = new(selfX, MatchRules.GetObserverEyeY(botObs.Self.Position.Y, spec), selfZ);

            var tick = new EinheriTickContext(
                tick: (uint)_session.SimStepTick,
                dt: botObs.Match.Dt > 0f ? botObs.Match.Dt : ArenaSession.FixedDt,
                elapsedTimeSec: botObs.Match.MatchTime,
                actorId: (uint)_slotId,
                teamId: botObs.Self.SquadId,
                matchSeed: state.Seed);

            float healthRatio = botObs.Self.MaxCoreHp > 0f
                ? Math.Clamp(botObs.Self.CoreHp / botObs.Self.MaxCoreHp, 0f, 1f)
                : 0f;
            float armorRatio = Math.Clamp(botObs.Self.TotalArmorRatio, 0f, 1f);
            float heatLoad = Math.Clamp(botObs.Self.MaxThermalRatio, 0f, 1f);
            float maxAccel = MathF.Max(4f, selfContender.Grid.ComputeDriveThrust() / MathF.Max(1f, spec.MassKg));
            float turnRate = BotGunneryController.ComputeTurnRate(spec, botObs.Self.LegIntegrity, botObs.Mounted);
            float maxRange = BotBallistics.ComputeEffectiveMaxWeaponRange(botObs.Mounted);
            float projSpeed = ComputePrimaryProjectileSpeed(botObs.Mounted);
            int opWeapons = BotLoadoutHelpers.CountOperationalWeapons(botObs.Mounted);
            bool canFire = !botObs.Self.InDropPod && selfContender.IsGroundedActive && opWeapons > 0;

            var selfState = new EinheriSelfState(
                position: botObs.Self.Position,
                velocity: botObs.Self.Velocity,
                forward: new Vector3(MathF.Sin(botObs.Self.Yaw), 0f, MathF.Cos(botObs.Self.Yaw)),
                healthRatio: healthRatio,
                shieldOrArmorRatio: armorRatio,
                heatOrResourceLoad: heatLoad,
                maxSpeed: MathF.Max(1f, spec.MaxSpeed),
                maxAccel: maxAccel,
                turnRateRadPerSec: MathF.Max(0.2f, turnRate),
                maxWeaponRange: maxRange,
                preferredRange: Math.Clamp(maxRange * 0.65f, 36f, 300f),
                projectileSpeed: projSpeed,
                is3D: spec.IsVtol,
                canFire: canFire,
                capabilities: Capabilities);

            PopulateContactsAndZone(in botObs, eyePos, out EinheriZonePressure zone);

            ReadOnlySpan<EinheriContact> contactSpan = _contacts.Count == 0
                ? ReadOnlySpan<EinheriContact>.Empty
                : System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_contacts);

            return new EinheriObservation(
                tick,
                selfState,
                contactSpan,
                zone,
                _lastFeedback,
                _motionModel,
                RustToDustAffordances.Ontology);
        }

        public EinheriAffordanceEstimate EstimateAffordance(in TacticalIntent intent)
        {
            EinheriObservation obs = Observe();
            return EinheriAffordance.Estimate(Capabilities, in intent, in obs);
        }

        public EinheriExecutionFeedback Execute(in TacticalIntent intent)
        {
            HasActiveAimTarget = false;
            if (intent.Kind == _lastIntentKind && intent.TargetHandle == _lastIntentHandle)
            {
                _intentAgeSec += ArenaSession.FixedDt;
            }
            else
            {
                _lastIntentKind = intent.Kind;
                _lastIntentHandle = intent.TargetHandle;
                _intentAgeSec = 0f;
                _progressAnchorValid = false;
                _noProgressTimer = 0f;
            }

            BotObservation obs = _session.PrepareAndBuildBotObservation(_slotId);
            bool poseJump = _nav.BeginTick(in obs);
            _gunnery.SyncTick(in obs, poseJump);
            if (poseJump)
            {
                _cornerPeek.Reset();
                _thermal.Reset();
                _stuckHoldTimer = 0f;
                _progressAnchorValid = false;
                _noProgressTimer = 0f;
            }

            if (obs.Self.InDropPod)
            {
                BotDecision podDecision = BotNavigationController.DecideDropPod(in obs, chassisBias: 0.45f, tuning: null);
                MatchRules.ApplyBotDecision(_session.State, _slotId, in podDecision);
                _lastFeedback = EinheriExecutionFeedback.Accepted(intent.Kind, intent.TargetHandle, _intentAgeSec);
                return _lastFeedback;
            }

            if (!obs.Self.Lifecycle.Equals(ContenderLifecycle.Active) || _session.State.Contenders[_slotId].Grid.IsDestroyed)
            {
                var deadDecision = new BotDecision(0f, 0f, obs.Self.AimX, obs.Self.AimZ, Fire: false, Brake: true);
                MatchRules.ApplyBotDecision(_session.State, _slotId, in deadDecision);
                _lastFeedback = EinheriExecutionFeedback.Blocked(
                    intent.Kind,
                    intent.TargetHandle,
                    intent.ReasonCode,
                    _intentAgeSec,
                    EinheriFailureReason.Unknown,
                    isTerminal: true);
                return _lastFeedback;
            }

            if (!HasRequiredCapability(Capabilities, intent.Kind))
            {
                ApplySafeHoldDecision(in obs);
                _lastFeedback = new EinheriExecutionFeedback(
                    intent.Kind,
                    EinheriIntentStatus.Unsupported,
                    intent.TargetHandle,
                    intent.ReasonCode,
                    _intentAgeSec,
                    EinheriFailureReason.UnsupportedCapability,
                    isTerminal: true);
                return _lastFeedback;
            }

            if (intent.Kind == TacticalIntentKind.RawOverride)
            {
                return ExecuteRawOverride(in obs, in intent);
            }

            var (equipCargoIndex, equipHardpointId) = BotLoadoutHelpers.SelectCargoEquip(in obs, _loadoutPref);
            WeaponLoadoutProfile loadout = BotWeaponClassifier.Classify(obs.Mounted, BotStrategyId.ZoneController);
            float maxWeaponRange = BotBallistics.ComputeEffectiveMaxWeaponRange(obs.Mounted);

            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            Vector3 eyePos = new(selfX, MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis), selfZ);
            float ringMargin = BotTacticalQueries.ComputeRingSafetyMargin(in obs);
            float escapeUrgency = RingRisk.ComputeEscapeUrgency(in obs, ringMargin);

            float goalX = selfX;
            float goalZ = selfZ;
            float? goalY = null;
            bool brakeRequested = false;
            bool slowApproach = float.IsFinite(intent.SpeedScale) && intent.SpeedScale < 0.70f;
            bool ringGoal = false;
            bool allowReverseStep = false;
            int? chasedDropId = null;
            bool interactPickup = false;
            bool holdChassisSwap = false;
            int? preferredSwapDropId = null;
            bool emergencyThreat = escapeUrgency >= 1.10f;
            bool completedNow = false;
            bool applyCornerPeekFireGate = false;
            bool cornerPeekSuppressFire = false;

            bool hasAimTarget = false;
            int aimTrackerId = -1;
            Vector3 rawTargetAimPos = default;
            Vector3 rawTargetVel = default;
            float targetDist = 0f;
            bool targetHasLos = false;
            int? diagTargetContenderId = null;
            bool isBearingOnlyTarget = false;

            switch (intent.Kind)
            {
                case TacticalIntentKind.Hold:
                {
                    brakeRequested = true;
                    if (IsFiniteNonZero(intent.TargetPosition))
                    {
                        rawTargetAimPos = intent.TargetPosition;
                        targetDist = Vector3.Distance(obs.Self.Position, rawTargetAimPos);
                        targetHasLos = obs.World.HasLineOfSight(eyePos.X, eyePos.Y, eyePos.Z, rawTargetAimPos.X, rawTargetAimPos.Y, rawTargetAimPos.Z);
                        hasAimTarget = intent.FirePolicy != EinheriFirePolicy.HoldFire;
                        aimTrackerId = 99000;
                    }
                    else if (intent.FirePolicy != EinheriFirePolicy.HoldFire)
                    {
                        TrySelectOpportunisticTarget(in obs, eyePos, maxWeaponRange, out hasAimTarget, out aimTrackerId, out rawTargetAimPos, out rawTargetVel, out targetDist, out targetHasLos, out diagTargetContenderId);
                    }
                    break;
                }

                case TacticalIntentKind.MoveTo:
                {
                    if (!IsFinite(intent.TargetPosition))
                    {
                        ApplySafeHoldDecision(in obs);
                        _lastFeedback = EinheriExecutionFeedback.Blocked(
                            intent.Kind,
                            intent.TargetHandle,
                            intent.ReasonCode,
                            _intentAgeSec,
                            EinheriFailureReason.Unreachable,
                            isTerminal: true);
                        return _lastFeedback;
                    }

                    goalX = intent.TargetPosition.X;
                    goalZ = intent.TargetPosition.Z;
                    goalY = intent.TargetPosition.Y;
                    float distToGoal = HorizontalDist(selfX, selfZ, goalX, goalZ);
                    if (distToGoal <= 2.5f)
                    {
                        completedNow = true;
                    }

                    float distGoalToCenter = HorizontalDist(goalX, goalZ, obs.Match.SafeRingCenterX, obs.Match.SafeRingCenterZ);
                    ringGoal = intent.TargetHandle == HoldRingObjectiveHandle ||
                               (ringMargin < 0f && distGoalToCenter <= 25f);
                    if (ringGoal)
                    {
                        emergencyThreat = true;
                    }

                    if (intent.FirePolicy != EinheriFirePolicy.HoldFire)
                    {
                        TrySelectOpportunisticTarget(in obs, eyePos, maxWeaponRange, out hasAimTarget, out aimTrackerId, out rawTargetAimPos, out rawTargetVel, out targetDist, out targetHasLos, out diagTargetContenderId);
                    }
                    break;
                }

                case TacticalIntentKind.EngageTarget:
                case TacticalIntentKind.OrbitOrFlank:
                {
                    if (!TryResolveCombatTarget(
                            in obs,
                            eyePos,
                            intent.TargetHandle,
                            maxWeaponRange,
                            out BotVisibleContender foe,
                            out bool isContender,
                            out BotVisibleSpectator spec,
                            out bool isSpectator,
                            out BotRadarGhost ghost,
                            out isBearingOnlyTarget))
                    {
                        ApplySafeHoldDecision(in obs);
                        _lastFeedback = EinheriExecutionFeedback.InvalidHandle(intent.Kind, intent.TargetHandle, intent.ReasonCode);
                        return _lastFeedback;
                    }

                    if (isBearingOnlyTarget)
                    {
                        goalX = ghost.LastSeenX;
                        goalZ = ghost.LastSeenZ;
                        RingRisk.ClampDriftGoal(in obs, ref goalX, ref goalZ);
                        break;
                    }

                    float desiredRange = float.IsFinite(intent.DesiredRange) && intent.DesiredRange > 0f
                        ? Math.Clamp(intent.DesiredRange, 20f, 340f)
                        : Math.Clamp(maxWeaponRange * 0.65f, 36f, 300f);

                    if (isContender)
                    {
                        hasAimTarget = true;
                        aimTrackerId = foe.SlotId;
                        diagTargetContenderId = foe.SlotId;
                        rawTargetAimPos = intent.Kind == TacticalIntentKind.EngageTarget && IsFiniteNonZero(intent.TargetPosition)
                            ? intent.TargetPosition
                            : (intent.Kind == TacticalIntentKind.OrbitOrFlank && IsFiniteNonZero(intent.SecondaryPosition)
                                ? intent.SecondaryPosition
                                : foe.AimPosition);
                        rawTargetVel = foe.Velocity;
                        targetDist = Vector3.Distance(obs.Self.Position, foe.Position);
                        targetHasLos = obs.World.HasLineOfSight(eyePos.X, eyePos.Y, eyePos.Z, foe.AimPosition.X, foe.AimPosition.Y, foe.AimPosition.Z);

                        Vector3 explicitMove = intent.Kind == TacticalIntentKind.OrbitOrFlank
                            ? intent.TargetPosition
                            : intent.SecondaryPosition;

                        float rawPitch = MatchRules.ComputeLocalPitchDeg(foe.AimPosition - eyePos, obs.Self.Rotation);
                        WeaponFirePlan preFirePlan = _thermal.Evaluate(in obs, targetDist, rawPitch, 0.85f, 0.68f, foe.CoreHpRatio < 0.24f);

                        if (IsFiniteNonZero(explicitMove))
                        {
                            goalX = explicitMove.X;
                            goalZ = explicitMove.Z;
                            goalY = explicitMove.Y;
                            RingRisk.ClampDriftGoal(in obs, ref goalX, ref goalZ);
                        }
                        else if (intent.Kind == TacticalIntentKind.OrbitOrFlank)
                        {
                            (goalX, goalZ, _) = BotTacticalQueries.ComputeFlankApproachPoint(in obs, foe, desiredRange, _flankSideSign);
                            goalY = foe.Position.Y;
                            RingRisk.ClampDriftGoal(in obs, ref goalX, ref goalZ);
                        }
                        else
                        {
                            CornerPeekCommand peekCmd = _cornerPeek.Step(
                                in obs,
                                in loadout,
                                in preFirePlan,
                                hasTarget: true,
                                in foe,
                                targetHasLos,
                                desiredRange,
                                ringMarginBuffer: 18f,
                                suppressPeekOut: false);
                            if (peekCmd.IsActive)
                            {
                                goalX = peekCmd.GoalX;
                                goalZ = peekCmd.GoalZ;
                                slowApproach = peekCmd.SlowApproach;
                                allowReverseStep = peekCmd.AllowReverseStep;
                                applyCornerPeekFireGate = true;
                                cornerPeekSuppressFire = peekCmd.SuppressFire;
                            }
                            else
                            {
                                (goalX, goalZ) = BotTacticalQueries.ComputeTacticalCombatGoal(
                                    in obs,
                                    in foe,
                                    desiredRange,
                                    strafeRadians: 0.45f,
                                    _flankSideSign,
                                    ringMarginBuffer: 18f);
                                RingRisk.ClampDriftGoal(in obs, ref goalX, ref goalZ);
                            }
                        }
                    }
                    else if (isSpectator)
                    {
                        hasAimTarget = true;
                        aimTrackerId = BotGunneryController.SpectatorTrackerIdOffset + spec.SpectatorId;
                        rawTargetAimPos = spec.AimPosition;
                        rawTargetVel = spec.Velocity;
                        targetDist = Vector3.Distance(obs.Self.Position, spec.Position);
                        targetHasLos = obs.World.HasLineOfSight(eyePos.X, eyePos.Y, eyePos.Z, spec.AimPosition.X, spec.AimPosition.Y, spec.AimPosition.Z);

                        Vector3 explicitMove = intent.Kind == TacticalIntentKind.OrbitOrFlank
                            ? intent.TargetPosition
                            : intent.SecondaryPosition;
                        if (IsFiniteNonZero(explicitMove))
                        {
                            goalX = explicitMove.X;
                            goalZ = explicitMove.Z;
                        }
                        else
                        {
                            goalX = obs.Match.SafeRingCenterX;
                            goalZ = obs.Match.SafeRingCenterZ;
                        }
                        RingRisk.ClampDriftGoal(in obs, ref goalX, ref goalZ);
                    }
                    break;
                }

                case TacticalIntentKind.AttackStructure:
                {
                    if (!TryResolveStructureTarget(intent.TargetHandle, intent.TargetPosition, obs.Self.Position, out Vector3 structPos, out Vector3 structAim))
                    {
                        ApplySafeHoldDecision(in obs);
                        _lastFeedback = EinheriExecutionFeedback.InvalidHandle(intent.Kind, intent.TargetHandle, intent.ReasonCode);
                        return _lastFeedback;
                    }

                    hasAimTarget = true;
                    aimTrackerId = 98000 + (int)(intent.TargetHandle % 10000UL);
                    rawTargetAimPos = structAim;
                    rawTargetVel = Vector3.Zero;
                    targetDist = Vector3.Distance(obs.Self.Position, structAim);
                    targetHasLos = obs.World.HasLineOfSight(eyePos.X, eyePos.Y, eyePos.Z, structAim.X, structAim.Y, structAim.Z);

                    if (IsFiniteNonZero(intent.SecondaryPosition))
                    {
                        goalX = intent.SecondaryPosition.X;
                        goalZ = intent.SecondaryPosition.Z;
                    }
                    else
                    {
                        float defaultStandoff = MathF.Min(maxWeaponRange * 0.65f, 65f);
                        float standoff = float.IsFinite(intent.DesiredRange) && intent.DesiredRange > 0f
                            ? Math.Clamp(intent.DesiredRange, 4f, MaxStructureSenseRangeM)
                            : defaultStandoff;
                        float dx = selfX - structPos.X;
                        float dz = selfZ - structPos.Z;
                        float len = MathF.Sqrt(dx * dx + dz * dz);
                        float ux = len > 1e-3f ? dx / len : 0f;
                        float uz = len > 1e-3f ? dz / len : 1f;
                        goalX = structPos.X + ux * standoff;
                        goalZ = structPos.Z + uz * standoff;
                    }
                    RingRisk.ClampDriftGoal(in obs, ref goalX, ref goalZ);
                    break;
                }

                case TacticalIntentKind.LootNearest:
                {
                    if (TryResolveMatchingDrop(in obs, intent.TargetHandle, intent.LootFilter, _loadoutPref, out BotVisibleDrop drop, out float dropDist))
                    {
                        goalX = drop.X;
                        goalZ = drop.Z;
                        goalY = drop.Y;
                        chasedDropId = drop.DropId;
                        slowApproach = true;
                        if (dropDist <= 7.0f)
                        {
                            if (drop.Chassis is not null)
                            {
                                bool explicitTargetIsThisDrop = intent.TargetHandle == DropHandleBase + (uint)drop.DropId;
                                bool explicitChassisFilter =
                                    intent.LootFilter != EinheriLootFilter.Any &&
                                    intent.LootFilter != EinheriLootFilter.None &&
                                    (intent.LootFilter & EinheriLootFilter.ChassisOrHull) != 0;
                                bool untargetedAnyChassis =
                                    intent.TargetHandle == 0 &&
                                    (intent.LootFilter == EinheriLootFilter.Any || intent.LootFilter == EinheriLootFilter.None);
                                if ((explicitTargetIsThisDrop || explicitChassisFilter || untargetedAnyChassis) &&
                                    IsValidChassisUpgrade(in obs, in drop, _loadoutPref))
                                {
                                    holdChassisSwap = true;
                                    preferredSwapDropId = drop.DropId;
                                }
                            }
                            else if (drop.Module is not null)
                            {
                                interactPickup = true;
                                preferredSwapDropId = drop.DropId;
                                _nav.SetScavengeCooldown(1.6f);
                            }
                            else if (drop.RepairKind != FieldRepairKind.None)
                            {
                                completedNow = dropDist <= 3.5f;
                            }
                        }
                    }
                    else if ((intent.LootFilter == EinheriLootFilter.Any || intent.LootFilter == EinheriLootFilter.None) &&
                             IsFiniteNonZero(intent.TargetPosition))
                    {
                        goalX = intent.TargetPosition.X;
                        goalZ = intent.TargetPosition.Z;
                        goalY = intent.TargetPosition.Y;
                    }
                    else
                    {
                        ApplySafeHoldDecision(in obs);
                        _lastFeedback = EinheriExecutionFeedback.Blocked(
                            intent.Kind,
                            intent.TargetHandle,
                            intent.ReasonCode,
                            _intentAgeSec,
                            EinheriFailureReason.InvalidTarget,
                            isTerminal: true);
                        return _lastFeedback;
                    }

                    if (intent.FirePolicy != EinheriFirePolicy.HoldFire)
                    {
                        TrySelectOpportunisticTarget(in obs, eyePos, maxWeaponRange, out hasAimTarget, out aimTrackerId, out rawTargetAimPos, out rawTargetVel, out targetDist, out targetHasLos, out diagTargetContenderId);
                    }
                    break;
                }

                case TacticalIntentKind.RetreatAndRepair:
                {
                    if (TryResolveMatchingDrop(in obs, intent.TargetHandle, EinheriLootFilter.Repair, _loadoutPref, out BotVisibleDrop repairDrop, out float repairDist))
                    {
                        goalX = repairDrop.X;
                        goalZ = repairDrop.Z;
                        goalY = repairDrop.Y;
                        chasedDropId = repairDrop.DropId;
                        slowApproach = repairDist <= 10f;
                        if (repairDist <= 3.5f)
                        {
                            completedNow = true;
                        }
                    }
                    else if (IsFiniteNonZero(intent.TargetPosition))
                    {
                        goalX = intent.TargetPosition.X;
                        goalZ = intent.TargetPosition.Z;
                        goalY = intent.TargetPosition.Y;
                        RingRisk.ClampDriftGoal(in obs, ref goalX, ref goalZ);
                    }
                    else
                    {
                        goalX = obs.Match.SafeRingCenterX;
                        goalZ = obs.Match.SafeRingCenterZ;
                        ringGoal = ringMargin < 0f;
                    }

                    if (intent.FirePolicy != EinheriFirePolicy.HoldFire)
                    {
                        TrySelectOpportunisticTarget(in obs, eyePos, maxWeaponRange, out hasAimTarget, out aimTrackerId, out rawTargetAimPos, out rawTargetVel, out targetDist, out targetHasLos, out diagTargetContenderId);
                    }
                    break;
                }

                case TacticalIntentKind.InteractObjective:
                {
                    AffordanceHandle aff = intent.Affordance;
                    bool hasAff = aff.IsValid;
                    bool isRingObj = hasAff
                        ? aff == (AffordanceHandle)RustToDustAffordances.HoldRing &&
                          (intent.TargetHandle == 0 || intent.TargetHandle == HoldRingObjectiveHandle)
                        : intent.TargetHandle == HoldRingObjectiveHandle;
                    bool isFootballObj = hasAff
                        ? aff == (AffordanceHandle)RustToDustAffordances.ScoreGoal &&
                          (intent.TargetHandle == 0 || intent.TargetHandle == ArenaSession.StadiumFootballStableId)
                        : intent.TargetHandle == ArenaSession.StadiumFootballStableId;
                    bool isBreachWallObj = hasAff
                        ? aff == (AffordanceHandle)RustToDustAffordances.BreachWall
                        : (intent.TargetHandle >= StructureHandleBase && intent.TargetHandle < HoldRingObjectiveHandle);
                    bool isDropAff = !hasAff ||
                                     aff == (AffordanceHandle)RustToDustAffordances.Loot ||
                                     aff == (AffordanceHandle)RustToDustAffordances.Repair;

                    if (isFootballObj)
                    {
                        if (!_session.State.StadiumFootball.Enabled)
                        {
                            ApplySafeHoldDecision(in obs);
                            _lastFeedback = EinheriExecutionFeedback.InvalidHandle(intent.Kind, intent.TargetHandle, intent.ReasonCode);
                            return _lastFeedback;
                        }

                        Vector3 ballPos = _session.State.StadiumFootball.Position;
                        Vector3 goalPosPos = SionStadiumFootball.GetGoalMouthCenter(+1);
                        Vector3 goalPosNeg = SionStadiumFootball.GetGoalMouthCenter(-1);
                        Vector3 chosenGoal = Vector3.DistanceSquared(ballPos, goalPosPos) <= Vector3.DistanceSquared(ballPos, goalPosNeg)
                            ? goalPosPos
                            : goalPosNeg;

                        Vector3 ballToGoal = chosenGoal - ballPos;
                        ballToGoal.Y = 0f;
                        float len = ballToGoal.Length();
                        Vector3 dirToGoal = len > 1e-3f ? ballToGoal / len : SionStadiumFootball.UDir;

                        float selfToBall = HorizontalDist(selfX, selfZ, ballPos.X, ballPos.Z);
                        if (selfToBall <= 5.0f)
                        {
                            // Push through the ball toward the goalmouth
                            goalX = ballPos.X + dirToGoal.X * 6.0f;
                            goalZ = ballPos.Z + dirToGoal.Z * 6.0f;
                        }
                        else
                        {
                            // Approach behind the ball along the goal line
                            goalX = ballPos.X - dirToGoal.X * 3.5f;
                            goalZ = ballPos.Z - dirToGoal.Z * 3.5f;
                        }

                        if (_session.State.StadiumFootball.GoalScoredThisMatch)
                        {
                            completedNow = true;
                        }
                    }
                    else if (isRingObj)
                    {
                        goalX = obs.Match.SafeRingCenterX;
                        goalZ = obs.Match.SafeRingCenterZ;
                        ringGoal = ringMargin < 0f;
                        float distCenter = HorizontalDist(selfX, selfZ, goalX, goalZ);
                        if (distCenter <= 10f && ringMargin > 5f)
                        {
                            brakeRequested = true;
                            completedNow = true;
                        }
                    }
                    else if (isBreachWallObj)
                    {
                        if (!TryResolveStructureTarget(intent.TargetHandle, intent.TargetPosition, obs.Self.Position, out Vector3 structPos, out Vector3 structAim))
                        {
                            ApplySafeHoldDecision(in obs);
                            _lastFeedback = EinheriExecutionFeedback.InvalidHandle(intent.Kind, intent.TargetHandle, intent.ReasonCode);
                            return _lastFeedback;
                        }

                        hasAimTarget = true;
                        aimTrackerId = 98000 + (int)(intent.TargetHandle % 10000UL);
                        rawTargetAimPos = structAim;
                        rawTargetVel = Vector3.Zero;
                        targetDist = Vector3.Distance(obs.Self.Position, structAim);
                        targetHasLos = obs.World.HasLineOfSight(eyePos.X, eyePos.Y, eyePos.Z, structAim.X, structAim.Y, structAim.Z);

                        if (IsFiniteNonZero(intent.SecondaryPosition))
                        {
                            goalX = intent.SecondaryPosition.X;
                            goalZ = intent.SecondaryPosition.Z;
                        }
                        else
                        {
                            float defaultStandoff = MathF.Min(maxWeaponRange * 0.65f, 65f);
                            float standoff = float.IsFinite(intent.DesiredRange) && intent.DesiredRange > 0f
                                ? Math.Clamp(intent.DesiredRange, 4f, MaxStructureSenseRangeM)
                                : defaultStandoff;
                            float dx = selfX - structPos.X;
                            float dz = selfZ - structPos.Z;
                            float len = MathF.Sqrt(dx * dx + dz * dz);
                            float ux = len > 1e-3f ? dx / len : 0f;
                            float uz = len > 1e-3f ? dz / len : 1f;
                            goalX = structPos.X + ux * standoff;
                            goalZ = structPos.Z + uz * standoff;
                        }
                        RingRisk.ClampDriftGoal(in obs, ref goalX, ref goalZ);
                    }
                    else if (isDropAff &&
                             intent.TargetHandle >= DropHandleBase &&
                             intent.TargetHandle < PodHandleBase &&
                             TryResolveMatchingDrop(in obs, intent.TargetHandle, EinheriLootFilter.Any, _loadoutPref, out BotVisibleDrop objDrop, out float objDist) &&
                             (aff != (AffordanceHandle)RustToDustAffordances.Repair || objDrop.RepairKind != FieldRepairKind.None))
                    {
                        goalX = objDrop.X;
                        goalZ = objDrop.Z;
                        goalY = objDrop.Y;
                        chasedDropId = objDrop.DropId;
                        slowApproach = true;
                        if (objDist <= 7.0f)
                        {
                            interactPickup = objDrop.Module is not null;
                            holdChassisSwap = objDrop.Chassis is not null && IsValidChassisUpgrade(in obs, in objDrop, _loadoutPref);
                            preferredSwapDropId = objDrop.DropId;
                            completedNow = objDrop.RepairKind == FieldRepairKind.None || objDist <= 3.5f;
                        }
                    }
                    else if (!hasAff && IsFiniteNonZero(intent.TargetPosition))
                    {
                        goalX = intent.TargetPosition.X;
                        goalZ = intent.TargetPosition.Z;
                        if (HorizontalDist(selfX, selfZ, goalX, goalZ) <= 3.5f)
                        {
                            completedNow = true;
                        }
                    }
                    else
                    {
                        ApplySafeHoldDecision(in obs);
                        _lastFeedback = EinheriExecutionFeedback.InvalidHandle(intent.Kind, intent.TargetHandle, intent.ReasonCode);
                        return _lastFeedback;
                    }

                    if (!hasAimTarget && intent.FirePolicy != EinheriFirePolicy.HoldFire)
                    {
                        TrySelectOpportunisticTarget(in obs, eyePos, maxWeaponRange, out hasAimTarget, out aimTrackerId, out rawTargetAimPos, out rawTargetVel, out targetDist, out targetHasLos, out diagTargetContenderId);
                    }
                    break;
                }
            }

            _nav.TrackChasedDrop(chasedDropId, obs.Match.Dt);

            float lookAimX = selfX + MathF.Sin(obs.Self.Yaw) * 40f;
            float lookAimZ = selfZ + MathF.Cos(obs.Self.Yaw) * 40f;
            if (hasAimTarget)
            {
                lookAimX = rawTargetAimPos.X;
                lookAimZ = rawTargetAimPos.Z;
            }
            else if (intent.Kind != TacticalIntentKind.Hold)
            {
                float ldx = goalX - selfX;
                float ldz = goalZ - selfZ;
                float llen = MathF.Sqrt(ldx * ldx + ldz * ldz);
                if (llen > 1.5f)
                {
                    lookAimX = selfX + (ldx / llen) * 48f;
                    lookAimZ = selfZ + (ldz / llen) * 48f;
                }
            }

            SteeringOutput steerOut;
            if (brakeRequested)
            {
                float vtolVert = BotNavigationController.ComputeVtolVerticalThrottle(in obs, hasAimTarget, goalY: goalY);
                steerOut = new SteeringOutput(0f, 0f, vtolVert, InUnstuckRecovery: false);
            }
            else
            {
                steerOut = _nav.SteerTowardGoal(
                    in obs,
                    goalX,
                    goalZ,
                    hasAimTarget,
                    lookAimX,
                    lookAimZ,
                    chasedDropId,
                    slowApproach,
                    ringGoal: ringGoal,
                    allowReverseStep: allowReverseStep,
                    goalY: goalY);
            }

            float speedScale = float.IsFinite(intent.SpeedScale) ? Math.Clamp(intent.SpeedScale, 0f, 1f) : 1f;
            if (intent.Kind == TacticalIntentKind.MoveTo || intent.Kind == TacticalIntentKind.OrbitOrFlank)
            {
                steerOut = steerOut with { Throttle = steerOut.Throttle * speedScale };
            }
            _lastSteer = steerOut.Steer;

            float aimX;
            float aimY;
            float aimZ;
            bool wantFire = false;
            byte fireMask = 0;

            if (hasAimTarget)
            {
                bool killPush = targetDist < 65f;
                float rawPitch = MatchRules.ComputeLocalPitchDeg(rawTargetAimPos - eyePos, obs.Self.Rotation);
                WeaponFirePlan firePlan = _thermal.Evaluate(in obs, targetDist, rawPitch, holdRatio: 0.85f, resumeRatio: 0.68f, killPush);

                bool turretCleared = _gunnery.StepTargetAim(
                    in obs,
                    targetTrackerId: aimTrackerId,
                    rawTargetAimPos: rawTargetAimPos,
                    rawTargetVel: rawTargetVel,
                    targetDist: targetDist,
                    allowedGroupMask: firePlan.FireGroupMask,
                    steer: steerOut.Steer,
                    out aimX,
                    out aimY,
                    out aimZ,
                    out bool hasReadyInArc,
                    out float selectedRange,
                    out _);

                HasActiveAimTarget = true;
                LastAimWorldPos = new Vector3(aimX, aimY, aimZ);

                bool allyInLof = BotTacticalQueries.HasAllyInLineOfFire(in obs, eyePos, rawTargetAimPos);
                bool inRange = targetDist <= MathF.Min(selectedRange * 1.04f, BotGunneryController.MaxBotEngageRangeM);
                bool peekAllows = !applyCornerPeekFireGate || !cornerPeekSuppressFire;

                bool policyAllows = intent.FirePolicy switch
                {
                    EinheriFirePolicy.HoldFire => false,
                    EinheriFirePolicy.FireAtWill => hasReadyInArc && !allyInLof && targetHasLos && inRange && !firePlan.AllUsableWeaponsHot,
                    EinheriFirePolicy.Burst => turretCleared && peekAllows && firePlan.AnyWeaponToFire && !firePlan.AllUsableWeaponsHot && hasReadyInArc && !allyInLof && targetHasLos && inRange,
                    _ => turretCleared && peekAllows && firePlan.AnyWeaponToFire && hasReadyInArc && !allyInLof && targetHasLos && inRange
                };

                wantFire = policyAllows;
                fireMask = wantFire ? (firePlan.FireGroupMask != 0 ? firePlan.FireGroupMask : WeaponGroupRules.AllGroupsMask) : (byte)0;
            }
            else
            {
                HasActiveAimTarget = false;
                _thermal.Evaluate(in obs, 0f, float.NaN, 0.85f, 0.68f, killPush: false);
                _gunnery.StepIdle(in obs, lookAimX, lookAimZ, steerOut.Steer, out aimX, out aimY, out aimZ);
            }

            bool takingRecentHits = _session.State.Contenders[_slotId].IncomingDamage.TryGetLatestTimestamp(out float lastHitTime) &&
                                    (obs.Match.MatchTime - lastHitTime) <= 2.5f;
            if (ringMargin < 0f || escapeUrgency > 0.5f || ringGoal)
            {
                emergencyThreat = true;
            }
            bool activeCombatIntent = intent.Kind == TacticalIntentKind.EngageTarget ||
                                      intent.Kind == TacticalIntentKind.OrbitOrFlank ||
                                      intent.Kind == TacticalIntentKind.AttackStructure;
            bool suppressStationaryNano = emergencyThreat || activeCombatIntent;
            var (holdForRepair, useRepairPatch, useNanokit) = BotLoadoutHelpers.EvaluateStoredRepairIntent(
                in obs,
                emergencyThreat: suppressStationaryNano,
                takingRecentHits: takingRecentHits || activeCombatIntent);

            float throttleOut = holdForRepair ? 0f : steerOut.Throttle;
            float steerCmdOut = holdForRepair ? 0f : steerOut.Steer;
            bool brakeOut = brakeRequested || holdForRepair || (holdChassisSwap && chasedDropId.HasValue);

            var decision = new BotDecision(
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
                DiagnosticTargetContenderId: diagTargetContenderId,
                FireGroupMask: fireMask,
                HoldChassisSwap: holdChassisSwap,
                UseRepairPatch: useRepairPatch,
                UseNanokit: useNanokit);

            MatchRules.ApplyBotDecision(_session.State, _slotId, in decision);

            _lastFeedback = BuildFeedback(in obs, in intent, in decision, eyePos, goalX, goalZ, isBearingOnlyTarget, completedNow);
            return _lastFeedback;
        }

        private EinheriExecutionFeedback ExecuteRawOverride(in BotObservation obs, in TacticalIntent intent)
        {
            static float SanitizeAxis(float v) => float.IsFinite(v) ? Math.Clamp(v, -1f, 1f) : 0f;

            EinheriRawInput raw = intent.RawInput;
            float throttle = SanitizeAxis(raw.MoveAxis.Z);
            float steer = SanitizeAxis(raw.MoveAxis.X);
            float vert = SanitizeAxis(raw.MoveAxis.Y);
            _lastSteer = steer;

            Vector3 fwd = new(MathF.Sin(obs.Self.Yaw), 0f, MathF.Cos(obs.Self.Yaw));
            Vector3 aimDir = raw.HasAimDirection && IsFiniteNonZero(raw.AimDirection)
                ? Vector3.Normalize(raw.AimDirection)
                : fwd;

            float eyeY = MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis);
            Vector3 eyePos = new(obs.Self.Position.X, eyeY, obs.Self.Position.Z);
            Vector3 aimPoint = eyePos + aimDir * 50f;

            bool firePrimary = raw.PrimaryFire > 0.5f;
            bool fireSecondary = raw.SecondaryFire > 0.5f;
            bool fire = firePrimary || fireSecondary;
            byte fireMask = 0;
            if (firePrimary && fireSecondary)
            {
                fireMask = WeaponGroupRules.AllGroupsMask;
            }
            else if (firePrimary)
            {
                fireMask = 0x01;
            }
            else if (fireSecondary)
            {
                fireMask = 0x02;
            }

            bool brake = raw.MoveAxis.LengthSquared() < 1e-4f && (raw.ActionMask & 1u) != 0;
            bool interact = (raw.ActionMask & 2u) != 0;
            bool holdSwap = (raw.ActionMask & 4u) != 0;
            bool usePatch = (raw.ActionMask & 8u) != 0;
            bool useNano = (raw.ActionMask & 16u) != 0;

            var decision = new BotDecision(
                Throttle: throttle,
                Steer: steer,
                AimWorldX: aimPoint.X,
                AimWorldZ: aimPoint.Z,
                Fire: fire,
                Brake: brake,
                AimWorldY: aimPoint.Y,
                VerticalThrottle: vert,
                InteractPickup: interact,
                FireGroupMask: fireMask,
                HoldChassisSwap: holdSwap,
                UseRepairPatch: usePatch,
                UseNanokit: useNano);

            MatchRules.ApplyBotDecision(_session.State, _slotId, in decision);
            _lastFeedback = EinheriExecutionFeedback.Accepted(intent.Kind, intent.TargetHandle, _intentAgeSec);
            return _lastFeedback;
        }

        private EinheriExecutionFeedback BuildFeedback(
            in BotObservation obs,
            in TacticalIntent intent,
            in BotDecision decision,
            Vector3 eyePos,
            float goalX,
            float goalZ,
            bool isBearingOnly,
            bool completedNow)
        {
            if (completedNow)
            {
                _stuckHoldTimer = 0f;
                _progressAnchorValid = false;
                _noProgressTimer = 0f;
                return EinheriExecutionFeedback.Completed(intent.Kind, intent.TargetHandle, _intentAgeSec);
            }

            if (isBearingOnly)
            {
                _progressAnchorValid = false;
                _noProgressTimer = 0f;
                return new EinheriExecutionFeedback(
                    intent.Kind,
                    EinheriIntentStatus.InProgress,
                    intent.TargetHandle,
                    intent.ReasonCode,
                    _intentAgeSec,
                    EinheriFailureReason.NoLineOfSight);
            }

            _collisions.Clear();
            _session.CollectContenderCollisionHits(_slotId, _collisions);

            Vector3 selfPos = obs.Self.Position;
            Vector3 fwd = new(MathF.Sin(obs.Self.Yaw), 0f, MathF.Cos(obs.Self.Yaw));
            float goalDx = goalX - selfPos.X;
            float goalDz = goalZ - selfPos.Z;
            float goalDistSq = goalDx * goalDx + goalDz * goalDz;
            bool holdingAtCombatStandoff =
                intent.Kind is TacticalIntentKind.EngageTarget or TacticalIntentKind.AttackStructure &&
                goalDistSq <= 16f;
            bool tryingToMove = !holdingAtCombatStandoff &&
                (MathF.Abs(decision.Throttle) > 0.25f ||
                 (obs.Self.Chassis.IsVtol && MathF.Abs(decision.Steer) > 0.25f)) &&
                !decision.Brake;
            if (tryingToMove)
            {
                if (!_progressAnchorValid)
                {
                    _progressAnchorX = selfPos.X;
                    _progressAnchorZ = selfPos.Z;
                    _progressAnchorValid = true;
                    _noProgressTimer = 0f;
                }
                else
                {
                    float dx = selfPos.X - _progressAnchorX;
                    float dz = selfPos.Z - _progressAnchorZ;
                    float movedSq = dx * dx + dz * dz;
                    if (movedSq >= 2.25f)
                    {
                        _progressAnchorX = selfPos.X;
                        _progressAnchorZ = selfPos.Z;
                        _noProgressTimer = 0f;
                    }
                    else
                    {
                        _noProgressTimer += ArenaSession.FixedDt;
                    }
                }
            }
            else
            {
                _progressAnchorValid = false;
                _noProgressTimer = 0f;
            }

            bool stalled = tryingToMove && (obs.Self.Speed < 1.1f || _noProgressTimer >= 1.5f);
            if (holdingAtCombatStandoff)
            {
                _stuckHoldTimer = 0f;
            }
            else if (stalled)
            {
                _stuckHoldTimer += ArenaSession.FixedDt;
            }
            else
            {
                _stuckHoldTimer = MathF.Max(0f, _stuckHoldTimer - ArenaSession.FixedDt * 2f);
            }

            bool isTerminal = _nav.ConsecutiveStucks >= 3 || _noProgressTimer >= 5.0f;

            // Prefer concrete physics collision contact as structured blocker
            for (int i = 0; i < _collisions.Count; i++)
            {
                ContenderCollisionRecord hit = _collisions[i];
                if (string.Equals(hit.Kind, "terrain", StringComparison.Ordinal) ||
                    string.Equals(hit.Kind, "street", StringComparison.Ordinal))
                {
                    continue;
                }

                Vector3 hitPt = new(hit.PointX, hit.PointY, hit.PointZ);
                Vector3 delta = hitPt - selfPos;
                delta.Y = 0f;
                float dist = delta.Length();
                Vector3 dir = dist > 1e-3f ? delta / dist : fwd;

                if (!holdingAtCombatStandoff &&
                    (_nav.IsRecovering || stalled || _stuckHoldTimer >= 0.25f || _noProgressTimer >= 1.25f))
                {
                    return EinheriExecutionFeedback.Blocked(
                        intent.Kind,
                        intent.TargetHandle,
                        intent.ReasonCode,
                        _intentAgeSec,
                        EinheriFailureReason.Obstructed,
                        blockerDirection: dir,
                        blockerDistanceM: dist,
                        blockerHandle: hit.OtherStableId,
                        isTerminal: isTerminal);
                }
            }

            if (!holdingAtCombatStandoff &&
                (_nav.IsRecovering || _stuckHoldTimer >= 0.35f || _noProgressTimer >= 1.75f))
            {
                Vector3 toGoal = new(goalX - selfPos.X, 0f, goalZ - selfPos.Z);
                float toGoalLen = toGoal.Length();
                Vector3 probeDir = toGoalLen > 1e-3f ? toGoal / toGoalLen : fwd;
                float probeMax = MathF.Max(obs.Self.Chassis.HalfLength + 6f, 10f);
                float blockerDist = probeMax * 0.5f;
                if (obs.World.RaycastStatic(eyePos, probeDir, probeMax, out float rayDist))
                {
                    blockerDist = rayDist;
                }

                return EinheriExecutionFeedback.Blocked(
                    intent.Kind,
                    intent.TargetHandle,
                    intent.ReasonCode,
                    _intentAgeSec,
                    EinheriFailureReason.Obstructed,
                    blockerDirection: probeDir,
                    blockerDistanceM: blockerDist,
                    blockerHandle: 0UL,
                    isTerminal: isTerminal);
            }

            return _intentAgeSec > 0f
                ? new EinheriExecutionFeedback(intent.Kind, EinheriIntentStatus.InProgress, intent.TargetHandle, intent.ReasonCode, _intentAgeSec)
                : EinheriExecutionFeedback.Accepted(intent.Kind, intent.TargetHandle, _intentAgeSec);
        }

        private void PopulateContactsAndZone(in BotObservation botObs, Vector3 eyePos, out EinheriZonePressure zone)
        {
            MatchState state = _session.State;
            float selfX = botObs.Self.Position.X;
            float selfZ = botObs.Self.Position.Z;

            _contacts.Clear();

            // 1. Visible hostile contenders
            for (int i = 0; i < botObs.VisibleContenders.Length; i++)
            {
                ref readonly BotVisibleContender foe = ref botObs.VisibleContenders[i];
                bool hasLos = botObs.World.HasLineOfSight(eyePos.X, eyePos.Y, eyePos.Z, foe.AimPosition.X, foe.AimPosition.Y, foe.AimPosition.Z);
                EinheriContactFlags flags = EinheriContactFlags.Visible | EinheriContactFlags.CanEngage;
                if (hasLos) flags |= EinheriContactFlags.HasLineOfSight;
                if (foe.IsFiring) flags |= EinheriContactFlags.IsThreatening;

                float hp = 0.6f * foe.CoreHpRatio + 0.4f * foe.TotalArmorRatio;
                _contacts.Add(new EinheriContact(
                    handleId: TargetStableIds.ForContender(foe.SlotId),
                    kind: EinheriContactKind.HostileCombatant,
                    flags: flags,
                    position: foe.Position,
                    velocity: foe.Velocity,
                    aimPosition: foe.AimPosition,
                    healthRatio: hp,
                    threatScore: foe.IsFiring ? 1.2f : 0.8f,
                    valueScore: 1f - foe.CoreHpRatio * 0.5f,
                    isLiveSensed: true,
                    positionUncertaintyM: 0f));
            }

            // 2. Allied contenders
            for (int i = 0; i < botObs.Allies.Length; i++)
            {
                ref readonly BotAllyState ally = ref botObs.Allies[i];
                if (!ally.Lifecycle.Equals(ContenderLifecycle.Active))
                {
                    continue;
                }
                _contacts.Add(new EinheriContact(
                    handleId: TargetStableIds.ForContender(ally.SlotId),
                    kind: EinheriContactKind.AlliedCombatant,
                    flags: EinheriContactFlags.Visible,
                    position: ally.Position,
                    velocity: ally.Velocity,
                    aimPosition: ally.Position,
                    healthRatio: 0.6f * ally.CoreHpRatio + 0.4f * ally.TotalArmorRatio,
                    isLiveSensed: true,
                    positionUncertaintyM: 0f));
            }

            // 3. Visible spectators
            for (int i = 0; i < botObs.VisibleSpectators.Length; i++)
            {
                ref readonly BotVisibleSpectator sp = ref botObs.VisibleSpectators[i];
                bool engageable = sp.Stance != SpectatorStance.Neutral;
                bool hasLos = botObs.World.HasLineOfSight(eyePos.X, eyePos.Y, eyePos.Z, sp.AimPosition.X, sp.AimPosition.Y, sp.AimPosition.Z);
                EinheriContactFlags flags = EinheriContactFlags.Visible;
                if (engageable) flags |= EinheriContactFlags.CanEngage;
                if (hasLos) flags |= EinheriContactFlags.HasLineOfSight;
                if (sp.IsTargetingSelf) flags |= EinheriContactFlags.IsThreatening;

                _contacts.Add(new EinheriContact(
                    handleId: TargetStableIds.ForSpectator(sp.SpectatorId),
                    kind: EinheriContactKind.HostileCombatant,
                    flags: flags,
                    position: sp.Position,
                    velocity: sp.Velocity,
                    aimPosition: sp.AimPosition,
                    healthRatio: 0.6f * sp.CoreHpRatio + 0.4f * sp.TotalArmorRatio,
                    threatScore: sp.IsTargetingSelf ? 1.1f : 0.4f,
                    valueScore: 0.5f,
                    isLiveSensed: true,
                    positionUncertaintyM: 0f));
            }

            // 4. Radar ghosts (decayed LKP / bearing-only tracks)
            for (int i = 0; i < botObs.RadarGhosts.Length; i++)
            {
                ref readonly BotRadarGhost ghost = ref botObs.RadarGhosts[i];
                float gy = botObs.World.SampleTerrainHeight(ghost.LastSeenX, ghost.LastSeenZ);
                ulong handle = ghost.IsSpectator
                    ? TargetStableIds.ForSpectator(ghost.EntityId)
                    : TargetStableIds.ForContender(ghost.EntityId);
                float uncertainty = ghost.FaintHorizonPing
                    ? float.PositiveInfinity
                    : MathF.Max(6f, ghost.LastSeenAge * 18f);

                _contacts.Add(new EinheriContact(
                    handleId: handle,
                    kind: EinheriContactKind.HostileCombatant,
                    flags: EinheriContactFlags.BearingOnly,
                    position: new Vector3(ghost.LastSeenX, gy, ghost.LastSeenZ),
                    positionUncertaintyM: uncertainty,
                    isLiveSensed: false));
            }

            // 5. Visible ground drops (loot & repair pickups)
            for (int i = 0; i < botObs.VisibleDrops.Length; i++)
            {
                ref readonly BotVisibleDrop drop = ref botObs.VisibleDrops[i];
                bool isRepair = drop.RepairKind != FieldRepairKind.None;
                bool isValidChassisUpgrade = drop.Chassis is not null &&
                                             IsValidChassisUpgrade(in botObs, in drop, _loadoutPref);
                EinheriLootFilter lootCat = drop.Chassis is not null
                    ? (isValidChassisUpgrade ? EinheriLootFilter.ChassisOrHull : EinheriLootFilter.None)
                    : (drop.Module is not null
                        ? (drop.Module.Kind == HardpointKind.Weapon ? EinheriLootFilter.Weapon : EinheriLootFilter.Module)
                        : (isRepair ? EinheriLootFilter.Repair : EinheriLootFilter.Salvage));

                SmartObjectSnapshot dropSnap = isRepair
                    ? RustToDustAffordances.RepairDropSnapshot
                    : RustToDustAffordances.SalvageDropSnapshot;
                float util = (drop.Chassis is not null && !isValidChassisUpgrade)
                    ? 0f
                    : BotLoadoutHelpers.EvaluateDropUtility(in botObs, in drop, 1.15f, _loadoutPref);

                _contacts.Add(new EinheriContact(
                    handleId: DropHandleBase + (uint)drop.DropId,
                    kind: isRepair ? EinheriContactKind.RepairPickup : EinheriContactKind.LootDrop,
                    flags: drop.IsContested ? (EinheriContactFlags.Visible | EinheriContactFlags.IsPriority) : EinheriContactFlags.Visible,
                    position: new Vector3(drop.X, drop.Y, drop.Z),
                    valueScore: util,
                    lootCategory: lootCat,
                    smartObject: dropSnap,
                    isLiveSensed: true,
                    positionUncertaintyM: 0f));
            }

            // 6. Hostile ordnance threats
            for (int i = 0; i < botObs.VisibleOrdnance.Length; i++)
            {
                ref readonly BotVisibleOrdnance ord = ref botObs.VisibleOrdnance[i];
                if (!ord.IsHostile && !ord.IsTargetingSelf)
                {
                    continue;
                }
                EinheriContactFlags flags = EinheriContactFlags.Visible | EinheriContactFlags.IsThreatening;
                if (ord.IsTargetingSelf) flags |= EinheriContactFlags.IsPriority;

                _contacts.Add(new EinheriContact(
                    handleId: OrdnanceHandleBase + (uint)ord.OrdnanceId,
                    kind: EinheriContactKind.OrdnanceThreat,
                    flags: flags,
                    position: ord.Position,
                    velocity: ord.Velocity,
                    threatScore: ord.IsTargetingSelf ? 1.3f : 0.8f,
                    isLiveSensed: true,
                    positionUncertaintyM: 0f));
            }

            // 7. Sion stadium football objective (when enabled and within sensor range)
            if (state.StadiumFootball.Enabled)
            {
                Vector3 ballPos = state.StadiumFootball.Position;
                float maxSense = botObs.World.MaxSensorRangeMeters;
                if (Vector3.DistanceSquared(botObs.Self.Position, ballPos) <= maxSense * maxSense)
                {
                    bool ballLos = botObs.World.HasLineOfSight(eyePos.X, eyePos.Y, eyePos.Z, ballPos.X, ballPos.Y, ballPos.Z);
                    _contacts.Add(new EinheriContact(
                        handleId: ArenaSession.StadiumFootballStableId,
                        kind: EinheriContactKind.Objective,
                        flags: ballLos
                            ? (EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.IsPriority)
                            : EinheriContactFlags.IsPriority,
                        position: ballPos,
                        velocity: ballLos ? state.StadiumFootball.Velocity : Vector3.Zero,
                        valueScore: 0.9f,
                        smartObject: RustToDustAffordances.FootballSnapshot,
                        isLiveSensed: ballLos,
                        positionUncertaintyM: ballLos ? 0f : 12f));
                }
            }

            // 8. Nearby Sion breachable structures
            if (state.MapKind == ArenaMapKind.Sion && state.SionMap is { } sionMap && state.SionCity is { } sionCity)
            {
                int addedStructures = 0;
                var buildings = sionMap.Buildings;
                float maxStructSq = MaxStructureSenseRangeM * MaxStructureSenseRangeM;
                for (int bIdx = 0; bIdx < buildings.Count && addedStructures < MaxStructureContacts; bIdx++)
                {
                    if (sionCity.IsBuildingFullyCollapsed((ushort)bIdx))
                    {
                        continue;
                    }
                    SionBuildingAabb b = buildings[bIdx];
                    float dx = b.CenterX - selfX;
                    float dz = b.CenterZ - selfZ;
                    if (dx * dx + dz * dz > maxStructSq)
                    {
                        continue;
                    }

                    Vector3 bPos = new(b.CenterX, b.CenterY, b.CenterZ);
                    Vector3 bAim = new(b.CenterX, b.GroundY + MathF.Min(b.HalfY, 4.5f), b.CenterZ);
                    bool bLos = botObs.World.HasLineOfSight(eyePos.X, eyePos.Y, eyePos.Z, bAim.X, bAim.Y, bAim.Z);
                    if (!bLos)
                    {
                        continue;
                    }

                    _contacts.Add(new EinheriContact(
                        handleId: StructureHandleBase + (uint)bIdx,
                        kind: EinheriContactKind.Structure,
                        flags: EinheriContactFlags.Visible | EinheriContactFlags.CanEngage | EinheriContactFlags.HasLineOfSight,
                        position: bPos,
                        aimPosition: bAim,
                        smartObject: RustToDustAffordances.IntactWallSnapshot,
                        isLiveSensed: true,
                        positionUncertaintyM: 0f));
                    addedStructures++;
                }
            }

            // 9. Safe ring zone pressure & hold-ring objective
            float ringMargin = BotTacticalQueries.ComputeRingSafetyMargin(in botObs);
            float urgency = RingRisk.ComputeEscapeUrgency(in botObs, ringMargin);
            float centerY = botObs.World.SampleTerrainHeight(botObs.Match.SafeRingCenterX, botObs.Match.SafeRingCenterZ);
            Vector3 safeCenter = new(botObs.Match.SafeRingCenterX, centerY, botObs.Match.SafeRingCenterZ);
            Vector3 toCenter = new(safeCenter.X - selfX, 0f, safeCenter.Z - selfZ);
            float toCenterLen = toCenter.Length();
            Vector3 escapeDir = toCenterLen > 1e-4f ? toCenter / toCenterLen : Vector3.UnitZ;

            var ringZone = new EinheriZonePressure(
                hasActiveZone: botObs.Match.SafeRingRadius > 0f,
                safeCenter: safeCenter,
                safeRadius: botObs.Match.SafeRingRadius,
                signedDistanceToEdge: ringMargin,
                urgency: urgency,
                escapeDirection: escapeDir);

            // Surface hold_ring objective when actor is far from safe ring center
            if (toCenterLen > 20f)
            {
                _contacts.Add(new EinheriContact(
                    handleId: HoldRingObjectiveHandle,
                    kind: EinheriContactKind.Objective,
                    flags: EinheriContactFlags.Visible,
                    position: safeCenter,
                    valueScore: 0.45f,
                    smartObject: RustToDustAffordances.RingSnapshot,
                    isLiveSensed: true,
                    positionUncertaintyM: 0f));
            }

            zone = ringZone;
        }

        private void ApplySafeHoldDecision(in BotObservation obs)
        {
            _progressAnchorValid = false;
            _noProgressTimer = 0f;
            _stuckHoldTimer = 0f;
            float vtolVert = BotNavigationController.ComputeVtolVerticalThrottle(in obs, hasCombatTarget: false);
            float fwdX = obs.Self.Position.X + MathF.Sin(obs.Self.Yaw) * 40f;
            float fwdZ = obs.Self.Position.Z + MathF.Cos(obs.Self.Yaw) * 40f;
            var hold = new BotDecision(
                Throttle: 0f,
                Steer: 0f,
                AimWorldX: fwdX,
                AimWorldZ: fwdZ,
                Fire: false,
                Brake: true,
                AimWorldY: MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis),
                VerticalThrottle: vtolVert);
            MatchRules.ApplyBotDecision(_session.State, _slotId, in hold);
        }

        private bool TryResolveCombatTarget(
            in BotObservation obs,
            Vector3 eyePos,
            ulong targetHandle,
            float maxWeaponRange,
            out BotVisibleContender foe,
            out bool isContender,
            out BotVisibleSpectator spec,
            out bool isSpectator,
            out BotRadarGhost ghost,
            out bool isGhost)
        {
            foe = default;
            isContender = false;
            spec = default;
            isSpectator = false;
            ghost = default;
            isGhost = false;

            if (targetHandle == 0)
            {
                TacticalTargetResult res = BotTacticalQueries.SelectTacticalTarget(in obs, maxWeaponRange);
                if (res.HasTarget)
                {
                    foe = res.Target;
                    isContender = true;
                    return true;
                }
                BotVisibleSpectator? bestSpec = BotTacticalQueries.SelectThreatSpectator(in obs, maxWeaponRange);
                if (bestSpec.HasValue)
                {
                    spec = bestSpec.Value;
                    isSpectator = true;
                    return true;
                }
                return false;
            }

            if (TargetStableIds.TryDecode(targetHandle, out TargetKind kind, out int entityId))
            {
                if (kind == TargetKind.Contender)
                {
                    for (int i = 0; i < obs.VisibleContenders.Length; i++)
                    {
                        if (obs.VisibleContenders[i].SlotId == entityId)
                        {
                            foe = obs.VisibleContenders[i];
                            isContender = true;
                            return true;
                        }
                    }
                    for (int i = 0; i < obs.RadarGhosts.Length; i++)
                    {
                        if (!obs.RadarGhosts[i].IsSpectator && obs.RadarGhosts[i].EntityId == entityId)
                        {
                            ghost = obs.RadarGhosts[i];
                            isGhost = true;
                            return true;
                        }
                    }
                }
                else if (kind == TargetKind.Spectator)
                {
                    for (int i = 0; i < obs.VisibleSpectators.Length; i++)
                    {
                        if (obs.VisibleSpectators[i].SpectatorId == entityId &&
                            obs.VisibleSpectators[i].Stance != SpectatorStance.Neutral)
                        {
                            spec = obs.VisibleSpectators[i];
                            isSpectator = true;
                            return true;
                        }
                    }
                    for (int i = 0; i < obs.RadarGhosts.Length; i++)
                    {
                        if (obs.RadarGhosts[i].IsSpectator && obs.RadarGhosts[i].EntityId == entityId)
                        {
                            ghost = obs.RadarGhosts[i];
                            isGhost = true;
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        private bool TryResolveStructureTarget(ulong targetHandle, Vector3 fallbackPos, Vector3 selfPos, out Vector3 structPos, out Vector3 structAim)
        {
            structPos = default;
            structAim = default;

            MatchState state = _session.State;
            if (targetHandle >= StructureHandleBase &&
                state.MapKind == ArenaMapKind.Sion &&
                state.SionMap is { } sionMap &&
                state.SionCity is { } sionCity)
            {
                ulong idx = targetHandle - StructureHandleBase;
                if (idx < (ulong)sionMap.Buildings.Count && !sionCity.IsBuildingFullyCollapsed((ushort)idx))
                {
                    SionBuildingAabb b = sionMap.Buildings[(int)idx];
                    float dx = b.CenterX - selfPos.X;
                    float dz = b.CenterZ - selfPos.Z;
                    if (dx * dx + dz * dz > MaxStructureSenseRangeM * MaxStructureSenseRangeM)
                    {
                        return false;
                    }
                    structPos = new Vector3(b.CenterX, b.CenterY, b.CenterZ);
                    structAim = new Vector3(b.CenterX, b.GroundY + MathF.Min(b.HalfY, 4.5f), b.CenterZ);
                    return true;
                }
                return false;
            }

            if (targetHandle == 0 && IsFiniteNonZero(fallbackPos))
            {
                structPos = fallbackPos;
                structAim = fallbackPos;
                return true;
            }

            return false;
        }

        private static bool IsValidChassisUpgrade(in BotObservation obs, in BotVisibleDrop drop, LoadoutPreference pref)
        {
            if (drop.Chassis is null)
            {
                return false;
            }
            int currentTier = Catalog.GetChassisUpgradeScore(obs.Self.Chassis);
            int dropTier = drop.ChassisUpgradeScore > 0
                ? drop.ChassisUpgradeScore
                : Catalog.GetChassisUpgradeScore(drop.Chassis);
            if (dropTier <= currentTier)
            {
                return false;
            }
            return BotLoadoutHelpers.EvaluateDropUtility(in obs, in drop, 1.15f, pref) > 0f;
        }

        private static bool TryResolveMatchingDrop(
            in BotObservation obs,
            ulong preferredHandle,
            EinheriLootFilter filter,
            LoadoutPreference pref,
            out BotVisibleDrop bestDrop,
            out float bestDist)
        {
            bestDrop = default;
            bestDist = float.PositiveInfinity;

            bool hasExplicitDropHandle = preferredHandle >= DropHandleBase && preferredHandle < PodHandleBase;
            if (hasExplicitDropHandle)
            {
                int targetDropId = (int)(preferredHandle - DropHandleBase);
                for (int i = 0; i < obs.VisibleDrops.Length; i++)
                {
                    ref readonly BotVisibleDrop d = ref obs.VisibleDrops[i];
                    if (d.DropId == targetDropId &&
                        MatchesLootFilter(in d, filter) &&
                        (d.Chassis is null || IsValidChassisUpgrade(in obs, in d, pref)))
                    {
                        bestDrop = d;
                        bestDist = HorizontalDist(obs.Self.Position.X, obs.Self.Position.Z, bestDrop.X, bestDrop.Z);
                        return true;
                    }
                }
            }

            bool explicitChassisFilter =
                filter != EinheriLootFilter.Any &&
                filter != EinheriLootFilter.None &&
                (filter & EinheriLootFilter.ChassisOrHull) != 0;

            bool found = false;
            bool bestPositive = false;
            for (int i = 0; i < obs.VisibleDrops.Length; i++)
            {
                ref readonly BotVisibleDrop d = ref obs.VisibleDrops[i];
                if (!MatchesLootFilter(in d, filter))
                {
                    continue;
                }
                if (d.Chassis is not null)
                {
                    if (hasExplicitDropHandle && !explicitChassisFilter)
                    {
                        continue;
                    }
                    if (!IsValidChassisUpgrade(in obs, in d, pref))
                    {
                        continue;
                    }
                }

                float dist = HorizontalDist(obs.Self.Position.X, obs.Self.Position.Z, d.X, d.Z);
                bool dPositive = BotLoadoutHelpers.EvaluateDropUtility(in obs, in d, 1.15f, pref) > 0f;
                if (!found || (dPositive && !bestPositive) || (dPositive == bestPositive && dist < bestDist))
                {
                    found = true;
                    bestPositive = dPositive;
                    bestDist = dist;
                    bestDrop = d;
                }
            }
            return found;
        }

        private static bool MatchesLootFilter(in BotVisibleDrop drop, EinheriLootFilter filter)
        {
            if (filter == EinheriLootFilter.Any || filter == EinheriLootFilter.None)
            {
                return true;
            }
            if ((filter & EinheriLootFilter.Repair) != 0 && drop.RepairKind != FieldRepairKind.None)
            {
                return true;
            }
            if ((filter & EinheriLootFilter.ChassisOrHull) != 0 && drop.Chassis is not null)
            {
                return true;
            }
            if ((filter & EinheriLootFilter.Weapon) != 0 && drop.Module is { Kind: HardpointKind.Weapon })
            {
                return true;
            }
            if ((filter & EinheriLootFilter.Module) != 0 && drop.Module is { Kind: not HardpointKind.Weapon })
            {
                return true;
            }
            return false;
        }

        private static void TrySelectOpportunisticTarget(
            in BotObservation obs,
            Vector3 eyePos,
            float maxWeaponRange,
            out bool hasAimTarget,
            out int aimTrackerId,
            out Vector3 rawTargetAimPos,
            out Vector3 rawTargetVel,
            out float targetDist,
            out bool targetHasLos,
            out int? diagTargetContenderId)
        {
            hasAimTarget = false;
            aimTrackerId = -1;
            rawTargetAimPos = default;
            rawTargetVel = default;
            targetDist = 0f;
            targetHasLos = false;
            diagTargetContenderId = null;

            TacticalTargetResult res = BotTacticalQueries.SelectTacticalTarget(in obs, maxWeaponRange);
            if (res.HasTarget && res.HasLineOfSight)
            {
                hasAimTarget = true;
                aimTrackerId = res.Target.SlotId;
                rawTargetAimPos = res.Target.AimPosition;
                rawTargetVel = res.Target.Velocity;
                targetDist = res.Distance;
                targetHasLos = true;
                diagTargetContenderId = res.Target.SlotId;
                return;
            }

            BotVisibleSpectator? spec = BotTacticalQueries.SelectThreatSpectator(in obs, maxWeaponRange);
            if (spec.HasValue)
            {
                BotVisibleSpectator s = spec.Value;
                if (obs.World.HasLineOfSight(eyePos.X, eyePos.Y, eyePos.Z, s.AimPosition.X, s.AimPosition.Y, s.AimPosition.Z))
                {
                    hasAimTarget = true;
                    aimTrackerId = BotGunneryController.SpectatorTrackerIdOffset + s.SpectatorId;
                    rawTargetAimPos = s.AimPosition;
                    rawTargetVel = s.Velocity;
                    targetDist = Vector3.Distance(obs.Self.Position, s.Position);
                    targetHasLos = true;
                }
            }
        }

        private static float ComputePrimaryProjectileSpeed(ReadOnlySpan<BotMountedSlot> mounted)
        {
            for (int i = 0; i < mounted.Length; i++)
            {
                if (mounted[i].IsOperational && mounted[i].Spec.Kind == HardpointKind.Weapon)
                {
                    return mounted[i].Spec.ProjectileSpeed > 0f ? mounted[i].Spec.ProjectileSpeed : 250f;
                }
            }
            return 250f;
        }

        private static bool HasRequiredCapability(EinheriCapabilities caps, TacticalIntentKind kind) => kind switch
        {
            TacticalIntentKind.Hold => true,
            TacticalIntentKind.MoveTo => (caps & EinheriCapabilities.Move) != 0,
            TacticalIntentKind.EngageTarget => (caps & EinheriCapabilities.Engage) != 0,
            TacticalIntentKind.AttackStructure => (caps & EinheriCapabilities.AttackStructure) != 0,
            TacticalIntentKind.LootNearest => (caps & EinheriCapabilities.Loot) != 0,
            TacticalIntentKind.RetreatAndRepair => (caps & EinheriCapabilities.Repair) != 0,
            TacticalIntentKind.OrbitOrFlank => (caps & EinheriCapabilities.OrbitOrFlank) != 0,
            TacticalIntentKind.InteractObjective => (caps & EinheriCapabilities.InteractObjective) != 0,
            TacticalIntentKind.RawOverride => (caps & EinheriCapabilities.RawOverride) != 0,
            _ => false
        };

        private static float HorizontalDist(float ax, float az, float bx, float bz)
        {
            float dx = bx - ax;
            float dz = bz - az;
            return MathF.Sqrt(dx * dx + dz * dz);
        }

        private static bool IsFinite(Vector3 v)
            => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

        private static bool IsFiniteNonZero(Vector3 v)
            => IsFinite(v) && v.LengthSquared() > 1e-6f;
    }
}
