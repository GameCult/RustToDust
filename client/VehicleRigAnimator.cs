using System;
using System.Collections.Generic;
using Godot;
using RustToDust.Core;
using RustToDust.Ymir;

namespace RustToDust.Client;

public readonly record struct VehicleRigDriveInput(
    Vector3 Velocity,
    float Yaw,
    float AimYawWorld,
    float AimPitchDeg,
    float SteerCmd,
    float ThrottleCmd,
    float VerticalThrottleCmd,
    float EngineThermalPerf,
    float DeltaTime,
    bool IsGrounded = true,
    bool IsScrambling = false);

/// <summary>
/// Drives real-time secondary mechanism animations on <see cref="VehicleVisualInstance"/>
/// from live physics state with strict NaN/Inf guards:
/// - Wheeled: wheel spin (<c>v / r</c>), front-axle steering, subtle chassis suspension roll/pitch.
/// - Turrets/Torsos/Arms: yaw tracking (<c>joint.turret_yaw</c>, <c>joint.torso_yaw</c>) &amp; arm pitch.
/// - VTOL: rotor spin scaled by <c>EngineThermalPerf</c> + lift demand, nacelle tilt with acceleration.
/// - Walkers/Mechs: pure FK posing from Hybrid B <see cref="WalkerVisualSnapshot"/> with per-segment
///   rest-basis alignment (<c>Q_offset</c>), Manticore tail aiming, and Breaker's real GRF-driven
///   oleo strut + 2-link scissor torque links + telescoping recess rams.
/// </summary>
public static class VehicleRigAnimator
{
    public sealed class StrutState
    {
        public float Compression;
        public float Velocity;
    }

    public sealed class ScissorBinding
    {
        public required Node3D UpperNode;
        public required Node3D LowerNode;
        public required Node3D ShinNode;
        public required Node3D OleoNode;
        public required Node3D OleoForkNode;
        public required Transform3D RestLocalUp;
        public required Transform3D RestLocalLow;
        public required Vector3 AInShin;
        public required Vector3 BInOleoFork;
        public required Vector3 OutInShin;
        public required float Arm;
        public required Vector3 DirUp0InShin;
        public required Vector3 DirLow0InOleoFork;
    }

    public sealed class RamBinding
    {
        public required Node3D RamNode;
        public required Node3D LugNode;
        public required Node3D OleoNode;
        public required Node3D OleoForkNode;
        public required Node3D FootNode;
        public required Transform3D RestLocalRam;
        public required Vector3 APosInLug;
        public required Vector3 BPosInFoot;
        public required Vector3 WantDir0InLug;
    }

    public sealed class BreakerMechRig
    {
        public bool Initialized;
        public readonly Dictionary<string, StrutState> Struts = new(StringComparer.Ordinal);
        public readonly Dictionary<string, (Node3D Node, Transform3D RestLocal)> OleoNodes = new(StringComparer.Ordinal);
        public readonly List<ScissorBinding> Scissors = new();
        public readonly List<RamBinding> Rams = new();
    }

    public sealed class SegmentBinding
    {
        public required Node3D Node;
        public required Transform3D RestLocal;
        public required Node3D[] IntermediateBefore;
        public required Basis QOffset;
    }

    public sealed class WalkerLegBinding
    {
        public SegmentBinding? Coxa;
        public required SegmentBinding Thigh;
        public required SegmentBinding Shin;
        public SegmentBinding? Cannon;
        public required SegmentBinding Foot;
    }

    public sealed class WalkerVisualRig
    {
        public required WalkerGeometrySpec Geom;
        public required WalkerLegBinding[] Legs;
        public required Transform3D RestModelTransform;
    }

    public sealed class RecoilSpringState
    {
        public float OffsetMeters;
        public float VelocityMps;
    }

    private const float RecoilMaxSubDt = 1f / 240f;
    private const float BarrelRecoilOmega = 28.0f;
    private const float BarrelRecoilZeta = 0.98f;
    private const float MinBarrelKickMeters = 0.08f;
    private const float MaxBarrelKickMeters = 0.45f;
    private const float BarrelZeroPosEps = 1e-4f;
    private const float BarrelZeroVelEps = 1e-3f;

    private const float HullRecoilOmega = 14.0f;
    private const float HullRecoilZeta = 0.80f;
    private const float MaxHullRecoilPitchRad = 0.085f;
    private const float MaxHullRecoilRollRad = 0.065f;
    private const float HullZeroPosEps = 1e-4f;
    private const float HullZeroVelEps = 1e-3f;

    public sealed class RigState
    {
        public float WheelSpinRad;
        public float SteerRad;
        public float TurretYawRad;
        public float ArmPitchRad;
        public float RotorSpinRad;
        public float NacelleTiltRad;
        public float PrevForwardSpeed;
        public float ChassisPitchRad;
        public float ChassisRollRad;
        public float ElapsedSeconds;
        public float WalkCyclePhase;
        public float WalkBlend;
        public BreakerMechRig? BreakerRig;
        public WalkerVisualRig? WalkerRig;
        public readonly Dictionary<string, RecoilSpringState> WeaponRecoil = new(StringComparer.Ordinal);
        public float HullRecoilPitchRad;
        public float HullRecoilPitchVel;
        public float HullRecoilRollRad;
        public float HullRecoilRollVel;
        internal bool HullRecoilDirty;
        internal Transform3D? FallbackRestModelTransform;
        internal List<string>? RecoilRemoveScratch;

        public bool HasActiveRecoil =>
            WeaponRecoil.Count > 0 ||
            HullRecoilPitchRad != 0f ||
            HullRecoilPitchVel != 0f ||
            HullRecoilRollRad != 0f ||
            HullRecoilRollVel != 0f;
    }

    /// <summary>
    /// Fires a display-only spring-damper recoil impulse on <paramref name="visual"/>:
    /// kicks the mounted barrel smoothly back along local <c>-forward</c> and applies a subtle
    /// chassis suspension pitch/roll torque impulse opposite <paramref name="dirWorld"/>.
    /// Zero simulation authority; decays smoothly with real <c>dt</c> to exact zero (no idle drift).
    /// </summary>
    public static void TriggerWeaponRecoil(
        VehicleVisualInstance visual,
        string? hardpointId,
        float impulseNorm,
        Vector3 dirWorld)
    {
        if (visual is null || !float.IsFinite(impulseNorm) || impulseNorm <= 0f)
        {
            return;
        }

        float imp = Math.Clamp(impulseNorm, 0f, 1.0f);
        RigState st = visual.RigState;

        // 1. Per-hardpoint barrel kickback velocity impulse (critically damped hydraulic return)
        Vector3 relPosInRoot = Vector3.Zero;
        if (!string.IsNullOrEmpty(hardpointId))
        {
            if (visual.TryGetHardpointRecoilInfo(hardpointId, out Vector3 rel))
            {
                relPosInRoot = rel;
            }
            if (!st.WeaponRecoil.TryGetValue(hardpointId, out RecoilSpringState? spring))
            {
                spring = new RecoilSpringState();
                st.WeaponRecoil[hardpointId] = spring;
            }

            float targetPeak = Math.Clamp(MinBarrelKickMeters * MathF.Min(1f, imp * 2f) + imp * (MaxBarrelKickMeters - MinBarrelKickMeters), 0f, MaxBarrelKickMeters);
            float vImpulse = targetPeak * BarrelRecoilOmega * MathF.E;
            float maxVel = MaxBarrelKickMeters * BarrelRecoilOmega * MathF.E;
            spring.VelocityMps = Math.Clamp(spring.VelocityMps + vImpulse, -maxVel, maxVel);
        }

        // 2. Chassis suspension pitch/roll torque impulse opposite firing direction in vehicle local space
        Basis rootBasis = visual.Root.IsInsideTree()
            ? visual.Root.GlobalTransform.Basis.Orthonormalized()
            : visual.Root.Transform.Basis.Orthonormalized();
        Vector3 dirLocal;
        if (float.IsFinite(dirWorld.X) && float.IsFinite(dirWorld.Y) && float.IsFinite(dirWorld.Z) && dirWorld.LengthSquared() > 1e-6f)
        {
            dirLocal = rootBasis.Inverse() * dirWorld.Normalized();
        }
        else
        {
            dirLocal = new Vector3(0f, 0f, 1f);
        }
        dirLocal = SanitizeVec(dirLocal);
        float dLen = dirLocal.Length();
        dirLocal = dLen > 1e-5f ? dirLocal / dLen : new Vector3(0f, 0f, 1f);

        // Lever arm bonus for high-mounted guns (e.g. Manticore tail cannon)
        float lever = 1f + Math.Clamp((relPosInRoot.Y - 0.5f) * 0.2f, -0.2f, 0.45f);
        float peakHullRad = imp * 0.055f * lever;
        float hullVScale = peakHullRad * HullRecoilOmega * MathF.E;

        // Godot vehicle local (+Z fwd, +Y up, +X left):
        //   firing +Z pushes chassis -Z -> nose UP = negative rotation around +X
        //   firing +X pushes chassis -X -> left side UP = positive rotation around +Z
        float pitchVelImpulse = -dirLocal.Z * hullVScale;
        float rollVelImpulse = dirLocal.X * hullVScale * 0.85f;

        float maxPitchVel = MaxHullRecoilPitchRad * HullRecoilOmega * MathF.E;
        float maxRollVel = MaxHullRecoilRollRad * HullRecoilOmega * MathF.E;
        st.HullRecoilPitchVel = Math.Clamp(st.HullRecoilPitchVel + pitchVelImpulse, -maxPitchVel, maxPitchVel);
        st.HullRecoilRollVel = Math.Clamp(st.HullRecoilRollVel + rollVelImpulse, -maxRollVel, maxRollVel);
        st.HullRecoilDirty = true;
    }

