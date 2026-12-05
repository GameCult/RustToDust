using System;
using System.Collections.Generic;
using System.Diagnostics;
using Godot;
using RustToDust.Core;
using RustToDust.Ymir;

namespace RustToDust.Client;

/// <summary>
/// Root Godot node for Rust to Dust.
/// Godot physics is Dummy; <see cref="ArenaSession"/> owns 100% of vehicle, thermal, spectator, and terrain physics at 60 Hz.
/// </summary>
public partial class Main : Node3D
{
    private TerrainRenderer _terrain = null!;
    private SionMapRenderer _sionMap = null!;
    private ArenaRenderer _arena = null!;
    private Camera3D _camera = null!;
    private Hud _hud = null!;
    private DirectionalLight3D _sun = null!;
    private ProceduralSkyMaterial _skyMat = null!;
    private Godot.Environment _env = null!;
    private ArenaSession? _session;
    private ArenaMapKind _mapKind = ArenaMapKind.Sion;

    private PlayerInput? _scriptedInput;
    private float _cameraYaw;
    private float _cameraPitch = Mathf.DegToRad(5f);
    private float _cameraZoom = 1.0f;
    private float _smoothedShoulderY;
    private string? _lastCamChassisId;
    private float _elapsedSeconds;
    private bool _interactQueued;
    private int _seed = 42;

    // Temporary Step 1/Step 3 perf probe (enabled only when RTD_PERF_FRAMES is set)
    private int _perfTargetFrames;
    private int _perfFrameCount;
    private int _perfPhysicsTicks;
    private long _perfLastFrameTick;
    private int _perfLastDirtyRebakes;
    private readonly List<double> _perfFrameMs = new();
    private readonly List<double> _perfPhysicsStepMs = new();
    private readonly List<double> _perfTerrainSyncMs = new();
    private readonly List<double> _perfArenaSyncMs = new();
    private readonly List<double> _perfHudMs = new();
    private readonly List<int> _perfDirtyRebakeDelta = new();
    private readonly List<double> _perfDrawCalls = new();
    private readonly List<double> _perfPrimitives = new();
    private readonly List<double> _perfObjects = new();
    private readonly List<double> _perfNodeCount = new();
    private readonly List<double> _perfTimeProcess = new();
    private readonly List<double> _perfTimePhysicsProcess = new();
    private double _perfPendingStepMs;
    private double _perfPendingTerrainMs;
    private double _perfPendingArenaMs;
    private double _perfCamMsSum;

    public ArenaSession Session => _session ?? throw new InvalidOperationException($"No active ArenaSession ({Failure ?? "uninitialized"})");
    public TerrainRenderer Terrain => _terrain;
    public SionMapRenderer SionMap => _sionMap;
    public ArenaRenderer Arena => _arena;
    public Hud Hud => _hud;
    public ArenaMapKind MapKind => _mapKind;
    public ArenaMapKind? InitialMapKindOverride { get; set; }
    public string? Failure { get; private set; }
    public int Seed => _seed;
    public float CameraYaw => _cameraYaw;

    public override void _Ready()
    {
        SetupLightingAndSky();

        _terrain = new TerrainRenderer { Name = "Terrain" };
        AddChild(_terrain);

        _sionMap = new SionMapRenderer { Name = "SionMap" };
        AddChild(_sionMap);

        _arena = new ArenaRenderer { Name = "Arena" };
        AddChild(_arena);

        _camera = new Camera3D
        {
            Name = "ShoulderCamera",
            Current = true,
            Fov = 58f,
            Far = 4200f
        };
        AddChild(_camera);

        _hud = new Hud(() => _session, OnEquipCargo, () => _cameraYaw) { Name = "Hud" };
        AddChild(_hud);

        if (InitialMapKindOverride.HasValue)
        {
            _mapKind = InitialMapKindOverride.Value;
        }
        else
        {
            string? envMap = System.Environment.GetEnvironmentVariable("RTD_MAP");
            _mapKind = string.Equals(envMap, "desert", StringComparison.OrdinalIgnoreCase)
                ? ArenaMapKind.Desert
                : ArenaMapKind.Sion;
        }

        if (int.TryParse(System.Environment.GetEnvironmentVariable("RTD_PERF_FRAMES"), out int perfFrames) && perfFrames > 0)
        {
            _perfTargetFrames = perfFrames;
            ArenaSession.PerfEnabled = true;
        }

        Reset(_seed, _mapKind);
        if (_perfTargetFrames > 0 && System.Environment.GetEnvironmentVariable("RTD_PERF_COMBAT") == "1" && _session is not null)
        {
            SetupPerfCombatScenario(_session);
        }
        _perfLastFrameTick = Stopwatch.GetTimestamp();
        _perfLastDirtyRebakes = _terrain.DirtyRebakes;
        TerrainRenderer.PerfBakeTileMs = 0;
        TerrainRenderer.PerfBakeTileCalls = 0;
        VehicleVisualInstance.PerfDamageHeatMs = 0;
        VehicleVisualInstance.PerfMaterialDupCount = 0;
    }

