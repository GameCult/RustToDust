using System;
using System.Numerics;

namespace RustToDust.Client;

public readonly record struct FollowCameraInput(
    Vector3 ContenderPos,
    bool IsInDropPod,
    string ChassisId,
    float HalfWidth,
    float HalfHeight,
    float HalfLength,
    float CameraYawRad,
    float CameraZoom,
    float TargetActivePitchRad,
    float FovDeg,
    float Dt,
    float GearTopOffsetY = 0f,
    bool IsVtol = false,
    bool IsWalker = false);

public struct FollowCameraRigState
{
    public float SmoothedShoulderY;
    public float SmoothedRightOffset;
    public float SmoothedOverheadLift;
    public float OrbitalPodCamBlend;
    public float CameraPitchRad;
    public string? LastChassisId;
    public bool Initialized;

    public void Reset(float initialPitchRad, float initialPodBlend = 0f)
    {
        SmoothedShoulderY = 0f;
        SmoothedRightOffset = 0f;
        SmoothedOverheadLift = 0f;
        OrbitalPodCamBlend = initialPodBlend;
        CameraPitchRad = initialPitchRad;
        LastChassisId = null;
        Initialized = false;
    }
}

public readonly record struct CameraPose(
    Vector3 Position,
    Vector3 Target,
    Vector3 LookDir,
    Vector3 CamRight,
    float FovDeg,
    float NearPlane,
    float FarPlane);

/// <summary>
/// Pure-C# follow-camera rig geometry and 1080p perspective projection shared directly by
/// <see cref="Main"/> and <c>MotionContinuityTests</c>. Zero Godot dependency.
/// </summary>
public static class ClientCameraRigMath
{
    public const float DropCameraBackDist = 28.0f;
    public const float DropPivotHeightOffset = 4.0f;
    public const float DefaultFovDeg = 58.0f;
    public const float MinFovDeg = 12.0f;
    public const float MaxFovDeg = 95.0f;
    public const float NearPlane = 0.55f;
    public const float FarPlane = 42000.0f;

    public static float SafeCameraPullbackDist(float rawDist) =>
        MathF.Max(0.0f, rawDist - MathF.Min(0.35f, MathF.Max(0.08f, rawDist * 0.25f)));

