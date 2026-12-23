using System;
using System.Collections.Generic;
using Godot;
using RustToDust.Core;
using RustToDust.Ymir;
using RustToDust.Ymir.Hamr;

namespace RustToDust.Client;

/// <summary>
/// Godot client backend for <see cref="RustToDustHamrHost"/>, forwarding camera, pause,
/// render flush, viewport PNG capture, and quit operations to <see cref="Main"/>.
/// </summary>
internal sealed class GodotHamrHostBackend : IHamrHostBackend
{
    private const int DefaultCaptureWidth = 960;
    private const int DefaultCaptureHeight = 540;

    private readonly Main _main;
    private readonly bool _headlessTelemetry;

    public GodotHamrHostBackend(Main main, bool headlessTelemetry)
    {
        _main = main ?? throw new ArgumentNullException(nameof(main));
        _headlessTelemetry = headlessTelemetry;
    }

    public LocalArenaSession? Session => _main.Session as LocalArenaSession;

    public ArenaMapKind MapKind => _main.MapKind;

    public float CameraYaw => _main.CameraYaw;

    public float CameraPitch => _main.CameraPitch;

    public System.Numerics.Vector3 CurrentCameraPosition
    {
        get
        {
            Vector3 p = _main.Camera.GlobalPosition;
            return new System.Numerics.Vector3(p.X, p.Y, p.Z);
        }
    }

    public void ApplyCameraState(float yawRad, float pitchRad, bool resetRig) =>
        _main.ApplyHamrCameraState(yawRad, pitchRad, resetRig);

    public void ResetSession() => _main.ResetForHamr();

    public void SyncPauseState(float pausedRenderAlpha) =>
        _main.SyncHamrPauseState(pausedRenderAlpha);

    public void FlushRender(float alpha)
    {
        if (_headlessTelemetry)
        {
            return;
        }
        _main.FlushHamrWorldAndRender(alpha);
    }

    public string? CaptureFramePng(string outPath, in HamrCameraOverride? cameraOverride)
    {
        if (_headlessTelemetry || DisplayServer.GetName() == "headless")
        {
            return null;
        }

        Image? img = _main.GetViewport()?.GetTexture()?.GetImage();
        if (img is null)
        {
            return null;
        }

        int w = img.GetWidth();
        int h = img.GetHeight();
        if (w > DefaultCaptureWidth || h > DefaultCaptureHeight)
        {
            img.Resize(DefaultCaptureWidth, DefaultCaptureHeight, Image.Interpolation.Bilinear);
        }
        else if ((w & 1) != 0 || (h & 1) != 0)
        {
            img.Resize(Math.Max(2, w & ~1), Math.Max(2, h & ~1), Image.Interpolation.Bilinear);
        }

        Error err = img.SavePng(outPath);
        if (err != Error.Ok)
        {
            GD.PrintErr($"[Hamr] Failed saving PNG '{outPath}': {err}");
            return null;
        }

        return outPath;
    }

    public void BufferRenderEvents(IReadOnlyList<ISimEvent> events)
    {
        // No-op: Main already fans sim events into _pendingRenderSimEvents directly.
    }

    public void RequestQuit(int exitCode) => _main.GetTree().Quit(exitCode);

    public void LogInfo(string msg) => GD.Print(msg);

    public void LogError(string msg) => GD.PrintErr(msg);
}
