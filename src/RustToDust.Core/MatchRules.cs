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
        public float TargetAcquireAgeSec;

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
            TargetAcquireAgeSec = 0f;
        }
    }

    public static class AimTrackerHelper
    {
        private const float TauVel = 0.35f;
        private const float TauPos = 0.08f;
        public const float AcquireSettleDurationSec = 0.30f;
        public const float MaxGunneryFireConeRad = 0.085f;
        private const float DegToRad = MathF.PI / 180f;

        public static float ComputeYawSlewRateRad(ChassisSpec spec, float shooterCoreHp, float shooterMaxCoreHp)
        {
            float coreRatio = shooterMaxCoreHp > 0f
                ? Math.Clamp(shooterCoreHp / shooterMaxCoreHp, 0f, 1f)
                : 1f;
            float healthRatio = 0.5f + 0.5f * coreRatio;
            float yawDegS = Math.Clamp(185f - spec.MassKg * 0.022f, 75f, 165f) * healthRatio;
            return yawDegS * DegToRad;
        }

        public static float ComputePitchSlewRateRad(ChassisSpec spec, float shooterCoreHp, float shooterMaxCoreHp)
        {
            float coreRatio = shooterMaxCoreHp > 0f
                ? Math.Clamp(shooterCoreHp / shooterMaxCoreHp, 0f, 1f)
                : 1f;
            float healthRatio = 0.5f + 0.5f * coreRatio;
            float pitchDegS = Math.Clamp(135f - spec.MassKg * 0.015f, 52f, 120f) * healthRatio;
            return pitchDegS * DegToRad;
        }

        public static void UpdateVisualEstimate(
            ref PhysicalAimTracker tracker,
            int targetId,
            Vector3? targetPos,
            float dt)
        {
            if (!targetPos.HasValue)
            {
                tracker.HasTarget = false;
                tracker.TargetId = -1;
                tracker.HasPrevSample = false;
                tracker.TargetAcquireAgeSec = 0f;
                tracker.EstVelX = 0f;
                tracker.EstVelY = 0f;
                tracker.EstVelZ = 0f;
                return;
            }

            Vector3 pos = targetPos.Value;
            float safeDt = MathF.Max(1e-4f, dt);

            if (!tracker.HasTarget || tracker.TargetId != targetId || !tracker.HasPrevSample)
            {
                tracker.HasTarget = true;
                tracker.TargetId = targetId;
                tracker.EstPosX = pos.X;
                tracker.EstPosY = pos.Y;
                tracker.EstPosZ = pos.Z;
                tracker.EstVelX = 0f;
                tracker.EstVelY = 0f;
                tracker.EstVelZ = 0f;
                tracker.PrevSampleX = pos.X;
                tracker.PrevSampleY = pos.Y;
                tracker.PrevSampleZ = pos.Z;
                tracker.HasPrevSample = true;
                tracker.TargetAcquireAgeSec = 0f;
            }
            else
            {
                float alphaVel = 1f - MathF.Exp(-safeDt / TauVel);
                float alphaPos = 1f - MathF.Exp(-safeDt / TauPos);
                Vector3 prevSample = new Vector3(tracker.PrevSampleX, tracker.PrevSampleY, tracker.PrevSampleZ);
                Vector3 rawObsVel = (pos - prevSample) / safeDt;
                Vector3 obsVel = new Vector3(
                    Math.Clamp(rawObsVel.X, -70f, 70f),
                    Math.Clamp(rawObsVel.Y, -70f, 70f),
                    Math.Clamp(rawObsVel.Z, -70f, 70f));
                tracker.PrevSampleX = pos.X;
                tracker.PrevSampleY = pos.Y;
                tracker.PrevSampleZ = pos.Z;

                Vector3 estVel = new Vector3(tracker.EstVelX, tracker.EstVelY, tracker.EstVelZ);
                estVel += (obsVel - estVel) * alphaVel;
                Vector3 estPos = new Vector3(tracker.EstPosX, tracker.EstPosY, tracker.EstPosZ);
                estPos = Vector3.Lerp(estPos + estVel * safeDt, pos, alphaPos);

                tracker.EstVelX = estVel.X;
                tracker.EstVelY = estVel.Y;
                tracker.EstVelZ = estVel.Z;
                tracker.EstPosX = estPos.X;
                tracker.EstPosY = estPos.Y;
                tracker.EstPosZ = estPos.Z;
                tracker.TargetAcquireAgeSec += safeDt;
            }
        }

        public static void StepTurretIdle(
            ref PhysicalAimTracker tracker,
            ChassisSpec spec,
            float shooterCoreHp,
            float shooterMaxCoreHp,
            Vector3 shooterEyePos,
            float desiredYaw,
            float dt,
            out float aimX,
            out float aimY,
            out float aimZ)
        {
            float safeDt = MathF.Max(1e-4f, dt);
            float yawRadS = ComputeYawSlewRateRad(spec, shooterCoreHp, shooterMaxCoreHp);
            float pitchRadS = ComputePitchSlewRateRad(spec, shooterCoreHp, shooterMaxCoreHp);

            tracker.DynamicSpreadRad = 0.012f;

            float yawDiff = MatchRules.NormalizeAngle(desiredYaw - tracker.AimYawWorld);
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
        }

        public static void StepTurretAndGunnerySpread(
            ref PhysicalAimTracker tracker,
            ChassisSpec spec,
            float shooterCoreHp,
            float shooterMaxCoreHp,
            Vector3 shooterEyePos,
            float shooterSpeed,
            float shooterYawRate,
            Vector3 desiredAimPos,
            Vector3 actualTargetPos,
            Vector3 targetVel,
            float dt,
            float maxFireRange,
            out float aimX,
            out float aimY,
            out float aimZ,
            out bool wantFire,
            float maxFireConeRad = MaxGunneryFireConeRad,
            bool applyAcquireSettle = true)
        {
            float safeDt = MathF.Max(1e-4f, dt);
            float yawRadS = ComputeYawSlewRateRad(spec, shooterCoreHp, shooterMaxCoreHp);
            float pitchRadS = ComputePitchSlewRateRad(spec, shooterCoreHp, shooterMaxCoreHp);

            Vector3 toDesired = desiredAimPos - shooterEyePos;
            float desiredDist = toDesired.Length();
            float desiredHoriz = MathF.Sqrt(toDesired.X * toDesired.X + toDesired.Z * toDesired.Z);
            float desiredYaw = desiredHoriz > 1e-4f ? MathF.Atan2(toDesired.X, toDesired.Z) : tracker.AimYawWorld;
            float desiredPitch = Math.Clamp(MathF.Atan2(toDesired.Y, MathF.Max(1e-3f, desiredHoriz)), -1.25f, 1.35f);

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

            Vector3 toActual = actualTargetPos - shooterEyePos;
            float dist = toActual.Length();
            float rayDist = MathF.Max(10f, desiredDist > 1e-3f ? desiredDist : dist);
            Vector3 aimPt = shooterEyePos + slewedDir * rayDist;
            aimX = aimPt.X;
            aimY = aimPt.Y;
            aimZ = aimPt.Z;

            Vector3 desiredDir = desiredDist > 1e-4f ? toDesired / desiredDist : slewedDir;
            float aimToDesiredErr = MathF.Acos(Math.Clamp(Vector3.Dot(slewedDir, desiredDir), -1f, 1f));

            Vector3 actualDir = dist > 1e-4f ? toActual / dist : slewedDir;
            Vector3 effectiveTargetVel = targetVel;
            if (effectiveTargetVel.LengthSquared() < 1e-4f)
            {
                effectiveTargetVel = new Vector3(tracker.EstVelX, tracker.EstVelY, tracker.EstVelZ);
            }
            Vector3 perpVel = effectiveTargetVel - actualDir * Vector3.Dot(effectiveTargetVel, actualDir);
            float vPerp = perpVel.Length();
            float crossOmega = vPerp / MathF.Max(8f, dist);

            float acquireBloom = applyAcquireSettle
                ? 0.038f * MathF.Exp(-tracker.TargetAcquireAgeSec / AcquireSettleDurationSec)
                : 0f;

            tracker.DynamicSpreadRad = Math.Clamp(
                0.0035f +
                acquireBloom +
                crossOmega * 0.14f +
                shooterSpeed * 0.00050f +
                MathF.Abs(shooterYawRate) * 0.008f +
                (spec.IsVtol ? 0.006f : 0f) +
                MathF.Max(0f, dist - 120f) * 0.000045f,
                0.0035f,
                0.195f);

            wantFire = dist <= maxFireRange && aimToDesiredErr <= maxFireConeRad;
        }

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
            UpdateVisualEstimate(ref tracker, targetId, targetAimPos, dt);

            if (!targetAimPos.HasValue)
            {
                StepTurretIdle(
                    ref tracker,
                    spec,
                    shooterCoreHp,
                    shooterMaxCoreHp,
                    shooterEyePos,
                    shooterYaw,
                    dt,
                    out aimX,
                    out aimY,
                    out aimZ);
                wantFire = false;
                return;
            }

            Vector3 targetPos = targetAimPos.Value;
            float dist = (targetPos - shooterEyePos).Length();
            float leadTime = 0.22f * Math.Clamp(dist / 120f, 0f, 1f);
            Vector3 leadPos = new Vector3(tracker.EstPosX, tracker.EstPosY, tracker.EstPosZ) +
                              new Vector3(tracker.EstVelX, tracker.EstVelY, tracker.EstVelZ) * leadTime;

            StepTurretAndGunnerySpread(
                ref tracker,
                spec,
                shooterCoreHp,
                shooterMaxCoreHp,
                shooterEyePos,
                shooterSpeed,
                shooterYawRate,
                desiredAimPos: leadPos,
                actualTargetPos: targetPos,
                targetVel: targetVel,
                dt: dt,
                maxFireRange: maxFireRange,
                out aimX,
                out aimY,
                out aimZ,
                out wantFire,
                maxFireConeRad: 0.24f,
                applyAcquireSettle: false);
        }
    }

    public static class MatchRules
    {
        public const float VtolDefaultHoverAgl = 10.0f;
        public const float WaterWadingMaxAglMeters = 0.75f;
        public const float WaterBridgeDeckClearanceMeters = 0.55f;
        public const float WaterWadingWheeledSpeedScale = 0.65f;
        public const float WaterWadingTrackedSpeedScale = 0.72f;
        public const float WaterWadingWalkerSpeedScale = 0.70f;
        public const float WaterWadingLinearDragRate = 1.4f;
        public const float WaterWadingCoolingMultiplier = 1.85f;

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
        public const byte MaxStoredNanokits = MatchState.MaxStoredNanokits;
        public const byte MaxStoredRepairPatches = MatchState.MaxStoredRepairPatches;
        public const float RepairChannelMaxHorizSpeedMps = MatchState.RepairChannelMaxHorizSpeedMps;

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
                c.DriveDriftSnapTimer = 0f;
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
                human.DriveDriftSnapTimer = 0f;
                human.HoldChassisSwapCmd = false;
                human.PreferredChassisSwapDropId = null;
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

            if (!human.IsInDropPod)
            {
                human.HoldChassisSwapCmd = input.InteractHold;
                human.PreferredChassisSwapDropId = input.ExplicitDropId != 0 ? input.ExplicitDropId : null;
                if (input.InteractPickup)
                {
                    state.TryInteractModuleDrop(contenderId, input.ExplicitDropId != 0 ? input.ExplicitDropId : null);
                }
                if (input.UseRepairPatch || input.UseNanokit)
                {
                    if (input.UseRepairSeq == 0 || input.UseRepairSeq != human.LastAppliedUseRepairSeq)
                    {
                        if (input.UseRepairSeq != 0)
                        {
                            human.LastAppliedUseRepairSeq = input.UseRepairSeq;
                        }
                        bool started = false;
                        if (input.UseNanokit)
                        {
                            started = state.TryStartStoredRepairChannel(contenderId, FieldRepairKind.InstantCoreKit);
                        }
                        if (!started && input.UseRepairPatch)
                        {
                            state.TryStartStoredRepairChannel(contenderId, FieldRepairKind.SlowPatch);
                        }
                    }
                }
            }
            else
            {
                human.HoldChassisSwapCmd = false;
                human.PreferredChassisSwapDropId = null;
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
                bot.DriveDriftSnapTimer = 0f;
                bot.HoldChassisSwapCmd = false;
                bot.PreferredChassisSwapDropId = null;
                return;
            }

            if (bot.IsInDropPod)
            {
                bot.HoldChassisSwapCmd = false;
                bot.PreferredChassisSwapDropId = null;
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

            bot.HoldChassisSwapCmd = decision.HoldChassisSwap;
            bot.PreferredChassisSwapDropId = decision.PreferredSwapDropId;

            if (decision.InteractPickup)
            {
                state.TryInteractModuleDrop(contenderId, decision.PreferredSwapDropId);
            }

            if (decision.UseNanokit)
            {
                state.TryStartStoredRepairChannel(contenderId, FieldRepairKind.InstantCoreKit);
            }
            else if (decision.UseRepairPatch)
            {
                state.TryStartStoredRepairChannel(contenderId, FieldRepairKind.SlowPatch);
            }
        }

        public static void ApplySpectatorDecision(MatchState state, SpectatorState spec, in Bots.BotDecision decision)
        {
            _ = state;
            if (!spec.Alive)
            {
                spec.ResetCommands();
                return;
            }

            float sanitizedThrottle = SanitizeFiniteClamp(decision.Throttle, -1f, 1f);
            float sanitizedSteer = SanitizeFiniteClamp(decision.Steer, -1f, 1f);
            float sanitizedVert = SanitizeFiniteClamp(decision.VerticalThrottle, -1f, 1f);
            spec.ThrottleCmd = sanitizedThrottle;
            spec.SteerCmd = sanitizedSteer;
            spec.VerticalThrottleCmd = sanitizedVert;
            spec.AimX = SanitizeAimCoord(decision.AimWorldX, spec.AimX, spec.X);
            spec.AimY = float.IsFinite(decision.AimWorldY) ? Math.Clamp(decision.AimWorldY, -MaxAimWorldCoord, MaxAimWorldCoord) : float.NaN;
            spec.AimZ = SanitizeAimCoord(decision.AimWorldZ, spec.AimZ, spec.Z);

            bool scrambleCommanded = ContenderScramble.IsScrambleCommanded(
                spec.Grid.Spec, sanitizedVert, sanitizedThrottle, sanitizedSteer);
            spec.BrakeCmd = scrambleCommanded ? false : decision.Brake;

            // Unconditional safety invariant: Neutral spectators may never fire weapons.
            if (spec.Stance == SpectatorStance.Neutral)
            {
                spec.FireCmd = false;
                spec.FireGroupMaskCmd = 0;
                spec.AimTracker.HasTarget = false;
                spec.AimTracker.TargetId = -1;
            }
            else
            {
                byte fireMask = decision.Fire
                    ? (decision.FireGroupMask != 0
                        ? WeaponGroupRules.SanitizeCommandMask(decision.FireGroupMask)
                        : WeaponGroupRules.AllGroupsMask)
                    : (byte)0;
                spec.FireGroupMaskCmd = fireMask;
                spec.FireCmd = fireMask != 0;
                spec.AimTracker.HasTarget = decision.DiagnosticTargetContenderId.HasValue;
                spec.AimTracker.TargetId = decision.DiagnosticTargetContenderId ?? -1;
            }

            spec.DynamicAimSpreadRad = SanitizeFiniteClamp(decision.ExtraSpreadRad, 0f, MathF.PI);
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

        public static int RollFreshRandomSeed() => Random.Shared.Next(1, int.MaxValue);

        public static float GetModulePowerScore(ModuleSpec mod)
        {
            if (mod.EffectivePowerScore > 0f)
            {
                return mod.EffectivePowerScore;
            }

            float alpha = mod.WeaponDamage * MathF.Max(1, mod.BurstCount);
            float dps = alpha / MathF.Max(0.15f, mod.FireCooldown);
            float score = 0.65f * dps + 0.35f * alpha;
            return mod.IsWideArc ? score * 0.38f : score;
        }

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

        // ---------------- WHEELED ACKERMANN STEERING & HANDBRAKE DRIFT ----------------

        public const float WheeledHandbrakeDriftMinSpeedMps = 8.0f;

        public static float GetWheeledWheelbaseM(ChassisSpec spec) => spec.Id.ToLowerInvariant() switch
        {
            "jackal" => 2.20f,
            "mule" => 2.92f,
            "mammoth" => 3.22f,
            _ => MathF.Max(1.4f, 1.25f * spec.HalfLength)
        };

        public static float GetWheeledMaxSteerRad(string? chassisId)
        {
            float deg = chassisId?.ToLowerInvariant() switch
            {
                "jackal" => 32f,
                "mule" => 30f,
                "mammoth" => 28f,
                _ => 28f
            };
            return deg * (MathF.PI / 180f);
        }

        public static float GetWheeledMaxSteerRad(ChassisSpec spec) =>
            GetWheeledMaxSteerRad(spec.Id);

        public static float GetWheeledMinTurningRadiusM(ChassisSpec spec)
        {
            float wheelbase = GetWheeledWheelbaseM(spec);
            float tanMax = MathF.Max(1e-3f, MathF.Tan(GetWheeledMaxSteerRad(spec)));
            return wheelbase / tanMax;
        }

        public static float GetWheeledSteerJointScale(string? jointId)
        {
            if (!string.IsNullOrEmpty(jointId) &&
                (jointId.EndsWith("fl2", StringComparison.OrdinalIgnoreCase) ||
                 jointId.EndsWith("fr2", StringComparison.OrdinalIgnoreCase)))
            {
                return 0.64f;
            }
            return 1.0f;
        }

        public const float JackalMaxReverseSpeedMps = 11.5f;

        public static float GetGroundReverseMaxSpeed(ChassisSpec spec, float forwardMaxSpeed)
        {
            float clampedForward = MathF.Max(0.5f, forwardMaxSpeed);
            return string.Equals(spec.Id, "jackal", StringComparison.OrdinalIgnoreCase)
                ? MathF.Min(clampedForward, JackalMaxReverseSpeedMps)
                : clampedForward;
        }

        public static float ComputeWheeledTargetYawRate(
            ChassisSpec spec,
            float signedForwardSpeed,
            float steerCmd,
            float effectiveTurnRate,
            float gripScale = 1f)
        {
            float absSpeed = MathF.Abs(signedForwardSpeed);
            float speedGate = Math.Clamp((absSpeed - 0.08f) / (0.25f - 0.08f), 0f, 1f);
            if (speedGate <= 0f)
            {
                return 0f;
            }

            float clampedSteer = Math.Clamp(steerCmd, -1f, 1f);
            // Smooth high-speed steering damping above 18 m/s so dune runs stay progressive.
            float highSpeedSteerScale = absSpeed > 18f
                ? Math.Clamp(1f - ((absSpeed - 18f) / 18f) * 0.45f, 0.55f, 1f)
                : 1f;
            float highSpeedYawCapScale = absSpeed > 18f
                ? Math.Clamp(1f - ((absSpeed - 18f) / 18f) * 0.30f, 0.70f, 1f)
                : 1f;
            float delta = clampedSteer * highSpeedSteerScale * GetWheeledMaxSteerRad(spec);
            float wheelbase = GetWheeledWheelbaseM(spec);
            float omegaKin = -(signedForwardSpeed / wheelbase) * MathF.Tan(delta) * speedGate;

            float clampedGrip = Math.Clamp(gripScale, 0.35f, 1f);
            float maxLatAccel = Math.Clamp(14f + effectiveTurnRate * 2.5f, 18f, 30f) * clampedGrip;
            float omegaGrip = MathF.Min(effectiveTurnRate, maxLatAccel / MathF.Max(absSpeed, 0.5f)) * highSpeedYawCapScale;
            return Math.Clamp(omegaKin, -omegaGrip, omegaGrip);
        }

        public const float WalkerCentripetalKneeSpeedMps = 5.0f;

        public static float ComputeWalkerMaxCentripetalAccel(ChassisSpec spec, float gripScale = 1f)
        {
            // Monotonic by chassis mass & base turn rate: ~23 m/s^2 for light Kestrel down to ~12 m/s^2 for heavy Bastion
            float massTons = MathF.Max(0.5f, spec.MassKg / 1000f);
            float turnFactor = Math.Clamp(spec.BaseTurnRate / 3.0f, 0.55f, 1.45f);
            float rawLatAccel = (19.0f / MathF.Pow(massTons / 2.2f, 0.40f)) * (0.52f + 0.48f * turnFactor);
            float clampedGrip = Math.Clamp(gripScale, 0.35f, 1f);
            return Math.Clamp(rawLatAccel, 11.8f, 24.5f) * clampedGrip;
        }

        public static float ComputeWalkerMaxCentripetalYawRate(
            ChassisSpec spec,
            float horizSpeed,
            float effectiveTurnRate,
            float gripScale = 1f,
            bool isScrambling = false)
        {
            if (!float.IsFinite(effectiveTurnRate) || effectiveTurnRate <= 0f)
            {
                return 0f;
            }
            float absSpeed = float.IsFinite(horizSpeed) ? MathF.Abs(horizSpeed) : 0f;
            if (isScrambling || absSpeed <= 0.35f)
            {
                return effectiveTurnRate;
            }
            float maxLatAccel = ComputeWalkerMaxCentripetalAccel(spec, gripScale);
            float omegaCentripetal = maxLatAccel / MathF.Max(absSpeed, WalkerCentripetalKneeSpeedMps);
            return MathF.Min(effectiveTurnRate, omegaCentripetal);
        }

        public static float ComputeWalkerTargetYawRate(
            ChassisSpec spec,
            float horizSpeed,
            float steerCmd,
            float effectiveTurnRate,
            float gripScale = 1f,
            bool isScrambling = false)
        {
            float clampedSteer = float.IsFinite(steerCmd) ? Math.Clamp(steerCmd, -1f, 1f) : 0f;
            float maxOmega = ComputeWalkerMaxCentripetalYawRate(spec, horizSpeed, effectiveTurnRate, gripScale, isScrambling);
            return -clampedSteer * maxOmega;
        }

        public static bool IsWheeledHandbrakeDrifting(
            ChassisSpec spec,
            bool brakeCmd,
            float horizSpeed,
            float forwardSpeed,
            sbyte driveGearSign,
            float throttleCmd,
            float steerCmd,
            int groundedCorners,
            bool scrambleActive)
        {
            return spec.Mobility == MobilityKind.Wheeled &&
                   !scrambleActive &&
                   brakeCmd &&
                   groundedCorners > 0 &&
                   horizSpeed > WheeledHandbrakeDriftMinSpeedMps &&
                   MathF.Abs(steerCmd) > 0.10f &&
                   throttleCmd >= -0.10f &&
                   driveGearSign >= 0 &&
                   forwardSpeed > 1.0f;
        }

        public static float ComputeWheeledDriftTargetYawRate(
            ChassisSpec spec,
            float steerCmd,
            float effectiveTurnRate,
            float gripScale = 1f)
        {
            float clampedSteer = Math.Clamp(steerCmd, -1f, 1f);
            float agilityMult = string.Equals(spec.Id, "jackal", StringComparison.OrdinalIgnoreCase) ? 1.12f : 0.78f;
            float gripFactor = Math.Clamp(gripScale, 0.55f, 1f);
            return -clampedSteer * effectiveTurnRate * agilityMult * gripFactor;
        }

        public const float VtolStrafeSpeedScale = 0.85f;

        public static Vector3 ComputeVtolWishHorizontalVelocity(
            Vector3 forward,
            Vector3 right,
            float throttleCmd,
            float steerCmd,
            float maxSpeed,
            out float effThrottle,
            out float effSteer)
        {
            float thr = float.IsFinite(throttleCmd) ? Math.Clamp(throttleCmd, -1f, 1f) : 0f;
            float str = float.IsFinite(steerCmd) ? Math.Clamp(steerCmd, -1f, 1f) : 0f;
            float hypot = MathF.Sqrt(thr * thr + str * str);
            if (hypot > 1f)
            {
                thr /= hypot;
                str /= hypot;
            }
            effThrottle = thr;
            effSteer = str;

            if (!float.IsFinite(maxSpeed) || maxSpeed <= 0f)
            {
                return Vector3.Zero;
            }

            Vector3 wish = forward * (effThrottle * maxSpeed) + right * (effSteer * maxSpeed * VtolStrafeSpeedScale);
            wish.Y = 0f;
            float wishLenSq = wish.LengthSquared();
            if (wishLenSq > maxSpeed * maxSpeed)
            {
                wish *= maxSpeed / MathF.Sqrt(wishLenSq);
            }
            return wish;
        }

        public static float ComputeVtolTargetYawRate(
            ChassisSpec spec,
            float hullYaw,
            float aimX,
            float aimZ,
            float posX,
            float posZ,
            float effectiveTurnRate)
        {
            if (!float.IsFinite(hullYaw) ||
                !float.IsFinite(aimX) || !float.IsFinite(aimZ) ||
                !float.IsFinite(posX) || !float.IsFinite(posZ) ||
                !float.IsFinite(effectiveTurnRate) ||
                effectiveTurnRate <= 0f)
            {
                return 0f;
            }

            float dx = aimX - posX;
            float dz = aimZ - posZ;
            float distSq = dx * dx + dz * dz;
            if (distSq < 1e-4f)
            {
                return 0f;
            }

            float dist = MathF.Sqrt(distSq);
            float proxScale = Math.Clamp((dist - 1.5f) / 4.0f, 0f, 1f);
            if (proxScale <= 0f)
            {
                return 0f;
            }

            float aimYaw = MathF.Atan2(dx, dz);
            float yawErr = NormalizeAngle(aimYaw - hullYaw);
            float absErr = MathF.Abs(yawErr);
            if (absErr <= 0.002f)
            {
                return 0f;
            }

            float yawMassFactor = Math.Clamp(MathF.Pow(1400f / MathF.Max(600f, spec.MassKg), 0.42f), 0.42f, 1.35f);
            float brakeDecel = Math.Clamp(effectiveTurnRate * (4.1f * yawMassFactor), 5.5f, 26.0f) * 0.40f;
            float stopLimitedOmega = MathF.Sqrt(2f * brakeDecel * absErr);
            float linearGain = 9.0f * MathF.Min(1.0f, yawMassFactor * 0.75f);
            float linearOmega = linearGain * absErr;
            float maxOmega = effectiveTurnRate * proxScale;
            float omegaMag = MathF.Min(maxOmega, MathF.Min(linearOmega, stopLimitedOmega));
            return MathF.CopySign(omegaMag, yawErr);
        }
    }
}
