using System;
using System.Numerics;
using RustToDust.Client;
using RustToDust.Core;
using Xunit;

namespace RustToDust.Tests;

public sealed class ChaseCamClearanceTests
{
    private static readonly string[] RequiredChassisIds =
    {
        "paladin",
        "kestrel",
        "bastion",
        "spectre",
        "raptor",
        "manticore",
        "breaker",
        "ferret",
        "ironclad",
        "anvil"
    };

    [Fact]
    public void FollowCamera_ClearsChassisTopAndDorsalGear_AcrossWalkersAndLowChassis_AtLevelAndPlus10Up()
    {
        Vector3 contenderPos = new(0f, 10f, 0f);
        float[] pitchDegs = { 0f, -10f }; // 0 = level, -10 = aiming +10 deg up
        float[] gearOffsets = { 0f, 1.5f };

        foreach (string id in RequiredChassisIds)
        {
            ChassisSpec spec = Catalog.ChassisById[id];
            float chassisTopY = contenderPos.Y + spec.HalfHeight;

            foreach (float gearOffset in gearOffsets)
            {
                float fullTopY = chassisTopY + gearOffset;

                foreach (float pitchDeg in pitchDegs)
                {
                    FollowCameraRigState rig = default;
                    float pitchRad = pitchDeg * (MathF.PI / 180f);
                    rig.Reset(pitchRad, initialPodBlend: 0f);

                    var input = new FollowCameraInput(
                        ContenderPos: contenderPos,
                        IsInDropPod: false,
                        ChassisId: spec.Id,
                        HalfWidth: spec.HalfWidth,
                        HalfHeight: spec.HalfHeight,
                        HalfLength: spec.HalfLength,
                        CameraYawRad: 0f,
                        CameraZoom: 1f,
                        TargetActivePitchRad: pitchRad,
                        FovDeg: ClientCameraRigMath.DefaultFovDeg,
                        Dt: 1f / 60f,
                        GearTopOffsetY: gearOffset,
                        IsVtol: spec.IsVtol,
                        IsWalker: spec.IsWalker);

                    CameraPose pose = ClientCameraRigMath.ComputeFollowCameraPose(in input, ref rig);

                    // Verify center reticle ray clears fullTopY across the entire chassis length [-HalfLength, +HalfLength]
                    float[] zSamples = { -spec.HalfLength, 0f, +spec.HalfLength };
                    foreach (float zRel in zSamples)
                    {
                        float worldZ = contenderPos.Z + zRel;
                        float t = (worldZ - pose.Position.Z) / pose.LookDir.Z;
                        Assert.True(t > ClientCameraRigMath.NearPlane,
                            $"{spec.Id} gear={gearOffset:F2} pitch={pitchDeg:F0} zRel={zRel:F2}: camera not behind sample (t={t:F2})");
                        Vector3 rayPt = pose.Position + pose.LookDir * t;
                        float clearance = rayPt.Y - fullTopY;
                        Assert.True(clearance > 0.9f,
                            $"{spec.Id} gear={gearOffset:F2} pitch={pitchDeg:F0} zRel={zRel:F2}: reticle ray clearance={clearance:F3}m <= 0.9m (rayY={rayPt.Y:F2}, topY={fullTopY:F2})");
                    }

                    // Verify camera stays behind contender and center target projects exactly to HUD reticle (960, 540)
                    Assert.True(pose.Position.Z < contenderPos.Z - spec.HalfLength,
                        $"{spec.Id}: camera Z={pose.Position.Z:F2} must be behind rear edge {contenderPos.Z - spec.HalfLength:F2}");
                    Assert.True(ClientCameraRigMath.PerspectiveProject1080p(
                        pose.Position + pose.LookDir * 120f,
                        in pose,
                        out Vector2 screenPx,
                        out bool inFront));
                    Assert.True(inFront);
                    Assert.InRange(screenPx.X, 959.5f, 960.5f);
                    Assert.InRange(screenPx.Y, 539.5f, 540.5f);

                    // Verify positive right OTS offset for non-VTOLs
                    float rightOffset = Vector3.Dot(pose.Position - contenderPos, pose.CamRight);
                    Assert.True(rightOffset >= 0.84f && rightOffset <= 2.61f,
                        $"{spec.Id}: expected right OTS offset in [0.85, 2.60], got {rightOffset:F3}m");
                }
            }
        }
    }