    public static CameraPose ComputeFollowCameraPose(
        in FollowCameraInput input,
        ref FollowCameraRigState state,
        Func<Vector3, Vector3, float, (bool Hit, float HitDist)>? castStaticRay = null,
        Func<float, float, float>? sampleTerrainHeight = null)
    {
        Vector3 camRight = new(-MathF.Cos(input.CameraYawRad), 0f, MathF.Sin(input.CameraYawRad));
        Vector3 camFwdHoriz = new(MathF.Sin(input.CameraYawRad), 0f, MathF.Cos(input.CameraYawRad));

        Vector3 pivot;
        Vector3 lookDir;
        Vector3 camPos;

        if (input.IsInDropPod)
        {
            state.OrbitalPodCamBlend = 1.0f;
            float backDist = DropCameraBackDist * input.CameraZoom;
            pivot = new Vector3(
                input.ContenderPos.X,
                input.ContenderPos.Y + DropPivotHeightOffset,
                input.ContenderPos.Z);
            state.SmoothedShoulderY = pivot.Y;
            state.SmoothedRightOffset = 0f;
            state.SmoothedOverheadLift = 0f;
            state.LastChassisId = input.ChassisId;
            state.Initialized = true;

            lookDir = NormalizeOrFallback(
                camFwdHoriz * MathF.Cos(state.CameraPitchRad) - Vector3.UnitY * MathF.Sin(state.CameraPitchRad),
                camFwdHoriz);

            float effectiveBack = backDist;
            if (castStaticRay is not null)
            {
                var backHit = castStaticRay(pivot, -lookDir, backDist);
                if (backHit.Hit)
                {
                    effectiveBack = MathF.Min(effectiveBack, SafeCameraPullbackDist(backHit.HitDist));
                }
            }

            camPos = pivot - lookDir * effectiveBack;
            if (sampleTerrainHeight is not null)
            {
                float minTerrainY = sampleTerrainHeight(camPos.X, camPos.Z) + 2.2f;
                if (camPos.Y < minTerrainY)
                {
                    camPos.Y = minTerrainY;
                }
            }
        }
        else
        {
            if (state.OrbitalPodCamBlend > 0.001f && input.Dt > 0f && input.Dt < 0.5f)
            {
                state.CameraPitchRad = Lerp(state.CameraPitchRad, input.TargetActivePitchRad, 1f - MathF.Exp(-input.Dt * 4.0f));
                state.OrbitalPodCamBlend *= MathF.Exp(-input.Dt * 4.5f);
                if (state.OrbitalPodCamBlend < 0.005f)
                {
                    state.OrbitalPodCamBlend = 0f;
                }
            }

            float blend = Math.Clamp(state.OrbitalPodCamBlend, 0f, 1f);
            float clampedHalfWidth = MathF.Max(0.5f, input.HalfWidth);
            float clampedHalfHeight = MathF.Max(0.5f, input.HalfHeight);
            float clampedHalfLength = MathF.Max(0.5f, input.HalfLength);
            float gearTopOffset = MathF.Max(0f, input.GearTopOffsetY);

            // Clear the actual chassis roof (ContenderPos.Y + HalfHeight == 2 * HalfHeight above feet)
            // plus live dorsal gear/bolt-on headroom and unlagged pitch clearance across [-35 deg .. +45 deg]
            // (both upward and downward pitch, at any hull yaw) so the center reticle ray never clips the hull.
            float chassisTopY = input.ContenderPos.Y + clampedHalfHeight + gearTopOffset;
            float baseHeadroom = Math.Clamp(clampedHalfHeight * 0.22f + 0.90f, 1.10f, 2.40f);
            if (input.IsVtol)
            {
                // VTOL chase uses centered symmetry (right offset == 0); raise camera slightly above the
                // fuselage/rotor plane so shallow-to-moderate downward gun runs aren't occluded by the hull.
                baseHeadroom += Math.Clamp(clampedHalfHeight * 0.85f + 0.25f, 0.95f, 1.45f);
            }
            float absPitchRad = Math.Clamp(MathF.Abs(state.CameraPitchRad), 0f, MathF.PI * 0.25f);
            float horizHullExtent = MathF.Sqrt(clampedHalfWidth * clampedHalfWidth + clampedHalfLength * clampedHalfLength);
            float maxPitchClearance = MathF.Max(4.0f, clampedHalfHeight * 1.4f);
            float pitchClearance = MathF.Min(horizHullExtent * MathF.Tan(absPitchRad), maxPitchClearance);
            float chassisShoulderY = chassisTopY + baseHeadroom;

            float boundingR = MathF.Max(clampedHalfWidth, MathF.Max(clampedHalfHeight * 0.85f, clampedHalfLength * 0.90f));
            float chassisBackDist = Math.Clamp(boundingR * 2.30f + 4.6f, 7.2f, 21.5f) * input.CameraZoom;

            // Over-the-shoulder right offset for walkers and ground chassis (zero for VTOLs to prevent
            // downward-pitch yaw drift and keep corner-peek flight symmetric).
            float desiredChassisRight = input.IsVtol
                ? 0f
                : Math.Clamp(clampedHalfWidth * 0.65f + 0.35f, 0.85f, 2.60f);

            // Continuous touchdown handoff: at blend == 1.0 matches drop camera distance, pivotY, and centered offset identically
            float backDist = blend > 0f ? Lerp(chassisBackDist, DropCameraBackDist * input.CameraZoom, blend) : chassisBackDist;
            float dropPivotY = input.ContenderPos.Y + DropPivotHeightOffset;
            float targetShoulderY = blend > 0f ? Lerp(chassisShoulderY, dropPivotY, blend) : chassisShoulderY;
            float livePitchClearance = (1f - blend) * pitchClearance;
            float desiredRight = blend > 0f ? Lerp(desiredChassisRight, 0f, blend) : desiredChassisRight;

            float targetRight = desiredRight;
            float targetOverheadLift = 0f;
            Vector3 probePivot = new(input.ContenderPos.X, targetShoulderY + livePitchClearance, input.ContenderPos.Z);
            if (castStaticRay is not null && desiredRight > 0.01f)
            {
                var rightHit = castStaticRay(probePivot, camRight, desiredRight);
                float safeRightWall = rightHit.Hit ? SafeCameraPullbackDist(rightHit.HitDist) : desiredRight;
                if (rightHit.Hit)
                {
                    if (safeRightWall >= desiredRight * 0.45f)
                    {
                        // Grazing right wall: pull cleanly inward along the right shoulder
                        targetRight = MathF.Min(desiredRight, safeRightWall);
                    }
                    else
                    {
                        // Right shoulder blocked: probe left shoulder for open peek, else lift overhead in tight alley
                        var leftHit = castStaticRay(probePivot, -camRight, desiredRight);
                        float safeLeftWall = leftHit.Hit ? SafeCameraPullbackDist(leftHit.HitDist) : desiredRight;
                        if (safeLeftWall >= desiredRight * 0.55f)
                        {
                            targetRight = -MathF.Min(desiredRight, safeLeftWall);
                        }
                        else
                        {
                            targetRight = 0f;
                            float bestSideClearance = MathF.Max(safeRightWall, safeLeftWall);
                            float alleyTightness = 1f - Math.Clamp(bestSideClearance / MathF.Max(0.01f, desiredRight), 0f, 1f);
                            targetOverheadLift = MathF.Max(0.85f, clampedHalfHeight * 0.28f) * alleyTightness * (1f - blend);
                        }
                    }
                }
            }

            if (castStaticRay is not null && targetOverheadLift > 0.01f)
            {
                var upHit = castStaticRay(probePivot, Vector3.UnitY, targetOverheadLift);
                if (upHit.Hit)
                {
                    targetOverheadLift = MathF.Min(targetOverheadLift, SafeCameraPullbackDist(upHit.HitDist));
                }
            }

            bool chassisSwapped = !string.Equals(state.LastChassisId, input.ChassisId, StringComparison.Ordinal);
            if (!state.Initialized || (chassisSwapped && blend <= 0f) || input.Dt >= 1f)
            {
                state.SmoothedShoulderY = targetShoulderY;
                state.SmoothedRightOffset = targetRight;
                state.SmoothedOverheadLift = targetOverheadLift;
                state.LastChassisId = input.ChassisId;
                state.Initialized = true;
            }
            else
            {
                float dampRate = blend > 0f ? 12f : 24f;
                float yBlend = 1f - MathF.Exp(-MathF.Max(0f, input.Dt) * dampRate);
                float latBlend = 1f - MathF.Exp(-MathF.Max(0f, input.Dt) * 14f);
                state.SmoothedShoulderY = Lerp(state.SmoothedShoulderY, targetShoulderY, yBlend);
                state.SmoothedRightOffset = Lerp(state.SmoothedRightOffset, targetRight, latBlend);
                state.SmoothedOverheadLift = Lerp(state.SmoothedOverheadLift, targetOverheadLift, latBlend);
                state.LastChassisId = input.ChassisId;
            }

            float effectiveOverheadLift = state.SmoothedOverheadLift;
            if (castStaticRay is not null && effectiveOverheadLift > 0.01f)
            {
                Vector3 basePivot = new(input.ContenderPos.X, state.SmoothedShoulderY + livePitchClearance, input.ContenderPos.Z);
                var upHit = castStaticRay(basePivot, Vector3.UnitY, effectiveOverheadLift);
                if (upHit.Hit)
                {
                    effectiveOverheadLift = MathF.Min(effectiveOverheadLift, SafeCameraPullbackDist(upHit.HitDist));
                }
            }

            float pivotY = state.SmoothedShoulderY + livePitchClearance + effectiveOverheadLift;
            float effectiveRight = state.SmoothedRightOffset;
            Vector3 centerPivot = new(input.ContenderPos.X, pivotY, input.ContenderPos.Z);
            if (castStaticRay is not null && MathF.Abs(effectiveRight) > 0.01f)
            {
                Vector3 latDir = effectiveRight > 0f ? camRight : -camRight;
                float latDist = MathF.Abs(effectiveRight);
                var latHit = castStaticRay(centerPivot, latDir, latDist);
                if (latHit.Hit)
                {
                    float safeLat = SafeCameraPullbackDist(latHit.HitDist);
                    effectiveRight = effectiveRight > 0f ? MathF.Min(effectiveRight, safeLat) : -MathF.Min(latDist, safeLat);
                }
            }

            pivot = centerPivot + camRight * effectiveRight;
            lookDir = NormalizeOrFallback(
                camFwdHoriz * MathF.Cos(state.CameraPitchRad) - Vector3.UnitY * MathF.Sin(state.CameraPitchRad),
                camFwdHoriz);

            float effectiveBack = backDist;
            if (castStaticRay is not null)
            {
                var backHit = castStaticRay(pivot, -lookDir, backDist);
                if (backHit.Hit)
                {
                    effectiveBack = MathF.Min(effectiveBack, SafeCameraPullbackDist(backHit.HitDist));
                }
            }
            camPos = pivot - lookDir * effectiveBack;

            if (sampleTerrainHeight is not null)
            {
                float terrainClearance = blend > 0f ? Lerp(1.2f, 2.2f, blend) : 1.2f;
                float minTerrainY = sampleTerrainHeight(camPos.X, camPos.Z) + terrainClearance;
                if (camPos.Y < minTerrainY)
                {
                    camPos.Y = minTerrainY;
                }
            }

            if (castStaticRay is not null)
            {
                Vector3 pivotToCam = camPos - pivot;
                float pivotToCamDist = pivotToCam.Length();
                if (pivotToCamDist > 0.05f)
                {
                    Vector3 pivotToCamDir = pivotToCam / pivotToCamDist;
                    var wingHit = castStaticRay(pivot, pivotToCamDir, pivotToCamDist);
                    if (wingHit.Hit)
                    {
                        camPos = pivot + pivotToCamDir * SafeCameraPullbackDist(wingHit.HitDist);
                    }
                }
            }
        }

        float fov = Math.Clamp(input.FovDeg, MinFovDeg, MaxFovDeg);
        return new CameraPose(
            camPos,
            camPos + lookDir * 60f,
            lookDir,
            camRight,
            fov,
            NearPlane,
            FarPlane);
    }