    private void SetupPerfCombatScenario(ArenaSession session)
    {
        var p = session.State.Contenders[0];
        float fwdX = MathF.Sin(p.Yaw);
        float fwdZ = MathF.Cos(p.Yaw);
        float rightX = -fwdZ;
        float rightZ = fwdX;

        for (int i = 1; i <= 8 && i < session.State.Contenders.Count; i++)
        {
            float dist = 65f + (i % 4) * 11f;
            float lat = (i - 4.5f) * 11f;
            float tx = p.X + fwdX * dist + rightX * lat;
            float tz = p.Z + fwdZ * dist + rightZ * lat;
            session.SetContenderPose(session.State.Contenders[i].Id, tx, tz, p.Yaw + MathF.PI);
        }

        for (int i = 0; i < 6 && i < session.State.Spectators.Spectators.Count; i++)
        {
            var s = session.State.Spectators.Spectators[i];
            float dist = 78f + (i % 3) * 12f;
            float lat = (i - 2.5f) * 16f;
            float sx = p.X + fwdX * dist + rightX * lat;
            float sz = p.Z + fwdZ * dist + rightZ * lat;
            session.SetSpectatorPose(s.Id, sx, sz, p.Yaw + MathF.PI);
            session.State.Spectators.OnSpectatorDamaged(s, p.Id);
        }

        var aimTarget = session.State.Contenders[1];
        _scriptedInput = new PlayerInput(
            Throttle: 0.4f,
            Steer: 0f,
            AimWorldX: aimTarget.X,
            AimWorldZ: aimTarget.Z,
            Fire: true,
            InteractPickup: false,
            Brake: false);

        _arena.Sync(session, _elapsedSeconds, 0f, 1f);
        UpdateCamera(1f, 1f);
        _hud.Sync(session);
    }

    public override void _ExitTree()
    {
        _session?.Dispose();
        _session = null;
    }

    public void Reset(int seed, ArenaMapKind? mapKind = null)
    {
        _seed = seed;
        if (mapKind.HasValue)
        {
            _mapKind = mapKind.Value;
        }

        _session?.Dispose();
        _session = null;
        Failure = null;

        try
        {
            _session = new ArenaSession(seed, _mapKind, slot0Human: true);
            var p = _session.State.Contenders[0];
            _cameraYaw = p.Yaw;
            _cameraPitch = _mapKind == ArenaMapKind.Sion ? Mathf.DegToRad(5f) : Mathf.DegToRad(12f);
            _cameraZoom = 1.0f;
            _lastCamChassisId = null;
            _camera.Far = _mapKind == ArenaMapKind.Sion ? 4200f : 1800f;
            ApplyEnvironmentForMap(_mapKind);

            if (_mapKind == ArenaMapKind.Sion)
            {
                _terrain.Visible = false;
                _sionMap.Visible = true;
                _sionMap.EnsureBuilt(_session.State.SionMap!, _session.State.Terrain);
                _arena.Sync(_session, _elapsedSeconds, 0f, 1f);
                UpdateCamera(1f, 1f);
                _sionMap.UpdateLod(_camera.GlobalPosition);
            }
            else
            {
                _sionMap.Visible = false;
                _terrain.Visible = true;
                _terrain.InvalidateAll();
                _terrain.Sync(_session.State.Terrain);
                _arena.Sync(_session, _elapsedSeconds, 0f, 1f);
                UpdateCamera(1f, 1f);
                _terrain.UpdateTileLod(_camera.GlobalPosition);
            }

            _hud.Sync(_session);

            if (DisplayServer.GetName() != "headless" && !_hud.GarageExpanded && _perfTargetFrames == 0)
            {
                Input.MouseMode = Input.MouseModeEnum.Captured;
            }
        }
        catch (Exception ex)
        {
            Failure = ex.Message;
            GD.PushError("ArenaSession startup failed: " + ex);
        }
    }

