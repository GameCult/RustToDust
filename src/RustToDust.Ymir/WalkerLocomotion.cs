using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using RustToDust.Core;
using Ymir.Box3D;

namespace RustToDust.Ymir
{
    public struct WalkerJointActuator
    {
        public WalkerLegAngles Theta;
        public WalkerLegAngles Omega;
    }

    public struct WalkerCheckpoint
    {
        public int GeomLegCount;
        public float GeomScale;
        public bool Initialized;
        public int StanceGroup;
        public float SwingTime;
        public float SwingPhase;
        public float SimTime;
        public bool Grounded;
        public bool WasGrounded;
        public bool IsAirborne;
        public bool WasAirborne;
        public Vector3 GroundNormal;
        public float ImpactVelY;
        public float PrevVelY;
        public float PostStepVelY;
        public bool PostStepGrounded;
        public bool PendingExternalImpulse;
        public bool PreStepHadUpwardImpulse;
        public bool InExternalBlastArc;
        public float BlastArcMaxVy;
        public Vector3 PrevHorizVel;
        public float MaxFootSlipM;
        public Vector3 PelvisOffset;
        public float CompressionY;
        public float CompressionVelY;
        public float LeanPitch;
        public float LeanPitchVel;
        public float LeanRoll;
        public float LeanRollVel;
        public bool DidStepUp;
        public bool FirstStepFromIdle;
        public Vector3 StepRestorePos;
        public float StepDeltaY;
        public bool IsScrambling;
        public bool IsScrambleClimbing;
        public float ScrambleTargetTopY;
        public Vector3 ScrambleDir;
        public float ScrambleClimbTimer;
        public float LastScrambleEndedAt;
        public Vector3 CommittedDriveDir;
        public float ReversalHoldTimer;
        public float IdleSettleTimer;
        public float BrakingWeightBias;
        public LegArray4<bool> Planted;
        public LegArray4<Vector3> FootSole;
        public LegArray4<Vector3> SwingStartSole;
        public LegArray4<Vector3> SwingTargetSole;
        public LegArray4<Vector3> FootNormal;
        public LegArray4<Vector3> SwingStartNormal;
        public LegArray4<Vector3> SwingTargetNormal;
        public LegArray4<float> LoadG;
        public LegArray4<WalkerJointActuator> Actuators;
        public LegArray4<WalkerLegAngles> PrevTargetAngles;
        public bool HasPrevTarget;
        public WalkerVisualSnapshot PrevSnap;
        public WalkerVisualSnapshot CurrSnap;
    }

    public sealed class WalkerState
    {
        public const float ArenaGravity = 20f;
        public const float MaxWalkableNormalY = 0.819152f; // cos(35 deg)
        public const float MaxCliffGuardNormalY = 0.707107f; // cos(45 deg) - guards steep cliffs while letting 1-pixel Sion DEM creases climb smoothly
        public const float MaxStepUpM = 0.65f;
        public const float MaxStepDownM = 0.75f;
        public const float SkinLiftM = 0.045f; // >= 0.035-0.04 m to clear resting B3_LINEAR_SLOP

        public WalkerGeometrySpec Geom { get; private set; }
        public float GeomScale { get; private set; }
        public bool Initialized { get; private set; }

        public int StanceGroup;
        public float SwingTime;
        public float SwingPhase;
        public float SimTime;
        public bool Grounded;
        public bool WasGrounded;
        public bool IsAirborne;
        public bool WasAirborne;
        public Vector3 GroundNormal = Vector3.UnitY;
        public float ImpactVelY;
        public float PrevVelY;
        public float PostStepVelY;
        public bool PostStepGrounded;
        public bool PendingExternalImpulse;
        public bool PreStepHadUpwardImpulse;
        public bool InExternalBlastArc;
        public float BlastArcMaxVy;
        public Vector3 PrevHorizVel;
        public float MaxFootSlipM;
        public Vector3 PelvisOffset;
        public float CompressionY;
        public float CompressionVelY;
        public float LeanPitch;
        public float LeanPitchVel;
        public float LeanRoll;
        public float LeanRollVel;
        public bool DidStepUp;
        public bool FirstStepFromIdle;
        public Vector3 StepRestorePos;
        public float StepDeltaY;
        public bool IsScrambling;
        public bool IsScrambleClimbing;
        public float ScrambleTargetTopY;
        public Vector3 ScrambleDir;
        public float ScrambleClimbTimer;
        public float LastScrambleEndedAt;
        public Vector3 CommittedDriveDir;
        public float ReversalHoldTimer;
        public float IdleSettleTimer;
        public float BrakingWeightBias;

        public LegArray4<bool> Planted;
        public LegArray4<Vector3> FootSole;
        public LegArray4<Vector3> SwingStartSole;
        public LegArray4<Vector3> SwingTargetSole;
        public LegArray4<Vector3> FootNormal;
        public LegArray4<Vector3> SwingStartNormal;
        public LegArray4<Vector3> SwingTargetNormal;
        public LegArray4<float> LoadG;
        public LegArray4<WalkerJointActuator> Actuators;
        public LegArray4<WalkerLegAngles> PrevTargetAngles;
        public bool HasPrevTarget;

        public WalkerVisualSnapshot PrevSnap;
        public WalkerVisualSnapshot CurrSnap;

        public WalkerState(ChassisSpec spec)
        {
            Geom = WalkerGeometrySpec.GetForChassis(spec.Id);
            GeomScale = Geom.ModelHalfHeight > 1e-4f ? spec.HalfHeight / Geom.ModelHalfHeight : 1f;
        }

        public void TranslateHoriz(float dx, float dz)
        {
            var delta = new Vector3(dx, 0f, dz);
            for (int i = 0; i < Geom.LegCount; i++)
            {
                FootSole[i] += delta;
                SwingStartSole[i] += delta;
                SwingTargetSole[i] += delta;
            }
        }

        public void InitializePose(
            Vector3 comPos,
            Quaternion qBody,
            float mass,
            TerrainField terrain,
            Box3DSoaWorld? world = null,
            int selfLane = -1)
        {
            int n = Geom.LegCount;
            StanceGroup = 0;
            SwingTime = 0f;
            SwingPhase = 0f;
            SimTime = 0f;
            MaxFootSlipM = 0f;
            PelvisOffset = Vector3.Zero;
            CompressionY = 0f;
            CompressionVelY = 0f;
            LeanPitch = 0f;
            LeanPitchVel = 0f;
            LeanRoll = 0f;
            LeanRollVel = 0f;
            ImpactVelY = 0f;
            PrevVelY = 0f;
            PostStepVelY = 0f;
            PostStepGrounded = Grounded;
            PendingExternalImpulse = false;
            PreStepHadUpwardImpulse = false;
            PrevHorizVel = Vector3.Zero;
            DidStepUp = false;
            FirstStepFromIdle = true;
            StepRestorePos = comPos;
            StepDeltaY = 0f;
            IsScrambling = false;
            IsScrambleClimbing = false;
            ScrambleTargetTopY = 0f;
            ScrambleDir = Vector3.Zero;
            ScrambleClimbTimer = 0f;
            LastScrambleEndedAt = -10f;
            CommittedDriveDir = Vector3.Zero;
            ReversalHoldTimer = 0f;
            IdleSettleTimer = 0f;
            BrakingWeightBias = 0f;

            Quaternion qYaw = WalkerLocomotion.ExtractYawQuaternion(qBody);
            float rideH = Geom.ModelRideHeight * GeomScale;
            var centerHit = WalkerLocomotion.SampleGroundAt(terrain, world, comPos.X, comPos.Z, comPos.Y + 0.5f, 0.25f);
            float expectedSlopedRideH = rideH + 0.35f * GeomScale * Math.Clamp(1f / MathF.Max(0.75f, centerHit.Normal.Y) - 1f, 0f, 0.5f);
            float bottomClearance = (comPos.Y - expectedSlopedRideH) - centerHit.SurfaceY;
            Grounded = centerHit.Hit && centerHit.Normal.Y >= MaxCliffGuardNormalY && bottomClearance <= 0.22f;
            WasGrounded = Grounded;
            IsAirborne = !Grounded;
            WasAirborne = IsAirborne;
            GroundNormal = centerHit.Hit ? centerHit.Normal : Vector3.UnitY;

            for (int i = 0; i < n; i++)
            {
                Vector3 restLocal = new(Geom.Legs[i].RestFootXZ.X * GeomScale, 0f, Geom.Legs[i].RestFootXZ.Y * GeomScale);
                Vector3 worldPos = comPos + Vector3.Transform(restLocal, qYaw);
                var gHit = WalkerLocomotion.SampleGroundAt(terrain, world, worldPos.X, worldPos.Z, comPos.Y + 0.6f);
                float initSoleY = gHit.SurfaceY;
                if (!Grounded)
                {
                    Vector3 hipYaw = comPos + Vector3.Transform(Geom.Legs[i].HipInCom * GeomScale, qYaw);
                    float maxHangSoleY = hipYaw.Y - (Geom.Legs[i].MaxLegReach * 0.95f + Geom.Legs[i].AnkleH) * GeomScale;
                    initSoleY = MathF.Max(gHit.SurfaceY + 0.02f * GeomScale, maxHangSoleY);
                }

                FootSole[i] = new Vector3(worldPos.X, initSoleY, worldPos.Z);
                FootNormal[i] = gHit.Normal;
                SwingStartSole[i] = FootSole[i];
                SwingTargetSole[i] = FootSole[i];
                SwingStartNormal[i] = gHit.Normal;
                SwingTargetNormal[i] = gHit.Normal;
                Planted[i] = Grounded;
                LoadG[i] = Grounded ? (n == 2 ? 1.0f : 0.65f) : 0f;
            }

            if (Grounded && centerHit.Normal.Y < 0.96f)
            {
                float minSoleY = float.PositiveInfinity;
                float meanSoleY = 0f;
                for (int i = 0; i < n; i++)
                {
                    meanSoleY += FootSole[i].Y;
                    if (FootSole[i].Y < minSoleY) minSoleY = FootSole[i].Y;
                }
                meanSoleY /= n;
                float slopeTarget = n == 2 ? (minSoleY - centerHit.SurfaceY) * 0.65f : (meanSoleY - centerHit.SurfaceY);
                PelvisOffset = new Vector3(0f, Math.Clamp(slopeTarget, -0.45f * GeomScale, 0.15f * GeomScale), 0f);
            }
            if (n == 4 && Grounded)
            {
                // Pre-align dorsal quadruped visual pitch/roll & pelvis height to 4-foot support plane at t=0
                Vector3 fwd = Vector3.Transform(Vector3.UnitZ, qYaw);
                fwd.Y = 0f;
                fwd = fwd.LengthSquared() > 1e-5f ? Vector3.Normalize(fwd) : Vector3.UnitZ;
                Vector3 right = Vector3.Cross(fwd, Vector3.UnitY);

                Vector3 vFront = 0.5f * (FootSole[0] + FootSole[1]) - 0.5f * (FootSole[2] + FootSole[3]);
                Vector3 vLeft = 0.5f * (FootSole[0] + FootSole[2]) - 0.5f * (FootSole[1] + FootSole[3]);
                Vector3 polyNorm = Vector3.Cross(vFront, vLeft);
                if (polyNorm.Y < 0f) polyNorm = -polyNorm;
                polyNorm = polyNorm.LengthSquared() > 1e-4f ? Vector3.Normalize(polyNorm) : GroundNormal;

                float maxSlopeRad = 0.20943951f; // 12 deg
                LeanPitch = Math.Clamp(MathF.Asin(Math.Clamp(Vector3.Dot(fwd, polyNorm), -0.45f, 0.45f)) * 0.75f, -maxSlopeRad, maxSlopeRad);
                LeanRoll = Math.Clamp(MathF.Asin(Math.Clamp(Vector3.Dot(right, polyNorm), -0.40f, 0.40f)) * 0.75f, -maxSlopeRad, maxSlopeRad);
                float meanSoleY = 0.25f * (FootSole[0].Y + FootSole[1].Y + FootSole[2].Y + FootSole[3].Y);
                PelvisOffset = new Vector3(0f, Math.Clamp(meanSoleY - centerHit.SurfaceY, -0.40f * GeomScale, 0.40f * GeomScale), 0f);
            }

            Quaternion qTotal = Quaternion.Normalize(qYaw * Quaternion.CreateFromYawPitchRoll(0f, LeanPitch, LeanRoll));
            Vector3 pelvisShift = Vector3.Transform(PelvisOffset, qYaw);

            PostStepGrounded = Grounded;
            for (int i = 0; i < n; i++)
            {
                Vector3 hipWorld = comPos + pelvisShift + Vector3.Transform(Geom.Legs[i].HipInCom * GeomScale, qTotal);
                Vector3 sole = FootSole[i];
                if (WalkerLocomotion.ClampSoleToReach(
                        hipWorld,
                        Geom.Legs[i].AnkleH * GeomScale,
                        Geom.Legs[i].MaxLegReach * GeomScale * 0.96f,
                        comPos,
                        terrain,
                        world,
                        comPos.Y + 0.6f,
                        ref sole,
                        out Vector3 clampedN))
                {
                    FootSole[i] = sole;
                    FootNormal[i] = clampedN;
                    SwingStartSole[i] = sole;
                    SwingTargetSole[i] = sole;
                    SwingStartNormal[i] = clampedN;
                    SwingTargetNormal[i] = clampedN;
                }
                Vector3 ankleWorld = FootSole[i] + FootNormal[i] * (Geom.Legs[i].AnkleH * GeomScale);
                WalkerLegAngles initAng = WalkerLocomotion.SolveLegTargetAngles(Geom, GeomScale, i, hipWorld, qTotal, ankleWorld, FootNormal[i], 0f);
                Actuators[i] = new WalkerJointActuator
                {
                    Theta = initAng,
                    Omega = default
                };
                PrevTargetAngles[i] = initAng;
            }

            CurrSnap = BuildSnapshot(comPos, qYaw, mass);
            PrevSnap = CurrSnap;
            InExternalBlastArc = false;
            BlastArcMaxVy = 0f;
            HasPrevTarget = true;
            Initialized = true;
        }

        public void SnapshotPrev()
        {
            PrevSnap = CurrSnap;
        }

        public WalkerCheckpoint CaptureCheckpoint() => new()
        {
            GeomLegCount = Geom.LegCount,
            GeomScale = GeomScale,
            Initialized = Initialized,
            StanceGroup = StanceGroup,
            SwingTime = SwingTime,
            SwingPhase = SwingPhase,
            SimTime = SimTime,
            Grounded = Grounded,
            WasGrounded = WasGrounded,
            IsAirborne = IsAirborne,
            WasAirborne = WasAirborne,
            GroundNormal = GroundNormal,
            ImpactVelY = ImpactVelY,
            PrevVelY = PrevVelY,
            PostStepVelY = PostStepVelY,
            PostStepGrounded = PostStepGrounded,
            PendingExternalImpulse = PendingExternalImpulse,
            PreStepHadUpwardImpulse = PreStepHadUpwardImpulse,
            InExternalBlastArc = InExternalBlastArc,
            BlastArcMaxVy = BlastArcMaxVy,
            PrevHorizVel = PrevHorizVel,
            MaxFootSlipM = MaxFootSlipM,
            PelvisOffset = PelvisOffset,
            CompressionY = CompressionY,
            CompressionVelY = CompressionVelY,
            LeanPitch = LeanPitch,
            LeanPitchVel = LeanPitchVel,
            LeanRoll = LeanRoll,
            LeanRollVel = LeanRollVel,
            DidStepUp = DidStepUp,
            FirstStepFromIdle = FirstStepFromIdle,
            StepRestorePos = StepRestorePos,
            StepDeltaY = StepDeltaY,
            IsScrambling = IsScrambling,
            IsScrambleClimbing = IsScrambleClimbing,
            ScrambleTargetTopY = ScrambleTargetTopY,
            ScrambleDir = ScrambleDir,
            ScrambleClimbTimer = ScrambleClimbTimer,
            LastScrambleEndedAt = LastScrambleEndedAt,
            CommittedDriveDir = CommittedDriveDir,
            ReversalHoldTimer = ReversalHoldTimer,
            IdleSettleTimer = IdleSettleTimer,
            BrakingWeightBias = BrakingWeightBias,
            Planted = Planted,
            FootSole = FootSole,
            SwingStartSole = SwingStartSole,
            SwingTargetSole = SwingTargetSole,
            FootNormal = FootNormal,
            SwingStartNormal = SwingStartNormal,
            SwingTargetNormal = SwingTargetNormal,
            LoadG = LoadG,
            Actuators = Actuators,
            PrevTargetAngles = PrevTargetAngles,
            HasPrevTarget = HasPrevTarget,
            PrevSnap = PrevSnap,
            CurrSnap = CurrSnap
        };

        public void RestoreCheckpoint(in WalkerCheckpoint cp)
        {
            Initialized = cp.Initialized;
            StanceGroup = cp.StanceGroup;
            SwingTime = cp.SwingTime;
            SwingPhase = cp.SwingPhase;
            SimTime = cp.SimTime;
            Grounded = cp.Grounded;
            WasGrounded = cp.WasGrounded;
            IsAirborne = cp.IsAirborne;
            WasAirborne = cp.WasAirborne;
            GroundNormal = cp.GroundNormal;
            ImpactVelY = cp.ImpactVelY;
            PrevVelY = cp.PrevVelY;
            PostStepVelY = cp.PostStepVelY;
            PostStepGrounded = cp.PostStepGrounded;
            PendingExternalImpulse = cp.PendingExternalImpulse;
            PreStepHadUpwardImpulse = cp.PreStepHadUpwardImpulse;
            InExternalBlastArc = cp.InExternalBlastArc;
            BlastArcMaxVy = cp.BlastArcMaxVy;
            PrevHorizVel = cp.PrevHorizVel;
            MaxFootSlipM = cp.MaxFootSlipM;
            PelvisOffset = cp.PelvisOffset;
            CompressionY = cp.CompressionY;
            CompressionVelY = cp.CompressionVelY;
            LeanPitch = cp.LeanPitch;
            LeanPitchVel = cp.LeanPitchVel;
            LeanRoll = cp.LeanRoll;
            LeanRollVel = cp.LeanRollVel;
            DidStepUp = cp.DidStepUp;
            FirstStepFromIdle = cp.FirstStepFromIdle;
            StepRestorePos = cp.StepRestorePos;
            StepDeltaY = cp.StepDeltaY;
            IsScrambling = cp.IsScrambling;
            IsScrambleClimbing = cp.IsScrambleClimbing;
            ScrambleTargetTopY = cp.ScrambleTargetTopY;
            ScrambleDir = cp.ScrambleDir;
            ScrambleClimbTimer = cp.ScrambleClimbTimer;
            LastScrambleEndedAt = cp.LastScrambleEndedAt;
            CommittedDriveDir = cp.CommittedDriveDir;
            ReversalHoldTimer = cp.ReversalHoldTimer;
            IdleSettleTimer = cp.IdleSettleTimer;
            BrakingWeightBias = cp.BrakingWeightBias;
            Planted = cp.Planted;
            FootSole = cp.FootSole;
            SwingStartSole = cp.SwingStartSole;
            SwingTargetSole = cp.SwingTargetSole;
            FootNormal = cp.FootNormal;
            SwingStartNormal = cp.SwingStartNormal;
            SwingTargetNormal = cp.SwingTargetNormal;
            LoadG = cp.LoadG;
            Actuators = cp.Actuators;
            PrevTargetAngles = cp.PrevTargetAngles;
            HasPrevTarget = cp.HasPrevTarget;
            PrevSnap = cp.PrevSnap;
            CurrSnap = cp.CurrSnap;
        }

        public void NotifyExternalUpwardImpulse(float deltaVy)
        {
            if (deltaVy > 0.25f)
            {
                PendingExternalImpulse = true;
            }
        }

        public void SyncIdleReconciledPose(
            Vector3 comPos,
            Quaternion qBody,
            Vector3 vel,
            float mass,
            TerrainField terrain,
            Box3DSoaWorld? world,
            bool isScrambling = false)
        {
            if (!Initialized)
            {
                InitializePose(comPos, qBody, mass, terrain, world);
                return;
            }

            Vector3 delta = comPos - CurrSnap.ComPos;
            Quaternion qYaw = WalkerLocomotion.ExtractYawQuaternion(qBody);
            float rideH = Geom.ModelRideHeight * GeomScale;
            var gCenter = WalkerLocomotion.SampleGroundAt(terrain, world, comPos.X, comPos.Z, comPos.Y + 0.8f);

            bool wasScrambling = IsScrambling || IsScrambleClimbing;
            if (isScrambling)
            {
                // Authoritative server scramble/hoist: never poison client prediction with InExternalBlastArc or airborne lockout
                PendingExternalImpulse = false;
                PreStepHadUpwardImpulse = false;
                InExternalBlastArc = false;
                BlastArcMaxVy = 0f;
                IsScrambling = true;
                Grounded = true;
                WasGrounded = true;
                IsAirborne = false;
                WasAirborne = false;
                if (gCenter.Hit)
                {
                    GroundNormal = gCenter.Normal;
                }
            }
            else if (wasScrambling)
            {
                IsScrambling = false;
                IsScrambleClimbing = false;
                ScrambleClimbTimer = 0f;
                LastScrambleEndedAt = SimTime;
            }

            bool hoistTailVy = wasScrambling && vel.Y <= ContenderScramble.WalkerHoistPostStepCapVy + 0.25f;
            bool hasUpwardBlast = !isScrambling && !hoistTailVy && PostStepGrounded && vel.Y > PostStepVelY + 0.65f;
            if (hasUpwardBlast)
            {
                PendingExternalImpulse = true;
                PreStepHadUpwardImpulse = true;
                BlastArcMaxVy = InExternalBlastArc ? MathF.Max(BlastArcMaxVy, vel.Y) : vel.Y;
                InExternalBlastArc = true;
            }

            bool aboveGround = (comPos.Y - rideH) > gCenter.SurfaceY + 0.18f;
            if (!isScrambling && (hasUpwardBlast || aboveGround || vel.Y > 0.65f))
            {
                Grounded = false;
                IsAirborne = true;
                WasGrounded = false;
                WasAirborne = true;
            }

            if (delta.LengthSquared() > 16f)
            {
                InitializePose(comPos, qYaw, mass, terrain, world);
                if (isScrambling)
                {
                    IsScrambling = true;
                    Grounded = true;
                    WasGrounded = true;
                    IsAirborne = false;
                    WasAirborne = false;
                    PendingExternalImpulse = false;
                    PreStepHadUpwardImpulse = false;
                    InExternalBlastArc = false;
                    BlastArcMaxVy = 0f;
                    PostStepVelY = vel.Y;
                    PostStepGrounded = true;
                }
                else if (hasUpwardBlast || aboveGround || vel.Y > 0.65f)
                {
                    Grounded = false;
                    IsAirborne = true;
                    PendingExternalImpulse = hasUpwardBlast;
                    PreStepHadUpwardImpulse = hasUpwardBlast;
                    BlastArcMaxVy = hasUpwardBlast ? vel.Y : 0f;
                    InExternalBlastArc = hasUpwardBlast;
                }
                return;
            }

            int n = Geom.LegCount;
            Vector3 pelvisShift = Vector3.Transform(PelvisOffset, qYaw);
            Quaternion qTotal = Quaternion.Normalize(qYaw * Quaternion.CreateFromYawPitchRoll(0f, LeanPitch, LeanRoll));
            float clearance = IsAirborne ? 0.02f * GeomScale : 0f;
            for (int i = 0; i < n; i++)
            {
                if (IsAirborne)
                {
                    Planted[i] = false;
                    FootSole[i] += delta;
                }
                var under = WalkerLocomotion.SampleGroundAt(terrain, world, FootSole[i].X, FootSole[i].Z, comPos.Y + 0.8f);
                if (FootSole[i].Y < under.SurfaceY + clearance)
                {
                    FootSole[i].Y = under.SurfaceY + clearance;
                }
                Vector3 hipW = comPos + pelvisShift + Vector3.Transform(Geom.Legs[i].HipInCom * GeomScale, qTotal);
                Vector3 sole = FootSole[i];
                if (WalkerLocomotion.ClampSoleToReach(
                        hipW,
                        Geom.Legs[i].AnkleH * GeomScale,
                        Geom.Legs[i].MaxLegReach * GeomScale * 0.99f,
                        comPos,
                        terrain,
                        world,
                        comPos.Y + 0.8f,
                        ref sole,
                        out Vector3 clampedN))
                {
                    FootSole[i] = sole;
                    FootNormal[i] = clampedN;
                }
                SwingStartSole[i] = FootSole[i];
                SwingTargetSole[i] = FootSole[i];
                if (IsAirborne)
                {
                    LoadG[i] = 0f;
                }
            }

            PostStepVelY = vel.Y;
            PostStepGrounded = Grounded;
            CurrSnap = BuildSnapshot(comPos, qYaw, mass);
        }

        public void SyncBodyPoseOnly(Vector3 comPos, Quaternion qBody, float mass)
        {
            Quaternion qYaw = WalkerLocomotion.ExtractYawQuaternion(qBody);
            CurrSnap.ComPos = comPos;
            CurrSnap.ComRot = qYaw;
            CurrSnap.PelvisOffset = PelvisOffset;
            CurrSnap.LeanPitch = LeanPitch;
            CurrSnap.LeanRoll = LeanRoll;
            for (int i = 0; i < Geom.LegCount; i++)
            {
                CurrSnap.LoadG[i] = LoadG[i];
            }
        }

        public void AddRecoilImpulse(Vector3 shotDirWorld, Quaternion qBody, float weaponDamage)
        {
            if (!Initialized)
            {
                return;
            }
            Quaternion qYaw = WalkerLocomotion.ExtractYawQuaternion(qBody);
            Vector3 shotLocal = Vector3.Transform(shotDirWorld, Quaternion.Conjugate(qYaw));
            float impulseMag = Math.Clamp(weaponDamage / 55f, 0.15f, 1.80f);
            // Firing forward (+Z) kicks torso backward (-Pitch around +X); lateral shots roll opposite shot direction
            LeanPitchVel = Math.Clamp(LeanPitchVel - shotLocal.Z * impulseMag * 1.15f, -2.0f, 2.0f);
            LeanRollVel = Math.Clamp(LeanRollVel + shotLocal.X * impulseMag * 0.90f, -2.0f, 2.0f);
            CompressionVelY = Math.Clamp(CompressionVelY - impulseMag * 0.35f, -4.5f, 2.0f);
        }

        public WalkerVisualSnapshot BuildSnapshot(Vector3 comPos, Quaternion qBody, float mass)
        {
            WalkerVisualSnapshot snap = new()
            {
                LegCount = Geom.LegCount,
                GeomScale = GeomScale,
                IsDigitigrade = Geom.IsDigitigrade,
                IsArachnidUp = Geom.IsArachnidUp,
                ComPos = comPos,
                ComRot = WalkerLocomotion.ExtractYawQuaternion(qBody),
                PelvisOffset = PelvisOffset,
                LeanPitch = LeanPitch,
                LeanRoll = LeanRoll
            };

            for (int i = 0; i < Geom.LegCount; i++)
            {
                snap.LegAngles[i] = Actuators[i].Theta;
                snap.FootNormal[i] = FootNormal[i];
                snap.LoadG[i] = LoadG[i];
            }
            return snap;
        }

        internal static Vector3 SampleTerrainNormal(TerrainField terrain, float x, float z)
        {
            var (nx, ny, nz) = terrain.SampleNormal(x, z);
            Vector3 n = new(nx, ny, nz);
            return n.LengthSquared() > 1e-6f ? Vector3.Normalize(n) : Vector3.UnitY;
        }
    }

    internal readonly record struct WalkableSurfaceHit(
        bool Hit, float SurfaceY, Vector3 Normal, bool FromStaticBoxOrMesh);

    public static class WalkerLocomotion
    {
        private const float MaxBipedLeanRad = 0.13962634f; // 8.0 deg
        private const float MaxQuadSlopeRad = 0.20943951f; // 12.0 deg
        private const float MaxQuadTotalRad = 0.25307274f; // 14.5 deg (< 15 deg)

        public static float GetRideHeight(ChassisSpec spec) => MatchRules.GetRideHeight(spec);

        public static void GetWalkerCapsuleParams(ChassisSpec spec, out float radius, out float halfLength)
        {
            float rideH = GetRideHeight(spec);
            float minPlanar = MathF.Min(spec.HalfWidth, spec.HalfLength);
            radius = Math.Clamp(minPlanar * 0.65f, 0.55f, MathF.Min(0.72f * rideH, 2.60f));
            halfLength = MathF.Max(0.05f, rideH - radius);
        }

        public static float GetWalkerCapsuleDensity(ChassisSpec spec, float radius, float halfLength)
        {
            float volume = MathF.PI * radius * radius * (2f * halfLength + (4f / 3f) * radius);
            return spec.MassKg / MathF.Max(0.1f, volume);
        }

        internal static Quaternion ExtractYawQuaternion(Quaternion q)
        {
            if (q.LengthSquared() < 1e-6f)
            {
                return Quaternion.Identity;
            }
            q = Quaternion.Normalize(q);
            Vector3 fwd = Vector3.Transform(Vector3.UnitZ, q);
            fwd.Y = 0f;
            if (fwd.LengthSquared() < 1e-6f)
            {
                return Quaternion.Identity;
            }
            float yaw = MathF.Atan2(fwd.X, fwd.Z);
            return Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
        }

        private static bool IsDesertFloorSlab(TerrainField terrain, ulong stableId) =>
            !terrain.IsHeightmapMode && stableId == ArenaSession.GroundStableId;

        private static bool IsHeightfieldStableId(ulong stableId) =>
            stableId == ArenaSession.GroundStableId ||
            Box3DPhysicsTileSync.IsHeightfieldTileStableId(stableId);

        private static bool IsBuildingOrCoverStableId(ulong stableId) =>
            (stableId >= ArenaSession.StaticBoxStableIdBase && stableId < ArenaSession.ContenderStableIdBase) ||
            (stableId >= Box3DPhysicsTileSync.BuildingTileStableIdBase &&
             stableId < Box3DPhysicsTileSync.TreeTileStableIdBase) ||
            Box3DPhysicsTileSync.IsStreetTileStableId(stableId);

