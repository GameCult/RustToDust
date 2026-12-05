using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Godot;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.Ymir;

namespace RustToDust.Client;

/// <summary>
/// Root Godot node for Rust to Dust.
/// Godot physics is Dummy; <see cref="IClientArenaSession"/> drives Solo (<see cref="LocalArenaSession"/>),
/// Listen-Host (<see cref="ListenHostArenaSession"/>), or Remote (<see cref="RemoteArenaSession"/>) play.
/// </summary>
public partial class Main : Node3D
{
    private const ulong ContenderStableIdBase = 1000UL;
    private const int DefaultNetPort = 3076;

    private TerrainRenderer _terrain = null!;
    private SionMapRenderer _sionMap = null!;
    private ArenaRenderer _arena = null!;
    private ArenaAudioSystem _audio = null!;
    private Camera3D _camera = null!;
    private Hud _hud = null!;
    private DirectionalLight3D _sun = null!;
    private ProceduralSkyMaterial _skyMat = null!;
    private Godot.Environment _env = null!;
    private IClientArenaSession? _session;
    private MatchState? _boundViewState;
    private bool _wasNetConnected;
    private readonly WalkerFootstepTracker _footsteps = new();
    private readonly CameraJuiceState _camJuice = new();
    private readonly List<ISimEvent> _frameEvents = new(128);
    private readonly List<FootstepPulse> _frameFootsteps = new(32);
    private ArenaMapKind _mapKind = ArenaMapKind.Sion;
    private string _callsign = "Pilot";
    private string _lastEndpoint = $"127.0.0.1:{DefaultNetPort}";

    private PlayerInput? _scriptedInput;
    private float _cameraYaw;
    private float _cameraPitch = Mathf.DegToRad(5f);
    private float _cameraZoom = 1.0f;
    private float _smoothedShoulderY;
    private string? _lastCamChassisId;
    private float _orbitalPodCamBlend;
    private ContenderLifecycle _prevLocalLifecycle = ContenderLifecycle.Active;
    private MeshInstance3D _dropReticleMesh = null!;
    private Vector3 _baseCamPos;
    private Vector3 _baseLookDir = Vector3.Forward;
    private bool _hasBaseCamPose;
    private float _elapsedSeconds;
    private bool _interactQueued;
    private int _seed = 42;

    // Temporary Step 1/Step 3 perf probe (enabled only when RTD_PERF_FRAMES is set)
    private int _perfTargetFrames;
    private int _perfFrameCount;
    private int _perfWaitConnectFrames;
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

    public IClientArenaSession Session => _session ?? throw new InvalidOperationException($"No active IClientArenaSession ({Failure ?? "uninitialized"})");
    public TerrainRenderer Terrain => _terrain;
    public SionMapRenderer SionMap => _sionMap;
    public ArenaRenderer Arena => _arena;
    public ArenaAudioSystem Audio => _audio;
    public WalkerFootstepTracker Footsteps => _footsteps;
    public CameraJuiceState CameraJuice => _camJuice;
    public Camera3D Camera => _camera;
    public Hud Hud => _hud;
    public ArenaMapKind MapKind => _mapKind;
    public ArenaMapKind? InitialMapKindOverride { get; set; }
    public bool InitialSkipDropOverride { get; set; }
    public string? Failure { get; private set; }
    public int Seed => _seed;
    public float CameraYaw => _cameraYaw;
    internal Vector3 BaseCameraPosition => _baseCamPos;
    internal Vector3 BaseCameraLookDir => _baseLookDir;
    internal (float AimX, float AimY, float AimZ) ProbeCenterScreenAim() => ComputeCenterScreenAim();

    public override void _Ready()
    {
        SetupLightingAndSky();

        _terrain = new TerrainRenderer { Name = "Terrain" };
        AddChild(_terrain);

        _sionMap = new SionMapRenderer { Name = "SionMap" };
        AddChild(_sionMap);

        _arena = new ArenaRenderer { Name = "Arena" };
        AddChild(_arena);
        _arena.AssetCache.PreloadAll();

        _audio = new ArenaAudioSystem { Name = "ArenaAudio" };
        AddChild(_audio);

        _camera = new Camera3D
        {
            Name = "ShoulderCamera",
            Current = true,
            Fov = 58f,
            Far = 4200f
        };
        AddChild(_camera);

        _hud = new Hud(() => _session, OnEquipCargo, () => _cameraYaw) { Name = "Hud" };
        _hud.JoinRequested += OnJoinRequested;
        _hud.HostRequested += OnHostRequested;
        _hud.SoloRequested += OnSoloRequested;
        _hud.NetworkPanelToggled += _ => SyncMouseMode();
        AddChild(_hud);

        var reticleMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            AlbedoColor = new Color(0.27f, 0.85f, 0.91f, 0.82f),
            NoDepthTest = false,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled
        };
        _dropReticleMesh = new MeshInstance3D
        {
            Name = "DropLandingReticle",
            Mesh = new TorusMesh { InnerRadius = 2.5f, OuterRadius = 3.05f, Rings = 28, RingSegments = 8 },
            MaterialOverride = reticleMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };
        AddChild(_dropReticleMesh);

        string? cliConnect = GetCliArg("--connect");
        string? cliHost = GetCliArg("--host", allowBareFlag: true);
        string? cliName = GetCliArg("--name");
        string? cliMap = GetCliArg("--map");
        string? cliSeed = GetCliArg("--seed");

        if (!string.IsNullOrWhiteSpace(cliName))
        {
            _callsign = cliName.Trim();
        }
        else if (System.Environment.GetEnvironmentVariable("RTD_NAME") is { Length: > 0 } envName)
        {
            _callsign = envName.Trim();
        }

