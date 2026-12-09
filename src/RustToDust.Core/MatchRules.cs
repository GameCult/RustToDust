using System;
using System.Numerics;

namespace RustToDust.Core
{
    public delegate bool LineOfSightCheck(float ax, float ay, float az, float bx, float by, float bz);

    public struct PhysicalAimTracker
    {
        public float AimYawWorld;
        public float AimPitchRad;
        public bool HasTarget;
        public int TargetId;
        public float EstPosX;
        public float EstPosY;
        public float EstPosZ;
        public float EstVelX;
        public float EstVelY;
        public float EstVelZ;
        public float PrevSampleX;
        public float PrevSampleY;
        public float PrevSampleZ;
        public bool HasPrevSample;
        public float DynamicSpreadRad;

        public void Reset(float yaw)
        {
            AimYawWorld = MatchRules.NormalizeAngle(yaw);
            AimPitchRad = 0f;
            HasTarget = false;
            TargetId = -1;
            EstPosX = 0f;
            EstPosY = 0f;
            EstPosZ = 0f;
            EstVelX = 0f;
            EstVelY = 0f;
            EstVelZ = 0f;
            PrevSampleX = 0f;
            PrevSampleY = 0f;
            PrevSampleZ = 0f;
            HasPrevSample = false;
            DynamicSpreadRad = 0.012f;
        }
    }

    public static class AimTrackerHelper
    {
        private const float TauVel = 0.38f;
        private const float TauPos = 0.16f;

        public static void StepTrackedAim(
            ref PhysicalAimTracker tracker,
            ChassisGrid shooterGrid,
            Vector3 shooterEyePos,
            float shooterYaw,
            float shooterSpeed,
            float shooterYawRate,
            ContenderState? target,
            float dt,
            out float aimX,
            out float aimY,
            out float aimZ,
            out bool wantFire,
            float maxFireRange = 165f)
        {
            if (target is null)
            {
                StepTrackedAim(
                    ref tracker,
                    shooterGrid.Spec,
                    shooterGrid.CoreHp,
                    shooterGrid.MaxCoreHp,
                    shooterEyePos,
                    shooterYaw,
                    shooterSpeed,
                    shooterYawRate,
                    targetId: -1,
                    targetAimPos: null,
                    targetVel: Vector3.Zero,
                    dt,
                    out aimX,
                    out aimY,
                    out aimZ,
                    out wantFire,
                    maxFireRange);
                return;
            }

            StepTrackedAim(
                ref tracker,
                shooterGrid.Spec,
                shooterGrid.CoreHp,
                shooterGrid.MaxCoreHp,
                shooterEyePos,
                shooterYaw,
                shooterSpeed,
                shooterYawRate,
                targetId: target.Id,
                targetAimPos: new Vector3(target.X, MatchRules.GetTargetAimY(target.Y, target.Grid.Spec), target.Z),
                targetVel: new Vector3(target.VelX, target.VelY, target.VelZ),
                dt,
                out aimX,
                out aimY,
                out aimZ,
                out wantFire,
                maxFireRange);
        }

