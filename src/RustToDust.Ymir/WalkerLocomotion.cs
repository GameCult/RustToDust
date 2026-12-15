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
        public bool IsScrambling;
        public bool IsScrambleClimbing;
        public float ScrambleTargetTopY;
        public Vector3 ScrambleDir;
        public float ScrambleClimbTimer;
        public float LastScrambleEndedAt;

        // Per-limb Starke LMP phase-coupled state & discrete pivot commitment
        public LegArray4<float> Phase;
        public LegArray4<float> PhaseAmplitude;
        public LegArray4<Vector2> PhaseVec;
        public LegArray4<float> SwingElapsed;
        public LegArray4<float> SwingDuration;
        public LegArray4<bool> IsSwinging;
        public LegArray4<bool> LiftedInPreStep;
        public LegArray4<float> LastFootForceY;
        public int PivotLegIdx;
        public bool HasPendingPivot;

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
        public const float MaxCliffGuardNormalY = 0.707107f; // cos(45 deg)
        public const float MaxStepUpM = 0.65f;
        public const float MaxStepDownM = 0.75f;
        public const float SkinLiftM = 0.045f;

        public WalkerGeometrySpec Geom { get; private set; }
        public float GeomScale { get; private set; }
        public bool Initialized { get; private set; }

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
        public bool IsScrambling;
        public bool IsScrambleClimbing;
        public float ScrambleTargetTopY;
        public Vector3 ScrambleDir;
        public float ScrambleClimbTimer;
        public float LastScrambleEndedAt;

        // Per-limb Starke LMP phase-coupled state & discrete pivot commitment
        public LegArray4<float> Phase;
        public LegArray4<float> PhaseAmplitude;
        public LegArray4<Vector2> PhaseVec;
        public LegArray4<float> SwingElapsed;
        public LegArray4<float> SwingDuration;
        public LegArray4<bool> IsSwinging;
        public LegArray4<bool> LiftedInPreStep;
        public LegArray4<float> LastFootForceY;
        public int PivotLegIdx;
        public bool HasPendingPivot;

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
            PivotLegIdx = -1;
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

        internal static float ComputeRefLoadN(float mass, int legCount) =>
            MathF.Max(1f, mass * ArenaGravity / (legCount == 2 ? 2f : 2.6f));

        public void InitializePose(
            Vector3 comPos,
            Quaternion qBody,
            float mass,
            TerrainField terrain,
            Box3DSoaWorld? world = null,
            int selfLane = -1)
        {
            int n = Geom.LegCount;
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
            PendingExternalImpulse = false;
            PreStepHadUpwardImpulse = false;
            PrevHorizVel = Vector3.Zero;
            IsScrambling = false;
            IsScrambleClimbing = false;
            ScrambleTargetTopY = 0f;
            ScrambleDir = Vector3.Zero;
            ScrambleClimbTimer = 0f;
            LastScrambleEndedAt = -10f;
            PivotLegIdx = -1;
            HasPendingPivot = false;

            Quaternion qYaw = WalkerLocomotion.ExtractYawQuaternion(qBody);
            float rideH = Geom.ModelRideHeight * GeomScale;
            var centerHit = WalkerLocomotion.SampleGroundAt(terrain, world, comPos.X, comPos.Z, comPos.Y + 0.5f, 0.25f);
            float expectedSlopedRideH = rideH + MathF.Min(2.60f, 0.55f * rideH) * Math.Clamp(1f / MathF.Max(0.65f, centerHit.Normal.Y) - 1f, 0f, 0.35f);
            float bottomClearance = (comPos.Y - expectedSlopedRideH) - centerHit.SurfaceY;
            Grounded = centerHit.Hit && centerHit.Normal.Y >= MaxCliffGuardNormalY && bottomClearance <= 0.48f;
            WasGrounded = Grounded;
            IsAirborne = !Grounded;
            WasAirborne = IsAirborne;
            GroundNormal = centerHit.Hit ? centerHit.Normal : Vector3.UnitY;

            float refLoadN = ComputeRefLoadN(mass, n);
            float initForceY = Grounded ? (mass * ArenaGravity / MathF.Max(1, n)) : 0f;

            for (int i = 0; i < n; i++)
            {
                float initPhi = n == 2
                    ? (i == 0 ? 0.0f : 0.5f)
                    : (i == 0 || i == 3 ? 0.0f : 0.5f);
                Phase[i] = initPhi;
                PhaseAmplitude[i] = 0f;
                PhaseVec[i] = Vector2.Zero;
                SwingElapsed[i] = 0f;
                SwingDuration[i] = 0.22f;
                IsSwinging[i] = false;
                LastFootForceY[i] = initForceY;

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
                LoadG[i] = Grounded ? Math.Clamp(initForceY / refLoadN, 0f, 5.1f) : 0f;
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
            IsScrambling = IsScrambling,
            IsScrambleClimbing = IsScrambleClimbing,
            ScrambleTargetTopY = ScrambleTargetTopY,
            ScrambleDir = ScrambleDir,
            ScrambleClimbTimer = ScrambleClimbTimer,
            LastScrambleEndedAt = LastScrambleEndedAt,
            Phase = Phase,
            PhaseAmplitude = PhaseAmplitude,
            PhaseVec = PhaseVec,
            SwingElapsed = SwingElapsed,
            SwingDuration = SwingDuration,
            IsSwinging = IsSwinging,
            LastFootForceY = LastFootForceY,
            PivotLegIdx = PivotLegIdx,
            HasPendingPivot = HasPendingPivot,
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
            IsScrambling = cp.IsScrambling;
            IsScrambleClimbing = cp.IsScrambleClimbing;
            ScrambleTargetTopY = cp.ScrambleTargetTopY;
            ScrambleDir = cp.ScrambleDir;
            ScrambleClimbTimer = cp.ScrambleClimbTimer;
            LastScrambleEndedAt = cp.LastScrambleEndedAt;
            Phase = cp.Phase;
            PhaseAmplitude = cp.PhaseAmplitude;
            PhaseVec = cp.PhaseVec;
            SwingElapsed = cp.SwingElapsed;
            SwingDuration = cp.SwingDuration;
            IsSwinging = cp.IsSwinging;
            LastFootForceY = cp.LastFootForceY;
            PivotLegIdx = cp.PivotLegIdx;
            HasPendingPivot = cp.HasPendingPivot;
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
                    IsSwinging[i] = false;
                    FootSole[i] += delta;
                    LastFootForceY[i] = 0f;
                    LoadG[i] = 0f;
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

        internal static float ComputeAnalyticalCapsuleIy(float mass, float radius, float halfLength)
        {
            float vCyl = MathF.PI * radius * radius * (2f * halfLength);
            float vSph = (4f / 3f) * MathF.PI * radius * radius * radius;
            float vTot = MathF.Max(1e-4f, vCyl + vSph);
            float mCyl = mass * (vCyl / vTot);
            float mSph = mass * (vSph / vTot);
            return (0.5f * mCyl + 0.4f * mSph) * radius * radius;
        }

        internal static float ComputeMechYawInertia(ChassisSpec spec, float mass)
        {
            float w = MathF.Max(0.5f, spec.HalfWidth);
            float l = MathF.Max(0.5f, spec.HalfLength);
            return (1f / 3f) * mass * (w * w + l * l);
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

        private static float WrapPhase01(float phi)
        {
            phi -= MathF.Floor(phi);
            return phi >= 1f ? 0f : (phi < 0f ? 0f : phi);
        }

        private static float ShortestPhaseDiff(float a, float b)
        {
            float d = a - b;
            d -= MathF.Floor(d + 0.5f);
            return d;
        }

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
            bool isStaticObstacle = !IsHeightfieldStableId(hit.StableId);
            if (isStaticObstacle && hit.Point.Y >= terrY - 0.05f)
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

        private static bool ProbeStaticFloorNear(
            Box3DSoaWorld world,
            TerrainField terrain,
            int lane,
            Vector3 pos,
            float radius,
            float halfLength,
            float maxClearance,
            float minNormalY,
            out float floorY,
            out Vector3 floorNormal,
            bool includeHeightfield = false)
        {
            floorY = pos.Y - (radius + halfLength);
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
            if (!hit.Hit ||
                (!includeHeightfield && (IsDesertFloorSlab(terrain, hit.StableId) || IsHeightfieldStableId(hit.StableId))) ||
                Box3DPhysicsTileSync.IsTreeTileStableId(hit.StableId))
            {
                return false;
            }
            if (hit.Normal.Y >= minNormalY)
            {
                Vector3 n = new(hit.Normal.X, hit.Normal.Y, hit.Normal.Z);
                floorNormal = n.LengthSquared() > 1e-5f ? Vector3.Normalize(n) : Vector3.UnitY;
                floorY = hit.Point.Y;
                return true;
            }
            return false;
        }

        private static bool ProbeForwardWallForScramble(
            Box3DSoaWorld world,
            TerrainField terrain,
            int lane,
            Vector3 pos,
            float radius,
            float rideH,
            Vector3 dir,
            float maxLedgeReach,
            out float ledgeTopY)
        {
            ledgeTopY = pos.Y - rideH;
            float footY = pos.Y - rideH;
            float probeDist = radius + 1.35f;
            ReadOnlySpan<float> probeHeights = stackalloc float[3] { footY + 0.35f, footY + 0.85f, footY + 1.45f };
            for (int h = 0; h < probeHeights.Length; h++)
            {
                var hit = world.CastCapsuleClosest(
                    (pos.X, probeHeights[h], pos.Z),
                    0.15f,
                    0f,
                    (dir.X * probeDist, 0f, dir.Z * probeDist),
                    ignoreLane: lane,
                    Box3DSoaQueryMask.Static);
                if (!hit.Hit ||
                    IsDesertFloorSlab(terrain, hit.StableId) ||
                    Box3DPhysicsTileSync.IsTreeTileStableId(hit.StableId) ||
                    hit.Normal.Y >= WalkerState.MaxWalkableNormalY)
                {
                    continue;
                }

                float checkX = hit.Point.X + dir.X * 0.55f;
                float checkZ = hit.Point.Z + dir.Z * 0.55f;
                var topHit = world.CastRayClosest(
                    (checkX, footY + maxLedgeReach + 1.2f, checkZ),
                    (0f, -(maxLedgeReach + 2.2f), 0f));
                if (topHit.Hit &&
                    !IsDesertFloorSlab(terrain, topHit.StableId) &&
                    !Box3DPhysicsTileSync.IsTreeTileStableId(topHit.StableId) &&
                    !Box3DPhysicsTileSync.IsBuildingTileStableId(topHit.StableId) &&
                    topHit.Normal.Y >= WalkerState.MaxWalkableNormalY)
                {
                    float rise = topHit.Point.Y - footY;
                    if (rise > 0.45f && rise <= maxLedgeReach + 0.25f)
                    {
                        ledgeTopY = topHit.Point.Y;
                        return true;
                    }
                }
            }
            // Also detect thin street-deck/retaining ledges (static or heightfield) via downward raycasts ahead
            ReadOnlySpan<float> deckDists = stackalloc float[4] { radius + 0.25f, radius + 0.85f, radius + 1.45f, radius + 2.05f };
            for (int d = 0; d < deckDists.Length; d++)
            {
                float cx = pos.X + dir.X * deckDists[d];
                float cz = pos.Z + dir.Z * deckDists[d];
                var rayHit = world.CastRayClosest(
                    (cx, footY + maxLedgeReach + 1.2f, cz),
                    (0f, -(maxLedgeReach + 2.2f), 0f));
                if (rayHit.Hit &&
                    !IsDesertFloorSlab(terrain, rayHit.StableId) &&
                    !Box3DPhysicsTileSync.IsTreeTileStableId(rayHit.StableId) &&
                    !Box3DPhysicsTileSync.IsBuildingTileStableId(rayHit.StableId) &&
                    rayHit.Normal.Y >= WalkerState.MaxWalkableNormalY)
                {
                    float deckRise = rayHit.Point.Y - footY;
                    if (deckRise > 0.55f &&
                        deckRise <= maxLedgeReach + 0.25f &&
                        deckRise / MathF.Max(0.5f, deckDists[d]) > 0.30f)
                    {
                        ledgeTopY = rayHit.Point.Y;
                        return true;
                    }
                }
            }
            return false;
        }

        private static int ComputeMinSupport(int legCount) => legCount >= 4 ? 2 : 1;

        private static int CountOtherPlantedSupport(WalkerState ws, int excludeIdx)
        {
            int count = 0;
            int n = ws.Geom.LegCount;
            for (int j = 0; j < n; j++)
            {
                if (j != excludeIdx && ws.Planted[j] && !ws.IsSwinging[j])
                {
                    count++;
                }
            }
            return count;
        }

        /// <summary>
        /// Hard Support Invariant gate: structurally forbids stance -> swing unless remaining planted legs hold support.
        /// Biped: opposite leg must be planted, not swinging, and within reach.
        /// Quadruped: at least 2 other planted legs (or >=3 on steep slopes) covering Capture Point corridor.
        /// </summary>
        internal static bool CanBeginSwing(
            WalkerState ws,
            int legIdx,
            Vector3 comPos,
            Quaternion qYaw,
            Vector2 comXZ,
            Vector2 velXZ,
            float rideH,
            bool grounded)
        {
            if (!grounded || ws.IsScrambleClimbing)
            {
                return false;
            }
            int n = ws.Geom.LegCount;
            if (legIdx < 0 || legIdx >= n)
            {
                return false;
            }
            if (!ws.Planted[legIdx] || ws.IsSwinging[legIdx])
            {
                return false;
            }
            // Discrete pivot commitment: never lift the committed pivot anchor leg
            if (ws.HasPendingPivot && ws.PivotLegIdx == legIdx)
            {
                return false;
            }

            if (n == 2)
            {
                int other = legIdx ^ 1;
                if (!ws.Planted[other] || ws.IsSwinging[other])
                {
                    return false;
                }
                // Opposite leg must be within reach so it can genuinely bear weight
                Vector3 otherHip = comPos + Vector3.Transform(ws.PelvisOffset, qYaw) + Vector3.Transform(ws.Geom.Legs[other].HipInCom * ws.GeomScale, qYaw);
                Vector3 otherAnk = ws.FootSole[other] + ws.FootNormal[other] * (ws.Geom.Legs[other].AnkleH * ws.GeomScale);
                float maxR = ws.Geom.Legs[other].MaxLegReach * ws.GeomScale * 1.03f;
                return (otherAnk - otherHip).LengthSquared() <= maxR * maxR;
            }

            // Quadruped (n == 4): require >= 2 other planted legs; on steep slopes require >= 3 planted (so >= 2 remain, or 3 total)
            int otherPlanted = 0;
            bool steepSlope = ws.GroundNormal.Y < 0.94f; // > ~20 deg
            Span<int> plantedIdx = stackalloc int[4];
            for (int j = 0; j < 4; j++)
            {
                if (j == legIdx) continue;
                if (ws.Planted[j] && !ws.IsSwinging[j])
                {
                    plantedIdx[otherPlanted++] = j;
                }
            }
            int minRequiredOther = steepSlope ? 3 : 2;
            if (otherPlanted < minRequiredOther)
            {
                return false;
            }
            if (otherPlanted >= 3)
            {
                return true;
            }

            // Exactly 2 other planted legs: must form a diagonal support pair (0-3 or 1-2)
            int a = plantedIdx[0];
            int b = plantedIdx[1];
            bool isDiagonal = (a == 0 && b == 3) || (a == 3 && b == 0) ||
                              (a == 1 && b == 2) || (a == 2 && b == 1);
            if (!isDiagonal)
            {
                return false;
            }

            // Capture Point x_cp must stay within reasonable corridor of diagonal support segment
            float omega0 = MathF.Sqrt(WalkerState.ArenaGravity / MathF.Max(0.5f, rideH));
            Vector2 xCp = comXZ + velXZ / (omega0 * 2.5f);
            Vector2 pa = new(ws.FootSole[a].X, ws.FootSole[a].Z);
            Vector2 pb = new(ws.FootSole[b].X, ws.FootSole[b].Z);
            Vector2 ab = pb - pa;
            float abLenSq = ab.LengthSquared();
            if (abLenSq < 1e-4f)
            {
                return false;
            }
            float tProj = Math.Clamp(Vector2.Dot(xCp - pa, ab) / abLenSq, 0f, 1f);
            Vector2 closest = pa + ab * tProj;
            float maxCorridor = MathF.Max(
                ws.Geom.MaxStepRadius * ws.GeomScale * 2.25f,
                velXZ.Length() / MathF.Max(1f, omega0) + ws.Geom.MaxStepRadius * ws.GeomScale);
            return Vector2.DistanceSquared(xCp, closest) <= maxCorridor * maxCorridor;
        }

        private static float GetTargetPhaseOffset(int legCount, int i, int j, float steepBlend)
        {
            if (legCount == 2)
            {
                return i == j ? 0f : 0.5f;
            }
            // Quadruped: flat trot [0, 0.5, 0.5, 0] -> steep crawl [0, 0.5, 0.25, 0.75]
            float flatI = (i == 0 || i == 3) ? 0f : 0.5f;
            float flatJ = (j == 0 || j == 3) ? 0f : 0.5f;
            float crawlI = i switch { 0 => 0.0f, 1 => 0.5f, 2 => 0.25f, _ => 0.75f };
            float crawlJ = j switch { 0 => 0.0f, 1 => 0.5f, 2 => 0.25f, _ => 0.75f };
            float phiI = flatI + (crawlI - flatI) * steepBlend;
            float phiJ = flatJ + (crawlJ - flatJ) * steepBlend;
            return ShortestPhaseDiff(phiI, phiJ);
        }

        private static float ComputeUsableHalfChord(WalkerState ws, int legIdx, float rideH, float crouchM)
        {
            var leg = ws.Geom.Legs[legIdx];
            float maxReach = leg.MaxLegReach * ws.GeomScale;
            float hipAboveFoot = MathF.Max(0.2f, rideH - crouchM + (leg.HipInCom.Y - leg.AnkleH) * ws.GeomScale);
            float hReachSq = maxReach * maxReach - hipAboveFoot * hipAboveFoot;
            float hReach = hReachSq > 0.04f ? MathF.Sqrt(hReachSq) : 0.2f;
            return MathF.Min(hReach * 0.96f, ws.Geom.MaxStepRadius * ws.GeomScale * 1.55f);
        }

        private static Vector3 ComputeCapturePointSwingTarget(
            WalkerState ws,
            int legIdx,
            Vector3 comPos,
            Quaternion qYaw,
            Vector3 horizVel,
            Vector3 desiredHorizVel,
            float yawRate,
            float targetYawVel,
            float rideH,
            float crouchM,
            float swingDur,
            TerrainField terrain,
            Box3DSoaWorld? world,
            out Vector3 targetNormal)
        {
            var leg = ws.Geom.Legs[legIdx];
            Vector3 restLocal = new(leg.RestFootXZ.X * ws.GeomScale, 0f, leg.RestFootXZ.Y * ws.GeomScale);

            // Predict CoM and yaw at touchdown so the foot lands forward of the touchdown hip
            float effSwingDur = swingDur;
            float predYawDelta = (0.65f * yawRate + 0.35f * targetYawVel) * (effSwingDur * 0.95f);
            Quaternion qPred = Quaternion.Normalize(qYaw * Quaternion.CreateFromAxisAngle(Vector3.UnitY, predYawDelta));
            Vector3 predCom = comPos + horizVel * effSwingDur;
            float predGroundY = terrain.SampleHeight(predCom.X, predCom.Z);
            if (float.IsFinite(predGroundY) && MathF.Abs(predGroundY - (comPos.Y - rideH)) < 2.5f)
            {
                predCom.Y = predGroundY + rideH;
            }
            Vector3 restWorld = predCom + Vector3.Transform(restLocal, qPred);

            // Kajita/Pratt Capture Point x_cp = comXZ + v / omega_0 blended with half-stance lead ahead of touchdown hip
            float omega0 = MathF.Sqrt(WalkerState.ArenaGravity / MathF.Max(0.5f, rideH));
            Vector3 effVel = horizVel * 0.80f + desiredHorizVel * 0.20f;
            effVel.Y = 0f;

            float duty = ws.Geom.LegCount == 2 ? 0.54f : 0.62f;
            float nextStanceDur = swingDur * (duty / (1f - duty));
            float halfChord = ComputeUsableHalfChord(ws, legIdx, rideH, crouchM);
            float effSpd = effVel.Length();
            float sprintLeadTime = effSpd > 3.0f ? (halfChord * 0.92f) / effSpd : 0f;
            float cpLeadTime = MathF.Min(1f / omega0, MathF.Max(0.75f * nextStanceDur, sprintLeadTime));
            Vector3 leadOffset = effVel * cpLeadTime;

            // Clamp lead within usable horizontal reach chord relative to touchdown CoM
            float maxStep = MathF.Max(0.35f * ws.GeomScale, halfChord * 1.05f);
            float leadLen = leadOffset.Length();
            if (leadLen > maxStep && leadLen > 1e-4f)
            {
                leadOffset *= maxStep / leadLen;
            }

            float tx = restWorld.X + leadOffset.X;
            float tz = restWorld.Z + leadOffset.Z;

            // Arachnid quadrupeds (e.g. Manticore) must maintain outward radial leg clearance from their own hip
            if (ws.Geom.IsArachnidUp)
            {
                Vector3 predHipXZ = predCom + Vector3.Transform(leg.HipInCom * ws.GeomScale, qPred);
                float minArachnidRad = 0.86f * ws.GeomScale;
                float rx = tx - predHipXZ.X;
                float rz = tz - predHipXZ.Z;
                float rSq = rx * rx + rz * rz;
                if (rSq < minArachnidRad * minArachnidRad)
                {
                    Vector3 fallbackOut = new(restWorld.X - predHipXZ.X, 0f, restWorld.Z - predHipXZ.Z);
                    if (fallbackOut.LengthSquared() < 1e-4f)
                    {
                        fallbackOut = new Vector3(restWorld.X - predCom.X, 0f, restWorld.Z - predCom.Z);
                    }
                    Vector3 outDir = rSq > 1e-4f
                        ? new Vector3(rx, 0f, rz) / MathF.Sqrt(rSq)
                        : Vector3.Normalize(fallbackOut);
                    tx = predHipXZ.X + outDir.X * minArachnidRad;
                    tz = predHipXZ.Z + outDir.Z * minArachnidRad;
                }
            }

            // <= 3 tight touchdown ground samples (primary + 1-2 pull-back samples only if primary is steep/unreachable/tall wall)
            float effCrouch = MathF.Max(crouchM, -ws.PelvisOffset.Y);
            Vector3 predHipChk = predCom + new Vector3(0f, -effCrouch, 0f) + Vector3.Transform(leg.HipInCom * ws.GeomScale, qPred);
            float maxRPrim = leg.MaxLegReach * ws.GeomScale * 0.94f;
            float maxRChk = leg.MaxLegReach * ws.GeomScale * 0.90f;
            float ankleHChk = leg.AnkleH * ws.GeomScale;
            var hit = SampleGroundAt(terrain, world, tx, tz, predCom.Y + 0.65f, 0.14f);
            float minWalkNy = ws.IsScrambling ? ContenderScramble.WalkerHardWallNormalY : WalkerState.MaxCliffGuardNormalY;
            float baseFootY = predCom.Y - rideH;
            Vector3 primSoleChk = new(tx, hit.SurfaceY, tz);
            bool slopedOrUneven = hit.Normal.Y < 0.96f || ws.GroundNormal.Y < 0.96f || MathF.Abs(hit.SurfaceY - baseFootY) > 0.25f;
            bool primaryBad = !hit.Hit || hit.Normal.Y < minWalkNy ||
                              (hit.FromStaticBoxOrMesh && (hit.SurfaceY - baseFootY) > WalkerState.MaxStepUpM + 0.10f) ||
                              MathF.Abs(hit.SurfaceY - baseFootY) > leg.MaxLegReach * ws.GeomScale * 0.65f ||
                              (slopedOrUneven && (primSoleChk + hit.Normal * ankleHChk - predHipChk).LengthSquared() > maxRPrim * maxRPrim);
            if (primaryBad)
            {
                // Probe 2: midpoint back toward restWorld
                float mx = 0.5f * (tx + restWorld.X);
                float mz = 0.5f * (tz + restWorld.Z);
                var midHit = SampleGroundAt(terrain, world, mx, mz, predCom.Y + 0.65f, 0.14f);
                Vector3 midSoleChk = new(mx, midHit.SurfaceY, mz);
                bool midOk = midHit.Hit && midHit.Normal.Y >= minWalkNy &&
                             (!midHit.FromStaticBoxOrMesh || (midHit.SurfaceY - baseFootY) <= WalkerState.MaxStepUpM + 0.10f) &&
                             MathF.Abs(midHit.SurfaceY - baseFootY) <= leg.MaxLegReach * ws.GeomScale * 0.65f &&
                             (midSoleChk + midHit.Normal * ankleHChk - predHipChk).LengthSquared() <= maxRPrim * maxRPrim;
                if (midOk)
                {
                    tx = mx;
                    tz = mz;
                    hit = midHit;
                }
                else
                {
                    // Probe 3: directly under restWorld (preferring terrain if blocked by tall cover box)
                    tx = restWorld.X;
                    tz = restWorld.Z;
                    hit = SampleGroundAt(terrain, world, tx, tz, predCom.Y + 0.65f, 0.14f);
                    if (hit.FromStaticBoxOrMesh && (hit.SurfaceY - baseFootY) > WalkerState.MaxStepUpM + 0.10f)
                    {
                        hit = SampleGroundAt(terrain, null, tx, tz, predCom.Y + 0.65f, 0.14f);
                    }
                    // Probe 4: if restWorld itself is over a steep drop-off/cliff beyond reach, step inward toward predCom for reachable ground
                    Vector3 restSoleChk = new(tx, hit.SurfaceY, tz);
                    if (!hit.Hit || hit.Normal.Y < minWalkNy ||
                        (restSoleChk + hit.Normal * ankleHChk - predHipChk).LengthSquared() > maxRChk * maxRChk)
                    {
                        bool foundIn = false;
                        for (int s = 1; s <= 12; s++)
                        {
                            float frac = s / 12f;
                            float ix = restWorld.X + (predCom.X - restWorld.X) * frac;
                            float iz = restWorld.Z + (predCom.Z - restWorld.Z) * frac;
                            var inHit = SampleGroundAt(terrain, world, ix, iz, predCom.Y + 0.65f, 0.14f);
                            if (inHit.FromStaticBoxOrMesh && (inHit.SurfaceY - baseFootY) > WalkerState.MaxStepUpM + 0.10f)
                            {
                                inHit = SampleGroundAt(terrain, null, ix, iz, predCom.Y + 0.65f, 0.14f);
                            }
                            Vector3 inSole = new(ix, inHit.SurfaceY, iz);
                            if (inHit.Hit && inHit.Normal.Y >= minWalkNy &&
                                (inSole + inHit.Normal * ankleHChk - predHipChk).LengthSquared() <= maxRChk * maxRChk)
                            {
                                tx = ix;
                                tz = iz;
                                hit = inHit;
                                foundIn = true;
                                break;
                            }
                        }
                        if (!foundIn)
                        {
                            for (int s = 1; s <= 12; s++)
                            {
                                float frac = s / 12f;
                                float ix = predHipChk.X + (predCom.X - predHipChk.X) * frac;
                                float iz = predHipChk.Z + (predCom.Z - predHipChk.Z) * frac;
                                var inHit = SampleGroundAt(terrain, world, ix, iz, predCom.Y + 0.65f, 0.14f);
                                if (inHit.FromStaticBoxOrMesh && (inHit.SurfaceY - baseFootY) > WalkerState.MaxStepUpM + 0.10f)
                                {
                                    inHit = SampleGroundAt(terrain, null, ix, iz, predCom.Y + 0.65f, 0.14f);
                                }
                                Vector3 inSole = new(ix, inHit.SurfaceY, iz);
                                if (inHit.Hit && inHit.Normal.Y >= minWalkNy &&
                                    (inSole + inHit.Normal * ankleHChk - predHipChk).LengthSquared() <= maxRChk * maxRChk)
                                {
                                    tx = ix;
                                    tz = iz;
                                    hit = inHit;
                                    foundIn = true;
                                    break;
                                }
                            }
                        }
                        if (!foundIn)
                        {
                            float gradSqIn = ws.GroundNormal.X * ws.GroundNormal.X + ws.GroundNormal.Z * ws.GroundNormal.Z;
                            float baseAng = gradSqIn > 1e-3f
                                ? MathF.Atan2(-ws.GroundNormal.Z, -ws.GroundNormal.X)
                                : MathF.Atan2(predCom.Z - predHipChk.Z, predCom.X - predHipChk.X);
                            for (int passNorm = 0; passNorm < 2 && !foundIn; passNorm++)
                            {
                                float passMinNy = passNorm == 0 ? minWalkNy : 0.45f;
                                for (int radIdx = 0; radIdx < 4 && !foundIn; radIdx++)
                                {
                                    float rF = radIdx == 0 ? 0.40f : (radIdx == 1 ? 0.62f : (radIdx == 2 ? 0.80f : 0.94f));
                                    float rad = maxRChk * rF;
                                    for (int dirIdx = 0; dirIdx < 8 && !foundIn; dirIdx++)
                                    {
                                        int stepDir = (dirIdx & 1) == 0 ? (dirIdx / 2) : -((dirIdx + 1) / 2);
                                        float ang = baseAng + stepDir * (MathF.Tau / 8f);
                                        float ix = predHipChk.X + MathF.Cos(ang) * rad;
                                        float iz = predHipChk.Z + MathF.Sin(ang) * rad;
                                        var inHit = SampleGroundAt(terrain, world, ix, iz, predCom.Y + 0.65f, 0.14f);
                                        if (inHit.FromStaticBoxOrMesh && (inHit.SurfaceY - baseFootY) > WalkerState.MaxStepUpM + 0.10f)
                                        {
                                            inHit = SampleGroundAt(terrain, null, ix, iz, predCom.Y + 0.65f, 0.14f);
                                        }
                                        Vector3 inSole = new(ix, inHit.SurfaceY, iz);
                                        if (inHit.Hit && inHit.Normal.Y >= passMinNy &&
                                            (inSole + inHit.Normal * ankleHChk - predHipChk).LengthSquared() <= maxRChk * maxRChk)
                                        {
                                            tx = ix;
                                            tz = iz;
                                            hit = inHit;
                                            foundIn = true;
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }

            Vector3 targetSole = new(tx, hit.SurfaceY, tz);
            targetNormal = hit.Normal;

            // Ensure target sole is strictly inside 3D reach at predicted crouched touchdown hip
            float effPredCrouch = MathF.Max(crouchM, -ws.PelvisOffset.Y);
            Vector3 predHip = predCom + new Vector3(0f, -effPredCrouch, 0f) + Vector3.Transform(leg.HipInCom * ws.GeomScale, qPred);
            float reachTdFrac = (hit.Normal.Y < 0.96f || ws.GroundNormal.Y < 0.96f) ? 0.92f : 0.955f;
            float maxR = leg.MaxLegReach * ws.GeomScale * reachTdFrac;
            Vector3 ank = targetSole + targetNormal * (leg.AnkleH * ws.GeomScale);
            if ((ank - predHip).LengthSquared() > maxR * maxR)
            {
                if (ClampSoleToReach(predHip, leg.AnkleH * ws.GeomScale, maxR, predCom, terrain, world, predCom.Y + 0.65f, ref targetSole, out Vector3 clampedN))
                {
                    targetNormal = clampedN;
                }
            }

            return targetSole;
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
            float yawRate = view.AngularVelocityY[lane];

            if (!ws.Initialized)
            {
                ws.InitializePose(pos, qYaw, mass, terrain, world, lane);
            }

            ws.SimTime += dt;
            ws.WasGrounded = ws.Grounded;
            ws.WasAirborne = ws.IsAirborne;

            int n = ws.Geom.LegCount;
            var spec = grid.Spec;
            GetWalkerCapsuleParams(spec, out float radius, out float halfLength);
            float rideH = GetRideHeight(spec);
            Box3DSoaWorld? queryWorld = allowStaticWorldSweep ? world : null;
            for (int i = 0; i < n; i++) ws.LiftedInPreStep[i] = false;

            // 1. Ground probe at chassis center (needed first to distinguish uphill slope-following vy from real external blast impulses)
            var centerHit = SampleGroundAt(terrain, queryWorld, pos.X, pos.Z, pos.Y + 0.5f, 0.22f);
            float groundY = centerHit.SurfaceY;
            Vector3 groundN = centerHit.Normal;
            if (allowStaticWorldSweep && ProbeStaticFloorNear(world, terrain, lane, pos, radius, halfLength, 0.55f, WalkerState.MaxCliffGuardNormalY, out float staticY, out Vector3 staticN))
            {
                if (staticY > groundY - 0.05f && staticY <= pos.Y - rideH + 0.50f)
                {
                    groundY = staticY;
                    groundN = staticN;
                }
            }
            ws.GroundNormal = groundN;

            // 2. External blast impulse detection (ignore normal uphill slope-following vertical velocity)
            float slopeExpectedVy = MathF.Max(0f, -(vel.X * groundN.X + vel.Z * groundN.Z) / MathF.Max(0.45f, groundN.Y));
            bool hoistRangeVy = (scrambleCommanded || ws.IsScrambling || ws.IsScrambleClimbing) &&
                                vel.Y <= ContenderScramble.WalkerHoistPostStepCapVy + 0.25f;
            bool externalImpulse = ws.PendingExternalImpulse ||
                                   (!hoistRangeVy && ws.PostStepGrounded &&
                                    vel.Y > ws.PostStepVelY + 1.40f &&
                                    vel.Y > slopeExpectedVy + 3.2f);
            ws.PreStepHadUpwardImpulse = externalImpulse;
            ws.PendingExternalImpulse = false;
            if (externalImpulse)
            {
                ws.BlastArcMaxVy = ws.InExternalBlastArc ? MathF.Max(ws.BlastArcMaxVy, vel.Y) : vel.Y;
                ws.InExternalBlastArc = true;
                ws.IsScrambleClimbing = false;
                ws.ScrambleClimbTimer = 0f;
                ws.Grounded = false;
                ws.IsAirborne = true;
            }

            float slopeLift = radius * Math.Clamp(1f / MathF.Max(0.65f, groundN.Y) - 1f, 0f, 0.35f);
            float bottomClearance = (pos.Y - (rideH + slopeLift)) - groundY;

            // 3. Determine scramble / wall-hoist engagement (only on genuinely steep terrain or climbable ledge, never flat ground)
            Vector3 horizVel = new(vel.X, 0f, vel.Z);
            float curHSpeed = horizVel.Length();
            Vector3 desHoriz = new(desiredHorizVel.X, 0f, desiredHorizVel.Z);
            float desHSpeed = desHoriz.Length();
            Vector3 probeDir = desHSpeed > 0.25f
                ? Vector3.Normalize(desHoriz)
                : (curHSpeed > 0.25f ? Vector3.Normalize(horizVel) : Vector3.Transform(Vector3.UnitZ, qYaw));
            probeDir.Y = 0f;
            probeDir = probeDir.LengthSquared() > 1e-4f ? Vector3.Normalize(probeDir) : Vector3.UnitZ;

            float aheadDist = radius + Math.Clamp(MathF.Max(curHSpeed, desHSpeed) * 0.22f, 0.55f, 4.50f);
            var aheadHit = SampleGroundAt(terrain, queryWorld, pos.X + probeDir.X * aheadDist, pos.Z + probeDir.Z * aheadDist, pos.Y + 0.90f, 0.16f);
            float midAheadDist = radius + Math.Clamp(MathF.Max(curHSpeed, desHSpeed) * 0.10f, 0.40f, 2.00f);
            var midAheadHit = SampleGroundAt(terrain, queryWorld, pos.X + probeDir.X * midAheadDist, pos.Z + probeDir.Z * midAheadDist, pos.Y + 0.90f, 0.16f);
            float nearAheadDist = radius + 0.35f;
            var nearAheadHit = SampleGroundAt(terrain, queryWorld, pos.X + probeDir.X * nearAheadDist, pos.Z + probeDir.Z * nearAheadDist, pos.Y + 0.85f, 0.16f);
            bool steepSlopePresent = groundN.Y < WalkerState.MaxWalkableNormalY ||
                                     (nearAheadHit.Hit && nearAheadHit.Normal.Y < WalkerState.MaxWalkableNormalY);

            float maxLedgeReach = ContenderScramble.ComputeWalkerMaxLedgeReach(spec);
            float detectedLedgeY = 0f;
            bool wallLedgeAhead = scrambleCommanded &&
                                  ProbeForwardWallForScramble(world, terrain, lane, pos, radius, rideH, probeDir, maxLedgeReach, out detectedLedgeY);

            float lowGearCap = ContenderScramble.WalkerMaxSpeedMps;
            bool lowSpeedForScramble = ws.IsScrambleClimbing ||
                                       steepSlopePresent ||
                                       wallLedgeAhead ||
                                       (ws.IsScrambling && curHSpeed <= lowGearCap + 1.25f) ||
                                       curHSpeed <= lowGearCap + 0.65f;
            bool withinGroundBrace = ws.Grounded || ws.IsScrambleClimbing || (centerHit.Hit && bottomClearance <= 0.55f);

            if (scrambleCommanded && !ws.InExternalBlastArc && withinGroundBrace && lowSpeedForScramble)
            {
                ws.IsScrambling = true;
                if (wallLedgeAhead && !ws.IsScrambleClimbing &&
                    (ws.SimTime - ws.LastScrambleEndedAt) >= ContenderScramble.WalkerHoistCooldownSec)
                {
                    ws.IsScrambleClimbing = true;
                    ws.ScrambleTargetTopY = detectedLedgeY;
                    ws.ScrambleDir = probeDir;
                    ws.ScrambleClimbTimer = 0f;
                }
            }
            else
            {
                if (ws.IsScrambleClimbing)
                {
                    ws.LastScrambleEndedAt = ws.SimTime;
                }
                ws.IsScrambling = false;
                ws.IsScrambleClimbing = false;
                ws.ScrambleClimbTimer = 0f;
            }

            if (ws.IsScrambleClimbing)
            {
                ws.ScrambleClimbTimer += dt;
                bool overTopShelf = centerHit.Hit && centerHit.SurfaceY >= ws.ScrambleTargetTopY - 0.25f;
                bool reverseCancel = desHSpeed > 0.20f && Vector3.Dot(desHoriz / desHSpeed, ws.ScrambleDir) < -0.15f;
                if (overTopShelf || reverseCancel || ws.ScrambleClimbTimer >= ContenderScramble.WalkerHoistTimeoutSec)
                {
                    ws.IsScrambleClimbing = false;
                    ws.LastScrambleEndedAt = ws.SimTime;
                }
            }

            // 4. Grounding state transition (respecting blast arcs!)
            float minGroundNy = ws.IsScrambling
                ? ContenderScramble.WalkerHardWallNormalY
                : (ws.WasGrounded ? 0.642788f : WalkerState.MaxCliffGuardNormalY);
            if (ws.InExternalBlastArc)
            {
                if (vel.Y <= 0.15f && centerHit.Hit && groundN.Y >= minGroundNy && bottomClearance <= 0.24f)
                {
                    ws.InExternalBlastArc = false;
                    ws.BlastArcMaxVy = 0f;
                    ws.Grounded = true;
                    ws.IsAirborne = false;
                    ws.ImpactVelY = MathF.Min(0f, vel.Y);
                }
                else
                {
                    ws.Grounded = false;
                    ws.IsAirborne = true;
                }
            }
            else if (ws.IsScrambleClimbing)
            {
                ws.Grounded = true;
                ws.IsAirborne = false;
            }
            else
            {
                float maxClear = ws.WasGrounded ? 0.65f : 0.24f;
                bool nowGrounded = centerHit.Hit && groundN.Y >= minGroundNy && bottomClearance <= maxClear && vel.Y <= slopeExpectedVy + 4.0f;
                if (!nowGrounded && !ws.InExternalBlastArc && queryWorld is not null &&
                    MathF.Abs(vel.Y) <= 1.2f && bottomClearance > maxClear)
                {
                    if (ProbeStaticFloorNear(world, terrain, lane, pos, radius, halfLength, 0.35f, minGroundNy, out float capFloorY, out Vector3 capFloorN, includeHeightfield: true) &&
                        capFloorY <= pos.Y - rideH + 0.50f)
                    {
                        nowGrounded = true;
                        if (capFloorY > groundY)
                        {
                            groundN = capFloorN;
                        }
                    }
                }
                if (!nowGrounded && ws.WasGrounded && !ws.InExternalBlastArc && centerHit.Hit &&
                    groundN.Y >= 0.50f && bottomClearance <= 0.45f && vel.Y <= slopeExpectedVy + 2.5f)
                {
                    Vector3 curPelvisShift = Vector3.Transform(ws.PelvisOffset, qYaw);
                    int legReachOk = 0;
                    for (int i = 0; i < n; i++)
                    {
                        var legI = ws.Geom.Legs[i];
                        Vector3 hipI = pos + curPelvisShift + Vector3.Transform(legI.HipInCom * ws.GeomScale, qYaw);
                        var legHit = SampleGroundAt(terrain, queryWorld, ws.FootSole[i].X, ws.FootSole[i].Z, pos.Y + 0.5f, 0.14f);
                        if (legHit.Hit && legHit.Normal.Y >= 0.642788f)
                        {
                            float legDist = (new Vector3(ws.FootSole[i].X, legHit.SurfaceY, ws.FootSole[i].Z) + legHit.Normal * (legI.AnkleH * ws.GeomScale) - hipI).Length();
                            if (legDist <= legI.MaxLegReach * ws.GeomScale * 1.04f)
                            {
                                legReachOk++;
                            }
                        }
                    }
                    if (legReachOk >= ComputeMinSupport(n))
                    {
                        nowGrounded = true;
                    }
                }
                if (!ws.WasGrounded && nowGrounded)
                {
                    ws.ImpactVelY = MathF.Min(0f, vel.Y);
                }
                ws.Grounded = nowGrounded;
                ws.IsAirborne = !nowGrounded;
            }

            // Airborne: zero GRF and zero torque (true ballistic flight)
            if (!ws.Grounded)
            {
                view.ForceX[lane] = 0f;
                view.ForceY[lane] = 0f;
                view.ForceZ[lane] = 0f;
                view.TorqueY[lane] = 0f;
                ws.HasPendingPivot = false;
                ws.PivotLegIdx = -1;
                for (int i = 0; i < n; i++)
                {
                    ws.Planted[i] = false;
                    ws.IsSwinging[i] = false;
                    ws.LastFootForceY[i] = 0f;
                    ws.LoadG[i] = 0f;
                    ws.PhaseAmplitude[i] = MathF.Max(0f, ws.PhaseAmplitude[i] - 4f * dt);
                    float ang = MathF.Tau * ws.Phase[i];
                    ws.PhaseVec[i] = new Vector2(MathF.Sin(ang), MathF.Cos(ang)) * ws.PhaseAmplitude[i];
                }
                ws.PrevVelY = vel.Y;
                ws.PrevHorizVel = horizVel;
                return;
            }

            // Just landed from airborne: ALWAYS keep at least minSupport (1 biped / 2 quad) closest-to-ground feet planted;
            // only remaining feet still high above a steep drop swing smoothly down!
            if (!ws.WasGrounded && ws.Grounded)
            {
                int minSupportLand = ComputeMinSupport(n);
                Span<float> landYs = stackalloc float[4];
                Span<float> landDists = stackalloc float[4];
                Span<Vector3> landNormals = stackalloc Vector3[4];
                Span<bool> willPlant = stackalloc bool[4];
                int plantedOnLand = 0;

                for (int i = 0; i < n; i++)
                {
                    var landHit = SampleGroundAt(terrain, queryWorld, ws.FootSole[i].X, ws.FootSole[i].Z, pos.Y + 0.5f, 0.14f);
                    if (landHit.FromStaticBoxOrMesh && (landHit.SurfaceY - (pos.Y - rideH)) > WalkerState.MaxStepUpM + 0.15f)
                    {
                        landHit = SampleGroundAt(terrain, null, ws.FootSole[i].X, ws.FootSole[i].Z, pos.Y + 0.5f, 0.14f);
                    }
                    float landY = landHit.FromStaticBoxOrMesh ? landHit.SurfaceY : terrain.SampleHeight(ws.FootSole[i].X, ws.FootSole[i].Z);
                    landYs[i] = landY;
                    landNormals[i] = landHit.Normal;
                    landDists[i] = MathF.Abs(ws.FootSole[i].Y - landY);
                    if (landDists[i] <= 0.75f)
                    {
                        willPlant[i] = true;
                        plantedOnLand++;
                    }
                    else
                    {
                        willPlant[i] = false;
                    }
                }

                // Enforce Hard Support Invariant on touchdown: promote closest-to-ground feet until plantedOnLand >= minSupportLand
                while (plantedOnLand < minSupportLand)
                {
                    int bestIdx = -1;
                    float bestDist = float.PositiveInfinity;
                    for (int i = 0; i < n; i++)
                    {
                        if (!willPlant[i] && landDists[i] < bestDist)
                        {
                            bestDist = landDists[i];
                            bestIdx = i;
                        }
                    }
                    if (bestIdx < 0) break;
                    willPlant[bestIdx] = true;
                    plantedOnLand++;
                }

                int genuinelyGroundedLand = 0;
                for (int i = 0; i < n; i++)
                {
                    if (willPlant[i] && landDists[i] <= 0.75f) genuinelyGroundedLand++;
                }
                for (int i = 0; i < n; i++)
                {
                    bool swingToGround = !willPlant[i];
                    if (willPlant[i])
                    {
                        Vector3 plantSole = new(ws.FootSole[i].X, landYs[i], ws.FootSole[i].Z);
                        Vector3 plantN = landNormals[i];
                        bool reachedGround = landDists[i] <= 0.75f;
                        if (!reachedGround)
                        {
                            // Airborne foot was hanging over a steep drop: plant cleanly under rest-foot XZ if within 1-tick bound & 3D reach, else clamp/swing
                            var legL = ws.Geom.Legs[i];
                            float maxLandR = legL.MaxLegReach * ws.GeomScale * 0.97f;
                            float ankleHL = legL.AnkleH * ws.GeomScale;
                            Quaternion qLandTotal = Quaternion.Normalize(qYaw * Quaternion.CreateFromYawPitchRoll(0f, ws.LeanPitch, ws.LeanRoll));
                            Vector3 hipLand = pos + Vector3.Transform(ws.PelvisOffset, qYaw) + Vector3.Transform(legL.HipInCom * ws.GeomScale, qLandTotal);
                            Vector3 restWorldL = pos + Vector3.Transform(new Vector3(legL.RestFootXZ.X * ws.GeomScale, 0f, legL.RestFootXZ.Y * ws.GeomScale), qYaw);
                            var restHit = SampleGroundAt(terrain, queryWorld, restWorldL.X, restWorldL.Z, pos.Y + 0.5f, 0.14f);
                            float restY = restHit.FromStaticBoxOrMesh ? restHit.SurfaceY : terrain.SampleHeight(restWorldL.X, restWorldL.Z);
                            Vector3 restCand = new(restWorldL.X, restY, restWorldL.Z);
                            if (Vector3.Distance(restCand, ws.FootSole[i]) <= 0.90f &&
                                (restCand + restHit.Normal * ankleHL - hipLand).LengthSquared() <= maxLandR * maxLandR)
                            {
                                plantSole = restCand;
                                plantN = restHit.Normal;
                                reachedGround = true;
                            }
                            else
                            {
                                // Search along terrain toward hipLand / chassis center for a grounded & reachable landing point within 0.90m (zero teleport, C1 touchdown)
                                float underPosY = terrain.SampleHeight(pos.X, pos.Z);
                                Vector3 underPosCand = new(pos.X, underPosY, pos.Z);
                                Vector3 bestLand = Vector3.Distance(underPosCand, ws.FootSole[i]) < Vector3.Distance(plantSole, ws.FootSole[i])
                                    ? underPosCand
                                    : plantSole;
                                bool foundBoundedLand = Vector3.Distance(bestLand, ws.FootSole[i]) <= 0.90f &&
                                                        (bestLand + plantN * ankleHL - hipLand).LengthSquared() <= maxLandR * maxLandR;
                                if (!foundBoundedLand)
                                {
                                    for (int s = 1; s <= 8; s++)
                                    {
                                        float f = s * 0.125f;
                                        float lx = ws.FootSole[i].X + (hipLand.X - ws.FootSole[i].X) * f;
                                        float lz = ws.FootSole[i].Z + (hipLand.Z - ws.FootSole[i].Z) * f;
                                        Vector3 lCand = new(lx, terrain.SampleHeight(lx, lz), lz);
                                        if (Vector3.Distance(lCand, ws.FootSole[i]) <= 0.90f &&
                                            (lCand + plantN * ankleHL - hipLand).LengthSquared() <= maxLandR * maxLandR)
                                        {
                                            bestLand = lCand;
                                            foundBoundedLand = true;
                                            break;
                                        }
                                    }
                                }
                                if (!foundBoundedLand)
                                {
                                    for (int s = 1; s <= 8; s++)
                                    {
                                        float f = s * 0.125f;
                                        float lx = ws.FootSole[i].X + (pos.X - ws.FootSole[i].X) * f;
                                        float lz = ws.FootSole[i].Z + (pos.Z - ws.FootSole[i].Z) * f;
                                        Vector3 lCand = new(lx, terrain.SampleHeight(lx, lz), lz);
                                        if (Vector3.Distance(lCand, ws.FootSole[i]) <= 0.90f &&
                                            (lCand + plantN * ankleHL - hipLand).LengthSquared() <= maxLandR * maxLandR)
                                        {
                                            bestLand = lCand;
                                            foundBoundedLand = true;
                                            break;
                                        }
                                    }
                                }
                                if (foundBoundedLand)
                                {
                                    plantSole = bestLand;
                                    reachedGround = true;
                                }
                                else if (genuinelyGroundedLand >= minSupportLand)
                                {
                                    // At least minSupportLand feet are genuinely planted on ground: swing remaining feet down cleanly
                                    swingToGround = true;
                                }
                                else
                                {
                                    Vector3 ld = bestLand - ws.FootSole[i];
                                    float ldLen = ld.Length();
                                    plantSole = ldLen > 0.85f ? ws.FootSole[i] + ld * (0.85f / ldLen) : bestLand;
                                }
                            }
                        }
                        if (!swingToGround)
                        {
                            if (landDists[i] > 0.75f && reachedGround) genuinelyGroundedLand++;
                            ws.Planted[i] = true;
                            ws.IsSwinging[i] = false;
                            ws.SwingElapsed[i] = 0f;
                            ws.FootSole[i] = plantSole;
                            ws.FootNormal[i] = plantN;
                            ws.SwingStartSole[i] = ws.FootSole[i];
                            ws.SwingTargetSole[i] = ws.FootSole[i];
                        }
                    }
                    if (swingToGround)
                    {
                        // Smoothly swing down to reachable terrain over 0.10-0.14s instead of teleporting or mid-air planting
                        float crouchLand = MathF.Max(0f, -ws.PelvisOffset.Y);
                        float swingLandDur = landDists[i] > 0.75f ? 0.10f : 0.14f;
                        BeginLegSwing(ws, i, pos, qYaw, new Vector3(vel.X, 0f, vel.Z), new Vector3(vel.X, 0f, vel.Z), yawRate, yawRate, rideH, crouchLand, swingLandDur, n == 2 ? 0.54f : 0.62f, terrain, queryWorld);
                        ws.LiftedInPreStep[i] = true;
                    }
                }
                ws.HasPendingPivot = false;
                ws.PivotLegIdx = -1;
            }

            // 5. Gather leg integrities & crouch height
            Span<float> legInteg = stackalloc float[4];
            grid.GetLegIntegrities(legInteg);
            float avgLegInteg = 0f;
            for (int i = 0; i < n; i++)
            {
                avgLegInteg += legInteg[i];
            }
            avgLegInteg = n > 0 ? avgLegInteg / n : 1f;
            float engPerf = grid.ComputeEngineSpeedFactor();

            float maxSpd = MathF.Max(4f, spec.MaxSpeed) * grid.LegIntegrity * engPerf;
            float speedFrac = Math.Clamp(curHSpeed / MathF.Max(1f, spec.MaxSpeed * 0.55f), 0f, 1f);
            float crouchM = 0.18f * rideH * speedFrac;

            // 6. Starke LMP Per-Limb Phase Coupling (Delta_ij) + Hard Support Invariant + Pivot Commitment
            float duty = n == 2 ? 0.54f : 0.62f;
            float turnLinearSpeed = MathF.Abs(yawRate) * MathF.Max(0.8f, ws.Geom.MeanHipSpan * ws.GeomScale);
            float cmdTurnLinearSpeed = MathF.Abs(targetYawVel) * MathF.Max(0.8f, ws.Geom.MeanHipSpan * ws.GeomScale);
            float effMotionSpeed = MathF.Max(curHSpeed + 0.65f * turnLinearSpeed, 0.45f * (desHSpeed + 0.65f * cmdTurnLinearSpeed));

            // Compute physical stride chord & target cycle frequency
            float meanHalfChord = ComputeUsableHalfChord(ws, 0, rideH, crouchM);
            float targetStepLen = MathF.Max(0.85f * ws.GeomScale, meanHalfChord * 1.82f);
            // Frequency scaled so stride stays bold at walk speeds (stepDur >= 0.21s at 14 m/s) and scales up only for high-speed sprint
            float rawFreq = effMotionSpeed / MathF.Max(0.8f, targetStepLen * (n == 2 ? 1.32f : 1.68f));
            float minActiveFreq = n == 2 ? 0.78f : 0.68f;
            float sprintFreqBlend = Math.Clamp((curHSpeed - 16.5f) / 9.5f, 0f, 1f);
            bool isQuad = n >= 4;
            float walkMaxFreq = n == 2 ? 1.82f : 1.58f;
            float physicalSprintFreq = spec.MaxSpeed / MathF.Max(1.0f, targetStepLen * (n == 2 ? 1.05f : 1.55f));
            float sprintMaxFreq = isQuad
                ? Math.Clamp(physicalSprintFreq, 1.45f, 1.62f)
                : Math.Clamp(physicalSprintFreq, 2.25f, 3.05f);
            float maxActiveFreq = walkMaxFreq + (sprintMaxFreq - walkMaxFreq) * sprintFreqBlend;
            float baseFreq = effMotionSpeed > 0.20f ? Math.Clamp(rawFreq, minActiveFreq, maxActiveFreq) : 0f;

            // Linear reversal pivot commitment: anchor the loaded stance leg until the swinging leg lands
            // (never lock one leg during continuous inPlaceSpin, which collapses biped turn leverage).
            bool reversing = curHSpeed > 0.8f && desHSpeed > 0.5f &&
                             Vector3.Dot(horizVel, desHoriz) < -0.25f * curHSpeed * desHSpeed;
            if (reversing && !ws.HasPendingPivot)
            {
                int bestPivot = -1;
                float bestLoad = -1f;
                for (int i = 0; i < n; i++)
                {
                    if (ws.Planted[i] && !ws.IsSwinging[i] && ws.LastFootForceY[i] >= bestLoad)
                    {
                        bestLoad = ws.LastFootForceY[i];
                        bestPivot = i;
                    }
                }
                if (bestPivot >= 0)
                {
                    ws.PivotLegIdx = bestPivot;
                    ws.HasPendingPivot = true;
                }
            }
            else if (!reversing && ws.HasPendingPivot)
            {
                // Release pivot once no leg is mid-swing
                bool anySwinging = false;
                for (int i = 0; i < n; i++)
                {
                    if (ws.IsSwinging[i]) { anySwinging = true; break; }
                }
                if (!anySwinging)
                {
                    ws.HasPendingPivot = false;
                    ws.PivotLegIdx = -1;
                }
            }

            float steepBlend = Math.Clamp((0.97f - groundN.Y) / 0.14f, 0f, 1f);
            float couplingK = 4.5f;
            Span<float> nextPhase = stackalloc float[4];
            for (int i = 0; i < n; i++)
            {
                // LMP amplitude a_i: collapses toward 0 on idle
                float targetAmp = effMotionSpeed > 0.18f
                    ? Math.Clamp(effMotionSpeed / MathF.Max(1.5f, spec.MaxSpeed * 0.25f), 0.25f, 1.0f)
                    : 0f;
                float ampRate = targetAmp > ws.PhaseAmplitude[i] ? 10f : 6f;
                ws.PhaseAmplitude[i] = ws.PhaseAmplitude[i] + (targetAmp - ws.PhaseAmplitude[i]) * MathF.Min(1f, ampRate * dt);

                if (ws.IsSwinging[i])
                {
                    // Swinging leg phase tracks SwingElapsed / SwingDuration across [duty, 1)
                    float u = Math.Clamp(ws.SwingElapsed[i] / MathF.Max(0.12f, ws.SwingDuration[i]), 0f, 1f);
                    nextPhase[i] = duty + (1f - duty) * u;
                }
                else
                {
                    // Kuramoto phase coupling across all legs via Delta_ij
                    float couplingTerm = 0f;
                    for (int j = 0; j < n; j++)
                    {
                        if (j == i) continue;
                        float deltaIJ = GetTargetPhaseOffset(n, i, j, steepBlend);
                        float err = ShortestPhaseDiff(ws.Phase[j] + deltaIJ, ws.Phase[i]);
                        couplingTerm += MathF.Sin(MathF.Tau * err);
                    }
                    float dPhi = (baseFreq * ws.PhaseAmplitude[i] + (couplingK / MathF.Max(1, n - 1)) * couplingTerm / MathF.Tau) * dt;
                    float candPhi = ws.Phase[i] + dPhi;
                    // Never advance a stance leg past duty unless it is allowed to begin swing
                    if (candPhi >= duty)
                    {
                        candPhi = duty;
                    }
                    nextPhase[i] = WrapPhase01(candPhi);
                }
            }
            for (int i = 0; i < n; i++)
            {
                ws.Phase[i] = nextPhase[i];
                float ang = MathF.Tau * ws.Phase[i];
                ws.PhaseVec[i] = new Vector2(MathF.Sin(ang), MathF.Cos(ang)) * ws.PhaseAmplitude[i];
            }

            // 7. Evaluate stance -> swing triggers through Hard Support Invariant gate
            Vector2 comXZ = new(pos.X, pos.Z);
            Vector2 velXZ = new(vel.X, vel.Z);
            bool nearSprint = curHSpeed > 0.62f * spec.MaxSpeed;
            bool straightFwdNow = Vector3.Dot(horizVel, Vector3.Transform(Vector3.UnitZ, qYaw)) > 1.0f &&
                                  MathF.Abs(yawRate) < 0.10f && MathF.Abs(targetYawVel) < 0.10f;
            float reachToSpeedSec = (meanHalfChord * 1.65f) / MathF.Max(4.0f, spec.MaxSpeed);
            float minSwingFloor = nearSprint
                ? (isQuad && straightFwdNow ? Math.Clamp(reachToSpeedSec * 1.10f, 0.235f, 0.265f) : Math.Clamp(reachToSpeedSec * 0.68f, 0.145f, 0.185f))
                : (isQuad && straightFwdNow ? Math.Clamp(reachToSpeedSec * 0.78f, 0.18f, 0.21f) : 0.12f);
            float swingDurNominal = baseFreq > 0.1f
                ? Math.Clamp((1f - duty) / baseFreq, minSwingFloor, 0.34f)
                : 0.24f;

            // Count currently planted legs so we can stagger feet immediately when accelerating from idle double-support
            int curPlantedAll = 0;
            for (int i = 0; i < n; i++)
            {
                if (ws.Planted[i] && !ws.IsSwinging[i]) curPlantedAll++;
            }
            bool allFeetPlanted = curPlantedAll == n;

            // Pre-compute remaining stance reach time per planted leg so we never trap an imminently stretching leg by swinging another leg first
            float liveCrouchPre = MathF.Max(0f, -ws.PelvisOffset.Y);
            float predYawPre = MathF.Abs(targetYawVel) > MathF.Abs(yawRate) ? 0.55f * yawRate + 0.45f * targetYawVel : yawRate;
            Vector3 predHorizPre = desHSpeed > curHSpeed ? horizVel * 0.55f + desHoriz * 0.45f : horizVel;
            Span<float> remStanceSec = stackalloc float[4];
            for (int i = 0; i < n; i++)
            {
                remStanceSec[i] = float.PositiveInfinity;
                if (ws.Planted[i] && !ws.IsSwinging[i])
                {
                    float hc = ComputeUsableHalfChord(ws, i, rideH, liveCrouchPre);
                    Vector3 hipOff = Vector3.Transform(ws.Geom.Legs[i].HipInCom * ws.GeomScale, qYaw);
                    Vector3 hipI = pos + Vector3.Transform(ws.PelvisOffset, qYaw) + hipOff;
                    Vector3 hipVel = predHorizPre + new Vector3(predYawPre * hipOff.Z, 0f, -predYawPre * hipOff.X);
                    float hipSpd = hipVel.Length();
                    if (hipSpd > 0.35f)
                    {
                        Vector3 hipDir = hipVel / hipSpd;
                        float fwdPos = Vector3.Dot(ws.FootSole[i] - hipI, hipDir);
                        bool isFlatRem = groundN.Y > 0.99f && MathF.Abs(yawRate) < 0.08f;
                        float lookTicks = isFlatRem ? 2.5f : 3.4f;
                        float rem = MathF.Max(isFlatRem ? 0.08f : 0.04f, hc + fwdPos - hipSpd * (lookTicks * dt));
                        remStanceSec[i] = rem / hipSpd;
                    }
                }
            }

            // Check which planted leg has the highest swing urgency (phase reached duty OR foot drifted near reach/yaw limit)
            int bestCandidate = -1;
            float bestUrgency = 0f;
            for (int i = 0; i < n; i++)
            {
                if (!ws.Planted[i] || ws.IsSwinging[i])
                {
                    continue;
                }
                var leg = ws.Geom.Legs[i];
                Vector3 restLocal = new(leg.RestFootXZ.X * ws.GeomScale, 0f, leg.RestFootXZ.Y * ws.GeomScale);
                Vector3 restWorld = pos + Vector3.Transform(restLocal, qYaw);
                float footDrift = Vector2.Distance(new Vector2(ws.FootSole[i].X, ws.FootSole[i].Z), new Vector2(restWorld.X, restWorld.Z));

                Quaternion qNextYaw = Quaternion.Normalize(qYaw * Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawRate * (1.5f * dt)));
                Vector3 hipWorld = pos + Vector3.Transform(ws.PelvisOffset, qYaw) + Vector3.Transform(leg.HipInCom * ws.GeomScale, qYaw);
                Vector3 hipNext = pos + horizVel * (1.5f * dt) + Vector3.Transform(ws.PelvisOffset, qNextYaw) + Vector3.Transform(leg.HipInCom * ws.GeomScale, qNextYaw);
                Vector3 ankWorld = ws.FootSole[i] + ws.FootNormal[i] * (leg.AnkleH * ws.GeomScale);
                float maxLegR = MathF.Max(0.25f, leg.MaxLegReach * ws.GeomScale);
                float distNow = (ankWorld - hipWorld).Length();
                float distNext = (ankWorld - hipNext).Length();
                bool stretching = (curHSpeed < 0.4f && MathF.Abs(yawRate) < 0.2f) || distNext >= distNow - 0.005f;
                float reachFrac = MathF.Max(distNow, distNext) / maxLegR;

                bool isFlatStraightPre = groundN.Y > 0.99f && MathF.Abs(yawRate) < 0.08f;
                float driftFrac = isFlatStraightPre
                    ? (curHSpeed <= 16.5f ? 0.96f : (n >= 4 ? 0.88f : 0.86f))
                    : (curHSpeed <= 16.5f ? 0.94f : 0.85f);
                float reachTrig = isFlatStraightPre
                    ? (curHSpeed <= 16.5f ? 0.935f : (n >= 4 ? 0.89f : 0.89f))
                    : (curHSpeed <= 16.5f ? 0.920f : 0.880f);
                float driftTrig = MathF.Max(0.45f * ws.GeomScale, ComputeUsableHalfChord(ws, i, rideH, crouchM) * driftFrac);
                bool arachnidTurnOrRev = ws.Geom.IsArachnidUp &&
                                         (MathF.Abs(yawRate) > 0.12f ||
                                          Vector3.Dot(horizVel, Vector3.Transform(Vector3.UnitZ, qYaw)) < -0.5f ||
                                          Vector3.Dot(desHoriz, Vector3.Transform(Vector3.UnitZ, qYaw)) < -0.5f);
                float arachMinPre = arachnidTurnOrRev ? 0.68f : 0.54f;
                bool arachnidTucked = ws.Geom.IsArachnidUp &&
                                      (Vector2.Distance(new Vector2(ws.FootSole[i].X, ws.FootSole[i].Z), new Vector2(hipWorld.X, hipWorld.Z)) < arachMinPre * ws.GeomScale ||
                                       Vector2.Distance(new Vector2(ws.FootSole[i].X, ws.FootSole[i].Z), new Vector2(hipNext.X, hipNext.Z)) < (arachMinPre - 0.05f) * ws.GeomScale);
                bool phaseReady = ws.PhaseAmplitude[i] > 0.12f && ws.Phase[i] >= duty - 0.015f;
                float minReachForEarlyLift = isFlatStraightPre ? 0.94f : 0.90f;
                float hardReachFrac = isFlatStraightPre ? 0.965f : 0.945f;
                bool minStanceElapsed = n == 2 || ws.Phase[i] >= 0.30f || (stretching && reachFrac >= minReachForEarlyLift) || arachnidTucked;
                bool reachUrgent = minStanceElapsed && ((stretching && (reachFrac >= reachTrig || footDrift >= driftTrig)) || distNow >= maxLegR * hardReachFrac || arachnidTucked);
                bool earlyStartStep = allFeetPlanted && effMotionSpeed > 0.50f && footDrift >= 0.14f * ws.GeomScale &&
                                      (n == 2 ? (ws.Phase[i] >= ws.Phase[i ^ 1]) : (i == 0 || i == 3));
                bool idleRecenter = effMotionSpeed <= 0.18f && footDrift > 0.55f * ws.GeomScale;

                // Never lift leg i if another planted leg j is closer to over-extending (prevents trapping j at maxReach)
                bool trapsUrgentOther = false;
                for (int j = 0; j < n; j++)
                {
                    if (j == i || !ws.Planted[j] || ws.IsSwinging[j]) continue;
                    var legJ = ws.Geom.Legs[j];
                    Vector3 hipJ = pos + Vector3.Transform(ws.PelvisOffset, qYaw) + Vector3.Transform(legJ.HipInCom * ws.GeomScale, qYaw);
                    Vector3 ankJ = ws.FootSole[j] + ws.FootNormal[j] * (legJ.AnkleH * ws.GeomScale);
                    float reachFracJ = (ankJ - hipJ).Length() / MathF.Max(0.25f, legJ.MaxLegReach * ws.GeomScale);
                    float minRemTrap = isFlatStraightPre ? 0.085f : 0.11f;
                    float minReachTrap = isFlatStraightPre ? 0.91f : 0.92f;
                    if ((remStanceSec[j] < minRemTrap && remStanceSec[j] < remStanceSec[i] - 0.001f) ||
                        (reachFracJ >= minReachTrap && reachFracJ > reachFrac + 0.012f))
                    {
                        trapsUrgentOther = true;
                        break;
                    }
                }
                if (trapsUrgentOther) continue;

                if ((phaseReady || reachUrgent || earlyStartStep || idleRecenter) &&
                    CanBeginSwing(ws, i, pos, qYaw, comXZ, velXZ, rideH, ws.Grounded))
                {
                    float remUrg = remStanceSec[i] < 0.12f ? (0.12f - remStanceSec[i]) * 18.0f : 0f;
                    float urgency = (reachUrgent ? 2.0f + reachFrac : 0f) + remUrg + (phaseReady ? 1.0f : 0f) + (earlyStartStep ? 0.5f : 0f) + footDrift;
                    if (urgency > bestUrgency)
                    {
                        bestUrgency = urgency;
                        bestCandidate = i;
                    }
                }
            }

            if (bestCandidate >= 0)
            {
                // Cap swing duration by the physical remaining horizontal reach of the REMAINING planted stance leg(s)
                // accounting for BOTH linear translation and yaw rotation (hip velocity = horizVel + omega x r_hip)
                // so the swinging foot always lands before any stance leg reaches maxReach (zero stance-foot slip).
                float actualSwingDur = swingDurNominal;
                float minSafeDur = float.PositiveInfinity;
                for (int i = 0; i < n; i++)
                {
                    if (i != bestCandidate && remStanceSec[i] < minSafeDur)
                    {
                        minSafeDur = remStanceSec[i];
                    }
                }
                if (float.IsFinite(minSafeDur))
                {
                    bool flatStraightAny = groundN.Y > 0.99f && MathF.Abs(yawRate) < 0.08f && MathF.Abs(targetYawVel) < 0.08f &&
                                           Vector3.Dot(horizVel, Vector3.Transform(Vector3.UnitZ, qYaw)) > 1.0f;
                    bool flatStraightWalk = flatStraightAny && curHSpeed <= 15.5f;
                    float physFastBound = curHSpeed > 18f
                        ? Math.Clamp((meanHalfChord * 1.15f) / curHSpeed, 0.062f, flatStraightAny && n >= 4 ? 0.165f : 0.10f)
                        : (flatStraightAny && n >= 4 ? 0.165f : 0.10f);
                    float minSwingBound = flatStraightWalk
                        ? Math.Clamp((meanHalfChord * 1.62f) / MathF.Max(6.0f, curHSpeed), 0.14f, 0.23f)
                        : physFastBound;
                    float maxSafeSwing = Math.Clamp(minSafeDur, minSwingBound, 0.34f);
                    actualSwingDur = MathF.Min(actualSwingDur, maxSafeSwing);
                }

                // Commit swing for bestCandidate (and for quad trot on walkable terrain, allow diagonal partner ONLY when
                // either fast-trotting or walking flat-straight, AND the other 2 planted legs have reach margin for the full swing!)
                BeginLegSwing(ws, bestCandidate, pos, qYaw, horizVel, desHoriz, yawRate, targetYawVel, rideH, crouchM, actualSwingDur, duty, terrain, queryWorld);
                ws.LiftedInPreStep[bestCandidate] = true;
                bool allowQuadDiagTrot = n == 4 && steepBlend < 0.35f &&
                                         (curHSpeed > 13.5f || (steepBlend < 0.12f && MathF.Abs(yawRate) < 0.15f && MathF.Abs(targetYawVel) < 0.15f));
                if (allowQuadDiagTrot)
                {
                    int diagPartner = 3 - bestCandidate;
                    bool otherStanceHasMargin = true;
                    float lookAheadSec = MathF.Max(3f * dt, actualSwingDur * 0.85f);
                    Quaternion qPredEnd = Quaternion.Normalize(qYaw * Quaternion.CreateFromAxisAngle(Vector3.UnitY, predYawPre * lookAheadSec));
                    Vector3 posPredEnd = pos + predHorizPre * lookAheadSec;
                    bool flatStraightQuadTrot = steepBlend < 0.05f && MathF.Abs(yawRate) < 0.08f && MathF.Abs(targetYawVel) < 0.08f;
                    float nowMarginFrac = flatStraightQuadTrot ? 0.90f : 0.84f;
                    float endMarginFrac = flatStraightQuadTrot ? 0.95f : 0.92f;
                    for (int k = 0; k < n; k++)
                    {
                        if (k == bestCandidate || k == diagPartner) continue;
                        var legK = ws.Geom.Legs[k];
                        Vector3 hipK = pos + Vector3.Transform(ws.PelvisOffset, qYaw) + Vector3.Transform(legK.HipInCom * ws.GeomScale, qYaw);
                        Vector3 hipKEnd = posPredEnd + Vector3.Transform(ws.PelvisOffset, qPredEnd) + Vector3.Transform(legK.HipInCom * ws.GeomScale, qPredEnd);
                        Vector3 ankK = ws.FootSole[k] + ws.FootNormal[k] * (legK.AnkleH * ws.GeomScale);
                        float maxRK = MathF.Max(0.25f, legK.MaxLegReach * ws.GeomScale);
                        if ((ankK - hipK).Length() > maxRK * nowMarginFrac || (ankK - hipKEnd).Length() > maxRK * endMarginFrac)
                        {
                            otherStanceHasMargin = false;
                            break;
                        }
                    }
                    if (otherStanceHasMargin &&
                        ws.Planted[diagPartner] && !ws.IsSwinging[diagPartner] &&
                        ws.Phase[diagPartner] >= duty - 0.10f &&
                        CanBeginSwing(ws, diagPartner, pos, qYaw, comXZ, velXZ, rideH, ws.Grounded))
                    {
                        BeginLegSwing(ws, diagPartner, pos, qYaw, horizVel, desHoriz, yawRate, targetYawVel, rideH, crouchM, actualSwingDur, duty, terrain, queryWorld);
                        ws.LiftedInPreStep[diagPartner] = true;
                    }
                }
            }

            // 8. Stance-Foot Force & Torque Integration (pure Box3D force/torque authority)
            int plantedCount = 0;
            float supportPlaneYSum = 0f;
            float totalLegWeight = 0f;
            Span<float> legWeight = stackalloc float[4];
            for (int i = 0; i < n; i++)
            {
                if (ws.Planted[i] && !ws.IsSwinging[i])
                {
                    plantedCount++;
                    supportPlaneYSum += ws.FootSole[i].Y;
                    float w = MathF.Max(0.15f, legInteg[i]);
                    legWeight[i] = w;
                    totalLegWeight += w;
                }
                else
                {
                    legWeight[i] = 0f;
                }
            }

            float supportPlaneY = plantedCount > 0 ? supportPlaneYSum / plantedCount : groundY;
            // Drive targetComY from stance supportPlaneY (bounded relative to center groundY so crests never false-launch
            // and stationary hillsides never float above rideH + 0.12m), plus pre-lift for climbable curbs/scramble rims.
            bool activelyMoving = desHSpeed > 0.25f || curHSpeed > 0.35f;
            float maxSupportAboveGround = (curHSpeed > 14.0f && groundN.Y < 0.99f) ? 0.0f : (activelyMoving ? 0.10f : 0.08f);
            float clampedSupportPlaneY = plantedCount > 0
                ? Math.Clamp(supportPlaneY, groundY - 0.25f, groundY + maxSupportAboveGround)
                : groundY;
            float nearSlopeRise = nearAheadHit.Hit
                ? nearAheadDist * MathF.Sqrt(MathF.Max(0f, 1f - nearAheadHit.Normal.Y * nearAheadHit.Normal.Y)) / MathF.Max(0.30f, nearAheadHit.Normal.Y)
                : 0f;
            float nearStepRise = nearAheadHit.Hit ? (nearAheadHit.SurfaceY - groundY) - nearSlopeRise : 0f;
            bool tallWallAhead = !ws.IsScrambling && nearAheadHit.Hit && nearAheadHit.FromStaticBoxOrMesh &&
                                 nearStepRise > WalkerState.MaxStepUpM + 0.15f;
            float refGroundY = MathF.Max(clampedSupportPlaneY, groundY - 0.12f);
            bool curbAhead = false;
            float maxPreLiftRise = ws.IsScrambling ? MathF.Min(1.15f, maxLedgeReach * 0.65f) : WalkerState.MaxStepUpM + 0.05f;
            bool allowScrambleTerrainPreLift = ws.IsScrambling && steepSlopePresent;
            if (activelyMoving && !tallWallAhead)
            {
                if (aheadHit.Hit && (aheadHit.FromStaticBoxOrMesh || allowScrambleTerrainPreLift) && aheadHit.Normal.Y >= minGroundNy)
                {
                    float aheadRise = aheadHit.SurfaceY - groundY;
                    float minPreRise = aheadHit.FromStaticBoxOrMesh ? 0.04f : 0.22f;
                    if (aheadRise > minPreRise && aheadRise <= maxPreLiftRise)
                    {
                        refGroundY = MathF.Max(refGroundY, aheadHit.SurfaceY);
                        curbAhead = true;
                    }
                }
                if (midAheadHit.Hit && (midAheadHit.FromStaticBoxOrMesh || allowScrambleTerrainPreLift) && midAheadHit.Normal.Y >= minGroundNy)
                {
                    float midRise = midAheadHit.SurfaceY - groundY;
                    float minPreRise = midAheadHit.FromStaticBoxOrMesh ? 0.04f : 0.22f;
                    if (midRise > minPreRise && midRise <= maxPreLiftRise)
                    {
                        refGroundY = MathF.Max(refGroundY, midAheadHit.SurfaceY);
                        curbAhead = true;
                    }
                }
                if (nearAheadHit.Hit && (nearAheadHit.FromStaticBoxOrMesh || allowScrambleTerrainPreLift) && nearAheadHit.Normal.Y >= minGroundNy)
                {
                    float nearRise = nearAheadHit.SurfaceY - groundY;
                    float minPreRise = nearAheadHit.FromStaticBoxOrMesh ? 0.04f : 0.22f;
                    if (nearRise > minPreRise && nearRise <= maxPreLiftRise)
                    {
                        refGroundY = MathF.Max(refGroundY, nearAheadHit.SurfaceY);
                        curbAhead = true;
                    }
                }
            }

            float curbClearance = curbAhead ? 0.08f : 0f;
            float crouchEase = Math.Clamp((-ws.PelvisOffset.Y - 0.35f) / 0.55f, 0f, 1f);
            float skinLift = (activelyMoving && groundN.Y < 0.995f) ? WalkerState.SkinLiftM * (1f - crouchEase) : 0f;
            float effSlopeLift = (activelyMoving && groundN.Y < 0.94f) ? MathF.Min(slopeLift, 0.12f) * (1f - crouchEase) : 0f;
            float slopeReachComDrop = 0f;
            if (ws.Grounded && !curbAhead && !ws.IsScrambleClimbing && groundN.Y < 0.90f)
            {
                float maxSlopeCrouch = MathF.Min(1.18f, 0.32f * rideH);
                float baseHipYShift = refGroundY + rideH - pos.Y - maxSlopeCrouch;
                Quaternion qTotalPre = Quaternion.Normalize(qYaw * Quaternion.CreateFromYawPitchRoll(0f, ws.LeanPitch, ws.LeanRoll));
                float minComDropAllowed = 0f;
                float maxComDropSafe = MathF.Min(0.92f, rideH * 0.21f);
                for (int i = 0; i < n; i++)
                {
                    var legI = ws.Geom.Legs[i];
                    Vector3 hipHoriz = pos + Vector3.Transform(legI.HipInCom * ws.GeomScale, qTotalPre);
                    float terrHip = terrain.SampleHeight(hipHoriz.X, hipHoriz.Z);
                    if (terrHip >= groundY - rideH * 0.95f)
                    {
                        float hipTargetY = hipHoriz.Y + baseHipYShift;
                        float legDownReach = legI.MaxLegReach * ws.GeomScale * 0.89f + legI.AnkleH * ws.GeomScale;
                        float shortfall = (hipTargetY - terrHip) - legDownReach;
                        if (shortfall > minComDropAllowed) minComDropAllowed = shortfall;
                        // Never drop CoM so low that an uphill hip forces its leg underground beyond upward tuck reach
                        float minSafeHipY = (terrHip + legI.AnkleH * ws.GeomScale) - legI.MaxLegReach * ws.GeomScale * 0.968f;
                        float hipDropHeadroom = MathF.Max(0f, hipTargetY - minSafeHipY);
                        if (hipDropHeadroom < maxComDropSafe) maxComDropSafe = hipDropHeadroom;
                    }
                }
                if (minComDropAllowed > 0f)
                {
                    slopeReachComDrop = Math.Clamp(minComDropAllowed + 0.16f, 0f, maxComDropSafe);
                }
            }
            float targetComY = refGroundY + rideH + skinLift + effSlopeLift + curbClearance - slopeReachComDrop;
            float forceY;
            if (ws.IsScrambleClimbing)
            {
                float footYNow = pos.Y - rideH;
                if (footYNow < ws.ScrambleTargetTopY + 0.08f)
                {
                    float hoistSpeed = ContenderScramble.ComputeWalkerHoistSpeed(avgLegInteg, engPerf);
                    float vyErr = hoistSpeed - vel.Y;
                    forceY = mass * (WalkerState.ArenaGravity + Math.Clamp(22f * vyErr, -WalkerState.ArenaGravity, 20f));
                    if (vel.Y >= ContenderScramble.WalkerHoistPostStepCapVy)
                    {
                        forceY = MathF.Min(forceY, mass * WalkerState.ArenaGravity);
                    }
                    forceY = Math.Clamp(forceY, 0f, mass * (WalkerState.ArenaGravity + 20f));
                }
                else
                {
                    // Cleared ledge lip: hold height steadily while stepping forward onto the top shelf
                    float holdTargetY = ws.ScrambleTargetTopY + rideH + 0.12f;
                    float holdAccY = 24f * (holdTargetY - pos.Y) - 10f * vel.Y;
                    forceY = mass * (WalkerState.ArenaGravity + Math.Clamp(holdAccY, -WalkerState.ArenaGravity, 15f));
                }
            }
            else
            {
                const float omegaV = 15.0f;
                const float zetaV = 0.96f;
                float kpY = mass * omegaV * omegaV;
                float kdY = 2f * zetaV * mass * omegaV;
                float signedSlopeVy = -(vel.X * groundN.X + vel.Z * groundN.Z) / MathF.Max(0.45f, groundN.Y);
                float terrainFollowVy = (!centerHit.FromStaticBoxOrMesh && signedSlopeVy < 0f)
                    ? MathF.Max(-10.0f, signedSlopeVy)
                    : 0f;
                float rawY = mass * WalkerState.ArenaGravity + kpY * (targetComY - pos.Y) - kdY * (vel.Y - terrainFollowVy);
                float crestAbsorbMinSpd = spec.MaxSpeed <= 18.0f ? 10.0f : 4.0f;
                bool curbVyDamp = curbAhead && vel.Y > 1.55f && !ws.InExternalBlastArc;
                if (curbVyDamp)
                {
                    rawY = MathF.Min(rawY, -mass * (vel.Y - 1.55f) * 22f);
                }
                else if (vel.Y > (n >= 4 ? 1.45f : 1.65f) && (curbAhead || (groundN.Y > 0.96f && !ws.InExternalBlastArc)))
                {
                    rawY = MathF.Min(rawY, mass * WalkerState.ArenaGravity * 0.15f);
                }
                else if (vel.Y > 7.5f && !ws.InExternalBlastArc)
                {
                    rawY = MathF.Min(rawY, mass * WalkerState.ArenaGravity * 0.25f);
                }
                else if (curHSpeed > crestAbsorbMinSpd && vel.Y > slopeExpectedVy + 0.25f && ws.WasGrounded && !ws.InExternalBlastArc && !curbAhead)
                {
                    rawY = MathF.Min(rawY, -mass * WalkerState.ArenaGravity * 1.8f);
                }
                // Allow grounded stance legs to absorb convex hill crests when moving fast and rising faster than the slope ahead or lifting off;
                // never press a stationary or steady-climbing capsule downward into the ground (which multiplies Box3D capsule friction!).
                float minForceY = curbVyDamp
                    ? -mass * WalkerState.ArenaGravity * 1.8f
                    : ((curHSpeed > crestAbsorbMinSpd && ws.WasGrounded && !ws.InExternalBlastArc && !curbAhead && bottomClearance < 0.65f &&
                        (bottomClearance > 0.16f || vel.Y > slopeExpectedVy + 0.25f))
                        ? -mass * WalkerState.ArenaGravity * 2.2f
                        : 0f);
                float maxForceY = (curbAhead && n >= 4) ? mass * WalkerState.ArenaGravity * 1.45f : mass * WalkerState.ArenaGravity * 2.2f;
                forceY = Math.Clamp(rawY, minForceY, maxForceY);
            }

            // Distribute vertical normal GRF across planted legs & update physical LoadG (crippled legs bear reduced peak GRF)
            float refLoadN = WalkerState.ComputeRefLoadN(mass, n);
            float normalSupportY = MathF.Max(0f, forceY);
            for (int i = 0; i < n; i++)
            {
                if (legWeight[i] > 0f && totalLegWeight > 1e-4f)
                {
                    float legCapScale = 0.25f + 0.75f * Math.Clamp(legInteg[i], 0f, 1f);
                    float fi = normalSupportY * (legWeight[i] / totalLegWeight) * legCapScale;
                    ws.LastFootForceY[i] = fi;
                    ws.LoadG[i] = Math.Clamp(fi / refLoadN, 0f, 5.1f);
                }
                else
                {
                    ws.LastFootForceY[i] = 0f;
                    ws.LoadG[i] = 0f;
                }
            }

            // Horizontal stance-foot traction & uphill grade thrust (during active scramble, [Space] is scramble-climb, not handbrake)
            Vector3 targetHoriz = (brakeCmd && !ws.IsScrambling) ? Vector3.Zero : desHoriz;
            bool inVerticalWallHoist = false;
            if (ws.IsScrambling)
            {
                float scramSpd = ContenderScramble.ComputeWalkerScrambleSpeed(avgLegInteg, engPerf);
                if (ws.IsScrambleClimbing)
                {
                    // During vertical hoist below ledge lip, zero horizontal push so Box3D wall friction never pins hoist vy;
                    // once cleared above lip, step smoothly forward onto the shelf.
                    float footYNow = pos.Y - rideH;
                    inVerticalWallHoist = footYNow < ws.ScrambleTargetTopY + 0.05f;
                    targetHoriz = inVerticalWallHoist ? Vector3.Zero : ws.ScrambleDir * scramSpd;
                }
                else if (targetHoriz.LengthSquared() > scramSpd * scramSpd)
                {
                    targetHoriz = Vector3.Normalize(targetHoriz) * scramSpd;
                }
            }

            // Mass-ordered physical acceleration & braking limits from real drive thrust + foot friction cone
            float driveThrust = grid.ComputeDriveThrust();
            float integScale = 0.35f + 0.65f * avgLegInteg;
            float baseMaxAccel = Math.Clamp((driveThrust / MathF.Max(100f, mass)) * integScale, 7.5f, 32f);

            // Mass-scaled inertial braking/reversal ceiling: light mechs pivot briskly, heavy mechs carry honest momentum.
            float massTons = mass / 1000f;
            float physicalTurnaroundAccel = Math.Clamp(32.0f / (0.65f + 0.52f * massTons), 4.2f, 28.0f) * integScale;
            bool isStoppingToIdle = !brakeCmd && desHSpeed < 0.25f;
            bool isBrakingOrReversing = brakeCmd || reversing ||
                                        (curHSpeed > 0.5f && Vector3.Dot(targetHoriz - horizVel, horizVel) < -0.1f * curHSpeed);
            float maxHorizAccel = isStoppingToIdle
                ? MathF.Min(baseMaxAccel * 1.25f, physicalTurnaroundAccel * 1.25f)
                : (isBrakingOrReversing
                    ? MathF.Min(baseMaxAccel * 1.15f, physicalTurnaroundAccel)
                    : MathF.Min(baseMaxAccel, MathF.Max(7.2f, physicalTurnaroundAccel) * 1.25f));

            // Stance-foot traction scaling: full Coulomb friction cone whenever >= minSupport feet hold stance
            float supportTractionScale = plantedCount >= ComputeMinSupport(n) ? 1.0f : 0.72f;
            maxHorizAccel *= supportTractionScale;

            // Uphill slope gravity compensation on walkable slopes (<= 35 deg), never exceeding flat speed;
            // downhill-only static friction brake when stopped on any grounded slope.
            Vector3 slopeForce = Vector3.Zero;
            float slopeSin = MathF.Sqrt(MathF.Max(0f, 1f - groundN.Y * groundN.Y));
            if (groundN.Y >= minGroundNy && slopeSin > 0.02f)
            {
                Vector3 downhillHoriz = new(groundN.X, 0f, groundN.Z);
                float dhLen = downhillHoriz.Length();
                if (dhLen > 1e-4f)
                {
                    downhillHoriz /= dhLen;
                    if (desHSpeed > 0.25f)
                    {
                        float minClimbNy = ws.IsScrambling ? ContenderScramble.WalkerHardWallNormalY : WalkerState.MaxWalkableNormalY;
                        if (groundN.Y >= minClimbNy)
                        {
                            float uphillCmdDot = Vector3.Dot(desHoriz / desHSpeed, -downhillHoriz);
                            if (uphillCmdDot > 0.08f)
                            {
                                if (ws.IsScrambling)
                                {
                                    float scramCap = ContenderScramble.ComputeWalkerScrambleSpeed(avgLegInteg, engPerf);
                                    float uphillSpeedScale = Math.Clamp((scramCap - curHSpeed) / MathF.Max(0.4f, scramCap * 0.45f), 0f, 1f);
                                    slopeForce = -downhillHoriz * (mass * WalkerState.ArenaGravity * slopeSin * (1.60f + 0.85f * uphillCmdDot) * uphillSpeedScale);
                                    maxHorizAccel *= 1f + 0.85f * slopeSin * uphillSpeedScale;
                                }
                                else
                                {
                                    // Reduce target uphill speed smoothly with grade so climb speed is always <= flatSpeed
                                    // (quadrupeds retain more grade traction across >=2 stance legs than single-stance bipeds)
                                    float gradeScale = n >= 4
                                        ? Math.Clamp(1.0f - 0.25f * slopeSin, 0.76f, 1.0f)
                                        : Math.Clamp(1.0f - 0.55f * slopeSin, 0.58f, 1.0f);
                                    float uphillTargetComp = Vector3.Dot(targetHoriz, -downhillHoriz);
                                    if (uphillTargetComp > 0f)
                                    {
                                        targetHoriz -= (-downhillHoriz) * (uphillTargetComp * (1f - gradeScale));
                                    }
                                    float uphillTargetSpd = MathF.Max(0f, Vector3.Dot(targetHoriz, -downhillHoriz));
                                    float uphillCurSpd = Vector3.Dot(horizVel, -downhillHoriz);
                                    // Unconditional across all walkers (bare & armed): pure <= 1.00 gravity cancellation
                                    // on 0..22 deg (slopeSin <= 0.38) so uphill speed never exceeds flat speed, with smooth
                                    // steep-grade headroom strictly above 22.3 deg to overcome Box3D slope-normal drag.
                                    float steepCalib = Math.Clamp((slopeSin - 0.38f) / 0.08f, 0f, 1f);
                                    float headroom = Math.Clamp((uphillTargetSpd - uphillCurSpd) / MathF.Max(1.0f, uphillTargetSpd * 0.35f), 0f, 1f);
                                    float compFactor = uphillCurSpd <= uphillTargetSpd
                                        ? (1.00f + 0.60f * steepCalib * headroom)
                                        : Math.Clamp(1.00f - (uphillCurSpd - uphillTargetSpd) * 0.5f, 0f, 1.00f);
                                    slopeForce = -downhillHoriz * (mass * WalkerState.ArenaGravity * slopeSin * compFactor);
                                }
                            }
                        }
                    }
                    else
                    {
                        // Static friction equilibrium against downhill gravity component mg*sin(theta) when stopped on a slope
                        float vDown = Vector3.Dot(horizVel, downhillHoriz);
                        if (vDown > -0.05f)
                        {
                            float eqHold = mass * WalkerState.ArenaGravity * slopeSin;
                            float maxHold = eqHold * 1.45f;
                            float holdMag = MathF.Min(maxHold, eqHold + MathF.Max(0f, vDown) * mass * 45f);
                            slopeForce = -downhillHoriz * holdMag;
                        }
                    }
                }
            }

            // Velocity tracking force via stance feet (stiff low-speed static friction when stopping on slopes)
            Vector3 velErr = targetHoriz - horizVel;
            float velGain = isStoppingToIdle
                ? (curHSpeed < 2.5f ? 68.0f : 13.0f)
                : (isBrakingOrReversing ? 5.2f : 6.0f);
            Vector3 desiredForceXZ = inVerticalWallHoist ? Vector3.Zero : velErr * (mass * velGain);
            float maxForceXZ = mass * maxHorizAccel;
            float dLen = desiredForceXZ.Length();
            if (dLen > maxForceXZ && dLen > 1e-4f)
            {
                desiredForceXZ *= maxForceXZ / dLen;
            }

            Vector3 totalForceXZ = desiredForceXZ + slopeForce;
            // Enforce the traction ceiling AFTER slopeForce unconditionally across all walkers (bare & armed):
            // compFactor <= 1.00 + gradeScale cap ensure 6..22 deg uphill speed never exceeds flat speed while
            // retaining full gravity-compensation headroom on 15..35 deg slopes so heavy quads never stall or slide.
            float gradeOffset = Math.Clamp(0.06f * (1f - (slopeSin - 0.215f) / 0.075f), 0f, 0.06f);
            float steepHeadroomScale = 1.00f + 0.60f * Math.Clamp((slopeSin - 0.38f) / 0.08f, 0f, 1f);
            float uphillHeadroom = MathF.Max(0f, slopeSin - gradeOffset) * mass * WalkerState.ArenaGravity * steepHeadroomScale;
            float effMaxForceXZ = (!ws.IsScrambling && desHSpeed > 0.25f)
                ? (maxForceXZ + uphillHeadroom)
                : (mass * 48.0f);
            float tLen = totalForceXZ.Length();
            if (tLen > effMaxForceXZ && tLen > 1e-4f)
            {
                totalForceXZ *= effMaxForceXZ / tLen;
            }

            // Steep-slope & wall refusal: when NOT scrambling, refuse sustained unwalkable slopes (> 35 deg underfoot or
            // across both 0.55m & 1.10m ahead with real elevation rise) and steep static obstacles or tall vertical walls (> MaxStepUpM).
            if (!ws.IsScrambling)
            {
                float terrHereRef = terrain.SampleHeight(pos.X, pos.Z);
                Vector3 terrNHere = WalkerState.SampleTerrainNormal(terrain, pos.X, pos.Z);
                float p05X = pos.X + probeDir.X * 0.55f;
                float p05Z = pos.Z + probeDir.Z * 0.55f;
                float p11X = pos.X + probeDir.X * 1.10f;
                float p11Z = pos.Z + probeDir.Z * 1.10f;
                float terrAhead11 = terrain.SampleHeight(p11X, p11Z);
                Vector3 cliffN05 = WalkerState.SampleTerrainNormal(terrain, p05X, p05Z);
                Vector3 cliffN11 = WalkerState.SampleTerrainNormal(terrain, p11X, p11Z);
                Vector3 cliffN20 = WalkerState.SampleTerrainNormal(terrain, pos.X + probeDir.X * 2.0f, pos.Z + probeDir.Z * 2.0f);
                float underfootNyLimit = curHSpeed > 14.0f ? WalkerState.MaxCliffGuardNormalY : WalkerState.MaxWalkableNormalY;
                bool onTerrainNotBridge = !centerHit.FromStaticBoxOrMesh || MathF.Abs(groundY - terrHereRef) <= 0.90f;
                bool underfootUnwalkable = onTerrainNotBridge &&
                                           (groundN.Y < underfootNyLimit || terrNHere.Y < underfootNyLimit);
                bool aheadOnTerrain = !nearAheadHit.Hit || !nearAheadHit.FromStaticBoxOrMesh || MathF.Abs(nearAheadHit.SurfaceY - terrAhead11) <= 0.90f;
                bool sustainedSteepWall = aheadOnTerrain &&
                                          cliffN05.Y < WalkerState.MaxWalkableNormalY &&
                                          cliffN11.Y < WalkerState.MaxWalkableNormalY &&
                                          (terrAhead11 - terrHereRef) > 0.55f;
                bool steepStaticObstacle = nearAheadHit.Hit && nearAheadHit.FromStaticBoxOrMesh &&
                                           nearAheadHit.Normal.Y < WalkerState.MaxWalkableNormalY &&
                                           !curbAhead &&
                                           (nearAheadHit.SurfaceY - groundY) > WalkerState.MaxStepUpM + 0.15f;
                if (underfootUnwalkable || sustainedSteepWall || steepStaticObstacle)
                {
                    Vector3 cliffN = steepStaticObstacle
                        ? nearAheadHit.Normal
                        : (underfootUnwalkable
                            ? (terrNHere.Y < groundN.Y ? terrNHere : groundN)
                            : (cliffN05.Y < cliffN11.Y ? cliffN05 : cliffN11));
                    cliffN = new Vector3(cliffN.X, 0f, cliffN.Z);
                    if (cliffN.LengthSquared() > 1e-4f)
                    {
                        cliffN = Vector3.Normalize(cliffN);
                        float intoCliff = Vector3.Dot(totalForceXZ, -cliffN);
                        float velIntoCliff = Vector3.Dot(horizVel, -cliffN);
                        // Concave crater-bowl detection: terrain rises on both tangential sides perpendicular to cliffN
                        Vector3 tang = new(-cliffN.Z, 0f, cliffN.X);
                        float hTangL = terrain.SampleHeight(pos.X + tang.X * 2.0f, pos.Z + tang.Z * 2.0f);
                        float hTangR = terrain.SampleHeight(pos.X - tang.X * 2.0f, pos.Z - tang.Z * 2.0f);
                        bool inConcavePit = onTerrainNotBridge &&
                                            curHSpeed < 8.5f &&
                                            (hTangL + hTangR - 2f * terrHereRef) > 0.05f;
                        // Inside a concave crater bowl, apply full 1-tick wall-reaction braking so walkers stall and engage physical scramble;
                        // on open convex hillsides, cap braking to 42 m/s^2 so Box3D never flings the capsule airborne.
                        float rawVelDamp = MathF.Max(0f, velIntoCliff) * (mass / MathF.Max(dt, 1e-3f));
                        float velDamp = (inConcavePit && !steepStaticObstacle)
                            ? rawVelDamp
                            : (curHSpeed < 12.0f ? MathF.Min(mass * 42f, rawVelDamp) : 0f);
                        float blockMag = MathF.Max(0f, intoCliff) + velDamp;
                        if (blockMag > 0f)
                        {
                            totalForceXZ += cliffN * blockMag;
                        }
                        if (inConcavePit && !steepStaticObstacle)
                        {
                            // Prevent slow circular wall-riding up a concave crater bowl when not scrambling
                            totalForceXZ -= horizVel * (mass * 18.0f);
                        }
                    }
                }
                else if (nearAheadHit.Hit && nearAheadHit.FromStaticBoxOrMesh && nearStepRise > WalkerState.MaxStepUpM + 0.15f)
                {
                    float intoWall = Vector3.Dot(totalForceXZ, probeDir);
                    float velIntoWall = Vector3.Dot(horizVel, probeDir);
                    float blockForce = MathF.Max(0f, intoWall) + MathF.Max(0f, velIntoWall) * mass * 24f;
                    totalForceXZ -= probeDir * blockForce;
                }
            }

            // 9. Stance-Foot Differential Lever-Arm + Ankle-Pivot Yaw Torque (genuine mechIy inertia authority)
            // Physical torque tau_mech is bounded by planted stance-foot traction & lever arms (NOT scaled by mechIy),
            // so alpha_mech = tau_mech / mechIy and box3dTorqueY = tau_mech * (capsuleIy / mechIy) genuinely preserves mechIy ordering.
            float capsuleIy = ComputeAnalyticalCapsuleIy(mass, radius, halfLength);
            float mechIy = ComputeMechYawInertia(spec, mass);
            float iyScale = capsuleIy / MathF.Max(1e-3f, mechIy);

            float stanceLeverTorque = 0f;
            float meanArmFallback = MathF.Max(0.65f * ws.GeomScale, ws.Geom.MeanHipSpan * ws.GeomScale);
            for (int i = 0; i < n; i++)
            {
                if (ws.Planted[i] && !ws.IsSwinging[i])
                {
                    float rx = ws.FootSole[i].X - pos.X;
                    float rz = ws.FootSole[i].Z - pos.Z;
                    float rLever = MathF.Max(0.55f * ws.GeomScale, MathF.Sqrt(rx * rx + rz * rz));
                    float pivotBonus = (ws.HasPendingPivot && ws.PivotLegIdx == i) ? 1.15f : 1.0f;
                    stanceLeverTorque += ws.LastFootForceY[i] * rLever * pivotBonus;
                }
            }
            if (stanceLeverTorque < 1e-2f)
            {
                stanceLeverTorque = mass * WalkerState.ArenaGravity * meanArmFallback * 0.5f;
            }
            // Actuator-rated stance torque capacity:
            // - Active scramble gets full un-attenuated stance-foot torque so walkers pry out of steep V-trenches & crater walls.
            // - Normal turning couples genuine non-cancelling mechIy^0.85 * massTons^-0.85 * baseActuatorScale with live
            //   geometric stanceLeverageRatio (mean planted lever / mean rest arm, weighted by leg integrity & support),
            //   so alpha = maxMechTorque / mechIy ~ baseActuatorScale * mechIy^-0.15 * massTons^-0.85 preserves
            //   monotonic turnaround ordering across all 7 walkers without 1-tick vertical GRF spring jitter.
            float restArmSum = 0f;
            for (int i = 0; i < n; i++)
            {
                var rxz = ws.Geom.Legs[i].RestFootXZ;
                restArmSum += MathF.Sqrt(rxz.X * rxz.X + rxz.Y * rxz.Y) * ws.GeomScale;
            }
            float meanRestArm = MathF.Max(0.65f * ws.GeomScale, n > 0 ? restArmSum / n : meanArmFallback);
            float plantedArmSum = 0f;
            for (int i = 0; i < n; i++)
            {
                if (ws.Planted[i] && !ws.IsSwinging[i])
                {
                    float rx = ws.FootSole[i].X - pos.X;
                    float rz = ws.FootSole[i].Z - pos.Z;
                    float rLever = MathF.Max(0.55f * ws.GeomScale, MathF.Sqrt(rx * rx + rz * rz));
                    float legHealth = 0.35f + 0.65f * Math.Clamp(legInteg[i], 0f, 1f);
                    plantedArmSum += rLever * legHealth;
                }
            }
            float meanPlantedArm = plantedCount > 0 ? plantedArmSum / plantedCount : 0.65f * meanRestArm;
            float supportYawFactor = plantedCount >= ComputeMinSupport(n) ? 1.0f : 0.72f;
            float stanceLeverageRatio = Math.Clamp(meanPlantedArm / meanRestArm, 0.75f, 1.15f) * supportYawFactor;
            bool yawReleased = MathF.Abs(targetYawVel) < 0.05f;
            float baseActuatorScale = Math.Clamp(spec.BaseTurnRate / 3.2f, 0.72f, 1.85f);
            float maxMechTorque;
            if (ws.IsScrambling && !yawReleased)
            {
                maxMechTorque = stanceLeverTorque * (5.20f * baseActuatorScale) * integScale;
            }
            else if (yawReleased)
            {
                // On yaw release, full stance-foot static friction brakes crisply with minimal coast overshoot across all walkers
                float releaseMassScale = 1.0f / (0.62f + 0.28f * massTons);
                float leverBrake = stanceLeverTorque * (8.60f * baseActuatorScale * releaseMassScale);
                float inertiaBrakeFloor = mechIy * (46.0f / (0.35f + 0.42f * massTons));
                maxMechTorque = MathF.Max(leverBrake, inertiaBrakeFloor) * integScale;
            }
            else
            {
                float ratedMechTorque = 88.0f * baseActuatorScale * MathF.Pow(MathF.Max(100f, mechIy), 0.85f) * MathF.Pow(MathF.Max(0.5f, massTons), -0.85f);
                maxMechTorque = ratedMechTorque * stanceLeverageRatio * integScale;
            }
            float yawErr = targetYawVel - yawRate;
            float yawStiffness = maxMechTorque * (yawReleased ? 2.80f : (ws.IsScrambling ? 2.50f : 1.65f));
            float mechTorqueY = Math.Clamp(yawErr * yawStiffness, -maxMechTorque, maxMechTorque);
            if (yawReleased)
            {
                // Critical single-step stop cap so yaw braking settles cleanly to 0 without overshooting/oscillating
                float noOvershootTorque = MathF.Abs(yawRate) * mechIy / MathF.Max(dt * 1.35f, 0.022f);
                mechTorqueY = Math.Clamp(mechTorqueY, -noOvershootTorque, noOvershootTorque);
            }
            float box3dTorqueY = mechTorqueY * iyScale;

            // 10. Stance-foot reach coupling: if a planted leg is critically stretched (> 0.945*maxReach) while another leg is mid-swing,
            // damp outward accelerating thrust & stretching yaw torque so the swinging foot lands before any stance foot drags!
            // Never damp active braking/reversing deceleration or low-speed scramble.
            bool anyLegSwingingNow = false;
            for (int i = 0; i < n; i++)
            {
                if (ws.IsSwinging[i]) { anyLegSwingingNow = true; break; }
            }
            if (anyLegSwingingNow && !ws.IsScrambling && !ws.IsScrambleClimbing && !isBrakingOrReversing && !isStoppingToIdle)
            {
                float maxStretchT = 0f;
                for (int i = 0; i < n; i++)
                {
                    if (!ws.Planted[i] || ws.IsSwinging[i]) continue;
                    var legI = ws.Geom.Legs[i];
                    Vector3 hipOffsetI = Vector3.Transform(legI.HipInCom * ws.GeomScale, qYaw);
                    Vector3 hipI = pos + Vector3.Transform(ws.PelvisOffset, qYaw) + hipOffsetI;
                    Vector3 ankI = ws.FootSole[i] + ws.FootNormal[i] * (legI.AnkleH * ws.GeomScale);
                    float maxRI = MathF.Max(0.25f, legI.MaxLegReach * ws.GeomScale);
                    float rFrac = (ankI - hipI).Length() / maxRI;
                    bool sharpTurn = MathF.Abs(yawRate) >= 0.35f;
                    float stretchStart = sharpTurn ? 0.925f : 0.945f;
                    float stretchDamp = sharpTurn ? 0.85f : 0.65f;
                    if (rFrac > stretchStart)
                    {
                        float sT = Math.Clamp((rFrac - stretchStart) / 0.04f, 0f, 1f);
                        if (sT > maxStretchT) maxStretchT = sT;
                        Vector3 stretchDir = new(hipI.X - ws.FootSole[i].X, 0f, hipI.Z - ws.FootSole[i].Z);
                        float sdLen = stretchDir.Length();
                        if (sdLen > 1e-4f)
                        {
                            stretchDir /= sdLen;
                            float outPush = Vector3.Dot(totalForceXZ, stretchDir);
                            float slopeHoldOut = groundN.Y < 0.985f
                                ? MathF.Max(0f, Vector3.Dot(slopeForce, stretchDir))
                                : 0f;
                            float excessOutPush = MathF.Max(0f, outPush - slopeHoldOut);
                            if (excessOutPush > 0f && (curHSpeed > 5.0f || groundN.Y > 0.97f))
                            {
                                totalForceXZ -= stretchDir * (excessOutPush * stretchDamp * sT);
                            }
                        }
                    }
                }
                if (maxStretchT > 0f && !yawReleased && curHSpeed >= 1.5f && yawRate * targetYawVel >= 0f)
                {
                    box3dTorqueY *= 1f - 0.60f * maxStretchT;
                }
            }

            view.ForceX[lane] = totalForceXZ.X;
            view.ForceY[lane] = forceY;
            view.ForceZ[lane] = totalForceXZ.Z;
            view.TorqueY[lane] = box3dTorqueY;

            ws.PrevVelY = vel.Y;
            ws.PrevHorizVel = horizVel;
        }

        private static void BeginLegSwing(
            WalkerState ws,
            int legIdx,
            Vector3 comPos,
            Quaternion qYaw,
            Vector3 horizVel,
            Vector3 desiredHorizVel,
            float yawRate,
            float targetYawVel,
            float rideH,
            float crouchM,
            float swingDur,
            float duty,
            TerrainField terrain,
            Box3DSoaWorld? world)
        {
            ws.Planted[legIdx] = false;
            ws.IsSwinging[legIdx] = true;
            ws.SwingElapsed[legIdx] = 0f;
            ws.SwingDuration[legIdx] = Math.Clamp(swingDur, 0.10f, 0.34f);
            ws.SwingStartSole[legIdx] = ws.FootSole[legIdx];
            ws.SwingStartNormal[legIdx] = ws.FootNormal[legIdx];
            ws.Phase[legIdx] = duty;
            ws.LastFootForceY[legIdx] = 0f;
            ws.LoadG[legIdx] = 0f;

            Vector3 targetSole = ComputeCapturePointSwingTarget(
                ws, legIdx, comPos, qYaw, horizVel, desiredHorizVel, yawRate, targetYawVel,
                rideH, crouchM, ws.SwingDuration[legIdx], terrain, world, out Vector3 targetNorm);
            ws.SwingTargetSole[legIdx] = targetSole;
            ws.SwingTargetNormal[legIdx] = targetNorm;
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

            if (!ws.Initialized)
            {
                ws.InitializePose(pos, qYaw, mass, terrain, world, lane);
            }

            ws.PostStepVelY = vel.Y;
            ws.PostStepGrounded = ws.Grounded;

            if (skipGaitIk)
            {
                ws.CurrSnap = ws.BuildSnapshot(pos, qYaw, mass);
                return;
            }

            int n = ws.Geom.LegCount;
            float rideH = GetRideHeight(grid.Spec);
            Box3DSoaWorld? gaitWorld = (allowStaticWorldSweep && allowGaitStaticSweep) ? world : null;
            Vector3 horizVel = new(vel.X, 0f, vel.Z);
            float curHSpeed = horizVel.Length();
            float safeDt = MathF.Max(0f, dt);

            // Refresh airborne state if body was lifted externally before PostStepWalker (e.g. drop/lift harnesses)
            var postCenter = SampleGroundAt(terrain, gaitWorld, pos.X, pos.Z, pos.Y + 0.5f, 0.20f);
            float postGroundRefY = postCenter.Hit ? postCenter.SurfaceY : (pos.Y - rideH);
            if (!ws.IsScrambleClimbing)
            {
                if ((pos.Y - rideH) > postCenter.SurfaceY + 0.65f)
                {
                    ws.Grounded = false;
                    ws.IsAirborne = true;
                }
            }

            // 1. Update each leg sole: lock planted feet (zero skate, crater-safe Y track), advance & complete swings
            Span<bool> wasPlantedBefore = stackalloc bool[4];
            Span<bool> landedThisTick = stackalloc bool[4];
            Span<float> prevSwingElapsed = stackalloc float[4];
            Span<Vector3> soleAtStart = stackalloc Vector3[4];
            bool stanceUrgent = false;
            bool stanceCritical = false;
            bool stanceImminentSlip = false;
            Quaternion qApprox = Quaternion.Normalize(qYaw * Quaternion.CreateFromYawPitchRoll(0f, ws.LeanPitch, ws.LeanRoll));
            Vector3 pelvisApprox = Vector3.Transform(ws.PelvisOffset, qYaw);
            for (int i = 0; i < n; i++)
            {
                soleAtStart[i] = ws.FootSole[i];
                wasPlantedBefore[i] = ws.Planted[i] && !ws.IsSwinging[i];
                if (wasPlantedBefore[i] && ws.Grounded)
                {
                    var legI = ws.Geom.Legs[i];
                    Quaternion qNextApprox = Quaternion.Normalize(qYaw * Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawRate * safeDt));
                    Vector3 hipI = pos + pelvisApprox + Vector3.Transform(legI.HipInCom * ws.GeomScale, qApprox);
                    Vector3 hipNextI = pos + horizVel * safeDt + Vector3.Transform(ws.PelvisOffset, qNextApprox) + Vector3.Transform(legI.HipInCom * ws.GeomScale, qNextApprox);
                    Vector3 ankI = ws.FootSole[i] + ws.FootNormal[i] * (legI.AnkleH * ws.GeomScale);
                    float maxRI = legI.MaxLegReach * ws.GeomScale;
                    float dNow = (ankI - hipI).Length();
                    float dNext = (ankI - hipNextI).Length();
                    bool isStretching = (curHSpeed < 0.4f && MathF.Abs(yawRate) < 0.2f) || dNext >= dNow - 0.005f;
                    bool arachnidTurnOrRevPost = ws.Geom.IsArachnidUp &&
                                                 (MathF.Abs(yawRate) > 0.12f || Vector3.Dot(horizVel, Vector3.Transform(Vector3.UnitZ, qYaw)) < -0.5f);
                    float arachMinUrg = arachnidTurnOrRevPost ? 0.66f : 0.42f;
                    bool arachnidTuckedUrg = ws.Geom.IsArachnidUp &&
                                             (Vector2.Distance(new Vector2(ws.FootSole[i].X, ws.FootSole[i].Z), new Vector2(hipI.X, hipI.Z)) < arachMinUrg * ws.GeomScale ||
                                              Vector2.Distance(new Vector2(ws.FootSole[i].X, ws.FootSole[i].Z), new Vector2(hipNextI.X, hipNextI.Z)) < (arachMinUrg - 0.05f) * ws.GeomScale);
                    bool flatStraightPost = ws.GroundNormal.Y > 0.99f && MathF.Abs(yawRate) < 0.08f && curHSpeed <= 15.5f;
                    bool flatStraightQuad = n >= 4 && ws.GroundNormal.Y > 0.99f && MathF.Abs(yawRate) < 0.08f;
                    float urgNowFrac = flatStraightPost ? 0.955f : (flatStraightQuad ? 0.935f : (curHSpeed <= 16.5f ? 0.910f : 0.890f));
                    float urgNextFrac = flatStraightPost ? 0.980f : (flatStraightQuad ? 0.960f : (curHSpeed <= 16.5f ? 0.935f : 0.915f));
                    float nonStretchUrg = (flatStraightPost || flatStraightQuad) ? 0.968f : 0.935f;
                    float nonStretchCrit = (flatStraightPost || flatStraightQuad) ? 0.978f : 0.940f;
                    if ((isStretching && (dNow >= maxRI * urgNowFrac || dNext >= maxRI * urgNextFrac)) || dNow >= maxRI * nonStretchUrg || arachnidTuckedUrg)
                    {
                        stanceUrgent = true;
                    }
                    if (dNow >= maxRI * nonStretchCrit || (isStretching && dNext >= maxRI * (flatStraightPost ? 0.985f : (flatStraightQuad ? 0.968f : 0.950f))) || arachnidTuckedUrg)
                    {
                        stanceCritical = true;
                    }
                    float slipNowFrac = (flatStraightPost || flatStraightQuad) ? 0.980f : 0.955f;
                    float slipNextFrac = (flatStraightPost || flatStraightQuad) ? 0.988f : 0.965f;
                    if (dNow >= maxRI * slipNowFrac || (isStretching && dNext >= maxRI * slipNextFrac))
                    {
                        stanceImminentSlip = true;
                    }
                }
            }
            int swingingCount = 0;
            for (int i = 0; i < n; i++)
            {
                if (ws.IsSwinging[i]) swingingCount++;
            }
            float refLoadN = WalkerState.ComputeRefLoadN(mass, n);
            for (int i = 0; i < n; i++)
            {
                var leg = ws.Geom.Legs[i];
                if (!ws.Grounded)
                {
                    // Airborne hanging legs: follow rest-foot at rideH below CoM, clamped above ground and within reach
                    Vector3 restLocal = new(leg.RestFootXZ.X * ws.GeomScale, 0f, leg.RestFootXZ.Y * ws.GeomScale);
                    Vector3 restWorld = pos + Vector3.Transform(restLocal, qYaw);
                    float hangY = pos.Y - rideH;
                    var under = SampleGroundAt(terrain, gaitWorld, restWorld.X, restWorld.Z, pos.Y + 0.5f, 0.14f);
                    if (under.FromStaticBoxOrMesh && (under.SurfaceY - hangY) > WalkerState.MaxStepUpM + 0.15f)
                    {
                        under = SampleGroundAt(terrain, null, restWorld.X, restWorld.Z, pos.Y + 0.5f, 0.14f);
                    }
                    Vector3 hangSole = new(restWorld.X, MathF.Max(under.SurfaceY + 0.03f * ws.GeomScale, hangY), restWorld.Z);
                    Vector3 delta = hangSole - ws.FootSole[i];
                    float maxAirStep = MathF.Max(0.45f, (MathF.Abs(vel.Y) + curHSpeed) * MathF.Max(safeDt, 1f / 60f) + 0.35f);
                    float dLen = delta.Length();
                    ws.FootSole[i] = dLen > maxAirStep ? ws.FootSole[i] + delta * (maxAirStep / dLen) : hangSole;
                    ws.FootNormal[i] = under.Normal;
                    ws.Planted[i] = false;
                    ws.IsSwinging[i] = false;
                    ws.LoadG[i] = 0f;
                    continue;
                }

                if (ws.IsSwinging[i])
                {
                    bool firstSwingTick = ws.SwingElapsed[i] <= 1e-6f;
                    ws.SwingElapsed[i] += safeDt;
                    float dur = MathF.Max(0.050f, ws.SwingDuration[i]);
                    float uSwing = Math.Clamp(ws.SwingElapsed[i] / dur, 0f, 1f);

                    // If a planted stance leg is approaching full extension AND this swinging leg is past mid-swing
                    // (or a planted stance leg is critically about to exceed maxReach right now), plant right along the arc.
                    bool straightFwdSwing = Vector3.Dot(horizVel, Vector3.Transform(Vector3.UnitZ, qYaw)) > 1.0f && MathF.Abs(yawRate) < 0.10f;
                    bool flatStraightSwing = straightFwdSwing && ws.GroundNormal.Y > 0.99f;
                    float earlyMinU = stanceImminentSlip
                        ? 0.15f
                        : (n >= 4
                            ? (stanceCritical ? (flatStraightSwing ? 0.45f : 0.18f) : (flatStraightSwing ? 0.72f : 0.56f))
                            : (stanceCritical ? (flatStraightSwing ? 0.25f : 0.16f) : (flatStraightSwing ? 0.55f : 0.44f)));
                    float minEarlySwingSec = curHSpeed > 20f ? 0.042f : 0.06f;
                    bool earlyPlantHere = !firstSwingTick && ws.SwingElapsed[i] >= minEarlySwingSec &&
                                          (stanceUrgent || stanceCritical || stanceImminentSlip) && uSwing >= earlyMinU && uSwing < 1f;
                    bool earlyPlantCustom = false;
                    Vector3 earlyLandPos = default;
                    if (earlyPlantHere)
                    {
                        float sEarly = uSwing * uSwing * (3f - 2f * uSwing);
                        float ex = ws.SwingStartSole[i].X + (ws.SwingTargetSole[i].X - ws.SwingStartSole[i].X) * sEarly;
                        float ez = ws.SwingStartSole[i].Z + (ws.SwingTargetSole[i].Z - ws.SwingStartSole[i].Z) * sEarly;
                        var eHit = SampleGroundAt(terrain, gaitWorld, ex, ez, pos.Y + 0.75f, 0.14f);
                        Vector3 eHip = pos + pelvisApprox + Vector3.Transform(leg.HipInCom * ws.GeomScale, qApprox);
                        if (!eHit.Hit || (new Vector3(ex, eHit.SurfaceY, ez) + eHit.Normal * (leg.AnkleH * ws.GeomScale) - eHip).Length() > leg.MaxLegReach * ws.GeomScale * 0.98f)
                        {
                            if (stanceImminentSlip && uSwing >= 0.35f)
                            {
                                Vector3 candE = new(ex, eHit.Hit ? eHit.SurfaceY : pos.Y - rideH, ez);
                                if (ClampSoleToReach(eHip, leg.AnkleH * ws.GeomScale, leg.MaxLegReach * ws.GeomScale * 0.96f, pos, terrain, gaitWorld, pos.Y + 0.75f, ref candE, out Vector3 candENorm) &&
                                    (candE + candENorm * (leg.AnkleH * ws.GeomScale) - eHip).Length() <= leg.MaxLegReach * ws.GeomScale * 0.98f &&
                                    Vector3.Distance(candE, soleAtStart[i]) <= 1.48f)
                                {
                                    earlyPlantCustom = true;
                                    earlyLandPos = candE;
                                }
                                else
                                {
                                    var tHit = SampleGroundAt(terrain, gaitWorld, ws.SwingTargetSole[i].X, ws.SwingTargetSole[i].Z, pos.Y + 0.75f, 0.14f);
                                    Vector3 tSoleE = new(ws.SwingTargetSole[i].X, tHit.SurfaceY, ws.SwingTargetSole[i].Z);
                                    if (tHit.Hit &&
                                        (tSoleE + tHit.Normal * (leg.AnkleH * ws.GeomScale) - eHip).Length() <= leg.MaxLegReach * ws.GeomScale * 0.98f &&
                                        Vector3.Distance(tSoleE, soleAtStart[i]) <= 1.48f)
                                    {
                                        earlyPlantCustom = true;
                                        earlyLandPos = tSoleE;
                                    }
                                    else
                                    {
                                        earlyPlantHere = false;
                                    }
                                }
                            }
                            else
                            {
                                // Mid-swing point is over an unreachable cliff/drop; finish swing to SwingTargetSole instead
                                earlyPlantHere = false;
                            }
                        }
                    }
                    bool swingBudgetExhausted = ws.SwingElapsed[i] >= 0.30f;
                    if (earlyPlantHere || uSwing >= 1f || swingBudgetExhausted || (safeDt == 0f && ws.Phase[i] >= 0.9999f))
                    {
                        float landX, landZ;
                        if (earlyPlantCustom)
                        {
                            landX = earlyLandPos.X;
                            landZ = earlyLandPos.Z;
                        }
                        else if (earlyPlantHere)
                        {
                            float sEarly = uSwing * uSwing * (3f - 2f * uSwing);
                            landX = ws.SwingStartSole[i].X + (ws.SwingTargetSole[i].X - ws.SwingStartSole[i].X) * sEarly;
                            landZ = ws.SwingStartSole[i].Z + (ws.SwingTargetSole[i].Z - ws.SwingStartSole[i].Z) * sEarly;
                        }
                        else
                        {
                            landX = ws.SwingTargetSole[i].X;
                            landZ = ws.SwingTargetSole[i].Z;
                        }
                        Vector3 hipApprox = pos + Vector3.Transform(ws.PelvisOffset, qYaw) + Vector3.Transform(leg.HipInCom * ws.GeomScale, qYaw);
                        // Ensure arachnid touchdowns (including early plants) never land tucked under the hip
                        if (ws.Geom.IsArachnidUp)
                        {
                            float minArachRad = 0.62f * ws.GeomScale;
                            float arx = landX - hipApprox.X;
                            float arz = landZ - hipApprox.Z;
                            float arSq = arx * arx + arz * arz;
                            if (arSq < minArachRad * minArachRad)
                            {
                                Vector3 restOut = Vector3.Transform(new Vector3(leg.RestFootXZ.X * ws.GeomScale, 0f, leg.RestFootXZ.Y * ws.GeomScale), qYaw);
                                Vector3 outDir = arSq > 1e-4f
                                    ? new Vector3(arx, 0f, arz) / MathF.Sqrt(arSq)
                                    : Vector3.Normalize(new Vector3(pos.X + restOut.X - hipApprox.X, 0f, pos.Z + restOut.Z - hipApprox.Z));
                                landX = hipApprox.X + outDir.X * minArachRad;
                                landZ = hipApprox.Z + outDir.Z * minArachRad;
                            }
                        }
                        // Bound touchdown tick displacement so fast walkers never exceed maxAllowedTickDelta
                        float maxTdMove = MathF.Max(0.50f, (grid.Spec.MaxSpeed + MathF.Max(grid.Spec.HalfWidth, grid.Spec.HalfLength) * grid.Spec.BaseTurnRate * 0.5f) * MathF.Max(safeDt, 1f / 60f) * 2.60f);
                        float dxTd = landX - ws.FootSole[i].X;
                        float dzTd = landZ - ws.FootSole[i].Z;
                        float tdDist = MathF.Sqrt(dxTd * dxTd + dzTd * dzTd);
                        if (tdDist > maxTdMove && tdDist > 1e-4f)
                        {
                            landX = ws.FootSole[i].X + dxTd * (maxTdMove / tdDist);
                            landZ = ws.FootSole[i].Z + dzTd * (maxTdMove / tdDist);
                        }
                        // Touchdown! Lock directly to ground surface (ignore sheer tall obstacles/boulders > MaxStepUpM above ground plane)
                        var tdHit = SampleGroundAt(terrain, gaitWorld, landX, landZ, pos.Y + 0.75f, 0.14f);
                        if (tdHit.FromStaticBoxOrMesh && (tdHit.SurfaceY - postGroundRefY) > WalkerState.MaxStepUpM + 0.05f)
                        {
                            tdHit = SampleGroundAt(terrain, null, landX, landZ, pos.Y + 0.75f, 0.14f);
                        }
                        float tdY = tdHit.FromStaticBoxOrMesh
                            ? Math.Clamp(tdHit.SurfaceY, ws.FootSole[i].Y - 1.0f, ws.FootSole[i].Y + 1.0f)
                            : tdHit.SurfaceY;
                        // If a touchdown candidate is still > 1.35m above/below current sole within swing budget,
                        // keep descending smoothly along swing trajectory instead of teleporting in 1 tick.
                        int minSupTd = ComputeMinSupport(n);
                        if (!tdHit.FromStaticBoxOrMesh &&
                            MathF.Abs(ws.FootSole[i].Y - tdY) > 1.35f &&
                            ws.SwingElapsed[i] < 0.24f &&
                            CountOtherPlantedSupport(ws, i) >= minSupTd)
                        {
                            float stepY = Math.Clamp(tdY - ws.FootSole[i].Y, -0.95f, 0.95f);
                            float dxD = landX - ws.FootSole[i].X;
                            float dzD = landZ - ws.FootSole[i].Z;
                            float hDist = MathF.Sqrt(dxD * dxD + dzD * dzD);
                            float maxH = 0.75f;
                            float nx = hDist > maxH ? ws.FootSole[i].X + dxD * (maxH / hDist) : landX;
                            float nz = hDist > maxH ? ws.FootSole[i].Z + dzD * (maxH / hDist) : landZ;
                            ws.FootSole[i] = new Vector3(nx, ws.FootSole[i].Y + stepY, nz);
                            ws.FootNormal[i] = tdHit.Normal;
                            ws.Planted[i] = false;
                            ws.IsSwinging[i] = true;
                            ws.LoadG[i] = 0f;
                            continue;
                        }
                        Vector3 tdSole = new(landX, tdY, landZ);
                        Vector3 tdNormal = tdHit.Normal;
                        float maxR = leg.MaxLegReach * ws.GeomScale * 0.97f;
                        if ((tdSole + tdNormal * (leg.AnkleH * ws.GeomScale) - hipApprox).Length() > maxR)
                        {
                            if (ClampSoleToReach(hipApprox, leg.AnkleH * ws.GeomScale, maxR, pos, terrain, gaitWorld, pos.Y + 0.65f, ref tdSole, out Vector3 tdClampedN))
                            {
                                tdNormal = tdClampedN;
                            }
                        }
                        if (!tdHit.FromStaticBoxOrMesh)
                        {
                            float exactTerrY = terrain.SampleHeight(tdSole.X, tdSole.Z);
                            if (MathF.Abs(tdSole.Y - exactTerrY) <= 0.25f)
                            {
                                tdSole.Y = exactTerrY;
                            }
                            else if (MathF.Abs(tdSole.Y - exactTerrY) > 0.90f)
                            {
                                // Pull inward toward hipApprox along terrain so touchdown lands squarely on terrain (C1 touchdown)
                                for (int step = 1; step <= 8; step++)
                                {
                                    float frac = step * 0.125f;
                                    float cx = tdSole.X + (hipApprox.X - tdSole.X) * frac;
                                    float cz = tdSole.Z + (hipApprox.Z - tdSole.Z) * frac;
                                    float cy = terrain.SampleHeight(cx, cz);
                                    Vector3 cand = new(cx, cy, cz);
                                    if ((cand + tdNormal * (leg.AnkleH * ws.GeomScale) - hipApprox).Length() <= maxR * 1.02f &&
                                        Vector3.Distance(cand, soleAtStart[i]) <= 1.48f)
                                    {
                                        tdSole = cand;
                                        break;
                                    }
                                }
                            }
                        }
                        if (!tdHit.FromStaticBoxOrMesh &&
                            MathF.Abs(tdSole.Y - terrain.SampleHeight(tdSole.X, tdSole.Z)) > 0.055f)
                        {
                            int otherPlTd = CountOtherPlantedSupport(ws, i);
                            if (uSwing < 1f && ws.SwingElapsed[i] < 0.24f && otherPlTd >= minSupTd)
                            {
                                Vector3 targetTerrSole = new(tdSole.X, terrain.SampleHeight(tdSole.X, tdSole.Z), tdSole.Z);
                                Vector3 deferD = targetTerrSole - ws.FootSole[i];
                                float deferLen = deferD.Length();
                                ws.FootSole[i] = deferLen > 0.75f ? ws.FootSole[i] + deferD * (0.75f / deferLen) : targetTerrSole;
                                ws.FootNormal[i] = tdNormal;
                                ws.Planted[i] = false;
                                ws.IsSwinging[i] = true;
                                ws.LoadG[i] = 0f;
                                continue;
                            }
                            // Pull inward along terrain (bounded by maxTdSnapDisp) so touchdown lands squarely on terrain
                            float maxTdSnapDisp = MathF.Max(1.38f, maxTdMove * 1.15f);
                            bool snappedCenter = false;
                            for (int step = 1; step <= 8 && !snappedCenter; step++)
                            {
                                float frac = step * 0.125f;
                                float cx = tdSole.X + (hipApprox.X - tdSole.X) * frac;
                                float cz = tdSole.Z + (hipApprox.Z - tdSole.Z) * frac;
                                float cy = terrain.SampleHeight(cx, cz);
                                Vector3 cand = new(cx, cy, cz);
                                if ((cand + tdNormal * (leg.AnkleH * ws.GeomScale) - hipApprox).Length() <= maxR * 1.02f &&
                                    Vector3.Distance(cand, soleAtStart[i]) <= maxTdSnapDisp)
                                {
                                    tdSole = cand;
                                    snappedCenter = true;
                                }
                            }
                            for (int step = 1; step <= 8 && !snappedCenter; step++)
                            {
                                float frac = step * 0.125f;
                                float cx = tdSole.X + (pos.X - tdSole.X) * frac;
                                float cz = tdSole.Z + (pos.Z - tdSole.Z) * frac;
                                float cy = terrain.SampleHeight(cx, cz);
                                Vector3 cand = new(cx, cy, cz);
                                if ((cand + tdNormal * (leg.AnkleH * ws.GeomScale) - hipApprox).Length() <= maxR * 1.02f &&
                                    Vector3.Distance(cand, soleAtStart[i]) <= maxTdSnapDisp)
                                {
                                    tdSole = cand;
                                    snappedCenter = true;
                                }
                            }
                            for (int step = 1; step <= 8 && !snappedCenter; step++)
                            {
                                float frac = step * 0.125f;
                                float cx = hipApprox.X + (pos.X - hipApprox.X) * frac;
                                float cz = hipApprox.Z + (pos.Z - hipApprox.Z) * frac;
                                float cy = terrain.SampleHeight(cx, cz);
                                Vector3 cand = new(cx, cy, cz);
                                if ((cand + tdNormal * (leg.AnkleH * ws.GeomScale) - hipApprox).Length() <= maxR * 1.02f &&
                                    Vector3.Distance(cand, soleAtStart[i]) <= maxTdSnapDisp)
                                {
                                    tdSole = cand;
                                    snappedCenter = true;
                                }
                            }
                            for (int step = 1; step <= 12 && !snappedCenter; step++)
                            {
                                float frac = step / 12f;
                                float cx = soleAtStart[i].X + (hipApprox.X - soleAtStart[i].X) * frac;
                                float cz = soleAtStart[i].Z + (hipApprox.Z - soleAtStart[i].Z) * frac;
                                float cy = terrain.SampleHeight(cx, cz);
                                Vector3 cand = new(cx, cy, cz);
                                if ((cand + tdNormal * (leg.AnkleH * ws.GeomScale) - hipApprox).Length() <= maxR * 1.02f &&
                                    Vector3.Distance(cand, soleAtStart[i]) <= maxTdSnapDisp)
                                {
                                    tdSole = cand;
                                    snappedCenter = true;
                                }
                            }
                            if (!snappedCenter)
                            {
                                // Never leave a grounded touchdown planted mid-air off terrain, while respecting 1-tick displacement bound
                                Vector3 targetAnchor = new(hipApprox.X, terrain.SampleHeight(hipApprox.X, hipApprox.Z), hipApprox.Z);
                                if ((targetAnchor + tdNormal * (leg.AnkleH * ws.GeomScale) - hipApprox).Length() > maxR * 1.04f)
                                {
                                    targetAnchor = new Vector3(pos.X, terrain.SampleHeight(pos.X, pos.Z), pos.Z);
                                }
                                if (Vector3.Distance(targetAnchor, soleAtStart[i]) <= 1.52f)
                                {
                                    tdSole = targetAnchor;
                                }
                                else
                                {
                                    bool foundStep = false;
                                    for (int step = 8; step >= 1 && !foundStep; step--)
                                    {
                                        float frac = step / 8f;
                                        float cx = soleAtStart[i].X + (targetAnchor.X - soleAtStart[i].X) * frac;
                                        float cz = soleAtStart[i].Z + (targetAnchor.Z - soleAtStart[i].Z) * frac;
                                        float cy = terrain.SampleHeight(cx, cz);
                                        Vector3 cand = new(cx, cy, cz);
                                        if (Vector3.Distance(cand, soleAtStart[i]) <= 1.52f &&
                                            (cand + tdNormal * (leg.AnkleH * ws.GeomScale) - hipApprox).Length() <= maxR * 1.04f)
                                        {
                                            tdSole = cand;
                                            foundStep = true;
                                        }
                                    }
                                    if (!foundStep)
                                    {
                                        Vector3 dir = targetAnchor - soleAtStart[i];
                                        float dLen = dir.Length();
                                        if (dLen > 1.52f && dLen > 1e-4f)
                                        {
                                            Vector3 capped = soleAtStart[i] + dir * (1.52f / dLen);
                                            tdSole = new Vector3(capped.X, terrain.SampleHeight(capped.X, capped.Z), capped.Z);
                                        }
                                        else
                                        {
                                            tdSole = targetAnchor;
                                        }
                                    }
                                }
                            }
                        }
                        if (!tdHit.FromStaticBoxOrMesh && Vector3.Distance(tdSole, soleAtStart[i]) > 1.52f)
                        {
                            Vector3 tdDisp = tdSole - soleAtStart[i];
                            float tdDispLen = tdDisp.Length();
                            Vector3 capTarget = soleAtStart[i] + tdDisp * (1.52f / tdDispLen);
                            Vector3 terrCap = new(capTarget.X, terrain.SampleHeight(capTarget.X, capTarget.Z), capTarget.Z);
                            if (Vector3.Distance(terrCap, soleAtStart[i]) <= 1.56f &&
                                (terrCap + tdNormal * (leg.AnkleH * ws.GeomScale) - hipApprox).Length() <= maxR * 1.04f)
                            {
                                tdSole = terrCap;
                            }
                            else
                            {
                                for (int step = 6; step >= 1; step--)
                                {
                                    float frac = step / 6f;
                                    float cx = soleAtStart[i].X + (tdSole.X - soleAtStart[i].X) * frac;
                                    float cz = soleAtStart[i].Z + (tdSole.Z - soleAtStart[i].Z) * frac;
                                    Vector3 kCand = new(cx, terrain.SampleHeight(cx, cz), cz);
                                    if (Vector3.Distance(kCand, soleAtStart[i]) <= 1.54f &&
                                        (kCand + tdNormal * (leg.AnkleH * ws.GeomScale) - hipApprox).Length() <= maxR * 1.04f)
                                    {
                                        tdSole = kCand;
                                        break;
                                    }
                                }
                            }
                        }
                        ws.FootSole[i] = tdSole;
                        ws.FootNormal[i] = tdNormal;
                        ws.Planted[i] = true;
                        ws.IsSwinging[i] = false;
                        prevSwingElapsed[i] = ws.SwingElapsed[i];
                        ws.SwingElapsed[i] = 0f;
                        ws.Phase[i] = 0f;
                        landedThisTick[i] = true;
                        float tdForce = mass * WalkerState.ArenaGravity / MathF.Max(1, n);
                        ws.LastFootForceY[i] = tdForce;
                        ws.LoadG[i] = Math.Clamp(tdForce / refLoadN, 0f, 5.1f);
                        // Heel-strike pelvis compression impulse
                        ws.CompressionVelY = Math.Clamp(ws.CompressionVelY - Math.Clamp(0.45f + 0.03f * curHSpeed, 0.35f, 1.35f), -4.5f, 0f);
                        // Release pending pivot once swing foot touches down
                        if (ws.HasPendingPivot)
                        {
                            ws.HasPendingPivot = false;
                            ws.PivotLegIdx = -1;
                        }
                    }
                    else
                    {
                        // Smooth C1 swing trajectory with ComputeSwingEnvelope / ComputeSwingArcFactor
                        float sCurve = 0.35f * uSwing + 0.65f * (uSwing * uSwing * (3f - 2f * uSwing));
                        float sx = ws.SwingStartSole[i].X + (ws.SwingTargetSole[i].X - ws.SwingStartSole[i].X) * sCurve;
                        float sz = ws.SwingStartSole[i].Z + (ws.SwingTargetSole[i].Z - ws.SwingStartSole[i].Z) * sCurve;
                        float baseLineY = ws.SwingStartSole[i].Y + (ws.SwingTargetSole[i].Y - ws.SwingStartSole[i].Y) * sCurve;

                        float env = ComputeSwingEnvelope(uSwing);
                        float arc = ComputeSwingArcFactor(env);
                        float arcH = MathF.Min(0.95f, ws.Geom.SwingArcHeight * ws.GeomScale * Math.Clamp(0.55f + 0.45f * (curHSpeed / MathF.Max(4f, grid.Spec.MaxSpeed)), 0.55f, 1.15f)) *
                                     Math.Clamp(dur / 0.16f, 0.42f, 1.0f);
                        float liftHeight = firstSwingTick
                            ? MathF.Min(arcH * arc, 0.032f * MathF.Max(1f, ws.GeomScale))
                            : arcH * arc;
                        var under = SampleGroundAt(terrain, gaitWorld, sx, sz, pos.Y + 0.75f, 0.12f);
                        if (under.FromStaticBoxOrMesh && (under.SurfaceY - (pos.Y - rideH)) > WalkerState.MaxStepUpM + 0.15f)
                        {
                            under = SampleGroundAt(terrain, null, sx, sz, pos.Y + 0.75f, 0.12f);
                        }
                        float sy = firstSwingTick
                            ? under.SurfaceY + MathF.Min(liftHeight, 0.025f * MathF.Max(1f, ws.GeomScale))
                            : baseLineY + liftHeight;
                        if (!firstSwingTick && uSwing > 0.60f)
                        {
                            float approachFrac = (uSwing - 0.60f) / 0.40f;
                            float targetEndY = under.SurfaceY + liftHeight;
                            sy += (targetEndY - sy) * (approachFrac * approachFrac);
                        }
                        float minClearY = under.SurfaceY + 0.03f * ws.GeomScale * env;
                        if (!firstSwingTick && sy < minClearY)
                        {
                            sy = minClearY;
                        }
                        Vector3 nextSwingSole = new(sx, sy, sz);
                        // Bound single-tick swing displacement for smooth liftoff and zero teleport spikes
                        Vector3 prevSwingSole = ws.FootSole[i];
                        float maxSwingTickMove = firstSwingTick
                            ? 0.22f
                            : MathF.Max(0.50f, (grid.Spec.MaxSpeed + MathF.Max(grid.Spec.HalfWidth, grid.Spec.HalfLength) * grid.Spec.BaseTurnRate * 0.5f) * MathF.Max(safeDt, 1f / 60f) * 3.0f);
                        Vector3 swingDelta = nextSwingSole - prevSwingSole;
                        float swingDeltaLen = swingDelta.Length();
                        if (swingDeltaLen > maxSwingTickMove && swingDeltaLen > 1e-4f)
                        {
                            nextSwingSole = prevSwingSole + swingDelta * (maxSwingTickMove / swingDeltaLen);
                        }
                        ws.FootSole[i] = nextSwingSole;
                        Vector3 nLerp = Vector3.Lerp(ws.SwingStartNormal[i], ws.SwingTargetNormal[i], sCurve);
                        ws.FootNormal[i] = nLerp.LengthSquared() > 1e-5f ? Vector3.Normalize(nLerp) : Vector3.UnitY;
                        ws.LoadG[i] = 0f;
                    }
                }
                else if (!ws.Planted[i])
                {
                    // Grounded legs must always be either Planted or actively Swinging (never unplanted hang H).
                    // If a leg entered PostStepWalker unplanted without swing, begin an inward recovery swing immediately.
                    float recDur = 0.16f;
                    BeginLegSwing(ws, i, pos, qYaw, horizVel, horizVel, yawRate, yawRate, rideH, MathF.Max(0f, -ws.PelvisOffset.Y), recDur, n == 2 ? 0.54f : 0.62f, terrain, gaitWorld);
                }
                else
                {
                    // Planted stance foot: strictly locked in XZ (zero skate!), track ground Y cleanly without snapping across sheer cliffs/walls
                    ws.Planted[i] = true;
                    Vector3 prevSole = ws.FootSole[i];
                    float refY = MathF.Min(pos.Y + 0.35f, prevSole.Y + 0.60f);
                    var under = SampleGroundAt(terrain, gaitWorld, prevSole.X, prevSole.Z, refY, 0.14f);
                    float nextY = Math.Clamp(under.SurfaceY, prevSole.Y - 0.24f, prevSole.Y + 0.24f);
                    ws.FootSole[i] = new Vector3(prevSole.X, nextY, prevSole.Z);
                    ws.FootNormal[i] = MathF.Abs(under.SurfaceY - prevSole.Y) > 0.24f ? ws.FootNormal[i] : under.Normal;
                }
            }

            // 2. Inertial PelvisOffset, LeanPitch, LeanRoll (bounded, zero physics tilt)
            UpdatePelvisAndLean(ws, grid, pos, qYaw, vel, horizVel, yawRate, rideH, safeDt, terrain);

            // 3. Clamp soles to 3D reach (lifting over-extended stance feet cleanly into swing when support permits, zero skate!)
            Quaternion qTotal = Quaternion.Normalize(qYaw * Quaternion.CreateFromYawPitchRoll(0f, ws.LeanPitch, ws.LeanRoll));
            Vector3 pelvisShift = Vector3.Transform(ws.PelvisOffset, qYaw);

            // Natural slope-adaptive pelvis crouch: check actual planted FootSoles AND terrain under hips so
            // downhill/uneven stance legs stay comfortably within reach without slipping or hovering,
            // while keeping genuine flat ground strictly bounded within maxFlatPelvisY (<= 0.176 * rideH).
            if (ws.Grounded && !ws.IsScrambleClimbing)
            {
                float terrComY = terrain.SampleHeight(pos.X, pos.Z);
                float minSlopeNy = MathF.Min(ws.GroundNormal.Y, terrain.SampleNormal(pos.X, pos.Z).Ny);
                float maxTerrDelta = MathF.Max(
                    MathF.Abs(terrComY - terrain.SampleHeight(pos.X + 1.0f, pos.Z)),
                    MathF.Abs(terrComY - terrain.SampleHeight(pos.X, pos.Z + 1.0f)));
                float reachFracCrouch = n == 2 ? 0.90f : 0.92f;
                float maxVertDrop = 0f;
                for (int i = 0; i < n; i++)
                {
                    var legI = ws.Geom.Legs[i];
                    Vector3 hipI = pos + pelvisShift + Vector3.Transform(legI.HipInCom * ws.GeomScale, qTotal);
                    float maxRReach = legI.MaxLegReach * ws.GeomScale * reachFracCrouch;
                    float ankleHI = legI.AnkleH * ws.GeomScale;
                    if (ws.Planted[i])
                    {
                        Vector3 ankI = ws.FootSole[i] + ws.FootNormal[i] * ankleHI;
                        maxTerrDelta = MathF.Max(maxTerrDelta, MathF.Abs(terrComY - ws.FootSole[i].Y));
                        float dxS = ankI.X - hipI.X;
                        float dzS = ankI.Z - hipI.Z;
                        float hSqS = dxS * dxS + dzS * dzS;
                        if (hSqS < maxRReach * maxRReach && hipI.Y > ankI.Y)
                        {
                            float availVert = MathF.Sqrt(maxRReach * maxRReach - hSqS);
                            float vertNeed = (hipI.Y - ankI.Y) - availVert;
                            if (vertNeed > maxVertDrop) maxVertDrop = vertNeed;
                        }
                    }
                    else
                    {
                        float terrUnderHip = terrain.SampleHeight(hipI.X, hipI.Z);
                        if (terrUnderHip >= postGroundRefY - 0.95f)
                        {
                            maxTerrDelta = MathF.Max(maxTerrDelta, MathF.Abs(terrComY - terrUnderHip));
                            if (ws.IsSwinging[i])
                            {
                                maxTerrDelta = MathF.Max(maxTerrDelta, MathF.Abs(terrComY - ws.SwingTargetSole[i].Y));
                            }
                            float vertNeed = (hipI.Y - (terrUnderHip + ankleHI)) - maxRReach;
                            if (vertNeed > maxVertDrop) maxVertDrop = vertNeed;
                        }
                    }
                }
                if (maxVertDrop > 0f)
                {
                    float maxFlatPelvisY = MathF.Min(0.80f * ws.GeomScale, 0.176f * rideH);
                    float deepCap = MathF.Min(1.18f, 0.32f * rideH);
                    float slopeSinCrouch = MathF.Sqrt(MathF.Max(0f, 1f - minSlopeNy * minSlopeNy));
                    float slopeT = Math.Clamp((slopeSinCrouch - 0.16f) / 0.14f, 0f, 1f);
                    float dropT = Math.Clamp((maxTerrDelta - 0.25f) / 0.25f, 0f, 1f);
                    float crouchT = MathF.Max(slopeT, dropT);
                    float maxSlopeCrouch = maxFlatPelvisY + (deepCap - maxFlatPelvisY) * crouchT;
                    float drop = MathF.Min(maxVertDrop, 0.75f);
                    ws.PelvisOffset = new Vector3(ws.PelvisOffset.X, MathF.Max(ws.PelvisOffset.Y - drop, -maxSlopeCrouch), ws.PelvisOffset.Z);
                    pelvisShift = Vector3.Transform(ws.PelvisOffset, qYaw);
                }
            }

            // Pre-lift any planted leg approaching maxReach (preserves Hard Support Invariant: >=1 biped, >=2 quad!).
            // Pass 0 prioritizes legs about to slip RIGHT NOW (dNow > 0.970*maxR) before Pass 1 speculative pre-lifts,
            // so a leg at 0.91*maxR can never steal the last quad swing slot from a leg at 1.02*maxR!
            if (ws.Grounded && !ws.IsScrambleClimbing)
            {
                Vector2 postComXZ = new(pos.X, pos.Z);
                Vector2 postVelXZ = new(vel.X, vel.Z);
                float liveCrouch = MathF.Max(0f, -ws.PelvisOffset.Y);
                Span<int> passOrder = stackalloc int[4];
                Span<float> passStretch = stackalloc float[4];
                for (int i = 0; i < n; i++)
                {
                    passOrder[i] = i;
                    var legS = ws.Geom.Legs[i];
                    Vector3 hipS = pos + pelvisShift + Vector3.Transform(legS.HipInCom * ws.GeomScale, qTotal);
                    Vector3 ankS = ws.FootSole[i] + ws.FootNormal[i] * (legS.AnkleH * ws.GeomScale);
                    passStretch[i] = (ankS - hipS).Length() / MathF.Max(0.25f, legS.MaxLegReach * ws.GeomScale);
                }
                for (int a = 0; a < n - 1; a++)
                {
                    for (int b = a + 1; b < n; b++)
                    {
                        if (passStretch[passOrder[b]] > passStretch[passOrder[a]])
                        {
                            (passOrder[a], passOrder[b]) = (passOrder[b], passOrder[a]);
                        }
                    }
                }
                for (int pass = 0; pass < 2; pass++)
                {
                    for (int idxOrd = 0; idxOrd < n; idxOrd++)
                    {
                        int i = passOrder[idxOrd];
                        if (!wasPlantedBefore[i] || !ws.Planted[i] || ws.IsSwinging[i]) continue;
                        var legI = ws.Geom.Legs[i];
                        Quaternion qNextYaw = Quaternion.Normalize(qYaw * Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawRate * safeDt));
                        Vector3 hipI = pos + pelvisShift + Vector3.Transform(legI.HipInCom * ws.GeomScale, qTotal);
                        Vector3 hipNextI = pos + horizVel * safeDt + Vector3.Transform(ws.PelvisOffset, qNextYaw) + Vector3.Transform(legI.HipInCom * ws.GeomScale, qNextYaw);
                        Vector3 ankI = ws.FootSole[i] + ws.FootNormal[i] * (legI.AnkleH * ws.GeomScale);
                        float maxRI = legI.MaxLegReach * ws.GeomScale;
                        float dNow = (ankI - hipI).Length();
                        float dNext = (ankI - hipNextI).Length();
                        bool isStretching = (curHSpeed < 0.4f && MathF.Abs(yawRate) < 0.2f) || dNext >= dNow - 0.005f;
                        bool arachnidTurnOrRevPre = ws.Geom.IsArachnidUp &&
                                                    (MathF.Abs(yawRate) > 0.12f || Vector3.Dot(horizVel, Vector3.Transform(Vector3.UnitZ, qYaw)) < -0.5f);
                        float arachMinPost = arachnidTurnOrRevPre ? 0.64f : 0.50f;
                        float minArachPre = MathF.Max(legI.MinLegReach * 1.32f, legI.MaxLegReach * 0.25f) * ws.GeomScale;
                        float arachRadNow = Vector2.Distance(new Vector2(ws.FootSole[i].X, ws.FootSole[i].Z), new Vector2(hipI.X, hipI.Z));
                        float arachRadNext = Vector2.Distance(new Vector2(ws.FootSole[i].X, ws.FootSole[i].Z), new Vector2(hipNextI.X, hipNextI.Z));
                        bool flatStraightPre = ws.GroundNormal.Y > 0.99f && MathF.Abs(yawRate) < 0.08f && curHSpeed <= 15.5f;
                        bool flatStraightFast = ws.GroundNormal.Y > 0.99f && MathF.Abs(yawRate) < 0.08f;
                        bool arachnidTuckedPost = ws.Geom.IsArachnidUp &&
                                                  (arachRadNow < arachMinPost * ws.GeomScale ||
                                                   arachRadNext < (arachMinPost - 0.05f) * ws.GeomScale ||
                                                   (!flatStraightFast && dNow < minArachPre));
                        float preNowFrac = n >= 4
                            ? (flatStraightFast ? 0.925f : 0.890f)
                            : (flatStraightPre ? 0.955f : (curHSpeed <= 16.5f ? 0.905f : 0.895f));
                        float preNextFrac = n >= 4
                            ? (flatStraightFast ? 0.955f : 0.920f)
                            : (flatStraightPre ? 0.980f : (curHSpeed <= 16.5f ? 0.935f : 0.925f));
                        bool urgentArachLift = ws.Geom.IsArachnidUp &&
                            (arachRadNow < 0.46f * ws.GeomScale || (!flatStraightFast && dNow < minArachPre));
                        bool urgentSlipLift = dNow > maxRI * 0.970f || (isStretching && dNext > maxRI * 0.980f) || urgentArachLift;
                        bool wantsLift = pass == 0
                            ? urgentSlipLift
                            : ((isStretching && (dNow > maxRI * preNowFrac || dNext > maxRI * preNextFrac)) || dNow > maxRI * (flatStraightPre ? 0.968f : 0.935f) || arachnidTuckedPost);
                        if (wantsLift)
                        {
                            // If the committed pivot leg itself hits reach limit while support legs are planted, release pivot so it steps instead of skating
                            if (ws.HasPendingPivot && ws.PivotLegIdx == i)
                            {
                                ws.HasPendingPivot = false;
                                ws.PivotLegIdx = -1;
                            }
                            int otherPlantedCount = 0;
                            for (int j = 0; j < n; j++)
                            {
                                if (j != i && ws.Planted[j] && !ws.IsSwinging[j])
                                {
                                    otherPlantedCount++;
                                }
                            }
                            int minSupport = ComputeMinSupport(n);
                            // If this planted leg is literally past reach RIGHT NOW (post-pelvis-update) or arachnid clearance critically tucked,
                            // land an already-progressed swinging leg (NOT one that just lifted on this very tick!) so Hard Support holds without 1-tick teleports.
                            float emgLandThresh = flatStraightFast ? 0.985f : 0.965f;
                            if (pass == 0 && (dNow > maxRI * emgLandThresh || urgentArachLift) && otherPlantedCount < minSupport)
                            {
                                int triedMask = 0;
                                for (int attempt = 0; attempt < n && otherPlantedCount < minSupport; attempt++)
                                {
                                    int bestSw = -1;
                                    float bestSwU = -1f;
                                    for (int j = 0; j < n; j++)
                                    {
                                        if (j != i && (triedMask & (1 << j)) == 0 && ws.IsSwinging[j] && !ws.LiftedInPreStep[j])
                                        {
                                            float uJ = ws.SwingElapsed[j] / MathF.Max(0.050f, ws.SwingDuration[j]);
                                            if (uJ > bestSwU) { bestSwU = uJ; bestSw = j; }
                                        }
                                    }
                                    if (bestSw < 0) break;
                                    triedMask |= 1 << bestSw;
                                    var legSw = ws.Geom.Legs[bestSw];
                                    float uSw = Math.Clamp(bestSwU, 0f, 1f);
                                    float sSw = uSw * uSw * (3f - 2f * uSw);
                                    Vector3 hipSw = pos + pelvisShift + Vector3.Transform(legSw.HipInCom * ws.GeomScale, qTotal);
                                    float lx = ws.SwingStartSole[bestSw].X + (ws.SwingTargetSole[bestSw].X - ws.SwingStartSole[bestSw].X) * sSw;
                                    float lz = ws.SwingStartSole[bestSw].Z + (ws.SwingTargetSole[bestSw].Z - ws.SwingStartSole[bestSw].Z) * sSw;
                                    float maxMoveSw = MathF.Min(1.15f, MathF.Max(0.55f, (grid.Spec.MaxSpeed + MathF.Max(grid.Spec.HalfWidth, grid.Spec.HalfLength) * grid.Spec.BaseTurnRate * 0.5f) * MathF.Max(safeDt, 1f / 60f) * 2.40f));
                                    float dxS = lx - soleAtStart[bestSw].X;
                                    float dzS = lz - soleAtStart[bestSw].Z;
                                    float dS = MathF.Sqrt(dxS * dxS + dzS * dzS);
                                    if (dS > maxMoveSw && dS > 1e-4f)
                                    {
                                        lx = soleAtStart[bestSw].X + dxS * (maxMoveSw / dS);
                                        lz = soleAtStart[bestSw].Z + dzS * (maxMoveSw / dS);
                                    }
                                    var swHit = SampleGroundAt(terrain, gaitWorld, lx, lz, pos.Y + 0.75f, 0.14f);
                                    if (swHit.FromStaticBoxOrMesh && (swHit.SurfaceY - postGroundRefY) > WalkerState.MaxStepUpM + 0.05f)
                                    {
                                        swHit = SampleGroundAt(terrain, null, lx, lz, pos.Y + 0.75f, 0.14f);
                                    }
                                    Vector3 swSole = new(lx, swHit.SurfaceY, lz);
                                    Vector3 swNorm = swHit.Normal;
                                    float maxRSw = legSw.MaxLegReach * ws.GeomScale * 0.97f;
                                    if ((swSole + swNorm * (legSw.AnkleH * ws.GeomScale) - hipSw).Length() > maxRSw)
                                    {
                                        if (ClampSoleToReach(hipSw, legSw.AnkleH * ws.GeomScale, maxRSw, pos, terrain, gaitWorld, pos.Y + 0.65f, ref swSole, out Vector3 swClN))
                                        {
                                            swNorm = swClN;
                                        }
                                    }
                                    if (!swHit.FromStaticBoxOrMesh)
                                    {
                                        float swTerrY = terrain.SampleHeight(swSole.X, swSole.Z);
                                        if (MathF.Abs(swSole.Y - swTerrY) > 0.045f)
                                        {
                                            bool foundSw = false;
                                            for (int step = 1; step <= 8 && !foundSw; step++)
                                            {
                                                float frac = step * 0.125f;
                                                float cx = swSole.X + (hipSw.X - swSole.X) * frac;
                                                float cz = swSole.Z + (hipSw.Z - swSole.Z) * frac;
                                                float cy = terrain.SampleHeight(cx, cz);
                                                Vector3 cand = new(cx, cy, cz);
                                                if ((cand + swNorm * (legSw.AnkleH * ws.GeomScale) - hipSw).Length() <= legSw.MaxLegReach * ws.GeomScale * 0.99f &&
                                                    Vector3.Distance(cand, soleAtStart[bestSw]) <= 1.48f)
                                                {
                                                    swSole = cand;
                                                    foundSw = true;
                                                }
                                            }
                                            for (int step = 1; step <= 8 && !foundSw; step++)
                                            {
                                                float frac = step * 0.125f;
                                                float cx = swSole.X + (pos.X - swSole.X) * frac;
                                                float cz = swSole.Z + (pos.Z - swSole.Z) * frac;
                                                float cy = terrain.SampleHeight(cx, cz);
                                                Vector3 cand = new(cx, cy, cz);
                                                if ((cand + swNorm * (legSw.AnkleH * ws.GeomScale) - hipSw).Length() <= legSw.MaxLegReach * ws.GeomScale * 0.99f &&
                                                    Vector3.Distance(cand, soleAtStart[bestSw]) <= 1.48f)
                                                {
                                                    swSole = cand;
                                                    foundSw = true;
                                                }
                                            }
                                        }
                                    }
                                    bool swOnGround = swHit.FromStaticBoxOrMesh || MathF.Abs(swSole.Y - terrain.SampleHeight(swSole.X, swSole.Z)) <= 0.055f;
                                    if (swOnGround &&
                                        (swSole + swNorm * (legSw.AnkleH * ws.GeomScale) - hipSw).Length() <= legSw.MaxLegReach * ws.GeomScale * 1.01f &&
                                        Vector3.Distance(swSole, soleAtStart[bestSw]) <= 1.48f)
                                    {
                                        ws.FootSole[bestSw] = swSole;
                                        ws.FootNormal[bestSw] = swNorm;
                                        ws.Planted[bestSw] = true;
                                        ws.IsSwinging[bestSw] = false;
                                        prevSwingElapsed[bestSw] = ws.SwingElapsed[bestSw];
                                        ws.SwingElapsed[bestSw] = 0f;
                                        ws.Phase[bestSw] = 0f;
                                        landedThisTick[bestSw] = true;
                                        float tdF = mass * WalkerState.ArenaGravity / MathF.Max(1, n);
                                        ws.LastFootForceY[bestSw] = tdF;
                                        ws.LoadG[bestSw] = Math.Clamp(tdF / refLoadN, 0f, 5.1f);
                                        otherPlantedCount++;
                                    }
                                }
                            }
                            bool blockSecondSteepSwing = pass == 0 && n >= 4 && ws.GroundNormal.Y < 0.94f &&
                                                         otherPlantedCount == minSupport && dNow <= maxRI * 0.978f && dNext <= maxRI * 0.986f;
                            int reqSupport = (pass == 1 && n >= 4 && !flatStraightFast && !arachnidTuckedPost) ? (minSupport + 1) : minSupport;
                            if (otherPlantedCount >= reqSupport && !blockSecondSteepSwing)
                            {
                                float duty = n == 2 ? 0.54f : 0.62f;
                                float maxEmgDur = n >= 4 ? 0.28f : 0.25f;
                                float emergencyDur = Math.Clamp(ws.SwingDuration[i], 0.055f, maxEmgDur);
                                float minSafeEmgDur = float.PositiveInfinity;
                                for (int j = 0; j < n; j++)
                                {
                                    if (j == i || !ws.Planted[j] || ws.IsSwinging[j]) continue;
                                    float hcJ = ComputeUsableHalfChord(ws, j, rideH, liveCrouch);
                                    Vector3 hipOffJ = Vector3.Transform(ws.Geom.Legs[j].HipInCom * ws.GeomScale, qTotal);
                                    Vector3 hipJ = pos + pelvisShift + hipOffJ;
                                    Vector3 hipVelJ = horizVel + new Vector3(yawRate * hipOffJ.Z, 0f, -yawRate * hipOffJ.X);
                                    float hipSpdJ = hipVelJ.Length();
                                    if (hipSpdJ > 0.35f)
                                    {
                                        Vector3 hDirJ = hipVelJ / hipSpdJ;
                                        float remJ = MathF.Max(0.08f, hcJ + Vector3.Dot(ws.FootSole[j] - hipJ, hDirJ) - hipSpdJ * (2.2f * safeDt));
                                        float durJ = remJ / hipSpdJ;
                                        if (durJ < minSafeEmgDur) minSafeEmgDur = durJ;
                                    }
                                }
                                if (float.IsFinite(minSafeEmgDur))
                                {
                                    float minEmgBound = curHSpeed > 18f
                                        ? Math.Clamp((ComputeUsableHalfChord(ws, i, rideH, liveCrouch) * 1.15f) / curHSpeed, 0.062f, (flatStraightFast && n >= 4) ? 0.165f : 0.10f)
                                        : ((flatStraightFast && n >= 4) ? 0.165f : 0.10f);
                                    emergencyDur = MathF.Min(emergencyDur, Math.Clamp(minSafeEmgDur, minEmgBound, maxEmgDur));
                                }
                                BeginLegSwing(ws, i, pos, qYaw, horizVel, horizVel, yawRate, yawRate, rideH, liveCrouch, emergencyDur, duty, terrain, gaitWorld);
                            }
                        }
                    }
                }
            }

            for (int i = 0; i < n; i++)
            {
                var leg = ws.Geom.Legs[i];
                Vector3 hipWorld = pos + pelvisShift + Vector3.Transform(leg.HipInCom * ws.GeomScale, qTotal);
                Vector3 soleBefore = ws.FootSole[i];
                Vector3 sole = soleBefore;
                float maxReach = leg.MaxLegReach * ws.GeomScale * 0.985f;
                float ankleH = leg.AnkleH * ws.GeomScale;
                float clampRefY = MathF.Min(pos.Y + 0.45f, soleBefore.Y + 0.70f);

                Vector3 ankBefore = soleBefore + ws.FootNormal[i] * ankleH;
                Vector3 deltaBefore = ankBefore - hipWorld;
                float distBefore = deltaBefore.Length();
                bool alreadyWithinReach = distBefore <= maxReach;
                bool justLanded = !ws.WasGrounded && ws.Grounded;
                if (wasPlantedBefore[i] && !justLanded && ws.Planted[i])
                {
                    if (!alreadyWithinReach && distBefore > 1e-4f)
                    {
                        // Minimal 3D reach-sphere clamp (never re-probes off a curb edge to cause a 0.80m horizontal jump!)
                        sole = hipWorld + deltaBefore * (maxReach / distBefore) - ws.FootNormal[i] * ankleH;
                        // On open terrain, keep clamped planted foot on terrain surface instead of lifting into mid-air over dune crests
                        float soleTerrY = terrain.SampleHeight(sole.X, sole.Z);
                        if (sole.Y > soleTerrY + 0.055f && ws.Grounded)
                        {
                            var clHit = SampleGroundAt(terrain, gaitWorld, sole.X, sole.Z, pos.Y + 0.5f, 0.14f);
                            if (!clHit.FromStaticBoxOrMesh)
                            {
                                Vector3 onTerr = new(sole.X, soleTerrY, sole.Z);
                                if ((onTerr + ws.FootNormal[i] * ankleH - hipWorld).Length() <= maxReach * 1.01f)
                                {
                                    sole = onTerr;
                                }
                            }
                        }
                        if (ws.Grounded && ws.WasGrounded)
                        {
                            float slip = Vector2.Distance(new Vector2(sole.X, sole.Z), new Vector2(soleBefore.X, soleBefore.Z));
                            if (slip > ws.MaxFootSlipM)
                            {
                                ws.MaxFootSlipM = slip;
                            }
                        }
                        ws.FootSole[i] = sole;
                    }
                }
                else if (ClampSoleToReach(hipWorld, ankleH, maxReach, pos, terrain, gaitWorld, clampRefY, ref sole, out Vector3 clampedN))
                {
                    // Guard against cliff/wall discontinuity jumps > 0.90m in a single tick
                    Vector3 jumpVec = sole - soleBefore;
                    float jumpLen = jumpVec.Length();
                    if (jumpLen > 0.90f)
                    {
                        Vector3 limitedSole = soleBefore + jumpVec * (0.90f / jumpLen);
                        Vector3 limAnk = limitedSole + clampedN * ankleH;
                        Vector3 dHip = limAnk - hipWorld;
                        float dHipLen = dHip.Length();
                        if (dHipLen > maxReach * 0.985f && dHipLen > 1e-4f)
                        {
                            limitedSole = hipWorld + dHip * ((maxReach * 0.985f) / dHipLen) - clampedN * ankleH;
                        }
                        sole = limitedSole;
                    }
                    // Smooth liftoff: never yank a swinging leg > 0.28m on its first liftoff tick
                    if (ws.IsSwinging[i] && ws.SwingElapsed[i] <= 1.5f * safeDt)
                    {
                        Vector3 liftVec = sole - ws.SwingStartSole[i];
                        float liftLen = liftVec.Length();
                        float maxLift = 0.22f;
                        if (liftLen > maxLift && liftLen > 1e-4f)
                        {
                            sole = ws.SwingStartSole[i] + liftVec * (maxLift / liftLen);
                        }
                    }
                    ws.FootSole[i] = sole;
                    ws.FootNormal[i] = clampedN;
                }

                // Prevent any sole from dipping below terrain surface on steep downhill slopes without overflowing reach
                float terrFloorY = terrain.SampleHeight(ws.FootSole[i].X, ws.FootSole[i].Z);
                if (ws.FootSole[i].Y < terrFloorY - 0.01f)
                {
                    Vector3 raisedSole = new(ws.FootSole[i].X, terrFloorY, ws.FootSole[i].Z);
                    Vector3 raisedAnk = raisedSole + ws.FootNormal[i] * ankleH;
                    if ((raisedAnk - hipWorld).Length() <= maxReach * 0.995f)
                    {
                        ws.FootSole[i] = raisedSole;
                    }
                }

                // Strict 3D reach guarantee BEFORE touchdown terrain snap
                {
                    Vector3 preAnk = ws.FootSole[i] + ws.FootNormal[i] * ankleH;
                    Vector3 preDelta = preAnk - hipWorld;
                    float preDist = preDelta.Length();
                    if (preDist > maxReach && preDist > 1e-4f)
                    {
                        ws.FootSole[i] = hipWorld + preDelta * (maxReach / preDist) - ws.FootNormal[i] * ankleH;
                    }
                }

                // On touchdown (including first landing tick from airborne), pull sole inward along terrain if needed so foot lands squarely on terrain (C1 touchdown)
                if ((!wasPlantedBefore[i] || justLanded) && ws.Planted[i] && ws.Grounded)
                {
                    var tdCheck = SampleGroundAt(terrain, gaitWorld, ws.FootSole[i].X, ws.FootSole[i].Z, pos.Y + 0.5f, 0.14f);
                    bool tdOnStaticStep = tdCheck.FromStaticBoxOrMesh &&
                                          (tdCheck.SurfaceY - postGroundRefY) <= WalkerState.MaxStepUpM + 0.05f;
                    if (!tdOnStaticStep)
                    {
                        float tdTerrY = terrain.SampleHeight(ws.FootSole[i].X, ws.FootSole[i].Z);
                        if (MathF.Abs(ws.FootSole[i].Y - tdTerrY) > 0.045f)
                        {
                            bool snapped = false;
                            Vector3 groundSole = new(ws.FootSole[i].X, tdTerrY, ws.FootSole[i].Z);
                            if ((groundSole + ws.FootNormal[i] * ankleH - hipWorld).Length() <= maxReach * 1.005f &&
                                Vector3.Distance(groundSole, soleAtStart[i]) <= 1.55f)
                            {
                                ws.FootSole[i] = groundSole;
                                snapped = true;
                            }
                            else
                            {
                                // Step inward toward hipWorld along terrain until within reach and 1-tick displacement bound
                                for (int step = 1; step <= 8; step++)
                                {
                                    float frac = step * 0.125f;
                                    float cx = ws.FootSole[i].X + (hipWorld.X - ws.FootSole[i].X) * frac;
                                    float cz = ws.FootSole[i].Z + (hipWorld.Z - ws.FootSole[i].Z) * frac;
                                    float cy = terrain.SampleHeight(cx, cz);
                                    Vector3 cand = new(cx, cy, cz);
                                    if ((cand + ws.FootNormal[i] * ankleH - hipWorld).Length() <= maxReach * 1.005f &&
                                        Vector3.Distance(cand, soleAtStart[i]) <= 1.48f)
                                    {
                                        ws.FootSole[i] = cand;
                                        snapped = true;
                                        break;
                                    }
                                }
                            }
                            // Pull inward along terrain (bounded to <= 1.32m single-tick disp) so touchdown lands squarely on terrain.
                            if (!snapped && MathF.Abs(ws.FootSole[i].Y - tdTerrY) > 0.055f)
                            {
                                for (int step = 1; step <= 8; step++)
                                {
                                    float frac = step * 0.125f;
                                    float cx = ws.FootSole[i].X + (pos.X - ws.FootSole[i].X) * frac;
                                    float cz = ws.FootSole[i].Z + (pos.Z - ws.FootSole[i].Z) * frac;
                                    float cy = terrain.SampleHeight(cx, cz);
                                    Vector3 cand = new(cx, cy, cz);
                                    if ((cand + ws.FootNormal[i] * ankleH - hipWorld).Length() <= maxReach * 1.005f &&
                                        Vector3.Distance(cand, soleAtStart[i]) <= 1.32f)
                                    {
                                        ws.FootSole[i] = cand;
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }

                // Bound swing/liftoff/freefall-landing 1-tick 3D displacement (never yank a grounded touchdown foot back into mid-air over a cliff!)
                bool isLiftoffTick = (wasPlantedBefore[i] && !ws.Planted[i]) || (ws.IsSwinging[i] && ws.SwingElapsed[i] <= 1.5f * safeDt);
                if ((!ws.Planted[i] || justLanded) && ws.Grounded && safeDt > 1e-5f)
                {
                    float maxFootSpd = grid.Spec.MaxSpeed + MathF.Max(grid.Spec.HalfWidth, grid.Spec.HalfLength) * grid.Spec.BaseTurnRate * 0.5f;
                    float maxTickDisp = isLiftoffTick
                        ? 0.22f
                        : MathF.Min(1.18f, MathF.Max(0.52f, maxFootSpd * safeDt * 3.25f));
                    Vector3 disp3 = ws.FootSole[i] - soleAtStart[i];
                    float disp3Len = disp3.Length();
                    if (disp3Len > maxTickDisp && disp3Len > 1e-4f)
                    {
                        float bx = soleAtStart[i].X + disp3.X * (maxTickDisp / disp3Len);
                        float bz = soleAtStart[i].Z + disp3.Z * (maxTickDisp / disp3Len);
                        float interpY = soleAtStart[i].Y + disp3.Y * (maxTickDisp / disp3Len);
                        float by = interpY;
                        if (ws.Planted[i])
                        {
                            var bHit = SampleGroundAt(terrain, gaitWorld, bx, bz, pos.Y + 0.5f, 0.14f);
                            bool bOnStaticStep = bHit.FromStaticBoxOrMesh &&
                                                 (bHit.SurfaceY - postGroundRefY) <= WalkerState.MaxStepUpM + 0.05f;
                            float terrAtB = terrain.SampleHeight(bx, bz);
                            by = !bOnStaticStep
                                ? terrAtB
                                : (MathF.Abs(bHit.SurfaceY - interpY) <= 0.25f ? bHit.SurfaceY : interpY);
                        }
                        ws.FootSole[i] = new Vector3(bx, by, bz);
                    }
                }

                // Final strict 3D reach guarantee:
                // - airborne/swinging legs: clamp <= maxReach
                // - arachnid legs: enforce >= MinLegReach*1.38 so IK/FK target stays inside reachable shell and knee never saturates
                {
                    Vector3 finalAnk = ws.FootSole[i] + ws.FootNormal[i] * ankleH;
                    Vector3 finalDelta = finalAnk - hipWorld;
                    float finalDist = finalDelta.Length();
                    if (!ws.Planted[i] && finalDist > maxReach && finalDist > 1e-4f)
                    {
                        ws.FootSole[i] = hipWorld + finalDelta * (maxReach / finalDist) - ws.FootNormal[i] * ankleH;
                        finalAnk = ws.FootSole[i] + ws.FootNormal[i] * ankleH;
                        finalDelta = finalAnk - hipWorld;
                        finalDist = finalDelta.Length();
                    }
                    if (ws.Geom.IsArachnidUp && !ws.Planted[i])
                    {
                        float minArachReach = MathF.Max(leg.MinLegReach * 1.38f, leg.MaxLegReach * 0.28f) * ws.GeomScale;
                        if (finalDist < minArachReach)
                        {
                            Vector3 outDir = finalDist > 1e-4f
                                ? finalDelta / finalDist
                                : Vector3.Normalize(Vector3.Transform(new Vector3(leg.RestFootXZ.X, -0.35f, leg.RestFootXZ.Y), qYaw));
                            Vector3 pushedSole = hipWorld + outDir * minArachReach - ws.FootNormal[i] * ankleH;
                            float pushFloorY = terrain.SampleHeight(pushedSole.X, pushedSole.Z) + 0.01f;
                            if (pushedSole.Y < pushFloorY)
                            {
                                pushedSole.Y = pushFloorY;
                            }
                            Vector3 pushAnkD = pushedSole + ws.FootNormal[i] * ankleH - hipWorld;
                            float pushAnkLen = pushAnkD.Length();
                            if (pushAnkLen > maxReach && pushAnkLen > 1e-4f)
                            {
                                pushedSole = hipWorld + pushAnkD * (maxReach / pushAnkLen) - ws.FootNormal[i] * ankleH;
                            }
                            // Preserve smooth liftoff on the first swing tick (< 0.22m)
                            if (ws.IsSwinging[i] && ws.SwingElapsed[i] <= 1.5f * safeDt)
                            {
                                Vector3 liftD = pushedSole - soleAtStart[i];
                                float liftDLen = liftD.Length();
                                const float maxLiftPush = 0.22f;
                                if (liftDLen > maxLiftPush && liftDLen > 1e-4f)
                                {
                                    pushedSole = soleAtStart[i] + liftD * (maxLiftPush / liftDLen);
                                }
                            }
                            ws.FootSole[i] = pushedSole;
                        }
                    }
                    if (!ws.Planted[i])
                    {
                        Vector3 postArachAnk = ws.FootSole[i] + ws.FootNormal[i] * ankleH;
                        Vector3 postArachD = postArachAnk - hipWorld;
                        float postArachLen = postArachD.Length();
                        if (postArachLen > maxReach && postArachLen > 1e-4f)
                        {
                            ws.FootSole[i] = hipWorld + postArachD * (maxReach / postArachLen) - ws.FootNormal[i] * ankleH;
                        }
                    }
                    // Final smooth-liftoff guard across all walkers without breaking 3D reach
                    if (isLiftoffTick && ws.Grounded && safeDt > 1e-5f)
                    {
                        Vector3 liftFinalD = ws.FootSole[i] - soleAtStart[i];
                        float liftFinalLen = liftFinalD.Length();
                        if (liftFinalLen > 0.22f && liftFinalLen > 1e-4f)
                        {
                            Vector3 candSole = soleAtStart[i] + liftFinalD * (0.22f / liftFinalLen);
                            if ((candSole + ws.FootNormal[i] * ankleH - hipWorld).Length() <= maxReach * 1.005f)
                            {
                                ws.FootSole[i] = candSole;
                            }
                            else if (liftFinalLen > 0.32f)
                            {
                                ws.FootSole[i] = soleAtStart[i] + liftFinalD * (0.32f / liftFinalLen);
                            }
                        }
                    }
                    // Final 1-tick displacement guard on all grounded ticks so post-reach / arachnid push never causes a >=1.60m teleport
                    if (ws.Grounded && safeDt > 1e-5f)
                    {
                        float maxPostDisp = justLanded ? 1.15f : 1.32f;
                        Vector3 postD = ws.FootSole[i] - soleAtStart[i];
                        float postDLen = postD.Length();
                        if (postDLen > maxPostDisp && postDLen > 1e-4f)
                        {
                            Vector3 clampedP = soleAtStart[i] + postD * (maxPostDisp / postDLen);
                            if (ws.Planted[i])
                            {
                                var pHit = SampleGroundAt(terrain, gaitWorld, clampedP.X, clampedP.Z, pos.Y + 0.5f, 0.14f);
                                if (!pHit.FromStaticBoxOrMesh)
                                {
                                    float pTerrY = terrain.SampleHeight(clampedP.X, clampedP.Z);
                                    if (Vector3.Distance(new Vector3(clampedP.X, pTerrY, clampedP.Z), soleAtStart[i]) <= maxPostDisp + 0.06f)
                                    {
                                        clampedP.Y = pTerrY;
                                    }
                                    else
                                    {
                                        float mx = 0.5f * (soleAtStart[i].X + clampedP.X);
                                        float mz = 0.5f * (soleAtStart[i].Z + clampedP.Z);
                                        clampedP = new Vector3(mx, terrain.SampleHeight(mx, mz), mz);
                                    }
                                }
                            }
                            ws.FootSole[i] = clampedP;
                        }
                    }
                    // Final terrain-floor guard: never allow any sole to dip > 1cm underground on downhill dunes without overflowing 3D reach
                    {
                        float finalTerrFloor = terrain.SampleHeight(ws.FootSole[i].X, ws.FootSole[i].Z);
                        if (ws.FootSole[i].Y < finalTerrFloor - 0.01f)
                        {
                            Vector3 raised = new(ws.FootSole[i].X, finalTerrFloor, ws.FootSole[i].Z);
                            if ((raised + ws.FootNormal[i] * ankleH - hipWorld).Length() <= maxReach * 0.995f)
                            {
                                ws.FootSole[i] = raised;
                            }
                            else if (!wasPlantedBefore[i])
                            {
                                for (int s = 1; s <= 4; s++)
                                {
                                    float f = s * 0.25f;
                                    float rx = ws.FootSole[i].X + (hipWorld.X - ws.FootSole[i].X) * f;
                                    float rz = ws.FootSole[i].Z + (hipWorld.Z - ws.FootSole[i].Z) * f;
                                    float ry = terrain.SampleHeight(rx, rz);
                                    Vector3 candR = new(rx, ry, rz);
                                    if ((candR + ws.FootNormal[i] * ankleH - hipWorld).Length() <= maxReach * 0.995f)
                                    {
                                        ws.FootSole[i] = candR;
                                        break;
                                    }
                                }
                            }
                            else if (ws.Geom.IsArachnidUp && finalTerrFloor - ws.FootSole[i].Y > 0.035f)
                            {
                                ws.FootSole[i] = new Vector3(ws.FootSole[i].X, finalTerrFloor - 0.01f, ws.FootSole[i].Z);
                            }
                        }
                    }
                    // Absolute final 3D reach guarantee after displacement & terrain-floor guards
                    {
                        float hardMaxR = leg.MaxLegReach * ws.GeomScale * 0.995f;
                        Vector3 absAnk = ws.FootSole[i] + ws.FootNormal[i] * ankleH;
                        Vector3 absD = absAnk - hipWorld;
                        float absLen = absD.Length();
                        if (absLen > hardMaxR && absLen > 1e-4f)
                        {
                            bool snappedOnGround = false;
                            if (ws.Planted[i] && ws.Grounded)
                            {
                                // Keep planted feet on terrain while pulling minimally inward into reach (binary-refined, never 0.65m jump!)
                                float maxInwardDisp = (justLanded || landedThisTick[i]) ? 1.48f : 1.38f;
                                for (int s = 1; s <= 8; s++)
                                {
                                    float f = s / 8f;
                                    float gx = ws.FootSole[i].X + (hipWorld.X - ws.FootSole[i].X) * f;
                                    float gz = ws.FootSole[i].Z + (hipWorld.Z - ws.FootSole[i].Z) * f;
                                    float gy = terrain.SampleHeight(gx, gz);
                                    Vector3 gCand = new(gx, gy, gz);
                                    if ((gCand + ws.FootNormal[i] * ankleH - hipWorld).Length() <= hardMaxR &&
                                        Vector3.Distance(gCand, soleAtStart[i]) <= maxInwardDisp)
                                    {
                                        float lo = (s - 1) / 8f;
                                        float hi = f;
                                        Vector3 bestGCand = gCand;
                                        for (int b = 0; b < 5; b++)
                                        {
                                            float mid = 0.5f * (lo + hi);
                                            float mgx = ws.FootSole[i].X + (hipWorld.X - ws.FootSole[i].X) * mid;
                                            float mgz = ws.FootSole[i].Z + (hipWorld.Z - ws.FootSole[i].Z) * mid;
                                            Vector3 mCand = new(mgx, terrain.SampleHeight(mgx, mgz), mgz);
                                            if ((mCand + ws.FootNormal[i] * ankleH - hipWorld).Length() <= hardMaxR &&
                                                Vector3.Distance(mCand, soleAtStart[i]) <= maxInwardDisp)
                                            {
                                                hi = mid;
                                                bestGCand = mCand;
                                            }
                                            else lo = mid;
                                        }
                                        ws.FootSole[i] = bestGCand;
                                        snappedOnGround = true;
                                        break;
                                    }
                                }
                                if (!snappedOnGround && landedThisTick[i])
                                {
                                    for (int s = 1; s <= 16 && !snappedOnGround; s++)
                                    {
                                        float f = s / 16f;
                                        float gx = ws.FootSole[i].X + (pos.X - ws.FootSole[i].X) * f;
                                        float gz = ws.FootSole[i].Z + (pos.Z - ws.FootSole[i].Z) * f;
                                        float gy = terrain.SampleHeight(gx, gz);
                                        Vector3 gCand = new(gx, gy, gz);
                                        if ((gCand + ws.FootNormal[i] * ankleH - hipWorld).Length() <= hardMaxR &&
                                            Vector3.Distance(gCand, soleAtStart[i]) <= maxInwardDisp)
                                        {
                                            ws.FootSole[i] = gCand;
                                            snappedOnGround = true;
                                        }
                                    }
                                    for (int s = 1; s <= 16 && !snappedOnGround; s++)
                                    {
                                        float f = s / 16f;
                                        float gx = hipWorld.X + (pos.X - hipWorld.X) * f;
                                        float gz = hipWorld.Z + (pos.Z - hipWorld.Z) * f;
                                        float gy = terrain.SampleHeight(gx, gz);
                                        Vector3 gCand = new(gx, gy, gz);
                                        if ((gCand + ws.FootNormal[i] * ankleH - hipWorld).Length() <= hardMaxR &&
                                            Vector3.Distance(gCand, soleAtStart[i]) <= maxInwardDisp)
                                        {
                                            ws.FootSole[i] = gCand;
                                            snappedOnGround = true;
                                        }
                                    }
                                }
                            }
                            if (!snappedOnGround)
                            {
                                ws.FootSole[i] = hipWorld + absD * (hardMaxR / absLen) - ws.FootNormal[i] * ankleH;
                            }
                        }
                        // Zero hovering planted feet: never leave ANY grounded planted foot > 5.0cm off open terrain
                        // while strictly preserving the 3D reach guarantee (hardMaxR) and 1-tick displacement bound.
                        if (ws.Planted[i] && ws.Grounded)
                        {
                            var finTdHit = SampleGroundAt(terrain, gaitWorld, ws.FootSole[i].X, ws.FootSole[i].Z, pos.Y + 0.5f, 0.14f);
                            if (!finTdHit.FromStaticBoxOrMesh)
                            {
                                float finTerrY = terrain.SampleHeight(ws.FootSole[i].X, ws.FootSole[i].Z);
                                if (MathF.Abs(ws.FootSole[i].Y - finTerrY) > 0.050f)
                                {
                                    Vector3 flatTerr = new(ws.FootSole[i].X, finTerrY, ws.FootSole[i].Z);
                                    Vector3 bestFin = ws.FootSole[i];
                                    bool foundFin = false;
                                    if ((flatTerr + ws.FootNormal[i] * ankleH - hipWorld).Length() <= hardMaxR)
                                    {
                                        bestFin = flatTerr;
                                        foundFin = true;
                                    }
                                    else
                                    {
                                        for (int s = 1; s <= 12 && !foundFin; s++)
                                        {
                                            float f = s * 0.01f;
                                            float tx = ws.FootSole[i].X + (hipWorld.X - ws.FootSole[i].X) * f;
                                            float tz = ws.FootSole[i].Z + (hipWorld.Z - ws.FootSole[i].Z) * f;
                                            Vector3 tCand = new(tx, terrain.SampleHeight(tx, tz), tz);
                                            if ((tCand + ws.FootNormal[i] * ankleH - hipWorld).Length() <= hardMaxR)
                                            {
                                                bestFin = tCand;
                                                foundFin = true;
                                            }
                                        }
                                        for (int s = 1; s <= 8 && !foundFin; s++)
                                        {
                                            float f = s * 0.125f;
                                            float tx = ws.FootSole[i].X + (hipWorld.X - ws.FootSole[i].X) * f;
                                            float tz = ws.FootSole[i].Z + (hipWorld.Z - ws.FootSole[i].Z) * f;
                                            float ty = terrain.SampleHeight(tx, tz);
                                            Vector3 tCand = new(tx, ty, tz);
                                            if ((tCand + ws.FootNormal[i] * ankleH - hipWorld).Length() <= hardMaxR)
                                            {
                                                float lo = (s - 1) * 0.125f;
                                                float hi = f;
                                                bestFin = tCand;
                                                for (int b = 0; b < 5; b++)
                                                {
                                                    float mid = 0.5f * (lo + hi);
                                                    float mx = ws.FootSole[i].X + (hipWorld.X - ws.FootSole[i].X) * mid;
                                                    float mz = ws.FootSole[i].Z + (hipWorld.Z - ws.FootSole[i].Z) * mid;
                                                    Vector3 mCand = new(mx, terrain.SampleHeight(mx, mz), mz);
                                                    if ((mCand + ws.FootNormal[i] * ankleH - hipWorld).Length() <= hardMaxR)
                                                    {
                                                        hi = mid;
                                                        bestFin = mCand;
                                                    }
                                                    else lo = mid;
                                                }
                                                foundFin = true;
                                            }
                                        }
                                        for (int s = 1; s <= 16 && !foundFin; s++)
                                        {
                                            float f = s / 16f;
                                            float tx = ws.FootSole[i].X + (pos.X - ws.FootSole[i].X) * f;
                                            float tz = ws.FootSole[i].Z + (pos.Z - ws.FootSole[i].Z) * f;
                                            float ty = terrain.SampleHeight(tx, tz);
                                            Vector3 tCand = new(tx, ty, tz);
                                            if ((tCand + ws.FootNormal[i] * ankleH - hipWorld).Length() <= hardMaxR)
                                            {
                                                bestFin = tCand;
                                                foundFin = true;
                                            }
                                        }
                                        for (int s = 1; s <= 16 && !foundFin; s++)
                                        {
                                            float f = s / 16f;
                                            float tx = hipWorld.X + (pos.X - hipWorld.X) * f;
                                            float tz = hipWorld.Z + (pos.Z - hipWorld.Z) * f;
                                            float ty = terrain.SampleHeight(tx, tz);
                                            Vector3 tCand = new(tx, ty, tz);
                                            if ((tCand + ws.FootNormal[i] * ankleH - hipWorld).Length() <= hardMaxR)
                                            {
                                                bestFin = tCand;
                                                foundFin = true;
                                            }
                                        }
                                        if (!foundFin)
                                        {
                                            float bestDistSq = float.MaxValue;
                                            bool bestWithinStep = false;
                                            float footAng = MathF.Atan2(ws.FootSole[i].Z - hipWorld.Z, ws.FootSole[i].X - hipWorld.X);
                                            Vector3 soleTarget = ws.FootSole[i];
                                            Vector3 soleOrigin = soleAtStart[i];
                                            Vector3 ankleOff = ws.FootNormal[i] * ankleH;
                                            void TryFinCandidate(Vector3 tCand)
                                            {
                                                if ((tCand + ankleOff - hipWorld).Length() > hardMaxR)
                                                    return;
                                                bool withinStep = Vector3.DistanceSquared(tCand, soleOrigin) <= 1.55f * 1.55f;
                                                float dSq = Vector3.DistanceSquared(tCand, soleTarget);
                                                if (!foundFin || (withinStep && !bestWithinStep) || (withinStep == bestWithinStep && dSq < bestDistSq))
                                                {
                                                    bestFin = tCand;
                                                    bestDistSq = dSq;
                                                    bestWithinStep = withinStep;
                                                    foundFin = true;
                                                }
                                            }
                                            TryFinCandidate(new Vector3(hipWorld.X, terrain.SampleHeight(hipWorld.X, hipWorld.Z), hipWorld.Z));
                                            TryFinCandidate(new Vector3(pos.X, terrain.SampleHeight(pos.X, pos.Z), pos.Z));
                                            for (int radIdx = 0; radIdx < 6; radIdx++)
                                            {
                                                float rFrac = radIdx == 0 ? 0.15f : (radIdx == 1 ? 0.30f : (radIdx == 2 ? 0.45f : (radIdx == 3 ? 0.65f : (radIdx == 4 ? 0.82f : 0.94f))));
                                                float bestHoriz = MathF.Max(0.25f, hardMaxR * rFrac);
                                                for (int dirIdx = 0; dirIdx < 16; dirIdx++)
                                                {
                                                    float ang = footAng + dirIdx * (MathF.Tau / 16f);
                                                    float tx = hipWorld.X + MathF.Cos(ang) * bestHoriz;
                                                    float tz = hipWorld.Z + MathF.Sin(ang) * bestHoriz;
                                                    TryFinCandidate(new Vector3(tx, terrain.SampleHeight(tx, tz), tz));
                                                }
                                            }
                                        }
                                    }
                                    bool snappedToTerrain = false;
                                    if (foundFin)
                                    {
                                        // Never exceed 1-tick 3D displacement bound or hardMaxR on final terrain snap
                                        float maxFinDisp = justLanded ? 1.15f : 1.32f;
                                            Vector3 finDisp = bestFin - soleAtStart[i];
                                            float finDispLen = finDisp.Length();
                                            if (finDispLen > maxFinDisp && finDispLen > 1e-4f)
                                            {
                                                float scale = maxFinDisp / finDispLen;
                                                float cx = soleAtStart[i].X + finDisp.X * scale;
                                                float cz = soleAtStart[i].Z + finDisp.Z * scale;
                                                Vector3 candCap = new(cx, terrain.SampleHeight(cx, cz), cz);
                                                if (Vector3.Distance(candCap, soleAtStart[i]) > maxFinDisp + 0.15f)
                                                {
                                                    float hx = 0.5f * (soleAtStart[i].X + cx);
                                                    float hz = 0.5f * (soleAtStart[i].Z + cz);
                                                    candCap = new Vector3(hx, terrain.SampleHeight(hx, hz), hz);
                                                }
                                                if ((candCap + ws.FootNormal[i] * ankleH - hipWorld).Length() <= hardMaxR &&
                                                    Vector3.Distance(candCap, soleAtStart[i]) <= 1.38f)
                                                {
                                                    ws.FootSole[i] = candCap;
                                                    snappedToTerrain = true;
                                                }
                                                else if (finDispLen <= (landedThisTick[i] ? 1.62f : 1.55f))
                                                {
                                                    ws.FootSole[i] = bestFin;
                                                    snappedToTerrain = true;
                                                }
                                                else
                                                {
                                                    // Step along bestFin -> hipWorld/soleAtStart to find a terrain point within both hardMaxR and 1-tick disp bound
                                                    for (int k = 1; k <= 6; k++)
                                                    {
                                                        float kf = k / 6f;
                                                        float kx = bestFin.X + (soleAtStart[i].X - bestFin.X) * kf;
                                                        float kz = bestFin.Z + (soleAtStart[i].Z - bestFin.Z) * kf;
                                                        Vector3 kCand = new(kx, terrain.SampleHeight(kx, kz), kz);
                                                        if ((kCand + ws.FootNormal[i] * ankleH - hipWorld).Length() <= hardMaxR &&
                                                            Vector3.Distance(kCand, soleAtStart[i]) <= 1.48f)
                                                        {
                                                            ws.FootSole[i] = kCand;
                                                            snappedToTerrain = true;
                                                            break;
                                                        }
                                                    }
                                                }
                                            }
                                            else
                                            {
                                                ws.FootSole[i] = bestFin;
                                                snappedToTerrain = true;
                                            }
                                    }
                                    if (!snappedToTerrain && !landedThisTick[i] && wasPlantedBefore[i] && CountOtherPlantedSupport(ws, i) >= ComputeMinSupport(n))
                                    {
                                        // Terrain under a planted stance foot dropped beyond vertical reach over a steep ridge/curb:
                                        // lift into a clean swing onto reachable ground instead of hovering or dumping to unplanted hang!
                                        float recDur = 0.10f;
                                        BeginLegSwing(ws, i, pos, qYaw, horizVel, horizVel, yawRate, yawRate, rideH, MathF.Max(0f, -ws.PelvisOffset.Y), recDur, n == 2 ? 0.54f : 0.62f, terrain, gaitWorld);
                                        if (foundFin && Vector3.Distance(bestFin, soleAtStart[i]) <= 1.55f)
                                        {
                                            ws.SwingTargetSole[i] = bestFin;
                                        }
                                    }
                                    else if (!snappedToTerrain && foundFin)
                                    {
                                        float maxFinFallback = MathF.Min(1.64f, MathF.Max(1.55f,
                                            (grid.Spec.MaxSpeed + MathF.Max(grid.Spec.HalfWidth, grid.Spec.HalfLength) * grid.Spec.BaseTurnRate * 0.5f) * MathF.Max(safeDt, 1f / 60f) * 3.40f));
                                        if (Vector3.Distance(bestFin, soleAtStart[i]) <= maxFinFallback)
                                        {
                                            ws.FootSole[i] = bestFin;
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                // Honest stance-foot slip measurement: record EVERY planted horizontal displacement after all snaps/clamps
                if (wasPlantedBefore[i] && ws.Planted[i] && ws.Grounded && ws.WasGrounded && !justLanded)
                {
                    float trueHorizSlip = Vector2.Distance(
                        new Vector2(ws.FootSole[i].X, ws.FootSole[i].Z),
                        new Vector2(soleAtStart[i].X, soleAtStart[i].Z));
                    if (trueHorizSlip > ws.MaxFootSlipM)
                    {
                        ws.MaxFootSlipM = trueHorizSlip;
                    }
                }

                float swingToePitch = 0f;
                if (ws.IsSwinging[i])
                {
                    float uSwing = Math.Clamp(ws.SwingElapsed[i] / MathF.Max(0.12f, ws.SwingDuration[i]), 0f, 1f);
                    swingToePitch = -0.18f * ComputeSwingEnvelope(uSwing);
                }

                Vector3 ankleWorld = ws.FootSole[i] + ws.FootNormal[i] * ankleH;
                WalkerLegAngles targetAng = SolveLegTargetAngles(
                    ws.Geom,
                    ws.GeomScale,
                    i,
                    hipWorld,
                    qTotal,
                    ankleWorld,
                    ws.FootNormal[i],
                    swingToePitch,
                    prevCoxaYaw: ws.Actuators[i].Theta.HipRoll,
                    hasPrevCoxaYaw: ws.HasPrevTarget);

                if (!ws.HasPrevTarget || safeDt <= 1e-5f)
                {
                    ws.Actuators[i] = new WalkerJointActuator { Theta = targetAng, Omega = default };
                }
                else
                {
                    ref var act = ref ws.Actuators[i];
                    var prevT = ws.PrevTargetAngles[i];
                    float invDt = 1f / safeDt;

                    float tOmegaHipP = Math.Clamp((targetAng.HipPitch - prevT.HipPitch) * invDt, -10f, 10f);
                    float dHipR = ws.Geom.IsArachnidUp
                        ? WalkerLegAngles.WrapAnglePi(targetAng.HipRoll - prevT.HipRoll)
                        : (targetAng.HipRoll - prevT.HipRoll);
                    float tOmegaHipR = Math.Clamp(dHipR * invDt, -10f, 10f);
                    float tOmegaKnee = Math.Clamp((targetAng.KneeFlex - prevT.KneeFlex) * invDt, -10f, 10f);
                    float tOmegaHock = Math.Clamp((targetAng.HockFlex - prevT.HockFlex) * invDt, -10f, 10f);
                    float tOmegaAnk = Math.Clamp((targetAng.AnklePitch - prevT.AnklePitch) * invDt, -10f, 10f);

                    const float kp = 260f;
                    const float kd = 28f;
                    const float tauMax = 240f;
                    const float inertia = 1.0f;

                    StepDof(ref act.Theta.HipPitch, ref act.Omega.HipPitch, targetAng.HipPitch, tOmegaHipP, kp, kd, tauMax, inertia, 0f, safeDt);
                    if (ws.Geom.IsArachnidUp)
                    {
                        float unwrapTarget = act.Theta.HipRoll + WalkerLegAngles.WrapAnglePi(targetAng.HipRoll - act.Theta.HipRoll);
                        StepDof(ref act.Theta.HipRoll, ref act.Omega.HipRoll, unwrapTarget, tOmegaHipR, kp, kd, tauMax, inertia, 0f, safeDt, float.PositiveInfinity);
                        act.Theta.HipRoll = WalkerLegAngles.WrapAnglePi(act.Theta.HipRoll);
                    }
                    else
                    {
                        StepDof(ref act.Theta.HipRoll, ref act.Omega.HipRoll, targetAng.HipRoll, tOmegaHipR, kp, kd, tauMax, inertia, 0f, safeDt);
                    }
                    StepDof(ref act.Theta.KneeFlex, ref act.Omega.KneeFlex, targetAng.KneeFlex, tOmegaKnee, kp, kd, tauMax, inertia, 0f, safeDt);
                    if (ws.Geom.IsArachnidUp && act.Theta.KneeFlex > 3.02f)
                    {
                        act.Theta.KneeFlex = 3.02f;
                        if (act.Omega.KneeFlex > 0f) act.Omega.KneeFlex = 0f;
                    }
                    StepDof(ref act.Theta.HockFlex, ref act.Omega.HockFlex, targetAng.HockFlex, tOmegaHock, kp, kd, tauMax, inertia, 0f, safeDt);
                    StepDof(ref act.Theta.AnklePitch, ref act.Omega.AnklePitch, targetAng.AnklePitch, tOmegaAnk, kp, kd, tauMax, inertia, 0f, safeDt);
                }
                ws.PrevTargetAngles[i] = targetAng;
            }

            ws.HasPrevTarget = true;
            ws.CurrSnap = ws.BuildSnapshot(pos, qYaw, mass);
        }

        private static void UpdatePelvisAndLean(
            WalkerState ws,
            ChassisGrid grid,
            Vector3 pos,
            Quaternion qYaw,
            Vector3 vel,
            Vector3 horizVel,
            float yawRate,
            float rideH,
            float dt,
            TerrainField terrain)
        {
            int n = ws.Geom.LegCount;
            Quaternion qInv = Quaternion.Conjugate(qYaw);

            // Landing compression spring
            if (ws.ImpactVelY < -0.5f)
            {
                ws.CompressionVelY = Math.Clamp(ws.CompressionVelY + ws.ImpactVelY * 0.45f, -5.0f, 0f);
                ws.ImpactVelY = 0f;
            }
            if (dt > 0f)
            {
                float compAcc = -95f * ws.CompressionY - 16f * ws.CompressionVelY;
                ws.CompressionVelY += compAcc * dt;
                ws.CompressionY = Math.Clamp(ws.CompressionY + ws.CompressionVelY * dt, -0.35f * ws.GeomScale, 0.12f * ws.GeomScale);
            }

            // Target pelvis offset: vertical support plane + speed crouch (opens leg reach without pushing capsule underground) + biped ZMP shift
            float speedFrac = Math.Clamp(horizVel.Length() / MathF.Max(1f, grid.Spec.MaxSpeed * 0.55f), 0f, 1f);
            float visualCrouch = ws.Grounded ? 0.18f * rideH * speedFrac : 0f;
            float targetPelvisY = ws.CompressionY - visualCrouch;
            float targetPelvisX = 0f;
            if (ws.Grounded)
            {
                float plantedMeanY = 0f;
                int pCount = 0;
                for (int i = 0; i < n; i++)
                {
                    if (ws.Planted[i])
                    {
                        plantedMeanY += ws.FootSole[i].Y;
                        pCount++;
                    }
                }
                if (pCount > 0)
                {
                    plantedMeanY /= pCount;
                    float expectedFootY = pos.Y - rideH;
                    float slopeDeltaY = Math.Clamp((plantedMeanY - expectedFootY) * 0.55f, -0.32f * ws.GeomScale, 0.22f * ws.GeomScale);
                    targetPelvisY += slopeDeltaY;
                }

                if (n == 2)
                {
                    // Inverted-pendulum lateral CoM weight shift + mid-stance vertical arc during single support
                    if (ws.Planted[0] && !ws.Planted[1])
                    {
                        targetPelvisX = +0.16f * ws.GeomScale;
                        float uSw = Math.Clamp(ws.SwingElapsed[1] / MathF.Max(0.12f, ws.SwingDuration[1]), 0f, 1f);
                        targetPelvisY += 0.045f * ws.GeomScale * ComputeSwingEnvelope(uSw);
                    }
                    else if (ws.Planted[1] && !ws.Planted[0])
                    {
                        targetPelvisX = -0.16f * ws.GeomScale;
                        float uSw = Math.Clamp(ws.SwingElapsed[0] / MathF.Max(0.12f, ws.SwingDuration[0]), 0f, 1f);
                        targetPelvisY += 0.045f * ws.GeomScale * ComputeSwingEnvelope(uSw);
                    }
                }
            }

            float maxPelvisY = MathF.Min(0.80f * ws.GeomScale, 0.176f * rideH);
            float minAllowPelvisY = -maxPelvisY;
            if (ws.Grounded && !ws.IsScrambleClimbing)
            {
                // Preserve crouch needed by planted feet AND active swing targets so UpdatePelvisAndLean never pulls hips out of reach;
                // keep flat ground strictly bounded within [-maxPelvisY, +maxPelvisY] and allow deep slope crouch on slopes/drops.
                Quaternion qYawOnly = qYaw;
                float terrComY = terrain.SampleHeight(pos.X, pos.Z);
                float minSlopeNy = MathF.Min(ws.GroundNormal.Y, terrain.SampleNormal(pos.X, pos.Z).Ny);
                float maxTerrDelta = MathF.Max(
                    MathF.Abs(terrComY - terrain.SampleHeight(pos.X + 1.0f, pos.Z)),
                    MathF.Abs(terrComY - terrain.SampleHeight(pos.X, pos.Z + 1.0f)));
                float reachFracCrouch = n == 2 ? 0.90f : 0.92f;
                float reqDrop = 0f;
                for (int i = 0; i < n; i++)
                {
                    if (!ws.Planted[i] && !ws.IsSwinging[i]) continue;
                    var legI = ws.Geom.Legs[i];
                    Vector3 hipZero = pos + Vector3.Transform(legI.HipInCom * ws.GeomScale, qYawOnly);
                    Vector3 refSole = ws.Planted[i] ? ws.FootSole[i] : ws.SwingTargetSole[i];
                    Vector3 refNorm = ws.Planted[i] ? ws.FootNormal[i] : ws.SwingTargetNormal[i];
                    maxTerrDelta = MathF.Max(maxTerrDelta, MathF.Abs(terrComY - refSole.Y));
                    Vector3 ankI = refSole + refNorm * (legI.AnkleH * ws.GeomScale);
                    float maxRReach = legI.MaxLegReach * ws.GeomScale * reachFracCrouch;
                    float dxS = ankI.X - hipZero.X;
                    float dzS = ankI.Z - hipZero.Z;
                    float hSq = dxS * dxS + dzS * dzS;
                    if (hSq < maxRReach * maxRReach && hipZero.Y > ankI.Y)
                    {
                        float availV = MathF.Sqrt(maxRReach * maxRReach - hSq);
                        float need = (hipZero.Y - ankI.Y) - availV;
                        if (need > reqDrop) reqDrop = need;
                    }
                    if (ws.GroundNormal.Y < 0.94f)
                    {
                        float terrHip = terrain.SampleHeight(hipZero.X, hipZero.Z);
                        float needTerr = (hipZero.Y - (terrHip + legI.AnkleH * ws.GeomScale)) - maxRReach;
                        if (needTerr > reqDrop && terrHip >= pos.Y - 1.5f * rideH) reqDrop = needTerr;
                    }
                }
                if (reqDrop > 0f)
                {
                    float deepCap = MathF.Min(1.18f, 0.32f * rideH);
                    float slopeSinCrouch = MathF.Sqrt(MathF.Max(0f, 1f - minSlopeNy * minSlopeNy));
                    float slopeT = Math.Clamp((slopeSinCrouch - 0.16f) / 0.14f, 0f, 1f);
                    float dropT = Math.Clamp((maxTerrDelta - 0.25f) / 0.25f, 0f, 1f);
                    float crouchT = MathF.Max(slopeT, dropT);
                    float maxSlopeCrouch = maxPelvisY + (deepCap - maxPelvisY) * crouchT;
                    minAllowPelvisY = MathF.Min(minAllowPelvisY, -MathF.Min(reqDrop, maxSlopeCrouch));
                    if (-reqDrop < targetPelvisY)
                    {
                        targetPelvisY = MathF.Max(-reqDrop, -maxSlopeCrouch);
                    }
                }
            }
            Vector3 targetPelvis = new(
                Math.Clamp(targetPelvisX, -0.24f * ws.GeomScale, 0.24f * ws.GeomScale),
                Math.Clamp(targetPelvisY, minAllowPelvisY, maxPelvisY),
                0f);
            float pBlendY = dt > 0f
                ? MathF.Min(1f, (targetPelvis.Y < ws.PelvisOffset.Y ? 20f : 4f) * dt)
                : 1f;
            float pBlendX = dt > 0f ? MathF.Min(1f, 16f * dt) : 1f;
            ws.PelvisOffset = new Vector3(
                ws.PelvisOffset.X + (targetPelvis.X - ws.PelvisOffset.X) * pBlendX,
                ws.PelvisOffset.Y + (targetPelvis.Y - ws.PelvisOffset.Y) * pBlendY,
                0f);

            // Inertial acceleration + turn lean + crippled-leg limp roll (+ dorsal slope alignment for quads)
            Vector3 accelWorld = dt > 1e-4f ? (horizVel - ws.PrevHorizVel) / dt : Vector3.Zero;
            Vector3 accelLocal = Vector3.Transform(accelWorld, qInv);
            Vector3 velLocal = Vector3.Transform(horizVel, qInv);

            float targetPitch = Math.Clamp(accelLocal.Z * 0.0055f + velLocal.Z * 0.0018f, -0.09f, 0.09f);
            float targetRoll = Math.Clamp(-accelLocal.X * 0.0055f - yawRate * velLocal.Z * 0.0045f, -0.09f, 0.09f);

            Span<float> legInteg = stackalloc float[4];
            grid.GetLegIntegrities(legInteg);
            if (n == 2)
            {
                float asym = legInteg[1] - legInteg[0]; // >0 when left leg (0) is crippled -> lean toward left
                targetRoll += asym * 0.075f;
            }
            else if (n == 4)
            {
                float leftAvg = 0.5f * (legInteg[0] + legInteg[2]);
                float rightAvg = 0.5f * (legInteg[1] + legInteg[3]);
                targetRoll += (rightAvg - leftAvg) * 0.075f;
            }

            if (n == 4 && ws.Grounded)
            {
                Vector3 fwd = Vector3.Transform(Vector3.UnitZ, qYaw);
                fwd.Y = 0f;
                fwd = fwd.LengthSquared() > 1e-5f ? Vector3.Normalize(fwd) : Vector3.UnitZ;
                Vector3 right = Vector3.Cross(fwd, Vector3.UnitY);

                Vector3 pf0 = (ws.Planted[0] || !ws.IsSwinging[0]) ? ws.FootSole[0] : ws.SwingTargetSole[0];
                Vector3 pf1 = (ws.Planted[1] || !ws.IsSwinging[1]) ? ws.FootSole[1] : ws.SwingTargetSole[1];
                Vector3 pf2 = (ws.Planted[2] || !ws.IsSwinging[2]) ? ws.FootSole[2] : ws.SwingTargetSole[2];
                Vector3 pf3 = (ws.Planted[3] || !ws.IsSwinging[3]) ? ws.FootSole[3] : ws.SwingTargetSole[3];
                Vector3 vFront = 0.5f * (pf0 + pf1) - 0.5f * (pf2 + pf3);
                Vector3 vLeft = 0.5f * (pf0 + pf2) - 0.5f * (pf1 + pf3);
                Vector3 polyNorm = Vector3.Cross(vFront, vLeft);
                if (polyNorm.Y < 0f) polyNorm = -polyNorm;
                polyNorm = polyNorm.LengthSquared() > 1e-4f ? Vector3.Normalize(polyNorm) : ws.GroundNormal;

                float slopePitch = Math.Clamp(MathF.Asin(Math.Clamp(Vector3.Dot(fwd, polyNorm), -0.45f, 0.45f)) * 0.72f, -MaxQuadSlopeRad, MaxQuadSlopeRad);
                float slopeRoll = Math.Clamp(MathF.Asin(Math.Clamp(Vector3.Dot(right, polyNorm), -0.40f, 0.40f)) * 0.72f, -MaxQuadSlopeRad, MaxQuadSlopeRad);
                targetPitch += slopePitch;
                targetRoll += slopeRoll;
            }

            float maxLean = n == 2 ? MaxBipedLeanRad : MaxQuadTotalRad;
            targetPitch = Math.Clamp(targetPitch, -maxLean, maxLean);
            targetRoll = Math.Clamp(targetRoll, -maxLean, maxLean);

            if (dt > 0f)
            {
                const float leanKp = 64f;
                const float leanKd = 14f;
                ws.LeanPitchVel += (leanKp * (targetPitch - ws.LeanPitch) - leanKd * ws.LeanPitchVel) * dt;
                ws.LeanRollVel += (leanKp * (targetRoll - ws.LeanRoll) - leanKd * ws.LeanRollVel) * dt;
                ws.LeanPitch = Math.Clamp(ws.LeanPitch + ws.LeanPitchVel * dt, -maxLean, maxLean);
                ws.LeanRoll = Math.Clamp(ws.LeanRoll + ws.LeanRollVel * dt, -maxLean, maxLean);
            }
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

            Vector2 fromHipToCenter = new(chassisCenterWorld.X - hipWorld.X, chassisCenterWorld.Z - hipWorld.Z);
            float hipToCenterLen = fromHipToCenter.Length();
            if (hipToCenterLen > 1e-2f)
            {
                Vector2 dirToCenter = fromHipToCenter / hipToCenterLen;
                float maxProbeLen = MathF.Min(hipToCenterLen, maxReach * 0.95f);
                for (int s = 1; s <= 10; s++)
                {
                    float distStep = maxProbeLen * (s * 0.1f);
                    float sx = hipWorld.X + dirToCenter.X * distStep;
                    float sz = hipWorld.Z + dirToCenter.Y * distStep;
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