    [Fact]
    public void FollowCamera_RightWallAndTightAlley_ClampsWithoutClippingAndFallsBackLeftOrOverhead()
    {
        ChassisSpec spec = Catalog.Paladin;
        Vector3 contenderPos = new(0f, 10f, 0f);
        // CameraYawRad = 0 => camFwdHoriz = +Z, camRight = -X.
        // So screen-right wall sits at x = -wallDist, screen-left wall sits at x = +wallDist.
        static (bool Hit, float HitDist) CorridorRay(
            Vector3 orig,
            Vector3 dir,
            float maxDist,
            float? rightWallDist,
            float? leftWallDist,
            float? ceilingHeight)
        {
            bool hit = false;
            float best = maxDist;

            if (rightWallDist.HasValue && dir.X < -1e-5f)
            {
                float t = (-rightWallDist.Value - orig.X) / dir.X;
                if (t >= 0f && t <= best)
                {
                    best = t;
                    hit = true;
                }
            }
            if (leftWallDist.HasValue && dir.X > 1e-5f)
            {
                float t = (leftWallDist.Value - orig.X) / dir.X;
                if (t >= 0f && t <= best)
                {
                    best = t;
                    hit = true;
                }
            }
            if (ceilingHeight.HasValue && dir.Y > 1e-5f)
            {
                float t = (ceilingHeight.Value - orig.Y) / dir.Y;
                if (t >= 0f && t <= best)
                {
                    best = t;
                    hit = true;
                }
            }
            return (hit, hit ? best : 0f);
        }

        // Open reference pose
        FollowCameraRigState openRig = default;
        var baseInput = new FollowCameraInput(
            ContenderPos: contenderPos,
            IsInDropPod: false,
            ChassisId: spec.Id,
            HalfWidth: spec.HalfWidth,
            HalfHeight: spec.HalfHeight,
            HalfLength: spec.HalfLength,
            CameraYawRad: 0f,
            CameraZoom: 1f,
            TargetActivePitchRad: 0f,
            FovDeg: ClientCameraRigMath.DefaultFovDeg,
            Dt: 1f / 60f,
            IsVtol: spec.IsVtol,
            IsWalker: spec.IsWalker);
        openRig.Reset(0f, 0f);
        CameraPose openPose = ClientCameraRigMath.ComputeFollowCameraPose(in baseInput, ref openRig);
        float openRight = Vector3.Dot(openPose.Position - contenderPos, openPose.CamRight);
        Assert.True(openRight > 1.5f);

        // Case 1: Grazing right wall at 2.0m (safeRight = 1.65m >= 0.45 * 2.60m) pulls inward smoothly without crossing x = -2.0
        FollowCameraRigState grazeRig = default;
        grazeRig.Reset(0f, 0f);
        CameraPose grazePose = ClientCameraRigMath.ComputeFollowCameraPose(
            in baseInput,
            ref grazeRig,
            castStaticRay: (o, d, m) => CorridorRay(o, d, m, rightWallDist: 2.0f, leftWallDist: null, ceilingHeight: null));
        Assert.True(grazePose.Position.X > -1.99f, $"Graze camera clipped right wall: x={grazePose.Position.X:F3}");
        float grazeRight = Vector3.Dot(grazePose.Position - contenderPos, grazePose.CamRight);
        Assert.True(grazeRight > 0.5f && grazeRight < openRight, $"Graze camera right offset={grazeRight:F3}, open={openRight:F3}");

        // Case 2: Tight right wall (0.5m) with open left shoulder transitions cleanly to left shoulder
        // even when starting from an already-settled open-right state (zero wall clip on frame 1!).
        FollowCameraRigState flipRig = openRig;
        CameraPose frame1Blocked = ClientCameraRigMath.ComputeFollowCameraPose(
            in baseInput,
            ref flipRig,
            castStaticRay: (o, d, m) => CorridorRay(o, d, m, rightWallDist: 0.5f, leftWallDist: null, ceilingHeight: null));
        Assert.True(frame1Blocked.Position.X > -0.49f,
            $"Frame-1 transition clipped right wall at x=-0.5: x={frame1Blocked.Position.X:F3}");

        CameraPose settledFlipped = frame1Blocked;
        for (int i = 0; i < 60; i++)
        {
            settledFlipped = ClientCameraRigMath.ComputeFollowCameraPose(
                in baseInput,
                ref flipRig,
                castStaticRay: (o, d, m) => CorridorRay(o, d, m, rightWallDist: 0.5f, leftWallDist: null, ceilingHeight: null));
            Assert.True(settledFlipped.Position.X > -0.49f);
        }
        float flippedRight = Vector3.Dot(settledFlipped.Position - contenderPos, settledFlipped.CamRight);
        Assert.True(flippedRight < -1.0f, $"Expected left-shoulder fallback when right wall blocks, got right={flippedRight:F3}m");

        // Case 3: Narrow Sion alley blocking BOTH shoulders (0.45m each side) centers horizontally and lifts overhead
        FollowCameraRigState alleyRig = default;
        alleyRig.Reset(0f, 0f);
        CameraPose alleyPose = ClientCameraRigMath.ComputeFollowCameraPose(
            in baseInput,
            ref alleyRig,
            castStaticRay: (o, d, m) => CorridorRay(o, d, m, rightWallDist: 0.45f, leftWallDist: 0.45f, ceilingHeight: null));
        Assert.InRange(alleyPose.Position.X, -0.44f, 0.44f);
        Assert.True(MathF.Abs(Vector3.Dot(alleyPose.Position - contenderPos, alleyPose.CamRight)) < 0.05f,
            $"Expected centered camera in tight alley, got x={alleyPose.Position.X:F3}");
        Assert.True(alleyPose.Position.Y > openPose.Position.Y + 0.8f,
            $"Expected overhead clearance lift in tight alley: alleyY={alleyPose.Position.Y:F2}, openY={openPose.Position.Y:F2}");

        // Case 4: Tight alley WITH low overhang ceiling stays below ceiling
        float ceilingY = openPose.Position.Y + 0.4f;
        FollowCameraRigState overhangRig = default;
        overhangRig.Reset(0f, 0f);
        CameraPose overhangPose = ClientCameraRigMath.ComputeFollowCameraPose(
            in baseInput,
            ref overhangRig,
            castStaticRay: (o, d, m) => CorridorRay(o, d, m, rightWallDist: 0.45f, leftWallDist: 0.45f, ceilingHeight: ceilingY));
        Assert.True(overhangPose.Position.Y < ceilingY,
            $"Tight-alley overhead lift poked through overhang ceiling: y={overhangPose.Position.Y:F2} >= ceil={ceilingY:F2}");
    }