        public static void StepTrackedAim(
            ref PhysicalAimTracker tracker,
            ChassisSpec spec,
            float shooterCoreHp,
            float shooterMaxCoreHp,
            Vector3 shooterEyePos,
            float shooterYaw,
            float shooterSpeed,
            float shooterYawRate,
            int targetId,
            Vector3? targetAimPos,
            Vector3 targetVel,
            float dt,
            out float aimX,
            out float aimY,
            out float aimZ,
            out bool wantFire,
            float maxFireRange = 165f)
        {
            float coreRatio = shooterMaxCoreHp > 0f
                ? Math.Clamp(shooterCoreHp / shooterMaxCoreHp, 0f, 1f)
                : 1f;
            float healthRatio = 0.5f + 0.5f * coreRatio;
            float yawDegS = Math.Clamp(185f - spec.MassKg * 0.022f, 65f, 165f) * healthRatio;
            float pitchDegS = Math.Clamp(135f - spec.MassKg * 0.015f, 52f, 120f) * healthRatio;
            const float degToRad = MathF.PI / 180f;
            float yawRadS = yawDegS * degToRad;
            float pitchRadS = pitchDegS * degToRad;
            float safeDt = MathF.Max(1e-4f, dt);

            if (!targetAimPos.HasValue)
            {
                tracker.HasTarget = false;
                tracker.TargetId = -1;
                tracker.HasPrevSample = false;
                tracker.EstVelX = 0f;
                tracker.EstVelY = 0f;
                tracker.EstVelZ = 0f;
                tracker.DynamicSpreadRad = 0.012f;

                float yawDiff = MatchRules.NormalizeAngle(shooterYaw - tracker.AimYawWorld);
                float maxYawStep = yawRadS * 0.45f * safeDt;
                tracker.AimYawWorld = MatchRules.NormalizeAngle(
                    tracker.AimYawWorld + Math.Clamp(yawDiff, -maxYawStep, maxYawStep));

                float pitchDiff = 0f - tracker.AimPitchRad;
                float maxPitchStep = pitchRadS * 0.45f * safeDt;
                tracker.AimPitchRad = Math.Clamp(
                    tracker.AimPitchRad + Math.Clamp(pitchDiff, -maxPitchStep, maxPitchStep),
                    -1.25f,
                    1.35f);

                float cosP = MathF.Cos(tracker.AimPitchRad);
                Vector3 idleDir = new Vector3(
                    MathF.Sin(tracker.AimYawWorld) * cosP,
                    MathF.Sin(tracker.AimPitchRad),
                    MathF.Cos(tracker.AimYawWorld) * cosP);
                Vector3 idlePt = shooterEyePos + idleDir * 25f;
                aimX = idlePt.X;
                aimY = idlePt.Y;
                aimZ = idlePt.Z;
                wantFire = false;
                return;
            }

            Vector3 targetPos = targetAimPos.Value;

            if (!tracker.HasTarget || tracker.TargetId != targetId || !tracker.HasPrevSample)
            {
                tracker.HasTarget = true;
                tracker.TargetId = targetId;
                tracker.EstPosX = targetPos.X;
                tracker.EstPosY = targetPos.Y;
                tracker.EstPosZ = targetPos.Z;
                tracker.EstVelX = 0f;
                tracker.EstVelY = 0f;
                tracker.EstVelZ = 0f;
                tracker.PrevSampleX = targetPos.X;
                tracker.PrevSampleY = targetPos.Y;
                tracker.PrevSampleZ = targetPos.Z;
                tracker.HasPrevSample = true;
            }
            else
            {
                float alphaVel = 1f - MathF.Exp(-safeDt / TauVel);
                float alphaPos = 1f - MathF.Exp(-safeDt / TauPos);
                Vector3 prevSample = new Vector3(tracker.PrevSampleX, tracker.PrevSampleY, tracker.PrevSampleZ);
                Vector3 rawObsVel = (targetPos - prevSample) / safeDt;
                Vector3 obsVel = new Vector3(
                    Math.Clamp(rawObsVel.X, -70f, 70f),
                    Math.Clamp(rawObsVel.Y, -70f, 70f),
                    Math.Clamp(rawObsVel.Z, -70f, 70f));
                tracker.PrevSampleX = targetPos.X;
                tracker.PrevSampleY = targetPos.Y;
                tracker.PrevSampleZ = targetPos.Z;

                Vector3 estVel = new Vector3(tracker.EstVelX, tracker.EstVelY, tracker.EstVelZ);
                estVel += (obsVel - estVel) * alphaVel;
                Vector3 estPos = new Vector3(tracker.EstPosX, tracker.EstPosY, tracker.EstPosZ);
                estPos = Vector3.Lerp(estPos + estVel * safeDt, targetPos, alphaPos);

                tracker.EstVelX = estVel.X;
                tracker.EstVelY = estVel.Y;
                tracker.EstVelZ = estVel.Z;
                tracker.EstPosX = estPos.X;
                tracker.EstPosY = estPos.Y;
                tracker.EstPosZ = estPos.Z;
            }

            Vector3 toActual = targetPos - shooterEyePos;
            float dist = toActual.Length();
            float leadTime = 0.22f * Math.Clamp(dist / 120f, 0f, 1f);
            Vector3 leadPos = new Vector3(tracker.EstPosX, tracker.EstPosY, tracker.EstPosZ) +
                              new Vector3(tracker.EstVelX, tracker.EstVelY, tracker.EstVelZ) * leadTime;

            Vector3 toLead = leadPos - shooterEyePos;
            float leadHoriz = MathF.Sqrt(toLead.X * toLead.X + toLead.Z * toLead.Z);
            float desiredYaw = leadHoriz > 1e-4f ? MathF.Atan2(toLead.X, toLead.Z) : tracker.AimYawWorld;
            float desiredPitch = Math.Clamp(MathF.Atan2(toLead.Y, MathF.Max(1e-3f, leadHoriz)), -1.25f, 1.35f);

            float yawStep = yawRadS * safeDt;
            float yawErr = MatchRules.NormalizeAngle(desiredYaw - tracker.AimYawWorld);
            tracker.AimYawWorld = MatchRules.NormalizeAngle(
                tracker.AimYawWorld + Math.Clamp(yawErr, -yawStep, yawStep));

            float pitchStep = pitchRadS * safeDt;
            float pitchErr = desiredPitch - tracker.AimPitchRad;
            tracker.AimPitchRad = Math.Clamp(
                tracker.AimPitchRad + Math.Clamp(pitchErr, -pitchStep, pitchStep),
                -1.25f,
                1.35f);

            float cosPitch = MathF.Cos(tracker.AimPitchRad);
            Vector3 slewedDir = new Vector3(
                MathF.Sin(tracker.AimYawWorld) * cosPitch,
                MathF.Sin(tracker.AimPitchRad),
                MathF.Cos(tracker.AimYawWorld) * cosPitch);

            float rayDist = MathF.Max(10f, dist);
            Vector3 aimPt = shooterEyePos + slewedDir * rayDist;
            aimX = aimPt.X;
            aimY = aimPt.Y;
            aimZ = aimPt.Z;

            Vector3 actualDir = dist > 1e-4f ? toActual / dist : slewedDir;
            float angErr = MathF.Acos(Math.Clamp(Vector3.Dot(slewedDir, actualDir), -1f, 1f));

            Vector3 effectiveTargetVel = targetVel;
            if (effectiveTargetVel.LengthSquared() < 1e-4f)
            {
                effectiveTargetVel = new Vector3(tracker.EstVelX, tracker.EstVelY, tracker.EstVelZ);
            }
            Vector3 perpVel = effectiveTargetVel - actualDir * Vector3.Dot(effectiveTargetVel, actualDir);
            float vPerp = perpVel.Length();
            float crossOmega = vPerp / MathF.Max(8f, dist);

            tracker.DynamicSpreadRad = Math.Clamp(
                0.012f + crossOmega * 0.18f + shooterSpeed * 0.0012f + MathF.Abs(shooterYawRate) * 0.032f,
                0.010f,
                0.145f);

            wantFire = dist <= maxFireRange && angErr <= 0.24f;
        }
    }