    public static bool PerspectiveProject1080p(
        Vector3 worldPoint,
        in CameraPose cam,
        out Vector2 screenPx,
        out bool inFront,
        int width = 1920,
        int height = 1080)
    {
        Vector3 forward = NormalizeOrFallback(cam.Target - cam.Position, cam.LookDir);
        Vector3 right = Vector3.Cross(forward, Vector3.UnitY);
        if (right.LengthSquared() < 1e-6f)
        {
            right = cam.CamRight.LengthSquared() > 1e-6f ? Vector3.Normalize(cam.CamRight) : Vector3.UnitX;
        }
        else
        {
            right = Vector3.Normalize(right);
        }
        Vector3 up = Vector3.Cross(right, forward);

        Vector3 rel = worldPoint - cam.Position;
        float vx = Vector3.Dot(rel, right);
        float vy = Vector3.Dot(rel, up);
        float vz = Vector3.Dot(rel, forward);

        inFront = vz > cam.NearPlane;
        if (vz <= 1e-4f)
        {
            screenPx = default;
            return false;
        }

        float halfFovRad = Math.Clamp(cam.FovDeg, 10f, 150f) * 0.5f * (MathF.PI / 180f);
        float f = 1f / MathF.Tan(halfFovRad);
        float aspect = (float)width / Math.Max(1, height);
        float ndcX = (vx / vz) * (f / aspect);
        float ndcY = (vy / vz) * f;

        screenPx = new Vector2(
            (ndcX * 0.5f + 0.5f) * width,
            (0.5f - ndcY * 0.5f) * height);
        return inFront && vz <= cam.FarPlane;
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static Vector3 NormalizeOrFallback(Vector3 v, Vector3 fallback)
    {
        float lenSq = v.LengthSquared();
        return lenSq > 1e-8f ? v / MathF.Sqrt(lenSq) : fallback;
    }
}

/// <summary>
/// Pure-C# 1x / 2x / 4x optical zoom state shared between <see cref="Main"/> and xUnit tests.
/// Computes optical tangent magnification FOVs (<c>2 * atan(tan(base/2) / mag)</c>) and
/// proportional tangent sensitivity scaling (<c>tan(cur/2) / tan(base/2)</c>) with exponential easing.
/// </summary>
public struct OpticalZoomState
{
    public static readonly float[] Steps = { 1f, 2f, 4f };
    private const float SmoothRatePerSec = 14.0f;

