using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using RustToDust.Core;
using Ymir.Box3D;

namespace RustToDust.Ymir
{
    public readonly struct WalkerLegSpec
    {
        public WalkerLegSpec(
            Vector3 hipInCom,
            Vector2 restFootXZ,
            float l1,
            float l2,
            float l3,
            float ankleH,
            float kneeBendSign,
            bool isArachnidUp)
        {
            HipInCom = hipInCom;
            RestFootXZ = restFootXZ;
            L1 = l1;
            L2 = l2;
            L3 = l3;
            AnkleH = ankleH;
            KneeBendSign = kneeBendSign;

            if (isArachnidUp)
            {
                Vector3 rad = new(restFootXZ.X - hipInCom.X, 0f, restFootXZ.Y - hipInCom.Z);
                LegFwd0 = rad.LengthSquared() > 1e-6f ? Vector3.Normalize(rad) : Vector3.UnitZ;
                LegRight0 = Vector3.Cross(Vector3.UnitY, LegFwd0);
            }
            else if (MathF.Abs(restFootXZ.X - hipInCom.X) > 0.05f || MathF.Abs(restFootXZ.Y - hipInCom.Z) > 0.05f)
            {
                Vector3 splay = new(
                    (restFootXZ.X - hipInCom.X) * kneeBendSign,
                    0f,
                    (restFootXZ.Y - hipInCom.Z) * kneeBendSign);
                LegFwd0 = splay.LengthSquared() > 1e-6f ? Vector3.Normalize(splay) : Vector3.UnitZ;
                LegRight0 = Vector3.Cross(Vector3.UnitY, LegFwd0);
            }
            else
            {
                LegRight0 = Vector3.UnitX;
                LegFwd0 = Vector3.UnitZ;
            }

            MaxLegReach = l3 > 0f ? (l1 + l2 + l3 - 0.08f) : (l1 + l2 - 0.02f);
            MinLegReach = l3 > 0f ? MathF.Max(0.45f, MathF.Abs(l1 - l2) + 0.15f) : (MathF.Abs(l1 - l2) + 0.06f);
        }

        public Vector3 HipInCom { get; }
        public Vector2 RestFootXZ { get; }
        public float L1 { get; }
        public float L2 { get; }
        public float L3 { get; }
        public float AnkleH { get; }
        public float KneeBendSign { get; }
        public Vector3 LegRight0 { get; }
        public Vector3 LegFwd0 { get; }
        public float MaxLegReach { get; }
        public float MinLegReach { get; }
    }

    public sealed class WalkerGeometrySpec
    {
        public string Id { get; }
        public int LegCount { get; }
        public bool IsDigitigrade { get; }
        public bool IsArachnidUp { get; }
        public float ModelHalfHeight { get; }
        public float ModelRideHeight { get; }
        public float FootHalfW { get; }
        public float FootHalfL { get; }
        public float SwingArcHeight { get; }
        public float MaxStepRadius { get; }
        public readonly LegArray4<WalkerLegSpec> Legs;

        private WalkerGeometrySpec(
            string id,
            int legCount,
            bool isDigitigrade,
            bool isArachnidUp,
            float modelHalfHeight,
            float modelRideHeight,
            float footHalfW,
            float footHalfL,
            float swingArcHeight,
            float maxStepRadius,
            LegArray4<WalkerLegSpec> legs)
        {
            Id = id;
            LegCount = legCount;
            IsDigitigrade = isDigitigrade;
            IsArachnidUp = isArachnidUp;
            ModelHalfHeight = modelHalfHeight;
            ModelRideHeight = modelRideHeight;
            FootHalfW = footHalfW;
            FootHalfL = footHalfL;
            SwingArcHeight = swingArcHeight;
            MaxStepRadius = maxStepRadius;
            Legs = legs;
        }

        public static readonly WalkerGeometrySpec Breaker = BuildBreaker();
        public static readonly WalkerGeometrySpec Paladin = BuildPaladin();
        public static readonly WalkerGeometrySpec Raptor = BuildRaptor();
        public static readonly WalkerGeometrySpec Spectre = BuildSpectre();
        public static readonly WalkerGeometrySpec Kestrel = BuildKestrel();
        public static readonly WalkerGeometrySpec Manticore = BuildManticore();
        public static readonly WalkerGeometrySpec Bastion = BuildBastion();

        public static WalkerGeometrySpec GetForChassis(string chassisId) =>
            chassisId.ToLowerInvariant() switch
            {
                "breaker" => Breaker,
                "paladin" => Paladin,
                "raptor" => Raptor,
                "exemplar_frame" => Raptor,
                "spectre" => Spectre,
                "kestrel" => Kestrel,
                "manticore" => Manticore,
                "bastion" => Bastion,
                _ => Raptor
            };

        private static WalkerGeometrySpec BuildBreaker()
        {
            var legs = new LegArray4<WalkerLegSpec>();
            legs[0] = new WalkerLegSpec(new Vector3(+1.0809f, +0.2170f, 0f), new Vector2(+1.0809f, 0f), 1.3203f, 1.4396f, 0f, 0.6249f, +1f, false);
            legs[1] = new WalkerLegSpec(new Vector3(-1.0809f, +0.2170f, 0f), new Vector2(-1.0809f, 0f), 1.3203f, 1.4396f, 0f, 0.6249f, +1f, false);
            return new WalkerGeometrySpec("breaker", 2, false, false, 3.1456f, 2.99f, 0.55f, 0.80f, 0.73f, 2.40f, legs);
        }

        private static WalkerGeometrySpec BuildPaladin()
        {
            var legs = new LegArray4<WalkerLegSpec>();
            legs[0] = new WalkerLegSpec(new Vector3(+1.4853f, -0.2004f, +0.05f), new Vector2(+1.4853f, +0.05f), 1.9600f, 2.7200f, 0f, 1.0903f, +1f, false);
            legs[1] = new WalkerLegSpec(new Vector3(-1.5047f, -0.1983f, +0.05f), new Vector2(-1.5047f, +0.05f), 1.9600f, 2.7200f, 0f, 1.0903f, +1f, false);
            return new WalkerGeometrySpec("paladin", 2, false, false, 5.6581f, 5.52f, 0.82f, 1.20f, 1.08f, 3.60f, legs);
        }

        private static WalkerGeometrySpec BuildRaptor()
        {
            var legs = new LegArray4<WalkerLegSpec>();
            legs[0] = new WalkerLegSpec(new Vector3(+1.4000f, +1.1712f, 0f), new Vector2(+1.4000f, 0f), 1.9000f, 1.6000f, 1.7600f, 0.8173f, +1f, false);
            legs[1] = new WalkerLegSpec(new Vector3(-1.4000f, +1.1712f, 0f), new Vector2(-1.4000f, 0f), 1.9000f, 1.6000f, 1.7600f, 0.8173f, +1f, false);
            return new WalkerGeometrySpec("raptor", 2, true, false, 3.4937f, 3.52f, 0.62f, 0.95f, 0.88f, 3.30f, legs);
        }

        private static WalkerGeometrySpec BuildSpectre()
        {
            var legs = new LegArray4<WalkerLegSpec>();
            legs[0] = new WalkerLegSpec(new Vector3(+1.2500f, -0.0970f, +0.2227f), new Vector2(+1.2500f, +0.2227f), 1.7300f, 1.5340f, 1.8370f, 0.7385f, +1f, false);
            legs[1] = new WalkerLegSpec(new Vector3(-1.2500f, -0.1199f, +0.1996f), new Vector2(-1.2500f, +0.1996f), 1.7300f, 1.5340f, 1.8370f, 0.7385f, +1f, false);
            return new WalkerGeometrySpec("spectre", 2, true, false, 4.4946f, 4.52f, 0.70f, 1.05f, 0.98f, 3.40f, legs);
        }

        private static WalkerGeometrySpec BuildKestrel()
        {
            var legs = new LegArray4<WalkerLegSpec>();
            legs[0] = new WalkerLegSpec(new Vector3(+1.3000f, +1.3093f, 0f), new Vector2(+1.3000f, 0f), 2.5760f, 3.0621f, 0f, 0.8500f, +1f, false);
            legs[1] = new WalkerLegSpec(new Vector3(-1.3000f, +1.3093f, 0f), new Vector2(-1.3000f, 0f), 2.6252f, 3.0551f, 0f, 0.8500f, +1f, false);
            return new WalkerGeometrySpec("kestrel", 2, false, false, 4.8907f, 4.94f, 0.68f, 1.00f, 0.98f, 3.60f, legs);
        }

        private static WalkerGeometrySpec BuildManticore()
        {
            var legs = new LegArray4<WalkerLegSpec>();
            legs[0] = new WalkerLegSpec(new Vector3(+1.4200f, -2.4075f, +1.95f), new Vector2(+2.259f, +3.319f), 1.4719f, 1.7205f, 0f, 0.4625f, +1f, true);
            legs[1] = new WalkerLegSpec(new Vector3(-1.4200f, -2.4075f, +1.95f), new Vector2(-2.259f, +3.319f), 1.4719f, 1.7205f, 0f, 0.4625f, +1f, true);
            legs[2] = new WalkerLegSpec(new Vector3(+1.4800f, -2.3875f, -1.90f), new Vector2(+2.483f, -3.479f), 1.5819f, 1.8711f, 0f, 0.4225f, +1f, true);
            legs[3] = new WalkerLegSpec(new Vector3(-1.4800f, -2.3875f, -1.90f), new Vector2(-2.483f, -3.479f), 1.5819f, 1.8711f, 0f, 0.4225f, +1f, true);
            return new WalkerGeometrySpec("manticore", 4, false, true, 3.2500f, 3.28f, 0.45f, 0.55f, 0.78f, 2.25f, legs);
        }

