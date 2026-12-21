using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Godot;
using RustToDust.Core;
using RustToDust.Ymir;

namespace RustToDust.Client;

internal sealed class AgentPlaytestCommand
{
    [JsonPropertyName("duration_s")]
    public double? DurationS { get; set; }

    [JsonPropertyName("capture_fps")]
    public double? CaptureFps { get; set; }

    [JsonPropertyName("throttle")]
    public float Throttle { get; set; }

    [JsonPropertyName("steer")]
    public float Steer { get; set; }

    [JsonPropertyName("strafe")]
    public float Strafe { get; set; }

    [JsonPropertyName("ascend")]
    public float Ascend { get; set; }

    [JsonPropertyName("look_yaw_deg")]
    public float? LookYawDeg { get; set; }

    [JsonPropertyName("look_pitch_deg")]
    public float? LookPitchDeg { get; set; }

    [JsonPropertyName("fire")]
    public bool Fire { get; set; }

    [JsonPropertyName("boost")]
    public bool Boost { get; set; }

    [JsonPropertyName("heal_quick")]
    public bool HealQuick { get; set; }

    [JsonPropertyName("heal_long")]
    public bool HealLong { get; set; }

    [JsonPropertyName("swap_hull")]
    public string? SwapHull { get; set; }

    [JsonPropertyName("teleport")]
    public float[]? Teleport { get; set; }

    [JsonPropertyName("move_to")]
    public float[]? MoveTo { get; set; }

    [JsonPropertyName("hover_alt")]
    public float? HoverAlt { get; set; }

    [JsonPropertyName("quit")]
    public bool Quit { get; set; }
}

internal sealed class AgentPlaytestCollisionDto
{
    [JsonPropertyName("other_stable_id")]
    public ulong OtherStableId { get; set; }

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("approach_speed")]
    public float ApproachSpeed { get; set; }

    [JsonPropertyName("impulse")]
    public float Impulse { get; set; }

    [JsonPropertyName("point")]
    public float[] Point { get; set; } = Array.Empty<float>();

    [JsonPropertyName("sim_time_s")]
    public double SimTimeS { get; set; }
}

internal sealed class AgentPlaytestState
{
    [JsonPropertyName("step")]
    public int Step { get; set; }

    [JsonPropertyName("sim_time_s")]
    public double SimTimeS { get; set; }

    [JsonPropertyName("hull")]
    public string Hull { get; set; } = string.Empty;

    [JsonPropertyName("pos")]
    public float[] Pos { get; set; } = Array.Empty<float>();

    [JsonPropertyName("vel")]
    public float[] Vel { get; set; } = Array.Empty<float>();

    [JsonPropertyName("speed_mps")]
    public float SpeedMps { get; set; }

    [JsonPropertyName("alt_m")]
    public float AltM { get; set; }

    [JsonPropertyName("yaw_deg")]
    public float YawDeg { get; set; }

    [JsonPropertyName("pitch_deg")]
    public float PitchDeg { get; set; }

    [JsonPropertyName("hull_yaw_deg")]
    public float HullYawDeg { get; set; }

    [JsonPropertyName("hp")]
    public float Hp { get; set; }

    [JsonPropertyName("max_hp")]
    public float MaxHp { get; set; }

    [JsonPropertyName("grounded")]
    public bool Grounded { get; set; }

    [JsonPropertyName("collision_events")]
    public List<AgentPlaytestCollisionDto> CollisionEvents { get; set; } = new();

    [JsonPropertyName("avg_fps")]
    public double AvgFps { get; set; }

    [JsonPropertyName("clip_path")]
    public string? ClipPath { get; set; }

    [JsonPropertyName("last_frame_path")]
    public string? LastFramePath { get; set; }

    [JsonPropertyName("quit")]
    public bool Quit { get; set; }
}

internal sealed class AgentPlaytestReady
{
    [JsonPropertyName("step")]
    public int Step { get; set; }