    private int _stepIndex;
    private float _currentMag;

    public int StepIndex => _stepIndex;
    public float TargetMagnification => Steps[Math.Clamp(_stepIndex, 0, Steps.Length - 1)];
    public float CurrentMagnification => _currentMag >= 1f ? _currentMag : 1f;
    public bool IsZoomed => CurrentMagnification > 1.04f;
    public float SensitivityScale => ComputeSensitivityScale(
        ComputeFovDeg(ClientCameraRigMath.DefaultFovDeg),
        ClientCameraRigMath.DefaultFovDeg);

    public void CycleNext()
    {
        if (_currentMag < 1f)
        {
            _currentMag = 1f;
        }
        _stepIndex = (_stepIndex + 1) % Steps.Length;
    }

    public void Reset()
    {
        _stepIndex = 0;
        _currentMag = 1f;
    }

    public void Step(float dt, bool allowZoom)
    {
        if (!allowZoom)
        {
            Reset();
            return;
        }

        if (_currentMag < 1f)
        {
            _currentMag = 1f;
        }

        float target = TargetMagnification;
        float safeDt = MathF.Max(0f, dt);
        float alpha = 1f - MathF.Exp(-SmoothRatePerSec * safeDt);
        _currentMag += (target - _currentMag) * alpha;
        if (MathF.Abs(_currentMag - target) < 0.002f)
        {
            _currentMag = target;
        }
    }

