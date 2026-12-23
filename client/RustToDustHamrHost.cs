using System;
using System.Collections.Generic;
using System.IO;
using GameCult.Einherjar;
using GameCult.Hamr;
using Godot;
using RustToDust.Core;
using RustToDust.Ymir;
using RustToDust.Ymir.Einheri;

namespace RustToDust.Client;

/// <summary>
/// Thin GameCult.Hamr host adapter over RustToDust's Godot client and <see cref="RustToDustEinheriAdapter"/>.
/// Owns no video muxing, file-IPC polling, or bespoke steering; all session state and brain/intent
/// execution is driven by <see cref="HamrSession"/>.
/// </summary>
internal sealed class RustToDustHamrHost : IHamrHost, IDisposable
{
    private const int DefaultCaptureWidth = 960;
    private const int DefaultCaptureHeight = 540;
    private const int MaxBufferedCollisions = 128;
    private const int MaxBufferedEvents = 128;

    private readonly Main _main;
    private readonly string _sessionDir;
    private readonly string? _initialHull;
    private readonly float? _initialSpawnX;
    private readonly float? _initialSpawnZ;

    private RustToDustEinheriAdapter? _adapter;
    private readonly List<ContenderCollisionRecord> _collisionScratch = new(32);
    private readonly List<HamrCollisionEvent> _pendingCollisions = new(32);
    private readonly List<string> _pendingEvents = new(32);

    private string _cameraMode = "chase";
    private Vector3 _freeCamPos;
    private bool _hasFreeCamPos;
    private bool _hasExplicitCameraOverride;
    private bool _disposed;

    public string SessionDir => _sessionDir;

    public IEinheri Actor => _adapter
        ?? throw new InvalidOperationException("Hamr actor is not bound to an active LocalArenaSession.");

    public SmartObjectOntology? Ontology => RustToDustAffordances.Ontology;

    public RustToDustHamrHost(
        Main main,
        string sessionDir,
        string? initialHull,
        float? initialSpawnX,
        float? initialSpawnZ)
    {
        _main = main ?? throw new ArgumentNullException(nameof(main));
        if (string.IsNullOrWhiteSpace(sessionDir))
        {
            throw new ArgumentException("Session directory cannot be empty.", nameof(sessionDir));
        }

        _sessionDir = Path.GetFullPath(sessionDir);
        Directory.CreateDirectory(_sessionDir);
        _initialHull = string.IsNullOrWhiteSpace(initialHull) ? null : initialHull.Trim();
        _initialSpawnX = initialSpawnX;
        _initialSpawnZ = initialSpawnZ;
        GD.Print($"[Hamr] SessionDir={_sessionDir} hull={_initialHull ?? "(default)"}");
    }

    public bool SetupSession(Main main)
    {
        if (main.Session is not LocalArenaSession local)
        {
            GD.PrintErr("[Hamr] Expected LocalArenaSession.");
            RequestQuit(1);
            return false;
        }

        ConfigureInitialActorPose(local);
        BindAdapter(local);
        ApplyDefaultCamera(local);
        return true;
    }

    public void RebindAfterReset()
    {
        if (_main.Session is LocalArenaSession resetLocal)
        {
            ConfigureInitialActorPose(resetLocal);
            BindAdapter(resetLocal);
            ApplyDefaultCamera(resetLocal);
        }
    }

    public void ReleaseAdapter()
    {
        if (_adapter is not null)
        {
            _adapter.Dispose();
            _adapter = null;
        }
    }