        if (int.TryParse(cliSeed ?? System.Environment.GetEnvironmentVariable("RTD_SEED"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedSeed))
        {
            _seed = parsedSeed;
        }

        if (InitialMapKindOverride.HasValue)
        {
            _mapKind = InitialMapKindOverride.Value;
        }
        else
        {
            string? mapVal = cliMap ?? System.Environment.GetEnvironmentVariable("RTD_MAP");
            _mapKind = string.Equals(mapVal, "desert", StringComparison.OrdinalIgnoreCase)
                ? ArenaMapKind.Desert
                : ArenaMapKind.Sion;
        }

        string? connectTarget = !string.IsNullOrWhiteSpace(cliConnect)
            ? cliConnect
            : System.Environment.GetEnvironmentVariable("RTD_CONNECT");

        string? hostTarget = cliHost is not null
            ? cliHost
            : (System.Environment.GetEnvironmentVariable("RTD_HOST_PORT") ?? System.Environment.GetEnvironmentVariable("RTD_HOST"));

        if (!string.IsNullOrWhiteSpace(connectTarget))
        {
            _lastEndpoint = connectTarget.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(hostTarget))
        {
            _lastEndpoint = hostTarget.Contains(':', StringComparison.Ordinal)
                ? hostTarget.Trim()
                : $"127.0.0.1:{hostTarget.Trim()}";
        }
        _hud.SetNetworkDefaults(_lastEndpoint, _callsign);

        if (int.TryParse(System.Environment.GetEnvironmentVariable("RTD_PERF_FRAMES"), out int perfFrames) && perfFrames > 0)
        {
            _perfTargetFrames = perfFrames;
            ArenaSession.PerfEnabled = true;
        }
        else if (int.TryParse(System.Environment.GetEnvironmentVariable("RTD_AUTO_EXIT_FRAMES"), out int autoExitFrames) && autoExitFrames > 0)
        {
            _perfTargetFrames = autoExitFrames;
        }

        bool perfCombat = _perfTargetFrames > 0 && System.Environment.GetEnvironmentVariable("RTD_PERF_COMBAT") == "1";
        bool skipInitialDrop = InitialSkipDropOverride || perfCombat;

        if (!string.IsNullOrWhiteSpace(connectTarget))
        {
            StartRemoteSession(connectTarget, _callsign);
        }
        else if (hostTarget is not null)
        {
            StartListenHostSession(hostTarget, _callsign);
        }
        else
        {
            Reset(_seed, _mapKind, skipInitialDrop);
        }

        if (perfCombat && _session is not null)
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

    private void SetupPerfCombatScenario(IClientArenaSession session)
    {
        if (session is LocalArenaSession local)
        {
            var inner = local.Inner;
            var p = inner.State.Contenders[0];
            float fwdX = MathF.Sin(p.Yaw);
            float fwdZ = MathF.Cos(p.Yaw);
            float rightX = -fwdZ;
            float rightZ = fwdX;

            for (int i = 1; i <= 8 && i < inner.State.Contenders.Count; i++)
            {
                float dist = 65f + (i % 4) * 11f;
                float lat = (i - 4.5f) * 11f;
                float tx = p.X + fwdX * dist + rightX * lat;
                float tz = p.Z + fwdZ * dist + rightZ * lat;
                inner.SetContenderPose(inner.State.Contenders[i].Id, tx, tz, p.Yaw + MathF.PI);
            }

            for (int i = 0; i < 6 && i < inner.State.Spectators.Spectators.Count; i++)
            {
                var s = inner.State.Spectators.Spectators[i];
                float dist = 78f + (i % 3) * 12f;
                float lat = (i - 2.5f) * 16f;
                float sx = p.X + fwdX * dist + rightX * lat;
                float sz = p.Z + fwdZ * dist + rightZ * lat;
                inner.SetSpectatorPose(s.Id, sx, sz, p.Yaw + MathF.PI);
                inner.State.Spectators.OnSpectatorDamaged(s, p.Id);
            }

            var aimTarget = inner.State.Contenders[1];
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
            return;
        }

        var localC = session.LocalContender;
        _scriptedInput = new PlayerInput(
            Throttle: 0.4f,
            Steer: 0.12f,
            AimWorldX: localC.X + MathF.Sin(localC.Yaw) * 60f,
            AimWorldZ: localC.Z + MathF.Cos(localC.Yaw) * 60f,
            Fire: true,
            InteractPickup: false,
            Brake: false);
    }

    public override void _ExitTree()
    {
        _session?.Dispose();
        _session = null;
        _boundViewState = null;
    }

    public void Reset(int seed, ArenaMapKind? mapKind = null, bool skipInitialDrop = false)
    {
        _seed = seed;
        if (mapKind.HasValue)
        {
            _mapKind = mapKind.Value;
        }

        _session?.Dispose();
        _session = null;
        _boundViewState = null;
        _wasNetConnected = false;
        Failure = null;
        _hud.SetNetworkError(null);

        try
        {
            _session = new LocalArenaSession(seed, _mapKind, _callsign, skipInitialDrop);
            BindSessionPresentation(resetCamera: true);
        }
        catch (Exception ex)
        {
            Failure = ex.Message;
            GD.PushError("LocalArenaSession startup failed: " + ex);
        }
    }

    private void StartListenHostSession(string hostArg, string callsign)
    {
        string nextCallsign = string.IsNullOrWhiteSpace(callsign) ? "Host" : callsign.Trim();
        Failure = null;
        _hud.SetNetworkError(null);

        try
        {
            ParseBindAndPort(hostArg, IPAddress.Loopback, DefaultNetPort, out IPAddress bindIp, out int port);
            var hostSession = new ListenHostArenaSession(bindIp, port, _seed, _mapKind);
            hostSession.Host.Session.SetHumanSlot(0, true, nextCallsign);

            var oldSession = _session;
            _session = hostSession;
            _callsign = nextCallsign;
            _boundViewState = null;
            _wasNetConnected = false;
            _lastEndpoint = $"{bindIp}:{hostSession.Host.BoundPort}";
            _hud.SetNetworkDefaults(_lastEndpoint, _callsign);
            BindSessionPresentation(resetCamera: true);
            oldSession?.Dispose();
        }
        catch (Exception ex)
        {
            Failure = ex.Message;
            if (_session is null)
            {
                _session = new LocalArenaSession(_seed, _mapKind, _callsign);
                BindSessionPresentation(resetCamera: false);
            }
            _hud.SetNetworkError(ex.Message);
            GD.PushError("ListenHostArenaSession startup failed: " + ex);
        }
    }

    private void StartRemoteSession(string endpointText, string callsign)
    {
        string nextCallsign = string.IsNullOrWhiteSpace(callsign) ? "Pilot" : callsign.Trim();
        Failure = null;
        _hud.SetNetworkError(null);

        try
        {
            IPEndPoint ep = ResolveEndPoint(endpointText, DefaultNetPort);
            var remote = new RemoteArenaSession(ep, nextCallsign);
            remote.PumpNetwork();

            var oldSession = _session;
            _session = remote;
            _callsign = nextCallsign;
            _boundViewState = null;
            _wasNetConnected = false;
            _lastEndpoint = endpointText.Trim();
            _hud.SetNetworkDefaults(_lastEndpoint, _callsign);
            BindSessionPresentation(resetCamera: true);
            oldSession?.Dispose();
        }
        catch (Exception ex)
        {
            Failure = ex.Message;
            if (_session is null)
            {
                _session = new LocalArenaSession(_seed, _mapKind, _callsign);
                BindSessionPresentation(resetCamera: false);
            }
            _hud.SetNetworkError(ex.Message);
            GD.PushError("RemoteArenaSession startup failed: " + ex);
        }
    }

    private void OnSoloRequested()
    {
        Reset(_seed, _mapKind);
    }

    private void OnHostRequested(int port, string callsign)
    {
        string? envBind = System.Environment.GetEnvironmentVariable("RTD_BIND");
        string hostArg = !string.IsNullOrWhiteSpace(envBind) ? $"{envBind.Trim()}:{port}" : port.ToString(CultureInfo.InvariantCulture);
        StartListenHostSession(hostArg, callsign);
    }

    private void OnJoinRequested(string endpointText, string callsign)
    {
        StartRemoteSession(endpointText, callsign);
    }

    private void BindSessionPresentation(bool resetCamera)
    {
        if (_session is null) return;
        var state = _session.ViewState;
        _boundViewState = state;
        _mapKind = state.MapKind;
        _seed = state.Seed;
        _wasNetConnected = _session.ConnectionStatus.Connected;

        if (resetCamera)
        {
            var p = _session.LocalContender;
            _cameraYaw = p.Yaw;
            _prevLocalLifecycle = p.Lifecycle;
            if (p.IsInDropPod)
            {
                _cameraPitch = Mathf.DegToRad(36f);
                _orbitalPodCamBlend = 1.0f;
            }
            else
            {
                _cameraPitch = _mapKind == ArenaMapKind.Sion ? Mathf.DegToRad(5f) : Mathf.DegToRad(12f);
                _orbitalPodCamBlend = 0f;
            }
            _cameraZoom = 1.0f;
            _lastCamChassisId = null;
            _hasBaseCamPose = false;
            _camJuice.Reset();
            _footsteps.Clear();
            _frameEvents.Clear();
            _frameFootsteps.Clear();
            _audio.ResetForSession(_session);
            _hud.ResetFeedback();
        }
        else
        {
            _audio.ResetForSession(_session);
        }

        _camera.Far = _mapKind == ArenaMapKind.Sion ? 4200f : 1800f;
        ApplyEnvironmentForMap(_mapKind);

        if (_mapKind == ArenaMapKind.Sion && state.SionMap is not null)
        {
            _terrain.Visible = false;
            _sionMap.Visible = true;
            _sionMap.EnsureBuilt(state.SionMap, state.Terrain);
            _arena.Sync(_session, _elapsedSeconds, 0f, 1f);
            UpdateCamera(1f, 1f);
            _sionMap.UpdateLod(_camera.GlobalPosition);
        }
        else
        {
            _sionMap.Visible = false;
            _terrain.Visible = true;
            _terrain.InvalidateAll();
            _terrain.Sync(state.Terrain);
            _arena.Sync(_session, _elapsedSeconds, 0f, 1f);
            UpdateCamera(1f, 1f);
            _terrain.UpdateTileLod(_camera.GlobalPosition);
        }

        var localStart = _session.LocalContender;
        Vector3 startVec = new(localStart.X, localStart.Y, localStart.Z);
        Vector3 startFwd = new(MathF.Sin(localStart.Yaw), 0f, MathF.Cos(localStart.Yaw));
        _arena.Particles.PrewarmFlashLights(startVec, startFwd);
        _arena.PomDecals.PrewarmShader(startVec);

        _hud.Sync(_session);
        SyncMouseMode();
    }

    private void SyncMouseMode()
    {
        if (DisplayServer.GetName() == "headless" || _perfTargetFrames > 0)
        {
            return;
        }
        bool uiOpen = _hud.GarageExpanded || _hud.NetworkPanelOpen;
        Input.MouseMode = uiOpen ? Input.MouseModeEnum.Visible : Input.MouseModeEnum.Captured;
    }

    private static string? GetCliArg(string flag, bool allowBareFlag = false)
    {
        static string? SearchArgs(string[] args, string flagName, bool bare)
        {
            string prefix = flagName + "=";
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return a[prefix.Length..];
                }
                if (a.Equals(flagName, StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("-", StringComparison.Ordinal))
                    {
                        return args[i + 1];
                    }
                    if (bare)
                    {
                        return string.Empty;
                    }
                }
            }
            return null;
        }