    [JsonPropertyName("sim_time_s")]
    public double SimTimeS { get; set; }

    [JsonPropertyName("hull")]
    public string Hull { get; set; } = string.Empty;

    [JsonPropertyName("state_path")]
    public string StatePath { get; set; } = string.Empty;

    [JsonPropertyName("frame_path")]
    public string? FramePath { get; set; }

    [JsonPropertyName("ffmpeg_available")]
    public bool FfmpegAvailable { get; set; }

    [JsonPropertyName("capture_width")]
    public int CaptureWidth { get; set; }

    [JsonPropertyName("capture_height")]
    public int CaptureHeight { get; set; }
}

/// <summary>
/// Chunked pause-step-record-act playtest harness driven by file IPC in <c>&lt;session_dir&gt;</c>.
/// Zero overhead when <c>--agent-playtest</c> is absent.
/// </summary>
internal sealed class AgentPlaytestHarness
{
    private enum HarnessPhase
    {
        WaitingForSession,
        SettlingInitialFrames,
        IdleWaitingForCommand,
        RunningWindow,
        SettlingWindowEnd,
        Done
    }

    private const int DefaultCaptureWidth = 960;
    private const int DefaultCaptureHeight = 540;
    private const int InitialSettleFrames = 6;
    private const int WindowEndSettleFrames = 2;
    private const double DefaultIdleTimeoutSec = 600.0;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _sessionDir;
    private readonly string? _initialHull;
    private readonly float? _initialSpawnX;
    private readonly float? _initialSpawnZ;
    private readonly bool _ffmpegAvailable;

    private HarnessPhase _phase = HarnessPhase.WaitingForSession;
    private int _settleFramesRemaining;
    private int _nextStepIndex = 1;
    private double _idleElapsedSec;
    private int _cmdReadErrorCount;

    private AgentPlaytestCommand _activeCommand = new();
    private double _windowDurationSimSec;
    private double _windowSimElapsedSec;
    private double _windowCaptureFps = 10.0;
    private double _windowCaptureIntervalSec = 0.1;
    private double _windowNextCaptureSimSec;
    private string _windowFramesDir = string.Empty;
    private int _windowFrameIndex;
    private int _windowRenderFrames;
    private long _windowWallStartTicks;
    private bool _pendingHealQuick;
    private bool _pendingHealLong;
    private byte _repairSeq;
    private readonly List<ContenderCollisionRecord> _windowCollisions = new(32);

    public bool IsSimulationPaused { get; private set; } = true;

    public AgentPlaytestHarness(
        string sessionDir,
        string? initialHull,
        float? initialSpawnX,
        float? initialSpawnZ)
    {
        _sessionDir = Path.GetFullPath(sessionDir);
        Directory.CreateDirectory(_sessionDir);
        _initialHull = string.IsNullOrWhiteSpace(initialHull) ? null : initialHull.Trim();
        _initialSpawnX = initialSpawnX;
        _initialSpawnZ = initialSpawnZ;
        _ffmpegAvailable = ProbeFfmpegAvailable();
        GD.Print($"[AgentPlaytest] SessionDir={_sessionDir} hull={_initialHull ?? "(default)"} ffmpeg={_ffmpegAvailable}");
    }