    public static void Update(
        VehicleVisualInstance visual,
        ContenderState c,
        Vector3 velocity,
        Basis worldBasis,
        float dt,
        bool snap = false)
    {
        var input = BuildContenderInput(c, velocity, dt);
        Update(visual, in input, worldBasis, snap);
    }

    public static void Update(
        VehicleVisualInstance visual,
        ContenderState c,
        Vector3 velocity,
        Basis worldBasis,
        float dt,
        in WalkerVisualSnapshot walkerSnap,
        bool snap = false)
    {
        var input = BuildContenderInput(c, velocity, dt);
        Update(visual, in input, worldBasis, in walkerSnap, snap);
    }

    private static VehicleRigDriveInput BuildContenderInput(ContenderState c, Vector3 velocity, float dt)
    {
        float aimYawWorld = c.Yaw;
        float dx = c.AimX - c.X;
        float dz = c.AimZ - c.Z;
        if (float.IsFinite(dx) && float.IsFinite(dz) && (dx * dx + dz * dz) > 0.01f)
        {
            aimYawWorld = MathF.Atan2(dx, dz);
        }

        float aimPitchDeg = 0f;
        if (float.IsFinite(c.AimY))
        {
            float aimOriginY = MatchRules.GetObserverEyeY(c.Y, c.Grid.Spec);
            float horiz = MathF.Sqrt(dx * dx + dz * dz);
            if (horiz > 0.1f)
            {
                aimPitchDeg = Mathf.RadToDeg(MathF.Atan2(c.AimY - aimOriginY, horiz));
            }
        }

        return new VehicleRigDriveInput(
            Velocity: velocity,
            Yaw: c.Yaw,
            AimYawWorld: aimYawWorld,
            AimPitchDeg: aimPitchDeg,
            SteerCmd: c.SteerCmd,
            ThrottleCmd: c.ThrottleCmd,
            VerticalThrottleCmd: c.VerticalThrottleCmd,
            EngineThermalPerf: c.Grid.ComputeEngineThermalPerformance(),
            DeltaTime: dt,
            IsGrounded: !c.Grid.Spec.IsVtol,
            IsScrambling: c.IsScrambling);
    }

    public static void Update(
        VehicleVisualInstance visual,
        in VehicleRigDriveInput input,
        Basis worldBasis,
        bool snap = false)
    {
        UpdateCore(visual, in input, worldBasis, hasWalkerSnap: false, in DefaultSnapshot, snap);
    }

    public static void Update(
        VehicleVisualInstance visual,
        in VehicleRigDriveInput input,
        Basis worldBasis,
        in WalkerVisualSnapshot walkerSnap,
        bool snap = false)
    {
        UpdateCore(visual, in input, worldBasis, hasWalkerSnap: true, in walkerSnap, snap);
    }

    private static readonly WalkerVisualSnapshot DefaultSnapshot = default;

    private static void UpdateCore(
        VehicleVisualInstance visual,
        in VehicleRigDriveInput input,
        Basis worldBasis,
        bool hasWalkerSnap,
        in WalkerVisualSnapshot walkerSnap,
        bool snap)
    {
        float dt = Sanitize(input.DeltaTime, 0f, 0f, 0.1f);
        if (!snap && dt <= 0f)
        {
            return;
        }
        Vector3 vel = SanitizeVec(input.Velocity);
        float yaw = Sanitize(input.Yaw, 0f, -MathF.Tau * 4f, MathF.Tau * 4f);
        float aimYawWorld = Sanitize(input.AimYawWorld, yaw, -MathF.Tau * 4f, MathF.Tau * 4f);
        float aimPitchDeg = Sanitize(input.AimPitchDeg, 0f, -85f, 85f);
        float steerCmd = Sanitize(input.SteerCmd, 0f, -1f, 1f);
        float throttleCmd = Sanitize(input.ThrottleCmd, 0f, -1f, 1f);
        float vertCmd = Sanitize(input.VerticalThrottleCmd, 0f, -1f, 1f);
        float enginePerf = Sanitize(input.EngineThermalPerf, 1f, 0f, 1f);

        RigState st = visual.RigState;
        st.ElapsedSeconds += dt;

        // 0. Step recoil spring-dampers first so hull pitch/roll applies on the same frame
        if (dt > 0f && st.HasActiveRecoil)
        {
            StepRecoilSprings(st, dt);
        }

        Vector3 fwd = worldBasis.Z;
        fwd.Y = 0f;
        fwd = fwd.LengthSquared() > 1e-5f ? fwd.Normalized() : new Vector3(MathF.Sin(yaw), 0f, MathF.Cos(yaw));
        Vector3 right = new(-fwd.Z, 0f, fwd.X);

        float forwardSpeed = vel.Dot(fwd);
        float lateralSpeed = vel.Dot(right);

        float relYaw = MatchRules.NormalizeAngle(aimYawWorld - yaw);
        float aimPitchRad = Mathf.DegToRad(aimPitchDeg);

        float blendFast = dt > 0f ? 1f - MathF.Exp(-dt * 14f) : 1f;
        float blendMed = dt > 0f ? 1f - MathF.Exp(-dt * 7f) : 1f;

        // 1. Turrets & torsos
        UpdateTurretAndTorso(visual, st, relYaw, aimPitchRad, blendFast);

        // 2. Mobility-specific drives
        var mobility = visual.Package.Mobility;
        bool isScrambling = input.IsScrambling ||
                            (mobility != MobilityKind.Vtol &&
                             input.IsGrounded &&
                             vertCmd > ContenderScramble.CommandVerticalThreshold &&
                             (MathF.Abs(throttleCmd) > ContenderScramble.CommandThrottleThreshold ||
                              MathF.Abs(steerCmd) > ContenderScramble.CommandSteerThreshold));
        switch (mobility)
        {
            case MobilityKind.Wheeled:
                UpdateWheeled(visual, st, forwardSpeed, lateralSpeed, steerCmd, throttleCmd, isScrambling, dt, blendFast);
                break;

            case MobilityKind.Vtol:
                UpdateVtol(visual, st, forwardSpeed, throttleCmd, steerCmd, vertCmd, enginePerf, dt, blendMed);
                break;

            case MobilityKind.Walker:
                if (hasWalkerSnap)
                {
                    UpdateWalkerFromSnapshot(visual, st, in walkerSnap, relYaw, aimPitchRad, isScrambling, dt, blendMed);
                }
                else
                {
                    AnimateWalkerProceduralFallback(
                        visual,
                        st,
                        forwardSpeed,
                        lateralSpeed,
                        vel.Y,
                        steerCmd,
                        relYaw,
                        aimPitchRad,
                        input.IsGrounded,
                        isScrambling,
                        dt,
                        blendMed);
                }
                break;

            case MobilityKind.Tracked:
                UpdateTrackedSuspension(visual, st, forwardSpeed, lateralSpeed, throttleCmd, isScrambling, dt, blendMed);
                break;
        }

        // 3. Apply per-hardpoint barrel recoil kickback (or snap back to exact rest when settled)
        if (st.WeaponRecoil.Count > 0)
        {
            ApplyBarrelRecoilOffsets(visual, st);
        }

        st.PrevForwardSpeed = forwardSpeed;
    }