    public void SetScriptedInput(PlayerInput? input) => _scriptedInput = input;

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event is InputEventMouseMotion mm && Input.MouseMode == Input.MouseModeEnum.Captured)
        {
            _cameraYaw -= mm.Relative.X * 0.0028f;
            _cameraPitch = Math.Clamp(
                _cameraPitch + mm.Relative.Y * 0.0024f,
                Mathf.DegToRad(-78f),
                Mathf.DegToRad(62f));
            return;
        }

        if (@event is InputEventKey key && key.Pressed && !key.Echo)
        {
            switch (key.Keycode)
            {
                case Key.E:
                    _interactQueued = true;
                    break;
                case Key.Tab:
                    _hud.ToggleGarage();
                    if (DisplayServer.GetName() != "headless")
                    {
                        Input.MouseMode = _hud.GarageExpanded
                            ? Input.MouseModeEnum.Visible
                            : Input.MouseModeEnum.Captured;
                    }
                    break;
                case Key.R:
                    Reset(_seed + 1, _mapKind);
                    break;
                case Key.M:
                    Reset(_seed, _mapKind == ArenaMapKind.Sion ? ArenaMapKind.Desert : ArenaMapKind.Sion);
                    break;
                case Key.Escape:
                    if (_hud.GarageExpanded)
                    {
                        _hud.ToggleGarage();
                        if (DisplayServer.GetName() != "headless")
                        {
                            Input.MouseMode = Input.MouseModeEnum.Visible;
                        }
                    }
                    else if (DisplayServer.GetName() != "headless")
                    {
                        Input.MouseMode = Input.MouseMode == Input.MouseModeEnum.Captured
                            ? Input.MouseModeEnum.Visible
                            : Input.MouseModeEnum.Captured;
                    }
                    break;
            }
        }
        else if (@event is InputEventMouseButton mb && mb.Pressed)
        {
            if (mb.ButtonIndex == MouseButton.WheelUp)
            {
                _cameraZoom = Math.Clamp(_cameraZoom - 0.08f, 0.75f, 1.6f);
            }
            else if (mb.ButtonIndex == MouseButton.WheelDown)
            {
                _cameraZoom = Math.Clamp(_cameraZoom + 0.08f, 0.75f, 1.6f);
            }
            else if (mb.ButtonIndex == MouseButton.Left &&
                     Input.MouseMode == Input.MouseModeEnum.Visible &&
                     !_hud.GarageExpanded &&
                     !_hud.IsPointerOverInteractiveHud(mb.Position) &&
                     DisplayServer.GetName() != "headless")
            {
                Input.MouseMode = Input.MouseModeEnum.Captured;
            }
        }
    }

    public override void _PhysicsProcess(double delta)
    {
        if (_session is null)
        {
            return;
        }

        _elapsedSeconds += (float)delta;
        var input = _scriptedInput ?? GatherPlayerInput();
        _interactQueued = false;

        if (_perfTargetFrames > 0)
        {
            long t0 = Stopwatch.GetTimestamp();
            _session.SetHumanInput(0, input);
            _session.Step();
            long t1 = Stopwatch.GetTimestamp();
            double toMs = 1000.0 / Stopwatch.Frequency;
            _perfPendingStepMs += (t1 - t0) * toMs;
            _perfPhysicsTicks++;
        }
        else
        {
            _session.SetHumanInput(0, input);
            _session.Step();
        }
    }

    public override void _Process(double delta)
    {
        if (_session is null)
        {
            return;
        }

        float alpha = Math.Clamp((float)Engine.GetPhysicsInterpolationFraction(), 0f, 1f);

        if (_perfTargetFrames > 0)
        {
            double toMs = 1000.0 / Stopwatch.Frequency;
            long tt0 = Stopwatch.GetTimestamp();
            if (_mapKind == ArenaMapKind.Desert)
            {
                _terrain.Sync(_session.State.Terrain);
            }
            long tt1 = Stopwatch.GetTimestamp();
            _arena.Sync(_session, _elapsedSeconds, (float)delta, alpha);
            long ta1 = Stopwatch.GetTimestamp();
            _perfPendingTerrainMs = (tt1 - tt0) * toMs;
            _perfPendingArenaMs = (ta1 - tt1) * toMs;

            long tc0 = Stopwatch.GetTimestamp();
            UpdateCamera((float)delta, alpha);
            if (_mapKind == ArenaMapKind.Sion)
            {
                _sionMap.UpdateLod(_camera.GlobalPosition);
            }
            else
            {
                _terrain.UpdateTileLod(_camera.GlobalPosition);
            }
            long th0 = Stopwatch.GetTimestamp();
            _hud.Sync(_session);
            long th1 = Stopwatch.GetTimestamp();
            _perfCamMsSum += (th0 - tc0) * toMs;
            double hudMs = (th1 - th0) * toMs;

            long now = Stopwatch.GetTimestamp();
            double frameMs = (now - _perfLastFrameTick) * 1000.0 / Stopwatch.Frequency;
            _perfLastFrameTick = now;

            _perfFrameMs.Add(frameMs);
            _perfPhysicsStepMs.Add(_perfPendingStepMs);
            _perfTerrainSyncMs.Add(_perfPendingTerrainMs);
            _perfArenaSyncMs.Add(_perfPendingArenaMs);
            _perfHudMs.Add(hudMs);
            _perfPendingStepMs = 0;
            _perfPendingTerrainMs = 0;
            _perfPendingArenaMs = 0;

            int rebakesNow = _terrain.DirtyRebakes;
            _perfDirtyRebakeDelta.Add(rebakesNow - _perfLastDirtyRebakes);
            _perfLastDirtyRebakes = rebakesNow;

            _perfDrawCalls.Add(Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame));
            _perfPrimitives.Add(Performance.GetMonitor(Performance.Monitor.RenderTotalPrimitivesInFrame));
            _perfObjects.Add(Performance.GetMonitor(Performance.Monitor.RenderTotalObjectsInFrame));
            _perfNodeCount.Add(Performance.GetMonitor(Performance.Monitor.ObjectNodeCount));
            _perfTimeProcess.Add(Performance.GetMonitor(Performance.Monitor.TimeProcess) * 1000.0);
            _perfTimePhysicsProcess.Add(Performance.GetMonitor(Performance.Monitor.TimePhysicsProcess) * 1000.0);

            _perfFrameCount++;
            if (_perfFrameCount >= _perfTargetFrames)
            {
                PrintPerfSummaryAndQuit();
            }
        }
        else
        {
            if (_mapKind == ArenaMapKind.Desert)
            {
                _terrain.Sync(_session.State.Terrain);
            }
            _arena.Sync(_session, _elapsedSeconds, (float)delta, alpha);
            UpdateCamera((float)delta, alpha);
            if (_mapKind == ArenaMapKind.Sion)
            {
                _sionMap.UpdateLod(_camera.GlobalPosition);
            }
            else
            {
                _terrain.UpdateTileLod(_camera.GlobalPosition);
            }
            _hud.Sync(_session);
        }
    }

    private void PrintPerfSummaryAndQuit()
    {
        static double Avg(List<double> v)
        {
            if (v.Count == 0) return 0;
            double s = 0;
            foreach (double x in v) s += x;
            return s / v.Count;
        }
        static double P95(List<double> v)
        {
            if (v.Count == 0) return 0;
            var sorted = new List<double>(v);
            sorted.Sort();
            int idx = Math.Clamp((int)Math.Ceiling(sorted.Count * 0.95) - 1, 0, sorted.Count - 1);
            return sorted[idx];
        }
        double totalMs = 0;
        foreach (double x in _perfFrameMs) totalMs += x;
        double fps = totalMs > 0 ? (_perfFrameMs.Count * 1000.0 / totalMs) : 0;
        double rebakeAvg = 0;
        int rebakeTotal = 0;
        foreach (int r in _perfDirtyRebakeDelta) rebakeTotal += r;
        rebakeAvg = _perfDirtyRebakeDelta.Count > 0 ? (double)rebakeTotal / _perfDirtyRebakeDelta.Count : 0;

        double steadyMs = 0;
        int steadyCount = Math.Max(0, _perfFrameMs.Count - 10);
        for (int i = 10; i < _perfFrameMs.Count; i++) steadyMs += _perfFrameMs[i];
        double steadyAvgMs = steadyCount > 0 ? steadyMs / steadyCount : 0;
        double steadyFps = steadyAvgMs > 0 ? 1000.0 / steadyAvgMs : 0;

        GD.Print("=== PERF BENCHMARK SUMMARY ===");
        GD.Print($"Frames={_perfFrameMs.Count} PhysicsTicks={_perfPhysicsTicks} AvgFPS={fps:F2} SteadyFPS(10..59)={steadyFps:F2} EngineFPS={Engine.GetFramesPerSecond():F1}");
        GD.Print($"frameMs: avg={Avg(_perfFrameMs):F2} steadyAvg={steadyAvgMs:F2} p95={P95(_perfFrameMs):F2}");
        GD.Print($"physicsStepMs/frame: avg={Avg(_perfPhysicsStepMs):F2} p95={P95(_perfPhysicsStepMs):F2}");
        GD.Print($"terrainSyncMs/frame: avg={Avg(_perfTerrainSyncMs):F2} p95={P95(_perfTerrainSyncMs):F2} dirtyRebakesTotal={rebakeTotal} dirtyRebakesAvg={rebakeAvg:F2}");
        GD.Print($"arenaSyncMs/frame: avg={Avg(_perfArenaSyncMs):F2} p95={P95(_perfArenaSyncMs):F2}");
        GD.Print($"hudMs/frame: avg={Avg(_perfHudMs):F2} p95={P95(_perfHudMs):F2}");
        GD.Print($"RenderTotalDrawCallsInFrame: avg={Avg(_perfDrawCalls):F0} max={P95(_perfDrawCalls):F0}");
        GD.Print($"RenderTotalPrimitivesInFrame: avg={Avg(_perfPrimitives):F0}");
        GD.Print($"RenderTotalObjectsInFrame: avg={Avg(_perfObjects):F0}");
        GD.Print($"ObjectNodeCount: avg={Avg(_perfNodeCount):F0}");
        GD.Print($"TimeProcessMs: avg={Avg(_perfTimeProcess):F2}");
        GD.Print($"TimePhysicsProcessMs: avg={Avg(_perfTimePhysicsProcess):F2}");
        GD.Print($"UpdateCameraMs/frame: avg={_perfCamMsSum / _perfFrameMs.Count:F2}");
        GD.Print($"StepBreakdownMs/tick: ring={ArenaSession.PerfRingMs / _perfPhysicsTicks:F2} ai={ArenaSession.PerfAiMs / _perfPhysicsTicks:F2} drive={ArenaSession.PerfDriveMs / _perfPhysicsTicks:F2} world={ArenaSession.PerfWorldMs / _perfPhysicsTicks:F2} sync={ArenaSession.PerfBodySyncMs / _perfPhysicsTicks:F2} detect={ArenaSession.PerfDetectMs / _perfPhysicsTicks:F2} weapons={ArenaSession.PerfWeaponsMs / _perfPhysicsTicks:F2}");
        GD.Print($"CombatProbes: syncDamageHeatMsTotal={VehicleVisualInstance.PerfDamageHeatMs:F2} matDups={VehicleVisualInstance.PerfMaterialDupCount} bakeTileMsTotal={TerrainRenderer.PerfBakeTileMs:F2} bakeTileCalls={TerrainRenderer.PerfBakeTileCalls} debrisActive={_arena.Debris.ActiveCount} tracers={_session?.State.Tracers.Count ?? 0}");
        if (_mapKind == ArenaMapKind.Sion)
        {
            GD.Print($"SionMap: chunks={_sionMap.TerrainChunkCount} tiles={_sionMap.BuildingTileCount} lod1={_sionMap.ActiveLod1TileCount} lod2={_sionMap.ActiveLod2TileCount} culled={_sionMap.CulledTileCount}");
        }
        foreach (var kv in _arena.AssetCache.Vehicles)
        {
            int tris = 0;
            var bm = kv.Value.BakedStaticMesh;
            for (int s = 0; s < bm.GetSurfaceCount(); s++)
            {
                var arr = bm.SurfaceGetArrays(s);
                if (arr.Count > (int)Mesh.ArrayType.Index && arr[(int)Mesh.ArrayType.Index].VariantType == Variant.Type.PackedInt32Array)
                    tris += arr[(int)Mesh.ArrayType.Index].AsInt32Array().Length / 3;
            }
            int farTris = 0;
            var fm = kv.Value.BakedLodFarMesh;
            for (int s = 0; s < fm.GetSurfaceCount(); s++)
            {
                var arr = fm.SurfaceGetArrays(s);
                if (arr.Count > (int)Mesh.ArrayType.Index && arr[(int)Mesh.ArrayType.Index].VariantType == Variant.Type.PackedInt32Array)
                    farTris += arr[(int)Mesh.ArrayType.Index].AsInt32Array().Length / 3;
            }
            int nodes = CountSubtreeNodes(kv.Value.SceneTemplate);
            GD.Print($"  Vehicle '{kv.Key}': nodes={nodes} bakedTris={tris} farTris={farTris} surfs={bm.GetSurfaceCount()} farSurfs={fm.GetSurfaceCount()} detachChunks={kv.Value.DetachableParts.Count}");
        }
        if (_arena.AssetCache.Vehicles.TryGetValue("paladin", out var palTpl))
        {
            var names = new List<string>();
            CollectNodeNames(palTpl.SceneTemplate, names, 40);
            GD.Print($"  Paladin sample nodes: {string.Join(", ", names)}");
        }
        GD.Print("=== END PERF BENCHMARK ===");
        string? previewOut = System.Environment.GetEnvironmentVariable("RTD_CAPTURE_PREVIEW");
        if (!string.IsNullOrWhiteSpace(previewOut) && DisplayServer.GetName() != "headless")
        {
            var img = GetViewport().GetTexture()?.GetImage();
            if (img is not null)
            {
                var err = img.SavePng(previewOut);
                GD.Print($"PERF PREVIEW SAVED: {previewOut} ({img.GetWidth()}x{img.GetHeight()}, err={err})");
            }
        }
        GetTree().Quit(0);
    }

    private static void CollectNodeNames(Node cur, List<string> outNames, int limit)
    {
        if (outNames.Count >= limit) return;
        outNames.Add($"{cur.Name}({cur.GetType().Name})");
        for (int i = 0; i < cur.GetChildCount(); i++) CollectNodeNames(cur.GetChild(i), outNames, limit);
    }

    private static int CountSubtreeNodes(Node cur)
    {
        int n = 1;
        for (int i = 0; i < cur.GetChildCount(); i++) n += CountSubtreeNodes(cur.GetChild(i));
        return n;
    }

    private PlayerInput GatherPlayerInput()
    {
        float throttle = 0f;
        if (Input.IsKeyPressed(Key.W) || Input.IsKeyPressed(Key.Up)) throttle += 1f;
        if (Input.IsKeyPressed(Key.S) || Input.IsKeyPressed(Key.Down)) throttle -= 1f;

        float steer = 0f;
        if (Input.IsKeyPressed(Key.D) || Input.IsKeyPressed(Key.Right)) steer += 1f;
        if (Input.IsKeyPressed(Key.A) || Input.IsKeyPressed(Key.Left)) steer -= 1f;

        bool isVtol = Session.State.Contenders[0].Grid.Spec.IsVtol;
        float verticalThrottle = 0f;
        if (Input.IsKeyPressed(Key.Space)) verticalThrottle += 1f;
        if (Input.IsKeyPressed(Key.C) || Input.IsKeyPressed(Key.Ctrl)) verticalThrottle -= 1f;

        bool brake = isVtol ? Input.IsKeyPressed(Key.Shift) : Input.IsKeyPressed(Key.Space);
        bool pointerOnHud = Input.MouseMode != Input.MouseModeEnum.Captured &&
                            _hud.IsPointerOverInteractiveHud(GetViewport().GetMousePosition());
        bool fire = !pointerOnHud && Input.IsMouseButtonPressed(MouseButton.Left);

        var (aimX, aimY, aimZ) = ComputeCenterScreenAim();
        return new PlayerInput(
            Throttle: throttle,
            Steer: steer,
            AimWorldX: aimX,
            AimWorldZ: aimZ,
            Fire: fire,
            InteractPickup: _interactQueued,
            Brake: brake,
            AimWorldY: aimY,
            VerticalThrottle: verticalThrottle);
    }

    private (float AimX, float AimY, float AimZ) ComputeCenterScreenAim()
    {
        var player = Session.State.Contenders[0];
        var spec = player.Grid.Spec;
        Vector2 screenSize = GetViewport().GetVisibleRect().Size;
        if (screenSize.X < 2f || screenSize.Y < 2f)
        {
            return (
                player.X + MathF.Sin(_cameraYaw) * 40f,
                player.Y,
                player.Z + MathF.Cos(_cameraYaw) * 40f);
        }

        Vector2 center = screenSize * 0.5f;
        Vector3 rayOrigin = _camera.ProjectRayOrigin(center);
        Vector3 rayDir = _camera.ProjectRayNormal(center);

        const float maxAimDist = 450f;
        ulong playerStableId = ArenaSession.ContenderStableIdBase + (ulong)player.Id;
        Vector3 playerCenter = new Vector3(player.X, player.Y, player.Z);
        float camToCenterProj = (playerCenter - rayOrigin).Dot(rayDir);
        float minForwardDot = -MathF.Max(spec.HalfWidth, spec.HalfLength) * 0.35f;

        bool IsValidForwardHit(Vector3 pt, float distFromCam) =>
            (pt - playerCenter).Dot(rayDir) >= minForwardDot &&
            distFromCam >= camToCenterProj - 0.5f;

        Vector3 castOrigin = rayOrigin;
        float remainingDist = maxAimDist;
        float boxDist = maxAimDist;
        Vector3 boxHitPt = Vector3.Zero;
        bool hasBoxHit = false;

        // Cast against Ymir world, skipping the player's own chassis and any surface behind the vehicle's forward plane.
        for (int attempt = 0; attempt < 4 && remainingDist > 1f; attempt++)
        {
            var hit = Session.World.CastRayClosest(
                (castOrigin.X, castOrigin.Y, castOrigin.Z),
                (rayDir.X * remainingDist, rayDir.Y * remainingDist, rayDir.Z * remainingDist));
            if (!hit.Hit)
            {
                break;
            }

            var pt = new Vector3(hit.Point.X, hit.Point.Y, hit.Point.Z);
            float distFromCam = rayOrigin.DistanceTo(pt);
            if (hit.StableId == playerStableId || !IsValidForwardHit(pt, distFromCam))
            {
                float skip = distFromCam + 0.4f;
                castOrigin = rayOrigin + rayDir * skip;
                remainingDist = MathF.Max(1f, maxAimDist - skip);
                continue;
            }

            boxHitPt = pt;
            boxDist = distFromCam;
            hasBoxHit = true;
            break;
        }

        float terrainStartDist = 0f;
        bool hasTerrainHit = false;
        float tx = 0f, ty = 0f, tz = 0f, terrainDist = maxAimDist;
        for (int attempt = 0; attempt < 2 && terrainStartDist < boxDist; attempt++)
        {
            Vector3 tOrigin = rayOrigin + rayDir * terrainStartDist;
            float tMaxDist = boxDist - terrainStartDist;
            if (!Session.State.Terrain.Raycast(
                    tOrigin.X, tOrigin.Y, tOrigin.Z,
                    rayDir.X, rayDir.Y, rayDir.Z,
                    maxDistance: tMaxDist,
                    out float hx, out float hy, out float hz, out float localDist))
            {
                break;
            }

            float totalDist = terrainStartDist + localDist;
            var hitPt = new Vector3(hx, hy, hz);
            if (!IsValidForwardHit(hitPt, totalDist))
            {
                terrainStartDist = MathF.Max(totalDist + 0.5f, camToCenterProj - 0.4f);
                continue;
            }

            tx = hx;
            ty = hy;
            tz = hz;
            terrainDist = totalDist;
            hasTerrainHit = true;
            break;
        }

        if (hasTerrainHit && terrainDist <= boxDist)
        {
            return (tx, ty, tz);
        }

        if (hasBoxHit)
        {
            return (boxHitPt.X, boxHitPt.Y, boxHitPt.Z);
        }

        Vector3 farPt = rayOrigin + rayDir * 320f;
        return (farPt.X, farPt.Y, farPt.Z);
    }

    private void UpdateCamera(float dt, float alpha)
    {
        var p = Session.State.Contenders[0];
        var spec = p.Grid.Spec;
        var (posInterp, _, _) = Session.GetInterpolatedContenderPose(p.Id, alpha);

        float rightOffset = MathF.Max(1.6f, spec.HalfWidth * 1.15f + 0.8f);
        float heightOffset = spec.HalfHeight * 1.45f + 1.4f;
        float boundingR = MathF.Max(spec.HalfWidth, MathF.Max(spec.HalfHeight * 0.72f, spec.HalfLength * 0.90f));
        float backDist = Math.Clamp(boundingR * 2.15f + 4.2f, 7.2f, 19.5f) * _cameraZoom;
        float targetShoulderY = (posInterp.Y - spec.HalfHeight) + heightOffset;

        if (_lastCamChassisId != spec.Id || dt >= 1f)
        {
            _smoothedShoulderY = targetShoulderY;
            _lastCamChassisId = spec.Id;
        }
        else
        {
            float yBlend = 1f - MathF.Exp(-dt * 24f);
            _smoothedShoulderY = Mathf.Lerp(_smoothedShoulderY, targetShoulderY, yBlend);
        }

        var pivot = new Vector3(posInterp.X, _smoothedShoulderY, posInterp.Z);
        var camRight = new Vector3(-MathF.Cos(_cameraYaw), 0f, MathF.Sin(_cameraYaw));
        var camFwdHoriz = new Vector3(MathF.Sin(_cameraYaw), 0f, MathF.Cos(_cameraYaw));
        var lookDir = (camFwdHoriz * MathF.Cos(_cameraPitch) - Vector3.Up * MathF.Sin(_cameraPitch)).Normalized();

        // Segment 1: sweep terrain + static Box3D (StableId < ContenderStableIdBase) from pivot along camRight * rightOffset
        float effectiveRight = rightOffset;
        if (CastStaticCameraRay(pivot, camRight, rightOffset, out float rightHitDist))
        {
            effectiveRight = MathF.Min(effectiveRight, MathF.Max(0f, MathF.Min(rightHitDist - 0.35f, rightHitDist * 0.85f)));
        }
        Vector3 shoulderPos = pivot + camRight * effectiveRight;

        // Segment 2: sweep terrain + static Box3D from shoulderPos along -lookDir * backDist
        float effectiveBack = backDist;
        if (CastStaticCameraRay(shoulderPos, -lookDir, backDist, out float backHitDist))
        {
            effectiveBack = MathF.Min(effectiveBack, SafeCameraPullbackDist(backHitDist));
        }

        Vector3 camPos = shoulderPos - lookDir * effectiveBack;

        float minTerrainY = Session.State.Terrain.SampleHeight(camPos.X, camPos.Z) + 1.2f;
        if (camPos.Y < minTerrainY)
        {
            camPos.Y = minTerrainY;
        }

        // Segment 3: verify direct pivot -> camPos LOS against static terrain/buildings so stepped wings cannot occlude player
        Vector3 pivotToCam = camPos - pivot;
        float pivotToCamDist = pivotToCam.Length();
        if (pivotToCamDist > 0.05f)
        {
            Vector3 pivotToCamDir = pivotToCam / pivotToCamDist;
            if (CastStaticCameraRay(pivot, pivotToCamDir, pivotToCamDist, out float wingHitDist))
            {
                camPos = pivot + pivotToCamDir * SafeCameraPullbackDist(wingHitDist);
            }
        }

        _camera.GlobalPosition = camPos;
        _camera.LookAt(camPos + lookDir * 60f, Vector3.Up);
    }

    private static float SafeCameraPullbackDist(float rawDist) =>
        MathF.Max(0.0f, rawDist - MathF.Min(0.35f, MathF.Max(0.08f, rawDist * 0.25f)));

    private bool CastStaticCameraRay(Vector3 origin, Vector3 dir, float maxDist, out float hitDist)
    {
        hitDist = maxDist;
        if (maxDist <= 0.01f)
        {
            return false;
        }

        bool hasHit = false;
        if (Session.State.Terrain.Raycast(
                origin.X, origin.Y, origin.Z,
                dir.X, dir.Y, dir.Z,
                maxDist,
                out _, out _, out _, out float terrainDist))
        {
            hitDist = MathF.Min(hitDist, terrainDist);
            hasHit = true;
        }

        Vector3 castOrigin = origin;
        float skipped = 0f;
        float remaining = hitDist;
        for (int attempt = 0; attempt < 16 && remaining > 0.05f; attempt++)
        {
            var hit = Session.World.CastRayClosest(
                (castOrigin.X, castOrigin.Y, castOrigin.Z),
                (dir.X * remaining, dir.Y * remaining, dir.Z * remaining));
            if (!hit.Hit)
            {
                break;
            }

            var pt = new Vector3(hit.Point.X, hit.Point.Y, hit.Point.Z);
            float distFromOrigin = origin.DistanceTo(pt);
            if (hit.StableId < ArenaSession.ContenderStableIdBase)
            {
                if (distFromOrigin < hitDist)
                {
                    hitDist = distFromOrigin;
                    hasHit = true;
                }
                break;
            }

            float nextSkip = MathF.Max(distFromOrigin + 0.15f, skipped + 0.5f);
            if (nextSkip >= hitDist)
            {
                break;
            }
            skipped = nextSkip;
            castOrigin = origin + dir * skipped;
            remaining = hitDist - skipped;
        }

        return hasHit;
    }

    private void OnEquipCargo(int cargoIndex, string hardpointId)
    {
        _session?.TryEquipCargo(0, cargoIndex, hardpointId);
    }

    private void SetupLightingAndSky()
    {
        _sun = new DirectionalLight3D
        {
            Name = "DesertSun",
            LightColor = new Color(1.0f, 0.92f, 0.78f),
            LightEnergy = 1.45f,
            ShadowEnabled = true,
            DirectionalShadowMode = DirectionalLight3D.ShadowMode.Parallel2Splits,
            DirectionalShadowMaxDistance = 88f,
            RotationDegrees = new Vector3(-48f, 32f, 0f)
        };
        AddChild(_sun);

        _skyMat = new ProceduralSkyMaterial
        {
            SkyTopColor = new Color(0.24f, 0.34f, 0.44f),
            SkyHorizonColor = new Color(0.76f, 0.56f, 0.37f),
            GroundBottomColor = new Color(0.32f, 0.22f, 0.14f),
            GroundHorizonColor = new Color(0.70f, 0.50f, 0.33f)
        };
        _env = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            Sky = new Sky { SkyMaterial = _skyMat },
            AmbientLightSource = Godot.Environment.AmbientSource.Sky,
            AmbientLightEnergy = 0.55f,
            FogEnabled = true,
            FogMode = Godot.Environment.FogModeEnum.Depth,
            FogLightColor = new Color(0.76f, 0.57f, 0.39f),
            FogDensity = 0.72f,
            FogDepthBegin = 380f,
            FogDepthEnd = 1100f
        };
        AddChild(new WorldEnvironment { Name = "WorldEnv", Environment = _env });
    }

    private void ApplyEnvironmentForMap(ArenaMapKind mapKind)
    {
        if (mapKind == ArenaMapKind.Sion)
        {
            _sun.LightColor = new Color(1.0f, 0.95f, 0.87f);
            _sun.LightEnergy = 1.25f;
            _sun.DirectionalShadowMaxDistance = 160f;
            _sun.RotationDegrees = new Vector3(-42f, 28f, 0f);

            _skyMat.SkyTopColor = new Color(0.18f, 0.36f, 0.62f);
            _skyMat.SkyHorizonColor = new Color(0.68f, 0.79f, 0.89f);
            _skyMat.GroundBottomColor = new Color(0.24f, 0.26f, 0.22f);
            _skyMat.GroundHorizonColor = new Color(0.58f, 0.67f, 0.74f);

            _env.AmbientLightEnergy = 0.42f;
            _env.FogLightColor = new Color(0.70f, 0.79f, 0.88f);
            _env.FogDensity = 0.42f;
            _env.FogDepthBegin = 850f;
            _env.FogDepthEnd = 3000f;
        }
        else
        {
            _sun.LightColor = new Color(1.0f, 0.92f, 0.78f);
            _sun.LightEnergy = 1.45f;
            _sun.DirectionalShadowMaxDistance = 88f;
            _sun.RotationDegrees = new Vector3(-48f, 32f, 0f);

            _skyMat.SkyTopColor = new Color(0.24f, 0.34f, 0.44f);
            _skyMat.SkyHorizonColor = new Color(0.76f, 0.56f, 0.37f);
            _skyMat.GroundBottomColor = new Color(0.32f, 0.22f, 0.14f);
            _skyMat.GroundHorizonColor = new Color(0.70f, 0.50f, 0.33f);

            _env.AmbientLightEnergy = 0.55f;
            _env.FogLightColor = new Color(0.76f, 0.57f, 0.39f);
            _env.FogDensity = 0.72f;
            _env.FogDepthBegin = 380f;
            _env.FogDepthEnd = 1100f;
        }
    }
}