    public void ApplyDevOp(HamrDevOp op)
    {
        if (op is null)
        {
            return;
        }

        if (op.Reset)
        {
            _pendingCollisions.Clear();
            AddEvent("dev_op:reset");
            _main.ResetForHamr();
            RebindAfterReset();
        }

        if (_main.Session is not LocalArenaSession local)
        {
            return;
        }

        ContenderState player = local.LocalContender;
        bool needPoseRefresh = false;
        bool teleportApplied = false;

        string? swapArchetype = !string.IsNullOrWhiteSpace(op.SwapArchetype)
            ? op.SwapArchetype
            : (string.Equals(op.CustomOp, "swap_hull", StringComparison.OrdinalIgnoreCase)
                ? op.CustomPayload
                : null);

        if (!string.IsNullOrWhiteSpace(swapArchetype))
        {
            string trimmed = swapArchetype.Trim();
            if (Catalog.TryGetChassisSpecOrExemplar(trimmed, out ChassisSpec spec))
            {
                ApplyHullWithDefaultLoadout(player, spec);
                needPoseRefresh = true;
                AddEvent($"dev_op:swap_archetype:{spec.Id}");
            }
            else
            {
                GD.PrintErr($"[Hamr] Unknown swap_archetype '{trimmed}'.");
                AddEvent($"dev_op:unknown_archetype:{trimmed}");
            }
        }

        if (op.Teleport is { Length: 2 or 3 } tp)
        {
            float tx = tp[0];
            float tz = tp.Length == 3 ? tp[2] : tp[1];
            bool validY = tp.Length == 2 || float.IsFinite(tp[1]);
            if (float.IsFinite(tx) && float.IsFinite(tz) && validY)
            {
                float? hoverAgl = null;
                if (player.Grid.Spec.IsVtol)
                {
                    if (tp.Length == 3)
                    {
                        float groundY = local.ViewState.Terrain.SampleHeight(tx, tz);
                        hoverAgl = MathF.Max(0f, tp[1] - player.Grid.Spec.HalfHeight - groundY);
                    }
                    else
                    {
                        hoverAgl = MatchRules.VtolDefaultHoverAgl;
                    }
                }

                local.Inner.SetContenderPose(player.Id, tx, tz, player.Yaw, hoverAgl);
                teleportApplied = true;
                AddEvent($"dev_op:teleport:{tx:F1},{tz:F1}");
            }
        }
        if (!teleportApplied && needPoseRefresh)
        {
            float? hoverAgl = player.Grid.Spec.IsVtol ? MatchRules.VtolDefaultHoverAgl : null;
            local.Inner.SetContenderPose(player.Id, player.X, player.Z, player.Yaw, hoverAgl);
        }
    }

    public void SetCamera(float? yawDeg, float? pitchDeg, string? mode)
    {
        if (!string.IsNullOrWhiteSpace(mode))
        {
            string normalized = mode.Trim().ToLowerInvariant().Replace('-', '_');
            _cameraMode = normalized switch
            {
                "topdown" or "top_down" => "top_down",
                "orbit" => "orbit",
                "free" => "free",
                _ => "chase"
            };
            if (_cameraMode == "free" && !_hasFreeCamPos)
            {
                _freeCamPos = _main.Camera.GlobalPosition;
                _hasFreeCamPos = true;
            }
            else if (_cameraMode != "free")
            {
                _hasFreeCamPos = false;
            }
        }

        _hasExplicitCameraOverride = yawDeg.HasValue || pitchDeg.HasValue;

        float yawRad = yawDeg.HasValue && float.IsFinite(yawDeg.Value)
            ? Mathf.DegToRad(yawDeg.Value)
            : _main.CameraYaw;
        float pitchRad = pitchDeg.HasValue && float.IsFinite(pitchDeg.Value)
            ? Math.Clamp(Mathf.DegToRad(pitchDeg.Value), Mathf.DegToRad(-78f), Mathf.DegToRad(62f))
            : _main.CameraPitch;

        _main.ApplyHamrCameraState(yawRad, pitchRad, resetRig: false);
    }

    public bool TryComputeCameraOverride(
        ContenderState player,
        Vector3 posInterp,
        out Vector3 camPos,
        out Vector3 lookDir)
    {
        switch (_cameraMode)
        {
            case "top_down":
            {
                float yaw = _main.CameraYaw;
                Vector3 offset = new(-MathF.Sin(yaw) * 10f, 55f, -MathF.Cos(yaw) * 10f);
                camPos = posInterp + offset;
                lookDir = (posInterp - camPos).Normalized();
                return true;
            }

            case "orbit":
            {
                float yaw = _main.CameraYaw;
                float pitch = Math.Clamp(_main.CameraPitch, Mathf.DegToRad(-78f), Mathf.DegToRad(62f));
                float dist = MathF.Max(14f, player.Grid.Spec.HalfLength * 4.5f);
                float cosP = MathF.Cos(pitch);
                float sinP = MathF.Sin(pitch);
                Vector3 backDir = new Vector3(-MathF.Sin(yaw) * cosP, MathF.Max(0.15f, sinP), -MathF.Cos(yaw) * cosP).Normalized();
                camPos = posInterp + backDir * dist;
                float minTerrainY = _main.Session.ViewState.Terrain.SampleHeight(camPos.X, camPos.Z) + 1.5f;
                if (camPos.Y < minTerrainY)
                {
                    camPos.Y = minTerrainY;
                }
                lookDir = (posInterp + Vector3.Up * 1.0f - camPos).Normalized();
                return true;
            }

            case "free":
            {
                if (!_hasFreeCamPos)
                {
                    _freeCamPos = _main.Camera.GlobalPosition;
                    _hasFreeCamPos = true;
                }
                camPos = _freeCamPos;
                float yaw = _main.CameraYaw;
                float pitch = Math.Clamp(_main.CameraPitch, Mathf.DegToRad(-78f), Mathf.DegToRad(62f));
                float cosP = MathF.Cos(pitch);
                lookDir = new Vector3(MathF.Sin(yaw) * cosP, -MathF.Sin(pitch), MathF.Cos(yaw) * cosP).Normalized();
                return true;
            }

            default:
                camPos = default;
                lookDir = default;
                return false;
        }
    }

