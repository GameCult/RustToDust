using System;
using System.Collections.Generic;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client.Tests;

/// <summary>
/// Headless verification probe for Cut 44b:
/// - Confirms TryGetMountedWeaponAnchors returns valid orthonormal muzzle/breech transforms and
///   brakeRightWorld distinct from torso center for Paladin, Jackal, Ferret, and Manticore.
/// - Confirms TriggerWeaponRecoil drives smooth spring-damper barrel kickback along -forward,
///   subtle chassis suspension pitch/roll impulse, and drift-free decay back to exact zero.
/// </summary>
public partial class Cut44bAnchorRecoilProbe : Node3D
{
    private static readonly string[] TargetChassis = { "paladin", "jackal", "ferret", "manticore" };
    private readonly List<string> _failures = new();

    public override void _Ready()
    {
        try
        {
            using var cache = new VehicleAssetCache();
            foreach (string chassisId in TargetChassis)
            {
                VerifyChassis(cache, chassisId);
            }
        }
        catch (Exception ex)
        {
            Check(false, ex.ToString());
        }

        if (_failures.Count == 0)
        {
            GD.Print("CUT44B PROBE PASS");
            GetTree().Quit(0);
        }
        else
        {
            foreach (string f in _failures)
            {
                GD.PushError("CUT44B PROBE FAIL: " + f);
            }
            GetTree().Quit(1);
        }
    }