    public static class MatchRules
    {
        public const float VtolMinClearanceAgl = 2.5f;

        public static float GetRideHeight(ChassisSpec spec)
        {
            if (!spec.IsWalker)
            {
                return spec.HalfHeight;
            }
            var geom = WalkerGeometrySpec.GetForChassis(spec.Id);
            float scale = geom.ModelHalfHeight > 1e-4f ? spec.HalfHeight / geom.ModelHalfHeight : 1f;
            return geom.ModelRideHeight * scale;
        }

        public static float GetPhysicsHalfHeight(ChassisSpec spec) =>
            spec.IsWalker ? GetRideHeight(spec) : spec.HalfHeight;

        public static float GetObserverEyeY(float y, ChassisSpec spec) =>
            (y - GetRideHeight(spec)) + spec.HalfHeight * 2.4f;

        public static float GetTargetAimY(float y, ChassisSpec spec) =>
            (y - GetRideHeight(spec)) + spec.HalfHeight * 1.35f;

        public static float GetObserverEyeY(float y, float halfHeight, float rideHeight) =>
            (y - rideHeight) + halfHeight * 2.4f;

        public static float GetTargetAimY(float y, float halfHeight, float rideHeight) =>
            (y - rideHeight) + halfHeight * 1.35f;

        public static float GetObserverEyeY(float y, float halfHeight) => y + halfHeight * 1.4f;
        public static float GetTargetAimY(float y, float halfHeight) => y + halfHeight * 0.35f;