    public void SetupSession(Main main)
    {
        if (main.Session is not LocalArenaSession local)
        {
            GD.PrintErr("[AgentPlaytest] Expected LocalArenaSession.");
            _phase = HarnessPhase.Done;
            main.GetTree().Quit(1);
            return;
        }

        var player = local.LocalContender;
        bool hullChanged = false;
        if (_initialHull is not null)
        {
            if (Catalog.TryGetChassisSpecOrExemplar(_initialHull, out var spec))
            {
                ApplyHullWithDefaultLoadout(player, spec);
                hullChanged = true;
            }
            else
            {
                GD.PrintErr($"[AgentPlaytest] Unknown --hull '{_initialHull}', keeping '{player.Grid.Spec.Id}'.");
            }
        }

        if (hullChanged || _initialSpawnX.HasValue || _initialSpawnZ.HasValue)
        {
            float targetX = _initialSpawnX ?? player.X;
            float targetZ = _initialSpawnZ ?? player.Z;
            float? hoverAgl = player.Grid.Spec.IsVtol ? MatchRules.VtolDefaultHoverAgl : null;
            local.Inner.SetContenderPose(player.Id, targetX, targetZ, player.Yaw, hoverAgl);
        }

        float initPitch = player.Grid.Spec.IsVtol
            ? Mathf.DegToRad(5f)
            : (main.MapKind == ArenaMapKind.Sion ? Mathf.DegToRad(5f) : Mathf.DegToRad(12f));
        main.ApplyPlaytestCameraState(player.Yaw, initPitch, resetRig: true);
        main.FlushPlaytestWorldAndRender(alpha: 1f);
        IsSimulationPaused = true;
        main.SyncPlaytestPauseState(pausedRenderAlpha: 1f);

        _settleFramesRemaining = InitialSettleFrames;
        _phase = HarnessPhase.SettlingInitialFrames;
    }