        public static float ComputeSwingEnvelope(float uSwing)
        {
            float clamped = Math.Clamp(uSwing, 0f, 1f);
            return MathF.Max(0f, MathF.Sin(MathF.PI * clamped));
        }

        public static float ComputeSwingArcFactor(float legEnv) =>
            MathF.Pow(MathF.Max(0f, legEnv), 1.40f);

        private static bool IsFinite(Vector3 v) =>
            float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

        internal static WalkableSurfaceHit SampleGroundAt(
            TerrainField terrain,
            Box3DSoaWorld? world,
            float x,
            float z,
            float referenceMaxY,
            float probeRadius = 0.15f)
        {
            if (!float.IsFinite(x) || !float.IsFinite(z))
            {
                return new WalkableSurfaceHit(true, 0f, Vector3.UnitY, false);
            }

            float terrY = terrain.SampleHeight(x, z);
            Vector3 terrN = WalkerState.SampleTerrainNormal(terrain, x, z);
            if (!float.IsFinite(terrY))
            {
                terrY = 0f;
            }
            if (!IsFinite(terrN) || terrN.LengthSquared() <= 1e-6f)
            {
                terrN = Vector3.UnitY;
            }
            if (world is null || !float.IsFinite(probeRadius) || probeRadius <= 0f)
            {
                return new WalkableSurfaceHit(true, terrY, terrN, false);
            }

            float safeRefMaxY = float.IsFinite(referenceMaxY) ? referenceMaxY : terrY + probeRadius + 0.5f;
            float castTop = MathF.Max(safeRefMaxY, terrY + probeRadius + 0.5f);
            float castBottom = terrY - 2.0f;
            float spanY = castTop - castBottom;
            if (!float.IsFinite(castTop) || !float.IsFinite(spanY) || spanY < 0.05f)
            {
                return new WalkableSurfaceHit(true, terrY, terrN, false);
            }

            var hit = world.CastCapsuleClosest(
                (x, castTop, z),
                probeRadius,
                0f,
                (0f, -spanY, 0f),
                ignoreLane: -1,
                Box3DSoaQueryMask.Static);

            if (!hit.Hit ||
                IsDesertFloorSlab(terrain, hit.StableId) ||
                Box3DPhysicsTileSync.IsTreeTileStableId(hit.StableId) ||
                hit.Point.Y < terrY - 0.35f)
            {
                return new WalkableSurfaceHit(true, terrY, terrN, false);
            }

            Vector3 hitN = new(hit.Normal.X, hit.Normal.Y, hit.Normal.Z);
            hitN = hitN.LengthSquared() > 1e-6f ? Vector3.Normalize(hitN) : Vector3.UnitY;
            bool isBuildingOrCover = IsBuildingOrCoverStableId(hit.StableId);
            if (isBuildingOrCover && hit.Point.Y >= terrY - 0.05f)
            {
                return new WalkableSurfaceHit(true, hit.Point.Y, hitN, true);
            }

            if (IsHeightfieldStableId(hit.StableId))
            {
                if (terrY < hit.Point.Y - 0.05f)
                {
                    return new WalkableSurfaceHit(true, terrY, terrN, false);
                }
                return hit.Point.Y >= terrY
                    ? new WalkableSurfaceHit(true, hit.Point.Y, hitN, false)
                    : new WalkableSurfaceHit(true, terrY, terrN, false);
            }

            return new WalkableSurfaceHit(true, terrY, terrN, false);
        }

        private static bool TraceTerrainCapsuleDown(
            TerrainField terrain,
            Vector3 fromCenter,
            float spanDown,
            float radius,
            float halfLength,
            out float endCenterY,
            out Vector3 normal)
        {
            float terrY = terrain.SampleHeight(fromCenter.X, fromCenter.Z);
            normal = WalkerState.SampleTerrainNormal(terrain, fromCenter.X, fromCenter.Z);
            float contactCenterY = terrY + halfLength + radius * Math.Clamp(1f / MathF.Max(0.45f, normal.Y), 1f, 1.25f);
            float bottomCenterY = fromCenter.Y - spanDown;
            if (contactCenterY <= fromCenter.Y + 0.02f && contactCenterY >= bottomCenterY)
            {
                endCenterY = MathF.Min(fromCenter.Y, contactCenterY);
                return true;
            }
            endCenterY = bottomCenterY;
            return false;
        }

        private static bool ProbeLateralStaticWall(
            Box3DSoaWorld world,
            TerrainField terrain,
            int lane,
            Vector3 pos,
            float radius,
            float halfLength,
            out Vector3 wallHorizNormal)
        {
            wallHorizNormal = Vector3.Zero;
            float probeDist = radius + 0.28f;
            const float probeR = 0.08f;
            float yMid = pos.Y;
            float yUpper = pos.Y + halfLength * 0.45f;
            const float diag = 0.70710678f;

            ReadOnlySpan<Vector3> dirs = stackalloc Vector3[8]
            {
                new(1f, 0f, 0f),
                new(-1f, 0f, 0f),
                new(0f, 0f, 1f),
                new(0f, 0f, -1f),
                new(diag, 0f, diag),
                new(-diag, 0f, diag),
                new(diag, 0f, -diag),
                new(-diag, 0f, -diag)
            };

            Vector3 sumN = Vector3.Zero;
            int hits = 0;
            for (int row = 0; row < 2; row++)
            {
                float py = row == 0 ? yMid : yUpper;
                for (int i = 0; i < dirs.Length; i++)
                {
                    var d = dirs[i];
                    var hit = world.CastCapsuleClosest(
                        (pos.X, py, pos.Z),
                        probeR,
                        0f,
                        (d.X * probeDist, 0f, d.Z * probeDist),
                        ignoreLane: lane,
                        Box3DSoaQueryMask.Static);
                    if (!hit.Hit ||
                        IsDesertFloorSlab(terrain, hit.StableId) ||
                        Box3DPhysicsTileSync.IsTreeTileStableId(hit.StableId))
                    {
                        continue;
                    }
                    if (MathF.Abs(hit.Normal.Y) < 0.45f)
                    {
                        Vector3 hn = new(hit.Normal.X, 0f, hit.Normal.Z);
                        float hLenSq = hn.LengthSquared();
                        if (hLenSq > 1e-4f)
                        {
                            sumN += hn / MathF.Sqrt(hLenSq);
                            hits++;
                        }
                    }
                }
            }

            if (hits > 0 && sumN.LengthSquared() > 1e-4f)
            {
                wallHorizNormal = Vector3.Normalize(sumN);
                return true;
            }
            return false;
        }

        private static bool ProbeStaticFloorNear(
            Box3DSoaWorld world,
            TerrainField terrain,
            int lane,
            Vector3 pos,
            float radius,
            float halfLength,
            float maxClearance,
            float minNormalY,
            out Vector3 floorNormal)
        {
            floorNormal = Vector3.UnitY;
            float lift = 0.25f;
            float span = lift + maxClearance;
            float castR = MathF.Max(0.25f, radius - 0.16f);
            var hit = world.CastCapsuleClosest(
                (pos.X, pos.Y + lift, pos.Z),
                castR,
                halfLength,
                (0f, -span, 0f),
                ignoreLane: lane,
                Box3DSoaQueryMask.Static);
            if (hit.StartedSolid && !hit.Hit &&
                ProbeLateralStaticWall(world, terrain, lane, pos, radius, halfLength, out Vector3 wallN))
            {
                hit = world.CastCapsuleClosest(
                    (pos.X + wallN.X * 0.14f, pos.Y + lift, pos.Z + wallN.Z * 0.14f),
                    castR,
                    halfLength,
                    (0f, -span, 0f),
                    ignoreLane: lane,
                    Box3DSoaQueryMask.Static);
            }
            if (!hit.Hit ||
                IsDesertFloorSlab(terrain, hit.StableId) ||
                Box3DPhysicsTileSync.IsTreeTileStableId(hit.StableId))
            {
                return false;
            }
            if (hit.Normal.Y >= minNormalY)
            {
                Vector3 n = new(hit.Normal.X, hit.Normal.Y, hit.Normal.Z);
                floorNormal = n.LengthSquared() > 1e-5f ? Vector3.Normalize(n) : Vector3.UnitY;
                return true;
            }
            return false;
        }

        public static void PreStepWalker(
            WalkerState ws,
            ChassisGrid grid,
            TerrainField terrain,
            Box3DSoaWorld world,
            Box3DSoaBodyHandle body,
            float mass,
            Vector3 desiredHorizVel,
            float targetYawVel,
            bool brakeCmd,
            float dt,
            bool allowStaticWorldSweep = true,
            bool scrambleCommanded = false)
        {
            int lane = body.Lane;
            var view = world.View;
            Vector3 pos = new(view.PositionX[lane], view.PositionY[lane], view.PositionZ[lane]);
            Vector3 vel = new(view.VelocityX[lane], view.VelocityY[lane], view.VelocityZ[lane]);
            Quaternion qYaw = ExtractYawQuaternion(new Quaternion(
                view.RotationX[lane], view.RotationY[lane], view.RotationZ[lane], view.RotationW[lane]));

            if (!ws.Initialized)
            {
                ws.InitializePose(pos, qYaw, mass, terrain, world, lane);
            }

            ws.SimTime += dt;
            ws.WasGrounded = ws.Grounded;
            bool hoistRangeVy = (scrambleCommanded || ws.IsScrambling || ws.IsScrambleClimbing) &&
                                vel.Y <= ContenderScramble.WalkerHoistPostStepCapVy + 0.25f;
            bool externalImpulse = ws.PendingExternalImpulse ||
                                   (!hoistRangeVy && ws.PostStepGrounded && vel.Y > ws.PostStepVelY + 0.65f);
            ws.PreStepHadUpwardImpulse = externalImpulse;
            if (externalImpulse)
            {
                ws.BlastArcMaxVy = ws.InExternalBlastArc
                    ? MathF.Max(ws.BlastArcMaxVy, vel.Y)
                    : vel.Y;
                ws.InExternalBlastArc = true;
                ws.IsScrambleClimbing = false;
                ws.ScrambleClimbTimer = 0f;
            }
            else if (ws.Grounded)
            {
                ws.InExternalBlastArc = false;
                ws.BlastArcMaxVy = 0f;
            }
            ws.PendingExternalImpulse = false;
            ws.PrevHorizVel = new Vector3(vel.X, 0f, vel.Z);
            ws.PrevVelY = vel.Y;
            ws.DidStepUp = false;

            GetWalkerCapsuleParams(grid.Spec, out float radius, out float halfLength);
            float physHalfH = radius + halfLength;
            float maxScrambleReach = ContenderScramble.ComputeWalkerMaxLedgeReach(grid.Spec);

            Span<float> legIntegrities = stackalloc float[4];
            grid.GetLegIntegrities(legIntegrities);
            float avgIntegrity = 0f;
            for (int i = 0; i < ws.Geom.LegCount; i++)
            {
                avgIntegrity += Math.Clamp(legIntegrities[i], 0.25f, 1f);
            }
            avgIntegrity /= ws.Geom.LegCount;
            float enginePerf = grid.ComputeEngineThermalPerformance();

            float terrYHere = terrain.SampleHeight(pos.X, pos.Z);
            Vector3 terrNHere = WalkerState.SampleTerrainNormal(terrain, pos.X, pos.Z);
            float terrCenterY = terrYHere + halfLength + radius * Math.Clamp(1f / MathF.Max(0.45f, terrNHere.Y), 1f, 1.25f);
            float terrGap = pos.Y - terrCenterY;

            bool hasStaticBraceFloor = false;
            Vector3 braceFloorNormal = ws.Grounded ? ws.GroundNormal : terrNHere;
            if (!ws.Grounded && !ws.IsScrambleClimbing && allowStaticWorldSweep && !externalImpulse && !ws.InExternalBlastArc)
            {
                if (terrGap > 0.55f)
                {
                    hasStaticBraceFloor = ProbeStaticFloorNear(
                        world, terrain, lane, pos, radius, halfLength,
                        maxClearance: 0.55f,
                        minNormalY: ContenderScramble.WalkerMaxSlopeNormalY,
                        out Vector3 sfNorm);
                    if (hasStaticBraceFloor)
                    {
                        braceFloorNormal = sfNorm;
                    }
                }
            }

            bool isWithinGroundBrace = ws.Grounded ||
                                       ws.IsScrambleClimbing ||
                                       (!externalImpulse && !ws.InExternalBlastArc &&
                                        ((terrGap <= 0.55f && terrNHere.Y >= ContenderScramble.WalkerMaxSlopeNormalY) ||
                                         hasStaticBraceFloor));

            bool isPinchedNearGround = !externalImpulse && !ws.InExternalBlastArc &&
                                       (terrGap <= 1.15f ||
                                        hasStaticBraceFloor ||
                                        (allowStaticWorldSweep &&
                                         ProbeStaticFloorNear(world, terrain, lane, pos, radius, halfLength, 1.15f, 0.35f, out _)));

            Vector3 vHoriz = new(vel.X, 0f, vel.Z);
            float curHSpeed = vHoriz.Length();
            float scrambleSpeedCap = ContenderScramble.ComputeWalkerScrambleSpeed(avgIntegrity, enginePerf);
            bool walkerOnSteepSlope = terrNHere.Y < 0.85f || (ws.Grounded && ws.GroundNormal.Y < 0.85f);
            bool opposingCommittedDrive = ws.CommittedDriveDir.LengthSquared() >= 0.25f &&
                                          desiredHorizVel.LengthSquared() > 1e-4f &&
                                          Vector3.Dot(Vector3.Normalize(desiredHorizVel), ws.CommittedDriveDir) < -0.35f;
            bool flatScrambleReversalBlocked = opposingCommittedDrive && !walkerOnSteepSlope && !ws.IsScrambleClimbing;
            bool lowSpeedForScramble = ws.IsScrambleClimbing ||
                                       (!flatScrambleReversalBlocked &&
                                        ((ws.IsScrambling && curHSpeed <= scrambleSpeedCap + 1.25f) ||
                                         curHSpeed <= scrambleSpeedCap + 0.55f));
            bool scrambleActive = scrambleCommanded &&
                                  !externalImpulse &&
                                  !ws.InExternalBlastArc &&
                                  isWithinGroundBrace &&
                                  lowSpeedForScramble &&
                                  ws.ReversalHoldTimer <= 0f;
            if (!scrambleActive)
            {
                if (ws.IsScrambleClimbing)
                {
                    ws.IsScrambleClimbing = false;
                    ws.ScrambleClimbTimer = 0f;
                    ws.LastScrambleEndedAt = ws.SimTime;
                }
            }
            ws.IsScrambling = scrambleActive;

            // 1. Mass-scaled bounded angular momentum & yaw damping (zero single-tick snap; keep V-trench yaw alive when pinched near ground)
            float maxTurnRate = grid.ComputeTurnRate();
            float massFactor = Math.Clamp(2400f / MathF.Max(800f, mass), 0.48f, 1.35f);
            bool canYaw = ws.Grounded || ws.IsScrambleClimbing || isPinchedNearGround;
            float clampedTargetYaw = canYaw ? Math.Clamp(targetYawVel, -maxTurnRate, maxTurnRate) : 0f;
            float curYawVel = canYaw ? view.AngularVelocityY[lane] : 0f;
            if (!float.IsFinite(curYawVel))
            {
                curYawVel = 0f;
            }

            float baseYawAccel = Math.Clamp(maxTurnRate * (3.6f * massFactor), 6.5f, 28.0f) * (0.5f + 0.5f * avgIntegrity);
            bool isZeroSteer = MathF.Abs(clampedTargetYaw) < 1e-3f;
            bool isReversingYaw = !isZeroSteer && curYawVel * clampedTargetYaw < -0.05f;
            float yawAccel = isZeroSteer
                ? baseYawAccel * 1.85f
                : (isReversingYaw ? baseYawAccel * 1.20f : baseYawAccel);
            float maxDeltaYawVel = yawAccel * dt;
            float deltaYawVel = clampedTargetYaw - curYawVel;
            if (MathF.Abs(deltaYawVel) > maxDeltaYawVel)
            {
                deltaYawVel = MathF.Sign(deltaYawVel) * maxDeltaYawVel;
            }
            float clampedYawVel = canYaw ? curYawVel + deltaYawVel : 0f;
            if (isZeroSteer && MathF.Abs(clampedYawVel) < 0.03f)
            {
                clampedYawVel = 0f;
            }

            // 1b. Active continuous hydraulic ledge hoist (zero-teleport multi-tick Box3D climb)
            if (scrambleActive && ws.IsScrambleClimbing)
            {
                ws.ReversalHoldTimer = 0f;
                ws.BrakingWeightBias = 0f;
                ws.CommittedDriveDir = Vector3.Zero;
                ws.ScrambleClimbTimer += dt;
                bool hoistTimedOut = ws.ScrambleClimbTimer > ContenderScramble.WalkerHoistTimeoutSec;
                bool reversedAway = false;
                Vector3 climbWish = brakeCmd ? Vector3.Zero : desiredHorizVel;
                if (climbWish.LengthSquared() > 0.05f * 0.05f && ws.ScrambleDir.LengthSquared() > 1e-4f)
                {
                    Vector3 wishDir = Vector3.Normalize(new Vector3(climbWish.X, 0f, climbWish.Z));
                    Vector3 curClimbDir = Vector3.Normalize(new Vector3(ws.ScrambleDir.X, 0f, ws.ScrambleDir.Z));
                    if (Vector3.Dot(wishDir, curClimbDir) < -0.25f)
                    {
                        reversedAway = true;
                    }
                }
                if (hoistTimedOut || reversedAway || ws.ScrambleDir.LengthSquared() < 1e-4f)
                {
                    ws.IsScrambleClimbing = false;
                    ws.ScrambleClimbTimer = 0f;
                    ws.LastScrambleEndedAt = ws.SimTime;
                }
                else
                {
                    Vector3 climbDir = Vector3.Normalize(new Vector3(ws.ScrambleDir.X, 0f, ws.ScrambleDir.Z));
                    float hoistVy = ContenderScramble.ComputeWalkerHoistSpeed(avgIntegrity, enginePerf);
                    float pullSpeed = ContenderScramble.ComputeWalkerScrambleSpeed(avgIntegrity, enginePerf);
                    bool inHoistPhase = pos.Y < ws.ScrambleTargetTopY - 0.05f;

                    if (inHoistPhase && allowStaticWorldSweep)
                    {
                        float headR = MathF.Max(0.25f, radius - 0.16f);
                        var headHit = world.CastCapsuleClosest(
                            (pos.X, pos.Y + 0.04f, pos.Z),
                            headR,
                            halfLength,
                            (0f, 0.24f, 0f),
                            ignoreLane: lane,
                            Box3DSoaQueryMask.Static);
                        if (headHit.Hit &&
                            !IsDesertFloorSlab(terrain, headHit.StableId) &&
                            !Box3DPhysicsTileSync.IsTreeTileStableId(headHit.StableId) &&
                            headHit.Normal.Y < -0.35f)
                        {
                            ws.IsScrambleClimbing = false;
                            ws.ScrambleClimbTimer = 0f;
                            ws.LastScrambleEndedAt = ws.SimTime;
                        }
                    }

                    if (ws.IsScrambleClimbing)
                    {
                        Vector3 climbVel;
                        if (inHoistPhase)
                        {
                            climbVel = new Vector3(climbDir.X * 0.45f, hoistVy, climbDir.Z * 0.45f);
                        }
                        else
                        {
                            float holdVy = pos.Y < ws.ScrambleTargetTopY ? MathF.Min(0.45f, (ws.ScrambleTargetTopY - pos.Y) / MathF.Max(dt, 1f / 60f)) : 0f;
                            climbVel = new Vector3(climbDir.X * pullSpeed, holdVy, climbDir.Z * pullSpeed);
                            var underFoot = SampleGroundAt(terrain, world, pos.X, pos.Z, pos.Y + 0.35f, probeRadius: 0.12f);
                            float underCenterY = underFoot.SurfaceY + physHalfH;
                            if (underFoot.Hit &&
                                underFoot.Normal.Y >= WalkerState.MaxWalkableNormalY &&
                                underCenterY >= ws.ScrambleTargetTopY - 0.24f)
                            {
                                ws.IsScrambleClimbing = false;
                                ws.ScrambleClimbTimer = 0f;
                                ws.LastScrambleEndedAt = ws.SimTime;
                            }
                        }

                        view.ForceX[lane] = 0f;
                        view.ForceY[lane] = mass * WalkerState.ArenaGravity;
                        view.ForceZ[lane] = 0f;
                        view.TorqueX[lane] = 0f;
                        view.TorqueY[lane] = 0f;
                        view.TorqueZ[lane] = 0f;
                        world.SetBodyMotion(
                            body,
                            rotation: (qYaw.X, qYaw.Y, qYaw.Z, qYaw.W),
                            linearVelocity: (climbVel.X, climbVel.Y, climbVel.Z),
                            angularVelocity: (0f, clampedYawVel, 0f));
                        return;
                    }
                }
            }

            // 2. Bounded-traction horizontal drive (preserves explosion knockback momentum briefly)
            Vector3 rawWish = brakeCmd ? Vector3.Zero : desiredHorizVel;
            Vector3 vWish = rawWish;
            if (scrambleActive && vWish.LengthSquared() > scrambleSpeedCap * scrambleSpeedCap)
            {
                vWish = Vector3.Normalize(vWish) * scrambleSpeedCap;
            }

            float activeCliffNy = scrambleActive
                ? ContenderScramble.WalkerMaxSlopeNormalY
                : (terrain.IsHeightmapMode ? WalkerState.MaxCliffGuardNormalY : 0.809017f);
            float activeLocalCliffNy = scrambleActive
                ? ContenderScramble.WalkerMaxSlopeNormalY
                : WalkerState.MaxCliffGuardNormalY;

            bool effectiveGrounded = ws.Grounded || (scrambleActive && isWithinGroundBrace);
            Vector3 activeGroundN = ws.Grounded ? ws.GroundNormal : braceFloorNormal;

            bool blockedBySustainedCliff = false;
            Vector3 sustainedCliffNormal = activeGroundN;
            if (effectiveGrounded && vWish.LengthSquared() > 1e-4f)
            {
                Vector3 wishDir = Vector3.Normalize(vWish);
                Vector3 n1 = WalkerState.SampleTerrainNormal(terrain, pos.X + wishDir.X * 1.0f, pos.Z + wishDir.Z * 1.0f);
                Vector3 n2 = WalkerState.SampleTerrainNormal(terrain, pos.X + wishDir.X * 2.5f, pos.Z + wishDir.Z * 2.5f);
                Vector3 nAvg = activeGroundN + n1 + n2;
                Vector3 sustainedN = nAvg.LengthSquared() > 1e-5f ? Vector3.Normalize(nAvg) : activeGroundN;
                Vector3 cliffCheckN = !terrain.IsHeightmapMode && activeGroundN.Y < sustainedN.Y
                    ? activeGroundN
                    : sustainedN;
                if (scrambleActive && n1.Y < ContenderScramble.WalkerMaxSlopeNormalY && n2.Y < ContenderScramble.WalkerMaxSlopeNormalY)
                {
                    // Guard against > 65 deg / 80 deg cliffs ahead even if currently on flat ground
                    cliffCheckN = n1.Y < n2.Y ? n1 : n2;
                }
                if (cliffCheckN.Y < activeCliffNy)
                {
                    Vector3 before = vWish;
                    StripUphillVelocity(ref vWish, cliffCheckN);
                    if ((vWish - before).LengthSquared() > 1e-6f)
                    {
                        blockedBySustainedCliff = true;
                        sustainedCliffNormal = cliffCheckN;
                    }
                }
            }
            float maxSpd = MathF.Max(4f, grid.Spec.MaxSpeed) * grid.ComputeEngineSpeedFactor();
            float driveAccel = Math.Clamp(maxSpd * (0.85f * massFactor + 0.22f), 8.5f, 38.0f) * avgIntegrity;
            float brakeDecel = Math.Clamp(driveAccel * 1.25f, 16.0f, 52.0f);
            float coastDecel = Math.Clamp(driveAccel * 1.30f, 18.5f, 52.0f);
            float fullPlantDwell = Math.Clamp(0.10f + 0.048f * (mass / 1000f), 0.16f, 0.32f);

            float tractionAccel;
            if (scrambleActive || ws.IsScrambleClimbing)
            {
                ws.ReversalHoldTimer = 0f;
                ws.BrakingWeightBias = 0f;
                if (ws.IsScrambleClimbing || walkerOnSteepSlope)
                {
                    // Genuine steep-slope scramble or ledge hoist resets flat-ground reversal commitment
                    ws.IdleSettleTimer = 0f;
                    ws.CommittedDriveDir = Vector3.Zero;
                }
                else if (desiredHorizVel.LengthSquared() <= 1e-4f)
                {
                    // Flat-ground [Space]+Steer with Throttle==0 must NOT wipe CommittedDriveDir early;
                    // settle normally at rest so reversing next tick still pays remaining plant dwell.
                    if (curHSpeed < 0.35f && ws.CommittedDriveDir.LengthSquared() >= 0.25f)
                    {
                        ws.IdleSettleTimer += dt;
                        if (ws.IdleSettleTimer >= fullPlantDwell)
                        {
                            ws.CommittedDriveDir = Vector3.Zero;
                            ws.IdleSettleTimer = 0f;
                        }
                    }
                    else
                    {
                        ws.IdleSettleTimer = 0f;
                    }
                }
                else
                {
                    Vector3 scramDir = Vector3.Normalize(desiredHorizVel);
                    if (ws.CommittedDriveDir.LengthSquared() < 0.25f || Vector3.Dot(scramDir, ws.CommittedDriveDir) >= -0.35f)
                    {
                        ws.CommittedDriveDir = scramDir;
                    }
                    ws.IdleSettleTimer = 0f;
                }
                bool flatNeutralScramble = !ws.IsScrambleClimbing && !walkerOnSteepSlope && desiredHorizVel.LengthSquared() <= 1e-4f;
                tractionAccel = effectiveGrounded
                    ? (flatNeutralScramble ? brakeDecel : MathF.Max(driveAccel, 45.0f * avgIntegrity))
                    : maxSpd * 0.4f;
            }
            else
            {
                bool inReversalBrake = false;
                if (ws.Grounded && !ws.PreStepHadUpwardImpulse)
                {
                    if (ws.ReversalHoldTimer > 0f)
                    {
                        ws.ReversalHoldTimer = MathF.Max(0f, ws.ReversalHoldTimer - dt);
                        ws.IdleSettleTimer = 0f;
                        vWish = Vector3.Zero;
                        vHoriz = Vector3.Zero;
                        tractionAccel = brakeDecel;
                    }
                    else if (vWish.LengthSquared() > 1e-4f)
                    {
                        Vector3 wishDir = Vector3.Normalize(vWish);
                        if (ws.CommittedDriveDir.LengthSquared() < 0.25f)
                        {
                            ws.CommittedDriveDir = curHSpeed > 0.55f ? Vector3.Normalize(vHoriz) : wishDir;
                            ws.IdleSettleTimer = 0f;
                        }
                        float align = Vector3.Dot(wishDir, ws.CommittedDriveDir);
                        if (align < -0.35f)
                        {
                            float vAlong = Vector3.Dot(vHoriz, ws.CommittedDriveDir);
                            if (vAlong > 0.55f)
                            {
                                // Phase 1 Braking: decelerate along CommittedDriveDir without pivoting drive thrust backward prematurely
                                ws.IdleSettleTimer = 0f;
                                vWish = Vector3.Zero;
                                tractionAccel = brakeDecel;
                                inReversalBrake = true;
                            }
                            else
                            {
                                // Phase 2 Zero-Cross Plant Latch: pay full remaining plant dwell (prevents [Shift] / neutral-tap undercut)
                                float remDwell = MathF.Max(0f, fullPlantDwell - ws.IdleSettleTimer);
                                ws.IdleSettleTimer = 0f;
                                ws.CommittedDriveDir = wishDir;
                                if (remDwell > 1e-3f)
                                {
                                    vHoriz = Vector3.Zero;
                                    vWish = Vector3.Zero;
                                    ws.ReversalHoldTimer = remDwell;
                                    ws.CompressionVelY = Math.Clamp(
                                        ws.CompressionVelY - 1.15f * MathF.Sqrt(MathF.Max(800f, mass) / 2600f),
                                        -4.5f, 2.0f);
                                    tractionAccel = brakeDecel;
                                }
                                else
                                {
                                    tractionAccel = driveAccel;
                                }
                            }
                        }
                        else
                        {
                            ws.IdleSettleTimer = 0f;
                            ws.CommittedDriveDir = wishDir;
                            bool slowing = curHSpeed > 0.55f && Vector3.Dot(vWish - vHoriz, vHoriz) < -0.25f * curHSpeed;
                            if (slowing)
                            {
                                tractionAccel = brakeDecel;
                            }
                            else
                            {
                                // Compensate for Box3D static heightfield contact drag when climbing walkable slopes (>= ~10 deg)
                                float slopeComp = 0f;
                                if (!blockedBySustainedCliff &&
                                    activeGroundN.Y < 0.985f &&
                                    activeGroundN.Y >= WalkerState.MaxCliffGuardNormalY)
                                {
                                    float uphillDot = -(wishDir.X * activeGroundN.X + wishDir.Z * activeGroundN.Z);
                                    if (uphillDot > 0.05f)
                                    {
                                        slopeComp = WalkerState.ArenaGravity * uphillDot * 2.5f * avgIntegrity;
                                    }
                                }
                                tractionAccel = driveAccel + slopeComp;
                            }
                        }
                    }
                    else
                    {
                        tractionAccel = brakeCmd ? brakeDecel : coastDecel;
                        if (ws.CommittedDriveDir.LengthSquared() >= 0.25f && curHSpeed < 0.35f)
                        {
                            ws.IdleSettleTimer += dt;
                            if (ws.IdleSettleTimer >= fullPlantDwell)
                            {
                                ws.CommittedDriveDir = Vector3.Zero;
                                ws.IdleSettleTimer = 0f;
                            }
                        }
                        else
                        {
                            ws.IdleSettleTimer = 0f;
                        }
                    }
                }
                else
                {
                    tractionAccel = maxSpd * 0.4f;
                }

                bool isBraking = ws.Grounded && (
                    brakeCmd ||
                    ws.ReversalHoldTimer > 0f ||
                    inReversalBrake ||
                    (vWish.LengthSquared() < 1e-4f && curHSpeed > 1.5f) ||
                    (desiredHorizVel.LengthSquared() > 1e-4f && curHSpeed > 0.55f && Vector3.Dot(desiredHorizVel, vHoriz) < -0.25f * curHSpeed));
                float biasTarget = isBraking ? 1f : 0f;
                float biasRate = isBraking ? 12f : 8f;
                ws.BrakingWeightBias += (biasTarget - ws.BrakingWeightBias) * (1f - MathF.Exp(-biasRate * dt));
            }

            Vector3 dv = vWish - vHoriz;
            float dvLen = dv.Length();
            float maxDv = tractionAccel * dt;
            if (dvLen > maxDv && dvLen > 1e-5f)
            {
                dv *= maxDv / dvLen;
            }
            vHoriz += dv;
            if (vWish.LengthSquared() < 1e-4f && vHoriz.LengthSquared() < 0.04f * 0.04f && effectiveGrounded)
            {
                vHoriz = Vector3.Zero;
            }

            // 3. Steep-slope guard: strip uphill velocity component while allowing cross-slope slide
            float hSpeed = vHoriz.Length();
            if (effectiveGrounded && hSpeed > 1e-3f)
            {
                if (blockedBySustainedCliff)
                {
                    StripUphillVelocity(ref vHoriz, sustainedCliffNormal);
                }
                if (activeGroundN.Y < activeLocalCliffNy)
                {
                    StripUphillVelocity(ref vHoriz, activeGroundN);
                }
                else if (vWish.LengthSquared() > 1e-4f)
                {
                    Vector3 moveDir = vHoriz / hSpeed;
                    float probeDist = MathF.Min(radius * 0.65f, 1.4f) + hSpeed * dt;
                    float terrHere = terrain.SampleHeight(pos.X, pos.Z);
                    float ax = pos.X + moveDir.X * probeDist;
                    float az = pos.Z + moveDir.Z * probeDist;
                    float terrAhead = terrain.SampleHeight(ax, az);
                    float stepCheckCap = scrambleActive ? maxScrambleReach : WalkerState.MaxStepUpM;
                    if (terrAhead - terrHere > stepCheckCap)
                    {
                        Vector3 aheadN = WalkerState.SampleTerrainNormal(terrain, ax, az);
                        if (aheadN.Y < activeLocalCliffNy)
                        {
                            StripUphillVelocity(ref vHoriz, aheadN);
                        }
                    }
                }
                hSpeed = vHoriz.Length();
            }

            // 4. Walkable slope tangent tracking vs scramble 3D slope-tangent crawl vs ballistic freefall
            bool airborneImpulse = ws.PreStepHadUpwardImpulse;
            float targetVy = vel.Y;
            if (scrambleActive && !airborneImpulse && activeGroundN.Y >= ContenderScramble.WalkerMaxSlopeNormalY)
            {
                // Strict 3D unit-tangent velocity bound so 3D speed is always <= scrambleSpeedCap (<= 2.2 m/s) up to 65 deg
                if (hSpeed > 1e-3f)
                {
                    Vector3 moveDir = vHoriz / hSpeed;
                    float desiredMag = MathF.Min(hSpeed, scrambleSpeedCap);
                    Vector3 slopeN = activeGroundN;
                    Vector3 tan3D = moveDir - slopeN * Vector3.Dot(moveDir, slopeN);
                    tan3D = tan3D.LengthSquared() > 1e-5f ? Vector3.Normalize(tan3D) : moveDir;

                    if (!blockedBySustainedCliff)
                    {
                        float probeNear = MathF.Min(radius * 0.70f, 1.5f);
                        float probeEdge = MathF.Max(probeNear + 0.25f, radius * 1.05f);
                        for (int pIdx = 0; pIdx < 2; pIdx++)
                        {
                            float probeDist = pIdx == 0 ? probeNear : probeEdge;
                            float ax = pos.X + moveDir.X * probeDist;
                            float az = pos.Z + moveDir.Z * probeDist;
                            float terrAhead = terrain.SampleHeight(ax, az);
                            if (terrAhead > terrYHere + 0.03f)
                            {
                                Vector3 aheadN = WalkerState.SampleTerrainNormal(terrain, ax, az);
                                if (aheadN.Y >= ContenderScramble.WalkerMaxSlopeNormalY)
                                {
                                    Vector3 chord = Vector3.Normalize(new Vector3(moveDir.X * probeDist, terrAhead - terrYHere, moveDir.Z * probeDist));
                                    if (chord.Y > tan3D.Y && chord.Y <= 0.9063f) // <= sin(65 deg)
                                    {
                                        tan3D = chord;
                                    }
                                }
                            }
                        }
                    }

                    Vector3 v3d = tan3D * desiredMag;
                    vHoriz = new Vector3(v3d.X, 0f, v3d.Z);
                    targetVy = blockedBySustainedCliff ? MathF.Min(0f, v3d.Y) : Math.Clamp(v3d.Y, -scrambleSpeedCap, scrambleSpeedCap);
                    hSpeed = vHoriz.Length();
                }
                else
                {
                    targetVy = 0f;
                }
                view.ForceX[lane] = 0f;
                view.ForceY[lane] = mass * WalkerState.ArenaGravity;
                view.ForceZ[lane] = 0f;
            }
            else if (ws.Grounded && !airborneImpulse && ws.GroundNormal.Y >= WalkerState.MaxCliffGuardNormalY)
            {
                float slopeVy = -(vHoriz.X * ws.GroundNormal.X + vHoriz.Z * ws.GroundNormal.Z) / ws.GroundNormal.Y;
                if (!blockedBySustainedCliff && hSpeed > 0.5f)
                {
                    float probeDist = MathF.Min(radius * 0.70f, 1.8f);
                    Vector3 moveDir = vHoriz / hSpeed;
                    float terrHere = terrain.SampleHeight(pos.X, pos.Z);
                    float ax = pos.X + moveDir.X * probeDist;
                    float az = pos.Z + moveDir.Z * probeDist;
                    float terrAhead = terrain.SampleHeight(ax, az);
                    if (terrAhead > terrHere)
                    {
                        Vector3 aheadN = WalkerState.SampleTerrainNormal(terrain, ax, az);
                        if (aheadN.Y >= WalkerState.MaxCliffGuardNormalY)
                        {
                            float aheadSlopeVy = ((terrAhead - terrHere) / probeDist) * hSpeed;
                            slopeVy = MathF.Max(slopeVy, MathF.Min(aheadSlopeVy, 9.0f));
                        }
                    }
                }
                targetVy = Math.Clamp(slopeVy, -18f, blockedBySustainedCliff ? 0f : 9.45f);
                view.ForceX[lane] = 0f;
                view.ForceY[lane] = mass * WalkerState.ArenaGravity;
                view.ForceZ[lane] = 0f;
            }
            else
            {
                if (!airborneImpulse)
                {
                    float maxCapVy = ws.InExternalBlastArc ? MathF.Max(ws.BlastArcMaxVy, 9.45f) : 9.45f;
                    if (targetVy > maxCapVy)
                    {
                        targetVy = maxCapVy;
                    }
                }
                view.ForceX[lane] = 0f;
                view.ForceY[lane] = 0f;
                view.ForceZ[lane] = 0f;
            }
            view.TorqueX[lane] = 0f;
            view.TorqueY[lane] = 0f;
            view.TorqueZ[lane] = 0f;

            world.SetBodyMotion(
                body,
                rotation: (qYaw.X, qYaw.Y, qYaw.Z, qYaw.W),
                linearVelocity: (vHoriz.X, targetVy, vHoriz.Z),
                angularVelocity: (0f, clampedYawVel, 0f));

            // 5. 4-Phase TryStep (0.65 m fast curb step, or continuous hydraulic hoist up to maxScrambleReach during scramble)
            bool canNormalStep = allowStaticWorldSweep && ws.Grounded && !airborneImpulse && !blockedBySustainedCliff && hSpeed > 0.05f;
            bool canScrambleHoist = allowStaticWorldSweep && scrambleActive && !airborneImpulse &&
                                    (ws.SimTime - ws.LastScrambleEndedAt >= ContenderScramble.WalkerHoistCooldownSec) &&
                                    rawWish.LengthSquared() > 0.05f * 0.05f;
            if (canNormalStep || canScrambleHoist)
            {
                Vector3 stepProbeVel = hSpeed > 0.05f ? vHoriz : Vector3.Normalize(rawWish) * scrambleSpeedCap;
                TryStepUp(
                    ws, terrain, world, body, lane, mass,
                    pos, qYaw, radius, halfLength, stepProbeVel, clampedYawVel, dt,
                    scrambleActive: canScrambleHoist,
                    maxScrambleReach: maxScrambleReach,
                    avgIntegrity: avgIntegrity,
                    enginePerf: enginePerf);
            }
        }

