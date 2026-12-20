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

    [Fact]
    public void FollowCamera_AllPlayableHulls_ZeroCrosshairSelfOcclusion_AcrossCombatPitchesAndYaws()
    {
        Vector3 contenderPos = new(0f, 15f, 0f);
        float[] pitchDegs = { -35f, -20f, -10f, 0f, 10f, 20f, 35f, 45f };
        float[] hullYaws = { 0f, MathF.PI * 0.25f, MathF.PI * 0.5f, MathF.PI };
        float[] gearOffsets = { 0f, 1.5f };
        float[] zooms = { 0.75f, 1.0f, 1.4f };

        static bool RayIntersectsOrientedHullBox(
            Vector3 rayOrigin,
            Vector3 rayDir,
            Vector3 boxCenter,
            float boxYaw,
            Vector3 halfExtents,
            out float tEnter,
            out float tExit)
        {
            Quaternion invQ = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -boxYaw);
            Vector3 localO = Vector3.Transform(rayOrigin - boxCenter, invQ);
            Vector3 localD = Vector3.Transform(rayDir, invQ);

            tEnter = 0f;
            tExit = 250f;

            for (int axis = 0; axis < 3; axis++)
            {
                float o = axis == 0 ? localO.X : (axis == 1 ? localO.Y : localO.Z);
                float d = axis == 0 ? localD.X : (axis == 1 ? localD.Y : localD.Z);
                float h = axis == 0 ? halfExtents.X : (axis == 1 ? halfExtents.Y : halfExtents.Z);
                if (MathF.Abs(d) < 1e-6f)
                {
                    if (o < -h || o > h)
                    {
                        return false;
                    }
                }
                else
                {
                    float invD = 1f / d;
                    float t1 = (-h - o) * invD;
                    float t2 = (h - o) * invD;
                    float lo = MathF.Min(t1, t2);
                    float hi = MathF.Max(t1, t2);
                    tEnter = MathF.Max(tEnter, lo);
                    tExit = MathF.Min(tExit, hi);
                    if (tEnter > tExit)
                    {
                        return false;
                    }
                }
            }
            return tExit >= 0f;
        }

        foreach (ChassisSpec spec in Catalog.AllChassis)
        {
            float rideH = MatchRules.GetRideHeight(spec);
            foreach (float gearOffset in gearOffsets)
            {
                float bottomY = contenderPos.Y - rideH;
                float topY = contenderPos.Y + spec.HalfHeight + gearOffset;
                Vector3 hullCenter = new(contenderPos.X, 0.5f * (bottomY + topY), contenderPos.Z);
                Vector3 hullHalf = new(spec.HalfWidth, 0.5f * (topY - bottomY), spec.HalfLength);

                foreach (float hullYaw in hullYaws)
                {
                    foreach (float zoom in zooms)
                    {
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
                                CameraZoom: zoom,
                                TargetActivePitchRad: pitchRad,
                                FovDeg: ClientCameraRigMath.DefaultFovDeg,
                                Dt: 1f / 60f,
                                GearTopOffsetY: gearOffset,
                                IsVtol: spec.IsVtol,
                                IsWalker: spec.IsWalker);

                            // Test open OTS placement AND tight-alley centered fallback (both sides blocked -> rightOffset == 0)
                            for (int alleyMode = 0; alleyMode < 2; alleyMode++)
                            {
                                FollowCameraRigState modeRig = rig;
                                CameraPose pose = alleyMode == 0
                                    ? ClientCameraRigMath.ComputeFollowCameraPose(in input, ref modeRig)
                                    : ClientCameraRigMath.ComputeFollowCameraPose(
                                        in input,
                                        ref modeRig,
                                        castStaticRay: (orig, dir, maxDist) =>
                                            MathF.Abs(dir.X) > 0.8f ? (true, MathF.Min(maxDist, 0.45f)) : (false, 0f));

                                Vector3 rayOrigin = pose.Position + pose.LookDir * ClientCameraRigMath.NearPlane;
                                bool hit = RayIntersectsOrientedHullBox(
                                    rayOrigin,
                                    pose.LookDir,
                                    hullCenter,
                                    hullYaw,
                                    hullHalf,
                                    out float tEnter,
                                    out float tExit);
                                Assert.False(hit,
                                    $"{spec.Id} alley={alleyMode} yaw={hullYaw:F2} zoom={zoom:F2} gear={gearOffset:F2} pitch={pitchDeg:F0}deg: " +
                                    $"crosshair ray intersected own hull OBB (t=[{tEnter:F2}..{tExit:F2}], camY={pose.Position.Y:F2}, topY={topY:F2})");
                            }
                        }
                    }
                }
            }
        }

        // Rapid single-frame mouse pitch flick from 0 deg -> -35 deg and 0 deg -> +45 deg on Bastion & Paladin
        // must immediately clear the hull without lag-induced single-frame self-occlusion.
        foreach (ChassisSpec spec in new[] { Catalog.Paladin, Catalog.Bastion, Catalog.Raptor })
        {
            float rideH = MatchRules.GetRideHeight(spec);
            float topY = contenderPos.Y + spec.HalfHeight + 1.5f;
            Vector3 hullCenter = new(contenderPos.X, 0.5f * ((contenderPos.Y - rideH) + topY), contenderPos.Z);
            Vector3 hullHalf = new(spec.HalfWidth, 0.5f * (topY - (contenderPos.Y - rideH)), spec.HalfLength);

            foreach (float flickDeg in new[] { -35f, 45f })
            {
                FollowCameraRigState rig = default;
                rig.Reset(0f, initialPodBlend: 0f);
                var levelInput = new FollowCameraInput(
                    contenderPos, false, spec.Id, spec.HalfWidth, spec.HalfHeight, spec.HalfLength,
                    0f, 1f, 0f, ClientCameraRigMath.DefaultFovDeg, 1f / 60f, 1.5f, spec.IsVtol, spec.IsWalker);
                ClientCameraRigMath.ComputeFollowCameraPose(in levelInput, ref rig);

                float flickRad = flickDeg * (MathF.PI / 180f);
                rig.CameraPitchRad = flickRad;
                var flickInput = levelInput with { TargetActivePitchRad = flickRad };
                CameraPose flickPose = ClientCameraRigMath.ComputeFollowCameraPose(in flickInput, ref rig);

                Vector3 rayOrigin = flickPose.Position + flickPose.LookDir * ClientCameraRigMath.NearPlane;
                bool hit = RayIntersectsOrientedHullBox(rayOrigin, flickPose.LookDir, hullCenter, 0f, hullHalf, out float tEnter, out _);
                Assert.False(hit, $"{spec.Id} single-frame pitch flick to {flickDeg:F0}deg occluded crosshair (t={tEnter:F2})");
            }
        }
    }

    [Fact]
    public void FollowCamera_AllPlayableHulls_SteepPitchBounds_StayBoundedWithoutSkyRocket()
    {
        Vector3 contenderPos = new(0f, 15f, 0f);
        float[] steepPitchDegs = { -85f, -78f, 62f, 85f };
        float[] gearOffsets = { 0f, 1.5f };

        foreach (ChassisSpec spec in Catalog.AllChassis)
        {
            foreach (float gearOffset in gearOffsets)
            {
                foreach (float pitchDeg in steepPitchDegs)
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
                        CameraZoom: 1.0f,
                        TargetActivePitchRad: pitchRad,
                        FovDeg: ClientCameraRigMath.DefaultFovDeg,
                        Dt: 1f / 60f,
                        GearTopOffsetY: gearOffset,
                        IsVtol: spec.IsVtol,
                        IsWalker: spec.IsWalker);

                    for (int alleyMode = 0; alleyMode < 2; alleyMode++)
                    {
                        FollowCameraRigState modeRig = rig;
                        CameraPose pose = alleyMode == 0
                            ? ClientCameraRigMath.ComputeFollowCameraPose(in input, ref modeRig)
                            : ClientCameraRigMath.ComputeFollowCameraPose(
                                in input,
                                ref modeRig,
                                castStaticRay: (orig, dir, maxDist) =>
                                    MathF.Abs(dir.X) > 0.8f ? (true, MathF.Min(maxDist, 0.45f)) : (false, 0f));

                        float baseHeadroom = Math.Clamp(spec.HalfHeight * 0.22f + 0.90f, 1.10f, 2.40f);
                        float boundingR = MathF.Max(spec.HalfWidth, MathF.Max(spec.HalfHeight * 0.85f, spec.HalfLength * 0.90f));
                        float backDist = Math.Clamp(boundingR * 2.30f + 4.6f, 7.2f, 21.5f);
                        float maxAlleyLift = alleyMode == 1 ? MathF.Max(0.85f, spec.HalfHeight * 0.28f) : 0f;
                        float maxPitchClr = MathF.Max(4.0f, spec.HalfHeight * 1.4f);
                        float analyticalBound = spec.HalfHeight + gearOffset + baseHeadroom + maxAlleyLift + maxPitchClr + backDist + 0.05f;
                        float deltaY = pose.Position.Y - contenderPos.Y;
                        Assert.True(MathF.Abs(deltaY) <= analyticalBound && MathF.Abs(deltaY) <= 36.5f,
                            $"{spec.Id} alley={alleyMode} gear={gearOffset:F2} pitch={pitchDeg:F0}deg: camPos.Y out of bounds (deltaY={deltaY:F2}m, cap<=min({analyticalBound:F2},36.5)m)");
                    }
                }
            }
        }
    }
}