    public PlayerInput BuildStepInput(Main main)
    {
        var session = main.Session;
        var state = session.ViewState;
        var local = session.LocalContender;
        var spec = local.Grid.Spec;
        var cmd = _activeCommand;

        float throttle;
        float steer;
        bool brake = false;

        if (cmd.MoveTo is { Length: >= 2 } &&
            float.IsFinite(cmd.MoveTo[0]) &&
            float.IsFinite(cmd.MoveTo[1]))
        {
            float dx = cmd.MoveTo[0] - local.X;
            float dz = cmd.MoveTo[1] - local.Z;
            float dist = MathF.Sqrt(dx * dx + dz * dz);
            if (dist <= 2.0f)
            {
                throttle = 0f;
                steer = 0f;
                brake = true;
            }
            else
            {
                float desiredYaw = MathF.Atan2(dx, dz);
                if (spec.IsVtol)
                {
                    if (!cmd.LookYawDeg.HasValue)
                    {
                        float yawDelta = MatchRules.NormalizeAngle(desiredYaw - main.CameraYaw);
                        float maxStep = 2.6f * ArenaSession.FixedDt;
                        float nextCamYaw = main.CameraYaw + Math.Clamp(yawDelta, -maxStep, maxStep);
                        main.ApplyPlaytestCameraState(nextCamYaw, main.CameraPitch, resetRig: false);
                    }
                    float fwdX = MathF.Sin(local.Yaw);
                    float fwdZ = MathF.Cos(local.Yaw);
                    float rightX = -fwdZ;
                    float rightZ = fwdX;
                    float dirX = dx / dist;
                    float dirZ = dz / dist;
                    float localFwd = dirX * fwdX + dirZ * fwdZ;
                    float localRight = dirX * rightX + dirZ * rightZ;
                    float speedMag = Math.Clamp(dist / 12f, 0.25f, 1.0f);
                    throttle = localFwd * speedMag;
                    steer = localRight * speedMag;
                }
                else
                {
                    float yawError = MatchRules.NormalizeAngle(desiredYaw - local.Yaw);
                    steer = -Math.Clamp(yawError * 1.95f, -1f, 1f);
                    throttle = MathF.Abs(yawError) > 0.85f
                        ? 0.30f
                        : Math.Clamp(dist / 8f, 0.35f, 1.0f);
                }
            }
        }
        else
        {
            throttle = float.IsFinite(cmd.Throttle) ? Math.Clamp(cmd.Throttle, -1f, 1f) : 0f;
            float rawSteer = float.IsFinite(cmd.Steer) ? cmd.Steer : 0f;
            float rawStrafe = float.IsFinite(cmd.Strafe) ? cmd.Strafe : 0f;
            steer = Math.Clamp(rawSteer + rawStrafe, -1f, 1f);
        }

        float ascend;
        if (cmd.HoverAlt.HasValue && float.IsFinite(cmd.HoverAlt.Value) && spec.IsVtol)
        {
            float horizSpeedSq = local.VelX * local.VelX + local.VelZ * local.VelZ;
            float fwdX, fwdZ;
            if (horizSpeedSq > 0.25f)
            {
                float invSpeed = 1f / MathF.Sqrt(horizSpeedSq);
                fwdX = local.VelX * invSpeed;
                fwdZ = local.VelZ * invSpeed;
            }
            else
            {
                fwdX = MathF.Sin(main.CameraYaw);
                fwdZ = MathF.Cos(main.CameraYaw);
            }

            float groundHere = state.Terrain.SampleHeight(local.X, local.Z);
            float groundAhead15 = state.Terrain.SampleHeight(local.X + fwdX * 15f, local.Z + fwdZ * 15f);
            float groundAhead30 = state.Terrain.SampleHeight(local.X + fwdX * 30f, local.Z + fwdZ * 30f);
            float groundY = MathF.Max(groundHere, MathF.Max(groundAhead15, groundAhead30));
            float targetBottomY = groundY + MathF.Max(0f, cmd.HoverAlt.Value);
            float currBottomY = local.Y - spec.HalfHeight;
            float altErr = targetBottomY - currBottomY;
            ascend = MathF.Abs(altErr) <= 0.15f ? 0f : Math.Clamp(altErr / 3.5f, -1f, 1f);
        }
        else
        {
            ascend = float.IsFinite(cmd.Ascend) ? Math.Clamp(cmd.Ascend, -1f, 1f) : 0f;
        }

        if (cmd.Boost && !spec.IsVtol && ascend <= 0.1f &&
            (MathF.Abs(throttle) > ContenderScramble.CommandThrottleThreshold ||
             MathF.Abs(steer) > ContenderScramble.CommandSteerThreshold))
        {
            ascend = 1.0f;
        }

        var (aimX, aimY, aimZ) = main.ProbeCenterScreenAim();
        byte fireGroupMask = cmd.Fire ? WeaponGroupRules.AllGroupsMask : (byte)0;

        bool healQuick = _pendingHealQuick;
        bool healLong = _pendingHealLong;
        byte repairSeq = 0;
        if (healQuick || healLong)
        {
            _repairSeq = _repairSeq == byte.MaxValue ? (byte)1 : (byte)(_repairSeq + 1);
            repairSeq = _repairSeq;
            _pendingHealQuick = false;
            _pendingHealLong = false;
        }

        return new PlayerInput(
            Throttle: throttle,
            Steer: steer,
            AimWorldX: aimX,
            AimWorldZ: aimZ,
            Fire: cmd.Fire,
            InteractPickup: false,
            Brake: brake,
            AimWorldY: aimY,
            VerticalThrottle: ascend,
            FireGroupMask: fireGroupMask,
            UseRepairPatch: healLong,
            UseRepairSeq: repairSeq,
            UseNanokit: healQuick);
    }

    public void OnAfterPhysicsStep(Main main, double delta)
    {
        if (_phase != HarnessPhase.RunningWindow)
        {
            return;
        }

        if (main.Session is LocalArenaSession local)
        {
            local.Inner.CollectContenderCollisionHits(local.LocalContenderId, _windowCollisions, maxEvents: 32);
        }

        _windowSimElapsedSec += delta;
        if (_windowSimElapsedSec + 1e-6 >= _windowDurationSimSec)
        {
            IsSimulationPaused = true;
            main.SyncPlaytestPauseState(pausedRenderAlpha: 1f);
            _settleFramesRemaining = WindowEndSettleFrames;
            _phase = HarnessPhase.SettlingWindowEnd;
        }
    }