        public static (float MinPitchDeg, float MaxPitchDeg) GetEffectivePitchArc(HardpointSpec hp, ModuleSpec? mod)
        {
            if (mod is not null && mod.IsWideArc)
            {
                return (MathF.Min(hp.MinPitchDeg, mod.MinPitchDeg), MathF.Max(hp.MaxPitchDeg, mod.MaxPitchDeg));
            }
            if (hp.IsWideArc)
            {
                return (MathF.Min(hp.MinPitchDeg, -10f), MathF.Max(hp.MaxPitchDeg, 85f));
            }
            return (hp.MinPitchDeg, hp.MaxPitchDeg);
        }

        public static float ComputeLocalPitchDeg(Vector3 aimDelta, Quaternion chassisQuat)
        {
            Vector3 local = Vector3.Transform(aimDelta, Quaternion.Conjugate(chassisQuat));
            float horiz = MathF.Sqrt(local.X * local.X + local.Z * local.Z);
            return MathF.Atan2(local.Y, horiz) * (180f / MathF.PI);
        }

        public static float NormalizeAngle(float rad)
        {
            if (!float.IsFinite(rad))
            {
                return 0f;
            }
            rad = MathF.IEEERemainder(rad, MathF.Tau);
            if (rad > MathF.PI) rad -= MathF.Tau;
            if (rad < -MathF.PI) rad += MathF.Tau;
            return rad;
        }

        public const float MaxAimWorldCoord = 10_000f;

        public static float SanitizeFiniteClamp(float value, float min, float max, float fallback = 0f) =>
            float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

        private static float SanitizeAimCoord(float candidate, float current, float defaultCoord)
        {
            if (float.IsFinite(candidate))
            {
                return Math.Clamp(candidate, -MaxAimWorldCoord, MaxAimWorldCoord);
            }
            if (float.IsFinite(current))
            {
                return Math.Clamp(current, -MaxAimWorldCoord, MaxAimWorldCoord);
            }
            return float.IsFinite(defaultCoord) ? Math.Clamp(defaultCoord, -MaxAimWorldCoord, MaxAimWorldCoord) : 0f;
        }

        private static void ApplyContenderMotionAndFire(
            MatchState state,
            ContenderState c,
            float throttle,
            float steer,
            float verticalThrottle,
            float aimWorldX,
            float aimWorldY,
            float aimWorldZ,
            byte fireGroupMask,
            bool brake)
        {
            if (c.IsInDropPod)
            {
                c.ThrottleCmd = SanitizeFiniteClamp(throttle, -1f, 1f);
                c.SteerCmd = SanitizeFiniteClamp(steer, -1f, 1f);
                c.VerticalThrottleCmd = 0f;
                c.AimX = SanitizeAimCoord(aimWorldX, c.AimX, c.X);
                c.AimY = float.IsFinite(aimWorldY) ? Math.Clamp(aimWorldY, -MaxAimWorldCoord, MaxAimWorldCoord) : float.NaN;
                c.AimZ = SanitizeAimCoord(aimWorldZ, c.AimZ, c.Z);
                c.FireGroupMaskCmd = 0;
                c.FireCmd = false;
                c.BrakeCmd = false;
                c.IsScrambling = false;
                c.DriveGearSign = 0;
                c.DriveReversalHoldTimer = 0f;
                c.DriveIdleSettleTimer = 0f;
                state.OrbitalDrop.ApplyPlayerSteerInput(c);
                return;
            }

            float sanitizedThrottle = SanitizeFiniteClamp(throttle, -1f, 1f);
            float sanitizedSteer = SanitizeFiniteClamp(steer, -1f, 1f);
            float sanitizedVert = SanitizeFiniteClamp(verticalThrottle, -1f, 1f);
            c.ThrottleCmd = sanitizedThrottle;
            c.SteerCmd = sanitizedSteer;
            c.VerticalThrottleCmd = sanitizedVert;
            c.AimX = SanitizeAimCoord(aimWorldX, c.AimX, c.X);
            c.AimY = float.IsFinite(aimWorldY) ? Math.Clamp(aimWorldY, -MaxAimWorldCoord, MaxAimWorldCoord) : float.NaN;
            c.AimZ = SanitizeAimCoord(aimWorldZ, c.AimZ, c.Z);
            byte sanitizedMask = WeaponGroupRules.SanitizeCommandMask(fireGroupMask);
            c.FireGroupMaskCmd = sanitizedMask;
            c.FireCmd = sanitizedMask != 0;
            bool scrambleCommanded = ContenderScramble.IsScrambleCommanded(
                c.Grid.Spec, sanitizedVert, sanitizedThrottle, sanitizedSteer);
            c.BrakeCmd = scrambleCommanded ? false : brake;
        }

