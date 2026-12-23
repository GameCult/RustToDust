using System;
using System.Numerics;
using RustToDust.Core;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBots.Common
{
    public readonly record struct SteeringOutput(
        float Throttle,
        float Steer,
        float VerticalThrottle,
        bool InUnstuckRecovery);

    /// <summary>
    /// Shared stateful locomotion, static obstacle detour, stuck recovery, VTOL hover,
    /// and orbital drop-pod steering controller reused across ArenaBots architectures.
    /// </summary>
    public sealed class BotNavigationController
    {
        private string? _lastChassisId;
        private Vector3 _lastPos;
        private float _lastYaw;
        private bool _poseInitialized;

        private float _avoidTurnSign = 1f;
        private float _unstuckTurnSign = 1f;
        private float _unstuckTimer;
        private float _vtolDetourTimer;
        private float _vtolDetourYaw;
        private bool _hasVtolDetourYaw;
        private float _stuckTimer;
        private float _progressTimer;
        private float _turnGraceTimer;
        private float _bestRouteCostToGo = float.PositiveInfinity;
        private float _progressWindowAnchorCost = float.PositiveInfinity;
        private int _lastRouteKeyHash;
        private bool _madeRouteProgressThisTick;
        private bool _madeRouteProgressLastTick;
        private bool _hasPendingPenalty;
        private float _pendingPenaltyX;
        private float _pendingPenaltyZ;
        private int _consecutiveStucks;
        private bool _unstuckScramble;
        private bool _unstuckSustainedClimb;
        private float _scrambleElapsedSec;
        private float _kTurnCooldown;
        private bool _proactiveKTurnActive;
        private bool _recoveryStartedAngled;

        private int? _chasedDropId;
        private float _dropChaseTimer;
        private int? _ignoredDropId;
        private float _ignoredDropTimer;
        private float _scavengeCooldown;

        public float AvoidTurnSign => _avoidTurnSign;
        public bool IsRecovering => _unstuckTimer > 0f;
        public float ScavengeCooldown => _scavengeCooldown;
        public int ConsecutiveStucks => _consecutiveStucks;

        public void Reset(int slotId)
        {
            _lastChassisId = null;
            _lastPos = Vector3.Zero;
            _lastYaw = 0f;
            _poseInitialized = false;

            float sign = (slotId & 1) == 0 ? 1f : -1f;
            _avoidTurnSign = sign;
            _unstuckTurnSign = sign;
            _unstuckTimer = 0f;
            _vtolDetourTimer = 0f;
            _vtolDetourYaw = 0f;
            _hasVtolDetourYaw = false;
            _stuckTimer = 0f;
            _progressTimer = 0f;
            _turnGraceTimer = 0f;
            _bestRouteCostToGo = float.PositiveInfinity;
            _progressWindowAnchorCost = float.PositiveInfinity;
            _lastRouteKeyHash = 0;
            _madeRouteProgressThisTick = false;
            _madeRouteProgressLastTick = false;
            _hasPendingPenalty = false;
            _pendingPenaltyX = 0f;
            _pendingPenaltyZ = 0f;
            _consecutiveStucks = 0;
            _unstuckScramble = false;
            _unstuckSustainedClimb = false;
            _scrambleElapsedSec = 0f;
            _kTurnCooldown = 0f;
            _proactiveKTurnActive = false;
            _recoveryStartedAngled = false;

            _chasedDropId = null;
            _dropChaseTimer = 0f;
            _ignoredDropId = null;
            _ignoredDropTimer = 0f;
            _scavengeCooldown = 0f;
        }

        /// <summary>
        /// Tracks pose discontinuities (spawn/respawn/teleport) and chassis swaps; advances internal timers.
        /// Returns true if a pose jump occurred this tick.
        /// </summary>
        public bool BeginTick(in BotObservation obs)
        {
            _madeRouteProgressLastTick = _madeRouteProgressThisTick;
            _madeRouteProgressThisTick = false;

            float dt = obs.Match.Dt;
            float dtScale = MathF.Max(1f, dt / (1f / 60f));
            float maxMoveJump = 3.0f * dtScale;
            float maxYawJump = MathF.Min(MathF.PI * 0.85f, 0.35f * dtScale);
            bool poseJump = _poseInitialized &&
                (Vector3.DistanceSquared(obs.Self.Position, _lastPos) > maxMoveJump * maxMoveJump ||
                 MathF.Abs(MatchRules.NormalizeAngle(obs.Self.Yaw - _lastYaw)) > maxYawJump);

            if (!_poseInitialized || obs.Self.InDropPod || poseJump)
            {
                _poseInitialized = true;
                _lastChassisId = obs.Self.Chassis.Id;
                _bestRouteCostToGo = float.PositiveInfinity;
                _progressWindowAnchorCost = float.PositiveInfinity;
                _lastRouteKeyHash = 0;
                _hasPendingPenalty = false;
                _progressTimer = 0f;
                _turnGraceTimer = 0f;
                _stuckTimer = 0f;
                _consecutiveStucks = 0;
                _unstuckScramble = false;
                _unstuckSustainedClimb = false;
                _scrambleElapsedSec = 0f;
                _unstuckTimer = 0f;
                _vtolDetourTimer = 0f;
                _vtolDetourYaw = 0f;
                _hasVtolDetourYaw = false;
                _kTurnCooldown = 0f;
                _proactiveKTurnActive = false;
                _recoveryStartedAngled = false;
            }
            else if (!string.Equals(_lastChassisId, obs.Self.Chassis.Id, StringComparison.Ordinal))
            {
                _lastChassisId = obs.Self.Chassis.Id;
                _scavengeCooldown = 2.6f;
                _stuckTimer = 0f;
                _consecutiveStucks = 0;
                _unstuckScramble = false;
                _unstuckSustainedClimb = false;
                _scrambleElapsedSec = 0f;
                _unstuckTimer = 0f;
                _vtolDetourTimer = 0f;
                _vtolDetourYaw = 0f;
                _hasVtolDetourYaw = false;
                _kTurnCooldown = 0f;
                _proactiveKTurnActive = false;
                _recoveryStartedAngled = false;
            }

            _lastPos = obs.Self.Position;
            _lastYaw = obs.Self.Yaw;

            if (!obs.Self.InDropPod)
            {
                _scavengeCooldown = MathF.Max(0f, _scavengeCooldown - dt);
                _kTurnCooldown = MathF.Max(0f, _kTurnCooldown - dt);
                if (_ignoredDropTimer > 0f)
                {
                    _ignoredDropTimer = MathF.Max(0f, _ignoredDropTimer - dt);
                    if (_ignoredDropTimer <= 0f)
                    {
                        _ignoredDropId = null;
                    }
                }
            }

            return poseJump;
        }

        public bool IsDropIgnored(int dropId) => _ignoredDropId == dropId && _ignoredDropTimer > 0f;

        public void SetScavengeCooldown(float seconds)
        {
            _scavengeCooldown = MathF.Max(_scavengeCooldown, seconds);
        }

        public void TrackChasedDrop(int? chasedDropId, float dt, float timeoutSec = 4.5f)
        {
            if (chasedDropId.HasValue && chasedDropId == _chasedDropId)
            {
                if (!_madeRouteProgressLastTick)
                {
                    _dropChaseTimer += dt;
                    if (_dropChaseTimer >= timeoutSec)
                    {
                        _ignoredDropId = chasedDropId.Value;
                        _ignoredDropTimer = 15.0f;
                        _chasedDropId = null;
                        _dropChaseTimer = 0f;
                    }
                }
            }
            else
            {
                _chasedDropId = chasedDropId;
                _dropChaseTimer = 0f;
            }
        }

        public SteeringOutput SteerTowardGoal(
            in BotObservation obs,
            float goalX,
            float goalZ,
            bool hasCombatTarget,
            float aimX,
            float aimZ,
            int? chasedDropId = null,
            bool slowApproach = false,
            float vtolBaseAgl = 0f,
            bool ringGoal = false,
            bool allowReverseStep = false,
            float? goalY = null)
        {
            float dt = obs.Match.Dt;
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;

            float toGoalX = goalX - selfX;
            float toGoalZ = goalZ - selfZ;
            float goalDistSq = toGoalX * toGoalX + toGoalZ * toGoalZ;
            float desiredYaw = goalDistSq > 1e-4f ? MathF.Atan2(toGoalX, toGoalZ) : obs.Self.Yaw;
            float pad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 1.3f;

            bool hasRoute = false;
            float routeYaw = desiredYaw;
            if (!obs.Self.Chassis.IsVtol && (ringGoal || goalDistSq > 4f * 4f))
            {
                hasRoute = ringGoal
                    ? obs.World.TryGetRingWaypoint(out float wpX, out float wpZ)
                    : obs.World.TryGetRouteWaypoint(goalX, goalZ, out wpX, out wpZ);

                if (hasRoute)
                {
                    float toWpX = wpX - selfX;
                    float toWpZ = wpZ - selfZ;
                    float wpDistSq = toWpX * toWpX + toWpZ * toWpZ;
                    if (wpDistSq > 1e-4f)
                    {
                        desiredYaw = MathF.Atan2(toWpX, toWpZ);
                        routeYaw = desiredYaw;
                    }
                }
                else
                {
                    bool directPassable = IsHeadingPassable(obs.World, selfX, selfZ, desiredYaw, pad);
                    desiredYaw = directPassable
                        ? desiredYaw
                        : SteerAroundStaticObstacles(obs.World, selfX, selfZ, desiredYaw, pad, ref _avoidTurnSign);
                }
            }

            float steer;
            float throttle;
            bool vtolDetouring = false;
            float vtolTravelYaw = desiredYaw;
            float goalDistForVtol = MathF.Sqrt(goalDistSq);
            if (obs.Self.Chassis.IsVtol)
            {
                _vtolDetourTimer = MathF.Max(0f, _vtolDetourTimer - dt);
                float goalDist = MathF.Sqrt(goalDistSq);
                if (goalDist <= 1.5f)
                {
                    throttle = 0f;
                    steer = 0f;
                    _vtolDetourTimer = 0f;
                    _hasVtolDetourYaw = false;
                    _stuckTimer = 0f;
                    _consecutiveStucks = 0;
                }
                else
                {
                    float enginePerf = ComputeVtolEnginePerformance(in obs);
                    float minProbe = _consecutiveStucks >= 1 ? 28.0f : 22.0f;
                    float probeDist = MathF.Min(goalDist - 1.0f, MathF.Max(minProbe, MathF.Min(32.0f, pad * 3.5f + obs.Self.Speed * 0.65f)));
                    bool directClear = probeDist <= 2.0f || IsVtolHeadingClear(in obs, desiredYaw, probeDist, pad, enginePerf);
                    bool forceDetour = false;

                    if (obs.Self.Speed < 2.2f && goalDist > 8.0f)
                    {
                        _stuckTimer += dt;
                        if (_stuckTimer >= 0.85f)
                        {
                            _stuckTimer = 0f;
                            _consecutiveStucks++;
                            _vtolDetourTimer = 0f;
                            _hasVtolDetourYaw = false;
                            forceDetour = true;
                            if (_consecutiveStucks >= 5)
                            {
                                _avoidTurnSign = -_avoidTurnSign;
                                _consecutiveStucks = 0;
                            }
                        }
                    }
                    else if (obs.Self.Speed >= 3.0f)
                    {
                        _stuckTimer = MathF.Max(0f, _stuckTimer - dt * 1.5f);
                        if (directClear && _vtolDetourTimer <= 0f)
                        {
                            _consecutiveStucks = 0;
                        }
                    }

                    float moveYaw = desiredYaw;
                    if (!directClear || forceDetour || _vtolDetourTimer > 0f)
                    {
                        if (_hasVtolDetourYaw &&
                            _vtolDetourTimer > 0f &&
                            IsVtolHeadingClear(in obs, _vtolDetourYaw, probeDist, pad, enginePerf))
                        {
                            moveYaw = _vtolDetourYaw;
                            vtolDetouring = true;
                        }
                        else if (!directClear || forceDetour)
                        {
                            int minOffsetIdx = _consecutiveStucks >= 2 ? 3 : _consecutiveStucks == 1 ? 2 : 0;
                            moveYaw = SteerVtolAroundObstacles(in obs, desiredYaw, probeDist, pad, enginePerf, minOffsetIdx, ref _avoidTurnSign);
                            _vtolDetourYaw = moveYaw;
                            _hasVtolDetourYaw = true;
                            _vtolDetourTimer = _consecutiveStucks >= 1 ? 1.85f : 1.15f;
                            vtolDetouring = true;
                        }
                        else
                        {
                            _vtolDetourTimer = 0f;
                            _hasVtolDetourYaw = false;
                        }
                    }
                    else
                    {
                        _hasVtolDetourYaw = false;
                    }

                    vtolTravelYaw = moveYaw;

                    float fwdX = MathF.Sin(obs.Self.Yaw);
                    float fwdZ = MathF.Cos(obs.Self.Yaw);
                    float rightX = -fwdZ;
                    float rightZ = fwdX;
                    float dirX = MathF.Sin(moveYaw);
                    float dirZ = MathF.Cos(moveYaw);
                    float localFwd = dirX * fwdX + dirZ * fwdZ;
                    float localRight = dirX * rightX + dirZ * rightZ;
                    float speedMag = vtolDetouring
                        ? 0.95f
                        : ((slowApproach || chasedDropId.HasValue || !hasCombatTarget) && goalDist < 20f
                            ? Math.Clamp((goalDist - 1.5f) / 18.5f, 0.20f, 0.85f)
                            : 0.95f);
                    throttle = localFwd * speedMag;
                    steer = localRight * speedMag;
                }
            }
            else
            {
                if (hasCombatTarget && obs.Self.OutOfArcWeaponCount > 0 && _unstuckTimer <= 0f && !ringGoal)
                {
                    float targetYaw = MathF.Atan2(aimX - selfX, aimZ - selfZ);
                    bool alignsWithRoute = !hasRoute || MathF.Abs(MatchRules.NormalizeAngle(targetYaw - routeYaw)) <= 0.65f;
                    if (alignsWithRoute && IsHeadingPassable(obs.World, selfX, selfZ, targetYaw, pad))
                    {
                        desiredYaw = targetYaw;
                    }
                }

                float yawError = MatchRules.NormalizeAngle(desiredYaw - obs.Self.Yaw);
                float absYawError = MathF.Abs(yawError);
                steer = -Math.Clamp(yawError * 1.95f, -1f, 1f);
                throttle = obs.Self.Speed < 3.0f
                    ? (absYawError > 0.85f ? 0.35f : 1.0f)
                    : (absYawError > 0.85f ? 0.30f : 0.92f);

                bool reverseStepping = false;
                if (allowReverseStep &&
                    obs.Self.Chassis.Mobility != MobilityKind.Wheeled &&
                    goalDistSq > 1.5f * 1.5f &&
                    goalDistSq <= 24f * 24f &&
                    MathF.Cos(yawError) < -0.45f &&
                    _unstuckTimer <= 0f)
                {
                    float fwdX = MathF.Sin(obs.Self.Yaw);
                    float fwdZ = MathF.Cos(obs.Self.Yaw);
                    float revPad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 0.65f;
                    float check1 = obs.Self.Chassis.HalfLength + 1.8f;
                    float check2 = obs.Self.Chassis.HalfLength + 4.0f;
                    float rx1 = selfX - fwdX * check1;
                    float rz1 = selfZ - fwdZ * check1;
                    float rx2 = selfX - fwdX * check2;
                    float rz2 = selfZ - fwdZ * check2;
                    if (!obs.World.IsPointBlocked(rx1, rz1, revPad) &&
                        !obs.World.IsPointBlocked(rx2, rz2, revPad) &&
                        obs.World.SampleTerrainNormal(rx1, rz1).Ny >= 0.65f &&
                        obs.World.SampleTerrainNormal(rx2, rz2).Ny >= 0.65f)
                    {
                        reverseStepping = true;
                        float goalDist = MathF.Sqrt(goalDistSq);
                        throttle = -Math.Clamp(0.32f + goalDist * 0.045f, 0.35f, 0.85f);
                        float rearYawError = MatchRules.NormalizeAngle(desiredYaw - (obs.Self.Yaw + MathF.PI));
                        steer = -Math.Clamp(rearYawError * 1.35f, -0.75f, 0.75f);
                    }
                }

                if (!reverseStepping && (slowApproach || chasedDropId.HasValue || !hasCombatTarget) && goalDistSq < 20f * 20f)
                {
                    float goalDist = MathF.Sqrt(goalDistSq);
                    throttle = absYawError > 0.65f
                        ? 0.24f
                        : MathF.Min(throttle, Math.Clamp(goalDist * 0.05f, 0.30f, 0.80f));
                }

                if (obs.Self.Chassis.Mobility == MobilityKind.Wheeled && absYawError > 0.65f && obs.Self.Speed > 5.0f)
                {
                    if (obs.Self.Speed > 9.5f && absYawError > 0.90f)
                    {
                        throttle = 0f;
                    }
                    else
                    {
                        float cornerScale = Math.Clamp(1f - (absYawError - 0.65f) / 0.70f, 0f, 1f);
                        throttle = MathF.Min(throttle, obs.Self.Speed > 8.0f ? 0.12f * cornerScale : 0.18f * cornerScale);
                    }
                }

                if (obs.Self.Chassis.Mobility == MobilityKind.Wheeled && !IsRecovering && obs.Self.Speed > 7.5f)
                {
                    float fwdX = MathF.Sin(obs.Self.Yaw);
                    float fwdZ = MathF.Cos(obs.Self.Yaw);
                    float lookPad = MathF.Max(obs.Self.Chassis.HalfWidth * 0.85f, 0.75f);
                    float dNear = obs.Self.Chassis.HalfLength + 3.5f + obs.Self.Speed * 0.30f;
                    float dFar = obs.Self.Chassis.HalfLength + 5.5f + obs.Self.Speed * 0.55f;
                    if (obs.World.IsPointBlocked(selfX + fwdX * dNear, selfZ + fwdZ * dNear, lookPad) ||
                        obs.World.IsPointBlocked(selfX + fwdX * dFar, selfZ + fwdZ * dFar, lookPad))
                    {
                        throttle = MathF.Min(throttle, obs.Self.Speed > 11.5f ? 0f : 0.14f);
                    }
                }

                float routeCost = obs.World is IBotRouteFeedback routeFeedback &&
                                  routeFeedback.TryGetRouteCostToGo(goalX, goalZ, ringGoal, out float ctg)
                    ? ctg
                    : MathF.Sqrt(goalDistSq);

                int routeKey = ringGoal
                    ? 1
                    : HashCode.Combine(chasedDropId ?? -1, (int)MathF.Floor(goalX * 0.125f), (int)MathF.Floor(goalZ * 0.125f));
                if (routeKey != _lastRouteKeyHash || float.IsInfinity(_bestRouteCostToGo))
                {
                    _lastRouteKeyHash = routeKey;
                    _bestRouteCostToGo = routeCost;
                    _progressWindowAnchorCost = routeCost;
                    _progressTimer = 0f;
                }
                else if (_unstuckTimer <= 0f && routeCost < _bestRouteCostToGo - 0.02f)
                {
                    _madeRouteProgressThisTick = true;
                    _bestRouteCostToGo = routeCost;
                }

                if (obs.Self.Chassis.Mobility == MobilityKind.Wheeled &&
                    !IsRecovering &&
                    _kTurnCooldown <= 0f &&
                    absYawError > 1.35f &&
                    obs.Self.Speed < 6.0f &&
                    goalDistSq > 5f * 5f)
                {
                    float fwdX = MathF.Sin(obs.Self.Yaw);
                    float fwdZ = MathF.Cos(obs.Self.Yaw);
                    float probePad = MathF.Max(obs.Self.Chassis.HalfWidth * 0.85f, 0.75f);
                    float rMin = MatchRules.GetWheeledMinTurningRadiusM(obs.Self.Chassis);
                    float fwdCheckDist = rMin * 0.85f + obs.Self.Chassis.HalfLength;
                    float fwdMidDist = MathF.Min(fwdCheckDist, obs.Self.Chassis.HalfLength + (fwdCheckDist - obs.Self.Chassis.HalfLength) * 0.5f);
                    bool forwardStaticBlocked =
                        obs.World.IsPointBlocked(selfX + fwdX * fwdMidDist, selfZ + fwdZ * fwdMidDist, probePad) ||
                        obs.World.IsPointBlocked(selfX + fwdX * fwdCheckDist, selfZ + fwdZ * fwdCheckDist, probePad);
                    float rearDist1 = obs.Self.Chassis.HalfLength + 1.5f;
                    float rearDist2 = obs.Self.Chassis.HalfLength + 3.2f;
                    bool rearOpen =
                        !obs.World.IsPointBlocked(selfX - fwdX * rearDist1, selfZ - fwdZ * rearDist1, probePad) &&
                        !obs.World.IsPointBlocked(selfX - fwdX * rearDist2, selfZ - fwdZ * rearDist2, probePad) &&
                        obs.World.SampleTerrainNormal(selfX - fwdX * rearDist2, selfZ - fwdZ * rearDist2).Ny >= 0.65f;
                    if (forwardStaticBlocked && rearOpen)
                    {
                        if (absYawError > 2.45f)
                        {
                            // Right vector is (-fwdZ, fwdX); steer=+1 in reverse swings rear toward right.
                            bool rearRightClear = !obs.World.IsPointBlocked(
                                selfX - fwdX * rearDist1 - fwdZ * 2.5f,
                                selfZ - fwdZ * rearDist1 + fwdX * 2.5f,
                                probePad);
                            bool rearLeftClear = !obs.World.IsPointBlocked(
                                selfX - fwdX * rearDist1 + fwdZ * 2.5f,
                                selfZ - fwdZ * rearDist1 - fwdX * 2.5f,
                                probePad);
                            if (rearRightClear != rearLeftClear)
                            {
                                _unstuckTurnSign = rearRightClear ? 1f : -1f;
                            }
                        }
                        _proactiveKTurnActive = true;
                        _recoveryStartedAngled = true;
                        _unstuckScramble = false;
                        _unstuckSustainedClimb = false;
                        _scrambleElapsedSec = 0f;
                        _unstuckTimer = 1.65f;
                        _stuckTimer = 0f;
                        _progressTimer = 0f;
                        _kTurnCooldown = 2.5f;
                    }
                }

                ApplyStuckRecovery(in obs, dt, goalDistSq, desiredYaw, routeCost, chasedDropId, ref throttle, ref steer);
            }

            float resolvedVtolBaseAgl = vtolBaseAgl > 0f
                ? vtolBaseAgl
                : (chasedDropId.HasValue
                    ? 14f
                    : (obs.Self.Chassis.HoverMaxAltitudeM >= 40f ? 24f : 18f));
            float verticalThrottle = ComputeVtolVerticalThrottle(
                in obs,
                hasCombatTarget,
                resolvedVtolBaseAgl,
                goalY: goalY,
                travelYaw: obs.Self.Chassis.IsVtol ? vtolTravelYaw : null,
                goalHorizontalDist: goalDistForVtol);
            if (!obs.Self.Chassis.IsVtol && _unstuckScramble && _unstuckTimer > 0f && MathF.Abs(throttle) > 0.05f)
            {
                verticalThrottle = 1.0f;
            }
            return new SteeringOutput(throttle, steer, verticalThrottle, vtolDetouring || _unstuckTimer > 0f);
        }

        private void FlushPendingPenalty(IBotWorldQuery world)
        {
            if (!_hasPendingPenalty)
            {
                return;
            }
            _hasPendingPenalty = false;
            if (world is IBotRouteFeedback routeFeedback)
            {
                routeFeedback.PenalizeBlockedRouteCell(_pendingPenaltyX, _pendingPenaltyZ, 10.0f);
            }
            _bestRouteCostToGo = float.PositiveInfinity;
            _progressWindowAnchorCost = float.PositiveInfinity;
            _progressTimer = 0f;
            _turnGraceTimer = 0f;
        }

        private static float ComputeWheeledReverseSteer(float yawError, float fallbackSign)
        {
            float absErr = MathF.Abs(yawError);
            if (absErr > 0.35f && absErr <= 2.45f)
            {
                return MathF.Sign(yawError);
            }
            return fallbackSign;
        }

        private void ApplyStuckRecovery(
            in BotObservation obs,
            float dt,
            float goalDistSq,
            float desiredYaw,
            float routeCost,
            int? chasedDropId,
            ref float throttle,
            ref float steer)
        {
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            bool isWheeled = obs.Self.Chassis.Mobility == MobilityKind.Wheeled;
            float yawError = MatchRules.NormalizeAngle(desiredYaw - obs.Self.Yaw);

            if (_unstuckTimer > 0f)
            {
                _unstuckTimer = MathF.Max(0f, _unstuckTimer - dt);
                if (_unstuckSustainedClimb)
                {
                    _scrambleElapsedSec += dt;
                    if (_unstuckTimer > 1.50f)
                    {
                        throttle = -0.95f;
                        steer = isWheeled
                            ? ComputeWheeledReverseSteer(yawError, _unstuckTurnSign) * 0.85f
                            : _unstuckTurnSign * 0.85f;
                    }
                    else
                    {
                        FlushPendingPenalty(obs.World);
                        float pad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 1.0f;
                        float fwdX = MathF.Sin(obs.Self.Yaw);
                        float fwdZ = MathF.Cos(obs.Self.Yaw);
                        bool blockedAhead = obs.World.IsPointBlocked(selfX + fwdX * 2.5f, selfZ + fwdZ * 2.5f, pad * 0.5f) ||
                                            obs.World.IsPointBlocked(selfX + fwdX * 5.0f, selfZ + fwdZ * 5.0f, pad * 0.5f);
                        float groundHere = obs.World.SampleTerrainHeight(selfX, selfZ);
                        float groundAhead = obs.World.SampleTerrainHeight(selfX + fwdX * 2.2f, selfZ + fwdZ * 2.2f);
                        float groundFarAhead = obs.World.SampleTerrainHeight(selfX + fwdX * 4.2f, selfZ + fwdZ * 4.2f);
                        bool climbingSlope = !blockedAhead &&
                            (obs.Self.Velocity.Y > 0.06f ||
                             (MathF.Max(groundAhead, groundFarAhead) - groundHere) > 0.22f ||
                             _scrambleElapsedSec < 1.35f);

                        if (blockedAhead || !climbingSlope || (obs.Self.Speed < 0.4f && _scrambleElapsedSec > 1.45f))
                        {
                            _unstuckTimer = 0f;
                            _unstuckScramble = false;
                            _unstuckSustainedClimb = false;
                            _scrambleElapsedSec = 0f;
                            _proactiveKTurnActive = false;
                            _recoveryStartedAngled = false;
                        }
                        else
                        {
                            throttle = 1.0f;
                            steer = Math.Clamp(steer * 0.60f, -0.45f, 0.45f);
                            if (_unstuckTimer < 0.55f && _scrambleElapsedSec < 3.5f)
                            {
                                _unstuckTimer = 0.55f;
                            }
                        }
                    }
                    if (_unstuckTimer <= 0f)
                    {
                        _unstuckScramble = false;
                        _unstuckSustainedClimb = false;
                        _scrambleElapsedSec = 0f;
                        _proactiveKTurnActive = false;
                        _recoveryStartedAngled = false;
                    }
                }
                else
                {
                    float reverseExitThreshold = _proactiveKTurnActive ? 0.25f : 0.60f;
                    bool rearBlocked = false;
                    bool alignedAndFrontClear = false;
                    if (isWheeled)
                    {
                        float fwdX = MathF.Sin(obs.Self.Yaw);
                        float fwdZ = MathF.Cos(obs.Self.Yaw);
                        float probePad = MathF.Max(obs.Self.Chassis.HalfWidth * 0.85f, 0.75f);
                        float rearDist = obs.Self.Chassis.HalfLength + 1.25f;
                        rearBlocked = obs.World.IsPointBlocked(selfX - fwdX * rearDist, selfZ - fwdZ * rearDist, probePad);
                        if ((_proactiveKTurnActive || (_recoveryStartedAngled && _unstuckTimer <= 0.90f)) &&
                            MathF.Abs(yawError) <= 0.65f)
                        {
                            float fwdClearDist = obs.Self.Chassis.HalfLength + 2.2f;
                            alignedAndFrontClear = !obs.World.IsPointBlocked(selfX + fwdX * fwdClearDist, selfZ + fwdZ * fwdClearDist, probePad);
                        }
                    }

                    if (_unstuckTimer > reverseExitThreshold && !rearBlocked && !alignedAndFrontClear)
                    {
                        throttle = -0.95f;
                        steer = isWheeled
                            ? ComputeWheeledReverseSteer(yawError, _unstuckTurnSign)
                            : _unstuckTurnSign;
                    }
                    else
                    {
                        FlushPendingPenalty(obs.World);
                        if (_proactiveKTurnActive)
                        {
                            _kTurnCooldown = MathF.Max(_kTurnCooldown, 2.0f);
                        }
                        // Resume forward along the newly replanned route
                        _unstuckTimer = 0f;
                        _unstuckScramble = false;
                        _proactiveKTurnActive = false;
                        _recoveryStartedAngled = false;
                    }
                }
                return;
            }

            if (goalDistSq <= 9f * 9f)
            {
                _stuckTimer = 0f;
                _progressTimer = 0f;
                return;
            }

            float alignErr = MathF.Abs(MatchRules.NormalizeAngle(desiredYaw - obs.Self.Yaw));
            if (alignErr < 0.85f)
            {
                _turnGraceTimer = 0f;
            }

            _progressTimer += dt;
            if (obs.Self.Speed < 1.35f)
            {
                _stuckTimer += dt;
            }
            else if (alignErr >= 0.85f && _turnGraceTimer < 1.10f)
            {
                _turnGraceTimer += dt;
                _progressWindowAnchorCost = routeCost;
                _progressTimer = 0f;
            }
            else if (_progressTimer >= 0.75f)
            {
                float costDrop = _progressWindowAnchorCost - routeCost;
                if (costDrop < 1.6f && !_madeRouteProgressThisTick)
                {
                    _stuckTimer += _progressTimer;
                }
                else if (costDrop >= 1.6f)
                {
                    _stuckTimer = MathF.Max(0f, _stuckTimer - 0.5f);
                    _consecutiveStucks = 0;
                }
                _progressWindowAnchorCost = routeCost;
                _progressTimer = 0f;
            }
            else if (_madeRouteProgressThisTick)
            {
                _stuckTimer = MathF.Max(0f, _stuckTimer - dt * 1.5f);
            }

            if (_stuckTimer >= 0.70f)
            {
                _stuckTimer = 0f;
                _progressTimer = 0f;
                _consecutiveStucks++;
                if (_consecutiveStucks >= 3)
                {
                    _unstuckTurnSign = -_unstuckTurnSign;
                }

                float fwdX = MathF.Sin(obs.Self.Yaw);
                float fwdZ = MathF.Cos(obs.Self.Yaw);
                float pad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 1.0f;
                bool blockedAhead = obs.World.IsPointBlocked(selfX + fwdX * 2.5f, selfZ + fwdZ * 2.5f, pad * 0.5f) ||
                                    obs.World.IsPointBlocked(selfX, selfZ, pad * 0.4f);
                var (_, nyHere, _) = obs.World.SampleTerrainNormal(selfX, selfZ);
                float groundHere = obs.World.SampleTerrainHeight(selfX, selfZ);
                float groundAhead = obs.World.SampleTerrainHeight(selfX + fwdX * 3.0f, selfZ + fwdZ * 3.0f);
                bool inSteepPit = !blockedAhead && (nyHere < 0.84f || (groundAhead - groundHere) > 0.90f);

                _unstuckScramble = _consecutiveStucks >= 2;
                _unstuckSustainedClimb = _consecutiveStucks >= 2 && inSteepPit;
                _scrambleElapsedSec = 0f;
                _unstuckTimer = _unstuckSustainedClimb ? 2.25f : 1.45f;
                _proactiveKTurnActive = false;
                _recoveryStartedAngled = isWheeled && MathF.Abs(yawError) > 1.35f;

                _hasPendingPenalty = true;
                _pendingPenaltyX = selfX + MathF.Sin(desiredYaw) * 2.0f;
                _pendingPenaltyZ = selfZ + MathF.Cos(desiredYaw) * 2.0f;

                if (chasedDropId.HasValue && _consecutiveStucks >= 2)
                {
                    _ignoredDropId = chasedDropId.Value;
                    _ignoredDropTimer = 15.0f;
                }
                throttle = -0.95f;
                steer = isWheeled ? ComputeWheeledReverseSteer(yawError, _unstuckTurnSign) : _unstuckTurnSign;
            }
        }

        public const float VtolMinSafeAgl = 3.0f;

        public static float ComputeVtolVerticalThrottle(
            in BotObservation obs,
            bool hasCombatTarget,
            float combatBaseAgl = 14f,
            float? goalY = null,
            float? travelYaw = null,
            float goalHorizontalDist = 0f)
        {
            if (!obs.Self.Chassis.IsVtol)
            {
                return 0f;
            }

            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float groundH = obs.World.SampleTerrainHeight(selfX, selfZ);
            float maxAlt = MathF.Max(VtolMinSafeAgl, obs.Self.Chassis.HoverMaxAltitudeM);
            float maxDesiredAgl = obs.Self.Chassis.HoverMaxAltitudeM * 0.82f;
            float desiredAgl = hasCombatTarget
                ? MathF.Min(maxDesiredAgl, combatBaseAgl + 4.0f * MathF.Sin(obs.Match.MatchTime * 1.25f + obs.Self.SlotId))
                : MathF.Min(maxDesiredAgl, MathF.Max(20f, combatBaseAgl));

            float probeTopHere = MathF.Max(obs.Self.Position.Y + 4.0f, groundH + maxAlt + 2.0f);
            float surfaceHere = groundH;
            if (obs.World.RaycastStatic(new Vector3(selfX, probeTopHere, selfZ), -Vector3.UnitY, probeTopHere - groundH, out float hitHere))
            {
                float hitY = probeTopHere - hitHere;
                if (hitY > surfaceHere)
                {
                    surfaceHere = hitY;
                }
            }

            float roofMargin = hasCombatTarget ? 8.0f : 10.0f;
            if (surfaceHere > groundH + 0.5f)
            {
                desiredAgl = MathF.Max(desiredAgl, (surfaceHere - groundH) + roofMargin);
            }

            if (goalY is { } gy && float.IsFinite(gy))
            {
                float goalDesiredAgl = MathF.Min(maxAlt, (gy - groundH) + 6.0f);
                if (goalDesiredAgl > desiredAgl)
                {
                    desiredAgl = goalDesiredAgl;
                }
            }

            float enginePerf = ComputeVtolEnginePerformance(in obs);
            if (enginePerf >= 0.45f)
            {
                float hSpeed = MathF.Sqrt(obs.Self.Velocity.X * obs.Self.Velocity.X + obs.Self.Velocity.Z * obs.Self.Velocity.Z);
                if (hSpeed > 1.5f)
                {
                    float dirX = obs.Self.Velocity.X / hSpeed;
                    float dirZ = obs.Self.Velocity.Z / hSpeed;
                    float look1 = Math.Clamp(hSpeed * 0.65f, 6.0f, 16.0f);
                    float look2 = Math.Clamp(hSpeed * 1.35f, 12.0f, 28.0f);
                    Span<float> velLookDists = stackalloc float[] { look1, look2 };
                    ApplyVtolTerrainLookahead(in obs, selfX, selfZ, groundH, maxAlt, roofMargin, dirX, dirZ, velLookDists, ref desiredAgl);
                }

                if (travelYaw is { } ty && float.IsFinite(ty) && goalHorizontalDist > 2.0f)
                {
                    float tDirX = MathF.Sin(ty);
                    float tDirZ = MathF.Cos(ty);
                    Span<float> headingLookDists = stackalloc float[]
                    {
                        MathF.Min(goalHorizontalDist, 8.0f),
                        MathF.Min(goalHorizontalDist, 16.0f),
                        MathF.Min(goalHorizontalDist, 28.0f)
                    };
                    ApplyVtolTerrainLookahead(in obs, selfX, selfZ, groundH, maxAlt, roofMargin, tDirX, tDirZ, headingLookDists, ref desiredAgl);
                }
            }

            desiredAgl = Math.Clamp(desiredAgl, VtolMinSafeAgl, maxAlt);
            float currentAgl = obs.Self.Position.Y - obs.Self.Chassis.HalfHeight - groundH;
            float predictedAgl = currentAgl + obs.Self.Velocity.Y * 0.20f;
            return Math.Clamp((desiredAgl - predictedAgl) * 0.28f, -1f, 1f);
        }

        private static void ApplyVtolTerrainLookahead(
            in BotObservation obs,
            float selfX,
            float selfZ,
            float groundH,
            float maxAlt,
            float roofMargin,
            float dirX,
            float dirZ,
            ReadOnlySpan<float> lookDists,
            ref float desiredAgl)
        {
            for (int i = 0; i < lookDists.Length; i++)
            {
                float lx = selfX + dirX * lookDists[i];
                float lz = selfZ + dirZ * lookDists[i];
                float aheadGround = obs.World.SampleTerrainHeight(lx, lz);
                float terrainLookAgl = MathF.Min(maxAlt, (aheadGround - groundH) + 8.0f);
                if (terrainLookAgl > desiredAgl)
                {
                    desiredAgl = terrainLookAgl;
                }
                float aheadTop = MathF.Max(obs.Self.Position.Y + 4.0f, aheadGround + maxAlt + 2.0f);
                if (obs.World.RaycastStatic(new Vector3(lx, aheadTop, lz), -Vector3.UnitY, aheadTop - aheadGround, out float hitAhead))
                {
                    float roofAhead = aheadTop - hitAhead;
                    float roofAglAhead = roofAhead - aheadGround;
                    if (roofAglAhead > 0.5f && roofAglAhead <= maxAlt)
                    {
                        float neededAgl = MathF.Min(maxAlt, (roofAhead - groundH) + roofMargin);
                        if (neededAgl > desiredAgl)
                        {
                            desiredAgl = neededAgl;
                        }
                    }
                }
            }
        }

        private static float ComputeVtolEnginePerformance(in BotObservation obs)
        {
            float sum = 0f;
            int count = 0;
            for (int i = 0; i < obs.Mounted.Length; i++)
            {
                ref readonly var m = ref obs.Mounted[i];
                if (m.Spec.Kind == HardpointKind.Engine)
                {
                    sum += m.CurrentPerformance;
                    count++;
                }
            }
            return count > 0 ? Math.Clamp(sum / count, 0f, 1f) : 0.4f;
        }

        private static bool IsVtolHeadingClear(
            in BotObservation obs,
            float yaw,
            float probeDist,
            float pad,
            float enginePerf)
        {
            if (probeDist <= 0.5f)
            {
                return true;
            }

            float selfX = obs.Self.Position.X;
            float selfY = obs.Self.Position.Y;
            float selfZ = obs.Self.Position.Z;
            float bottomY = selfY - obs.Self.Chassis.HalfHeight;
            float maxAlt = MathF.Max(VtolMinSafeAgl, obs.Self.Chassis.HoverMaxAltitudeM);
            float sinY = MathF.Sin(yaw);
            float cosY = MathF.Cos(yaw);
            var fwd = new Vector3(sinY, 0f, cosY);
            var right = new Vector3(-cosY, 0f, sinY);
            float shoulder = MathF.Max(pad + 0.75f, MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 2.0f);

            Span<float> centerFracs = stackalloc float[] { 0.35f, 0.70f, 1.0f };
            for (int i = 0; i < centerFracs.Length; i++)
            {
                float d = probeDist * centerFracs[i];
                float px = selfX + sinY * d;
                float pz = selfZ + cosY * d;
                if (!IsVtolRoofFootprintClear(in obs, px, pz, selfY, bottomY, maxAlt, enginePerf))
                {
                    return false;
                }
            }

            Span<float> shoulderFracs = stackalloc float[] { 0.50f, 1.0f };
            for (int i = 0; i < shoulderFracs.Length; i++)
            {
                float d = probeDist * shoulderFracs[i];
                float cx = selfX + sinY * d;
                float cz = selfZ + cosY * d;
                if (!IsVtolRoofFootprintClear(in obs, cx - right.X * shoulder, cz - right.Z * shoulder, selfY, bottomY, maxAlt, enginePerf) ||
                    !IsVtolRoofFootprintClear(in obs, cx + right.X * shoulder, cz + right.Z * shoulder, selfY, bottomY, maxAlt, enginePerf))
                {
                    return false;
                }
            }

            for (int lane = 0; lane < 3; lane++)
            {
                float lat = lane == 0 ? 0f : (lane == 1 ? -shoulder : shoulder);
                var orig = new Vector3(selfX + right.X * lat, selfY, selfZ + right.Z * lat);
                if (obs.World.RaycastStatic(orig, fwd, probeDist, out float hitDist))
                {
                    if (enginePerf < 0.45f)
                    {
                        return false;
                    }

                    float hitX = orig.X + fwd.X * MathF.Min(probeDist, hitDist + 1.5f);
                    float hitZ = orig.Z + fwd.Z * MathF.Min(probeDist, hitDist + 1.5f);
                    float hitGround = obs.World.SampleTerrainHeight(hitX, hitZ);
                    float climbProbeY = hitGround + maxAlt * 0.90f;
                    if (climbProbeY <= selfY + 2.0f)
                    {
                        return false;
                    }

                    var highOrig = new Vector3(orig.X, climbProbeY, orig.Z);
                    if (obs.World.RaycastStatic(highOrig, fwd, probeDist, out _))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private static bool IsVtolRoofFootprintClear(
            in BotObservation obs,
            float px,
            float pz,
            float selfY,
            float bottomY,
            float maxAlt,
            float enginePerf)
        {
            float gH = obs.World.SampleTerrainHeight(px, pz);
            float topY = MathF.Max(selfY + 12.0f, gH + MathF.Max(maxAlt + 42.0f, 82.0f));
            if (obs.World.RaycastStatic(new Vector3(px, topY, pz), -Vector3.UnitY, topY - gH, out float downHit))
            {
                float surfY = topY - downHit;
                float roofHeight = surfY - gH;
                if (roofHeight > 0.5f)
                {
                    if (roofHeight > obs.Self.Chassis.HoverMaxAltitudeM)
                    {
                        return false;
                    }
                    if (enginePerf < 0.45f && surfY + VtolMinSafeAgl > bottomY + 1.5f)
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        private static float SteerVtolAroundObstacles(
            in BotObservation obs,
            float desiredYaw,
            float probeDist,
            float pad,
            float enginePerf,
            int minOffsetIdx,
            ref float avoidTurnSign)
        {
            ReadOnlySpan<float> offsets = stackalloc float[] { 0.45f, 0.90f, 1.35f, 1.85f, 2.35f };
            int startIdx = Math.Clamp(minOffsetIdx, 0, offsets.Length - 1);
            float preferred = avoidTurnSign >= 0f ? 1f : -1f;
            for (int i = startIdx; i < offsets.Length; i++)
            {
                float candA = MatchRules.NormalizeAngle(desiredYaw + preferred * offsets[i]);
                if (IsVtolHeadingClear(in obs, candA, probeDist, pad, enginePerf))
                {
                    return candA;
                }
            }
            for (int i = startIdx; i < offsets.Length; i++)
            {
                float candB = MatchRules.NormalizeAngle(desiredYaw - preferred * offsets[i]);
                if (IsVtolHeadingClear(in obs, candB, probeDist, pad, enginePerf))
                {
                    avoidTurnSign = -preferred;
                    return candB;
                }
            }
            return MatchRules.NormalizeAngle(desiredYaw + preferred * offsets[^1]);
        }

        public static bool IsHeadingPassable(
            IBotWorldQuery world,
            float selfX,
            float selfZ,
            float yaw,
            float pad)
        {
            float sinY = MathF.Sin(yaw);
            float cosY = MathF.Cos(yaw);
            float hHere = world.SampleTerrainHeight(selfX, selfZ);
            float midX = selfX + sinY * 2.0f;
            float midZ = selfZ + cosY * 2.0f;
            float hMid = world.SampleTerrainHeight(midX, midZ);

            float p0x = selfX + sinY * 4.5f;
            float p0z = selfZ + cosY * 4.5f;
            float hP0 = world.SampleTerrainHeight(p0x, p0z);
            if (world.IsPointBlocked(p0x, p0z, pad) ||
                world.SampleTerrainNormal(p0x, p0z).Ny < 0.65f ||
                MathF.Abs(hMid - hHere) > 1.35f ||
                MathF.Abs(hP0 - hMid) > 1.65f)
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

        public static float SteerAroundStaticObstacles(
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

        public static BotDecision DecideDropPod(in BotObservation obs, float chassisBias = 0.45f, ContenderTuning? tuning = null)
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
            float distFromCenter = MathF.Sqrt(
                (podPos.X - obs.Match.SafeRingCenterX) * (podPos.X - obs.Match.SafeRingCenterX) +
                (podPos.Z - obs.Match.SafeRingCenterZ) * (podPos.Z - obs.Match.SafeRingCenterZ));

            if (obs.Self.SquadSize > 1)
            {
                bool tooClose = IsTooCloseToSquadmatePod(in obs, podPos.X, podPos.Z, 16.5f, out float repulseX, out float repulseZ);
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
                float dropRange = obs.Self.SquadSize > 1 ? 85f : 230f;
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
                    if (obs.Self.SquadSize > 1 && IsTooCloseToSquadmatePod(in obs, d.X, d.Z, 16.5f, out _, out _))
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
                    float weight;
                    if (tuning is { } t && !t.IsNeutral)
                    {
                        if (d.Chassis is not null)
                        {
                            float baseChassisMult = Math.Clamp(1.05f - t.PodChassisBias * 0.85f, 0.22f, 0.95f);
                            float prefMult = BotLoadoutHelpers.GetChassisPreferenceMultiplier(d.Chassis, t.ChassisPref);
                            weight = baseChassisMult / MathF.Max(0.5f, prefMult);
                        }
                        else if (d.Module is not null)
                        {
                            float greedFactor = Math.Clamp(1.10f - (t.LootGreed - 1.0f) * 0.35f, 0.45f, 1.25f);
                            float affFactor = BotLoadoutHelpers.MatchesWeaponAffinity(d.Module, t.WeaponAffinity) ? 0.38f : 1.0f;
                            weight = 0.85f * greedFactor * affFactor;
                        }
                        else
                        {
                            weight = 0.85f;
                        }
                    }
                    else
                    {
                        weight = d.Chassis is not null ? Math.Clamp(chassisBias, 0.25f, 0.95f) : 0.85f;
                    }
                    float score = MathF.Sqrt(distSq) * weight;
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

        private static bool IsTooCloseToSquadmatePod(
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