    public float ComputeFovDeg(float baseFovDeg) =>
        ComputeFovForMagnification(baseFovDeg, CurrentMagnification);

    public static float ComputeFovForMagnification(float baseFovDeg, float magnification)
    {
        float clampedBase = Math.Clamp(baseFovDeg, ClientCameraRigMath.MinFovDeg, ClientCameraRigMath.MaxFovDeg);
        float mag = MathF.Max(1f, magnification);
        float halfBaseRad = clampedBase * 0.5f * (MathF.PI / 180f);
        float halfZoomRad = MathF.Atan(MathF.Tan(halfBaseRad) / mag);
        return Math.Clamp(
            halfZoomRad * 2f * (180f / MathF.PI),
            ClientCameraRigMath.MinFovDeg,
            ClientCameraRigMath.MaxFovDeg);
    }

    public static float ComputeSensitivityScale(float currentFovDeg, float baseFovDeg)
    {
        float curRad = Math.Clamp(currentFovDeg, ClientCameraRigMath.MinFovDeg, ClientCameraRigMath.MaxFovDeg) * 0.5f * (MathF.PI / 180f);
        float baseRad = Math.Clamp(baseFovDeg, ClientCameraRigMath.MinFovDeg, ClientCameraRigMath.MaxFovDeg) * 0.5f * (MathF.PI / 180f);
        float denom = MathF.Max(1e-4f, MathF.Tan(baseRad));
        return Math.Clamp(MathF.Tan(curRad) / denom, 0.1f, 1.5f);
    }
}