        private static void StripUphillVelocity(ref Vector3 vHoriz, Vector3 slopeNormal)
        {
            Vector3 downXZ = new(slopeNormal.X, 0f, slopeNormal.Z);
            float downLen = downXZ.Length();
            if (downLen <= 1e-4f)
            {
                return;
            }
            downXZ /= downLen;
            float uphill = -Vector3.Dot(vHoriz, downXZ);
            if (uphill > 0f)
            {
                vHoriz += downXZ * uphill;
            }
        }

        private static void TryStepUp(
            WalkerState ws,
            TerrainField terrain,
            Box3DSoaWorld world,
            Box3DSoaBodyHandle body,
            int lane,
            float mass,
            Vector3 pos,
            Quaternion qYaw,
            float radius,
            float halfLength,
            Vector3 vHoriz,
            float yawRate,
            float dt,
            bool scrambleActive = false,
            float maxScrambleReach = 0f,
            float avgIntegrity = 1f,
            float enginePerf = 1f)
        {
            float hSpeed = vHoriz.Length();
            if (hSpeed <= 0.05f)
            {
                return;
            }
            Vector3 moveDir = vHoriz / hSpeed;
            Vector3 slopeMoveDir = moveDir;
            if (ws.GroundNormal.Y >= WalkerState.MaxWalkableNormalY)
            {
                Vector3 sd = moveDir - ws.GroundNormal * Vector3.Dot(moveDir, ws.GroundNormal);
                if (sd.LengthSquared() > 1e-4f)
                {
                    slopeMoveDir = Vector3.Normalize(sd);
                }
            }

            // Phase 1 (Forward): apply >= 0.045 m skin lift to avoid fraction == 0 floor abort;
            // if grazing a lateral wall triggers StartedSolid, inset away from wall instead of aborting.
            float castR = MathF.Max(0.25f, radius - 0.015f);
            float insetR = MathF.Max(0.25f, castR - 0.16f);
            bool hasWallNormal = false;
            Vector3 wallNormal = Vector3.Zero;
            Vector3 liftOrigin = pos + new Vector3(0f, WalkerState.SkinLiftM, 0f);
            float sweepDist = MathF.Max(hSpeed * dt + 0.14f, scrambleActive ? 0.35f : 0.14f);
            var fwdHit = world.CastCapsuleClosest(
                (liftOrigin.X, liftOrigin.Y, liftOrigin.Z),
                castR,
                halfLength,
                (slopeMoveDir.X * sweepDist, slopeMoveDir.Y * sweepDist, slopeMoveDir.Z * sweepDist),
                ignoreLane: lane,
                Box3DSoaQueryMask.Static);
            if (fwdHit.StartedSolid && !fwdHit.Hit)
            {
                hasWallNormal = ProbeLateralStaticWall(world, terrain, lane, pos, radius, halfLength, out wallNormal);
                Vector3 retryOrigin = liftOrigin + (hasWallNormal ? wallNormal * 0.12f : Vector3.Zero);
                fwdHit = world.CastCapsuleClosest(
                    (retryOrigin.X, retryOrigin.Y, retryOrigin.Z),
                    insetR,
                    halfLength,
                    (slopeMoveDir.X * sweepDist, slopeMoveDir.Y * sweepDist, slopeMoveDir.Z * sweepDist),
                    ignoreLane: lane,
                    Box3DSoaQueryMask.Static);
            }

            bool hasStaticStep = false;
            if (fwdHit.Hit &&
                !IsDesertFloorSlab(terrain, fwdHit.StableId) &&
                !Box3DPhysicsTileSync.IsTreeTileStableId(fwdHit.StableId) &&
                fwdHit.Normal.Y < WalkerState.MaxWalkableNormalY)
            {
                if (IsHeightfieldStableId(fwdHit.StableId))
                {
                    Vector3 terrHitN = WalkerState.SampleTerrainNormal(terrain, fwdHit.Point.X, fwdHit.Point.Z);
                    if (terrHitN.Y < WalkerState.MaxWalkableNormalY)
                    {
                        hasStaticStep = true;
                    }
                }
                else
                {
                    hasStaticStep = true;
                }
            }

            float maxStepCap = scrambleActive
                ? MathF.Max(WalkerState.MaxStepUpM, maxScrambleReach)
                : WalkerState.MaxStepUpM;

            bool hasTerrainStep = false;
            if (!hasStaticStep)
            {
                float terrHere = terrain.SampleHeight(pos.X, pos.Z);
                float checkDist = radius * 0.90f + MathF.Max(hSpeed * dt, scrambleActive ? 0.30f : 0f);
                float ax = pos.X + moveDir.X * checkDist;
                float az = pos.Z + moveDir.Z * checkDist;
                float terrAhead = terrain.SampleHeight(ax, az);
                float slopeTan = ws.GroundNormal.Y >= WalkerState.MaxWalkableNormalY
                    ? -(moveDir.X * ws.GroundNormal.X + moveDir.Z * ws.GroundNormal.Z) / ws.GroundNormal.Y
                    : 0f;
                float expectedRise = MathF.Max(0f, slopeTan * checkDist);
                float stepRise = (terrAhead - terrHere) - expectedRise;
                if (stepRise > 0.05f && stepRise <= maxStepCap + 0.08f)
                {
                    Vector3 aheadN = WalkerState.SampleTerrainNormal(terrain, ax, az);
                    if (aheadN.Y >= WalkerState.MaxWalkableNormalY)
                    {
                        hasTerrainStep = true;
                    }
                }
            }

            if (!hasStaticStep && !hasTerrainStep)
            {
                return;
            }

            // Phase 2 (Up): verify headroom up to maxStepCap (inset away from grazing facade if StartedSolid)
            Vector3 upOrigin = pos + new Vector3(0f, 0.015f, 0f);
            float activeCastR = castR;
            Vector3 activeLateralOffset = Vector3.Zero;
            var upHit = world.CastCapsuleClosest(
                (upOrigin.X, upOrigin.Y, upOrigin.Z),
                activeCastR,
                halfLength,
                (0f, maxStepCap, 0f),
                ignoreLane: lane,
                Box3DSoaQueryMask.Static);
            if (upHit.StartedSolid && !upHit.Hit)
            {
                if (!hasWallNormal)
                {
                    hasWallNormal = ProbeLateralStaticWall(world, terrain, lane, pos, radius, halfLength, out wallNormal);
                }
                activeCastR = insetR;
                activeLateralOffset = hasWallNormal ? wallNormal * 0.12f : Vector3.Zero;
                Vector3 insetUpOrigin = upOrigin + activeLateralOffset;
                upHit = world.CastCapsuleClosest(
                    (insetUpOrigin.X, insetUpOrigin.Y, insetUpOrigin.Z),
                    activeCastR,
                    halfLength,
                    (0f, maxStepCap, 0f),
                    ignoreLane: lane,
                    Box3DSoaQueryMask.Static);
                if (upHit.StartedSolid && !upHit.Hit)
                {
                    return;
                }
                if (upHit.Hit && !IsDesertFloorSlab(terrain, upHit.StableId) && maxStepCap * upHit.Fraction < 0.35f)
                {
                    return;
                }
            }
            float maxUp = (upHit.Hit && !IsDesertFloorSlab(terrain, upHit.StableId))
                ? MathF.Max(0f, maxStepCap * upHit.Fraction - 0.015f)
                : maxStepCap;
            if (maxUp < 0.03f)
            {
                return;
            }
            Vector3 topPos = upOrigin + activeLateralOffset + new Vector3(0f, maxUp, 0f);

            // Phase 3 (Across): sweep horizontally at raised elevation; wall-tangent project if grazing lateral facade
            float acrossDist = scrambleActive
                ? MathF.Max(0.35f, MathF.Min(radius * 0.45f, 0.70f))
                : MathF.Max(0.10f, hSpeed * dt + 0.04f);
            var acrossHit = world.CastCapsuleClosest(
                (topPos.X, topPos.Y, topPos.Z),
                activeCastR,
                halfLength,
                (moveDir.X * acrossDist, 0f, moveDir.Z * acrossDist),
                ignoreLane: lane,
                Box3DSoaQueryMask.Static);
            bool acrossBlocked = acrossHit.Hit && !IsDesertFloorSlab(terrain, acrossHit.StableId);
            if (acrossHit.StartedSolid || (acrossBlocked && acrossHit.Fraction < 0.12f))
            {
                Vector3 slideWallN = Vector3.Zero;
                if (acrossHit.Hit && MathF.Abs(acrossHit.Normal.Y) < 0.45f)
                {
                    Vector3 hn = new(acrossHit.Normal.X, 0f, acrossHit.Normal.Z);
                    if (hn.LengthSquared() > 1e-4f) slideWallN = Vector3.Normalize(hn);
                }
                if (slideWallN.LengthSquared() <= 1e-4f)
                {
                    if (!hasWallNormal)
                    {
                        hasWallNormal = ProbeLateralStaticWall(world, terrain, lane, pos, radius, halfLength, out wallNormal);
                    }
                    if (hasWallNormal) slideWallN = wallNormal;
                }
                if (slideWallN.LengthSquared() <= 1e-4f)
                {
                    return;
                }
                Vector3 tan = moveDir - slideWallN * Vector3.Dot(moveDir, slideWallN);
                float tanLen = tan.Length();
                if (tanLen < 0.25f)
                {
                    return;
                }
                moveDir = tan / tanLen;
                activeCastR = insetR;
                topPos = upOrigin + slideWallN * 0.12f + new Vector3(0f, maxUp, 0f);
                acrossHit = world.CastCapsuleClosest(
                    (topPos.X, topPos.Y, topPos.Z),
                    activeCastR,
                    halfLength,
                    (moveDir.X * acrossDist, 0f, moveDir.Z * acrossDist),
                    ignoreLane: lane,
                    Box3DSoaQueryMask.Static);
                if (acrossHit.StartedSolid)
                {
                    return;
                }
                acrossBlocked = acrossHit.Hit && !IsDesertFloorSlab(terrain, acrossHit.StableId);
                if (acrossBlocked && acrossHit.Fraction < 0.12f)
                {
                    return;
                }
            }
            float actualAcross = acrossBlocked
                ? acrossDist * MathF.Max(0f, acrossHit.Fraction - 0.02f)
                : acrossDist;
            Vector3 acrossPos = topPos + moveDir * actualAcross;

            // Phase 4 (Down): cast onto walkable step top across Box3D static + TerrainField
            float downSpan = maxUp + 0.14f;
            float downR = activeCastR < castR ? insetR : radius;
            var downHit = world.CastCapsuleClosest(
                (acrossPos.X, acrossPos.Y, acrossPos.Z),
                downR,
                halfLength,
                (0f, -downSpan, 0f),
                ignoreLane: lane,
                Box3DSoaQueryMask.Static);

            bool staticValid = false;
            float staticDownEndY = float.NegativeInfinity;
            if (downHit.Hit &&
                !IsDesertFloorSlab(terrain, downHit.StableId) &&
                !Box3DPhysicsTileSync.IsTreeTileStableId(downHit.StableId))
            {
                staticDownEndY = acrossPos.Y - downSpan * downHit.Fraction;
                var lipTop = SampleGroundAt(
                    terrain,
                    world,
                    downHit.Point.X + moveDir.X * 0.08f,
                    downHit.Point.Z + moveDir.Z * 0.08f,
                    acrossPos.Y + 0.10f,
                    probeRadius: 0.10f);
                if (downHit.Normal.Y >= WalkerState.MaxWalkableNormalY ||
                    (downHit.Normal.Y >= 0.35f && lipTop.Normal.Y >= WalkerState.MaxWalkableNormalY))
                {
                    staticValid = true;
                }
            }

            bool terrValid = false;
            float terrDownEndY = float.NegativeInfinity;
            if (TraceTerrainCapsuleDown(terrain, acrossPos, downSpan, downR, halfLength, out float tEndY, out Vector3 tNorm) &&
                tNorm.Y >= WalkerState.MaxWalkableNormalY)
            {
                terrValid = true;
                terrDownEndY = tEndY;
            }

            float bestDownY;
            if (staticValid && terrValid)
            {
                bestDownY = MathF.Max(staticDownEndY, terrDownEndY);
            }
            else if (staticValid)
            {
                bestDownY = staticDownEndY;
            }
            else if (terrValid)
            {
                bestDownY = terrDownEndY;
            }
            else
            {
                return;
            }

            float stepGain = bestDownY - pos.Y;
            if (stepGain <= 0.015f)
            {
                return;
            }

            // Phase 5A (Normal fast curb step <= 0.65 m; during scramble strictly <= 0.04 m so rises hoist continuously with zero teleport)
            float fastSnapMax = scrambleActive ? 0.04f : (WalkerState.MaxStepUpM + 0.03f);
            if (stepGain <= fastSnapMax)
            {
                float liftY = bestDownY + 0.012f;
                world.SetBodyMotion(
                    body,
                    position: (pos.X, liftY, pos.Z),
                    linearVelocity: (vHoriz.X * 0.95f, 0f, vHoriz.Z * 0.95f),
                    angularVelocity: (0f, yawRate, 0f));
                ws.DidStepUp = true;
                ws.StepRestorePos = new Vector3(acrossPos.X, liftY, acrossPos.Z);
                ws.StepDeltaY = stepGain;
                return;
            }

            // Phase 5B (Scramble continuous hydraulic ledge hoist > 0.65 m .. <= maxScrambleReach):
            // Zero teleport! Only latches when Phase 4 confirmed a walkable landing shelf (ny >= 0.819152f).
            if (scrambleActive && stepGain <= maxScrambleReach + 0.05f)
            {
                var shelfCheck = SampleGroundAt(
                    terrain,
                    world,
                    acrossPos.X + moveDir.X * 0.12f,
                    acrossPos.Z + moveDir.Z * 0.12f,
                    topPos.Y + 0.25f,
                    probeRadius: 0.12f);
                if (!terrValid && shelfCheck.Normal.Y < WalkerState.MaxWalkableNormalY)
                {
                    return;
                }

                ws.IsScrambleClimbing = true;
                ws.ScrambleTargetTopY = bestDownY + 0.02f;
                ws.ScrambleDir = moveDir;
                ws.ScrambleClimbTimer = 0f;

                float hoistVy = ContenderScramble.ComputeWalkerHoistSpeed(avgIntegrity, enginePerf);
                var view = world.View;
                view.ForceX[lane] = 0f;
                view.ForceY[lane] = mass * WalkerState.ArenaGravity;
                view.ForceZ[lane] = 0f;
                world.SetBodyMotion(
                    body,
                    rotation: (qYaw.X, qYaw.Y, qYaw.Z, qYaw.W),
                    linearVelocity: (moveDir.X * 0.45f, hoistVy, moveDir.Z * 0.45f),
                    angularVelocity: (0f, yawRate, 0f));
            }
        }

