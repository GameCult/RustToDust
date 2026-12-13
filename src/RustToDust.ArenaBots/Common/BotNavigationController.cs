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

        private int? _chasedDropId;
        private float _dropChaseTimer;
        private int? _ignoredDropId;
        private float _ignoredDropTimer;
        private float _scavengeCooldown;

        public float AvoidTurnSign => _avoidTurnSign;
        public bool IsRecovering => _unstuckTimer > 0f;
        public float ScavengeCooldown => _scavengeCooldown;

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
            }
            else if (!string.Equals(_lastChassisId, obs.Self.Chassis.Id, StringComparison.Ordinal))
            {
                _lastChassisId = obs.Self.Chassis.Id;
                _scavengeCooldown = 2.6f;
            }

            _lastPos = obs.Self.Position;
            _lastYaw = obs.Self.Yaw;

            if (!obs.Self.InDropPod)
            {
                _scavengeCooldown = MathF.Max(0f, _scavengeCooldown - dt);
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
            float vtolBaseAgl = 14f,
            bool ringGoal = false)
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
            float steer = -Math.Clamp(yawError * 1.95f, -1f, 1f);
            float throttle = obs.Self.Speed < 3.0f
                ? (MathF.Abs(yawError) > 0.85f ? 0.35f : 1.0f)
                : (MathF.Abs(yawError) > 0.85f ? 0.30f : 0.92f);

            if ((slowApproach || chasedDropId.HasValue || !hasCombatTarget) && goalDistSq < 20f * 20f)
            {
                float goalDist = MathF.Sqrt(goalDistSq);
                throttle = MathF.Abs(yawError) > 0.65f
                    ? 0.24f
                    : MathF.Min(throttle, Math.Clamp(goalDist * 0.05f, 0.30f, 0.80f));
            }

            if (!obs.Self.Chassis.IsVtol)
            {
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

                ApplyStuckRecovery(in obs, dt, goalDistSq, desiredYaw, routeCost, chasedDropId, ref throttle, ref steer);
            }

            float verticalThrottle = ComputeVtolVerticalThrottle(in obs, hasCombatTarget, vtolBaseAgl);
            if (!obs.Self.Chassis.IsVtol && _unstuckScramble && _unstuckTimer > 0f && MathF.Abs(throttle) > 0.05f)
            {
                verticalThrottle = 1.0f;
            }
            return new SteeringOutput(throttle, steer, verticalThrottle, _unstuckTimer > 0f);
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

            if (_unstuckTimer > 0f)
            {
                _unstuckTimer = MathF.Max(0f, _unstuckTimer - dt);
                if (_unstuckSustainedClimb)
                {
                    _scrambleElapsedSec += dt;
                    if (_unstuckTimer > 1.50f)
                    {
                        throttle = -0.95f;
                        steer = _unstuckTurnSign * 0.85f;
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
                        bool climbingSlope = !blockedAhead && (obs.Self.Velocity.Y > 0.06f || (groundAhead - groundHere) > 0.22f);

                        if (blockedAhead || !climbingSlope || (obs.Self.Speed < 0.4f && _scrambleElapsedSec > 1.45f))
                        {
                            _unstuckTimer = 0f;
                            _unstuckScramble = false;
                            _unstuckSustainedClimb = false;
                            _scrambleElapsedSec = 0f;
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
                    }
                }
                else
                {
                    if (_unstuckTimer > 0.60f)
                    {
                        throttle = -0.95f;
                        steer = _unstuckTurnSign;
                    }
                    else
                    {
                        FlushPendingPenalty(obs.World);
                        // Resume forward along the newly replanned route
                        _unstuckTimer = 0f;
                        _unstuckScramble = false;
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

                _hasPendingPenalty = true;
                _pendingPenaltyX = selfX + MathF.Sin(desiredYaw) * 2.0f;
                _pendingPenaltyZ = selfZ + MathF.Cos(desiredYaw) * 2.0f;

                if (chasedDropId.HasValue && _consecutiveStucks >= 2)
                {
                    _ignoredDropId = chasedDropId.Value;
                    _ignoredDropTimer = 15.0f;
                }
                throttle = -0.95f;
                steer = _unstuckTurnSign;
            }
        }

        public static float ComputeVtolVerticalThrottle(
            in BotObservation obs,
            bool hasCombatTarget,
            float combatBaseAgl = 14f)
        {
            if (!obs.Self.Chassis.IsVtol)
            {
                return 0f;
            }

            float groundH = obs.World.SampleTerrainHeight(obs.Self.Position.X, obs.Self.Position.Z);
            float currentAgl = obs.Self.Position.Y - obs.Self.Chassis.HalfHeight - groundH;
            float predictedAgl = currentAgl + obs.Self.Velocity.Y * 0.20f;
            float maxDesiredAgl = obs.Self.Chassis.HoverMaxAltitudeM * 0.82f;
            float desiredAgl = hasCombatTarget
                ? MathF.Min(maxDesiredAgl, combatBaseAgl + 4.0f * MathF.Sin(obs.Match.MatchTime * 1.25f + obs.Self.SlotId))
                : MathF.Min(maxDesiredAgl, MathF.Max(20f, combatBaseAgl));
            return Math.Clamp((desiredAgl - predictedAgl) * 0.28f, -1f, 1f);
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

        public static BotDecision DecideDropPod(in BotObservation obs, float chassisBias = 0.45f)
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
                    float score = MathF.Sqrt(distSq) * (d.Chassis is not null ? Math.Clamp(chassisBias, 0.25f, 0.95f) : 0.85f);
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