    private static void StepRecoilSprings(RigState st, float dt)
    {
        int steps = Math.Max(1, (int)MathF.Ceiling(dt / RecoilMaxSubDt));
        float h = dt / steps;

        // Barrel springs
        if (st.WeaponRecoil.Count > 0)
        {
            const float k = BarrelRecoilOmega * BarrelRecoilOmega;
            const float c = 2f * BarrelRecoilZeta * BarrelRecoilOmega;
            foreach (var sp in st.WeaponRecoil.Values)
            {
                float x = sp.OffsetMeters;
                float v = sp.VelocityMps;
                for (int i = 0; i < steps; i++)
                {
                    float a = -k * x - c * v;
                    v += a * h;
                    x += v * h;
                    if (x < 0f)
                    {
                        x = 0f;
                        if (v < 0f) v = 0f;
                    }
                    else if (x > MaxBarrelKickMeters)
                    {
                        x = MaxBarrelKickMeters;
                        if (v > 0f) v = 0f;
                    }
                }
                if (x < BarrelZeroPosEps && MathF.Abs(v) < BarrelZeroVelEps)
                {
                    x = 0f;
                    v = 0f;
                }
                sp.OffsetMeters = x;
                sp.VelocityMps = v;
            }
        }

        // Hull suspension pitch/roll springs
        if (st.HullRecoilPitchRad != 0f || st.HullRecoilPitchVel != 0f ||
            st.HullRecoilRollRad != 0f || st.HullRecoilRollVel != 0f)
        {
            const float kh = HullRecoilOmega * HullRecoilOmega;
            const float ch = 2f * HullRecoilZeta * HullRecoilOmega;
            float px = st.HullRecoilPitchRad;
            float pv = st.HullRecoilPitchVel;
            float rx = st.HullRecoilRollRad;
            float rv = st.HullRecoilRollVel;

            for (int i = 0; i < steps; i++)
            {
                float pa = -kh * px - ch * pv;
                pv += pa * h;
                px += pv * h;
                if (px > MaxHullRecoilPitchRad) { px = MaxHullRecoilPitchRad; if (pv > 0f) pv = 0f; }
                else if (px < -MaxHullRecoilPitchRad) { px = -MaxHullRecoilPitchRad; if (pv < 0f) pv = 0f; }

                float ra = -kh * rx - ch * rv;
                rv += ra * h;
                rx += rv * h;
                if (rx > MaxHullRecoilRollRad) { rx = MaxHullRecoilRollRad; if (rv > 0f) rv = 0f; }
                else if (rx < -MaxHullRecoilRollRad) { rx = -MaxHullRecoilRollRad; if (rv < 0f) rv = 0f; }
            }

            if (MathF.Abs(px) < HullZeroPosEps && MathF.Abs(pv) < HullZeroVelEps) { px = 0f; pv = 0f; }
            if (MathF.Abs(rx) < HullZeroPosEps && MathF.Abs(rv) < HullZeroVelEps) { rx = 0f; rv = 0f; }

            st.HullRecoilPitchRad = px;
            st.HullRecoilPitchVel = pv;
            st.HullRecoilRollRad = rx;
            st.HullRecoilRollVel = rv;
            st.HullRecoilDirty = true;
        }
    }

    private static void ApplyBarrelRecoilOffsets(VehicleVisualInstance visual, RigState st)
    {
        List<string>? toRemove = null;
        foreach (var (hpId, sp) in st.WeaponRecoil)
        {
            bool ok = visual.TrySetHardpointRecoilOffset(hpId, sp.OffsetMeters);
            if (!ok || (sp.OffsetMeters == 0f && sp.VelocityMps == 0f))
            {
                toRemove ??= (st.RecoilRemoveScratch ??= new List<string>(4));
                toRemove.Add(hpId);
            }
        }
        if (toRemove is not null)
        {
            for (int i = 0; i < toRemove.Count; i++)
            {
                st.WeaponRecoil.Remove(toRemove[i]);
            }
            toRemove.Clear();
        }
    }

    private static void ApplyFallbackHullRecoilTilt(VehicleVisualInstance visual, RigState st)
    {
        if (!st.HullRecoilDirty)
        {
            return;
        }
        if (visual.GetNamedNode("Chassis") is { } chassis && visual.TryGetRestLocal("Chassis", out var restChassis))
        {
            Basis tilt = new Basis(Vector3.Right, st.HullRecoilPitchRad) * new Basis(Vector3.Back, st.HullRecoilRollRad);
            chassis.Transform = new Transform3D(tilt * restChassis.Basis, restChassis.Origin);
        }
        else
        {
            Transform3D restModel = st.FallbackRestModelTransform ??= visual.ModelRoot.Transform;
            Basis tilt = new Basis(Vector3.Right, st.HullRecoilPitchRad) * new Basis(Vector3.Back, st.HullRecoilRollRad);
            visual.ModelRoot.Transform = new Transform3D(tilt, Vector3.Zero) * restModel;
        }
        if (st.HullRecoilPitchRad == 0f && st.HullRecoilPitchVel == 0f &&
            st.HullRecoilRollRad == 0f && st.HullRecoilRollVel == 0f)
        {
            st.HullRecoilDirty = false;
        }
    }

    private static void UpdateTurretAndTorso(
        VehicleVisualInstance visual,
        RigState st,
        float relYaw,
        float aimPitchRad,
        float blend)
    {
        if (visual.Joints.TryGetValue("joint.turret_yaw", out var turretJoint) ||
            visual.Joints.TryGetValue("joint.torso_yaw", out turretJoint))
        {
            bool fullSpin = turretJoint.MinRad <= -MathF.PI * 0.99f && turretJoint.MaxRad >= MathF.PI * 0.99f;
            float targetYaw = fullSpin
                ? relYaw
                : Math.Clamp(relYaw, turretJoint.MinRad, turretJoint.MaxRad);

            if (fullSpin)
            {
                float diff = MatchRules.NormalizeAngle(targetYaw - st.TurretYawRad);
                st.TurretYawRad = MatchRules.NormalizeAngle(st.TurretYawRad + diff * blend);
            }
            else
            {
                st.TurretYawRad += (targetYaw - st.TurretYawRad) * blend;
            }

            SetJointAngle(turretJoint, st.TurretYawRad);
        }

        st.ArmPitchRad += (aimPitchRad - st.ArmPitchRad) * blend;
        // Positive elevation (+aimPitchRad) rotates negatively around vehicle +X (raises +Z barrels toward +Y)
        if (visual.Joints.TryGetValue("joint.arm_l_pitch", out var armL))
        {
            float clampedL = Math.Clamp(-st.ArmPitchRad, armL.MinRad, armL.MaxRad);
            SetJointAngle(armL, clampedL);
        }
        if (visual.Joints.TryGetValue("joint.arm_r_pitch", out var armR))
        {
            float clampedR = Math.Clamp(-st.ArmPitchRad, armR.MinRad, armR.MaxRad);
            SetJointAngle(armR, clampedR);
        }
    }

    private static void UpdateWheeled(
        VehicleVisualInstance visual,
        RigState st,
        float forwardSpeed,
        float lateralSpeed,
        float steerCmd,
        float throttleCmd,
        bool isScrambling,
        float dt,
        float blend)
    {
        float radiusSum = 0f;
        int radiusCount = 0;
        foreach (var (jid, j) in visual.Joints)
        {
            if (jid.StartsWith("joint.wheel_", StringComparison.Ordinal))
            {
                float y = j.RestLocal.Origin.Y;
                if (y <= 0.05f && j.Node.GetParent() is Node3D p3)
                {
                    y = p3.Transform.Origin.Y;
                }
                if (y > 0.1f)
                {
                    radiusSum += y;
                    radiusCount++;
                }
            }
        }
        float wheelRadius = radiusCount > 0 ? radiusSum / radiusCount : 0.45f;

        st.WheelSpinRad = MathF.IEEERemainder(st.WheelSpinRad + (forwardSpeed / MathF.Max(0.25f, wheelRadius)) * dt, MathF.Tau);

        float maxSteerRad = MatchRules.GetWheeledMaxSteerRad(visual.Package.Id);
        float targetSteer = -steerCmd * maxSteerRad;
        st.SteerRad += (targetSteer - st.SteerRad) * blend;

        foreach (var (jid, j) in visual.Joints)
        {
            if (jid.StartsWith("joint.wheel_", StringComparison.Ordinal))
            {
                SetJointAngle(j, st.WheelSpinRad);
            }
            else if (jid.StartsWith("joint.steer_", StringComparison.Ordinal))
            {
                float jointSteer = st.SteerRad * MatchRules.GetWheeledSteerJointScale(jid);
                float clampedSteer = Math.Clamp(jointSteer, j.MinRad, j.MaxRad);
                SetJointAngle(j, clampedSteer);
            }
        }

        float accel = dt > 1e-4f ? (forwardSpeed - st.PrevForwardSpeed) / dt : 0f;
        float scramblePitch = isScrambling && MathF.Abs(throttleCmd) > 0.05f ? 0.045f * MathF.Sign(throttleCmd) : 0f;
        float targetPitch = Math.Clamp(-accel * 0.0022f + scramblePitch, -0.075f, 0.075f);
        float targetRoll = Math.Clamp(lateralSpeed * 0.0045f + steerCmd * MathF.Min(1f, MathF.Abs(forwardSpeed) / 14f) * 0.035f, -0.06f, 0.06f);
        st.ChassisPitchRad += (targetPitch - st.ChassisPitchRad) * blend;
        st.ChassisRollRad += (targetRoll - st.ChassisRollRad) * blend;

        if (visual.GetNamedNode("Chassis") is { } chassis && visual.TryGetRestLocal("Chassis", out var restChassis))
        {
            Basis tilt = new Basis(Vector3.Right, st.ChassisPitchRad + st.HullRecoilPitchRad) *
                         new Basis(Vector3.Back, st.ChassisRollRad + st.HullRecoilRollRad);
            chassis.Transform = new Transform3D(tilt * restChassis.Basis, restChassis.Origin);
            if (st.HullRecoilPitchRad == 0f && st.HullRecoilRollRad == 0f) st.HullRecoilDirty = false;
        }
        else
        {
            ApplyFallbackHullRecoilTilt(visual, st);
        }
    }