        private static WalkerGeometrySpec BuildBastion()
        {
            var legs = new LegArray4<WalkerLegSpec>();
            legs[0] = new WalkerLegSpec(new Vector3(+4.2040f, -1.2643f, +4.2453f), new Vector2(+4.359f, +5.264f), 1.8041f, 1.2676f, 0f, 0.8855f, +1f, false);
            legs[1] = new WalkerLegSpec(new Vector3(-4.2040f, -1.2643f, +4.2453f), new Vector2(-4.359f, +5.264f), 1.8041f, 1.2676f, 0f, 0.8855f, +1f, false);
            legs[2] = new WalkerLegSpec(new Vector3(+3.6871f, -0.1774f, -4.2453f), new Vector2(+5.033f, -6.736f), 4.4637f, 0.9009f, 0f, 0.7259f, -1f, false);
            legs[3] = new WalkerLegSpec(new Vector3(-3.6871f, -0.1774f, -4.2453f), new Vector2(-5.033f, -6.736f), 4.4637f, 0.9009f, 0f, 0.7259f, -1f, false);
            return new WalkerGeometrySpec("bastion", 4, false, false, 4.8125f, 4.84f, 0.85f, 1.10f, 0.94f, 2.95f, legs);
        }
    }

    public struct WalkerJointActuator
    {
        public WalkerLegAngles Theta;
        public WalkerLegAngles Omega;
        public float RecoilHipImpulse;
        public float RecoilKneeImpulse;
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
        public bool IsAirborne;
        public bool WasAirborne;
        public float MaxFootSlipM;
        public Vector3 LastTotalForce;
        public Vector3 LastTotalTorque;
        public LegArray4<bool> Planted;
        public LegArray4<Vector3> FootSole;
        public LegArray4<Vector3> SwingStartSole;
        public LegArray4<Vector3> SwingTargetSole;
        public LegArray4<Vector3> FootNormal;
        public LegArray4<Vector3> SwingStartNormal;
        public LegArray4<Vector3> SwingTargetNormal;
        public LegArray4<float> LastGrfY;
        public LegArray4<WalkerJointActuator> Actuators;
        public WalkerVisualSnapshot PrevSnap;
        public WalkerVisualSnapshot CurrSnap;
    }

    public sealed class WalkerState
    {
        public const float ArenaGravity = 20f;
        public const float FootFriction = 1.10f;

        public WalkerGeometrySpec Geom { get; private set; }
        public float GeomScale { get; private set; }
        public bool Initialized { get; private set; }

        public int StanceGroup;
        public float SwingTime;
        public float SwingPhase;
        public float SimTime;
        public bool IsAirborne;
        public bool WasAirborne;
        public float MaxFootSlipM;
        public Vector3 LastTotalForce;
        public Vector3 LastTotalTorque;

        public LegArray4<bool> Planted;
        public LegArray4<Vector3> FootSole;
        public LegArray4<Vector3> SwingStartSole;
        public LegArray4<Vector3> SwingTargetSole;
        public LegArray4<Vector3> FootNormal;
        public LegArray4<Vector3> SwingStartNormal;
        public LegArray4<Vector3> SwingTargetNormal;
        public LegArray4<float> LastGrfY;
        public LegArray4<WalkerJointActuator> Actuators;

        public WalkerVisualSnapshot PrevSnap;
        public WalkerVisualSnapshot CurrSnap;

        public WalkerState(ChassisSpec spec)
        {
            Geom = WalkerGeometrySpec.GetForChassis(spec.Id);
            GeomScale = Geom.ModelHalfHeight > 1e-4f ? spec.HalfHeight / Geom.ModelHalfHeight : 1f;
        }

        public void InitializePose(Vector3 comPos, Quaternion qBody, float mass, TerrainField terrain)
        {
            int n = Geom.LegCount;
            StanceGroup = 0;
            SwingTime = 0f;
            SwingPhase = 0f;
            SimTime = 0f;
            bool anyCanReach = false;
            for (int i = 0; i < n; i++)
            {
                Vector3 hipW = comPos + Vector3.Transform(Geom.Legs[i].HipInCom * GeomScale, qBody);
                float gUnder = terrain.SampleHeight(hipW.X, hipW.Z);
                float minAnkle = hipW.Y - (gUnder + Geom.Legs[i].AnkleH * GeomScale);
                if (minAnkle <= Geom.Legs[i].MaxLegReach * GeomScale + 0.08f * GeomScale)
                {
                    anyCanReach = true;
                    break;
                }
            }
            IsAirborne = !anyCanReach;
            WasAirborne = IsAirborne;
            MaxFootSlipM = 0f;
            LastTotalForce = Vector3.Zero;
            LastTotalTorque = Vector3.Zero;

            for (int i = 0; i < n; i++)
            {
                Vector3 restLocal = new(Geom.Legs[i].RestFootXZ.X * GeomScale, 0f, Geom.Legs[i].RestFootXZ.Y * GeomScale);
                Vector3 worldPos = comPos + Vector3.Transform(restLocal, qBody);
                float gh = terrain.SampleHeight(worldPos.X, worldPos.Z);
                Vector3 fn = SampleTerrainNormal(terrain, worldPos.X, worldPos.Z);

                FootSole[i] = new Vector3(worldPos.X, gh, worldPos.Z);
                FootNormal[i] = fn;
                SwingStartSole[i] = FootSole[i];
                SwingTargetSole[i] = FootSole[i];
                SwingStartNormal[i] = fn;
                SwingTargetNormal[i] = fn;
                Planted[i] = true;
                LastGrfY[i] = (mass * ArenaGravity) / n;

                Vector3 hipWorld = comPos + Vector3.Transform(Geom.Legs[i].HipInCom * GeomScale, qBody);
                Vector3 sole = FootSole[i];
                if (WalkerLocomotion.ClampSoleToReach(hipWorld, Geom.Legs[i].AnkleH * GeomScale, Geom.Legs[i].MaxLegReach * GeomScale * 0.96f, terrain, ref sole, out Vector3 clampedN))
                {
                    fn = clampedN;
                    FootSole[i] = sole;
                    FootNormal[i] = fn;
                    SwingStartSole[i] = sole;
                    SwingTargetSole[i] = sole;
                    SwingStartNormal[i] = fn;
                    SwingTargetNormal[i] = fn;
                }
                Vector3 ankleWorld = FootSole[i] + fn * (Geom.Legs[i].AnkleH * GeomScale);
                WalkerLegAngles initAng = WalkerLocomotion.SolveLegTargetAngles(Geom, GeomScale, i, hipWorld, qBody, ankleWorld, fn, 0f);
                Actuators[i] = new WalkerJointActuator
                {
                    Theta = initAng,
                    Omega = default
                };
            }

            CurrSnap = BuildSnapshot(comPos, qBody, mass);
            PrevSnap = CurrSnap;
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
            IsAirborne = IsAirborne,
            WasAirborne = WasAirborne,
            MaxFootSlipM = MaxFootSlipM,
            LastTotalForce = LastTotalForce,
            LastTotalTorque = LastTotalTorque,
            Planted = Planted,
            FootSole = FootSole,
            SwingStartSole = SwingStartSole,
            SwingTargetSole = SwingTargetSole,
            FootNormal = FootNormal,
            SwingStartNormal = SwingStartNormal,
            SwingTargetNormal = SwingTargetNormal,
            LastGrfY = LastGrfY,
            Actuators = Actuators,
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
            IsAirborne = cp.IsAirborne;
            WasAirborne = cp.WasAirborne;
            MaxFootSlipM = cp.MaxFootSlipM;
            LastTotalForce = cp.LastTotalForce;
            LastTotalTorque = cp.LastTotalTorque;
            Planted = cp.Planted;
            FootSole = cp.FootSole;
            SwingStartSole = cp.SwingStartSole;
            SwingTargetSole = cp.SwingTargetSole;
            FootNormal = cp.FootNormal;
            SwingStartNormal = cp.SwingStartNormal;
            SwingTargetNormal = cp.SwingTargetNormal;
            LastGrfY = cp.LastGrfY;
            Actuators = cp.Actuators;
            PrevSnap = cp.PrevSnap;
            CurrSnap = cp.CurrSnap;
        }

        public void SyncBodyPoseOnly(Vector3 comPos, Quaternion qBody, float mass)
        {
            CurrSnap.ComPos = comPos;
            CurrSnap.ComRot = qBody;
            float denom = MathF.Max(1f, 0.5f * mass * ArenaGravity);
            for (int i = 0; i < Geom.LegCount; i++)
            {
                CurrSnap.LoadG[i] = LastGrfY[i] / denom;
            }
        }

        public void AddRecoilImpulse(Vector3 shotDirWorld, Quaternion qBody, float weaponDamage)
        {
            if (!Initialized)
            {
                return;
            }
            Vector3 shotLocal = Vector3.Transform(shotDirWorld, Quaternion.Conjugate(qBody));
            float dirSign = shotLocal.Z >= -0.2f ? 1f : -1f;
            float mag = Math.Clamp(weaponDamage / 55f, 0.12f, 1.35f) * dirSign;

            int n = Geom.LegCount;
            for (int i = 0; i < n; i++)
            {
                float weight = Planted[i] ? 1.0f : 0.25f;
                ref var act = ref Actuators[i];
                act.RecoilHipImpulse -= 0.85f * mag * weight;
                act.RecoilKneeImpulse += 1.25f * mag * weight;
            }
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
                ComRot = qBody
            };