    public void OnProcessFrame(Main main, float realDt)
    {
        switch (_phase)
        {
            case HarnessPhase.SettlingInitialFrames:
            {
                _settleFramesRemaining--;
                if (_settleFramesRemaining <= 0)
                {
                    string framePath = Path.Combine(_sessionDir, "frame_0000.png");
                    string? savedFrame = CaptureViewportPng(main, framePath);
                    string statePath = Path.Combine(_sessionDir, "state_0000.json");
                    var stateObj = BuildStateSnapshot(main, step: 0, avgFps: 0.0, clipPath: null, lastFramePath: savedFrame, quit: false);
                    WriteJsonAtomic(statePath, stateObj);

                    var readyObj = new AgentPlaytestReady
                    {
                        Step = 0,
                        SimTimeS = stateObj.SimTimeS,
                        Hull = stateObj.Hull,
                        StatePath = statePath,
                        FramePath = savedFrame,
                        FfmpegAvailable = _ffmpegAvailable,
                        CaptureWidth = DefaultCaptureWidth,
                        CaptureHeight = DefaultCaptureHeight
                    };
                    WriteJsonAtomic(Path.Combine(_sessionDir, "ready.json"), readyObj);
                    _idleElapsedSec = 0.0;
                    _phase = HarnessPhase.IdleWaitingForCommand;
                    GD.Print($"[AgentPlaytest] Ready at sim_time={stateObj.SimTimeS:F2}s hull={stateObj.Hull}");
                }
                break;
            }

            case HarnessPhase.IdleWaitingForCommand:
            {
                _idleElapsedSec += realDt;
                if (_idleElapsedSec >= DefaultIdleTimeoutSec)
                {
                    GD.Print($"[AgentPlaytest] Idle timeout ({DefaultIdleTimeoutSec:F0}s) reached; exiting cleanly.");
                    _phase = HarnessPhase.Done;
                    main.GetTree().Quit(0);
                    return;
                }

                string cmdPath = Path.Combine(_sessionDir, $"cmd_{_nextStepIndex:D4}.json");
                if (!File.Exists(cmdPath))
                {
                    return;
                }

                if (!TryLoadCommand(cmdPath, out var cmd))
                {
                    return;
                }

                BeginCommand(main, cmd);
                break;
            }

            case HarnessPhase.RunningWindow:
            {
                _windowRenderFrames++;
                if (_windowSimElapsedSec >= _windowNextCaptureSimSec)
                {
                    string seqPath = Path.Combine(_windowFramesDir, $"f_{_windowFrameIndex:D4}.png");
                    if (CaptureViewportPng(main, seqPath) is not null)
                    {
                        _windowFrameIndex++;
                    }
                    while (_windowNextCaptureSimSec <= _windowSimElapsedSec)
                    {
                        _windowNextCaptureSimSec += _windowCaptureIntervalSec;
                    }
                }
                break;
            }

            case HarnessPhase.SettlingWindowEnd:
            {
                _settleFramesRemaining--;
                if (_settleFramesRemaining <= 0)
                {
                    FinalizeWindow(main);
                }
                break;
            }
        }
    }

    private bool TryLoadCommand(string cmdPath, out AgentPlaytestCommand cmd)
    {
        try
        {
            string raw = File.ReadAllText(cmdPath, Utf8NoBom);
            cmd = JsonSerializer.Deserialize<AgentPlaytestCommand>(raw, JsonOptions) ?? new AgentPlaytestCommand();
            _cmdReadErrorCount = 0;
            return true;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _cmdReadErrorCount++;
            if (_cmdReadErrorCount >= 15)
            {
                GD.PrintErr($"[AgentPlaytest] Failed reading '{cmdPath}': {ex.Message}");
                cmd = new AgentPlaytestCommand { Quit = true, DurationS = 0.0 };
                return true;
            }
            cmd = null!;
            return false;
        }
    }