    private static void UpdateTrackedSuspension(
        VehicleVisualInstance visual,
        RigState st,
        float forwardSpeed,
        float lateralSpeed,
        float throttleCmd,
        bool isScrambling,
        float dt,
        float blend)
    {
        float accel = dt > 1e-4f ? (forwardSpeed - st.PrevForwardSpeed) / dt : 0f;
        float scramblePitch = isScrambling && MathF.Abs(throttleCmd) > 0.05f ? 0.045f * MathF.Sign(throttleCmd) : 0f;
        float targetPitch = Math.Clamp(-accel * 0.0018f + scramblePitch, -0.070f, 0.070f);
        float targetRoll = Math.Clamp(lateralSpeed * 0.003f, -0.045f, 0.045f);
        st.ChassisPitchRad += (targetPitch - st.ChassisPitchRad) * blend;
        st.ChassisRollRad += (targetRoll - st.ChassisRollRad) * blend;

        if (visual.GetNamedNode("Chassis") is { } chassis && visual.TryGetRestLocal("Chassis", out var restChassis))
        {
            Basis tilt = new Basis(Vector3.Right, st.ChassisPitchRad + st.HullRecoilPitchRad) *
                         new Basis(Vector3.Back, st.ChassisRollRad + st.HullRecoilRollRad);
            chassis.Transform = new Transform3D(tilt * restChassis.Basis, restChassis.Origin);
            if (st.HullRecoilPitchRad == 0f && st.HullRecoilRollRad == 0f) st.HullRecoilDirty = false;
        }
        else
        {
            ApplyFallbackHullRecoilTilt(visual, st);
        }
    }

    private static void UpdateVtol(
        VehicleVisualInstance visual,
        RigState st,
        float forwardSpeed,
        float throttleCmd,
        float steerCmd,
        float vertCmd,
        float enginePerf,
        float dt,
        float blend)
    {
        float horizDemand = MathF.Min(1f, MathF.Sqrt(throttleCmd * throttleCmd + steerCmd * steerCmd));
        float rotorSpeed = (5.5f + 18.0f * enginePerf) *
                           (1f + 0.35f * MathF.Max(0f, vertCmd) + 0.16f * horizDemand);
        st.RotorSpinRad = MathF.IEEERemainder(st.RotorSpinRad + rotorSpeed * dt, MathF.Tau);

        float targetTilt = throttleCmd * 0.42f + (forwardSpeed / 42f) * 0.28f;
        st.NacelleTiltRad += (targetTilt - st.NacelleTiltRad) * blend;

        foreach (var (jid, j) in visual.Joints)
        {
            if (jid.StartsWith("joint.rotor_", StringComparison.Ordinal))
            {
                float dir = (jid.Contains("_r", StringComparison.Ordinal) && !jid.Contains("_rl", StringComparison.Ordinal)) ||
                            jid.EndsWith("_rl", StringComparison.Ordinal)
                    ? -1f
                    : 1f;
                SetJointAngle(j, st.RotorSpinRad * dir);
            }
            else if (jid.StartsWith("joint.nacelle_", StringComparison.Ordinal))
            {
                float clampedTilt = Math.Clamp(st.NacelleTiltRad, j.MinRad, j.MaxRad);
                SetJointAngle(j, clampedTilt);
            }
        }
        ApplyFallbackHullRecoilTilt(visual, st);
    }

    private static void UpdateWalkerFromSnapshot(
        VehicleVisualInstance visual,
        RigState st,
        in WalkerVisualSnapshot snap,
        float relYaw,
        float aimPitchRad,
        bool isScrambling,
        float dt,
        float blend)
    {
        var rig = st.WalkerRig ??= InitWalkerRig(visual);
        if (rig is null)
        {
            return;
        }

        float leanPitch = (float.IsFinite(snap.LeanPitch) ? snap.LeanPitch : 0f) + (isScrambling ? 0.045f : 0f) + st.HullRecoilPitchRad;
        float leanRoll = (float.IsFinite(snap.LeanRoll) ? snap.LeanRoll : 0f) + st.HullRecoilRollRad;
        if (st.HullRecoilPitchRad == 0f && st.HullRecoilRollRad == 0f) st.HullRecoilDirty = false;
        var pelvisOffset = float.IsFinite(snap.PelvisOffset.X) && float.IsFinite(snap.PelvisOffset.Y) && float.IsFinite(snap.PelvisOffset.Z)
            ? snap.PelvisOffset
            : System.Numerics.Vector3.Zero;
        if (isScrambling)
        {
            pelvisOffset.Y -= 0.08f * MathF.Max(0.5f, snap.GeomScale);
        }

        var qLean = System.Numerics.Quaternion.CreateFromYawPitchRoll(0f, leanPitch, leanRoll);
        Basis leanBasis = new Basis(new Quaternion(qLean.X, qLean.Y, qLean.Z, qLean.W));
        visual.ModelRoot.Transform = new Transform3D(leanBasis, ToGodot(pelvisOffset)) * rig.RestModelTransform;

        var geom = rig.Geom;
        var bodyRotSys = snap.ComRot.LengthSquared() < 1e-6f
            ? System.Numerics.Quaternion.Identity
            : System.Numerics.Quaternion.Normalize(snap.ComRot);
        var qTotal = System.Numerics.Quaternion.Normalize(bodyRotSys * qLean);
        var bodyRotInv = System.Numerics.Quaternion.Conjugate(qTotal);

        int count = Math.Min(rig.Legs.Length, snap.LegCount);
        for (int i = 0; i < count; i++)
        {
            var ang = snap.LegAngles[i];
            if (!float.IsFinite(ang.HipPitch) || !float.IsFinite(ang.HipRoll) ||
                !float.IsFinite(ang.KneeFlex) || !float.IsFinite(ang.HockFlex) ||
                !float.IsFinite(ang.AnklePitch))
            {
                continue;
            }
            ApplyWalkerLegFk(rig, i, in ang, bodyRotInv, snap.FootNormal[i], snap.IsDigitigrade, snap.IsArachnidUp);
        }

        string id = visual.ModelId;
        if (string.Equals(id, "manticore", StringComparison.OrdinalIgnoreCase))
        {
            AnimateManticoreTail(visual, st, relYaw, aimPitchRad, blend);
        }
        else if (string.Equals(id, "breaker", StringComparison.OrdinalIgnoreCase))
        {
            StepBreakerLinkages(visual, snap.LoadG[0], snap.LoadG[1], dt);
        }
    }

