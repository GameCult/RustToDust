using System.Collections.Generic;
using System.Numerics;
using RustToDust.Core;

namespace RustToDust.Ymir.Hamr;

public readonly record struct HamrCameraOverride(Vector3 Position, Vector3 LookDirection);

public interface IHamrHostBackend
{
    LocalArenaSession? Session { get; }
    ArenaMapKind MapKind { get; }
    float CameraYaw { get; }
    float CameraPitch { get; }
    Vector3 CurrentCameraPosition { get; }
    void ApplyCameraState(float yawRad, float pitchRad, bool resetRig);
    void ResetSession();
    void SyncPauseState(float pausedRenderAlpha);
    void FlushRender(float alpha);
    string? CaptureFramePng(string outPath, in HamrCameraOverride? cameraOverride);
    void BufferRenderEvents(IReadOnlyList<ISimEvent> events);
    void RequestQuit(int exitCode);
    void LogInfo(string msg);
    void LogError(string msg);
}