    private void BeginCommand(Main main, AgentPlaytestCommand cmd)
    {
        _activeCommand = cmd;
        _idleElapsedSec = 0.0;
        int stepIdx = _nextStepIndex;
        double durationS = cmd.DurationS.HasValue && double.IsFinite(cmd.DurationS.Value)
            ? Math.Max(0.0, cmd.DurationS.Value)
            : (cmd.Quit ? 0.0 : 1.0);

        if (main.Session is LocalArenaSession local)
        {
            var player = local.LocalContender;
            bool needPoseRefresh = false;

            if (!string.IsNullOrWhiteSpace(cmd.SwapHull))
            {
                if (Catalog.TryGetChassisSpecOrExemplar(cmd.SwapHull.Trim(), out var spec))
                {
                    ApplyHullWithDefaultLoadout(player, spec);
                    needPoseRefresh = true;
                }
                else
                {
                    GD.PrintErr($"[AgentPlaytest] Unknown swap_hull '{cmd.SwapHull}'.");
                }
            }

            if (cmd.Teleport is { Length: >= 2 } &&
                float.IsFinite(cmd.Teleport[0]) &&
                float.IsFinite(cmd.Teleport[^1]))
            {
                float tx = cmd.Teleport[0];
                float tz = cmd.Teleport.Length >= 3 ? cmd.Teleport[2] : cmd.Teleport[1];
                float? hoverAgl = null;
                if (player.Grid.Spec.IsVtol)
                {
                    if (cmd.Teleport.Length >= 3 && float.IsFinite(cmd.Teleport[1]))
                    {
                        float groundY = local.ViewState.Terrain.SampleHeight(tx, tz);
                        hoverAgl = MathF.Max(0f, cmd.Teleport[1] - player.Grid.Spec.HalfHeight - groundY);
                    }
                    else
                    {
                        hoverAgl = MatchRules.VtolDefaultHoverAgl;
                    }
                }
                local.Inner.SetContenderPose(player.Id, tx, tz, player.Yaw, hoverAgl);
                needPoseRefresh = false;
            }
            else if (needPoseRefresh)
            {
                float? hoverAgl = player.Grid.Spec.IsVtol ? MatchRules.VtolDefaultHoverAgl : null;
                local.Inner.SetContenderPose(player.Id, player.X, player.Z, player.Yaw, hoverAgl);
            }
        }

        if (cmd.LookYawDeg.HasValue && float.IsFinite(cmd.LookYawDeg.Value))
        {
            float yawRad = Mathf.DegToRad(cmd.LookYawDeg.Value);
            float pitchRad = cmd.LookPitchDeg.HasValue && float.IsFinite(cmd.LookPitchDeg.Value)
                ? Math.Clamp(Mathf.DegToRad(cmd.LookPitchDeg.Value), Mathf.DegToRad(-78f), Mathf.DegToRad(62f))
                : main.CameraPitch;
            main.ApplyPlaytestCameraState(yawRad, pitchRad, resetRig: false);
        }
        else if (cmd.LookPitchDeg.HasValue && float.IsFinite(cmd.LookPitchDeg.Value))
        {
            float pitchRad = Math.Clamp(Mathf.DegToRad(cmd.LookPitchDeg.Value), Mathf.DegToRad(-78f), Mathf.DegToRad(62f));
            main.ApplyPlaytestCameraState(main.CameraYaw, pitchRad, resetRig: false);
        }

        main.FlushPlaytestWorldAndRender(alpha: 1f);

        if (durationS <= 0.0)
        {
            string framePath = Path.Combine(_sessionDir, $"frame_{stepIdx:D4}.png");
            string? savedFrame = CaptureViewportPng(main, framePath);
            string statePath = Path.Combine(_sessionDir, $"state_{stepIdx:D4}.json");
            var stateObj = BuildStateSnapshot(main, stepIdx, avgFps: 0.0, clipPath: null, lastFramePath: savedFrame, quit: cmd.Quit);
            WriteJsonAtomic(statePath, stateObj);
            _nextStepIndex++;

            if (cmd.Quit)
            {
                _phase = HarnessPhase.Done;
                main.GetTree().Quit(0);
            }
            return;
        }

        _windowDurationSimSec = durationS;
        _windowSimElapsedSec = 0.0;
        _windowCaptureFps = cmd.CaptureFps.HasValue && double.IsFinite(cmd.CaptureFps.Value)
            ? Math.Clamp(cmd.CaptureFps.Value, 1.0, 60.0)
            : 10.0;
        _windowCaptureIntervalSec = 1.0 / _windowCaptureFps;
        _windowNextCaptureSimSec = 0.0;
        _windowFramesDir = Path.Combine(_sessionDir, $"frames_{stepIdx:D4}");
        Directory.CreateDirectory(_windowFramesDir);
        _windowFrameIndex = 0;
        _windowRenderFrames = 0;
        _windowWallStartTicks = Stopwatch.GetTimestamp();
        _pendingHealQuick = cmd.HealQuick;
        _pendingHealLong = cmd.HealLong;
        _windowCollisions.Clear();

        IsSimulationPaused = false;
        main.SyncPlaytestPauseState(pausedRenderAlpha: 1f);
        _phase = HarnessPhase.RunningWindow;
    }