    private static void AnimateWalkerProceduralFallback(
        VehicleVisualInstance visual,
        RigState st,
        float forwardSpeed,
        float lateralSpeed,
        float verticalSpeed,
        float steerCmd,
        float relYaw,
        float aimPitchRad,
        bool isGrounded,
        bool isScrambling,
        float dt,
        float blend)
    {
        var rig = st.WalkerRig ??= InitWalkerRig(visual);
        if (rig is null)
        {
            if (string.Equals(visual.ModelId, "manticore", StringComparison.OrdinalIgnoreCase))
            {
                AnimateManticoreTail(visual, st, relYaw, aimPitchRad, blend);
            }
            ApplyFallbackHullRecoilTilt(visual, st);
            return;
        }

        var geom = rig.Geom;
        int n = Math.Min(rig.Legs.Length, geom.LegCount);
        float horizSpeed = MathF.Sqrt(forwardSpeed * forwardSpeed + lateralSpeed * lateralSpeed);
        float turnDrive = MathF.Abs(steerCmd) * 2.5f;
        bool isSpiderCrawl = geom.IsArachnidUp;
        bool airborneAtSpeed = !isGrounded && horizSpeed >= 1.5f;
        float motionDrive = isGrounded
            ? MathF.Max(horizSpeed, turnDrive)
            : (airborneAtSpeed ? horizSpeed : 0f);
        float maxSpecSpeed = MathF.Max(6.0f, visual.Package.MaxSpeed);
        float targetBlend = motionDrive > 0.25f
            ? (airborneAtSpeed ? Math.Clamp(horizSpeed / 6.0f, 0.55f, 1.0f) : Math.Clamp(motionDrive / 6.0f, 0.28f, 1.0f))
            : 0f;
        float blendRate = (!isGrounded && !airborneAtSpeed) ? MathF.Min(blend, 1.2f * dt) : blend;
        st.WalkBlend += (targetBlend - st.WalkBlend) * blendRate;

        if (isGrounded && motionDrive > 0.25f)
        {
            float freqHz;
            if (isSpiderCrawl)
            {
                // Single-owner constant alternating-diagonal spider cadence (no speed-gaiting or trot speedup).
                freqHz = WalkerLocomotion.SpiderCrawlCadenceHz;
            }
            else
            {
                float maxFreqHz = WalkerLocomotion.ComputeMaxCycleFreqHz(geom, 1f, isSprinting: horizSpeed > maxSpecSpeed * 0.45f);
                float minFreqHz = geom.LegCount >= 4 ? 1.08f : 0.72f;
                freqHz = WalkerLocomotion.ComputeTargetCycleFreqHz(geom, 1f, motionDrive, maxSpecSpeed, minFreqHz, maxFreqHz);
            }
            st.WalkCyclePhase = MathF.IEEERemainder(st.WalkCyclePhase + MathF.Tau * freqHz * dt, MathF.Tau);
        }

        float walkBlend = st.WalkBlend;
        float bob = isSpiderCrawl
            ? 0f
            : walkBlend * 0.08f * geom.ModelRideHeight * (0.5f - 0.5f * MathF.Cos(2f * st.WalkCyclePhase));
        float leanPitch = (isSpiderCrawl
            ? (isScrambling ? 0.045f : 0f)
            : walkBlend * Math.Clamp(forwardSpeed / 22f, -0.07f, 0.09f) + (isScrambling ? 0.045f : 0f)) + st.HullRecoilPitchRad;
        float leanRoll = (isSpiderCrawl
            ? 0f
            : walkBlend * Math.Clamp(-lateralSpeed / 26f - steerCmd * 0.04f, -0.06f, 0.06f)) + st.HullRecoilRollRad;
        if (st.HullRecoilPitchRad == 0f && st.HullRecoilRollRad == 0f) st.HullRecoilDirty = false;
        var pelvisOffset = new System.Numerics.Vector3(0f, -bob - (isScrambling ? 0.08f : 0f), 0f);

        var qLean = System.Numerics.Quaternion.CreateFromYawPitchRoll(0f, leanPitch, leanRoll);
        Basis leanBasis = new Basis(new Quaternion(qLean.X, qLean.Y, qLean.Z, qLean.W));
        visual.ModelRoot.Transform = new Transform3D(leanBasis, ToGodot(pelvisOffset)) * rig.RestModelTransform;
        var qInv = System.Numerics.Quaternion.Conjugate(qLean);

        float fwdDir = horizSpeed > 0.25f ? forwardSpeed / horizSpeed : 1f;
        float latDir = horizSpeed > 0.25f ? lateralSpeed / horizSpeed : 0f;
        // Scale stride proportionally across the full speed range up to biomechanical leg reach.
        float speedNorm = Math.Clamp(horizSpeed / maxSpecSpeed, 0f, 1f);
        float strideReachScale = 0.55f + 0.45f * MathF.Sqrt(speedNorm);
        float maxBiomechStep = MathF.Min(geom.MaxStepRadius * 0.78f, geom.Legs[0].MaxLegReach * 0.52f);
        float stepAmp = walkBlend * maxBiomechStep * strideReachScale;
        float liftAmp = walkBlend * MathF.Min(0.85f, geom.SwingArcHeight * (0.75f + 0.25f * speedNorm));
        float turnAmp = horizSpeed <= 0.6f && MathF.Abs(steerCmd) > 0.05f
            ? walkBlend * Math.Clamp(steerCmd, -1f, 1f) * MathF.Min(geom.MaxStepRadius * 0.35f, 0.75f)
            : 0f;

        for (int i = 0; i < n; i++)
        {
            var legSpec = geom.Legs[i];
            float legPhaseOff = n == 2
                ? (i == 0 ? 0f : MathF.PI)
                : ((i == 0 || i == 3) ? 0f : MathF.PI);
            float phi = st.WalkCyclePhase + legPhaseOff;
            float stride;
            float lift;
            if (airborneAtSpeed)
            {
                float descT = Math.Clamp((-verticalSpeed + 0.4f) / 4.2f, 0f, 1f);
                float ascT = 1f - descT;
                bool isLeadLeg = n == 2
                    ? (MathF.Sin(st.WalkCyclePhase) >= 0f ? i == 0 : i == 1)
                    : i < 2;
                float maxAirHoriz = isSpiderCrawl
                    ? MathF.Min(legSpec.MaxLegReach * 0.42f, 1.35f)
                    : MathF.Min(legSpec.MaxLegReach * 0.62f, geom.MaxStepRadius * 0.72f);
                float airRunBlend = Math.Clamp((horizSpeed - 1.5f) / 6.0f, 0f, 1f);
                float fwdAsc = isLeadLeg ? +0.52f * maxAirHoriz : -0.56f * maxAirHoriz;
                float fwdDesc = isLeadLeg ? (n == 2 ? +0.72f : +0.58f) * maxAirHoriz : -0.50f * maxAirHoriz;
                stride = (fwdAsc * ascT + fwdDesc * descT) * airRunBlend;
                float liftAsc = isLeadLeg ? +0.20f * geom.ModelRideHeight : -0.02f * geom.ModelRideHeight;
                float liftDesc = isLeadLeg ? -0.08f * geom.ModelRideHeight : +0.12f * geom.ModelRideHeight;
                lift = (liftAsc * ascT + liftDesc * descT) * airRunBlend;
            }
            else if (isSpiderCrawl)
            {
                // Match WalkerLocomotion alternating-diagonal stance/swing duty split exactly.
                float u01 = (phi / MathF.Tau) % 1f;
                if (u01 < 0f) u01 += 1f;
                float duty = WalkerLocomotion.SpiderCrawlDuty;
                if (u01 < duty)
                {
                    float uStance = u01 / duty;
                    stride = stepAmp * (1f - 2f * uStance);
                    lift = 0f;
                }
                else
                {
                    float uSwing = (u01 - duty) / MathF.Max(0.05f, 1f - duty);
                    float sCurve = uSwing * uSwing * (3f - 2f * uSwing);
                    stride = stepAmp * (-1f + 2f * sCurve);
                    lift = liftAmp * WalkerLocomotion.ComputeSwingEnvelope(uSwing);
                }
            }
            else
            {
                float sinPhi = MathF.Sin(phi);
                float cosPhi = MathF.Cos(phi);
                stride = stepAmp * sinPhi;
                lift = cosPhi > 0f ? liftAmp * MathF.Pow(cosPhi, 0.85f) : 0f;
            }
            float turnSin = isSpiderCrawl ? (stepAmp > 1e-4f ? stride / stepAmp : 0f) : MathF.Sin(phi);
            float tangX = -legSpec.RestFootXZ.Y;
            float tangZ = legSpec.RestFootXZ.X;
            float tangLen = MathF.Sqrt(tangX * tangX + tangZ * tangZ);
            float turnOffX = tangLen > 1e-4f ? (tangX / tangLen) * turnAmp * turnSin : 0f;
            float turnOffZ = tangLen > 1e-4f ? (tangZ / tangLen) * turnAmp * turnSin : 0f;

            var hipModel = new System.Numerics.Vector3(0f, geom.ModelRideHeight, 0f) +
                pelvisOffset +
                System.Numerics.Vector3.Transform(legSpec.HipInCom, qLean);
            // Local +X is vehicle left while right = (-fwd.Z, 0, fwd.X) points along -X,
            // so positive lateralSpeed (moving right) steps along -X during swing.
            var soleModel = new System.Numerics.Vector3(
                legSpec.RestFootXZ.X - latDir * stride + turnOffX,
                lift,
                legSpec.RestFootXZ.Y + fwdDir * stride + turnOffZ);
            var ankleModel = soleModel + System.Numerics.Vector3.UnitY * legSpec.AnkleH;

            var delta = ankleModel - hipModel;
            float dLen = delta.Length();
            float maxR = legSpec.MaxLegReach * 0.96f;
            if (dLen > maxR && dLen > 1e-4f)
            {
                ankleModel = hipModel + delta * (maxR / dLen);
            }
            else if (dLen < legSpec.MinLegReach && dLen > 1e-4f)
            {
                ankleModel = hipModel + delta * (legSpec.MinLegReach / dLen);
            }

            var ang = RustToDust.Ymir.WalkerLocomotion.SolveLegTargetAngles(
                geom,
                scale: 1f,
                legIdx: i,
                hipWorld: hipModel,
                qBody: qLean,
                ankleWorld: ankleModel,
                footNormalWorld: System.Numerics.Vector3.UnitY,
                swingToePitch: lift > 0.02f ? -0.15f : 0f);
            ApplyWalkerLegFk(rig, i, in ang, qInv, System.Numerics.Vector3.UnitY, geom.IsDigitigrade, geom.IsArachnidUp);
        }

        string id = visual.ModelId;
        if (string.Equals(id, "manticore", StringComparison.OrdinalIgnoreCase))
        {
            AnimateManticoreTail(visual, st, relYaw, aimPitchRad, blend);
        }
        else if (string.Equals(id, "breaker", StringComparison.OrdinalIgnoreCase))
        {
            float loadL = 0.9f - 0.7f * MathF.Max(0f, MathF.Cos(st.WalkCyclePhase)) * walkBlend;
            float loadR = 0.9f - 0.7f * MathF.Max(0f, MathF.Cos(st.WalkCyclePhase + MathF.PI)) * walkBlend;
            StepBreakerLinkages(visual, loadL, loadR, dt);
        }
    }