        public static void PostStepWalker(
            WalkerState ws,
            ChassisGrid grid,
            TerrainField terrain,
            Box3DSoaWorld world,
            Box3DSoaBodyHandle body,
            float mass,
            float dt,
            bool allowStaticWorldSweep = true,
            bool allowGaitStaticSweep = true,
            bool hasResidentHeightfield = true,
            bool skipGaitIk = false)
        {
            int lane = body.Lane;
            var view = world.View;
            Vector3 pos = new(view.PositionX[lane], view.PositionY[lane], view.PositionZ[lane]);
            Vector3 vel = new(view.VelocityX[lane], view.VelocityY[lane], view.VelocityZ[lane]);
            Quaternion qYaw = ExtractYawQuaternion(new Quaternion(
                view.RotationX[lane], view.RotationY[lane], view.RotationZ[lane], view.RotationW[lane]));
            float yawRate = view.AngularVelocityY[lane];

            GetWalkerCapsuleParams(grid.Spec, out float radius, out float halfLength);
            float physHalfH = radius + halfLength;

            // 1. RestoreStep if PreStep TryStep lifted this tick
            bool steppedThisTick = ws.DidStepUp;
            if (steppedThisTick)
            {
                if (pos.Y < ws.StepRestorePos.Y - 0.005f || vel.Y > 0.05f)
                {
                    pos.Y = MathF.Max(pos.Y, ws.StepRestorePos.Y);
                    vel.Y = MathF.Min(vel.Y, 0f);
                    world.SetBodyMotion(
                        body,
                        position: (pos.X, pos.Y, pos.Z),
                        rotation: (qYaw.X, qYaw.Y, qYaw.Z, qYaw.W),
                        linearVelocity: (vel.X, vel.Y, vel.Z),
                        angularVelocity: (0f, yawRate, 0f));
                }
                ws.DidStepUp = false;
            }

            // 2. Reground (step-down <= 0.75 m across curbs/dunes without launching; skipped during active scramble hoist)
            float groundMinNy = ws.IsScrambling
                ? ContenderScramble.WalkerMaxSlopeNormalY
                : (ws.WasGrounded ? 0.642788f : WalkerState.MaxCliffGuardNormalY);
            bool downSweepRan = false;
            Box3DSoaShapeCastHit downHit = default;
            Vector3 downCastStart = default;
            float downCastSpan = 0f;
            bool snappedOnStatic = false;
            bool snappedOnTerrain = false;

            if (!steppedThisTick && !ws.IsScrambling && !ws.IsScrambleClimbing && ws.WasGrounded && !ws.PreStepHadUpwardImpulse)
            {
                if (allowStaticWorldSweep)
                {
                    const float castLift = 0.25f;
                    float castSpan = castLift + WalkerState.MaxStepDownM;
                    Vector3 castStart = new(pos.X, pos.Y + castLift, pos.Z);
                    float castR = MathF.Max(0.25f, radius - 0.01f);
                    downHit = world.CastCapsuleClosest(
                        (castStart.X, castStart.Y, castStart.Z),
                        castR,
                        halfLength,
                        (0f, -castSpan, 0f),
                        ignoreLane: lane,
                        Box3DSoaQueryMask.Static);
                    if (downHit.StartedSolid && !downHit.Hit)
                    {
                        const float regroundHighLift = 0.90f;
                        float retrySpan = regroundHighLift + WalkerState.MaxStepDownM;
                        var retryDown = world.CastCapsuleClosest(
                            (pos.X, pos.Y + regroundHighLift, pos.Z),
                            castR,
                            halfLength,
                            (0f, -retrySpan, 0f),
                            ignoreLane: lane,
                            Box3DSoaQueryMask.Static);
                        if (retryDown.Hit || !retryDown.StartedSolid)
                        {
                            downHit = retryDown;
                            castStart = new Vector3(pos.X, pos.Y + regroundHighLift, pos.Z);
                            castSpan = retrySpan;
                        }
                        else
                        {
                            float shrunkR = MathF.Max(0.25f, radius - 0.18f);
                            Vector3 wallN = Vector3.Zero;
                            bool hasWall = ProbeLateralStaticWall(world, terrain, lane, pos, radius, halfLength, out wallN);
                            Vector3 insetStart = new(pos.X + (hasWall ? wallN.X * 0.12f : 0f), pos.Y + 0.35f, pos.Z + (hasWall ? wallN.Z * 0.12f : 0f));
                            float insetSpan = 0.35f + WalkerState.MaxStepDownM;
                            var insetDown = world.CastCapsuleClosest(
                                (insetStart.X, insetStart.Y, insetStart.Z),
                                shrunkR,
                                halfLength,
                                (0f, -insetSpan, 0f),
                                ignoreLane: lane,
                                Box3DSoaQueryMask.Static);
                            if (insetDown.Hit || !insetDown.StartedSolid)
                            {
                                downHit = insetDown;
                                castStart = insetStart;
                                castSpan = insetSpan;
                            }
                        }
                    }
                    downSweepRan = true;
                    downCastStart = castStart;
                    downCastSpan = castSpan;

                    if (!downHit.StartedSolid)
                    {
                        float terrY = terrain.SampleHeight(pos.X, pos.Z);
                        Vector3 terrN = WalkerState.SampleTerrainNormal(terrain, pos.X, pos.Z);
                        float terrCenterY = terrY + halfLength + radius * Math.Clamp(1f / MathF.Max(0.45f, terrN.Y), 1f, 1.25f);

                        bool hasStatic = downHit.Hit &&
                                         !IsDesertFloorSlab(terrain, downHit.StableId) &&
                                         !Box3DPhysicsTileSync.IsTreeTileStableId(downHit.StableId) &&
                                         (downHit.Normal.Y >= WalkerState.MaxWalkableNormalY ||
                                          (IsHeightfieldStableId(downHit.StableId) && terrN.Y >= groundMinNy));
                        bool stationaryWalkableSlope = hasStatic &&
                                                       downHit.Normal.Y >= WalkerState.MaxWalkableNormalY &&
                                                       downHit.Normal.Y < 0.992f &&
                                                       (vel.X * vel.X + vel.Z * vel.Z) < 0.35f * 0.35f;
                        float staticSkinLift = stationaryWalkableSlope
                            ? MathF.Min(0.012f, MathF.Max(0.005f, MathF.Max(0f, radius - castR) / MathF.Max(0.5f, downHit.Normal.Y) + 0.001f))
                            : 0.005f;
                        float staticCenterY = hasStatic
                            ? castStart.Y - castSpan * downHit.Fraction + staticSkinLift
                            : float.NegativeInfinity;
                        if (hasStatic && IsHeightfieldStableId(downHit.StableId) && terrY < staticCenterY - physHalfH - 0.05f)
                        {
                            hasStatic = false;
                        }

                        float targetY = float.NegativeInfinity;
                        bool pickedStatic = false;
                        if (hasStatic && (terrain.IsHeightmapMode || staticCenterY >= terrCenterY - 0.05f))
                        {
                            targetY = staticCenterY;
                            pickedStatic = true;
                        }
                        else if (terrN.Y >= groundMinNy)
                        {
                            targetY = terrCenterY;
                        }

                        if (float.IsFinite(targetY) &&
                            targetY <= pos.Y + 0.15f &&
                            pos.Y - targetY <= WalkerState.MaxStepDownM)
                        {
                            pos.Y = targetY;
                            vel.Y = 0f;
                            snappedOnStatic = pickedStatic;
                            snappedOnTerrain = !pickedStatic;
                            world.SetBodyMotion(
                                body,
                                position: (pos.X, pos.Y, pos.Z),
                                rotation: (qYaw.X, qYaw.Y, qYaw.Z, qYaw.W),
                                linearVelocity: (vel.X, 0f, vel.Z),
                                angularVelocity: (0f, yawRate, 0f));
                        }
                    }
                }
                else
                {
                    float terrY = terrain.SampleHeight(pos.X, pos.Z);
                    Vector3 terrN = WalkerState.SampleTerrainNormal(terrain, pos.X, pos.Z);
                    float terrCenterY = terrY + halfLength + radius * Math.Clamp(1f / MathF.Max(0.45f, terrN.Y), 1f, 1.25f);
                    if (terrN.Y >= groundMinNy &&
                        terrCenterY <= pos.Y + 0.15f &&
                        pos.Y - terrCenterY <= WalkerState.MaxStepDownM)
                    {
                        pos.Y = terrCenterY;
                        vel.Y = 0f;
                        snappedOnTerrain = true;
                        world.SetBodyMotion(
                            body,
                            position: (pos.X, pos.Y, pos.Z),
                            rotation: (qYaw.X, qYaw.Y, qYaw.Z, qYaw.W),
                            linearVelocity: (vel.X, 0f, vel.Z),
                            angularVelocity: (0f, yawRate, 0f));
                    }
                }
            }

            // 3. Anti-tunneling floor clamp (Desert, or untiled Sion walkers without resident StaticHeightField)
            if (!terrain.IsHeightmapMode || !hasResidentHeightfield)
            {
                float terrY = terrain.SampleHeight(pos.X, pos.Z);
                Vector3 terrN = WalkerState.SampleTerrainNormal(terrain, pos.X, pos.Z);
                float minCenterY = terrY + halfLength + radius * Math.Clamp(1f / MathF.Max(0.50f, terrN.Y), 1f, 1.25f);
                if (pos.Y < minCenterY)
                {
                    pos.Y = minCenterY;
                    if (vel.Y < 0f)
                    {
                        ws.ImpactVelY = MathF.Max(ws.ImpactVelY, -vel.Y);
                        vel.Y = 0f;
                    }
                    world.SetBodyMotion(
                        body,
                        position: (pos.X, pos.Y, pos.Z),
                        rotation: (qYaw.X, qYaw.Y, qYaw.Z, qYaw.W),
                        linearVelocity: (vel.X, vel.Y, vel.Z),
                        angularVelocity: (0f, yawRate, 0f));
                }
            }

            // 4. CategorizeGround & Landing Impact Detection
            const float catLift = 0.22f;
            float catSpan = catLift + 0.18f;
            Box3DSoaShapeCastHit catHit = default;
            if (allowStaticWorldSweep)
            {
                bool reused = false;
                if (downSweepRan)
                {
                    if (snappedOnStatic)
                    {
                        catHit = downHit;
                        reused = true;
                    }
                    else if (snappedOnTerrain)
                    {
                        catHit = default;
                        reused = true;
                    }
                    else if (downHit.StartedSolid && !downHit.Hit)
                    {
                        catHit = downHit;
                        reused = true;
                    }
                    else if (!downHit.Hit)
                    {
                        catHit = default;
                        reused = true;
                    }
                    else
                    {
                        float hitSurfaceY = downCastStart.Y - downCastSpan * downHit.Fraction;
                        float dCat = (pos.Y + catLift) - hitSurfaceY;
                        if (dCat >= -0.02f && dCat <= catSpan)
                        {
                            catHit = downHit;
                            reused = true;
                        }
                        else if (dCat > catSpan)
                        {
                            catHit = default;
                            reused = true;
                        }
                    }
                }

                if (!reused)
                {
                    float catR = MathF.Max(0.25f, radius - 0.01f);
                    catHit = world.CastCapsuleClosest(
                        (pos.X, pos.Y + catLift, pos.Z),
                        catR,
                        halfLength,
                        (0f, -catSpan, 0f),
                        ignoreLane: lane,
                        Box3DSoaQueryMask.Static);
                    if (catHit.StartedSolid && !catHit.Hit)
                    {
                        const float highLift = 0.90f;
                        var retryHit = world.CastCapsuleClosest(
                            (pos.X, pos.Y + highLift, pos.Z),
                            catR,
                            halfLength,
                            (0f, -(highLift + 0.18f), 0f),
                            ignoreLane: lane,
                            Box3DSoaQueryMask.Static);
                        if (retryHit.Hit || !retryHit.StartedSolid)
                        {
                            catHit = retryHit;
                        }
                        else
                        {
                            float shrunkR = MathF.Max(0.25f, radius - 0.18f);
                            Vector3 wallN = Vector3.Zero;
                            bool hasWall = ProbeLateralStaticWall(world, terrain, lane, pos, radius, halfLength, out wallN);
                            float rx = pos.X + (hasWall ? wallN.X * 0.12f : 0f);
                            float rz = pos.Z + (hasWall ? wallN.Z * 0.12f : 0f);
                            var insetHit = world.CastCapsuleClosest(
                                (rx, pos.Y + 0.35f, rz),
                                shrunkR,
                                halfLength,
                                (0f, -(0.35f + 0.22f), 0f),
                                ignoreLane: lane,
                                Box3DSoaQueryMask.Static);
                            if (insetHit.Hit || !insetHit.StartedSolid)
                            {
                                catHit = insetHit;
                            }
                        }
                    }
                }
            }

            float gTerrY = terrain.SampleHeight(pos.X, pos.Z);
            Vector3 gTerrN = WalkerState.SampleTerrainNormal(terrain, pos.X, pos.Z);
            bool staticIsHeightfield = catHit.Hit && IsHeightfieldStableId(catHit.StableId) && terrain.IsHeightmapMode;
            float staticGroundMinNy = ws.IsScrambling ? ContenderScramble.WalkerMaxSlopeNormalY : WalkerState.MaxWalkableNormalY;
            float hfGroundMinNy = ws.IsScrambling ? ContenderScramble.WalkerMaxSlopeNormalY : WalkerState.MaxCliffGuardNormalY;
            bool staticGround = catHit.Hit &&
                                !IsDesertFloorSlab(terrain, catHit.StableId) &&
                                !Box3DPhysicsTileSync.IsTreeTileStableId(catHit.StableId) &&
                                (catHit.Normal.Y >= staticGroundMinNy ||
                                 (staticIsHeightfield && gTerrN.Y >= hfGroundMinNy));
            Vector3 staticNorm = staticGround
                ? (catHit.Normal.Y >= staticGroundMinNy
                    ? Vector3.Normalize(new Vector3(catHit.Normal.X, catHit.Normal.Y, catHit.Normal.Z))
                    : gTerrN)
                : Vector3.UnitY;

            float gTerrCenterY = gTerrY + halfLength + radius * Math.Clamp(1f / MathF.Max(0.45f, gTerrN.Y), 1f, 1.25f);
            bool heightmapGroundedCandidate = !ws.PreStepHadUpwardImpulse &&
                                              !ws.InExternalBlastArc &&
                                              (!catHit.Hit || IsHeightfieldStableId(catHit.StableId)) &&
                                              pos.Y <= gTerrCenterY + 0.28f;
            bool terrGround = (!terrain.IsHeightmapMode ||
                               !hasResidentHeightfield ||
                               heightmapGroundedCandidate ||
                               (catHit.StartedSolid && !catHit.Hit && pos.Y >= gTerrY)) &&
                              gTerrN.Y >= groundMinNy &&
                              pos.Y <= gTerrCenterY + 0.28f;
            if (staticIsHeightfield && gTerrY < pos.Y - physHalfH - 0.05f)
            {
                staticGround = false;
                terrGround = gTerrN.Y >= groundMinNy && pos.Y <= gTerrCenterY + 0.18f;
            }

            bool onGroundContact = steppedThisTick || ws.IsScrambleClimbing || staticGround || terrGround;
            Vector3 slopeN = staticGround ? staticNorm : gTerrN;
            float minSlopeCalcNy = ws.IsScrambling ? 0.40f : 0.45f;
            if (slopeN.Y < minSlopeCalcNy)
            {
                slopeN = gTerrN;
            }
            float rawSlopeVy = slopeN.Y >= minSlopeCalcNy ? -(vel.X * slopeN.X + vel.Z * slopeN.Z) / slopeN.Y : 0f;
            float maxAllowedSlopeVy;
            if (ws.IsScrambleClimbing)
            {
                maxAllowedSlopeVy = ContenderScramble.WalkerHoistPostStepCapVy;
            }
            else if (ws.IsScrambling && (onGroundContact || ws.WasGrounded))
            {
                maxAllowedSlopeVy = Math.Clamp(rawSlopeVy + 0.45f, 0.25f, ContenderScramble.WalkerHoistPostStepCapVy);
            }
            else
            {
                maxAllowedSlopeVy = (onGroundContact || ws.WasGrounded)
                    ? Math.Clamp(rawSlopeVy + 0.45f, 0.25f, 9.45f)
                    : 0.25f;
            }

            if (ws.InExternalBlastArc)
            {
                ws.BlastArcMaxVy -= WalkerState.ArenaGravity * dt;
                float blastCapVy = MathF.Max(ws.BlastArcMaxVy, maxAllowedSlopeVy);
                if (vel.Y > blastCapVy)
                {
                    vel.Y = blastCapVy;
                    world.SetBodyMotion(
                        body,
                        position: (pos.X, pos.Y, pos.Z),
                        rotation: (qYaw.X, qYaw.Y, qYaw.Z, qYaw.W),
                        linearVelocity: (vel.X, vel.Y, vel.Z),
                        angularVelocity: (0f, yawRate, 0f));
                }
                if (!ws.PreStepHadUpwardImpulse && vel.Y <= maxAllowedSlopeVy + 0.5f)
                {
                    ws.InExternalBlastArc = false;
                    ws.BlastArcMaxVy = 0f;
                }
            }
            else if (!ws.PreStepHadUpwardImpulse && vel.Y > maxAllowedSlopeVy)
            {
                vel.Y = maxAllowedSlopeVy;
                world.SetBodyMotion(
                    body,
                    position: (pos.X, pos.Y, pos.Z),
                    rotation: (qYaw.X, qYaw.Y, qYaw.Z, qYaw.W),
                    linearVelocity: (vel.X, vel.Y, vel.Z),
                    angularVelocity: (0f, yawRate, 0f));
            }

            ws.Grounded = onGroundContact &&
                          !(ws.PreStepHadUpwardImpulse && vel.Y > 0.25f) &&
                          (ws.WasGrounded || vel.Y <= 0.25f || (!ws.PreStepHadUpwardImpulse && !ws.InExternalBlastArc));
            ws.GroundNormal = staticGround ? staticNorm : gTerrN;

            if (ws.Grounded && !ws.PreStepHadUpwardImpulse)
            {
                ws.InExternalBlastArc = false;
                ws.BlastArcMaxVy = 0f;
            }

            ws.PostStepVelY = vel.Y;
            ws.PostStepGrounded = ws.Grounded;

            ws.WasAirborne = ws.IsAirborne;
            ws.IsAirborne = !ws.Grounded;
            if (!ws.WasGrounded && ws.Grounded)
            {
                ws.ImpactVelY = MathF.Max(ws.ImpactVelY, MathF.Max(0f, -ws.PrevVelY));
            }
            else if (!ws.Grounded)
            {
                ws.ImpactVelY = 0f;
            }

            // 5. CoM/ZMP Pelvis, Foot-Locked Gait, Secondary Torso Spring & IK
            if (!skipGaitIk)
            {
                UpdateWalkerGaitAndRig(ws, grid, terrain, (allowStaticWorldSweep && allowGaitStaticSweep) ? world : null, mass, pos, qYaw, vel, yawRate, dt);
            }
        }

