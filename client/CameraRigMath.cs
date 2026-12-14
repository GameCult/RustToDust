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
    float Dt);

public struct FollowCameraRigState
{
    public float SmoothedShoulderY;
    public float OrbitalPodCamBlend;
    public float CameraPitchRad;
    public string? LastChassisId;
    public bool Initialized;

    public void Reset(float initialPitchRad, float initialPodBlend = 0f)
    {
        SmoothedShoulderY = 0f;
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
    public const float DropRightOffset = 1.6f;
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
            state.LastChassisId = input.ChassisId;
            state.Initialized = true;

            lookDir = NormalizeOrFallback(
                camFwdHoriz * MathF.Cos(state.CameraPitchRad) - Vector3.UnitY * MathF.Sin(state.CameraPitchRad),
                camFwdHoriz);

            float effectiveRight = DropRightOffset;
            if (castStaticRay is not null)
            {
                var rightHit = castStaticRay(pivot, camRight, effectiveRight);
                if (rightHit.Hit)
                {
                    effectiveRight = MathF.Min(effectiveRight, SafeCameraPullbackDist(rightHit.HitDist));
                }
            }
            Vector3 shoulderPos = pivot + camRight * effectiveRight;

            float effectiveBack = backDist;
            if (castStaticRay is not null)
            {
                var backHit = castStaticRay(shoulderPos, -lookDir, backDist);
                if (backHit.Hit)
                {
                    effectiveBack = MathF.Min(effectiveBack, SafeCameraPullbackDist(backHit.HitDist));
                }
            }

            camPos = shoulderPos - lookDir * effectiveBack;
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
            float chassisRight = MathF.Max(DropRightOffset, input.HalfWidth * 1.15f + 0.8f);
            float chassisHeightOffset = input.HalfHeight * 1.45f + 1.4f;
            float boundingR = MathF.Max(input.HalfWidth, MathF.Max(input.HalfHeight * 0.72f, input.HalfLength * 0.90f));
            float chassisBackDist = Math.Clamp(boundingR * 2.15f + 4.2f, 7.2f, 19.5f) * input.CameraZoom;
            float chassisShoulderY = (input.ContenderPos.Y - input.HalfHeight) + chassisHeightOffset;

            // Continuous touchdown handoff: at blend == 1.0 matches drop camera distance, right offset, and pivotY identically
            float rightOffset = blend > 0f ? Lerp(chassisRight, DropRightOffset, blend) : chassisRight;
            float backDist = blend > 0f ? Lerp(chassisBackDist, DropCameraBackDist * input.CameraZoom, blend) : chassisBackDist;
            float dropPivotY = input.ContenderPos.Y + DropPivotHeightOffset;
            float targetShoulderY = blend > 0f ? Lerp(chassisShoulderY, dropPivotY, blend) : chassisShoulderY;

            bool chassisSwapped = !string.Equals(state.LastChassisId, input.ChassisId, StringComparison.Ordinal);
            if (!state.Initialized || (chassisSwapped && blend <= 0f) || input.Dt >= 1f)
            {
                state.SmoothedShoulderY = targetShoulderY;
                state.LastChassisId = input.ChassisId;
                state.Initialized = true;
            }
            else
            {
                float dampRate = blend > 0f ? 12f : 24f;
                float yBlend = 1f - MathF.Exp(-MathF.Max(0f, input.Dt) * dampRate);
                state.SmoothedShoulderY = Lerp(state.SmoothedShoulderY, targetShoulderY, yBlend);
                state.LastChassisId = input.ChassisId;
            }

            pivot = new Vector3(input.ContenderPos.X, state.SmoothedShoulderY, input.ContenderPos.Z);
            lookDir = NormalizeOrFallback(
                camFwdHoriz * MathF.Cos(state.CameraPitchRad) - Vector3.UnitY * MathF.Sin(state.CameraPitchRad),
                camFwdHoriz);

            float effectiveRight = rightOffset;
            if (castStaticRay is not null)
            {
                var rightHit = castStaticRay(pivot, camRight, rightOffset);
                if (rightHit.Hit)
                {
                    effectiveRight = MathF.Min(effectiveRight, SafeCameraPullbackDist(rightHit.HitDist));
                }
            }
            Vector3 shoulderPos = pivot + camRight * effectiveRight;

            float effectiveBack = backDist;
            if (castStaticRay is not null)
            {
                var backHit = castStaticRay(shoulderPos, -lookDir, backDist);
                if (backHit.Hit)
                {
                    effectiveBack = MathF.Min(effectiveBack, SafeCameraPullbackDist(backHit.HitDist));
                }
            }
            camPos = shoulderPos - lookDir * effectiveBack;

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