    private static void ApplyWalkerLegFk(
        WalkerVisualRig rig,
        int legIdx,
        in WalkerLegAngles ang,
        System.Numerics.Quaternion bodyRotInv,
        System.Numerics.Vector3 footNormalWorld,
        bool isDigitigrade,
        bool isArachnidUp)
    {
        var legRig = rig.Legs[legIdx];
        var legSpec = rig.Geom.Legs[legIdx];

        Vector3 footNormModel = ToGodot(System.Numerics.Vector3.Transform(footNormalWorld, bodyRotInv));
        footNormModel = footNormModel.LengthSquared() > 1e-6f ? footNormModel.Normalized() : Vector3.Up;

        Vector3 r0 = ToGodot(legSpec.LegRight0);
        Vector3 f0 = ToGodot(legSpec.LegFwd0);

        Basis curModelBasis = Basis.Identity;

        if (isArachnidUp)
        {
            float coxaYaw = ang.HipRoll;
            Vector3 legOut = (f0 * MathF.Cos(coxaYaw) + r0 * MathF.Sin(coxaYaw)).Normalized();
            Vector3 legRight = (r0 * MathF.Cos(coxaYaw) - f0 * MathF.Sin(coxaYaw)).Normalized();

            if (legRig.Coxa is { } coxaSeg)
            {
                Basis coxaBasis = BasisFromDownAndRight(-legOut, Vector3.Up.Cross(legOut)) * coxaSeg.QOffset;
                curModelBasis = ApplySegmentModelBasis(coxaSeg, curModelBasis, coxaBasis);
            }

            Vector3 s1Dir = (legOut * MathF.Cos(ang.HipPitch) + Vector3.Up * MathF.Sin(ang.HipPitch)).Normalized();
            float s2Elev = ang.HipPitch - ang.KneeFlex;
            Vector3 s2Dir = (legOut * MathF.Cos(s2Elev) + Vector3.Up * MathF.Sin(s2Elev)).Normalized();

            Basis thighBasis = BasisFromDownAndRight(s1Dir, legRight) * legRig.Thigh.QOffset;
            curModelBasis = ApplySegmentModelBasis(legRig.Thigh, curModelBasis, thighBasis);

            Basis shinBasis = BasisFromDownAndRight(s2Dir, legRight) * legRig.Shin.QOffset;
            curModelBasis = ApplySegmentModelBasis(legRig.Shin, curModelBasis, shinBasis);

            float lat = Math.Clamp(footNormModel.Dot(legRight), -0.85f, 0.85f);
            float planarMag = MathF.Sqrt(MathF.Max(0.01f, 1f - lat * lat));
            Vector3 footUp = (legRight * lat + (Vector3.Up * MathF.Cos(ang.AnklePitch) + legOut * MathF.Sin(ang.AnklePitch)) * planarMag).Normalized();
            Basis footBasis = BasisFromDownAndRight(-footUp, legRight) * legRig.Foot.QOffset;
            ApplySegmentModelBasis(legRig.Foot, curModelBasis, footBasis);
        }
        else
        {
            float hipRoll = ang.HipRoll;
            Vector3 legRight = (r0 * MathF.Cos(hipRoll) + Vector3.Up * MathF.Sin(hipRoll)).Normalized();
            Vector3 downTilted = (-Vector3.Up * MathF.Cos(hipRoll) + r0 * MathF.Sin(hipRoll)).Normalized();

            Vector3 thighDir = (downTilted * MathF.Cos(ang.HipPitch) + f0 * MathF.Sin(ang.HipPitch)).Normalized();
            float shinAngle = ang.HipPitch - ang.KneeFlex;
            Vector3 shinDir = (downTilted * MathF.Cos(shinAngle) + f0 * MathF.Sin(shinAngle)).Normalized();

            Basis thighBasis = BasisFromDownAndRight(thighDir, legRight) * legRig.Thigh.QOffset;
            curModelBasis = ApplySegmentModelBasis(legRig.Thigh, curModelBasis, thighBasis);

            Basis shinBasis = BasisFromDownAndRight(shinDir, legRight) * legRig.Shin.QOffset;
            curModelBasis = ApplySegmentModelBasis(legRig.Shin, curModelBasis, shinBasis);

            if (isDigitigrade && legRig.Cannon is { } cannonSeg)
            {
                float cannonAngle = shinAngle + ang.HockFlex;
                Vector3 cannonDir = (downTilted * MathF.Cos(cannonAngle) + f0 * MathF.Sin(cannonAngle)).Normalized();
                Basis cannonBasis = BasisFromDownAndRight(cannonDir, legRight) * cannonSeg.QOffset;
                curModelBasis = ApplySegmentModelBasis(cannonSeg, curModelBasis, cannonBasis);
            }

            float lat = Math.Clamp(footNormModel.Dot(r0), -0.85f, 0.85f);
            float planarMag = MathF.Sqrt(MathF.Max(0.01f, 1f - lat * lat));
            Vector3 footUp = (r0 * lat + (Vector3.Up * MathF.Cos(ang.AnklePitch) + f0 * MathF.Sin(ang.AnklePitch)) * planarMag).Normalized();
            Vector3 footRight = r0 - footUp * r0.Dot(footUp);
            footRight = footRight.LengthSquared() > 1e-6f ? footRight.Normalized() : legRight;
            Basis footBasis = BasisFromDownAndRight(-footUp, footRight) * legRig.Foot.QOffset;
            ApplySegmentModelBasis(legRig.Foot, curModelBasis, footBasis);
        }
    }

    private static Basis ApplySegmentModelBasis(SegmentBinding seg, Basis curBasisInModel, Basis targetBasisInModel)
    {
        for (int i = 0; i < seg.IntermediateBefore.Length; i++)
        {
            curBasisInModel *= seg.IntermediateBefore[i].Transform.Basis.Orthonormalized();
        }
        Basis localBasis = curBasisInModel.Inverse() * targetBasisInModel;
        seg.Node.Transform = new Transform3D(localBasis, seg.RestLocal.Origin);
        return targetBasisInModel;
    }

    private static WalkerVisualRig? InitWalkerRig(VehicleVisualInstance visual)
    {
        var geom = WalkerGeometrySpec.GetForChassis(visual.ModelId);
        string id = visual.ModelId.ToLowerInvariant();
        var legs = new WalkerLegBinding[geom.LegCount];

        for (int i = 0; i < geom.LegCount; i++)
        {
            string? coxaName = null;
            string thighName, shinName, footName;
            string? cannonName = null;

            switch (id)
            {
                case "breaker":
                {
                    string s = i == 0 ? "L" : "R";
                    thighName = $"Leg{s}.Hip";
                    shinName = $"Leg{s}.Shin";
                    footName = $"Leg{s}.Foot";
                    break;
                }
                case "paladin":
                {
                    string s = i == 0 ? "L" : "R";
                    thighName = $"Leg{s}.Upper";
                    shinName = $"Leg{s}.Lower";
                    footName = $"Leg{s}.Ankle";
                    break;
                }
                case "raptor":
                {
                    string s = i == 0 ? "L" : "R";
                    thighName = $"Leg{s}.Thigh";
                    shinName = $"Leg{s}.Shin";
                    cannonName = $"Leg{s}.Cannon";
                    footName = $"Foot{s}";
                    break;
                }
                case "spectre":
                {
                    string s = i == 0 ? "L" : "R";
                    thighName = $"Leg{s}.Thigh";
                    shinName = $"Leg{s}.Shin";
                    cannonName = $"Leg{s}.Cannon";
                    footName = $"Leg{s}.Ankle";
                    break;
                }
                case "kestrel":
                {
                    string s = i == 0 ? "L" : "R";
                    thighName = $"Leg{s}.Thigh";
                    shinName = $"Leg{s}.Shin";
                    footName = $"Leg{s}.Foot";
                    break;
                }
                case "manticore":
                {
                    string q = i switch { 0 => "FL", 1 => "FR", 2 => "BL", _ => "BR" };
                    coxaName = $"Leg{q}.Coxa";
                    thighName = $"Leg{q}.S1";
                    shinName = $"Leg{q}.S2";
                    footName = $"Foot{q}";
                    break;
                }
                case "bastion":
                {
                    string q = i switch { 0 => "fl", 1 => "fr", 2 => "rl", _ => "rr" };
                    thighName = $"Thigh.{q}";
                    shinName = $"Shin.{q}";
                    footName = $"Ankle.{q}";
                    break;
                }
                default:
                    return null;
            }

            if (visual.GetNamedNode(thighName) is not { } thighNode ||
                visual.GetNamedNode(shinName) is not { } shinNode ||
                visual.GetNamedNode(footName) is not { } footNode ||
                !visual.TryGetRestLocal(thighName, out var restThigh) ||
                !visual.TryGetRestLocal(shinName, out var restShin) ||
                !visual.TryGetRestLocal(footName, out var restFoot) ||
                !visual.TryGetRestModel(thighName, out var modelThigh) ||
                !visual.TryGetRestModel(shinName, out var modelShin) ||
                !visual.TryGetRestModel(footName, out var modelFoot))
            {
                return null;
            }

            Node3D? cannonNode = null;
            Transform3D restCannon = Transform3D.Identity;
            Transform3D modelCannon = Transform3D.Identity;
            if (cannonName is not null)
            {
                if (visual.GetNamedNode(cannonName) is not { } cn ||
                    !visual.TryGetRestLocal(cannonName, out restCannon) ||
                    !visual.TryGetRestModel(cannonName, out modelCannon))
                {
                    return null;
                }
                cannonNode = cn;
            }

            Node3D? coxaNode = null;
            Transform3D restCoxa = Transform3D.Identity;
            Transform3D modelCoxa = Transform3D.Identity;
            if (coxaName is not null &&
                visual.GetNamedNode(coxaName) is { } cxn &&
                visual.TryGetRestLocal(coxaName, out restCoxa) &&
                visual.TryGetRestModel(coxaName, out modelCoxa))
            {
                coxaNode = cxn;
            }

            Vector3 dirRestThigh = (modelShin.Origin - modelThigh.Origin).Normalized();
            Vector3 shinEndOrigin = cannonNode is not null ? modelCannon.Origin : modelFoot.Origin;
            Vector3 dirRestShin = (shinEndOrigin - modelShin.Origin).Normalized();
            Vector3 dirRestCannon = cannonNode is not null
                ? (modelFoot.Origin - modelCannon.Origin).Normalized()
                : Vector3.Down;

            Vector3 legRightRest = geom.IsArachnidUp
                ? dirRestThigh.Cross(Vector3.Up).Normalized()
                : ToGodot(geom.Legs[i].LegRight0);

            SegmentBinding? coxaBinding = null;
            if (coxaNode is not null)
            {
                Vector3 rad0 = new(modelFoot.Origin.X - modelThigh.Origin.X, 0f, modelFoot.Origin.Z - modelThigh.Origin.Z);
                rad0 = rad0.LengthSquared() > 1e-6f ? rad0.Normalized() : ToGodot(geom.Legs[i].LegFwd0);
                Basis fCoxaRest = BasisFromDownAndRight(-rad0, Vector3.Up.Cross(rad0));
                coxaBinding = new SegmentBinding
                {
                    Node = coxaNode,
                    RestLocal = restCoxa,
                    IntermediateBefore = BuildIntermediateChain(visual.ModelRoot, coxaNode),
                    QOffset = fCoxaRest.Inverse() * modelCoxa.Basis.Orthonormalized()
                };
            }

            var thighBinding = new SegmentBinding
            {
                Node = thighNode,
                RestLocal = restThigh,
                IntermediateBefore = BuildIntermediateChain(coxaNode ?? visual.ModelRoot, thighNode),
                QOffset = BasisFromDownAndRight(dirRestThigh, legRightRest).Inverse() * modelThigh.Basis.Orthonormalized()
            };

            var shinBinding = new SegmentBinding
            {
                Node = shinNode,
                RestLocal = restShin,
                IntermediateBefore = BuildIntermediateChain(thighNode, shinNode),
                QOffset = BasisFromDownAndRight(dirRestShin, legRightRest).Inverse() * modelShin.Basis.Orthonormalized()
            };

            SegmentBinding? cannonBinding = null;
            if (cannonNode is not null)
            {
                cannonBinding = new SegmentBinding
                {
                    Node = cannonNode,
                    RestLocal = restCannon,
                    IntermediateBefore = BuildIntermediateChain(shinNode, cannonNode),
                    QOffset = BasisFromDownAndRight(dirRestCannon, legRightRest).Inverse() * modelCannon.Basis.Orthonormalized()
                };
            }

            var footBinding = new SegmentBinding
            {
                Node = footNode,
                RestLocal = restFoot,
                IntermediateBefore = BuildIntermediateChain(cannonNode ?? shinNode, footNode),
                QOffset = BasisFromDownAndRight(Vector3.Down, legRightRest).Inverse() * modelFoot.Basis.Orthonormalized()
            };

            legs[i] = new WalkerLegBinding
            {
                Coxa = coxaBinding,
                Thigh = thighBinding,
                Shin = shinBinding,
                Cannon = cannonBinding,
                Foot = footBinding
            };
        }

        return new WalkerVisualRig
        {
            Geom = geom,
            Legs = legs,
            RestModelTransform = visual.ModelRoot.Transform
        };
    }

