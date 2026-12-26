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
        public byte UphillStallTicks;
        public float PrevUphillSpeed;

        // Per-limb Starke LMP phase-coupled state & discrete pivot commitment
        public LegArray4<float> Phase;
        public LegArray4<float> PhaseAmplitude;
        public LegArray4<Vector2> PhaseVec;
        public LegArray4<float> SwingElapsed;
        public LegArray4<float> SwingDuration;
        public LegArray4<byte> SwingTicks;
        public LegArray4<bool> IsSwinging;
        public LegArray4<bool> LiftedInPreStep;
        public LegArray4<float> LastFootForceY;
        public int PivotLegIdx;
        public bool HasPendingPivot;
        public float CurrentDuty;
        public float QuadGaitAlpha;
        public float QuadLeadSign;
        public bool InGallopSuspension;
        public float GallopTakeoffTimer;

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
        public bool SkippedGaitIk;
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
        public byte UphillStallTicks;
        public float PrevUphillSpeed;

        // Per-limb Starke LMP phase-coupled state & discrete pivot commitment
        public LegArray4<float> Phase;
        public LegArray4<float> PhaseAmplitude;
        public LegArray4<Vector2> PhaseVec;
        public LegArray4<float> SwingElapsed;
        public LegArray4<float> SwingDuration;
        public LegArray4<byte> SwingTicks;
        public LegArray4<bool> IsSwinging;
        public LegArray4<bool> LiftedInPreStep;
        public LegArray4<float> LastFootForceY;
        public int PivotLegIdx;
        public bool HasPendingPivot;
        public float CurrentDuty;
        public float QuadGaitAlpha;
        public float QuadLeadSign = 1f;
        public bool InGallopSuspension;
        public float GallopTakeoffTimer;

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
        public bool SkippedGaitIk;

        public WalkerVisualSnapshot PrevSnap;
        public WalkerVisualSnapshot CurrSnap;

        public WalkerState(ChassisSpec spec)
        {
            Geom = WalkerGeometrySpec.GetForChassis(spec.Id);
            GeomScale = Geom.ModelHalfHeight > 1e-4f ? spec.HalfHeight / Geom.ModelHalfHeight : 1f;
            PivotLegIdx = -1;
            CurrentDuty = Geom.IsArachnidUp ? WalkerLocomotion.SpiderCrawlDuty : (Geom.LegCount >= 4 ? 0.72f : 0.54f);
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
            UphillStallTicks = 0;
            PrevUphillSpeed = 0f;
            PivotLegIdx = -1;
            HasPendingPivot = false;
            CurrentDuty = Geom.IsArachnidUp ? WalkerLocomotion.SpiderCrawlDuty : (n == 2 ? 0.54f : 0.72f);
            QuadGaitAlpha = 0f;
            QuadLeadSign = 1f;
            InGallopSuspension = false;
            GallopTakeoffTimer = 0f;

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
                SwingTicks[i] = 0;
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
            SkippedGaitIk = false;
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
            UphillStallTicks = UphillStallTicks,
            PrevUphillSpeed = PrevUphillSpeed,
            Phase = Phase,
            PhaseAmplitude = PhaseAmplitude,
            PhaseVec = PhaseVec,
            SwingElapsed = SwingElapsed,
            SwingDuration = SwingDuration,
            SwingTicks = SwingTicks,
            IsSwinging = IsSwinging,
            LastFootForceY = LastFootForceY,
            PivotLegIdx = PivotLegIdx,
            HasPendingPivot = HasPendingPivot,
            CurrentDuty = CurrentDuty,
            QuadGaitAlpha = QuadGaitAlpha,
            QuadLeadSign = QuadLeadSign,
            InGallopSuspension = InGallopSuspension,
            GallopTakeoffTimer = GallopTakeoffTimer,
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
            SkippedGaitIk = SkippedGaitIk,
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
            UphillStallTicks = cp.UphillStallTicks;
            PrevUphillSpeed = cp.PrevUphillSpeed;
            Phase = cp.Phase;
            PhaseAmplitude = cp.PhaseAmplitude;
            PhaseVec = cp.PhaseVec;
            SwingElapsed = cp.SwingElapsed;
            SwingDuration = cp.SwingDuration;
            SwingTicks = cp.SwingTicks;
            IsSwinging = cp.IsSwinging;
            LastFootForceY = cp.LastFootForceY;
            PivotLegIdx = cp.PivotLegIdx;
            HasPendingPivot = cp.HasPendingPivot;
            CurrentDuty = cp.CurrentDuty;
            QuadGaitAlpha = cp.QuadGaitAlpha;
            QuadLeadSign = cp.QuadLeadSign;
            InGallopSuspension = cp.InGallopSuspension;
            GallopTakeoffTimer = cp.GallopTakeoffTimer;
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
            SkippedGaitIk = cp.SkippedGaitIk;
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
                InGallopSuspension = false;
                GallopTakeoffTimer = 0f;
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
            bool hasUpwardBlast = !isScrambling && !InGallopSuspension && GallopTakeoffTimer <= 0f && !hoistTailVy && PostStepGrounded && vel.Y > PostStepVelY + 0.65f;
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
            !terrain.IsHeightmapMode && !terrain.IsTinMode && stableId == ArenaSession.GroundStableId;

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
                    ? new WalkableSurfaceHit(true, hit.Point.Y, terrN, false)
                    : new WalkableSurfaceHit(true, terrY, terrN, false);
            }

            return new WalkableSurfaceHit(true, terrY, terrN, false);
        }

        private static WalkableSurfaceHit SampleWalkableCandidate(
            TerrainField terrain,
            Box3DSoaWorld? world,
            float x,
            float z,
            float referenceMaxY,
            float groundRefY,
            float probeRadius)
        {
            var hit = SampleGroundAt(terrain, world, x, z, referenceMaxY, probeRadius);
            if (hit.FromStaticBoxOrMesh &&
                ((hit.SurfaceY - groundRefY) > WalkerState.MaxStepUpM + 0.05f ||
                 !IsSoleOnSurface(new Vector3(x, hit.SurfaceY, z), terrain, world, 0.14f)))
            {
                hit = SampleGroundAt(terrain, null, x, z, referenceMaxY, probeRadius);
            }
            return hit;
        }

        private static bool IsSoleOnSurface(
            Vector3 sole,
            TerrainField terrain,
            Box3DSoaWorld? world,
            float maxGapM = 0.14f)
        {
            if (!IsFinite(sole))
            {
                return false;
            }
            float terrY = terrain.SampleHeight(sole.X, sole.Z);
            if (float.IsFinite(terrY) && MathF.Abs(sole.Y - terrY) <= maxGapM)
            {
                return true;
            }
            if (world is not null)
            {
                float rayTop = sole.Y + 0.35f;
                var rayHit = world.CastRayClosest((sole.X, rayTop, sole.Z), (0f, -0.55f, 0f));
                if (rayHit.Hit &&
                    ArenaSession.IsStaticWorldStableId(rayHit.StableId) &&
                    !IsHeightfieldStableId(rayHit.StableId) &&
                    !IsDesertFloorSlab(terrain, rayHit.StableId) &&
                    !Box3DPhysicsTileSync.IsTreeTileStableId(rayHit.StableId) &&
                    MathF.Abs(sole.Y - rayHit.Point.Y) <= maxGapM)
                {
                    return true;
                }
                if (rayHit.Hit && !ArenaSession.IsStaticWorldStableId(rayHit.StableId))
                {
                    var capHit = world.CastCapsuleClosest(
                        (sole.X, rayTop, sole.Z),
                        0.02f,
                        0f,
                        (0f, -0.55f, 0f),
                        ignoreLane: -1,
                        Box3DSoaQueryMask.Static);
                    if (capHit.Hit &&
                        !IsHeightfieldStableId(capHit.StableId) &&
                        !IsDesertFloorSlab(terrain, capHit.StableId) &&
                        !Box3DPhysicsTileSync.IsTreeTileStableId(capHit.StableId) &&
                        MathF.Abs(sole.Y - capHit.Point.Y) <= maxGapM)
                    {
                        return true;
                    }
                }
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

        /// <summary>
        /// Single-owner cadence (Hz) and duty factor for arachnid quadrupeds (Manticore).
        /// Locked into a constant, consistent, alternating-diagonal one-step spider crawl
        /// (FL+BR vs FR+BL) with no trot/canter/gallop transitions or ballistic suspension.
        /// </summary>
        public const float SpiderCrawlCadenceHz = 1.40f;
        public const float SpiderCrawlDuty = 0.60f;
        public const float SpiderCrawlSwingDurationSec = (1f - SpiderCrawlDuty) / SpiderCrawlCadenceHz;

        /// <summary>
        /// Single-owner nominal stride span scaled by ride height and actual leg reach.
        /// Shared by both sim locomotion and the client procedural fallback animator.
        /// </summary>
        public static float ComputeNominalStrideSpan(WalkerGeometrySpec geom, float scale = 1f)
        {
            float rideH = MathF.Max(1.0f, geom.ModelRideHeight * scale);
            float meanReach = 0f;
            for (int i = 0; i < geom.LegCount; i++)
            {
                meanReach += geom.Legs[i].MaxLegReach * scale;
            }
            meanReach = geom.LegCount > 0 ? meanReach / geom.LegCount : rideH;
            return MathF.Max(rideH * 1.15f, MathF.Max(meanReach * 1.25f, geom.MaxStepRadius * scale * 1.95f));
        }

        /// <summary>
        /// Single-owner heavy mech cycle-frequency ceiling (Hz) using Froude/pendulum height scaling
        /// (f ~ sqrt(L_ref / rideH)). Arachnid quadrupeds remain locked to SpiderCrawlCadenceHz.
        /// </summary>
        public static float ComputeMaxCycleFreqHz(WalkerGeometrySpec geom, float scale = 1f, bool isSprinting = false)
        {
            if (geom.IsArachnidUp)
            {
                return SpiderCrawlCadenceHz;
            }
            float rideH = MathF.Max(1.5f, geom.ModelRideHeight * scale);
            float refFactor = MathF.Sqrt(3.0f / rideH);
            if (geom.LegCount >= 4)
            {
                // Preserve Bastion's walk/trot/gallop 3-tick-lag prediction parity ceiling (2.02 Hz)
                // while capping the old 5.50 Hz frantic stepping limit.
                return 2.02f;
            }
            return isSprinting
                ? Math.Clamp(1.86f * refFactor, 1.32f, 1.90f)
                : Math.Clamp(1.68f * refFactor, 1.24f, 1.65f);
        }

        /// <summary>
        /// Sub-linear (sqrt) speed-to-cadence curve shared by sim locomotion and client procedural fallback.
        /// Lengthens stride smoothly across speed instead of ramping step frequency linearly into frantic stepping.
        /// </summary>
        public static float ComputeTargetCycleFreqHz(
            WalkerGeometrySpec geom,
            float scale,
            float motionSpeed,
            float maxSpeed,
            float minFreqHz,
            float maxFreqHz)
        {
            if (motionSpeed <= 0.20f)
            {
                return 0f;
            }
            if (geom.IsArachnidUp)
            {
                return SpiderCrawlCadenceHz;
            }
            float u = Math.Clamp(motionSpeed / MathF.Max(4f, maxSpeed), 0f, 1f);
            float speedCurve = MathF.Sqrt(u);
            float lo = MathF.Min(minFreqHz, maxFreqHz);
            float hi = MathF.Max(minFreqHz, maxFreqHz);
            return Math.Clamp(lo + (hi - lo) * speedCurve, lo, hi);
        }

        private static float ComputeSprintCrouchM(WalkerState ws, ChassisSpec spec, float horizSpeed, float rideH)
        {
            if (ws.Geom.IsArachnidUp)
            {
                return 0f;
            }
            float walkFrac = Math.Clamp(horizSpeed / MathF.Max(1f, spec.MaxSpeed * 0.55f), 0f, 1f);
            return 0.18f * rideH * walkFrac;
        }

        private const float CanterEntryAlpha = 0.50f;

        private static float GetActiveDuty(WalkerState ws)
        {
            if (ws.Geom.IsArachnidUp)
            {
                return ws.GroundNormal.Y < 0.94f
                    ? MathF.Max(0.78f, SpiderCrawlDuty)
                    : SpiderCrawlDuty;
            }
            float baseDuty = ws.CurrentDuty > 0.25f ? ws.CurrentDuty : (ws.Geom.LegCount >= 4 ? 0.72f : 0.54f);
            return ws.Geom.LegCount >= 4 && ws.GroundNormal.Y < 0.94f
                ? MathF.Max(0.78f, baseDuty)
                : baseDuty;
        }

        /// <summary>
        /// Single authority for the quadruped Trot-vs-Canter/Gallop boundary.
        /// Both the Kuramoto phase manifold and stance/swing support gating use this exact predicate
        /// so the manifold never drives Canter offsets while swing-gating rejects non-diagonal lifts as Trot.
        /// Arachnid quadrupeds (Manticore) are structurally excluded and locked to alternating-diagonal crawl.
        /// </summary>
        private static bool ResolveAirborneLeadLeg(
            WalkerState ws,
            int n,
            int legIdx,
            Vector3 comPos,
            Vector3 horizDir)
        {
            if (n == 2)
            {
                float proj0 = Vector3.Dot(ws.FootSole[0] - comPos, horizDir);
                float proj1 = Vector3.Dot(ws.FootSole[1] - comPos, horizDir);
                if (MathF.Abs(proj0 - proj1) > 0.12f)
                {
                    return legIdx == 0 ? (proj0 >= proj1) : (proj1 > proj0);
                }
                return legIdx == 0 ? (ws.Phase[0] >= ws.Phase[1]) : (ws.Phase[1] > ws.Phase[0]);
            }
            return legIdx < 2;
        }

        private static bool IsQuadCanterOrGallopGait(WalkerState ws, float slopeNy, bool reversingOrPivot) =>
            ws.Geom.LegCount >= 4 &&
            !ws.Geom.IsArachnidUp &&
            ws.QuadGaitAlpha > CanterEntryAlpha &&
            slopeNy >= 0.985f &&
            !ws.IsScrambling &&
            !reversingOrPivot;

        private static int ComputeMinSupport(WalkerState ws, float slopeNy = 1f, bool reversing = false) =>
            ws.Geom.LegCount == 2 || IsQuadCanterOrGallopGait(ws, slopeNy, reversing)
                ? 1
                : (slopeNy < 0.94f ? 3 : 2);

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

        private static bool AnyLaterPlantedNearMaxReach(WalkerState ws, int selfIdx, Vector3 pos, Vector3 pelvisShift, Quaternion qTotal)
        {
            int n = ws.Geom.LegCount;
            for (int j = selfIdx + 1; j < n; j++)
            {
                if (!ws.Planted[j] || ws.IsSwinging[j]) continue;
                var legJ = ws.Geom.Legs[j];
                Vector3 hipJ = pos + pelvisShift + Vector3.Transform(legJ.HipInCom * ws.GeomScale, qTotal);
                float dJ = (ws.FootSole[j] + ws.FootNormal[j] * (legJ.AnkleH * ws.GeomScale) - hipJ).Length();
                if (dJ >= legJ.MaxLegReach * ws.GeomScale * 0.975f)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool EnsureArachnidLandingRadialClearance(
            WalkerState ws,
            int legIdx,
            Vector3 hipWorld,
            Vector3 pos,
            TerrainField terrain,
            Box3DSoaWorld? gaitWorld,
            float referenceMaxY,
            float maxR,
            float minHorizR,
            float maxDisp,
            Vector3 startSole,
            ref Vector3 sole,
            ref Vector3 normal)
        {
            var leg = ws.Geom.Legs[legIdx];
            float min3D = leg.MinLegReach * ws.GeomScale + 0.04f;
            float ankleH = leg.AnkleH * ws.GeomScale;
            float dx = sole.X - hipWorld.X;
            float dz = sole.Z - hipWorld.Z;
            float horizSq = dx * dx + dz * dz;
            float dist3D = (sole + normal * ankleH - hipWorld).Length();
            if (dist3D >= min3D && horizSq >= minHorizR * minHorizR)
            {
                return true;
            }

            Vector2 out2D = new(dx, dz);
            if (out2D.LengthSquared() < 0.04f)
            {
                out2D = new Vector2(hipWorld.X - pos.X, hipWorld.Z - pos.Z);
            }
            float len2D = out2D.Length();
            if (len2D <= 1e-4f) return false;
            out2D /= len2D;

            for (int step = 0; step < 2; step++)
            {
                float rad = step == 0
                    ? MathF.Max(0.62f * ws.GeomScale, min3D)
                    : MathF.Max(minHorizR, min3D);
                float px = hipWorld.X + out2D.X * rad;
                float pz = hipWorld.Z + out2D.Y * rad;
                var pHit = SampleWalkableCandidate(terrain, gaitWorld, px, pz, pos.Y + 0.75f, referenceMaxY, 0.08f);
                Vector3 pCand = new(px, pHit.SurfaceY, pz);
                float pLen = (pCand + pHit.Normal * ankleH - hipWorld).Length();
                if (pLen <= maxR && pLen >= min3D - 0.02f &&
                    Vector3.Distance(pCand, startSole) <= maxDisp &&
                    IsSoleOnSurface(pCand, terrain, gaitWorld, 0.14f))
                {
                    sole = pCand;
                    normal = pHit.Normal;
                    return true;
                }
            }
            return false;
        }

        private static void TransitionGroundedToFreefall(
            WalkerState ws,
            int n,
            int upToLegIdx,
            Vector3 pos,
            Vector3 pelvisShift,
            Quaternion qTotal,
            Quaternion qYaw,
            float rideH,
            TerrainField terrain,
            Box3DSoaWorld? gaitWorld,
            Vector3 vel,
            float curHSpeed,
            float safeDt,
            Span<Vector3> soleAtStart)
        {
            ws.Grounded = false;
            ws.IsAirborne = true;
            ws.HasPendingPivot = false;
            ws.PivotLegIdx = -1;
            Vector3 horizVel = new(vel.X, 0f, vel.Z);
            for (int k = 0; k < n; k++)
            {
                ws.Planted[k] = false;
                ws.IsSwinging[k] = false;
                ws.LastFootForceY[k] = 0f;
                ws.LoadG[k] = 0f;
                ws.SwingTicks[k] = 0;
            }
            for (int k = 0; k <= upToLegIdx; k++)
            {
                var legK = ws.Geom.Legs[k];
                Vector3 hipK = pos + pelvisShift + Vector3.Transform(legK.HipInCom * ws.GeomScale, qTotal);
                float maxRK = legK.MaxLegReach * ws.GeomScale * 0.985f;
                float ankleHK = legK.AnkleH * ws.GeomScale;
                Vector3 restLocalK = new(legK.RestFootXZ.X * ws.GeomScale, 0f, legK.RestFootXZ.Y * ws.GeomScale);
                Vector3 airLeadK = Vector3.Zero;
                float airLiftK = 0f;
                if (ws.Geom.IsArachnidUp)
                {
                    if (curHSpeed > 3.0f)
                    {
                        Vector3 hd = horizVel / curHSpeed;
                        float armAmt = k < 2 ? +0.62f * ws.GeomScale : -0.35f * ws.GeomScale;
                        airLeadK = hd * armAmt;
                    }
                }
                else if (curHSpeed >= 1.5f)
                {
                    Vector3 hd = horizVel / curHSpeed;
                    float runAirBlendK = Math.Clamp((curHSpeed - 1.5f) / 6.0f, 0f, 1f);
                    bool isLeadK = ResolveAirborneLeadLeg(ws, n, k, pos, hd);
                    float maxAirHK = MathF.Min(legK.MaxLegReach * ws.GeomScale * 0.62f, ws.Geom.MaxStepRadius * ws.GeomScale * 0.72f);
                    float fwdAmtK = (isLeadK ? +0.52f : -0.56f) * maxAirHK * runAirBlendK;
                    airLeadK = hd * fwdAmtK;
                    airLiftK = (isLeadK ? +0.20f : -0.02f) * rideH * runAirBlendK;
                }
                Vector3 restWorldK = pos + Vector3.Transform(restLocalK, qYaw) + airLeadK;
                float hangYK = pos.Y - rideH + airLiftK;
                var underK = SampleGroundAt(terrain, gaitWorld, restWorldK.X, restWorldK.Z, pos.Y + 0.5f, 0.14f);
                if (underK.FromStaticBoxOrMesh && (underK.SurfaceY - hangYK) > WalkerState.MaxStepUpM + 0.15f)
                {
                    underK = SampleGroundAt(terrain, null, restWorldK.X, restWorldK.Z, pos.Y + 0.5f, 0.14f);
                }
                Vector3 hangSoleK = new(restWorldK.X, MathF.Max(underK.SurfaceY + 0.03f * ws.GeomScale, hangYK), restWorldK.Z);
                Vector3 deltaK = hangSoleK - soleAtStart[k];
                float maxAirStepK = MathF.Min(1.05f, MathF.Max(0.45f, (MathF.Abs(vel.Y) + curHSpeed) * MathF.Max(safeDt, 1f / 60f) + 0.35f));
                float dLenK = deltaK.Length();
                Vector3 nextSoleK = dLenK > maxAirStepK ? soleAtStart[k] + deltaK * (maxAirStepK / dLenK) : hangSoleK;
                Vector3 nextAnkD = nextSoleK + underK.Normal * ankleHK - hipK;
                float nextAnkLen = nextAnkD.Length();
                if (nextAnkLen > maxRK && nextAnkLen > 1e-4f)
                {
                    nextSoleK = hipK + nextAnkD * (maxRK / nextAnkLen) - underK.Normal * ankleHK;
                }
                ws.FootSole[k] = nextSoleK;
                ws.FootNormal[k] = underK.Normal;
            }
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
            bool grounded,
            bool allowGallopTakeoff = false,
            bool steepAhead = false,
            bool allowNonDiagUrgent = false)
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
                if (allowGallopTakeoff && ws.CurrentDuty < 0.48f && (!ws.Planted[other] || ws.IsSwinging[other]))
                {
                    // Prevent one-foot pogo re-launching on touchdown before stance leg sweeps through its duty window.
                    return ws.Phase[legIdx] >= ws.CurrentDuty * 0.45f;
                }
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

            // Quadruped (n == 4):
            // - Walk/Trot/steep/scramble/reversal: require >= 2 other planted legs (3 on steep) forming a diagonal pair.
            // - Canter/Gallop (CurrentDuty < 0.52 on flat non-scramble/non-reversal): allow >= 1 other planted leg
            //   (or 0 when GallopTakeoffTimer > 0 entering intentional ballistic suspension) and non-diagonal pairs.
            int otherPlanted = 0;
            bool steepSlope = ws.GroundNormal.Y < 0.94f || steepAhead; // > ~20 deg or entering steep ramp
            Span<int> plantedIdx = stackalloc int[4];
            for (int j = 0; j < 4; j++)
            {
                if (j == legIdx) continue;
                if (ws.Planted[j] && !ws.IsSwinging[j])
                {
                    plantedIdx[otherPlanted++] = j;
                }
            }
            bool highSpeedGait = IsQuadCanterOrGallopGait(ws, ws.GroundNormal.Y, ws.HasPendingPivot);
            if (allowGallopTakeoff && highSpeedGait && ws.CurrentDuty < 0.44f && otherPlanted == 0)
            {
                return true;
            }
            int minRequiredOther = steepSlope ? 3 : (highSpeedGait ? 1 : 2);
            if (otherPlanted < minRequiredOther)
            {
                return false;
            }
            if (otherPlanted >= 3)
            {
                return true;
            }

            float omega0 = MathF.Sqrt(WalkerState.ArenaGravity / MathF.Max(0.5f, rideH));
            Vector2 xCp = comXZ + velXZ / (omega0 * 2.5f);
            float maxCorridor = MathF.Max(
                ws.Geom.MaxStepRadius * ws.GeomScale * 2.25f,
                velXZ.Length() / MathF.Max(1f, omega0) + ws.Geom.MaxStepRadius * ws.GeomScale);

            if (otherPlanted == 1)
            {
                int singleIdx = plantedIdx[0];
                Vector2 pSingle = new(ws.FootSole[singleIdx].X, ws.FootSole[singleIdx].Z);
                return Vector2.DistanceSquared(xCp, pSingle) <= maxCorridor * maxCorridor;
            }

            // Exactly 2 other planted legs: Walk/Trot requires diagonal support (0-3 or 1-2);
            // Canter/Gallop allows Transverse fore/hind pairs and Rotary ipsilateral pairs.
            int a = plantedIdx[0];
            int b = plantedIdx[1];
            bool isDiagonal = (a == 0 && b == 3) || (a == 3 && b == 0) ||
                              (a == 1 && b == 2) || (a == 2 && b == 1);
            if (!highSpeedGait && !allowNonDiagUrgent && (ws.QuadGaitAlpha >= 0.30f || ws.Geom.IsArachnidUp) && !ws.HasPendingPivot && !ws.IsScrambling && !isDiagonal)
            {
                return false;
            }

            // Capture Point x_cp must stay within reasonable corridor of support segment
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
            return Vector2.DistanceSquared(xCp, closest) <= maxCorridor * maxCorridor;
        }

        private static float SlerpPhase01(float a, float b, float t) =>
            WrapPhase01(a + ShortestPhaseDiff(b, a) * t);

        private static bool UsesMasterSpiderPhase(WalkerState ws, float slopeNy) =>
            ws.Geom.IsArachnidUp &&
            ws.Geom.LegCount == 4 &&
            slopeNy >= 0.94f &&
            !ws.IsScrambling &&
            !ws.HasPendingPivot;

        private static float GetQuadManifoldPhase(WalkerState ws, int legIdx, float alpha)
        {
            float walk = legIdx switch { 0 => 0.00f, 1 => 0.50f, 2 => 0.25f, _ => 0.75f };
            float trot = (legIdx == 0 || legIdx == 3) ? 0.00f : 0.50f;
            if (ws.Geom.IsArachnidUp)
            {
                // Flat/gentle ground: locked alternating-diagonal pairs (FL+BR vs FR+BL).
                // Steep slopes (ny < 0.94, 3-leg support duty=0.78): ordered 4-beat creep so pairs never collapse.
                return ws.GroundNormal.Y < 0.94f ? walk : trot;
            }
            if (alpha <= 0.30f)
            {
                return SlerpPhase01(walk, trot, Math.Clamp(alpha / 0.30f, 0f, 1f));
            }
            if (alpha <= CanterEntryAlpha)
            {
                return trot;
            }
            bool rightLead = ws.QuadLeadSign >= 0f;
            float canter = rightLead
                ? (legIdx switch { 0 => 0.00f, 1 => 0.72f, 2 => 0.28f, _ => 0.00f })
                : (legIdx switch { 0 => 0.22f, 1 => 0.50f, 2 => 0.50f, _ => 0.78f });
            if (alpha <= 0.75f)
            {
                return SlerpPhase01(trot, canter, Math.Clamp((alpha - CanterEntryAlpha) / 0.25f, 0f, 1f));
            }
            float gallop = ws.Geom.IsArachnidUp
                ? (rightLead
                    ? (legIdx switch { 0 => 0.98f, 1 => 0.72f, 2 => 0.02f, _ => 0.26f })
                    : (legIdx switch { 0 => 0.22f, 1 => 0.48f, 2 => 0.76f, _ => 0.52f }))
                : (rightLead
                    ? (legIdx switch { 0 => 0.98f, 1 => 0.72f, 2 => 0.26f, _ => 0.02f })
                    : (legIdx switch { 0 => 0.22f, 1 => 0.48f, 2 => 0.52f, _ => 0.76f }));
            return SlerpPhase01(canter, gallop, Math.Clamp((alpha - 0.75f) / 0.25f, 0f, 1f));
        }

        private static float ComputeQuadDuty(float alpha, float slopeNy)
        {
            float a = Math.Clamp(alpha, 0f, 1f);
            float flatDuty;
            if (a <= 0.30f)
                flatDuty = 0.72f - (0.72f - 0.64f) * (a / 0.30f);
            else if (a <= CanterEntryAlpha)
                flatDuty = 0.64f - (0.64f - 0.52f) * ((a - 0.30f) / 0.20f);
            else if (a <= 0.75f)
                flatDuty = 0.52f - (0.52f - 0.46f) * ((a - CanterEntryAlpha) / 0.25f);
            else
                flatDuty = 0.46f - (0.46f - 0.36f) * ((a - 0.75f) / 0.25f);

            float steepRamp = Math.Clamp((0.985f - slopeNy) / (0.985f - 0.94f), 0f, 1f);
            return flatDuty + (0.78f - flatDuty) * steepRamp;
        }

        private static float ComputeQuadAlphaTarget(
            WalkerState ws,
            float curHSpeed,
            float maxSpd,
            float groundNy,
            float yawRate,
            float targetYawVel,
            bool steepTerrainDropAhead,
            bool steepRampAhead,
            bool curbAhead,
            bool slopeBelow985Ahead,
            bool reversing,
            bool brakeCmd)
        {
            if (ws.Geom.IsArachnidUp)
            {
                return 0f;
            }
            float spdRatio = curHSpeed / MathF.Max(1f, maxSpd);
            float rawAlpha;
            if (spdRatio <= 0.12f)
                rawAlpha = 0f;
            else if (spdRatio <= 0.40f)
                rawAlpha = 0.30f * ((spdRatio - 0.12f) / 0.28f);
            else if (spdRatio <= 0.652f)
                rawAlpha = 0.30f + 0.20f * ((spdRatio - 0.40f) / 0.252f);
            else if (spdRatio <= 0.84f)
                rawAlpha = CanterEntryAlpha + 0.25f * ((spdRatio - 0.652f) / 0.188f);
            else
                rawAlpha = 0.75f + 0.25f * Math.Clamp((spdRatio - 0.84f) / 0.12f, 0f, 1f);

            bool allowGallopBand = groundNy >= 0.985f && !steepTerrainDropAhead && !steepRampAhead && !curbAhead && !slopeBelow985Ahead &&
                                   !ws.IsScrambling && !reversing && !brakeCmd &&
                                   MathF.Abs(yawRate) <= 0.85f && MathF.Abs(targetYawVel) <= 0.85f &&
                                   (curHSpeed >= maxSpd * 0.94f || (ws.QuadGaitAlpha > 0.70f && curHSpeed >= maxSpd * 0.90f));
            float steepRampNy = ws.Geom.IsArachnidUp ? 0.948f : 0.958f;
            float alphaCap;
            if (groundNy < 0.94f || (groundNy < steepRampNy && steepRampAhead))
                alphaCap = 0f;
            else if (groundNy < 0.985f || steepRampAhead || steepTerrainDropAhead || curbAhead || slopeBelow985Ahead || ws.IsScrambling || reversing)
                alphaCap = 0.48f;
            else if (allowGallopBand)
                alphaCap = 1.00f;
            else
                alphaCap = 0.75f;

            // Schmitt deadband around CanterEntryAlpha (0.50f): enter >= 0.530f, hold >= 0.515f until rawAlpha < 0.44f
            if (ws.QuadGaitAlpha > CanterEntryAlpha)
            {
                if (alphaCap > CanterEntryAlpha && rawAlpha >= 0.44f)
                {
                    return Math.Clamp(MathF.Max(0.515f, rawAlpha), 0.515f, alphaCap);
                }
                return MathF.Min(rawAlpha, MathF.Min(alphaCap, CanterEntryAlpha));
            }

            if (alphaCap <= CanterEntryAlpha || rawAlpha < 0.530f)
            {
                return MathF.Min(rawAlpha, MathF.Min(alphaCap, CanterEntryAlpha));
            }
            return MathF.Min(rawAlpha, alphaCap);
        }

        private static float GetTargetPhaseOffset(WalkerState ws, int i, int j, float steepBlend)
        {
            if (ws.Geom.LegCount == 2)
            {
                return i == j ? 0f : 0.5f;
            }
            float effAlpha = Math.Clamp(ws.QuadGaitAlpha, 0f, 1f) * (1f - Math.Clamp(steepBlend, 0f, 1f));
            if (!IsQuadCanterOrGallopGait(ws, ws.GroundNormal.Y, ws.HasPendingPivot))
            {
                effAlpha = MathF.Min(effAlpha, CanterEntryAlpha);
            }
            float phiI = GetQuadManifoldPhase(ws, i, effAlpha);
            float phiJ = GetQuadManifoldPhase(ws, j, effAlpha);
            return ShortestPhaseDiff(phiI, phiJ);
        }

        private static float ComputeUsableHalfChord(WalkerState ws, int legIdx, float rideH, float crouchM, float slopeNy = 1f)
        {
            var leg = ws.Geom.Legs[legIdx];
            float maxReach = leg.MaxLegReach * ws.GeomScale;
            float hipAboveFoot = MathF.Max(0.2f, rideH - crouchM + (leg.HipInCom.Y - leg.AnkleH) * ws.GeomScale);
            if (slopeNy < 0.985f)
            {
                float slopeSin = MathF.Sqrt(MathF.Max(0f, 1f - slopeNy * slopeNy));
                float hipSpan = MathF.Abs(leg.HipInCom.Z) * ws.GeomScale;
                hipAboveFoot = MathF.Max(0.2f, hipAboveFoot * slopeNy + hipSpan * slopeSin * 0.16f);
            }
            float hReachSq = maxReach * maxReach - hipAboveFoot * hipAboveFoot;
            float hReach = hReachSq > 0.04f ? MathF.Sqrt(hReachSq) : 0.2f;
            float slopeChordScale = slopeNy < 0.985f ? Math.Clamp(0.90f + 0.10f * ((slopeNy - 0.88f) / 0.105f), 0.82f, 1.0f) : 1.0f;
            return MathF.Min(hReach * 0.96f * slopeChordScale, ws.Geom.MaxStepRadius * ws.GeomScale * 1.55f);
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
            float effYawSwing = 0.65f * yawRate + 0.35f * targetYawVel;
            float predYawDelta = effYawSwing * (swingDur * 0.95f);
            Quaternion qPred = Quaternion.Normalize(qYaw * Quaternion.CreateFromAxisAngle(Vector3.UnitY, predYawDelta));
            float slopeNyHere = terrain.SampleNormal(comPos.X, comPos.Z).Ny;
            float activeSlopeNy = MathF.Min(ws.GroundNormal.Y, slopeNyHere);
            Vector3 swingMoveVel = ((ws.Geom.IsArachnidUp || (ws.Geom.LegCount >= 4 && !ws.IsScrambling && slopeNyHere >= 0.985f)) && MathF.Abs(effYawSwing) > 0.05f)
                ? Vector3.Transform(horizVel, Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f * effYawSwing * swingDur))
                : horizVel;
            Vector3 predCom = comPos + swingMoveVel * swingDur;
            float predGroundY = terrain.SampleHeight(predCom.X, predCom.Z);
            if (float.IsFinite(predGroundY) && MathF.Abs(predGroundY - (comPos.Y - rideH)) < 2.5f)
            {
                predCom.Y = predGroundY + rideH;
            }
            Vector3 restWorld = predCom + Vector3.Transform(restLocal, qPred);

            // Per-hip velocity for quadrupeds: vHip_i = effVel + Cross(yawVec, hipXZ_i); keep CoM effVel for bipeds.
            float omega0 = MathF.Sqrt(WalkerState.ArenaGravity / MathF.Max(0.5f, rideH));
            Vector3 effVel = horizVel * 0.80f + desiredHorizVel * 0.20f;
            effVel.Y = 0f;
            Vector3 effHipVel = effVel;
            if (ws.Geom.LegCount >= 4)
            {
                Vector3 hipXZLocal = new(leg.HipInCom.X * ws.GeomScale, 0f, leg.HipInCom.Z * ws.GeomScale);
                Vector3 hipXZPred = Vector3.Transform(hipXZLocal, qPred);
                effHipVel = effVel + Vector3.Cross(new Vector3(0f, effYawSwing, 0f), hipXZPred);
                effHipVel.Y = 0f;
            }

            float duty = GetActiveDuty(ws);
            float nextStanceDur = swingDur * (duty / MathF.Max(0.05f, 1f - duty));
            float halfChord = ComputeUsableHalfChord(ws, legIdx, rideH, crouchM, activeSlopeNy);
            float effSpd = effHipVel.Length();
            float sprintLeadTime = effSpd > 3.0f ? (halfChord * 0.92f) / effSpd : 0f;
            float cpLeadTime = UsesMasterSpiderPhase(ws, ws.GroundNormal.Y)
                ? 0.55f * nextStanceDur
                : MathF.Min(1f / omega0, MathF.Max(0.75f * nextStanceDur, sprintLeadTime));
            Vector3 leadOffset = effHipVel * cpLeadTime;

            // Clamp lead within usable horizontal reach chord relative to touchdown CoM
            float maxStepFrac = (ws.Geom.LegCount == 2 && !ws.IsScrambling && activeSlopeNy >= 0.985f && effSpd > 16.0f) ? 1.12f : 1.05f;
            float maxStep = MathF.Max(0.35f * ws.GeomScale, halfChord * maxStepFrac);
            float leadLen = leadOffset.Length();
            if (leadLen > maxStep && leadLen > 1e-4f)
            {
                leadOffset *= maxStep / leadLen;
            }

            Vector3 leadBaseWorld = restWorld;
            if (ws.Geom.LegCount >= 4 && !ws.Geom.IsArachnidUp && activeSlopeNy < 0.985f)
            {
                float effCrouchSlope = MathF.Max(crouchM, -ws.PelvisOffset.Y);
                Quaternion qPredSlope = Quaternion.Normalize(qPred * Quaternion.CreateFromYawPitchRoll(0f, ws.LeanPitch, ws.LeanRoll));
                Vector3 predHipSlope = predCom + new Vector3(0f, -effCrouchSlope, 0f) + Vector3.Transform(leg.HipInCom * ws.GeomScale, qPredSlope);
                float slopeCenterBlend = Math.Clamp((0.985f - activeSlopeNy) / 0.045f, 0f, 1f);
                float maxNeutralHoriz = MathF.Min(leg.MaxLegReach * ws.GeomScale * 0.50f, halfChord * 0.55f);
                Vector2 hipToRest = new(restWorld.X - predHipSlope.X, restWorld.Z - predHipSlope.Z);
                float hipToRestLen = hipToRest.Length();
                if (hipToRestLen > 1e-4f)
                {
                    float centeredRad = hipToRestLen + (MathF.Min(hipToRestLen, maxNeutralHoriz * 0.72f) - hipToRestLen) * slopeCenterBlend;
                    Vector2 shifted = new Vector2(predHipSlope.X, predHipSlope.Z) + hipToRest * (centeredRad / hipToRestLen);
                    leadBaseWorld.X = shifted.X;
                    leadBaseWorld.Z = shifted.Y;
                }
            }
            if (ws.Geom.IsArachnidUp && !ws.IsScrambling && leg.RestFootXZ.Y < -0.10f && effSpd > 4.5f)
            {
                Vector3 fwdPred = Vector3.Transform(Vector3.UnitZ, qPred);
                float fwdSpeed = Vector3.Dot(effVel, fwdPred);
                if (fwdSpeed > 4.5f)
                {
                    float hindCenterBlend = Math.Clamp((fwdSpeed - 4.5f) / 8.0f, 0f, 1f);
                    float hipMinusRestZ = MathF.Max(0f, (leg.HipInCom.Z - leg.RestFootXZ.Y) * ws.GeomScale);
                    leadBaseWorld += fwdPred * (hipMinusRestZ * 0.65f * hindCenterBlend);
                }
            }
            float tx = leadBaseWorld.X + leadOffset.X;
            float tz = leadBaseWorld.Z + leadOffset.Z;

            // Guard predicted swing target sole in predicted pelvis frame qPred and current pelvis frame qYaw
            // so lateral offset keeps each leg on its own RestFootXZ side of the sagittal midline,
            // and quadruped front/rear legs preserve sagittal ordering during sharp turns/reversals.
            GuardSwingTargetSides(ws, legIdx, comPos, qYaw, predCom, qPred, ref tx, ref tz);

            // Arachnid quadrupeds (e.g. Manticore) must maintain outward radial leg clearance from their own hip
            // (including lateral clearance at touchdown and past the mid-stance hip track during curved turns so inside legs never pass under the hip).
            if (ws.Geom.IsArachnidUp)
            {
                Vector3 predHipXZ = predCom + Vector3.Transform(leg.HipInCom * ws.GeomScale, qPred);
                if (!ws.IsScrambling && terrain.SampleNormal(comPos.X, comPos.Z).Ny >= 0.985f &&
                    effSpd > 2.0f && (MathF.Abs(yawRate) > 0.12f || MathF.Abs(targetYawVel) > 0.12f) && MathF.Abs(leg.RestFootXZ.X) > 0.10f)
                {
                    float effYawAvg = 0.65f * yawRate + 0.35f * targetYawVel;
                    float sideS = leg.RestFootXZ.X >= 0f ? 1f : -1f;
                    float minTurnLatFromHip = 0.85f * ws.GeomScale;
                    Vector3 relPredHip = Vector3.Transform(new Vector3(tx - predHipXZ.X, 0f, tz - predHipXZ.Z), Quaternion.Conjugate(qPred));
                    if (relPredHip.X * sideS < minTurnLatFromHip)
                    {
                        relPredHip.X = sideS * minTurnLatFromHip;
                        Vector3 shiftedPred = predHipXZ + Vector3.Transform(relPredHip, qPred);
                        tx = shiftedPred.X;
                        tz = shiftedPred.Z;
                    }
                    float midDt = MathF.Min(0.20f, 0.55f * nextStanceDur);
                    Quaternion qMidStance = Quaternion.Normalize(qPred * Quaternion.CreateFromAxisAngle(Vector3.UnitY, effYawAvg * midDt));
                    Vector3 arcVel = Vector3.Transform(effVel, Quaternion.CreateFromAxisAngle(Vector3.UnitY, effYawAvg * (swingDur + 0.5f * midDt)));
                    Vector3 midHipXZ = predCom + arcVel * midDt + Vector3.Transform(leg.HipInCom * ws.GeomScale, qMidStance);
                    Vector3 relMidHip = Vector3.Transform(new Vector3(tx - midHipXZ.X, 0f, tz - midHipXZ.Z), Quaternion.Conjugate(qMidStance));
                    if (relMidHip.X * sideS < minTurnLatFromHip)
                    {
                        relMidHip.X = sideS * minTurnLatFromHip;
                        Vector3 shifted = midHipXZ + Vector3.Transform(relMidHip, qMidStance);
                        tx = shifted.X;
                        tz = shifted.Z;
                    }
                    if (!IsQuadCanterOrGallopGait(ws, ws.GroundNormal.Y, ws.HasPendingPivot) && ws.GroundNormal.Y >= 0.985f)
                    {
                        float endDt = MathF.Min(0.32f, 0.92f * nextStanceDur);
                        Quaternion qEndStance = Quaternion.Normalize(qPred * Quaternion.CreateFromAxisAngle(Vector3.UnitY, effYawAvg * endDt));
                        Vector3 endArcVel = Vector3.Transform(effVel, Quaternion.CreateFromAxisAngle(Vector3.UnitY, effYawAvg * (swingDur + 0.5f * endDt)));
                        Vector3 endHipXZ = predCom + endArcVel * endDt + Vector3.Transform(leg.HipInCom * ws.GeomScale, qEndStance);
                        Vector3 relEndHip = Vector3.Transform(new Vector3(tx - endHipXZ.X, 0f, tz - endHipXZ.Z), Quaternion.Conjugate(qEndStance));
                        float minEndLatFromHip = 0.85f * ws.GeomScale;
                        if (relEndHip.X * sideS < minEndLatFromHip)
                        {
                            relEndHip.X = sideS * minEndLatFromHip;
                            Vector3 shiftedEnd = endHipXZ + Vector3.Transform(relEndHip, qEndStance);
                            tx = shiftedEnd.X;
                            tz = shiftedEnd.Z;
                        }
                    }
                }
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
            Quaternion qPredChk = (ws.Geom.IsArachnidUp || (ws.Geom.LegCount >= 4 && ws.GroundNormal.Y >= 0.985f))
                ? Quaternion.Normalize(qPred * Quaternion.CreateFromYawPitchRoll(0f, ws.LeanPitch, ws.LeanRoll))
                : qPred;
            Vector3 predHipChk = predCom + new Vector3(0f, -effCrouch, 0f) + Vector3.Transform(leg.HipInCom * ws.GeomScale, qPredChk);
            bool isCanterTarget = IsQuadCanterOrGallopGait(ws, ws.GroundNormal.Y, ws.HasPendingPivot);
            float maxRPrim = leg.MaxLegReach * ws.GeomScale * 0.94f;
            float maxRChk = leg.MaxLegReach * ws.GeomScale * 0.90f;
            float ankleHChk = leg.AnkleH * ws.GeomScale;
            var hit = SampleGroundAt(terrain, world, tx, tz, predCom.Y + 0.65f, 0.14f);
            float minWalkNy = ws.IsScrambling ? ContenderScramble.WalkerHardWallNormalY : WalkerState.MaxCliffGuardNormalY;
            float baseFootY = predCom.Y - rideH;
            Vector3 primSoleChk = new(tx, hit.SurfaceY, tz);
            if (!ws.IsScrambling && ws.Geom.LegCount >= 4 && !ws.Geom.IsArachnidUp && !isCanterTarget && ws.GroundNormal.Y >= 0.985f && MathF.Abs(effYawSwing) > 0.25f && hit.Hit && hit.Normal.Y >= 0.985f)
            {
                float turnMaxRPrim = leg.MaxLegReach * ws.GeomScale * (duty >= 0.61f ? 0.90f : 0.94f);
                Vector3 deltaPrim = primSoleChk + hit.Normal * ankleHChk - predHipChk;
                if (deltaPrim.LengthSquared() > turnMaxRPrim * turnMaxRPrim)
                {
                    float dyPrim = deltaPrim.Y;
                    float remHorizSq = turnMaxRPrim * turnMaxRPrim - dyPrim * dyPrim;
                    float hDist = MathF.Sqrt(deltaPrim.X * deltaPrim.X + deltaPrim.Z * deltaPrim.Z);
                    if (remHorizSq > 0.04f && hDist > 1e-4f)
                    {
                        float maxH = MathF.Sqrt(remHorizSq);
                        float scaleH = maxH / hDist;
                        tx = predHipChk.X + (tx - predHipChk.X) * scaleH;
                        tz = predHipChk.Z + (tz - predHipChk.Z) * scaleH;
                        hit = SampleGroundAt(terrain, world, tx, tz, predCom.Y + 0.65f, 0.14f);
                        primSoleChk = new(tx, hit.SurfaceY, tz);
                    }
                }
            }
            else if (UsesMasterSpiderPhase(ws, ws.GroundNormal.Y) && hit.Hit && hit.Normal.Y >= 0.94f)
            {
                // Keep spider-crawl touchdowns centered inside the usable stride chord (<= 0.84 * MaxLegReach)
                // so a freshly planted leg never triggers immediate back-to-back reachUrgent re-lifts.
                float spiderMaxRPrim = leg.MaxLegReach * ws.GeomScale * 0.82f;
                Vector3 deltaPrim = primSoleChk + hit.Normal * ankleHChk - predHipChk;
                if (deltaPrim.LengthSquared() > spiderMaxRPrim * spiderMaxRPrim)
                {
                    float dyPrim = deltaPrim.Y;
                    float remHorizSq = spiderMaxRPrim * spiderMaxRPrim - dyPrim * dyPrim;
                    float hDist = MathF.Sqrt(deltaPrim.X * deltaPrim.X + deltaPrim.Z * deltaPrim.Z);
                    if (remHorizSq > 0.04f && hDist > 1e-4f)
                    {
                        float maxH = MathF.Sqrt(remHorizSq);
                        float scaleH = maxH / hDist;
                        tx = predHipChk.X + (tx - predHipChk.X) * scaleH;
                        tz = predHipChk.Z + (tz - predHipChk.Z) * scaleH;
                        hit = SampleGroundAt(terrain, world, tx, tz, predCom.Y + 0.65f, 0.14f);
                        primSoleChk = new(tx, hit.SurfaceY, tz);
                    }
                }
            }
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

            // Re-enforce lateral midline & quad front/rear sagittal clearance after arachnid/probe fallbacks
            // so restWorld / inward recovery never crosses the current pelvis midline under large predYawDelta.
            float preGuardTx = tx, preGuardTz = tz;
            GuardSwingTargetSides(ws, legIdx, comPos, qYaw, predCom, qPred, ref tx, ref tz);
            if (MathF.Abs(tx - preGuardTx) > 1e-4f || MathF.Abs(tz - preGuardTz) > 1e-4f)
            {
                var reHit = SampleGroundAt(terrain, world, tx, tz, predCom.Y + 0.65f, 0.14f);
                if (reHit.FromStaticBoxOrMesh && (reHit.SurfaceY - baseFootY) > WalkerState.MaxStepUpM + 0.10f)
                {
                    reHit = SampleGroundAt(terrain, null, tx, tz, predCom.Y + 0.65f, 0.14f);
                }
                if (reHit.Hit)
                {
                    hit = reHit;
                }
            }

            Vector3 targetSole = new(tx, hit.SurfaceY, tz);
            targetNormal = hit.Normal;

            // Ensure target sole is strictly inside 3D reach at predicted crouched touchdown hip
            float effPredCrouch = MathF.Max(crouchM, -ws.PelvisOffset.Y);
            Vector3 predHip = predCom + new Vector3(0f, -effPredCrouch, 0f) + Vector3.Transform(leg.HipInCom * ws.GeomScale, qPredChk);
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

        private static void GuardSwingTargetSides(
            WalkerState ws,
            int legIdx,
            Vector3 comPos,
            Quaternion qYaw,
            Vector3 predCom,
            Quaternion qPred,
            ref float tx,
            ref float tz)
        {
            var leg = ws.Geom.Legs[legIdx];
            if (MathF.Abs(leg.RestFootXZ.X) > 0.10f)
            {
                float sideSign = leg.RestFootXZ.X >= 0f ? 1f : -1f;
                float minLatClear = MathF.Max((ws.Geom.LegCount == 2 ? 0.24f : 0.20f) * ws.GeomScale, MathF.Abs(leg.RestFootXZ.X) * ws.GeomScale * 0.35f);
                Vector3 targetRelPred = Vector3.Transform(new Vector3(tx - predCom.X, 0f, tz - predCom.Z), Quaternion.Conjugate(qPred));
                if (targetRelPred.X * sideSign < minLatClear)
                {
                    targetRelPred.X = sideSign * minLatClear;
                    Vector3 guardedPred = predCom + Vector3.Transform(targetRelPred, qPred);
                    tx = guardedPred.X;
                    tz = guardedPred.Z;
                }
                if (ws.IsScrambling || ws.Geom.LegCount == 2)
                {
                    Vector3 midCom = 0.5f * (comPos + predCom);
                    Quaternion qMid = Quaternion.Slerp(qYaw, qPred, 0.5f);
                    Vector3 targetRelMid = Vector3.Transform(new Vector3(tx - midCom.X, 0f, tz - midCom.Z), Quaternion.Conjugate(qMid));
                    if (targetRelMid.X * sideSign < minLatClear)
                    {
                        targetRelMid.X = sideSign * minLatClear;
                        Vector3 guardedMid = midCom + Vector3.Transform(targetRelMid, qMid);
                        tx = guardedMid.X;
                        tz = guardedMid.Z;
                    }
                }
                Vector3 targetRelCurr = Vector3.Transform(new Vector3(tx - comPos.X, 0f, tz - comPos.Z), Quaternion.Conjugate(qYaw));
                float minCurrLat = ws.IsScrambling
                    ? minLatClear
                    : (ws.Geom.LegCount == 2
                        ? MathF.Max(0.21f * ws.GeomScale, MathF.Abs(leg.RestFootXZ.X) * ws.GeomScale * 0.30f)
                        : MathF.Max(0.10f * ws.GeomScale, MathF.Abs(leg.RestFootXZ.X) * ws.GeomScale * 0.10f));
                if (targetRelCurr.X * sideSign < minCurrLat)
                {
                    targetRelCurr.X = sideSign * minCurrLat;
                    Vector3 guardedCurr = comPos + Vector3.Transform(targetRelCurr, qYaw);
                    tx = guardedCurr.X;
                    tz = guardedCurr.Z;
                }
            }

            if (ws.Geom.LegCount == 4 && MathF.Abs(leg.RestFootXZ.Y) > 0.10f)
            {
                // Guard quad front/rear sagittal ordering during turns & reversals without clipping normal forward sprint lead
                Quaternion qDelta = Quaternion.Normalize(Quaternion.Conjugate(qYaw) * qPred);
                float predYawDelta = 2f * MathF.Atan2(qDelta.Y, qDelta.W);
                Vector3 fwdCurr = Vector3.Transform(Vector3.UnitZ, qYaw);
                float comFwdStep = Vector3.Dot(predCom - comPos, fwdCurr);
                if (ws.IsScrambling || comFwdStep < 0.50f || MathF.Abs(predYawDelta) > 0.32f)
                {
                    bool isFront = leg.RestFootXZ.Y >= 0f;
                    int partnerIdx = legIdx ^ 2;
                    Vector3 partnerSole = ws.FootSole[partnerIdx];
                    float minOwnSag = 0.15f * ws.GeomScale;
                    float minSagGap = 0.35f * ws.GeomScale;
                    float restY = leg.RestFootXZ.Y * ws.GeomScale;

                    Vector3 targetRelPred = Vector3.Transform(new Vector3(tx - predCom.X, 0f, tz - predCom.Z), Quaternion.Conjugate(qPred));
                    if (isFront && targetRelPred.Z < minOwnSag)
                    {
                        targetRelPred.Z = minOwnSag;
                        Vector3 gp = predCom + Vector3.Transform(targetRelPred, qPred);
                        tx = gp.X;
                        tz = gp.Z;
                    }
                    else if (!isFront && targetRelPred.Z > -minOwnSag)
                    {
                        targetRelPred.Z = -minOwnSag;
                        Vector3 gp = predCom + Vector3.Transform(targetRelPred, qPred);
                        tx = gp.X;
                        tz = gp.Z;
                    }

                    Vector3 partnerRelCurr = Vector3.Transform(new Vector3(partnerSole.X - comPos.X, 0f, partnerSole.Z - comPos.Z), Quaternion.Conjugate(qYaw));
                    Vector3 targetRelCurr = Vector3.Transform(new Vector3(tx - comPos.X, 0f, tz - comPos.Z), Quaternion.Conjugate(qYaw));
                    if (isFront)
                    {
                        float minCurrZ = MathF.Max(minOwnSag, MathF.Min(restY * 0.85f, partnerRelCurr.Z + minSagGap));
                        if (targetRelCurr.Z < minCurrZ)
                        {
                            targetRelCurr.Z = minCurrZ;
                            Vector3 gc = comPos + Vector3.Transform(targetRelCurr, qYaw);
                            tx = gc.X;
                            tz = gc.Z;
                        }
                    }
                    else
                    {
                        float maxCurrZ = MathF.Min(-minOwnSag, MathF.Max(restY * 0.85f, partnerRelCurr.Z - minSagGap));
                        if (targetRelCurr.Z > maxCurrZ)
                        {
                            targetRelCurr.Z = maxCurrZ;
                            Vector3 gc = comPos + Vector3.Transform(targetRelCurr, qYaw);
                            tx = gc.X;
                            tz = gc.Z;
                        }
                    }
                }
            }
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

            // 2. External blast impulse detection (ignore normal uphill slope-following vertical velocity and intentional gallop takeoff/flight)
            float slopeExpectedVy = MathF.Max(0f, -(vel.X * groundN.X + vel.Z * groundN.Z) / MathF.Max(0.45f, groundN.Y));
            float rampAwareExpectedVy = slopeExpectedVy;
            if (!ws.PendingExternalImpulse && vel.Y > slopeExpectedVy + 2.5f && (vel.X * vel.X + vel.Z * vel.Z) > 4.0f)
            {
                Vector3 vDirBlast = Vector3.Normalize(new Vector3(vel.X, 0f, vel.Z));
                float leadProbeD = MathF.Max(1.0f, radius + 0.35f);
                var rampBlastHit = SampleGroundAt(terrain, allowStaticWorldSweep ? world : null, pos.X + vDirBlast.X * leadProbeD, pos.Z + vDirBlast.Z * leadProbeD, pos.Y + 0.75f, 0.20f);
                if (rampBlastHit.Hit && rampBlastHit.Normal.Y >= 0.642788f && (pos.Y - (rideH + radius * 0.35f)) - groundY <= 0.40f)
                {
                    float aheadVy = MathF.Max(0f, -(vel.X * rampBlastHit.Normal.X + vel.Z * rampBlastHit.Normal.Z) / MathF.Max(0.45f, rampBlastHit.Normal.Y));
                    if (aheadVy > rampAwareExpectedVy) rampAwareExpectedVy = aheadVy;
                }
            }
            bool hoistRangeVy = (scrambleCommanded || ws.IsScrambling || ws.IsScrambleClimbing) &&
                                vel.Y <= ContenderScramble.WalkerHoistPostStepCapVy + 0.25f;
            bool externalImpulse = ws.PendingExternalImpulse ||
                                   (!ws.InGallopSuspension && ws.GallopTakeoffTimer <= 0f && !hoistRangeVy && ws.PostStepGrounded &&
                                    vel.Y > ws.PostStepVelY + 1.40f &&
                                    vel.Y > rampAwareExpectedVy + 3.2f);
            ws.PreStepHadUpwardImpulse = externalImpulse;
            ws.PendingExternalImpulse = false;
            if (externalImpulse)
            {
                ws.BlastArcMaxVy = ws.InExternalBlastArc ? MathF.Max(ws.BlastArcMaxVy, vel.Y) : vel.Y;
                ws.InExternalBlastArc = true;
                ws.InGallopSuspension = false;
                ws.GallopTakeoffTimer = 0f;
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
            Vector3 chassisFwd = Vector3.Transform(Vector3.UnitZ, qYaw);
            chassisFwd.Y = 0f;
            if (chassisFwd.LengthSquared() > 1e-4f) chassisFwd = Vector3.Normalize(chassisFwd);
            bool velocityReversal = curHSpeed > 0.8f && desHSpeed > 0.5f &&
                                    Vector3.Dot(horizVel, desHoriz) < -0.25f * curHSpeed * desHSpeed;
            bool drivingBackward = (desHSpeed > 0.25f && Vector3.Dot(desHoriz, chassisFwd) < -0.15f * desHSpeed) ||
                                   (curHSpeed > 0.8f && Vector3.Dot(horizVel, chassisFwd) < -0.25f * curHSpeed);
            bool reversing = velocityReversal || drivingBackward;
            Vector3 velDir = curHSpeed > 0.35f ? Vector3.Normalize(horizVel) : Vector3.Transform(Vector3.UnitZ, qYaw);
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
            bool probeVelSeparately = curHSpeed > 0.35f && Vector3.Dot(velDir, probeDir) < 0.92f;
            var velNearAheadHit = probeVelSeparately
                ? SampleGroundAt(terrain, queryWorld, pos.X + velDir.X * nearAheadDist, pos.Z + velDir.Z * nearAheadDist, pos.Y + 0.85f, 0.16f)
                : nearAheadHit;
            bool steepSlopePresent = groundN.Y < WalkerState.MaxWalkableNormalY ||
                                     (nearAheadHit.Hit && nearAheadHit.Normal.Y < WalkerState.MaxWalkableNormalY) ||
                                     (probeVelSeparately && velNearAheadHit.Hit && velNearAheadHit.Normal.Y < WalkerState.MaxWalkableNormalY);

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

            // Enforce centripetal yaw-velocity coupling so walkers never out-spin stance-foot lateral traction
            float maxCentripetalYaw = MatchRules.ComputeWalkerMaxCentripetalYawRate(
                spec, curHSpeed, grid.ComputeTurnRate(), gripScale: 1f, isScrambling: ws.IsScrambling);
            targetYawVel = Math.Clamp(targetYawVel, -maxCentripetalYaw, maxCentripetalYaw);

            // 4. Grounding state transition (respecting blast arcs & forbidding !Grounded while underground)
            float minGroundNy = ws.IsScrambling
                ? ContenderScramble.WalkerHardWallNormalY
                : (ws.WasGrounded ? 0.642788f : WalkerState.MaxCliffGuardNormalY);
            if (ws.InExternalBlastArc)
            {
                ws.InGallopSuspension = false;
                ws.GallopTakeoffTimer = 0f;
                if ((vel.Y <= 0.15f && centerHit.Hit && groundN.Y >= minGroundNy && bottomClearance <= 0.24f) ||
                    (centerHit.Hit && bottomClearance <= 0.0f))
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
            else if (ws.InGallopSuspension)
            {
                bool trailingHindReady = false;
                int readyStartLeg = n >= 4 ? 2 : 0;
                for (int h = readyStartLeg; h < n; h++)
                {
                    if (ws.IsSwinging[h] && ws.SwingTicks[h] >= 1)
                    {
                        float uH = ws.SwingElapsed[h] / MathF.Max(0.050f, ws.SwingDuration[h]);
                        if (uH >= 0.85f || ws.Phase[h] >= 0.94f)
                        {
                            trailingHindReady = true;
                            break;
                        }
                    }
                    else if (!ws.IsSwinging[h] && ws.Phase[h] < 0.15f)
                    {
                        trailingHindReady = true;
                        break;
                    }
                }
                bool anySwingTimedOut = false;
                float swingTimeout = n == 2 ? 0.44f : 0.31f;
                for (int k = 0; k < n; k++)
                {
                    if (ws.IsSwinging[k] && ws.SwingElapsed[k] >= swingTimeout)
                    {
                        anySwingTimedOut = true;
                        break;
                    }
                }
                bool isBipedFlightLanding = n == 2;
                bool gallopTouchdown = !ws.IsScrambling && centerHit.Hit && groundN.Y >= minGroundNy &&
                                       ((vel.Y <= (isBipedFlightLanding ? 0.05f : 0.25f) &&
                                         bottomClearance <= (isBipedFlightLanding ? 0.18f : 0.30f) &&
                                         (trailingHindReady || anySwingTimedOut)) ||
                                        (vel.Y <= 0f && bottomClearance <= 0.03f));
                if (gallopTouchdown)
                {
                    ws.InGallopSuspension = false;
                    ws.GallopTakeoffTimer = 0f;
                    ws.Grounded = true;
                    ws.IsAirborne = false;
                    ws.ImpactVelY = MathF.Min(0f, vel.Y);
                }
                else if (ws.IsScrambling || !centerHit.Hit || groundN.Y < minGroundNy || bottomClearance > 0.75f)
                {
                    ws.InGallopSuspension = false;
                    ws.GallopTakeoffTimer = 0f;
                    ws.Grounded = false;
                    ws.IsAirborne = true;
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
                if (!nowGrounded && centerHit.Hit && bottomClearance <= 0.10f)
                {
                    nowGrounded = true;
                }
                if (!nowGrounded && !ws.InExternalBlastArc && queryWorld is not null &&
                    MathF.Abs(vel.Y) <= 1.2f && bottomClearance > maxClear)
                {
                    if (ProbeStaticFloorNear(world, terrain, lane, pos, radius, halfLength, 0.55f, minGroundNy, out float capFloorY, out Vector3 capFloorN, includeHeightfield: true) &&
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
                    if (legReachOk >= ComputeMinSupport(ws, groundN.Y, reversing))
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
                if (ws.InGallopSuspension)
                {
                    float suspDuty = GetActiveDuty(ws);
                    float suspFreq = ComputeMaxCycleFreqHz(ws.Geom, ws.GeomScale, isSprinting: true);
                    for (int i = 0; i < n; i++)
                    {
                        ws.Planted[i] = false;
                        ws.LastFootForceY[i] = 0f;
                        ws.LoadG[i] = 0f;
                        if (ws.IsSwinging[i])
                        {
                            float u = Math.Clamp(ws.SwingElapsed[i] / MathF.Max(0.12f, ws.SwingDuration[i]), 0f, 1f);
                            ws.Phase[i] = WrapPhase01(suspDuty + (1f - suspDuty) * u);
                        }
                        else
                        {
                            ws.Phase[i] = WrapPhase01(ws.Phase[i] + suspFreq * dt);
                        }
                        float ang = MathF.Tau * ws.Phase[i];
                        ws.PhaseVec[i] = new Vector2(MathF.Sin(ang), MathF.Cos(ang)) * ws.PhaseAmplitude[i];
                    }
                    ws.GallopTakeoffTimer = MathF.Max(0f, ws.GallopTakeoffTimer - dt);
                }
                else
                {
                    // Preserve momentum-driven running pose on fast airborne bump-jumps; only decay gently
                    // toward neutral standing rest pose when genuinely hovering/falling nearly stationary.
                    bool movingAirborne = curHSpeed >= 2.0f;
                    float targetAirAmp = movingAirborne
                        ? Math.Clamp(curHSpeed / MathF.Max(4.0f, spec.MaxSpeed * 0.25f), 0.55f, 1.0f)
                        : 0f;
                    for (int i = 0; i < n; i++)
                    {
                        ws.Planted[i] = false;
                        ws.IsSwinging[i] = false;
                        ws.LastFootForceY[i] = 0f;
                        ws.LoadG[i] = 0f;
                        if (movingAirborne)
                        {
                            float holdAmp = MathF.Max(ws.PhaseAmplitude[i], targetAirAmp);
                            ws.PhaseAmplitude[i] = ws.PhaseAmplitude[i] + (holdAmp - ws.PhaseAmplitude[i]) * MathF.Min(1f, 6f * dt);
                        }
                        else
                        {
                            ws.PhaseAmplitude[i] = MathF.Max(0f, ws.PhaseAmplitude[i] - 1.2f * dt);
                        }
                        float ang = MathF.Tau * ws.Phase[i];
                        ws.PhaseVec[i] = new Vector2(MathF.Sin(ang), MathF.Cos(ang)) * ws.PhaseAmplitude[i];
                    }
                }
                ws.PrevVelY = vel.Y;
                ws.PrevHorizVel = horizVel;
                return;
            }

            // Just landed from airborne: ALWAYS keep at least minSupport (1 biped / 1 quad Canter-Gallop / 2 quad Walk-Trot) closest-to-ground feet planted;
            // only remaining feet still high above a steep drop (or mid-swing on sequential gallop touchdown) continue swinging smoothly!
            if (!ws.WasGrounded && ws.Grounded)
            {
                int minSupportLand = ComputeMinSupport(ws, groundN.Y, reversing);
                Span<float> landYs = stackalloc float[4];
                Span<float> landDists = stackalloc float[4];
                Span<Vector3> landNormals = stackalloc Vector3[4];
                Span<bool> willPlant = stackalloc bool[4];
                Span<bool> keepExistingSwing = stackalloc bool[4];
                int plantedOnLand = 0;
                bool sequentialGallopLand = IsQuadCanterOrGallopGait(ws, groundN.Y, reversing || ws.HasPendingPivot) ||
                                            (n == 2 && ws.CurrentDuty < 0.48f);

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
                    if (sequentialGallopLand && ws.IsSwinging[i])
                    {
                        float uSw = ws.SwingElapsed[i] / MathF.Max(0.050f, ws.SwingDuration[i]);
                        if (uSw >= 0.90f && landDists[i] <= 0.75f)
                        {
                            willPlant[i] = true;
                            plantedOnLand++;
                        }
                        else
                        {
                            willPlant[i] = false;
                            keepExistingSwing[i] = true;
                        }
                    }
                    else if (landDists[i] <= 0.75f)
                    {
                        willPlant[i] = true;
                        plantedOnLand++;
                    }
                    else
                    {
                        willPlant[i] = false;
                    }
                }

                // Enforce Hard Support Invariant on touchdown: promote closest-to-ground (or most-progressed swing) feet until plantedOnLand >= minSupportLand
                while (plantedOnLand < minSupportLand)
                {
                    int bestIdx = -1;
                    float bestScore = float.NegativeInfinity;
                    for (int i = 0; i < n; i++)
                    {
                        if (!willPlant[i])
                        {
                            float score = sequentialGallopLand && ws.IsSwinging[i]
                                ? (ws.SwingElapsed[i] / MathF.Max(0.050f, ws.SwingDuration[i])) + (i >= 2 ? 0.12f : 0f) - landDists[i] * 0.25f
                                : -landDists[i];
                            if (score > bestScore)
                            {
                                bestScore = score;
                                bestIdx = i;
                            }
                        }
                    }
                    if (bestIdx < 0) break;
                    willPlant[bestIdx] = true;
                    keepExistingSwing[bestIdx] = false;
                    plantedOnLand++;
                }

                int genuinelyGroundedLand = 0;
                for (int i = 0; i < n; i++)
                {
                    if (willPlant[i] && landDists[i] <= 0.75f) genuinelyGroundedLand++;
                }
                for (int i = 0; i < n; i++)
                {
                    bool swingToGround = !willPlant[i] && !keepExistingSwing[i];
                    if (willPlant[i])
                    {
                        Vector3 plantSole = new(ws.FootSole[i].X, landYs[i], ws.FootSole[i].Z);
                        Vector3 plantN = landNormals[i];
                        bool reachedGround = landDists[i] <= 0.75f;
                            bool fastSteepLand = n >= 4 && !centerHit.FromStaticBoxOrMesh && groundN.Y < 0.94f && (vel.X * vel.X + vel.Z * vel.Z) > 64f;
                            if (n >= 4 && reachedGround)
                            {
                                var legReachChk = ws.Geom.Legs[i];
                                float safeLandR = legReachChk.MaxLegReach * ws.GeomScale * (fastSteepLand ? 0.88f : 0.94f);
                                float ankleHLChk = legReachChk.AnkleH * ws.GeomScale;
                                Quaternion qLandChk = Quaternion.Normalize(qYaw * Quaternion.CreateFromYawPitchRoll(0f, ws.LeanPitch, ws.LeanRoll));
                                Vector3 hipLandChk = pos + ((ws.Geom.IsArachnidUp || !centerHit.FromStaticBoxOrMesh) ? vel * MathF.Max(0f, dt) : Vector3.Zero) + Vector3.Transform(ws.PelvisOffset, qYaw) + Vector3.Transform(legReachChk.HipInCom * ws.GeomScale, qLandChk);
                                if ((plantSole + plantN * ankleHLChk - hipLandChk).LengthSquared() > safeLandR * safeLandR)
                                {
                                    bool pulledReach = false;
                                    for (int s = 1; s <= 8; s++)
                                    {
                                        float f = s * 0.125f;
                                        float lx = plantSole.X + (hipLandChk.X - plantSole.X) * f;
                                        float lz = plantSole.Z + (hipLandChk.Z - plantSole.Z) * f;
                                        var lHit = SampleGroundAt(terrain, queryWorld, lx, lz, pos.Y + 0.5f, 0.08f);
                                        if (lHit.FromStaticBoxOrMesh && (lHit.SurfaceY - (pos.Y - rideH)) > WalkerState.MaxStepUpM + 0.15f)
                                            lHit = SampleGroundAt(terrain, null, lx, lz, pos.Y + 0.5f, 0.08f);
                                        Vector3 lCand = new(lx, lHit.SurfaceY, lz);
                                        if (Vector3.Distance(lCand, ws.FootSole[i]) <= 1.50f * MathF.Max(1f, ws.GeomScale) &&
                                            (lCand + lHit.Normal * ankleHLChk - hipLandChk).LengthSquared() <= safeLandR * safeLandR &&
                                            IsSoleOnSurface(lCand, terrain, queryWorld, 0.14f))
                                        {
                                            plantSole = lCand;
                                            plantN = lHit.Normal;
                                            pulledReach = true;
                                            break;
                                        }
                                    }
                                    if (!pulledReach)
                                    {
                                        reachedGround = false;
                                        genuinelyGroundedLand--;
                                    }
                                }
                            }
                        if (!reachedGround)
                        {
                            // Airborne foot was hanging over a steep drop: plant cleanly under rest-foot XZ if within 1-tick bound & 3D reach, else clamp/swing
                            var legL = ws.Geom.Legs[i];
                            float maxLandR = legL.MaxLegReach * ws.GeomScale * 0.96f;
                            float ankleHL = legL.AnkleH * ws.GeomScale;
                            Quaternion qLandTotal = Quaternion.Normalize(qYaw * Quaternion.CreateFromYawPitchRoll(0f, ws.LeanPitch, ws.LeanRoll));
                            Vector3 hipLand = pos + Vector3.Transform(ws.PelvisOffset, qYaw) + Vector3.Transform(legL.HipInCom * ws.GeomScale, qLandTotal);
                            Vector3 restWorldL = pos + Vector3.Transform(new Vector3(legL.RestFootXZ.X * ws.GeomScale, 0f, legL.RestFootXZ.Y * ws.GeomScale), qYaw);
                            var restHit = SampleGroundAt(terrain, queryWorld, restWorldL.X, restWorldL.Z, pos.Y + 0.5f, 0.14f);
                            if (restHit.FromStaticBoxOrMesh && (restHit.SurfaceY - (pos.Y - rideH)) > WalkerState.MaxStepUpM + 0.15f)
                            {
                                restHit = SampleGroundAt(terrain, null, restWorldL.X, restWorldL.Z, pos.Y + 0.5f, 0.14f);
                            }
                            float restY = restHit.SurfaceY;
                            Vector3 restCand = new(restWorldL.X, restY, restWorldL.Z);
                            float maxAirLandDisp = groundN.Y < 0.94f ? 1.85f : 0.90f;
                            if (Vector3.Distance(restCand, ws.FootSole[i]) <= maxAirLandDisp &&
                                (restCand + restHit.Normal * ankleHL - hipLand).LengthSquared() <= maxLandR * maxLandR &&
                                IsSoleOnSurface(restCand, terrain, queryWorld, 0.14f))
                            {
                                plantSole = restCand;
                                plantN = restHit.Normal;
                                reachedGround = true;
                            }
                            else
                            {
                                // Search along ground toward hipLand / chassis center for a grounded & reachable landing point
                                float underPosY = terrain.SampleHeight(pos.X, pos.Z);
                                Vector3 underPosCand = new(pos.X, underPosY, pos.Z);
                                Vector3 bestLand = Vector3.Distance(underPosCand, ws.FootSole[i]) < Vector3.Distance(plantSole, ws.FootSole[i])
                                    ? underPosCand
                                    : plantSole;
                                bool foundBoundedLand = Vector3.Distance(bestLand, ws.FootSole[i]) <= maxAirLandDisp &&
                                                        (bestLand + plantN * ankleHL - hipLand).LengthSquared() <= maxLandR * maxLandR &&
                                                        IsSoleOnSurface(bestLand, terrain, queryWorld, 0.14f);
                                if (!foundBoundedLand)
                                {
                                    for (int s = 1; s <= 8; s++)
                                    {
                                        float f = s * 0.125f;
                                        float lx = ws.FootSole[i].X + (hipLand.X - ws.FootSole[i].X) * f;
                                        float lz = ws.FootSole[i].Z + (hipLand.Z - ws.FootSole[i].Z) * f;
                                        var lHit = SampleGroundAt(terrain, queryWorld, lx, lz, pos.Y + 0.5f, 0.08f);
                                        if (lHit.FromStaticBoxOrMesh && (lHit.SurfaceY - (pos.Y - rideH)) > WalkerState.MaxStepUpM + 0.15f)
                                            lHit = SampleGroundAt(terrain, null, lx, lz, pos.Y + 0.5f, 0.08f);
                                        Vector3 lCand = new(lx, lHit.SurfaceY, lz);
                                        if (Vector3.Distance(lCand, ws.FootSole[i]) <= maxAirLandDisp &&
                                            (lCand + lHit.Normal * ankleHL - hipLand).LengthSquared() <= maxLandR * maxLandR &&
                                            IsSoleOnSurface(lCand, terrain, queryWorld, 0.14f))
                                        {
                                            bestLand = lCand;
                                            plantN = lHit.Normal;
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
                                        var lHit = SampleGroundAt(terrain, queryWorld, lx, lz, pos.Y + 0.5f, 0.08f);
                                        if (lHit.FromStaticBoxOrMesh && (lHit.SurfaceY - (pos.Y - rideH)) > WalkerState.MaxStepUpM + 0.15f)
                                            lHit = SampleGroundAt(terrain, null, lx, lz, pos.Y + 0.5f, 0.08f);
                                        Vector3 lCand = new(lx, lHit.SurfaceY, lz);
                                        if (Vector3.Distance(lCand, ws.FootSole[i]) <= maxAirLandDisp &&
                                            (lCand + lHit.Normal * ankleHL - hipLand).LengthSquared() <= maxLandR * maxLandR &&
                                            IsSoleOnSurface(lCand, terrain, queryWorld, 0.14f))
                                        {
                                            bestLand = lCand;
                                            plantN = lHit.Normal;
                                            foundBoundedLand = true;
                                            break;
                                        }
                                    }
                                }
                                if (foundBoundedLand)
                                {
                                    plantSole = bestLand;
                                    if (landDists[i] <= 0.75f && !reachedGround) genuinelyGroundedLand++;
                                    reachedGround = true;
                                }
                                else if (genuinelyGroundedLand >= minSupportLand)
                                {
                                    // At least minSupportLand feet are genuinely planted on ground: swing remaining feet down cleanly
                                    swingToGround = true;
                                }
                                else
                                {
                                    // Must plant on a reachable surface to satisfy Hard Support without mid-air planting
                                    bool foundSupportLand = false;
                                    for (int s = 1; s <= 12 && !foundSupportLand; s++)
                                    {
                                        float f = s / 12f;
                                        float lx = hipLand.X + (pos.X - hipLand.X) * f;
                                        float lz = hipLand.Z + (pos.Z - hipLand.Z) * f;
                                        var lHit = SampleGroundAt(terrain, queryWorld, lx, lz, pos.Y + 0.5f, 0.08f);
                                        if (lHit.FromStaticBoxOrMesh && (lHit.SurfaceY - (pos.Y - rideH)) > WalkerState.MaxStepUpM + 0.15f)
                                            lHit = SampleGroundAt(terrain, null, lx, lz, pos.Y + 0.5f, 0.08f);
                                        Vector3 lCand = new(lx, lHit.SurfaceY, lz);
                                        if (Vector3.Distance(lCand, ws.FootSole[i]) <= 1.52f &&
                                            (lCand + lHit.Normal * ankleHL - hipLand).LengthSquared() <= maxLandR * maxLandR &&
                                            IsSoleOnSurface(lCand, terrain, queryWorld, 0.14f))
                                        {
                                            plantSole = lCand;
                                            plantN = lHit.Normal;
                                            reachedGround = true;
                                            foundSupportLand = true;
                                        }
                                    }
                                    if (!foundSupportLand)
                                    {
                                        if (genuinelyGroundedLand >= (n >= 4 ? 2 : 1))
                                        {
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
                            }
                        }
                        if (!swingToGround)
                        {
                            bool wasSwingingLand = ws.IsSwinging[i];
                            if (landDists[i] > 0.75f && reachedGround) genuinelyGroundedLand++;
                            ws.Planted[i] = true;
                            ws.IsSwinging[i] = false;
                            ws.SwingElapsed[i] = 0f;
                            if (!UsesMasterSpiderPhase(ws, groundN.Y) && (wasSwingingLand || ws.Phase[i] >= GetActiveDuty(ws)))
                            {
                                ws.Phase[i] = 0f;
                            }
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
                        BeginLegSwing(ws, i, pos, qYaw, new Vector3(vel.X, 0f, vel.Z), new Vector3(vel.X, 0f, vel.Z), yawRate, yawRate, rideH, crouchLand, swingLandDur, GetActiveDuty(ws), terrain, queryWorld);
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
            float crouchM = ComputeSprintCrouchM(ws, spec, curHSpeed, rideH);

            bool activelyMoving = desHSpeed > 0.25f || curHSpeed > 0.35f;
            float nearSlopeRise = nearAheadHit.Hit
                ? nearAheadDist * MathF.Sqrt(MathF.Max(0f, 1f - nearAheadHit.Normal.Y * nearAheadHit.Normal.Y)) / MathF.Max(0.30f, nearAheadHit.Normal.Y)
                : 0f;
            float nearStepRise = nearAheadHit.Hit ? (nearAheadHit.SurfaceY - groundY) - nearSlopeRise : 0f;
            bool tallWallAhead = !ws.IsScrambling && nearAheadHit.Hit && nearAheadHit.FromStaticBoxOrMesh &&
                                 nearStepRise > WalkerState.MaxStepUpM + 0.15f;
            bool curbAhead = false;
            float curbSurfaceY = float.NegativeInfinity;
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
                        curbSurfaceY = MathF.Max(curbSurfaceY, aheadHit.SurfaceY);
                        curbAhead = true;
                    }
                }
                if (midAheadHit.Hit && (midAheadHit.FromStaticBoxOrMesh || allowScrambleTerrainPreLift) && midAheadHit.Normal.Y >= minGroundNy)
                {
                    float midRise = midAheadHit.SurfaceY - groundY;
                    float minPreRise = midAheadHit.FromStaticBoxOrMesh ? 0.04f : 0.22f;
                    if (midRise > minPreRise && midRise <= maxPreLiftRise)
                    {
                        curbSurfaceY = MathF.Max(curbSurfaceY, midAheadHit.SurfaceY);
                        curbAhead = true;
                    }
                }
                if (nearAheadHit.Hit && (nearAheadHit.FromStaticBoxOrMesh || allowScrambleTerrainPreLift) && nearAheadHit.Normal.Y >= minGroundNy)
                {
                    float nearRise = nearAheadHit.SurfaceY - groundY;
                    float minPreRise = nearAheadHit.FromStaticBoxOrMesh ? 0.04f : 0.22f;
                    if (nearRise > minPreRise && nearRise <= maxPreLiftRise)
                    {
                        curbSurfaceY = MathF.Max(curbSurfaceY, nearAheadHit.SurfaceY);
                        curbAhead = true;
                    }
                }
            }
            bool slopeBelow985Ahead =
                (aheadHit.Hit && aheadHit.Normal.Y >= minGroundNy && aheadHit.Normal.Y < 0.985f) ||
                (midAheadHit.Hit && midAheadHit.Normal.Y >= minGroundNy && midAheadHit.Normal.Y < 0.985f) ||
                (nearAheadHit.Hit && nearAheadHit.Normal.Y >= minGroundNy && nearAheadHit.Normal.Y < 0.985f);

            // 6. Starke LMP Per-Limb Phase Coupling (Delta_ij) + Continuous Quad Gait Manifold + Hard Support Invariant + Pivot Commitment
            bool isQuad = n >= 4;
            bool steepSlopeAhead = isQuad &&
                                   ((aheadHit.Hit && !aheadHit.FromStaticBoxOrMesh && aheadHit.Normal.Y < 0.94f) ||
                                    (midAheadHit.Hit && !midAheadHit.FromStaticBoxOrMesh && midAheadHit.Normal.Y < 0.94f));
            bool steepTerrainDropAhead = isQuad &&
                                         ((aheadHit.Hit && !aheadHit.FromStaticBoxOrMesh && aheadHit.Normal.Y < 0.94f &&
                                           (aheadHit.SurfaceY < (pos.Y - rideH) - 0.10f ||
                                            Vector3.Dot(desHoriz, new Vector3(aheadHit.Normal.X, 0f, aheadHit.Normal.Z)) > 0.10f)) ||
                                          (midAheadHit.Hit && !midAheadHit.FromStaticBoxOrMesh && midAheadHit.Normal.Y < 0.94f &&
                                           (midAheadHit.SurfaceY < (pos.Y - rideH) - 0.10f ||
                                            Vector3.Dot(desHoriz, new Vector3(midAheadHit.Normal.X, 0f, midAheadHit.Normal.Z)) > 0.10f)));
            bool steepRampAhead = isQuad &&
                                  nearAheadHit.Hit && nearAheadHit.Normal.Y >= minGroundNy && nearAheadHit.Normal.Y < 0.94f;
            float minSlopeNyForGait = groundN.Y;
            if (groundN.Y >= 0.985f && nearAheadHit.Hit && nearAheadHit.Normal.Y >= minGroundNy && nearAheadHit.Normal.Y < minSlopeNyForGait)
                minSlopeNyForGait = nearAheadHit.Normal.Y;
            if (isQuad && !ws.Geom.IsArachnidUp)
            {
                float maxTurnRateQuad = MathF.Max(0.25f, maxCentripetalYaw);
                float steerApproxQuad = -targetYawVel / maxTurnRateQuad;
                if ((yawRate >= 0.25f || targetYawVel >= 0.25f || steerApproxQuad <= -0.15f) && yawRate > -0.10f && targetYawVel > -0.10f)
                {
                    ws.QuadLeadSign = -1f;
                }
                else if ((yawRate <= -0.25f || targetYawVel <= -0.25f || steerApproxQuad >= 0.15f) && yawRate < 0.10f && targetYawVel < 0.10f)
                {
                    ws.QuadLeadSign = +1f;
                }

                float targetAlpha = ComputeQuadAlphaTarget(
                    ws, curHSpeed, maxSpd, groundN.Y, yawRate, targetYawVel,
                    steepTerrainDropAhead, steepRampAhead, curbAhead, slopeBelow985Ahead, reversing, brakeCmd);
                float downRate = (groundN.Y < 0.94f || steepRampAhead) ? -9.0f * dt : -4.5f * dt;
                float nextAlpha = Math.Clamp(ws.QuadGaitAlpha + Math.Clamp(targetAlpha - ws.QuadGaitAlpha, downRate, 2.5f * dt), 0f, 1f);
                if (ws.Grounded && ws.QuadGaitAlpha > CanterEntryAlpha && nextAlpha <= CanterEntryAlpha &&
                    groundN.Y >= 0.985f && !steepRampAhead && !ws.IsScrambling && !reversing)
                {
                    int curPlantedAlpha = 0;
                    for (int k = 0; k < n; k++)
                    {
                        if (ws.Planted[k] && !ws.IsSwinging[k]) curPlantedAlpha++;
                    }
                    if (curPlantedAlpha < 2)
                    {
                        nextAlpha = MathF.Max(0.515f, nextAlpha);
                    }
                }
                ws.QuadGaitAlpha = nextAlpha;
            }
            else
            {
                ws.QuadGaitAlpha = 0f;
                ws.QuadLeadSign = 1f;
            }
            bool flatOpenQuadPre = isQuad && groundN.Y >= 0.985f && !steepRampAhead && !ws.IsScrambling &&
                                   (!ws.Geom.IsArachnidUp ||
                                    (!curbAhead && !slopeBelow985Ahead &&
                                     !centerHit.FromStaticBoxOrMesh &&
                                     (!aheadHit.Hit || (!aheadHit.FromStaticBoxOrMesh && aheadHit.Normal.Y >= 0.985f)) &&
                                     (!midAheadHit.Hit || (!midAheadHit.FromStaticBoxOrMesh && midAheadHit.Normal.Y >= 0.985f)) &&
                                     (!nearAheadHit.Hit || (!nearAheadHit.FromStaticBoxOrMesh && nearAheadHit.Normal.Y >= 0.985f))));

            float turnLinearSpeed = MathF.Abs(yawRate) * MathF.Max(0.8f, ws.Geom.MeanHipSpan * ws.GeomScale);
            float cmdTurnLinearSpeed = MathF.Abs(targetYawVel) * MathF.Max(0.8f, ws.Geom.MeanHipSpan * ws.GeomScale);
            float effMotionSpeed = MathF.Max(curHSpeed + 0.65f * turnLinearSpeed, 0.45f * (desHSpeed + 0.65f * cmdTurnLinearSpeed));

            bool flatOpenBipedRun = !isQuad && groundN.Y >= 0.985f && !curbAhead && !ws.IsScrambling && !reversing && !brakeCmd &&
                                    MathF.Abs(yawRate) <= 0.85f && MathF.Abs(targetYawVel) <= 0.85f;
            float duty;
            if (ws.Geom.IsArachnidUp)
            {
                duty = minSlopeNyForGait < 0.94f ? MathF.Max(0.78f, SpiderCrawlDuty) : SpiderCrawlDuty;
            }
            else if (isQuad)
            {
                duty = ComputeQuadDuty(ws.QuadGaitAlpha, minSlopeNyForGait);
            }
            else
            {
                duty = 0.54f;
                if (flatOpenBipedRun && curHSpeed > 12.0f)
                {
                    float runMaxFreq = ComputeMaxCycleFreqHz(ws.Geom, ws.GeomScale, isSprinting: true);
                    float runHalfChord = ComputeUsableHalfChord(ws, 0, rideH, crouchM, groundN.Y);
                    float maxRunStanceT = (2f * 0.88f * runHalfChord) / MathF.Max(1f, curHSpeed);
                    float runBlend = Math.Clamp((curHSpeed - 12.0f) / MathF.Max(5.0f, spec.MaxSpeed - 12.0f), 0f, 1f);
                    float targetRunDuty = Math.Clamp(maxRunStanceT * runMaxFreq, curHSpeed > 16.0f ? 0.28f : 0.30f, 0.50f);
                    duty = 0.54f + (targetRunDuty - 0.54f) * runBlend;
                }
            }
            ws.CurrentDuty = duty;

            // Compute per-hip physical stride chord & single-owner cycle frequency
            float meanHalfChord = ComputeUsableHalfChord(ws, 0, rideH, crouchM, groundN.Y);
            float baseFreq;
            if (ws.Geom.IsArachnidUp)
            {
                // Constant, consistent, inhuman alternating-diagonal spider rhythm (no speed-gaiting or trot speedup).
                baseFreq = effMotionSpeed > 0.20f ? SpiderCrawlCadenceHz : 0f;
            }
            else if (isQuad)
            {
                float maxHipChordFreq = 0f;
                float halfChordSum = 0f;
                Vector3 yawVelVec = new(0f, yawRate, 0f);
                Vector3 desYawVelVec = new(0f, targetYawVel, 0f);
                float yawUtilDrop = 0.08f * Math.Clamp(MathF.Abs(yawRate) / 1.5f, 0f, 1f);
                float chordUtil = (ws.Geom.IsArachnidUp && reversing)
                    ? (0.62f - 0.5f * yawUtilDrop)
                    : ((!ws.Geom.IsArachnidUp && !curbAhead && ws.QuadGaitAlpha > CanterEntryAlpha)
                        ? (0.74f - 0.5f * yawUtilDrop)
                        : (0.80f - yawUtilDrop));
                for (int k = 0; k < n; k++)
                {
                    Vector3 hipOffK = Vector3.Transform(new Vector3(ws.Geom.Legs[k].HipInCom.X * ws.GeomScale, 0f, ws.Geom.Legs[k].HipInCom.Z * ws.GeomScale), qYaw);
                    Vector3 vHipK = horizVel + Vector3.Cross(yawVelVec, hipOffK);
                    vHipK.Y = 0f;
                    Vector3 desHipK = desHoriz + Vector3.Cross(desYawVelVec, hipOffK);
                    desHipK.Y = 0f;
                    float spdHipK = MathF.Max(vHipK.Length(), 0.45f * desHipK.Length());
                    float hcK = ComputeUsableHalfChord(ws, k, rideH, crouchM, groundN.Y);
                    halfChordSum += hcK;
                    float freqK = (spdHipK * duty) / MathF.Max(0.8f, 2f * chordUtil * hcK);
                    if (freqK > maxHipChordFreq) maxHipChordFreq = freqK;
                }
                meanHalfChord = halfChordSum / n;
                float meanStepLen = MathF.Max(0.85f * ws.GeomScale, meanHalfChord * 1.82f);
                float walkStrideFreq = effMotionSpeed / MathF.Max(0.8f, meanStepLen * 1.68f);
                float rawQuadFreq = MathF.Max(walkStrideFreq, maxHipChordFreq);
                float trotFloorFreq = (ws.Geom.IsArachnidUp || curbAhead) ? 1.85f : 1.50f;
                float minQuadFreq = 1.28f + (trotFloorFreq - 1.28f) * Math.Clamp(ws.QuadGaitAlpha / CanterEntryAlpha, 0f, 1f);
                if (ws.QuadGaitAlpha > CanterEntryAlpha)
                {
                    float canterMinFreq = (1f - duty) / 0.32f;
                    float cBlend = Math.Clamp((ws.QuadGaitAlpha - CanterEntryAlpha) / 0.25f, 0f, 1f);
                    minQuadFreq = minQuadFreq + (canterMinFreq - minQuadFreq) * cBlend;
                }
                bool quadSprinting = ws.QuadGaitAlpha > CanterEntryAlpha || curHSpeed > spec.MaxSpeed * 0.65f;
                float maxQuadFreq = ComputeMaxCycleFreqHz(ws.Geom, ws.GeomScale, isSprinting: quadSprinting);
                minQuadFreq = MathF.Min(minQuadFreq, maxQuadFreq);
                baseFreq = effMotionSpeed > 0.20f ? Math.Clamp(rawQuadFreq, minQuadFreq, maxQuadFreq) : 0f;
            }
            else
            {
                float targetStepLen = MathF.Max(ComputeNominalStrideSpan(ws.Geom, ws.GeomScale) * 0.72f, meanHalfChord * 1.82f);
                float sprintFreqBlend = Math.Clamp((curHSpeed - 12.0f) / MathF.Max(6.0f, spec.MaxSpeed - 12.0f), 0f, 1f);
                float walkMaxFreq = groundN.Y < 0.94f
                    ? MathF.Max(1.82f, ComputeMaxCycleFreqHz(ws.Geom, ws.GeomScale, isSprinting: false))
                    : ComputeMaxCycleFreqHz(ws.Geom, ws.GeomScale, isSprinting: false);
                float sprintMaxFreq = ComputeMaxCycleFreqHz(ws.Geom, ws.GeomScale, isSprinting: true);
                float maxActiveFreq = walkMaxFreq + (sprintMaxFreq - walkMaxFreq) * sprintFreqBlend;
                float minActiveFreq = groundN.Y < 0.94f ? 0.78f : 0.72f;
                float rawFreq = (groundN.Y >= 0.94f && flatOpenBipedRun && !centerHit.FromStaticBoxOrMesh && curHSpeed > 4.0f && MathF.Abs(yawRate) <= 0.35f && MathF.Abs(targetYawVel) <= 0.35f)
                    ? ComputeTargetCycleFreqHz(ws.Geom, ws.GeomScale, effMotionSpeed, maxSpd, minActiveFreq, maxActiveFreq)
                    : effMotionSpeed / MathF.Max(1.0f, targetStepLen * (groundN.Y < 0.94f ? 1.32f : 1.55f));
                baseFreq = effMotionSpeed > 0.20f ? Math.Clamp(rawFreq, minActiveFreq, maxActiveFreq) : 0f;
            }

            // Linear reversal pivot commitment: anchor the loaded stance leg until the swinging leg lands
            // (trigger only on transient velocityReversal so continuous reverse driving never stays pivot-locked).
            if (velocityReversal && !ws.HasPendingPivot)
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
            else if (!velocityReversal && ws.HasPendingPivot)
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

            bool isCanterOrGallopPre = IsQuadCanterOrGallopGait(ws, groundN.Y, reversing || ws.HasPendingPivot);
            float steepBlend = Math.Clamp((0.97f - groundN.Y) / 0.14f, 0f, 1f);
            float gallopBandT = isCanterOrGallopPre
                ? Math.Clamp((ws.QuadGaitAlpha - CanterEntryAlpha) / (1f - CanterEntryAlpha), 0f, 1f)
                : 0f;
            float couplingK = isQuad
                ? MathF.Max(5.2f, baseFreq * (6.4f + (11.0f - 6.4f) * gallopBandT))
                : 4.5f;
            bool masterSpiderPhase = UsesMasterSpiderPhase(ws, groundN.Y);
            Span<float> nextPhase = stackalloc float[4];
            for (int i = 0; i < n; i++)
            {
                // LMP amplitude a_i: collapses toward 0 on idle, full amplitude from slow walk through sprint
                float targetAmp = effMotionSpeed > 0.18f
                    ? Math.Clamp(effMotionSpeed / MathF.Max(1.2f, spec.MaxSpeed * 0.12f), 0.35f, 1.0f)
                    : 0f;
                float ampRate = targetAmp > ws.PhaseAmplitude[i] ? 10f : 6f;
                ws.PhaseAmplitude[i] = ws.PhaseAmplitude[i] + (targetAmp - ws.PhaseAmplitude[i]) * MathF.Min(1f, ampRate * dt);

                if (masterSpiderPhase)
                {
                    continue;
                }
                if (ws.IsSwinging[i])
                {
                    // Swinging leg phase tracks SwingElapsed / SwingDuration across [duty, 1)
                    float u = Math.Clamp(ws.SwingElapsed[i] / MathF.Max(isQuad ? 0.055f : 0.12f, ws.SwingDuration[i]), 0f, 1f);
                    nextPhase[i] = duty + (1f - duty) * u;
                }
                else
                {
                    // Kuramoto phase coupling across all legs via Delta_ij
                    float couplingTerm = 0f;
                    bool strongQuadSync = isCanterOrGallopPre || ws.Geom.IsArachnidUp || ws.QuadGaitAlpha >= 0.30f;
                    for (int j = 0; j < n; j++)
                    {
                        if (j == i) continue;
                        float deltaIJ = GetTargetPhaseOffset(ws, i, j, steepBlend);
                        float err = ShortestPhaseDiff(ws.Phase[j] + deltaIJ, ws.Phase[i]);
                        couplingTerm += (strongQuadSync && MathF.Abs(err) >= 0.25f)
                            ? MathF.CopySign(1f, err)
                            : MathF.Sin(MathF.Tau * err);
                    }
                    float kDeltaRate = (couplingK / MathF.Max(1, n - 1)) * couplingTerm / MathF.Tau;
                    if (isQuad && baseFreq > 0.1f && ws.PhaseAmplitude[i] > 0.12f)
                    {
                        float minModFrac = isCanterOrGallopPre ? (-0.52f + (-0.30f - -0.52f) * gallopBandT) : -0.52f;
                        float maxModFrac = isCanterOrGallopPre ? (0.65f + (0.90f - 0.65f) * gallopBandT) : 0.52f;
                        kDeltaRate = Math.Clamp(kDeltaRate, minModFrac * baseFreq * ws.PhaseAmplitude[i], maxModFrac * baseFreq * ws.PhaseAmplitude[i]);
                    }
                    float dPhi = (baseFreq * ws.PhaseAmplitude[i] + kDeltaRate) * dt;
                    if (isQuad && baseFreq > 0.1f && ws.PhaseAmplitude[i] > 0.12f)
                    {
                        float minStep = 0.04f * baseFreq * ws.PhaseAmplitude[i] * dt;
                        if (dPhi < minStep) dPhi = minStep;
                    }
                    // Allow blocked quadruped stance legs bounded overdue creep [duty..duty+0.08f] instead of pinning onto identical duty
                    float maxStancePhi = isQuad ? MathF.Min(0.95f, duty + 0.08f) : duty;
                    float candPhi = MathF.Min(maxStancePhi, MathF.Max(0f, ws.Phase[i] + dPhi));
                    nextPhase[i] = WrapPhase01(candPhi);
                }
            }
            if (masterSpiderPhase)
            {
                // Single master spider-crawl oscillator: FL+BR = master, FR+BL = master + 0.50 (strict anti-phase).
                float master = WrapPhase01(ws.Phase[0] + baseFreq * ws.PhaseAmplitude[0] * dt);
                float opposite = WrapPhase01(master + 0.50f);
                ws.Phase[0] = master;
                ws.Phase[3] = master;
                ws.Phase[1] = opposite;
                ws.Phase[2] = opposite;
            }
            else
            {
                for (int i = 0; i < n; i++)
                {
                    ws.Phase[i] = nextPhase[i];
                }
            }
            for (int i = 0; i < n; i++)
            {
                float ang = MathF.Tau * ws.Phase[i];
                ws.PhaseVec[i] = new Vector2(MathF.Sin(ang), MathF.Cos(ang)) * ws.PhaseAmplitude[i];
            }

            // 7. Evaluate stance -> swing triggers through Hard Support Invariant gate
            Vector2 comXZ = new(pos.X, pos.Z);
            Vector2 velXZ = new(vel.X, vel.Z);
            float swingDurNominal;
            if (isQuad)
            {
                swingDurNominal = baseFreq > 0.1f
                    ? Math.Clamp((1f - duty) / baseFreq, 0.055f, 0.32f)
                    : 0.24f;
            }
            else
            {
                bool nearSprintBiped = curHSpeed > 0.62f * spec.MaxSpeed;
                float reachToSpeedSec = (meanHalfChord * 1.65f) / MathF.Max(4.0f, spec.MaxSpeed);
                float minSwingFloorBiped = nearSprintBiped
                    ? Math.Clamp(reachToSpeedSec * 0.68f, 0.145f, 0.24f)
                    : 0.12f;
                float maxSwingCeilBiped = duty < 0.50f ? 0.48f : 0.34f;
                swingDurNominal = baseFreq > 0.1f
                    ? Math.Clamp((1f - duty) / baseFreq, minSwingFloorBiped, maxSwingCeilBiped)
                    : 0.24f;
            }

            // Count currently planted legs so we can stagger feet immediately when accelerating from idle double-support
            int curPlantedAll = 0;
            for (int i = 0; i < n; i++)
            {
                if (ws.Planted[i] && !ws.IsSwinging[i]) curPlantedAll++;
            }
            bool allFeetPlanted = curPlantedAll == n;

            // Pre-compute remaining stance reach time per planted leg using exact post-step hip kinematics (qTotalPre + pelvisShiftPre)
            Quaternion qTotalPreHip = n >= 4
                ? Quaternion.Normalize(qYaw * Quaternion.CreateFromYawPitchRoll(0f, ws.LeanPitch, ws.LeanRoll))
                : qYaw;
            Vector3 pelvisShiftPre = Vector3.Transform(ws.PelvisOffset, qYaw);
            float liveCrouchPre = MathF.Max(0f, -ws.PelvisOffset.Y);
            float predYawPre = MathF.Abs(targetYawVel) > MathF.Abs(yawRate) ? 0.55f * yawRate + 0.45f * targetYawVel : yawRate;
            Vector3 predHorizPre = desHSpeed > curHSpeed ? horizVel * 0.55f + desHoriz * 0.45f : horizVel;
            Span<float> remStanceSec = stackalloc float[4];
            Span<float> rawRem3D = stackalloc float[4];
            for (int i = 0; i < n; i++)
            {
                remStanceSec[i] = float.PositiveInfinity;
                rawRem3D[i] = float.PositiveInfinity;
                if (ws.Planted[i] && !ws.IsSwinging[i])
                {
                    float hc = ComputeUsableHalfChord(ws, i, rideH, liveCrouchPre, groundN.Y);
                    Vector3 hipOff = Vector3.Transform(ws.Geom.Legs[i].HipInCom * ws.GeomScale, qTotalPreHip);
                    Vector3 hipI = pos + pelvisShiftPre + hipOff;
                    Vector3 hipVel = predHorizPre + Vector3.Cross(new Vector3(0f, predYawPre, 0f), new Vector3(hipOff.X, 0f, hipOff.Z));
                    float hipSpd = hipVel.Length();
                    if (hipSpd > 0.35f)
                    {
                        Vector3 hipDir = hipVel / hipSpd;
                        float fwdPos = Vector3.Dot(ws.FootSole[i] - hipI, hipDir);
                        bool isFlatRem = groundN.Y > 0.99f && MathF.Abs(yawRate) < 0.08f;
                        float lookTicks = isFlatRem ? 2.5f : ((!isQuad || groundN.Y < 0.94f) ? 3.4f : 2.0f);
                        float rem = MathF.Max(isFlatRem ? 0.08f : 0.04f, hc + fwdPos - hipSpd * (lookTicks * dt));
                        remStanceSec[i] = rem / hipSpd;
                    }
                    var legRem = ws.Geom.Legs[i];
                    bool isSpinPivotOrScramble = ws.IsScrambling || (curHSpeed < 1.5f && MathF.Abs(yawRate) > 0.35f);
                    bool arachTurningPre = ws.Geom.IsArachnidUp && !reversing && !ws.IsScrambling &&
                                           groundN.Y >= 0.985f &&
                                           (MathF.Abs(yawRate) > 0.48f || MathF.Abs(targetYawVel) > 0.48f);
                    bool arachCanterPre = ws.Geom.IsArachnidUp && !ws.IsScrambling && ws.QuadGaitAlpha >= 0.70f && curHSpeed > 14.0f;
                    bool arachRevPre = ws.Geom.IsArachnidUp && !ws.IsScrambling && reversing &&
                                       (curHSpeed > 18.0f || groundN.Y < 0.945f ||
                                        (curHSpeed > 12.0f && (MathF.Abs(yawRate) > 0.35f || MathF.Abs(targetYawVel) > 0.35f)));
                    float steepRampPreNy = ws.Geom.IsArachnidUp ? 0.948f : 0.958f;
                    bool quadSteepOrTurn3D = n >= 4 && (groundN.Y < 0.945f || (groundN.Y < steepRampPreNy && steepRampAhead) || isSpinPivotOrScramble || arachTurningPre || arachCanterPre || arachRevPre);
                    bool bipedSteep3D = n == 2 && groundN.Y < 0.90f;
                    if (quadSteepOrTurn3D || bipedSteep3D)
                    {
                        bool steepQuadDrop = !ws.IsScrambling && groundN.Y < 0.935f;
                        bool arachFlatTurnOrCanter = (arachTurningPre || arachCanterPre) && groundN.Y >= 0.945f && !isSpinPivotOrScramble;
                        bool arachFlatTrotTurnPre = arachFlatTurnOrCanter && ws.QuadGaitAlpha <= 0.56f;
                        bool arachRevTurnPre = arachRevPre && groundN.Y >= 0.945f && !isSpinPivotOrScramble &&
                                               (MathF.Abs(yawRate) > 0.35f || MathF.Abs(targetYawVel) > 0.35f);
                        bool arachHighSpeedRevPre = arachRevPre && groundN.Y >= 0.945f && (curHSpeed > 18.0f || arachRevTurnPre) && !isSpinPivotOrScramble;
                        float maxRSafe = legRem.MaxLegReach * ws.GeomScale *
                                         (arachFlatTurnOrCanter
                                             ? (arachFlatTrotTurnPre ? 0.945f : 0.972f)
                                             : (arachHighSpeedRevPre
                                                 ? 0.915f
                                                 : (arachRevPre && groundN.Y >= 0.945f && !isSpinPivotOrScramble
                                                     ? 0.950f
                                                     : (isSpinPivotOrScramble && groundN.Y >= 0.945f
                                                         ? 0.955f
                                                         : (steepQuadDrop ? 0.915f : 0.935f)))));
                        float leadPadTicks = arachFlatTurnOrCanter
                            ? (arachFlatTrotTurnPre ? 3.0f * dt : 2.0f * dt)
                            : (arachHighSpeedRevPre
                                ? 4.0f * dt
                                : (arachRevPre && groundN.Y >= 0.945f && !isSpinPivotOrScramble
                                    ? 3.0f * dt
                                    : (steepQuadDrop ? 5.0f * dt : 4.0f * dt)));
                        Vector3 ankRem = ws.FootSole[i] + ws.FootNormal[i] * (legRem.AnkleH * ws.GeomScale);
                        Vector3 d3 = ankRem - hipI;
                        float slopeVy = groundN.Y > 0.35f
                            ? -(hipVel.X * groundN.X + hipVel.Z * groundN.Z) / groundN.Y
                            : vel.Y;
                        if (steepQuadDrop && !centerHit.FromStaticBoxOrMesh && vel.Y < slopeVy)
                        {
                            slopeVy = vel.Y;
                        }
                        Vector3 v3 = new(hipVel.X, slopeVy, hipVel.Z);
                        float a3 = v3.LengthSquared();
                        if (a3 > 0.12f)
                        {
                            float bHalf = Vector3.Dot(d3, v3);
                            float c3 = d3.LengthSquared() - maxRSafe * maxRSafe;
                            if (c3 >= 0f)
                            {
                                remStanceSec[i] = MathF.Min(remStanceSec[i], 0.02f);
                                float overDist = MathF.Sqrt(MathF.Max(0f, d3.LengthSquared())) - maxRSafe;
                                float overTime = -overDist / MathF.Sqrt(a3);
                                rawRem3D[i] = MathF.Min(rawRem3D[i], overTime);
                            }
                            else
                            {
                                float disc = bHalf * bHalf - a3 * c3;
                                if (disc > 0f)
                                {
                                    float rawT3D = (bHalf + MathF.Sqrt(disc)) / a3;
                                    rawRem3D[i] = MathF.Min(rawRem3D[i], rawT3D);
                                    float t3D = MathF.Max(0.02f, rawT3D - leadPadTicks);
                                    remStanceSec[i] = MathF.Min(remStanceSec[i], t3D);
                                }
                            }
                        }
                        if (arachTurningPre)
                        {
                            float minHorizPre = (ws.QuadGaitAlpha <= CanterEntryAlpha ? 0.55f : 0.51f) * ws.GeomScale;
                            float hx = ws.FootSole[i].X - hipI.X;
                            float hz = ws.FootSole[i].Z - hipI.Z;
                            if (ws.QuadGaitAlpha >= 0.370f && ws.QuadGaitAlpha <= 0.60f)
                            {
                                float hSqNow = hx * hx + hz * hz;
                                if (hSqNow <= minHorizPre * minHorizPre)
                                {
                                    remStanceSec[i] = MathF.Min(remStanceSec[i], 0.02f);
                                }
                                else
                                {
                                    float aH = hipVel.X * hipVel.X + hipVel.Z * hipVel.Z;
                                    float bH = hx * hipVel.X + hz * hipVel.Z;
                                    if (aH > 0.12f && bH > 0f)
                                    {
                                        float cH = hSqNow - minHorizPre * minHorizPre;
                                        float discH = bH * bH - aH * cH;
                                        if (discH >= 0f)
                                        {
                                            float tCross = (bH - MathF.Sqrt(discH)) / aH;
                                            float tMinArach = MathF.Max(0.02f, tCross - dt);
                                            remStanceSec[i] = MathF.Min(remStanceSec[i], tMinArach);
                                        }
                                    }
                                }
                            }
                            else
                            {
                                float hDistNow = MathF.Sqrt(hx * hx + hz * hz);
                                if (hDistNow <= minHorizPre)
                                {
                                    remStanceSec[i] = MathF.Min(remStanceSec[i], 0.02f);
                                }
                                else
                                {
                                    float closeRate = (hx * hipVel.X + hz * hipVel.Z) / hDistNow;
                                    if (closeRate > 0.25f)
                                    {
                                        float tMinArach = MathF.Max(0.02f, (hDistNow - minHorizPre) / closeRate - 2.0f * dt);
                                        remStanceSec[i] = MathF.Min(remStanceSec[i], tMinArach);
                                    }
                                }
                            }
                        }
                    }
                    if (n >= 4 && MathF.Abs(yawRate) > 0.35f && MathF.Abs(legRem.RestFootXZ.X) > 0.10f)
                    {
                        float sideSignR = legRem.RestFootXZ.X >= 0f ? 1f : -1f;
                        Vector3 relR = Vector3.Transform(new Vector3(ws.FootSole[i].X - pos.X, 0f, ws.FootSole[i].Z - pos.Z), Quaternion.Conjugate(qYaw));
                        float latOwnR = relR.X * sideSignR;
                        float latCloseRate = yawRate * relR.Z * sideSignR;
                        if (latCloseRate > 0.15f)
                        {
                            float tLat = MathF.Max(0.02f, (latOwnR - 0.18f * ws.GeomScale) / latCloseRate - 2.0f * dt);
                            remStanceSec[i] = MathF.Min(remStanceSec[i], tLat);
                        }
                    }
                }
            }

            ws.GallopTakeoffTimer = MathF.Max(0f, ws.GallopTakeoffTimer - dt);
            bool bipedRunFlightEligible = n == 2 && ws.WasGrounded && ws.CurrentDuty < 0.48f &&
                                          curHSpeed >= MathF.Max(14.0f, maxSpd * 0.62f) && groundN.Y >= 0.985f &&
                                          !curbAhead && !slopeBelow985Ahead &&
                                          !ws.IsScrambling && !reversing && !brakeCmd &&
                                          MathF.Abs(yawRate) <= 0.85f && MathF.Abs(targetYawVel) <= 0.85f;
            bool gallopCruiseEligible = (n == 4 && !ws.Geom.IsArachnidUp && ws.WasGrounded && ws.CurrentDuty < 0.44f &&
                                         curHSpeed >= maxSpd * 0.94f && groundN.Y >= 0.985f &&
                                         !curbAhead && !slopeBelow985Ahead &&
                                         !ws.IsScrambling && !reversing && !brakeCmd &&
                                         MathF.Abs(yawRate) <= 0.85f && MathF.Abs(targetYawVel) <= 0.85f) ||
                                        bipedRunFlightEligible;
            if (!gallopCruiseEligible)
            {
                ws.GallopTakeoffTimer = 0f;
            }
            else if (curPlantedAll == 1)
            {
                ws.GallopTakeoffTimer = 0.06f;
            }

            float midLookSec = n == 2
                ? (curHSpeed > 17f ? 2.8f * dt : 2.5f * dt)
                : ((ws.IsScrambling || MathF.Abs(yawRate) > 1.2f || MathF.Abs(targetYawVel) > 1.2f) ? 3.5f * dt : 2.5f * dt);
            Quaternion qYawInv = Quaternion.Conjugate(qYaw);
            Quaternion qNextMidYaw = Quaternion.Normalize(qYaw * Quaternion.CreateFromAxisAngle(Vector3.UnitY, predYawPre * midLookSec));
            Quaternion qNextMidInv = Quaternion.Conjugate(qNextMidYaw);
            Vector3 posNextMid = pos + predHorizPre * midLookSec;
            float trapLookSec = 4f * dt;
            Quaternion qTrap4Yaw = Quaternion.Normalize(qYaw * Quaternion.CreateFromAxisAngle(Vector3.UnitY, predYawPre * trapLookSec));
            Quaternion qTrap4Inv = Quaternion.Conjugate(qTrap4Yaw);
            Vector3 posTrap4 = pos + predHorizPre * trapLookSec;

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

                float predLookSec = (isQuad && ws.QuadGaitAlpha < 0.30f) ? 2.0f * dt : 1.6f * dt;
                Quaternion qNextYaw = Quaternion.Normalize(qYaw * Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawRate * predLookSec));
                Quaternion qNextTotalPre = n >= 4
                    ? Quaternion.Normalize(qNextYaw * Quaternion.CreateFromYawPitchRoll(0f, ws.LeanPitch, ws.LeanRoll))
                    : qNextYaw;
                Vector3 hipOffI = Vector3.Transform(new Vector3(leg.HipInCom.X * ws.GeomScale, 0f, leg.HipInCom.Z * ws.GeomScale), qTotalPreHip);
                Vector3 vHipI = horizVel + Vector3.Cross(new Vector3(0f, yawRate, 0f), hipOffI);
                vHipI.Y = 0f;
                Vector3 hipWorld = pos + pelvisShiftPre + Vector3.Transform(leg.HipInCom * ws.GeomScale, qTotalPreHip);
                Vector3 hipNext = pos + horizVel * predLookSec + Vector3.Transform(ws.PelvisOffset, qNextYaw) + Vector3.Transform(leg.HipInCom * ws.GeomScale, qNextTotalPre);
                Vector3 hipPredVel = hipWorld + vHipI * predLookSec;
                Vector3 ankWorld = ws.FootSole[i] + ws.FootNormal[i] * (leg.AnkleH * ws.GeomScale);
                float maxLegR = MathF.Max(0.25f, leg.MaxLegReach * ws.GeomScale);
                float distNow = (ankWorld - hipWorld).Length();
                float distNext = (ankWorld - hipNext).Length();
                float distPredVel = (ankWorld - hipPredVel).Length();
                bool stretching = (curHSpeed < 0.4f && MathF.Abs(yawRate) < 0.2f) || MathF.Max(distNext, distPredVel) >= distNow - 0.005f;
                float rPred = MathF.Max(distNow, MathF.Max(distNext, distPredVel)) / maxLegR;

                bool isFlatStraightPre = groundN.Y > 0.99f && MathF.Abs(yawRate) < 0.08f;
                float driftFrac = isFlatStraightPre
                    ? (curHSpeed <= 16.5f ? 0.96f : (n >= 4 ? 0.88f : 0.86f))
                    : (curHSpeed <= 16.5f ? 0.94f : 0.85f);
                float reachTrig = isQuad
                    ? ((masterSpiderPhase && MathF.Abs(yawRate) < 0.12f) ? 0.925f : (ws.QuadGaitAlpha < 0.30f ? 0.895f : 0.915f))
                    : (isFlatStraightPre
                        ? (curHSpeed <= 16.5f ? 0.935f : 0.89f)
                        : (curHSpeed <= 16.5f ? 0.920f : 0.880f));
                float driftTrig = flatOpenQuadPre
                    ? float.PositiveInfinity
                    : MathF.Max(0.45f * ws.GeomScale, ComputeUsableHalfChord(ws, i, rideH, crouchM, groundN.Y) * driftFrac);
                float arachMinPre = (ws.IsScrambling || reversing)
                    ? 0.85f
                    : ((isCanterOrGallopPre && flatOpenQuadPre && MathF.Abs(yawRate) > 0.35f)
                        ? Math.Clamp(0.56f + 0.10f * gallopBandT, 0.56f, 0.66f)
                        : (0.58f + 0.14f * Math.Clamp(MathF.Abs(yawRate) / 1.5f, 0f, 1f)));
                float arachHorizNow = Vector2.Distance(new Vector2(ws.FootSole[i].X, ws.FootSole[i].Z), new Vector2(hipWorld.X, hipWorld.Z));
                float arachHorizNext = Vector2.Distance(new Vector2(ws.FootSole[i].X, ws.FootSole[i].Z), new Vector2(hipNext.X, hipNext.Z));
                const float arachWalkScale = 1.48f;
                bool arachnidTucked = ws.Geom.IsArachnidUp &&
                                      (arachHorizNow < arachMinPre * ws.GeomScale ||
                                       arachHorizNext < (arachMinPre - 0.04f) * ws.GeomScale ||
                                       (!ws.IsScrambling && (distNow < leg.MinLegReach * arachWalkScale * ws.GeomScale ||
                                        distNext < leg.MinLegReach * (arachWalkScale - 0.06f) * ws.GeomScale)));
                Vector3 footRelCurr = Vector3.Transform(new Vector3(ws.FootSole[i].X - pos.X, 0f, ws.FootSole[i].Z - pos.Z), qYawInv);
                Vector3 footRelNextMid = Vector3.Transform(new Vector3(ws.FootSole[i].X - posNextMid.X, 0f, ws.FootSole[i].Z - posNextMid.Z), qNextMidInv);
                bool latCrossed = false;
                bool latCrossingSoon = false;
                float latOwnCurr = 0f;
                if (MathF.Abs(leg.RestFootXZ.X) > 0.10f)
                {
                    float sideSign = leg.RestFootXZ.X >= 0f ? 1f : -1f;
                    latOwnCurr = footRelCurr.X * sideSign;
                    float latCrossThresh = n == 2
                        ? ((curHSpeed > 17.5f ? 0.21f : 0.175f) * ws.GeomScale)
                        : ((reversing && ws.Geom.IsArachnidUp) ? 0.38f * ws.GeomScale : 0.12f * ws.GeomScale);
                    float latSoonCurrThresh = n == 2 && curHSpeed > 17.5f
                        ? 0.44f * ws.GeomScale
                        : ((reversing && ws.Geom.IsArachnidUp) ? 0.48f * ws.GeomScale : 0.35f * ws.GeomScale);
                    float latSoonNextThresh = n == 2
                        ? ((curHSpeed > 17.5f ? 0.28f : 0.20f) * ws.GeomScale)
                        : ((reversing && ws.Geom.IsArachnidUp) ? 0.38f * ws.GeomScale : 0.20f * ws.GeomScale);
                    latCrossed = latOwnCurr < latCrossThresh;
                    latCrossingSoon = (MathF.Abs(yawRate) > 0.12f || MathF.Abs(targetYawVel) > 0.12f) &&
                                      (latOwnCurr < latSoonCurrThresh || footRelNextMid.X * sideSign < latSoonNextThresh);
                }
                bool sagCrossing = false;
                if (n == 4 && MathF.Abs(leg.RestFootXZ.Y) > 0.10f)
                {
                    int partnerIdx = i ^ 2;
                    float fwdSagPre = Vector3.Dot(horizVel, Vector3.Transform(Vector3.UnitZ, qYaw));
                    bool checkSagPartner = ws.IsScrambling ||
                                           fwdSagPre <= ((ws.Geom.IsArachnidUp && isCanterOrGallopPre) ? 4.5f : 1.5f) ||
                                           (!(ws.Geom.IsArachnidUp && isCanterOrGallopPre) && ws.Planted[partnerIdx] && !ws.IsSwinging[partnerIdx]);
                    if (checkSagPartner)
                    {
                        bool isFront = leg.RestFootXZ.Y >= 0f;
                        float partnerZ = Vector3.Transform(new Vector3(ws.FootSole[partnerIdx].X - pos.X, 0f, ws.FootSole[partnerIdx].Z - pos.Z), qYawInv).Z;
                        sagCrossing = isFront
                            ? footRelCurr.Z < partnerZ + 0.30f * ws.GeomScale
                            : footRelCurr.Z > partnerZ - 0.30f * ws.GeomScale;
                    }
                }

                float manifoldLead = 0f;
                if (isQuad)
                {
                    for (int j = 0; j < n; j++)
                    {
                        if (j == i) continue;
                        float deltaIJ = GetTargetPhaseOffset(ws, i, j, steepBlend);
                        manifoldLead += ShortestPhaseDiff(ws.Phase[i], ws.Phase[j] + deltaIJ);
                    }
                    manifoldLead /= MathF.Max(1, n - 1);
                }
                bool holdCanterTrailing = false;
                if (isCanterOrGallopPre && ws.Phase[i] < duty + 0.06f && manifoldLead > 0.015f)
                {
                    float canterBlendHold = Math.Clamp((ws.QuadGaitAlpha - CanterEntryAlpha) / 0.25f, 0f, 1f);
                    int diagPartnerHold = 3 - i;
                    float diagTargetDelta = MathF.Abs(GetTargetPhaseOffset(ws, i, diagPartnerHold, steepBlend));
                    if (diagTargetDelta > 0.08f)
                    {
                        float pairSep = MathF.Abs(ShortestPhaseDiff(ws.Phase[i], ws.Phase[diagPartnerHold]));
                        if (pairSep < MathF.Max(0.05f, MathF.Min(0.18f, 0.35f * canterBlendHold)))
                        {
                            holdCanterTrailing = true;
                        }
                    }
                }
                bool spiderFreshForward = masterSpiderPhase &&
                                          flatOpenQuadPre &&
                                          !ws.IsScrambling &&
                                          !reversing &&
                                          MathF.Abs(yawRate) < 0.12f &&
                                          ws.Phase[i] >= duty + 0.025f &&
                                          curHSpeed > 1.0f &&
                                          Vector3.Dot(ws.FootSole[i] - hipWorld, horizVel) > 0.10f * curHSpeed;
                bool phaseReady = !holdCanterTrailing && !spiderFreshForward && ws.PhaseAmplitude[i] > 0.12f &&
                                  (masterSpiderPhase
                                      ? (ws.Phase[i] >= duty - 0.015f && ws.Phase[i] < duty + 0.10f)
                                      : ws.Phase[i] >= duty - 0.015f);
                bool criticalArachTuck = ws.Geom.IsArachnidUp &&
                                          (arachHorizNow < 0.54f * ws.GeomScale ||
                                           (!ws.IsScrambling && distNow < leg.MinLegReach * 1.42f * ws.GeomScale));
                float hardReachFrac = (masterSpiderPhase && MathF.Abs(yawRate) < 0.12f)
                    ? 0.960f
                    : (isQuad ? (ws.QuadGaitAlpha < 0.30f ? 0.930f : 0.945f) : (isFlatStraightPre ? 0.965f : 0.945f));
                bool minStanceElapsed = n == 2
                    ? (!bipedRunFlightEligible || ws.Phase[i] >= duty * 0.45f)
                    : (ws.Phase[i] >= (ws.CurrentDuty < 0.44f ? 0.26f : 0.30f) || (stretching && rPred >= reachTrig) || arachnidTucked || latCrossed || latCrossingSoon || sagCrossing);
                bool bipedSteep3DUrg = n == 2 && groundN.Y < 0.90f && remStanceSec[i] <= 0.045f;
                bool quadFwdSteep3DUrg = isQuad && !ws.IsScrambling && !reversing && !centerHit.FromStaticBoxOrMesh && !curbAhead &&
                                         ((groundN.Y < 0.94f && remStanceSec[i] <= 0.065f) ||
                                          (!ws.Geom.IsArachnidUp && (groundN.Y < 0.920f || (groundN.Y < 0.945f && steepTerrainDropAhead)) && remStanceSec[i] <= 0.095f));
                float quadRevUrgSpeed = (MathF.Abs(targetYawVel) > 0.05f || MathF.Abs(yawRate) > 0.12f) ? 18.0f : 13.5f;
                bool quadRevSlope3DUrg = isQuad && !isCanterOrGallopPre && !ws.IsScrambling && reversing &&
                                         (curHSpeed > quadRevUrgSpeed || groundN.Y < 0.945f) && remStanceSec[i] <= 0.040f;
                bool suppressSoftCanterPreempt = false;
                if (isCanterOrGallopPre && !ws.Geom.IsArachnidUp && n == 4 && ws.Phase[i] < duty - 0.02f)
                {
                    int diagP = 3 - i;
                    float targetRelDiag = GetTargetPhaseOffset(ws, i, diagP, steepBlend);
                    if (targetRelDiag < -0.05f && ws.Planted[diagP] && !ws.IsSwinging[diagP] &&
                        ShortestPhaseDiff(ws.Phase[diagP], ws.Phase[i]) > 0.03f)
                    {
                        suppressSoftCanterPreempt = true;
                    }
                }
                bool reachUrgent = minStanceElapsed && (suppressSoftCanterPreempt
                    ? (distNow >= maxLegR * hardReachFrac || latCrossed)
                    : ((stretching && (rPred >= reachTrig || footDrift >= driftTrig)) ||
                       ((!masterSpiderPhase || MathF.Abs(yawRate) >= 0.12f || stretching) && distNow >= maxLegR * hardReachFrac) ||
                       bipedSteep3DUrg || quadFwdSteep3DUrg || quadRevSlope3DUrg || arachnidTucked || latCrossed || latCrossingSoon || sagCrossing));
                bool quadPhasesSynchronized = isQuad;
                if (isQuad)
                {
                    for (int k = 1; k < n; k++)
                    {
                        if (MathF.Abs(ShortestPhaseDiff(ws.Phase[k], ws.Phase[0])) >= 0.08f)
                        {
                            quadPhasesSynchronized = false;
                            break;
                        }
                    }
                }
                bool earlyStartStep = allFeetPlanted && effMotionSpeed > 0.50f && footDrift >= 0.14f * ws.GeomScale &&
                                      (n == 2 ? (ws.Phase[i] >= ws.Phase[i ^ 1]) : (quadPhasesSynchronized && ((ws.Geom.IsArachnidUp || ws.QuadGaitAlpha >= 0.30f) ? (i == 0 || i == 3) : i == 1)));
                bool idleRecenter = effMotionSpeed <= 0.18f && footDrift > 0.55f * ws.GeomScale;

                // Never lift leg i if another eligible planted leg j is closer to over-extending or crossing midline (prevents trapping j)
                // when lifting i would consume the last available swing slot (curPlantedAll <= minRequired + 1).
                bool trapsUrgentOther = false;
                int minReqForTrap = ComputeMinSupport(ws, groundN.Y, reversing || ws.HasPendingPivot);
                bool quadDiagLocked = ws.Geom.IsArachnidUp || ws.QuadGaitAlpha >= 0.285f;
                bool completingTrotPair = isQuad && flatOpenQuadPre && !isCanterOrGallopPre && quadDiagLocked &&
                                          !reversing && ws.IsSwinging[3 - i];
                if (completingTrotPair)
                {
                    for (int k = 0; k < n; k++)
                    {
                        if (k == i || k == 3 - i || !ws.Planted[k] || ws.IsSwinging[k]) continue;
                        var legK = ws.Geom.Legs[k];
                        Vector3 hipK = pos + pelvisShiftPre + Vector3.Transform(legK.HipInCom * ws.GeomScale, qTotalPreHip);
                        Vector3 ankK = ws.FootSole[k] + ws.FootNormal[k] * (legK.AnkleH * ws.GeomScale);
                        float maxRK = MathF.Max(0.25f, legK.MaxLegReach * ws.GeomScale);
                        float reachK = (ankK - hipK).Length() / maxRK;
                        float arachHorizK = Vector2.Distance(new Vector2(ws.FootSole[k].X, ws.FootSole[k].Z), new Vector2(hipK.X, hipK.Z));
                        if ((reachK >= 0.945f && reachK > rPred + 0.01f) ||
                            (remStanceSec[k] <= 0.045f && remStanceSec[k] < remStanceSec[i] - 0.01f) ||
                            (ws.Geom.IsArachnidUp && arachHorizK < 0.54f * ws.GeomScale && !arachnidTucked))
                        {
                            completingTrotPair = false;
                            break;
                        }
                    }
                }
                if (!completingTrotPair &&
                    isQuad && !isCanterOrGallopPre && !ws.IsScrambling && !reversing && curPlantedAll == 3 && curHSpeed > 1.0f &&
                    !latCrossed && !(ws.Geom.IsArachnidUp && arachHorizNow < 0.56f * ws.GeomScale))
                {
                    float remPartner = float.PositiveInfinity;
                    for (int sIdx = 0; sIdx < n; sIdx++)
                    {
                        if (ws.IsSwinging[sIdx])
                        {
                            float remS = MathF.Max(3f * dt, ws.SwingDuration[sIdx] - ws.SwingElapsed[sIdx]);
                            if (remS < remPartner) remPartner = remS;
                        }
                    }
                    if (!float.IsFinite(remPartner)) remPartner = MathF.Max(3f * dt, swingDurNominal);
                    Quaternion qPredPartner = Quaternion.Normalize(qYaw * Quaternion.CreateFromAxisAngle(Vector3.UnitY, predYawPre * remPartner));
                    Vector3 posPartnerEnd = pos + predHorizPre * remPartner;
                    float nowMF = (MathF.Abs(yawRate) > 0.45f || MathF.Abs(targetYawVel) > 0.45f) ? 0.86f : 0.91f;
                    float endMF = (MathF.Abs(yawRate) > 0.45f || MathF.Abs(targetYawVel) > 0.45f) ? 0.89f : 0.94f;
                    for (int k = 0; k < n; k++)
                    {
                        if (k == i || !ws.Planted[k] || ws.IsSwinging[k]) continue;
                        var legK = ws.Geom.Legs[k];
                        Vector3 hipK = pos + pelvisShiftPre + Vector3.Transform(legK.HipInCom * ws.GeomScale, qTotalPreHip);
                        Vector3 hipKEnd = posPartnerEnd + Vector3.Transform(ws.PelvisOffset, qPredPartner) + Vector3.Transform(legK.HipInCom * ws.GeomScale, qPredPartner);
                        Vector3 ankK = ws.FootSole[k] + ws.FootNormal[k] * (legK.AnkleH * ws.GeomScale);
                        float maxRK = MathF.Max(0.25f, legK.MaxLegReach * ws.GeomScale);
                        float dKNow = (ankK - hipK).Length();
                        float dKEnd = (ankK - hipKEnd).Length();
                        if ((dKEnd >= dKNow - 0.01f && (dKNow > maxRK * nowMF || dKEnd > maxRK * endMF)) ||
                            dKNow > maxRK * 0.92f)
                        {
                            trapsUrgentOther = true;
                            break;
                        }
                    }
                }
                bool selfSteepOverExtended = isQuad && groundN.Y < 0.94f && !ws.IsScrambling && !reversing &&
                                             curPlantedAll <= minReqForTrap + 1 &&
                                             (distNow >= maxLegR * 0.92f || remStanceSec[i] <= 0.08f);
                if ((n == 2 || groundN.Y < 0.985f || (ws.Geom.IsArachnidUp && MathF.Abs(yawRate) <= 0.12f && ws.QuadGaitAlpha <= 0.30f) || curPlantedAll <= minReqForTrap + 1) && !completingTrotPair)
                {
                    for (int j = 0; j < n; j++)
                    {
                        if (j == i || !ws.Planted[j] || ws.IsSwinging[j]) continue;
                        if (isCanterOrGallopPre && !CanBeginSwing(ws, j, pos, qYaw, comXZ, velXZ, rideH, ws.Grounded, allowGallopTakeoff: gallopCruiseEligible, steepAhead: groundN.Y < (ws.Geom.IsArachnidUp ? 0.948f : 0.958f) && steepRampAhead)) continue;
                        var legJ = ws.Geom.Legs[j];
                        Vector3 hipJ = pos + pelvisShiftPre + Vector3.Transform(legJ.HipInCom * ws.GeomScale, n >= 4 ? qTotalPreHip : qYaw);
                        Vector3 ankJ = ws.FootSole[j] + ws.FootNormal[j] * (legJ.AnkleH * ws.GeomScale);
                        float reachFracJ = (ankJ - hipJ).Length() / MathF.Max(0.25f, legJ.MaxLegReach * ws.GeomScale);
                        bool jUrgentSteep = isQuad && !centerHit.FromStaticBoxOrMesh && !curbAhead && groundN.Y < 0.94f && !ws.IsScrambling && !reversing &&
                                            curPlantedAll <= minReqForTrap + 1 &&
                                            ((reachFracJ >= 0.92f && reachFracJ > rPred + 0.01f) ||
                                             (rawRem3D[j] <= 0.135f && rawRem3D[j] < rawRem3D[i] - 0.006f) ||
                                             (remStanceSec[j] <= 0.08f && remStanceSec[j] < remStanceSec[i] - 0.01f));
                        bool criticalJSteep = !ws.Geom.IsArachnidUp && !centerHit.FromStaticBoxOrMesh && !curbAhead && (reachFracJ >= 0.950f || rawRem3D[j] <= 0.065f) &&
                                              (reachFracJ > (distNow / maxLegR) + 0.02f || rawRem3D[j] < rawRem3D[i] - 0.015f);
                        if (jUrgentSteep &&
                            !(MathF.Abs(leg.RestFootXZ.X) > 0.10f && latOwnCurr < 0.04f * ws.GeomScale) &&
                            (!sagCrossing || criticalJSteep || (remStanceSec[j] <= 0.07f && distNow < maxLegR * 0.88f && reachFracJ > (distNow / maxLegR) + 0.04f)))
                        {
                            trapsUrgentOther = true;
                            break;
                        }
                        float minRemTrap = isFlatStraightPre ? 0.085f : 0.11f;
                        float minReachTrap = isFlatStraightPre ? 0.91f : 0.92f;
                        bool useCriticalTuck = ws.IsScrambling || (curHSpeed < 1.5f && MathF.Abs(yawRate) > 0.35f);
                        if (!(useCriticalTuck ? criticalArachTuck : arachnidTucked) && !latCrossed && !latCrossingSoon && !sagCrossing &&
                            ((remStanceSec[j] < minRemTrap && remStanceSec[j] < remStanceSec[i] - 0.001f) ||
                             (reachFracJ >= minReachTrap && reachFracJ > rPred + 0.012f)))
                        {
                            trapsUrgentOther = true;
                            break;
                        }
                        if (isCanterOrGallopPre && curPlantedAll == 2 && !latCrossed && !criticalArachTuck &&
                            remStanceSec[j] < 0.095f && remStanceSec[i] > remStanceSec[j] + 0.02f)
                        {
                            trapsUrgentOther = true;
                            break;
                        }
                        if (!latCrossed && !(ws.IsScrambling && latCrossingSoon) && MathF.Abs(legJ.RestFootXZ.X) > 0.10f)
                        {
                            float sideSignJ = legJ.RestFootXZ.X >= 0f ? 1f : -1f;
                            float latJ = Vector3.Transform(new Vector3(ws.FootSole[j].X - pos.X, 0f, ws.FootSole[j].Z - pos.Z), qYawInv).X * sideSignJ;
                            if (n == 2)
                            {
                                float minLatJ2 = (curHSpeed > 17.5f && MathF.Abs(yawRate) > 0.65f) ? 0.25f * ws.GeomScale : 0.175f * ws.GeomScale;
                                if (latJ < minLatJ2 && latJ < latOwnCurr - 0.01f)
                                {
                                    trapsUrgentOther = true;
                                    break;
                                }
                            }
                            else
                            {
                                bool skipLowUrgencyLatBlock = selfSteepOverExtended &&
                                                              latJ >= 0.04f * ws.GeomScale &&
                                                              reachFracJ < (distNow / maxLegR) - 0.01f &&
                                                              remStanceSec[j] > remStanceSec[i] + 0.01f;
                                if (!skipLowUrgencyLatBlock)
                                {
                                    float latJNext = Vector3.Transform(new Vector3(ws.FootSole[j].X - posTrap4.X, 0f, ws.FootSole[j].Z - posTrap4.Z), qTrap4Inv).X * sideSignJ;
                                    float trapLatThresh = 0.22f * ws.GeomScale;
                                    float minLatSafe = reversing ? 0.26f * ws.GeomScale : 0.18f * ws.GeomScale;
                                    if (latJ < minLatSafe ||
                                        ((ws.IsScrambling || MathF.Abs(yawRate) > 0.5f || MathF.Abs(targetYawVel) > 0.5f) &&
                                         latJNext < trapLatThresh && latJNext < latJ &&
                                         (MathF.Abs(leg.RestFootXZ.X) <= 0.10f || latJ < latOwnCurr)))
                                    {
                                        trapsUrgentOther = true;
                                        break;
                                    }
                                }
                            }
                        }
                        if (ws.Geom.IsArachnidUp && (ws.IsScrambling || reversing))
                        {
                            float arachHorizJ = Vector2.Distance(new Vector2(ws.FootSole[j].X, ws.FootSole[j].Z), new Vector2(hipJ.X, hipJ.Z));
                            if (arachHorizJ < 0.72f * ws.GeomScale && arachHorizJ < arachHorizNow - 0.04f * ws.GeomScale)
                            {
                                trapsUrgentOther = true;
                                break;
                            }
                        }
                    }
                }
                if (trapsUrgentOther) continue;

                if ((phaseReady || reachUrgent || earlyStartStep || idleRecenter) &&
                    CanBeginSwing(ws, i, pos, qYaw, comXZ, velXZ, rideH, ws.Grounded, allowGallopTakeoff: gallopCruiseEligible, steepAhead: groundN.Y < (ws.Geom.IsArachnidUp ? 0.948f : 0.958f) && steepRampAhead, allowNonDiagUrgent: isQuad && ws.Geom.IsArachnidUp && reversing && (curHSpeed > quadRevUrgSpeed || groundN.Y < 0.945f)))
                {
                    float overdueLead = isQuad && phaseReady ? MathF.Max(0f, ws.Phase[i] - duty) * 2.5f : 0f;
                    float remUrg = remStanceSec[i] < 0.12f ? (0.12f - remStanceSec[i]) * 18.0f : 0f;
                    if (isQuad && !centerHit.FromStaticBoxOrMesh && !curbAhead && groundN.Y < 0.94f && !ws.IsScrambling && !reversing && rawRem3D[i] < 0.14f)
                    {
                        remUrg = MathF.Max(remUrg, (0.14f - MathF.Max(-0.04f, rawRem3D[i])) * 24.0f);
                    }
                    if (isCanterOrGallopPre && !reachUrgent && distNow < maxLegR * 0.90f)
                    {
                        remUrg *= 0.25f;
                    }
                    float midlineUrg = (latCrossed || sagCrossing) ? 3.2f : (latCrossingSoon ? 1.8f : 0f);
                    float urgency = (reachUrgent ? 2.0f + rPred : 0f) + (arachnidTucked ? 1.5f : 0f) + midlineUrg + remUrg + (phaseReady ? 1.0f + 0.5f * manifoldLead + overdueLead : 0f) + (earlyStartStep ? 0.5f : 0f) + footDrift;
                    if (urgency > bestUrgency)
                    {
                        bestUrgency = urgency;
                        bestCandidate = i;
                    }
                }
            }

            bool enteringGallopSuspension = false;
            if (bestCandidate >= 0)
            {
                // Cap swing duration by the physical remaining horizontal reach of the REMAINING planted stance leg(s)
                // accounting for BOTH linear translation and yaw rotation (hip velocity = horizVel + omega x r_hip)
                // so the swinging foot always lands before any stance leg reaches maxReach (zero stance-foot slip).
                bool allowQuadDiagTrot = n == 4 && !isCanterOrGallopPre && (ws.Geom.IsArachnidUp || ws.QuadGaitAlpha >= 0.285f) &&
                                         groundN.Y >= 0.94f && !(groundN.Y < (ws.Geom.IsArachnidUp ? 0.948f : 0.958f) && steepRampAhead) && !steepSlopeAhead &&
                                         !ws.IsScrambling && !reversing && !ws.HasPendingPivot &&
                                         (curHSpeed > 13.5f || steepBlend < 0.12f || flatOpenQuadPre);
                float actualSwingDur = swingDurNominal;
                float minSafeDur = float.PositiveInfinity;
                int diagTrotCheck = allowQuadDiagTrot ? 3 - bestCandidate : -1;
                for (int i = 0; i < n; i++)
                {
                    if (i != bestCandidate && remStanceSec[i] < minSafeDur)
                    {
                        minSafeDur = remStanceSec[i];
                    }
                }
                if (allowQuadDiagTrot && ws.IsSwinging[3 - bestCandidate])
                {
                    float remPartnerSwing = ws.SwingDuration[3 - bestCandidate] - ws.SwingElapsed[3 - bestCandidate];
                    if (remPartnerSwing > 0.01f)
                    {
                        actualSwingDur = Math.Clamp(remPartnerSwing, MathF.Min(0.11f, actualSwingDur), actualSwingDur);
                    }
                    if (float.IsFinite(minSafeDur))
                    {
                        actualSwingDur = MathF.Min(actualSwingDur, Math.Clamp(minSafeDur, 0.055f, 0.32f));
                    }
                }
                else if (float.IsFinite(minSafeDur))
                {
                    if (isQuad)
                    {
                        bool hardZigZagArach = ws.Geom.IsArachnidUp && isCanterOrGallopPre && MathF.Abs(targetYawVel) > 0.85f && ws.QuadGaitAlpha >= 0.63f;
                        bool turnTightCanter = isCanterOrGallopPre && (MathF.Abs(yawRate) > 0.90f || hardZigZagArach || (!ws.Geom.IsArachnidUp ? false : (ws.QuadGaitAlpha >= 0.70f && MathF.Abs(yawRate) > 0.35f)));
                        bool gallopWaitFloor = !gallopCruiseEligible &&
                                               (ws.QuadGaitAlpha > 0.75f ||
                                                (ws.QuadGaitAlpha >= 0.75f && (MathF.Abs(yawRate) > 0.85f || MathF.Abs(targetYawVel) > 0.85f)));
                        float minQuadSafeFloor = gallopCruiseEligible
                            ? Math.Clamp(swingDurNominal, 0.18f, 0.32f)
                            : ((isCanterOrGallopPre && !turnTightCanter && !gallopWaitFloor) ? 0.14f : 0.055f);
                        float maxSafeSwing = Math.Clamp(minSafeDur, minQuadSafeFloor, 0.32f);
                        actualSwingDur = MathF.Min(actualSwingDur, maxSafeSwing);
                        if (gallopCruiseEligible)
                        {
                            actualSwingDur = MathF.Max(actualSwingDur, minQuadSafeFloor);
                        }
                    }
                    else
                    {
                        bool flatStraightAny = groundN.Y > 0.99f && MathF.Abs(yawRate) < 0.08f && MathF.Abs(targetYawVel) < 0.08f &&
                                               Vector3.Dot(horizVel, Vector3.Transform(Vector3.UnitZ, qYaw)) > 1.0f;
                        bool flatStraightWalk = flatStraightAny && curHSpeed <= 15.5f;
                        float physFastBound = (curHSpeed > 18f || groundN.Y < 0.90f)
                            ? Math.Clamp((meanHalfChord * 1.15f) / MathF.Max(6.0f, curHSpeed), 0.062f, 0.10f)
                            : 0.10f;
                        float minSwingBound = flatStraightWalk
                            ? Math.Clamp((meanHalfChord * 1.62f) / MathF.Max(6.0f, curHSpeed), 0.14f, 0.23f)
                            : physFastBound;
                        actualSwingDur = MathF.Min(actualSwingDur, Math.Clamp(minSafeDur, minSwingBound, 0.34f));
                        if (bipedRunFlightEligible && groundN.Y >= 0.985f && !curbAhead)
                        {
                            actualSwingDur = MathF.Max(actualSwingDur, MathF.Min(swingDurNominal, 0.365f));
                        }
                        if (curHSpeed > 17.5f && MathF.Abs(yawRate) > 0.65f)
                        {
                            actualSwingDur = MathF.Min(actualSwingDur, 0.115f);
                        }
                    }
                }
                if (isCanterOrGallopPre)
                {
                    float phaseErr = 0f;
                    int refs = 0;
                    for (int j = 0; j < n; j++)
                    {
                        if (j == bestCandidate) continue;
                        float deltaIJ = GetTargetPhaseOffset(ws, bestCandidate, j, steepBlend);
                        phaseErr += ShortestPhaseDiff(ws.Phase[j] + deltaIJ, ws.Phase[bestCandidate]);
                        refs++;
                    }
                    if (refs > 0)
                    {
                        float avgErr = phaseErr / refs;
                        float modulated = actualSwingDur * (1f - Math.Clamp(avgErr * 0.65f, -0.18f, 0.25f));
                        if (gallopCruiseEligible || !float.IsFinite(minSafeDur) || modulated <= minSafeDur || avgErr > 0f)
                        {
                            bool hardZigZagArachC = ws.Geom.IsArachnidUp && isCanterOrGallopPre && MathF.Abs(targetYawVel) > 0.85f && ws.QuadGaitAlpha >= 0.63f;
                            bool tightArachCanterTurn = ws.Geom.IsArachnidUp && ws.QuadGaitAlpha >= 0.70f && MathF.Abs(yawRate) > 0.35f;
                            bool gallopWaitCanterClamp = !gallopCruiseEligible &&
                                                         (hardZigZagArachC ||
                                                          ws.QuadGaitAlpha > 0.75f ||
                                                          (ws.QuadGaitAlpha >= 0.75f && (MathF.Abs(yawRate) > 0.85f || MathF.Abs(targetYawVel) > 0.85f)));
                            float minCanterClamp = gallopWaitCanterClamp
                                ? 0.055f
                                : ((MathF.Abs(yawRate) <= 0.90f && !tightArachCanterTurn) ? 0.18f : 0.08f);
                            if (!ws.Geom.IsArachnidUp && (MathF.Abs(yawRate) > 0.50f || MathF.Abs(targetYawVel) > 0.70f) && avgErr > 0.03f)
                            {
                                minCanterClamp = MathF.Min(minCanterClamp, 0.12f);
                            }
                            if (ws.QuadGaitAlpha <= 0.56f && (MathF.Abs(yawRate) > 0.35f || MathF.Abs(targetYawVel) > 0.35f) &&
                                float.IsFinite(minSafeDur) && minSafeDur < minCanterClamp)
                            {
                                minCanterClamp = MathF.Max(0.08f, minSafeDur);
                            }
                            float maxCanterClamp = (gallopWaitCanterClamp && float.IsFinite(minSafeDur))
                                ? MathF.Max(minCanterClamp, MathF.Min(0.295f, minSafeDur))
                                : 0.295f;
                            actualSwingDur = Math.Clamp(modulated, minCanterClamp, maxCanterClamp);
                        }
                    }
                }
                if (isQuad && !centerHit.FromStaticBoxOrMesh && !curbAhead && groundN.Y < 0.935f && !ws.IsScrambling)
                {
                    actualSwingDur = MathF.Min(actualSwingDur, (!ws.Geom.IsArachnidUp && (groundN.Y < 0.920f || steepTerrainDropAhead)) ? 0.055f : 0.085f);
                }

                // Commit swing for bestCandidate (cap desiredHorizVel during IsScrambling so forward capture-point bias doesn't cross midline!)
                Vector3 swingDesHoriz = (ws.IsScrambling && desHSpeed > ContenderScramble.WalkerMaxSpeedMps)
                    ? Vector3.Normalize(desHoriz) * ContenderScramble.WalkerMaxSpeedMps
                    : desHoriz;
                if (allowQuadDiagTrot)
                {
                    int diagPartner = diagTrotCheck;
                    bool otherStanceHasMargin = true;
                    bool flatStraightQuadTrot = steepBlend < 0.05f && MathF.Abs(yawRate) < 0.08f && MathF.Abs(targetYawVel) < 0.08f;
                    float lookAheadSec = flatStraightQuadTrot ? MathF.Max(3f * dt, actualSwingDur * 0.85f) : MathF.Max(4.5f * dt, actualSwingDur);
                    Quaternion qPredEnd = Quaternion.Normalize(qYaw * Quaternion.CreateFromAxisAngle(Vector3.UnitY, predYawPre * lookAheadSec));
                    Quaternion qPredEndTotal = Quaternion.Normalize(qPredEnd * Quaternion.CreateFromYawPitchRoll(0f, ws.LeanPitch, ws.LeanRoll));
                    Vector3 arcMovePred = MathF.Abs(predYawPre) > 0.05f
                        ? Vector3.Transform(predHorizPre, Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f * predYawPre * lookAheadSec))
                        : predHorizPre;
                    Vector3 posPredEnd = pos + arcMovePred * lookAheadSec;
                    float turnNowMF = curHSpeed >= 10.0f ? 0.89f : 0.86f;
                    float turnEndMF = curHSpeed >= 10.0f ? 0.93f : 0.89f;
                    float nowMarginFrac = flatStraightQuadTrot ? 0.93f : ((MathF.Abs(yawRate) > 0.45f || MathF.Abs(targetYawVel) > 0.45f) ? turnNowMF : 0.89f);
                    float endMarginFrac = flatStraightQuadTrot ? 0.98f : ((MathF.Abs(yawRate) > 0.45f || MathF.Abs(targetYawVel) > 0.45f) ? turnEndMF : 0.92f);
                    for (int k = 0; k < n; k++)
                    {
                        if (k == bestCandidate || k == diagPartner || !ws.Planted[k] || ws.IsSwinging[k]) continue;
                        var legK = ws.Geom.Legs[k];
                        Vector3 hipK = pos + pelvisShiftPre + Vector3.Transform(legK.HipInCom * ws.GeomScale, qTotalPreHip);
                        Vector3 hipKEnd = posPredEnd + Vector3.Transform(ws.PelvisOffset, qPredEnd) + Vector3.Transform(legK.HipInCom * ws.GeomScale, qPredEndTotal);
                        Vector3 ankK = ws.FootSole[k] + ws.FootNormal[k] * (legK.AnkleH * ws.GeomScale);
                        float maxRK = MathF.Max(0.25f, legK.MaxLegReach * ws.GeomScale);
                        float dKNow = (ankK - hipK).Length();
                        float dKEnd = (ankK - hipKEnd).Length();
                        if ((flatStraightQuadTrot || dKEnd >= dKNow - 0.01f) && (dKNow > maxRK * nowMarginFrac || dKEnd > maxRK * endMarginFrac))
                        {
                            otherStanceHasMargin = false;
                            break;
                        }
                        if (ws.Geom.IsArachnidUp && !flatStraightQuadTrot)
                        {
                            Vector2 fXZ = new(ws.FootSole[k].X, ws.FootSole[k].Z);
                            Vector2 h0 = new(hipK.X, hipK.Z);
                            Vector2 h1 = new(hipKEnd.X, hipKEnd.Z);
                            Vector2 seg = h1 - h0;
                            float segLenSq = seg.LengthSquared();
                            float uSeg = segLenSq > 1e-6f ? Math.Clamp(Vector2.Dot(fXZ - h0, seg) / segLenSq, 0f, 1f) : 0f;
                            Vector2 closestH = h0 + seg * uSeg;
                            if (Vector2.Distance(fXZ, closestH) < 0.56f * ws.GeomScale)
                            {
                                otherStanceHasMargin = false;
                                break;
                            }
                        }
                    }
                    bool liftDiagTogether = otherStanceHasMargin &&
                        ws.Planted[diagPartner] && !ws.IsSwinging[diagPartner] &&
                        (ws.Phase[diagPartner] >= duty - 0.10f ||
                         MathF.Abs(ShortestPhaseDiff(ws.Phase[diagPartner], ws.Phase[bestCandidate])) <= 0.20f);
                    if (liftDiagTogether)
                    {
                        float minOtherSafe = float.PositiveInfinity;
                        for (int k = 0; k < n; k++)
                        {
                            if (k != bestCandidate && k != diagPartner && remStanceSec[k] < minOtherSafe)
                                minOtherSafe = remStanceSec[k];
                        }
                        actualSwingDur = float.IsFinite(minOtherSafe)
                            ? MathF.Min(swingDurNominal, Math.Clamp(minOtherSafe, 0.055f, 0.32f))
                            : swingDurNominal;
                    }
                    BeginLegSwing(ws, bestCandidate, pos, qYaw, horizVel, swingDesHoriz, yawRate, targetYawVel, rideH, crouchM, actualSwingDur, duty, terrain, queryWorld);
                    ws.LiftedInPreStep[bestCandidate] = true;
                    if (liftDiagTogether &&
                        CanBeginSwing(ws, diagPartner, pos, qYaw, comXZ, velXZ, rideH, ws.Grounded, steepAhead: groundN.Y < (ws.Geom.IsArachnidUp ? 0.948f : 0.958f) && steepRampAhead))
                    {
                        BeginLegSwing(ws, diagPartner, pos, qYaw, horizVel, swingDesHoriz, yawRate, targetYawVel, rideH, crouchM, actualSwingDur, duty, terrain, queryWorld);
                        ws.LiftedInPreStep[diagPartner] = true;
                    }
                }
                else
                {
                    BeginLegSwing(ws, bestCandidate, pos, qYaw, horizVel, swingDesHoriz, yawRate, targetYawVel, rideH, crouchM, actualSwingDur, duty, terrain, queryWorld);
                    ws.LiftedInPreStep[bestCandidate] = true;
                    if (gallopCruiseEligible && curPlantedAll == 1)
                    {
                        enteringGallopSuspension = true;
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
            float maxSupportAboveGround = (curHSpeed > 14.0f && groundN.Y < 0.99f) ? (n >= 4 ? 0.04f : 0.0f) : (activelyMoving ? 0.10f : 0.08f);
            float clampedSupportPlaneY = plantedCount > 0
                ? Math.Clamp(supportPlaneY, groundY - 0.25f, groundY + maxSupportAboveGround)
                : groundY;
            float refGroundY = MathF.Max(clampedSupportPlaneY, groundY - 0.12f);
            if (curbAhead)
            {
                refGroundY = MathF.Max(refGroundY, curbSurfaceY);
            }

            if (activelyMoving && !centerHit.FromStaticBoxOrMesh && !curbAhead &&
                groundN.Y >= WalkerState.MaxWalkableNormalY && groundN.Y < 0.96f &&
                !ws.IsScrambling && !ws.InExternalBlastArc)
            {
                refGroundY = MathF.Max(refGroundY, groundY - 0.015f);
            }
            float curbClearance = curbAhead ? 0.08f : 0f;
            float slopeSin = MathF.Sqrt(MathF.Max(0f, 1f - groundN.Y * groundN.Y));
            float crouchEase = Math.Clamp((-ws.PelvisOffset.Y - 0.35f) / 0.55f, 0f, 1f);
            float slopeLiftBlend = Math.Clamp((slopeSin - 0.08f) / 0.24f, 0f, 1f);
            float skinLift = activelyMoving ? WalkerState.SkinLiftM * slopeLiftBlend * (1f - crouchEase) : 0f;
            float quadSlopeCap = 0.10f + 0.06f * Math.Clamp((slopeSin - 0.38f) / 0.05f, 0f, 1f);
            float effSlopeLift = activelyMoving
                ? MathF.Min(slopeLift, n >= 4 ? quadSlopeCap : 0.08f) * slopeLiftBlend * (n == 2 ? (1f - crouchEase) : 1f)
                : 0f;
            float slopeReachComDrop = 0f;
            if (ws.Grounded && !curbAhead && !ws.IsScrambleClimbing && groundN.Y < 0.94f)
            {
                float maxSlopeCrouch = MathF.Min(1.18f, 0.32f * rideH);
                float baseHipYShift = refGroundY + rideH - pos.Y - maxSlopeCrouch;
                Quaternion qTotalPre = Quaternion.Normalize(qYaw * Quaternion.CreateFromYawPitchRoll(0f, ws.LeanPitch, ws.LeanRoll));
                float minComDropAllowed = 0f;
                float maxComDropSafe = MathF.Min(1.12f, rideH * 0.24f);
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
                bool allowUphillSlopeFollow = n >= 4 && !centerHit.FromStaticBoxOrMesh && !curbAhead &&
                                              groundN.Y >= WalkerState.MaxWalkableNormalY &&
                                              !ws.IsScrambling && !ws.InExternalBlastArc &&
                                              bottomClearance <= 0.35f;
                float terrainFollowVy = (!centerHit.FromStaticBoxOrMesh && signedSlopeVy < 0f)
                    ? MathF.Max(-10.0f, signedSlopeVy)
                    : (allowUphillSlopeFollow ? Math.Clamp(signedSlopeVy, 0f, 12.5f) : 0f);
                float rawY = mass * WalkerState.ArenaGravity + kpY * (targetComY - pos.Y) - kdY * (vel.Y - terrainFollowVy);
                bool bipedNearTakeoff = n == 2 && plantedCount == 1;
                if (bipedNearTakeoff)
                {
                    bipedNearTakeoff = false;
                    for (int k = 0; k < n; k++)
                    {
                        if (ws.Planted[k] && !ws.IsSwinging[k] && (ws.Phase[k] >= duty * 0.25f || remStanceSec[k] <= 0.12f))
                        {
                            bipedNearTakeoff = true;
                            break;
                        }
                    }
                }
                bool isGallopPushOff = !curbAhead && !slopeBelow985Ahead && gallopCruiseEligible &&
                                       !enteringGallopSuspension && ws.GallopTakeoffTimer > 0f && plantedCount == 1 &&
                                       (n == 4 ? vel.Y < 0.35f : (bipedNearTakeoff && vel.Y < 1.40f));
                if (isGallopPushOff)
                {
                    float pushVy = n == 2
                        ? Math.Clamp(0.5f * WalkerState.ArenaGravity * (Math.Clamp((0.5f - duty) / MathF.Max(0.95f, baseFreq), 0.08f, 0.145f) + 0.025f), 0.85f, 1.45f)
                        : 0.52f;
                    float maxPushAcc = n == 2 ? 52f : 36f;
                    float neededAccY = Math.Clamp((pushVy - vel.Y) / MathF.Max(dt, 1f / 60f), 0f, maxPushAcc);
                    rawY = mass * (WalkerState.ArenaGravity + neededAccY);
                }
                float crestAbsorbMinSpd = ((n >= 4 && groundN.Y < 0.99f) || spec.MaxSpeed <= 18.0f) ? 10.0f : 4.0f;
                bool steepQuadClimb = n >= 4 && groundN.Y < 0.94f;
                float crestVyMargin = steepQuadClimb ? 0.55f : 0.25f;
                bool crestClearOk = n == 2 || bottomClearance > 0.08f || groundN.Y >= 0.99f;
                bool curbVyDamp = curbAhead && vel.Y > 1.55f && !ws.InExternalBlastArc;
                if (curbVyDamp)
                {
                    rawY = MathF.Min(rawY, -mass * (vel.Y - 1.55f) * 22f);
                }
                else if (!isGallopPushOff && vel.Y > MathF.Max(n >= 4 ? 1.45f : 1.65f, slopeExpectedVy + 0.65f) && (curbAhead || (groundN.Y > 0.96f && !ws.InExternalBlastArc)))
                {
                    rawY = MathF.Min(rawY, mass * WalkerState.ArenaGravity * 0.15f);
                }
                else if (!isGallopPushOff && vel.Y > MathF.Max(7.5f, slopeExpectedVy + 1.5f) && !ws.InExternalBlastArc)
                {
                    rawY = MathF.Min(rawY, mass * WalkerState.ArenaGravity * 0.25f);
                }
                else if (!isGallopPushOff && curHSpeed > crestAbsorbMinSpd && crestClearOk && vel.Y > slopeExpectedVy + crestVyMargin && ws.WasGrounded && !ws.InExternalBlastArc && !curbAhead)
                {
                    rawY = MathF.Min(rawY, -mass * WalkerState.ArenaGravity * 1.8f);
                }
                // Allow grounded stance legs to absorb convex hill crests when moving fast and rising faster than the slope ahead or lifting off;
                // never press a stationary or steady-climbing capsule downward into the ground (which multiplies Box3D capsule friction!).
                float minForceY = (bottomClearance <= 0.08f)
                    ? 0f
                    : (curbVyDamp
                        ? -mass * WalkerState.ArenaGravity * 1.8f
                        : ((!isGallopPushOff && curHSpeed > crestAbsorbMinSpd && ws.WasGrounded && !ws.InExternalBlastArc && !curbAhead && bottomClearance < 0.65f &&
                            (bottomClearance > 0.16f || (crestClearOk && vel.Y > slopeExpectedVy + crestVyMargin)))
                            ? -mass * WalkerState.ArenaGravity * 2.2f
                            : 0f));
                bool undergroundSpringBoost = bottomClearance < -0.02f && !curbAhead && !centerHit.FromStaticBoxOrMesh;
                float maxForceY = undergroundSpringBoost
                    ? mass * WalkerState.ArenaGravity * 4.5f
                    : ((curbAhead && n >= 4) ? mass * WalkerState.ArenaGravity * 1.45f : mass * WalkerState.ArenaGravity * 2.2f);
                if (isGallopPushOff)
                {
                    maxForceY = MathF.Max(maxForceY, rawY);
                }
                if (undergroundSpringBoost)
                {
                    rawY += (-bottomClearance) * mass * 240f;
                }
                forceY = Math.Clamp(rawY, minForceY, maxForceY);
            }

            // Distribute vertical normal GRF across planted legs & maintain stance LoadG >= 0.32*legCapScale while Planted && Grounded
            float refLoadN = WalkerState.ComputeRefLoadN(mass, n);
            float normalSupportY = MathF.Max(0f, forceY);
            for (int i = 0; i < n; i++)
            {
                if (legWeight[i] > 0f && totalLegWeight > 1e-4f)
                {
                    float legCapScale = 0.25f + 0.75f * Math.Clamp(legInteg[i], 0f, 1f);
                    float fi = normalSupportY * (legWeight[i] / totalLegWeight) * legCapScale;
                    float minStanceLoadG = 0.32f * legCapScale;
                    float effFi = MathF.Max(fi, minStanceLoadG * refLoadN);
                    ws.LastFootForceY[i] = effFi;
                    ws.LoadG[i] = Math.Clamp(effFi / refLoadN, 0f, 5.1f);
                }
                else
                {
                    ws.LastFootForceY[i] = 0f;
                    ws.LoadG[i] = 0f;
                }
            }

            // Horizontal stance-foot traction & uphill grade thrust (during active scramble, [Space] is scramble-climb, not handbrake)
            Vector3 targetHoriz = (brakeCmd && !ws.IsScrambling) ? Vector3.Zero : desHoriz;
            bool bastionCrestCap = isQuad && !ws.Geom.IsArachnidUp && !ws.IsScrambling && !brakeCmd && !centerHit.FromStaticBoxOrMesh && !curbAhead &&
                                   (steepTerrainDropAhead ||
                                    (groundN.Y < 0.955f &&
                                     Vector3.Dot(targetHoriz, new Vector3(groundN.X, 0f, groundN.Z)) > -0.35f));
            bool isQuadSteepOverspeed = isQuad && !ws.Geom.IsArachnidUp && !ws.IsScrambling && !centerHit.FromStaticBoxOrMesh && !curbAhead && (groundN.Y < 0.945f || bastionCrestCap) &&
                                        !brakeCmd && curHSpeed > maxSpd * 0.48f;
            float steepCapScaleRef = 1f;
            if (isQuad && !ws.IsScrambling && !centerHit.FromStaticBoxOrMesh && !curbAhead && (groundN.Y < 0.945f || bastionCrestCap) && !brakeCmd)
            {
                float steepCapScale;
                bool arachUphill = ws.Geom.IsArachnidUp &&
                                   !reversing &&
                                   Vector3.Dot(targetHoriz, new Vector3(groundN.X, 0f, groundN.Z)) < -0.50f &&
                                   Vector3.Dot(horizVel, new Vector3(groundN.X, 0f, groundN.Z)) < -0.50f;
                if (ws.Geom.IsArachnidUp && !arachUphill)
                {
                    if (groundN.Y >= 0.940f)
                    {
                        float steepSpdT = Math.Clamp((0.945f - groundN.Y) / (0.945f - 0.940f), 0f, 1f);
                        steepCapScale = 1.0f - (1.0f - 0.55f) * steepSpdT;
                    }
                    else if (groundN.Y >= 0.898f)
                    {
                        float extraT = Math.Clamp((0.940f - groundN.Y) / (0.940f - 0.898f), 0f, 1f);
                        steepCapScale = 0.55f - (0.55f - 0.52f) * extraT;
                    }
                    else
                    {
                        float duneT = Math.Clamp((0.898f - groundN.Y) / (0.898f - 0.72f), 0f, 1f);
                        steepCapScale = 0.52f - (0.52f - 0.38f) * duneT;
                    }
                }
                else if (groundN.Y >= 0.927f)
                {
                    float topNy = bastionCrestCap ? 0.955f : 0.945f;
                    float lowScale = bastionCrestCap ? 0.50f : 0.62f;
                    float steepSpdT = Math.Clamp((topNy - groundN.Y) / (topNy - 0.927f), 0f, 1f);
                    steepCapScale = 1.0f - (1.0f - lowScale) * steepSpdT;
                    if (bastionCrestCap && steepTerrainDropAhead)
                    {
                        steepCapScale = MathF.Min(steepCapScale, 0.45f);
                    }
                }
                else if (groundN.Y >= 0.898f)
                {
                    float highScale = bastionCrestCap ? 0.50f : 0.62f;
                    float extraT = Math.Clamp((0.927f - groundN.Y) / (0.927f - 0.898f), 0f, 1f);
                    steepCapScale = highScale - (highScale - 0.52f) * extraT;
                }
                else
                {
                    float duneT = Math.Clamp((0.898f - groundN.Y) / (0.898f - 0.72f), 0f, 1f);
                    steepCapScale = 0.52f - (0.52f - 0.38f) * duneT;
                }
                steepCapScaleRef = steepCapScale;
                float steepMaxTargetSpd = maxSpd * steepCapScale;
                float thLen = targetHoriz.Length();
                if (thLen > steepMaxTargetSpd && thLen > 1e-4f)
                {
                    targetHoriz *= steepMaxTargetSpd / thLen;
                }
            }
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
            int reqTractionSupport = ComputeMinSupport(ws, groundN.Y, reversing);
            if (groundN.Y >= 0.94f && !reversing && reqTractionSupport > 2)
            {
                reqTractionSupport = 2;
            }
            float supportTractionScale = plantedCount >= reqTractionSupport ? 1.0f : 0.72f;
            maxHorizAccel *= supportTractionScale;

            // Uphill slope gravity compensation on walkable slopes (<= 35 deg), never exceeding flat speed;
            // downhill-only static friction brake when stopped on any grounded slope.
            Vector3 slopeForce = Vector3.Zero;
            float stallAssist = 0f;
            bool trackedUphillStall = false;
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
                                        ? Math.Clamp(1.0f - 0.25f * slopeSin, 0.76f, 1f)
                                        : Math.Clamp(1.0f - 0.55f * slopeSin, 0.58f, 1f);
                                    float desUphillComp = MathF.Max(0f, Vector3.Dot(desHoriz, -downhillHoriz));
                                    float maxUphillComp = desUphillComp * gradeScale;
                                    float uphillTargetComp = Vector3.Dot(targetHoriz, -downhillHoriz);
                                    if (uphillTargetComp > maxUphillComp)
                                    {
                                        targetHoriz -= (-downhillHoriz) * (uphillTargetComp - maxUphillComp);
                                    }
                                    float uphillTargetSpd = MathF.Max(0f, Vector3.Dot(targetHoriz, -downhillHoriz));
                                    float uphillCurSpd = Vector3.Dot(horizVel, -downhillHoriz);
                                    bool allowUphillStallCheck = slopeSin > 0.378f
                                        ? (uphillCmdDot > 0.15f && uphillCurSpd < 2.2f)
                                        : (uphillCmdDot > 0.85f && MathF.Abs(yawRate) < 0.15f && MathF.Abs(targetYawVel) < 0.15f &&
                                           desHSpeed >= MathF.Max(4f, spec.MaxSpeed) * 0.90f && curHSpeed < 2.0f);
                                    if (ws.Grounded && desHSpeed > 0.5f && allowUphillStallCheck)
                                    {
                                        trackedUphillStall = true;
                                        if (uphillCurSpd - ws.PrevUphillSpeed < 0.03f)
                                        {
                                            ws.UphillStallTicks = (byte)Math.Min(255, ws.UphillStallTicks + 1);
                                        }
                                        else
                                        {
                                            ws.UphillStallTicks = 0;
                                        }
                                        ws.PrevUphillSpeed = uphillCurSpd;
                                        int stallDelay = slopeSin > 0.378f ? 6 : 8;
                                        stallAssist = Math.Clamp((ws.UphillStallTicks - stallDelay) / 6f, 0f, 1f);
                                    }
                                    // Smooth uphill drive scaling across 3..22 deg so climb speed never out-accelerates flat;
                                    // non-arachnid quadrupeds keep low-speed crawl torque so heavy Bastion climbs 22 deg without stalling.
                                    if (slopeSin <= 0.39f && !isBrakingOrReversing)
                                    {
                                        float quadLowSpdExempt = (n >= 4 && !ws.Geom.IsArachnidUp)
                                            ? Math.Clamp((uphillCurSpd - 3.5f) / 6.0f, slopeSin > 0.355f ? 0f : 0.25f, 1f)
                                            : 1f;
                                        maxHorizAccel *= 1f - Math.Clamp((slopeSin - 0.05f) / 0.34f, 0f, 1f) * 0.14f * uphillCmdDot * quadLowSpdExempt;
                                    }
                                    // On <= 22 deg slopes, only compensate genuine Box3D contact deficit strictly below uphillTargetSpd;
                                    // steep-grade headroom activates smoothly > 22.2 deg.
                                    float steepCalib = Math.Clamp((slopeSin - 0.378f) / 0.032f, 0f, 1f);
                                    float contactDeficitY = (bottomClearance <= 0.015f &&
                                                             vel.Y <= slopeExpectedVy + 0.15f &&
                                                             forceY < mass * WalkerState.ArenaGravity)
                                        ? MathF.Max(0f, mass * WalkerState.ArenaGravity - forceY)
                                        : 0f;
                                    float targetTrim = (n >= 4 && !ws.Geom.IsArachnidUp && uphillCurSpd >= 2.5f) ? 0.985f : 0.94f;
                                    float uphillTargetFrac = uphillTargetSpd > 0.5f
                                        ? Math.Clamp((uphillTargetSpd * targetTrim - uphillCurSpd) / 2.5f, 0f, 1f)
                                        : 0f;
                                    float cmdAlignBlend = Math.Clamp((uphillCmdDot - 0.60f) / 0.30f, 0f, 1f) *
                                                          Math.Clamp((desHSpeed / MathF.Max(4f, spec.MaxSpeed) - 0.45f) / 0.30f, 0f, 1f);
                                    float slopeModBlend = Math.Clamp((slopeSin - 0.10f) / 0.12f, 0f, 1f);
                                    float speedAssistWindow = Math.Clamp((uphillCurSpd - 2.0f) / 2.0f, 0f, 1f) * uphillTargetFrac;
                                    float calibGain = (n >= 4 && !ws.Geom.IsArachnidUp && uphillCurSpd >= 2.5f)
                                        ? (slopeSin > 0.355f ? 0.78f : 0.66f)
                                        : 0.62f;
                                    float contactSlopeCalib = calibGain * speedAssistWindow * slopeModBlend * MathF.Max(steepCalib, cmdAlignBlend);
                                    float stallOrSteep = MathF.Max(steepCalib, stallAssist);
                                    float effGravityLoad = contactDeficitY * contactSlopeCalib + (mass * WalkerState.ArenaGravity - contactDeficitY * contactSlopeCalib) * stallOrSteep;
                                    float headroom = Math.Clamp((uphillTargetSpd - uphillCurSpd) / MathF.Max(1.0f, uphillTargetSpd * 0.35f), 0f, 1f);
                                    float compFactor = uphillCurSpd <= uphillTargetSpd
                                        ? (1.00f + 0.60f * steepCalib * headroom)
                                        : Math.Clamp(1.00f - (uphillCurSpd - uphillTargetSpd) * 0.5f, 0f, 1.00f);
                                    slopeForce = -downhillHoriz * (effGravityLoad * slopeSin * compFactor);
                                }
                            }
                        }
                    }
                    else
                    {
                        // Static friction equilibrium against downhill gravity component mg*sin(theta) when stopped on a slope
                        float vDown = Vector3.Dot(horizVel, downhillHoriz);
                        if (vDown > 0.005f || (bottomClearance <= 0.02f && forceY < mass * WalkerState.ArenaGravity && vDown > -0.02f))
                        {
                            float eqHold = mass * WalkerState.ArenaGravity * slopeSin;
                            float maxHold = eqHold * 1.45f;
                            float holdMag = MathF.Min(maxHold, eqHold + MathF.Max(0f, vDown) * mass * 45f);
                            slopeForce = -downhillHoriz * holdMag;
                        }
                    }
                    if (isQuadSteepOverspeed && curHSpeed > maxSpd * steepCapScaleRef + 0.35f)
                    {
                        float vDownQuad = Vector3.Dot(horizVel, downhillHoriz);
                        if (vDownQuad > 0.20f)
                        {
                            float extraBrake = mass * WalkerState.ArenaGravity * MathF.Max(0.20f, slopeSin) * (steepTerrainDropAhead ? 2.40f : 1.85f);
                            slopeForce -= downhillHoriz * extraBrake;
                            maxHorizAccel = MathF.Max(maxHorizAccel, (steepTerrainDropAhead ? 24.0f : 18.0f) * supportTractionScale);
                        }
                    }
                }
            }
            if (!trackedUphillStall)
            {
                ws.UphillStallTicks = 0;
                ws.PrevUphillSpeed = 0f;
            }

            // Velocity tracking force via stance feet (strong lateral centripetal alignment + static friction on slopes)
            Vector3 velErr = targetHoriz - horizVel;
            float velGain = isStoppingToIdle
                ? (curHSpeed < 2.5f ? 68.0f : 13.0f)
                : (isBrakingOrReversing ? 5.2f : 6.0f);
            float maxForceXZ = mass * maxHorizAccel;
            Vector3 desiredForceXZ;
            Vector3 centripetalLatForce = Vector3.Zero;
            if (inVerticalWallHoist)
            {
                desiredForceXZ = Vector3.Zero;
            }
            else if (ws.Grounded && !ws.IsScrambling && !isBrakingOrReversing && desHSpeed > 0.5f && curHSpeed > 1.5f)
            {
                Vector3 desDir = desHoriz / desHSpeed;
                float errLong = Vector3.Dot(velErr, desDir);
                Vector3 errLatVec = velErr - desDir * errLong;
                float latAccelCap = MathF.Max(maxHorizAccel, MatchRules.ComputeWalkerMaxCentripetalAccel(spec) * supportTractionScale);
                Vector3 fLong = desDir * Math.Clamp(errLong * mass * velGain, -maxForceXZ, maxForceXZ);
                Vector3 fLat = errLatVec * (mass * 16.0f);
                float maxLatForce = mass * latAccelCap;
                float fLatLen = fLat.Length();
                if (fLatLen > maxLatForce && fLatLen > 1e-4f)
                {
                    fLat *= maxLatForce / fLatLen;
                }
                centripetalLatForce = fLat;
                desiredForceXZ = fLong + fLat;
            }
            else
            {
                desiredForceXZ = velErr * (mass * velGain);
                float dLen = desiredForceXZ.Length();
                if (dLen > maxForceXZ && dLen > 1e-4f)
                {
                    desiredForceXZ *= maxForceXZ / dLen;
                }
            }

            Vector3 totalForceXZ = desiredForceXZ + slopeForce;
            // Enforce |F_uphill_XZ| <= maxForceXZ + real Box3D contact drag cancellation on <= 22 deg slopes (slopeSin <= 0.39f),
            // reserving uphillHeadroom strictly for steep > 22.9 deg slopes.
            float steepHeadroomCalib = Math.Clamp((slopeSin - 0.378f) / 0.032f, 0f, 1f);
            float uphillHeadroom = MathF.Max(steepHeadroomCalib, stallAssist) * slopeSin * mass * WalkerState.ArenaGravity * (1.00f + 0.60f * steepHeadroomCalib);
            float contactSlopeCancel = (ws.Grounded && !ws.IsScrambling && desHSpeed > 0.25f)
                ? slopeForce.Length() * (1f - steepHeadroomCalib)
                : 0f;
            float latBudgetBonus = (!ws.IsScrambling && !isBrakingOrReversing && desHSpeed > 0.5f && curHSpeed > 1.5f)
                ? MathF.Max(0f, MatchRules.ComputeWalkerMaxCentripetalAccel(spec) * supportTractionScale - maxHorizAccel) * mass * (ws.Geom.IsArachnidUp ? 0.5f : 1.15f)
                : 0f;
            float effMaxForceXZ = (!ws.IsScrambling && desHSpeed > 0.25f)
                ? (maxForceXZ + latBudgetBonus + contactSlopeCancel + uphillHeadroom)
                : (mass * 48.0f);
            float tLen = totalForceXZ.Length();
            if (tLen > effMaxForceXZ && tLen > 1e-4f)
            {
                totalForceXZ *= effMaxForceXZ / tLen;
            }

            // Desert/underground normal deflection: when penetrating heightfield-less terrain, deflect inward velocity along groundN
            if (!ws.IsScrambleClimbing && !centerHit.FromStaticBoxOrMesh && ((!terrain.IsHeightmapMode && !terrain.IsTinMode) || bottomClearance < -0.05f) && bottomClearance < 0.02f)
            {
                float vDotN = Vector3.Dot(vel, groundN);
                if (vDotN < 0f)
                {
                    float deflectMag = MathF.Min(-vDotN * mass * 42f, -vDotN * mass / MathF.Max(dt, 1e-3f));
                    forceY = MathF.Min(mass * WalkerState.ArenaGravity * 5.0f, forceY + groundN.Y * deflectMag);
                    totalForceXZ += new Vector3(groundN.X, 0f, groundN.Z) * deflectMag;
                }
            }

            // Steep-slope & wall refusal: probe along BOTH probeDir (commanded) AND velDir (actual velocity)
            // when NOT scrambling, plus capsule-sweep thin-wall normal deflection.
            if (!ws.IsScrambling)
            {
                float terrHereRef = terrain.SampleHeight(pos.X, pos.Z);
                Vector3 terrNHere = WalkerState.SampleTerrainNormal(terrain, pos.X, pos.Z);
                float underfootNyLimit = curHSpeed > 14.0f ? WalkerState.MaxCliffGuardNormalY : WalkerState.MaxWalkableNormalY;
                bool onTerrainNotBridge = !centerHit.FromStaticBoxOrMesh || MathF.Abs(groundY - terrHereRef) <= 0.90f;
                bool underfootUnwalkable = onTerrainNotBridge &&
                                           (groundN.Y < underfootNyLimit || terrNHere.Y < underfootNyLimit);

                for (int dirPass = 0; dirPass < (probeVelSeparately ? 2 : 1); dirPass++)
                {
                    Vector3 chkDir = dirPass == 0 ? probeDir : velDir;
                    var chkNearHit = dirPass == 0 ? nearAheadHit : velNearAheadHit;
                    float chkNearSlopeRise = chkNearHit.Hit
                        ? nearAheadDist * MathF.Sqrt(MathF.Max(0f, 1f - chkNearHit.Normal.Y * chkNearHit.Normal.Y)) / MathF.Max(0.30f, chkNearHit.Normal.Y)
                        : 0f;
                    float chkNearStepRise = chkNearHit.Hit ? (chkNearHit.SurfaceY - groundY) - chkNearSlopeRise : 0f;

                    float p05X = pos.X + chkDir.X * 0.55f;
                    float p05Z = pos.Z + chkDir.Z * 0.55f;
                    float p11X = pos.X + chkDir.X * 1.10f;
                    float p11Z = pos.Z + chkDir.Z * 1.10f;
                    float terrAhead11 = terrain.SampleHeight(p11X, p11Z);
                    Vector3 cliffN05 = WalkerState.SampleTerrainNormal(terrain, p05X, p05Z);
                    Vector3 cliffN11 = WalkerState.SampleTerrainNormal(terrain, p11X, p11Z);
                    bool aheadOnTerrain = !chkNearHit.Hit || !chkNearHit.FromStaticBoxOrMesh || MathF.Abs(chkNearHit.SurfaceY - terrAhead11) <= 0.90f;
                    bool sustainedSteepWall = dirPass == 0 &&
                                              aheadOnTerrain &&
                                              cliffN05.Y < WalkerState.MaxWalkableNormalY &&
                                              cliffN11.Y < WalkerState.MaxWalkableNormalY &&
                                              (terrAhead11 - terrHereRef) > 0.55f;
                    float chkNearTerrY = terrain.SampleHeight(pos.X + chkDir.X * nearAheadDist, pos.Z + chkDir.Z * nearAheadDist);
                    float chkStaticRiseOverGround = chkNearHit.Hit
                        ? chkNearHit.SurfaceY - MathF.Max(groundY, chkNearTerrY)
                        : 0f;
                    bool steepStaticObstacle = chkNearHit.Hit && chkNearHit.FromStaticBoxOrMesh &&
                                               chkNearHit.Normal.Y < WalkerState.MaxWalkableNormalY &&
                                               !curbAhead &&
                                               chkStaticRiseOverGround > WalkerState.MaxStepUpM + 0.15f;
                    bool allowLipStepOut = underfootUnwalkable &&
                                           !steepStaticObstacle &&
                                           cliffN05.Y >= 0.88f &&
                                           cliffN11.Y >= 0.90f &&
                                           (terrAhead11 - terrHereRef) <= 0.55f;
                    if ((dirPass == 0 && underfootUnwalkable && !allowLipStepOut) || sustainedSteepWall || steepStaticObstacle)
                    {
                        Vector3 cliffN = steepStaticObstacle
                            ? chkNearHit.Normal
                            : (underfootUnwalkable
                                ? (terrNHere.Y < groundN.Y ? terrNHere : groundN)
                                : (cliffN05.Y < cliffN11.Y ? cliffN05 : cliffN11));
                        cliffN = new Vector3(cliffN.X, 0f, cliffN.Z);
                        if (cliffN.LengthSquared() > 1e-4f)
                        {
                            cliffN = Vector3.Normalize(cliffN);
                            float intoCliff = Vector3.Dot(totalForceXZ, -cliffN);
                            float velIntoCliff = Vector3.Dot(horizVel, -cliffN);
                            Vector3 tang = new(-cliffN.Z, 0f, cliffN.X);
                            float hTangL = terrain.SampleHeight(pos.X + tang.X * 2.0f, pos.Z + tang.Z * 2.0f);
                            float hTangR = terrain.SampleHeight(pos.X - tang.X * 2.0f, pos.Z - tang.Z * 2.0f);
                            bool inConcavePit = onTerrainNotBridge &&
                                                curHSpeed < 8.5f &&
                                                (hTangL + hTangR - 2f * terrHereRef) > 0.05f;
                            float rawVelDamp = MathF.Max(0f, velIntoCliff) * (mass / MathF.Max(dt, 1e-3f));
                            float velDamp = (inConcavePit && !steepStaticObstacle)
                                ? rawVelDamp
                                : MathF.Min(mass * 58f, rawVelDamp);
                            float blockMag = MathF.Max(0f, intoCliff) + velDamp;
                            if (blockMag > 0f)
                            {
                                totalForceXZ += cliffN * blockMag;
                            }
                            if (inConcavePit && !steepStaticObstacle)
                            {
                                totalForceXZ -= horizVel * (mass * 18.0f);
                            }
                        }
                    }
                    else if (chkNearHit.Hit && chkNearHit.FromStaticBoxOrMesh && chkNearStepRise > WalkerState.MaxStepUpM + 0.15f)
                    {
                        float intoWall = Vector3.Dot(totalForceXZ, chkDir);
                        float velIntoWall = Vector3.Dot(horizVel, chkDir);
                        float blockForce = MathF.Max(0f, intoWall) + MathF.Max(0f, velIntoWall) * mass * 24f;
                        totalForceXZ -= chkDir * blockForce;
                    }
                }

                // Capsule-sweep thin-wall / CoverBox normal deflection along velocity above curb step-up height
                if (queryWorld is not null && curHSpeed > 0.35f)
                {
                    float sweepDist = radius + MathF.Max(0.45f, curHSpeed * MathF.Max(dt, 1e-3f) * 2.5f);
                    float sweepR = MathF.Max(0.25f, radius * 0.80f);
                    float sweepCenterY = MathF.Max(pos.Y, (pos.Y - rideH) + WalkerState.MaxStepUpM + sweepR + 0.18f);
                    var wallHit = queryWorld.CastCapsuleClosest(
                        (pos.X, sweepCenterY, pos.Z),
                        sweepR,
                        MathF.Max(0.05f, halfLength * 0.40f),
                        (velDir.X * sweepDist, 0f, velDir.Z * sweepDist),
                        ignoreLane: lane,
                        Box3DSoaQueryMask.Static);
                    if (wallHit.Hit &&
                        !IsDesertFloorSlab(terrain, wallHit.StableId) &&
                        !IsHeightfieldStableId(wallHit.StableId) &&
                        !Box3DPhysicsTileSync.IsTreeTileStableId(wallHit.StableId) &&
                        wallHit.Normal.Y < WalkerState.MaxWalkableNormalY)
                    {
                        Vector3 wallN = new(wallHit.Normal.X, 0f, wallHit.Normal.Z);
                        if (wallN.LengthSquared() > 1e-4f)
                        {
                            wallN = Vector3.Normalize(wallN);
                            float intoWallF = Vector3.Dot(totalForceXZ, -wallN);
                            float velIntoWall = Vector3.Dot(horizVel, -wallN);
                            if (velIntoWall > 0f || intoWallF > 0f)
                            {
                                float wallBrake = MathF.Min(mass * 65f, MathF.Max(0f, velIntoWall) * (mass / MathF.Max(dt, 1e-3f)));
                                totalForceXZ += wallN * (MathF.Max(0f, intoWallF) + wallBrake);
                            }
                        }
                    }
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
            float supportYawFactor = plantedCount >= ComputeMinSupport(ws, groundN.Y, reversing) ? 1.0f : 0.72f;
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
                    bool straightSlopeClimb = slopeSin > 0.378f && MathF.Abs(yawRate) < 0.15f && MathF.Abs(targetYawVel) < 0.15f && desHSpeed > 0.5f;
                    float stretchStart = sharpTurn ? 0.925f : (straightSlopeClimb ? 0.962f : 0.945f);
                    float stretchDamp = sharpTurn ? 0.85f : (straightSlopeClimb ? 0.45f : 0.65f);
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
                            float slopeHoldOut = slopeSin > 0.378f
                                ? MathF.Max(0f, Vector3.Dot(slopeForce, stretchDir))
                                : 0f;
                            float centripetalProtectOut = ws.Geom.IsArachnidUp ? 0f : MathF.Max(0f, Vector3.Dot(centripetalLatForce, stretchDir));
                            float excessOutPush = MathF.Max(0f, outPush - MathF.Max(slopeHoldOut, centripetalProtectOut));
                            if (excessOutPush > 0f && (curHSpeed > 5.0f || groundN.Y > 0.97f || slopeSin <= 0.378f))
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

            // Never exceed MaxSpeed on grounded locomotion (prevents slopeForce/yaw overshoot above chassis MaxSpeed)
            float specMaxSpd = MathF.Max(4f, spec.MaxSpeed);
            if (ws.Grounded && !ws.IsScrambling && !ws.InExternalBlastArc && !isBrakingOrReversing &&
                desHSpeed > 0.25f && curHSpeed > specMaxSpd * 0.90f && curHSpeed > 1e-4f)
            {
                Vector3 vDir = horizVel / curHSpeed;
                float fwdForce = Vector3.Dot(totalForceXZ, vDir);
                float maxFwdForce = MathF.Max(-mass * 4.0f, (specMaxSpd - curHSpeed) * mass / MathF.Max(dt, 1f / 60f));
                if (fwdForce > maxFwdForce)
                {
                    totalForceXZ -= vDir * (fwdForce - maxFwdForce);
                }
            }

            if (enteringGallopSuspension && !curbAhead && !slopeBelow985Ahead)
            {
                view.ForceX[lane] = 0f;
                view.ForceY[lane] = 0f;
                view.ForceZ[lane] = 0f;
                view.TorqueY[lane] = 0f;
                ws.InGallopSuspension = true;
                ws.Grounded = false;
                ws.IsAirborne = true;
            }
            else
            {
                view.ForceX[lane] = totalForceXZ.X;
                view.ForceY[lane] = forceY;
                view.ForceZ[lane] = totalForceXZ.Z;
                view.TorqueY[lane] = box3dTorqueY;
            }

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
            Box3DSoaWorld? world,
            bool resetPhaseToDuty = true)
        {
            ws.Planted[legIdx] = false;
            ws.IsSwinging[legIdx] = true;
            ws.SwingElapsed[legIdx] = 0f;
            ws.SwingTicks[legIdx] = 0;
            float maxSwingCeil = (!ws.Geom.IsArachnidUp && ws.Geom.LegCount == 2 && ws.CurrentDuty < 0.50f) ? 0.50f : 0.34f;
            ws.SwingDuration[legIdx] = Math.Clamp(swingDur, 0.055f, maxSwingCeil);
            ws.SwingStartSole[legIdx] = ws.FootSole[legIdx];
            ws.SwingStartNormal[legIdx] = ws.FootNormal[legIdx];
            if (resetPhaseToDuty && !UsesMasterSpiderPhase(ws, ws.GroundNormal.Y))
            {
                ws.Phase[legIdx] = duty;
            }
            ws.LastFootForceY[legIdx] = 0f;
            ws.LoadG[legIdx] = 0f;

            Vector3 targetSole = ComputeCapturePointSwingTarget(
                ws, legIdx, comPos, qYaw, horizVel, desiredHorizVel, yawRate, targetYawVel,
                rideH, crouchM, ws.SwingDuration[legIdx], terrain, world, out Vector3 targetNorm);
            ws.SwingTargetSole[legIdx] = targetSole;
            ws.SwingTargetNormal[legIdx] = targetNorm;
        }

        private static void DetachLegToSwingInPostStep(
            WalkerState ws,
            int legIdx,
            Vector3 comPos,
            Quaternion qYaw,
            Vector3 horizVel,
            float yawRate,
            float rideH,
            float swingDur,
            TerrainField terrain,
            Box3DSoaWorld? world)
        {
            BeginLegSwing(
                ws, legIdx, comPos, qYaw, horizVel, horizVel, yawRate, yawRate,
                rideH, MathF.Max(0f, -ws.PelvisOffset.Y), swingDur, GetActiveDuty(ws),
                terrain, world, resetPhaseToDuty: false);
        }

        private static void AdvanceSwingTrajectory(
            WalkerState ws,
            ChassisGrid grid,
            int i,
            Vector3 pos,
            Quaternion qYaw,
            Vector3 horizVel,
            float curHSpeed,
            float rideH,
            float safeDt,
            bool firstSwingTick,
            bool wasPlantedBeforeI,
            bool fastOpenSprintBiped,
            TerrainField terrain,
            Box3DSoaWorld? gaitWorld,
            Vector3 soleAtStartI)
        {
            var leg = ws.Geom.Legs[i];
            int n = ws.Geom.LegCount;
            float dur = MathF.Max(0.050f, ws.SwingDuration[i]);
            float uSwing = Math.Clamp(ws.SwingElapsed[i] / dur, 0f, 1f);

            // Smooth C1 swing trajectory with ComputeSwingEnvelope / ComputeSwingArcFactor
            float cubicU = uSwing * uSwing * (3f - 2f * uSwing);
            float sCurve = (n == 2 && curHSpeed > 24f && uSwing < 0.5f)
                ? (0.55f * uSwing + 0.45f * cubicU)
                : (0.35f * uSwing + 0.65f * cubicU);
            float sx = ws.SwingStartSole[i].X + (ws.SwingTargetSole[i].X - ws.SwingStartSole[i].X) * sCurve;
            float sz = ws.SwingStartSole[i].Z + (ws.SwingTargetSole[i].Z - ws.SwingStartSole[i].Z) * sCurve;
            float baseLineY = ws.SwingStartSole[i].Y + (ws.SwingTargetSole[i].Y - ws.SwingStartSole[i].Y) * sCurve;

            float env = ComputeSwingEnvelope(uSwing);
            float arc = ComputeSwingArcFactor(env);
            float arcH = MathF.Min(0.95f, ws.Geom.SwingArcHeight * ws.GeomScale * Math.Clamp(0.55f + 0.45f * (curHSpeed / MathF.Max(4f, grid.Spec.MaxSpeed)), 0.55f, 1.15f)) *
                         Math.Clamp(dur / 0.16f, 0.42f, 1.0f) *
                         (ws.Geom.IsArachnidUp ? 0.82f : 1.0f);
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
            float descendStartU = ws.Geom.IsArachnidUp ? 0.60f : 0.30f;
            if (!firstSwingTick && uSwing > descendStartU)
            {
                float approachFrac = (uSwing - descendStartU) / (1f - descendStartU);
                float targetEndY = under.SurfaceY + liftHeight;
                sy += (targetEndY - sy) * (approachFrac * approachFrac);
            }
            if (!firstSwingTick && !ws.Geom.IsArachnidUp && !under.FromStaticBoxOrMesh && sy > under.SurfaceY + arcH + 0.35f)
            {
                sy = MathF.Max(under.SurfaceY + arcH + 0.35f, soleAtStartI.Y - 0.65f);
            }
            float minClearY = under.SurfaceY + 0.03f * ws.GeomScale * env;
            if (!firstSwingTick && sy < minClearY)
            {
                sy = minClearY;
            }
            Vector3 nextSwingSole = new(sx, sy, sz);

            // Bound single-tick swing displacement FIRST so midline & sagittal corridor clamps are never undone
            Vector3 prevSwingSole = ws.FootSole[i];
            float maxSwingTickMove = (firstSwingTick && (wasPlantedBeforeI || !(n == 2 && curHSpeed > 24f)))
                ? 0.22f
                : MathF.Max(0.50f, (grid.Spec.MaxSpeed + MathF.Max(grid.Spec.HalfWidth, grid.Spec.HalfLength) * grid.Spec.BaseTurnRate * 0.5f) * MathF.Max(safeDt, 1f / 60f) * 3.0f);
            Vector3 swingDelta = nextSwingSole - prevSwingSole;
            float swingDeltaLen = swingDelta.Length();
            if (swingDeltaLen > maxSwingTickMove && swingDeltaLen > 1e-4f)
            {
                nextSwingSole = prevSwingSole + swingDelta * (maxSwingTickMove / swingDeltaLen);
            }
            if (ws.Grounded || ws.InGallopSuspension)
            {
                Vector3 endSwDelta = nextSwingSole - soleAtStartI;
                float endSwLen = endSwDelta.Length();
                float maxSwEndMove = (firstSwingTick && (wasPlantedBeforeI || !(n == 2 && curHSpeed > 24f))) ? 0.32f : 1.58f;
                if (endSwLen > maxSwEndMove && endSwLen > 1e-4f)
                {
                    nextSwingSole = soleAtStartI + endSwDelta * (maxSwEndMove / endSwLen);
                }
            }

            // Keep swinging sole inside its own lateral midline and quad sagittal corridor under rapid turns/reversals
            {
                Quaternion qYawInvSw = Quaternion.Conjugate(qYaw);
                Vector3 swRel = Vector3.Transform(new Vector3(nextSwingSole.X - pos.X, 0f, nextSwingSole.Z - pos.Z), qYawInvSw);
                bool swClamped = false;
                if (MathF.Abs(leg.RestFootXZ.X) > 0.10f)
                {
                    float sideSign = leg.RestFootXZ.X >= 0f ? 1f : -1f;
                    float minSwLat = (ws.IsScrambling ? 0.22f : (n == 2 && curHSpeed > 17.5f ? 0.10f : 0.06f)) * ws.GeomScale;
                    if (swRel.X * sideSign < minSwLat)
                    {
                        swRel.X = sideSign * minSwLat;
                        swClamped = true;
                    }
                }
                if (n == 4 && MathF.Abs(leg.RestFootXZ.Y) > 0.10f)
                {
                    int partnerIdx = i ^ 2;
                    bool isFront = leg.RestFootXZ.Y >= 0f;
                    float partnerZ = Vector3.Transform(new Vector3(ws.FootSole[partnerIdx].X - pos.X, 0f, ws.FootSole[partnerIdx].Z - pos.Z), qYawInvSw).Z;
                    float restY = leg.RestFootXZ.Y * ws.GeomScale;
                    if (isFront)
                    {
                        float minSwZ = MathF.Min(restY, partnerZ + 0.25f * ws.GeomScale);
                        if (swRel.Z < minSwZ)
                        {
                            swRel.Z = minSwZ;
                            swClamped = true;
                        }
                    }
                    else
                    {
                        float maxSwZ = MathF.Max(restY, partnerZ - 0.25f * ws.GeomScale);
                        if (swRel.Z > maxSwZ)
                        {
                            swRel.Z = maxSwZ;
                            swClamped = true;
                        }
                    }
                }
                if (swClamped)
                {
                    Vector3 swWorld = pos + Vector3.Transform(swRel, qYaw);
                    var swSurf = SampleGroundAt(terrain, gaitWorld, swWorld.X, swWorld.Z, pos.Y + 0.75f, 0.14f);
                    float swFloor = swSurf.SurfaceY + 0.03f * ws.GeomScale * env;
                    nextSwingSole = new Vector3(swWorld.X, MathF.Max(nextSwingSole.Y, swFloor), swWorld.Z);
                    if ((ws.Grounded || ws.InGallopSuspension) && firstSwingTick && !ws.IsScrambling &&
                        (wasPlantedBeforeI || !(n == 2 && curHSpeed > 24f)))
                    {
                        Vector3 endSwDeltaClamp = nextSwingSole - soleAtStartI;
                        float endSwLenClamp = endSwDeltaClamp.Length();
                        if (endSwLenClamp > 0.32f && endSwLenClamp > 1e-4f)
                        {
                            nextSwingSole = soleAtStartI + endSwDeltaClamp * (0.32f / endSwLenClamp);
                        }
                    }
                }
            }

            ws.FootSole[i] = nextSwingSole;
            Vector3 nLerp = Vector3.Lerp(ws.SwingStartNormal[i], ws.SwingTargetNormal[i], sCurve);
            ws.FootNormal[i] = nLerp.LengthSquared() > 1e-5f ? Vector3.Normalize(nLerp) : Vector3.UnitY;
            ws.LoadG[i] = 0f;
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
            ws.SkippedGaitIk = skipGaitIk;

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
            bool fastOpenSprintBiped = n == 2 && curHSpeed > 31.0f && ws.GroundNormal.Y >= 0.995f && !postCenter.FromStaticBoxOrMesh;
            if (!ws.IsScrambleClimbing && !ws.InGallopSuspension)
            {
                GetWalkerCapsuleParams(grid.Spec, out float postR, out float postHl);
                float postSlopeLift = postR * Math.Clamp(1f / MathF.Max(0.65f, postCenter.Normal.Y) - 1f, 0f, 0.35f);
                if ((pos.Y - (rideH + postSlopeLift)) > postCenter.SurfaceY + 0.65f)
                {
                    bool supportedNear = gaitWorld is not null &&
                                         MathF.Abs(vel.Y) <= 1.2f &&
                                         ProbeStaticFloorNear(
                                             world, terrain, lane, pos, postR, postHl,
                                             0.55f, WalkerState.MaxCliffGuardNormalY,
                                             out float nearFloorY, out _, includeHeightfield: true) &&
                                         nearFloorY <= pos.Y - rideH + 0.50f;
                    if (!supportedNear)
                    {
                        ws.Grounded = false;
                        ws.IsAirborne = true;
                    }
                }
            }

            // 1. Update each leg sole: lock planted feet (zero skate, crater-safe Y track), advance & complete swings
            Span<bool> wasPlantedBefore = stackalloc bool[4];
            Span<bool> landedThisTick = stackalloc bool[4];
            Span<bool> liftedInPostStep = stackalloc bool[4];
            Span<float> prevSwingElapsed = stackalloc float[4];
            Span<Vector3> soleAtStart = stackalloc Vector3[4];
            bool stanceUrgent = false;
            bool stanceCritical = false;
            bool stanceImminentSlip = false;
            Quaternion qApprox = n >= 4 ? Quaternion.Normalize(qYaw * Quaternion.CreateFromYawPitchRoll(0f, ws.LeanPitch, ws.LeanRoll)) : qYaw;
            Vector3 pelvisApprox = Vector3.Transform(ws.PelvisOffset, qApprox);
            bool isCanterOrGallopPost = IsQuadCanterOrGallopGait(ws, ws.GroundNormal.Y, ws.HasPendingPivot);
            bool postFlatOpenForUrg = ws.GroundNormal.Y >= 0.985f && !ws.IsScrambling &&
                                      (!ws.Geom.IsArachnidUp ||
                                       (MathF.Abs((pos.Y - rideH) - terrain.SampleHeight(pos.X, pos.Z)) <= 0.18f &&
                                        terrain.SampleNormal(pos.X, pos.Z).Ny >= 0.985f &&
                                        terrain.SampleNormal(
                                            pos.X + (curHSpeed > 0.25f ? (horizVel.X / curHSpeed) * MathF.Max(0.45f, curHSpeed * 0.25f) : 0f),
                                            pos.Z + (curHSpeed > 0.25f ? (horizVel.Z / curHSpeed) * MathF.Max(0.45f, curHSpeed * 0.25f) : 0f)).Ny >= 0.985f));
            bool fwdPostOpen = postFlatOpenForUrg && Vector3.Dot(horizVel, Vector3.Transform(Vector3.UnitZ, qYaw)) >= 0.5f;
            for (int i = 0; i < n; i++)
            {
                soleAtStart[i] = ws.FootSole[i];
                wasPlantedBefore[i] = ws.Planted[i] && !ws.IsSwinging[i];
                if (wasPlantedBefore[i] && ws.Grounded)
                {
                    var legI = ws.Geom.Legs[i];
                    Quaternion qNextApprox = Quaternion.Normalize(qYaw * Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawRate * safeDt));
                    Quaternion qNextApproxTotal = (n >= 4 && ws.GroundNormal.Y >= 0.985f) ? Quaternion.Normalize(qNextApprox * Quaternion.CreateFromYawPitchRoll(0f, ws.LeanPitch, ws.LeanRoll)) : qNextApprox;
                    Vector3 hipI = pos + pelvisApprox + Vector3.Transform(legI.HipInCom * ws.GeomScale, qApprox);
                    Vector3 hipNextI = pos + horizVel * safeDt + Vector3.Transform(ws.PelvisOffset, qNextApproxTotal) + Vector3.Transform(legI.HipInCom * ws.GeomScale, qNextApproxTotal);
                    Vector3 ankI = ws.FootSole[i] + ws.FootNormal[i] * (legI.AnkleH * ws.GeomScale);
                    float maxRI = legI.MaxLegReach * ws.GeomScale;
                    float dNow = (ankI - hipI).Length();
                    float dNext = (ankI - hipNextI).Length();
                    bool isStretching = (curHSpeed < 0.4f && MathF.Abs(yawRate) < 0.2f) || dNext >= dNow - 0.005f;
                    bool arachnidTurnOrRevPost = ws.Geom.IsArachnidUp &&
                                                 (MathF.Abs(yawRate) > 0.12f || Vector3.Dot(horizVel, Vector3.Transform(Vector3.UnitZ, qYaw)) < -0.5f);
                    float arachMinUrg = (n >= 4 && fwdPostOpen && MathF.Abs(yawRate) > 0.12f && MathF.Abs(yawRate) <= 1.85f)
                        ? (isCanterOrGallopPost ? 0.36f : 0.46f)
                        : (arachnidTurnOrRevPost ? 0.72f : 0.42f);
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
                    if (n == 2 && MathF.Abs(legI.RestFootXZ.X) > 0.10f)
                    {
                        float sideSignPost = legI.RestFootXZ.X >= 0f ? 1f : -1f;
                        Vector3 relPost = Vector3.Transform(new Vector3(ws.FootSole[i].X - pos.X, 0f, ws.FootSole[i].Z - pos.Z), Quaternion.Conjugate(qYaw));
                        if (relPost.X * sideSignPost < 0.16f * ws.GeomScale)
                        {
                            stanceCritical = true;
                        }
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
                    if (ws.InGallopSuspension && ws.IsSwinging[i])
                    {
                        bool firstSwingTick = ws.SwingElapsed[i] <= 1e-6f;
                        ws.SwingElapsed[i] += safeDt;
                        AdvanceSwingTrajectory(
                            ws, grid, i, pos, qYaw, horizVel, curHSpeed, rideH, safeDt,
                            firstSwingTick, wasPlantedBefore[i], fastOpenSprintBiped, terrain, gaitWorld, soleAtStart[i]);
                        ws.Planted[i] = false;
                        ws.IsSwinging[i] = true;
                        ws.LoadG[i] = 0f;
                        continue;
                    }
                    // Airborne running-stride & landing-anticipation posture:
                    // - Ascending / takeoff: preserve running stride momentum (lead foot driven forward & up,
                    //   trailing leg extended rearward).
                    // - Descending / approaching touchdown: lead foot reaches forward & slightly down along horizVel
                    //   with bent-knee shock-absorption margin ready to catch the ground; trailing leg stays extended rearward.
                    // - Stationary vertical fall: smooth relaxation toward neutral hang pose.
                    Vector3 restLocal = new(leg.RestFootXZ.X * ws.GeomScale, 0f, leg.RestFootXZ.Y * ws.GeomScale);
                    Vector3 restBase = pos + Vector3.Transform(restLocal, qYaw);
                    float hangY = pos.Y - rideH;
                    Vector3 airOffset = Vector3.Zero;
                    float airLiftY = 0f;
                    if (ws.Geom.IsArachnidUp)
                    {
                        if (curHSpeed >= 1.5f)
                        {
                            Vector3 horizDir = horizVel / curHSpeed;
                            float runAirBlend = Math.Clamp((curHSpeed - 1.5f) / 6.0f, 0f, 1f);
                            float clearanceAboveGround = MathF.Max(0f, hangY - postGroundRefY);
                            float descT = Math.Clamp((-vel.Y + 0.4f) / 4.2f, 0f, 1f);
                            if (clearanceAboveGround <= 0.65f * rideH)
                            {
                                descT = MathF.Max(descT, 1f - clearanceAboveGround / MathF.Max(0.25f, 0.65f * rideH));
                            }
                            float fwdAmt = (i < 2 ? +0.62f : -0.45f) * ws.GeomScale * runAirBlend;
                            airOffset = horizDir * fwdAmt;
                            airLiftY = ((i < 2 ? -0.02f : +0.05f) * rideH * descT) * runAirBlend;
                        }
                    }
                    else if (curHSpeed >= 1.5f)
                    {
                        Vector3 horizDir = horizVel / curHSpeed;
                        float runAirBlend = Math.Clamp((curHSpeed - 1.5f) / 6.0f, 0f, 1f);
                        float clearanceAboveGround = MathF.Max(0f, hangY - postGroundRefY);
                        float descT = Math.Clamp((-vel.Y + 0.4f) / 4.2f, 0f, 1f);
                        if (clearanceAboveGround <= 0.65f * rideH)
                        {
                            descT = MathF.Max(descT, 1f - clearanceAboveGround / MathF.Max(0.25f, 0.65f * rideH));
                        }
                        float ascT = 1f - descT;

                        bool isLeadLeg = ResolveAirborneLeadLeg(ws, n, i, pos, horizDir);
                        float maxAirHoriz = MathF.Min(leg.MaxLegReach * ws.GeomScale * 0.62f, ws.Geom.MaxStepRadius * ws.GeomScale * 0.72f);

                        float leadFwdAsc = isLeadLeg ? +0.52f * maxAirHoriz : -0.56f * maxAirHoriz;
                        float leadFwdDesc = isLeadLeg
                            ? (n == 2 ? +0.72f : +0.58f) * maxAirHoriz
                            : -0.50f * maxAirHoriz;
                        float fwdAmt = (leadFwdAsc * ascT + leadFwdDesc * descT) * runAirBlend;

                        float liftAsc = isLeadLeg ? +0.20f * rideH : -0.02f * rideH;
                        // Reach slightly downward on lead foot to catch ground while keeping trailing leg lifted/extended rearward
                        float liftDesc = isLeadLeg ? -0.08f * rideH : +0.12f * rideH;
                        airLiftY = (liftAsc * ascT + liftDesc * descT) * runAirBlend;

                        airOffset = horizDir * fwdAmt;
                    }
                    Vector3 restWorld = restBase + airOffset;
                    var under = SampleGroundAt(terrain, gaitWorld, restWorld.X, restWorld.Z, pos.Y + 0.5f, 0.14f);
                    if (under.FromStaticBoxOrMesh && (under.SurfaceY - hangY) > WalkerState.MaxStepUpM + 0.15f)
                    {
                        under = SampleGroundAt(terrain, null, restWorld.X, restWorld.Z, pos.Y + 0.5f, 0.14f);
                    }
                    float desiredSoleY = MathF.Max(under.SurfaceY + 0.03f * ws.GeomScale, hangY + airLiftY);
                    Vector3 hangSole = new(restWorld.X, desiredSoleY, restWorld.Z);
                    // Clamp airborne target within 0.91 * MaxLegReach (leaves bent-knee shock-absorption margin)
                    if (curHSpeed >= 1.5f)
                    {
                        Vector3 hipAir = pos + Vector3.Transform(ws.PelvisOffset, qYaw) + Vector3.Transform(leg.HipInCom * ws.GeomScale, qApprox);
                        Vector3 ankAir = hangSole + Vector3.UnitY * (leg.AnkleH * ws.GeomScale);
                        Vector3 dAir = ankAir - hipAir;
                        float dAirLen = dAir.Length();
                        float maxAirR = leg.MaxLegReach * ws.GeomScale * 0.91f;
                        if (dAirLen > maxAirR && dAirLen > 1e-4f)
                        {
                            Vector3 clampedAnk = hipAir + dAir * (maxAirR / dAirLen);
                            hangSole = new Vector3(
                                clampedAnk.X,
                                MathF.Max(under.SurfaceY + 0.03f * ws.GeomScale, clampedAnk.Y - leg.AnkleH * ws.GeomScale),
                                clampedAnk.Z);
                        }
                    }
                    Vector3 delta = hangSole - ws.FootSole[i];
                    float maxAirStep = MathF.Min(1.05f, MathF.Max(0.45f, (MathF.Abs(vel.Y) + curHSpeed) * MathF.Max(safeDt, 1f / 60f) + 0.35f));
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
                    float minEarlySwingSec = (ws.Geom.IsArachnidUp && (stanceCritical || stanceImminentSlip))
                        ? 0.025f
                        : ((curHSpeed > 20f || (n == 2 && MathF.Abs(yawRate) > 1.8f)) ? 0.042f : 0.06f);
                    bool isRunningBipedPost = n == 2 && ws.CurrentDuty < 0.48f;
                    bool blockGallopEarlyPlant = (isCanterOrGallopPost || isRunningBipedPost) &&
                                                 terrain.SampleNormal(pos.X, pos.Z).Ny >= 0.985f &&
                                                 MathF.Abs(yawRate) <= 1.25f &&
                                                 !(CountOtherPlantedSupport(ws, i) == 0 && stanceImminentSlip && uSwing >= 0.85f);
                    bool quadBastionSteepEarly = !ws.Geom.IsArachnidUp && n >= 4 && !postCenter.FromStaticBoxOrMesh && ws.GroundNormal.Y < 0.89f && stanceImminentSlip && uSwing >= 0.45f;
                    bool arachnidTurnEarlyPlant = ws.Geom.IsArachnidUp && !postCenter.FromStaticBoxOrMesh &&
                                                  (MathF.Abs(yawRate) > 0.12f || ws.GroundNormal.Y < 0.94f) &&
                                                  (stanceCritical || stanceImminentSlip);
                    float effEarlyMinU = (arachnidTurnEarlyPlant && stanceImminentSlip) ? 0.10f : earlyMinU;
                    bool earlyPlantHere = (n == 2 || quadBastionSteepEarly || arachnidTurnEarlyPlant) && !firstSwingTick && !blockGallopEarlyPlant && ws.SwingElapsed[i] >= minEarlySwingSec &&
                                          (stanceUrgent || stanceCritical || stanceImminentSlip) && uSwing >= effEarlyMinU && uSwing < 1f;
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
                            if ((stanceImminentSlip || (ws.Geom.IsArachnidUp && stanceCritical)) && uSwing >= 0.25f)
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
                    float swingBudgetMaxSec = (!ws.Geom.IsArachnidUp && n == 2 && ws.CurrentDuty < 0.50f)
                        ? MathF.Max(0.325f, dur + 0.015f)
                        : 0.325f;
                    bool swingBudgetExhausted = ws.SwingElapsed[i] >= swingBudgetMaxSec;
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
                        if (!ws.IsScrambling && n == 2 && MathF.Abs(leg.RestFootXZ.X) > 0.10f)
                        {
                            float sideSignTd = leg.RestFootXZ.X >= 0f ? 1f : -1f;
                            Vector3 relLandTd = Vector3.Transform(new Vector3(landX - pos.X, 0f, landZ - pos.Z), Quaternion.Conjugate(qApprox));
                            float minTdLat = 0.10f * ws.GeomScale;
                            if (relLandTd.X * sideSignTd < minTdLat)
                            {
                                relLandTd.X = sideSignTd * minTdLat;
                                Vector3 clampedLandTd = pos + Vector3.Transform(relLandTd, qApprox);
                                landX = clampedLandTd.X;
                                landZ = clampedLandTd.Z;
                            }
                        }
                        Vector3 hipApprox = pos + pelvisApprox + Vector3.Transform(leg.HipInCom * ws.GeomScale, qApprox);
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
                        float maxTdMult = fastOpenSprintBiped ? 3.0f : 2.60f;
                        float maxTdMove = MathF.Max(0.50f, (grid.Spec.MaxSpeed + MathF.Max(grid.Spec.HalfWidth, grid.Spec.HalfLength) * grid.Spec.BaseTurnRate * 0.5f) * MathF.Max(safeDt, 1f / 60f) * maxTdMult);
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
                        // If a touchdown candidate is > 1.35m vertically or > maxTdSnapDisp in 3D from start of tick within swing budget,
                        // keep descending smoothly along swing trajectory instead of teleporting in 1 tick.
                        int minSupTd = ComputeMinSupport(ws, ws.GroundNormal.Y, ws.HasPendingPivot);
                        float maxTdSnapDisp = MathF.Max(1.48f, maxTdMove * 1.25f);
                        if (!tdHit.FromStaticBoxOrMesh &&
                            (MathF.Abs(ws.FootSole[i].Y - tdY) > 1.35f ||
                             Vector3.Distance(soleAtStart[i], new Vector3(landX, tdY, landZ)) > maxTdSnapDisp) &&
                            ws.SwingElapsed[i] < 0.28f &&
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
                        float maxR = leg.MaxLegReach * ws.GeomScale * (n == 2 ? 0.970f : 0.965f);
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
                        }
                        else if (!IsSoleOnSurface(tdSole, terrain, gaitWorld, 0.14f))
                        {
                            var snapTd = SampleGroundAt(terrain, gaitWorld, tdSole.X, tdSole.Z, pos.Y + 0.75f, 0.06f);
                            if (snapTd.FromStaticBoxOrMesh && (snapTd.SurfaceY - postGroundRefY) > WalkerState.MaxStepUpM + 0.05f)
                            {
                                snapTd = SampleGroundAt(terrain, null, tdSole.X, tdSole.Z, pos.Y + 0.75f, 0.06f);
                            }
                            Vector3 snapCand = new(tdSole.X, snapTd.SurfaceY, tdSole.Z);
                            if ((snapCand + snapTd.Normal * (leg.AnkleH * ws.GeomScale) - hipApprox).Length() <= maxR &&
                                Vector3.Distance(snapCand, soleAtStart[i]) <= 1.52f &&
                                IsSoleOnSurface(snapCand, terrain, gaitWorld, 0.14f))
                            {
                                tdSole = snapCand;
                                tdNormal = snapTd.Normal;
                            }
                        }
                        if (!IsSoleOnSurface(tdSole, terrain, gaitWorld, 0.14f) ||
                            (tdSole + tdNormal * (leg.AnkleH * ws.GeomScale) - hipApprox).Length() > maxR * 1.01f ||
                            (!tdHit.FromStaticBoxOrMesh && Vector3.Distance(tdSole, soleAtStart[i]) > maxTdSnapDisp))
                        {
                            int otherPlTd = CountOtherPlantedSupport(ws, i);
                            float maxDeferSec = (n >= 4 && !postCenter.FromStaticBoxOrMesh && ws.GroundNormal.Y < (ws.Geom.IsArachnidUp ? 0.90f : 0.94f)) ? 0.085f : 0.24f;
                            if (uSwing < 1f && ws.SwingElapsed[i] < maxDeferSec && otherPlTd >= minSupTd)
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
                            // Pull inward along walkable surface (terrain or static curbs/plinths) so touchdown never plants mid-air
                            float maxTdCrouch = MathF.Min(1.18f, 0.32f * rideH);
                            float extraTdCrouch = (!ws.IsScrambleClimbing && ws.GroundNormal.Y < 0.97f)
                                ? MathF.Max(0f, MathF.Min(0.25f, maxTdCrouch - MathF.Max(0f, -ws.PelvisOffset.Y)))
                                : 0f;
                            Vector3 hipTdReach = hipApprox - new Vector3(0f, extraTdCrouch, 0f);
                            bool snappedCenter = false;
                            for (int step = 1; step <= 8 && !snappedCenter; step++)
                            {
                                float frac = step * 0.125f;
                                float cx = tdSole.X + (hipApprox.X - tdSole.X) * frac;
                                float cz = tdSole.Z + (hipApprox.Z - tdSole.Z) * frac;
                                var cHit = SampleGroundAt(terrain, gaitWorld, cx, cz, pos.Y + 0.75f, 0.06f);
                                if (cHit.FromStaticBoxOrMesh && (cHit.SurfaceY - postGroundRefY) > WalkerState.MaxStepUpM + 0.05f)
                                    cHit = SampleGroundAt(terrain, null, cx, cz, pos.Y + 0.75f, 0.06f);
                                Vector3 cand = new(cx, cHit.SurfaceY, cz);
                                if ((cand + cHit.Normal * (leg.AnkleH * ws.GeomScale) - hipTdReach).Length() <= maxR &&
                                    Vector3.Distance(cand, soleAtStart[i]) <= maxTdSnapDisp &&
                                    IsSoleOnSurface(cand, terrain, gaitWorld, 0.14f))
                                {
                                    tdSole = cand;
                                    tdNormal = cHit.Normal;
                                    snappedCenter = true;
                                }
                            }
                            for (int step = 1; step <= 8 && !snappedCenter; step++)
                            {
                                float frac = step * 0.125f;
                                float cx = tdSole.X + (pos.X - tdSole.X) * frac;
                                float cz = tdSole.Z + (pos.Z - tdSole.Z) * frac;
                                var cHit = SampleGroundAt(terrain, gaitWorld, cx, cz, pos.Y + 0.75f, 0.06f);
                                if (cHit.FromStaticBoxOrMesh && (cHit.SurfaceY - postGroundRefY) > WalkerState.MaxStepUpM + 0.05f)
                                    cHit = SampleGroundAt(terrain, null, cx, cz, pos.Y + 0.75f, 0.06f);
                                Vector3 cand = new(cx, cHit.SurfaceY, cz);
                                if ((cand + cHit.Normal * (leg.AnkleH * ws.GeomScale) - hipTdReach).Length() <= maxR &&
                                    Vector3.Distance(cand, soleAtStart[i]) <= maxTdSnapDisp &&
                                    IsSoleOnSurface(cand, terrain, gaitWorld, 0.14f))
                                {
                                    tdSole = cand;
                                    tdNormal = cHit.Normal;
                                    snappedCenter = true;
                                }
                            }
                            for (int step = 1; step <= 8 && !snappedCenter; step++)
                            {
                                float frac = step * 0.125f;
                                float cx = hipApprox.X + (pos.X - hipApprox.X) * frac;
                                float cz = hipApprox.Z + (pos.Z - hipApprox.Z) * frac;
                                var cHit = SampleGroundAt(terrain, gaitWorld, cx, cz, pos.Y + 0.75f, 0.06f);
                                if (cHit.FromStaticBoxOrMesh && (cHit.SurfaceY - postGroundRefY) > WalkerState.MaxStepUpM + 0.05f)
                                    cHit = SampleGroundAt(terrain, null, cx, cz, pos.Y + 0.75f, 0.06f);
                                Vector3 cand = new(cx, cHit.SurfaceY, cz);
                                if ((cand + cHit.Normal * (leg.AnkleH * ws.GeomScale) - hipTdReach).Length() <= maxR &&
                                    Vector3.Distance(cand, soleAtStart[i]) <= maxTdSnapDisp &&
                                    IsSoleOnSurface(cand, terrain, gaitWorld, 0.14f))
                                {
                                    tdSole = cand;
                                    tdNormal = cHit.Normal;
                                    snappedCenter = true;
                                }
                            }
                            for (int step = 1; step <= 12 && !snappedCenter; step++)
                            {
                                float frac = step / 12f;
                                float cx = soleAtStart[i].X + (hipApprox.X - soleAtStart[i].X) * frac;
                                float cz = soleAtStart[i].Z + (hipApprox.Z - soleAtStart[i].Z) * frac;
                                var cHit = SampleGroundAt(terrain, gaitWorld, cx, cz, pos.Y + 0.75f, 0.06f);
                                if (cHit.FromStaticBoxOrMesh && (cHit.SurfaceY - postGroundRefY) > WalkerState.MaxStepUpM + 0.05f)
                                    cHit = SampleGroundAt(terrain, null, cx, cz, pos.Y + 0.75f, 0.06f);
                                Vector3 cand = new(cx, cHit.SurfaceY, cz);
                                if ((cand + cHit.Normal * (leg.AnkleH * ws.GeomScale) - hipTdReach).Length() <= maxR &&
                                    Vector3.Distance(cand, soleAtStart[i]) <= maxTdSnapDisp &&
                                    IsSoleOnSurface(cand, terrain, gaitWorld, 0.14f))
                                {
                                    tdSole = cand;
                                    tdNormal = cHit.Normal;
                                    snappedCenter = true;
                                }
                            }
                            if (!snappedCenter)
                            {
                                // Try anchor under hipApprox / pos first so dune slopes plant cleanly without looping swing
                                var hipAnchorHit = SampleGroundAt(terrain, gaitWorld, hipApprox.X, hipApprox.Z, pos.Y + 0.75f, 0.06f);
                                Vector3 targetAnchor = new(hipApprox.X, hipAnchorHit.SurfaceY, hipApprox.Z);
                                Vector3 anchorN = hipAnchorHit.Normal;
                                if ((targetAnchor + anchorN * (leg.AnkleH * ws.GeomScale) - hipTdReach).Length() > maxR ||
                                    !IsSoleOnSurface(targetAnchor, terrain, gaitWorld, 0.14f))
                                {
                                    var posAnchorHit = SampleGroundAt(terrain, gaitWorld, pos.X, pos.Z, pos.Y + 0.75f, 0.06f);
                                    targetAnchor = new Vector3(pos.X, posAnchorHit.SurfaceY, pos.Z);
                                    anchorN = posAnchorHit.Normal;
                                }
                                bool anchorValid = (targetAnchor + anchorN * (leg.AnkleH * ws.GeomScale) - hipTdReach).Length() <= maxR &&
                                                   IsSoleOnSurface(targetAnchor, terrain, gaitWorld, 0.14f);
                                if (anchorValid && Vector3.Distance(targetAnchor, soleAtStart[i]) <= 1.55f)
                                {
                                    tdSole = targetAnchor;
                                    tdNormal = anchorN;
                                    snappedCenter = true;
                                }
                                else if (anchorValid)
                                {
                                    for (int step = 8; step >= 1 && !snappedCenter; step--)
                                    {
                                        float frac = step / 8f;
                                        float cx = soleAtStart[i].X + (targetAnchor.X - soleAtStart[i].X) * frac;
                                        float cz = soleAtStart[i].Z + (targetAnchor.Z - soleAtStart[i].Z) * frac;
                                        var cHit = SampleGroundAt(terrain, gaitWorld, cx, cz, pos.Y + 0.75f, 0.06f);
                                        Vector3 cand = new(cx, cHit.SurfaceY, cz);
                                        if (Vector3.Distance(cand, soleAtStart[i]) <= 1.55f &&
                                            (cand + cHit.Normal * (leg.AnkleH * ws.GeomScale) - hipTdReach).Length() <= maxR &&
                                            IsSoleOnSurface(cand, terrain, gaitWorld, 0.14f))
                                        {
                                            tdSole = cand;
                                            tdNormal = cHit.Normal;
                                            snappedCenter = true;
                                        }
                                    }
                                }
                                if (!snappedCenter)
                                {
                                    float maxRRelax = leg.MaxLegReach * ws.GeomScale * 0.992f;
                                    bool foundInward = false;
                                    Vector3 bestInward = default;
                                    Vector3 bestInwardN = Vector3.UnitY;
                                    float bestInwardDist = float.MaxValue;
                                    if ((tdSole + tdNormal * (leg.AnkleH * ws.GeomScale) - hipTdReach).Length() <= maxRRelax &&
                                        Vector3.Distance(tdSole, soleAtStart[i]) <= maxTdSnapDisp &&
                                        IsSoleOnSurface(tdSole, terrain, gaitWorld, 0.14f))
                                    {
                                        snappedCenter = true;
                                    }
                                    else
                                    {
                                        for (int step = 1; step <= 8 && !snappedCenter; step++)
                                        {
                                            float frac = step * 0.125f;
                                            float cx = hipApprox.X + (pos.X - hipApprox.X) * frac;
                                            float cz = hipApprox.Z + (pos.Z - hipApprox.Z) * frac;
                                            var cHit = SampleGroundAt(terrain, gaitWorld, cx, cz, pos.Y + 0.75f, 0.06f);
                                            if (cHit.FromStaticBoxOrMesh && (cHit.SurfaceY - postGroundRefY) > WalkerState.MaxStepUpM + 0.05f)
                                                cHit = SampleGroundAt(terrain, null, cx, cz, pos.Y + 0.75f, 0.06f);
                                            Vector3 cand = new(cx, cHit.SurfaceY, cz);
                                            if ((cand + cHit.Normal * (leg.AnkleH * ws.GeomScale) - hipTdReach).Length() <= maxRRelax &&
                                                IsSoleOnSurface(cand, terrain, gaitWorld, 0.14f))
                                            {
                                                float dCand = Vector3.Distance(cand, soleAtStart[i]);
                                                if (dCand <= maxTdSnapDisp)
                                                {
                                                    tdSole = cand;
                                                    tdNormal = cHit.Normal;
                                                    snappedCenter = true;
                                                }
                                                else if (dCand < bestInwardDist)
                                                {
                                                    foundInward = true;
                                                    bestInward = cand;
                                                    bestInwardN = cHit.Normal;
                                                    bestInwardDist = dCand;
                                                }
                                            }
                                        }
                                        for (int step = 1; step <= 8 && !snappedCenter; step++)
                                        {
                                            float frac = step * 0.125f;
                                            float cx = soleAtStart[i].X + (pos.X - soleAtStart[i].X) * frac;
                                            float cz = soleAtStart[i].Z + (pos.Z - soleAtStart[i].Z) * frac;
                                            var cHit = SampleGroundAt(terrain, gaitWorld, cx, cz, pos.Y + 0.75f, 0.06f);
                                            if (cHit.FromStaticBoxOrMesh && (cHit.SurfaceY - postGroundRefY) > WalkerState.MaxStepUpM + 0.05f)
                                                cHit = SampleGroundAt(terrain, null, cx, cz, pos.Y + 0.75f, 0.06f);
                                            Vector3 cand = new(cx, cHit.SurfaceY, cz);
                                            if ((cand + cHit.Normal * (leg.AnkleH * ws.GeomScale) - hipTdReach).Length() <= maxRRelax &&
                                                IsSoleOnSurface(cand, terrain, gaitWorld, 0.14f))
                                            {
                                                float dCand = Vector3.Distance(cand, soleAtStart[i]);
                                                if (dCand <= maxTdSnapDisp)
                                                {
                                                    tdSole = cand;
                                                    tdNormal = cHit.Normal;
                                                    snappedCenter = true;
                                                }
                                                else if (dCand < bestInwardDist)
                                                {
                                                    foundInward = true;
                                                    bestInward = cand;
                                                    bestInwardN = cHit.Normal;
                                                    bestInwardDist = dCand;
                                                }
                                            }
                                        }
                                        float baseAng = MathF.Atan2(tdSole.Z - hipApprox.Z, tdSole.X - hipApprox.X);
                                        for (int rIdx = 0; rIdx < 3 && !snappedCenter; rIdx++)
                                        {
                                            float rad = maxRRelax * (rIdx == 0 ? 0.35f : (rIdx == 1 ? 0.65f : 0.88f));
                                            for (int dIdx = 0; dIdx < 8 && !snappedCenter; dIdx++)
                                            {
                                                float ang = baseAng + dIdx * (MathF.Tau / 8f);
                                                float cx = hipApprox.X + MathF.Cos(ang) * rad;
                                                float cz = hipApprox.Z + MathF.Sin(ang) * rad;
                                                var cHit = SampleGroundAt(terrain, gaitWorld, cx, cz, pos.Y + 0.75f, 0.06f);
                                                if (cHit.FromStaticBoxOrMesh && (cHit.SurfaceY - postGroundRefY) > WalkerState.MaxStepUpM + 0.05f)
                                                    cHit = SampleGroundAt(terrain, null, cx, cz, pos.Y + 0.75f, 0.06f);
                                                Vector3 cand = new(cx, cHit.SurfaceY, cz);
                                                if ((cand + cHit.Normal * (leg.AnkleH * ws.GeomScale) - hipTdReach).Length() <= maxRRelax &&
                                                    IsSoleOnSurface(cand, terrain, gaitWorld, 0.14f))
                                                {
                                                    float dCand = Vector3.Distance(cand, soleAtStart[i]);
                                                    if (dCand <= maxTdSnapDisp)
                                                    {
                                                        tdSole = cand;
                                                        tdNormal = cHit.Normal;
                                                        snappedCenter = true;
                                                    }
                                                    else if (dCand < bestInwardDist)
                                                    {
                                                        foundInward = true;
                                                        bestInward = cand;
                                                        bestInwardN = cHit.Normal;
                                                        bestInwardDist = dCand;
                                                    }
                                                }
                                            }
                                        }
                                    }
                                    if (!snappedCenter && foundInward && bestInwardDist <= 1.85f &&
                                        MathF.Abs(soleAtStart[i].Y - terrain.SampleHeight(soleAtStart[i].X, soleAtStart[i].Z)) > 0.35f)
                                    {
                                        tdSole = bestInward;
                                        tdNormal = bestInwardN;
                                        snappedCenter = true;
                                    }
                                    if (!snappedCenter && otherPlTd >= minSupTd && ws.SwingElapsed[i] < 0.28f)
                                    {
                                        // Candidate landing spot is temporarily unreachable within one-tick step while still under budget:
                                        // keep swinging toward closest reachable ground without extending SwingDuration past 0.36s.
                                        Vector3 inwardHitPt = foundInward
                                            ? bestInward
                                            : (anchorValid ? targetAnchor : new Vector3(hipApprox.X, terrain.SampleHeight(hipApprox.X, hipApprox.Z), hipApprox.Z));
                                        ws.Planted[i] = false;
                                        ws.IsSwinging[i] = true;
                                        ws.SwingStartSole[i] = ws.FootSole[i];
                                        ws.SwingTargetSole[i] = inwardHitPt;
                                        Vector3 stepToward = inwardHitPt - soleAtStart[i];
                                        float stepLen = stepToward.Length();
                                        ws.FootSole[i] = stepLen > 1.25f ? soleAtStart[i] + stepToward * (1.25f / stepLen) : inwardHitPt;
                                        ws.LoadG[i] = 0f;
                                        continue;
                                    }
                                    if (!snappedCenter)
                                    {
                                        if (foundInward && bestInwardDist <= 1.95f)
                                        {
                                            tdSole = bestInward;
                                            tdNormal = bestInwardN;
                                        }
                                        else if (anchorValid)
                                        {
                                            tdSole = targetAnchor;
                                            tdNormal = anchorN;
                                        }
                                        else if (otherPlTd >= minSupTd && ws.SwingElapsed[i] < 0.28f)
                                        {
                                            Vector3 inwardHitPt = foundInward
                                                ? bestInward
                                                : new Vector3(pos.X, terrain.SampleHeight(pos.X, pos.Z), pos.Z);
                                            ws.Planted[i] = false;
                                            ws.IsSwinging[i] = true;
                                            ws.SwingStartSole[i] = ws.FootSole[i];
                                            ws.SwingTargetSole[i] = inwardHitPt;
                                            Vector3 stepToward = inwardHitPt - soleAtStart[i];
                                            float stepLen = stepToward.Length();
                                            ws.FootSole[i] = stepLen > 1.25f ? soleAtStart[i] + stepToward * (1.25f / stepLen) : inwardHitPt;
                                            ws.LoadG[i] = 0f;
                                            continue;
                                        }
                                        else
                                        {
                                            Vector3 fallbackPos = new(pos.X, terrain.SampleHeight(pos.X, pos.Z), pos.Z);
                                            float fbDist = Vector3.Distance(fallbackPos, soleAtStart[i]);
                                            if (fbDist <= MathF.Max(1.55f, maxTdMove * 1.25f) &&
                                                (fallbackPos + Vector3.UnitY * (leg.AnkleH * ws.GeomScale) - hipTdReach).Length() <= maxRRelax &&
                                                IsSoleOnSurface(fallbackPos, terrain, gaitWorld, 0.14f))
                                            {
                                                tdSole = fallbackPos;
                                                tdNormal = WalkerState.SampleTerrainNormal(terrain, pos.X, pos.Z);
                                            }
                                            else
                                            {
                                                TransitionGroundedToFreefall(ws, n, i, pos, pelvisApprox, qApprox, qYaw, rideH, terrain, gaitWorld, vel, curHSpeed, safeDt, soleAtStart);
                                                continue;
                                            }
                                        }
                                    }
                                }
                            }
                        }
                        float maxTdTickCap = fastOpenSprintBiped ? 1.58f : 1.52f;
                        if (!tdHit.FromStaticBoxOrMesh && Vector3.Distance(tdSole, soleAtStart[i]) > maxTdTickCap)
                        {
                            Vector3 tdDisp = tdSole - soleAtStart[i];
                            float tdDispLen = tdDisp.Length();
                            Vector3 capTarget = soleAtStart[i] + tdDisp * (maxTdTickCap / tdDispLen);
                            Vector3 terrCap = new(capTarget.X, terrain.SampleHeight(capTarget.X, capTarget.Z), capTarget.Z);
                            if (Vector3.Distance(terrCap, soleAtStart[i]) <= (maxTdTickCap + 0.03f) &&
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
                                    if (Vector3.Distance(kCand, soleAtStart[i]) <= (maxTdTickCap + 0.02f) &&
                                        (kCand + tdNormal * (leg.AnkleH * ws.GeomScale) - hipApprox).Length() <= maxR * 1.04f)
                                    {
                                        tdSole = kCand;
                                        break;
                                    }
                                }
                            }
                        }
                        if (ws.Geom.IsArachnidUp)
                        {
                            bool pushedTd = EnsureArachnidLandingRadialClearance(
                                ws, i, hipApprox, pos, terrain, gaitWorld, postGroundRefY,
                                maxR, 0.52f * ws.GeomScale, 1.62f, soleAtStart[i], ref tdSole, ref tdNormal);
                            float tdHorizDist = MathF.Sqrt((tdSole.X - hipApprox.X) * (tdSole.X - hipApprox.X) + (tdSole.Z - hipApprox.Z) * (tdSole.Z - hipApprox.Z));
                            if (!pushedTd && CountOtherPlantedSupport(ws, i) >= ComputeMinSupport(ws, ws.GroundNormal.Y, ws.HasPendingPivot) &&
                                ws.SwingElapsed[i] < (tdHorizDist < 0.49f * ws.GeomScale ? 0.28f : 0.24f) &&
                                (uSwing < 1f || tdHorizDist < 0.49f * ws.GeomScale))
                            {
                                ws.LoadG[i] = 0f;
                                continue;
                            }
                        }
                        ws.FootSole[i] = tdSole;
                        ws.FootNormal[i] = tdNormal;
                        ws.Planted[i] = true;
                        ws.IsSwinging[i] = false;
                        prevSwingElapsed[i] = ws.SwingElapsed[i];
                        ws.SwingElapsed[i] = 0f;
                        if (!UsesMasterSpiderPhase(ws, ws.GroundNormal.Y))
                        {
                            ws.Phase[i] = 0f;
                        }
                        landedThisTick[i] = true;
                        float tdForce = mass * WalkerState.ArenaGravity / MathF.Max(1, n);
                        ws.LastFootForceY[i] = tdForce;
                        ws.LoadG[i] = Math.Clamp(MathF.Max(tdForce / refLoadN, 0.28f), 0f, 5.1f);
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
                        AdvanceSwingTrajectory(
                            ws, grid, i, pos, qYaw, horizVel, curHSpeed, rideH, safeDt,
                            firstSwingTick, wasPlantedBefore[i], fastOpenSprintBiped, terrain, gaitWorld, soleAtStart[i]);
                    }
                }
                else if (!ws.Planted[i])
                {
                    // Grounded legs must always be either Planted or actively Swinging (never unplanted hang H).
                    // If a leg entered PostStepWalker unplanted without swing, begin an inward recovery swing without resetting phase.
                    float recDur = (n >= 4 && !ws.Geom.IsArachnidUp && !postCenter.FromStaticBoxOrMesh && ws.GroundNormal.Y < 0.95f) ? 0.055f : 0.16f;
                    DetachLegToSwingInPostStep(ws, i, pos, qYaw, horizVel, yawRate, rideH, recDur, terrain, gaitWorld);
                    liftedInPostStep[i] = true;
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
                float reachFracCrouch = UsesMasterSpiderPhase(ws, ws.GroundNormal.Y) ? 0.96f : (n == 2 ? 0.90f : 0.92f);
                float maxVertDrop = 0f;
                for (int i = 0; i < n; i++)
                {
                    var legI = ws.Geom.Legs[i];
                    Vector3 hipI = pos + pelvisShift + Vector3.Transform(legI.HipInCom * ws.GeomScale, qTotal);
                    float maxRReach = legI.MaxLegReach * ws.GeomScale * reachFracCrouch;
                    float ankleHI = legI.AnkleH * ws.GeomScale;
                    if (ws.Planted[i])
                    {
                        float soleReachY = (landedThisTick[i] && !postCenter.FromStaticBoxOrMesh)
                            ? MathF.Min(ws.FootSole[i].Y, terrain.SampleHeight(ws.FootSole[i].X, ws.FootSole[i].Z))
                            : ws.FootSole[i].Y;
                        Vector3 ankI = new Vector3(ws.FootSole[i].X, soleReachY, ws.FootSole[i].Z) + ws.FootNormal[i] * ankleHI;
                        maxTerrDelta = MathF.Max(maxTerrDelta, MathF.Abs(terrComY - soleReachY));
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
                    if (slopeSinCrouch > 0.06f || maxTerrDelta > 0.12f)
                    {
                        maxSlopeCrouch = MathF.Max(maxSlopeCrouch, MathF.Min(deepCap, -ws.PelvisOffset.Y + maxVertDrop + 0.04f));
                    }
                    float drop = MathF.Min(maxVertDrop, 0.75f);
                    ws.PelvisOffset = new Vector3(ws.PelvisOffset.X, MathF.Max(ws.PelvisOffset.Y - drop, -maxSlopeCrouch), ws.PelvisOffset.Z);
                    pelvisShift = Vector3.Transform(ws.PelvisOffset, qYaw);
                }
            }

            // Physical 3D reach & ground containment (planned gait lifts and cadence belong strictly to PreStepWalker)
            for (int i = 0; i < n; i++)
            {
                var leg = ws.Geom.Legs[i];
                Vector3 hipWorld = pos + pelvisShift + Vector3.Transform(leg.HipInCom * ws.GeomScale, qTotal);
                Vector3 soleBefore = ws.FootSole[i];
                Vector3 sole = soleBefore;
                bool justLanded = !ws.WasGrounded && ws.Grounded;
                float maxReach = leg.MaxLegReach * ws.GeomScale * (ws.Planted[i] && (!wasPlantedBefore[i] || justLanded) ? 0.996f : 0.985f);
                float ankleH = leg.AnkleH * ws.GeomScale;
                float clampRefY = MathF.Min(pos.Y + 0.45f, MathF.Max(soleBefore.Y + 0.70f, pos.Y - rideH + WalkerState.MaxStepUpM + 0.35f));

                Vector3 ankBefore = soleBefore + ws.FootNormal[i] * ankleH;
                Vector3 deltaBefore = ankBefore - hipWorld;
                float distBefore = deltaBefore.Length();
                bool alreadyWithinReach = distBefore <= maxReach;
                if (wasPlantedBefore[i] && !justLanded && ws.Planted[i])
                {
                    if (!alreadyWithinReach && distBefore > 1e-4f)
                    {
                        // Minimal 3D reach-sphere clamp (never re-probes off a curb edge to cause a 0.80m horizontal jump!)
                        sole = hipWorld + deltaBefore * (maxReach / distBefore) - ws.FootNormal[i] * ankleH;
                        // On open terrain, keep clamped planted foot on terrain surface instead of lifting into mid-air or shoving underground over dune crests
                        float soleTerrY = terrain.SampleHeight(sole.X, sole.Z);
                        if ((sole.Y > soleTerrY + 0.055f || sole.Y < soleTerrY - 0.01f) && ws.Grounded)
                        {
                            var clHit = SampleGroundAt(terrain, gaitWorld, sole.X, sole.Z, pos.Y + 0.5f, 0.14f);
                            if (!clHit.FromStaticBoxOrMesh)
                            {
                                Vector3 onTerr = new(sole.X, soleTerrY, sole.Z);
                                if ((onTerr + ws.FootNormal[i] * ankleH - hipWorld).Length() <= maxReach * 1.01f)
                                {
                                    sole = onTerr;
                                }
                                else if (sole.Y < soleTerrY - 0.05f || (!ws.Geom.IsArachnidUp && sole.Y > soleTerrY + 0.055f))
                                {
                                    int minSupportPull = ComputeMinSupport(ws, ws.GroundNormal.Y, ws.HasPendingPivot);
                                    bool canDetachPull = CountOtherPlantedSupport(ws, i) >= minSupportPull;
                                    for (int s = 1; s <= 48; s++)
                                    {
                                        float f = s * 0.02f;
                                        float tx = sole.X + (hipWorld.X - sole.X) * f;
                                        float tz = sole.Z + (hipWorld.Z - sole.Z) * f;
                                        Vector3 tCand = new(tx, terrain.SampleHeight(tx, tz), tz);
                                        if ((tCand + ws.FootNormal[i] * ankleH - hipWorld).Length() <= maxReach * 1.005f)
                                        {
                                            float pullSlipXZ = Vector2.Distance(new Vector2(tCand.X, tCand.Z), new Vector2(soleAtStart[i].X, soleAtStart[i].Z));
                                            if (canDetachPull || sole.Y < soleTerrY - 0.05f || pullSlipXZ < 0.055f)
                                            {
                                                sole = tCand;
                                            }
                                            break;
                                        }
                                    }
                                }
                            }
                        }
                        float candSlipXZ = Vector2.Distance(new Vector2(sole.X, sole.Z), new Vector2(soleAtStart[i].X, soleAtStart[i].Z));
                        int minSupportPost = ComputeMinSupport(ws, ws.GroundNormal.Y, ws.HasPendingPivot);
                        bool steepReachDropDetachPost = n >= 4 &&
                                                        !ws.IsScrambling && !ws.InGallopSuspension &&
                                                        !postCenter.FromStaticBoxOrMesh &&
                                                        ws.GroundNormal.Y < (ws.Geom.IsArachnidUp ? 0.90f : 0.938f) && ws.SimTime > 0.25f &&
                                                        candSlipXZ >= 0.048f &&
                                                        CountOtherPlantedSupport(ws, i) >= 2;
                        if (candSlipXZ >= 0.025f && ws.Grounded && (CountOtherPlantedSupport(ws, i) >= minSupportPost || steepReachDropDetachPost))
                        {
                            // Detach overstretched planted leg on real reach violation without overwriting ws.Phase[i]
                            float reachDetachDur = 0.10f;
                            if (ws.Geom.IsArachnidUp && curHSpeed > 18.0f)
                            {
                                reachDetachDur = Math.Clamp(1.42f / curHSpeed, 0.055f, 0.075f);
                            }
                            else if ((n >= 4 && !postCenter.FromStaticBoxOrMesh && ws.GroundNormal.Y < 0.94f) ||
                                     (ws.Geom.IsArachnidUp && curHSpeed > 14.0f && MathF.Abs(yawRate) > 0.35f &&
                                      Vector3.Dot(horizVel, Vector3.Transform(Vector3.UnitZ, qYaw)) < -1.0f))
                            {
                                reachDetachDur = 0.055f;
                            }
                            DetachLegToSwingInPostStep(ws, i, pos, qYaw, horizVel, yawRate, rideH, reachDetachDur, terrain, gaitWorld);
                            liftedInPostStep[i] = true;
                            Vector3 liftStep = sole - soleAtStart[i];
                            float liftStepLen = liftStep.Length();
                            ws.FootSole[i] = liftStepLen > 0.22f ? soleAtStart[i] + liftStep * (0.22f / liftStepLen) : sole;
                        }
                        else if (candSlipXZ >= 0.065f && ws.Grounded && !ws.IsScrambling && !ws.InGallopSuspension &&
                                 pos.Y >= postGroundRefY + rideH * 0.5f &&
                                 (ws.GroundNormal.Y >= 0.94f || postCenter.FromStaticBoxOrMesh || terrain.SampleNormal(sole.X, sole.Z).Ny < WalkerState.MaxCliffGuardNormalY) &&
                                 !IsSoleOnSurface(sole, terrain, gaitWorld, 0.14f))
                        {
                            TransitionGroundedToFreefall(ws, n, i, pos, pelvisShift, qTotal, qYaw, rideH, terrain, gaitWorld, vel, curHSpeed, safeDt, soleAtStart);
                        }
                        else
                        {
                            ws.FootSole[i] = sole;
                        }
                    }
                }
                else if (!(ws.IsSwinging[i] && ws.SwingElapsed[i] <= 1.5f * safeDt) &&
                         ClampSoleToReach(hipWorld, ankleH, maxReach, pos, terrain, gaitWorld, clampRefY, ref sole, out Vector3 clampedN))
                {
                    // Guard against cliff/wall discontinuity jumps > 0.90m in a single tick
                    float maxClampJump = ws.IsSwinging[i]
                        ? MathF.Min(1.58f, MathF.Max(0.90f, (grid.Spec.MaxSpeed + MathF.Max(grid.Spec.HalfWidth, grid.Spec.HalfLength) * grid.Spec.BaseTurnRate * 0.5f) * MathF.Max(safeDt, 1f / 60f) * (fastOpenSprintBiped ? 2.85f : 2.60f)))
                        : 0.90f;
                    Vector3 jumpVec = sole - soleBefore;
                    float jumpLen = jumpVec.Length();
                    if (jumpLen > maxClampJump)
                    {
                        Vector3 limitedSole = soleBefore + jumpVec * (maxClampJump / jumpLen);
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

                // Prevent any sole from dipping below terrain surface on steep downhill slopes (or freshly-landed sole from hovering off terrain) without overflowing reach
                float terrFloorY = terrain.SampleHeight(ws.FootSole[i].X, ws.FootSole[i].Z);
                if (ws.FootSole[i].Y < terrFloorY - 0.01f ||
                    (ws.Grounded && ws.Planted[i] &&
                     (ws.FootSole[i].Y > terrFloorY + 0.12f || ((!wasPlantedBefore[i] || justLanded) && ws.FootSole[i].Y > terrFloorY + 0.045f))))
                {
                    var tfHit = SampleGroundAt(terrain, gaitWorld, ws.FootSole[i].X, ws.FootSole[i].Z, pos.Y + 0.5f, 0.14f);
                    if (!tfHit.FromStaticBoxOrMesh)
                    {
                        Vector3 raisedSole = new(ws.FootSole[i].X, terrFloorY, ws.FootSole[i].Z);
                        Vector3 raisedAnk = raisedSole + tfHit.Normal * ankleH;
                        if ((raisedAnk - hipWorld).Length() <= leg.MaxLegReach * ws.GeomScale * 0.995f)
                        {
                            ws.FootSole[i] = raisedSole;
                            ws.FootNormal[i] = tfHit.Normal;
                        }
                    }
                }

                // Strict 3D reach guarantee BEFORE touchdown terrain snap
                {
                    Vector3 preAnk = ws.FootSole[i] + ws.FootNormal[i] * ankleH;
                    Vector3 preDelta = preAnk - hipWorld;
                    float preDist = preDelta.Length();
                    float preLimit = (wasPlantedBefore[i] && !justLanded && ws.Planted[i])
                        ? leg.MaxLegReach * ws.GeomScale * 0.995f
                        : maxReach;
                    if (preDist > preLimit && preDist > 1e-4f)
                    {
                        ws.FootSole[i] = hipWorld + preDelta * (preLimit / preDist) - ws.FootNormal[i] * ankleH;
                    }
                }

                // On touchdown (including first landing tick from airborne), pull sole inward along surface if needed so foot lands squarely on ground
                if ((!wasPlantedBefore[i] || justLanded) && ws.Planted[i] && ws.Grounded &&
                    !IsSoleOnSurface(ws.FootSole[i], terrain, gaitWorld, 0.055f))
                {
                    var tdCheck = SampleGroundAt(terrain, gaitWorld, ws.FootSole[i].X, ws.FootSole[i].Z, pos.Y + 0.75f, 0.06f);
                    if (tdCheck.FromStaticBoxOrMesh && (tdCheck.SurfaceY - postGroundRefY) > WalkerState.MaxStepUpM + 0.05f)
                        tdCheck = SampleGroundAt(terrain, null, ws.FootSole[i].X, ws.FootSole[i].Z, pos.Y + 0.75f, 0.06f);
                    bool snapped = false;
                    Vector3 groundSole = new(ws.FootSole[i].X, tdCheck.SurfaceY, ws.FootSole[i].Z);
                    if ((groundSole + tdCheck.Normal * ankleH - hipWorld).Length() <= maxReach * 1.005f &&
                        Vector3.Distance(groundSole, soleAtStart[i]) <= 1.55f &&
                        IsSoleOnSurface(groundSole, terrain, gaitWorld, 0.14f))
                    {
                        ws.FootSole[i] = groundSole;
                        ws.FootNormal[i] = tdCheck.Normal;
                        snapped = true;
                    }
                    else
                    {
                        for (int step = 1; step <= 8 && !snapped; step++)
                        {
                            float frac = step * 0.125f;
                            float cx = ws.FootSole[i].X + (hipWorld.X - ws.FootSole[i].X) * frac;
                            float cz = ws.FootSole[i].Z + (hipWorld.Z - ws.FootSole[i].Z) * frac;
                            var cHit = SampleGroundAt(terrain, gaitWorld, cx, cz, pos.Y + 0.75f, 0.06f);
                            if (cHit.FromStaticBoxOrMesh && (cHit.SurfaceY - postGroundRefY) > WalkerState.MaxStepUpM + 0.05f)
                                cHit = SampleGroundAt(terrain, null, cx, cz, pos.Y + 0.75f, 0.06f);
                            Vector3 cand = new(cx, cHit.SurfaceY, cz);
                            if ((cand + cHit.Normal * ankleH - hipWorld).Length() <= maxReach * 1.005f &&
                                Vector3.Distance(cand, soleAtStart[i]) <= 1.48f &&
                                IsSoleOnSurface(cand, terrain, gaitWorld, 0.14f))
                            {
                                ws.FootSole[i] = cand;
                                ws.FootNormal[i] = cHit.Normal;
                                snapped = true;
                            }
                        }
                    }
                    if (!snapped)
                    {
                        for (int step = 1; step <= 8 && !snapped; step++)
                        {
                            float frac = step * 0.125f;
                            float cx = ws.FootSole[i].X + (pos.X - ws.FootSole[i].X) * frac;
                            float cz = ws.FootSole[i].Z + (pos.Z - ws.FootSole[i].Z) * frac;
                            var cHit = SampleGroundAt(terrain, gaitWorld, cx, cz, pos.Y + 0.75f, 0.06f);
                            if (cHit.FromStaticBoxOrMesh && (cHit.SurfaceY - postGroundRefY) > WalkerState.MaxStepUpM + 0.05f)
                                cHit = SampleGroundAt(terrain, null, cx, cz, pos.Y + 0.75f, 0.06f);
                            Vector3 cand = new(cx, cHit.SurfaceY, cz);
                            if ((cand + cHit.Normal * ankleH - hipWorld).Length() <= maxReach * 1.005f &&
                                Vector3.Distance(cand, soleAtStart[i]) <= 1.32f &&
                                IsSoleOnSurface(cand, terrain, gaitWorld, 0.14f))
                            {
                                ws.FootSole[i] = cand;
                                ws.FootNormal[i] = cHit.Normal;
                                snapped = true;
                            }
                        }
                    }
                }

                // Bound swing/liftoff/freefall-landing 1-tick 3D displacement (never yank a grounded touchdown foot back into mid-air over a cliff!)
                bool isLiftoffTick = (wasPlantedBefore[i] && !ws.Planted[i]) || ws.LiftedInPreStep[i] || liftedInPostStep[i];
                float maxLiftoffCap = 0.335f * MathF.Max(1f, ws.GeomScale);
                if ((!ws.Planted[i] || justLanded) && ws.Grounded && safeDt > 1e-5f)
                {
                    float maxFootSpd = grid.Spec.MaxSpeed + MathF.Max(grid.Spec.HalfWidth, grid.Spec.HalfLength) * grid.Spec.BaseTurnRate * 0.5f;
                    float maxTickDisp = isLiftoffTick
                        ? maxLiftoffCap
                        : MathF.Min(1.38f, MathF.Max(0.52f, maxFootSpd * safeDt * 3.25f));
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
                        float minArachReach = ws.IsSwinging[i]
                            ? MathF.Max(leg.MinLegReach * 1.56f, leg.MaxLegReach * 0.28f) * ws.GeomScale
                            : MathF.Max(leg.MinLegReach * 1.38f, leg.MaxLegReach * 0.28f) * ws.GeomScale;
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
                        if (liftFinalLen > maxLiftoffCap && liftFinalLen > 1e-4f)
                        {
                            Vector3 candSole = soleAtStart[i] + liftFinalD * (maxLiftoffCap / liftFinalLen);
                            if ((candSole + ws.FootNormal[i] * ankleH - hipWorld).Length() <= maxReach * 1.005f)
                            {
                                ws.FootSole[i] = candSole;
                            }
                            else if (liftFinalLen > 0.345f * MathF.Max(1f, ws.GeomScale))
                            {
                                ws.FootSole[i] = soleAtStart[i] + liftFinalD * ((0.345f * MathF.Max(1f, ws.GeomScale)) / liftFinalLen);
                            }
                        }
                    }
                    // Final 1-tick displacement guard on all grounded ticks so post-reach / arachnid push never causes a >=1.60m teleport
                    if (ws.Grounded && safeDt > 1e-5f)
                    {
                        float maxPostDisp = justLanded ? 1.15f : ((!isLiftoffTick && !wasPlantedBefore[i] && fastOpenSprintBiped) ? 1.58f : (landedThisTick[i] ? 1.52f : 1.32f));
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
                            if ((raised + ws.FootNormal[i] * ankleH - hipWorld).Length() <= maxReach * 0.995f &&
                                (!ws.Grounded || !ws.WasGrounded || safeDt <= 1e-5f || Vector3.Distance(raised, soleAtStart[i]) <= 1.58f))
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
                                bool isExistingPlanted = wasPlantedBefore[i] && !justLanded && !landedThisTick[i];
                                Vector3 reachClampSole = hipWorld + absD * (hardMaxR / absLen) - ws.FootNormal[i] * ankleH;
                                float clampSlipXZ = Vector2.Distance(new Vector2(reachClampSole.X, reachClampSole.Z), new Vector2(soleAtStart[i].X, soleAtStart[i].Z));
                                if (isExistingPlanted && clampSlipXZ >= 0.025f && CountOtherPlantedSupport(ws, i) >= ComputeMinSupport(ws, ws.GroundNormal.Y, ws.HasPendingPivot))
                                {
                                    float absDetachDur = (ws.Geom.IsArachnidUp && curHSpeed > 18.0f)
                                        ? Math.Clamp(1.42f / curHSpeed, 0.055f, 0.075f)
                                        : (((n >= 4 && !postCenter.FromStaticBoxOrMesh && ws.GroundNormal.Y < 0.94f) ||
                                            (ws.Geom.IsArachnidUp && curHSpeed > 14.0f && MathF.Abs(yawRate) > 0.35f &&
                                             Vector3.Dot(horizVel, Vector3.Transform(Vector3.UnitZ, qYaw)) < -1.0f))
                                            ? 0.055f : 0.10f);
                                    DetachLegToSwingInPostStep(ws, i, pos, qYaw, horizVel, yawRate, rideH, absDetachDur, terrain, gaitWorld);
                                    liftedInPostStep[i] = true;
                                    Vector3 liftD = reachClampSole - soleAtStart[i];
                                    float liftDLen = liftD.Length();
                                    ws.FootSole[i] = liftDLen > 0.22f ? soleAtStart[i] + liftD * (0.22f / liftDLen) : reachClampSole;
                                    snappedOnGround = true;
                                }
                                else
                                {
                                    float maxInwardDisp = isExistingPlanted ? 0.025f : (justLanded ? 1.18f : (landedThisTick[i] ? 1.48f : 1.38f));
                                    for (int s = 1; s <= 8; s++)
                                    {
                                        float f = s / 8f;
                                        float gx = ws.FootSole[i].X + (hipWorld.X - ws.FootSole[i].X) * f;
                                        float gz = ws.FootSole[i].Z + (hipWorld.Z - ws.FootSole[i].Z) * f;
                                        var gHit = SampleGroundAt(terrain, gaitWorld, gx, gz, pos.Y + 0.75f, 0.06f);
                                        if (gHit.FromStaticBoxOrMesh && (gHit.SurfaceY - postGroundRefY) > WalkerState.MaxStepUpM + 0.05f)
                                            gHit = SampleGroundAt(terrain, null, gx, gz, pos.Y + 0.75f, 0.06f);
                                        Vector3 gCand = new(gx, gHit.SurfaceY, gz);
                                        if ((gCand + gHit.Normal * ankleH - hipWorld).Length() <= hardMaxR &&
                                            Vector3.Distance(gCand, soleAtStart[i]) <= maxInwardDisp &&
                                            IsSoleOnSurface(gCand, terrain, gaitWorld, 0.14f))
                                        {
                                            ws.FootSole[i] = gCand;
                                            ws.FootNormal[i] = gHit.Normal;
                                            snappedOnGround = true;
                                            break;
                                        }
                                    }
                                    if (!snappedOnGround && (justLanded || landedThisTick[i]))
                                    {
                                        for (int s = 1; s <= 16 && !snappedOnGround; s++)
                                        {
                                            float f = s / 16f;
                                            float gx = ws.FootSole[i].X + (pos.X - ws.FootSole[i].X) * f;
                                            float gz = ws.FootSole[i].Z + (pos.Z - ws.FootSole[i].Z) * f;
                                            var gHit = SampleGroundAt(terrain, gaitWorld, gx, gz, pos.Y + 0.75f, 0.06f);
                                            if (gHit.FromStaticBoxOrMesh && (gHit.SurfaceY - postGroundRefY) > WalkerState.MaxStepUpM + 0.05f)
                                                gHit = SampleGroundAt(terrain, null, gx, gz, pos.Y + 0.75f, 0.06f);
                                            Vector3 gCand = new(gx, gHit.SurfaceY, gz);
                                            if ((gCand + gHit.Normal * ankleH - hipWorld).Length() <= hardMaxR &&
                                                Vector3.Distance(gCand, soleAtStart[i]) <= maxInwardDisp &&
                                                IsSoleOnSurface(gCand, terrain, gaitWorld, 0.14f))
                                            {
                                                ws.FootSole[i] = gCand;
                                                ws.FootNormal[i] = gHit.Normal;
                                                snappedOnGround = true;
                                            }
                                        }
                                        for (int s = 1; s <= 16 && !snappedOnGround; s++)
                                        {
                                            float f = s / 16f;
                                            float gx = hipWorld.X + (pos.X - hipWorld.X) * f;
                                            float gz = hipWorld.Z + (pos.Z - hipWorld.Z) * f;
                                            var gHit = SampleGroundAt(terrain, gaitWorld, gx, gz, pos.Y + 0.75f, 0.06f);
                                            if (gHit.FromStaticBoxOrMesh && (gHit.SurfaceY - postGroundRefY) > WalkerState.MaxStepUpM + 0.05f)
                                                gHit = SampleGroundAt(terrain, null, gx, gz, pos.Y + 0.75f, 0.06f);
                                            Vector3 gCand = new(gx, gHit.SurfaceY, gz);
                                            if ((gCand + gHit.Normal * ankleH - hipWorld).Length() <= hardMaxR &&
                                                Vector3.Distance(gCand, soleAtStart[i]) <= maxInwardDisp &&
                                                IsSoleOnSurface(gCand, terrain, gaitWorld, 0.14f))
                                            {
                                                ws.FootSole[i] = gCand;
                                                ws.FootNormal[i] = gHit.Normal;
                                                snappedOnGround = true;
                                            }
                                        }
                                        if (!snappedOnGround)
                                        {
                                            float baseAng = MathF.Atan2(pos.Z - hipWorld.Z, pos.X - hipWorld.X);
                                            for (int rIdx = 0; rIdx < 3 && !snappedOnGround; rIdx++)
                                            {
                                                float rad = hardMaxR * (rIdx == 0 ? 0.35f : (rIdx == 1 ? 0.65f : 0.88f));
                                                for (int dIdx = 0; dIdx < 8 && !snappedOnGround; dIdx++)
                                                {
                                                    float ang = baseAng + dIdx * (MathF.Tau / 8f);
                                                    float gx = hipWorld.X + MathF.Cos(ang) * rad;
                                                    float gz = hipWorld.Z + MathF.Sin(ang) * rad;
                                                    var gHit = SampleGroundAt(terrain, gaitWorld, gx, gz, pos.Y + 0.75f, 0.06f);
                                                    if (gHit.FromStaticBoxOrMesh && (gHit.SurfaceY - postGroundRefY) > WalkerState.MaxStepUpM + 0.05f)
                                                        gHit = SampleGroundAt(terrain, null, gx, gz, pos.Y + 0.75f, 0.06f);
                                                    Vector3 gCand = new(gx, gHit.SurfaceY, gz);
                                                    if ((gCand + gHit.Normal * ankleH - hipWorld).Length() <= hardMaxR &&
                                                        Vector3.Distance(gCand, soleAtStart[i]) <= 1.56f &&
                                                        IsSoleOnSurface(gCand, terrain, gaitWorld, 0.14f))
                                                    {
                                                        ws.FootSole[i] = gCand;
                                                        ws.FootNormal[i] = gHit.Normal;
                                                        snappedOnGround = true;
                                                    }
                                                }
                                            }
                                        }
                                    }
                                    bool steepReachDropDetach = isExistingPlanted && n >= 4 &&
                                                                !ws.IsScrambling && !ws.InGallopSuspension &&
                                                                !postCenter.FromStaticBoxOrMesh &&
                                                                ws.GroundNormal.Y < (ws.Geom.IsArachnidUp ? 0.90f : 0.938f) && ws.SimTime > 0.25f &&
                                                                clampSlipXZ >= 0.048f &&
                                                                CountOtherPlantedSupport(ws, i) >= 2;
                                    if (!snappedOnGround && isExistingPlanted && (CountOtherPlantedSupport(ws, i) >= ComputeMinSupport(ws, ws.GroundNormal.Y, ws.HasPendingPivot) || steepReachDropDetach))
                                    {
                                        DetachLegToSwingInPostStep(ws, i, pos, qYaw, horizVel, yawRate, rideH, (n >= 4 && ws.GroundNormal.Y < 0.94f) ? 0.055f : 0.10f, terrain, gaitWorld);
                                        liftedInPostStep[i] = true;
                                        Vector3 liftD = reachClampSole - soleAtStart[i];
                                        float liftDLen = liftD.Length();
                                        ws.FootSole[i] = liftDLen > 0.22f ? soleAtStart[i] + liftD * (0.22f / liftDLen) : reachClampSole;
                                        snappedOnGround = true;
                                    }
                                    else if (!snappedOnGround && (justLanded || landedThisTick[i]))
                                    {
                                        Vector3 fbLand = new(hipWorld.X, terrain.SampleHeight(hipWorld.X, hipWorld.Z), hipWorld.Z);
                                        if ((fbLand + Vector3.UnitY * ankleH - hipWorld).Length() <= hardMaxR &&
                                            IsSoleOnSurface(fbLand, terrain, gaitWorld, 0.14f))
                                        {
                                            ws.FootSole[i] = fbLand;
                                            ws.FootNormal[i] = WalkerState.SampleTerrainNormal(terrain, fbLand.X, fbLand.Z);
                                            snappedOnGround = true;
                                        }
                                        else if (justLanded && !landedThisTick[i] && CountOtherPlantedSupport(ws, i) >= ComputeMinSupport(ws, ws.GroundNormal.Y, ws.HasPendingPivot))
                                        {
                                            DetachLegToSwingInPostStep(ws, i, pos, qYaw, horizVel, yawRate, rideH, 0.10f, terrain, gaitWorld);
                                            liftedInPostStep[i] = true;
                                            ws.FootSole[i] = reachClampSole;
                                            snappedOnGround = true;
                                        }
                                    }
                                    else if (!snappedOnGround && isExistingPlanted && clampSlipXZ >= 0.065f && !ws.IsScrambling && !ws.InGallopSuspension &&
                                             pos.Y >= postGroundRefY + rideH * 0.5f &&
                                             (ws.GroundNormal.Y >= 0.94f || postCenter.FromStaticBoxOrMesh || terrain.SampleNormal(ws.FootSole[i].X, ws.FootSole[i].Z).Ny < WalkerState.MaxCliffGuardNormalY) &&
                                             !IsSoleOnSurface(ws.FootSole[i], terrain, gaitWorld, 0.14f))
                                    {
                                        TransitionGroundedToFreefall(ws, n, i, pos, pelvisShift, qTotal, qYaw, rideH, terrain, gaitWorld, vel, curHSpeed, safeDt, soleAtStart);
                                        snappedOnGround = true;
                                    }
                                }
                            }
                            if (!snappedOnGround)
                            {
                                Vector3 finClamp = hipWorld + absD * (hardMaxR / absLen) - ws.FootNormal[i] * ankleH;
                                float finTerrY = terrain.SampleHeight(finClamp.X, finClamp.Z);
                                if (finClamp.Y < finTerrY - 0.01f || (ws.Planted[i] && ws.Grounded && finClamp.Y > finTerrY + 0.04f))
                                {
                                    Vector3 finOnTerr = new(finClamp.X, finTerrY, finClamp.Z);
                                    if ((finOnTerr + ws.FootNormal[i] * ankleH - hipWorld).Length() <= hardMaxR * 1.01f)
                                    {
                                        finClamp = finOnTerr;
                                    }
                                    else if (ws.Planted[i] && ws.Grounded)
                                    {
                                        float dyNeed = (finTerrY + ankleH) - hipWorld.Y;
                                        float horizRemSq = hardMaxR * hardMaxR * 0.96f - dyNeed * dyNeed;
                                        float curH = MathF.Sqrt(MathF.Max(1e-6f, (finClamp.X - hipWorld.X) * (finClamp.X - hipWorld.X) + (finClamp.Z - hipWorld.Z) * (finClamp.Z - hipWorld.Z)));
                                        if (horizRemSq > 1e-4f && curH > 1e-4f)
                                        {
                                            float sH = MathF.Min(1f, MathF.Sqrt(horizRemSq) / curH);
                                            float sx = hipWorld.X + (finClamp.X - hipWorld.X) * sH;
                                            float sz = hipWorld.Z + (finClamp.Z - hipWorld.Z) * sH;
                                            float sy = terrain.SampleHeight(sx, sz);
                                            if ((new Vector3(sx, sy, sz) + Vector3.UnitY * ankleH - hipWorld).Length() <= hardMaxR * 1.01f)
                                            {
                                                finClamp = new Vector3(sx, sy, sz);
                                            }
                                        }
                                    }
                                }
                                if (ws.Grounded && safeDt > 1e-5f)
                                {
                                    float maxSwingFin = !ws.Planted[i]
                                        ? MathF.Min(1.56f, MathF.Max(1.32f, (grid.Spec.MaxSpeed + MathF.Max(grid.Spec.HalfWidth, grid.Spec.HalfLength) * grid.Spec.BaseTurnRate * 0.5f) * safeDt * 3.35f))
                                        : 1.32f;
                                    float maxFinDisp = (isLiftoffTick || liftedInPostStep[i]) ? maxLiftoffCap : (justLanded ? 1.15f : ((!isLiftoffTick && !wasPlantedBefore[i] && fastOpenSprintBiped) ? 1.58f : (landedThisTick[i] ? 1.52f : maxSwingFin)));
                                    Vector3 finDelta = finClamp - soleAtStart[i];
                                    float finDisp = finDelta.Length();
                                    if (finDisp > maxFinDisp && finDisp > 1e-4f)
                                    {
                                        Vector3 candFin = soleAtStart[i] + finDelta * (maxFinDisp / finDisp);
                                        if ((candFin + ws.FootNormal[i] * ankleH - hipWorld).Length() > hardMaxR * 1.01f)
                                        {
                                            Vector3 hipTargetSole = hipWorld - ws.FootNormal[i] * ankleH;
                                            Vector3 toHipTarget = hipTargetSole - soleAtStart[i];
                                            float toHipLen = toHipTarget.Length();
                                            if (toHipLen > maxFinDisp && toHipLen > 1e-4f)
                                            {
                                                candFin = soleAtStart[i] + toHipTarget * (maxFinDisp / toHipLen);
                                            }
                                            else
                                            {
                                                float lo = 0f;
                                                float hi = 1f;
                                                for (int iter = 0; iter < 6; iter++)
                                                {
                                                    float mid = 0.5f * (lo + hi);
                                                    Vector3 probe = Vector3.Lerp(hipTargetSole, finClamp, mid);
                                                    if (Vector3.Distance(probe, soleAtStart[i]) <= maxFinDisp)
                                                    {
                                                        lo = mid;
                                                    }
                                                    else
                                                    {
                                                        hi = mid;
                                                    }
                                                }
                                                candFin = Vector3.Lerp(hipTargetSole, finClamp, lo);
                                            }
                                        }
                                        if (ws.Planted[i])
                                        {
                                            float candTerrY = terrain.SampleHeight(candFin.X, candFin.Z);
                                            Vector3 candOnTerr = new(candFin.X, candTerrY, candFin.Z);
                                            if (!postCenter.FromStaticBoxOrMesh &&
                                                Vector3.Distance(candOnTerr, soleAtStart[i]) <= maxFinDisp &&
                                                (candOnTerr + ws.FootNormal[i] * ankleH - hipWorld).Length() <= hardMaxR * 1.02f)
                                            {
                                                candFin.Y = candTerrY;
                                            }
                                        }
                                        finClamp = candFin;
                                    }
                                }
                                ws.FootSole[i] = finClamp;
                            }
                        }
                        // Zero hovering planted feet: never leave ANY grounded planted foot > 0.14m (<= 0.055m on touchdown) above Terrain + World surface
                        // while preserving 3D reach, 1-tick displacement bound, and zero >=8cm planted P->P slip.
                        float hoverTolM = ws.Geom.IsArachnidUp ? 0.14f : ((justLanded || landedThisTick[i]) ? 0.055f : 0.14f);
                        float hoverMaxR = (justLanded || landedThisTick[i])
                            ? (ws.Geom.IsArachnidUp ? hardMaxR : leg.MaxLegReach * ws.GeomScale * 1.045f)
                            : hardMaxR;
                        if (ws.Planted[i] && ws.Grounded && !IsSoleOnSurface(ws.FootSole[i], terrain, gaitWorld, hoverTolM))
                        {
                            var vertHit = SampleGroundAt(terrain, gaitWorld, ws.FootSole[i].X, ws.FootSole[i].Z, pos.Y + 0.75f, 0.06f);
                            if (vertHit.FromStaticBoxOrMesh && (vertHit.SurfaceY - postGroundRefY) > WalkerState.MaxStepUpM + 0.05f)
                                vertHit = SampleGroundAt(terrain, null, ws.FootSole[i].X, ws.FootSole[i].Z, pos.Y + 0.75f, 0.06f);
                            Vector3 flatSurf = new(ws.FootSole[i].X, vertHit.SurfaceY, ws.FootSole[i].Z);
                            if ((flatSurf + vertHit.Normal * ankleH - hipWorld).Length() <= hoverMaxR &&
                                (!ws.Grounded || !ws.WasGrounded || safeDt <= 1e-5f || Vector3.Distance(flatSurf, soleAtStart[i]) <= 1.58f) &&
                                IsSoleOnSurface(flatSurf, terrain, gaitWorld, hoverTolM))
                            {
                                ws.FootSole[i] = flatSurf;
                                ws.FootNormal[i] = vertHit.Normal;
                            }
                            else if (wasPlantedBefore[i] && !justLanded && !landedThisTick[i] && CountOtherPlantedSupport(ws, i) >= ComputeMinSupport(ws, ws.GroundNormal.Y, ws.HasPendingPivot) &&
                                     !(n >= 4 && !ws.Geom.IsArachnidUp && !postCenter.FromStaticBoxOrMesh && ws.GroundNormal.Y < 0.94f && AnyLaterPlantedNearMaxReach(ws, i, pos, pelvisShift, qTotal)))
                            {
                                DetachLegToSwingInPostStep(ws, i, pos, qYaw, horizVel, yawRate, rideH, (n >= 4 && ws.GroundNormal.Y < 0.94f) ? 0.055f : 0.10f, terrain, gaitWorld);
                                liftedInPostStep[i] = true;
                            }
                            else
                            {
                                Vector3 bestFin = ws.FootSole[i];
                                Vector3 bestFinNorm = ws.FootNormal[i];
                                bool foundFin = false;
                                float maxFinHoriz = (wasPlantedBefore[i] && !justLanded && !landedThisTick[i]) ? 0.065f : 1.48f;
                                for (int s = 1; s <= 10 && !foundFin; s++)
                                {
                                    float f = s / 10f;
                                    float tx = ws.FootSole[i].X + (hipWorld.X - ws.FootSole[i].X) * f;
                                    float tz = ws.FootSole[i].Z + (hipWorld.Z - ws.FootSole[i].Z) * f;
                                    var tHit = SampleGroundAt(terrain, gaitWorld, tx, tz, pos.Y + 0.75f, 0.06f);
                                    if (tHit.FromStaticBoxOrMesh && (tHit.SurfaceY - postGroundRefY) > WalkerState.MaxStepUpM + 0.05f)
                                        tHit = SampleGroundAt(terrain, null, tx, tz, pos.Y + 0.75f, 0.06f);
                                    Vector3 tCand = new(tx, tHit.SurfaceY, tz);
                                    if ((tCand + tHit.Normal * ankleH - hipWorld).Length() <= hardMaxR &&
                                        Vector2.Distance(new Vector2(tCand.X, tCand.Z), new Vector2(soleAtStart[i].X, soleAtStart[i].Z)) <= maxFinHoriz &&
                                        Vector3.Distance(tCand, soleAtStart[i]) <= 1.48f &&
                                        IsSoleOnSurface(tCand, terrain, gaitWorld, 0.14f))
                                    {
                                        bestFin = tCand;
                                        bestFinNorm = tHit.Normal;
                                        foundFin = true;
                                    }
                                }
                                if (!foundFin && (justLanded || landedThisTick[i]))
                                {
                                    for (int s = 1; s <= 12 && !foundFin; s++)
                                    {
                                        float f = s / 12f;
                                        float tx = ws.FootSole[i].X + (pos.X - ws.FootSole[i].X) * f;
                                        float tz = ws.FootSole[i].Z + (pos.Z - ws.FootSole[i].Z) * f;
                                        var tHit = SampleGroundAt(terrain, gaitWorld, tx, tz, pos.Y + 0.75f, 0.06f);
                                        if (tHit.FromStaticBoxOrMesh && (tHit.SurfaceY - postGroundRefY) > WalkerState.MaxStepUpM + 0.05f)
                                            tHit = SampleGroundAt(terrain, null, tx, tz, pos.Y + 0.75f, 0.06f);
                                        Vector3 tCand = new(tx, tHit.SurfaceY, tz);
                                        if ((tCand + tHit.Normal * ankleH - hipWorld).Length() <= hardMaxR &&
                                            Vector3.Distance(tCand, soleAtStart[i]) <= 1.48f &&
                                            IsSoleOnSurface(tCand, terrain, gaitWorld, 0.14f))
                                        {
                                            bestFin = tCand;
                                            bestFinNorm = tHit.Normal;
                                            foundFin = true;
                                        }
                                    }
                                    for (int s = 1; s <= 12 && !foundFin; s++)
                                    {
                                        float f = s / 12f;
                                        float tx = hipWorld.X + (pos.X - hipWorld.X) * f;
                                        float tz = hipWorld.Z + (pos.Z - hipWorld.Z) * f;
                                        var tHit = SampleGroundAt(terrain, gaitWorld, tx, tz, pos.Y + 0.75f, 0.06f);
                                        if (tHit.FromStaticBoxOrMesh && (tHit.SurfaceY - postGroundRefY) > WalkerState.MaxStepUpM + 0.05f)
                                            tHit = SampleGroundAt(terrain, null, tx, tz, pos.Y + 0.75f, 0.06f);
                                        Vector3 tCand = new(tx, tHit.SurfaceY, tz);
                                        if ((tCand + tHit.Normal * ankleH - hipWorld).Length() <= hardMaxR &&
                                            Vector3.Distance(tCand, soleAtStart[i]) <= 1.48f &&
                                            IsSoleOnSurface(tCand, terrain, gaitWorld, 0.14f))
                                        {
                                            bestFin = tCand;
                                            bestFinNorm = tHit.Normal;
                                            foundFin = true;
                                        }
                                    }
                                }
                                bool airOverSteepDrop = wasPlantedBefore[i] && !justLanded && !landedThisTick[i] &&
                                                        !ws.IsScrambling && !ws.InGallopSuspension &&
                                                        !postCenter.FromStaticBoxOrMesh &&
                                                        ws.GroundNormal.Y < 0.935f && ws.SimTime > 0.25f &&
                                                        ws.FootSole[i].Y > terrain.SampleHeight(ws.FootSole[i].X, ws.FootSole[i].Z) + 0.14f &&
                                                        CountOtherPlantedSupport(ws, i) >= (n >= 4 ? 2 : 1);
                                if (foundFin)
                                {
                                    ws.FootSole[i] = bestFin;
                                    ws.FootNormal[i] = bestFinNorm;
                                }
                                else if (!justLanded && !landedThisTick[i] &&
                                         (CountOtherPlantedSupport(ws, i) >= ComputeMinSupport(ws, ws.GroundNormal.Y, ws.HasPendingPivot) ||
                                          airOverSteepDrop))
                                {
                                    DetachLegToSwingInPostStep(ws, i, pos, qYaw, horizVel, yawRate, rideH, (n >= 4 && ws.GroundNormal.Y < 0.94f) ? 0.055f : 0.10f, terrain, gaitWorld);
                                    liftedInPostStep[i] = true;
                                }
                                else if (justLanded || landedThisTick[i])
                                {
                                    bool pulledToGround = false;
                                    float maxFbDisp = justLanded ? 1.18f : 1.56f;
                                    for (int s = 1; s <= 12 && !pulledToGround; s++)
                                    {
                                        float f = s / 12f;
                                        float tx = ws.FootSole[i].X + (hipWorld.X - ws.FootSole[i].X) * f;
                                        float tz = ws.FootSole[i].Z + (hipWorld.Z - ws.FootSole[i].Z) * f;
                                        var gHit = SampleGroundAt(terrain, gaitWorld, tx, tz, pos.Y + 0.75f, 0.06f);
                                        if (gHit.FromStaticBoxOrMesh && (gHit.SurfaceY - postGroundRefY) > WalkerState.MaxStepUpM + 0.05f)
                                            gHit = SampleGroundAt(terrain, null, tx, tz, pos.Y + 0.75f, 0.06f);
                                        Vector3 gCand = new(tx, gHit.SurfaceY, tz);
                                        if (Vector3.Distance(gCand, soleAtStart[i]) <= maxFbDisp &&
                                            (gCand + gHit.Normal * ankleH - hipWorld).Length() <= hoverMaxR &&
                                            IsSoleOnSurface(gCand, terrain, gaitWorld, hoverTolM))
                                        {
                                            ws.FootSole[i] = gCand;
                                            ws.FootNormal[i] = gHit.Normal;
                                            pulledToGround = true;
                                        }
                                    }
                                    if (!pulledToGround && !postCenter.FromStaticBoxOrMesh)
                                    {
                                        float curTerr = terrain.SampleHeight(ws.FootSole[i].X, ws.FootSole[i].Z);
                                        Vector3 snappedVert = new(ws.FootSole[i].X, curTerr, ws.FootSole[i].Z);
                                        if (Vector3.Distance(snappedVert, soleAtStart[i]) <= maxFbDisp &&
                                            (snappedVert + Vector3.UnitY * ankleH - hipWorld).Length() <= hoverMaxR)
                                        {
                                            ws.FootSole[i] = snappedVert;
                                            ws.FootNormal[i] = WalkerState.SampleTerrainNormal(terrain, snappedVert.X, snappedVert.Z);
                                            pulledToGround = true;
                                        }
                                    }
                                    if (!pulledToGround && !IsSoleOnSurface(ws.FootSole[i], terrain, gaitWorld, 0.14f) &&
                                        CountOtherPlantedSupport(ws, i) >= ComputeMinSupport(ws, ws.GroundNormal.Y, ws.HasPendingPivot))
                                    {
                                        DetachLegToSwingInPostStep(ws, i, pos, qYaw, horizVel, yawRate, rideH, 0.10f, terrain, gaitWorld);
                                        liftedInPostStep[i] = true;
                                    }
                                }
                                else
                                {
                                    if (CountOtherPlantedSupport(ws, i) >= ComputeMinSupport(ws, ws.GroundNormal.Y, ws.HasPendingPivot))
                                    {
                                        DetachLegToSwingInPostStep(ws, i, pos, qYaw, horizVel, yawRate, rideH, 0.10f, terrain, gaitWorld);
                                        liftedInPostStep[i] = true;
                                    }
                                    else if (!justLanded && !landedThisTick[i] && !ws.IsScrambling && !ws.InGallopSuspension &&
                                             pos.Y >= postGroundRefY + rideH * 0.5f &&
                                             (ws.GroundNormal.Y >= 0.94f || postCenter.FromStaticBoxOrMesh || terrain.SampleNormal(ws.FootSole[i].X, ws.FootSole[i].Z).Ny < WalkerState.MaxCliffGuardNormalY) &&
                                             !IsSoleOnSurface(ws.FootSole[i], terrain, gaitWorld, 0.14f))
                                    {
                                        // Stepping off a drop-off with insufficient remaining support and no reachable surface:
                                        // transition cleanly to ballistic freefall instead of leaving a planted foot in mid-air.
                                        TransitionGroundedToFreefall(ws, n, i, pos, pelvisShift, qTotal, qYaw, rideH, terrain, gaitWorld, vel, curHSpeed, safeDt, soleAtStart);
                                    }
                                }
                            }
                        }
                    }
                }

                float swingToePitch = 0f;
                if (ws.IsSwinging[i])
                {
                    float uSwing = Math.Clamp(ws.SwingElapsed[i] / MathF.Max(n == 2 ? 0.12f : 0.055f, ws.SwingDuration[i]), 0f, 1f);
                    swingToePitch = -0.18f * ComputeSwingEnvelope(uSwing);
                }

                Vector3 ankleWorld = ws.FootSole[i] + ws.FootNormal[i] * ankleH;
                if (ws.Geom.IsArachnidUp)
                {
                    float minArachR = leg.MinLegReach * ws.GeomScale + 0.005f;
                    float minArachHorizR = 0.52f * ws.GeomScale;
                    Vector3 dAnk = ankleWorld - hipWorld;
                    float dAnkLen = dAnk.Length();
                    float dHorizLen = MathF.Sqrt((ws.FootSole[i].X - hipWorld.X) * (ws.FootSole[i].X - hipWorld.X) + (ws.FootSole[i].Z - hipWorld.Z) * (ws.FootSole[i].Z - hipWorld.Z));
                    if (!ws.Planted[i] && dAnkLen < minArachR)
                    {
                        Vector3 restOutM = Vector3.Transform(new Vector3(leg.RestFootXZ.X * ws.GeomScale, 0f, leg.RestFootXZ.Y * ws.GeomScale), qYaw);
                        Vector2 outM = new(ws.FootSole[i].X - hipWorld.X, ws.FootSole[i].Z - hipWorld.Z);
                        if (MathF.Abs(leg.RestFootXZ.X) > 0.10f)
                        {
                            // Never push an arachnid foot inward across its own lateral midline
                            float sideSignM = leg.RestFootXZ.X >= 0f ? 1f : -1f;
                            Vector3 outMLocal = Vector3.Transform(new Vector3(outM.X, 0f, outM.Y), Quaternion.Conjugate(qYaw));
                            if (outMLocal.X * sideSignM < 0f)
                            {
                                outMLocal.X = sideSignM * MathF.Max(0.25f * ws.GeomScale, MathF.Abs(outMLocal.X));
                                Vector3 outMW = Vector3.Transform(outMLocal, qYaw);
                                outM = new Vector2(outMW.X, outMW.Z);
                            }
                        }
                        if (outM.LengthSquared() < 1e-4f)
                            outM = new Vector2(pos.X + restOutM.X - hipWorld.X, pos.Z + restOutM.Z - hipWorld.Z);
                        float outMLen = outM.Length();
                        if (outMLen > 1e-4f)
                        {
                            outM /= outMLen;
                            float dyH = ankleWorld.Y - hipWorld.Y;
                            float needXZ = MathF.Max(minArachHorizR + 0.04f, MathF.Sqrt(MathF.Max(0.01f, minArachR * minArachR - dyH * dyH)));
                            float px = hipWorld.X + outM.X * needXZ;
                            float pz = hipWorld.Z + outM.Y * needXZ;
                            var mHit = SampleWalkableCandidate(terrain, gaitWorld, px, pz, pos.Y + 0.75f, postGroundRefY, 0.08f);
                            Vector3 mCand = new(px, mHit.SurfaceY, pz);
                            if ((mCand + mHit.Normal * ankleH - hipWorld).Length() >= leg.MinLegReach * ws.GeomScale &&
                                (mCand + mHit.Normal * ankleH - hipWorld).Length() <= leg.MaxLegReach * ws.GeomScale * 0.995f)
                            {
                                if (ws.IsSwinging[i] && ws.SwingElapsed[i] <= 1.5f * safeDt)
                                {
                                    Vector3 liftD2 = mCand - soleAtStart[i];
                                    float liftD2Len = liftD2.Length();
                                    const float maxLiftPush2 = 0.26f;
                                    if (liftD2Len > maxLiftPush2 && liftD2Len > 1e-4f)
                                    {
                                        mCand = soleAtStart[i] + liftD2 * (maxLiftPush2 / liftD2Len);
                                    }
                                }
                                ws.FootSole[i] = mCand;
                                ws.FootNormal[i] = mHit.Normal;
                                ankleWorld = ws.FootSole[i] + ws.FootNormal[i] * ankleH;
                            }
                            else
                            {
                                float curTerrM = terrain.SampleHeight(px, pz);
                                Vector3 mDirect = new(px, MathF.Max(curTerrM, ws.FootSole[i].Y), pz);
                                if (ws.IsSwinging[i] && ws.SwingElapsed[i] <= 1.5f * safeDt)
                                {
                                    Vector3 liftD2 = mDirect - soleAtStart[i];
                                    float liftD2Len = liftD2.Length();
                                    const float maxLiftPush2 = 0.26f;
                                    if (liftD2Len > maxLiftPush2 && liftD2Len > 1e-4f)
                                    {
                                        mDirect = soleAtStart[i] + liftD2 * (maxLiftPush2 / liftD2Len);
                                    }
                                }
                                ws.FootSole[i] = mDirect;
                                ankleWorld = ws.FootSole[i] + ws.FootNormal[i] * ankleH;
                            }
                        }
                    }
                    else if (ws.Planted[i] && wasPlantedBefore[i] &&
                             (dAnkLen < minArachR || dHorizLen < 0.50f * ws.GeomScale) &&
                             CountOtherPlantedSupport(ws, i) >= ComputeMinSupport(ws, ws.GroundNormal.Y, ws.HasPendingPivot))
                    {
                        bool blockSteepTuckSteal = false;
                        if (ws.GroundNormal.Y < 0.94f && dAnkLen >= minArachR)
                        {
                            for (int k = 0; k < n; k++)
                            {
                                if (k == i || !ws.Planted[k] || ws.IsSwinging[k]) continue;
                                var legK = ws.Geom.Legs[k];
                                Vector3 hipK = pos + pelvisShift + Vector3.Transform(legK.HipInCom * ws.GeomScale, qTotal);
                                Vector3 ankK = ws.FootSole[k] + ws.FootNormal[k] * (legK.AnkleH * ws.GeomScale);
                                if ((ankK - hipK).Length() >= legK.MaxLegReach * ws.GeomScale * 0.84f)
                                {
                                    blockSteepTuckSteal = true;
                                    break;
                                }
                            }
                        }
                        if (!blockSteepTuckSteal)
                        {
                            float detachDur = (!postCenter.FromStaticBoxOrMesh && ws.GroundNormal.Y < 0.94f)
                                ? 0.055f
                                : (ws.Geom.IsArachnidUp
                                    ? SpiderCrawlSwingDurationSec
                                    : ((n >= 4 && ws.QuadGaitAlpha >= 0.30f)
                                        ? Math.Clamp((1f - GetActiveDuty(ws)) / 1.80f, 0.14f, 0.22f)
                                        : 0.10f));
                            DetachLegToSwingInPostStep(ws, i, pos, qYaw, horizVel, yawRate, rideH, detachDur, terrain, gaitWorld);
                            liftedInPostStep[i] = true;
                        }
                    }
                }
                // Absolute end-of-tick grounded 1-tick foot displacement cap (<= 1.58m, well under 1.65m)
                if (ws.Grounded && ws.WasGrounded && safeDt > 1e-5f)
                {
                    Vector3 endDelta = ws.FootSole[i] - soleAtStart[i];
                    float endDisp = endDelta.Length();
                    if (endDisp > 1.58f && endDisp > 1e-4f)
                    {
                        ws.FootSole[i] = soleAtStart[i] + endDelta * (1.58f / endDisp);
                        ankleWorld = ws.FootSole[i] + ws.FootNormal[i] * ankleH;
                    }
                }
                if (!ws.Planted[i] && ws.Grounded && MathF.Abs(leg.RestFootXZ.X) > 0.10f && ws.IsScrambling)
                {
                    float sideSignPost = leg.RestFootXZ.X >= 0f ? 1f : -1f;
                    Vector3 swPostRel = Vector3.Transform(new Vector3(ws.FootSole[i].X - pos.X, 0f, ws.FootSole[i].Z - pos.Z), Quaternion.Conjugate(qYaw));
                    float minSwPostLat = 0.14f * ws.GeomScale;
                    if (swPostRel.X * sideSignPost < minSwPostLat)
                    {
                        swPostRel.X = sideSignPost * minSwPostLat;
                        Vector3 swPostW = pos + Vector3.Transform(swPostRel, qYaw);
                        ws.FootSole[i] = new Vector3(swPostW.X, ws.FootSole[i].Y, swPostW.Z);
                        ankleWorld = ws.FootSole[i] + ws.FootNormal[i] * ankleH;
                    }
                }
                // Honest stance-foot slip measurement: record EVERY planted horizontal displacement AFTER all snaps/clamps (including arachnid clamps)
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
                ws.SwingTicks[i] = ws.IsSwinging[i]
                    ? (byte)Math.Min(255, ws.SwingTicks[i] + 1)
                    : (byte)0;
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
            float visualCrouch = ws.Grounded ? ComputeSprintCrouchM(ws, grid.Spec, horizVel.Length(), rideH) : 0f;
            float targetPelvisY = ws.CompressionY - visualCrouch;
            float targetPelvisX = 0f;
            float maxPelvisY = MathF.Min(0.80f * ws.GeomScale, 0.176f * rideH);
            float minAllowPelvisY = -maxPelvisY;
            float arachExcessFloor = 0f;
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
                    float rawFloorDiff = plantedMeanY - expectedFootY;
                    if (ws.Geom.IsArachnidUp && rawFloorDiff > 0.35f)
                    {
                        arachExcessFloor = rawFloorDiff;
                        float relieveT = Math.Clamp((rawFloorDiff - 0.35f) / 0.75f, 0f, 1f);
                        targetPelvisY = (ws.CompressionY - visualCrouch) * (1f - relieveT) +
                                        Math.Clamp(rawFloorDiff * 0.55f, 0f, maxPelvisY);
                    }
                    else
                    {
                        float slopeDeltaY = Math.Clamp(rawFloorDiff * 0.55f, -0.32f * ws.GeomScale, 0.22f * ws.GeomScale);
                        targetPelvisY += slopeDeltaY;
                    }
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
            if (ws.Grounded && !ws.IsScrambleClimbing && arachExcessFloor <= 0.45f)
            {
                // Preserve crouch needed by planted feet AND active swing targets so UpdatePelvisAndLean never pulls hips out of reach;
                // keep flat ground strictly bounded within [-maxPelvisY, +maxPelvisY] and allow deep slope crouch on slopes/drops.
                Quaternion qYawOnly = qYaw;
                float terrComY = terrain.SampleHeight(pos.X, pos.Z);
                float minSlopeNy = MathF.Min(ws.GroundNormal.Y, terrain.SampleNormal(pos.X, pos.Z).Ny);
                float maxTerrDelta = MathF.Max(
                    MathF.Abs(terrComY - terrain.SampleHeight(pos.X + 1.0f, pos.Z)),
                    MathF.Abs(terrComY - terrain.SampleHeight(pos.X, pos.Z + 1.0f)));
                float reachFracCrouch = UsesMasterSpiderPhase(ws, ws.GroundNormal.Y) ? 0.96f : (n == 2 ? 0.90f : 0.92f);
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
            float downBlendRate = ws.GroundNormal.Y < 0.94f ? 35f : 20f;
            float upBlendRate = (arachExcessFloor > 0.35f && targetPelvis.Y > ws.PelvisOffset.Y) ? 28f : 4f;
            float pBlendY = dt > 0f
                ? MathF.Min(1f, (targetPelvis.Y < ws.PelvisOffset.Y ? downBlendRate : upBlendRate) * dt)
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

            float targetPitch = ws.Geom.IsArachnidUp
                ? 0f
                : Math.Clamp(accelLocal.Z * 0.0055f + velLocal.Z * 0.0018f, -0.09f, 0.09f);
            float targetRoll = ws.Geom.IsArachnidUp
                ? 0f
                : Math.Clamp(-accelLocal.X * 0.0055f - yawRate * velLocal.Z * 0.0045f, -0.09f, 0.09f);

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