        return SearchArgs(OS.GetCmdlineUserArgs(), flag, allowBareFlag)
            ?? SearchArgs(OS.GetCmdlineArgs(), flag, allowBareFlag);
    }

    private static void ParseBindAndPort(string? raw, IPAddress defaultIp, int defaultPort, out IPAddress bindIp, out int port)
    {
        bindIp = defaultIp;
        port = defaultPort;
        string trimmed = (raw ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return;
        }

        int colon = trimmed.LastIndexOf(':');
        if (colon >= 0)
        {
            string ipPart = trimmed[..colon].Trim();
            string portPart = trimmed[(colon + 1)..].Trim();
            if (!string.IsNullOrEmpty(ipPart) && IPAddress.TryParse(ipPart, out var parsedIp))
            {
                bindIp = parsedIp;
            }
            if (int.TryParse(portPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) && p is > 0 and <= 65535)
            {
                port = p;
            }
            return;
        }

        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int onlyPort) && onlyPort is > 0 and <= 65535)
        {
            port = onlyPort;
        }
        else if (IPAddress.TryParse(trimmed, out var onlyIp))
        {
            bindIp = onlyIp;
        }
    }

    private static IPEndPoint ResolveEndPoint(string endpointText, int defaultPort)
    {
        string trimmed = (endpointText ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            throw new ArgumentException("Server endpoint cannot be empty.");
        }

        string host = trimmed;
        int port = defaultPort;
        int colon = trimmed.LastIndexOf(':');
        if (colon > 0 && trimmed[..colon].IndexOf(':') < 0)
        {
            host = trimmed[..colon].Trim();
            string portStr = trimmed[(colon + 1)..].Trim();
            if (!int.TryParse(portStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) || port is <= 0 or > 65535)
            {
                throw new FormatException($"Invalid port in endpoint '{endpointText}'.");
            }
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            return new IPEndPoint(ip, port);
        }

        var addrs = Dns.GetHostAddresses(host);
        for (int i = 0; i < addrs.Length; i++)
        {
            if (addrs[i].AddressFamily == AddressFamily.InterNetwork)
            {
                return new IPEndPoint(addrs[i], port);
            }
        }
        if (addrs.Length > 0)
        {
            return new IPEndPoint(addrs[0], port);
        }
        throw new SocketException((int)SocketError.HostNotFound);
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
            if (key.Keycode == Key.F9)
            {
                _hud.ToggleNetworkPanel();
                SyncMouseMode();
                return;
            }

            if (key.Keycode == Key.Escape)
            {
                if (_hud.NetworkPanelOpen)
                {
                    _hud.SetNetworkPanelOpen(false);
                    SyncMouseMode();
                }
                else if (_hud.GarageExpanded)
                {
                    _hud.ToggleGarage();
                    SyncMouseMode();
                }
                else if (DisplayServer.GetName() != "headless")
                {
                    Input.MouseMode = Input.MouseMode == Input.MouseModeEnum.Captured
                        ? Input.MouseModeEnum.Visible
                        : Input.MouseModeEnum.Captured;
                }
                return;
            }

            if (_hud.IsUiTextInputFocused)
            {
                return;
            }

            switch (key.Keycode)
            {
                case Key.E:
                    _interactQueued = true;
                    break;
                case Key.Tab:
                    _hud.ToggleGarage();
                    SyncMouseMode();
                    break;
                case Key.R:
                    _session?.RequestNewMatch(_seed + 1, _mapKind);
                    break;
                case Key.M:
                    _session?.RequestNewMatch(_seed, _mapKind == ArenaMapKind.Sion ? ArenaMapKind.Desert : ArenaMapKind.Sion);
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
                     !_hud.NetworkPanelOpen &&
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
            _session.SubmitLocalInput(in input, isPhysicsTick: true);
            long t1 = Stopwatch.GetTimestamp();
            double toMs = 1000.0 / Stopwatch.Frequency;
            _perfPendingStepMs += (t1 - t0) * toMs;
            _perfPhysicsTicks++;
        }
        else
        {
            _session.SubmitLocalInput(in input, isPhysicsTick: true);
        }
    }

    public override void _Process(double delta)
    {
        if (_session is null)
        {
            return;
        }

        float alpha = Math.Clamp((float)Engine.GetPhysicsInterpolationFraction(), 0f, 1f);
        _session.BeginRenderFrame(delta, alpha);

        bool nowConnected = _session.ConnectionStatus.Connected;
        if (!ReferenceEquals(_boundViewState, _session.ViewState) || (!_wasNetConnected && nowConnected))
        {
            BindSessionPresentation(resetCamera: true);
            if (_perfTargetFrames > 0 && !_wasNetConnected && nowConnected)
            {
                _perfFrameCount = 0;
                _perfPhysicsTicks = 0;
                _perfFrameMs.Clear();
                _perfPhysicsStepMs.Clear();
                _perfTerrainSyncMs.Clear();
                _perfArenaSyncMs.Clear();
                _perfHudMs.Clear();
                _perfDirtyRebakeDelta.Clear();
                _perfDrawCalls.Clear();
                _perfPrimitives.Clear();
                _perfObjects.Clear();
                _perfNodeCount.Clear();
                _perfTimeProcess.Clear();
                _perfTimePhysicsProcess.Clear();
                _perfCamMsSum = 0;
                _perfLastFrameTick = Stopwatch.GetTimestamp();
            }
        }
        _wasNetConnected = nowConnected;

        if (_perfTargetFrames > 0)
        {
            if (_session.ConnectionStatus.Mode == NetworkMode.RemoteClient && !nowConnected && _perfWaitConnectFrames < 300)
            {
                _perfWaitConnectFrames++;
                _perfLastFrameTick = Stopwatch.GetTimestamp();
                return;
            }
            double toMs = 1000.0 / Stopwatch.Frequency;
            long tt0 = Stopwatch.GetTimestamp();
            if (_mapKind == ArenaMapKind.Desert)
            {
                _terrain.Sync(_session.ViewState.Terrain);
            }
            long tt1 = Stopwatch.GetTimestamp();
            _arena.Sync(_session, _elapsedSeconds, (float)delta, alpha);
            DrainAndFanSimEvents((float)delta, alpha);
            long ta1 = Stopwatch.GetTimestamp();
            _perfPendingTerrainMs = (tt1 - tt0) * toMs;
            _perfPendingArenaMs = (ta1 - tt1) * toMs;

            long tc0 = Stopwatch.GetTimestamp();
            UpdateCamera((float)delta, alpha);
            _audio.UpdateFrame(_session, _frameEvents, _frameFootsteps, _camera.GlobalPosition, (float)delta, alpha);
            if (_mapKind == ArenaMapKind.Sion)
            {
                _sionMap.UpdateLod(_camera.GlobalPosition);
            }
            else
            {
                _terrain.UpdateTileLod(_camera.GlobalPosition);
            }
            long th0 = Stopwatch.GetTimestamp();
            var localP = _session.LocalContender;
            float coreRatio = localP.Grid.MaxCoreHp > 0f ? localP.Grid.CoreHp / localP.Grid.MaxCoreHp : 1f;
            _hud.ConsumeEvents(_frameEvents, _session.LocalContenderId, coreRatio, localP.MaxThermalRatio);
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
                _terrain.Sync(_session.ViewState.Terrain);
            }
            _arena.Sync(_session, _elapsedSeconds, (float)delta, alpha);
            DrainAndFanSimEvents((float)delta, alpha);
            UpdateCamera((float)delta, alpha);
            _audio.UpdateFrame(_session, _frameEvents, _frameFootsteps, _camera.GlobalPosition, (float)delta, alpha);
            if (_mapKind == ArenaMapKind.Sion)
            {
                _sionMap.UpdateLod(_camera.GlobalPosition);
            }
            else
            {
                _terrain.UpdateTileLod(_camera.GlobalPosition);
            }
            var localP = _session.LocalContender;
            float coreRatio = localP.Grid.MaxCoreHp > 0f ? localP.Grid.CoreHp / localP.Grid.MaxCoreHp : 1f;
            _hud.ConsumeEvents(_frameEvents, _session.LocalContenderId, coreRatio, localP.MaxThermalRatio);
            _hud.Sync(_session);
        }
    }

    private void DrainAndFanSimEvents(float dt, float alpha)
    {
        if (_session is null)
        {
            return;
        }
        _frameEvents.Clear();
        _session.DrainSimEvents(_frameEvents);

        _frameFootsteps.Clear();
        _footsteps.StepSession(_session, dt, alpha, _frameFootsteps, ResolveLiveWalkerFootWorld);

        _arena.ConsumeEvents(_session, _frameEvents, _frameFootsteps, dt, SampleCurrentMapGroundTint);

        var local = _session.LocalContender;
        if (local.Lifecycle == ContenderLifecycle.Deploying && _prevLocalLifecycle != ContenderLifecycle.Deploying)
        {
            _cameraPitch = Mathf.DegToRad(36f);
            _orbitalPodCamBlend = 1.0f;
        }
        _prevLocalLifecycle = local.Lifecycle;

        var localPos = new System.Numerics.Vector3(local.X, local.Y, local.Z);
        _camJuice.ConsumeEvents(_frameEvents, _session.LocalContenderId, localPos, _session);
        _camJuice.ConsumeFootsteps(_frameFootsteps, _session.LocalContenderId);
        if (local.IsInDropPod)
        {
            var pods = _session.ActivePods;
            for (int i = 0; i < pods.Count; i++)
            {
                if (pods[i].PodKind == OrbitalPodKind.Contender &&
                    pods[i].ContenderId == _session.LocalContenderId &&
                    pods[i].Phase == OrbitalPodPhase.RetroBurn)
                {
                    _camJuice.ApplyOrbitalBurnRumble(1.0f);
                    break;
                }
            }
        }
        _camJuice.Update(dt, local.Speed, local.Grid.Spec.IsVtol);
    }

    private static readonly Color DesertDustTint = new(0.76f, 0.59f, 0.40f, 1.0f);

    internal Color SampleCurrentMapGroundTint(float worldX, float worldZ) =>
        _mapKind == ArenaMapKind.Sion
            ? _sionMap.SampleGroundTint(worldX, worldZ)
            : DesertDustTint;

    private System.Numerics.Vector3? ResolveLiveWalkerFootWorld(bool isContender, int id, int legIndex)
    {
        VehicleVisualInstance? vis = isContender
            ? _arena.GetContenderVisual(id)
            : _arena.GetSpectatorVisual(id);
        if (vis is null || vis.IsStaticLod || vis.RigState?.WalkerRig is not { } rig)
        {
            return null;
        }
        if ((uint)legIndex >= (uint)rig.Legs.Length)
        {
            return null;
        }
        Node3D footNode = rig.Legs[legIndex].Foot.Node;
        if (!GodotObject.IsInstanceValid(footNode) || !footNode.IsInsideTree())
        {
            return null;
        }
        Vector3 p = footNode.GlobalPosition;
        return new System.Numerics.Vector3(p.X, p.Y, p.Z);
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
        int ticks = Math.Max(1, _perfPhysicsTicks);
        GD.Print($"StepBreakdownMs/tick: ring={ArenaSession.PerfRingMs / ticks:F2} ai={ArenaSession.PerfAiMs / ticks:F2} drive={ArenaSession.PerfDriveMs / ticks:F2} world={ArenaSession.PerfWorldMs / ticks:F2} sync={ArenaSession.PerfBodySyncMs / ticks:F2} detect={ArenaSession.PerfDetectMs / ticks:F2} weapons={ArenaSession.PerfWeaponsMs / ticks:F2}");
        GD.Print($"CombatProbes: syncDamageHeatMsTotal={VehicleVisualInstance.PerfDamageHeatMs:F2} matDups={VehicleVisualInstance.PerfMaterialDupCount} bakeTileMsTotal={TerrainRenderer.PerfBakeTileMs:F2} bakeTileCalls={TerrainRenderer.PerfBakeTileCalls} debrisActive={_arena.Debris.ActiveCount} particlesActive={_arena.Particles.ActiveParticleCount} flashLightsPeak={_arena.Particles.PeakFlashLightCount} tracers={_session?.ViewState.Tracers.Count ?? 0}");
        if (_session is not null)
        {
            var net = _session.ConnectionStatus;
            uint snapSeq = _session is RemoteArenaSession remote ? remote.LastSnapshotSeq : 0u;
            GD.Print($"NetStatus: mode={net.Mode} connected={net.Connected} localSlot={_session.LocalContenderId} pingMs={net.PingMs} humans={net.ConnectedHumans}/{net.MaxHumans} snapshotSeq={snapSeq} label='{net.StateLabel}'");
        }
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
        string? previewOut = System.Environment.GetEnvironmentVariable("RTD_PREVIEW_OUT");
        if (string.IsNullOrWhiteSpace(previewOut))
        {
            previewOut = System.Environment.GetEnvironmentVariable("RTD_CAPTURE_PREVIEW");
        }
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
        var local = Session.LocalContender;
        bool inPod = local.IsInDropPod;
        var (aimX, aimY, aimZ) = inPod
            ? (local.X + MathF.Sin(_cameraYaw) * 120f, local.Y - 40f, local.Z + MathF.Cos(_cameraYaw) * 120f)
            : ComputeCenterScreenAim();

        if (_hud.IsUiTextInputFocused || local.WaitingForRespawn)
        {
            return new PlayerInput(
                Throttle: 0f,
                Steer: 0f,
                AimWorldX: aimX,
                AimWorldZ: aimZ,
                Fire: false,
                InteractPickup: false,
                Brake: false,
                AimWorldY: aimY,
                VerticalThrottle: 0f);
        }

        float throttle = 0f;
        if (Input.IsKeyPressed(Key.W) || Input.IsKeyPressed(Key.Up)) throttle += 1f;
        if (Input.IsKeyPressed(Key.S) || Input.IsKeyPressed(Key.Down)) throttle -= 1f;

        float steer = 0f;
        if (Input.IsKeyPressed(Key.D) || Input.IsKeyPressed(Key.Right)) steer += 1f;
        if (Input.IsKeyPressed(Key.A) || Input.IsKeyPressed(Key.Left)) steer -= 1f;

        bool isVtol = !inPod && local.Grid.Spec.IsVtol;
        float verticalThrottle = 0f;
        if (!inPod)
        {
            if (Input.IsKeyPressed(Key.Space)) verticalThrottle += 1f;
            if (Input.IsKeyPressed(Key.C) || Input.IsKeyPressed(Key.Ctrl)) verticalThrottle -= 1f;
        }

        bool brake = !inPod && (isVtol ? Input.IsKeyPressed(Key.Shift) : Input.IsKeyPressed(Key.Space));
        bool pointerOnHud = Input.MouseMode != Input.MouseModeEnum.Captured &&
                            (_hud.NetworkPanelOpen || _hud.IsPointerOverInteractiveHud(GetViewport().GetMousePosition()));
        bool fire = !inPod && !pointerOnHud && Input.IsMouseButtonPressed(MouseButton.Left);

        return new PlayerInput(
            Throttle: throttle,
            Steer: steer,
            AimWorldX: aimX,
            AimWorldZ: aimZ,
            Fire: fire,
            InteractPickup: !inPod && _interactQueued,
            Brake: brake,
            AimWorldY: aimY,
            VerticalThrottle: verticalThrottle);
    }

    private (float AimX, float AimY, float AimZ) ComputeCenterScreenAim()
    {
        var player = Session.LocalContender;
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
        Vector3 rayOrigin = _hasBaseCamPose
            ? _baseCamPos + _baseLookDir * _camera.Near
            : _camera.ProjectRayOrigin(center);
        Vector3 rayDir = _hasBaseCamPose
            ? _baseLookDir
            : _camera.ProjectRayNormal(center);

        const float maxAimDist = 450f;
        ulong playerStableId = ContenderStableIdBase + (ulong)player.Id;
        var (pPos, _, _) = Session.GetInterpolatedContenderPose(player.Id, 1f);
        Vector3 playerCenter = new Vector3(pPos.X, pPos.Y, pPos.Z);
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

        // Cast against session world, skipping the player's own chassis and any surface behind the vehicle's forward plane.
        for (int attempt = 0; attempt < 4 && remainingDist > 1f; attempt++)
        {
            var hit = Session.CastWorldRayClosest(
                new System.Numerics.Vector3(castOrigin.X, castOrigin.Y, castOrigin.Z),
                new System.Numerics.Vector3(rayDir.X * remainingDist, rayDir.Y * remainingDist, rayDir.Z * remainingDist));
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
            if (!Session.ViewState.Terrain.Raycast(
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
        var p = Session.LocalContender;
        var spec = p.Grid.Spec;
        var (posInterp, _, _) = Session.GetInterpolatedContenderPose(p.Id, alpha);

        Vector3 camRight = new(-MathF.Cos(_cameraYaw), 0f, MathF.Sin(_cameraYaw));
        Vector3 camFwdHoriz = new(MathF.Sin(_cameraYaw), 0f, MathF.Cos(_cameraYaw));

        Vector3 camPos;
        Vector3 lookDir;

        if (p.WaitingForRespawn)
        {
            _dropReticleMesh.Visible = false;
            float orbitRadius = MathF.Min(Session.ViewState.Spectators.SafeRadius * 0.45f, 165f);
            float orbitAngle = _elapsedSeconds * 0.14f + _cameraYaw;
            float ox = MathF.Cos(orbitAngle) * orbitRadius;
            float oz = MathF.Sin(orbitAngle) * orbitRadius;
            float oy = Session.ViewState.Terrain.SampleHeight(ox, oz) + 75f;
            camPos = new Vector3(ox, MathF.Max(oy, 110f), oz);
            float centerY = Session.ViewState.Terrain.SampleHeight(0f, 0f) + 12f;
            lookDir = (new Vector3(0f, centerY, 0f) - camPos).Normalized();
        }
        else if (p.IsInDropPod)
        {
            // Live landing ring reticle directly under the descending pod
            float surfY = Session.ViewState.Terrain.SampleHeight(posInterp.X, posInterp.Z);
            var (nx, ny, nz) = Session.ViewState.Terrain.SampleNormal(posInterp.X, posInterp.Z);
            if (_mapKind == ArenaMapKind.Sion && Session.ViewState.SionMap is { } sm &&
                sm.TryGetBuildingAt(posInterp.X, posInterp.Z, 1.6f, out var bldg))
            {
                if (bldg.RoofY > surfY && posInterp.Y >= bldg.RoofY - 1.0f)
                {
                    surfY = bldg.RoofY;
                    nx = 0f; ny = 1f; nz = 0f;
                }
            }
            Vector3 surfNorm = new Vector3(nx, ny, nz).Normalized();
            if (surfNorm.LengthSquared() < 1e-4f) surfNorm = Vector3.Up;
            Vector3 upRef = MathF.Abs(surfNorm.Y) > 0.92f ? Vector3.Forward : Vector3.Up;
            Vector3 rRight = upRef.Cross(surfNorm).Normalized();
            Vector3 rFwd = surfNorm.Cross(rRight).Normalized();
            float pulse = 1.0f + 0.08f * MathF.Sin(_elapsedSeconds * 7.5f);
            _dropReticleMesh.Visible = true;
            _dropReticleMesh.GlobalTransform = new Transform3D(
                new Basis(rRight, surfNorm, rFwd) * Basis.FromScale(new Vector3(pulse, 1f, pulse)),
                new Vector3(posInterp.X, surfY + 0.35f, posInterp.Z));

            _orbitalPodCamBlend = 1.0f;
            float backDist = 23.0f * _cameraZoom;
            Vector3 pivot = new(posInterp.X, posInterp.Y + 3.2f, posInterp.Z);
            lookDir = (camFwdHoriz * MathF.Cos(_cameraPitch) - Vector3.Up * MathF.Sin(_cameraPitch)).Normalized();

            float effectiveRight = 2.6f;
            if (CastStaticCameraRay(pivot, camRight, effectiveRight, out float rightHitDist))
            {
                effectiveRight = MathF.Min(effectiveRight, SafeCameraPullbackDist(rightHitDist));
            }
            Vector3 shoulderPos = pivot + camRight * effectiveRight;

            float effectiveBack = backDist;
            if (CastStaticCameraRay(shoulderPos, -lookDir, backDist, out float backHitDist))
            {
                effectiveBack = MathF.Min(effectiveBack, SafeCameraPullbackDist(backHitDist));
            }
            camPos = shoulderPos - lookDir * effectiveBack;
            float minTerrainY = Session.ViewState.Terrain.SampleHeight(camPos.X, camPos.Z) + 2.2f;
            if (camPos.Y < minTerrainY) camPos.Y = minTerrainY;
            _smoothedShoulderY = pivot.Y;
        }
        else
        {
            _dropReticleMesh.Visible = false;
            if (_orbitalPodCamBlend > 0.001f && dt > 0f && dt < 0.5f)
            {
                float targetPitch = _mapKind == ArenaMapKind.Sion ? Mathf.DegToRad(8f) : Mathf.DegToRad(12f);
                _cameraPitch = Mathf.Lerp(_cameraPitch, targetPitch, 1f - MathF.Exp(-dt * 4.0f));
                _orbitalPodCamBlend *= MathF.Exp(-dt * 4.5f);
                if (_orbitalPodCamBlend < 0.005f) _orbitalPodCamBlend = 0f;
            }

            float rightOffset = MathF.Max(1.6f, spec.HalfWidth * 1.15f + 0.8f);
            float heightOffset = spec.HalfHeight * 1.45f + 1.4f;
            float boundingR = MathF.Max(spec.HalfWidth, MathF.Max(spec.HalfHeight * 0.72f, spec.HalfLength * 0.90f));
            float backDist = Math.Clamp(boundingR * 2.15f + 4.2f, 7.2f, 19.5f) * _cameraZoom;
            if (_orbitalPodCamBlend > 0f)
            {
                backDist = Mathf.Lerp(backDist, 22.0f * _cameraZoom, _orbitalPodCamBlend);
                heightOffset = Mathf.Lerp(heightOffset, heightOffset + 2.2f, _orbitalPodCamBlend);
            }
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
            lookDir = (camFwdHoriz * MathF.Cos(_cameraPitch) - Vector3.Up * MathF.Sin(_cameraPitch)).Normalized();

            // Segment 1: sweep terrain + static Box3D (StableId < ContenderStableIdBase) from pivot along camRight * rightOffset
            float effectiveRight = rightOffset;
            if (CastStaticCameraRay(pivot, camRight, rightOffset, out float rightHitDist))
            {
                effectiveRight = MathF.Min(effectiveRight, SafeCameraPullbackDist(rightHitDist));
            }
            Vector3 shoulderPos = pivot + camRight * effectiveRight;

            // Segment 2: sweep terrain + static Box3D from shoulderPos along -lookDir * backDist
            float effectiveBack = backDist;
            if (CastStaticCameraRay(shoulderPos, -lookDir, backDist, out float backHitDist))
            {
                effectiveBack = MathF.Min(effectiveBack, SafeCameraPullbackDist(backHitDist));
            }

            camPos = shoulderPos - lookDir * effectiveBack;

            float minTerrainY = Session.ViewState.Terrain.SampleHeight(camPos.X, camPos.Z) + 1.2f;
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
        }

        _baseCamPos = camPos;
        _baseLookDir = lookDir;
        _hasBaseCamPose = true;

        float targetFov = CameraJuiceState.BaseFovDeg + _camJuice.FovOffsetDeg;
        if (MathF.Abs(_camera.Fov - targetFov) > 0.005f)
        {
            _camera.Fov = targetFov;
        }

        if (_camJuice.IsIdle)
        {
            _camera.GlobalPosition = camPos;
            _camera.LookAt(camPos + lookDir * 60f, Vector3.Up);
            return;
        }

        _camJuice.ComputeOffsets(
            out System.Numerics.Vector3 jOff,
            out float pitchOffRad,
            out float yawOffRad,
            out float rollOffRad);

        Vector3 juicedCamPos = camPos
            + camRight * jOff.X
            + Vector3.Up * jOff.Y
            - lookDir * jOff.Z;

        Vector3 juiceDelta = juicedCamPos - camPos;
        float juiceDist = juiceDelta.Length();
        if (juiceDist > 0.02f)
        {
            Vector3 juiceDir = juiceDelta / juiceDist;
            if (CastStaticCameraRay(camPos, juiceDir, juiceDist, out float juiceHitDist))
            {
                juicedCamPos = camPos + juiceDir * SafeCameraPullbackDist(juiceHitDist);
            }
        }

        float minJuicedY = Session.ViewState.Terrain.SampleHeight(juicedCamPos.X, juicedCamPos.Z) + 1.15f;
        if (juicedCamPos.Y < minJuicedY)
        {
            juicedCamPos.Y = minJuicedY;
        }

        Vector3 juicedLookDir = lookDir;
        if (MathF.Abs(yawOffRad) > 1e-6f)
        {
            juicedLookDir = juicedLookDir.Rotated(Vector3.Up, yawOffRad);
        }
        if (MathF.Abs(pitchOffRad) > 1e-6f)
        {
            Vector3 pitchAxis = Vector3.Up.Cross(juicedLookDir);
            if (pitchAxis.LengthSquared() > 1e-6f)
            {
                juicedLookDir = juicedLookDir.Rotated(pitchAxis.Normalized(), pitchOffRad);
            }
        }
        juicedLookDir = juicedLookDir.Normalized();

        Vector3 camUp = MathF.Abs(rollOffRad) > 1e-6f
            ? Vector3.Up.Rotated(juicedLookDir, rollOffRad)
            : Vector3.Up;

        _camera.GlobalPosition = juicedCamPos;
        _camera.LookAt(juicedCamPos + juicedLookDir * 60f, camUp);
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
        if (Session.ViewState.Terrain.Raycast(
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
            var hit = Session.CastWorldRayClosest(
                new System.Numerics.Vector3(castOrigin.X, castOrigin.Y, castOrigin.Z),
                new System.Numerics.Vector3(dir.X * remaining, dir.Y * remaining, dir.Z * remaining));
            if (!hit.Hit)
            {
                break;
            }

            var pt = new Vector3(hit.Point.X, hit.Point.Y, hit.Point.Z);
            float distFromOrigin = origin.DistanceTo(pt);
            if (hit.StableId < ContenderStableIdBase)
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
        _session?.RequestEquipCargo(cargoIndex, hardpointId);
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
            _sun.DirectionalShadowMaxDistance = 120f;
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