    private static Node3D[] BuildIntermediateChain(Node3D ancestorExclusive, Node3D childExclusive)
    {
        var list = new List<Node3D>(4);
        for (Node? cur = childExclusive.GetParent(); cur is Node3D n3d && !ReferenceEquals(cur, ancestorExclusive); cur = cur.GetParent())
        {
            list.Add(n3d);
        }
        list.Reverse();
        return list.ToArray();
    }

    private static Basis BasisFromDownAndRight(Vector3 downDir, Vector3 rightX)
    {
        Vector3 upY = -downDir.Normalized();
        Vector3 x = rightX - upY * rightX.Dot(upY);
        x = x.LengthSquared() > 1e-6f ? x.Normalized() : Vector3.Right;
        Vector3 z = x.Cross(upY).Normalized();
        x = upY.Cross(z).Normalized();
        return new Basis(x, upY, z);
    }

    private static Vector3 ToGodot(System.Numerics.Vector3 v) => new(v.X, v.Y, v.Z);

    private static void AnimateManticoreTail(
        VehicleVisualInstance visual,
        RigState st,
        float relYaw,
        float aimPitchRad,
        float blend)
    {
        if (visual.Joints.TryGetValue("joint.tail_yaw", out var tailYaw))
        {
            float targetTailYaw = Math.Clamp(relYaw, tailYaw.MinRad, tailYaw.MaxRad);
            st.TurretYawRad += (targetTailYaw - st.TurretYawRad) * blend;
            SetJointAngle(tailYaw, st.TurretYawRad);
        }

        float idleSway = MathF.Sin(st.ElapsedSeconds * 2.1f) * 0.05f;
        float pitchDrive = aimPitchRad * 0.5f + idleSway;

        if (visual.Joints.TryGetValue("joint.tail_s1", out var s1))
        {
            SetJointAngle(s1, Math.Clamp(pitchDrive * 0.45f, s1.MinRad, s1.MaxRad));
        }
        if (visual.Joints.TryGetValue("joint.tail_s2", out var s2))
        {
            SetJointAngle(s2, Math.Clamp(-pitchDrive * 0.65f, s2.MinRad, s2.MaxRad));
        }
        if (visual.Joints.TryGetValue("joint.tail_s3", out var s3))
        {
            SetJointAngle(s3, Math.Clamp(-pitchDrive * 0.55f, s3.MinRad, s3.MaxRad));
        }
        if (visual.Joints.TryGetValue("joint.tail_elev", out var elev))
        {
            SetJointAngle(elev, Math.Clamp(-aimPitchRad * 0.85f, elev.MinRad, elev.MaxRad));
        }
    }

    /// <summary>
    /// Steps Breaker's real oleo gas-spring struts, 2-link scissor torque knees, and telescoping recess rams
    /// from real Newtonian GRF per-leg load factors (<c>grfN / (0.5f * weightN)</c>).
    /// </summary>
    public static void StepBreakerLinkages(
        VehicleVisualInstance visual,
        float leftLoadG,
        float rightLoadG,
        float dt)
    {
        VehicleMechanismsRecord? mech = visual.Package.Mechanisms;
        if (mech is null || mech.Struts.Count == 0)
        {
            return;
        }

        RigState st = visual.RigState;
        BreakerMechRig rig = st.BreakerRig ??= InitBreakerRig(visual, mech);
        if (!rig.Initialized)
        {
            return;
        }

        float strideLoadL = Math.Clamp(leftLoadG, 0f, 3.5f);
        float strideLoadR = Math.Clamp(rightLoadG, 0f, 3.5f);

        // 1. Oleo gas-spring + asymmetric orifice damping (Brokkr mechrig.Model.strut_step)
        if (dt > 0f)
        {
            float stepDt = Math.Clamp(dt, 0.001f, 0.05f);
            for (int i = 0; i < mech.Struts.Count; i++)
            {
                var sr = mech.Struts[i];
                if (!rig.Struts.TryGetValue(sr.Name, out var ss))
                {
                    continue;
                }

                float load = string.Equals(sr.Side, "R", StringComparison.OrdinalIgnoreCase) ? strideLoadR : strideLoadL;
                float w = MathF.Tau * MathF.Max(0.1f, sr.Hertz);
                float column = 1.15f * MathF.Max(0.02f, sr.Travel);
                float h = stepDt / 16f;

                for (int sub = 0; sub < 16; sub++)
                {
                    float ratio = Math.Clamp(1f - ss.Compression / column, 0.08f, 2f);
                    float spring = w * w * column * (MathF.Pow(ratio, -1.3f) - 1f) / 1.3f;
                    float c = 2f * sr.DampingRatio * w * (ss.Velocity < 0f ? 1.3f : 1f);
                    ss.Velocity += h * (9.81f * load - spring - c * ss.Velocity);
                    ss.Compression += h * ss.Velocity;
                    if (ss.Compression < 0f || ss.Compression > sr.Travel)
                    {
                        ss.Compression = Math.Clamp(ss.Compression, 0f, sr.Travel);
                        ss.Velocity = 0f;
                    }
                }

                if (rig.OleoNodes.TryGetValue(sr.Dof, out var oleo))
                {
                    // LegL/R.Oleo local +Y points down toward the foot; compression slides up (-Y)
                    oleo.Node.Transform = new Transform3D(
                        oleo.RestLocal.Basis,
                        oleo.RestLocal.Origin + new Vector3(0f, -ss.Compression, 0f));
                }
            }
        }

        // 2. Scissor 2-link torque knees (LegL/R.TorqueUp, LegL/R.TorqueLow)
        for (int i = 0; i < rig.Scissors.Count; i++)
        {
            var sb = rig.Scissors[i];
            Transform3D forkInShin = sb.OleoNode.Transform * sb.OleoForkNode.Transform;
            Vector3 bInShin = forkInShin * sb.BInOleoFork;
            Vector3 apexInShin = SolveScissorApex(sb.AInShin, bInShin, sb.OutInShin, sb.Arm);

            Vector3 dirUp = apexInShin - sb.AInShin;
            if (dirUp.LengthSquared() > 1e-8f)
            {
                Quaternion qUp = ShortestArcQuat(sb.DirUp0InShin, dirUp.Normalized());
                Basis rotUp = new Basis(qUp);
                sb.UpperNode.Transform = new Transform3D(rotUp, sb.AInShin - rotUp * sb.AInShin) * sb.RestLocalUp;
            }

            Vector3 apexInFork = forkInShin.Inverse() * apexInShin;
            Vector3 dirLow = apexInFork - sb.BInOleoFork;
            if (dirLow.LengthSquared() > 1e-8f)
            {
                Quaternion qLow = ShortestArcQuat(sb.DirLow0InOleoFork, dirLow.Normalized());
                Basis rotLow = new Basis(qLow);
                sb.LowerNode.Transform = new Transform3D(rotLow, sb.BInOleoFork - rotLow * sb.BInOleoFork) * sb.RestLocalLow;
            }
        }

        // 3. Telescoping recess hydraulic rams (LegL/R.RecessRam0/1)
        for (int i = 0; i < rig.Rams.Count; i++)
        {
            var rb = rig.Rams[i];
            Transform3D forkInShin = rb.OleoNode.Transform * rb.OleoForkNode.Transform;
            Transform3D footInLug = rb.LugNode.Transform.Inverse() * forkInShin * rb.FootNode.Transform;
            Vector3 bInLug = footInLug * rb.BPosInFoot;
            Vector3 span = bInLug - rb.APosInLug;
            if (span.LengthSquared() > 1e-8f)
            {
                Quaternion qRam = ShortestArcQuat(rb.WantDir0InLug, span.Normalized());
                rb.RamNode.Transform = new Transform3D(new Basis(qRam) * rb.RestLocalRam.Basis, rb.RestLocalRam.Origin);
            }
        }
    }