    private void FinalizeWindow(Main main)
    {
        int stepIdx = _nextStepIndex;
        string lastFramePath = Path.Combine(_sessionDir, $"frame_{stepIdx:D4}.png");
        string? savedFrame = CaptureViewportPng(main, lastFramePath);

        double wallSec = (Stopwatch.GetTimestamp() - _windowWallStartTicks) / (double)Stopwatch.Frequency;
        double avgFps = wallSec > 0.001 ? _windowRenderFrames / wallSec : 0.0;

        string? clipPath = null;
        if (_ffmpegAvailable && _windowFrameIndex > 0)
        {
            string candidateClip = Path.Combine(_sessionDir, $"clip_{stepIdx:D4}.mp4");
            if (TryMuxFramesToMp4(_windowFramesDir, _windowCaptureFps, candidateClip))
            {
                clipPath = candidateClip;
            }
        }

        string statePath = Path.Combine(_sessionDir, $"state_{stepIdx:D4}.json");
        var stateObj = BuildStateSnapshot(main, stepIdx, avgFps, clipPath, savedFrame, quit: _activeCommand.Quit);
        WriteJsonAtomic(statePath, stateObj);

        _nextStepIndex++;
        _idleElapsedSec = 0.0;

        if (_activeCommand.Quit)
        {
            _phase = HarnessPhase.Done;
            main.GetTree().Quit(0);
            return;
        }

        _phase = HarnessPhase.IdleWaitingForCommand;
    }

    private AgentPlaytestState BuildStateSnapshot(
        Main main,
        int step,
        double avgFps,
        string? clipPath,
        string? lastFramePath,
        bool quit)
    {
        var session = main.Session;
        var state = session.ViewState;
        var player = session.LocalContender;
        float terrainY = state.Terrain.SampleHeight(player.X, player.Z);
        float altM = MathF.Max(0f, player.Y - player.Grid.Spec.HalfHeight - terrainY);
        bool grounded = session is LocalArenaSession local
            ? local.Inner.IsContenderGrounded(session.LocalContenderId)
            : (player.Y - player.Grid.Spec.HalfHeight - terrainY) <= 0.45f;

        var collisions = new List<AgentPlaytestCollisionDto>(_windowCollisions.Count);
        for (int i = 0; i < _windowCollisions.Count; i++)
        {
            var c = _windowCollisions[i];
            collisions.Add(new AgentPlaytestCollisionDto
            {
                OtherStableId = c.OtherStableId,
                Kind = c.Kind,
                ApproachSpeed = c.ApproachSpeed,
                Impulse = c.Impulse,
                Point = new[] { c.PointX, c.PointY, c.PointZ },
                SimTimeS = Math.Round(c.SimTimeSec, 4)
            });
        }

        float yawDeg = Mathf.RadToDeg(MatchRules.NormalizeAngle(main.CameraYaw));
        float pitchDeg = Mathf.RadToDeg(main.CameraPitch);
        float hullYawDeg = Mathf.RadToDeg(MatchRules.NormalizeAngle(player.Yaw));

        return new AgentPlaytestState
        {
            Step = step,
            SimTimeS = Math.Round(state.Time, 4),
            Hull = player.Grid.Spec.Id,
            Pos = new[] { player.X, player.Y, player.Z },
            Vel = new[] { player.VelX, player.VelY, player.VelZ },
            SpeedMps = player.Speed,
            AltM = altM,
            YawDeg = yawDeg,
            PitchDeg = pitchDeg,
            HullYawDeg = hullYawDeg,
            Hp = player.Grid.CoreHp,
            MaxHp = player.Grid.MaxCoreHp,
            Grounded = grounded,
            CollisionEvents = collisions,
            AvgFps = Math.Round(avgFps, 2),
            ClipPath = clipPath,
            LastFramePath = lastFramePath,
            Quit = quit
        };
    }