        private static void UpdateWalkerGaitAndRig(
            WalkerState ws,
            ChassisGrid grid,
            TerrainField terrain,
            Box3DSoaWorld? world,
            float mass,
            Vector3 comPos,
            Quaternion qYaw,
            Vector3 vel,
            float angVelY,
            float dt)
        {
            var geom = ws.Geom;
            float scale = ws.GeomScale;
            int n = geom.LegCount;
            float rideHeight = geom.ModelRideHeight * scale;
            bool preTickPlanted0 = ws.Planted[0], preTickPlanted1 = ws.Planted[1], preTickPlanted2 = ws.Planted[2], preTickPlanted3 = ws.Planted[3];
            Vector3 preTickSole0 = ws.FootSole[0], preTickSole1 = ws.FootSole[1], preTickSole2 = ws.FootSole[2], preTickSole3 = ws.FootSole[3];

            Span<float> legIntegrities = stackalloc float[4];
            grid.GetLegIntegrities(legIntegrities);
            for (int i = 0; i < n; i++)
            {
                legIntegrities[i] = Math.Clamp(legIntegrities[i], 0.25f, 1f);
            }

            Vector3 fwd = Vector3.Transform(Vector3.UnitZ, qYaw);
            fwd.Y = 0f;
            fwd = fwd.LengthSquared() > 1e-5f ? Vector3.Normalize(fwd) : Vector3.UnitZ;
            Vector3 right = Vector3.Cross(fwd, Vector3.UnitY);

            float horizSpeed = MathF.Sqrt(vel.X * vel.X + vel.Z * vel.Z);
            bool hasMotion = horizSpeed >= 0.25f || MathF.Abs(angVelY) >= 0.08f;

            // Corrective idle step if any planted foot drifted away from ideal rest placement
            bool needsIdleCorrection = false;
            if (ws.Grounded && !hasMotion)
            {
                for (int i = 0; i < n; i++)
                {
                    Vector3 restLocal = new(geom.Legs[i].RestFootXZ.X * scale, 0f, geom.Legs[i].RestFootXZ.Y * scale);
                    Vector3 ideal = comPos + Vector3.Transform(restLocal, qYaw);
                    float dx = ws.FootSole[i].X - ideal.X;
                    float dz = ws.FootSole[i].Z - ideal.Z;
                    if (dx * dx + dz * dz > (0.32f * scale) * (0.32f * scale))
                    {
                        needsIdleCorrection = true;
                        break;
                    }
                }
            }

            // Landing transition: snap feet cleanly onto unified ground and trigger impact squat
            float effOverlap = Math.Clamp(
                0.08f + (n == 4 ? 0.04f : 0f) + Math.Clamp((3.0f - rideHeight) * 0.04f, 0f, 0.08f),
                0.08f,
                0.20f);

            if (ws.WasAirborne && !ws.IsAirborne)
            {
                Vector3 curPelvisW = Vector3.Transform(ws.PelvisOffset, qYaw);
                int plantedOnLanding = 0;
                for (int i = 0; i < n; i++)
                {
                    float fx = ws.FootSole[i].X;
                    float fz = ws.FootSole[i].Z;
                    var gHit = SampleGroundAt(terrain, world, fx, fz, comPos.Y + 0.6f);
                    Vector3 landedSole = new(fx, gHit.SurfaceY, fz);
                    Vector3 landedNorm = gHit.Normal;
                    Vector3 hipTouch = comPos + curPelvisW + Vector3.Transform(geom.Legs[i].HipInCom * scale, qYaw);
                    if (ClampSoleToReach(hipTouch, geom.Legs[i].AnkleH * scale, geom.Legs[i].MaxLegReach * scale * 0.95f, comPos, terrain, world, comPos.Y + 0.6f, ref landedSole, out Vector3 clampedN))
                    {
                        landedNorm = clampedN;
                    }

                    Vector3 delta = landedSole - ws.FootSole[i];
                    float deltaLen = delta.Length();
                    float speed3D = MathF.Sqrt(horizSpeed * horizSpeed + ws.PrevVelY * ws.PrevVelY);
                    float maxLandSnap = MathF.Min(1.50f * MathF.Max(1f, scale), MathF.Max(1.05f * scale, speed3D * dt * 1.55f));
                    if (deltaLen <= maxLandSnap)
                    {
                        var landCheck = SampleGroundAt(terrain, world, landedSole.X, landedSole.Z, comPos.Y + 0.6f);
                        bool touchesGround = MathF.Abs(landedSole.Y - landCheck.SurfaceY) <= 0.055f * scale;
                        ws.FootSole[i] = landedSole;
                        ws.FootNormal[i] = landedNorm;
                        ws.SwingStartSole[i] = landedSole;
                        ws.SwingStartNormal[i] = landedNorm;
                        ws.SwingTargetSole[i] = landedSole;
                        ws.SwingTargetNormal[i] = landedNorm;
                        ws.Planted[i] = touchesGround;
                        if (touchesGround)
                        {
                            plantedOnLanding++;
                        }
                    }
                    else
                    {
                        ws.FootSole[i] += delta * (maxLandSnap / deltaLen);
                        ws.FootNormal[i] = Vector3.Normalize(Vector3.Lerp(ws.FootNormal[i], landedNorm, 0.4f));
                        ws.SwingStartSole[i] = ws.FootSole[i];
                        ws.SwingStartNormal[i] = ws.FootNormal[i];
                        ws.SwingTargetSole[i] = landedSole;
                        ws.SwingTargetNormal[i] = landedNorm;
                        ws.Planted[i] = false;
                    }
                }
                if (plantedOnLanding == 0 && ws.Grounded)
                {
                    int bestIdx = -1;
                    float bestDistSq = float.PositiveInfinity;
                    Vector3 bestSole = Vector3.Zero;
                    Vector3 bestNorm = Vector3.UnitY;
                    float maxFallbackSnap = 1.48f * MathF.Max(1f, scale);
                    float curbProbeR = MathF.Min(0.90f * scale, MathF.Max(0.45f * scale, geom.MeanHipSpan * scale * 0.70f));
                    for (int i = 0; i < n; i++)
                    {
                        Vector3 preS = i switch { 0 => preTickSole0, 1 => preTickSole1, 2 => preTickSole2, _ => preTickSole3 };
                        Vector3 hipTouch = comPos + curPelvisW + Vector3.Transform(geom.Legs[i].HipInCom * scale, qYaw);
                        float legReach = geom.Legs[i].MaxLegReach * scale * 0.97f;
                        float legAnkleH = geom.Legs[i].AnkleH * scale;
                        Vector3 restW = comPos + Vector3.Transform(new Vector3(geom.Legs[i].RestFootXZ.X * scale, 0f, geom.Legs[i].RestFootXZ.Y * scale), qYaw);
                        for (int p = 0; p < 17; p++)
                        {
                            float px, pz;
                            if (p == 0) { px = preS.X; pz = preS.Z; }
                            else if (p == 1) { px = restW.X; pz = restW.Z; }
                            else if (p < 5)
                            {
                                float blend = (p - 1) / 3f;
                                px = ws.FootSole[i].X + (comPos.X - ws.FootSole[i].X) * blend;
                                pz = ws.FootSole[i].Z + (comPos.Z - ws.FootSole[i].Z) * blend;
                            }
                            else
                            {
                                int idx = p - 5;
                                float ringR = idx < 8 ? curbProbeR * 0.48f : curbProbeR;
                                float ang = (idx & 7) * (MathF.PI * 0.25f);
                                Vector3 dirP = fwd * MathF.Cos(ang) + right * MathF.Sin(ang);
                                px = comPos.X + dirP.X * ringR;
                                pz = comPos.Z + dirP.Z * ringR;
                            }
                            if (geom.IsArachnidUp)
                            {
                                float dxA = px - hipTouch.X;
                                float dzA = pz - hipTouch.Z;
                                float rA = MathF.Sqrt(dxA * dxA + dzA * dzA);
                                float minR = 0.86f * scale;
                                if (rA < minR)
                                {
                                    Vector3 f0W = Vector3.Transform(geom.Legs[i].LegFwd0, qYaw);
                                    f0W.Y = 0f;
                                    Vector2 outD = rA > 1e-4f
                                        ? new Vector2(dxA / rA, dzA / rA)
                                        : (f0W.LengthSquared() > 1e-5f ? Vector2.Normalize(new Vector2(f0W.X, f0W.Z)) : Vector2.UnitY);
                                    px = hipTouch.X + outD.X * minR;
                                    pz = hipTouch.Z + outD.Y * minR;
                                }
                            }
                            var gh = SampleGroundAt(terrain, world, px, pz, comPos.Y + 0.8f);
                            Vector3 cand = new(px, gh.SurfaceY, pz);
                            Vector3 candN = gh.Normal;
                            if (ClampSoleToReach(hipTouch, legAnkleH, legReach, comPos, terrain, world, comPos.Y + 0.8f, ref cand, out Vector3 cNorm))
                            {
                                candN = cNorm;
                            }
                            var chk = SampleGroundAt(terrain, world, cand.X, cand.Z, comPos.Y + 0.8f);
                            if (MathF.Abs(cand.Y - chk.SurfaceY) <= 0.055f * scale && (cand - preS).Length() <= maxFallbackSnap)
                            {
                                float dSq = (cand - preS).LengthSquared();
                                if (dSq < bestDistSq)
                                {
                                    bestDistSq = dSq;
                                    bestIdx = i;
                                    bestSole = cand;
                                    bestNorm = candN;
                                }
                                break;
                            }
                        }
                    }
                    if (bestIdx >= 0)
                    {
                        ws.FootSole[bestIdx] = bestSole;
                        ws.FootNormal[bestIdx] = bestNorm;
                        ws.SwingStartSole[bestIdx] = bestSole;
                        ws.SwingStartNormal[bestIdx] = bestNorm;
                        ws.SwingTargetSole[bestIdx] = bestSole;
                        ws.SwingTargetNormal[bestIdx] = bestNorm;
                        ws.Planted[bestIdx] = true;
                        ws.StanceGroup = IsInGroup(n, bestIdx, 0) ? 0 : 1;
                        plantedOnLanding = 1;
                    }
                }
                ws.SwingTime = 0f;
                ws.SwingPhase = plantedOnLanding < n ? effOverlap : 0f;

                if (ws.ImpactVelY > 1.2f)
                {
                    float massScale = MathF.Sqrt(MathF.Max(500f, mass) / 2600f);
                    ws.CompressionVelY -= MathF.Min(6.5f, ws.ImpactVelY * 0.45f) * massScale;
                }
                ws.ImpactVelY = 0f;
            }

            bool anySwinging = false;
            for (int i = 0; i < n; i++)
            {
                if (!ws.Planted[i])
                {
                    anySwinging = true;
                    break;
                }
            }

            bool stepping = ws.Grounded && (hasMotion || needsIdleCorrection);
            float swingToePitch = 0f;
            float swingSin = 0f;
            float speedFrac = Math.Clamp(horizSpeed / MathF.Max(4f, grid.Spec.MaxSpeed), 0f, 1f);

            const float MaxWireSafePelvisY = 1.15f;
            float straightness = Math.Clamp((geom.MeanRestExtensionRatio - 0.75f) / 0.21f, 0f, 1f);
            float sprintReachCrouch = 0f;
            float maxPelvisDropLimit = MathF.Min(MaxWireSafePelvisY, rideHeight * 0.18f);
            if (ws.Grounded && !geom.IsArachnidUp && horizSpeed > 8.0f)
            {
                float fastBlend = Math.Clamp((horizSpeed - 8.0f) / 6.0f, 0f, 1f);
                float reqHoriz = horizSpeed * 0.114f;
                float maxSafeDrop = maxPelvisDropLimit * 0.99f;
                float needed = 0f;
                for (int i = 0; i < n; i++)
                {
                    float availR = geom.Legs[i].MaxLegReach * scale * 0.975f;
                    float nomDy = MathF.Max(0.25f * scale, rideHeight + geom.Legs[i].HipInCom.Y * scale - geom.Legs[i].AnkleH * scale);
                    float minDy = MathF.Max(0.25f * scale, geom.Legs[i].MinLegReach * scale * 1.07f);
                    float tgtDy = reqHoriz < availR
                        ? MathF.Max(minDy, MathF.Sqrt(MathF.Max(0f, availR * availR - reqHoriz * reqHoriz)))
                        : minDy;
                    float dropI = Math.Clamp(nomDy - tgtDy, 0f, MathF.Min(maxSafeDrop, MathF.Max(0f, nomDy - minDy)));
                    if (dropI > needed) needed = dropI;
                }
                sprintReachCrouch = needed * fastBlend;
            }
            Quaternion curQTotalPre = Quaternion.Normalize(qYaw * Quaternion.CreateFromYawPitchRoll(0f, ws.LeanPitch, ws.LeanRoll));
            float turnManeuverBlend = Math.Clamp(MathF.Max((MathF.Abs(angVelY) - 0.12f) / 0.65f, ws.BrakingWeightBias), 0f, 1f);
            float targetReachFrac = 0.990f - 0.124f * turnManeuverBlend;
            bool jl0 = false, jl1 = false, jl2 = false, jl3 = false;

            if (ws.IsAirborne)
            {
                Vector3 bodyDelta = comPos - ws.CurrSnap.ComPos;
                if (bodyDelta.LengthSquared() > 16f)
                {
                    bodyDelta = Vector3.Zero;
                }
                float airClearance = 0.02f * scale;
                Vector3 airPelvisW = Vector3.Transform(ws.PelvisOffset, qYaw);
                for (int i = 0; i < n; i++)
                {
                    ws.Planted[i] = false;
                    Vector3 restLocal = new(geom.Legs[i].RestFootXZ.X * scale, 0f, geom.Legs[i].RestFootXZ.Y * scale);
                    Vector3 nominal = comPos + Vector3.Transform(restLocal, qYaw);
                    Vector3 hipAirW = comPos + airPelvisW + Vector3.Transform(geom.Legs[i].HipInCom * scale, qYaw);
                    float ankleH = geom.Legs[i].AnkleH * scale;
                    float maxAirReach = geom.Legs[i].MaxLegReach * scale * 0.995f;
                    float targetAnkleY = hipAirW.Y - maxAirReach;
                    var gHit = SampleGroundAt(terrain, world, nominal.X, nominal.Z, comPos.Y + 0.8f);
                    float targetSoleY = MathF.Max(gHit.SurfaceY + airClearance, targetAnkleY - ankleH);
                    Vector3 targetAirSole = new(nominal.X, targetSoleY, nominal.Z);
                    Vector3 targetAirNorm = gHit.Normal;
                    if (ClampSoleToReach(hipAirW, ankleH, maxAirReach, comPos, terrain, world, comPos.Y + 0.8f, ref targetAirSole, out Vector3 airN))
                    {
                        targetAirNorm = airN;
                    }
                    Vector3 carriedFoot = ws.FootSole[i] + bodyDelta;
                    Vector3 diff = targetAirSole - carriedFoot;
                    float diffLen = diff.Length();
                    float maxLocalRetract = Math.Clamp(MathF.Max(6f, horizSpeed * 0.8f) * dt, 0.25f * scale, 0.35f * MathF.Max(1f, scale));
                    Vector3 nextSole = diffLen > maxLocalRetract && diffLen > 1e-5f
                        ? carriedFoot + diff * (maxLocalRetract / diffLen)
                        : targetAirSole;

                    ProjectSoleAboveGroundWithinReach(hipAirW, comPos, ankleH, maxAirReach * 1.045f, terrain, world, comPos.Y + 0.8f, airClearance, ref nextSole, out Vector3 clampedAirN);
                    Vector3 nextAnk = nextSole + clampedAirN * ankleH;
                    Vector3 airD = nextAnk - hipAirW;
                    float airDLen = airD.Length();
                    float hardAirReach = maxAirReach * 1.055f;
                    if (airDLen > hardAirReach && airDLen > 1e-5f)
                    {
                        nextSole = (hipAirW + airD * (hardAirReach / airDLen)) - clampedAirN * ankleH;
                        ProjectSoleAboveGroundWithinReach(hipAirW, comPos, ankleH, hardAirReach, terrain, world, comPos.Y + 0.8f, airClearance, ref nextSole, out clampedAirN);
                    }
                    Vector3 nextNorm = clampedAirN;
                    Vector3 preAirSole = i switch { 0 => preTickSole0, 1 => preTickSole1, 2 => preTickSole2, _ => preTickSole3 };
                    Vector3 airStepDelta = nextSole - preAirSole;
                    float maxAirTickStep = 1.56f * MathF.Max(1f, scale);
                    if (airStepDelta.Length() > maxAirTickStep && airStepDelta.LengthSquared() > 1e-10f)
                    {
                        nextSole = preAirSole + Vector3.Normalize(airStepDelta) * maxAirTickStep;
                        Vector3 cappedAnk = nextSole + nextNorm * ankleH;
                        float cappedDist = (cappedAnk - hipAirW).Length();
                        if (cappedDist > hardAirReach && cappedDist > 1e-5f)
                        {
                            nextSole = (hipAirW + (cappedAnk - hipAirW) * (hardAirReach / cappedDist)) - nextNorm * ankleH;
                        }
                    }

                    ws.FootSole[i] = nextSole;
                    ws.FootNormal[i] = Vector3.Normalize(Vector3.Lerp(ws.FootNormal[i], nextNorm, Math.Clamp(dt * 8f, 0f, 1f)));
                    ws.SwingStartSole[i] = ws.FootSole[i];
                    ws.SwingTargetSole[i] = ws.FootSole[i];
                }
                ws.SwingTime = 0f;
                ws.SwingPhase = 0f;
                ws.FirstStepFromIdle = true;
            }
            else if (ws.WasAirborne && !ws.IsAirborne)
            {
                // Landing block above already snapped/bounded foot placement for this tick; skip redundant same-tick swing advance
            }
            else if (!stepping && !anySwinging)
            {
                for (int i = 0; i < n; i++)
                {
                    ws.Planted[i] = true;
                }
                ws.SwingTime = 0f;
                ws.SwingPhase = 0f;
                ws.FirstStepFromIdle = true;
            }
            else
            {
                float hScale = MathF.Max(0.30f, rideHeight / 3.20f);
                float strideMassScale = Math.Clamp(MathF.Pow(MathF.Max(1000f, mass) / 2200f, 0.22f), 0.88f, 1.22f);
                float baseDur = Math.Clamp(0.54f * MathF.Sqrt(hScale) * strideMassScale, 0.28f, 0.68f);
                float speedDurRatio = Math.Clamp(30f / MathF.Max(8f, grid.Spec.MaxSpeed), 0.65f, 1.0f);
                float minDur = Math.Clamp(0.255f * MathF.Pow(MathF.Max(0f, hScale), 0.55f) * strideMassScale * speedDurRatio, 0.12f, 0.36f);
                float effectiveDur = baseDur * (1f - 0.22f * speedFrac);
                float crouchFrac = n == 2 ? Math.Clamp(horizSpeed / MathF.Max(5f, grid.Spec.MaxSpeed * 0.35f), 0f, 1f) : speedFrac;
                float crouchCoeff = n == 2
                    ? (0.055f + 0.072f * straightness)
                    : (!geom.IsArachnidUp ? 0.095f : 0f);
                float crouchBias = MathF.Max(crouchCoeff * geom.ModelHalfHeight * scale * crouchFrac, sprintReachCrouch);

                // Bound step duration so stance travel stays inside physical horizontal reach at sprint speed and curved turns
                bool activeCurvedTurn = MathF.Abs(angVelY) > 0.12f;
                bool dynamicManeuver = activeCurvedTurn || ws.BrakingWeightBias > 0.12f;
                float durFloor = minDur;
                if (horizSpeed > 1.0f || MathF.Abs(angVelY) > 0.25f)
                {
                    for (int i = 0; i < n; i++)
                    {
                        Vector3 hipLocal = geom.Legs[i].HipInCom * scale;
                        Vector3 hipYawW = comPos + Vector3.Transform(hipLocal, qYaw);
                        var gUnder = SampleGroundAt(terrain, world, hipYawW.X, hipYawW.Z, comPos.Y + 0.5f);
                        float actualDy = hipYawW.Y - crouchBias - (gUnder.SurfaceY + geom.Legs[i].AnkleH * scale);
                        float nominalDy = MathF.Max(0.25f * scale, MathF.Max(actualDy, rideHeight - crouchBias + geom.Legs[i].HipInCom.Y * scale - geom.Legs[i].AnkleH * scale));
                        float availReach = geom.Legs[i].MaxLegReach * scale * 0.995f;
                        float maxHorizStride = MathF.Sqrt(MathF.Max(0.25f * scale * scale, availReach * availReach - nominalDy * nominalDy));
                        float hipRad = MathF.Sqrt(hipLocal.X * hipLocal.X + hipLocal.Z * hipLocal.Z);
                        float hipSpeed = MathF.Max(1.0f, horizSpeed + MathF.Abs(angVelY) * hipRad);
                        float chordMult = n == 2 ? 1.99f : 1.94f;
                        float physChordDur = (chordMult * maxHorizStride) / hipSpeed;
                        float minChordFloor = n == 2 || dynamicManeuver ? 0.062f : 0.215f;
                        if (physChordDur < durFloor)
                        {
                            durFloor = MathF.Max(minChordFloor, physChordDur);
                        }
                        effectiveDur = MathF.Min(effectiveDur, MathF.Max(minChordFloor, physChordDur));
                    }
                }
                effectiveDur = Math.Clamp(effectiveDur, durFloor, 0.68f);
                float overlap = MathF.Max(effOverlap, MathF.Min(0.32f, (dt / MathF.Max(0.04f, effectiveDur)) * 1.02f));

                // Measure current and next-tick planted reach so swing phase accelerates smoothly and lands BEFORE any stance leg drags
                Vector3 curPelvisShift = Vector3.Transform(ws.PelvisOffset, qYaw);
                float maxTrailReachFrac = 0f;
                float maxStretchCurFrac = 0f;
                float maxStretchNextFrac = 0f;
                bool arachnidPinchBreak = false;
                bool normalReachBreak = false;
                float minBreakTime = n == 4
                    ? (ws.FirstStepFromIdle
                        ? Math.Clamp(minDur * 0.41f, 0.075f, 0.15f)
                        : (activeCurvedTurn ? Math.Clamp(minDur * 0.52f, 0.135f, 0.18f) : Math.Clamp(minDur * 0.69f, 0.205f, 0.22f)))
                    : (durFloor < minDur
                        ? Math.Clamp(effectiveDur * 0.98f, 0.065f, 0.22f)
                        : Math.Clamp(minDur * (ws.FirstStepFromIdle ? 0.68f : 0.96f), 0.075f, 0.23f));
                float arachnidBreakFloor = 0.08f;
                for (int i = 0; i < n; i++)
                {
                    if (!ws.Planted[i] || !IsInGroup(n, i, ws.StanceGroup)) continue;
                    Vector3 hipCur = comPos + curPelvisShift + Vector3.Transform(geom.Legs[i].HipInCom * scale, curQTotalPre);
                    Vector3 ankleW = ws.FootSole[i] + ws.FootNormal[i] * (geom.Legs[i].AnkleH * scale);
                    float legMaxReach = MathF.Max(0.1f, geom.Legs[i].MaxLegReach * scale);
                    Vector3 rHipW = hipCur - comPos;
                    Vector3 hipVelW = new Vector3(vel.X, 0f, vel.Z) + Vector3.Cross(new Vector3(0f, angVelY, 0f), rHipW);
                    Vector3 nextHip = hipCur + hipVelW * (dt * (dynamicManeuver ? 1.12f : 0.45f));
                    float curDist = (ankleW - hipCur).Length();
                    float nextDist = (ankleW - nextHip).Length();
                    bool isTrailing = (ankleW.X - hipCur.X) * hipVelW.X + (ankleW.Z - hipCur.Z) * hipVelW.Z < 0f;
                    bool stretchingOut = nextDist > curDist + 1e-4f;
                    float curFrac = curDist / legMaxReach;
                    float nextFrac = nextDist / legMaxReach;
                    if (isTrailing && curFrac > maxTrailReachFrac) maxTrailReachFrac = curFrac;
                    if (stretchingOut)
                    {
                        if (curFrac > maxStretchCurFrac) maxStretchCurFrac = curFrac;
                        if (nextFrac > maxStretchNextFrac) maxStretchNextFrac = nextFrac;
                    }

                    if (geom.IsArachnidUp)
                    {
                        float curRad = MathF.Sqrt((ws.FootSole[i].X - hipCur.X) * (ws.FootSole[i].X - hipCur.X) + (ws.FootSole[i].Z - hipCur.Z) * (ws.FootSole[i].Z - hipCur.Z));
                        float nextRad = MathF.Sqrt((ws.FootSole[i].X - nextHip.X) * (ws.FootSole[i].X - nextHip.X) + (ws.FootSole[i].Z - nextHip.Z) * (ws.FootSole[i].Z - nextHip.Z));
                        float pinchThresh = activeCurvedTurn ? 0.72f * scale : 0.56f * scale;
                        if (curRad < pinchThresh && nextRad < curRad - 0.002f)
                        {
                            arachnidPinchBreak = true;
                        }
                    }

                    if (stretchingOut && nextFrac > (n == 4 ? 0.955f : 0.992f))
                    {
                        normalReachBreak = true;
                    }
                }

                // Smoothly accelerate swing phase during curved turns/braking when a trailing stance leg nears reach
                // so the swinging leg lands cleanly on SwingTargetSole before the stance leg hits MaxLegReach.
                float straightCatchupFloor = n == 4 ? 0.13f : 0.185f;
                float phaseCatchup = maxTrailReachFrac > 0.80f && (dynamicManeuver || ws.SwingTime >= straightCatchupFloor)
                    ? 1f + Math.Clamp((maxTrailReachFrac - 0.80f) / 0.14f, 0f, dynamicManeuver ? 1.85f : 1.15f)
                    : 1f;
                ws.SwingTime += dt;
                ws.SwingPhase += (dt / MathF.Max(durFloor, effectiveDur)) * phaseCatchup;

                bool imminentDragBreak = ws.SwingPhase >= overlap &&
                    (dynamicManeuver
                        ? (maxStretchCurFrac > 0.990f || maxStretchNextFrac > 0.995f)
                        : (maxStretchCurFrac > 0.997f || (ws.SwingTime >= 0.12f && maxStretchNextFrac > 1.002f)));
                bool earlyBreak = false;
                if (imminentDragBreak)
                {
                    earlyBreak = true;
                }
                else if (arachnidPinchBreak && ws.SwingTime >= arachnidBreakFloor && ws.SwingPhase > overlap + 0.06f)
                {
                    earlyBreak = true;
                }
                else if (normalReachBreak && ws.SwingTime >= minBreakTime && ws.SwingPhase > overlap + 0.15f)
                {
                    earlyBreak = true;
                }
                else if (dynamicManeuver && maxStretchNextFrac > 0.965f && ws.SwingTime >= 0.032f && ws.SwingPhase > overlap + 0.06f)
                {
                    earlyBreak = true;
                }

                bool p0 = ws.Planted[0], p1 = ws.Planted[1], p2 = ws.Planted[2], p3 = ws.Planted[3];
                float u = earlyBreak ? 1.0f : ws.SwingPhase;

                if (u >= 1.0f)
                {
                    Vector3 curPelvisW = Vector3.Transform(ws.PelvisOffset, qYaw);
                    Span<Vector3> candSole = stackalloc Vector3[4];
                    Span<Vector3> candNorm = stackalloc Vector3[4];
                    Span<bool> candTouchesGround = stackalloc bool[4];
                    candTouchesGround.Fill(true);
                    bool anyCandTouchesGround = false;
                    for (int i = 0; i < n; i++)
                    {
                        if (!IsInGroup(n, i, ws.StanceGroup))
                        {
                            // SwingTargetSole was computed on the previous tick's comPos; advance by this tick's torso displacement
                            // so fast sprinters (e.g. Kestrel at 34 m/s = 0.57 m/tick) land at full forward reach instead of 1 tick short.
                            Vector3 plantSource = ws.SwingTargetSole[i] + new Vector3(vel.X * dt, 0f, vel.Z * dt);
                            float maxLandJump = 1.52f * MathF.Max(1f, scale);
                            float maxPlantStep = MathF.Min(maxLandJump * 0.98f, MathF.Max(1.48f * scale, horizSpeed * dt * 4.5f));
                            if (earlyBreak && ws.SwingPhase < 1.0f)
                            {
                                Vector3 stepVec = plantSource - ws.FootSole[i];
                                float stepDist = stepVec.Length();
                                plantSource = stepDist > maxPlantStep && stepDist > 1e-5f
                                    ? ws.FootSole[i] + stepVec * (maxPlantStep / stepDist)
                                    : plantSource;
                            }
                            // Match post-step reach clamp frame (qTotal including LeanPitch/LeanRoll) so long chassis like Bastion never land outside qTotal reach
                            Vector3 plantHip = comPos + curPelvisW + Vector3.Transform(geom.Legs[i].HipInCom * scale, curQTotalPre);
                            if (geom.IsArachnidUp)
                            {
                                float phdx = plantSource.X - plantHip.X;
                                float phdz = plantSource.Z - plantHip.Z;
                                float phDist = MathF.Sqrt(phdx * phdx + phdz * phdz);
                                float minPlantRadial = 0.86f * scale;
                                if (phDist < minPlantRadial)
                                {
                                    Vector3 f0W = Vector3.Transform(geom.Legs[i].LegFwd0, qYaw);
                                    f0W.Y = 0f;
                                    Vector2 outDir = phDist > 1e-4f
                                        ? new Vector2(phdx / phDist, phdz / phDist)
                                        : (f0W.LengthSquared() > 1e-5f ? Vector2.Normalize(new Vector2(f0W.X, f0W.Z)) : Vector2.UnitY);
                                    plantSource.X = plantHip.X + outDir.X * minPlantRadial;
                                    plantSource.Z = plantHip.Z + outDir.Y * minPlantRadial;
                                }
                            }
                            float plantAnkleH = geom.Legs[i].AnkleH * scale;
                            float plantMaxReach = geom.Legs[i].MaxLegReach * scale * (imminentDragBreak && dynamicManeuver ? MathF.Min(targetReachFrac, 0.88f) : targetReachFrac);
                            var gHit = SampleGroundAt(terrain, world, plantSource.X, plantSource.Z, comPos.Y + 0.8f);
                            Vector3 landedSole = new(plantSource.X, gHit.SurfaceY, plantSource.Z);
                            Vector3 landedNorm = gHit.Normal;
                            if (ClampSoleToReach(plantHip, plantAnkleH, plantMaxReach, comPos, terrain, world, comPos.Y + 0.8f, ref landedSole, out Vector3 clampedN))
                            {
                                landedNorm = clampedN;
                            }
                            Vector3 landDelta = landedSole - ws.FootSole[i];
                            float landDist = landDelta.Length();
                            if (landDist > maxLandJump && landDist > 1e-5f)
                            {
                                landedSole = ws.FootSole[i] + landDelta * (maxLandJump / landDist);
                                var capHit = SampleGroundAt(terrain, world, landedSole.X, landedSole.Z, comPos.Y + 0.8f);
                                landedNorm = capHit.Normal;
                                if (landedSole.Y < capHit.SurfaceY)
                                {
                                    if (capHit.SurfaceY <= ws.FootSole[i].Y + maxLandJump * 0.90f)
                                    {
                                        landedSole.Y = capHit.SurfaceY;
                                    }
                                    else
                                    {
                                        Vector3 toCom = new(comPos.X - ws.FootSole[i].X, 0f, comPos.Z - ws.FootSole[i].Z);
                                        float toComLen = toCom.Length();
                                        landedSole = toComLen > 1e-4f
                                            ? ws.FootSole[i] + toCom * MathF.Min(0.25f, (maxLandJump * 0.5f) / toComLen)
                                            : ws.FootSole[i];
                                        var inHit = SampleGroundAt(terrain, world, landedSole.X, landedSole.Z, comPos.Y + 0.8f);
                                        if (inHit.SurfaceY <= ws.FootSole[i].Y + maxLandJump * 0.90f)
                                        {
                                            landedSole.Y = MathF.Max(landedSole.Y, inHit.SurfaceY);
                                        }
                                        landedNorm = inHit.Normal;
                                    }
                                }
                                else if (landedSole.Y > capHit.SurfaceY && ws.FootSole[i].Y - capHit.SurfaceY <= maxLandJump * 0.90f)
                                {
                                    // Snap mid-air swing foot down onto ground while respecting maxLandJump & plantMaxReach
                                    float dropY = capHit.SurfaceY - ws.FootSole[i].Y;
                                    float remHoriz = MathF.Sqrt(MathF.Max(0.01f, maxLandJump * maxLandJump - dropY * dropY));
                                    float hDx = landedSole.X - ws.FootSole[i].X;
                                    float hDz = landedSole.Z - ws.FootSole[i].Z;
                                    float hLen = MathF.Sqrt(hDx * hDx + hDz * hDz);
                                    if (hLen > remHoriz && hLen > 1e-4f)
                                    {
                                        landedSole.X = ws.FootSole[i].X + hDx * (remHoriz / hLen);
                                        landedSole.Z = ws.FootSole[i].Z + hDz * (remHoriz / hLen);
                                        capHit = SampleGroundAt(terrain, world, landedSole.X, landedSole.Z, comPos.Y + 0.8f);
                                        landedNorm = capHit.Normal;
                                    }
                                    if (MathF.Abs(capHit.SurfaceY - ws.FootSole[i].Y) <= maxLandJump * 0.92f)
                                    {
                                        landedSole.Y = capHit.SurfaceY;
                                        if (ClampSoleToReach(plantHip, plantAnkleH, plantMaxReach, comPos, terrain, world, comPos.Y + 0.8f, ref landedSole, out Vector3 reClampedN))
                                        {
                                            landedNorm = reClampedN;
                                        }
                                    }
                                }
                            }
                            var groundCheck = SampleGroundAt(terrain, world, landedSole.X, landedSole.Z, comPos.Y + 0.8f);
                            bool onGroundSurface = MathF.Abs(landedSole.Y - groundCheck.SurfaceY) <= 0.055f * scale;
                            candTouchesGround[i] = onGroundSurface;
                            if (onGroundSurface)
                            {
                                anyCandTouchesGround = true;
                            }
                            candSole[i] = landedSole;
                            candNorm[i] = landedNorm;
                        }
                    }

                    if (!anyCandTouchesGround && ws.Grounded)
                    {
                        // Stepping off a curb/plinth: pull landing search inward toward grounded chassis center so at least 1 incoming leg touches walkable ground
                        for (int i = 0; i < n; i++)
                        {
                            if (IsInGroup(n, i, ws.StanceGroup)) continue;
                            Vector3 plantHip = comPos + curPelvisW + Vector3.Transform(geom.Legs[i].HipInCom * scale, curQTotalPre);
                            float plantAnkleH = geom.Legs[i].AnkleH * scale;
                            float plantMaxReach = geom.Legs[i].MaxLegReach * scale * MathF.Min(targetReachFrac, 0.92f);
                            float maxLandJump = 1.55f * MathF.Max(1f, scale);
                            for (int p = 1; p <= 4; p++)
                            {
                                float blend = p * 0.25f;
                                float fx = candSole[i].X + (comPos.X - candSole[i].X) * blend;
                                float fz = candSole[i].Z + (comPos.Z - candSole[i].Z) * blend;
                                if (geom.IsArachnidUp)
                                {
                                    float dxA = fx - plantHip.X;
                                    float dzA = fz - plantHip.Z;
                                    float rA = MathF.Sqrt(dxA * dxA + dzA * dzA);
                                    float minR = 0.86f * scale;
                                    if (rA < minR)
                                    {
                                        Vector3 f0W = Vector3.Transform(geom.Legs[i].LegFwd0, qYaw);
                                        f0W.Y = 0f;
                                        Vector2 outD = rA > 1e-4f
                                            ? new Vector2(dxA / rA, dzA / rA)
                                            : (f0W.LengthSquared() > 1e-5f ? Vector2.Normalize(new Vector2(f0W.X, f0W.Z)) : Vector2.UnitY);
                                        fx = plantHip.X + outD.X * minR;
                                        fz = plantHip.Z + outD.Y * minR;
                                    }
                                }
                                var gh = SampleGroundAt(terrain, world, fx, fz, comPos.Y + 0.8f);
                                Vector3 trySole = new(fx, gh.SurfaceY, fz);
                                Vector3 tryNorm = gh.Normal;
                                if (ClampSoleToReach(plantHip, plantAnkleH, plantMaxReach, comPos, terrain, world, comPos.Y + 0.8f, ref trySole, out Vector3 cNorm))
                                {
                                    tryNorm = cNorm;
                                }
                                if ((trySole - ws.FootSole[i]).Length() <= maxLandJump)
                                {
                                    var gChk = SampleGroundAt(terrain, world, trySole.X, trySole.Z, comPos.Y + 0.8f);
                                    if (MathF.Abs(trySole.Y - gChk.SurfaceY) <= 0.055f * scale)
                                    {
                                        candSole[i] = trySole;
                                        candNorm[i] = tryNorm;
                                        candTouchesGround[i] = true;
                                        anyCandTouchesGround = true;
                                        break;
                                    }
                                }
                            }
                        }
                    }

                    bool anyOldStancePlanted = false;
                    for (int i = 0; i < n; i++)
                    {
                        if (IsInGroup(n, i, ws.StanceGroup) && ws.Planted[i])
                        {
                            anyOldStancePlanted = true;
                            break;
                        }
                    }

                    bool deferGroupSwap = !anyCandTouchesGround && anyOldStancePlanted;
                    if (deferGroupSwap)
                    {
                        earlyBreak = false;
                        u = MathF.Min(ws.SwingPhase, 0.95f);
                        ws.SwingPhase = u;
                    }
                    else
                    {
                        for (int i = 0; i < n; i++)
                        {
                            if (!IsInGroup(n, i, ws.StanceGroup))
                            {
                                if (candTouchesGround[i])
                                {
                                    ws.FootSole[i] = candSole[i];
                                    ws.FootNormal[i] = candNorm[i];
                                    ws.Planted[i] = true;
                                }
                                else
                                {
                                    // Foot hovers over a cliff drop-off: preserve current sole so 3D reach clamp adjusts smoothly without double-stepping
                                    ws.FootNormal[i] = candNorm[i];
                                    ws.Planted[i] = false;
                                }
                            }
                        }
                    }
                }

                if (u >= 1.0f)
                {
                    // Heel-strike knee compression dip scaled by mass and gait speed
                    float massScale = MathF.Sqrt(MathF.Max(800f, mass) / 2600f);
                    ws.CompressionVelY -= 2.48f * massScale * (0.45f + 0.55f * speedFrac);

                    ws.StanceGroup = 1 - ws.StanceGroup;
                    ws.SwingTime = 0f;
                    ws.FirstStepFromIdle = false;
                    ws.SwingPhase = earlyBreak ? MathF.Min(overlap, dt / MathF.Max(0.04f, effectiveDur)) : 0f;
                    u = ws.SwingPhase;

                    Vector3 curPelvisEst = Vector3.Transform(ws.PelvisOffset, qYaw);
                    Quaternion curQEst = Quaternion.Normalize(qYaw * Quaternion.CreateFromYawPitchRoll(0f, ws.LeanPitch, ws.LeanRoll));
                    bool newStanceHasPlanted = false;
                    for (int i = 0; i < n; i++)
                    {
                        if (!IsInGroup(n, i, ws.StanceGroup)) continue;
                        if (!ws.Planted[i])
                        {
                            var gCheck = SampleGroundAt(terrain, world, ws.FootSole[i].X, ws.FootSole[i].Z, comPos.Y + 0.8f);
                            Vector3 hipEst = comPos + curPelvisEst + Vector3.Transform(geom.Legs[i].HipInCom * scale, curQEst);
                            Vector3 ankEst = ws.FootSole[i] + gCheck.Normal * (geom.Legs[i].AnkleH * scale);
                            bool canReplant = MathF.Abs(ws.FootSole[i].Y - gCheck.SurfaceY) <= 0.055f * scale &&
                                              (ankEst - hipEst).Length() <= geom.Legs[i].MaxLegReach * scale * 0.94f;
                            if (canReplant)
                            {
                                ws.FootSole[i].Y = gCheck.SurfaceY;
                                ws.FootNormal[i] = gCheck.Normal;
                                ws.Planted[i] = true;
                            }
                        }
                        if (ws.Planted[i]) newStanceHasPlanted = true;
                    }
                    for (int i = 0; i < n; i++)
                    {
                        if (IsInGroup(n, i, ws.StanceGroup)) continue;
                        bool keepOldPlanted = ws.Planted[i] && (!earlyBreak || !newStanceHasPlanted);
                        if (stepping)
                        {
                            ws.SwingStartSole[i] = ws.FootSole[i];
                            ws.SwingStartNormal[i] = ws.FootNormal[i];
                            ws.SwingTargetSole[i] = ws.FootSole[i];
                            ws.SwingTargetNormal[i] = ws.FootNormal[i];
                        }
                        ws.Planted[i] = keepOldPlanted;
                    }
                }
                else
                {
                    Vector3 curPelvisEst = Vector3.Transform(ws.PelvisOffset, qYaw);
                    Quaternion curQEst = Quaternion.Normalize(qYaw * Quaternion.CreateFromYawPitchRoll(0f, ws.LeanPitch, ws.LeanRoll));
                    bool stanceGroupHasPlanted = false;
                    for (int i = 0; i < n; i++)
                    {
                        if (!IsInGroup(n, i, ws.StanceGroup)) continue;
                        if (!ws.Planted[i])
                        {
                            var gCheck = SampleGroundAt(terrain, world, ws.FootSole[i].X, ws.FootSole[i].Z, comPos.Y + 0.8f);
                            Vector3 hipEst = comPos + curPelvisEst + Vector3.Transform(geom.Legs[i].HipInCom * scale, curQEst);
                            Vector3 ankEst = ws.FootSole[i] + gCheck.Normal * (geom.Legs[i].AnkleH * scale);
                            bool canReplant = MathF.Abs(ws.FootSole[i].Y - gCheck.SurfaceY) <= 0.055f * scale &&
                                              (ankEst - hipEst).Length() <= geom.Legs[i].MaxLegReach * scale * 0.94f;
                            if (canReplant)
                            {
                                ws.FootSole[i].Y = gCheck.SurfaceY;
                                ws.FootNormal[i] = gCheck.Normal;
                                ws.Planted[i] = true;
                            }
                        }
                        if (ws.Planted[i]) stanceGroupHasPlanted = true;
                    }
                    for (int i = 0; i < n; i++)
                    {
                        if (IsInGroup(n, i, ws.StanceGroup)) continue;
                        bool shouldPlantOverlap = ws.Planted[i] && (u < overlap || !stanceGroupHasPlanted);
                        if (ws.Planted[i] && !shouldPlantOverlap)
                        {
                            ws.SwingStartSole[i] = ws.FootSole[i];
                            ws.SwingStartNormal[i] = ws.FootNormal[i];
                        }
                        ws.Planted[i] = shouldPlantOverlap;
                    }
                }

                // Predicted end-of-stride foot placement + adaptive curb/ramp swing arc
                float uSwing = u >= overlap ? Math.Clamp((u - overlap) / MathF.Max(0.05f, 1f - overlap), 0f, 1f) : 0f;
                float s = uSwing * uSwing * (3f - 2f * uSwing);
                float env = ComputeSwingEnvelope(uSwing);
                swingSin = env;
                swingToePitch = -0.14f * env;

                float remainingT = MathF.Max(0f, effectiveDur * (1f - u));
                Vector3 horizVelNow = new(vel.X, 0f, vel.Z);
                Vector3 horizAccel = dt > 1e-4f ? (horizVelNow - ws.PrevHorizVel) / dt : Vector3.Zero;
                // Project only the longitudinal (accel/braking) component onto current travel direction;
                // lateral centripetal turn curvature is already modeled by predYaw and Cross(angVelY, rHip).
                float hSpdNow = horizVelNow.Length();
                if (hSpdNow > 0.25f)
                {
                    Vector3 vDir = horizVelNow / hSpdNow;
                    horizAccel = vDir * Vector3.Dot(horizAccel, vDir);
                }
                float hAccLen = horizAccel.Length();
                if (hAccLen > 55f)
                {
                    horizAccel *= 55f / hAccLen;
                }
                float lookT = MathF.Min(remainingT, effectiveDur * 0.65f);
                Vector3 predVel = horizVelNow + horizAccel * (lookT * 0.5f);
                if (Vector3.Dot(predVel, horizVelNow) < 0f && Vector3.Dot(horizAccel, horizVelNow) < 0f)
                {
                    predVel = Vector3.Zero; // never project foothold past zero-velocity braking stop
                }
                Vector3 predCom = comPos + (horizVelNow + predVel) * (0.5f * lookT);
                Quaternion predYaw = MathF.Abs(angVelY) > 1e-3f
                    ? Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitY, angVelY * lookT) * qYaw)
                    : qYaw;

                jl0 = p0 && !ws.Planted[0];
                jl1 = p1 && !ws.Planted[1];
                jl2 = p2 && !ws.Planted[2];
                jl3 = p3 && !ws.Planted[3];