            float denom = MathF.Max(1f, 0.5f * mass * ArenaGravity);
            for (int i = 0; i < Geom.LegCount; i++)
            {
                snap.LegAngles[i] = Actuators[i].Theta;
                snap.FootNormal[i] = FootNormal[i];
                snap.LoadG[i] = LastGrfY[i] / denom;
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

    public static class WalkerLocomotion
    {
        private const float Gravity = WalkerState.ArenaGravity;
        private const float Mu = WalkerState.FootFriction;

        public static float GetRideHeight(ChassisSpec spec)
        {
            var geom = WalkerGeometrySpec.GetForChassis(spec.Id);
            float scale = geom.ModelHalfHeight > 1e-4f ? spec.HalfHeight / geom.ModelHalfHeight : 1f;
            return geom.ModelRideHeight * scale;
        }

        internal static Vector3 ComputeHullSlopeNormal(
            TerrainField terrain,
            float x,
            float z,
            Vector3 fwd,
            Vector3 right,
            float halfW,
            float halfL,
            Vector3 centerNormal,
            out float planeCenterY)
        {
            float w = MathF.Max(1.0f, halfW * 0.90f);
            float l = MathF.Max(1.0f, halfL * 0.90f);

            float flX = x - right.X * w + fwd.X * l, flZ = z - right.Z * w + fwd.Z * l;
            float frX = x + right.X * w + fwd.X * l, frZ = z + right.Z * w + fwd.Z * l;
            float rlX = x - right.X * w - fwd.X * l, rlZ = z - right.Z * w - fwd.Z * l;
            float rrX = x + right.X * w - fwd.X * l, rrZ = z + right.Z * w - fwd.Z * l;

            float hCenter = terrain.SampleHeight(x, z);
            if (terrain.SampleNormal(flX, flZ).Ny < 0.58f ||
                terrain.SampleNormal(frX, frZ).Ny < 0.58f ||
                terrain.SampleNormal(rlX, rlZ).Ny < 0.58f ||
                terrain.SampleNormal(rrX, rrZ).Ny < 0.58f)
            {
                planeCenterY = hCenter;
                return centerNormal.Y >= 0.78f ? centerNormal : Vector3.UnitY;
            }

            float hFL = terrain.SampleHeight(flX, flZ);
            float hFR = terrain.SampleHeight(frX, frZ);
            float hRL = terrain.SampleHeight(rlX, rlZ);
            float hRR = terrain.SampleHeight(rrX, rrZ);
            planeCenterY = 0.25f * (hFL + hFR + hRL + hRR);

            float gf = ((hFR + hFL) - (hRR + hRL)) / (4f * l);
            float gr = ((hFR + hRR) - (hFL + hRL)) / (4f * w);
            Vector3 nPlane = Vector3.Normalize(Vector3.UnitY - fwd * gf - right * gr);
            if (nPlane.Y < 0.75f)
            {
                return centerNormal.Y >= 0.78f ? centerNormal : Vector3.UnitY;
            }
            return centerNormal.Y >= 0.78f
                ? Vector3.Normalize(centerNormal * 0.30f + nPlane * 0.70f)
                : nPlane;
        }

        internal static Quaternion AlignUpToSlope(Quaternion yawQuat, Vector3 slopeNormal, float alignFraction, float maxTiltRad)
        {
            Vector3 fwd = Vector3.Transform(Vector3.UnitZ, yawQuat);
            fwd.Y = 0f;
            fwd = fwd.LengthSquared() > 1e-5f ? Vector3.Normalize(fwd) : Vector3.UnitZ;
            Vector3 right = Vector3.Cross(fwd, Vector3.UnitY);

            float slopePitch = MathF.Asin(Math.Clamp(Vector3.Dot(fwd, slopeNormal), -0.45f, 0.45f)) * alignFraction;
            float slopeRoll = MathF.Asin(Math.Clamp(Vector3.Dot(right, slopeNormal), -0.40f, 0.40f)) * alignFraction;
            Vector3 desUp = Vector3.Normalize(Vector3.UnitY + fwd * MathF.Sin(slopePitch) + right * MathF.Sin(slopeRoll));
            if (MathF.Acos(Math.Clamp(desUp.Y, -1f, 1f)) > maxTiltRad)
            {
                Vector3 h = new(desUp.X, 0f, desUp.Z);
                float hLen = h.Length();
                desUp = hLen > 1e-4f
                    ? Vector3.UnitY * MathF.Cos(maxTiltRad) + (h / hLen) * MathF.Sin(maxTiltRad)
                    : Vector3.UnitY;
            }
            Vector3 axis = Vector3.Cross(Vector3.UnitY, desUp);
            float axisLen = axis.Length();
            if (axisLen <= 1e-5f)
            {
                return yawQuat;
            }
            float ang = MathF.Acos(Math.Clamp(desUp.Y, -1f, 1f));
            return Quaternion.Normalize(Quaternion.CreateFromAxisAngle(axis / axisLen, ang) * yawQuat);
        }

        public static void StepWalker(
            WalkerState ws,
            ChassisGrid grid,
            TerrainField terrain,
            Box3DSoaView view,
            int lane,
            float mass,
            Vector3 comPos,
            Quaternion qBody,
            Vector3 vel,
            Vector3 angVel,
            Vector3 desiredHorizVel,
            float targetYawVel,
            bool brakeCmd,
            float dt)
        {
            if (!ws.Initialized)
            {
                ws.InitializePose(comPos, qBody, mass, terrain);
            }

            var geom = ws.Geom;
            float scale = ws.GeomScale;
            int n = geom.LegCount;
            ws.SimTime += dt;

            Span<float> legIntegrities = stackalloc float[4];
            grid.GetLegIntegrities(legIntegrities);
            float avgIntegrity = 0f;
            bool anyLegSeverelyCrippled = false;
            for (int i = 0; i < n; i++)
            {
                float integ = Math.Clamp(legIntegrities[i], 0.25f, 1f);
                legIntegrities[i] = integ;
                avgIntegrity += integ;
                if (integ < 0.5f)
                {
                    anyLegSeverelyCrippled = true;
                }
            }
            avgIntegrity /= n;

            float desiredSpeed = MathF.Sqrt(desiredHorizVel.X * desiredHorizVel.X + desiredHorizVel.Z * desiredHorizVel.Z);
            float horizSpeed = MathF.Sqrt(vel.X * vel.X + vel.Z * vel.Z);
            float baseRideHeight = geom.ModelRideHeight * scale;
            float physHalfH = geom.ModelHalfHeight * scale * (n == 4 ? 0.62f : 0.72f);
            float comGroundY = terrain.SampleHeight(comPos.X, comPos.Z);
            Vector3 terrainNormal = WalkerState.SampleTerrainNormal(terrain, comPos.X, comPos.Z);
            float crouchSpeedRatio = n == 4
                ? Math.Clamp(horizSpeed / MathF.Max(6f, grid.Spec.MaxSpeed), 0f, 1f)
                : Math.Clamp(MathF.Max(horizSpeed, desiredSpeed) / MathF.Max(6f, grid.Spec.MaxSpeed * 0.40f), 0f, 1f);
            float restCrouchFrac = n == 4 ? 0f : 0.045f;
            float sprintCrouchFrac = n == 4 ? 0.05f : 0.095f;
            float crouchFrac = restCrouchFrac + (sprintCrouchFrac - restCrouchFrac) * crouchSpeedRatio;
            float crouchDrop = geom.ModelHalfHeight * scale * crouchFrac;
            float minSafeRide = physHalfH + 0.45f * scale;
            float rideHeight = MathF.Max(minSafeRide, baseRideHeight - crouchDrop);
            Vector3 fwd = Vector3.Transform(Vector3.UnitZ, qBody);
            fwd.Y = 0f;
            fwd = fwd.LengthSquared() > 1e-5f ? Vector3.Normalize(fwd) : Vector3.UnitZ;
            Vector3 right = Vector3.Cross(fwd, Vector3.UnitY);
            Vector3 up = Vector3.Transform(Vector3.UnitY, qBody);

            Span<Vector3> hipWorld = stackalloc Vector3[4];
            for (int i = 0; i < n; i++)
            {
                hipWorld[i] = comPos + Vector3.Transform(geom.Legs[i].HipInCom * scale, qBody);
            }

            // Determine airborne state before gait step so floating mechs don't drag feet on the ground
            bool anyLegCanReachGround = false;
            for (int i = 0; i < n; i++)
            {
                float maxReach = geom.Legs[i].MaxLegReach * scale;
                float reachTol = ws.IsAirborne ? -0.04f * maxReach : 0.45f * scale;
                float gUnderHip = terrain.SampleHeight(hipWorld[i].X, hipWorld[i].Z);
                float minAnkleDist = hipWorld[i].Y - (gUnderHip + geom.Legs[i].AnkleH * scale);
                if (minAnkleDist <= maxReach + reachTol)
                {
                    anyLegCanReachGround = true;
                    break;
                }
            }
            ws.WasAirborne = ws.IsAirborne;
            ws.IsAirborne = !anyLegCanReachGround;

            // Landing transition: snap all feet to ground cleanly once on touchdown from air
            if (ws.WasAirborne && !ws.IsAirborne)
            {
                for (int i = 0; i < n; i++)
                {
                    float fx = ws.FootSole[i].X;
                    float fz = ws.FootSole[i].Z;
                    ws.FootSole[i] = new Vector3(fx, terrain.SampleHeight(fx, fz), fz);
                    ws.FootNormal[i] = WalkerState.SampleTerrainNormal(terrain, fx, fz);
                    ws.SwingStartSole[i] = ws.FootSole[i];
                    ws.SwingStartNormal[i] = ws.FootNormal[i];
                    ws.SwingTargetSole[i] = ws.FootSole[i];
                    ws.SwingTargetNormal[i] = ws.FootNormal[i];
                    ws.Planted[i] = true;
                }
                ws.SwingTime = 0f;
                ws.SwingPhase = 0f;
            }

            bool idleCmd = desiredSpeed < 0.10f && MathF.Abs(targetYawVel) < 0.05f;
            bool stepping = !ws.IsAirborne &&
                            (!idleCmd || horizSpeed >= 0.25f || MathF.Abs(angVel.Y) >= 0.10f);

            float overlap = n == 4
                ? (anyLegSeverelyCrippled ? 0.28f : 0.12f)
                : (anyLegSeverelyCrippled ? 0.12f : 0.06f);

            bool anySwinging = false;
            for (int i = 0; i < n; i++)
            {
                if (!ws.Planted[i])
                {
                    anySwinging = true;
                    break;
                }
            }

            // 4B: Gait & Capture-Point Planner (Bug 1, 2, 3 fixed)
            float swingToePitch = 0f;
            if (ws.IsAirborne)
            {
                // Dangle feet cleanly below hips when airborne
                for (int i = 0; i < n; i++)
                {
                    ws.Planted[i] = false;
                    Vector3 restLocal = new(geom.Legs[i].RestFootXZ.X * scale, 0f, geom.Legs[i].RestFootXZ.Y * scale);
                    Vector3 nominal = comPos + Vector3.Transform(restLocal, qBody);
                    float targetAnkleY = hipWorld[i].Y - (geom.Legs[i].MaxLegReach * 0.88f) * scale;
                    float targetSoleY = MathF.Max(terrain.SampleHeight(nominal.X, nominal.Z), targetAnkleY - geom.Legs[i].AnkleH * scale);
                    ws.FootSole[i] = Vector3.Lerp(ws.FootSole[i], new Vector3(nominal.X, targetSoleY, nominal.Z), Math.Clamp(dt * 8f, 0f, 1f));
                    ws.FootNormal[i] = Vector3.Normalize(Vector3.Lerp(ws.FootNormal[i], up, Math.Clamp(dt * 6f, 0f, 1f)));
                }
                ws.SwingTime = 0f;
                ws.SwingPhase = 0f;
            }
            else if (!stepping && !anySwinging)
            {
                for (int i = 0; i < n; i++)
                {
                    ws.Planted[i] = true;
                }
                ws.SwingTime = 0f;
                ws.SwingPhase = 0f;
            }
            else
            {
                float hScale = MathF.Max(0.35f, geom.ModelHalfHeight * scale / 3.1456f);
                float baseDur = Math.Clamp(0.46f * MathF.Sqrt(hScale), 0.26f, 0.68f);
                float minDur = Math.Clamp((n == 4 ? 0.215f : 0.22f) * MathF.Sqrt(hScale), 0.14f, n == 4 ? 0.240f : 0.36f);
                float speedScale = Math.Clamp(horizSpeed / MathF.Max(6f, grid.Spec.MaxSpeed), 0f, 1f);
                float latDisturb = MathF.Abs((vel.X - desiredHorizVel.X) * right.X + (vel.Z - desiredHorizVel.Z) * right.Z);
                float effectiveDur = baseDur * (1f - 0.30f * speedScale);

                // Bound step duration across all legs so stance travel stays inside physical horizontal leg reach at speed
                float speedForDur = MathF.Max(horizSpeed, desiredSpeed * 0.75f);
                if (speedForDur > 1.0f)
                {
                    for (int i = 0; i < n; i++)
                    {
                        float actualDy = hipWorld[i].Y - (terrain.SampleHeight(hipWorld[i].X, hipWorld[i].Z) + geom.Legs[i].AnkleH * scale);
                        float nominalDy = MathF.Max(0.25f * scale, MathF.Max(actualDy, rideHeight + geom.Legs[i].HipInCom.Y * scale - geom.Legs[i].AnkleH * scale));
                        float availReach = geom.Legs[i].MaxLegReach * scale;
                        float maxHorizStride = MathF.Sqrt(MathF.Max(0.25f * scale * scale, availReach * availReach - nominalDy * nominalDy));
                        effectiveDur = MathF.Min(effectiveDur, (0.88f * maxHorizStride) / speedForDur);
                    }
                }
                if (latDisturb > 1.1f)
                {
                    effectiveDur = MathF.Min(effectiveDur, 0.20f);
                }
                effectiveDur = Math.Clamp(effectiveDur, minDur, 0.68f);

                ws.SwingTime += dt;
                ws.SwingPhase += dt / MathF.Max(minDur, effectiveDur);
                float u = ws.SwingPhase;

                // Bug 1 Fix: On u >= 1.0f, plant swinging group, flip _stanceGroup, IMMEDIATELY reset _swingTime = 0 & u = 0,
                // snapshot _swingStartSole/_swingStartNormal for the new swinging group, and NEVER evaluate swing with stale u >= 1!
                if (u >= 1.0f)
                {
                    for (int i = 0; i < n; i++)
                    {
                        if (!IsInGroup(n, i, ws.StanceGroup))
                        {
                            float tx = ws.SwingTargetSole[i].X;
                            float tz = ws.SwingTargetSole[i].Z;
                            Vector3 tn = WalkerState.SampleTerrainNormal(terrain, tx, tz);
                            ws.FootSole[i] = new Vector3(tx, terrain.SampleHeight(tx, tz), tz);
                            ws.FootNormal[i] = tn;
                            ws.Planted[i] = true;
                        }
                    }

                    ws.StanceGroup = 1 - ws.StanceGroup;
                    ws.SwingTime = 0f;
                    ws.SwingPhase = 0f;
                    u = 0f;

                    if (stepping)
                    {
                        for (int i = 0; i < n; i++)
                        {
                            if (!IsInGroup(n, i, ws.StanceGroup))
                            {
                                ws.SwingStartSole[i] = ws.FootSole[i];
                                ws.SwingStartNormal[i] = ws.FootNormal[i];
                                ws.SwingTargetSole[i] = ws.FootSole[i];
                                ws.SwingTargetNormal[i] = ws.FootNormal[i];
                                ws.Planted[i] = true; // Double-support overlap at u = 0 < overlap
                            }
                            else
                            {
                                ws.Planted[i] = true;
                            }
                        }
                    }
                    else
                    {
                        for (int i = 0; i < n; i++)
                        {
                            ws.Planted[i] = true;
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < n; i++)
                    {
                        if (IsInGroup(n, i, ws.StanceGroup))
                        {
                            ws.Planted[i] = true;
                        }
                        else
                        {
                            bool shouldPlantOverlap = ws.Planted[i] && u < overlap;
                            if (ws.Planted[i] && !shouldPlantOverlap)
                            {
                                // Liftoff transition at u >= overlap: snapshot start pose cleanly
                                ws.SwingStartSole[i] = ws.FootSole[i];
                                ws.SwingStartNormal[i] = ws.FootNormal[i];
                            }
                            ws.Planted[i] = shouldPlantOverlap;
                        }
                    }
                }

                // Update Capture-Point target & smooth C1 trajectory for non-planted swing feet
                float omega0 = MathF.Sqrt(Gravity / MathF.Max(0.5f, rideHeight));
                float kCapture = 0.22f / omega0;
                float uSwing = u >= overlap ? Math.Clamp((u - overlap) / MathF.Max(0.05f, 1f - overlap), 0f, 1f) : 0f;
                float s = uSwing * uSwing * (3f - 2f * uSwing);
                float env = MathF.Sin(MathF.PI * uSwing);
                swingToePitch = 0.20f * MathF.Sin(MathF.Tau * uSwing);

                for (int i = 0; i < n; i++)
                {
                    if (ws.Planted[i])
                    {
                        continue;
                    }

                    Vector3 rHip = hipWorld[i] - comPos;
                    Vector3 vHip = vel + Vector3.Cross(angVel, rHip);
                    Vector3 vHipDes = desiredHorizVel + Vector3.Cross(new Vector3(0f, targetYawVel, 0f), rHip);

                    Vector2 vH = new(vHip.X, vHip.Z);
                    Vector2 vHDes = new(vHipDes.X, vHipDes.Z);
                    Vector2 vErr = vH - vHDes;
                    float vHDesLen = vHDes.Length();
                    bool accelFromRest = false;
                    Vector2 dirDes = Vector2.Zero;
                    if (vHDesLen > 0.3f)
                    {
                        dirDes = vHDes / vHDesLen;
                        float vAlong = Vector2.Dot(vH, dirDes);
                        if (vAlong < vHDesLen)
                        {
                            // Accelerating up to target speed: avoid pulling swing target behind hip
                            float alongErr = Vector2.Dot(vErr, dirDes);
                            if (alongErr < 0f)
                            {
                                vErr -= dirDes * alongErr;
                            }
                        }
                        accelFromRest = vAlong < vHDesLen * 0.5f;
                    }
                    Vector2 stepOffset = vH * (effectiveDur * 0.56f) + vErr * kCapture;
                    if (accelFromRest)
                    {
                        stepOffset += vHDes * (0.36f * effectiveDur);
                        float alongStep = Vector2.Dot(stepOffset, dirDes);
                        if (alongStep < 0f)
                        {
                            stepOffset -= dirDes * alongStep;
                        }
                    }

                    Vector3 restLocal = new(geom.Legs[i].RestFootXZ.X * scale, 0f, geom.Legs[i].RestFootXZ.Y * scale);
                    if (n == 2 && desiredSpeed > 0.5f)
                    {
                        restLocal.X *= 0.85f;
                    }
                    else if (n == 4 && desiredSpeed > 0.5f)
                    {
                        // Center splayed quadruped swing target modestly toward hip socket during locomotion
                        float centerT = 0.55f * Math.Clamp(MathF.Max(horizSpeed, desiredSpeed * 0.6f) / MathF.Max(6f, grid.Spec.MaxSpeed), 0f, 1f);
                        restLocal.X += (geom.Legs[i].HipInCom.X * scale - restLocal.X) * centerT;
                        restLocal.Z += (geom.Legs[i].HipInCom.Z * scale - restLocal.Z) * centerT;
                    }
                    Vector3 nominal = comPos + Vector3.Transform(restLocal, qBody);

                    float maxStep = geom.MaxStepRadius * scale * (1f - 0.25f * (1f - legIntegrities[i]));
                    if (stepOffset.Length() > maxStep)
                    {
                        stepOffset = Vector2.Normalize(stepOffset) * maxStep;
                    }

                    float tx = nominal.X + stepOffset.X;
                    float tz = nominal.Z + stepOffset.Y;

                    // Prevent biped feet from crossing the sagittal midline
                    if (n == 2)
                    {
                        float minLat = 0.22f * scale;
                        float latFromCom = (tx - comPos.X) * right.X + (tz - comPos.Z) * right.Z;
                        // +X is Left (leg 0), -X is Right (leg 1); note right = Cross(fwd, UnitY) = -X in right-handed frame!
                        // Wait: Cross(UnitZ, UnitY) = (-1, 0, 0) = -X (Right)! So Left is negative dot with `right`, Right is positive dot with `right`!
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

                    // Keep swing target inside physical leg reach around hipWorld on terrain
                    Vector3 tgtSole = new(tx, terrain.SampleHeight(tx, tz), tz);
                    if (ClampSoleToReach(hipWorld[i], geom.Legs[i].AnkleH * scale, geom.Legs[i].MaxLegReach * scale * 0.985f, terrain, ref tgtSole, out Vector3 tgtNorm))
                    {
                        ws.SwingTargetSole[i] = tgtSole;
                        ws.SwingTargetNormal[i] = tgtNorm;
                    }
                    else
                    {
                        ws.SwingTargetSole[i] = tgtSole;
                        ws.SwingTargetNormal[i] = WalkerState.SampleTerrainNormal(terrain, tgtSole.X, tgtSole.Z);
                    }

                    // Bug 3 Fix: C1 clearance envelope (env == 0 at uSwing == 0 and uSwing == 1)
                    float sx = ws.SwingStartSole[i].X + (ws.SwingTargetSole[i].X - ws.SwingStartSole[i].X) * s;
                    float sz = ws.SwingStartSole[i].Z + (ws.SwingTargetSole[i].Z - ws.SwingStartSole[i].Z) * s;
                    float syBase = ws.SwingStartSole[i].Y + (ws.SwingTargetSole[i].Y - ws.SwingStartSole[i].Y) * s;
                    float arcLift = geom.SwingArcHeight * scale * env;
                    float groundUnder = terrain.SampleHeight(sx, sz);
                    float minGround = groundUnder + 0.05f * scale * env;
                    ws.FootSole[i] = new Vector3(sx, MathF.Max(syBase + arcLift, minGround), sz);

                    // Bug 2 Fix: smooth normal blend (zero 14-deg ankle snap)
                    Vector3 nBlend = Vector3.Lerp(ws.SwingStartNormal[i], ws.SwingTargetNormal[i], s);
                    ws.FootNormal[i] = nBlend.LengthSquared() > 1e-6f ? Vector3.Normalize(nBlend) : Vector3.UnitY;
                }
            }

            // Clamp planted feet to MaxLegReach * geomScale (genuine terrain drag if dragged past reach)
            if (!ws.IsAirborne)
            {
                for (int i = 0; i < n; i++)
                {
                    if (!ws.Planted[i])
                    {
                        continue;
                    }
                    float maxReach = geom.Legs[i].MaxLegReach * scale;
                    Vector3 oldSole = ws.FootSole[i];
                    Vector3 clampedSole = oldSole;
                    if (ClampSoleToReach(hipWorld[i], geom.Legs[i].AnkleH * scale, maxReach, terrain, ref clampedSole, out Vector3 clampedN))
                    {
                        ws.FootSole[i] = clampedSole;
                        ws.FootNormal[i] = clampedN;
                        float drag = MathF.Sqrt((clampedSole.X - oldSole.X) * (clampedSole.X - oldSole.X) +
                                                (clampedSole.Z - oldSole.Z) * (clampedSole.Z - oldSole.Z));
                        if (drag > ws.MaxFootSlipM)
                        {
                            ws.MaxFootSlipM = drag;
                        }
                    }
                }
            }

            // 4C: Pure Newtonian Centroidal GRF Wrench (ZERO magic hull springs or righting torques!)
            float rawTerrainRateY = -(terrainNormal.X * vel.X + terrainNormal.Z * vel.Z) / MathF.Max(0.35f, terrainNormal.Y);
            float terrainRateY = Math.Clamp(rawTerrainRateY, -12f, 11f);
            float plantedYSum = 0f;
            int plantedYCount = 0;
            float uphillFootGroundY = comGroundY;
            for (int i = 0; i < n; i++)
            {
                if (ws.Planted[i])
                {
                    plantedYSum += ws.FootSole[i].Y;
                    plantedYCount++;
                    Vector3 footNorm = WalkerState.SampleTerrainNormal(terrain, ws.FootSole[i].X, ws.FootSole[i].Z);
                    if (footNorm.Y >= 0.70f && ws.FootSole[i].Y > uphillFootGroundY)
                    {
                        uphillFootGroundY = ws.FootSole[i].Y;
                    }
                }
            }
            float supportGroundY = plantedYCount > 0
                ? Math.Clamp(plantedYSum / plantedYCount, comGroundY - 0.03f * scale, comGroundY + 0.18f * scale)
                : comGroundY;
            // Track rising traversable slopes (aheadNormal.Y >= 0.70) from planted uphill feet and forward probe ONLY during active movement
            float effectiveGroundY = MathF.Max(supportGroundY, comGroundY);
            float maxSpd = MathF.Max(4f, grid.Spec.MaxSpeed);
            bool activeMove = horizSpeed > 1.5f || desiredSpeed > 0.05f * maxSpd;
            float hullPlaneCenterY = comGroundY;
            Vector3 hullSlopeNormal = n == 4
                ? ComputeHullSlopeNormal(terrain, comPos.X, comPos.Z, fwd, right, view.Size0[lane], view.Size2[lane], terrainNormal, out hullPlaneCenterY)
                : terrainNormal;
            if (activeMove)
            {
                float slopeGroundY = uphillFootGroundY;
                if (n == 4 && hullPlaneCenterY > slopeGroundY)
                {
                    slopeGroundY = hullPlaneCenterY;
                }
                Vector2 probeVec = horizSpeed > 1.0f
                    ? new Vector2(vel.X / horizSpeed, vel.Z / horizSpeed)
                    : new Vector2(desiredHorizVel.X / desiredSpeed, desiredHorizVel.Z / desiredSpeed);
                float leadDist = Math.Clamp(MathF.Max(horizSpeed * 0.08f, view.Size2[lane] * 0.65f), 1.5f, 5.5f);
                float ax = comPos.X + probeVec.X * leadDist;
                float az = comPos.Z + probeVec.Y * leadDist;
                Vector3 aheadNorm = WalkerState.SampleTerrainNormal(terrain, ax, az);
                if (aheadNorm.Y >= 0.70f)
                {
                    float aheadH = terrain.SampleHeight(ax, az);
                    if (aheadH > slopeGroundY)
                    {
                        slopeGroundY = aheadH;
                    }
                }
                if (slopeGroundY > comGroundY)
                {
                    float maxLift = n == 4 ? 0.35f * scale : 0.90f * scale;
                    float liftFrac = n == 4 ? 0.40f : 0.50f;
                    float climbLift = MathF.Min(maxLift, (slopeGroundY - comGroundY) * liftFrac);
                    effectiveGroundY = MathF.Max(effectiveGroundY, comGroundY + climbLift);
                }
                if (n == 2 && view.Size2[lane] > 2.4f && terrainNormal.Y >= 0.78f)
                {
                    float frontX = comPos.X + fwd.X * view.Size2[lane];
                    float frontZ = comPos.Z + fwd.Z * view.Size2[lane];
                    if (WalkerState.SampleTerrainNormal(terrain, frontX, frontZ).Y >= 0.78f)
                    {
                        float frontH = terrain.SampleHeight(frontX, frontZ);
                        Vector3 frontCornerRel = fwd * view.Size2[lane] - up * view.Size1[lane];
                        float neededGroundY = (frontH + 0.18f * scale - frontCornerRel.Y) - rideHeight;
                        if (neededGroundY > effectiveGroundY)
                        {
                            effectiveGroundY = MathF.Min(comGroundY + 1.15f * scale, neededGroundY);
                        }
                    }
                }
                else if (n == 4 && view.Size2[lane] > 2.4f && terrainNormal.Y >= 0.78f)
                {
                    float fz = view.Size2[lane] * 0.98f;
                    float fw = view.Size0[lane] * 0.95f;
                    for (int ci = -1; ci <= 1; ci++)
                    {
                        float sx = fw * ci;
                        float cx = comPos.X + right.X * sx + fwd.X * fz;
                        float cz = comPos.Z + right.Z * sx + fwd.Z * fz;
                        if (WalkerState.SampleTerrainNormal(terrain, cx, cz).Y >= 0.58f)
                        {
                            float ch = terrain.SampleHeight(cx, cz);
                            Vector3 cornerRel = right * sx + fwd * fz - up * view.Size1[lane];
                            float neededGroundY = (ch + 0.22f * scale - cornerRel.Y) - rideHeight;
                            if (neededGroundY > effectiveGroundY)
                            {
                                effectiveGroundY = MathF.Min(comGroundY + 1.15f * scale, neededGroundY);
                            }
                        }
                    }
                }
            }
            float targetY = effectiveGroundY + rideHeight;
            if (!activeMove && !ws.IsAirborne)
            {
                float maxLegComY = float.PositiveInfinity;
                for (int i = 0; i < n; i++)
                {
                    if (!ws.Planted[i])
                    {
                        continue;
                    }
                    Vector3 ankle = ws.FootSole[i] + ws.FootNormal[i] * (geom.Legs[i].AnkleH * scale);
                    Vector3 hipOff = Vector3.Transform(geom.Legs[i].HipInCom * scale, qBody);
                    float dx = (comPos.X + hipOff.X) - ankle.X;
                    float dz = (comPos.Z + hipOff.Z) - ankle.Z;
                    float horizSq = dx * dx + dz * dz;
                    float maxReach = geom.Legs[i].MaxLegReach * scale * 0.99f;
                    float remSq = MathF.Max(0f, maxReach * maxReach - horizSq);
                    float maxComY = ankle.Y - hipOff.Y + MathF.Sqrt(remSq);
                    if (maxComY < maxLegComY)
                    {
                        maxLegComY = maxComY;
                    }
                }
                if (!float.IsPositiveInfinity(maxLegComY))
                {
                    float minIdleRide = geom.ModelHalfHeight * scale * (n == 4 ? 0.72f : 0.80f);
                    targetY = MathF.Min(targetY, MathF.Max(comGroundY + minIdleRide, maxLegComY));
                }
            }

            float fyDes = MathF.Max(0f,
                mass * Gravity +
                mass * 48f * (targetY - comPos.Y) +
                mass * 10.5f * (terrainRateY - vel.Y));
            float penThresh = MathF.Min(view.Size1[lane], geom.ModelHalfHeight * scale * 0.72f);
            float hullBottomPen = (comGroundY + penThresh) - comPos.Y;
            float slopeMargin = activeMove ? 0.45f * scale : 0.02f * scale;
            if (!ws.IsAirborne && activeMove && terrainNormal.Y < 0.99f && terrainNormal.Y >= 0.70f && (vel.Y - terrainRateY) < (n == 4 ? 2.5f : 0.6f) && comPos.Y <= targetY + 0.65f * scale)
            {
                fyDes = MathF.Max(fyDes, mass * Gravity * 1.10f);
            }
            else if (!ws.IsAirborne && terrainNormal.Y < 0.975f && (vel.Y - terrainRateY) < 0.4f && comPos.Y <= targetY + slopeMargin)
            {
                fyDes = MathF.Max(fyDes, mass * Gravity);
            }

            Vector3 driveFwd = fwd - terrainNormal * Vector3.Dot(fwd, terrainNormal);
            driveFwd = driveFwd.LengthSquared() > 1e-5f ? Vector3.Normalize(driveFwd) : fwd;
            Vector3 driveRight = right - terrainNormal * Vector3.Dot(right, terrainNormal);
            driveRight = driveRight.LengthSquared() > 1e-5f ? Vector3.Normalize(driveRight) : right;

            // Steep-cliff strip (n.Y < 0.70 sustained ahead): prevent burrowing into vertical Mesa cliff walls without false braking on 1-pixel DEM creases
            Vector3 cliffNormal = terrainNormal;
            if (desiredSpeed > 0.1f)
            {
                Vector3 probeDir = Vector3.Normalize(new Vector3(desiredHorizVel.X, 0f, desiredHorizVel.Z));
                float baseProbe = MathF.Max(view.Size2[lane], geom.FootHalfL * scale) + 0.8f * scale;
                float lookProbe = baseProbe + 2.0f;
                foreach (float pd in new[] { baseProbe, lookProbe })
                {
                    Vector3 n1 = WalkerState.SampleTerrainNormal(terrain, comPos.X + probeDir.X * pd, comPos.Z + probeDir.Z * pd);
                    Vector3 n2 = WalkerState.SampleTerrainNormal(terrain, comPos.X + probeDir.X * (pd + 1.5f), comPos.Z + probeDir.Z * (pd + 1.5f));
                    Vector3 nAvg = n1 + n2;
                    Vector3 aheadN = nAvg.LengthSquared() > 1e-5f ? Vector3.Normalize(nAvg) : Vector3.UnitY;
                    if (aheadN.Y < cliffNormal.Y)
                    {
                        cliffNormal = aheadN;
                    }
                }
            }
            Vector3 effectiveDriveVel = desiredHorizVel;
            // Physical grade resistance: fast sprinters moderate uphill speed earlier (>22.3 deg) to avoid dune sky-launch, while 20 m/s siege walkers keep full climb torque up to 23.8 deg
            float speedFactor = Math.Clamp((desiredSpeed - 20f) / 6f, 0f, 1f);
            float gradeStartNy = 0.915f + 0.010f * speedFactor;
            float gradeFloor = 0.42f - 0.04f * speedFactor;
            if (terrainNormal.Y < gradeStartNy && terrainNormal.Y >= 0.70f && desiredSpeed > 0.1f)
            {
                Vector3 downhillHoriz = new(terrainNormal.X, 0f, terrainNormal.Z);
                float dhLen = downhillHoriz.Length();
                if (dhLen > 1e-4f)
                {
                    downhillHoriz /= dhLen;
                    float uphillComp = -Vector3.Dot(effectiveDriveVel, downhillHoriz);
                    if (uphillComp > 0f)
                    {
                        float gradeScale = Math.Clamp((terrainNormal.Y - 0.70f) / MathF.Max(0.05f, gradeStartNy - 0.70f), gradeFloor, 1.0f);
                        effectiveDriveVel += downhillHoriz * (uphillComp * (1f - gradeScale));
                    }
                }
            }
            Vector3 cliffHoriz = Vector3.Zero;
            bool onSteepCliff = cliffNormal.Y < 0.70f;
            if (onSteepCliff)
            {
                cliffHoriz = new Vector3(cliffNormal.X, 0f, cliffNormal.Z);
                if (cliffHoriz.LengthSquared() > 1e-4f)
                {
                    cliffHoriz = Vector3.Normalize(cliffHoriz);
                    float intoCliff = Vector3.Dot(effectiveDriveVel, cliffHoriz);
                    if (intoCliff < 0f)
                    {
                        effectiveDriveVel -= cliffHoriz * intoCliff;
                    }
                }
            }

            float thrust = grid.ComputeDriveThrust();
            float driveGain = MathF.Max(mass * 5.2f, (thrust / maxSpd) * 2.0f) * avgIntegrity;
            float latGain = mass * 8.5f * avgIntegrity;
            if (idleCmd)
            {
                float stopGain = mass * 30f * avgIntegrity;
                driveGain = MathF.Max(driveGain, stopGain);
                latGain = MathF.Max(latGain, stopGain);
            }
            Vector3 fwdFlat = new(driveFwd.X, 0f, driveFwd.Z);
            fwdFlat = fwdFlat.LengthSquared() > 1e-5f ? Vector3.Normalize(fwdFlat) : fwd;
            Vector3 rightFlat = new(driveRight.X, 0f, driveRight.Z);
            rightFlat = rightFlat.LengthSquared() > 1e-5f ? Vector3.Normalize(rightFlat) : right;

            float fwdVel = Vector3.Dot(vel, driveFwd);
            float fwdDes = Vector3.Dot(effectiveDriveVel, fwdFlat);
            float latVel = Vector3.Dot(vel, driveRight);
            float latDes = Vector3.Dot(effectiveDriveVel, rightFlat);

            Vector3 horizDriveForce =
                fwdFlat * ((fwdDes - fwdVel) * driveGain) +
                rightFlat * ((latDes - latVel) * latGain);

            float hx = view.Size0[lane];
            float hy = MathF.Max(view.Size1[lane], geom.ModelHalfHeight * scale);
            float hz = view.Size2[lane];
            float maxFoot = MathF.Max(hx, hz);
            float iTilt = mass * (hy * hy + maxFoot * maxFoot) / 3f;
            float iy = mass * (hx * hx + hz * hz) / 3f;

            if (!idleCmd && !brakeCmd)
            {
                float maxSelfDrive = MathF.Min(Mu * mass * Gravity, 0.85f * (iTilt * 28f) / MathF.Max(0.5f, rideHeight)) * avgIntegrity;
                float driveMag = horizDriveForce.Length();
                if (driveMag > maxSelfDrive && driveMag > 1e-4f)
                {
                    horizDriveForce *= maxSelfDrive / driveMag;
                }
            }

            if (onSteepCliff && cliffHoriz.LengthSquared() > 1e-4f)
            {
                float forceIntoCliff = Vector3.Dot(horizDriveForce, cliffHoriz);
                if (forceIntoCliff < 0f)
                {
                    horizDriveForce -= cliffHoriz * forceIntoCliff;
                }
                float velIntoCliff = Vector3.Dot(new Vector3(vel.X, 0f, vel.Z), cliffHoriz);
                if (velIntoCliff < 0f)
                {
                    horizDriveForce -= cliffHoriz * (velIntoCliff * mass * 18f);
                }
            }

            if (brakeCmd)
            {
                horizDriveForce -= new Vector3(vel.X, 0f, vel.Z) * (mass * 7f);
            }
            float fxDes = horizDriveForce.X;
            float fzDes = horizDriveForce.Z;

            // Inertial attitude PD torque + Dorsal quadruped terrain-slope alignment + subtle accel pitch lean + turn bank + crippled-leg limp sag + yaw PD torque
            Vector3 desiredUp;
            if (n == 4)
            {
                float slopePitch = MathF.Asin(Math.Clamp(Vector3.Dot(fwd, hullSlopeNormal), -0.45f, 0.45f)) * 0.85f;
                float slopeRoll = MathF.Asin(Math.Clamp(Vector3.Dot(right, hullSlopeNormal), -0.40f, 0.40f)) * 0.85f;
                desiredUp = Vector3.Normalize(Vector3.UnitY + fwd * MathF.Sin(slopePitch) + right * MathF.Sin(slopeRoll));
            }
            else
            {
                desiredUp = Vector3.Normalize(Vector3.Lerp(Vector3.UnitY, terrainNormal, 0.22f));
            }
            // Do not lean quadruped nose down into an uphill slope when accelerating
            float accelPitch = (n == 4 && hullSlopeNormal.Y < 0.985f)
                ? 0f
                : Math.Clamp((fwdDes - fwdVel) * 0.008f + fwdDes * 0.003f, -0.04f, 0.06f);
            float limpLatLean = 0f;
            float limpFwdLean = 0f;
            if (n == 2)
            {
                // Leg 0 is Left (-right), Leg 1 is Right (+right); lean toward crippled side
                limpLatLean = (legIntegrities[1] - legIntegrities[0]) * 0.075f;
            }
            else if (n == 4)
            {
                float leftInt = 0.5f * (legIntegrities[0] + legIntegrities[2]);
                float rightInt = 0.5f * (legIntegrities[1] + legIntegrities[3]);
                float frontInt = 0.5f * (legIntegrities[0] + legIntegrities[1]);
                float rearInt = 0.5f * (legIntegrities[2] + legIntegrities[3]);
                limpLatLean = (rightInt - leftInt) * 0.075f;
                limpFwdLean = (rearInt - frontInt) * 0.065f;
            }
            Vector3 driveBank = new Vector3(fxDes, 0f, fzDes) / MathF.Max(1f, mass * Gravity) * 0.08f;
            if (n == 4 && hullSlopeNormal.Y < 0.985f)
            {
                // Preserve lateral turn bank only on sloped quadrupeds so uphill drive never pitches nose into hillside
                driveBank = right * Vector3.Dot(driveBank, right);
            }
            desiredUp = Vector3.Normalize(desiredUp + fwd * (accelPitch + limpFwdLean) - right * limpLatLean + driveBank);

            // Cap desiredUp tilt: bipeds <= 8.6 deg, arachnid quadruped <= 14.6 deg, siege quadruped <= 18.3 deg
            float maxDesiredTiltRad = n == 4 ? (geom.IsArachnidUp ? 0.255f : 0.320f) : 0.150f;
            float dotUp = Math.Clamp(desiredUp.Y, -1f, 1f);
            if (MathF.Acos(dotUp) > maxDesiredTiltRad)
            {
                Vector3 horiz = new(desiredUp.X, 0f, desiredUp.Z);
                float hLen = horiz.Length();
                desiredUp = hLen > 1e-4f
                    ? Vector3.UnitY * MathF.Cos(maxDesiredTiltRad) + (horiz / hLen) * MathF.Sin(maxDesiredTiltRad)
                    : Vector3.UnitY;
            }

            Vector3 tiltAxis = Vector3.Cross(up, desiredUp);
            float yawGain = MathF.Abs(targetYawVel) < 1e-3f ? 48f : 22f;
            Vector3 torqueDes = new(
                iTilt * (tiltAxis.X * 95f - angVel.X * 22f),
                iy * (targetYawVel - angVel.Y) * yawGain,
                iTilt * (tiltAxis.Z * 95f - angVel.Z * 22f));

            // Allocate strictly across planted feet inside reach
            Span<float> weight = stackalloc float[4];
            Span<float> capMax = stackalloc float[4];
            float weightSum = 0f;
            int activeSupportCount = 0;
            float sumR2 = 0f;
            float footHalfW = geom.FootHalfW * scale;
            float footHalfL = geom.FootHalfL * scale;

            for (int i = 0; i < n; i++)
            {
                ws.LastGrfY[i] = 0f;
                capMax[i] = mass * Gravity * (n == 4 ? 1.45f : 1.75f) * legIntegrities[i];
                if (!ws.Planted[i])
                {
                    continue;
                }
                Vector3 ankle = ws.FootSole[i] + ws.FootNormal[i] * (geom.Legs[i].AnkleH * scale);
                float dist = (ankle - hipWorld[i]).Length();
                float maxLegReach = geom.Legs[i].MaxLegReach * scale;
                float hardCutoff = maxLegReach + (n == 4 ? 2.40f * scale : 0.16f * scale);
                if (dist > hardCutoff)
                {
                    continue;
                }
                weight[i] = legIntegrities[i];
                weightSum += weight[i];
                activeSupportCount++;
                Vector3 r = ws.FootSole[i] - comPos;
                sumR2 += r.X * r.X + r.Z * r.Z;
            }

            // Downhill steep-slope safety: never free-fall (weightSum == 0) while a planted foot is within extended reach
            if (!ws.IsAirborne && weightSum <= 0f)
            {
                for (int i = 0; i < n; i++)
                {
                    if (!ws.Planted[i])
                    {
                        continue;
                    }
                    Vector3 ankle = ws.FootSole[i] + ws.FootNormal[i] * (geom.Legs[i].AnkleH * scale);
                    float dist = (ankle - hipWorld[i]).Length();
                    if (dist <= geom.Legs[i].MaxLegReach * scale * 1.25f)
                    {
                        weight[i] = legIntegrities[i];
                        weightSum += weight[i];
                        activeSupportCount++;
                        Vector3 r = ws.FootSole[i] - comPos;
                        sumR2 += r.X * r.X + r.Z * r.Z;
                    }
                }
            }

            Vector3 totalForce = Vector3.Zero;
            Vector3 tContact = Vector3.Zero;
            Vector3 totalTorque = Vector3.Zero;

            if (weightSum > 0f)
            {
                if (activeSupportCount >= 2 && sumR2 > 0.25f)
                {
                    // Multi-foot support: Pure Newtonian GRF + Coulomb friction cone + chassis-local CoP
                    Span<Vector3> footForces = stackalloc Vector3[4];
                    float sumRY = 0f;
                    Vector2 rAvg = Vector2.Zero;

                    for (int i = 0; i < n; i++)
                    {
                        if (weight[i] <= 0f) continue;
                        Vector3 r0 = ws.FootSole[i] - comPos;
                        sumRY += r0.Y;
                        rAvg.X += r0.X;
                        rAvg.Y += r0.Z;
                    }
                    rAvg /= activeSupportCount;
                    float avgRY = sumRY / activeSupportCount;

                    float sumRelR2 = 0f;
                    for (int i = 0; i < n; i++)
                    {
                        if (weight[i] <= 0f) continue;
                        Vector3 r0 = ws.FootSole[i] - comPos;
                        float rx = r0.X - rAvg.X;
                        float rz = r0.Z - rAvg.Y;
                        sumRelR2 += rx * rx + rz * rz;
                    }

                    float tauXForFy = torqueDes.X - avgRY * fzDes;
                    float tauZForFy = torqueDes.Z + avgRY * fxDes;
                    Span<float> fyLeg = stackalloc float[4];
                    Span<float> dfyRaw = stackalloc float[4];
                    float dfyScale = 1f;
                    for (int i = 0; i < n; i++)
                    {
                        if (weight[i] <= 0f) continue;
                        float frac = weight[i] / weightSum;
                        float fyBase = fyDes * frac;
                        Vector3 r0 = ws.FootSole[i] - comPos;
                        float d = (-r0.Z * tauXForFy + r0.X * tauZForFy) / sumR2;
                        dfyRaw[i] = d;
                        if (d < -1e-3f)
                        {
                            float maxDrop = MathF.Max(0f, fyBase * 0.55f);
                            dfyScale = MathF.Min(dfyScale, maxDrop / (-d));
                        }
                        else if (d > 1e-3f && fyBase + d > capMax[i])
                        {
                            float maxRise = MathF.Max(0f, capMax[i] - fyBase);
                            dfyScale = MathF.Min(dfyScale, maxRise / d);
                        }
                    }

                    float totalFyAlloc = 0f;
                    for (int i = 0; i < n; i++)
                    {
                        if (weight[i] <= 0f) continue;
                        float frac = weight[i] / weightSum;
                        fyLeg[i] = Math.Clamp(fyDes * frac + dfyRaw[i] * dfyScale, 0f, capMax[i]);
                        totalFyAlloc += fyLeg[i];
                    }

                    // Uniform yaw scaling across active legs prevents unbalanced horizontal shear when one foot is lightly loaded
                    float sharedYawScale = 1f;
                    for (int i = 0; i < n; i++)
                    {
                        if (weight[i] <= 0f) continue;
                        float auth = MathF.Min(1f, fyLeg[i] / MathF.Max(1f, (fyDes / activeSupportCount) * 0.45f));
                        sharedYawScale = MathF.Min(sharedYawScale, auth);
                    }

                    Vector3 momentFromCenters = Vector3.Zero;
                    for (int i = 0; i < n; i++)
                    {
                        if (weight[i] <= 0f) continue;
                        float fy = fyLeg[i];
                        float weightFrac = weight[i] / weightSum;

                        Vector3 r0 = ws.FootSole[i] - comPos;
                        float fx = fxDes * weightFrac;
                        float fz = fzDes * weightFrac;
                        if (sumRelR2 > 0.1f)
                        {
                            float relX = r0.X - rAvg.X;
                            float relZ = r0.Z - rAvg.Y;
                            fx += (relZ / sumRelR2) * torqueDes.Y * sharedYawScale;
                            fz += (-relX / sumRelR2) * torqueDes.Y * sharedYawScale;
                        }

                        // Coulomb friction cone clamp: |F_horiz| <= Mu * fy
                        float maxHoriz = Mu * fy;
                        float hMag = MathF.Sqrt(fx * fx + fz * fz);
                        if (hMag > maxHoriz && hMag > 1e-4f)
                        {
                            float cScale = maxHoriz / hMag;
                            fx *= cScale;
                            fz *= cScale;
                        }

                        footForces[i] = new Vector3(fx, fy, fz);
                        momentFromCenters += Vector3.Cross(r0, footForces[i]);
                        ws.LastGrfY[i] = fy;
                        totalForce += footForces[i];
                    }

                    // Residual pitch/roll torque realized via physical CoP inside each foot sole in chassis-local (right, fwd) axes
                    Vector3 tRem = torqueDes - momentFromCenters;
                    for (int i = 0; i < n; i++)
                    {
                        if (weight[i] <= 0f) continue;
                        Vector3 fLeg = footForces[i];
                        float share = totalFyAlloc > 1e-3f ? fLeg.Y / totalFyAlloc : (weight[i] / weightSum);
                        Vector3 tShare = tRem * share;
                        float dRightCop = 0f;
                        float dFwdCop = 0f;
                        if (fLeg.Y > 100f)
                        {
                            dFwdCop = Math.Clamp(Vector3.Dot(tShare, right) / fLeg.Y, -footHalfL, footHalfL);
                            dRightCop = Math.Clamp(-Vector3.Dot(tShare, fwd) / fLeg.Y, -footHalfW, footHalfW);
                        }

                        Vector3 pCop = ws.FootSole[i] + right * dRightCop + fwd * dFwdCop;
                        Vector3 tLeg = Vector3.Cross(pCop - comPos, fLeg);
                        float maxSpinYaw = 0.45f * Mu * fLeg.Y * MathF.Max(0.5f, scale);
                        float yawRem = (torqueDes.Y - momentFromCenters.Y) * share;
                        tLeg.Y += Math.Clamp(yawRem, -maxSpinYaw, maxSpinYaw);
                        tContact += tLeg;
                    }
                }
                else
                {
                    // Single-foot support: Coulomb cone + chassis-local CoP + bounded torsional friction
                    for (int i = 0; i < n; i++)
                    {
                        if (weight[i] <= 0f) continue;
                        float frac = weight[i] / weightSum;
                        float fy = Math.Clamp(fyDes * frac, 0f, capMax[i]);
                        float fx = fxDes * frac;
                        float fz = fzDes * frac;
                        Vector3 tWant = torqueDes * frac;

                        float maxHoriz = Mu * fy;
                        float hMag = MathF.Sqrt(fx * fx + fz * fz);
                        if (hMag > maxHoriz && hMag > 1e-4f)
                        {
                            float cScale = maxHoriz / hMag;
                            fx *= cScale;
                            fz *= cScale;
                        }

                        Vector3 fLeg = new(fx, fy, fz);
                        Vector3 r0 = ws.FootSole[i] - comPos;
                        Vector3 tRem = tWant - Vector3.Cross(r0, fLeg);
                        float dRightCop = 0f;
                        float dFwdCop = 0f;
                        if (fy > 100f)
                        {
                            dFwdCop = Math.Clamp(Vector3.Dot(tRem, right) / fy, -footHalfL, footHalfL);
                            dRightCop = Math.Clamp(-Vector3.Dot(tRem, fwd) / fy, -footHalfW, footHalfW);
                        }

                        Vector3 pCop = ws.FootSole[i] + right * dRightCop + fwd * dFwdCop;
                        Vector3 tLeg = Vector3.Cross(pCop - comPos, fLeg);
                        float maxSpinYaw = 0.45f * Mu * fy * MathF.Max(0.5f, scale);
                        tLeg.Y += Math.Clamp(tWant.Y - tLeg.Y, -maxSpinYaw, maxSpinYaw);

                        totalForce += fLeg;
                        tContact += tLeg;
                        ws.LastGrfY[i] = fy;
                    }
                }

                // Residual pitch/roll stabilization via support-scaled hip/torso angular-momentum authority;
                // yaw torque remains 100% foot-driven.
                float supportFrac = Math.Clamp(totalForce.Y / MathF.Max(1f, mass * Gravity), 0f, 1f);
                float weightedIntegSum = 0f;
                for (int i = 0; i < n; i++)
                {
                    weightedIntegSum += ws.LastGrfY[i] * legIntegrities[i];
                }
                float stanceIntegrity = totalForce.Y > 1e-3f ? weightedIntegSum / totalForce.Y : avgIntegrity;
                Vector3 tRes = torqueDes - tContact;
                float resHorizMag = MathF.Sqrt(tRes.X * tRes.X + tRes.Z * tRes.Z);
                float maxHipAttitudeTorque = iTilt * 44f * supportFrac * stanceIntegrity;
                float attScale = resHorizMag > maxHipAttitudeTorque && resHorizMag > 1e-4f
                    ? maxHipAttitudeTorque / resHorizMag
                    : 1f;
                float maxHipYawTorque = iy * 200f * supportFrac * stanceIntegrity;
                float resYaw = Math.Clamp(tRes.Y, -maxHipYawTorque, maxHipYawTorque);
                totalTorque = tContact + new Vector3(tRes.X * attScale, resYaw, tRes.Z * attScale);
            }

            // Predictive inelastic ground contact (triggers ONLY on high-speed dune/cliff slam or deep penetration, never gentle stride ripples)
            float nextGroundY = terrain.SampleHeight(comPos.X + vel.X * dt, comPos.Z + vel.Z * dt);
            float predPen = (nextGroundY + penThresh) - (comPos.Y + vel.Y * dt);
            float effectivePen = MathF.Max(hullBottomPen, predPen);
            if (effectivePen > 0f)
            {
                Vector3 contactNorm = WalkerState.SampleTerrainNormal(terrain, comPos.X + vel.X * dt, comPos.Z + vel.Z * dt);
                float vInto = Vector3.Dot(vel, contactNorm);
                if (effectivePen > 0.02f && (vInto < -5.5f || hullBottomPen > 0.25f))
                {
                    float penVel = MathF.Min(MathF.Max(0f, hullBottomPen) / dt, 4.0f);
                    float neededDvN = MathF.Max(0f, -vInto) + penVel;
                    if (neededDvN > 0f)
                    {
                        float currentAccelN = Vector3.Dot(totalForce / mass + new Vector3(0f, -Gravity, 0f), contactNorm);
                        float accelN = Math.Clamp(neededDvN / dt - currentAccelN, 0f, 1800f);
                        totalForce += contactNorm * (mass * accelN);

                        // Coulomb impact friction absorbs excess grazing speed on high-speed dune/mesa hits (prevents 33 m/s ski-jumps)
                        Vector3 vTangent = vel - contactNorm * vInto;
                        float vtMag = vTangent.Length();
                        if (vtMag > 0.5f && accelN > 5f)
                        {
                            float maxFricAccel = MathF.Min(vtMag / dt, Mu * accelN * 0.65f);
                            totalForce -= (vTangent / vtMag) * (mass * maxFricAccel);
                        }
                    }
                }
            }

            // Write ONLY planted-foot GRF forces & (pCop - comPos) x fLeg torques!
            ws.LastTotalForce = totalForce;
            ws.LastTotalTorque = totalTorque;
            view.ForceX[lane] = totalForce.X;
            view.ForceY[lane] = totalForce.Y;
            view.ForceZ[lane] = totalForce.Z;
            view.TorqueX[lane] = totalTorque.X;
            view.TorqueY[lane] = totalTorque.Y;
            view.TorqueZ[lane] = totalTorque.Z;

            // 4D: 2nd-Order Torque-Limited Joint Actuators (2 substeps = 1/120s, NEVER reset on liftoff/touchdown!)
            float subDt = dt * 0.5f;
            float limbI = MathF.Max(1f, mass * scale * scale * 0.025f);
            float kpStance = limbI * 1400f;
            float kpSwing = limbI * 950f;
            float kdStance = limbI * (2f * 0.88f * MathF.Sqrt(1400f));
            float kdSwing = limbI * (2f * 0.85f * MathF.Sqrt(950f));
            float tauLimitBase = limbI * 850f;
            float tauLimitAnkle = limbI * 520f;

            for (int i = 0; i < n; i++)
            {
                Vector3 ankleWorld = ws.FootSole[i] + ws.FootNormal[i] * (geom.Legs[i].AnkleH * scale);
                float legToePitch = ws.Planted[i] ? 0f : swingToePitch;
                WalkerLegAngles target = SolveLegTargetAngles(geom, scale, i, hipWorld[i], qBody, ankleWorld, ws.FootNormal[i], legToePitch);

                bool planted = ws.Planted[i];
                float kp = planted ? kpStance : kpSwing;
                float kd = planted ? kdStance : kdSwing;
                float tauMax = tauLimitBase * legIntegrities[i];
                float tauAnkleMax = tauLimitAnkle * legIntegrities[i];

                ref var act = ref ws.Actuators[i];
                float recoilHipTorque = act.RecoilHipImpulse / MathF.Max(1e-4f, dt);
                float recoilKneeTorque = act.RecoilKneeImpulse / MathF.Max(1e-4f, dt);
                act.RecoilHipImpulse = 0f;
                act.RecoilKneeImpulse = 0f;

                for (int sub = 0; sub < 2; sub++)
                {
                    StepDof(ref act.Theta.HipPitch, ref act.Omega.HipPitch, target.HipPitch, kp, kd, tauMax, limbI, recoilHipTorque, subDt);
                    StepDof(ref act.Theta.HipRoll, ref act.Omega.HipRoll, target.HipRoll, kp, kd, tauMax, limbI, 0f, subDt);
                    StepDof(ref act.Theta.KneeFlex, ref act.Omega.KneeFlex, target.KneeFlex, kp, kd, tauMax, limbI, recoilKneeTorque, subDt);
                    if (geom.IsDigitigrade)
                    {
                        StepDof(ref act.Theta.HockFlex, ref act.Omega.HockFlex, target.HockFlex, kp, kd, tauMax, limbI, 0f, subDt);
                    }
                    else
                    {
                        act.Theta.HockFlex = 0f;
                        act.Omega.HockFlex = 0f;
                    }
                    StepDof(ref act.Theta.AnklePitch, ref act.Omega.AnklePitch, target.AnklePitch, kp, kd, tauAnkleMax, limbI, 0f, subDt);
                }
            }

            ws.CurrSnap = ws.BuildSnapshot(comPos, qBody, mass);
        }

        private static void StepDof(
            ref float theta,
            ref float omega,
            float target,
            float kp,
            float kd,
            float tauMax,
            float inertia,
            float recoilTorque,
            float dt)
        {
            float err = MatchRules.NormalizeAngle(target - theta);
            float tau = Math.Clamp(kp * err - kd * omega, -tauMax, tauMax) + recoilTorque;
            omega += (tau / inertia) * dt;
            theta = Math.Clamp(theta + omega * dt, -2.35f, 2.35f);
        }

        private static bool IsInGroup(int legCount, int legIdx, int group)
        {
            if (legCount == 2)
            {
                return legIdx == group;
            }
            // Quadruped diagonal gaits: group 0 = {FL(0), BR(3)}, group 1 = {FR(1), BL(2)}
            bool isDiag0 = legIdx == 0 || legIdx == 3;
            return group == 0 ? isDiag0 : !isDiag0;
        }

        internal static bool ClampSoleToReach(
            Vector3 hipWorld,
            float ankleH,
            float maxReach,
            TerrainField terrain,
            ref Vector3 sole,
            out Vector3 normal)
        {
            normal = WalkerState.SampleTerrainNormal(terrain, sole.X, sole.Z);
            Vector3 ankle = sole + normal * ankleH;
            if ((ankle - hipWorld).Length() <= maxReach)
            {
                return false;
            }

            float fx = sole.X;
            float fz = sole.Z;
            for (int iter = 0; iter < 3; iter++)
            {
                float gh = terrain.SampleHeight(fx, fz);
                float dy = (gh + ankleH) - hipWorld.Y;
                float maxHoriz = MathF.Sqrt(MathF.Max(0.04f, maxReach * maxReach - dy * dy));
                float dx = fx - hipWorld.X;
                float dz = fz - hipWorld.Z;
                float hDist = MathF.Sqrt(dx * dx + dz * dz);
                if (hDist <= maxHoriz || hDist < 1e-4f)
                {
                    break;
                }
                float k = maxHoriz / hDist;
                fx = hipWorld.X + dx * k;
                fz = hipWorld.Z + dz * k;
            }

            float finalGh = terrain.SampleHeight(fx, fz);
            sole = new Vector3(fx, finalGh, fz);
            normal = WalkerState.SampleTerrainNormal(terrain, fx, fz);
            return true;
        }

        public static WalkerLegAngles SolveLegTargetAngles(
            WalkerGeometrySpec geom,
            float scale,
            int legIdx,
            Vector3 hipWorld,
            Quaternion qBody,
            Vector3 ankleWorld,
            Vector3 footNormalWorld,
            float swingToePitch)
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
                float coxaYaw = MathF.Atan2(dx, MathF.Max(0.20f * scale, dz));
                float planarOut = MathF.Sqrt(dx * dx + dz * dz);
                float planarUp = dy;
                float d = Math.Clamp(
                    MathF.Sqrt(planarOut * planarOut + planarUp * planarUp),
                    leg.MinLegReach * scale,
                    leg.MaxLegReach * scale);
                float l1 = leg.L1 * scale;
                float l2 = leg.L2 * scale;
                float baseElev = MathF.Atan2(planarUp, MathF.Max(0.05f * scale, planarOut));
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