        public static void ApplyHumanInput(MatchState state, int contenderId, in PlayerInput input)
        {
            if (contenderId < 0 || contenderId >= state.Contenders.Count)
            {
                return;
            }

            var human = state.Contenders[contenderId];
            if (!human.Alive)
            {
                human.ThrottleCmd = 0f;
                human.SteerCmd = 0f;
                human.VerticalThrottleCmd = 0f;
                human.FireGroupMaskCmd = 0;
                human.FireCmd = false;
                human.BrakeCmd = true;
                human.IsScrambling = false;
                human.DriveGearSign = 0;
                human.DriveReversalHoldTimer = 0f;
                human.DriveIdleSettleTimer = 0f;
                return;
            }

            ApplyContenderMotionAndFire(
                state,
                human,
                input.Throttle,
                input.Steer,
                input.VerticalThrottle,
                input.AimWorldX,
                input.AimWorldY,
                input.AimWorldZ,
                input.EffectiveFireGroupMask,
                input.Brake);

            if (!human.IsInDropPod && input.InteractPickup)
            {
                state.TryInteractNearestDrop(contenderId);
            }

            if (input.TargetOp != TargetSelectionOp.None)
            {
                if (input.TargetOpSeq == 0 || input.TargetOpSeq != human.LastAppliedTargetOpSeq)
                {
                    if (input.TargetOpSeq != 0)
                    {
                        human.LastAppliedTargetOpSeq = input.TargetOpSeq;
                    }
                    human.PendingTargetOp = input.TargetOp;
                    human.PendingExplicitTargetStableId = input.ExplicitTargetStableId;
                }
            }
        }

        public static void ApplyBotDecision(MatchState state, int contenderId, in Bots.BotDecision decision)
        {
            if (contenderId < 0 || contenderId >= state.Contenders.Count)
            {
                return;
            }

            var bot = state.Contenders[contenderId];
            if (!bot.Alive)
            {
                bot.ThrottleCmd = 0f;
                bot.SteerCmd = 0f;
                bot.VerticalThrottleCmd = 0f;
                bot.FireGroupMaskCmd = 0;
                bot.FireCmd = false;
                bot.BrakeCmd = true;
                bot.IsScrambling = false;
                bot.DriveGearSign = 0;
                bot.DriveReversalHoldTimer = 0f;
                bot.DriveIdleSettleTimer = 0f;
                return;
            }

            if (bot.IsInDropPod)
            {
                ApplyContenderMotionAndFire(
                    state,
                    bot,
                    decision.Throttle,
                    decision.Steer,
                    verticalThrottle: 0f,
                    decision.AimWorldX,
                    decision.AimWorldY,
                    decision.AimWorldZ,
                    fireGroupMask: 0,
                    brake: false);
                return;
            }

            if (!bot.IsGroundedActive)
            {
                return;
            }

            if (decision.EquipCargoIndex is { } cargoIdx && !string.IsNullOrEmpty(decision.EquipHardpointId))
            {
                state.TryEquipCargo(contenderId, cargoIdx, decision.EquipHardpointId);
            }

            byte fireMask = decision.Fire
                ? (decision.FireGroupMask != 0
                    ? WeaponGroupRules.SanitizeCommandMask(decision.FireGroupMask)
                    : WeaponGroupRules.AllGroupsMask)
                : (byte)0;

            ApplyContenderMotionAndFire(
                state,
                bot,
                decision.Throttle,
                decision.Steer,
                decision.VerticalThrottle,
                decision.AimWorldX,
                decision.AimWorldY,
                decision.AimWorldZ,
                fireMask,
                decision.Brake);

            if (decision.InteractPickup)
            {
                if (decision.PreferredSwapDropId is { } preferredDropId)
                {
                    state.TryInteractDropById(contenderId, preferredDropId);
                }
                else
                {
                    state.TryInteractNearestDrop(contenderId);
                }
            }
        }