                for (int i = 0; i < n; i++)
                {
                    if (ws.Planted[i] || IsInGroup(n, i, ws.StanceGroup))
                    {
                        continue;
                    }

                    bool justLifted = i switch { 0 => jl0, 1 => jl1, 2 => jl2, _ => jl3 };
                    float legUSwing = justLifted
                        ? Math.Clamp(MathF.Min(uSwing, 0.45f * dt / MathF.Max(0.16f, effectiveDur * (1f - overlap))), 0f, 1f)
                        : uSwing;
                    float legS = justLifted ? legUSwing * legUSwing * (3f - 2f * legUSwing) : s;
                    float legEnv = justLifted ? ComputeSwingEnvelope(legUSwing) : env;

                    Vector3 hipYawW = comPos + Vector3.Transform(geom.Legs[i].HipInCom * scale, qYaw);
                    Vector3 rHip = hipYawW - comPos;
                    Vector3 vHip = predVel + Vector3.Cross(new Vector3(0f, angVelY, 0f), rHip);
                    float strideHorizon = n == 4 && horizSpeed > 10f
                        ? MathF.Max(effectiveDur, 0.215f) * 0.55f
                        : effectiveDur * 0.52f;
                    Vector2 stepOffset = new Vector2(vHip.X, vHip.Z) * strideHorizon;

                    Vector3 restLocal = new(geom.Legs[i].RestFootXZ.X * scale, 0f, geom.Legs[i].RestFootXZ.Y * scale);
                    if (n == 2 && horizSpeed > 0.5f)
                    {
                        restLocal.X *= 0.86f;
                    }
                    // When a quadruped moves briskly, center only the fore-aft (chassis Z) rest offset toward its hip socket
                    // while preserving full lateral (chassis X) outward splay so arachnid/quad legs never cross under the hip
                    float vHipSpd = MathF.Sqrt(vHip.X * vHip.X + vHip.Z * vHip.Z);
                    if (n == 4 && vHipSpd > 1.5f)
                    {
                        float moveCenterBlend = Math.Clamp((vHipSpd - 1.5f) / 6.0f, 0f, 1f) * (geom.IsArachnidUp ? 0.85f : 1.0f);
                        float hipLocalZ = geom.Legs[i].HipInCom.Z * scale;
                        restLocal.Z = restLocal.Z + (hipLocalZ - restLocal.Z) * moveCenterBlend;
                    }
                    Vector3 nominal = predCom + Vector3.Transform(restLocal, predYaw);

                    float annulusFactor = Math.Clamp(geom.Legs[i].ReachAnnulusRatio * 2.1f, 0.65f, 1.0f);
                    float maxStep = geom.MaxStepRadius * scale * annulusFactor * (1f - 0.25f * (1f - legIntegrities[i]));
                    if (vHipSpd > 6.0f)
                    {
                        float sprintReachAllow = Math.Clamp((vHipSpd - 6.0f) / 10.0f, 0f, 1f);
                        float legDy = MathF.Max(0.25f * scale, rideHeight - crouchBias + geom.Legs[i].HipInCom.Y * scale - geom.Legs[i].AnkleH * scale);
                        float sprintMaxStepFrac = durFloor < minDur ? targetReachFrac : MathF.Min(targetReachFrac, 0.945f);
                        float legR = geom.Legs[i].MaxLegReach * scale * sprintMaxStepFrac;
                        float legMaxH = MathF.Sqrt(MathF.Max(0.25f * scale * scale, legR * legR - legDy * legDy)) * (1f - 0.25f * (1f - legIntegrities[i]));
                        maxStep = MathF.Max(maxStep, maxStep + (legMaxH - maxStep) * sprintReachAllow);
                    }
                    if (geom.IsArachnidUp)
                    {
                        float rdx = geom.Legs[i].RestFootXZ.X - geom.Legs[i].HipInCom.X;
                        float rdz = geom.Legs[i].RestFootXZ.Y - geom.Legs[i].HipInCom.Z;
                        float restRadial = MathF.Sqrt(rdx * rdx + rdz * rdz) * scale;
                        float reachCap = geom.Legs[i].MaxLegReach * scale * MathF.Min(targetReachFrac, 0.94f) * (1f - 0.25f * (1f - legIntegrities[i]));
                        if (restRadial > 0.25f * scale)
                        {
                            float moveStepAllowance = Math.Clamp((vHipSpd - 4.0f) / 10.0f, 0f, 1f);
                            float baseArachCap = MathF.Min(maxStep, restRadial * 0.90f);
                            maxStep = baseArachCap + (reachCap - baseArachCap) * moveStepAllowance;
                        }
                    }
                    if (stepOffset.Length() > maxStep)
                    {
                        stepOffset = Vector2.Normalize(stepOffset) * maxStep;
                    }

                    float tx = nominal.X + stepOffset.X;
                    float tz = nominal.Z + stepOffset.Y;

                    if (geom.IsArachnidUp)
                    {
                        Vector3 hipPredA = predCom + Vector3.Transform(geom.Legs[i].HipInCom * scale, predYaw);
                        float hdx = tx - hipPredA.X;
                        float hdz = tz - hipPredA.Z;
                        float hDist = MathF.Sqrt(hdx * hdx + hdz * hdz);
                        float minRadial = 0.86f * scale;
                        if (hDist < minRadial)
                        {
                            Vector3 f0W = Vector3.Transform(geom.Legs[i].LegFwd0, predYaw);
                            f0W.Y = 0f;
                            Vector2 outDir = hDist > 1e-4f
                                ? new Vector2(hdx / hDist, hdz / hDist)
                                : (f0W.LengthSquared() > 1e-5f ? Vector2.Normalize(new Vector2(f0W.X, f0W.Z)) : Vector2.UnitY);
                            tx = hipPredA.X + outDir.X * minRadial;
                            tz = hipPredA.Z + outDir.Y * minRadial;
                        }
                    }

                    if (n == 2)
                    {
                        float minLat = 0.22f * scale;
                        float latFromCom = (tx - comPos.X) * right.X + (tz - comPos.Z) * right.Z;
                        if (i == 0 && latFromCom > -minLat)
                        {
                            float corr = -minLat - latFromCom;
                            tx += right.X * corr;
                            tz += right.Z * corr;
                        }
                        else if (i == 1 && latFromCom < minLat)
                        {
                            float corr = minLat - latFromCom;
                            tx += right.X * corr;
                            tz += right.Z * corr;
                        }
                    }

                    if (geom.Legs[i].KneeBendSign < 0f && geom.Legs[i].L1 > geom.Legs[i].L2 * 2.0f)
                    {
                        // Reverse-knee long-thigh rear legs fold downward if the foot steps underneath the hip; keep behind clearance margin
                        Vector3 f0W = Vector3.Transform(geom.Legs[i].LegFwd0, predYaw);
                        f0W.Y = 0f;
                        if (f0W.LengthSquared() > 1e-5f)
                        {
                            f0W = Vector3.Normalize(f0W);
                            Vector3 hipPredW = predCom + Vector3.Transform(geom.Legs[i].HipInCom * scale, predYaw);
                            float restFwd = (geom.Legs[i].LegFwd0.X * (geom.Legs[i].RestFootXZ.X - geom.Legs[i].HipInCom.X) +
                                             geom.Legs[i].LegFwd0.Z * (geom.Legs[i].RestFootXZ.Y - geom.Legs[i].HipInCom.Z)) * scale;
                            if (restFwd < -0.25f * scale)
                            {
                                // Preserve behind-hip clearance at rest/walk, but relax toward -0.20*scale when sprinting forward
                                // so long-thigh rear legs (e.g. Bastion) can reach forward across a full 20 m/s stride chord
                                float sprintRelax = Math.Clamp((vHipSpd - 6.0f) / 10.0f, 0f, 1f);
                                float restCap = restFwd * 0.78f;
                                float sprintCap = MathF.Max(restCap, -0.20f * scale);
                                float maxAllowedFwd = restCap + (sprintCap - restCap) * sprintRelax;
                                float curFwd = (tx - hipPredW.X) * f0W.X + (tz - hipPredW.Z) * f0W.Z;
                                if (curFwd > maxAllowedFwd)
                                {
                                    float pull = maxAllowedFwd - curFwd;
                                    tx += f0W.X * pull;
                                    tz += f0W.Z * pull;
                                }
                            }
                        }
                    }

                    Quaternion predQTotal = Quaternion.Normalize(predYaw * Quaternion.CreateFromYawPitchRoll(0f, ws.LeanPitch, ws.LeanRoll));
                    Vector3 predHip = predCom + new Vector3(0f, -crouchBias, 0f) + Vector3.Transform(geom.Legs[i].HipInCom * scale, predQTotal);
                    Vector3 curHip = comPos + new Vector3(0f, -crouchBias, 0f) + Vector3.Transform(geom.Legs[i].HipInCom * scale, curQTotalPre);
                    Vector3 reachHip = Vector3.Lerp(predHip, curHip, legUSwing);
                    Vector3 reachCenter = Vector3.Lerp(predCom, comPos, legUSwing);
                    float comSurfY = SampleGroundAt(terrain, world, comPos.X, comPos.Z, comPos.Y + 0.6f).SurfaceY;
                    var tgtHit = SampleGroundAt(terrain, world, tx, tz, comPos.Y + 0.8f);
                    if (tgtHit.FromStaticBoxOrMesh && tgtHit.SurfaceY > comSurfY + WalkerState.MaxStepUpM * 1.45f)
                    {
                        float loT = 0f, hiT = 1f;
                        for (int b = 0; b < 4; b++)
                        {
                            float midT = 0.5f * (loT + hiT);
                            float mx = comPos.X + (tx - comPos.X) * midT;
                            float mz = comPos.Z + (tz - comPos.Z) * midT;
                            var mh = SampleGroundAt(terrain, world, mx, mz, comPos.Y + 0.8f);
                            if (mh.SurfaceY <= comSurfY + WalkerState.MaxStepUpM * 1.45f)
                            {
                                loT = midT;
                                tgtHit = mh;
                            }
                            else
                            {
                                hiT = midT;
                            }
                        }
                        tx = comPos.X + (tx - comPos.X) * loT;
                        tz = comPos.Z + (tz - comPos.Z) * loT;
                        tgtHit = SampleGroundAt(terrain, world, tx, tz, comPos.Y + 0.8f);
                    }
                    Vector3 tgtSole = new(tx, tgtHit.SurfaceY, tz);
                    if (ClampSoleToReach(reachHip, geom.Legs[i].AnkleH * scale, geom.Legs[i].MaxLegReach * scale * targetReachFrac, reachCenter, terrain, world, comPos.Y + 0.8f, ref tgtSole, out Vector3 tgtNorm))
                    {
                        ws.SwingTargetSole[i] = tgtSole;
                        ws.SwingTargetNormal[i] = tgtNorm;
                    }
                    else
                    {
                        ws.SwingTargetSole[i] = tgtSole;
                        ws.SwingTargetNormal[i] = tgtHit.Normal;
                    }

                    float sx = ws.SwingStartSole[i].X + (ws.SwingTargetSole[i].X - ws.SwingStartSole[i].X) * legS;
                    float sz = ws.SwingStartSole[i].Z + (ws.SwingTargetSole[i].Z - ws.SwingStartSole[i].Z) * legS;
                    float syBase = ws.SwingStartSole[i].Y + (ws.SwingTargetSole[i].Y - ws.SwingStartSole[i].Y) * legS;
                    float stepDiff = MathF.Min(MathF.Abs(ws.SwingTargetSole[i].Y - ws.SwingStartSole[i].Y), 1.0f * scale);
                    float arcScale = Math.Clamp(1.05f - 0.33f * (geom.MeanHipSpan / MathF.Max(0.5f, geom.ModelRideHeight)), 0.65f, 0.85f);
                    float arcLift = (geom.SwingArcHeight * scale * arcScale + 0.12f * stepDiff) * ComputeSwingArcFactor(legEnv);
                    var underHit = SampleGroundAt(terrain, world, sx, sz, comPos.Y + 0.8f);
                    float maxSwingStep = MathF.Min(1.56f * MathF.Max(1f, scale), MathF.Max(1.50f * scale, horizSpeed * dt * 4.5f));
                    float clampedUnderY = MathF.Min(underHit.SurfaceY, ws.FootSole[i].Y + maxSwingStep * 0.90f);
                    float minGround = clampedUnderY + 0.10f * scale * legEnv;
                    Vector3 desiredSole = new(sx, MathF.Max(syBase + arcLift, minGround), sz);
                    if (geom.IsArachnidUp)
                    {
                        float hdx = desiredSole.X - curHip.X;
                        float hdz = desiredSole.Z - curHip.Z;
                        float hDist = MathF.Sqrt(hdx * hdx + hdz * hdz);
                        float minSwingRadial = 0.68f * scale;
                        if (hDist < minSwingRadial)
                        {
                            Vector3 f0W = Vector3.Transform(geom.Legs[i].LegFwd0, qYaw);
                            f0W.Y = 0f;
                            Vector2 outDir = hDist > 1e-4f
                                ? new Vector2(hdx / hDist, hdz / hDist)
                                : (f0W.LengthSquared() > 1e-5f ? Vector2.Normalize(new Vector2(f0W.X, f0W.Z)) : Vector2.UnitY);
                            desiredSole.X = curHip.X + outDir.X * minSwingRadial;
                            desiredSole.Z = curHip.Z + outDir.Y * minSwingRadial;
                            var pushedHit = SampleGroundAt(terrain, world, desiredSole.X, desiredSole.Z, comPos.Y + 0.8f);
                            float pushedUnderY = MathF.Min(pushedHit.SurfaceY, ws.FootSole[i].Y + maxSwingStep * 0.90f);
                            float pushedMinY = pushedUnderY + 0.10f * scale * legEnv;
                            if (desiredSole.Y < pushedMinY)
                            {
                                float swingMaxR = geom.Legs[i].MaxLegReach * scale * 0.995f;
                                Vector3 swingHip = comPos + Vector3.Transform(ws.PelvisOffset, qYaw) + Vector3.Transform(geom.Legs[i].HipInCom * scale, qYaw);
                                Vector3 candAnk = new Vector3(desiredSole.X, pushedMinY, desiredSole.Z) + pushedHit.Normal * (geom.Legs[i].AnkleH * scale);
                                if ((candAnk - swingHip).Length() <= swingMaxR)
                                {
                                    desiredSole.Y = pushedMinY;
                                }
                            }
                        }
                    }
                    Vector3 swingStep = desiredSole - ws.FootSole[i];
                    float swingStepLen = swingStep.Length();
                    if (swingStepLen > maxSwingStep && swingStepLen > 1e-5f)
                    {
                        Vector3 cappedSole = ws.FootSole[i] + swingStep * (maxSwingStep / swingStepLen);
                        var capHit = SampleGroundAt(terrain, world, cappedSole.X, cappedSole.Z, comPos.Y + 0.8f);
                        if (cappedSole.Y < capHit.SurfaceY)
                        {
                            if (capHit.SurfaceY <= ws.FootSole[i].Y + maxSwingStep * 0.92f)
                            {
                                cappedSole.Y = capHit.SurfaceY;
                                Vector3 dCap = cappedSole - ws.FootSole[i];
                                if (dCap.Length() > maxSwingStep * 1.04f)
                                {
                                    float dy = cappedSole.Y - ws.FootSole[i].Y;
                                    float remH = MathF.Sqrt(MathF.Max(0.001f, maxSwingStep * maxSwingStep - dy * dy));
                                    float curH = MathF.Sqrt(dCap.X * dCap.X + dCap.Z * dCap.Z);
                                    if (curH > remH && curH > 1e-4f)
                                    {
                                        cappedSole.X = ws.FootSole[i].X + dCap.X * (remH / curH);
                                        cappedSole.Z = ws.FootSole[i].Z + dCap.Z * (remH / curH);
                                        var reHit = SampleGroundAt(terrain, world, cappedSole.X, cappedSole.Z, comPos.Y + 0.8f);
                                        if (reHit.SurfaceY <= ws.FootSole[i].Y + maxSwingStep * 0.96f)
                                        {
                                            cappedSole.Y = MathF.Max(cappedSole.Y, reHit.SurfaceY);
                                        }
                                    }
                                }
                            }
                            else
                            {
                                Vector3 toCom = new(comPos.X - ws.FootSole[i].X, 0f, comPos.Z - ws.FootSole[i].Z);
                                float toComLen = toCom.Length();
                                cappedSole = toComLen > 1e-4f
                                    ? ws.FootSole[i] + toCom * MathF.Min(0.25f, (maxSwingStep * 0.5f) / toComLen)
                                    : ws.FootSole[i];
                                var inHit = SampleGroundAt(terrain, world, cappedSole.X, cappedSole.Z, comPos.Y + 0.8f);
                                if (inHit.SurfaceY <= ws.FootSole[i].Y + maxSwingStep * 0.92f)
                                {
                                    cappedSole.Y = MathF.Max(cappedSole.Y, inHit.SurfaceY);
                                }
                            }
                        }
                        ws.FootSole[i] = cappedSole;
                    }
                    else
                    {
                        ws.FootSole[i] = desiredSole;
                    }

                    Vector3 nBlend = Vector3.Lerp(ws.SwingStartNormal[i], ws.SwingTargetNormal[i], legS);
                    ws.FootNormal[i] = nBlend.LengthSquared() > 1e-6f ? Vector3.Normalize(nBlend) : Vector3.UnitY;
                }
            }

            // CoM/ZMP Weight-Shifted PelvisOffset + Inverted-Pendulum Vault + Critically Damped Heel Compression
            const float compOmega = 15f;
            const float compZeta = 0.78f;
            float compAcc = -compOmega * compOmega * ws.CompressionY - 2f * compZeta * compOmega * ws.CompressionVelY;
            ws.CompressionVelY += compAcc * dt;
            float minAnkleClear = float.PositiveInfinity;
            for (int i = 0; i < n; i++)
            {
                float cClear = (comPos.Y + geom.Legs[i].HipInCom.Y * scale) - (ws.FootSole[i].Y + geom.Legs[i].AnkleH * scale);
                if (cClear < minAnkleClear) minAnkleClear = cClear;
            }
            float spanRatio = geom.MeanHipSpan / MathF.Max(0.5f, geom.ModelRideHeight);
            float maxDip = Math.Clamp(0.24f - 0.15f * spanRatio, 0.06f, 0.16f) * scale;
            ws.CompressionY = Math.Clamp(ws.CompressionY + ws.CompressionVelY * dt, -maxDip, 0.16f * scale);

            Vector3 targetPelvis = Vector3.Zero;
            float brakeCrouchCoeff = geom.IsArachnidUp ? 0.025f : 0.055f;
            float brakeCrouchY = -brakeCrouchCoeff * geom.ModelHalfHeight * scale * ws.BrakingWeightBias;
            if (!ws.Grounded)
            {
                targetPelvis = new Vector3(0f, 0.10f * scale, 0f);
            }
            else if (n == 2)
            {
                float plantedSignX = ws.Planted[0] && !ws.Planted[1] ? +1f : (!ws.Planted[0] && ws.Planted[1] ? -1f : 0f);
                float lateralAmp = MathF.Abs(geom.Legs[0].HipInCom.X) * scale * 0.34f; // ~0.35..0.50 m real ZMP shift at walk
                float sprintZmpFade = 1f - 0.65f * Math.Clamp((horizSpeed - 12.5f) / 8.0f, 0f, 1f);
                float speedWeight = Math.Clamp(horizSpeed / 6.0f, 0.35f, 1.0f) * sprintZmpFade;
                float limpShiftX = (legIntegrities[1] - legIntegrities[0]) * 0.14f * scale;
                float targetPelvisX = plantedSignX * lateralAmp * swingSin * speedWeight + limpShiftX;

                float minSoleY = MathF.Min(ws.FootSole[0].Y, ws.FootSole[1].Y);
                var centerG = SampleGroundAt(terrain, world, comPos.X, comPos.Z, comPos.Y + 0.6f);
                float slopeAdjY = Math.Clamp((minSoleY - centerG.SurfaceY) * 0.65f, -0.45f * scale, 0.05f * scale);

                float sprintCrouchFrac = Math.Clamp(horizSpeed / MathF.Max(5f, grid.Spec.MaxSpeed * 0.35f), 0f, 1f);
                float sprintCrouchCoeff = 0.055f + 0.072f * straightness;
                float sprintCrouchY = -MathF.Max(sprintCrouchCoeff * geom.ModelHalfHeight * scale * sprintCrouchFrac, sprintReachCrouch);
                float vaultAmp = Math.Clamp((0.042f + 0.015f * straightness) * rideHeight, 0.12f * scale, 0.25f * scale) * (0.40f + 0.60f * speedFrac);
                float vaultY = (swingSin - 0.15f * straightness) * vaultAmp;
                if (sprintReachCrouch > maxPelvisDropLimit * 0.50f && vaultY > 0f)
                {
                    float sprintVaultFade = 1f - Math.Clamp((horizSpeed - 11.5f) / 6.0f, 0f, 0.95f);
                    vaultY *= sprintVaultFade;
                }
                float bipedPelvisY = Math.Clamp(
                    MathF.Min(0f, slopeAdjY) + sprintCrouchY + brakeCrouchY + vaultY + ws.CompressionY,
                    -maxPelvisDropLimit,
                    MathF.Min(MaxWireSafePelvisY, 0.45f * scale));
                targetPelvis = new Vector3(Math.Clamp(targetPelvisX, -MaxWireSafePelvisY, MaxWireSafePelvisY), bipedPelvisY, 0f);
            }
            else
            {
                float meanSoleY = 0.25f * (ws.FootSole[0].Y + ws.FootSole[1].Y + ws.FootSole[2].Y + ws.FootSole[3].Y);
                var centerG = SampleGroundAt(terrain, world, comPos.X, comPos.Z, comPos.Y + 0.6f);
                float minPolyAdj = -Math.Clamp(geom.MinReachHeadroom * scale * 1.6f, 0.24f * scale, 0.36f * scale);
                float maxPolyAdj = Math.Clamp(geom.MinReachHeadroom * scale * 0.8f, 0.12f * scale, 0.36f * scale);
                float polyAdjY = Math.Clamp(meanSoleY - centerG.SurfaceY, minPolyAdj, maxPolyAdj);
                float diagSignX = (ws.Planted[0] && !ws.Planted[1]) ? +1f : ((!ws.Planted[0] && ws.Planted[1]) ? -1f : 0f);
                float latShiftX = diagSignX * 0.08f * scale * swingSin * Math.Clamp(horizSpeed / 6.0f, 0.25f, 1f);
                float baseLift = Math.Clamp(0.01f * rideHeight, 0.02f * scale, 0.045f * scale);
                float vaultY = swingSin * 0.065f * scale * (0.25f + 0.75f * speedFrac) + baseLift;
                float quadSprintCrouchY = !geom.IsArachnidUp
                    ? -MathF.Max(0.095f * geom.ModelHalfHeight * scale * speedFrac, sprintReachCrouch)
                    : 0f;
                float effectivePolyAdjY = sprintReachCrouch > 0.05f ? MathF.Min(0f, polyAdjY) : polyAdjY;
                float effectiveVaultY = sprintReachCrouch > 0.05f ? vaultY * 0.25f : vaultY;
                float quadPelvisY = Math.Clamp(
                    effectivePolyAdjY + quadSprintCrouchY + brakeCrouchY + effectiveVaultY + ws.CompressionY,
                    -maxPelvisDropLimit,
                    MathF.Min(MaxWireSafePelvisY, 0.45f * scale));
                targetPelvis = new Vector3(Math.Clamp(latShiftX, -MaxWireSafePelvisY, MaxWireSafePelvisY), quadPelvisY, 0f);
            }

            float pelvisBlend = Math.Clamp(dt * 14f, 0f, 1f);
            ws.PelvisOffset = Vector3.Lerp(ws.PelvisOffset, targetPelvis, pelvisBlend);
            ws.PelvisOffset.X = Math.Clamp(ws.PelvisOffset.X, -MaxWireSafePelvisY, MaxWireSafePelvisY);
            ws.PelvisOffset.Y = Math.Clamp(ws.PelvisOffset.Y, -maxPelvisDropLimit, MathF.Min(MaxWireSafePelvisY, 0.55f * scale));
            ws.PelvisOffset.Z = Math.Clamp(ws.PelvisOffset.Z, -MaxWireSafePelvisY, MaxWireSafePelvisY);

            // Secondary Damped Torso Spring (<= 8 deg bipeds, <= 14.5 deg dorsal quads)
            Vector3 horizVel = new(vel.X, 0f, vel.Z);
            Vector3 accelWorld = dt > 1e-4f ? (horizVel - ws.PrevHorizVel) / dt : Vector3.Zero;
            Vector3 localAccel = Vector3.Transform(accelWorld, Quaternion.Conjugate(qYaw));
            float localFwdSpeed = Vector3.Dot(horizVel, fwd);

            float accelPitchGain = 0.0058f * Math.Clamp(MathF.Sqrt(MathF.Max(1000f, mass) / 2200f), 0.85f, 1.35f);
            float braceDir = MathF.Abs(localFwdSpeed) > 0.25f
                ? MathF.Sign(localFwdSpeed)
                : (ws.CommittedDriveDir.LengthSquared() > 0.25f
                    ? (Vector3.Dot(ws.CommittedDriveDir, fwd) >= 0f ? 1f : -1f)
                    : 0f);
            float dynPitch = Math.Clamp(localAccel.Z * accelPitchGain - ws.BrakingWeightBias * 0.045f * braceDir, -0.115f, 0.115f);
            float dynRoll = Math.Clamp(-angVelY * (localFwdSpeed / MathF.Max(8f, grid.Spec.MaxSpeed)) * 0.032f, -0.085f, 0.085f);

            float limpRoll = 0f;
            float limpPitch = 0f;
            if (n == 2)
            {
                // Leg 0 is Left (+X), Leg 1 is Right (-X); negative roll drops +X (Left)
                limpRoll = (legIntegrities[0] - legIntegrities[1]) * 0.075f;
            }
            else if (n == 4)
            {
                float leftInt = 0.5f * (legIntegrities[0] + legIntegrities[2]);
                float rightInt = 0.5f * (legIntegrities[1] + legIntegrities[3]);
                float frontInt = 0.5f * (legIntegrities[0] + legIntegrities[1]);
                float rearInt = 0.5f * (legIntegrities[2] + legIntegrities[3]);
                limpRoll = (leftInt - rightInt) * 0.075f;
                limpPitch = (rearInt - frontInt) * 0.055f;
            }

            float targetLeanPitch = dynPitch + limpPitch;
            float targetLeanRoll = dynRoll + limpRoll;

            if (n == 4)
            {
                // Dorsal quadruped visual support-plane alignment (<= 12 deg) + dynamic (<= 2.5 deg) => <= 14.5 deg max
                Vector3 vFront = 0.5f * (ws.FootSole[0] + ws.FootSole[1]) - 0.5f * (ws.FootSole[2] + ws.FootSole[3]);
                Vector3 vLeft = 0.5f * (ws.FootSole[0] + ws.FootSole[2]) - 0.5f * (ws.FootSole[1] + ws.FootSole[3]);
                Vector3 polyNorm = Vector3.Cross(vFront, vLeft);
                if (polyNorm.Y < 0f) polyNorm = -polyNorm;
                polyNorm = polyNorm.LengthSquared() > 1e-4f ? Vector3.Normalize(polyNorm) : Vector3.UnitY;
                if (polyNorm.Y < 0.70f) polyNorm = ws.GroundNormal.Y >= 0.70f ? ws.GroundNormal : Vector3.UnitY;

                float slopePitch = Math.Clamp(MathF.Asin(Math.Clamp(Vector3.Dot(fwd, polyNorm), -0.45f, 0.45f)) * 0.75f, -MaxQuadSlopeRad, MaxQuadSlopeRad);
                float slopeRoll = Math.Clamp(MathF.Asin(Math.Clamp(Vector3.Dot(right, polyNorm), -0.40f, 0.40f)) * 0.75f, -MaxQuadSlopeRad, MaxQuadSlopeRad);
                float slopeNorm = MathF.Sqrt(slopePitch * slopePitch + slopeRoll * slopeRoll);
                if (slopeNorm > MaxQuadSlopeRad && slopeNorm > 1e-5f)
                {
                    float sc = MaxQuadSlopeRad / slopeNorm;
                    slopePitch *= sc;
                    slopeRoll *= sc;
                }

                float quadDynPitch = Math.Clamp(dynPitch * 0.35f + limpPitch, -0.0436f, 0.0436f);
                float quadDynRoll = Math.Clamp(dynRoll * 0.45f + limpRoll, -0.0436f, 0.0436f);
                targetLeanPitch = slopePitch + quadDynPitch;
                targetLeanRoll = slopeRoll + quadDynRoll;
                float totalNorm = MathF.Sqrt(targetLeanPitch * targetLeanPitch + targetLeanRoll * targetLeanRoll);
                if (totalNorm > MaxQuadTotalRad && totalNorm > 1e-5f)
                {
                    float sc = MaxQuadTotalRad / totalNorm;
                    targetLeanPitch *= sc;
                    targetLeanRoll *= sc;
                }
            }
            else
            {
                targetLeanPitch = Math.Clamp(targetLeanPitch, -MaxBipedLeanRad, MaxBipedLeanRad);
                targetLeanRoll = Math.Clamp(targetLeanRoll, -MaxBipedLeanRad, MaxBipedLeanRad);
            }

            const float leanOmega = 11.5f;
            const float leanZeta = 0.86f;
            float pitchAcc = leanOmega * leanOmega * (targetLeanPitch - ws.LeanPitch) - 2f * leanZeta * leanOmega * ws.LeanPitchVel;
            float rollAcc = leanOmega * leanOmega * (targetLeanRoll - ws.LeanRoll) - 2f * leanZeta * leanOmega * ws.LeanRollVel;
            ws.LeanPitchVel += pitchAcc * dt;
            ws.LeanRollVel += rollAcc * dt;
            ws.LeanPitch += ws.LeanPitchVel * dt;
            ws.LeanRoll += ws.LeanRollVel * dt;

            if (n == 4)
            {
                float norm = MathF.Sqrt(ws.LeanPitch * ws.LeanPitch + ws.LeanRoll * ws.LeanRoll);
                if (norm > MaxQuadTotalRad && norm > 1e-5f)
                {
                    float sc = MaxQuadTotalRad / norm;
                    ws.LeanPitch *= sc;
                    ws.LeanRoll *= sc;
                }
            }
            else
            {
                ws.LeanPitch = Math.Clamp(ws.LeanPitch, -MaxBipedLeanRad, MaxBipedLeanRad);
                ws.LeanRoll = Math.Clamp(ws.LeanRoll, -MaxBipedLeanRad, MaxBipedLeanRad);
            }

            // Couple PelvisOffset + SecondaryLean directly into leg IK and planted-foot reach clamp
            Quaternion qLean = Quaternion.CreateFromYawPitchRoll(0f, ws.LeanPitch, ws.LeanRoll);
            Quaternion qTotal = Quaternion.Normalize(qYaw * qLean);

            // Prevent planted legs from hyper-extending or hitting MinLegReach over ridges/strides, rate-limited so actuators track cleanly
            if (ws.Grounded)
            {
                Vector3 horizPelvisShift = Vector3.Transform(new Vector3(ws.PelvisOffset.X, 0f, ws.PelvisOffset.Z), qYaw);
                float maxAllowedPelvisY = float.PositiveInfinity;
                float minAllowedPelvisY = -maxPelvisDropLimit;
                for (int i = 0; i < n; i++)
                {
                    if (!ws.Planted[i]) continue;
                    Vector3 hipOff = Vector3.Transform(geom.Legs[i].HipInCom * scale, qTotal);
                    Vector3 ankle = ws.FootSole[i] + ws.FootNormal[i] * (geom.Legs[i].AnkleH * scale);
                    float dx = (comPos.X + horizPelvisShift.X + hipOff.X) - ankle.X;
                    float dz = (comPos.Z + horizPelvisShift.Z + hipOff.Z) - ankle.Z;
                    float hSq = dx * dx + dz * dz;
                    float maxR = geom.Legs[i].MaxLegReach * scale * 0.992f;
                    float remYMax = MathF.Sqrt(MathF.Max(0f, maxR * maxR - hSq));
                    float maxComY = ankle.Y - hipOff.Y + remYMax;
                    maxAllowedPelvisY = MathF.Min(maxAllowedPelvisY, maxComY - comPos.Y);

                    float minR = geom.Legs[i].MinLegReach * scale * 1.05f;
                    float remYMin = MathF.Sqrt(MathF.Max(0f, minR * minR - hSq));
                    float minComY = ankle.Y - hipOff.Y + remYMin;
                    minAllowedPelvisY = MathF.Max(minAllowedPelvisY, minComY - comPos.Y);
                }
                if (minAllowedPelvisY > maxAllowedPelvisY)
                {
                    minAllowedPelvisY = maxAllowedPelvisY;
                }
                float clampedPelvisY = Math.Clamp(ws.PelvisOffset.Y, minAllowedPelvisY, maxAllowedPelvisY);
                float maxPelvisRate = 9.0f * MathF.Max(1f, scale) * dt;
                if (clampedPelvisY < ws.PelvisOffset.Y)
                {
                    ws.PelvisOffset.Y = MathF.Max(-maxPelvisDropLimit, MathF.Max(clampedPelvisY, ws.PelvisOffset.Y - maxPelvisRate));
                }
                else if (clampedPelvisY > ws.PelvisOffset.Y)
                {
                    ws.PelvisOffset.Y = MathF.Min(MathF.Min(MaxWireSafePelvisY, 0.55f * scale), MathF.Min(clampedPelvisY, ws.PelvisOffset.Y + maxPelvisRate));
                }
            }
            ws.PelvisOffset.Y = Math.Clamp(ws.PelvisOffset.Y, -maxPelvisDropLimit, MathF.Min(MaxWireSafePelvisY, 0.55f * scale));