    [Fact]
    public void FollowCamera_DropPodTouchdownBlend_IsContinuousFromBlend1To0()
    {
        ChassisSpec spec = Catalog.Paladin;
        Vector3 contenderPos = new(12f, 20f, -8f);
        const float podPitch = 0.35f;
        const float activePitch = 0.14f;

        FollowCameraRigState podRig = default;
        podRig.Reset(podPitch, initialPodBlend: 1f);
        var podInput = new FollowCameraInput(
            ContenderPos: contenderPos,
            IsInDropPod: true,
            ChassisId: spec.Id,
            HalfWidth: spec.HalfWidth,
            HalfHeight: spec.HalfHeight,
            HalfLength: spec.HalfLength,
            CameraYawRad: 0.4f,
            CameraZoom: 1f,
            TargetActivePitchRad: activePitch,
            FovDeg: ClientCameraRigMath.DefaultFovDeg,
            Dt: 1f / 60f,
            GearTopOffsetY: 1.4f,
            IsVtol: spec.IsVtol,
            IsWalker: spec.IsWalker);
        CameraPose podPose = ClientCameraRigMath.ComputeFollowCameraPose(in podInput, ref podRig);

        // First non-pod frame with blend=1.0 and Dt=0 matches drop pod camera identically (zero pop!)
        FollowCameraRigState handoffRig = podRig;
        var handoffInput = podInput with { IsInDropPod = false, Dt = 0f };
        CameraPose handoffPose = ClientCameraRigMath.ComputeFollowCameraPose(in handoffInput, ref handoffRig);
        Assert.True(Vector3.Distance(podPose.Position, handoffPose.Position) < 1e-4f,
            $"Touchdown blend=1.0 snapped position by {Vector3.Distance(podPose.Position, handoffPose.Position):F5}m");
        Assert.True(Vector3.Distance(podPose.LookDir, handoffPose.LookDir) < 1e-4f);

        // Roll forward 180 frames at 60Hz and verify bounded per-frame motion (no snap during blend decay to 0)
        var stepInput = podInput with { IsInDropPod = false, Dt = 1f / 60f };
        CameraPose prev = handoffPose;
        float maxStepDist = 0f;
        for (int i = 0; i < 180; i++)
        {
            CameraPose cur = ClientCameraRigMath.ComputeFollowCameraPose(in stepInput, ref handoffRig);
            float stepDist = Vector3.Distance(prev.Position, cur.Position);
            if (stepDist > maxStepDist) maxStepDist = stepDist;
            prev = cur;
        }

        Assert.Equal(0f, handoffRig.OrbitalPodCamBlend);
        Assert.True(maxStepDist < 1.5f, $"Touchdown transition snapped: max per-frame step={maxStepDist:F3}m");
        Assert.True(prev.Position.Y > contenderPos.Y + spec.HalfHeight + 1.4f,
            $"Settled post-touchdown camera failed to clear paladin + gear: camY={prev.Position.Y:F2}");
        float settledRight = Vector3.Dot(prev.Position - contenderPos, prev.CamRight);
        Assert.True(settledRight > 1.5f, $"Settled post-touchdown camera lost OTS offset: right={settledRight:F3}m");
    }
}