        public static void ComputeSpectatorBehavior(
            SpectatorState spec,
            MatchState state,
            out float goalX,
            out float goalZ,
            out float aimX,
            out float aimZ,
            out bool shouldFire,
            float dt = 1f / 60f)
        {
            float specEyeY = GetObserverEyeY(spec.Y, spec.Grid.Spec);
            if (spec.Stance == SpectatorStance.Neutral || !spec.TargetContenderId.HasValue)
            {
                (goalX, goalZ) = state.Spectators.GetNeutralGoal(spec, state.Terrain, state.ArenaCoverBoxes, state.SionMap, state.SionCity);
                AimTrackerHelper.StepTrackedAim(
                    ref spec.AimTracker,
                    spec.Grid,
                    new Vector3(spec.X, specEyeY, spec.Z),
                    spec.Yaw,
                    0f,
                    0f,
                    target: null,
                    dt,
                    out float idleAimX,
                    out float idleAimY,
                    out float idleAimZ,
                    out _);
                spec.AimX = idleAimX;
                spec.AimY = idleAimY;
                spec.AimZ = idleAimZ;
                spec.DynamicAimSpreadRad = spec.AimTracker.DynamicSpreadRad;
                spec.FireCmd = false;
                aimX = 0f;
                aimZ = 0f;
                shouldFire = false;
                return;
            }

            ContenderState? target = null;
            int targetId = spec.TargetContenderId.Value;
            if (targetId >= 0 && targetId < state.Contenders.Count)
            {
                target = state.Contenders[targetId];
            }

            if (target is null || !target.Alive)
            {
                (goalX, goalZ) = state.Spectators.GetNeutralGoal(spec, state.Terrain, state.ArenaCoverBoxes, state.SionMap, state.SionCity);
                AimTrackerHelper.StepTrackedAim(
                    ref spec.AimTracker,
                    spec.Grid,
                    new Vector3(spec.X, specEyeY, spec.Z),
                    spec.Yaw,
                    0f,
                    0f,
                    target: null,
                    dt,
                    out float idleAimX,
                    out float idleAimY,
                    out float idleAimZ,
                    out _);
                spec.AimX = idleAimX;
                spec.AimY = idleAimY;
                spec.AimZ = idleAimZ;
                spec.DynamicAimSpreadRad = spec.AimTracker.DynamicSpreadRad;
                spec.FireCmd = false;
                aimX = 0f;
                aimZ = 0f;
                shouldFire = false;
                return;
            }

            // Occluded behind terrain/cover: never shoot through rock! Never fall back to live target.X/Z while occluded.
            if (!spec.HasTargetLos)
            {
                shouldFire = false;
                bool hasMemory = spec.TimeSinceLastSeen < SpectatorRing.TargetMemoryDuration;
                float focusX = spec.LastKnownTargetX;
                float focusZ = spec.LastKnownTargetZ;
                AimTrackerHelper.StepTrackedAim(
                    ref spec.AimTracker,
                    spec.Grid,
                    new Vector3(spec.X, specEyeY, spec.Z),
                    spec.Yaw,
                    0f,
                    0f,
                    target: null,
                    dt,
                    out _,
                    out float occAimY,
                    out _,
                    out _);
                spec.DynamicAimSpreadRad = spec.AimTracker.DynamicSpreadRad;
                spec.FireCmd = false;
                aimX = focusX;
                aimZ = focusZ;
                spec.AimX = aimX;
                spec.AimY = occAimY;
                spec.AimZ = aimZ;

                if (!hasMemory)
                {
                    var (anchorX, anchorZ) = state.Spectators.GetNeutralGoal(spec, state.Terrain, state.ArenaCoverBoxes, state.SionMap, state.SionCity);
                    float toFocusX = focusX - spec.X;
                    float toFocusZ = focusZ - spec.Z;
                    float toFocusLen = MathF.Sqrt(toFocusX * toFocusX + toFocusZ * toFocusZ);
                    bool hasValidFocus = (focusX != 0f || focusZ != 0f) && toFocusLen > 12f && toFocusLen < 240f;
                    float centerX = hasValidFocus ? focusX : anchorX;
                    float centerZ = hasValidFocus ? focusZ : anchorZ;

                    float bestX = centerX;
                    float bestZ = centerZ;
                    float bestH = state.Terrain.SampleHeight(bestX, bestZ);
                    float maxBound = state.Terrain.MapHalfExtent - 18f;
                    for (int k = 0; k < 4; k++)
                    {
                        float ang = spec.Id * 0.7f + k * (MathF.PI * 0.5f);
                        float cx = Math.Clamp(centerX + MathF.Cos(ang) * 26f, -maxBound, maxBound);
                        float cz = Math.Clamp(centerZ + MathF.Sin(ang) * 26f, -maxBound, maxBound);
                        if (state.IsSolidBuildingAtXz(cx, cz, 3.5f))
                        {
                            continue;
                        }
                        float h = state.Terrain.SampleHeight(cx, cz);
                        if (h > bestH)
                        {
                            bestH = h;
                            bestX = cx;
                            bestZ = cz;
                        }
                    }

                    goalX = bestX;
                    goalZ = bestZ;
                    return;
                }

                float fdx = focusX - spec.X;
                float fdz = focusZ - spec.Z;
                float fLen = MathF.Sqrt(fdx * fdx + fdz * fdz);
                if (fLen < 1f)
                {
                    (goalX, goalZ) = state.Spectators.GetNeutralGoal(spec, state.Terrain, state.ArenaCoverBoxes, state.SionMap, state.SionCity);
                    return;
                }

                float dirX = fdx / fLen;
                float dirZ = fdz / fLen;
                float perpX = -dirZ;
                float perpZ = dirX;
                float sideSign = (spec.Id & 1) == 0 ? 1f : -1f;

                // Evaluate flanking steps (left flank, right flank, crest-climb toward last-known position)
                float step = MathF.Min(42f, fLen * 0.65f);
                float cand1X = spec.X + (dirX * 0.65f + perpX * 0.76f * sideSign) * step;
                float cand1Z = spec.Z + (dirZ * 0.65f + perpZ * 0.76f * sideSign) * step;
                float cand2X = spec.X + (dirX * 0.65f - perpX * 0.76f * sideSign) * step;
                float cand2Z = spec.Z + (dirZ * 0.65f - perpZ * 0.76f * sideSign) * step;

                float h1 = state.Terrain.SampleHeight(cand1X, cand1Z);
                float h2 = state.Terrain.SampleHeight(cand2X, cand2Z);

                // Prefer the flanking shoulder that gets higher ground (sightline over ridge) unless it is a steep cliff
                if (h1 >= h2)
                {
                    goalX = cand1X;
                    goalZ = cand1Z;
                }
                else
                {
                    goalX = cand2X;
                    goalZ = cand2Z;
                }
                return;
            }

            float dx = target.X - spec.X;
            float dz = target.Z - spec.Z;
            float dist = MathF.Sqrt(dx * dx + dz * dz);

            if (dist > spec.PreferredRange)
            {
                goalX = target.X;
                goalZ = target.Z;
            }
            else
            {
                float angle = MathF.Atan2(spec.Z - target.Z, spec.X - target.X) + (spec.Tier == SpectatorTier.Exemplar ? 0.9f : 0.4f);
                goalX = target.X + MathF.Cos(angle) * (spec.PreferredRange * 0.85f);
                goalZ = target.Z + MathF.Sin(angle) * (spec.PreferredRange * 0.85f);
            }

            float specSpeed = MathF.Sqrt(spec.VelX * spec.VelX + spec.VelZ * spec.VelZ);
            float desiredYaw = dist > 1e-3f ? MathF.Atan2(dx, dz) : spec.Yaw;
            float yawErr = NormalizeAngle(desiredYaw - spec.Yaw);
            float yawRate = Math.Clamp(yawErr * 3f, -5f, 5f);

            AimTrackerHelper.StepTrackedAim(
                ref spec.AimTracker,
                spec.Grid,
                new Vector3(spec.X, specEyeY, spec.Z),
                spec.Yaw,
                specSpeed,
                yawRate,
                target,
                dt,
                out aimX,
                out float aimY,
                out aimZ,
                out shouldFire,
                maxFireRange: 255f);

            spec.AimX = aimX;
            spec.AimY = aimY;
            spec.AimZ = aimZ;
            spec.DynamicAimSpreadRad = spec.AimTracker.DynamicSpreadRad;

            // Tourists self-throttle when their Imperial weapons run hot
            if (shouldFire && spec.Tier == SpectatorTier.Tourist)
            {
                for (int i = 0; i < spec.Grid.Mounted.Count; i++)
                {
                    var m = spec.Grid.Mounted[i];
                    if (m.Spec.Kind == HardpointKind.Weapon &&
                        m.CurrentTemp > m.Spec.OptimalTemp + m.Spec.PlateauWidth * 0.45f)
                    {
                        shouldFire = false;
                        break;
                    }
                }
            }

            spec.FireCmd = shouldFire;
        }