            Vector3 pelvisWorldShift = Vector3.Transform(ws.PelvisOffset, qYaw);

            int curPlantedLegs = 0;
            for (int k = 0; k < n; k++)
            {
                if (ws.Planted[k]) curPlantedLegs++;
            }

            // Keep planted soles grounded inside 0.995 * MaxLegReach, and clamp swinging/airborne soles on 3D reach sphere
            for (int i = 0; i < n; i++)
            {
                Vector3 hipTotalW = comPos + pelvisWorldShift + Vector3.Transform(geom.Legs[i].HipInCom * scale, qTotal);
                float ankleH = geom.Legs[i].AnkleH * scale;
                float maxReach = geom.Legs[i].MaxLegReach * scale * 0.995f;
                Vector3 oldSole = ws.FootSole[i];
                if (ws.Grounded && ws.Planted[i])
                {
                    // Arachnid planted inward-radial clearance guard: if a tight turn sweeps the hip over a planted foot
                    // below 0.54*scale (checked in both qTotal and qYaw frames), ensure another leg is planted and lift the pinched leg.
                    if (geom.IsArachnidUp && stepping)
                    {
                        Vector3 hipYawArach = comPos + pelvisWorldShift + Vector3.Transform(geom.Legs[i].HipInCom * scale, qYaw);
                        float pRadX = oldSole.X - hipTotalW.X;
                        float pRadZ = oldSole.Z - hipTotalW.Z;
                        float pRadTotal = MathF.Sqrt(pRadX * pRadX + pRadZ * pRadZ);
                        float pRadYawX = oldSole.X - hipYawArach.X;
                        float pRadYawZ = oldSole.Z - hipYawArach.Z;
                        float pRadYaw = MathF.Sqrt(pRadYawX * pRadYawX + pRadYawZ * pRadYawZ);
                        float pRad = MathF.Min(pRadTotal, pRadYaw);
                        if (pRad < 0.54f * scale)
                        {
                            if (curPlantedLegs <= 1)
                            {
                                float pinchJump = 1.48f * MathF.Max(1f, scale);
                                for (int j = 0; j < n; j++)
                                {
                                    if (j == i || ws.Planted[j]) continue;
                                    Vector3 hipJ = comPos + pelvisWorldShift + Vector3.Transform(geom.Legs[j].HipInCom * scale, qTotal);
                                    Vector3 hipJYaw = comPos + pelvisWorldShift + Vector3.Transform(geom.Legs[j].HipInCom * scale, qYaw);
                                    float ankleHJ = geom.Legs[j].AnkleH * scale;
                                    float reachJ = geom.Legs[j].MaxLegReach * scale * 0.94f;
                                    Vector3 preSJ = j switch { 0 => preTickSole0, 1 => preTickSole1, 2 => preTickSole2, _ => preTickSole3 };
                                    Vector3 prefJ = ws.SwingTargetSole[j];
                                    Vector3 prefDelta = prefJ - preSJ;
                                    float prefLen = prefDelta.Length();
                                    if (prefLen > pinchJump && prefLen > 1e-5f)
                                    {
                                        prefJ = preSJ + prefDelta * (pinchJump / prefLen);
                                    }
                                    Vector3 restWJ = comPos + Vector3.Transform(new Vector3(geom.Legs[j].RestFootXZ.X * scale, 0f, geom.Legs[j].RestFootXZ.Y * scale), qYaw);
                                    bool plantedPinch = false;
                                    for (int p = 0; p < 4; p++)
                                    {
                                        float txJ, tzJ;
                                        if (p == 0) { txJ = prefJ.X; tzJ = prefJ.Z; }
                                        else if (p == 1) { txJ = ws.FootSole[j].X; tzJ = ws.FootSole[j].Z; }
                                        else if (p == 2) { txJ = preSJ.X; tzJ = preSJ.Z; }
                                        else { txJ = restWJ.X; tzJ = restWJ.Z; }
                                        float dxA = txJ - hipJ.X;
                                        float dzA = tzJ - hipJ.Z;
                                        float rA = MathF.Sqrt(dxA * dxA + dzA * dzA);
                                        float minR = 0.86f * scale;
                                        if (rA < minR)
                                        {
                                            Vector3 f0W = Vector3.Transform(geom.Legs[j].LegFwd0, qYaw);
                                            f0W.Y = 0f;
                                            Vector2 outD = rA > 1e-4f
                                                ? new Vector2(dxA / rA, dzA / rA)
                                                : (f0W.LengthSquared() > 1e-5f ? Vector2.Normalize(new Vector2(f0W.X, f0W.Z)) : Vector2.UnitY);
                                            txJ = hipJ.X + outD.X * minR;
                                            tzJ = hipJ.Z + outD.Y * minR;
                                        }
                                        var gJ = SampleGroundAt(terrain, world, txJ, tzJ, comPos.Y + 0.8f);
                                        Vector3 candJ = new(txJ, gJ.SurfaceY, tzJ);
                                        Vector3 candNJ = gJ.Normal;
                                        if (ClampSoleToReach(hipJ, ankleHJ, reachJ, comPos, terrain, world, comPos.Y + 0.8f, ref candJ, out Vector3 cNJ))
                                        {
                                            candNJ = cNJ;
                                        }
                                        float cRadTotal = MathF.Sqrt((candJ.X - hipJ.X) * (candJ.X - hipJ.X) + (candJ.Z - hipJ.Z) * (candJ.Z - hipJ.Z));
                                        float cRadYaw = MathF.Sqrt((candJ.X - hipJYaw.X) * (candJ.X - hipJYaw.X) + (candJ.Z - hipJYaw.Z) * (candJ.Z - hipJYaw.Z));
                                        var chkJ = SampleGroundAt(terrain, world, candJ.X, candJ.Z, comPos.Y + 0.8f);
                                        if (MathF.Min(cRadTotal, cRadYaw) >= 0.56f * scale && (candJ - preSJ).Length() <= pinchJump && MathF.Abs(candJ.Y - chkJ.SurfaceY) <= 0.055f * scale)
                                        {
                                            ws.FootSole[j] = candJ;
                                            ws.FootNormal[j] = candNJ;
                                            ws.Planted[j] = true;
                                            curPlantedLegs++;
                                            ws.StanceGroup = IsInGroup(n, j, 0) ? 0 : 1;
                                            ws.SwingTime = 0f;
                                            ws.SwingPhase = effOverlap;
                                            plantedPinch = true;
                                            break;
                                        }
                                    }
                                    if (plantedPinch) break;
                                }
                            }
                            if (curPlantedLegs > 1)
                            {
                                ws.Planted[i] = false;
                                curPlantedLegs--;
                                ws.SwingStartSole[i] = oldSole;
                                ws.SwingStartNormal[i] = ws.FootNormal[i];
                                Vector3 f0W = Vector3.Transform(geom.Legs[i].LegFwd0, qYaw);
                                f0W.Y = 0f;
                                Vector2 outDir = pRadTotal > 1e-4f
                                    ? new Vector2(pRadX / pRadTotal, pRadZ / pRadTotal)
                                    : (f0W.LengthSquared() > 1e-5f ? Vector2.Normalize(new Vector2(f0W.X, f0W.Z)) : Vector2.UnitY);
                                float outRad = MathF.Min(0.60f * scale, pRadTotal + 0.16f * scale);
                                Vector3 stepOutSole = new(hipTotalW.X + outDir.X * outRad, oldSole.Y + 0.07f * scale, hipTotalW.Z + outDir.Y * outRad);
                                var gOut = SampleGroundAt(terrain, world, stepOutSole.X, stepOutSole.Z, comPos.Y + 0.8f);
                                stepOutSole.Y = MathF.Max(stepOutSole.Y, gOut.SurfaceY + 0.07f * scale);
                                ws.FootSole[i] = stepOutSole;
                                ws.FootNormal[i] = gOut.Normal;
                            }
                        }
                    }

                    Vector3 oldAnkle = oldSole + ws.FootNormal[i] * ankleH;
                    if (ws.Planted[i] && (oldAnkle - hipTotalW).Length() > maxReach)
                    {
                        bool wasPlantedI = i switch { 0 => preTickPlanted0, 1 => preTickPlanted1, 2 => preTickPlanted2, _ => preTickPlanted3 };
                        Vector3 clampedSole = oldSole;
                        bool changed = ClampSoleToReach(hipTotalW, ankleH, maxReach, comPos, terrain, world, comPos.Y + 0.8f, ref clampedSole, out Vector3 clampedN);
                        if (!wasPlantedI)
                        {
                            // Foot just touched down this tick: reconcile final qTotal/PelvisOffset reach directly at landing without unplanting or recording stance slip.
                            if (changed)
                            {
                                ws.FootSole[i] = clampedSole;
                                ws.FootNormal[i] = clampedN;
                            }
                            continue;
                        }
                        Vector3 slipVec = clampedSole - oldSole;
                        float horizDrag = MathF.Sqrt(slipVec.X * slipVec.X + slipVec.Z * slipVec.Z);
                        bool wouldExceedSlip = changed && (horizDrag >= 0.055f || slipVec.Length() > 0.85f * MathF.Max(1f, scale) || MathF.Abs(slipVec.Y) > 0.65f * MathF.Max(1f, scale));

                        // Emergency foot handoff: if a lone stance leg would visibly drag/slip, plant an unplanted leg cleanly inside qTotal reach BEFORE lifting!
                        if (wouldExceedSlip && curPlantedLegs <= 1)
                        {
                            float handoffJump = 1.48f * MathF.Max(1f, scale);
                            float curbProbeR = MathF.Min(0.95f * scale, MathF.Max(0.45f * scale, geom.MeanHipSpan * scale * 0.72f));
                            for (int j = 0; j < n; j++)
                            {
                                if (j == i || ws.Planted[j]) continue;
                                Vector3 hipJ = comPos + pelvisWorldShift + Vector3.Transform(geom.Legs[j].HipInCom * scale, qTotal);
                                float ankleHJ = geom.Legs[j].AnkleH * scale;
                                float reachJ = geom.Legs[j].MaxLegReach * scale * 0.975f;
                                Vector3 preSJ = j switch { 0 => preTickSole0, 1 => preTickSole1, 2 => preTickSole2, _ => preTickSole3 };
                                Vector3 startJ = ws.FootSole[j];
                                Vector3 prefJ = ws.SwingTargetSole[j];
                                Vector3 prefDelta = prefJ - preSJ;
                                float prefLen = prefDelta.Length();
                                if (prefLen > handoffJump && prefLen > 1e-5f)
                                {
                                    prefJ = preSJ + prefDelta * (handoffJump / prefLen);
                                }
                                Vector3 restWJ = comPos + Vector3.Transform(new Vector3(geom.Legs[j].RestFootXZ.X * scale, 0f, geom.Legs[j].RestFootXZ.Y * scale), qYaw);
                                bool plantedJ = false;
                                for (int p = 0; p < 23; p++)
                                {
                                    float txJ, tzJ;
                                    if (p == 0) { txJ = prefJ.X; tzJ = prefJ.Z; }
                                    else if (p == 1) { txJ = startJ.X; tzJ = startJ.Z; }
                                    else if (p == 2) { txJ = preSJ.X; tzJ = preSJ.Z; }
                                    else if (p == 3) { txJ = restWJ.X; tzJ = restWJ.Z; }
                                    else if (p < 7)
                                    {
                                        float blend = (p - 3) / 3f;
                                        txJ = prefJ.X + (comPos.X - prefJ.X) * blend;
                                        tzJ = prefJ.Z + (comPos.Z - prefJ.Z) * blend;
                                    }
                                    else
                                    {
                                        int idx = p - 7;
                                        float ringR = idx < 8 ? curbProbeR * 0.48f : curbProbeR;
                                        float ang = (idx & 7) * (MathF.PI * 0.25f);
                                        Vector3 dirP = fwd * MathF.Cos(ang) + right * MathF.Sin(ang);
                                        txJ = comPos.X + dirP.X * ringR;
                                        tzJ = comPos.Z + dirP.Z * ringR;
                                    }
                                    if (geom.IsArachnidUp)
                                    {
                                        float dxA = txJ - hipJ.X;
                                        float dzA = tzJ - hipJ.Z;
                                        float rA = MathF.Sqrt(dxA * dxA + dzA * dzA);
                                        float minR = 0.86f * scale;
                                        if (rA < minR)
                                        {
                                            Vector3 f0W = Vector3.Transform(geom.Legs[j].LegFwd0, qYaw);
                                            f0W.Y = 0f;
                                            Vector2 outD = rA > 1e-4f
                                                ? new Vector2(dxA / rA, dzA / rA)
                                                : (f0W.LengthSquared() > 1e-5f ? Vector2.Normalize(new Vector2(f0W.X, f0W.Z)) : Vector2.UnitY);
                                            txJ = hipJ.X + outD.X * minR;
                                            tzJ = hipJ.Z + outD.Y * minR;
                                        }
                                    }
                                    var gJ = SampleGroundAt(terrain, world, txJ, tzJ, comPos.Y + 0.8f);
                                    Vector3 candJ = new(txJ, gJ.SurfaceY, tzJ);
                                    Vector3 candNJ = gJ.Normal;
                                    if (ClampSoleToReach(hipJ, ankleHJ, reachJ, comPos, terrain, world, comPos.Y + 0.8f, ref candJ, out Vector3 cNJ))
                                    {
                                        candNJ = cNJ;
                                    }
                                    if (geom.IsArachnidUp)
                                    {
                                        float cRad = MathF.Sqrt((candJ.X - hipJ.X) * (candJ.X - hipJ.X) + (candJ.Z - hipJ.Z) * (candJ.Z - hipJ.Z));
                                        if (cRad < 0.56f * scale) continue;
                                    }
                                    if ((candJ - preSJ).Length() <= handoffJump)
                                    {
                                        var chkJ = SampleGroundAt(terrain, world, candJ.X, candJ.Z, comPos.Y + 0.8f);
                                        if (MathF.Abs(candJ.Y - chkJ.SurfaceY) <= 0.055f * scale)
                                        {
                                            ws.FootSole[j] = candJ;
                                            ws.FootNormal[j] = candNJ;
                                            ws.Planted[j] = true;
                                            curPlantedLegs++;
                                            ws.StanceGroup = IsInGroup(n, j, 0) ? 0 : 1;
                                            ws.SwingTime = 0f;
                                            ws.SwingPhase = effOverlap;
                                            plantedJ = true;
                                            break;
                                        }
                                    }
                                }
                                if (plantedJ) break;
                            }
                        }

                        if (changed && (!wouldExceedSlip || curPlantedLegs <= 1))
                        {
                            ws.FootSole[i] = clampedSole;
                            ws.FootNormal[i] = clampedN;
                            if (horizDrag > ws.MaxFootSlipM)
                            {
                                ws.MaxFootSlipM = horizDrag;
                            }
                        }
                        else if (changed)
                        {
                            // Cleanly lift over-extended stance leg while another leg supports the chassis (zero stance drag!)
                            ws.Planted[i] = false;
                            curPlantedLegs--;
                            ws.SwingStartSole[i] = oldSole;
                            ws.SwingStartNormal[i] = ws.FootNormal[i];
                            float maxUnplantStep = 0.30f * MathF.Max(1f, scale);
                            float slipLen = slipVec.Length();
                            Vector3 nextSole = slipLen > maxUnplantStep && slipLen > 1e-5f
                                ? oldSole + slipVec * (maxUnplantStep / slipLen)
                                : clampedSole;
                            var gStep = SampleGroundAt(terrain, world, nextSole.X, nextSole.Z, comPos.Y + 0.8f);
                            if (gStep.SurfaceY <= oldSole.Y + maxUnplantStep * 0.90f && nextSole.Y < gStep.SurfaceY)
                            {
                                ProjectSoleAboveGroundWithinReach(hipTotalW, comPos, ankleH, maxReach, terrain, world, comPos.Y + 0.8f, 0f, ref nextSole, out Vector3 pNorm);
                                ws.FootNormal[i] = pNorm;
                            }
                            Vector3 nextDelta = (nextSole + ws.FootNormal[i] * ankleH) - hipTotalW;
                            float nextDist = nextDelta.Length();
                            float unplantMaxR = maxReach * 1.025f + 0.029f;
                            if (nextDist > unplantMaxR && nextDist > 1e-5f)
                            {
                                Vector3 uAnk = hipTotalW + nextDelta * (unplantMaxR / nextDist);
                                nextSole = uAnk - ws.FootNormal[i] * ankleH;
                                ProjectSoleAboveGroundWithinReach(hipTotalW, comPos, ankleH, unplantMaxR, terrain, world, comPos.Y + 0.8f, 0f, ref nextSole, out Vector3 pNorm2);
                                ws.FootNormal[i] = pNorm2;
                            }
                            ws.FootSole[i] = nextSole;
                        }
                    }
                }
                else
                {
                    Vector3 ankle = oldSole + ws.FootNormal[i] * ankleH;
                    Vector3 delta = ankle - hipTotalW;
                    float dist = delta.Length();
                    if (dist > maxReach && dist > 1e-5f)
                    {
                        bool justLifted = ws.Grounded && (i switch { 0 => jl0, 1 => jl1, 2 => jl2, _ => jl3 });
                        float maxRetract = 0.22f * MathF.Max(1f, scale);
                        float targetDist = justLifted
                            ? MathF.Min(maxReach * 1.025f + 0.029f, MathF.Max(maxReach, dist - maxRetract))
                            : maxReach;
                        Vector3 clampedAnkle = hipTotalW + delta * (targetDist / dist);
                        Vector3 clampedSole = clampedAnkle - ws.FootNormal[i] * ankleH;
                        ProjectSoleAboveGroundWithinReach(hipTotalW, comPos, ankleH, targetDist, terrain, world, comPos.Y + 0.8f, 0f, ref clampedSole, out Vector3 pNorm3);
                        ws.FootNormal[i] = pNorm3;
                        ws.FootSole[i] = clampedSole;
                    }
                }

                if ((comPos - ws.CurrSnap.ComPos).LengthSquared() <= 16f)
                {
                    Vector3 startS = i switch { 0 => preTickSole0, 1 => preTickSole1, 2 => preTickSole2, _ => preTickSole3 };
                    if (ws.Grounded && !ws.WasAirborne)
                    {
                        bool wasPlanted = i switch { 0 => preTickPlanted0, 1 => preTickPlanted1, 2 => preTickPlanted2, _ => preTickPlanted3 };
                        if (wasPlanted && !ws.Planted[i])
                        {
                            Vector3 liftDelta = ws.FootSole[i] - startS;
                            float liftLen = liftDelta.Length();
                            float maxLiftoffMove = 0.34f * MathF.Max(1f, scale);
                            if (liftLen > maxLiftoffMove && liftLen > 1e-5f)
                            {
                                Vector3 cappedLift = startS + liftDelta * (maxLiftoffMove / liftLen);
                                Vector3 liftDeltaHip = (cappedLift + ws.FootNormal[i] * ankleH) - hipTotalW;
                                float liftHipDist = liftDeltaHip.Length();
                                float liftMaxR = maxReach * 1.025f + 0.029f;
                                if (liftHipDist > liftMaxR && liftHipDist > 1e-5f)
                                {
                                    cappedLift = (hipTotalW + liftDeltaHip * (liftMaxR / liftHipDist)) - ws.FootNormal[i] * ankleH;
                                    ProjectSoleAboveGroundWithinReach(hipTotalW, comPos, ankleH, liftMaxR, terrain, world, comPos.Y + 0.8f, 0f, ref cappedLift, out Vector3 liftNorm);
                                    ws.FootNormal[i] = liftNorm;
                                }
                                if ((cappedLift - startS).Length() < liftLen)
                                {
                                    ws.FootSole[i] = cappedLift;
                                }
                            }
                        }
                    }

                    Vector3 tickDelta = ws.FootSole[i] - startS;
                    float tickLen = tickDelta.Length();
                    float maxTickDisp = 1.54f * MathF.Max(1f, scale);
                    if (tickLen > maxTickDisp && tickLen > 1e-5f)
                    {
                        Vector3 capped = startS + tickDelta * (maxTickDisp / tickLen);
                        float tickMaxR = maxReach * 1.025f + 0.029f;
                        var capGround = SampleGroundAt(terrain, world, capped.X, capped.Z, comPos.Y + 0.8f);
                        if (ws.Planted[i] &&
                            MathF.Abs(capped.Y - capGround.SurfaceY) <= 0.65f * MathF.Max(1f, scale) &&
                            MathF.Abs((capGround.SurfaceY + capGround.Normal.Y * ankleH) - hipTotalW.Y) < tickMaxR * 0.98f)
                        {
                            capped.Y = capGround.SurfaceY;
                            ws.FootNormal[i] = capGround.Normal;
                        }
                        else if (capped.Y < capGround.SurfaceY &&
                            capGround.SurfaceY <= startS.Y + maxTickDisp * 0.95f &&
                            MathF.Abs((capGround.SurfaceY + capGround.Normal.Y * ankleH) - hipTotalW.Y) < tickMaxR * 0.98f)
                        {
                            ProjectSoleAboveGroundWithinReach(hipTotalW, comPos, ankleH, tickMaxR, terrain, world, comPos.Y + 0.8f, 0f, ref capped, out Vector3 capNorm);
                            ws.FootNormal[i] = capNorm;
                        }
                        Vector3 cappedAnk = capped + ws.FootNormal[i] * ankleH;
                        float cappedDist = (cappedAnk - hipTotalW).Length();
                        if (cappedDist > tickMaxR && cappedDist > 1e-5f)
                        {
                            capped = (hipTotalW + (cappedAnk - hipTotalW) * (maxReach / cappedDist)) - ws.FootNormal[i] * ankleH;
                        }
                        Vector3 postCapDelta = capped - startS;
                        float postCapLen = postCapDelta.Length();
                        if (postCapLen > maxTickDisp && postCapLen > 1e-5f)
                        {
                            capped = startS + postCapDelta * (maxTickDisp / postCapLen);
                        }
                        ws.FootSole[i] = capped;
                    }
                }
            }

            int activePlantedCount = 0;
            for (int i = 0; i < n; i++)
            {
                if (ws.Grounded && ws.Planted[i]) activePlantedCount++;
            }
            if (ws.Grounded && !ws.IsAirborne && activePlantedCount == 0)
            {
                int bestIdx = -1;
                float bestDistSq = float.PositiveInfinity;
                Vector3 bestSole = Vector3.Zero;
                Vector3 bestNorm = Vector3.UnitY;
                int softIdx = -1;
                float softErr = float.PositiveInfinity;
                Vector3 softSole = Vector3.Zero;
                Vector3 softNorm = Vector3.UnitY;
                float maxRecoverJump = 1.50f * MathF.Max(1f, scale);
                float curbProbeR = MathF.Min(0.95f * scale, MathF.Max(0.45f * scale, geom.MeanHipSpan * scale * 0.72f));
                for (int i = 0; i < n; i++)
                {
                    Vector3 hipW = comPos + pelvisWorldShift + Vector3.Transform(geom.Legs[i].HipInCom * scale, qTotal);
                    float ankleH = geom.Legs[i].AnkleH * scale;
                    float legR = geom.Legs[i].MaxLegReach * scale * 0.985f;
                    Vector3 preS = i switch { 0 => preTickSole0, 1 => preTickSole1, 2 => preTickSole2, _ => preTickSole3 };
                    Vector3 restW = comPos + Vector3.Transform(new Vector3(geom.Legs[i].RestFootXZ.X * scale, 0f, geom.Legs[i].RestFootXZ.Y * scale), qYaw);
                    for (int p = 0; p < 23; p++)
                    {
                        float rx, rz;
                        if (p == 0) { rx = preS.X; rz = preS.Z; }
                        else if (p == 1) { rx = ws.FootSole[i].X; rz = ws.FootSole[i].Z; }
                        else if (p == 2) { rx = restW.X; rz = restW.Z; }
                        else if (p < 7)
                        {
                            float blend = (p - 2) * 0.25f;
                            rx = ws.FootSole[i].X + (comPos.X - ws.FootSole[i].X) * blend;
                            rz = ws.FootSole[i].Z + (comPos.Z - ws.FootSole[i].Z) * blend;
                        }
                        else
                        {
                            int idx = p - 7;
                            float ringR = idx < 8 ? curbProbeR * 0.48f : curbProbeR;
                            float ang = (idx & 7) * (MathF.PI * 0.25f);
                            Vector3 dirP = fwd * MathF.Cos(ang) + right * MathF.Sin(ang);
                            rx = comPos.X + dirP.X * ringR;
                            rz = comPos.Z + dirP.Z * ringR;
                        }
                        if (geom.IsArachnidUp)
                        {
                            float dxA = rx - hipW.X;
                            float dzA = rz - hipW.Z;
                            float rA = MathF.Sqrt(dxA * dxA + dzA * dzA);
                            float minR = 0.86f * scale;
                            if (rA < minR)
                            {
                                Vector3 f0W = Vector3.Transform(geom.Legs[i].LegFwd0, qYaw);
                                f0W.Y = 0f;
                                Vector2 outD = rA > 1e-4f
                                    ? new Vector2(dxA / rA, dzA / rA)
                                    : (f0W.LengthSquared() > 1e-5f ? Vector2.Normalize(new Vector2(f0W.X, f0W.Z)) : Vector2.UnitY);
                                rx = hipW.X + outD.X * minR;
                                rz = hipW.Z + outD.Y * minR;
                            }
                        }
                        var gh = SampleGroundAt(terrain, world, rx, rz, comPos.Y + 0.8f);
                        Vector3 cand = new(rx, gh.SurfaceY, rz);
                        Vector3 candN = gh.Normal;
                        if (ClampSoleToReach(hipW, ankleH, legR, comPos, terrain, world, comPos.Y + 0.8f, ref cand, out Vector3 cN))
                        {
                            candN = cN;
                        }
                        if (geom.IsArachnidUp)
                        {
                            float cRad = MathF.Sqrt((cand.X - hipW.X) * (cand.X - hipW.X) + (cand.Z - hipW.Z) * (cand.Z - hipW.Z));
                            if (cRad < 0.56f * scale) continue;
                        }
                        var chk = SampleGroundAt(terrain, world, cand.X, cand.Z, comPos.Y + 0.8f);
                        float yErr = MathF.Abs(cand.Y - chk.SurfaceY);
                        float dPre = (cand - preS).Length();
                        if (yErr <= 0.055f * scale && dPre <= maxRecoverJump)
                        {
                            float dSq = dPre * dPre;
                            if (dSq < bestDistSq)
                            {
                                bestDistSq = dSq;
                                bestIdx = i;
                                bestSole = cand;
                                bestNorm = candN;
                            }
                            break;
                        }
                        if (dPre <= maxRecoverJump && yErr < softErr)
                        {
                            softErr = yErr;
                            softIdx = i;
                            softSole = cand;
                            softNorm = candN;
                        }
                    }
                }
                if (bestIdx >= 0)
                {
                    ws.FootSole[bestIdx] = bestSole;
                    ws.FootNormal[bestIdx] = bestNorm;
                    ws.Planted[bestIdx] = true;
                    activePlantedCount = 1;
                }
                else if (softIdx >= 0)
                {
                    ws.FootSole[softIdx] = softSole;
                    ws.FootNormal[softIdx] = softNorm;
                    ws.Planted[softIdx] = true;
                    activePlantedCount = 1;
                }
            }

            float subDt = dt * 0.25f;
            float limbI = MathF.Max(1f, mass * scale * scale * 0.025f);
            float kpBaseStance = geom.IsArachnidUp ? 5600f : 8800f;
            float kpBaseSwing = geom.IsArachnidUp ? 4400f : 6800f;
            float kpStance = limbI * kpBaseStance;
            float kpSwing = limbI * kpBaseSwing;
            float kdStance = limbI * (2f * 0.85f * MathF.Sqrt(kpBaseStance));
            float kdSwing = limbI * (2f * 0.85f * MathF.Sqrt(kpBaseSwing));
            float tauLimitBase = limbI * (geom.IsArachnidUp ? 700f : 1500f);
            float tauSwapHipCap = limbI * 660f;
            float tauLimitAnkle = limbI * 1800f;

            float impactSpike = Math.Clamp(-ws.CompressionVelY * 0.55f, 0f, 1.4f);