    private static string? CaptureViewportPng(Main main, string outPath)
    {
        if (DisplayServer.GetName() == "headless")
        {
            return null;
        }
        var img = main.GetViewport()?.GetTexture()?.GetImage();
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
        var err = img.SavePng(outPath);
        if (err != Error.Ok)
        {
            GD.PrintErr($"[AgentPlaytest] Failed saving PNG '{outPath}': {err}");
            return null;
        }
        return outPath;
    }

    private static void ApplyHullWithDefaultLoadout(ContenderState player, ChassisSpec spec)
    {
        player.Grid.SwapChassis(spec);
        if (Catalog.TryGetPackage(spec.Id) is { } pkg)
        {
            var existing = new List<MountedModule>(player.Grid.Mounted);
            for (int i = 0; i < existing.Count; i++)
            {
                player.Grid.TryJettisonMounted(existing[i].HardpointId, out _);
            }
            foreach (var kv in pkg.DefaultLoadout)
            {
                if (Catalog.TryGetModule(kv.Value, out var mod))
                {
                    player.Grid.TryMount(mod, kv.Key);
                }
            }
            WeaponGroupRules.GenerateWeaponGroups(player.Grid);
        }
        player.LoadoutVersion++;
    }

    private static bool ProbeFfmpegAvailable()
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "ffmpeg",
                    Arguments = "-version",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };
            if (!proc.Start())
            {
                return false;
            }
            proc.WaitForExit(3000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryMuxFramesToMp4(string framesDir, double fps, string outClipPath)
    {
        string inputPattern = Path.Combine(framesDir, "f_%04d.png");
        string fpsStr = fps.ToString("0.###", CultureInfo.InvariantCulture);
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "ffmpeg",
                    Arguments = $"-y -framerate {fpsStr} -i \"{inputPattern}\" -c:v libx264 -pix_fmt yuv420p -crf 26 -movflags +faststart \"{outClipPath}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };
            if (!proc.Start())
            {
                return false;
            }
            string stderr = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(30_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                GD.PrintErr($"[AgentPlaytest] ffmpeg mux timed out for '{outClipPath}'.");
                return false;
            }
            if (proc.ExitCode != 0 || !File.Exists(outClipPath))
            {
                GD.PrintErr($"[AgentPlaytest] ffmpeg mux failed (exit={proc.ExitCode}): {stderr}");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[AgentPlaytest] ffmpeg mux error: {ex.Message}");
            return false;
        }
    }

    private static void WriteJsonAtomic<T>(string path, T payload)
    {
        string tmpPath = path + ".tmp";
        string json = JsonSerializer.Serialize(payload, JsonOptions) + System.Environment.NewLine;
        File.WriteAllText(tmpPath, json, Utf8NoBom);
        File.Move(tmpPath, path, overwrite: true);
    }
}