    private static BreakerMechRig InitBreakerRig(VehicleVisualInstance visual, VehicleMechanismsRecord mech)
    {
        var rig = new BreakerMechRig();

        foreach (var sr in mech.Struts)
        {
            float w = MathF.Tau * MathF.Max(0.1f, sr.Hertz);
            float col = 1.15f * MathF.Max(0.02f, sr.Travel);
            float xRest = col * (1f - MathF.Pow(1f + 1.3f * 9.81f * 1.0f / (w * w * col), -1f / 1.3f));
            rig.Struts[sr.Name] = new StrutState
            {
                Compression = Math.Clamp(xRest, 0f, sr.Travel),
                Velocity = 0f
            };

            if (visual.GetNamedNode(sr.Dof) is { } oNode && visual.TryGetRestLocal(sr.Dof, out var oRest))
            {
                rig.OleoNodes[sr.Dof] = (oNode, oRest);
            }
        }

        foreach (var sc in mech.Scissors)
        {
            string side = sc.Name.StartsWith("LegR", StringComparison.Ordinal) ? "R" : "L";
            string upName = $"Leg{side}.TorqueUp";
            string lowName = $"Leg{side}.TorqueLow";
            string shinName = $"Leg{side}.Shin";
            string oleoName = $"Leg{side}.Oleo";
            string forkName = $"Leg{side}.OleoFork";

            if (visual.GetNamedNode(upName) is not { } upNode ||
                visual.GetNamedNode(lowName) is not { } lowNode ||
                visual.GetNamedNode(shinName) is not { } shinNode ||
                visual.GetNamedNode(oleoName) is not { } oleoNode ||
                visual.GetNamedNode(forkName) is not { } forkNode ||
                !visual.TryGetRestLocal(upName, out var restUp) ||
                !visual.TryGetRestLocal(lowName, out var restLow) ||
                !visual.TryGetRestModel(shinName, out var shinRestModel) ||
                !visual.TryGetRestModel(forkName, out var forkRestModel) ||
                sc.APos is null || sc.BPos is null || sc.OutDir is null)
            {
                continue;
            }

            Vector3 aModel = new(sc.APos[0], sc.APos[1], sc.APos[2]);
            Vector3 bModel = new(sc.BPos[0], sc.BPos[1], sc.BPos[2]);
            Vector3 outModel = new(sc.OutDir[0], sc.OutDir[1], sc.OutDir[2]);

            Transform3D shinInv = shinRestModel.Inverse();
            Transform3D forkInv = forkRestModel.Inverse();

            Vector3 aInShin = shinInv * aModel;
            Vector3 bRestInShin = shinInv * bModel;
            Vector3 bInFork = forkInv * bModel;
            Vector3 outInShin = (shinInv.Basis * outModel).Normalized();

            Vector3 apex0InShin = SolveScissorApex(aInShin, bRestInShin, outInShin, sc.Arm);
            Vector3 apex0InFork = (forkRestModel.Inverse() * shinRestModel) * apex0InShin;

            Vector3 dirUp0 = (apex0InShin - aInShin).Normalized();
            Vector3 dirLow0 = (apex0InFork - bInFork).Normalized();

            rig.Scissors.Add(new ScissorBinding
            {
                UpperNode = upNode,
                LowerNode = lowNode,
                ShinNode = shinNode,
                OleoNode = oleoNode,
                OleoForkNode = forkNode,
                RestLocalUp = restUp,
                RestLocalLow = restLow,
                AInShin = aInShin,
                BInOleoFork = bInFork,
                OutInShin = outInShin,
                Arm = sc.Arm,
                DirUp0InShin = dirUp0,
                DirLow0InOleoFork = dirLow0
            });
        }

        foreach (var r in mech.Rams)
        {
            string side = r.Name.StartsWith("LegR", StringComparison.Ordinal) ? "R" : "L";
            char idxChar = r.Name[^1];
            string lugName = $"Leg{side}.RamLugA{idxChar}";
            string oleoName = $"Leg{side}.Oleo";
            string forkName = $"Leg{side}.OleoFork";
            string footName = $"Leg{side}.Foot";

            if (visual.GetNamedNode(r.Name) is not { } ramNode ||
                visual.GetNamedNode(lugName) is not { } lugNode ||
                visual.GetNamedNode(oleoName) is not { } oleoNode ||
                visual.GetNamedNode(forkName) is not { } forkNode ||
                visual.GetNamedNode(footName) is not { } footNode ||
                !visual.TryGetRestLocal(r.Name, out var restRam) ||
                !visual.TryGetRestModel(lugName, out var lugRestModel) ||
                !visual.TryGetRestModel(footName, out var footRestModel) ||
                r.BPos is null)
            {
                continue;
            }

            Vector3 bModel = new(r.BPos[0], r.BPos[1], r.BPos[2]);
            Vector3 aInLug = restRam.Origin;
            Vector3 bInLug0 = lugRestModel.Inverse() * bModel;
            Vector3 bInFoot = footRestModel.Inverse() * bModel;
            Vector3 want0 = (bInLug0 - aInLug).Normalized();

            rig.Rams.Add(new RamBinding
            {
                RamNode = ramNode,
                LugNode = lugNode,
                OleoNode = oleoNode,
                OleoForkNode = forkNode,
                FootNode = footNode,
                RestLocalRam = restRam,
                APosInLug = aInLug,
                BPosInFoot = bInFoot,
                WantDir0InLug = want0
            });
        }

        rig.Initialized = rig.Struts.Count > 0;
        return rig;
    }

    private static Vector3 SolveScissorApex(Vector3 a, Vector3 b, Vector3 outDir, float arm)
    {
        Vector3 u = b - a;
        float d = u.Length();
        if (d < 1e-5f)
        {
            return (a + b) * 0.5f + outDir * arm;
        }
        u /= d;
        Vector3 oFlat = outDir - u * outDir.Dot(u);
        oFlat = oFlat.LengthSquared() > 1e-6f ? oFlat.Normalized() : Vector3.Back;
        float h = MathF.Sqrt(MathF.Max(arm * arm - (d * 0.5f) * (d * 0.5f), 0f));
        return (a + b) * 0.5f + oFlat * h;
    }

    private static void SetJointAngle(VehicleVisualInstance.BoundJoint j, float angleRad)
    {
        if (!GodotObject.IsInstanceValid(j.Node) || !float.IsFinite(angleRad))
        {
            return;
        }
        Basis delta = new Basis(j.AxisInParent, angleRad);
        j.Node.Transform = new Transform3D(delta * j.RestLocal.Basis, j.RestLocal.Origin);
    }

    private static Quaternion ShortestArcQuat(Vector3 from, Vector3 to)
    {
        float dot = Math.Clamp(from.Dot(to), -1f, 1f);
        if (dot > 0.99999f)
        {
            return Quaternion.Identity;
        }
        if (dot < -0.99999f)
        {
            Vector3 ortho = MathF.Abs(from.X) < 0.8f ? Vector3.Right : Vector3.Up;
            Vector3 axis = from.Cross(ortho).Normalized();
            return new Quaternion(axis, MathF.PI);
        }
        Vector3 cross = from.Cross(to);
        return new Quaternion(cross.X, cross.Y, cross.Z, 1f + dot).Normalized();
    }

    private static float Sanitize(float v, float fallback, float min, float max) =>
        float.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;

    private static Vector3 SanitizeVec(Vector3 v) =>
        new(
            float.IsFinite(v.X) ? v.X : 0f,
            float.IsFinite(v.Y) ? v.Y : 0f,
            float.IsFinite(v.Z) ? v.Z : 0f);
}