    public void SyncPauseState(bool paused)
    {
        _main.SyncHamrPauseState(pausedRenderAlpha: 1f);
    }

    public void FlushRender()
    {
        _main.FlushHamrWorldAndRender(alpha: 1f);
    }

    public string? CaptureFramePng(string outPath)
    {
        if (DisplayServer.GetName() == "headless")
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

    public void CollectAfterPhysicsStep()
    {
        if (_main.Session is not LocalArenaSession local)
        {
            return;
        }

        _collisionScratch.Clear();
        local.Inner.CollectContenderCollisionHits(local.LocalContenderId, _collisionScratch, maxEvents: 32);
        for (int i = 0; i < _collisionScratch.Count && _pendingCollisions.Count < MaxBufferedCollisions; i++)
        {
            ContenderCollisionRecord c = _collisionScratch[i];
            _pendingCollisions.Add(new HamrCollisionEvent
            {
                OtherHandle = c.OtherStableId,
                Kind = c.Kind,
                ApproachSpeed = c.ApproachSpeed,
                Impulse = c.Impulse,
                Point = new[] { c.PointX, c.PointY, c.PointZ },
                SimTimeS = Math.Round(c.SimTimeSec, 4)
            });
        }

        UpdateChaseCameraAutoTrack(local);
    }

    public void RecordSimEvents(IReadOnlyList<ISimEvent> events)
    {
        for (int i = 0; i < events.Count && _pendingEvents.Count < MaxBufferedEvents; i++)
        {
            switch (events[i])
            {
                case BroadcastLineEvent b:
                    AddEvent($"broadcast:{b.Text}");
                    break;
                case ContenderEliminatedEvent e:
                    AddEvent($"eliminated:victim={e.VictimId},killer={e.KillerId}");
                    break;
                case SpectatorDestroyedEvent s:
                    AddEvent($"spectator_destroyed:spec={s.SpectatorId},killer={s.KillerContenderId}");
                    break;
                case ContenderLoadoutEvent l:
                    AddEvent($"loadout:contender={l.ContenderId},chassis={l.ChassisId}");
                    break;
                case OverheatAlertEvent o when o.IsOverheating:
                    AddEvent($"overheat:contender={o.ContenderId}");
                    break;
                case WallBreachEvent w:
                    AddEvent($"wall_breach:bldg={w.BuildingId},zone={w.ZoneIndex}");
                    break;
                case StadiumGoalEvent g:
                    AddEvent($"stadium_goal:scorer={g.ScorerContenderId},sign={g.GoalSign}");
                    break;
                case MatchStartedEvent:
                    AddEvent("match_started");
                    break;
                case MatchResetEvent:
                    AddEvent("match_reset");
                    break;
            }
        }
    }

    public void DrainCollisions(List<HamrCollisionEvent> destination)
    {
        if (_pendingCollisions.Count == 0)
        {
            return;
        }
        destination.AddRange(_pendingCollisions);
        _pendingCollisions.Clear();
    }

    public void DrainEvents(List<string> destination)
    {
        if (_pendingEvents.Count == 0)
        {
            return;
        }
        destination.AddRange(_pendingEvents);
        _pendingEvents.Clear();
    }

    public void RequestQuit(int exitCode)
    {
        Dispose();
        _main.GetTree().Quit(exitCode);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ReleaseAdapter();
    }

    private void BindAdapter(LocalArenaSession local)
    {
        ReleaseAdapter();
        _adapter = new RustToDustEinheriAdapter(local.Inner, local.LocalContenderId, takeExternalControl: true);
    }

    private void ConfigureInitialActorPose(LocalArenaSession local)
    {
        ContenderState player = local.LocalContender;
        bool hullChanged = false;
        if (_initialHull is not null)
        {
            if (Catalog.TryGetChassisSpecOrExemplar(_initialHull, out ChassisSpec spec))
            {
                ApplyHullWithDefaultLoadout(player, spec);
                hullChanged = true;
            }
            else
            {
                GD.PrintErr($"[Hamr] Unknown --hull '{_initialHull}', keeping '{player.Grid.Spec.Id}'.");
            }
        }

        if (hullChanged || _initialSpawnX.HasValue || _initialSpawnZ.HasValue)
        {
            float targetX = _initialSpawnX ?? player.X;
            float targetZ = _initialSpawnZ ?? player.Z;
            float? hoverAgl = player.Grid.Spec.IsVtol ? MatchRules.VtolDefaultHoverAgl : null;
            local.Inner.SetContenderPose(player.Id, targetX, targetZ, player.Yaw, hoverAgl);
        }
    }

    private void ApplyDefaultCamera(LocalArenaSession local)
    {
        ContenderState player = local.LocalContender;
        float initPitch = ComputeDefaultChasePitch(player);
        _cameraMode = "chase";
        _hasFreeCamPos = false;
        _hasExplicitCameraOverride = false;
        _main.ApplyHamrCameraState(player.Yaw, initPitch, resetRig: true);
    }

    private float ComputeDefaultChasePitch(ContenderState player) =>
        player.Grid.Spec.IsVtol
            ? Mathf.DegToRad(5f)
            : (_main.MapKind == ArenaMapKind.Sion ? Mathf.DegToRad(5f) : Mathf.DegToRad(12f));

    private void UpdateChaseCameraAutoTrack(LocalArenaSession local)
    {
        if (_cameraMode != "chase" || _hasExplicitCameraOverride || _adapter is null)
        {
            return;
        }

        ContenderState player = local.LocalContender;
        if (player.IsInDropPod || !player.Alive || player.WaitingForRespawn)
        {
            return;
        }
        float targetYaw = player.Yaw;
        float targetPitch = ComputeDefaultChasePitch(player);

        if (_adapter.HasActiveAimTarget)
        {
            System.Numerics.Vector3 aimPos = _adapter.LastAimWorldPos;
            float eyeY = MatchRules.GetObserverEyeY(player.Y, player.Grid.Spec);
            float dx = aimPos.X - player.X;
            float dy = aimPos.Y - eyeY;
            float dz = aimPos.Z - player.Z;
            float horizDist = MathF.Sqrt(dx * dx + dz * dz);
            if (float.IsFinite(dx) && float.IsFinite(dy) && float.IsFinite(dz) && horizDist > 0.25f)
            {
                targetYaw = MathF.Atan2(dx, dz);
                float aimPitchDown = MathF.Atan2(-dy, horizDist);
                targetPitch = Math.Clamp(aimPitchDown, Mathf.DegToRad(5f), Mathf.DegToRad(22f));
            }
        }

        if (!float.IsFinite(targetYaw))
        {
            targetYaw = 0f;
        }
        if (!float.IsFinite(targetPitch))
        {
            targetPitch = ComputeDefaultChasePitch(player);
        }

        float curYaw = float.IsFinite(_main.CameraYaw) ? _main.CameraYaw : targetYaw;
        float curPitch = float.IsFinite(_main.CameraPitch) ? _main.CameraPitch : targetPitch;
        float yawDelta = WrapAngleRad(targetYaw - curYaw);
        float pitchDelta = targetPitch - curPitch;
        if (MathF.Abs(yawDelta) <= 1e-4f && MathF.Abs(pitchDelta) <= 1e-4f &&
            float.IsFinite(_main.CameraYaw) && float.IsFinite(_main.CameraPitch))
        {
            return;
        }

        float alpha = 1f - MathF.Exp(-6.0f * ArenaSession.FixedDt);
        float newYaw = WrapAngleRad(curYaw + yawDelta * alpha);
        float newPitch = curPitch + pitchDelta * alpha;
        _main.ApplyHamrCameraState(newYaw, newPitch, resetRig: false);
    }

    private static float WrapAngleRad(float angle)
    {
        if (!float.IsFinite(angle))
        {
            return 0f;
        }
        return MathF.IEEERemainder(angle, MathF.Tau);
    }

    private void AddEvent(string message)
    {
        if (_pendingEvents.Count < MaxBufferedEvents)
        {
            _pendingEvents.Add(message);
        }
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
}
