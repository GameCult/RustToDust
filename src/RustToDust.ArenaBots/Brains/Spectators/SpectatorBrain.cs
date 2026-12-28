using System;
using System.Numerics;
using RustToDust.ArenaBots.Common;
using RustToDust.Core;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBots.Brains.Spectators
{
    /// <summary>
    /// Tiered Weksa spectator tactical brain (Tourist, Patron, Exemplar).
    /// Intentionally omits a parameterless constructor so BotRegistry.DiscoverAll()
    /// never registers spectator brains into competitive ArenaBench contender pools.
    /// </summary>
    public sealed class SpectatorBrain : IBotBrain
    {
        private readonly SpectatorTier _tier;
        private readonly int _ctorSeed;
        private readonly BotNavigationController _nav = new();
        private BotThermalController _thermal;

        private SpectatorStance _lastStance = SpectatorStance.Neutral;
        private bool _hasPerch;
        private float _perchX;
        private float _perchZ;
        private float _perchSafeRadius;
        private float _perchTransitTime;

        private bool _hasAmbushSpot;
        private bool _ambushSpotVerified;
        private StealthAmbushSpot _ambushSpot;
        private Vector3 _ambushInterestPos;
        private bool _hasAmbushInterest;
        private float _ambushReplanTimer;

        private bool _hasCombatGoal;
        private float _combatGoalX;
        private float _combatGoalZ;
        private float _strafeSign = 1f;
        private float _strafeFlipTimer;

        private bool _hasLastPose;
        private Vector3 _lastPos;
        private float _lastDecisionTime;

        public SpectatorBrain(SpectatorTier tier, int seed)
        {
            _tier = tier;
            _ctorSeed = seed;
        }

        public string Id => _tier switch
        {
            SpectatorTier.Tourist => "spectator.tourist",
            SpectatorTier.Patron => "spectator.patron",
            _ => "spectator.exemplar"
        };

        public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind)
        {
            _ = squadId;
            _ = mapKind;
            _nav.Reset(slotId);
            _thermal.Reset();
            _lastStance = SpectatorStance.Neutral;
            _hasPerch = false;
            _perchX = 0f;
            _perchZ = 0f;
            _perchSafeRadius = -1f;
            _perchTransitTime = 0f;
            _hasAmbushSpot = false;
            _ambushSpotVerified = false;
            _ambushSpot = default;
            _ambushInterestPos = Vector3.Zero;
            _hasAmbushInterest = false;
            _ambushReplanTimer = 0f;
            _hasCombatGoal = false;
            _combatGoalX = 0f;
            _combatGoalZ = 0f;
            _strafeSign = ((matchSeed ^ _ctorSeed ^ slotId) & 1) == 0 ? 1f : -1f;
            _strafeFlipTimer = 2.5f + ((Math.Abs(slotId + _ctorSeed) % 5) * 0.4f);
            _hasLastPose = false;
            _lastPos = Vector3.Zero;
            _lastDecisionTime = 0f;
        }

        public BotDecision Decide(in BotObservation obs)
        {
            if (obs.Spectator is not { } ctx)
            {
                return new BotDecision(
                    Throttle: 0f,
                    Steer: 0f,
                    AimWorldX: obs.Match.SafeRingCenterX,
                    AimWorldZ: obs.Match.SafeRingCenterZ,
                    Fire: false,
                    Brake: true,
                    AimWorldY: obs.Self.Position.Y);
            }

            _nav.BeginTick(in obs);

            float elapsedSec = _hasLastPose
                ? MathF.Max(obs.Match.Dt, obs.Match.MatchTime - _lastDecisionTime)
                : obs.Match.Dt;
            if (_hasLastPose)
            {
                float maxTravel = MathF.Max(14f, (obs.Self.Chassis.MaxSpeed + 10f) * elapsedSec + 8f);
                if (Vector3.DistanceSquared(obs.Self.Position, _lastPos) > maxTravel * maxTravel)
                {
                    _hasPerch = false;
                    _hasAmbushSpot = false;
                    _ambushSpotVerified = false;
                    _hasAmbushInterest = false;
                    _hasCombatGoal = false;
                    _ambushReplanTimer = 0f;
                }
            }
            _hasLastPose = true;
            _lastPos = obs.Self.Position;
            _lastDecisionTime = obs.Match.MatchTime;

            if (_lastStance != ctx.Stance)
            {
                _lastStance = ctx.Stance;
                _hasCombatGoal = false;
                _ambushReplanTimer = 0f;
            }

            float dt = MathF.Max(1f / 120f, elapsedSec);
            if (_ambushReplanTimer > 0f)
            {
                _ambushReplanTimer = MathF.Max(0f, _ambushReplanTimer - dt);
            }

            if (ctx.Stance == SpectatorStance.Neutral ||
                (ctx.Stance == SpectatorStance.Cleared && !ctx.AssignedTargetContenderId.HasValue))
            {
                return _tier switch
                {
                    SpectatorTier.Tourist => DecideNeutralTourist(in obs, in ctx),
                    SpectatorTier.Patron => DecideNeutralPatron(in obs, in ctx),
                    _ => DecideNeutralExemplar(in obs, in ctx)
                };
            }

            return DecideCombat(in obs, in ctx, dt);
        }

        private BotDecision DecideNeutralTourist(in BotObservation obs, in BotSpectatorContext ctx)
        {
            float maxBound = MathF.Max(40f, obs.Match.ArenaHalfExtent - 18f);
            float pad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 1.5f;
            float grandstandFloor = obs.Match.MapKind == ArenaMapKind.Sion
                ? SpectatorRing.SionLateGrandstandFloorM
                : SpectatorRing.DesertLateGrandstandFloorM;
            const float GrandstandSteeringMarginM = 20f;
            float minOuterMargin = MathF.Max(24f, grandstandFloor + GrandstandSteeringMarginM - obs.Match.SafeRingRadius);

            (float gx, float gz) = BotTacticalQueries.EnsureOutsideSafeRing(
                in obs,
                ctx.PerimeterSlotX,
                ctx.PerimeterSlotZ,
                minOuterMargin);

            if (obs.World.IsPointBlocked(gx, gz, pad))
            {
                float baseAng = MathF.Atan2(gz - obs.Match.SafeRingCenterZ, gx - obs.Match.SafeRingCenterX);
                float baseR = MathF.Max(obs.Match.SafeRingRadius + minOuterMargin, obs.Match.SafeRingRadius + ctx.RingOffset);
                bool found = false;
                for (int step = 0; step <= 8 && !found; step++)
                {
                    float r = baseR + step * 12f;
                    for (int sign = -1; sign <= 1; sign += 2)
                    {
                        float ang = baseAng + sign * (step + 1) * 0.03f;
                        float cx = Math.Clamp(obs.Match.SafeRingCenterX + MathF.Cos(ang) * r, -maxBound, maxBound);
                        float cz = Math.Clamp(obs.Match.SafeRingCenterZ + MathF.Sin(ang) * r, -maxBound, maxBound);
                        if (!obs.World.IsPointBlocked(cx, cz, pad))
                        {
                            gx = cx;
                            gz = cz;
                            found = true;
                            break;
                        }
                    }
                }
                if (!found && !obs.World.IsPointBlocked(obs.Self.Position.X, obs.Self.Position.Z, pad * 0.7f))
                {
                    (gx, gz) = BotTacticalQueries.EnsureOutsideSafeRing(
                        in obs,
                        obs.Self.Position.X,
                        obs.Self.Position.Z,
                        minOuterMargin);
                }
            }

            float centerX = obs.Match.SafeRingCenterX;
            float centerZ = obs.Match.SafeRingCenterZ;

            // Polite parade berth: steer laterally around parked Patrons/Exemplars or other spectators, clamped outside safe ring
            float pushX = 0f;
            float pushZ = 0f;
            for (int a = 0; a < obs.Allies.Length; a++)
            {
                ref readonly var ally = ref obs.Allies[a];
                float adx = obs.Self.Position.X - ally.Position.X;
                float adz = obs.Self.Position.Z - ally.Position.Z;
                float d2 = adx * adx + adz * adz;
                if (d2 > 1e-4f && d2 < 18f * 18f)
                {
                    float d = MathF.Sqrt(d2);
                    float weight = (18f - d) / 18f;
                    pushX += (adx / d) * weight * 18f;
                    pushZ += (adz / d) * weight * 18f;
                }
            }
            if (pushX != 0f || pushZ != 0f)
            {
                (float nx, float nz) = BotTacticalQueries.EnsureOutsideSafeRing(
                    in obs,
                    gx + pushX,
                    gz + pushZ,
                    minOuterMargin);
                if (!obs.World.IsPointBlocked(nx, nz, pad))
                {
                    gx = nx;
                    gz = nz;
                }
            }

            float centerY = obs.World.SampleTerrainHeight(centerX, centerZ) + 2.5f;

            var lof = BotTacticalQueries.ComputeLineOfFireAvoidance(in obs, gx, gz);
            float selfDx = obs.Self.Position.X - centerX;
            float selfDz = obs.Self.Position.Z - centerZ;
            float selfR = MathF.Sqrt(selfDx * selfDx + selfDz * selfDz);
            float hardFloor = MathF.Max(obs.Match.SafeRingRadius + 24f, grandstandFloor);

            if (lof.HasHazard)
            {
                (float ex, float ez) = BotTacticalQueries.EnsureOutsideSafeRing(
                    in obs,
                    obs.Self.Position.X + lof.EscapeDirX * 28f,
                    obs.Self.Position.Z + lof.EscapeDirZ * 28f,
                    minOuterMargin);
                if (!obs.World.IsPointBlocked(ex, ez, pad))
                {
                    gx = ex;
                    gz = ez;
                }
            }
            else if (lof.ShouldYield)
            {
                float yieldThrottle = 0f;
                float yieldSteer = 0f;
                bool yieldBrake = false;
                ApplyNeutralFloorGuard(in obs, hardFloor, gx, gz, allowBrake: false, ref yieldThrottle, ref yieldSteer, ref yieldBrake);
                return new BotDecision(
                    Throttle: yieldThrottle,
                    Steer: yieldSteer,
                    AimWorldX: centerX,
                    AimWorldZ: centerZ,
                    Fire: false,
                    Brake: false,
                    AimWorldY: centerY,
                    ExtraSpreadRad: 0.035f,
                    FireGroupMask: 0);
            }

            (float wpX, float wpZ) = BotTacticalQueries.ComputeTangentialPerimeterWaypoint(
                in obs,
                gx,
                gz,
                minOuterMarginM: minOuterMargin,
                lookaheadM: 28f);

            if ((!lof.HasHazard && selfR < hardFloor + 16f) || selfR < hardFloor + 6f)
            {
                (wpX, wpZ) = ComputeUnblockedOutwardWaypoint(in obs, selfDx, selfDz, selfR, minOuterMargin + 4f);
            }

            var steering = _nav.SteerTowardGoal(
                in obs,
                wpX,
                wpZ,
                hasCombatTarget: false,
                aimX: centerX,
                aimZ: centerZ,
                slowApproach: false);

            float throttle = steering.Throttle;
            float steer = steering.Steer;
            bool brake = false;
            ApplyNeutralFloorGuard(in obs, hardFloor, wpX, wpZ, allowBrake: false, ref throttle, ref steer, ref brake);

            float vert = ComputeNeutralVerticalThrottle(in obs, hardFloor, throttle, steer, brake, steering.VerticalThrottle);

            return new BotDecision(
                Throttle: throttle,
                Steer: steer,
                AimWorldX: centerX,
                AimWorldZ: centerZ,
                Fire: false,
                Brake: false,
                AimWorldY: centerY,
                VerticalThrottle: vert,
                ExtraSpreadRad: 0.035f,
                FireGroupMask: 0);
        }

        private BotDecision DecideNeutralPatron(in BotObservation obs, in BotSpectatorContext ctx)
        {
            float centerX = obs.Match.SafeRingCenterX;
            float centerZ = obs.Match.SafeRingCenterZ;
            float centerY = obs.World.SampleTerrainHeight(centerX, centerZ) + 2.5f;
            float hardFloor = obs.Match.SafeRingRadius + 24f;
            float selfDx = obs.Self.Position.X - centerX;
            float selfDz = obs.Self.Position.Z - centerZ;
            float selfR = MathF.Sqrt(selfDx * selfDx + selfDz * selfDz);

            bool needsPerch = !_hasPerch || MathF.Abs(obs.Match.SafeRingRadius - _perchSafeRadius) >= 10f;
            if (needsPerch && (ctx.AllowHeavyReplan || !_hasPerch))
            {
                float sectorAngle = MathF.Atan2(
                    ctx.PerimeterSlotZ - centerZ,
                    ctx.PerimeterSlotX - centerX);
                if (BotTacticalQueries.TryFindOverwatchPerch(in obs, sectorAngle, out float px, out float pz))
                {
                    _perchX = px;
                    _perchZ = pz;
                }
                else
                {
                    (_perchX, _perchZ) = BotTacticalQueries.EnsureOutsideSafeRing(
                        in obs,
                        ctx.PerimeterSlotX,
                        ctx.PerimeterSlotZ,
                        minOuterMarginM: 28f);
                }
                _perchSafeRadius = obs.Match.SafeRingRadius;
                _hasPerch = true;
                _perchTransitTime = 0f;
            }

            (_perchX, _perchZ) = BotTacticalQueries.EnsureOutsideSafeRing(
                in obs,
                _perchX,
                _perchZ,
                minOuterMarginM: 25f);

            var lof = BotTacticalQueries.ComputeLineOfFireAvoidance(in obs, _perchX, _perchZ);
            if (lof.HasHazard)
            {
                float pad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 1.4f;
                (float ex, float ez) = BotTacticalQueries.EnsureOutsideSafeRing(
                    in obs,
                    obs.Self.Position.X + lof.EscapeDirX * 24f,
                    obs.Self.Position.Z + lof.EscapeDirZ * 24f,
                    minOuterMarginM: 28f);
                if (!obs.World.IsPointBlocked(ex, ez, pad))
                {
                    _perchX = ex;
                    _perchZ = ez;
                }
            }

            float dx = _perchX - obs.Self.Position.X;
            float dz = _perchZ - obs.Self.Position.Z;
            float distSq = dx * dx + dz * dz;
            bool atPerch = distSq <= 2.4f * 2.4f;
            bool timedOut = _perchTransitTime >= 9.5f || (_perchTransitTime >= 6.5f && _nav.IsRecovering);

            bool clearingOutward = ctx.Stance == SpectatorStance.Cleared && !ctx.AssignedTargetContenderId.HasValue;
            if (!clearingOutward && selfR < hardFloor && timedOut)
            {
                float outX = selfR > 1e-3f ? selfDx / selfR : MathF.Sin(obs.Self.Yaw);
                float outZ = selfR > 1e-3f ? selfDz / selfR : MathF.Cos(obs.Self.Yaw);
                (_perchX, _perchZ) = BotTacticalQueries.EnsureOutsideSafeRing(
                    in obs,
                    obs.Self.Position.X + outX * 28f,
                    obs.Self.Position.Z + outZ * 28f,
                    minOuterMarginM: 28f);
                _perchTransitTime = 0f;
            }
            else if (!clearingOutward && selfR >= hardFloor && !lof.HasHazard && (atPerch || timedOut))
            {
                if (!atPerch)
                {
                    // Never freeze _perch inside hardFloor; clamp radially outward if needed
                    (_perchX, _perchZ) = BotTacticalQueries.EnsureOutsideSafeRing(
                        in obs,
                        obs.Self.Position.X,
                        obs.Self.Position.Z,
                        minOuterMarginM: 25f);
                }
                _perchTransitTime = 0f;
                float desiredYaw = MathF.Atan2(centerX - obs.Self.Position.X, centerZ - obs.Self.Position.Z);
                float yawErr = MatchRules.NormalizeAngle(desiredYaw - obs.Self.Yaw);
                bool snapAim = MathF.Abs(yawErr) <= 0.22f || obs.Self.Chassis.Mobility == MobilityKind.Wheeled || obs.Self.Chassis.IsVtol;
                float settleThrottle = 0f;
                float settleSteer = snapAim ? 0f : -Math.Clamp(yawErr * 1.1f, -0.55f, 0.55f);
                bool settleBrake = snapAim;
                ApplyNeutralFloorGuard(in obs, hardFloor, _perchX, _perchZ, allowBrake: true, ref settleThrottle, ref settleSteer, ref settleBrake);
                return new BotDecision(
                    Throttle: settleThrottle,
                    Steer: settleSteer,
                    AimWorldX: centerX,
                    AimWorldZ: centerZ,
                    Fire: false,
                    Brake: settleBrake,
                    AimWorldY: centerY,
                    ExtraSpreadRad: 0.015f,
                    FireGroupMask: 0);
            }

            if (lof.ShouldYield && !lof.HasHazard)
            {
                float yieldThrottle = 0f;
                float yieldSteer = 0f;
                bool yieldBrake = false;
                ApplyNeutralFloorGuard(in obs, hardFloor, _perchX, _perchZ, allowBrake: true, ref yieldThrottle, ref yieldSteer, ref yieldBrake);
                return new BotDecision(
                    Throttle: yieldThrottle,
                    Steer: yieldSteer,
                    AimWorldX: centerX,
                    AimWorldZ: centerZ,
                    Fire: false,
                    Brake: yieldBrake,
                    AimWorldY: centerY,
                    ExtraSpreadRad: 0.015f,
                    FireGroupMask: 0);
            }

            float wpX;
            float wpZ;
            if ((clearingOutward || selfR < hardFloor + 10f) && !lof.HasHazard)
            {
                (wpX, wpZ) = ComputeUnblockedOutwardWaypoint(in obs, selfDx, selfDz, selfR, clearingOutward ? 32f : 30f);
            }
            else
            {
                (wpX, wpZ) = BotTacticalQueries.ComputeTangentialPerimeterWaypoint(
                    in obs,
                    _perchX,
                    _perchZ,
                    minOuterMarginM: 28f);
            }

            _perchTransitTime += MathF.Max(1f / 120f, obs.Match.Dt);
            var steering = _nav.SteerTowardGoal(
                in obs,
                wpX,
                wpZ,
                hasCombatTarget: false,
                aimX: centerX,
                aimZ: centerZ,
                slowApproach: selfR >= hardFloor && distSq < 18f * 18f);

            float throttle = steering.Throttle;
            float steer = steering.Steer;
            bool brake = false;
            ApplyNeutralFloorGuard(in obs, hardFloor, wpX, wpZ, allowBrake: true, ref throttle, ref steer, ref brake);

            float vert = ComputeNeutralVerticalThrottle(in obs, hardFloor, throttle, steer, brake, steering.VerticalThrottle);

            return new BotDecision(
                Throttle: throttle,
                Steer: steer,
                AimWorldX: centerX,
                AimWorldZ: centerZ,
                Fire: false,
                Brake: brake,
                AimWorldY: centerY,
                VerticalThrottle: vert,
                ExtraSpreadRad: 0.015f,
                FireGroupMask: 0);
        }

        private BotDecision DecideNeutralExemplar(in BotObservation obs, in BotSpectatorContext ctx)
        {
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float centerX = obs.Match.SafeRingCenterX;
            float centerZ = obs.Match.SafeRingCenterZ;
            bool clearingOutward = ctx.Stance == SpectatorStance.Cleared && !ctx.AssignedTargetContenderId.HasValue;
            bool endgameOuterHold = obs.Match.SafeRingRadius < 180f || clearingOutward;
            float hardFloor = obs.Match.SafeRingRadius + 24f;
            float selfDx = selfX - centerX;
            float selfDz = selfZ - centerZ;
            float selfR = MathF.Sqrt(selfDx * selfDx + selfDz * selfDz);
            bool pre180EntryGuard = !endgameOuterHold && obs.Match.SafeRingRadius < 200f && selfR >= hardFloor - 2f;

            // Ruling #17 Fork 1 Option A: proactive occluded stalking toward contested drops/pods & recent gunfire
            bool ringShifted = MathF.Abs(obs.Match.SafeRingRadius - _perchSafeRadius) >= 10f;
            if (endgameOuterHold && _hasAmbushSpot && !IsOutsideRadius(_perchX, _perchZ, centerX, centerZ, hardFloor))
            {
                (_perchX, _perchZ) = BotTacticalQueries.EnsureOutsideSafeRing(in obs, _perchX, _perchZ, minOuterMarginM: 26f);
                _ambushSpot = _ambushSpot with { HoldX = _perchX, HoldZ = _perchZ };
                _ambushSpotVerified = false;
            }
            if (ctx.AllowHeavyReplan && (!_hasAmbushSpot || ringShifted || _ambushReplanTimer <= 0f))
            {
                bool foundHotInterest = TrySelectExemplarAmbushInterest(in obs, in ctx, out Vector3 interestPos);
                bool interestMoved = !_hasAmbushInterest ||
                                     Vector3.DistanceSquared(interestPos, _ambushInterestPos) > 45f * 45f;

                // Only treat the current ambush perch as already well-positioned if it came from a
                // verified TryFindStealthAmbushSpot plan, is close to the new interest, remains
                // genuinely concealed at Hold, and preserves a clear firing lane from Peek.
                bool alreadyWellPositioned = false;
                if (_hasAmbushSpot && _ambushSpotVerified && !ringShifted && foundHotInterest && interestMoved &&
                    (!endgameOuterHold || IsOutsideRadius(_ambushSpot.HoldX, _ambushSpot.HoldZ, centerX, centerZ, hardFloor)))
                {
                    float hdx = _ambushSpot.HoldX - interestPos.X;
                    float hdz = _ambushSpot.HoldZ - interestPos.Z;
                    if (hdx * hdx + hdz * hdz <= 115f * 115f)
                    {
                        float holdGroundY = obs.World.SampleTerrainHeight(_ambushSpot.HoldX, _ambushSpot.HoldZ);
                        float peekGroundY = obs.World.SampleTerrainHeight(_ambushSpot.PeekX, _ambushSpot.PeekZ);
                        float holdEyeY = MatchRules.GetObserverEyeY(
                            holdGroundY + MatchRules.GetRideHeight(obs.Self.Chassis),
                            obs.Self.Chassis);
                        float peekEyeOffset = Math.Clamp(
                            MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis) -
                                obs.World.SampleTerrainHeight(selfX, selfZ),
                            1.6f,
                            6.0f);
                        float peekEyeY = peekGroundY + peekEyeOffset;
                        bool holdConcealed = !obs.World.HasLineOfSight(
                            _ambushSpot.HoldX, holdEyeY, _ambushSpot.HoldZ,
                            interestPos.X, interestPos.Y, interestPos.Z);
                        bool peekHasLane = obs.World.HasLineOfSight(
                            _ambushSpot.PeekX, peekEyeY, _ambushSpot.PeekZ,
                            interestPos.X, interestPos.Y, interestPos.Z);
                        alreadyWellPositioned = holdConcealed && peekHasLane;
                        if (alreadyWellPositioned)
                        {
                            _ambushSpot = _ambushSpot with { LaneAimX = interestPos.X, LaneAimZ = interestPos.Z };
                            _ambushInterestPos = interestPos;
                            _hasAmbushInterest = true;
                        }
                    }
                }

                if (!_hasAmbushSpot || ringShifted || (foundHotInterest && (interestMoved || !_ambushSpotVerified) && !alreadyWellPositioned))
                {
                    if (BotTacticalQueries.TryFindStealthAmbushSpot(
                        in obs,
                        interestPos,
                        preferredAmbushRange: 68f,
                        out StealthAmbushSpot spot) &&
                        (!endgameOuterHold || IsOutsideRadius(spot.HoldX, spot.HoldZ, centerX, centerZ, hardFloor)))
                    {
                        _ambushSpot = spot;
                        _hasAmbushSpot = true;
                        _ambushSpotVerified = true;
                        _perchX = spot.HoldX;
                        _perchZ = spot.HoldZ;
                        _perchSafeRadius = obs.Match.SafeRingRadius;
                        _ambushInterestPos = interestPos;
                        _hasAmbushInterest = true;
                        _perchTransitTime = 0f;
                    }
                    else if (!_hasAmbushSpot || ringShifted || (endgameOuterHold && !IsOutsideRadius(_perchX, _perchZ, centerX, centerZ, hardFloor)))
                    {
                        SelectExemplarFallbackCoverHold(in obs, in ctx, out _perchX, out _perchZ);
                        if (endgameOuterHold)
                        {
                            (_perchX, _perchZ) = BotTacticalQueries.EnsureOutsideSafeRing(
                                in obs, _perchX, _perchZ, minOuterMarginM: 26f);
                        }
                        _ambushSpot = new StealthAmbushSpot(
                            _perchX, _perchZ, _perchX, _perchZ, interestPos.X, interestPos.Z, 0f);
                        _hasAmbushSpot = true;
                        _ambushSpotVerified = false;
                        _perchSafeRadius = obs.Match.SafeRingRadius;
                        _ambushInterestPos = interestPos;
                        _hasAmbushInterest = true;
                        _perchTransitTime = 0f;
                    }
                }
                _ambushReplanTimer = 1.0f;
            }

            float goalX = _hasAmbushSpot ? _perchX : ctx.PerimeterSlotX;
            float goalZ = _hasAmbushSpot ? _perchZ : ctx.PerimeterSlotZ;
            if (endgameOuterHold)
            {
                (goalX, goalZ) = BotTacticalQueries.EnsureOutsideSafeRing(in obs, goalX, goalZ, minOuterMarginM: 26f);
            }
            float laneAimX = _hasAmbushSpot ? _ambushSpot.LaneAimX : centerX;
            float laneAimZ = _hasAmbushSpot ? _ambushSpot.LaneAimZ : centerZ;
            float laneAimY = obs.World.SampleTerrainHeight(laneAimX, laneAimZ) + 2.2f;

            var lof = BotTacticalQueries.ComputeLineOfFireAvoidance(in obs, goalX, goalZ);
            bool canSettleAtOuterFloor = !clearingOutward && (!endgameOuterHold || selfR >= hardFloor);
            if (canSettleAtOuterFloor && !lof.HasHazard && (goalX - selfX) * (goalX - selfX) + (goalZ - selfZ) * (goalZ - selfZ) <= 2.4f * 2.4f)
            {
                _perchTransitTime = 0f;
                float desiredYaw = MathF.Atan2(laneAimX - selfX, laneAimZ - selfZ);
                float yawErr = MatchRules.NormalizeAngle(desiredYaw - obs.Self.Yaw);
                bool snapAim = MathF.Abs(yawErr) <= 0.22f || obs.Self.Chassis.Mobility == MobilityKind.Wheeled || obs.Self.Chassis.IsVtol;
                float settleThrottle = 0f;
                float settleSteer = snapAim ? 0f : -Math.Clamp(yawErr * 1.1f, -0.55f, 0.55f);
                bool settleBrake = snapAim;
                if (endgameOuterHold)
                {
                    ApplyNeutralFloorGuard(in obs, hardFloor, goalX, goalZ, allowBrake: true, ref settleThrottle, ref settleSteer, ref settleBrake);
                }
                return new BotDecision(
                    Throttle: settleThrottle,
                    Steer: settleSteer,
                    AimWorldX: laneAimX,
                    AimWorldZ: laneAimZ,
                    Fire: false,
                    Brake: settleBrake,
                    AimWorldY: laneAimY,
                    ExtraSpreadRad: 0.002f,
                    FireGroupMask: 0);
            }

            float dx = goalX - selfX;
            float dz = goalZ - selfZ;
            float distSq = dx * dx + dz * dz;
            bool timedOut = _perchTransitTime >= 9.5f || (_perchTransitTime >= 6.5f && _nav.IsRecovering);

            if (endgameOuterHold && selfR < hardFloor && timedOut)
            {
                float outX = selfR > 1e-3f ? selfDx / selfR : MathF.Sin(obs.Self.Yaw);
                float outZ = selfR > 1e-3f ? selfDz / selfR : MathF.Cos(obs.Self.Yaw);
                (_perchX, _perchZ) = BotTacticalQueries.EnsureOutsideSafeRing(
                    in obs, selfX + outX * 28f, selfZ + outZ * 28f, minOuterMarginM: 28f);
                _ambushSpot = _ambushSpot with { HoldX = _perchX, HoldZ = _perchZ };
                _ambushSpotVerified = false;
                _perchTransitTime = 0f;
                goalX = _perchX;
                goalZ = _perchZ;
                dx = goalX - selfX;
                dz = goalZ - selfZ;
                distSq = dx * dx + dz * dz;
            }
            else if (canSettleAtOuterFloor && !lof.HasHazard && timedOut)
            {
                if (distSq > 2.4f * 2.4f)
                {
                    if (endgameOuterHold)
                    {
                        (_perchX, _perchZ) = BotTacticalQueries.EnsureOutsideSafeRing(in obs, selfX, selfZ, minOuterMarginM: 25f);
                    }
                    else
                    {
                        _perchX = selfX;
                        _perchZ = selfZ;
                    }
                    _ambushSpot = _ambushSpot with { HoldX = _perchX, HoldZ = _perchZ };
                    _ambushSpotVerified = false;
                }
                _perchTransitTime = 0f;
                float desiredYaw = MathF.Atan2(laneAimX - selfX, laneAimZ - selfZ);
                float yawErr = MatchRules.NormalizeAngle(desiredYaw - obs.Self.Yaw);
                bool snapAim = MathF.Abs(yawErr) <= 0.22f || obs.Self.Chassis.Mobility == MobilityKind.Wheeled || obs.Self.Chassis.IsVtol;
                float settleThrottle = 0f;
                float settleSteer = snapAim ? 0f : -Math.Clamp(yawErr * 1.1f, -0.55f, 0.55f);
                bool settleBrake = snapAim;
                if (endgameOuterHold)
                {
                    ApplyNeutralFloorGuard(in obs, hardFloor, goalX, goalZ, allowBrake: true, ref settleThrottle, ref settleSteer, ref settleBrake);
                }
                return new BotDecision(
                    Throttle: settleThrottle,
                    Steer: settleSteer,
                    AimWorldX: laneAimX,
                    AimWorldZ: laneAimZ,
                    Fire: false,
                    Brake: settleBrake,
                    AimWorldY: laneAimY,
                    ExtraSpreadRad: 0.002f,
                    FireGroupMask: 0);
            }

            if (lof.ShouldYield && !lof.HasHazard)
            {
                float yieldThrottle = 0f;
                float yieldSteer = 0f;
                bool yieldBrake = false;
                if (endgameOuterHold)
                {
                    ApplyNeutralFloorGuard(in obs, hardFloor, goalX, goalZ, allowBrake: true, ref yieldThrottle, ref yieldSteer, ref yieldBrake);
                }
                return new BotDecision(
                    Throttle: yieldThrottle,
                    Steer: yieldSteer,
                    AimWorldX: laneAimX,
                    AimWorldZ: laneAimZ,
                    Fire: false,
                    Brake: yieldBrake,
                    AimWorldY: laneAimY,
                    ExtraSpreadRad: 0.002f,
                    FireGroupMask: 0);
            }

            float transitX = goalX;
            float transitZ = goalZ;
            if (lof.HasHazard)
            {
                float pad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 1.4f;
                float ex = selfX + lof.EscapeDirX * 24f;
                float ez = selfZ + lof.EscapeDirZ * 24f;
                if (endgameOuterHold)
                {
                    (ex, ez) = BotTacticalQueries.EnsureOutsideSafeRing(in obs, ex, ez, minOuterMarginM: 28f);
                }
                if (!obs.World.IsPointBlocked(ex, ez, pad))
                {
                    transitX = ex;
                    transitZ = ez;
                }
            }

            float wpX;
            float wpZ;
            if ((clearingOutward || (endgameOuterHold && selfR < hardFloor + 6f)) && !lof.HasHazard)
            {
                (wpX, wpZ) = ComputeUnblockedOutwardWaypoint(in obs, selfDx, selfDz, selfR, clearingOutward ? 32f : 28f);
            }
            else
            {
                (wpX, wpZ, _) = BotTacticalQueries.SelectOccludedApproachWaypoint(
                    in obs,
                    transitX,
                    transitZ,
                    lookaheadM: 30f);
                if (endgameOuterHold)
                {
                    (wpX, wpZ) = BotTacticalQueries.ComputeTangentialPerimeterWaypoint(
                        in obs,
                        wpX,
                        wpZ,
                        minOuterMarginM: 28f);
                }
            }

            _perchTransitTime += MathF.Max(1f / 120f, obs.Match.Dt);

            var steering = _nav.SteerTowardGoal(
                in obs,
                wpX,
                wpZ,
                hasCombatTarget: false,
                aimX: laneAimX,
                aimZ: laneAimZ,
                slowApproach: (!endgameOuterHold || selfR >= hardFloor) && distSq < 18f * 18f);

            float throttle = steering.Throttle;
            float steer = steering.Steer;
            bool brake = false;
            if (endgameOuterHold || pre180EntryGuard)
            {
                ApplyNeutralFloorGuard(in obs, hardFloor, wpX, wpZ, allowBrake: true, ref throttle, ref steer, ref brake);
            }

            float vert = ComputeNeutralVerticalThrottle(
                in obs,
                (endgameOuterHold || pre180EntryGuard) ? hardFloor : 0f,
                throttle,
                steer,
                brake,
                steering.VerticalThrottle);

            return new BotDecision(
                Throttle: throttle,
                Steer: steer,
                AimWorldX: laneAimX,
                AimWorldZ: laneAimZ,
                Fire: false,
                Brake: brake,
                AimWorldY: laneAimY,
                VerticalThrottle: vert,
                ExtraSpreadRad: 0.002f,
                FireGroupMask: 0);
        }

        private static readonly float[] OutwardAzimuthSteps =
        {
            0.16f, -0.16f, 0.34f, -0.34f, 0.56f, -0.56f, 0.85f, -0.85f, 1.18f, -1.18f
        };

        private static (float X, float Z) ComputeUnblockedOutwardWaypoint(
            in BotObservation obs,
            float selfDx,
            float selfDz,
            float selfR,
            float minOuterMarginM)
        {
            float outX = selfR > 1e-3f ? selfDx / selfR : MathF.Sin(obs.Self.Yaw);
            float outZ = selfR > 1e-3f ? selfDz / selfR : MathF.Cos(obs.Self.Yaw);
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            (float wx, float wz) = BotTacticalQueries.EnsureOutsideSafeRing(
                in obs, selfX + outX * 26f, selfZ + outZ * 26f, minOuterMarginM);
            float pad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 1.4f;
            bool nearBlocked = obs.World.IsPointBlocked(selfX + outX * 8f, selfZ + outZ * 8f, pad) ||
                               obs.World.IsPointBlocked(selfX + outX * 15f, selfZ + outZ * 15f, pad);
            if (!nearBlocked && !obs.World.IsPointBlocked(wx, wz, pad))
            {
                return (wx, wz);
            }

            float maxBound = MathF.Max(40f, obs.Match.ArenaHalfExtent - 18f);
            float cx = obs.Match.SafeRingCenterX;
            float cz = obs.Match.SafeRingCenterZ;
            float baseAng = MathF.Atan2(outZ, outX);
            float targetR = MathF.Max(selfR + 18f, obs.Match.SafeRingRadius + minOuterMarginM);
            float fallbackX = wx;
            float fallbackZ = wz;
            bool hasFallback = !obs.World.IsPointBlocked(wx, wz, pad);

            for (int rStep = 0; rStep <= 2; rStep++)
            {
                float r = targetR + rStep * 14f;
                for (int a = 0; a < OutwardAzimuthSteps.Length; a++)
                {
                    float ang = baseAng + OutwardAzimuthSteps[a];
                    float tx = Math.Clamp(cx + MathF.Cos(ang) * r, -maxBound, maxBound);
                    float tz = Math.Clamp(cz + MathF.Sin(ang) * r, -maxBound, maxBound);
                    if (obs.World.IsPointBlocked(tx, tz, pad))
                    {
                        continue;
                    }
                    if (!hasFallback)
                    {
                        fallbackX = tx;
                        fallbackZ = tz;
                        hasFallback = true;
                    }

                    float toTx = tx - selfX;
                    float toTz = tz - selfZ;
                    float toTLen = MathF.Sqrt(toTx * toTx + toTz * toTz);
                    if (toTLen > 1e-3f)
                    {
                        float dirX = toTx / toTLen;
                        float dirZ = toTz / toTLen;
                        if (!obs.World.IsPointBlocked(selfX + dirX * 8f, selfZ + dirZ * 8f, pad) &&
                            !obs.World.IsPointBlocked(selfX + dirX * MathF.Min(15f, toTLen * 0.6f), selfZ + dirZ * MathF.Min(15f, toTLen * 0.6f), pad))
                        {
                            return (tx, tz);
                        }
                    }
                }
            }
            return (fallbackX, fallbackZ);
        }

        private static bool IsOutsideRadius(float x, float z, float centerX, float centerZ, float minRadius)
        {
            float dx = x - centerX;
            float dz = z - centerZ;
            return dx * dx + dz * dz >= minRadius * minRadius;
        }

        private static void ApplyNeutralFloorGuard(
            in BotObservation obs,
            float hardFloor,
            float wpX,
            float wpZ,
            bool allowBrake,
            ref float throttle,
            ref float steer,
            ref bool brake)
        {
            float centerX = obs.Match.SafeRingCenterX;
            float centerZ = obs.Match.SafeRingCenterZ;
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float selfDx = selfX - centerX;
            float selfDz = selfZ - centerZ;
            float selfR = MathF.Sqrt(selfDx * selfDx + selfDz * selfDz);
            float outX = selfR > 1e-3f ? selfDx / selfR : MathF.Sin(obs.Self.Yaw);
            float outZ = selfR > 1e-3f ? selfDz / selfR : MathF.Cos(obs.Self.Yaw);

            float inwardVel = -(obs.Self.Velocity.X * outX + obs.Self.Velocity.Z * outZ);
            float inwardSpeed = MathF.Max(0f, inwardVel);
            bool isWalker = obs.Self.Chassis.Mobility == MobilityKind.Walker;
            float lookaheadTime = 0.75f;
            float accelDenom = 7.5f;
            float stopMargin = allowBrake ? 28f : 36f;
            float throttleBand = allowBrake ? 16f : 26f;
            float stopDistance = inwardSpeed * lookaheadTime + (inwardSpeed * inwardSpeed) / accelDenom;
            bool momentumThreatensFloor = inwardVel > 0.95f && (selfR - stopDistance) < hardFloor + stopMargin;
            bool insideFloorDriftingIn = selfR < hardFloor + 6f && inwardVel > 0.25f;
            bool effectiveBrake = allowBrake && !isWalker;

            if (obs.Self.Chassis.IsVtol)
            {
                float fwdX = MathF.Sin(obs.Self.Yaw);
                float fwdZ = MathF.Cos(obs.Self.Yaw);
                float rightX = -fwdZ;
                float rightZ = fwdX;
                if (momentumThreatensFloor || insideFloorDriftingIn || selfR < hardFloor)
                {
                    throttle = Math.Clamp(outX * fwdX + outZ * fwdZ, -1f, 1f);
                    steer = Math.Clamp(outX * rightX + outZ * rightZ, -1f, 1f);
                    brake = false;
                    return;
                }
                if (selfR < hardFloor + 12f)
                {
                    float cmdWorldX = fwdX * throttle + rightX * steer;
                    float cmdWorldZ = fwdZ * throttle + rightZ * steer;
                    float cmdOut = cmdWorldX * outX + cmdWorldZ * outZ;
                    if (cmdOut < -0.05f)
                    {
                        cmdWorldX -= outX * cmdOut;
                        cmdWorldZ -= outZ * cmdOut;
                        throttle = Math.Clamp(cmdWorldX * fwdX + cmdWorldZ * fwdZ, -1f, 1f);
                        steer = Math.Clamp(cmdWorldX * rightX + cmdWorldZ * rightZ, -1f, 1f);
                    }
                }
                return;
            }

            float pad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 1.4f;
            float wpDx = wpX - selfX;
            float wpDz = wpZ - selfZ;
            float wpDistSq = wpDx * wpDx + wpDz * wpDz;
            float wpOutDot = wpDistSq > 1e-4f ? (wpDx * outX + wpDz * outZ) / MathF.Sqrt(wpDistSq) : 0f;
            float wpR2 = (wpX - centerX) * (wpX - centerX) + (wpZ - centerZ) * (wpZ - centerZ);
            bool wpIsOutward = wpR2 >= (selfR + 2f) * (selfR + 2f) && wpOutDot >= (selfR < hardFloor ? 0.48f : 0.15f);
            float recYaw = wpIsOutward
                ? MathF.Atan2(wpDx, wpDz)
                : MathF.Atan2(outX, outZ);
            bool outBlockedAhead = selfR < hardFloor + 16f && obs.World.IsPointBlocked(selfX + outX * 8f, selfZ + outZ * 8f, pad);
            float routeWpX = wpX;
            float routeWpZ = wpZ;
            bool hasRouteDetour = selfR < hardFloor + 16f && obs.World.TryGetRouteWaypoint(wpX, wpZ, out routeWpX, out routeWpZ);
            float routeDx = routeWpX - selfX;
            float routeDz = routeWpZ - selfZ;
            float routeDistSq = routeDx * routeDx + routeDz * routeDz;
            bool usedOutwardRoute = false;
            if (hasRouteDetour && routeDistSq > 1f)
            {
                float routeOutDot = (routeDx * outX + routeDz * outZ) / MathF.Sqrt(routeDistSq);
                if (routeOutDot >= (outBlockedAhead ? 0.0f : 0.05f))
                {
                    recYaw = MathF.Atan2(routeDx, routeDz);
                    usedOutwardRoute = true;
                }
            }
            if (!usedOutwardRoute && outBlockedAhead && wpDistSq > 1f && wpOutDot >= 0.0f)
            {
                recYaw = MathF.Atan2(wpDx, wpDz);
            }

            float fwdDotOut = MathF.Sin(obs.Self.Yaw) * outX + MathF.Cos(obs.Self.Yaw) * outZ;

            if (momentumThreatensFloor || insideFloorDriftingIn)
            {
                float yawErr = MatchRules.NormalizeAngle(recYaw - obs.Self.Yaw);
                steer = -Math.Clamp(yawErr * 1.95f, -1f, 1f);
                bool canDriveOutwardNow =
                    inwardVel <= 2.0f &&
                    ((!outBlockedAhead && fwdDotOut >= 0.55f) ||
                     ((outBlockedAhead || hasRouteDetour) && fwdDotOut >= 0.10f && MathF.Abs(yawErr) < 0.75f));
                if (canDriveOutwardNow)
                {
                    throttle = 1.0f;
                    brake = false;
                }
                else
                {
                    // Walkers use throttle=0 + brake=false (isStoppingToIdle: velGain=13..68f, 1.25x accel)
                    // instead of throttle=-1 (isBrakingOrReversing: 5.2f). Wheeled/Tracked use Brake=true
                    // across all approach angles without dropping out past fwdDotOut=-0.45f.
                    throttle = 0f;
                    brake = effectiveBrake;
                    if (obs.Self.Chassis.Mobility == MobilityKind.Wheeled && brake && obs.Self.Speed > 1.0f)
                    {
                        steer = 0f;
                    }
                }
                return;
            }

            if (selfR < hardFloor + 5f)
            {
                float moveDotOut = throttle * fwdDotOut;
                bool edgeGuard = selfR < hardFloor + 4f && (inwardVel > 0.05f || moveDotOut < 0.15f);
                if (!edgeGuard && moveDotOut >= -0.02f && (!outBlockedAhead || fwdDotOut < 0.40f))
                {
                    // Allow _nav detours around buildings/cliffs as long as throttle does not push inward;
                    // boost outward recovery when facing mostly outward.
                    if (fwdDotOut >= 0.45f && !outBlockedAhead)
                    {
                        throttle = MathF.Max(throttle, 0.85f);
                        brake = false;
                    }
                    else if (throttle > 0.05f && fwdDotOut >= 0.05f)
                    {
                        throttle = MathF.Max(throttle, 0.45f);
                        brake = false;
                    }
                }
                else
                {
                    float yawErr = MatchRules.NormalizeAngle(recYaw - obs.Self.Yaw);
                    steer = -Math.Clamp(yawErr * 1.95f, -1f, 1f);
                    bool alignedDetour = (outBlockedAhead || hasRouteDetour) &&
                                         MathF.Abs(yawErr) < 0.70f &&
                                         (fwdDotOut >= 0.08f || (inwardVel <= 0.20f && fwdDotOut >= 0.0f));
                    if ((!outBlockedAhead && fwdDotOut >= 0.35f) || alignedDetour)
                    {
                        throttle = MathF.Max(throttle, 0.85f);
                        brake = false;
                    }
                    else
                    {
                        throttle = 0f;
                        brake = effectiveBrake && inwardVel > 0.15f;
                        if (obs.Self.Chassis.Mobility == MobilityKind.Wheeled && brake && obs.Self.Speed > 1.0f)
                        {
                            steer = 0f;
                        }
                    }
                }
                return;
            }

            if (selfR < hardFloor + throttleBand)
            {
                float moveDotOut = throttle * fwdDotOut;
                if (moveDotOut < -0.05f)
                {
                    throttle = 0f;
                    if (selfR < hardFloor + 12f && obs.Self.Chassis.Mobility != MobilityKind.Wheeled)
                    {
                        float yawErr = MatchRules.NormalizeAngle(recYaw - obs.Self.Yaw);
                        steer = -Math.Clamp(yawErr * 1.95f, -1f, 1f);
                    }
                }
            }
        }

        private static bool TrySelectExemplarAmbushInterest(
            in BotObservation obs,
            in BotSpectatorContext ctx,
            out Vector3 interestPos)
        {
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float centerX = obs.Match.SafeRingCenterX;
            float centerZ = obs.Match.SafeRingCenterZ;

            float minBandR = obs.Match.SafeRingRadius < 180f
                ? obs.Match.SafeRingRadius + 24f
                : MathF.Max(140f, obs.Match.SafeRingRadius * 0.40f);
            float maxBandR = MathF.Min(MathF.Max(60f, obs.Match.ArenaHalfExtent - 18f), obs.Match.SafeRingRadius + 80f);
            float minBandSq = minBandR * minBandR;
            float maxBandSq = maxBandR * maxBandR;
            const float maxSearchSq = 380f * 380f;

            // Priority 1: Closest active contested/descending orbital pod or contested ground drop in allowed band
            float bestDistSq = float.PositiveInfinity;
            bool foundHot = false;
            Vector3 best = Vector3.Zero;

            for (int i = 0; i < obs.VisiblePods.Length; i++)
            {
                ref readonly var pod = ref obs.VisiblePods[i];
                if (!pod.IsContested && pod.PodKind == OrbitalPodKind.Contender)
                {
                    continue;
                }
                float rdx = pod.Position.X - centerX;
                float rdz = pod.Position.Z - centerZ;
                float r2 = rdx * rdx + rdz * rdz;
                if (r2 < minBandSq || r2 > maxBandSq)
                {
                    continue;
                }
                float sdx = pod.Position.X - selfX;
                float sdz = pod.Position.Z - selfZ;
                float d2 = sdx * sdx + sdz * sdz;
                if (d2 <= maxSearchSq && d2 < bestDistSq)
                {
                    bestDistSq = d2;
                    float gy = obs.World.SampleTerrainHeight(pod.Position.X, pod.Position.Z);
                    best = new Vector3(pod.Position.X, gy + 2.4f, pod.Position.Z);
                    foundHot = true;
                }
            }

            for (int i = 0; i < obs.VisibleDrops.Length; i++)
            {
                ref readonly var drop = ref obs.VisibleDrops[i];
                if (!drop.IsContested)
                {
                    continue;
                }
                float rdx = drop.X - centerX;
                float rdz = drop.Z - centerZ;
                float r2 = rdx * rdx + rdz * rdz;
                if (r2 < minBandSq || r2 > maxBandSq)
                {
                    continue;
                }
                float sdx = drop.X - selfX;
                float sdz = drop.Z - selfZ;
                float d2 = sdx * sdx + sdz * sdz;
                if (d2 <= maxSearchSq && d2 < bestDistSq)
                {
                    bestDistSq = d2;
                    best = new Vector3(drop.X, drop.Y + 2.4f, drop.Z);
                    foundHot = true;
                }
            }

            if (foundHot)
            {
                interestPos = best;
                return true;
            }

            // Priority 2: Most recent gunfire ping within [minBandR, maxBandR] and <= 380m from self
            float bestAge = float.PositiveInfinity;
            for (int i = 0; i < obs.GunfirePings.Length; i++)
            {
                ref readonly var ping = ref obs.GunfirePings[i];
                if (ping.AgeSeconds > 6.0f)
                {
                    continue;
                }
                float rdx = ping.X - centerX;
                float rdz = ping.Z - centerZ;
                float r2 = rdx * rdx + rdz * rdz;
                if (r2 < minBandSq || r2 > maxBandSq)
                {
                    continue;
                }
                float sdx = ping.X - selfX;
                float sdz = ping.Z - selfZ;
                if (sdx * sdx + sdz * sdz > maxSearchSq)
                {
                    continue;
                }
                if (ping.AgeSeconds < bestAge)
                {
                    bestAge = ping.AgeSeconds;
                    float gy = obs.World.SampleTerrainHeight(ping.X, ping.Z);
                    best = new Vector3(ping.X, gy + 2.4f, ping.Z);
                    foundHot = true;
                }
            }

            if (foundHot)
            {
                interestPos = best;
                return true;
            }

            // Priority 3: Inward perimeter choke point along the Exemplar's sector
            float sectorAng = MathF.Atan2(ctx.PerimeterSlotZ - centerZ, ctx.PerimeterSlotX - centerX);
            float chokeR = MathF.Max(minBandR, obs.Match.SafeRingRadius * 0.85f);
            float cx = centerX + MathF.Cos(sectorAng) * chokeR;
            float cz = centerZ + MathF.Sin(sectorAng) * chokeR;
            float cy = obs.World.SampleTerrainHeight(cx, cz) + 2.4f;
            interestPos = new Vector3(cx, cy, cz);
            return false;
        }

        private static void SelectExemplarFallbackCoverHold(
            in BotObservation obs,
            in BotSpectatorContext ctx,
            out float holdX,
            out float holdZ)
        {
            float maxBound = MathF.Max(40f, obs.Match.ArenaHalfExtent - 18f);
            float pad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 1.4f;
            float sectorAng = MathF.Atan2(
                ctx.PerimeterSlotZ - obs.Match.SafeRingCenterZ,
                ctx.PerimeterSlotX - obs.Match.SafeRingCenterX);

            holdX = Math.Clamp(ctx.PerimeterSlotX, -maxBound, maxBound);
            holdZ = Math.Clamp(ctx.PerimeterSlotZ, -maxBound, maxBound);
            float bestScore = float.NegativeInfinity;

            ReadOnlySpan<float> azOff = stackalloc float[] { 0f, 0.08f, -0.08f, 0.16f, -0.16f };
            ReadOnlySpan<float> radOff = stackalloc float[] { 24f, 48f };

            for (int a = 0; a < azOff.Length; a++)
            {
                float ang = sectorAng + azOff[a];
                float cosA = MathF.Cos(ang);
                float sinA = MathF.Sin(ang);
                for (int r = 0; r < radOff.Length; r++)
                {
                    float rr = obs.Match.SafeRingRadius + radOff[r];
                    float cx = Math.Clamp(obs.Match.SafeRingCenterX + cosA * rr, -maxBound, maxBound);
                    float cz = Math.Clamp(obs.Match.SafeRingCenterZ + sinA * rr, -maxBound, maxBound);
                    if (obs.World.IsPointBlocked(cx, cz, pad))
                    {
                        continue;
                    }
                    if (obs.World.SampleTerrainNormal(cx, cz).Ny < 0.72f)
                    {
                        continue;
                    }
                    float len = MathF.Sqrt(cx * cx + cz * cz);
                    float inX = len > 1f ? -cx / len : -cosA;
                    float inZ = len > 1f ? -cz / len : -sinA;
                    float hHere = obs.World.SampleTerrainHeight(cx, cz);
                    float hInward = obs.World.SampleTerrainHeight(cx + inX * 22f, cz + inZ * 22f);
                    float reverseSlope = MathF.Max(0f, hInward - hHere) * 3.0f;
                    float lowProfile = -hHere * 0.8f;
                    float latCover = BotTacticalQueries.HasLateralCoverAdjacency(obs.World, cx, cz, inX, inZ, 6f) ? 8.0f : 0f;
                    float score = reverseSlope + lowProfile + latCover;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        holdX = cx;
                        holdZ = cz;
                    }
                }
            }
        }

        private BotDecision DecideCombat(in BotObservation obs, in BotSpectatorContext ctx, float dt)
        {
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            Vector3 eyePos = new(selfX, MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis), selfZ);

            _strafeFlipTimer -= dt;
            if (_strafeFlipTimer <= 0f)
            {
                _strafeSign = -_strafeSign;
                _strafeFlipTimer = _tier == SpectatorTier.Exemplar ? 2.1f : 3.2f;
            }

            // Priority 1: Always check hostile incoming ordnance (60Hz reactive)
            var ordThreat = BotTacticalQueries.AssessOrdnanceThreat(
                in obs,
                threatRadiusM: _tier == SpectatorTier.Exemplar ? 68f : 52f);
            bool dodgingOrdnance = ordThreat.HasThreat &&
                                   ordThreat.Urgency >= (_tier == SpectatorTier.Tourist ? 0.90f : 0.55f);

            // Resolve visible target strictly from FoW-pure obs.VisibleContenders.
            // When assigned a specific contender target, never fall back to firing at bystanders.
            int targetIdx = -1;
            float bestTargetDistSq = float.PositiveInfinity;
            for (int i = 0; i < obs.VisibleContenders.Length; i++)
            {
                ref readonly var c = ref obs.VisibleContenders[i];
                if (ctx.AssignedTargetContenderId.HasValue)
                {
                    if (c.SlotId == ctx.AssignedTargetContenderId.Value)
                    {
                        targetIdx = i;
                        break;
                    }
                    continue;
                }
                float d2 = Vector3.DistanceSquared(obs.Self.Position, c.Position);
                if (d2 < bestTargetDistSq)
                {
                    bestTargetDistSq = d2;
                    targetIdx = i;
                }
            }

            float extraSpread = _tier switch
            {
                SpectatorTier.Tourist => 0.035f,
                SpectatorTier.Patron => 0.015f,
                _ => 0.002f
            };

            if (targetIdx < 0)
            {
                // Occluded / no live LOS: NEVER fire and NEVER leak live target coordinates
                return DecideOccludedCombat(in obs, in ctx, in ordThreat, dodgingOrdnance, extraSpread);
            }

            ref readonly var target = ref obs.VisibleContenders[targetIdx];
            float targetDist = MathF.Sqrt(
                (target.Position.X - selfX) * (target.Position.X - selfX) +
                (target.Position.Z - selfZ) * (target.Position.Z - selfZ));

            // Thermal policy per Weksa tier personality
            float holdRatio;
            float resumeRatio;
            bool killPush;
            switch (_tier)
            {
                case SpectatorTier.Tourist:
                    holdRatio = 0.60f;
                    resumeRatio = 0.34f;
                    killPush = false;
                    break;
                case SpectatorTier.Patron:
                    holdRatio = 0.84f;
                    resumeRatio = 0.56f;
                    killPush = target.CoreHpRatio < 0.25f;
                    break;
                default: // Exemplar
                    holdRatio = 0.90f;
                    resumeRatio = 0.64f;
                    killPush = target.CoreHpRatio < 0.35f;
                    break;
            }

            // Compute preliminary pitch for thermal group evaluation
            Vector3 roughDelta = target.AimPosition - eyePos;
            float roughPitch = MatchRules.ComputeLocalPitchDeg(roughDelta, obs.Self.Rotation);
            WeaponFirePlan firePlan = _thermal.Evaluate(in obs, targetDist, roughPitch, holdRatio, resumeRatio, killPush);

            byte allowedMask = firePlan.FireGroupMask != 0 ? firePlan.FireGroupMask : WeaponGroupRules.AllGroupsMask;
            Vector3 aimPoint = BotBallistics.ComputeDesiredAimPoint(
                in obs,
                target.AimPosition,
                target.Velocity,
                targetDist,
                allowedMask,
                out float aimPitchDeg,
                out bool hasReadyInArc,
                out _);

            if (MathF.Abs(aimPitchDeg - roughPitch) > 4f)
            {
                firePlan = _thermal.Evaluate(in obs, targetDist, aimPitchDeg, holdRatio, resumeRatio, killPush);
            }

            bool allyInLine = BotTacticalQueries.HasAllyInLineOfFire(in obs, eyePos, aimPoint, clearanceM: 2.6f);
            float maxFireRange = MathF.Min(260f, MathF.Max(firePlan.MaxUsableWeaponRange * 1.04f, 160f));
            bool shouldFire = firePlan.AnyWeaponToFire &&
                              hasReadyInArc &&
                              !allyInLine &&
                              targetDist <= maxFireRange;

            // Movement goal selection
            float goalX = _hasCombatGoal ? _combatGoalX : target.Position.X;
            float goalZ = _hasCombatGoal ? _combatGoalZ : target.Position.Z;

            if (dodgingOrdnance)
            {
                goalX = selfX + ordThreat.EscapeX * 26f;
                goalZ = selfZ + ordThreat.EscapeZ * 26f;
                _combatGoalX = goalX;
                _combatGoalZ = goalZ;
                _hasCombatGoal = true;
            }
            else if (obs.Self.Chassis.IsVtol)
            {
                if (ctx.AllowHeavyReplan || !_hasCombatGoal)
                {
                    float dx = selfX - target.Position.X;
                    float dz = selfZ - target.Position.Z;
                    float baseAng = (dx * dx + dz * dz > 1f) ? MathF.Atan2(dz, dx) : obs.Self.Yaw;
                    float orbitAng = baseAng + _strafeSign * 0.65f;
                    float standoff = firePlan.AllUsableWeaponsHot ? 88f : 68f;
                    float maxBound = MathF.Max(40f, obs.Match.ArenaHalfExtent - 20f);
                    goalX = Math.Clamp(target.Position.X + MathF.Cos(orbitAng) * standoff, -maxBound, maxBound);
                    goalZ = Math.Clamp(target.Position.Z + MathF.Sin(orbitAng) * standoff, -maxBound, maxBound);
                    _combatGoalX = goalX;
                    _combatGoalZ = goalZ;
                    _hasCombatGoal = true;
                }
            }
            else if (firePlan.AllUsableWeaponsHot)
            {
                if (_tier == SpectatorTier.Tourist)
                {
                    // Tourists back off when weapons run hot (early thermal-throttle cowardice)
                    float awayX = selfX - target.Position.X;
                    float awayZ = selfZ - target.Position.Z;
                    float awayLen = MathF.Sqrt(awayX * awayX + awayZ * awayZ);
                    if (awayLen > 1f)
                    {
                        goalX = selfX + (awayX / awayLen) * 32f;
                        goalZ = selfZ + (awayZ / awayLen) * 32f;
                        _combatGoalX = goalX;
                        _combatGoalZ = goalZ;
                        _hasCombatGoal = true;
                    }
                }
                else if (ctx.AllowHeavyReplan || !_hasCombatGoal)
                {
                    if (_tier == SpectatorTier.Exemplar && _hasAmbushSpot &&
                        ((_ambushSpot.HoldX - selfX) * (_ambushSpot.HoldX - selfX) +
                         (_ambushSpot.HoldZ - selfZ) * (_ambushSpot.HoldZ - selfZ)) < 26f * 26f)
                    {
                        goalX = _ambushSpot.HoldX;
                        goalZ = _ambushSpot.HoldZ;
                    }
                    else if (BotTacticalQueries.TryFindUrbanCoverPoint(in obs, target.AimPosition, out float cx, out float cz))
                    {
                        goalX = cx;
                        goalZ = cz;
                    }
                    _combatGoalX = goalX;
                    _combatGoalZ = goalZ;
                    _hasCombatGoal = true;
                }
            }
            else if (ctx.AllowHeavyReplan || !_hasCombatGoal)
            {
                if (_tier == SpectatorTier.Exemplar)
                {
                    // Exemplar: ambush corner peek, aggressive close-in flank, or lethal urban peek
                    bool nearAmbushPeek = _hasAmbushSpot &&
                        ((_ambushSpot.PeekX - selfX) * (_ambushSpot.PeekX - selfX) +
                         (_ambushSpot.PeekZ - selfZ) * (_ambushSpot.PeekZ - selfZ)) < 22f * 22f &&
                        targetDist < 120f;

                    if (nearAmbushPeek)
                    {
                        goalX = _ambushSpot.PeekX;
                        goalZ = _ambushSpot.PeekZ;
                    }
                    else if (targetDist > 42f && targetDist < 140f)
                    {
                        var (fx, fz, _) = BotTacticalQueries.ComputeFlankApproachPoint(in obs, in target, desiredStandOffM: 52f, _strafeSign);
                        goalX = fx;
                        goalZ = fz;
                    }
                    else if (!hasReadyInArc && BotTacticalQueries.TryFindUrbanPeekPoint(in obs, target.AimPosition, out float px, out float pz))
                    {
                        goalX = px;
                        goalZ = pz;
                    }
                    else
                    {
                        (goalX, goalZ) = BotTacticalQueries.ComputeTacticalCombatGoal(
                            in obs, in target, desiredRange: 54f, strafeRadians: 0.72f, _strafeSign, requireLos: true);
                    }
                }
                else if (_tier == SpectatorTier.Patron)
                {
                    if (!hasReadyInArc && BotTacticalQueries.TryFindUrbanPeekPoint(in obs, target.AimPosition, out float px, out float pz))
                    {
                        goalX = px;
                        goalZ = pz;
                    }
                    else
                    {
                        (goalX, goalZ) = BotTacticalQueries.ComputeTacticalCombatGoal(
                            in obs, in target, desiredRange: 80f, strafeRadians: 0.45f, _strafeSign, requireLos: true);
                    }
                }
                else
                {
                    // Tourist: loose standoff strafe, backing off if warm
                    float desiredRange = obs.Self.MaxThermalRatio > 0.50f ? 115f : 92f;
                    (goalX, goalZ) = BotTacticalQueries.ComputeTacticalCombatGoal(
                        in obs, in target, desiredRange, strafeRadians: 0.36f, _strafeSign, requireLos: false);
                }

                _combatGoalX = goalX;
                _combatGoalZ = goalZ;
                _hasCombatGoal = true;
            }

            var steering = _nav.SteerTowardGoal(
                in obs,
                goalX,
                goalZ,
                hasCombatTarget: true,
                aimX: aimPoint.X,
                aimZ: aimPoint.Z,
                slowApproach: false,
                vtolBaseAgl: obs.Self.Chassis.IsVtol ? 24f : 14f);

            float vert = MaybeAssistSteepDitchScramble(in obs, steering.Throttle, steering.VerticalThrottle);

            return new BotDecision(
                Throttle: steering.Throttle,
                Steer: steering.Steer,
                AimWorldX: aimPoint.X,
                AimWorldZ: aimPoint.Z,
                Fire: shouldFire,
                Brake: false,
                AimWorldY: aimPoint.Y,
                VerticalThrottle: vert,
                ExtraSpreadRad: extraSpread,
                DiagnosticTargetContenderId: target.SlotId,
                FireGroupMask: shouldFire ? firePlan.FireGroupMask : (byte)0);
        }

        private BotDecision DecideOccludedCombat(
            in BotObservation obs,
            in BotSpectatorContext ctx,
            in OrdnanceThreatAssessment ordThreat,
            bool dodgingOrdnance,
            float extraSpread)
        {
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;

            // Keep aim strictly on stale LastKnownTarget (never live enemy coordinates)
            float focusX = ctx.LastKnownTargetX;
            float focusZ = ctx.LastKnownTargetZ;
            float focusY = float.IsFinite(ctx.LastKnownTargetY)
                ? ctx.LastKnownTargetY
                : obs.World.SampleTerrainHeight(focusX, focusZ) + 2.2f;

            bool hasFreshMemory = ctx.TimeSinceLastSeen < SpectatorRing.TargetMemoryDuration &&
                                  obs.RadarGhosts.Length > 0;

            float goalX = _hasCombatGoal ? _combatGoalX : selfX;
            float goalZ = _hasCombatGoal ? _combatGoalZ : selfZ;

            if (dodgingOrdnance)
            {
                goalX = selfX + ordThreat.EscapeX * 26f;
                goalZ = selfZ + ordThreat.EscapeZ * 26f;
                _combatGoalX = goalX;
                _combatGoalZ = goalZ;
                _hasCombatGoal = true;
            }
            else if (hasFreshMemory)
            {
                if (ctx.AllowHeavyReplan || !_hasCombatGoal)
                {
                    if (!obs.Self.Chassis.IsVtol &&
                        _tier != SpectatorTier.Tourist &&
                        BotTacticalQueries.TryFindUrbanPeekPoint(in obs, new Vector3(focusX, focusY, focusZ), out float px, out float pz))
                    {
                        goalX = px;
                        goalZ = pz;
                    }
                    else
                    {
                        goalX = focusX;
                        goalZ = focusZ;
                    }
                    _combatGoalX = goalX;
                    _combatGoalZ = goalZ;
                    _hasCombatGoal = true;
                }
            }
            else
            {
                // Memory expired (>= 4.0s): search near stale last-known focus or hold sector, zero live tracking
                if (ctx.AllowHeavyReplan || !_hasCombatGoal)
                {
                    float toFocusX = focusX - selfX;
                    float toFocusZ = focusZ - selfZ;
                    float toFocusLen = MathF.Sqrt(toFocusX * toFocusX + toFocusZ * toFocusZ);
                    float maxSearchDist = ctx.Stance == SpectatorStance.Neutral
                        ? 220f
                        : MathF.Max(220f, obs.Match.ArenaHalfExtent * 2.0f);
                    if ((focusX != 0f || focusZ != 0f) && toFocusLen > 12f && toFocusLen < maxSearchDist)
                    {
                        goalX = focusX;
                        goalZ = focusZ;
                    }
                    else
                    {
                        goalX = _hasPerch ? _perchX : ctx.PerimeterSlotX;
                        goalZ = _hasPerch ? _perchZ : ctx.PerimeterSlotZ;
                    }
                    _combatGoalX = goalX;
                    _combatGoalZ = goalZ;
                    _hasCombatGoal = true;
                }
            }

            var steering = _nav.SteerTowardGoal(
                in obs,
                goalX,
                goalZ,
                hasCombatTarget: false,
                aimX: focusX,
                aimZ: focusZ,
                slowApproach: !hasFreshMemory,
                vtolBaseAgl: obs.Self.Chassis.IsVtol ? 28f : 14f);

            float vert = MaybeAssistSteepDitchScramble(in obs, steering.Throttle, steering.VerticalThrottle);

            return new BotDecision(
                Throttle: steering.Throttle,
                Steer: steering.Steer,
                AimWorldX: focusX,
                AimWorldZ: focusZ,
                Fire: false,
                Brake: false,
                AimWorldY: focusY,
                VerticalThrottle: vert,
                ExtraSpreadRad: extraSpread,
                DiagnosticTargetContenderId: null,
                FireGroupMask: 0);
        }

        private static float ComputeNeutralVerticalThrottle(
            in BotObservation obs,
            float hardFloor,
            float throttle,
            float steer,
            bool brake,
            float navVerticalThrottle)
        {
            if (brake || obs.Self.Chassis.IsVtol)
            {
                return navVerticalThrottle;
            }
            if (navVerticalThrottle > 0.5f)
            {
                return navVerticalThrottle;
            }
            bool hasDriveOrSteer = MathF.Abs(throttle) > 0.05f || MathF.Abs(steer) > 0.10f;
            if (!hasDriveOrSteer)
            {
                return navVerticalThrottle;
            }

            float ny = obs.World.SampleTerrainNormal(obs.Self.Position.X, obs.Self.Position.Z).Ny;
            if (obs.Self.Chassis.IsWalker &&
                obs.Match.MapKind == ArenaMapKind.Sion &&
                hardFloor > 0f &&
                ny < 0.82f)
            {
                float dx = obs.Self.Position.X - obs.Match.SafeRingCenterX;
                float dz = obs.Self.Position.Z - obs.Match.SafeRingCenterZ;
                if (dx * dx + dz * dz < (hardFloor + 24f) * (hardFloor + 24f))
                {
                    return 1.0f;
                }
            }
            return MaybeAssistSteepDitchScramble(in obs, throttle, navVerticalThrottle);
        }

        private static float MaybeAssistSteepDitchScramble(
            in BotObservation obs,
            float throttle,
            float navVerticalThrottle)
        {
            if (navVerticalThrottle > 0.5f || obs.Self.Chassis.IsVtol)
            {
                return navVerticalThrottle;
            }
            if (MathF.Abs(throttle) > 0.10f && obs.Self.Speed < 2.2f)
            {
                float ny = obs.World.SampleTerrainNormal(obs.Self.Position.X, obs.Self.Position.Z).Ny;
                if (ny < 0.76f)
                {
                    return 1.0f;
                }
            }
            return navVerticalThrottle;
        }
    }
}