            for (int i = 0; i < n; i++)
            {
                Vector3 hipWorld = comPos + pelvisWorldShift + Vector3.Transform(geom.Legs[i].HipInCom * scale, qTotal);
                Vector3 ankleWorld = ws.FootSole[i] + ws.FootNormal[i] * (geom.Legs[i].AnkleH * scale);
                float legToePitch = ws.Planted[i] ? 0f : swingToePitch;
                WalkerLegAngles target = SolveLegTargetAngles(
                    geom, scale, i, hipWorld, qTotal, ankleWorld, ws.FootNormal[i], legToePitch,
                    ws.Actuators[i].Theta.HipRoll, hasPrevCoxaYaw: true);

                bool planted = ws.Planted[i];
                bool wasPlanted = i switch { 0 => preTickPlanted0, 1 => preTickPlanted1, 2 => preTickPlanted2, _ => preTickPlanted3 };
                bool isTouchdownTick = !wasPlanted && planted;
                float kp = planted ? kpStance : kpSwing;
                float kd = planted ? kdStance : kdSwing;
                float tauMax = tauLimitBase * legIntegrities[i];
                float tauHipMax = isTouchdownTick ? MathF.Min(tauMax, tauSwapHipCap * legIntegrities[i]) : tauMax;
                float tauAnkleMax = tauLimitAnkle * legIntegrities[i];
                // Keep non-arachnid HipPitch / KneeFlex / HockFlex 1:1 phase-locked so rapid extension never outruns hip swing
                float kpKnee = geom.IsArachnidUp ? kp * 1.25f : kp;
                float kdKnee = geom.IsArachnidUp ? kd * 1.12f : kd;
                float tauKnee = geom.IsArachnidUp ? tauMax * 1.25f : tauMax;

                ref var act = ref ws.Actuators[i];
                WalkerLegAngles prevTgt = ws.HasPrevTarget ? ws.PrevTargetAngles[i] : target;
                float invDt = dt > 1e-5f ? 1f / dt : 0f;
                float ffGain = (ws.HasPrevTarget && !geom.IsArachnidUp && !isTouchdownTick) ? 0.50f : 0f;
                static float SmoothTargetOmega(float cur, float prev, float invDt, float gain)
                {
                    float d = cur - prev;
                    return gain > 0f && MathF.Abs(d) < 0.22f ? Math.Clamp(d * invDt, -6f, 6f) * gain : 0f;
                }
                float refHipPitch = SmoothTargetOmega(target.HipPitch, prevTgt.HipPitch, invDt, ffGain);
                float refHipRoll = SmoothTargetOmega(target.HipRoll, prevTgt.HipRoll, invDt, ffGain);
                float refKnee = SmoothTargetOmega(target.KneeFlex, prevTgt.KneeFlex, invDt, ffGain);
                float refHock = SmoothTargetOmega(target.HockFlex, prevTgt.HockFlex, invDt, ffGain);
                float refAnkle = SmoothTargetOmega(target.AnklePitch, prevTgt.AnklePitch, invDt, ffGain);
                for (int sub = 0; sub < 4; sub++)
                {
                    StepDof(ref act.Theta.HipPitch, ref act.Omega.HipPitch, target.HipPitch, refHipPitch, kp, kd, tauHipMax, limbI, 0f, subDt);
                    StepDof(ref act.Theta.HipRoll, ref act.Omega.HipRoll, target.HipRoll, refHipRoll, kp, kd, tauMax, limbI, 0f, subDt, geom.IsArachnidUp ? float.PositiveInfinity : 3.08f);
                    StepDof(ref act.Theta.KneeFlex, ref act.Omega.KneeFlex, target.KneeFlex, refKnee, kpKnee, kdKnee, tauKnee, limbI, 0f, subDt);
                    if (geom.IsDigitigrade)
                    {
                        StepDof(ref act.Theta.HockFlex, ref act.Omega.HockFlex, target.HockFlex, refHock, kp, kd, tauMax, limbI, 0f, subDt);
                    }
                    else
                    {
                        act.Theta.HockFlex = 0f;
                        act.Omega.HockFlex = 0f;
                    }
                    StepDof(ref act.Theta.AnklePitch, ref act.Omega.AnklePitch, target.AnklePitch, refAnkle, kp * 1.35f, kd * 1.16f, tauAnkleMax, limbI, 0f, subDt);
                }
                if (geom.IsArachnidUp)
                {
                    while (act.Theta.HipRoll > MathF.PI) act.Theta.HipRoll -= MathF.Tau;
                    while (act.Theta.HipRoll <= -MathF.PI) act.Theta.HipRoll += MathF.Tau;
                }
                ws.PrevTargetAngles[i] = target;

                if (!ws.Grounded || !planted)
                {
                    ws.LoadG[i] = 0f;
                }
                else
                {
                    float stanceShare = n == 2
                        ? (activePlantedCount == 1 ? 1.85f : 1.00f)
                        : (4f / MathF.Max(1, activePlantedCount) * 0.65f);
                    float integWeight = 0.20f + 0.80f * legIntegrities[i];
                    ws.LoadG[i] = (stanceShare + impactSpike) * integWeight;
                }
            }

            ws.HasPrevTarget = true;
            ws.CurrSnap = ws.BuildSnapshot(comPos, qYaw, mass);
        }

        private static void StepDof(
            ref float theta,
            ref float omega,
            float target,
            float targetOmega,
            float kp,
            float kd,
            float tauMax,
            float inertia,
            float recoilTorque,
            float dt,
            float maxAbsAngle = 3.08f)
        {
            float err = target - theta;
            float tau = Math.Clamp(kp * err + kd * (targetOmega - omega), -tauMax, tauMax) + recoilTorque;
            omega += (tau / inertia) * dt;
            float next = theta + omega * dt;
            theta = float.IsFinite(maxAbsAngle) ? Math.Clamp(next, -maxAbsAngle, maxAbsAngle) : next;
        }

        private static bool IsInGroup(int legCount, int legIdx, int group)
        {
            if (legCount == 2)
            {
                return legIdx == group;
            }
            bool isDiag0 = legIdx == 0 || legIdx == 3;
            return group == 0 ? isDiag0 : !isDiag0;
        }

        internal static bool ClampSoleToReach(
            Vector3 hipWorld,
            float ankleH,
            float maxReach,
            Vector3 chassisCenterWorld,
            TerrainField terrain,
            Box3DSoaWorld? world,
            float referenceMaxY,
            ref Vector3 sole,
            out Vector3 normal)
        {
            if (!IsFinite(hipWorld) || !float.IsFinite(ankleH) || !float.IsFinite(maxReach) || maxReach <= 0f)
            {
                if (!IsFinite(sole))
                {
                    sole = IsFinite(chassisCenterWorld) ? chassisCenterWorld : Vector3.Zero;
                }
                normal = Vector3.UnitY;
                return false;
            }
            if (!IsFinite(sole))
            {
                var gFallback = SampleGroundAt(terrain, world, hipWorld.X, hipWorld.Z, referenceMaxY);
                sole = new Vector3(hipWorld.X, gFallback.SurfaceY, hipWorld.Z);
                normal = gFallback.Normal;
                return true;
            }

            var g0 = SampleGroundAt(terrain, world, sole.X, sole.Z, referenceMaxY);
            normal = g0.Normal;
            Vector3 ankle0 = sole + normal * ankleH;
            if ((ankle0 - hipWorld).Length() <= maxReach)
            {
                return false;
            }

            float fx = sole.X;
            float fz = sole.Z;
            WalkableSurfaceHit finalHit = g0;
            float dy0 = (g0.SurfaceY + g0.Normal.Y * ankleH) - hipWorld.Y;
            if (MathF.Abs(dy0) < maxReach * 0.995f)
            {
                for (int iter = 0; iter < 4; iter++)
                {
                    finalHit = SampleGroundAt(terrain, world, fx, fz, referenceMaxY);
                    Vector3 ankOff = finalHit.Normal * ankleH;
                    float dy = (finalHit.SurfaceY + ankOff.Y) - hipWorld.Y;
                    if (MathF.Abs(dy) >= maxReach * 0.995f)
                    {
                        break;
                    }
                    float maxHoriz = MathF.Sqrt(MathF.Max(0.0004f, maxReach * maxReach - dy * dy));
                    float dx = (fx + ankOff.X) - hipWorld.X;
                    float dz = (fz + ankOff.Z) - hipWorld.Z;
                    float hDist = MathF.Sqrt(dx * dx + dz * dz);
                    if (hDist <= maxHoriz || hDist < 1e-4f)
                    {
                        break;
                    }
                    float k = (maxHoriz * 0.995f) / hDist;
                    fx = hipWorld.X + dx * k - ankOff.X;
                    fz = hipWorld.Z + dz * k - ankOff.Z;
                }

                finalHit = SampleGroundAt(terrain, world, fx, fz, referenceMaxY);
                Vector3 candAnkle = new Vector3(fx, finalHit.SurfaceY, fz) + finalHit.Normal * ankleH;
                if ((candAnkle - hipWorld).Length() <= maxReach)
                {
                    sole = new Vector3(fx, finalHit.SurfaceY, fz);
                    normal = finalHit.Normal;
                    return true;
                }
            }

            // Search from (fx, fz) toward hipWorld first to stay on ground with minimum displacement
            float prevT = 0f;
            for (int s = 1; s <= 6; s++)
            {
                float t = s / 6f;
                float sx = fx + (hipWorld.X - fx) * t;
                float sz = fz + (hipWorld.Z - fz) * t;
                var sh = SampleGroundAt(terrain, world, sx, sz, referenceMaxY);
                Vector3 sAnkle = new Vector3(sx, sh.SurfaceY, sz) + sh.Normal * ankleH;
                if ((sAnkle - hipWorld).Length() <= maxReach)
                {
                    float lo = prevT;
                    float hi = t;
                    Vector3 bestSole = new(sx, sh.SurfaceY, sz);
                    Vector3 bestNorm = sh.Normal;
                    for (int b = 0; b < 3; b++)
                    {
                        float mid = 0.5f * (lo + hi);
                        float mx = fx + (hipWorld.X - fx) * mid;
                        float mz = fz + (hipWorld.Z - fz) * mid;
                        var mh = SampleGroundAt(terrain, world, mx, mz, referenceMaxY);
                        Vector3 mAnkle = new Vector3(mx, mh.SurfaceY, mz) + mh.Normal * ankleH;
                        if ((mAnkle - hipWorld).Length() <= maxReach)
                        {
                            hi = mid;
                            bestSole = new Vector3(mx, mh.SurfaceY, mz);
                            bestNorm = mh.Normal;
                        }
                        else
                        {
                            lo = mid;
                        }
                    }
                    sole = bestSole;
                    normal = bestNorm;
                    return true;
                }
                prevT = t;
            }

            // Ground along (fx, fz) -> hipWorld is vertically out of reach (steep sidehill / cliff / airborne):
            // pull progressively from (fx, fz) toward chassisCenterWorld where uphill ground may be reachable,
            // tracking the minimum-reach-error point so Phase 3 transitions continuously if still unreachable.
            Vector2 fromSoleToCenter = new(chassisCenterWorld.X - fx, chassisCenterWorld.Z - fz);
            float spanLen = fromSoleToCenter.Length();
            Vector3 bestFallbackAnkle = ankle0;
            float bestFallbackDist = (ankle0 - hipWorld).Length();
            if (spanLen > 1e-3f)
            {
                for (int s = 1; s <= 10; s++)
                {
                    float t = s * 0.125f;
                    float sx = fx + fromSoleToCenter.X * t;
                    float sz = fz + fromSoleToCenter.Y * t;
                    var sh = SampleGroundAt(terrain, world, sx, sz, referenceMaxY);
                    Vector3 sAnkle = new Vector3(sx, sh.SurfaceY, sz) + sh.Normal * ankleH;
                    float sDist = (sAnkle - hipWorld).Length();
                    if (sDist <= maxReach)
                    {
                        sole = new Vector3(sx, sh.SurfaceY, sz);
                        normal = sh.Normal;
                        return true;
                    }
                    if (sDist < bestFallbackDist)
                    {
                        bestFallbackDist = sDist;
                        bestFallbackAnkle = sAnkle;
                    }
                }
            }

            // Still unreachable (cliff overhang, freefall, or steep sidehill beyond reach): clamp on 3D reach sphere.
            Vector3 delta = (bestFallbackDist < (ankle0 - hipWorld).Length() - 0.15f ? bestFallbackAnkle : ankle0) - hipWorld;
            float dist = delta.Length();
            Vector3 clampedAnkle = dist > 1e-5f
                ? hipWorld + delta * (maxReach / dist)
                : hipWorld - new Vector3(0f, maxReach, 0f);
            var underSphere = SampleGroundAt(terrain, world, clampedAnkle.X, clampedAnkle.Z, referenceMaxY);
            Vector3 sphereSole = clampedAnkle - underSphere.Normal * ankleH;
            ProjectSoleAboveGroundWithinReach(hipWorld, chassisCenterWorld, ankleH, maxReach, terrain, world, referenceMaxY, 0f, ref sphereSole, out normal);
            sole = sphereSole;
            return true;
        }

        private static void ProjectSoleAboveGroundWithinReach(
            Vector3 hipWorld,
            Vector3 chassisCenterWorld,
            float ankleH,
            float maxReach,
            TerrainField terrain,
            Box3DSoaWorld? world,
            float referenceMaxY,
            float clearance,
            ref Vector3 sole,
            out Vector3 normal)
        {
            Vector3 origSole = sole;
            var under = SampleGroundAt(terrain, world, sole.X, sole.Z, referenceMaxY);
            float minY = under.SurfaceY + clearance;
            float candY = MathF.Max(origSole.Y, minY);
            Vector3 candAnk = new Vector3(origSole.X, candY, origSole.Z) + under.Normal * ankleH;
            if (MathF.Abs(candAnk.Y - hipWorld.Y) < maxReach * 0.98f && (candAnk - hipWorld).Length() <= maxReach)
            {
                sole.Y = candY;
                normal = under.Normal;
                return;
            }

            if (MathF.Abs((minY + under.Normal.Y * ankleH) - hipWorld.Y) < maxReach * 0.98f)
            {
                Vector3 workSole = new(origSole.X, candY, origSole.Z);
                WalkableSurfaceHit workHit = under;
                bool hitWall = false;
                for (int iter = 0; iter < 6; iter++)
                {
                    Vector3 ank = workSole + workHit.Normal * ankleH;
                    if ((ank - hipWorld).Length() <= maxReach)
                    {
                        sole = workSole;
                        normal = workHit.Normal;
                        return;
                    }

                    float dy = ank.Y - hipWorld.Y;
                    if (MathF.Abs(dy) >= maxReach * 0.98f)
                    {
                        hitWall = true;
                        break;
                    }

                    float maxHoriz = MathF.Sqrt(MathF.Max(0.0004f, maxReach * maxReach - dy * dy)) * 0.992f;
                    float dx = ank.X - hipWorld.X;
                    float dz = ank.Z - hipWorld.Z;
                    float hDist = MathF.Sqrt(dx * dx + dz * dz);
                    if (hDist <= maxHoriz || hDist < 1e-4f)
                    {
                        break;
                    }

                    float k = maxHoriz / hDist;
                    workSole.X = hipWorld.X + dx * k - workHit.Normal.X * ankleH;
                    workSole.Z = hipWorld.Z + dz * k - workHit.Normal.Z * ankleH;
                    workHit = SampleGroundAt(terrain, world, workSole.X, workSole.Z, referenceMaxY);
                    float wMinY = workHit.SurfaceY + clearance;
                    float wCandY = MathF.Max(origSole.Y, wMinY);
                    if (MathF.Abs((wCandY + workHit.Normal.Y * ankleH) - hipWorld.Y) >= maxReach * 0.98f)
                    {
                        hitWall = true;
                        break;
                    }
                    workSole.Y = wCandY;
                }

                Vector3 checkAnk = workSole + workHit.Normal * ankleH;
                if (!hitWall && workSole.Y >= workHit.SurfaceY + clearance && (checkAnk - hipWorld).Length() <= maxReach)
                {
                    sole = workSole;
                    normal = workHit.Normal;
                    return;
                }
            }

            // Cliff / building wall beside hip or horizontal overrun: pull radially inward toward hipWorld, then chassisCenterWorld.
            Vector3 bestFallbackAnk = candAnk;
            float bestFallbackDist = MathF.Abs(candAnk.Y - hipWorld.Y) < maxReach * 0.98f
                ? (candAnk - hipWorld).Length()
                : float.PositiveInfinity;
            if (TryPullSoleInward(origSole, hipWorld, hipWorld, ankleH, maxReach, terrain, world, referenceMaxY, clearance, 8, ref bestFallbackAnk, ref bestFallbackDist, out Vector3 foundSole, out Vector3 foundNorm) ||
                TryPullSoleInward(origSole, chassisCenterWorld, hipWorld, ankleH, maxReach, terrain, world, referenceMaxY, clearance, 10, ref bestFallbackAnk, ref bestFallbackDist, out foundSole, out foundNorm))
            {
                sole = foundSole;
                normal = foundNorm;
                return;
            }

            // Sheer overhang/airborne fallback: clamp on 3D reach sphere without snapping up unreachable walls.
            Vector3 sphDelta = (float.IsFinite(bestFallbackDist) ? bestFallbackAnk : candAnk) - hipWorld;
            float sphDist = sphDelta.Length();
            Vector3 sphAnk = sphDist > 1e-5f
                ? hipWorld + sphDelta * ((maxReach * 0.995f) / sphDist)
                : hipWorld - new Vector3(0f, maxReach * 0.995f, 0f);
            var postUnder = SampleGroundAt(terrain, world, sphAnk.X, sphAnk.Z, referenceMaxY);
            Vector3 sphSole = sphAnk - postUnder.Normal * ankleH;
            float postMinY = postUnder.SurfaceY + clearance;
            if (sphSole.Y < postMinY)
            {
                Vector3 raisedAnk = new Vector3(sphSole.X, postMinY, sphSole.Z) + postUnder.Normal * ankleH;
                if ((raisedAnk - hipWorld).Length() <= maxReach)
                {
                    sphSole.Y = postMinY;
                }
            }
            sole = sphSole;
            normal = postUnder.Normal;
        }

        private static bool TryPullSoleInward(
            Vector3 origSole,
            Vector3 pullTargetXz,
            Vector3 hipWorld,
            float ankleH,
            float maxReach,
            TerrainField terrain,
            Box3DSoaWorld? world,
            float referenceMaxY,
            float clearance,
            int steps,
            ref Vector3 bestFallbackAnk,
            ref float bestFallbackDist,
            out Vector3 outSole,
            out Vector3 outNorm)
        {
            float spanX = pullTargetXz.X - origSole.X;
            float spanZ = pullTargetXz.Z - origSole.Z;
            if (spanX * spanX + spanZ * spanZ < 1e-6f)
            {
                outSole = origSole;
                outNorm = Vector3.UnitY;
                return false;
            }

            float prevT = 0f;
            for (int s = 1; s <= steps; s++)
            {
                float t = s / (float)steps;
                float sx = origSole.X + spanX * t;
                float sz = origSole.Z + spanZ * t;
                if (TryEvaluateGroundPointInReach(origSole.Y, sx, sz, hipWorld, ankleH, maxReach, terrain, world, referenceMaxY, clearance, out Vector3 candSole, out Vector3 candNorm, out Vector3 candAnk, out float candDist))
                {
                    float lo = prevT;
                    float hi = t;
                    Vector3 bestSole = candSole;
                    Vector3 bestNorm = candNorm;
                    for (int b = 0; b < 3; b++)
                    {
                        float mid = 0.5f * (lo + hi);
                        float mx = origSole.X + spanX * mid;
                        float mz = origSole.Z + spanZ * mid;
                        if (TryEvaluateGroundPointInReach(origSole.Y, mx, mz, hipWorld, ankleH, maxReach, terrain, world, referenceMaxY, clearance, out Vector3 mSole, out Vector3 mNorm, out _, out _))
                        {
                            hi = mid;
                            bestSole = mSole;
                            bestNorm = mNorm;
                        }
                        else
                        {
                            lo = mid;
                        }
                    }
                    outSole = bestSole;
                    outNorm = bestNorm;
                    return true;
                }
                if (candDist < bestFallbackDist)
                {
                    bestFallbackDist = candDist;
                    bestFallbackAnk = candAnk;
                }
                prevT = t;
            }

            outSole = origSole;
            outNorm = Vector3.UnitY;
            return false;
        }

        private static bool TryEvaluateGroundPointInReach(
            float origSoleY,
            float sx,
            float sz,
            Vector3 hipWorld,
            float ankleH,
            float maxReach,
            TerrainField terrain,
            Box3DSoaWorld? world,
            float referenceMaxY,
            float clearance,
            out Vector3 outSole,
            out Vector3 outNorm,
            out Vector3 outAnk,
            out float outDist)
        {
            var sh = SampleGroundAt(terrain, world, sx, sz, referenceMaxY);
            float sMinY = sh.SurfaceY + clearance;
            float sY = MathF.Max(origSoleY, sMinY);
            Vector3 sAnk = new Vector3(sx, sY, sz) + sh.Normal * ankleH;
            float dist = (sAnk - hipWorld).Length();
            outSole = new Vector3(sx, sY, sz);
            outNorm = sh.Normal;
            outAnk = sAnk;
            outDist = dist;

            if (MathF.Abs(sAnk.Y - hipWorld.Y) >= maxReach * 0.98f)
            {
                if (sMinY < sY && MathF.Abs((sMinY + sh.Normal.Y * ankleH) - hipWorld.Y) < maxReach * 0.98f)
                {
                    float hSq = (sAnk.X - hipWorld.X) * (sAnk.X - hipWorld.X) + (sAnk.Z - hipWorld.Z) * (sAnk.Z - hipWorld.Z);
                    if (hSq < maxReach * maxReach)
                    {
                        float remY = MathF.Sqrt(maxReach * maxReach - hSq) * 0.995f;
                        sY = MathF.Max(sMinY, MathF.Min(sY, hipWorld.Y + remY - sh.Normal.Y * ankleH));
                        sAnk = new Vector3(sx, sY, sz) + sh.Normal * ankleH;
                        dist = (sAnk - hipWorld).Length();
                        outSole = new Vector3(sx, sY, sz);
                        outAnk = sAnk;
                        outDist = dist;
                    }
                }
                else
                {
                    return false;
                }
            }

            if (dist > maxReach && sY > sMinY)
            {
                float hSq = (sAnk.X - hipWorld.X) * (sAnk.X - hipWorld.X) + (sAnk.Z - hipWorld.Z) * (sAnk.Z - hipWorld.Z);
                if (hSq < maxReach * maxReach)
                {
                    float remY = MathF.Sqrt(maxReach * maxReach - hSq) * 0.995f;
                    sY = MathF.Max(sMinY, MathF.Min(sY, hipWorld.Y + remY - sh.Normal.Y * ankleH));
                    sAnk = new Vector3(sx, sY, sz) + sh.Normal * ankleH;
                    dist = (sAnk - hipWorld).Length();
                    outSole = new Vector3(sx, sY, sz);
                    outAnk = sAnk;
                    outDist = dist;
                }
            }

            if (dist <= maxReach)
            {
                return true;
            }

            float dy = sAnk.Y - hipWorld.Y;
            if (MathF.Abs(dy) < maxReach * 0.98f)
            {
                float maxHoriz = MathF.Sqrt(MathF.Max(0.0004f, maxReach * maxReach - dy * dy)) * 0.992f;
                float dx = sAnk.X - hipWorld.X;
                float dz = sAnk.Z - hipWorld.Z;
                float hDist = MathF.Sqrt(dx * dx + dz * dz);
                if (hDist > maxHoriz && hDist > 1e-4f)
                {
                    float hk = maxHoriz / hDist;
                    float hx = hipWorld.X + dx * hk - sh.Normal.X * ankleH;
                    float hz = hipWorld.Z + dz * hk - sh.Normal.Z * ankleH;
                    var hh = SampleGroundAt(terrain, world, hx, hz, referenceMaxY);
                    float hMinY = hh.SurfaceY + clearance;
                    float hy = MathF.Max(origSoleY, hMinY);
                    if (MathF.Abs((hMinY + hh.Normal.Y * ankleH) - hipWorld.Y) < maxReach * 0.98f)
                    {
                        Vector3 hAnk = new Vector3(hx, hy, hz) + hh.Normal * ankleH;
                        float hCandDist = (hAnk - hipWorld).Length();
                        if (hCandDist <= maxReach)
                        {
                            outSole = new Vector3(hx, hy, hz);
                            outNorm = hh.Normal;
                            outAnk = hAnk;
                            outDist = hCandDist;
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        public static WalkerLegAngles SolveLegTargetAngles(
            WalkerGeometrySpec geom,
            float scale,
            int legIdx,
            Vector3 hipWorld,
            Quaternion qBody,
            Vector3 ankleWorld,
            Vector3 footNormalWorld,
            float swingToePitch,
            float prevCoxaYaw = 0f,
            bool hasPrevCoxaYaw = false)
        {
            var leg = geom.Legs[legIdx];
            Quaternion qInv = Quaternion.Conjugate(qBody);
            Vector3 deltaLocal = Vector3.Transform(ankleWorld - hipWorld, qInv);
            Vector3 footNormalLocal = Vector3.Transform(footNormalWorld, qInv);

            Vector3 r0 = leg.LegRight0;
            Vector3 u0 = Vector3.UnitY;
            Vector3 f0 = leg.LegFwd0;

            float dx = Vector3.Dot(deltaLocal, r0);
            float dy = Vector3.Dot(deltaLocal, u0);
            float dz = Vector3.Dot(deltaLocal, f0);

            if (geom.IsArachnidUp)
            {
                float planarLenSq = dx * dx + dz * dz;
                float coxaYaw = planarLenSq > 1e-6f
                    ? MathF.Atan2(dx, dz)
                    : (hasPrevCoxaYaw ? prevCoxaYaw : 0f);
                if (hasPrevCoxaYaw)
                {
                    while (coxaYaw - prevCoxaYaw > MathF.PI) coxaYaw -= MathF.Tau;
                    while (coxaYaw - prevCoxaYaw < -MathF.PI) coxaYaw += MathF.Tau;
                }
                float planarOut = MathF.Max(0.02f * scale, dx * MathF.Sin(coxaYaw) + dz * MathF.Cos(coxaYaw));
                float planarUp = dy;
                float d = Math.Clamp(
                    MathF.Sqrt(planarOut * planarOut + planarUp * planarUp),
                    leg.MinLegReach * scale,
                    leg.MaxLegReach * scale);
                float l1 = leg.L1 * scale;
                float l2 = leg.L2 * scale;
                float baseElev = MathF.Atan2(planarUp, MathF.Max(0.02f * scale, planarOut));
                float cosAlpha = Math.Clamp((l1 * l1 + d * d - l2 * l2) / (2f * l1 * d), -1f, 1f);
                float alpha = MathF.Acos(cosAlpha);
                float cosKnee = Math.Clamp((l1 * l1 + l2 * l2 - d * d) / (2f * l1 * l2), -1f, 1f);

                Vector3 legOut = f0 * MathF.Cos(coxaYaw) + r0 * MathF.Sin(coxaYaw);
                float anklePitch = MathF.Atan2(Vector3.Dot(footNormalLocal, legOut), MathF.Max(0.2f, Vector3.Dot(footNormalLocal, u0))) + swingToePitch;

                return new WalkerLegAngles
                {
                    HipPitch = baseElev + alpha,
                    HipRoll = coxaYaw,
                    KneeFlex = MathF.PI - MathF.Acos(cosKnee),
                    HockFlex = 0f,
                    AnklePitch = anklePitch
                };
            }

            float hipRoll = MathF.Atan2(dx, MathF.Max(0.25f * scale, -dy));
            float planarDown = MathF.Sqrt(dx * dx + dy * dy);
            float planarFwd = dz;

            if (geom.IsDigitigrade)
            {
                float l1 = leg.L1 * scale;
                float l2 = leg.L2 * scale;
                float l3 = leg.L3 * scale;
                float d = Math.Clamp(
                    MathF.Sqrt(planarDown * planarDown + planarFwd * planarFwd),
                    leg.MinLegReach * scale,
                    leg.MaxLegReach * scale);
                float basePitch = MathF.Atan2(planarFwd, MathF.Max(0.05f * scale, planarDown));

                float crouchFrac = Math.Clamp(1f - d / (l1 + l2 + l3), 0f, 1f);
                float phiC = 0.08f + 0.42f * crouchFrac;
                float maxHockDist = l1 + l2 - 0.04f * scale;
                float minCos = (d * d + l3 * l3 - maxHockDist * maxHockDist) / (2f * d * l3);
                if (minCos > MathF.Cos(phiC))
                {
                    phiC = minCos >= 1f ? 0f : MathF.Acos(Math.Clamp(minCos, -1f, 1f));
                }

                float cannonAngle = basePitch + phiC;
                float hockDown = d * MathF.Cos(basePitch) - l3 * MathF.Cos(cannonAngle);
                float hockFwd = d * MathF.Sin(basePitch) - l3 * MathF.Sin(cannonAngle);
                float dHock = Math.Clamp(
                    MathF.Sqrt(hockDown * hockDown + hockFwd * hockFwd),
                    MathF.Abs(l1 - l2) + 0.05f * scale,
                    l1 + l2 - 0.02f * scale);
                float hockBasePitch = MathF.Atan2(hockFwd, MathF.Max(0.02f * scale, hockDown));
                float cosAlpha = Math.Clamp((l1 * l1 + dHock * dHock - l2 * l2) / (2f * l1 * dHock), -1f, 1f);
                float alpha = MathF.Acos(cosAlpha);
                float cosKnee = Math.Clamp((l1 * l1 + l2 * l2 - dHock * dHock) / (2f * l1 * l2), -1f, 1f);

                float hipPitch = hockBasePitch + alpha;
                float kneeFlex = MathF.PI - MathF.Acos(cosKnee);
                float shinAngle = hipPitch - kneeFlex;
                float hockFlex = cannonAngle - shinAngle;
                float anklePitch = MathF.Atan2(Vector3.Dot(footNormalLocal, f0), MathF.Max(0.2f, Vector3.Dot(footNormalLocal, u0))) + swingToePitch;

                return new WalkerLegAngles
                {
                    HipPitch = hipPitch,
                    HipRoll = hipRoll,
                    KneeFlex = kneeFlex,
                    HockFlex = hockFlex,
                    AnklePitch = anklePitch
                };
            }
            else
            {
                float l1 = leg.L1 * scale;
                float l2 = leg.L2 * scale;
                float d = Math.Clamp(
                    MathF.Sqrt(planarDown * planarDown + planarFwd * planarFwd),
                    leg.MinLegReach * scale,
                    leg.MaxLegReach * scale);
                float basePitch = MathF.Atan2(planarFwd, MathF.Max(0.05f * scale, planarDown));
                float cosAlpha = Math.Clamp((l1 * l1 + d * d - l2 * l2) / (2f * l1 * d), -1f, 1f);
                float alpha = MathF.Acos(cosAlpha);
                float cosKnee = Math.Clamp((l1 * l1 + l2 * l2 - d * d) / (2f * l1 * l2), -1f, 1f);
                float kneeFlex = (MathF.PI - MathF.Acos(cosKnee)) * leg.KneeBendSign;
                float hipPitch = basePitch + leg.KneeBendSign * alpha;
                float anklePitch = MathF.Atan2(Vector3.Dot(footNormalLocal, f0), MathF.Max(0.2f, Vector3.Dot(footNormalLocal, u0))) + swingToePitch;

                return new WalkerLegAngles
                {
                    HipPitch = hipPitch,
                    HipRoll = hipRoll,
                    KneeFlex = kneeFlex,
                    HockFlex = 0f,
                    AnklePitch = anklePitch
                };
            }
        }
    }
}