        public static void AdvanceTracers(MatchState state, float dt)
        {
            for (int i = state.Tracers.Count - 1; i >= 0; i--)
            {
                var t = state.Tracers[i];
                float nextTtl = t.Ttl - dt;
                if (nextTtl <= 0f)
                {
                    state.Tracers.RemoveAt(i);
                }
                else
                {
                    state.Tracers[i] = t with { Ttl = nextTtl };
                }
            }
        }

        public static void AdvanceHitEvents(MatchState state, float dt)
        {
            for (int i = state.HitEvents.Count - 1; i >= 0; i--)
            {
                var h = state.HitEvents[i];
                float nextTtl = h.Ttl - dt;
                if (nextTtl <= 0f)
                {
                    state.HitEvents.RemoveAt(i);
                }
                else
                {
                    state.HitEvents[i] = h with { Ttl = nextTtl };
                }
            }
        }

        public static void UpdateMatchOutcome(MatchState state)
        {
            if (state.Phase != MatchPhase.Active)
            {
                return;
            }

            state.OrbitalDrop.CheckFinalRingCutoff();

            bool canRespawn = state.OrbitalDrop.CanAnyWaitingContenderRespawn();
            if (state.SquadSize > 1)
            {
                uint aliveSquadMask = 0;
                ContenderState? lowestActive = null;
                ContenderState? lowestWaiting = null;
                for (int i = 0; i < state.Contenders.Count; i++)
                {
                    var c = state.Contenders[i];
                    if (c.Alive)
                    {
                        if (c.SquadId < 32)
                        {
                            aliveSquadMask |= 1u << c.SquadId;
                        }
                        if (lowestActive is null || c.Id < lowestActive.Id)
                        {
                            lowestActive = c;
                        }
                    }
                    else if (c.WaitingForRespawn && canRespawn)
                    {
                        if (c.SquadId < 32)
                        {
                            aliveSquadMask |= 1u << c.SquadId;
                        }
                        if (lowestWaiting is null || c.Id < lowestWaiting.Id)
                        {
                            lowestWaiting = c;
                        }
                    }
                }

                int survivingSquads = BitOperations.PopCount(aliveSquadMask);
                if (survivingSquads <= 1)
                {
                    var winner = lowestActive ?? lowestWaiting;
                    state.Phase = MatchPhase.Completed;
                    state.WinnerContenderId = winner?.Id;
                    if (winner is not null)
                    {
                        state.Broadcast.EmitVictory(state.Time, winner.Id, state.MapKind);
                    }
                }
                return;
            }

            int aliveCount = 0;
            int waitingCount = 0;
            ContenderState? survivor = null;

            for (int i = 0; i < state.Contenders.Count; i++)
            {
                var c = state.Contenders[i];
                if (c.Alive)
                {
                    aliveCount++;
                    survivor = c;
                }
                else if (c.WaitingForRespawn && canRespawn)
                {
                    waitingCount++;
                }
            }

            if (aliveCount + waitingCount <= 1)
            {
                state.Phase = MatchPhase.Completed;
                state.WinnerContenderId = survivor?.Id;
                if (survivor is not null)
                {
                    state.Broadcast.EmitVictory(state.Time, survivor.Id, state.MapKind);
                }
            }
        }

        public static float GetModulePowerScore(ModuleSpec mod) =>
            mod.EffectivePowerScore > 0f
                ? mod.EffectivePowerScore
                : mod.WeaponDamage * MathF.Max(1, mod.BurstCount);

        public static bool IsBetterModule(ModuleSpec candidate, ModuleSpec current)
        {
            if (candidate.Kind == HardpointKind.Weapon && current.Kind == HardpointKind.Weapon)
            {
                return GetModulePowerScore(candidate) > GetModulePowerScore(current);
            }

            if (candidate.IsImperial && !current.IsImperial)
            {
                return true;
            }

            return candidate.Kind switch
            {
                HardpointKind.Engine => candidate.ThrustBonus > current.ThrustBonus,
                HardpointKind.Radiator => candidate.CoolingPower > current.CoolingPower,
                HardpointKind.Armor => candidate.ArmorBonus > current.ArmorBonus,
                _ => false
            };
        }
    }
}