    private void VerifyChassis(VehicleAssetCache cache, string chassisId)
    {
        ChassisSpec spec = Catalog.TryGetPackage(chassisId)?.ToChassisSpec()
            ?? throw new InvalidOperationException($"Missing chassis spec '{chassisId}'.");
        var vis = VehicleVisualInstance.Create(cache, chassisId, VehicleVisualRole.Player);
        AddChild(vis.Root);
        var grid = Catalog.CreateWithDefaultLoadout(spec);
        vis.SyncMountedGear(grid);

        var idleInput = new VehicleRigDriveInput(
            Velocity: Vector3.Zero,
            Yaw: 0f,
            AimYawWorld: 0f,
            AimPitchDeg: 0f,
            SteerCmd: 0f,
            ThrottleCmd: 0f,
            VerticalThrottleCmd: 0f,
            EngineThermalPerf: 1f,
            DeltaTime: 1f / 120f);

        // Settle rig pose at idle
        for (int i = 0; i < 30; i++)
        {
            VehicleRigAnimator.Update(vis, in idleInput, Basis.Identity);
        }

        int weaponChecked = 0;
        string? firstWeaponHp = null;
        Vector3 torsoWorld = vis.Root.GlobalPosition;

        foreach (var mounted in grid.Mounted)
        {
            if (mounted.Spec.Kind != HardpointKind.Weapon)
            {
                continue;
            }

            string hpId = mounted.HardpointId;
            bool ok = vis.TryGetMountedWeaponAnchors(
                hpId,
                out Transform3D muzzleXf,
                out Transform3D breechXf,
                out Vector3 brakeRight);
            Check(ok, $"{chassisId}.{hpId}: TryGetMountedWeaponAnchors returned false for weapon '{mounted.Spec.Id}'");
            if (!ok)
            {
                continue;
            }

            bool okMuzzle = vis.TryGetMountedWeaponMuzzleWorld(hpId, out Vector3 muzzleOnly);
            Check(okMuzzle && muzzleOnly.DistanceTo(muzzleXf.Origin) < 1e-4f,
                $"{chassisId}.{hpId}: TryGetMountedWeaponMuzzleWorld mismatch ({muzzleOnly} vs {muzzleXf.Origin})");

            Check(IsFinite(muzzleXf.Origin) && IsFinite(breechXf.Origin) && IsFinite(brakeRight),
                $"{chassisId}.{hpId}: non-finite anchor values");

            float distFromTorso = muzzleXf.Origin.DistanceTo(torsoWorld);
            float breechDistFromTorso = breechXf.Origin.DistanceTo(torsoWorld);
            float det = muzzleXf.Basis.Determinant();
            Vector3 fwd = muzzleXf.Basis.Z;
            float muzzleAhead = (muzzleXf.Origin - breechXf.Origin).Dot(fwd);
            float rightOrtho = MathF.Abs(brakeRight.Dot(fwd));

            GD.Print($"CUT44B {chassisId}.{hpId} ({mounted.Spec.Id}): muzzle={muzzleXf.Origin} breech={breechXf.Origin} distTorso={distFromTorso:F3}m ahead={muzzleAhead:F3}m det={det:F3}");

            Check(distFromTorso > 0.35f,
                $"{chassisId}.{hpId}: muzzle too close to torso origin ({distFromTorso:F3}m)");
            Check(breechDistFromTorso > 0.15f || distFromTorso > 0.50f,
                $"{chassisId}.{hpId}: both breech and muzzle suspiciously close to torso origin");
            Check(muzzleAhead > 0.05f,
                $"{chassisId}.{hpId}: expected muzzle ahead of breech along forward axis, got {muzzleAhead:F3}m");
            Check(MathF.Abs(det - 1f) < 0.01f,
                $"{chassisId}.{hpId}: expected proper right-handed basis (det=1), got {det:F3}");
            Check(rightOrtho < 0.01f && MathF.Abs(brakeRight.Length() - 1f) < 0.01f,
                $"{chassisId}.{hpId}: expected unit orthogonal brakeRightWorld, len={brakeRight.Length():F3} dot={rightOrtho:F4}");

            firstWeaponHp ??= hpId;
            weaponChecked++;
        }

        Check(weaponChecked > 0, $"{chassisId}: expected at least 1 mounted weapon hardpoint");

        if (firstWeaponHp is not null)
        {
            Node3D gearNode = vis.GetMountedGearNode(firstWeaponHp)!;
            Transform3D restGearLocal = gearNode.Transform;
            vis.TryGetMountedWeaponAnchors(firstWeaponHp, out Transform3D restMuzzleXf, out _, out _);
            Vector3 restFwd = restMuzzleXf.Basis.Z;
            bool hasSwayingTail = string.Equals(chassisId, "manticore", StringComparison.OrdinalIgnoreCase) &&
                                 string.Equals(firstWeaponHp, "hp.weapon.tail", StringComparison.Ordinal);

            // Verify zero recoil drift while idle across 60 frames
            for (int i = 0; i < 60; i++)
            {
                VehicleRigAnimator.Update(vis, in idleInput, Basis.Identity);
            }
            float gearIdleDrift = gearNode.Transform.Origin.DistanceTo(restGearLocal.Origin);
            Check(gearIdleDrift < 1e-4f && !vis.RigState.HasActiveRecoil,
                $"{chassisId}.{firstWeaponHp}: idle gear drift detected ({gearIdleDrift:F5}m)");
            if (!hasSwayingTail)
            {
                vis.TryGetMountedWeaponAnchors(firstWeaponHp, out Transform3D afterIdleMuzzleXf, out _, out _);
                float idleDrift = afterIdleMuzzleXf.Origin.DistanceTo(restMuzzleXf.Origin);
                Check(idleDrift < 1e-3f,
                    $"{chassisId}.{firstWeaponHp}: idle world muzzle drift detected ({idleDrift:F5}m)");
            }

            // Trigger forward recoil impulse
            vis.TriggerWeaponRecoil(firstWeaponHp, impulseNorm: 0.9f, dirWorld: restFwd);
            Check(vis.RigState.HasActiveRecoil, $"{chassisId}.{firstWeaponHp}: expected HasActiveRecoil after TriggerWeaponRecoil");

            float maxBarrelMeters = 0f;
            float maxWorldBackMeters = 0f;
            float maxHullPitchAbs = 0f;
            int peakFrame = -1;
            float frame1Barrel = 0f;
            for (int f = 0; f < 180; f++)
            {
                VehicleRigAnimator.Update(vis, in idleInput, Basis.Identity);
                float barrelDisp = gearNode.Transform.Origin.DistanceTo(restGearLocal.Origin);
                vis.TryGetMountedWeaponAnchors(firstWeaponHp, out Transform3D liveMuzzleXf, out _, out _);
                float worldBack = (restMuzzleXf.Origin - liveMuzzleXf.Origin).Dot(restFwd);
                if (f == 0) frame1Barrel = barrelDisp;
                if (barrelDisp > maxBarrelMeters)
                {
                    maxBarrelMeters = barrelDisp;
                    peakFrame = f;
                }
                if (worldBack > maxWorldBackMeters) maxWorldBackMeters = worldBack;
                maxHullPitchAbs = MathF.Max(maxHullPitchAbs, MathF.Abs(vis.RigState.HullRecoilPitchRad));
            }

            float gearSettleDrift = gearNode.Transform.Origin.DistanceTo(restGearLocal.Origin);
            vis.TryGetMountedWeaponAnchors(firstWeaponHp, out Transform3D settledMuzzleXf, out _, out _);
            float worldSettleDrift = settledMuzzleXf.Origin.DistanceTo(restMuzzleXf.Origin);

            GD.Print($"CUT44B RECOIL {chassisId}.{firstWeaponHp}: f1Barrel={frame1Barrel:F4}m peakBarrel={maxBarrelMeters:F4}m@f{peakFrame} peakWorldBack={maxWorldBackMeters:F4}m maxHullPitch={maxHullPitchAbs:F4}rad gearSettleDrift={gearSettleDrift:F5}m worldSettleDrift={worldSettleDrift:F5}m activeAfter={vis.RigState.HasActiveRecoil}");

            Check(frame1Barrel > 0.005f && frame1Barrel < maxBarrelMeters,
                $"{chassisId}.{firstWeaponHp}: expected smooth spring kickback (no frame-0 teleport), f1={frame1Barrel:F4}m peak={maxBarrelMeters:F4}m");
            Check(maxBarrelMeters >= 0.08f && maxBarrelMeters <= 0.50f,
                $"{chassisId}.{firstWeaponHp}: expected peak barrel kickback ~0.08-0.50m, got {maxBarrelMeters:F4}m");
            Check(peakFrame >= 2 && peakFrame <= 18,
                $"{chassisId}.{firstWeaponHp}: expected recoil peak around 2-18 frames @ 120Hz, got f{peakFrame}");
            Check(maxHullPitchAbs > 0.005f && maxHullPitchAbs <= 0.09f,
                $"{chassisId}.{firstWeaponHp}: expected subtle hull pitch impulse, got {maxHullPitchAbs:F4}rad");
            Check(!vis.RigState.HasActiveRecoil && gearSettleDrift < 1e-4f,
                $"{chassisId}.{firstWeaponHp}: expected gear recoil to settle cleanly to exact rest, active={vis.RigState.HasActiveRecoil} gearDrift={gearSettleDrift:F5}m");
            if (!hasSwayingTail)
            {
                Check(worldSettleDrift < 1e-3f,
                    $"{chassisId}.{firstWeaponHp}: expected world muzzle to settle cleanly to rest, drift={worldSettleDrift:F5}m");
            }

            // Off-axis lateral recoil produces hull roll impulse and decays cleanly
            vis.TriggerWeaponRecoil(firstWeaponHp, impulseNorm: 0.7f, dirWorld: Vector3.Right);
            float maxHullRollAbs = 0f;
            for (int f = 0; f < 180; f++)
            {
                VehicleRigAnimator.Update(vis, in idleInput, Basis.Identity);
                maxHullRollAbs = MathF.Max(maxHullRollAbs, MathF.Abs(vis.RigState.HullRecoilRollRad));
            }
            Check(maxHullRollAbs > 0.004f && !vis.RigState.HasActiveRecoil,
                $"{chassisId}.{firstWeaponHp}: expected off-axis roll impulse + clean settle, maxRoll={maxHullRollAbs:F4}rad active={vis.RigState.HasActiveRecoil}");
        }

        RemoveChild(vis.Root);
        vis.Root.QueueFree();
    }

    private void Check(bool cond, string msg)
    {
        if (!cond) _failures.Add(msg);
    }

    private static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
